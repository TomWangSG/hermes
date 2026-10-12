using System.Text;
using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Piyovi;
using Hermes.Modules.Services;
using Hermes.Modules.Storage;
using Indium.Piyovi;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Hermes.Tests;

/// <summary>
/// Which Piyovi documents a packet is offered, and what pulling one leaves behind.
/// </summary>
/// <remarks>
/// Piyovi is mocked; the database, the document store, the upload path and the label
/// renderer are real, because what matters is the file that ends up on the packet.
/// </remarks>
[TestClass]
public sealed class PiyoviRetrievalServiceTests
{
    private const string Order = "MS01415216";
    private static readonly DateOnly ShipDate = new(2025, 7, 8);

    private const string Zpl =
        "^XA^FO50,50^A0N,40,40^FDINDIUM^FS^FO50,120^BCN,100,Y,N,N^FD1Z2W50450329888905^FS^XZ";

    private string root = null!;
    private string database = null!;
    private readonly Mock<IPiyoviClient> piyovi = new();
    private List<PiyoviShipment> shipments = [];

    [TestInitialize]
    public void Setup()
    {
        root = Path.Combine(Path.GetTempPath(), "hermes-piyovi-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        database = Guid.NewGuid().ToString();

        piyovi.SetupGet(p => p.IsConfigured).Returns(true);
        piyovi.Setup(p => p.FindByOrderAsync(Order, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => shipments);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
    }

    [TestMethod]
    public async Task Find_OffersOnlyWhatTheChecklistAsksFor()
    {
        Seeded s = Seed(onChecklist: ["SHIPLBL"], mapped: ["SHIPLBL", "PACKSLIP"]);
        shipments = [Shipment(Label("l1"), Pdf("p1", "generic_ps"), Pdf("x1", "generic_sli"))];

        PiyoviOffer offer = await Service(s).FindAsync(s.PacketId);

        Assert.IsNull(offer.Error);
        Assert.AreEqual("l1", offer.Items.Single().DocumentId);
        Assert.AreEqual(2, offer.NotRequiredCount,
            "The packing slip maps to a type this customer does not need, and the SLI maps to nothing. "
            + "Neither could ever be sent, so neither is offered.");
    }

    [TestMethod]
    public async Task Find_AsksWhenTwoChecklistTypesTakeTheSameDocument()
    {
        Seeded s = Seed(onChecklist: ["COMMINV", "CCINV"], mapped: ["COMMINV", "CCINV"]);
        shipments = [Shipment(Pdf("c1", "generic_ci"))];

        PiyoviOfferItem item = (await Service(s).FindAsync(s.PacketId)).Items.Single();

        Assert.IsTrue(item.IsAmbiguous, "Hermes cannot tell a commercial invoice from a carrier invoice.");
        CollectionAssert.AreEquivalent(new[] { "COMMINV", "CCINV" }, item.Candidates.Select(c => c.Code).ToArray());
    }

    [TestMethod]
    public async Task Find_DoesNotAskWhenOnlyOneOfThemIsNeeded()
    {
        Seeded s = Seed(onChecklist: ["COMMINV"], mapped: ["COMMINV", "CCINV"]);
        shipments = [Shipment(Pdf("c1", "generic_ci"))];

        PiyoviOfferItem item = (await Service(s).FindAsync(s.PacketId)).Items.Single();

        Assert.IsFalse(item.IsAmbiguous);
        Assert.AreEqual("COMMINV", item.Candidates.Single().Code);
    }

    [TestMethod]
    public async Task Find_TicksThisShipDateAndLeavesAnotherUnticked()
    {
        Seeded s = Seed(onChecklist: ["SHIPLBL"], mapped: ["SHIPLBL"]);
        shipments =
        [
            // Late afternoon in Utica is already the next day in UTC.
            Shipment(new DateTimeOffset(2025, 7, 9, 1, 30, 0, TimeSpan.Zero), Label("today")),
            Shipment(new DateTimeOffset(2025, 7, 20, 15, 0, 0, TimeSpan.Zero), Label("later"))
        ];

        PiyoviOffer offer = await Service(s).FindAsync(s.PacketId);

        Assert.IsTrue(offer.Items.Single(i => i.DocumentId == "today").Preselected);
        Assert.IsFalse(offer.Items.Single(i => i.DocumentId == "later").Preselected,
            "An order that ships twice has a Piyovi shipment for each date; only one is this packet.");
    }

    [TestMethod]
    public async Task Find_IgnoresCanceledShipments()
    {
        Seeded s = Seed(onChecklist: ["SHIPLBL"], mapped: ["SHIPLBL"]);
        PiyoviShipment canceled = Shipment(Label("void"));
        canceled.StatusId = "canceled";
        shipments = [canceled];

        PiyoviOffer offer = await Service(s).FindAsync(s.PacketId);

        Assert.AreEqual(0, offer.Items.Count, "A canceled shipment's label is void.");
        Assert.AreEqual(0, offer.ShipmentCount);
    }

    [TestMethod]
    public async Task Find_ReportsAPiyoviFailureAsAMessage()
    {
        Seeded s = Seed(onChecklist: ["SHIPLBL"], mapped: ["SHIPLBL"]);
        piyovi.Setup(p => p.FindByOrderAsync(Order, true, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PiyoviException("Piyovi refused the API key."));

        PiyoviOffer offer = await Service(s).FindAsync(s.PacketId);

        Assert.AreEqual("Piyovi refused the API key.", offer.Error);
    }

    [TestMethod]
    public async Task Pull_FilesThePdfAsGeneratedFromPiyovi()
    {
        Seeded s = Seed(onChecklist: ["BOL"], mapped: ["BOL"]);
        shipments = [Shipment(Pdf("b1", "generic_bol", "BOL_123.pdf"))];

        PiyoviPullResult result = await Service(s).PullAsync(
            s.PacketId, [new PiyoviPullRequest("b1", s.TypeIds["BOL"])], "dana");

        Assert.AreEqual(0, result.Problems.Count, string.Join("; ", result.Problems));
        CollectionAssert.AreEqual(new[] { "BOL_123.pdf" }, result.Added.ToArray());

        await using HermesContext context = Context();
        ShipmentDocument stored = await context.ShipmentDocuments.SingleAsync();
        Assert.AreEqual(DocumentSource.Generated, stored.Source);
        Assert.AreEqual("Piyovi", stored.SourceSystem);
        Assert.AreEqual("dana", stored.UploadedBy, "The technician who pressed Add, not a system account.");
        Assert.AreEqual("%PDF-", Encoding.ASCII.GetString(File.ReadAllBytes(Path.Combine(root, stored.StoredPath)), 0, 5));
    }

    [TestMethod]
    public async Task Pull_ConvertsALabelToPdf()
    {
        Seeded s = Seed(onChecklist: ["SHIPLBL"], mapped: ["SHIPLBL"]);
        shipments = [Shipment(Label("l1"))];

        PiyoviPullResult result = await Service(s).PullAsync(
            s.PacketId, [new PiyoviPullRequest("l1", s.TypeIds["SHIPLBL"])], "dana");

        Assert.AreEqual(0, result.Problems.Count, string.Join("; ", result.Problems));

        await using HermesContext context = Context();
        ShipmentDocument stored = await context.ShipmentDocuments.SingleAsync();
        Assert.AreEqual(".pdf", stored.FileExtension);
        Assert.AreEqual("label_l1.pdf", stored.OriginalFileName);
        Assert.AreEqual("application/pdf", stored.ContentType);
        Assert.AreEqual("%PDF-", Encoding.ASCII.GetString(File.ReadAllBytes(Path.Combine(root, stored.StoredPath)), 0, 5));
    }

    [TestMethod]
    public async Task Pull_DoesNotPullTheSameLabelTwice()
    {
        // A re-rendered label is not byte-identical, so the upload's own duplicate check
        // would let a second copy through. The name Piyovi gave it is what catches it.
        Seeded s = Seed(onChecklist: ["SHIPLBL"], mapped: ["SHIPLBL"]);
        shipments = [Shipment(Label("l1"))];
        PiyoviRetrievalService service = Service(s);
        PiyoviPullRequest request = new("l1", s.TypeIds["SHIPLBL"]);

        await service.PullAsync(s.PacketId, [request], "dana");
        PiyoviOffer offer = await service.FindAsync(s.PacketId);
        PiyoviPullResult again = await service.PullAsync(s.PacketId, [request], "dana");

        Assert.IsTrue(offer.Items.Single().AlreadyAttached);
        Assert.IsFalse(offer.Items.Single().Preselected);
        Assert.AreEqual(0, again.Added.Count);
        StringAssert.Contains(again.Problems.Single(), "already attached");

        await using HermesContext context = Context();
        Assert.AreEqual(1, await context.ShipmentDocuments.CountAsync());
    }

    [TestMethod]
    public async Task Pull_RefusesATypeTheDocumentDoesNotMapTo()
    {
        // The screen only offers mapped types; this is the guard behind it.
        Seeded s = Seed(onChecklist: ["SHIPLBL", "BOL"], mapped: ["SHIPLBL", "BOL"]);
        shipments = [Shipment(Label("l1"))];

        PiyoviPullResult result = await Service(s).PullAsync(
            s.PacketId, [new PiyoviPullRequest("l1", s.TypeIds["BOL"])], "dana");

        Assert.AreEqual(0, result.Added.Count);
        Assert.AreEqual(1, result.Problems.Count);

        await using HermesContext context = Context();
        Assert.AreEqual(0, await context.ShipmentDocuments.CountAsync());
    }

    [TestMethod]
    public async Task Pull_ReportsADocumentThatHasGoneFromPiyovi()
    {
        Seeded s = Seed(onChecklist: ["SHIPLBL"], mapped: ["SHIPLBL"]);
        shipments = [];

        PiyoviPullResult result = await Service(s).PullAsync(
            s.PacketId, [new PiyoviPullRequest("l1", s.TypeIds["SHIPLBL"])], "dana");

        StringAssert.Contains(result.Problems.Single(), "no longer in Piyovi");
    }

    [TestMethod]
    public void IsAvailable_FollowsWhetherPiyoviIsConfigured()
    {
        piyovi.SetupGet(p => p.IsConfigured).Returns(false);

        Assert.IsFalse(Service(new Seeded(0, [], [])).IsAvailable);
    }

    // ---- fixture ----

    private sealed record Seeded(int PacketId, Dictionary<string, int> TypeIds, List<string> OnChecklist);

    private static readonly Dictionary<string, string> Mapping = new()
    {
        ["PACKSLIP"] = "generic_ps,custompackingslip",
        ["SHIPLBL"] = "carrier_label_46,carrier_label_48,generic_label_46",
        ["COMMINV"] = "generic_ci,doc_ci",
        ["CCINV"] = "generic_ci,doc_ci",
        ["BOL"] = "generic_bol,doc_bol"
    };

    private Seeded Seed(string[] onChecklist, string[] mapped)
    {
        using HermesContext context = Context();

        Dictionary<string, DocumentType> types = Mapping.Keys.ToDictionary(code => code, code => new DocumentType
        {
            Code = code,
            Name = code,
            SortOrder = 10,
            IsActive = true,
            PiyoviDocumentTypes = mapped.Contains(code) ? Mapping[code] : null,
            CreatedOn = DateTime.UtcNow,
            CreatedBy = "seed"
        });

        ShipmentPacket packet = new()
        {
            SiteRef = "ECD",
            OrderNumber = Order,
            ShipDate = ShipDate,
            CustNumSnapshot = "9033502",
            CustSeqSnapshot = 1,
            DocumentStatus = DocumentStatus.Yellow,
            TransmissionStatus = TransmissionStatus.NotSent,
            CreatedOn = DateTime.UtcNow,
            CreatedBy = "seed"
        };

        context.DocumentTypes.AddRange(types.Values);
        context.ShipmentPackets.Add(packet);
        context.SaveChanges();

        return new Seeded(packet.Id, types.ToDictionary(t => t.Key, t => t.Value.Id), [.. onChecklist]);
    }

    private PiyoviRetrievalService Service(Seeded seeded)
    {
        InMemoryFactory factory = new(database);

        // The checklist is the customer configuration's business and tested elsewhere;
        // here it is simply "these types".
        Mock<IChecklistService> checklists = new();
        checklists.Setup(c => c.BuildAsync(It.IsAny<ShipmentPacket>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new Checklist
            {
                ConfigurationMissing = false,
                Items = seeded.OnChecklist.Select(code => new ChecklistItem
                {
                    DocumentTypeId = seeded.TypeIds[code],
                    Code = code,
                    Name = code,
                    IsRequired = true,
                    Supplied = [],
                    RecipientContacts = []
                }).ToList()
            });

        DocumentStoreOptions storeOptions = new() { Root = root };

        DocumentService documents = new(
            factory,
            new FileSystemDocumentStore(Options.Create(storeOptions), NullLogger<FileSystemDocumentStore>.Instance),
            Options.Create(storeOptions),
            Mock.Of<IPacketStatusService>(),
            new AuditService(factory, NullLogger<AuditService>.Instance),
            NullLogger<DocumentService>.Instance);

        return new PiyoviRetrievalService(
            factory, checklists.Object, documents, piyovi.Object, new ZplLabelRenderer(),
            NullLogger<PiyoviRetrievalService>.Instance);
    }

    private static PiyoviShipment Shipment(params PiyoviDocument[] documents) =>
        Shipment(new DateTimeOffset(2025, 7, 8, 14, 0, 0, TimeSpan.Zero), documents);

    private static PiyoviShipment Shipment(DateTimeOffset shipped, params PiyoviDocument[] documents) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        IntegrationDocRefKey = "Order",
        IntegrationDocRefValue = Order,
        StatusId = "shipped",
        ShipmentDate = shipped,
        CarrierReferenceId = "1Z2W50450329888905",
        ShipmentInfo = new PiyoviShipmentInfo { Carrier = "UPS" },
        Documents = [.. documents]
    };

    private static PiyoviDocument Label(string id) => new()
    {
        DocumentId = id,
        DocumentName = $"label_{id}.zpl",
        DocumentType = "carrier_label_46",
        DocumentContentType = "BASE64",
        DocumentMimeType = "application/zpl",
        DocumentContent = Convert.ToBase64String(Encoding.UTF8.GetBytes(Zpl))
    };

    private static PiyoviDocument Pdf(string id, string type, string? name = null) => new()
    {
        DocumentId = id,
        DocumentName = name ?? $"{type}_{id}.pdf",
        DocumentType = type,
        DocumentContentType = "BASE64",
        DocumentMimeType = "application/pdf",
        DocumentContent = Convert.ToBase64String(Encoding.ASCII.GetBytes($"%PDF-1.4 {id}"))
    };

    private HermesContext Context() => new InMemoryFactory(database).CreateDbContext();

    private sealed class InMemoryFactory(string databaseName) : IDbContextFactory<HermesContext>
    {
        public HermesContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<HermesContext>()
                .UseInMemoryDatabase(databaseName)
                .Options);
    }
}
