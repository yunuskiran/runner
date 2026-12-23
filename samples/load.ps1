<#
.SYNOPSIS
  Registers the samples of this folder on a Runner server. What is already there is left alone, so it can be repeated.
.DESCRIPTION
  Works with Windows PowerShell 5.1 and PowerShell 7. The operator key is read from the environment variable RUNNER_API_KEY and must have the Admin role.
  Schedules are created paused and nothing is started.
.PARAMETER WithConnections
  Also registers the samples that need the connections shop, smtp, erp and reporting on the server.
.EXAMPLE
  $env:RUNNER_API_KEY = '<operator key>'; ./load.ps1 -Url http://localhost:5080
#>
param([string]$Url = 'http://localhost:5080', [switch]$WithConnections)
$ErrorActionPreference = 'Stop'
if (-not $env:RUNNER_API_KEY) { throw 'Set the environment variable RUNNER_API_KEY to an operator key with the Admin role.' }
$api = $Url.TrimEnd('/') + '/api'
$headers = @{ 'X-Runner-Key' = $env:RUNNER_API_KEY; 'X-Runner-Request' = '1' }
$script:failed = 0

function Read-Text($file) { [IO.File]::ReadAllText($file.FullName) }
function Get-Samples($folder, $filter = '*.json') { Get-ChildItem -Path (Join-Path $PSScriptRoot $folder) -Filter $filter -File | Sort-Object Name }
function Add-Sample($what, $path, $body) {
  # The definition is put into the request as it is in the file; converting it would change numbers and single-item lists.
  try {
    Invoke-RestMethod -Method Post -Uri "$api/$path" -Headers $headers -ContentType 'application/json' -Body ([Text.Encoding]::UTF8.GetBytes($body)) | Out-Null
    Write-Host "  added    $what"
  } catch {
    $status = if ($_.Exception.Response) { [int]$_.Exception.Response.StatusCode } else { 0 }
    if ($status -eq 409) { Write-Host "  exists   $what"; return }
    if ($status -eq 0 -or $status -eq 401) { throw }
    $script:failed++
    Write-Host "  FAILED   $what ($status) $($_.ErrorDetails.Message)"
  }
}

Write-Host 'Queues';    Get-Samples queues | ForEach-Object { Add-Sample $_.BaseName 'queues' ((Read-Text $_).Trim() -replace '^\{', "{""name"":""$($_.BaseName)"",") }
Write-Host 'Flows'
$flows = @(Get-Samples flows); if ($WithConnections) { $flows += @(Get-Samples 'flows/needs-connections') }
$flows | ForEach-Object { Add-Sample $_.BaseName 'flows' "{""name"":""$($_.BaseName)"",""version"":1,""definition"":$(Read-Text $_)}" }
if ($WithConnections) {
  Write-Host 'Integrations'
  Get-Samples integrations | ForEach-Object { Add-Sample $_.BaseName 'integrations' "{""name"":""$($_.BaseName)"",""version"":1,""definition"":$(Read-Text $_)}" }
}
if ((Invoke-RestMethod -Uri "$api/scripting" -Headers $headers).enabled) {
  Write-Host 'Functions'
  Get-Samples functions '*.csx' | ForEach-Object { Add-Sample $_.BaseName 'functions' (@{ name = $_.BaseName; version = 1; source = [string](Read-Text $_) } | ConvertTo-Json) }
} else { Write-Host 'Functions  skipped: scripting is off on this server' }
Write-Host 'Schedules (paused)'
$known = @((Invoke-RestMethod -Uri "$api/schedules" -Headers $headers) | ForEach-Object { $_.name })
foreach ($file in Get-Samples schedules) {
  $text = Read-Text $file; $name = ($text | ConvertFrom-Json).name
  if ($known -contains $name) { Write-Host "  exists   $name" } else { Add-Sample $name 'schedules' $text }
}
if ($script:failed) { Write-Host "$($script:failed) samples could not be added."; exit 1 }
Write-Host 'Done. Open the dashboard to run them.'
