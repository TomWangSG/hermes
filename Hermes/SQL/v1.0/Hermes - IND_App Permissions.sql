/**********************************************************************************
    Hermes - Syteline (IND_App) permissions (v1)

    Run on  : the SYTELINE SQL Server, not the application server
              sl10-dev-db (Dev), sl10-pilot-db (Test), sl10-live-db (Staging and
              Production - both point at live Syteline)

    ONE script, run ONCE per Syteline server, as an identity with sysadmin rights.
    It grants the Hermes service account READ-ONLY access to IND_App.

    The companion script "Hermes - App Database.sql" runs on the application
    database server. Both are needed.

    Re-runnable. The login and user are created only if absent rather than dropped
    and recreated: dropping the login kills every open session for that account,
    which on a live Syteline server means cutting the running application off from
    the ERP for as long as it takes to reconnect.

    WHY READ-ONLY, EXPLICITLY
    Hermes never writes to Syteline. It mirrors shipment headers and reads customer
    addresses; everything it owns lives in its own database. The DENY below is not
    redundant with the absence of db_datawriter - it survives someone later adding
    this account to a role that would otherwise grant writes, which is exactly the
    accident worth engineering against on an ERP database.

    NOTE ON THE IDO SERVICE
    The web application reaches Syteline through the Mongoose IDO service over
    HTTP, not through this connection. These grants are for Hermes.Sync, which
    mirrors shipments directly, and for diagnostics.
**********************************************************************************/

USE [master]
GO

----------------------------------------------------------------------------------
-- 1. The service account login
----------------------------------------------------------------------------------

IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'HQ_Security\svc_hermes')
BEGIN
    CREATE LOGIN [HQ_Security\svc_hermes] FROM WINDOWS WITH DEFAULT_DATABASE = [master];
    PRINT 'Created login HQ_Security\svc_hermes';
END
ELSE
    PRINT 'Login HQ_Security\svc_hermes already present';
GO

----------------------------------------------------------------------------------
-- 2. The IND_App user
----------------------------------------------------------------------------------

USE [IND_App]
GO

IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'HQ_Security\svc_hermes')
BEGIN
    CREATE USER [HQ_Security\svc_hermes] FOR LOGIN [HQ_Security\svc_hermes];
    PRINT 'Created user in IND_App';
END
ELSE
    PRINT 'User already present in IND_App';
GO

----------------------------------------------------------------------------------
-- 3. Read-only permissions
----------------------------------------------------------------------------------

ALTER ROLE [db_datareader] ADD MEMBER [HQ_Security\svc_hermes];
GO

-- Explicit, so a future role change cannot quietly grant writes on the ERP.
DENY INSERT, UPDATE, DELETE ON SCHEMA::dbo TO [HQ_Security\svc_hermes];
GO

PRINT 'Read-only access granted on IND_App; writes explicitly denied.';
GO

----------------------------------------------------------------------------------
-- 4. Verify
----------------------------------------------------------------------------------

SELECT DB_NAME() AS [database], dp.[name] AS [user], r.[name] AS [role]
FROM   sys.database_principals dp
LEFT   JOIN sys.database_role_members rm ON rm.member_principal_id = dp.principal_id
LEFT   JOIN sys.database_principals r    ON r.principal_id = rm.role_principal_id
WHERE  dp.[name] = N'HQ_Security\svc_hermes';
GO

-- The objects Hermes reads. All should return 1. A zero here means the mirror will
-- start, find nothing, and look like an empty environment rather than a broken one.
SELECT 'IND_st_hdr_mst' AS [object], CASE WHEN OBJECT_ID('dbo.IND_st_hdr_mst') IS NULL THEN 0 ELSE 1 END AS [reachable]
UNION ALL SELECT 'IND_st_hdr',   CASE WHEN OBJECT_ID('dbo.IND_st_hdr')   IS NULL THEN 0 ELSE 1 END
UNION ALL SELECT 'co_mst',       CASE WHEN OBJECT_ID('dbo.co_mst')       IS NULL THEN 0 ELSE 1 END
UNION ALL SELECT 'custaddr_mst', CASE WHEN OBJECT_ID('dbo.custaddr_mst') IS NULL THEN 0 ELSE 1 END;
GO

PRINT '';
PRINT 'Syteline permissions ready.';
GO
