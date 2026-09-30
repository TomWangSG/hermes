/**********************************************************************************
    Hermes v1.5 - audit and traceability

    Run on the Hermes database, after v1.4.

    ONE TABLE. It is what SRS 3.1 Audit and Traceability asks for, and what R13
    Transaction History reads from.

    Before this, parts of a packet's past could be reconstructed from ordinary
    columns - who created it, who uploaded a file, who removed one, what was emailed
    - but there was no event log. Three things were simply not recorded:

      * Status changes. A packet reading Green said nothing about when it got there,
        and a packet that went Green, drifted back to Yellow because Customer Service
        added a requirement, then returned to Green looked identical to one that was
        Green all along.
      * Exceptions. A rejected upload - wrong type, too large, a duplicate - did not
        happen as far as the database was concerned, so "why is this shipment still
        open?" had no answer.
      * A readable sequence. Assembling history meant joining four tables and
        interleaving their timestamps by hand.

    WHY A TABLE RATHER THAN MORE COLUMNS. CreatedBy and ModifiedBy record the LATEST
    actor, not the sequence. An audit trail whose earlier entries are overwritten by
    later ones is not an audit trail.

    APPEND ONLY. Nothing updates or deletes a row here, and there is deliberately no
    ModifiedOn: a record that can be edited proves nothing. Enforced by the
    application rather than by permissions, which are granted at the database-role
    level - see SQL\v1.0\Hermes - UserCreationScript.sql if that ever needs
    tightening.

    WRITTEN IN THE SAME TRANSACTION as the change it describes. The application adds
    the event to the same unit of work as the upload, removal, status change or send,
    so the two commit together. An event cannot exist for something that did not
    happen, and nothing can happen without its event.

    NULLABLE PacketId. Most events belong to a packet. A lookup that matched no
    shipment has no packet to hang off and is still worth recording, so the column
    permits NULL rather than forcing a placeholder.

    NO BACKFILL. Events before this script did not happen as far as the log is
    concerned, and inventing them would be worse than the gap. Existing packets have
    no history before their first event after deployment.

    Re-runnable: every change is guarded.
**********************************************************************************/

USE [Hermes]
GO

SET NOCOUNT ON;
GO

----------------------------------------------------------------------------------
-- AuditEvent - one row per significant document or transaction event
----------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.AuditEvent', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.AuditEvent
    (
        Id                  INT             IDENTITY(1,1) NOT NULL,

        -- The Hermes Number the event belongs to. NULL only where no transaction
        -- exists yet, such as a lookup that matched nothing.
        PacketId            INT             NULL,

        EventType           NVARCHAR(40)    NOT NULL,

        -- Which requirement the event concerns, where applicable. Kept even when the
        -- document row is later replaced, so "what happened to the COA" is
        -- answerable across the whole chain.
        DocumentTypeId      INT             NULL,

        -- The specific file, where applicable. Documents are soft-deleted and never
        -- removed, so this reference stays valid for the life of the packet.
        ShipmentDocumentId  INT             NULL,

        -- The specific message, for distribution events.
        EmailSendId         INT             NULL,

        -- Success, Failed or Rejected. NULL where the event has no outcome.
        Result              NVARCHAR(20)    NULL,

        -- The SRS asks for "comments where applicable": the file name, the rejection
        -- reason, the status transition, who a message went to.
        Detail              NVARCHAR(1000)  NULL,

        OccurredOn          DATETIME2(3)    NOT NULL
            CONSTRAINT DF_AuditEvent_OccurredOn DEFAULT (SYSUTCDATETIME()),

        -- A Windows account, or 'System' for anything not user-initiated. The SRS
        -- requires each event to identify the applicable user OR system, and one
        -- column carrying either satisfies that without a second discriminator.
        ActedBy             NVARCHAR(100)   NOT NULL,

        CONSTRAINT PK_AuditEvent PRIMARY KEY CLUSTERED (Id),

        CONSTRAINT FK_AuditEvent_Packet FOREIGN KEY (PacketId)
            REFERENCES dbo.ShipmentPacket (Id),
        CONSTRAINT FK_AuditEvent_DocumentType FOREIGN KEY (DocumentTypeId)
            REFERENCES dbo.DocumentType (Id),
        CONSTRAINT FK_AuditEvent_ShipmentDocument FOREIGN KEY (ShipmentDocumentId)
            REFERENCES dbo.ShipmentDocument (Id),
        CONSTRAINT FK_AuditEvent_EmailSend FOREIGN KEY (EmailSendId)
            REFERENCES dbo.EmailSend (Id),

        -- Constrained rather than free text so the history view can group and filter
        -- reliably. Adding a type is a schema change on purpose: an event nobody
        -- planned for usually belongs to one that already exists.
        CONSTRAINT CK_AuditEvent_EventType CHECK (EventType IN (
            N'TransactionCreated',
            N'TrackingNumbersAdded',
            N'DocumentUploaded',
            N'DocumentReplaced',
            N'DocumentRemoved',
            N'UploadRejected',
            N'DocumentStatusChanged',
            N'DistributionSent',
            N'DistributionFailed',
            N'DistributionBlocked'
        )),

        CONSTRAINT CK_AuditEvent_Result CHECK (
            Result IS NULL OR Result IN (N'Success', N'Failed', N'Rejected'))
    );
    PRINT 'Created dbo.AuditEvent';
END
ELSE
BEGIN
    PRINT 'dbo.AuditEvent already exists - no change';
END
GO

----------------------------------------------------------------------------------
-- The transaction history panel: every event for one packet, newest first.
----------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.AuditEvent', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AuditEvent_Packet_OccurredOn')
BEGIN
    CREATE NONCLUSTERED INDEX IX_AuditEvent_Packet_OccurredOn
        ON dbo.AuditEvent (PacketId, OccurredOn DESC);
    PRINT 'Created IX_AuditEvent_Packet_OccurredOn';
END
GO

----------------------------------------------------------------------------------
-- Administrative views: recent activity across every packet.
----------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.AuditEvent', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AuditEvent_OccurredOn')
BEGIN
    CREATE NONCLUSTERED INDEX IX_AuditEvent_OccurredOn
        ON dbo.AuditEvent (OccurredOn DESC)
        INCLUDE (EventType, ActedBy, PacketId, Result);
    PRINT 'Created IX_AuditEvent_OccurredOn';
END
GO

PRINT 'Hermes v1.5 schema complete.';
GO
