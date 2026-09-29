using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Syteline;

namespace Hermes.Modules.Services;

public interface IPacketService
{
    /// <summary>
    /// Returns the packet for this shipment event, creating it if this is the first time
    /// anyone has opened it. Tracking numbers are reconciled on every call.
    /// </summary>
    Task<ShipmentPacket> OpenAsync(ShipmentEvent shipment, string user, CancellationToken ct = default);

    Task<ShipmentPacket?> FindAsync(int packetId, CancellationToken ct = default);
}

/// <summary>
/// Creates and opens shipment packets.
/// </summary>
/// <remarks>
/// Takes <see cref="IDbContextFactory{TContext}"/> rather than a scoped
/// <see cref="HermesContext"/>. In Blazor Server a scoped context lives as long as the
/// circuit, and two overlapping component operations on one context throw; a
/// short-lived context per unit of work avoids that entirely.
/// </remarks>
public sealed class PacketService(
    IDbContextFactory<HermesContext> contextFactory,
    IPacketStatusService statuses,
    IAuditService audit,
    ILogger<PacketService> logger) : IPacketService
{
    public async Task<ShipmentPacket> OpenAsync(
        ShipmentEvent shipment, string user, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(shipment);

        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        ShipmentPacket? packet = await FindByEventAsync(context, shipment, ct).ConfigureAwait(false);

        if (packet is null)
        {
            ShipmentPacket created = Create(shipment, user);
            context.ShipmentPackets.Add(created);

            // Same unit of work as the insert, so if the race below is lost the event
            // rolls back with it. The packet is assigned by navigation because its key
            // does not exist until SaveChanges; EF fills in PacketId from that.
            audit.Record(context, new AuditEntry
            {
                EventType = AuditEventType.TransactionCreated,
                ActedBy = user,
                Result = AuditResult.Success,
                Detail = $"{shipment.SiteRef}/{shipment.OrderNumber} shipped "
                       + $"{shipment.ShipDate:yyyy-MM-dd}"
            }).Packet = created;

            try
            {
                await context.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            catch (DbUpdateException ex)
            {
                // Two technicians can open the same shipment at the same moment. The
                // unique index on (SiteRef, OrderNumber, ShipDate) is what makes that
                // safe: treat the violation as "someone else got there first" and read
                // their row rather than surfacing an error.
                logger.LogInformation(ex,
                    "Packet for {Site}/{Order} on {ShipDate} already existed; reloading.",
                    shipment.SiteRef, shipment.OrderNumber, shipment.ShipDate);

                context.ChangeTracker.Clear();
            }

            packet = await FindByEventAsync(context, shipment, ct).ConfigureAwait(false)
                     ?? throw new InvalidOperationException(
                         $"Packet for {shipment.SiteRef}/{shipment.OrderNumber} on " +
                         $"{shipment.ShipDate:yyyy-MM-dd} could not be created or read back.");

            logger.LogInformation(
                "Opened packet {PacketId} for {Site}/{Order} on {ShipDate}.",
                packet.Id, packet.SiteRef, packet.OrderNumber, packet.ShipDate);
        }

        await SyncTrackingNumbersAsync(context, packet, shipment, ct).ConfigureAwait(false);

        // SRS R8: requirements are determined when a shipment is opened or refreshed.
        // Doing it here is also what corrects a status that drifted because customer
        // configuration changed while the packet sat untouched.
        // Attributed to the system, not to whoever opened the screen: a change found
        // here was caused by configuration moving underneath the packet, and the person
        // looking at it did nothing but reveal it.
        await statuses.RefreshAsync(context, packet, AuditActor.System, ct).ConfigureAwait(false);

        // Asking the change tracker rather than comparing the status. The refresh also
        // writes the completion counts, and those move without the status moving - a
        // packet going from 2 of 5 to 3 of 5 stays Yellow. Gating on the status alone
        // silently discarded the new counts.
        if (context.ChangeTracker.HasChanges())
        {
            await context.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        return packet;
    }

    public async Task<ShipmentPacket?> FindAsync(int packetId, CancellationToken ct = default)
    {
        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        return await context.ShipmentPackets
            .Include(p => p.TrackingNumbers)
            .FirstOrDefaultAsync(p => p.Id == packetId, ct)
            .ConfigureAwait(false);
    }

    private static Task<ShipmentPacket?> FindByEventAsync(
        HermesContext context, ShipmentEvent shipment, CancellationToken ct) =>
        context.ShipmentPackets
            .Include(p => p.TrackingNumbers)
            .FirstOrDefaultAsync(
                p => p.SiteRef == shipment.SiteRef
                     && p.OrderNumber == shipment.OrderNumber
                     && p.ShipDate == shipment.ShipDate,
                ct);

    private static ShipmentPacket Create(ShipmentEvent shipment, string user) => new()
    {
        // Upper-cased for the same reason customer configuration is: the packet's site
        // is matched against that configuration, and one stored form removes any chance
        // of the two drifting apart. Syteline returns upper case today, so this is a
        // guard rather than a correction.
        SiteRef = shipment.SiteRef.Trim().ToUpperInvariant(),

        OrderNumber = shipment.OrderNumber,
        ShipDate = shipment.ShipDate,

        // Snapshotted so the packet stays readable years later even if the ERP changes.
        // CustNum is empty only when the order did not resolve, which the UI surfaces as
        // an actionable condition rather than hiding.
        CustNumSnapshot = shipment.CustNum ?? string.Empty,
        CustSeqSnapshot = shipment.CustSeq ?? 0,
        CustNameSnapshot = shipment.ShipToName,
        ShipToAddressSnapshot = shipment.ShipToAddress,
        CustPoSnapshot = shipment.CustPo,
        OrderStatusSnapshot = shipment.OrderStatus,

        // Yellow, not Red: a brand-new packet has documents to collect, which is normal
        // work rather than an escalation. OpenAsync refreshes it immediately afterwards,
        // so a genuinely blocked packet turns Red before anyone sees it.
        DocumentStatus = EFModels.DocumentStatus.Yellow,
        TransmissionStatus = EFModels.TransmissionStatus.NotSent,

        CreatedOn = DateTime.UtcNow,
        CreatedBy = user
    };

    /// <summary>
    /// Adds tracking numbers Syteline now reports that the packet does not have yet.
    /// </summary>
    /// <remarks>
    /// Additive on purpose. A tracking number reaches Syteline an average of 5.8 hours
    /// after the shipment row is created, so one absent today may appear tomorrow. And
    /// nothing is ever removed: a number that was once on a packet is part of its history.
    /// </remarks>
    private async Task SyncTrackingNumbersAsync(
        HermesContext context, ShipmentPacket packet, ShipmentEvent shipment, CancellationToken ct)
    {
        Dictionary<string, PacketTrackingNumber> existing = packet.TrackingNumbers
            .GroupBy(t => t.TrackingNumber, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        List<PacketTrackingNumber> added = [];
        int filledIn = 0;

        foreach (ShipmentPackage package in shipment.Packages)
        {
            if (existing.TryGetValue(package.TrackingNumber, out PacketTrackingNumber? already))
            {
                // Fill in a shipment number the row never had. Rows written before v1.10
                // have none, and this is the only moment Syteline is being read - not
                // rewriting history, just recording a fact about the package that Hermes
                // was not storing when the row was created.
                if (already.ShipmentNumber is null && package.ShipmentNumber is int number)
                {
                    already.ShipmentNumber = number;
                    filledIn++;
                }

                continue;
            }

            PacketTrackingNumber row = new()
            {
                // Assign the navigation, not just the key. EF then fixes up
                // packet.TrackingNumbers itself, exactly once - adding to that
                // collection here as well produced a phantom duplicate in memory while
                // the database (correctly) held a single row.
                Packet = packet,
                TrackingNumber = package.TrackingNumber,
                ShipCode = package.ShipCode,
                ShipDate = package.ShipDate,
                ShipmentNumber = package.ShipmentNumber,
                SyncedOn = DateTime.UtcNow
            };

            context.PacketTrackingNumbers.Add(row);
            added.Add(row);

            // Into the working set, so a duplicate tracking number later in the same
            // shipment is recognised rather than inserted twice.
            existing[package.TrackingNumber] = row;
        }

        // A fill-in with nothing added still has to be saved, and the early return below
        // is reached whenever Syteline reported no new numbers.
        if (added.Count == 0 && filledIn > 0)
        {
            await context.SaveChangesAsync(ct).ConfigureAwait(false);

            logger.LogInformation(
                "Recorded the shipment number on {Count} existing tracking number(s) for packet {PacketId}.",
                filledIn, packet.Id);
        }

        if (added.Count == 0)
        {
            return;
        }

        // The system, not the user: the numbers arrived from Syteline on their own
        // schedule - roughly 5.8 hours after the shipment row - and opening the packet
        // only revealed them.
        audit.Record(context, new AuditEntry
        {
            PacketId = packet.Id,
            EventType = AuditEventType.TrackingNumbersAdded,
            ActedBy = AuditActor.System,
            Result = AuditResult.Success,
            Detail = string.Join(", ", added.Select(t => t.TrackingNumber))
        });

        try
        {
            await context.SaveChangesAsync(ct).ConfigureAwait(false);

            logger.LogInformation(
                "Added {Count} tracking number(s) to packet {PacketId}.", added.Count, packet.Id);
        }
        catch (DbUpdateException ex)
        {
            // Lost a race on the unique (PacketId, TrackingNumber) index. Harmless: the
            // rows exist, they are just not the ones we inserted.
            logger.LogInformation(ex,
                "Tracking numbers for packet {PacketId} were added concurrently.", packet.Id);

            foreach (PacketTrackingNumber row in added)
            {
                context.Entry(row).State = EntityState.Detached;
                packet.TrackingNumbers.Remove(row);
            }

            // Detach the event too. The other transaction recorded its own, and keeping
            // this one would report the same numbers arriving twice.
            foreach (AuditEvent stale in context.ChangeTracker.Entries<AuditEvent>()
                         .Select(e => e.Entity).ToList())
            {
                context.Entry(stale).State = EntityState.Detached;
            }
        }
    }
}
