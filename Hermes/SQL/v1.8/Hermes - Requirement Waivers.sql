/**********************************************************************************
    Hermes v1.8 - "Not required for this shipment"

    Run on the Hermes database, after v1.7.

    ONE TABLE AND TWO AUDIT EVENT TYPES.

    SRS R11 allows an authorised user to mark a required document as not required for
    a particular shipment, and leaves the authorisation and reason rules TBD. Those
    are now settled with the business:

        WHO     Shipping and Administrators - the same people who can send the
                packet. The technician working the shipment can unblock it
                themselves, because a customer or forwarder is usually waiting and
                the reason is known only to them. The control is the record, not a
                gate: every waiver names who, when and why, and stays on the packet.

        WHY     A reason from a fixed list, plus an optional note. A list rather than
                free text so waivers can be counted - "how often do we skip the SDS,
                and why" is a question worth being able to answer without reading
                every comment by hand.

        EFFECT  A waived requirement stops blocking, so the packet can reach Green
                and be sent. Green means "ready to send", and a waiver is a decision
                already taken rather than outstanding work.

    PER SHIPMENT, NOT PER CUSTOMER. This is deliberately not a way to change what a
    customer requires - that is customer configuration, owned by Customer Service.
    A waiver applies to one packet and one document type and says nothing about the
    next shipment.

    NOTHING IS DELETED. A waiver can be revoked, which deactivates it and restores
    the requirement; the row stays so the history reads correctly. The filtered
    unique index permits many revoked waivers and only one live one per requirement,
    which is the same shape as CustomerContact.

    Re-runnable: every change is guarded.
**********************************************************************************/

USE [Hermes]
GO

SET NOCOUNT ON;
GO

----------------------------------------------------------------------------------
-- PacketRequirementWaiver - one live row per packet and document type
----------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.PacketRequirementWaiver', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PacketRequirementWaiver
    (
        Id              INT             IDENTITY(1,1) NOT NULL,
        PacketId        INT             NOT NULL,
        DocumentTypeId  INT             NOT NULL,

        Reason          NVARCHAR(40)    NOT NULL,

        -- Optional, and the only free text here. The list above carries the meaning;
        -- this carries the particulars - a reference, a person, an agreement.
        Note            NVARCHAR(500)   NULL,

        WaivedOn        DATETIME2(3)    NOT NULL
            CONSTRAINT DF_PacketRequirementWaiver_WaivedOn DEFAULT (SYSUTCDATETIME()),
        WaivedBy        NVARCHAR(100)   NOT NULL,

        -- Revoking restores the requirement. The row stays either way.
        IsActive        BIT             NOT NULL
            CONSTRAINT DF_PacketRequirementWaiver_IsActive DEFAULT (1),
        RevokedOn       DATETIME2(3)    NULL,
        RevokedBy       NVARCHAR(100)   NULL,

        CONSTRAINT PK_PacketRequirementWaiver PRIMARY KEY CLUSTERED (Id),

        CONSTRAINT FK_PacketRequirementWaiver_Packet FOREIGN KEY (PacketId)
            REFERENCES dbo.ShipmentPacket (Id),
        CONSTRAINT FK_PacketRequirementWaiver_DocumentType FOREIGN KEY (DocumentTypeId)
            REFERENCES dbo.DocumentType (Id),

        CONSTRAINT CK_PacketRequirementWaiver_Reason CHECK (Reason IN (
            N'NotApplicable',
            N'SuppliedDirectly',
            N'CustomerConfirmed',
            N'ByAgreement',
            N'Other'
        )),

        -- A revoked waiver must say when and by whom; a live one must not pretend to.
        CONSTRAINT CK_PacketRequirementWaiver_Revocation CHECK (
            (IsActive = 1 AND RevokedOn IS NULL AND RevokedBy IS NULL)
            OR
            (IsActive = 0 AND RevokedOn IS NOT NULL AND RevokedBy IS NOT NULL))
    );
    PRINT 'Created dbo.PacketRequirementWaiver';
END
ELSE
BEGIN
    PRINT 'dbo.PacketRequirementWaiver already exists - no change';
END
GO

----------------------------------------------------------------------------------
-- One LIVE waiver per requirement. Filtered, so a requirement can be waived,
-- restored and waived again without the history getting in the way.
----------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.PacketRequirementWaiver', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_PacketRequirementWaiver_Active')
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_PacketRequirementWaiver_Active
        ON dbo.PacketRequirementWaiver (PacketId, DocumentTypeId)
        WHERE IsActive = 1;
    PRINT 'Created UX_PacketRequirementWaiver_Active';
END
GO

-- The checklist loads every waiver for one packet on every build.
IF OBJECT_ID(N'dbo.PacketRequirementWaiver', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_PacketRequirementWaiver_Packet')
BEGIN
    CREATE NONCLUSTERED INDEX IX_PacketRequirementWaiver_Packet
        ON dbo.PacketRequirementWaiver (PacketId)
        INCLUDE (DocumentTypeId, Reason, IsActive);
    PRINT 'Created IX_PacketRequirementWaiver_Packet';
END
GO

----------------------------------------------------------------------------------
-- Two more audit event types. Waiving and restoring are exactly the kind of
-- decision the trail exists to record, and CK_AuditEvent_EventType is a closed
-- list, so it has to be replaced rather than added to.
----------------------------------------------------------------------------------
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_AuditEvent_EventType')
   AND NOT EXISTS (SELECT 1 FROM sys.check_constraints
                   WHERE name = N'CK_AuditEvent_EventType'
                     AND definition LIKE '%RequirementWaived%')
BEGIN
    ALTER TABLE dbo.AuditEvent DROP CONSTRAINT CK_AuditEvent_EventType;

    ALTER TABLE dbo.AuditEvent
        ADD CONSTRAINT CK_AuditEvent_EventType CHECK (EventType IN (
            N'TransactionCreated',
            N'TrackingNumbersAdded',
            N'DocumentUploaded',
            N'DocumentReplaced',
            N'DocumentRemoved',
            N'UploadRejected',
            N'DocumentStatusChanged',
            N'DistributionSent',
            N'DistributionFailed',
            N'DistributionBlocked',
            N'RequirementWaived',
            N'RequirementWaiverRevoked'
        ));

    PRINT 'Extended CK_AuditEvent_EventType with the waiver events';
END
ELSE
BEGIN
    PRINT 'CK_AuditEvent_EventType already covers the waiver events - no change';
END
GO

PRINT 'Hermes v1.8 schema complete.';
GO
