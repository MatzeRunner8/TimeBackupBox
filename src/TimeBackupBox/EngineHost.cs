using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using TimeBackupBox.Core;

namespace TimeBackupBox;

/// <summary>„TimeBackupBox.exe --engine“: ein Lauf der Systemsicherung ohne Oberfläche. Wird von der geplanten Aufgabe
/// „TimeBackupBox Engine“ als SYSTEM gestartet (die der Installer anlegt und jeder angemeldete Benutzer auslösen darf).
/// Einstellungen liegen in %ProgramData%\TimeBackupBox, Status, Protokoll und Schattenkopie-Liste im geschützten
/// Unterordner „engine“.</summary>
internal static class EngineHost
{
    public static int Run()
    {
        var settingsDir = Paths.SystemDataDir;
        var engineDir = SystemRunner.EngineDir(settingsDir);
        try { SecureFolders(settingsDir, engineDir); }
        catch { return 4; } // in einen fremden Ordner wird nichts geschrieben, auch kein Protokoll
        Paths.Override = engineDir; // Protokoll und eigener Datenordner (der damit auch vom Backup ausgeschlossen ist)
        using var mutex = new Mutex(true, @"Global\TimeBackupBox.Engine", out var first);
        if (!first)
        {
            Log.Write(Loc.T("Systemsicherung läuft schon – zweiter Start ignoriert.", "System backup already running – second start ignored."));
            return 3;
        }
        Log.Write($"— TimeBackupBox {App.Version} (Build {App.Build}) — " + Loc.T("Systemsicherung als ", "system backup as ") + Environment.UserName);
        try
        {
            var vss = new VssSnapshotProvider(Path.Combine(engineDir, SystemRunner.SnapshotRegistry));
            // Die Vorarbeiten können dauern (reagentc bis zu zweimal 2 Minuten): erst melden, dann arbeiten.
            var result = SystemRunner.Run(settingsDir, vss, beforeBackup: () =>
            {
                EnableWinReAfterRestore();
                vss.CleanupLeftovers();
            });
            return result.Success ? 0 : result.Cancelled ? 2 : 1;
        }
        catch (Exception ex)
        {
            Log.Write(Loc.T("Systemsicherung abgebrochen: ", "System backup aborted: ") + ex);
            return 1;
        }
    }

    /// <summary>Nach einer Wiederherstellung vom Rettungsstick liegt das WinRE-Abbild in C:\Windows\System32\Recovery,
    /// eingeschaltet werden kann es aber nur im laufenden Windows – das übernimmt der erste Lauf des Dienstes.</summary>
    private static void EnableWinReAfterRestore()
    {
        var marker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Logs\TimeBackupBox", SystemRunner.WinReMarker);
        var recovery = Path.Combine(Environment.SystemDirectory, "Recovery");
        if (!File.Exists(marker) || !File.Exists(Path.Combine(recovery, "Winre.wim"))) return;
        try
        {
            var (code, output) = ReAgent("/enable");
            if (code != 0)
            {
                // Ohne gültige Einstellung erst das Abbild anmelden, dann einschalten.
                ReAgent($"/setreimage /path \"{recovery}\"");
                (code, output) = ReAgent("/enable");
            }
            if (code == 0) File.Delete(marker);
            Log.Write(code == 0 ? Loc.T("Windows-Wiederherstellung (WinRE) nach der Wiederherstellung wieder eingeschaltet.", "Windows Recovery (WinRE) turned back on after the restore.")
                                : Loc.T($"WinRE ließ sich nicht einschalten (reagentc {code}): ", $"WinRE could not be turned on (reagentc {code}): ") + output.Trim());
        }
        catch (Exception ex) { Log.Write("reagentc: " + ex.Message); }
    }

    private static (int Code, string Output) ReAgent(string arguments)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "reagentc.exe"), arguments)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(120000);
        return (p.ExitCode, output);
    }

    /// <summary>Der Dienst schreibt mit Systemrechten nur in Ordner, die SYSTEM, den Administratoren oder TrustedInstaller
    /// gehören und keine Verknüpfungspunkte sind – sonst könnte ein Benutzer ihm einen eigenen Ordner unterschieben (den
    /// Installer legt beide geschützt an). Fehlt einer, legt der Dienst ihn selbst geschützt an.</summary>
    private static void SecureFolders(string settingsDir, string engineDir)
    {
        foreach (var dir in new[] { settingsDir, engineDir })
        {
            if (!Directory.Exists(dir))
            {
                var security = new DirectorySecurity();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                const InheritanceFlags all = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
                foreach (var (sid, rights) in new[] { (WellKnownSidType.LocalSystemSid, FileSystemRights.FullControl), (WellKnownSidType.BuiltinAdministratorsSid, FileSystemRights.FullControl), (WellKnownSidType.BuiltinUsersSid, FileSystemRights.ReadAndExecute) })
                    security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), rights, all, PropagationFlags.None, AccessControlType.Allow));
                new DirectoryInfo(dir).Create(security);
            }
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) throw new IOException("reparse point: " + dir);
            var owner = (SecurityIdentifier)new DirectoryInfo(dir).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier))!;
            if (!(owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)
                  || owner.Value == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464" /*TrustedInstaller*/))
                throw new UnauthorizedAccessException("untrusted owner of " + dir + ": " + owner.Value);
        }
    }
}
