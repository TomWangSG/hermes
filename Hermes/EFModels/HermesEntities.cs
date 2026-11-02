namespace Hermes.EFModels;

/// <summary>
/// Entities mapped to the tables created by <c>SQL\v1.0\Hermes - Create Tables.sql</c>.
/// </summary>
/// <remarks>
/// The schema is owned by those scripts, not by EF migrations, matching how SDSFinder and
/// ToolMasterBlazor manage their databases and suiting the decision to give the runtime
/// service account no DDL rights. These classes must therefore follow the DDL, never the
/// other way round. There is deliberately no Migrations folder.
/// </remarks>
public class DocumentType
{
    public int Id { get; set; }
    public string Code { get; set; } = default!;
    public string Name { get; set; } = default!;
    public string? Description { get; set; }
    public string? TypicalSource { get; set; }
    public string? AcquisitionMethod { get; set; }
    public string? AllowedExtensions { get; set; }

    /// <summary>
    /// Piyovi <c>documentType</c> values that may be filed as this type, comma separated,
    /// or null for none. Data rather than code so an administrator can start pulling a
    /// type from Piyovi - or stop - without a release.
    /// </summary>
    public string? PiyoviDocumentTypes { get; set; }

    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedOn { get; set; }
    public string CreatedBy { get; set; } = default!;
    public DateTime? ModifiedOn { get; set; }
    public string? ModifiedBy { get; set; }
}

/// <summary>One shipment event: one order shipping on one date.</summary>
public class ShipmentPacket
{
    public int Id { get; set; }

    public string SiteRef { get; set; } = default!;
    public string OrderNumber { get; set; } = default!;

    /// <summary>Date precision, matching the <c>date</c> column. See the schema notes.</summary>
    public DateOnly ShipDate { get; set; }

    public string CustNumSnapshot { get; set; } = default!;
    public int CustSeqSnapshot { get; set; }
    /// <summary>The ship-to's name at the time the packet was opened.</summary>
    public string? CustNameSnapshot { get; set; }

    /// <summary>
    /// The ship-to address as it read when the packet was opened, one line per line.
    /// Never refreshed - a customer that moves does not rewrite last year's shipments.
    /// </summary>
    public string? ShipToAddressSnapshot { get; set; }

    public string? CustPoSnapshot { get; set; }
    public string? OrderStatusSnapshot { get; set; }

    /// <summary>Red, Yellow or Green. Derived from the checklist; see <c>SQL\v1.4</c>.</summary>
    public string DocumentStatus { get; set; } = EFModels.DocumentStatus.Yellow;

    /// <summary>Whether the package has gone out. Independent of completeness.</summary>
    public string TransmissionStatus { get; set; } = EFModels.TransmissionStatus.NotSent;

    /// <summary>
    /// Document types the customer's configuration requires for this packet's scope.
    /// </summary>
    /// <remarks>
    /// Stored rather than derived because requirement-scope precedence is in-memory
    /// logic with no SQL equivalent, and the dashboard grid needs it per row. Maintained
    /// only by <c>PacketStatusService.RefreshAsync</c>; see <c>SQL\v1.6</c>.
    /// </remarks>
    public int RequiredDocumentCount { get; set; }

    /// <summary>
    /// How many of those required types have at least one live file. Counts
    /// REQUIREMENTS SATISFIED, not files - a five-sheet certificate satisfies one.
    /// </summary>
    public int SuppliedDocumentCount { get; set; }

    /// <summary>
    /// When customer configuration changed underneath this packet, leaving the stored
    /// status possibly wrong. Null means it is trusted.
    /// </summary>
    /// <remarks>
    /// Written by the configuration screens as a cheap mark - one UPDATE over the
    /// affected packets - and cleared by the sweeper in Hermes.Sync once it has
    /// recalculated them. Only open packets are ever marked; a sent packet is finished.
    /// See <c>SQL\v1.11</c>.
    /// </remarks>
    public DateTime? StatusStaleOn { get; set; }

    public DateTime CreatedOn { get; set; }
    public string CreatedBy { get; set; } = default!;
    public DateTime? ModifiedOn { get; set; }
    public string? ModifiedBy { get; set; }

    public List<PacketTrackingNumber> TrackingNumbers { get; set; } = [];
    public List<ShipmentDocument> Documents { get; set; } = [];
    public List<EmailSend> Sends { get; set; } = [];
}

/// <summary>
/// The Red / Yellow / Green model from SRS R10. The values
/// <c>CK_ShipmentPacket_DocumentStatus</c> permits.
/// </summary>
/// <remarks>
/// The SRS defines Red and Yellow so that they overlap - a packet with missing
/// documents satisfies both - and says the rule may be refined. The rule adopted is
/// that <b>Yellow is the technician's own work and Red needs somebody else</b>, which
/// makes a Red count on the dashboard a count of escalations rather than of open work.
/// </remarks>
public static class DocumentStatus
{
    /// <summary>Blocked: no configuration, nothing required, or a requirement with no recipient.</summary>
    public const string Red = "Red";

    /// <summary>In progress: documents still to upload, and nothing is wrong.</summary>
    public const string Yellow = "Yellow";

    /// <summary>Every required document is present and the package can be distributed.</summary>
    public const string Green = "Green";

    public static readonly string[] All = [Red, Yellow, Green];
}

/// <summary>The values <c>CK_ShipmentPacket_TransmissionStatus</c> permits.</summary>
public static class TransmissionStatus
{
    public const string NotSent = "NotSent";
    public const string Sent = "Sent";

    /// <summary>
    /// Some messages reached the email service and some did not. Not in the SRS, but a
    /// real outcome: one send produces one message per recipient group, and recording a
    /// half-success as Failed would hide paperwork the customer already has.
    /// </summary>
    public const string PartiallySent = "PartiallySent";

    public const string Failed = "Failed";

    public static readonly string[] All = [NotSent, Sent, PartiallySent, Failed];
}

/// <summary>
/// A tracking number the packet shipped under. Many per packet is normal; the same
/// number appearing on several packets is legitimate and uncommon.
/// </summary>
public class PacketTrackingNumber
{
    public int Id { get; set; }
    public int PacketId { get; set; }
    public string TrackingNumber { get; set; } = default!;

    /// <summary>Syteline's ship-via code — FDXG, UPXS. See <see cref="ShipCarrier"/>.</summary>
    public string? ShipCode { get; set; }

    public DateOnly? ShipDate { get; set; }

    /// <summary>
    /// The shipment sequence within the order, from Syteline's st_num.
    /// </summary>
    /// <remarks>
    /// Here rather than on the packet because every Syteline shipment row carries both
    /// st_num and a tracking number, and one packet can span several shipments - the
    /// packet grain is (site, order, ship date), and a fifth of a percent of those cover
    /// more than one. See <c>SQL\v1.10</c>.
    /// </remarks>
    public int? ShipmentNumber { get; set; }

    public DateTime SyncedOn { get; set; }

    public ShipmentPacket? Packet { get; set; }
}

/// <summary>
/// What a ship-via code means, per <c>SQL\v1.10</c>.
/// </summary>
/// <remarks>
/// A Hermes-side copy of Syteline's shipcode_mst, seeded from it. Reading Syteline
/// directly would need a fourth IDO and a privilege grant; this was the cheaper route.
/// The cost is that a code added in Syteline shows as its bare code here until somebody
/// adds the row, which is why lookups fall back to the code rather than to nothing.
/// </remarks>
public class ShipCarrier
{
    public string ShipCode { get; set; } = default!;
    public string Description { get; set; } = default!;

    /// <summary>Null for codes that are not a carrier - Customer Pick Up, Cust Collects.</summary>
    public string? CarrierCode { get; set; }

    public bool IsActive { get; set; } = true;

    public DateTime CreatedOn { get; set; }
    public string CreatedBy { get; set; } = default!;
    public DateTime? ModifiedOn { get; set; }
    public string? ModifiedBy { get; set; }
}

public class CustomerDocumentRequirement
{
    public int Id { get; set; }
    public string CustNum { get; set; } = default!;

    /// <summary>Null means the requirement applies to every ship-to for this customer.</summary>
    public int? CustSeq { get; set; }

    /// <summary>
    /// Null means the requirement applies at every site. Export paperwork legitimately
    /// differs by shipping origin, which is why the workbook keys on site.
    /// </summary>
    public string? SiteRef { get; set; }

    public int DocumentTypeId { get; set; }
    public bool IsRequired { get; set; } = true;
    public bool IsActive { get; set; } = true;
    public string? Notes { get; set; }
    public DateTime CreatedOn { get; set; }
    public string CreatedBy { get; set; } = default!;
    public DateTime? ModifiedOn { get; set; }
    public string? ModifiedBy { get; set; }

    public DocumentType? DocumentType { get; set; }
}

public class CustomerContact
{
    public int Id { get; set; }
    public string CustNum { get; set; } = default!;

    /// <summary>Null means the contact applies to every ship-to for this customer.</summary>
    public int? CustSeq { get; set; }

    /// <summary>Null means the contact applies at every site.</summary>
    public string? SiteRef { get; set; }

    /// <summary>
    /// Which document this contact receives. <b>Null means they receive every document.</b>
    /// Recipients are per document because the workbook routes the Packing Slip and the
    /// Pro Forma for one customer and ship-to to different people, and not every contact
    /// should get the whole packet.
    /// </summary>
    public int? DocumentTypeId { get; set; }

    public string? ContactName { get; set; }
    public string Email { get; set; } = default!;
    public string RecipientType { get; set; } = Hermes.EFModels.RecipientType.To;
    public bool IsActive { get; set; } = true;
    public DateTime CreatedOn { get; set; }
    public string CreatedBy { get; set; } = default!;
    public DateTime? ModifiedOn { get; set; }
    public string? ModifiedBy { get; set; }

    public DocumentType? DocumentType { get; set; }
}

/// <summary>The values the recipient-type check constraints permit.</summary>
public static class RecipientType
{
    public const string To = "To";
    public const string Cc = "CC";
    public const string Bcc = "BCC";
}

public class ShipmentDocument
{
    public int Id { get; set; }
    public int PacketId { get; set; }
    public int DocumentTypeId { get; set; }

    public string OriginalFileName { get; set; } = default!;
    public string StoredFileName { get; set; } = default!;

    /// <summary>Relative to the configured root. Never a drive letter.</summary>
    public string StoredPath { get; set; } = default!;

    public string FileExtension { get; set; } = default!;
    public string ContentType { get; set; } = default!;
    public long FileSizeBytes { get; set; }
    public string? ContentHash { get; set; }

    /// <summary>
    /// <c>Uploaded</c> when a person supplied the file, <c>Generated</c> when Hermes
    /// retrieved it from <see cref="SourceSystem"/>.
    /// </summary>
    public string Source { get; set; } = DocumentSource.Uploaded;

    public string? SourceSystem { get; set; }

    public DateTime UploadedOn { get; set; }

    /// <summary>May be a system identity once documents are retrieved automatically.</summary>
    public string UploadedBy { get; set; } = default!;

    public bool IsDeleted { get; set; }
    public DateTime? DeletedOn { get; set; }
    public string? DeletedBy { get; set; }
    public int? ReplacedByDocumentId { get; set; }

    public ShipmentPacket? Packet { get; set; }
    public DocumentType? DocumentType { get; set; }
}

public static class DocumentSource
{
    public const string Uploaded = "Uploaded";
    public const string Generated = "Generated";
}

public class EmailSend
{
    public int Id { get; set; }
    public int PacketId { get; set; }

    /// <summary>
    /// Numbers MESSAGES within a packet, not button presses - one send can produce
    /// several mails because recipients are grouped by the documents they receive.
    /// Unique per packet, which is what forces it to count messages.
    /// </summary>
    public int AttemptNumber { get; set; }

    /// <summary>
    /// Every message written by one Send shares a batch. The retry limit counts
    /// distinct batches; see SQL\v1.3.
    /// </summary>
    public int SendBatch { get; set; }

    public DateTime SentOn { get; set; }
    public string SentBy { get; set; } = default!;

    /// <summary>Sent means the relay accepted the message. It does not mean delivery.</summary>
    public string Status { get; set; } = SendStatus.Queued;

    public string? SubjectSnapshot { get; set; }
    public long? TotalAttachmentBytes { get; set; }
    public string? ErrorMessage { get; set; }

    public ShipmentPacket? Packet { get; set; }
    public List<EmailRecipient> Recipients { get; set; } = [];
    public List<EmailSendDocument> Documents { get; set; } = [];
}

public static class SendStatus
{
    public const string Queued = "Queued";
    public const string Sent = "Sent";
    public const string Failed = "Failed";
}

public class EmailRecipient
{
    public int Id { get; set; }
    public int EmailSendId { get; set; }

    /// <summary>The address at send time, snapshotted rather than looked up later.</summary>
    public string EmailAddress { get; set; } = default!;

    public string? ContactNameSnapshot { get; set; }
    public string RecipientType { get; set; } = Hermes.EFModels.RecipientType.To;

    public EmailSend? Send { get; set; }
}

public class EmailSendDocument
{
    public int Id { get; set; }
    public int EmailSendId { get; set; }
    public int ShipmentDocumentId { get; set; }

    public EmailSend? Send { get; set; }
    public ShipmentDocument? Document { get; set; }
}

/// <summary>
/// One significant document or transaction event, per <c>SQL\v1.5</c>.
/// </summary>
/// <remarks>
/// Append-only. Rows are written in the same unit of work as the change they describe,
/// so an event cannot exist for something that did not happen and vice versa. Nothing
/// updates or deletes a row here - there is deliberately no ModifiedOn.
/// </remarks>
public class AuditEvent
{
    public int Id { get; set; }

    /// <summary>Null only where no transaction exists yet, such as a failed lookup.</summary>
    public int? PacketId { get; set; }

    public string EventType { get; set; } = default!;

    public int? DocumentTypeId { get; set; }
    public int? ShipmentDocumentId { get; set; }
    public int? EmailSendId { get; set; }

    /// <summary>Success, Failed or Rejected. Null where the event has no outcome.</summary>
    public string? Result { get; set; }

    /// <summary>"Comments where applicable" - file name, reason, transition, recipients.</summary>
    public string? Detail { get; set; }

    public DateTime OccurredOn { get; set; }

    /// <summary>A Windows account, or <see cref="AuditActor.System"/>.</summary>
    public string ActedBy { get; set; } = default!;

    public ShipmentPacket? Packet { get; set; }
    public DocumentType? DocumentType { get; set; }
    public ShipmentDocument? Document { get; set; }
    public EmailSend? Send { get; set; }
}

/// <summary>
/// One document requirement set aside for one shipment, per <c>SQL\v1.8</c>.
/// </summary>
/// <remarks>
/// Scoped to a packet, never to a customer: changing what a customer requires is
/// configuration and belongs to Customer Service. A waiver says only that this shipment
/// goes without, and says nothing about the next one.
/// </remarks>
public class PacketRequirementWaiver
{
    public int Id { get; set; }
    public int PacketId { get; set; }
    public int DocumentTypeId { get; set; }

    public string Reason { get; set; } = default!;

    /// <summary>The particulars - a reference, a person, an agreement. Optional.</summary>
    public string? Note { get; set; }

    public DateTime WaivedOn { get; set; }
    public string WaivedBy { get; set; } = default!;

    /// <summary>False once revoked. The row stays so the history reads correctly.</summary>
    public bool IsActive { get; set; } = true;

    public DateTime? RevokedOn { get; set; }
    public string? RevokedBy { get; set; }

    public ShipmentPacket? Packet { get; set; }
    public DocumentType? DocumentType { get; set; }
}

/// <summary>The values <c>CK_PacketRequirementWaiver_Reason</c> permits.</summary>
public static class WaiverReason
{
    public const string NotApplicable = "NotApplicable";
    public const string SuppliedDirectly = "SuppliedDirectly";
    public const string CustomerConfirmed = "CustomerConfirmed";
    public const string ByAgreement = "ByAgreement";
    public const string Other = "Other";

    public static readonly string[] All =
        [NotApplicable, SuppliedDirectly, CustomerConfirmed, ByAgreement, Other];

    /// <summary>Wording for the screens, so a raw code is never shown.</summary>
    public static string Describe(string reason) => reason switch
    {
        NotApplicable => "Not applicable to this shipment",
        SuppliedDirectly => "Supplied to the customer directly",
        CustomerConfirmed => "Customer confirmed not required",
        ByAgreement => "Waived by agreement",
        Other => "Other",
        _ => reason
    };
}

/// <summary>The values <c>CK_AuditEvent_EventType</c> permits.</summary>
public static class AuditEventType
{
    public const string TransactionCreated = "TransactionCreated";
    public const string TrackingNumbersAdded = "TrackingNumbersAdded";
    public const string DocumentUploaded = "DocumentUploaded";
    public const string DocumentReplaced = "DocumentReplaced";
    public const string DocumentRemoved = "DocumentRemoved";
    public const string UploadRejected = "UploadRejected";

    /// <summary>
    /// A Red/Yellow/Green transition. Recorded because the column holds only the latest
    /// value, so without this there is no way to tell a packet that was always Green
    /// from one that drifted back to Yellow and returned.
    /// </summary>
    public const string DocumentStatusChanged = "DocumentStatusChanged";

    public const string DistributionSent = "DistributionSent";
    public const string DistributionFailed = "DistributionFailed";
    public const string DistributionBlocked = "DistributionBlocked";

    /// <summary>A required document set aside for this shipment. See <c>SQL\v1.8</c>.</summary>
    public const string RequirementWaived = "RequirementWaived";

    public const string RequirementWaiverRevoked = "RequirementWaiverRevoked";

    public static readonly string[] All =
    [
        TransactionCreated, TrackingNumbersAdded, DocumentUploaded, DocumentReplaced,
        DocumentRemoved, UploadRejected, DocumentStatusChanged, DistributionSent,
        DistributionFailed, DistributionBlocked, RequirementWaived, RequirementWaiverRevoked
    ];

    /// <summary>Wording for the history panel, so the screen never shows a raw code.</summary>
    public static string Describe(string eventType) => eventType switch
    {
        TransactionCreated => "Transaction created",
        TrackingNumbersAdded => "Tracking numbers added",
        DocumentUploaded => "Document uploaded",
        DocumentReplaced => "Document replaced",
        DocumentRemoved => "Document removed",
        UploadRejected => "Upload rejected",
        DocumentStatusChanged => "Status changed",
        DistributionSent => "Sent to customer",
        DistributionFailed => "Send failed",
        DistributionBlocked => "Send blocked",
        RequirementWaived => "Marked not required",
        RequirementWaiverRevoked => "Required again",
        _ => eventType
    };
}

/// <summary>The values <c>CK_AuditEvent_Result</c> permits.</summary>
public static class AuditResult
{
    public const string Success = "Success";
    public const string Failed = "Failed";
    public const string Rejected = "Rejected";
}

public static class AuditActor
{
    /// <summary>Anything not initiated by a person - a sync, a retry, a scheduled task.</summary>
    public const string System = "System";
}

/// <summary>
/// An operator-editable setting, held per environment because the database is.
/// </summary>
/// <remarks>
/// For values a person changes while the application is running, which is a different
/// thing from configuration. appsettings and the app pool environment hold what an
/// environment IS - its database, its Syteline instance, its mail host - and changing
/// those is a deployment. This table holds what someone decides from the Admin screen
/// without one.
///
/// Deliberately a narrow key/value table and not a general bag: every key is declared in
/// <see cref="AppSettingKey"/>, so what exists is greppable rather than discovered by
/// reading the data.
/// </remarks>
public class AppSetting
{
    public string SettingKey { get; set; } = default!;

    /// <summary>Null means "not set" - the caller falls back to configuration.</summary>
    public string? SettingValue { get; set; }

    public DateTime ModifiedOn { get; set; }
    public string ModifiedBy { get; set; } = default!;
}

/// <summary>The keys <see cref="AppSetting"/> is allowed to hold.</summary>
public static class AppSettingKey
{
    /// <summary>
    /// Mailbox every outgoing message is diverted to, overriding Email:RedirectAllTo.
    /// </summary>
    /// <remarks>
    /// Honoured only in Local and Development, enforced in DistributionService rather than
    /// here - a redirect that reached a deployed environment would quietly divert every
    /// customer's documents to one inbox.
    /// </remarks>
    public const string EmailRedirectAllTo = "Email:RedirectAllTo";
}

/// <summary>
/// One page shown, or one use of a feature that leaves no other trace. Feeds the visit
/// figures on Admin &gt; Metrics.
/// </summary>
/// <remarks>
/// Shipment figures on that tab come from the shipment tables, so sending a packet or
/// uploading a document needs no event here - recording it twice would invite the two
/// counts to disagree.
/// </remarks>
public class UsageEvent
{
    public long Id { get; set; }
    public DateTime OccurredOn { get; set; }

    /// <summary>The Windows account, e.g. HQ_Security\jsmith.</summary>
    public string UserName { get; set; } = default!;

    /// <summary>The visit: one Blazor circuit, from opening Hermes in a tab to closing it.</summary>
    public Guid VisitId { get; set; }

    /// <summary>One of <see cref="UsageEventType"/>.</summary>
    public string EventType { get; set; } = default!;

    /// <summary>A page path with ids folded out (/shipment/{id}), or a feature name.</summary>
    public string Name { get; set; } = default!;
}

/// <summary>The values <c>CK_UsageEvent_EventType</c> permits.</summary>
public static class UsageEventType
{
    public const string PageView = "PageView";
    public const string Feature = "Feature";
}

/// <summary>
/// One applied bulk import file, and the journal that lets it be undone.
/// </summary>
/// <remarks>
/// Only files that changed something are recorded. Undo marks the batch rather than
/// deleting it, so the history keeps showing what was loaded and who took it back.
/// </remarks>
public class ImportBatch
{
    public int Id { get; set; }

    /// <summary>As the browser reported it. Null when the caller did not say.</summary>
    public string? FileName { get; set; }

    /// <summary>
    /// UTC, to the millisecond. Every row the import wrote carries exactly this value as
    /// its CreatedOn or ModifiedOn, which is how undo tells an untouched row from one
    /// changed since.
    /// </summary>
    public DateTime ImportedOn { get; set; }

    public string ImportedBy { get; set; } = default!;
    public int Scopes { get; set; }
    public DateTime? UndoneOn { get; set; }
    public string? UndoneBy { get; set; }

    public List<ImportBatchChange> Changes { get; set; } = [];
}

/// <summary>
/// One row an import created or changed, with what it held before, so undo can put it back.
/// </summary>
/// <remarks>
/// Exactly one of <see cref="RequirementId"/> and <see cref="ContactId"/> is set
/// (<c>CK_ImportBatchChange_OneTarget</c>). The Previous columns are null for a row
/// the import created - there was no earlier state to return to.
/// </remarks>
public class ImportBatchChange
{
    public int Id { get; set; }
    public int ImportBatchId { get; set; }
    public int? RequirementId { get; set; }
    public int? ContactId { get; set; }

    /// <summary>One of <see cref="ImportBatchChangeType"/>.</summary>
    public string Change { get; set; } = default!;

    public bool? PreviousIsActive { get; set; }
    public bool? PreviousIsRequired { get; set; }
    public string? PreviousRecipientType { get; set; }
    public string? PreviousContactName { get; set; }

    public CustomerDocumentRequirement? Requirement { get; set; }
    public CustomerContact? Contact { get; set; }
}

/// <summary>The values <c>CK_ImportBatchChange_Change</c> permits.</summary>
public static class ImportBatchChangeType
{
    public const string Created = "Created";
    public const string Updated = "Updated";
    public const string Reactivated = "Reactivated";
}
