namespace TimeBackupBox.Core;

/// <summary>Ergebnis eines Laufs des Systemdienstes, so wie die Oberfläche es auswertet.</summary>
public sealed class EngineResult
{
    public bool Success { get; set; }
    public bool Cancelled { get; set; }
    public string? Error { get; set; }
    public bool OutOfSpace { get; set; }
    public int ProblemCount { get; set; }
    public List<string> Problems { get; set; } = [];
    public DateTime? SnapshotDate { get; set; }
    public string? SnapshotPath { get; set; }
    public BackupInfo? Info { get; set; }

    public static EngineResult From(BackupResult r) => new()
    {
        Success = r.Success, Cancelled = r.Cancelled, Error = r.Error, OutOfSpace = r.OutOfSpace, ProblemCount = r.ProblemCount,
        Problems = r.Problems.Take(200).ToList(), SnapshotDate = r.Snapshot?.Date, SnapshotPath = r.Snapshot?.Path, Info = r.Info,
    };

    public BackupResult ToResult()
    {
        var r = new BackupResult
        {
            Success = Success, Cancelled = Cancelled, Error = Error, OutOfSpace = OutOfSpace, ProblemCount = ProblemCount, Info = Info,
            Snapshot = SnapshotDate is { } d && SnapshotPath != null ? new Snapshot(d, SnapshotPath) : null,
        };
        r.Problems.AddRange(Problems);
        return r;
    }
}

/// <summary>Was der Systemdienst gerade tut; liegt als status.json in %ProgramData%\TimeBackupBox.</summary>
public sealed class EngineStatus
{
    public string RunId { get; set; } = "";
    public bool Running { get; set; }
    public DateTime Updated { get; set; }
    public BackupProgress? Progress { get; set; }
    public EngineResult? Result { get; set; }
}

/// <summary>Ein Lauf der Systemsicherung, wie ihn der Systemdienst (TimeBackupBox.exe --engine als SYSTEM) ausführt.
/// Die Einstellungen kommen aus settings.json in %ProgramData%\TimeBackupBox (dort darf der eingerichtete Benutzer
/// schreiben), eine Datei stop.request daneben beendet den Lauf. Was der Dienst selbst schreibt – Fortschritt und Ergebnis
/// (status.json), Protokoll, seine Schattenkopien –, liegt im Unterordner „engine“, den nur SYSTEM und Administratoren
/// ändern dürfen: Sonst könnte ein Programm des Benutzers dort Verknüpfungen unterschieben und den Dienst mit Systemrechten
/// an fremde Stellen schreiben lassen. Die Oberfläche wertet das Ergebnis aus und schreibt als Einzige die Einstellungen.</summary>
public static class SystemRunner
{
    public const string StatusFile = "status.json";
    public const string StopFile = "stop.request";
    public const string SnapshotRegistry = "shadowcopies.json";
    public const string EngineFolder = "engine";

    public static string EngineDir(string settingsDir) => Path.Combine(settingsDir, EngineFolder);
    public static string StatusPath(string settingsDir) => Path.Combine(EngineDir(settingsDir), StatusFile);
    public static string StopPath(string settingsDir) => Path.Combine(settingsDir, StopFile);

    public static EngineResult Run(string settingsDir, ISnapshotProvider snapshots, string? runId = null)
    {
        var status = new EngineStatus { RunId = runId ?? Guid.NewGuid().ToString("N"), Running = true, Updated = DateTime.Now };
        var statusPath = StatusPath(settingsDir);
        var stopPath = StopPath(settingsDir);
        void Publish()
        {
            status.Updated = DateTime.Now;
            try { Json.Write(statusPath, status); } catch { } // die Oberfläche liest gleichzeitig; der nächste Stand kommt gleich
        }
        try { File.Delete(stopPath); } catch { }
        Publish();

        BackupResult result;
        try
        {
            var settings = Settings.Load(Path.Combine(settingsDir, "settings.json"));
            result = Prepare(settings) is { } problem ? Failed(problem) : RunBackup(settings, snapshots, stopPath, p => { status.Progress = p; Publish(); });
        }
        catch (Exception ex)
        {
            Log.Write(Loc.T("Systemsicherung fehlgeschlagen: ", "System backup failed: ") + ex);
            result = Failed(ex.Message);
        }
        status.Running = false;
        status.Result = EngineResult.From(result);
        Publish();
        return status.Result;
    }

    private static BackupResult Failed(string error) => new() { Error = error };

    /// <summary>Gründe, nicht zu starten; null, wenn alles passt.</summary>
    private static string? Prepare(Settings s)
    {
        if (!s.SystemBackup) return Loc.T("Die Systemsicherung ist nicht eingeschaltet.", "System backup is not turned on.");
        if (s.OwnerSid == null) return Loc.T("Die Systemsicherung ist keinem Benutzer zugeordnet. Bitte in TimeBackupBox neu einschalten.", "System backup is not assigned to a user. Please turn it on again in TimeBackupBox.");
        var dest = s.ResolveDestination();
        if (dest == null || !Directory.Exists(dest))
            return Loc.T($"Das Backup-Volume „{s.DestinationLabel ?? s.Destination}“ ist nicht verbunden.", $"The backup disk “{s.DestinationLabel ?? s.Destination}” is not connected.");
        return CheckDestination(dest, s.Sources);
    }

    /// <summary>Taugt das Ziel für die Systemsicherung? null, wenn ja, sonst der Grund. Der Dienst schreibt mit
    /// Systemrechten, darum gilt das unabhängig davon, was in den Einstellungen steht.</summary>
    public static string? CheckDestination(string dest, IEnumerable<string> sources)
    {
        if (dest.StartsWith(@"\\"))
            return Loc.T("Die Systemsicherung braucht ein lokales Laufwerk (z. B. eine USB-Platte), kein Netzwerkziel.",
                         "System backup needs a local drive (e.g. a USB disk), not a network location.");
        foreach (var protectedDir in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
        {
            var dir = Environment.GetFolderPath(protectedDir);
            if (dir.Length > 0 && Paths.IsSameOrInside(dest, dir))
                return Loc.T($"Als Backup-Ziel ungeeignet: {dest}", $"Not suitable as a backup destination: {dest}");
        }
        // Ein Backup auf dem Laufwerk, das es sichert, hilft beim Ausfall der Platte nicht und sicherte sich selbst mit.
        if (sources.FirstOrDefault(s => Paths.IsSameOrInside(dest, s)) is { } source)
            return Loc.T($"Das Backup-Ziel {dest} liegt in {source}, das selbst gesichert wird. Bitte ein anderes Laufwerk wählen, z. B. eine USB-Platte.",
                         $"The backup destination {dest} is inside {source}, which is itself backed up. Please choose another drive, e.g. a USB disk.");
        string? format = null;
        try { format = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dest))!).DriveFormat; } catch { }
        // Nur NTFS: ReFS kennt keine eindeutigen 64-Bit-Datei-IDs, an denen die Wiederherstellung die Hardlinks erkennt.
        if (format is not "NTFS")
            return Loc.T($"Das Backup-Volume ist mit {format ?? "?"} formatiert. Die Systemsicherung braucht NTFS – für Berechtigungen und platzsparende Hardlinks.",
                         $"The backup disk is formatted with {format ?? "?"}. System backup needs NTFS – for permissions and space-saving hard links.");
        return null;
    }

    private static BackupResult RunBackup(Settings s, ISnapshotProvider snapshots, string stopPath, Action<BackupProgress> progress)
    {
        using var cts = new CancellationTokenSource();
        using var watcher = new Timer(_ =>
        {
            if (File.Exists(stopPath)) cts.Cancel();
        }, null, 500, 500);
        var options = new BackupOptions
        {
            Destination = s.ResolveDestination()!,
            Sources = s.Sources.ToList(),
            Exclusions = s.Exclusions.ToList(),
            LimitBytes = s.DiskLimitGB > 0 ? s.DiskLimitGB * 1_000_000_000L : 0,
            Compression = s.Compression,
            Snapshots = snapshots,
            SystemMetadata = true,
            OwnerSid = s.OwnerSid,
        };
        var result = new BackupEngine(options).Run(cts.Token, new Progress(progress));
        if (result.Success && result.Snapshot != null)
        {
            SaveBootSettings(result.Snapshot.Path);
            SaveVolumeSettings(result.Snapshot.Path, options.Sources);
        }
        return result;
    }

    /// <summary>Datei im Backup mit Einstellungen der gesicherten Laufwerke, die nicht in Dateien stecken: ob NTFS dort
    /// kurze 8.3-Namen anlegt („C shortnames-disabled=1“). Die Wiederherstellung stellt das neue Laufwerk genauso ein.</summary>
    public const string VolumeSettingsFile = "volumes.txt";

    private static void SaveVolumeSettings(string snapshot, IEnumerable<string> sources)
    {
        try
        {
            // „C shortnames-disabled=1 id=444D494F…“: id ist die Partitionskennung aus MountedDevices (GPT: „DMIO:ID:“ +
            // Partitions-GUID, MBR: Signatur + Startversatz) – die Wiederherstellung gibt sie der neuen Partition.
            var lines = sources.Select(Path.GetPathRoot).Where(r => r is { Length: 3 }).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(r => $"{r![0]} shortnames-disabled={FileOps.ShortNamesDisabled(r) switch { true => "1", false => "0", null => "?" }}"
                             + (Disks.MountedDevicesId(r) is { } id ? " id=" + Convert.ToHexString(id) : ""));
            File.WriteAllLines(Path.Combine(snapshot, VolumeSettingsFile), lines);
        }
        catch (Exception ex) { Log.Write(Loc.T("Laufwerkseinstellungen nicht gesichert: ", "Volume settings not saved: ") + ex.Message); }
    }

    /// <summary>Ein Wert aus <see cref="VolumeSettingsFile"/> für ein Laufwerk („shortnames-disabled“, „id“); null, wenn unbekannt.</summary>
    public static string? VolumeSetting(string snapshot, string root, string key)
    {
        try
        {
            var file = Path.Combine(snapshot, VolumeSettingsFile);
            if (!File.Exists(file)) return null;
            var line = File.ReadLines(file).FirstOrDefault(l => l.StartsWith(root[..1] + " ", StringComparison.OrdinalIgnoreCase));
            return line?.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(t => t.Split('=', 2))
                .FirstOrDefault(kv => kv.Length == 2 && kv[0].Equals(key, StringComparison.OrdinalIgnoreCase))?[1];
        }
        catch { return null; }
    }

    /// <summary>Gesicherte 8.3-Einstellung eines Laufwerks; null, wenn unbekannt.</summary>
    public static bool? ShortNamesDisabledIn(string snapshot, string root) =>
        VolumeSetting(snapshot, root, "shortnames-disabled") switch { "1" => true, "0" => false, _ => null };

    /// <summary>Gesicherte Partitionskennung eines Laufwerks (wie in MountedDevices); null, wenn unbekannt.</summary>
    public static byte[]? VolumeIdIn(string snapshot, string root)
    {
        try { return VolumeSetting(snapshot, root, "id") is { } hex ? Convert.FromHexString(hex) : null; }
        catch { return null; }
    }

    /// <summary>Datei im Backup mit den Start-Einstellungen des laufenden Windows („bcdedit /enum {current}“). Die
    /// Startpartition selbst wird nicht gesichert; die Wiederherstellung legt sie mit bcdboot neu an und übernimmt von hier
    /// Einstellungen wie hypervisorlaunchtype (ohne die laufen WSL2, Hyper-V und Docker nicht mehr).</summary>
    public const string BootSettingsFile = "bcd-current.txt";

    /// <summary>Markierung, die das Rettungsprogramm in C:\Windows\Logs\TimeBackupBox des zurückgeschriebenen Windows
    /// hinterlässt: der erste Lauf des Systemdienstes schaltet dann die Windows-Wiederherstellung (WinRE) wieder ein.</summary>
    public const string WinReMarker = "winre-enable.pending";

    private static void SaveBootSettings(string snapshot)
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "bcdedit.exe"), "/enum {current} /v")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            })!;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(15000);
            if (p.ExitCode == 0) File.WriteAllText(Path.Combine(snapshot, BootSettingsFile), output);
        }
        catch (Exception ex) { Log.Write(Loc.T("Start-Einstellungen nicht gesichert: ", "Boot settings not saved: ") + ex.Message); }
    }

    private sealed class Progress(Action<BackupProgress> report) : IProgress<BackupProgress>
    {
        public void Report(BackupProgress value) => report(value);
    }
}
