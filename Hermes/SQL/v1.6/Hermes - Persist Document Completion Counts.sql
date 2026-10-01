/**********************************************************************************
    Hermes v1.6 - persist the document completion counts

    Run on the Hermes database, after v1.5.

    TWO COLUMNS, SO THE DASHBOARD GRID CAN SHOW "3 of 5".

    SRS R14 requires the transaction grid to carry a required-document completion
    count. That number cannot be produced by a query. Working out how many documents
    a packet requires means resolving the customer configuration scope - most
    specific of (site + ship-to), (site), (ship-to), (customer) wins outright and
    REPLACES the broader one rather than merging with it - and that precedence rule
    lives in ChecklistService, in memory. There is no join that reproduces it.

    The alternative is rebuilding one checklist per grid row. Each checklist reads
    requirements, contacts and documents, so a fifty-row page becomes a hundred and
    fifty queries. That does not survive a real dashboard.

    So the counts are stored, exactly as DocumentStatus already is, and for the same
    reason. They are maintained in the same place and at the same moments:
    PacketStatusService.RefreshAsync, which runs when a packet is opened, when a
    document is uploaded or removed, and when a send is attempted.

    WHAT THEY MEAN.

        RequiredDocumentCount   how many document types the customer's configuration
                                marks as required for this packet's scope
        SuppliedDocumentCount   how many of those required types have at least one
                                live file attached

    SuppliedDocumentCount counts REQUIREMENTS SATISFIED, not files. A certificate of
    conformance running to five sheets satisfies one requirement, and a grid reading
    "5 of 2" would be nonsense. It also never exceeds RequiredDocumentCount, so an
    optional document that was supplied anyway does not inflate it.

    DRIFT. Like DocumentStatus, these can fall behind if customer configuration
    changes underneath a packet nobody then opens. They are corrected the next time
    anything touches the packet. The same known gap, with the same place to close it -
    the customer configuration screen - and nothing new is introduced here.

    BACKFILL IS ZERO, DELIBERATELY. The counts cannot be derived in SQL for the
    reason above, so every existing row starts at 0 of 0 and is corrected the first
    time the packet is opened. A wrong number would be worse than an obviously
    unpopulated one.

    Re-runnable: every change is guarded.
**********************************************************************************/

USE [Hermes]
GO

SET NOCOUNT ON;
GO

----------------------------------------------------------------------------------
-- 1. The columns.
----------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.ShipmentPacket', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.columns
                   WHERE object_id = OBJECT_ID(N'dbo.ShipmentPacket')
                     AND name = N'RequiredDocumentCount')
BEGIN
    ALTER TABLE dbo.ShipmentPacket
        ADD RequiredDocumentCount INT NOT NULL
            CONSTRAINT DF_ShipmentPacket_RequiredDocumentCount DEFAULT (0);
    PRINT 'Added dbo.ShipmentPacket.RequiredDocumentCount';
END
GO

IF OBJECT_ID(N'dbo.ShipmentPacket', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.columns
                   WHERE object_id = OBJECT_ID(N'dbo.ShipmentPacket')
                     AND name = N'SuppliedDocumentCount')
BEGIN
    ALTER TABLE dbo.ShipmentPacket
        ADD SuppliedDocumentCount INT NOT NULL
            CONSTRAINT DF_ShipmentPacket_SuppliedDocumentCount DEFAULT (0);
    PRINT 'Added dbo.ShipmentPacket.SuppliedDocumentCount';
END
GO

----------------------------------------------------------------------------------
-- 2. Neither can be negative, and supplied can never exceed required. Both are
--    written by one method, so this guards a future caller rather than today's.
----------------------------------------------------------------------------------
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints
               WHERE name = N'CK_ShipmentPacket_DocumentCounts')
BEGIN
    ALTER TABLE dbo.ShipmentPacket
        ADD CONSTRAINT CK_ShipmentPacket_DocumentCounts
            CHECK (RequiredDocumentCount >= 0
                   AND SuppliedDocumentCount >= 0
                   AND SuppliedDocumentCount <= RequiredDocumentCount);
    PRINT 'Created CK_ShipmentPacket_DocumentCounts';
END
GO

PRINT 'Hermes v1.6 schema complete.';
GO
