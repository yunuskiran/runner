# Program files. Every version has its own folder below "releases"; current.txt names the one that runs, so going back is quick.
Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'

function Get-CurrentRelease($root) { $file = Join-Path $root 'current.txt'; if (Test-Path -LiteralPath $file) { [IO.File]::ReadAllText($file).Trim() } else { '' } }
function Set-CurrentRelease($root, [string]$release) {
  $previous = Get-CurrentRelease $root
  if ($previous -and $previous -ne $release) { [IO.File]::WriteAllText((Join-Path $root 'previous.txt'), $previous) }
  [IO.File]::WriteAllText((Join-Path $root 'current.txt'), $release)
}
# After a failed update, so that Rollback still leads to the version before the running one.
function Reset-CurrentRelease($root, [string]$release, [string]$previous) {
  [IO.File]::WriteAllText((Join-Path $root 'current.txt'), $release); [IO.File]::WriteAllText((Join-Path $root 'previous.txt'), $previous)
}
function Get-PreviousRelease($root) { $file = Join-Path $root 'previous.txt'; if (Test-Path -LiteralPath $file) { [IO.File]::ReadAllText($file).Trim() } else { '' } }
function Get-ReleasePath($root, [string]$release) { Join-Path (Join-Path $root 'releases') $release }

# Copies a package (zip or folder) next to the running version. Nothing that is in use is touched. Returns the release name.
function Add-Release($root, [string]$package) {
  if (-not (Test-Path -LiteralPath $package)) { throw "Package not found: $package" }
  $releases = Join-Path $root 'releases'; [IO.Directory]::CreateDirectory($releases) | Out-Null
  $staging = Join-Path $releases ('.new-' + [Guid]::NewGuid().ToString('n'))
  try {
    if (Test-Path -LiteralPath $package -PathType Container) { Copy-Item -LiteralPath $package -Destination $staging -Recurse }
    else { Expand-Archive -LiteralPath $package -DestinationPath $staging }
    $app = Join-Path $staging 'app'
    if (-not (Test-Path -LiteralPath (Join-Path $app 'Runner.Host.dll'))) { throw 'This is not a Runner package: app/Runner.Host.dll is missing. Create it with deploy/package.ps1.' }
    $version = ([IO.File]::ReadAllText((Join-Path $staging 'version.txt'))).Trim()
    if ($version -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$') { throw 'The version of the package is not valid.' }
    $name = $version
    if (Test-Path -LiteralPath (Join-Path $releases $name)) { $name = "$version-" + [DateTime]::UtcNow.ToString('yyyyMMddHHmmss') }
    Move-Item -LiteralPath $app -Destination (Join-Path $releases $name)
    $name
  } finally { if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force } }
}

function Remove-OldReleases($root, [int]$keep = 3) {
  $used = @((Get-CurrentRelease $root), (Get-PreviousRelease $root))
  Get-ChildItem -LiteralPath (Join-Path $root 'releases') -Directory | Where-Object { $_.Name -notin $used } | Sort-Object CreationTimeUtc -Descending |
    Select-Object -Skip ([Math]::Max(0, $keep - 2)) | ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force; Write-Note "Removed old version $($_.Name)" }
}

function Assert-Runtime($releasePath) {
  if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'The ASP.NET Core Runtime 11 is missing. Download it from https://dotnet.microsoft.com/download/dotnet/11.0 (on Windows: Hosting Bundle).' }
  $needed = (([IO.File]::ReadAllText((Join-Path $releasePath 'Runner.Host.runtimeconfig.json')) | ConvertFrom-Json).runtimeOptions.frameworks | Where-Object { $_.name -eq 'Microsoft.AspNetCore.App' }).version
  $major = $needed.Split('.')[0]
  if (-not (@(& dotnet --list-runtimes) -match "^Microsoft\.AspNetCore\.App $major\.")) { throw "The ASP.NET Core Runtime $major is missing. Download it from https://dotnet.microsoft.com/download/dotnet/$major.0" }
}

# Creates the database when it is empty and brings its tables up to date. Both can be repeated.
function Update-Database($root, [string]$release, $settings) {
  $path = Get-ReleasePath $root $release
  Invoke-WithSettings $settings {
    Push-Location -LiteralPath $path
    try { Invoke-Program 'dotnet' @('Runner.Host.dll', '--initialize'); Invoke-Program 'dotnet' @('Runner.Host.dll', '--upgrade-platform') } finally { Pop-Location }
  }
}

# Only SQLite is a file that can be copied, and only while Runner is stopped.
function Backup-Database($root, $settings) {
  if ($settings['Storage__Provider'] -ne 'Sqlite') { Write-Note 'The setup does not back up a database server. Use its own backup before an update.'; return }
  $builder = New-Object Data.Common.DbConnectionStringBuilder; $builder.set_ConnectionString($settings['Storage__ConnectionString'])
  $file = [string]$builder['Data Source']
  if (-not [IO.Path]::IsPathRooted($file) -or -not (Test-Path -LiteralPath $file)) { return }
  $folder = Join-Path (Join-Path $root 'backup') ([DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')); [IO.Directory]::CreateDirectory($folder) | Out-Null
  foreach ($part in $file, "$file-wal", "$file-shm") { if (Test-Path -LiteralPath $part) { Copy-Item -LiteralPath $part -Destination $folder } }
  Write-Note "Database copied to $folder"
}

Export-ModuleMember -Function *
