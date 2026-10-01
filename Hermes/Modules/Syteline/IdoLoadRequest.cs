using System.Text;
using System.Web;

namespace Hermes.Modules.Syteline;

/// <summary>
/// A read-only IDO <c>load</c> request. Hermes never creates, updates, deletes or
/// invokes, so those shapes deliberately do not exist here.
/// </summary>
public sealed class IdoLoadRequest
{
    /// <summary>Properties to return. Always set one — an unbounded load is expensive.</summary>
    public string[]? Properties { get; init; }

    /// <summary>Build only with <see cref="IdoFilter"/>, never by concatenation.</summary>
    public string? Filter { get; init; }

    public string? OrderBy { get; init; }

    /// <summary>Row cap. Left null the service decides, which can be a very large page.</summary>
    public int? RecordCap { get; init; }

    public bool? Distinct { get; init; }

    public string? Bookmark { get; init; }

    /// <summary>
    /// Builds the query string for <c>GET /load/{ido}</c>.
    /// </summary>
    /// <remarks>
    /// Parameter names are <b>camelCase</b> and the service is case-sensitive:
    /// <c>orderBy</c>, <c>recordCap</c>, <c>readOnly</c>. Lowercase spellings are
    /// rejected with a bare 400 Bad Request and no useful message. Confirmed against
    /// IDORestServiceSwagger.json on the server; the LabelinatorAPI client this was
    /// modelled on uses the lowercase forms.
    /// </remarks>
    public string ToQueryString()
    {
        Dictionary<string, string> parts = [];

        if (Properties is { Length: > 0 })
        {
            parts.Add("properties", string.Join(',', Properties));
        }

        if (!string.IsNullOrWhiteSpace(Filter))
        {
            parts.Add("filter", Filter.Trim());
        }

        if (!string.IsNullOrWhiteSpace(OrderBy))
        {
            parts.Add("orderBy", OrderBy.Trim());
        }

        if (RecordCap is not null)
        {
            parts.Add("recordCap", RecordCap.Value.ToString());
        }

        if (Distinct is not null)
        {
            parts.Add("distinct", Distinct.Value ? "true" : "false");
        }

        if (!string.IsNullOrWhiteSpace(Bookmark))
        {
            parts.Add("bookmark", Bookmark.Trim());
        }

        // Hermes only ever reads, so say so on every request.
        parts.Add("readOnly", "true");

        StringBuilder sb = new("?");
        sb.Append(string.Join('&', parts.Select(p =>
            $"{HttpUtility.UrlEncode(p.Key)}={HttpUtility.UrlEncode(p.Value)}")));

        return sb.ToString();
    }
}
