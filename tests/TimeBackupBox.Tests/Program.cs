using System.Diagnostics;
using System.Security.AccessControl;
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
int Run(string exe, string args)
{
    using var ps = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
    ps.StandardOutput.ReadToEnd(); ps.StandardError.ReadToEnd(); ps.WaitForExit();
    return ps.ExitCode;
}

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
var progress = new SyncProgress(p => { if (p.Phase == "Backup läuft") cts.Cancel(); });
var r3 = new BackupEngine(Opts()).Run(cts.Token, progress);
Check(r3.Cancelled, "Backup 3 gestoppt");
Check(store.FindInProgress() != null, ".inProgress bleibt liegen");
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
Run("cmd.exe", $"/c mklink /J \"{junction}\" \"{Path.Combine(rp, "woanders")}\"");
Check((File.GetAttributes(junction) & FileAttributes.ReparsePoint) != 0 && FileOps.ReparseTag(junction) == 0xA0000003, "Junction angelegt, Tag erkannt");
// WOF-Kompression („compact /exe“) verbirgt ihren Reparse-Punkt; die Datei muss trotzdem normal gesichert werden.
var wof = Path.Combine(rp, "Daten", "komprimiert.txt");
File.WriteAllText(wof, string.Concat(Enumerable.Repeat("TimeBackupBox komprimierbarer Text. ", 4000)));
var wofOk = Run("compact.exe", $"/c /exe:xpress4k \"{wof}\"") == 0;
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
Run("cmd.exe", $"/c mklink /J \"{Path.Combine(sys, "Verweis")}\" \"{Path.Combine(sys, "Ziel-der-Junction")}\"");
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
Run("cmd.exe", $"/c mklink /J \"{Path.Combine(frozen, "Verweis")}\" \"{Path.Combine(frozen, "Ziel-der-Junction")}\"");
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
string Shape(string snapPath) => string.Join("\n", Directory.EnumerateFileSystemEntries(Restore.InSnapshot(new Snapshot(default, snapPath), parSrc), "*", SearchOption.AllDirectories)
    .Order(StringComparer.OrdinalIgnoreCase).Select(p =>
    {
        var rel = Path.GetRelativePath(snapPath, p);
        if (Directory.Exists(p)) return $"D {rel} {Directory.GetLastWriteTimeUtc(p):O}";
        var fi = new FileInfo(p);
        return $"F {rel} {fi.Length} {fi.LastWriteTimeUtc:O} {fi.Attributes} links={FileOps.LinkCount(p)}";
    }));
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
Run("cmd.exe", $"/c mklink /J \"{Path.Combine(linkDest, BackupStore.DbName, "LINK")}\" \"{linkTarget}\"");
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
