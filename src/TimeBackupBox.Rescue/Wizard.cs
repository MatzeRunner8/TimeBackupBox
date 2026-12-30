using Microsoft.Win32;
using TimeBackupBox.Core;

namespace TimeBackupBox.Rescue;

/// <summary>Eine gefundene Systemsicherung.</summary>
internal sealed record Found(string Snapshot, string Machine, DateTime Date, string Drive, string Label)
{
    public string Describe() => $"{Machine}  –  {Loc.Date(Date)}  –  {Drive} {Label}".TrimEnd();
}

/// <summary>Der Assistent im Rettungssystem: Sicherung wählen, Ziel-Datenträger wählen und doppelt bestätigen,
/// partitionieren, alles zurückschreiben, startfähig machen.</summary>
internal sealed partial class Wizard(bool test, int? presetDisk = null)
{
    private static readonly bool InWinPe = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\MiniNT") != null;
    private const string HiveKey = "TBB_RESTORED";
    private int _warnings;

    public int Run()
    {
        Ui.Title($"TimeBackupBox – {Loc.T("Rettung", "Rescue")} {Program.Version} – Alpha");
        if (!InWinPe && !test)
        {
            Ui.Warn(Loc.T("Dieses Programm läuft auf dem Rettungsstick. Den Stick erstellst du in TimeBackupBox unter „Gesicherte Ordner“.",
                          "This program runs on the rescue drive. You create the drive in TimeBackupBox under “Backed-up folders”."));
            Ui.Info(Loc.T("Nur anzeigen, was gefunden würde: TimeBackupBox-Rescue.exe --list", "Just show what would be found: TimeBackupBox-Rescue.exe --list"));
            return 2;
        }
        if (!InWinPe) return RestoreFlow() ? 0 : 1;

        var drive = Environment.GetEnvironmentVariable("SystemDrive") ?? "X:";
        while (true)
        {
            Ui.Info();
            Ui.Info("  [1] " + Loc.T("System aus einer Sicherung wiederherstellen", "Restore the system from a backup"));
            Ui.Info("  [2] " + Loc.T("Verschlüsseltes Laufwerk entsperren (BitLocker)", "Unlock an encrypted drive (BitLocker)"));
            Ui.Info("  [3] " + Loc.T("Windows-Wiederherstellung (Starthilfe, Systemwiederherstellung …)", "Windows Recovery (Startup Repair, System Restore …)"));
            Ui.Info("  [4] " + Loc.T("Eingabeaufforderung", "Command prompt"));
            Ui.Info("  [5] " + Loc.T("Neu starten", "Restart"));
            Ui.Info("  [6] " + Loc.T("Ausschalten", "Shut down"));
            switch (Ui.Choose(Loc.T("Auswahl", "Choice"), [1, 2, 3, 4, 5, 6], null, cancel: false))
            {
                case 1:
                    if (RestoreFlow())
                    {
                        Ui.Ask(Loc.T("Enter = neu starten", "Enter = restart"));
                        Shell.Run("wpeutil.exe", "reboot");
                    }
                    break;
                case 2: Unlock(); break;
                case 3: Shell.Interactive(Path.Combine(drive + "\\", @"sources\recovery\recenv.exe")); break;
                case 4: Shell.Interactive(Path.Combine(Environment.SystemDirectory, "cmd.exe")); break;
                case 5: Shell.Run("wpeutil.exe", "reboot"); break;
                case 6: Shell.Run("wpeutil.exe", "shutdown"); break;
                case null: return 0; // Eingabe zu Ende
            }
        }
    }

    /// <summary>„--list“: nur zeigen, was gefunden wird.</summary>
    public static void List()
    {
        Ui.Title($"TimeBackupBox – {Loc.T("Rettung", "Rescue")} {Program.Version} – Alpha");
        Ui.Info(Loc.T("Systemsicherungen:", "System backups:"));
        var found = FindBackups();
        foreach (var f in found.Take(20)) Ui.Info("  " + f.Describe() + "   " + f.Snapshot);
        if (found.Count == 0) Ui.Info(Loc.T("  keine", "  none"));
        Ui.Info(Loc.T("Datenträger:", "Disks:"));
        foreach (var d in Disks.List()) Ui.Info("  " + d.Describe());
        Ui.Info(Loc.T("Firmware: ", "Firmware: ") + (Disks.IsUefi() ? "UEFI" : "BIOS") + (InWinPe ? Loc.T(", Rettungssystem", ", recovery environment") : ""));
    }

    /// <summary>Von Hand angegebene Ordner, in denen zusätzlich gesucht wird.</summary>
    private static readonly List<string> ExtraPlaces = [];

    /// <summary>Systemsicherungen auf allen Laufwerken (registrierte Ablagen und bis drei Ordner tief) und in von Hand
    /// angegebenen Ordnern, neueste zuerst.</summary>
    public static List<Found> FindBackups()
    {
        var list = new List<Found>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Collect(IEnumerable<string> stores, string drive, string label)
        {
            foreach (var db in stores)
                foreach (var machine in Directory.EnumerateDirectories(db))
                    foreach (var snap in Directory.EnumerateDirectories(machine))
                        if (BackupStore.ParseName(Path.GetFileName(snap)) is { } date && SystemRestore.IsSystemBackup(snap) && seen.Add(Path.GetFullPath(snap)))
                            list.Add(new Found(snap, Path.GetFileName(machine), date, drive, label));
        }
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady || d.DriveType is DriveType.CDRom or DriveType.NoRootDirectory or DriveType.Ram) continue;
                Collect(RescueMedia.FindStores(d.RootDirectory.FullName, RescueMedia.SearchDepth), d.RootDirectory.FullName, d.VolumeLabel);
            }
            catch { } // Laufwerk nicht lesbar
        }
        foreach (var place in ExtraPlaces)
        {
            try { Collect(RescueMedia.FindStores(place, 8), Path.GetPathRoot(place) ?? place, place); }
            catch { }
        }
        return list.OrderByDescending(f => f.Date).ToList();
    }

    /// <summary>BitLocker-gesperrte Laufwerke (etwa das Backup-Laufwerk) mit Kennwort oder Wiederherstellungsschlüssel öffnen.</summary>
    private static void Unlock()
    {
        var locked = Disks.Volumes().Where(v => v.Letter.Length > 0 && v.FileSystem.Length == 0).ToList();
        if (locked.Count == 0)
        {
            Ui.Info(Loc.T("Kein gesperrtes Laufwerk gefunden.", "No locked drive found."));
            return;
        }
        for (var i = 0; i < locked.Count; i++) Ui.Info($"  [{i + 1}] {locked[i].Letter} ({Loc.Size(locked[i].Size)})");
        if (Ui.Choose(Loc.T("Welches Laufwerk entsperren?", "Unlock which drive?"), Enumerable.Range(1, locked.Count).ToList(), 1) is not { } pick) return;
        var letter = locked[pick - 1].Letter.TrimEnd('\\');
        Ui.Info("  [1] " + Loc.T("Kennwort", "Password") + "    [2] " + Loc.T("Wiederherstellungsschlüssel (48 Ziffern)", "Recovery key (48 digits)"));
        switch (Ui.Choose(Loc.T("Womit?", "With what?"), [1, 2], 1))
        {
            case 1: Shell.Interactive(Path.Combine(Environment.SystemDirectory, "manage-bde.exe"), $"-unlock {letter} -password"); break;
            case 2:
                // Der Schlüssel landet weder im Protokoll (das auf dem Stick und im wiederhergestellten Windows liegt) noch auf dem Schirm.
                var key = Ui.Ask(Loc.T("Wiederherstellungsschlüssel:", "Recovery key:"), secret: true)?.Replace(" ", "");
                if (string.IsNullOrEmpty(key)) return;
                var (code, output) = Shell.Run("manage-bde.exe", $"-unlock {letter} -RecoveryPassword {key}", logged: $"-unlock {letter} -RecoveryPassword ******");
                if (code == 0) Ui.Ok(Loc.T("Entsperrt.", "Unlocked.")); else Ui.Error(Shell.Tail(output, 3));
                break;
        }
    }

    private bool RestoreFlow()
    {
        // 1. Sicherung
        List<Found> found;
        while (true)
        {
            Ui.Step(Loc.T("Suche Systemsicherungen auf allen Laufwerken …", "Searching all drives for system backups …"));
            found = FindBackups();
            if (found.Count > 0) break;
            Ui.Warn(Loc.T("Keine Systemsicherung gefunden. Ist das Backup-Laufwerk angeschlossen? (USB-Laufwerke brauchen nach dem Einstecken ein paar Sekunden.)",
                          "No system backup found. Is the backup drive connected? (USB drives need a few seconds after plugging in.)"));
            Ui.Info("  [1] " + Loc.T("Neu suchen", "Search again") + "    [2] " + Loc.T("Verschlüsseltes Laufwerk entsperren (BitLocker)", "Unlock an encrypted drive (BitLocker)")
                    + "    [3] " + Loc.T("In einem Ordner suchen", "Search a folder"));
            var again = Ui.Choose(Loc.T("Auswahl", "Choice"), [1, 2, 3], 1);
            if (again == null) return false;
            if (again == 2) Unlock();
            if (again == 3 && Ui.Ask(Loc.T("Ordner (etwa E:\\Sicherungen\\Büro):", "Folder (e.g. E:\\Backups\\Office):"))?.Trim().Trim('"') is { Length: > 2 } place)
            {
                if (Directory.Exists(place)) ExtraPlaces.Add(Path.GetFullPath(place));
                else Ui.Warn(Loc.T("Diesen Ordner gibt es nicht.", "That folder does not exist."));
            }
        }
        if (PickBackup(found) is not { } backup) return false;

        // 2. Quelle (bei mehreren gesicherten Laufwerken; Windows liegt in „C“)
        var roots = SystemRestore.Roots(backup.Snapshot);
        var root = roots.FirstOrDefault(r => r.Equals("C", StringComparison.OrdinalIgnoreCase)) ?? roots.FirstOrDefault();
        if (roots.Count > 1)
        {
            Ui.Info(Loc.T("Diese Sicherung enthält mehrere Laufwerke:", "This backup holds several drives:"));
            for (var i = 0; i < roots.Count; i++) Ui.Info($"  [{i + 1}] {roots[i]}:");
            if (Ui.Choose(Loc.T("Welches wiederherstellen?", "Which one to restore?"), Enumerable.Range(1, roots.Count).ToList(), roots.IndexOf(root!) + 1) is not { } r) return false;
            root = roots[r - 1];
        }
        if (root == null || !File.Exists(Path.Combine(backup.Snapshot, root, SystemRestore.SystemHive)))
        {
            Ui.Error(Loc.T($"In „{root}“ liegt kein Windows. Startfähig wiederherstellen lässt sich nur das Windows-Laufwerk.",
                           $"“{root}” holds no Windows. Only the Windows drive can be restored bootable."));
            return false;
        }
        // Vollständig prüfen, bevor ein Datenträger gewählt wird: eine beschädigte oder unvollständige Sicherung darf
        // nie dazu führen, dass ein Datenträger gelöscht wird.
        Ui.Step(Loc.T("Sicherung wird geprüft …", "Checking the backup …"));
        RestoreSource source;
        try { source = SystemRestore.Validate(backup.Snapshot, root); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Ui.Error(Loc.T("Diese Sicherung lässt sich nicht wiederherstellen: ", "This backup cannot be restored: ") + ex.Message);
            Ui.Info(Loc.T("Nichts wurde verändert. Wähle eine andere (ältere) Sicherung.", "Nothing was changed. Choose another (older) backup."));
            return false;
        }
        Ui.Info(Loc.T($"  in Ordnung – {source.Entries:N0} Einträge", $"  fine – {source.Entries:N0} entries"));

        // 3. Größe
        Ui.Step(Loc.T("Größe wird ermittelt …", "Measuring size …"));
        var (files, bytes) = SystemRestore.Measure(backup.Snapshot, root);
        var needed = bytes + bytes / 10 + 3_000_000_000L;
        Ui.Info(Loc.T($"  {files:N0} Dateien, {Loc.Size(bytes)} – das Ziel braucht mindestens {Loc.Size(needed)}.",
                      $"  {files:N0} files, {Loc.Size(bytes)} – the target needs at least {Loc.Size(needed)}."));

        // 4. Ziel-Datenträger
        var disks = Disks.List();
        var blocked = Blocked(found);
        Ui.Info();
        Ui.Info(Loc.T("Datenträger:", "Disks:"));
        var choices = new List<DiskInfo>();
        var sourceDisks = Disks.DisksOf(backup.Snapshot);
        foreach (var d in disks)
        {
            var why = blocked.TryGetValue(d.Number, out var b) ? b
                : sourceDisks.Contains(d.Number) ? Loc.T("Backups", "backups")
                : d.DataPartitions < 0 ? Loc.T("Partitionstabelle nicht lesbar", "partition table not readable")
                : Disks.Ambiguous(d, disks) ? Loc.T("nicht eindeutig erkennbar – ein baugleicher Datenträger steckt ebenfalls", "not uniquely identifiable – an identical disk is attached too")
                : d.Size < needed ? Loc.T("zu klein", "too small") : null;
            if (why != null) { Ui.Info($"   –   {d.Describe()}   ({why} – {Loc.T("nicht wählbar", "not selectable")})"); continue; }
            choices.Add(d);
            Ui.Info($"  [{choices.Count}] {d.Describe()}");
        }
        if (choices.Count == 0)
        {
            Ui.Error(Loc.T("Kein passender Datenträger. Der Ziel-Datenträger muss groß genug sein und darf weder Backups noch den Rettungsstick enthalten.",
                           "No suitable disk. The target disk must be large enough and must hold neither backups nor the rescue drive."));
            return false;
        }
        DiskInfo target;
        if (presetDisk is { } preset)
        {
            target = choices.FirstOrDefault(d => d.Number == preset) ?? throw new InvalidOperationException($"--target-disk {preset} ist nicht wählbar");
        }
        else
        {
            if (Ui.Choose(Loc.T("Auf welchen Datenträger wiederherstellen?", "Restore to which disk?"), Enumerable.Range(1, choices.Count).ToList(), null) is not { } choice) return false;
            target = choices[choice - 1];
        }

        // 5. Bestätigen
        Ui.Info();
        Ui.Warn(Loc.T($"ACHTUNG: Datenträger {target.Describe()} wird vollständig gelöscht.", $"WARNING: disk {target.Describe()} will be erased completely."));
        if (target.DataPartitions > 0) Ui.Warn(Loc.T("Auf ihm liegen Partitionen mit Daten – sie gehen verloren.", "It holds partitions with data – they will be lost."));
        // Gründlich, auch tief und in System- und Programmordnern: so fallen auch Ablagen älterer Versionen auf, die nirgends
        // registriert sind. Liegt dort eine, wird nicht gelöscht.
        if (target.Volumes.Count > 0) Ui.Step(Loc.T("Datenträger wird nach Backups durchsucht …", "Searching the disk for backups …"));
        var scans = target.Volumes.SelectMany(v => v.Mounts).Select(m => RescueMedia.Scan(m, RescueMedia.StickDepth, thorough: true)).ToList();
        if (scans.SelectMany(s => s.Stores).FirstOrDefault() is { } hit)
        {
            Ui.Error(Loc.T($"Auf diesem Datenträger liegen Backups ({hit}) – er wird nicht gelöscht. Bitte einen anderen Datenträger wählen.",
                           $"This disk holds backups ({hit}) – it will not be erased. Please choose another disk."));
            return false;
        }
        if (target.UnreadablePartitions > 0)
            Ui.Warn(Loc.T("Er hat Partitionen, die sich nicht lesen lassen (verschlüsselt oder fremdes Dateisystem). Liegen dort Backups, gehen sie verloren.",
                          "It has partitions that cannot be read (encrypted or a foreign file system). Any backups there will be lost."));
        if (scans.Any(s => !s.Complete))
            Ui.Warn(Loc.T("Er ließ sich nicht vollständig nach Backups durchsuchen (sehr tiefe oder nicht lesbare Ordner). Liegen dort Backups, gehen sie verloren.",
                          "It could not be searched completely for backups (very deep or unreadable folders). Any backups there will be lost."));
        Ui.Warn(Loc.T($"Danach kommt dorthin das Windows aus der Sicherung {Loc.From(backup.Date)} ({backup.Machine}).",
                      $"Then the Windows from the backup {Loc.From(backup.Date)} ({backup.Machine}) goes there."));
        if (Ui.Ask(Loc.T($"Zur Bestätigung die Datenträgernummer {target.Number} eingeben (alles andere bricht ab):",
                         $"To confirm, enter the disk number {target.Number} (anything else cancels):")) != target.Number.ToString())
        {
            Ui.Info(Loc.T("Abgebrochen – nichts wurde verändert.", "Cancelled – nothing was changed."));
            return false;
        }

        // 6. Ausführen
        var started = DateTime.Now;
        string? windows = null;
        _warnings = 0;
        try
        {
            // Unmittelbar vor dem Löschen: ist die Sicherung noch da und unverändert, steckt unter der Nummer eindeutig noch
            // derselbe Datenträger, und ist er weiterhin frei?
            var uefi = Disks.IsUefi();
            var volumeId = SystemRunner.VolumeIdIn(backup.Snapshot, root);
            var (win, system, cloned) = RestoreGate.Wipe(source, target, Disks.List, Blocked(FindBackups()).Keys.ToList(), Disks.DisksOf(backup.Snapshot), d =>
            {
                Ui.Step(Loc.T($"Datenträger wird eingerichtet ({(uefi ? "UEFI/GPT" : "BIOS/MBR")}) …", $"Setting up the disk ({(uefi ? "UEFI/GPT" : "BIOS/MBR")}) …"));
                return Partition(d.Number, uefi, volumeId);
            });
            windows = win;
            // Kurze 8.3-Namen: beim Anlegen aus (NTFS soll keine erfinden), zum Setzen der gesicherten an, danach wie im Original.
            SetShortNameCreation(windows, enabled: false);

            Ui.Step(Loc.T("Dateien werden zurückgeschrieben …", "Writing files back …"));
            var report = new SystemRestore(backup.Snapshot, root, windows, Ui.Log.Add) { EnableShortNames = () => SetShortNameCreation(windows, enabled: true) }
                .Run(progress: new ConsoleProgress(), bytesTotal: bytes);
            var originalDisabled = SystemRunner.ShortNamesDisabledIn(backup.Snapshot, root);
            SetShortNameCreation(windows, enabled: originalDisabled == false);
            Ui.Log.Add($"8.3-Namen auf dem neuen Laufwerk: {(originalDisabled == false ? "an" : "aus")} (Original: {originalDisabled?.ToString() ?? "unbekannt"})");
            Ui.EndProgress();
            Ui.Info(Loc.T($"  {report.Files:N0} Dateien ({Loc.Size(report.Bytes)}), {report.Links:N0} Hardlinks, {report.Reparse:N0} Verknüpfungen, {report.ShortNames:N0} Kurznamen, {report.ProblemCount:N0} Probleme",
                          $"  {report.Files:N0} files ({Loc.Size(report.Bytes)}), {report.Links:N0} hard links, {report.Reparse:N0} links, {report.ShortNames:N0} short names, {report.ProblemCount:N0} problems"));
            foreach (var p in report.Problems.Take(10)) Ui.Warn("  " + p);
            _warnings += report.ProblemCount;

            Ui.Step(Loc.T("Windows wird startfähig gemacht …", "Making Windows bootable …"));
            FixRegistry(windows, root, letterDone: cloned);
            RestoreWinRe(windows);
            MakeBootable(windows, system, uefi, backup.Snapshot);

            // Erst wenn alles auf dem Datenträger steht, „Fertig“ melden: wer danach ausschaltet (oder wenn der Strom ausfällt),
            // verlöre sonst, was Windows noch im Speicher hält – zuletzt geschrieben sind WinRE, Zeiten, Rechte und Startdateien.
            Ui.Step(Loc.T("Daten werden auf den Datenträger geschrieben …", "Writing data to the disk …"));
            foreach (var volume in new[] { windows, system }.OfType<string>())
                if (!FileOps.FlushVolume(volume))
                {
                    Ui.Warn(Loc.T($"Nicht sicher, dass alles auf {volume} geschrieben ist – bitte mit Enter neu starten, nicht ausschalten.",
                                  $"Not sure that everything on {volume} is written – please restart with Enter, do not switch off."));
                    _warnings++;
                }

            var duration = (DateTime.Now - started).ToString(@"hh\:mm\:ss");
            if (_warnings == 0) Ui.Ok(Loc.T($"Fertig nach {duration}. Windows ist wiederhergestellt.", $"Done after {duration}. Windows has been restored."));
            else Ui.Warn(Loc.T($"Fertig nach {duration}, mit {_warnings:N0} Warnungen – Einzelheiten im Protokoll.", $"Done after {duration}, with {_warnings:N0} warnings – details in the log."));
            if (InWinPe)
                Ui.Info(Loc.T("Bitte Rettungsstick und Backup-Laufwerk abziehen – beim ersten Start soll Windows nur seinen eigenen Datenträger sehen.",
                              "Please unplug the rescue drive and the backup drive – on first start Windows should only see its own disk."));
            return true;
        }
        catch (Exception ex)
        {
            Ui.EndProgress();
            Ui.Error(Loc.T("Wiederherstellung fehlgeschlagen: ", "Restore failed: ") + ex.Message);
            return false;
        }
        finally { SaveLog(windows); }
    }

    /// <summary>Sicherung wählen: erst den PC (bei mehreren), dann seine Sicherungen seitenweise, neueste zuerst.</summary>
    private static Found? PickBackup(List<Found> found)
    {
        var machines = found.Select(f => f.Machine).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var list = found;
        if (machines.Count > 1)
        {
            Ui.Info();
            for (var i = 0; i < machines.Count; i++)
                Ui.Info($"  [{i + 1}] {machines[i]}  ({found.Count(f => f.Machine.Equals(machines[i], StringComparison.OrdinalIgnoreCase)):N0} {Loc.T("Sicherungen", "backups")})");
            if (Ui.Choose(Loc.T("Welcher PC?", "Which PC?"), Enumerable.Range(1, machines.Count).ToList(), 1) is not { } m) return null;
            list = found.Where(f => f.Machine.Equals(machines[m - 1], StringComparison.OrdinalIgnoreCase)).ToList();
        }
        const int Page = 20;
        for (var start = 0; ;)
        {
            var shown = list.Skip(start).Take(Page).ToList();
            var more = start + Page < list.Count;
            Ui.Info();
            for (var i = 0; i < shown.Count; i++) Ui.Info($"  [{i + 1}] {shown[i].Describe()}");
            if (more) Ui.Info("  [0] " + Loc.T($"Ältere zeigen ({list.Count - start - Page:N0} weitere)", $"Show older ({list.Count - start - Page:N0} more)"));
            var allowed = Enumerable.Range(more ? 0 : 1, shown.Count + (more ? 1 : 0)).ToList();
            if (Ui.Choose(Loc.T("Welche Sicherung?", "Which backup?"), allowed, 1) is not { } pick) return null;
            if (pick == 0) { start += Page; continue; }
            return shown[pick - 1];
        }
    }

    /// <summary>Kurze 8.3-Namen auf dem Volume an- oder abschalten (Gerätesteuerung, sonst fsutil).</summary>
    private static bool SetShortNameCreation(string root, bool enabled)
    {
        if (FileOps.SetShortNamesDisabled(root, !enabled)) return true;
        var (code, output) = Shell.Run("fsutil.exe", $"8dot3name set {root.TrimEnd('\\')} {(enabled ? 0 : 1)}");
        if (code != 0) Ui.Log.Add("fsutil 8dot3name: " + Shell.Tail(output, 2));
        return code == 0;
    }

    private void Warn(string text)
    {
        _warnings++;
        Ui.Warn("  " + text);
    }

    /// <summary>Datenträger, die nie Ziel sein dürfen: alle mit gefundenen Backups, der Rettungsstick und – außerhalb des
    /// Rettungssystems – der mit dem laufenden Windows.</summary>
    private static Dictionary<int, string> Blocked(List<Found> found)
    {
        var blocked = new Dictionary<int, string>();
        foreach (var f in found.Select(f => f.Snapshot).Distinct())
            foreach (var n in Disks.DisksOf(f)) blocked.TryAdd(n, Loc.T("Backups", "backups"));
        foreach (var d in DriveInfo.GetDrives().Where(d => d.IsReady))
            if (RescueMedia.HoldsBackups(d.RootDirectory.FullName))
                foreach (var n in Disks.DisksOf(d.RootDirectory.FullName)) blocked.TryAdd(n, Loc.T("Backups", "backups"));
        foreach (var stick in StickRoots())
            foreach (var n in Disks.DisksOf(stick)) blocked.TryAdd(n, Loc.T("Rettungsstick", "rescue drive"));
        if (!InWinPe) foreach (var n in Disks.DisksOf(Environment.SystemDirectory)) blocked.TryAdd(n, Loc.T("laufendes Windows", "running Windows"));
        return blocked;
    }

    /// <summary>Wurzel des Rettungssticks: das Startlaufwerk des Rettungssystems und jedes Laufwerk mit der Kurzanleitung.</summary>
    private static List<string> StickRoots()
    {
        var roots = new List<string>();
        if (Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control")?.GetValue("PEBootRamdiskSourceDrive") is string boot && boot.Length >= 2)
            roots.Add(boot[..2] + "\\");
        foreach (var d in DriveInfo.GetDrives())
        {
            try { if (d.IsReady && File.Exists(Path.Combine(d.RootDirectory.FullName, RescueMedia.Marker))) roots.Add(d.RootDirectory.FullName); }
            catch { }
        }
        return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Löscht den Datenträger und legt die Partitionen an, wie Windows Setup es tut: UEFI mit EFI-Systempartition,
    /// MSR und Windows; BIOS mit einer aktiven Windows-Partition. Gibt die Wurzeln von Windows und EFI zurück.</summary>
    private (string Windows, string? System, bool Cloned) Partition(int disk, bool uefi, byte[]? originalId)
    {
        var letters = Disks.FreeLetters();
        if (letters.Count < 2) throw new IOException(Loc.T("Keine freien Laufwerksbuchstaben.", "No free drive letters."));
        char w = letters[0], s = letters[1];
        var windows = $"{w}:\\";
        void Run(string script)
        {
            var (code, output) = Shell.Diskpart(script);
            if (code != 0) throw new IOException(Loc.T("Einrichten des Datenträgers fehlgeschlagen (diskpart): ", "Setting up the disk failed (diskpart): ") + Shell.Tail(output));
        }

        // Die neue Windows-Partition bekommt die Kennung der alten: dann erkennt Windows sie über seine Registry
        // (MountedDevices) als sein C: wieder, samt Volume-Kennung – ohne dass die Registry angefasst werden muss.
        // Nur, wenn kein anderer Datenträger dieselbe Kennung trägt (etwa die alte Platte, noch angeschlossen). Der Ziel-
        // Datenträger selbst zählt nicht: Er wird gleich geleert (etwa beim Zurückspielen auf dieselbe Platte).
        if (uefi)
        {
            Guid? clone = null;
            if (originalId is { Length: 24 } && originalId.AsSpan(0, 8).SequenceEqual("DMIO:ID:"u8))
            {
                var guid = new Guid(originalId.AsSpan(8, 16));
                if (!Disks.GptPartitionIds().Any(p => p.Disk != disk && p.Id == guid)) clone = guid;
                else if (test) { clone = Guid.NewGuid(); Ui.Log.Add($"Test: Kennung {guid} ist vergeben (laufendes Windows) – Ersatz {clone}"); }
                else Ui.Log.Add($"Partitionskennung {guid} ist schon vergeben (alte Platte noch angeschlossen?) – Laufwerksbuchstabe über die Registry");
            }
            // diskpart legt beim Umwandeln eines leeren Datenträgers schon selbst eine MSR-Partition an – dann keine zweite.
            // Die Partitionsnummern sind deshalb nicht fest: die Windows-Partition ist mal Nr. 3, mal Nr. 4.
            Run($"select disk {disk}\nclean\nconvert gpt\nexit\n");
            var hasMsr = Disks.GptPartitions(disk).Any(p => p.Type == Disks.GptMsr);
            var head = $"select disk {disk}\ncreate partition efi size=300\nformat quick fs=fat32 label=\"System\"\nassign letter={s}\n" +
                       (hasMsr ? "" : "create partition msr size=16\n") + "create partition primary\n";
            var format = $"format quick fs=ntfs label=\"Windows\"\nassign letter={w}\nexit\n";
            if (clone is { } id)
            {
                Run(head + "exit\n");
                var number = Disks.SetGptPartitionId(disk, id);
                Ui.Log.Add($"Partitionskennung der Windows-Partition: {id} (Partition {number})");
                for (var attempt = 1; ; attempt++)
                {
                    Thread.Sleep(attempt * 1000);
                    var (code, output) = Shell.Diskpart($"rescan\nselect disk {disk}\nselect partition {number}\n" + format);
                    if (code == 0) break;
                    if (attempt == 3) throw new IOException(Loc.T("Einrichten des Datenträgers fehlgeschlagen (diskpart): ", "Setting up the disk failed (diskpart): ") + Shell.Tail(output));
                }
            }
            else Run(head + format);
            if (!Directory.Exists(windows)) throw new IOException(Loc.T("Die neue Windows-Partition ist nicht erreichbar.", "The new Windows partition is not reachable."));
            return (windows, $"{s}:\\", clone != null);
        }

        // BIOS/MBR: Kennung = Datenträgersignatur + Startversatz der Partition.
        var mbr = "";
        var cloned = false;
        if (originalId is { Length: 12 })
        {
            var signature = BitConverter.ToUInt32(originalId, 0);
            var offset = BitConverter.ToInt64(originalId, 4);
            if (!Disks.MbrSignatures().Any(m => m.Disk != disk && m.Signature == signature) && offset >= 1 << 20 && offset % 1024 == 0)
            {
                mbr = $"uniqueid disk id={signature:X8}\n";
                cloned = true;
                Ui.Log.Add($"Datenträgersignatur {signature:X8}, Windows-Partition bei {offset / 1024} KB");
                Run($"select disk {disk}\nclean\nconvert mbr\n{mbr}create partition primary offset={offset / 1024}\nformat quick fs=ntfs label=\"Windows\"\nactive\nassign letter={w}\nexit\n");
            }
        }
        if (!cloned) Run($"select disk {disk}\nclean\nconvert mbr\ncreate partition primary\nformat quick fs=ntfs label=\"Windows\"\nactive\nassign letter={w}\nexit\n");
        if (!Directory.Exists(windows)) throw new IOException(Loc.T("Die neue Windows-Partition ist nicht erreichbar.", "The new Windows partition is not reachable."));
        return (windows, null, cloned);
    }

    /// <summary>Anpassungen in der Registry des zurückgeschriebenen Windows:
    /// – „\DosDevices\C:“ (MountedDevices) zeigt auf die neue Partition, sonst bekäme Windows einen anderen Buchstaben und
    ///   die Anmeldung schlüge fehl. Auch die alte Volume-Kennung („\??\Volume{…}“) wandert mit – an ihr hängen etwa die
    ///   Wiederherstellungspunkte. Alles andere bleibt, damit andere Laufwerke ihre Kennung behalten (TimeBackupBox findet
    ///   so sein Backup-Laufwerk wieder).
    /// – Die Windows-eigenen Treiber für AHCI und NVMe starten mit dem System, damit Windows auch von einer Platte an einem
    ///   anderen Controller-Typ als vorher startet.</summary>
    private void FixRegistry(string windows, string root, bool letterDone)
    {
        using var hive = OfflineHive.Open(Path.Combine(windows, @"Windows\System32\config\SYSTEM"));
        if (hive == null)
        {
            // Aus einer Schattenkopie ist die Registry im Zustand „nach Stromausfall“: Windows bringt sie beim Start selbst in
            // Ordnung, von außen lässt sie sich aber oft nicht öffnen. Mit übernommener Partitionskennung braucht es das nicht.
            if (letterDone) Ui.Log.Add("Registry nicht bearbeitbar – nicht nötig, die Partitionskennung ist übernommen");
            else Warn(Loc.T("Die Registry des wiederhergestellten Windows ließ sich nicht öffnen und die alte Partitionskennung nicht übernehmen – Windows startet womöglich mit einem anderen Laufwerksbuchstaben.",
                            "The restored Windows' registry could not be opened and the old partition ID could not be taken over – Windows may start with a different drive letter."));
            return;
        }
        try
        {
            var id = letterDone ? null : Disks.MountedDevicesId(windows);
            if (!letterDone)
            using (var md = hive.Root.CreateSubKey("MountedDevices", writable: true))
            {
                var name = $@"\DosDevices\{root.ToUpperInvariant()}:";
                var old = md.GetValue(name) as byte[];
                if (id == null) Warn(Loc.T("Kennung der neuen Partition nicht lesbar – der Laufwerksbuchstabe bleibt unverändert.", "ID of the new partition not readable – the drive letter stays unchanged."));
                else
                {
                    md.SetValue(name, id, RegistryValueKind.Binary);
                    var moved = 0;
                    if (old != null)
                        foreach (var v in md.GetValueNames().Where(n => n.StartsWith(@"\??\Volume{", StringComparison.OrdinalIgnoreCase)))
                            if (md.GetValue(v) is byte[] data && data.AsSpan().SequenceEqual(old)) { md.SetValue(v, id, RegistryValueKind.Binary); moved++; }
                    Ui.Log.Add($"MountedDevices: {name} → neue Partition, {moved} Volume-Kennung(en) übernommen");
                }
            }
            using var select = hive.Root.OpenSubKey("Select");
            var current = select?.GetValue("Current") as int? ?? 1;
            foreach (var service in new[] { "storahci", "stornvme" })
            {
                using var key = hive.Root.OpenSubKey($@"ControlSet{current:000}\Services\{service}", writable: true);
                if (key == null) continue;
                key.SetValue("Start", 0, RegistryValueKind.DWord);
                try { key.DeleteSubKeyTree("StartOverride", throwOnMissingSubKey: false); } catch { }
            }
        }
        catch (Exception ex) { Warn(Loc.T("Registry nicht vollständig angepasst: ", "Registry not fully adjusted: ") + ex.Message); }
    }

    /// <summary>„--probe-hive Datei“: nur ausprobieren, ob und wie sich eine Registry-Datei öffnen lässt (für Tests).</summary>
    public static int ProbeHive(string file)
    {
        using var hive = OfflineHive.Open(file, moveLogs: false);
        Ui.Info($"{file}: {(hive == null ? "nicht ladbar" : "geladen über " + hive.Method + ", " + hive.Root.SubKeyCount + " Unterschlüssel")}");
        foreach (var line in Ui.Log.Where(l => l.StartsWith("Registry ") || l.StartsWith("> reg")).TakeLast(6)) Ui.Info("  " + line.Replace('\n', ' '));
        return hive == null ? 1 : 0;
    }

    /// <summary>Eine Registry-Datei eines anderen Windows, zum Bearbeiten geöffnet. Am liebsten über RegLoadAppKey: die
    /// Datei wird nur für dieses Programm geladen, ohne Namen im Registry-Baum und ohne Transaktions-Ressourcen des Kernels
    /// – das geht auch, wenn eine Kopie derselben Datei schon geladen ist. Sonst klassisch mit „reg load“.</summary>
    private sealed partial class OfflineHive : IDisposable
    {
        public required RegistryKey Root { get; init; }
        public required string Method { get; init; }
        private bool _regLoaded;

        public static OfflineHive? Open(string file, bool moveLogs = true)
        {
            var error = RegLoadAppKeyW(file, out var handle, 0xF003F /*KEY_ALL_ACCESS*/, 0, 0);
            if (error == 0) return new OfflineHive { Root = RegistryKey.FromHandle(handle), Method = "RegLoadAppKey" };
            handle.Dispose();
            Ui.Log.Add($"Registry RegLoadAppKey {file}: {new System.ComponentModel.Win32Exception(error).Message} ({error})");
            if (RegLoad(file) || (moveLogs && MoveLogsAside(file) && RegLoad(file)))
            {
                var root = Registry.LocalMachine.OpenSubKey(HiveKey, writable: true);
                if (root != null) return new OfflineHive { Root = root, Method = "reg load", _regLoaded = true };
            }
            return null;
        }

        private static bool RegLoad(string file)
        {
            var (code, output) = Shell.Run("reg.exe", $"load HKLM\\{HiveKey} \"{file}\"");
            if (code != 0) Ui.Log.Add($"Registry reg load {file}: {Shell.Tail(output, 2)}");
            return code == 0;
        }

        /// <summary>Transaktionsprotokolle des laufenden Systems aus der Schattenkopie („SYSTEM{…}.TM.blf“, „….regtrans-ms“)
        /// beiseitelegen; Windows legt sie beim nächsten Start neu an.</summary>
        private static bool MoveLogsAside(string hive)
        {
            var dir = Path.GetDirectoryName(hive)!;
            var logs = Directory.GetFiles(dir, Path.GetFileName(hive) + "{*}.TM*");
            if (logs.Length == 0) return false;
            var aside = Path.Combine(dir, "TimeBackupBox-alte-Transaktionsprotokolle");
            Directory.CreateDirectory(aside);
            foreach (var log in logs)
            {
                File.SetAttributes(log, FileAttributes.Normal);
                File.Move(log, Path.Combine(aside, Path.GetFileName(log)), overwrite: true);
            }
            Ui.Log.Add($"Registry: {logs.Length} Transaktionsprotokolle beiseitegelegt, neuer Versuch");
            return true;
        }

        public void Dispose()
        {
            try { Root.Flush(); } catch { }
            Root.Dispose();
            if (!_regLoaded) return;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Shell.Run("reg.exe", $"unload HKLM\\{HiveKey}");
        }

        [System.Runtime.InteropServices.LibraryImport("advapi32.dll", EntryPoint = "RegLoadAppKeyW", StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf16)]
        private static partial int RegLoadAppKeyW(string file, out Microsoft.Win32.SafeHandles.SafeRegistryHandle key, int sam, int options, int reserved);
    }

    /// <summary>Gibt dem zurückgeschriebenen Windows seine Wiederherstellungsumgebung zurück: das unveränderte WinRE-Abbild
    /// vom Stick nach C:\Windows\System32\Recovery und dort angemeldet. Eingeschaltet wird es beim ersten Lauf der
    /// Systemsicherung (Markierung in C:\Windows\Logs\TimeBackupBox) oder von Hand mit „reagentc /enable“.</summary>
    private void RestoreWinRe(string windows)
    {
        var source = StickRoots().Select(r => Path.Combine(r, RescueMedia.WinReCopy)).FirstOrDefault(File.Exists);
        if (source == null)
        {
            if (InWinPe) Warn(Loc.T("Kein WinRE-Abbild auf dem Stick – die Windows-Wiederherstellung fehlt danach (neuen Rettungsstick erstellen).",
                                    "No WinRE image on the drive – Windows Recovery will be missing afterwards (create a new rescue drive)."));
            return;
        }
        try
        {
            var recovery = Path.Combine(windows, @"Windows\System32\Recovery");
            Directory.CreateDirectory(recovery);
            var target = Path.Combine(recovery, "Winre.wim");
            // War WinRE beim Sichern ausgeschaltet, liegt hier schon ein verstecktes Winre.wim aus dem Backup – das
            // überschriebe CopyFileEx nicht.
            if (File.Exists(target)) File.SetAttributes(target, FileAttributes.Normal);
            File.Copy(source, target, overwrite: true);
            File.SetAttributes(target, FileAttributes.Hidden | FileAttributes.System);
            // reagentc gibt es im Rettungssystem nicht. Die alte Einstellung zeigt auf die nicht mehr vorhandene
            // Wiederherstellungspartition; sie kommt beiseite, damit „reagentc /enable“ im wiederhergestellten Windows
            // (erster Lauf der Systemsicherung) das Abbild hier frisch anmeldet.
            var agent = Path.Combine(recovery, "ReAgent.xml");
            if (File.Exists(agent))
            {
                File.SetAttributes(agent, FileAttributes.Normal);
                File.Move(agent, Path.Combine(recovery, "ReAgent.vor-Wiederherstellung.xml"), overwrite: true);
            }
            var marker = Path.Combine(windows, @"Windows\Logs\TimeBackupBox");
            Directory.CreateDirectory(marker);
            File.WriteAllText(Path.Combine(marker, SystemRunner.WinReMarker), DateTime.Now.ToString("s"));
        }
        catch (Exception ex) { Warn(Loc.T("WinRE nicht zurückgelegt: ", "WinRE not put back: ") + ex.Message); }
    }

    /// <summary>Startdateien mit bcdboot – wenn möglich mit dem Startmanager der neuen Secure-Boot-Zertifikate (2023),
    /// sonst dem bisherigen – und die gesicherten Start-Einstellungen (etwa hypervisorlaunchtype für WSL2) übernehmen.</summary>
    private void MakeBootable(string windows, string? system, bool uefi, string snapshot)
    {
        var source = $"\"{windows}Windows\"";
        var target = uefi ? $"/s {system!.TrimEnd('\\')} /f UEFI" : $"/s {windows.TrimEnd('\\')} /f BIOS";
        // Im Test am laufenden PC die Firmware-Starteinträge nie anfassen; im Rettungssystem soll der neue Eintrag hinein.
        var extra = test ? " /nofirmwaresync" : "";
        // Startmanager derselben Generation wie der, mit dem der Stick gerade gestartet ist: Startete der PC mit dem
        // Startmanager der neuen Zertifikate (ab 2023), vertraut seine Firmware ihnen sicher; startete er mit dem von 2011,
        // vielleicht nicht – dann den bisherigen, den sie gerade akzeptiert hat.
        var newCa = UsesNewBootManager();
        Ui.Log.Add($"Startmanager-Generation: {(newCa == true ? "neu (/bootex)" : newCa == false ? "2011" : "unbekannt")}");
        var done = false;
        if (newCa == true)
        {
            var (code, output) = Shell.Run("bcdboot.exe", $"{source} {target} /bootex /v{extra}");
            done = code == 0;
            if (!done) Ui.Log.Add("bcdboot /bootex: " + Shell.Tail(output, 2) + " – ohne /bootex");
        }
        if (!done)
        {
            var (code, output) = Shell.Run("bcdboot.exe", $"{source} {target} /v{extra}");
            if (code != 0 && test && output.Contains("c0000035"))
            {
                // Ohne Firmware-Abgleich lädt bcdboot die neue Startkonfiguration unter dem Namen, unter dem die des laufenden
                // PCs hängt (BCD00000000) – die Startdateien sind kopiert, nur die Konfiguration fehlt. Im Rettungssystem
                // läuft bcdboot mit Firmware-Abgleich, dort tritt das nicht auf.
                Ui.Log.Add("Test: bcdboot kann am laufenden PC ohne Firmware-Abgleich keine Startkonfiguration anlegen (Namenskollision, c0000035) – im Rettungssystem nicht der Fall");
                return;
            }
            if (code != 0) throw new InvalidOperationException($"{Loc.T("Startdateien nicht angelegt", "Boot files not created")} (bcdboot.exe, {code}): {Shell.Tail(output)}");
        }
        var settings = Path.Combine(snapshot, SystemRunner.BootSettingsFile);
        if (!File.Exists(settings)) return;
        var bcd = uefi ? Path.Combine(system!, @"EFI\Microsoft\Boot\BCD") : Path.Combine(windows, @"Boot\BCD");
        foreach (var line in File.ReadAllLines(settings))
        {
            var m = System.Text.RegularExpressions.Regex.Match(line, @"^(hypervisorlaunchtype|vsmlaunchtype|nx|bootmenupolicy)\s+(\S+)\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!m.Success) continue;
            var (c, o) = Shell.Run("bcdedit.exe", $"/store \"{bcd}\" /set {{default}} {m.Groups[1].Value} {m.Groups[2].Value}");
            if (c != 0) Warn($"bcdedit {m.Groups[1].Value}: " + Shell.Tail(o, 2));
        }
    }

    /// <summary>Ist der Startmanager auf dem Stick (kopiert von der EFI-Partition des PCs, mit dem dieser PC selbst
    /// startete) mit den neuen Zertifikaten signiert? null, wenn das nicht festzustellen ist.</summary>
    private static bool? UsesNewBootManager()
    {
        foreach (var stick in StickRoots())
        {
            var file = Path.Combine(stick, @"EFI\Boot\bootx64.efi");
            if (!File.Exists(file)) continue;
            try
            {
#pragma warning disable SYSLIB0057
                var issuer = System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(file).Issuer;
#pragma warning restore SYSLIB0057
                Ui.Log.Add($"Startmanager auf dem Stick: {issuer}");
                return !issuer.Contains("2011", StringComparison.Ordinal);
            }
            catch (Exception ex) { Ui.Log.Add($"Startmanager-Signatur nicht lesbar: {ex.Message}"); }
        }
        return null;
    }

    /// <summary>Protokoll ins wiederhergestellte Windows (C:\Windows\Logs\TimeBackupBox) und auf den Stick.</summary>
    private static void SaveLog(string? windows)
    {
        var name = $"Wiederherstellung-{DateTime.Now:yyyy-MM-dd-HHmmss}.log";
        var targets = new List<string>();
        if (windows != null && Directory.Exists(Path.Combine(windows, "Windows"))) targets.Add(Path.Combine(windows, @"Windows\Logs\TimeBackupBox"));
        targets.AddRange(StickRoots());
        foreach (var dir in targets)
        {
            try
            {
                Directory.CreateDirectory(dir);
                File.WriteAllLines(Path.Combine(dir, name), Ui.Log);
                FileOps.FlushVolume(dir);
                Ui.Info(Loc.T("Protokoll: ", "Log: ") + Path.Combine(dir, name));
            }
            catch { }
        }
    }

    private sealed class ConsoleProgress : IProgress<RestoreProgress>
    {
        public void Report(RestoreProgress p)
        {
            var percent = p.BytesTotal > 0 ? $"{Math.Min(100, p.BytesDone * 100 / p.BytesTotal),3} %  " : "";
            Ui.Progress($"  {percent}{p.FilesDone:N0}/{p.FilesTotal:N0} {Loc.T("Dateien", "files")}  {Loc.Size(p.BytesDone)}  {p.Phase}  {p.CurrentPath}");
        }
    }
}
