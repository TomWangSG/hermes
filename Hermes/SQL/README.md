# Hermes SQL

Two scripts install everything, one per server. Run them in order, as an identity with
sysadmin rights. Both are re-runnable and drop nothing.

| # | Script | Run on |
|---|---|---|
| 1 | `Hermes - 1 - App Database.sql` | the application database server |
| 2 | `Hermes - 2 - Syteline.sql` | the Syteline server, **after** creating the `Hermes` user in Syteline's Users form (steps in the script header) |

```
sqlcmd -S app-db-prod.ica.com  -E -C -b -i "Hermes - 1 - App Database.sql"
sqlcmd -S sl10-live-db.ica.com -E -C -b -i "Hermes - 2 - Syteline.sql"
```

Script 2's last result set is a checklist; every line should read `OK`. If the `Hermes`
Syteline user does not exist yet, script 2 grants the service account and then stops with
an error saying so. Create the user and run it again.

`Hermes - Verify Schema Constraints.sql` is optional: it proves the schema enforces its
key rules, inside a transaction it rolls back, so it is safe on any environment. Expect
seven PASS lines.

## Server mapping

| Environment | Application DB | Syteline |
|---|---|---|
| Local | `localhost` | `sl10-dev-db.ica.com` |
| Development | `app-db-dev.ica.com` | `sl10-dev-db.ica.com` |
| Testing | `app-db-test.ica.com` | `sl10-pilot-db.ica.com` |
| Staging | `app-db-staging.ica.com` | `sl10-live-db.ica.com` |
| Production | `app-db-prod.ica.com` | `sl10-live-db.ica.com` |

Staging and Production share live Syteline, so script 2 runs there once.

`app-db.ica.com` is **not** a server: `ica.com` answers every unknown name with the same
public addresses, so a wrong host name resolves instead of failing.

## Changing the schema

Add the change to script 1, guarded like everything else in it (`IF OBJECT_ID ... IS NULL`,
`IF COL_LENGTH ... IS NULL`), then rerun script 1 on each environment. Because every object
is guarded, the same script builds a new database and updates an existing one, so there
are no per-version upgrade scripts to run in order.

## Not SQL: by hand on the application server

`..\..\Deploy\Provision-ServiceAccount.ps1` sets up the document store ACL and
log-on-as-a-service, and lists what it cannot do. Beyond that:

```powershell
# IIS application pool identity
Import-Module WebAdministration
Set-ItemProperty IIS:\AppPools\Hermes -Name processModel.identityType -Value SpecificUser
Set-ItemProperty IIS:\AppPools\Hermes -Name processModel.userName     -Value 'HQ_Security\svc_hermes'
Set-ItemProperty IIS:\AppPools\Hermes -Name processModel.password     -Value '<password>'

# Hermes.Sync as a Windows Service - the release does not deploy it
sc.exe create Hermes.Sync binPath= "D:\Apps\Hermes.Sync\Hermes.Sync.exe" obj= "HQ_Security\svc_hermes" password= "<password>" start= auto
sc.exe description Hermes.Sync "Hermes shipment mirror and document retrieval"

# Kerberos: the pool runs as a domain account, so Windows Authentication needs an SPN
setspn -S HTTP/apps.ica.com HQ_Security\svc_hermes
```

`svc_hermes` must also be a local administrator on the server: the document store is on
the `d$` administrative share, matching SDSFinder.

## Gotcha: filtered indexes

Several tables carry filtered indexes. SQL Server refuses to modify those tables unless
`ANSI_NULLS` and `QUOTED_IDENTIFIER` are both `ON`, and **sqlcmd defaults
`QUOTED_IDENTIFIER` off** unless you pass `-I`. The scripts set both themselves; any other
tool writing to these tables needs the same. EF Core sets both on by default.
