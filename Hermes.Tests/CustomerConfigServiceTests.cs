using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Hermes.Tests;

/// <summary>
/// Covers the admin configuration screen's service: what it writes, and that it never
/// deletes.
/// </summary>
[TestClass]
public sealed class CustomerConfigServiceTests
{
    private const string Cust = "9033502";
    private static readonly ConfigScope Scope = new(Cust, 1, "ECD");

    [TestMethod]
    public async Task Load_ListsEveryActiveDocumentTypeEvenWhenNoneAreConfigured()
    {
        // The screen has to show what is available, not only what is already chosen.
        (CustomerConfigService service, HermesContext seed) = NewService();
        AddType(seed, "PACKSLIP", "Packing Slip", 10);
        AddType(seed, "COMMINV", "Commercial Invoice", 20);
        AddType(seed, "RETIRED", "Retired Type", 30, isActive: false);

        IReadOnlyList<ConfigRow> rows = await service.LoadAsync(Scope);

        Assert.AreEqual(2, rows.Count, "Inactive document types must not be offered.");
        Assert.IsTrue(rows.All(r => !r.IsConfigured));
    }

    [TestMethod]
    public async Task SetRequirement_AddsThenDeactivatesRatherThanDeleting()
    {
        // Historical packets reference requirement rows, so unchecking must not delete.
        (CustomerConfigService service, HermesContext seed) = NewService();
        DocumentType type = AddType(seed, "PACKSLIP", "Packing Slip", 10);

        await service.SetRequirementAsync(Scope, type.Id, configured: true, isRequired: true, "tester");

        ConfigRow added = (await service.LoadAsync(Scope)).Single();
        Assert.IsTrue(added.IsConfigured);
        Assert.IsTrue(added.IsActive);

        await service.SetRequirementAsync(Scope, type.Id, configured: false, isRequired: true, "tester");

        await using HermesContext verify = NewContext(seed);
        CustomerDocumentRequirement row = verify.CustomerDocumentRequirements.Single();
        Assert.IsFalse(row.IsActive, "Row must be deactivated, not removed.");
        Assert.AreEqual("tester", row.ModifiedBy);
        Assert.AreEqual(1, verify.CustomerDocumentRequirements.Count());
    }

    [TestMethod]
    public async Task SetRequirement_TogglesMandatoryWithoutLosingTheRow()
    {
        (CustomerConfigService service, HermesContext seed) = NewService();
        DocumentType type = AddType(seed, "CUSTOMDOC", "Custom Document", 10);

        // A second required document, so demoting the first leaves the scope valid.
        // Without it the change is refused, which a different test covers.
        DocumentType anchor = AddType(seed, "PACKSLIP", "Packing Slip", 20);
        await service.SetRequirementAsync(Scope, anchor.Id, configured: true, isRequired: true, "tester");

        await service.SetRequirementAsync(Scope, type.Id, configured: true, isRequired: true, "tester");
        await service.SetRequirementAsync(Scope, type.Id, configured: true, isRequired: false, "tester");

        ConfigRow row = (await service.LoadAsync(Scope)).Single(r => r.DocumentTypeId == type.Id);
        Assert.IsTrue(row.IsConfigured);
        Assert.IsFalse(row.IsRequired, "Optional means it does not block sending.");
        Assert.AreEqual(2, (await service.LoadAsync(Scope)).Count(r => r.IsConfigured),
            "Toggling must update the row in place, not add a second one.");
    }

    [TestMethod]
    public async Task SetRequirement_DoesNothingWhenUncheckingSomethingNeverConfigured()
    {
        (CustomerConfigService service, HermesContext seed) = NewService();
        DocumentType type = AddType(seed, "PACKSLIP", "Packing Slip", 10);

        await service.SetRequirementAsync(Scope, type.Id, configured: false, isRequired: true, "tester");

        await using HermesContext verify = NewContext(seed);
        Assert.AreEqual(0, verify.CustomerDocumentRequirements.Count(),
            "An empty deactivation must not create a row.");
    }

    [TestMethod]
    public async Task AddContact_StoresARecipientForOneDocument()
    {
        (CustomerConfigService service, HermesContext seed) = NewService();
        DocumentType type = AddType(seed, "PACKSLIP", "Packing Slip", 10);
        await service.SetRequirementAsync(Scope, type.Id, true, true, "tester");

        await service.AddContactAsync(Scope, type.Id, " receiving@example.com ", "Receiving", RecipientType.To, "tester");

        ConfigRow row = (await service.LoadAsync(Scope)).Single();
        Assert.AreEqual(1, row.Contacts.Count);
        Assert.AreEqual("receiving@example.com", row.Contacts[0].Email, "The address must be trimmed.");
    }

    [TestMethod]
    public async Task AddContact_WithNoDocumentTypeIsACatchAll()
    {
        (CustomerConfigService service, HermesContext seed) = NewService();
        DocumentType type = AddType(seed, "PACKSLIP", "Packing Slip", 10);
        await service.SetRequirementAsync(Scope, type.Id, true, true, "tester");

        await service.AddContactAsync(Scope, null, "archive@example.com", null, RecipientType.Cc, "tester");

        IReadOnlyList<ConfigContact> catchAll = await service.LoadCatchAllContactsAsync(Scope);
        Assert.AreEqual(1, catchAll.Count);
        Assert.IsNull(catchAll[0].DocumentTypeId, "A null document type means every document.");

        // It must not also appear against a specific document on this screen, which
        // edits per-document rows only.
        ConfigRow row = (await service.LoadAsync(Scope)).Single();
        Assert.AreEqual(0, row.Contacts.Count);
    }

    [TestMethod]
    public async Task AddContact_ReactivatesAPreviouslyRemovedAddressInsteadOfDuplicating()
    {
        // The uniqueness index is filtered on IsActive precisely so this works.
        (CustomerConfigService service, HermesContext seed) = NewService();
        DocumentType type = AddType(seed, "PACKSLIP", "Packing Slip", 10);
        await service.SetRequirementAsync(Scope, type.Id, true, true, "tester");

        await service.AddContactAsync(Scope, type.Id, "receiving@example.com", null, RecipientType.To, "tester");
        ConfigContact contact = (await service.LoadAsync(Scope)).Single().Contacts.Single();

        await service.DeactivateContactAsync(contact.Id, "tester");
        await service.AddContactAsync(Scope, type.Id, "receiving@example.com", "Back again", RecipientType.To, "tester");

        await using HermesContext verify = NewContext(seed);
        Assert.AreEqual(1, verify.CustomerContacts.Count(), "Re-adding must reuse the row, not duplicate it.");
        Assert.IsTrue(verify.CustomerContacts.Single().IsActive);
        Assert.AreEqual("Back again", verify.CustomerContacts.Single().ContactName);
    }

    [TestMethod]
    public async Task DeactivateContact_SoftDeletesAndRecordsWho()
    {
        (CustomerConfigService service, HermesContext seed) = NewService();
        DocumentType type = AddType(seed, "PACKSLIP", "Packing Slip", 10);
        await service.SetRequirementAsync(Scope, type.Id, true, true, "tester");
        await service.AddContactAsync(Scope, type.Id, "receiving@example.com", null, RecipientType.To, "tester");

        ConfigContact contact = (await service.LoadAsync(Scope)).Single().Contacts.Single();
        await service.DeactivateContactAsync(contact.Id, "remover");

        await using HermesContext verify = NewContext(seed);
        CustomerContact row = verify.CustomerContacts.Single();
        Assert.IsFalse(row.IsActive);
        Assert.AreEqual("remover", row.ModifiedBy);
    }

    [TestMethod]
    public async Task Load_TreatsABlankSiteAsAllSites()
    {
        // Blank and whitespace must normalise to null, otherwise the row is written
        // against an empty-string site and never matches at lookup time.
        (CustomerConfigService service, HermesContext seed) = NewService();
        DocumentType type = AddType(seed, "PACKSLIP", "Packing Slip", 10);

        ConfigScope blankSite = new(Cust, 1, "   ");
        await service.SetRequirementAsync(blankSite, type.Id, true, true, "tester");

        await using HermesContext verify = NewContext(seed);
        Assert.IsNull(verify.CustomerDocumentRequirements.Single().SiteRef);

        // And it reads back through the equivalent null-site scope.
        Assert.IsTrue((await service.LoadAsync(new ConfigScope(Cust, 1, null))).Single().IsConfigured);
    }

    [TestMethod]
    public async Task ListConfiguredScopes_IncludesAScopeThatOnlyHasContacts()
    {
        // Half-finished configuration must stay visible, or it becomes unreachable.
        (CustomerConfigService service, HermesContext seed) = NewService();
        AddType(seed, "PACKSLIP", "Packing Slip", 10);

        await service.AddContactAsync(Scope, null, "archive@example.com", null, RecipientType.Cc, "tester");

        IReadOnlyList<ConfigScopeSummary> scopes = await service.ListConfiguredScopesAsync();
        Assert.AreEqual(1, scopes.Count);
        Assert.AreEqual(Cust, scopes[0].Scope.CustNum);

        // Contacts but no requirements: the counts are what make that visible.
        Assert.AreEqual(0, scopes[0].RequiredDocuments);
        Assert.AreEqual(1, scopes[0].Recipients);
    }

    [TestMethod]
    public async Task SetRequirement_StoresTheSiteInUpperCase()
    {
        // A site reference is an identifier. SQL Server's collation here is
        // case-insensitive so mixed casing compares equal and hides itself, but any
        // comparison evaluated in memory is case-sensitive - including every test in
        // this suite, which runs on the in-memory provider.
        (CustomerConfigService service, HermesContext seed) = NewService();
        DocumentType slip = AddType(seed, "PACKSLIP", "Packing Slip", 10);

        ConfigScope lowerCase = Scope with { SiteRef = "ecd" };

        Assert.IsTrue((await service.SetRequirementAsync(lowerCase, slip.Id, true, true, "tester")).Ok);

        await using HermesContext verify = seed;
        CustomerDocumentRequirement stored =
            await verify.CustomerDocumentRequirements.SingleAsync();

        Assert.AreEqual("ECD", stored.SiteRef);
    }

    [TestMethod]
    public async Task SetRequirement_TreatsDifferentlyCasedSitesAsOneScope()
    {
        // The failure this prevents: configuring "ecd" and "ECD" separately, then a
        // packet at ECD matching only half of it.
        (CustomerConfigService service, HermesContext seed) = NewService();
        DocumentType slip = AddType(seed, "PACKSLIP", "Packing Slip", 10);

        await service.SetRequirementAsync(Scope with { SiteRef = "ecd" }, slip.Id, true, true, "tester");
        await service.SetRequirementAsync(Scope with { SiteRef = "ECD" }, slip.Id, true, false, "tester");

        await using HermesContext verify = seed;

        Assert.AreEqual(1, await verify.CustomerDocumentRequirements.CountAsync(),
            "The second call must update the first row, not create a second site.");
    }

    [TestMethod]
    public async Task AddContact_StoresTheSiteInUpperCase()
    {
        (CustomerConfigService service, HermesContext seed) = NewService();
        DocumentType slip = AddType(seed, "PACKSLIP", "Packing Slip", 10);

        ConfigScope lowerCase = Scope with { SiteRef = "ecd" };

        await service.SetRequirementAsync(lowerCase, slip.Id, true, true, "tester");
        await service.AddContactAsync(lowerCase, slip.Id, "ap@example.com", null, RecipientType.To, "tester");

        await using HermesContext verify = seed;

        Assert.AreEqual("ECD", (await verify.CustomerContacts.SingleAsync()).SiteRef);
    }

    [TestMethod]
    public async Task SetRequirement_LeavesAnAllSitesScopeAsNull()
    {
        // Null means "every site" and is not a value to be upper-cased.
        (CustomerConfigService service, HermesContext seed) = NewService();
        DocumentType slip = AddType(seed, "PACKSLIP", "Packing Slip", 10);

        await service.SetRequirementAsync(
            Scope with { SiteRef = "   " }, slip.Id, true, true, "tester");

        await using HermesContext verify = seed;

        Assert.IsNull((await verify.CustomerDocumentRequirements.SingleAsync()).SiteRef);
    }

    [TestMethod]
    public async Task SetRequirement_RefusesToMakeTheLastRequiredDocumentOptional()
    {
        // A customer with only optional documents can never be completed: completeness
        // counts required documents, so distribution would refuse every packet forever.
        (CustomerConfigService service, HermesContext seed) = NewService();
        DocumentType slip = AddType(seed, "PACKSLIP", "Packing Slip", 10);
        DocumentType invoice = AddType(seed, "COMMINV", "Commercial Invoice", 20);

        await service.SetRequirementAsync(Scope, slip.Id, true, isRequired: true, "tester");
        await service.SetRequirementAsync(Scope, invoice.Id, true, isRequired: false, "tester");

        ConfigChangeResult result =
            await service.SetRequirementAsync(Scope, slip.Id, true, isRequired: false, "tester");

        Assert.IsFalse(result.Ok);
        StringAssert.Contains(result.Error, "only optional");
        StringAssert.Contains(result.Error, "PACKSLIP", "The message should name what would be left.");

        // Nothing may have been written - a refused change must not half-apply.
        Assert.IsTrue(
            (await service.LoadAsync(Scope)).Single(r => r.DocumentTypeId == slip.Id).IsRequired,
            "PACKSLIP must still be required.");
    }

    [TestMethod]
    public async Task SetRequirement_RefusesToRemoveTheLastRequiredDocumentWhenOptionalsRemain()
    {
        // Unchecking is the other way into the same invalid state.
        (CustomerConfigService service, HermesContext seed) = NewService();
        DocumentType slip = AddType(seed, "PACKSLIP", "Packing Slip", 10);
        DocumentType invoice = AddType(seed, "COMMINV", "Commercial Invoice", 20);

        await service.SetRequirementAsync(Scope, slip.Id, true, isRequired: true, "tester");
        await service.SetRequirementAsync(Scope, invoice.Id, true, isRequired: false, "tester");

        ConfigChangeResult result =
            await service.SetRequirementAsync(Scope, slip.Id, configured: false, isRequired: true, "tester");

        Assert.IsFalse(result.Ok);
        Assert.IsTrue(
            (await service.LoadAsync(Scope)).Single(r => r.DocumentTypeId == slip.Id).IsConfigured,
            "PACKSLIP must still be configured.");
    }

    [TestMethod]
    public async Task SetRequirement_AllowsRemovingTheLastDocumentAltogether()
    {
        // Leaving a customer with NO configuration is legitimate - the checklist reports
        // it as an actionable condition. Only the half-configured state is forbidden.
        (CustomerConfigService service, HermesContext seed) = NewService();
        DocumentType slip = AddType(seed, "PACKSLIP", "Packing Slip", 10);

        await service.SetRequirementAsync(Scope, slip.Id, true, isRequired: true, "tester");

        ConfigChangeResult result =
            await service.SetRequirementAsync(Scope, slip.Id, configured: false, isRequired: true, "tester");

        Assert.IsTrue(result.Ok, result.Error);
    }

    [TestMethod]
    public async Task SetRequirement_AllowsTheFirstDocumentToBeAddedAsOptionalThenCorrected()
    {
        // The rule is about the scope as a whole, not about any one row. Adding a single
        // optional document to an empty scope leaves nothing required, so it is refused
        // - the required one has to come first.
        (CustomerConfigService service, HermesContext seed) = NewService();
        DocumentType invoice = AddType(seed, "COMMINV", "Commercial Invoice", 20);

        ConfigChangeResult refused =
            await service.SetRequirementAsync(Scope, invoice.Id, true, isRequired: false, "tester");

        Assert.IsFalse(refused.Ok, "An empty scope cannot start with an optional document.");

        DocumentType slip = AddType(seed, "PACKSLIP", "Packing Slip", 10);

        Assert.IsTrue((await service.SetRequirementAsync(Scope, slip.Id, true, true, "tester")).Ok);
        Assert.IsTrue((await service.SetRequirementAsync(Scope, invoice.Id, true, false, "tester")).Ok,
            "Once something is required, an optional document is fine.");
    }

    [TestMethod]
    public async Task SetRequirement_JudgesEachScopeIndependently()
    {
        // Another ship-to having a required document must not excuse this one.
        (CustomerConfigService service, HermesContext seed) = NewService();
        DocumentType slip = AddType(seed, "PACKSLIP", "Packing Slip", 10);
        DocumentType invoice = AddType(seed, "COMMINV", "Commercial Invoice", 20);

        ConfigScope other = Scope with { CustSeq = 99 };

        await service.SetRequirementAsync(other, slip.Id, true, isRequired: true, "tester");

        ConfigChangeResult result =
            await service.SetRequirementAsync(Scope, invoice.Id, true, isRequired: false, "tester");

        Assert.IsFalse(result.Ok);
    }

    [TestMethod]
    public async Task ListConfiguredScopes_CountsRequiredOptionalAndRecipientsSeparately()
    {
        (CustomerConfigService service, HermesContext seed) = NewService();
        DocumentType required = AddType(seed, "PACKSLIP", "Packing Slip", 10);
        DocumentType optional = AddType(seed, "CUSTOMDOC", "Custom Document", 20);

        await service.SetRequirementAsync(Scope, required.Id, true, isRequired: true, "tester");
        await service.SetRequirementAsync(Scope, optional.Id, true, isRequired: false, "tester");
        await service.AddContactAsync(Scope, required.Id, "a@example.com", null, RecipientType.To, "tester");
        await service.AddContactAsync(Scope, null, "b@example.com", null, RecipientType.Cc, "tester");

        ConfigScopeSummary summary = (await service.ListConfiguredScopesAsync()).Single();

        Assert.AreEqual(1, summary.RequiredDocuments);
        Assert.AreEqual(1, summary.OptionalDocuments);
        Assert.AreEqual(2, summary.Recipients);
    }

    [TestMethod]
    public async Task ListConfiguredScopes_ExcludesDeactivatedRowsFromTheCountsButKeepsTheScope()
    {
        // A scope whose rows are all deactivated still exists and someone may want to
        // re-enable it, so it must not vanish from the table.
        (CustomerConfigService service, HermesContext seed) = NewService();
        DocumentType type = AddType(seed, "PACKSLIP", "Packing Slip", 10);

        await service.SetRequirementAsync(Scope, type.Id, true, true, "tester");
        await service.SetRequirementAsync(Scope, type.Id, false, true, "tester");

        ConfigScopeSummary summary = (await service.ListConfiguredScopesAsync()).Single();

        Assert.AreEqual(0, summary.RequiredDocuments);
        Assert.AreEqual(Cust, summary.Scope.CustNum);
    }

    [TestMethod]
    public async Task RemoveScope_DeactivatesEveryRequirementAndRecipientWithoutDeleting()
    {
        (CustomerConfigService service, HermesContext seed) = NewService();
        DocumentType slip = AddType(seed, "PACKSLIP", "Packing Slip", 10);
        DocumentType invoice = AddType(seed, "COMMINV", "Commercial Invoice", 20);

        await service.SetRequirementAsync(Scope, slip.Id, true, true, "tester");
        await service.SetRequirementAsync(Scope, invoice.Id, true, false, "tester");
        await service.AddContactAsync(Scope, slip.Id, "a@example.com", null, RecipientType.To, "tester");
        await service.AddContactAsync(Scope, null, "b@example.com", null, RecipientType.Cc, "tester");

        int affected = await service.RemoveScopeAsync(Scope, "remover");

        Assert.AreEqual(4, affected, "Two requirements and two recipients.");

        await using HermesContext verify = NewContext(seed);
        Assert.AreEqual(2, verify.CustomerDocumentRequirements.Count(), "Rows must survive.");
        Assert.AreEqual(2, verify.CustomerContacts.Count(), "Rows must survive.");
        Assert.IsTrue(verify.CustomerDocumentRequirements.All(r => !r.IsActive));
        Assert.IsTrue(verify.CustomerContacts.All(k => !k.IsActive));
        Assert.IsTrue(verify.CustomerDocumentRequirements.All(r => r.ModifiedBy == "remover"));
    }

    [TestMethod]
    public async Task RemoveScope_LeavesOtherScopesAlone()
    {
        (CustomerConfigService service, HermesContext seed) = NewService();
        DocumentType slip = AddType(seed, "PACKSLIP", "Packing Slip", 10);

        ConfigScope other = new(Cust, 2, "ECD");
        await service.SetRequirementAsync(Scope, slip.Id, true, true, "tester");
        await service.SetRequirementAsync(other, slip.Id, true, true, "tester");

        await service.RemoveScopeAsync(Scope, "remover");

        await using HermesContext verify = NewContext(seed);
        Assert.AreEqual(1, verify.CustomerDocumentRequirements.Count(r => r.CustSeq == 2 && r.IsActive),
            "A different ship-to must be untouched.");
    }

    [TestMethod]
    public async Task RemoveScope_MarksTheScopeRemovedButKeepsItListedSoItCanBeReopened()
    {
        (CustomerConfigService service, HermesContext seed) = NewService();
        DocumentType slip = AddType(seed, "PACKSLIP", "Packing Slip", 10);
        await service.SetRequirementAsync(Scope, slip.Id, true, true, "tester");

        await service.RemoveScopeAsync(Scope, "remover");

        ConfigScopeSummary summary = (await service.ListConfiguredScopesAsync()).Single();
        Assert.IsTrue(summary.IsRemoved);
        Assert.AreEqual(0, summary.RequiredDocuments);

        // Re-enabling is what the surviving rows are for.
        await service.SetRequirementAsync(Scope, slip.Id, true, true, "restorer");
        Assert.IsFalse((await service.ListConfiguredScopesAsync()).Single().IsRemoved);
    }

    [TestMethod]
    public async Task RemoveScope_IsHarmlessWhenThereIsNothingActive()
    {
        (CustomerConfigService service, _) = NewService();

        int affected = await service.RemoveScopeAsync(Scope, "remover");

        Assert.AreEqual(0, affected);
    }

    [TestMethod]
    public void Scope_DescribesNullsAsAllRatherThanBlank()
    {
        Assert.AreEqual("9033502 · ship-to 1 · site ECD", Scope.Describe());
        Assert.AreEqual("9033502 · all ship-tos · all sites", new ConfigScope(Cust, null, null).Describe());
    }

    // ------------------------------------------------------------------ helpers

    private static string? currentDatabase;

    private static (CustomerConfigService, HermesContext) NewService()
    {
        currentDatabase = Guid.NewGuid().ToString();
        InMemoryFactory factory = new(currentDatabase);
        return (new CustomerConfigService(factory, new PacketStatusInvalidator(factory, NullLogger<PacketStatusInvalidator>.Instance),
            NullLogger<CustomerConfigService>.Instance),
                factory.CreateDbContext());
    }

    private static HermesContext NewContext(HermesContext _) =>
        new InMemoryFactory(currentDatabase!).CreateDbContext();

    private static DocumentType AddType(
        HermesContext context, string code, string name, int sort, bool isActive = true)
    {
        DocumentType type = new()
        {
            Code = code,
            Name = name,
            SortOrder = sort,
            TypicalSource = "Syteline",
            IsActive = isActive,
            CreatedOn = DateTime.UtcNow,
            CreatedBy = "tester"
        };
        context.DocumentTypes.Add(type);
        context.SaveChanges();
        return type;
    }

    private sealed class InMemoryFactory(string databaseName) : IDbContextFactory<HermesContext>
    {
        public HermesContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<HermesContext>()
                .UseInMemoryDatabase(databaseName)
                .Options);
    }
}
