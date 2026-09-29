using System.Globalization;
using System.Text.Json.Serialization;

namespace Hermes.Modules.Syteline;

/// <summary>
/// A row from <c>IND_st_hdr_msts</c> — one Syteline shipment record.
/// </summary>
/// <remarks>
/// Property names are the IDO's, which mirror the underlying column names.
/// <b>Never request <c>tp_code</c></b>: it is declared on this IDO but has no backing
/// column, so including it fails the load.
/// </remarks>
public sealed class ShipmentHeaderRow
{
    public static readonly string[] Properties =
    [
        "site_ref", "order_number", "ship_date", "tracking_number",
        "ship_code", "ref_type", "st_num", "CreatedBy", "UpdatedBy"
    ];

    [JsonPropertyName("site_ref")]        public string? SiteRef { get; set; }
    [JsonPropertyName("order_number")]    public string? OrderNumber { get; set; }
    [JsonPropertyName("tracking_number")] public string? TrackingNumber { get; set; }
    [JsonPropertyName("ship_code")]       public string? ShipCode { get; set; }
    [JsonPropertyName("ref_type")]        public string? RefType { get; set; }

    /// <summary>
    /// The shipment's sequence within its order - 1 for the first shipment against that
    /// order, 2 for the next. Not an identifier on its own; only meaningful beside the
    /// order number. Read as a string because Mongoose returns every scalar quoted.
    /// </summary>
    [JsonPropertyName("st_num")]          public string? ShipmentNumberRaw { get; set; }

    [JsonIgnore]
    public int? ShipmentNumber =>
        int.TryParse(ShipmentNumberRaw, out int parsed) ? parsed : null;
    [JsonPropertyName("CreatedBy")]       public string? CreatedBy { get; set; }
    [JsonPropertyName("UpdatedBy")]       public string? UpdatedBy { get; set; }

    /// <summary>
    /// Kept as a string on purpose. Syteline can return non-ISO date strings that
    /// System.Text.Json refuses to bind to DateTime, which would fail the whole load
    /// rather than one field. Parse through <see cref="ShipDate"/>.
    /// </summary>
    [JsonPropertyName("ship_date")]       public string? ShipDateRaw { get; set; }

    /// <summary>
    /// The ship date at <b>date</b> precision, which is the packet grain. Returns null
    /// if the value cannot be parsed.
    /// </summary>
    [JsonIgnore]
    public DateOnly? ShipDate => ParseDate(ShipDateRaw);

    /// <summary>
    /// Formats the IDO service actually emits, tried before the general parser.
    /// </summary>
    /// <remarks>
    /// Observed live value: <c>"20240613 15:57:57.000"</c> — <c>yyyyMMdd</c> with no
    /// separators. <see cref="DateTime.TryParse(string, IFormatProvider, DateTimeStyles, out DateTime)"/>
    /// cannot read that, so relying on it alone silently yields null and the row gets
    /// dropped. This is the concrete case behind the general warning that Syteline
    /// returns non-ISO date strings.
    /// </remarks>
    private static readonly string[] SytelineDateFormats =
    [
        "yyyyMMdd HH:mm:ss.fff",
        "yyyyMMdd HH:mm:ss",
        "yyyyMMdd HH:mm",
        "yyyyMMdd",
        "yyyy-MM-dd HH:mm:ss.fff",
        "yyyy-MM-ddTHH:mm:ss.fff",
        "yyyy-MM-ddTHH:mm:ss",
        "yyyy-MM-dd"
    ];

    internal static DateOnly? ParseDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string trimmed = raw.Trim();

        if (DateTime.TryParseExact(trimmed, SytelineDateFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces, out DateTime exact))
        {
            return DateOnly.FromDateTime(exact);
        }

        if (DateTime.TryParse(trimmed, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces, out DateTime parsed))
        {
            return DateOnly.FromDateTime(parsed);
        }

        return DateTime.TryParse(trimmed, CultureInfo.CurrentCulture,
                   DateTimeStyles.AllowWhiteSpaces, out parsed)
            ? DateOnly.FromDateTime(parsed)
            : null;
    }

    /// <summary>True when the tracking number is a real one rather than free text.</summary>
    [JsonIgnore]
    public bool HasUsableTrackingNumber => IsUsableTrackingNumber(TrackingNumber);

    /// <summary>
    /// Syteline's tracking_number is free text. Alongside real carrier numbers it holds
    /// placeholders like COL, N/A, ICA TRUCK and "waiting on forwarder" — 2.3% of rows
    /// contain no digit at all. Indexing those would make one value match thousands of
    /// unrelated orders, so they are treated as absent.
    /// </summary>
    public static bool IsUsableTrackingNumber(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Any(char.IsDigit);
}

/// <summary>
/// A row from <c>SLCoAlls</c> — the customer order.
/// </summary>
/// <remarks>
/// <b>SLCoAlls, not SLCos.</b> SLCos is built over <c>co</c>, a site-filtered view, so it
/// returns nothing for an order belonging to a site other than the session's. SLCoAlls is
/// built over <c>co_all</c> and exposes SiteRef, which matters because shipments span all
/// twelve sites.
/// </remarks>
public sealed class CustomerOrderRow
{
    public static readonly string[] Properties =
    [
        "SiteRef", "CoNum", "CustNum", "CustSeq", "CustPo", "Stat"
    ];

    [JsonPropertyName("SiteRef")] public string? SiteRef { get; set; }
    [JsonPropertyName("CoNum")]   public string? CoNum { get; set; }
    [JsonPropertyName("CustPo")]  public string? CustPo { get; set; }
    [JsonPropertyName("Stat")]    public string? Stat { get; set; }
    [JsonPropertyName("CustSeq")] public int? CustSeq { get; set; }

    /// <summary>
    /// Raw value. Syteline space-pads customer numbers — sampled values include
    /// "  90160" — so compare and store through <see cref="CustNum"/>.
    /// </summary>
    [JsonPropertyName("CustNum")] public string? CustNumRaw { get; set; }

    // JsonIgnore is required, not cosmetic: without it this collides with CustNumRaw,
    // which already claims the "CustNum" name, and serialization throws.
    [JsonIgnore]
    public string? CustNum => CustNumRaw?.Trim();
}

/// <summary>
/// A row from <c>SLCustAddrs</c> — the ship-to name and address.
/// </summary>
/// <remarks>
/// <b>Unverified against a live IDO session.</b> SLCustAddrs is built over
/// <c>custaddr</c>, a site-filtered view, and <c>custaddr_mst</c> holds a row per site
/// per customer, so this may return nothing for an out-of-site ship-to. The obvious
/// site-agnostic alternative, IND_GlobalCustomerAlls over custaddr_mst, exposes the
/// address fields but no cust_num or cust_seq, so it cannot be queried by customer.
/// Resolve this against the pilot environment once Syteline credentials exist; the
/// packet does not depend on it, since the name is display-only.
/// </remarks>
public sealed class CustomerAddressRow
{
    public static readonly string[] Properties =
    [
        "CustNum", "CustSeq", "Name", "Addr_1", "Addr_2", "Addr_3", "Addr_4",
        "City", "State", "Zip", "Country", "CorpCust"
    ];

    [JsonPropertyName("CustNum")]  public string? CustNumRaw { get; set; }
    [JsonPropertyName("CustSeq")]  public int? CustSeq { get; set; }
    [JsonPropertyName("Name")]     public string? Name { get; set; }
    [JsonPropertyName("Addr_1")]   public string? Addr1 { get; set; }
    [JsonPropertyName("Addr_2")]   public string? Addr2 { get; set; }
    [JsonPropertyName("Addr_3")]   public string? Addr3 { get; set; }
    [JsonPropertyName("Addr_4")]   public string? Addr4 { get; set; }
    [JsonPropertyName("City")]     public string? City { get; set; }
    [JsonPropertyName("State")]    public string? State { get; set; }
    [JsonPropertyName("Zip")]      public string? Zip { get; set; }
    [JsonPropertyName("Country")]  public string? Country { get; set; }
    [JsonPropertyName("CorpCust")] public string? CorpCust { get; set; }

    [JsonIgnore]
    public string? CustNum => CustNumRaw?.Trim();
}
