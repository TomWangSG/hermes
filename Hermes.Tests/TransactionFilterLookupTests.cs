using System.Data.Common;
using Hermes.EFContexts;
using Hermes.Modules.Services;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Hermes.Tests;

/// <summary>
/// Covers the cascading filter lookups behind the dashboard and Transactions screens.
/// </summary>
/// <remarks>
/// Split in two deliberately.
///
/// The LABEL tests run everywhere. They cover the branching a human sees - a ship-to with
/// no address, an address spanning several lines, a customer with no name - which is pure
/// logic and needs no database.
///
/// The QUERY tests need a real SQL Server, because the lookups are Dapper and the EF
/// in-memory provider has no connection to hand it. They are skipped, not failed, when no
/// database is reachable, so a build agent without one stays green. Point them somewhere
/// else with HERMES_TEST_SQL.
///
/// They assert INVARIANTS rather than values. Which customers exist depends on whose
/// database this runs against, but "a scoped list is a subset of an unscoped one" and
/// "no entry is blank" hold against any data at all - and those are the properties that
/// actually broke during development.
/// </remarks>
[TestClass]
public sealed class TransactionFilterLookupTests
{
    // ------------------------------------------------------------------ labels

    [TestMethod]
    public void AShipToWithNoAddressIsLabelledByItsSequenceAlone()
    {
        // Most packets carry no address snapshot - it arrived later than they did - and
        // "4 - " reads as broken where "4" merely reads as terse.
        Assert.AreEqual("4", new ShipToOption(4, null).Display);
        Assert.AreEqual("4", new ShipToOption(4, "   ").Display);
        Assert.AreEqual("4", new ShipToOption(4, "\n\n").Display);
    }

    [TestMethod]
    public void AShipToAddressIsCutToItsFirstLine()
    {
        // The snapshot is a full postal address. The whole of it would not fit in a
        // select, let alone read as one line.
        ShipToOption option = new(15, "Plant 2449 c/o:\nExpress Cross Border Logistics\nMcAllen TX 78503");

        Assert.AreEqual("15 - Plant 2449 c/o:", option.Display);
    }

    [TestMethod]
    public void ALeadingBlankLineDoesNotProduceAnEmptyLabel()
    {
        Assert.AreEqual("15 - Real Street", new ShipToOption(15, "\n  \nReal Street\nMore").Display);
    }

    [TestMethod]
    public void ACustomerWithNoNameIsLabelledByItsNumberAlone()
    {
        Assert.AreEqual("9033502", new CustomerOption("9033502", null).Display);
        Assert.AreEqual("9033502", new CustomerOption("9033502", "  ").Display);
    }

    [TestMethod]
    public void ACustomerWithANameShowsBoth()
    {
        // The number is what the filter applies; the name is why a human recognises it.
        Assert.AreEqual("147814 - Sanmina Corporation",
            new CustomerOption("147814", "Sanmina Corporation").Display);
    }

    // ------------------------------------------------------------------ queries

    [TestMethod]
    public async Task NoLookupEverOffersABlankEntry()
    {
        // A packet mirrored before its key fields arrive leaves an empty string behind.
        // Those columns are NOT NULL but not non-empty, and a blank option renders as an
        // unlabelled row that filters everything out when picked. The local database had
        // one when this was written.
        ITransactionSearchService search = RequireDatabase();

        CollectionAssert.AllItemsAreNotNull((await search.SitesAsync()).ToArray());

        Assert.IsFalse((await search.SitesAsync()).Any(string.IsNullOrWhiteSpace),
            "Sites offered a blank.");
        Assert.IsFalse((await search.CustomersAsync(null, null)).Any(c => string.IsNullOrWhiteSpace(c.CustNum)),
            "Customers offered a blank.");
        Assert.IsFalse((await search.OrdersAsync(null, null, null, null)).Any(string.IsNullOrWhiteSpace),
            "Orders offered a blank.");
        Assert.IsFalse((await search.TrackingNumbersAsync(null, null, null, null, null)).Any(string.IsNullOrWhiteSpace),
            "Tracking numbers offered a blank.");
    }

    [TestMethod]
    public async Task ScopingNarrowsRatherThanReplaces()
    {
        // The property that makes a cascade a cascade. Asserted as a subset rather than
        // against known data, so it holds whoever's database this runs against.
        ITransactionSearchService search = RequireDatabase();

        string[] allSites = [.. await search.SitesAsync()];

        if (allSites.Length == 0)
        {
            Assert.Inconclusive("No packets in this database, so there is nothing to scope.");
        }

        string site = allSites[0];

        string[] allCustomers = [.. (await search.CustomersAsync(null, null)).Select(c => c.CustNum)];
        string[] siteCustomers = [.. (await search.CustomersAsync(site, null)).Select(c => c.CustNum)];

        CollectionAssert.IsSubsetOf(siteCustomers, allCustomers,
            $"Customers at site {site} are not a subset of all customers.");

        if (siteCustomers.Length == 0)
        {
            return;
        }

        string customer = siteCustomers[0];

        string[] siteOrders = [.. await search.OrdersAsync(site, null, null, null)];
        string[] customerOrders = [.. await search.OrdersAsync(site, customer, null, null)];

        CollectionAssert.IsSubsetOf(customerOrders, siteOrders,
            $"Orders for customer {customer} are not a subset of the site's orders.");

        string[] customerTracking =
            [.. await search.TrackingNumbersAsync(site, customer, null, null, null)];

        if (customerOrders.Length > 0)
        {
            string[] orderTracking =
                [.. await search.TrackingNumbersAsync(site, customer, null, customerOrders[0], null)];

            CollectionAssert.IsSubsetOf(orderTracking, customerTracking,
                "Tracking numbers for one order are not a subset of the customer's.");
        }
    }

    [TestMethod]
    public async Task ASearchTermNarrowsFurtherStill()
    {
        ITransactionSearchService search = RequireDatabase();

        CustomerOption[] all = [.. await search.CustomersAsync(null, null)];

        if (all.Length == 0)
        {
            Assert.Inconclusive("No customers in this database.");
        }

        // A fragment of a real number must still find that number. Searching for the whole
        // thing would pass even if the term were ignored entirely.
        string fragment = all[0].CustNum[..Math.Min(3, all[0].CustNum.Length)];

        CustomerOption[] matched = [.. await search.CustomersAsync(null, fragment)];

        Assert.IsTrue(matched.Length <= all.Length, "A search returned more than no search.");
        Assert.IsTrue(matched.Any(c => c.CustNum == all[0].CustNum),
            $"Searching '{fragment}' lost the customer it came from.");
        Assert.IsTrue(matched.All(c => c.CustNum.Contains(fragment, StringComparison.OrdinalIgnoreCase)
                                       || (c.CustomerName ?? string.Empty).Contains(fragment, StringComparison.OrdinalIgnoreCase)),
            "A match contained the term in neither its number nor its name.");
    }

    [TestMethod]
    public async Task TheCapIsHonoured()
    {
        // The control stays responsive only because the list cannot grow without bound.
        ITransactionSearchService search = RequireDatabase();

        Assert.IsTrue((await search.CustomersAsync(null, null, take: 1)).Count <= 1);
        Assert.IsTrue((await search.OrdersAsync(null, null, null, null, take: 1)).Count <= 1);
        Assert.IsTrue((await search.TrackingNumbersAsync(null, null, null, null, null, take: 1)).Count <= 1);
    }

    [TestMethod]
    public async Task ShipTosAreScopedToTheirCustomer()
    {
        // A sequence is numbered PER CUSTOMER - sequence 4 is a different place for every
        // customer that has one - which is why the screen refuses to list them unscoped.
        ITransactionSearchService search = RequireDatabase();

        CustomerOption[] customers = [.. await search.CustomersAsync(null, null)];

        if (customers.Length == 0)
        {
            Assert.Inconclusive("No customers in this database.");
        }

        int[] all = [.. (await search.ShipTosAsync(null, null)).Select(s => s.CustSeq)];
        int[] scoped = [.. (await search.ShipTosAsync(null, customers[0].CustNum)).Select(s => s.CustSeq)];

        CollectionAssert.IsSubsetOf(scoped, all);
    }

    // ------------------------------------------------------------------ plumbing

    private const string DefaultConnection =
        "Server=localhost;Database=Hermes;Integrated Security=true;Encrypt=false;Connect Timeout=3";

    /// <summary>
    /// The service against a real database, or an inconclusive result when there is none.
    /// </summary>
    /// <remarks>
    /// Inconclusive rather than failed on purpose: these cover SQL that only a real server
    /// can run, and a build agent without one has not found a defect - it has found no
    /// database. Failing there would train people to ignore a red build.
    /// </remarks>
    private static ITransactionSearchService RequireDatabase()
    {
        string connectionString =
            Environment.GetEnvironmentVariable("HERMES_TEST_SQL") ?? DefaultConnection;

        try
        {
            using SqlConnection probe = new(connectionString);
            probe.Open();
        }
        catch (Exception ex)
        {
            Assert.Inconclusive(
                $"No SQL Server reachable, so the Dapper lookups cannot be exercised. " +
                $"Set HERMES_TEST_SQL to run them. ({ex.GetType().Name}: {ex.Message})");
        }

        return new TransactionSearchService(
            new SqlServerFactory(connectionString),
            NullLogger<TransactionSearchService>.Instance);
    }

    private sealed class SqlServerFactory(string connectionString) : IDbContextFactory<HermesContext>
    {
        public HermesContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<HermesContext>()
                .UseSqlServer(connectionString)
                .Options);
    }
}
