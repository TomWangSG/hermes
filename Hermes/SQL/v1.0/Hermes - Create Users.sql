/**********************************************************************************
    Hermes - database users and grants (v1)

    Run on  : the SQL Server holding the Hermes application database
              localhost (Local), app-db-dev / app-db-test / app-db-staging / app-db

    ONE script, run ONCE per environment, by a DBA with sysadmin. It provisions the
    two accounts Hermes needs and nothing else - no schema, no data.

    RUN THIS BEFORE THE FIRST RELEASE, AFTER THE DATABASE EXISTS.
    "Hermes - App Database.sql" creates the database and the schema. This grants
    the access that lets the application run and lets a release apply schema
    changes afterwards without a human.

    Re-runnable. Every grant is guarded, so running it twice changes nothing.

    THE TWO ACCOUNTS, AND WHY THEY DIFFER

    HQ_Security\svc_hermes is the RUNTIME account - the IIS application pool and
    the Hermes.Sync service both run as it. It gets read, write and execute, and
    deliberately no DDL: the application must not be able to reshape its own
    schema. It also gets read on Common, where shared lookups live.

    HQ_SECURITY\CICD_Service is the DEPLOYMENT account - the deployment group
    agent runs as it. It gets db_owner on this database ONLY, which is what lets a
    release apply schema. It gets nothing at server level, so it still cannot
    create logins or touch any other database. That boundary is the point: a build
    agent with securityadmin on a production server is a worse problem than the
    manual step it saves.

    IF YOU ARE NOT COMFORTABLE GRANTING THAT IN PRODUCTION
    Skip section 2 there and install Production by hand. The release will apply
    schema in Dev, Test and Staging and report what it skipped in Production,
    rather than failing. Nothing else changes.
**********************************************************************************/

USE [master]
GO

IF DB_ID(N'Hermes') IS NULL
BEGIN
    RAISERROR
      ('The Hermes database does not exist on this server. Run "Hermes - App Database.sql" first.',
       16, 1);
END
GO

----------------------------------------------------------------------------------
-- 1. The runtime account - HQ_Security\svc_hermes
----------------------------------------------------------------------------------

IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'HQ_Security\svc_hermes')
BEGIN
    CREATE LOGIN [HQ_Security\svc_hermes] FROM WINDOWS WITH DEFAULT_DATABASE = [master];
    PRINT 'Created login HQ_Security\svc_hermes';
END
ELSE
    PRINT 'Login HQ_Security\svc_hermes already present';
GO

USE [Hermes]
GO

IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'HQ_Security\svc_hermes')
BEGIN
    CREATE USER [HQ_Security\svc_hermes] FOR LOGIN [HQ_Security\svc_hermes];
    PRINT 'Created user HQ_Security\svc_hermes in Hermes';
END
GO

ALTER ROLE [db_datareader] ADD MEMBER [HQ_Security\svc_hermes];
ALTER ROLE [db_datawriter] ADD MEMBER [HQ_Security\svc_hermes];
GRANT EXECUTE ON SCHEMA::dbo TO [HQ_Security\svc_hermes];
PRINT 'Granted read, write and execute on Hermes to the runtime account';
GO

-- Shared lookups owned by another application. Driven through sp_executesql rather
-- than USE, so a server without Common reports it and carries on.
USE [master]
GO

IF DB_ID(N'Common') IS NULL
    PRINT 'SKIPPED - Common is not on this server. Hermes needs read access to it.';
ELSE
BEGIN
    EXEC [Common].sys.sp_executesql N'
        IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N''HQ_Security\svc_hermes'')
            CREATE USER [HQ_Security\svc_hermes] FOR LOGIN [HQ_Security\svc_hermes];
        ALTER ROLE [db_datareader] ADD MEMBER [HQ_Security\svc_hermes];';
    PRINT 'Granted read on Common to the runtime account';
END
GO

----------------------------------------------------------------------------------
-- 2. The deployment account - HQ_SECURITY\CICD_Service
--
--    db_owner on THIS DATABASE ONLY. Nothing at server level.
--
--    Omit this section on a server where releases should not apply schema; the
--    install script reports what it could not do rather than failing.
----------------------------------------------------------------------------------

USE [Hermes]
GO

IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'HQ_SECURITY\CICD_Service')
BEGIN
    -- Deliberately not created here. This login is owned by the build
    -- infrastructure and already exists on every server that hosts an agent; its
    -- absence means this is not one of those servers, and inventing it would hide
    -- that rather than surface it.
    PRINT 'SKIPPED - HQ_SECURITY\CICD_Service is not a login on this server.';
    PRINT '          Releases cannot apply schema here; install by hand instead.';
END
ELSE
BEGIN
    IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'HQ_SECURITY\CICD_Service')
    BEGIN
        CREATE USER [HQ_SECURITY\CICD_Service] FOR LOGIN [HQ_SECURITY\CICD_Service];
        PRINT 'Created user HQ_SECURITY\CICD_Service in Hermes';
    END

    ALTER ROLE [db_owner] ADD MEMBER [HQ_SECURITY\CICD_Service];
    PRINT 'Granted db_owner on Hermes to the deployment account';
END
GO

----------------------------------------------------------------------------------
-- 3. Verify
----------------------------------------------------------------------------------

USE [Hermes]
GO

SELECT dp.[name]                         AS [user],
       ISNULL(r.[name], N'(no role)')    AS [role]
FROM   sys.database_principals dp
LEFT   JOIN sys.database_role_members rm ON rm.member_principal_id = dp.principal_id
LEFT   JOIN sys.database_principals r    ON r.principal_id = rm.role_principal_id
WHERE  dp.[name] IN (N'HQ_Security\svc_hermes', N'HQ_SECURITY\CICD_Service')
ORDER  BY dp.[name], r.[name];
GO

-- What the application and a release can each do. The runtime account should show
-- 1,1,0 and the deployment account 1,1,1 - the third column is the difference
-- between running Hermes and changing its shape.
SELECT N'runtime (svc_hermes)'      AS [account],
       IS_ROLEMEMBER('db_datareader', 'HQ_Security\svc_hermes')  AS [can read],
       IS_ROLEMEMBER('db_datawriter', 'HQ_Security\svc_hermes')  AS [can write],
       IS_ROLEMEMBER('db_owner',      'HQ_Security\svc_hermes')  AS [can alter schema]
UNION ALL
SELECT N'deployment (CICD_Service)',
       IS_ROLEMEMBER('db_datareader', 'HQ_SECURITY\CICD_Service'),
       IS_ROLEMEMBER('db_datawriter', 'HQ_SECURITY\CICD_Service'),
       IS_ROLEMEMBER('db_owner',      'HQ_SECURITY\CICD_Service');
GO

PRINT '';
PRINT 'Hermes users ready.';
PRINT 'Next: run "Hermes - IND_App Permissions.sql" on the Syteline server.';
GO
