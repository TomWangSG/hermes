using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Hermes.Tests;

/// <summary>
/// Covers the Red / Yellow / Green rule.
/// </summary>
/// <remarks>
/// The SRS defines Red and Yellow so that they overlap and says the rule may be
/// refined. The rule adopted, and what these tests pin down: <b>Yellow is the shipping
/// technician's own work, Red is anything they cannot clear by uploading.</b> That makes
/// the dashboard's Red count a count of escalations rather than of open packets.
/// </remarks>
[TestClass]
public sealed class PacketStatusServiceTests
{
    private const string Cust = "9033502";
    private const int Seq = 1;
    private const string Site = "ECD";

    [TestMethod]
    public void Derive_IsRedWhenNoConfigurationExists()
    {
        // Nobody has told Hermes what this customer needs. Only Customer Service can fix it.
        Checklist checklist = new() { Items = [], ConfigurationMissing = true };

        Assert.AreEqual(DocumentStatus.Red, NewService().Derive(checklist));
    }

    [TestMethod]
    public void Derive_IsRedWhenConfigurationExistsButNothingIsRequired()
    {
        // Completeness needs at least one required document, so distribution would
        // refuse this packet forever. Calling it Green would promise a Send button
        // that does not work.
        Checklist checklist = new()
        {
            Items = [Item("COMMINV", required: false, supplied: true, recipients: ["ap@example.com"])],
            ConfigurationMissing = false
        };

        Assert.AreEqual(DocumentStatus.Red, NewService().Derive(checklist));
    }

    [TestMethod]
    public void Derive_IsRedWhenARequiredDocumentHasNobodyToSendItTo()
    {
        // Uploading will never make this packet sendable; a recipient has to be configured.
        Checklist checklist = new()
        {
            Items =
            [
                Item("PACKSLIP", required: true, supplied: true, recipients: ["ap@example.com"]),
                Item("COA", required: true, supplied: true, recipients: [])
            ],
            ConfigurationMissing = false
        };

        Assert.AreEqual(DocumentStatus.Red, NewService().Derive(checklist));
    }

    [TestMethod]
    public void Derive_IsYellowWhileDocumentsAreStillToUpload()
    {
        // Nothing is wrong. This is the ordinary state of a packet being worked on, and
        // it must not read as an escalation.
        Checklist checklist = new()
        {
            Items =
            [
                Item("PACKSLIP", required: true, supplied: true, recipients: ["ap@example.com"]),
                Item("COA", required: true, supplied: false, recipients: ["quality@example.com"])
            ],
            ConfigurationMissing = false
        };

        Assert.AreEqual(DocumentStatus.Yellow, NewService().Derive(checklist));
    }

    [TestMethod]
    public void Derive_IsGreenOnceEveryRequiredDocumentIsPresent()
    {
        // An optional document left unsupplied does not hold the packet back.
        Checklist checklist = new()
        {
            Items =
            [
                Item("PACKSLIP", required: true, supplied: true, recipients: ["ap@example.com"]),
                Item("COMMINV", required: false, supplied: false, recipients: ["ap@example.com"])
            ],
            ConfigurationMissing = false
        };

        Assert.AreEqual(DocumentStatus.Green, NewService().Derive(checklist));
    }

    [TestMethod]
    public void Derive_PrefersRedOverGreenWhenAllDocumentsArePresentButOneHasNoRecipient()
    {
        // Complete on paper, undeliverable in practice. Reporting Green here is how a
        // packet reaches the end of the day looking finished and never leaves.
        Checklist checklist = new()
        {
            Items = [Item("COA", required: true, supplied: true, recipients: [])],
            ConfigurationMissing = false
        };

        Assert.AreEqual(DocumentStatus.Red, NewService().Derive(checklist));
    }

    [TestMethod]
    public async Task RefreshAsync_WritesTheDerivedValueOntoThePacket()
    {
        InMemoryFactory factory = new(Guid.NewGuid().ToString());
        await using HermesContext seed = factory.CreateDbContext();

        DocumentType slip = new()
        {
            Code = "PACKSLIP", Name = "Packing Slip", SortOrder = 10, IsActive = true,
            CreatedOn = DateTime.UtcNow, CreatedBy = "tester"
        };
        seed.DocumentTypes.Add(slip);
        await seed.SaveChangesAsync();

        ShipmentPacket packet = new()
        {
            SiteRef = Site,
            OrderNumber = "MS01380272",
            ShipDate = new DateOnly(2024, 6, 13),
            CustNumSnapshot = Cust,
            CustSeqSnapshot = Seq,
            DocumentStatus = DocumentStatus.Yellow,
            TransmissionStatus = TransmissionStatus.NotSent,
            CreatedOn = DateTime.UtcNow,
            CreatedBy = "tester"
        };
        seed.ShipmentPackets.Add(packet);

        seed.CustomerDocumentRequirements.Add(new CustomerDocumentRequirement
        {
            CustNum = Cust, CustSeq = Seq, SiteRef = Site, DocumentTypeId = slip.Id,
            IsRequired = true, IsActive = true, CreatedOn = DateTime.UtcNow, CreatedBy = "tester"
        });
        seed.CustomerContacts.Add(new CustomerContact
        {
            CustNum = Cust, CustSeq = Seq, SiteRef = Site, DocumentTypeId = slip.Id,
            Email = "ap@example.com", RecipientType = RecipientType.To, IsActive = true,
            CreatedOn = DateTime.UtcNow, CreatedBy = "tester"
        });
        await seed.SaveChangesAsync();

        IPacketStatusService service = new PacketStatusService(
            new ChecklistService(factory, NullLogger<ChecklistService>.Instance),
            new AuditService(factory, NullLogger<AuditService>.Instance),
                NullLogger<PacketStatusService>.Instance);

        // Nothing uploaded yet: configured, required, has a recipient - ordinary work.
        Assert.AreEqual(DocumentStatus.Yellow, await service.RefreshAsync(seed, packet, "tester"));

        seed.ShipmentDocuments.Add(new ShipmentDocument
        {
            PacketId = packet.Id, DocumentTypeId = slip.Id,
            OriginalFileName = "slip.pdf", StoredFileName = "slip.pdf", StoredPath = @"x\slip.pdf",
            FileExtension = ".pdf", ContentType = "application/pdf", FileSizeBytes = 1024,
            Source = DocumentSource.Uploaded, UploadedOn = DateTime.UtcNow, UploadedBy = "tester"
        });
        await seed.SaveChangesAsync();

        Assert.AreEqual(DocumentStatus.Green, await service.RefreshAsync(seed, packet, "tester"));
        await seed.SaveChangesAsync();

        await using HermesContext check = factory.CreateDbContext();
        Assert.AreEqual(DocumentStatus.Green,
            (await check.ShipmentPackets.SingleAsync()).DocumentStatus,
            "The derived value has to be persisted, not just returned.");

        Assert.AreEqual(TransmissionStatus.NotSent,
            (await check.ShipmentPackets.SingleAsync()).TransmissionStatus,
            "Collecting documents must never touch the transmission column.");
    }

    // ------------------------------------------------------------------ helpers

    private static IPacketStatusService NewService()
    {
        InMemoryFactory factory = new(Guid.NewGuid().ToString());
        return new PacketStatusService(
            new ChecklistService(factory, NullLogger<ChecklistService>.Instance),
            new AuditService(factory, NullLogger<AuditService>.Instance),
                NullLogger<PacketStatusService>.Instance);
    }

    private static ChecklistItem Item(
        string code, bool required, bool supplied, string[] recipients) => new()
    {
        DocumentTypeId = code.GetHashCode(),
        Code = code,
        Name = code,
        IsRequired = required,
        Supplied = supplied
            ? [new ShipmentDocument
              {
                  OriginalFileName = $"{code}.pdf", StoredFileName = $"{code}.pdf",
                  StoredPath = $@"x\{code}.pdf", FileExtension = ".pdf",
                  ContentType = "application/pdf", FileSizeBytes = 1,
                  Source = DocumentSource.Uploaded, UploadedBy = "tester"
              }]
            : [],
        RecipientContacts = recipients
            .Select(e => new ChecklistRecipient(e, null, RecipientType.To))
            .ToList()
    };

    private sealed class InMemoryFactory(string databaseName) : IDbContextFactory<HermesContext>
    {
        public HermesContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<HermesContext>()
                .UseInMemoryDatabase(databaseName)
                .Options);
    }
}
