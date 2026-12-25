<#
.SYNOPSIS
Tries Runner on this computer with Docker. Asks for the database, starts everything and shows the link.
.EXAMPLE
.\runner.ps1
.EXAMPLE
.\runner.ps1 -Database mssql -Port 8090
.EXAMPLE
.\runner.ps1 stop      (also: status, logs, remove)
#>
[CmdletBinding()]
param(
    [ValidateSet('start', 'stop', 'status', 'logs', 'remove')][string]$Command = 'start',
    [string]$Database,
    [ValidateRange(0, 65535)][int]$Port = 0
)
# ASCII only: Windows PowerShell 5.1 reads files without a byte order mark in the local code page.
Set-StrictMode -Version 2.0
# Docker writes its progress to the error stream; exit codes decide here.
$ErrorActionPreference = 'Continue'
Set-Location -LiteralPath $PSScriptRoot
$settings = Join-Path $PSScriptRoot 'data/docker/runner.settings'

function Stop-WithError([string]$Text) { Write-Host ''; Write-Host "Error: $Text" -ForegroundColor Red; exit 1 }
function Read-Setting([string]$Name) {
    if (Test-Path -LiteralPath $settings) {
        foreach ($line in [IO.File]::ReadAllLines($settings)) { if ($line.StartsWith("$Name=")) { return $line.Substring($Name.Length + 1) } }
    }
    return ''
}
function Save-Setting([string]$Name, [string]$Value) {
    $lines = @()
    if (Test-Path -LiteralPath $settings) { $lines = @([IO.File]::ReadAllLines($settings) | Where-Object { -not $_.StartsWith("$Name=") }) }
    # No byte order mark: Docker would read it as part of the first name.
    [IO.File]::WriteAllText($settings, ((@($lines) + "$Name=$Value") -join "`n") + "`n", (New-Object Text.UTF8Encoding($false)))
}
function New-Secret {
    $bytes = New-Object byte[] 24
    $generator = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $generator.GetBytes($bytes) } finally { $generator.Dispose() }
    return (($bytes | ForEach-Object { $_.ToString('x2') }) -join '')
}
function Get-DatabaseName([string]$Text) {
    switch ($Text.Trim().ToLowerInvariant()) {
        { $_ -in '1', 'postgres', 'postgresql', 'psql' } { return 'postgres' }
        { $_ -in '2', 'mssql', 'sqlserver', 'sql server' } { return 'mssql' }
        { $_ -in '3', 'sqlite' } { return 'sqlite' }
    }
    return ''
}
function Get-ComposeArguments([string]$Name) {
    $list = @('compose', '-p', 'runner-local', '--env-file', $settings, '-f', 'compose.yaml')
    # compose.yaml asks for this password even when its database is replaced.
    $env:POSTGRES_PASSWORD = if ($Name -eq 'postgres') { Read-Setting 'POSTGRES_PASSWORD' } else { 'unused' }
    if ($Name -ne 'postgres') { $list += @('-f', "compose.$Name.yaml") }
    return $list + @('-f', 'compose.local.yaml')
}
function Test-PortInUse([int]$Number) {
    $client = New-Object Net.Sockets.TcpClient
    try { $client.Connect('127.0.0.1', $Number); return $true } catch { return $false } finally { $client.Close() }
}

if (-not (Get-Command docker -ErrorAction SilentlyContinue)) { Stop-WithError 'Docker is not installed. Install Docker Desktop: https://docs.docker.com/get-docker/' }
docker info *> $null
if ($LASTEXITCODE -ne 0) { Stop-WithError 'Docker is not running, or this account may not use it. Start Docker Desktop and try again.' }
docker compose version *> $null
if ($LASTEXITCODE -ne 0) { Stop-WithError 'Docker Compose is missing. Update Docker Desktop.' }

$last = Read-Setting 'RUNNER_DATABASE'
if ($Command -ne 'start') {
    if (-not $last) { Stop-WithError 'Runner is not installed here. Start with .\runner.ps1' }
    $compose = Get-ComposeArguments $last
    switch ($Command) {
        'stop' { docker @compose stop; if ($LASTEXITCODE -eq 0) { Write-Host 'Stopped. The data is kept; .\runner.ps1 starts it again.' } }
        'status' { docker @compose ps }
        'logs' { docker @compose logs -f --tail 200 runner }
        'remove' {
            $answer = Read-Host 'This deletes Runner, its databases and all jobs on this computer. Type "delete" to go on'
            if ($answer -cne 'delete') { Stop-WithError 'Nothing was deleted.' }
            docker @compose down --remove-orphans
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
            foreach ($volume in 'postgres', 'mssql', 'keys', 'files') { docker volume rm "runner-local_$volume" *> $null }
            Remove-Item -LiteralPath $settings
            Write-Host 'Deleted. Your programs in data/docker/apps are still there.'
            exit 0
        }
    }
    exit $LASTEXITCODE
}

# ---- Database ----
$chosen = ''
if ($Database) {
    $chosen = Get-DatabaseName $Database
    if (-not $chosen) { Stop-WithError "Unknown database: $Database. Use postgres, mssql or sqlite." }
}
$default = if ($last) { $last } else { 'postgres' }
while (-not $chosen) {
    Write-Host ''
    Write-Host 'Where should Runner keep its data?'
    Write-Host '  1) PostgreSQL'
    Write-Host '  2) SQL Server (Developer edition, for tests; needs about 2 GB of memory)'
    Write-Host '  3) SQLite (a single file, no database server)'
    $answer = Read-Host "Choose 1, 2 or 3 [$default]"
    if (-not $answer) { $answer = $default }
    $chosen = Get-DatabaseName $answer
    if (-not $chosen) { Write-Host 'Please type 1, 2 or 3.' }
}

# ---- Settings: made once, kept in a file only this account reads ----
$null = New-Item -ItemType Directory -Force -Path (Join-Path $PSScriptRoot 'data/docker/apps')
if (-not (Test-Path -LiteralPath $settings)) {
    [IO.File]::WriteAllText($settings, '')
    if ($env:OS -eq 'Windows_NT') { icacls $settings /inheritance:r /grant:r "${env:USERDOMAIN}\${env:USERNAME}:F" *> $null } else { chmod 600 $settings }
    if ($LASTEXITCODE -ne 0) { Remove-Item -LiteralPath $settings; Stop-WithError 'The file for the passwords could not be protected.' }
}
$secret = switch ($chosen) { 'mssql' { 'MSSQL_SA_PASSWORD' } 'postgres' { 'POSTGRES_PASSWORD' } default { '' } }
if ($secret -and -not (Read-Setting $secret)) {
    # The password is part of the stored database, so a new one would not open it.
    docker volume inspect "runner-local_$chosen" *> $null
    if ($LASTEXITCODE -eq 0) { Stop-WithError "There is a database of an earlier installation, but its password in $settings is gone. If you do not need the data: docker compose -p runner-local down, then docker volume rm runner-local_$chosen" }
    Save-Setting $secret "$(New-Secret)Aa1"
}
if (-not (Read-Setting 'RUNNER_API_KEY')) { Save-Setting 'RUNNER_API_KEY' (New-Secret) }
$known = Read-Setting 'RUNNER_PORT'
if ($Port) {
    if ("$Port" -ne $known -and (Test-PortInUse $Port)) { Stop-WithError "Port $Port is already in use." }
    Save-Setting 'RUNNER_PORT' "$Port"
} elseif ($known) { $Port = [int]$known }
else {
    $Port = 8080
    while (Test-PortInUse $Port) { $Port++; if ($Port -ge 8100) { Stop-WithError 'No free port between 8080 and 8099. Choose one with -Port.' } }
    Save-Setting 'RUNNER_PORT' "$Port"
}

$compose = Get-ComposeArguments $chosen
docker @compose config -q
if ($LASTEXITCODE -ne 0) { Stop-WithError 'Docker Compose could not read the files. Version 2.24.4 or later is needed.' }

# ---- Start ----
Write-Host ''
Write-Host 'Building Runner. The first time takes some minutes.'
docker @compose build runner
if ($LASTEXITCODE -ne 0) { Stop-WithError 'The build failed. It needs access to mcr.microsoft.com and api.nuget.org.' }
if ($last -and $last -ne $chosen) {
    Write-Host 'Stopping the installation with the other database. Its data is kept.'
    $other = Get-ComposeArguments $last
    docker @other stop
    $compose = Get-ComposeArguments $chosen
}
if ($secret) {
    Write-Host 'Starting the database.'
    docker @compose up -d --wait $chosen
    if ($LASTEXITCODE -ne 0) { docker @compose logs --tail 30 $chosen; Stop-WithError 'The database did not start.' }
}
Save-Setting 'RUNNER_DATABASE' $chosen
# The tables may only be changed while no Runner works with them.
docker @compose stop runner *> $null
Write-Host 'Preparing the tables.'
docker @compose run --rm -T initialize --initialize | Out-Null
if ($LASTEXITCODE -ne 0) { Stop-WithError 'The tables could not be created.' }
docker @compose run --rm -T initialize --upgrade-platform | Out-Null
if ($LASTEXITCODE -ne 0) { Stop-WithError 'The tables could not be updated.' }
Write-Host 'Starting Runner.'
docker @compose up -d --remove-orphans
if ($LASTEXITCODE -ne 0) { Stop-WithError "Runner could not be started. If port $Port is in use, choose another one with -Port." }
$ready = $false
for ($i = 0; $i -lt 60 -and -not $ready; $i++) {
    try { $ready = (Invoke-WebRequest -UseBasicParsing -TimeoutSec 5 -Uri "http://127.0.0.1:$Port/health/ready").StatusCode -eq 200 } catch { Start-Sleep -Seconds 2 }
}
if (-not $ready) { docker @compose logs --tail 40 runner; Stop-WithError 'Runner did not become ready.' }

Write-Host ''
Write-Host 'Runner is ready.' -ForegroundColor Green
Write-Host ''
Write-Host "  Open:          http://localhost:$Port"
Write-Host "  Operator key:  $(Read-Setting 'RUNNER_API_KEY')"
Write-Host ''
Write-Host '  Programs to run: put Linux programs into data/docker/apps; Runner sees them under /apps.'
Write-Host '  Databases on this computer: use host.docker.internal as the server name.'
Write-Host '  Stop: .\runner.ps1 stop     Log: .\runner.ps1 logs     Delete: .\runner.ps1 remove'
exit 0
