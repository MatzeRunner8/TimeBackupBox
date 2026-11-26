<#
.SYNOPSIS
  Baut TimeBackupBox für Windows x64 nach dist\.
.DESCRIPTION
  Lässt zuerst die Kern-Tests laufen, erhöht BUILD_NUMBER und erzeugt:
    dist\TimeBackupBox.exe        eigenständig, läuft ohne .NET-Installation (~60 MB)
    dist\TimeBackupBox-NET.exe    klein, braucht die .NET Desktop Runtime 10 oder neuer
    dist\TimeBackupBox-Rescue.exe Rettungsprogramm (läuft im Rettungssystem vom Stick, erstellt auch den Stick)
    dist\TimeBackupBox-Setup.exe  Installer (für alle Benutzer, mit Systemsicherung), enthält App und Rettungsprogramm
.PARAMETER NoTest
  Kern-Tests überspringen.
.PARAMETER NoBump
  Build-Nummer nicht erhöhen (z. B. zum Nachbauen desselben Stands).
#>
param([switch]$NoTest, [switch]$NoBump)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
. (Join-Path $root 'scripts\Find-DotNet.ps1')
$dotnet = Find-DotNet
Write-Host "SDK: $dotnet"

if (-not $NoTest) {
    & (Join-Path $root 'test.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'Kern-Tests fehlgeschlagen – nichts gebaut.' }
}

$buildFile = Join-Path $root 'BUILD_NUMBER'
if (-not $NoBump) {
    $next = [int]((Get-Content $buildFile -Raw).Trim()) + 1
    [IO.File]::WriteAllText($buildFile, "$next`n")
}
$version = (Get-Content (Join-Path $root 'VERSION') -Raw).Trim()
$build = (Get-Content $buildFile -Raw).Trim()

$out = Join-Path $root 'build'
$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force $out, $dist | Out-Null
$project = Join-Path $root 'src\TimeBackupBox'

function Publish([string]$name, [string]$target, [string[]]$extra, [string]$proj = $project, [string]$exe = 'TimeBackupBox.exe') {
    $dir = Join-Path $out $name
    if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
    $log = Join-Path $out "$name.log"
    & $dotnet publish $proj -c Release -r win-x64 -p:PublishSingleFile=true -o $dir -v q -tl:off @extra | Out-File $log -Encoding utf8
    if ($LASTEXITCODE -ne 0) {
        Get-Content $log | Where-Object { $_ -match 'error' } | Select-Object -Unique -First 40 | Write-Host
        throw "Veröffentlichen fehlgeschlagen ($name), Details: $log"
    }
    Copy-Item (Join-Path $dir $exe) (Join-Path $dist $target) -Force
}

Publish 'publish' 'TimeBackupBox.exe' @('--self-contained', 'true', '-p:IncludeAllContentForSelfExtract=true', '-p:EnableCompressionInSingleFile=true')
Publish 'publish-net' 'TimeBackupBox-NET.exe' @('--self-contained', 'false', '-p:RollForward=LatestMajor')
# Rettungsprogramm: läuft auch im Rettungssystem (WinRE) vom Stick – darum eigenständig und ohne Sprachdaten (siehe csproj).
Publish 'publish-rescue' 'TimeBackupBox-Rescue.exe' @('--self-contained', 'true', '-p:EnableCompressionInSingleFile=true') (Join-Path $root 'src\TimeBackupBox.Rescue') 'TimeBackupBox-Rescue.exe'

# TimeBackupBox-Setup.exe: Installer (für alle Benutzer, richtet die Systemsicherung ein). Für das .NET Framework 4.x, das auf
# jedem Windows 10/11 vorhanden ist, übersetzt mit dem in Windows mitgelieferten csc.exe (C# 5); enthält die eigenständige
# dist\TimeBackupBox.exe, braucht also auch kein .NET 10.
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$setupVersion = Join-Path $out 'SetupVersion.cs'
[IO.File]::WriteAllText($setupVersion, @"
[assembly: System.Reflection.AssemblyVersion("$version.$build")]
[assembly: System.Reflection.AssemblyFileVersion("$version.$build")]
[assembly: System.Reflection.AssemblyInformationalVersion("$version (Build $build)")]
namespace TimeBackupBoxSetup { internal static class Info { public const string Version = "$version (Build $build)"; } }
"@, (New-Object Text.UTF8Encoding($true)))
$icon = Join-Path $project 'app.ico'
$setup = Join-Path $dist 'TimeBackupBox-Setup.exe'
$setupLog = Join-Path $out 'setup.log'
& $csc /nologo /noconfig /target:winexe /platform:anycpu /optimize+ /codepage:65001 "/out:$setup" `
    "/win32icon:$icon" "/win32manifest:$(Join-Path $root 'installer\setup.manifest')" `
    "/resource:$(Join-Path $dist 'TimeBackupBox.exe'),TimeBackupBox.exe" "/resource:$(Join-Path $dist 'TimeBackupBox-Rescue.exe'),TimeBackupBox-Rescue.exe" `
    "/resource:$icon,app.ico" `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
    (Join-Path $root 'installer\Setup.cs') $setupVersion | Out-File $setupLog -Encoding utf8
if ($LASTEXITCODE -ne 0) { Get-Content $setupLog | Write-Host; throw "Installer ließ sich nicht übersetzen, Details: $setupLog" }

Get-ChildItem (Join-Path $dist '*.exe') | ForEach-Object { '{0,-24} {1,6:N1} MB  {2}' -f $_.Name, ($_.Length / 1MB), $_.VersionInfo.FileVersion }
Write-Host "Erstellt: TimeBackupBox $version (Build $build)"
