using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.RegularExpressions;
using TimeBackupBox.Core;

// Kern-Tests: echte Backups in einem Temp-Ordner auf NTFS (Hardlinks, Datei-IDs, Reparse-Punkte, ACLs).
var failures = 0;
var count = 0;
void Check(bool ok, string what) { count++; if (!ok) { failures++; Console.WriteLine("FEHLER: " + what); } }
void Note(string what) => Console.WriteLine("Hinweis: " + what);
string Inode(string p) => WinId.Of(p);
bool ReadOnly(string p) => (File.GetAttributes(p) & FileAttributes.ReadOnly) != 0;
void Write(string p, string text) { Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); }
(int Code, string Output) Run(string exe, string args)
{
    using var ps = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
    var output = ps.StandardOutput.ReadToEnd() + ps.StandardError.ReadToEnd();
    ps.WaitForExit();
    return (ps.ExitCode, output.Trim());
}
// Testaufbau prüfen, bevor die Engine läuft: eine nicht angelegte Junction führte sonst zu irreführenden Folgefehlern.
void Junction(string link, string target)
{
    var (code, output) = Run("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"");
    if (code != 0 || !Directory.Exists(link) || FileOps.ReparseTag(link) != 0xA0000003)
        throw new InvalidOperationException($"Testaufbau: Junction {link} ({link.Length} Zeichen) → {target} ({target.Length} Zeichen) nicht angelegt: mklink {code}: {output}");
}
var meSid = WindowsIdentity.GetCurrent().User!;
void Deny(string path, FileSystemRights rights, bool remove = false)
{
    var rule = new FileSystemAccessRule(meSid, rights, AccessControlType.Deny);
    if (Directory.Exists(path))
    {
        var di = new DirectoryInfo(path); var acl = di.GetAccessControl();
        if (remove) acl.RemoveAccessRule(rule); else acl.AddAccessRule(rule);
        di.SetAccessControl(acl);
    }
    else
    {
        var fi = new FileInfo(path); var acl = fi.GetAccessControl();
        if (remove) acl.RemoveAccessRule(rule); else acl.AddAccessRule(rule);
        fi.SetAccessControl(acl);
    }
}
// Abbrechen erst, wenn alles kopiert ist: der Teilstand ist dann nachweislich vollständig.
SyncProgress StopAtFinish(CancellationTokenSource c) => new(p => { if (p.Phase == "Backup wird abgeschlossen …") c.Cancel(); });

Loc.German = true;
var root = Path.Combine(Path.GetTempPath(), "TimeBackupBoxTest-" + Guid.NewGuid().ToString("N")[..8]);
Paths.Override = Path.Combine(root, "appdata");
var src = Path.Combine(root, "quelle");
var dest = Path.Combine(root, "ziel");
Directory.CreateDirectory(dest);
Directory.CreateDirectory(Path.Combine(src, "Dokumente", "Tief"));
Directory.CreateDirectory(Path.Combine(src, "AppData", "Local", "Temp"));
File.WriteAllText(Path.Combine(src, "Dokumente", "a.txt"), "Version 1");
File.WriteAllText(Path.Combine(src, "Dokumente", "Tief", "b.txt"), "bleibt gleich");
File.WriteAllText(Path.Combine(src, "Dokumente", "weg.txt"), "wird gelöscht");
File.WriteAllText(Path.Combine(src, "AppData", "Local", "Temp", "x.tmp2"), "temp");
File.WriteAllText(Path.Combine(src, "Dokumente", "~$offen.docx"), "lock");
File.WriteAllText(Path.Combine(src, "Dokumente", "film.iso"), "groß");
Directory.CreateDirectory(Path.Combine(src, "Ausgeschlossen"));
File.WriteAllText(Path.Combine(src, "Ausgeschlossen", "z.txt"), "nein");

var clock = new DateTime(2026, 11, 23, 10, 0, 0);
BackupOptions Opts() => new()
{
    Destination = dest, Sources = [src], Machine = "TESTPC", MinFreeBytes = 0,
    Exclusions = [Path.Combine(src, "Ausgeschlossen"), "*.iso"], Clock = () => clock,
};

// 1. Erstes Backup
var r1 = new BackupEngine(Opts()).Run();
Check(r1.Success, "Backup 1 erfolgreich: " + r1.Error);
var store = new BackupStore(dest, "TESTPC");
Check(store.List().Count == 1, "ein Backup vorhanden");
var s1 = store.List()[0];
Check(Path.GetFileName(s1.Path) == "2026-11-23-100000", "Name nach Datum: " + Path.GetFileName(s1.Path));
var a1 = Restore.InSnapshot(s1, Path.Combine(src, "Dokumente", "a.txt"));
Check(File.ReadAllText(a1) == "Version 1", "a.txt gesichert");
Check(ReadOnly(a1), "gesicherte Dateien sind schreibgeschützt");
Check(!File.Exists(Restore.InSnapshot(s1, Path.Combine(src, "AppData", "Local", "Temp", "x.tmp2"))), "Temp ausgeschlossen (Standard)");
Check(!File.Exists(Restore.InSnapshot(s1, Path.Combine(src, "Dokumente", "~$offen.docx"))), "~$-Dateien ausgeschlossen");
Check(!File.Exists(Restore.InSnapshot(s1, Path.Combine(src, "Dokumente", "film.iso"))), "Muster *.iso ausgeschlossen");
Check(!Directory.Exists(Restore.InSnapshot(s1, Path.Combine(src, "Ausgeschlossen"))), "eigener Ordner ausgeschlossen");
Check(r1.Info!.FilesCopied == 3 && r1.Info.FilesLinked == 0, $"3 kopiert, 0 verlinkt: {r1.Info.FilesCopied}/{r1.Info.FilesLinked}");
Check(store.State.UsageBytes == store.MeasureUsage(), $"Platzbuchführung exakt nach Backup 1: {store.State.UsageBytes} / {store.MeasureUsage()}");

// 2. Zweites Backup nach Änderungen
clock = clock.AddHours(1);
File.WriteAllText(Path.Combine(src, "Dokumente", "a.txt"), "Version 2 länger");
File.Delete(Path.Combine(src, "Dokumente", "weg.txt"));
File.WriteAllText(Path.Combine(src, "Dokumente", "neu.txt"), "neu");
var r2 = new BackupEngine(Opts()).Run();
Check(r2.Success, "Backup 2 erfolgreich: " + r2.Error);
var s2 = store.List().Last();
Check(r2.Info!.FilesLinked == 1 && r2.Info.FilesCopied == 2, $"1 verlinkt, 2 kopiert: {r2.Info.FilesLinked}/{r2.Info.FilesCopied}");
var b = Path.Combine(src, "Dokumente", "Tief", "b.txt");
Check(Inode(Restore.InSnapshot(s1, b)) == Inode(Restore.InSnapshot(s2, b)), "unverändertes b.txt ist Hardlink");
Check(Inode(a1) != Inode(Restore.InSnapshot(s2, Path.Combine(src, "Dokumente", "a.txt"))), "geändertes a.txt ist eigene Datei");
Check(File.ReadAllText(Restore.InSnapshot(s1, Path.Combine(src, "Dokumente", "a.txt"))) == "Version 1", "altes Backup unverändert");
Check(File.ReadAllText(Restore.InSnapshot(s2, Path.Combine(src, "Dokumente", "a.txt"))) == "Version 2 länger", "neue Version im neuen Backup");
Check(!File.Exists(Restore.InSnapshot(s2, Path.Combine(src, "Dokumente", "weg.txt"))), "gelöschte Datei fehlt im neuen Backup");
Check(File.Exists(Restore.InSnapshot(s1, Path.Combine(src, "Dokumente", "weg.txt"))), "gelöschte Datei bleibt im alten Backup");
Check(store.State.UsageBytes == store.MeasureUsage(), "Platzbuchführung exakt nach Backup 2");

// 3. Löschen eines alten Backups lässt die Hardlinks im neuen heil
var freed = store.Delete(s1);
Check(File.ReadAllText(Restore.InSnapshot(s2, b)) == "bleibt gleich", "Hardlink überlebt Löschen des alten Backups");
Check(ReadOnly(Restore.InSnapshot(s2, b)), "Hardlink bleibt nach Löschen des alten Backups schreibgeschützt");
Check(store.List().Count == 1, "ein Backup nach Löschen");
Check(store.State.UsageBytes == store.MeasureUsage(), $"Platzbuchführung exakt nach Löschen ({freed} Byte frei)");

// 4. Abgebrochenes Backup wird fortgesetzt
clock = clock.AddHours(1);
var cts = new CancellationTokenSource();
var r3 = new BackupEngine(Opts()).Run(cts.Token, StopAtFinish(cts));
Check(r3.Cancelled, "Backup 3 gestoppt");
Check(store.FindInProgress() is { } partial4 && File.Exists(Restore.InSnapshot(new Snapshot(default, partial4), Path.Combine(src, "Dokumente", "neu.txt"))),
    ".inProgress bleibt liegen, die später gelöschte Datei liegt nachweislich darin");
File.Delete(Path.Combine(src, "Dokumente", "neu.txt"));
var r4 = new BackupEngine(Opts()).Run();
Check(r4.Success && store.FindInProgress() == null, "Fortsetzen schließt ab");
var s4 = store.List().Last();
Check(!File.Exists(Restore.InSnapshot(s4, Path.Combine(src, "Dokumente", "neu.txt"))), "beim Fortsetzen Verschwundenes entfernt");
Check(File.Exists(Restore.InSnapshot(s4, Path.Combine(src, "Dokumente", "a.txt"))), "beim Fortsetzen vollständig");

// 5. Wiederherstellen
var target = Path.Combine(src, "Dokumente", "a.txt");
var restored = Restore.Run(Restore.InSnapshot(store.List()[0], target), target, Conflict.KeepBoth);
Check(restored != null && Path.GetFileName(restored) == "a (wiederhergestellt).txt", "Beide behalten: " + restored);
Check(Restore.Run(Restore.InSnapshot(store.List()[0], target), target, Conflict.KeepOriginal) == null, "Original behalten tut nichts");
File.WriteAllText(target, "kaputt");
Restore.Run(Restore.InSnapshot(store.List()[0], target), target, Conflict.Replace);
Check(File.ReadAllText(target) == "Version 2 länger", "Ersetzen");
Check(Inode(target) != Inode(Restore.InSnapshot(store.List()[0], target)), "Wiederherstellen kopiert statt zu verlinken");
var dirTarget = Path.Combine(src, "Dokumente", "Tief");
Directory.Delete(dirTarget, true);
Restore.Run(Restore.InSnapshot(store.List()[0], dirTarget), dirTarget, Conflict.KeepBoth);
Check(File.ReadAllText(Path.Combine(dirTarget, "b.txt")) == "bleibt gleich", "Ordner wiederhergestellt");
Check(!ReadOnly(target) && !ReadOnly(Path.Combine(dirTarget, "b.txt")), "Wiederhergestelltes ist nicht schreibgeschützt");
File.WriteAllText(target, "Original bleibt");
var threw = false;
try { Restore.Run(Path.Combine(root, "gibt-es-nicht.txt"), target, Conflict.Replace); } catch { threw = true; }
Check(threw && File.ReadAllText(target) == "Original bleibt", "Ersetzen: misslungene Kopie lässt das Original unberührt");
File.WriteAllText(Path.Combine(dirTarget, "b.txt"), "geändert");
File.WriteAllText(Path.Combine(dirTarget, "später.txt"), "später");
Restore.Run(Restore.InSnapshot(store.List()[0], dirTarget), dirTarget, Conflict.Replace);
Check(File.ReadAllText(Path.Combine(dirTarget, "b.txt")) == "bleibt gleich" && !File.Exists(Path.Combine(dirTarget, "später.txt")), "Ordner ersetzen");
Check(Directory.GetFileSystemEntries(Path.Combine(src, "Dokumente"), "*.timebackupbox-*").Length == 0, "keine Zwischendateien übrig");

// 6. Ausdünnung
var now = new DateTime(2026, 11, 23, 12, 0, 0);
var dates = new List<DateTime>();
for (var h = 0; h < 24 * 60; h++) dates.Add(now.AddHours(-h).AddMinutes(-5));
dates.Add(now.AddMinutes(-30)); // zweites Backup in derselben Stunde
var del = Thinning.ToDelete(dates, now);
var kept = dates.Except(del).ToList();
Check(!del.Contains(dates.Max()), "neuestes bleibt");
Check(kept.Count(d => now - d < TimeSpan.FromHours(24)) == 24, "24 stündliche: " + kept.Count(d => now - d < TimeSpan.FromHours(24)));
var daily = kept.Where(d => now - d >= TimeSpan.FromHours(24) && now - d < TimeSpan.FromDays(31)).ToList();
Check(daily.Select(d => d.Date).Distinct().Count() == daily.Count && daily.Count >= 29 && daily.Count <= 31, "täglich für einen Monat: " + daily.Count);
var weekly = kept.Where(d => now - d >= TimeSpan.FromDays(31)).ToList();
Check(weekly.Count >= 4 && weekly.Count <= 5, "wöchentlich danach: " + weekly.Count);
Check(Thinning.ToDelete([now], now).Count == 0, "einziges Backup bleibt");

// 7. Platz-Limit: älteste fallen weg, das neueste nie
var limitOpts = new BackupOptions { Destination = dest, Sources = [src], Machine = "TESTPC", MinFreeBytes = 0, LimitBytes = 1, Clock = () => clock.AddDays(1) };
var before7 = store.List().Count;
var r5 = new BackupEngine(limitOpts).Run();
Check(!r5.Success && r5.OutOfSpace && r5.Error != null && r5.Error.Contains("nicht genug Platz"), "Limit zu klein → Fehlermeldung: " + r5.Error);
Check(store.List().Count == before7, $"sicher zu großes Backup wird vorab abgelehnt, ohne unnötig Backups zu löschen: {store.List().Count} von {before7}");

// 8. Hilfsfunktionen
Check(ExclusionRules.Wildcard("Film.ISO", "*.iso"), "Platzhalter ohne Groß/klein");
Check(!ExclusionRules.Wildcard("iso.txt", "*.iso"), "Platzhalter Ende");
Check(ExclusionRules.Wildcard("abc", "a?c"), "Fragezeichen");
var std = new ExclusionRules([]);
Check(std.IsExcluded(Path.Combine(src, ".cache"), ".cache"), ".cache ausgeschlossen");
Check(!std.IsExcluded(Path.Combine(src, ".cachefoo"), ".cachefoo"), "ähnlicher Name nicht ausgeschlossen");
Check(BackupStore.Unmap(@"C\Users\Max") == @"C:\Users\Max", "Unmap Laufwerk");
Check(BackupStore.Unmap(@"UNC\nas\daten") == @"\\nas\daten", "Unmap UNC");
Check(BackupStore.MapSource(@"\\nas\daten\") == @"UNC\nas\daten" && BackupStore.MapSource(@"c:\Users\Max\") == @"C\Users\Max", "MapSource");
Check(BackupStore.ParseName("2026-11-23-140501") == new DateTime(2026, 11, 23, 14, 5, 1), "Name lesen");
var st = new Settings { Destination = "x", Frequency = Frequency.Hourly, LastSuccess = now.AddMinutes(-20) };
Check(st.NextBackup(now) == now.AddMinutes(40), "nächstes Backup stündlich");
st.LastAttempt = now.AddMinutes(-1); st.LastError = "weg";
st.LastSuccess = now.AddHours(-3);
Check(st.NextBackup(now) == now.AddMinutes(14), "nach Fehler 15 min Pause");
st.Frequency = Frequency.Manual;
Check(st.NextBackup(now) == null, "manuell: kein Termin");
Check(Loc.Size(1_500_000) == "1,5 MB", "Größe deutsch: " + Loc.Size(1_500_000));
{
    var day = new DateTime(2026, 11, 27, 15, 0, 0);
    var d1 = Loc.BackupOf(day.AddHours(-1), day); var d2 = Loc.BackupOf(day.AddDays(-1), day); var d3 = Loc.BackupOf(new DateTime(2026, 11, 12, 18, 0, 0), day);
    Check(d1 == "Backup von heute, 14:00" && d2 == "Backup von gestern, 15:00" && d3 == "Backup vom 12. November 2026, 18:00",
        $"Datum mitten im Satz: {d1} | {d2} | {d3}");
}
var ns = BackupEngine.NormalizeSources([src, Path.Combine(src, "Dokumente"), src + Path.DirectorySeparatorChar, Path.Combine(root, "anders")]);
Check(ns.Count == 2 && ns[0] == src, "doppelte und verschachtelte Quellen zusammengefasst: " + string.Join(" ; ", ns));
Check(!Paths.IsSameOrInside(src + "X", src) && Paths.IsSameOrInside(Path.Combine(src, "a"), src), "„liegt in“ unterscheidet ähnliche Namen");
var roDir = Path.Combine(root, "rodir", "innen");
Directory.CreateDirectory(roDir);
File.WriteAllText(Path.Combine(roDir, "x.txt"), "x");
File.SetAttributes(Path.Combine(roDir, "x.txt"), FileAttributes.ReadOnly);
new DirectoryInfo(roDir).Attributes |= FileAttributes.ReadOnly;
BackupStore.DeleteTree(Path.Combine(root, "rodir"));
Check(!Directory.Exists(Path.Combine(root, "rodir")), "DeleteTree löscht schreibgeschützte Dateien und Ordner");

// 9. Tempo: 5000 Dateien, zweiter Lauf fast nur Hardlinks
var big = Path.Combine(root, "gross");
for (var d = 0; d < 50; d++) { var dir = Path.Combine(big, $"ordner{d}"); Directory.CreateDirectory(dir); for (var f = 0; f < 100; f++) File.WriteAllText(Path.Combine(dir, $"datei{f}.txt"), new string('x', 2000 + f)); }
var bigDest = Path.Combine(root, "ziel2"); Directory.CreateDirectory(bigDest);
var sw = Stopwatch.StartNew();
var bigProgress = new ProgressRecorder();
var b1 = new BackupEngine(new BackupOptions { Destination = bigDest, Sources = [big], MinFreeBytes = 0, Clock = () => clock }).Run(progress: bigProgress);
var t1 = sw.ElapsedMilliseconds; sw.Restart();
Check(bigProgress.Seen.Any(p => p.FilesCopied is > 0 and < 5000), $"Fortschritt wird auch während des (parallelen) Kopierens gemeldet ({bigProgress.Seen.Count} Meldungen)");
File.WriteAllText(Path.Combine(big, "ordner3", "datei7.txt"), "geändert");
var b2 = new BackupEngine(new BackupOptions { Destination = bigDest, Sources = [big], MinFreeBytes = 0, Clock = () => clock.AddHours(1) }).Run();
var t2 = sw.ElapsedMilliseconds;
Check(b1.Success && b1.Info!.FilesCopied == 5000, "5000 Dateien kopiert");
Check(b2.Success && b2.Info!.FilesCopied == 1 && b2.Info.FilesLinked == 4999, $"zweiter Lauf: 1 kopiert, 4999 verlinkt ({b2.Info?.FilesCopied}/{b2.Info?.FilesLinked})");
sw.Restart();
var bigStore = new BackupStore(bigDest);
var measured = bigStore.MeasureUsage();
Check(measured == bigStore.State.UsageBytes, $"Neuzählung über Datei-IDs stimmt mit Buchführung: {measured} / {bigStore.State.UsageBytes}");
Console.WriteLine($"Tempo: erstes Backup {t1} ms, zweites {t2} ms, Neuzählung {sw.ElapsedMilliseconds} ms für 2×5000 Dateien");

// 10. Überlappende Quellen: eine Änderung zwischen den Durchläufen darf das alte Backup nicht verändern
var ov = Path.Combine(root, "overlap");
Directory.CreateDirectory(Path.Combine(ov, "A"));
File.WriteAllText(Path.Combine(ov, "A", "b.txt"), "ALT");
for (var d = 0; d < 20; d++) { var dir = Path.Combine(ov, "Z", $"o{d}"); Directory.CreateDirectory(dir); for (var f = 0; f < 200; f++) File.WriteAllText(Path.Combine(dir, $"f{f}.txt"), new string('y', 500 + f)); }
var ovDest = Path.Combine(root, "ziel3"); Directory.CreateDirectory(ovDest);
BackupOptions OvOpts(DateTime c) => new() { Destination = ovDest, Sources = [ov, Path.Combine(ov, "A")], Machine = "OV", MinFreeBytes = 0, Clock = () => c };
var o1 = new BackupEngine(OvOpts(clock)).Run();
var ov1 = new BackupStore(ovDest, "OV").List()[0];
var bOrig = Path.Combine(ov, "A", "b.txt");
var changed = false;
var o2 = new BackupEngine(OvOpts(clock.AddHours(1))).Run(default, new SyncProgress(p =>
{
    if (!changed && p.CurrentPath.Contains(@"\Z\")) { File.WriteAllText(bOrig, "NEU"); changed = true; }
}));
Check(o1.Success && o2.Success && o2.Info!.FilesSeen == 4001, $"überlappende Quellen nur einmal gesichert: {o2.Info?.FilesSeen} Dateien");
Check(File.ReadAllText(Restore.InSnapshot(ov1, bOrig)) == "ALT", "altes Backup bleibt bei überlappenden Quellen unverändert");

// 11. Platzbuchführung (Punkt 5): Fortsetzen mit schon kopierten Dateien, Löschen im Explorer, Löschreste
var rs = Path.Combine(root, "fortsetzen");
for (var d = 0; d < 10; d++) for (var f = 0; f < 300; f++) Write(Path.Combine(rs, $"o{d}", $"f{f}.txt"), new string('r', 700 + f));
var rsDest = Path.Combine(root, "ziel4"); Directory.CreateDirectory(rsDest);
var rsCts = new CancellationTokenSource();
var rsRun = new BackupEngine(new BackupOptions { Destination = rsDest, Sources = [rs], Machine = "RS", MinFreeBytes = 0, Clock = () => clock })
    .Run(rsCts.Token, new SyncProgress(p => { if (Regex.Match(p.CurrentPath, @"\\o(\d)\\") is { Success: true } m && m.Groups[1].Value[0] >= '5') rsCts.Cancel(); }));
var rsStore = new BackupStore(rsDest, "RS");
Check(rsRun.Cancelled && rsStore.FindInProgress() != null, "Lauf mitten im Kopieren gestoppt");
var rsDone = new BackupEngine(new BackupOptions { Destination = rsDest, Sources = [rs], Machine = "RS", MinFreeBytes = 0, Clock = () => clock.AddMinutes(5) }).Run();
Check(rsDone.Success && rsDone.Info!.FilesCopied == 3000, $"Fortsetzen zählt im abgebrochenen Lauf Kopiertes mit: {rsDone.Info?.FilesCopied} von 3000");
Check(rsStore.State.UsageBytes == rsStore.MeasureUsage(), $"Platzbuchführung exakt nach Fortsetzen: {rsStore.State.UsageBytes} / {rsStore.MeasureUsage()}");

var lim = Path.Combine(root, "limit");
var limDest = Path.Combine(root, "ziel5"); Directory.CreateDirectory(limDest);
BackupOptions LimOpts(DateTime c, long limit) => new() { Destination = limDest, Sources = [lim], Machine = "LIM", MinFreeBytes = 0, LimitBytes = limit, Clock = () => c };
Write(Path.Combine(lim, "bleibt.txt"), "unverändert");
for (var i = 0; i < 3; i++)
{
    Write(Path.Combine(lim, "daten.bin"), new string((char)('a' + i), 200_000)); // jede Fassung belegt eigenen Platz
    File.SetLastWriteTime(Path.Combine(lim, "daten.bin"), clock.AddHours(i)); // gleiche Größe: Zeitstempel muss sich unterscheiden
    Check(new BackupEngine(LimOpts(clock.AddHours(i), 0)).Run().Success, $"Limit-Ablage: Backup {i + 1}");
}
var limStore = new BackupStore(limDest, "LIM");
var staleUsage = limStore.State.UsageBytes;
BackupStore.DeleteTree(limStore.List()[0].Path); // wie Löschen im Explorer: an TimeBackupBox vorbei
Check(limStore.UsageNeedsRecount(), "im Explorer gelöschtes Backup wird bemerkt");
Check(limStore.MeasureUsage() < staleUsage - 190_000, $"das gelöschte Backup hatte eigenen Platz belegt: {limStore.MeasureUsage()} / {staleUsage}");
Write(Path.Combine(lim, "daten.bin"), new string('d', 200_000));
File.SetLastWriteTime(Path.Combine(lim, "daten.bin"), clock.AddHours(3));
var limit = limStore.MeasureUsage() + 300_000;
var limRun = new BackupEngine(LimOpts(clock.AddHours(3), limit)).Run();
Check(limRun.Success && limRun.Thinned.Count == 0 && limStore.List().Count == 3,
    $"nach Neuzählung löscht das Limit nichts Unnötiges: {limRun.Error} gelöscht={limRun.Thinned.Count} übrig={limStore.List().Count}");
Check(!limStore.UsageNeedsRecount() && limStore.State.UsageBytes == limStore.MeasureUsage(), "Buchführung nach Neuzählung exakt und vollständig");
Directory.Move(limStore.List()[0].Path, limStore.List()[0].Path + BackupStore.DeletingSuffix); // abgebrochenes Löschen
limStore.CleanupDeleting();
Check(limStore.UsageNeedsRecount(), "Löschreste erzwingen eine Neuzählung");

// 12. Mitteilungen (Punkt 6)
BackupResult Ok(int problems, string[]? paths = null, long inUse = 0)
{
    var r = new BackupResult { Success = true, Snapshot = new Snapshot(now, "x"), Info = new BackupInfo { FilesSeen = 10, SkippedInUse = inUse, Skipped = inUse + problems }, ProblemCount = problems };
    r.Problems.AddRange(paths ?? []);
    return r;
}
var ns2 = new Settings { Notifications = true };
Check(ns2.ApplyResult(Ok(0), now)?.Title == "Erstes Backup abgeschlossen", "erstes Backup wird gemeldet");
Check(ns2.ApplyResult(Ok(0, inUse: 37), now) == null, "nur geöffnete Dateien: keine Mitteilung");
Check(ns2.ApplyResult(Ok(1, [@"C:\Users\Max\Geheim\a.txt"]), now)?.Title == "Backup mit Lücken", "neues Zugriffsproblem wird gemeldet");
Check(ns2.ApplyResult(Ok(2, [@"C:\Users\Max\Geheim\a.txt", @"C:\Users\Max\Geheim\b.txt"]), now) == null, "dasselbe Problem nicht erneut melden");
Check(ns2.ApplyResult(Ok(1, [@"D:\Daten\x.db"]), now) != null, "Problem an neuer Stelle wird gemeldet");
var fail = new BackupResult { Error = "Platte voll" };
Check(ns2.ApplyResult(fail, now)?.Error == true, "Fehlschlag wird gemeldet");
Check(ns2.ApplyResult(fail, now.AddMinutes(15)) == null, "gleicher Fehler 15 min später nicht erneut");
Check(ns2.ApplyResult(fail, now.AddHours(25)) != null, "gleicher Fehler nach einem Tag wieder");
Check(ns2.ApplyResult(new BackupResult { Error = "Anderer Fehler" }, now.AddHours(25.5)) != null, "anderer Fehler sofort");
ns2.Notifications = false;
Check(ns2.ApplyResult(Ok(5, [@"E:\neu\x"]), now) == null && ns2.LastError == null, "Mitteilungen aus: still, Zustand trotzdem aktuell");

var cls = Path.Combine(root, "klassen");
Write(Path.Combine(cls, "offen.db"), "gesperrt");
Write(Path.Combine(cls, "verboten.txt"), "kein Zugriff");
Write(Path.Combine(cls, "normal.txt"), "ok");
var denied = new FileInfo(Path.Combine(cls, "verboten.txt"));
var acl = denied.GetAccessControl();
var denyRule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);
acl.AddAccessRule(denyRule);
denied.SetAccessControl(acl);
var clsDest = Path.Combine(root, "ziel6"); Directory.CreateDirectory(clsDest);
BackupResult clsRun;
using (new FileStream(Path.Combine(cls, "offen.db"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    clsRun = new BackupEngine(new BackupOptions { Destination = clsDest, Sources = [cls, Path.Combine(root, "fehlt")], MinFreeBytes = 0, Clock = () => clock }).Run();
acl.RemoveAccessRule(denyRule);
denied.SetAccessControl(acl);
Check(clsRun.Success && clsRun.Info!.SkippedInUse == 1, $"gesperrte Datei als „geöffnet“ eingeordnet: {clsRun.Info?.SkippedInUse}");
Check(clsRun.ProblemCount == 2 && clsRun.Problems.Contains(denied.FullName) && clsRun.Problems.Contains(Path.Combine(root, "fehlt")),
    $"kein Zugriff und fehlende Quelle sind Probleme: {clsRun.ProblemCount} [{string.Join("; ", clsRun.Problems)}]");
Check(clsRun.SkippedFiles.Count > 0 && !clsRun.SkippedFiles[0].Contains("offen.db"), "Probleme stehen im Protokoll vor geöffneten Dateien");
var noneDest = Path.Combine(root, "ziel-keine-quelle"); Directory.CreateDirectory(noneDest);
var noneRun = new BackupEngine(new BackupOptions { Destination = noneDest, Sources = [Path.Combine(root, "fehlt")], Machine = "NONE", MinFreeBytes = 0, Clock = () => clock }).Run();
Check(!noneRun.Success && noneRun.Error?.Contains("Quellen") == true && !new BackupStore(noneDest, "NONE").List().Any(),
    $"ohne eine einzige gefundene Quelle kein (leeres) Backup: {noneRun.Error}");

// 13. Reparse-Punkte und OneDrive (Punkt 7)
Check(ExclusionRules.HoldsData(0x9000001A) && ExclusionRules.HoldsData(0x9000601A) && ExclusionRules.HoldsData(0x80000017), "Cloud- und WOF-Tags enthalten Daten");
Check(!ExclusionRules.HoldsData(0xA0000003) && !ExclusionRules.HoldsData(0xA000000C) && !ExclusionRules.HoldsData(0x8000001B) && !ExclusionRules.HoldsData(0),
    "Junction, Symlink, App-Alias und Unbekanntes sind Verknüpfungen");
var rp = Path.Combine(root, "reparse");
Write(Path.Combine(rp, "Daten", "x.txt"), "x");
Write(Path.Combine(rp, "woanders", "y.txt"), "y");
var junction = Path.Combine(rp, "Daten", "Verweis");
Junction(junction, Path.Combine(rp, "woanders"));
Check((File.GetAttributes(junction) & FileAttributes.ReparsePoint) != 0 && FileOps.ReparseTag(junction) == 0xA0000003, "Junction angelegt, Tag erkannt");
// WOF-Kompression („compact /exe“) verbirgt ihren Reparse-Punkt; die Datei muss trotzdem normal gesichert werden.
var wof = Path.Combine(rp, "Daten", "komprimiert.txt");
File.WriteAllText(wof, string.Concat(Enumerable.Repeat("TimeBackupBox komprimierbarer Text. ", 4000)));
var wofOk = Run("compact.exe", $"/c /exe:xpress4k \"{wof}\"").Code == 0;
if (!wofOk) Note("compact /exe fehlgeschlagen – WOF-Prüfung übersprungen");
var cloud = Path.Combine(rp, "Daten", "nuronline.docx");
File.WriteAllText(cloud, "liegt eigentlich in der Cloud");
File.SetAttributes(cloud, FileAttributes.Offline);
var rpDest = Path.Combine(root, "ziel7"); Directory.CreateDirectory(rpDest);
BackupOptions RpOpts(DateTime c) => new() { Destination = rpDest, Sources = [Path.Combine(rp, "Daten")], Machine = "RP", MinFreeBytes = 0, Clock = () => c };
var rp1 = new BackupEngine(RpOpts(clock)).Run();
var rpS1 = new BackupStore(rpDest, "RP").List().Last();
Check(rp1.Success && !Directory.Exists(Restore.InSnapshot(rpS1, junction)), "Junction wird nicht verfolgt");
if (wofOk) Check(File.Exists(Restore.InSnapshot(rpS1, wof)) && File.ReadAllText(Restore.InSnapshot(rpS1, wof)) == File.ReadAllText(wof), "WOF-komprimierte Datei wird gesichert");
Check(!File.Exists(Restore.InSnapshot(rpS1, cloud)) && rp1.Info!.OnlineOnly == 1 && rp1.ProblemCount == 0, "nur online: nicht gelesen, kein Problem");
File.SetAttributes(cloud, FileAttributes.Normal); // jetzt lokal vorhanden
var rp2 = new BackupEngine(RpOpts(clock.AddHours(1))).Run();
var rpS2 = new BackupStore(rpDest, "RP").List().Last();
Check(rp2.Success && File.ReadAllText(Restore.InSnapshot(rpS2, cloud)) == "liegt eigentlich in der Cloud", "lokal vorhandene Cloud-Datei wird gesichert");
File.SetAttributes(cloud, FileAttributes.Offline); // wieder „Speicher freigeben“
var rp3 = new BackupEngine(RpOpts(clock.AddHours(2))).Run();
var rpS3 = new BackupStore(rpDest, "RP").List().Last();
Check(rp3.Success && File.Exists(Restore.InSnapshot(rpS3, cloud)) && Inode(Restore.InSnapshot(rpS3, cloud)) == Inode(Restore.InSnapshot(rpS2, cloud)),
    "nur online, aber unverändert: bleibt per Hardlink im neuen Backup");
File.SetAttributes(cloud, FileAttributes.Normal);

// 14. Ausschlüsse (Punkte 8 und 10)
Check(std.IsExcluded(@"C:\Users\Max\AppData\Local\Google\Chrome\User Data\Profile 1\Cache\Cache_Data", "Cache_Data"), "Chrome-Cache jedes Profils");
Check(std.IsExcluded(@"C:\Users\Max\AppData\Roaming\discord\Code Cache", "Code Cache"), "Electron-Code-Cache");
Check(std.IsExcluded(@"C:\Users\Max\AppData\Local\Microsoft\Outlook\max@example.com.ost", "max@example.com.ost"), "Outlook-OST");
Check(!std.IsExcluded(@"C:\Users\Max\Documents\Outlook-Dateien\archiv.pst", "archiv.pst"), "Outlook-PST bleibt drin");
Check(!std.IsExcluded(@"C:\Users\Max\VirtualBox VMs\win\win.vdi", "win.vdi"), "VM-Platten bleiben drin");
Check(std.IsExcluded(Path.Combine(Paths.DataDir, "log.txt"), "log.txt") && std.IsExcluded(Paths.DataDir, Path.GetFileName(Paths.DataDir)), "eigener Datenordner ausgeschlossen");
Check(!std.IsExcluded(@"C:\Users\Max\AppData\Local\TimeBox\notiz.txt", "notiz.txt"), "falscher Alt-Ausschluss AppData\\Local\\TimeBox ist weg");
var own = Path.Combine(root, "profil");
Write(Path.Combine(own, "Dokumente", "brief.txt"), "brief");
var savedOverride = Paths.Override;
Paths.Override = Path.Combine(own, "AppData", "Roaming", "TimeBackupBox");
Write(Path.Combine(Paths.Override, "log.txt"), "protokoll");
Write(Path.Combine(own, "Groß", "film.mkv"), "");
using (var fs = new FileStream(Path.Combine(own, "Groß", "film.mkv"), FileMode.Open)) fs.SetLength(60_000_000);
var ownDest = Path.Combine(root, "ziel8"); Directory.CreateDirectory(ownDest);
var ownRun = new BackupEngine(new BackupOptions { Destination = ownDest, Sources = [own], Machine = "OWN", MinFreeBytes = 0, Clock = () => clock }).Run();
Paths.Override = savedOverride;
var ownSnap = new BackupStore(ownDest, "OWN").List().Last();
Check(ownRun.Success && File.Exists(Restore.InSnapshot(ownSnap, Path.Combine(own, "Dokumente", "brief.txt")))
      && !Directory.Exists(Restore.InSnapshot(ownSnap, Path.Combine(own, "AppData", "Roaming", "TimeBackupBox"))), "eigener Datenordner wird im Lauf übersprungen");
Check(ownRun.Info!.Largest.Count == 1 && ownRun.Info.Largest[0].Path.EndsWith("film.mkv") && ownRun.Info.Largest[0].Size == 60_000_000, "größte neue Datei wird notiert");

// 15. Sperre (Punkt 9)
var lockDest = Path.Combine(root, "ziel9"); Directory.CreateDirectory(lockDest);
var lockStore = new BackupStore(lockDest, "LOCK");
BackupResult lockedRun;
using (lockStore.Lock())
{
    var second = false;
    try { using (lockStore.Lock()) { } } catch (StoreBusyException) { second = true; }
    Check(second, "zweite Sperre wird abgewiesen");
    lockedRun = new BackupEngine(new BackupOptions { Destination = lockDest, Sources = [src], Machine = "LOCK", MinFreeBytes = 0, Clock = () => clock }).Run();
}
Check(!lockedRun.Success && lockedRun.Error!.Contains("gerade ein Backup erstellt oder gelöscht") && lockStore.FindInProgress() == null, "Backup wartet nicht auf, sondern meldet die belegte Ablage: " + lockedRun.Error);
Check(new BackupEngine(new BackupOptions { Destination = lockDest, Sources = [src], Machine = "LOCK", MinFreeBytes = 0, Clock = () => clock }).Run().Success, "nach dem Freigeben läuft das Backup");

// 16. Übernahme einer Ablage der Vorgängerversion „TimeBox“
var legacyDest = Path.Combine(root, "ziel10");
Write(Path.Combine(legacyDest, BackupStore.LegacyDbName, "ALT", "2026-11-01-120000", "C", "x.txt"), "alt");
Write(Path.Combine(legacyDest, BackupStore.LegacyDbName, "ALT", "2026-11-02-120000.inProgress", "C", "y.txt"), "halb");
var legacyStore = new BackupStore(legacyDest, "ALT");
Check(legacyStore.List().Count == 1 && legacyStore.FindInProgress() != null && !Directory.Exists(Path.Combine(legacyDest, BackupStore.LegacyDbName)),
    "TimeBox.backupdb wird samt abgebrochenem Backup übernommen");

// 17. Komprimierung (WOF)
var cz = Path.Combine(root, "komprimieren");
var text = string.Concat(Enumerable.Range(0, 40000).Select(i => $"Zeile {i % 97}: Messwert {i % 13} ok\n"));
Write(Path.Combine(cz, "bericht.txt"), text);
Write(Path.Combine(cz, "foto.jpg"), text);          // Endung sagt „schon komprimiert“: wird nicht angefasst
Write(Path.Combine(cz, "klein.txt"), "winzig");
var czDest = Path.Combine(root, "ziel11"); Directory.CreateDirectory(czDest);
BackupOptions CzOpts(DateTime c, Compression k) => new() { Destination = czDest, Sources = [cz], Machine = "CZ", MinFreeBytes = 0, Compression = k, Clock = () => c };
var cz1 = new BackupEngine(CzOpts(clock, Compression.Strong)).Run();
var czStore = new BackupStore(czDest, "CZ");
var czS1 = czStore.List().Last();
var czBericht = Restore.InSnapshot(czS1, Path.Combine(cz, "bericht.txt"));
// Die Hälfte der Daten ist foto.jpg (bleibt unkomprimiert), bericht.txt schrumpft stark: insgesamt deutlich unter 60 %.
Check(cz1.Success && cz1.Info!.BytesStored < cz1.Info.BytesCopied * 6 / 10, $"Komprimierung spart Platz: {cz1.Info?.BytesCopied} → {cz1.Info?.BytesStored}");
Check(FileOps.StoredSize(czBericht) < new FileInfo(czBericht).Length / 4 && File.ReadAllText(czBericht) == text && ReadOnly(czBericht), "komprimierte Sicherung: kleiner, lesbar, schreibgeschützt");
Check(FileOps.StoredSize(Restore.InSnapshot(czS1, Path.Combine(cz, "foto.jpg"))) == text.Length, "bereits komprimierte Formate werden nicht angefasst");
Check(czStore.State.UsageBytes == czStore.MeasureUsage(), $"Buchführung zählt komprimierten Platz: {czStore.State.UsageBytes} / {czStore.MeasureUsage()}");
Write(Path.Combine(cz, "neu.txt"), "neu");
var cz2 = new BackupEngine(CzOpts(clock.AddHours(1), Compression.Strong)).Run();
var czS2 = czStore.List().Last();
Check(cz2.Success && Inode(Restore.InSnapshot(czS2, Path.Combine(cz, "bericht.txt"))) == Inode(czBericht), "komprimierte Datei wird per Hardlink übernommen");
Check(czStore.State.UsageBytes == czStore.MeasureUsage(), "Buchführung nach Hardlink auf komprimierte Datei exakt");
var czRestored = Path.Combine(root, "zurueck", "bericht.txt");
Restore.Run(czBericht, czRestored, Conflict.Replace);
Check(File.ReadAllText(czRestored) == text && FileOps.StoredSize(czRestored) == text.Length && !ReadOnly(czRestored), "Wiederhergestelltes ist normal und unkomprimiert");
czStore.Delete(czS1);
Check(czStore.State.UsageBytes == czStore.MeasureUsage(), "Buchführung nach Löschen mit komprimierten Dateien exakt");
var czOff = new BackupEngine(new BackupOptions { Destination = Path.Combine(root, "ziel12"), Sources = [cz], MinFreeBytes = 0, Clock = () => clock }) ;
Directory.CreateDirectory(Path.Combine(root, "ziel12"));
var czOffRun = czOff.Run();
Check(czOffRun.Success && czOffRun.Info!.BytesStored == czOffRun.Info.BytesCopied, "ohne Komprimierung: belegt = kopiert");

// Fortsetzen: abgebrochen ohne Komprimierung, fortgesetzt mit – schon Kopiertes wird nachkomprimiert
var czr = Path.Combine(root, "komprimieren2");
for (var d = 0; d < 10; d++) for (var f = 0; f < 100; f++) Write(Path.Combine(czr, $"o{d}", $"f{f}.txt"), text[..20000]);
var czrDest = Path.Combine(root, "ziel13"); Directory.CreateDirectory(czrDest);
var czrCts = new CancellationTokenSource();
new BackupEngine(new BackupOptions { Destination = czrDest, Sources = [czr], Machine = "CZR", MinFreeBytes = 0, Clock = () => clock })
    .Run(czrCts.Token, new SyncProgress(p => { if (Regex.Match(p.CurrentPath, @"\\o(\d)\\") is { Success: true } m && m.Groups[1].Value[0] >= '5') czrCts.Cancel(); }));
var czrStore = new BackupStore(czrDest, "CZR");
var czrFirst = Path.Combine(czrStore.FindInProgress()!, BackupStore.MapSource(Path.Combine(czr, "o0", "f0.txt")));
Check(FileOps.StoredSize(czrFirst) == 20000, "abgebrochener Lauf hatte unkomprimiert kopiert");
var czrRun = new BackupEngine(new BackupOptions { Destination = czrDest, Sources = [czr], Machine = "CZR", MinFreeBytes = 0, Compression = Compression.Fast, Clock = () => clock.AddMinutes(5) }).Run();
var czrDone = Restore.InSnapshot(czrStore.List().Last(), Path.Combine(czr, "o0", "f0.txt"));
Check(czrRun.Success && FileOps.StoredSize(czrDone) < 20000 && czrStore.State.UsageBytes == czrStore.MeasureUsage(),
    $"beim Fortsetzen nachkomprimiert, Buchführung exakt: {FileOps.StoredSize(czrDone)} Byte, {czrStore.State.UsageBytes} / {czrStore.MeasureUsage()}");

// 18. Vorab-Prüfung des Platzbedarfs (knapper Platz über MinFreeBytes = freier Platz minus Spielraum)
var rnd = new Random(42);
byte[] Noise(int n) { var b = new byte[n]; rnd.NextBytes(b); return b; }
var big3 = Path.Combine(root, "platz");
Directory.CreateDirectory(Path.Combine(big3, "Videos"));
Directory.CreateDirectory(Path.Combine(big3, "Briefe"));
for (var i = 0; i < 3; i++) File.WriteAllBytes(Path.Combine(big3, "Videos", $"clip{i}.bin"), Noise(10_000_000));
File.WriteAllText(Path.Combine(big3, "Briefe", "brief.txt"), "Hallo");
long Free(string d) => FileOps.FreeSpace(d);
var pDest = Path.Combine(root, "ziel14"); Directory.CreateDirectory(pDest);
var tooBig = new BackupEngine(new BackupOptions { Destination = pDest, Sources = [big3], Machine = "P", MinFreeBytes = Free(pDest) - 10_000_000, Clock = () => clock }).Run();
var pStore = new BackupStore(pDest, "P");
Check(!tooBig.Success && tooBig.OutOfSpace && tooBig.Error!.Contains("nicht genug Platz") && tooBig.Error.Contains("Videos"),
    "zu großes erstes Backup wird vorab abgelehnt, die Meldung nennt den größten Ordner: " + tooBig.Error);
Check(pStore.FindInProgress() == null && pStore.List().Count == 0, "nach der Ablehnung wurde nichts kopiert und kein Teilstand angelegt");
var limitBig = new BackupEngine(new BackupOptions { Destination = pDest, Sources = [big3], Machine = "P", MinFreeBytes = 0, LimitBytes = 5_000_000, Clock = () => clock }).Run();
Check(!limitBig.Success && limitBig.OutOfSpace && limitBig.Error!.Contains("Limit"), "Limit wird vorab geprüft: " + limitBig.Error);

var txt3 = Path.Combine(root, "platz-text");
for (var i = 0; i < 3; i++) Write(Path.Combine(txt3, $"protokoll{i}.txt"), string.Concat(Enumerable.Range(0, 2_500_000).Select(k => $"{k % 17};ok\n"))[..10_000_000]);
var tDest = Path.Combine(root, "ziel15"); Directory.CreateDirectory(tDest);
var fitsCompressed = new BackupEngine(new BackupOptions { Destination = tDest, Sources = [txt3], Machine = "T", MinFreeBytes = Free(tDest) - 20_000_000, Compression = Compression.Strong, Clock = () => clock }).Run();
Check(fitsCompressed.Success && fitsCompressed.Info!.BytesStored < 20_000_000,
    $"30 MB Text bei 20 MB Spielraum: mit Komprimierung angelaufen und passend ({fitsCompressed.Error}{fitsCompressed.Info?.BytesStored} Byte belegt)");

var rsm = Path.Combine(root, "platz-fortsetzen");
for (var i = 0; i < 6; i++) Write(Path.Combine(rsm, $"teil{i}.bin"), "");
for (var i = 0; i < 6; i++) File.WriteAllBytes(Path.Combine(rsm, $"teil{i}.bin"), Noise(5_000_000));
var rDest = Path.Combine(root, "ziel16"); Directory.CreateDirectory(rDest);
var rStore = new BackupStore(rDest, "R");
var half = Path.Combine(rStore.MachineDir, BackupStore.NameFor(clock) + BackupStore.InProgressSuffix, BackupStore.MapSource(rsm));
Directory.CreateDirectory(half);
for (var i = 0; i < 4; i++) File.Copy(Path.Combine(rsm, $"teil{i}.bin"), Path.Combine(half, $"teil{i}.bin")); // wie ein abgebrochener Lauf
var resumed = new BackupEngine(new BackupOptions { Destination = rDest, Sources = [rsm], Machine = "R", MinFreeBytes = Free(rDest) - 15_000_000, Clock = () => clock.AddMinutes(5) }).Run();
Check(resumed.Success && resumed.Info!.FilesCopied == 6, $"beim Fortsetzen zählt nur, was noch fehlt (10 von 30 MB): {resumed.Error}");

var sp = new Settings { Destination = "x", Frequency = Frequency.Hourly, LastSuccess = now.AddDays(-30), LastAttempt = now.AddMinutes(-10), LastError = "voll", LastErrorIsSpace = true };
Check(sp.NextBackup(now) == now.AddMinutes(50), "nach Platzmangel bei stündlichen Backups erst nach einer Stunde erneut");
sp.Frequency = Frequency.Weekly;
Check(sp.NextBackup(now) == now.AddMinutes(-10).AddHours(6), "nach Platzmangel sonst höchstens alle 6 Stunden");
sp.LastErrorIsSpace = false;
Check(sp.NextBackup(now) == now.AddMinutes(5), "anderer Fehler: wieder nach 15 Minuten");
var sp2 = new Settings();
sp2.ApplyResult(new BackupResult { Error = "voll", OutOfSpace = true }, now);
Check(sp2.LastErrorIsSpace, "Platzfehler wird vermerkt");
sp2.ApplyResult(new BackupResult { Success = true, Snapshot = new Snapshot(now, "x"), Info = new BackupInfo() }, now);
Check(!sp2.LastErrorIsSpace, "nach Erfolg zurückgesetzt");

// 19. Systemsicherung (ohne Adminrechte prüfbare Teile)
var mw = Path.Combine(root, "meta-rundlauf"); Directory.CreateDirectory(mw);
using (var w = new MetadataWriter(mw))
{
    var sdA = new byte[] { 1, 0, 4, 128, 20, 0, 0, 0 };
    w.Add(new MetaEntry(@"C\Windows", MetaKind.Directory, FileAttributes.Directory, w.SecurityId(sdA)));
    w.Add(new MetaEntry(@"C\Windows\notepad.exe", MetaKind.File, FileAttributes.Archive | FileAttributes.ReadOnly, w.SecurityId((byte[])sdA.Clone())));
    w.Add(new MetaEntry(@"C\Dokumente und Einstellungen", MetaKind.ReparseDirectory, FileAttributes.Hidden | FileAttributes.System, -1, [9, 8, 7]));
    w.Complete();
}
var (rtEntries, rtSecurity) = MetadataWriter.Read(Path.Combine(mw, MetadataWriter.FileName));
Check(rtEntries.Count == 3 && rtSecurity.Count == 1 && rtEntries[1].SecurityId == 0 && rtEntries[1].Attributes.HasFlag(FileAttributes.ReadOnly)
      && rtEntries[2].Kind == MetaKind.ReparseDirectory && rtEntries[2].Reparse!.SequenceEqual(new byte[] { 9, 8, 7 }) && rtEntries[2].SecurityId == -1,
    "Begleitdatei: Rundlauf, gleiche Berechtigungen nur einmal");
var mw2 = Path.Combine(root, "meta-kurznamen"); Directory.CreateDirectory(mw2);
using (var w = new MetadataWriter(mw2))
{
    w.Add(new MetaEntry(@"C\Program Files", MetaKind.Directory, FileAttributes.Directory, -1, null, "PROGRA~1"));
    w.Add(new MetaEntry(@"C\Windows", MetaKind.Directory, FileAttributes.Directory, -1));
    w.Complete();
}
var shortRt = MetadataWriter.Read(Path.Combine(mw2, MetadataWriter.FileName)).Entries;
Check(shortRt[0].ShortName == "PROGRA~1" && shortRt[1].ShortName == null, "Begleitdatei Fassung 2: kurze 8.3-Namen");
// Fassung 1 (1.4) ohne Kurznamen bleibt lesbar
var v1File = Path.Combine(root, "meta-v1.tbbmeta");
using (var f = File.Create(v1File))
{
    f.Write("TBBMETA1"u8);
    using var z = new System.IO.Compression.DeflateStream(f, System.IO.Compression.CompressionLevel.Fastest);
    using var bw = new BinaryWriter(z, System.Text.Encoding.UTF8);
    bw.Write((byte)MetaKind.File); bw.Write(@"C\alt.txt"); bw.Write((uint)FileAttributes.Archive); bw.Write7BitEncodedInt(0); bw.Write7BitEncodedInt(0);
    bw.Write((byte)0); bw.Write7BitEncodedInt(0);
}
var v1 = MetadataWriter.Read(v1File).Entries;
Check(v1.Count == 1 && v1[0].Path == @"C\alt.txt" && v1[0].ShortName == null && v1[0].SecurityId == -1, "Begleitdatei Fassung 1 (1.4) weiter lesbar");

var sys = Path.Combine(root, "system");
Write(Path.Combine(sys, "Programme", "app.exe"), "programm");
Write(Path.Combine(sys, "Programme", "nur-live.txt"), "steht nur im laufenden System");
Write(Path.Combine(sys, "Temp-ausgeschlossen", "x.txt"), "x");
Write(Path.Combine(sys, "Ziel-der-Junction", "geheim.txt"), "darf nicht doppelt gesichert werden");
Junction(Path.Combine(sys, "Verweis"), Path.Combine(sys, "Ziel-der-Junction"));
File.SetAttributes(Path.Combine(sys, "Programme", "app.exe"), FileAttributes.ReadOnly | FileAttributes.Archive);
FileOps.CreateHardLink(Path.Combine(sys, "Programme", "app-zweitname.exe"), Path.Combine(sys, "Programme", "app.exe"));
var aclFile = new FileInfo(Path.Combine(sys, "Programme", "app.exe"));
var aclRules = aclFile.GetAccessControl();
aclRules.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null), FileSystemRights.Write, AccessControlType.Deny));
aclFile.SetAccessControl(aclRules);
// Schattenkopie-Attrappe: liefert für C:\ einen Spiegelordner, der sich vom laufenden System unterscheidet.
var mirror = Path.Combine(root, "spiegel");
var frozen = Path.Combine(mirror, sys[3..]); // derselbe Ordner, wie ihn die Momentaufnahme zeigt
Write(Path.Combine(frozen, "Programme", "app.exe"), "programm");
FileOps.CreateHardLink(Path.Combine(frozen, "Programme", "app-zweitname.exe"), Path.Combine(frozen, "Programme", "app.exe"));
File.SetAttributes(Path.Combine(frozen, "Programme", "app.exe"), FileAttributes.ReadOnly | FileAttributes.Archive);
var frozenAcl = new FileInfo(Path.Combine(frozen, "Programme", "app.exe")).GetAccessControl();
frozenAcl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null), FileSystemRights.Write, AccessControlType.Deny));
new FileInfo(Path.Combine(frozen, "Programme", "app.exe")).SetAccessControl(frozenAcl);
var frozenDirAcl = new DirectoryInfo(Path.Combine(frozen, "Programme")).GetAccessControl();
frozenDirAcl.SetAccessRuleProtection(isProtected: true, preserveInheritance: true); // Vererbung unterbrochen, wie oft in Windows
new DirectoryInfo(Path.Combine(frozen, "Programme")).SetAccessControl(frozenDirAcl);
Write(Path.Combine(frozen, "Programme", "nur-im-snapshot.txt"), "eingefrorener Stand");
Write(Path.Combine(frozen, "Programme", "Ein recht langer Dateiname.txt"), "hat vielleicht einen Kurznamen");
Write(Path.Combine(frozen, "Temp-ausgeschlossen", "x.txt"), "x");
Write(Path.Combine(frozen, "Ziel-der-Junction", "geheim.txt"), "darf nicht doppelt gesichert werden");
Junction(Path.Combine(frozen, "Verweis"), Path.Combine(frozen, "Ziel-der-Junction"));
var fake = new FakeSnapshots(mirror);
var sysDest = Path.Combine(root, "ziel17"); Directory.CreateDirectory(sysDest);
var me = WindowsIdentity.GetCurrent().User!.Value;
BackupOptions SysOpts(DateTime c, string? dest = null, string machine = "SYS") => new() { Destination = dest ?? sysDest, Sources = [sys], Machine = machine, MinFreeBytes = 0, Clock = () => c, Snapshots = fake,
    SystemMetadata = true, OwnerSid = me, Exclusions = [Path.Combine(sys, "Temp-ausgeschlossen")] };
var sys1 = new BackupEngine(SysOpts(clock)).Run();
var sysStore = new BackupStore(sysDest, "SYS");
var sysSnap = sysStore.List().Last();
string InSys(Snapshot s, params string[] parts) => Restore.InSnapshot(s, Path.Combine([sys, .. parts]));
Check(sys1.Success && fake.Created == 1 && fake.Disposed == 1, $"Schattenkopie angelegt und wieder entfernt: {sys1.Error} {fake.Created}/{fake.Disposed}");
Check(File.Exists(InSys(sysSnap, "Programme", "nur-im-snapshot.txt")) && !File.Exists(InSys(sysSnap, "Programme", "nur-live.txt")), "gelesen wird aus der Schattenkopie");
Check(Directory.Exists(InSys(sysSnap, "Temp-ausgeschlossen")) && !Directory.EnumerateFileSystemEntries(InSys(sysSnap, "Temp-ausgeschlossen")).Any(),
    "Ausschlüsse greifen am Originalpfad, auch beim Lesen aus der Schattenkopie; der Ordner bleibt leer erhalten");
Check(!Directory.Exists(InSys(sysSnap, "Verweis")) && File.Exists(InSys(sysSnap, "Ziel-der-Junction", "geheim.txt")), "Junction wird nicht verfolgt, ihr Ziel nur einmal gesichert");
Check(Inode(InSys(sysSnap, "Programme", "app.exe")) == Inode(InSys(sysSnap, "Programme", "app-zweitname.exe")), "Hardlinks der Quelle bleiben im Backup Hardlinks");
var (sysEntries, sysSecurity) = MetadataWriter.Read(Path.Combine(sysSnap.Path, MetadataWriter.FileName));
MetaEntry? Entry(params string[] parts) => sysEntries.FirstOrDefault(e => e.Path.Equals(Path.GetRelativePath(sysSnap.Path, InSys(sysSnap, parts)), StringComparison.OrdinalIgnoreCase));
var appEntry = Entry("Programme", "app.exe");
var srcSd = FileOps.Inspect(Path.Combine(frozen, "Programme", "app.exe"), false, false)!.Security!;
Check(appEntry != null && appEntry.Attributes.HasFlag(FileAttributes.ReadOnly) && appEntry.SecurityId >= 0 && sysSecurity[appEntry.SecurityId].SequenceEqual(srcSd),
    "Systemdaten: Original-Attribute und Berechtigungen (samt Verweigerung für Gäste) festgehalten");
var linkEntry = Entry("Verweis");
Check(linkEntry is { Kind: MetaKind.ReparseDirectory, Reparse.Length: > 8 } && BitConverter.ToUInt32(linkEntry.Reparse, 0) == 0xA0000003, "Junction mit Verweisdaten festgehalten");
Check(Entry() is { Kind: MetaKind.Directory } && Entry("Programme") is { Kind: MetaKind.Directory } && Entry("Programme", "app-zweitname.exe") is { Kind: MetaKind.File },
    "Ordner und alle Namen haben Einträge");
Check(sysSecurity.Count < sysEntries.Count(e => e.SecurityId >= 0), $"Berechtigungen nur einmal je Variante: {sysSecurity.Count} für {sysEntries.Count} Einträge");
var storeAcl = new DirectoryInfo(sysStore.MachineDir).GetAccessControl();
var storeRules = storeAcl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
Check(storeAcl.AreAccessRulesProtected && storeRules.Count == 3 && storeRules.Any(r => r.IdentityReference.Value == me) && storeRules.Any(r => r.IdentityReference.Value == "S-1-5-18"),
    "Ablage: nur SYSTEM, Administratoren und der eingerichtete Benutzer");
var sys2 = new BackupEngine(SysOpts(clock.AddHours(1))).Run();
var sysSnap2 = sysStore.List().Last();
Check(sys2.Success && Inode(InSys(sysSnap2, "Programme", "app-zweitname.exe")) == Inode(InSys(sysSnap, "Programme", "app.exe")), "zweites Backup: Hardlink-Gruppe zeigt weiter auf dieselbe Datei");
Check(sysStore.State.UsageBytes == sysStore.MeasureUsage(), "Buchführung zählt die Begleitdatei mit");

// 19a. Parallel gesichert = nacheinander gesichert: dieselben Dateien, Größen, Zeiten, Attribute und Hardlinks, dieselben
// Zähler – auch mit Komprimierung und im zweiten, verlinkenden Lauf.
var parSrc = Path.Combine(root, "parallel-quelle");
for (var i = 0; i < 300; i++) Write(Path.Combine(parSrc, $"o{i % 5}", $"u{i % 3}", $"d{i:000}.txt"), new string((char)('a' + i % 26), i * 37 % 20000 + 1));
File.SetAttributes(Path.Combine(parSrc, "o0", "u0", "d000.txt"), FileAttributes.Hidden | FileAttributes.Archive);
// Nur der gesicherte Teilbaum: die Ordner darüber („C“, „Users“ …) legt die Engine nur an, ihre Zeit ist die des Laufs.
// Verglichen werden auch die Inhalte und welche Namen im Backup dieselbe Datei sind (Gruppe = erster Name dieser Datei).
string Shape(string snapPath)
{
    var groups = new Dictionary<string, int>();
    return string.Join("\n", Directory.EnumerateFileSystemEntries(Restore.InSnapshot(new Snapshot(default, snapPath), parSrc), "*", SearchOption.AllDirectories)
        .Order(StringComparer.OrdinalIgnoreCase).Select(p =>
        {
            var rel = Path.GetRelativePath(snapPath, p);
            if (Directory.Exists(p)) return $"D {rel} {Directory.GetLastWriteTimeUtc(p):O}";
            var fi = new FileInfo(p);
            var id = Inode(p);
            if (!groups.TryGetValue(id, out var g)) groups[id] = g = groups.Count;
            return $"F {rel} {fi.Length} {fi.LastWriteTimeUtc:O} {fi.Attributes} links={FileOps.LinkCount(p)} gruppe={g} inhalt={Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))[..16]}";
        }));
}
BackupResult ParRun(string dest, int par, DateTime c) => new BackupEngine(new BackupOptions { Destination = dest, Sources = [parSrc], Machine = "PAR",
    MinFreeBytes = 0, Clock = () => c, Parallelism = par, Compression = Compression.Strong }).Run();
var seqDest = Path.Combine(root, "ziel-nacheinander"); var parDest = Path.Combine(root, "ziel-parallel");
Directory.CreateDirectory(seqDest); Directory.CreateDirectory(parDest);
var seq1 = ParRun(seqDest, 1, clock); var par1 = ParRun(parDest, 4, clock);
foreach (var i in new[] { 3, 77, 150, 299 }) File.AppendAllText(Path.Combine(parSrc, $"o{i % 5}", $"u{i % 3}", $"d{i:000}.txt"), "geändert");
File.Delete(Path.Combine(parSrc, "o1", "u1", "d001.txt"));
var seq2 = ParRun(seqDest, 1, clock.AddHours(1)); var par2 = ParRun(parDest, 4, clock.AddHours(1));
string Counts(BackupResult r) => $"{r.Success} {r.Info?.FilesSeen} {r.Info?.FilesCopied} {r.Info?.FilesLinked} {r.Info?.BytesCopied} {r.Info?.BytesStored} {r.ProblemCount}";
var seqSnaps = new BackupStore(seqDest, "PAR").List(); var parSnaps = new BackupStore(parDest, "PAR").List();
Check(seq1.Success && par1.Success && Counts(seq1) == Counts(par1), $"parallel, erster Lauf: gleiche Zähler ({Counts(seq1)} / {Counts(par1)})");
Check(seq2.Success && par2.Success && Counts(seq2) == Counts(par2) && par2.Info!.FilesLinked == 295, $"parallel, zweiter Lauf: gleiche Zähler ({Counts(seq2)} / {Counts(par2)})");
string FirstDiff(string a, string b)
{
    var (la, lb) = (a.Split('\n'), b.Split('\n'));
    for (var i = 0; i < Math.Max(la.Length, lb.Length); i++)
        if (i >= la.Length || i >= lb.Length || la[i] != lb[i]) return $"nacheinander „{(i < la.Length ? la[i] : "-")}“ / parallel „{(i < lb.Length ? lb[i] : "-")}“";
    return "";
}
Check(seqSnaps.Count == 2 && parSnaps.Count == 2 && Shape(seqSnaps[0].Path) == Shape(parSnaps[0].Path) && Shape(seqSnaps[1].Path) == Shape(parSnaps[1].Path),
    "parallel: dieselben Dateien, Größen, Zeiten, Attribute und Hardlinks wie nacheinander: "
    + (seqSnaps.Count == 2 && parSnaps.Count == 2 ? FirstDiff(Shape(seqSnaps[0].Path), Shape(parSnaps[0].Path)) + " | " + FirstDiff(Shape(seqSnaps[1].Path), Shape(parSnaps[1].Path)) : $"{seqSnaps.Count}/{parSnaps.Count} Backups"));
Check(new BackupStore(parDest, "PAR").State.UsageBytes == new BackupStore(parDest, "PAR").MeasureUsage(), "parallel: Buchführung stimmt");

// 19b. Systemsicherung parallel: Hardlink-Gruppe mit drei Namen in einem Ordner und einem in einem späteren Ordner;
// Systemdaten wie nacheinander, jeder Eintrag nach seinem Ordner.
var parSys = Path.Combine(root, "parallel-system"); Directory.CreateDirectory(parSys);
var parFrozen = Path.Combine(mirror, parSys[3..]);
for (var i = 0; i < 40; i++) Write(Path.Combine(parFrozen, "A-erst", $"f{i:00}.dll"), new string('q', i * 101 + 1));
Write(Path.Combine(parFrozen, "A-erst", "gruppe1.dll"), "eine Datei, vier Namen");
FileOps.CreateHardLink(Path.Combine(parFrozen, "A-erst", "gruppe2.dll"), Path.Combine(parFrozen, "A-erst", "gruppe1.dll"));
FileOps.CreateHardLink(Path.Combine(parFrozen, "A-erst", "gruppe3.dll"), Path.Combine(parFrozen, "A-erst", "gruppe1.dll"));
Directory.CreateDirectory(Path.Combine(parFrozen, "B-dann"));
FileOps.CreateHardLink(Path.Combine(parFrozen, "B-dann", "gruppe4.dll"), Path.Combine(parFrozen, "A-erst", "gruppe1.dll"));
BackupOptions ParSys(string dest, int par) => new() { Destination = dest, Sources = [parSys], Machine = "PSYS", MinFreeBytes = 0, Clock = () => clock,
    Snapshots = fake, SystemMetadata = true, OwnerSid = me, Parallelism = par };
var psSeqDest = Path.Combine(root, "ziel-sys-nacheinander"); var psParDest = Path.Combine(root, "ziel-sys-parallel");
Directory.CreateDirectory(psSeqDest); Directory.CreateDirectory(psParDest);
var psSeq = new BackupEngine(ParSys(psSeqDest, 1)).Run(); var psPar = new BackupEngine(ParSys(psParDest, 4)).Run();
var psSeqSnap = new BackupStore(psSeqDest, "PSYS").List().Last(); var psParSnap = new BackupStore(psParDest, "PSYS").List().Last();
string MetaText(Snapshot s)
{
    var (es, sec) = MetadataWriter.Read(Path.Combine(s.Path, MetadataWriter.FileName));
    return string.Join("\n", es.Select(e => $"{e.Kind} {e.Path} {e.Attributes} {(e.SecurityId >= 0 ? Convert.ToHexString(sec[e.SecurityId]) : "-")} {e.ShortName}"));
}
var psEntries = MetadataWriter.Read(Path.Combine(psParSnap.Path, MetadataWriter.FileName)).Entries;
var psIndex = psEntries.Select((e, i) => (e.Path, i)).ToDictionary(x => x.Path, x => x.i, StringComparer.OrdinalIgnoreCase);
Check(psSeq.Success && psPar.Success && MetaText(psSeqSnap) == MetaText(psParSnap), $"Systemsicherung parallel: Systemdaten wie nacheinander ({psSeq.Error}{psPar.Error})");
Check(psEntries.All(e => Path.GetDirectoryName(e.Path) is not { Length: > 0 } dir || !psIndex.TryGetValue(dir, out var d) || d < psIndex[e.Path]),
    "Systemsicherung parallel: jeder Eintrag steht nach seinem Ordner");
string InPs(params string[] parts) => Restore.InSnapshot(psParSnap, Path.Combine([parSys, .. parts]));
var groupIds = new[] { InPs("A-erst", "gruppe1.dll"), InPs("A-erst", "gruppe2.dll"), InPs("A-erst", "gruppe3.dll"), InPs("B-dann", "gruppe4.dll") }.Select(Inode).Distinct().Count();
Check(groupIds == 1 && psPar.Info!.FilesLinked == 3 && psPar.Info.FilesCopied == 41, $"Systemsicherung parallel: vier Namen bleiben eine Datei ({groupIds} IDs, {psPar.Info?.FilesLinked} verlinkt, {psPar.Info?.FilesCopied} kopiert)");

// Umstieg einer bestehenden Ablage auf die Systemsicherung: nur der Ablageordner wird geschützt (kein Durchgang durch alte
// Backups), ein angefangenes Backup aber bekommt die Rechte durchgereicht, weil dort jetzt Systemdaten hineinkommen.
var mixDest = Path.Combine(root, "ziel19b"); Directory.CreateDirectory(mixDest);
var mixUser = new BackupEngine(new BackupOptions { Destination = mixDest, Sources = [sys], Machine = "MIX", MinFreeBytes = 0, Clock = () => clock }).Run();
var mixStore = new BackupStore(mixDest, "MIX");
var mixOld = mixStore.List().Last().Path;
var partial = Path.Combine(mixStore.MachineDir, BackupStore.NameFor(clock.AddMinutes(30)) + BackupStore.InProgressSuffix);
var partialSource = BackupStore.MapSource(sys); // vor dem Umstieg angelegt, mit den Rechten von damals
Directory.CreateDirectory(Path.Combine(partial, partialSource));
BackupOptions SysAt(DateTime c, string dest, string machine) => SysOpts(c, dest, machine);
var mixSys = new BackupEngine(SysAt(clock.AddHours(1), mixDest, "MIX")).Run();
// Wer welche Rechte hat (im Temp-Ordner stehen SYSTEM, Administratoren und der Benutzer auch vorher drin, aber mit Vollzugriff).
static HashSet<string> Sids(string dir) => new DirectoryInfo(dir).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
    .Cast<FileSystemAccessRule>().Select(r => $"{r.IdentityReference.Value}:{(int)r.FileSystemRights:X}").ToHashSet();
var expected = BackupEngine.StoreSecurity(me).GetAccessRules(true, false, typeof(SecurityIdentifier))
    .Cast<FileSystemAccessRule>().Select(r => $"{r.IdentityReference.Value}:{(int)r.FileSystemRights:X}").ToHashSet();
var mixNew = mixStore.List().Last().Path;
Check(mixUser.Success && mixSys.Success && new DirectoryInfo(mixStore.MachineDir).GetAccessControl().AreAccessRulesProtected, "bestehende Ablage wird beim Umstieg geschützt");
Check(Sids(mixNew).SetEquals(expected) && Sids(Path.Combine(mixNew, partialSource)).SetEquals(expected), "angefangenes Backup erbt die geschützten Rechte bis in die Unterordner");
Check(!Sids(mixOld).SetEquals(expected), "ältere Backups werden nicht umgeschrieben (kein Durchgang durch den Baum)");
var mixAclBefore = new DirectoryInfo(mixStore.MachineDir).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
var mixSys2 = new BackupEngine(SysAt(clock.AddHours(2), mixDest, "MIX")).Run();
Check(mixSys2.Success && new DirectoryInfo(mixStore.MachineDir).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access) == mixAclBefore, "unveränderte Rechte werden nicht neu gesetzt");
var linkDest = Path.Combine(root, "ziel19c"); var linkTarget = Path.Combine(root, "ziel19c-anderswo");
Directory.CreateDirectory(Path.Combine(linkDest, BackupStore.DbName)); Directory.CreateDirectory(linkTarget);
Junction(Path.Combine(linkDest, BackupStore.DbName, "LINK"), linkTarget);
var viaLink = new BackupEngine(SysAt(clock, linkDest, "LINK")).Run();
Check(!viaLink.Success && !Directory.EnumerateFileSystemEntries(linkTarget).Any(), "Systemsicherung schreibt nie durch einen Verknüpfungspunkt an Stelle der Ablage");

// Ziele für die Systemsicherung
Check(SystemRunner.CheckDestination(@"\\nas\backup", [@"C:\"]) != null, "Systemsicherung: Netzwerkziel abgelehnt");
Check(SystemRunner.CheckDestination(Path.Combine(root, "ziel"), [root]) != null, "Systemsicherung: Ziel im gesicherten Laufwerk abgelehnt");
Check(SystemRunner.CheckDestination(Environment.GetFolderPath(Environment.SpecialFolder.Windows), [Path.Combine(root, "q")]) != null, "Systemsicherung: Windows-Ordner abgelehnt");
Check(SystemRunner.CheckDestination(Path.Combine(root, "ziel"), [Path.Combine(root, "quelle")]) == null, "Systemsicherung: eigenes NTFS-Ziel erlaubt");
Check(new ExclusionRules([]).IsExcluded(@"C:\Users\x\NTUSER.DAT", "NTUSER.DAT") && !new ExclusionRules([], systemBackup: true).IsExcluded(@"C:\Users\x\NTUSER.DAT", "NTUSER.DAT")
      && new ExclusionRules([], systemBackup: true).IsExcluded(@"C:\pagefile.sys", "pagefile.sys"),
    "Benutzer-Registry: in der Benutzer-Sicherung ausgelassen, in der Systemsicherung dabei");

// 20. Wiederherstellen einer Systemsicherung (Schritt 2) – ohne Adminrechte: alles außer fremden Besitzern und Symlinks
var restoreSnap = sysStore.List().Last().Path;
var restoreRoot = BackupStore.MapSource(sys);
var restoreTarget = Path.Combine(root, "zurueck");
var restoreLog = new List<string>();
var (measuredFiles, measuredBytes) = SystemRestore.Measure(restoreSnap, restoreRoot);
var sysRestored = new SystemRestore(restoreSnap, restoreRoot, restoreTarget, restoreLog.Add).Run(bytesTotal: measuredBytes);
string Back(params string[] parts) => Path.Combine([restoreTarget, .. parts]);
Check(SystemRestore.IsSystemBackup(restoreSnap) && sysRestored.ProblemCount == 0, "Wiederherstellung ohne Probleme: " + string.Join(" | ", sysRestored.Problems.Take(3)));
Check(sysRestored.Files == measuredFiles && sysRestored.Bytes == measuredBytes, $"Vorab-Messung passt: {measuredFiles}/{sysRestored.Files} Dateien, {measuredBytes}/{sysRestored.Bytes} Byte");
Check(File.ReadAllText(Back("Programme", "nur-im-snapshot.txt")) == "eingefrorener Stand" && File.ReadAllText(Back("Ziel-der-Junction", "geheim.txt")) == "darf nicht doppelt gesichert werden",
    "Inhalte zurück");
Check(Inode(Back("Programme", "app.exe")) == Inode(Back("Programme", "app-zweitname.exe")) && FileOps.LinkCount(Back("Programme", "app.exe")) == 2 && sysRestored.Links == 1,
    "Hardlink-Gruppe wieder eine Datei mit zwei Namen");
Check(FileOps.ReparseTag(Back("Verweis")) == 0xA0000003 && new DirectoryInfo(Back("Verweis")).LinkTarget == new DirectoryInfo(Path.Combine(frozen, "Verweis")).LinkTarget,
    "Junction wieder angelegt, mit demselben Ziel wie im Original");
const AccessControlSections sdParts = AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access;
string FileSddl(string p) => new FileInfo(p).GetAccessControl(sdParts).GetSecurityDescriptorSddlForm(sdParts);
string DirSddl(string p) => new DirectoryInfo(p).GetAccessControl(sdParts).GetSecurityDescriptorSddlForm(sdParts);
var restoredRules = new FileInfo(Back("Programme", "app.exe")).GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();
Check(restoredRules.Any(r => r.AccessControlType == AccessControlType.Deny && r.IdentityReference.Value == "S-1-5-32-546")
      && FileSddl(Back("Programme", "app.exe")) == FileSddl(Path.Combine(frozen, "Programme", "app.exe")),
    $"Berechtigung der Datei genau wie im Original (Besitzer, Gruppe, DACL samt „Gäste: Schreiben verweigert“): {FileSddl(Back("Programme", "app.exe"))} // {FileSddl(Path.Combine(frozen, "Programme", "app.exe"))}");
Check(new DirectoryInfo(Back("Programme")).GetAccessControl().AreAccessRulesProtected && DirSddl(Back("Programme")) == DirSddl(Path.Combine(frozen, "Programme")),
    $"Ordner mit unterbrochener Vererbung genau wie im Original: {DirSddl(Back("Programme"))} // {DirSddl(Path.Combine(frozen, "Programme"))}");
Check(FileSddl(Back("Programme", "nur-im-snapshot.txt")) == FileSddl(Path.Combine(frozen, "Programme", "nur-im-snapshot.txt")), "geerbte Berechtigung samt Kennzeichen „automatisch vererbt“ wie im Original");
Check(File.GetAttributes(Back("Programme", "app.exe")).HasFlag(FileAttributes.ReadOnly) && !File.GetAttributes(Back("Programme", "nur-im-snapshot.txt")).HasFlag(FileAttributes.ReadOnly),
    "Attribute wie im Original (der Schreibschutz der Backup-Kopien kommt nicht mit)");
Check(Directory.Exists(Back("Temp-ausgeschlossen")) && !Directory.EnumerateFileSystemEntries(Back("Temp-ausgeschlossen")).Any(), "ausgeschlossener Ordner leer wieder da");
Check(Directory.GetLastWriteTimeUtc(Back("Programme")) == Directory.GetLastWriteTimeUtc(Path.Combine(restoreSnap, restoreRoot, "Programme")), "Ordnerzeiten zurück");
Check(SystemRestore.Roots(restoreSnap).SequenceEqual(["C"]) || SystemRestore.Roots(restoreSnap).Count == 1, "oberste Quelle im Backup erkannt: " + string.Join(",", SystemRestore.Roots(restoreSnap)));

// Datenträger (ohne Adminrechte lesbar)
var disks = Disks.List();
var tempDisks = Disks.DisksOf(root);
Check(disks.Count > 0 && tempDisks.Length > 0 && disks.Any(d => d.Number == tempDisks[0] && d.Size > 0 && d.Volumes.Any(v => v.Mounts.Contains(Path.GetPathRoot(root)!, StringComparer.OrdinalIgnoreCase))),
    "Datenträger und ihre Laufwerke erkannt: " + string.Join(" | ", disks.Select(d => d.Describe())));
var mountId = Disks.MountedDevicesId(Path.GetPathRoot(root)!);
Check(mountId is { Length: 24 or 12 } && (mountId.Length == 12 || System.Text.Encoding.ASCII.GetString(mountId, 0, 8) == "DMIO:ID:"), "Partitionskennung für MountedDevices lesbar");
Check(Disks.FreeLetters().Count > 0, "freie Laufwerksbuchstaben gefunden");
var sysDisk = disks.First(d => d.Number == Disks.DisksOf(Environment.SystemDirectory)[0]);
Check(sysDisk.DataPartitions >= 1 && sysDisk.UnreadablePartitions == 0, $"Partitionstabelle lesbar: Windows-Platte {sysDisk.DataPartitions} Datenpartition(en), {sysDisk.ReadableVolumes} lesbar");
Check(RescueMedia.Unsuitable(sysDisk) != null && RescueMedia.Unsuitable(sysDisk with { Number = 99, BusType = 7, Volumes = [], DataPartitions = 1 }) != null
      && RescueMedia.Unsuitable(sysDisk with { Number = 99, BusType = 7, Volumes = [], DataPartitions = 0, Size = 8_000_000_000 }) == null
      && RescueMedia.Unsuitable(sysDisk with { Number = 99, BusType = 7, Volumes = [], DataPartitions = 0, Size = 8_000_000_000 }, [99]) != null,
    "Rettungsstick: Windows-Platte, nicht lesbare Partitionen und gesperrte Platten sind ausgeschlossen, ein leerer USB-Stick passt");
// Tief liegende Ablage (Ziel in einem Unterordner) wird gefunden
var nested = Path.Combine(root, "suche", "Backups", "PC", BackupStore.DbName); Directory.CreateDirectory(nested);
Check(RescueMedia.FindStores(Path.Combine(root, "suche"), 3).Contains(nested, StringComparer.OrdinalIgnoreCase) && RescueMedia.HoldsBackups(Path.Combine(root, "suche")),
    "Ablage drei Ordner tief gefunden");
Check(new ExclusionRules([]).IsExcluded(@"C:\Users\x\AppData\Local\Microsoft\WindowsApps", "WindowsApps")
      && !new ExclusionRules([], systemBackup: true).IsExcluded(@"C:\Users\x\AppData\Local\Microsoft\WindowsApps", "WindowsApps"),
    "App-Aliase: in der Benutzer-Sicherung ausgelassen, in der Systemsicherung dabei");
// Kurznamen werden in der Systemsicherung festgehalten (soweit das Test-Laufwerk welche anlegt)
var expectedShort = FileOps.ListWithIds(Path.Combine(frozen, "Programme")).First(e => e.Name == "Ein recht langer Dateiname.txt").ShortName;
var recordedShort = MetadataWriter.Read(Path.Combine(restoreSnap, MetadataWriter.FileName)).Entries.First(e => e.Path.EndsWith("Ein recht langer Dateiname.txt")).ShortName;
Check(recordedShort == expectedShort, $"Kurzname festgehalten: {expectedShort ?? "(Laufwerk ohne Kurznamen)"} / {recordedShort ?? "–"}");

// 21. Befunde der Prüfung von Build 25 (TB-01 bis TB-20)
bool Rejects(Action a) { try { a(); return false; } catch (InvalidDataException) { return true; } }

// TB-01: Ersetzen und Löschen entfernen bei einer Verknüpfung nur den Verweis, nie das, worauf er zeigt.
var j1 = Path.Combine(root, "tb01");
var j1Data = Path.Combine(j1, "Daten"); Write(Path.Combine(j1Data, "wichtig.txt"), "darf nicht verschwinden");
var j1Backup = Path.Combine(j1, "aus-dem-backup"); Write(Path.Combine(j1Backup, "neu.txt"), "aus dem Backup");
bool J1Intact() => File.Exists(Path.Combine(j1Data, "wichtig.txt")) && File.ReadAllText(Path.Combine(j1Data, "wichtig.txt")) == "darf nicht verschwinden";
var j1Link = Path.Combine(j1, "Ordner"); Junction(j1Link, j1Data);
Restore.Run(j1Backup, j1Link, Conflict.Replace);
Check(J1Intact() && File.ReadAllText(Path.Combine(j1Link, "neu.txt")) == "aus dem Backup" && (File.GetAttributes(j1Link) & FileAttributes.ReparsePoint) == 0,
    "TB-01: Ersetzen einer Junction lässt ihr Ziel unberührt");
var j1Dir = Path.Combine(j1, "Ordner2"); Directory.CreateDirectory(j1Dir); Junction(Path.Combine(j1Dir, "Verweis"), j1Data);
Restore.Run(j1Backup, j1Dir, Conflict.Replace);
Check(J1Intact() && !Directory.Exists(Path.Combine(j1Dir, "Verweis")), "TB-01: Junction in einem ersetzten Ordner – ihr Ziel bleibt");
var j1Link3 = Path.Combine(j1, "Ordner3"); Junction(j1Link3, j1Data);
using (var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel();
    try { Restore.Run(j1Backup, j1Link3, Conflict.Replace, cancelled.Token); } catch (OperationCanceledException) { }
}
Check(J1Intact() && (File.GetAttributes(j1Link3) & FileAttributes.ReparsePoint) != 0 && !Directory.EnumerateFileSystemEntries(j1).Any(e => e.Contains(".timebackupbox-")),
    "TB-01: abgebrochenes Wiederherstellen lässt Junction und Ziel, wie sie waren");
var j1Link4 = Path.Combine(j1, "Ordner4"); Junction(j1Link4, j1Data);
BackupStore.DeleteTree(j1Link4);
Check(!Directory.Exists(j1Link4) && J1Intact(), "TB-01: DeleteTree auf eine Junction entfernt nur den Verweis");

// TB-02: Nicht lesbares und nicht verbundenes bleibt in seiner letzten Fassung – über mehrere Läufe und beim Ausdünnen.
var tb2 = Path.Combine(root, "tb02"); var t2A = Path.Combine(tb2, "A"); var t2B = Path.Combine(tb2, "B");
var t2Dest = Path.Combine(root, "ziel-tb02"); Directory.CreateDirectory(t2Dest);
string T2A(string n) => Path.Combine(t2A, n);
Write(T2A("gesperrt.txt"), "alt gesperrt"); Write(T2A("verboten.txt"), "alt verboten"); Write(T2A("normal.txt"), "normal 1"); Write(T2A("geloescht.txt"), "wird gelöscht");
var t2b = Path.Combine(t2B, "Unterordner", "b.txt"); Write(t2b, "Daten auf B");
var c2 = clock;
long t2Limit = 0;
BackupOptions T2() => new() { Destination = t2Dest, Sources = [t2A, t2B], Machine = "TB02", MinFreeBytes = 0, Clock = () => c2, LimitBytes = t2Limit };
var t2r1 = new BackupEngine(T2()).Run();
var t2Store = new BackupStore(t2Dest, "TB02");
var t2s1 = t2Store.List().Last();
Check(t2r1.Success, "TB-02: erstes Backup: " + t2r1.Error);
Directory.Move(t2B, t2B + "-abgezogen");
c2 = c2.AddHours(1);
File.WriteAllText(T2A("normal.txt"), "normal 2 geändert"); File.Delete(T2A("geloescht.txt"));
File.WriteAllText(T2A("gesperrt.txt"), "neu gesperrt, länger"); File.WriteAllText(T2A("verboten.txt"), "neu verboten, länger");
Deny(T2A("verboten.txt"), FileSystemRights.ReadData);
BackupResult t2r2;
using (new FileStream(T2A("gesperrt.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) t2r2 = new BackupEngine(T2()).Run();
Deny(T2A("verboten.txt"), FileSystemRights.ReadData, remove: true);
var t2s2 = t2Store.List().Last();
Check(t2r2.Success && t2s2.Path == t2r2.Snapshot?.Path, "TB-02: Lauf mit fehlender Quelle, geöffneter und gesperrter Datei gelingt: " + t2r2.Error);
Check(File.Exists(Restore.InSnapshot(t2s2, t2b)) && File.ReadAllText(Restore.InSnapshot(t2s2, t2b)) == "Daten auf B" && Inode(Restore.InSnapshot(t2s2, t2b)) == Inode(Restore.InSnapshot(t2s1, t2b)),
    "TB-02: nicht verbundene Quelle bleibt in ihrer letzten Fassung (als Hardlink)");
Check(File.ReadAllText(Restore.InSnapshot(t2s2, T2A("gesperrt.txt"))) == "alt gesperrt" && File.ReadAllText(Restore.InSnapshot(t2s2, T2A("verboten.txt"))) == "alt verboten",
    "TB-02: geöffnete und nicht lesbare Datei: letzte Fassung übernommen");
Check(!File.Exists(Restore.InSnapshot(t2s2, T2A("geloescht.txt"))) && File.ReadAllText(Restore.InSnapshot(t2s2, T2A("normal.txt"))) == "normal 2 geändert",
    "TB-02: gelöschte Datei bleibt gelöscht, geänderte ist neu");
var t2i2 = t2r2.Info!;
Check(t2i2.FilesCarried == 3 && t2i2.Carried.Count == 3 && t2i2.Carried.All(c => c.Since == t2s1.Date) && t2i2.Sources.Contains(t2B, StringComparer.OrdinalIgnoreCase),
    $"TB-02: übernommene Fassungen vermerkt ({t2i2.FilesCarried} Dateien: {string.Join("; ", t2i2.Carried.Select(c => $"{c.Path} – {c.Reason} – {c.Since:g}"))})");
Check(t2r2.ProblemCount >= 2, $"TB-02: die Lücken werden trotzdem gemeldet ({t2r2.ProblemCount})");
for (var k = 3; k <= 4; k++)
{
    c2 = c2.AddHours(1);
    var rk = new BackupEngine(T2()).Run();
    Check(rk.Success, $"TB-02: Folgelauf {k} ohne B: {rk.Error}");
}
var t2s4 = t2Store.List().Last();
Check(File.Exists(Restore.InSnapshot(t2s4, t2b)) && t2s4.Info!.Carried.Any(c => c.Path.Equals(t2B, StringComparison.OrdinalIgnoreCase) && c.Since == t2s1.Date),
    "TB-02: nach drei Läufen ohne B steht B noch im neuesten Backup, mit dem Datum seiner letzten Sicherung");
Check(!File.Exists(Restore.InSnapshot(t2s4, T2A("geloescht.txt"))) && File.ReadAllText(Restore.InSnapshot(t2s4, T2A("gesperrt.txt"))) == "neu gesperrt, länger",
    "TB-02: wieder lesbare Datei ist aktuell, gelöschte bleibt weg");
c2 = c2.AddHours(1);
File.WriteAllText(T2A("normal.txt"), "normal 5, noch einmal geändert");
t2Limit = t2Store.MeasureUsage() + 100;
var t2r5 = new BackupEngine(T2()).Run();
var t2After = t2Store.List();
Check(t2r5.Success && t2r5.Thinned.Count > 0 && t2After.Count == 5 - t2r5.Thinned.Count && t2r5.Snapshot != null && Directory.Exists(t2r5.Snapshot.Path) && t2After.Last().Path == t2r5.Snapshot.Path,
    $"TB-02: knappes Limit dünnt aus, das neue Backup bleibt ({t2After.Count} Backups, {t2r5.Thinned.Count} ausgedünnt): {t2r5.Error}");
Check(File.Exists(Restore.InSnapshot(t2After.Last(), t2b)) && File.ReadAllText(Restore.InSnapshot(t2After.Last(), t2b)) == "Daten auf B" && t2Store.State.UsageBytes == t2Store.MeasureUsage(),
    "TB-02: nach dem Ausdünnen ist die letzte Fassung von B noch da, Buchführung exakt");
Directory.Move(t2B + "-abgezogen", t2B);

// TB-03: Die Rettung prüft die Sicherung vollständig, bevor sie etwas löscht.
var t3 = Path.Combine(root, "tb03"); Directory.CreateDirectory(t3);
var t3bad = Path.Combine(t3, "kaputt.tbbmeta"); File.WriteAllBytes(t3bad, "TBBMETA9xxxxxxxx"u8.ToArray());
var goodMeta = File.ReadAllBytes(Path.Combine(sysSnap.Path, MetadataWriter.FileName));
var t3cut = Path.Combine(t3, "halb.tbbmeta"); File.WriteAllBytes(t3cut, goodMeta[..(goodMeta.Length / 2)]);
var t3head = Path.Combine(t3, "kopf.tbbmeta"); File.WriteAllBytes(t3head, goodMeta[..8]);
Check(Rejects(() => MetadataWriter.Read(t3bad)) && Rejects(() => MetadataWriter.Read(t3cut)) && Rejects(() => MetadataWriter.Read(t3head)),
    "TB-03: beschädigte oder abgeschnittene Systemdaten werden abgelehnt, nie als kürzer gelesen");
var t3snap = Path.Combine(t3, "2026-11-23-100000"); var t3C = Path.Combine(t3snap, "C");
var hive = new byte[16384]; "regf"u8.CopyTo(hive);
Directory.CreateDirectory(Path.Combine(t3C, "Windows", "System32", "config"));
File.WriteAllBytes(Path.Combine(t3C, SystemRestore.SystemHive), hive);
File.WriteAllText(Path.Combine(t3C, @"Windows\System32\ntoskrnl.exe"), "MZ Kern");
void T3Meta(string? skip = null)
{
    using var w = new MetadataWriter(t3snap);
    foreach (var (p, k) in new[] { ("C", MetaKind.Directory), (@"C\Windows", MetaKind.Directory), (@"C\Windows\System32", MetaKind.Directory), (@"C\Windows\System32\config", MetaKind.Directory),
                                  (@"C\Windows\System32\config\SYSTEM", MetaKind.File), (@"C\Windows\System32\ntoskrnl.exe", MetaKind.File) })
        if (p != skip) w.Add(new MetaEntry(p, k, k == MetaKind.Directory ? FileAttributes.Directory : FileAttributes.Archive, -1));
    w.Complete();
}
T3Meta();
RestoreSource? t3src = null;
try { t3src = SystemRestore.Validate(t3snap, "C"); } catch (Exception ex) { Note("TB-03: " + ex.Message); }
Check(t3src is { Entries: 6 }, "TB-03: vollständige Systemsicherung besteht die Prüfung");
T3Meta(@"C\Windows\System32\config\SYSTEM");
Check(Rejects(() => SystemRestore.Validate(t3snap, "C")), "TB-03: fehlt die Registry in den Systemdaten, wird abgelehnt");
T3Meta();
File.WriteAllBytes(Path.Combine(t3C, SystemRestore.SystemHive), new byte[16384]);
Check(Rejects(() => SystemRestore.Validate(t3snap, "C")), "TB-03: Registry ohne Kennung „regf“ wird abgelehnt");
File.WriteAllBytes(Path.Combine(t3C, SystemRestore.SystemHive), hive);
File.Copy(t3head, Path.Combine(t3snap, MetadataWriter.FileName), true);
Check(Rejects(() => SystemRestore.Validate(t3snap, "C")), "TB-03: Systemdaten nur mit Kopf werden abgelehnt");
Check(Rejects(() => SystemRestore.Validate(sysSnap.Path, BackupStore.MapSource(sys))), "TB-03: Sicherung ohne Windows wird abgelehnt");
T3Meta();
t3src = SystemRestore.Validate(t3snap, "C");
DiskInfo T3Disk(int n, string serial, int data = 1) => new(n, 500_000_000_000, "Testplatte", 11, false, [], data, serial, "GPT:" + serial);
var t3target = T3Disk(5, "SN-5");
var wipes = 0;
string? Gate(IReadOnlyList<DiskInfo> now, IReadOnlyCollection<int>? blocked = null)
{
    try { RestoreGate.Wipe(t3src!, t3target, () => now, blocked ?? Array.Empty<int>(), [1], d => ++wipes); return null; }
    catch (InvalidOperationException ex) { return ex.Message; }
}
Check(Gate([T3Disk(1, "SN-1"), t3target]) == null && wipes == 1, "TB-03/11: alles unverändert – genau dann wird gelöscht");
Check(Gate([T3Disk(1, "SN-1"), T3Disk(5, "SN-ANDERS")]) != null, "TB-11: anderer Datenträger unter derselben Nummer – nichts gelöscht");
Check(Gate([T3Disk(1, "SN-1"), t3target, t3target with { Number = 6 }]) != null, "TB-11: zweiter baugleicher Datenträger mit Daten – nicht eindeutig, nichts gelöscht");
Check(Gate([t3target with { DataPartitions = -1 }]) != null, "TB-11: Partitionstabelle nicht lesbar – nichts gelöscht");
Check(Gate([t3target], [5]) != null, "TB-10/11: Datenträger trägt inzwischen Backups – nichts gelöscht");
File.Move(Path.Combine(t3snap, MetadataWriter.FileName), Path.Combine(t3, "weg.tbbmeta"));
Check(Gate([t3target]) != null, "TB-03: Sicherung nach der Bestätigung nicht mehr erreichbar – nichts gelöscht");
File.Move(Path.Combine(t3, "weg.tbbmeta"), Path.Combine(t3snap, MetadataWriter.FileName));
File.SetLastWriteTimeUtc(Path.Combine(t3snap, MetadataWriter.FileName), DateTime.UtcNow.AddMinutes(5));
Check(Gate([t3target]) != null && wipes == 1, $"TB-03: Sicherung seit der Prüfung verändert – nichts gelöscht; insgesamt {wipes} Löschvorgang");

// TB-04: Ein unlesbarer Ordner ist eine Lücke, kein leerer Ordner.
var t4 = Path.Combine(root, "tb04"); var t4Dest = Path.Combine(root, "ziel-tb04"); var t4New = Path.Combine(root, "ziel-tb04-neu");
Write(Path.Combine(t4, "Zu", "geheim.txt"), "eins"); Write(Path.Combine(t4, "Offen", "x.txt"), "lesbar"); Directory.CreateDirectory(Path.Combine(t4, "Leer")); Write(Path.Combine(t4, "Nachbar.txt"), "nachbar");
Directory.CreateDirectory(t4Dest); Directory.CreateDirectory(t4New);
var c4 = clock;
BackupOptions T4(string d) => new() { Destination = d, Sources = [t4], Machine = "TB04", MinFreeBytes = 0, Clock = () => c4 };
var t4r1 = new BackupEngine(T4(t4Dest)).Run();
Deny(Path.Combine(t4, "Zu"), FileSystemRights.ListDirectory);
c4 = c4.AddHours(1);
var t4r2 = new BackupEngine(T4(t4Dest)).Run();
var t4r3 = new BackupEngine(T4(t4New)).Run(); // ohne ältere Fassung
Deny(Path.Combine(t4, "Zu"), FileSystemRights.ListDirectory, remove: true);
string In4(Snapshot s, params string[] p) => Restore.InSnapshot(s, Path.Combine([t4, .. p]));
Check(t4r1.Success && t4r2.Success && File.Exists(In4(t4r2.Snapshot!, "Zu", "geheim.txt")) && File.ReadAllText(In4(t4r2.Snapshot!, "Zu", "geheim.txt")) == "eins"
      && t4r2.Info!.Carried.Any(c => c.Path.Equals(Path.Combine(t4, "Zu"), StringComparison.OrdinalIgnoreCase)),
    "TB-04: unlesbarer Ordner: die letzte Fassung bleibt, als übernommen vermerkt");
Check(t4r2.ProblemCount > 0 && Directory.Exists(In4(t4r2.Snapshot!, "Leer")) && File.Exists(In4(t4r2.Snapshot!, "Offen", "x.txt")) && File.Exists(In4(t4r2.Snapshot!, "Nachbar.txt")),
    "TB-04: Lücke gemeldet; leerer Ordner und Nachbarn normal gesichert");
Check(t4r3.Success && t4r3.ProblemCount > 0 && !Directory.Exists(In4(t4r3.Snapshot!, "Zu")) && Directory.Exists(In4(t4r3.Snapshot!, "Leer")),
    "TB-04: ohne ältere Fassung erscheint der unlesbare Ordner nicht als leer gesichert, ein wirklich leerer schon");

// TB-05: Nach dem Zurückstellen der Uhr bleibt das neue Backup erhalten und ist das neueste.
var t5 = Path.Combine(root, "tb05"); var t5Dest = Path.Combine(root, "ziel-tb05"); Directory.CreateDirectory(t5Dest);
Write(Path.Combine(t5, "f.txt"), "vor der Umstellung");
var c5 = new DateTime(2026, 10, 25, 2, 50, 0);
BackupOptions T5() => new() { Destination = t5Dest, Sources = [t5], Machine = "TB05", MinFreeBytes = 0, Clock = () => c5 };
var t5r1 = new BackupEngine(T5()).Run();
c5 = new DateTime(2026, 10, 25, 2, 10, 0); // Ende der Sommerzeit: dieselbe Stunde noch einmal
File.WriteAllText(Path.Combine(t5, "f.txt"), "nach der Umstellung");
var t5r2 = new BackupEngine(T5()).Run();
var t5Store = new BackupStore(t5Dest, "TB05");
// Solange die Uhr hinter dem neuesten Backup liegt, wird nicht nach Alter ausgedünnt (sonst fiele jedes Mal der Vorgänger weg).
Check(t5r1.Success && t5r2.Success && t5r2.Snapshot != null && Directory.Exists(t5r2.Snapshot.Path) && t5Store.Latest?.Path == t5r2.Snapshot.Path
      && File.ReadAllText(Restore.InSnapshot(t5Store.Latest!, Path.Combine(t5, "f.txt"))) == "nach der Umstellung" && t5r2.Thinned.Count == 0 && t5Store.List().Count == 2,
    $"TB-05: nach Zurückstellen der Uhr bleibt das neue Backup und ist das neueste ({string.Join(", ", t5Store.List().Select(s => s.Name))})");
for (var k = 0; k < 3; k++)
{
    c5 = c5.AddMinutes(5);
    File.AppendAllText(Path.Combine(t5, "f.txt"), $" {k}");
    new BackupEngine(T5()).Run();
}
Check(t5Store.List().Count == 5, $"TB-05: weitere Läufe bei zurückgestellter Uhr löschen keinen Vorgänger ({t5Store.List().Count} Backups)");
var t5settings = new Settings { Frequency = Frequency.Hourly, Destination = t5Dest };
t5settings.ApplyResult(new BackupResult { Success = true, Snapshot = t5Store.Latest, Info = t5Store.Latest!.Info }, c5);
Check(t5settings.LastSuccess == c5 && t5settings.NextBackup(c5) == c5.AddHours(1),
    $"TB-05: der letzte Erfolg gilt nach der Uhr, nicht nach dem Namen – automatische Backups setzen nicht aus ({t5settings.LastSuccess:g})");

// TB-06: Fortsetzen veröffentlicht weder abgewählte Quellen noch veraltete Ordner.
var t6 = Path.Combine(root, "tb06"); var t6A = Path.Combine(t6, "A"); var t6B = Path.Combine(t6, "B");
var t6Dest = Path.Combine(root, "ziel-tb06"); Directory.CreateDirectory(t6Dest);
Write(Path.Combine(t6A, "a.txt"), "nur in A"); Write(Path.Combine(t6B, "Sub", "x.txt"), "in B");
var c6 = clock;
BackupResult T6(List<string> sources, CancellationTokenSource? stop = null) =>
    new BackupEngine(new BackupOptions { Destination = t6Dest, Sources = sources, Machine = "TB06", MinFreeBytes = 0, Clock = () => c6 })
        .Run(stop?.Token ?? default, stop != null ? StopAtFinish(stop) : null);
var t6Store = new BackupStore(t6Dest, "TB06");
using (var stop = new CancellationTokenSource())
    Check(T6([t6A, t6B], stop).Cancelled && t6Store.FindInProgress() is { } p6 && Directory.Exists(Path.Combine(p6, BackupStore.MapSource(t6A))), "TB-06: Teilstand mit A und B");
c6 = c6.AddHours(1);
var t6r2 = T6([t6B]);
Check(t6r2.Success && !Directory.Exists(Restore.InSnapshot(t6r2.Snapshot!, t6A)) && File.Exists(Restore.InSnapshot(t6r2.Snapshot!, Path.Combine(t6B, "Sub", "x.txt")))
      && t6Store.State.UsageBytes == t6Store.MeasureUsage(), "TB-06: abgewählte Quelle A wird beim Fortsetzen nicht mit veröffentlicht, Buchführung exakt");
c6 = c6.AddHours(1);
using (var stop = new CancellationTokenSource()) T6([t6B], stop);
Directory.Delete(Path.Combine(t6B, "Sub"), true); Write(Path.Combine(t6B, "Sub"), "jetzt eine Datei");
var t6r4 = T6([t6B]);
var t6sub = Restore.InSnapshot(t6r4.Snapshot!, Path.Combine(t6B, "Sub"));
Check(t6r4.Success && File.Exists(t6sub) && !Directory.Exists(t6sub) && File.ReadAllText(t6sub) == "jetzt eine Datei" && t6Store.State.UsageBytes == t6Store.MeasureUsage(),
    "TB-06: aus einem Ordner wurde seit dem Abbruch eine Datei – im Backup steht die Datei");
var t6sys = Path.Combine(root, "tb06sys"); var t6frozen = Path.Combine(mirror, t6sys[3..]);
Write(Path.Combine(t6frozen, "s.txt"), "aus der Schattenkopie"); Write(Path.Combine(t6sys, "s.txt"), "live");
var t6sysDest = Path.Combine(root, "ziel-tb06sys"); Directory.CreateDirectory(t6sysDest);
using (var stop = new CancellationTokenSource())
    new BackupEngine(new BackupOptions { Destination = t6sysDest, Sources = [t6sys], Machine = "TB06S", MinFreeBytes = 0, Clock = () => clock, Snapshots = fake, SystemMetadata = true, OwnerSid = me })
        .Run(stop.Token, StopAtFinish(stop));
var t6sysStore = new BackupStore(t6sysDest, "TB06S");
var t6partial = t6sysStore.FindInProgress();
var t6r6 = new BackupEngine(new BackupOptions { Destination = t6sysDest, Sources = [t6sys], Machine = "TB06S", MinFreeBytes = 0, Clock = () => clock.AddHours(1) }).Run();
Check(t6partial != null && t6r6.Success && t6r6.Info!.Kind == "folders" && File.ReadAllText(Restore.InSnapshot(t6r6.Snapshot!, Path.Combine(t6sys, "s.txt"))) == "live"
      && Directory.GetFiles(t6r6.Snapshot!.Path, "*.tbbmeta*").Length == 0 && t6sysStore.FindInProgress() == null && t6sysStore.State.UsageBytes == t6sysStore.MeasureUsage(),
    "TB-06: Teilstand einer Systemsicherung wird für eine Ordnersicherung verworfen, nicht fortgesetzt");

// TB-07: Getrennte Dateien bleiben getrennt, vereinte werden eine – im Backup und nach dem Wiederherstellen.
var t7 = Path.Combine(root, "tb07"); var t7f = Path.Combine(mirror, t7[3..]); Directory.CreateDirectory(t7);
string F7(string n) => Path.Combine(t7f, n);
Write(F7("g1.dll"), "gemeinsamer Inhalt"); FileOps.CreateHardLink(F7("g2.dll"), F7("g1.dll"));
Write(F7("h1.dll"), "gleicher Inhalt"); File.Copy(F7("h1.dll"), F7("h2.dll")); File.SetLastWriteTimeUtc(F7("h2.dll"), File.GetLastWriteTimeUtc(F7("h1.dll")));
var t7Dest = Path.Combine(root, "ziel-tb07"); Directory.CreateDirectory(t7Dest);
BackupOptions T7(DateTime c) => new() { Destination = t7Dest, Sources = [t7], Machine = "TB07", MinFreeBytes = 0, Clock = () => c, Snapshots = fake, SystemMetadata = true, OwnerSid = me };
var t7r1 = new BackupEngine(T7(clock)).Run();
var g1time = File.GetLastWriteTimeUtc(F7("g1.dll"));
File.Delete(F7("g2.dll")); File.Copy(F7("g1.dll"), F7("g2.dll")); File.SetLastWriteTimeUtc(F7("g2.dll"), g1time);
File.Delete(F7("h2.dll")); FileOps.CreateHardLink(F7("h2.dll"), F7("h1.dll"));
var t7r2 = new BackupEngine(T7(clock.AddHours(1))).Run();
string In7(BackupResult r, string n) => Restore.InSnapshot(r.Snapshot!, Path.Combine(t7, n));
Check(t7r1.Success && Inode(In7(t7r1, "g1.dll")) == Inode(In7(t7r1, "g2.dll")) && Inode(In7(t7r1, "h1.dll")) != Inode(In7(t7r1, "h2.dll")), "TB-07: erstes Backup bildet die Gruppen der Quelle ab");
Check(t7r2.Success && Inode(In7(t7r2, "g1.dll")) != Inode(In7(t7r2, "g2.dll")) && File.ReadAllText(In7(t7r2, "g2.dll")) == "gemeinsamer Inhalt", "TB-07: getrennte Dateien bleiben im Backup getrennt");
Check(t7r2.Success && Inode(In7(t7r2, "h1.dll")) == Inode(In7(t7r2, "h2.dll")), "TB-07: zu einer Gruppe vereinte Dateien sind im Backup eine Datei");
var t7Back = Path.Combine(root, "zurueck-tb07");
var t7rr = new SystemRestore(t7r2.Snapshot!.Path, BackupStore.MapSource(t7), t7Back).Run();
Check(t7rr.ProblemCount == 0 && Inode(Path.Combine(t7Back, "g1.dll")) != Inode(Path.Combine(t7Back, "g2.dll")) && Inode(Path.Combine(t7Back, "h1.dll")) == Inode(Path.Combine(t7Back, "h2.dll")),
    "TB-07: nach dem Wiederherstellen getrennt bzw. vereint wie in der Quelle");

// TB-07 (Übernahme): Ein nicht lesbarer Ordner wird übernommen; eine inzwischen getrennte Datei in einem anderen Ordner
// darf die übernommene alte Datei nicht mitbenutzen.
var t7c = Path.Combine(root, "tb07c"); var t7cf = Path.Combine(mirror, t7c[3..]); Directory.CreateDirectory(t7c);
Write(Path.Combine(t7cf, "F1", "a.dll"), "eine Datei, zwei Namen"); Directory.CreateDirectory(Path.Combine(t7cf, "F2"));
FileOps.CreateHardLink(Path.Combine(t7cf, "F2", "b.dll"), Path.Combine(t7cf, "F1", "a.dll"));
var t7cDest = Path.Combine(root, "ziel-tb07c"); Directory.CreateDirectory(t7cDest);
BackupOptions T7c(DateTime c) => new() { Destination = t7cDest, Sources = [t7c], Machine = "TB07C", MinFreeBytes = 0, Clock = () => c, Snapshots = fake, SystemMetadata = true, OwnerSid = me };
var t7c1 = new BackupEngine(T7c(clock)).Run();
var t7ctime = File.GetLastWriteTimeUtc(Path.Combine(t7cf, "F1", "a.dll"));
File.Delete(Path.Combine(t7cf, "F2", "b.dll")); File.Copy(Path.Combine(t7cf, "F1", "a.dll"), Path.Combine(t7cf, "F2", "b.dll")); File.SetLastWriteTimeUtc(Path.Combine(t7cf, "F2", "b.dll"), t7ctime);
Deny(Path.Combine(t7cf, "F1"), FileSystemRights.ListDirectory);
var t7c2 = new BackupEngine(T7c(clock.AddHours(1))).Run();
Deny(Path.Combine(t7cf, "F1"), FileSystemRights.ListDirectory, remove: true);
string In7c(BackupResult r, params string[] p) => Restore.InSnapshot(r.Snapshot!, Path.Combine([t7c, .. p]));
Check(t7c1.Success && t7c2.Success && Inode(In7c(t7c1, "F1", "a.dll")) == Inode(In7c(t7c1, "F2", "b.dll")) && File.Exists(In7c(t7c2, "F1", "a.dll"))
      && t7c2.Info!.Carried.Count == 1 && Inode(In7c(t7c2, "F1", "a.dll")) != Inode(In7c(t7c2, "F2", "b.dll")),
    "TB-07: übernommener Ordner und inzwischen getrennte Datei bleiben im Backup getrennt");

// TB-08: Gleiche Datei-IDs auf verschiedenen Laufwerken werden nicht zusammengelegt.
if (Disks.FreeLetters().LastOrDefault() is var t8letter && t8letter == default) Note("TB-08: kein freier Laufwerksbuchstabe – übersprungen");
else
{
    var t8 = Path.Combine(root, "tb08"); Directory.CreateDirectory(t8);
    var t8f = Path.Combine(mirror, t8[3..]);
    Write(Path.Combine(t8f, "a.dll"), "Datei mit zwei Namen"); FileOps.CreateHardLink(Path.Combine(t8f, "a2.dll"), Path.Combine(t8f, "a.dll"));
    // Zweites Laufwerk in der Attrappe: dieselben Datei-IDs (Hardlinks auf dieselbe Datei) unter einem anderen Buchstaben
    var t8other = $@"{t8letter}:\tb08-{Guid.NewGuid().ToString("N")[..6]}";
    var t8otherFrozen = Path.Combine(mirror, t8other[3..]); Directory.CreateDirectory(t8otherFrozen);
    FileOps.CreateHardLink(Path.Combine(t8otherFrozen, "a.dll"), Path.Combine(t8f, "a.dll"));
    FileOps.CreateHardLink(Path.Combine(t8otherFrozen, "a2.dll"), Path.Combine(t8f, "a.dll"));
    var t8Dest = Path.Combine(root, "ziel-tb08"); Directory.CreateDirectory(t8Dest);
    var t8r = new BackupEngine(new BackupOptions { Destination = t8Dest, Sources = [t8, t8other], Machine = "TB08", MinFreeBytes = 0, Clock = () => clock, Snapshots = fake, SystemMetadata = true, OwnerSid = me }).Run();
    string In8(string source, string n) => Restore.InSnapshot(t8r.Snapshot!, Path.Combine(source, n));
    Check(t8r.Success && Inode(In8(t8, "a.dll")) == Inode(In8(t8, "a2.dll")) && Inode(In8(t8other, "a.dll")) == Inode(In8(t8other, "a2.dll"))
          && Inode(In8(t8, "a.dll")) != Inode(In8(t8other, "a.dll")), $"TB-08: Hardlink-Gruppen je Laufwerk, nicht über Laufwerke hinweg ({t8r.Error})");
}

// TB-09: Eine Systemsicherung ohne Windows gibt es nicht.
Check(SystemRunner.SourceProblem([@"D:\Daten"], [], @"C:\") != null, "TB-09: ohne das Windows-Laufwerk keine Systemsicherung");
Check(SystemRunner.SourceProblem([@"C:\", @"D:\Daten"], [], @"C:\") == null, "TB-09: mit dem ganzen Windows-Laufwerk in Ordnung");
Check(SystemRunner.SourceProblem([@"C:\"], [@"C:\Windows\System32"], @"C:\") != null && SystemRunner.SourceProblem([@"C:\"], [@"C:\Windows"], @"C:\") != null
      && SystemRunner.SourceProblem([@"C:\"], ["*.exe"], @"C:\") != null && SystemRunner.SourceProblem([@"C:\"], [@"C:\Windows\Temp", "*.iso"], @"C:\") == null,
    "TB-09: Ausschluss wichtiger Systempfade wird erkannt, harmlose Ausschlüsse nicht");
var t9dir = Path.Combine(root, "tb09-dienst"); Directory.CreateDirectory(SystemRunner.EngineDir(t9dir));
var t9dest = Path.Combine(root, "ziel-tb09"); Directory.CreateDirectory(t9dest);
var t9created = fake.Created;
new Settings { SystemBackup = true, OwnerSid = me, Sources = [Path.Combine(root, "quelle")], Destination = t9dest, StoragePath = Path.Combine(t9dir, "settings.json") }.Save();
Json.Write(SystemRunner.RequestPath(t9dir), new RunRequest { RunId = "abc123", Requested = DateTime.Now });
var t9early = false;
var t9r = SystemRunner.Run(t9dir, fake, beforeBackup: () => t9early = Json.Read<EngineStatus>(SystemRunner.StatusPath(t9dir)) is { RunId: "abc123", Running: true });
var t9status = Json.Read<EngineStatus>(SystemRunner.StatusPath(t9dir));
Check(!t9r.Success && t9r.Error?.Contains("Windows-Laufwerk") == true && fake.Created == t9created && !Directory.Exists(Path.Combine(t9dest, BackupStore.DbName)), $"TB-09: der Dienst verweigert eine Systemsicherung ohne Windows-Laufwerk ({t9r.Error})");
Check(t9status is { RunId: "abc123", Running: false, ProcessId: > 0, Result: not null } && !File.Exists(SystemRunner.RequestPath(t9dir)),
    "TB-14: der Dienst meldet den Lauf unter der angeforderten Kennung, mit Prozess und Abschluss");
Check(t9early, "TB-14: der Lauf ist gemeldet, bevor die Vorarbeiten (WinRE, alte Schattenkopien) beginnen");

// TB-10: Ablagen werden auch tief und unter „Users“ gefunden; eine unvollständige Suche sagt nicht „keine Backups“.
var t10 = Path.Combine(root, "tb10");
string L(int n) => Path.Combine(t10, "Laufwerk" + n);
var dep3 = Path.Combine(L(1), "A", "B", "C"); var dep4 = Path.Combine(L(2), "A", "B", "C", "D"); var du = Path.Combine(L(3), "Users", "Max", "Backups");
foreach (var d in new[] { dep3, dep4, du }) Directory.CreateDirectory(Path.Combine(d, BackupStore.DbName));
Check(RescueMedia.HoldsBackups(L(1)) && RescueMedia.Findable(dep3, L(1)), "TB-10: Ablage drei Ebenen tief gefunden");
var scan4 = RescueMedia.Scan(L(2), RescueMedia.SearchDepth);
Check(scan4.Stores.Count == 0 && !scan4.Complete && !RescueMedia.Findable(dep4, L(2)), "TB-10: vier Ebenen tief: nicht gefunden, und die Suche meldet sich als unvollständig");
Check(RescueMedia.Register(dep4, L(2)) && RescueMedia.HoldsBackups(L(2)) && RescueMedia.Findable(dep4, L(2)), "TB-10: eine registrierte Ablage wird in jeder Tiefe gefunden");
var t10empty = Path.Combine(t10, "leer"); Write(Path.Combine(t10empty, "Users", "Max", "AppData", "Local", "x", BackupStore.DbName, "kein.txt"), "unter AppData wird nicht gesucht");
Check(RescueMedia.HoldsBackups(L(3)) && !RescueMedia.HoldsBackups(t10empty),
    "TB-10: Ablage unter Users gefunden, unter AppData wird nicht gesucht");
Check(RescueMedia.Scan(t10empty, RescueMedia.StickDepth, thorough: true).Stores.Count == 1, "TB-10: die gründliche Suche (vor dem Löschen) findet auch Ablagen unter AppData");
VolumeInfo Vol(string mount) => new("v", [mount + "\\"], "Stick", "NTFS", 8_000_000_000, [99]);
var stick = sysDisk with { Number = 99, BusType = 7, DataPartitions = 1, Size = 8_000_000_000, Serial = "S", LayoutId = "MBR:1" };
Check(RescueMedia.Unsuitable(stick with { Volumes = [Vol(L(2))] }) != null && RescueMedia.Unsuitable(stick with { Volumes = [Vol(L(3))] }) != null,
    "TB-10: Datenträger mit (auch tief liegenden) Backups ist als Rettungsstick ausgeschlossen");
Check(RescueMedia.Unsuitable(stick with { Volumes = [Vol(t10empty)] }) != null, "TB-10: Stick mit einer Ablage unter AppData ist ausgeschlossen");
Check(RescueMedia.Unsuitable(stick with { Volumes = [], DataPartitions = -1 }) != null, "TB-11: Stick mit nicht lesbarer Partitionstabelle ist ausgeschlossen");
// Registrierung folgt keiner Verknüpfung (der Dienst schreibt mit Systemrechten in die Wurzel eines Laufwerks).
var t10r = Path.Combine(t10, "Laufwerk4"); var t10rStore = Path.Combine(t10r, "A", "B", "C", "D"); Directory.CreateDirectory(t10rStore);
var t10rOther = Path.Combine(t10, "fremd.txt"); File.WriteAllText(t10rOther, "fremde Datei");
FileOps.CreateHardLink(Path.Combine(t10r, RescueMedia.RegistryFile), t10rOther);
Check(!RescueMedia.Register(t10rStore, t10r) && File.ReadAllText(t10rOther) == "fremde Datei", "TB-10: eine Registrierungsdatei mit weiterem Namen wird weder gelesen noch beschrieben");
File.Delete(Path.Combine(t10r, RescueMedia.RegistryFile));
var t10link = false;
try { File.CreateSymbolicLink(Path.Combine(t10r, RescueMedia.RegistryFile), t10rOther); t10link = true; }
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Note("TB-10: Symlinks ohne Entwicklermodus nicht möglich – Prüfung übersprungen"); }
if (t10link)
{
    Check(!RescueMedia.Register(t10rStore, t10r) && File.ReadAllText(t10rOther) == "fremde Datei", "TB-10: eine Registrierungsdatei, die ein Symlink ist, bleibt unberührt");
    File.Delete(Path.Combine(t10r, RescueMedia.RegistryFile));
}
Check(!RescueMedia.Register(t10rStore, t10r, driveRootOnly: true), "TB-10: der Dienst registriert nur in der Wurzel eines Laufwerksbuchstabens");
var t10rStore2 = Path.Combine(t10r, "X", "Y", "Z", "W"); Directory.CreateDirectory(t10rStore2);
Directory.CreateDirectory(Path.Combine(t10rStore, BackupStore.DbName)); Directory.CreateDirectory(Path.Combine(t10rStore2, BackupStore.DbName));
Check(RescueMedia.Register(t10rStore, t10r) && RescueMedia.Register(t10rStore2, t10r) && RescueMedia.Register(t10rStore, t10r)
      && RescueMedia.Scan(t10r, 0).Stores.Count == 2 && (File.GetAttributes(Path.Combine(t10r, RescueMedia.RegistryFile)) & FileAttributes.Hidden) != 0
      && !Directory.EnumerateFiles(t10r, "*.tmp-*").Any(),
    "TB-10: mehrere Ablagen registriert, versteckt, ohne Doppel und ohne Reste");
// Prüfung Build 30: dieselben Regeln wie die schnelle Suche (Systemordner, AppData); Ordnernamen mit „..“ sind erlaubt.
var t10s = Path.Combine(t10, "Laufwerk5"); var t10sStore = Path.Combine(t10s, "Sys"); Directory.CreateDirectory(Path.Combine(t10sStore, BackupStore.DbName));
File.SetAttributes(t10sStore, FileAttributes.Directory | FileAttributes.System);
var t10dots = Path.Combine(t10s, "a..b", "B", "C", "D"); Directory.CreateDirectory(Path.Combine(t10dots, BackupStore.DbName));
Check(!RescueMedia.Findable(t10sStore, t10s) && !RescueMedia.Findable(Path.Combine(t10sStore, "neu"), t10s)
      && !RescueMedia.Findable(Path.Combine(t10s, "Users", "Max", "AppData", "B"), t10s) && RescueMedia.Findable(Path.Combine(t10s, "frei"), t10s),
    "TB-10: eine Ablage in einem Systemordner oder unter AppData gilt als nicht von selbst auffindbar");
Check(RescueMedia.Register(t10sStore, t10s) && RescueMedia.Register(t10dots, t10s) && RescueMedia.Findable(t10sStore, t10s) && RescueMedia.Findable(t10dots, t10s),
    "TB-10: Ablagen im Systemordner und unter „a..b“ werden registriert und gefunden");
File.SetAttributes(t10sStore, FileAttributes.Directory);

// TB-11: Datenträger werden eindeutig wiedererkannt.
var t11a = T3Disk(3, "SN-A");
Check(t11a.Identity != (t11a with { Serial = "SN-B" }).Identity && t11a.IdentityKey == (t11a with { Number = 4 }).IdentityKey && t11a.IdentityKey != (t11a with { LayoutId = "GPT:x" }).IdentityKey,
    "TB-11: Erkennung umfasst Seriennummer und Kennung der Partitionstabelle");
Check(!Disks.Ambiguous(T3Disk(7, "", 0), [T3Disk(7, "", 0), T3Disk(8, "", 0)]) && Disks.Ambiguous(T3Disk(7, "", 1), [T3Disk(7, "", 1), T3Disk(8, "", 1)]),
    "TB-11: baugleiche leere Datenträger sind unkritisch, baugleiche mit Daten nicht eindeutig");
Check(sysDisk.LayoutId.StartsWith("GPT:") || sysDisk.LayoutId.StartsWith("MBR:"), "TB-11: Kennung der Partitionstabelle der Windows-Platte gelesen: " + sysDisk.LayoutId);
var t11gone = Path.Combine(root, "tb11-gewechselt");
Check(new BackupStore(t11gone, "X").LockExisting() == null && !Directory.Exists(t11gone), "TB-11: Löschen auf einem gewechselten Laufwerk legt dort nichts an");

// TB-12: Knappes Limit mit gut komprimierbarer Datei: es zählt die komprimierte Größe, nicht die Vormerkung.
var t12 = Path.Combine(root, "tb12");
var zipBytes = new byte[8 << 20]; new Random(12).NextBytes(zipBytes);
var txtBytes = System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("TimeBackupBox ", (40 << 20) / 14 + 1)))[..(40 << 20)];
void T12Source(string dir, string txt, string zip) { Directory.CreateDirectory(dir); File.WriteAllBytes(Path.Combine(dir, txt), txtBytes); File.WriteAllBytes(Path.Combine(dir, zip), zipBytes); }
T12Source(Path.Combine(t12, "AB"), "A.txt", "B.zip"); T12Source(Path.Combine(t12, "BA"), "B.txt", "A.zip");
const long limit12 = 42L << 20;
BackupResult T12(string dir, string tag, int par, long limit, Compression comp, DateTime? at = null)
{
    var d = Path.Combine(root, "ziel-tb12-" + tag); Directory.CreateDirectory(d);
    return new BackupEngine(new BackupOptions { Destination = d, Sources = [Path.Combine(t12, dir)], Machine = "TB12", MinFreeBytes = 0, Clock = () => at ?? clock, Parallelism = par, Compression = comp, LimitBytes = limit }).Run();
}
BackupStore T12Store(string tag) => new(Path.Combine(root, "ziel-tb12-" + tag), "TB12");
foreach (var (dir, par) in new[] { ("AB", 1), ("AB", 4), ("BA", 1), ("BA", 4) })
{
    var r = T12(dir, $"{dir}{par}", par, limit12, Compression.Strong);
    var st12 = T12Store($"{dir}{par}");
    Check(r.Success && st12.State.UsageBytes <= limit12 && st12.State.UsageBytes == st12.MeasureUsage(),
        $"TB-12: Limit 42 MiB, 40 MiB Text und 8 MiB Archiv ({dir}, {par} Thread(s)): passt dank Komprimierung ({r.Error}, {st12.State.UsageBytes:N0} Byte)");
}
File.AppendAllText(Path.Combine(t12, "AB", "A.txt"), "geändert");
var t12again = T12("AB", "AB4", 4, limit12, Compression.Strong, clock.AddHours(1));
Check(t12again.Success && T12Store("AB4").List().Count == 2 && t12again.Thinned.Count == 0, "TB-12: zweiter Lauf löscht kein altes Backup nur wegen der kurzzeitigen Vormerkung");
Check(T12("AB", "ohne", 4, 0, Compression.Strong).Success, "TB-12: Kontrolllauf ohne Limit");
var t12off = T12("AB", "aus", 4, limit12, Compression.Off);
Check(!t12off.Success && t12off.OutOfSpace && T12Store("aus").List().Count == 0, $"TB-12: ohne Komprimierung passen 48 MiB nicht in 42 MiB ({t12off.Error})");

// TB-13: Mehrere Treffer gleichen Namens ersetzen sich beim Zurückspielen nicht gegenseitig.
var t13 = Path.Combine(root, "tb13");
Write(Path.Combine(t13, "backup", "A", "Bericht.txt"), "Bericht aus A"); Write(Path.Combine(t13, "backup", "B", "Bericht.txt"), "Bericht aus B");
var t13To = Path.Combine(t13, "leer"); Directory.CreateDirectory(t13To);
var t13Targets = Restore.DistinctTargets([(Path.Combine(t13To, "Bericht.txt"), false), (Path.Combine(t13To, "Bericht.txt"), false)]);
var t13Done = new[] { Restore.Run(Path.Combine(t13, "backup", "A", "Bericht.txt"), t13Targets[0], Conflict.KeepBoth), Restore.Run(Path.Combine(t13, "backup", "B", "Bericht.txt"), t13Targets[1], Conflict.KeepBoth) };
Check(t13Targets[0] != t13Targets[1] && t13Done.All(p => p != null) && File.ReadAllText(t13Done[0]!) == "Bericht aus A" && File.ReadAllText(t13Done[1]!) == "Bericht aus B"
      && Directory.GetFiles(t13To).Length == 2, $"TB-13: zwei Treffer gleichen Namens landen beide im Ziel ({string.Join(", ", t13Done.Select(p => Path.GetFileName(p)))})");
var t13Late = Restore.Run(Path.Combine(t13, "backup", "B", "Bericht.txt"), t13Targets[0], Conflict.KeepBoth);
Check(t13Late != null && t13Late != t13Targets[0] && File.ReadAllText(t13Targets[0]) == "Bericht aus A", "TB-13: ein inzwischen belegtes Ziel wird ohne Rückfrage nicht ersetzt");

// TB-14: Die Oberfläche verfolgt nur den angeforderten Lauf und erkennt einen abgebrochenen.
var t14now = new DateTime(2026, 11, 23, 12, 0, 0);
var t14req = t14now.AddSeconds(-10);
EngineStatus St(string id, bool running, DateTime updated) => new() { RunId = id, Running = running, Updated = updated, ProcessId = 4242 };
Check(SystemRunner.Judge(St("alt", false, t14now.AddSeconds(-5)), "neu", t14req, t14now, _ => true) == RunState.Waiting
      && SystemRunner.Judge(St("alt", false, t14now.AddSeconds(-5)), "neu", t14now.AddMinutes(-2), t14now, _ => true) == RunState.NoResponse,
    "TB-14: ein kurz zuvor beendeter alter Lauf gilt nicht als der angeforderte");
Check(SystemRunner.Judge(St("neu", true, t14now.AddMinutes(-10)), "neu", t14req, t14now, _ => false) == RunState.Lost, "TB-14: abrupt beendeter Lauf (kein Lebenszeichen, Prozess fort) wird erkannt");
Check(SystemRunner.Judge(St("neu", true, t14now.AddMinutes(-10)), "neu", t14req, t14now, _ => true) == RunState.Running, "TB-14: langsamer Lauf, dessen Prozess noch arbeitet, gilt nicht als beendet");
Check(SystemRunner.Judge(St("neu", true, t14now.AddSeconds(-3)), "neu", t14req, t14now, _ => false) == RunState.Running
      && SystemRunner.Judge(St("neu", false, t14now), "neu", t14req, t14now, _ => false) == RunState.Finished, "TB-14: laufender und fertiger Lauf");

// TB-15: Hardlinks zählen beim Platz einmal – in der Schätzung und beim Fortsetzen.
var t15 = Path.Combine(root, "tb15"); var t15f = Path.Combine(mirror, t15[3..]); Directory.CreateDirectory(t15); Directory.CreateDirectory(t15f);
var mib = new byte[1 << 20]; new Random(15).NextBytes(mib);
File.WriteAllBytes(Path.Combine(t15f, "eins.bin"), mib); FileOps.CreateHardLink(Path.Combine(t15f, "zwei.bin"), Path.Combine(t15f, "eins.bin"));
BackupOptions T15(string d, long limit, DateTime c) => new() { Destination = d, Sources = [t15], Machine = "TB15", MinFreeBytes = 0, Clock = () => c, Snapshots = fake,
    SystemMetadata = true, OwnerSid = me, LimitBytes = limit, Compression = Compression.Off };
var t15Dest = Path.Combine(root, "ziel-tb15"); Directory.CreateDirectory(t15Dest);
var t15r = new BackupEngine(T15(t15Dest, 3L << 19, clock)).Run();
var t15Store = new BackupStore(t15Dest, "TB15");
Check(t15r.Success && t15Store.State.UsageBytes == t15Store.MeasureUsage(), $"TB-15: 1 MiB unter zwei Namen passt in 1,5 MiB – die Schätzung zählt den Inhalt einmal ({t15r.Error})");
var t15Dest2 = Path.Combine(root, "ziel-tb15b"); Directory.CreateDirectory(t15Dest2);
using (var stop = new CancellationTokenSource()) new BackupEngine(T15(t15Dest2, 4L << 20, clock)).Run(stop.Token, StopAtFinish(stop));
var t15r2 = new BackupEngine(T15(t15Dest2, 4L << 20, clock.AddHours(1))).Run();
var t15Store2 = new BackupStore(t15Dest2, "TB15");
// Wo Windows die Namen einer Datei nicht nennt (FindFirstFileNameW, etwa in virtualisierten Ordnern), bleibt offen, ob die
// Gruppe nur im Teilstand liegt: dann muss die Zahl als unsicher gelten und beim nächsten Lauf neu gezählt werden.
var t15names = FileOps.LinkNames(Path.Combine(t15f, "eins.bin"));
if (t15names == null) Note("TB-15: Windows nennt hier die Namen einer Datei nicht – geprüft wird das Neuzählen");
Check(t15r2.Success && (t15names == null
        ? t15Store2.UsageNeedsRecount()
        : t15r2.Info!.BytesStored == 1 << 20 && !t15Store2.UsageNeedsRecount() && t15Store2.State.UsageBytes == t15Store2.MeasureUsage()),
    $"TB-15: Gruppe nur im Teilstand: einmal verbucht ({t15r2.Info?.BytesStored:N0} Byte, {t15Store2.State.UsageBytes:N0} / {t15Store2.MeasureUsage():N0})");
t15Store2.Recount();
Check(t15Store2.State.UsageBytes == t15Store2.MeasureUsage() && !t15Store2.UsageNeedsRecount(), "TB-15: nach dem Neuzählen stimmt die Buchführung");
Check(t15names == null || t15names.Count == 2 && t15names.All(n => n.EndsWith(@"\eins.bin", StringComparison.OrdinalIgnoreCase) || n.EndsWith(@"\zwei.bin", StringComparison.OrdinalIgnoreCase)),
    $"TB-15: alle Namen einer Datei gelesen ({string.Join(" | ", t15names ?? [])})");

// TB-15 (Übernahme beim Fortsetzen): Was der abgebrochene Lauf frisch kopiert hat, bleibt bei der Übernahme liegen – die
// Platzbilanz muss es kennen oder neu zählen.
var t15c = Path.Combine(root, "tb15c"); var t15cSrc = Path.Combine(t15c, "USB"); Write(Path.Combine(t15cSrc, "alt.txt"), "alt");
var t15cHome = Path.Combine(t15c, "Daheim"); Write(Path.Combine(t15cHome, "da.txt"), "immer verbunden");
var t15cDest = Path.Combine(root, "ziel-tb15c"); Directory.CreateDirectory(t15cDest);
BackupOptions T15c(DateTime c) => new() { Destination = t15cDest, Sources = [t15cSrc, t15cHome], Machine = "TB15C", MinFreeBytes = 0, Clock = () => c, Compression = Compression.Off };
new BackupEngine(T15c(clock)).Run();
File.WriteAllBytes(Path.Combine(t15cSrc, "neu.bin"), mib);
using (var stop = new CancellationTokenSource()) new BackupEngine(T15c(clock.AddHours(1))).Run(stop.Token, StopAtFinish(stop));
new BackupStore(t15cDest, "TB15C").Recount(); // Ausgangslage: die Buchführung ist bekannt und stimmt
Directory.Move(t15cSrc, t15cSrc + "-abgezogen");
var t15c3 = new BackupEngine(T15c(clock.AddHours(2))).Run();
Directory.Move(t15cSrc + "-abgezogen", t15cSrc);
var t15cStore = new BackupStore(t15cDest, "TB15C");
Check(t15c3.Success && t15c3.Info!.Carried.Count == 1 && File.Exists(Restore.InSnapshot(t15c3.Snapshot!, Path.Combine(t15cSrc, "neu.bin")))
      && (t15cStore.UsageNeedsRecount() || t15cStore.State.UsageBytes == t15cStore.MeasureUsage()),
    $"TB-15: übernommene Quelle beim Fortsetzen: frisch Kopiertes ist gezählt oder wird neu gezählt ({t15cStore.State.UsageBytes:N0} / {t15cStore.MeasureUsage():N0})");

// VM-Test Build 26: Vor der Schattenkopie wird die Registry weggeschrieben (sonst fehlte ein kurz davor installiertes
// Programm in der Registry der Sicherung). Ohne Adminrechte geht das mindestens für den eigenen Hive.
var (regFlushed, regFailed) = RegistryHives.Flush();
Check(regFlushed > 0 && !regFailed.Contains(meSid.Value, StringComparer.OrdinalIgnoreCase),
    $"Registry: geladene Hives werden auf die Platte geschrieben ({regFlushed}, nicht: {string.Join(", ", regFailed)})");
// VM-Test Build 28: die Wiederherstellung schreibt vor „Fertig“ alles auf den Datenträger (Erfolg braucht Adminrechte).
var flushOwn = FileOps.FlushVolume(root);
Check(!FileOps.FlushVolume(@"\\server\share\x"), $"Volume wegschreiben: Netzwerkpfad abgelehnt, lokales Volume ohne Ausnahme ({flushOwn})");
var hiveFiles = RegistryHives.Files();
Check(hiveFiles.Contains(Path.Combine(Environment.SystemDirectory, "config", "SOFTWARE"), StringComparer.OrdinalIgnoreCase),
    $"Registry: die Dateien der geladenen Hives sind bekannt ({hiveFiles.Count})");
// Windows schreibt Hives und ihre Logs, ohne Größe oder Zeit anzupassen: Sie werden immer mit dem Inhalt verglichen.
var hv = Path.Combine(root, "hives"); var hvDest = Path.Combine(root, "ziel-hives"); Directory.CreateDirectory(hvDest);
Write(Path.Combine(hv, "HIVE"), "Hive-Inhalt 1"); Write(Path.Combine(hv, "HIVE.LOG1"), "Log-Stand 111");
Write(Path.Combine(hv, "TxR", "x.TxR.blf"), "TxR-Stand 1"); Write(Path.Combine(hv, "anders.txt"), "gewöhnlich 1");
BackupOptions Hv(DateTime c) => new() { Destination = hvDest, Sources = [hv], Machine = "HIVES", MinFreeBytes = 0, Clock = () => c, AlwaysCompare = [Path.Combine(hv, "HIVE")] };
var hv1 = new BackupEngine(Hv(clock)).Run();
foreach (var (hvRel, hvText) in new[] { ("HIVE.LOG1", "Log-Stand 222"), (@"TxR\x.TxR.blf", "TxR-Stand 2"), ("anders.txt", "gewöhnlich 2") })
{
    var hvPath = Path.Combine(hv, hvRel); var hvTime = File.GetLastWriteTimeUtc(hvPath);
    File.WriteAllText(hvPath, hvText); File.SetLastWriteTimeUtc(hvPath, hvTime); // wie Windows: gleiche Größe, gleiche Zeit
}
var hv2 = new BackupEngine(Hv(clock.AddHours(1))).Run();
string InHv(BackupResult r, string rel) => Restore.InSnapshot(r.Snapshot!, Path.Combine(hv, rel));
Check(hv1.Success && hv2.Success && File.ReadAllText(InHv(hv2, "HIVE.LOG1")) == "Log-Stand 222" && File.ReadAllText(InHv(hv2, @"TxR\x.TxR.blf")) == "TxR-Stand 2"
      && Inode(InHv(hv2, "HIVE")) == Inode(InHv(hv1, "HIVE")) && File.ReadAllText(InHv(hv1, "HIVE.LOG1")) == "Log-Stand 111"
      && File.ReadAllText(InHv(hv2, "anders.txt")) == "gewöhnlich 1",
    "Registry: Logs mit gleicher Größe und Zeit, aber neuem Inhalt werden neu gesichert; der unveränderte Hive bleibt verlinkt");
// Prüfung Build 30: auch Hives, die gerade nicht geladen sind (abgemeldete Benutzer, App-Hives, COMPONENTS), erkennt die
// Sicherung – an ihrem .LOG1/.LOG2 im selben Ordner – und verlinkt sie nie ungeprüft.
var hu = Path.Combine(root, "hives-ungeladen"); var huDest = Path.Combine(root, "ziel-hives-ungeladen"); Directory.CreateDirectory(huDest);
Write(Path.Combine(hu, "APP.DAT"), "App-Hive 1"); Write(Path.Combine(hu, "APP.DAT.LOG2"), "Log 1");
Write(Path.Combine(hu, "x.regtrans-ms"), "Trans 1"); Write(Path.Combine(hu, "normal.dat"), "normal 1");
BackupOptions Hu(DateTime c) => new() { Destination = huDest, Sources = [hu], Machine = "HIVES2", MinFreeBytes = 0, Clock = () => c, AlwaysCompare = [] };
var hu1 = new BackupEngine(Hu(clock)).Run();
foreach (var (huRel, huText) in new[] { ("APP.DAT", "App-Hive 2"), ("APP.DAT.LOG2", "Log 2"), ("x.regtrans-ms", "Trans 2"), ("normal.dat", "normal 2") })
{
    var huPath = Path.Combine(hu, huRel); var huTime = File.GetLastWriteTimeUtc(huPath);
    File.WriteAllText(huPath, huText); File.SetLastWriteTimeUtc(huPath, huTime);
}
var hu2 = new BackupEngine(Hu(clock.AddHours(1))).Run();
string InHu(string rel) => File.ReadAllText(Restore.InSnapshot(hu2.Snapshot!, Path.Combine(hu, rel)));
Check(hu1.Success && hu2.Success && InHu("APP.DAT") == "App-Hive 2" && InHu("APP.DAT.LOG2") == "Log 2" && InHu("x.regtrans-ms") == "Trans 2" && InHu("normal.dat") == "normal 1",
    "Registry: ein nicht geladener Hive (erkannt an seinem Log) und Transaktionsprotokolle werden immer mit dem Inhalt verglichen");

// VM-Test Build 30: NTFS trägt Größe und Zeit einer geöffneten Datei erst beim Schließen in die Ordnerauflistung ein
// (Datenbanken, Outlook-Dateien, virtuelle Platten). Die Sicherung fragt die Datei selbst.
var op = Path.Combine(root, "offen"); var opDest = Path.Combine(root, "ziel-offen"); Directory.CreateDirectory(opDest);
var opFile = Path.Combine(op, "db.bin"); Write(opFile, "Stand A");
File.SetLastWriteTimeUtc(opFile, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
BackupOptions Op(DateTime c) => new() { Destination = opDest, Sources = [op], Machine = "OFFEN", MinFreeBytes = 0, Clock = () => c };
var op1 = new BackupEngine(Op(clock)).Run();
BackupResult op2; DateTime opListed, opReal;
using (var opHandle = new FileStream(opFile, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
{
    opHandle.Write("Stand B"u8); opHandle.Flush(); // an Windows übergeben; FlushFileBuffers trüge die Auflistung schon nach
    opListed = new DirectoryInfo(op).GetFiles("db.bin")[0].LastWriteTimeUtc; opReal = File.GetLastWriteTimeUtc(opFile);
    op2 = new BackupEngine(Op(clock.AddHours(1))).Run();
}
if (opListed == opReal) Note("Geöffnete Datei: die Ordnerauflistung war hier schon aktuell – die Prüfung zeigt den Fehler nicht");
Check(op1.Success && op2.Success && File.ReadAllText(Restore.InSnapshot(op2.Snapshot!, opFile)) == "Stand B",
    $"Geöffnete, geänderte Datei mit veralteter Ordnerauflistung wird neu gesichert (Auflistung {opListed:u}, Datei {opReal:u})");

// TB-16: Gründlicher Vergleich; alternative Datenströme auch beim Lesen geöffneter Dateien.
var t16 = Path.Combine(root, "tb16"); var t16Dest = Path.Combine(root, "ziel-tb16"); Directory.CreateDirectory(t16Dest);
var t16x = Path.Combine(t16, "x.txt"); Write(t16x, "ALT");
var c16 = clock;
var compare16 = false;
BackupOptions T16() => new() { Destination = t16Dest, Sources = [t16], Machine = "TB16", MinFreeBytes = 0, Clock = () => c16, CompareContent = compare16 };
new BackupEngine(T16()).Run();
var t16time = File.GetLastWriteTimeUtc(t16x);
File.WriteAllText(t16x, "NEU"); File.SetLastWriteTimeUtc(t16x, t16time);
c16 = c16.AddHours(1);
var t16quick = new BackupEngine(T16()).Run();
Note($"TB-16: Schnellvergleich (Größe und Zeit) übernimmt „{File.ReadAllText(Restore.InSnapshot(t16quick.Snapshot!, t16x))}“ – die dokumentierte Grenze");
compare16 = true; c16 = c16.AddHours(1);
var t16full = new BackupEngine(T16()).Run();
Check(t16full.Success && File.ReadAllText(Restore.InSnapshot(t16full.Snapshot!, t16x)) == "NEU", "TB-16: gründlicher Vergleich findet geänderten Inhalt bei gleicher Größe und Zeit");
var t16y = Path.Combine(t16, "y.txt"); Write(t16y, "Hauptinhalt"); File.WriteAllText(t16y + ":Zusatz", "alternativer Datenstrom");
c16 = c16.AddHours(1);
BackupResult t16ads;
using (new FileStream(t16y, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)) t16ads = new BackupEngine(T16()).Run();
var t16yb = Restore.InSnapshot(t16ads.Snapshot!, t16y);
Check(t16ads.Success && File.ReadAllText(t16yb) == "Hauptinhalt" && FileOps.StreamNames(t16yb).Any(n => n.StartsWith(":Zusatz:")) && File.ReadAllText(t16yb + ":Zusatz") == "alternativer Datenstrom",
    $"TB-16: auch beim Lesen einer geöffneten Datei kommt der alternative Datenstrom mit ({string.Join(",", FileOps.StreamNames(t16yb))})");

// TB-17: Überspringen und Stopp rechnen vom Termin aus.
var t17 = new Settings { Frequency = Frequency.Hourly, Destination = @"E:\", LastSuccess = new DateTime(2026, 11, 23, 10, 0, 0) };
t17.SkipNext(new DateTime(2026, 11, 23, 10, 5, 0));
Check(t17.SkipUntil == new DateTime(2026, 11, 23, 12, 0, 0) && t17.NextBackup(new DateTime(2026, 11, 23, 10, 5, 0)) == new DateTime(2026, 11, 23, 12, 0, 0),
    $"TB-17: Überspringen lässt den 11-Uhr-Termin aus, nächstes Backup um 12 Uhr ({t17.SkipUntil:t})");
var t17b = new Settings { Frequency = Frequency.Hourly, Destination = @"E:\", LastSuccess = new DateTime(2026, 11, 23, 9, 0, 0) };
t17b.StoppedByUser(new DateTime(2026, 11, 23, 10, 30, 0));
Check(t17b.SkipAfterStop && t17b.NextBackup(new DateTime(2026, 11, 23, 10, 31, 0)) == new DateTime(2026, 11, 23, 11, 0, 0), "TB-17: nach einem Stopp Pause bis zum nächsten regulären Termin");
var t17c = new Settings { Frequency = Frequency.Manual, Destination = @"E:\" };
t17c.StoppedByUser(DateTime.Now);
Check(t17c.SkipUntil == null, "TB-17: bei „Manuell“ plant ein Stopp nichts");

// TB-19: Entwickler-Instanz und Schattenkopien.
Check(!Paths.SystemAllowed(true, null) && Paths.SystemAllowed(true, "1") && Paths.SystemAllowed(false, null), "TB-19: die Entwickler-Instanz fasst die installierte Systemsicherung nicht an (außer ausdrücklich)");
var t19reg = Path.Combine(root, "tb19-schattenkopien.json");
Json.Write(t19reg, new List<string> { "{00000000-tbb-test}" });
new VssSnapshotProvider(t19reg) { Remover = _ => throw new IOException("vorübergehend nicht erreichbar") }.CleanupLeftovers();
var t19after1 = Json.Read<List<string>>(t19reg) ?? [];
new VssSnapshotProvider(t19reg) { Remover = _ => true }.CleanupLeftovers();
var t19after2 = Json.Read<List<string>>(t19reg) ?? [];
Check(t19after1.Count == 1 && t19after2.Count == 0, "TB-19: eine nicht entfernte Schattenkopie bleibt vermerkt, bis das Entfernen gelingt");

BackupStore.DeleteTree(root); // Backup-Dateien sind schreibgeschützt
Console.WriteLine(failures == 0 ? $"Alle {count} Prüfungen bestanden" : $"{failures} von {count} Prüfungen fehlgeschlagen");
return failures == 0 ? 0 : 1;

sealed class SyncProgress(Action<BackupProgress> a) : IProgress<BackupProgress> { public void Report(BackupProgress v) => a(v); }

/// <summary>Merkt sich jede Fortschrittsmeldung sofort (Progress&lt;T&gt; reichte sie nur verzögert weiter).</summary>
sealed class ProgressRecorder : IProgress<BackupProgress>
{
    public readonly List<BackupProgress> Seen = [];
    public void Report(BackupProgress value) { lock (Seen) Seen.Add(value); }
}

/// <summary>Schattenkopie-Attrappe: jedes Volume „friert“ als Spiegelordner ein (Volume-Wurzel → Spiegel\).</summary>
sealed class FakeSnapshots(string mirror) : ISnapshotProvider
{
    public int Created, Disposed;
    public IVolumeSnapshot Create(string volumeRoot) { Created++; return new Shot(this, mirror.TrimEnd('\\') + "\\"); }
    sealed class Shot(FakeSnapshots owner, string root) : IVolumeSnapshot { public string Root => root; public void Dispose() => owner.Disposed++; }
}

/// <summary>Datei-ID (Gegenstück zur Inode-Nummer), unabhängig vom Code unter Test ermittelt.</summary>
static class WinId
{
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct Info
    {
        // FILETIME als uint-Paare: ein long würde nach dem ersten DWORD ein Ausrichtungsloch erzeugen.
        public uint Attr, C1, C2, A1, A2, W1, W2, Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle h, out Info info);

    public static string Of(string p)
    {
        using var h = File.OpenHandle(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return GetFileInformationByHandle(h, out var i) ? $"{i.Volume}:{i.IndexHigh}:{i.IndexLow}" : "?";
    }
}
