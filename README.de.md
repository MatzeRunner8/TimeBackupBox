# TimeBackupBox

Automatische Backups mit Zeitreise für Windows 10/11 (x64) – nach dem Vorbild von Time Machine. Sichert deine Ordner
stündlich, täglich oder wöchentlich auf ein externes Laufwerk oder eine Netzwerkfreigabe; jedes Backup ist ein
vollständiger Ordnerbaum, unveränderte Dateien sind NTFS-Hardlinks und belegen keinen weiteren Platz.

English: [README.md](README.md)

> **Alpha:** Die Systemsicherung (ganzes Laufwerk C:) und das Wiederherstellen mit dem Rettungsstick sind noch in
> Erprobung. Ein erster kompletter Durchlauf in einer virtuellen Maschine ist bestanden – Sicherung, Rettungsstick,
> Wiederherstellen auf eine leere Platte, das wiederhergestellte Windows startet –, auf echten PCs noch nicht.
> Behalte zusätzlich eine bewährte Sicherung deines Systems. Die Sicherung deiner Ordner ist davon nicht betroffen.

<p align="center">
  <img src="docs/screenshots/main-light-de.png" alt="Hauptfenster von TimeBackupBox im hellen Design: Backup-Volume mit ältestem, letztem und nächstem Backup, die gesicherten Ordner und die als Alpha gekennzeichnete Systemsicherung" width="520">
</p>

<p align="center">
  <img src="docs/screenshots/timetravel-dark-de.png" alt="Zeitreise im dunklen Design: der Ordner Dokumente im Backup von heute, dahinter frühere Backups gestapelt, rechts die Zeitleiste, unten „Wiederherstellen“" width="100%">
</p>

Zweisprachig (Deutsch, wenn Windows auf Deutsch steht, sonst Englisch; `--lang de|en`), helles und dunkles Design.
C#/WPF, .NET 10. Hervorgegangen aus „TimeBox“ (bis 1.0.1, damals auf dem Mac gebaut); seit 1.1.0 wird nur noch unter
Windows entwickelt.

## Entwickeln

| Befehl | Was passiert |
|---|---|
| `build.cmd` | Kern-Tests, `BUILD_NUMBER` +1, dann `dist\TimeBackupBox.exe` (eigenständig, ~60 MB), `dist\TimeBackupBox-NET.exe` (~0,6 MB, braucht die .NET Desktop Runtime 10), `dist\TimeBackupBox-Rescue.exe` (Rettungsprogramm, ~36 MB) und `dist\TimeBackupBox-Setup.exe` (Installer mit App und Rettungsprogramm) |
| `build.cmd -NoTest -NoBump` | dasselbe ohne Tests und ohne neue Build-Nummer |
| `test.cmd` | nur die Kern-Tests (echte Backups in `%TEMP%`, muss NTFS sein) |
| `run.cmd [--browse] [--lang en] [--appearance dark]` | Debug-Fassung als **Entwickler-Instanz** starten: eigene Daten unter `.dev\data`, läuft neben einer installierten TimeBackupBox, fasst den Autostart nie an |

Die `.cmd`-Dateien rufen die gleichnamigen `.ps1`-Skripte mit `-ExecutionPolicy Bypass` auf, weil Windows PowerShell
Skripte sonst blockiert. Das .NET-10-SDK sucht `scripts\Find-DotNet.ps1` in dieser Reihenfolge: Umgebungsvariable
`TIMEBACKUPBOX_DOTNET`, `dotnet` im PATH, `C:\Tools\dotnet*`, `dotnet-sdk-10*` in Nachbarordnern
(etwa `..\<Projekt>\dotnet-sdk-10.0.404`).

- `TimeBackupBox.slnx` öffnet alles in Visual Studio oder Rider.
- Version und Build-Nummer stehen in `VERSION` und `BUILD_NUMBER`; `Directory.Build.props` liest beide, damit jeder
  Build (Skript, IDE, `dotnet build`) dieselbe Nummer trägt.
- Das Icon `src\TimeBackupBox\app.ico` erzeugt `scripts\make-icon.ps1` (Zifferblatt mit Pfeil, jede Größe eigens gezeichnet).

```
src\TimeBackupBox.Core   Backup-Engine, Ablage, Ausdünnung, Ausschlüsse, Wiederherstellen (ohne Oberfläche)
src\TimeBackupBox        WPF-App: Infobereich, Einstellungen, Zeitreise; --engine = Systemdienst
src\TimeBackupBox.Rescue Rettungsprogramm (Konsole): Wiederherstellen im Rettungssystem, Rettungsstick erstellen
tests\TimeBackupBox.Tests Kern-Tests als Konsolenprogramm
installer\Setup.cs       Installer (.NET Framework 4, C# 5, übersetzt mit dem in Windows mitgelieferten csc.exe)
```

## Installieren
Download: [neuestes Release](https://github.com/MatzeRunner8/TimeBackupBox/releases/latest). Die Dateien sind nicht signiert,
darum warnt Windows SmartScreen beim ersten Start („Weitere Informationen“ → „Trotzdem ausführen“).

`TimeBackupBox-Setup.exe` installiert seit 1.4 für alle Benutzer nach `C:\Program Files\TimeBackupBox`, ohne
.NET-Download (die eigenständige Fassung ist eingebettet). Er startet ohne Adminrechte und fragt einmal per UAC nach ihnen,
nur für den Teil, der den ganzen PC betrifft: Programmordner, die geplante Aufgabe „TimeBackupBox Engine“ für die
Systemsicherung und den geschützten Ordner `%ProgramData%\TimeBackupBox`. Startmenü-Verknüpfung für alle, auf Wunsch
eine auf dem eigenen Desktop, Eintrag unter „Apps“ zum Deinstallieren. Eine frühere Installation nur für den Benutzer
(`%LOCALAPPDATA%\Programs\TimeBackupBox`, bis 1.3) wird übernommen und entfernt; Einstellungen bleiben.
Eine laufende TimeBackupBox (auch eine laufende Systemsicherung) wird beim Aktualisieren angehalten und danach wieder
gestartet; ein laufendes Backup setzt fort. Beim Deinstallieren wird gefragt, ob Einstellungen und Protokoll mit weg
sollen; Backups auf dem Backup-Volume bleiben immer.
Ohne Fenster: `TimeBackupBox-Setup.exe /quiet` bzw. `/uninstall /quiet` (Protokoll in `%TEMP%\TimeBackupBox-Setup.log`;
die UAC-Abfrage kommt trotzdem, außer der Aufruf hat schon Adminrechte).
Portabel geht es weiterhin direkt mit `TimeBackupBox.exe` – dann ohne Systemsicherung, nur Benutzerordner.

## Systemsicherung (ganzes Laufwerk C:)
Schritt 1 des Plans „Time Machine für Windows“; Schritt 2 (Rettungsstick, Wiederherstellen auf leere Platte) siehe unten,
Schritt 3 („Auf diesem PC wiederherstellen“ von einem frisch installierten Windows aus) folgt.
- Eingeschaltet unter „Gesicherte Ordner“ → „Ganzes System sichern“ (nur in der installierten Fassung und nur von einem
  Administrator-Konto, denn die Backups enthalten dann die Daten aller Benutzer). Gesichert wird `C:\` plus die
  bisherigen Quellen außerhalb von C:. Das Ziel muss ein lokales NTFS-Laufwerk außerhalb der Quellen sein.
- Gesichert wird aus einer **Schattenkopie** (VSS): ein eingefrorener Stand des ganzen Laufwerks, in dem auch geöffnete und
  gesperrte Dateien (Registry, Datenbanken, Outlook) lesbar sind. Die Schattenkopie entsteht ohne Mitwirkung der
  VSS-Writer (Kontext `ClientAccessible`): Sie ist **absturzkonsistent** – so, als wäre in diesem Moment der Strom
  ausgefallen –, nicht anwendungskonsistent. Windows und gängige Datenbanken kommen damit zurecht wie nach einem
  Stromausfall; wer für eine Datenbank eine zugesicherte konsistente Sicherung braucht, sichert sie zusätzlich mit deren
  eigenem Werkzeug. Die Registry schreibt TimeBackupBox vorher selbst auf die Platte (wie es sonst der Registry-Writer
  täte), damit auch kurz vor dem Backup Eingetragenes dabei ist – etwa ein gerade installiertes Programm. Die
  Schattenkopie wird danach entfernt; liegen gebliebene räumt der nächste Lauf weg.
- Das Format bleibt der offene Ordnerbaum mit Hardlinks und WOF-Kompression. Was ein Ordnerbaum nicht trägt, steht in der
  Begleitdatei `system.tbbmeta` jedes Backups: Berechtigungen samt Besitzer und Überwachung (je Variante nur einmal),
  Attribute, Verknüpfungspunkte mit ihren Verweisdaten (Junctions, Symlinks, App-Aliase – sie werden nicht verfolgt) und
  Hardlink-Gruppen des Systems (in der Ablage wieder als Hardlinks).
- Ausgeführt wird die Sicherung vom Systemdienst: `TimeBackupBox.exe --engine`, gestartet über die geplante Aufgabe als
  SYSTEM (nur auf Anforderung, ohne Zeitlimit, niedrige Priorität). Die App löst sie aus, liest Fortschritt und Ergebnis
  aus `%ProgramData%\TimeBackupBox\engine\status.json` und hält sie über `stop.request` an. Die Aufgabe dürfen alle
  angemeldeten Benutzer lesen und starten, ändern nur Administratoren.
- Schutz: `%ProgramData%\TimeBackupBox` gehört den Administratoren; Benutzer lesen nur, wer die Systemsicherung einrichtet,
  darf die Einstellungen ändern. Was der Dienst selbst schreibt (Status, Protokoll, Liste seiner Schattenkopien), liegt in
  `engine`, das nur SYSTEM und Administratoren ändern dürfen; der Dienst schreibt nur in Ordner, die SYSTEM oder den
  Administratoren gehören. Die Ablage auf dem Backup-Volume bekommt geschützte Rechte (SYSTEM, Administratoren, der
  eingerichtete Benutzer) und den Besitzer Administratoren; ist sie ein Verknüpfungspunkt, wird nicht gesichert. Die
  Laufzeit der eigenständigen .exe entpackt der Dienst nach `C:\Program Files\TimeBackupBox\runtime` statt ins allgemeine
  Temp, in dem Benutzer Dateien ablegen dürfen.
- Für die Systemsicherung wichtige Standard-Ausschlüsse: Auslagerungs- und Ruhezustandsdatei, Windows-Update-Downloads,
  `Windows.old`, `$WINDOWS.~BT`, Windows-Temp, Prefetch, Absturzberichte, Suchindex, Defender-Verlauf. Ausgeschlossene
  Ordner (Temp, Caches) liegen seit 1.5 leer mit ihren Rechten im Backup, damit sie nach einer Wiederherstellung wieder da
  sind; nur über den Namen Ausgeschlossenes (Papierkorb, Upgrade-Reste) fehlt ganz. Die Registry der Benutzer
  (`NTUSER.DAT`, `UsrClass.dat` samt Protokolldateien) gehört zur Systemsicherung – nur die Sicherung der Benutzerordner
  lässt sie aus, weil sie dort gesperrt ist.

## Wiederherstellen mit dem Rettungsstick (seit 1.5)
Schritt 2 des Plans: eine Systemsicherung auf einen leeren oder neuen Datenträger zurückspielen, etwa nach einem
Plattenausfall. Schritt 3 („Auf diesem PC wiederherstellen“ von einem frisch installierten Windows aus) folgt.
- **Stick erstellen:** „Gesicherte Ordner“ → „Rettungsstick erstellen …“ (nur in der installierten Fassung). Wählbar sind
  nur USB- oder Wechseldatenträger ab 4 GB ohne Windows und ohne Backups; der Stick wird gelöscht. Das Rettungsprogramm
  `TimeBackupBox-Rescue.exe --make-stick N` läuft dafür mit Adminrechten in einem eigenen Fenster: Es kopiert die
  Windows-Wiederherstellungsumgebung (WinRE) dieses PCs (Ort laut `reagentc /info`, mit Backup-Rechten von der
  versteckten Partition) – sie bringt Treiber und Sprache mit –, baut sich per DISM in deren Abbild ein (`winpeshl.ini`
  startet es; endet es, kommt die gewohnte WinRE), legt eine Startkonfiguration für ein Windows im Arbeitsspeicher an und
  schreibt alles auf eine FAT32-Partition (MBR, startet auf UEFI-PCs, auch mit Secure Boot): `EFI\Boot\bootx64.efi`,
  `EFI\Microsoft\Boot\BCD`, `boot\boot.sdi`, `sources\boot.wim`, Kurzanleitung `TimeBackupBox-Rettung.txt`.
- **Wiederherstellen:** PC vom Stick starten, Backup-Laufwerk anschließen. Das Menü bietet „System aus einer Sicherung
  wiederherstellen“, die gewohnte Windows-Wiederherstellung, Eingabeaufforderung, Neustart, Ausschalten. Der Assistent
  sucht Systemsicherungen auf allen Laufwerken, zeigt die Datenträger (der mit dem Backup, der Stick und zu kleine sind
  nicht wählbar), verlangt zur Bestätigung die Nummer des Ziel-Datenträgers ein zweites Mal und dann:
  1. Datenträger einrichten wie Windows Setup (UEFI: GPT mit EFI-, MSR- und Windows-Partition; BIOS: MBR, aktiv).
  2. Alles zurückschreiben (`SystemRestore` im Kern): Dateien samt alternativer Datenströme, die Hardlink-Gruppen von
     Windows (gleiche Datei-ID im Backup = ein Hardlink), Verknüpfungspunkte aus ihren gesicherten Verweisdaten, zuletzt
     Zeiten, Attribute und Berechtigungen bitgenau – Besitzer wie TrustedInstaller, DACL mit den Kennzeichen „geschützt“
     und „automatisch vererbt“, SACL. Ordner erst ganz am Ende und von innen nach außen.
  3. In der wiederhergestellten Registry zeigt `\DosDevices\C:` (MountedDevices) auf die neue Partition; die übrigen
     Einträge bleiben, damit andere Laufwerke ihre Kennung behalten (TimeBackupBox findet sein Backup-Laufwerk wieder).
  4. `bcdboot` legt die Startdateien an und trägt Windows in die Firmware ein.
  5. Alle beschriebenen Volumes werden ausdrücklich auf den Datenträger geschrieben (`FlushFileBuffers`); erst dann
     meldet der Assistent „Fertig“ – wer danach gleich ausschaltet, verliert nichts.
  Die neue Windows-Partition bekommt die Kennung der alten, wenn kein anderer angeschlossener Datenträger sie trägt
  (auch beim Zurückspielen auf dieselbe Platte); dann erkennt Windows sie ohne Eingriff in die Registry wieder.
  Protokoll in `C:\Windows\Logs\TimeBackupBox` des wiederhergestellten Windows und auf dem Stick.
- Das Rettungsprogramm ist eine eigenständige Konsolen-App ohne Sprachdaten (WinRE hat weder .NET noch ICU); es erkennt
  Datenträger über die Gerätesteuerung statt über WMI oder sprachabhängige diskpart-Ausgaben. `--list` zeigt auf jedem
  Windows, was es finden würde; `--test` erlaubt den Assistenten außerhalb des Rettungssystems (das laufende Windows ist
  dann gesperrt, `bcdboot` läuft mit `/nofirmwaresync`).

## So arbeitet es
- Ziel: `<Laufwerk>\TimeBackupBox.backupdb\<Rechnername>\yyyy-MM-dd-HHmmss\C\Users\…` – jedes Backup ist ein vollständiger
  Ordnerbaum, der sich auch ohne TimeBackupBox im Explorer öffnen lässt.
- Unveränderte Dateien (gleiche Größe und Änderungszeit wie im letzten Backup) werden als NTFS-Hardlink übernommen.
  Größe und Zeit stammen aus der Datei selbst, nicht aus der Ordnerauflistung – NTFS trägt sie dort bei geöffneten
  Dateien (Datenbanken, Outlook, virtuelle Platten) erst beim Schließen nach. Registry-Dateien ändert Windows, ohne Größe
  oder Zeit anzupassen: Hives (erkennbar an ihrem `.LOG1`/`.LOG2`, geladen oder nicht), ihre Logs und die
  Transaktionsprotokolle (`.blf`, `.regtrans-ms`) werden deshalb immer mit dem Inhalt verglichen.
  Auf exFAT/FAT32 geht das nicht; dann wird jedes Mal vollständig kopiert (die App warnt bei der Auswahl). Die Option
  „Inhalt gründlich vergleichen“ liest dafür beide Fassungen und findet auch Änderungen, die Größe und Zeit nicht verraten
  (dauert länger).
- Was gerade nicht lesbar ist – geöffnete oder gesperrte Dateien, Ordner ohne Zugriff, eine nicht verbundene Quelle –,
  kommt in seiner letzten gesicherten Fassung ins neue Backup und ist dort als ältere Fassung mit Datum vermerkt; die Lücke
  steht trotzdem in den Problemen. So verschwindet die letzte brauchbare Kopie auch dann nicht, wenn ältere Backups
  ausgedünnt werden.
- Komprimierung (Optionen, Standard „Stark“): neu gesicherte Dateien werden mit der Windows-eigenen WOF-Kompression
  verkleinert (wie `compact /exe`; Schnell = XPRESS4K, Stark = XPRESS16K, Maximal = LZX). Sie bleiben in jedem Programm
  normal lesbar, Hardlinks teilen die komprimierte Fassung, Wiederhergestelltes ist wieder unkomprimiert. Nur auf NTFS;
  schon komprimierte Formate (Bilder, Videos, Archive, Office-Dateien) und Kleinstdateien werden nicht angefasst.
  Platz-Limit und Anzeige rechnen mit dem tatsächlich belegten Platz.
- Gesicherte Dateien sind schreibgeschützt: eine Datei im Backup zu bearbeiten würde sonst alle Backups ändern, die sie
  per Hardlink teilen. Beim Wiederherstellen wird der Schutz entfernt; „Ersetzen“ kopiert erst vollständig neben das
  Original und tauscht dann, ein Fehler lässt das Original also unberührt.
- Verschachtelte Quellordner werden zusammengefasst (ein Ordner innerhalb einer anderen Quelle wird nicht doppelt gesichert).
- Unterbrochene Backups bleiben als `….inProgress` liegen und werden beim nächsten Lauf fortgesetzt.
- Vorab-Platzprüfung: vor dem Kopieren schätzt ein Durchgang über die Dateiliste (dieselben Regeln wie das Backup,
  nur Metadaten; ~23 s für 680.000 Dateien), wie viel neu gesichert werden muss. Passt es sicher nicht – weder ins Limit
  noch auf das Volume, auch wenn alle älteren Backups gelöscht würden und die Komprimierung gut greift –, bricht das
  Backup sofort mit Zahlen und den größten Ordnern ab, ohne etwas zu kopieren oder zu löschen. Danach wird höchstens alle
  6 Stunden neu versucht (stündlich bei stündlichen Backups); Änderungen an Quellen, Ausschlüssen oder Optionen und
  „Backup jetzt erstellen“ setzen das zurück. Knappe Fälle laufen an; unterwegs prüft die App vor jeder Datei weiter und
  schafft bei Bedarf Platz.
- Ausdünnung: stündlich für 24 h, täglich für 31 Tage, wöchentlich danach; ist das Ziel voll oder das Limit erreicht,
  fällt das älteste Backup weg. Das neueste bleibt immer. Steht die Uhr hinter dem neuesten Backup (Ende der Sommerzeit,
  falsch gestellte Uhr), werden neue Backups dahinter einsortiert und nach Alter nichts gelöscht, bis die Uhr aufholt.
- Platz-Limit: der belegte Platz wird exakt geführt (Zugang beim Backup, Abgang beim Löschen nach Linkzahl). Passt die
  Buchführung nicht mehr zu den vorhandenen Backups (z. B. im Explorer gelöscht), zählt das nächste Backup über die
  NTFS-Datei-IDs neu.
- Backup und Löschen sperren die Ablage (`.lock`); solange ein Backup gelöscht wird, startet kein Backup.
- Ein USB-Laufwerk wird über seine Volume-Kennung auch unter einem neuen Laufwerksbuchstaben gefunden; ein anderes
  Laufwerk, das den alten Buchstaben bekommt, wird nie beschrieben.
- Verknüpfungspunkte (Junctions, Symlinks) werden nicht verfolgt. OneDrive-Dateien werden gesichert, wenn sie lokal
  vorliegen; „nur online“-Dateien werden nie heruntergeladen, aber unverändert aus dem letzten Backup übernommen.
- Standard-Ausschlüsse: Systemdateien, Temp, Papierkorb, neu ladbare Caches (Browser/Electron in jedem Profil, Store-Apps,
  Entwicklerwerkzeuge, Spotify, Teams), Outlook-Zwischenspeicher `*.ost` und der eigene Datenordner. Echte Daten wie
  VM-Platten, WSL oder PST-Archive bleiben drin; das Hauptfenster nennt die größten neu kopierten Dateien, wenn ein Lauf
  über 1 GB kopiert.
- Gesperrte Dateien (z. B. geöffnete Datenbanken) kommen bei der Sicherung der Benutzerordner in ihrer letzten
  gesicherten Fassung mit und werden im Protokoll genannt (die Systemsicherung liest sie aus der Schattenkopie).
- Rettung: Sie findet Ablagen bis drei Ordner unter der Laufwerkswurzel und alle, die in der versteckten Datei
  `TimeBackupBox.stores` in der Wurzel eingetragen sind (das macht die App bei tieferen Zielen selbst). Vor dem Löschen
  prüft der Assistent die gewählte Sicherung vollständig, durchsucht den Ziel-Datenträger gründlich nach Backups und
  vergewissert sich unmittelbar davor, dass unter der Nummer noch eindeutig derselbe Datenträger steckt.
  Mitteilungen kommen nur beim ersten Backup, bei neuen echten Problemen (kein Zugriff, fehlende Quelle, Lesefehler)
  und bei Fehlschlägen – derselbe Fehler höchstens einmal am Tag.
- Läuft ohne Administratorrechte im Infobereich; Autostart über `HKCU\…\Run` mit `--tray`.
- Sprache: Deutsch, wenn die Windows-Anzeigesprache Deutsch ist, sonst Englisch – Oberfläche, Mitteilungen, Protokoll und
  Installer (`--lang de|en` überschreibt das). Hell/Dunkel folgt Windows, auch bei allen Dialogen (eigene WPF-Dialoge
  statt der immer hellen Windows-MessageBox) und im Installer.

## Startparameter
`--tray` (nur Infobereich), `--browse` (gleich die Zeitreise öffnen), `--lang de|en`, `--appearance light|dark`.

## Daten
Einstellungen und Protokoll: `%AppData%\TimeBackupBox\settings.json`, `%AppData%\TimeBackupBox\log.txt`
(Entwickler-Instanz: `.dev\data`, gesteuert über die Umgebungsvariable `TIMEBACKUPBOX_DATA`).
Systemsicherung: `%ProgramData%\TimeBackupBox\settings.json` (solange sie eingeschaltet ist, gelten diese Einstellungen),
Status und Protokoll des Dienstes in `%ProgramData%\TimeBackupBox\engine`.

## Umstieg von TimeBox
Beim ersten Start übernimmt TimeBackupBox `%AppData%\TimeBox` (Einstellungen, Protokoll) und entfernt den alten
Autostart-Eintrag. Eine Ablage `TimeBox.backupdb` auf dem Backup-Volume wird beim ersten Zugriff in
`TimeBackupBox.backupdb` umbenannt; ein dort abgebrochenes Backup wird fortgesetzt.

## Hintergrund
TimeBackupBox folgt den Ideen von Time Machine – Aufbau der Ablage, Ausdünnungsregeln und die Zeitreise-Ansicht –, ist
aber ein eigenständiges Programm mit eigenem Code für Windows. Es enthält keinen Apple-Code.

## Lizenz
MIT, siehe [LICENSE](LICENSE).
