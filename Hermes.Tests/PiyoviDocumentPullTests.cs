using AngleSharp.Dom;
using Bunit;
using Bunit.TestDoubles;
using Hermes.Components;
using Hermes.Modules.Piyovi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using MudBlazor.Services;

namespace Hermes.Tests;

/// <summary>
/// The Piyovi panel on a packet: one click to see what Piyovi has, with the technician
/// asked only where a document could be filed two ways.
/// </summary>
[TestClass]
public sealed class PiyoviDocumentPullTests : BunitContext
{
    private readonly Mock<IPiyoviRetrievalService> piyovi = new();

    [TestInitialize]
    public void Setup()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;

        Services.AddMudServices();
        Services.AddLogging();
        AddAuthorization().SetAuthorized("HQ_SECURITY\\dana");

        piyovi.SetupGet(p => p.IsAvailable).Returns(true);
        Services.AddSingleton(piyovi.Object);
    }

    [TestMethod]
    public void RendersNothingWhenPiyoviIsNotConfigured()
    {
        piyovi.SetupGet(p => p.IsAvailable).Returns(false);

        Assert.IsFalse(Render().Markup.Contains("Piyovi", StringComparison.OrdinalIgnoreCase),
            "An environment without a key should look exactly as it did before Piyovi existed.");
    }

    [TestMethod]
    public void TicksWhatItCanFileAndWaitsForAChoiceWhereItCannot()
    {
        Offer(Item("l1", "label.pdf", Candidate(1, "SHIPLBL", "Ship Label")),
              Item("c1", "ci.pdf", Candidate(2, "COMMINV", "Commercial Invoice"), Candidate(3, "CCINV", "Commercial Carrier Invoice")));

        IRenderedComponent<MudProviders> panel = Render();
        panel.Find("button").Click();

        StringAssert.Contains(panel.Markup, "label.pdf");
        StringAssert.Contains(panel.Markup, "Choose what 1 document is filed as");
        Assert.IsTrue(AddButton(panel).HasAttribute("disabled"),
            "Nothing is filed under a guessed type - the ambiguous row must be chosen first.");
    }

    [TestMethod]
    public void AddsEverythingTickedInOneClick()
    {
        Offer(Item("l1", "label.pdf", Candidate(1, "SHIPLBL", "Ship Label")),
              Item("b1", "bol.pdf", Candidate(4, "BOL", "Bill of Lading")));
        piyovi.Setup(p => p.PullAsync(7, It.IsAny<IReadOnlyList<PiyoviPullRequest>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PiyoviPullResult(["label.pdf", "bol.pdf"], []));

        bool changed = false;
        IRenderedComponent<MudProviders> panel = Render(() => changed = true);
        panel.Find("button").Click();

        IElement add = AddButton(panel);
        StringAssert.Contains(add.TextContent, "Add 2");
        add.Click();

        piyovi.Verify(p => p.PullAsync(7,
            It.Is<IReadOnlyList<PiyoviPullRequest>>(r =>
                r.Count == 2
                && r.Any(x => x.DocumentId == "l1" && x.DocumentTypeId == 1)
                && r.Any(x => x.DocumentId == "b1" && x.DocumentTypeId == 4)),
            "HQ_SECURITY\\dana", It.IsAny<CancellationToken>()));
        Assert.IsTrue(changed, "The checklist must reload to show what was added.");
    }

    [TestMethod]
    public void LeavesAnAttachedDocumentAndAnotherShipDateUnticked()
    {
        Offer(Item("l1", "label.pdf", Candidate(1, "SHIPLBL", "Ship Label")) with { AlreadyAttached = true },
              Item("l2", "other.pdf", Candidate(1, "SHIPLBL", "Ship Label")) with { MatchesShipDate = false });

        IRenderedComponent<MudProviders> panel = Render();
        panel.Find("button").Click();

        StringAssert.Contains(panel.Markup, "Already attached");
        StringAssert.Contains(panel.Markup, "Different ship date");
        Assert.IsTrue(AddButton(panel).HasAttribute("disabled"));
    }

    [TestMethod]
    public void SaysSoWhenPiyoviHasNothingThisCustomerNeeds()
    {
        piyovi.Setup(p => p.FindAsync(7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PiyoviOffer { Items = [], ShipmentCount = 1, NotRequiredCount = 3 });

        IRenderedComponent<MudProviders> panel = Render();
        panel.Find("button").Click();

        StringAssert.Contains(panel.Markup, "no document this customer needs");
    }

    private void Offer(params PiyoviOfferItem[] items) =>
        piyovi.Setup(p => p.FindAsync(7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PiyoviOffer { Items = items, ShipmentCount = 1 });

    private static PiyoviOfferItem Item(string id, string name, params PiyoviCandidate[] candidates) => new()
    {
        DocumentId = id,
        FileName = name,
        PiyoviType = "generic",
        ShipmentReference = "MS01415216",
        ShipmentDate = new DateOnly(2025, 7, 8),
        MatchesShipDate = true,
        Candidates = candidates
    };

    private static PiyoviCandidate Candidate(int id, string code, string name) => new(id, code, name);

    private static IElement AddButton(IRenderedComponent<MudProviders> panel) =>
        panel.FindAll("button").Single(b => b.TextContent.Trim().StartsWith("Add", StringComparison.Ordinal));

    private IRenderedComponent<MudProviders> Render(Action? onChanged = null) =>
        Render<MudProviders>(parameters => parameters.AddChildContent<PiyoviDocumentPull>(p => p
            .Add(x => x.PacketId, 7)
            .Add(x => x.Changed, onChanged ?? (() => { }))));
}
