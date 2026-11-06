using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Services;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Hermes.Tests;

/// <summary>
/// Covers the "Already configured" table on the admin screen.
/// </summary>
/// <remarks>
/// Separate from <see cref="CustomerConfigServiceTests"/> because the list is a Dapper
/// query, which the EF in-memory provider cannot run. These need a real SQL Server and
/// are skipped, not failed, when none is reachable - the same arrangement as
/// <see cref="TransactionFilterLookupTests"/>. Point them elsewhere with HERMES_TEST_SQL.
///
/// Unlike those, these WRITE. Each test uses a customer number of its own that no real
/// customer has, reads only that customer's rows back, and deletes them afterwards, so
/// they can run against a database with real configuration in it. Document types are
/// borrowed from whatever the database already has rather than created, since those
/// are shared.
/// </remarks>
[TestClass]
public sealed class ConfiguredScopeListTests
{
    private string custNum = default!;
    private string connectionString = default!;
    private CustomerConfigService service = default!;
    private int[] typeIds = default!;

    [TestInitialize]
    public async Task Initialise()
    {
        connectionString = Environment.GetEnvironmentVariable("HERMES_TEST_SQL") ?? DefaultConnection;

        try
        {
            await using SqlConnection probe = new(connectionString);
            await probe.OpenAsync();
        }
        catch (Exception ex)
        {
            Assert.Inconclusive(
                $"No SQL Server reachable, so the configured-scope query cannot be exercised. " +
                $"Set HERMES_TEST_SQL to run it. ({ex.GetType().Name}: {ex.Message})");
        }

        // NVARCHAR(20). Prefixed so a row left behind by a killed run is recognisable.
        custNum = "ZZTEST" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();

        SqlServerFactory factory = new(connectionString);
        service = new CustomerConfigService(
            factory,
            new PacketStatusInvalidator(factory, NullLogger<PacketStatusInvalidator>.Instance),
            NullLogger<CustomerConfigService>.Instance);

        await using HermesContext context = factory.CreateDbContext();
        typeIds = await context.DocumentTypes
            .Where(d => d.IsActive)
            .OrderBy(d => d.Id)
            .Select(d => d.Id)
            .Take(2)
            .ToArrayAsync();

        if (typeIds.Length < 2)
        {
            Assert.Inconclusive("This database has fewer than two active document types to configure.");
        }
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        if (custNum is null)
        {
            return;
        }

        await using HermesContext context = new SqlServerFactory(connectionString).CreateDbContext();
        await context.CustomerDocumentRequirements.Where(r => r.CustNum == custNum).ExecuteDeleteAsync();
        await context.CustomerContacts.Where(k => k.CustNum == custNum).ExecuteDeleteAsync();
    }

    [TestMethod]
    public async Task CountsRequiredOptionalAndRecipientsSeparately()
    {
        ConfigScope scope = new(custNum, 1, "ECD");

        await service.SetRequirementAsync(scope, typeIds[0], true, isRequired: true, "tester");
        await service.SetRequirementAsync(scope, typeIds[1], true, isRequired: false, "tester");
        await service.AddContactAsync(scope, typeIds[0], "a@example.com", null, RecipientType.To, "tester");
        await service.AddContactAsync(scope, null, "b@example.com", null, RecipientType.Cc, "tester");

        ConfigScopeSummary summary = (await Mine()).Single();

        Assert.AreEqual(scope, summary.Scope);
        Assert.AreEqual(1, summary.RequiredDocuments);
        Assert.AreEqual(1, summary.OptionalDocuments);
        Assert.AreEqual(2, summary.Recipients);
    }

    [TestMethod]
    public async Task IncludesAScopeThatOnlyHasContacts()
    {
        // Half-finished configuration must stay visible, or it becomes unreachable.
        await service.AddContactAsync(new ConfigScope(custNum, 1, "ECD"), null,
            "archive@example.com", null, RecipientType.Cc, "tester");

        ConfigScopeSummary summary = (await Mine()).Single();

        Assert.AreEqual(0, summary.RequiredDocuments);
        Assert.AreEqual(1, summary.Recipients);
    }

    [TestMethod]
    public async Task KeepsNullShipToAndSiteAsOneScope()
    {
        // Null means "all ship-tos" / "all sites". The query must group the requirement
        // and the contact for that scope together - a join on the nullable columns would
        // have split them into two rows.
        ConfigScope everywhere = new(custNum, null, null);

        await service.SetRequirementAsync(everywhere, typeIds[0], true, true, "tester");
        await service.AddContactAsync(everywhere, typeIds[0], "a@example.com", null, RecipientType.To, "tester");

        ConfigScopeSummary summary = (await Mine()).Single();

        Assert.AreEqual(everywhere, summary.Scope);
        Assert.AreEqual(1, summary.RequiredDocuments);
        Assert.AreEqual(1, summary.Recipients);
    }

    [TestMethod]
    public async Task ListsEachScopeOfACustomerSeparately()
    {
        await service.SetRequirementAsync(new ConfigScope(custNum, 1, "ECD"), typeIds[0], true, true, "tester");
        await service.SetRequirementAsync(new ConfigScope(custNum, 2, "ECD"), typeIds[0], true, true, "tester");
        await service.SetRequirementAsync(new ConfigScope(custNum, null, "ECD"), typeIds[0], true, true, "tester");

        Assert.AreEqual(3, (await Mine()).Count);
    }

    [TestMethod]
    public async Task ExcludesDeactivatedRowsFromTheCountsButKeepsTheScope()
    {
        // A scope whose rows are all deactivated still exists and someone may want to
        // re-enable it, so it must not vanish from the table.
        ConfigScope scope = new(custNum, 1, "ECD");

        await service.SetRequirementAsync(scope, typeIds[0], true, true, "tester");
        await service.SetRequirementAsync(scope, typeIds[0], false, true, "tester");

        ConfigScopeSummary summary = (await Mine()).Single();

        Assert.AreEqual(0, summary.RequiredDocuments);
        Assert.AreEqual(scope, summary.Scope);
    }

    [TestMethod]
    public async Task ARemovedScopeStaysListedSoItCanBeReopened()
    {
        ConfigScope scope = new(custNum, 1, "ECD");
        await service.SetRequirementAsync(scope, typeIds[0], true, true, "tester");

        await service.RemoveScopeAsync(scope, "remover");

        ConfigScopeSummary summary = (await Mine()).Single();
        Assert.IsTrue(summary.IsRemoved);
        Assert.AreEqual(0, summary.RequiredDocuments);

        // Re-enabling is what the surviving rows are for.
        await service.SetRequirementAsync(scope, typeIds[0], true, true, "restorer");
        Assert.IsFalse((await Mine()).Single().IsRemoved);
    }

    // ------------------------------------------------------------------ plumbing

    private const string DefaultConnection =
        "Server=localhost;Database=Hermes;Integrated Security=true;Encrypt=false;Connect Timeout=3";

    /// <summary>This test's customer only - the database may hold real configuration.</summary>
    private async Task<List<ConfigScopeSummary>> Mine() =>
        (await service.ListConfiguredScopesAsync()).Where(s => s.Scope.CustNum == custNum).ToList();

    private sealed class SqlServerFactory(string connectionString) : IDbContextFactory<HermesContext>
    {
        public HermesContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<HermesContext>()
                .UseSqlServer(connectionString)
                .Options);
    }
}
