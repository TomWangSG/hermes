using System.ComponentModel.DataAnnotations;
using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Services;
using Hermes.Modules.Storage;
using Microsoft.Extensions.Options;

namespace Hermes.Modules.Distribution;

public sealed class DistributionOptions
{
    public const string SectionName = "Distribution";

    /// <summary>Show the technician a warning above this, but still allow the send.</summary>
    public long WarnAttachmentBytes { get; set; } = 15_728_640;

    /// <summary>
    /// The most file bytes one email can carry. Refuse, or offer to split, above this.
    /// </summary>
    /// <remarks>
    /// EmailAPI runs in-process under IIS with the default request limit of 30,000,000
    /// bytes, and answers 413 to anything larger. Attachments travel base64-encoded in a
    /// JSON body, so every 3 bytes of file cost 4 on the wire: 21 MB of files is 28 MB of
    /// request, leaving room for the body and the JSON around it. A ceiling counted in
    /// raw bytes at 30 MB let through emails that were 40 MB by the time they were sent.
    /// The upper bound is that arithmetic, so configuration cannot raise it past what
    /// EmailAPI will accept; raising it means raising EmailAPI's limit first.
    /// </remarks>
    [Range(1024, MaxAcceptedByEmailApi)]
    public long MaxAttachmentBytes { get; set; } = MaxAcceptedByEmailApi;

    /// <summary>21 MB: base64 of this is 29,360,128 bytes, under EmailAPI's 30,000,000.</summary>
    public const long MaxAcceptedByEmailApi = 22_020_096;

    public int MaxSendAttempts { get; set; } = 3;
}

/// <summary>
/// One message: the people who receive exactly the same set of documents, and those
/// documents.
/// </summary>
/// <remarks>
/// Recipients are configured per document, so a packet rarely resolves to a single
/// message. A contact set up for the certificate of conformance must not receive the
/// commercial invoice, which means grouping by the document set rather than unioning
/// everyone into one To line.
/// </remarks>
public sealed record DistributionMessage
{
    /// <summary>Everyone on this message, whatever header they belong in.</summary>
    public required IReadOnlyList<ChecklistRecipient> Recipients { get; init; }

    public required IReadOnlyList<ShipmentDocument> Documents { get; init; }

    /// <summary>Document type codes in this message, for display and the send log.</summary>
    public required IReadOnlyList<string> DocumentCodes { get; init; }

    public IReadOnlyList<ChecklistRecipient> To => ByType(RecipientType.To);
    public IReadOnlyList<ChecklistRecipient> Cc => ByType(RecipientType.Cc);
    public IReadOnlyList<ChecklistRecipient> Bcc => ByType(RecipientType.Bcc);

    /// <summary>
    /// A message with nobody in To cannot be sent. EmailAPI validates that Recipients is
    /// non-empty and answers 404 for the whole request, so a BCC-only message would fail
    /// rather than arrive with an undisclosed-recipients header.
    /// </summary>
    public bool HasNoToRecipient => To.Count == 0;

    public long TotalBytes => Documents.Sum(d => d.FileSizeBytes);

    /// <summary>
    /// Which part this is when one recipient's documents were too large for one email and
    /// were split across several. 1 of 1 for an email that was not split.
    /// </summary>
    public int Part { get; init; } = 1;

    public int PartCount { get; init; } = 1;

    public bool IsPartOfSplit => PartCount > 1;

    private IReadOnlyList<ChecklistRecipient> ByType(string type) =>
        Recipients
            .Where(r => string.Equals(r.RecipientType, type, StringComparison.OrdinalIgnoreCase))
            .ToList();
}

/// <summary>What a send would do, before it does it.</summary>
public sealed record DistributionPlan
{
    public required IReadOnlyList<DistributionMessage> Messages { get; init; }

    /// <summary>Required documents that are supplied but have nobody configured to receive them.</summary>
    public required IReadOnlyList<string> UnroutedDocumentCodes { get; init; }

    /// <summary>Blocking reason, or null when the plan can be sent.</summary>
    public string? Blocked { get; init; }

    public long TotalBytes => Messages.Sum(m => m.TotalBytes);
    public bool CanSend => Blocked is null && Messages.Count > 0;

    /// <summary>Large enough to be worth a confirmation, but not refused.</summary>
    public bool IsOversizedWarning { get; init; }

    /// <summary>
    /// Set when the plan is blocked only because an email is over the size ceiling and
    /// splitting would fix it: how many emails the packet would go as, in all, once split.
    /// </summary>
    public int? SplitInto { get; init; }

    public bool CanSplit => SplitInto is not null;

    /// <summary>The plan was split because an email would otherwise have been too large.</summary>
    public bool IsSplit { get; init; }
}

public sealed record DistributionResult(
    bool Ok,
    IReadOnlyList<int> SendIds,
    string? Error = null);

public interface IDistributionService
{
    /// <summary>Works out what would be sent, without sending or writing anything.</summary>
    /// <param name="splitOversized">
    /// Split any email over the size ceiling across as few emails as fit, rather than
    /// refusing it. Off by default: more emails to the customer is the technician's choice.
    /// </param>
    Task<DistributionPlan> PlanAsync(int packetId, bool splitOversized = false, CancellationToken ct = default);

    /// <summary>
    /// Sends the packet. Every message is recorded in EmailSend whether it succeeds or
    /// fails, so the history panel shows attempts rather than only successes.
    /// </summary>
    Task<DistributionResult> SendAsync(
        int packetId, string user, bool splitOversized = false, CancellationToken ct = default);

    /// <summary>
    /// Every message ever sent for this packet, newest batch first, with the recipients
    /// and documents as they were at the time.
    /// </summary>
    Task<IReadOnlyList<EmailSend>> HistoryAsync(int packetId, CancellationToken ct = default);

    /// <summary>Above this the screen warns but still allows the send.</summary>
    long WarnAttachmentBytes { get; }

    /// <summary>How many sends a packet is allowed in total.</summary>
    int MaxSendAttempts { get; }

    /// <summary>
    /// The address mail is being diverted to, or null when it goes to the real
    /// recipients. The screen says so plainly rather than letting a tester believe a
    /// customer was mailed.
    /// </summary>
    /// <remarks>
    /// Asynchronous because the address can be changed from the Admin screen and must take
    /// effect immediately. A property reading a cached value would hold the old address for
    /// the life of the circuit, so a tester who changed it would watch their next send go
    /// to whoever was configured before.
    /// </remarks>
    Task<string?> RedirectingToAsync(CancellationToken ct = default);
}

public sealed class DistributionService(
    IDbContextFactory<HermesContext> contextFactory,
    IChecklistService checklists,
    IDocumentStore store,
    IEmailApiClient email,
    IPacketStatusService statuses,
    IAuditService audit,
    IOptions<DistributionOptions> distributionOptions,
    IOptions<EmailOptions> emailOptions,
    IAppSettingService settings,
    IWebHostEnvironment environment,
    ILogger<DistributionService> logger) : IDistributionService
{
    private readonly DistributionOptions _options = distributionOptions.Value;
    private readonly EmailOptions _email = emailOptions.Value;

    /// <summary>
    /// A message while it is still being assembled. Mutable where
    /// <see cref="DistributionMessage"/> is not, because CC and BCC recipients who cannot
    /// carry a message of their own are folded into the messages that can.
    /// </summary>
    private sealed class CandidateMessage(List<ChecklistItem> items, List<ChecklistRecipient> recipients)
    {
        public List<ChecklistItem> Items { get; } = items;

        public List<ChecklistRecipient> Recipients { get; } = recipients;

        public bool HasToRecipient => Recipients.Any(
            r => string.Equals(r.RecipientType, RecipientType.To, StringComparison.OrdinalIgnoreCase));

        public DistributionMessage ToMessage() => new()
        {
            Recipients = Recipients.OrderBy(r => r.Email, StringComparer.OrdinalIgnoreCase).ToList(),
            Documents = Items.SelectMany(i => i.Supplied).ToList(),
            DocumentCodes = Items.Select(i => i.Code).ToList()
        };

        /// <summary>
        /// This message, or - when it is over <paramref name="ceiling"/> - the fewest
        /// messages to the same recipients that each fit. Every file must fit on its own.
        /// </summary>
        public IEnumerable<DistributionMessage> ToMessages(long ceiling)
        {
            DistributionMessage whole = ToMessage();

            if (whole.TotalBytes <= ceiling)
            {
                return [whole];
            }

            // Kept in the packet's own order within and across parts, so part 1 carries
            // the first documents on the checklist rather than whichever were largest.
            List<ShipmentDocument> order = whole.Documents.ToList();

            List<HashSet<ShipmentDocument>> parts = AttachmentPacker
                .Pack(whole.Documents, d => d.FileSizeBytes, ceiling)
                .Select(p => new HashSet<ShipmentDocument>(p, ReferenceEqualityComparer.Instance))
                .OrderBy(p => p.Min(d => order.IndexOf(d)))
                .ToList();

            return parts.Select((part, index) => new DistributionMessage
            {
                Recipients = whole.Recipients,
                Documents = order.Where(part.Contains).ToList(),

                // A document type whose files landed in two parts is named in both, so
                // each email's subject says what it actually carries.
                DocumentCodes = Items
                    .Where(i => i.Supplied.Any(part.Contains))
                    .Select(i => i.Code)
                    .ToList(),
                Part = index + 1,
                PartCount = parts.Count
            });
        }
    }

    /// <summary>
    /// Whether a redirect may apply at all.
    /// </summary>
    /// <remarks>
    /// The redirect exists so a developer or tester can exercise the whole path without
    /// mailing a customer. It is deliberately impossible outside Local, Development and
    /// Testing - see <see cref="EmailRedirectPolicy"/> - and that check lives HERE rather
    /// than in the Admin screen that sets the address: a guard on the input can be
    /// bypassed by a row written any other way, whereas this one is on the path every
    /// message takes.
    /// </remarks>
    private bool RedirectAllowed => EmailRedirectPolicy.IsAllowed(environment);

    /// <summary>
    /// Whether this environment must not mail anyone but the test address.
    /// </summary>
    private bool RedirectRequired => EmailRedirectPolicy.IsRequired(environment);

    /// <summary>
    /// The address every message is diverted to, or null to mail the real recipients.
    /// </summary>
    /// <remarks>
    /// The stored setting wins over configuration, so a tester can point it at themselves
    /// from the Admin screen without a deployment. Clearing it falls back to
    /// Email:RedirectAllTo rather than switching redirection off, which is why a blank
    /// stored value is treated as absent.
    /// </remarks>
    private async Task<string?> ResolveRedirectAsync(CancellationToken ct)
    {
        if (!RedirectAllowed)
        {
            return null;
        }

        string? stored = await settings
            .GetAsync(AppSettingKey.EmailRedirectAllTo, ct)
            .ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(stored))
        {
            return stored.Trim();
        }

        return string.IsNullOrWhiteSpace(_email.RedirectAllTo) ? null : _email.RedirectAllTo!.Trim();
    }

    public Task<string?> RedirectingToAsync(CancellationToken ct = default) => ResolveRedirectAsync(ct);

    public long WarnAttachmentBytes => _options.WarnAttachmentBytes;

    public int MaxSendAttempts => _options.MaxSendAttempts;

    public async Task<IReadOnlyList<EmailSend>> HistoryAsync(int packetId, CancellationToken ct = default)
    {
        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        return await context.EmailSends
            .AsNoTracking()
            .Include(s => s.Recipients)
            .Include(s => s.Documents)
                .ThenInclude(d => d.Document)
            .Where(s => s.PacketId == packetId)
            // Newest batch first, but messages within a batch in the order they were
            // sent, so a batch reads as one event rather than backwards.
            .OrderByDescending(s => s.SendBatch)
            .ThenBy(s => s.AttemptNumber)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<DistributionPlan> PlanAsync(
        int packetId, bool splitOversized = false, CancellationToken ct = default)
    {
        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        ShipmentPacket? packet = await context.ShipmentPackets
            .FirstOrDefaultAsync(p => p.Id == packetId, ct)
            .ConfigureAwait(false);

        if (packet is null)
        {
            return Blocked("That shipment packet no longer exists.");
        }

        // First, so a tester on Testing is told the one thing they can fix from the
        // Admin screen before anything about the packet. Mailing the real contacts is not
        // a fallback this environment is allowed.
        if (RedirectRequired && await ResolveRedirectAsync(ct).ConfigureAwait(false) is null)
        {
            return Blocked(EmailRedirectPolicy.MissingMessage(environment));
        }

        Checklist checklist = await checklists.BuildAsync(packet, ct).ConfigureAwait(false);

        if (checklist.ConfigurationMissing)
        {
            return Blocked(
                "No document requirements are configured for this customer, so there is nothing to send.");
        }

        if (!checklist.IsComplete)
        {
            string missing = string.Join(", ", checklist.Missing.Select(i => i.Code));
            return Blocked($"The packet is not complete. Still missing: {missing}.");
        }

        // Distinct batches, not rows. One send produces one row per recipient group, so
        // counting rows would let a packet that fans out to three groups exhaust a limit
        // of three on its first send. See SQL\v1.3.
        int attempts = await context.EmailSends
            .Where(s => s.PacketId == packetId)
            .Select(s => s.SendBatch)
            .Distinct()
            .CountAsync(ct)
            .ConfigureAwait(false);

        if (attempts >= _options.MaxSendAttempts)
        {
            return Blocked(
                $"This packet has already been sent {attempts} time{(attempts == 1 ? "" : "s")}, "
                + "which is the configured limit.");
        }

        // Only supplied items can be attached. An optional document nobody uploaded is
        // not an error, so it simply drops out rather than blocking.
        List<ChecklistItem> sendable = checklist.Items.Where(i => i.IsSupplied).ToList();

        List<string> unrouted = sendable
            .Where(i => i.IsRequired && i.RecipientContacts.Count == 0)
            .Select(i => i.Code)
            .ToList();

        // Group by the exact set of documents a recipient is entitled to. Two contacts
        // configured for the same documents share one message; a contact configured for
        // a different set gets their own.
        Dictionary<string, List<ChecklistItem>> byRecipient = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, ChecklistRecipient> contactsByEmail = new(StringComparer.OrdinalIgnoreCase);

        foreach (ChecklistItem item in sendable)
        {
            foreach (ChecklistRecipient recipient in item.RecipientContacts)
            {
                if (!byRecipient.TryGetValue(recipient.Email, out List<ChecklistItem>? items))
                {
                    items = [];
                    byRecipient[recipient.Email] = items;
                }

                items.Add(item);

                // First non-empty name wins, matching how the checklist collapses contacts.
                if (!contactsByEmail.TryGetValue(recipient.Email, out ChecklistRecipient? known)
                    || (string.IsNullOrWhiteSpace(known.ContactName)
                        && !string.IsNullOrWhiteSpace(recipient.ContactName)))
                {
                    contactsByEmail[recipient.Email] = recipient;
                }
            }
        }

        List<CandidateMessage> candidates = byRecipient
            .GroupBy(
                // The signature of a message: which document types it carries.
                pair => string.Join('|', pair.Value.Select(i => i.Code).OrderBy(c => c, StringComparer.Ordinal)),
                StringComparer.Ordinal)
            .Select(group => new CandidateMessage(
                group.First().Value,
                group
                    .Select(pair => contactsByEmail[pair.Key])
                    .ToList()))
            .OrderBy(c => string.Join(',', c.Items.Select(i => i.Code)), StringComparer.Ordinal)
            .ToList();

        if (candidates.Count == 0)
        {
            return new DistributionPlan
            {
                Messages = [],
                UnroutedDocumentCodes = unrouted,
                Blocked = "No recipients are configured for any supplied document, so there is nobody to send to."
            };
        }

        // A candidate with nobody in To cannot be sent as a message of its own. That is
        // not necessarily a misconfiguration: an archive mailbox set up to receive every
        // document is entitled to a set no addressed recipient shares, so it always lands
        // here, and "copy the archive on everything" is an ordinary thing to want.
        //
        // So rather than refuse outright, copy those recipients onto the messages that
        // are going out anyway - but ONLY onto a message whose documents they are already
        // entitled to receive. Attaching them to a message carrying anything beyond their
        // entitlement would hand them a document they are not configured for, which is the
        // same leak grouping by document set exists to prevent.
        List<CandidateMessage> addressed = candidates.Where(c => c.HasToRecipient).ToList();
        List<CandidateMessage> unaddressed = candidates.Where(c => !c.HasToRecipient).ToList();

        // Every document that a message going out already carries. A document the fold
        // missed splits on this: inside the set it HAS an addressed recipient and the
        // copy simply would not fit; outside it nobody is addressed for it at all. Those
        // are different problems with different fixes, so they are reported separately
        // rather than both as "everyone is CC or BCC", which is untrue of the first.
        HashSet<string> addressedCodes = new(
            addressed.SelectMany(a => a.Items.Select(i => i.Code)), StringComparer.OrdinalIgnoreCase);

        List<string> unreachableCodes = [];
        List<string> unreachableWho = [];
        List<string> uncopyableCodes = [];
        List<string> uncopyableWho = [];

        foreach (CandidateMessage group in unaddressed)
        {
            HashSet<string> entitled = new(group.Items.Select(i => i.Code), StringComparer.OrdinalIgnoreCase);
            HashSet<string> covered = new(StringComparer.OrdinalIgnoreCase);

            // Every eligible message, not the fewest that cover the documents. These
            // recipients are copies on correspondence, so the record they want is of the
            // mail that actually went out. Picking a minimal cover would leave them off an
            // email that was genuinely sent, which is a worse answer for an archive than
            // receiving a document twice because it was genuinely sent twice.
            foreach (CandidateMessage target in addressed.Where(a => a.Items.All(i => entitled.Contains(i.Code))))
            {
                target.Recipients.AddRange(group.Recipients);

                foreach (ChecklistItem item in target.Items)
                {
                    covered.Add(item.Code);
                }
            }

            string[] emails = group.Recipients.Select(r => r.Email).ToArray();

            foreach (string code in entitled.Where(code => !covered.Contains(code)))
            {
                if (addressedCodes.Contains(code))
                {
                    uncopyableCodes.Add(code);
                    uncopyableWho.AddRange(emails);
                }
                else
                {
                    unreachableCodes.Add(code);
                    unreachableWho.AddRange(emails);
                }
            }
        }

        static string List(IEnumerable<string> values) =>
            string.Join(", ", values.Distinct(StringComparer.OrdinalIgnoreCase));

        if (unreachableCodes.Count > 0 || uncopyableCodes.Count > 0)
        {
            List<string> reasons = [];

            if (unreachableCodes.Count > 0)
            {
                reasons.Add(
                    $"Everyone configured for {List(unreachableCodes)} is set as CC or BCC "
                    + $"({List(unreachableWho)}), so there is nobody to address the email to. "
                    + "At least one recipient must be set as To.");
            }

            if (uncopyableCodes.Count > 0)
            {
                reasons.Add(
                    $"{List(uncopyableWho)} is set as CC or BCC for {List(uncopyableCodes)}, but "
                    + "every message carrying those documents also carries documents they are not "
                    + "configured to receive, so they cannot be copied on one without being sent "
                    + "more than they are configured for. Set them as To, or configure them for "
                    + "the rest of that message.");
            }

            return new DistributionPlan
            {
                Messages = addressed.Select(c => c.ToMessage()).ToList(),
                UnroutedDocumentCodes = unrouted,
                Blocked = string.Join(" ", reasons)
            };
        }

        List<DistributionMessage> messages = addressed.Select(c => c.ToMessage()).ToList();
        long ceiling = _options.MaxAttachmentBytes;

        // The ceiling applies per message, because each message is a separate mail. A
        // packet whose total exceeds the limit is still sendable if no single message does.
        DistributionMessage? tooLarge = messages.FirstOrDefault(m => m.TotalBytes > ceiling);

        if (tooLarge is not null)
        {
            // A file over the ceiling by itself cannot be helped by splitting - every email
            // it could go in is too large. Only replacing it fixes that, so say so rather
            // than offering a split that cannot work.
            ShipmentDocument? tooLargeAlone = tooLarge.Documents
                .Where(d => d.FileSizeBytes > ceiling)
                .MaxBy(d => d.FileSizeBytes);

            if (tooLargeAlone is not null)
            {
                return new DistributionPlan
                {
                    Messages = messages,
                    UnroutedDocumentCodes = unrouted,
                    Blocked =
                        $"{tooLargeAlone.OriginalFileName} is {MegaBytes(tooLargeAlone.FileSizeBytes)} MB "
                        + $"on its own, over the {MegaBytes(ceiling)} MB that one email can carry, so "
                        + "it cannot be sent even split across several emails. Replace it with a "
                        + "smaller copy, and the send button will return."
                };
            }

            List<DistributionMessage> split = addressed.SelectMany(c => c.ToMessages(ceiling)).ToList();

            if (!splitOversized)
            {
                // Names the files, largest first, because those are what the technician
                // can act on if they would rather not send several emails.
                string largest = string.Join(", ", tooLarge.Documents
                    .OrderByDescending(d => d.FileSizeBytes)
                    .Take(3)
                    .Select(d => $"{d.OriginalFileName} ({MegaBytes(d.FileSizeBytes)} MB)"));

                return new DistributionPlan
                {
                    Messages = messages,
                    UnroutedDocumentCodes = unrouted,
                    SplitInto = split.Count,
                    Blocked =
                        $"The email to {string.Join(", ", tooLarge.To.Select(r => r.Email))} would carry "
                        + $"{MegaBytes(tooLarge.TotalBytes)} MB of attachments, over the "
                        + $"{MegaBytes(ceiling)} MB that one email can carry. Split it into "
                        + $"separate emails, or replace the largest files with smaller copies: {largest}."
                };
            }

            return new DistributionPlan
            {
                Messages = split,
                UnroutedDocumentCodes = unrouted,
                IsSplit = true,
                IsOversizedWarning = split.Any(m => m.TotalBytes > _options.WarnAttachmentBytes)
            };
        }

        return new DistributionPlan
        {
            Messages = messages,
            UnroutedDocumentCodes = unrouted,
            IsOversizedWarning = messages.Any(m => m.TotalBytes > _options.WarnAttachmentBytes)
        };

        static string MegaBytes(long bytes) => $"{bytes / 1024.0 / 1024.0:0.#}";

        static DistributionPlan Blocked(string reason) => new()
        {
            Messages = [],
            UnroutedDocumentCodes = [],
            Blocked = reason
        };
    }

    public async Task<DistributionResult> SendAsync(
        int packetId, string user, bool splitOversized = false, CancellationToken ct = default)
    {
        // Re-planned rather than taken from the screen, so what goes out is what is on
        // disk now. The split choice is passed through for the same reason: the parts are
        // recomputed, not trusted from a plan the technician looked at a minute ago.
        DistributionPlan plan = await PlanAsync(packetId, splitOversized, ct).ConfigureAwait(false);

        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        ShipmentPacket? packet = await context.ShipmentPackets
            .FirstOrDefaultAsync(p => p.Id == packetId, ct)
            .ConfigureAwait(false);

        if (packet is null)
        {
            return new DistributionResult(false, [], "That shipment packet no longer exists.");
        }

        // Planning rebuilt the checklist, so store what it found before deciding whether
        // to go on. This runs on the blocked path too, and deliberately: a packet whose
        // configuration changed while it sat open is stale precisely when the send is
        // refused, and correcting it only on success would leave the dashboard showing
        // Green for a packet Hermes has just refused to send.
        await statuses.RefreshAsync(context, packet, user, ct).ConfigureAwait(false);

        if (!plan.CanSend)
        {
            string reason = plan.Blocked ?? "There is nothing to send.";

            // "Why was this never sent?" is exactly the question the trail exists to
            // answer, and a refusal leaves no other trace. Only a send the user actually
            // asked for is recorded - PlanAsync runs on every screen render and writes
            // nothing.
            audit.Record(context, new AuditEntry
            {
                PacketId = packetId,
                EventType = AuditEventType.DistributionBlocked,
                ActedBy = user,
                Result = AuditResult.Rejected,
                Detail = reason
            });

            await context.SaveChangesAsync(ct).ConfigureAwait(false);

            return new DistributionResult(false, [], reason);
        }

        await context.SaveChangesAsync(ct).ConfigureAwait(false);

        // AttemptNumber is unique per packet, and one send can produce several messages,
        // so it numbers messages rather than button presses. Continuing from the existing
        // high-water mark keeps a retry from colliding with the first try.
        int attemptNumber = await context.EmailSends
            .Where(s => s.PacketId == packetId)
            .Select(s => (int?)s.AttemptNumber)
            .MaxAsync(ct)
            .ConfigureAwait(false) ?? 0;

        // One batch for this whole send, which is what the retry limit counts.
        int sendBatch = (await context.EmailSends
            .Where(s => s.PacketId == packetId)
            .Select(s => (int?)s.SendBatch)
            .MaxAsync(ct)
            .ConfigureAwait(false) ?? 0) + 1;

        List<int> sendIds = [];
        List<string> failures = [];

        foreach (DistributionMessage message in plan.Messages)
        {
            attemptNumber++;

            string subject = BuildSubject(packet, message);

            EmailSend send = new()
            {
                PacketId = packetId,
                AttemptNumber = attemptNumber,
                SendBatch = sendBatch,
                SentOn = DateTime.UtcNow,
                SentBy = user,
                Status = SendStatus.Queued,
                SubjectSnapshot = subject,
                TotalAttachmentBytes = message.TotalBytes
            };

            // Recipients are snapshotted as configured, not as redirected. The row has to
            // record who the documents were meant for even when a developer diverted the
            // actual mail to themselves - and in which header, so the history shows that
            // an address was blind-copied rather than openly addressed.
            foreach (ChecklistRecipient recipient in message.Recipients)
            {
                send.Recipients.Add(new EmailRecipient
                {
                    EmailAddress = recipient.Email,
                    ContactNameSnapshot = recipient.ContactName,
                    RecipientType = recipient.RecipientType
                });
            }

            foreach (ShipmentDocument document in message.Documents)
            {
                send.Documents.Add(new EmailSendDocument { ShipmentDocumentId = document.Id });
            }

            context.EmailSends.Add(send);

            // Persist before calling out. A relay that accepts the message and then times
            // out must not leave the packet with no record of it.
            await context.SaveChangesAsync(ct).ConfigureAwait(false);
            sendIds.Add(send.Id);

            EmailSendOutcome outcome;

            try
            {
                EmailRequest request = await BuildRequestAsync(packet, message, subject, ct)
                    .ConfigureAwait(false);

                outcome = await email.SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Most likely a document missing from disk. The send row already exists,
                // so record why rather than losing the attempt.
                logger.LogError(ex, "Could not assemble message {AttemptNumber} for packet {PacketId}.",
                    attemptNumber, packetId);

                outcome = EmailSendOutcome.Failed($"The message could not be assembled: {ex.Message}");
            }

            send.Status = outcome.Ok ? SendStatus.Sent : SendStatus.Failed;
            send.ErrorMessage = outcome.Error;

            // One event per message, matching one EmailSend row, so the history and the
            // send log agree line for line.
            audit.Record(context, new AuditEntry
            {
                PacketId = packetId,
                EventType = outcome.Ok
                    ? AuditEventType.DistributionSent
                    : AuditEventType.DistributionFailed,
                EmailSendId = send.Id,
                ActedBy = user,
                Result = outcome.Ok ? AuditResult.Success : AuditResult.Failed,
                Detail = outcome.Ok
                    ? $"{string.Join(", ", message.DocumentCodes)} to "
                      + string.Join(", ", message.Recipients.Select(r => r.Email))
                    : $"{string.Join(", ", message.DocumentCodes)}: {outcome.Error}"
            });

            await context.SaveChangesAsync(ct).ConfigureAwait(false);

            if (!outcome.Ok)
            {
                failures.Add($"{string.Join(", ", message.DocumentCodes)}: {outcome.Error}");
            }
        }

        // Partial success is still a failure for the packet: some recipient did not get
        // their documents, and the technician has to know which.
        bool allSent = failures.Count == 0;

        // The outcome goes to the transmission column alone. Whether the documents are
        // complete is the other column's question, and keeping them apart is exactly
        // what v1.4 exists for.
        packet.TransmissionStatus =
            allSent ? TransmissionStatus.Sent
            : failures.Count == plan.Messages.Count ? TransmissionStatus.Failed
            : TransmissionStatus.PartiallySent;

        packet.ModifiedOn = DateTime.UtcNow;
        packet.ModifiedBy = user;

        await context.SaveChangesAsync(ct).ConfigureAwait(false);

        logger.LogInformation(
            "{User} sent packet {PacketId} as batch {Batch}, {Count} message(s); {Failures} failed.",
            user, packetId, sendBatch, plan.Messages.Count, failures.Count);

        return new DistributionResult(
            allSent,
            sendIds,
            allSent ? null : string.Join(" | ", failures));
    }

    private async Task<EmailRequest> BuildRequestAsync(
        ShipmentPacket packet, DistributionMessage message, string subject, CancellationToken ct)
    {
        List<EmailAttachment> attachments = [];

        foreach (ShipmentDocument document in message.Documents)
        {
            await using Stream? content = store.OpenRead(document.StoredPath);

            if (content is null)
            {
                throw new InvalidOperationException(
                    $"'{document.OriginalFileName}' is recorded on this packet but missing from the document store.");
            }

            using MemoryStream buffer = new();
            await content.CopyToAsync(buffer, ct).ConfigureAwait(false);

            attachments.Add(new EmailAttachment(
                document.OriginalFileName,
                document.ContentType,
                Convert.ToBase64String(buffer.ToArray())));
        }

        string? redirect = await ResolveRedirectAsync(ct).ConfigureAwait(false);

        // PlanAsync already refused this, but the address is re-read per message and an
        // administrator can clear it mid-send. Throwing fails this message with the
        // reason recorded, which is the right outcome; mailing the real contacts is not.
        if (redirect is null && RedirectRequired)
        {
            throw new InvalidOperationException(EmailRedirectPolicy.MissingMessage(environment));
        }

        static IReadOnlyList<EmailAddress> Map(IReadOnlyList<ChecklistRecipient> from) =>
            from.Select(r => new EmailAddress(r.ContactName, r.Email)).ToList();

        // Redirecting collapses every header into one To. Preserving CC and BCC would
        // send a developer three copies of the same message and prove nothing.
        IReadOnlyList<EmailAddress> to = redirect is null
            ? Map(message.To)
            : [new EmailAddress("Hermes redirect", redirect)];

        IReadOnlyList<EmailAddress> cc = redirect is null ? Map(message.Cc) : [];
        IReadOnlyList<EmailAddress> bcc = redirect is null ? Map(message.Bcc) : [];

        // Grouped by header so the test banner shows where each address would have gone,
        // which is the part worth checking before this reaches a customer.
        string intended = string.Join("; ", new[]
            {
                Describe("To", message.To),
                Describe("CC", message.Cc),
                Describe("BCC", message.Bcc)
            }.Where(s => s is not null));

        return new EmailRequest
        {
            Subject = redirect is null ? subject : $"[TEST] {subject}",
            PlainTextBody = BuildPlainBody(packet, message, redirect, intended),
            HtmlBody = BuildHtmlBody(packet, message, redirect, intended),
            IsBodyHtml = true,
            Recipients = to,
            Cc = cc,
            Bcc = bcc,
            Attachments = attachments
        };

        static string? Describe(string header, IReadOnlyList<ChecklistRecipient> people) =>
            people.Count == 0
                ? null
                : $"{header}: {string.Join(", ", people.Select(r => r.Email))}";
    }

    private static string BuildSubject(ShipmentPacket packet, DistributionMessage message)
    {
        // Both numbers, because the two sides of the conversation file the shipment under
        // different ones: the customer quotes their PO, Indium quotes the MS order
        // number. A subject carrying only one of them forces somebody to look the other
        // up. The PO leads because the recipient is the customer.
        string reference = string.IsNullOrWhiteSpace(packet.CustPoSnapshot)
            ? $"order {packet.OrderNumber}"
            : $"PO {packet.CustPoSnapshot} / order {packet.OrderNumber}";

        // The document codes are in the subject because a recipient configured for one
        // document would otherwise see several near-identical mails for one shipment.
        // The part number goes last so a mail client sorting by subject keeps the parts
        // together and in order.
        string part = message.IsPartOfSplit ? $" - part {message.Part} of {message.PartCount}" : "";

        return $"Indium Corporation shipping documents - {reference} "
             + $"({string.Join(", ", message.DocumentCodes)}){part}";
    }

    /// <summary>
    /// Said in the body as well as the subject, so a recipient who opens one part knows
    /// to look for the rest.
    /// </summary>
    private static string? PartSentence(DistributionMessage message) =>
        message.IsPartOfSplit
            ? $"This is email {message.Part} of {message.PartCount}. The documents were too "
              + "large for a single email, so they have been sent across several."
            : null;

    /// <summary>
    /// The opening line, shared so the plain and HTML bodies cannot drift apart.
    /// </summary>
    /// <remarks>
    /// It quotes the CUSTOMER's purchase order, because that is the number the recipient
    /// filed the order under - an Indium order number means nothing on their side. When
    /// no PO was recorded the Indium order number is the only reference there is, and it
    /// is labelled as such rather than passed off as theirs.
    /// </remarks>
    private static string LeadSentence(ShipmentPacket packet) =>
        string.IsNullOrWhiteSpace(packet.CustPoSnapshot)
            ? $"Attached are the documents requested for Indium order: {packet.OrderNumber}"
            : $"Attached are the documents requested for order: {packet.CustPoSnapshot}";

    private static string BuildPlainBody(
        ShipmentPacket packet, DistributionMessage message, string? redirect, string intended)
    {
        System.Text.StringBuilder body = new();

        if (redirect is not null)
        {
            body.AppendLine("*** TEST SEND - redirected from a non-production environment. ***");
            body.AppendLine($"Intended recipients: {intended}");
            body.AppendLine();
        }

        body.AppendLine(LeadSentence(packet));
        body.AppendLine();

        if (PartSentence(message) is string partSentence)
        {
            body.AppendLine(partSentence);
            body.AppendLine();
        }

        body.AppendLine($"Customer PO:  {packet.CustPoSnapshot ?? "(none)"}");
        body.AppendLine($"Order number: {packet.OrderNumber}");
        body.AppendLine($"Ship date:    {packet.ShipDate:dd MMM yyyy}");
        body.AppendLine();
        body.AppendLine("Attached:");

        foreach (ShipmentDocument document in message.Documents)
        {
            body.AppendLine($"  - {document.OriginalFileName}");
        }

        return body.ToString();
    }

    private static string BuildHtmlBody(
        ShipmentPacket packet, DistributionMessage message, string? redirect, string intended)
    {
        System.Text.StringBuilder body = new();

        if (redirect is not null)
        {
            body.Append("<p style=\"padding:8px;background:#fff3cd;border:1px solid #ffeeba\">")
                .Append("<strong>TEST SEND</strong> - redirected from a non-production environment.<br/>")
                .Append("Intended recipients: ").Append(Escape(intended))
                .Append("</p>");
        }

        body.Append("<p>").Append(Escape(LeadSentence(packet))).Append("</p>");

        if (PartSentence(message) is string partSentence)
        {
            body.Append("<p><strong>").Append(Escape(partSentence)).Append("</strong></p>");
        }

        body.Append("<table cellpadding=\"4\" cellspacing=\"0\">");
        body.Append("<tr><td><strong>Customer PO</strong></td><td>")
            .Append(Escape(packet.CustPoSnapshot ?? "(none)")).Append("</td></tr>");
        body.Append("<tr><td><strong>Order number</strong></td><td>")
            .Append(Escape(packet.OrderNumber)).Append("</td></tr>");
        body.Append("<tr><td><strong>Ship date</strong></td><td>")
            .Append(packet.ShipDate.ToString("dd MMM yyyy")).Append("</td></tr>");
        body.Append("</table>");

        body.Append("<p>Attached:</p><ul>");

        foreach (ShipmentDocument document in message.Documents)
        {
            body.Append("<li>").Append(Escape(document.OriginalFileName)).Append("</li>");
        }

        body.Append("</ul>");

        return body.ToString();
    }

    /// <summary>
    /// Customer PO and file names come from Syteline and from whatever a technician named
    /// the file, so neither can be pasted into HTML unescaped.
    /// </summary>
    private static string Escape(string value) =>
        System.Net.WebUtility.HtmlEncode(value);
}
