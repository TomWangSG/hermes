/**********************************************************************************
    Hermes - application database service account

    Account : HQ_SECURITY\svc_hermes
    Run on  : app-db-dev.ica.com   (Development / Local)
              app-db-test.ica.com  (Testing)
              app-db-staging.ica.com (Staging)
              app-db.ica.com       (Production)

    Grants:
      Hermes  - db_datareader, db_datawriter, EXECUTE on dbo
      Common  - db_datareader  (read-only; Hermes does not own Common data)

    Re-runnable: drops and recreates the login and users, killing any open
    sessions first. Safe to run repeatedly.

    NOTE ON MIGRATIONS
      This grants runtime rights only - no DDL. Hermes uses EF Core migrations,
      so schema changes must be applied either by a deployment identity or by
      generating an idempotent script ('dotnet ef migrations script --idempotent')
      and running it as a DBA. Section 6 below can grant db_ddladmin instead, but
      only enable it if you have decided the application should migrate itself.
      A runtime account that can alter schema is a larger blast radius than this
      application needs.
**********************************************************************************/

USE [master]
GO

----------------------------------------------------------
-- 1. Drop existing login if present (kill active sessions)
----------------------------------------------------------

IF EXISTS
    (SELECT [name]
     FROM [master].[sys].[server_principals]
     WHERE [name] = 'HQ_SECURITY\svc_hermes')
BEGIN
    DECLARE @CloseOpenSessions NVARCHAR(MAX)
    DECLARE Session_Cursor CURSOR FOR
    SELECT 'KILL ' + CAST([session_id] AS NVARCHAR(MAX))
        FROM [master].[sys].[dm_exec_sessions]
        WHERE [login_name] = 'HQ_SECURITY\svc_hermes'

    OPEN Session_Cursor
    FETCH NEXT FROM Session_Cursor INTO @CloseOpenSessions
    WHILE @@FETCH_STATUS = 0
    BEGIN
        EXEC [sys].[sp_executesql] @CloseOpenSessions
        FETCH NEXT FROM Session_Cursor INTO @CloseOpenSessions
    END
    CLOSE Session_Cursor
    DEALLOCATE Session_Cursor

    DROP LOGIN [HQ_SECURITY\svc_hermes]
    PRINT 'Existing login dropped'
END
GO

----------------------------------------------------------
-- 2. Create the login at server level
----------------------------------------------------------

CREATE LOGIN [HQ_SECURITY\svc_hermes] FROM WINDOWS WITH DEFAULT_DATABASE=[master]
GO

PRINT 'Login HQ_SECURITY\svc_hermes created'
GO

----------------------------------------------------------
-- 3. Hermes application database
----------------------------------------------------------

USE [Hermes]
GO

IF EXISTS
    (SELECT [name]
     FROM [Hermes].[sys].[database_principals]
     WHERE [name] = 'HQ_SECURITY\svc_hermes')
BEGIN
    DROP USER [HQ_SECURITY\svc_hermes]
    PRINT 'Existing user dropped in Hermes DB'
END
GO

CREATE USER [HQ_SECURITY\svc_hermes] FOR LOGIN [HQ_SECURITY\svc_hermes]
GO

ALTER ROLE [db_datareader] ADD MEMBER [HQ_SECURITY\svc_hermes]
GO

ALTER ROLE [db_datawriter] ADD MEMBER [HQ_SECURITY\svc_hermes]
GO

GRANT EXECUTE ON SCHEMA::dbo TO [HQ_SECURITY\svc_hermes]
GO

PRINT 'Read/write/execute granted on Hermes'
GO

----------------------------------------------------------
-- 4. Common database (read-only)
----------------------------------------------------------

USE [Common]
GO

IF EXISTS
    (SELECT [name]
     FROM [Common].[sys].[database_principals]
     WHERE [name] = 'HQ_SECURITY\svc_hermes')
BEGIN
    DROP USER [HQ_SECURITY\svc_hermes]
    PRINT 'Existing user dropped in Common DB'
END
GO

CREATE USER [HQ_SECURITY\svc_hermes] FOR LOGIN [HQ_SECURITY\svc_hermes]
GO

ALTER ROLE [db_datareader] ADD MEMBER [HQ_SECURITY\svc_hermes]
GO

PRINT 'Read granted on Common'
GO

----------------------------------------------------------
-- 5. Verify
----------------------------------------------------------

USE [master]
GO

SELECT
    sp.[name]                AS [login],
    sp.[type_desc],
    sp.[is_disabled],
    sp.[create_date]
FROM [sys].[server_principals] sp
WHERE sp.[name] = 'HQ_SECURITY\svc_hermes'
GO

USE [Hermes]
GO
SELECT DB_NAME() AS [database], dp.[name] AS [user], r.[name] AS [role]
FROM [sys].[database_principals] dp
LEFT JOIN [sys].[database_role_members] rm ON rm.[member_principal_id] = dp.[principal_id]
LEFT JOIN [sys].[database_principals] r    ON r.[principal_id] = rm.[role_principal_id]
WHERE dp.[name] = 'HQ_SECURITY\svc_hermes'
GO

USE [Common]
GO
SELECT DB_NAME() AS [database], dp.[name] AS [user], r.[name] AS [role]
FROM [sys].[database_principals] dp
LEFT JOIN [sys].[database_role_members] rm ON rm.[member_principal_id] = dp.[principal_id]
LEFT JOIN [sys].[database_principals] r    ON r.[principal_id] = rm.[role_principal_id]
WHERE dp.[name] = 'HQ_SECURITY\svc_hermes'
GO

----------------------------------------------------------
-- 6. OPTIONAL - only if the application applies its own migrations.
--    Read the note at the top of this file before enabling.
----------------------------------------------------------

/*
USE [Hermes]
GO
ALTER ROLE [db_ddladmin] ADD MEMBER [HQ_SECURITY\svc_hermes]
GO
PRINT 'db_ddladmin granted on Hermes - application can now alter its own schema'
GO
*/
