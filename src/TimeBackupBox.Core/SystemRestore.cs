namespace TimeBackupBox.Core;

/// <summary>Stand einer Wiederherstellung.</summary>
public sealed class RestoreProgress
{
    public string Phase { get; set; } = "";
    public long FilesTotal { get; set; }
    public long FilesDone { get; set; }
    public long BytesTotal { get; set; }
    public long BytesDone { get; set; }
    public string CurrentPath { get; set; } = "";
    public int Problems { get; set; }
}

public sealed class RestoreReport
{
    public long Files { get; set; }
    public long Links { get; set; }
    public long Reparse { get; set; }
    public long Directories { get; set; }
    public long Bytes { get; set; }
    /// <summary>Gesetzte kurze 8.3-Namen.</summary>
    public long ShortNames { get; set; }
    public int ProblemCount { get; set; }
    public List<string> Problems { get; } = [];
    public TimeSpan Duration { get; set; }
}

/// <summary>Stellt eine Systemsicherung auf ein leeres Ziel zurück (Schritt 2 von „Time Machine für Windows“): alle
/// Dateien mit Inhalt (samt alternativer Datenströme), die Hardlink-Gruppen von Windows (System32 ↔ WinSxS), die
/// Verknüpfungspunkte mit ihren gesicherten Verweisdaten und zuletzt Zeiten, Attribute und Berechtigungen genau so, wie
/// sie waren – Besitzer (etwa TrustedInstaller), DACL mit Vererbungs-Kennzeichen, SACL. Grundlage ist die Begleitdatei
/// system.tbbmeta; der Ordnerbaum des Backups liefert die Daten.
/// Läuft im Rettungssystem als SYSTEM (mit Wiederherstellungsrecht); ohne Adminrechte – in den Tests – gelingt alles
/// außer fremden Besitzern und Symlinks.</summary>
public sealed class SystemRestore(string snapshot, string sourceRoot, string targetRoot, Action<string>? log = null)
{
    /// <summary>Attribute, die sich setzen lassen und zur Datei gehören (nicht zur Speicherart wie Komprimierung).</summary>
    private const FileAttributes Settable = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive | FileAttributes.NotContentIndexed;
    private const int MaxListed = 500;

    private readonly Action<string> _log = log ?? (_ => { });

    /// <summary>Schaltet vor dem Setzen der Kurznamen das Anlegen von 8.3-Namen auf dem Ziel-Volume ein; false, wenn das
    /// nicht ging. Ohne Angabe wird es einfach versucht.</summary>
    public Func<bool>? EnableShortNames { get; init; }

    public static bool IsSystemBackup(string snapshot) => File.Exists(Path.Combine(snapshot, MetadataWriter.FileName));

    /// <summary>Gesicherte Quellen einer Systemsicherung – die obersten Ordner, etwa „C“ oder „D“.</summary>
    public static List<string> Roots(string snapshot) =>
        Directory.GetDirectories(snapshot).Select(d => Path.GetFileName(d)).Order(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Dateien und Bytes einer Quelle im Backup; mehrere Namen derselben Datei zählen beim Platz einmal.
    /// Liest nur Ordnerlisten (schnell, auch bei Hunderttausenden Dateien).</summary>
    public static (long Files, long Bytes) Measure(string snapshot, string root, CancellationToken ct = default)
    {
        var seen = new HashSet<long>();
        long files = 0, bytes = 0;
        var stack = new Stack<string>();
        stack.Push(Path.Combine(snapshot, root));
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            foreach (var e in FileOps.ListWithIds(dir))
            {
                if ((e.Attributes & FileAttributes.Directory) != 0)
                {
                    if ((e.Attributes & FileAttributes.ReparsePoint) == 0) stack.Push(Path.Combine(dir, e.Name));
                    continue;
                }
                files++;
                if (!HasIdentity(e.FileId) || seen.Add(e.FileId)) bytes += e.Size;
            }
        }
        return (files, bytes);
    }

    /// <summary>0 und -1 sind keine echten Datei-IDs (FILE_INVALID_FILE_ID, etwa wenn ein Dateisystem keine eindeutige
    /// 64-Bit-ID hat) – solche Dateien dürfen nie als Hardlinks zusammengelegt werden.</summary>
    private static bool HasIdentity(long fileId) => fileId is not (0 or -1);

    private string TargetOf(string metaPath) =>
        metaPath.Length == sourceRoot.Length ? targetRoot : Path.Combine(targetRoot, metaPath[(sourceRoot.Length + 1)..]);

    public RestoreReport Run(CancellationToken ct = default, IProgress<RestoreProgress>? progress = null, long bytesTotal = 0)
    {
        var started = DateTime.Now;
        var report = new RestoreReport();
        var p = new RestoreProgress { BytesTotal = bytesTotal };
        var (all, security) = MetadataWriter.Read(Path.Combine(snapshot, MetadataWriter.FileName));
        var prefix = sourceRoot + "\\";
        var entries = all.Where(e => e.Path.Equals(sourceRoot, StringComparison.OrdinalIgnoreCase) || e.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        if (entries.Count == 0) throw new InvalidDataException(Loc.T($"Im Backup gibt es keine Systemdaten für „{sourceRoot}“.", $"The backup has no system data for “{sourceRoot}”."));
        var (_, sacl) = FileOps.EnablePrivileges();
        p.FilesTotal = entries.Count(e => e.Kind == MetaKind.File);
        Directory.CreateDirectory(targetRoot);
        _log(Loc.T($"Wiederherstellung: {Path.Combine(snapshot, sourceRoot)} → {targetRoot}, {entries.Count:N0} Einträge", $"Restore: {Path.Combine(snapshot, sourceRoot)} → {targetRoot}, {entries.Count:N0} entries"));

        var last = DateTime.MinValue;
        void Report(bool force = false)
        {
            if (progress == null || (!force && (DateTime.Now - last).TotalMilliseconds < 200)) return;
            last = DateTime.Now;
            progress.Report(p);
        }
        void Problem(string path, string message)
        {
            report.ProblemCount++;
            p.Problems = report.ProblemCount;
            if (report.Problems.Count < MaxListed) report.Problems.Add($"{path}: {message}");
            if (report.ProblemCount <= 200) _log(Loc.T("Problem: ", "Problem: ") + $"{path}: {message}");
        }

        // 1. Ordner, Daten, Hardlinks und Verknüpfungspunkte – in der Reihenfolge der Sicherung (Ordner vor ihrem Inhalt).
        p.Phase = Loc.T("Dateien werden zurückgeschrieben", "Writing files back");
        Report(true);
        var firstOfFile = new Dictionary<long, (int Index, long Size)>(); // Datei-ID im Backup → erster Eintrag mit diesen Daten
        var listings = new Dictionary<string, Dictionary<string, DirEntry>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < entries.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var e = entries[i];
            var target = TargetOf(e.Path);
            var backup = Path.Combine(snapshot, e.Path);
            p.CurrentPath = target;
            try
            {
                Create(e, i, target, backup);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !IsDiskFull(ex))
            {
                // Ist das Backup-Laufwerk weg (abgezogen, Strom), wäre jeder weitere Eintrag ein Fehler: abbrechen statt
                // am Ende ein halbes Windows als fertig zu melden.
                if (!Directory.Exists(snapshot)) throw new IOException(Loc.T("Das Backup-Laufwerk ist nicht mehr erreichbar – Wiederherstellung abgebrochen.", "The backup drive is no longer reachable – restore aborted."), ex);
                Problem(target, ex.Message);
            }
            Report();
        }

        // 1b. Kurze 8.3-Namen. Beim Anlegen waren sie auf dem Volume abgeschaltet (sonst erfände NTFS welche, die es im
        // Original nie gab); jetzt werden genau die gesicherten gesetzt. Sie sind eindeutig wie im Original, also kann
        // keiner mit einem anderen zusammenstoßen.
        var named = entries.Where(e => e.ShortName != null && e.Path.Length > sourceRoot.Length).ToList();
        if (named.Count > 0)
        {
            if (!FileOps.CanRestore) _log(Loc.T("Kurznamen übersprungen (ohne Wiederherstellungsrecht).", "Short names skipped (no restore privilege)."));
            else if (EnableShortNames != null && !EnableShortNames()) Problem(targetRoot, Loc.T("Kurze 8.3-Namen ließen sich auf dem Volume nicht einschalten – sie fehlen.", "Short 8.3 names could not be enabled on the volume – they are missing."));
            else
            {
                p.Phase = Loc.T("Kurznamen werden gesetzt", "Setting short names");
                foreach (var e in named)
                {
                    ct.ThrowIfCancellationRequested();
                    var target = TargetOf(e.Path);
                    try { FileOps.SetShortName(target, e.ShortName!); report.ShortNames++; }
                    catch (Exception ex) { Problem(target, ex.Message + (ex.InnerException != null ? " – " + ex.InnerException.Message : "")); }
                    if (report.ShortNames % 1000 == 0) Report();
                }
            }
        }

        void Create(MetaEntry e, int i, string target, string backup)
        {
                switch (e.Kind)
                {
                    case MetaKind.Directory:
                        Directory.CreateDirectory(target);
                        report.Directories++;
                        // Die Sicherung geht in die Tiefe: gebraucht werden nur die Listen der Ordner auf dem Weg hierher.
                        foreach (var key in listings.Keys.Where(k => !Paths.IsSameOrInside(backup, k)).ToList()) listings.Remove(key);
                        break;
                    case MetaKind.File:
                        var folder = Path.GetDirectoryName(backup)!;
                        if (!listings.TryGetValue(folder, out var listing))
                            listings[folder] = listing = FileOps.ListWithIds(folder).ToDictionary(d => d.Name, StringComparer.OrdinalIgnoreCase);
                        if (!listing.TryGetValue(Path.GetFileName(backup), out var item)) throw new FileNotFoundException(Loc.T("fehlt im Backup", "missing from the backup"));
                        // Gleiche Datei-ID im Backup = ein Name derselben Datei; zur Sicherheit auch gleiche Größe verlangen.
                        if (HasIdentity(item.FileId) && firstOfFile.TryGetValue(item.FileId, out var first) && first.Size == item.Size
                            && FileOps.CreateHardLink(target, TargetOf(entries[first.Index].Path)))
                            report.Links++;
                        else
                        {
                            File.Copy(backup, target, overwrite: false); // CopyFileEx: auch alternative Datenströme, Änderungszeit
                            // Den Schreibschutz der Backup-Kopie nicht mitnehmen: die echten Attribute kommen am Ende, und bis dahin
                            // braucht etwa das Setzen des Kurznamens Schreibzugriff.
                            var copied = File.GetAttributes(target);
                            if ((copied & FileAttributes.ReadOnly) != 0) File.SetAttributes(target, copied & ~FileAttributes.ReadOnly);
                            if (HasIdentity(item.FileId)) firstOfFile.TryAdd(item.FileId, (i, item.Size));
                            report.Bytes += item.Size;
                            p.BytesDone += item.Size;
                        }
                        report.Files++;
                        p.FilesDone++;
                        break;
                    case MetaKind.ReparseDirectory:
                        Directory.CreateDirectory(target);
                        FileOps.SetReparse(target, e.Reparse!);
                        report.Reparse++;
                        break;
                    case MetaKind.ReparseFile:
                        using (File.Create(target)) { }
                        FileOps.SetReparse(target, e.Reparse!);
                        report.Reparse++;
                        break;
                }
        }

        // 2. Zeiten, Attribute, Berechtigungen: erst alle Dateien und Verknüpfungen, dann die Ordner von innen nach außen –
        // so stört keine schon gesetzte Berechtigung das Weitere, und kein Anlegen verändert mehr eine Ordnerzeit.
        p.Phase = Loc.T("Rechte und Attribute werden gesetzt", "Setting permissions and attributes");
        p.CurrentPath = "";
        Report(true);
        long done = 0;
        void Finish(MetaEntry e)
        {
            var target = TargetOf(e.Path);
            var backup = Path.Combine(snapshot, e.Path);
            if (e.Kind == MetaKind.Directory)
            {
                try
                {
                    Directory.SetCreationTimeUtc(target, Directory.GetCreationTimeUtc(backup));
                    Directory.SetLastWriteTimeUtc(target, Directory.GetLastWriteTimeUtc(backup));
                }
                catch { } // etwa die Wurzel eines Laufwerks
            }
            else if (e.Kind == MetaKind.File)
            {
                // Die Sicherung hat die Erstellungszeit des Originals an die Backup-Datei geschrieben; CopyFileEx übernimmt
                // nur die Änderungszeit.
                try { File.SetCreationTimeUtc(target, File.GetCreationTimeUtc(backup)); } catch { }
            }
            try
            {
                var attributes = e.Attributes & Settable;
                if (attributes != 0 || e.Kind == MetaKind.File) File.SetAttributes(target, attributes == 0 ? FileAttributes.Normal : attributes);
            }
            catch (Exception ex) { Problem(target, Loc.T("Attribute: ", "Attributes: ") + ex.Message); }
            if (e.SecurityId >= 0 && e.SecurityId < security.Count && !FileOps.ApplySecurity(target, security[e.SecurityId], sacl))
                Problem(target, Loc.T("Berechtigung nicht gesetzt", "Permissions not set"));
            if (++done % 1000 == 0) Report();
        }
        foreach (var e in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (e.Kind != MetaKind.Directory && Exists(TargetOf(e.Path))) Finish(e);
        }
        for (var i = entries.Count - 1; i >= 0; i--)
            if (entries[i].Kind == MetaKind.Directory && Directory.Exists(TargetOf(entries[i].Path))) Finish(entries[i]);

        report.Duration = DateTime.Now - started;
        p.Phase = Loc.T("Fertig", "Done");
        Report(true);
        _log(Loc.T($"Wiederhergestellt in {report.Duration:hh\\:mm\\:ss}: {report.Files:N0} Dateien ({Loc.Size(report.Bytes)}), davon {report.Links:N0} als Hardlink, {report.Directories:N0} Ordner, {report.Reparse:N0} Verknüpfungen, {report.ProblemCount:N0} Probleme",
                   $"Restored in {report.Duration:hh\\:mm\\:ss}: {report.Files:N0} files ({Loc.Size(report.Bytes)}), {report.Links:N0} of them as hard links, {report.Directories:N0} folders, {report.Reparse:N0} links, {report.ProblemCount:N0} problems"));
        return report;
    }

    /// <summary>Gibt es den Eintrag (auch als Verknüpfung, deren Ziel fehlt)?</summary>
    private static bool Exists(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch { return false; }
    }

    private static bool IsDiskFull(Exception ex) => (ex.HResult & 0xFFFF) is 0x70 or 0x27;
}
