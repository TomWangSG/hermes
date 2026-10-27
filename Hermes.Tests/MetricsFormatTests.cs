using Hermes.Modules.Usage;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Hermes.Tests;

/// <summary>
/// The Metrics tab's arithmetic and wording: the ranges it offers, the change it claims, and
/// the page paths it counts.
/// </summary>
[TestClass]
public sealed class MetricsFormatTests
{
    private static readonly DateTime Today = new(2026, 11, 15);

    [TestMethod]
    [DataRow(MetricsRange.Last7, "2026-11-09", "2026-11-15")]
    [DataRow(MetricsRange.Last30, "2026-10-17", "2026-11-15")]
    [DataRow(MetricsRange.LastMonth, "2026-10-01", "2026-10-31")]
    [DataRow(MetricsRange.ThisQuarter, "2026-10-01", "2026-11-15")]
    [DataRow(MetricsRange.LastQuarter, "2026-07-01", "2026-09-30")]
    [DataRow(MetricsRange.YearToDate, "2026-01-01", "2026-11-15")]
    [DataRow(MetricsRange.Last12Months, "2025-11-16", "2026-11-15")]
    public void Dates_AreInclusiveCalendarRanges(MetricsRange range, string from, string to)
    {
        (DateTime f, DateTime t) = MetricsFormat.Dates(range, Today);

        Assert.AreEqual(DateTime.Parse(from), f);
        Assert.AreEqual(DateTime.Parse(to), t);
    }

    [TestMethod]
    public void Delta_IsPercentForCounts_AndPointsForARate()
    {
        MetricDelta count = MetricsFormat.Delta(new("x", "X", 12, 10, MetricUnit.Count, UpIsGood: true))!;
        Assert.AreEqual("Up 20%", MetricsFormat.Describe(count));
        Assert.AreEqual(MetricTone.Good, count.Tone);

        MetricDelta rate = MetricsFormat.Delta(new("x", "X", 90, 95.5, MetricUnit.Percent, UpIsGood: true))!;
        Assert.AreEqual("Down 5.5 pts", MetricsFormat.Describe(rate));
        Assert.AreEqual(MetricTone.Bad, rate.Tone);
    }

    [TestMethod]
    public void Delta_SlowerSendingIsBad_AndMoreShipmentsIsNeitherGoodNorBad()
    {
        Assert.AreEqual(MetricTone.Bad,
            MetricsFormat.Delta(new("x", "X", 30, 20, MetricUnit.Hours, UpIsGood: false))!.Tone);
        Assert.AreEqual(MetricTone.Neutral,
            MetricsFormat.Delta(new("x", "X", 30, 20, MetricUnit.Count))!.Tone);
    }

    [TestMethod]
    public void Delta_FromZeroSaysSo_RatherThanDividingByIt()
    {
        MetricDelta d = MetricsFormat.Delta(new("x", "X", 4, 0, MetricUnit.Count))!;
        Assert.AreEqual("Up from 0", MetricsFormat.Describe(d));
    }

    [TestMethod]
    public void Hours_ReadAsDaysFromTwoDaysUp()
    {
        MetricValue k = new("x", "X", null, null, MetricUnit.Hours);
        Assert.AreEqual("5.5 h", MetricsFormat.Value(k, 5.5));
        Assert.AreEqual("3 days", MetricsFormat.Value(k, 72));
        Assert.AreEqual("—", MetricsFormat.Value(k, null));
    }

    [TestMethod]
    public void Csv_QuotesCommas_AndDefusesFormulas_ButLeavesNegativesAsNumbers()
    {
        MetricsSummary s = new()
        {
            From = new(2026, 10, 1),
            To = new(2026, 10, 1),
            ShipmentsByCustomer = [new NamedCount("Acme, Inc.", 2, 1), new NamedCount("=HYPERLINK(\"x\")", 1, 1)],
            Kpis = [new MetricValue("x", "X", -1, 1, MetricUnit.Count)]
        };

        string csv = MetricsFormat.Csv(s);

        StringAssert.Contains(csv, "\"Acme, Inc.\",2,1");
        StringAssert.Contains(csv, "\"'=HYPERLINK(\"\"x\"\")\"");
        StringAssert.Contains(csv, "X,-1,1,");
    }

    [TestMethod]
    [DataRow("", "/")]
    [DataRow("dashboard", "/dashboard")]
    [DataRow("shipment/1042", "/shipment/{id}")]
    [DataRow("shipment/1042?tab=2#history", "/shipment/{id}")]
    [DataRow("guide#sending", "/guide")]
    [DataRow("admin/", "/admin")]
    public void PagePath_FoldsIdsAndDropsQueryAndFragment(string path, string expected)
    {
        Assert.AreEqual(expected, UsageTracker.PagePath(path));
    }
}
