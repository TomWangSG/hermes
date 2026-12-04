using System.Text;
using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Services;
using Hermes.Modules.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Hermes.Tests;

/// <summary>
/// Covers upload, replacement and retrieval against a real temporary directory — the
/// file writing is most of the risk, so it is exercised rather than mocked.
/// </summary>
[TestClass]
public sealed class DocumentServiceTests
{
    private string root = null!;
    private string database = null!;

    [TestInitialize]
    public void Setup()
    {
        root = Path.Combine(Path.GetTempPath(), "hermes-doc-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        database = Guid.NewGuid().ToString();
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
    }

    [TestMethod]
    public async Task Upload_WritesTheFileAndRecordsIt()
    {
        (DocumentService service, HermesContext context) = Build();
        (int packetId, int typeId) = Seed(context);

        UploadResult result = await service.UploadAsync(
            packetId, typeId, "packing slip.pdf", Content("hello"), 5, "tester");

        Assert.IsTrue(result.Ok, result.Error);
        ShipmentDocument document = result.Document!;

        Assert.AreEqual("packing slip.pdf", document.OriginalFileName);
        Assert.AreEqual(".pdf", document.FileExtension);
        Assert.AreEqual("application/pdf", document.ContentType);
        Assert.AreEqual(5, document.FileSizeBytes);
        Assert.AreEqual(DocumentSource.Uploaded, document.Source);
        Assert.AreEqual("tester", document.UploadedBy);
        Assert.IsNotNull(document.ContentHash);

        // The stored path is relative, never absolute — that is what makes relocating
        // the store a configuration change.
        Assert.IsFalse(Path.IsPathRooted(document.StoredPath));
        Assert.IsTrue(File.Exists(Path.Combine(root, document.StoredPath)));
    }

    [TestMethod]
    public async Task Upload_UsesTheAgreedFolderConvention()
    {
        (DocumentService service, HermesContext context) = Build();
        (int packetId, int typeId) = Seed(context);

        UploadResult result = await service.UploadAsync(
            packetId, typeId, "slip.pdf", Content("x"), 1, "tester");

        // {CustNum}\{SiteRef}-{OrderNumber}-{yyyyMMdd}\{Code}_...
        StringAssert.Contains(result.Document!.StoredPath, "9033502");
        StringAssert.Contains(result.Document!.StoredPath, "ECD-MS01380272-20240613");
        StringAssert.Contains(result.Document!.StoredFileName, "PACKSLIP_");
    }

    [TestMethod]
    public async Task Upload_AcceptsAnyFileTypeWhereTheDocumentTypeNamesNone()
    {
        // There is no application-wide whitelist. A shipment carries whatever the
        // customer, the carrier or the regulator produced, and a central list meant a
        // document nobody anticipated could not be filed until someone deployed.
        (DocumentService service, HermesContext context) = Build();
        (int packetId, int typeId) = Seed(context);

        UploadResult result = await service.UploadAsync(
            packetId, typeId, "carrier-export.dat", Content("x"), 1, "tester");

        Assert.IsTrue(result.Ok, result.Error);
        Assert.AreEqual(".dat", result.Document!.FileExtension);
    }

    [TestMethod]
    public async Task Upload_RejectsAnExtensionTheDocumentTypeDoesNotAccept()
    {
        // The restriction now lives entirely on the document type - a certificate that
        // must be a PDF rather than a phone photograph.
        (DocumentService service, HermesContext context) = Build();
        (int packetId, int typeId) = Seed(context, acceptedExtensions: ".pdf");

        UploadResult result = await service.UploadAsync(
            packetId, typeId, "photo.jpg", Content("x"), 1, "tester");

        Assert.IsFalse(result.Ok);
        StringAssert.Contains(result.Error!, ".pdf");

        // Nothing must reach disk when validation fails.
        Assert.AreEqual(0, Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length);
    }

    [TestMethod]
    public async Task Upload_RejectsAFileOverTheLimit()
    {
        (DocumentService service, HermesContext context) = Build(maxBytes: 1024);
        (int packetId, int typeId) = Seed(context);

        UploadResult result = await service.UploadAsync(
            packetId, typeId, "big.pdf", Content("x"), declaredSize: 5_000_000, "tester");

        Assert.IsFalse(result.Ok);
        StringAssert.Contains(result.Error!, "limit");
    }

    [TestMethod]
    public async Task Upload_RejectsAnEmptyFile()
    {
        (DocumentService service, HermesContext context) = Build();
        (int packetId, int typeId) = Seed(context);

        UploadResult result = await service.UploadAsync(
            packetId, typeId, "empty.pdf", Content(""), 0, "tester");

        Assert.IsFalse(result.Ok);
        StringAssert.Contains(result.Error!, "empty");
    }

    [TestMethod]
    public async Task Upload_AddsToARequirementRatherThanReplacingIt()
    {
        // The v1.2 behaviour. A certificate of conformance runs to several sheets and a
        // consolidated shipment carries one invoice per pallet, so a second upload must
        // not quietly soft-delete the first.
        (DocumentService service, HermesContext context) = Build();
        (int packetId, int typeId) = Seed(context);

        UploadResult first = await service.UploadAsync(
            packetId, typeId, "page1.pdf", Content("one"), 3, "tester");
        UploadResult second = await service.UploadAsync(
            packetId, typeId, "page2.pdf", Content("two"), 3, "tester");

        Assert.IsTrue(second.Ok, second.Error);

        await using HermesContext verify = NewContext();
        List<ShipmentDocument> all = await verify.ShipmentDocuments.ToListAsync();

        Assert.AreEqual(2, all.Count);
        Assert.AreEqual(2, all.Count(d => !d.IsDeleted), "Both files must stay live.");
        Assert.IsTrue(all.All(d => d.ReplacedByDocumentId is null),
            "Nothing was replaced, so no version chain should have been written.");
        Assert.AreNotEqual(first.Document!.StoredPath, second.Document!.StoredPath,
            "Two files on one requirement must not share a stored path.");
    }

    [TestMethod]
    public async Task Upload_RefusesAFileAlreadyAttachedToTheSameRequirement()
    {
        // Additive upload makes a double-click cheap, and the cost of getting this wrong
        // is sending the customer the same page twice.
        (DocumentService service, HermesContext context) = Build();
        (int packetId, int typeId) = Seed(context);

        await service.UploadAsync(packetId, typeId, "cert.pdf", Content("same"), 4, "tester");

        UploadResult again = await service.UploadAsync(
            packetId, typeId, "cert-copy.pdf", Content("same"), 4, "tester");

        Assert.IsFalse(again.Ok);
        StringAssert.Contains(again.Error!, "cert.pdf", "The message must name the file already attached.");

        await using HermesContext verify = NewContext();
        Assert.AreEqual(1, await verify.ShipmentDocuments.CountAsync(),
            "The refused upload must not have written a row.");
    }

    [TestMethod]
    public async Task Upload_AllowsTheSameContentUnderADifferentRequirement()
    {
        // One scan can legitimately serve two purposes, so the duplicate guard is scoped
        // to the requirement rather than the packet.
        (DocumentService service, HermesContext context) = Build();
        (int packetId, int typeId) = Seed(context);

        DocumentType other = new()
        {
            Code = "COO",
            Name = "Certificate of Origin",
            SortOrder = 2,
            CreatedOn = DateTime.UtcNow,
            CreatedBy = "seed"
        };

        context.DocumentTypes.Add(other);
        context.SaveChanges();

        await service.UploadAsync(packetId, typeId, "shared.pdf", Content("same"), 4, "tester");

        UploadResult second = await service.UploadAsync(
            packetId, other.Id, "shared.pdf", Content("same"), 4, "tester");

        Assert.IsTrue(second.Ok, second.Error);
    }

    [TestMethod]
    public async Task Upload_ReplacingOneFileKeepsItsSiblingsAndLinksTheChain()
    {
        // Replace is now per file. The replaced row is soft-deleted and its file stays on
        // disk; everything else on the requirement is untouched.
        (DocumentService service, HermesContext context) = Build();
        (int packetId, int typeId) = Seed(context);

        UploadResult keep = await service.UploadAsync(
            packetId, typeId, "keep.pdf", Content("keep"), 4, "tester");
        UploadResult crooked = await service.UploadAsync(
            packetId, typeId, "crooked.pdf", Content("bad"), 3, "tester");

        UploadResult rescan = await service.UploadAsync(
            packetId, typeId, "rescan.pdf", Content("good"), 4, "tester",
            replacesDocumentId: crooked.Document!.Id);

        Assert.IsTrue(rescan.Ok, rescan.Error);

        await using HermesContext verify = NewContext();
        List<ShipmentDocument> all = await verify.ShipmentDocuments.ToListAsync();

        Assert.AreEqual(3, all.Count, "Every row must survive.");

        ShipmentDocument old = all.Single(d => d.IsDeleted);
        Assert.AreEqual(crooked.Document!.Id, old.Id, "Only the targeted file may be replaced.");
        Assert.AreEqual(rescan.Document!.Id, old.ReplacedByDocumentId, "The version chain must be linked.");
        Assert.AreEqual("tester", old.DeletedBy);
        Assert.IsTrue(File.Exists(Path.Combine(root, old.StoredPath)), "The replaced file must stay on disk.");

        Assert.IsFalse(all.Single(d => d.Id == keep.Document!.Id).IsDeleted,
            "A sibling must not be touched by a replacement.");
    }

    [TestMethod]
    public async Task Upload_RefusesToReplaceADocumentThatIsNoLongerAttached()
    {
        // Two technicians on one packet: the file was removed while this screen still
        // showed it. Acting on a stale view must fail loudly rather than silently adding.
        (DocumentService service, HermesContext context) = Build();
        (int packetId, int typeId) = Seed(context);

        UploadResult original = await service.UploadAsync(
            packetId, typeId, "gone.pdf", Content("gone"), 4, "tester");

        await service.RemoveAsync(original.Document!.Id, "someone else");

        UploadResult result = await service.UploadAsync(
            packetId, typeId, "new.pdf", Content("new"), 3, "tester",
            replacesDocumentId: original.Document!.Id);

        Assert.IsFalse(result.Ok);
        StringAssert.Contains(result.Error!, "no longer attached");
    }

    [TestMethod]
    public async Task Remove_SoftDeletesAndLeavesTheFileInPlace()
    {
        (DocumentService service, HermesContext context) = Build();
        (int packetId, int typeId) = Seed(context);

        UploadResult uploaded = await service.UploadAsync(
            packetId, typeId, "slip.pdf", Content("x"), 1, "tester");

        await service.RemoveAsync(uploaded.Document!.Id, "remover");

        await using HermesContext verify = NewContext();
        ShipmentDocument document = verify.ShipmentDocuments.Single();

        Assert.IsTrue(document.IsDeleted);
        Assert.AreEqual("remover", document.DeletedBy);
        Assert.IsTrue(File.Exists(Path.Combine(root, document.StoredPath)));
    }

    [TestMethod]
    public async Task Open_ReturnsTheStoredContent()
    {
        (DocumentService service, HermesContext context) = Build();
        (int packetId, int typeId) = Seed(context);

        UploadResult uploaded = await service.UploadAsync(
            packetId, typeId, "slip.pdf", Content("round trip"), 10, "tester");

        (ShipmentDocument Document, Stream Content)? opened =
            await service.OpenAsync(uploaded.Document!.Id);

        Assert.IsNotNull(opened);
        using StreamReader reader = new(opened!.Value.Content);
        Assert.AreEqual("round trip", await reader.ReadToEndAsync());
    }

    [TestMethod]
    public async Task Open_ReturnsNullWhenTheFileHasGoneMissing()
    {
        // Rows outlive files. A missing file must be reported, not crash the screen.
        (DocumentService service, HermesContext context) = Build();
        (int packetId, int typeId) = Seed(context);

        UploadResult uploaded = await service.UploadAsync(
            packetId, typeId, "slip.pdf", Content("x"), 1, "tester");

        File.Delete(Path.Combine(root, uploaded.Document!.StoredPath));

        Assert.IsNull(await service.OpenAsync(uploaded.Document!.Id));
    }

    [TestMethod]
    public async Task Upload_RefusesWhenThePacketDoesNotExist()
    {
        (DocumentService service, HermesContext context) = Build();
        (_, int typeId) = Seed(context);

        UploadResult result = await service.UploadAsync(
            packetId: 9999, typeId, "slip.pdf", Content("x"), 1, "tester");

        Assert.IsFalse(result.Ok);
        StringAssert.Contains(result.Error!, "packet");
    }

    [TestMethod]
    public void Store_RefusesAPathThatEscapesTheRoot()
    {
        // Customer and order numbers come from the ERP, but they are untrusted as far as
        // the filesystem is concerned.
        FileSystemDocumentStore store = new(
            Options.Create(new DocumentStoreOptions { Root = root }),
            NullLogger<FileSystemDocumentStore>.Instance);

        Assert.ThrowsExactly<InvalidOperationException>(
            () => store.Exists(Path.Combine("..", "..", "escaped.pdf")));
    }

    [TestMethod]
    public async Task Store_SanitisesTraversalInsideAPathSegment()
    {
        FileSystemDocumentStore store = new(
            Options.Create(new DocumentStoreOptions { Root = root }),
            NullLogger<FileSystemDocumentStore>.Instance);

        StoredFile stored = await store.SaveAsync(
            new DocumentStorePath("../evil", "ECD", "../..", new DateOnly(2024, 6, 13), "PACKSLIP", ".pdf"),
            Content("x"));

        Assert.IsTrue(File.Exists(Path.Combine(root, stored.RelativePath)));
        Assert.IsFalse(stored.RelativePath.Contains("..", StringComparison.Ordinal),
            "Traversal must not survive into the stored path.");
    }

    // ------------------------------------------------------------------ helpers

    private static Stream Content(string text) => new MemoryStream(Encoding.UTF8.GetBytes(text));

    private (DocumentService, HermesContext) Build(long maxBytes = 26_214_400)
    {
        InMemoryFactory factory = new(database);

        FileSystemDocumentStore store = new(
            Options.Create(new DocumentStoreOptions { Root = root, MaxFileBytes = maxBytes }),
            NullLogger<FileSystemDocumentStore>.Instance);

        DocumentService service = new(
            factory, store,
            Options.Create(new DocumentStoreOptions { Root = root, MaxFileBytes = maxBytes }),
            new PacketStatusService(
                new ChecklistService(factory, NullLogger<ChecklistService>.Instance),
                new AuditService(factory, NullLogger<AuditService>.Instance),
                NullLogger<PacketStatusService>.Instance),
            new AuditService(factory, NullLogger<AuditService>.Instance),
            NullLogger<DocumentService>.Instance);

        return (service, factory.CreateDbContext());
    }

    private HermesContext NewContext() => new InMemoryFactory(database).CreateDbContext();

    private static (int PacketId, int TypeId) Seed(
        HermesContext context, string? acceptedExtensions = null)
    {
        DocumentType type = new()
        {
            Code = "PACKSLIP",
            Name = "Packing Slip",
            SortOrder = 10,
            IsActive = true,
            AllowedExtensions = acceptedExtensions,
            CreatedOn = DateTime.UtcNow,
            CreatedBy = "seed"
        };

        ShipmentPacket packet = new()
        {
            SiteRef = "ECD",
            OrderNumber = "MS01380272",
            ShipDate = new DateOnly(2024, 6, 13),
            CustNumSnapshot = "9033502",
            CustSeqSnapshot = 1,
            DocumentStatus = DocumentStatus.Yellow,
            TransmissionStatus = TransmissionStatus.NotSent,
            CreatedOn = DateTime.UtcNow,
            CreatedBy = "seed"
        };

        context.DocumentTypes.Add(type);
        context.ShipmentPackets.Add(packet);
        context.SaveChanges();

        return (packet.Id, type.Id);
    }

    private sealed class InMemoryFactory(string databaseName) : IDbContextFactory<HermesContext>
    {
        public HermesContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<HermesContext>()
                .UseInMemoryDatabase(databaseName)
                .Options);
    }
}
