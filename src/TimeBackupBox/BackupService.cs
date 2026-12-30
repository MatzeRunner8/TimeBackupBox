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
    private string _systemRunId = "";
    /// <summary>Der Benutzer hat „Stoppen“ gewählt (nicht etwa das Beenden der App).</summary>
    private bool _stopRequested;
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
        Settings.LastErrorIsSpace = false;
        Settings.SkipUntil = null;
        Settings.SkipAfterStop = false;
        // Letzter Erfolg und nächster Termin gelten je Ziel: auf einem neuen, leeren Ziel ist das erste Backup gleich fällig.
        Settings.LastSuccess = LatestIn(path, SystemMode);
        Save();
        Log.Write(Loc.T("Backup-Volume: ", "Backup disk: ") + $"{path} ({Settings.DestinationVolume ?? Loc.T("Netzwerk", "network")})");
    }

    /// <summary>Datum des neuesten Backups dieses PCs im Ziel, das zur Sicherungsart passt (null, wenn es keins gibt oder
    /// das Ziel fehlt): Ein Ordner-Backup von gestern macht die erste Systemsicherung nicht erst in einer Woche fällig.
    /// Höchstens „jetzt“ – nach einer zurückgestellten Uhr läge es sonst in der Zukunft, und kein Backup würde fällig.</summary>
    private static DateTime? LatestIn(string destination, bool system)
    {
        try
        {
            if (!Directory.Exists(Path.Combine(destination, BackupStore.DbName))) return null;
            var kind = system ? "system" : "folders";
            var latest = Enumerable.Reverse(new BackupStore(destination).List()).FirstOrDefault(s => KindOf(s) == kind)?.Date;
            return latest > DateTime.Now ? DateTime.Now : latest;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Sicherungsart eines Backups; ältere ohne Kennzeichen erkennt man an den Systemdaten.</summary>
    private static string KindOf(Snapshot s) => s.Info?.Kind is { Length: > 0 } k ? k : SystemRestore.IsSystemBackup(s.Path) ? "system" : "folders";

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
                system.LastSuccess = ResolveDestination() is { } systemDest ? LatestIn(systemDest, system: true) : null;
                system.SkipUntil = null;
                system.SkipAfterStop = false;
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
                user.LastSuccess = ResolveDestination() is { } userDest ? LatestIn(userDest, system: false) : null;
                user.SkipUntil = null;
                user.SkipAfterStop = false;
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
        Settings.SkipAfterStop = false;
        _stopRequested = false;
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
            CompareContent = Settings.CompareContent,
        };
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var dispatcher = Dispatcher.CurrentDispatcher;
        var progress = new Progress<BackupProgress>(p => { Progress = p; Changed?.Invoke(); });
        Progress = new BackupProgress { Phase = Loc.T("Backup wird vorbereitet …", "Preparing backup…") };
        _task = Task.Run(() =>
        {
            var result = new BackupEngine(options).Run(ct, progress);
            // Ablagen älterer Versionen tief in Unterordnern nachträglich registrieren, damit die Rettung sie findet und das
            // Laufwerk nie als Ziel anbietet (bestmöglich; die Auswahl des Ziels hat schon gewarnt, falls es nicht geht).
            if (result.Success)
                try { if (!RescueMedia.Findable(dest)) RescueMedia.Register(dest); }
                catch (Exception ex) { Log.Write(Loc.T("Ablage nicht registriert: ", "Store not registered: ") + ex.Message); }
            return result;
        });
        Changed?.Invoke();
        _task.ContinueWith(t => dispatcher.BeginInvoke(() => Finished(((Task<BackupResult>)t).Result, automatic)));
    }

    /// <summary>Systemmodus: Einstellungen speichern (der Dienst liest sie), Dienst starten, Status verfolgen.</summary>
    private void StartSystem(bool automatic)
    {
        // Der Dienst liest die Einstellungen aus der Datei: ohne gespeicherten Stand liefe er mit alten Zielen oder Ausschlüssen.
        try { Settings.Save(); }
        catch (Exception ex)
        {
            Log.Write(Loc.T("Einstellungen nicht gespeichert: ", "Settings not saved: ") + ex.Message);
            Finished(new BackupResult { Error = Loc.T("Die Einstellungen ließen sich nicht speichern – die Systemsicherung wurde nicht gestartet: ", "The settings could not be saved – the system backup was not started: ") + ex.Message }, automatic);
            return;
        }
        _systemRunId = Guid.NewGuid().ToString("N");
        _systemStarted = DateTime.Now;
        try { Json.Write(SystemRunner.RequestPath(SystemBackup.DataDir), new RunRequest { RunId = _systemRunId, Requested = _systemStarted }); }
        catch (Exception ex)
        {
            Finished(new BackupResult { Error = Loc.T("Die Systemsicherung ließ sich nicht beauftragen: ", "The system backup could not be requested: ") + ex.Message }, automatic);
            return;
        }
        if (!SystemBackup.Start())
        {
            Finished(new BackupResult { Error = Loc.T("Der Systemdienst von TimeBackupBox ließ sich nicht starten. Bitte mit dem Installer neu installieren.",
                                                      "The TimeBackupBox system service could not be started. Please reinstall with the installer.") }, automatic);
            return;
        }
        _systemRunning = true;
        _systemAutomatic = automatic;
        Progress = new BackupProgress { Phase = Loc.T("Systemsicherung wird gestartet …", "Starting system backup…") };
        _systemPoll.Start();
        Changed?.Invoke();
    }

    private void PollSystem()
    {
        var status = SystemBackup.ReadStatus();
        switch (SystemRunner.Judge(status, _systemRunId, _systemStarted, DateTime.Now, EngineAlive))
        {
            case RunState.Waiting: return;
            case RunState.NoResponse:
                EndSystem(new BackupResult { Error = Loc.T("Der Systemdienst antwortet nicht (Protokoll: ", "The system service does not respond (log: ") + SystemBackup.LogPath + ")." }, null);
                return;
            case RunState.Lost:
                EndSystem(new BackupResult { Error = Loc.T("Der Systemdienst wurde unerwartet beendet (Protokoll: ", "The system service ended unexpectedly (log: ") + SystemBackup.LogPath + ")." }, status!.RunId);
                return;
            case RunState.Running:
                if (status!.Progress != null) Progress = status.Progress;
                Changed?.Invoke();
                return;
            default:
                EndSystem(status!.Result?.ToResult() ?? new BackupResult { Error = Loc.T("Kein Ergebnis vom Systemdienst.", "No result from the system service.") }, status.RunId);
                return;
        }
    }

    /// <summary>Läuft der Dienst-Prozess noch (derselbe Programmname, damit eine wiederverwendete Nummer nicht zählt)?</summary>
    private static bool EngineAlive(int processId)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(processId);
            return p.ProcessName.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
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
        if (status.Running && SystemRunner.Judge(status, status.RunId, status.Updated, DateTime.Now, EngineAlive) == RunState.Running)
        {
            _systemRunning = true;
            _systemRunId = status.RunId;
            _systemStarted = status.Updated;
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
        var stopped = _stopRequested;
        _stopRequested = false;
        if (Settings.ApplyResult(r, DateTime.Now) is { } n) Notify?.Invoke(n.Title, n.Text, n.Error);
        if (r.Cancelled && stopped) Settings.StoppedByUser(DateTime.Now);
        Save();
    }

    /// <summary>Löscht ein Backup im Hintergrund. Solange startet kein Backup, und die Ablage ist auch gegen andere
    /// Programme gesperrt. <paramref name="done"/> bekommt null oder die Fehlermeldung.</summary>
    public void DeleteBackup(BackupStore store, Snapshot snapshot, Action<string?> done)
    {
        if (Busy) { done(Loc.T("Während ein Backup läuft, kann kein Backup gelöscht werden.", "Backups cannot be deleted while a backup is running.")); return; }
        var changed = Loc.T("Das Backup-Volume hat sich seit der Anzeige geändert (anderes Laufwerk angeschlossen?). Es wurde nichts gelöscht – bitte die Liste neu laden.",
                            "The backup disk has changed since it was listed (another drive connected?). Nothing was deleted – please reload the list.");
        var dest = ResolveDestination();
        var volume = Settings.DestinationVolume;
        if (dest == null || !Path.GetFullPath(dest).Equals(Path.GetFullPath(store.Destination), StringComparison.OrdinalIgnoreCase)) { done(changed); return; }
        var dispatcher = Dispatcher.CurrentDispatcher;
        _deleting = Task.Run(() =>
        {
            // Erst zuordnen, dann schreiben: dasselbe Volume wie eingestellt, die Ablage gibt es schon, und unter der Sperre
            // steht dort noch genau dieser Stand.
            if (volume != null && FileOps.VolumeOf(store.Destination)?.Volume is { } now && !now.Equals(volume, StringComparison.OrdinalIgnoreCase))
                throw new IOException(changed);
            using var held = store.LockExisting() ?? throw new IOException(changed);
            var current = store.List().FirstOrDefault(x => x.Name.Equals(snapshot.Name, StringComparison.OrdinalIgnoreCase)) ?? throw new IOException(changed);
            store.Delete(current);
        });
        Changed?.Invoke();
        _deleting.ContinueWith(t => dispatcher.BeginInvoke(() =>
        {
            var error = t.Exception?.InnerException?.Message;
            if (error != null) Log.Write(Loc.T($"Löschen fehlgeschlagen ({snapshot.Path}): {error}", $"Deleting failed ({snapshot.Path}): {error}"));
            // Letzter Erfolg = neuestes verbliebenes Backup (nach dem Löschen des neuesten ist das nächste fällig früher).
            Settings.LastSuccess = LatestIn(store.Destination, SystemMode);
            Save();
            done(error);
            Changed?.Invoke();
        }));
    }

    public void Stop()
    {
        _stopRequested = true;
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
        Settings.SkipNext(DateTime.Now);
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
