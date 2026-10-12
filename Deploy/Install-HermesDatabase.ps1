<#
.SYNOPSIS
    Runs a Hermes SQL install script against a server.

.DESCRIPTION
    Exists because a .sql file cannot simply be handed to ADO.NET: GO is a
    client-side batch separator, not T-SQL, and the server rejects it. This splits
    on GO and runs the batches in order.

    Connects to MASTER, not to Hermes. The app database script creates the
    database if it is absent, so connecting to Hermes first would fail on exactly
    the new environment the script exists to set up.

    No sqlcmd dependency: this runs in a deployment group job, on the application
    server, which has no reason to have the SQL Server command line utilities.

    The scripts are guarded and idempotent, so running this twice is safe and
    changes nothing the second time.

    Run as an identity with sysadmin rights - the scripts create a login and a
    database. The runtime account (svc_hermes) is deliberately granted neither.

.PARAMETER ServerInstance
    SQL Server to run against. For the app database this is app-db-dev /
    app-db-test / app-db-staging / app-db; for the Syteline script it is the
    sl10-* server.

.PARAMETER ScriptPath
    The .sql file to run.

.EXAMPLE
    .\Install-HermesDatabase.ps1 -ServerInstance 'app-db-test.ica.com' `
        -ScriptPath '.\Hermes\SQL\v1.0\Hermes - App Database.sql'

.EXAMPLE
    .\Install-HermesDatabase.ps1 -ServerInstance 'app-db-test.ica.com' `
        -ScriptPath '.\Hermes\SQL\v1.5\Hermes - Piyovi Document Mapping.sql'

    Later versions run after v1.0, in version order.

.EXAMPLE
    .\Install-HermesDatabase.ps1 -ServerInstance 'sl10-pilot-db.ica.com' `
        -ScriptPath '.\Hermes\SQL\v1.0\Hermes - IND_App Permissions.sql'
#>
[CmdletBinding(DefaultParameterSetName = 'Integrated')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Integrated')] [string] $ServerInstance,
    [Parameter(Mandatory, ParameterSetName = 'ConnectionString')] [string] $ConnectionString,
    [Parameter(Mandatory)] [string] $ScriptPath
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $ScriptPath)) { throw "Script not found: $ScriptPath" }

$scriptName = Split-Path $ScriptPath -Leaf

if ($PSCmdlet.ParameterSetName -eq 'ConnectionString') {
    # Pass this from a SECRET release variable, never a literal. Note the scripts
    # need sysadmin to create a login and dbcreator to create a database; an account
    # holding only db_owner on Hermes will apply the schema and skip those sections
    # with instructions, which is the intended split.
    $connectionString = $ConnectionString

    # Echo the target without the credential, so the log identifies the server it
    # touched without publishing how to reach it.
    $safe = ($ConnectionString -split ';' |
             Where-Object { $_ -and $_ -notmatch '(?i)^\s*(password|pwd)\s*=' }) -join ';'
    Write-Host "Target : $safe"
}
else {
    $connectionString =
        "Server=$ServerInstance;Database=master;Integrated Security=true;Encrypt=false;Application Name=Hermes Deployment"
    Write-Host "Server : $ServerInstance (integrated)"
}

Write-Host "Script : $scriptName"
Write-Host ''

$connection = New-Object System.Data.SqlClient.SqlConnection $connectionString

# PRINT output is how the scripts report what they found and created. Without this
# handler it is discarded, and a deployment log that says nothing is indistinguishable
# from one where nothing happened.
$handler = {
    param($sender, $e)
    foreach ($line in ($e.Message -split "`n")) {
        if ($line.Trim()) { Write-Host "  $($line.TrimEnd())" }
    }
}
$connection.add_InfoMessage($handler)
$connection.FireInfoMessageEventOnUserErrors = $false

try {
    $connection.Open()

    $text = Get-Content -LiteralPath $ScriptPath -Raw

    # Only a GO alone on its line separates a batch, so the match is anchored. \r is
    # matched explicitly: these files are CRLF, and under Multiline the $ anchor sits
    # before the \n with the \r still to its left.
    $batches = [System.Text.RegularExpressions.Regex]::Split(
        $text, '(?im)^[ \t]*GO[ \t]*(?:\d+)?[ \t\r]*$')

    $batchNumber = 0

    foreach ($batch in $batches) {
        $batchNumber++
        if ([string]::IsNullOrWhiteSpace($batch)) { continue }

        $command = $connection.CreateCommand()
        $command.CommandText = $batch
        $command.CommandTimeout = 600

        try { [void]$command.ExecuteNonQuery() }
        catch { throw "Failed in $scriptName at batch ${batchNumber}: $($_.Exception.Message)" }
        finally { $command.Dispose() }
    }

    Write-Host ''
    Write-Host "$scriptName completed."
}
finally {
    if ($connection.State -ne 'Closed') { $connection.Close() }
    $connection.Dispose()
}
