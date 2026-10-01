using Hermes.EFContexts;
using Hermes.EFModels;

namespace Hermes.Modules.Services;

public sealed record WaiverResult(bool Ok, string? Error = null)
{
    public static readonly WaiverResult Success = new(true);
    public static WaiverResult Rejected(string error) => new(false, error);
}

public interface IRequirementWaiverService
{
    /// <summary>
    /// Sets one required document aside for one shipment.
    /// </summary>
    /// <remarks>
    /// Scoped to the packet, never the customer. Changing what a customer requires is
    /// configuration and belongs to Customer Service; this says only that this shipment
    /// goes without.
    /// </remarks>
    Task<WaiverResult> WaiveAsync(
        int packetId, int documentTypeId, string reason, string? note, string user,
        CancellationToken ct = default);

    /// <summary>Restores the requirement. The waiver row stays, marked revoked.</summary>
    Task<WaiverResult> RevokeAsync(
        int packetId, int documentTypeId, string user, CancellationToken ct = default);
}

public sealed class RequirementWaiverService(
    IDbContextFactory<HermesContext> contextFactory,
    IPacketStatusService statuses,
    IAuditService audit,
    ILogger<RequirementWaiverService> logger) : IRequirementWaiverService
{
    public async Task<WaiverResult> WaiveAsync(
        int packetId, int documentTypeId, string reason, string? note, string user,
        CancellationToken ct = default)
    {
        if (!WaiverReason.All.Contains(reason))
        {
            return WaiverResult.Rejected("That is not a recognised reason.");
        }

        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        ShipmentPacket? packet = await context.ShipmentPackets
            .FirstOrDefaultAsync(p => p.Id == packetId, ct)
            .ConfigureAwait(false);

        if (packet is null)
        {
            return WaiverResult.Rejected("That shipment packet no longer exists.");
        }

        DocumentType? type = await context.DocumentTypes
            .FirstOrDefaultAsync(t => t.Id == documentTypeId, ct)
            .ConfigureAwait(false);

        if (type is null)
        {
            return WaiverResult.Rejected("That document type no longer exists.");
        }

        bool alreadyWaived = await context.PacketRequirementWaivers
            .AnyAsync(w => w.PacketId == packetId && w.DocumentTypeId == documentTypeId && w.IsActive, ct)
            .ConfigureAwait(false);

        if (alreadyWaived)
        {
            // Someone else got there first, or the screen is stale. Either way the
            // outcome they wanted already holds.
            return WaiverResult.Rejected($"{type.Name} is already marked not required for this shipment.");
        }

        bool hasFiles = await context.ShipmentDocuments
            .AnyAsync(d => d.PacketId == packetId && d.DocumentTypeId == documentTypeId && !d.IsDeleted, ct)
            .ConfigureAwait(false);

        if (hasFiles)
        {
            // Waiving something already supplied would record a decision that was never
            // needed, and leave the file attached but the requirement marked skipped.
            return WaiverResult.Rejected(
                $"{type.Name} already has a file attached, so there is nothing to waive. "
                + "Remove the file first if it should not have been uploaded.");
        }

        context.PacketRequirementWaivers.Add(new PacketRequirementWaiver
        {
            PacketId = packetId,
            DocumentTypeId = documentTypeId,
            Reason = reason,
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            WaivedOn = DateTime.UtcNow,
            WaivedBy = user,
            IsActive = true
        });

        audit.Record(context, new AuditEntry
        {
            PacketId = packetId,
            EventType = AuditEventType.RequirementWaived,
            DocumentTypeId = documentTypeId,
            ActedBy = user,
            Result = AuditResult.Success,
            Detail = WaiverReason.Describe(reason)
                   + (string.IsNullOrWhiteSpace(note) ? string.Empty : $" - {note.Trim()}")
        });

        // Saved BEFORE recalculating: the status comes from the checklist, and the
        // checklist is built on its own context, so it sees only committed data.
        await context.SaveChangesAsync(ct).ConfigureAwait(false);

        await statuses.RefreshAsync(context, packet, user, ct).ConfigureAwait(false);
        await context.SaveChangesAsync(ct).ConfigureAwait(false);

        logger.LogInformation(
            "{User} waived {Code} on packet {PacketId}: {Reason}.",
            user, type.Code, packetId, reason);

        return WaiverResult.Success;
    }

    public async Task<WaiverResult> RevokeAsync(
        int packetId, int documentTypeId, string user, CancellationToken ct = default)
    {
        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        PacketRequirementWaiver? waiver = await context.PacketRequirementWaivers
            .Include(w => w.DocumentType)
            .FirstOrDefaultAsync(
                w => w.PacketId == packetId && w.DocumentTypeId == documentTypeId && w.IsActive, ct)
            .ConfigureAwait(false);

        if (waiver is null)
        {
            return WaiverResult.Rejected("That document is not currently marked as not required.");
        }

        waiver.IsActive = false;
        waiver.RevokedOn = DateTime.UtcNow;
        waiver.RevokedBy = user;

        audit.Record(context, new AuditEntry
        {
            PacketId = packetId,
            EventType = AuditEventType.RequirementWaiverRevoked,
            DocumentTypeId = documentTypeId,
            ActedBy = user,
            Result = AuditResult.Success,
            Detail = $"was {WaiverReason.Describe(waiver.Reason).ToLowerInvariant()}"
        });

        await context.SaveChangesAsync(ct).ConfigureAwait(false);

        ShipmentPacket? packet = await context.ShipmentPackets
            .FirstOrDefaultAsync(p => p.Id == packetId, ct)
            .ConfigureAwait(false);

        if (packet is not null)
        {
            await statuses.RefreshAsync(context, packet, user, ct).ConfigureAwait(false);
            await context.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        logger.LogInformation(
            "{User} restored {Code} on packet {PacketId}.",
            user, waiver.DocumentType?.Code ?? documentTypeId.ToString(), packetId);

        return WaiverResult.Success;
    }
}
