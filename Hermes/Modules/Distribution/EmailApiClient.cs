using System.ComponentModel.DataAnnotations;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace Hermes.Modules.Distribution;

public sealed class EmailOptions
{
    public const string SectionName = "Email";

    /// <summary>
    /// Root of the house EmailAPI, e.g. <c>https://apis-dev.ica.com/EmailAPI/</c>.
    /// </summary>
    /// <remarks>
    /// The service is the same one DraftManagerAPI and the rest of the estate post to.
    /// Hermes does not own an SMTP relay of its own and must not open one - the From
    /// address, the disclaimer and the relay host are all decided by EmailAPI.
    /// </remarks>
    [Required(AllowEmptyStrings = false)]
    public string BaseUrl { get; set; } = default!;

    /// <summary>
    /// The singleEmail endpoint rather than the older Emailing/withAttachment one: it
    /// takes To, CC and BCC as typed addresses with display names, which the older
    /// contract flattens into comma-joined strings.
    /// </summary>
    public string SendPath { get; set; } = "SendEmail/singleEmail";

    /// <summary>
    /// Attachments are base64 in the request body, so a packet near the attachment
    /// ceiling is a large POST over a slow link. Well above the Syteline timeout.
    /// </summary>
    [Range(5, 600)]
    public int TimeoutSeconds { get; set; } = 120;

    /// <summary>
    /// When set, every message is sent here instead of to the configured contacts.
    /// Honoured only in Local, Development and Testing, and required on Testing - see
    /// <see cref="EmailRedirectPolicy"/>.
    /// </summary>
    public string? RedirectAllTo { get; set; }
}

/// <summary>One address as the EmailAPI contract expects it.</summary>
public sealed record EmailAddress(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("address")] string Address);

/// <summary>One attachment. <paramref name="Data"/> is base64 - the API decodes it.</summary>
public sealed record EmailAttachment(
    [property: JsonPropertyName("attachmentFileName")] string FileName,
    [property: JsonPropertyName("attachmentMimeType")] string MimeType,
    [property: JsonPropertyName("attachmentData")] string Data);

/// <summary>
/// The EmailAPI <c>EmailRequest2</c> body.
/// </summary>
/// <remarks>
/// Subject, PlainTextBody and HTMLBody are all [Required] on the far side, and [Required]
/// on a string rejects an empty one. Both bodies are therefore always populated even
/// though only one is used, otherwise model binding fails with a 400 that says nothing
/// about which field was blank.
/// </remarks>
public sealed record EmailRequest
{
    [JsonPropertyName("subject")] public required string Subject { get; init; }
    [JsonPropertyName("plainTextBody")] public required string PlainTextBody { get; init; }
    [JsonPropertyName("htmlBody")] public required string HtmlBody { get; init; }
    [JsonPropertyName("isBodyHTML")] public bool IsBodyHtml { get; init; } = true;
    [JsonPropertyName("recipients")] public required IReadOnlyList<EmailAddress> Recipients { get; init; }
    [JsonPropertyName("cc")] public IReadOnlyList<EmailAddress> Cc { get; init; } = [];
    [JsonPropertyName("bcc")] public IReadOnlyList<EmailAddress> Bcc { get; init; } = [];
    [JsonPropertyName("attachments")] public IReadOnlyList<EmailAttachment> Attachments { get; init; } = [];
}

/// <summary>
/// What the EmailAPI said, which is weaker than it looks.
/// </summary>
/// <remarks>
/// <para>
/// <c>Ok</c> means the API returned a success status. It does <b>not</b> mean the relay
/// accepted the message, because <c>SmtpService_Improved.SendEmail2</c> wraps
/// <c>SmtpClient.Send</c> in a try/catch that logs the exception as a warning and then
/// returns its address-validation result regardless. A refused connection, a rejected
/// recipient and a successful send are all answered with 200.
/// </para>
/// <para>
/// So a false <c>Ok</c> is reliable - something definitely went wrong - but a true one
/// only proves the addresses were well formed and the service was reachable. Nothing
/// Hermes can send would distinguish the cases; the fix belongs in EmailAPI.
/// </para>
/// </remarks>
public sealed record EmailSendOutcome(bool Ok, string? Error = null)
{
    public static readonly EmailSendOutcome Sent = new(true);
    public static EmailSendOutcome Failed(string error) => new(false, error);
}

public interface IEmailApiClient
{
    Task<EmailSendOutcome> SendAsync(EmailRequest request, CancellationToken ct = default);
}

public sealed class EmailApiClient(
    HttpClient http,
    IOptions<EmailOptions> options,
    ILogger<EmailApiClient> logger) : IEmailApiClient
{
    private readonly EmailOptions _options = options.Value;

    public async Task<EmailSendOutcome> SendAsync(EmailRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(_options.BaseUrl))
        {
            return EmailSendOutcome.Failed(
                "Email:BaseUrl is not configured, so nothing can be sent.");
        }

        try
        {
            using HttpResponseMessage response = await http
                .PostAsJsonAsync(_options.SendPath, request, ct)
                .ConfigureAwait(false);

            string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                // 404 is the API's way of saying every recipient was rejected as invalid,
                // which is a configuration problem rather than a transport one. Worth
                // saying plainly because the status code suggests the opposite.
                string reason = response.StatusCode == System.Net.HttpStatusCode.NotFound
                    ? "The relay rejected every recipient address."
                    : $"The email service returned {(int)response.StatusCode}.";

                logger.LogError(
                    "EmailAPI returned {Status} for subject {Subject}: {Body}",
                    (int)response.StatusCode, request.Subject, Truncate(body));

                return EmailSendOutcome.Failed($"{reason} {Truncate(body)}".Trim());
            }

            logger.LogInformation(
                "EmailAPI accepted {Subject} for {Count} recipient(s) with {Attachments} attachment(s).",
                request.Subject, request.Recipients.Count, request.Attachments.Count);

            return EmailSendOutcome.Sent;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            // The POST carries every attachment base64-encoded, so a timeout here usually
            // means the packet is large rather than that the service is down.
            logger.LogError("EmailAPI timed out after {Seconds}s sending {Subject}.",
                _options.TimeoutSeconds, request.Subject);

            return EmailSendOutcome.Failed(
                $"The email service did not respond within {_options.TimeoutSeconds} seconds.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            logger.LogError(ex, "EmailAPI call failed for {Subject}.", request.Subject);
            return EmailSendOutcome.Failed($"The email service could not be reached: {ex.Message}");
        }
    }

    /// <summary>Keeps a relay's stack trace out of a message shown to a technician.</summary>
    private static string Truncate(string value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty
        : value.Length <= 300 ? value.Trim()
        : value[..300].Trim() + "...";
}
