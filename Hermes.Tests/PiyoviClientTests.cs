using System.Net;
using System.Text;
using System.Text.Json;
using Indium.Piyovi;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Hermes.Tests;

/// <summary>
/// The Piyovi client against canned responses shaped like the real ones - including the
/// two Piyovi quirks that would otherwise surface as errors: "no records" is a 400, and
/// that 400 is not wrapped in <c>payload</c> the way a 200 is.
/// </summary>
/// <remarks>
/// Built through <see cref="PiyoviServiceCollectionExtensions.AddPiyovi"/>, not by hand,
/// so the headers asserted below are the ones the registration really sets.
/// </remarks>
[TestClass]
public sealed class PiyoviClientTests
{
    private const string NoRecordsBody =
        """{"pageIndex":0,"pageSize":0,"totalCount":0,"hasNextPage":false,"success":false,"errors":[{"code":"SHIP-SRV-001","message":"No records found."}]}""";

    [TestMethod]
    public async Task Search_SendsTheKeyAndAUserAgentAndAsksForDocuments()
    {
        FakeHandler handler = new(_ => Page([Shipment("MS01415216")]));

        await Client(handler).SearchShipmentsAsync("MS01415216", includeDocuments: true);

        HttpRequestMessage request = handler.Requests.Single();
        Assert.AreEqual("https://apiuat.piyovi.io/v1/shipments", request.RequestUri!.ToString());
        Assert.AreEqual("test-key", request.Headers.GetValues("X-API-KEY").Single());
        StringAssert.Contains(request.Headers.UserAgent.ToString(), "Hermes",
            "Piyovi's Cloudflare front refuses some clients that send no user agent.");

        using JsonDocument body = JsonDocument.Parse(handler.Bodies.Single());
        Assert.AreEqual("MS01415216", body.RootElement.GetProperty("searchTerm").GetString());
        Assert.IsTrue(body.RootElement.GetProperty("additionalOptions").GetProperty("includeDocuments").GetBoolean(),
            "Without this Piyovi leaves documents out of the response entirely.");
    }

    [TestMethod]
    public async Task Search_LeavesDocumentsOutUnlessAsked()
    {
        FakeHandler handler = new(_ => Page([Shipment("MS01415216")]));

        await Client(handler).SearchShipmentsAsync("MS01415216", includeDocuments: false);

        using JsonDocument body = JsonDocument.Parse(handler.Bodies.Single());
        Assert.IsFalse(body.RootElement.TryGetProperty("additionalOptions", out _));
    }

    [TestMethod]
    public async Task Search_TreatsNoRecordsFoundAsAnEmptyResult()
    {
        // Piyovi's answer for an order it has never seen. It is the commonest answer
        // there is, so it must not read as a failure.
        FakeHandler handler = new(_ => Respond(HttpStatusCode.BadRequest, NoRecordsBody));

        IReadOnlyList<PiyoviShipment> found =
            await Client(handler).SearchShipmentsAsync("ZZ99999999", includeDocuments: false);

        Assert.AreEqual(0, found.Count);
    }

    [TestMethod]
    public async Task Search_ExplainsARefusedKey()
    {
        FakeHandler handler = new(_ => Respond(HttpStatusCode.Unauthorized, ""));

        PiyoviException ex = await Assert.ThrowsExactlyAsync<PiyoviException>(
            () => Client(handler).SearchShipmentsAsync("MS01415216", includeDocuments: false));

        Assert.AreEqual(401, ex.StatusCode);
        StringAssert.Contains(ex.Message, "UAT",
            "The likeliest cause is a live key against UAT or the other way round - say so.");
    }

    [TestMethod]
    public async Task Search_ReportsAnyOtherBadRequest()
    {
        FakeHandler handler = new(_ => Respond(HttpStatusCode.BadRequest,
            """{"success":false,"errors":[{"code":"OTHER","message":"Bad page size"}]}"""));

        await Assert.ThrowsExactlyAsync<PiyoviException>(
            () => Client(handler).SearchShipmentsAsync("MS01415216", includeDocuments: false));
    }

    [TestMethod]
    public async Task Search_ReportsASuccessThatSaysItFailed()
    {
        FakeHandler handler = new(_ => Respond(HttpStatusCode.OK,
            """{"status":200,"payload":{"shipments":[],"hasNextPage":false,"success":false,"errors":[{"code":"X","message":"Broken"}]}}"""));

        PiyoviException ex = await Assert.ThrowsExactlyAsync<PiyoviException>(
            () => Client(handler).SearchShipmentsAsync("MS01415216", includeDocuments: false));

        StringAssert.Contains(ex.Message, "Broken");
    }

    [TestMethod]
    public async Task Search_FollowsPagesAndStopsAtTheLimit()
    {
        int calls = 0;
        FakeHandler handler = new(_ =>
        {
            calls++;
            return Page(Enumerable.Range(0, 50).Select(i => Shipment($"MS{calls:00}{i:000}")).ToList(),
                hasNextPage: true);
        });

        IReadOnlyList<PiyoviShipment> found =
            await Client(handler, maxResults: 120).SearchShipmentsAsync("MS", includeDocuments: false);

        Assert.AreEqual(120, found.Count, "A partial search term must not walk the whole account.");
        Assert.AreEqual(3, calls);
    }

    [TestMethod]
    public async Task Search_RefusesAnEmptyTerm()
    {
        // An empty term is everything to Piyovi - 23,000 shipments on live.
        await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => Client(new FakeHandler(_ => Page([]))).SearchShipmentsAsync(" ", includeDocuments: false));
    }

    [TestMethod]
    public async Task Search_WhenNotConfiguredSaysSoWithoutCallingOut()
    {
        FakeHandler handler = new(_ => Page([]));

        PiyoviException ex = await Assert.ThrowsExactlyAsync<PiyoviException>(
            () => Client(handler, apiKey: "").SearchShipmentsAsync("MS01415216", includeDocuments: false));

        StringAssert.Contains(ex.Message, "not configured");
        Assert.AreEqual(0, handler.Requests.Count);
    }

    [TestMethod]
    public async Task FindByOrder_KeepsSplitShipmentsAndDropsLookalikes()
    {
        // The search term matches partially and across fields, so Piyovi's answer
        // includes shipments that are not this order's.
        FakeHandler handler = new(_ => Page(
        [
            Shipment("ms01415216"),
            Shipment("MS01415216-P1"),
            Shipment("MS014152160"),
            Shipment(null),
            Shipment("XMS01415216")
        ]));

        IReadOnlyList<PiyoviShipment> found =
            await Client(handler).FindByOrderAsync("MS01415216", includeDocuments: false);

        CollectionAssert.AreEquivalent(
            new[] { "ms01415216", "MS01415216-P1" },
            found.Select(s => s.IntegrationDocRefValue).ToArray());
    }

    [TestMethod]
    public async Task Search_ReadsTheDocumentsPiyoviReturns()
    {
        string pdf = Convert.ToBase64String(Encoding.ASCII.GetBytes("%PDF-1.4 fake"));
        FakeHandler handler = new(_ => Respond(HttpStatusCode.OK, $$$"""
            {"status":200,"payload":{"hasNextPage":false,"success":true,"errors":[],"shipments":[
              {"id":"1","integrationDocRefKey":"Order","integrationDocRefValue":"MS01415216","statusId":"shipped",
               "shipmentDate":"2025-07-08T06:20:40+00:00","carrierReferenceId":"1Z2W","shipmentInfo":{"carrier":"UPS"},
               "documents":[{"document_Id":"d1","documentName":"BOL.pdf","documentType":"generic_bol",
                             "documentContentType":"BASE64","documentContent":"{{{pdf}}}","documentMimeType":"application/pdf","documentSize":13}]}]}}
            """));

        PiyoviShipment shipment = (await Client(handler).SearchShipmentsAsync("MS01415216", true)).Single();
        PiyoviDocument document = shipment.Documents.Single();

        Assert.AreEqual("UPS", shipment.ShipmentInfo?.Carrier);
        Assert.AreEqual(new DateTimeOffset(2025, 7, 8, 6, 20, 40, TimeSpan.Zero), shipment.ShipmentDate);
        Assert.AreEqual("generic_bol", document.DocumentType);
        Assert.IsFalse(document.IsZpl);
        Assert.AreEqual("%PDF-1.4 fake", Encoding.ASCII.GetString(document.GetBytes()));
    }

    [TestMethod]
    public void GetBytes_RefusesAnEncodingItDoesNotKnow()
    {
        PiyoviDocument document = new() { DocumentName = "x.pdf", DocumentContentType = "URL", DocumentContent = "http://x" };

        Assert.ThrowsExactly<PiyoviException>(() => document.GetBytes());
    }

    private static IPiyoviClient Client(FakeHandler handler, string apiKey = "test-key", int maxResults = 100)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Piyovi:BaseUrl"] = "https://apiuat.piyovi.io",
                ["Piyovi:ApiKey"] = apiKey,
                ["Piyovi:UserAgent"] = "Hermes/1.0",
                ["Piyovi:MaxSearchResults"] = maxResults.ToString()
            })
            .Build();

        ServiceCollection services = new();
        services.AddLogging();
        services.AddPiyovi(configuration);

        // Same named client, so this only swaps the transport underneath the real setup.
        services.AddHttpClient<IPiyoviClient, PiyoviClient>()
            .ConfigurePrimaryHttpMessageHandler(() => handler);

        return services.BuildServiceProvider().GetRequiredService<IPiyoviClient>();
    }

    private static object Shipment(string? orderReference) => new
    {
        id = Guid.NewGuid().ToString("N"),
        integrationDocRefKey = "Order",
        integrationDocRefValue = orderReference,
        statusId = "shipped"
    };

    private static HttpResponseMessage Page(IReadOnlyList<object> shipments, bool hasNextPage = false) =>
        Respond(HttpStatusCode.OK, JsonSerializer.Serialize(new
        {
            status = 200,
            payload = new { shipments, hasNextPage, success = true, errors = Array.Empty<object>() }
        }));

    private static HttpResponseMessage Respond(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            return respond(request);
        }
    }
}
