# Replaces the files of an application that Runner starts, without pulling them away from a running program.
Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'

function Update-Application($root, $settings, [string]$name, [string]$package, [string]$folder, [string[]]$keep, [int]$timeoutSeconds) {
  $folder = [IO.Path]::GetFullPath($folder).TrimEnd('\', '/')
  if (-not (Test-Path -LiteralPath $package)) { throw "Package not found: $package" }
  if (-not (Split-Path -Parent $folder)) { throw 'Choose the folder of the application, not a drive.' }
  $installed = Test-Path -LiteralPath $folder
  $new = "$folder.new"; $old = "$folder.previous"
  if (Test-Path -LiteralPath $new) { throw "$new exists already. It may come from an interrupted update. Look at it and remove it." }

  Write-Step "Preparing $name"
  if (Test-Path -LiteralPath $package -PathType Container) { Copy-Item -LiteralPath $package -Destination $new -Recurse } else { Expand-Archive -LiteralPath $package -DestinationPath $new }
  $node = $null; $switched = $false
  try {
    foreach ($file in $keep) {
      $source = Join-Path $folder $file
      if ($installed -and (Test-Path -LiteralPath $source)) { [IO.Directory]::CreateDirectory((Split-Path -Parent (Join-Path $new $file))) | Out-Null; Copy-Item -LiteralPath $source -Destination (Join-Path $new $file) -Recurse -Force; Write-Note "Kept $file" }
    }
    if ($installed) {
      if (@(Get-HostProcess $root).Count -gt 0) {
        $node = Get-RunnerNode $settings
        if ($node -and $node.drainRequested) { throw 'This server is already set to take no new jobs. Resume it first.' }
        if ($node) { Set-Drain $settings $node.id $true ($timeoutSeconds + 3600) }
      }
      Write-Step "Waiting until $name is not running (up to $timeoutSeconds seconds)"
      $script:reason = ''
      $free = Wait-Until $timeoutSeconds {
        $busy = @(Get-FolderProcess $folder | ForEach-Object { "$($_.Name) ($($_.Id))" })
        if ($node) {
          # A job may be about to start the program, so its jobs count too, not only the processes.
          if ((Get-RunnerNode $settings).state -eq 'DrainRequested') { return $false }
          foreach ($job in Get-NodeJobs $settings $node.id) {
            if ($job.type -eq 'runner.process' -and ((Invoke-RunnerApi $settings "/api/jobs/$($job.id)").payload | ConvertFrom-Json).application -eq $name) { $busy += "job $($job.id)" }
          }
        }
        $now = $busy -join ', '
        if ($now -and $now -ne $script:reason) { Write-Note "Running: $now" }
        $script:reason = $now; -not $now
      }
      if (-not $free) { throw "$name is still running, so nothing was changed: $script:reason" }
      if (Test-Path -LiteralPath $old) { Remove-Item -LiteralPath $old -Recurse -Force }
      Move-Item -LiteralPath $folder -Destination $old
      try { Move-Item -LiteralPath $new -Destination $folder } catch { Move-Item -LiteralPath $old -Destination $folder; throw }
      # A moved folder keeps its own rights, so the new one takes over those of the old one.
      if (Test-Windows) { Get-Acl -LiteralPath $old | Set-Acl -LiteralPath $folder }
    } else { Move-Item -LiteralPath $new -Destination $folder }
    $switched = $true
    Write-Note "Files are in $folder$(if ($installed) { "; the earlier ones are in $old" })"
  } finally {
    if (-not $switched -and (Test-Path -LiteralPath $new)) { Remove-Item -LiteralPath $new -Recurse -Force }
    if ($node) { Set-Drain $settings $node.id $false; Write-Note 'The server takes jobs again.' }
  }
}

Export-ModuleMember -Function *
