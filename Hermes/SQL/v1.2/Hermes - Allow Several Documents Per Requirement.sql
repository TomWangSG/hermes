/**********************************************************************************
    Hermes v1.2 - several documents per requirement

    Run on the Hermes database, after v1.1.

    ONE CHANGE, AND IT IS A RELAXATION.

    v1.0 enforced one live file per packet + document type with a filtered unique
    index, UX_ShipmentDocument_OnePerType. That turned out to be wrong for the real
    cases:

      * a certificate of conformance that runs to several scanned sheets;
      * one commercial invoice per pallet on a consolidated shipment;
      * a packing slip plus the signed proof of delivery that belongs with it.

    Technicians were merging PDFs by hand or dropping pages - exactly the loss of
    paperwork Hermes exists to prevent. The index is therefore replaced by a
    NON-UNIQUE index on the same columns, which keeps the checklist lookup covered
    while allowing many rows.

    What does NOT change:

      * Replacement still soft-deletes and still sets ReplacedByDocumentId, so the
        audit chain is intact. It is now per FILE rather than per requirement.
      * Files on disk are never removed.
      * A requirement counts as supplied when it has at least one live file, so
        "complete" keeps the meaning it already had.

    NOTHING IS REWRITTEN. Dropping a unique index cannot invalidate existing rows -
    every row that satisfied the stricter rule satisfies the looser one. There is no
    data migration and no backfill.

    IRREVERSIBLE IN PRACTICE. Once a second file exists on any requirement the old
    unique index can no longer be created, so rolling back means deciding which file
    to keep. Note it on the change record.

    Re-runnable: every change is guarded.
**********************************************************************************/

USE [Hermes]
GO

SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO

----------------------------------------------------------------------------------
-- 1. Drop the one-file-per-type rule
----------------------------------------------------------------------------------
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_ShipmentDocument_OnePerType'
           AND object_id = OBJECT_ID('dbo.ShipmentDocument'))
BEGIN
    DROP INDEX UX_ShipmentDocument_OnePerType ON dbo.ShipmentDocument;
    PRINT 'Dropped UX_ShipmentDocument_OnePerType';
END
ELSE
BEGIN
    PRINT 'UX_ShipmentDocument_OnePerType not present - nothing to drop';
END
GO

----------------------------------------------------------------------------------
-- 2. Keep the lookup covered
--
--    ChecklistService loads every live document for a packet and buckets them by
--    DocumentTypeId. The dropped index was serving that read as well as enforcing
--    the rule; this replaces the read half of its job.
----------------------------------------------------------------------------------
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ShipmentDocument_PacketType'
               AND object_id = OBJECT_ID('dbo.ShipmentDocument'))
BEGIN
    CREATE NONCLUSTERED INDEX IX_ShipmentDocument_PacketType
        ON dbo.ShipmentDocument (PacketId, DocumentTypeId)
        INCLUDE (UploadedOn, ContentHash)
        WHERE IsDeleted = 0;
    PRINT 'Created IX_ShipmentDocument_PacketType';
END
GO

----------------------------------------------------------------------------------
-- 3. Report anything that is now possible but was not before
--
--    Informational only. On a database upgraded in place this prints nothing,
--    because the old index guaranteed there was nothing to print.
----------------------------------------------------------------------------------
IF EXISTS (
    SELECT 1
    FROM dbo.ShipmentDocument
    WHERE IsDeleted = 0
    GROUP BY PacketId, DocumentTypeId
    HAVING COUNT(*) > 1)
BEGIN
    PRINT 'Note: packets already hold more than one live file for a requirement.';
END
GO

PRINT 'Hermes v1.2 complete.';
GO
