using System.IO.Compression;
using System.Text;

namespace TimeBackupBox.Core;

public enum MetaKind : byte { Directory = 1, File = 2, ReparseDirectory = 3, ReparseFile = 4 }

/// <summary>Ein Eintrag der Systemdaten. <see cref="Path"/> ist relativ zur Backup-Wurzel („C\Windows\System32\…“),
/// <see cref="SecurityId"/> verweist in die Berechtigungstabelle (-1 = unbekannt), <see cref="Reparse"/> ist bei
/// Verknüpfungspunkten der vollständige REPARSE_DATA_BUFFER, so wie FSCTL_SET_REPARSE_POINT ihn wieder setzt,
/// <see cref="ShortName"/> der kurze 8.3-Name (etwa „PROGRA~1“), falls NTFS einen angelegt hatte.</summary>
public sealed record MetaEntry(string Path, MetaKind Kind, FileAttributes Attributes, int SecurityId, byte[]? Reparse = null, string? ShortName = null);

/// <summary>Systemdaten eines Backups, die ein normaler Ordner nicht tragen kann: Berechtigungen (Besitzer, Gruppe,
/// DACL, SACL), die ursprünglichen Attribute (die Backup-Dateien selbst sind schreibgeschützt), Verknüpfungspunkte
/// (Junctions, Symlinks, App-Aliase) und kurze 8.3-Namen. Hardlinks innerhalb von Windows brauchen keinen Eintrag: sie
/// sind im Backup selbst wieder Hardlinks. Liegt als system.tbbmeta in der Backup-Wurzel und steht für sich – jedes Backup
/// bleibt einzeln vollständig, auch wenn ältere gelöscht werden.
/// Format: „TBBMETA2“, dann Deflate: Einträge (Art, Pfad, Attribute, Berechtigungs-Nr.+1, Reparse-Länge, Reparse, Kurzname),
/// Ende-Kennung 0, Berechtigungstabelle. „TBBMETA1“ (1.4) hatte noch keine Kurznamen und wird weiter gelesen.</summary>
public sealed class MetadataWriter : IDisposable
{
    public const string FileName = "system.tbbmeta";
    private static readonly byte[] Magic = "TBBMETA2"u8.ToArray();
    private static readonly byte[] MagicV1 = "TBBMETA1"u8.ToArray();

    private readonly string _path, _temp;
    private readonly FileStream _file;
    private readonly DeflateStream _zip;
    private readonly BinaryWriter _w;
    private readonly Dictionary<byte[], int> _ids = new(ByteArrayComparer.Instance);
    private readonly List<byte[]> _security = [];
    private bool _done;

    public long Entries { get; private set; }

    public MetadataWriter(string backupRoot)
    {
        _path = System.IO.Path.Combine(backupRoot, FileName);
        _temp = _path + ".tmp";
        _file = new FileStream(_temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        _file.Write(Magic);
        _zip = new DeflateStream(_file, CompressionLevel.Optimal, leaveOpen: true);
        _w = new BinaryWriter(_zip, Encoding.UTF8, leaveOpen: true);
    }

    /// <summary>Nummer einer Berechtigung; gleiche Berechtigungen (bei Windows-Dateien die Regel) stehen nur einmal da.</summary>
    public int SecurityId(byte[]? descriptor)
    {
        if (descriptor == null) return -1;
        if (!_ids.TryGetValue(descriptor, out var id))
        {
            id = _security.Count;
            _security.Add(descriptor);
            _ids[descriptor] = id;
        }
        return id;
    }

    public void Add(MetaEntry e)
    {
        _w.Write((byte)e.Kind);
        _w.Write(e.Path);
        _w.Write((uint)e.Attributes);
        _w.Write7BitEncodedInt(e.SecurityId + 1);
        var reparse = e.Reparse ?? [];
        _w.Write7BitEncodedInt(reparse.Length);
        _w.Write(reparse);
        _w.Write(e.ShortName ?? "");
        Entries++;
    }

    /// <summary>Schließt ab (Ende-Kennung, Berechtigungstabelle) und legt die Datei unter dem endgültigen Namen ab.
    /// Gibt ihre Größe zurück.</summary>
    public long Complete()
    {
        _w.Write((byte)0);
        _w.Write7BitEncodedInt(_security.Count);
        foreach (var s in _security)
        {
            _w.Write7BitEncodedInt(s.Length);
            _w.Write(s);
        }
        Close();
        File.Move(_temp, _path, true);
        _done = true;
        return new FileInfo(_path).Length;
    }

    private void Close()
    {
        _w.Dispose();
        _zip.Dispose();
        _file.Dispose();
    }

    public void Dispose()
    {
        if (_done) return;
        _done = true;
        Close();
        try { File.Delete(_temp); } catch { }
    }

    /// <summary>Liest die Systemdaten eines Backups (beide Fassungen des Formats). Streng: eine abgeschnittene oder
    /// beschädigte Datei ergibt eine <see cref="InvalidDataException"/>, nie stillschweigend weniger Einträge.</summary>
    public static (List<MetaEntry> Entries, List<byte[]> Security) Read(string file)
    {
        try { return ReadCore(file); }
        catch (Exception ex) when (ex is EndOfStreamException or ArgumentOutOfRangeException or FormatException or OverflowException)
        {
            throw new InvalidDataException(Loc.T($"Systemdaten unvollständig oder beschädigt: {file}", $"System data incomplete or damaged: {file}"), ex);
        }
    }

    private static byte[] ReadExactly(BinaryReader r, int length)
    {
        var bytes = r.ReadBytes(length);
        if (bytes.Length != length) throw new EndOfStreamException();
        return bytes;
    }

    private static (List<MetaEntry> Entries, List<byte[]> Security) ReadCore(string file)
    {
        using var f = File.OpenRead(file);
        var magic = new byte[Magic.Length];
        f.ReadExactly(magic);
        var v2 = magic.AsSpan().SequenceEqual(Magic);
        if (!v2 && !magic.AsSpan().SequenceEqual(MagicV1)) throw new InvalidDataException(Loc.T($"Keine Systemdaten: {file}", $"Not system data: {file}"));
        using var zip = new DeflateStream(f, CompressionMode.Decompress);
        using var r = new BinaryReader(zip, Encoding.UTF8);
        var entries = new List<MetaEntry>();
        for (byte kind; (kind = r.ReadByte()) != 0;)
        {
            if (kind > (byte)MetaKind.ReparseFile) throw new InvalidDataException(Loc.T($"Systemdaten beschädigt (Eintragsart {kind}): {file}", $"System data damaged (entry kind {kind}): {file}"));
            var path = r.ReadString();
            var attributes = (FileAttributes)r.ReadUInt32();
            var security = r.Read7BitEncodedInt() - 1;
            var length = r.Read7BitEncodedInt();
            var reparse = length > 0 ? ReadExactly(r, length) : null;
            var shortName = v2 ? r.ReadString() : "";
            entries.Add(new MetaEntry(path, (MetaKind)kind, attributes, security, reparse, shortName.Length > 0 ? shortName : null));
        }
        var count = r.Read7BitEncodedInt();
        if (count < 0) throw new InvalidDataException(Loc.T($"Systemdaten beschädigt: {file}", $"System data damaged: {file}"));
        var table = new List<byte[]>(Math.Min(count, 1 << 16));
        for (var i = 0; i < count; i++) table.Add(ReadExactly(r, r.Read7BitEncodedInt()));
        if (entries.Any(e => e.SecurityId >= count || e.SecurityId < -1))
            throw new InvalidDataException(Loc.T($"Systemdaten beschädigt (Berechtigungstabelle passt nicht): {file}", $"System data damaged (permission table does not match): {file}"));
        return (entries, table);
    }

    private sealed class ByteArrayComparer : IEqualityComparer<byte[]>
    {
        public static readonly ByteArrayComparer Instance = new();
        public bool Equals(byte[]? a, byte[]? b) => a.AsSpan().SequenceEqual(b);
        public int GetHashCode(byte[] obj)
        {
            var h = new HashCode();
            h.AddBytes(obj);
            return h.ToHashCode();
        }
    }
}
