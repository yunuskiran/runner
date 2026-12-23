# Starts Runner and starts it again if it ends unexpectedly. Copied into the installation folder by setup.ps1; do not start it yourself.
$ErrorActionPreference = 'Continue'
$root = $PSScriptRoot
$stop = Join-Path (Join-Path $root 'data') 'stop'
$logs = Join-Path $root 'logs'
foreach ($entry in ([IO.File]::ReadAllText((Join-Path $root 'settings.json')) | ConvertFrom-Json).PSObject.Properties) { [Environment]::SetEnvironmentVariable($entry.Name, [string]$entry.Value) }
# Only one launcher per installation. setup.ps1 waits for this lock, so an old launcher never lives on beside a new one.
try { $lock = [IO.File]::Open((Join-Path (Join-Path $root 'data') 'launcher.lock'), 'OpenOrCreate', 'ReadWrite', 'None') } catch { exit 0 }
Set-Location -LiteralPath $root
function Write-Log($line) { [IO.File]::AppendAllText((Join-Path $logs "runner-$([DateTime]::Now.ToString('yyyyMMdd')).log"), "$line" + [Environment]::NewLine) }

while (-not (Test-Path -LiteralPath $stop)) {
  Get-ChildItem -LiteralPath $logs -Filter 'runner-*.log' | Where-Object { $_.LastWriteTimeUtc -lt [DateTime]::UtcNow.AddDays(-30) } | Remove-Item -ErrorAction SilentlyContinue
  $release = Join-Path (Join-Path $root 'releases') ([IO.File]::ReadAllText((Join-Path $root 'current.txt')).Trim())
  $env:ASPNETCORE_CONTENTROOT = $release
  Write-Log "--- $([DateTime]::Now.ToString('s')) starting $release"
  # The full path lets setup.ps1 recognize the process of this installation.
  & ([IO.File]::ReadAllText((Join-Path $root 'dotnet.txt')).Trim()) (Join-Path $release 'Runner.Host.dll') 2>&1 | ForEach-Object { Write-Log $_ }
  Write-Log "--- $([DateTime]::Now.ToString('s')) ended with exit code $LASTEXITCODE"
  [IO.File]::AppendAllText((Join-Path (Join-Path $root 'data') 'ended'), "$LASTEXITCODE" + [Environment]::NewLine)
  for ($i = 0; $i -lt 10 -and -not (Test-Path -LiteralPath $stop); $i++) { Start-Sleep -Seconds 1 }
}
$lock.Dispose()
