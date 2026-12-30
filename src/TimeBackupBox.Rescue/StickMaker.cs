using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;
using TimeBackupBox.Core;

namespace TimeBackupBox.Rescue;

/// <summary>Macht einen USB-Stick zum Rettungsstick (läuft mit Adminrechten auf dem laufenden Windows):
/// Grundlage ist die Windows-Wiederherstellungsumgebung (WinRE) dieses PCs – sie bringt die Treiber für genau diese
/// Hardware und die Sprache mit. In ihr Abbild kommt das Rettungsprogramm, das beim Start automatisch erscheint (die
/// gewohnte WinRE bleibt über das Menü erreichbar). Der Stick bekommt eine FAT32-Partition (MBR, startet auf jedem
/// UEFI-PC, auch mit Secure Boot) mit Windows-Startmanager, Startkonfiguration und dem Abbild.</summary>
internal static partial class StickMaker
{
    /// <param name="expectedSize">Größe, die die App für diesen Datenträger angezeigt hat (0 = nicht prüfen)</param>
    /// <param name="expectedId">Erkennung (<see cref="DiskInfo.IdentityKey"/>) des Datenträgers, den die App angezeigt hat</param>
    public static int Run(int diskNumber, long expectedSize, bool wait, bool anyBus = false, string? expectedId = null)
    {
        Ui.Title($"TimeBackupBox – {Loc.T("Rettungsstick erstellen", "Create rescue drive")} {Program.Version} – Alpha");
        try
        {
            Make(diskNumber, expectedSize, anyBus, expectedId);
            Ui.Ok(Loc.T("Der Rettungsstick ist fertig. Zum Wiederherstellen den PC vom Stick starten (Boot-Menü, oft F12, F11, F8 oder Esc).",
                        "The rescue drive is ready. To restore, start the PC from the drive (boot menu, often F12, F11, F8 or Esc)."));
            return 0;
        }
        catch (Exception ex)
        {
            Ui.Error(Loc.T("Rettungsstick nicht erstellt: ", "Rescue drive not created: ") + ex.Message);
            return 1;
        }
        finally
        {
            if (wait) Ui.Ask(Loc.T("Enter zum Schließen …", "Press Enter to close …"));
        }
    }

    private static void Make(int diskNumber, long expectedSize, bool anyBus, string? expectedId)
    {
        if (anyBus && expectedSize <= 0 && expectedId == null) throw new ArgumentException("--allow-fixed-disk " + Loc.T("nur zusammen mit --expect-id oder --expect-size", "only together with --expect-id or --expect-size"));
        if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException(Loc.T("Dafür braucht es Administratorrechte.", "This needs administrator rights."));
        FileOps.EnablePrivileges(); // Backup-Recht: WinRE liegt auf einer Partition, die nur SYSTEM lesen darf
        var all = Disks.List();
        var disk = all.FirstOrDefault(d => d.Number == diskNumber)
                   ?? throw new ArgumentException(Loc.T($"Datenträger {diskNumber} gibt es nicht.", $"Disk {diskNumber} does not exist."));
        if ((expectedSize > 0 && disk.Size != expectedSize) || (expectedId != null && !disk.IdentityKey.Equals(expectedId, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(Loc.T($"Unter Nummer {diskNumber} steckt inzwischen ein anderer Datenträger ({disk.Describe()}). Zur Sicherheit wurde nichts gelöscht.",
                                                      $"Number {diskNumber} is now a different disk ({disk.Describe()}). For safety nothing was erased."));
        if (Disks.Ambiguous(disk, all))
            throw new InvalidOperationException(Loc.T("Ein baugleicher Datenträger steckt ebenfalls – welcher gemeint ist, lässt sich nicht sicher erkennen. Bitte den anderen abziehen.",
                                                      "An identical disk is attached too – which one is meant cannot be told apart safely. Please unplug the other one."));
        if (RescueMedia.Unsuitable(disk, anyBus: anyBus) is { } why) throw new InvalidOperationException(Loc.T($"Datenträger {diskNumber} ist ungeeignet: {why}.", $"Disk {diskNumber} is unsuitable: {why}."));
        Ui.Info(Loc.T("Ziel: ", "Target: ") + disk.Describe());
        if (!Disks.IsUefi())
            Ui.Warn(Loc.T("Hinweis: Dieser PC startet im alten BIOS-Modus. Der Rettungsstick startet nur auf PCs mit UEFI.",
                          "Note: this PC starts in legacy BIOS mode. The rescue drive only starts on PCs with UEFI."));

        var work = WorkDir();
        try
        {
            // Gleich zu Beginn löschen, unmittelbar nach der Prüfung – nicht erst nach Minuten, in denen ein anderer
            // Datenträger dieselbe Nummer bekommen haben könnte.
            Ui.Step(Loc.T($"Datenträger {diskNumber} wird gelöscht und eingerichtet …", $"Erasing and setting up disk {diskNumber} …"));
            var winre = FindWinRe(); // vor dem Löschen: ohne WinRE kein Stick, und der USB-Stick bleibt, wie er war
            var stick = Partition(disk, anyBus);

            Ui.Step(Loc.T("Windows-Wiederherstellungsumgebung (WinRE) wird kopiert …", "Copying the Windows Recovery Environment (WinRE) …"));
            var original = Path.Combine(stick, RescueMedia.WinReCopy); // unverändert: kommt nach einer Wiederherstellung zurück ins Windows
            Directory.CreateDirectory(Path.GetDirectoryName(original)!);
            CopyWinRe(winre, original);
            var wim = Path.Combine(work, "boot.wim");
            File.Copy(original, wim);
            Ui.Info($"  {Loc.Size(new FileInfo(wim).Length)}");

            Ui.Step(Loc.T("Rettungsprogramm wird eingebaut (DISM, ein bis zwei Minuten) …", "Adding the rescue program (DISM, one or two minutes) …"));
            AddRescueProgram(wim, Path.Combine(work, "mount"));

            Ui.Step(Loc.T("Startkonfiguration wird angelegt …", "Creating the boot configuration …"));
            var bcd = Path.Combine(work, "BCD");
            CreateBcd(bcd);

            Ui.Step(Loc.T("Dateien werden auf den Stick kopiert …", "Copying files to the drive …"));
            var boot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Boot");
            CopyBootManager(boot, Path.Combine(stick, @"EFI\Boot\bootx64.efi"));
            Copy(bcd, Path.Combine(stick, @"EFI\Microsoft\Boot\BCD"));
            if (Directory.Exists(Path.Combine(boot, "Fonts")))
                foreach (var font in Directory.GetFiles(Path.Combine(boot, "Fonts")))
                    Copy(font, Path.Combine(stick, @"EFI\Microsoft\Boot\Fonts", Path.GetFileName(font)));
            Copy(Path.Combine(boot, @"DVD\EFI\boot.sdi"), Path.Combine(stick, @"boot\boot.sdi"));
            Copy(wim, Path.Combine(stick, @"sources\boot.wim"));
            File.WriteAllText(Path.Combine(stick, RescueMedia.Marker), Readme());
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { }
        }
    }

    /// <summary>Startmanager für den Stick: am liebsten genau der, mit dem dieser PC selbst startet (von seiner
    /// EFI-Systempartition) – dann passt er sicher zu seinen Secure-Boot-Zertifikaten, auch nach dem Wechsel auf die
    /// Zertifikate von 2023. Sonst der aus C:\Windows\Boot.</summary>
    private static void CopyBootManager(string boot, string target)
    {
        var systemDisks = Disks.DisksOf(Environment.SystemDirectory);
        foreach (var v in Disks.Volumes().Where(v => v.FileSystem.StartsWith("FAT", StringComparison.OrdinalIgnoreCase) && v.DiskNumbers.Intersect(systemDisks).Any()))
        {
            var source = Path.Combine(v.Name, @"EFI\Microsoft\Boot\bootmgfw.efi");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using (var input = FileOps.OpenForBackup(source))
                using (var output = new FileStream(target, FileMode.Create, FileAccess.Write))
                    input.CopyTo(output);
                Ui.Log.Add($"Startmanager von der EFI-Partition: {source} ({Signer(target)})");
                return;
            }
            catch (Exception ex) { Ui.Log.Add($"Startmanager {source}: {ex.Message}"); }
        }
        Copy(Path.Combine(boot, @"EFI\bootmgfw.efi"), target);
        Ui.Log.Add($"Startmanager aus {boot} ({Signer(target)})");
    }

    private static string Signer(string file)
    {
        try
        {
#pragma warning disable SYSLIB0057
            return System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(file).Issuer;
#pragma warning restore SYSLIB0057
        }
        catch { return "?"; }
    }

    /// <summary>Arbeitsordner, den nur SYSTEM und Administratoren ändern dürfen – das Abbild landet später als Startsystem
    /// auf dem Stick, ein anderes Programm soll es zwischendurch nicht austauschen können.</summary>
    private static string WorkDir()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp", "TimeBackupBox-Rettung-" + Guid.NewGuid().ToString("N")[..8]);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags all = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(dir).Create(security);
        return dir;
    }

    /// <summary>WinRE liegt meist auf der versteckten Wiederherstellungspartition (Ort laut „reagentc /info“), bei
    /// ausgeschalteter WinRE unter C:\Windows\System32\Recovery.</summary>
    /// <summary>Wo das WinRE-Abbild liegt – geprüft, bevor der Stick gelöscht wird.</summary>
    private static string FindWinRe()
    {
        var candidates = new List<string>();
        var (_, info) = Shell.Run("reagentc.exe", "/info");
        if (RecoveryPath().Match(info) is { Success: true } m) candidates.Add(Path.Combine(m.Value.Trim(), "Winre.wim"));
        candidates.Add(Path.Combine(Environment.SystemDirectory, @"Recovery\Winre.wim"));
        foreach (var source in candidates)
        {
            try
            {
                using var probe = FileOps.OpenForBackup(source); // die Partition gehört SYSTEM
                if (probe.Length > 100_000_000) return source;
            }
            catch (Exception ex) { Ui.Log.Add($"WinRE {source}: {ex.Message}"); }
        }
        throw new FileNotFoundException(Loc.T("Die Windows-Wiederherstellungsumgebung (WinRE) wurde nicht gefunden – der Stick bleibt unverändert. „reagentc /info“ zeigt, ob sie eingeschaltet ist.",
                                              "The Windows Recovery Environment (WinRE) was not found – the drive stays unchanged. “reagentc /info” shows whether it is enabled."));
    }

    private static void CopyWinRe(string source, string target)
    {
        using var input = FileOps.OpenForBackup(source);
        using var output = new FileStream(target, FileMode.Create, FileAccess.Write);
        input.CopyTo(output, 1 << 20);
        Ui.Log.Add("WinRE: " + source);
    }

    [GeneratedRegex(@"\\\\\?\\GLOBALROOT\\device\\harddisk\d+\\partition\d+\\\S+", RegexOptions.IgnoreCase)]
    private static partial Regex RecoveryPath();

    /// <summary>Rettungsprogramm ins Abbild und so einrichten, dass es beim Start erscheint (winpeshl.ini). Beendet es
    /// sich, kommt die gewohnte Windows-Wiederherstellung – auch wenn es dort einmal nicht starten sollte.</summary>
    private static void AddRescueProgram(string wim, string mount)
    {
        Directory.CreateDirectory(mount);
        Shell.Run("dism.exe", "/English /Cleanup-Wim"); // Reste eines früheren, abgebrochenen Laufs
        Shell.Must("dism.exe", $"/English /Mount-Image /ImageFile:\"{wim}\" /Index:1 /MountDir:\"{mount}\"", Loc.T("Abbild nicht einhängbar", "Image not mountable"));
        try
        {
            Copy(Environment.ProcessPath!, Path.Combine(mount, "TimeBackupBox", RescueMedia.ExeName));
            File.WriteAllText(Path.Combine(mount, @"Windows\System32\TimeBackupBox-Start.cmd"),
                "@echo off\r\n" +
                "if exist %SystemRoot%\\System32\\wpeinit.exe %SystemRoot%\\System32\\wpeinit.exe\r\n" +
                $"%SystemDrive%\\TimeBackupBox\\{RescueMedia.ExeName}\r\n" +
                "%SystemDrive%\\sources\\recovery\\recenv.exe\r\n");
            File.WriteAllText(Path.Combine(mount, @"Windows\System32\winpeshl.ini"),
                "[LaunchApps]\r\n%SYSTEMROOT%\\System32\\cmd.exe, /c %SYSTEMROOT%\\System32\\TimeBackupBox-Start.cmd\r\n");
            Shell.Must("dism.exe", $"/English /Unmount-Image /MountDir:\"{mount}\" /Commit", Loc.T("Abbild nicht gespeichert", "Image not saved"));
        }
        catch
        {
            Shell.Run("dism.exe", $"/English /Unmount-Image /MountDir:\"{mount}\" /Discard");
            throw;
        }
    }

    /// <summary>Startkonfiguration für ein Windows im Arbeitsspeicher (wie bei Windows-Installationsmedien).</summary>
    private static void CreateBcd(string bcd)
    {
        string Bcd(string arguments) => Shell.Must("bcdedit.exe", $"/store \"{bcd}\" {arguments}", Loc.T("Startkonfiguration", "Boot configuration"));
        Shell.Must("bcdedit.exe", $"/createstore \"{bcd}\"", Loc.T("Startkonfiguration", "Boot configuration"));
        Bcd("/create {bootmgr} /d \"Windows Boot Manager\"");
        Bcd("/set {bootmgr} device boot");
        Bcd("/set {bootmgr} timeout 0");
        Bcd("/create {ramdiskoptions} /d \"Ramdisk\"");
        Bcd("/set {ramdiskoptions} ramdisksdidevice boot");
        Bcd("/set {ramdiskoptions} ramdisksdipath \\boot\\boot.sdi");
        var id = Regex.Match(Bcd("/create /application osloader /d \"TimeBackupBox " + Loc.T("Rettung", "Rescue") + "\""), @"\{[0-9a-fA-F-]{36}\}").Value;
        if (id.Length == 0) throw new InvalidOperationException(Loc.T("Starteintrag nicht angelegt.", "Boot entry not created."));
        Bcd($"/set {id} device ramdisk=[boot]\\sources\\boot.wim,{{ramdiskoptions}}");
        Bcd($"/set {id} osdevice ramdisk=[boot]\\sources\\boot.wim,{{ramdiskoptions}}");
        Bcd($"/set {id} path \\Windows\\System32\\winload.efi");
        Bcd($"/set {id} systemroot \\Windows");
        Bcd($"/set {id} winpe yes");
        Bcd($"/set {id} detecthal yes");
        Bcd($"/set {{bootmgr}} default {id}");
        Bcd($"/displayorder {id}");
    }

    /// <summary>Stick löschen: MBR mit einer FAT32-Partition (das starten alle UEFI-PCs von USB; FAT32 trägt höchstens
    /// 32 GB, der Rest eines größeren Sticks bleibt frei).</summary>
    private static string Partition(DiskInfo disk, bool anyBus)
    {
        var letter = Disks.FreeLetters().FirstOrDefault();
        if (letter == default) throw new IOException(Loc.T("Kein freier Laufwerksbuchstabe.", "No free drive letter."));
        // Letzte Prüfung direkt vor dem Löschen: derselbe Datenträger, weiterhin geeignet?
        var all = Disks.List();
        var now = all.FirstOrDefault(d => d.Number == disk.Number);
        if (now == null || now.Identity != disk.Identity || Disks.Ambiguous(now, all) || RescueMedia.Unsuitable(now, anyBus: anyBus) != null)
            throw new InvalidOperationException(Loc.T("Der Datenträger hat sich geändert. Zur Sicherheit wurde nichts gelöscht.", "The disk has changed. For safety nothing was erased."));
        var size = disk.Size > 32_000_000_000L ? " size=30000" : "";
        var script = $"select disk {disk.Number}\nclean\nconvert mbr\ncreate partition primary{size}\nformat quick fs=fat32 label=\"TBB-RETTUNG\"\nactive\nassign letter={letter}\nexit\n";
        var (code, output) = Shell.Diskpart(script);
        var root = $"{letter}:\\";
        if (code != 0 || !Directory.Exists(root)) throw new IOException(Loc.T("Einrichten fehlgeschlagen (diskpart): ", "Setup failed (diskpart): ") + Shell.Tail(output));
        return root;
    }

    private static void Copy(string source, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(source, target, overwrite: true);
    }

    private static string Readme() => Loc.T(
        $"""
        TimeBackupBox-Rettungsstick ({Program.Version}, erstellt {DateTime.Now:d. MMMM yyyy}) – ALPHA-VERSION, noch in Erprobung

        Stellt eine Systemsicherung von TimeBackupBox auf einen leeren oder neuen Datenträger zurück:
        1. Backup-Laufwerk anschließen, den PC von diesem Stick starten (Boot-Menü, oft F12, F11, F8 oder Esc).
           Secure Boot darf eingeschaltet bleiben.
        2. „System aus einer Sicherung wiederherstellen“ wählen, die Sicherung und den Ziel-Datenträger auswählen
           und mit der Nummer des Datenträgers bestätigen (er wird dabei vollständig gelöscht).
        3. Danach Stick und Backup-Laufwerk abziehen und neu starten.

        Über das Menü erreichst du auch die gewohnte Windows-Wiederherstellung (Starthilfe, Systemwiederherstellung,
        Eingabeaufforderung). Grundlage ist die Windows-Wiederherstellungsumgebung des PCs, auf dem der Stick erstellt wurde.
        """,
        $"""
        TimeBackupBox rescue drive ({Program.Version}, created {DateTime.Now:MMMM d, yyyy}) – ALPHA VERSION, still being tested

        Restores a TimeBackupBox system backup to an empty or new disk:
        1. Connect the backup drive, start the PC from this drive (boot menu, often F12, F11, F8 or Esc).
           Secure Boot may stay on.
        2. Choose “Restore the system from a backup”, pick the backup and the target disk and confirm with the disk's
           number (it will be erased completely).
        3. Then unplug the drive and the backup drive and restart.

        The menu also leads to the usual Windows Recovery (Startup Repair, System Restore, command prompt). It is based on
        the Windows Recovery Environment of the PC the drive was created on.
        """);
}
