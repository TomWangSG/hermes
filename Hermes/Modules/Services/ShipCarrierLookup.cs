using System.Collections.Concurrent;
using Hermes.EFContexts;
using Hermes.EFModels;

namespace Hermes.Modules.Services;

public interface IShipCarrierLookup
{
    /// <summary>
    /// What a ship-via code means - "FedEx Ground" for FDXG.
    /// </summary>
    /// <remarks>
    /// Falls back to the code itself when it is not known. A blank would be worse: the
    /// code is at least something a shipping technician recognises, and a missing row
    /// means Syteline has a code Hermes has not been told about rather than that the
    /// shipment has no carrier.
    /// </remarks>
    Task<string?> DescribeAsync(string? shipCode, CancellationToken ct = default);
}

/// <summary>
/// Reads the Hermes-side copy of Syteline's ship codes, cached for the process.
/// </summary>
/// <remarks>
/// <para>
/// Cached because it is read once per tracking number on every packet screen and the
/// table changes perhaps twice a year. The cache is never invalidated - a code added
/// while the application is running appears after the next restart, which for a table
/// seeded from an ERP list is an acceptable trade for not querying it thousands of
/// times a day.
/// </para>
/// <para>
/// Registered as a singleton so the cache is shared. It therefore resolves its own
/// context factory rather than holding a context.
/// </para>
/// </remarks>
public sealed class ShipCarrierLookup(
    IDbContextFactory<HermesContext> contextFactory,
    ILogger<ShipCarrierLookup> logger) : IShipCarrierLookup
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ConcurrentDictionary<string, string>? _byCode;

    public async Task<string?> DescribeAsync(string? shipCode, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(shipCode))
        {
            return null;
        }

        string code = shipCode.Trim();

        ConcurrentDictionary<string, string> map = await LoadAsync(ct).ConfigureAwait(false);

        return map.TryGetValue(code, out string? description) ? description : code;
    }

    private async Task<ConcurrentDictionary<string, string>> LoadAsync(CancellationToken ct)
    {
        if (_byCode is not null)
        {
            return _byCode;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            // Re-checked inside the gate: several circuits can arrive at once on a cold
            // start, and only the first should query.
            if (_byCode is not null)
            {
                return _byCode;
            }

            await using HermesContext context =
                await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

            List<ShipCarrier> rows = await context.ShipCarriers
                .AsNoTracking()
                .Where(c => c.IsActive)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            _byCode = new ConcurrentDictionary<string, string>(
                rows.ToDictionary(c => c.ShipCode.Trim(), c => c.Description),
                StringComparer.OrdinalIgnoreCase);

            logger.LogInformation("Loaded {Count} ship code(s).", _byCode.Count);

            return _byCode;
        }
        catch (Exception ex)
        {
            // An empty map degrades to showing the raw code, which is what happened
            // before this existed. It must not stop a packet opening.
            logger.LogError(ex, "Could not load ship codes; carriers will show as codes.");

            _byCode = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            return _byCode;
        }
        finally
        {
            _gate.Release();
        }
    }
}
