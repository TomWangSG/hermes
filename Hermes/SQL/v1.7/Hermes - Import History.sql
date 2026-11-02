/**********************************************************************************
    Hermes - Import history (v1.7)

    Run on  : the SQL Server holding the Hermes application database
              localhost (Local), app-db-dev / app-db-test / app-db-staging / app-db

    Runs AFTER "..\v1.0\Hermes - App Database.sql".

    Adds the journal behind Admin > Bulk Import > Undo.

      dbo.ImportBatch        One applied import file: who, when, which file, and whether
                             it has since been undone. Files that changed nothing are
                             not recorded.
      dbo.ImportBatchChange  One requirement or recipient the file created or changed,
                             with the values it held before, so undo can restore them.

    ImportedOn is UTC, to the millisecond, and every row the import wrote carries
    exactly that value as its CreatedOn or ModifiedOn. Undo relies on it to leave alone
    any row someone has changed since.

    Imports applied before this script ran have no journal and cannot be undone here.

    No new permissions: svc_hermes reads and writes through db_datareader and
    db_datawriter, which cover new tables.

    Re-runnable. Every object is guarded and nothing is dropped.
**********************************************************************************/

SET ANSI_NULLS ON
SET QUOTED_IDENTIFIER ON
GO

USE [Hermes]
GO

IF OBJECT_ID(N'dbo.ImportBatch', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[ImportBatch] (
        [Id]          INT             IDENTITY (1, 1) NOT NULL,
        [FileName]    NVARCHAR (260)  NULL,
        [ImportedOn]  DATETIME2 (3)   NOT NULL,
        [ImportedBy]  NVARCHAR (100)  NOT NULL,
        [Scopes]      INT             NOT NULL,
        [UndoneOn]    DATETIME2 (3)   NULL,
        [UndoneBy]    NVARCHAR (100)  NULL,
        CONSTRAINT [PK_ImportBatch] PRIMARY KEY CLUSTERED ([Id] ASC)
    )
    PRINT 'Created dbo.ImportBatch';
END
ELSE
    PRINT 'dbo.ImportBatch already present';
GO

-- The Bulk Import tab lists the most recent imports first.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ImportBatch_ImportedOn' AND object_id = OBJECT_ID(N'dbo.ImportBatch'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_ImportBatch_ImportedOn]
        ON [dbo].[ImportBatch]([ImportedOn] DESC)
    PRINT 'Created IX_ImportBatch_ImportedOn';
END
GO

IF OBJECT_ID(N'dbo.ImportBatchChange', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[ImportBatchChange] (
        [Id]                     INT             IDENTITY (1, 1) NOT NULL,
        [ImportBatchId]          INT             NOT NULL,
        [RequirementId]          INT             NULL,
        [ContactId]              INT             NULL,
        [Change]                 NVARCHAR (20)   NOT NULL,
        [PreviousIsActive]       BIT             NULL,
        [PreviousIsRequired]     BIT             NULL,
        [PreviousRecipientType]  NVARCHAR (10)   NULL,
        [PreviousContactName]    NVARCHAR (150)  NULL,
        CONSTRAINT [PK_ImportBatchChange] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [FK_ImportBatchChange_ImportBatch] FOREIGN KEY ([ImportBatchId])
            REFERENCES [dbo].[ImportBatch] ([Id]),
        CONSTRAINT [FK_ImportBatchChange_Requirement] FOREIGN KEY ([RequirementId])
            REFERENCES [dbo].[CustomerDocumentRequirement] ([Id]),
        CONSTRAINT [FK_ImportBatchChange_Contact] FOREIGN KEY ([ContactId])
            REFERENCES [dbo].[CustomerContact] ([Id])
    )
    PRINT 'Created dbo.ImportBatchChange';
END
ELSE
    PRINT 'dbo.ImportBatchChange already present';
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'CK_ImportBatchChange_Change' AND parent_object_id = OBJECT_ID(N'dbo.ImportBatchChange'))
BEGIN
    ALTER TABLE [dbo].[ImportBatchChange]
        ADD CONSTRAINT [CK_ImportBatchChange_Change]
        CHECK ([Change]=N'Created' OR [Change]=N'Updated' OR [Change]=N'Reactivated')
    PRINT 'Created CK_ImportBatchChange_Change';
END
GO

-- A journal entry is about one row: a requirement or a recipient, never both or neither.
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'CK_ImportBatchChange_OneTarget' AND parent_object_id = OBJECT_ID(N'dbo.ImportBatchChange'))
BEGIN
    ALTER TABLE [dbo].[ImportBatchChange]
        ADD CONSTRAINT [CK_ImportBatchChange_OneTarget]
        CHECK (([RequirementId] IS NULL AND [ContactId] IS NOT NULL)
            OR ([RequirementId] IS NOT NULL AND [ContactId] IS NULL))
    PRINT 'Created CK_ImportBatchChange_OneTarget';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ImportBatchChange_ImportBatchId' AND object_id = OBJECT_ID(N'dbo.ImportBatchChange'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_ImportBatchChange_ImportBatchId]
        ON [dbo].[ImportBatchChange]([ImportBatchId] ASC)
    PRINT 'Created IX_ImportBatchChange_ImportBatchId';
END
GO
