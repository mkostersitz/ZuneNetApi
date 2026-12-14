<#
.SYNOPSIS
    Points the Zune software's sign-in at a private ZuneNetApi server.

.DESCRIPTION
    The Zune software signs in through msidcrl40.dll, which reads its endpoints from
    a Microsoft-signed ppcrlconfig file. That file can't be edited: a patched copy
    fails its signature check and msidcrl falls back to (or re-downloads) the signed
    one, which points at login.live.com. Microsoft's login.live.com no longer
    accepts this protocol, so sign-in shows "Unknown Error".

    Instead, this script leaves the signed config alone and:
      1. Maps login.live.com to your server in the hosts file.
      2. Removes any hosts entry for clientconfig.passport.net, so msidcrl doesn't
         download a config from your server that then fails its signature check.
      3. Trusts the private CA from scripts/make-login-live-cert.sh. The CA is
         name-constrained to login.live.com, so it can't vouch for any other site.
      4. Checks every ppcrlconfig*.dll it can find and reports any whose signature
         is broken, restoring an intact backup if one sits next to it.

    Only the Zune software's sign-in is answered by your server; every other
    login.live.com request (Windows, Store, OneDrive, browser sign-in) is passed
    through to Microsoft by the login service. Run with -Remove to undo.

.PARAMETER ServerIp
    IP address of the server running ZuneNetApi (Traefik on port 443).

.PARAMETER CaCertificate
    Path to zune-signin-ca.crt produced by make-login-live-cert.sh.

.PARAMETER Remove
    Undo everything: remove the hosts entry and the CA.

.EXAMPLE
    .\Set-ZuneLocalSignIn.ps1 -ServerIp 192.168.88.46 -CaCertificate .\zune-signin-ca.crt

.EXAMPLE
    .\Set-ZuneLocalSignIn.ps1 -Remove
#>
[CmdletBinding(DefaultParameterSetName = 'Apply')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Apply')]
    [ipaddress] $ServerIp,

    [Parameter(Mandatory, ParameterSetName = 'Apply')]
    [string] $CaCertificate,

    [Parameter(Mandatory, ParameterSetName = 'Remove')]
    [switch] $Remove
)

$ErrorActionPreference = 'Stop'

$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this script from an elevated (Administrator) PowerShell.'
}

$hostsPath = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$marker = '# zune-local-signin'
$caSubject = 'CN=Zune Private Server Sign-in CA'

function Set-HostsEntries([string[]] $newLines, [string[]] $dropHosts) {
    $lines = @(Get-Content -LiteralPath $hostsPath -ErrorAction SilentlyContinue)
    $kept = foreach ($line in $lines) {
        if ($line -like "*$marker*") { continue }
        $fields = ($line -replace '#.*$', '').Trim() -split '\s+'
        if ($fields.Count -ge 2 -and ($fields[1..($fields.Count - 1)] | Where-Object { $dropHosts -contains $_.ToLowerInvariant() })) {
            Write-Host "  removing hosts line: $line"
            continue
        }
        $line
    }
    $content = @($kept) + $newLines
    Copy-Item -LiteralPath $hostsPath -Destination "$hostsPath.zune-signin.bak" -Force
    Set-Content -LiteralPath $hostsPath -Value $content -Encoding ascii
    ipconfig /flushdns | Out-Null
}

function Test-PpcrlConfigs {
    $roots = @(
        "$env:CommonProgramFiles\microsoft shared\Windows Live",
        "${env:CommonProgramFiles(x86)}\microsoft shared\Windows Live",
        "$env:ProgramFiles\Zune",
        "${env:ProgramFiles(x86)}\Zune",
        "$env:SystemRoot\System32",
        "$env:SystemRoot\SysWOW64",
        "$env:ProgramData\Microsoft\IdentityCRL",
        "$env:LOCALAPPDATA\Microsoft\IdentityCRL"
    ) | Where-Object { $_ -and (Test-Path -LiteralPath $_) }

    $configs = foreach ($root in $roots) {
        Get-ChildItem -LiteralPath $root -Filter 'ppcrlconfig*.dll' -File -ErrorAction SilentlyContinue
    }
    if (-not $configs) {
        Write-Host '  no ppcrlconfig*.dll found in the usual places (msidcrl may keep it in its cache only).'
        return
    }

    foreach ($file in $configs) {
        $sig = Get-AuthenticodeSignature -LiteralPath $file.FullName
        if ($sig.Status -eq 'Valid') {
            Write-Host "  OK      $($file.FullName)"
            continue
        }

        Write-Warning "  BROKEN  $($file.FullName) (signature: $($sig.Status))"
        $backup = Get-ChildItem -LiteralPath $file.DirectoryName -File -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -like "$($file.BaseName)*" -and $_.FullName -ne $file.FullName -and $_.Name -match '\.(bak|orig|original)' } |
            Where-Object { (Get-AuthenticodeSignature -LiteralPath $_.FullName).Status -eq 'Valid' } |
            Select-Object -First 1
        if ($backup) {
            Copy-Item -LiteralPath $file.FullName -Destination "$($file.FullName).patched" -Force
            Copy-Item -LiteralPath $backup.FullName -Destination $file.FullName -Force
            Write-Host "          restored from $($backup.Name) (patched copy kept as $($file.Name).patched)"
        }
        else {
            Write-Warning '          no signed backup next to it. Restore the original file (for example by repairing the Zune or Windows Live install).'
        }
    }
}

if ($Remove) {
    Write-Host 'Removing hosts entries...'
    Set-HostsEntries @() @()
    Write-Host 'Removing the sign-in CA...'
    Get-ChildItem Cert:\LocalMachine\Root | Where-Object Subject -eq $caSubject | Remove-Item
    Write-Host 'Done. Microsoft account sign-in works again on this PC.'
    return
}

$CaCertificate = (Resolve-Path -LiteralPath $CaCertificate).Path
$ca = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 $CaCertificate
if ($ca.Subject -ne $caSubject) {
    throw "Expected the CA from make-login-live-cert.sh ($caSubject), got '$($ca.Subject)'."
}

# live.zune.net: after sign-in Zune's embedded browser opens live.zune.net/.../linkCookie.ashx,
# which the login service answers locally (HTTPS uses the server's *.zune.net certificate).
Write-Host "Mapping login.live.com and live.zune.net to $ServerIp (and dropping any clientconfig.passport.net entry)..."
Set-HostsEntries @("$ServerIp login.live.com $marker", "$ServerIp live.zune.net $marker") @('login.live.com', 'live.zune.net', 'clientconfig.passport.net')

Write-Host 'Trusting the sign-in CA (name-constrained to login.live.com)...'
Import-Certificate -FilePath $CaCertificate -CertStoreLocation Cert:\LocalMachine\Root | Out-Null

Write-Host 'Checking ppcrlconfig signatures...'
Test-PpcrlConfigs

Write-Host 'Checking the server...'
try {
    $resp = Invoke-WebRequest -Uri 'https://login.live.com/' -UseBasicParsing -TimeoutSec 10
    Write-Host "  https://login.live.com/ answered HTTP $($resp.StatusCode) with a trusted certificate."
}
catch {
    Write-Warning "  Could not reach https://login.live.com/ on $ServerIp : $($_.Exception.Message)"
}

Write-Host ''
Write-Host 'Done. Restart the Zune software and sign in with an account created by'
Write-Host '  docker compose exec login dotnet Zune.Net.Login.dll account add <sign-in name> <Zune tag>'
