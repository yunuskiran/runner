# Talks to the running host: is it healthy, what is it doing, stop taking new work.
Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'

function Invoke-RunnerApi($settings, [string]$path, [string]$method = 'Get', $body = $null) {
  if ($PSVersionTable.PSVersion.Major -lt 6) { [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12 }
  $request = @{ Uri = (Get-LocalUrl $settings) + $path; Method = $method; TimeoutSec = 20; Headers = @{ 'X-Runner-Key' = $settings['Security__ApiKey']; 'X-Runner-Request' = '1' } }
  if ($null -ne $body) { $request.ContentType = 'application/json'; $request.Body = ($body | ConvertTo-Json -Compress) }
  Invoke-RestMethod @request
}

function Test-Ready($settings) { try { (Invoke-RestMethod -Uri ((Get-LocalUrl $settings) + '/health/ready') -TimeoutSec 5).status -eq 'ready' } catch { $false } }

# The newest entry with the name of this server. Entries of earlier starts stay in the list as "Offline".
function Get-RunnerNode($settings) {
  @(Invoke-RunnerApi $settings '/api/nodes' | ForEach-Object { $_ }) | Where-Object { $_.name -eq $settings['Runner__InstanceName'] -and $_.state -ne 'Offline' } |
    Sort-Object { [DateTime]$_.startedUtc } -Descending | Select-Object -First 1
}
function Set-Drain($settings, [string]$id, [bool]$enabled, [int]$seconds = 300) { Invoke-RunnerApi $settings "/api/nodes/$id/drain" 'Post' @{ enabled = $enabled; deadlineSeconds = [Math]::Min(86400, $seconds) } | Out-Null }

# Jobs this server is working on.
function Get-NodeJobs($settings, [string]$id) {
  $running = @(for ($page = 0; $page -lt 100; $page++) {
      $rows = @(Invoke-RunnerApi $settings "/api/jobs?state=Running&page=$page" | ForEach-Object { $_ }); $rows
      if ($rows.Count -lt 50) { break }
    })
  foreach ($job in $running) {
    # The newest attempt comes first.
    $attempt = Invoke-RunnerApi $settings "/api/jobs/$($job.id)/attempts" | ForEach-Object { $_ } | Select-Object -First 1
    if ($attempt -and $attempt.worker -eq $id) { $job }
  }
}

<#
  Stops Runner without interrupting a job:
  1. The server takes no new jobs. Other servers go on, and schedules keep creating jobs.
  2. Running jobs finish. If they need longer than the limit, the server takes jobs again and the stop fails, unless Force is given: then they are cancelled.
  3. The host is ended.
#>
function Stop-RunnerSafely($root, $settings, [int]$timeoutSeconds, [bool]$force) {
  if (@(Get-HostProcess $root).Count -eq 0) { Write-Note 'Runner is not running.'; Stop-RunnerHost $root; return }
  if (-not (Test-Ready $settings)) {
    if (-not $force) { throw 'Runner is running but does not answer, so its jobs cannot be seen. Look into its log, or repeat with -Force to end it.' }
    Write-Warning 'Runner does not answer. It is ended without waiting for jobs.'; Stop-RunnerHost $root; return
  }
  $node = Get-RunnerNode $settings
  if (-not $node) {
    if ($settings['Runner__WorkerEnabled'] -eq 'false') { Stop-RunnerHost $root; return }
    if (-not $force) { throw "This server ($($settings['Runner__InstanceName'])) is not in the list of worker servers. Repeat with -Force to end it without waiting for jobs." }
    Stop-RunnerHost $root; return
  }
  Write-Step "Waiting for running jobs (up to $timeoutSeconds seconds)"
  # The server itself cancels jobs at its deadline. Without Force that must not happen, so the deadline is later than the wait.
  Set-Drain $settings $node.id $true $(if ($force) { $timeoutSeconds } else { $timeoutSeconds + 3600 })
  $drained = $false
  try {
    $script:shown = -1
    $drained = Wait-Until ($timeoutSeconds + $(if ($force) { 60 } else { 0 })) {
      $now = Get-RunnerNode $settings
      if (-not $now) { return $false }
      if ($now.id -ne $node.id) { throw 'Runner was restarted while waiting. Try again.' }
      if ($now.activeJobs -ne $script:shown -and $now.state -ne 'DrainRequested') { $script:shown = $now.activeJobs; Write-Note "$($now.activeJobs) running jobs" }
      $now.state -eq 'Drained'
    }
    if (-not $drained -and -not $force) {
      $jobs = @(Get-NodeJobs $settings $node.id | ForEach-Object { "$($_.type) $($_.id)" })
      throw "Jobs are still running, so Runner was not stopped: $($jobs -join ', '). Wait longer (-DrainMinutes), or use -Force to cancel them."
    }
  } finally {
    if (-not $drained -and -not $force) { try { Set-Drain $settings $node.id $false; Write-Note 'The server takes jobs again.' } catch { Write-Warning 'The server could not be resumed. Open Worker servers in the dashboard and press Resume.' } }
  }
  Stop-RunnerHost $root
  Write-Note 'Stopped.'
}

# Starts the host and waits until it is healthy and takes jobs.
function Start-RunnerSafely($root, $settings, [int]$seconds = 120) {
  Start-RunnerHost $root
  $worker = $settings['Runner__WorkerEnabled'] -ne 'false'
  $ok = Wait-Until $seconds {
    if ((Get-EndCount $root) -ge 2) { throw "Runner ends right after its start. The reason is in the newest file of $(Join-Path $root 'logs')." }
    (Test-Ready $settings) -and (-not $worker -or $(try { (Get-RunnerNode $settings).state -eq 'Online' } catch { $false })) }
  if (-not $ok) { throw "Runner did not become ready within $seconds seconds. Its log is in $(Join-Path $root 'logs')." }
  Write-Note "Runner is ready at $(Get-LocalUrl $settings)"
}

Export-ModuleMember -Function *
