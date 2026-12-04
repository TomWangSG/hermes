using System.ComponentModel.DataAnnotations;

namespace Indium.Piyovi;

/// <summary>
/// Where Piyovi is and how to authenticate to it.
/// </summary>
/// <remarks>
/// <para>
/// Nothing here is required. An application that has no Piyovi key yet - a server
/// whose app pool has not been given one - starts normally and reports Piyovi as not
/// configured, rather than failing on start for a feature it may not use.
/// </para>
/// <para>
/// Piyovi runs two environments with separate keys: live at <c>https://api.piyovi.io</c>
/// and UAT at <c>https://apiuat.piyovi.io</c>. A key from one is rejected by the other
/// with a 401. The UAT portal (<c>uat.piyovi.io</c>) is not the API.
/// </para>
/// </remarks>
public sealed class PiyoviOptions
{
    public const string SectionName = "Piyovi";

    /// <summary>The API host, e.g. <c>https://apiuat.piyovi.io</c>. No path.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Sent as <c>X-API-KEY</c>. A secret: user secrets locally, an app pool environment
    /// variable (<c>Piyovi__ApiKey</c>) on a server, never appsettings.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Sent on every request. Piyovi sits behind Cloudflare, which refuses some clients
    /// that do not identify themselves (error 1010), so this must never be blank.
    /// </summary>
    [Required]
    public string UserAgent { get; set; } = "Indium.Piyovi/1.0";

    [Range(5, 300)]
    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// Upper bound on shipments returned by one search, across pages. A search term
    /// matches partially, so a short one could otherwise walk the whole account.
    /// </summary>
    [Range(1, 1000)]
    public int MaxSearchResults { get; set; } = 100;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(ApiKey);
}
