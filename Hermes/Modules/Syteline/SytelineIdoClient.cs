using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Hermes.Modules.Syteline;

public interface ISytelineIdoClient
{
    /// <summary>Loads rows from an allowlisted IDO.</summary>
    Task<IdoCollection<T>> LoadAsync<T>(string idoName, IdoLoadRequest request, CancellationToken ct = default);

    /// <summary>Fetches a token and discards it, to prove connectivity and credentials.</summary>
    Task<bool> TestConnectionAsync(CancellationToken ct = default);
}

public sealed class SytelineIdoException(string message, Exception? inner = null)
    : Exception(message, inner);

/// <summary>
/// Read-only client for the Infor Syteline (CSI/Mongoose) IDO REST service.
/// </summary>
/// <remarks>
/// <para>
/// Deliberately narrower than the LabelinatorAPI client it is modelled on: that one also
/// creates, updates, deletes and invokes. Hermes only reads, and Syteline is the source
/// of truth for customers, orders and shipments, so the write paths are absent by design
/// rather than merely unused. A read-only client cannot be misused into writing to the ERP.
/// </para>
/// <para>
/// Authentication is a Syteline application username and password exchanged for a token.
/// See <see cref="SytelineOptions"/> — an AD account cannot be used here.
/// </para>
/// </remarks>
public sealed class SytelineIdoClient : ISytelineIdoClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString
    };

    private readonly HttpClient _http;
    private readonly SytelineOptions _options;
    private readonly IIdoAllowlist _allowlist;
    private readonly ILogger<SytelineIdoClient> _logger;
    private readonly SemaphoreSlim _authLock = new(1, 1);

    private string? _token;
    private DateTimeOffset _tokenObtainedUtc;

    public SytelineIdoClient(
        HttpClient http,
        IOptions<SytelineOptions> options,
        IIdoAllowlist allowlist,
        ILogger<SytelineIdoClient> logger)
    {
        _http = http;
        _options = options.Value;
        _allowlist = allowlist;
        _logger = logger;

        _http.DefaultRequestHeaders.Accept.Clear();
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<bool> TestConnectionAsync(CancellationToken ct = default)
    {
        try
        {
            _token = null;
            await EnsureTokenAsync(ct).ConfigureAwait(false);
            return !string.IsNullOrEmpty(_token);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Syteline connection test failed.");
            return false;
        }
    }

    public async Task<IdoCollection<T>> LoadAsync<T>(
        string idoName, IdoLoadRequest request, CancellationToken ct = default)
    {
        _allowlist.EnsureAllowed(idoName);

        string url = $"{BaseUrl}/load/{Uri.EscapeDataString(idoName)}{request.ToQueryString()}";

        using HttpResponseMessage response = await SendWithTokenRetryAsync(
            () => new HttpRequestMessage(HttpMethod.Get, url), ct).ConfigureAwait(false);

        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new SytelineIdoException(
                $"IDO load of '{idoName}' failed: {(int)response.StatusCode} {response.ReasonPhrase}. {Trim(body)}");
        }

        IdoCollection<T>? collection;
        try
        {
            collection = JsonSerializer.Deserialize<IdoCollection<T>>(body, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new SytelineIdoException(
                $"IDO load of '{idoName}' returned a body that could not be parsed. {Trim(body)}", ex);
        }

        if (collection is null)
        {
            throw new SytelineIdoException($"IDO load of '{idoName}' returned no envelope. {Trim(body)}");
        }

        // Syteline reports some failures in the body with a 200 status, so the status
        // code alone is not enough to conclude the call worked.
        if (collection.Success == false || !string.IsNullOrWhiteSpace(collection.Message))
        {
            throw new SytelineIdoException(
                $"IDO load of '{idoName}' was rejected by Syteline: {collection.Message}");
        }

        if (collection.MoreRowsExist)
        {
            _logger.LogWarning(
                "IDO load of {Ido} returned {Count} rows and more exist; page with the bookmark or narrow the filter.",
                idoName, collection.Items.Count);
        }

        return collection;
    }

    private string BaseUrl => _options.BaseUrl.TrimEnd('/');

    private bool TokenExpired() =>
        string.IsNullOrEmpty(_token) ||
        DateTimeOffset.UtcNow - _tokenObtainedUtc > TimeSpan.FromHours(_options.TokenLifetimeHours);

    private async Task EnsureTokenAsync(CancellationToken ct)
    {
        if (!TokenExpired())
        {
            return;
        }

        await _authLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!TokenExpired())
            {
                return;
            }

            // Credentials go in the URL path because that is the contract this service
            // exposes. They are therefore kept out of logs - never log this URL.
            string tokenUrl =
                $"{BaseUrl}/token/{Uri.EscapeDataString(_options.Config)}" +
                $"/{Uri.EscapeDataString(_options.Username)}" +
                $"/{Uri.EscapeDataString(_options.Password)}";

            using HttpRequestMessage request = new(HttpMethod.Get, tokenUrl);
            using HttpResponseMessage response = await _http.SendAsync(request, ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw new SytelineIdoException(
                    $"Syteline token request failed: {(int)response.StatusCode} {response.ReasonPhrase}. " +
                    $"Check the Syteline username and password - note these are Syteline " +
                    $"application credentials, not an AD account.");
            }

            string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            using JsonDocument document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("Token", out JsonElement tokenElement))
            {
                throw new SytelineIdoException(
                    "Syteline token response contained no 'Token' property.");
            }

            _token = tokenElement.GetString();
            _tokenObtainedUtc = DateTimeOffset.UtcNow;

            _logger.LogInformation("Obtained a Syteline token for user {User}.", _options.Username);
        }
        finally
        {
            _authLock.Release();
        }
    }

    private void ApplyToken(HttpRequestHeaders headers)
    {
        if (string.IsNullOrEmpty(_token))
        {
            return;
        }

        headers.Authorization = null;

        if (string.IsNullOrWhiteSpace(_options.AuthorizationScheme))
        {
            headers.Remove("Authorization");
            headers.TryAddWithoutValidation("Authorization", _token);
        }
        else
        {
            headers.Authorization = new AuthenticationHeaderValue(_options.AuthorizationScheme, _token);
        }
    }

    private async Task<HttpResponseMessage> SendWithTokenRetryAsync(
        Func<HttpRequestMessage> createRequest, CancellationToken ct)
    {
        await EnsureTokenAsync(ct).ConfigureAwait(false);

        HttpResponseMessage response = await SendAsync(createRequest(), ct).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        // Syteline signals a stale token with "Invalid token" in the body and a 200
        // status, so a 401 check alone would loop forever on an expired token.
        bool tokenRejected =
            response.StatusCode == HttpStatusCode.Unauthorized ||
            body.Contains("Invalid token", StringComparison.OrdinalIgnoreCase);

        if (tokenRejected)
        {
            _logger.LogInformation("Syteline rejected the cached token; refetching once.");
            response.Dispose();
            _token = null;

            await EnsureTokenAsync(ct).ConfigureAwait(false);
            response = await SendAsync(createRequest(), ct).ConfigureAwait(false);
            body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }

        // The body was consumed above; put it back so the caller can read it.
        response.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        return response;
    }

    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ApplyToken(request.Headers);
        return _http.SendAsync(request, ct);
    }

    private static string Trim(string body) =>
        body.Length <= 500 ? body : string.Concat(body.AsSpan(0, 500), "...");
}
