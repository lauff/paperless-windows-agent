<#
.SYNOPSIS
  Writes the winget manifests (lauff.PaperlessAgent) for a released MSI.
.DESCRIPTION
  Produces the three files of the winget multi-file format (version, installer,
  defaultLocale) in -OutputDirectory\manifests\l\lauff\PaperlessAgent\<version>, ready to be
  submitted to microsoft/winget-pkgs (for example with wingetcreate).
#>
param(
    [Parameter(Mandatory)] [string] $Version,
    [Parameter(Mandatory)] [string] $MsiPath,
    [Parameter(Mandatory)] [string] $InstallerUrl,
    [string] $OutputDirectory = 'winget',
    [string] $ReleaseNotesUrl = ''
)

$ErrorActionPreference = 'Stop'
$id = 'lauff.PaperlessAgent'
$manifestVersion = '1.10.0'
$sha = (Get-FileHash -Algorithm SHA256 -Path $MsiPath).Hash.ToUpperInvariant()

# ProductCode from the MSI's Property table, so winget can match the installed package.
$productCode = $null
if ($IsWindows -or $env:OS -eq 'Windows_NT') {
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $db = $installer.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $installer, @((Resolve-Path $MsiPath).Path, 0))
    $view = $db.GetType().InvokeMember('OpenView', 'InvokeMethod', $null, $db, @("SELECT Value FROM Property WHERE Property='ProductCode'"))
    $view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null) | Out-Null
    $record = $view.GetType().InvokeMember('Fetch', 'InvokeMethod', $null, $view, $null)
    $productCode = $record.GetType().InvokeMember('StringData', 'GetProperty', $null, $record, 1)
    $view.GetType().InvokeMember('Close', 'InvokeMethod', $null, $view, $null) | Out-Null
}

$dir = Join-Path $OutputDirectory "manifests/l/lauff/PaperlessAgent/$Version"
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$header = "# Created by installer/New-WingetManifest.ps1"

@"
$header
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.version.$manifestVersion.schema.json
PackageIdentifier: $id
PackageVersion: $Version
DefaultLocale: en-US
ManifestType: version
ManifestVersion: $manifestVersion
"@ | Set-Content -Encoding utf8NoBOM (Join-Path $dir "$id.yaml")

$productCodeLine = if ($productCode) { "    ProductCode: '$productCode'`n" } else { '' }
@"
$header
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.installer.$manifestVersion.schema.json
PackageIdentifier: $id
PackageVersion: $Version
MinimumOSVersion: 10.0.17763.0
InstallerType: wix
Scope: user
InstallModes:
  - interactive
  - silent
UpgradeBehavior: install
Installers:
  - Architecture: x64
    InstallerUrl: $InstallerUrl
    InstallerSha256: $sha
$productCodeLine    ElevationRequirement: elevationProhibited
ManifestType: installer
ManifestVersion: $manifestVersion
"@ | Set-Content -Encoding utf8NoBOM (Join-Path $dir "$id.installer.yaml")

$notes = if ($ReleaseNotesUrl) { "ReleaseNotesUrl: $ReleaseNotesUrl`n" } else { '' }
@"
$header
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.defaultLocale.$manifestVersion.schema.json
PackageIdentifier: $id
PackageVersion: $Version
PackageLocale: en-US
Publisher: paperless-windows-agent contributors
PublisherUrl: https://github.com/lauff/paperless-windows-agent
PackageName: Paperless Agent
PackageUrl: https://github.com/lauff/paperless-windows-agent
License: GPL-3.0-or-later
LicenseUrl: https://github.com/lauff/paperless-windows-agent/blob/main/LICENSE
ShortDescription: Makes folders on this PC available to a Paperless server without copying or changing the files.
Tags:
  - paperless
  - documents
${notes}ManifestType: defaultLocale
ManifestVersion: $manifestVersion
"@ | Set-Content -Encoding utf8NoBOM (Join-Path $dir "$id.locale.en-US.yaml")

Write-Host "winget manifests written to $dir (SHA-256 $sha, ProductCode $productCode)"
