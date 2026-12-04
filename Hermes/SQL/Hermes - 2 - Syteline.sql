/**********************************************************************************
    Hermes - Syteline server (step 2 of 2)

    Run on  : the SYTELINE SQL Server
              sl10-dev-db (Dev), sl10-pilot-db (Test), sl10-live-db (Staging and
              Production - both point at live Syteline, so run it there ONCE)

    Run AFTER "Hermes - 1 - App Database.sql", as an identity with sysadmin rights:

        sqlcmd -S sl10-live-db.ica.com -E -C -b -i "Hermes - 2 - Syteline.sql"

    Hermes reaches Syteline two ways, and this script sets up both:

      Sections 1-4  HQ_Security\svc_hermes, the Windows service account, gets
                    READ-ONLY access to IND_App. Used by Hermes.Sync, which mirrors
                    shipments directly, and for diagnostics.
      Section 5     Hermes, a Syteline APPLICATION user, gets READ on the three IDOs
                    the web application loads through the IDO Request Service.

    BEFORE RUNNING - BY HAND, in Syteline's Users form (signed in to the target
    environment). Syteline encrypts the password and the license is a signed token,
    so SQL cannot do this part. Create the user to match Dev:

        User ID                 Hermes
        Description             Hermes Application
        Password                the SAME password in every Syteline environment -
                                the release writes one Syteline__Password (variable
                                group 43) to every stage's app pool, so a different
                                one here fails every lookup with "Invalid token"
        Workstation Login       HQ_security\svc_hermes
        Editing Permissions     2
        Super User              unchecked
        Password Never Expires  checked
        License Modules         Automation

    Saving the user makes Syteline create its per-site rows (user_local_mst) itself.
    If the user does not exist yet, sections 1-4 still run and section 5 stops with
    an error saying so - create the user, then run the script again.

    Re-runnable. Nothing is dropped: dropping the login would kill every open session
    for that account, which on a live Syteline server cuts the running application
    off from the ERP. Section 5 inserts a missing grant and resets an existing one to
    read only.

    WHY READ-ONLY, EXPLICITLY
    Hermes never writes to Syteline. It mirrors shipment headers and reads customer
    addresses; everything it owns lives in its own database. The DENY in section 3 is
    not redundant with the absence of db_datawriter - it survives someone later
    adding this account to a role that would otherwise grant writes, which is exactly
    the accident worth engineering against on an ERP database. Likewise Dev's IDO
    grants carry Update, Edit and Execute; a load never needed them, and section 5
    does not copy them.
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

----------------------------------------------------------------------------------
-- 5. The Syteline application user Hermes - read on the IDOs it loads
--
--    Keep the IDO list in step with Syteline:Idos in appsettings.
--    ObjectType 2 is an IDO; UserFlag 1 means Id is a UserId, not a GroupId.
----------------------------------------------------------------------------------

USE [IND_App]
GO

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Username nvarchar(128) = N'Hermes';
DECLARE @Site     nvarchar(8)   = N'ECD';      -- Syteline:Config in appsettings
DECLARE @Grantor  nvarchar(128) = LEFT(SUSER_SNAME(), 128);

DECLARE @UserId int = (SELECT UserId FROM dbo.UserNames WHERE Username = @Username);

IF @UserId IS NULL
BEGIN
    RAISERROR(N'Syteline user ''%s'' does not exist on %s. Create it in the Users form first (see the header), then run this again. Section 5 changed nothing.',
              16, 1, @Username, @@SERVERNAME);
    RETURN;
END


DECLARE @Idos TABLE (IdoName nvarchar(128) PRIMARY KEY);
INSERT INTO @Idos (IdoName) VALUES (N'IND_st_hdr_msts'), (N'SLCoAlls'), (N'SLCustAddrs');

BEGIN TRANSACTION;

UPDATE a
SET    ReadPrivilege = 1, UpdatePrivilege = 0, BulkUpdatePrivilege = 0,
       InsertPrivilege = 0, DeletePrivilege = 0, EditPrivilege = 0, ExecutePrivilege = 0,
       UpdatedBy = @Grantor, RecordDate = GETDATE()
FROM   dbo.AccountAuthorizations a
JOIN   @Idos i ON i.IdoName = a.ObjectName1
WHERE  a.ObjectType = 2 AND a.UserFlag = 1 AND a.Id = @UserId;

INSERT INTO dbo.AccountAuthorizations
       (ObjectName1, ObjectType, ObjectName2, UserFlag, Id,
        ReadPrivilege, UpdatePrivilege, BulkUpdatePrivilege, InsertPrivilege,
        DeletePrivilege, EditPrivilege, ExecutePrivilege,
        NoteExistsFlag, CreatedBy, UpdatedBy, CreateDate, RecordDate, RowPointer, InWorkflow)
SELECT i.IdoName, 2, i.IdoName, 1, @UserId,
       1, 0, 0, 0,
       0, 0, 0,
       0, @Grantor, @Grantor, GETDATE(), GETDATE(), NEWID(), 0
FROM   @Idos i
WHERE  NOT EXISTS (SELECT 1 FROM dbo.AccountAuthorizations a
                   WHERE a.ObjectName1 = i.IdoName AND a.ObjectType = 2
                     AND a.UserFlag = 1 AND a.Id = @UserId);

COMMIT TRANSACTION;

----------------------------------------------------------------------------------
-- Report. Every line should read OK; anything else is unfinished Users-form work.
----------------------------------------------------------------------------------

SELECT Check_ = N'Automation license',
       Result = CASE WHEN EXISTS (SELECT 1 FROM dbo.UserModules
                                  WHERE UserId = @UserId AND ModuleName = N'Automation')
                     THEN N'OK' ELSE N'MISSING - add it under License Modules in the Users form' END
UNION ALL
SELECT N'Site row for ' + @Site,
       CASE WHEN EXISTS (SELECT 1 FROM dbo.user_local_mst WHERE UserId = @UserId AND site_ref = @Site)
            THEN N'OK' ELSE N'MISSING - re-save the user in the Users form' END
UNION ALL
SELECT N'Password never expires',
       CASE WHEN (SELECT PasswordNeverExpires FROM dbo.UserNames WHERE UserId = @UserId) = 1
            THEN N'OK' ELSE N'NO - the app stops working when the password expires' END
UNION ALL
SELECT N'Not a super user',
       CASE WHEN (SELECT SuperUserFlag FROM dbo.UserNames WHERE UserId = @UserId) = 0
            THEN N'OK' ELSE N'NO - uncheck Super User; Hermes only needs the three IDOs' END
UNION ALL
SELECT N'Read on ' + i.IdoName,
       CASE WHEN EXISTS (SELECT 1 FROM dbo.AccountAuthorizations a
                         WHERE a.ObjectName1 = i.IdoName AND a.ObjectType = 2 AND a.UserFlag = 1
                           AND a.Id = @UserId AND a.ReadPrivilege = 1)
            THEN N'OK' ELSE N'MISSING' END
FROM   @Idos i;
GO

PRINT '';
IF EXISTS (SELECT 1 FROM [IND_App].dbo.UserNames WHERE Username = N'Hermes')
    PRINT 'Syteline ready. Check that every line of the report above reads OK.';
ELSE
    PRINT 'NOT FINISHED - create the Hermes user in the Users form, then run this again.';
GO
