namespace TimeBackupBox.Core;

public enum Frequency { Manual, Hourly, Daily, Weekly }

/// <summary>Komprimierung neu gesicherter Dateien (Windows-WOF, wie „compact /exe“; nur auf NTFS-Zielen).</summary>
public enum Compression
{
    Off,
    /// <summary>XPRESS4K: sehr schnell, mäßige Ersparnis.</summary>
    Fast,
    /// <summary>XPRESS16K: kaum langsamer, deutlich kleiner – der Standard.</summary>
    Strong,
    /// <summary>LZX: am kleinsten, aber um ein Vielfaches langsamer.</summary>
    Maximum,
}

public static class CompressionExtensions
{
    /// <summary>WOF-Algorithmusnummer (FILE_PROVIDER_COMPRESSION_*).</summary>
    public static uint WofAlgorithm(this Compression c) => c switch { Compression.Fast => 0u, Compression.Maximum => 1u, _ => 3u };
}

public sealed class Settings
{
    /// <summary>Ordner, in dem TimeBackupBox.backupdb angelegt wird (z. B. „E:\“ oder „\\nas\backup“).</summary>
    public string? Destination { get; set; }
    /// <summary>Windows-Volume-Kennung (\\?\Volume{…}\) des Ziels, damit ein USB-Laufwerk mit neuem Buchstaben wiedergefunden wird.</summary>
    public string? DestinationVolume { get; set; }
    /// <summary>Pfad des Ziels relativ zur Wurzel seines Volumes.</summary>
    public string? DestinationRelative { get; set; }
    public string? DestinationLabel { get; set; }

    public List<string> Sources { get; set; } = [];
    public List<string> Exclusions { get; set; } = [];
    public Frequency Frequency { get; set; } = Frequency.Hourly;
    public bool BackupOnBattery { get; set; } = true;
    /// <summary>Höchstens so viel Platz für Backups (in GB); 0 = ohne Limit.</summary>
    public int DiskLimitGB { get; set; }
    public Compression Compression { get; set; } = Compression.Strong;
    /// <summary>Gründlicher Vergleich: Dateien mit gleicher Größe und Änderungszeit werden trotzdem Byte für Byte mit dem
    /// letzten Backup verglichen (findet Änderungen von Programmen, die die Zeit zurücksetzen; liest dafür alles).</summary>
    public bool CompareContent { get; set; }
    public bool StartWithWindows { get; set; } = true;
    public bool Notifications { get; set; } = true;
    public bool Paused { get; set; }
    public DateTime? LastSuccess { get; set; }
    public DateTime? LastAttempt { get; set; }
    public string? LastError { get; set; }
    /// <summary>Der letzte Fehler war Platzmangel: der behebt sich nicht in 15 Minuten, darum seltener neu versuchen.</summary>
    public bool LastErrorIsSpace { get; set; }
    /// <summary>„Dieses Backup überspringen“: der nächste geplante Termin wird ausgelassen.</summary>
    public DateTime? SkipUntil { get; set; }
    /// <summary><see cref="SkipUntil"/> kommt von einem Lauf, den der Benutzer gestoppt hat (Pause bis zum nächsten Termin).</summary>
    public bool SkipAfterStop { get; set; }
    /// <summary>Wann zuletzt über <see cref="LastError"/> benachrichtigt wurde (derselbe Fehler meldet sich höchstens täglich).</summary>
    public DateTime? LastErrorNotified { get; set; }
    /// <summary>Ordner mit echten Problemen im letzten Lauf; gemeldet wird nur, was neu dazukommt.</summary>
    public List<string> ProblemDirs { get; set; } = [];

    /// <summary>Systemsicherung: ganzes Laufwerk C: aus einer Schattenkopie, mit Berechtigungen und Verknüpfungspunkten,
    /// ausgeführt vom Systemdienst. Diese Einstellungen liegen dann in %ProgramData%\TimeBackupBox.</summary>
    public bool SystemBackup { get; set; }
    /// <summary>Bei der Systemsicherung: der Benutzer (SID), der die Backups lesen und verwalten darf – außer ihm nur
    /// SYSTEM und Administratoren, denn die Backups enthalten dann auch Daten anderer Benutzer und der Registry.</summary>
    public string? OwnerSid { get; set; }
    /// <summary>Lauf des Systemdienstes, dessen Ergebnis schon übernommen ist (damit es nach einem Neustart der Oberfläche
    /// nicht ein zweites Mal gemeldet wird).</summary>
    public string? AppliedRunId { get; set; }

    /// <summary>Wo diese Einstellungen gespeichert werden (nicht Teil der Datei).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string StoragePath { get; set; } = "";

    public static string FilePath => Path.Combine(Paths.DataDir, "settings.json");
    public static string SystemFilePath => Path.Combine(Paths.SystemDataDir, "settings.json");

    public static Settings Load(string? file = null)
    {
        file ??= FilePath;
        var s = Json.Read<Settings>(file) ?? new Settings();
        if (s.Sources.Count == 0) s.Sources.Add(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        s.StoragePath = file;
        return s;
    }

    public void Save() => Json.Write(StoragePath.Length > 0 ? StoragePath : FilePath, this);

    /// <summary>Aktueller Pfad des Ziels oder null, wenn das Laufwerk fehlt. Lokale Laufwerke werden nur über ihre
    /// Volume-Kennung gefunden (auch unter neuem Buchstaben), nie über den Buchstaben allein: sonst würde auf ein fremdes
    /// Laufwerk gesichert, das gerade denselben Buchstaben bekommen hat.</summary>
    public string? ResolveDestination()
    {
        if (Destination == null) return null;
        if (DestinationVolume == null) return Destination; // Netzwerkpfad oder Laufwerk ohne Kennung
        return FileOps.MountPointOf(DestinationVolume) is { } mount ? Path.Combine(mount, DestinationRelative ?? "") : null;
    }

    public static TimeSpan Interval(Frequency f) => f switch
    {
        Frequency.Hourly => TimeSpan.FromHours(1),
        Frequency.Daily => TimeSpan.FromDays(1),
        Frequency.Weekly => TimeSpan.FromDays(7),
        _ => TimeSpan.MaxValue,
    };

    /// <summary>Zeitpunkt des nächsten automatischen Backups oder null bei „Manuell“.</summary>
    public DateTime? NextBackup(DateTime now)
    {
        if (Frequency == Frequency.Manual || Destination == null || Paused) return null;
        var next = LastSuccess is { } last ? last + Interval(Frequency) : now;
        // Nach einem Fehlschlag nicht im Minutentakt neu versuchen; nach Platzmangel (der Schätzlauf kostet jedes Mal einen
        // Durchgang über alle Dateien) höchstens alle 6 Stunden – „Backup jetzt erstellen“ geht trotzdem jederzeit.
        if (LastAttempt is { } att && LastError != null && att > (LastSuccess ?? DateTime.MinValue))
        {
            var wait = LastErrorIsSpace ? Min(Interval(Frequency), TimeSpan.FromHours(6)) : TimeSpan.FromMinutes(15);
            next = Max(next, att + wait);
        }
        if (SkipUntil is { } skip) next = Max(next, skip);
        return next < now ? now : next;
    }

    /// <summary>„Dieses Backup überspringen“: den fälligen Termin auslassen – gerechnet vom Termin, nicht vom Klick
    /// (letztes Backup 10:00, stündlich, Klick um 10:05: nicht 11:00, sondern 12:00).</summary>
    public void SkipNext(DateTime now)
    {
        var interval = Interval(Frequency == Frequency.Manual ? Frequency.Hourly : Frequency);
        var due = NextBackup(now) ?? now;
        SkipUntil = due + interval;
        SkipAfterStop = false;
    }

    /// <summary>Der Benutzer hat einen Lauf gestoppt: bis zum nächsten regulären Termin pausieren, statt beim nächsten
    /// Takt gleich wieder zu starten.</summary>
    public void StoppedByUser(DateTime now)
    {
        if (Frequency == Frequency.Manual) return;
        var interval = Interval(Frequency);
        SkipUntil = LastSuccess is { } last && last <= now ? last + interval * Math.Floor((now - last) / interval + 1) : now + interval;
        SkipAfterStop = true;
    }

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    /// <summary>Übernimmt das Ergebnis eines Laufs und entscheidet, ob eine Mitteilung angebracht ist. Gemeldet werden
    /// das erste Backup, neue echte Probleme (kein Zugriff, fehlende Quelle, Lesefehler) und Fehlschläge – derselbe
    /// Fehler höchstens einmal am Tag. Geöffnete Dateien sind erwartbar und melden sich nie; sie stehen im Hauptfenster
    /// und im Protokoll.</summary>
    public Notice? ApplyResult(BackupResult r, DateTime now)
    {
        if (r.Success)
        {
            var first = LastSuccess == null;
            // Nach der Uhr, nicht nach dem Namen: nach einer zurückgestellten Uhr liegt der Name in der Zukunft, und die
            // automatischen Backups setzten aus, bis die Uhr dort ankommt.
            LastSuccess = r.Snapshot!.Date < now ? r.Snapshot.Date : now;
            LastError = null;
            LastErrorIsSpace = false;
            LastErrorNotified = null;
            var dirs = r.Problems.Select(p => Path.GetDirectoryName(p) ?? p).Distinct(StringComparer.OrdinalIgnoreCase).Take(200).ToList();
            var fresh = dirs.Where(d => !ProblemDirs.Contains(d, StringComparer.OrdinalIgnoreCase)).ToList();
            ProblemDirs = dirs;
            if (!Notifications) return null;
            var i = r.Info!;
            var gaps = r.ProblemCount > 0
                ? Loc.T($" {r.ProblemCount} Objekte konnten nicht gesichert werden (kein Zugriff oder Lesefehler), z. B. in {dirs[0]}.",
                        $" {r.ProblemCount} items could not be backed up (no access or read error), e.g. in {dirs[0]}.")
                : "";
            if (first)
                return new Notice(Loc.T("Erstes Backup abgeschlossen", "First backup complete"),
                    Loc.T($"{i.FilesSeen:N0} Dateien gesichert, {Loc.Size(i.BytesCopied)} kopiert.", $"{i.FilesSeen:N0} files backed up, {Loc.Size(i.BytesCopied)} copied.") + gaps, false);
            if (fresh.Count > 0)
                return new Notice(Loc.T("Backup mit Lücken", "Backup with gaps"),
                    Loc.T($"{r.ProblemCount} Objekte konnten nicht gesichert werden (kein Zugriff oder Lesefehler), z. B. in {fresh[0]}. Einzelheiten im Protokoll.",
                          $"{r.ProblemCount} items could not be backed up (no access or read error), e.g. in {fresh[0]}. Details in the log."), false);
            return null;
        }
        if (r.Cancelled)
        {
            LastError = null;
            LastErrorIsSpace = false;
            return null;
        }
        var repeat = r.Error == LastError && LastErrorNotified is { } t && now - t < TimeSpan.FromHours(24);
        LastError = r.Error;
        LastErrorIsSpace = r.OutOfSpace;
        if (!Notifications || repeat) return null;
        LastErrorNotified = now;
        return new Notice(Loc.T("Backup fehlgeschlagen", "Backup failed"), r.Error ?? "", true);
    }
}

public sealed record Notice(string Title, string Text, bool Error);
