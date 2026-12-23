# Starting and stopping. On Windows a scheduled task starts Runner with the computer; there is no Windows service.
# The mode "Process" (for trying it out, and on Linux) starts the same launcher in the background without a task.
Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'

function Get-TaskName($root) { 'Runner ' + ((Split-Path -Leaf $root) -replace '[^A-Za-z0-9._ -]', '') }
function Get-HostTask($root) {
  if (-not (Test-Windows)) { return $null }
  $task = Get-ScheduledTask -TaskName (Get-TaskName $root) -TaskPath '\' -ErrorAction SilentlyContinue
  # Another installation in a folder of the same name must not be stopped or replaced.
  if ($task -and "$($task.Actions[0].WorkingDirectory)" -ne $root) { throw "The scheduled task '$($task.TaskName)' belongs to $($task.Actions[0].WorkingDirectory). Choose another folder name." }
  $task
}
function Get-HostProcess($root) { @(Get-FolderProcess (Join-Path $root 'releases')) }
function Get-StopFile($root) { Join-Path (Join-Path $root 'data') 'stop' }

function Test-Launcher($root) {
  try { [IO.File]::Open((Join-Path (Join-Path $root 'data') 'launcher.lock'), 'OpenOrCreate', 'ReadWrite', 'None').Dispose(); $false } catch { $true }
}
# How often the host ended since it was started.
function Get-EndCount($root) { $file = Join-Path (Join-Path $root 'data') 'ended'; if (Test-Path -LiteralPath $file) { @([IO.File]::ReadAllLines($file)).Count } else { 0 } }

function Register-HostTask($root, [string]$account, [pscredential]$credential) {
  $shell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
  $action = New-ScheduledTaskAction -Execute $shell -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$(Join-Path $root 'run.ps1')`"" -WorkingDirectory $root
  $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -RestartCount 10 -RestartInterval (New-TimeSpan -Minutes 1) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
  $task = @{ TaskName = (Get-TaskName $root); TaskPath = '\'; Action = $action; Settings = $settings; Trigger = (New-ScheduledTaskTrigger -AtStartup); Description = 'Runs Runner. Stop it with setup.ps1 Stop, which waits for running jobs.'; Force = $true }
  if ($credential) { Register-ScheduledTask @task -User $credential.UserName -Password $credential.GetNetworkCredential().Password | Out-Null }
  else {
    # Built-in accounts and group managed service accounts (name$) have no password to store.
    $kind = if ($account.EndsWith('$')) { 'Password' } else { 'ServiceAccount' }
    Register-ScheduledTask @task -Principal (New-ScheduledTaskPrincipal -UserId $account -LogonType $kind -RunLevel Limited) | Out-Null
  }
}

function Start-RunnerHost($root) {
  foreach ($file in (Get-StopFile $root), (Join-Path (Join-Path $root 'data') 'ended')) { if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file } }
  # The account of the task may have another search path than the administrator.
  [IO.File]::WriteAllText((Join-Path $root 'dotnet.txt'), (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source)
  $task = Get-HostTask $root
  if ($task) { $task | Enable-ScheduledTask | Out-Null; $task | Start-ScheduledTask; return }
  $shell = (Get-Process -Id $PID).Path; $launcher = Join-Path $root 'run.ps1'
  if (Test-Windows) { Start-Process -FilePath $shell -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$launcher`"" -WorkingDirectory $root -WindowStyle Hidden }
  else { & /bin/sh -c 'nohup "$0" -NoProfile -File "$1" >/dev/null 2>&1 &' $shell $launcher }
}

# Ends the host at once. Stop-RunnerSafely waits for the jobs first.
function Stop-RunnerHost($root) {
  [IO.File]::WriteAllText((Get-StopFile $root), '') # Tells the launcher not to start it again.
  $task = Get-HostTask $root; if ($task) { $task | Disable-ScheduledTask | Out-Null }
  foreach ($process in Get-HostProcess $root) {
    if (Test-Windows) { Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue } else { & kill -TERM $process.Id 2>$null }
  }
  if (-not (Wait-Until 45 { @(Get-HostProcess $root).Count -eq 0 } 1)) { throw "Programs of $root are still running: $((Get-HostProcess $root | ForEach-Object { "$($_.Name) ($($_.Id))" }) -join ', ')" }
  if (-not (Wait-Until 30 { -not (Test-Launcher $root) } 1)) {
    if ($task) { $task | Stop-ScheduledTask -ErrorAction SilentlyContinue }
    if (-not (Wait-Until 15 { -not (Test-Launcher $root) } 1)) { throw "The launcher $(Join-Path $root 'run.ps1') does not end." }
  }
}

Export-ModuleMember -Function *
