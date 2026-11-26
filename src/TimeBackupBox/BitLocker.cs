using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using TimeBackupBox.Core;

namespace TimeBackupBox;

public enum BitLockerState { Unknown, NotAvailable, Off, On, Encrypting, Decrypting, Suspended, Locked }

/// <summary>Optionale BitLocker-Verschlüsselung des Backup-Volumes. TimeBackupBox verschlüsselt nicht selbst, sondern ruft dieselben
/// Windows-Befehle auf wie das Kontextmenü des Explorers („BitLocker aktivieren“, „Laufwerk entsperren“). Der Zustand wird
/// ohne Administratorrechte über die Shell-Eigenschaft System.Volume.BitLockerProtection gelesen.</summary>
internal static class BitLocker
{
    /// <summary>Laufwerkswurzel des Ziels („D:\“) oder null bei Netzwerkpfaden.</summary>
    public static string? DriveOf(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.StartsWith(@"\\")) return null;
        var root = Path.GetPathRoot(path);
        return root is { Length: >= 2 } && root[1] == ':' ? root[..2].ToUpperInvariant() + "\\" : null;
    }

    public static BitLockerState State(string? drive)
    {
        if (drive == null) return BitLockerState.NotAvailable;
        try
        {
            var type = Type.GetTypeFromProgID("Shell.Application");
            if (type == null) return BitLockerState.Unknown;
            var shell = Activator.CreateInstance(type)!;
            var computer = Invoke(shell, "NameSpace", 17); // ssfDRIVES = „Dieser PC“
            var item = computer == null ? null : Invoke(computer, "ParseName", drive.TrimEnd('\\'));
            var value = item == null ? null : Invoke(item, "ExtendedProperty", "System.Volume.BitLockerProtection");
            if (value == null) return BitLockerState.NotAvailable;
            return Convert.ToInt32(value) switch
            {
                1 => BitLockerState.On,
                2 => BitLockerState.Off,
                3 => BitLockerState.Encrypting,
                4 => BitLockerState.Decrypting,
                5 => BitLockerState.Suspended,
                6 => BitLockerState.Locked,
                7 or 8 => BitLockerState.Encrypting, // Verschlüsselung angehalten
                _ => BitLockerState.NotAvailable,
            };
        }
        catch (Exception ex)
        {
            Log.Write(Loc.T("BitLocker-Zustand: ", "BitLocker state: ") + ex.Message);
            return BitLockerState.Unknown;
        }
    }

    private static object? Invoke(object target, string method, params object[] args) =>
        target.GetType().InvokeMember(method, BindingFlags.InvokeMethod, null, target, args);

    public static string Describe(BitLockerState s) => s switch
    {
        BitLockerState.On => Loc.T("Verschlüsselt mit BitLocker", "Encrypted with BitLocker"),
        BitLockerState.Off => Loc.T("Nicht verschlüsselt", "Not encrypted"),
        BitLockerState.Encrypting => Loc.T("BitLocker verschlüsselt gerade …", "BitLocker is encrypting…"),
        BitLockerState.Decrypting => Loc.T("BitLocker entschlüsselt gerade …", "BitLocker is decrypting…"),
        BitLockerState.Suspended => Loc.T("BitLocker angehalten – Daten liegen ungeschützt", "BitLocker suspended – data is unprotected"),
        BitLockerState.Locked => Loc.T("Mit BitLocker gesperrt", "Locked by BitLocker"),
        _ => "",
    };

    /// <summary>Startet den Windows-Assistenten „BitLocker aktivieren“ (fragt selbst nach Administratorrechten).</summary>
    public static bool Encrypt(string drive) => Verb(drive, "encrypt-bde-elev");
    /// <summary>Windows-Dialog zum Entsperren (Passwort).</summary>
    public static bool Unlock(string drive) => Verb(drive, "unlock-bde");
    /// <summary>BitLocker-Verwaltung in der Systemsteuerung (Passwort ändern, automatisch entsperren, ausschalten).</summary>
    public static bool Manage(string drive) => Verb(drive, "manage-bde");

    private static bool Verb(string drive, string verb)
    {
        try
        {
            Process.Start(new ProcessStartInfo(drive) { UseShellExecute = true, Verb = verb });
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return true; } // UAC-Abfrage abgelehnt
        catch (Exception ex)
        {
            Log.Write($"BitLocker ({verb}, {drive}): {ex.Message}");
            if (verb == "manage-bde")
            {
                try { Process.Start(new ProcessStartInfo("control.exe", "/name Microsoft.BitLockerDriveEncryption") { UseShellExecute = true }); return true; }
                catch { }
            }
            return false;
        }
    }
}
