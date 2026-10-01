/**********************************************************************************
    Hermes - document catalogue and mock customer configuration

    Source: Hermes_Email_Doc.xlsx, sheets "Documents" and "Document Email".

    The catalogue is real: 21 document types with the names and sources Global
    Logistics recorded. The customer configuration is MOCK - one fictional customer
    ("Fancy Fixin's Catering") carried over from the workbook so the checklist has
    something to resolve before real configuration exists.

    Re-runnable: seeds only what is missing and never updates or deletes, so local
    edits survive a re-run.

    Naming decisions taken from the workbook:
      - "Bills of Lading" is seeded as "Bill of Lading" - the technician is prompted
        to attach one document, and it must not be confused with the separate
        "Carrier Bill of Lading" and "Master Bill of Lading" types.
      - "Commercial Consular Invoice" appears in Document Email but is missing from
        the Documents sheet; it is added here so the mock configuration resolves.
**********************************************************************************/

USE [Hermes]
GO

SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO

DECLARE @seedUser NVARCHAR(100) = N'seed';

----------------------------------------------------------------------------------
-- 1. Document catalogue
----------------------------------------------------------------------------------
DECLARE @catalogue TABLE
(
    Code          NVARCHAR(20),
    Name          NVARCHAR(100),
    TypicalSource NVARCHAR(50),
    Acquisition   NVARCHAR(30),
    SortOrder     INT
);

-- Acquisition method records how the document is obtained today. "Manual" means the
-- technician uploads it; the named systems are candidates for automatic retrieval
-- later, which is why the source is captured now rather than invented later.
INSERT @catalogue (Code, Name, TypicalSource, Acquisition, SortOrder) VALUES
    (N'PACKSLIP',  N'Packing Slip',                        N'Syteline',                      N'Manual', 10),
    (N'COMMINV',   N'Commercial Invoice',                  N'Syteline',                      N'Manual', 20),
    (N'PROFORMA',  N'Pro Forma/Credit Memo/Invoice',       N'Syteline',                      N'Manual', 30),
    (N'COO',       N'Certificate of Origin',               N'Syteline',                      N'Manual', 40),
    (N'USMCA',     N'USMCA',                               N'Syteline',                      N'Manual', 50),
    (N'SHIPNOTIF', N'Ship Notification',                   N'Piyovi TMS; Syteline (DocTrac)', N'Manual', 60),
    (N'BOL',       N'Bill of Lading',                      N'Piyovi TMS; Shipping Technician', N'Manual', 70),
    (N'CBOL',      N'Carrier Bill of Lading',              N'Piyovi TMS; Shipping Technician', N'Manual', 80),
    (N'MBOL',      N'Master Bill of Lading',               N'Piyovi TMS; Shipping Technician', N'Manual', 90),
    (N'CMANIFEST', N'Carrier Manifest',                    N'Piyovi TMS; Shipping Technician', N'Manual', 100),
    (N'MANIFEST',  N'Manifest',                            N'N/A',                           N'Manual', 110),
    (N'SHIPLBL',   N'Ship Label',                          N'Piyovi TMS; Shipping Technician', N'Manual', 120),
    (N'ADG',       N'Air Dangerous Goods',                 N'Piyovi TMS; Shipping Technician', N'Manual', 130),
    (N'GDG',       N'Ground Dangerous Goods',              N'Piyovi TMS; Shipping Technician', N'Manual', 140),
    (N'CCINV',     N'Commercial Carrier Invoice',          N'Piyovi TMS',                    N'Manual', 150),
    (N'CCONSINV',  N'Commercial Consular Invoice',         N'Shipping Technician',           N'Manual', 160),
    (N'SLI',       N'Shipper''s Letter(s) of Instruction', N'Shipping Technician',           N'Manual', 170),
    (N'KCOO',      N'Korea Certificate of Origin',         N'Shipping Technician',           N'Manual', 180),
    (N'CUSTOMDOC', N'Custom Document',                     N'Shipping Technician',           N'Manual', 190),
    (N'COA',       N'Certificate of Analysis',             N'Web Application',               N'Manual', 200),
    (N'SDS',       N'(M)SDS',                              N'Web Application',               N'Manual', 210);

INSERT dbo.DocumentType (Code, Name, TypicalSource, AcquisitionMethod, AllowedExtensions, SortOrder, IsActive, CreatedOn, CreatedBy)
SELECT c.Code, c.Name, c.TypicalSource, c.Acquisition, N'.pdf', c.SortOrder, 1, SYSUTCDATETIME(), @seedUser
FROM @catalogue c
WHERE NOT EXISTS (SELECT 1 FROM dbo.DocumentType d WHERE d.Code = c.Code);

DECLARE @typeCount INT = (SELECT COUNT(*) FROM dbo.DocumentType);
PRINT CONCAT('Document types now in catalogue: ', @typeCount);

----------------------------------------------------------------------------------
-- 2. Mock customer configuration - Site ECD, customer 2103456, ship-to 3
----------------------------------------------------------------------------------
DECLARE @site NVARCHAR(16) = N'ECD';
DECLARE @cust NVARCHAR(20) = N'2103456';
DECLARE @seq  INT = 3;

DECLARE @config TABLE (Code NVARCHAR(20), Email NVARCHAR(255), IsActive BIT);

-- Straight from the "Document Email" sheet. Note Commercial Consular Invoice is
-- inactive there (Active = 0), which exercises the active/inactive path.
INSERT @config (Code, Email, IsActive) VALUES
    (N'PACKSLIP', N'RMcCrae@fancyfixins.com', 1),
    (N'PROFORMA', N'Tfrance@fancyfixins.com', 1),
    (N'SHIPLBL',  N'Tfrance@fancyfixins.com', 1),
    (N'BOL',      N'RMcCrae@fancyfixins.com', 1),
    (N'CCONSINV', N'RMcCrae@fancyfixins.com', 0),
    (N'COA',      N'Tfrance@fancyfixins.com', 1);

-- Requirements: which document types this customer and ship-to needs.
INSERT dbo.CustomerDocumentRequirement
    (CustNum, CustSeq, SiteRef, DocumentTypeId, IsRequired, IsActive, Notes, CreatedOn, CreatedBy)
SELECT @cust, @seq, @site, d.Id, 1, c.IsActive, N'Mock data from Hermes_Email_Doc.xlsx',
       SYSUTCDATETIME(), @seedUser
FROM @config c
JOIN dbo.DocumentType d ON d.Code = c.Code
WHERE NOT EXISTS (
    SELECT 1 FROM dbo.CustomerDocumentRequirement r
    WHERE r.CustNum = @cust AND r.CustSeq = @seq AND r.SiteRef = @site AND r.DocumentTypeId = d.Id);

-- Recipients, per document type. Different documents go to different contacts.
INSERT dbo.CustomerContact
    (CustNum, CustSeq, SiteRef, DocumentTypeId, ContactName, Email, RecipientType, IsActive, CreatedOn, CreatedBy)
SELECT @cust, @seq, @site, d.Id,
       CASE WHEN c.Email LIKE 'RMcCrae%' THEN N'R McCrae' ELSE N'T France' END,
       c.Email, N'To', c.IsActive, SYSUTCDATETIME(), @seedUser
FROM @config c
JOIN dbo.DocumentType d ON d.Code = c.Code
WHERE NOT EXISTS (
    SELECT 1 FROM dbo.CustomerContact k
    WHERE k.CustNum = @cust AND k.CustSeq = @seq AND k.SiteRef = @site
      AND k.DocumentTypeId = d.Id AND k.Email = c.Email);

DECLARE @reqCount INT = (SELECT COUNT(*) FROM dbo.CustomerDocumentRequirement WHERE CustNum = @cust);
DECLARE @conCount INT = (SELECT COUNT(*) FROM dbo.CustomerContact WHERE CustNum = @cust);

PRINT CONCAT('Requirements for ', @cust, '/', @seq, ' @ ', @site, ': ', @reqCount);
PRINT CONCAT('Recipients   for ', @cust, '/', @seq, ' @ ', @site, ': ', @conCount);
GO

----------------------------------------------------------------------------------
-- 3. Mock configuration against a REAL Syteline customer, so the checklist has
--    content for an actual test shipment.
--
--    Customer 9033502 / ship-to 1 at ECD is the customer on order MS01380272,
--    reachable in dev by tracking number 733876820170. Same fictional recipient
--    addresses - only the customer key is real.
--
--    Deliberately a slightly different document set from the other mock customer, so
--    the checklist visibly resolves per customer rather than showing a fixed list.
----------------------------------------------------------------------------------
DECLARE @site2 NVARCHAR(16) = N'ECD';
DECLARE @cust2 NVARCHAR(20) = N'9033502';
DECLARE @seq2  INT = 1;
DECLARE @seedUser2 NVARCHAR(100) = N'seed';

DECLARE @config2 TABLE (Code NVARCHAR(20), Email NVARCHAR(255), IsRequired BIT);
INSERT @config2 (Code, Email, IsRequired) VALUES
    (N'PACKSLIP',  N'receiving@example-customer.com', 1),
    (N'COMMINV',   N'ap@example-customer.com',        1),
    (N'BOL',       N'receiving@example-customer.com', 1),
    (N'COA',       N'quality@example-customer.com',   1),
    (N'SDS',       N'quality@example-customer.com',   1),
    (N'CUSTOMDOC', N'receiving@example-customer.com', 0);  -- optional, exercises that path

INSERT dbo.CustomerDocumentRequirement
    (CustNum, CustSeq, SiteRef, DocumentTypeId, IsRequired, IsActive, Notes, CreatedOn, CreatedBy)
SELECT @cust2, @seq2, @site2, d.Id, c.IsRequired, 1, N'Mock data for a real Syteline customer',
       SYSUTCDATETIME(), @seedUser2
FROM @config2 c
JOIN dbo.DocumentType d ON d.Code = c.Code
WHERE NOT EXISTS (
    SELECT 1 FROM dbo.CustomerDocumentRequirement r
    WHERE r.CustNum = @cust2 AND r.CustSeq = @seq2 AND r.SiteRef = @site2 AND r.DocumentTypeId = d.Id);

INSERT dbo.CustomerContact
    (CustNum, CustSeq, SiteRef, DocumentTypeId, ContactName, Email, RecipientType, IsActive, CreatedOn, CreatedBy)
SELECT @cust2, @seq2, @site2, d.Id, N'Example Contact', c.Email, N'To', 1,
       SYSUTCDATETIME(), @seedUser2
FROM @config2 c
JOIN dbo.DocumentType d ON d.Code = c.Code
WHERE NOT EXISTS (
    SELECT 1 FROM dbo.CustomerContact k
    WHERE k.CustNum = @cust2 AND k.CustSeq = @seq2 AND k.SiteRef = @site2
      AND k.DocumentTypeId = d.Id AND k.Email = c.Email);

-- A catch-all recipient: null DocumentTypeId means "receives every document", which is
-- what the "Email all Shipping Docs, cert, & invoice to:" Syteline attribute represents.
IF NOT EXISTS (
    SELECT 1 FROM dbo.CustomerContact
    WHERE CustNum = @cust2 AND CustSeq = @seq2 AND SiteRef = @site2
      AND DocumentTypeId IS NULL AND Email = N'shipping-archive@example-customer.com')
BEGIN
    INSERT dbo.CustomerContact
        (CustNum, CustSeq, SiteRef, DocumentTypeId, ContactName, Email, RecipientType, IsActive, CreatedOn, CreatedBy)
    VALUES (@cust2, @seq2, @site2, NULL, N'Shipping Archive',
            N'shipping-archive@example-customer.com', N'CC', 1, SYSUTCDATETIME(), @seedUser2);
END

DECLARE @reqCount2 INT = (SELECT COUNT(*) FROM dbo.CustomerDocumentRequirement WHERE CustNum = @cust2);
DECLARE @conCount2 INT = (SELECT COUNT(*) FROM dbo.CustomerContact WHERE CustNum = @cust2);
PRINT CONCAT('Requirements for ', @cust2, '/', @seq2, ' @ ', @site2, ': ', @reqCount2);
PRINT CONCAT('Recipients   for ', @cust2, '/', @seq2, ' @ ', @site2, ': ', @conCount2);
GO

----------------------------------------------------------------------------------
-- 3. Show what was seeded
----------------------------------------------------------------------------------
SELECT d.SortOrder, d.Code, d.Name, d.TypicalSource,
       CASE WHEN r.Id IS NULL THEN '' ELSE 'required' END AS ForMockCustomer,
       r.IsActive AS RequirementActive,
       k.Email AS RecipientEmail
FROM dbo.DocumentType d
LEFT JOIN dbo.CustomerDocumentRequirement r
       ON r.DocumentTypeId = d.Id AND r.CustNum = N'2103456'
LEFT JOIN dbo.CustomerContact k
       ON k.DocumentTypeId = d.Id AND k.CustNum = N'2103456'
ORDER BY d.SortOrder;
GO
