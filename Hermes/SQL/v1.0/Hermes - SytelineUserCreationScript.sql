/**********************************************************************************
    Hermes - Syteline read-only service account

    Account : HQ_SECURITY\svc_hermes
    Run on  : sl10-dev-db.ica.com    (Development / Local)
              sl10-pilot-db.ica.com  (Testing)
              sl10-live-db.ica.com   (Staging / Production)
    Database: IND_App

    Grants: db_datareader ONLY.

    WHY READ-ONLY, unlike the SDSFinder equivalent
      Syteline is the source of truth for customers, orders and shipments. Hermes
      reads them and stores only the key; it must never write to the ERP. The
      SDSFinder script grants db_datawriter and EXECUTE on IND_App - do not copy
      that here. If Hermes ever appears to need write access to IND_App, that is a
      design problem to resolve, not a permission to grant.

    IS THIS SCRIPT EVEN NEEDED?
      Hermes reads Syteline through IDOs (IND_st_hdr_msts, SLCos, SLCustAddrs), not
      through direct SQL. IDO access authenticates with a SYTELINE APPLICATION
      username and password - a separate credential that this AD account does not
      provide. Run this script only if the mirror worker ends up reading IND_App
      directly. Otherwise a Syteline user must be provisioned instead; see the
      README in this folder.

    Re-runnable: drops and recreates the login and user, killing open sessions.
**********************************************************************************/

USE [master]
GO

----------------------------------------------------------
-- 1. Drop existing login if present (kill active sessions)
----------------------------------------------------------

IF EXISTS
    (SELECT [name]
     FROM [sys].[server_principals]
     WHERE [name] = 'HQ_SECURITY\svc_hermes')
BEGIN
    DECLARE @Sql NVARCHAR(MAX)

    DECLARE session_cursor CURSOR FOR
    SELECT 'KILL ' + CAST([session_id] AS NVARCHAR(20))
    FROM [sys].[dm_exec_sessions]
    WHERE [login_name] = 'HQ_SECURITY\svc_hermes'

    OPEN session_cursor
    FETCH NEXT FROM session_cursor INTO @Sql

    WHILE @@FETCH_STATUS = 0
    BEGIN
        EXEC (@Sql)
        FETCH NEXT FROM session_cursor INTO @Sql
    END

    CLOSE session_cursor
    DEALLOCATE session_cursor

    DROP LOGIN [HQ_SECURITY\svc_hermes]
    PRINT 'Dropped existing login.'
END
GO

----------------------------------------------------------
-- 2. Create the login at server level
----------------------------------------------------------

CREATE LOGIN [HQ_SECURITY\svc_hermes]
FROM WINDOWS
WITH DEFAULT_DATABASE = [master]
GO

PRINT 'Login HQ_SECURITY\svc_hermes created.'
GO

----------------------------------------------------------
-- 3. IND_App user
----------------------------------------------------------

USE [IND_App]
GO

IF EXISTS
    (SELECT [name]
     FROM [sys].[database_principals]
     WHERE [name] = 'HQ_SECURITY\svc_hermes')
BEGIN
    DROP USER [HQ_SECURITY\svc_hermes]
    PRINT 'Dropped existing IND_App user.'
END
GO

CREATE USER [HQ_SECURITY\svc_hermes]
FOR LOGIN [HQ_SECURITY\svc_hermes]
GO

----------------------------------------------------------
-- 4. Read-only permissions
----------------------------------------------------------

ALTER ROLE [db_datareader]
ADD MEMBER [HQ_SECURITY\svc_hermes]
GO

-- Explicitly deny writes, so a future role change cannot quietly grant them.
DENY INSERT, UPDATE, DELETE ON SCHEMA::dbo TO [HQ_SECURITY\svc_hermes]
GO

PRINT 'Read-only access granted on IND_App; writes explicitly denied.'
GO

----------------------------------------------------------
-- 5. Verify - confirm the objects Hermes actually reads are reachable
----------------------------------------------------------

USE [IND_App]
GO

SELECT DB_NAME() AS [database], dp.[name] AS [user], r.[name] AS [role]
FROM [sys].[database_principals] dp
LEFT JOIN [sys].[database_role_members] rm ON rm.[member_principal_id] = dp.[principal_id]
LEFT JOIN [sys].[database_principals] r    ON r.[principal_id] = rm.[role_principal_id]
WHERE dp.[name] = 'HQ_SECURITY\svc_hermes'
GO

-- The four objects Hermes depends on. All should return 1.
SELECT 'IND_st_hdr_mst' AS [object], CASE WHEN OBJECT_ID('dbo.IND_st_hdr_mst') IS NULL THEN 0 ELSE 1 END AS [exists]
UNION ALL SELECT 'IND_st_hdr',   CASE WHEN OBJECT_ID('dbo.IND_st_hdr')   IS NULL THEN 0 ELSE 1 END
UNION ALL SELECT 'co_mst',       CASE WHEN OBJECT_ID('dbo.co_mst')       IS NULL THEN 0 ELSE 1 END
UNION ALL SELECT 'custaddr_mst', CASE WHEN OBJECT_ID('dbo.custaddr_mst') IS NULL THEN 0 ELSE 1 END
GO
