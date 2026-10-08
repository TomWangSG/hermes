using Bunit;
using Bunit.TestDoubles;
using Hermes.Modules.Import;
using Hermes.Modules.Services;
using Hermes.Pages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using MudBlazor.Services;

namespace Hermes.Tests;

/// <summary>
/// Customer Service maintains customer requirements and nothing else on the Admin page.
/// </summary>
/// <remarks>
/// The page is gated on the CustomerService policy and its other tabs on Admin. These
/// tests are what stop a tab added later from reaching Customer Service by sitting
/// outside the Admin-only block.
/// </remarks>
[TestClass]
public sealed class AdminPageAuthorizationTests : BunitContext
{
    [TestInitialize]
    public void Setup()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;

        Services.AddMudServices();
        Services.AddAuthorizationCore();
        Services.AddLogging();

        Mock<ICustomerConfigService> config = new();
        config.Setup(c => c.ListConfiguredScopesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        Services.AddSingleton(config.Object);
        Services.AddSingleton(Mock.Of<IRequirementImportService>());
        Services.AddSingleton(Mock.Of<IDocumentCatalogService>());
    }

    [TestMethod]
    public void CustomerServiceSeesOnlyCustomerRequirements()
    {
        // CustomerService and User are what a Hermes_CustomerService member holds.
        AddAuthorization().SetAuthorized("HQ_SECURITY\\csr").SetPolicies("User", "CustomerService");

        string markup = RenderAdmin().Markup;

        StringAssert.Contains(markup, "Customer Requirements");
        Assert.IsFalse(markup.Contains("Bulk Import"), "Bulk Import is Admin only.");
        Assert.IsFalse(markup.Contains("Document Catalogue"), "The catalogue is Admin only.");
        Assert.IsFalse(markup.Contains("Test Email"), "Test Email is Admin only.");
    }

    [TestMethod]
    public void AnAdministratorSeesEveryTab()
    {
        // Hermes_Admin is listed in every policy, so an administrator holds all of them.
        AddAuthorization().SetAuthorized("HQ_SECURITY\\admin")
            .SetPolicies("User", "Shipping", "CustomerService", "Admin");

        string markup = RenderAdmin().Markup;

        StringAssert.Contains(markup, "Customer Requirements");
        StringAssert.Contains(markup, "Bulk Import");
        StringAssert.Contains(markup, "Document Catalogue");
        StringAssert.Contains(markup, "Test Email");
    }

    private IRenderedComponent<Admin> RenderAdmin()
    {
        // The tab headers sit in MudBlazor popovers' context, as the row tooltips do.
        Render<MudBlazor.MudPopoverProvider>();

        return Render<Admin>();
    }
}
