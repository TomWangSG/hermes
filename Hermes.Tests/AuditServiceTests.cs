using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Services;
using Hermes.Modules.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Hermes.Tests;

/// <summary>
/// Covers the audit trail: that the events required by SRS 3.1 and R13 are actually
/// written, that they commit with the change they describe, and that nothing invents
/// an event for something that did not happen.
/// </summary>
[TestClass]
public sealed class AuditServiceTests
{
    private string root = null!;
    private string database = null!;

    [TestInitialize]
    public void Setup()
    {
        root = Path.Combine(Path.GetTempPath(), "hermes-audit-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        database = Guid.NewGuid().ToString();
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
    }

    [TestMethod]
    public void Record_RefusesAnEventTypeTheDatabaseWouldReject()
    {
        // The CHECK constraint would catch this at SaveChanges, by which point the
        // useful stack has gone and the whole operation fails for an obscure reason.
        InMemoryFactory factory = new(database);
        IAuditService audit = new AuditService(factory, NullLogger<AuditService>.Instance);

        using HermesContext context = factory.CreateDbContext();

        Assert.ThrowsExactly<ArgumentException>(() =>
            audit.Record(context, new AuditEntry { EventType = "Invented", ActedBy = "tester" }));
    }

    [TestMethod]
    public async Task Upload_RecordsTheUploadAndTheStatusChangeTogether()
    {
        (DocumentService documents, HermesContext context) = Build();
        (int packetId, int typeId) = Seed(context);

        await documents.UploadAsync(packetId, typeId, "slip.pdf", Content("hello"), 5, "dana");

        IReadOnlyList<AuditEvent> history = await Audit().ForPacketAsync(packetId);

        AuditEvent upload = history.Single(e => e.EventType == AuditEventType.DocumentUploaded);
        Assert.AreEqual("dana", upload.ActedBy);
        Assert.AreEqual(typeId, upload.DocumentTypeId);
        Assert.AreEqual(AuditResult.Success, upload.Result);
        StringAssert.Contains(upload.Detail, "slip.pdf");
        Assert.IsNotNull(upload.ShipmentDocumentId, "The event must point at the file it describes.");

        // The upload completed the packet, so the transition belongs in the same history.
        AuditEvent status = history.Single(e => e.EventType == AuditEventType.DocumentStatusChanged);
        StringAssert.Contains(status.Detail, "Green");
        Assert.AreEqual("dana", status.ActedBy, "The upload caused it, so it is attributed to the uploader.");
    }

    [TestMethod]
    public async Task Upload_RecordsARejectionSoAStalledPacketCanBeExplained()
    {
        // "Why is this shipment still open?" is the question the trail exists for, and a
        // refused upload leaves no other trace at all.
        (DocumentService documents, HermesContext context) = Build();
        (int packetId, int typeId) = Seed(context);

        await documents.UploadAsync(packetId, typeId, "cert.pdf", Content("same"), 4, "dana");
        await documents.UploadAsync(packetId, typeId, "cert-copy.pdf", Content("same"), 4, "dana");

        IReadOnlyList<AuditEvent> history = await Audit().ForPacketAsync(packetId);

        AuditEvent rejected = history.Single(e => e.EventType == AuditEventType.UploadRejected);
        Assert.AreEqual(AuditResult.Rejected, rejected.Result);
        StringAssert.Contains(rejected.Detail, "cert-copy.pdf");
        StringAssert.Contains(rejected.Detail, "already attached");
    }

    [TestMethod]
    public async Task Upload_RecordsNothingWhenValidationFailsBeforeThePacketIsKnown()
    {
        // An empty file is caught before anything about the shipment is loaded. Logging
        // every mistyped file dialog would bury the events that matter.
        //
        // This was an .exe until file types stopped being gated application-wide. The
        // boundary it pins has not moved: what is checked before the packet is read is
        // not audited, and what is checked after it - including the document type's own
        // file-type list - is.
        (DocumentService documents, HermesContext context) = Build();
        (int packetId, int typeId) = Seed(context);

        UploadResult result = await documents.UploadAsync(
            packetId, typeId, "empty.pdf", Content(""), declaredSize: 0, "dana");

        Assert.IsFalse(result.Ok);
        Assert.AreEqual(0, (await Audit().ForPacketAsync(packetId)).Count);
    }

    [TestMethod]
    public async Task Remove_RecordsTheRemovalAndTheStatusFallingBack()
    {
        (DocumentService documents, HermesContext context) = Build();
        (int packetId, int typeId) = Seed(context);

        UploadResult upload = await documents.UploadAsync(
            packetId, typeId, "slip.pdf", Content("hello"), 5, "dana");

        await documents.RemoveAsync(upload.Document!.Id, "marcus");

        IReadOnlyList<AuditEvent> history = await Audit().ForPacketAsync(packetId);

        AuditEvent removed = history.Single(e => e.EventType == AuditEventType.DocumentRemoved);
        Assert.AreEqual("marcus", removed.ActedBy);
        StringAssert.Contains(removed.Detail, "slip.pdf");

        // Two transitions now: Yellow to Green on upload, Green back to Yellow on removal.
        // Only an event log can show that - the column holds one value.
        List<AuditEvent> transitions = history
            .Where(e => e.EventType == AuditEventType.DocumentStatusChanged)
            .OrderBy(e => e.Id)
            .ToList();

        Assert.AreEqual(2, transitions.Count);
        StringAssert.Contains(transitions[0].Detail, "Yellow to Green");
        StringAssert.Contains(transitions[1].Detail, "Green to Yellow");
    }

    [TestMethod]
    public async Task History_ReadsNewestFirstAndBreaksTiesByOrderRecorded()
    {
        // Several events written in one transaction share a millisecond. Without the
        // tiebreak they come back in an arbitrary order and the story reads backwards.
        (DocumentService documents, HermesContext context) = Build();
        (int packetId, int typeId) = Seed(context);

        await documents.UploadAsync(packetId, typeId, "slip.pdf", Content("hello"), 5, "dana");

        IReadOnlyList<AuditEvent> history = await Audit().ForPacketAsync(packetId);

        CollectionAssert.AreEqual(
            history.OrderByDescending(e => e.OccurredOn).ThenByDescending(e => e.Id)
                   .Select(e => e.Id).ToArray(),
            history.Select(e => e.Id).ToArray());
    }

    [TestMethod]
    public async Task History_IsScopedToOnePacket()
    {
        (DocumentService documents, HermesContext context) = Build();
        (int firstPacket, int typeId) = Seed(context);

        ShipmentPacket other = new()
        {
            SiteRef = "ECD",
            OrderNumber = "MS99999999",
            ShipDate = new DateOnly(2024, 6, 14),
            CustNumSnapshot = "9033502",
            CustSeqSnapshot = 1,
            DocumentStatus = DocumentStatus.Yellow,
            TransmissionStatus = TransmissionStatus.NotSent,
            CreatedOn = DateTime.UtcNow,
            CreatedBy = "seed"
        };
        context.ShipmentPackets.Add(other);
        context.SaveChanges();

        await documents.UploadAsync(firstPacket, typeId, "slip.pdf", Content("hello"), 5, "dana");
        await documents.UploadAsync(other.Id, typeId, "other.pdf", Content("elsewhere"), 9, "dana");

        Assert.IsTrue((await Audit().ForPacketAsync(firstPacket)).All(e => e.PacketId == firstPacket));
        Assert.IsTrue((await Audit().ForPacketAsync(other.Id)).All(e => e.PacketId == other.Id));
    }

    [TestMethod]
    public async Task Recent_ReturnsEventsAcrossPacketsNewestFirst()
    {
        (DocumentService documents, HermesContext context) = Build();
        (int packetId, int typeId) = Seed(context);

        await documents.UploadAsync(packetId, typeId, "slip.pdf", Content("hello"), 5, "dana");

        IReadOnlyList<AuditEvent> recent = await Audit().RecentAsync();

        Assert.IsTrue(recent.Count > 0);
        Assert.AreEqual(recent.OrderByDescending(e => e.OccurredOn).ThenByDescending(e => e.Id).First().Id,
                        recent[0].Id);
    }

    // ------------------------------------------------------------------ helpers

    private IAuditService Audit() =>
        new AuditService(new InMemoryFactory(database), NullLogger<AuditService>.Instance);

    private (DocumentService, HermesContext) Build()
    {
        InMemoryFactory factory = new(database);
        FileSystemDocumentStore store = new(
            Options.Create(new DocumentStoreOptions { Root = root }),
            NullLogger<FileSystemDocumentStore>.Instance);

        IAuditService audit = new AuditService(factory, NullLogger<AuditService>.Instance);

        DocumentService service = new(
            factory, store,
            Options.Create(new DocumentStoreOptions { Root = root, MaxFileBytes = 26_214_400 }),
            new PacketStatusService(
                new ChecklistService(factory, NullLogger<ChecklistService>.Instance),
                audit,
                NullLogger<PacketStatusService>.Instance),
            audit,
            NullLogger<DocumentService>.Instance);

        return (service, factory.CreateDbContext());
    }

    /// <summary>One required document with a recipient, so uploading turns it Green.</summary>
    private static (int PacketId, int TypeId) Seed(HermesContext context)
    {
        DocumentType type = new()
        {
            Code = "PACKSLIP", Name = "Packing Slip", SortOrder = 10, IsActive = true,
            CreatedOn = DateTime.UtcNow, CreatedBy = "seed"
        };

        ShipmentPacket packet = new()
        {
            SiteRef = "ECD",
            OrderNumber = "MS01380272",
            ShipDate = new DateOnly(2024, 6, 13),
            CustNumSnapshot = "9033502",
            CustSeqSnapshot = 1,
            DocumentStatus = DocumentStatus.Yellow,
            TransmissionStatus = TransmissionStatus.NotSent,
            CreatedOn = DateTime.UtcNow,
            CreatedBy = "seed"
        };

        context.DocumentTypes.Add(type);
        context.ShipmentPackets.Add(packet);
        context.SaveChanges();

        context.CustomerDocumentRequirements.Add(new CustomerDocumentRequirement
        {
            CustNum = "9033502", CustSeq = 1, SiteRef = "ECD", DocumentTypeId = type.Id,
            IsRequired = true, IsActive = true, CreatedOn = DateTime.UtcNow, CreatedBy = "seed"
        });
        context.CustomerContacts.Add(new CustomerContact
        {
            CustNum = "9033502", CustSeq = 1, SiteRef = "ECD", DocumentTypeId = type.Id,
            Email = "ap@example.com", RecipientType = RecipientType.To, IsActive = true,
            CreatedOn = DateTime.UtcNow, CreatedBy = "seed"
        });
        context.SaveChanges();

        return (packet.Id, type.Id);
    }

    private static MemoryStream Content(string text) =>
        new(System.Text.Encoding.UTF8.GetBytes(text));

    private sealed class InMemoryFactory(string databaseName) : IDbContextFactory<HermesContext>
    {
        public HermesContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<HermesContext>()
                .UseInMemoryDatabase(databaseName)
                .Options);
    }
}
