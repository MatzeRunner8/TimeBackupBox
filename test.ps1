<#
.SYNOPSIS
  Führt die Kern-Tests aus (echte Backups in einem Temp-Ordner auf NTFS). Exit-Code 0 = alles bestanden.
#>
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'scripts\Find-DotNet.ps1')
$dotnet = Find-DotNet

& $dotnet run --project (Join-Path $PSScriptRoot 'tests\TimeBackupBox.Tests') -c Release -v q -tl:off
exit $LASTEXITCODE
