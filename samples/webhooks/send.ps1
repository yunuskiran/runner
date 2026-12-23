<#
.SYNOPSIS
  Starts a flow through a signed webhook. The secret is read from the environment variable RUNNER_WEBHOOK_SECRET.
.DESCRIPTION
  Set up the trigger on the server first, for example:
    Flows__Triggers__batch__Flow=sample.batch-with-errors
    Flows__Triggers__batch__Version=1
    Flows__Triggers__batch__SecretEnv=BATCH_SECRET      and BATCH_SECRET=<at least 32 characters>
.EXAMPLE
  ./send.ps1 -Url http://localhost:5080 -Trigger batch -Body '{"orders":[{"id":1,"total":5}]}'
#>
param([string]$Url = 'http://localhost:5080', [Parameter(Mandatory)][string]$Trigger, [string]$Body = '{}')
$ErrorActionPreference = 'Stop'
if (-not $env:RUNNER_WEBHOOK_SECRET) { throw 'Set the environment variable RUNNER_WEBHOOK_SECRET.' }
$time = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
$hmac = [Security.Cryptography.HMACSHA256]::new([Text.Encoding]::UTF8.GetBytes($env:RUNNER_WEBHOOK_SECRET))
$bytes = $hmac.ComputeHash([Text.Encoding]::UTF8.GetBytes("$time.$Body"))
$signature = -join ($bytes | ForEach-Object { $_.ToString('x2') })
Invoke-RestMethod -Method Post -Uri "$($Url.TrimEnd('/'))/hooks/flows/$Trigger" -ContentType 'application/json' `
  -Headers @{ 'X-Runner-Signature' = "t=$time,v1=$signature" } -Body ([Text.Encoding]::UTF8.GetBytes($Body))
