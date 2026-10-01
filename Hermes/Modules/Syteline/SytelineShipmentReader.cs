using Microsoft.Extensions.Options;

namespace Hermes.Modules.Syteline;

/// <summary>One shipment event, with its customer resolved and its tracking numbers grouped.</summary>
public sealed record ShipmentEvent
{
    public required string SiteRef { get; init; }
    public required string OrderNumber { get; init; }
    public required DateOnly ShipDate { get; init; }

    /// <summary>Usable tracking numbers for this event. Empty is legitimate.</summary>
    public required IReadOnlyList<ShipmentPackage> Packages { get; init; }

    public string? CustNum { get; init; }
    public int? CustSeq { get; init; }
    public string? CustPo { get; init; }
    public string? OrderStatus { get; init; }

    /// <summary>The ship-to's name, from the customer address record.</summary>
    public string? ShipToName { get; init; }

    /// <summary>
    /// The ship-to address as it should be read, one line per line.
    /// </summary>
    /// <remarks>
    /// Formatted rather than held as separate fields. Hermes never posts to this address
    /// or reasons about its parts - it identifies which of a customer's sites a shipment
    /// went to, for someone reading the packet. Storing the rendered block keeps the
    /// snapshot honest about what it is.
    /// </remarks>
    public string? ShipToAddress { get; init; }

    /// <summary>True when the order could not be resolved, so requirements cannot be determined.</summary>
    public bool CustomerUnresolved => CustNum is null;
}

/// <param name="ShipmentNumber">
/// The shipment sequence this package went out under, from Syteline's st_num. Null when
/// the ERP row did not carry one.
/// </param>
public sealed record ShipmentPackage(
    string TrackingNumber, string? ShipCode, DateOnly? ShipDate, int? ShipmentNumber = null);

public interface ISytelineShipmentReader
{
    /// <summary>
    /// Finds shipment events carrying this tracking number. Returns more than one when a
    /// consolidated shipment covers several orders — the caller must let the user choose
    /// rather than picking one.
    /// </summary>
    Task<IReadOnlyList<ShipmentEvent>> FindByTrackingNumberAsync(string trackingNumber, CancellationToken ct = default);

    /// <summary>
    /// Finds every shipment event for an order. An order commonly ships several times, so
    /// this usually returns more than one — that is the partial-shipment case.
    /// </summary>
    Task<IReadOnlyList<ShipmentEvent>> FindByOrderNumberAsync(string orderNumber, CancellationToken ct = default);
}

public sealed class SytelineShipmentReader(
    ISytelineIdoClient client,
    IOptions<SytelineOptions> options,
    ILogger<SytelineShipmentReader> logger) : ISytelineShipmentReader
{
    private const int RowCap = 500;
    private readonly SytelineOptions _options = options.Value;

    public async Task<IReadOnlyList<ShipmentEvent>> FindByTrackingNumberAsync(
        string trackingNumber, CancellationToken ct = default)
    {
        if (!ShipmentHeaderRow.IsUsableTrackingNumber(trackingNumber))
        {
            // Searching for "N/A" or "COL" would match thousands of unrelated shipments.
            logger.LogDebug("Rejected an unusable tracking number as a search term.");
            return [];
        }

        // First pass identifies which shipment events carry this tracking number.
        IReadOnlyList<ShipmentEvent> matched = await FindAsync(
            IdoFilter.Eq("tracking_number", trackingNumber.Trim()), ct).ConfigureAwait(false);

        if (matched.Count == 0)
        {
            return [];
        }

        // Second pass widens each event to all of its packages. Filtering on one
        // tracking number returns only that row, so a same-day multi-package shipment
        // would otherwise record just the number the technician happened to type and
        // silently lose its siblings.
        List<ShipmentEvent> complete = [];

        foreach (IGrouping<string, ShipmentEvent> bySite in matched.GroupBy(m => m.SiteRef))
        {
            string[] orders = bySite.Select(m => m.OrderNumber).Distinct().ToArray();

            IReadOnlyList<ShipmentEvent> allForOrders = await FindAsync(
                IdoFilter.And(
                    IdoFilter.Eq("site_ref", bySite.Key),
                    IdoFilter.In("order_number", orders)),
                ct).ConfigureAwait(false);

            // Keep only the events that actually matched, not every shipment of those
            // orders — a partial shipment months later is a different packet.
            HashSet<DateOnly> wanted = bySite.Select(m => m.ShipDate).ToHashSet();

            complete.AddRange(allForOrders.Where(e => wanted.Contains(e.ShipDate)));
        }

        return complete;
    }

    public Task<IReadOnlyList<ShipmentEvent>> FindByOrderNumberAsync(
        string orderNumber, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(orderNumber))
        {
            return Task.FromResult<IReadOnlyList<ShipmentEvent>>([]);
        }

        // Case-insensitive: the same order appears in Syteline as both MS14157580 and
        // ms14157580, sometimes within one order's own set of shipments.
        return FindAsync(IdoFilter.EqNoCase("order_number", orderNumber.Trim()), ct);
    }

    private async Task<IReadOnlyList<ShipmentEvent>> FindAsync(string matchClause, CancellationToken ct)
    {
        string filter = IdoFilter.And(
            matchClause,
            IdoFilter.In("ref_type", _options.RefTypeList()),          // customer shipments only
            IdoFilter.NotIn("ship_code", _options.ExcludedShipCodeList())); // exclude customer collects

        IdoCollection<ShipmentHeaderRow> rows = await client.LoadAsync<ShipmentHeaderRow>(
            _options.Idos.ShipmentHeader,
            new IdoLoadRequest
            {
                Properties = ShipmentHeaderRow.Properties,
                Filter = filter,
                OrderBy = "ship_date DESC",
                RecordCap = RowCap
            },
            ct).ConfigureAwait(false);

        // Never drop rows silently: an unreadable ship_date once cost a whole lookup,
        // which looked identical to "shipment not found".
        List<ShipmentHeaderRow> unusable = rows.Items
            .Where(r => r.SiteRef is null || r.OrderNumber is null || r.ShipDate is null)
            .ToList();

        if (unusable.Count > 0)
        {
            logger.LogWarning(
                "Discarded {Count} shipment row(s) missing a site, order or parseable ship date. First raw ship_date: '{ShipDate}'.",
                unusable.Count, unusable[0].ShipDateRaw ?? "(null)");
        }

        // Group to the packet grain: one order shipping on one date. Time of day is
        // discarded on purpose, which is what merges same-day packages into one event.
        var groups = rows.Items
            .Where(r => r.SiteRef is not null && r.OrderNumber is not null && r.ShipDate is not null)
            .GroupBy(r => (
                Site: r.SiteRef!.Trim(),
                Order: r.OrderNumber!.Trim().ToUpperInvariant(),
                Date: r.ShipDate!.Value))
            .ToList();

        if (groups.Count == 0)
        {
            return [];
        }

        Dictionary<(string Site, string Order), CustomerOrderRow> orders =
            await LoadOrdersAsync(groups.Select(g => (g.Key.Site, g.Key.Order)).Distinct().ToList(), ct)
                .ConfigureAwait(false);

        // Addresses for the ship-tos those orders resolved to. A second round trip, but
        // only for customers actually involved, and it is what turns "9033502 / 1" into
        // somewhere a person recognises.
        Dictionary<(string Cust, int Seq), CustomerAddressRow> addresses =
            await LoadAddressesAsync(
                orders.Values
                    .Where(o => o.CustNum is not null && o.CustSeq is not null)
                    .Select(o => (o.CustNum!, o.CustSeq!.Value))
                    .Distinct()
                    .ToList(),
                ct).ConfigureAwait(false);

        List<ShipmentEvent> events = [];
        foreach (var group in groups)
        {
            orders.TryGetValue((group.Key.Site, group.Key.Order), out CustomerOrderRow? order);

            CustomerAddressRow? address = order?.CustNum is not null && order.CustSeq is not null
                ? addresses.GetValueOrDefault((order.CustNum, order.CustSeq.Value))
                : null;

            events.Add(new ShipmentEvent
            {
                ShipToName = address?.Name?.Trim(),
                ShipToAddress = FormatAddress(address),
                SiteRef = group.Key.Site,
                // Preserve the ERP's casing for display; matching is case-insensitive.
                OrderNumber = group.First().OrderNumber!.Trim(),
                ShipDate = group.Key.Date,
                Packages = group
                    .Where(r => r.HasUsableTrackingNumber)
                    .Select(r => new ShipmentPackage(
                        r.TrackingNumber!.Trim(), r.ShipCode?.Trim(), r.ShipDate, r.ShipmentNumber))
                    .DistinctBy(p => p.TrackingNumber)
                    .ToList(),
                CustNum = order?.CustNum,
                CustSeq = order?.CustSeq,
                CustPo = order?.CustPo?.Trim(),
                OrderStatus = order?.Stat?.Trim()
            });
        }

        foreach (ShipmentEvent unresolved in events.Where(e => e.CustomerUnresolved))
        {
            // Surfaced as an actionable condition rather than swallowed: without a
            // customer there are no document requirements and no recipients.
            logger.LogWarning(
                "Shipment {Site}/{Order} on {Date} did not resolve to a customer order.",
                unresolved.SiteRef, unresolved.OrderNumber, unresolved.ShipDate);
        }

        return events;
    }

    private async Task<Dictionary<(string, string), CustomerOrderRow>> LoadOrdersAsync(
        IReadOnlyList<(string Site, string Order)> keys, CancellationToken ct)
    {
        Dictionary<(string, string), CustomerOrderRow> result = [];

        // One call per site, matching every order number for that site. Keeps the number
        // of round trips to the number of sites involved, which is nearly always one.
        foreach (IGrouping<string, (string Site, string Order)> bySite in keys.GroupBy(k => k.Site))
        {
            string[] orderNumbers = bySite.Select(k => k.Order).Distinct().ToArray();

            // No UPPER() here: Mongoose rejects functions in a filter, and the
            // server-side collation is case-insensitive, so these uppercased order
            // numbers still match rows stored in lower case.
            string filter = IdoFilter.And(
                IdoFilter.Eq("SiteRef", bySite.Key),
                IdoFilter.In("CoNum", orderNumbers));

            IdoCollection<CustomerOrderRow> orders = await client.LoadAsync<CustomerOrderRow>(
                _options.Idos.CustomerOrder,
                new IdoLoadRequest
                {
                    Properties = CustomerOrderRow.Properties,
                    Filter = filter,
                    RecordCap = RowCap
                },
                ct).ConfigureAwait(false);

            foreach (CustomerOrderRow order in orders.Items)
            {
                if (order.SiteRef is null || order.CoNum is null)
                {
                    continue;
                }

                result[(order.SiteRef.Trim(), order.CoNum.Trim().ToUpperInvariant())] = order;
            }
        }

        return result;
    }

    /// <summary>
    /// Ship-to addresses for the customers an order set resolved to.
    /// </summary>
    /// <remarks>
    /// One call per customer number, filtered to the ship-to sequences wanted. A missing
    /// address is not an error: the packet still works, it just shows a number instead of
    /// a place, and the shipment must not fail to open over it.
    /// </remarks>
    private async Task<Dictionary<(string, int), CustomerAddressRow>> LoadAddressesAsync(
        IReadOnlyList<(string Cust, int Seq)> keys, CancellationToken ct)
    {
        Dictionary<(string, int), CustomerAddressRow> result = [];

        if (keys.Count == 0)
        {
            return result;
        }

        foreach (IGrouping<string, (string Cust, int Seq)> byCustomer in keys.GroupBy(k => k.Cust))
        {
            string filter = IdoFilter.And(
                IdoFilter.Eq("CustNum", PadCustomerNumber(byCustomer.Key)),
                IdoFilter.In("CustSeq", byCustomer.Select(k => k.Seq.ToString()).Distinct().ToArray()));

            try
            {
                IdoCollection<CustomerAddressRow> rows = await client
                    .LoadAsync<CustomerAddressRow>(
                        _options.Idos.CustomerAddress,
                        new IdoLoadRequest
                        {
                            Properties = CustomerAddressRow.Properties,
                            Filter = filter,
                            RecordCap = RowCap
                        },
                        ct).ConfigureAwait(false);

                foreach (CustomerAddressRow row in rows.Items)
                {
                    if (row.CustNum is not null && row.CustSeq is not null)
                    {
                        result[(row.CustNum, row.CustSeq.Value)] = row;
                    }
                }
            }
            catch (SytelineIdoException ex)
            {
                // Deliberately swallowed. The address is decoration on a screen; losing
                // it must not stop a technician opening a shipment and attaching
                // paperwork to it.
                logger.LogWarning(ex,
                    "Could not read ship-to addresses for customer {CustNum}; continuing without them.",
                    byCustomer.Key);
            }
        }

        return result;
    }

    /// <summary>
    /// Syteline holds a customer number RIGHT-ALIGNED in a seven-character field.
    /// </summary>
    /// <remarks>
    /// <para>
    /// So customer 147814 is stored as " 147814", and an exact-match filter on "147814"
    /// returns nothing at all - not an error, just silence. Seven-digit numbers such as
    /// 9033502 need no padding, which is why this only shows up for some customers and
    /// looked at first like missing address data.
    /// </para>
    /// <para>
    /// Everywhere else in Hermes the number is used trimmed: it arrives trimmed from the
    /// order IDO and customer configuration is keyed on the trimmed form. Padding is
    /// needed only when filtering Syteline BY the number, which nothing did until the
    /// address lookup.
    /// </para>
    /// </remarks>
    private static string PadCustomerNumber(string custNum) =>
        custNum.Trim().PadLeft(CustomerNumberWidth);

    /// <summary>The width of Syteline's cust_num column. See <see cref="PadCustomerNumber"/>.</summary>
    private const int CustomerNumberWidth = 7;

    /// <summary>
    /// Renders an address the way it would be read, dropping the lines Syteline leaves
    /// blank - most records use two of the four address lines.
    /// </summary>
    private static string? FormatAddress(CustomerAddressRow? address)
    {
        if (address is null)
        {
            return null;
        }

        List<string> lines = new[] { address.Addr1, address.Addr2, address.Addr3, address.Addr4 }
            .Select(l => l?.Trim())
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => l!)
            .ToList();

        // City, state and postcode belong on one line, however many of them are present.
        string town = string.Join(" ", new[] { address.City?.Trim(), address.State?.Trim(), address.Zip?.Trim() }
            .Where(p => !string.IsNullOrWhiteSpace(p)));

        if (town.Length > 0)
        {
            lines.Add(town);
        }

        if (!string.IsNullOrWhiteSpace(address.Country))
        {
            lines.Add(address.Country.Trim());
        }

        return lines.Count == 0 ? null : string.Join("\n", lines);
    }
}
