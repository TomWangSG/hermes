using System.Globalization;

namespace Hermes.Modules.Syteline;

/// <summary>
/// Escape-by-construction helpers for IDO filter strings.
/// </summary>
/// <remarks>
/// Syteline evaluates these filters as SQL WHERE clauses server-side, so every string
/// literal must have embedded quotes doubled. Building filters only through here makes
/// forgetting that impossible. Carried over from LabelinatorAPI, where the same helper
/// exists because of a real injection defect (work item 12744) — do not concatenate
/// filter strings by hand.
/// </remarks>
public static class IdoFilter
{
    /// <summary>Single-quotes a string literal, doubling any embedded quotes.</summary>
    public static string Quote(string? value) => $"'{(value ?? string.Empty).Replace("'", "''")}'";

    public static string Eq(string property, string? value) => $"{property} = {Quote(value)}";

    public static string Eq(string property, long value) =>
        $"{property} = {value.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// Equality that tolerates the ERP's inconsistent casing — the same order appears as
    /// both MS14157580 and ms14157580.
    /// </summary>
    /// <remarks>
    /// This is plain equality, deliberately. Mongoose rejects <c>UPPER(...)</c> in a
    /// filter with <c>IllegalFilterException</c>, and it is unnecessary anyway: the
    /// filter is evaluated server-side against a case-insensitive collation, verified by
    /// matching <c>order_number = 'ms01380272'</c> against a row stored as
    /// <c>MS01380272</c>. Do not reintroduce a function call here.
    /// </remarks>
    public static string EqNoCase(string property, string? value) => Eq(property, value);

    /// <summary><c>property IN ('a','b')</c>. Returns null when the list is empty.</summary>
    public static string? In(string property, IReadOnlyCollection<string> values)
    {
        if (values.Count == 0)
        {
            return null;
        }

        return $"{property} IN ({string.Join(", ", values.Select(Quote))})";
    }

    /// <summary><c>property NOT IN ('a','b')</c>. Returns null when the list is empty.</summary>
    public static string? NotIn(string property, IReadOnlyCollection<string> values)
    {
        if (values.Count == 0)
        {
            return null;
        }

        return $"({property} IS NULL OR {property} NOT IN ({string.Join(", ", values.Select(Quote))}))";
    }

    /// <summary>Joins clauses with AND, skipping null or blank entries.</summary>
    public static string And(params string?[] clauses) =>
        string.Join(" AND ", clauses.Where(c => !string.IsNullOrWhiteSpace(c)));
}
