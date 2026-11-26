// TimeBackupBox-Setup: Installer.
// Bewusst für das .NET Framework 4.x geschrieben (C# 5, übersetzt mit dem in Windows mitgelieferten csc.exe): das ist auf
// jedem Windows 10/11 vorhanden, der Installer braucht also nichts vorab. Er bringt die eigenständige TimeBackupBox.exe
// (samt .NET) als Ressource mit.
//
// Installiert wird für alle Benutzer nach C:\Program Files\TimeBackupBox, denn die Systemsicherung (ganzes Laufwerk C: aus
// einer Schattenkopie) braucht einen Dienst mit Systemrechten: die geplante Aufgabe „TimeBackupBox Engine“, die als SYSTEM
// läuft und die jeder angemeldete Benutzer auslösen darf, dazu den geschützten Ordner %ProgramData%\TimeBackupBox.
// Der Installer selbst startet ohne Adminrechte (Fenster und alles, was nur den angemeldeten Benutzer betrifft) und ruft
// sich für den Teil, der den ganzen PC betrifft, einmal erhöht auf („/machine …“, eine UAC-Abfrage). So startet er die App
// am Ende auch wieder als normaler Benutzer. Eine frühere Installation nur für den Benutzer (bis 1.3, unter
// %LOCALAPPDATA%\Programs) wird übernommen und entfernt. Backups auf dem Backup-Volume fasst er nie an.
// Aufruf: TimeBackupBox-Setup.exe [/quiet] · TimeBackupBox-Setup.exe /uninstall [/quiet]
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("TimeBackupBox Setup")]
[assembly: AssemblyProduct("TimeBackupBox")]
[assembly: AssemblyCompany("justbox")]

namespace TimeBackupBoxSetup
{
    /// <summary>Deutsch oder Englisch, wie die App.</summary>
    internal static class L
    {
        public static readonly bool German = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "de";
        public static string T(string de, string en) { return German ? de : en; }
        public static string F(string de, string en, params object[] args) { return string.Format(CultureInfo.CurrentCulture, T(de, en), args); }
    }

    /// <summary>Befehlszeile: Schalter („/quiet“, „-quiet“) und Schalter mit Wert („/owner S-1-5-…“).</summary>
    internal static class Args
    {
        static bool IsSwitch(string a, string name)
        {
            return (a.StartsWith("/") || a.StartsWith("-")) && a.Trim().TrimStart('/', '-').Equals(name, StringComparison.OrdinalIgnoreCase);
        }

        public static bool Has(string[] args, string name) { return args.Any(a => IsSwitch(a, name)); }

        public static string Value(string[] args, string name)
        {
            for (var i = 0; i < args.Length - 1; i++)
                if (IsSwitch(args[i], name)) return args[i + 1];
            return null;
        }

        public static string Join(IEnumerable<string> args)
        {
            return string.Join(" ", args.Select(a => a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '"' }) < 0 ? a : "\"" + a.Replace("\"", "\\\"") + "\""));
        }
    }

    /// <summary>Dunkles Design wie die App, wenn Windows auf „Dunkel“ steht (Windows Forms kann das nicht von selbst).</summary>
    internal static class Theme
    {
        public static readonly bool Dark = Detect();
        static readonly Color Back = Color.FromArgb(32, 32, 32), Fore = Color.FromArgb(240, 240, 240), Dim = Color.FromArgb(170, 170, 170);
        static readonly Color ButtonBack = Color.FromArgb(55, 55, 55), ButtonBorder = Color.FromArgb(95, 95, 95);

        static bool Detect()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    var v = k == null ? null : k.GetValue("AppsUseLightTheme");
                    return v is int && (int)v == 0;
                }
            }
            catch { return false; }
        }

        public static void Apply(Control root, Control dimmed)
        {
            root.BackColor = Back;
            root.ForeColor = Fore;
            foreach (Control c in All(root))
            {
                var b = c as Button;
                if (b != null)
                {
                    b.FlatStyle = FlatStyle.Flat;
                    b.BackColor = ButtonBack;
                    b.ForeColor = Fore;
                    b.FlatAppearance.BorderColor = ButtonBorder;
                    b.UseVisualStyleBackColor = false;
                }
                else if (!(c is ProgressBar)) { c.BackColor = Back; c.ForeColor = c == dimmed ? Dim : Fore; }
            }
        }

        static IEnumerable<Control> All(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                yield return c;
                foreach (var d in All(c)) yield return d;
            }
        }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

        /// <summary>Dunkle Titelleiste (DWMWA_USE_IMMERSIVE_DARK_MODE, Windows 10 20H1 und neuer).</summary>
        public static void DarkTitleBar(IntPtr hwnd)
        {
            var on = 1;
            try { DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)); } catch { }
        }

        /// <summary>Schild-Symbol „braucht Adminrechte“ (BCM_SETSHIELD; wirkt nur mit FlatStyle.System).</summary>
        public static void Shield(Button b) { SendMessage(b.Handle, 0x160C, IntPtr.Zero, new IntPtr(1)); }
    }

    internal sealed class Options
    {
        public bool StartMenu = true;
        public bool Desktop;
        public bool Launch = true;
    }

    internal static class Installer
    {
        public const string AppName = "TimeBackupBox";
        public const string TaskName = "TimeBackupBox Engine";
        const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\TimeBackupBox";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string EngineMutex = @"Global\TimeBackupBox.Engine";

        static string ProgramFiles
        {
            get
            {
                var p = Environment.GetEnvironmentVariable("ProgramW6432");
                return string.IsNullOrEmpty(p) ? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) : p;
            }
        }

        public static readonly string InstallDir = Path.Combine(ProgramFiles, AppName);
        public static string AppExe { get { return Path.Combine(InstallDir, "TimeBackupBox.exe"); } }
        /// <summary>Rettungsprogramm: erstellt den Rettungsstick und läuft später auf ihm.</summary>
        static string RescueExe { get { return Path.Combine(InstallDir, "TimeBackupBox-Rescue.exe"); } }
        public static string SetupCopy { get { return Path.Combine(InstallDir, "TimeBackupBox-Setup.exe"); } }
        /// <summary>Hierhin entpackt die Systemsicherung ihre .NET-Laufzeit (nur Administratoren dürfen hier schreiben).</summary>
        static string RuntimeDir { get { return Path.Combine(InstallDir, "runtime"); } }
        public static string StartMenuLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "TimeBackupBox.lnk"); } }
        public static string DesktopLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "TimeBackupBox.lnk"); } }
        /// <summary>Einstellungen der Systemsicherung; darin „engine“ für Status, Protokoll und Schattenkopien des Dienstes.</summary>
        public static string SystemDataDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AppName); } }
        static string EngineDir { get { return Path.Combine(SystemDataDir, "engine"); } }
        /// <summary>Einstellungen und Protokoll der App für den angemeldeten Benutzer.</summary>
        public static string DataDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppName); } }
        /// <summary>Frühere Installation nur für den Benutzer (bis Version 1.3).</summary>
        static string LegacyDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\TimeBackupBox"); } }
        static string LegacyExe { get { return Path.Combine(LegacyDir, "TimeBackupBox.exe"); } }
        static string LegacyStartMenuLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "TimeBackupBox.lnk"); } }
        /// <summary>Hier entpackt die eigenständige .exe beim ersten Start ihre .NET-Laufzeit (nur Zwischenspeicher).</summary>
        static string ExtractDir { get { return Path.Combine(Path.GetTempPath(), @".net\TimeBackupBox"); } }
        public static string Self { get { return Assembly.GetExecutingAssembly().Location; } }
        static string System32(string exe) { return Path.Combine(Environment.SystemDirectory, exe); }
        /// <summary>Fenster, vor dem die UAC-Abfrage erscheint.</summary>
        public static IntPtr OwnerWindow;

        // ------------------------------------------------------------------ Prüfungen

        public static string ArchitectureProblem()
        {
            var arch = Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432") ?? Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") ?? "";
            return arch.Equals("AMD64", StringComparison.OrdinalIgnoreCase) ? null
                : L.F("TimeBackupBox läuft nur auf Windows x64 (dieser PC: {0}).", "TimeBackupBox runs on Windows x64 only (this PC: {0}).", arch);
        }

        static string VersionOf(string exe)
        {
            try { return File.Exists(exe) ? FileVersionInfo.GetVersionInfo(exe).ProductVersion : null; }
            catch { return null; }
        }

        public static string InstalledVersion() { return VersionOf(AppExe) ?? VersionOf(LegacyExe); }

        /// <summary>Nur die frühere Installation für den Benutzer ist da (sie wird übernommen).</summary>
        public static bool OnlyLegacyInstalled { get { return !File.Exists(AppExe) && File.Exists(LegacyExe); } }

        static bool MachineInstalled
        {
            get
            {
                if (Directory.Exists(InstallDir)) return true;
                using (var hklm = Machine64())
                using (var k = hklm.OpenSubKey(UninstallKey))
                    return k != null;
            }
        }

        /// <summary>Läuft der Installer schon mit Adminrechten?</summary>
        public static bool Elevated
        {
            get { using (var id = WindowsIdentity.GetCurrent()) return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator); }
        }

        /// <summary>Gehört der Benutzer zu den Administratoren? Mit UAC steht die Gruppe im normalen Token nur „zum Verweigern“.</summary>
        static bool AdminAccount
        {
            get
            {
                using (var id = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator)
                        || id.Claims.Any(c => c.Type == System.Security.Claims.ClaimTypes.DenyOnlySid && c.Value == "S-1-5-32-544");
            }
        }

        static string CurrentSid { get { using (var id = WindowsIdentity.GetCurrent()) return id.User.Value; } }

        /// <summary>Laufende TimeBackupBox dieses Benutzers (nur die eigene Sitzung).</summary>
        static List<Process> Running()
        {
            var session = Process.GetCurrentProcess().SessionId;
            return Process.GetProcessesByName(AppName).Where(p => { try { return p.SessionId == session; } catch { return false; } }).ToList();
        }

        public static bool AppRunning() { return Running().Count > 0; }

        // ------------------------------------------------------------------ Installieren (angemeldeter Benutzer)

        public static void Install(Options o, Action<string, int> progress)
        {
            var wasRunning = StopApp(progress);
            progress(L.T("Richte TimeBackupBox für alle Benutzer ein …", "Setting up TimeBackupBox for all users …"), -1);
            var args = new List<string> { "/machine" };
            if (o.StartMenu) args.Add("/startmenu");
            // Die Systemsicherung einrichten (und damit alle Backups lesen) darf nur ein Administrator-Konto.
            if (AdminAccount) { args.Add("/owner"); args.Add(CurrentSid); }
            try { RunMachine(args, progress); }
            catch
            {
                if (wasRunning) Restart(File.Exists(AppExe) ? AppExe : LegacyExe);
                throw;
            }

            progress(L.T("Lege Verknüpfungen an …", "Creating shortcuts …"), -1);
            RemoveLegacy();
            SetShortcut(DesktopLink, o.Desktop);
            PointAutostartHere();
            // Die neue .exe bringt ihre eigene Laufzeit mit; alte entpackte Fassungen sind nur noch Ballast.
            try { if (Directory.Exists(ExtractDir)) Directory.Delete(ExtractDir, true); } catch { }

            if (o.Launch || wasRunning)
            {
                progress(L.T("Starte TimeBackupBox …", "Starting TimeBackupBox …"), -1);
                // Lief sie vorher still im Infobereich, dort weitermachen; sonst mit Fenster.
                Launch(o.Launch ? "" : "--tray");
            }
            progress(L.T("Fertig. TimeBackupBox ist installiert.", "Done. TimeBackupBox is installed."), 100);
        }

        /// <summary>Beendet laufende TimeBackupBox dieser Sitzung. Ein gerade laufendes Backup bleibt als Teilstand liegen und
        /// wird beim nächsten Start fortgesetzt. true, wenn eine lief.</summary>
        static bool StopApp(Action<string, int> progress)
        {
            var running = Running();
            if (running.Count == 0) return false;
            progress(L.T("Beende die laufende TimeBackupBox …", "Stopping the running TimeBackupBox …"), -1);
            foreach (var p in running)
            {
                try { p.Kill(); p.WaitForExit(10000); }
                catch { }
                finally { p.Dispose(); }
            }
            Thread.Sleep(300);
            return true;
        }

        static void Restart(string exe)
        {
            try { if (File.Exists(exe)) Process.Start(new ProcessStartInfo(exe, "--tray") { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) }); }
            catch { }
        }

        /// <summary>Startet die installierte App als normaler Benutzer – auch wenn der Installer selbst erhöht läuft (dann über
        /// den Explorer, der nie erhöht ist; Argumente gehen dabei verloren).</summary>
        static void Launch(string arguments)
        {
            if (!Elevated) Process.Start(new ProcessStartInfo(AppExe, arguments) { UseShellExecute = true, WorkingDirectory = InstallDir });
            else Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "\"" + AppExe + "\"") { UseShellExecute = false });
        }

        /// <summary>Hatte eine frühere (z. B. portabel gestartete) Fassung den Autostart eingetragen, zeigt er jetzt auf die
        /// installierte. Ob überhaupt automatisch gestartet wird, entscheidet weiter die Einstellung in der App.</summary>
        static void PointAutostartHere()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                if (k != null && k.GetValue(AppName) != null) k.SetValue(AppName, "\"" + AppExe + "\" --tray");
        }

        /// <summary>Entfernt die frühere Installation nur für den Benutzer: Programm, Verknüpfung im eigenen Startmenü (die
        /// neue liegt im Startmenü für alle) und ihren Eintrag in „Apps“. Einstellungen bleiben.</summary>
        static void RemoveLegacy()
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
            try { DeleteIfExists(LegacyStartMenuLink); } catch { }
            if (!Directory.Exists(LegacyDir)) return;
            try { DeleteWithRetry(LegacyExe); } catch { }
            var legacySetup = Path.Combine(LegacyDir, "TimeBackupBox-Setup.exe");
            if (SamePath(Self, legacySetup)) DeleteLater(legacySetup, LegacyDir, new List<int> { Process.GetCurrentProcess().Id });
            else
            {
                try { DeleteIfExists(legacySetup); } catch { }
                try { if (!Directory.EnumerateFileSystemEntries(LegacyDir).Any()) Directory.Delete(LegacyDir); } catch { }
            }
        }

        /// <summary>Führt den Teil für den ganzen PC aus: direkt, wenn der Installer schon Adminrechte hat, sonst in einer
        /// erhöhten Kopie seiner selbst (UAC-Abfrage). Deren Fehlermeldung kommt über eine Datei zurück.</summary>
        static void RunMachine(List<string> args, Action<string, int> progress)
        {
            if (Elevated) { Machine(args.ToArray(), progress); return; }
            var result = Path.Combine(Path.GetTempPath(), "TimeBackupBox-Setup-" + Guid.NewGuid().ToString("N") + ".txt");
            var all = new List<string>(args) { "/result", result };
            var psi = new ProcessStartInfo(Self, Args.Join(all)) { UseShellExecute = true, Verb = "runas", WorkingDirectory = Environment.SystemDirectory };
            if (OwnerWindow != IntPtr.Zero) { psi.ErrorDialog = true; psi.ErrorDialogParentHandle = OwnerWindow; }
            Process p;
            try { p = Process.Start(psi); }
            catch (Win32Exception e)
            {
                if (e.NativeErrorCode == 1223) // ERROR_CANCELLED: UAC-Abfrage abgelehnt
                    throw new OperationCanceledException(L.T("Ohne Administratorrechte lässt sich TimeBackupBox nicht für alle Benutzer installieren. Es wurde nichts geändert.",
                                                             "Without administrator rights TimeBackupBox cannot be installed for all users. Nothing was changed."));
                throw;
            }
            int code;
            using (p) { p.WaitForExit(); code = p.ExitCode; }
            string message = null;
            try { if (File.Exists(result)) { message = File.ReadAllText(result); File.Delete(result); } } catch { }
            if (code != 0)
                throw new InvalidOperationException(string.IsNullOrEmpty(message) ? L.T("Der Teil mit Administratorrechten ist fehlgeschlagen.", "The part with administrator rights failed.") : message);
        }

        // ------------------------------------------------------------------ Teil mit Adminrechten („/machine …“)

        public static void Machine(string[] args, Action<string, int> progress)
        {
            if (Args.Has(args, "uninstall")) MachineUninstall(Args.Has(args, "purge"), Args.Value(args, "wait"), progress);
            else MachineInstall(Args.Value(args, "owner"), Args.Has(args, "startmenu"), progress);
        }

        static void MachineInstall(string ownerSid, bool startMenu, Action<string, int> progress)
        {
            StopEngine(progress);
            StopInstalledApps(progress);
            progress(L.T("Kopiere TimeBackupBox …", "Copying TimeBackupBox …"), -1);
            Directory.CreateDirectory(InstallDir);
            ReplaceFile(AppExe, s => CopyResource("TimeBackupBox.exe", s));
            ReplaceFile(RescueExe, s => CopyResource("TimeBackupBox-Rescue.exe", s));
            if (!SamePath(Self, SetupCopy)) ReplaceFile(SetupCopy, s => { using (var f = File.OpenRead(Self)) f.CopyTo(s); });
            // Die entpackte Laufzeit der alten Fassung braucht niemand mehr; die neue entpackt sich beim ersten Lauf selbst.
            try { if (Directory.Exists(RuntimeDir)) Directory.Delete(RuntimeDir, true); } catch { }

            progress(L.T("Richte die Systemsicherung ein …", "Setting up system backup …"), -1);
            SecureDataFolders(ownerSid);
            RegisterTask();
            SetShortcut(StartMenuLink, startMenu);
            Register();
        }

        /// <summary>Hält eine laufende Systemsicherung an: erst höflich (sie setzt beim nächsten Mal fort), notfalls hart.</summary>
        static void StopEngine(Action<string, int> progress)
        {
            if (!EngineRunning()) return;
            progress(L.T("Halte die laufende Systemsicherung an …", "Pausing the running system backup …"), -1);
            try { File.WriteAllText(Path.Combine(SystemDataDir, "stop.request"), ""); } catch { }
            for (var i = 0; i < 60 && EngineRunning(); i++) Thread.Sleep(500);
            if (EngineRunning()) Run("schtasks.exe", "/End /TN \"" + TaskName + "\"", true);
            for (var i = 0; i < 20 && EngineRunning(); i++) Thread.Sleep(500);
        }

        static bool EngineRunning()
        {
            try { using (Mutex.OpenExisting(EngineMutex, MutexRights.Synchronize)) return true; }
            catch (WaitHandleCannotBeOpenedException) { return false; }
            catch (UnauthorizedAccessException) { return true; }
            catch { return false; }
        }

        /// <summary>Beendet TimeBackupBox aus dem Programmordner in allen Sitzungen, sonst ließe sich die .exe nicht ersetzen.</summary>
        static void StopInstalledApps(Action<string, int> progress)
        {
            try { Process.EnterDebugMode(); } catch { }
            foreach (var p in Process.GetProcessesByName(AppName).Concat(Process.GetProcessesByName("TimeBackupBox-Rescue")))
            {
                try
                {
                    if (!SamePath(p.MainModule.FileName, AppExe) && !SamePath(p.MainModule.FileName, RescueExe)) continue;
                    progress(L.T("Beende die laufende TimeBackupBox …", "Stopping the running TimeBackupBox …"), -1);
                    p.Kill();
                    p.WaitForExit(10000);
                }
                catch { }
                finally { p.Dispose(); }
            }
        }

        /// <summary>%ProgramData%\TimeBackupBox gehört den Administratoren; SYSTEM und Administratoren dürfen alles, Benutzer
        /// lesen, und wer die Systemsicherung einrichtet (nur ein Administrator-Konto), darf die Einstellungen ändern – auch ohne
        /// erhöhte Rechte. Den Unterordner „engine“ ändert nur der Dienst. Hätte jemand die Ordner vorab angelegt, gehörten
        /// sie sonst ihm; darum werden Besitzer und Rechte immer neu gesetzt, auch für die Dateien darin.</summary>
        static void SecureDataFolders(string ownerSid)
        {
            var owners = new List<string>();
            if (ownerSid != null) owners.Add(ownerSid);
            // Wer die Systemsicherung schon eingerichtet hat, behält das Recht, auch wenn jemand anderes aktualisiert.
            var existing = ConfiguredOwner();
            if (existing != null && !owners.Contains(existing)) owners.Add(existing);
            Secure(SystemDataDir, FolderSecurity(owners), true);
            Secure(EngineDir, FolderSecurity(new List<string>()), false);
        }

        static string ConfiguredOwner()
        {
            try
            {
                var file = Path.Combine(SystemDataDir, "settings.json");
                if (!File.Exists(file)) return null;
                var m = Regex.Match(File.ReadAllText(file), "\"OwnerSid\"\\s*:\\s*\"(S-[0-9-]+)\"");
                return m.Success ? m.Groups[1].Value : null;
            }
            catch { return null; }
        }

        static SecurityIdentifier Sid(WellKnownSidType type) { return new SecurityIdentifier(type, null); }

        static DirectorySecurity FolderSecurity(List<string> owners)
        {
            var s = new DirectorySecurity();
            s.SetOwner(Sid(WellKnownSidType.BuiltinAdministratorsSid));
            s.SetAccessRuleProtection(true, false);
            const InheritanceFlags all = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            s.AddAccessRule(new FileSystemAccessRule(Sid(WellKnownSidType.LocalSystemSid), FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
            s.AddAccessRule(new FileSystemAccessRule(Sid(WellKnownSidType.BuiltinAdministratorsSid), FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
            s.AddAccessRule(new FileSystemAccessRule(Sid(WellKnownSidType.BuiltinUsersSid), FileSystemRights.ReadAndExecute, all, PropagationFlags.None, AccessControlType.Allow));
            foreach (var o in owners)
                s.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(o), FileSystemRights.Modify, all, PropagationFlags.None, AccessControlType.Allow));
            return s;
        }

        static void Secure(string dir, DirectorySecurity security, bool resetFiles)
        {
            if (Directory.Exists(dir) && (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) Directory.Delete(dir); // nur die Verknüpfung
            Directory.CreateDirectory(dir);
            if (resetFiles)
                foreach (var path in Directory.GetFileSystemEntries(dir))
                {
                    var a = File.GetAttributes(path);
                    var isDir = (a & FileAttributes.Directory) != 0;
                    if ((a & FileAttributes.ReparsePoint) != 0) { if (isDir) Directory.Delete(path); else File.Delete(path); continue; }
                    if (isDir) continue; // „engine“ bekommt eigene Rechte
                    var fs = new FileSecurity();
                    fs.SetOwner(Sid(WellKnownSidType.BuiltinAdministratorsSid));
                    fs.SetAccessRuleProtection(false, false); // keine eigenen Regeln, nur die geerbten
                    File.SetAccessControl(path, fs);
                }
            new DirectoryInfo(dir).SetAccessControl(security);
        }

        /// <summary>Legt die geplante Aufgabe für die Systemsicherung an (oder ersetzt sie).</summary>
        static void RegisterTask()
        {
            // Die Aufgabendatei entsteht im Programmordner, wo nur Administratoren schreiben dürfen – im Temp-Ordner könnte ein
            // anderes Programm sie zwischen Schreiben und Einlesen austauschen.
            var file = Path.Combine(InstallDir, "engine-task.xml");
            File.WriteAllText(file, TaskXml(), Encoding.Unicode);
            try { Run("schtasks.exe", "/Create /TN \"" + TaskName + "\" /XML \"" + file + "\" /F", false); }
            finally { try { File.Delete(file); } catch { } }
        }

        /// <summary>Läuft als SYSTEM, nur auf Anforderung (die App löst sie aus), auch im Akkubetrieb, ohne Zeitlimit, mit
        /// niedriger Priorität, nie doppelt. Lesen und Starten dürfen alle angemeldeten Benutzer, ändern nur Administratoren.</summary>
        static string TaskXml()
        {
            // Die eigenständige .exe entpackt beim Start Teile ihrer .NET-Laufzeit. Als SYSTEM nicht in den allgemeinen
            // Temp-Ordner (dort dürfen Benutzer Dateien ablegen, die SYSTEM dann laden würde), sondern in den Programmordner.
            var arguments = "/d /c set \"DOTNET_BUNDLE_EXTRACT_BASE_DIR=" + RuntimeDir + "\" && \"" + AppExe + "\" --engine";
            var x = new StringBuilder();
            x.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-16\"?>");
            x.AppendLine("<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">");
            x.AppendLine("  <RegistrationInfo>");
            x.AppendLine("    <Author>TimeBackupBox</Author>");
            x.AppendLine("    <Description>" + SecurityElement.Escape(L.T("Systemsicherung von TimeBackupBox (ganzes Laufwerk C: aus einer Schattenkopie). Wird von der App gestartet.",
                                                                          "TimeBackupBox system backup (whole drive C: from a shadow copy). Started by the app.")) + "</Description>");
            x.AppendLine("    <SecurityDescriptor>D:(A;;FA;;;SY)(A;;FA;;;BA)(A;;GRGX;;;AU)</SecurityDescriptor>");
            x.AppendLine("  </RegistrationInfo>");
            x.AppendLine("  <Triggers />");
            x.AppendLine("  <Principals>");
            x.AppendLine("    <Principal id=\"System\">");
            x.AppendLine("      <UserId>S-1-5-18</UserId>");
            x.AppendLine("      <RunLevel>HighestAvailable</RunLevel>");
            x.AppendLine("    </Principal>");
            x.AppendLine("  </Principals>");
            x.AppendLine("  <Settings>");
            x.AppendLine("    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>");
            x.AppendLine("    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>");
            x.AppendLine("    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>");
            x.AppendLine("    <AllowHardTerminate>true</AllowHardTerminate>");
            x.AppendLine("    <StartWhenAvailable>false</StartWhenAvailable>");
            x.AppendLine("    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>");
            x.AppendLine("    <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>");
            x.AppendLine("    <AllowStartOnDemand>true</AllowStartOnDemand>");
            x.AppendLine("    <Enabled>true</Enabled>");
            x.AppendLine("    <Hidden>false</Hidden>");
            x.AppendLine("    <RunOnlyIfIdle>false</RunOnlyIfIdle>");
            x.AppendLine("    <WakeToRun>false</WakeToRun>");
            x.AppendLine("    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>");
            x.AppendLine("    <Priority>7</Priority>");
            x.AppendLine("  </Settings>");
            x.AppendLine("  <Actions Context=\"System\">");
            x.AppendLine("    <Exec>");
            x.AppendLine("      <Command>" + SecurityElement.Escape(System32("cmd.exe")) + "</Command>");
            x.AppendLine("      <Arguments>" + SecurityElement.Escape(arguments) + "</Arguments>");
            x.AppendLine("      <WorkingDirectory>" + SecurityElement.Escape(InstallDir) + "</WorkingDirectory>");
            x.AppendLine("    </Exec>");
            x.AppendLine("  </Actions>");
            x.AppendLine("</Task>");
            return x.ToString();
        }

        /// <summary>Startet ein Windows-Programm aus System32 und wartet; wirft bei einem Fehler mit dessen Ausgabe.</summary>
        static void Run(string exe, string arguments, bool ignoreErrors)
        {
            var oem = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
            var psi = new ProcessStartInfo(System32(exe), arguments)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = oem, StandardErrorEncoding = oem, WorkingDirectory = Environment.SystemDirectory,
            };
            using (var p = Process.Start(psi))
            {
                var error = p.StandardError.ReadToEndAsync();
                var output = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode != 0 && !ignoreErrors) throw new InvalidOperationException(exe + ": " + (output + " " + error.Result).Trim());
            }
        }

        static RegistryKey Machine64() { return RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64); }

        static void Register()
        {
            var info = FileVersionInfo.GetVersionInfo(AppExe);
            long size = new FileInfo(AppExe).Length + (File.Exists(SetupCopy) ? new FileInfo(SetupCopy).Length : 0)
                        + (File.Exists(RescueExe) ? new FileInfo(RescueExe).Length : 0);
            using (var hklm = Machine64())
            using (var k = hklm.CreateSubKey(UninstallKey))
            {
                k.SetValue("DisplayName", AppName);
                k.SetValue("DisplayVersion", info.FileVersion ?? "");
                k.SetValue("Publisher", info.CompanyName ?? "");
                k.SetValue("DisplayIcon", AppExe + ",0");
                k.SetValue("InstallLocation", InstallDir);
                k.SetValue("UninstallString", "\"" + SetupCopy + "\" /uninstall");
                k.SetValue("QuietUninstallString", "\"" + SetupCopy + "\" /uninstall /quiet");
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                k.SetValue("EstimatedSize", (int)(size / 1024), RegistryValueKind.DWord);
            }
        }

        static void MachineUninstall(bool purge, string waitPid, Action<string, int> progress)
        {
            StopEngine(progress);
            StopInstalledApps(progress);
            progress(L.T("Entferne TimeBackupBox …", "Removing TimeBackupBox …"), -1);
            Run("schtasks.exe", "/Delete /TN \"" + TaskName + "\" /F", true);
            SetShortcut(StartMenuLink, false);
            using (var hklm = Machine64()) { try { hklm.DeleteSubKeyTree(UninstallKey, false); } catch { } }
            DeleteWithRetry(AppExe);
            try { DeleteWithRetry(RescueExe); } catch { }
            try { if (Directory.Exists(RuntimeDir)) Directory.Delete(RuntimeDir, true); } catch { }
            if (purge) { try { if (Directory.Exists(SystemDataDir)) Directory.Delete(SystemDataDir, true); } catch { } }
            // Läuft der Installer selbst aus dem Programmordner (Deinstallieren über „Apps“), wird er erst danach gelöscht.
            try { DeleteIfExists(SetupCopy); } catch { }
            if (File.Exists(SetupCopy))
            {
                var waits = new List<int> { Process.GetCurrentProcess().Id };
                int parent;
                if (waitPid != null && int.TryParse(waitPid, NumberStyles.Integer, CultureInfo.InvariantCulture, out parent)) waits.Add(parent);
                DeleteLater(SetupCopy, InstallDir, waits);
            }
            else { try { if (Directory.Exists(InstallDir) && !Directory.EnumerateFileSystemEntries(InstallDir).Any()) Directory.Delete(InstallDir); } catch { } }
        }

        /// <summary>Löscht eine Datei (und den dann leeren Ordner), sobald die genannten Prozesse beendet sind – für den
        /// Installer selbst, der sich nicht löschen kann, solange er läuft.</summary>
        static void DeleteLater(string file, string dir, List<int> pids)
        {
            Func<string, string> q = s => "'" + s.Replace("'", "''") + "'";
            var script = "$ErrorActionPreference = 'SilentlyContinue'; Wait-Process -Id " + string.Join(",", pids) + " -Timeout 600; "
                + "for ($i = 0; $i -lt 40 -and (Test-Path -LiteralPath " + q(file) + "); $i++) { Remove-Item -LiteralPath " + q(file) + " -Force; Start-Sleep -Milliseconds 500 }; "
                + "if (-not (Get-ChildItem -LiteralPath " + q(dir) + " -Force)) { Remove-Item -LiteralPath " + q(dir) + " -Force }";
            var powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            try
            {
                Process.Start(new ProcessStartInfo(powershell, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)))
                {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory,
                });
            }
            catch { }
        }

        // ------------------------------------------------------------------ Deinstallieren (angemeldeter Benutzer)

        public static void Uninstall(bool removeSettings, Action<string, int> progress)
        {
            StopApp(progress);
            if (MachineInstalled)
            {
                var args = new List<string> { "/machine", "/uninstall", "/wait", Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture) };
                if (removeSettings) args.Add("/purge");
                RunMachine(args, progress);
            }
            progress(L.T("Entferne TimeBackupBox …", "Removing TimeBackupBox …"), -1);
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
            {
                var run = k == null ? null : k.GetValue(AppName) as string;
                if (run != null && (run.IndexOf(InstallDir, StringComparison.OrdinalIgnoreCase) >= 0 || run.IndexOf(LegacyDir, StringComparison.OrdinalIgnoreCase) >= 0))
                    k.DeleteValue(AppName, false);
            }
            SetShortcut(DesktopLink, false);
            RemoveLegacy();
            try { if (Directory.Exists(ExtractDir)) Directory.Delete(ExtractDir, true); } catch { }
            if (removeSettings && Directory.Exists(DataDir))
            {
                progress(L.T("Lösche Einstellungen und Protokoll …", "Deleting settings and log …"), -1);
                try { Directory.Delete(DataDir, true); } catch { }
            }
            progress(L.T("TimeBackupBox wurde entfernt.", "TimeBackupBox has been removed."), 100);
        }

        // ------------------------------------------------------------------ Hilfen

        static void CopyResource(string name, Stream target)
        {
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            {
                if (s == null) throw new FileNotFoundException(L.T("Im Installer fehlt: ", "Missing from the installer: ") + name);
                s.CopyTo(target);
            }
        }

        /// <summary>Schreibt eine Datei neu: erst vollständig daneben, dann tauschen – ein Abbruch lässt die alte Fassung stehen.</summary>
        static void ReplaceFile(string target, Action<Stream> write)
        {
            var fresh = target + ".neu";
            DeleteIfExists(fresh);
            using (var f = new FileStream(fresh, FileMode.CreateNew, FileAccess.Write)) write(f);
            if (File.Exists(target)) DeleteWithRetry(target);
            File.Move(fresh, target);
        }

        static void DeleteIfExists(string path) { if (File.Exists(path)) File.Delete(path); }

        /// <summary>Eine eben beendete .exe ist oft noch einen Moment gesperrt.</summary>
        static void DeleteWithRetry(string path)
        {
            for (var i = 0; ; i++)
            {
                try { DeleteIfExists(path); return; }
                catch (Exception)
                {
                    if (i >= 20) throw;
                    Thread.Sleep(250);
                }
            }
        }

        static void SetShortcut(string link, bool wanted)
        {
            if (!wanted) { try { DeleteIfExists(link); } catch { } return; }
            var type = Type.GetTypeFromProgID("WScript.Shell");
            var shell = Activator.CreateInstance(type);
            try
            {
                var lnk = type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { link });
                var t = lnk.GetType();
                t.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { AppExe });
                t.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk, new object[] { InstallDir });
                t.InvokeMember("IconLocation", BindingFlags.SetProperty, null, lnk, new object[] { AppExe + ",0" });
                t.InvokeMember("Description", BindingFlags.SetProperty, null, lnk, new object[] { L.T("Automatische Backups mit Zeitreise", "Automatic backups with time travel") });
                t.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
                Marshal.FinalReleaseComObject(lnk);
            }
            finally { Marshal.FinalReleaseComObject(shell); }
        }

        static bool SamePath(string a, string b)
        {
            try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        /// <summary>Passendes Bild aus der mitgelieferten app.ico (PNG-Einträge, kleinster ≥ size).</summary>
        public static Image IconImage(int size)
        {
            try
            {
                byte[] ico;
                using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico"))
                using (var m = new MemoryStream()) { s.CopyTo(m); ico = m.ToArray(); }
                int count = BitConverter.ToUInt16(ico, 4), best = -1, bestSize = int.MaxValue;
                for (var i = 0; i < count; i++)
                {
                    var w = ico[6 + 16 * i] == 0 ? 256 : ico[6 + 16 * i];
                    if (w >= size && w < bestSize) { best = i; bestSize = w; }
                }
                if (best < 0) best = count - 1;
                var len = BitConverter.ToInt32(ico, 6 + 16 * best + 8);
                var off = BitConverter.ToInt32(ico, 6 + 16 * best + 12);
                using (var png = new MemoryStream(ico, off, len))
                using (var img = Image.FromStream(png))
                    return new Bitmap(img, size, size);
            }
            catch { return null; }
        }
    }

    internal sealed class SetupForm : Form
    {
        readonly CheckBox _startMenu, _desktop, _launch;
        readonly Label _status;
        readonly ProgressBar _progress;
        readonly Button _install, _cancel, _uninstall;
        bool _busy, _done;

        // Inhaltsbreite bei 100 %; Texte brechen um, das Fenster wächst mit (jede Bildschirmskalierung passt).
        const int ContentWidth = 500;

        public SetupForm()
        {
            SuspendLayout();
            Font = new Font("Segoe UI", 9F);
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = L.T("TimeBackupBox installieren", "Install TimeBackupBox");
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            var root = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, Padding = new Padding(18, 16, 18, 14) };

            var header = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Margin = new Padding(0, 0, 0, 12) };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var picture = new PictureBox { Size = new Size(48, 48), SizeMode = PictureBoxSizeMode.Zoom, Image = Installer.IconImage(48), Margin = new Padding(0, 2, 14, 0) };
            var titles = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Margin = Padding.Empty };
            titles.Controls.Add(new Label { AutoSize = true, Text = "TimeBackupBox " + Info.Version, Font = new Font("Segoe UI", 14F, FontStyle.Bold), Margin = new Padding(0, 0, 0, 4) });
            titles.Controls.Add(new Label
            {
                AutoSize = true, MaximumSize = new Size(ContentWidth - 62, 0), Margin = Padding.Empty,
                Text = L.T("Automatische Backups mit Zeitreise für Windows – nach dem Vorbild von Time Machine.",
                           "Automatic backups with time travel for Windows – modelled on Time Machine."),
            });
            header.Controls.Add(picture, 0, 0);
            header.Controls.Add(titles, 1, 0);

            var installed = Installer.InstalledVersion();
            var info = new Label { AutoSize = true, MaximumSize = new Size(ContentWidth, 0), Margin = new Padding(0, 0, 0, 12) };
            info.Text = L.T("Zielordner: ", "Folder: ") + Installer.InstallDir + "\n"
                + (installed == null ? ""
                   : Installer.OnlyLegacyInstalled ? L.F("Installiert (nur für dich): {0} – wird übernommen", "Installed (for you only): {0} – will be taken over", installed) + "\n"
                   : L.F("Installiert: {0} – wird aktualisiert", "Installed: {0} – will be updated", installed) + "\n")
                + L.T("Für alle Benutzer dieses PCs. Windows fragt einmal nach Administratorrechten: Damit richtet TimeBackupBox die Systemsicherung ein (ganzes Laufwerk C: mit Schattenkopie). Deine Einstellungen und die Backups auf dem Backup-Volume bleiben erhalten.",
                      "For all users of this PC. Windows asks once for administrator rights: TimeBackupBox uses them to set up system backup (whole drive C: with a shadow copy). Your settings and the backups on the backup disk are kept.");

            var checks = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Margin = new Padding(2, 0, 0, 10) };
            _startMenu = Check(checks, L.T("Verknüpfung im Startmenü", "Start menu shortcut"), true);
            _desktop = Check(checks, L.T("Verknüpfung auf meinem Desktop", "Shortcut on my desktop"), installed != null && File.Exists(Installer.DesktopLink));
            _launch = Check(checks, L.T("TimeBackupBox nach der Installation starten", "Start TimeBackupBox after installation"), true);
            var autostartNote = new Label
            {
                AutoSize = true, MaximumSize = new Size(ContentWidth, 0), Margin = new Padding(0, 0, 0, 10), ForeColor = SystemColors.GrayText,
                Text = L.T("Den Start mit Windows und die Systemsicherung schaltest du in TimeBackupBox ein oder aus.",
                           "You turn starting with Windows and system backup on or off in TimeBackupBox."),
            };

            // Fortschritt und Status mit fester Höhe, damit das Fenster nicht springt, wenn sie erscheinen.
            var progressArea = new Panel { Size = new Size(ContentWidth, 18), Margin = new Padding(0, 0, 0, 4) };
            _progress = new ProgressBar { Dock = DockStyle.Top, Height = 16, Visible = false };
            progressArea.Controls.Add(_progress);
            _status = new Label { AutoSize = true, MinimumSize = new Size(ContentWidth, 40), MaximumSize = new Size(ContentWidth, 0), Margin = new Padding(0, 0, 0, 8) };

            var buttons = new TableLayoutPanel { ColumnCount = 4, RowCount = 1, Size = new Size(ContentWidth, 34), Margin = Padding.Empty };
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _uninstall = MakeButton(L.T("Deinstallieren", "Uninstall"), 0);
            _uninstall.Visible = installed != null;
            _install = MakeButton(installed != null ? L.T("Aktualisieren", "Update") : L.T("Installieren", "Install"), 8);
            _cancel = MakeButton(L.T("Abbrechen", "Cancel"), 8);
            _cancel.DialogResult = DialogResult.Cancel;
            buttons.Controls.Add(_uninstall, 0, 0);
            buttons.Controls.Add(_install, 2, 0);
            buttons.Controls.Add(_cancel, 3, 0);
            _install.Click += OnInstall;
            _uninstall.Click += OnUninstall;
            _cancel.Click += (s, e) => Close();
            AcceptButton = _install;
            CancelButton = _cancel;

            root.Controls.AddRange(new Control[] { header, info, checks, autostartNote, progressArea, _status, buttons });
            Controls.Add(root);
            if (Theme.Dark) Theme.Apply(this, autostartNote);
            else if (!Installer.Elevated)
            {
                // Im hellen Design das übliche Schild „fragt nach Adminrechten“ (im dunklen ginge dabei das Design verloren).
                _install.FlatStyle = FlatStyle.System;
                _install.MinimumSize = new Size(120, 30);
            }
            ResumeLayout(false);
            PerformLayout();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Installer.OwnerWindow = Handle;
            if (Theme.Dark) Theme.DarkTitleBar(Handle);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (_install.FlatStyle == FlatStyle.System) Theme.Shield(_install);
        }

        static CheckBox Check(Control parent, string text, bool value)
        {
            var box = new CheckBox { AutoSize = true, Text = text, Checked = value, Margin = new Padding(0, 3, 0, 3) };
            parent.Controls.Add(box);
            return box;
        }

        static Button MakeButton(string text, int left)
        {
            return new Button { Text = text, AutoSize = true, MinimumSize = new Size(96, 30), Padding = new Padding(8, 0, 8, 0), Margin = new Padding(left, 0, 0, 0) };
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_busy) e.Cancel = true; // nicht mitten in der Installation abbrechen
            base.OnFormClosing(e);
        }

        void Progress(string text, int percent)
        {
            if (InvokeRequired) { BeginInvoke(new Action<string, int>(Progress), text, percent); return; }
            _status.Text = text;
            _progress.Visible = true;
            if (percent < 0) _progress.Style = ProgressBarStyle.Marquee;
            else { _progress.Style = ProgressBarStyle.Continuous; _progress.Value = Math.Max(0, Math.Min(100, percent)); }
        }

        void SetBusy(bool busy)
        {
            _busy = busy;
            foreach (Control c in new Control[] { _startMenu, _desktop, _launch, _install, _uninstall, _cancel }) c.Enabled = !busy;
            UseWaitCursor = busy;
        }

        async void OnInstall(object sender, EventArgs e)
        {
            if (_done) { Close(); return; }
            if (Installer.AppRunning() && MessageBox.Show(this,
                    L.T("TimeBackupBox läuft gerade und wird für die Installation beendet. Ein laufendes Backup wird danach fortgesetzt.\n\nFortfahren?",
                        "TimeBackupBox is running and will be stopped for the installation. A running backup resumes afterwards.\n\nContinue?"),
                    Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
            var o = new Options { StartMenu = _startMenu.Checked, Desktop = _desktop.Checked, Launch = _launch.Checked };
            SetBusy(true);
            try
            {
                await Task.Run(() => Installer.Install(o, Progress));
                _done = true;
                _install.Text = L.T("Schließen", "Close");
                _uninstall.Visible = false;
            }
            catch (OperationCanceledException ex)
            {
                Progress(ex.Message, 0);
            }
            catch (Exception ex)
            {
                Progress(L.T("Abgebrochen: ", "Cancelled: ") + ex.Message, 0);
                MessageBox.Show(this, ex.Message, Installer.AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                SetBusy(false);
                if (_done) { _cancel.Visible = false; _startMenu.Enabled = _desktop.Enabled = _launch.Enabled = false; }
            }
        }

        void OnUninstall(object sender, EventArgs e)
        {
            if (Program.Uninstall(this)) Close();
        }
    }

    internal static class Program
    {
        static string _logFile;

        [STAThread]
        static int Main(string[] args)
        {
            var quiet = Args.Has(args, "quiet") || Args.Has(args, "silent") || Args.Has(args, "q");
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (Args.Has(args, "machine")) return MachinePart(args);
            var problem = Installer.ArchitectureProblem();
            if (problem != null)
            {
                if (!quiet) MessageBox.Show(problem, Installer.AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 2;
            }
            if (Args.Has(args, "uninstall"))
                return quiet ? Quiet(() => Installer.Uninstall(false, Log)) : (Uninstall(null) ? 0 : 1);
            if (quiet)
                return Quiet(() => Installer.Install(new Options { Launch = false }, Log));
            Application.Run(new SetupForm());
            return 0;
        }

        /// <summary>Der erhöht aufgerufene Teil („/machine …“). Eine Fehlermeldung geht als Text in die Datei hinter /result.</summary>
        static int MachinePart(string[] args)
        {
            var result = Args.Value(args, "result");
            try { Installer.Machine(args, (t, p) => { }); return 0; }
            catch (Exception e)
            {
                if (result != null) { try { File.WriteAllText(result, e.Message); } catch { } }
                return 1;
            }
        }

        /// <summary>Ohne Fenster: Standardauswahl, Protokoll in %TEMP%\TimeBackupBox-Setup.log, Rückgabe 0 = Erfolg.</summary>
        static int Quiet(Action run)
        {
            _logFile = Path.Combine(Path.GetTempPath(), "TimeBackupBox-Setup.log");
            Log("TimeBackupBox-Setup " + Info.Version + " " + string.Join(" ", Environment.GetCommandLineArgs().Skip(1)), -1);
            try { run(); return 0; }
            catch (Exception e) { Log(L.T("FEHLER: ", "ERROR: ") + e, -1); return 1; }
        }

        static void Log(string text, int percent)
        {
            if (_logFile == null) return;
            // UTF-8 mit BOM, damit auch Windows PowerShell 5.1 die Umlaute richtig anzeigt.
            try { File.AppendAllText(_logFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + text + Environment.NewLine, Encoding.UTF8); } catch { }
        }

        /// <summary>Deinstallation mit Rückfragen; true, wenn entfernt.</summary>
        public static bool Uninstall(IWin32Window owner)
        {
            if (MessageBox.Show(owner,
                    L.T("TimeBackupBox wirklich entfernen? Es werden dann keine automatischen Backups mehr gemacht, auch keine Systemsicherung.\n\nDie vorhandenen Backups auf dem Backup-Volume bleiben erhalten.",
                        "Really remove TimeBackupBox? No more automatic backups will be made, including system backups.\n\nExisting backups on the backup disk are kept."),
                    Installer.AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return false;
            var folders = new[] { Installer.DataDir, Installer.SystemDataDir }.Where(Directory.Exists).ToList();
            var removeSettings = folders.Count > 0 && MessageBox.Show(owner,
                    L.F("Auch Einstellungen und Protokoll löschen?\n\n{0}\n\nNein behält sie für eine spätere Installation.",
                        "Also delete settings and log?\n\n{0}\n\nNo keeps them for a later installation.", string.Join("\n", folders)),
                    Installer.AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
            try
            {
                Cursor.Current = Cursors.WaitCursor;
                Installer.Uninstall(removeSettings, (t, p) => { });
                MessageBox.Show(owner, L.T("TimeBackupBox wurde entfernt.", "TimeBackupBox has been removed."), Installer.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return true;
            }
            catch (OperationCanceledException e)
            {
                MessageBox.Show(owner, e.Message, Installer.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }
            catch (Exception e)
            {
                MessageBox.Show(owner, e.Message, Installer.AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
            finally { Cursor.Current = Cursors.Default; }
        }
    }
}
