using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Piyovi;
using Hermes.Modules.Usage;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Hermes.Tests;

/// <summary>
/// Covers Admin &gt; Metrics: that each figure counts what its label says, in the right
/// period, and that "nothing measured" stays distinct from zero.
/// </summary>
[TestClass]
public sealed class MetricsServiceTests
{
    private static readonly DateTime From = new(2026, 10, 1);
    private static readonly DateTime To = new(2026, 10, 10);

    private InMemoryFactory factory = null!;
    private MetricsService service = null!;

    [TestInitialize]
    public void Setup()
    {
        factory = new InMemoryFactory(Guid.NewGuid().ToString());
        service = new MetricsService(factory);
    }

    [TestMethod]
    public async Task ComparesWithTheSameLengthPeriodJustBefore()
    {
        MetricsSummary s = await service.GetSummaryAsync(From, To);

        Assert.AreEqual(new DateTime(2026, 9, 21), s.PreviousFrom);
        Assert.AreEqual(new DateTime(2026, 9, 30), s.PreviousTo);
        Assert.AreEqual(10, s.Trend.Count, "Ten days at day granularity is ten points.");
    }

    [TestMethod]
    public async Task VisitFigures_AreNullBeforeTrackingStarted_NotZero()
    {
        // Tracking began inside the current range, so the previous period was never measured.
        await Seed(db => db.UsageEvents.Add(View("ana", Guid.NewGuid(), From.AddDays(2))));

        MetricsSummary s = await service.GetSummaryAsync(From, To);
        MetricValue visits = Kpi(s, MetricsService.Visits);

        Assert.AreEqual(1d, visits.Current);
        Assert.IsNull(visits.Previous, "A period before tracking began must read as unmeasured.");
        Assert.IsNull(MetricsFormat.Delta(visits), "No change can be claimed against an unmeasured period.");
    }

    [TestMethod]
    public async Task Visits_CountCircuits_AndPeople_CountAccountsIgnoringCase()
    {
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        await Seed(db => db.UsageEvents.AddRange(
            View("HQ\\ana", first, From.AddHours(9)),
            View("HQ\\ana", first, From.AddHours(9.5), "/shipment/{id}"),
            View("hq\\ANA", second, From.AddDays(1)),
            View("HQ\\ben", Guid.NewGuid(), From.AddDays(1))));

        MetricsSummary s = await service.GetSummaryAsync(From, To);

        Assert.AreEqual(3d, Kpi(s, MetricsService.Visits).Current);
        Assert.AreEqual(2d, Kpi(s, MetricsService.People).Current);
        Assert.AreEqual(4d, Kpi(s, MetricsService.PageViews).Current);
    }

    [TestMethod]
    public async Task Pages_AreLabelled_AndSharedLabelsMerge()
    {
        await Seed(db => db.UsageEvents.AddRange(
            View("ana", Guid.NewGuid(), From, "/shipment/{id}"),
            View("ana", Guid.NewGuid(), From, "/admin"),
            View("ben", Guid.NewGuid(), From, "/admin/customer-config"),
            View("ben", Guid.NewGuid(), From, "/somewhere-new")));

        MetricsSummary s = await service.GetSummaryAsync(From, To);

        Assert.AreEqual(2, s.Pages.Single(p => p.Name == "Admin").Count);
        Assert.AreEqual(1, s.Pages.Single(p => p.Name == "Shipment").Count);
        Assert.IsTrue(s.Pages.Any(p => p.Name == "/somewhere-new"), "An unlisted path is shown as it is.");
    }

    [TestMethod]
    public async Task ShipmentsSent_CountsAPacketOnceAndOnlyInThePeriodOfItsFirstSend()
    {
        await Seed(db =>
        {
            ShipmentPacket early = Packet(1, From.AddDays(-5));
            ShipmentPacket now = Packet(2, From.AddDays(1));
            db.ShipmentPackets.AddRange(early, now);

            // Packet 1: first sent before the range, resent inside it - not a new send.
            db.EmailSends.AddRange(
                Send(1, From.AddDays(-4), SendStatus.Sent),
                Send(1, From.AddDays(2), SendStatus.Sent),
                // Packet 2: failed, then sent twice in the range - counted once.
                Send(2, From.AddDays(1).AddHours(2), SendStatus.Failed),
                Send(2, From.AddDays(1).AddHours(6), SendStatus.Sent),
                Send(2, From.AddDays(3), SendStatus.Sent));
        });

        MetricsSummary s = await service.GetSummaryAsync(From, To);

        Assert.AreEqual(1d, Kpi(s, "sent").Current);
        Assert.AreEqual(1d, Kpi(s, "sent").Previous);
        Assert.AreEqual(6d, Kpi(s, "hoursToSend").Current, "Opened at midnight, first sent at 06:00.");
    }

    [TestMethod]
    public async Task EmailDelivery_IgnoresQueued_AndIsNullWhenNothingFinished()
    {
        await Seed(db =>
        {
            db.ShipmentPackets.Add(Packet(1, From));
            db.EmailSends.AddRange(
                Send(1, From.AddDays(1), SendStatus.Sent),
                Send(1, From.AddDays(1), SendStatus.Sent),
                Send(1, From.AddDays(1), SendStatus.Sent),
                Send(1, From.AddDays(1), SendStatus.Failed),
                Send(1, From.AddDays(1), SendStatus.Queued));
        });

        MetricsSummary s = await service.GetSummaryAsync(From, To);

        Assert.AreEqual(75d, Kpi(s, "delivery").Current);
        Assert.IsNull(Kpi(s, "delivery").Previous, "Nothing was sent before, which is not 0% delivered.");
    }

    [TestMethod]
    public async Task Documents_SplitOutPiyovi_AndRankByType()
    {
        await Seed(db =>
        {
            db.ShipmentPackets.Add(Packet(1, From));
            db.DocumentTypes.AddRange(
                new DocumentType { Id = 1, Code = "PACKSLIP", Name = "Packing Slip", CreatedBy = "seed" },
                new DocumentType { Id = 2, Code = "COA", Name = "Certificate of Analysis", CreatedBy = "seed" });
            db.ShipmentDocuments.AddRange(
                Document(1, 1, From.AddDays(1), PiyoviRetrievalService.SourceSystem),
                Document(2, 2, From.AddDays(1), null),
                Document(3, 2, From.AddDays(2), null),
                Document(4, 2, From.AddDays(-2), null));
        });

        MetricsSummary s = await service.GetSummaryAsync(From, To);

        Assert.AreEqual(3d, Kpi(s, "documents").Current);
        Assert.AreEqual(1d, Kpi(s, "documents").Previous);
        Assert.AreEqual(1d, Kpi(s, "piyovi").Current);
        Assert.AreEqual("Certificate of Analysis", s.DocumentsByType[0].Name);
        Assert.AreEqual(2, s.DocumentsByType[0].Count);
    }

    [TestMethod]
    public async Task Customers_ShowTheNameWhenThereIsOne()
    {
        await Seed(db =>
        {
            ShipmentPacket named = Packet(1, From);
            named.CustNameSnapshot = "Acme Corp ";
            db.ShipmentPackets.AddRange(named, Packet(2, From));
        });

        MetricsSummary s = await service.GetSummaryAsync(From, To);

        CollectionAssert.AreEquivalent(
            new[] { "Acme Corp", "9033502" },
            s.ShipmentsByCustomer.Select(c => c.Name).ToArray());
    }

    [TestMethod]
    public async Task Granularity_FollowsTheLengthOfTheRange()
    {
        Assert.AreEqual(MetricsGranularity.Day, (await service.GetSummaryAsync(From, From.AddDays(61))).Granularity);
        Assert.AreEqual(MetricsGranularity.Week, (await service.GetSummaryAsync(From, From.AddDays(89))).Granularity);
        Assert.AreEqual(MetricsGranularity.Month, (await service.GetSummaryAsync(From, From.AddDays(400))).Granularity);
    }

    [TestMethod]
    public async Task RefusesABackwardsRange()
    {
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => service.GetSummaryAsync(To, From));
    }

    private async Task Seed(Action<HermesContext> seed)
    {
        await using HermesContext db = factory.CreateDbContext();
        seed(db);
        await db.SaveChangesAsync();
    }

    private static MetricValue Kpi(MetricsSummary s, string key) => s.Kpis.Single(k => k.Key == key);

    private static UsageEvent View(string user, Guid visit, DateTime on, string name = "/") => new()
    {
        UserName = user, VisitId = visit, OccurredOn = on, EventType = UsageEventType.PageView, Name = name
    };

    private static ShipmentPacket Packet(int id, DateTime created) => new()
    {
        Id = id,
        SiteRef = "ECD",
        OrderNumber = $"MS{id:00000000}",
        ShipDate = DateOnly.FromDateTime(created),
        CustNumSnapshot = "9033502",
        CustSeqSnapshot = 1,
        CreatedOn = created,
        CreatedBy = "ana"
    };

    private static EmailSend Send(int packetId, DateTime on, string status) => new()
    {
        PacketId = packetId, SentOn = on, Status = status, SentBy = "ana", AttemptNumber = 1, SendBatch = 1
    };

    private static ShipmentDocument Document(int id, int typeId, DateTime on, string? source) => new()
    {
        Id = id,
        PacketId = 1,
        DocumentTypeId = typeId,
        OriginalFileName = $"{id}.pdf",
        StoredFileName = $"{id}.pdf",
        StoredPath = $"x/{id}.pdf",
        FileExtension = ".pdf",
        ContentType = "application/pdf",
        UploadedOn = on,
        UploadedBy = "ana",
        SourceSystem = source
    };

    private sealed class InMemoryFactory(string databaseName) : IDbContextFactory<HermesContext>
    {
        public HermesContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<HermesContext>()
                .UseInMemoryDatabase(databaseName)
                .Options);
    }
}
