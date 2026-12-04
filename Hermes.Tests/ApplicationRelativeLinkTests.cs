using AngleSharp.Dom;
using Bunit;
using Bunit.TestDoubles;
using Hermes.Components;
using Hermes.EFModels;
using Hermes.Modules.Import;
using Hermes.Modules.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using MudBlazor.Services;

namespace Hermes.Tests;

/// <summary>
/// Every link a component renders to a Hermes HTTP endpoint must be relative to the
/// application, not the site root.
/// </summary>
/// <remarks>
/// Hermes is published as an IIS application under /Hermes, so "/admin/..." asks
/// apps-&lt;env&gt;.ica.com for a path that only exists inside the application and the browser
/// gets a 404 - which is exactly how the template download failed in Dev. Locally the
/// application IS the site root, so a leading slash looks correct right up until deploy.
/// The &lt;base href&gt; renders as "/Hermes/" deployed and "/" locally, and "./" resolves
/// against it in both.
/// </remarks>
[TestClass]
public sealed class ApplicationRelativeLinkTests : BunitContext
{
    [TestInitialize]
    public void Setup()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;

        Services.AddMudServices();
        Services.AddAuthorizationCore();
        Services.AddLogging();
    }

    [TestMethod]
    public void TheImportTemplateLinkIsRelativeToTheApplication()
    {
        AddAuthorization().SetAuthorized("HQ_SECURITY\\admin").SetPolicies("Admin");
        Services.AddSingleton(Mock.Of<IRequirementImportService>());

        IRenderedComponent<RequirementImport> rendered = Render<RequirementImport>();

        IElement link = rendered.FindAll("a")
            .Single(a => a.GetAttribute("href")!.Contains("requirements-template.csv"));

        Assert.AreEqual("./admin/requirements-template.csv", link.GetAttribute("href"));
    }

    /// <remarks>
    /// The shared Header renders no tabs outside a known environment, so the Playwright
    /// suite cannot click them; the tab list is checked here instead. Reflection because
    /// the Header takes it as a private field of the layout.
    /// </remarks>
    [TestMethod]
    public void EveryHeaderTabIsRelativeToTheApplication_AndTheGuideIsOne()
    {
        List<DevExpress.Blazor.DxMenuDataMapping> tabs = (List<DevExpress.Blazor.DxMenuDataMapping>)typeof(Hermes.Shared.MainLayout)
            .GetField("Items", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(new Hermes.Shared.MainLayout())!;

        foreach (DevExpress.Blazor.DxMenuDataMapping tab in tabs)
        {
            Assert.IsFalse(tab.NavigateUrl.StartsWith('/'), $"{tab.Text} links from the site root: {tab.NavigateUrl}");
        }

        DevExpress.Blazor.DxMenuDataMapping guide = tabs.Single(t => t.Text == "User Guide");
        Assert.AreEqual("guide", guide.NavigateUrl);
        Assert.AreSame(tabs[^1], tabs.Single(t => t.Text == "Admin"), "Admin comes last.");
        Assert.AreSame(tabs[^2], guide, "The guide comes just before Admin.");
    }

    [TestMethod]
    public void TheDocumentDownloadLinkIsRelativeToTheApplication()
    {
        AddAuthorization().SetAuthorized("HQ_SECURITY\\tester").SetPolicies("User");

        Mock<IDocumentService> documents = new();
        // OfferedExtensions since the catalogue stopped gating uploads application-wide.
        // The mock only has to satisfy the component, which reads it to build the file
        // picker's filter; this test is about the href the row renders.
        documents.SetupGet(d => d.OfferedExtensions).Returns([".pdf"]);
        documents.SetupGet(d => d.MaxFileBytes).Returns(26_214_400);
        Services.AddSingleton(documents.Object);
        Services.AddSingleton(Mock.Of<IRequirementWaiverService>());

        // Tooltips wrap the row's controls, and MudBlazor will not render one without a
        // popover provider in the context.
        Render<MudBlazor.MudPopoverProvider>();

        IRenderedComponent<DocumentChecklist> rendered = Render<DocumentChecklist>(parameters => parameters
            .Add(p => p.Checklist, ChecklistWithOneFile())
            .Add(p => p.PacketId, 1)
            .Add(p => p.CustomerLabel, "9033502 / ship-to 1"));

        IElement link = rendered.FindAll("a")
            .Single(a => a.GetAttribute("href")!.Contains("documents/"));

        Assert.AreEqual("./documents/5?download=true", link.GetAttribute("href"));
    }

    private static Checklist ChecklistWithOneFile()
    {
        ChecklistItem item = new()
        {
            DocumentTypeId = 1,
            Code = "PACKSLIP",
            Name = "Packing Slip",
            IsRequired = true,
            Supplied =
            [
                new ShipmentDocument
                {
                    Id = 5,
                    PacketId = 1,
                    DocumentTypeId = 1,
                    OriginalFileName = "slip.pdf",
                    StoredFileName = "slip.pdf",
                    StoredPath = @"x\slip.pdf",
                    FileExtension = ".pdf",
                    ContentType = "application/pdf",
                    FileSizeBytes = 1024,
                    Source = DocumentSource.Uploaded,
                    UploadedOn = DateTime.UtcNow,
                    UploadedBy = "dana"
                }
            ],
            RecipientContacts = [new ChecklistRecipient("ap@example.com", null, RecipientType.To)]
        };

        return new Checklist { Items = [item], ConfigurationMissing = false };
    }
}
