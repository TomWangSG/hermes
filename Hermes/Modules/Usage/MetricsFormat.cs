using System.Globalization;
using System.Text;

namespace Hermes.Modules.Usage;

/// <summary>The ranges Admin &gt; Metrics offers, as in Garments.</summary>
public enum MetricsRange
{
    Last7, Last30, Last90, ThisMonth, LastMonth, ThisQuarter, LastQuarter, YearToDate, Last12Months
}

/// <param name="Text">"12%", "3.5 pts" or "from 0"; empty for no change.</param>
public sealed record MetricDelta(string Text, int Direction, MetricTone Tone);

public enum MetricTone { Neutral, Good, Bad }

/// <summary>
/// The page's arithmetic and wording, kept out of the component so it can be tested: date
/// ranges, value formats, the change on the previous period, and the plain-text summary
/// and CSV a stakeholder update can use as they are.
/// </summary>
public static class MetricsFormat
{
    public const MetricsRange DefaultRange = MetricsRange.Last30;

    public static string Label(MetricsRange range) => range switch
    {
        MetricsRange.Last7 => "Last 7 days",
        MetricsRange.Last30 => "Last 30 days",
        MetricsRange.Last90 => "Last 90 days",
        MetricsRange.ThisMonth => "This month",
        MetricsRange.LastMonth => "Last month",
        MetricsRange.ThisQuarter => "This quarter",
        MetricsRange.LastQuarter => "Last quarter",
        MetricsRange.YearToDate => "Year to date",
        MetricsRange.Last12Months => "Last 12 months",
        _ => range.ToString()
    };

    /// <summary>The inclusive first and last day of a range, as seen on <paramref name="today"/>.</summary>
    public static (DateTime From, DateTime To) Dates(MetricsRange range, DateTime today)
    {
        today = today.Date;
        DateTime monthStart = new(today.Year, today.Month, 1);
        DateTime quarterStart = new(today.Year, (today.Month - 1) / 3 * 3 + 1, 1);
        (DateTime, DateTime) DaysBack(int n) => (today.AddDays(1 - n), today);

        return range switch
        {
            MetricsRange.Last7 => DaysBack(7),
            MetricsRange.Last90 => DaysBack(90),
            MetricsRange.ThisMonth => (monthStart, today),
            MetricsRange.LastMonth => (monthStart.AddMonths(-1), monthStart.AddDays(-1)),
            MetricsRange.ThisQuarter => (quarterStart, today),
            MetricsRange.LastQuarter => (quarterStart.AddMonths(-3), quarterStart.AddDays(-1)),
            MetricsRange.YearToDate => (new DateTime(today.Year, 1, 1), today),
            MetricsRange.Last12Months => (today.AddYears(-1).AddDays(1), today),
            _ => DaysBack(30)
        };
    }

    public static string Value(MetricValue k, double? v)
    {
        if (v is not { } value)
        {
            return "—";
        }

        return k.Unit switch
        {
            // Two days and more reads better in days than as "61.5 h".
            MetricUnit.Hours => value < 48
                ? $"{value.ToString("0.#", CultureInfo.CurrentCulture)} h"
                : $"{(value / 24).ToString("0.#", CultureInfo.CurrentCulture)} days",
            MetricUnit.Percent => $"{value.ToString("0.#", CultureInfo.CurrentCulture)}%",
            _ => value.ToString("N0", CultureInfo.CurrentCulture)
        };
    }

    /// <summary>Change on the previous period: percent for counts and hours, points for a rate.</summary>
    public static MetricDelta? Delta(MetricValue k)
    {
        if (k.Current is not { } current || k.Previous is not { } previous)
        {
            return null;
        }

        double diff = current - previous;
        int direction = Math.Sign(diff);
        MetricTone tone = direction == 0 || k.UpIsGood is null ? MetricTone.Neutral
            : (direction > 0) == k.UpIsGood ? MetricTone.Good
            : MetricTone.Bad;

        string text = k.Unit == MetricUnit.Percent
            ? $"{Math.Abs(diff).ToString("0.#", CultureInfo.CurrentCulture)} pts"
            : previous == 0
                ? direction == 0 ? "0%" : $"from {Value(k, 0)}"
                : $"{Math.Round(Math.Abs(diff / previous) * 100):0}%";

        return new MetricDelta(text, direction, tone);
    }

    /// <summary>"No change", "Up 12%", "Down 3.5 pts".</summary>
    public static string Describe(MetricDelta d) =>
        d.Direction == 0 ? "No change" : $"{(d.Direction > 0 ? "Up" : "Down")} {d.Text}";

    public static string PreviousLabel(MetricsSummary s)
    {
        int days = (s.To - s.From).Days + 1;
        return $"previous {days} day{(days == 1 ? "" : "s")}";
    }

    public static string Day(DateTime d) => d.ToString("MMM d, yyyy", CultureInfo.CurrentCulture);

    public static string Period(TrendPoint p, MetricsGranularity g) => g switch
    {
        MetricsGranularity.Month => p.PeriodStart.ToString("MMM yyyy", CultureInfo.CurrentCulture),
        MetricsGranularity.Week => $"Week of {p.PeriodStart.ToString("MMM d", CultureInfo.CurrentCulture)}",
        _ => p.PeriodStart.ToString("MMM d", CultureInfo.CurrentCulture)
    };

    /// <summary>True when visit tracking began after the range started, so early days show none.</summary>
    public static bool TrackingIsPartial(MetricsSummary s) =>
        s.TrackingStartedAt is null || s.TrackingStartedAt.Value.Date > s.From;

    /// <summary>Plain text a stakeholder update can quote as it is.</summary>
    public static string SummaryText(MetricsSummary s)
    {
        StringBuilder text = new();
        text.AppendLine($"Hermes: {Day(s.From)} – {Day(s.To)} (compared with the {PreviousLabel(s)})");
        text.AppendLine();

        foreach (MetricValue k in s.Kpis.Where(k => k.Current is not null))
        {
            MetricDelta? d = Delta(k);
            string change = d is null ? "" : d.Direction == 0 ? ", no change" : $", {Describe(d).ToLowerInvariant()}";
            text.AppendLine($"• {k.Label}: {Value(k, k.Current)}{change}");
        }

        void Top(string title, IReadOnlyList<NamedCount> rows)
        {
            if (rows.Count == 0)
            {
                return;
            }

            text.AppendLine();
            text.AppendLine($"{title}: {string.Join(", ", rows.Take(3).Select(r => $"{r.Name} ({r.Count:N0})"))}");
        }

        Top("Most shipments by site", s.ShipmentsBySite);
        Top("Most shipments by customer", s.ShipmentsByCustomer);
        Top("Most-attached documents", s.DocumentsByType);

        if (s.TrackingStartedAt is { } started && started.Date > s.From)
        {
            text.AppendLine();
            text.AppendLine($"Visit tracking began {Day(started)}; visit figures cover only the days since.");
        }

        return text.ToString().TrimEnd();
    }

    /// <summary>
    /// The whole summary as one CSV, one titled block per Garments export sheet. CSV rather
    /// than Excel because Hermes carries no spreadsheet library, and Excel opens this as is.
    /// </summary>
    public static string Csv(MetricsSummary s)
    {
        StringBuilder csv = new();
        void Row(params object?[] cells) =>
            csv.AppendLine(string.Join(",", cells.Select(c => Cell(c))));

        Row("Metric", "This period", "Previous period", "Change");
        Row("Period", $"{s.From:yyyy-MM-dd} to {s.To:yyyy-MM-dd}", $"{s.PreviousFrom:yyyy-MM-dd} to {s.PreviousTo:yyyy-MM-dd}", null);
        foreach (MetricValue k in s.Kpis)
        {
            string label = k.Unit switch
            {
                MetricUnit.Hours => $"{k.Label} (hours)",
                MetricUnit.Percent => $"{k.Label} (%)",
                _ => k.Label
            };
            MetricDelta? d = Delta(k);
            Row(label, k.Current, k.Previous, d is null ? null : Describe(d));
        }

        if (s.TrackingStartedAt is { } started)
        {
            Row("Visit tracking started", started.ToString("yyyy-MM-dd"), null, null);
        }

        csv.AppendLine();
        Row("Period start", "Visits", "People", "Shipments opened", "Shipments sent");
        foreach (TrendPoint p in s.Trend)
        {
            Row(p.PeriodStart.ToString("yyyy-MM-dd"), p.Visits, p.People, p.Opened, p.Sent);
        }

        void Block(string title, string count, string users, IReadOnlyList<NamedCount> rows)
        {
            csv.AppendLine();
            Row(title, count, users);
            foreach (NamedCount r in rows)
            {
                Row(r.Name, r.Count, r.Users);
            }
        }

        Block("Site", "Shipments opened", "People", s.ShipmentsBySite);
        Block("Customer", "Shipments opened", "People", s.ShipmentsByCustomer);
        Block("Document", "Documents attached", "People", s.DocumentsByType);
        Block("Page", "Views", "People", s.Pages);
        Block("Feature", "Uses", "People", s.Features);

        return csv.ToString();
    }

    private static string Cell(object? value)
    {
        string text = value switch
        {
            null => "",
            double d => d.ToString(CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? ""
        };

        // A leading = + - or @ makes Excel evaluate the cell; customer names are free text.
        // Numbers are left alone, or a negative would arrive as text.
        if (value is string && text.Length > 0 && "=+-@".Contains(text[0]))
        {
            text = "'" + text;
        }

        return text.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{text.Replace("\"", "\"\"")}\"" : text;
    }
}
