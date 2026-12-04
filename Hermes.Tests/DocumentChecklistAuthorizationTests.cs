using Bunit;
using Bunit.TestDoubles;
using Hermes.Components;
using Hermes.EFModels;
using Hermes.Modules.Piyovi;
using Hermes.Modules.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using MudBlazor.Services;

namespace Hermes.Tests;

/// <summary>
/// Covers the line SRS 3.1 draws: "only authorized users shall be able to upload,
/// replace, transmit".
/// </summary>
/// <remarks>
/// Looking is the User policy and every role holds it, including the two that only ever
/// read - Global Logistics and Leadership. Everything that CHANGES a document is gated
/// on Shipping. These tests are what make "read-only" a claim rather than a hope.
/// </remarks>
[TestClass]
public sealed class DocumentChecklistAuthorizationTests : BunitContext
{
    [TestInitialize]
    public void Setup()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;

        Services.AddMudServices();
        Services.AddAuthorizationCore();
        Services.AddLogging();

        Mock<IDocumentService> documents = new();
        documents.SetupGet(d => d.OfferedExtensions).Returns([".pdf"]);
        documents.SetupGet(d => d.MaxFileBytes).Returns(26_214_400);

        Services.AddSingleton(documents.Object);
        Services.AddSingleton(Mock.Of<IRequirementWaiverService>());

        // Available, so the tests below prove the Shipping gate rather than passing
        // because Piyovi happened not to be configured.
        Mock<IPiyoviRetrievalService> piyovi = new();
        piyovi.SetupGet(p => p.IsAvailable).Returns(true);
        Services.AddSingleton(piyovi.Object);
    }

    [TestMethod]
    public void AViewerSeesTheDocumentsButNoWayToChangeThem()
    {
        // Leadership and Global Logistics land here. They must be able to read the
        // packet and be unable to touch it.
        Authorize("Hermes_Leadership", policies: ["User"]);

        IRenderedComponent<DocumentChecklist> rendered = RenderChecklist();
        string markup = rendered.Markup;

        StringAssert.Contains(markup, "Packing Slip", "The checklist itself must be visible.");
        StringAssert.Contains(markup, "slip.pdf", "So must the files already attached.");
        StringAssert.Contains(markup, "Preview", "Looking is what the User policy means.");

        Assert.IsFalse(markup.Contains("Drop files here", StringComparison.OrdinalIgnoreCase),
            "A viewer must not be offered the drop zone.");
        Assert.IsFalse(markup.Contains("Add another", StringComparison.OrdinalIgnoreCase),
            "Nor the control that adds a further file.");
        Assert.IsFalse(markup.Contains("Replace ", StringComparison.OrdinalIgnoreCase),
            "Nor a replace control.");
        Assert.IsFalse(markup.Contains("Remove ", StringComparison.OrdinalIgnoreCase),
            "Nor a remove control.");
        Assert.IsFalse(markup.Contains("not required for this shipment", StringComparison.OrdinalIgnoreCase),
            "Nor the waiver action.");
        Assert.IsFalse(markup.Contains("Get from Piyovi", StringComparison.OrdinalIgnoreCase),
            "Nor a way to pull documents from Piyovi - that adds files too.");

        StringAssert.Contains(markup, "done by Shipping",
            "And should be told why, rather than left wondering where the buttons went.");
    }

    [TestMethod]
    public void AShippingUserGetsEveryAction()
    {
        Authorize("Hermes_Shipping", policies: ["User", "Shipping"]);

        string markup = RenderChecklist().Markup;
        // "Add another", not "Upload": this item already holds a file.
        StringAssert.Contains(markup, "Add another file to Packing Slip");
        StringAssert.Contains(markup, "Drop files here");
        StringAssert.Contains(markup, "Get from Piyovi");
        StringAssert.Contains(markup, "Replace slip.pdf");
        StringAssert.Contains(markup, "Remove slip.pdf");
        StringAssert.Contains(markup, "Drag files onto a row");
    }

    [TestMethod]
    public void CustomerServiceCannotUploadEither()
    {
        // The behaviour change agreed for #10: SRS 3.3 marks Upload as Yes only for the
        // technician and the administrator, and the TBDs are read as no.
        Authorize("Hermes_CustomerService", policies: ["User", "CustomerService"]);

        string markup = RenderChecklist().Markup;

        Assert.IsFalse(markup.Contains("Drag files onto a row", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(markup.Contains("Remove slip.pdf", StringComparison.OrdinalIgnoreCase));
        StringAssert.Contains(markup, "done by Shipping");
    }

    // ------------------------------------------------------------------ helpers

    private void Authorize(string name, string[] policies) =>
        AddAuthorization().SetAuthorized(name).SetPolicies(policies);

    private IRenderedComponent<DocumentChecklist> RenderChecklist()
    {
        DocumentType slip = new()
        {
            Id = 1, Code = "PACKSLIP", Name = "Packing Slip", SortOrder = 10, IsActive = true,
            CreatedOn = DateTime.UtcNow, CreatedBy = "seed"
        };

        ChecklistItem item = new()
        {
            DocumentTypeId = slip.Id,
            Code = slip.Code,
            Name = slip.Name,
            IsRequired = true,
            Supplied =
            [
                new ShipmentDocument
                {
                    Id = 5,
                    PacketId = 1,
                    DocumentTypeId = slip.Id,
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

        Checklist checklist = new() { Items = [item], ConfigurationMissing = false };

        // The row's controls are wrapped in tooltips, and MudBlazor refuses to render one
        // without a popover provider somewhere in the context.
        Render<MudBlazor.MudPopoverProvider>();

        return Render<DocumentChecklist>(parameters => parameters
            .Add(p => p.Checklist, checklist)
            .Add(p => p.PacketId, 1)
            .Add(p => p.CustomerLabel, "9033502 / ship-to 1"));
    }
}
