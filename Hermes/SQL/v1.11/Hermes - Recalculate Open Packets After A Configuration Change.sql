/**********************************************************************************
    Hermes v1.11 - keep open packets in step with customer configuration

    Run on the Hermes database, after v1.10.

    ONE COLUMN, ONE INDEX, AND ONE CORRECTION.

    ------------------------------------------------------------------ the problem

    DocumentStatus and the two completion counts are STORED on the packet, derived
    from customer configuration. They are recalculated when a packet is opened, when
    a document changes, and when a send is attempted - but nothing recalculates them
    when the CONFIGURATION changes. So between Customer Service adding a requirement
    and somebody next opening a packet, the dashboard is wrong.

    That was invisible while the packet screen was the only reader, because opening a
    packet corrected it on the way in. The dashboard reads the stored value without
    opening anything, which is what made it matter.

    ------------------------------------------------------------------ the rule

    A packet that has been sent is finished, and its status is frozen there. Enforced
    in PacketStatusService: a clean send stops recalculation entirely. Failed and
    PartiallySent do not freeze - somebody is still owed their documents.

    So the fan-out only ever touches OPEN packets, which bounds it to a set that stays
    small no matter how long the application runs.

    ------------------------------------------------------------------ the mechanism

    Marking, not recalculating. A configuration change cannot rebuild a checklist per
    affected packet - that is three queries each, hanging off a toggle on an admin
    screen, and a customer with several hundred open packets would make the screen
    unusable and leave the work half-done on a timeout.

    Instead the change writes a mark: one UPDATE over the affected packets, setting
    StatusStaleOn. Hermes.Sync then picks them up in batches and recalculates them
    properly, recording each transition through the ordinary audit path. The web
    application stays responsive and the correction arrives within a sweep.

    ------------------------------------------------------------------ the correction

    Existing rows are repaired for packets already marked Sent. This is sound rather
    than a guess: distribution refuses to send an incomplete packet, so every packet
    that reached Sent WAS Green at that moment, whatever its stored value says now.
    One row in the development database is currently Red and Sent, from a
    recalculation that ran before this rule existed.

    Re-runnable: every change is guarded, and the correction is idempotent.
**********************************************************************************/

USE [Hermes]
GO

SET NOCOUNT ON;
GO

----------------------------------------------------------------------------------
-- 1. The mark. Null means the stored status is trusted.
----------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.ShipmentPacket', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.columns
                   WHERE object_id = OBJECT_ID(N'dbo.ShipmentPacket')
                     AND name = N'StatusStaleOn')
BEGIN
    ALTER TABLE dbo.ShipmentPacket ADD StatusStaleOn DATETIME2(3) NULL;
    PRINT 'Added dbo.ShipmentPacket.StatusStaleOn';
END
ELSE
BEGIN
    PRINT 'dbo.ShipmentPacket.StatusStaleOn already present - no change';
END
GO

----------------------------------------------------------------------------------
-- 2. The sweeper's query: the oldest marks first, so nothing starves behind a
--    customer whose configuration is edited repeatedly. Filtered, because the
--    marked set is tiny next to the table and only marked rows are ever read.
----------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.ShipmentPacket', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ShipmentPacket_StatusStaleOn')
BEGIN
    CREATE NONCLUSTERED INDEX IX_ShipmentPacket_StatusStaleOn
        ON dbo.ShipmentPacket (StatusStaleOn)
        INCLUDE (CustNumSnapshot, CustSeqSnapshot, SiteRef)
        WHERE StatusStaleOn IS NOT NULL;
    PRINT 'Created IX_ShipmentPacket_StatusStaleOn';
END
GO

----------------------------------------------------------------------------------
-- 3. Repair packets that were restated after they had already been sent.
----------------------------------------------------------------------------------
DECLARE @wrong INT =
    (SELECT COUNT(*) FROM dbo.ShipmentPacket
      WHERE TransmissionStatus = N'Sent' AND DocumentStatus <> N'Green');

IF @wrong > 0
BEGIN
    UPDATE dbo.ShipmentPacket
       SET DocumentStatus = N'Green'
     WHERE TransmissionStatus = N'Sent'
       AND DocumentStatus <> N'Green';

    PRINT CONCAT('Restored ', @wrong, ' sent packet(s) to Green. They could not have '
               + 'been sent otherwise - distribution refuses an incomplete packet.');
END
ELSE
BEGIN
    PRINT 'No sent packet holds a non-Green status - nothing to repair';
END
GO

PRINT 'Hermes v1.11 schema complete.';
GO
