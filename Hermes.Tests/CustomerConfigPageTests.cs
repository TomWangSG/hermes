using Bunit;
using Bunit.TestDoubles;
using Hermes.Components;
using Hermes.EFModels;
using Hermes.Modules.Services;
using Hermes.Pages;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using MudBlazor;
using MudBlazor.Services;

namespace Hermes.Tests;

/// <summary>
/// Renders the Admin screen and its Customer Requirements tab. The host uses
/// <c>render-mode="Server"</c>, so the component tree never appears in an HTTP response
/// and a 200 proves nothing about whether the page renders â€” this does.
/// </summary>
[TestClass]
public sealed class CustomerConfigPageTests : BunitContext
{
    private Mock<ICustomerConfigService> config = null!;

    [TestInitialize]
    public void Setup()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;

        // Providers are added by RenderWrapped rather than to the root render tree:
        // MudDialog renders into MudPopoverProvider, and a root-tree provider sits
        // OUTSIDE the component's own markup, so assertions on it would never see the
        // dialog. Rendering the component as a child of the providers keeps the whole
        // tree in scope.

        Services.AddMudServices();
        Services.AddAuthorizationCore();
        Services.AddLogging();
        Services.AddSingleton<IConfiguration>(
            new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["ApplicationTitle"] = "Hermes" }).Build());

        config = new Mock<ICustomerConfigService>();

        config.Setup(c => c.ListConfiguredScopesAsync(It.IsAny<CancellationToken>()))
              .ReturnsAsync([
                  new ConfigScopeSummary(new ConfigScope("9033502", 1, "ECD"), 5, 1, 7),
                  // Requirements but nobody to send to - the row the table is meant to
                  // make obvious.
                  new ConfigScopeSummary(new ConfigScope("2103456", null, null), 3, 0, 0),
                  // Everything deactivated, so this one reads as removed and is hidden
                  // until "Show removed" is switched on.
                  new ConfigScopeSummary(new ConfigScope("5550000", 9, "BPD"), 0, 0, 0)
              ]);

        config.Setup(c => c.LoadAsync(It.IsAny<ConfigScope>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync([
                  new ConfigRow
                  {
                      DocumentTypeId = 1,
                      Code = "PACKSLIP",
                      Name = "Packing Slip",
                      TypicalSource = "Syteline",
                      SortOrder = 10,
                      RequirementId = 5,
                      IsRequired = true,
                      IsActive = true,
                      Contacts = [new ConfigContact(9, 1, "receiving@example.com", null, RecipientType.To, true)]
                  }
              ]);

        config.Setup(c => c.LoadCatchAllContactsAsync(It.IsAny<ConfigScope>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync([new ConfigContact(10, null, "archive@example.com", null, RecipientType.Cc, true)]);

        Services.AddSingleton(config.Object);
    }

    /// <summary>
    /// Renders <typeparamref name="TComponent"/> inside the MudBlazor providers, so
    /// popovers and dialogs both initialise and appear in the returned markup.
    /// </summary>
    private IRenderedComponent<MudProviders> RenderWrapped<TComponent>() where TComponent : IComponent =>
        Render<MudProviders>(parameters => parameters.AddChildContent<TComponent>());

    [TestMethod]
    public void AdminPage_RendersTheCustomerRequirementsTab()
    {
        AddAuthorization().SetAuthorized("HQ_SECURITY\\dev").SetPolicies("Admin");

        string markup = RenderWrapped<Admin>().Markup;

        StringAssert.Contains(markup, "Admin");
        StringAssert.Contains(markup, "Customer Requirements");

        // The tab must actually host the component, not just name it.
        StringAssert.Contains(markup, "Customer number");
    }

    [TestMethod]
    public void AdminPage_IsRestrictedToTheCustomerServicePolicy()
    {
        // CustomerService, not Admin: Customer Service maintains customer requirements
        // here. Every other tab is gated on Admin inside the page - see
        // AdminPageAuthorizationTests.
        AuthorizeAttribute attribute = typeof(Admin)
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: false)
            .Cast<AuthorizeAttribute>()
            .Single();

        Assert.AreEqual("CustomerService", attribute.Policy);
    }

    [TestMethod]
    public void Requirements_ListsAlreadyConfiguredScopesAsATable()
    {
        AddAuthorization().SetAuthorized("HQ_SECURITY\\dev").SetPolicies("Admin");

        string markup = RenderWrapped<CustomerRequirementsAdmin>().Markup;

        StringAssert.Contains(markup, "Already configured");
        StringAssert.Contains(markup, "9033502");
        StringAssert.Contains(markup, "2103456");

        // A null ship-to and site read as "all", never as blank cells.
        StringAssert.Contains(markup, "all");
    }

    [TestMethod]
    public void Remove_AsksBeforeRemovingAnythingAndOnlyActsWhenConfirmed()
    {
        // The safety property worth testing: clicking the bin must not remove anything.
        // Removal happens only after the prompt is confirmed.
        AddAuthorization().SetAuthorized("HQ_SECURITY\\dev").SetPolicies("Admin");

        IRenderedComponent<MudProviders> component = RenderWrapped<CustomerRequirementsAdmin>();

        component.FindAll("button[aria-label='Remove this configuration']").First().Click();

        config.Verify(
            c => c.RemoveScopeAsync(It.IsAny<ConfigScope>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "Clicking the remove icon must only open the prompt.");

        StringAssert.Contains(component.Markup, "Are you sure you want to remove this row?");

        component.FindAll("button")
                 .First(b => b.TextContent.Contains("Yes, remove it"))
                 .Click();

        config.Verify(
            c => c.RemoveScopeAsync(It.IsAny<ConfigScope>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "Confirming must perform the removal.");
    }

    [TestMethod]
    public void Remove_CancellingThePromptRemovesNothing()
    {
        AddAuthorization().SetAuthorized("HQ_SECURITY\\dev").SetPolicies("Admin");

        IRenderedComponent<MudProviders> component = RenderWrapped<CustomerRequirementsAdmin>();

        component.FindAll("button[aria-label='Remove this configuration']").First().Click();
        component.FindAll("button").First(b => b.TextContent.Trim() == "Cancel").Click();

        config.Verify(
            c => c.RemoveScopeAsync(It.IsAny<ConfigScope>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [TestMethod]
    public void Remove_HidesAlreadyRemovedRowsAndDoesNotOfferRemovalOnThem()
    {
        // Remove must behave as expected â€” the row disappears â€” while the underlying
        // rows survive and can be brought back via "Show removed".
        AddAuthorization().SetAuthorized("HQ_SECURITY\\dev").SetPolicies("Admin");

        IRenderedComponent<MudProviders> component = RenderWrapped<CustomerRequirementsAdmin>();
        string markup = component.Markup;

        StringAssert.Contains(markup, "9033502");
        StringAssert.Contains(markup, "2103456");
        Assert.IsFalse(markup.Contains("5550000"), "A removed row is hidden by default.");

        // Only the two live rows offer removal.
        Assert.AreEqual(2, component.FindAll("button[aria-label='Remove this configuration']").Count);

        // And the switch that reveals removed rows is offered, with a count.
        StringAssert.Contains(markup, "Show removed");
    }

    [TestMethod]
    public void Requirements_ExplainsThatNothingIsEverDeleted()
    {
        // The soft-delete behaviour is deliberate and non-obvious, so the screen says so.
        AddAuthorization().SetAuthorized("HQ_SECURITY\\dev").SetPolicies("Admin");

        StringAssert.Contains(RenderWrapped<CustomerRequirementsAdmin>().Markup, "deactivates");
    }
}


