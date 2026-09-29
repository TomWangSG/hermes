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
