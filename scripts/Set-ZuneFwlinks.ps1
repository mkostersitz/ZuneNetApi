<#
.SYNOPSIS
    Sends the Zune software's help, privacy, legal, feedback and podcast links to a
    private ZuneNetApi server instead of Microsoft's retired pages.

.DESCRIPTION
    Those links are old Microsoft fwlink ids built into the Zune software
    (http://go.microsoft.com/fwlink/?LinkId=...). Zune opens them in the default
    browser, and Microsoft now sends retired ids to Bing.

    This script:
      1. Maps go.microsoft.com to your server in the hosts file.
      2. Trusts the private CA from scripts/make-fwlink-cert.sh (browsers upgrade the
         links to https). The CA is name-constrained to go.microsoft.com, so it can't
         vouch for any other site.

    The server answers Zune's link ids itself and passes every other fwlink through to
    Microsoft, so other programs' links keep working while the server is up. If the
    server is down, every go.microsoft.com link on this PC fails: run with -Remove.
    See docs/protocol/fwlinks.md.

.PARAMETER ServerIp
    IP address of the server (nginx on ports 80 and 443).

.PARAMETER CaCertificate
    Path to zune-fwlink-ca.crt produced by make-fwlink-cert.sh.

.PARAMETER Remove
    Undo everything: remove the hosts entry and the CA.

.EXAMPLE
    .\Set-ZuneFwlinks.ps1 -ServerIp 192.168.88.46 -CaCertificate .\zune-fwlink-ca.crt

.EXAMPLE
    .\Set-ZuneFwlinks.ps1 -Remove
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
$marker = '# zune-fwlinks'
$caSubject = 'CN=Zune Private Server Links CA'

function Set-HostsEntries([string[]] $newLines) {
    $text = [IO.File]::ReadAllText($hostsPath)
    $lines = $text -split "`r?`n"
    $kept = @(foreach ($line in $lines) {
        if ($line -like "*$marker*") { continue }
        $fields = ($line -replace '#.*$', '').Trim() -split '\s+'
        if ($fields.Count -ge 2 -and ($fields[1..($fields.Count - 1)] -contains 'go.microsoft.com')) {
            Write-Host "  removing hosts line: $line"
            continue
        }
        $line
    })
    while ($kept.Count -gt 0 -and $kept[-1] -eq '') { $kept = @($kept | Select-Object -SkipLast 1) }
    $content = ((@($kept) + $newLines) -join "`r`n") + "`r`n"
    if ($content.Trim().Length -eq 0 -and $text.Trim().Length -gt 0) { throw 'Refusing to write an empty hosts file.' }
    Copy-Item -LiteralPath $hostsPath -Destination "$hostsPath.zune-fwlinks.bak" -Force
    # WriteAllBytes, not Set-Content: a Set-Content rewrite once left the hosts file empty.
    [IO.File]::WriteAllBytes($hostsPath, [Text.Encoding]::ASCII.GetBytes($content))
    ipconfig /flushdns | Out-Null
}

if ($Remove) {
    Write-Host 'Removing the go.microsoft.com hosts entry...'
    Set-HostsEntries @()
    Write-Host 'Removing the links CA...'
    Get-ChildItem Cert:\LocalMachine\Root | Where-Object Subject -eq $caSubject | Remove-Item
    Write-Host 'Done. go.microsoft.com goes straight to Microsoft again.'
    return
}

$CaCertificate = (Resolve-Path -LiteralPath $CaCertificate).Path
$ca = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 $CaCertificate
if ($ca.Subject -ne $caSubject) {
    throw "Expected the CA from make-fwlink-cert.sh ($caSubject), got '$($ca.Subject)'."
}

Write-Host "Mapping go.microsoft.com to $ServerIp..."
Set-HostsEntries @("$ServerIp go.microsoft.com $marker")

Write-Host 'Trusting the links CA (name-constrained to go.microsoft.com)...'
Import-Certificate -FilePath $CaCertificate -CertStoreLocation Cert:\LocalMachine\Root | Out-Null

Write-Host 'Checking the server...'
try {
    $resp = Invoke-WebRequest -Uri 'https://go.microsoft.com/zune-help' -UseBasicParsing -TimeoutSec 10
    Write-Host "  https://go.microsoft.com/zune-help answered HTTP $($resp.StatusCode) with a trusted certificate."
}
catch {
    Write-Warning "  Could not reach https://go.microsoft.com/zune-help on $ServerIp : $($_.Exception.Message)"
}
Write-Host 'Done. Zune''s help, privacy, legal, feedback and podcast links now open working pages.'
