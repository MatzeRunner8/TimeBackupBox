using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using TimeBackupBox.Core;

namespace TimeBackupBox;

public partial class MainWindow : Window
{
    private sealed record BackupRow(Snapshot Snapshot, string DateText, string CopiedText, string FilesText);

    private readonly BackupService _s = App.Service;
    private bool _loading;
    private string? _listedFor;
    private BitLockerState _crypt = BitLockerState.Unknown;
    private DateTime? _oldest;   // ältestes Backup, beim Auflisten ermittelt (nicht bei jeder Fortschrittsmeldung)
    private string _detailPath = "";  // gerade gesicherte Datei, ungekürzt (wird bei Größenänderung neu eingepasst)

    public MainWindow()
    {
        InitializeComponent();
        Title = App.Title;
        Icon = Ui.AppIcon(32);
        LogoImage.Source = Ui.AppIcon(128);

        FrequencyBox.ItemsSource = new[]
        {
            Loc.T("Manuell", "Manually"), Loc.T("Jede Stunde automatisch", "Automatically every hour"),
            Loc.T("Jeden Tag automatisch", "Automatically every day"), Loc.T("Jede Woche automatisch", "Automatically every week"),
        };
        CompressionBox.ItemsSource = new[]
        {
            Loc.T("Aus", "Off"), Loc.T("Schnell (XPRESS4K)", "Fast (XPRESS4K)"),
            Loc.T("Stark – empfohlen (XPRESS16K)", "Strong – recommended (XPRESS16K)"), Loc.T("Maximal – langsam (LZX)", "Maximum – slow (LZX)"),
        };
        LoadOptions();
        _s.Changed += OnChanged;
        Closed += (_, _) => _s.Changed -= OnChanged;
        DetailText.SizeChanged += (_, _) => { if (_detailPath.Length > 0) DetailText.Text = FitPath(_detailPath); };
        Activated += (_, _) => { RefreshCrypt(); Refresh(); };
        RefreshCrypt();
        Refresh();
        RefreshBackups();
    }

    private string? Drive => BitLocker.DriveOf(_s.ResolveDestination());

    /// <summary>BitLocker-Zustand lesen (Shell-Abfrage, darum nicht bei jeder Fortschrittsmeldung).</summary>
    private void RefreshCrypt() => _crypt = _s.Settings.Destination == null ? BitLockerState.NotAvailable : BitLocker.State(Drive);

    private void ShowCrypt()
    {
        var known = _crypt is not (BitLockerState.Unknown or BitLockerState.NotAvailable);
        CryptPanel.Visibility = CryptButtons.Visibility = known ? Visibility.Visible : Visibility.Collapsed;
        if (!known) return;
        var safe = _crypt is BitLockerState.On or BitLockerState.Locked;
        CryptIcon.Text = safe || _crypt == BitLockerState.Encrypting ? "\uE72E" : "\uE785"; // Schloss zu / offen
        CryptIcon.Foreground = (System.Windows.Media.Brush)FindResource(safe ? "OkBrush" : _crypt == BitLockerState.Off ? "WarnBrush" : "TealBrush");
        CryptText.Text = BitLocker.Describe(_crypt) + (_crypt == BitLockerState.Off
            ? Loc.T(" – wer das Laufwerk hat, kann die Backups lesen", " – anyone with the drive can read the backups") : "");
        EncryptButton.Visibility = _crypt == BitLockerState.Off ? Visibility.Visible : Visibility.Collapsed;
        UnlockButton.Visibility = _crypt == BitLockerState.Locked ? Visibility.Visible : Visibility.Collapsed;
        ManageButton.Visibility = _crypt is BitLockerState.On or BitLockerState.Encrypting or BitLockerState.Decrypting or BitLockerState.Suspended ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Encrypt_Click(object sender, RoutedEventArgs e)
    {
        if (Drive is not { } d) return;
        if (Dialogs.Show(this, Loc.T($"Windows verschlüsselt das ganze Laufwerk {d} mit BitLocker. Du legst dabei ein Passwort fest und bekommst einen Wiederherstellungsschlüssel – bewahre ihn gut auf: ohne Passwort und Schlüssel sind die Backups verloren.\n\n" +
                                        "Die vorhandenen Backups bleiben erhalten, und TimeBackupBox sichert während der Verschlüsselung weiter. Tipp: „Automatisch entsperren“ auf diesem PC einschalten, damit die stündlichen Backups ohne Passwortabfrage laufen.\n\n" +
                                        "Assistenten jetzt öffnen? (Windows fragt nach Administratorrechten.)",
                                        $"Windows encrypts the whole drive {d} with BitLocker. You set a password and receive a recovery key – keep it safe: without password and key the backups are lost.\n\n" +
                                        "Existing backups are kept, and TimeBackupBox keeps backing up while encryption runs. Tip: turn on “auto-unlock” on this PC so hourly backups run without a password prompt.\n\n" +
                                        "Open the wizard now? (Windows asks for administrator rights.)"),
                App.Title, MessageBoxButton.YesNo, MessageBoxImage.Information) != MessageBoxResult.Yes) return;
        if (!BitLocker.Encrypt(d)) NoBitLocker();
    }

    private void Unlock_Click(object sender, RoutedEventArgs e)
    {
        if (Drive is { } d && !BitLocker.Unlock(d)) NoBitLocker();
    }

    private void ManageCrypt_Click(object sender, RoutedEventArgs e)
    {
        if (Drive is { } d && !BitLocker.Manage(d)) NoBitLocker();
    }

    private void NoBitLocker() => Dialogs.Show(this,
        Loc.T("BitLocker ließ sich nicht starten. Laufwerke verschlüsseln kann nur Windows Pro, Enterprise oder Education; Windows Home kann BitLocker-Laufwerke nur entsperren und benutzen.",
              "BitLocker could not be started. Only Windows Pro, Enterprise or Education can encrypt drives; Windows Home can only unlock and use BitLocker drives."),
        App.Title, MessageBoxButton.OK, MessageBoxImage.Information);

    private void OnChanged() => Dispatcher.BeginInvoke(() =>
    {
        var wasRunning = RunBar.Visibility == Visibility.Visible;
        Refresh();
        if (wasRunning && !_s.Running) RefreshBackups();
    });

    private void LoadOptions()
    {
        _loading = true;
        var st = _s.Settings;
        FrequencyBox.SelectedIndex = (int)st.Frequency;
        CompressionBox.SelectedIndex = (int)st.Compression;
        BatteryBox.IsChecked = st.BackupOnBattery;
        CompareBox.IsChecked = st.CompareContent;
        LimitBox.IsChecked = st.DiskLimitGB > 0;
        LimitText.Text = st.DiskLimitGB > 0 ? st.DiskLimitGB.ToString() : "500";
        AutostartBox.IsChecked = st.StartWithWindows;
        NotifyBox.IsChecked = st.Notifications;
        SystemBox.IsChecked = _s.SystemMode;
        SystemBox.IsEnabled = SystemBackup.Available;
        SystemHint.Text = !SystemBackup.Available
            ? Loc.T("Nur in der installierten Fassung (TimeBackupBox-Setup.exe): die Schattenkopie braucht Systemrechte.",
                    "Only in the installed version (TimeBackupBox-Setup.exe): the shadow copy needs system rights.")
            : (_s.SystemMode
                ? Loc.T("Sichert das ganze Laufwerk C: aus einer Schattenkopie – samt geöffneter Dateien, Berechtigungen und Verknüpfungen –, damit sich der PC komplett wiederherstellen lässt. Läuft als Systemdienst; lesen können die Backups nur du und Administratoren.",
                        "Backs up the whole C: drive from a shadow copy – including open files, permissions and links – so the PC can be restored completely. Runs as a system service; only you and administrators can read the backups.")
                : Loc.T("Statt nur deiner Ordner das ganze Laufwerk C: – Windows, Programme und Einstellungen – aus einer Schattenkopie, damit sich der PC komplett wiederherstellen lässt.",
                        "Instead of just your folders, the whole C: drive – Windows, programs and settings – from a shadow copy, so the PC can be restored completely."))
              + Loc.T(" Alpha-Version: noch in Erprobung – behalte zusätzlich eine bewährte Sicherung.", " Alpha version: still being tested – keep a proven backup as well.");
        RescueButton.Visibility = SystemBackup.Available && File.Exists(RescueExe) ? Visibility.Visible : Visibility.Collapsed;
        SourceList.ItemsSource = st.Sources.ToList();
        ExclusionList.ItemsSource = st.Exclusions.ToList();
        NoExclusions.Visibility = st.Exclusions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ExclusionList.Visibility = st.Exclusions.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        _loading = false;
    }

    private void Refresh()
    {
        var st = _s.Settings;
        var hasDest = st.Destination != null;
        NoDestPanel.Visibility = hasDest ? Visibility.Collapsed : Visibility.Visible;
        DestPanel.Visibility = hasDest ? Visibility.Visible : Visibility.Collapsed;
        var dest = _s.ResolveDestination();
        var online = dest != null && Directory.Exists(dest);
        if (hasDest)
        {
            DestName.Text = _s.DestinationName;
            if (online)
            {
                long free = FileOps.FreeSpace(dest!), total = FileOps.TotalSpace(dest!);
                DestSpace.Text = free >= 0 && total > 0
                    ? Loc.T($"{Loc.Size(free)} von {Loc.Size(total)} verfügbar – {dest}", $"{Loc.Size(free)} of {Loc.Size(total)} available – {dest}")
                    : dest!;
                DestSpaceBar.Value = total > 0 ? 1 - (double)free / total : 0;
                DestSpaceBar.Visibility = Visibility.Visible;
            }
            else if (_crypt == BitLockerState.Locked)
            {
                DestSpace.Text = Loc.T("Gesperrt – entsperre das Laufwerk, dann startet das nächste Backup.", "Locked – unlock the drive and the next backup starts.");
                DestSpaceBar.Visibility = Visibility.Collapsed;
            }
            else
            {
                DestSpace.Text = Loc.T("Nicht verbunden – das nächste Backup startet, sobald das Volume wieder angeschlossen ist.",
                                       "Not connected – the next backup starts as soon as the disk is connected again.");
                DestSpaceBar.Visibility = Visibility.Collapsed;
            }
            var next = st.NextBackup(DateTime.Now);
            NextText.Text = Loc.T("Nächstes Backup: ", "Next backup: ") + (st.Frequency == Frequency.Manual ? Loc.T("manuell", "manually")
                : st.Paused ? Loc.T("pausiert", "paused") : next is { } n ? (n <= DateTime.Now.AddMinutes(1) ? Loc.T("in Kürze", "soon") : Loc.Date(n)) : "–")
                + (st.SkipAfterStop && st.SkipUntil > DateTime.Now ? Loc.T(" (pausiert nach Stopp)", " (paused after stop)") : "");
            // Immer sichtbar (wie „Letztes Backup“): sonst schöbe die nach dem ersten Backup neu erscheinende Zeile alles darunter.
            OldestText.Text = Loc.T("Ältestes Backup: ", "Oldest backup: ") + (_oldest is { } o ? Loc.Date(o) : Loc.T("keins", "none"));
            LatestText.Text = Loc.T("Letztes Backup: ", "Latest backup: ") + (st.LastSuccess is { } l ? Loc.Date(l) : Loc.T("keins", "none"));
            ErrorText.Text = st.LastError ?? "";
            ErrorText.Visibility = st.LastError == null ? Visibility.Collapsed : Visibility.Visible;
            ShowCrypt();
        }

        // Nichts in diesem Bereich darf seine Höhe ändern (sonst springen die Knöpfe): feste Zeilen, Hidden statt Collapsed.
        var running = _s.Running;
        StatusText.Text = running && _s.Progress is { } p ? p.Phase : _s.StatusLine;
        string line1 = "", line2 = "";
        _detailPath = "";
        if (running && _s.Progress is { } pr && pr.FilesSeen > 0)
        {
            line1 = Loc.T($"{pr.FilesSeen:N0} Dateien geprüft · {pr.FilesCopied:N0} kopiert ({Loc.Size(pr.BytesCopied)}) · {pr.FilesLinked:N0} unverändert",
                          $"{pr.FilesSeen:N0} files checked · {pr.FilesCopied:N0} copied ({Loc.Size(pr.BytesCopied)}) · {pr.FilesLinked:N0} unchanged")
                  + (pr.Skipped > 0 ? Loc.T($" · {pr.Skipped:N0} übersprungen", $" · {pr.Skipped:N0} skipped") : "");
            _detailPath = pr.CurrentPath;
        }
        else if (running && _s.Progress is { EstimateFiles: > 0 } est)
        {
            // Vorab-Schätzung: noch wird nichts kopiert, nur gezählt.
            line1 = Loc.T($"{est.EstimateFiles:N0} Dateien geprüft · {Loc.Size(est.EstimateBytes)} neu zu sichern",
                          $"{est.EstimateFiles:N0} files checked · {Loc.Size(est.EstimateBytes)} to back up");
            _detailPath = est.CurrentPath;
        }
        else if (!running && _s.LastResult is { Success: true, Info: { } info } last)
            (line1, line2) = LastRunText(info, last.ProblemCount);
        SetLine(ProgressText, line1);
        if (_detailPath.Length > 0) { DetailText.Text = FitPath(_detailPath); DetailText.ToolTip = _detailPath; }
        else SetLine(DetailText, line2);
        RunBar.Visibility = running || _s.Deleting ? Visibility.Visible : Visibility.Hidden;
        BackupButton.Visibility = running ? Visibility.Hidden : Visibility.Visible;
        StopButton.Visibility = running ? Visibility.Visible : Visibility.Hidden;
        BackupButton.IsEnabled = online && !_s.Deleting;
        BrowseButton.IsEnabled = online;
        SkipButton.Visibility = hasDest && st.Frequency != Frequency.Manual ? (running ? Visibility.Hidden : Visibility.Visible) : Visibility.Collapsed;
    }

    /// <summary>Eine Zeile des Statusbereichs; leer bleibt sie trotzdem eine Zeile hoch. Der volle Text steht im Tooltip.</summary>
    private static void SetLine(TextBlock tb, string text)
    {
        tb.Text = text.Length > 0 ? text : "\u00A0";
        tb.ToolTip = text.Length > 0 ? text : null;
    }

    /// <summary>Kürzt einen Pfad in der Mitte, bis er in die Zeile passt: „C:\Users\…\Projekt\Bericht.docx“.
    /// Laufwerk, erster Ordner und das Ende mit dem Dateinamen bleiben sichtbar.</summary>
    private string FitPath(string path)
    {
        var width = DetailText.ActualWidth;
        if (width <= 0 || TextWidth(path) <= width) return path;
        var cut = path.Length > 3 ? path.IndexOf('\\', 3) : -1;
        var head = cut > 0 ? path[..(cut + 1)] : "";
        int lo = 0, hi = path.Length - head.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (TextWidth(head + "…" + path[^mid..]) <= width) lo = mid; else hi = mid - 1;
        }
        return head + "…" + path[^lo..];
    }

    private double TextWidth(string s) => new System.Windows.Media.FormattedText(s, Loc.Culture, FlowDirection.LeftToRight,
        new System.Windows.Media.Typeface(DetailText.FontFamily, DetailText.FontStyle, DetailText.FontWeight, DetailText.FontStretch),
        DetailText.FontSize, System.Windows.Media.Brushes.Black, System.Windows.Media.VisualTreeHelper.GetDpi(DetailText).PixelsPerDip).WidthIncludingTrailingWhitespace;

    private static string Duration(TimeSpan t) => t.TotalMinutes < 1 ? $"{t.TotalSeconds:0} s" : t.TotalHours < 1 ? $"{t.TotalMinutes:0} min" : $"{t.TotalHours:0.0} h";

    /// <summary>Zwei Zeilen über den letzten Lauf: Umfang samt Aufschlüsselung des Übersprungenen; darunter, ab 1 GB Neuem,
    /// die größten Dateien (was sich ständig ändert, lohnt einen Ausschluss), sonst die Komprimierungsersparnis.</summary>
    private static (string, string) LastRunText(BackupInfo info, int problems)
    {
        var line1 = Loc.T($"Zuletzt: {info.FilesSeen:N0} Dateien, {CopiedText(info)} neu in {Duration(info.Completed - info.Started)}",
                          $"Last run: {info.FilesSeen:N0} files, {CopiedText(info)} new in {Duration(info.Completed - info.Started)}");
        if (info.SkippedInUse > 0) line1 += Loc.T($", {info.SkippedInUse:N0} geöffnet", $", {info.SkippedInUse:N0} in use");
        if (problems > 0) line1 += Loc.T($", {problems:N0} ohne Zugriff/Fehler", $", {problems:N0} without access/errors");
        if (info.OnlineOnly > 0) line1 += Loc.T($", {info.OnlineOnly:N0} nur online", $", {info.OnlineOnly:N0} online only");
        if (info.SkippedInUse > 0 || problems > 0 || info.OnlineOnly > 0) line1 += Loc.T(" (siehe Protokoll)", " (see log)");
        var line2 = "";
        if (info.BytesCopied >= 1_000_000_000 && info.Largest.Count > 0)
            line2 = Loc.T("Größte neue Dateien: ", "Largest new files: ")
                  + string.Join(", ", info.Largest.Take(3).Select(l => $"{Path.GetFileName(l.Path)} ({Loc.Size(l.Size)})"))
                  + Loc.T(" – ändert sich so etwas bei jedem Lauf, lohnt ein Ausschluss.", " – if these change every run, consider excluding them.");
        else if (Saved(info) is > 0 and var pct)
            line2 = Loc.T($"Komprimierung: {Loc.Size(info.BytesCopied)} belegen nur {Loc.Size(info.BytesStored)} ({pct} % gespart)",
                          $"Compression: {Loc.Size(info.BytesCopied)} take only {Loc.Size(info.BytesStored)} ({pct} % saved)");
        return (line1, line2);
    }

    /// <summary>„1,2 GB“ oder mit Komprimierung „1,2 GB → 400 MB“.</summary>
    private static string CopiedText(BackupInfo i) => Saved(i) > 0 ? $"{Loc.Size(i.BytesCopied)} → {Loc.Size(i.BytesStored)}" : Loc.Size(i.BytesCopied);

    /// <summary>Gesparter Anteil in Prozent (0, wenn nichts komprimiert wurde oder das Backup älter ist als die Funktion).</summary>
    private static int Saved(BackupInfo i) =>
        i.BytesStored > 0 && i.BytesCopied > 0 && i.BytesStored < i.BytesCopied ? (int)Math.Round(100.0 * (i.BytesCopied - i.BytesStored) / i.BytesCopied) : 0;

    private void RefreshBackups()
    {
        var dest = _s.ResolveDestination();
        if (dest == null || !Directory.Exists(dest))
        {
            BackupList.ItemsSource = null;
            _oldest = null;
            BackupsTitle.Text = Loc.T("Backups", "Backups");
            return;
        }
        var store = new BackupStore(dest);
        var list = store.List();
        _oldest = list.Count > 0 ? list[0].Date : null;
        _listedFor = dest;
        BackupList.ItemsSource = list.AsEnumerable().Reverse().Select(s =>
        {
            var i = s.Info;
            return new BackupRow(s, Loc.Date(s.Date), i != null ? CopiedText(i) : "–", i != null ? i.FilesSeen.ToString("N0") : "–");
        }).ToList();
        BackupsTitle.Text = list.Count switch
        {
            0 => Loc.T("Backups – noch keine", "Backups – none yet"),
            1 => Loc.T("Einziges Backup: ", "Only backup: ") + Loc.Date(list[0].Date),
            _ => Loc.T($"Backups ({list.Count}): {Loc.Date(list[0].Date)} – {Loc.Date(list[^1].Date)}", $"Backups ({list.Count}): {Loc.Date(list[0].Date)} – {Loc.Date(list[^1].Date)}"),
        };
        // Belegter Platz nur, wenn die Buchführung zu den vorhandenen Backups passt (sonst zählt das nächste Backup neu).
        var limitGB = _s.Settings.DiskLimitGB;
        if (limitGB > 0 && list.Count > 0 && !store.UsageNeedsRecount())
            BackupsTitle.Text += Loc.T($" · belegt {Loc.Size(store.State.UsageBytes)} von {limitGB} GB", $" · {Loc.Size(store.State.UsageBytes)} of {limitGB} GB used");
    }

    private void ChooseDest_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = Loc.T("Backup-Volume oder Ordner darauf auswählen", "Choose a backup disk or a folder on it") };
        if (dlg.ShowDialog(this) != true) return;
        var path = dlg.FolderName;
        // Nicht auf dasselbe Laufwerk wie die Quellen sichern (Time Machine fragt hier ebenfalls nach).
        var root = Path.GetPathRoot(path);
        if (_s.Settings.Sources.Any(src => string.Equals(Path.GetPathRoot(src), root, StringComparison.OrdinalIgnoreCase)) &&
            Dialogs.Show(this, Loc.T("Möchtest du dein Backup wirklich auf dem gleichen Laufwerk sichern, auf dem sich die Originaldaten befinden?\n\nFällt das Laufwerk aus, sind Original und Backup verloren.",
                                        "Do you really want to back up to the same drive that holds the original data?\n\nIf the drive fails, both the originals and the backup are lost."),
                App.Title, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        if (_s.Settings.Sources.Any(src => Paths.IsSameOrInside(path, src)))
        {
            Dialogs.Show(this, Loc.T("Das Ziel liegt in einem gesicherten Ordner. Bitte wähle einen Ort außerhalb.", "The destination is inside a backed-up folder. Please choose a location outside it."),
                App.Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try
        {
            if (!path.StartsWith(@"\\") && new DriveInfo(Path.GetPathRoot(path)!) is { IsReady: true } d && d.DriveFormat != "NTFS" && d.DriveFormat != "ReFS" &&
                Dialogs.Show(this, Loc.T($"Das Laufwerk ist mit {d.DriveFormat} formatiert. Dieses Dateisystem kennt keine Hardlinks: jedes Backup wird vollständig kopiert und braucht viel mehr Platz.\n\nFür TimeBackupBox empfiehlt sich NTFS. Trotzdem verwenden?",
                                            $"The drive is formatted as {d.DriveFormat}. That file system has no hard links: every backup is copied in full and needs much more space.\n\nNTFS is recommended for TimeBackupBox. Use it anyway?"),
                    App.Title, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        }
        catch { }
        // Die Rettung und der Löschschutz für Sticks finden Ablagen nur bis drei Ebenen tief – oder wenn sie in der Wurzel
        // des Laufwerks eingetragen sind.
        if (!path.StartsWith(@"\\") && !RescueMedia.Findable(path) && !RescueMedia.Register(path) &&
            Dialogs.Show(this, Loc.T("Dieser Ordner liegt so tief, dass die Rettung (und der Schutz beim Erstellen eines Rettungssticks) die Backups darin nicht von selbst finden, und er ließ sich auf dem Laufwerk nicht eintragen.\n\nBesser einen Ordner höchstens drei Ebenen unter der Laufwerkswurzel wählen. Trotzdem verwenden?",
                                        "This folder is so deep that the rescue (and the protection when creating a rescue drive) will not find the backups in it by themselves, and it could not be registered on the drive.\n\nA folder at most three levels below the drive root is better. Use it anyway?"),
                App.Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _s.SetDestination(path);
        RefreshCrypt();
        Refresh();
        RefreshBackups();
        if (_s.Settings.Frequency != Frequency.Manual && _s.Settings.LastSuccess == null &&
            Dialogs.Show(this, Loc.T("Erstes Backup jetzt starten? Es kann je nach Datenmenge eine Weile dauern; danach geht es viel schneller.",
                                        "Start the first backup now? Depending on the amount of data it can take a while; after that it is much faster."),
                App.Title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            _s.BackupNow();
    }

    private void RemoveDest_Click(object sender, RoutedEventArgs e)
    {
        if (Dialogs.Show(this, Loc.T($"Möchtest du „{_s.DestinationName}“ wirklich als Backup-Ziel ignorieren?\n\nVorhandene Backups werden nicht gelöscht.",
                                        $"Do you really want to stop using “{_s.DestinationName}” as the backup destination?\n\nExisting backups are not deleted."),
                App.Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _s.Stop();
        _s.RemoveDestination();
        RefreshCrypt();
        Refresh();
        RefreshBackups();
    }

    private void OpenDest_Click(object sender, RoutedEventArgs e)
    {
        if (_s.ResolveDestination() is { } d && Directory.Exists(d))
        {
            var db = Path.Combine(d, BackupStore.DbName);
            App.OpenInExplorer(Directory.Exists(db) ? db : d);
        }
    }

    private void Backup_Click(object sender, RoutedEventArgs e) => _s.BackupNow();
    private void Stop_Click(object sender, RoutedEventArgs e) => _s.Stop();
    private void Browse_Click(object sender, RoutedEventArgs e) => App.Current.ShowBrowser();
    private void Skip_Click(object sender, RoutedEventArgs e) { _s.SkipNext(); Refresh(); }

    private void System_Click(object sender, RoutedEventArgs e)
    {
        var on = SystemBox.IsChecked == true;
        if (on && Dialogs.Show(this, Loc.T("Ab jetzt sichert TimeBackupBox das ganze Laufwerk C: – Windows, alle Programme, Einstellungen und die Ordner aller Benutzer – aus einer Schattenkopie. Damit lässt sich der PC später komplett wiederherstellen.\n\n" +
                                           "Das braucht deutlich mehr Platz auf dem Backup-Volume; die Vorab-Prüfung sagt dir beim ersten Lauf, ob es passt. Weil die Backups dann auch Daten anderer Benutzer und der Registry enthalten, können sie nur du und Administratoren lesen. Tipp: das Backup-Volume mit BitLocker verschlüsseln.\n\n" +
                                           "ALPHA-VERSION: Die Systemsicherung und das Wiederherstellen mit dem Rettungsstick sind noch in Erprobung. Behalte zusätzlich eine bewährte Sicherung deines Systems.\n\nEinschalten?",
                                           "From now on TimeBackupBox backs up the whole C: drive – Windows, all programs, settings and every user’s folders – from a shadow copy, so the PC can later be restored completely.\n\n" +
                                           "This needs considerably more space on the backup disk; the space check tells you on the first run whether it fits. Because the backups then contain other users’ data and the registry, only you and administrators can read them. Tip: encrypt the backup disk with BitLocker.\n\n" +
                                           "ALPHA VERSION: system backup and restoring with the rescue drive are still being tested. Keep a proven backup of your system as well.\n\nTurn it on?"),
                App.Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            SystemBox.IsChecked = false;
            return;
        }
        if (_s.SetSystemMode(on) is { } error) Dialogs.Show(this, error, App.Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        LoadOptions();
        Refresh();
        RefreshBackups();
    }

    /// <summary>Das Rettungsprogramm liegt neben der App (der Installer bringt es mit).</summary>
    private static string RescueExe => Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? "", RescueMedia.ExeName);

    /// <summary>Rettungsstick: Datenträger wählen lassen, dann das Rettungsprogramm mit Adminrechten in einem eigenen
    /// Fenster laufen lassen (es zeigt den Fortschritt) und am Ende das Ergebnis melden.</summary>
    private async void Rescue_Click(object sender, RoutedEventArgs e)
    {
        // Das Laufwerk mit dem eingestellten Backup-Ziel kommt nie in Frage, auch wenn die Ablage tief verschachtelt liegt.
        var blocked = _s.ResolveDestination() is { } dest ? Disks.DisksOf(dest) : [];
        if (Dialogs.RescueDisk(this, blocked) is not { } chosen) return;
        var disk = chosen.Number;
        System.Diagnostics.Process? p;
        try
        {
            p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(RescueExe, $"--make-stick {disk} --expect-id {chosen.IdentityKey} --expect-size {chosen.Size} --lang {(Loc.German ? "de" : "en")}")
            {
                UseShellExecute = true, Verb = "runas",
            });
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { return; } // UAC-Abfrage abgelehnt
        catch (Exception ex)
        {
            Dialogs.Show(this, ex.Message, App.Title, MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        if (p == null) return;
        RescueButton.IsEnabled = false;
        try
        {
            await p.WaitForExitAsync();
            var ok = p.ExitCode == 0;
            Log.Write(ok ? Loc.T($"Rettungsstick erstellt (Datenträger {disk}).", $"Rescue drive created (disk {disk}).")
                         : Loc.T($"Rettungsstick nicht erstellt (Datenträger {disk}, Code {p.ExitCode}).", $"Rescue drive not created (disk {disk}, code {p.ExitCode})."));
            Dialogs.Show(this, ok
                    ? Loc.T("Der Rettungsstick ist fertig. Bewahre ihn beim Backup-Laufwerk auf. Zum Wiederherstellen den PC vom Stick starten (Boot-Menü, oft F12, F11, F8 oder Esc) – auf dem Stick liegt eine Kurzanleitung.",
                            "The rescue drive is ready. Keep it with the backup drive. To restore, start the PC from the drive (boot menu, often F12, F11, F8 or Esc) – a short guide is on the drive.")
                    : Loc.T("Der Rettungsstick wurde nicht erstellt. Einzelheiten standen im Fenster des Rettungsprogramms.",
                            "The rescue drive was not created. The details were shown in the rescue program’s window."),
                App.Title, MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        finally
        {
            RescueButton.IsEnabled = true;
            p.Dispose();
        }
    }

    private void AddSource_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = Loc.T("Ordner zum Sichern auswählen", "Choose a folder to back up"), Multiselect = true };
        if (dlg.ShowDialog(this) != true) return;
        foreach (var f in dlg.FolderNames)
        {
            if (_s.Settings.Destination != null && Paths.IsSameOrInside(_s.Settings.Destination, f))
            {
                Dialogs.Show(this, Loc.T($"„{f}“ enthält das Backup-Volume und kann nicht gesichert werden.", $"“{f}” contains the backup destination and cannot be backed up."),
                    App.Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                continue;
            }
            if (_s.Settings.Sources.Any(x => Paths.IsSameOrInside(f, x))) continue;
            _s.Settings.Sources.RemoveAll(x => Paths.IsSameOrInside(x, f)); // darin liegende Quellen deckt der neue Ordner ab
            _s.Settings.Sources.Add(f);
        }
        _s.SaveSelection();
        LoadOptions();
    }

    private void RemoveSource_Click(object sender, RoutedEventArgs e)
    {
        if (SourceList.SelectedItem is not string f) return;
        if (_s.Settings.Sources.Count == 1)
        {
            Dialogs.Show(this, Loc.T("Mindestens ein Ordner muss gesichert werden.", "At least one folder must be backed up."), App.Title);
            return;
        }
        // Systemsicherung: das Windows-Laufwerk bleibt immer dabei, sonst entstünde ein Backup ohne Windows.
        if (_s.SystemMode && SystemRunner.SourceProblem(_s.Settings.Sources.Where(x => x != f), _s.Settings.Exclusions) is { } problem)
        {
            Dialogs.Show(this, problem, App.Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _s.Settings.Sources.Remove(f);
        _s.SaveSelection();
        LoadOptions();
    }

    private void AddExclusion(string e)
    {
        if (_s.SystemMode && SystemRunner.SourceProblem(_s.Settings.Sources, [.. _s.Settings.Exclusions, e]) is { } problem)
        {
            Dialogs.Show(this, problem, App.Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!_s.Settings.Exclusions.Contains(e, StringComparer.OrdinalIgnoreCase)) _s.Settings.Exclusions.Add(e);
        _s.SaveSelection();
        LoadOptions();
    }

    private void ExcludeFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = Loc.T("Ordner ausschließen", "Exclude folder"), Multiselect = true };
        if (dlg.ShowDialog(this) == true) foreach (var f in dlg.FolderNames) AddExclusion(f);
    }

    private void ExcludeFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = Loc.T("Datei ausschließen", "Exclude file"), Multiselect = true };
        if (dlg.ShowDialog(this) == true) foreach (var f in dlg.FileNames) AddExclusion(f);
    }

    private void ExcludePattern_Click(object sender, RoutedEventArgs e)
    {
        var text = Dialogs.Input(this, Loc.T("Muster für Datei- oder Ordnernamen, die nicht gesichert werden sollen.\n* steht für beliebig viele Zeichen, ? für genau eines.",
                                             "Pattern for file or folder names that should not be backed up.\n* stands for any number of characters, ? for exactly one."), "*.iso");
        if (!string.IsNullOrWhiteSpace(text)) AddExclusion(text.Trim());
    }

    private void RemoveExclusion_Click(object sender, RoutedEventArgs e)
    {
        if (ExclusionList.SelectedItem is not string f) return;
        _s.Settings.Exclusions.Remove(f);
        _s.SaveSelection();
        LoadOptions();
    }

    private void Option_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var st = _s.Settings;
        if (FrequencyBox.SelectedIndex >= 0) st.Frequency = (Frequency)FrequencyBox.SelectedIndex;
        if (CompressionBox.SelectedIndex >= 0) st.Compression = (Compression)CompressionBox.SelectedIndex;
        st.BackupOnBattery = BatteryBox.IsChecked == true;
        st.CompareContent = CompareBox.IsChecked == true;
        // Was das Feld zeigt, wird auch gespeichert: eine ungültige Eingabe (leer, 0, Text) wird durch den bisherigen Wert
        // (sonst 500) ersetzt – nie stillschweigend durch „ohne Limit“.
        if (LimitBox.IsChecked == true)
        {
            if (!(int.TryParse(LimitText.Text.Trim(), out var gb) && gb is > 0 and <= 1_000_000))
            {
                gb = st.DiskLimitGB > 0 ? st.DiskLimitGB : 500;
                LimitText.Text = gb.ToString();
            }
            st.DiskLimitGB = gb;
        }
        else st.DiskLimitGB = 0;
        if (st.StartWithWindows != (AutostartBox.IsChecked == true))
        {
            st.StartWithWindows = AutostartBox.IsChecked == true;
            Autostart.Apply(st.StartWithWindows);
        }
        st.Notifications = NotifyBox.IsChecked == true;
        _s.SaveSelection();
        Refresh();
    }

    private Snapshot? SelectedBackup => (BackupList.SelectedItem as BackupRow)?.Snapshot;

    private void ShowBackup_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedBackup is { } s) App.OpenInExplorer(s.Path);
    }

    private void BackupList_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e) => ShowBackup_Click(sender, e);

    private void DeleteBackup_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedBackup is not { } s || _listedFor == null) return;
        if (_s.Busy)
        {
            Dialogs.Show(this, Loc.T("Während ein Backup läuft oder gelöscht wird, kann kein Backup gelöscht werden.", "Backups cannot be deleted while a backup is running or being deleted."), App.Title);
            return;
        }
        if (Dialogs.Show(this, Loc.T($"{Loc.BackupOf(s.Date)} löschen?\n\nDateien, die auch in anderen Backups vorkommen, bleiben dort erhalten. Das Löschen kann nicht widerrufen werden.",
                                        $"Delete the backup {Loc.From(s.Date)}?\n\nFiles that also appear in other backups stay there. This cannot be undone."),
                App.Title, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        Cursor = System.Windows.Input.Cursors.Wait;
        _s.DeleteBackup(new BackupStore(_listedFor), s, error =>
        {
            if (!IsLoaded) return;
            Cursor = null;
            if (error != null) Dialogs.Show(this, error, App.Title, MessageBoxButton.OK, MessageBoxImage.Error);
            RefreshBackups();
            Refresh();
        });
    }

    private void RefreshBackups_Click(object sender, RoutedEventArgs e) { RefreshBackups(); Refresh(); }

    private void Log_Click(object sender, RoutedEventArgs e)
    {
        var log = _s.LogPath; // im Systemmodus das Protokoll des Systemdienstes
        try { Process.Start(new ProcessStartInfo(log) { UseShellExecute = true }); } catch { App.OpenInExplorer(Path.GetDirectoryName(log)!); }
    }

    private void About_Click(object sender, RoutedEventArgs e) => App.About(this);

    private void Kofi_Click(object sender, RoutedEventArgs e) => App.OpenKofi();
}
