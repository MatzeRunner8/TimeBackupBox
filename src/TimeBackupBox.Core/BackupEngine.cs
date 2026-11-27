using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;

namespace TimeBackupBox.Core;

public sealed class BackupProgress
{
    public string Phase { get; set; } = "";
    public string CurrentPath { get; set; } = "";
    public long FilesSeen { get; set; }
    public long FilesCopied { get; set; }
    public long FilesLinked { get; set; }
    public long BytesCopied { get; set; }
    public long Skipped { get; set; }
    public long SkippedInUse { get; set; }
    public long OnlineOnly { get; set; }
    /// <summary>Vorab-Schätzung: so viele Dateien geprüft, so viel muss davon neu gesichert werden (unkomprimiert).</summary>
    public long EstimateFiles { get; set; }
    public long EstimateBytes { get; set; }
    public BackupProgress Clone() => (BackupProgress)MemberwiseClone();
}

/// <summary>Warum etwas nicht gesichert wurde.</summary>
public enum SkipKind
{
    /// <summary>Von einem anderen Programm gesperrt – erwartbar, beim nächsten Lauf wieder versucht.</summary>
    InUse,
    /// <summary>Zwischen Auflisten und Kopieren verschwunden (Temp-Dateien).</summary>
    Vanished,
    /// <summary>Verknüpfung oder Sonderdatei (Junction, Symlink, App-Alias).</summary>
    Link,
    /// <summary>Cloud-Datei, die nur online liegt und noch in keinem Backup war.</summary>
    OnlineOnly,
    /// <summary>Kein Zugriff – ein echtes Problem.</summary>
    Denied,
    /// <summary>Eine gewählte Quelle gibt es nicht (mehr) – ein echtes Problem.</summary>
    Missing,
    /// <summary>Lesefehler oder Sonstiges – ein echtes Problem.</summary>
    Error,
}

public sealed class BackupResult
{
    public bool Success { get; set; }
    public bool Cancelled { get; set; }
    public string? Error { get; set; }
    public Snapshot? Snapshot { get; set; }
    public BackupInfo? Info { get; set; }
    /// <summary>Übersprungenes mit Grund, wichtigste zuerst (höchstens 500).</summary>
    public List<string> SkippedFiles { get; } = [];
    /// <summary>Pfade mit echten Problemen (kein Zugriff, Quelle fehlt, Lesefehler; höchstens 500).</summary>
    public List<string> Problems { get; } = [];
    public int ProblemCount { get; set; }
    /// <summary>Gescheitert, weil der Platz nicht reicht (vorab erkannt oder unterwegs) – behebt sich nicht von selbst.</summary>
    public bool OutOfSpace { get; set; }
    public List<DateTime> Thinned { get; } = [];

    public static bool IsProblem(SkipKind k) => k is SkipKind.Denied or SkipKind.Missing or SkipKind.Error;
}

public sealed class OutOfSpaceException(string message) : IOException(message);

public sealed class BackupOptions
{
    public required string Destination { get; init; }
    public required IReadOnlyList<string> Sources { get; init; }
    public IReadOnlyList<string> Exclusions { get; init; } = [];
    public bool StandardExclusions { get; init; } = true;
    public long LimitBytes { get; init; }
    /// <summary>So viel bleibt auf dem Ziel mindestens frei (Time Machine: „minimum free space“).</summary>
    public long MinFreeBytes { get; init; } = 1L << 30;
    public string? Machine { get; init; }
    public Compression Compression { get; init; } = Compression.Off;
    public Func<DateTime> Clock { get; init; } = () => DateTime.Now;
    /// <summary>Liest aus Momentaufnahmen (Schattenkopien) statt vom laufenden System; null = direkt lesen.</summary>
    public ISnapshotProvider? Snapshots { get; init; }
    /// <summary>Systemsicherung: Berechtigungen, Original-Attribute und Verknüpfungspunkte in system.tbbmeta festhalten,
    /// Hardlinks der Quelle als Hardlinks sichern, mit Backup-Rechten lesen.</summary>
    public bool SystemMetadata { get; init; }
    /// <summary>Bei der Systemsicherung: nur SYSTEM, Administratoren und dieser Benutzer (SID) dürfen die Ablage lesen.</summary>
    public string? OwnerSid { get; init; }
}

/// <summary>Ein Backup-Lauf: jede Quelle wird mit dem letzten Backup verglichen; Unverändertes (gleiche Größe und
/// Änderungszeit) wird als NTFS-Hardlink übernommen und belegt keinen weiteren Platz, Neues und Geändertes wird kopiert.
/// So ist jedes Backup ein vollständiger Ordnerbaum, und das Löschen eines alten Backups berührt die anderen nicht.</summary>
public sealed class BackupEngine
{
    private const long LargeFileBytes = 50_000_000;
    /// <summary>Darunter lohnt Komprimieren nicht (ein, zwei Cluster; ganz kleine Dateien liegen ohnehin in der MFT).</summary>
    private const long MinCompressBytes = 8192;

    /// <summary>Formate, die schon komprimiert sind: hier würde WOF nur Rechenzeit kosten und „lohnt nicht“ melden.</summary>
    private static readonly HashSet<string> PackedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".7z", ".rar", ".gz", ".tgz", ".bz2", ".xz", ".zst", ".lz4", ".cab", ".jar", ".apk", ".appx", ".msix", ".nupkg",
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".heic", ".heif", ".avif", ".jxl",
        ".mp3", ".m4a", ".aac", ".ogg", ".opus", ".flac", ".wma",
        ".mp4", ".m4v", ".mkv", ".mov", ".avi", ".webm", ".wmv", ".mpg", ".mpeg", ".ts",
        ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp", ".epub", ".vsix",
    };

    private readonly BackupOptions _o;
    private readonly BackupStore _store;
    private readonly ExclusionRules _rules;
    private readonly BackupProgress _p = new();
    private readonly Stopwatch _tick = Stopwatch.StartNew();
    private readonly List<(SkipKind Kind, string Text)> _skipped = [];
    private readonly List<LargeFile> _largest = [];
    private IProgress<BackupProgress>? _report;
    private CancellationToken _ct;
    private BackupResult _result = new();
    private Snapshot? _baseline;
    private bool _resuming;
    private bool _linksWork = true;
    private bool _compressWorks;
    private long _bytesTotal;
    private long _bytesStored;   // belegter Platz der in diesem Lauf neu angelegten Dateien (nach Komprimierung)
    private long _links;   // nicht verfolgte Verknüpfungspunkte (Junctions, Symlinks)
    private long _usage;   // belegter Platz der fertigen Backups ohne diesen Lauf (sinkt, wenn Platz geschaffen wird)
    private string _work = "";
    // Systemsicherung
    private readonly Dictionary<string, IVolumeSnapshot> _snapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, string> _sourceLinks = [];   // Datei-ID der Quelle → schon gesicherter Pfad
    private MetadataWriter? _meta;
    private bool _privileged, _sacl;
    private long _metaErrors;

    public BackupEngine(BackupOptions options)
    {
        _o = options;
        _store = new BackupStore(options.Destination, options.Machine);
        _rules = new ExclusionRules(options.Exclusions, options.StandardExclusions, systemBackup: options.SystemMetadata);
    }

    public BackupStore Store => _store;

    /// <summary>Doppelte und verschachtelte Quellen zusammenfassen: ein Ordner innerhalb einer anderen Quelle würde sonst
    /// ein zweites Mal in dasselbe Ziel gesichert.</summary>
    public static List<string> NormalizeSources(IEnumerable<string> sources)
    {
        var full = sources.Select(s => Path.TrimEndingDirectorySeparator(Path.GetFullPath(s))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return full.Where(s => !full.Any(o => !string.Equals(o, s, StringComparison.OrdinalIgnoreCase) && Paths.IsSameOrInside(s, o))).ToList();
    }

    public BackupResult Run(CancellationToken ct = default, IProgress<BackupProgress>? progress = null)
    {
        _ct = ct;
        _report = progress;
        _result = new BackupResult();
        _compressWorks = _o.Compression != Compression.Off;
        var started = _o.Clock();
        IDisposable? storeLock = null;
        try
        {
            if (!Directory.Exists(_o.Destination)) throw new IOException(Loc.T($"Das Backup-Volume „{_o.Destination}“ ist nicht verbunden.", $"The backup disk “{_o.Destination}” is not connected."));
            if (_o.SystemMetadata) RefuseLinkedStore();
            storeLock = _store.Lock();

            Phase(Loc.T("Backup wird vorbereitet …", "Preparing backup…"));
            _store.CleanupDeleting();
            if (_o.LimitBytes > 0 && _store.UsageNeedsRecount())
            {
                Phase(Loc.T("Belegter Platz wird ermittelt …", "Measuring space used…"));
                _store.Recount(_ct);
            }
            _usage = _store.State.UsageBytes;
            _baseline = _store.Latest;
            var work = _store.FindInProgress();
            _resuming = work != null;
            work ??= Path.Combine(_store.MachineDir, BackupStore.NameFor(started) + BackupStore.InProgressSuffix);
            _work = work;
            var wanted = NormalizeSources(_o.Sources);

            if (_o.SystemMetadata)
            {
                (_privileged, _sacl) = FileOps.EnablePrivileges();
                ProtectStore(work);
            }
            if (_o.Snapshots != null)
            {
                Phase(Loc.T("Schattenkopie wird erstellt …", "Creating shadow copy…"));
                foreach (var volume in wanted.Select(Path.GetPathRoot).Where(r => r is { Length: 3 } && r[1] == ':').Select(r => r!.ToUpperInvariant()).Distinct())
                    _snapshots[volume] = _o.Snapshots.Create(volume);
            }

            // Vorab-Prüfung, bevor das erste Byte kopiert wird: sonst liefe ein zu großes Backup stundenlang, bis die Platte
            // voll ist, und jeder weitere Versuch scheiterte an derselben Stelle.
            if (_baseline != null && !TestLink(Path.Combine(_store.MachineDir, "probe")))
            {
                _linksWork = false;
                Log.Write(NoLinksText());
            }
            Phase(Loc.T("Platzbedarf wird ermittelt …", "Estimating space needed…"));
            CheckSpace(EstimateNeeded(work, wanted));
            _p.CurrentPath = "";

            Directory.CreateDirectory(work);
            if (_o.SystemMetadata) _meta = new MetadataWriter(work);
            Log.Write(Loc.T($"Backup startet → {work}", $"Backup starting → {work}")
                      + (_resuming ? Loc.T(" (setzt abgebrochenes fort)", " (resuming an interrupted one)") : "")
                      + (_baseline != null ? Loc.T($", Basis {_baseline.Name}", $", based on {_baseline.Name}") : Loc.T(", erstes Backup", ", first backup")));

            Phase(Loc.T("Backup läuft", "Backing up"));
            var sources = new List<string>();
            foreach (var src in wanted)
            {
                _ct.ThrowIfCancellationRequested();
                var mapped = BackupStore.MapSource(src);
                var dst = Path.Combine(work, mapped);
                var prev = _baseline != null ? Path.Combine(_baseline.Path, mapped) : null;
                var read = ReadPath(src);
                if (Directory.Exists(read))
                {
                    sources.Add(src);
                    CopyDirectory(read, src, dst, prev != null && Directory.Exists(prev) ? prev : null, _meta != null ? ShortNameOf(read) : null);
                }
                else if (File.Exists(read))
                {
                    sources.Add(src);
                    Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                    var f = new FileInfo(read);
                    BackUpFile(f, src, dst, prev != null ? new FileInfo(prev) : null, null, (f.Attributes & ExclusionRules.OnlineOnlyAttributes) != 0, _meta != null ? ShortNameOf(read) : null);
                }
                else Skip(src, Loc.T("Quelle nicht gefunden", "Source not found"), SkipKind.Missing);
            }
            // Ohne eine einzige gefundene Quelle wäre das Backup leer – und als Basis müsste das nächste alles neu kopieren.
            if (sources.Count == 0 && wanted.Count > 0)
                throw new IOException(Loc.T("Keine der zu sichernden Quellen wurde gefunden: ", "None of the sources to back up was found: ") + string.Join(", ", wanted));
            if (_resuming) RemoveStaleSources(work, sources);

            Phase(Loc.T("Backup wird abgeschlossen …", "Finishing backup…"));
            var metaBytes = 0L;
            if (_meta != null)
            {
                var entries = _meta.Entries;
                metaBytes = _meta.Complete();
                Log.Write(Loc.T($"Systemdaten festgehalten: {entries:N0} Einträge ({Loc.Size(metaBytes)}){(_sacl ? ", mit SACL" : "")}{(_metaErrors > 0 ? $", {_metaErrors:N0} ohne lesbare Berechtigung" : "")}",
                                $"System data recorded: {entries:N0} entries ({Loc.Size(metaBytes)}){(_sacl ? ", with SACL" : "")}{(_metaErrors > 0 ? $", {_metaErrors:N0} without readable permissions" : "")}"));
            }
            var done = _o.Clock();
            var info = new BackupInfo
            {
                Started = started, Completed = done, FilesSeen = _p.FilesSeen, FilesCopied = _p.FilesCopied, FilesLinked = _p.FilesLinked,
                BytesCopied = _p.BytesCopied, BytesStored = _bytesStored, BytesTotal = _bytesTotal, Skipped = _p.Skipped, SkippedInUse = _p.SkippedInUse,
                OnlineOnly = _p.OnlineOnly, Largest = _largest.OrderByDescending(x => x.Size).ToList(), Sources = sources,
                Version = typeof(BackupEngine).Assembly.GetName().Version?.ToString() ?? "",
            };
            var infoPath = Path.Combine(work, BackupStore.InfoFile);
            Json.Write(infoPath, info);
            var added = _bytesStored + new FileInfo(infoPath).Length + metaBytes;
            var finalDate = done;
            while (Directory.Exists(Path.Combine(_store.MachineDir, BackupStore.NameFor(finalDate)))) finalDate = finalDate.AddSeconds(1);
            var final = Path.Combine(_store.MachineDir, BackupStore.NameFor(finalDate));
            Directory.Move(work, final);
            _store.RecordAdded(Path.GetFileName(final), added);
            _result.Snapshot = new Snapshot(BackupStore.ParseName(BackupStore.NameFor(finalDate))!.Value, final);
            _result.Info = info;
            var compression = _o.Compression == Compression.Off ? ""
                : Loc.T($", Komprimierung {_o.Compression}{(_compressWorks ? "" : " nicht möglich")}", $", compression {_o.Compression}{(_compressWorks ? "" : " not possible")}");
            Log.Write(Loc.T($"Backup fertig: {Path.GetFileName(final)} – {_p.FilesSeen} Dateien, {_p.FilesCopied} kopiert ({Loc.Size(_p.BytesCopied)}, belegt {Loc.Size(_bytesStored)}{compression}), " +
                            $"{_p.FilesLinked} verlinkt, {_p.Skipped} übersprungen (davon {_p.SkippedInUse} geöffnet), {_result.ProblemCount} Probleme, " +
                            $"{_p.OnlineOnly} nur online, {_links} Verknüpfungen nicht verfolgt",
                            $"Backup complete: {Path.GetFileName(final)} – {_p.FilesSeen} files, {_p.FilesCopied} copied ({Loc.Size(_p.BytesCopied)}, stored {Loc.Size(_bytesStored)}{compression}), " +
                            $"{_p.FilesLinked} linked, {_p.Skipped} skipped ({_p.SkippedInUse} in use), {_result.ProblemCount} problems, " +
                            $"{_p.OnlineOnly} online only, {_links} links not followed"));
            if (info.Largest.Count > 0)
                Log.Write(Loc.T("Größte neu kopierte Dateien: ", "Largest newly copied files: ") + string.Join("; ", info.Largest.Select(l => $"{l.Path} ({Loc.Size(l.Size)})")));

            Phase(Loc.T("Alte Backups werden ausgedünnt …", "Thinning old backups…"));
            ThinByAge();
            ThinByLimit();
            _result.Success = true;
        }
        catch (OperationCanceledException)
        {
            _result.Cancelled = true;
            Log.Write(Loc.T("Backup gestoppt (Teilstand bleibt als .inProgress und wird beim nächsten Mal fortgesetzt)",
                            "Backup stopped (the partial backup stays as .inProgress and resumes next time)"));
        }
        catch (Exception ex)
        {
            _result.Error = ex.Message;
            _result.OutOfSpace = ex is OutOfSpaceException;
            Log.Write(Loc.T("Backup fehlgeschlagen: ", "Backup failed: ") + (ex is OutOfSpaceException ? ex.Message : ex.ToString()));
        }
        finally
        {
            _meta?.Dispose();
            foreach (var s in _snapshots.Values) s.Dispose();
            _snapshots.Clear();
            storeLock?.Dispose();
        }
        // Wichtigste zuerst, damit echte Probleme im Protokoll nicht hinter hunderten geöffneten Dateien verschwinden.
        _result.SkippedFiles.AddRange(_skipped.OrderByDescending(s => BackupResult.IsProblem(s.Kind)).Select(s => s.Text));
        foreach (var s in _result.SkippedFiles.Take(200)) Log.Write(Loc.T("  übersprungen: ", "  skipped: ") + s);
        Report(true);
        return _result;
    }

    // ---------- Vorab-Schätzung des Platzbedarfs ----------

    /// <summary>Optimistische Annahme, wie stark komprimierbare Dateien schrumpfen. Optimistisch, weil sie nur über das
    /// Ablehnen entscheidet: ein Backup, das mit guter Komprimierung passen könnte, darf es wenigstens versuchen.</summary>
    private double OptimisticRatio() => _o.Compression switch { Compression.Fast => 0.6, Compression.Strong => 0.5, Compression.Maximum => 0.4, _ => 1.0 };

    private sealed class SpaceEstimate
    {
        public long Files;
        public long Bytes;        // muss neu kopiert werden (unkomprimiert)
        public long PackedBytes;  // davon nicht komprimierbar (Format, Kleinstdatei oder Komprimierung aus)
        public readonly Dictionary<string, long> ByFolder = new(StringComparer.OrdinalIgnoreCase);
        public readonly Stopwatch Time = Stopwatch.StartNew();
    }

    /// <summary>Geht die Quellen mit denselben Regeln durch wie das Backup selbst, kopiert aber nichts. Kosten: nur die
    /// Ordnerauflistungen (Quelle, letztes Backup, beim Fortsetzen der Teilstand).</summary>
    private SpaceEstimate EstimateNeeded(string work, List<string> sources)
    {
        var est = new SpaceEstimate();
        foreach (var src in sources)
        {
            var mapped = BackupStore.MapSource(src);
            var dst = Path.Combine(work, mapped);
            var prev = _baseline != null ? Path.Combine(_baseline.Path, mapped) : null;
            var read = ReadPath(src);
            if (Directory.Exists(read))
                EstimateDirectory(read, src, dst, prev != null && Directory.Exists(prev) ? prev : null, src, null, est);
            else if (File.Exists(read))
            {
                var f = new FileInfo(read);
                EstimateFile(f, src, prev != null ? new FileInfo(prev) : null, _resuming && File.Exists(dst) ? new FileInfo(dst) : null,
                    (f.Attributes & ExclusionRules.OnlineOnlyAttributes) != 0, src, est);
            }
        }
        return est;
    }

    /// <param name="read">wo gelesen wird (in der Schattenkopie)</param>
    /// <param name="orig">derselbe Ordner im laufenden System – für Ausschlüsse, Meldungen und Anzeige</param>
    private void EstimateDirectory(string read, string orig, string dst, string? prev, string root, string? group, SpaceEstimate est)
    {
        var src = new DirectoryInfo(read);
        _ct.ThrowIfCancellationRequested();
        Dictionary<string, FileInfo>? prevFiles = null, existing = null;
        if (prev != null)
            try { prevFiles = new DirectoryInfo(prev).EnumerateFiles().ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase); } catch { }
        if (_resuming && Directory.Exists(dst))
            try { existing = new DirectoryInfo(dst).EnumerateFiles().ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase); } catch { }
        List<FileSystemInfo> entries;
        try { entries = src.EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 }).ToList(); }
        catch { return; }

        foreach (var e in entries)
        {
            FileAttributes attr;
            try { attr = e.Attributes; } catch { continue; }
            var origPath = Path.Combine(orig, e.Name);
            if (_rules.IsExcluded(origPath, e.Name)) continue;
            if ((attr & FileAttributes.ReparsePoint) != 0 && !ExclusionRules.HoldsData(FileOps.ReparseTag(e.FullName))) continue;
            if (e is DirectoryInfo d)
            {
                var p = prev != null ? Path.Combine(prev, d.Name) : null;
                EstimateDirectory(d.FullName, origPath, Path.Combine(dst, d.Name), p != null && Directory.Exists(p) ? p : null, root, group ?? origPath, est);
            }
            else if (e is FileInfo f)
            {
                FileInfo? before = null, ex = null;
                prevFiles?.TryGetValue(f.Name, out before);
                existing?.TryGetValue(f.Name, out ex);
                EstimateFile(f, origPath, before, ex, (attr & ExclusionRules.OnlineOnlyAttributes) != 0, group ?? root, est);
            }
        }
    }

    private void EstimateFile(FileInfo f, string orig, FileInfo? prev, FileInfo? existing, bool onlineOnly, string group, SpaceEstimate est)
    {
        long size;
        DateTime mtime;
        try { size = f.Length; mtime = f.LastWriteTimeUtc; } catch { return; }
        est.Files++;
        _p.EstimateFiles = est.Files;
        _p.EstimateBytes = est.Bytes;
        _p.CurrentPath = orig;
        Report();
        if (existing != null && existing.Length == size && existing.LastWriteTimeUtc == mtime) return; // schon im Teilstand
        if (prev != null && _linksWork && prev.Exists && prev.Length == size && prev.LastWriteTimeUtc == mtime) return; // Hardlink
        if (onlineOnly) return; // wird nie heruntergeladen
        est.Bytes += size;
        if (_o.Compression == Compression.Off || size < MinCompressBytes || PackedExtensions.Contains(f.Extension)) est.PackedBytes += size;
        est.ByFolder[group] = est.ByFolder.GetValueOrDefault(group) + size;
    }

    /// <summary>Lehnt ein Backup ab, das sicher nicht passt: weder ins Limit noch auf das Volume, auch wenn alle älteren
    /// Backups gelöscht würden und die Komprimierung gut greift. Alles andere läuft an; knapper Platz wird dann wie bisher
    /// unterwegs durch Löschen alter Backups geschaffen.</summary>
    private void CheckSpace(SpaceEstimate est)
    {
        var optimistic = est.PackedBytes + (long)((est.Bytes - est.PackedBytes) * OptimisticRatio());
        var free = FileOps.FreeSpace(_o.Destination);
        var freeText = free >= 0 ? Loc.Size(free) : Loc.T("unbekannt", "unknown");
        Log.Write(Loc.T($"Platzbedarf ermittelt in {est.Time.Elapsed.TotalSeconds:0.0} s: {est.Files:N0} Dateien geprüft, {Loc.Size(est.Bytes)} neu zu sichern",
                        $"Space needed estimated in {est.Time.Elapsed.TotalSeconds:0.0} s: {est.Files:N0} files checked, {Loc.Size(est.Bytes)} to back up")
                  + (optimistic < est.Bytes ? Loc.T($" (komprimiert vielleicht ab {Loc.Size(optimistic)})", $" (compressed perhaps from {Loc.Size(optimistic)})") : "")
                  + Loc.T($", frei {freeText}", $", free {freeText}"));
        if (_o.LimitBytes > 0 && optimistic > _o.LimitBytes)
            throw new OutOfSpaceException(TooLargeText(est, optimistic, Loc.T($"das eingestellte Limit erlaubt nur {Loc.Size(_o.LimitBytes)}", $"the space limit only allows {Loc.Size(_o.LimitBytes)}")));
        if (free < 0) return; // manche Netzlaufwerke melden keinen freien Platz
        var usable = Math.Max(0, free - _o.MinFreeBytes);
        if (optimistic <= usable) return;
        if (_store.List().Any(s => _baseline == null || s.Path != _baseline.Path))
        {
            // Mehr als alles, was die Ablage belegt, lässt sich durch Löschen nicht gewinnen (die Basis bleibt sogar).
            if (_store.UsageNeedsRecount())
            {
                Phase(Loc.T("Belegter Platz wird ermittelt …", "Measuring space used…"));
                _store.Recount(_ct);
                _usage = _store.State.UsageBytes;
            }
            if (optimistic <= usable + _store.State.UsageBytes)
            {
                Log.Write(Loc.T("Platz reicht voraussichtlich erst, wenn ältere Backups gelöscht werden.", "Space will probably only suffice once older backups are deleted."));
                return;
            }
            usable += _store.State.UsageBytes;
        }
        throw new OutOfSpaceException(TooLargeText(est, optimistic, Loc.T($"verfügbar sind höchstens {Loc.Size(usable)}", $"at most {Loc.Size(usable)} is available")));
    }

    private static string TooLargeText(SpaceEstimate est, long optimistic, string why)
    {
        var need = optimistic < est.Bytes ? $"{Loc.Size(optimistic)}–{Loc.Size(est.Bytes)}" : Loc.Size(est.Bytes);
        var biggest = string.Join(", ", est.ByFolder.OrderByDescending(x => x.Value).Take(3)
            .Select(x => $"{(Path.GetFileName(x.Key.TrimEnd('\\')) is { Length: > 0 } n ? n : x.Key)} ({Loc.Size(x.Value)})"));
        return Loc.T($"Auf dem Backup-Volume ist nicht genug Platz für dieses Backup: es braucht etwa {need}, {why}. Am meisten Platz brauchen: {biggest}. Schließe große Ordner aus oder nimm ein größeres Laufwerk.",
                     $"There is not enough space on the backup disk for this backup: it needs about {need}, {why}. Taking the most space: {biggest}. Exclude large folders or use a larger drive.");
    }

    // ---------- Sichern ----------

    /// <summary>Lesepfad eines Originalpfads: in der Schattenkopie seines Volumes, wenn es eine gibt.</summary>
    private string ReadPath(string original)
    {
        var root = Path.GetPathRoot(original);
        return root != null && _snapshots.TryGetValue(root, out var s) ? s.Root + original[root.Length..] : original;
    }

    private string Rel(string target) => Path.GetRelativePath(_work, target);

    /// <summary>Systemdaten eines Eintrags lesen; zählt, wenn das nicht geht (die Daten werden trotzdem gesichert).</summary>
    private FileOps.ItemMetadata? Inspect(string read, bool withReparse)
    {
        var m = FileOps.Inspect(read, _sacl, withReparse);
        if (m?.Security == null) _metaErrors++;
        return m;
    }

    /// <param name="read">wo gelesen wird (in der Schattenkopie)</param>
    /// <param name="orig">derselbe Ordner im laufenden System – für Ausschlüsse, Meldungen und Anzeige</param>
    /// <param name="shortName">kurzer 8.3-Name des Ordners (Systemsicherung)</param>
    private void CopyDirectory(string read, string orig, string dst, string? prev, string? shortName = null)
    {
        _ct.ThrowIfCancellationRequested();
        var src = new DirectoryInfo(read);
        Directory.CreateDirectory(dst);
        if (_meta != null)
        {
            FileAttributes dirAttributes;
            try { dirAttributes = src.Attributes; } catch { dirAttributes = FileAttributes.Directory; }
            _meta.Add(new MetaEntry(Rel(dst), MetaKind.Directory, dirAttributes, _meta.SecurityId(Inspect(read, false)?.Security), null, shortName));
        }
        Dictionary<string, FileInfo>? prevFiles = null;
        if (prev != null)
        {
            try { prevFiles = new DirectoryInfo(prev).EnumerateFiles().ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase); }
            catch (Exception ex) { Log.Write(Loc.T($"Basis nicht lesbar: {prev}: {ex.Message}", $"Previous backup not readable: {prev}: {ex.Message}")); }
        }
        Dictionary<string, FileSystemInfo>? existing = null;
        if (_resuming)
        {
            try { existing = new DirectoryInfo(dst).EnumerateFileSystemInfos().ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase); }
            catch { }
        }

        IEnumerable<FileSystemInfo> entries;
        try { entries = src.EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 }).ToList(); }
        catch (Exception ex) { Skip(orig, ex.Message, Classify(ex)); return; }

        var shorts = _meta != null ? ShortNames(read) : null; // kurze 8.3-Namen, eine Abfrage je Ordner
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
        {
            _ct.ThrowIfCancellationRequested();
            FileAttributes attr;
            try { attr = e.Attributes; } catch { continue; }
            var sn = shorts?.GetValueOrDefault(e.Name);
            var origPath = Path.Combine(orig, e.Name);
            var target = Path.Combine(dst, e.Name);
            if (_rules.IsExcluded(origPath, e.Name))
            {
                // Systemsicherung: ausgeschlossene Ordner (Temp, Caches) leer, aber mit ihren Rechten festhalten.
                if (_meta != null && e is DirectoryInfo && (attr & FileAttributes.ReparsePoint) == 0 && !_rules.ExcludedByName(e.Name))
                {
                    seen.Add(e.Name);
                    KeepEmpty(e.FullName, target, attr, sn);
                }
                continue;
            }
            if ((attr & FileAttributes.ReparsePoint) != 0)
            {
                var tag = FileOps.ReparseTag(e.FullName);
                if (!ExclusionRules.HoldsData(tag))
                {
                    if (_meta != null) RecordReparse(e.FullName, origPath, target, attr, e is DirectoryInfo, sn); // Systemsicherung: als Verknüpfung festhalten
                    else if (e is FileInfo) Skip(origPath, Loc.T($"Verknüpfung oder Sonderdatei (Reparse-Tag 0x{tag:X8})", $"Link or special file (reparse tag 0x{tag:X8})"), SkipKind.Link);
                    else _links++;
                    continue;
                }
            }
            seen.Add(e.Name);
            if (e is DirectoryInfo d)
            {
                var p = prev != null ? Path.Combine(prev, d.Name) : null;
                CopyDirectory(d.FullName, origPath, target, p != null && Directory.Exists(p) ? p : null, sn);
            }
            else if (e is FileInfo f)
            {
                FileInfo? before = null;
                prevFiles?.TryGetValue(f.Name, out before);
                FileSystemInfo? ex = null;
                existing?.TryGetValue(f.Name, out ex);
                BackUpFile(f, origPath, target, before, ex as FileInfo, (attr & ExclusionRules.OnlineOnlyAttributes) != 0, sn);
            }
        }

        // Beim Fortsetzen: was seit dem Abbruch an der Quelle verschwunden ist, auch im Backup entfernen.
        if (existing != null)
            foreach (var (name, info) in existing)
                if (!seen.Contains(name))
                    try { if (info is DirectoryInfo) BackupStore.DeleteTree(info.FullName); else FileOps.DeleteFile(info.FullName); } catch { }

        try
        {
            Directory.SetLastWriteTimeUtc(dst, src.LastWriteTimeUtc);
            if (_meta != null) Directory.SetCreationTimeUtc(dst, src.CreationTimeUtc);
        }
        catch { }
    }

    /// <summary>Kurze 8.3-Namen eines Ordners (Name → Kurzname), mit einer einzigen Abfrage; null, wenn nicht lesbar.</summary>
    private static Dictionary<string, string>? ShortNames(string dir)
    {
        try { return FileOps.ListWithIds(dir).Where(x => x.ShortName != null).ToDictionary(x => x.Name, x => x.ShortName!, StringComparer.OrdinalIgnoreCase); }
        catch { return null; }
    }

    /// <summary>Kurzname einer einzelnen Quelle (aus der Liste ihres übergeordneten Ordners).</summary>
    private static string? ShortNameOf(string path)
    {
        var parent = Path.GetDirectoryName(path.TrimEnd('\\'));
        return parent == null ? null : ShortNames(parent)?.GetValueOrDefault(Path.GetFileName(path.TrimEnd('\\')));
    }

    /// <summary>Ausgeschlossener Ordner in der Systemsicherung: leer anlegen und mit Attributen und Rechten festhalten, damit
    /// er nach einer Wiederherstellung wieder da ist (Windows und Programme rechnen etwa mit C:\Windows\Temp).</summary>
    private void KeepEmpty(string read, string target, FileAttributes attributes, string? shortName)
    {
        try
        {
            Directory.CreateDirectory(target);
            // Beim Fortsetzen kann dort schon Inhalt aus einer Zeit liegen, in der der Ordner noch nicht ausgeschlossen war.
            foreach (var old in new DirectoryInfo(target).EnumerateFileSystemInfos())
                if (old is DirectoryInfo) BackupStore.DeleteTree(old.FullName); else FileOps.DeleteFile(old.FullName);
            _meta!.Add(new MetaEntry(Rel(target), MetaKind.Directory, attributes, _meta.SecurityId(Inspect(read, false)?.Security), null, shortName));
            var src = new DirectoryInfo(read);
            Directory.SetLastWriteTimeUtc(target, src.LastWriteTimeUtc);
            Directory.SetCreationTimeUtc(target, src.CreationTimeUtc);
        }
        catch (Exception ex) { Log.Write(Loc.T($"Leerer Ordner nicht angelegt: {target}: {ex.Message}", $"Empty folder not created: {target}: {ex.Message}")); }
    }

    /// <summary>Systemsicherung: Junction, Symlink oder App-Alias wird nicht verfolgt, sondern mit seinen Verweisdaten
    /// festgehalten – die Wiederherstellung legt ihn wieder genauso an (etwa „C:\Dokumente und Einstellungen“).</summary>
    private void RecordReparse(string read, string orig, string target, FileAttributes attributes, bool directory, string? shortName)
    {
        var m = Inspect(read, withReparse: true);
        if (m?.Reparse == null)
        {
            Skip(orig, Loc.T("Verknüpfungspunkt nicht lesbar", "Reparse point not readable"), SkipKind.Error);
            return;
        }
        _meta!.Add(new MetaEntry(Rel(target), directory ? MetaKind.ReparseDirectory : MetaKind.ReparseFile, attributes, _meta.SecurityId(m.Security), m.Reparse, shortName));
        _links++;
    }

    /// <summary>Sichert eine Datei; in der Systemsicherung zusätzlich ihre Systemdaten und Hardlink-Gruppen: mehrere Namen
    /// derselben Datei (in Windows häufig, etwa System32 ↔ WinSxS) werden auch im Backup wieder Namen derselben Datei.</summary>
    private void BackUpFile(FileInfo f, string orig, string target, FileInfo? prev, FileInfo? existing, bool onlineOnly, string? shortName = null)
    {
        if (_meta == null)
        {
            BackUpData(f, orig, target, prev, existing, onlineOnly);
            return;
        }
        var m = Inspect(f.FullName, withReparse: false);
        if (m is { Links: > 1 } && _sourceLinks.TryGetValue(m.FileId, out var first))
        {
            if (existing != null && !Unlink(existing.FullName)) { Skip(orig, NotReplaceableText(), SkipKind.Error); return; }
            if (FileOps.CreateHardLink(target, first))
            {
                _p.FilesSeen++;
                _p.FilesLinked++;
                _meta.Add(new MetaEntry(Rel(target), MetaKind.File, f.Attributes, _meta.SecurityId(m.Security), null, shortName));
                return;
            }
        }
        if (!BackUpData(f, orig, target, prev, existing, onlineOnly)) return;
        if (m is { Links: > 1 }) _sourceLinks.TryAdd(m.FileId, target);
        _meta.Add(new MetaEntry(Rel(target), MetaKind.File, f.Attributes, _meta.SecurityId(m?.Security), null, shortName));
    }

    /// <summary>Bringt die Daten einer Datei ins Backup (übernehmen, verlinken oder kopieren). true, wenn sie danach dort liegt.</summary>
    private bool BackUpData(FileInfo f, string orig, string target, FileInfo? prev, FileInfo? existing, bool onlineOnly)
    {
        long size;
        DateTime mtime;
        try { size = f.Length; mtime = f.LastWriteTimeUtc; }
        catch (Exception ex) { Skip(orig, ex.Message, Classify(ex)); return false; }
        _p.FilesSeen++;
        _p.CurrentPath = orig;
        _bytesTotal += size;
        Report();

        // Fortsetzen: schon im abgebrochenen Lauf gesichert? Mit nur einem Link wurde die Datei damals kopiert und
        // belegt Platz, der noch in keiner Buchführung steckt.
        if (existing != null)
        {
            if (existing.Length == size && existing.LastWriteTimeUtc == mtime)
            {
                if (FileOps.LinkCount(existing.FullName) == 1)
                {
                    // Gehört nur diesem Backup: darf (nach-)komprimiert werden, etwa wenn der abgebrochene Lauf
                    // von einer älteren Version oder ohne Komprimierung stammt.
                    TryCompress(existing.FullName, size);
                    _p.FilesCopied++;
                    _p.BytesCopied += size;
                    _bytesStored += FileOps.StoredSize(existing.FullName);
                }
                else _p.FilesLinked++;
                return true;
            }
            if (!Unlink(existing.FullName)) { Skip(orig, NotReplaceableText(), SkipKind.Error); return false; }
        }

        // prev stammt aus der Ordnerauflistung des letzten Backups: Größe und Zeit sind ohne weiteren Plattenzugriff bekannt.
        if (prev != null && _linksWork && prev.Exists && prev.Length == size && prev.LastWriteTimeUtc == mtime)
        {
            if (FileOps.CreateHardLink(target, prev.FullName))
            {
                // Backups älterer Versionen nachträglich schützen (das Attribut gilt für alle Links der Datei).
                if ((prev.Attributes & FileAttributes.ReadOnly) == 0)
                    try { File.SetAttributes(target, (prev.Attributes & ExclusionRules.KeptAttributes) | FileAttributes.ReadOnly); } catch { }
                _p.FilesLinked++;
                return true;
            }
            // Mögliche Gründe: Ziel ist kein NTFS (exFAT/FAT32), Server ohne Hardlinks, 1023-Link-Grenze erreicht.
            if (_p.FilesLinked == 0 && _p.FilesCopied == 0 && !TestLink(target))
            {
                _linksWork = false;
                Log.Write(NoLinksText());
            }
        }
        if (onlineOnly)
        {
            Skip(orig, Loc.T("nur online verfügbar – nicht heruntergeladen", "available online only – not downloaded"), SkipKind.OnlineOnly);
            return false;
        }
        return Copy(f, orig, target, size, mtime);
    }

    private bool TestLink(string target)
    {
        var dir = Path.GetDirectoryName(target)!;
        var a = Path.Combine(dir, ".timebackupbox-linktest");
        var b = a + "2";
        try
        {
            File.WriteAllText(a, "x");
            return FileOps.CreateHardLink(b, a);
        }
        catch { return false; }
        finally { try { File.Delete(a); File.Delete(b); } catch { } }
    }

    private bool Copy(FileInfo f, string orig, string target, long size, DateTime mtime)
    {
        // Nie in eine vorhandene Datei schreiben: sie kann ein Hardlink auf ältere Backups sein, die sonst mitverändert würden.
        if (File.Exists(target) && !Unlink(target)) { Skip(orig, NotReplaceableText(), SkipKind.Error); return false; }
        for (var attempt = 0; ; attempt++)
        {
            EnsureSpace(size);
            try
            {
                CopyData(f.FullName, target);
                var copied = new FileInfo(target).Length; // kann von der Auflistung abweichen, wenn die Datei gerade wächst
                TryCompress(target, copied);
                File.SetCreationTimeUtc(target, f.CreationTimeUtc);
                File.SetLastWriteTimeUtc(target, mtime);
                // Schreibgeschützt ablegen: wer eine Datei im Backup öffnet und speichert, würde sonst alle Backups verändern,
                // die sie per Hardlink teilen.
                File.SetAttributes(target, (f.Attributes & ExclusionRules.KeptAttributes) | FileAttributes.ReadOnly);
                _p.FilesCopied++;
                _p.BytesCopied += copied;
                _bytesStored += FileOps.StoredSize(target);
                NoteLarge(orig, copied);
                return true;
            }
            catch (IOException ex) when (IsDiskFull(ex) && attempt == 0)
            {
                TryDelete(target);
                if (!DeleteOldest()) throw new OutOfSpaceException(OutOfSpaceText());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDelete(target);
                if (IsDiskFull(ex)) throw new OutOfSpaceException(OutOfSpaceText());
                Skip(orig, ex.Message, Classify(ex));
                return false;
            }
        }
    }

    /// <summary>Liest auch Dateien, die ein anderes Programm zum Schreiben geöffnet hat (sofern es Mitlesen erlaubt), und
    /// in der Systemsicherung auch solche ohne Leserecht (mit Backup-Rechten). Legt das Ziel immer neu an und überschreibt
    /// nie eine vorhandene Datei. File.Copy nimmt alternative Datenströme mit.</summary>
    private void CopyData(string source, string target)
    {
        try
        {
            File.Copy(source, target, false);
            return;
        }
        catch (IOException) when (File.Exists(source)) { }
        catch (UnauthorizedAccessException) when (_privileged) { }
        TryDelete(target); // Rest des fehlgeschlagenen Versuchs; ein Link würde dabei nur entfernt, nie verändert
        using var input = _privileged ? FileOps.OpenForBackup(source)
            : new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan);
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
        input.CopyTo(output, 1 << 20);
    }

    /// <summary>Systemsicherung: Die Ablage enthält dann Daten aller Benutzer und die Registry (samt Kennwort-Hashes). Nur
    /// SYSTEM, Administratoren und der eingerichtete Benutzer dürfen sie lesen; neue Backups erben das. Gesetzt wird nur der
    /// Ordner der Ablage selbst, ohne Durchgang durch den Baum (der bei Millionen Hardlinks jeden Lauf um Stunden verlängerte);
    /// ältere Backups aus der Zeit davor enthalten ohnehin nur Benutzerordner. Ein angefangenes Backup bekommt die Rechte
    /// aber durchgereicht, denn dort hinein kommen jetzt Systemdaten. Lassen sich die Rechte nicht setzen, wird nicht gesichert.</summary>
    private void ProtectStore(string work)
    {
        if (_o.OwnerSid == null) return;
        var dir = _store.MachineDir;
        var wanted = StoreSecurity(_o.OwnerSid);
        // Gehört der Ordner einem Benutzer (etwa weil er ihn vorab angelegt hat), könnte der die Rechte jederzeit zurückdrehen.
        if (_privileged) wanted.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        var current = new DirectoryInfo(dir).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        if (SameRules(current, wanted) && (!_privileged || current.GetOwner(typeof(SecurityIdentifier)) == wanted.GetOwner(typeof(SecurityIdentifier)))) return;
        FileOps.SetSecurity(dir, wanted.GetSecurityDescriptorBinaryForm(), _privileged);
        if (Directory.Exists(work))
        {
            var inherit = new DirectorySecurity();
            inherit.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
            new DirectoryInfo(work).SetAccessControl(inherit);
        }
        Log.Write(Loc.T("Ablage geschützt: nur SYSTEM, Administratoren und ", "Store protected: only SYSTEM, administrators and ") + _o.OwnerSid);
    }

    /// <summary>Mit Systemrechten nie durch einen Verknüpfungspunkt schreiben, den jemand an die Stelle der Ablage gesetzt
    /// hat – sonst landeten Backup-Dateien (deren Inhalt ein Benutzer mitbestimmt) an beliebiger Stelle, etwa in Windows.</summary>
    private void RefuseLinkedStore()
    {
        var dir = _store.MachineDir;
        Directory.CreateDirectory(dir);
        foreach (var d in new[] { Path.GetDirectoryName(dir)!, dir })
            if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0)
                throw new IOException(Loc.T($"Die Ablage ist ein Verknüpfungspunkt und wird nicht benutzt: {d}", $"The store is a link and will not be used: {d}"));
    }

    public static DirectorySecurity StoreSecurity(string ownerSid)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(ownerSid), FileSystemRights.Modify, inherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    /// <summary>Gleiche ausdrückliche Regeln und gleicher Schutz vor Vererbung (die Reihenfolge zählt nicht).</summary>
    private static bool SameRules(DirectorySecurity a, DirectorySecurity b)
    {
        static HashSet<string> Rules(DirectorySecurity s) => s.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(r => $"{r.AccessControlType}|{r.IdentityReference.Value}|{(int)r.FileSystemRights}|{r.InheritanceFlags}|{r.PropagationFlags}").ToHashSet();
        return a.AreAccessRulesProtected == b.AreAccessRulesProtected && Rules(a).SetEquals(Rules(b));
    }

    private static bool IsDiskFull(Exception ex) => (ex.HResult & 0xFFFF) is 0x70 or 0x27;

    /// <summary>Gesperrt (ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION) ist erwartbar, kein Zugriff ist ein echtes Problem.</summary>
    public static SkipKind Classify(Exception ex) => ex switch
    {
        FileNotFoundException or DirectoryNotFoundException => SkipKind.Vanished,
        UnauthorizedAccessException => SkipKind.Denied,
        IOException io when (io.HResult & 0xFFFF) is 0x20 or 0x21 => SkipKind.InUse,
        _ => SkipKind.Error,
    };

    private static void TryDelete(string p)
    {
        try { if (File.Exists(p)) FileOps.DeleteFile(p); } catch { }
    }

    /// <summary>Entfernt eine Datei aus dem laufenden Backup; true, wenn sie danach weg ist.</summary>
    private static bool Unlink(string p)
    {
        TryDelete(p);
        return !File.Exists(p);
    }

    private static string NoLinksText() => Loc.T("Ziel unterstützt keine Hardlinks – jedes Backup wird vollständig kopiert.",
        "The destination does not support hard links – every backup is copied in full.");

    private static string NotReplaceableText() => Loc.T("Ältere Fassung im laufenden Backup ließ sich nicht ersetzen", "Older version in the running backup could not be replaced");

    private static string OutOfSpaceText() => Loc.T("Auf dem Backup-Volume ist nicht genug Platz, auch nachdem alle älteren Backups gelöscht wurden.",
        "There is not enough space on the backup disk, even after deleting all older backups.");

    private void EnsureSpace(long size)
    {
        while (true)
        {
            var free = FileOps.FreeSpace(_o.Destination);
            var overLimit = _o.LimitBytes > 0 && _usage + _bytesStored + size > _o.LimitBytes; // size: unkomprimiert, also die Obergrenze
            var tooFull = free >= 0 && free - size < _o.MinFreeBytes;
            if (!overLimit && !tooFull) return;
            if (!DeleteOldest()) throw new OutOfSpaceException(OutOfSpaceText());
        }
    }

    /// <summary>Platz-Ausdünnung: ältestes Backup löschen, nie aber die Basis des laufenden Backups.</summary>
    private bool DeleteOldest()
    {
        var victim = _store.List().FirstOrDefault(s => _baseline == null || s.Path != _baseline.Path);
        if (victim == null) return false;
        Phase(Loc.T("Ältestes Backup wird gelöscht, um Platz zu schaffen …", "Deleting oldest backup to make room…"));
        _store.Delete(victim);
        _usage = _store.State.UsageBytes;
        _result.Thinned.Add(victim.Date);
        Phase(Loc.T("Backup läuft", "Backing up"));
        return true;
    }

    private void ThinByAge()
    {
        var all = _store.List();
        foreach (var d in Thinning.ToDelete(all.Select(s => s.Date), _o.Clock()))
        {
            var s = all.First(x => x.Date == d);
            try { _store.Delete(s); _result.Thinned.Add(d); }
            catch (Exception ex) { Log.Write(Loc.T($"Ausdünnen fehlgeschlagen ({s.Path}): {ex.Message}", $"Thinning failed ({s.Path}): {ex.Message}")); }
        }
    }

    private void ThinByLimit()
    {
        if (_o.LimitBytes <= 0) return;
        while (_store.State.UsageBytes > _o.LimitBytes)
        {
            var list = _store.List();
            if (list.Count <= 1) break;
            _store.Delete(list[0]);
            _result.Thinned.Add(list[0].Date);
        }
    }

    private static void RemoveStaleSources(string work, List<string> sources)
    {
        var keep = sources.Select(BackupStore.MapSource).ToList();
        foreach (var top in Directory.EnumerateDirectories(work))
        {
            var name = Path.GetFileName(top);
            if (!keep.Any(k => k.Split('\\')[0].Equals(name, StringComparison.OrdinalIgnoreCase)))
                try { BackupStore.DeleteTree(top); } catch { }
        }
    }

    /// <summary>Komprimiert eine Datei dieses Backups, sofern eingeschaltet und sinnvoll. Kann das Ziel es grundsätzlich
    /// nicht (Netzwerkfreigabe, exFAT), wird es für den Rest des Laufs nicht mehr versucht.</summary>
    private void TryCompress(string path, long size)
    {
        if (!_compressWorks || size < MinCompressBytes || PackedExtensions.Contains(Path.GetExtension(path))) return;
        if (FileOps.Compress(path, _o.Compression.WofAlgorithm()) == CompressOutcome.Unsupported)
        {
            _compressWorks = false;
            Log.Write(Loc.T("Das Backup-Volume unterstützt keine Komprimierung (nur NTFS) – Dateien werden unkomprimiert gesichert.",
                            "The backup disk does not support compression (NTFS only) – files are backed up uncompressed."));
        }
    }

    private void NoteLarge(string path, long size)
    {
        if (size < LargeFileBytes) return;
        _largest.Add(new LargeFile { Path = path, Size = size });
        if (_largest.Count > 5) _largest.Remove(_largest.MinBy(x => x.Size)!);
    }

    private void Skip(string path, string reason, SkipKind kind)
    {
        switch (kind)
        {
            case SkipKind.OnlineOnly: _p.OnlineOnly++; break;
            case SkipKind.Link or SkipKind.Vanished: break;
            default:
                _p.Skipped++;
                if (kind == SkipKind.InUse) _p.SkippedInUse++;
                break;
        }
        if (BackupResult.IsProblem(kind))
        {
            _result.ProblemCount++;
            if (_result.Problems.Count < 500) _result.Problems.Add(path);
        }
        if (_skipped.Count < 500 || (BackupResult.IsProblem(kind) && _skipped.Count < 1000)) _skipped.Add((kind, $"{path} – {reason}"));
    }

    private void Phase(string text)
    {
        _p.Phase = text;
        Report(true);
    }

    private void Report(bool force = false)
    {
        if (_report == null || (!force && _tick.ElapsedMilliseconds < 150)) return;
        _tick.Restart();
        _report.Report(_p.Clone());
    }
}
