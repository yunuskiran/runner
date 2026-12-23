# Messages, questions, native commands and the lock that keeps two setups apart. Works with Windows PowerShell 5.1 and PowerShell 7.
Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'

function Test-Windows { [Environment]::OSVersion.Platform -eq 'Win32NT' }
function Write-Step($text) { Write-Host "==> $text" -ForegroundColor Cyan }
function Write-Note($text) { Write-Host "    $text" }

function Assert-Administrator {
  if (-not (Test-Windows)) { return }
  $principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
  if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Start PowerShell as administrator.' }
}

function Read-Answer($question, $default) {
  $hint = if ("$default") { " [$default]" } else { '' }
  $answer = Read-Host "$question$hint"
  if ([string]::IsNullOrWhiteSpace($answer)) { "$default" } else { $answer.Trim() }
}
function Read-Choice($question, [string[]]$choices, $default) {
  Write-Host $question
  for ($i = 0; $i -lt $choices.Count; $i++) { Write-Host "  $($i + 1). $($choices[$i])" }
  while ($true) {
    $answer = Read-Answer 'Number' $default
    if ($answer -match '^\d{1,2}$' -and [int]$answer -ge 1 -and [int]$answer -le $choices.Count) { return [int]$answer }
  }
}
function Read-Secret($question) {
  $secure = Read-Host $question -AsSecureString
  (New-Object Net.NetworkCredential('', $secure)).Password
}
function New-Secret {
  $bytes = New-Object byte[] 32
  $random = [Security.Cryptography.RandomNumberGenerator]::Create()
  try { $random.GetBytes($bytes) } finally { $random.Dispose() }
  -join ($bytes | ForEach-Object { $_.ToString('x2') })
}

# Runs a program and stops the setup when it fails. Its output is shown.
function Invoke-Program([string]$file, [string[]]$arguments) {
  $previous = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
  try { & $file @arguments 2>&1 | ForEach-Object { Write-Note "$_" } } finally { $ErrorActionPreference = $previous }
  if ($LASTEXITCODE -ne 0) { throw "$([IO.Path]::GetFileName($file)) ended with exit code $LASTEXITCODE." }
}

function Invoke-Locked([string]$root, [scriptblock]$work) {
  [IO.Directory]::CreateDirectory($root) | Out-Null
  $path = Join-Path $root 'setup.lock'
  try { $lock = [IO.File]::Open($path, 'OpenOrCreate', 'ReadWrite', 'None') }
  catch { throw "Another setup is running for $root." }
  try { & $work } finally { $lock.Dispose() }
}

# Waits for a condition and returns whether it became true in time.
function Wait-Until([int]$seconds, [scriptblock]$condition, [int]$every = 2) {
  $end = [DateTime]::UtcNow.AddSeconds($seconds)
  while ($true) {
    if (& $condition) { return $true }
    if ([DateTime]::UtcNow -ge $end) { return $false }
    Start-Sleep -Seconds $every
  }
}

# Programs that run out of a folder: started from it, or dotnet with one of its files.
function Get-FolderProcess([string]$folder) {
  $prefix = $folder.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
  if (Test-Windows) {
    $all = Get-CimInstance Win32_Process | Select-Object @{ n = 'Id'; e = { [int]$_.ProcessId } }, @{ n = 'Name'; e = { $_.Name } }, @{ n = 'Path'; e = { "$($_.ExecutablePath)" } }, @{ n = 'CommandLine'; e = { "$($_.CommandLine)" } }
  } else {
    $all = Get-Process | Select-Object Id, Name, @{ n = 'Path'; e = { "$($_.Path)" } }, @{ n = 'CommandLine'; e = { "$($_.CommandLine)" } }
  }
  @($all | Where-Object {
      $_.Path.StartsWith($prefix, 'OrdinalIgnoreCase') -or
      ($_.Name -match '^dotnet(\.exe)?$' -and $_.CommandLine.IndexOf($prefix, [StringComparison]::OrdinalIgnoreCase) -ge 0)
    } | Where-Object { $_.Id -ne $PID })
}

Export-ModuleMember -Function *
