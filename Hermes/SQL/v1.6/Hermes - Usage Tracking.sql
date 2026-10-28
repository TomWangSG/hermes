/**********************************************************************************
    Hermes - Usage tracking (v1.6)

    Run on  : the SQL Server holding the Hermes application database
              localhost (Local), app-db-dev / app-db-test / app-db-staging / app-db

    Runs AFTER "..\v1.0\Hermes - App Database.sql".

    Adds dbo.UsageEvent - one row per page shown, or per use of a feature that leaves
    no other trace. It feeds the visit figures on Admin > Metrics: visits, the people
    using Hermes, and which pages and features they use. Shipment figures on that tab
    come from the shipment tables themselves, not from here.

      VisitId     One Blazor circuit - a browser tab from opening Hermes to closing it.
      Name        The page path with ids folded out (/shipment/{id}), or a feature name.
      OccurredOn  Server local time, like every other Hermes timestamp, so days line up.

    No new permissions: svc_hermes reads and writes through db_datareader and
    db_datawriter, which cover new tables.

    Re-runnable. Every object is guarded and nothing is dropped.
**********************************************************************************/

SET ANSI_NULLS ON
SET QUOTED_IDENTIFIER ON
GO

USE [Hermes]
GO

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
