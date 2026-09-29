using System.Text.Json.Serialization;

namespace Hermes.Modules.Syteline;

/// <summary>
/// The envelope a Syteline IDO <c>load</c> returns.
/// </summary>
public sealed class IdoCollection<T>
{
    [JsonPropertyName("Items")]
    public List<T> Items { get; set; } = [];

    /// <summary>Set when more rows exist; pass it back as <c>Bookmark</c> to page.</summary>
    [JsonPropertyName("Bookmark")]
    public string? Bookmark { get; set; }

    [JsonPropertyName("MoreRowsExist")]
    public bool MoreRowsExist { get; set; }

    /// <summary>
    /// Syteline reports failures in the body with a 200 status, so this has to be
    /// checked rather than relying on the HTTP status code alone.
    /// </summary>
    [JsonPropertyName("Message")]
    public string? Message { get; set; }

    [JsonPropertyName("Success")]
    public bool? Success { get; set; }
}
