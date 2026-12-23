#ps1
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$logPath = Join-Path $env:SystemRoot 'Temp\mm-provision.log'

$timeZone = '%%TIMEZONE_B64%%'
$domain = '%%DOMAIN_B64%%'
$domainUser = '%%DOMAIN_USER_B64%%'
$domainPassword = '%%DOMAIN_PASSWORD_B64%%'
$domainOu = '%%DOMAIN_OU_B64%%'
$userScript = '%%USER_SCRIPT_B64%%'
$userScriptExtension = '%%USER_SCRIPT_EXTENSION%%'
$userScriptTimeoutMinutes = %%USER_SCRIPT_TIMEOUT_MINUTES%%
$endpoint = '%%ENDPOINT%%'

$script:failed = $false
$script:restart = $false

function Write-Log([string]$Message) {
    try { Add-Content -Path $logPath -Value ('{0:u} {1}' -f (Get-Date), $Message) } catch { }
}

function Get-Text([string]$Base64) {
    if (-not $Base64) { return '' }
    return [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($Base64))
}

# Runs a step; a failure is logged and remembered, never thrown.
function Invoke-Step([string]$Name, [scriptblock]$Body) {
    try {
        & $Body | Out-Null
        Write-Log "${Name}: ok"
    }
    catch {
        $script:failed = $true
        Write-Log ('{0}: FAILED: {1}' -f $Name, $_.Exception.Message)
    }
}

function Send-Result([string]$Result) {
    for ($attempt = 1; $attempt -le 12; $attempt++) {
        try {
            Invoke-RestMethod -Method Post -Uri "$endpoint/proof/v1/provisioning/$Result" -UseBasicParsing -TimeoutSec 30 | Out-Null
            return $true
        }
        catch {
            Write-Log "report attempt ${attempt} failed: $($_.Exception.Message)"
            Start-Sleep -Seconds 5
        }
    }
    return $false
}

Write-Log 'provisioning started'

if ($timeZone) {
    Invoke-Step 'time zone' {
        & tzutil.exe /s (Get-Text $timeZone)
        if ($LASTEXITCODE -ne 0) { throw "tzutil exited with code $LASTEXITCODE" }
    }
}

if ($domain) {
    Invoke-Step 'domain join' {
        $name = Get-Text $domain
        $user = Get-Text $domainUser
        if ($user -notmatch '[\\@]') { $user = "$name\$user" }
        $credential = New-Object System.Management.Automation.PSCredential($user, (ConvertTo-SecureString (Get-Text $domainPassword) -AsPlainText -Force))
        $join = @{ DomainName = $name; Credential = $credential; Force = $true }
        if ($domainOu) { $join.OUPath = Get-Text $domainOu }

        # The network and DNS may still be coming up when Cloudbase-Init starts this.
        $attempts = 10
        for ($attempt = 1; $attempt -le $attempts; $attempt++) {
            try {
                Add-Computer @join -ErrorAction Stop
                break
            }
            catch {
                if ($attempt -eq $attempts) { throw }
                Write-Log "domain join attempt ${attempt} failed: $($_.Exception.Message)"
                Start-Sleep -Seconds 15
            }
        }

        # Joining takes effect at the next start.
        $script:restart = $true
    }
}

if ($userScript) {
    Invoke-Step 'init script' {
        $dir = Join-Path $env:SystemRoot 'Temp\mm-userscript'
        New-Item -ItemType Directory -Force -Path $dir | Out-Null
        $file = Join-Path $dir ('userscript' + $userScriptExtension)
        [IO.File]::WriteAllBytes($file, [Convert]::FromBase64String($userScript))
        try {
            if ($userScriptExtension -eq '.ps1') {
                $exe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
                $argumentList = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', $file)
            }
            else {
                $exe = Join-Path $env:SystemRoot 'System32\cmd.exe'
                $argumentList = @('/c', $file)
            }

            # A separate process: whatever the script does to itself, this script carries on.
            $process = Start-Process -FilePath $exe -ArgumentList $argumentList -PassThru -WindowStyle Hidden `
                -RedirectStandardOutput (Join-Path $dir 'stdout.txt') -RedirectStandardError (Join-Path $dir 'stderr.txt')
            $null = $process.Handle
            if (-not $process.WaitForExit($userScriptTimeoutMinutes * 60 * 1000)) {
                & taskkill.exe /PID $process.Id /T /F | Out-Null
                throw "it did not finish within $userScriptTimeoutMinutes minutes and was stopped"
            }
            if ($process.ExitCode -ne 0) { throw "it exited with code $($process.ExitCode)" }
        }
        finally {
            Remove-Item -Path $file -Force -ErrorAction SilentlyContinue
        }
    }
}

$result = if ($script:failed) { 'failed' } else { 'complete' }
$reported = Send-Result $result
Write-Log "reported ${result}: ${reported}"

# Cloudbase-Init reads the exit code: 1001 reboots and counts this script as done, so it never runs twice.
if ($script:restart) { exit 1001 }
exit 0
