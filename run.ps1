<#
.SYNOPSIS
  Baut eine Debug-Fassung und startet sie als Entwickler-Instanz.
.DESCRIPTION
  Die Entwickler-Instanz hat eigene Einstellungen und ein eigenes Protokoll unter .dev\data, läuft neben einer
  installierten TimeBackupBox und trägt sich nie in den Autostart ein. Weitere Argumente gehen an die App
  (z. B. .\run.ps1 --browse, --lang en, --appearance dark).
#>
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
. (Join-Path $root 'scripts\Find-DotNet.ps1')
$dotnet = Find-DotNet

& $dotnet build (Join-Path $root 'src\TimeBackupBox') -c Debug -v q -tl:off -nologo
if ($LASTEXITCODE -ne 0) { throw 'Build fehlgeschlagen.' }

$env:TIMEBACKUPBOX_DATA = Join-Path $root '.dev\data'
$exe = Join-Path $root 'src\TimeBackupBox\bin\Debug\net10.0-windows\TimeBackupBox.exe'
if ($args.Count -gt 0) { Start-Process $exe -ArgumentList $args } else { Start-Process $exe }
Write-Host "Entwickler-Instanz gestartet, Daten: $env:TIMEBACKUPBOX_DATA"
