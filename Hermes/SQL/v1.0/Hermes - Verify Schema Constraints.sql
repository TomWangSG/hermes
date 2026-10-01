/**********************************************************************************
    Hermes - schema constraint verification

    Proves the schema enforces the three decisions that were expensive to reach.
    Everything runs inside a transaction that is ROLLED BACK, so this leaves no
    data behind and is safe to run against any environment.

    Run: sqlcmd -S <server> -d Hermes -E -b -i "Hermes - Verify Schema Constraints.sql"

    Expected output: seven PASS lines and no errors.
**********************************************************************************/

USE [Hermes]
GO

-- ANSI_NULLS and QUOTED_IDENTIFIER must be ON to modify a table carrying filtered
-- indexes. sqlcmd defaults QUOTED_IDENTIFIER OFF unless -I is passed, so set it here
-- rather than depending on how the script is invoked. Any tool that writes to these
-- tables needs the same; EF Core sets both ON by default.
SET ANSI_NULLS ON
SET QUOTED_IDENTIFIER ON
SET NOCOUNT ON
SET XACT_ABORT OFF
GO

BEGIN TRANSACTION;

DECLARE @docTypeId INT, @packetA INT, @packetB INT, @docId INT;

INSERT dbo.DocumentType (Code, Name, SortOrder, CreatedBy)
VALUES (N'ZZTEST', N'Verification document type', 0, N'verify');
SET @docTypeId = SCOPE_IDENTITY();

----------------------------------------------------------------------------------
-- 1. The packet grain is the shipment event, so ONE ORDER MAY HAVE SEVERAL
--    PACKETS on different dates. This is the partial-shipment case: 2,451 orders
--    in a twelve-month sample, averaging 34 days apart.
----------------------------------------------------------------------------------
INSERT dbo.ShipmentPacket (SiteRef, OrderNumber, ShipDate, CustNumSnapshot, CustSeqSnapshot, DocumentStatus, TransmissionStatus, CreatedBy)
VALUES (N'ECD', N'MS14145103', '2026-01-14', N'9033656', 23, N'Red', N'NotSent', N'verify');
SET @packetA = SCOPE_IDENTITY();

BEGIN TRY
    INSERT dbo.ShipmentPacket (SiteRef, OrderNumber, ShipDate, CustNumSnapshot, CustSeqSnapshot, DocumentStatus, TransmissionStatus, CreatedBy)
    VALUES (N'ECD', N'MS14145103', '2026-03-11', N'9033656', 23, N'Red', N'NotSent', N'verify');
    SET @packetB = SCOPE_IDENTITY();
    PRINT 'PASS 1: same order on a later ship date creates a second packet (partial shipment).';
END TRY
BEGIN CATCH
    PRINT 'FAIL 1: partial shipment rejected - ' + ERROR_MESSAGE();
END CATCH

----------------------------------------------------------------------------------
-- 2. ...but the SAME shipment event cannot be created twice.
----------------------------------------------------------------------------------
BEGIN TRY
    INSERT dbo.ShipmentPacket (SiteRef, OrderNumber, ShipDate, CustNumSnapshot, CustSeqSnapshot, DocumentStatus, TransmissionStatus, CreatedBy)
    VALUES (N'ECD', N'MS14145103', '2026-01-14', N'9033656', 23, N'Red', N'NotSent', N'verify');
    PRINT 'FAIL 2: duplicate shipment event was allowed.';
END TRY
BEGIN CATCH
    PRINT 'PASS 2: duplicate shipment event rejected.';
END CATCH

----------------------------------------------------------------------------------
-- 3. Time of day must not split a packet. Grouping is at date precision, which is
--    why ShipDate is DATE and not DATETIME2.
----------------------------------------------------------------------------------
BEGIN TRY
    INSERT dbo.ShipmentPacket (SiteRef, OrderNumber, ShipDate, CustNumSnapshot, CustSeqSnapshot, DocumentStatus, TransmissionStatus, CreatedBy)
    VALUES (N'ECD', N'MS14145103', '2026-01-14T15:37:08', N'9033656', 23, N'Red', N'NotSent', N'verify');
    PRINT 'FAIL 3: a same-day, different-time shipment created a second packet.';
END TRY
BEGIN CATCH
    PRINT 'PASS 3: same day at a different time collapses into one packet.';
END CATCH

----------------------------------------------------------------------------------
-- 4. One packet may ship under several tracking numbers (same-day multi-package).
----------------------------------------------------------------------------------
INSERT dbo.PacketTrackingNumber (PacketId, TrackingNumber, ShipCode) VALUES
    (@packetA, N'471692157058', N'FXIP'),
    (@packetA, N'466955629023', N'FXIP');
PRINT 'PASS 4: one packet accepts several tracking numbers (multi-package).';

----------------------------------------------------------------------------------
-- 5. ...and one tracking number may point at several packets. About 2% of real
--    tracking numbers cover more than one order, so this must NOT be unique.
----------------------------------------------------------------------------------
BEGIN TRY
    INSERT dbo.PacketTrackingNumber (PacketId, TrackingNumber, ShipCode)
    VALUES (@packetB, N'471692157058', N'FXIP');
    PRINT 'PASS 5: one tracking number may cover several packets (consolidated shipment).';
END TRY
BEGIN CATCH
    PRINT 'FAIL 5: consolidated shipment rejected - ' + ERROR_MESSAGE();
END CATCH

----------------------------------------------------------------------------------
-- 6. SEVERAL files of the same document type per packet.
--
--    This rule was inverted during development. The first design allowed one file
--    per type, which broke the moment a shipment needed two certificates of
--    analysis - one per lot. A requirement is satisfied by one or more documents,
--    so the uniqueness is on the requirement being met, not on the file.
----------------------------------------------------------------------------------
INSERT dbo.ShipmentDocument
    (PacketId, DocumentTypeId, OriginalFileName, StoredFileName, StoredPath, FileExtension, ContentType, FileSizeBytes, UploadedBy)
VALUES
    (@packetA, @docTypeId, N'coc.pdf', N'coc_1.pdf', N'9033656\ECD-MS14145103-20260114\coc_1.pdf', N'.pdf', N'application/pdf', 1024, N'verify');
SET @docId = SCOPE_IDENTITY();

BEGIN TRY
    INSERT dbo.ShipmentDocument
        (PacketId, DocumentTypeId, OriginalFileName, StoredFileName, StoredPath, FileExtension, ContentType, FileSizeBytes, UploadedBy)
    VALUES
        (@packetA, @docTypeId, N'coc-again.pdf', N'coc_2.pdf', N'9033656\ECD-MS14145103-20260114\coc_2.pdf', N'.pdf', N'application/pdf', 2048, N'verify');
    PRINT 'PASS 6: a second active file of the same document type is accepted.';
END TRY
BEGIN CATCH
    PRINT 'FAIL 6: a second file of the same type was rejected - ' + ERROR_MESSAGE();
END CATCH

----------------------------------------------------------------------------------
-- 7. ...but replacing one still works, because the index is filtered on IsDeleted.
----------------------------------------------------------------------------------
UPDATE dbo.ShipmentDocument
SET IsDeleted = 1, DeletedOn = SYSUTCDATETIME(), DeletedBy = N'verify'
WHERE Id = @docId;

BEGIN TRY
    INSERT dbo.ShipmentDocument
        (PacketId, DocumentTypeId, OriginalFileName, StoredFileName, StoredPath, FileExtension, ContentType, FileSizeBytes, UploadedBy)
    VALUES
        (@packetA, @docTypeId, N'coc-corrected.pdf', N'coc_3.pdf', N'9033656\ECD-MS14145103-20260114\coc_3.pdf', N'.pdf', N'application/pdf', 3072, N'verify');
    PRINT 'PASS 7: replacing a document works once the previous one is soft-deleted.';
END TRY
BEGIN CATCH
    PRINT 'FAIL 7: replacement blocked - ' + ERROR_MESSAGE();
END CATCH

ROLLBACK TRANSACTION;

PRINT '';
PRINT 'Rolled back - no test data remains.';
GO

-- Confirm nothing was left behind.
SELECT
    (SELECT COUNT(*) FROM dbo.ShipmentPacket)       AS packets,
    (SELECT COUNT(*) FROM dbo.PacketTrackingNumber) AS tracking_numbers,
    (SELECT COUNT(*) FROM dbo.ShipmentDocument)     AS documents,
    (SELECT COUNT(*) FROM dbo.DocumentType)         AS document_types;
GO
