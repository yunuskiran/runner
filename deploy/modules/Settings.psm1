# The settings of one installation: environment variables for the host, kept in settings.json next to the releases.
# The file holds the operator key and the database password. Only administrators, SYSTEM and the account of Runner may read it.
Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'

function Get-SettingsPath($root) { Join-Path $root 'settings.json' }

function Read-Settings($root) {
  $path = Get-SettingsPath $root; $result = [ordered]@{}
  if (Test-Path -LiteralPath $path) {
    foreach ($entry in ([IO.File]::ReadAllText($path) | ConvertFrom-Json).PSObject.Properties) { $result[$entry.Name] = [string]$entry.Value }
  }
  $result
}

function Save-Settings($root, $settings, [string]$account) {
  $path = Get-SettingsPath $root
  # The rights are set on the empty file, before a secret is written into it.
  if (-not (Test-Path -LiteralPath $path)) { [IO.File]::WriteAllText($path, '{}') }
  Protect-Path $path $account 'Read'
  $new = "$path.new"
  [IO.File]::WriteAllText($new, '{}'); Protect-Path $new $account 'Read'
  [IO.File]::WriteAllText($new, ($settings | ConvertTo-Json))
  Move-Item -LiteralPath $new -Destination $path -Force
}

# Removes inherited rights. On Linux the file belongs to the user who runs the setup.
function Protect-Path([string]$path, [string]$account, [string]$rights) {
  if (-not (Test-Windows)) { & chmod $(if (Test-Path -LiteralPath $path -PathType Container) { '700' } else { '600' }) $path; return }
  $folder = Test-Path -LiteralPath $path -PathType Container
  $acl = if ($folder) { New-Object Security.AccessControl.DirectorySecurity } else { New-Object Security.AccessControl.FileSecurity }
  $acl.SetAccessRuleProtection($true, $false)
  $inherit = if ($folder) { 'ContainerInherit,ObjectInherit' } else { 'None' }
  $entries = @(@((New-Object Security.Principal.SecurityIdentifier 'S-1-5-32-544'), 'FullControl'), @((New-Object Security.Principal.SecurityIdentifier 'S-1-5-18'), 'FullControl'))
  if ($account) { $entries += , @((New-Object Security.Principal.NTAccount $account), $rights) }
  foreach ($entry in $entries) { $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($entry[0], $entry[1], $inherit, 'None', 'Allow'))) }
  Set-Acl -LiteralPath $path -AclObject $acl
}

# Address of this server for the setup itself. The key is only ever sent to that address.
function Get-LocalUrl($settings) { ($settings['ASPNETCORE_URLS'] -split ';')[0].TrimEnd('/') -replace '//(\*|\+|0\.0\.0\.0|\[::\])', '//localhost' }

function Set-Address($settings, [string]$url, [string]$certificate) {
  $uri = $null
  if (-not [Uri]::TryCreate($url, 'Absolute', [ref]$uri) -or $uri.Scheme -notin 'http', 'https' -or $uri.AbsolutePath -ne '/') { throw "Not a valid address: $url. Example: https://runner.example.com" }
  $settings['ASPNETCORE_URLS'] = $uri.GetLeftPart('Authority')
  $settings['AllowedHosts'] = (@($uri.Host, 'localhost') | Select-Object -Unique) -join ';'
  if ($uri.Scheme -eq 'https') {
    if (-not $certificate -and -not $settings['Kestrel__Certificates__Default__Subject']) { throw 'An https address needs the subject of a certificate in the store LocalMachine\My (-CertificateSubject).' }
    if ($certificate) {
      $settings['Kestrel__Certificates__Default__Subject'] = $certificate
      $settings['Kestrel__Certificates__Default__Store'] = 'My'
      $settings['Kestrel__Certificates__Default__Location'] = 'LocalMachine'
    }
  } elseif (-not $uri.IsLoopback) {
    Write-Warning 'Signing in with a browser needs https, unless it runs on this server. Use an https address, or put a proxy with https in front of Runner.'
  }
}

function Set-Database($settings, [string]$provider, [string]$connection, [string]$root) {
  if ($provider -notin 'Sqlite', 'Mssql', 'Postgres') { throw 'The database must be Sqlite, Mssql or Postgres.' }
  if ($provider -eq 'Sqlite' -and -not $connection) { $connection = "Data Source=$(Join-Path (Join-Path $root 'data') 'runner.db');Default Timeout=30" }
  if (-not $connection) { throw 'A connection string is needed. Set the environment variable RUNNER_CONNECTION_STRING.' }
  $settings['Storage__Provider'] = $provider; $settings['Storage__ConnectionString'] = $connection
}

# Asks for everything that has no value yet. Enter keeps the value in brackets.
function Read-SettingsFromScreen($settings, [string]$root) {
  $url = Read-Answer 'Address of the dashboard' $(if ($settings['ASPNETCORE_URLS']) { $settings['ASPNETCORE_URLS'] } else { 'http://localhost:5080' })
  $certificate = ''
  if ($url -like 'https:*') { $certificate = Read-Answer 'Subject of its certificate (store: LocalMachine\My)' $(if ($settings['Kestrel__Certificates__Default__Subject']) { $settings['Kestrel__Certificates__Default__Subject'] } else { ([Uri]$url).Host }) }
  Set-Address $settings $url $certificate

  $current = @{ Sqlite = 1; Mssql = 2; Postgres = 3 }[[string]$settings['Storage__Provider']]
  $keep = $current -and (Read-Answer "Keep the database ($($settings['Storage__Provider']))? y/n" 'y') -like 'y*'
  if (-not $keep) {
    $choice = Read-Choice 'Where should Runner keep its data?' @('In a file on this server (SQLite, one server only)', 'SQL Server', 'PostgreSQL') $(if ($current) { $current } else { 1 })
    if ($choice -eq 1) { Set-Database $settings 'Sqlite' '' $root }
    else {
      $builder = New-Object Data.Common.DbConnectionStringBuilder
      $server = Read-Answer 'Database server' 'localhost'; $database = Read-Answer 'Database name' 'Runner'
      if ($choice -eq 2) {
        $builder['Server'] = $server; $builder['Database'] = $database
        $user = Read-Answer 'Database user (empty: the Windows account of Runner)' ''
        if ($user) { $builder['User ID'] = $user; $builder['Password'] = Read-Secret 'Password' } else { $builder['Integrated Security'] = 'True' }
        if ((Read-Answer 'Does the server have a certificate that this computer trusts? y/n' 'y') -notlike 'y*') { $builder['TrustServerCertificate'] = 'True' }
        Set-Database $settings 'Mssql' $builder.ConnectionString $root
      } else {
        $builder['Host'] = $server; $builder['Database'] = $database; $builder['Username'] = Read-Answer 'Database user' 'runner'; $builder['Password'] = Read-Secret 'Password'
        Set-Database $settings 'Postgres' $builder.ConnectionString $root
      }
      if (-not $settings['Security__ApiKey'] -and (Read-Answer 'Does another server already run Runner with this database? y/n' 'n') -like 'y*') {
        $settings['Security__ApiKey'] = Read-Secret 'Operator key of that server'
        $settings['Security__KeyDirectory'] = Read-Answer 'Shared folder for the keys that protect sign-ins and stored passwords, the same on every server' ''
      }
    }
  }
  $minutes = Read-Answer 'Longest time one job may run, in minutes' $(if ($settings['Runner__JobTimeoutSeconds']) { [int]$settings['Runner__JobTimeoutSeconds'] / 60 } else { 60 })
  $settings['Runner__JobTimeoutSeconds'] = [string]([int]$minutes * 60)
}

# Values nobody needs to be asked about.
function Complete-Settings($settings, [string]$root) {
  $data = Join-Path $root 'data'
  $defaults = [ordered]@{
    'ASPNETCORE_ENVIRONMENT' = 'Production'; 'Runner__InstanceName' = [Environment]::MachineName; 'Runner__JobTimeoutSeconds' = '3600'
    'Security__KeyDirectory' = (Join-Path $data 'keys'); 'Packages__CacheDirectory' = (Join-Path $data 'package-cache')
  }
  foreach ($name in $defaults.Keys) { if (-not $settings[$name]) { $settings[$name] = $defaults[$name] } }
  if (-not $settings['ASPNETCORE_URLS']) { Set-Address $settings 'http://localhost:5080' '' }
  if (-not $settings['Storage__Provider']) { Set-Database $settings 'Sqlite' '' $root }
  if (-not $settings['Security__ApiKey']) { $settings['Security__ApiKey'] = New-Secret }
  if ($settings['Security__ApiKey'].Length -lt 32) { throw 'The operator key needs at least 32 characters.' }
}

# Runs a block with the settings as environment variables of this process and restores them afterwards.
function Invoke-WithSettings($settings, [scriptblock]$work) {
  $before = @{}
  foreach ($name in $settings.Keys) { $before[$name] = [Environment]::GetEnvironmentVariable($name); [Environment]::SetEnvironmentVariable($name, $settings[$name]) }
  try { & $work } finally { foreach ($name in $before.Keys) { [Environment]::SetEnvironmentVariable($name, $before[$name]) } }
}

Export-ModuleMember -Function *
