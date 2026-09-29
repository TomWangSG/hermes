using Hermes.Modules.Syteline;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Hermes.Tests;

/// <summary>
/// Unit coverage for the Syteline IDO layer. No network: these cover the parts that are
/// easy to get quietly wrong — filter escaping, scope filters, and the ERP's data quirks.
/// </summary>
[TestClass]
public sealed class SytelineIdoTests
{
    // ---------------------------------------------------------------- filter escaping

    [TestMethod]
    public void Quote_DoublesEmbeddedQuotes()
    {
        // IDO filters are evaluated as SQL WHERE clauses server-side, so an unescaped
        // apostrophe is an injection vector, not just a syntax error.
        Assert.AreEqual("'O''Brien'", IdoFilter.Quote("O'Brien"));
    }

    [TestMethod]
    public void Eq_EscapesAnInjectionAttempt()
    {
        string filter = IdoFilter.Eq("tracking_number", "x' OR 1=1 --");

        // The whole payload stays inside one quoted literal: the attacker's quote is
        // doubled, so it cannot terminate the string and open a new clause. Asserting
        // the exact output rather than the absence of a substring - "' OR 1=1" still
        // appears, harmlessly, inside the literal.
        Assert.AreEqual("tracking_number = 'x'' OR 1=1 --'", filter);

        // Balanced quotes are the property that actually matters.
        Assert.AreEqual(0, filter.Count(c => c == '\'') % 2, "Quotes must be balanced.");
    }

    [TestMethod]
    public void EqNoCase_EmitsPlainEqualityWithNoFunctionCall()
    {
        // Mongoose rejects UPPER(...) with IllegalFilterException, and it is not needed:
        // the filter runs server-side against a case-insensitive collation.
        string filter = IdoFilter.EqNoCase("order_number", "ms14157580");

        Assert.AreEqual("order_number = 'ms14157580'", filter);
        Assert.IsFalse(filter.Contains("UPPER", StringComparison.OrdinalIgnoreCase),
            "Functions in an IDO filter are rejected by Syteline.");
    }

    [TestMethod]
    public void NoFilterHelper_EmitsAFunctionCall()
    {
        // Guards the whole helper surface, not just EqNoCase. Verified against the live
        // service: IN lists, NOT IN, IS NULL and parenthesised OR are all accepted, but
        // any FUNCTION call fails with a blanket IllegalFilterException. So this checks
        // for function names, not for parentheses.
        string[] filters =
        [
            IdoFilter.Eq("a", "x"),
            IdoFilter.Eq("a", 1),
            IdoFilter.EqNoCase("a", "x"),
            IdoFilter.In("a", ["x", "y"])!,
            IdoFilter.NotIn("a", ["x"])!,
            IdoFilter.And(IdoFilter.Eq("a", "x"), IdoFilter.In("b", ["y"]))
        ];

        string[] forbidden = ["UPPER(", "LOWER(", "LTRIM(", "RTRIM(", "SUBSTRING(", "CAST(", "CONVERT("];

        foreach (string filter in filters)
        {
            foreach (string function in forbidden)
            {
                Assert.IsFalse(
                    filter.Contains(function, StringComparison.OrdinalIgnoreCase),
                    $"'{filter}' calls {function} — Syteline rejects functions in an IDO filter.");
            }
        }
    }

    [TestMethod]
    public void In_ReturnsNullForAnEmptyList()
    {
        // Null so And() drops the clause, rather than emitting "IN ()" which is invalid.
        Assert.IsNull(IdoFilter.In("ref_type", []));
    }

    [TestMethod]
    public void NotIn_TreatsNullAsNotExcluded()
    {
        // ship_code is nullable; "NOT IN ('COL')" alone would silently drop every row
        // with no ship code, which is 57 rows of real shipments in a 12-month sample.
        string filter = IdoFilter.NotIn("ship_code", ["COL"])!;

        StringAssert.Contains(filter, "IS NULL");
    }

    [TestMethod]
    public void And_SkipsBlankClauses()
    {
        Assert.AreEqual("a = 1 AND c = 3", IdoFilter.And("a = 1", null, "   ", "c = 3"));
    }

    // ------------------------------------------------------------------ load request

    [TestMethod]
    public void LoadRequest_AlwaysAsksForReadOnly()
    {
        string query = new IdoLoadRequest { Properties = ["site_ref"] }.ToQueryString();

        StringAssert.Contains(query, "readOnly=true");
    }

    [TestMethod]
    public void LoadRequest_UsesTheCamelCaseParameterNamesTheServiceRequires()
    {
        // The service is case-sensitive and answers a lowercase parameter name with a
        // bare 400. Confirmed against IDORestServiceSwagger.json.
        string query = new IdoLoadRequest
        {
            Properties = ["site_ref"],
            OrderBy = "ship_date DESC",
            RecordCap = 500,
            Distinct = true
        }.ToQueryString();

        StringAssert.Contains(query, "orderBy=");
        StringAssert.Contains(query, "recordCap=500");
        StringAssert.Contains(query, "readOnly=true");
        Assert.IsFalse(query.Contains("orderby="), "lowercase orderby is rejected by the service");
        Assert.IsFalse(query.Contains("recordcap="), "lowercase recordcap is rejected by the service");
        Assert.IsFalse(query.Contains("readonly="), "lowercase readonly is rejected by the service");
    }

    [TestMethod]
    public void LoadRequest_UrlEncodesTheFilter()
    {
        string query = new IdoLoadRequest
        {
            Properties = ["site_ref", "order_number"],
            Filter = IdoFilter.Eq("order_number", "MS 14157580")
        }.ToQueryString();

        Assert.IsFalse(query.Contains("MS 14157580"), "A raw space would break the query string.");
        StringAssert.Contains(query, "filter=");
    }

    // --------------------------------------------------------------------- allowlist

    [TestMethod]
    public void Allowlist_PermitsTheThreeConfiguredIdos()
    {
        IIdoAllowlist allowlist = BuildAllowlist();

        Assert.IsTrue(allowlist.IsAllowed("IND_st_hdr_msts"));
        Assert.IsTrue(allowlist.IsAllowed("SLCoAlls"));
        Assert.IsTrue(allowlist.IsAllowed("SLCustAddrs"));
    }

    [TestMethod]
    public void Allowlist_IsCaseInsensitive()
    {
        Assert.IsTrue(BuildAllowlist().IsAllowed("ind_st_hdr_msts"));
    }

    [TestMethod]
    public void Allowlist_RejectsAnythingElse()
    {
        IIdoAllowlist allowlist = BuildAllowlist();

        Assert.IsFalse(allowlist.IsAllowed("SLItems"));
        Assert.ThrowsExactly<IdoNotAllowedException>(() => allowlist.EnsureAllowed("SLItems"));
    }

    private static IIdoAllowlist BuildAllowlist() =>
        new IdoAllowlist(Options.Create(new SytelineOptions
        {
            BaseUrl = "https://example/ido",
            Username = "u",
            Password = "p",
            Idos = new SytelineOptions.IdoNames
            {
                ShipmentHeader = "IND_st_hdr_msts",
                CustomerOrder = "SLCoAlls",
                CustomerAddress = "SLCustAddrs"
            }
        }));

    // ------------------------------------------------------------------- ERP quirks

    [TestMethod]
    public void ShipDate_ParsesToDatePrecision()
    {
        // Time of day must be discarded: it is what merges same-day packages into one
        // packet. 2,407 rows in a 12-month sample share an order and a day but differ
        // by time.
        ShipmentHeaderRow row = new() { ShipDateRaw = "2026-09-04T08:09:31" };

        Assert.AreEqual(new DateOnly(2026, 9, 4), row.ShipDate);
    }

    [DataTestMethod]
    [DataRow("20240613 15:57:57.000", 2024, 6, 13)]  // the format the live service returns
    [DataRow("20240613 15:57:57", 2024, 6, 13)]
    [DataRow("20240613", 2024, 6, 13)]
    [DataRow("2024-06-13 15:57:57.000", 2024, 6, 13)]
    [DataRow("2024-06-13T15:57:57", 2024, 6, 13)]
    [DataRow("2024-06-13", 2024, 6, 13)]
    public void ShipDate_ParsesTheFormatsSytelineActuallyEmits(string raw, int y, int m, int d)
    {
        // "20240613 15:57:57.000" has no date separators, so DateTime.TryParse alone
        // returns null and the row is dropped - which once made a working lookup return
        // "no shipment found". Observed live on IND_st_hdr_msts.
        Assert.AreEqual(new DateOnly(y, m, d), new ShipmentHeaderRow { ShipDateRaw = raw }.ShipDate);
    }

    [TestMethod]
    public void ShipDate_ReturnsNullRatherThanThrowingOnGarbage()
    {
        // Syteline can return non-ISO date strings. One bad value must not fail the
        // whole load.
        Assert.IsNull(new ShipmentHeaderRow { ShipDateRaw = "not a date" }.ShipDate);
        Assert.IsNull(new ShipmentHeaderRow { ShipDateRaw = null }.ShipDate);
    }

    [DataTestMethod]
    [DataRow("471692157058", true)]
    [DataRow("1Z13X8060361373668", true)]
    [DataRow("COL", false)]
    [DataRow("N/A", false)]
    [DataRow("ICA TRUCK", false)]
    [DataRow("waiting on forwarder", false)]
    [DataRow("", false)]
    [DataRow(null, false)]
    public void UsableTrackingNumber_RejectsFreeTextPlaceholders(string? value, bool expected)
    {
        // tracking_number is free text in Syteline. "COL" alone appears on 4,865 rows
        // spanning 4,487 orders, so treating placeholders as real would make one search
        // term match thousands of unrelated shipments.
        Assert.AreEqual(expected, ShipmentHeaderRow.IsUsableTrackingNumber(value));
    }

    [TestMethod]
    public void CustNum_IsTrimmed()
    {
        // Syteline space-pads customer numbers; "  90160" must match "90160".
        Assert.AreEqual("90160", new CustomerOrderRow { CustNumRaw = "  90160" }.CustNum);
    }

    [TestMethod]
    public void ShipmentHeaderProperties_DoNotIncludeTpCode()
    {
        // tp_code is declared on IND_st_hdr_msts but has no backing column, so
        // requesting it fails the load.
        Assert.IsFalse(ShipmentHeaderRow.Properties.Contains("tp_code"));
    }
}
