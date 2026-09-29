using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Services;
using Microsoft.EntityFrameworkCore;

namespace Hermes.Sync;

/// <summary>
/// Recalculates packets whose customer configuration changed underneath them.
/// </summary>
/// <remarks>
/// <para>
/// The configuration screens mark affected packets rather than recalculating them:
/// rebuilding a checklist costs three queries, and a customer with several hundred open
/// packets would make the admin screen unusable and leave the work half-done on a
/// timeout. This is where the work actually happens.
/// </para>
/// <para>
/// Only open packets are ever marked - a sent packet's lifecycle has ended and its
/// status is frozen - so the backlog stays small however long the application runs.
/// </para>
/// <para>
/// Recalculation goes through the ordinary <see cref="IPacketStatusService"/>, so every
/// transition is audited exactly as a user-triggered one is, attributed to the system.
/// </para>
/// </remarks>
public sealed class PacketStatusSweeper(
    IDbContextFactory<HermesContext> contextFactory,
    IPacketStatusService statuses,
    ILogger<PacketStatusSweeper> logger,
    IConfiguration configuration) : BackgroundService
{
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How many packets one cycle recalculates. Bounded so a bulk import cannot produce
    /// a single cycle that runs for minutes and holds connections the whole time; the
    /// remainder is picked up on the next tick, oldest mark first.
    /// </summary>
    private const int BatchSize = 200;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        TimeSpan interval =
            configuration.GetValue<TimeSpan?>("Sync:StatusSweepInterval") ?? DefaultInterval;

        logger.LogInformation("Packet status sweeper starting; interval {Interval}.", interval);

        using PeriodicTimer timer = new(interval);
        do
        {
            try
            {
                int swept = await SweepAsync(stoppingToken).ConfigureAwait(false);

                if (swept > 0)
                {
                    logger.LogInformation("Recalculated {Count} packet(s).", swept);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // A failed cycle must not stop the service. The marks are still set, so
                // the next tick retries the same packets.
                logger.LogError(ex, "Packet status sweep failed.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    internal async Task<int> SweepAsync(CancellationToken ct)
    {
        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        // Oldest mark first, so a customer whose configuration is edited repeatedly
        // cannot starve packets marked earlier.
        List<ShipmentPacket> stale = await context.ShipmentPackets
            .Where(p => p.StatusStaleOn != null)
            .OrderBy(p => p.StatusStaleOn)
            .ThenBy(p => p.Id)
            .Take(BatchSize)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (stale.Count == 0)
        {
            return 0;
        }

        foreach (ShipmentPacket packet in stale)
        {
            // Attributed to the system: nobody asked for this packet to change, the
            // configuration moved underneath it.
            await statuses.RefreshAsync(context, packet, AuditActor.System, ct).ConfigureAwait(false);

            // Cleared whether or not anything changed. The mark means "check me", and it
            // has now been checked; leaving it set would sweep the same rows forever.
            packet.StatusStaleOn = null;
        }

        await context.SaveChangesAsync(ct).ConfigureAwait(false);

        return stale.Count;
    }
}
