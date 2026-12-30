using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Microsoft.Win32;
using TimeBackupBox.Core;

namespace TimeBackupBox;

/// <summary>Die Zeitreise: vorn die Ordneransicht des gewählten Zeitpunkts, dahinter die älteren Fassungen
/// als Fensterstapel im All, rechts die Zeitleiste. „Jetzt“ ist der heutige Stand der Festplatte.</summary>
public partial class BrowserWindow : Window
{
    public sealed class TimeItem
    {
        public Snapshot? Snapshot { get; init; }
        public string Label { get; init; } = "";
        public string Tip { get; init; } = "";
        public bool ShowLabel { get; init; }
        public Visibility LabelVisibility => ShowLabel ? Visibility.Visible : Visibility.Collapsed;
        public double TickHeight { get; set; } = 20;
    }

    public sealed class Entry
    {
        public required string Name { get; init; }
        public required string Original { get; init; }   // Originalpfad auf der Festplatte
        public required string Real { get; init; }       // wo die Daten in diesem Zeitpunkt liegen
        public bool IsDir { get; init; }
        public long Size { get; init; }
        public DateTime Modified { get; init; }
        public string Glyph => IsDir ? "" : Kind switch { _ when ImageExt.Contains(Ext) => "", _ when Ext is ".mp4" or ".mov" or ".mkv" or ".avi" => "", _ when Ext is ".mp3" or ".wav" or ".flac" or ".m4a" => "", _ => "" };
        public Brush GlyphBrush => IsDir ? FolderBrush : FileBrush;
        public string ModifiedText => Modified == default ? "" : Loc.Date(Modified);
        public string SizeText => IsDir ? "–" : Loc.Size(Size);
        public string Ext => System.IO.Path.GetExtension(Name).ToLowerInvariant();
        public string Kind => IsDir ? Loc.T("Ordner", "Folder") : Ext.Length > 1 ? Ext[1..].ToUpperInvariant() + Loc.T("-Datei", " file") : Loc.T("Datei", "File");
        private static readonly HashSet<string> ImageExt = [".jpg", ".jpeg", ".png", ".gif", ".bmp", ".heic", ".webp", ".tif", ".tiff"];
        private static readonly Brush FolderBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xE8, 0xB3, 0x3A)));
        private static readonly Brush FileBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x2B, 0xB3, 0xC0)));
    }

    private static Brush Freeze(Brush b) { b.Freeze(); return b; }

    private readonly BackupStore _store;
    private readonly List<TimeItem> _times = [];
    private readonly Stack<string?> _back = new(), _forward = new();
    private readonly List<Border> _ghosts = [];
    private string? _folder;            // Originalpfad des angezeigten Ordners, null = Übersicht der gesicherten Ordner
    private Snapshot? _current;          // null = Jetzt
    private bool _searching;

    internal BrowserWindow(BackupStore store)
    {
        _store = store;
        InitializeComponent();
        Title = App.Title + " – " + Loc.T("Zeitreise", "Time Travel");
        Icon = Ui.AppIcon(32);

        var dark = App.Dark;
        Panel.Background = new SolidColorBrush(dark ? Color.FromRgb(0x24, 0x26, 0x2C) : Color.FromRgb(0xF7, 0xF8, 0xFA));
        Panel.SetValue(TextElement.ForegroundProperty, dark ? Brushes.White : new SolidColorBrush(Color.FromRgb(0x1B, 0x1B, 0x1F)));

        BuildTimeline();
        Loaded += (_, _) =>
        {
            Layout();
            Timeline.SelectedIndex = _times.Count > 1 ? 1 : 0; // wie Time Machine: gleich das letzte Backup zeigen
            FileList.Focus();
        };
        SizeChanged += (_, _) => Layout();
        PreviewKeyDown += OnKey;
    }

    // ---------- Zeitleiste ----------

    private void BuildTimeline()
    {
        _times.Clear();
        _times.Add(new TimeItem { Label = Loc.T("Jetzt", "Now"), Tip = Loc.T("Heutiger Stand", "Current state"), ShowLabel = true });
        var snaps = _store.List();
        snaps.Reverse();
        string? lastGroup = null;
        var today = DateTime.Today;
        foreach (var s in snaps)
        {
            // Beschriftet wird jeweils das erste Backup eines Tages (letzte Woche), Monats bzw. Jahres.
            string group, label;
            if (s.Date.Date == today) { group = "heute"; label = Loc.T("Heute", "Today"); }
            else if (s.Date.Date == today.AddDays(-1)) { group = "gestern"; label = Loc.T("Gestern", "Yesterday"); }
            else if (s.Date > today.AddDays(-7)) { group = s.Date.ToString("yyyyMMdd"); label = s.Date.ToString("dddd", Loc.Culture); }
            else if (s.Date.Year == today.Year) { group = s.Date.ToString("yyyyMM"); label = s.Date.ToString("MMMM", Loc.Culture); }
            else { group = s.Date.ToString("yyyy"); label = s.Date.Year.ToString(); }
            _times.Add(new TimeItem { Snapshot = s, Label = group != lastGroup ? label : Loc.Date(s.Date), ShowLabel = group != lastGroup, Tip = Loc.Date(s.Date) });
            lastGroup = group;
        }
        Timeline.ItemsSource = _times;
    }

    private void Layout()
    {
        if (!IsLoaded) return;
        var w = ActualWidth;
        var h = ActualHeight;
        Panel.Width = Math.Max(600, (w - 210 - 80) * 0.86);
        Panel.Height = Math.Max(380, h * 0.62);

        var avail = Math.Max(100, h - 40 - 90);
        var tick = Math.Clamp(avail / Math.Max(1, _times.Count), 6, 26);
        foreach (var t in _times) t.TickHeight = tick;
        Timeline.ItemsSource = null;
        Timeline.ItemsSource = _times;
        Timeline.SelectedItem = _times.FirstOrDefault(t => t.Snapshot?.Path == _current?.Path) ?? _times[0];

        DrawStars(w, h);
        Dispatcher.BeginInvoke(DrawGhosts, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void DrawStars(double w, double h)
    {
        Space.Children.Clear();
        Space.Background = new RadialGradientBrush(Color.FromRgb(0x1B, 0x2A, 0x4A), Color.FromRgb(0x03, 0x05, 0x0C)) { Center = new Point(0.5, 0.18), GradientOrigin = new Point(0.5, 0.18), RadiusX = 0.8, RadiusY = 0.9 };
        var rnd = new Random(23);
        for (var i = 0; i < (int)(w * h / 2600); i++)
        {
            var size = rnd.NextDouble() < 0.92 ? rnd.NextDouble() * 1.4 + 0.6 : rnd.NextDouble() * 1.6 + 1.8;
            var star = new Ellipse { Width = size, Height = size, Fill = new SolidColorBrush(Color.FromArgb((byte)rnd.Next(90, 255), 255, 255, (byte)rnd.Next(215, 256))) };
            Canvas.SetLeft(star, rnd.NextDouble() * w);
            Canvas.SetTop(star, rnd.NextDouble() * h);
            Space.Children.Add(star);
        }
    }

    /// <summary>Ältere Zeitpunkte als nach oben in die Ferne gestaffelte Fenster hinter der Ordneransicht.</summary>
    private void DrawGhosts()
    {
        StackLayer.Children.Clear();
        _ghosts.Clear();
        if (Panel.ActualWidth < 10) return;
        var topLeft = Panel.TranslatePoint(new Point(0, 0), Root);
        var olderCount = Math.Min(7, Math.Max(0, _times.Count - 1 - Timeline.SelectedIndex));
        var baseColor = ((SolidColorBrush)Panel.Background).Color;
        for (var i = olderCount; i >= 1; i--)
        {
            var scale = Math.Pow(0.9, i);
            var gw = Panel.ActualWidth * scale;
            var gh = Panel.ActualHeight * scale;
            var g = new Border
            {
                Width = gw, Height = gh, CornerRadius = new CornerRadius(10 * scale),
                Background = new SolidColorBrush(Color.FromArgb((byte)(200 * Math.Pow(0.72, i)), baseColor.R, baseColor.G, baseColor.B)),
                BorderBrush = new SolidColorBrush(Color.FromArgb((byte)(120 * Math.Pow(0.75, i)), 255, 255, 255)),
                BorderThickness = new Thickness(1),
            };
            Canvas.SetLeft(g, topLeft.X + (Panel.ActualWidth - gw) / 2);
            Canvas.SetTop(g, topLeft.Y - Panel.ActualHeight * 0.075 * i * (1 + i * 0.12));
            StackLayer.Children.Add(g);
            _ghosts.Add(g);
        }
    }

    private void Timeline_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Timeline.SelectedItem is not TimeItem t) return;
        var older = _current == null ? t.Snapshot != null : t.Snapshot != null && t.Snapshot.Date < _current.Date;
        if (t.Snapshot?.Path == _current?.Path && FileList.ItemsSource != null) return;
        _current = t.Snapshot;
        DateTitle.Text = t.Snapshot == null ? Loc.T("Jetzt", "Now") : Loc.Date(t.Snapshot.Date);
        var info = t.Snapshot?.Info;
        DateSub.Text = t.Snapshot == null ? Loc.T("Heutiger Stand deiner Dateien – wähle rechts einen früheren Zeitpunkt", "The current state of your files – pick an earlier time on the right")
            : info != null ? Loc.T($"{info.FilesSeen:N0} Dateien · {Loc.Size(info.BytesCopied)} neu in diesem Backup", $"{info.FilesSeen:N0} files · {Loc.Size(info.BytesCopied)} new in this backup") : "";
        OlderButton.IsEnabled = Timeline.SelectedIndex < _times.Count - 1;
        NewerButton.IsEnabled = Timeline.SelectedIndex > 0;
        Timeline.ScrollIntoView(t);
        LoadFolder(keepSelection: true);
        Animate(older);
        DrawGhosts();
    }

    private void Animate(bool older)
    {
        var shift = new DoubleAnimation(older ? -40 : 40, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        PanelShift.BeginAnimation(TranslateTransform.YProperty, shift);
        Panel.BeginAnimation(OpacityProperty, new DoubleAnimation(0.35, 1, TimeSpan.FromMilliseconds(260)));
    }

    private void Older_Click(object sender, RoutedEventArgs e) { if (Timeline.SelectedIndex < _times.Count - 1) Timeline.SelectedIndex++; }
    private void Newer_Click(object sender, RoutedEventArgs e) { if (Timeline.SelectedIndex > 0) Timeline.SelectedIndex--; }

    // ---------- Ordneransicht ----------

    private IEnumerable<string> Roots()
    {
        var list = App.Service.Settings.Sources.ToList();
        // Die Quellen des gewählten Backups immer – auch eine, die in den jüngsten Backups nicht mehr vorkommt.
        if (_current?.Info is { } current) list.AddRange(current.Sources);
        foreach (var s in _store.List().AsEnumerable().Reverse().Take(10))
            if (s.Info is { } i) list.AddRange(i.Sources);
        return list.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private string RealPath(string original) => _current == null ? original : Restore.InSnapshot(_current, original);

    private void Navigate(string? folder)
    {
        if (folder == _folder) return;
        _back.Push(_folder);
        _forward.Clear();
        _folder = folder;
        LoadFolder(false);
    }

    private void LoadFolder(bool keepSelection)
    {
        var selected = keepSelection ? FileList.SelectedItems.Cast<Entry>().Select(x => x.Original).ToHashSet(StringComparer.OrdinalIgnoreCase) : [];
        _searching = false;
        SearchBox.Text = "";
        var items = new List<Entry>();
        string? empty = null;
        if (_folder == null)
        {
            foreach (var r in Roots())
            {
                var real = RealPath(r);
                if (!Directory.Exists(real)) continue;
                items.Add(new Entry { Name = System.IO.Path.GetFileName(r.TrimEnd('\\')) is { Length: > 0 } n ? $"{n}  ({System.IO.Path.GetDirectoryName(r)})" : r, Original = r, Real = real, IsDir = true, Modified = SafeTime(real, true) });
            }
            if (items.Count == 0) empty = _current == null ? Loc.T("Keine gesicherten Ordner gefunden.", "No backed-up folders found.") : Loc.T("Dieses Backup enthält keine Ordner.", "This backup contains no folders.");
            PathText.Text = Loc.T("Gesicherte Ordner", "Backed-Up Folders");
        }
        else
        {
            var real = RealPath(_folder);
            PathText.Text = _folder;
            if (!Directory.Exists(real)) empty = Loc.T("Diesen Ordner gab es zu diesem Zeitpunkt nicht.", "This folder did not exist at this point in time.");
            else
            {
                try
                {
                    foreach (var fs in new DirectoryInfo(real).EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 }))
                    {
                        if (IsLink(fs)) continue; // Verknüpfungspunkte werden nicht gesichert
                        var isDir = fs is DirectoryInfo;
                        items.Add(new Entry
                        {
                            Name = fs.Name, Original = System.IO.Path.Combine(_folder, fs.Name), Real = fs.FullName, IsDir = isDir,
                            Size = isDir ? 0 : ((FileInfo)fs).Length, Modified = fs.LastWriteTime,
                        });
                    }
                }
                catch (Exception ex) { empty = ex.Message; }
                if (items.Count == 0 && empty == null) empty = Loc.T("Dieser Ordner ist leer.", "This folder is empty.");
            }
        }
        items = items.OrderByDescending(i => i.IsDir).ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        FileList.ItemsSource = items;
        foreach (var i in items.Where(i => selected.Contains(i.Original))) FileList.SelectedItems.Add(i);
        EmptyText.Text = empty ?? "";
        EmptyText.Visibility = empty == null ? Visibility.Collapsed : Visibility.Visible;
        BackButton.IsEnabled = _back.Count > 0;
        ForwardButton.IsEnabled = _forward.Count > 0;
        UpButton.IsEnabled = _folder != null;
        RootList.SelectionChanged -= RootList_SelectionChanged;
        RootList.ItemsSource = Roots().ToList();
        RootList.SelectedItem = _folder == null ? null : RootList.Items.Cast<string>().FirstOrDefault(r => IsUnder(_folder, r));
        RootList.SelectionChanged += RootList_SelectionChanged;
        UpdateStatus();
    }

    /// <summary>Junction, Symlink o. Ä. – aber nicht OneDrive-Ordner und andere Reparse-Punkte mit echten Daten.</summary>
    private static bool IsLink(FileSystemInfo fs)
    {
        try { return (fs.Attributes & FileAttributes.ReparsePoint) != 0 && !ExclusionRules.HoldsData(FileOps.ReparseTag(fs.FullName)); }
        catch { return true; }
    }

    private static DateTime SafeTime(string p, bool dir)
    {
        try { return dir ? Directory.GetLastWriteTime(p) : File.GetLastWriteTime(p); } catch { return default; }
    }

    private static bool IsUnder(string path, string root) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    private (Snapshot? For, BackupInfo? Info) _infoCache;

    /// <summary>Angaben zum gewählten Backup (einmal je Backup gelesen).</summary>
    private BackupInfo? CurrentInfo()
    {
        if (_current == null) return null;
        if (_infoCache.For != _current) _infoCache = (_current, _current.Info);
        return _infoCache.Info;
    }

    private void UpdateStatus()
    {
        var items = (FileList.ItemsSource as IEnumerable<Entry>)?.ToList() ?? [];
        var sel = FileList.SelectedItems.Count;
        StatusText.Text = (sel > 0 ? Loc.T($"{sel} von {items.Count} ausgewählt", $"{sel} of {items.Count} selected") : Loc.T($"{items.Count} Objekte", $"{items.Count} items"))
                          + (_current == null ? Loc.T(" · Jetzt (Festplatte)", " · Now (disk)") : " · " + Loc.BackupOf(_current.Date))
                          // Nicht lesbare Dateien stehen in diesem Backup in ihrer zuletzt gesicherten Fassung.
                          + (CurrentInfo() is { FilesCarried: > 0 } ci ? Loc.T($" · {ci.FilesCarried:N0} ältere Fassungen übernommen (nicht lesbar)", $" · {ci.FilesCarried:N0} older versions carried over (not readable)") : "");
        RestoreButton.IsEnabled = _current != null && sel > 0;
        MenuRestore.IsEnabled = MenuRestoreTo.IsEnabled = _current != null && sel > 0;
    }

    private void FileList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateStatus();

    private void RootList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RootList.SelectedItem is string r) Navigate(r);
    }

    private void FileList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FileList.SelectedItem is Entry en) Activate(en);
    }

    private void Activate(Entry en)
    {
        if (en.IsDir) Navigate(en.Original);
        else OpenEntry(en);
    }

    private void FileList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && FileList.SelectedItem is Entry en) { Activate(en); e.Handled = true; }
        else if (e.Key == Key.Back) { Back_Click(sender, e); e.Handled = true; }
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_back.Count == 0) return;
        _forward.Push(_folder);
        _folder = _back.Pop();
        LoadFolder(false);
    }

    private void Forward_Click(object sender, RoutedEventArgs e)
    {
        if (_forward.Count == 0) return;
        _back.Push(_folder);
        _folder = _forward.Pop();
        LoadFolder(false);
    }

    private void Up_Click(object sender, RoutedEventArgs e)
    {
        if (_folder == null) return;
        var root = Roots().FirstOrDefault(r => r.TrimEnd('\\').Equals(_folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        Navigate(root != null ? null : System.IO.Path.GetDirectoryName(_folder));
    }

    // ---------- Suche ----------

    private void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_searching && SearchBox.Text.Length == 0) { LoadFolder(false); return; }
        var view = CollectionViewSource.GetDefaultView(FileList.ItemsSource);
        if (view == null) return;
        var q = SearchBox.Text.Trim();
        view.Filter = q.Length == 0 ? null : o => ((Entry)o).Name.Contains(q, StringComparison.CurrentCultureIgnoreCase);
        UpdateStatus();
    }

    /// <summary>Eingabetaste: auch in allen Unterordnern dieses Zeitpunkts suchen (höchstens 2000 Treffer).</summary>
    private void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { SearchBox.Text = ""; FileList.Focus(); e.Handled = true; return; }
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        var q = SearchBox.Text.Trim();
        if (q.Length == 0) return;
        var bases = _folder != null ? [_folder] : Roots().ToList();
        var snapshot = _current;
        Cursor = Cursors.Wait;
        StatusText.Text = Loc.T("Suche läuft …", "Searching…");
        Task.Run(() =>
        {
            // Eigene Rekursion statt RecurseSubdirectories: steigt in OneDrive-Ordner hinab, folgt aber keiner Junction.
            var hits = new List<Entry>();
            var pattern = "*" + q + "*";
            var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
            foreach (var b in bases)
            {
                var real = snapshot == null ? b : Restore.InSnapshot(snapshot, b);
                if (!Directory.Exists(real)) continue;
                var stack = new Stack<DirectoryInfo>([new DirectoryInfo(real)]);
                while (stack.Count > 0 && hits.Count < 2000)
                {
                    try
                    {
                        foreach (var fs in stack.Pop().EnumerateFileSystemInfos("*", options))
                        {
                            if (IsLink(fs)) continue;
                            if (fs is DirectoryInfo sub) stack.Push(sub);
                            if (!ExclusionRules.Wildcard(fs.Name, pattern)) continue;
                            var rel = System.IO.Path.GetRelativePath(real, fs.FullName);
                            hits.Add(new Entry { Name = rel, Original = System.IO.Path.Combine(b, rel), Real = fs.FullName, IsDir = fs is DirectoryInfo, Size = fs is FileInfo fi ? fi.Length : 0, Modified = fs.LastWriteTime });
                            if (hits.Count >= 2000) break;
                        }
                    }
                    catch (Exception ex) { Log.Write(Loc.T("Suche: ", "Search: ") + ex.Message); }
                }
            }
            return hits;
        }).ContinueWith(t => Dispatcher.BeginInvoke(() =>
        {
            Cursor = null;
            if (snapshot?.Path != _current?.Path) return;
            _searching = true;
            FileList.ItemsSource = t.Result;
            EmptyText.Text = t.Result.Count == 0 ? Loc.T("Nichts gefunden.", "Nothing found.") : "";
            EmptyText.Visibility = t.Result.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateStatus();
        }));
    }

    // ---------- Öffnen und Wiederherstellen ----------

    /// <summary>Öffnet eine Kopie: Backup-Dateien sind Hardlinks, ein Speichern im Programm würde sonst mehrere Backups verändern.</summary>
    private void OpenEntry(Entry en)
    {
        try
        {
            var path = en.Real;
            if (_current != null)
            {
                var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "TimeBackupBox", BackupStore.NameFor(_current.Date));
                Directory.CreateDirectory(dir);
                path = System.IO.Path.Combine(dir, System.IO.Path.GetFileName(en.Real));
                if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);
                File.Copy(en.Real, path, true);
                File.SetAttributes(path, FileAttributes.ReadOnly);
            }
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) { Dialogs.Show(this, ex.Message, App.Title, MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (FileList.SelectedItem is Entry en) { if (en.IsDir) Navigate(en.Original); else OpenEntry(en); }
    }

    private void ShowInExplorer_Click(object sender, RoutedEventArgs e)
    {
        if (FileList.SelectedItem is Entry en) App.OpenInExplorer(en.Real, select: true);
    }

    private void Restore_Click(object sender, RoutedEventArgs e) => RestoreSelected(null);

    private void RestoreTo_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = Loc.T("Wiederherstellen nach", "Restore to") };
        if (dlg.ShowDialog(this) == true) RestoreSelected(dlg.FolderName);
    }

    private void RestoreSelected(string? targetFolder)
    {
        if (_current == null) return;
        var entries = FileList.SelectedItems.Cast<Entry>().ToList();
        if (entries.Count == 0) return;
        // Erst alle Rückfragen stellen, dann im Hintergrund kopieren.
        var jobs = new List<(string From, string To, Conflict Choice)>();
        Conflict? forAll = null;
        // Zielpfade vorab verteilen: zwei Treffer gleichen Namens (A\Bericht.txt, B\Bericht.txt) bekommen eigene Namen.
        var targets = Restore.DistinctTargets(entries.Select(en =>
            (targetFolder != null ? System.IO.Path.Combine(targetFolder, System.IO.Path.GetFileName(en.Real)) : en.Original, en.IsDir)).ToList());
        for (var k = 0; k < entries.Count; k++)
        {
            var en = entries[k];
            var to = targets[k];
            // Ohne Rückfrage wird nie ersetzt: was jetzt frei ist und beim Kopieren belegt ist, bekommt einen eigenen Namen.
            var choice = Conflict.KeepBoth;
            if (File.Exists(to) || Directory.Exists(to))
            {
                if (forAll is { } fa) choice = fa;
                else
                {
                    var (c, all) = Dialogs.Conflict(this, to, entries.Count > 1);
                    if (c == null) return;
                    choice = c.Value;
                    if (all) forAll = choice;
                }
            }
            jobs.Add((en.Real, to, choice));
        }
        Cursor = Cursors.Wait;
        RestoreButton.IsEnabled = false;
        StatusText.Text = Loc.T("Wird wiederhergestellt …", "Restoring…");
        Task.Run(() =>
        {
            var done = new List<string>();
            var errors = new List<string>();
            foreach (var (from, to, choice) in jobs)
            {
                try { if (Restore.Run(from, to, choice) is { } p) done.Add(p); }
                catch (Exception ex) { errors.Add($"{System.IO.Path.GetFileName(to)}: {ex.Message}"); Log.Write(Loc.T($"Wiederherstellen fehlgeschlagen: {from} → {to}: {ex}", $"Restore failed: {from} → {to}: {ex}")); }
            }
            return (done, errors);
        }).ContinueWith(t => Dispatcher.BeginInvoke(() =>
        {
            Cursor = null;
            var (done, errors) = t.Result;
            if (errors.Count > 0)
            {
                Dialogs.Show(this, Loc.T("Nicht alles konnte wiederhergestellt werden:\n\n", "Not everything could be restored:\n\n") + string.Join("\n", errors.Take(10)),
                    App.Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                UpdateStatus();
                return;
            }
            // Wie Time Machine: nach dem Wiederherstellen zurück in die Gegenwart, das Ergebnis im Explorer zeigen.
            if (done.Count > 0) App.OpenInExplorer(done[0], select: true);
            Close();
        }));
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !SearchBox.IsKeyboardFocusWithin) { Close(); e.Handled = true; }
        else if (e.Key == Key.PageUp || (e.Key == Key.Up && Keyboard.Modifiers == ModifierKeys.Control)) { Older_Click(sender, e); e.Handled = true; }
        else if (e.Key == Key.PageDown || (e.Key == Key.Down && Keyboard.Modifiers == ModifierKeys.Control)) { Newer_Click(sender, e); e.Handled = true; }
        else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) { SearchBox.Focus(); e.Handled = true; }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        PreviewKeyDown -= OnKey;
    }
}
