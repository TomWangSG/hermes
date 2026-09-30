/**********************************************************************************
    Hermes v1.4 - separate document-package status from transmission status

    Run on the Hermes database, after v1.3.

    ONE COLUMN BECOMES TWO, because it was answering two questions at once.

    ShipmentPacket.Status carried AwaitingDocuments, ReadyToSend, Sent, SendFailed
    and Cancelled. Those values mix "are the documents collected?" with "has the mail
    gone out?", and the two are independent: a packet can be complete and unsent, or
    incomplete and never sent, or complete and half-sent.

    SRS R14 states twice that the two are tracked and displayed independently, and
    the dashboard cannot be built without it. "Complete but not yet sent" is both a
    required filter and a required KPI, and under the old column it was
    inexpressible - Sent and SendFailed both imply completeness without recording it,
    and AwaitingDocuments says nothing about whether a send was ever attempted.

    DocumentStatus is the Red / Yellow / Green model from R10. The SRS defines Red
    and Yellow so that they overlap - a packet with missing documents satisfies both
    - and notes the rule may be refined. The rule adopted here, confirmed with the
    business:

        Green   every required document is present; ready to distribute
        Yellow  documents still to upload - the shipping technician's own work
        Red     the technician cannot finish it alone: no customer configuration,
                nothing configured as required, or a required document with no
                recipient. Red always means somebody else must act.

    That makes the dashboard's Red count a count of escalations rather than a count
    of open work.

    TransmissionStatus carries NotSent, Sent, PartiallySent and Failed. PartiallySent
    is not in the SRS but is a real outcome: recipients are grouped by the documents
    they are entitled to, so one send produces several messages and some can succeed
    while others fail. Recording that as Failed would hide the fact that part of the
    customer's paperwork already went out, which matters before anyone resends.

    TWO VALUES ARE DROPPED. ReadyToSend and Cancelled are declared in v1.0 and
    rendered on screen, but nothing in the application has ever written either one.
    No row loses data. Cancelling a shipment, if it is ever wanted, should arrive as
    a deliberate feature with its own rules - who may cancel, whether it can be
    undone, what becomes of the uploaded documents.

    MIGRATION. Existing rows are mapped by what the old value actually implied:

        AwaitingDocuments  ->  Yellow  / NotSent
        ReadyToSend        ->  Green   / NotSent
        Sent               ->  Green   / Sent
        SendFailed         ->  Green   / Failed
        Cancelled          ->  Yellow  / NotSent

    AwaitingDocuments becomes Yellow rather than Red because the old value cannot
    distinguish "still uploading" from "blocked". Yellow is the safer default: it
    under-reports escalations rather than inventing them, and the application
    recalculates the real value the next time the packet is opened or a document
    changes.

    THE OLD COLUMN IS DROPPED. Keeping it would leave two sources of truth, and
    every query written against it from here would be wrong. Hermes is not yet
    deployed, so no production data is at stake; the mapping above is printed as the
    script runs.

    Re-runnable: every change is guarded.
**********************************************************************************/

USE [Hermes]
GO

SET NOCOUNT ON;
GO

----------------------------------------------------------------------------------
-- 1. The two new columns. Nullable first so the migration can fill them.
----------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.ShipmentPacket', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.columns
                   WHERE object_id = OBJECT_ID(N'dbo.ShipmentPacket')
                     AND name = N'DocumentStatus')
BEGIN
    ALTER TABLE dbo.ShipmentPacket ADD DocumentStatus NVARCHAR(10) NULL;
    PRINT 'Added dbo.ShipmentPacket.DocumentStatus';
END
GO

IF OBJECT_ID(N'dbo.ShipmentPacket', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.columns
                   WHERE object_id = OBJECT_ID(N'dbo.ShipmentPacket')
                     AND name = N'TransmissionStatus')
BEGIN
    ALTER TABLE dbo.ShipmentPacket ADD TransmissionStatus NVARCHAR(20) NULL;
    PRINT 'Added dbo.ShipmentPacket.TransmissionStatus';
END
GO

----------------------------------------------------------------------------------
-- 2. Migrate from the old column, if it is still there.
----------------------------------------------------------------------------------
IF EXISTS (SELECT 1 FROM sys.columns
           WHERE object_id = OBJECT_ID(N'dbo.ShipmentPacket') AND name = N'Status')
BEGIN
    EXEC sp_executesql N'
        UPDATE dbo.ShipmentPacket
           SET DocumentStatus = CASE Status
                                    WHEN N''ReadyToSend'' THEN N''Green''
                                    WHEN N''Sent''        THEN N''Green''
                                    WHEN N''SendFailed''  THEN N''Green''
                                    ELSE N''Yellow''
                                END,
               TransmissionStatus = CASE Status
                                    WHEN N''Sent''       THEN N''Sent''
                                    WHEN N''SendFailed'' THEN N''Failed''
                                    ELSE N''NotSent''
                                END
         WHERE DocumentStatus IS NULL OR TransmissionStatus IS NULL;';

    PRINT CONCAT('Migrated ', @@ROWCOUNT, ' packet(s) from the old Status column');
END
ELSE
BEGIN
    -- The column is already gone, so this is a re-run. Anything still NULL is a row
    -- inserted between the two runs; Yellow/NotSent is the same safe default.
    UPDATE dbo.ShipmentPacket
       SET DocumentStatus = ISNULL(DocumentStatus, N'Yellow'),
           TransmissionStatus = ISNULL(TransmissionStatus, N'NotSent')
     WHERE DocumentStatus IS NULL OR TransmissionStatus IS NULL;

    PRINT 'Old Status column already removed - defaulted any unset rows';
END
GO

----------------------------------------------------------------------------------
-- 3. Tighten to NOT NULL and constrain the permitted values.
----------------------------------------------------------------------------------
IF EXISTS (SELECT 1 FROM sys.columns
           WHERE object_id = OBJECT_ID(N'dbo.ShipmentPacket')
             AND name = N'DocumentStatus' AND is_nullable = 1)
   AND NOT EXISTS (SELECT 1 FROM dbo.ShipmentPacket WHERE DocumentStatus IS NULL)
BEGIN
    ALTER TABLE dbo.ShipmentPacket ALTER COLUMN DocumentStatus NVARCHAR(10) NOT NULL;
    PRINT 'dbo.ShipmentPacket.DocumentStatus is now NOT NULL';
END
GO

IF EXISTS (SELECT 1 FROM sys.columns
           WHERE object_id = OBJECT_ID(N'dbo.ShipmentPacket')
             AND name = N'TransmissionStatus' AND is_nullable = 1)
   AND NOT EXISTS (SELECT 1 FROM dbo.ShipmentPacket WHERE TransmissionStatus IS NULL)
BEGIN
    ALTER TABLE dbo.ShipmentPacket ALTER COLUMN TransmissionStatus NVARCHAR(20) NOT NULL;
    PRINT 'dbo.ShipmentPacket.TransmissionStatus is now NOT NULL';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.default_constraints
               WHERE name = N'DF_ShipmentPacket_DocumentStatus')
BEGIN
    -- A new packet is Yellow until its checklist is built. It cannot be Green
    -- before anything has been uploaded, and calling it Red would report an
    -- escalation that does not exist.
    ALTER TABLE dbo.ShipmentPacket
        ADD CONSTRAINT DF_ShipmentPacket_DocumentStatus DEFAULT (N'Yellow') FOR DocumentStatus;
    PRINT 'Created DF_ShipmentPacket_DocumentStatus';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.default_constraints
               WHERE name = N'DF_ShipmentPacket_TransmissionStatus')
BEGIN
    ALTER TABLE dbo.ShipmentPacket
        ADD CONSTRAINT DF_ShipmentPacket_TransmissionStatus DEFAULT (N'NotSent') FOR TransmissionStatus;
    PRINT 'Created DF_ShipmentPacket_TransmissionStatus';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.check_constraints
               WHERE name = N'CK_ShipmentPacket_DocumentStatus')
BEGIN
    ALTER TABLE dbo.ShipmentPacket
        ADD CONSTRAINT CK_ShipmentPacket_DocumentStatus
            CHECK (DocumentStatus IN (N'Red', N'Yellow', N'Green'));
    PRINT 'Created CK_ShipmentPacket_DocumentStatus';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.check_constraints
               WHERE name = N'CK_ShipmentPacket_TransmissionStatus')
BEGIN
    ALTER TABLE dbo.ShipmentPacket
        ADD CONSTRAINT CK_ShipmentPacket_TransmissionStatus
            CHECK (TransmissionStatus IN (N'NotSent', N'Sent', N'PartiallySent', N'Failed'));
    PRINT 'Created CK_ShipmentPacket_TransmissionStatus';
END
GO

----------------------------------------------------------------------------------
-- 4. Retire the old column, its constraint and its index.
----------------------------------------------------------------------------------
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_ShipmentPacket_Status')
BEGIN
    ALTER TABLE dbo.ShipmentPacket DROP CONSTRAINT CK_ShipmentPacket_Status;
    PRINT 'Dropped CK_ShipmentPacket_Status';
END
GO

IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ShipmentPacket_Status_CreatedOn')
BEGIN
    DROP INDEX IX_ShipmentPacket_Status_CreatedOn ON dbo.ShipmentPacket;
    PRINT 'Dropped IX_ShipmentPacket_Status_CreatedOn';
END
GO

IF EXISTS (SELECT 1 FROM sys.columns
           WHERE object_id = OBJECT_ID(N'dbo.ShipmentPacket') AND name = N'Status')
BEGIN
    -- Any default constraint has to go first or the drop is refused.
    DECLARE @df SYSNAME = (
        SELECT d.name FROM sys.default_constraints d
        JOIN sys.columns c ON c.object_id = d.parent_object_id
                          AND c.column_id = d.parent_column_id
        WHERE d.parent_object_id = OBJECT_ID(N'dbo.ShipmentPacket') AND c.name = N'Status');

    IF @df IS NOT NULL
        EXEC sp_executesql N'ALTER TABLE dbo.ShipmentPacket DROP CONSTRAINT @n',
                           N'@n SYSNAME', @n = @df;

    ALTER TABLE dbo.ShipmentPacket DROP COLUMN Status;
    PRINT 'Dropped dbo.ShipmentPacket.Status';
END
GO

----------------------------------------------------------------------------------
-- 5. Dashboard filtering, one index per status. R14 filters on either
--    independently, so a single composite over both would serve neither well.
----------------------------------------------------------------------------------
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ShipmentPacket_DocumentStatus_CreatedOn')
BEGIN
    CREATE NONCLUSTERED INDEX IX_ShipmentPacket_DocumentStatus_CreatedOn
        ON dbo.ShipmentPacket (DocumentStatus, CreatedOn DESC)
        INCLUDE (SiteRef, CustNumSnapshot, TransmissionStatus);
    PRINT 'Created IX_ShipmentPacket_DocumentStatus_CreatedOn';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ShipmentPacket_TransmissionStatus_CreatedOn')
BEGIN
    CREATE NONCLUSTERED INDEX IX_ShipmentPacket_TransmissionStatus_CreatedOn
        ON dbo.ShipmentPacket (TransmissionStatus, CreatedOn DESC)
        INCLUDE (SiteRef, CustNumSnapshot, DocumentStatus);
    PRINT 'Created IX_ShipmentPacket_TransmissionStatus_CreatedOn';
END
GO

PRINT 'Hermes v1.4 schema complete.';
GO
