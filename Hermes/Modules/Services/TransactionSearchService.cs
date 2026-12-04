using System.Data.Common;
using Dapper;
using Hermes.EFContexts;
using Hermes.EFModels;

namespace Hermes.Modules.Services;

/// <summary>
/// What to search for. Every property is optional; those left null are not applied.
/// </summary>
/// <remarks>
/// One record rather than a long parameter list because the screen binds to it directly
/// and the dashboard will reuse it. Shipment Number, listed in SRS R13, is absent: it is
/// not captured from Syteline yet.
/// </remarks>
public sealed record TransactionSearchCriteria
{
    /// <summary>The packet identity, as shown on screen.</summary>
    public int? HermesNumber { get; init; }

    public string? CustNum { get; init; }
    public string? CustomerName { get; init; }
    public int? CustSeq { get; init; }
    public string? OrderNumber { get; init; }
    public string? SiteRef { get; init; }
    public string? TrackingNumber { get; init; }

    /// <summary>Inclusive. Either end may be given on its own.</summary>
    public DateOnly? ShipDateFrom { get; init; }
    public DateOnly? ShipDateTo { get; init; }

    /// <summary>Packets holding a live document of this type.</summary>
    public int? DocumentTypeId { get; init; }

    public string? DocumentStatus { get; init; }
    public string? TransmissionStatus { get; init; }

    public bool IsEmpty =>
        HermesNumber is null
        && string.IsNullOrWhiteSpace(CustNum)
        && string.IsNullOrWhiteSpace(CustomerName)
        && CustSeq is null
        && string.IsNullOrWhiteSpace(OrderNumber)
        && string.IsNullOrWhiteSpace(SiteRef)
        && string.IsNullOrWhiteSpace(TrackingNumber)
        && ShipDateFrom is null
        && ShipDateTo is null
        && DocumentTypeId is null
        && string.IsNullOrWhiteSpace(DocumentStatus)
        && string.IsNullOrWhiteSpace(TransmissionStatus);
}

/// <summary>One row of the results grid.</summary>
public sealed record TransactionSearchRow
{
    public required int PacketId { get; init; }
    public required string SiteRef { get; init; }
    public required string OrderNumber { get; init; }
    public required DateOnly ShipDate { get; init; }
    public required string CustNum { get; init; }
    public required int CustSeq { get; init; }
    public string? CustomerName { get; init; }
    public string? CustPo { get; init; }
    public required string DocumentStatus { get; init; }
    public required string TransmissionStatus { get; init; }
    public required DateTime CreatedOn { get; init; }
    public DateTime? ModifiedOn { get; init; }

    /// <summary>Every tracking number on the packet, for the grid.</summary>
    public required IReadOnlyList<string> TrackingNumbers { get; init; }

    /// <summary>Required document types satisfied, and how many there are.</summary>
    public required int SuppliedDocumentCount { get; init; }

    public required int RequiredDocumentCount { get; init; }

    /// <summary>The SRS's "3 of 5".</summary>
    public string Completion => $"{SuppliedDocumentCount} of {RequiredDocumentCount}";

    public DateTime LastActivity => ModifiedOn ?? CreatedOn;
}

/// <summary>
/// The dashboard KPIs for one set of criteria.
/// </summary>
/// <remarks>
/// <para>
/// The document counts partition the whole set, and so do the transmission counts, so
/// each trio and each quartet sums to <see cref="Total"/>. That is worth preserving: a
/// dashboard whose numbers do not add up is one nobody trusts.
/// </para>
/// <para>
/// <see cref="PartlySent"/> is not in the SRS, which lists three transmission figures.
/// It exists because a send produces one message per recipient group and some can
/// succeed while others fail. Folding it into Failed would hide paperwork the customer
/// already holds; folding it into Sent would hide a recipient who got nothing.
/// </para>
/// </remarks>
public sealed record TransactionSummary
{
    public required int Total { get; init; }

    public required int Complete { get; init; }
    public required int Collecting { get; init; }
    public required int Blocked { get; init; }

    public required int Sent { get; init; }
    public required int NotSent { get; init; }
    public required int PartlySent { get; init; }
    public required int Failed { get; init; }

    /// <summary>
    /// Complete and still unsent - the queue of work that is finished but has not left
    /// the building. Not a partition; it overlaps Complete and NotSent.
    /// </summary>
    public required int ReadyToSend { get; init; }
}

public sealed record TransactionSearchResult
{
    public required IReadOnlyList<TransactionSearchRow> Rows { get; init; }

    /// <summary>Total matches before the cap, so the screen can say what it is hiding.</summary>
    public required int TotalMatches { get; init; }

    public bool WasCapped => TotalMatches > Rows.Count;
}

public interface ITransactionSearchService
{
    Task<TransactionSearchResult> SearchAsync(
        TransactionSearchCriteria criteria, int take = 200, CancellationToken ct = default);

    /// <summary>
    /// Counts for the same criteria the grid is showing, so the KPIs and the rows can
    /// never describe different populations.
    /// </summary>
    Task<TransactionSummary> SummariseAsync(
        TransactionSearchCriteria criteria, CancellationToken ct = default);

    // The three below cascade: site narrows the customers, and site and customer together
    // narrow the tracking numbers. Each is scoped by what is already chosen rather than
    // listing everything, because the whole point of picking a site is not to then scroll
    // past customers who never ship from it.
    //
    // Each also ignores its own criterion. Asking for customers while a customer is
    // already selected has to return the others too, or the filter would narrow to the
    // current choice and the user could never change it.

    /// <summary>
    /// Every site that has a packet. Returned whole rather than searched: sites are a
    /// handful of fixed values, so a list to open and read beats anything typed exactly.
    /// </summary>
    Task<IReadOnlyList<string>> SitesAsync(CancellationToken ct = default);

    /// <summary>
    /// Customers with a packet at <paramref name="siteRef"/> (or anywhere, when it is
    /// null), matching <paramref name="search"/>, capped.
    /// </summary>
    /// <remarks>
    /// Searched rather than listed whole, which is the difference between this and
    /// <see cref="SitesAsync"/>. A deployed environment holds thousands of customers; a
    /// dropdown of them is a list nobody finds anything in. The cap keeps the control
    /// responsive when someone opens it before typing.
    /// </remarks>
    Task<IReadOnlyList<CustomerOption>> CustomersAsync(
        string? siteRef, string? search, int take = 50, CancellationToken ct = default);

    /// <summary>
    /// Ship-tos for a customer. Returned whole, like sites: a customer has a handful.
    /// </summary>
    Task<IReadOnlyList<ShipToOption>> ShipTosAsync(
        string? siteRef, string? custNum, CancellationToken ct = default);

    /// <summary>
    /// Order numbers on packets matching the scope above, matching
    /// <paramref name="search"/>, capped.
    /// </summary>
    Task<IReadOnlyList<string>> OrdersAsync(
        string? siteRef, string? custNum, int? custSeq, string? search, int take = 50,
        CancellationToken ct = default);

    /// <summary>
    /// Tracking numbers on packets matching the scope above, matching
    /// <paramref name="search"/>, capped.
    /// </summary>
    /// <remarks>
    /// Suggestions, not a closed list. A technician reads the number off a label, so the
    /// control must still accept a value absent from it - a tracking number reaches
    /// Syteline hours after the shipment row exists, and refusing one because it is not
    /// yet mirrored would block the thing the screen is for.
    /// </remarks>
    Task<IReadOnlyList<string>> TrackingNumbersAsync(
        string? siteRef, string? custNum, int? custSeq, string? orderNumber, string? search,
        int take = 50, CancellationToken ct = default);
}

/// <summary>A ship-to as the filter shows it.</summary>
public sealed record ShipToOption(int CustSeq, string? Address)
{
    /// <summary>
    /// The sequence alone when there is no address. Most packets carry none - the address
    /// snapshot arrived later than the packets did - and a label reading "4 - " looks
    /// broken where "4" merely looks terse.
    /// </summary>
    public string Display
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Address))
            {
                return CustSeq.ToString();
            }

            // First line only. The snapshot is a full multi-line postal address and the
            // whole of it would not fit, let alone read, inside a select.
            string first = Address
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault() ?? string.Empty;

            return string.IsNullOrWhiteSpace(first) ? CustSeq.ToString() : $"{CustSeq} - {first}";
        }
    }
}

/// <summary>A customer as the filter shows it: the number is the key, the name is why a
/// human recognises it.</summary>
public sealed record CustomerOption(string CustNum, string? CustomerName)
{
    public string Display => string.IsNullOrWhiteSpace(CustomerName)
        ? CustNum
        : $"{CustNum} - {CustomerName}";
}

/// <summary>
/// Searches Hermes transactions. Reads only Hermes - no Syteline call is made, so a
/// result opens instantly and a shipment stays findable even when Syteline is down.
/// </summary>
public sealed class TransactionSearchService(
    IDbContextFactory<HermesContext> contextFactory,
    ILogger<TransactionSearchService> logger) : ITransactionSearchService
{
    public async Task<TransactionSearchResult> SearchAsync(
        TransactionSearchCriteria criteria, int take = 200, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(criteria);

        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        IQueryable<ShipmentPacket> query = Filter(context, criteria);

        int total = await query.CountAsync(ct).ConfigureAwait(false);

        List<TransactionSearchRow> rows = await query
            // Most recently touched first. A technician searching is nearly always
            // looking for something they or a colleague worked on today.
            .OrderByDescending(p => p.ModifiedOn ?? p.CreatedOn)
            .ThenByDescending(p => p.Id)
            .Take(Math.Clamp(take, 1, 1000))
            .Select(p => new TransactionSearchRow
            {
                PacketId = p.Id,
                SiteRef = p.SiteRef,
                OrderNumber = p.OrderNumber,
                ShipDate = p.ShipDate,
                CustNum = p.CustNumSnapshot,
                CustSeq = p.CustSeqSnapshot,
                CustomerName = p.CustNameSnapshot,
                CustPo = p.CustPoSnapshot,
                DocumentStatus = p.DocumentStatus,
                TransmissionStatus = p.TransmissionStatus,
                CreatedOn = p.CreatedOn,
                ModifiedOn = p.ModifiedOn,
                TrackingNumbers = p.TrackingNumbers.Select(t => t.TrackingNumber).ToList(),
                SuppliedDocumentCount = p.SuppliedDocumentCount,
                RequiredDocumentCount = p.RequiredDocumentCount
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        logger.LogInformation(
            "Transaction search matched {Total} packet(s), returned {Returned}.", total, rows.Count);

        return new TransactionSearchResult { Rows = rows, TotalMatches = total };
    }

    public async Task<TransactionSummary> SummariseAsync(
        TransactionSearchCriteria criteria, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(criteria);

        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        IQueryable<ShipmentPacket> query = Filter(context, criteria);

        // One round trip rather than eight. Every figure comes from the same scan, so
        // they cannot disagree with each other the way separate counts could if a packet
        // changed between them.
        var counted = await query
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Total = g.Count(),
                Complete = g.Count(p => p.DocumentStatus == DocumentStatus.Green),
                Collecting = g.Count(p => p.DocumentStatus == DocumentStatus.Yellow),
                Blocked = g.Count(p => p.DocumentStatus == DocumentStatus.Red),
                Sent = g.Count(p => p.TransmissionStatus == TransmissionStatus.Sent),
                NotSent = g.Count(p => p.TransmissionStatus == TransmissionStatus.NotSent),
                PartlySent = g.Count(p => p.TransmissionStatus == TransmissionStatus.PartiallySent),
                Failed = g.Count(p => p.TransmissionStatus == TransmissionStatus.Failed),
                ReadyToSend = g.Count(p => p.DocumentStatus == DocumentStatus.Green
                                           && p.TransmissionStatus == TransmissionStatus.NotSent)
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        // GroupBy over an empty set yields no row at all, not a row of zeroes.
        return counted is null
            ? new TransactionSummary
              {
                  Total = 0, Complete = 0, Collecting = 0, Blocked = 0,
                  Sent = 0, NotSent = 0, PartlySent = 0, Failed = 0, ReadyToSend = 0
              }
            : new TransactionSummary
              {
                  Total = counted.Total,
                  Complete = counted.Complete,
                  Collecting = counted.Collecting,
                  Blocked = counted.Blocked,
                  Sent = counted.Sent,
                  NotSent = counted.NotSent,
                  PartlySent = counted.PartlySent,
                  Failed = counted.Failed,
                  ReadyToSend = counted.ReadyToSend
              };
    }

    // ---------------------------------------------------------------- filter lookups
    //
    // Dapper, not EF. These are read-only lookups feeding three filter controls - no
    // entities are tracked, nothing is written, and the shapes returned are not entities.
    // That is the house split: EF owns the write model, Dapper owns read surfaces.
    //
    // The connection comes off the DbContext rather than from a separate factory, so the
    // constructor is unchanged and these share the application's configured connection.
    // The consequence worth knowing: the EF in-memory provider has no connection, so these
    // three are the methods in this class that an in-memory test cannot exercise. They
    // need a real SQL Server.

    public async Task<IReadOnlyList<string>> SitesAsync(CancellationToken ct = default)
    {
        // Blanks excluded. These columns are NOT NULL but not non-empty, and a packet
        // mirrored before its key fields arrive leaves an empty string behind - which
        // renders as an unlabelled option that filters everything out when picked.
        const string sql = """
            SELECT DISTINCT SiteRef
            FROM   dbo.ShipmentPacket
            WHERE  NULLIF(LTRIM(RTRIM(SiteRef)), '') IS NOT NULL
            ORDER  BY SiteRef;
            """;

        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        DbConnection connection = context.Database.GetDbConnection();

        IEnumerable<string> sites = await connection
            .QueryAsync<string>(new CommandDefinition(sql, cancellationToken: ct))
            .ConfigureAwait(false);

        return sites.AsList();
    }

    public async Task<IReadOnlyList<CustomerOption>> CustomersAsync(
        string? siteRef, string? search, int take = 50, CancellationToken ct = default)
    {
        // Grouped on the number alone. The same customer can carry a different name
        // snapshot across packets - the snapshot records the name as it was that day - and
        // grouping on both would list one customer several times.
        //
        // Matching on number OR name: a dispatcher knows the customer by name, a
        // technician reads the number off the order.
        const string sql = """
            SELECT   TOP (@take)
                     CustNumSnapshot        AS CustNum,
                     MAX(CustNameSnapshot)  AS CustomerName
            FROM     dbo.ShipmentPacket
            WHERE    NULLIF(LTRIM(RTRIM(CustNumSnapshot)), '') IS NOT NULL
            AND      (@site IS NULL OR SiteRef = @site)
            AND      (@term IS NULL
                      OR CustNumSnapshot  LIKE '%' + @term + '%'
                      OR CustNameSnapshot LIKE '%' + @term + '%')
            GROUP BY CustNumSnapshot
            ORDER BY CustNumSnapshot;
            """;

        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        DbConnection connection = context.Database.GetDbConnection();

        IEnumerable<CustomerOption> customers = await connection
            .QueryAsync<CustomerOption>(new CommandDefinition(
                sql,
                new
                {
                    site = Trimmed(siteRef),
                    term = Trimmed(search),
                    take = Math.Clamp(take, 1, 500)
                },
                cancellationToken: ct))
            .ConfigureAwait(false);

        return customers.AsList();
    }

    public async Task<IReadOnlyList<ShipToOption>> ShipTosAsync(
        string? siteRef, string? custNum, CancellationToken ct = default)
    {
        // MAX on the address for the same reason the customer lookup uses it: the snapshot
        // records the address as it was that day, so one ship-to can carry several across
        // packets, and grouping on both would list it once per variant.
        const string sql = """
            SELECT   CustSeqSnapshot            AS CustSeq,
                     MAX(ShipToAddressSnapshot) AS Address
            FROM     dbo.ShipmentPacket
            WHERE    (@site IS NULL OR SiteRef = @site)
            AND      (@cust IS NULL OR CustNumSnapshot = @cust)
            GROUP BY CustSeqSnapshot
            ORDER BY CustSeqSnapshot;
            """;

        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        DbConnection connection = context.Database.GetDbConnection();

        IEnumerable<ShipToOption> shipTos = await connection
            .QueryAsync<ShipToOption>(new CommandDefinition(
                sql,
                new { site = Trimmed(siteRef), cust = Trimmed(custNum) },
                cancellationToken: ct))
            .ConfigureAwait(false);

        return shipTos.AsList();
    }

    public async Task<IReadOnlyList<string>> OrdersAsync(
        string? siteRef, string? custNum, int? custSeq, string? search, int take = 50,
        CancellationToken ct = default)
    {
        const string sql = """
            SELECT DISTINCT TOP (@take) OrderNumber
            FROM   dbo.ShipmentPacket
            WHERE  NULLIF(LTRIM(RTRIM(OrderNumber)), '') IS NOT NULL
            AND    (@site IS NULL OR SiteRef = @site)
            AND    (@cust IS NULL OR CustNumSnapshot = @cust)
            AND    (@seq  IS NULL OR CustSeqSnapshot = @seq)
            AND    (@term IS NULL OR OrderNumber LIKE '%' + @term + '%')
            ORDER  BY OrderNumber;
            """;

        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        DbConnection connection = context.Database.GetDbConnection();

        IEnumerable<string> orders = await connection
            .QueryAsync<string>(new CommandDefinition(
                sql,
                new
                {
                    site = Trimmed(siteRef),
                    cust = Trimmed(custNum),
                    seq = custSeq,
                    term = Trimmed(search),
                    take = Math.Clamp(take, 1, 500)
                },
                cancellationToken: ct))
            .ConfigureAwait(false);

        return orders.AsList();
    }

    public async Task<IReadOnlyList<string>> TrackingNumbersAsync(
        string? siteRef, string? custNum, int? custSeq, string? orderNumber, string? search,
        int take = 50, CancellationToken ct = default)
    {
        // Joined through the packet, which is what links a tracking number to an order at
        // all. The relationship is many-to-many by design: a packet can ship under several
        // tracking numbers, and one tracking number can cover several packets on a
        // consolidated shipment - so neither narrows the other to exactly one.
        const string sql = """
            SELECT DISTINCT TOP (@take) t.TrackingNumber
            FROM   dbo.PacketTrackingNumber t
            JOIN   dbo.ShipmentPacket p ON p.Id = t.PacketId
            WHERE  NULLIF(LTRIM(RTRIM(t.TrackingNumber)), '') IS NOT NULL
            AND    (@site  IS NULL OR p.SiteRef = @site)
            AND    (@cust  IS NULL OR p.CustNumSnapshot = @cust)
            AND    (@seq   IS NULL OR p.CustSeqSnapshot = @seq)
            AND    (@order IS NULL OR p.OrderNumber = @order)
            AND    (@term  IS NULL OR t.TrackingNumber LIKE '%' + @term + '%')
            ORDER  BY t.TrackingNumber;
            """;

        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        DbConnection connection = context.Database.GetDbConnection();

        IEnumerable<string> numbers = await connection
            .QueryAsync<string>(new CommandDefinition(
                sql,
                new
                {
                    site = Trimmed(siteRef),
                    cust = Trimmed(custNum),
                    seq = custSeq,
                    order = Trimmed(orderNumber),
                    term = Trimmed(search),
                    take = Math.Clamp(take, 1, 500)
                },
                cancellationToken: ct))
            .ConfigureAwait(false);

        return numbers.AsList();
    }

    /// <summary>
    /// The criteria, applied once. Shared so the grid and the KPIs describe exactly the
    /// same population - two copies of this would drift apart on the first change.
    /// </summary>
    private static IQueryable<ShipmentPacket> Filter(
        HermesContext context, TransactionSearchCriteria criteria)
    {
        IQueryable<ShipmentPacket> query = context.ShipmentPackets.AsNoTracking();

        if (criteria.HermesNumber is int id)
        {
            query = query.Where(p => p.Id == id);
        }

        // Contains rather than equals on the text fields: a technician reading a number
        // off a label half-remembers the tail of it more often than the whole thing.
        if (Trimmed(criteria.CustNum) is string custNum)
        {
            query = query.Where(p => p.CustNumSnapshot.Contains(custNum));
        }

        if (Trimmed(criteria.CustomerName) is string name)
        {
            query = query.Where(p => p.CustNameSnapshot != null && p.CustNameSnapshot.Contains(name));
        }

        if (criteria.CustSeq is int seq)
        {
            query = query.Where(p => p.CustSeqSnapshot == seq);
        }

        if (Trimmed(criteria.OrderNumber) is string order)
        {
            query = query.Where(p => p.OrderNumber.Contains(order));
        }

        if (Trimmed(criteria.SiteRef) is string site)
        {
            query = query.Where(p => p.SiteRef == site);
        }

        if (criteria.ShipDateFrom is DateOnly from)
        {
            query = query.Where(p => p.ShipDate >= from);
        }

        if (criteria.ShipDateTo is DateOnly to)
        {
            query = query.Where(p => p.ShipDate <= to);
        }

        if (Trimmed(criteria.DocumentStatus) is string documentStatus)
        {
            query = query.Where(p => p.DocumentStatus == documentStatus);
        }

        if (Trimmed(criteria.TransmissionStatus) is string transmissionStatus)
        {
            query = query.Where(p => p.TransmissionStatus == transmissionStatus);
        }

        if (Trimmed(criteria.TrackingNumber) is string tracking)
        {
            query = query.Where(p => p.TrackingNumbers.Any(t => t.TrackingNumber.Contains(tracking)));
        }

        if (criteria.DocumentTypeId is int documentTypeId)
        {
            // Packets that HOLD this document, not packets that need it. "Find the
            // shipments whose certificate of analysis I have to re-issue" is the
            // question this gets asked for.
            query = query.Where(p => p.Documents.Any(
                d => d.DocumentTypeId == documentTypeId && !d.IsDeleted));
        }

        return query;
    }

    /// <summary>Null for anything blank, so an empty box never becomes a filter.</summary>
    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
