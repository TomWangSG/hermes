using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Indium.Piyovi;

public interface IPiyoviClient
{
    /// <summary>False when no base URL or key is set, so callers can hide the feature.</summary>
    bool IsConfigured { get; }

    /// <summary>
    /// Piyovi's shipment search. <paramref name="searchTerm"/> matches partially and
    /// across fields, so the results may include shipments that merely contain it.
    /// </summary>
    /// <param name="includeDocuments">
    /// Whether to return each shipment's documents with their content. Off by default in
    /// Piyovi, and expensive - a packing slip is around 70 KB of base64.
    /// </param>
    /// <returns>An empty list when nothing matches, never an exception.</returns>
    /// <exception cref="PiyoviException">Not configured, unreachable, or refused.</exception>
    Task<IReadOnlyList<PiyoviShipment>> SearchShipmentsAsync(
        string searchTerm, bool includeDocuments, CancellationToken ct = default);

    /// <summary>
    /// The shipments created from one Syteline order, including its split shipments
    /// (<c>MS01415216-P1</c>), ignoring case. Shipments that merely mention the order
    /// elsewhere are dropped.
    /// </summary>
    Task<IReadOnlyList<PiyoviShipment>> FindByOrderAsync(
        string orderNumber, bool includeDocuments, CancellationToken ct = default);
}

/// <summary>
/// A typed HTTP client for the Piyovi TMS API.
/// </summary>
/// <remarks>
/// Read-only by design: it searches. Nothing here creates, updates, cancels or
/// archives a shipment, or registers a webhook, and it should stay that way unless a
/// consumer needs it and has a key for an environment where that is safe.
/// </remarks>
public sealed class PiyoviClient(
    HttpClient http,
    IOptions<PiyoviOptions> options,
    ILogger<PiyoviClient> logger) : IPiyoviClient
{
    /// <summary>Piyovi's answer to a search that matched nothing - sent as a 400.</summary>
    internal const string NoRecordsCode = "SHIP-SRV-001";

    private const int PageSize = 50;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly PiyoviOptions _options = options.Value;

    public bool IsConfigured => _options.IsConfigured;

    public async Task<IReadOnlyList<PiyoviShipment>> SearchShipmentsAsync(
        string searchTerm, bool includeDocuments, CancellationToken ct = default)
    {
        if (!IsConfigured)
        {
            throw new PiyoviException("Piyovi is not configured: set Piyovi:BaseUrl and Piyovi:ApiKey.");
        }

        if (string.IsNullOrWhiteSpace(searchTerm))
        {
            // An empty term is "everything" to Piyovi - tens of thousands of shipments.
            throw new ArgumentException("A search term is required.", nameof(searchTerm));
        }

        List<PiyoviShipment> found = [];

        for (int page = 1; ; page++)
        {
            SearchRequest request = new()
            {
                PageNumber = page,
                PageSize = PageSize,
                SearchTerm = searchTerm.Trim(),
                // Piyovi reads this key case-insensitively; camel case matches its spec.
                AdditionalOptions = includeDocuments ? new() { ["includeDocuments"] = true } : null
            };

            SearchPage? result = await PostSearchAsync(request, ct).ConfigureAwait(false);

            if (result is null)
            {
                break;
            }

            found.AddRange(result.Shipments ?? []);

            if (!result.HasNextPage || found.Count >= _options.MaxSearchResults)
            {
                break;
            }
        }

        if (found.Count > _options.MaxSearchResults)
        {
            logger.LogWarning(
                "Piyovi search for {Term} matched more than {Max} shipments; the rest were not read.",
                searchTerm, _options.MaxSearchResults);

            found.RemoveRange(_options.MaxSearchResults, found.Count - _options.MaxSearchResults);
        }

        return found;
    }

    public async Task<IReadOnlyList<PiyoviShipment>> FindByOrderAsync(
        string orderNumber, bool includeDocuments, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orderNumber);

        string order = orderNumber.Trim();

        IReadOnlyList<PiyoviShipment> matches =
            await SearchShipmentsAsync(order, includeDocuments, ct).ConfigureAwait(false);

        return matches.Where(s => IsForOrder(s, order)).ToList();
    }

    /// <summary>
    /// The order itself, or the order followed by a hyphen - Piyovi's split shipments.
    /// Not a prefix match: MS0141521 must not claim MS01415216.
    /// </summary>
    internal static bool IsForOrder(PiyoviShipment shipment, string orderNumber)
    {
        string? value = shipment.IntegrationDocRefValue?.Trim();

        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        return string.Equals(value, orderNumber, StringComparison.OrdinalIgnoreCase)
            || value.StartsWith(orderNumber + "-", StringComparison.OrdinalIgnoreCase);
    }

    /// <returns>The page, or null when Piyovi says nothing matched.</returns>
    private async Task<SearchPage?> PostSearchAsync(SearchRequest request, CancellationToken ct)
    {
        HttpResponseMessage response;

        try
        {
            response = await http.PostAsJsonAsync("v1/shipments", request, Json, ct).ConfigureAwait(false);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new PiyoviException($"Piyovi did not answer within {_options.TimeoutSeconds} seconds.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new PiyoviException($"Piyovi could not be reached: {ex.Message}", ex);
        }

        using (response)
        {
            string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            SearchResponse? parsed = TryParse(body);

            // "No records found." comes back as a 400 rather than an empty page. It is
            // the normal answer for an order Piyovi has never seen, so it is not an error.
            if (response.StatusCode == HttpStatusCode.BadRequest
                && (parsed?.Errors ?? parsed?.Payload?.Errors ?? []).Any(e => e.Code == NoRecordsCode))
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new PiyoviException(
                    response.StatusCode switch
                    {
                        HttpStatusCode.Unauthorized =>
                            "Piyovi refused the API key. Live and UAT keys are not interchangeable - "
                            + "check that Piyovi:BaseUrl matches the key's environment.",
                        HttpStatusCode.Forbidden =>
                            $"Piyovi refused the request (403). {Trim(body)}",
                        _ => $"Piyovi answered {(int)response.StatusCode}. {Trim(body)}"
                    },
                    (int)response.StatusCode);
            }

            if (parsed?.Payload is null)
            {
                throw new PiyoviException($"Piyovi's search response was not understood. {Trim(body)}");
            }

            if (!parsed.Payload.Success && parsed.Payload.Errors is { Count: > 0 } errors)
            {
                // A 200 that reports failure in the body.
                throw new PiyoviException(
                    "Piyovi reported: " + string.Join("; ", errors.Select(e => $"{e.Code} {e.Message}")));
            }

            return parsed.Payload;
        }
    }

    private static SearchResponse? TryParse(string body)
    {
        try
        {
            return JsonSerializer.Deserialize<SearchResponse>(body, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Response bodies can carry whole documents; never put one in a message.</summary>
    private static string Trim(string body) =>
        body.Length <= 300 ? body : body[..300] + "...";
}
