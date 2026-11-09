using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using Hermes.Modules.Distribution;
using Microsoft.Extensions.Options;

namespace Hermes.Modules.Storage;

public sealed class DocumentStoreOptions
{
    public const string SectionName = "DocumentStore";

    /// <summary>
    /// Root of the document store, e.g.
    /// <c>\\app-prod\d$\inetpub\UploadedDocuments\Hermes</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The <c>d$</c> administrative share on the application server, matching SDSFinder.
    /// Reaching it requires the service account to hold local administrator rights on
    /// that server — a deliberate choice to stay consistent with the existing document
    /// application rather than provisioning a dedicated share.
    /// </para>
    /// <para>
    /// Only paths <b>relative</b> to this root are stored in the database, so moving to
    /// a named share later is a configuration change plus a file copy, not a data
    /// migration.
    /// </para>
    /// </remarks>
    [Required(AllowEmptyStrings = false)]
    public string Root { get; set; } = default!;

    /// <summary>The largest file an upload or a Piyovi pull accepts.</summary>
    /// <remarks>
    /// Capped at what one email can carry. A larger file would upload and then sit on the
    /// packet unsendable, even split, so it is refused here where it can be replaced
    /// straight away rather than discovered at the send button.
    /// </remarks>
    [Range(1024, DistributionOptions.MaxAcceptedByEmailApi)]
    public long MaxFileBytes { get; set; } = DistributionOptions.MaxAcceptedByEmailApi;

    /// <summary>
    /// The file types the catalogue screen offers when restricting a document type.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A menu, <b>not</b> a gate. Uploads accept any file type unless the document type
    /// itself names a list - a shipment carries whatever the customer, the carrier or the
    /// regulator produced, and a central whitelist meant an administrator could not accept
    /// a new one without a deployment. This list only decides what the picker offers.
    /// </para>
    /// <para>
    /// It was <c>AllowedExtensions</c> and it did gate uploads. The name changed with the
    /// meaning: an "allowed" list that allows everything not on it would be read as a
    /// restriction by the next person to open this file.
    /// </para>
    /// </remarks>
    public string OfferedExtensions { get; set; } =
        ".pdf,.doc,.docx,.xls,.xlsx,.csv,.txt,.jpg,.jpeg,.png,.gif,.tif,.tiff,.zip,.eml,.msg,.xml,.htm,.html";

    public string[] OfferedExtensionList() =>
        OfferedExtensions
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(e => e.StartsWith('.') ? e.ToLowerInvariant() : $".{e.ToLowerInvariant()}")
            .Distinct()
            .ToArray();
}

/// <summary>Where a stored file ended up, and what it contained.</summary>
public sealed record StoredFile(string RelativePath, string StoredFileName, long SizeBytes, string ContentHash);

public interface IDocumentStore
{
    /// <summary>Writes a file and returns its path relative to the configured root.</summary>
    Task<StoredFile> SaveAsync(
        DocumentStorePath path, Stream content, CancellationToken ct = default);

    /// <summary>Opens a stored file for reading, or null when it is missing from disk.</summary>
    Stream? OpenRead(string relativePath);

    bool Exists(string relativePath);
}

/// <summary>
/// The pieces of the agreed storage convention:
/// <c>{CustNum}\{SiteRef}-{OrderNumber}-{yyyyMMdd}\{DocTypeCode}_{yyyyMMddHHmmss}{ext}</c>
/// </summary>
/// <remarks>
/// The ship date is part of the folder because one order ships repeatedly — without it a
/// partial shipment months later would write into the first shipment's folder.
/// </remarks>
public sealed record DocumentStorePath(
    string CustNum,
    string SiteRef,
    string OrderNumber,
    DateOnly ShipDate,
    string DocumentTypeCode,
    string Extension);

public sealed class FileSystemDocumentStore(
    IOptions<DocumentStoreOptions> options,
    ILogger<FileSystemDocumentStore> logger) : IDocumentStore
{
    private readonly DocumentStoreOptions _options = options.Value;

    public async Task<StoredFile> SaveAsync(
        DocumentStorePath path, Stream content, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(content);

        string folder = Path.Combine(
            Sanitise(path.CustNum),
            Sanitise($"{path.SiteRef}-{path.OrderNumber}-{path.ShipDate:yyyyMMdd}"));

        // Timestamped so replacing a document never overwrites the file it replaced —
        // the previous version is soft-deleted in the database and must stay readable.
        string fileName = Sanitise(
            $"{path.DocumentTypeCode}_{DateTime.UtcNow:yyyyMMddHHmmssfff}{NormaliseExtension(path.Extension)}");

        string relativePath = Path.Combine(folder, fileName);
        string absolutePath = ResolveWithinRoot(relativePath);

        Directory.CreateDirectory(Path.GetDirectoryName(absolutePath)!);

        long size;
        string hash;

        // FileMode.CreateNew rather than Create: a collision means the timestamp
        // guarantee is broken, and silently overwriting a customer's document would be
        // far worse than failing.
        await using (FileStream target = new(absolutePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await content.CopyToAsync(target, ct).ConfigureAwait(false);
            size = target.Length;
        }

        await using (FileStream written = File.OpenRead(absolutePath))
        {
            hash = Convert.ToHexString(await SHA256.HashDataAsync(written, ct).ConfigureAwait(false)).ToLowerInvariant();
        }

        logger.LogInformation("Stored {RelativePath} ({Size} bytes).", relativePath, size);

        return new StoredFile(relativePath, fileName, size, hash);
    }

    public Stream? OpenRead(string relativePath)
    {
        string absolutePath = ResolveWithinRoot(relativePath);

        if (!File.Exists(absolutePath))
        {
            // The database row survives forever; the file may not. Report it rather than
            // throwing, so the caller can show something useful.
            logger.LogWarning("Stored document {RelativePath} is missing from disk.", relativePath);
            return null;
        }

        return new FileStream(absolutePath, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    public bool Exists(string relativePath) => File.Exists(ResolveWithinRoot(relativePath));

    /// <summary>
    /// Combines with the root and refuses anything that escapes it.
    /// </summary>
    /// <remarks>
    /// Customer numbers and order numbers come from Syteline, not from a browser, but
    /// they are still untrusted input as far as the filesystem is concerned. This is the
    /// single place a path is turned absolute, so it is the single place traversal has to
    /// be stopped.
    /// </remarks>
    private string ResolveWithinRoot(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(_options.Root))
        {
            throw new InvalidOperationException(
                "DocumentStore:Root is not configured, so documents cannot be stored or read.");
        }

        string root = Path.GetFullPath(_options.Root);
        string combined = Path.GetFullPath(Path.Combine(root, relativePath));

        // Compare against the root plus a separator. Without it a root of
        // C:\HermesDocuments would also accept C:\HermesDocuments2 — a sibling folder
        // that merely shares the prefix is outside the store.
        string rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;

        if (!combined.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Resolved path escapes the document store root: '{relativePath}'.");
        }

        return combined;
    }

    private static string Sanitise(string segment)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string cleaned = new(segment.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray());

        // Collapse anything that could still act as traversal or an empty segment.
        cleaned = cleaned.Replace("..", "_").Trim('.', ' ');

        return string.IsNullOrWhiteSpace(cleaned) ? "unknown" : cleaned;
    }

    private static string NormaliseExtension(string extension)
    {
        string trimmed = extension.Trim().ToLowerInvariant();

        if (string.IsNullOrEmpty(trimmed))
        {
            return string.Empty;
        }

        return trimmed.StartsWith('.') ? trimmed : $".{trimmed}";
    }
}
