<#
.SYNOPSIS
  Builds the package that setup.ps1 installs: the program, the setup and the version in one zip file. Run it on a build computer with the .NET SDK.
.EXAMPLE
  ./deploy/package.ps1 -Version 1.4.0
#>
param([Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$')][string]$Version, [string]$Output, [switch]$NoRestore)
$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
if (-not $Output) { $Output = Join-Path (Join-Path $repository 'artifacts') 'deploy' }
[IO.Directory]::CreateDirectory($Output) | Out-Null
$work = Join-Path $Output ('.work-' + [Guid]::NewGuid().ToString('n')); [IO.Directory]::CreateDirectory($work) | Out-Null
try {
  if (-not $NoRestore) { & dotnet restore (Join-Path $repository 'Runner.sln') --locked-mode; if ($LASTEXITCODE) { throw 'Restore failed.' } }
  & dotnet publish (Join-Path $repository 'src/Runner.Host') -c Release --no-restore -o (Join-Path $work 'app'); if ($LASTEXITCODE) { throw 'Publish failed.' }
  $data = Join-Path $work 'app/data'; if (Test-Path -LiteralPath $data) { throw 'The publish output contains a data folder; it must not be part of a package.' }
  foreach ($part in 'setup.ps1', 'run.ps1', 'modules') { Copy-Item -LiteralPath (Join-Path $PSScriptRoot $part) -Destination $work -Recurse }
  [IO.File]::WriteAllText((Join-Path $work 'version.txt'), $Version)
  $zip = Join-Path $Output "runner-$Version.zip"
  Compress-Archive -Path (Join-Path $work '*') -DestinationPath $zip -Force
  Write-Host "Created $zip"
} finally { Remove-Item -LiteralPath $work -Recurse -Force }
