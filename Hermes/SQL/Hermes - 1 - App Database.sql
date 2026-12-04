/**********************************************************************************
    Hermes - application database (step 1 of 2)

    Run on  : the SQL Server holding the Hermes application database
              localhost (Local), app-db-dev / app-db-test / app-db-staging /
              app-db-prod

    ONE script, run ONCE per environment, as an identity with sysadmin rights:

        sqlcmd -S app-db-prod.ica.com -E -C -b -i "Hermes - 1 - App Database.sql"

    It creates the database if it is absent, the service account login and its
    grants, every table, and the reference data the application cannot start
    without. It is the whole schema: the Piyovi document mapping, usage tracking and
    import history that once shipped as separate v1.5-v1.7 scripts are sections 5a
    and 6a.

    Re-runnable. Every object is guarded, so running it twice changes nothing, and
    running it on a database built from the older separate scripts brings it up to
    date. It does NOT drop anything.

    Then run "Hermes - 2 - Syteline.sql" on the SYTELINE server. Both are needed.

    WHAT IS DELIBERATELY NOT HERE
      - Customer configuration. Which documents a customer needs and who receives
        them is entered through the application, per environment. An earlier draft
        seeded a mock customer; that belongs in a developer's database, not in an
        install that runs against Production.
      - Schema rights for the runtime account. svc_hermes gets read, write and
        execute, never DDL. Schema changes arrive through a release, under a
        deployment identity.

    DESIGN RULES ENCODED HERE
      1. A packet is one SHIPMENT EVENT - one order shipping on one date. Not one
         order, and not one package. ShipDate is date, not datetime2, so the grain
         cannot be violated later.
      2. Tracking numbers hang off the packet, one-to-many, because a same-day
         shipment can go out as several packages.
      3. Nothing is ever hard-deleted. Documents are soft-deleted; lookups are
         deactivated. Foreign keys use NO ACTION deliberately.
      4. All timestamps are datetime2 in UTC.
      5. Syteline text keys are stored trimmed; order numbers compare
         case-insensitively under the database default collation.
**********************************************************************************/

-- Several tables carry filtered indexes, which cannot be created or written to
-- unless both of these are ON. sqlcmd leaves QUOTED_IDENTIFIER OFF unless -I is
-- passed, so set them here rather than depending on how the script is invoked.
-- They last for the whole session, so every batch below runs with them.
SET ANSI_NULLS ON
SET QUOTED_IDENTIFIER ON
GO

USE [master]
GO

----------------------------------------------------------------------------------
-- 1. The database
----------------------------------------------------------------------------------

--    SECTIONS 1 TO 4 NEED RIGHTS A DEPLOYMENT ACCOUNT SHOULD NOT HAVE
--
--    Creating a database and a login needs dbcreator and securityadmin. A build
--    agent holding those on a production SQL Server is a far worse problem than
--    the manual step they replace, so each section below checks whether the
--    identity running it has the right, and reports instead of failing when it
--    does not.
--
--    The effect: a DBA running this by hand does the whole job in one pass, and a
--    release running it applies the schema and tells you plainly what a DBA still
--    has to do. Nothing silently half-happens.

IF HAS_PERMS_BY_NAME(NULL, NULL, 'CREATE ANY DATABASE') = 1 OR IS_SRVROLEMEMBER('sysadmin') = 1
BEGIN
    IF DB_ID(N'Hermes') IS NULL
    BEGIN
        CREATE DATABASE [Hermes];
        PRINT 'Created database Hermes';
    END
    ELSE
        PRINT 'Database Hermes already present';
END
ELSE IF DB_ID(N'Hermes') IS NULL
BEGIN
    RAISERROR
      ('The database Hermes does not exist and this account cannot create it. A DBA must run: CREATE DATABASE [Hermes];',
       16, 1);
END
ELSE
    PRINT 'Database Hermes already present';
GO

----------------------------------------------------------------------------------
-- 2. The service account login
--
--    The account the IIS application pool and the Hermes.Sync service both run as.
----------------------------------------------------------------------------------

IF EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'HQ_Security\svc_hermes')
    PRINT 'Login HQ_Security\svc_hermes already present';
ELSE IF HAS_PERMS_BY_NAME(NULL, NULL, 'ALTER ANY LOGIN') = 1 OR IS_SRVROLEMEMBER('securityadmin') = 1
BEGIN
    CREATE LOGIN [HQ_Security\svc_hermes] FROM WINDOWS WITH DEFAULT_DATABASE = [master];
    PRINT 'Created login HQ_Security\svc_hermes';
END
ELSE
BEGIN
    PRINT 'SKIPPED - this account cannot create logins. A DBA must run:';
    PRINT '  CREATE LOGIN [HQ_Security\svc_hermes] FROM WINDOWS WITH DEFAULT_DATABASE = [master];';
END
GO

----------------------------------------------------------------------------------
-- 3. Rights on the application database
--
--    Read, write and execute. No db_owner and no db_ddladmin: the application must
--    not be able to reshape its own schema.
----------------------------------------------------------------------------------

USE [Hermes]
GO

IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'HQ_Security\svc_hermes')
    PRINT 'SKIPPED - the login does not exist yet, so its database rights cannot be granted.';
ELSE IF HAS_PERMS_BY_NAME(NULL, NULL, 'ALTER ANY USER') = 1 OR IS_ROLEMEMBER('db_owner') = 1
BEGIN
    IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'HQ_Security\svc_hermes')
    BEGIN
        CREATE USER [HQ_Security\svc_hermes] FOR LOGIN [HQ_Security\svc_hermes];
        PRINT 'Created user in Hermes';
    END

    ALTER ROLE [db_datareader] ADD MEMBER [HQ_Security\svc_hermes];
    ALTER ROLE [db_datawriter] ADD MEMBER [HQ_Security\svc_hermes];
    GRANT EXECUTE ON SCHEMA::dbo TO [HQ_Security\svc_hermes];
    PRINT 'Granted read, write and execute on Hermes';
END
ELSE
BEGIN
    PRINT 'SKIPPED - this account cannot grant database rights. A DBA must run, in Hermes:';
    PRINT '  CREATE USER [HQ_Security\svc_hermes] FOR LOGIN [HQ_Security\svc_hermes];';
    PRINT '  ALTER ROLE [db_datareader] ADD MEMBER [HQ_Security\svc_hermes];';
    PRINT '  ALTER ROLE [db_datawriter] ADD MEMBER [HQ_Security\svc_hermes];';
    PRINT '  GRANT EXECUTE ON SCHEMA::dbo TO [HQ_Security\svc_hermes];';
END
GO

----------------------------------------------------------------------------------
-- 4. Rights on the Common database (read-only)
--
--    Shared lookups owned by another application. Driven through sp_executesql
--    rather than USE, so an environment that has not had Common provisioned yet
--    reports it and carries on instead of failing the whole install.
----------------------------------------------------------------------------------

IF DB_ID(N'Common') IS NULL
    PRINT 'SKIPPED - Common is not on this server. Hermes needs read access to it.';
ELSE IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'HQ_Security\svc_hermes')
    PRINT 'SKIPPED - the login does not exist yet, so its rights on Common cannot be granted.';
ELSE
BEGIN
    BEGIN TRY
        EXEC [Common].sys.sp_executesql N'
            IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N''HQ_Security\svc_hermes'')
                CREATE USER [HQ_Security\svc_hermes] FOR LOGIN [HQ_Security\svc_hermes];
            ALTER ROLE [db_datareader] ADD MEMBER [HQ_Security\svc_hermes];';
        PRINT 'Granted read on Common';
    END TRY
    BEGIN CATCH
        PRINT 'SKIPPED - this account cannot grant rights on Common. A DBA must run, in Common:';
        PRINT '  CREATE USER [HQ_Security\svc_hermes] FOR LOGIN [HQ_Security\svc_hermes];';
        PRINT '  ALTER ROLE [db_datareader] ADD MEMBER [HQ_Security\svc_hermes];';
    END CATCH
END
GO

----------------------------------------------------------------------------------
-- 5. Schema
----------------------------------------------------------------------------------

IF OBJECT_ID(N'dbo.AuditEvent', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[AuditEvent] (
        [Id]                 INT             IDENTITY (1, 1) NOT NULL,
        [PacketId]           INT             NULL,
        [EventType]          NVARCHAR (40)   NOT NULL,
        [DocumentTypeId]     INT             NULL,
        [ShipmentDocumentId] INT             NULL,
        [EmailSendId]        INT             NULL,
        [Result]             NVARCHAR (20)   NULL,
        [Detail]             NVARCHAR (1000) NULL,
        [OccurredOn]         DATETIME2 (3)   NOT NULL,
        [ActedBy]            NVARCHAR (100)  NOT NULL,
        CONSTRAINT [PK_AuditEvent] PRIMARY KEY CLUSTERED ([Id] ASC)
    )
    PRINT 'Created dbo.AuditEvent';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AuditEvent_OccurredOn' AND object_id = OBJECT_ID(N'dbo.AuditEvent'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_AuditEvent_OccurredOn]
        ON [dbo].[AuditEvent]([OccurredOn] DESC)
        INCLUDE([EventType], [ActedBy], [PacketId], [Result])
    PRINT 'Created IX_AuditEvent_OccurredOn';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AuditEvent_Packet_OccurredOn' AND object_id = OBJECT_ID(N'dbo.AuditEvent'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_AuditEvent_Packet_OccurredOn]
        ON [dbo].[AuditEvent]([PacketId] ASC, [OccurredOn] DESC)
    PRINT 'Created IX_AuditEvent_Packet_OccurredOn';
END
GO

IF OBJECT_ID(N'dbo.CustomerContact', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[CustomerContact] (
        [Id]             INT            IDENTITY (1, 1) NOT NULL,
        [CustNum]        NVARCHAR (20)  NOT NULL,
        [CustSeq]        INT            NULL,
        [ContactName]    NVARCHAR (150) NULL,
        [Email]          NVARCHAR (255) NOT NULL,
        [RecipientType]  NVARCHAR (10)  NOT NULL,
        [IsActive]       BIT            NOT NULL,
        [CreatedOn]      DATETIME2 (3)  NOT NULL,
        [CreatedBy]      NVARCHAR (100) NOT NULL,
        [ModifiedOn]     DATETIME2 (3)  NULL,
        [ModifiedBy]     NVARCHAR (100) NULL,
        [SiteRef]        NVARCHAR (16)  NULL,
        [DocumentTypeId] INT            NULL,
        CONSTRAINT [PK_CustomerContact] PRIMARY KEY CLUSTERED ([Id] ASC)
    )
    PRINT 'Created dbo.CustomerContact';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_CustomerContact_ActiveV2' AND object_id = OBJECT_ID(N'dbo.CustomerContact'))
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX [UX_CustomerContact_ActiveV2]
        ON [dbo].[CustomerContact]([CustNum] ASC, [CustSeq] ASC, [SiteRef] ASC, [DocumentTypeId] ASC, [Email] ASC) WHERE ([IsActive]=(1))
    PRINT 'Created UX_CustomerContact_ActiveV2';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CustomerContact_Lookup' AND object_id = OBJECT_ID(N'dbo.CustomerContact'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_CustomerContact_Lookup]
        ON [dbo].[CustomerContact]([CustNum] ASC, [CustSeq] ASC, [SiteRef] ASC)
        INCLUDE([DocumentTypeId], [Email], [RecipientType]) WHERE ([IsActive]=(1))
    PRINT 'Created IX_CustomerContact_Lookup';
END
GO

IF OBJECT_ID(N'dbo.CustomerDocumentRequirement', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[CustomerDocumentRequirement] (
        [Id]             INT            IDENTITY (1, 1) NOT NULL,
        [CustNum]        NVARCHAR (20)  NOT NULL,
        [CustSeq]        INT            NULL,
        [DocumentTypeId] INT            NOT NULL,
        [IsRequired]     BIT            NOT NULL,
        [IsActive]       BIT            NOT NULL,
        [Notes]          NVARCHAR (500) NULL,
        [CreatedOn]      DATETIME2 (3)  NOT NULL,
        [CreatedBy]      NVARCHAR (100) NOT NULL,
        [ModifiedOn]     DATETIME2 (3)  NULL,
        [ModifiedBy]     NVARCHAR (100) NULL,
        [SiteRef]        NVARCHAR (16)  NULL,
        CONSTRAINT [PK_CustomerDocumentRequirement] PRIMARY KEY CLUSTERED ([Id] ASC)
    )
    PRINT 'Created dbo.CustomerDocumentRequirement';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CustomerDocumentRequirement_Lookup' AND object_id = OBJECT_ID(N'dbo.CustomerDocumentRequirement'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_CustomerDocumentRequirement_Lookup]
        ON [dbo].[CustomerDocumentRequirement]([CustNum] ASC, [CustSeq] ASC, [SiteRef] ASC)
        INCLUDE([DocumentTypeId], [IsRequired]) WHERE ([IsActive]=(1))
    PRINT 'Created IX_CustomerDocumentRequirement_Lookup';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_CustomerDocumentRequirement' AND object_id = OBJECT_ID(N'dbo.CustomerDocumentRequirement'))
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX [UX_CustomerDocumentRequirement]
        ON [dbo].[CustomerDocumentRequirement]([CustNum] ASC, [CustSeq] ASC, [SiteRef] ASC, [DocumentTypeId] ASC)
    PRINT 'Created UX_CustomerDocumentRequirement';
END
GO

IF OBJECT_ID(N'dbo.DocumentType', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[DocumentType] (
        [Id]                INT            IDENTITY (1, 1) NOT NULL,
        [Code]              NVARCHAR (20)  NOT NULL,
        [Name]              NVARCHAR (100) NOT NULL,
        [Description]       NVARCHAR (500) NULL,
        [TypicalSource]     NVARCHAR (50)  NULL,
        [AcquisitionMethod] NVARCHAR (30)  NULL,
        [AllowedExtensions] NVARCHAR (200) NULL,
        [SortOrder]         INT            NOT NULL,
        [IsActive]          BIT            NOT NULL,
        [CreatedOn]         DATETIME2 (3)  NOT NULL,
        [CreatedBy]         NVARCHAR (100) NOT NULL,
        [ModifiedOn]        DATETIME2 (3)  NULL,
        [ModifiedBy]        NVARCHAR (100) NULL,
        CONSTRAINT [PK_DocumentType] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_DocumentType_Code] UNIQUE NONCLUSTERED ([Code] ASC)
    )
    PRINT 'Created dbo.DocumentType';
END
GO

IF OBJECT_ID(N'dbo.EmailRecipient', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[EmailRecipient] (
        [Id]                  INT            IDENTITY (1, 1) NOT NULL,
        [EmailSendId]         INT            NOT NULL,
        [EmailAddress]        NVARCHAR (255) NOT NULL,
        [ContactNameSnapshot] NVARCHAR (150) NULL,
        [RecipientType]       NVARCHAR (10)  NOT NULL,
        CONSTRAINT [PK_EmailRecipient] PRIMARY KEY CLUSTERED ([Id] ASC)
    )
    PRINT 'Created dbo.EmailRecipient';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_EmailRecipient_EmailSend' AND object_id = OBJECT_ID(N'dbo.EmailRecipient'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_EmailRecipient_EmailSend]
        ON [dbo].[EmailRecipient]([EmailSendId] ASC)
    PRINT 'Created IX_EmailRecipient_EmailSend';
END
GO

IF OBJECT_ID(N'dbo.EmailSend', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[EmailSend] (
        [Id]                   INT            IDENTITY (1, 1) NOT NULL,
        [PacketId]             INT            NOT NULL,
        [AttemptNumber]        INT            NOT NULL,
        [SentOn]               DATETIME2 (3)  NOT NULL,
        [SentBy]               NVARCHAR (100) NOT NULL,
        [Status]               NVARCHAR (20)  NOT NULL,
        [SubjectSnapshot]      NVARCHAR (500) NULL,
        [TotalAttachmentBytes] BIGINT         NULL,
        [ErrorMessage]         NVARCHAR (MAX) NULL,
        [SendBatch]            INT            NOT NULL,
        CONSTRAINT [PK_EmailSend] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_EmailSend_Attempt] UNIQUE NONCLUSTERED ([PacketId] ASC, [AttemptNumber] ASC)
    )
    PRINT 'Created dbo.EmailSend';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_EmailSend_Packet_Batch' AND object_id = OBJECT_ID(N'dbo.EmailSend'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_EmailSend_Packet_Batch]
        ON [dbo].[EmailSend]([PacketId] ASC, [SendBatch] ASC)
    PRINT 'Created IX_EmailSend_Packet_Batch';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_EmailSend_Packet_SentOn' AND object_id = OBJECT_ID(N'dbo.EmailSend'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_EmailSend_Packet_SentOn]
        ON [dbo].[EmailSend]([PacketId] ASC, [SentOn] DESC)
    PRINT 'Created IX_EmailSend_Packet_SentOn';
END
GO

IF OBJECT_ID(N'dbo.EmailSendDocument', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[EmailSendDocument] (
        [Id]                 INT IDENTITY (1, 1) NOT NULL,
        [EmailSendId]        INT NOT NULL,
        [ShipmentDocumentId] INT NOT NULL,
        CONSTRAINT [PK_EmailSendDocument] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_EmailSendDocument] UNIQUE NONCLUSTERED ([EmailSendId] ASC, [ShipmentDocumentId] ASC)
    )
    PRINT 'Created dbo.EmailSendDocument';
END
GO

IF OBJECT_ID(N'dbo.PacketRequirementWaiver', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[PacketRequirementWaiver] (
        [Id]             INT            IDENTITY (1, 1) NOT NULL,
        [PacketId]       INT            NOT NULL,
        [DocumentTypeId] INT            NOT NULL,
        [Reason]         NVARCHAR (40)  NOT NULL,
        [Note]           NVARCHAR (500) NULL,
        [WaivedOn]       DATETIME2 (3)  NOT NULL,
        [WaivedBy]       NVARCHAR (100) NOT NULL,
        [IsActive]       BIT            NOT NULL,
        [RevokedOn]      DATETIME2 (3)  NULL,
        [RevokedBy]      NVARCHAR (100) NULL,
        CONSTRAINT [PK_PacketRequirementWaiver] PRIMARY KEY CLUSTERED ([Id] ASC)
    )
    PRINT 'Created dbo.PacketRequirementWaiver';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_PacketRequirementWaiver_Active' AND object_id = OBJECT_ID(N'dbo.PacketRequirementWaiver'))
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX [UX_PacketRequirementWaiver_Active]
        ON [dbo].[PacketRequirementWaiver]([PacketId] ASC, [DocumentTypeId] ASC) WHERE ([IsActive]=(1))
    PRINT 'Created UX_PacketRequirementWaiver_Active';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_PacketRequirementWaiver_Packet' AND object_id = OBJECT_ID(N'dbo.PacketRequirementWaiver'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_PacketRequirementWaiver_Packet]
        ON [dbo].[PacketRequirementWaiver]([PacketId] ASC)
        INCLUDE([DocumentTypeId], [Reason], [IsActive])
    PRINT 'Created IX_PacketRequirementWaiver_Packet';
END
GO

IF OBJECT_ID(N'dbo.PacketTrackingNumber', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[PacketTrackingNumber] (
        [Id]             INT           IDENTITY (1, 1) NOT NULL,
        [PacketId]       INT           NOT NULL,
        [TrackingNumber] NVARCHAR (34) NOT NULL,
        [ShipCode]       NVARCHAR (8)  NULL,
        [ShipDate]       DATE          NULL,
        [SyncedOn]       DATETIME2 (3) NOT NULL,
        [ShipmentNumber] INT           NULL,
        CONSTRAINT [PK_PacketTrackingNumber] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_PacketTrackingNumber] UNIQUE NONCLUSTERED ([PacketId] ASC, [TrackingNumber] ASC)
    )
    PRINT 'Created dbo.PacketTrackingNumber';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_PacketTrackingNumber_TrackingNumber' AND object_id = OBJECT_ID(N'dbo.PacketTrackingNumber'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_PacketTrackingNumber_TrackingNumber]
        ON [dbo].[PacketTrackingNumber]([TrackingNumber] ASC)
        INCLUDE([PacketId])
    PRINT 'Created IX_PacketTrackingNumber_TrackingNumber';
END
GO

IF OBJECT_ID(N'dbo.ShipCarrier', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[ShipCarrier] (
        [ShipCode]    NVARCHAR (8)   NOT NULL,
        [Description] NVARCHAR (100) NOT NULL,
        [CarrierCode] NVARCHAR (10)  NULL,
        [IsActive]    BIT            NOT NULL,
        [CreatedOn]   DATETIME2 (3)  NOT NULL,
        [CreatedBy]   NVARCHAR (100) NOT NULL,
        [ModifiedOn]  DATETIME2 (3)  NULL,
        [ModifiedBy]  NVARCHAR (100) NULL,
        CONSTRAINT [PK_ShipCarrier] PRIMARY KEY CLUSTERED ([ShipCode] ASC)
    )
    PRINT 'Created dbo.ShipCarrier';
END
GO

-- Settings a person changes from the Admin screen while the application is running,
-- which is a different thing from configuration. appsettings and the app pool hold what
-- an environment IS - its database, its Syteline instance, its mail host - and changing
-- those is a deployment. This holds what someone decides without one.
--
-- Added after v1 first deployed. The script is guarded throughout, so an environment
-- already carrying the schema picks this up simply by running it again.
IF OBJECT_ID(N'dbo.AppSetting', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[AppSetting] (
        [SettingKey]   NVARCHAR (100) NOT NULL,
        [SettingValue] NVARCHAR (400) NULL,
        [ModifiedOn]   DATETIME2 (3)  NOT NULL CONSTRAINT [DF_AppSetting_ModifiedOn] DEFAULT (SYSUTCDATETIME()),
        [ModifiedBy]   NVARCHAR (100) NOT NULL,
        CONSTRAINT [PK_AppSetting] PRIMARY KEY CLUSTERED ([SettingKey] ASC)
    )
    PRINT 'Created dbo.AppSetting';
END
GO

IF OBJECT_ID(N'dbo.ShipmentDocument', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[ShipmentDocument] (
        [Id]                   INT            IDENTITY (1, 1) NOT NULL,
        [PacketId]             INT            NOT NULL,
        [DocumentTypeId]       INT            NOT NULL,
        [OriginalFileName]     NVARCHAR (260) NOT NULL,
        [StoredFileName]       NVARCHAR (260) NOT NULL,
        [StoredPath]           NVARCHAR (500) NOT NULL,
        [FileExtension]        NVARCHAR (10)  NOT NULL,
        [ContentType]          NVARCHAR (100) NOT NULL,
        [FileSizeBytes]        BIGINT         NOT NULL,
        [ContentHash]          NVARCHAR (64)  NULL,
        [Source]               NVARCHAR (20)  NOT NULL,
        [SourceSystem]         NVARCHAR (50)  NULL,
        [UploadedOn]           DATETIME2 (3)  NOT NULL,
        [UploadedBy]           NVARCHAR (100) NOT NULL,
        [IsDeleted]            BIT            NOT NULL,
        [DeletedOn]            DATETIME2 (3)  NULL,
        [DeletedBy]            NVARCHAR (100) NULL,
        [ReplacedByDocumentId] INT            NULL,
        CONSTRAINT [PK_ShipmentDocument] PRIMARY KEY CLUSTERED ([Id] ASC)
    )
    PRINT 'Created dbo.ShipmentDocument';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ShipmentDocument_PacketType' AND object_id = OBJECT_ID(N'dbo.ShipmentDocument'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_ShipmentDocument_PacketType]
        ON [dbo].[ShipmentDocument]([PacketId] ASC, [DocumentTypeId] ASC)
        INCLUDE([UploadedOn], [ContentHash]) WHERE ([IsDeleted]=(0))
    PRINT 'Created IX_ShipmentDocument_PacketType';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ShipmentDocument_Packet' AND object_id = OBJECT_ID(N'dbo.ShipmentDocument'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_ShipmentDocument_Packet]
        ON [dbo].[ShipmentDocument]([PacketId] ASC) WHERE ([IsDeleted]=(0))
    PRINT 'Created IX_ShipmentDocument_Packet';
END
GO

IF OBJECT_ID(N'dbo.ShipmentPacket', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[ShipmentPacket] (
        [Id]                    INT            IDENTITY (1, 1) NOT NULL,
        [SiteRef]               NVARCHAR (16)  NOT NULL,
        [OrderNumber]           NVARCHAR (40)  NOT NULL,
        [ShipDate]              DATE           NOT NULL,
        [CustNumSnapshot]       NVARCHAR (20)  NOT NULL,
        [CustSeqSnapshot]       INT            NOT NULL,
        [CustNameSnapshot]      NVARCHAR (200) NULL,
        [CustPoSnapshot]        NVARCHAR (50)  NULL,
        [OrderStatusSnapshot]   NVARCHAR (10)  NULL,
        [CreatedOn]             DATETIME2 (3)  NOT NULL,
        [CreatedBy]             NVARCHAR (100) NOT NULL,
        [ModifiedOn]            DATETIME2 (3)  NULL,
        [ModifiedBy]            NVARCHAR (100) NULL,
        [DocumentStatus]        NVARCHAR (10)  NOT NULL,
        [TransmissionStatus]    NVARCHAR (20)  NOT NULL,
        [RequiredDocumentCount] INT            NOT NULL,
        [SuppliedDocumentCount] INT            NOT NULL,
        [ShipToAddressSnapshot] NVARCHAR (500) NULL,
        [StatusStaleOn]         DATETIME2 (3)  NULL,
        CONSTRAINT [PK_ShipmentPacket] PRIMARY KEY CLUSTERED ([Id] ASC),
        CONSTRAINT [UQ_ShipmentPacket_Event] UNIQUE NONCLUSTERED ([SiteRef] ASC, [OrderNumber] ASC, [ShipDate] ASC)
    )
    PRINT 'Created dbo.ShipmentPacket';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ShipmentPacket_TransmissionStatus_CreatedOn' AND object_id = OBJECT_ID(N'dbo.ShipmentPacket'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_ShipmentPacket_TransmissionStatus_CreatedOn]
        ON [dbo].[ShipmentPacket]([TransmissionStatus] ASC, [CreatedOn] DESC)
        INCLUDE([SiteRef], [CustNumSnapshot], [DocumentStatus])
    PRINT 'Created IX_ShipmentPacket_TransmissionStatus_CreatedOn';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ShipmentPacket_StatusStaleOn' AND object_id = OBJECT_ID(N'dbo.ShipmentPacket'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_ShipmentPacket_StatusStaleOn]
        ON [dbo].[ShipmentPacket]([StatusStaleOn] ASC)
        INCLUDE([CustNumSnapshot], [CustSeqSnapshot], [SiteRef]) WHERE ([StatusStaleOn] IS NOT NULL)
    PRINT 'Created IX_ShipmentPacket_StatusStaleOn';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ShipmentPacket_SiteRef_OrderNumber' AND object_id = OBJECT_ID(N'dbo.ShipmentPacket'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_ShipmentPacket_SiteRef_OrderNumber]
        ON [dbo].[ShipmentPacket]([SiteRef] ASC, [OrderNumber] ASC)
    PRINT 'Created IX_ShipmentPacket_SiteRef_OrderNumber';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ShipmentPacket_DocumentStatus_CreatedOn' AND object_id = OBJECT_ID(N'dbo.ShipmentPacket'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_ShipmentPacket_DocumentStatus_CreatedOn]
        ON [dbo].[ShipmentPacket]([DocumentStatus] ASC, [CreatedOn] DESC)
        INCLUDE([SiteRef], [CustNumSnapshot], [TransmissionStatus])
    PRINT 'Created IX_ShipmentPacket_DocumentStatus_CreatedOn';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_AuditEvent_OccurredOn' AND parent_object_id = OBJECT_ID(N'dbo.AuditEvent'))
BEGIN
    ALTER TABLE [dbo].[AuditEvent]
        ADD CONSTRAINT [DF_AuditEvent_OccurredOn] DEFAULT (sysutcdatetime()) FOR [OccurredOn]
    PRINT 'Created DF_AuditEvent_OccurredOn';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_CustomerContact_IsActive' AND parent_object_id = OBJECT_ID(N'dbo.CustomerContact'))
BEGIN
    ALTER TABLE [dbo].[CustomerContact]
        ADD CONSTRAINT [DF_CustomerContact_IsActive] DEFAULT ((1)) FOR [IsActive]
    PRINT 'Created DF_CustomerContact_IsActive';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_CustomerContact_CreatedOn' AND parent_object_id = OBJECT_ID(N'dbo.CustomerContact'))
BEGIN
    ALTER TABLE [dbo].[CustomerContact]
        ADD CONSTRAINT [DF_CustomerContact_CreatedOn] DEFAULT (sysutcdatetime()) FOR [CreatedOn]
    PRINT 'Created DF_CustomerContact_CreatedOn';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_CustomerContact_RecipientType' AND parent_object_id = OBJECT_ID(N'dbo.CustomerContact'))
BEGIN
    ALTER TABLE [dbo].[CustomerContact]
        ADD CONSTRAINT [DF_CustomerContact_RecipientType] DEFAULT (N'To') FOR [RecipientType]
    PRINT 'Created DF_CustomerContact_RecipientType';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_CustomerDocumentRequirement_CreatedOn' AND parent_object_id = OBJECT_ID(N'dbo.CustomerDocumentRequirement'))
BEGIN
    ALTER TABLE [dbo].[CustomerDocumentRequirement]
        ADD CONSTRAINT [DF_CustomerDocumentRequirement_CreatedOn] DEFAULT (sysutcdatetime()) FOR [CreatedOn]
    PRINT 'Created DF_CustomerDocumentRequirement_CreatedOn';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_CustomerDocumentRequirement_IsRequired' AND parent_object_id = OBJECT_ID(N'dbo.CustomerDocumentRequirement'))
BEGIN
    ALTER TABLE [dbo].[CustomerDocumentRequirement]
        ADD CONSTRAINT [DF_CustomerDocumentRequirement_IsRequired] DEFAULT ((1)) FOR [IsRequired]
    PRINT 'Created DF_CustomerDocumentRequirement_IsRequired';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_CustomerDocumentRequirement_IsActive' AND parent_object_id = OBJECT_ID(N'dbo.CustomerDocumentRequirement'))
BEGIN
    ALTER TABLE [dbo].[CustomerDocumentRequirement]
        ADD CONSTRAINT [DF_CustomerDocumentRequirement_IsActive] DEFAULT ((1)) FOR [IsActive]
    PRINT 'Created DF_CustomerDocumentRequirement_IsActive';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_DocumentType_SortOrder' AND parent_object_id = OBJECT_ID(N'dbo.DocumentType'))
BEGIN
    ALTER TABLE [dbo].[DocumentType]
        ADD CONSTRAINT [DF_DocumentType_SortOrder] DEFAULT ((0)) FOR [SortOrder]
    PRINT 'Created DF_DocumentType_SortOrder';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_DocumentType_IsActive' AND parent_object_id = OBJECT_ID(N'dbo.DocumentType'))
BEGIN
    ALTER TABLE [dbo].[DocumentType]
        ADD CONSTRAINT [DF_DocumentType_IsActive] DEFAULT ((1)) FOR [IsActive]
    PRINT 'Created DF_DocumentType_IsActive';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_DocumentType_CreatedOn' AND parent_object_id = OBJECT_ID(N'dbo.DocumentType'))
BEGIN
    ALTER TABLE [dbo].[DocumentType]
        ADD CONSTRAINT [DF_DocumentType_CreatedOn] DEFAULT (sysutcdatetime()) FOR [CreatedOn]
    PRINT 'Created DF_DocumentType_CreatedOn';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_EmailSend_SendBatch' AND parent_object_id = OBJECT_ID(N'dbo.EmailSend'))
BEGIN
    ALTER TABLE [dbo].[EmailSend]
        ADD CONSTRAINT [DF_EmailSend_SendBatch] DEFAULT ((1)) FOR [SendBatch]
    PRINT 'Created DF_EmailSend_SendBatch';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_EmailSend_SentOn' AND parent_object_id = OBJECT_ID(N'dbo.EmailSend'))
BEGIN
    ALTER TABLE [dbo].[EmailSend]
        ADD CONSTRAINT [DF_EmailSend_SentOn] DEFAULT (sysutcdatetime()) FOR [SentOn]
    PRINT 'Created DF_EmailSend_SentOn';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_PacketRequirementWaiver_WaivedOn' AND parent_object_id = OBJECT_ID(N'dbo.PacketRequirementWaiver'))
BEGIN
    ALTER TABLE [dbo].[PacketRequirementWaiver]
        ADD CONSTRAINT [DF_PacketRequirementWaiver_WaivedOn] DEFAULT (sysutcdatetime()) FOR [WaivedOn]
    PRINT 'Created DF_PacketRequirementWaiver_WaivedOn';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_PacketRequirementWaiver_IsActive' AND parent_object_id = OBJECT_ID(N'dbo.PacketRequirementWaiver'))
BEGIN
    ALTER TABLE [dbo].[PacketRequirementWaiver]
        ADD CONSTRAINT [DF_PacketRequirementWaiver_IsActive] DEFAULT ((1)) FOR [IsActive]
    PRINT 'Created DF_PacketRequirementWaiver_IsActive';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_PacketTrackingNumber_SyncedOn' AND parent_object_id = OBJECT_ID(N'dbo.PacketTrackingNumber'))
BEGIN
    ALTER TABLE [dbo].[PacketTrackingNumber]
        ADD CONSTRAINT [DF_PacketTrackingNumber_SyncedOn] DEFAULT (sysutcdatetime()) FOR [SyncedOn]
    PRINT 'Created DF_PacketTrackingNumber_SyncedOn';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_ShipCarrier_IsActive' AND parent_object_id = OBJECT_ID(N'dbo.ShipCarrier'))
BEGIN
    ALTER TABLE [dbo].[ShipCarrier]
        ADD CONSTRAINT [DF_ShipCarrier_IsActive] DEFAULT ((1)) FOR [IsActive]
    PRINT 'Created DF_ShipCarrier_IsActive';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_ShipCarrier_CreatedOn' AND parent_object_id = OBJECT_ID(N'dbo.ShipCarrier'))
BEGIN
    ALTER TABLE [dbo].[ShipCarrier]
        ADD CONSTRAINT [DF_ShipCarrier_CreatedOn] DEFAULT (sysutcdatetime()) FOR [CreatedOn]
    PRINT 'Created DF_ShipCarrier_CreatedOn';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_ShipCarrier_CreatedBy' AND parent_object_id = OBJECT_ID(N'dbo.ShipCarrier'))
BEGIN
    ALTER TABLE [dbo].[ShipCarrier]
        ADD CONSTRAINT [DF_ShipCarrier_CreatedBy] DEFAULT (N'v1.10 seed') FOR [CreatedBy]
    PRINT 'Created DF_ShipCarrier_CreatedBy';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_ShipmentDocument_UploadedOn' AND parent_object_id = OBJECT_ID(N'dbo.ShipmentDocument'))
BEGIN
    ALTER TABLE [dbo].[ShipmentDocument]
        ADD CONSTRAINT [DF_ShipmentDocument_UploadedOn] DEFAULT (sysutcdatetime()) FOR [UploadedOn]
    PRINT 'Created DF_ShipmentDocument_UploadedOn';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_ShipmentDocument_Source' AND parent_object_id = OBJECT_ID(N'dbo.ShipmentDocument'))
BEGIN
    ALTER TABLE [dbo].[ShipmentDocument]
        ADD CONSTRAINT [DF_ShipmentDocument_Source] DEFAULT (N'Uploaded') FOR [Source]
    PRINT 'Created DF_ShipmentDocument_Source';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_ShipmentDocument_IsDeleted' AND parent_object_id = OBJECT_ID(N'dbo.ShipmentDocument'))
BEGIN
    ALTER TABLE [dbo].[ShipmentDocument]
        ADD CONSTRAINT [DF_ShipmentDocument_IsDeleted] DEFAULT ((0)) FOR [IsDeleted]
    PRINT 'Created DF_ShipmentDocument_IsDeleted';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_ShipmentPacket_SuppliedDocumentCount' AND parent_object_id = OBJECT_ID(N'dbo.ShipmentPacket'))
BEGIN
    ALTER TABLE [dbo].[ShipmentPacket]
        ADD CONSTRAINT [DF_ShipmentPacket_SuppliedDocumentCount] DEFAULT ((0)) FOR [SuppliedDocumentCount]
    PRINT 'Created DF_ShipmentPacket_SuppliedDocumentCount';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_ShipmentPacket_RequiredDocumentCount' AND parent_object_id = OBJECT_ID(N'dbo.ShipmentPacket'))
BEGIN
    ALTER TABLE [dbo].[ShipmentPacket]
        ADD CONSTRAINT [DF_ShipmentPacket_RequiredDocumentCount] DEFAULT ((0)) FOR [RequiredDocumentCount]
    PRINT 'Created DF_ShipmentPacket_RequiredDocumentCount';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_ShipmentPacket_DocumentStatus' AND parent_object_id = OBJECT_ID(N'dbo.ShipmentPacket'))
BEGIN
    ALTER TABLE [dbo].[ShipmentPacket]
        ADD CONSTRAINT [DF_ShipmentPacket_DocumentStatus] DEFAULT (N'Yellow') FOR [DocumentStatus]
    PRINT 'Created DF_ShipmentPacket_DocumentStatus';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_ShipmentPacket_TransmissionStatus' AND parent_object_id = OBJECT_ID(N'dbo.ShipmentPacket'))
BEGIN
    ALTER TABLE [dbo].[ShipmentPacket]
        ADD CONSTRAINT [DF_ShipmentPacket_TransmissionStatus] DEFAULT (N'NotSent') FOR [TransmissionStatus]
    PRINT 'Created DF_ShipmentPacket_TransmissionStatus';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'DF_ShipmentPacket_CreatedOn' AND parent_object_id = OBJECT_ID(N'dbo.ShipmentPacket'))
BEGIN
    ALTER TABLE [dbo].[ShipmentPacket]
        ADD CONSTRAINT [DF_ShipmentPacket_CreatedOn] DEFAULT (sysutcdatetime()) FOR [CreatedOn]
    PRINT 'Created DF_ShipmentPacket_CreatedOn';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'FK_AuditEvent_ShipmentDocument' AND parent_object_id = OBJECT_ID(N'dbo.AuditEvent'))
BEGIN
    ALTER TABLE [dbo].[AuditEvent] WITH NOCHECK
        ADD CONSTRAINT [FK_AuditEvent_ShipmentDocument] FOREIGN KEY ([ShipmentDocumentId]) REFERENCES [dbo].[ShipmentDocument] ([Id])
    PRINT 'Created FK_AuditEvent_ShipmentDocument';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'FK_AuditEvent_Packet' AND parent_object_id = OBJECT_ID(N'dbo.AuditEvent'))
BEGIN
    ALTER TABLE [dbo].[AuditEvent] WITH NOCHECK
        ADD CONSTRAINT [FK_AuditEvent_Packet] FOREIGN KEY ([PacketId]) REFERENCES [dbo].[ShipmentPacket] ([Id])
    PRINT 'Created FK_AuditEvent_Packet';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'FK_AuditEvent_EmailSend' AND parent_object_id = OBJECT_ID(N'dbo.AuditEvent'))
BEGIN
    ALTER TABLE [dbo].[AuditEvent] WITH NOCHECK
        ADD CONSTRAINT [FK_AuditEvent_EmailSend] FOREIGN KEY ([EmailSendId]) REFERENCES [dbo].[EmailSend] ([Id])
    PRINT 'Created FK_AuditEvent_EmailSend';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'FK_AuditEvent_DocumentType' AND parent_object_id = OBJECT_ID(N'dbo.AuditEvent'))
BEGIN
    ALTER TABLE [dbo].[AuditEvent] WITH NOCHECK
        ADD CONSTRAINT [FK_AuditEvent_DocumentType] FOREIGN KEY ([DocumentTypeId]) REFERENCES [dbo].[DocumentType] ([Id])
    PRINT 'Created FK_AuditEvent_DocumentType';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'FK_CustomerContact_DocumentType' AND parent_object_id = OBJECT_ID(N'dbo.CustomerContact'))
BEGIN
    ALTER TABLE [dbo].[CustomerContact] WITH NOCHECK
        ADD CONSTRAINT [FK_CustomerContact_DocumentType] FOREIGN KEY ([DocumentTypeId]) REFERENCES [dbo].[DocumentType] ([Id])
    PRINT 'Created FK_CustomerContact_DocumentType';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'FK_CustomerDocumentRequirement_DocumentType' AND parent_object_id = OBJECT_ID(N'dbo.CustomerDocumentRequirement'))
BEGIN
    ALTER TABLE [dbo].[CustomerDocumentRequirement] WITH NOCHECK
        ADD CONSTRAINT [FK_CustomerDocumentRequirement_DocumentType] FOREIGN KEY ([DocumentTypeId]) REFERENCES [dbo].[DocumentType] ([Id])
    PRINT 'Created FK_CustomerDocumentRequirement_DocumentType';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'FK_EmailRecipient_EmailSend' AND parent_object_id = OBJECT_ID(N'dbo.EmailRecipient'))
BEGIN
    ALTER TABLE [dbo].[EmailRecipient] WITH NOCHECK
        ADD CONSTRAINT [FK_EmailRecipient_EmailSend] FOREIGN KEY ([EmailSendId]) REFERENCES [dbo].[EmailSend] ([Id])
    PRINT 'Created FK_EmailRecipient_EmailSend';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'FK_EmailSend_Packet' AND parent_object_id = OBJECT_ID(N'dbo.EmailSend'))
BEGIN
    ALTER TABLE [dbo].[EmailSend] WITH NOCHECK
        ADD CONSTRAINT [FK_EmailSend_Packet] FOREIGN KEY ([PacketId]) REFERENCES [dbo].[ShipmentPacket] ([Id])
    PRINT 'Created FK_EmailSend_Packet';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'FK_EmailSendDocument_EmailSend' AND parent_object_id = OBJECT_ID(N'dbo.EmailSendDocument'))
BEGIN
    ALTER TABLE [dbo].[EmailSendDocument] WITH NOCHECK
        ADD CONSTRAINT [FK_EmailSendDocument_EmailSend] FOREIGN KEY ([EmailSendId]) REFERENCES [dbo].[EmailSend] ([Id])
    PRINT 'Created FK_EmailSendDocument_EmailSend';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'FK_EmailSendDocument_ShipmentDocument' AND parent_object_id = OBJECT_ID(N'dbo.EmailSendDocument'))
BEGIN
    ALTER TABLE [dbo].[EmailSendDocument] WITH NOCHECK
        ADD CONSTRAINT [FK_EmailSendDocument_ShipmentDocument] FOREIGN KEY ([ShipmentDocumentId]) REFERENCES [dbo].[ShipmentDocument] ([Id])
    PRINT 'Created FK_EmailSendDocument_ShipmentDocument';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'FK_PacketRequirementWaiver_Packet' AND parent_object_id = OBJECT_ID(N'dbo.PacketRequirementWaiver'))
BEGIN
    ALTER TABLE [dbo].[PacketRequirementWaiver] WITH NOCHECK
        ADD CONSTRAINT [FK_PacketRequirementWaiver_Packet] FOREIGN KEY ([PacketId]) REFERENCES [dbo].[ShipmentPacket] ([Id])
    PRINT 'Created FK_PacketRequirementWaiver_Packet';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'FK_PacketRequirementWaiver_DocumentType' AND parent_object_id = OBJECT_ID(N'dbo.PacketRequirementWaiver'))
BEGIN
    ALTER TABLE [dbo].[PacketRequirementWaiver] WITH NOCHECK
        ADD CONSTRAINT [FK_PacketRequirementWaiver_DocumentType] FOREIGN KEY ([DocumentTypeId]) REFERENCES [dbo].[DocumentType] ([Id])
    PRINT 'Created FK_PacketRequirementWaiver_DocumentType';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'FK_PacketTrackingNumber_Packet' AND parent_object_id = OBJECT_ID(N'dbo.PacketTrackingNumber'))
BEGIN
    ALTER TABLE [dbo].[PacketTrackingNumber] WITH NOCHECK
        ADD CONSTRAINT [FK_PacketTrackingNumber_Packet] FOREIGN KEY ([PacketId]) REFERENCES [dbo].[ShipmentPacket] ([Id])
    PRINT 'Created FK_PacketTrackingNumber_Packet';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'FK_ShipmentDocument_DocumentType' AND parent_object_id = OBJECT_ID(N'dbo.ShipmentDocument'))
BEGIN
    ALTER TABLE [dbo].[ShipmentDocument] WITH NOCHECK
        ADD CONSTRAINT [FK_ShipmentDocument_DocumentType] FOREIGN KEY ([DocumentTypeId]) REFERENCES [dbo].[DocumentType] ([Id])
    PRINT 'Created FK_ShipmentDocument_DocumentType';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'FK_ShipmentDocument_Packet' AND parent_object_id = OBJECT_ID(N'dbo.ShipmentDocument'))
BEGIN
    ALTER TABLE [dbo].[ShipmentDocument] WITH NOCHECK
        ADD CONSTRAINT [FK_ShipmentDocument_Packet] FOREIGN KEY ([PacketId]) REFERENCES [dbo].[ShipmentPacket] ([Id])
    PRINT 'Created FK_ShipmentDocument_Packet';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'FK_ShipmentDocument_ReplacedBy' AND parent_object_id = OBJECT_ID(N'dbo.ShipmentDocument'))
BEGIN
    ALTER TABLE [dbo].[ShipmentDocument] WITH NOCHECK
        ADD CONSTRAINT [FK_ShipmentDocument_ReplacedBy] FOREIGN KEY ([ReplacedByDocumentId]) REFERENCES [dbo].[ShipmentDocument] ([Id])
    PRINT 'Created FK_ShipmentDocument_ReplacedBy';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'CK_AuditEvent_EventType' AND parent_object_id = OBJECT_ID(N'dbo.AuditEvent'))
BEGIN
    ALTER TABLE [dbo].[AuditEvent] WITH NOCHECK
        ADD CONSTRAINT [CK_AuditEvent_EventType] CHECK ([EventType]=N'RequirementWaiverRevoked' OR [EventType]=N'RequirementWaived' OR [EventType]=N'DistributionBlocked' OR [EventType]=N'DistributionFailed' OR [EventType]=N'DistributionSent' OR [EventType]=N'DocumentStatusChanged' OR [EventType]=N'UploadRejected' OR [EventType]=N'DocumentRemoved' OR [EventType]=N'DocumentReplaced' OR [EventType]=N'DocumentUploaded' OR [EventType]=N'TrackingNumbersAdded' OR [EventType]=N'TransactionCreated')
    PRINT 'Created CK_AuditEvent_EventType';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'CK_AuditEvent_Result' AND parent_object_id = OBJECT_ID(N'dbo.AuditEvent'))
BEGIN
    ALTER TABLE [dbo].[AuditEvent] WITH NOCHECK
        ADD CONSTRAINT [CK_AuditEvent_Result] CHECK ([Result] IS NULL OR ([Result]=N'Rejected' OR [Result]=N'Failed' OR [Result]=N'Success'))
    PRINT 'Created CK_AuditEvent_Result';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'CK_CustomerContact_RecipientType' AND parent_object_id = OBJECT_ID(N'dbo.CustomerContact'))
BEGIN
    ALTER TABLE [dbo].[CustomerContact] WITH NOCHECK
        ADD CONSTRAINT [CK_CustomerContact_RecipientType] CHECK ([RecipientType]=N'BCC' OR [RecipientType]=N'CC' OR [RecipientType]=N'To')
    PRINT 'Created CK_CustomerContact_RecipientType';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'CK_EmailRecipient_RecipientType' AND parent_object_id = OBJECT_ID(N'dbo.EmailRecipient'))
BEGIN
    ALTER TABLE [dbo].[EmailRecipient] WITH NOCHECK
        ADD CONSTRAINT [CK_EmailRecipient_RecipientType] CHECK ([RecipientType]=N'BCC' OR [RecipientType]=N'CC' OR [RecipientType]=N'To')
    PRINT 'Created CK_EmailRecipient_RecipientType';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'CK_EmailSend_Status' AND parent_object_id = OBJECT_ID(N'dbo.EmailSend'))
BEGIN
    ALTER TABLE [dbo].[EmailSend] WITH NOCHECK
        ADD CONSTRAINT [CK_EmailSend_Status] CHECK ([Status]=N'Failed' OR [Status]=N'Sent' OR [Status]=N'Queued')
    PRINT 'Created CK_EmailSend_Status';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'CK_PacketRequirementWaiver_Reason' AND parent_object_id = OBJECT_ID(N'dbo.PacketRequirementWaiver'))
BEGIN
    ALTER TABLE [dbo].[PacketRequirementWaiver] WITH NOCHECK
        ADD CONSTRAINT [CK_PacketRequirementWaiver_Reason] CHECK ([Reason]=N'Other' OR [Reason]=N'ByAgreement' OR [Reason]=N'CustomerConfirmed' OR [Reason]=N'SuppliedDirectly' OR [Reason]=N'NotApplicable')
    PRINT 'Created CK_PacketRequirementWaiver_Reason';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'CK_PacketRequirementWaiver_Revocation' AND parent_object_id = OBJECT_ID(N'dbo.PacketRequirementWaiver'))
BEGIN
    ALTER TABLE [dbo].[PacketRequirementWaiver] WITH NOCHECK
        ADD CONSTRAINT [CK_PacketRequirementWaiver_Revocation] CHECK ([IsActive]=(1) AND [RevokedOn] IS NULL AND [RevokedBy] IS NULL OR [IsActive]=(0) AND [RevokedOn] IS NOT NULL AND [RevokedBy] IS NOT NULL)
    PRINT 'Created CK_PacketRequirementWaiver_Revocation';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'CK_ShipmentDocument_Source' AND parent_object_id = OBJECT_ID(N'dbo.ShipmentDocument'))
BEGIN
    ALTER TABLE [dbo].[ShipmentDocument] WITH NOCHECK
        ADD CONSTRAINT [CK_ShipmentDocument_Source] CHECK ([Source]=N'Generated' OR [Source]=N'Uploaded')
    PRINT 'Created CK_ShipmentDocument_Source';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'CK_ShipmentPacket_DocumentStatus' AND parent_object_id = OBJECT_ID(N'dbo.ShipmentPacket'))
BEGIN
    ALTER TABLE [dbo].[ShipmentPacket] WITH NOCHECK
        ADD CONSTRAINT [CK_ShipmentPacket_DocumentStatus] CHECK ([DocumentStatus]=N'Green' OR [DocumentStatus]=N'Yellow' OR [DocumentStatus]=N'Red')
    PRINT 'Created CK_ShipmentPacket_DocumentStatus';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'CK_ShipmentPacket_DocumentCounts' AND parent_object_id = OBJECT_ID(N'dbo.ShipmentPacket'))
BEGIN
    ALTER TABLE [dbo].[ShipmentPacket] WITH NOCHECK
        ADD CONSTRAINT [CK_ShipmentPacket_DocumentCounts] CHECK ([RequiredDocumentCount]>=(0) AND [SuppliedDocumentCount]>=(0) AND [SuppliedDocumentCount]<=[RequiredDocumentCount])
    PRINT 'Created CK_ShipmentPacket_DocumentCounts';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'CK_ShipmentPacket_TransmissionStatus' AND parent_object_id = OBJECT_ID(N'dbo.ShipmentPacket'))
BEGIN
    ALTER TABLE [dbo].[ShipmentPacket] WITH NOCHECK
        ADD CONSTRAINT [CK_ShipmentPacket_TransmissionStatus] CHECK ([TransmissionStatus]=N'Failed' OR [TransmissionStatus]=N'PartiallySent' OR [TransmissionStatus]=N'Sent' OR [TransmissionStatus]=N'NotSent')
    PRINT 'Created CK_ShipmentPacket_TransmissionStatus';
END
GO

ALTER TABLE [dbo].[AuditEvent] WITH CHECK CHECK CONSTRAINT [FK_AuditEvent_ShipmentDocument];

ALTER TABLE [dbo].[AuditEvent] WITH CHECK CHECK CONSTRAINT [FK_AuditEvent_Packet];

ALTER TABLE [dbo].[AuditEvent] WITH CHECK CHECK CONSTRAINT [FK_AuditEvent_EmailSend];

ALTER TABLE [dbo].[AuditEvent] WITH CHECK CHECK CONSTRAINT [FK_AuditEvent_DocumentType];

ALTER TABLE [dbo].[CustomerContact] WITH CHECK CHECK CONSTRAINT [FK_CustomerContact_DocumentType];

ALTER TABLE [dbo].[CustomerDocumentRequirement] WITH CHECK CHECK CONSTRAINT [FK_CustomerDocumentRequirement_DocumentType];

ALTER TABLE [dbo].[EmailRecipient] WITH CHECK CHECK CONSTRAINT [FK_EmailRecipient_EmailSend];

ALTER TABLE [dbo].[EmailSend] WITH CHECK CHECK CONSTRAINT [FK_EmailSend_Packet];

ALTER TABLE [dbo].[EmailSendDocument] WITH CHECK CHECK CONSTRAINT [FK_EmailSendDocument_EmailSend];

ALTER TABLE [dbo].[EmailSendDocument] WITH CHECK CHECK CONSTRAINT [FK_EmailSendDocument_ShipmentDocument];

ALTER TABLE [dbo].[PacketRequirementWaiver] WITH CHECK CHECK CONSTRAINT [FK_PacketRequirementWaiver_Packet];

ALTER TABLE [dbo].[PacketRequirementWaiver] WITH CHECK CHECK CONSTRAINT [FK_PacketRequirementWaiver_DocumentType];

ALTER TABLE [dbo].[PacketTrackingNumber] WITH CHECK CHECK CONSTRAINT [FK_PacketTrackingNumber_Packet];

ALTER TABLE [dbo].[ShipmentDocument] WITH CHECK CHECK CONSTRAINT [FK_ShipmentDocument_DocumentType];

ALTER TABLE [dbo].[ShipmentDocument] WITH CHECK CHECK CONSTRAINT [FK_ShipmentDocument_Packet];

ALTER TABLE [dbo].[ShipmentDocument] WITH CHECK CHECK CONSTRAINT [FK_ShipmentDocument_ReplacedBy];

ALTER TABLE [dbo].[AuditEvent] WITH CHECK CHECK CONSTRAINT [CK_AuditEvent_EventType];

ALTER TABLE [dbo].[AuditEvent] WITH CHECK CHECK CONSTRAINT [CK_AuditEvent_Result];

ALTER TABLE [dbo].[CustomerContact] WITH CHECK CHECK CONSTRAINT [CK_CustomerContact_RecipientType];

ALTER TABLE [dbo].[EmailRecipient] WITH CHECK CHECK CONSTRAINT [CK_EmailRecipient_RecipientType];

ALTER TABLE [dbo].[EmailSend] WITH CHECK CHECK CONSTRAINT [CK_EmailSend_Status];

ALTER TABLE [dbo].[PacketRequirementWaiver] WITH CHECK CHECK CONSTRAINT [CK_PacketRequirementWaiver_Reason];

ALTER TABLE [dbo].[PacketRequirementWaiver] WITH CHECK CHECK CONSTRAINT [CK_PacketRequirementWaiver_Revocation];

ALTER TABLE [dbo].[ShipmentDocument] WITH CHECK CHECK CONSTRAINT [CK_ShipmentDocument_Source];

ALTER TABLE [dbo].[ShipmentPacket] WITH CHECK CHECK CONSTRAINT [CK_ShipmentPacket_DocumentStatus];

ALTER TABLE [dbo].[ShipmentPacket] WITH CHECK CHECK CONSTRAINT [CK_ShipmentPacket_DocumentCounts];

ALTER TABLE [dbo].[ShipmentPacket] WITH CHECK CHECK CONSTRAINT [CK_ShipmentPacket_TransmissionStatus]
GO


----------------------------------------------------------------------------------
-- 5a. Later schema: Piyovi mapping, usage tracking, import history
----------------------------------------------------------------------------------

-- dbo.DocumentType.PiyoviDocumentTypes - which Piyovi documentType values file as
-- each Hermes document type, e.g. carrier_label_46, generic_bol. Comma separated,
-- NULL for none. Maintained on the Document Catalogue screen; section 6 seeds it.
IF COL_LENGTH(N'dbo.DocumentType', N'PiyoviDocumentTypes') IS NULL
BEGIN
    ALTER TABLE [dbo].[DocumentType]
        ADD [PiyoviDocumentTypes] NVARCHAR (200) NULL
    PRINT 'Added dbo.DocumentType.PiyoviDocumentTypes';
END
ELSE
    PRINT 'dbo.DocumentType.PiyoviDocumentTypes already present';
GO

-- dbo.UsageEvent - one row per page shown, or per use of a feature that leaves no
-- other trace. Feeds the visit figures on Admin > Metrics.
--   VisitId     One Blazor circuit - a browser tab from opening Hermes to closing it.
--   Name        The page path with ids folded out (/shipment/{id}), or a feature name.
--   OccurredOn  Server local time, like every other Hermes timestamp, so days line up.
IF OBJECT_ID(N'dbo.UsageEvent', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[UsageEvent] (
        [Id]          BIGINT            IDENTITY (1, 1) NOT NULL,
        [OccurredOn]  DATETIME2 (3)     NOT NULL,
        [UserName]    NVARCHAR (100)    NOT NULL,
        [VisitId]     UNIQUEIDENTIFIER  NOT NULL,
        [EventType]   NVARCHAR (20)     NOT NULL,
        [Name]        NVARCHAR (200)    NOT NULL,
        CONSTRAINT [PK_UsageEvent] PRIMARY KEY CLUSTERED ([Id] ASC)
    )
    PRINT 'Created dbo.UsageEvent';
END
ELSE
    PRINT 'dbo.UsageEvent already present';
GO

IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE name = N'CK_UsageEvent_EventType' AND parent_object_id = OBJECT_ID(N'dbo.UsageEvent'))
BEGIN
    ALTER TABLE [dbo].[UsageEvent]
        ADD CONSTRAINT [CK_UsageEvent_EventType] CHECK ([EventType]=N'PageView' OR [EventType]=N'Feature')
    PRINT 'Created CK_UsageEvent_EventType';
END
GO

-- Every Metrics query is a date range, and these columns are all it reads.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_UsageEvent_OccurredOn' AND object_id = OBJECT_ID(N'dbo.UsageEvent'))
BEGIN
    CREATE NONCLUSTERED INDEX [IX_UsageEvent_OccurredOn]
        ON [dbo].[UsageEvent]([OccurredOn] ASC)
        INCLUDE([UserName], [VisitId], [EventType], [Name])
    PRINT 'Created IX_UsageEvent_OccurredOn';
END
GO

-- The journal behind Admin > Bulk Import > Undo.
--   dbo.ImportBatch        One applied import file: who, when, which file, and whether
--                          it has since been undone. Files that changed nothing are
--                          not recorded.
--   dbo.ImportBatchChange  One requirement or recipient the file created or changed,
--                          with the values it held before, so undo can restore them.
-- ImportedOn is UTC, to the millisecond, and every row the import wrote carries exactly
-- that value as its CreatedOn or ModifiedOn. Undo relies on it to leave alone any row
-- someone has changed since.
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

----------------------------------------------------------------------------------
-- 6. Reference data
--
--    The document catalogue and the Syteline ship codes. Both are reference data
--    the application reads at runtime, not sample data - the checklist cannot be
--    configured without the catalogue, and carrier names resolve through the ship
--    codes.
----------------------------------------------------------------------------------

DECLARE @catalogue TABLE
(
    Code NVARCHAR(20), Name NVARCHAR(100), Description NVARCHAR(400),
    TypicalSource NVARCHAR(100), Acquisition NVARCHAR(40),
    AllowedExtensions NVARCHAR(200), SortOrder INT, IsActive BIT
);

-- AllowedExtensions is NULL throughout, which means the document accepts any file
-- type. It was '.pdf' on every row, which is how the catalogue shipped and which made
-- the application-wide acceptance of any file type invisible: every document still
-- refused everything but a PDF. A technician holding a .docx packing slip or a
-- photographed certificate could not file it at all.
--
-- Restricting a type is now an administrator's decision on the Document Catalogue
-- screen rather than something the install script decides for them.
INSERT @catalogue (Code, Name, Description, TypicalSource, Acquisition, AllowedExtensions, SortOrder, IsActive) VALUES
    (N'PACKSLIP', N'Packing Slip', NULL, N'Syteline', N'Manual', NULL, 10, 1),
    (N'COMMINV', N'Commercial Invoice', NULL, N'Syteline', N'Manual', NULL, 20, 1),
    (N'PROFORMA', N'Pro Forma/Credit Memo/Invoice', NULL, N'Syteline', N'Manual', NULL, 30, 1),
    (N'COO', N'Certificate of Origin', NULL, N'Syteline', N'Manual', NULL, 40, 1),
    (N'USMCA', N'USMCA', NULL, N'Syteline', N'Manual', NULL, 50, 1),
    (N'SHIPNOTIF', N'Ship Notification', NULL, N'Piyovi TMS; Syteline (DocTrac)', N'Manual', NULL, 60, 1),
    (N'BOL', N'Bill of Lading', NULL, N'Piyovi TMS; Shipping Technician', N'Manual', NULL, 70, 1),
    (N'CBOL', N'Carrier Bill of Lading', NULL, N'Piyovi TMS; Shipping Technician', N'Manual', NULL, 80, 1),
    (N'MBOL', N'Master Bill of Lading', NULL, N'Piyovi TMS; Shipping Technician', N'Manual', NULL, 90, 1),
    (N'CMANIFEST', N'Carrier Manifest', NULL, N'Piyovi TMS; Shipping Technician', N'Manual', NULL, 100, 1),
    (N'MANIFEST', N'Manifest', NULL, N'N/A', N'Manual', NULL, 110, 1),
    (N'SHIPLBL', N'Ship Label', NULL, N'Piyovi TMS; Shipping Technician', N'Manual', NULL, 120, 1),
    (N'ADG', N'Air Dangerous Goods', NULL, N'Piyovi TMS; Shipping Technician', N'Manual', NULL, 130, 1),
    (N'GDG', N'Ground Dangerous Goods', NULL, N'Piyovi TMS; Shipping Technician', N'Manual', NULL, 140, 1),
    (N'CCINV', N'Commercial Carrier Invoice', NULL, N'Piyovi TMS', N'Manual', NULL, 150, 1),
    (N'CCONSINV', N'Commercial Consular Invoice', NULL, N'Shipping Technician', N'Manual', NULL, 160, 1),
    (N'SLI', N'Shipper''s Letter(s) of Instruction', NULL, N'Shipping Technician', N'Manual', NULL, 170, 1),
    (N'KCOO', N'Korea Certificate of Origin', NULL, N'Shipping Technician', N'Manual', NULL, 180, 1),
    (N'CUSTOMDOC', N'Custom Document', NULL, N'Shipping Technician', N'Manual', NULL, 190, 1),
    (N'COA', N'Certificate of Analysis', NULL, N'Web Application', N'Manual', NULL, 200, 1),
    (N'SDS', N'(M)SDS', NULL, N'Web Application', N'Manual', NULL, 210, 1);

INSERT dbo.DocumentType (Code, Name, Description, TypicalSource, AcquisitionMethod, AllowedExtensions, SortOrder, IsActive, CreatedOn, CreatedBy)
SELECT c.Code, c.Name, c.Description, c.TypicalSource, c.Acquisition, c.AllowedExtensions, c.SortOrder, c.IsActive, SYSUTCDATETIME(), N'install'
FROM   @catalogue c
WHERE  NOT EXISTS (SELECT 1 FROM dbo.DocumentType d WHERE d.Code = c.Code);

-- Environments installed before the catalogue stopped restricting file types still hold
-- '.pdf' on every row, so they would keep refusing everything else no matter what the
-- application now allows. Clear it.
--
-- Deliberately narrow. Only rows this script created (CreatedBy = 'install') and that
-- nobody has edited since (ModifiedOn IS NULL) are touched, and only where the value is
-- still exactly the seeded '.pdf'. An administrator who has restricted a type on purpose
-- keeps their restriction, including through a re-run - the script is run again on every
-- deployment, and silently undoing someone's configuration each time would be worse than
-- the problem being fixed.
UPDATE dbo.DocumentType
SET    AllowedExtensions = NULL
WHERE  AllowedExtensions = N'.pdf'
AND    CreatedBy = N'install'
AND    ModifiedOn IS NULL
AND    Code IN (SELECT Code FROM @catalogue);

IF @@ROWCOUNT > 0
    PRINT N'Cleared the seeded .pdf restriction from the document catalogue.';
ELSE
    PRINT N'Document catalogue file types already unrestricted or set by an administrator.';
DECLARE @typeCount INT = (SELECT COUNT(*) FROM dbo.DocumentType);
PRINT CONCAT('Document catalogue: ', @typeCount, ' type(s)');
GO

DECLARE @carriers TABLE (ShipCode NVARCHAR(20), Description NVARCHAR(200), CarrierCode NVARCHAR(40), IsActive BIT);

INSERT @carriers (ShipCode, Description, CarrierCode, IsActive) VALUES
    (N'A&G', N'Air & Ground Transport', N'TNT', 1),
    (N'AAA', N'AAA Cooper Trucking', N'TGFG', 1),
    (N'ABF', N'ABF Trucking', N'ABF', 1),
    (N'ACT', N'ACTEAM Logistics', N'ACT', 1),
    (N'ADP', N'A.Duie Pyle Trucking', N'ADP', 1),
    (N'ADPL', N'A.Duie Pyle Logistics', N'ADPL', 1),
    (N'AEX', N'Anchor Express', N'AEX', 1),
    (N'AGIL', N'Agility International Transport', N'AGIL', 1),
    (N'AOCA', N'AOC Freight Corp', N'AOCA', 1),
    (N'BOS', N'Bossong''s Del''y', N'BOS', 1),
    (N'BSTA', N'Best Way-Air', N'BSTA', 1),
    (N'BSTG', N'Best Way-Ground', N'BSTG', 1),
    (N'BSTO', N'Best Way-Ocean', N'BSTO', 1),
    (N'BUY', N'Buyers Option', NULL, 1),
    (N'BWA', N'Best Way Air', N'BSTA', 1),
    (N'BWG', N'Best Way Ground', N'BSTG', 1),
    (N'BWY', N'Best Way', NULL, 1),
    (N'CEVA', N'CEVA Logistics', N'CVA', 1),
    (N'Chin', N'China Interocean', N'Chin', 1),
    (N'CHR', N'C.H.Robinson', N'CHR', 1),
    (N'CHTE', N'Cheetah Express', N'CHTE', 1),
    (N'CNW', N'Courier Network Global', N'CNW', 1),
    (N'CNWI', N'Courier NetWork Inc.', NULL, 1),
    (N'COL', N'Cust Collects', NULL, 1),
    (N'CON', N'Concordia International', N'CON', 1),
    (N'CONC', N'CONC', NULL, 1),
    (N'CPR', N'Customer Paid Freight', NULL, 1),
    (N'CPU', N'Customer Pick Up', NULL, 1),
    (N'CROB', N'CH ROBINSON WORLDWIDE', N'RBTW', 1),
    (N'CRT', N'See Routing Ins.', NULL, 1),
    (N'CT', N'Central Transport', N'CT', 1),
    (N'CTC', N'Custom Company', N'CTC', 1),
    (N'CUSH', N'Customer Prov Transport', NULL, 1),
    (N'CVA', N'CEVA Freight', N'CVA', 1),
    (N'DAC', N'Dachser Logistics', N'DAC', 1),
    (N'DAO', N'DHL Danza Air/Ocean', N'DHL', 1),
    (N'DBS', N'D.B. SCHENKER''S', N'SCK', 1),
    (N'DFL', N'Dayton Freight Lines', N'DFL', 1),
    (N'DGF', N'DHL Global Forwarding', N'DHL', 1),
    (N'DHL', N'DHL - Ground', N'DHL', 1),
    (N'DHL2', N'DHL 2nd Day Air', N'DHL', 1),
    (N'DHLA', N'DHL - Air', N'DHL', 1),
    (N'DHLC', N'DHL Euroconnect', N'DHL', 1),
    (N'DHLE', N'DHL Express', N'DHL', 1),
    (N'DHLG', N'DHL GLOBAL FORWARDING', N'DHL', 1),
    (N'DHLI', N'DHL Import', N'DHL', 1),
    (N'DIMX', N'Dimerco Express', N'DIMX', 1),
    (N'DLT', N'Daylight Transport', N'DLT', 1),
    (N'DNS', N'DO NOT SHIP', NULL, 1),
    (N'DSV', N'DSV Global Transport', N'DSV', 1),
    (N'EAF', N'Exp Air Freight', N'EAF', 1),
    (N'ELC', N'Express Line Corp', N'ELC', 1),
    (N'EMO', N'EMO Trans - Global', N'EMO', 1),
    (N'EPIN', N'Expeditors International', N'EXP', 1),
    (N'EPLK', N'Expolanka USA LLC', N'EPLK', 1),
    (N'EST', N'Estes Transport', N'EST', 1),
    (N'Este', N'Este', NULL, 1),
    (N'EXP', N'Expeditor''s International', N'EXP', 1),
    (N'EXPR', N'Express Air Freight/Skyline Freight', NULL, 1),
    (N'EXW', N'Ex - Warehouse', NULL, 1),
    (N'F&S', N'First & Smile Logistics', N'F&S', 1),
    (N'FAS', N'Forward Air Solutions', N'FAS', 1),
    (N'FCT', N'First Call Transportation', N'FCT', 1),
    (N'FDX', N'FedEx - Best Way', N'FX', 1),
    (N'FDXE', N'FDXE', NULL, 1),
    (N'FDXG', N'FedEx Ground', N'FX', 1),
    (N'FDXP', N'FedExp Priority', N'FX', 1),
    (N'FLG', N'Focus Logistics', N'FLG', 1),
    (N'FOST', N'Foster Freight', N'FOST', 1),
    (N'FREI', N'Freitan SA', N'FREI', 1),
    (N'FX', N'FX', NULL, 1),
    (N'FX2D', N'FedExp 2nd Day', N'FX', 1),
    (N'FX3D', N'FedEx 3 Day', N'FX', 1),
    (N'FXCT', N'FedExp Collect', N'FX', 1),
    (N'FXEC', N'FedExp Economy', N'FX', 1),
    (N'FXF', N'FedExp Freight', N'FX', 1),
    (N'FXF1', N'FedExp Freight 1Day', N'FX', 1),
    (N'FXF2', N'FedExp Freight 2Day', N'FX', 1),
    (N'FXF3', N'FedExp Freight 3 Day', N'FX', 1),
    (N'FXFE', N'FedExp Freight Economy', N'FX', 1),
    (N'FXFI', N'FedExp Freight Int''l', N'FX', 1),
    (N'FXFP', N'FedExp Freight Priority', N'FX', 1),
    (N'FXFS', N'FedEx First Overnight', N'FX', 1),
    (N'FXGF', N'FedEx Ground Freight', N'FX', 1),
    (N'FXGR', N'FedEx Ground', N'FX', 1),
    (N'FXHZ', N'FedEx Hazard', N'FX', 1),
    (N'FXI', N'FedExp International', N'FX', 1),
    (N'FXIE', N'FedEx Int''l Economy', N'FX', 1),
    (N'FXIO', N'FedExp Int''l Overnight', N'FX', 1),
    (N'FXIP', N'FedExp Int''l Priority', N'FX', 1),
    (N'FXO', N'FedExp Overnight', N'FX', 1),
    (N'FXP1', N'FedExp Priority P-1', N'FX', 1),
    (N'FXSD', N'FedEx Std Overnight', N'FX', 1),
    (N'FXST', N'FedExp Sat Delivery', N'FX', 1),
    (N'FXSV', N'FedExp Saver', N'FX', 1),
    (N'GEFC', N'GEFCO Forwarding', N'GEFC', 1),
    (N'GLO', N'Global Freight', N'GLO', 1),
    (N'GTT', N'Gentos Trk', N'GTT', 1),
    (N'H&F', N'H&Friends Freight', N'H&F', 1),
    (N'HAND', N'Hand Deliver', NULL, 1);

INSERT @carriers (ShipCode, Description, CarrierCode, IsActive) VALUES
    (N'HANG', N'Hang Yang', N'HANG', 1),
    (N'Happ', N'Happy International Corp', NULL, 1),
    (N'HC', N'HAND CARRY', NULL, 1),
    (N'HOL', N'USF Holland', N'HOL', 1),
    (N'HOLL', N'HOLL', NULL, 1),
    (N'HTL', N'Hot Line Freight', N'HTL', 1),
    (N'HWW', N'Hellmann Worldwide Logistics', N'HWW', 1),
    (N'ICA', N'ICA TRUCK', NULL, 1),
    (N'ICAT', N'ICA Truck', NULL, 1),
    (N'JAS', N'JAS Worldwide', N'JAS', 1),
    (N'JIT', N'JIT USA Logistics Corp', NULL, 1),
    (N'K&N', N'KUEHNE & NAGEL', N'KNA', 1),
    (N'KENC', N'KENC', NULL, 1),
    (N'KNA', N'Kuehne & Nagel', N'KNA', 1),
    (N'KUER', N'K&N Refrigerated Freight', N'KNA', 1),
    (N'KWE', N'Kintetsu World Express', N'KWE', 1),
    (N'LAX', N'Land Air Express', N'LAXG', 1),
    (N'M&R', N'M&R Forwarding', N'M&R', 1),
    (N'MFT', N'Mainfreight', N'MFT', 1),
    (N'MFTA', N'Mainfreight LTD - Air', N'MFT', 1),
    (N'MFTG', N'Mainfreight LTD - Ground', N'MFT', 1),
    (N'MFTO', N'MAINFREIGHT LTD - OCEAN', N'MFT', 1),
    (N'MGL', N'Mohawk Global Logistics', N'MGL', 1),
    (N'MOB', N'Mobile Air Transport', N'MOB', 1),
    (N'MOHA', N'Mohawk Global - Air', N'MGL', 1),
    (N'MOHG', N'Mohawk Global - Ground', N'MGL', 1),
    (N'MOHO', N'Mohawk Global - Ocean', N'MGL', 1),
    (N'MONR', N'Monroe Transportation', N'MONR', 1),
    (N'MOR', N'Morrison Express', N'MOR', 1),
    (N'MRN', N'Moran Transportation', N'MRN', 1),
    (N'MWM', N'Mid-West Motor', N'MWM', 1),
    (N'N/A', N'NO PHYSICAL SHIP', NULL, 1),
    (N'NA', N'No Physical Ship', NULL, 1),
    (N'NEMF', N'New England Motor Freight', N'NEMF', 1),
    (N'NIPP', N'Nippon Express', N'NIPP', 1),
    (N'NMT', N'N&M Transfer Co', N'NMT', 1),
    (N'NNR', N'NNR Global Logistics', N'NNR', 1),
    (N'NNR3', N'NNR Global 3-Day', N'NNR', 1),
    (N'NNR5', N'NNR Global 5-Day', N'NNR', 1),
    (N'NOTE', N'SEE ORDER NOTES', NULL, 1),
    (N'NPME', N'New Penn Motor Express', N'NPME', 1),
    (N'OD', N'Suzhou Ocean Del.', NULL, 1),
    (N'ODF', N'ODF', NULL, 1),
    (N'ODFL', N'Old Dominion Freight Line', N'ODFL', 1),
    (N'P/U', N'PICK UP', NULL, 1),
    (N'PAAF', N'Pilot Airfreight', N'PAAF', 1),
    (N'PAN', N'Panalpina', N'PAN', 1),
    (N'PEG', N'Pegasus Transportation', N'PEG', 1),
    (N'PRI', N'Primo', NULL, 1),
    (N'PROT', N'ProTrans', N'PROT', 1),
    (N'PTG', N'Polaris Transportation Group', N'PTG', 1),
    (N'QWEX', N'QW Express', N'QWEX', 1),
    (N'R&M', N'R&M Trucking', N'R&M', 1),
    (N'RCS', N'RCS Logistics', N'RCS', 1),
    (N'RDFS', N'ROADRUNNER FRGHT', N'RDFS', 1),
    (N'RIST', N'Rist Transport', N'RIST', 1),
    (N'RLC', N'R&L Carrier', N'RLC', 1),
    (N'RMT', N'RMT', NULL, 1),
    (N'ROH', N'Rohlig Logistics', N'ROH', 1),
    (N'ROHL', N'ROHLIG LOGISTICS', N'ROH', 1),
    (N'RRT', N'Roadrunner Freight', N'RRT', 1),
    (N'RUSH', N'Rush Logistics', N'RUSH', 1),
    (N'SAIA', N'Saia Inc', N'SAIA', 1),
    (N'SCFC', N'Securiforce Logistics', NULL, 1),
    (N'SCK', N'Schenkers International', N'SCK', 1),
    (N'SEKO', N'SEKO Logistics', N'SEKO', 1),
    (N'SELF', N'SELF COLLECTION', NULL, 1),
    (N'SNT', N'SCHNEIDERS LOGISTICS', N'SNT', 1),
    (N'SPF', N'Supplier Paid Freight', NULL, 1),
    (N'STET', N'Stets Logistics', N'STET', 1),
    (N'SUTT', N'Sutton Transport', N'SUTT', 1),
    (N'TAX', N'Tax-Air', N'TAX', 1),
    (N'TBA', N'TO BE ADVISED', NULL, 1),
    (N'TBD', N'TO BE DECIDED', NULL, 1),
    (N'TEAL', N'Teal''s Express', N'TEAL', 1),
    (N'TFE', N'Transforce Express', N'TFE', 1),
    (N'TFS', N'TFS Logistics', N'TFS', 1),
    (N'TGBF', N'TRANS-BORDER GLOBAL FREIGHT', N'TGE', 1),
    (N'TGF', N'TransBorder Global Freight', N'TGFG', 1),
    (N'TNT', N'TNT Express', N'TNT', 1),
    (N'TNTA', N'TNT Air', N'TNT', 1),
    (N'TNTE', N'TNT Economy', N'TNT', 1),
    (N'TNTR', N'TNT EconExpr RD', N'TNT', 1),
    (N'TOLL', N'Toll Global Forwarding', N'TOLL', 1),
    (N'TRI', N'Tri-State Transportation', N'TRI', 1),
    (N'TRK', N'Truck', NULL, 1),
    (N'TSEX', N'T.S Express', N'TSEX', 1),
    (N'UAE', N'Univ. Courier Ex', N'UAE', 1),
    (N'UFRT', N'U-Freight Air', N'UFT', 1),
    (N'UNS', N'Unishippers', N'UNS', 1),
    (N'UP2D', N'UPS 2 Day', N'UPS', 1),
    (N'UP3D', N'UPS 3 Day', N'UPS', 1),
    (N'UPAM', N'UPS Overnight Early AM', N'UPS', 1),
    (N'UPBL', N'UPS Blue 2nd Day', N'UPS', 1),
    (N'UPEF', N'UPS Express Freight', N'UPS', 1),
    (N'UPES', N'UPS Intl Express Saver', N'UPS', 1),
    (N'UPEX', N'UPEX', NULL, 1),
    (N'UPF1', N'UPS 1 Day Freight', N'UPS', 1),
    (N'UPF2', N'UPS 2 Day Freight', N'UPS', 1),
    (N'UPF3', N'UPS 3 Day Freight', N'UPS', 1);

INSERT @carriers (ShipCode, Description, CarrierCode, IsActive) VALUES
    (N'UPFC', N'UPS Intl Air Freight Consolidated', N'UPS', 1),
    (N'UPFD', N'UPS Intl Air Freight Direct', N'UPS', 1),
    (N'UPFT', N'UPS 1 Day Freight', N'UPS', 1),
    (N'UPGF', N'UPS Ground Freight', N'UFT', 1),
    (N'UPGR', N'UPS Ground Freight', N'UPS', 1),
    (N'UPOR', N'UPS Orange 3Day', N'UPS', 1),
    (N'UPRD', N'UPS Red Overnight', N'UPS', 1),
    (N'UPRS', N'UPS Red Saver', N'UPS', 1),
    (N'UPS', N'UPS Standard', N'UPS', 1),
    (N'UPSB', N'UPS - Best Way', N'UPS', 1),
    (N'UPSC', N'UPS SCS', N'UPS', 1),
    (N'UPSE', N'UPS Express', N'UPS', 1),
    (N'UPSG', N'UPS Ground', N'UPS', 1),
    (N'UPSN', N'UPS Sonic Air', N'UPS', 1),
    (N'UPSP', N'UPS Ship Point', N'UPS', 1),
    (N'UPSS', N'UPS Standard Air', N'UPS', 1),
    (N'UPST', N'UPS Sat. Delivery', N'UPS', 1),
    (N'UPSX', N'UPSX', NULL, 1),
    (N'UPWE', N'UPS WorldWide Expedited', N'UPS', 1),
    (N'UPWW', N'UPS Worldwide', N'UPS', 1),
    (N'UPXI', N'UPS Express International', N'UPS', 1),
    (N'UPXS', N'UPS Express Saver', N'UPS', 1),
    (N'VAR', N'Various', NULL, 1),
    (N'VC', N'Valley Cartage', N'VC', 1),
    (N'Ward', N'Ward', NULL, 1),
    (N'WRD', N'Ward Trucking', N'WRD', 1),
    (N'XP21', N'Xpress21', N'XP21', 1),
    (N'XPO', N'XPO Logistics', NULL, 1),
    (N'YFSL', N'YELLOW FREIGHT SYSTEMS', N'YRC', 1),
    (N'YHT', N'You Hing Transport', NULL, 1),
    (N'YRC', N'Yellow Freight Systems', NULL, 1);

INSERT dbo.ShipCarrier (ShipCode, Description, CarrierCode, IsActive, CreatedOn, CreatedBy)
SELECT c.ShipCode, c.Description, c.CarrierCode, c.IsActive, SYSUTCDATETIME(), N'install'
FROM   @carriers c
WHERE  NOT EXISTS (SELECT 1 FROM dbo.ShipCarrier s WHERE s.ShipCode = c.ShipCode);
DECLARE @carrierCount INT = (SELECT COUNT(*) FROM dbo.ShipCarrier);
PRINT CONCAT('Ship carriers: ', @carrierCount, ' code(s)');
GO

----------------------------------------------------------------------------------
-- 6a. The starting Piyovi document mapping.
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

----------------------------------------------------------------------------------
-- 7. Verify
----------------------------------------------------------------------------------

SELECT DB_NAME()                               AS [database],
       (SELECT COUNT(*) FROM sys.tables)       AS [tables],
       (SELECT COUNT(*) FROM dbo.DocumentType) AS [document types],
       (SELECT COUNT(*) FROM dbo.ShipCarrier)  AS [ship codes];

SELECT dp.[name] AS [user], r.[name] AS [role]
FROM   sys.database_principals dp
LEFT   JOIN sys.database_role_members rm ON rm.member_principal_id = dp.principal_id
LEFT   JOIN sys.database_principals r    ON r.principal_id = rm.role_principal_id
WHERE  dp.[name] = N'HQ_Security\svc_hermes';
GO

PRINT '';
PRINT 'Hermes application database ready.';
PRINT 'Next: run "Hermes - 2 - Syteline.sql" on the Syteline server.';
GO
