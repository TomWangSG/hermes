namespace Hermes.Modules.Piyovi;

/// <summary>
/// The comma-separated Piyovi document types stored against a catalogue entry.
/// </summary>
public static class PiyoviTypeList
{
    /// <summary>Lower-cased, trimmed, de-duplicated, order kept.</summary>
    public static IEnumerable<string> Parse(string? stored) =>
        (stored ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => t.ToLowerInvariant())
            .Distinct();

    public static bool Contains(string? stored, string? piyoviType) =>
        !string.IsNullOrWhiteSpace(piyoviType)
        && Parse(stored).Contains(piyoviType.Trim().ToLowerInvariant());
}
