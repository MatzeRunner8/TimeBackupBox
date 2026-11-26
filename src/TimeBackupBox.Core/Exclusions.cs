namespace TimeBackupBox.Core;

/// <summary>Entscheidet, was nicht gesichert wird. Wie bei Time Machine gibt es feste Standard-Ausschlüsse
/// (Systemdateien, neu ladbare Caches, Papierkorb) und eigene des Benutzers (Ordner, Dateien oder Muster wie „*.iso“).</summary>
public sealed class ExclusionRules
{
    /// <summary>Datei liegt nur online bzw. ausgelagert: Lesen würde sie erst herunterladen (OneDrive „Nur online
    /// verfügbar“, Archivspeicher). Solche Dateien werden nie gelesen, nur unverändert aus dem letzten Backup übernommen.</summary>
    public const FileAttributes OnlineOnlyAttributes = FileAttributes.Offline | (FileAttributes)0x400000 /*RECALL_ON_DATA_ACCESS*/ | (FileAttributes)0x40000 /*RECALL_ON_OPEN*/;

    /// <summary>Attribute, die eine Sicherungskopie von ihrem Original übernimmt (der Rest beschreibt Speicherart oder Platzhalter).</summary>
    public const FileAttributes KeptAttributes = FileAttributes.Archive | FileAttributes.Hidden | FileAttributes.System | FileAttributes.NotContentIndexed;

    public static readonly string[] StandardNames =
    [
        "pagefile.sys", "hiberfil.sys", "swapfile.sys", "DumpStack.log", "DumpStack.log.tmp",
        "$Recycle.Bin", "System Volume Information", "$WinREAgent", "Config.Msi",
        "Thumbs.db", "desktop.ini.tmp", BackupStore.DbName, BackupStore.LegacyDbName,
        // Systemsicherung: Reste von Upgrades und Speicherabbilder – groß und für die Wiederherstellung wertlos.
        "$WINDOWS.~BT", "$Windows.~WS", "$GetCurrent", "$SysReset", "Windows.old", "MEMORY.DMP",
    ];

    /// <summary>Registry der Benutzer. Beim Sichern der Benutzerordner sind sie gesperrt und werden ausgelassen; die
    /// Systemsicherung liest sie aus der Schattenkopie und braucht sie – ohne sie wären die Profile nach einer
    /// Wiederherstellung kaputt.</summary>
    public static readonly string[] UserHiveNames =
        ["NTUSER.DAT", "ntuser.dat.LOG", "ntuser.dat.LOG1", "ntuser.dat.LOG2", "UsrClass.dat", "UsrClass.dat.LOG1", "UsrClass.dat.LOG2"];

    /// <summary>Pfadenden, die in jeder Tiefe gelten. Nur Zwischenspeicher, die sich jederzeit neu aufbauen und sich
    /// laufend ändern – echte Daten (VM-Platten, WSL, PST-Archive) bleiben bewusst drin.</summary>
    public static readonly string[] StandardRelative =
    [
        @"AppData\Local\Temp", @"AppData\Local\Microsoft\Windows\INetCache", @"AppData\Local\Microsoft\Windows\Explorer",
        @"AppData\Local\Microsoft\Windows\WebCache", @"AppData\Local\CrashDumps", @"AppData\Local\D3DSCache",
        @"AppData\Local\NVIDIA\DXCache", @"AppData\Local\NVIDIA\GLCache", @"AppData\Local\AMD\DxCache", @"AppData\Local\AMD\GLCache",
        @"AppData\Local\Mozilla\Firefox\Profiles", @"AppData\Local\pip\Cache",
        @"AppData\Local\npm-cache", @"AppData\Roaming\npm-cache", @"AppData\Local\NuGet\v3-cache", @".nuget\packages",
        @"OneDrive\.849C9593-D756-4E56-8D6E-42412F2A707B",
        @"AppData\Local\Microsoft\OneDrive\logs", @"AppData\Local\Package Cache",
        @"AppData\Local\Spotify\Data", @"AppData\Local\Spotify\Storage",
        @"AppData\Roaming\Microsoft\Teams\Cache", @"AppData\Roaming\Microsoft\Teams\Service Worker\CacheStorage",
        // Chromium und alle Electron-Programme (Chrome, Edge, Brave, Discord, Slack, Teams, VS Code …), jedes Profil:
        @"Cache\Cache_Data", @"Code Cache", @"GPUCache", @"Service Worker\CacheStorage", @"Service Worker\ScriptCache",
        @"DawnCache", @"DawnGraphiteCache", @"DawnWebGPUCache", @"GrShaderCache", @"ShaderCache",
        // Zwischenspeicher von Store-Apps
        @"AC\INetCache", @"LocalCache\Local\Microsoft\Windows\INetCache",
        // Systemsicherung: Windows-Update-Downloads, Temp, Prefetch, Fehlerberichte, Suchindex – Windows baut alles neu auf.
        @"Windows\SoftwareDistribution\Download", @"Windows\Temp", @"Windows\Prefetch", @"Windows\LiveKernelReports",
        @"ProgramData\Microsoft\Windows\WER", @"ProgramData\Microsoft\Search\Data", @"ProgramData\Microsoft\Windows Defender\Scans\History",
        // Zwischenspeicher von Entwicklerwerkzeugen: jederzeit neu ladbar, oft zehntausende kleine Dateien.
        @".cache", @".npm\_cacache", @".gradle\caches", @".cargo\registry\cache", @"AppData\Local\Yarn\Cache", @"go\pkg\mod\cache",
    ];

    /// <summary>Nur beim Sichern der Benutzerordner ausgelassen: dort sind die App-Aliase (winget, wt, python …) bloß
    /// Verknüpfungen, die nicht gesichert werden können, und Docker-Platten riesig. Die Systemsicherung hält die Aliase als
    /// Verknüpfungen fest und sichert Docker mit – sonst fehlten sie nach einer Wiederherstellung.</summary>
    public static readonly string[] UserOnlyRelative = [@"AppData\Local\Docker", @"AppData\Local\Microsoft\WindowsApps"];

    /// <summary>„*.ost“ ist Outlooks Offline-Zwischenspeicher (wird vom Server neu geladen, ändert sich ständig und ist
    /// oft viele GB groß); Outlook-Archive (*.pst) sind echte Daten und werden gesichert.</summary>
    public static readonly string[] StandardPatterns = ["*.tmp", "~$*", "*.temp", "*.crdownload", "*.part", "*.partial", "*.ost"];

    private readonly List<string> _paths = [];     // volle Pfade, ohne abschließenden Trenner
    private readonly List<string> _patterns = [];  // Platzhalter-Muster für Datei- und Ordnernamen
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _relative = [];

    /// <param name="systemBackup">Systemsicherung: die Registry der Benutzer gehört dazu.</param>
    public ExclusionRules(IEnumerable<string> user, bool standard = true, bool systemBackup = false)
    {
        if (standard)
        {
            foreach (var n in StandardNames) _names.Add(n);
            if (!systemBackup) foreach (var n in UserHiveNames) _names.Add(n);
            _relative.AddRange(StandardRelative.Select(r => @"\" + r));
            if (!systemBackup) _relative.AddRange(UserOnlyRelative.Select(r => @"\" + r));
            _patterns.AddRange(StandardPatterns);
            _paths.Add(Path.TrimEndingDirectorySeparator(Paths.DataDir)); // eigene Einstellungen und das laufend wachsende Protokoll
        }
        foreach (var raw in user)
        {
            var e = raw.Trim();
            if (e.Length == 0) continue;
            if (e.Contains('*') || e.Contains('?')) _patterns.Add(e);
            else _paths.Add(Path.TrimEndingDirectorySeparator(e));
        }
    }

    /// <summary>Über seinen Namen ausgeschlossen (Papierkorb, Upgrade-Reste, Auslagerungsdatei): fehlt im Backup ganz.
    /// Andere ausgeschlossene Ordner (Caches, Temp) legt die Systemsicherung leer an, mit ihren Rechten – Windows und
    /// Programme erwarten etwa C:\Windows\Temp oder den Temp-Ordner jedes Benutzers.</summary>
    public bool ExcludedByName(string name) => _names.Contains(name);

    public bool IsExcluded(string fullPath, string name)
    {
        if (_names.Contains(name)) return true;
        foreach (var p in _patterns)
            if (Wildcard(name, p)) return true;
        foreach (var p in _paths)
            if (fullPath.Equals(p, StringComparison.OrdinalIgnoreCase) ||
                (fullPath.StartsWith(p, StringComparison.OrdinalIgnoreCase) && fullPath.Length > p.Length && fullPath[p.Length] == '\\'))
                return true;
        foreach (var r in _relative)
            if (fullPath.EndsWith(r, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>Reparse-Tags, hinter denen echte Daten liegen, die sich wie eine normale Datei lesen lassen.
    /// Alles andere mit dem Attribut ReparsePoint ist eine Verknüpfung (Junction, Symlink, App-Alias) oder eine
    /// Sonderdatei und wird nicht gesichert – sonst entstünden Schleifen und doppelte Daten.</summary>
    public static bool HoldsData(uint tag) =>
        (tag & 0xFFFF0FFF) == 0x9000001A   // IO_REPARSE_TAG_CLOUD, CLOUD_1 … CLOUD_F (OneDrive und andere Sync-Dienste)
        || tag is 0x80000017                // WOF: mit „compact /EXE“ oder CompactOS komprimierte Datei
            or 0x80000013                   // Deduplizierung (Windows Server)
            or 0x9000001C                   // ProjFS (z. B. VFS for Git)
            or 0x80000007                   // SIS
            or 0xC0000004 or 0x80000006;    // HSM (Archivspeicher)

    /// <summary>Einfache Platzhalter: * beliebig viele Zeichen, ? genau eines; Groß-/Kleinschreibung egal.</summary>
    public static bool Wildcard(string text, string pattern)
    {
        int t = 0, p = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || char.ToLowerInvariant(pattern[p]) == char.ToLowerInvariant(text[t]))) { t++; p++; }
            else if (p < pattern.Length && pattern[p] == '*') { star = p++; mark = t; }
            else if (star >= 0) { p = star + 1; t = ++mark; }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }
}
