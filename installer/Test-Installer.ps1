<#
.SYNOPSIS
  Installs, upgrades and removes the per-user MSI and checks every step (CI smoke test).
.DESCRIPTION
  Uses two builds of the same payload with different versions. Must run as a normal
  interactive user session (GitHub's windows-latest runner is fine). Leaves the machine as
  it found it, except for logs in -LogDirectory.
#>
param(
    [Parameter(Mandatory)] [string] $OldMsi,
    [Parameter(Mandatory)] [string] $OldVersion,
    [Parameter(Mandatory)] [string] $NewMsi,
    [Parameter(Mandatory)] [string] $NewVersion,
    [string] $LogDirectory = "installer-logs"
)

$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force -Path $LogDirectory | Out-Null
# msiexec needs absolute paths (relative ones fail with 1619).
$OldMsi = (Resolve-Path $OldMsi).Path
$NewMsi = (Resolve-Path $NewMsi).Path
$LogDirectory = (Resolve-Path $LogDirectory).Path
$installDir = Join-Path $env:LOCALAPPDATA 'Programs\Paperless Agent'
$exe = Join-Path $installDir 'PaperlessAgent.exe'
$dataDir = Join-Path $env:LOCALAPPDATA 'PaperlessAgent'
$shortcut = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\Paperless Agent.lnk'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$step = 0

function Invoke-Msi([string] $arguments, [string] $name) {
    $script:step++
    $log = Join-Path $LogDirectory ("{0:00}-{1}.log" -f $script:step, $name)
    Write-Host "msiexec $arguments"
    $p = Start-Process msiexec.exe -ArgumentList "$arguments /qn /norestart /l*v `"$log`"" -Wait -PassThru
    if ($p.ExitCode -ne 0) { throw "msiexec $name failed with exit code $($p.ExitCode); see $log" }
}

function Save-AgentLogs {
    # The agent's own log shows how far it got with an exit request.
    $logs = Join-Path $dataDir 'logs'
    if (Test-Path $logs) {
        Copy-Item -Path (Join-Path $logs '*') -Destination $LogDirectory -ErrorAction SilentlyContinue
        Get-ChildItem $logs -File | ForEach-Object { Write-Host "--- $($_.Name)"; Get-Content $_.FullName -Tail 60 }
    }
    Get-Process -Name PaperlessAgent -ErrorAction SilentlyContinue |
        ForEach-Object { Write-Host "still running: pid $($_.Id), $($_.Threads.Count) threads, responding=$($_.Responding)" }
}

function Assert([bool] $condition, [string] $message) {
    if (-not $condition) { Save-AgentLogs; throw "FAILED: $message" }
    Write-Host "ok - $message"
}

# Installed products of this upgrade code, as Windows Installer reports them (per-user MSIs do
# not appear under HKCU\...\Uninstall, so ask the installer itself).
$upgradeCode = '{AC95668D-C472-4F6D-AD8C-62867F42E22A}'
function Get-ArpEntries {
    $wi = New-Object -ComObject WindowsInstaller.Installer
    $type = $wi.GetType()
    $codes = $type.InvokeMember('RelatedProducts', 'GetProperty', $null, $wi, @($upgradeCode))
    foreach ($code in $codes) {
        [pscustomobject]@{
            ProductCode    = $code
            DisplayVersion = $type.InvokeMember('ProductInfo', 'GetProperty', $null, $wi, @($code, 'VersionString'))
        }
    }
}

function Get-AgentProcesses {
    @(Get-Process -Name PaperlessAgent -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe })
}

function Wait-Until([scriptblock] $condition, [string] $message, [int] $seconds = 30) {
    $until = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $until) {
        if (& $condition) { Write-Host "ok - $message"; return }
        Start-Sleep -Milliseconds 250
    }
    throw "FAILED (timeout): $message"
}

$dataExisted = Test-Path $dataDir

# 1. Fresh install. The MSI never starts the agent itself.
Invoke-Msi "/i `"$OldMsi`"" 'install-old'
Assert (Test-Path $exe) "program installed per user to $installDir"
Assert (Test-Path $shortcut) 'start menu entry created'
Assert ((Get-ItemProperty $runKey).PaperlessAgent -eq "`"$exe`" --background") 'autostart registered at logon'
$arp = @(Get-ArpEntries)
Assert ($arp.Count -eq 1 -and $arp[0].DisplayVersion -eq $OldVersion) "one installed product, version $OldVersion"
Assert ((Get-AgentProcesses).Count -eq 0) 'the installer does not start the agent'

# 2. Upgrade while the agent runs: it is asked to quit before files are replaced.
$old = Start-Process -FilePath $exe -ArgumentList '--background' -PassThru
Wait-Until { (Get-AgentProcesses).Count -eq 1 } 'agent running before the upgrade'
Invoke-Msi "/i `"$NewMsi`"" 'upgrade'
Assert ($old.HasExited) 'running agent quit for the upgrade'
$arp = @(Get-ArpEntries)
Assert ($arp.Count -eq 1 -and $arp[0].DisplayVersion -eq $NewVersion) "still one entry, now version $NewVersion"
Assert ((Get-Item $exe).VersionInfo.ProductVersion -like "$NewVersion*") 'program files replaced'
Assert (Test-Path $dataDir) 'agent data folder exists'

# 3. Uninstall while the agent runs: it quits; program, start menu entry and autostart are
#    gone, data stays.
$running = Start-Process -FilePath $exe -ArgumentList '--background' -PassThru
Wait-Until { (Get-AgentProcesses).Count -eq 1 } 'agent running before the uninstall'
Start-Sleep -Seconds 3 # let it finish starting; the exit request must work either way
Invoke-Msi "/x `"$NewMsi`"" 'uninstall'
Assert ($running.HasExited) 'agent quit for the uninstall'
Assert (-not (Test-Path $installDir)) 'program folder removed'
Assert (-not (Test-Path $shortcut)) 'start menu entry removed'
Assert ($null -eq (Get-ItemProperty $runKey -ErrorAction SilentlyContinue).PaperlessAgent) 'autostart removed'
Assert (@(Get-ArpEntries).Count -eq 0) 'installed product removed'
Assert (Test-Path $dataDir) 'settings and index kept by default'

# 4. Uninstall with REMOVEDATA=1 removes the data folder too.
Invoke-Msi "/i `"$NewMsi`"" 'reinstall'
Invoke-Msi "/x `"$NewMsi`" REMOVEDATA=1" 'uninstall-removedata'
Assert (-not (Test-Path $installDir)) 'program folder removed'
Assert (-not (Test-Path $dataDir)) 'REMOVEDATA=1 removes settings, index and logs'

if ($dataExisted) { Write-Warning "$dataDir existed before the test and was removed by step 4." }
Write-Host 'Installer test passed.'
