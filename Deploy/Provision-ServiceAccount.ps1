<#
.SYNOPSIS
    Provisions HQ_Security\svc_hermes on a Hermes application server.

.DESCRIPTION
    Grants the two server-side rights the SQL scripts cannot:

      1. Filesystem rights on the document store.
      2. The "Log on as a service" right, so Hermes.Sync can run as this account.

    Deliberately does NOT grant Modify. Hermes soft-deletes documents - it marks the
    database row deleted and leaves the file in place - so the account never needs
    Delete on the store. ReadAndExecute + Write allows create and append but not
    delete, which means a bug cannot destroy a customer's shipping documents.

    THE STORE IS THE d$ ADMINISTRATIVE SHARE, matching SDSFinder
    (\\app-prod\d$\inetpub\UploadedDocuments\Hermes). Two consequences to accept:

      - Reaching d$ requires the service account to be a LOCAL ADMINISTRATOR on the
        target server. That is broader than this application needs, and it is why the
        ACL below still grants only ReadAndExecute + Write - the narrower grant is
        worth keeping even though admin membership can bypass it.
      - Run this script ON the application server against the local path
        (D:\inetpub\UploadedDocuments\Hermes). Setting an ACL through the admin share
        from another machine works but is easy to point at the wrong host.

.PARAMETER Apply
    Without this, the script reports what it would change and exits. Nothing is
    modified unless -Apply is passed.

.EXAMPLE
    .\Provision-ServiceAccount.ps1
    .\Provision-ServiceAccount.ps1 -Apply
    .\Provision-ServiceAccount.ps1 -DocumentStore 'E:\HermesDocuments' -Apply

.NOTES
    Run elevated, on the application server. The IIS application pool identity is
    set separately - see Hermes\SQL\README.md.
#>
[CmdletBinding()]
param(
    [string] $Account       = 'HQ_Security\svc_hermes',
    # The local path behind the d$ share. Pass the UNC form only if you are deliberately
    # provisioning a remote server and are certain of the host name.
    [string] $DocumentStore = 'D:\inetpub\UploadedDocuments\Hermes',
    [switch] $Apply
)

$ErrorActionPreference = 'Stop'

function Write-Step($text) { Write-Host "`n== $text" -ForegroundColor Cyan }
function Write-Would($text) { Write-Host "   WOULD: $text" -ForegroundColor Yellow }
function Write-Did($text)   { Write-Host "   DONE : $text" -ForegroundColor Green }

if (-not $Apply) {
    Write-Host 'Reporting only. Re-run with -Apply to make changes.' -ForegroundColor Yellow
}

# Reading and writing user-rights policy both require elevation. Fail fast when
# applying; degrade to reporting when not, so the script is still useful for a
# dry run from a workstation.
$identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
$isElevated = (New-Object System.Security.Principal.WindowsPrincipal($identity)).IsInRole(
    [System.Security.Principal.WindowsBuiltInRole]::Administrator)

if ($Apply -and -not $isElevated) {
    throw 'Run elevated. Creating the store ACL and granting the service logon right both require administrator rights.'
}

# ---------------------------------------------------------------------------
# 0. The account must resolve before anything else is attempted
# ---------------------------------------------------------------------------
Write-Step "Resolving $Account"
try {
    $ntAccount = New-Object System.Security.Principal.NTAccount($Account)
    $sid = $ntAccount.Translate([System.Security.Principal.SecurityIdentifier])
    Write-Host "   resolved to SID $($sid.Value)"
}
catch {
    throw "Could not resolve '$Account'. Check the account exists in AD and that this machine is domain-joined. $($_.Exception.Message)"
}

# ---------------------------------------------------------------------------
# 1. Document store folder and ACL
# ---------------------------------------------------------------------------
Write-Step "Document store: $DocumentStore"

if (-not (Test-Path -LiteralPath $DocumentStore)) {
    if ($Apply) {
        New-Item -ItemType Directory -Path $DocumentStore -Force | Out-Null
        Write-Did "created $DocumentStore"
    }
    else {
        Write-Would "create $DocumentStore"
    }
}
else {
    Write-Host '   folder already exists'
}

# ReadAndExecute + Write: create and append, but no delete. See .DESCRIPTION.
$rights = [System.Security.AccessControl.FileSystemRights]'ReadAndExecute, Write'
$inherit = [System.Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
$propagation = [System.Security.AccessControl.PropagationFlags]::None
$rule = New-Object System.Security.AccessControl.FileSystemAccessRule(
    $sid, $rights, $inherit, $propagation, [System.Security.AccessControl.AccessControlType]::Allow)

if ($Apply) {
    $acl = Get-Acl -LiteralPath $DocumentStore
    $acl.SetAccessRule($rule)
    Set-Acl -LiteralPath $DocumentStore -AclObject $acl
    Write-Did "granted ReadAndExecute+Write on $DocumentStore (no Delete)"
}
else {
    Write-Would "grant ReadAndExecute+Write on $DocumentStore (no Delete)"
}

# ---------------------------------------------------------------------------
# 2. "Log on as a service" (SeServiceLogonRight) for Hermes.Sync
# ---------------------------------------------------------------------------
Write-Step 'Log on as a service right'

if (-not $isElevated) {
    # Reading the policy needs elevation too, so on a dry run from a workstation the
    # most that can honestly be said is what would be attempted.
    Write-Would "add $Account to SeServiceLogonRight (current policy unreadable without elevation)"
    Write-Host '   run elevated on the application server to check and apply this' -ForegroundColor Yellow
}
else {
    $tempDir = Join-Path $env:TEMP ("hermes-secpol-" + [System.Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tempDir -Force | Out-Null
    $exportPath = Join-Path $tempDir 'export.inf'

    try {
        & secedit.exe /export /cfg $exportPath /areas USER_RIGHTS | Out-Null
        if (-not (Test-Path -LiteralPath $exportPath)) { throw 'secedit export produced no file.' }

        $line = (Get-Content -LiteralPath $exportPath | Where-Object { $_ -match '^SeServiceLogonRight' })
        $current = if ($line) { ($line -split '=', 2)[1].Trim() } else { '' }

        if ($current -match [regex]::Escape($sid.Value)) {
            Write-Host '   already granted'
        }
        elseif (-not $Apply) {
            Write-Would "add $Account to SeServiceLogonRight"
        }
        else {
            # secedit /configure replaces the whole privilege list, so the existing
            # members must be carried over or every other service account loses the right.
            $updated = if ([string]::IsNullOrWhiteSpace($current)) { "*$($sid.Value)" }
                       else { "$current,*$($sid.Value)" }

            $importPath = Join-Path $tempDir 'import.inf'
            @(
                '[Unicode]'
                'Unicode=yes'
                '[Version]'
                'signature="$CHICAGO$"'
                'Revision=1'
                '[Privilege Rights]'
                "SeServiceLogonRight = $updated"
            ) | Set-Content -LiteralPath $importPath -Encoding Unicode

            $dbPath = Join-Path $tempDir 'secedit.sdb'
            & secedit.exe /configure /db $dbPath /cfg $importPath /areas USER_RIGHTS | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "secedit /configure returned $LASTEXITCODE." }
            Write-Did "added $Account to SeServiceLogonRight"
        }
    }
    finally {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# ---------------------------------------------------------------------------
# 3. Verify
# ---------------------------------------------------------------------------
Write-Step 'Verification'

if (Test-Path -LiteralPath $DocumentStore) {
    Get-Acl -LiteralPath $DocumentStore |
        Select-Object -ExpandProperty Access |
        Where-Object { $_.IdentityReference -like "*svc_hermes*" } |
        Format-Table IdentityReference, FileSystemRights, AccessControlType, IsInherited -AutoSize
}

Write-Host "`nStill to do by hand (not scriptable from here):" -ForegroundColor Cyan
Write-Host '  - Set the Hermes IIS application pool identity to this account.'
Write-Host '  - Add the account to the LOCAL ADMINISTRATORS group on this server, which the'
Write-Host '    d$ administrative share requires. Without it, uploads fail with access denied.'
Write-Host '  - Install Hermes.Sync with: sc.exe create Hermes.Sync obj= "HQ_Security\svc_hermes" password= "..."'
Write-Host '  - Run the two SQL scripts in Hermes\SQL (see its README).'
Write-Host '  - Confirm the document share is included in the nightly backup (open question 4.3).'
