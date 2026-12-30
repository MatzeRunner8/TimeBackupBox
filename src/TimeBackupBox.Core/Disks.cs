using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TimeBackupBox.Core;

public sealed record VolumeInfo(string Name, List<string> Mounts, string Label, string FileSystem, long Size, int[] DiskNumbers)
{
    public string Letter => Mounts.FirstOrDefault(m => m.Length == 3) ?? "";
    public string Describe() => $"{(Letter.Length > 0 ? Letter : "—")} {(Label.Length > 0 ? Label : FileSystem)} ({Loc.Size(Size)})";
}

/// <summary>Ein physischer Datenträger (\\.\PhysicalDriveN) mit den Laufwerken darauf. <see cref="DataPartitions"/> zählt
/// Partitionen mit Daten (ohne EFI, MSR, Wiederherstellung) – auch solche, die Windows nicht lesen kann; -1, wenn die
/// Partitionstabelle nicht lesbar ist (dann ist unbekannt, was darauf liegt).</summary>
/// <param name="Serial">Seriennummer laut Gerät (leer, wenn es keine meldet)</param>
/// <param name="LayoutId">Kennung der Partitionstabelle: GPT-Datenträger-GUID oder MBR-Signatur (leer bei leeren Datenträgern)</param>
public sealed record DiskInfo(int Number, long Size, string Model, int BusType, bool Removable, List<VolumeInfo> Volumes, int DataPartitions = 0,
                              string Serial = "", string LayoutId = "")
{
    public bool IsUsb => BusType == 7;
    public bool IsVirtual => BusType is 14 or 15;

    /// <summary>Laufwerke, die Windows lesen kann (eingehängt, Dateisystem bekannt – nicht etwa BitLocker-gesperrt).</summary>
    public int ReadableVolumes => Volumes.Count(v => v.Mounts.Count > 0 && v.FileSystem.Length > 0);

    /// <summary>Partitionen mit Daten, die Windows nicht lesen kann (verschlüsselt, Linux, beschädigt …).</summary>
    public int UnreadablePartitions => Math.Max(0, DataPartitions - ReadableVolumes);

    /// <summary>Erkennungsmerkmal, um vor dem Löschen zu prüfen, ob unter der Nummer noch derselbe Datenträger steckt:
    /// neben Größe, Modell und Anschluss auch Seriennummer und Kennung der Partitionstabelle (baugleiche Sticks gleichen
    /// sich sonst in allem).</summary>
    public string Identity => $"{Size}|{Model}|{BusType}|{Serial}|{LayoutId}";

    /// <summary>Kurzform von <see cref="Identity"/> für die Befehlszeile (App → Rettungsprogramm).</summary>
    public string IdentityKey => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Identity)))[..16];

    /// <summary>Ohne Partitionen und Laufwerke: hier geht beim Löschen nichts verloren.</summary>
    public bool IsBlank => DataPartitions == 0 && Volumes.Count == 0;

    public string BusName => BusType switch
    {
        1 => "SCSI", 3 => "ATA", 7 => "USB", 8 => "RAID", 10 => "SAS", 11 => "SATA", 12 => "SD", 13 => "MMC",
        14 or 15 => Loc.T("virtuell", "virtual"), 16 => "Storage Spaces", 17 => "NVMe", _ => "?",
    };

    public string Describe()
    {
        var parts = Volumes.Select(v => v.Describe()).ToList();
        if (UnreadablePartitions > 0) parts.Add(Loc.T($"{UnreadablePartitions} nicht lesbare Partition(en) – verschlüsselt oder fremdes Dateisystem",
                                                      $"{UnreadablePartitions} unreadable partition(s) – encrypted or foreign file system"));
        if (DataPartitions < 0) parts.Add(Loc.T("Partitionstabelle nicht lesbar", "partition table not readable"));
        return $"{Number}: {(Model.Length > 0 ? Model : Loc.T("Datenträger", "Disk"))} – {Loc.Size(Size)}, {BusName}"
               + (parts.Count > 0 ? " – " + string.Join(", ", parts) : DataPartitions == 0 ? Loc.T(" – leer", " – empty") : "");
    }
}

/// <summary>Datenträger und Laufwerke über die Windows-Gerätesteuerung – ohne WMI und ohne sprachabhängige Ausgaben
/// von diskpart, damit es genauso im Rettungssystem (WinRE) läuft. Abfragen ohne Zugriffsrecht, also auch ohne Adminrechte.</summary>
public static unsafe partial class Disks
{
    public static List<DiskInfo> List()
    {
        var volumes = Volumes();
        var disks = new List<DiskInfo>();
        var geometry = stackalloc byte[256];
        for (var n = 0; n < 64; n++)
        {
            using var h = Open($@"\\.\PhysicalDrive{n}");
            if (h.IsInvalid) continue;
            long size = 0;
            if (DeviceIoControl(h, 0x000700A0 /*IOCTL_DISK_GET_DRIVE_GEOMETRY_EX*/, null, 0, geometry, 256, out _, IntPtr.Zero)) size = *(long*)(geometry + 24);
            var (model, bus, removable, serial) = Describe(h);
            var (data, layoutId) = Layout(h);
            disks.Add(new DiskInfo(n, size, model, bus, removable, volumes.Where(v => v.DiskNumbers.Contains(n)).ToList(), data, serial, layoutId));
        }
        return disks;
    }

    /// <summary>Steckt ein zweiter Datenträger mit derselben Erkennung? Dann lässt sich vor dem Löschen nicht sicher sagen,
    /// welcher gemeint war (außer bei leeren Datenträgern, auf denen nichts verloren gehen kann).</summary>
    public static bool Ambiguous(DiskInfo d, IEnumerable<DiskInfo> all) => !d.IsBlank && all.Count(x => x.Identity == d.Identity) > 1;

    private static readonly Guid GptUnused = Guid.Empty;
    private static readonly Guid GptEsp = new("c12a7328-f81f-11d2-ba4b-00a0c93ec93b");
    public static readonly Guid GptMsr = new("e3c9e316-0b5c-4db8-817d-f92df00215ae");
    private static readonly Guid GptRecovery = new("de94bba4-06d1-4d40-a16a-bfd50179d6ac");

    /// <summary>Partitionen mit Daten laut Partitionstabelle (DRIVE_LAYOUT_INFORMATION_EX): ohne leere Einträge, erweiterte
    /// Container, EFI, MSR und Wiederherstellung. -1, wenn die Tabelle nicht lesbar ist.</summary>
    private static (int Data, string LayoutId) Layout(SafeFileHandle h)
    {
        var layout = new byte[48 + 144 * 128];
        fixed (byte* l = layout)
        {
            if (!DeviceIoControl(h, 0x00070050 /*IOCTL_DISK_GET_DRIVE_LAYOUT_EX*/, null, 0, l, (uint)layout.Length, out _, IntPtr.Zero)) return (-1, "");
            var style = *(int*)l;
            var count = Math.Min(*(int*)(l + 4), 128);
            // DRIVE_LAYOUT_INFORMATION_EX @8: GPT { GUID DiskId; … } oder MBR { ULONG Signature; ULONG CheckSum; }
            var id = style switch
            {
                1 => "GPT:" + new Guid(new ReadOnlySpan<byte>(l + 8, 16)).ToString("D"),
                0 => "MBR:" + (*(uint*)(l + 8)).ToString("X8"),
                _ => "",
            };
            var data = 0;
            for (var i = 0; i < count; i++)
            {
                var p = l + 48 + 144 * i; // PARTITION_INFORMATION_EX: PartitionLength @16, Union @32
                if (*(long*)(p + 16) <= 0) continue;
                if (style == 1)
                {
                    var type = new Guid(new ReadOnlySpan<byte>(p + 32, 16));
                    if (type != GptUnused && type != GptEsp && type != GptMsr && type != GptRecovery) data++;
                }
                else if (style == 0)
                {
                    var type = p[32];
                    if (type is not (0x00 or 0x05 or 0x0F or 0x85 or 0x27 or 0xEF)) data++;
                }
            }
            return (data, id);
        }
    }

    private static (string Model, int Bus, bool Removable, string Serial) Describe(SafeFileHandle h)
    {
        var query = stackalloc uint[3] { 0 /*StorageDeviceProperty*/, 0 /*PropertyStandardQuery*/, 0 };
        var buffer = new byte[1024];
        fixed (byte* d = buffer)
        {
            if (!DeviceIoControl(h, 0x002D1400 /*IOCTL_STORAGE_QUERY_PROPERTY*/, query, 12, d, (uint)buffer.Length, out _, IntPtr.Zero)) return ("", 0, false, "");
        }
        // STORAGE_DEVICE_DESCRIPTOR: RemovableMedia @10, VendorIdOffset @12, ProductIdOffset @16, SerialNumberOffset @24, BusType @28
        var vendor = Text(buffer, 12);
        var product = Text(buffer, 16);
        var model = vendor.Length > 0 && !product.StartsWith(vendor, StringComparison.OrdinalIgnoreCase) ? vendor + " " + product : product;
        return (model, BitConverter.ToInt32(buffer, 28), buffer[10] != 0, Text(buffer, 24));
    }

    private static string Text(byte[] buffer, int offsetField)
    {
        var offset = BitConverter.ToInt32(buffer, offsetField);
        if (offset <= 0 || offset >= buffer.Length) return "";
        var end = Array.IndexOf(buffer, (byte)0, offset);
        return Encoding.ASCII.GetString(buffer, offset, (end < 0 ? buffer.Length : end) - offset).Trim();
    }

    /// <summary>Alle Laufwerke mit Einhängepunkten, Bezeichnung und den Datenträgern, auf denen sie liegen.</summary>
    public static List<VolumeInfo> Volumes()
    {
        var list = new List<VolumeInfo>();
        var name = new char[64];
        using var find = FindFirstVolumeW(name, name.Length);
        if (find.IsInvalid) return list;
        do
        {
            var volume = new string(name).TrimEnd('\0');
            var mounts = new List<string>();
            var paths = new char[1024];
            if (GetVolumePathNamesForVolumeNameW(volume, paths, paths.Length, out _))
                mounts.AddRange(new string(paths).Split('\0', StringSplitOptions.RemoveEmptyEntries));
            var label = new char[261];
            var fs = new char[261];
            var hasInfo = GetVolumeInformationW(volume, label, label.Length, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, fs, fs.Length);
            GetDiskFreeSpaceExW(volume, out _, out var total, out _);
            list.Add(new VolumeInfo(volume, mounts, hasInfo ? new string(label).TrimEnd('\0') : "", hasInfo ? new string(fs).TrimEnd('\0') : "",
                                    (long)total, DisksOfVolume(volume)));
        }
        while (FindNextVolumeW(find, name, name.Length));
        return list;
    }

    private static int[] DisksOfVolume(string volume)
    {
        using var h = Open(volume.TrimEnd('\\'));
        if (h.IsInvalid) return [];
        var buffer = stackalloc byte[8 + 24 * 32];
        if (!DeviceIoControl(h, 0x00560000 /*IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS*/, null, 0, buffer, 8 + 24 * 32, out _, IntPtr.Zero)) return [];
        var count = Math.Min(*(uint*)buffer, 32u);
        var disks = new int[count];
        for (var i = 0; i < count; i++) disks[i] = *(int*)(buffer + 8 + 24 * i); // DISK_EXTENT { DiskNumber; StartingOffset; ExtentLength }
        return disks;
    }

    /// <summary>Datenträger, auf denen ein Pfad liegt (leer bei Netzwerkpfaden oder der RAM-Disk des Rettungssystems).</summary>
    public static int[] DisksOf(string path) => FileOps.VolumeOf(path) is { } v ? DisksOfVolume(v.Volume) : [];

    /// <summary>Startet dieser PC per UEFI (sonst klassisches BIOS)?</summary>
    public static bool IsUefi() => GetFirmwareType(out var type) && type == 2;

    /// <summary>Freie Laufwerksbuchstaben, bevorzugt vom Ende des Alphabets.</summary>
    public static List<char> FreeLetters()
    {
        var used = GetLogicalDrives();
        return "WVUTSRQPONMLKJIHGF".Where(c => (used & (1u << (c - 'A'))) == 0).ToList();
    }

    /// <summary>Kennung einer Partition, wie Windows sie unter HKLM\SYSTEM\MountedDevices zu „\DosDevices\C:“ ablegt:
    /// bei GPT „DMIO:ID:“ und die Partitions-GUID, bei MBR die Datenträgersignatur und der Startversatz.</summary>
    public static byte[]? MountedDevicesId(string volumeRoot)
    {
        using var h = Open(@"\\.\" + volumeRoot.TrimEnd('\\'));
        if (h.IsInvalid) return null;
        var info = stackalloc byte[144];
        if (!DeviceIoControl(h, 0x00070048 /*IOCTL_DISK_GET_PARTITION_INFO_EX*/, null, 0, info, 144, out _, IntPtr.Zero)) return null;
        var style = *(int*)info;
        if (style == 1) // GPT: PARTITION_INFORMATION_GPT ab Versatz 32, PartitionId bei 48
            return [.. "DMIO:ID:"u8, .. new ReadOnlySpan<byte>(info + 48, 16)];
        if (style != 0) return null;
        var start = *(long*)(info + 8);
        var disks = DisksOfVolume(FileOps.VolumeOf(volumeRoot)?.Volume ?? "");
        if (disks.Length != 1) return null;
        using var disk = Open($@"\\.\PhysicalDrive{disks[0]}");
        var layout = new byte[48 + 144 * 128];
        fixed (byte* l = layout)
        {
            if (!DeviceIoControl(disk, 0x00070050 /*IOCTL_DISK_GET_DRIVE_LAYOUT_EX*/, null, 0, l, (uint)layout.Length, out _, IntPtr.Zero)) return null;
            var signature = *(uint*)(l + 8);
            return [.. BitConverter.GetBytes(signature), .. BitConverter.GetBytes(start)];
        }
    }

    private static readonly Guid GptBasicData = new("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7");

    /// <summary>Partitionen eines GPT-Datenträgers in Tabellenreihenfolge: Nummer (wie bei diskpart), Typ und Kennung.</summary>
    public static List<(int Number, Guid Type, Guid Id)> GptPartitions(int disk)
    {
        var list = new List<(int, Guid, Guid)>();
        using var h = Open($@"\\.\PhysicalDrive{disk}");
        if (h.IsInvalid) return list;
        var layout = new byte[48 + 144 * 128];
        fixed (byte* l = layout)
        {
            if (!DeviceIoControl(h, 0x00070050, null, 0, l, (uint)layout.Length, out _, IntPtr.Zero) || *(int*)l != 1) return list;
            var count = Math.Min(*(int*)(l + 4), 128);
            for (var i = 0; i < count; i++)
            {
                var p = l + 48 + 144 * i;
                list.Add((*(int*)(p + 24), new Guid(new ReadOnlySpan<byte>(p + 32, 16)), new Guid(new ReadOnlySpan<byte>(p + 48, 16))));
            }
        }
        return list;
    }

    /// <summary>Partitions-GUIDs aller GPT-Partitionen aller Datenträger (um doppelte Kennungen zu vermeiden).</summary>
    public static List<(int Disk, Guid Id)> GptPartitionIds()
    {
        var ids = new List<(int, Guid)>();
        for (var n = 0; n < 64; n++)
        {
            using var h = Open($@"\\.\PhysicalDrive{n}");
            if (h.IsInvalid) continue;
            var layout = new byte[48 + 144 * 128];
            fixed (byte* l = layout)
            {
                if (!DeviceIoControl(h, 0x00070050, null, 0, l, (uint)layout.Length, out _, IntPtr.Zero) || *(int*)l != 1) continue;
                var count = Math.Min(*(int*)(l + 4), 128);
                for (var i = 0; i < count; i++) ids.Add((n, new Guid(new ReadOnlySpan<byte>(l + 48 + 144 * i + 48, 16))));
            }
        }
        return ids;
    }

    /// <summary>MBR-Datenträgersignaturen aller Datenträger.</summary>
    public static List<(int Disk, uint Signature)> MbrSignatures()
    {
        var list = new List<(int, uint)>();
        for (var n = 0; n < 64; n++)
        {
            using var h = Open($@"\\.\PhysicalDrive{n}");
            if (h.IsInvalid) continue;
            var big = new byte[48 + 144 * 128];
            fixed (byte* l = big)
                if (DeviceIoControl(h, 0x00070050, null, 0, l, (uint)big.Length, out _, IntPtr.Zero) && *(int*)l == 0) list.Add((n, *(uint*)(l + 8)));
        }
        return list;
    }

    /// <summary>Gibt der größten Daten-Partition eines GPT-Datenträgers die gewünschte Partitions-GUID (wie die alte
    /// Windows-Partition): Windows erkennt sie dann über HKLM\SYSTEM\MountedDevices als sein bisheriges C: wieder, samt
    /// Volume-Kennung – ganz ohne Eingriff in die Registry. Vor dem Formatieren aufrufen. Braucht Adminrechte.
    /// Gibt die Nummer der Partition zurück (für „select partition“).</summary>
    public static int SetGptPartitionId(int disk, Guid id)
    {
        using var h = CreateFileW($@"\\.\PhysicalDrive{disk}", 0xC0000000 /*GENERIC_READ|WRITE*/, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (h.IsInvalid) throw new IOException(Loc.T($"Datenträger {disk} nicht beschreibbar.", $"Disk {disk} not writable."), new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
        var layout = new byte[48 + 144 * 128];
        fixed (byte* l = layout)
        {
            if (!DeviceIoControl(h, 0x00070050, null, 0, l, (uint)layout.Length, out _, IntPtr.Zero)) throw new IOException("IOCTL_DISK_GET_DRIVE_LAYOUT_EX", new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
            if (*(int*)l != 1) throw new InvalidOperationException(Loc.T("Kein GPT-Datenträger.", "Not a GPT disk."));
            var count = Math.Min(*(int*)(l + 4), 128);
            int target = -1;
            long largest = 0;
            for (var i = 0; i < count; i++)
            {
                var p = l + 48 + 144 * i;
                if (new Guid(new ReadOnlySpan<byte>(p + 32, 16)) == GptBasicData && *(long*)(p + 16) > largest) { largest = *(long*)(p + 16); target = i; }
            }
            if (target < 0) throw new InvalidOperationException(Loc.T("Keine Daten-Partition gefunden.", "No data partition found."));
            for (var i = 0; i < count; i++) l[48 + 144 * i + 28] = 1; // RewritePartition
            id.TryWriteBytes(new Span<byte>(l + 48 + 144 * target + 48, 16));
            if (!DeviceIoControl(h, 0x0007C054 /*IOCTL_DISK_SET_DRIVE_LAYOUT_EX*/, l, (uint)(48 + 144 * count), null, 0, out _, IntPtr.Zero))
                throw new IOException("IOCTL_DISK_SET_DRIVE_LAYOUT_EX", new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
            DeviceIoControl(h, 0x00070140 /*IOCTL_DISK_UPDATE_PROPERTIES*/, null, 0, null, 0, out _, IntPtr.Zero);
        }
        var number = GptPartitions(disk).FirstOrDefault(p => p.Id == id).Number;
        return number > 0 ? number : throw new IOException(Loc.T("Die geänderte Partitionskennung ist nicht angekommen.", "The changed partition ID did not take effect."));
    }

    private static SafeFileHandle Open(string device) => CreateFileW(device, 0, 3 /*FILE_SHARE_READ|WRITE*/, IntPtr.Zero, 3 /*OPEN_EXISTING*/, 0, IntPtr.Zero);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle handle, uint code, void* input, uint inputSize, void* output, uint outputSize, out uint returned, IntPtr overlapped);

    [LibraryImport("kernel32.dll", EntryPoint = "FindFirstVolumeW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFindVolumeHandle FindFirstVolumeW([Out] char[] name, int length);

    [LibraryImport("kernel32.dll", EntryPoint = "FindNextVolumeW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindNextVolumeW(SafeFindVolumeHandle find, [Out] char[] name, int length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindVolumeClose(IntPtr find);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumePathNamesForVolumeNameW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumePathNamesForVolumeNameW(string volume, [Out] char[] names, int length, out int needed);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeInformationW(string root, [Out] char[] label, int labelLength, IntPtr serial, IntPtr maxComponent, IntPtr flags, [Out] char[] fileSystem, int fileSystemLength);

    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceExW(string dir, out ulong freeForCaller, out ulong total, out ulong totalFree);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetLogicalDrives();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFirmwareType(out int type);

    private sealed class SafeFindVolumeHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => FindVolumeClose(handle);
    }
}
