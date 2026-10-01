/**********************************************************************************
    Hermes - application database schema (v1.0)

    Run on  : the Hermes database
              localhost (Local), app-db-dev / test / staging / app-db (later)

    Creates nine tables. Re-runnable: every object is guarded by IF NOT EXISTS, so
    running it twice changes nothing. It does NOT drop anything.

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
         case-insensitively under the database's default collation.
**********************************************************************************/

USE [Hermes]
GO

SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO

----------------------------------------------------------------------------------
-- DocumentType - admin-maintained catalogue of document types
----------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.DocumentType', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.DocumentType
    (
        Id                 INT             IDENTITY(1,1) NOT NULL,
        Code               NVARCHAR(20)    NOT NULL,
        Name               NVARCHAR(100)   NOT NULL,
        Description        NVARCHAR(500)   NULL,
        TypicalSource      NVARCHAR(50)    NULL,   -- Syteline, Piyovi TMS, Certs, SDS, Manual
        AcquisitionMethod  NVARCHAR(30)    NULL,   -- drives automatic retrieval later
        AllowedExtensions  NVARCHAR(200)   NULL,
        SortOrder          INT             NOT NULL CONSTRAINT DF_DocumentType_SortOrder DEFAULT (0),
        IsActive           BIT             NOT NULL CONSTRAINT DF_DocumentType_IsActive  DEFAULT (1),
        CreatedOn          DATETIME2(3)    NOT NULL CONSTRAINT DF_DocumentType_CreatedOn DEFAULT (SYSUTCDATETIME()),
        CreatedBy          NVARCHAR(100)   NOT NULL,
        ModifiedOn         DATETIME2(3)    NULL,
        ModifiedBy         NVARCHAR(100)   NULL,
        CONSTRAINT PK_DocumentType PRIMARY KEY CLUSTERED (Id),
        CONSTRAINT UQ_DocumentType_Code UNIQUE (Code)
    );
    PRINT 'Created dbo.DocumentType';
END
GO

----------------------------------------------------------------------------------
-- ShipmentPacket - one row per shipment event
----------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.ShipmentPacket', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ShipmentPacket
    (
        Id                   INT            IDENTITY(1,1) NOT NULL,
        SiteRef              NVARCHAR(16)   NOT NULL,
        OrderNumber          NVARCHAR(40)   NOT NULL,
        ShipDate             DATE           NOT NULL,   -- date, not datetime2: see design rule 1
        CustNumSnapshot      NVARCHAR(20)   NOT NULL,
        CustSeqSnapshot      INT            NOT NULL,
        CustNameSnapshot     NVARCHAR(200)  NULL,
        CustPoSnapshot       NVARCHAR(50)   NULL,
        OrderStatusSnapshot  NVARCHAR(10)   NULL,       -- SLCos.Stat, for void detection
        Status               NVARCHAR(30)   NOT NULL,
        CreatedOn            DATETIME2(3)   NOT NULL CONSTRAINT DF_ShipmentPacket_CreatedOn DEFAULT (SYSUTCDATETIME()),
        CreatedBy            NVARCHAR(100)  NOT NULL,
        ModifiedOn           DATETIME2(3)   NULL,
        ModifiedBy           NVARCHAR(100)  NULL,
        CONSTRAINT PK_ShipmentPacket PRIMARY KEY CLUSTERED (Id),
        CONSTRAINT UQ_ShipmentPacket_Event UNIQUE (SiteRef, OrderNumber, ShipDate),
        CONSTRAINT CK_ShipmentPacket_Status CHECK
            (Status IN (N'AwaitingDocuments', N'ReadyToSend', N'Sent', N'SendFailed', N'Cancelled'))
    );
    PRINT 'Created dbo.ShipmentPacket';
END
GO

IF OBJECT_ID(N'dbo.ShipmentPacket', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ShipmentPacket_Status_CreatedOn')
BEGIN
    CREATE NONCLUSTERED INDEX IX_ShipmentPacket_Status_CreatedOn
        ON dbo.ShipmentPacket (Status, CreatedOn DESC);   -- dashboard filtering
    PRINT 'Created IX_ShipmentPacket_Status_CreatedOn';
END
GO

IF OBJECT_ID(N'dbo.ShipmentPacket', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ShipmentPacket_SiteRef_OrderNumber')
BEGIN
    -- Order-number lookup must find every partial shipment of one order.
    CREATE NONCLUSTERED INDEX IX_ShipmentPacket_SiteRef_OrderNumber
        ON dbo.ShipmentPacket (SiteRef, OrderNumber);
    PRINT 'Created IX_ShipmentPacket_SiteRef_OrderNumber';
END
GO

----------------------------------------------------------------------------------
-- PacketTrackingNumber - the technician's lookup index
----------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.PacketTrackingNumber', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PacketTrackingNumber
    (
        Id              INT            IDENTITY(1,1) NOT NULL,
        PacketId        INT            NOT NULL,
        TrackingNumber  NVARCHAR(34)   NOT NULL,   -- matches Syteline TrackingNumberType
        ShipCode        NVARCHAR(8)    NULL,
        ShipDate        DATE           NULL,
        SyncedOn        DATETIME2(3)   NOT NULL CONSTRAINT DF_PacketTrackingNumber_SyncedOn DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT PK_PacketTrackingNumber PRIMARY KEY CLUSTERED (Id),
        CONSTRAINT UQ_PacketTrackingNumber UNIQUE (PacketId, TrackingNumber),
        CONSTRAINT FK_PacketTrackingNumber_Packet FOREIGN KEY (PacketId)
            REFERENCES dbo.ShipmentPacket (Id)
    );
    PRINT 'Created dbo.PacketTrackingNumber';
END
GO

IF OBJECT_ID(N'dbo.PacketTrackingNumber', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_PacketTrackingNumber_TrackingNumber')
BEGIN
    -- The hottest query in the application. Deliberately NOT unique: about 2% of real
    -- tracking numbers cover more than one order, so one number can legitimately point
    -- at several packets and the user is asked to choose.
    CREATE NONCLUSTERED INDEX IX_PacketTrackingNumber_TrackingNumber
        ON dbo.PacketTrackingNumber (TrackingNumber)
        INCLUDE (PacketId);
    PRINT 'Created IX_PacketTrackingNumber_TrackingNumber';
END
GO

----------------------------------------------------------------------------------
-- CustomerDocumentRequirement - which types a customer / ship-to needs
----------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.CustomerDocumentRequirement', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CustomerDocumentRequirement
    (
        Id              INT            IDENTITY(1,1) NOT NULL,
        CustNum         NVARCHAR(20)   NOT NULL,
        CustSeq         INT            NULL,        -- NULL = applies to every ship-to
        DocumentTypeId  INT            NOT NULL,
        IsRequired      BIT            NOT NULL CONSTRAINT DF_CustomerDocumentRequirement_IsRequired DEFAULT (1),
        IsActive        BIT            NOT NULL CONSTRAINT DF_CustomerDocumentRequirement_IsActive   DEFAULT (1),
        Notes           NVARCHAR(500)  NULL,
        CreatedOn       DATETIME2(3)   NOT NULL CONSTRAINT DF_CustomerDocumentRequirement_CreatedOn  DEFAULT (SYSUTCDATETIME()),
        CreatedBy       NVARCHAR(100)  NOT NULL,
        ModifiedOn      DATETIME2(3)   NULL,
        ModifiedBy      NVARCHAR(100)  NULL,
        CONSTRAINT PK_CustomerDocumentRequirement PRIMARY KEY CLUSTERED (Id),
        -- SQL Server treats NULLs as equal in a UNIQUE constraint, which is what we
        -- want: at most one customer-wide row per (CustNum, DocumentTypeId).
        CONSTRAINT UQ_CustomerDocumentRequirement UNIQUE (CustNum, CustSeq, DocumentTypeId),
        CONSTRAINT FK_CustomerDocumentRequirement_DocumentType FOREIGN KEY (DocumentTypeId)
            REFERENCES dbo.DocumentType (Id)
    );
    PRINT 'Created dbo.CustomerDocumentRequirement';
END
GO

IF OBJECT_ID(N'dbo.CustomerDocumentRequirement', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CustomerDocumentRequirement_Customer')
BEGIN
    CREATE NONCLUSTERED INDEX IX_CustomerDocumentRequirement_Customer
        ON dbo.CustomerDocumentRequirement (CustNum, CustSeq)
        WHERE IsActive = 1;
    PRINT 'Created IX_CustomerDocumentRequirement_Customer';
END
GO

----------------------------------------------------------------------------------
-- CustomerContact - who receives the packet
----------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.CustomerContact', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CustomerContact
    (
        Id             INT            IDENTITY(1,1) NOT NULL,
        CustNum        NVARCHAR(20)   NOT NULL,
        CustSeq        INT            NULL,         -- NULL = applies to every ship-to
        ContactName    NVARCHAR(150)  NULL,
        Email          NVARCHAR(255)  NOT NULL,
        RecipientType  NVARCHAR(10)   NOT NULL CONSTRAINT DF_CustomerContact_RecipientType DEFAULT (N'To'),
        IsActive       BIT            NOT NULL CONSTRAINT DF_CustomerContact_IsActive      DEFAULT (1),
        CreatedOn      DATETIME2(3)   NOT NULL CONSTRAINT DF_CustomerContact_CreatedOn     DEFAULT (SYSUTCDATETIME()),
        CreatedBy      NVARCHAR(100)  NOT NULL,
        ModifiedOn     DATETIME2(3)   NULL,
        ModifiedBy     NVARCHAR(100)  NULL,
        CONSTRAINT PK_CustomerContact PRIMARY KEY CLUSTERED (Id),
        CONSTRAINT CK_CustomerContact_RecipientType CHECK (RecipientType IN (N'To', N'CC', N'BCC'))
    );
    PRINT 'Created dbo.CustomerContact';
END
GO

IF OBJECT_ID(N'dbo.CustomerContact', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_CustomerContact_Active')
BEGIN
    -- Filtered, so a deactivated contact does not block re-adding the same address.
    CREATE UNIQUE NONCLUSTERED INDEX UX_CustomerContact_Active
        ON dbo.CustomerContact (CustNum, CustSeq, Email)
        WHERE IsActive = 1;
    PRINT 'Created UX_CustomerContact_Active';
END
GO

IF OBJECT_ID(N'dbo.CustomerContact', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CustomerContact_Customer')
BEGIN
    CREATE NONCLUSTERED INDEX IX_CustomerContact_Customer
        ON dbo.CustomerContact (CustNum, CustSeq)
        WHERE IsActive = 1;
    PRINT 'Created IX_CustomerContact_Customer';
END
GO

----------------------------------------------------------------------------------
-- ShipmentDocument - one row per uploaded file
----------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.ShipmentDocument', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ShipmentDocument
    (
        Id                     INT             IDENTITY(1,1) NOT NULL,
        PacketId               INT             NOT NULL,
        DocumentTypeId         INT             NOT NULL,
        OriginalFileName       NVARCHAR(260)   NOT NULL,
        StoredFileName         NVARCHAR(260)   NOT NULL,
        StoredPath             NVARCHAR(500)   NOT NULL,  -- relative to a configured root
        FileExtension          NVARCHAR(10)    NOT NULL,
        ContentType            NVARCHAR(100)   NOT NULL,
        FileSizeBytes          BIGINT          NOT NULL,
        ContentHash            NVARCHAR(64)    NULL,      -- SHA-256
        Source                 NVARCHAR(20)    NOT NULL CONSTRAINT DF_ShipmentDocument_Source    DEFAULT (N'Uploaded'),
        SourceSystem           NVARCHAR(50)    NULL,      -- null while acquisition is manual
        UploadedOn             DATETIME2(3)    NOT NULL CONSTRAINT DF_ShipmentDocument_UploadedOn DEFAULT (SYSUTCDATETIME()),
        UploadedBy             NVARCHAR(100)   NOT NULL,  -- may be a system identity once retrieval exists
        IsDeleted              BIT             NOT NULL CONSTRAINT DF_ShipmentDocument_IsDeleted  DEFAULT (0),
        DeletedOn              DATETIME2(3)    NULL,
        DeletedBy              NVARCHAR(100)   NULL,
        ReplacedByDocumentId   INT             NULL,
        CONSTRAINT PK_ShipmentDocument PRIMARY KEY CLUSTERED (Id),
        CONSTRAINT FK_ShipmentDocument_Packet FOREIGN KEY (PacketId)
            REFERENCES dbo.ShipmentPacket (Id),
        CONSTRAINT FK_ShipmentDocument_DocumentType FOREIGN KEY (DocumentTypeId)
            REFERENCES dbo.DocumentType (Id),
        CONSTRAINT FK_ShipmentDocument_ReplacedBy FOREIGN KEY (ReplacedByDocumentId)
            REFERENCES dbo.ShipmentDocument (Id),
        CONSTRAINT CK_ShipmentDocument_Source CHECK (Source IN (N'Uploaded', N'Generated'))
    );
    PRINT 'Created dbo.ShipmentDocument';
END
GO

IF OBJECT_ID(N'dbo.ShipmentDocument', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_ShipmentDocument_OnePerType')
BEGIN
    -- One file per document type, enforced by the database rather than by screen
    -- logic. Filtered on IsDeleted = 0 so replacing a document still works: the old
    -- row is soft-deleted first, then the new one inserted.
    CREATE UNIQUE NONCLUSTERED INDEX UX_ShipmentDocument_OnePerType
        ON dbo.ShipmentDocument (PacketId, DocumentTypeId)
        WHERE IsDeleted = 0;
    PRINT 'Created UX_ShipmentDocument_OnePerType';
END
GO

IF OBJECT_ID(N'dbo.ShipmentDocument', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ShipmentDocument_Packet')
BEGIN
    CREATE NONCLUSTERED INDEX IX_ShipmentDocument_Packet
        ON dbo.ShipmentDocument (PacketId)
        WHERE IsDeleted = 0;
    PRINT 'Created IX_ShipmentDocument_Packet';
END
GO

----------------------------------------------------------------------------------
-- EmailSend - one row per send attempt, successful or not
----------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.EmailSend', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.EmailSend
    (
        Id                    INT             IDENTITY(1,1) NOT NULL,
        PacketId              INT             NOT NULL,
        AttemptNumber         INT             NOT NULL,
        SentOn                DATETIME2(3)    NOT NULL CONSTRAINT DF_EmailSend_SentOn DEFAULT (SYSUTCDATETIME()),
        SentBy                NVARCHAR(100)   NOT NULL,   -- user, or System for a retry
        Status                NVARCHAR(20)    NOT NULL,
        SubjectSnapshot       NVARCHAR(500)   NULL,
        TotalAttachmentBytes  BIGINT          NULL,
        ErrorMessage          NVARCHAR(MAX)   NULL,
        CONSTRAINT PK_EmailSend PRIMARY KEY CLUSTERED (Id),
        CONSTRAINT UQ_EmailSend_Attempt UNIQUE (PacketId, AttemptNumber),
        CONSTRAINT FK_EmailSend_Packet FOREIGN KEY (PacketId)
            REFERENCES dbo.ShipmentPacket (Id),
        -- Sent means the relay accepted the message. It does not mean delivery.
        CONSTRAINT CK_EmailSend_Status CHECK (Status IN (N'Queued', N'Sent', N'Failed'))
    );
    PRINT 'Created dbo.EmailSend';
END
GO

IF OBJECT_ID(N'dbo.EmailSend', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_EmailSend_Packet_SentOn')
BEGIN
    CREATE NONCLUSTERED INDEX IX_EmailSend_Packet_SentOn
        ON dbo.EmailSend (PacketId, SentOn DESC);   -- send history panel
    PRINT 'Created IX_EmailSend_Packet_SentOn';
END
GO

----------------------------------------------------------------------------------
-- EmailRecipient - snapshot of who a specific send went to
----------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.EmailRecipient', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.EmailRecipient
    (
        Id                   INT            IDENTITY(1,1) NOT NULL,
        EmailSendId          INT            NOT NULL,
        EmailAddress         NVARCHAR(255)  NOT NULL,   -- value at send time, not a live lookup
        ContactNameSnapshot  NVARCHAR(150)  NULL,
        RecipientType        NVARCHAR(10)   NOT NULL,
        CONSTRAINT PK_EmailRecipient PRIMARY KEY CLUSTERED (Id),
        CONSTRAINT FK_EmailRecipient_EmailSend FOREIGN KEY (EmailSendId)
            REFERENCES dbo.EmailSend (Id),
        CONSTRAINT CK_EmailRecipient_RecipientType CHECK (RecipientType IN (N'To', N'CC', N'BCC'))
    );
    PRINT 'Created dbo.EmailRecipient';
END
GO

IF OBJECT_ID(N'dbo.EmailRecipient', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_EmailRecipient_EmailSend')
BEGIN
    CREATE NONCLUSTERED INDEX IX_EmailRecipient_EmailSend
        ON dbo.EmailRecipient (EmailSendId);
    PRINT 'Created IX_EmailRecipient_EmailSend';
END
GO

----------------------------------------------------------------------------------
-- EmailSendDocument - which files went with which send
----------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.EmailSendDocument', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.EmailSendDocument
    (
        Id                  INT NOT NULL IDENTITY(1,1),
        EmailSendId         INT NOT NULL,
        ShipmentDocumentId  INT NOT NULL,
        CONSTRAINT PK_EmailSendDocument PRIMARY KEY CLUSTERED (Id),
        CONSTRAINT UQ_EmailSendDocument UNIQUE (EmailSendId, ShipmentDocumentId),
        CONSTRAINT FK_EmailSendDocument_EmailSend FOREIGN KEY (EmailSendId)
            REFERENCES dbo.EmailSend (Id),
        CONSTRAINT FK_EmailSendDocument_ShipmentDocument FOREIGN KEY (ShipmentDocumentId)
            REFERENCES dbo.ShipmentDocument (Id)
    );
    PRINT 'Created dbo.EmailSendDocument';
END
GO

PRINT 'Hermes v1.0 schema complete.';
GO
