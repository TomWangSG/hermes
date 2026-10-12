using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Services;
using Indium.Piyovi;

namespace Hermes.Modules.Piyovi;

/// <summary>A document type a Piyovi document could be filed as on this packet.</summary>
public sealed record PiyoviCandidate(int DocumentTypeId, string Code, string Name);

/// <summary>One document Piyovi holds for the packet's order.</summary>
public sealed record PiyoviOfferItem
{
    public required string DocumentId { get; init; }

    /// <summary>The name Hermes will store it under - .pdf for a converted label.</summary>
    public required string FileName { get; init; }

    public string? PiyoviType { get; init; }
    public bool IsLabel { get; init; }
    public long? SizeBytes { get; init; }

    /// <summary>The order reference on the shipment, e.g. MS01415216-P1.</summary>
    public string? ShipmentReference { get; init; }

    public DateOnly? ShipmentDate { get; init; }
    public string? Carrier { get; init; }
    public string? Tracking { get; init; }

    /// <summary>
    /// The packet's checklist types this could be filed as. One means it files itself;
    /// more than one means the technician chooses - commercial invoice or carrier
    /// invoice, bill of lading or carrier bill of lading.
    /// </summary>
    public required IReadOnlyList<PiyoviCandidate> Candidates { get; init; }

    /// <summary>Already on the packet from an earlier pull.</summary>
    public bool AlreadyAttached { get; init; }

    /// <summary>
    /// Shipped within a day of the packet's ship date. A packet is one order on one date,
    /// and an order that ships twice has Piyovi shipments for both, so only these are
    /// ticked by default.
    /// </summary>
    public bool MatchesShipDate { get; init; }

    public bool IsAmbiguous => Candidates.Count > 1;

    /// <summary>What the screen ticks without being asked.</summary>
    public bool Preselected => !AlreadyAttached && MatchesShipDate;
}

public sealed record PiyoviOffer
{
    public required IReadOnlyList<PiyoviOfferItem> Items { get; init; }

    /// <summary>
    /// Documents Piyovi has for the order that no checklist type on this packet asks for.
    /// Counted rather than listed: distribution only sends checklist types, so these
    /// could be stored but would never be shown or sent.
    /// </summary>
    public int NotRequiredCount { get; init; }

    /// <summary>Shipments found for the order, canceled ones excluded.</summary>
    public int ShipmentCount { get; init; }

    public string? Error { get; init; }

    public static PiyoviOffer Failed(string error) => new() { Items = [], Error = error };
}

/// <summary>A document the technician ticked, and the type to file it as.</summary>
public sealed record PiyoviPullRequest(string DocumentId, int DocumentTypeId);

public sealed record PiyoviPullResult(IReadOnlyList<string> Added, IReadOnlyList<string> Problems);

public interface IPiyoviRetrievalService
{
    /// <summary>False when Piyovi has no URL or key here - the screen then offers nothing.</summary>
    bool IsAvailable { get; }

    /// <summary>What Piyovi holds for the packet's order that its checklist asks for.</summary>
    Task<PiyoviOffer> FindAsync(int packetId, CancellationToken ct = default);

    /// <summary>
    /// Files the chosen documents on the packet. Each is fetched again rather than
    /// trusted from the screen, and its type is checked against the packet's checklist.
    /// </summary>
    Task<PiyoviPullResult> PullAsync(
        int packetId, IReadOnlyList<PiyoviPullRequest> requests, string user, CancellationToken ct = default);
}

/// <summary>
/// Pulls a packet's carrier paperwork from Piyovi into its checklist.
/// </summary>
/// <remarks>
/// <para>
/// Which Piyovi documents belong to which checklist row is the catalogue's business,
/// not this class's: each document type lists the Piyovi types it accepts, so an
/// administrator can start or stop pulling a type without a release. Packing slips are
/// the obvious case - Piyovi fills them until a Syteline pull exists, and then they are
/// taken off the list.
/// </para>
/// <para>
/// Only the packet's checklist types are offered. A document filed under any other
/// type would be stored but never shown or sent.
/// </para>
/// </remarks>
public sealed class PiyoviRetrievalService(
    IDbContextFactory<HermesContext> contextFactory,
    IChecklistService checklists,
    IDocumentService documents,
    IPiyoviClient piyovi,
    IZplLabelRenderer labels,
    ILogger<PiyoviRetrievalService> logger) : IPiyoviRetrievalService
{
    /// <summary>Recorded as the document's SourceSystem, and shown in its history.</summary>
    public const string SourceSystem = "Piyovi";

    public bool IsAvailable => piyovi.IsConfigured;

    public async Task<PiyoviOffer> FindAsync(int packetId, CancellationToken ct = default)
    {
        Context? context = await LoadAsync(packetId, ct).ConfigureAwait(false);

        if (context is null)
        {
            return PiyoviOffer.Failed("That shipment packet no longer exists.");
        }

        IReadOnlyList<PiyoviShipment> shipments;

        try
        {
            shipments = await FetchAsync(context.Packet, ct).ConfigureAwait(false);
        }
        catch (PiyoviException ex)
        {
            logger.LogWarning(ex, "Piyovi search failed for packet {PacketId}.", packetId);
            return PiyoviOffer.Failed(ex.Message);
        }

        List<PiyoviOfferItem> items = [];
        int notRequired = 0;

        foreach (PiyoviShipment shipment in shipments)
        {
            DateOnly? shipped = shipment.ShipmentDate is { } date
                ? DateOnly.FromDateTime(date.UtcDateTime)
                : null;

            foreach (PiyoviDocument document in shipment.Documents.Where(d => !string.IsNullOrEmpty(d.DocumentId)))
            {
                IReadOnlyList<PiyoviCandidate> candidates = context.CandidatesFor(document.DocumentType);

                if (candidates.Count == 0)
                {
                    notRequired++;
                    continue;
                }

                string fileName = FileNameFor(document);

                items.Add(new PiyoviOfferItem
                {
                    DocumentId = document.DocumentId!,
                    FileName = fileName,
                    PiyoviType = document.DocumentType,
                    IsLabel = document.IsZpl,
                    SizeBytes = document.DocumentSize,
                    ShipmentReference = shipment.IntegrationDocRefValue,
                    ShipmentDate = shipped,
                    Carrier = shipment.ShipmentInfo?.Carrier,
                    Tracking = shipment.CarrierReferenceId,
                    Candidates = candidates,
                    AlreadyAttached = context.AlreadyPulled(fileName),
                    // A day either way: Piyovi stamps UTC, and an afternoon shipment in
                    // Utica is already tomorrow in UTC.
                    MatchesShipDate = shipped is { } d
                        && Math.Abs(d.DayNumber - context.Packet.ShipDate.DayNumber) <= 1
                });
            }
        }

        return new PiyoviOffer
        {
            Items = items
                .OrderByDescending(i => i.MatchesShipDate)
                .ThenBy(i => i.ShipmentReference, StringComparer.OrdinalIgnoreCase)
                .ThenBy(i => i.Candidates[0].Code, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            NotRequiredCount = notRequired,
            ShipmentCount = shipments.Count
        };
    }

    public async Task<PiyoviPullResult> PullAsync(
        int packetId, IReadOnlyList<PiyoviPullRequest> requests, string user, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(requests);

        List<string> added = [];
        List<string> problems = [];

        if (requests.Count == 0)
        {
            return new PiyoviPullResult(added, problems);
        }

        Context? context = await LoadAsync(packetId, ct).ConfigureAwait(false);

        if (context is null)
        {
            return new PiyoviPullResult(added, ["That shipment packet no longer exists."]);
        }

        IReadOnlyList<PiyoviShipment> shipments;

        try
        {
            shipments = await FetchAsync(context.Packet, ct).ConfigureAwait(false);
        }
        catch (PiyoviException ex)
        {
            logger.LogWarning(ex, "Piyovi search failed while pulling for packet {PacketId}.", packetId);
            return new PiyoviPullResult(added, [ex.Message]);
        }

        Dictionary<string, PiyoviDocument> available = shipments
            .SelectMany(s => s.Documents)
            .Where(d => !string.IsNullOrEmpty(d.DocumentId))
            .GroupBy(d => d.DocumentId!)
            .ToDictionary(g => g.Key, g => g.First());

        foreach (PiyoviPullRequest request in requests)
        {
            if (!available.TryGetValue(request.DocumentId, out PiyoviDocument? document))
            {
                problems.Add("A document is no longer in Piyovi for this order. Search again.");
                continue;
            }

            string fileName = FileNameFor(document);

            // The screen only offers these, but it is not the guard: a stale page or a
            // crafted request must not file a document under a type that does not take it.
            if (context.CandidatesFor(document.DocumentType).All(c => c.DocumentTypeId != request.DocumentTypeId))
            {
                problems.Add($"{fileName} cannot be filed as that document type on this packet.");
                continue;
            }

            if (context.AlreadyPulled(fileName))
            {
                // A converted label's PDF is not byte-identical from one render to the
                // next, so the upload's duplicate check would not catch a second pull.
                problems.Add($"{fileName} is already attached.");
                continue;
            }

            try
            {
                byte[] content = document.GetBytes();

                if (document.IsZpl)
                {
                    content = labels.RenderPdf(content, LabelSize.ForPiyoviType(document.DocumentType));
                }

                using MemoryStream stream = new(content);

                UploadResult result = await documents.UploadAsync(
                    packetId, request.DocumentTypeId, fileName, stream, content.Length, user,
                    sourceSystem: SourceSystem, ct: ct).ConfigureAwait(false);

                if (result.Ok)
                {
                    added.Add(fileName);
                    context.MarkPulled(fileName);
                }
                else
                {
                    problems.Add($"{fileName}: {result.Error}");
                }
            }
            catch (PiyoviException ex)
            {
                logger.LogWarning(ex, "Could not convert or decode Piyovi document {DocumentId}.", request.DocumentId);
                problems.Add($"{fileName}: {ex.Message}");
            }
        }

        logger.LogInformation(
            "{User} pulled {Added} document(s) from Piyovi to packet {PacketId}; {Problems} not pulled.",
            user, added.Count, packetId, problems.Count);

        return new PiyoviPullResult(added, problems);
    }

    private async Task<IReadOnlyList<PiyoviShipment>> FetchAsync(ShipmentPacket packet, CancellationToken ct)
    {
        IReadOnlyList<PiyoviShipment> shipments = await piyovi
            .FindByOrderAsync(packet.OrderNumber, includeDocuments: true, ct)
            .ConfigureAwait(false);

        // A canceled shipment's label is void. Its documents must never reach a packet.
        return shipments.Where(s => !s.IsCanceled).ToList();
    }

    /// <summary>
    /// Piyovi's own name, which carries its document id and so is unique per document -
    /// that is what makes it usable to recognise an earlier pull. A label becomes .pdf.
    /// </summary>
    internal static string FileNameFor(PiyoviDocument document)
    {
        string name = string.IsNullOrWhiteSpace(document.DocumentName)
            ? $"{document.DocumentType ?? "document"}_{document.DocumentId}"
            : Path.GetFileName(document.DocumentName.Trim());

        if (document.IsZpl)
        {
            return Path.ChangeExtension(name, ".pdf");
        }

        return Path.HasExtension(name) ? name : name + ".pdf";
    }

    private async Task<Context?> LoadAsync(int packetId, CancellationToken ct)
    {
        await using HermesContext db = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        ShipmentPacket? packet = await db.ShipmentPackets
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == packetId, ct)
            .ConfigureAwait(false);

        if (packet is null)
        {
            return null;
        }

        Checklist checklist = await checklists.BuildAsync(packet, ct).ConfigureAwait(false);

        HashSet<int> onChecklist = checklist.Items.Select(i => i.DocumentTypeId).ToHashSet();

        List<DocumentType> mapped = await db.DocumentTypes
            .AsNoTracking()
            .Where(t => onChecklist.Contains(t.Id) && t.IsActive && t.PiyoviDocumentTypes != null)
            .OrderBy(t => t.SortOrder)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        HashSet<string> pulled = await db.ShipmentDocuments
            .AsNoTracking()
            .Where(d => d.PacketId == packetId && !d.IsDeleted && d.SourceSystem == SourceSystem)
            .Select(d => d.OriginalFileName)
            .ToHashSetAsync(StringComparer.OrdinalIgnoreCase, ct)
            .ConfigureAwait(false);

        return new Context(packet, mapped, pulled);
    }

    private sealed class Context(ShipmentPacket packet, List<DocumentType> mapped, HashSet<string> pulled)
    {
        public ShipmentPacket Packet { get; } = packet;

        public IReadOnlyList<PiyoviCandidate> CandidatesFor(string? piyoviType) =>
            mapped
                .Where(t => PiyoviTypeList.Contains(t.PiyoviDocumentTypes, piyoviType))
                .Select(t => new PiyoviCandidate(t.Id, t.Code, t.Name))
                .ToList();

        public bool AlreadyPulled(string fileName) => pulled.Contains(fileName);

        public void MarkPulled(string fileName) => pulled.Add(fileName);
    }
}
