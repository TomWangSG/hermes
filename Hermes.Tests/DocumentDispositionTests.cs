using Hermes.Modules.Storage;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Hermes.Tests;

/// <summary>
/// How a stored document reaches the browser: what may be shown in place, and under what
/// name it saves.
/// </summary>
[TestClass]
public sealed class DocumentDispositionTests
{
    [TestMethod]
    public void APreviewStillCarriesTheUploadedName()
    {
        // The reason this exists. A browser showing a PDF in place offers its own
        // download button, and with no name in the header it falls back to the last
        // segment of the URL - so a customer's packing slip saved from the preview
        // arrived called "5", after the row id.
        string header = DocumentDisposition.HeaderFor(
            "MS01380272_PS.pdf", ".pdf", forceDownload: false);

        StringAssert.StartsWith(header, "inline", "A PDF must still render in place.");
        StringAssert.Contains(header, "MS01380272_PS.pdf");
    }

    [TestMethod]
    public void ADownloadCarriesTheUploadedName()
    {
        string header = DocumentDisposition.HeaderFor(
            "MS01380272_PS.pdf", ".pdf", forceDownload: true);

        StringAssert.StartsWith(header, "attachment");
        StringAssert.Contains(header, "MS01380272_PS.pdf");
    }

    [TestMethod]
    public void AnythingThatCouldRunIsDownloadedRatherThanShown()
    {
        // Uploads accept any file type. Served inline, these execute on Hermes's own
        // origin as the signed-in Windows user.
        foreach (string extension in new[] { ".html", ".htm", ".svg", ".xml", ".docx", ".zip", ".dat" })
        {
            string header = DocumentDisposition.HeaderFor($"file{extension}", extension, forceDownload: false);

            StringAssert.StartsWith(header, "attachment",
                $"{extension} must not be rendered in place.");
        }
    }

    [TestMethod]
    public void TheTypesABrowserRendersSafelyAreShownInPlace()
    {
        foreach (string extension in new[] { ".pdf", ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp" })
        {
            Assert.IsTrue(DocumentDisposition.RendersSafely(extension), extension);
            StringAssert.StartsWith(
                DocumentDisposition.HeaderFor($"file{extension}", extension, forceDownload: false),
                "inline", extension);
        }
    }

    [TestMethod]
    public void TheExtensionIsReadWithoutRegardToCaseOrStraySpace()
    {
        Assert.IsTrue(DocumentDisposition.RendersSafely(".PDF"));
        Assert.IsTrue(DocumentDisposition.RendersSafely(" .Pdf "));
        Assert.IsFalse(DocumentDisposition.RendersSafely(null));
        Assert.IsFalse(DocumentDisposition.RendersSafely(""));
    }

    [TestMethod]
    public void ANameWithQuotesOrNonAsciiSurvivesTheHeader()
    {
        // The name is whatever the technician uploaded, so it can hold anything a file
        // name may legally hold. Interpolating it into the header would let a quote end
        // the value early; a newline would be worse.
        string header = DocumentDisposition.HeaderFor(
            "pro forma \"final\" – Köln.pdf", ".pdf", forceDownload: true);

        Assert.IsFalse(header.Contains('\n') || header.Contains('\r'),
            "A header value must never carry a line break.");

        // Non-ASCII goes in the RFC 5987 form, which is what browsers read it from.
        StringAssert.Contains(header, "filename*=");
    }
}
