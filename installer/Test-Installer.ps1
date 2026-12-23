<#
.SYNOPSIS
  Installs, reinstalls and removes the MSI, checking what each does. Needs an elevated session on a machine without
  Makerland Manager; CI runs it on a throwaway runner.
#>
param(
    [Parameter(Mandatory)] [string] $Msi,
    # What mm --version should print.
    [Parameter(Mandatory)] [string] $ExpectedVersion,
    [Parameter(Mandatory)] [string] $LogDirectory
)

$ErrorActionPreference = 'Stop'
$folder = Join-Path $env:ProgramFiles 'Makerland Manager'
$shortcut = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Makerland Manager.lnk'
$Msi = (Resolve-Path $Msi).Path
New-Item -ItemType Directory -Force $LogDirectory | Out-Null
$LogDirectory = (Resolve-Path $LogDirectory).Path
if (Test-Path $folder) { throw "$folder already exists." }

function Check([bool] $condition, [string] $what) {
    if (-not $condition) { throw "FAILED: $what" }
    Write-Host "ok: $what"
}

function Invoke-Msi([string] $operation, [string] $log) {
    $p = Start-Process msiexec -ArgumentList "$operation `"$Msi`" /qn /norestart /l*v `"$(Join-Path $LogDirectory "$log.log")`"" -Wait -PassThru
    Check ($p.ExitCode -eq 0) "msiexec $operation exits 0 (got $($p.ExitCode))"
}

function Get-PathEntries {
    @([Environment]::GetEnvironmentVariable('PATH', 'Machine') -split ';' | Where-Object { $_.TrimEnd('\') -eq $folder }).Count
}

foreach ($pass in 'install', 'reinstall') {
    Invoke-Msi '/i' $pass
    $version = & "$folder\mm.exe" --version
    Check ($version -eq $ExpectedVersion) "mm --version is $ExpectedVersion (got $version)"
    Check ((Get-Item "$folder\Makerland Manager.exe").VersionInfo.ProductVersion -eq $ExpectedVersion) 'the app has the same version'
    Check ((Get-PathEntries) -eq 1) 'the folder is on the machine PATH once'
    Check (Test-Path $shortcut) 'the Start menu has a shortcut'
    Check (Test-Path "$folder\licenses\LICENSE.txt") 'the licenses are installed'
}

# With no hosts set, mm gets as far as saying so: .NET, its libraries and the settings code all load.
$env:MM_SETTINGS = Join-Path $LogDirectory 'none.json'
$said = & "$folder\mm.exe" vm list 2>&1 | Out-String
Check ($said -match 'host') "mm runs (said: $($said.Trim()))"

# The app stays up, so it could draw its window. Its log says why not.
$app = Start-Process "$folder\Makerland Manager.exe" -PassThru
Start-Sleep -Seconds 15
$running = -not $app.HasExited
if ($running) { $app.Kill(); $app.WaitForExit() }
Copy-Item "$env:LOCALAPPDATA\Makerland Manager\Logs\*" $LogDirectory -ErrorAction SilentlyContinue
Check $running 'the app starts and stays running'

Invoke-Msi '/x' 'uninstall'
Check (-not (Test-Path $folder)) 'uninstalling removes the folder'
Check ((Get-PathEntries) -eq 0) 'uninstalling takes it off the PATH'
Check (-not (Test-Path $shortcut)) 'uninstalling removes the shortcut'

# mm's own exit code, from running it without settings, would otherwise be this script's.
exit 0
