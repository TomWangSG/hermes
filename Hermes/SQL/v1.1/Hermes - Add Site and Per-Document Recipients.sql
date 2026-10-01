/**********************************************************************************
    Hermes v1.1 - site scoping and per-document recipients

    Run on the Hermes database, after v1.0.

    Two changes, both driven by the Hermes_Email_Doc workbook:

    1. SITE IS A SCOPING DIMENSION.
       The workbook keys customer configuration on Site + Customer + Ship-To. Export
       paperwork legitimately differs by shipping origin, so SiteRef is added to both
       configuration tables. NULL means "applies to every site", mirroring how NULL
       CustSeq already means "every ship-to".

    2. RECIPIENTS ARE PER DOCUMENT.
       In the workbook the Packing Slip and the Pro Forma for the same customer and
       ship-to go to different people, and not every contact should receive the whole
       packet. CustomerContact therefore gains DocumentTypeId. NULL means "receives
       every document", which is what the "Email all Shipping Docs, cert, & invoice to:"
       Syteline attribute represents.

    Re-runnable: every change is guarded. Existing rows are unaffected - both tables
    are empty at the time of writing, and the new columns are nullable regardless.
**********************************************************************************/

USE [Hermes]
GO

SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO

----------------------------------------------------------------------------------
-- 1. CustomerDocumentRequirement.SiteRef
----------------------------------------------------------------------------------
IF COL_LENGTH('dbo.CustomerDocumentRequirement', 'SiteRef') IS NULL
BEGIN
    ALTER TABLE dbo.CustomerDocumentRequirement ADD SiteRef NVARCHAR(16) NULL;
    PRINT 'Added CustomerDocumentRequirement.SiteRef';
END
GO

----------------------------------------------------------------------------------
-- 2. CustomerContact.SiteRef and CustomerContact.DocumentTypeId
----------------------------------------------------------------------------------
IF COL_LENGTH('dbo.CustomerContact', 'SiteRef') IS NULL
BEGIN
    ALTER TABLE dbo.CustomerContact ADD SiteRef NVARCHAR(16) NULL;
    PRINT 'Added CustomerContact.SiteRef';
END
GO

IF COL_LENGTH('dbo.CustomerContact', 'DocumentTypeId') IS NULL
BEGIN
    -- Nullable: NULL means this contact receives every document.
    ALTER TABLE dbo.CustomerContact ADD DocumentTypeId INT NULL;
    PRINT 'Added CustomerContact.DocumentTypeId';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_CustomerContact_DocumentType')
BEGIN
    ALTER TABLE dbo.CustomerContact
        ADD CONSTRAINT FK_CustomerContact_DocumentType
        FOREIGN KEY (DocumentTypeId) REFERENCES dbo.DocumentType (Id);
    PRINT 'Added FK_CustomerContact_DocumentType';
END
GO

----------------------------------------------------------------------------------
-- 3. Rebuild the uniqueness rules to include the new dimensions
----------------------------------------------------------------------------------

-- Requirement: one row per site + customer + ship-to + document type.
IF EXISTS (SELECT 1 FROM sys.objects WHERE name = N'UQ_CustomerDocumentRequirement'
           AND parent_object_id = OBJECT_ID('dbo.CustomerDocumentRequirement'))
BEGIN
    ALTER TABLE dbo.CustomerDocumentRequirement DROP CONSTRAINT UQ_CustomerDocumentRequirement;
    PRINT 'Dropped old UQ_CustomerDocumentRequirement';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_CustomerDocumentRequirement'
               AND object_id = OBJECT_ID('dbo.CustomerDocumentRequirement'))
BEGIN
    -- A UNIQUE INDEX rather than a constraint: SQL Server treats NULLs as equal in
    -- both, which is what we want (one site-wide row per customer/ship-to/type), but an
    -- index can be changed without dropping dependent constraints later.
    CREATE UNIQUE NONCLUSTERED INDEX UX_CustomerDocumentRequirement
        ON dbo.CustomerDocumentRequirement (CustNum, CustSeq, SiteRef, DocumentTypeId);
    PRINT 'Created UX_CustomerDocumentRequirement';
END
GO

IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CustomerDocumentRequirement_Customer'
           AND object_id = OBJECT_ID('dbo.CustomerDocumentRequirement'))
BEGIN
    DROP INDEX IX_CustomerDocumentRequirement_Customer ON dbo.CustomerDocumentRequirement;
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CustomerDocumentRequirement_Lookup'
               AND object_id = OBJECT_ID('dbo.CustomerDocumentRequirement'))
BEGIN
    CREATE NONCLUSTERED INDEX IX_CustomerDocumentRequirement_Lookup
        ON dbo.CustomerDocumentRequirement (CustNum, CustSeq, SiteRef)
        INCLUDE (DocumentTypeId, IsRequired)
        WHERE IsActive = 1;
    PRINT 'Created IX_CustomerDocumentRequirement_Lookup';
END
GO

-- Contact: one row per site + customer + ship-to + document type + address.
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_CustomerContact_Active'
           AND object_id = OBJECT_ID('dbo.CustomerContact'))
BEGIN
    DROP INDEX UX_CustomerContact_Active ON dbo.CustomerContact;
    PRINT 'Dropped old UX_CustomerContact_Active';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_CustomerContact_ActiveV2'
               AND object_id = OBJECT_ID('dbo.CustomerContact'))
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_CustomerContact_ActiveV2
        ON dbo.CustomerContact (CustNum, CustSeq, SiteRef, DocumentTypeId, Email)
        WHERE IsActive = 1;
    PRINT 'Created UX_CustomerContact_ActiveV2';
END
GO

IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CustomerContact_Customer'
           AND object_id = OBJECT_ID('dbo.CustomerContact'))
BEGIN
    DROP INDEX IX_CustomerContact_Customer ON dbo.CustomerContact;
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CustomerContact_Lookup'
               AND object_id = OBJECT_ID('dbo.CustomerContact'))
BEGIN
    CREATE NONCLUSTERED INDEX IX_CustomerContact_Lookup
        ON dbo.CustomerContact (CustNum, CustSeq, SiteRef)
        INCLUDE (DocumentTypeId, Email, RecipientType)
        WHERE IsActive = 1;
    PRINT 'Created IX_CustomerContact_Lookup';
END
GO

PRINT 'Hermes v1.1 complete.';
GO
