using Microsoft.Net.Http.Headers;

namespace Hermes.Modules.Storage;

/// <summary>
/// How a stored document is handed to the browser: shown in place, or downloaded, and
/// under what name.
/// </summary>
/// <remarks>
/// Its own type so the decision can be tested. Both halves of it are easy to get wrong
/// in ways nobody notices until a customer does - a file that executes when it should
/// download, or a download named after the URL instead of the document.
/// </remarks>
public static class DocumentDisposition
{
    /// <summary>
    /// The file types a browser renders without running anything in them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Hard-coded on purpose, and it was asked in review whether it should be
    /// configuration. It should not. This is a security control, not an operational
    /// preference: the list describes what browsers execute, not what documents Indium
    /// ships, so it neither varies by environment nor drifts as new file types become
    /// common.
    /// </para>
    /// <para>
    /// Configurable, one environment could reintroduce the whole problem - adding
    /// <c>.svg</c> or <c>.html</c> is enough to run script on Hermes's own origin as the
    /// signed-in Windows user - with no review and no deployment to notice it. Wrong in
    /// the other direction, a file downloads instead of previewing. Widening it should
    /// cost a code review, which is what hard-coding it charges.
    /// </para>
    /// </remarks>
    private static readonly string[] RenderedInline =
        [".pdf", ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp"];

    /// <summary>
    /// Whether this file may be shown in place rather than downloaded.
    /// </summary>
    /// <remarks>
    /// By extension rather than content type: the content type is derived from the file
    /// name at upload, so checking it would be checking the same thing one step later.
    /// </remarks>
    public static bool RendersSafely(string? fileExtension) =>
        fileExtension is not null
        && RenderedInline.Contains(fileExtension.Trim().ToLowerInvariant());

    /// <summary>
    /// The <c>Content-Disposition</c> value for one document.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The name is carried on BOTH dispositions, not only on attachment. A browser
    /// showing a PDF in place offers its own download button, and with no name in the
    /// header it falls back to the last segment of the URL - so a customer's packing slip
    /// saved from the preview arrived as "5", named after the row id. The document's own
    /// name is the only name anyone recognises.
    /// </para>
    /// <para>
    /// Built through the header type rather than by interpolating a string: the name
    /// comes from whatever the technician uploaded, so it can hold spaces, quotes,
    /// non-ASCII characters and anything else a file name may legally contain.
    /// SetHttpFileName quotes and encodes it, and emits <c>filename*</c> alongside
    /// <c>filename</c> where that is needed.
    /// </para>
    /// </remarks>
    public static string HeaderFor(string originalFileName, string? fileExtension, bool forceDownload)
    {
        bool inline = !forceDownload && RendersSafely(fileExtension);

        ContentDispositionHeaderValue disposition =
            new(inline ? "inline" : "attachment");

        disposition.SetHttpFileName(originalFileName);

        return disposition.ToString();
    }
}
