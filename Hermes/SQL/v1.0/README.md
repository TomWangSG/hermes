# Hermes provisioning — `HQ_Security\svc_hermes`

Everything the Hermes service account needs, and where to run it.

As of 2026-09-04 this login **does not exist** on `sl10-dev-db`, `sl10-pilot-db`,
`sl10-live-db` or `app-db-dev` — checked against `sys.server_principals`. All of it is
new provisioning.

## Order of operations

| # | What | Where | Script |
|---|---|---|---|
| 1 | AD account exists | — | already done |
| 2 | `Hermes` database exists | `app-db-*` | by hand (`CREATE DATABASE [Hermes]`) |
| 3 | **Tables, keys and indexes** | `Hermes` DB | `Hermes - Create Tables.sql` |
| 4 | Prove the constraints behave | `Hermes` DB | `Hermes - Verify Schema Constraints.sql` |
| 5 | Application + Common database access | `app-db-*` | `Hermes - UserCreationScript.sql` |
| 6 | Syteline read access — **only if reading `IND_App` directly** | `sl10-*` | `Hermes - SytelineUserCreationScript.sql` |
| 7 | Document store ACL, log-on-as-a-service | app server | `..\..\Deploy\Provision-ServiceAccount.ps1` |
| 8 | IIS app pool identity | app server | by hand, see below |
| 9 | `Hermes.Sync` service install | app server | by hand, see below |

Steps 3 and 4 are done on **localhost** as of 2026-09-10. Nine tables created, and all
seven constraint checks pass. Nothing has been run on `app-db-dev` or above.

```
sqlcmd -S localhost -d Hermes -E -b -i "Hermes - Create Tables.sql"
sqlcmd -S localhost -d Hermes -E    -i "Hermes - Verify Schema Constraints.sql"
```

Both scripts are re-runnable. `Create Tables` guards every object with `IF NOT EXISTS`
and drops nothing; `Verify Schema Constraints` works inside a transaction it rolls back,
so it leaves no data behind and is safe against any environment.

### A gotcha worth knowing

Several tables carry **filtered indexes** — `UX_ShipmentDocument_OnePerType`,
`UX_CustomerContact_Active` and two others. SQL Server refuses to modify a table with a
filtered index unless `ANSI_NULLS` and `QUOTED_IDENTIFIER` are both `ON`, and **sqlcmd
defaults `QUOTED_IDENTIFIER` off** unless you pass `-I`. Both scripts set the options
explicitly so it does not matter how they are invoked, but any other tool that writes to
these tables needs the same. EF Core sets both `ON` by default, so the application is
fine.

## Server mapping

| Environment | Application DB | Syteline |
|---|---|---|
| Local / Development | `app-db-dev.ica.com` | `sl10-dev-db.ica.com` |
| Testing | `app-db-test.ica.com` | `sl10-pilot-db.ica.com` |
| Staging | `app-db-staging.ica.com` | `sl10-live-db.ica.com` |
| Production | `app-db.ica.com` | `sl10-live-db.ica.com` |

Both SQL scripts are re-runnable — they drop and recreate the login and users, killing
open sessions first — so running them twice is harmless.

## Two things that are *not* covered by these scripts

**The IDO path needs a Syteline account, not this one.** Hermes reads Syteline through
IDOs (`IND_st_hdr_msts`, `SLCos`, `SLCustAddrs`). IDO authentication takes a **Syteline
application username and password** via
`{baseUrl}/token/{config}/{username}/{password}` — a credential this AD account does not
provide. Someone has to provision a Syteline user with access to those three IDOs, and
its password has to reach the app as a secret rather than as a connection string. Until
that exists, `Hermes - SytelineUserCreationScript.sql` is only useful if the mirror
worker falls back to reading `IND_App` over SQL.

**The Hermes database itself.** These scripts grant rights *on* the `Hermes` database;
they do not create it. It has to exist first, and its schema comes from the EF Core
migration in story 12972.

## Permissions granted, and why they stop where they do

| Database | Rights | Reasoning |
|---|---|---|
| `Hermes` | `db_datareader`, `db_datawriter`, `EXECUTE` on `dbo` | Runtime only. **No DDL** — see below. |
| `Common` | `db_datareader` | Hermes does not own Common data. Matches SDSFinder. |
| `IND_App` | `db_datareader`, plus explicit `DENY INSERT, UPDATE, DELETE` | Syteline is the source of truth; Hermes must never write to the ERP. |
| Document store | `ReadAndExecute`, `Write` — **no Delete** | Documents are soft-deleted in the database, never removed from disk, so Delete is never needed. |

### Document store location

The `d$` **administrative share** on the application server, matching SDSFinder:

| Environment | Path |
|---|---|
| Local / Development | `\\app-dev\d$\inetpub\UploadedDocuments\Hermes` |
| Testing | `\\app-test\d$\inetpub\UploadedDocuments\Hermes` |
| Staging | `\\app-staging\d$\inetpub\UploadedDocuments\Hermes` |
| Production | `\\app-prod\d$\inetpub\UploadedDocuments\Hermes` |

**This requires `svc_hermes` to be a local administrator on the target server** — `d$` is
only reachable by administrators. That is broader than this application needs, and it is
the one place Hermes holds more privilege than its function requires; it was chosen to
stay consistent with the existing document application. The narrow `ReadAndExecute +
Write` ACL is still applied, even though admin membership can bypass it.

Because only **relative** paths are stored in the database, moving to a dedicated named
share later is a configuration change plus a file copy — not a data migration.

**One deliberate departure from the SDSFinder scripts:** SDSFinder grants
`db_datawriter` **and** `EXECUTE` on `IND_App`. Hermes grants read-only and explicitly
denies writes — copying SDSFinder there would give a shipping-document app write access
to the ERP.

**On migrations.** The runtime account gets no schema rights. Apply migrations either
under a deployment identity, or generate an idempotent script and hand it to a DBA:

```
dotnet ef migrations script --idempotent --project Hermes -o Hermes\SQL\v1.0\Hermes-Schema.sql
```

Section 6 of the app-DB script can grant `db_ddladmin` if you decide the application
should migrate itself — it is commented out on purpose.

## By hand on the application server

```powershell
# IIS application pool identity
Import-Module WebAdministration
Set-ItemProperty IIS:\AppPools\Hermes -Name processModel.identityType   -Value SpecificUser
Set-ItemProperty IIS:\AppPools\Hermes -Name processModel.userName       -Value 'HQ_Security\svc_hermes'
Set-ItemProperty IIS:\AppPools\Hermes -Name processModel.password       -Value '<password>'

# Hermes.Sync as a Windows Service
sc.exe create Hermes.Sync binPath= "D:\Apps\Hermes.Sync\Hermes.Sync.exe" obj= "HQ_Security\svc_hermes" password= "<password>" start= auto
sc.exe description Hermes.Sync "Hermes shipment mirror and document retrieval"
```

**Kerberos note.** Running the app pool as a domain account rather than
`ApplicationPoolIdentity` means Windows Authentication needs a Service Principal Name
registered for the site host, or Kerberos fails and silently degrades to NTLM:

```
setspn -S HTTP/apps.ica.com HQ_Security\svc_hermes
```

Hermes reaches SQL as the service account itself, not as the signed-in user, so no
constrained delegation is required.
