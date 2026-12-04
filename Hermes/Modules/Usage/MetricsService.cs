using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Piyovi;

namespace Hermes.Modules.Usage;

/// <summary>
/// The key figures for a date range, each beside the same-length period just before it, for
/// Admin &gt; Metrics and its export. Visit figures come from UsageEvent; shipment figures
/// from the shipment tables, so they cover Hermes's whole history.
/// </summary>
public sealed class MetricsSummary
{
    /// <summary>First day of the range.</summary>
    public DateTime From { get; init; }

    /// <summary>Last day of the range, inclusive.</summary>
    public DateTime To { get; init; }

    public DateTime PreviousFrom { get; init; }
    public DateTime PreviousTo { get; init; }

    /// <summary>The size of each <see cref="Trend"/> point.</summary>
    public MetricsGranularity Granularity { get; init; }

    /// <summary>
    /// When the first visit was recorded; null before any. Visit figures for a period that
    /// ends before this are null rather than zero, since nothing was being counted then.
    /// </summary>
    public DateTime? TrackingStartedAt { get; init; }

    public IReadOnlyList<MetricValue> Kpis { get; init; } = [];
    public IReadOnlyList<TrendPoint> Trend { get; init; } = [];

    /// <summary>Count is shipments opened; Users is the people who opened them.</summary>
    public IReadOnlyList<NamedCount> ShipmentsBySite { get; init; } = [];

    /// <summary>Count is shipments opened; Users is the people who opened them.</summary>
    public IReadOnlyList<NamedCount> ShipmentsByCustomer { get; init; } = [];

    /// <summary>Count is documents attached; Users is the people who attached them.</summary>
    public IReadOnlyList<NamedCount> DocumentsByType { get; init; } = [];

    /// <summary>Count is page views; Users is distinct people.</summary>
    public IReadOnlyList<NamedCount> Pages { get; init; } = [];

    /// <summary>Count is times used; Users is distinct people.</summary>
    public IReadOnlyList<NamedCount> Features { get; init; } = [];
}

public enum MetricsGranularity { Day, Week, Month }

public enum MetricUnit { Count, Hours, Percent }

/// <summary>
/// One headline figure. A null value means there is nothing to measure (no visits tracked
/// yet, nothing sent) rather than zero.
/// </summary>
/// <param name="UpIsGood">
/// Whether a rise is good news; null when it is neither, as with more shipments opened.
/// </param>
public sealed record MetricValue(
    string Key, string Label, double? Current, double? Previous, MetricUnit Unit, bool? UpIsGood = null)
{
    /// <summary>True for the visit figures, which have their own section on the page.</summary>
    public bool IsUsage => Key is MetricsService.Visits or MetricsService.People or MetricsService.PageViews;
}

public sealed record TrendPoint(DateTime PeriodStart, int Visits, int People, int Opened, int Sent);

public sealed record NamedCount(string Name, int Count, int Users);

public interface IMetricsService
{
    Task<MetricsSummary> GetSummaryAsync(DateTime from, DateTime to, CancellationToken ct = default);
}

/// <summary>
/// Read-only reporting over UsageEvent and the shipment tables. Ported from Garments'
/// MetricsService: every figure is computed for the requested range and for the same number
/// of days just before it, so the page can say "up 12% on the previous 30 days".
/// </summary>
public sealed class MetricsService(IDbContextFactory<HermesContext> contextFactory) : IMetricsService
{
    public const int TopListSize = 10;

    /// <summary>The longest range the page offers is a year; three leaves room.</summary>
    public const int MaxDays = 1096;

    public const string Visits = "visits";
    public const string People = "people";
    public const string PageViews = "pageViews";

    // The routes in Pages/; a path not listed here is shown as-is.
    private static readonly Dictionary<string, string> PageNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["/"] = "Find a Shipment",
        ["/shipment/{id}"] = "Shipment",
        ["/dashboard"] = "Dashboard",
        ["/transactions"] = "Transactions",
        ["/admin"] = "Admin",
        ["/admin/customer-config"] = "Admin",
        ["/guide"] = "User Guide",
    };

    private static readonly Dictionary<string, string> FeatureNames = new(StringComparer.OrdinalIgnoreCase)
    {
        [TrackedFeature.MetricsExport] = "Export metrics",
        [TrackedFeature.MetricsCopySummary] = "Copy metrics summary",
    };

    public async Task<MetricsSummary> GetSummaryAsync(DateTime from, DateTime to, CancellationToken ct = default)
    {
        from = from.Date;
        to = to.Date;
        int days = (to - from).Days + 1;
        if (days is < 1 or > MaxDays)
        {
            throw new ArgumentOutOfRangeException(nameof(to),
                $"The range must run forwards and be at most {MaxDays} days.");
        }

        DateTime prevFrom = from.AddDays(-days);
        DateTime end = to.AddDays(1);
        bool InCurrent(DateTime d) => d >= from && d < end;
        bool InPrevious(DateTime d) => d >= prevFrom && d < from;

        await using HermesContext db = await contextFactory.CreateDbContextAsync(ct);

        // ── Visits (UsageEvent) ──
        DateTime? trackingStartedAt = await db.UsageEvents.MinAsync(e => (DateTime?)e.OccurredOn, ct);

        // One row per person per visit per day: small enough to count every way in memory.
        var visits = await db.UsageEvents
            .Where(e => e.EventType == UsageEventType.PageView && e.OccurredOn >= prevFrom && e.OccurredOn < end)
            .Select(e => new { Day = e.OccurredOn.Date, e.VisitId, e.UserName })
            .Distinct()
            .ToListAsync(ct);
        int pageViews = await db.UsageEvents.CountAsync(
            e => e.EventType == UsageEventType.PageView && e.OccurredOn >= from && e.OccurredOn < end, ct);
        int previousPageViews = await db.UsageEvents.CountAsync(
            e => e.EventType == UsageEventType.PageView && e.OccurredOn >= prevFrom && e.OccurredOn < from, ct);
        var usageByName = await db.UsageEvents
            .Where(e => e.OccurredOn >= from && e.OccurredOn < end)
            .GroupBy(e => new { e.EventType, e.Name })
            .Select(g => new
            {
                g.Key.EventType,
                g.Key.Name,
                Count = g.Count(),
                Users = g.Select(e => e.UserName).Distinct().Count()
            })
            .ToListAsync(ct);

        // A period is measured only if tracking had started before it ended.
        bool currentTracked = trackingStartedAt < end;
        bool previousTracked = trackingStartedAt < from;

        // ── Shipments ──
        var opened = await db.ShipmentPackets
            .Where(p => p.CreatedOn >= prevFrom && p.CreatedOn < end)
            .Select(p => new { p.Id, p.CreatedOn, p.CreatedBy, p.SiteRef, p.CustNumSnapshot, p.CustNameSnapshot })
            .ToListAsync(ct);

        // Every attempt in either period, Queued ones aside: they have not finished, so
        // they are neither a delivery nor a failure yet.
        var sends = await db.EmailSends
            .Where(s => s.SentOn >= prevFrom && s.SentOn < end && s.Status != SendStatus.Queued)
            .Select(s => new { s.PacketId, s.SentOn, s.Status })
            .ToListAsync(ct);

        // When each packet was FIRST sent, whatever the range, so a resend in this period is
        // not counted as a shipment going out for the first time.
        var sentPacketIds = sends.Where(s => s.Status == SendStatus.Sent).Select(s => s.PacketId).Distinct().ToList();
        var firstSends = await db.EmailSends
            .Where(s => s.Status == SendStatus.Sent && sentPacketIds.Contains(s.PacketId))
            .GroupBy(s => s.PacketId)
            .Select(g => new { PacketId = g.Key, FirstSent = g.Min(s => s.SentOn) })
            .ToListAsync(ct);
        Dictionary<int, DateTime> openedOn = await db.ShipmentPackets
            .Where(p => sentPacketIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, p => p.CreatedOn, ct);
        var firstSent = firstSends
            .Where(f => f.FirstSent >= prevFrom && f.FirstSent < end)
            .Select(f => new { f.PacketId, f.FirstSent, Opened = openedOn.GetValueOrDefault(f.PacketId, f.FirstSent) })
            .ToList();

        var documents = await db.ShipmentDocuments
            .Where(d => d.UploadedOn >= prevFrom && d.UploadedOn < end)
            .Select(d => new { d.UploadedOn, d.UploadedBy, d.SourceSystem, TypeName = d.DocumentType!.Name })
            .ToListAsync(ct);

        List<DateTime> waivers = await db.PacketRequirementWaivers
            .Where(w => w.WaivedOn >= prevFrom && w.WaivedOn < end)
            .Select(w => w.WaivedOn)
            .ToListAsync(ct);

        double? AverageHoursToSend(Func<DateTime, bool> inPeriod)
        {
            List<double> hours = firstSent.Where(f => inPeriod(f.FirstSent))
                .Select(f => (f.FirstSent - f.Opened).TotalHours)
                .ToList();
            return hours.Count == 0 ? null : Math.Round(hours.Average(), 1);
        }

        double? DeliveryRate(Func<DateTime, bool> inPeriod)
        {
            var finished = sends.Where(s => inPeriod(s.SentOn)).ToList();
            return finished.Count == 0
                ? null
                : Math.Round(100.0 * finished.Count(s => s.Status == SendStatus.Sent) / finished.Count, 1);
        }

        static double? Usage(bool tracked, double value) => tracked ? value : null;
        var currentVisits = visits.Where(v => InCurrent(v.Day)).ToList();
        var previousVisits = visits.Where(v => InPrevious(v.Day)).ToList();
        int Count<T>(IEnumerable<T> rows, Func<T, DateTime> on, Func<DateTime, bool> inPeriod) =>
            rows.Count(r => inPeriod(on(r)));

        List<MetricValue> kpis =
        [
            new(Visits, "Visits",
                Usage(currentTracked, currentVisits.Select(v => v.VisitId).Distinct().Count()),
                Usage(previousTracked, previousVisits.Select(v => v.VisitId).Distinct().Count()),
                MetricUnit.Count, UpIsGood: true),
            new(People, "People who used Hermes",
                Usage(currentTracked, currentVisits.Select(v => v.UserName).Distinct(StringComparer.OrdinalIgnoreCase).Count()),
                Usage(previousTracked, previousVisits.Select(v => v.UserName).Distinct(StringComparer.OrdinalIgnoreCase).Count()),
                MetricUnit.Count, UpIsGood: true),
            new(PageViews, "Page views",
                Usage(currentTracked, pageViews), Usage(previousTracked, previousPageViews),
                MetricUnit.Count, UpIsGood: true),
            new("opened", "Shipments opened",
                Count(opened, p => p.CreatedOn, InCurrent), Count(opened, p => p.CreatedOn, InPrevious), MetricUnit.Count),
            new("sent", "Shipments sent to customers",
                Count(firstSent, f => f.FirstSent, InCurrent), Count(firstSent, f => f.FirstSent, InPrevious), MetricUnit.Count),
            new("documents", "Documents attached",
                Count(documents, d => d.UploadedOn, InCurrent), Count(documents, d => d.UploadedOn, InPrevious), MetricUnit.Count),
            new("piyovi", "Documents pulled from Piyovi",
                documents.Count(d => InCurrent(d.UploadedOn) && d.SourceSystem == PiyoviRetrievalService.SourceSystem),
                documents.Count(d => InPrevious(d.UploadedOn) && d.SourceSystem == PiyoviRetrievalService.SourceSystem),
                MetricUnit.Count),
            new("waived", "Documents marked not required",
                Count(waivers, w => w, InCurrent), Count(waivers, w => w, InPrevious), MetricUnit.Count),
            new("hoursToSend", "Average time from opening a shipment to sending it",
                AverageHoursToSend(InCurrent), AverageHoursToSend(InPrevious), MetricUnit.Hours, UpIsGood: false),
            new("delivery", "Emails delivered",
                DeliveryRate(InCurrent), DeliveryRate(InPrevious), MetricUnit.Percent, UpIsGood: true),
        ];

        // ── Trend over the range ──
        MetricsGranularity granularity = days <= 62 ? MetricsGranularity.Day
            : days <= 366 ? MetricsGranularity.Week
            : MetricsGranularity.Month;
        DateTime Bucket(DateTime d) => granularity switch
        {
            MetricsGranularity.Day => d.Date,
            MetricsGranularity.Week => d.Date.AddDays(-(((int)d.DayOfWeek + 6) % 7)),
            _ => new DateTime(d.Year, d.Month, 1),
        };
        DateTime Next(DateTime b) => granularity switch
        {
            MetricsGranularity.Day => b.AddDays(1),
            MetricsGranularity.Week => b.AddDays(7),
            _ => b.AddMonths(1),
        };
        var visitsByBucket = currentVisits.ToLookup(v => Bucket(v.Day));
        var openedByBucket = opened.Where(p => InCurrent(p.CreatedOn)).ToLookup(p => Bucket(p.CreatedOn));
        var sentByBucket = firstSent.Where(f => InCurrent(f.FirstSent)).ToLookup(f => Bucket(f.FirstSent));
        List<TrendPoint> trend = [];
        for (DateTime b = Bucket(from); b < end; b = Next(b))
        {
            var v = visitsByBucket[b];
            trend.Add(new TrendPoint(
                // The first week or month can start before the range; label it by the range's start.
                b < from ? from : b,
                v.Select(x => x.VisitId).Distinct().Count(),
                v.Select(x => x.UserName).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                openedByBucket[b].Count(),
                sentByBucket[b].Count()));
        }

        // ── Breakdowns for the range ──
        var currentOpened = opened.Where(p => InCurrent(p.CreatedOn)).ToList();
        static List<NamedCount> Ranked<T>(IEnumerable<T> rows, Func<T, string> name, Func<T, string> who, int? take = null)
        {
            IEnumerable<NamedCount> ranked = rows
                .GroupBy(name)
                .Select(g => new NamedCount(g.Key, g.Count(), g.Select(who).Distinct(StringComparer.OrdinalIgnoreCase).Count()))
                .OrderByDescending(x => x.Count).ThenBy(x => x.Name);
            return (take is { } n ? ranked.Take(n) : ranked).ToList();
        }

        // Two raw names can share a label ("/admin" and "/admin/customer-config"); people
        // are counted per raw name, so the larger of the two is a floor rather than an
        // exact distinct count.
        List<NamedCount> UsageList(string eventType, Dictionary<string, string> names) => usageByName
            .Where(u => u.EventType == eventType)
            .GroupBy(u => names.GetValueOrDefault(u.Name) ?? u.Name)
            .Select(g => new NamedCount(g.Key, g.Sum(u => u.Count), g.Max(u => u.Users)))
            .OrderByDescending(x => x.Count).ThenBy(x => x.Name)
            .ToList();

        // The name when Syteline gave one, else the number; a packet whose order never
        // resolved to a customer has neither.
        static string CustomerName(string? name, string? number) =>
            !string.IsNullOrWhiteSpace(name) ? name.Trim()
            : !string.IsNullOrWhiteSpace(number) ? number.Trim()
            : "Unresolved customer";

        return new MetricsSummary
        {
            From = from,
            To = to,
            PreviousFrom = prevFrom,
            PreviousTo = from.AddDays(-1),
            Granularity = granularity,
            TrackingStartedAt = trackingStartedAt,
            Kpis = kpis,
            Trend = trend,
            ShipmentsBySite = Ranked(currentOpened, p => p.SiteRef, p => p.CreatedBy),
            ShipmentsByCustomer = Ranked(currentOpened,
                p => CustomerName(p.CustNameSnapshot, p.CustNumSnapshot),
                p => p.CreatedBy, TopListSize),
            DocumentsByType = Ranked(documents.Where(d => InCurrent(d.UploadedOn)), d => d.TypeName, d => d.UploadedBy),
            Pages = UsageList(UsageEventType.PageView, PageNames),
            Features = UsageList(UsageEventType.Feature, FeatureNames),
        };
    }
}
