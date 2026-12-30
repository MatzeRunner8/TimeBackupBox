using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TimeBackupBox.Core;

namespace TimeBackupBox;

/// <summary>Kleine Dialoge ohne eigene XAML-Datei. Alle sind gewöhnliche WPF-Fenster und folgen damit dem hellen oder
/// dunklen Design der App – anders als die MessageBox von Windows, die immer hell bleibt.</summary>
internal static class Dialogs
{
    private static Window Make(Window? owner, string title)
    {
        var w = new Window
        {
            Title = title, Owner = owner, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            ShowInTaskbar = owner == null, MaxWidth = 600, Icon = Ui.AppIcon(32),
        };
        // Ohne Besitzer (aus dem Infobereich) nach vorn holen, sonst verschwindet der Dialog hinter anderen Fenstern.
        if (owner == null) w.Loaded += (_, _) => w.Activate();
        return w;
    }

    private static Button Btn(string text, bool primary = false)
    {
        var b = new Button { Content = text, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 6, 14, 6), MinWidth = 90 };
        // Hauptantwort im Blau der App (wie „Backup jetzt erstellen“); ColorButton kommt aus Styles.xaml.
        if (primary && Application.Current.TryFindResource("ColorButton") is Style s) b.Style = s;
        if (primary) b.IsDefault = true;
        return b;
    }

    // ---------- Meldung (Ersatz für MessageBox.Show) ----------

    public static MessageBoxResult Show(string text, string caption, MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage image = MessageBoxImage.None) =>
        Show(null, text, caption, buttons, image);

    /// <summary>Wie <see cref="MessageBox.Show(Window, string, string, MessageBoxButton, MessageBoxImage)"/>, aber im Design der App.
    /// Eingabetaste = erste Antwort (OK/Ja), Esc oder Schließen = Abbrechen bzw. Nein; Strg+C kopiert den Text.</summary>
    /// <param name="preferred">Antwort, die Eingabetaste wählt (sonst die erste) – bei Gefährlichem „Nein“.</param>
    public static MessageBoxResult Show(Window? owner, string text, string? caption = null, MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage image = MessageBoxImage.None,
                                        MessageBoxResult? preferred = null)
    {
        var w = Make(owner, caption ?? App.Title);
        var answers = buttons switch
        {
            MessageBoxButton.OKCancel => new[] { MessageBoxResult.OK, MessageBoxResult.Cancel },
            MessageBoxButton.YesNo => new[] { MessageBoxResult.Yes, MessageBoxResult.No },
            MessageBoxButton.YesNoCancel => new[] { MessageBoxResult.Yes, MessageBoxResult.No, MessageBoxResult.Cancel },
            _ => new[] { MessageBoxResult.OK },
        };
        var dismiss = answers.Contains(MessageBoxResult.Cancel) ? MessageBoxResult.Cancel : answers.Contains(MessageBoxResult.No) ? MessageBoxResult.No : MessageBoxResult.OK;
        var result = dismiss;

        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        for (var i = 0; i < answers.Length; i++)
        {
            var answer = answers[i];
            var b = Btn(Label(answer), preferred is { } pref ? answer == pref : i == 0);
            if (answer == preferred) w.Loaded += (_, _) => b.Focus();
            if (answer == dismiss) b.IsCancel = true;
            b.Click += (_, _) => { result = answer; w.Close(); };
            row.Children.Add(b);
        }

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        if (Glyph(image) is { } glyph)
        {
            var icon = new TextBlock { Text = glyph.Text, Foreground = glyph.Brush, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 30, Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Top };
            body.Children.Add(icon);
        }
        var message = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 470, FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(message, 1);
        body.Children.Add(message);

        w.Content = new StackPanel { Margin = new Thickness(24, 20, 24, 18), Children = { body, row } };
        w.KeyDown += (_, e) =>
        {
            if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control) { try { Clipboard.SetText(text); } catch { } e.Handled = true; }
        };
        w.ShowDialog();
        return result;
    }

    private static string Label(MessageBoxResult r) => r switch
    {
        MessageBoxResult.Yes => Loc.T("Ja", "Yes"),
        MessageBoxResult.No => Loc.T("Nein", "No"),
        MessageBoxResult.Cancel => Loc.T("Abbrechen", "Cancel"),
        _ => "OK",
    };

    private static (string Text, Brush Brush)? Glyph(MessageBoxImage image) => image switch
    {
        MessageBoxImage.Error => ("", Frozen(0xE0, 0x38, 0x3E)),       // ErrorBadge
        MessageBoxImage.Warning => ("", Frozen(0xE8, 0x89, 0x0C)),     // Warning
        MessageBoxImage.Question => ("", Frozen(0x1F, 0x7A, 0xE0)),    // Unknown (Fragezeichen)
        MessageBoxImage.Information => ("", Frozen(0x2B, 0xB3, 0xC0)), // Info, im Türkis des Icons
        _ => null,
    };

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    // ---------- Über TimeBackupBox ----------

    public static void About(Window? owner)
    {
        var w = Make(owner, Loc.T("Über TimeBackupBox", "About TimeBackupBox"));

        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 14) };
        header.Children.Add(new Image { Source = Ui.AppIcon(128), Width = 64, Height = 64, Margin = new Thickness(0, 0, 16, 0) });
        header.Children.Add(new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = "TimeBackupBox", FontSize = 24, FontWeight = FontWeights.SemiBold },
                new TextBlock { Text = Loc.T($"Version {App.Version} (Build {App.Build})", $"Version {App.Version} (build {App.Build})"), Opacity = 0.7 },
            },
        });

        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, MaxWidth = 480, FontSize = 14,
            Text = Loc.T("Automatische Backups mit Zeitreise für Windows – nach dem Vorbild von Time Machine.\n\n" +
                         "Jedes Backup ist ein vollständiger Ordnerbaum; unveränderte Dateien werden per NTFS-Hardlink übernommen und belegen keinen weiteren Platz.",
                         "Automatic backups with time travel for Windows – modelled on Time Machine.\n\n" +
                         "Every backup is a complete folder tree; unchanged files are carried over as NTFS hard links and take no extra space."),
        };

        var logPath = App.Service.LogPath; // im Systemmodus das Protokoll des Systemdienstes
        var logLink = new Hyperlink(new Run(logPath)) { ToolTip = Loc.T("Protokoll öffnen", "Open log") };
        logLink.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(logPath) { UseShellExecute = true }); } catch { App.OpenInExplorer(Path.GetDirectoryName(logPath)!); }
        };
        var log = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 480, Margin = new Thickness(0, 14, 0, 0), Opacity = 0.85 };
        log.Inlines.Add(new Run(Loc.T("Protokoll: ", "Log: ")));
        log.Inlines.Add(logLink);

        var kofi = new Button
        {
            ToolTip = Loc.T("TimeBackupBox ist kostenlos. Wenn es dir gefällt, kannst du mir über Ko-fi einen Kaffee spendieren – der Knopf öffnet die Seite im Browser.",
                            "TimeBackupBox is free. If you like it, you can buy me a coffee on Ko-fi – the button opens the page in your browser."),
            Content = new Image { Source = new BitmapImage(new Uri("pack://application:,,,/kofi.png")), Height = 30, Stretch = Stretch.Uniform },
            Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center,
        };
        if (Application.Current.TryFindResource("ImageButton") is Style imageStyle) kofi.Style = imageStyle;
        else { kofi.Background = Brushes.Transparent; kofi.BorderThickness = new Thickness(0); kofi.Padding = new Thickness(0); }
        System.Windows.Automation.AutomationProperties.SetName(kofi, Loc.T("Spendier mir einen Kaffee (Ko-fi)", "Buy me a coffee (Ko-fi)"));
        kofi.Click += (_, _) => App.OpenKofi();

        var ok = Btn("OK", true);
        ok.IsCancel = true;
        ok.Click += (_, _) => w.Close();
        var footer = new DockPanel { Margin = new Thickness(0, 20, 0, 0), LastChildFill = false };
        DockPanel.SetDock(kofi, Dock.Left);
        DockPanel.SetDock(ok, Dock.Right);
        footer.Children.Add(kofi);
        footer.Children.Add(ok);

        w.Content = new StackPanel { Margin = new Thickness(24, 20, 24, 18), Children = { header, text, log, footer } };
        w.ShowDialog();
    }

    // ---------- Rettungsstick ----------

    /// <summary>Datenträger für den Rettungsstick wählen und das Löschen bestätigen lassen; null = abgebrochen.
    /// Ungeeignete Datenträger (Windows, Backups, interne Platten, zu klein) stehen mit Grund da, sind aber nicht wählbar.
    /// Nichts ist vorgewählt, und beim Bestätigen ist „Nein“ die Vorgabe – zweimal Eingabetaste löscht nie etwas.</summary>
    /// <param name="blocked">Datenträger mit dem eingestellten Backup-Ziel</param>
    public static DiskInfo? RescueDisk(Window owner, IReadOnlyCollection<int> blocked)
    {
        var w = Make(owner, Loc.T("Rettungsstick erstellen", "Create Rescue Drive"));
        var list = new ListBox { MinHeight = 90, MaxHeight = 220, Margin = new Thickness(0, 12, 0, 0), MinWidth = 520 };
        var create = Btn(Loc.T("Erstellen …", "Create…"), true);
        var refresh = Btn(Loc.T("Neu suchen", "Search Again"));
        var cancel = Btn(Loc.T("Abbrechen", "Cancel"));
        cancel.IsCancel = true;
        DiskInfo? result = null;

        void Fill()
        {
            list.Items.Clear();
            var all = Disks.List();
            foreach (var d in all)
            {
                var why = Disks.Ambiguous(d, all) ? Loc.T("baugleicher Datenträger steckt ebenfalls – bitte einen abziehen", "an identical disk is attached too – please unplug one")
                          : RescueMedia.Unsuitable(d, blocked);
                list.Items.Add(new ListBoxItem
                {
                    Content = d.Describe() + (why != null ? $"  ({why})" : ""), Tag = d, IsEnabled = why == null,
                    Opacity = why == null ? 1 : 0.55, Padding = new Thickness(6, 4, 6, 4),
                });
            }
            list.SelectedItem = null; // bewusst nichts vorwählen
            create.IsEnabled = false;
        }
        list.SelectionChanged += (_, _) => create.IsEnabled = list.SelectedItem != null;
        refresh.Click += (_, _) => Fill();
        cancel.Click += (_, _) => w.Close();
        create.Click += (_, _) =>
        {
            if (list.SelectedItem is not ListBoxItem { Tag: DiskInfo d }) return;
            if (Show(w, Loc.T($"Datenträger {d.Number} – {d.Describe()} – wird vollständig gelöscht und zum Rettungsstick.\n\nWindows fragt gleich nach Administratorrechten. Das Erstellen dauert einige Minuten; ein Fenster zeigt den Fortschritt.\n\nFortfahren?",
                                  $"Disk {d.Number} – {d.Describe()} – will be erased completely and turned into the rescue drive.\n\nWindows will ask for administrator rights. Creating it takes a few minutes; a window shows the progress.\n\nContinue?"),
                     Loc.T("Rettungsstick erstellen", "Create Rescue Drive"), MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            result = d;
            w.Close();
        };

        var intro = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, MaxWidth = 520, FontSize = 14,
            Text = Loc.T("Mit dem Rettungsstick stellst du eine Systemsicherung auf einen leeren oder neuen Datenträger zurück – etwa nach einem Plattenausfall oder auf einem neuen PC. Er beruht auf der Windows-Wiederherstellungsumgebung dieses PCs. Wähle einen USB-Stick mit mindestens 4 GB; er wird dabei vollständig gelöscht."
                         + (Disks.IsUefi() ? "" : "\n\nHinweis: Dieser PC startet im alten BIOS-Modus. Der Stick startet nur auf PCs mit UEFI."),
                         "With the rescue drive you restore a system backup to an empty or new disk – after a disk failure, for example, or onto a new PC. It is based on this PC’s Windows Recovery Environment. Choose a USB drive with at least 4 GB; it will be erased completely."
                         + (Disks.IsUefi() ? "" : "\n\nNote: this PC starts in legacy BIOS mode. The drive only starts on PCs with UEFI.")),
        };
        var buttons = new DockPanel { Margin = new Thickness(0, 16, 0, 0), LastChildFill = false };
        refresh.Margin = new Thickness(0);
        DockPanel.SetDock(refresh, Dock.Left);
        DockPanel.SetDock(cancel, Dock.Right);
        DockPanel.SetDock(create, Dock.Right);
        buttons.Children.Add(refresh);
        buttons.Children.Add(cancel);
        buttons.Children.Add(create);
        w.Content = new StackPanel { Margin = new Thickness(24, 20, 24, 18), Children = { intro, list, buttons } };
        Fill();
        w.ShowDialog();
        return result;
    }

    // ---------- Eingabe und Konflikt ----------

    public static string? Input(Window owner, string prompt, string initial)
    {
        var w = Make(owner, App.Title);
        var box = new TextBox { Text = initial, Margin = new Thickness(0, 10, 0, 14), MinWidth = 360 };
        var ok = Btn("OK", true);
        var cancel = Btn(Loc.T("Abbrechen", "Cancel"));
        cancel.IsCancel = true;
        string? result = null;
        ok.Click += (_, _) => { result = box.Text; w.Close(); };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { ok, cancel } };
        w.Content = new StackPanel { Margin = new Thickness(20), Children = { new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap, MaxWidth = 500 }, box, buttons } };
        w.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        w.ShowDialog();
        return result;
    }

    /// <summary>„Ein neueres Objekt namens … existiert bereits“ – wie bei Time Machine mit drei Antworten und „Für alle“.</summary>
    public static (Conflict? Choice, bool ForAll) Conflict(Window owner, string target, bool many)
    {
        var w = Make(owner, App.Title);
        var name = System.IO.Path.GetFileName(target);
        Conflict? choice = null;
        var all = new CheckBox { Content = Loc.T("Für alle übernehmen", "Apply to all"), Margin = new Thickness(0, 12, 0, 0), Visibility = many ? Visibility.Visible : Visibility.Collapsed };
        var keepOrig = Btn(Loc.T("Original behalten", "Keep Original"));
        var keepBoth = Btn(Loc.T("Beide behalten", "Keep Both"), true);
        var replace = Btn(Loc.T("Ersetzen", "Replace"));
        var cancel = Btn(Loc.T("Abbrechen", "Cancel"));
        cancel.IsCancel = true;
        keepOrig.Click += (_, _) => { choice = Core.Conflict.KeepOriginal; w.Close(); };
        keepBoth.Click += (_, _) => { choice = Core.Conflict.KeepBoth; w.Close(); };
        replace.Click += (_, _) => { choice = Core.Conflict.Replace; w.Close(); };
        cancel.Click += (_, _) => w.Close();
        w.Content = new StackPanel
        {
            Margin = new Thickness(20),
            Children =
            {
                new TextBlock { Text = Loc.T($"„{name}“ existiert bereits an diesem Ort.", $"“{name}” already exists at this location."), FontWeight = FontWeights.SemiBold, FontSize = 14, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = Loc.T("Möchtest du das Original behalten, beide behalten (das wiederhergestellte Objekt bekommt einen neuen Namen) oder das Original durch die Fassung aus dem Backup ersetzen?",
                                             "Do you want to keep the original, keep both (the restored item gets a new name) or replace the original with the version from the backup?"),
                                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), Opacity = 0.8 },
                all,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0), Children = { keepBoth, replace, keepOrig, cancel } },
            },
        };
        w.ShowDialog();
        return (choice, all.IsChecked == true);
    }
}
