using System.Text.Json.Serialization;

namespace Indium.Piyovi;

/// <summary>
/// One shipment from <c>POST /v1/shipments</c>. Only the fields a consumer has needed so
/// far; Piyovi returns many more, and they are ignored rather than modelled speculatively.
/// </summary>
public sealed class PiyoviShipment
{
    /// <summary>Piyovi's internal id.</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    /// <summary>The id shown in the Piyovi portal, e.g. <c>SID56290952480200036</c>.</summary>
    [JsonPropertyName("shipmentId")]
    public string? ShipmentId { get; set; }

    /// <summary>
    /// What <see cref="IntegrationDocRefValue"/> is: <c>Order</c>, <c>Back Order</c> or
    /// <c>Transfer Order</c> for shipments created from Syteline.
    /// </summary>
    [JsonPropertyName("integrationDocRefKey")]
    public string? IntegrationDocRefKey { get; set; }

    /// <summary>
    /// The Syteline order number the shipment was created from. Not normalised: case
    /// varies (<c>ms01415216</c>, <c>MS01415216</c>), a split shipment carries a suffix
    /// (<c>-P1</c>), and some shipments have none at all.
    /// </summary>
    [JsonPropertyName("integrationDocRefValue")]
    public string? IntegrationDocRefValue { get; set; }

    /// <summary>The originating system, e.g. <c>Infor CSI</c>.</summary>
    [JsonPropertyName("source")]
    public string? Source { get; set; }

    /// <summary><c>draft</c>, <c>validated</c>, <c>shipped</c> or <c>canceled</c>.</summary>
    [JsonPropertyName("statusId")]
    public string? StatusId { get; set; }

    [JsonPropertyName("shipmentDate")]
    public DateTimeOffset? ShipmentDate { get; set; }

    /// <summary>The carrier's tracking or PRO number for the shipment as a whole.</summary>
    [JsonPropertyName("carrierReferenceId")]
    public string? CarrierReferenceId { get; set; }

    [JsonPropertyName("shipmentInfo")]
    public PiyoviShipmentInfo? ShipmentInfo { get; set; }

    /// <summary>
    /// Empty unless the search asked for documents - Piyovi leaves the property out
    /// entirely by default.
    /// </summary>
    [JsonPropertyName("documents")]
    public List<PiyoviDocument> Documents { get; set; } = [];

    public bool IsCanceled => string.Equals(StatusId, "canceled", StringComparison.OrdinalIgnoreCase);
}

public sealed class PiyoviShipmentInfo
{
    [JsonPropertyName("carrier")]
    public string? Carrier { get; set; }

    [JsonPropertyName("serviceLevel")]
    public string? ServiceLevel { get; set; }
}

/// <summary>One document attached to a shipment.</summary>
public sealed class PiyoviDocument
{
    [JsonPropertyName("document_Id")]
    public string? DocumentId { get; set; }

    [JsonPropertyName("documentName")]
    public string? DocumentName { get; set; }

    /// <summary>
    /// Piyovi's vocabulary, lower case: <c>carrier_label_46</c>, <c>generic_bol</c>,
    /// <c>doc_air_dg</c>. Occasionally absent.
    /// </summary>
    [JsonPropertyName("documentType")]
    public string? DocumentType { get; set; }

    /// <summary><c>BASE64</c> in every response seen so far.</summary>
    [JsonPropertyName("documentContentType")]
    public string? DocumentContentType { get; set; }

    [JsonPropertyName("documentContent")]
    public string? DocumentContent { get; set; }

    /// <summary><c>application/pdf</c>, or <c>application/zpl</c> for labels.</summary>
    [JsonPropertyName("documentMimeType")]
    public string? DocumentMimeType { get; set; }

    [JsonPropertyName("documentSize")]
    public long? DocumentSize { get; set; }

    public bool IsZpl =>
        string.Equals(DocumentMimeType, "application/zpl", StringComparison.OrdinalIgnoreCase)
        || (DocumentName?.EndsWith(".zpl", StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>The decoded file.</summary>
    /// <exception cref="PiyoviException">
    /// The content is missing, or is not in an encoding this library understands.
    /// </exception>
    public byte[] GetBytes()
    {
        if (string.IsNullOrEmpty(DocumentContent))
        {
            throw new PiyoviException($"Piyovi returned no content for {DocumentName ?? DocumentId}.");
        }

        if (!string.IsNullOrEmpty(DocumentContentType)
            && !string.Equals(DocumentContentType, "BASE64", StringComparison.OrdinalIgnoreCase))
        {
            throw new PiyoviException(
                $"{DocumentName ?? DocumentId} is encoded as {DocumentContentType}, which is not supported.");
        }

        try
        {
            return Convert.FromBase64String(DocumentContent);
        }
        catch (FormatException ex)
        {
            throw new PiyoviException($"{DocumentName ?? DocumentId} is not valid base64.", ex);
        }
    }
}

/// <summary>A Piyovi call that failed - transport, status or body.</summary>
public sealed class PiyoviException : Exception
{
    public PiyoviException(string message, Exception? inner = null) : base(message, inner)
    {
    }

    public PiyoviException(string message, int statusCode) : base(message)
    {
        StatusCode = statusCode;
    }

    /// <summary>The HTTP status, when the failure came from a response.</summary>
    public int? StatusCode { get; }
}

internal sealed class SearchRequest
{
    [JsonPropertyName("pageNumber")]
    public int PageNumber { get; set; }

    [JsonPropertyName("pageSize")]
    public int PageSize { get; set; }

    [JsonPropertyName("searchTerm")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SearchTerm { get; set; }

    [JsonPropertyName("additionalOptions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, object>? AdditionalOptions { get; set; }
}

/// <summary>
/// A 200 wraps the page in <c>payload</c>. A 400 does not - it is the page object itself,
/// with <c>success: false</c> and the errors - so both shapes are read into this.
/// </summary>
internal sealed class SearchResponse
{
    [JsonPropertyName("payload")]
    public SearchPage? Payload { get; set; }

    [JsonPropertyName("success")]
    public bool? Success { get; set; }

    [JsonPropertyName("errors")]
    public List<PiyoviError>? Errors { get; set; }
}

internal sealed class SearchPage
{
    [JsonPropertyName("shipments")]
    public List<PiyoviShipment>? Shipments { get; set; }

    [JsonPropertyName("hasNextPage")]
    public bool HasNextPage { get; set; }

    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("errors")]
    public List<PiyoviError>? Errors { get; set; }
}

internal sealed class PiyoviError
{
    [JsonPropertyName("code")]
    public string? Code { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }
}
