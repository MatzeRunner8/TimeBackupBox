namespace TimeBackupBox.Core;

/// <summary>Regeln für den Rettungsstick, gemeinsam für die App (Auswahl) und das Rettungsprogramm (das ihn erstellt).</summary>
public static class RescueMedia
{
    public const string ExeName = "TimeBackupBox-Rescue.exe";
    /// <summary>Liegt in der Wurzel jedes Rettungssticks (Kurzanleitung und Erkennungszeichen).</summary>
    public const string Marker = "TimeBackupBox-Rettung.txt";
    /// <summary>Unverändertes WinRE-Abbild auf dem Stick: die Wiederherstellung legt es ins zurückgeschriebene Windows,
    /// damit es danach wieder eine Windows-Wiederherstellungsumgebung hat.</summary>
    public const string WinReCopy = @"sources\winre.wim";
    /// <summary>Platz für Startdateien, das angepasste und das unveränderte WinRE-Abbild (je knapp 1 GB).</summary>
    public const long MinSize = 3_500_000_000; // als „4 GB“ verkaufte Sticks haben meist 3,7 bis 4 Milliarden Byte

    /// <summary>Warum ein Datenträger nicht zum Rettungsstick werden darf (er wird dabei vollständig gelöscht), sonst null.</summary>
    /// <param name="blocked">weitere gesperrte Datenträger, etwa der mit dem eingestellten Backup-Ziel</param>
    /// <param name="anyBus">auch eingebaute Platten zulassen – nur für den Test in einer VM, deren Platten nie als USB gelten</param>
    public static string? Unsuitable(DiskInfo d, IEnumerable<int>? blocked = null, bool anyBus = false)
    {
        // Erst die schnellen Prüfungen, zuletzt die Suche nach Backups (die liest Ordner).
        if (Disks.DisksOf(Environment.SystemDirectory).Contains(d.Number)) return Loc.T("enthält das laufende Windows", "holds the running Windows");
        if (blocked?.Contains(d.Number) == true) return Loc.T("enthält Backups", "holds backups");
        if (!anyBus && !(d.IsUsb || d.Removable || d.BusType is 12 or 13 || d.IsVirtual)) return Loc.T("kein USB-Stick oder Wechseldatenträger", "not a USB drive or removable disk");
        if (d.Size < MinSize) return Loc.T("zu klein (mindestens 4 GB)", "too small (at least 4 GB)");
        if (d.DataPartitions < 0) return Loc.T("Partitionstabelle nicht lesbar – unbekannt, was darauf liegt", "partition table not readable – unknown what it holds");
        // Was Windows nicht lesen kann (BitLocker-gesperrt, Linux, beschädigt), könnte ebenso Backups oder andere Daten tragen.
        if (d.UnreadablePartitions > 0) return Loc.T("enthält Partitionen, die Windows nicht lesen kann", "holds partitions Windows cannot read");
        foreach (var mount in d.Volumes.SelectMany(v => v.Mounts))
        {
            var scan = Scan(mount, StickDepth, thorough: true);
            if (scan.Stores.Count > 0) return Loc.T("enthält Backups", "holds backups");
            // Ohne vollständige Suche keine Aussage „keine Backups“: lieber ablehnen als eine Ablage löschen.
            if (!scan.Complete) return Loc.T("ließ sich nicht vollständig nach Backups durchsuchen", "could not be searched completely for backups");
        }
        return null;
    }

    /// <summary>So tief wird ein Stick-Kandidat durchsucht (Sticks sind klein, die Suche ist schnell).</summary>
    public const int StickDepth = 12;

    /// <summary>So tief sucht die Rettung auf jedem Laufwerk (registrierte Ablagen findet sie in jeder Tiefe).</summary>
    public const int SearchDepth = 3;

    /// <summary>Hier merkt sich TimeBackupBox in der Wurzel eines Laufwerks, wo seine Ablagen liegen (versteckte Textdatei,
    /// eine Zeile je Ablage, relativ zur Wurzel). So findet die Rettung auch Ablagen tief in Unterordnern.</summary>
    public const string RegistryFile = "TimeBackupBox.stores";

    /// <summary>Ergebnis einer Suche: gefundene Ablagen, und ob wirklich alles durchsucht wurde (sonst kann eine Ablage
    /// tiefer oder in einem nicht lesbaren Ordner liegen).</summary>
    public sealed record StoreScan(List<string> Stores, bool Complete);

    /// <summary>Liegt hier eine Ablage von TimeBackupBox (registriert oder bis zu drei Ordner tief)?</summary>
    public static bool HoldsBackups(string root) => Scan(root, SearchDepth).Stores.Count > 0;

    /// <summary>Ablagen („TimeBackupBox.backupdb“) unter einem Laufwerk, höchstens <paramref name="depth"/> Ordner tief.</summary>
    public static IEnumerable<string> FindStores(string root, int depth) => Scan(root, depth).Stores;

    /// <summary>Sucht Ablagen: erst die in der Wurzel registrierten, dann höchstens <paramref name="depth"/> Ordner tief.
    /// Schnell (zum Finden der Sicherungen): Windows-, Programm- und Systemordner werden übersprungen (dort liegt nie ein
    /// Backup, und sie sind riesig); in „Users“ werden die Profile ohne AppData durchsucht.
    /// Gründlich (<paramref name="thorough"/>, bevor ein Datenträger gelöscht wird): jeder Ordner außer Verknüpfungen.</summary>
    public static StoreScan Scan(string root, int depth, bool thorough = false)
    {
        var stores = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string store)
        {
            if (seen.Add(Path.GetFullPath(store))) stores.Add(store);
        }
        foreach (var registered in Registered(root)) Add(registered);
        var complete = true;
        var level = new List<(string Dir, bool InUsers)> { (root, false) };
        for (var d = 0; d <= depth && level.Count > 0; d++)
        {
            var next = new List<(string, bool)>();
            foreach (var (dir, inUsers) in level)
            {
                foreach (var name in new[] { BackupStore.DbName, BackupStore.LegacyDbName })
                {
                    var store = Path.Combine(dir, name);
                    if (Directory.Exists(store)) Add(store);
                }
                try
                {
                    foreach (var sub in new DirectoryInfo(dir).EnumerateDirectories("*", new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = 0 }))
                    {
                        if ((sub.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if (sub.Name.Equals(BackupStore.DbName, StringComparison.OrdinalIgnoreCase) || sub.Name.Equals(BackupStore.LegacyDbName, StringComparison.OrdinalIgnoreCase)) continue;
                        var users = d == 0 && sub.Name.Equals("Users", StringComparison.OrdinalIgnoreCase);
                        if (!thorough)
                        {
                            if ((sub.Attributes & FileAttributes.System) != 0) continue;
                            if (d == 0 && !users && Skipped.Contains(sub.Name)) continue;
                            if (inUsers && sub.Name.Equals("AppData", StringComparison.OrdinalIgnoreCase)) continue;
                        }
                        if (d == depth) { complete = false; break; } // darunter wird nicht mehr gesucht
                        next.Add((sub.FullName, inUsers || users));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { complete = false; }
            }
            level = next;
        }
        return new StoreScan(stores, complete);
    }

    /// <summary>Größte Registrierungsdatei, die gelesen wird (eine Zeile je Ablage).</summary>
    private const int MaxRegistry = 64 * 1024;

    /// <summary>Die in der Wurzel eines Laufwerks registrierten Ablagen, soweit es sie noch gibt.</summary>
    private static IEnumerable<string> Registered(string root)
    {
        string? text;
        try { text = FileOps.ReadPlainFile(Path.Combine(root, RegistryFile), MaxRegistry); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
        if (text == null) yield break;
        foreach (var line in text.Split('\n'))
        {
            var rel = line.Trim().TrimStart('\\');
            if (rel.Length == 0 || rel.Split('\\', '/').Contains("..") || Path.IsPathRooted(rel)) continue;
            var store = Path.Combine(root, rel);
            if (Directory.Exists(store)) yield return store;
        }
    }

    /// <summary>Wurzel des Laufwerks, auf dem ein Ordner liegt (auch bei Laufwerken, die als Ordner eingehängt sind).</summary>
    private static string? VolumeRoot(string path)
    {
        if (path.StartsWith(@"\\")) return null;
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        // Eingehängte Laufwerke: der tiefste Ordner auf dem Weg, der ein Einhängepunkt ist.
        for (var dir = full; dir != null && dir.Length > (root?.Length ?? 0); dir = Path.GetDirectoryName(dir))
        {
            try
            {
                var di = new DirectoryInfo(dir);
                if (di.Exists && (di.Attributes & FileAttributes.ReparsePoint) != 0 && FileOps.ReparseTag(dir) == 0xA0000003 && di.LinkTarget?.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) == true)
                    return Path.TrimEndingDirectorySeparator(dir) + "\\";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return root;
    }

    /// <summary>Würde die Rettung eine Ablage in diesem Ziel finden (registriert oder flach genug)?</summary>
    /// <param name="volumeRoot">Wurzel, von der aus gesucht wird (sonst die des Laufwerks)</param>
    public static bool Findable(string destination, string? volumeRoot = null)
    {
        if ((volumeRoot ?? VolumeRoot(destination)) is not { } root) return true; // Netzwerkziel: dort gibt es keine Systemsicherung zu retten
        var store = Path.Combine(Path.GetFullPath(destination), BackupStore.DbName);
        // Gibt es die Ablage schon, zählt nur, ob die Suche sie wirklich findet; sonst, ob sie dort zu finden sein wird.
        return Directory.Exists(store)
            ? Scan(root, SearchDepth).Stores.Any(s => Path.GetFullPath(s).Equals(store, StringComparison.OrdinalIgnoreCase))
            : IsShallow(root, store);
    }

    /// <summary>Würde die schnelle Suche eine (noch nicht angelegte) Ablage hier finden? Dieselben Regeln wie <see cref="Scan"/>.</summary>
    private static bool IsShallow(string root, string store)
    {
        var rel = Path.GetRelativePath(root, store).Split('\\', StringSplitOptions.RemoveEmptyEntries);
        // Die Ablage selbst steht höchstens auf Ebene SearchDepth (Wurzel = 0), außerhalb der übersprungenen Ordner.
        if (rel.Length > SearchDepth + 1) return false;
        if (rel.Length > 1 && Skipped.Contains(rel[0]) && !rel[0].Equals("Users", StringComparison.OrdinalIgnoreCase)) return false;
        if (rel.Length > 2 && rel[0].Equals("Users", StringComparison.OrdinalIgnoreCase)
            && rel[1..^1].Contains("AppData", StringComparer.OrdinalIgnoreCase)) return false;
        // Ordner mit dem Attribut „System“ überspringt die Suche.
        var dir = root;
        foreach (var part in rel[..^1])
        {
            dir = Path.Combine(dir, part);
            try { if (Directory.Exists(dir) && (File.GetAttributes(dir) & FileAttributes.System) != 0) return false; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return true;
    }

    /// <summary>Ablage in der Wurzel ihres Laufwerks registrieren (bestmöglich). true, wenn sie danach registriert ist.
    /// Folgt keiner Verknüpfung: eine dort liegende Verknüpfung wird weder gelesen noch beschrieben.</summary>
    /// <param name="volumeRoot">Wurzel, in der die Liste liegt (sonst die des Laufwerks)</param>
    /// <param name="driveRootOnly">nur in die Wurzel eines Laufwerksbuchstabens schreiben (für den Dienst mit Systemrechten:
    /// ein Einhängeordner könnte eine Junction sein, die ein Benutzer auf ein anderes Laufwerk wie C: gelegt hat)</param>
    public static bool Register(string destination, string? volumeRoot = null, bool driveRootOnly = false)
    {
        try
        {
            if ((volumeRoot ?? VolumeRoot(destination)) is not { } root) return false;
            var full = Path.GetFullPath(destination);
            if (driveRootOnly && !Path.TrimEndingDirectorySeparator(root).Equals(Path.TrimEndingDirectorySeparator(Path.GetPathRoot(full) ?? ""), StringComparison.OrdinalIgnoreCase))
                return false;
            var store = Path.Combine(full, BackupStore.DbName);
            var rel = Path.GetRelativePath(root, store);
            if (rel.StartsWith("..") || Path.IsPathRooted(rel)) return false;
            var file = Path.Combine(root, RegistryFile);
            List<string> lines = [];
            if (File.Exists(file) || Directory.Exists(file))
            {
                // Nicht lesbar, eine Verknüpfung oder mit weiteren Namen: nichts überschreiben, was nicht eindeutig die eigene Liste ist.
                if (FileOps.ReadPlainFile(file, MaxRegistry) is not { } text) return false;
                lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            }
            if (lines.Contains(rel, StringComparer.OrdinalIgnoreCase)) return true;
            lines.Add(rel);
            FileOps.ReplacePlainFile(file, lines, FileAttributes.Hidden);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase)
        { "Windows", "Program Files", "Program Files (x86)", "ProgramData", "Users", "$Recycle.Bin", "System Volume Information", "Recovery" };
}
