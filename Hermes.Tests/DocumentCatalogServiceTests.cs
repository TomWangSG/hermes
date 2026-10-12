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
/// Covers SRS R6 and R15: maintaining the document catalogue, and the rules that keep a
/// change to it from invalidating customer configuration or stored history.
/// </summary>
[TestClass]
public sealed class DocumentCatalogServiceTests
{
    private string database = null!;

    [TestInitialize]
    public void Setup() => database = Guid.NewGuid().ToString();

    [TestMethod]
    public async Task Create_StoresTheCodeInUpperCase()
    {
        // The code is an identifier: it goes into import files and stored file names.
        CatalogResult result = await Service().CreateAsync(Draft("coa", "Certificate of Analysis"), "admin");

        Assert.IsTrue(result.Ok, result.Error);
        Assert.AreEqual("COA", (await Service().LoadAsync()).Single().Code);
    }

    [TestMethod]
    public async Task Create_RefusesACodeThatWouldBreakTheImportFileOrAFileName()
    {
        // Commas split the CSV; the code also becomes part of every stored file name.
        foreach (string bad in new[] { "CO,A", "CO A", "CO/A", "CO.A" })
        {
            CatalogResult result = await Service().CreateAsync(Draft(bad, "Certificate"), "admin");

            Assert.IsFalse(result.Ok, $"'{bad}' should have been refused.");
            StringAssert.Contains(result.Error, "letters, numbers");
        }
    }

    [TestMethod]
    public async Task Create_RefusesACodeAlreadyUsedEvenByARetiredType()
    {
        // Reusing a retired code would make old workbooks and old file names mean
        // something new.
        await Service().CreateAsync(Draft("COA", "Certificate of Analysis"), "admin");

        CatalogEntry existing = (await Service().LoadAsync()).Single();
        await Service().SetActiveAsync(existing.Id, false, "admin");

        CatalogResult again = await Service().CreateAsync(Draft("coa", "Something else"), "admin");

        Assert.IsFalse(again.Ok);
        StringAssert.Contains(again.Error, "never reused");
    }

    [TestMethod]
    public async Task Create_RequiresACodeAndAName()
    {
        Assert.IsFalse((await Service().CreateAsync(Draft("", "Name"), "admin")).Ok);
        Assert.IsFalse((await Service().CreateAsync(Draft("CODE", "  "), "admin")).Ok);
    }

    [TestMethod]
    public async Task Create_AcceptsAFileTypeTheOfferedMenuDoesNotList()
    {
        // The menu is what the picker offers, not a ceiling to stay inside. An
        // administrator restricting a type to something nobody listed must not need a
        // configuration change and a deployment to do it.
        CatalogResult result = await Service().CreateAsync(
            Draft("COA", "Certificate") with { AllowedExtensions = ".pdf,.dwg" }, "admin");

        Assert.IsTrue(result.Ok, result.Error);
        Assert.AreEqual(".pdf,.dwg", (await Service().LoadAsync()).Single().AllowedExtensions);
    }

    [TestMethod]
    public async Task Create_NormalisesTheFileTypeList()
    {
        CatalogResult result = await Service().CreateAsync(
            Draft("COA", "Certificate") with { AllowedExtensions = "PDF, pdf , .Doc" }, "admin");

        Assert.IsTrue(result.Ok, result.Error);
        Assert.AreEqual(".pdf,.doc", (await Service().LoadAsync()).Single().AllowedExtensions,
            "The leading dot is added, case is dropped and duplicates collapse, so the "
            + "stored form matches what uploads compare against.");
    }

    [TestMethod]
    public async Task Create_NormalisesThePiyoviTypeList()
    {
        CatalogResult result = await Service().CreateAsync(
            Draft("BOL", "Bill of Lading") with { PiyoviDocumentTypes = " Generic_BOL , doc_bol,generic_bol" },
            "admin");

        Assert.IsTrue(result.Ok, result.Error);
        Assert.AreEqual("generic_bol,doc_bol", (await Service().LoadAsync()).Single().PiyoviDocumentTypes,
            "Piyovi sends its types in lower case, so the stored list is compared as such.");
    }

    [TestMethod]
    public async Task Create_RefusesSomethingThatIsNotAPiyoviType()
    {
        CatalogResult result = await Service().CreateAsync(
            Draft("BOL", "Bill of Lading") with { PiyoviDocumentTypes = "generic bol" }, "admin");

        Assert.IsFalse(result.Ok);
        StringAssert.Contains(result.Error, "generic_bol");
    }

    [TestMethod]
    public async Task Update_ClearsThePiyoviMapping()
    {
        // How packing slips stop coming from Piyovi once Syteline produces them.
        await Service().CreateAsync(
            Draft("PACKSLIP", "Packing Slip") with { PiyoviDocumentTypes = "generic_ps" }, "admin");
        int id = (await Service().LoadAsync()).Single().Id;

        CatalogResult result = await Service().UpdateAsync(id, Draft("PACKSLIP", "Packing Slip"), "admin");

        Assert.IsTrue(result.Ok, result.Error);
        Assert.IsNull((await Service().LoadAsync()).Single().PiyoviDocumentTypes);
    }

    [TestMethod]
    public async Task Create_RefusesSomethingThatIsNotAFileTypeAtAll()
    {
        // "." and ".." survive normalisation and store happily, and no upload can ever
        // match them - Path.GetExtension never returns either. The result is a document
        // type that refuses every file with nothing on the screen explaining why.
        foreach (string nonsense in new[] { ".", "..", ".pdf,.", "a b", ".toolonganextension" })
        {
            CatalogResult result = await Service().CreateAsync(
                Draft("COA", "Certificate") with { AllowedExtensions = nonsense }, "admin");

            Assert.IsFalse(result.Ok, $"'{nonsense}' should not be accepted as a file type.");
            StringAssert.Contains(result.Error, "file type");
        }
    }

    [TestMethod]
    public async Task Create_AcceptsTheShapesRealFileTypesTake()
    {
        // Digits lead some real extensions (.7z), and the leading dot is optional on the
        // way in. Neither is malformed.
        CatalogResult result = await Service().CreateAsync(
            Draft("COA", "Certificate") with { AllowedExtensions = "7z, .PDF, docx" }, "admin");

        Assert.IsTrue(result.Ok, result.Error);
        Assert.AreEqual(".7z,.pdf,.docx", (await Service().LoadAsync()).Single().AllowedExtensions);
    }

    [TestMethod]
    public async Task Create_RefusesAFileTypeListTooLongToStore()
    {
        // The column holds 200 characters. Truncation would silently widen the list by
        // dropping its tail, which is the one failure mode that must not be quiet.
        string tooMany = string.Join(",", Enumerable.Range(0, 60).Select(i => $".ex{i}"));

        CatalogResult result = await Service().CreateAsync(
            Draft("COA", "Certificate") with { AllowedExtensions = tooMany }, "admin");

        Assert.IsFalse(result.Ok);
        StringAssert.Contains(result.Error, "200");
    }

    [TestMethod]
    public async Task Create_LeavesTheFileTypeListEmptyWhenNothingIsChosen()
    {
        CatalogResult result = await Service().CreateAsync(Draft("COA", "Certificate"), "admin");

        Assert.IsTrue(result.Ok, result.Error);
        Assert.IsNull((await Service().LoadAsync()).Single().AllowedExtensions,
            "Empty means any file type, which is the default for a new document type.");
    }

    [TestMethod]
    public async Task Update_RefusesToRenameACodeAnythingAlreadyReferences()
    {
        // Renaming would invalidate every workbook that names it.
        await Service().CreateAsync(Draft("COA", "Certificate of Analysis"), "admin");
        CatalogEntry entry = (await Service().LoadAsync()).Single();

        await using (HermesContext seed = Context())
        {
            seed.CustomerDocumentRequirements.Add(new CustomerDocumentRequirement
            {
                CustNum = "9033502", CustSeq = 1, SiteRef = "ECD", DocumentTypeId = entry.Id,
                IsRequired = true, IsActive = true, CreatedOn = DateTime.UtcNow, CreatedBy = "seed"
            });
            await seed.SaveChangesAsync();
        }

        CatalogResult result = await Service().UpdateAsync(
            entry.Id, Draft("COA2", "Certificate of Analysis"), "admin");

        Assert.IsFalse(result.Ok);
        StringAssert.Contains(result.Error, "cannot be changed");

        Assert.IsFalse((await Service().LoadAsync()).Single().CanEditCode);
    }

    [TestMethod]
    public async Task Update_AllowsEveryOtherFieldOnAReferencedType()
    {
        // Only the code is frozen. A typo in the name has to stay fixable.
        await Service().CreateAsync(Draft("COA", "Certificat of Analysis"), "admin");
        CatalogEntry entry = (await Service().LoadAsync()).Single();

        await using (HermesContext seed = Context())
        {
            seed.ShipmentDocuments.Add(Document(entry.Id));
            await seed.SaveChangesAsync();
        }

        CatalogResult result = await Service().UpdateAsync(
            entry.Id,
            Draft("COA", "Certificate of Analysis") with { TypicalSource = "Certs", SortOrder = 40 },
            "admin");

        Assert.IsTrue(result.Ok, result.Error);

        CatalogEntry updated = (await Service().LoadAsync()).Single();
        Assert.AreEqual("Certificate of Analysis", updated.Name);
        Assert.AreEqual("Certs", updated.TypicalSource);
        Assert.AreEqual(40, updated.SortOrder);
        Assert.AreEqual("admin", updated.ModifiedBy);
    }

    [TestMethod]
    public async Task Update_AllowsRenamingACodeNothingReferencesYet()
    {
        await Service().CreateAsync(Draft("TYPO", "Packing Slip"), "admin");
        CatalogEntry entry = (await Service().LoadAsync()).Single();

        Assert.IsTrue(entry.CanEditCode);

        CatalogResult result = await Service().UpdateAsync(
            entry.Id, Draft("PACKSLIP", "Packing Slip"), "admin");

        Assert.IsTrue(result.Ok, result.Error);
        Assert.AreEqual("PACKSLIP", (await Service().LoadAsync()).Single().Code);
    }

    [TestMethod]
    public async Task SetActive_RefusesToRetireATypeCustomersStillRequire()
    {
        // The checklist selects by the REQUIREMENT's active flag, not the type's, so
        // retiring a required type would change nothing visible while the catalogue
        // claimed it was retired.
        await Service().CreateAsync(Draft("COA", "Certificate of Analysis"), "admin");
        CatalogEntry entry = (await Service().LoadAsync()).Single();

        await using (HermesContext seed = Context())
        {
            seed.CustomerDocumentRequirements.Add(new CustomerDocumentRequirement
            {
                CustNum = "9033502", CustSeq = 1, SiteRef = "ECD", DocumentTypeId = entry.Id,
                IsRequired = true, IsActive = true, CreatedOn = DateTime.UtcNow, CreatedBy = "seed"
            });
            await seed.SaveChangesAsync();
        }

        CatalogResult result = await Service().SetActiveAsync(entry.Id, false, "admin");

        Assert.IsFalse(result.Ok);
        StringAssert.Contains(result.Error, "still");
        StringAssert.Contains(result.Error, "COA");

        Assert.IsTrue((await Service().LoadAsync()).Single().IsActive, "Nothing may have changed.");
    }

    [TestMethod]
    public async Task SetActive_RetiresATypeNobodyRequiresAndCanBringItBack()
    {
        await Service().CreateAsync(Draft("PROFORMA", "Pro Forma"), "admin");
        CatalogEntry entry = (await Service().LoadAsync()).Single();

        Assert.IsTrue((await Service().SetActiveAsync(entry.Id, false, "admin")).Ok);
        Assert.IsFalse((await Service().LoadAsync()).Single().IsActive);

        Assert.IsTrue((await Service().SetActiveAsync(entry.Id, true, "admin")).Ok);
        Assert.IsTrue((await Service().LoadAsync()).Single().IsActive);
    }

    [TestMethod]
    public async Task SetActive_IgnoresRequirementsThatWereThemselvesRemoved()
    {
        // A deactivated requirement is not asking for anything, so it must not block.
        await Service().CreateAsync(Draft("COA", "Certificate of Analysis"), "admin");
        CatalogEntry entry = (await Service().LoadAsync()).Single();

        await using (HermesContext seed = Context())
        {
            seed.CustomerDocumentRequirements.Add(new CustomerDocumentRequirement
            {
                CustNum = "9033502", CustSeq = 1, SiteRef = "ECD", DocumentTypeId = entry.Id,
                IsRequired = true, IsActive = false, CreatedOn = DateTime.UtcNow, CreatedBy = "seed"
            });
            await seed.SaveChangesAsync();
        }

        Assert.IsTrue((await Service().SetActiveAsync(entry.Id, false, "admin")).Ok);
    }

    [TestMethod]
    public async Task Load_ReportsWhatDependsOnEachTypeAndCountsOnlyLiveThings()
    {
        await Service().CreateAsync(Draft("COA", "Certificate of Analysis"), "admin");
        CatalogEntry entry = (await Service().LoadAsync()).Single();

        await using (HermesContext seed = Context())
        {
            seed.CustomerDocumentRequirements.Add(new CustomerDocumentRequirement
            {
                CustNum = "A", CustSeq = 1, SiteRef = "ECD", DocumentTypeId = entry.Id,
                IsRequired = true, IsActive = true, CreatedOn = DateTime.UtcNow, CreatedBy = "seed"
            });
            seed.CustomerDocumentRequirements.Add(new CustomerDocumentRequirement
            {
                CustNum = "B", CustSeq = 1, SiteRef = "ECD", DocumentTypeId = entry.Id,
                IsRequired = true, IsActive = false, CreatedOn = DateTime.UtcNow, CreatedBy = "seed"
            });

            seed.ShipmentDocuments.Add(Document(entry.Id));
            seed.ShipmentDocuments.Add(Document(entry.Id, deleted: true));
            await seed.SaveChangesAsync();
        }

        CatalogEntry loaded = (await Service().LoadAsync()).Single();

        Assert.AreEqual(1, loaded.RequirementCount, "A removed requirement is not in use.");
        Assert.AreEqual(1, loaded.DocumentCount, "A removed file is not in use.");
        Assert.IsFalse(loaded.CanEditCode);
    }

    [TestMethod]
    public async Task Load_CanHideRetiredTypes()
    {
        await Service().CreateAsync(Draft("COA", "Certificate"), "admin");
        await Service().CreateAsync(Draft("PROFORMA", "Pro Forma"), "admin");

        CatalogEntry retire = (await Service().LoadAsync()).First(e => e.Code == "PROFORMA");
        await Service().SetActiveAsync(retire.Id, false, "admin");

        Assert.AreEqual(2, (await Service().LoadAsync(includeInactive: true)).Count);
        Assert.AreEqual(1, (await Service().LoadAsync(includeInactive: false)).Count);
    }

    // ------------------------------------------------------------------ helpers

    private IDocumentCatalogService Service() =>
        new DocumentCatalogService(
            new InMemoryFactory(database),
            Options.Create(new DocumentStoreOptions
            {
                Root = @"C:\nowhere",
                OfferedExtensions = ".pdf,.doc,.docx,.xls,.xlsx,.jpg,.jpeg,.png"
            }),
            NullLogger<DocumentCatalogService>.Instance);

    private HermesContext Context() => new InMemoryFactory(database).CreateDbContext();

    private static CatalogDraft Draft(string code, string name) => new()
    {
        Code = code,
        Name = name,
        SortOrder = 10
    };

    private static ShipmentDocument Document(int typeId, bool deleted = false) => new()
    {
        PacketId = 1,
        DocumentTypeId = typeId,
        OriginalFileName = "f.pdf",
        StoredFileName = "f.pdf",
        StoredPath = @"x\f.pdf",
        FileExtension = ".pdf",
        ContentType = "application/pdf",
        FileSizeBytes = 1,
        Source = DocumentSource.Uploaded,
        UploadedOn = DateTime.UtcNow,
        UploadedBy = "seed",
        IsDeleted = deleted
    };

    private sealed class InMemoryFactory(string databaseName) : IDbContextFactory<HermesContext>
    {
        public HermesContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<HermesContext>()
                .UseInMemoryDatabase(databaseName)
                .Options);
    }
}
