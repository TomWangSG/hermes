using System.Text;
using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Import;
using Hermes.Modules.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Hermes.Tests;

/// <summary>
/// Covers the CSV bulk load: parsing, validation, and the upsert rule that nothing is
/// ever deactivated implicitly.
/// </summary>
[TestClass]
public sealed class RequirementImportTests
{
    private const string Header = "CustNum,CustSeq,SiteRef,DocumentCode,Required,Email,RecipientType,ContactName";

    private string database = null!;

    [TestInitialize]
    public void Setup() => database = Guid.NewGuid().ToString();

    // ------------------------------------------------------------------ parsing

    [TestMethod]
    public void Parse_HandlesQuotedFieldsCommasAndEmbeddedNewlines()
    {
        // What Excel actually emits. Getting this wrong shifts every column right of the
        // quoted one, which would look like bad data rather than a bad parser.
        IReadOnlyList<TextRecord> records = DelimitedText.Parse(
            "a,b,c\r\n\"one, two\",\"he said \"\"hi\"\"\",\"line1\nline2\"\r\n");

        Assert.AreEqual(2, records.Count);
        CollectionAssert.AreEqual(new[] { "one, two", "he said \"hi\"", "line1\nline2" },
            records[1].Fields.ToArray());
    }

    [TestMethod]
    public void Parse_CountsLinesThroughQuotedNewlinesAndSkipsComments()
    {
        // The line number is what the administrator sees in Excel, so it has to survive a
        // field that spans lines.
        IReadOnlyList<TextRecord> records = DelimitedText.Parse(
            "# a comment\nhead\n\"spans\ntwo lines\"\nafter\n");

        Assert.AreEqual(3, records.Count, "The comment must not become a record.");
        Assert.AreEqual(2, records[0].LineNumber);
        Assert.AreEqual(3, records[1].LineNumber);
        Assert.AreEqual(5, records[2].LineNumber, "The quoted newline must still advance the count.");
    }

    [TestMethod]
    public void Parse_IgnoresBlankLinesAndAFileWithNoFinalNewline()
    {
        IReadOnlyList<TextRecord> records = DelimitedText.Parse("a,b\n\n\nc,d");

        Assert.AreEqual(2, records.Count);
        CollectionAssert.AreEqual(new[] { "c", "d" }, records[1].Fields.ToArray());
    }

    [TestMethod]
    public void Header_MatchesByNameInAnyOrderAndIgnoresPunctuationAndCase()
    {
        // The file comes out of whatever the administrator had open. Insisting on an
        // exact column order would fail a spreadsheet that is otherwise fine.
        TextRecord header = DelimitedText.Parse("Ship-To #,E-Mail Address,CUSTOMER,Document Code")[0];

        Assert.IsTrue(HeaderMap.TryBuild(header, out HeaderMap? map, out string? problem), problem);
        Assert.IsTrue(map!.Has(HeaderMap.Column.CustNum));
        Assert.IsTrue(map.Has(HeaderMap.Column.CustSeq));
        Assert.IsTrue(map.Has(HeaderMap.Column.Email));
        Assert.IsTrue(map.Has(HeaderMap.Column.DocumentCode));
        Assert.IsFalse(map.Has(HeaderMap.Column.SiteRef), "An absent column must not be invented.");
    }

    // ------------------------------------------------------------------ validation

    [TestMethod]
    public async Task Preview_RejectsAFileWithNoRecognisableHeader()
    {
        // Without this the first data row is silently eaten as a header.
        ImportPreview preview = await Preview("9033502,1,ECD,PACKSLIP,Y,,\n");

        Assert.IsFalse(preview.CanApply);
        StringAssert.Contains(preview.Errors[0].Message, "header row");
    }

    [TestMethod]
    public async Task Preview_ReportsEveryBadRowWithItsLineNumber()
    {
        ImportPreview preview = await Preview($"""
            {Header}
            ,1,ECD,PACKSLIP,Y,,
            9033502,one,ECD,PACKSLIP,Y,,
            9033502,1,ECD,NOSUCHCODE,Y,,
            9033502,1,ECD,,,,
            9033502,1,ECD,PACKSLIP,maybe,,
            9033502,1,ECD,PACKSLIP,Y,jane@example.com,sideways
            9033502,1,ECD,PACKSLIP,Y,not-an-address,To
            """);

        Assert.IsFalse(preview.CanApply);
        Assert.AreEqual(7, preview.Errors.Count);

        // Line numbers are 1-based over the whole file, header included.
        CollectionAssert.AreEqual(
            new[] { 2, 3, 4, 5, 6, 7, 8 },
            preview.Errors.Select(e => e.LineNumber).ToArray());

        StringAssert.Contains(preview.Errors[0].Message, "customer number");
        StringAssert.Contains(preview.Errors[1].Message, "not a number");
        StringAssert.Contains(preview.Errors[2].Message, "NOSUCHCODE");
        StringAssert.Contains(preview.Errors[3].Message, "asks for nothing");
        StringAssert.Contains(preview.Errors[4].Message, "maybe");
        StringAssert.Contains(preview.Errors[5].Message, "sideways");
        StringAssert.Contains(preview.Errors[6].Message, "not-an-address");
    }

    [TestMethod]
    public async Task Preview_RejectsAFileThatContradictsItself()
    {
        // Last-one-wins would be silent and order-dependent.
        ImportPreview preview = await Preview($"""
            {Header}
            9033502,1,ECD,PACKSLIP,Y,,
            9033502,1,ECD,PACKSLIP,N,,
            """);

        Assert.IsFalse(preview.CanApply);
        StringAssert.Contains(preview.Errors.Single().Message, "contradicts itself");
    }

    [TestMethod]
    public async Task Apply_RefusesAPreviewThatHasErrors()
    {
        // A half-applied file is worse than a rejected one.
        ImportPreview preview = await Preview($"{Header}\n9033502,1,ECD,NOSUCHCODE,Y,,\n");

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => Service().ApplyAsync(preview, "tester"));

        await using HermesContext verify = NewContext();
        Assert.AreEqual(0, await verify.CustomerDocumentRequirements.CountAsync());
    }

    [TestMethod]
    public async Task Preview_WritesNothing()
    {
        await Preview($"{Header}\n9033502,1,ECD,PACKSLIP,Y,jane@example.com,To,Jane\n");

        await using HermesContext verify = NewContext();
        Assert.AreEqual(0, await verify.CustomerDocumentRequirements.CountAsync());
        Assert.AreEqual(0, await verify.CustomerContacts.CountAsync());
    }

    // ------------------------------------------------------------------ applying

    [TestMethod]
    public async Task Apply_CreatesRequirementsAndRecipients()
    {
        string csv = $"""
            {Header}
            9033502,1,ECD,PACKSLIP,Y,jane@example.com,To,Jane Smith
            9033502,1,ECD,PACKSLIP,Y,ap@example.com,CC,
            9033502,1,ECD,COO,N,,,
            9033502,1,ECD,,,shipping@example.com,To,Shipping desk
            """;

        ImportOutcome outcome = await Apply(csv);

        // PACKSLIP appears on two lines but is created once — the second line reads it
        // back out of the working set rather than trying to insert it again.
        Assert.AreEqual(2, outcome.RequirementsCreated, "PACKSLIP and COO.");
        Assert.AreEqual(3, outcome.RecipientsCreated);
        Assert.AreEqual(1, outcome.Scopes);

        await using HermesContext verify = NewContext();

        List<CustomerDocumentRequirement> requirements =
            await verify.CustomerDocumentRequirements.ToListAsync();

        Assert.AreEqual(2, requirements.Count);
        Assert.IsTrue(requirements.All(r => r.IsActive && r.CreatedBy == "tester"));
        Assert.IsFalse(requirements.Single(r => r.DocumentTypeId == TypeId(verify, "COO")).IsRequired,
            "N must read as optional.");

        List<CustomerContact> contacts = await verify.CustomerContacts.ToListAsync();

        Assert.AreEqual(3, contacts.Count);
        Assert.AreEqual(RecipientType.Cc, contacts.Single(c => c.Email == "ap@example.com").RecipientType);

        CustomerContact catchAll = contacts.Single(c => c.Email == "shipping@example.com");
        Assert.IsNull(catchAll.DocumentTypeId,
            "An email with no document code is a recipient of every document.");
        Assert.AreEqual("Shipping desk", catchAll.ContactName);
    }

    [TestMethod]
    public async Task Apply_TreatsBlankShipToAndSiteAsEveryShipToAndEverySite()
    {
        // Blank means all, not zero — the same meaning a blank box on the Admin screen has.
        await Apply($"{Header}\n9033502,,,PACKSLIP,Y,,\n");

        await using HermesContext verify = NewContext();
        CustomerDocumentRequirement requirement = await verify.CustomerDocumentRequirements.SingleAsync();

        Assert.IsNull(requirement.CustSeq);
        Assert.IsNull(requirement.SiteRef);
    }

    [TestMethod]
    public async Task Apply_IsIdempotent_RerunningTheSameFileWritesNothing()
    {
        string csv = $"""
            {Header}
            9033502,1,ECD,PACKSLIP,Y,jane@example.com,To,
            """;

        await Apply(csv);

        ImportPreview second = await Preview(csv);

        Assert.IsTrue(second.CanApply);
        Assert.IsFalse(second.WouldChangeAnything, "A re-run must report nothing to do.");
        Assert.AreEqual(1, second.Unchanged);

        await using HermesContext verify = NewContext();
        Assert.AreEqual(1, await verify.CustomerDocumentRequirements.CountAsync());
        Assert.AreEqual(1, await verify.CustomerContacts.CountAsync());
    }

    [TestMethod]
    public async Task Apply_NeverDeactivatesConfigurationTheFileDoesNotMention()
    {
        // The whole point of upsert: a truncated file cannot strip a customer.
        await Apply($"""
            {Header}
            9033502,1,ECD,PACKSLIP,Y,jane@example.com,To,
            9033502,1,ECD,COO,Y,bob@example.com,To,
            """);

        await Apply($"{Header}\n9033502,1,ECD,PACKSLIP,Y,,\n");

        await using HermesContext verify = NewContext();

        Assert.AreEqual(2, await verify.CustomerDocumentRequirements.CountAsync(r => r.IsActive),
            "COO was not mentioned, so it must survive.");
        Assert.AreEqual(2, await verify.CustomerContacts.CountAsync(c => c.IsActive));
    }

    [TestMethod]
    public async Task Apply_UpdatesARequirementWhoseRequiredFlagChanged()
    {
        // COO stays required throughout, so demoting PACKSLIP leaves the scope valid.
        // A file that demoted the only required document is refused; that is covered by
        // Preview_RejectsAFileThatWouldLeaveOnlyOptionalDocuments.
        await Apply($"{Header}\n9033502,1,ECD,COO,Y,,\n9033502,1,ECD,PACKSLIP,Y,,\n");

        ImportOutcome second = await Apply($"{Header}\n9033502,1,ECD,PACKSLIP,N,,\n");

        Assert.AreEqual(1, second.RequirementsUpdated);
        Assert.AreEqual(0, second.RequirementsCreated);

        await using HermesContext verify = NewContext();
        CustomerDocumentRequirement requirement = await verify.CustomerDocumentRequirements
            .SingleAsync(r => r.DocumentType!.Code == "PACKSLIP");

        Assert.IsFalse(requirement.IsRequired);
        Assert.AreEqual("tester", requirement.ModifiedBy);
    }

    [TestMethod]
    public async Task Preview_RejectsAFileThatWouldLeaveOnlyOptionalDocuments()
    {
        // No single line looks wrong here. PACKSLIP going optional is only a problem
        // because COO is optional too, which is why the rule is checked per scope
        // after the whole file has been folded in rather than row by row.
        await Apply($"{Header}\n9033502,1,ECD,PACKSLIP,Y,,\n");

        ImportPreview preview = await Preview(
            $"{Header}\n9033502,1,ECD,COO,N,,\n9033502,1,ECD,PACKSLIP,N,,\n");

        Assert.IsFalse(preview.CanApply);
        StringAssert.Contains(preview.Errors.Single().Message, "only optional");
        StringAssert.Contains(preview.Errors.Single().Message, "9033502");
    }

    [TestMethod]
    public async Task Preview_AllowsOptionalDocumentsAlongsideARequiredOne()
    {
        // The rule is about the scope, not about optional documents being suspect.
        ImportPreview preview = await Preview(
            $"{Header}\n9033502,1,ECD,PACKSLIP,Y,,\n9033502,1,ECD,COO,N,,\n");

        Assert.IsTrue(preview.CanApply,
            string.Join(" | ", preview.Errors.Select(e => e.Message)));
    }

    [TestMethod]
    public async Task Preview_IgnoresScopesTheFileOnlyAddsRecipientsTo()
    {
        // A file that touches no requirement for a scope must not be judged on that
        // scope's existing configuration - it did not create the situation.
        await Apply($"{Header}\n9033502,1,ECD,PACKSLIP,Y,,\n");

        ImportPreview preview = await Preview(
            $"{Header}\n9033502,1,ECD,,,newperson@example.com,To,New Person\n");

        Assert.IsTrue(preview.CanApply,
            string.Join(" | ", preview.Errors.Select(e => e.Message)));
    }

    [TestMethod]
    public async Task Apply_ReactivatesARecipientThatHadBeenRemoved()
    {
        // Matches what the Add recipient dialog already does, and is why the uniqueness
        // index on CustomerContact is filtered on IsActive.
        await Apply($"{Header}\n9033502,1,ECD,PACKSLIP,Y,jane@example.com,To,\n");

        await using (HermesContext remove = NewContext())
        {
            CustomerContact contact = await remove.CustomerContacts.SingleAsync();
            contact.IsActive = false;
            await remove.SaveChangesAsync();
        }

        ImportOutcome outcome = await Apply($"{Header}\n9033502,1,ECD,PACKSLIP,Y,JANE@example.com,To,\n");

        Assert.AreEqual(1, outcome.RecipientsReactivated,
            "Address matching must be case-insensitive, or this inserts a duplicate.");

        await using HermesContext verify = NewContext();
        Assert.AreEqual(1, await verify.CustomerContacts.CountAsync());
        Assert.IsTrue((await verify.CustomerContacts.SingleAsync()).IsActive);
    }

    [TestMethod]
    public async Task Apply_SeparatesScopesThatDifferOnlyByShipToOrSite()
    {
        await Apply($"""
            {Header}
            9033502,1,ECD,PACKSLIP,Y,,
            9033502,2,ECD,PACKSLIP,Y,,
            9033502,,ECD,PACKSLIP,Y,,
            9033502,1,BPD,PACKSLIP,Y,,
            """);

        await using HermesContext verify = NewContext();
        Assert.AreEqual(4, await verify.CustomerDocumentRequirements.CountAsync(),
            "Ship-to and site are part of the key; these are four different scopes.");
    }

    [TestMethod]
    public async Task Template_ListsTheLiveDocumentCodesAndParsesBackAsAHeaderOnlyFile()
    {
        // A template naming codes that do not exist would send an administrator round a
        // loop of rejected files, and one that cannot be re-uploaded is a trap.
        await using HermesContext seed = NewContext();
        Seed(seed);

        string template = await Service().BuildTemplateAsync();

        StringAssert.Contains(template, "PACKSLIP");
        StringAssert.Contains(template, "Packing Slip");

        IReadOnlyList<TextRecord> records = DelimitedText.Parse(template);

        Assert.AreEqual(1, records.Count, "Every line but the header must be a comment.");
        Assert.IsTrue(HeaderMap.TryBuild(records[0], out _, out string? problem), problem);
    }

    // ------------------------------------------------------------------ helpers

    private async Task<ImportPreview> Preview(string csv)
    {
        await using HermesContext seed = NewContext();
        Seed(seed);

        using MemoryStream stream = new(Encoding.UTF8.GetBytes(csv));
        return await Service().PreviewAsync(stream);
    }

    private async Task<ImportOutcome> Apply(string csv)
    {
        ImportPreview preview = await Preview(csv);

        Assert.IsTrue(preview.CanApply,
            preview.Errors.Count > 0
                ? $"line {preview.Errors[0].LineNumber}: {preview.Errors[0].Message}"
                : "The preview had no rows.");

        return await Service().ApplyAsync(preview, "tester");
    }

    private RequirementImportService Service()
    {
        InMemoryFactory factory = new(database);

        return new RequirementImportService(
            factory,
            new PacketStatusInvalidator(factory, NullLogger<PacketStatusInvalidator>.Instance),
            NullLogger<RequirementImportService>.Instance);
    }

    private HermesContext NewContext() => new InMemoryFactory(database).CreateDbContext();

    /// <summary>The document catalogue. Idempotent, so every helper can call it.</summary>
    private static void Seed(HermesContext context)
    {
        if (context.DocumentTypes.Any())
        {
            return;
        }

        context.DocumentTypes.AddRange(
            NewType("PACKSLIP", "Packing Slip", 10),
            NewType("COO", "Certificate of Origin", 20),
            NewType("RETIRED", "Retired Document", 30, isActive: false));

        context.SaveChanges();
    }

    private static DocumentType NewType(string code, string name, int sort, bool isActive = true) => new()
    {
        Code = code,
        Name = name,
        SortOrder = sort,
        IsActive = isActive,
        CreatedOn = DateTime.UtcNow,
        CreatedBy = "seed"
    };

    private static int TypeId(HermesContext context, string code) =>
        context.DocumentTypes.Single(d => d.Code == code).Id;

    private sealed class InMemoryFactory(string databaseName) : IDbContextFactory<HermesContext>
    {
        public HermesContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<HermesContext>()
                .UseInMemoryDatabase(databaseName)
                .Options);
    }
}
