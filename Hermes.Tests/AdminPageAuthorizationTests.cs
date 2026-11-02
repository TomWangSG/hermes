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

    [TestMethod]
    public void BulkImportShowsNothingAndReadsNothingOutsideTheAdminPolicy()
    {
        // Rendered on its own, not through the Admin page: the component must hold the
        // rule itself, so moving it onto another screen cannot open import and undo up.
        Mock<IRequirementImportService> import = new();
        Services.AddSingleton(import.Object);
        AddAuthorization().SetAuthorized("HQ_SECURITY\\csr").SetPolicies("User", "CustomerService");

        Render<MudBlazor.MudPopoverProvider>();
        string markup = Render<Hermes.Components.RequirementImport>().Markup;

        Assert.IsFalse(markup.Contains("Choose a CSV file"), "Upload is Admin only.");
        Assert.IsFalse(markup.Contains("Recent imports"), "Undo is Admin only.");
        import.Verify(i => i.ListImportsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    public void BulkImportShowsUploadAndHistoryToAnAdministrator()
    {
        Mock<IRequirementImportService> import = new();
        import.Setup(i => i.ListImportsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        Services.AddSingleton(import.Object);
        AddAuthorization().SetAuthorized("HQ_SECURITY\\admin")
            .SetPolicies("User", "Shipping", "CustomerService", "Admin");

        Render<MudBlazor.MudPopoverProvider>();
        string markup = Render<Hermes.Components.RequirementImport>().Markup;

        StringAssert.Contains(markup, "Choose a CSV file");
        StringAssert.Contains(markup, "Recent imports");
        import.Verify(i => i.ListImportsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private IRenderedComponent<Admin> RenderAdmin()
    {
        // The tab headers sit in MudBlazor popovers' context, as the row tooltips do.
        Render<MudBlazor.MudPopoverProvider>();

        return Render<Admin>();
    }
}
