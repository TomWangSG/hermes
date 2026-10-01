namespace Hermes.Sync;

/// <summary>
/// Refreshes the local mirror of Syteline shipment events and their tracking numbers.
/// </summary>
/// <remarks>
/// The mirror exists because <c>tracking_number</c> is not indexed in Syteline and is not
/// unique, so it cannot be the lookup path on its own. The mirror is the fast path; the web
/// app falls through to a live IDO query when a tracking number is not found locally, which
/// covers the window before this worker has seen it.
/// </remarks>
public sealed class ShipmentMirrorWorker(
    ILogger<ShipmentMirrorWorker> logger,
    IConfiguration configuration) : BackgroundService
{
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        TimeSpan interval = configuration.GetValue<TimeSpan?>("Sync:Interval") ?? DefaultInterval;
        logger.LogInformation("Shipment mirror starting; interval {Interval}.", interval);

        using PeriodicTimer timer = new(interval);
        do
        {
            try
            {
                // TODO: load IND_st_hdr_msts changed since the last watermark, resolve the
                // customer via SLCos + SLCustAddrs, and upsert ShipmentPacket and
                // PacketTrackingNumber rows. Scope: ref_type IN ('S','o'), excluding
                // ship_code 'COL'. Placeholder pending the IDO client.
                logger.LogDebug("Shipment mirror tick.");
            }
            catch (Exception ex)
            {
                // A failed cycle must not stop the service; the next tick retries.
                logger.LogError(ex, "Shipment mirror cycle failed.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
