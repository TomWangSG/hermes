using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Hermes.Tests;

/// <summary>
/// Covers SRS R11's "Not required for this shipment": that a waiver unblocks the packet
/// it belongs to, that it is scoped to that packet alone, and that the decision stays
/// on the record.
/// </summary>
[TestClass]
public sealed class RequirementWaiverServiceTests
{
    private const string Cust = "9033502";
    private const string Site = "ECD";

    private string database = null!;

    [TestInitialize]
    public void Setup() => database = Guid.NewGuid().ToString();

    [TestMethod]
    public async Task Waive_TurnsAnOtherwiseBlockedPacketComplete()
    {
        // The whole point: the packet can be finished and sent without the document.
        Fixture f = await Fixture.CreateAsync(database);

        Checklist before = await f.Checklists.BuildAsync(f.Packet);
        Assert.IsFalse(before.IsComplete, "SDS is required and missing.");

        WaiverResult result = await f.Service.WaiveAsync(
            f.Packet.Id, f.Sds.Id, WaiverReason.NotApplicable, null, "dana");

        Assert.IsTrue(result.Ok, result.Error);

        Checklist after = await f.Checklists.BuildAsync(f.Packet);
        Assert.IsTrue(after.IsComplete);
        Assert.AreEqual(2, after.ResolvedRequiredCount, "One supplied, one waived.");
        Assert.AreEqual(1, after.SuppliedRequiredCount, "Only one has an actual file.");
        Assert.AreEqual(1, after.WaivedRequiredCount);
    }

    [TestMethod]
    public async Task Waive_MovesThePacketToGreenAndRecordsTheDecision()
    {
        Fixture f = await Fixture.CreateAsync(database);

        await f.Service.WaiveAsync(
            f.Packet.Id, f.Sds.Id, WaiverReason.CustomerConfirmed, "agreed with R. Patel", "dana");

        await using HermesContext check = f.Context();

        ShipmentPacket packet = await check.ShipmentPackets.SingleAsync();
        Assert.AreEqual(DocumentStatus.Green, packet.DocumentStatus);
        Assert.AreEqual(2, packet.SuppliedDocumentCount, "A waived requirement counts as resolved.");
        Assert.AreEqual(2, packet.RequiredDocumentCount);

        AuditEvent waived = await check.AuditEvents
            .SingleAsync(e => e.EventType == AuditEventType.RequirementWaived);

        Assert.AreEqual("dana", waived.ActedBy);
        Assert.AreEqual(f.Sds.Id, waived.DocumentTypeId);
        StringAssert.Contains(waived.Detail, "Customer confirmed not required");
        StringAssert.Contains(waived.Detail, "R. Patel", "The note belongs in the trail too.");
    }

    [TestMethod]
    public async Task Waive_AppliesToOneShipmentAndNotToTheCustomer()
    {
        // A waiver must never quietly become a configuration change.
        Fixture f = await Fixture.CreateAsync(database);

        await f.Service.WaiveAsync(f.Packet.Id, f.Sds.Id, WaiverReason.NotApplicable, null, "dana");

        await using HermesContext check = f.Context();

        CustomerDocumentRequirement requirement = await check.CustomerDocumentRequirements
            .SingleAsync(r => r.DocumentTypeId == f.Sds.Id);

        Assert.IsTrue(requirement.IsRequired, "The customer still requires SDS.");
        Assert.IsTrue(requirement.IsActive);

        // And a second shipment for the same customer is unaffected.
        ShipmentPacket other = await f.AddPacketAsync("MS99999999");
        Checklist otherChecklist = await f.Checklists.BuildAsync(other);

        Assert.IsFalse(otherChecklist.IsComplete, "The next shipment still needs its SDS.");
        Assert.AreEqual(0, otherChecklist.WaivedRequiredCount);
    }

    [TestMethod]
    public async Task Waive_RefusesADocumentThatAlreadyHasAFile()
    {
        // Waiving something supplied would record a decision nobody needed and leave the
        // file attached to a requirement marked skipped.
        Fixture f = await Fixture.CreateAsync(database);

        WaiverResult result = await f.Service.WaiveAsync(
            f.Packet.Id, f.Slip.Id, WaiverReason.NotApplicable, null, "dana");

        Assert.IsFalse(result.Ok);
        StringAssert.Contains(result.Error, "already has a file");
    }

    [TestMethod]
    public async Task Waive_RefusesToWaiveTwice()
    {
        Fixture f = await Fixture.CreateAsync(database);

        Assert.IsTrue((await f.Service.WaiveAsync(
            f.Packet.Id, f.Sds.Id, WaiverReason.NotApplicable, null, "dana")).Ok);

        WaiverResult again = await f.Service.WaiveAsync(
            f.Packet.Id, f.Sds.Id, WaiverReason.Other, null, "marcus");

        Assert.IsFalse(again.Ok);
        StringAssert.Contains(again.Error, "already marked");
    }

    [TestMethod]
    public async Task Waive_RefusesAReasonOutsideTheList()
    {
        Fixture f = await Fixture.CreateAsync(database);

        WaiverResult result = await f.Service.WaiveAsync(
            f.Packet.Id, f.Sds.Id, "BecauseISaidSo", null, "dana");

        Assert.IsFalse(result.Ok);
    }

    [TestMethod]
    public async Task Revoke_RestoresTheRequirementAndKeepsTheHistory()
    {
        Fixture f = await Fixture.CreateAsync(database);

        await f.Service.WaiveAsync(f.Packet.Id, f.Sds.Id, WaiverReason.NotApplicable, null, "dana");
        Assert.IsTrue((await f.Checklists.BuildAsync(f.Packet)).IsComplete);

        WaiverResult revoked = await f.Service.RevokeAsync(f.Packet.Id, f.Sds.Id, "marcus");
        Assert.IsTrue(revoked.Ok, revoked.Error);

        Checklist after = await f.Checklists.BuildAsync(f.Packet);
        Assert.IsFalse(after.IsComplete, "The document is required again.");
        Assert.AreEqual(0, after.WaivedRequiredCount);

        await using HermesContext check = f.Context();

        PacketRequirementWaiver waiver = await check.PacketRequirementWaivers.SingleAsync();
        Assert.IsFalse(waiver.IsActive, "The row stays, marked revoked.");
        Assert.AreEqual("marcus", waiver.RevokedBy);
        Assert.IsNotNull(waiver.RevokedOn);
        Assert.AreEqual("dana", waiver.WaivedBy, "Who waived it originally is not overwritten.");

        Assert.AreEqual(DocumentStatus.Yellow,
            (await check.ShipmentPackets.SingleAsync()).DocumentStatus);

        Assert.AreEqual(1, await check.AuditEvents
            .CountAsync(e => e.EventType == AuditEventType.RequirementWaiverRevoked));
    }

    [TestMethod]
    public async Task Revoke_RefusesWhenNothingIsWaived()
    {
        Fixture f = await Fixture.CreateAsync(database);

        WaiverResult result = await f.Service.RevokeAsync(f.Packet.Id, f.Sds.Id, "marcus");

        Assert.IsFalse(result.Ok);
        StringAssert.Contains(result.Error, "not currently marked");
    }

    [TestMethod]
    public async Task Waive_CanBeAppliedAgainAfterBeingRevoked()
    {
        // The unique index is filtered on the live row, so the history does not get in
        // the way of a second decision.
        Fixture f = await Fixture.CreateAsync(database);

        await f.Service.WaiveAsync(f.Packet.Id, f.Sds.Id, WaiverReason.NotApplicable, null, "dana");
        await f.Service.RevokeAsync(f.Packet.Id, f.Sds.Id, "marcus");

        WaiverResult second = await f.Service.WaiveAsync(
            f.Packet.Id, f.Sds.Id, WaiverReason.ByAgreement, "second time", "dana");

        Assert.IsTrue(second.Ok, second.Error);

        await using HermesContext check = f.Context();
        Assert.AreEqual(2, await check.PacketRequirementWaivers.CountAsync());
        Assert.AreEqual(1, await check.PacketRequirementWaivers.CountAsync(w => w.IsActive));
    }

    [TestMethod]
    public async Task Waive_ClearsARequirementThatHadNoRecipientConfigured()
    {
        // A waived document needs nobody to receive it, so it must stop forcing Red.
        Fixture f = await Fixture.CreateAsync(database, sdsHasRecipient: false);

        Checklist before = await f.Checklists.BuildAsync(f.Packet);
        Assert.IsTrue(before.Items.Single(i => i.DocumentTypeId == f.Sds.Id).HasNoRecipient);

        await f.Service.WaiveAsync(f.Packet.Id, f.Sds.Id, WaiverReason.NotApplicable, null, "dana");

        Checklist after = await f.Checklists.BuildAsync(f.Packet);
        Assert.IsFalse(after.Items.Single(i => i.DocumentTypeId == f.Sds.Id).HasNoRecipient);

        await using HermesContext check = f.Context();
        Assert.AreEqual(DocumentStatus.Green,
            (await check.ShipmentPackets.SingleAsync()).DocumentStatus,
            "Nothing is outstanding and nothing is unroutable, so the packet is ready.");
    }

    // ------------------------------------------------------------------ fixture

    private sealed class Fixture
    {
        public required IRequirementWaiverService Service { get; init; }
        public required IChecklistService Checklists { get; init; }
        public required ShipmentPacket Packet { get; init; }
        public required DocumentType Slip { get; init; }
        public required DocumentType Sds { get; init; }
        public required InMemoryFactory Factory { get; init; }

        public HermesContext Context() => Factory.CreateDbContext();

        /// <summary>
        /// Two required documents: PACKSLIP supplied, SDS missing. So the packet is
        /// incomplete until the SDS arrives or is set aside.
        /// </summary>
        public static async Task<Fixture> CreateAsync(string database, bool sdsHasRecipient = true)
        {
            InMemoryFactory factory = new(database);
            await using HermesContext seed = factory.CreateDbContext();

            DocumentType slip = Type("PACKSLIP", "Packing Slip", 10);
            DocumentType sds = Type("SDS", "Safety Data Sheet", 20);
            seed.DocumentTypes.AddRange(slip, sds);
            await seed.SaveChangesAsync();

            ShipmentPacket packet = NewPacket("MS01380272");
            seed.ShipmentPackets.Add(packet);

            foreach (DocumentType type in new[] { slip, sds })
            {
                seed.CustomerDocumentRequirements.Add(new CustomerDocumentRequirement
                {
                    CustNum = Cust, CustSeq = 1, SiteRef = Site, DocumentTypeId = type.Id,
                    IsRequired = true, IsActive = true, CreatedOn = DateTime.UtcNow, CreatedBy = "seed"
                });
            }

            seed.CustomerContacts.Add(Contact(slip.Id));
            if (sdsHasRecipient)
            {
                seed.CustomerContacts.Add(Contact(sds.Id));
            }
            await seed.SaveChangesAsync();

            seed.ShipmentDocuments.Add(new ShipmentDocument
            {
                PacketId = packet.Id, DocumentTypeId = slip.Id,
                OriginalFileName = "slip.pdf", StoredFileName = "slip.pdf", StoredPath = @"x\slip.pdf",
                FileExtension = ".pdf", ContentType = "application/pdf", FileSizeBytes = 1024,
                Source = DocumentSource.Uploaded, UploadedOn = DateTime.UtcNow, UploadedBy = "seed"
            });
            await seed.SaveChangesAsync();

            IChecklistService checklists =
                new ChecklistService(factory, NullLogger<ChecklistService>.Instance);
            IAuditService audit = new AuditService(factory, NullLogger<AuditService>.Instance);

            return new Fixture
            {
                Factory = factory,
                Packet = packet,
                Slip = slip,
                Sds = sds,
                Checklists = checklists,
                Service = new RequirementWaiverService(
                    factory,
                    new PacketStatusService(checklists, audit, NullLogger<PacketStatusService>.Instance),
                    audit,
                    NullLogger<RequirementWaiverService>.Instance)
            };
        }

        public async Task<ShipmentPacket> AddPacketAsync(string orderNumber)
        {
            await using HermesContext context = Factory.CreateDbContext();
            ShipmentPacket packet = NewPacket(orderNumber);
            context.ShipmentPackets.Add(packet);
            await context.SaveChangesAsync();
            return packet;
        }

        private static ShipmentPacket NewPacket(string orderNumber) => new()
        {
            SiteRef = Site,
            OrderNumber = orderNumber,
            ShipDate = new DateOnly(2024, 6, 13),
            CustNumSnapshot = Cust,
            CustSeqSnapshot = 1,
            DocumentStatus = DocumentStatus.Yellow,
            TransmissionStatus = TransmissionStatus.NotSent,
            CreatedOn = DateTime.UtcNow,
            CreatedBy = "seed"
        };

        private static DocumentType Type(string code, string name, int sort) => new()
        {
            Code = code, Name = name, SortOrder = sort, IsActive = true,
            CreatedOn = DateTime.UtcNow, CreatedBy = "seed"
        };

        private static CustomerContact Contact(int typeId) => new()
        {
            CustNum = Cust, CustSeq = 1, SiteRef = Site, DocumentTypeId = typeId,
            Email = "ap@example.com", RecipientType = RecipientType.To, IsActive = true,
            CreatedOn = DateTime.UtcNow, CreatedBy = "seed"
        };
    }

    private sealed class InMemoryFactory(string databaseName) : IDbContextFactory<HermesContext>
    {
        public HermesContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<HermesContext>()
                .UseInMemoryDatabase(databaseName)
                .Options);
    }
}
