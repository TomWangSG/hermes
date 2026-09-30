using System.Reflection;
using AngleSharp.Dom;
using Bunit;
using Bunit.TestDoubles;
using Hermes.Modules.Services;
using Hermes.Modules.Syteline;
using Hermes.Pages;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using MudBlazor.Services;

namespace Hermes.Tests;

/// <summary>
/// Covers routable pages and the authorization boundary.
/// </summary>
/// <remarks>
/// MainLayout is deliberately not rendered here. It now composes the shared Indium
/// chrome (Header, Footer, TrafficCount, IndiumThemeProvider), which pulls in the Common
/// database and a cascading LoginModel — standing that up in bUnit would test the shared
/// components rather than Hermes. The layout is exercised by running the app; what
/// matters and is testable here is that every page enforces access on its own.
/// </remarks>
[TestClass]
public sealed class ShellRenderTests : BunitContext
{
    [TestInitialize]
    public void Setup()
    {
        // MudBlazor components reach for JS on first render; loose mode returns defaults
        // rather than throwing on calls the test does not care about.
        JSInterop.Mode = JSRuntimeMode.Loose;

        Services.AddMudServices();
        Services.AddAuthorizationCore();
        Services.AddLogging();

        // The page reads Syteline through this. These tests cover rendering and the
        // authorization boundary, not the read path, so a stub keeps them offline and
        // fast; the read path is verified against the live service separately.
        Services.AddSingleton(Mock.Of<ISytelineShipmentReader>());
        Services.AddSingleton(Mock.Of<IPacketService>());
        Services.AddSingleton(Mock.Of<IChecklistService>());
        Services.AddSingleton(Mock.Of<IShipCarrierLookup>());

        Services.AddSingleton<IConfiguration>(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ApplicationTitle"] = "Hermes"
                })
                .Build());
    }

    [TestMethod]
    public void FindShipment_ExplainsWhatToTypeAndOffersBothLookupPaths()
    {
        AddAuthorization().SetAuthorized("HQ_SECURITY\\tester");

        IRenderedComponent<FindShipment> page = Render<FindShipment>();
        string markup = page.Markup;

        // The instruction text matters: roughly one shipment in thirty-five has no usable
        // tracking number, so the order-number fallback has to be discoverable.
        StringAssert.Contains(markup, "Find a shipment");
        StringAssert.Contains(markup, "tracking number from the shipping label");
        StringAssert.Contains(markup, "customer order number");
        StringAssert.Contains(markup, "Tracking number or order number");
    }

    [TestMethod]
    public void FindShipment_OpenShipmentIsDisabledUntilSomethingIsTyped()
    {
        AddAuthorization().SetAuthorized("HQ_SECURITY\\tester");

        IRenderedComponent<FindShipment> page = Render<FindShipment>();

        IElement button = page.FindAll("button").Single(b => b.TextContent.Contains("Open shipment"));
        Assert.IsTrue(button.HasAttribute("disabled"), "Open shipment should start disabled.");
    }

    /// <summary>
    /// Every routable page must carry its own [Authorize].
    /// </summary>
    /// <remarks>
    /// This is the real access boundary. The shared Indium Header renders a flat tab list
    /// and cannot hide tabs per policy the way the previous hand-rolled nav did, so a
    /// user can reach any page's URL directly. If a page relied on the menu to hide it,
    /// it would be unprotected — this test makes that impossible to ship.
    /// </remarks>
    [TestMethod]
    public void EveryRoutablePage_RequiresAuthorization()
    {
        List<Type> routable = typeof(FindShipment).Assembly
            .GetTypes()
            .Where(t => typeof(IComponent).IsAssignableFrom(t))
            .Where(t => t.GetCustomAttributes<RouteAttribute>().Any())
            .ToList();

        Assert.IsTrue(routable.Count > 0, "Found no routable pages, so this test would pass vacuously.");

        List<string> unprotected = routable
            .Where(t => !t.GetCustomAttributes<AuthorizeAttribute>().Any())
            .Select(t => t.FullName!)
            .ToList();

        Assert.AreEqual(
            0,
            unprotected.Count,
            $"These routable pages have no [Authorize] attribute: {string.Join(", ", unprotected)}");
    }

    [TestMethod]
    public void FindShipment_IsRestrictedToTheUserPolicy()
    {
        AuthorizeAttribute attribute = typeof(FindShipment)
            .GetCustomAttributes<AuthorizeAttribute>()
            .Single();

        Assert.AreEqual("User", attribute.Policy);
    }
}
