using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using TimeBackupBox.Core;

namespace TimeBackupBox.Rescue;

/// <summary>TimeBackupBox-Rescue.exe
///   (ohne Argumente)        im Rettungssystem: Menü und Assistent für die Wiederherstellung
///   --make-stick N [--expect-id K] [--expect-size B]  auf dem laufenden Windows (mit Adminrechten): Datenträger N zum
///                           Rettungsstick machen (nur, wenn er noch die Erkennung K hat und B Byte groß ist – so wie die App
///                           ihn angezeigt hat)
///   --list                  nur anzeigen: gefundene Systemsicherungen und Datenträger
///   --test                  Assistent auch außerhalb des Rettungssystems (für Tests; bcdboot ändert dann keine
///                           Firmware-Einträge, und es wird nicht neu gestartet)
///   --lang de|en            Sprache (sonst die von Windows)</summary>
internal static partial class Program
{
    public static string Version => typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";

    private static int Main(string[] args)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); // OEM-Codepage für die Ausgaben von diskpart & Co.
        // UTF-8 für Umlaute; die Konsole gehört oft dem aufrufenden Programm, darum am Ende zurückstellen.
        Encoding? originalEncoding = null;
        try { originalEncoding = Console.OutputEncoding; Console.OutputEncoding = new UTF8Encoding(false); } catch { }
        var lang = Value(args, "--lang");
        Loc.German = lang != null ? lang.StartsWith("de", StringComparison.OrdinalIgnoreCase) : (GetUserDefaultUILanguage() & 0x3FF) == 0x07;
        System.Globalization.CultureInfo.CurrentCulture = Loc.Culture; // Zahlen wie „1.234“ auch ohne Sprachdaten
        try { Console.Title = "TimeBackupBox " + Loc.T("Rettung", "Rescue"); } catch { }
        try
        {
            if (Value(args, "--make-stick") is { } disk)
                // --allow-fixed-disk: nur für den Test in einer VM (deren Platten gelten nie als USB-Stick), nur mit --expect-id/-size.
                return StickMaker.Run(int.Parse(disk), long.TryParse(Value(args, "--expect-size"), out var size) ? size : 0, wait: !args.Contains("--no-wait"),
                                      anyBus: args.Contains("--allow-fixed-disk"), expectedId: Value(args, "--expect-id"));
            if (args.Contains("--list")) { Wizard.List(); return 0; }
            if (Value(args, "--probe-hive") is { } hive) { FileOps.EnablePrivileges(); return Wizard.ProbeHive(hive); }
            var test = args.Contains("--test");
            // Nur für den automatischen Test: Ziel-Datenträger vorgeben (die Bestätigung bleibt trotzdem nötig).
            var preset = test && int.TryParse(Value(args, "--target-disk"), out var n) ? n : (int?)null;
            return new Wizard(test, preset).Run();
        }
        catch (Exception ex)
        {
            Ui.Error(Loc.T("Unerwarteter Fehler: ", "Unexpected error: ") + ex);
            return 1;
        }
        finally
        {
            try { if (originalEncoding != null) Console.OutputEncoding = originalEncoding; } catch { }
        }
    }

    private static string? Value(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    [LibraryImport("kernel32.dll")]
    private static partial ushort GetUserDefaultUILanguage();
}

/// <summary>Ein- und Ausgabe auf der Konsole.</summary>
internal static class Ui
{
    public static readonly List<string> Log = [];

    public static void Title(string text)
    {
        Console.WriteLine();
        Write(ConsoleColor.Cyan, text);
        Write(ConsoleColor.Cyan, new string('═', Math.Min(text.Length, Width)));
    }

    public static void Info(string text = "") { Console.WriteLine(text); Log.Add(text); }
    public static void Step(string text) => Write(ConsoleColor.White, "» " + text);
    public static void Ok(string text) => Write(ConsoleColor.Green, text);
    public static void Warn(string text) => Write(ConsoleColor.Yellow, text);
    public static void Error(string text) => Write(ConsoleColor.Red, text);

    private static void Write(ConsoleColor color, string text)
    {
        Log.Add(text);
        Console.ForegroundColor = color;
        Console.WriteLine(text);
        Console.ResetColor();
    }

    public static int Width
    {
        get
        {
            try { return Math.Max(40, Console.WindowWidth - 1); }
            catch { return 79; }
        }
    }

    /// <summary>Eingabe; null, wenn keine mehr kommt (Eingabe umgeleitet und zu Ende).</summary>
    /// <param name="secret">Geheimes (etwa ein Wiederherstellungsschlüssel): nicht anzeigen, nicht protokollieren.</param>
    public static string? Ask(string prompt, bool secret = false)
    {
        Console.Write(prompt + " ");
        var answer = secret && !Console.IsInputRedirected ? ReadHidden() : Console.ReadLine();
        if (answer != null && Console.IsInputRedirected && !secret) Console.WriteLine(answer);
        Log.Add(prompt + " " + (secret ? "(nicht protokolliert)" : answer));
        return answer?.Trim();
    }

    /// <summary>Eingabe mit Sternchen statt Klartext.</summary>
    private static string ReadHidden()
    {
        var text = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); return text.ToString(); }
            if (key.Key == ConsoleKey.Backspace) { if (text.Length > 0) { text.Length--; Console.Write("\b \b"); } continue; }
            if (key.KeyChar >= ' ') { text.Append(key.KeyChar); Console.Write('*'); }
        }
    }

    /// <summary>Zahl aus einer Auswahl; leer = Vorschlag, 0 = Abbruch (null), wenn erlaubt.</summary>
    public static int? Choose(string prompt, IReadOnlyCollection<int> allowed, int? suggestion, bool cancel = true)
    {
        while (true)
        {
            var hint = suggestion is { } s ? $" [{s}]" : "";
            var answer = Ask($"{prompt}{hint}{(cancel ? Loc.T(" (0 = zurück)", " (0 = back)") : "")}:");
            if (answer == null) return null;
            if (answer.Length == 0 && suggestion != null) return suggestion;
            if (int.TryParse(answer, out var n))
            {
                if (cancel && n == 0) return null;
                if (allowed.Contains(n)) return n;
            }
            Warn(Loc.T("Bitte eine der angezeigten Nummern eingeben.", "Please enter one of the numbers shown."));
        }
    }

    /// <summary>Fortschrittszeile, die sich selbst überschreibt.</summary>
    public static void Progress(string line)
    {
        var w = Width;
        if (line.Length > w) line = line[..(w / 2 - 2)] + "…" + line[^(w - w / 2 - 1)..];
        Console.Write("\r" + line.PadRight(w));
    }

    public static void EndProgress() => Console.WriteLine();

    /// <summary>Mittig gekürzter Pfad.</summary>
    public static string Fit(string text, int width) => text.Length <= width ? text : text[..(width / 2 - 1)] + "…" + text[^(width - width / 2)..];
}

/// <summary>Windows-Werkzeuge (diskpart, bcdboot, reg, dism, bcdedit) aufrufen.</summary>
internal static partial class Shell
{
    private static readonly Encoding Oem = GetOemEncoding();

    private static Encoding GetOemEncoding()
    {
        try { return Encoding.GetEncoding((int)GetOEMCP()); }
        catch { return Encoding.UTF8; }
    }

    /// <param name="logged">Argumente fürs Protokoll, wenn die echten Geheimes enthalten</param>
    public static (int Code, string Output) Run(string exe, string arguments, string? logged = null)
    {
        var path = Path.IsPathRooted(exe) ? exe : Path.Combine(Environment.SystemDirectory, exe);
        var psi = new ProcessStartInfo(path, arguments)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Oem, StandardErrorEncoding = Oem, WorkingDirectory = Environment.SystemDirectory,
        };
        using var p = Process.Start(psi)!;
        var error = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        var all = (output + error.Result).Trim();
        Ui.Log.Add($"> {exe} {logged ?? arguments}\n{all}\n(exit {p.ExitCode})");
        return (p.ExitCode, all);
    }

    /// <summary>Wie <see cref="Run"/>, wirft aber bei Fehler mit den letzten Zeilen der Ausgabe.</summary>
    public static string Must(string exe, string arguments, string what)
    {
        var (code, output) = Run(exe, arguments);
        if (code != 0) throw new InvalidOperationException($"{what} ({exe}, {code}): {Tail(output)}");
        return output;
    }

    public static string Tail(string output, int lines = 6) =>
        string.Join(" | ", output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(lines));

    /// <summary>Startet ein Programm im selben Konsolenfenster und wartet (Eingabeaufforderung, WinRE-Menü).</summary>
    public static void Interactive(string exe, string arguments = "")
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = false })!;
            p.WaitForExit();
        }
        catch (Exception ex) { Ui.Error(ex.Message); }
    }

    /// <summary>Arbeitsordner, den nur SYSTEM und Administratoren ändern dürfen – für Skripte, die diskpart mit
    /// Adminrechten ausführt (im Temp-Ordner des Benutzers könnte ein anderes Programm sie austauschen).</summary>
    public static string PrivateDir()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp", "TimeBackupBox-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var security = new System.Security.AccessControl.DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            const System.Security.AccessControl.InheritanceFlags all = System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit;
            foreach (var sid in new[] { System.Security.Principal.WellKnownSidType.LocalSystemSid, System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid })
                security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(new System.Security.Principal.SecurityIdentifier(sid, null),
                    System.Security.AccessControl.FileSystemRights.FullControl, all, System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
            new DirectoryInfo(dir).Create(security);
        }
        catch { Directory.CreateDirectory(dir); } // RAM-Disk des Rettungssystems: dort gibt es ohnehin nur SYSTEM
        return dir;
    }

    /// <summary>diskpart mit einem Skript aus einem geschützten Ordner.</summary>
    public static (int Code, string Output) Diskpart(string script)
    {
        var dir = PrivateDir();
        try
        {
            var file = Path.Combine(dir, "diskpart.txt");
            File.WriteAllText(file, script);
            Ui.Log.Add("diskpart:\n" + script);
            return Run("diskpart.exe", $"/s \"{file}\"");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint GetOEMCP();
}
