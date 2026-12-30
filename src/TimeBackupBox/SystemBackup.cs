using System.Diagnostics;
using System.IO;
using TimeBackupBox.Core;

namespace TimeBackupBox;

/// <summary>Verbindung der Oberfläche zum Systemdienst: Aufgabe finden und starten, Status lesen, Stopp anfordern.
/// Die Aufgabe gibt es nur in der installierten Fassung (der Installer legt sie mit Adminrechten an).</summary>
internal static class SystemBackup
{
    public const string TaskName = "TimeBackupBox Engine";
    private static bool? _available;

    public static string DataDir => Paths.SystemDataDir;
    public static string LogPath => Path.Combine(SystemRunner.EngineDir(DataDir), "log.txt");

    /// <summary>Ist die Aufgabe eingerichtet (also TimeBackupBox installiert)? In der Entwickler-Instanz nie (außer mit
    /// TIMEBACKUPBOX_DEV_SYSTEM=1): sie soll weder den installierten Dienst starten noch seine Einstellungen schreiben.</summary>
    public static bool Available => _available ??= Paths.SystemFunctionsAllowed && Schtasks($"/Query /TN \"{TaskName}\"") == 0;

    /// <summary>Startet einen Lauf; false, wenn die Aufgabe sich nicht starten ließ.</summary>
    public static bool Start()
    {
        if (!Available) return false;
        try { File.Delete(SystemRunner.StopPath(DataDir)); } catch { }
        return Schtasks($"/Run /TN \"{TaskName}\"") == 0;
    }

    public static void Stop()
    {
        try { File.WriteAllText(SystemRunner.StopPath(DataDir), ""); }
        catch (Exception ex) { Log.Write(Loc.T("Stopp der Systemsicherung nicht angefordert: ", "System backup stop not requested: ") + ex.Message); }
    }

    public static EngineStatus? ReadStatus() => Json.Read<EngineStatus>(SystemRunner.StatusPath(DataDir), quiet: true);

    private static int Schtasks(string arguments)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), arguments)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            })!;
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            return p.WaitForExit(15000) ? p.ExitCode : -1;
        }
        catch { return -1; }
    }
}
