using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace TimeBackupBox.Core;

public static class Loc
{
    public static bool German { get; set; } = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "de";
    public static string T(string de, string en) => German ? de : en;
    public static CultureInfo Culture => German ? GermanCulture.Value : CultureInfo.GetCultureInfo("en-US");

    /// <summary>de-DE – auch ohne Sprachdaten (das Rettungsprogramm läuft ohne ICU, dort hätte de-DE sonst englische
    /// Monatsnamen und den Dezimalpunkt).</summary>
    private static readonly Lazy<CultureInfo> GermanCulture = new(() =>
    {
        var c = CultureInfo.GetCultureInfo("de-DE");
        if (c.NumberFormat.NumberDecimalSeparator == ",") return c;
        c = (CultureInfo)c.Clone();
        c.NumberFormat.NumberDecimalSeparator = c.NumberFormat.CurrencyDecimalSeparator = ",";
        c.NumberFormat.NumberGroupSeparator = c.NumberFormat.CurrencyGroupSeparator = ".";
        string[] months = ["Januar", "Februar", "März", "April", "Mai", "Juni", "Juli", "August", "September", "Oktober", "November", "Dezember", ""];
        c.DateTimeFormat.MonthNames = c.DateTimeFormat.MonthGenitiveNames = months;
        c.DateTimeFormat.ShortTimePattern = "HH:mm";
        c.DateTimeFormat.ShortDatePattern = "dd.MM.yyyy";
        return c;
    });

    public static string Size(long bytes)
    {
        string[] units = German ? ["Byte", "KB", "MB", "GB", "TB"] : ["bytes", "KB", "MB", "GB", "TB"];
        double v = bytes;
        var i = 0;
        while (v >= 1000 && i < units.Length - 1) { v /= 1000; i++; }
        return i == 0 ? $"{bytes} {units[0]}" : v.ToString(v < 10 ? "0.0" : "0", Culture) + " " + units[i];
    }

    /// <summary>„Heute, 14:05“, „Gestern, 09:00“ oder „12. November 2026, 18:00“.</summary>
    public static string Date(DateTime d, DateTime? now = null)
    {
        var today = (now ?? DateTime.Now).Date;
        var time = d.ToString("t", Culture);
        if (d.Date == today) return T("Heute, ", "Today, ") + time;
        if (d.Date == today.AddDays(-1)) return T("Gestern, ", "Yesterday, ") + time;
        return d.ToString(German ? "d. MMMM yyyy" : "MMMM d, yyyy", Culture) + ", " + time;
    }

    /// <summary>Datum mitten im Satz: „von heute, 14:05“, „von gestern, 09:00“, „vom 12. November 2026, 18:00“
    /// (englisch „from today, 2:05 PM“ …).</summary>
    public static string From(DateTime d, DateTime? now = null)
    {
        var today = (now ?? DateTime.Now).Date;
        var time = d.ToString("t", Culture);
        if (d.Date == today) return T("von heute, ", "from today, ") + time;
        if (d.Date == today.AddDays(-1)) return T("von gestern, ", "from yesterday, ") + time;
        return T("vom ", "from ") + Date(d, now);
    }

    /// <summary>„Backup von heute, 14:05“, „Backup vom 12. November 2026, 18:00“ …</summary>
    public static string BackupOf(DateTime d, DateTime? now = null) => "Backup " + From(d, now);
}

public static class Paths
{
    public const string AppName = "TimeBackupBox";
    private const string LegacyAppName = "TimeBox";
    private const string DevVariable = "TIMEBACKUPBOX_DATA";

    /// <summary>Für Tests; hat Vorrang vor allem anderen.</summary>
    public static string? Override { get; set; }

    /// <summary>Entwickler-Instanz (run.ps1): eigener Datenordner aus der Umgebungsvariable TIMEBACKUPBOX_DATA.</summary>
    public static string? DevDir => Environment.GetEnvironmentVariable(DevVariable) is { Length: > 0 } v ? Path.GetFullPath(v) : null;
    public static bool IsDev => Override == null && DevDir != null;

    private const string DevSystemVariable = "TIMEBACKUPBOX_DEV_SYSTEM";

    /// <summary>Darf diese Instanz die installierte Systemsicherung (Aufgabe, Einstellungen in %ProgramData%) anfassen?
    /// Die Entwickler-Instanz nicht – sonst startete sie womöglich den echten Dienst mit den echten Einstellungen –, außer
    /// ausdrücklich mit TIMEBACKUPBOX_DEV_SYSTEM=1.</summary>
    public static bool SystemFunctionsAllowed => SystemAllowed(IsDev, Environment.GetEnvironmentVariable(DevSystemVariable));

    public static bool SystemAllowed(bool isDev, string? devSystem) => !isDev || devSystem == "1";

    private static string RoamingDir(string name) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), name);

    /// <summary>%ProgramData%\TimeBackupBox: Einstellungen, Status und Protokoll der Systemsicherung (vom Installer mit
    /// passenden Rechten angelegt; der Systemdienst schreibt, die Oberfläche liest und steuert).</summary>
    public static string SystemDataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AppName);

    /// <summary>Einstellungen und Protokoll: %AppData%\TimeBackupBox (sie gehören dem angemeldeten Benutzer).</summary>
    public static string DataDir
    {
        get
        {
            var d = Override ?? DevDir ?? RoamingDir(AppName);
            Directory.CreateDirectory(d);
            return d;
        }
    }

    /// <summary>Einstellungen und Protokoll der Vorgängerversion „TimeBox“ übernehmen. Muss vor dem ersten Zugriff auf
    /// <see cref="DataDir"/> laufen, weil der den neuen Ordner anlegt.</summary>
    public static string? MigrateLegacy()
    {
        if (Override != null || DevDir != null) return null;
        var old = RoamingDir(LegacyAppName);
        var now = RoamingDir(AppName);
        if (!File.Exists(Path.Combine(old, "settings.json")) || Directory.Exists(now)) return null;
        try
        {
            Directory.Move(old, now);
            return Loc.T($"Einstellungen von {old} übernommen", $"Settings taken over from {old}");
        }
        catch (Exception ex) { return Loc.T($"Einstellungen von {old} nicht übernommen: {ex.Message}", $"Settings from {old} not taken over: {ex.Message}"); }
    }

    /// <summary>true, wenn <paramref name="path"/> gleich <paramref name="folder"/> ist oder darin liegt.</summary>
    public static bool IsSameOrInside(string path, string folder)
    {
        static string Norm(string p)
        {
            var f = Path.GetFullPath(p);
            return Path.EndsInDirectorySeparator(f) ? f : f + Path.DirectorySeparatorChar;
        }
        return Norm(path).StartsWith(Norm(folder), StringComparison.OrdinalIgnoreCase);
    }
}

public static class Log
{
    private static readonly object Gate = new();
    public static string FilePath => Path.Combine(Paths.DataDir, "log.txt");

    public static void Write(string line)
    {
        lock (Gate)
        {
            try
            {
                var f = new FileInfo(FilePath);
                if (f.Exists && f.Length > 4_000_000)
                {
                    File.Copy(FilePath, FilePath + ".1", true);
                    File.WriteAllText(FilePath, "");
                }
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {line}{Environment.NewLine}");
            }
            catch { }
        }
    }
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <param name="quiet">Fehler nicht protokollieren (für Dateien, die ein anderer Prozess gerade neu schreibt).</param>
    public static T? Read<T>(string path, bool quiet = false) where T : class
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) : null; }
        catch (Exception ex)
        {
            if (!quiet) Log.Write(Loc.T($"JSON nicht lesbar ({path}): {ex.Message}", $"JSON not readable ({path}): {ex.Message}"));
            return null;
        }
    }

    /// <summary>Schreibt über eine Zwischendatei, damit ein Absturz nie eine halbe Datei hinterlässt.</summary>
    public static void Write<T>(string path, T value)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
        File.Move(tmp, path, true);
    }
}

/// <summary>Ein Ordnereintrag samt NTFS-Datei-ID (gleiche ID = derselbe Inhalt, auch über Hardlinks hinweg).</summary>
/// <param name="ShortName">kurzer 8.3-Name (etwa „PROGRA~1“), falls NTFS einen angelegt hat</param>
public readonly record struct DirEntry(string Name, long FileId, long Size, long Allocated, FileAttributes Attributes, string? ShortName = null)
{
    public bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;

    /// <summary>Letzte Änderung laut Ordnerauflistung (wie <see cref="FileSystemInfo.LastWriteTimeUtc"/> einer Auflistung).</summary>
    public DateTime LastWriteTimeUtc { get; init; }

    /// <summary>Die Ordnerauflistung kennt den echten Platzbedarf nicht: bei WOF-komprimierten Dateien meldet sie 0 belegt,
    /// bei NTFS-komprimierten und Sparse-Dateien weicht er von der Größe ab. Dann muss die Datei selbst gefragt werden.</summary>
    public bool NeedsStoredSizeQuery => Size > 0 && (Allocated == 0 || (Attributes & (FileAttributes.Compressed | FileAttributes.SparseFile)) != 0);
}

/// <summary>Ergebnis eines Komprimierungsversuchs.</summary>
public enum CompressOutcome { Compressed, NotBeneficial, Unsupported, Failed }

/// <summary>Dateisystem-Funktionen, die .NET nicht selbst mitbringt (Hardlinks, Reparse-Tags, freier Platz auch für UNC-Pfade).</summary>
public static unsafe partial class FileOps
{
    private const uint Delete = 0x00010000, ReadAttributes = 0x80, ListDirectory = 0x1, ShareAll = 7, OpenExisting = 3;
    private const uint FlagOpenReparsePoint = 0x00200000, FlagBackupSemantics = 0x02000000;

    public static bool CreateHardLink(string link, string existing) => CreateHardLinkW(Long(link), Long(existing), IntPtr.Zero);

    /// <summary>Löscht eine Datei, ohne ihr Schreibschutz-Attribut abzuschalten. Das Attribut teilen sich alle Hardlinks:
    /// würde es zum Löschen entfernt, lägen dieselben Dateien in den anderen Backups danach ungeschützt.
    /// Gibt zurück, wie viel Platz frei wurde: der belegte (ggf. komprimierte) Platz, wenn es der letzte Link war, sonst 0.</summary>
    public static long DeleteFile(string path)
    {
        long freed = -1;
        using (var h = CreateFileW(Long(path), Delete | ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, FlagOpenReparsePoint, IntPtr.Zero))
        {
            if (!h.IsInvalid)
            {
                if (GetFileInformationByHandle(h, out var info)) freed = info.Links <= 1 ? StoredSize(h, info.Size) : 0;
                uint flags = 0x1 /*DELETE*/ | 0x2 /*POSIX_SEMANTICS*/ | 0x10 /*IGNORE_READONLY_ATTRIBUTE*/;
                if (SetFileInformationByHandle(h, 21 /*FileDispositionInfoEx*/, &flags, sizeof(uint))) return Math.Max(0, freed);
            }
        }
        // Ältere Windows-Versionen und FAT/exFAT kennen das nicht; FAT hat ohnehin keine Hardlinks.
        var fi = new FileInfo(path);
        if (freed < 0) freed = fi.Length;
        if ((fi.Attributes & FileAttributes.ReadOnly) != 0) fi.Attributes &= ~FileAttributes.ReadOnly;
        fi.Delete();
        return freed;
    }

    /// <summary>Platz, den eine Datei wirklich belegt: bei komprimierten Dateien der komprimierte Umfang, sonst ihre Größe.</summary>
    public static long StoredSize(string path)
    {
        using var h = CreateFileW(Long(path), ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, FlagOpenReparsePoint, IntPtr.Zero);
        if (h.IsInvalid) return new FileInfo(path).Length;
        return StoredSize(h, GetFileInformationByHandle(h, out var info) ? info.Size : 0);
    }

    private static long StoredSize(SafeFileHandle h, long fallback)
    {
        var info = stackalloc long[2]; // FILE_COMPRESSION_INFO beginnt mit CompressedFileSize (16 Byte insgesamt)
        return GetFileInformationByHandleEx(h, 8 /*FileCompressionInfo*/, info, 16) ? info[0] : fallback;
    }

    /// <summary>Komprimiert eine Datei mit der Windows-eigenen WOF-Kompression (wie „compact /exe“). Die Datei bleibt für
    /// jedes Programm normal lesbar; Hardlinks teilen sich die komprimierte Fassung. Reiner Lesezugriff genügt, darum
    /// geht es auch bei schreibgeschützten Dateien. Algorithmus: 0 = XPRESS4K, 1 = LZX, 2 = XPRESS8K, 3 = XPRESS16K.</summary>
    public static CompressOutcome Compress(string path, uint algorithm)
    {
        using var h = CreateFileW(Long(path), 0x1 /*FILE_READ_DATA*/, ShareAll, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (h.IsInvalid) return CompressOutcome.Failed;
        // WOF_EXTERNAL_INFO { Version = 1, Provider = WOF_PROVIDER_FILE } + FILE_PROVIDER_EXTERNAL_INFO_V1 { Version = 1, Algorithm, Flags }
        var input = stackalloc uint[5] { 1, 2, 1, algorithm, 0 };
        if (DeviceIoControl(h, 0x0009030C /*FSCTL_SET_EXTERNAL_BACKING*/, input, 20, null, 0, out _, IntPtr.Zero)) return CompressOutcome.Compressed;
        return Marshal.GetLastPInvokeError() switch
        {
            344 => CompressOutcome.NotBeneficial,                // ERROR_COMPRESSION_NOT_BENEFICIAL: Daten sind schon dicht
            1 or 50 or 87 => CompressOutcome.Unsupported,        // Netzwerkfreigabe, exFAT/FAT, kein WOF-Treiber
            _ => CompressOutcome.Failed,
        };
    }

    /// <summary>Liest eine kleine Textdatei, ohne einer Verknüpfung zu folgen. Null, wenn sie fehlt, nicht lesbar ist, ein
    /// Verknüpfungspunkt oder Ordner ist, weitere Hardlinks hat oder größer als <paramref name="maxBytes"/> ist – für Dateien,
    /// die ein Dienst mit Systemrechten an einem Ort liest, an dem auch Benutzer schreiben dürfen.</summary>
    public static string? ReadPlainFile(string path, int maxBytes)
    {
        // Niemand darf währenddessen hineinschreiben (sie könnte nach der Größenprüfung wachsen); Ersetzen per Umbenennen geht.
        using var h = CreateFileW(Long(path), 0x80000000 /*GENERIC_READ*/, 5 /*lesen, löschen*/, IntPtr.Zero, OpenExisting, FlagOpenReparsePoint, IntPtr.Zero);
        if (h.IsInvalid || !GetFileInformationByHandle(h, out var info)) return null;
        if ((info.Attributes & (uint)(FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 || info.Links != 1 || info.Size > maxBytes) return null;
        var buffer = new byte[maxBytes + 1];
        using var stream = new FileStream(h, FileAccess.Read);
        var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        if (read > maxBytes) return null;
        using var reader = new StreamReader(new MemoryStream(buffer, 0, read));
        return reader.ReadToEnd();
    }

    /// <summary>Schreibt eine kleine Textdatei neu, ohne einer Verknüpfung zu folgen: erst unter einem zufälligen neuen Namen
    /// daneben (mit den gewünschten Attributen), dann per Umbenennen an ihren Platz. Liegt dort eine Verknüpfung, wird sie
    /// ersetzt – ihr Ziel bleibt unberührt.</summary>
    public static void ReplacePlainFile(string path, IEnumerable<string> lines, FileAttributes attributes)
    {
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var writer = new StreamWriter(stream, leaveOpen: true))
                    foreach (var line in lines) writer.WriteLine(line);
                File.SetAttributes(stream.SafeFileHandle, attributes);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) { File.SetAttributes(temp, FileAttributes.Normal); File.Delete(temp); } } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Anzahl der Hardlinks einer Datei (1 = ihr Inhalt gehört nur ihr), 0 bei Fehler.</summary>
    public static uint LinkCount(string path)
    {
        using var h = CreateFileW(Long(path), ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, FlagOpenReparsePoint, IntPtr.Zero);
        return !h.IsInvalid && GetFileInformationByHandle(h, out var info) ? info.Links : 0;
    }

    /// <summary>Reparse-Tag einer Datei oder eines Ordners mit dem Attribut ReparsePoint (0, wenn nicht lesbar).
    /// Liest nur Metadaten: ein Cloud-Platzhalter wird dabei nicht heruntergeladen.</summary>
    public static uint ReparseTag(string path)
    {
        using var h = CreateFileW(Long(path), ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, FlagOpenReparsePoint | FlagBackupSemantics, IntPtr.Zero);
        if (h.IsInvalid) return 0;
        ulong info = 0; // FILE_ATTRIBUTE_TAG_INFO { DWORD FileAttributes; DWORD ReparseTag; }
        return GetFileInformationByHandleEx(h, 9 /*FileAttributeTagInfo*/, &info, sizeof(ulong)) ? (uint)(info >> 32) : 0;
    }

    /// <summary>Inhalt eines Ordners mit Datei-IDs und Größen in wenigen Abfragen (ohne jede Datei zu öffnen).</summary>
    public static List<DirEntry> ListWithIds(string dir)
    {
        var list = new List<DirEntry>();
        using var h = CreateFileW(Long(dir), ListDirectory, ShareAll, IntPtr.Zero, OpenExisting, FlagBackupSemantics | FlagOpenReparsePoint, IntPtr.Zero);
        if (h.IsInvalid) throw new IOException(Loc.T($"Ordner nicht lesbar: {dir}", $"Folder not readable: {dir}"), Marshal.GetHRForLastWin32Error());
        var buffer = new byte[64 * 1024];
        var infoClass = 11; // FileIdBothDirectoryRestartInfo, danach FileIdBothDirectoryInfo
        fixed (byte* p = buffer)
        {
            while (GetFileInformationByHandleEx(h, infoClass, p, (uint)buffer.Length))
            {
                infoClass = 10;
                for (var e = p; ; )
                {
                    // FILE_ID_BOTH_DIR_INFO: EndOfFile @40, AllocationSize @48, FileAttributes @56, FileNameLength @60, FileId @96, FileName @104
                    var name = new string((char*)(e + 104), 0, (int)(*(uint*)(e + 60) / 2));
                    if (name is not ("." or ".."))
                    {
                        var shortLength = *(e + 68); // ShortNameLength (Bytes) @68, ShortName @70
                        list.Add(new DirEntry(name, *(long*)(e + 96), *(long*)(e + 40), *(long*)(e + 48), (FileAttributes)(*(uint*)(e + 56)),
                                              shortLength > 0 ? new string((char*)(e + 70), 0, shortLength / 2) : null)
                                 { LastWriteTimeUtc = DateTime.FromFileTimeUtc(Math.Max(0, *(long*)(e + 24))) }); // LastWriteTime @24
                    }
                    var next = *(uint*)e;
                    if (next == 0) break;
                    e += next;
                }
            }
            var err = Marshal.GetLastPInvokeError();
            if (err != 18 /*ERROR_NO_MORE_FILES*/) throw new IOException(Loc.T($"Ordner nicht lesbar: {dir}", $"Folder not readable: {dir}"), unchecked((int)0x80070000 | err));
        }
        return list;
    }

    /// <summary>Alle Namen (Hardlinks) einer Datei, jeweils relativ zur Wurzel ihres Volumes („\Ordner\Datei“);
    /// null, wenn das Dateisystem das nicht beantwortet (etwa eine Netzwerkfreigabe).</summary>
    public static List<string>? LinkNames(string path)
    {
        var names = new List<string>();
        const int size = 32768;
        var buffer = new char[size];
        fixed (char* p = buffer)
        {
            var length = (uint)size;
            var h = FindFirstFileNameW(Long(path), 0, ref length, p);
            if (h == -1) return null;
            try
            {
                while (true)
                {
                    names.Add(new string(p)); // nullterminiert
                    length = size;
                    if (!FindNextFileNameW(h, ref length, p)) break; // ERROR_HANDLE_EOF: alle Namen gelesen
                }
            }
            finally { FindClose(h); }
        }
        return names;
    }

    /// <summary>Namen der alternativen Datenströme einer Datei („:Zone.Identifier:$DATA“), ohne den Hauptstrom.</summary>
    public static List<string> StreamNames(string path)
    {
        var names = new List<string>();
        var data = stackalloc byte[8 + 2 * (260 + 36)]; // WIN32_FIND_STREAM_DATA { LARGE_INTEGER StreamSize; WCHAR cStreamName[MAX_PATH + 36]; }
        var h = FindFirstStreamW(Long(path), 0 /*FindStreamInfoStandard*/, data, 0);
        if (h == -1) return names;
        try
        {
            do
            {
                var name = new string((char*)(data + 8));
                if (!name.Equals("::$DATA", StringComparison.OrdinalIgnoreCase)) names.Add(name);
            }
            while (FindNextStreamW(h, data));
        }
        finally { FindClose(h); }
        return names;
    }

    // ---------- Systemdaten (für die Systemsicherung) ----------

    /// <summary>Was eine Datei oder ein Ordner über die Daten hinaus ausmacht.</summary>
    public sealed record ItemMetadata(byte[]? Security, uint Links, long FileId, byte[]? Reparse);

    /// <summary>Liest mit einem einzigen Öffnen Berechtigungen (Besitzer, Gruppe, DACL, mit Privileg auch SACL),
    /// Linkzahl, Datei-ID und – falls verlangt – den Verknüpfungspunkt. Folgt keinem Verknüpfungspunkt. Null, wenn nicht lesbar.</summary>
    public static ItemMetadata? Inspect(string path, bool withSacl, bool withReparse)
    {
        var access = 0x00020000u /*READ_CONTROL*/ | ReadAttributes | (withSacl ? 0x01000000u /*ACCESS_SYSTEM_SECURITY*/ : 0);
        using var h = CreateFileW(Long(path), access, ShareAll, IntPtr.Zero, OpenExisting, FlagBackupSemantics | FlagOpenReparsePoint, IntPtr.Zero);
        if (h.IsInvalid) return null;
        uint links = 1;
        long id = 0;
        if (GetFileInformationByHandle(h, out var info)) { links = info.Links; id = ((long)info.IndexHigh << 32) | info.IndexLow; }
        return new ItemMetadata(ReadSecurity(h, withSacl), links, id, withReparse ? ReadReparse(h) : null);
    }

    private static byte[]? ReadSecurity(SafeFileHandle h, bool withSacl)
    {
        var info = 1u /*OWNER*/ | 2u /*GROUP*/ | 4u /*DACL*/ | (withSacl ? 8u /*SACL*/ : 0);
        var buffer = new byte[1024];
        for (var attempt = 0; attempt < 3; attempt++)
        {
            fixed (byte* p = buffer)
            {
                if (GetKernelObjectSecurity(h, info, p, (uint)buffer.Length, out var needed))
                    return buffer[..(int)GetSecurityDescriptorLength(p)];
                if (Marshal.GetLastPInvokeError() != 122 /*ERROR_INSUFFICIENT_BUFFER*/) return null;
                buffer = new byte[Math.Max(needed, (uint)buffer.Length * 2)];
            }
        }
        return null;
    }

    private static byte[]? ReadReparse(SafeFileHandle h)
    {
        var buffer = new byte[16 * 1024]; // MAXIMUM_REPARSE_DATA_BUFFER_SIZE
        fixed (byte* p = buffer)
            return DeviceIoControl(h, 0x000900A8 /*FSCTL_GET_REPARSE_POINT*/, null, 0, p, (uint)buffer.Length, out var returned, IntPtr.Zero)
                ? buffer[..(int)returned] : null;
    }

    /// <summary>Schaltet Sichern, Wiederherstellen und Sicherheitsprotokoll für diesen Prozess ein (nur mit Adminrechten
    /// vorhanden). Gibt zurück, ob Lesen mit Backup-Rechten und das Lesen der SACL möglich sind.</summary>
    public static (bool Backup, bool Sacl) EnablePrivileges()
    {
        if (!OpenProcessToken((IntPtr)(-1), 0x20 /*TOKEN_ADJUST_PRIVILEGES*/ | 0x8 /*TOKEN_QUERY*/, out var token)) return (false, false);
        using (token)
        {
            bool Enable(string name)
            {
                if (!LookupPrivilegeValueW(null, name, out var luid)) return false;
                var tp = new TokenPrivilege { Count = 1, Luid = luid, Attributes = 2 /*SE_PRIVILEGE_ENABLED*/ };
                return AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero) && Marshal.GetLastPInvokeError() == 0;
            }
            var backup = Enable("SeBackupPrivilege");
            CanRestore = Enable("SeRestorePrivilege");
            Enable("SeTakeOwnershipPrivilege");
            Enable("SeCreateSymbolicLinkPrivilege"); // Wiederherstellen von Symlinks
            return (backup, Enable("SeSecurityPrivilege"));
        }
    }

    /// <summary>Ist das Wiederherstellungsrecht eingeschaltet (nach <see cref="EnablePrivileges"/>)? Nur damit lassen sich
    /// etwa kurze 8.3-Namen setzen.</summary>
    public static bool CanRestore { get; private set; }

    /// <summary>Legt NTFS auf diesem Volume für neue Einträge kurze 8.3-Namen an? (Volume-Kennzeichen
    /// PERSISTENT_VOLUME_STATE_SHORT_NAME_CREATION_DISABLED; die systemweite Registry-Einstellung kommt noch dazu.)
    /// null, wenn nicht abfragbar.</summary>
    public static bool? ShortNamesDisabled(string volumeRoot)
    {
        using var h = CreateFileW(Long(volumeRoot.EndsWith('\\') ? volumeRoot : volumeRoot + "\\"), 0, ShareAll, IntPtr.Zero, OpenExisting, FlagBackupSemantics, IntPtr.Zero);
        if (h.IsInvalid) return null;
        var input = stackalloc uint[4] { 0, 0, 1, 0 }; // FILE_FS_PERSISTENT_VOLUME_INFORMATION { VolumeFlags, FlagMask, Version = 1, Reserved }
        var output = stackalloc uint[4];
        return DeviceIoControl(h, 0x0009023C /*FSCTL_QUERY_PERSISTENT_VOLUME_STATE*/, input, 16, output, 16, out _, IntPtr.Zero) ? (output[0] & 1) != 0 : null;
    }

    /// <summary>Schaltet das Anlegen kurzer 8.3-Namen auf einem Volume ein oder aus (wie „fsutil 8dot3name set X: 0|1“).</summary>
    public static bool SetShortNamesDisabled(string volumeRoot, bool disabled)
    {
        using var h = CreateFileW(Long(volumeRoot.EndsWith('\\') ? volumeRoot : volumeRoot + "\\"), 0x100 /*FILE_WRITE_ATTRIBUTES*/, ShareAll, IntPtr.Zero, OpenExisting, FlagBackupSemantics, IntPtr.Zero);
        if (h.IsInvalid) return false;
        var input = stackalloc uint[4] { disabled ? 1u : 0u, 1, 1, 0 };
        return DeviceIoControl(h, 0x00090238 /*FSCTL_SET_PERSISTENT_VOLUME_STATE*/, input, 16, null, 0, out _, IntPtr.Zero);
    }

    /// <summary>Wiederherstellen: setzt den kurzen 8.3-Namen eines Eintrags (etwa „PROGRA~1“) genau wie im Original –
    /// manche Registry-Einträge und ältere Programme verweisen über ihn. Braucht SeRestorePrivilege und auf dem Volume
    /// eingeschaltete 8.3-Namen.</summary>
    public static void SetShortName(string path, string shortName)
    {
        // Erst mit dem knappsten Zugriff (umbenennen + Attribute): ohne Schreibzugriff prüft kein Virenscanner die Datei beim
        // Schließen – bei Hunderttausenden Windows-Dateien ein großer Unterschied. Sonst wie dokumentiert mit GENERIC_ALL.
        foreach (var access in new[] { Delete | 0x100u /*FILE_WRITE_ATTRIBUTES*/ | 0x00100000u /*SYNCHRONIZE*/, 0x10000000u /*GENERIC_ALL*/ })
        {
            using var h = CreateFileW(Long(path), access, ShareAll, IntPtr.Zero, OpenExisting, FlagBackupSemantics | FlagOpenReparsePoint, IntPtr.Zero);
            if (!h.IsInvalid && SetFileShortNameW(h, shortName)) return;
            var error = Marshal.GetLastPInvokeError();
            if (error != 5 /*ERROR_ACCESS_DENIED*/ || access == 0x10000000u)
                throw new IOException(Loc.T($"Kurzname {shortName} nicht gesetzt", $"Short name {shortName} not set"), new System.ComponentModel.Win32Exception(error));
        }
    }

    /// <summary>Setzt die Berechtigungen (und auf Wunsch den Besitzer) genau dieses einen Ordners. Anders als
    /// SetAccessControl ohne Durchgang durch alles darunter – neue Einträge erben die Rechte trotzdem.</summary>
    public static void SetSecurity(string path, byte[] descriptor, bool withOwner)
    {
        const uint owner = 1, dacl = 4;
        if (!SetFileSecurityW(Long(path), dacl | (withOwner ? owner : 0), descriptor))
            throw new IOException(Loc.T($"Rechte nicht gesetzt: {path}", $"Permissions not set: {path}"), new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
    }

    /// <summary>Wiederherstellen: setzt eine gesicherte Berechtigung genau so, wie sie war – Besitzer, Gruppe, DACL samt
    /// Vererbungs-Kennzeichen und, wenn gesichert, SACL mit Integritätsstufe. Wirkt auf den Verknüpfungspunkt selbst, nicht
    /// auf sein Ziel. Mit Wiederherstellungsrecht (SeRestorePrivilege) geht das unabhängig von den bisherigen Rechten.
    /// Darf der Besitzer nicht gesetzt werden (ohne Adminrechte), wird wenigstens die DACL gesetzt; false, wenn gar nichts ging.</summary>
    public static bool ApplySecurity(string path, byte[] descriptor, bool withSacl)
    {
        if (descriptor.Length < 20) return false;
        var control = BitConverter.ToUInt16(descriptor, 2);
        const ushort daclPresent = 0x0004, saclPresent = 0x0010;
        // „Automatisch vererbt“ übernimmt Windows nur auf ausdrückliche Anforderung (SE_DACL/SACL_AUTO_INHERIT_REQ).
        if ((control & 0x0C00) != 0)
        {
            descriptor = (byte[])descriptor.Clone();
            var request = (ushort)(control | ((control & 0x0400) != 0 ? 0x0100 : 0) | ((control & 0x0800) != 0 ? 0x0200 : 0));
            BitConverter.TryWriteBytes(descriptor.AsSpan(2), request);
        }
        uint info = 0;
        if (BitConverter.ToUInt32(descriptor, 4) != 0) info |= 1;  // OWNER (Offset im selbstbezogenen Deskriptor)
        if (BitConverter.ToUInt32(descriptor, 8) != 0) info |= 2;  // GROUP
        if ((control & daclPresent) != 0) info |= 4;               // DACL
        var sacl = withSacl && (control & saclPresent) != 0;
        if (sacl) info |= 8 | 0x10;                                 // SACL, LABEL
        if (Set(info, sacl)) return true;
        return (info & 4) != 0 && Set(4, false);

        bool Set(uint what, bool system)
        {
            var access = 0x00040000u /*WRITE_DAC*/ | ((what & 3) != 0 ? 0x00080000u /*WRITE_OWNER*/ : 0) | (system ? 0x01000000u /*ACCESS_SYSTEM_SECURITY*/ : 0);
            using var h = CreateFileW(Long(path), access, ShareAll, IntPtr.Zero, OpenExisting, FlagBackupSemantics | FlagOpenReparsePoint, IntPtr.Zero);
            if (h.IsInvalid) return false;
            fixed (byte* p = descriptor) return SetKernelObjectSecurity(h, what, p);
        }
    }

    /// <summary>Wiederherstellen: macht aus einem leeren Ordner oder einer leeren Datei wieder den gesicherten
    /// Verknüpfungspunkt (Junction, Symlink, App-Alias), mit genau den gesicherten Verweisdaten.</summary>
    public static void SetReparse(string path, byte[] data)
    {
        using var h = CreateFileW(Long(path), 0x40000000 /*GENERIC_WRITE*/, ShareAll, IntPtr.Zero, OpenExisting, FlagBackupSemantics | FlagOpenReparsePoint, IntPtr.Zero);
        if (h.IsInvalid) throw new IOException(Loc.T($"Nicht beschreibbar: {path}", $"Not writable: {path}"), new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
        fixed (byte* p = data)
            if (!DeviceIoControl(h, 0x000900A4 /*FSCTL_SET_REPARSE_POINT*/, p, (uint)data.Length, null, 0, out _, IntPtr.Zero))
                throw new IOException(Loc.T($"Verknüpfung nicht angelegt: {path}", $"Link not created: {path}"), new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
    }

    /// <summary>Öffnet eine Datei mit Backup-Rechten zum Lesen (übergeht deren Berechtigungen; braucht SeBackupPrivilege).</summary>
    public static FileStream OpenForBackup(string path)
    {
        var h = CreateFileW(Long(path), 0x80000000 /*GENERIC_READ*/, ShareAll, IntPtr.Zero, OpenExisting, FlagBackupSemantics | 0x08000000 /*SEQUENTIAL_SCAN*/, IntPtr.Zero);
        if (h.IsInvalid) throw new UnauthorizedAccessException(Loc.T($"Kein Zugriff: {path}", $"No access: {path}"), new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
        return new FileStream(h, FileAccess.Read, 1 << 20);
    }

    // ---------- Volumes ----------

    /// <summary>Volume-Kennung und Pfad relativ zur Volume-Wurzel (null bei Netzwerkpfaden oder Laufwerken ohne Kennung).</summary>
    public static (string Volume, string Relative)? VolumeOf(string path)
    {
        if (path.StartsWith(@"\\")) return null;
        var root = new char[1024];
        if (!GetVolumePathNameW(path, root, root.Length)) return null;
        var r = new string(root).TrimEnd('\0');
        var name = new char[100];
        if (!GetVolumeNameForVolumeMountPointW(r, name, name.Length)) return null;
        var rel = Path.GetFullPath(path)[r.Length..].Trim('\\');
        return (new string(name).TrimEnd('\0'), rel);
    }

    /// <summary>Schreibt alles, was Windows für das Volume von <paramref name="path"/> noch im Speicher hält, auf den
    /// Datenträger (FlushFileBuffers auf das Volume; braucht Adminrechte). true, wenn das geklappt hat.</summary>
    public static bool FlushVolume(string path)
    {
        try
        {
            if (VolumeOf(path) is not { } v) return false;
            using var h = CreateFileW(v.Volume.TrimEnd('\\'), 0xC0000000 /*GENERIC_READ | GENERIC_WRITE*/, 3 /*lesen, schreiben*/, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            return !h.IsInvalid && FlushFileBuffers(h);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FlushFileBuffers(SafeFileHandle file);

    /// <summary>Aktueller Einhängepunkt (z. B. „F:\“) einer Volume-Kennung, oder null wenn das Laufwerk fehlt.</summary>
    public static string? MountPointOf(string volume)
    {
        var buffer = new char[4096];
        if (!GetVolumePathNamesForVolumeNameW(volume, buffer, buffer.Length, out _)) return null;
        var first = new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return string.IsNullOrEmpty(first) ? null : first;
    }

    public static long FreeSpace(string path) =>
        GetDiskFreeSpaceExW(path.EndsWith('\\') ? path : path + "\\", out var free, out _, out _) ? (long)free : -1;

    public static long TotalSpace(string path) =>
        GetDiskFreeSpaceExW(path.EndsWith('\\') ? path : path + "\\", out _, out var total, out _) ? (long)total : -1;

    /// <summary>Lange Pfade für Win32-Aufrufe, die nicht durch .NET laufen.</summary>
    public static string Long(string p)
    {
        if (p.Length < 248 || p.StartsWith(@"\\?\")) return p;
        return p.StartsWith(@"\\") ? @"\\?\UNC\" + p[2..] : @"\\?\" + p;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleInfo
    {
        // FILETIME besteht aus zwei DWORDs; als uint-Paare, damit kein 8-Byte-Ausrichtungsloch entsteht.
        public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh;
        public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        public readonly long Size => ((long)SizeHigh << 32) | SizeLow;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLinkW(string link, string existing, IntPtr security);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetKernelObjectSecurity(SafeFileHandle handle, uint info, byte* descriptor);

    [LibraryImport("kernel32.dll", EntryPoint = "SetFileShortNameW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileShortNameW(SafeFileHandle handle, string shortName);

    [LibraryImport("advapi32.dll", EntryPoint = "SetFileSecurityW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileSecurityW(string name, uint info, byte[] descriptor);

    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceExW(string dir, out ulong freeForCaller, out ulong total, out ulong totalFree);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, void* info, uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, void* info, uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleInfo info);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle handle, uint code, void* input, uint inputSize, void* output, uint outputSize, out uint returned, IntPtr overlapped);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetKernelObjectSecurity(SafeFileHandle handle, uint info, byte* descriptor, uint length, out uint needed);

    [LibraryImport("advapi32.dll")]
    private static partial uint GetSecurityDescriptorLength(byte* descriptor);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TokenPrivilege
    {
        public uint Count;
        public long Luid;
        public uint Attributes;
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);

    [LibraryImport("advapi32.dll", EntryPoint = "LookupPrivilegeValueW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LookupPrivilegeValueW(string? system, string name, out long luid);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AdjustTokenPrivileges(SafeAccessTokenHandle token, [MarshalAs(UnmanagedType.Bool)] bool disableAll, ref TokenPrivilege state, uint length, IntPtr previous, IntPtr returnLength);

    [LibraryImport("kernel32.dll", EntryPoint = "FindFirstFileNameW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint FindFirstFileNameW(string fileName, uint flags, ref uint length, char* linkName);

    [LibraryImport("kernel32.dll", EntryPoint = "FindNextFileNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindNextFileNameW(nint handle, ref uint length, char* linkName);

    [LibraryImport("kernel32.dll", EntryPoint = "FindFirstStreamW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint FindFirstStreamW(string fileName, int infoLevel, byte* data, uint flags);

    [LibraryImport("kernel32.dll", EntryPoint = "FindNextStreamW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindNextStreamW(nint handle, byte* data);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindClose(nint handle);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumePathNameW(string path, [Out] char[] root, int length);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeNameForVolumeMountPointW(string mountPoint, [Out] char[] name, int length);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumePathNamesForVolumeNameW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumePathNamesForVolumeNameW(string volume, [Out] char[] names, int length, out int needed);
}
