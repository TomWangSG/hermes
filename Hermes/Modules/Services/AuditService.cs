using Hermes.EFContexts;
using Hermes.EFModels;

namespace Hermes.Modules.Services;

/// <summary>One event to record. Everything but the type and the actor is optional.</summary>
public sealed record AuditEntry
{
    public required string EventType { get; init; }
    public required string ActedBy { get; init; }

    public int? PacketId { get; init; }
    public int? DocumentTypeId { get; init; }
    public int? ShipmentDocumentId { get; init; }
    public int? EmailSendId { get; init; }
    public string? Result { get; init; }
    public string? Detail { get; init; }
}

public interface IAuditService
{
    /// <summary>
    /// Adds the event to the caller's unit of work and returns it. The caller saves.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Deliberately not async and deliberately not saving. The event has to commit with
    /// the change it describes, in one transaction: a trail that can record an upload
    /// which then failed, or miss one that succeeded, is worse than no trail because it
    /// is believed. Callers already own a context for the operation, so the event joins
    /// it.
    /// </para>
    /// <para>
    /// The row is returned so a caller inserting a packet or document in the same
    /// transaction can set the navigation directly - those keys do not exist until
    /// SaveChanges, and EF fills in the foreign key from the navigation.
    /// </para>
    /// </remarks>
    AuditEvent Record(HermesContext context, AuditEntry entry);

    /// <summary>Every event for one packet, newest first.</summary>
    Task<IReadOnlyList<AuditEvent>> ForPacketAsync(int packetId, CancellationToken ct = default);

    /// <summary>Recent events across every packet, for administrative views.</summary>
    Task<IReadOnlyList<AuditEvent>> RecentAsync(int take = 200, CancellationToken ct = default);
}

public sealed class AuditService(
    IDbContextFactory<HermesContext> contextFactory,
    ILogger<AuditService> logger) : IAuditService
{
    public AuditEvent Record(HermesContext context, AuditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entry);

        if (!AuditEventType.All.Contains(entry.EventType))
        {
            // The database CHECK would catch this, but it would take the whole operation
            // down at SaveChanges, long after the useful stack has gone. Fail here, where
            // the caller is still on it.
            throw new ArgumentException(
                $"'{entry.EventType}' is not a known audit event type.", nameof(entry));
        }

        AuditEvent row = new()
        {
            PacketId = entry.PacketId,
            EventType = entry.EventType,
            DocumentTypeId = entry.DocumentTypeId,
            ShipmentDocumentId = entry.ShipmentDocumentId,
            EmailSendId = entry.EmailSendId,
            Result = entry.Result,
            Detail = Truncate(entry.Detail),
            OccurredOn = DateTime.UtcNow,
            ActedBy = string.IsNullOrWhiteSpace(entry.ActedBy) ? AuditActor.System : entry.ActedBy
        };

        context.AuditEvents.Add(row);

        return row;
    }

    public async Task<IReadOnlyList<AuditEvent>> ForPacketAsync(
        int packetId, CancellationToken ct = default)
    {
        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        return await context.AuditEvents
            .AsNoTracking()
            .Include(e => e.DocumentType)
            .Include(e => e.Document)
            .Where(e => e.PacketId == packetId)
            // Id breaks ties: several events written in one transaction share a
            // millisecond, and the order they were recorded is the order they happened.
            .OrderByDescending(e => e.OccurredOn)
            .ThenByDescending(e => e.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AuditEvent>> RecentAsync(
        int take = 200, CancellationToken ct = default)
    {
        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        return await context.AuditEvents
            .AsNoTracking()
            .Include(e => e.DocumentType)
            .Include(e => e.Packet)
            .OrderByDescending(e => e.OccurredOn)
            .ThenByDescending(e => e.Id)
            .Take(Math.Clamp(take, 1, 1000))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Detail is NVARCHAR(1000). A relay error can run longer, and losing the tail of a
    /// comment is better than losing the event to a truncation exception.
    /// </summary>
    private string? Truncate(string? detail)
    {
        if (detail is null || detail.Length <= 1000)
        {
            return detail;
        }

        logger.LogDebug("Audit detail truncated from {Length} characters.", detail.Length);

        return detail[..997] + "...";
    }
}
