using System.Security.Cryptography;
using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Storage;
using Microsoft.Extensions.Options;

namespace Hermes.Modules.Services;

/// <summary>Why an upload was refused. Never thrown for validation — returned.</summary>
public sealed record UploadResult(bool Ok, string? Error = null, ShipmentDocument? Document = null)
{
    public static UploadResult Rejected(string error) => new(false, error);
    public static UploadResult Success(ShipmentDocument document) => new(true, null, document);
}

public interface IDocumentService
{
    /// <summary>
    /// Stores a file against a document type on a packet. Validation failures come back
    /// as a result, not an exception.
    /// </summary>
    /// <param name="replacesDocumentId">
    /// When supplied, that one file is soft-deleted and its version chain is pointed at
    /// the new row. Other files on the same requirement are untouched. When null the
    /// upload is purely additive — which is the normal case since v1.2.
    /// </param>
    /// <param name="sourceSystem">
    /// The system the file was retrieved from, such as Piyovi, or null when a person
    /// supplied it. A retrieved file is recorded as Generated rather than Uploaded.
    /// </param>
    Task<UploadResult> UploadAsync(
        int packetId, int documentTypeId, string fileName, Stream content, long declaredSize,
        string user, int? replacesDocumentId = null, string? sourceSystem = null,
        CancellationToken ct = default);

    /// <summary>Soft-deletes one document, leaving the file on disk.</summary>
    Task RemoveAsync(int documentId, string user, CancellationToken ct = default);

    /// <summary>The document plus an open stream, or null when either is missing.</summary>
    Task<(ShipmentDocument Document, Stream Content)?> OpenAsync(int documentId, CancellationToken ct = default);

    /// <summary>
    /// The file types the pickers suggest. Not a restriction - an upload of any type is
    /// accepted unless the document type names a list of its own.
    /// </summary>
    IReadOnlyList<string> OfferedExtensions { get; }

    long MaxFileBytes { get; }
}

public sealed class DocumentService(
    IDbContextFactory<HermesContext> contextFactory,
    IDocumentStore store,
    IOptions<DocumentStoreOptions> storeOptions,
    IPacketStatusService statuses,
    IAuditService audit,
    ILogger<DocumentService> logger) : IDocumentService
{
    private readonly DocumentStoreOptions _options = storeOptions.Value;

    public IReadOnlyList<string> OfferedExtensions => _options.OfferedExtensionList();

    public long MaxFileBytes => _options.MaxFileBytes;

    public async Task<UploadResult> UploadAsync(
        int packetId, int documentTypeId, string fileName, Stream content, long declaredSize,
        string user, int? replacesDocumentId = null, string? sourceSystem = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return UploadResult.Rejected("The file has no name.");
        }

        string extension = Path.GetExtension(fileName).ToLowerInvariant();

        // No application-wide whitelist. A shipment carries whatever the customer, the
        // carrier or the regulator produced, and a central list meant a document nobody
        // anticipated could not be filed until someone deployed a configuration change.
        // Restriction now lives on the document type, where an administrator can set it -
        // see the per-type check below.
        if (declaredSize > MaxFileBytes)
        {
            return UploadResult.Rejected(
                $"That file is {declaredSize / 1024 / 1024} MB. The limit is {MaxFileBytes / 1024 / 1024} MB.");
        }

        if (declaredSize <= 0)
        {
            return UploadResult.Rejected("That file is empty.");
        }

        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        ShipmentPacket? packet = await context.ShipmentPackets
            .FirstOrDefaultAsync(p => p.Id == packetId, ct)
            .ConfigureAwait(false);

        if (packet is null)
        {
            return UploadResult.Rejected("That shipment packet no longer exists.");
        }

        DocumentType? type = await context.DocumentTypes
            .FirstOrDefaultAsync(d => d.Id == documentTypeId, ct)
            .ConfigureAwait(false);

        if (type is null)
        {
            return UploadResult.Rejected("That document type no longer exists.");
        }

        // The only file-type restriction there is: what the document type names. A
        // certificate that must be a PDF rather than a phone photograph, say. Checked here
        // rather than at the top because it needs the type, which needs the packet.
        // Nothing set means anything is accepted, which is the default for a new type.
        if (!string.IsNullOrWhiteSpace(type.AllowedExtensions))
        {
            string[] permitted = type.AllowedExtensions
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(e => e.StartsWith('.') ? e.ToLowerInvariant() : $".{e.ToLowerInvariant()}")
                .ToArray();

            if (!permitted.Contains(extension))
            {
                return await RejectAsync(context, packetId, type,
                    $"{type.Name} only accepts {string.Join(", ", permitted)}.",
                    fileName, user, ct).ConfigureAwait(false);
            }
        }

        // Every live file already on this requirement. Since v1.2 there can be several:
        // a certificate of conformance runs to several sheets, and a consolidated
        // shipment carries one invoice per pallet.
        List<ShipmentDocument> existing = await context.ShipmentDocuments
            .Where(d => d.PacketId == packetId && d.DocumentTypeId == documentTypeId && !d.IsDeleted)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // An explicit replacement targets ONE file. Anything else on the requirement is
        // left alone, which is the whole point of replacing per file rather than per row.
        ShipmentDocument? replacing = null;

        if (replacesDocumentId is not null)
        {
            replacing = existing.FirstOrDefault(d => d.Id == replacesDocumentId.Value);

            if (replacing is null)
            {
                // Either it was removed by someone else, or it belongs to a different
                // packet or requirement. Both mean this upload is acting on a stale view.
                return UploadResult.Rejected(
                    "The document being replaced is no longer attached to this requirement. "
                    + "Refresh and try again.");
            }
        }

        // Hash before writing anything. Uploading is additive now, so a double-click or a
        // re-picked file would otherwise quietly attach the same page twice and send it
        // to the customer twice. Buffering is affordable because declaredSize has already
        // been checked against MaxFileBytes.
        using MemoryStream buffered = new(capacity: (int)Math.Min(declaredSize, MaxFileBytes));
        await content.CopyToAsync(buffered, ct).ConfigureAwait(false);
        buffered.Position = 0;

        string incomingHash =
            Convert.ToHexString(await SHA256.HashDataAsync(buffered, ct).ConfigureAwait(false))
                .ToLowerInvariant();

        buffered.Position = 0;

        ShipmentDocument? duplicate = existing
            .Where(d => d.Id != replacing?.Id)
            .FirstOrDefault(d => string.Equals(d.ContentHash, incomingHash, StringComparison.OrdinalIgnoreCase));

        if (duplicate is not null)
        {
            // The same content under a DIFFERENT requirement is fine and not checked
            // here — one scan can legitimately serve two purposes.
            return await RejectAsync(context, packetId, type,
                $"That file is already attached to {type.Name} as '{duplicate.OriginalFileName}'.",
                fileName, user, ct).ConfigureAwait(false);
        }

        StoredFile stored;
        try
        {
            stored = await store.SaveAsync(
                new DocumentStorePath(
                    packet.CustNumSnapshot, packet.SiteRef, packet.OrderNumber,
                    packet.ShipDate, type.Code, extension),
                buffered, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A store failure must not leave a database row pointing at nothing.
            logger.LogError(ex, "Could not write an upload for packet {PacketId}.", packetId);

            return await RejectAsync(context, packetId, type,
                "The file could not be saved to the document store.",
                fileName, user, ct).ConfigureAwait(false);
        }

        ShipmentDocument document = new()
        {
            PacketId = packetId,
            DocumentTypeId = documentTypeId,
            OriginalFileName = Path.GetFileName(fileName),
            StoredFileName = stored.StoredFileName,
            StoredPath = stored.RelativePath,
            FileExtension = extension,
            ContentType = ContentTypeFor(extension),
            FileSizeBytes = stored.SizeBytes,
            ContentHash = stored.ContentHash,
            Source = sourceSystem is null ? DocumentSource.Uploaded : DocumentSource.Generated,
            SourceSystem = sourceSystem,
            UploadedOn = DateTime.UtcNow,
            UploadedBy = user
        };

        if (replacing is not null)
        {
            // Soft delete only. The file it points at stays on disk — a replaced
            // document must remain traceable.
            replacing.IsDeleted = true;
            replacing.DeletedOn = DateTime.UtcNow;
            replacing.DeletedBy = user;
        }

        context.ShipmentDocuments.Add(document);

        // Replacing is its own event rather than a removal plus an upload: one action by
        // the technician should read as one line of history, and it names what it
        // displaced.
        audit.Record(context, new AuditEntry
        {
            PacketId = packetId,
            EventType = replacing is not null
                ? AuditEventType.DocumentReplaced
                : AuditEventType.DocumentUploaded,
            DocumentTypeId = documentTypeId,
            ActedBy = user,
            Result = AuditResult.Success,
            Detail = replacing is not null
                ? $"{document.OriginalFileName} ({FormatSize(stored.SizeBytes)}) replaced "
                  + replacing.OriginalFileName
                : $"{document.OriginalFileName} ({FormatSize(stored.SizeBytes)})"
                  + (sourceSystem is null ? string.Empty : $" from {sourceSystem}")
        }).Document = document;

        await context.SaveChangesAsync(ct).ConfigureAwait(false);

        // Link the version chain now that the new row has an identity.
        if (replacing is not null)
        {
            replacing.ReplacedByDocumentId = document.Id;
            await context.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        // This upload may have been the last required document, so the packet can turn
        // Green here. Saving when unchanged is cheap - EF writes nothing.
        await statuses.RefreshAsync(context, packet, user, ct).ConfigureAwait(false);
        await context.SaveChangesAsync(ct).ConfigureAwait(false);

        logger.LogInformation(
            "{User} uploaded {Type} to packet {PacketId} as document {DocumentId}{Replaced}.",
            user, type.Code, packetId, document.Id,
            replacing is not null ? $", replacing document {replacing.Id}" : string.Empty);

        return UploadResult.Success(document);
    }

    public async Task RemoveAsync(int documentId, string user, CancellationToken ct = default)
    {
        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        ShipmentDocument? document = await context.ShipmentDocuments
            .FirstOrDefaultAsync(d => d.Id == documentId, ct)
            .ConfigureAwait(false);

        if (document is null || document.IsDeleted)
        {
            return;
        }

        // Soft delete only. The file stays on disk so history remains readable.
        document.IsDeleted = true;
        document.DeletedOn = DateTime.UtcNow;
        document.DeletedBy = user;

        audit.Record(context, new AuditEntry
        {
            PacketId = document.PacketId,
            EventType = AuditEventType.DocumentRemoved,
            DocumentTypeId = document.DocumentTypeId,
            ShipmentDocumentId = document.Id,
            ActedBy = user,
            Result = AuditResult.Success,
            Detail = document.OriginalFileName
        });

        // Committed BEFORE recalculating. The status is derived from the checklist, and
        // the checklist is built on its own context, so it can only see what has been
        // saved - refreshing first would rebuild against a packet that still appears to
        // hold this file and leave the status unchanged.
        await context.SaveChangesAsync(ct).ConfigureAwait(false);

        // Removing a file can take a packet back out of Green.
        ShipmentPacket? packet = await context.ShipmentPackets
            .FirstOrDefaultAsync(p => p.Id == document.PacketId, ct)
            .ConfigureAwait(false);

        if (packet is not null)
        {
            await statuses.RefreshAsync(context, packet, user, ct).ConfigureAwait(false);
            await context.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        logger.LogInformation("{User} removed document {DocumentId}.", user, documentId);
    }

    /// <summary>
    /// Records a refused upload and returns the rejection.
    /// </summary>
    /// <remarks>
    /// Only refusals reached after the packet and document type are known get an event -
    /// a rejection needs a transaction to belong to. The earlier checks on file name,
    /// extension and size deliberately do not: they fire before anything is known about
    /// the shipment, and logging every mistyped file dialog would bury the events that
    /// matter. The technician is told either way, through the returned message.
    /// </remarks>
    private async Task<UploadResult> RejectAsync(
        HermesContext context, int packetId, DocumentType type, string reason,
        string fileName, string user, CancellationToken ct)
    {
        audit.Record(context, new AuditEntry
        {
            PacketId = packetId,
            EventType = AuditEventType.UploadRejected,
            DocumentTypeId = type.Id,
            ActedBy = user,
            Result = AuditResult.Rejected,
            Detail = $"{Path.GetFileName(fileName)}: {reason}"
        });

        await context.SaveChangesAsync(ct).ConfigureAwait(false);

        return UploadResult.Rejected(reason);
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / 1024.0 / 1024.0:0.#} MB"
    };

    public async Task<(ShipmentDocument, Stream)?> OpenAsync(int documentId, CancellationToken ct = default)
    {
        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        ShipmentDocument? document = await context.ShipmentDocuments
            .FirstOrDefaultAsync(d => d.Id == documentId, ct)
            .ConfigureAwait(false);

        if (document is null)
        {
            return null;
        }

        Stream? content = store.OpenRead(document.StoredPath);

        return content is null ? null : (document, content);
    }

    private static string ContentTypeFor(string extension) => extension switch
    {
        ".pdf" => "application/pdf",
        ".doc" => "application/msword",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xls" => "application/vnd.ms-excel",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        _ => "application/octet-stream"
    };
}
