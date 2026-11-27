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
        // Was Windows nicht lesen kann (BitLocker-gesperrt, Linux, beschädigt), könnte ebenso Backups oder andere Daten tragen.
        if (d.UnreadablePartitions > 0) return Loc.T("enthält Partitionen, die Windows nicht lesen kann", "holds partitions Windows cannot read");
        if (d.Volumes.Any(v => v.Mounts.Any(HoldsBackups))) return Loc.T("enthält Backups", "holds backups");
        return null;
    }

    /// <summary>Liegt hier oder bis zu drei Ordner tiefer eine Ablage von TimeBackupBox?</summary>
    public static bool HoldsBackups(string root) => FindStores(root, 3).Any();

    /// <summary>Ablagen („TimeBackupBox.backupdb“) unter einem Laufwerk, höchstens <paramref name="depth"/> Ordner tief.
    /// Windows-, Programm- und Systemordner werden übersprungen (dort liegt nie ein Backup, und sie sind riesig).</summary>
    public static IEnumerable<string> FindStores(string root, int depth)
    {
        var level = new List<string> { root };
        for (var d = 0; d <= depth && level.Count > 0; d++)
        {
            var next = new List<string>();
            foreach (var dir in level)
            {
                foreach (var name in new[] { BackupStore.DbName, BackupStore.LegacyDbName })
                {
                    var store = Path.Combine(dir, name);
                    if (Directory.Exists(store)) yield return store;
                }
                if (d == depth) continue;
                try
                {
                    foreach (var sub in new DirectoryInfo(dir).EnumerateDirectories())
                    {
                        if ((sub.Attributes & (FileAttributes.ReparsePoint | FileAttributes.System)) != 0) continue;
                        if (sub.Name.Equals(BackupStore.DbName, StringComparison.OrdinalIgnoreCase) || Skipped.Contains(sub.Name)) continue;
                        next.Add(sub.FullName);
                    }
                }
                catch { } // nicht lesbar
            }
            level = next;
        }
    }

    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase)
        { "Windows", "Program Files", "Program Files (x86)", "ProgramData", "Users", "$Recycle.Bin", "System Volume Information", "Recovery" };
}
