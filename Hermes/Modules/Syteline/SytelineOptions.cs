using System.ComponentModel.DataAnnotations;

namespace Hermes.Modules.Syteline;

/// <summary>
/// Connection and scope settings for the Syteline IDO REST service.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Username"/> and <see cref="Password"/> are a <b>Syteline application
/// account</b>, not a Windows or Active Directory account. The token endpoint is
/// <c>{BaseUrl}/token/{Config}/{Username}/{Password}</c>, which takes a Syteline user
/// and returns a token. <c>HQ_SECURITY\svc_hermes</c> is used for SQL, the document
/// store and the Windows service — it cannot authenticate here.
/// </para>
/// <para>
/// <b>The password must never be committed.</b> Supply it through user-secrets locally
/// and through environment or IIS configuration when deployed. LabelinatorAPI keeps its
/// Syteline password in <c>appsettings.Development.json</c> in source control; do not
/// copy that.
/// </para>
/// </remarks>
public sealed class SytelineOptions
{
    public const string SectionName = "Syteline";

    /// <summary>e.g. https://sl10-dev-db.ica.com/IDORequestService/ido</summary>
    [Required(AllowEmptyStrings = false)]
    public string BaseUrl { get; set; } = default!;

    /// <summary>The Syteline configuration name. Part of the token URL.</summary>
    public string Config { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    public string Username { get; set; } = default!;

    [Required(AllowEmptyStrings = false)]
    public string Password { get; set; } = default!;

    /// <summary>
    /// How long a token is reused before being refetched. Shorter than Syteline's own
    /// expiry on purpose; an expired token is also recovered from reactively.
    /// </summary>
    [Range(0.25, 24)]
    public double TokenLifetimeHours { get; set; } = 8;

    /// <summary>Empty means send the raw token; "Bearer" if a gateway requires it.</summary>
    public string AuthorizationScheme { get; set; } = string.Empty;

    [Range(5, 300)]
    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>Shipment types in scope. S and o are customer shipments.</summary>
    public string RefTypes { get; set; } = "S,o";

    /// <summary>
    /// Ship codes excluded from scope. COL is "Cust Collects" — the customer takes the
    /// goods themselves, so no document packet is produced.
    /// </summary>
    public string ExcludedShipCodes { get; set; } = "COL";

    public IdoNames Idos { get; set; } = new();

    public string[] RefTypeList() => Split(RefTypes);

    public string[] ExcludedShipCodeList() => Split(ExcludedShipCodes);

    private static string[] Split(string value) =>
        value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public sealed class IdoNames
    {
        public string ShipmentHeader { get; set; } = "IND_st_hdr_msts";
        public string CustomerOrder { get; set; } = "SLCos";
        public string CustomerAddress { get; set; } = "SLCustAddrs";

        /// <summary>
        /// The shipment's lines - which order line and release each shipped item came
        /// from. Sibling of the header IDO, so it follows the same naming.
        /// </summary>
        public string ShipmentItem { get; set; } = "IND_st_itm_msts";

        public IEnumerable<string> All()
        {
            yield return ShipmentHeader;
            yield return CustomerOrder;
            yield return CustomerAddress;
            yield return ShipmentItem;
        }
    }
}
