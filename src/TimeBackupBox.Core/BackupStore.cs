using System.Globalization;

namespace TimeBackupBox.Core;

/// <summary>Eine kopierte Datei, die einen Lauf besonders viel Platz gekostet hat.</summary>
public sealed class LargeFile
{
    public string Path { get; set; } = "";
    public long Size { get; set; }
}

/// <summary>Kennzahlen eines Backups, liegen als backup.json in seiner Wurzel.</summary>
public sealed class BackupInfo
{
    public DateTime Started { get; set; }
    public DateTime Completed { get; set; }
    public long FilesSeen { get; set; }
    public long FilesCopied { get; set; }
    public long FilesLinked { get; set; }
    public long BytesCopied { get; set; }
    /// <summary>So viel Platz belegen die neu kopierten Dateien auf dem Ziel (nach Komprimierung).</summary>
    public long BytesStored { get; set; }
    public long BytesTotal { get; set; }
    /// <summary>Alles Übersprungene (geöffnet, kein Zugriff, Fehler); ohne nur online verfügbare Dateien.</summary>
    public long Skipped { get; set; }
    /// <summary>Davon: von einem anderen Programm gesperrt (erwartbar, z. B. offene Datenbanken).</summary>
    public long SkippedInUse { get; set; }
    /// <summary>Cloud-Dateien, die nur online liegen und noch in keinem Backup waren (werden nie heruntergeladen).</summary>
    public long OnlineOnly { get; set; }
    public List<LargeFile> Largest { get; set; } = [];
    public List<string> Sources { get; set; } = [];
    public string Version { get; set; } = "";
    /// <summary>Ältere Fassungen, die dieser Lauf aus einem früheren Backup übernommen hat, weil das Original gerade nicht
    /// lesbar war (Quelle nicht verbunden, Datei gesperrt, kein Zugriff). Ohne sie fehlte die letzte brauchbare Kopie,
    /// sobald das ältere Backup ausgedünnt wird.</summary>
    public List<CarriedItem> Carried { get; set; } = [];
    /// <summary>So viele Dateien stammen aus einer übernommenen älteren Fassung.</summary>
    public long FilesCarried { get; set; }
    /// <summary>„system“ für die Systemsicherung, sonst „folders“ (leer bei Backups vor 1.5.0 Build 26).</summary>
    public string Kind { get; set; } = "";
}

/// <summary>Eine übernommene ältere Fassung: <see cref="Since"/> ist der Zeitpunkt des Backups, in dem sie zuletzt
/// wirklich gelesen wurde.</summary>
public sealed class CarriedItem
{
    public string Path { get; set; } = "";
    public DateTime Since { get; set; }
    public string Reason { get; set; } = "";
}

/// <summary>Liegt in einem angefangenen Backup (.inProgress): wofür es angefangen wurde. Passt das beim Fortsetzen nicht
/// mehr (andere Sicherungsart), wird neu begonnen statt Fremdes zu veröffentlichen.</summary>
public sealed class PartialRun
{
    public string Kind { get; set; } = "";
    public List<string> Sources { get; set; } = [];
}

/// <summary>Buchführung der Ablage: wie viel Platz die fertigen Backups belegen (jede Datei nur einmal, auch wenn
/// mehrere Backups sie per Hardlink teilen). <see cref="Snapshots"/> nennt die Backups, die in der Zahl stecken;
/// fehlt dort eines oder kommt eines hinzu, ohne dass TimeBackupBox es weiß, wird neu gezählt.</summary>
public sealed class StoreState
{
    public long UsageBytes { get; set; }
    public List<string>? Snapshots { get; set; }
}

public sealed record Snapshot(DateTime Date, string Path)
{
    public BackupInfo? Info => Json.Read<BackupInfo>(System.IO.Path.Combine(Path, BackupStore.InfoFile));
    public string Name => System.IO.Path.GetFileName(Path);
}

/// <summary>Gleichzeitig erstellt oder löscht schon jemand ein Backup in dieser Ablage.</summary>
public sealed class StoreBusyException() : IOException(Loc.T("Auf diesem Backup-Volume wird gerade ein Backup erstellt oder gelöscht.",
    "A backup is currently being created or deleted on this disk."));

/// <summary>Aufbau auf dem Ziel (nach Time Machines Backups.backupdb):
/// <c>&lt;Ziel&gt;\TimeBackupBox.backupdb\&lt;Rechner&gt;\2026-11-23-140500\C\Users\…</c>;
/// ein laufendes oder abgebrochenes Backup heißt <c>…\&lt;Datum&gt;.inProgress</c>.</summary>
public sealed class BackupStore
{
    public const string DbName = "TimeBackupBox.backupdb";
    public const string LegacyDbName = "TimeBox.backupdb";
    public const string InfoFile = "backup.json";
    public const string StateFile = "store.json";
    public const string LockFile = ".lock";
    public const string InProgressSuffix = ".inProgress";
    public const string DeletingSuffix = ".deleting";
    /// <summary>Kennzeichen eines angefangenen Laufs (<see cref="PartialRun"/>), wird vor dem Abschluss entfernt.</summary>
    public const string RunFile = "run.json";
    public const string NameFormat = "yyyy-MM-dd-HHmmss";

    public string Destination { get; }
    public string MachineDir { get; }

    public BackupStore(string destination, string? machine = null)
    {
        Destination = destination;
        MigrateLegacy(destination);
        MachineDir = Path.Combine(destination, DbName, Sanitize(machine ?? Environment.MachineName));
    }

    /// <summary>Ablage der Vorgängerversion „TimeBox“ übernehmen: nur ein Umbenennen auf demselben Laufwerk.</summary>
    private static void MigrateLegacy(string destination)
    {
        try
        {
            var old = Path.Combine(destination, LegacyDbName);
            var now = Path.Combine(destination, DbName);
            if (!Directory.Exists(old) || Directory.Exists(now)) return;
            Directory.Move(old, now);
            Log.Write(Loc.T($"Backups von {old} übernommen → {now}", $"Backups taken over from {old} → {now}"));
        }
        catch (Exception ex) { Log.Write(Loc.T($"Alte Ablage {LegacyDbName} nicht übernommen: {ex.Message}", $"Old store {LegacyDbName} not taken over: {ex.Message}")); }
    }

    public static string Sanitize(string name) => string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    public static string NameFor(DateTime d) => d.ToString(NameFormat, CultureInfo.InvariantCulture);

    public static DateTime? ParseName(string name) =>
        DateTime.TryParseExact(name, NameFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    /// <summary>Alle fertigen Backups, älteste zuerst.</summary>
    public List<Snapshot> List()
    {
        if (!Directory.Exists(MachineDir)) return [];
        return Directory.EnumerateDirectories(MachineDir)
            .Select(p => (Path: p, Date: ParseName(System.IO.Path.GetFileName(p))))
            .Where(x => x.Date != null)
            .Select(x => new Snapshot(x.Date!.Value, x.Path))
            .OrderBy(s => s.Date).ToList();
    }

    public Snapshot? Latest => List().LastOrDefault();

    /// <summary>Name für ein gerade fertiges Backup: nach der Uhr, aber immer nach dem bisher neuesten. Sonst sortierte es
    /// sich nach einer Zeitumstellung (doppelte Stunde) oder einer zurückgestellten Uhr vor ältere Backups ein, gälte beim
    /// Ausdünnen als das ältere seiner Stunde und wäre gleich wieder weg – und „das neueste“ hätte den alten Inhalt.</summary>
    public string NextName(DateTime done)
    {
        var d = new DateTime(done.Ticks - done.Ticks % TimeSpan.TicksPerSecond, done.Kind);
        if (Latest is { } latest && d <= latest.Date)
        {
            Log.Write(Loc.T($"Uhrzeit {NameFor(d)} liegt nicht nach dem letzten Backup {latest.Name} (Zeitumstellung oder Uhr verstellt) – das neue Backup wird danach eingeordnet.",
                            $"Time {NameFor(d)} is not after the last backup {latest.Name} (clock change or clock set back) – the new backup is placed after it."));
            d = latest.Date.AddSeconds(1);
        }
        while (Directory.Exists(Path.Combine(MachineDir, NameFor(d))) || Directory.Exists(Path.Combine(MachineDir, NameFor(d) + DeletingSuffix)))
            d = d.AddSeconds(1);
        return NameFor(d);
    }

    public string? FindInProgress() =>
        Directory.Exists(MachineDir) ? Directory.EnumerateDirectories(MachineDir, "*" + InProgressSuffix).OrderBy(p => p).LastOrDefault() : null;

    public StoreState State
    {
        get => Json.Read<StoreState>(Path.Combine(MachineDir, StateFile)) ?? new StoreState();
        set { Directory.CreateDirectory(MachineDir); Json.Write(Path.Combine(MachineDir, StateFile), value); }
    }

    /// <summary>Sperre nur auf eine schon vorhandene Ablage: legt nichts an (zum Löschen – ein inzwischen gewechseltes
    /// Laufwerk bekommt so keine Ordner). null, wenn es die Ablage hier nicht gibt.</summary>
    public IDisposable? LockExisting()
    {
        if (!Directory.Exists(MachineDir)) return null;
        try { return new FileStream(Path.Combine(MachineDir, LockFile), FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException) { throw new StoreBusyException(); }
    }

    /// <summary>Sperrt die Ablage für Backup und Löschen (auch gegen andere Programme und Benutzer).
    /// Die Sperrdatei verschwindet beim Freigeben; nach einem Absturz ist sie nicht mehr gesperrt.</summary>
    public IDisposable Lock()
    {
        Directory.CreateDirectory(MachineDir);
        try { return new FileStream(Path.Combine(MachineDir, LockFile), FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException) { throw new StoreBusyException(); }
    }

    // ---------- Platzbuchführung ----------

    /// <summary>true, wenn die gespeicherte Zahl nicht zu den vorhandenen Backups passt (z. B. im Explorer gelöscht,
    /// Löschen abgebrochen, Ablage einer älteren Version).</summary>
    public bool UsageNeedsRecount()
    {
        var known = State.Snapshots;
        if (known == null) return true;
        var actual = List().Select(s => s.Name);
        return !new HashSet<string>(known, StringComparer.OrdinalIgnoreCase).SetEquals(actual);
    }

    /// <summary>Zählt den belegten Platz aller fertigen Backups: jede Datei-ID nur einmal.</summary>
    public long MeasureUsage(CancellationToken ct = default) => MeasureUsageOf(List().Select(s => s.Path), ct);

    public void Recount(CancellationToken ct = default)
    {
        var snapshots = List();
        var names = snapshots.Select(s => s.Name).ToList();
        var usage = MeasureUsageOf(snapshots.Select(s => s.Path), ct);
        State = new StoreState { UsageBytes = usage, Snapshots = names };
        Log.Write(Loc.T($"Belegter Platz neu gezählt: {Loc.Size(usage)} in {names.Count} Backups", $"Space used recounted: {Loc.Size(usage)} in {names.Count} backups"));
    }

    /// <summary>Platz, den die Dateien unter den angegebenen Ordnern zusammen wirklich belegen (jede Datei-ID nur einmal,
    /// komprimierte Dateien mit ihrem komprimierten Umfang).</summary>
    public static long MeasureUsageOf(IEnumerable<string> roots, CancellationToken ct = default)
    {
        var seen = new HashSet<long>();
        long total = 0;
        var stack = new Stack<string>(roots);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            foreach (var e in FileOps.ListWithIds(dir))
            {
                if (e.IsDirectory) { if ((e.Attributes & FileAttributes.ReparsePoint) == 0) stack.Push(Path.Combine(dir, e.Name)); }
                else if (seen.Add(e.FileId)) total += e.NeedsStoredSizeQuery ? FileOps.StoredSize(Path.Combine(dir, e.Name)) : e.Size;
            }
        }
        return total;
    }

    /// <summary>Die gespeicherte Zahl ist nicht sicher: beim nächsten Bedarf neu zählen.</summary>
    public void ForgetUsage()
    {
        var st = State;
        st.Snapshots = null;
        State = st;
    }

    /// <summary>Nachträglich in ein fertiges Backup geschriebene Dateien (etwa die Laufwerksliste der Systemsicherung)
    /// kommen zum belegten Platz hinzu.</summary>
    public void RecordExtra(long bytes)
    {
        if (bytes <= 0) return;
        var st = State;
        st.UsageBytes += bytes;
        State = st;
    }

    /// <summary>Ein neues Backup ist fertig: sein neu belegter Platz kommt hinzu.</summary>
    public void RecordAdded(string name, long bytes)
    {
        var st = State;
        st.UsageBytes += bytes;
        st.Snapshots?.Add(name);
        State = st;
    }

    // ---------- Löschen ----------

    /// <summary>Löscht ein Backup. Zuerst umbenennen (wie Time Machine „trashed state“ vor dem Ausdünnen festhält),
    /// damit ein halb gelöschtes Backup nie wie ein vollständiges aussieht. Gibt den frei gewordenen Platz zurück:
    /// nur Dateien, die kein anderes Backup mehr per Hardlink nutzt. Der Aufrufer muss die Ablage gesperrt haben.</summary>
    public long Delete(Snapshot s)
    {
        var trash = s.Path + DeletingSuffix;
        Directory.Move(s.Path, trash);
        var freed = DeleteTree(trash);
        var st = State;
        st.UsageBytes = Math.Max(0, st.UsageBytes - freed);
        st.Snapshots?.RemoveAll(n => n.Equals(s.Name, StringComparison.OrdinalIgnoreCase));
        State = st;
        Log.Write(Loc.T($"Backup gelöscht: {s.Name} ({Loc.Size(freed)} frei)", $"Backup deleted: {s.Name} ({Loc.Size(freed)} freed)"));
        return freed;
    }

    /// <summary>Reste früher abgebrochener Löschvorgänge entfernen. Was davor schon gelöscht war, ist in der
    /// Buchführung nicht mehr nachvollziehbar, darum wird danach neu gezählt.</summary>
    public void CleanupDeleting()
    {
        if (!Directory.Exists(MachineDir)) return;
        var leftovers = Directory.GetDirectories(MachineDir, "*" + DeletingSuffix);
        foreach (var d in leftovers)
            try { DeleteTree(d); } catch (Exception ex) { Log.Write(Loc.T($"Rest nicht löschbar: {d}: {ex.Message}", $"Leftover not deletable: {d}: {ex.Message}")); }
        if (leftovers.Length > 0)
        {
            var st = State;
            st.Snapshots = null;
            State = st;
        }
    }

    /// <summary>Löscht einen Ordnerbaum; schreibgeschützte Dateien werden entfernt, ohne den Schutz ihrer Hardlinks in
    /// anderen Backups aufzuheben. Verknüpfungspunkte werden als solche gelöscht, ihr Ziel bleibt unberührt – auch wenn
    /// der übergebene Ordner selbst einer ist (etwa ein Ordner, der inzwischen eine Junction ist).
    /// Gibt den frei gewordenen Platz zurück.</summary>
    public static long DeleteTree(string dir)
    {
        // Zuerst die Wurzel selbst: eine Junction oder ein Ordner-Symlink wird nur als Verweis entfernt. Lassen sich ihre
        // Attribute nicht lesen, wirft GetAttributes – lieber abbrechen, als durch einen Verweis hindurch zu löschen.
        var rootAttributes = File.GetAttributes(dir);
        if ((rootAttributes & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(dir, false);
            return 0;
        }
        long freed = 0;
        var all = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        foreach (var f in Directory.GetFiles(dir, "*", all)) freed += FileOps.DeleteFile(f);
        foreach (var d in Directory.GetDirectories(dir, "*", all))
        {
            if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) Directory.Delete(d);
            else freed += DeleteTree(d);
        }
        var a = File.GetAttributes(dir); // Ordner haben keine Hardlinks, hier darf der Schutz weg
        if ((a & FileAttributes.ReadOnly) != 0) File.SetAttributes(dir, a & ~FileAttributes.ReadOnly);
        Directory.Delete(dir, false);
        return freed;
    }

    // ---------- Pfade ----------

    /// <summary>Lage einer Quelldatei im Backup: „C:\Users\Max“ → „C\Users\Max“, „\\nas\daten“ → „UNC\nas\daten“.</summary>
    public static string MapSource(string source)
    {
        var full = Path.GetFullPath(source);
        if (full.StartsWith(@"\\")) return Path.Combine("UNC", full[2..].TrimEnd('\\'));
        return Path.Combine(full[..1].ToUpperInvariant(), full[2..].TrimStart('\\').TrimEnd('\\'));
    }

    /// <summary>Umkehrung von <see cref="MapSource"/>: Pfad innerhalb eines Backups → Originalpfad (oder null).</summary>
    public static string? Unmap(string relative)
    {
        var parts = relative.Split(['\\', '/'], 2);
        if (parts[0].Length == 0) return null;
        var rest = parts.Length > 1 ? parts[1] : "";
        if (parts[0] == "UNC") return @"\\" + rest;
        if (parts[0].Length == 1 && char.IsLetter(parts[0][0])) return parts[0] + @":\" + rest;
        return null;
    }
}
