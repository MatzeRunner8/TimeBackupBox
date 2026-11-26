using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using Microsoft.Win32;
using TimeBackupBox.Core;

namespace TimeBackupBox;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Systemdienst: ein Lauf der Systemsicherung ohne Oberfläche (von der geplanten Aufgabe als SYSTEM gestartet).
        if (args.Contains("--engine")) return EngineHost.Run();

        // Eine Instanz je Benutzer: ein zweiter Start holt das Fenster der laufenden nach vorn.
        // Die Entwickler-Instanz (run.ps1) läuft getrennt daneben.
        var name = Paths.IsDev ? "TimeBackupBox.Dev" : "TimeBackupBox";
        using var mutex = new Mutex(true, $@"Local\{name}.Single", out var first);
        var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{name}.Show");
        if (!first)
        {
            if (!args.Contains("--tray")) showEvent.Set();
            return 0;
        }
        return new App(args, showEvent).Run();
    }
}

/// <summary>Zweisprachige Texte im XAML: {l:L de='…', en='…'} (keine Apostrophe im Text, stattdessen ’).</summary>
public sealed class L : MarkupExtension
{
    public string de { get; set; } = "";
    public string en { get; set; } = "";
    public override object ProvideValue(IServiceProvider serviceProvider) => Loc.T(de, en);
}

public sealed class App : Application
{
    private readonly string[] _args;
    private readonly EventWaitHandle _showEvent;
    private Tray? _tray;
    private MainWindow? _main;
    private BrowserWindow? _browser;

    internal static BackupService Service { get; private set; } = null!;
    internal static bool Dark { get; private set; }
    internal static new App Current => (App)Application.Current;

    internal App(string[] args, EventWaitHandle showEvent)
    {
        _args = args;
        _showEvent = showEvent;
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
    }

    public static string Version
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0, 0);
            return $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    /// <summary>Mausrad über einer Liste (Ordner, Ausschlüsse, Backups): Hat die Liste selbst nichts zu scrollen oder ist
    /// sie am Anfang bzw. Ende angekommen, geht das Rad an das Fenster dahinter – sonst bliebe das Fenster stehen, sobald
    /// der Mauszeiger über einer Liste ist.</summary>
    private static void ForwardWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        if (e.Handled || sender is not ListBox list) return;
        var inner = FindScrollViewer(list);
        var canScroll = inner is { ScrollableHeight: > 0 }
                        && (e.Delta > 0 ? inner.VerticalOffset > 0 : inner.VerticalOffset < inner.ScrollableHeight);
        if (canScroll) return;
        e.Handled = true;
        if (System.Windows.Media.VisualTreeHelper.GetParent(list) is UIElement parent)
            parent.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = UIElement.MouseWheelEvent, Source = list });
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject element)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(element); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(element, i);
            if (child is ScrollViewer viewer) return viewer;
            if (FindScrollViewer(child) is { } found) return found;
        }
        return null;
    }

    public static int Build => Assembly.GetExecutingAssembly().GetName().Version?.Revision ?? 0;
    public static string Title => $"TimeBackupBox {Version} (Build {Build})" + (Paths.IsDev ? " [Dev]" : "");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string? Arg(string name)
        {
            var i = Array.IndexOf(_args, name);
            return i >= 0 && i + 1 < _args.Length ? _args[i + 1] : null;
        }
        // Sprache: Windows-Anzeigesprache (Deutsch bei de-*, sonst Englisch); --lang de|en überschreibt das. Vor allem
        // anderen, damit auch die ersten Protokollzeilen schon in der richtigen Sprache stehen.
        if (Arg("--lang") is { } lang) Loc.German = lang.StartsWith("de", StringComparison.OrdinalIgnoreCase);
        var migrated = Paths.MigrateLegacy(); // vor dem ersten Protokolleintrag, der den neuen Datenordner anlegt
        EventManager.RegisterClassHandler(typeof(ListBox), UIElement.PreviewMouseWheelEvent, new System.Windows.Input.MouseWheelEventHandler(ForwardWheel));
        DispatcherUnhandledException += (_, a) =>
        {
            Log.Write(Loc.T("Absturz: ", "Crash: ") + a.Exception);
            var text = a.Exception.Message + "\n\n" + Loc.T("Details im Protokoll: ", "Details in the log: ") + Log.FilePath;
            try { Dialogs.Show(text, Title, MessageBoxButton.OK, MessageBoxImage.Error); }
            catch { MessageBox.Show(text, Title, MessageBoxButton.OK, MessageBoxImage.Error); } // falls die Oberfläche selbst kaputt ist
            a.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, a) => Log.Write(Loc.T("Absturz: ", "Crash: ") + a.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, a) => { Log.Write(Loc.T("Hintergrundaufgabe: ", "Background task: ") + a.Exception.Message); a.SetObserved(); };

        var appearance = Arg("--appearance")?.ToLowerInvariant();
        Dark = appearance switch { "dark" => true, "light" => false, _ => Native.SystemUsesDarkTheme() };
#pragma warning disable WPF0001
        ThemeMode = appearance switch { "dark" => ThemeMode.Dark, "light" => ThemeMode.Light, _ => ThemeMode.System };
#pragma warning restore WPF0001
        // Eigene Stile app-weit, damit auch die Dialoge (Über, Rückfragen) sie nutzen können.
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Styles.xaml") });
        if (appearance == null)
            SystemEvents.UserPreferenceChanged += (_, _) => Dispatcher.BeginInvoke(() => Dark = Native.SystemUsesDarkTheme());

        Log.Write("— " + Title + " — " + Environment.ProcessPath);
        if (migrated != null) Log.Write(migrated);
        Service = new BackupService();
        Service.Notify += (title, text, error) => _tray?.Balloon(title, text, error);
        Service.Changed += () => Dispatcher.BeginInvoke(() => _tray?.Refresh());
        Autostart.Apply(Service.Settings.StartWithWindows);

        _tray = new Tray(ShowMain, ShowBrowser, Quit);
        Service.Start();

        new Thread(() =>
        {
            while (_showEvent.WaitOne()) Dispatcher.BeginInvoke(ShowMain);
        }) { IsBackground = true, Name = "ShowWaiter" }.Start();

        if (_args.Contains("--browse")) ShowBrowser();
        else if (!_args.Contains("--tray")) ShowMain();
    }

    internal void ShowMain()
    {
        if (_main == null)
        {
            _main = new MainWindow();
            _main.Closed += (_, _) => _main = null;
        }
        _main.Show();
        if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
        _main.Activate();
    }

    internal void ShowBrowser()
    {
        if (_browser != null) { _browser.Activate(); return; }
        var dest = Service.ResolveDestination();
        if (dest == null || !Directory.Exists(dest))
        {
            Dialogs.Show(Service.Settings.Destination == null
                    ? Loc.T("Es ist noch kein Backup-Volume ausgewählt.", "No backup disk has been selected yet.")
                    : Loc.T($"Das Backup-Volume „{Service.DestinationName}“ ist nicht verbunden.\n\nSchließe es an und versuche es erneut.",
                            $"The backup disk “{Service.DestinationName}” is not connected.\n\nConnect it and try again."),
                Title, MessageBoxButton.OK, MessageBoxImage.Information);
            if (Service.Settings.Destination == null) ShowMain();
            return;
        }
        _browser = new BrowserWindow(new BackupStore(dest));
        _browser.Closed += (_, _) => _browser = null;
        _browser.Show();
        _browser.Activate();
    }

    internal void Quit()
    {
        // Die Systemsicherung läuft als eigener Dienst weiter; nur ein Backup in der App selbst wird angehalten.
        if (Service.Running && !Service.SystemMode &&
            Dialogs.Show(Loc.T("Gerade läuft ein Backup. Trotzdem beenden? Es wird beim nächsten Start fortgesetzt.",
                                  "A backup is in progress. Quit anyway? It will resume next time."),
                Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (!Service.SystemMode) Service.Stop();
        Service.WaitIdle(TimeSpan.FromSeconds(10));
        _tray?.Dispose();
        Shutdown();
    }

    internal static void About(Window? owner = null) => Dialogs.About(owner);

    public const string KofiUrl = "https://ko-fi.com/C5H12AP4UV";

    /// <summary>Öffnet die Ko-fi-Seite im Standardbrowser; klappt das nicht, steht die Adresse zum Abschreiben da.</summary>
    internal static void OpenKofi()
    {
        try { Process.Start(new ProcessStartInfo(KofiUrl) { UseShellExecute = true }); }
        catch (Exception ex)
        {
            Log.Write("Browser: " + ex.Message);
            Dialogs.Show(Loc.T("Der Browser ließ sich nicht öffnen. Die Adresse lautet:\n", "The browser could not be opened. The address is:\n") + KofiUrl,
                Title, MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    internal static void OpenInExplorer(string path, bool select = false)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", select ? $"/select,\"{path}\"" : $"\"{path}\"") { UseShellExecute = true }); }
        catch (Exception ex) { Log.Write("Explorer: " + ex.Message); }
    }
}

/// <summary>Autostart über HKCU\…\Run (braucht keine Administratorrechte); startet still im Infobereich.</summary>
internal static class Autostart
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static void Apply(bool on)
    {
        if (Paths.IsDev) return; // die Entwickler-Instanz trägt sich nie ein
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(Key);
            // Eintrag der Vorgängerversion „TimeBox“ entfernen (nur unseren, erkennbar an TimeBox.exe/TimeBox-NET.exe mit --tray).
            if (k.GetValue("TimeBox") is string old && old.Contains("--tray") && (old.Contains("TimeBox.exe") || old.Contains("TimeBox-NET.exe")))
                k.DeleteValue("TimeBox");
            if (on && Environment.ProcessPath is { } exe) k.SetValue(Paths.AppName, $"\"{exe}\" --tray");
            else if (k.GetValue(Paths.AppName) != null) k.DeleteValue(Paths.AppName);
        }
        catch (Exception ex) { Log.Write("Autostart: " + ex.Message); }
    }
}

internal static partial class Native
{
    public static bool SystemUsesDarkTheme()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public int BatteryLifeTime, BatteryFullLifeTime;
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

    /// <summary>true nur, wenn sicher auf Akku (ACLineStatus 0); Desktop-PCs melden 1 oder 255.</summary>
    public static bool OnBattery() => GetSystemPowerStatus(out var s) && s.ACLineStatus == 0;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetForegroundWindow(IntPtr hwnd);
}

internal sealed class Tray : IDisposable
{
    private const int WM_TRAY = 0x8001; // WM_APP + 1
    private readonly HwndSource _source;
    private readonly IntPtr _icon;
    private readonly Action _open, _browse, _quit;
    private readonly uint _taskbarCreated = TrayNative.RegisterWindowMessage("TaskbarCreated");
    private string _tip = App.Title;

    public Tray(Action open, Action browse, Action quit)
    {
        _open = open;
        _browse = browse;
        _quit = quit;
        // Unsichtbares Popup-Fenster, damit das Menü Vordergrund bekommt und beim Wegklicken schließt.
        _source = new HwndSource(new HwndSourceParameters("TimeBackupBoxTray") { Width = 0, Height = 0, WindowStyle = unchecked((int)0x80000000) });
        _source.AddHook(WndProc);
        var size = TrayNative.GetSystemMetrics(49); // SM_CXSMICON
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico"))
        {
            var ico = new byte[s!.Length];
            s.ReadExactly(ico);
            _icon = FromIco(ico, size);
        }
        Refresh(false);
        Send(0 /*NIM_ADD*/, 0x1 | 0x2 | 0x4, null);
    }

    private void Send(uint message, uint flags, (string Title, string Text, bool Error)? balloon)
    {
        var d = new TrayNative.NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<TrayNative.NOTIFYICONDATAW>(), hWnd = _source.Handle, uID = 1,
            uFlags = flags, uCallbackMessage = WM_TRAY, hIcon = _icon, szTip = _tip,
            szInfo = "", szInfoTitle = "",
        };
        if (balloon is { } b)
        {
            d.uFlags |= 0x10; // NIF_INFO
            d.szInfoTitle = b.Title.Length > 63 ? b.Title[..63] : b.Title;
            d.szInfo = b.Text.Length > 255 ? b.Text[..255] : b.Text;
            d.dwInfoFlags = b.Error ? 3u /*NIIF_ERROR*/ : 4u /*NIIF_USER*/;
        }
        TrayNative.Shell_NotifyIconW(message, ref d);
    }

    public void Balloon(string title, string text, bool error) =>
        _source.Dispatcher.BeginInvoke(() => Send(1, 0x2 | 0x4, (title, text, error)));

    public void Refresh() => Refresh(true);

    private void Refresh(bool send)
    {
        _tip = (Paths.IsDev ? "TimeBackupBox [Dev]\n" : "TimeBackupBox\n") + App.Service.StatusLine;
        if (_tip.Length > 127) _tip = _tip[..127];
        if (send) Send(1 /*NIM_MODIFY*/, 0x2 | 0x4, null);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == _taskbarCreated) Send(0, 0x1 | 0x2 | 0x4, null); // Explorer neu gestartet
        if (msg != WM_TRAY) return IntPtr.Zero;
        switch ((int)lParam)
        {
            case 0x0202: _open(); break;     // WM_LBUTTONUP
            case 0x0205: ShowMenu(); break;  // WM_RBUTTONUP
        }
        handled = true;
        return IntPtr.Zero;
    }

    private void ShowMenu()
    {
        var s = App.Service;
        var menu = new ContextMenu { Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };
        MenuItem Item(string text, Action act, bool enabled = true)
        {
            var i = new MenuItem { Header = text, IsEnabled = enabled };
            i.Click += (_, _) => act();
            menu.Items.Add(i);
            return i;
        }
        menu.Items.Add(new MenuItem { Header = s.StatusLine, IsEnabled = false });
        if (s.Running) Item(Loc.T("Backup stoppen", "Stop Backing Up"), s.Stop);
        else Item(Loc.T("Backup jetzt erstellen", "Back Up Now"), () => s.BackupNow(), s.Settings.Destination != null && !s.Deleting);
        menu.Items.Add(new Separator());
        Item(Loc.T("TimeBackupBox öffnen (Zeitreise)", "Enter TimeBackupBox (Time Travel)"), _browse, s.Settings.Destination != null);
        Item(Loc.T("TimeBackupBox-Einstellungen öffnen …", "Open TimeBackupBox Settings…"), _open);
        menu.Items.Add(new Separator());
        var kofi = Item(Loc.T("Spendier mir einen Kaffee (Ko-fi) …", "Buy Me a Coffee (Ko-fi)…"), App.OpenKofi);
        kofi.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0x5F, 0x2E)); // Ko-fi-Orange
        Item(Loc.T("Über TimeBackupBox", "About TimeBackupBox"), () => App.About());
        Item(Loc.T("Beenden", "Quit"), _quit);
        Native.SetForegroundWindow(_source.Handle);
        menu.IsOpen = true;
    }

    /// <summary>Passenden PNG-Eintrag aus der .ico wählen (kleinster ≥ Zielgröße).</summary>
    internal static IntPtr FromIco(byte[] ico, int size)
    {
        int count = BitConverter.ToUInt16(ico, 4), best = -1, bestSize = int.MaxValue;
        for (var i = 0; i < count; i++)
        {
            var w = ico[6 + 16 * i] == 0 ? 256 : ico[6 + 16 * i];
            if (w >= size && w < bestSize) { best = i; bestSize = w; }
        }
        if (best < 0) best = count - 1;
        var len = BitConverter.ToInt32(ico, 6 + 16 * best + 8);
        var off = BitConverter.ToInt32(ico, 6 + 16 * best + 12);
        var png = ico.AsSpan(off, len).ToArray();
        return TrayNative.CreateIconFromResourceEx(png, (uint)png.Length, true, 0x00030000, size, size, 0);
    }

    public void Dispose()
    {
        Send(2 /*NIM_DELETE*/, 0, null);
        TrayNative.DestroyIcon(_icon);
        _source.Dispose();
    }
}

internal static class TrayNative
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern bool Shell_NotifyIconW(uint message, ref NOTIFYICONDATAW data);
    [DllImport("user32.dll")] public static extern IntPtr CreateIconFromResourceEx(byte[] bits, uint size, bool icon, uint version, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
}

internal static class Ui
{
    /// <summary>PNG-Eintrag passender Größe aus der eingebetteten app.ico (WPF-Decoder sind bei PNG-Icons unzuverlässig).</summary>
    public static System.Windows.Media.ImageSource? AppIcon(int size)
    {
        try
        {
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico")!;
            var ico = new byte[s.Length];
            s.ReadExactly(ico);
            int count = BitConverter.ToUInt16(ico, 4), best = count - 1, bestSize = int.MaxValue;
            for (var i = 0; i < count; i++)
            {
                var w = ico[6 + 16 * i] == 0 ? 256 : ico[6 + 16 * i];
                if (w >= size && w < bestSize) { best = i; bestSize = w; }
            }
            var len = BitConverter.ToInt32(ico, 6 + 16 * best + 8);
            var off = BitConverter.ToInt32(ico, 6 + 16 * best + 12);
            var img = new System.Windows.Media.Imaging.BitmapImage();
            img.BeginInit();
            img.StreamSource = new MemoryStream(ico, off, len);
            img.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            img.EndInit();
            img.Freeze();
            return img;
        }
        catch (Exception ex) { Log.Write("Icon: " + ex.Message); return null; }
    }
}
