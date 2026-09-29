using Hermes.EFContexts;
using Hermes.EFModels;

namespace Hermes.Modules.Services;

public interface IPacketStatusInvalidator
{
    /// <summary>
    /// Marks every open packet for these customers as needing its status recalculated,
    /// and returns how many were marked.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A mark rather than a recalculation. Rebuilding a checklist costs three queries,
    /// and a customer with several hundred open packets would make the configuration
    /// screen unusable and leave the work half-done if it timed out. Hermes.Sync picks
    /// the marked packets up and recalculates them properly.
    /// </para>
    /// <para>
    /// Marked by CUSTOMER, not by the exact scope that changed. Requirements resolve by
    /// precedence - the most specific configured scope wins outright - so working out
    /// which packets a change really affects means re-resolving each one's scope, which
    /// is the expensive thing being avoided. Marking the customer's open packets is a
    /// superset: some are recalculated and found unchanged, which costs a sweep and
    /// nothing else.
    /// </para>
    /// </remarks>
    Task<int> InvalidateCustomersAsync(
        IReadOnlyCollection<string> custNums, CancellationToken ct = default);

    /// <summary>Convenience for the single-customer case, which is most of them.</summary>
    Task<int> InvalidateCustomerAsync(string custNum, CancellationToken ct = default);
}

public sealed class PacketStatusInvalidator(
    IDbContextFactory<HermesContext> contextFactory,
    ILogger<PacketStatusInvalidator> logger) : IPacketStatusInvalidator
{
    public Task<int> InvalidateCustomerAsync(string custNum, CancellationToken ct = default) =>
        InvalidateCustomersAsync([custNum], ct);

    public async Task<int> InvalidateCustomersAsync(
        IReadOnlyCollection<string> custNums, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(custNums);

        string[] wanted = custNums
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (wanted.Length == 0)
        {
            return 0;
        }

        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        DateTime now = DateTime.UtcNow;

        // Loaded and saved rather than an ExecuteUpdate. The expensive thing being
        // avoided is building a CHECKLIST per packet - three queries each - not reading
        // a few hundred narrow rows, and ExecuteUpdate is unsupported by the in-memory
        // provider the tests run on, which would leave this path unverified.
        //
        // Sent packets are excluded: their lifecycle has ended, see
        // PacketStatusService.RefreshAsync. An already-marked packet keeps its original
        // mark, so it cannot starve behind a customer whose configuration is edited
        // repeatedly - the sweeper takes the oldest first.
        List<ShipmentPacket> affected = await context.ShipmentPackets
            .Where(p => wanted.Contains(p.CustNumSnapshot)
                        && p.TransmissionStatus != TransmissionStatus.Sent
                        && p.StatusStaleOn == null)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (ShipmentPacket packet in affected)
        {
            packet.StatusStaleOn = now;
        }

        int marked = affected.Count;

        if (marked > 0)
        {
            await context.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        if (marked > 0)
        {
            logger.LogInformation(
                "Marked {Count} open packet(s) for recalculation after a configuration change to {Customers}.",
                marked, string.Join(", ", wanted));
        }

        return marked;
    }
}
