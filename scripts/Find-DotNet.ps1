<#
  Liefert den Pfad zu einer dotnet.exe mit .NET-10-SDK (wird von build.ps1, test.ps1 und run.ps1 eingebunden).
  Suchreihenfolge: Umgebungsvariable TIMEBACKUPBOX_DOTNET, dotnet im PATH (wenn ein 10er-SDK dabei ist),
  portable SDKs unter C:\Tools, portable SDKs in Nachbarprojekten (z. B. ..\<Projekt>\dotnet-sdk-10.0.404).
#>
function Find-DotNet {
    if ($env:TIMEBACKUPBOX_DOTNET -and (Test-Path $env:TIMEBACKUPBOX_DOTNET)) { return $env:TIMEBACKUPBOX_DOTNET }

    $onPath = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($onPath) {
        $sdks = & $onPath.Source --list-sdks 2>$null
        if ($sdks | Where-Object { $_ -match '^10\.' }) { return $onPath.Source }
    }

    $candidates = @()
    $candidates += Get-ChildItem 'C:\Tools' -Directory -Filter 'dotnet*' -ErrorAction SilentlyContinue
    $candidates += Get-ChildItem (Join-Path $PSScriptRoot '..\..') -Directory -ErrorAction SilentlyContinue |
        ForEach-Object { Get-ChildItem $_.FullName -Directory -Filter 'dotnet-sdk-10*' -ErrorAction SilentlyContinue }
    $found = $candidates | Where-Object { Test-Path (Join-Path $_.FullName 'dotnet.exe') } |
        Sort-Object Name -Descending | Select-Object -First 1
    if ($found) { return (Join-Path $found.FullName 'dotnet.exe') }

    throw "Kein .NET-10-SDK gefunden. Entweder das SDK installieren, ein portables SDK nach C:\Tools\dotnet-sdk-10 entpacken " +
          "oder TIMEBACKUPBOX_DOTNET auf eine dotnet.exe setzen."
}

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
