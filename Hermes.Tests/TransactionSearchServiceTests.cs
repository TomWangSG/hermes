using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Hermes.Tests;

/// <summary>
/// Covers SRS R13 search: each criterion filters what it says it filters, blank fields
/// are ignored, and the result reports what it had to leave out.
/// </summary>
[TestClass]
public sealed class TransactionSearchServiceTests
{
    private string database = null!;

    [TestInitialize]
    public void Setup() => database = Guid.NewGuid().ToString();

    [TestMethod]
    public async Task Search_WithNoCriteriaReturnsEverythingNewestActivityFirst()
    {
        // The screen opens on this, so it has to be the useful ordering rather than
        // insertion order - a technician is nearly always after something touched today.
        using HermesContext seed = Context();
        Packet(seed, "MS001", modifiedOn: new DateTime(2026, 9, 1, 8, 0, 0, DateTimeKind.Utc));
        Packet(seed, "MS002", modifiedOn: new DateTime(2026, 9, 3, 8, 0, 0, DateTimeKind.Utc));
        Packet(seed, "MS003", modifiedOn: null);
        await seed.SaveChangesAsync();

        TransactionSearchResult result = await Service().SearchAsync(new TransactionSearchCriteria());

        Assert.AreEqual(3, result.TotalMatches);
        Assert.IsFalse(result.WasCapped);
        Assert.AreEqual("MS002", result.Rows[0].OrderNumber, "Most recently modified first.");
    }

    [TestMethod]
    public async Task Search_MatchesAPartialOrderNumber()
    {
        // Half-remembered numbers read off a label are the normal case.
        using HermesContext seed = Context();
        Packet(seed, "MS01380272");
        Packet(seed, "MS00014703");
        await seed.SaveChangesAsync();

        TransactionSearchResult result = await Service()
            .SearchAsync(new TransactionSearchCriteria { OrderNumber = "1380" });

        Assert.AreEqual("MS01380272", result.Rows.Single().OrderNumber);
    }

    [TestMethod]
    public async Task Search_FindsAPacketByOneOfItsTrackingNumbers()
    {
        using HermesContext seed = Context();
        ShipmentPacket target = Packet(seed, "MS001");
        await seed.SaveChangesAsync();

        seed.PacketTrackingNumbers.Add(new PacketTrackingNumber
        {
            PacketId = target.Id, TrackingNumber = "926284945139", ShipCode = "FDXG",
            SyncedOn = DateTime.UtcNow
        });
        seed.PacketTrackingNumbers.Add(new PacketTrackingNumber
        {
            PacketId = target.Id, TrackingNumber = "733876820170", ShipCode = "FXIP",
            SyncedOn = DateTime.UtcNow
        });
        Packet(seed, "MS002");
        await seed.SaveChangesAsync();

        TransactionSearchResult result = await Service()
            .SearchAsync(new TransactionSearchCriteria { TrackingNumber = "7338768" });

        Assert.AreEqual("MS001", result.Rows.Single().OrderNumber,
            "A packet must match on any of its tracking numbers, not just the first.");
        Assert.AreEqual(2, result.Rows.Single().TrackingNumbers.Count);
    }

    [TestMethod]
    public async Task Search_FiltersTheTwoStatusesIndependently()
    {
        // The whole point of splitting the column in v1.4. "Complete but not sent" is
        // the query that was previously inexpressible.
        using HermesContext seed = Context();
        Packet(seed, "COMPLETE-UNSENT", documents: DocumentStatus.Green, transmission: TransmissionStatus.NotSent);
        Packet(seed, "COMPLETE-SENT", documents: DocumentStatus.Green, transmission: TransmissionStatus.Sent);
        Packet(seed, "BLOCKED", documents: DocumentStatus.Red, transmission: TransmissionStatus.NotSent);
        await seed.SaveChangesAsync();

        TransactionSearchResult unsent = await Service().SearchAsync(new TransactionSearchCriteria
        {
            DocumentStatus = DocumentStatus.Green,
            TransmissionStatus = TransmissionStatus.NotSent
        });

        Assert.AreEqual("COMPLETE-UNSENT", unsent.Rows.Single().OrderNumber);

        TransactionSearchResult blocked = await Service()
            .SearchAsync(new TransactionSearchCriteria { DocumentStatus = DocumentStatus.Red });

        Assert.AreEqual("BLOCKED", blocked.Rows.Single().OrderNumber);
    }

    [TestMethod]
    public async Task Search_AppliesTheShipDateRangeInclusively()
    {
        using HermesContext seed = Context();
        Packet(seed, "BEFORE", shipDate: new DateOnly(2024, 6, 10));
        Packet(seed, "FIRST", shipDate: new DateOnly(2024, 6, 12));
        Packet(seed, "LAST", shipDate: new DateOnly(2024, 6, 14));
        Packet(seed, "AFTER", shipDate: new DateOnly(2024, 6, 16));
        await seed.SaveChangesAsync();

        TransactionSearchResult result = await Service().SearchAsync(new TransactionSearchCriteria
        {
            ShipDateFrom = new DateOnly(2024, 6, 12),
            ShipDateTo = new DateOnly(2024, 6, 14)
        });

        CollectionAssert.AreEquivalent(
            new[] { "FIRST", "LAST" },
            result.Rows.Select(r => r.OrderNumber).ToArray(),
            "Both ends of the range are inclusive.");
    }

    [TestMethod]
    public async Task Search_AcceptsOneEndOfTheDateRangeOnItsOwn()
    {
        using HermesContext seed = Context();
        Packet(seed, "OLD", shipDate: new DateOnly(2024, 6, 10));
        Packet(seed, "NEW", shipDate: new DateOnly(2024, 6, 20));
        await seed.SaveChangesAsync();

        TransactionSearchResult result = await Service()
            .SearchAsync(new TransactionSearchCriteria { ShipDateFrom = new DateOnly(2024, 6, 15) });

        Assert.AreEqual("NEW", result.Rows.Single().OrderNumber);
    }

    [TestMethod]
    public async Task Search_FindsPacketsHoldingAGivenDocumentTypeAndIgnoresRemovedFiles()
    {
        // "Which shipments have the certificate I need to re-issue?" - and a file that
        // was removed must not still answer yes.
        using HermesContext seed = Context();

        DocumentType coa = new()
        {
            Code = "COA", Name = "Certificate of Analysis", SortOrder = 10, IsActive = true,
            CreatedOn = DateTime.UtcNow, CreatedBy = "seed"
        };
        seed.DocumentTypes.Add(coa);

        ShipmentPacket holding = Packet(seed, "HOLDS-IT");
        ShipmentPacket removed = Packet(seed, "REMOVED-IT");
        Packet(seed, "NEVER-HAD-IT");
        await seed.SaveChangesAsync();

        seed.ShipmentDocuments.Add(Document(holding.Id, coa.Id, "coa.pdf", deleted: false));
        seed.ShipmentDocuments.Add(Document(removed.Id, coa.Id, "coa.pdf", deleted: true));
        await seed.SaveChangesAsync();

        TransactionSearchResult result = await Service()
            .SearchAsync(new TransactionSearchCriteria { DocumentTypeId = coa.Id });

        Assert.AreEqual("HOLDS-IT", result.Rows.Single().OrderNumber);
    }

    [TestMethod]
    public async Task Search_CombinesCriteriaRatherThanWideningTheResult()
    {
        using HermesContext seed = Context();
        Packet(seed, "MS001", site: "ECD", custNum: "9033502");
        Packet(seed, "MS002", site: "BPD", custNum: "9033502");
        Packet(seed, "MS003", site: "ECD", custNum: "9023603");
        await seed.SaveChangesAsync();

        TransactionSearchResult result = await Service()
            .SearchAsync(new TransactionSearchCriteria { SiteRef = "ECD", CustNum = "9033502" });

        Assert.AreEqual("MS001", result.Rows.Single().OrderNumber);
    }

    [TestMethod]
    public async Task Search_IgnoresBlankAndWhitespaceFields()
    {
        // An empty box must never become a filter, or a stray space returns nothing and
        // looks like missing data.
        using HermesContext seed = Context();
        Packet(seed, "MS001");
        await seed.SaveChangesAsync();

        TransactionSearchResult result = await Service().SearchAsync(new TransactionSearchCriteria
        {
            OrderNumber = "   ",
            CustNum = "",
            SiteRef = null
        });

        Assert.AreEqual(1, result.TotalMatches);
    }

    [TestMethod]
    public async Task Search_ReportsTheTotalWhenItReturnsFewerRowsThanMatched()
    {
        // A silently truncated list reads as a complete answer and sends someone looking
        // in the wrong place.
        using HermesContext seed = Context();
        for (int i = 0; i < 12; i++)
        {
            Packet(seed, $"MS{i:D3}");
        }
        await seed.SaveChangesAsync();

        TransactionSearchResult result = await Service()
            .SearchAsync(new TransactionSearchCriteria(), take: 5);

        Assert.AreEqual(12, result.TotalMatches);
        Assert.AreEqual(5, result.Rows.Count);
        Assert.IsTrue(result.WasCapped);
    }

    [TestMethod]
    public async Task Search_SurfacesTheStoredCompletionCountForTheGrid()
    {
        // The search does not count files. Working out how many documents a packet
        // REQUIRES means resolving configuration-scope precedence, which is in-memory
        // logic with no SQL equivalent, so PacketStatusService stores both numbers and
        // the grid reads them. See SQL\v1.6.
        using HermesContext seed = Context();

        ShipmentPacket packet = Packet(seed, "MS001");
        packet.RequiredDocumentCount = 5;
        packet.SuppliedDocumentCount = 3;
        await seed.SaveChangesAsync();

        TransactionSearchRow row = (await Service()
            .SearchAsync(new TransactionSearchCriteria())).Rows.Single();

        Assert.AreEqual(5, row.RequiredDocumentCount);
        Assert.AreEqual(3, row.SuppliedDocumentCount);
        Assert.AreEqual("3 of 5", row.Completion, "The SRS asks for this wording in the grid.");
    }

    // ------------------------------------------------------------------ summary

    [TestMethod]
    public async Task Summarise_PartitionsTheSetBothWays()
    {
        // A dashboard whose numbers do not add up is one nobody trusts. Each trio and
        // each quartet has to sum to the total.
        using HermesContext seed = Context();
        Packet(seed, "A", documents: DocumentStatus.Green, transmission: TransmissionStatus.Sent);
        Packet(seed, "B", documents: DocumentStatus.Green, transmission: TransmissionStatus.NotSent);
        Packet(seed, "C", documents: DocumentStatus.Yellow, transmission: TransmissionStatus.NotSent);
        Packet(seed, "D", documents: DocumentStatus.Red, transmission: TransmissionStatus.NotSent);
        Packet(seed, "E", documents: DocumentStatus.Green, transmission: TransmissionStatus.PartiallySent);
        Packet(seed, "F", documents: DocumentStatus.Green, transmission: TransmissionStatus.Failed);
        await seed.SaveChangesAsync();

        TransactionSummary s = await Service().SummariseAsync(new TransactionSearchCriteria());

        Assert.AreEqual(6, s.Total);
        Assert.AreEqual(6, s.Complete + s.Collecting + s.Blocked, "Document statuses must partition.");
        Assert.AreEqual(6, s.Sent + s.NotSent + s.PartlySent + s.Failed, "Transmission statuses must partition.");

        Assert.AreEqual(4, s.Complete);
        Assert.AreEqual(1, s.Collecting);
        Assert.AreEqual(1, s.Blocked);
        Assert.AreEqual(1, s.Sent);
        Assert.AreEqual(3, s.NotSent);
        Assert.AreEqual(1, s.PartlySent);
        Assert.AreEqual(1, s.Failed);
    }

    [TestMethod]
    public async Task Summarise_CountsReadyToSendAsCompleteAndUnsent()
    {
        // The figure that was inexpressible before v1.4 split the column.
        using HermesContext seed = Context();
        Packet(seed, "READY", documents: DocumentStatus.Green, transmission: TransmissionStatus.NotSent);
        Packet(seed, "GONE", documents: DocumentStatus.Green, transmission: TransmissionStatus.Sent);
        Packet(seed, "NOT-READY", documents: DocumentStatus.Yellow, transmission: TransmissionStatus.NotSent);
        await seed.SaveChangesAsync();

        TransactionSummary s = await Service().SummariseAsync(new TransactionSearchCriteria());

        Assert.AreEqual(1, s.ReadyToSend);
    }

    [TestMethod]
    public async Task Summarise_HonoursTheSameFiltersAsTheGrid()
    {
        // The KPIs and the rows have to describe one population, or the dashboard lies.
        using HermesContext seed = Context();
        Packet(seed, "ECD-1", site: "ECD", documents: DocumentStatus.Green);
        Packet(seed, "ECD-2", site: "ECD", documents: DocumentStatus.Red);
        Packet(seed, "BPD-1", site: "BPD", documents: DocumentStatus.Green);
        await seed.SaveChangesAsync();

        TransactionSearchCriteria criteria = new() { SiteRef = "ECD" };

        TransactionSummary s = await Service().SummariseAsync(criteria);
        TransactionSearchResult rows = await Service().SearchAsync(criteria);

        Assert.AreEqual(2, s.Total);
        Assert.AreEqual(s.Total, rows.TotalMatches, "The KPI total and the grid total are the same number.");
    }

    [TestMethod]
    public async Task Summarise_ReturnsZeroesRatherThanNothingWhenNoPacketMatches()
    {
        // Grouping over an empty set yields no row at all, which would otherwise come
        // back as null and blank the whole dashboard.
        using HermesContext seed = Context();
        Packet(seed, "MS001", site: "ECD");
        await seed.SaveChangesAsync();

        TransactionSummary s = await Service()
            .SummariseAsync(new TransactionSearchCriteria { SiteRef = "NOWHERE" });

        Assert.AreEqual(0, s.Total);
        Assert.AreEqual(0, s.Complete);
        Assert.AreEqual(0, s.ReadyToSend);
    }

    // ------------------------------------------------------------------ helpers

    private ITransactionSearchService Service() =>
        new TransactionSearchService(
            new InMemoryFactory(database), NullLogger<TransactionSearchService>.Instance);

    private HermesContext Context() => new InMemoryFactory(database).CreateDbContext();

    private static ShipmentPacket Packet(
        HermesContext context,
        string orderNumber,
        string site = "ECD",
        string custNum = "9033502",
        DateOnly? shipDate = null,
        string documents = DocumentStatus.Yellow,
        string transmission = TransmissionStatus.NotSent,
        DateTime? modifiedOn = null)
    {
        ShipmentPacket packet = new()
        {
            SiteRef = site,
            OrderNumber = orderNumber,
            ShipDate = shipDate ?? new DateOnly(2024, 6, 13),
            CustNumSnapshot = custNum,
            CustSeqSnapshot = 1,
            CustNameSnapshot = "Example Customer",
            DocumentStatus = documents,
            TransmissionStatus = transmission,
            CreatedOn = new DateTime(2026, 8, 1, 8, 0, 0, DateTimeKind.Utc),
            CreatedBy = "seed",
            ModifiedOn = modifiedOn
        };

        context.ShipmentPackets.Add(packet);
        return packet;
    }

    private static ShipmentDocument Document(int packetId, int typeId, string fileName, bool deleted) => new()
    {
        PacketId = packetId,
        DocumentTypeId = typeId,
        OriginalFileName = fileName,
        StoredFileName = fileName,
        StoredPath = $@"x\{fileName}",
        FileExtension = ".pdf",
        ContentType = "application/pdf",
        FileSizeBytes = 1024,
        Source = DocumentSource.Uploaded,
        UploadedOn = DateTime.UtcNow,
        UploadedBy = "seed",
        IsDeleted = deleted,
        DeletedOn = deleted ? DateTime.UtcNow : null,
        DeletedBy = deleted ? "seed" : null
    };

    private sealed class InMemoryFactory(string databaseName) : IDbContextFactory<HermesContext>
    {
        public HermesContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<HermesContext>()
                .UseInMemoryDatabase(databaseName)
                .Options);
    }
}
