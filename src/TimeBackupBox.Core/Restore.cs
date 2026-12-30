namespace TimeBackupBox.Core;

/// <summary>Antwort auf „Ein Objekt mit diesem Namen existiert bereits“ (wie bei Time Machine).</summary>
public enum Conflict { KeepOriginal, KeepBoth, Replace }

public static class Restore
{
    /// <summary>Lage eines Originalpfads in einem Backup.</summary>
    public static string InSnapshot(Snapshot s, string original) => Path.Combine(s.Path, BackupStore.MapSource(original));

    /// <summary>„Bericht.docx“ → „Bericht (wiederhergestellt).docx“, bei Bedarf mit Zähler. Namen in
    /// <paramref name="reserved"/> sind schon für andere Einträge desselben Vorgangs vorgesehen und gelten als belegt.</summary>
    public static string UniqueName(string path, ISet<string>? reserved = null, bool? isDirectory = null)
    {
        var dir = Path.GetDirectoryName(path)!;
        var isDir = isDirectory ?? Directory.Exists(path);
        var stem = isDir ? Path.GetFileName(path) : Path.GetFileNameWithoutExtension(path);
        var ext = isDir ? "" : Path.GetExtension(path);
        var tag = Loc.T("wiederhergestellt", "restored");
        for (var i = 1; ; i++)
        {
            var name = i == 1 ? $"{stem} ({tag}){ext}" : $"{stem} ({tag} {i}){ext}";
            var candidate = Path.Combine(dir, name);
            if (!File.Exists(candidate) && !Directory.Exists(candidate) && reserved?.Contains(candidate) != true) return candidate;
        }
    }

    /// <summary>Zielpfade für mehrere Einträge, die zusammen wiederhergestellt werden: landen zwei auf demselben Pfad (etwa
    /// zwei Suchtreffer „A\Bericht.txt“ und „B\Bericht.txt“ in einem Ordner), bekommt der spätere einen eigenen Namen,
    /// statt den früheren still zu ersetzen.</summary>
    public static List<string> DistinctTargets(IReadOnlyList<(string Target, bool IsDirectory)> wanted)
    {
        var planned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(wanted.Count);
        foreach (var (target, isDir) in wanted)
        {
            var t = Path.GetFullPath(target);
            if (planned.Contains(t)) t = UniqueName(t, planned, isDir);
            planned.Add(t);
            result.Add(t);
        }
        return result;
    }

    /// <summary>Kopiert eine Datei oder einen Ordner aus einem Backup an <paramref name="target"/>.
    /// Gibt den tatsächlich verwendeten Zielpfad zurück (bei „Beide behalten“ mit neuem Namen) oder null, wenn nichts geschah.</summary>
    public static string? Run(string fromBackup, string target, Conflict conflict, CancellationToken ct = default)
    {
        var exists = File.Exists(target) || Directory.Exists(target);
        if (exists && conflict == Conflict.KeepOriginal) return null;
        if (exists && conflict == Conflict.KeepBoth) { target = UniqueName(target); exists = false; }
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (exists) ReplaceWith(fromBackup, target, ct);
        else
        {
            try { CopyAny(fromBackup, target, ct); }
            catch { TryRemove(target); throw; }
        }
        Log.Write(Loc.T($"Wiederhergestellt: {fromBackup} → {target}", $"Restored: {fromBackup} → {target}"));
        return target;
    }

    /// <summary>„Ersetzen“: erst vollständig neben das Original kopieren, dann tauschen. Scheitert das Kopieren
    /// (kein Platz, Abbruch, Lesefehler), bleibt das Original unberührt.</summary>
    private static void ReplaceWith(string fromBackup, string target, CancellationToken ct)
    {
        var tmp = SideName(target, "restore");
        try { CopyAny(fromBackup, tmp, ct); }
        catch { TryRemove(tmp); throw; }

        var old = SideName(target, "old");
        try { Move(target, old); }
        catch { TryRemove(tmp); throw; }   // z. B. eine Datei im Original ist geöffnet

        try { Move(tmp, target); }
        catch
        {
            try { Move(old, target); } catch (Exception ex) { Log.Write(Loc.T($"Original liegt noch als {old}: {ex.Message}", $"Original is still at {old}: {ex.Message}")); }
            TryRemove(tmp);
            throw;
        }
        try { Remove(old); } catch (Exception ex) { Log.Write(Loc.T($"Altes Original nicht löschbar ({old}): {ex.Message}", $"Old original not deletable ({old}): {ex.Message}")); }
    }

    private static string SideName(string target, string tag) =>
        Path.Combine(Path.GetDirectoryName(target)!, $"{Path.GetFileName(target)}.timebackupbox-{tag}-{Guid.NewGuid().ToString("N")[..8]}");

    private static void Move(string from, string to)
    {
        if (Directory.Exists(from)) Directory.Move(from, to);
        else File.Move(from, to);
    }

    /// <summary>Entfernt einen Eintrag. Ist er eine Verknüpfung (Junction, Symlink), verschwindet nur der Verweis, nie
    /// das, worauf er zeigt.</summary>
    private static void Remove(string p)
    {
        if (!File.Exists(p) && !Directory.Exists(p)) return;
        var a = File.GetAttributes(p);
        if ((a & FileAttributes.ReparsePoint) != 0)
        {
            if ((a & FileAttributes.Directory) != 0) Directory.Delete(p, false);
            else File.Delete(p);
            return;
        }
        if ((a & FileAttributes.Directory) != 0) BackupStore.DeleteTree(p);
        else FileOps.DeleteFile(p);
    }

    private static void TryRemove(string p)
    {
        try { Remove(p); } catch { }
    }

    private static void CopyAny(string src, string dst, CancellationToken ct)
    {
        if (Directory.Exists(src)) CopyTree(src, dst, ct);
        else CopyFile(src, dst);
    }

    private static void CopyTree(string src, string dst, CancellationToken ct)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.EnumerateFiles(src))
        {
            ct.ThrowIfCancellationRequested();
            CopyFile(f, Path.Combine(dst, Path.GetFileName(f)));
        }
        foreach (var d in Directory.EnumerateDirectories(src)) CopyTree(d, Path.Combine(dst, Path.GetFileName(d)), ct);
        try { Directory.SetLastWriteTimeUtc(dst, Directory.GetLastWriteTimeUtc(src)); } catch { }
    }

    // Echte Kopie, kein Hardlink: sonst würde eine spätere Änderung am Original auch das Backup verändern.
    // Der Schreibschutz der Backup-Dateien gehört nicht zum Original und wird entfernt.
    private static void CopyFile(string src, string dst)
    {
        File.Copy(src, dst, false);
        File.SetLastWriteTimeUtc(dst, File.GetLastWriteTimeUtc(src));
        var a = File.GetAttributes(dst);
        if ((a & FileAttributes.ReadOnly) != 0) File.SetAttributes(dst, a & ~FileAttributes.ReadOnly);
    }
}
