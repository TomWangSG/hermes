using Hermes.EFContexts;
using Hermes.EFModels;

namespace Hermes.Modules.Services;

/// <summary>A contact who receives one document, with the name to address them by.</summary>
/// <param name="RecipientType">
/// To, CC or BCC, from <see cref="Hermes.EFModels.RecipientType"/>. Carried this far
/// because distribution has to place the address in the right header - a contact
/// configured as BCC must not appear in To, where every other recipient can read it.
/// </param>
public sealed record ChecklistRecipient(string Email, string? ContactName, string RecipientType);

/// <summary>One row of the packet's document checklist.</summary>
public sealed record ChecklistItem
{
    public required int DocumentTypeId { get; init; }
    public required string Code { get; init; }
    public required string Name { get; init; }
    public string? TypicalSource { get; init; }

    /// <summary>
    /// The file types this document type restricts uploads to, or null for any type.
    /// </summary>
    /// <remarks>
    /// Not <c>required</c>: null is the ordinary answer and the one every document type
    /// ships with, so demanding it at every construction site would be noise.
    /// </remarks>
    public string? AcceptedExtensions { get; init; }

    /// <summary>False when the requirement is configured as optional.</summary>
    public required bool IsRequired { get; init; }

    /// <summary>
    /// Every live file attached to this requirement, oldest first.
    /// </summary>
    /// <remarks>
    /// A list rather than a single document since v1.2: a certificate of conformance can
    /// run to several scanned sheets, and a consolidated shipment carries one commercial
    /// invoice per pallet. Before that the database enforced one file per requirement and
    /// technicians merged PDFs by hand or dropped pages.
    /// </remarks>
    public required IReadOnlyList<ShipmentDocument> Supplied { get; init; }

    /// <summary>
    /// Who receives this particular document, with display names. Distribution needs the
    /// name to snapshot against the send; the screens only ever show the address.
    /// </summary>
    public required IReadOnlyList<ChecklistRecipient> RecipientContacts { get; init; }

    /// <summary>Just the addresses, which is all the checklist screen shows.</summary>
    public IReadOnlyList<string> Recipients =>
        RecipientContacts.Select(r => r.Email).ToList();

    /// <summary>
    /// One live file is enough. Completeness deliberately does not care how many there
    /// are — only the technician knows whether a certificate is two pages or five.
    /// </summary>
    public bool IsSupplied => Supplied.Count > 0;

    public int SuppliedCount => Supplied.Count;

    /// <summary>The live waiver setting this requirement aside, if there is one.</summary>
    public PacketRequirementWaiver? Waiver { get; init; }

    public bool IsWaived => Waiver is not null;

    /// <summary>
    /// Whether this requirement is dealt with, by a file or by a decision.
    /// </summary>
    /// <remarks>
    /// Distinct from <see cref="IsSupplied"/> on purpose. Completeness and the packet's
    /// status turn on this; anything that talks about FILES - the attachment list, what
    /// gets emailed - still turns on IsSupplied, because a waiver produces nothing to
    /// send.
    /// </remarks>
    public bool IsSatisfied => IsSupplied || IsWaived;

    /// <summary>
    /// A required document with no recipient cannot be distributed - unless it has been
    /// waived, in which case nothing needs sending and nobody needs to receive it.
    /// </summary>
    public bool HasNoRecipient => Recipients.Count == 0 && !IsWaived;
}

/// <summary>The checklist for one packet, plus why it is or is not complete.</summary>
public sealed record Checklist
{
    public required IReadOnlyList<ChecklistItem> Items { get; init; }

    /// <summary>True when no configuration matched, which is actionable rather than empty.</summary>
    public required bool ConfigurationMissing { get; init; }

    /// <summary>Which scope the configuration came from, for display and support.</summary>
    public string? ResolvedScope { get; init; }

    public int RequiredCount => Items.Count(i => i.IsRequired);

    /// <summary>Required documents with a file against them.</summary>
    public int SuppliedRequiredCount => Items.Count(i => i.IsRequired && i.IsSupplied);

    /// <summary>
    /// Required documents that are dealt with, by a file or by a waiver. This is the
    /// numerator of the "3 of 5" the dashboard shows, and what completeness turns on.
    /// </summary>
    public int ResolvedRequiredCount => Items.Count(i => i.IsRequired && i.IsSatisfied);

    public int WaivedRequiredCount => Items.Count(i => i.IsRequired && i.IsWaived);

    public IEnumerable<ChecklistItem> Missing => Items.Where(i => i.IsRequired && !i.IsSatisfied);

    /// <summary>
    /// Complete means every required document is present or has been set aside for this
    /// shipment. It deliberately says nothing about recipients; that is checked
    /// separately when distributing.
    /// </summary>
    public bool IsComplete => !ConfigurationMissing && RequiredCount > 0 && !Missing.Any();
}

public interface IChecklistService
{
    Task<Checklist> BuildAsync(ShipmentPacket packet, CancellationToken ct = default);
}

public sealed class ChecklistService(
    IDbContextFactory<HermesContext> contextFactory,
    ILogger<ChecklistService> logger) : IChecklistService
{
    public async Task<Checklist> BuildAsync(ShipmentPacket packet, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(packet);

        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        string custNum = packet.CustNumSnapshot.Trim();
        int custSeq = packet.CustSeqSnapshot;
        string site = packet.SiteRef;

        // Load every candidate row for this customer, then choose a scope in memory.
        // Cheap - a customer has a handful of rows - and it keeps the precedence rule in
        // one readable place rather than spread across SQL.
        List<CustomerDocumentRequirement> candidates = await context.CustomerDocumentRequirements
            .Include(r => r.DocumentType)
            .Where(r => r.CustNum == custNum && r.IsActive)
            .Where(r => r.CustSeq == null || r.CustSeq == custSeq)
            .Where(r => r.SiteRef == null || r.SiteRef == site)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Most specific scope that has any rows wins outright - it REPLACES the broader
        // default rather than merging with it, so a ship-to needing fewer documents can
        // be configured. Confirmed as the intended behaviour; revisit with Customer
        // Service if the merge reading is ever preferred.
        (int Rank, string Label, Func<CustomerDocumentRequirement, bool> Match)[] scopes =
        [
            (3, $"site {site}, ship-to {custSeq}", r => r.SiteRef == site && r.CustSeq == custSeq),
            (2, $"site {site}, all ship-tos",      r => r.SiteRef == site && r.CustSeq == null),
            (1, $"all sites, ship-to {custSeq}",   r => r.SiteRef == null && r.CustSeq == custSeq),
            (0, "all sites, all ship-tos",         r => r.SiteRef == null && r.CustSeq == null)
        ];

        List<CustomerDocumentRequirement> chosen = [];
        string? scopeLabel = null;

        foreach ((int _, string label, Func<CustomerDocumentRequirement, bool> match) in scopes)
        {
            List<CustomerDocumentRequirement> atScope = candidates.Where(match).ToList();
            if (atScope.Count > 0)
            {
                chosen = atScope;
                scopeLabel = label;
                break;
            }
        }

        if (chosen.Count == 0)
        {
            logger.LogWarning(
                "No document requirements configured for customer {CustNum}/{CustSeq} at site {Site}; packet {PacketId} cannot be completed.",
                custNum, custSeq, site, packet.Id);

            return new Checklist
            {
                Items = [],
                ConfigurationMissing = true
            };
        }

        int[] typeIds = chosen.Select(r => r.DocumentTypeId).ToArray();

        // Recipients: rows for the specific document, plus rows with a null
        // DocumentTypeId, which mean "receives every document".
        List<CustomerContact> contacts = await context.CustomerContacts
            .Where(k => k.CustNum == custNum && k.IsActive)
            .Where(k => k.CustSeq == null || k.CustSeq == custSeq)
            .Where(k => k.SiteRef == null || k.SiteRef == site)
            .Where(k => k.DocumentTypeId == null || typeIds.Contains(k.DocumentTypeId.Value))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        List<ShipmentDocument> supplied = await context.ShipmentDocuments
            .Where(d => d.PacketId == packet.Id && !d.IsDeleted)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Live waivers only. A revoked one is history and must not still set anything
        // aside; the filtered unique index guarantees at most one live per requirement.
        Dictionary<int, PacketRequirementWaiver> waivers = await context.PacketRequirementWaivers
            .Where(w => w.PacketId == packet.Id && w.IsActive)
            .ToDictionaryAsync(w => w.DocumentTypeId, ct)
            .ConfigureAwait(false);

        List<ChecklistItem> items = [];

        foreach (CustomerDocumentRequirement requirement in chosen
                     .OrderBy(r => r.DocumentType?.SortOrder ?? int.MaxValue)
                     .ThenBy(r => r.DocumentType?.Name))
        {
            items.Add(new ChecklistItem
            {
                DocumentTypeId = requirement.DocumentTypeId,
                Code = requirement.DocumentType?.Code ?? requirement.DocumentTypeId.ToString(),
                Name = requirement.DocumentType?.Name ?? $"Document type {requirement.DocumentTypeId}",
                TypicalSource = requirement.DocumentType?.TypicalSource,
                AcceptedExtensions = requirement.DocumentType?.AllowedExtensions,
                IsRequired = requirement.IsRequired,
                // Oldest first: the order they were attached in is the order the pages
                // of a scanned certificate were fed through, which is the order they
                // should be read in.
                Supplied = supplied
                    .Where(d => d.DocumentTypeId == requirement.DocumentTypeId)
                    .OrderBy(d => d.UploadedOn)
                    .ThenBy(d => d.Id)
                    .ToList(),

                Waiver = waivers.GetValueOrDefault(requirement.DocumentTypeId),
                // Grouped by address rather than Distinct on the record: the same person
                // can appear both as a document-specific contact and as an all-documents
                // one, and only one of those rows is likely to carry a name.
                RecipientContacts = contacts
                    .Where(k => k.DocumentTypeId is null || k.DocumentTypeId == requirement.DocumentTypeId)
                    .GroupBy(k => k.Email, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new ChecklistRecipient(
                        g.Key,
                        g.Select(k => k.ContactName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)),
                        // Most visible wins where one address is configured twice for the
                        // same document. Someone listed as both To and BCC is expected to
                        // be seen, and quietly demoting them to BCC would hide a
                        // recipient the customer believes is on the mail.
                        MostVisible(g.Select(k => k.RecipientType))))
                    .OrderBy(r => r.Email, StringComparer.OrdinalIgnoreCase)
                    .ToList()
            });
        }

        return new Checklist
        {
            Items = items,
            ConfigurationMissing = false,
            ResolvedScope = scopeLabel
        };
    }

    /// <summary>
    /// To beats CC beats BCC, for an address configured more than once on one document.
    /// </summary>
    private static string MostVisible(IEnumerable<string> types)
    {
        string[] all = types.ToArray();

        if (all.Any(t => string.Equals(t, RecipientType.To, StringComparison.OrdinalIgnoreCase)))
        {
            return RecipientType.To;
        }

        if (all.Any(t => string.Equals(t, RecipientType.Cc, StringComparison.OrdinalIgnoreCase)))
        {
            return RecipientType.Cc;
        }

        // Anything unrecognised is treated as To rather than silently hidden. The column
        // is constrained, so this only fires on data written outside the application.
        return all.Any(t => string.Equals(t, RecipientType.Bcc, StringComparison.OrdinalIgnoreCase))
            ? RecipientType.Bcc
            : RecipientType.To;
    }
}
