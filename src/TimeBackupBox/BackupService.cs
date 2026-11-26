using System.IO;
using System.Security.Principal;
using System.Text.Json;
using System.Windows.Threading;
using TimeBackupBox.Core;

namespace TimeBackupBox;

/// <summary>Hält die Einstellungen, plant automatische Backups und führt sie aus – im Benutzermodus selbst (Benutzerordner),
/// im Systemmodus über den Systemdienst (ganzes Laufwerk C: aus einer Schattenkopie, als SYSTEM).</summary>
internal sealed class BackupService
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly DispatcherTimer _systemPoll = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private CancellationTokenSource? _cts;
    private Task? _task;
    private Task? _deleting;
    private bool _systemRunning;
    private DateTime _systemStarted;
    private bool _systemAutomatic;

    public BackupService()
    {
        Settings = LoadSettings();
        _systemPoll.Tick += (_, _) => PollSystem();
    }

    public Settings Settings { get; private set; }
    /// <summary>Ganzes System sichern (eingeschaltet und installiert).</summary>
    public bool SystemMode => Settings.SystemBackup && SystemBackup.Available;
    public bool Running => _task is { IsCompleted: false } || _systemRunning;
    public bool Deleting => _deleting is { IsCompleted: false };
    /// <summary>Backup oder Löschen läuft: beides braucht die Ablage für sich allein.</summary>
    public bool Busy => Running || Deleting;
    public BackupProgress? Progress { get; private set; }
    public BackupResult? LastResult { get; private set; }

    public event Action? Changed;
    public event Action<string, string, bool>? Notify;

    /// <summary>Im Systemmodus gelten die Einstellungen aus %ProgramData%, sonst die des Benutzers.</summary>
    private static Settings LoadSettings()
    {
        if (SystemBackup.Available && File.Exists(Settings.SystemFilePath))
        {
            var system = Settings.Load(Settings.SystemFilePath);
            if (system.SystemBackup) return system;
        }
        return Settings.Load();
    }

    public void Start()
    {
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        if (SystemMode) ResumeSystemStatus();
        Dispatcher.CurrentDispatcher.BeginInvoke(Tick, DispatcherPriority.ApplicationIdle);
    }

    public void Save()
    {
        try { Settings.Save(); } catch (Exception ex) { Log.Write(Loc.T("Einstellungen nicht gespeichert: ", "Settings not saved: ") + ex.Message); }
        Changed?.Invoke();
    }

    /// <summary>Quellen, Ausschlüsse oder Optionen geändert: ein früherer Platzmangel kann behoben sein, also wieder nach
    /// der üblichen Viertelstunde neu versuchen statt erst nach Stunden.</summary>
    public void SaveSelection()
    {
        Settings.LastErrorIsSpace = false;
        Save();
    }

    public string? ResolveDestination() => Settings.ResolveDestination();

    public bool DestinationAvailable => ResolveDestination() is { } d && Directory.Exists(d);

    public string DestinationName => Settings.DestinationLabel is { Length: > 0 } l ? l : Settings.Destination ?? "";

    public void SetDestination(string path)
    {
        Settings.Destination = path;
        var vol = FileOps.VolumeOf(path);
        Settings.DestinationVolume = vol?.Volume;
        Settings.DestinationRelative = vol?.Relative;
        string label;
        try
        {
            var root = Path.GetPathRoot(path) ?? path;
            var drive = path.StartsWith(@"\\") ? null : new DriveInfo(root);
            label = drive is { IsReady: true } && drive.VolumeLabel.Length > 0 ? $"{drive.VolumeLabel} ({root.TrimEnd('\\')})" : path;
        }
        catch { label = path; }
        Settings.DestinationLabel = label;
        Settings.LastError = null;
        Save();
        Log.Write(Loc.T("Backup-Volume: ", "Backup disk: ") + $"{path} ({Settings.DestinationVolume ?? Loc.T("Netzwerk", "network")})");
    }

    public void RemoveDestination()
    {
        Settings.Destination = Settings.DestinationVolume = Settings.DestinationRelative = Settings.DestinationLabel = null;
        Save();
    }

    // ---------- Systemmodus ein/aus ----------

    /// <summary>Schaltet zwischen Benutzerordnern und ganzem System um; Ziel, Ausschlüsse und Optionen bleiben.
    /// Gibt null oder eine Fehlermeldung zurück.</summary>
    public string? SetSystemMode(bool on)
    {
        if (Busy) return Loc.T("Während ein Backup läuft, lässt sich die Art nicht umstellen.", "The backup type cannot be changed while a backup is running.");
        if (on == SystemMode) return null;
        try
        {
            if (on)
            {
                if (!SystemBackup.Available) return Loc.T("Die Systemsicherung gibt es nur in der installierten Fassung.", "System backup is only available in the installed version.");
                // Wer die Systemsicherung einrichtet, kann die Backups aller Benutzer samt Registry lesen – das darf nur ein
                // Administrator (wie bei Time Machine). Mit UAC läuft die Oberfläche trotzdem ohne erhöhte Rechte.
                if (!IsAdminAccount())
                    return Loc.T("Die Systemsicherung kann nur ein Administrator-Konto einrichten, denn die Backups enthalten dann die Daten aller Benutzer.",
                                 "System backup can only be set up by an administrator account, since the backups then contain the data of all users.");
                var sources = SystemSources(Settings.Sources);
                if (ResolveDestination() is { } dest && SystemRunner.CheckDestination(dest, sources) is { } problem) return problem;
                var system = Copy(Settings, Settings.SystemFilePath);
                system.SystemBackup = true;
                system.OwnerSid = WindowsIdentity.GetCurrent().User?.Value;
                system.Sources = sources;
                system.Save();
                Settings = system;
                Log.Write(Loc.T("Systemsicherung eingeschaltet: ", "System backup turned on: ") + string.Join(", ", system.Sources));
            }
            else
            {
                Settings.SystemBackup = false;
                Settings.Save();
                var user = Copy(Settings, Settings.FilePath);
                user.SystemBackup = false;
                user.Sources = Settings.Load().Sources; // die früheren Benutzerordner
                user.Save();
                Settings = user;
                Log.Write(Loc.T("Systemsicherung ausgeschaltet – wieder nur Benutzerordner.", "System backup turned off – user folders only again."));
            }
        }
        catch (UnauthorizedAccessException)
        {
            return Loc.T("Keine Schreibrechte für die Systemeinstellungen. Bitte TimeBackupBox mit dem Installer neu installieren.",
                         "No write access to the system settings. Please reinstall TimeBackupBox with the installer.");
        }
        Changed?.Invoke();
        return null;
    }

    /// <summary>Gehört der Benutzer zur Gruppe der Administratoren? Mit Benutzerkontensteuerung steht sie im normalen
    /// (nicht erhöhten) Token nur „zum Verweigern“ – auch das zählt.</summary>
    private static bool IsAdminAccount()
    {
        using var id = WindowsIdentity.GetCurrent();
        const string admins = "S-1-5-32-544";
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator)
               || id.Claims.Any(c => c.Type == System.Security.Claims.ClaimTypes.DenyOnlySid && c.Value == admins);
    }

    /// <summary>Quellen der Systemsicherung: das ganze Laufwerk C: plus alles, was außerhalb davon schon gesichert wurde.</summary>
    private static List<string> SystemSources(IEnumerable<string> userSources)
    {
        var system = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        return [system, .. userSources.Where(s => !Paths.IsSameOrInside(s, system))];
    }

    private static Settings Copy(Settings s, string path)
    {
        var copy = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(s, Json.Options), Json.Options)!;
        copy.StoragePath = path;
        return copy;
    }

    // ---------- Backup starten ----------

    private void Tick()
    {
        if (Busy) return;
        var now = DateTime.Now;
        if (Settings.NextBackup(now) is not { } next || next > now) return;
        if (!Settings.BackupOnBattery && Native.OnBattery()) return;
        if (!DestinationAvailable) return; // Ziel fehlt: still warten, bis es wieder da ist.
        BackupNow(automatic: true);
    }

    public void BackupNow(bool automatic = false)
    {
        if (Busy || Settings.Destination == null) return;
        Settings.SkipUntil = null;
        Settings.LastAttempt = DateTime.Now;
        if (ResolveDestination() is not { } dest)
        {
            Finished(new BackupResult { Error = Loc.T($"Das Backup-Volume „{DestinationName}“ ist nicht verbunden.", $"The backup disk “{DestinationName}” is not connected.") }, automatic);
            return;
        }
        if (SystemMode)
        {
            StartSystem(automatic);
            return;
        }
        var options = new BackupOptions
        {
            Destination = dest,
            Sources = Settings.Sources.ToList(),
            Exclusions = Settings.Exclusions.ToList(),
            LimitBytes = Settings.DiskLimitGB > 0 ? Settings.DiskLimitGB * 1_000_000_000L : 0,
            Compression = Settings.Compression,
        };
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var dispatcher = Dispatcher.CurrentDispatcher;
        var progress = new Progress<BackupProgress>(p => { Progress = p; Changed?.Invoke(); });
        Progress = new BackupProgress { Phase = Loc.T("Backup wird vorbereitet …", "Preparing backup…") };
        _task = Task.Run(() => new BackupEngine(options).Run(ct, progress));
        Changed?.Invoke();
        _task.ContinueWith(t => dispatcher.BeginInvoke(() => Finished(((Task<BackupResult>)t).Result, automatic)));
    }

    /// <summary>Systemmodus: Einstellungen speichern (der Dienst liest sie), Dienst starten, Status verfolgen.</summary>
    private void StartSystem(bool automatic)
    {
        Save();
        if (!SystemBackup.Start())
        {
            Finished(new BackupResult { Error = Loc.T("Der Systemdienst von TimeBackupBox ließ sich nicht starten. Bitte mit dem Installer neu installieren.",
                                                      "The TimeBackupBox system service could not be started. Please reinstall with the installer.") }, automatic);
            return;
        }
        _systemRunning = true;
        _systemAutomatic = automatic;
        _systemStarted = DateTime.Now.AddSeconds(-2);
        Progress = new BackupProgress { Phase = Loc.T("Systemsicherung wird gestartet …", "Starting system backup…") };
        _systemPoll.Start();
        Changed?.Invoke();
    }

    private void PollSystem()
    {
        var status = SystemBackup.ReadStatus();
        var fresh = status != null && status.Updated >= _systemStarted;
        if (!fresh)
        {
            if (DateTime.Now - _systemStarted > TimeSpan.FromMinutes(1))
                EndSystem(new BackupResult { Error = Loc.T("Der Systemdienst antwortet nicht (Protokoll: ", "The system service does not respond (log: ") + SystemBackup.LogPath + ")." }, null);
            return;
        }
        if (status!.Running)
        {
            if (status.Progress != null) Progress = status.Progress;
            Changed?.Invoke();
            return;
        }
        EndSystem(status.Result?.ToResult() ?? new BackupResult { Error = Loc.T("Kein Ergebnis vom Systemdienst.", "No result from the system service.") }, status.RunId);
    }

    private void EndSystem(BackupResult result, string? runId)
    {
        _systemPoll.Stop();
        _systemRunning = false;
        if (runId != null) Settings.AppliedRunId = runId;
        Finished(result, _systemAutomatic);
    }

    /// <summary>Beim Start der Oberfläche: läuft der Dienst noch, weiter verfolgen; ist ein Lauf fertig geworden, während die
    /// Oberfläche geschlossen war, sein Ergebnis jetzt übernehmen (genau einmal).</summary>
    private void ResumeSystemStatus()
    {
        var status = SystemBackup.ReadStatus();
        if (status == null) return;
        if (status.Running && DateTime.Now - status.Updated < TimeSpan.FromMinutes(2))
        {
            _systemRunning = true;
            _systemStarted = status.Updated.AddSeconds(-1);
            Progress = status.Progress;
            _systemPoll.Start();
        }
        else if (!status.Running && status.Result != null && status.RunId != Settings.AppliedRunId)
        {
            Settings.AppliedRunId = status.RunId;
            Finished(status.Result.ToResult(), true);
        }
    }

    private void Finished(BackupResult r, bool automatic)
    {
        LastResult = r;
        Progress = null;
        if (Settings.ApplyResult(r, DateTime.Now) is { } n) Notify?.Invoke(n.Title, n.Text, n.Error);
        Save();
    }

    /// <summary>Löscht ein Backup im Hintergrund. Solange startet kein Backup, und die Ablage ist auch gegen andere
    /// Programme gesperrt. <paramref name="done"/> bekommt null oder die Fehlermeldung.</summary>
    public void DeleteBackup(BackupStore store, Snapshot snapshot, Action<string?> done)
    {
        if (Busy) { done(Loc.T("Während ein Backup läuft, kann kein Backup gelöscht werden.", "Backups cannot be deleted while a backup is running.")); return; }
        var dispatcher = Dispatcher.CurrentDispatcher;
        _deleting = Task.Run(() =>
        {
            using (store.Lock()) store.Delete(snapshot);
        });
        Changed?.Invoke();
        _deleting.ContinueWith(t => dispatcher.BeginInvoke(() =>
        {
            var error = t.Exception?.InnerException?.Message;
            if (error != null) Log.Write(Loc.T($"Löschen fehlgeschlagen ({snapshot.Path}): {error}", $"Deleting failed ({snapshot.Path}): {error}"));
            done(error);
            Changed?.Invoke();
        }));
    }

    public void Stop()
    {
        if (_systemRunning) SystemBackup.Stop();
        else _cts?.Cancel();
    }

    /// <summary>Beim Beenden: das eigene Backup bis zu <paramref name="max"/> auslaufen lassen. Der Systemdienst läuft
    /// unabhängig von der Oberfläche weiter.</summary>
    public void WaitIdle(TimeSpan max)
    {
        try { _task?.Wait(max); } catch { }
        try { _deleting?.Wait(max); } catch { }
    }

    /// <summary>„Dieses Backup überspringen“: den nächsten automatischen Termin auslassen.</summary>
    public void SkipNext()
    {
        Settings.SkipUntil = DateTime.Now + Settings.Interval(Settings.Frequency == Frequency.Manual ? Frequency.Hourly : Settings.Frequency);
        Save();
    }

    public string LogPath => SystemMode ? SystemBackup.LogPath : Log.FilePath;

    public string StatusLine
    {
        get
        {
            if (Running && Progress is { } p)
                return p.FilesSeen > 0 ? Loc.T($"Backup läuft: {Loc.Size(p.BytesCopied)} kopiert", $"Backing up: {Loc.Size(p.BytesCopied)} copied") : p.Phase;
            if (Deleting) return Loc.T("Backup wird gelöscht …", "Deleting backup…");
            if (Settings.Destination == null) return Loc.T("Kein Backup-Volume ausgewählt", "No backup disk selected");
            if (Settings.LastError != null) return Loc.T("Letztes Backup fehlgeschlagen", "Last backup failed");
            return Settings.LastSuccess is { } d ? Loc.T("Letztes Backup: ", "Latest backup: ") + Loc.Date(d) : Loc.T("Noch kein Backup", "No backups yet");
        }
    }
}
