using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Hermes.Tests;

/// <summary>
/// Covers requirement resolution: which configuration scope wins, per-document
/// recipients, and what "complete" means.
/// </summary>
[TestClass]
public sealed class ChecklistServiceTests
{
    private const string Cust = "9033502";
    private const int Seq = 1;
    private const string Site = "ECD";

    private static ShipmentPacket Packet() => new()
    {
        Id = 1,
        SiteRef = Site,
        OrderNumber = "MS01380272",
        ShipDate = new DateOnly(2024, 6, 13),
        CustNumSnapshot = Cust,
        CustSeqSnapshot = Seq,
        DocumentStatus = DocumentStatus.Yellow,
        TransmissionStatus = TransmissionStatus.NotSent,
        CreatedBy = "tester"
    };

    [TestMethod]
    public async Task Build_ReportsMissingConfigurationRatherThanAnEmptyList()
    {
        // A blank checklist and "nobody configured this" are different conditions, and
        // only the second is actionable.
        (ChecklistService service, _) = NewService();

        Checklist checklist = await service.BuildAsync(Packet());

        Assert.IsTrue(checklist.ConfigurationMissing);
        Assert.AreEqual(0, checklist.Items.Count);
        Assert.IsFalse(checklist.IsComplete, "Missing configuration must never read as complete.");
    }

    [TestMethod]
    public async Task Build_PrefersTheMostSpecificScopeAndReplacesTheBroaderOne()
    {
        // The agreed rule: an exact ship-to match REPLACES the customer default rather
        // than merging, so a ship-to needing fewer documents can be configured.
        (ChecklistService service, HermesContext seed) = NewService();

        DocumentType packingSlip = AddType(seed, "PACKSLIP", "Packing Slip", 10);
        DocumentType usmca = AddType(seed, "USMCA", "USMCA", 20);
        DocumentType coa = AddType(seed, "COA", "Certificate of Analysis", 30);

        // Broad: all sites, all ship-tos - three documents.
        AddRequirement(seed, packingSlip, custSeq: null, site: null);
        AddRequirement(seed, usmca, custSeq: null, site: null);
        AddRequirement(seed, coa, custSeq: null, site: null);

        // Specific: this site and ship-to - only one document.
        AddRequirement(seed, packingSlip, custSeq: Seq, site: Site);

        await seed.SaveChangesAsync();

        Checklist checklist = await service.BuildAsync(Packet());

        Assert.AreEqual(1, checklist.Items.Count, "The specific scope must replace, not merge.");
        Assert.AreEqual("PACKSLIP", checklist.Items[0].Code);
        StringAssert.Contains(checklist.ResolvedScope!, "ship-to 1");
    }

    [TestMethod]
    public async Task Build_FallsBackToTheCustomerDefaultWhenTheShipToHasNoRowsOfItsOwn()
    {
        (ChecklistService service, HermesContext seed) = NewService();

        DocumentType packingSlip = AddType(seed, "PACKSLIP", "Packing Slip", 10);
        AddRequirement(seed, packingSlip, custSeq: null, site: null);
        await seed.SaveChangesAsync();

        Checklist checklist = await service.BuildAsync(Packet());

        Assert.AreEqual(1, checklist.Items.Count);
        StringAssert.Contains(checklist.ResolvedScope!, "all sites");
    }

    [TestMethod]
    public async Task Build_RoutesEachDocumentToItsOwnRecipientsPlusTheCatchAll()
    {
        // Recipients are per document: the packing slip and the invoice for one customer
        // go to different people, and a null DocumentTypeId means "receives everything".
        (ChecklistService service, HermesContext seed) = NewService();

        DocumentType packingSlip = AddType(seed, "PACKSLIP", "Packing Slip", 10);
        DocumentType invoice = AddType(seed, "COMMINV", "Commercial Invoice", 20);

        AddRequirement(seed, packingSlip, Seq, Site);
        AddRequirement(seed, invoice, Seq, Site);

        AddContact(seed, packingSlip, "receiving@example.com");
        AddContact(seed, invoice, "ap@example.com");
        AddContact(seed, documentType: null, "archive@example.com");   // catch-all

        await seed.SaveChangesAsync();

        Checklist checklist = await service.BuildAsync(Packet());

        ChecklistItem slip = checklist.Items.Single(i => i.Code == "PACKSLIP");
        ChecklistItem inv = checklist.Items.Single(i => i.Code == "COMMINV");

        CollectionAssert.AreEquivalent(
            new[] { "receiving@example.com", "archive@example.com" }, slip.Recipients.ToArray());
        CollectionAssert.AreEquivalent(
            new[] { "ap@example.com", "archive@example.com" }, inv.Recipients.ToArray());

        Assert.IsFalse(inv.Recipients.Contains("receiving@example.com"),
            "A document must not pick up another document's recipients.");
    }

    [TestMethod]
    public async Task Build_FlagsARequiredDocumentWithNoRecipient()
    {
        // Blocks distribution, so it is surfaced on the checklist rather than at send time.
        (ChecklistService service, HermesContext seed) = NewService();

        DocumentType packingSlip = AddType(seed, "PACKSLIP", "Packing Slip", 10);
        AddRequirement(seed, packingSlip, Seq, Site);
        await seed.SaveChangesAsync();

        Checklist checklist = await service.BuildAsync(Packet());

        Assert.IsTrue(checklist.Items[0].HasNoRecipient);
    }

    [TestMethod]
    public async Task Build_ExcludesOptionalDocumentsFromTheRequiredCount()
    {
        (ChecklistService service, HermesContext seed) = NewService();

        DocumentType required = AddType(seed, "PACKSLIP", "Packing Slip", 10);
        DocumentType optional = AddType(seed, "CUSTOMDOC", "Custom Document", 20);

        AddRequirement(seed, required, Seq, Site);
        AddRequirement(seed, optional, Seq, Site, isRequired: false);
        await seed.SaveChangesAsync();

        Checklist checklist = await service.BuildAsync(Packet());

        Assert.AreEqual(2, checklist.Items.Count);
        Assert.AreEqual(1, checklist.RequiredCount, "An optional document must not gate completion.");
    }

    [TestMethod]
    public async Task Build_IsCompleteOnlyWhenEveryRequiredDocumentIsSupplied()
    {
        (ChecklistService service, HermesContext seed) = NewService();

        DocumentType slip = AddType(seed, "PACKSLIP", "Packing Slip", 10);
        DocumentType invoice = AddType(seed, "COMMINV", "Commercial Invoice", 20);
        AddRequirement(seed, slip, Seq, Site);
        AddRequirement(seed, invoice, Seq, Site);

        seed.ShipmentPackets.Add(Packet());
        await seed.SaveChangesAsync();

        // One of two supplied.
        seed.ShipmentDocuments.Add(Document(slip.Id));
        await seed.SaveChangesAsync();

        Checklist partial = await service.BuildAsync(Packet());
        Assert.IsFalse(partial.IsComplete);
        Assert.AreEqual(1, partial.SuppliedRequiredCount);
        Assert.AreEqual("COMMINV", partial.Missing.Single().Code);

        // Both supplied.
        seed.ShipmentDocuments.Add(Document(invoice.Id));
        await seed.SaveChangesAsync();

        Checklist complete = await service.BuildAsync(Packet());
        Assert.IsTrue(complete.IsComplete);
    }

    [TestMethod]
    public async Task Build_IgnoresInactiveRequirementsAndInactiveContacts()
    {
        (ChecklistService service, HermesContext seed) = NewService();

        DocumentType active = AddType(seed, "PACKSLIP", "Packing Slip", 10);
        DocumentType inactive = AddType(seed, "CCONSINV", "Commercial Consular Invoice", 20);

        AddRequirement(seed, active, Seq, Site);
        AddRequirement(seed, inactive, Seq, Site, isActive: false);
        AddContact(seed, active, "old@example.com", isActive: false);
        await seed.SaveChangesAsync();

        Checklist checklist = await service.BuildAsync(Packet());

        Assert.AreEqual(1, checklist.Items.Count, "An inactive requirement must not appear.");
        Assert.AreEqual(0, checklist.Items[0].Recipients.Count, "An inactive contact must not receive.");
    }

    [TestMethod]
    public async Task Build_KeepsEveryFileOnARequirementInUploadOrder()
    {
        // v1.2: a requirement holds several files. The order matters — it is the order
        // the pages of a scanned certificate were fed through.
        (ChecklistService service, HermesContext seed) = NewService();

        DocumentType coc = AddType(seed, "COC", "Certificate of Conformance", 10);
        AddRequirement(seed, coc, Seq, Site);

        seed.ShipmentPackets.Add(Packet());
        await seed.SaveChangesAsync();

        DateTime start = new(2024, 6, 13, 9, 0, 0, DateTimeKind.Utc);

        // Added out of order on purpose: the service must sort, not rely on insertion.
        seed.ShipmentDocuments.Add(Document(coc.Id, "page3.pdf", start.AddMinutes(2)));
        seed.ShipmentDocuments.Add(Document(coc.Id, "page1.pdf", start));
        seed.ShipmentDocuments.Add(Document(coc.Id, "page2.pdf", start.AddMinutes(1)));
        await seed.SaveChangesAsync();

        Checklist checklist = await service.BuildAsync(Packet());
        ChecklistItem item = checklist.Items.Single();

        Assert.AreEqual(3, item.SuppliedCount);
        CollectionAssert.AreEqual(
            new[] { "page1.pdf", "page2.pdf", "page3.pdf" },
            item.Supplied.Select(d => d.OriginalFileName).ToArray(),
            "Files must read oldest first.");
    }

    [TestMethod]
    public async Task Build_CountsARequirementOnceHoweverManyFilesItHolds()
    {
        // Completeness counts requirements, not files. Only the technician knows whether
        // a certificate is two pages or five, so Hermes must not guess.
        (ChecklistService service, HermesContext seed) = NewService();

        DocumentType coc = AddType(seed, "COC", "Certificate of Conformance", 10);
        DocumentType invoice = AddType(seed, "COMMINV", "Commercial Invoice", 20);
        AddRequirement(seed, coc, Seq, Site);
        AddRequirement(seed, invoice, Seq, Site);

        seed.ShipmentPackets.Add(Packet());
        await seed.SaveChangesAsync();

        seed.ShipmentDocuments.Add(Document(coc.Id, "page1.pdf"));
        seed.ShipmentDocuments.Add(Document(coc.Id, "page2.pdf"));
        seed.ShipmentDocuments.Add(Document(coc.Id, "page3.pdf"));
        await seed.SaveChangesAsync();

        Checklist partial = await service.BuildAsync(Packet());

        Assert.AreEqual(2, partial.RequiredCount);
        Assert.AreEqual(1, partial.SuppliedRequiredCount, "Three files on one requirement still count once.");
        Assert.IsFalse(partial.IsComplete);

        seed.ShipmentDocuments.Add(Document(invoice.Id, "invoice.pdf"));
        await seed.SaveChangesAsync();

        Assert.IsTrue((await service.BuildAsync(Packet())).IsComplete);
    }

    [TestMethod]
    public async Task Build_ExcludesRemovedFilesButKeepsTheRest()
    {
        // Removing one page of a multi-page certificate must not empty the requirement.
        (ChecklistService service, HermesContext seed) = NewService();

        DocumentType coc = AddType(seed, "COC", "Certificate of Conformance", 10);
        AddRequirement(seed, coc, Seq, Site);

        seed.ShipmentPackets.Add(Packet());
        await seed.SaveChangesAsync();

        ShipmentDocument removed = Document(coc.Id, "crooked.pdf");
        removed.IsDeleted = true;
        removed.DeletedOn = DateTime.UtcNow;
        removed.DeletedBy = "tester";

        seed.ShipmentDocuments.Add(removed);
        seed.ShipmentDocuments.Add(Document(coc.Id, "rescan.pdf"));
        await seed.SaveChangesAsync();

        ChecklistItem item = (await service.BuildAsync(Packet())).Items.Single();

        Assert.AreEqual(1, item.SuppliedCount);
        Assert.AreEqual("rescan.pdf", item.Supplied[0].OriginalFileName);
        Assert.IsTrue(item.IsSupplied);
    }

    // ------------------------------------------------------------------ helpers

    private static (ChecklistService, HermesContext) NewService()
    {
        string name = Guid.NewGuid().ToString();
        InMemoryFactory factory = new(name);
        return (new ChecklistService(factory, NullLogger<ChecklistService>.Instance),
                factory.CreateDbContext());
    }

    private static DocumentType AddType(HermesContext context, string code, string name, int sort)
    {
        DocumentType type = new()
        {
            Code = code,
            Name = name,
            SortOrder = sort,
            TypicalSource = "Syteline",
            IsActive = true,
            CreatedOn = DateTime.UtcNow,
            CreatedBy = "tester"
        };
        context.DocumentTypes.Add(type);
        context.SaveChanges();
        return type;
    }

    private static void AddRequirement(
        HermesContext context, DocumentType type, int? custSeq, string? site,
        bool isRequired = true, bool isActive = true) =>
        context.CustomerDocumentRequirements.Add(new CustomerDocumentRequirement
        {
            CustNum = Cust,
            CustSeq = custSeq,
            SiteRef = site,
            DocumentTypeId = type.Id,
            IsRequired = isRequired,
            IsActive = isActive,
            CreatedOn = DateTime.UtcNow,
            CreatedBy = "tester"
        });

    private static void AddContact(
        HermesContext context, DocumentType? documentType, string email, bool isActive = true) =>
        context.CustomerContacts.Add(new CustomerContact
        {
            CustNum = Cust,
            CustSeq = Seq,
            SiteRef = Site,
            DocumentTypeId = documentType?.Id,
            Email = email,
            RecipientType = RecipientType.To,
            IsActive = isActive,
            CreatedOn = DateTime.UtcNow,
            CreatedBy = "tester"
        });

    private static ShipmentDocument Document(
        int documentTypeId, string fileName = "doc.pdf", DateTime? uploadedOn = null) => new()
    {
        PacketId = 1,
        DocumentTypeId = documentTypeId,
        OriginalFileName = fileName,
        StoredFileName = $"doc_{fileName}",
        StoredPath = $@"9033502\ECD-MS01380272-20240613\doc_{fileName}",
        FileExtension = ".pdf",
        ContentType = "application/pdf",
        FileSizeBytes = 1024,
        Source = DocumentSource.Uploaded,
        UploadedOn = uploadedOn ?? DateTime.UtcNow,
        UploadedBy = "tester"
    };

    private sealed class InMemoryFactory(string databaseName) : IDbContextFactory<HermesContext>
    {
        public HermesContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<HermesContext>()
                .UseInMemoryDatabase(databaseName)
                .Options);
    }
}
