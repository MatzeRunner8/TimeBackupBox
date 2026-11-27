using System.Runtime.InteropServices;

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

    private void Delete(string id)
    {
        try { Unexpose(id); } catch { }
        try { ((dynamic)Connect()).Get($"Win32_ShadowCopy.ID='{id}'").Delete_(); }
        catch (Exception ex) { Log.Write(Loc.T($"Schattenkopie {id} nicht entfernt: {ex.Message}", $"Shadow copy {id} not removed: {ex.Message}")); }
        Remember(id, add: false);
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
