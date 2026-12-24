<#
.SYNOPSIS
  Installs, updates and controls Runner on this server.
.DESCRIPTION
  Install             Asks a few questions, installs Runner and starts it. Runner then starts with the computer.
  Update              Installs another version: waits for running jobs, stops, updates the database and starts. Goes back to the old version if the new one does not start.
  Rollback            Goes back to the version before the last update. The database is not changed.
  Configure           Changes the settings, asked one by one or with -Set, and restarts.
  Status              Shows version, state and running jobs.
  Stop, Start         Stop waits for running jobs first.
  UpdateApplication   Replaces the files of an application that Runner starts, once it is not running.
  Uninstall           Stops Runner and removes it from startup. Data and settings stay.

  Nothing is stopped while jobs are running: after -DrainMinutes the command fails and Runner goes on. -Force cancels the jobs instead.
.PARAMETER InstallPath
  Folder of the installation. The default is C:\Runner. A copy of this script is placed there.
.PARAMETER Package
  Zip file or folder made by package.ps1. The default is the package this script lies in. For UpdateApplication: zip file or folder with the application.
.PARAMETER Set
  For Install and Configure: settings as Name=Value, for example -Set 'Scripting__Enabled=true','Runner__Concurrency=8'. An empty value removes the setting.
.PARAMETER Unattended
  Asks nothing. Secrets come from the environment variables RUNNER_CONNECTION_STRING and RUNNER_API_KEY, never from parameters.
.PARAMETER Account
  Windows account Runner and the programs it starts run as. The default is NETWORK SERVICE. Use -Credential for an account with a password.
.EXAMPLE
  ./setup.ps1 Install
.EXAMPLE
  ./setup.ps1 Update -Package .\runner-1.4.0.zip -Unattended -DrainMinutes 60
.EXAMPLE
  ./setup.ps1 UpdateApplication -Name DailyReport -Package .\DailyReport.zip -Folder C:\Apps\DailyReport -Keep appsettings.Production.json
#>
param(
  [Parameter(Position = 0)][ValidateSet('Install', 'Update', 'Rollback', 'Configure', 'Status', 'Stop', 'Start', 'UpdateApplication', 'Uninstall')][string]$Command = 'Install',
  [string]$InstallPath, [string]$Package, [string[]]$Set = @(), [switch]$Unattended,
  [ValidateRange(0, 1380)][int]$DrainMinutes = 30, [switch]$Force,
  [string]$Url, [string]$CertificateSubject, [ValidateSet('', 'Sqlite', 'Mssql', 'Postgres')][string]$Database = '',
  [string]$Account = 'NT AUTHORITY\NETWORK SERVICE', [pscredential]$Credential, [ValidateSet('Task', 'Process')][string]$Mode = 'Task',
  [string]$Name, [string]$Folder, [string[]]$Keep = @()
)
$ErrorActionPreference = 'Stop'
# Started from PowerShell 7, Windows PowerShell inherits a module path with modules it cannot load.
if ($PSVersionTable.PSVersion.Major -lt 6) { $env:PSModulePath = (Join-Path $PSHOME 'Modules') + ';' + [Environment]::GetEnvironmentVariable('PSModulePath', 'Machine') }
foreach ($module in 'Common', 'Settings', 'Releases', 'Host', 'Api', 'Applications') { Import-Module (Join-Path (Join-Path $PSScriptRoot 'modules') "$module.psm1") -Force -DisableNameChecking }

$installed = Test-Path -LiteralPath (Join-Path $PSScriptRoot 'settings.json')
if (-not $InstallPath) { $InstallPath = if ($installed) { $PSScriptRoot } elseif (Test-Windows) { 'C:\Runner' } else { '/opt/runner' } }
$root = [IO.Path]::GetFullPath($InstallPath).TrimEnd('\', '/')
if (-not (Test-Windows)) { $Mode = 'Process' }
$drainSeconds = $DrainMinutes * 60
if ($DrainMinutes -eq 0) { $drainSeconds = 5 }

function Get-InstalledSettings {
  $found = Read-Settings $root
  if ($found.Count -eq 0) { throw "Runner is not installed in $root. Run: setup.ps1 Install" }
  $found
}
function Set-Extra($settings) {
  foreach ($pair in $Set) {
    if ($pair -notmatch '^([A-Za-z][A-Za-z0-9_.-]*)=(.*)$') { throw "Write settings as Name=Value: $pair" }
    if ($Matches[2]) { $settings[$Matches[1]] = $Matches[2] } else { $settings.Remove($Matches[1]) }
  }
}
function Get-Account { $file = Join-Path $root 'account.txt'; if (Test-Path -LiteralPath $file) { [IO.File]::ReadAllText($file).Trim() } else { '' } }
function Copy-Setup {
  if ($PSScriptRoot -eq $root) { return }
  foreach ($file in 'setup.ps1', 'run.ps1') { Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $root -Force }
  $modules = Join-Path $root 'modules'; [IO.Directory]::CreateDirectory($modules) | Out-Null
  Copy-Item -Path (Join-Path (Join-Path $PSScriptRoot 'modules') '*.psm1') -Destination $modules -Force
}
function Get-Package {
  if ($Package) { return $Package }
  if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'app')) { return $PSScriptRoot }
  throw 'Which version? Give the zip file with -Package, or start the setup.ps1 of the unpacked package. Create one with deploy/package.ps1.'
}

function Install-Runner {
  if ((Read-Settings $root).Count -gt 0) { throw "Runner is already installed in $root. Use Update or Configure." }
  $source = Get-Package
  if ($PSScriptRoot -eq $root) { throw "Unpack the package into another folder than $root, for example a temporary one." }
  # The rights of the folder are replaced, so it must be Runner's own. Parts of an interrupted installation may be there.
  $foreign = @(Get-ChildItem -LiteralPath $root -Force | Where-Object { $_.Name -notin 'setup.lock', 'data', 'logs', 'releases', 'backup', 'modules', 'setup.ps1', 'run.ps1', 'account.txt', 'dotnet.txt', 'current.txt', 'previous.txt' })
  if ($foreign.Count) { throw "$root contains other files ($($foreign[0].Name)). Choose an empty or new folder." }
  $settings = [ordered]@{}
  if ($env:RUNNER_API_KEY) { $settings['Security__ApiKey'] = $env:RUNNER_API_KEY }
  if ($Url) { Set-Address $settings $Url $CertificateSubject }
  if ($Database) { Set-Database $settings $Database $env:RUNNER_CONNECTION_STRING $root }
  if (-not $Unattended) { Read-SettingsFromScreen $settings $root }
  Complete-Settings $settings $root; Set-Extra $settings
  $user = if ($Mode -eq 'Process') { '' } elseif ($Credential) { $Credential.UserName } else { $Account }

  Write-Step "Copying files to $root"
  [IO.Directory]::CreateDirectory($root) | Out-Null
  # Programs and settings: readable for Runner's account, changeable only by administrators. Runner writes to data and logs.
  Protect-Path $root $user 'ReadAndExecute'
  foreach ($sub in 'data', 'logs') { $path = Join-Path $root $sub; [IO.Directory]::CreateDirectory($path) | Out-Null; Protect-Path $path $user 'Modify' }
  $release = Add-Release $root $source
  Assert-Runtime (Get-ReleasePath $root $release)
  Copy-Setup
  [IO.File]::WriteAllText((Join-Path $root 'account.txt'), $user)

  Write-Step 'Preparing the database'
  Update-Database $root $release $settings
  Set-CurrentRelease $root $release
  Save-Settings $root $settings $user

  Write-Step 'Starting'
  if ($Mode -eq 'Task') { Register-HostTask $root $Account $Credential }
  Start-RunnerSafely $root $settings
  Write-Host ''
  Write-Host "Runner $release is running: $($settings['ASPNETCORE_URLS'])"
  Write-Host "The operator key for signing in is the value of Security__ApiKey in $(Get-SettingsPath $root)"
}

function Switch-Release($settings, [string]$release, [bool]$database) {
  $previous = Get-CurrentRelease $root; $earlier = Get-PreviousRelease $root
  Stop-RunnerSafely $root $settings $drainSeconds $Force
  try {
    if ($database) { Write-Step 'Updating the database'; Backup-Database $root $settings; Update-Database $root $release $settings }
    Set-CurrentRelease $root $release
    Write-Step "Starting $release"; Start-RunnerSafely $root $settings
  } catch {
    $problem = $_
    Write-Warning "Version $release did not start: $problem"
    Write-Step "Going back to $previous"
    Stop-RunnerHost $root
    Reset-CurrentRelease $root $previous $earlier
    Start-RunnerSafely $root $settings
    throw "The update failed and version $previous runs again. $problem"
  }
}

function Update-Runner {
  $settings = Get-InstalledSettings
  Write-Step 'Copying the new version'
  $release = Add-Release $root (Get-Package)
  Assert-Runtime (Get-ReleasePath $root $release)
  Switch-Release $settings $release $true
  Copy-Setup
  Remove-OldReleases $root
  Write-Host "Updated to $release."
}

function Restore-Runner {
  $settings = Get-InstalledSettings; $release = Get-PreviousRelease $root
  if (-not $release -or -not (Test-Path -LiteralPath (Get-ReleasePath $root $release))) { throw 'There is no earlier version to go back to.' }
  Switch-Release $settings $release $false
  Write-Host "Back on $release. The database was not changed."
}

function Edit-Runner {
  $settings = Get-InstalledSettings; $before = Read-Settings $root
  if ($Url) { Set-Address $settings $Url $CertificateSubject }
  if ($Database) { Set-Database $settings $Database $env:RUNNER_CONNECTION_STRING $root }
  if (-not $Unattended -and -not $Set.Count -and -not $Url -and -not $Database) { Read-SettingsFromScreen $settings $root }
  Set-Extra $settings; Complete-Settings $settings $root
  if ($settings['Storage__ConnectionString'] -ne $before['Storage__ConnectionString']) { Write-Step 'Preparing the database'; Update-Database $root (Get-CurrentRelease $root) $settings }
  Stop-RunnerSafely $root $before $drainSeconds $Force
  Save-Settings $root $settings (Get-Account)
  try { Start-RunnerSafely $root $settings }
  catch {
    $problem = $_
    Write-Warning "Runner does not start with the new settings: $problem"
    Stop-RunnerHost $root; Save-Settings $root $before (Get-Account); Start-RunnerSafely $root $before
    throw "The settings were not changed. $problem"
  }
}

function Show-Runner {
  $settings = Get-InstalledSettings; $processes = @(Get-HostProcess $root)
  Write-Host "Folder    $root"
  Write-Host "Version   $(Get-CurrentRelease $root)"
  Write-Host "Address   $($settings['ASPNETCORE_URLS'])"
  Write-Host "Database  $($settings['Storage__Provider'])"
  if ($processes.Count -eq 0) { Write-Host 'State     stopped'; return }
  if (-not (Test-Ready $settings)) { Write-Host 'State     running, but it does not answer'; return }
  $node = Get-RunnerNode $settings
  Write-Host "State     $(if ($node) { $node.state } else { 'running, no worker' })"
  if ($node) { foreach ($job in Get-NodeJobs $settings $node.id) { Write-Host "Job       $($job.type) $($job.id)" } }
}

function Uninstall-Runner {
  $settings = Get-InstalledSettings
  Stop-RunnerSafely $root $settings $drainSeconds $Force
  $task = Get-HostTask $root; if ($task) { $task | Unregister-ScheduledTask -Confirm:$false }
  Write-Host "Runner is removed from startup. $root still holds the program, settings, logs and data; delete the folder yourself if you do not need them."
}

try {
  if ($Command -ne 'Status') { Assert-Administrator }
  if ($Command -ne 'Install') { Get-InstalledSettings | Out-Null }
  if ($Command -eq 'Status') { Show-Runner }
  else {
    Invoke-Locked $root {
      switch ($Command) {
        'Install' { Install-Runner }
        'Update' { Update-Runner }
        'Rollback' { Restore-Runner }
        'Configure' { Edit-Runner }
        'Stop' { Stop-RunnerSafely $root (Get-InstalledSettings) $drainSeconds $Force }
        'Start' { $settings = Get-InstalledSettings; if (@(Get-HostProcess $root).Count -gt 0) { Write-Note 'Runner is already running.' } else { Start-RunnerSafely $root $settings } }
        'UpdateApplication' {
          if (-not $Name -or -not $Folder -or -not $Package) { throw 'UpdateApplication needs -Name, -Package and -Folder.' }
          Update-Application $root (Get-InstalledSettings) $Name $Package $Folder $Keep $drainSeconds
        }
        'Uninstall' { Uninstall-Runner }
      }
    }
  }
} catch {
  Write-Host "ERROR: $($_.Exception.Message)" -ForegroundColor Red
  exit 1
}
