using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace TimeBackupBox.Core;

/// <summary>Eingefrorener Stand eines Volumes, aus dem ein Backup liest. Solange er offen ist, ändert sich darin nichts –
/// auch geöffnete Dateien (Registry, Datenbanken, Outlook) lassen sich lesen.</summary>
public interface IVolumeSnapshot : IDisposable
{
    /// <summary>Lesepfad der Volume-Wurzel in der Momentaufnahme, mit abschließendem „\“.</summary>
    string Root { get; }
}

public interface ISnapshotProvider
{
    /// <param name="volumeRoot">z. B. „C:\“</param>
    IVolumeSnapshot Create(string volumeRoot);
}

/// <summary>Schattenkopie (VSS) über WMI, wie „wmic shadowcopy call create“ – das geht auch auf Windows 10/11 für
/// Arbeitsplätze, braucht aber Administratorrechte. Angelegte Kopien werden in einer Datei vermerkt, damit nach einem
/// Absturz keine liegen bleibt (sie belegten sonst Platz im Schattenkopie-Speicher von C:).</summary>
public sealed partial class VssSnapshotProvider(string registryFile) : ISnapshotProvider
{
    public IVolumeSnapshot Create(string volumeRoot)
    {
        // Ohne Writer schreibt auch niemand die Registry vorher weg – das übernimmt dieser Schritt.
        var (flushed, failed) = RegistryHives.Flush();
        Log.Write(Loc.T($"Registry vor der Schattenkopie auf die Platte geschrieben: {flushed} Hives" + (failed.Count > 0 ? $", nicht: {string.Join(", ", failed)}" : ""),
                        $"Registry written to disk before the shadow copy: {flushed} hives" + (failed.Count > 0 ? $", not: {string.Join(", ", failed)}" : "")));
        dynamic services = Connect();
        dynamic shadowClass = services.Get("Win32_ShadowCopy");
        dynamic input = shadowClass.Methods_.Item("Create").InParameters.SpawnInstance_();
        input.Properties_.Item("Volume").Value = volumeRoot;
        input.Properties_.Item("Context").Value = "ClientAccessible";
        dynamic output = shadowClass.ExecMethod_("Create", input);
        int code = Convert.ToInt32(output.Properties_.Item("ReturnValue").Value);
        if (code != 0) throw new IOException(Explain(code, volumeRoot));
        string id = output.Properties_.Item("ShadowID").Value;
        Remember(id, add: true);
        try
        {
            dynamic shadow = services.Get($"Win32_ShadowCopy.ID='{id}'");
            string device = shadow.DeviceObject;
            var root = Expose(id, device);
            Log.Write(Loc.T($"Schattenkopie von {volumeRoot} angelegt: {device} → {root}", $"Shadow copy of {volumeRoot} created: {device} → {root}"));
            return new Snapshot(this, id, root);
        }
        catch
        {
            Delete(id);
            throw;
        }
    }

    /// <summary>Schattenkopien eines früheren, abgebrochenen Laufs entfernen.</summary>
    public void CleanupLeftovers()
    {
        foreach (var id in Json.Read<List<string>>(registryFile) ?? [])
        {
            Log.Write(Loc.T($"Liegengebliebene Schattenkopie wird entfernt: {id}", $"Removing a leftover shadow copy: {id}"));
            Delete(id);
        }
    }

    /// <summary>.NET kürzt bei „\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN\“ den abschließenden „\“ (für .NET ist dort
    /// nur „\\?\GLOBALROOT\“ die Wurzel). Dann zeigt der Pfad auf das Gerät statt auf das Wurzelverzeichnis, und ein ganzes
    /// Laufwerk als Quelle („C:\“, wie bei der Systemsicherung) wäre „nicht gefunden“. Unter einem eigenen Gerätenamen
    /// („\\?\TimeBackupBox_VSS_…\“) ist die Wurzel auch für .NET eine Wurzel; Unterordner gehen auf beiden Wegen.</summary>
    private static string Expose(string id, string device)
    {
        const string prefix = @"\\?\GLOBALROOT";
        var target = (device.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? device[prefix.Length..] : device).TrimEnd('\\');
        if (target.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase) && DefineDosDeviceW(DddRawTargetPath, DosName(id), target))
            return $@"\\?\{DosName(id)}\";
        Log.Write(Loc.T($"Eigener Gerätename für die Schattenkopie nicht angelegt ({Marshal.GetLastPInvokeError()}) – ein ganzes Laufwerk als Quelle wird dann nicht gefunden.",
                        $"Own device name for the shadow copy not created ({Marshal.GetLastPInvokeError()}) – a whole drive as a source will not be found."));
        return device.TrimEnd('\\') + "\\";
    }

    private static string DosName(string id) => "TimeBackupBox_VSS_" + id.Trim('{', '}');

    private static void Unexpose(string id)
    {
        var buffer = new char[1024];
        if (QueryDosDeviceW(DosName(id), buffer, buffer.Length) > 0) DefineDosDeviceW(DddRawTargetPath | DddRemoveDefinition, DosName(id), null);
    }

    private const int DddRawTargetPath = 1, DddRemoveDefinition = 2;

    [LibraryImport("kernel32.dll", EntryPoint = "DefineDosDeviceW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DefineDosDeviceW(int flags, string name, string? target);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial int QueryDosDeviceW(string name, [Out] char[] target, int max);

    /// <summary>Entfernt eine Schattenkopie; true, wenn sie danach sicher fort ist (gelöscht oder schon nicht mehr da),
    /// false oder eine Ausnahme, wenn das offen ist. Für Tests ersetzbar.</summary>
    public Func<string, bool> Remover { get; init; } = RemoveShadow;

    private static bool RemoveShadow(string id)
    {
        dynamic services = Connect();
        try { services.Get($"Win32_ShadowCopy.ID='{id}'").Delete_(); }
        catch (COMException ex) when ((uint)ex.HResult == 0x80041002) { } // WBEM_E_NOT_FOUND: gibt es nicht (mehr)
        return true;
    }

    /// <summary>Die Kennung bleibt vermerkt, bis die Schattenkopie nachweislich entfernt ist – sonst bliebe eine nach einem
    /// vorübergehenden Fehler für immer im Schattenkopie-Speicher liegen. Der nächste Lauf versucht es erneut.</summary>
    private void Delete(string id)
    {
        try { Unexpose(id); } catch { }
        bool gone;
        try { gone = Remover(id); }
        catch (Exception ex)
        {
            Log.Write(Loc.T($"Schattenkopie {id} nicht entfernt: {ex.Message}", $"Shadow copy {id} not removed: {ex.Message}"));
            gone = false;
        }
        if (gone) Remember(id, add: false);
        else Log.Write(Loc.T($"Schattenkopie {id} bleibt vermerkt und wird beim nächsten Lauf erneut entfernt.", $"Shadow copy {id} stays recorded and will be removed again on the next run."));
    }

    private void Remember(string id, bool add)
    {
        lock (this)
        {
            var ids = Json.Read<List<string>>(registryFile) ?? [];
            ids.Remove(id);
            if (add) ids.Add(id);
            Json.Write(registryFile, ids);
        }
    }

    private static object Connect()
    {
        var locator = Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator")
                                               ?? throw new PlatformNotSupportedException("WMI fehlt"))!;
        return ((dynamic)locator).ConnectServer(".", @"root\cimv2");
    }

    private static string Explain(int code, string volume) => Loc.T("Die Schattenkopie von ", "The shadow copy of ") + volume + Loc.T(" ließ sich nicht anlegen: ", " could not be created: ") + code switch
    {
        1 => Loc.T("Zugriff verweigert (Administratorrechte nötig).", "access denied (administrator rights needed)."),
        3 => Loc.T("Volume nicht gefunden.", "volume not found."),
        4 => Loc.T("Für dieses Volume nicht unterstützt (nur NTFS).", "not supported for this volume (NTFS only)."),
        6 => Loc.T("zu wenig Platz für Schattenkopien auf dem Volume.", "not enough space for shadow copies on the volume."),
        8 => Loc.T("zu viele Schattenkopien vorhanden.", "too many shadow copies exist."),
        9 => Loc.T("gerade läuft schon eine Schattenkopie (z. B. ein Wiederherstellungspunkt) – später erneut.", "another shadow copy is in progress (e.g. a restore point) – try again later."),
        10 or 11 or 12 => Loc.T($"der Schattenkopie-Dienst meldet einen Fehler (Code {code}).", $"the shadow copy service reported an error (code {code})."),
        _ => Loc.T($"Fehlercode {code}.", $"error code {code}."),
    };

    private sealed class Snapshot(VssSnapshotProvider owner, string id, string root) : IVolumeSnapshot
    {
        private bool _disposed;
        public string Root => root;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            owner.Delete(id);
        }
    }
}

/// <summary>Die geladenen Registry-Hives. Windows schreibt sie, ohne Größe oder Änderungszeit ihrer Dateien anzupassen
/// (die Logs sind vorab angelegt und behalten ihr Datum), und Änderungen erst nach und nach.</summary>
public static partial class RegistryHives
{
    /// <summary>Name (\REGISTRY\…) und Datei (\Device\…, leer bei Hives nur im Speicher) jedes geladenen Hives.</summary>
    private static List<(string Name, string File)> Loaded()
    {
        List<(string Name, string File)> hives = [];
        try
        {
            using var list = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\hivelist");
            // Die Werte enthalten oft ein weiteres Nullzeichen, das .NET nicht abschneidet.
            foreach (var name in list?.GetValueNames() ?? []) hives.Add((name, (list!.GetValue(name) as string ?? "").Split('\0')[0]));
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException) { }
        return hives;
    }

    /// <summary>Die Dateien der geladenen Hives, mit Laufwerksbuchstaben (z. B. C:\Windows\System32\config\SOFTWARE).</summary>
    public static List<string> Files()
    {
        var devices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var buffer = new char[1024];
        for (var c = 'A'; c <= 'Z'; c++)
            if (QueryDosDeviceW($"{c}:", buffer, buffer.Length) > 0)
                devices.TryAdd(new string(buffer, 0, Math.Max(0, Array.IndexOf(buffer, '\0'))), $"{c}:");
        var files = new List<string>();
        foreach (var (_, file) in Loaded())
        {
            // \Device\HarddiskVolume3\Windows\System32\config\SOFTWARE → C:\Windows\System32\config\SOFTWARE
            var cut = file.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase) ? file.IndexOf('\\', @"\Device\".Length) : -1;
            if (cut > 0 && devices.TryGetValue(file[..cut], out var letter)) files.Add(letter + file[cut..]);
        }
        return files;
    }

    /// <summary>Schreibt alle geladenen Hives auf die Platte (in ihre Transaktions-Logs, die Windows beim Laden einspielt).
    /// Die Schattenkopie entsteht ohne VSS-Writer, also auch ohne den Registry-Writer, der das sonst übernimmt: ohne diesen
    /// Schritt fehlte in einer Systemsicherung, was kurz davor eingetragen wurde – etwa ein gerade installiertes Programm,
    /// dessen Dateien sehr wohl gesichert sind. (SAM schreibt der Kontendienst selbst; dort verweigert Windows das.)</summary>
    /// <returns>Anzahl geschriebener Hives und die, bei denen es nicht ging (Schlüsselname)</returns>
    public static (int Flushed, List<string> Failed) Flush()
    {
        const string machine = @"\REGISTRY\MACHINE\", user = @"\REGISTRY\USER\";
        var failed = new List<string>();
        var flushed = 0;
        foreach (var (name, file) in Loaded())
        {
            if (file.Length == 0) continue; // nur im Speicher (HARDWARE): nichts zu schreiben
            var (root, sub) = name.StartsWith(machine, StringComparison.OrdinalIgnoreCase) ? (Registry.LocalMachine, name[machine.Length..])
                : name.StartsWith(user, StringComparison.OrdinalIgnoreCase) ? (Registry.Users, name[user.Length..]) : ((RegistryKey?)null, "");
            if (root == null || sub.Length == 0) continue; // App-Hives (\REGISTRY\A\…) sind über HKLM/HKU nicht erreichbar
            try
            {
                using var key = root.OpenSubKey(sub, RegistryRights.QueryValues);
                // RegistryKey.Flush schreibt nur, wenn über genau dieses Objekt etwas geändert wurde – darum direkt.
                if (key != null && RegFlushKey(key.Handle) == 0) flushed++;
                else failed.Add(sub);
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException) { failed.Add(sub); }
        }
        return (flushed, failed);
    }

    [LibraryImport("advapi32.dll")]
    private static partial int RegFlushKey(SafeRegistryHandle key);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int QueryDosDeviceW(string name, [Out] char[] target, int max);
}
