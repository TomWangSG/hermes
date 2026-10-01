using Hermes.EFContexts;
using Hermes.EFModels;

namespace Hermes.Modules.Services;

public interface IPacketStatusService
{
    /// <summary>
    /// The Red / Yellow / Green value a checklist implies. Pure - no database access.
    /// </summary>
    string Derive(Checklist checklist);

    /// <summary>
    /// Recomputes the packet's document status and writes it to the caller's unit of
    /// work, recording the transition. The caller saves. Returns the value written.
    /// </summary>
    /// <param name="actor">
    /// Who to attribute a transition to. Pass the user when their action caused it -
    /// an upload, a removal, a send. Pass <see cref="AuditActor.System"/> when the
    /// recalculation merely discovered a change somebody else caused, such as opening a
    /// packet whose customer configuration moved underneath it.
    /// </param>
    /// <remarks>
    /// <para>
    /// Not saving, for the same reason the status is stored at all: the change that
    /// triggered the recalculation and the new status must commit together, or the
    /// dashboard will show a packet as Yellow whose last required document was uploaded
    /// a moment ago.
    /// </para>
    /// <para>
    /// <b>Callers must save the change that prompted this BEFORE calling.</b> The status
    /// is derived from the checklist, and the checklist is built on its own context, so
    /// it sees only committed data. Refreshing before saving an upload or a removal
    /// rebuilds against the old state and silently leaves the status where it was.
    /// </para>
    /// </remarks>
    Task<string> RefreshAsync(
        HermesContext context, ShipmentPacket packet, string actor, CancellationToken ct = default);
}

/// <summary>
/// Keeps <see cref="ShipmentPacket.DocumentStatus"/> in step with the checklist.
/// </summary>
/// <remarks>
/// <para>
/// The status is stored rather than computed on read because the dashboard aggregates
/// it across every packet, and rebuilding one checklist per row - each of which reads
/// requirements, contacts and documents - would not survive a realistic grid.
/// </para>
/// <para>
/// Storing it means it can drift when customer configuration changes underneath an open
/// packet. SRS R10 requires recalculation "whenever documents or applicable
/// configuration change"; document changes are handled here, and a packet also
/// recalculates whenever it is opened, so drift is corrected the next time anyone looks
/// at it. A configuration change that invalidates packets nobody opens afterwards is a
/// known gap, and the place to close it is the customer configuration screen.
/// </para>
/// </remarks>
public sealed class PacketStatusService(
    IChecklistService checklists,
    IAuditService audit,
    ILogger<PacketStatusService> logger) : IPacketStatusService
{
    public string Derive(Checklist checklist)
    {
        ArgumentNullException.ThrowIfNull(checklist);

        // Red is reserved for conditions the shipping technician cannot clear by
        // uploading. Each of these needs Customer Service.
        if (checklist.ConfigurationMissing)
        {
            return DocumentStatus.Red;
        }

        if (checklist.RequiredCount == 0)
        {
            // Configured, but every document is optional. The packet can never be
            // complete and distribution refuses it, so calling it Green would promise
            // something the Send button will not honour.
            return DocumentStatus.Red;
        }

        if (checklist.Items.Any(i => i.IsRequired && i.HasNoRecipient))
        {
            return DocumentStatus.Red;
        }

        return checklist.IsComplete ? DocumentStatus.Green : DocumentStatus.Yellow;
    }

    public async Task<string> RefreshAsync(
        HermesContext context, ShipmentPacket packet, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(packet);

        // A packet that has been sent is finished, and its status is frozen there.
        //
        // The paperwork went to the customer, complete by the rules that applied that
        // day. Restating it months later because Customer Service added a requirement
        // says something untrue about a closed transaction - and it is what put a
        // dispatched packet on the dashboard reading Blocked.
        //
        // Only a clean send freezes. Failed and PartiallySent both mean somebody is
        // still owed their documents, so those keep tracking the configuration. A sent
        // packet can still be RESENT - SRS R12 requires it - it simply does not change
        // status any more.
        if (packet.TransmissionStatus == TransmissionStatus.Sent)
        {
            return packet.DocumentStatus;
        }

        Checklist checklist = await checklists.BuildAsync(packet, ct).ConfigureAwait(false);
        string derived = Derive(checklist);

        // Written every time rather than only on a transition: a packet can go from
        // 2 of 5 to 3 of 5 without leaving Yellow, and the dashboard grid shows the
        // count. Unchanged values cost nothing - EF writes only what differs.
        // Resolved, not supplied: a waived requirement is dealt with, and a grid reading
        // "2 of 3" for a packet that is complete and sendable would be a puzzle.
        packet.RequiredDocumentCount = checklist.RequiredCount;
        packet.SuppliedDocumentCount = checklist.ResolvedRequiredCount;

        if (packet.DocumentStatus != derived)
        {
            logger.LogInformation(
                "Packet {PacketId} document status {Previous} to {Derived}.",
                packet.Id, packet.DocumentStatus, derived);

            // Recorded here rather than by each caller. This is the only place the value
            // changes, so a transition cannot be missed - including the ones nobody
            // asked for, where a packet turns Yellow again because Customer Service
            // added a requirement underneath it.
            audit.Record(context, new AuditEntry
            {
                PacketId = packet.Id,
                EventType = AuditEventType.DocumentStatusChanged,
                ActedBy = actor,
                Result = AuditResult.Success,
                Detail = $"{packet.DocumentStatus} to {derived}"
                       + (checklist.ConfigurationMissing
                            ? " - no customer configuration"
                            : derived == DocumentStatus.Yellow
                                ? $" - still missing {string.Join(", ", checklist.Missing.Select(i => i.Code))}"
                                : string.Empty)
            });

            packet.DocumentStatus = derived;
        }

        return derived;
    }
}
