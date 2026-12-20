<#
.SYNOPSIS
  Authenticode-signs files with a PFX certificate (SHA-256, RFC 3161 timestamp).
.DESCRIPTION
  The certificate password comes from the SIGNING_CERT_PASSWORD environment variable so it
  never appears on a command line or in logs.
#>
param(
    [Parameter(Mandatory)] [string] $Pfx,
    [Parameter(Mandatory)] [string[]] $Files,
    [string] $TimestampUrl = 'http://timestamp.digicert.com'
)

$ErrorActionPreference = 'Stop'
$signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" |
    Sort-Object { [version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1
if (-not $signtool) { throw 'signtool.exe not found (Windows SDK).' }

foreach ($file in $Files) {
    & $signtool.FullName sign /fd SHA256 /td SHA256 /tr $TimestampUrl /f $Pfx /p $env:SIGNING_CERT_PASSWORD /d 'Paperless Agent' $file
    if ($LASTEXITCODE -ne 0) { throw "Signing failed: $file" }
    & $signtool.FullName verify /pa $file
    if ($LASTEXITCODE -ne 0) { throw "Signature check failed: $file" }
}
