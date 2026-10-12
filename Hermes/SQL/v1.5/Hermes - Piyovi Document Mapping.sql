/**********************************************************************************
    Hermes - Piyovi document mapping (v1.5)

    Run on  : the SQL Server holding the Hermes application database
              localhost (Local), app-db-dev / app-db-test / app-db-staging / app-db

    Runs AFTER "..\v1.0\Hermes - App Database.sql", which creates the database and
    the document catalogue this script extends.

    Adds dbo.DocumentType.PiyoviDocumentTypes - which Piyovi documentType values
    file as each Hermes document type, e.g. carrier_label_46, generic_bol. Comma
    separated, NULL for none. It is maintained on the Document Catalogue screen;
    this script only adds the column and seeds the starting mapping.

    Re-runnable. The column is guarded, and the seed only touches catalogue rows
    an install script created, nobody has edited, and that have no mapping yet - so a
    re-run never puts back a mapping an administrator took off.
**********************************************************************************/

SET ANSI_NULLS ON
SET QUOTED_IDENTIFIER ON
GO

USE [Hermes]
GO

IF OBJECT_ID(N'dbo.DocumentType', N'U') IS NULL
BEGIN
    RAISERROR(N'dbo.DocumentType does not exist. Run "v1.0\Hermes - App Database.sql" first.', 16, 1);
    SET NOEXEC ON;
END
GO

IF COL_LENGTH(N'dbo.DocumentType', N'PiyoviDocumentTypes') IS NULL
BEGIN
    ALTER TABLE [dbo].[DocumentType]
        ADD [PiyoviDocumentTypes] NVARCHAR (200) NULL
    PRINT 'Added dbo.DocumentType.PiyoviDocumentTypes';
END
ELSE
    PRINT 'dbo.DocumentType.PiyoviDocumentTypes already present';
GO

----------------------------------------------------------------------------------
-- The starting mapping.
--
-- PACKSLIP takes Piyovi's packing slips only until Syteline produces them; take these
-- off on the Document Catalogue screen once it does. Commercial invoices and bills of
-- lading map to two types each on purpose - when a packet needs both, the technician is
-- asked which one a document is. SLI and CUSTOMDOC are left unmapped: add generic_sli or
-- custom_document on the screen if they are ever wanted from Piyovi.
----------------------------------------------------------------------------------

DECLARE @piyovi TABLE (Code NVARCHAR(20), PiyoviDocumentTypes NVARCHAR(200));

INSERT @piyovi (Code, PiyoviDocumentTypes) VALUES
    (N'PACKSLIP', N'generic_ps,custompackingslip'),
    (N'SHIPLBL', N'carrier_label_46,carrier_label_48,generic_label_46'),
    (N'COMMINV', N'generic_ci,doc_ci'),
    (N'CCINV', N'generic_ci,doc_ci'),
    (N'BOL', N'generic_bol,doc_bol'),
    (N'CBOL', N'generic_bol,doc_bol'),
    (N'GDG', N'doc_ground_dg'),
    (N'ADG', N'doc_air_dg');

-- Clearing a mapping on the screen sets ModifiedOn, which is what keeps a re-run from
-- restoring it. 'seed' is what catalogue rows were stamped with before the install
-- script was consolidated; databases built then still carry it.
UPDATE d
SET    d.PiyoviDocumentTypes = p.PiyoviDocumentTypes
FROM   dbo.DocumentType d
JOIN   @piyovi p ON p.Code = d.Code
WHERE  d.PiyoviDocumentTypes IS NULL
AND    d.CreatedBy IN (N'install', N'seed')
AND    d.ModifiedOn IS NULL;

IF @@ROWCOUNT > 0
    PRINT N'Seeded the Piyovi document type mapping.';
ELSE
    PRINT N'Piyovi document type mapping already present or set by an administrator.';
GO

SET NOEXEC OFF;
GO
