#requires -Version 7.6
<#
.SYNOPSIS
  Builds Bosun from this checkout and replaces the copy in publish\ with it.
.DESCRIPTION
  Order matters: it builds and checks hosts.toml first, while the current Bosun keeps running, so a
  failed build or a rejected hosts.toml changes nothing. Then it asks you to exit Bosun from the tray.
  It never stops Bosun itself: only a normal Exit unmounts the drives in order.

  It never changes hosts.toml. It keeps the old Bosun.exe as Bosun.exe.previous, and a copy of
  hosts.toml as hosts.toml.previous beside it, because an older build can refuse a file that a newer
  one has saved.
.PARAMETER CheckOnly
  Build and check hosts.toml, then stop. Nothing is installed.
.PARAMETER ConfigPath
  The hosts.toml to check. Defaults to the one Bosun reads.
#>
param(
    [switch]$CheckOnly,
    [string]$ConfigPath = (Join-Path $env:LOCALAPPDATA 'Bosun\hosts.toml')
)

$ErrorActionPreference = 'Stop'
$Repo = Split-Path $PSScriptRoot -Parent
$PublishDir = Join-Path $Repo 'publish'
$InstalledExe = Join-Path $PublishDir 'Bosun.exe'
$problems = [System.Collections.Generic.List[string]]::new()

function Write-Step($text) { Write-Host "`n== $text" -ForegroundColor Cyan }
function Write-Ok($text) { Write-Host "  OK    $text" -ForegroundColor Green }
function Write-Problem($text) {
    Write-Host "  CHECK $text" -ForegroundColor Yellow
    $problems.Add($text)
}

function Remove-Staging { if ($staging -and (Test-Path $staging)) { Remove-Item $staging -Recurse -Force -Confirm:$false } }

function Get-BosunProcess { @(Get-Process -Name 'Bosun' -ErrorAction SilentlyContinue) }

# Names only. Unlike Test-Path or Get-PSDrive this does not touch the drive, so it cannot hang on a dead one.
function Test-DriveLetter([string]$drive) { [Environment]::GetLogicalDrives() -contains "$($drive.Trim(':').ToUpperInvariant()):\" }

function Wait-Until([scriptblock]$condition, [int]$seconds) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while (-not (& $condition)) {
        if ((Get-Date) -ge $deadline) { return $false }
        Start-Sleep -Milliseconds 500
    }
    return $true
}

$identity = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if ($identity.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this in a normal PowerShell window, not as administrator: drives mounted by an elevated Bosun are not visible in Explorer.'
}

# --- 1. Build ----------------------------------------------------------------------------------
Write-Step 'Building (a few minutes; Bosun can keep running)'
Write-Host "  $(git -C $Repo log --oneline -1)"
if (git -C $Repo status --porcelain --untracked-files=no) { Write-Problem 'The checkout has uncommitted changes; they are part of this build.' }

$staging = Join-Path ([IO.Path]::GetTempPath()) "bosun-update-$(Get-Date -Format yyyyMMdd-HHmmss)"
$buildOutput = dotnet publish (Join-Path $Repo 'src\Bosun\Bosun.csproj') -c Release -o $staging 2>&1
if ($LASTEXITCODE -ne 0 -or -not (Test-Path "$staging\Bosun.exe")) {
    $buildOutput | Select-Object -Last 25 | Out-Host
    throw 'The build failed. Nothing was changed.'
}
Write-Ok 'Built.'

# --- 2. Check hosts.toml with the new build's own rules ------------------------------------------
# In a child process, because PowerShell keeps a loaded DLL locked until it exits.
Write-Step "Checking $ConfigPath"
$checker = {
    param($dllDir, $configPath)
    $ErrorActionPreference = 'Stop'
    [void][Reflection.Assembly]::LoadFrom((Join-Path $dllDir 'Bosun.dll'))
    $errors = @(); $drives = @()
    try {
        $config = [Bosun.Configuration.ConfigParser]::Parse([IO.File]::ReadAllText($configPath), 'hosts.toml')
        $errors = @([Bosun.Configuration.ConfigValidator]::Validate($config).Errors | ForEach-Object Message)
        $drives = @($config.Hosts.Values | Where-Object { "$($_.Mount.Mode)" -eq 'Persistent' } | ForEach-Object { $_.Mount.Drive })
    }
    catch { $errors = @($_.Exception.GetBaseException().Message) }
    ConvertTo-Json @{ errors = $errors; drives = $drives } -Compress
}
$dllDir = Join-Path $Repo 'src\Bosun\bin\Release\net10.0-windows\win-x64'
$answer = pwsh -NoProfile -NonInteractive -Command $checker -args $dllDir, $ConfigPath
if ($LASTEXITCODE -ne 0 -or -not $answer) { throw 'hosts.toml could not be checked. Nothing was changed.' }
$check = $answer | ConvertFrom-Json
if ($check.errors.Count -gt 0) {
    $check.errors | ForEach-Object { Write-Host "  - $_" -ForegroundColor Yellow }
    Remove-Staging
    throw 'The new build would not load this hosts.toml. Correct the lines above and run this again. Nothing was changed.'
}
Write-Ok "The new build accepts it. Drives that mount at start: $(if ($check.drives) { $check.drives -join ' ' } else { 'none' })"

if ($CheckOnly) { Remove-Staging; Write-Host "`nChecks only: nothing was installed."; return }

# --- 3. You exit Bosun -----------------------------------------------------------------------------
if (Get-BosunProcess) {
    Write-Step 'Your turn: close files on Bosun''s drives, maximize the Bosun window, then choose Exit from the tray icon'
    Write-Host '  Waiting up to 10 minutes. Press Ctrl+C to stop here; nothing has been changed.'
    if (-not (Wait-Until { -not (Get-BosunProcess) } 600)) { throw 'Bosun is still running. Nothing was changed.' }
    Write-Ok 'Bosun has exited.'
    foreach ($drive in $check.drives) {
        if (Wait-Until { -not (Test-DriveLetter $drive) } 15) { Write-Ok "$drive is gone." }
        else { Write-Problem "$drive is still there after Bosun exited." }
    }
}

# --- 4. Replace --------------------------------------------------------------------------------------
Write-Step 'Installing'
[void](New-Item -ItemType Directory $PublishDir -Force)
$ConfigCopy = "$ConfigPath.previous"
Copy-Item $ConfigPath $ConfigCopy -Force
if (Test-Path $InstalledExe) { Copy-Item $InstalledExe "$InstalledExe.previous" -Force }
Copy-Item "$staging\*" $PublishDir -Recurse -Force
Remove-Staging
Write-Ok "Installed. The old build is $InstalledExe.previous"

# --- 5. Start, twice ----------------------------------------------------------------------------------
Write-Step 'Starting Bosun, then starting it again a second later'
Start-Process $InstalledExe -WorkingDirectory $PublishDir
Start-Sleep -Seconds 1
Start-Process $InstalledExe -WorkingDirectory $PublishDir
Start-Sleep -Seconds 5
[void](Wait-Until { (Get-BosunProcess).Count -le 1 } 25)
$count = (Get-BosunProcess).Count
if ($count -eq 1) { Write-Ok 'One Bosun is running.' } else { Write-Problem "$count copies of Bosun are running; expected 1." }

# --- 6. Drives ------------------------------------------------------------------------------------------
if ($check.drives) {
    Write-Step 'Waiting up to 2 minutes for each drive'
    foreach ($drive in $check.drives) {
        if (-not (Wait-Until { Test-DriveLetter $drive } 120)) { Write-Problem "$drive did not come back."; continue }

        # Listed in a child process: a drive that does not answer must not hang this window.
        $listing = Start-Process pwsh -PassThru -WindowStyle Hidden -ArgumentList '-NoProfile', '-NonInteractive', '-Command',
            "try { [void][IO.Directory]::GetFileSystemEntries('$drive\'); exit 0 } catch { exit 1 }"
        [void]$listing.Handle   # without this, ExitCode can be empty after the process ends
        if (-not $listing.WaitForExit(30000)) { $listing.Kill(); Write-Problem "$drive is there but did not answer within 30 seconds." }
        elseif ($listing.ExitCode -ne 0) { Write-Problem "$drive is there but could not be listed." }
        else { Write-Ok "$drive is back and answers." }
    }
}

# --- 7. What is left --------------------------------------------------------------------------------------
Write-Step 'Result'
if ($problems.Count -eq 0) { Write-Ok 'Everything this script can check is as expected.' }
else { $problems | ForEach-Object { Write-Host "  CHECK $_" -ForegroundColor Yellow } }
Write-Host "  To go back: exit Bosun, delete $InstalledExe, and rename Bosun.exe.previous to Bosun.exe."
Write-Host "  If the old build then refuses hosts.toml, copy $ConfigCopy over it (changes made since are lost)."
