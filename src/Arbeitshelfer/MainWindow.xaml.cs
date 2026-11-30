using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Arbeitshelfer;

public partial class MainWindow : Window
{
    private const int MaxVerlauf = 3;
    private const string AutostartSchluessel = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AutostartName = "Arbeitshelfer";

    private readonly Einstellungen _einstellungen = Speicher.LadeEinstellungen();
    private readonly ObservableCollection<TodoEintrag> _todos;
    private readonly ICollectionView _todoAnsicht;
    private readonly ObservableCollection<string> _verlauf;
    private readonly ObservableCollection<Eingabe> _eingaben;
    private readonly ObservableCollection<RdpServer> _rdp;

    private bool _ausgeklappt;
    private bool _nachOben;      // Leiste öffnet oberhalb des Knopfes (Knopf nahe unterem Rand)
    private double _ankerUnten;  // bei _nachOben: Unterkante bleibt fest, wenn die Leiste wächst
    private bool _positioniere;
    private bool _initialisiert;

    private Point? _druckPunkt;
    private bool _abfrageLaeuft;
    private string? _angezeigtesKennwort;

    private readonly DispatcherTimer _sekundenTakt = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _kennwortTimer = new();
    private int _takte;

    private readonly Forms.NotifyIcon _symbol;
    private readonly Tastenkuerzel _tastenkuerzel = new();
    private readonly Eintipper _eintipper = new();
    private readonly bool _ersterStart;

    private UpdateInfo? _wartendesUpdate;
    private bool _updateLaeuft;
    private DateTime _naechstePruefung = DateTime.Now.AddSeconds(30);

    public MainWindow()
    {
        InitializeComponent();

        _ersterStart = _einstellungen.Links is null;
        if (_einstellungen.EinfacheDarstellung) EinfacheDarstellungAnwenden();
        GroesseAnwenden(_einstellungen.Groesse);

        // Position schon vor dem ersten Anzeigen setzen (kein Springen, kein Standardplatz von Windows).
        WindowStartupLocation = WindowStartupLocation.Manual;
        StartpositionSetzen();

        _symbol = SymbolErstellen();

        // ToDo
        _todos = new ObservableCollection<TodoEintrag>(Speicher.LadeTodos());
        foreach (var t in _todos) t.PropertyChanged += Todo_Geaendert;
        _todos.CollectionChanged += (_, _) => TodosGeaendert();
        _todoSpeichernTimer.Tick += (_, _) => { _todoSpeichernTimer.Stop(); Speicher.SpeichereTodos(_todos); };
        _todoAnsicht = CollectionViewSource.GetDefaultView(_todos);
        _todoAnsicht.Filter = o => _einstellungen.ErledigteEinblenden || o is TodoEintrag { Erledigt: false };
        TodoListe.ItemsSource = _todoAnsicht;
        Umsortieren.Aktivieren(TodoListe, _todos);
        ErledigteEinblenden.IsChecked = _einstellungen.ErledigteEinblenden;

        // LAPS
        _verlauf = new ObservableCollection<string>(_einstellungen.LetzteRechner.Take(MaxVerlauf));
        _verlauf.CollectionChanged += (_, _) => VerlaufAnzeigen();
        LapsVerlauf.ItemsSource = _verlauf;

        // RDP-Server
        _rdp = new ObservableCollection<RdpServer>(_einstellungen.RdpServer);
        foreach (var r in _rdp) r.PropertyChanged += Eingabe_Geaendert;
        _rdp.CollectionChanged += (_, _) =>
        {
            _einstellungen.RdpServer = _rdp.ToList();
            RdpLeer.Visibility = _rdp.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Speicher.SpeichereEinstellungen(_einstellungen);
        };
        RdpListe.ItemsSource = _rdp;
        Umsortieren.Aktivieren(RdpListe, _rdp);
        RdpEditor.ItemsSource = _rdp;
        RdpLeer.Visibility = _rdp.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        // Eigene Tastatureingaben
        _eingaben = new ObservableCollection<Eingabe>(_einstellungen.Eingaben);
        foreach (var eg in _eingaben) eg.PropertyChanged += Eingabe_Geaendert;
        _eingaben.CollectionChanged += (_, _) =>
        {
            _einstellungen.Eingaben = _eingaben.ToList();
            EingabenLeer.Visibility = _eingaben.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Speicher.SpeichereEinstellungen(_einstellungen);
        };
        EingabenLeiste.ItemsSource = _eingaben;
        EingabenEditor.ItemsSource = _eingaben;
        EingabenLeer.Visibility = _eingaben.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _kennwortTimer.Tick += (_, _) => KennwortAusblenden();

        // Einstellungen
        GroesseRegler.Value = _einstellungen.Groesse;
        GroesseText.Text = $"{_einstellungen.Groesse:P0}";
        KuerzelListeFuellen();
        EinstLapsBenutzer.Text = _einstellungen.LapsBenutzer;
        EinstEnter.IsChecked = _einstellungen.EintippenMitEnter;
        EinstKiAdresse.Text = _einstellungen.KiAdresse;
        EinstBrowser.ItemsSource = Browser.Arten;
        EinstBrowser.SelectedItem = Browser.Arten.Contains(_einstellungen.KiBrowser) ? _einstellungen.KiBrowser : Browser.Standard;
        BrowserProfileLaden();
        EinstKiArt.SelectedIndex = _einstellungen.KiArt == "Programm" ? 1 : 0;
        KiArtAnzeigen();
        EinstLapsAktiv.IsChecked = _einstellungen.LapsAktiv;
        LapsAktivAnwenden();
        EinstAutoUpdate.IsChecked = _einstellungen.AutoUpdate;
        VersionText.Text = $"Version {Aktualisierung.AktuellText}";

        TodosGeaendert(speichern: false);
        VerlaufAnzeigen();
        BereichZeigen(_einstellungen.Bereich);

        // Systemweites Tastenkürzel
        KuerzelAnwenden();
        _tastenkuerzel.Aufgenommen += (k, meldung) => Dispatcher.BeginInvoke(() => TasteAufgenommen(k, meldung));
        _tastenkuerzel.Ausgeloest += () => Dispatcher.BeginInvoke(() =>
        {
            if (_ausgeklappt && IsActive) Einklappen();
            else HervorholenUndAusklappen();
        });

        _sekundenTakt.Tick += (_, _) => Takt();
        _sekundenTakt.Start();

        Loaded += (_, _) =>
        {
            if (!IstAufEinemBildschirm()) PositionZuruecksetzen();
            if (App.NachUpdate)
                _symbol.ShowBalloonTip(5000, "Arbeitshelfer aktualisiert",
                    $"Jetzt auf Version {Aktualisierung.AktuellText}.", Forms.ToolTipIcon.Info);
            else if (_ersterStart)
                _symbol.ShowBalloonTip(6000, "Arbeitshelfer läuft",
                    $"Der blaue i-Knopf schwebt am rechten Bildschirmrand. {_tastenkuerzel.Kuerzel.Name} klappt ihn auf.",
                    Forms.ToolTipIcon.Info);
            _initialisiert = true;
        };
        Deactivated += (_, _) => ImVordergrundHalten();
        SizeChanged += (_, _) => AnkerHalten();
        PreviewKeyDown += Fenster_PreviewKeyDown;
        Closing += (_, _) => AllesSichern();
    }

    /// <summary>Laufende Zeit beenden und alles speichern (Beenden, Abmelden, Herunterfahren).</summary>
    private bool _gesichert;

    public void AllesSichern()
    {
        if (_gesichert) return;
        _gesichert = true;
        foreach (var t in _todos.Where(t => t.Laeuft)) t.Pausieren();
        Speicher.SpeichereTodos(_todos);
        Speicher.SpeichereEinstellungen(_einstellungen);
        SichereZwischenablage.Leeren();
        _tastenkuerzel.Dispose();
        _eintipper.Dispose();
        _symbol.Visible = false;
        _symbol.Dispose();
    }

    private void Takt()
    {
        var laufend = _todos.FirstOrDefault(t => t.Laeuft);
        laufend?.Aktualisieren();
        ZeitLaeuftPunkt.Visibility = laufend is null ? Visibility.Collapsed : Visibility.Visible;
        ZeitLaeuftPunkt.ToolTip = laufend is null ? null : $"Zeit läuft: {laufend.Text} ({laufend.SummeText})";
        _symbol.Text = laufend is null ? "Arbeitshelfer" : Kuerzen($"⏵ {laufend.Text}", 63);

        if (_ausgeklappt && BereichLaps.IsVisible)
            LapsZiel.Text = $"Eintippen in: {Kuerzen(_eintipper.ZielTitel(), 60)}";

        // Während eine Zeit läuft, minütlich speichern (Schutz bei Absturz/Herunterfahren).
        if (laufend is not null && ++_takte % 60 == 0) Speicher.SpeichereTodos(_todos);

        // Updates: beim Start und dann stündlich prüfen; installieren, sobald die App frei ist.
        if (_einstellungen.AutoUpdate && DateTime.Now >= _naechstePruefung)
        {
            _naechstePruefung = DateTime.Now.AddHours(1);
            _ = UpdatePruefenAsync(manuell: false);
        }
        if (_wartendesUpdate is UpdateInfo update && !_ausgeklappt && laufend is null && !_abfrageLaeuft)
            _ = UpdateInstallierenAsync(update);
    }

    // ───────────── Updates ─────────────

    private async Task UpdatePruefenAsync(bool manuell)
    {
        try
        {
            if (manuell) VersionText.Text = $"Version {Aktualisierung.AktuellText} – suche …";
            var update = await Aktualisierung.PruefenAsync();
            if (update is null)
            {
                VersionText.Text = $"Version {Aktualisierung.AktuellText} – aktuell";
                if (manuell)
                    _symbol.ShowBalloonTip(3000, "Arbeitshelfer", $"Version {Aktualisierung.AktuellText} ist aktuell.",
                        Forms.ToolTipIcon.Info);
                return;
            }
            VersionText.Text = $"Version {Aktualisierung.AktuellText} – {update.Version} verfügbar";
            if (manuell) await UpdateInstallierenAsync(update);
            else _wartendesUpdate = update;
        }
        catch (Exception ex)
        {
            App.FehlerProtokollieren(ex);
            VersionText.Text = $"Version {Aktualisierung.AktuellText} – Update-Prüfung fehlgeschlagen";
            if (manuell)
                _symbol.ShowBalloonTip(5000, "Update-Prüfung fehlgeschlagen", ex.Message, Forms.ToolTipIcon.Warning);
        }
    }

    private async Task UpdateInstallierenAsync(UpdateInfo update)
    {
        if (_updateLaeuft) return;
        _updateLaeuft = true;
        _wartendesUpdate = null;
        try
        {
            await Aktualisierung.InstallierenAsync(update);
            AllesSichern(); // vor dem Start der neuen Version, damit sie den aktuellen Stand liest
            ((App)Application.Current).Neustarten("--aktualisiert");
        }
        catch (Exception ex)
        {
            App.FehlerProtokollieren(ex);
            _naechstePruefung = DateTime.Now.AddHours(6); // nicht ständig erneut versuchen
            _symbol.ShowBalloonTip(8000, $"Update auf {update.Version} fehlgeschlagen", ex.Message, Forms.ToolTipIcon.Warning);
        }
        finally
        {
            _updateLaeuft = false;
        }
    }

    private void UpdateSuchen_Click(object sender, RoutedEventArgs e) => _ = UpdatePruefenAsync(manuell: true);

    private void EinstAutoUpdate_Click(object sender, RoutedEventArgs e)
    {
        _einstellungen.AutoUpdate = EinstAutoUpdate.IsChecked == true;
        Speicher.SpeichereEinstellungen(_einstellungen);
    }

    private static string Kuerzen(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    // ───────────── Tastatur ─────────────

    private void Fenster_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Esc beim Bearbeiten eines ToDos bzw. im Notizfeld: nur das beenden, Leiste bleibt offen.
        if (e.Key == Key.Escape && Keyboard.FocusedElement is TextBox { DataContext: TodoEintrag t } feld)
        {
            if (Equals(feld.Tag, "Bearbeiten"))
            {
                feld.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget(); // verwerfen
                t.Bearbeiten = false;
                e.Handled = true;
                return;
            }
            if (Equals(feld.Tag, "Notiz"))
            {
                t.NotizOffen = false;
                e.Handled = true;
                return;
            }
        }
        if (e.Key == Key.Escape && _ausgeklappt)
        {
            Einklappen();
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        switch (e.Key)
        {
            case Key.D1 or Key.NumPad1: BereichWaehlen("ToDo"); break;
            case Key.D2 or Key.NumPad2: KiOeffnen(); break;
            case Key.D3 or Key.NumPad3: BereichWaehlen("Laps"); break;
            case Key.D4 or Key.NumPad4: BereichWaehlen("Rdp"); break;
            case Key.D0 or Key.NumPad0: BereichWaehlen("Einstellungen"); break;
            default: return;
        }
        e.Handled = true;
    }

    // ───────────── Größe ─────────────

    private void GroesseAnwenden(double faktor)
    {
        Gesamt.LayoutTransform = new ScaleTransform(faktor, faktor);
    }

    private void GroesseRegler_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (GroesseText is null) return; // während InitializeComponent
        var faktor = Math.Round(e.NewValue, 2);
        GroesseText.Text = $"{faktor:P0}";
        if (!_initialisiert) return;
        _einstellungen.Groesse = faktor;
        KnopfFesthalten(() => GroesseAnwenden(faktor));
        if (_ausgeklappt) RichtungPruefen();
        Speicher.SpeichereEinstellungen(_einstellungen);
    }

    // ───────────── Position, Auf-/Zuklappen ─────────────

    private double Faktor => _einstellungen.Groesse;

    private void StartpositionSetzen()
    {
        if (_einstellungen.Links is double l && _einstellungen.Oben is double o)
        {
            Left = l - Gesamt.Margin.Left;
            Top = o - Gesamt.Margin.Top;
        }
        else
        {
            StandardpositionSetzen();
        }
    }

    /// <summary>Rechter Bildschirmrand, etwas unterhalb der Mitte, auf dem Hauptbildschirm.</summary>
    private void StandardpositionSetzen()
    {
        var arbeit = SystemParameters.WorkArea;
        Left = arbeit.Right - InfoKnopf.Width * Faktor - Gesamt.Margin.Left - 16;
        Top = arbeit.Top + arbeit.Height * 0.6;
    }

    private double DpiSkala()
    {
        try { return VisualTreeHelper.GetDpi(this).DpiScaleX; } catch { return 1; }
    }

    /// <summary>Liegt der Knopf vollständig auf einem der aktuell angeschlossenen Bildschirme?</summary>
    private bool IstAufEinemBildschirm()
    {
        var skala = DpiSkala();
        var p = KnopfVersatz();
        var groesse = InfoKnopf.Width * Faktor;
        var knopf = new System.Drawing.Rectangle(
            (int)((Left + p.X) * skala), (int)((Top + p.Y) * skala),
            (int)(groesse * skala), (int)(groesse * skala));
        return Forms.Screen.AllScreens.Any(s => s.WorkingArea.Contains(knopf));
    }

    /// <summary>Arbeitsbereich (ohne Taskleiste) des Bildschirms, auf dem der Knopf liegt – in WPF-Einheiten.</summary>
    private Rect BildschirmDesKnopfes()
    {
        var skala = DpiSkala();
        var p = KnopfVersatz();
        var bildschirm = Forms.Screen.FromPoint(new System.Drawing.Point(
            (int)((Left + p.X) * skala), (int)((Top + p.Y) * skala)));
        var w = bildschirm.WorkingArea;
        return new Rect(w.Left / skala, w.Top / skala, w.Width / skala, w.Height / skala);
    }

    private void PositionZuruecksetzen()
    {
        Einklappen();
        StandardpositionSetzen();
        PositionMerken();
    }

    /// <summary>Für Infobereich-Symbol, Win+Q und zweiten Programmstart: Knopf sicher sichtbar machen.</summary>
    public void HervorholenUndAusklappen()
    {
        if (!IsVisible) Show();
        if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
        if (!IstAufEinemBildschirm()) PositionZuruecksetzen();
        ImVordergrundHalten();
        Ausklappen();
        Activate();
        FokusSetzen();
    }

    private void EinfacheDarstellungAnwenden()
    {
        // Ohne AllowsTransparency: kein Layered Window, funktioniert auch per RDP/Citrix und mit schwachen Grafiktreibern.
        AllowsTransparency = false;
        Background = (Brush)FindResource("Flaeche");
        InfoKnopf.CornerRadius = new CornerRadius(6);
        InfoKnopf.Effect = null;
        Leiste.Effect = null;
    }

    private Point KnopfVersatz() => InfoKnopf.TranslatePoint(new Point(0, 0), this);

    /// <summary>Führt eine Layoutänderung aus, ohne dass der Knopf auf dem Bildschirm springt.</summary>
    private void KnopfFesthalten(Action aenderung)
    {
        _positioniere = true;
        var vorher = KnopfVersatz();
        aenderung();
        UpdateLayout();
        var nachher = KnopfVersatz();
        Left += vorher.X - nachher.X;
        Top += vorher.Y - nachher.Y;
        _ankerUnten = Top + ActualHeight;
        _positioniere = false;
    }

    private void Ausklappen()
    {
        if (_ausgeklappt) return;
        _ausgeklappt = true;
        KnopfFesthalten(() => Leiste.Visibility = Visibility.Visible);
        RichtungPruefen();
        Activate();
        FokusSetzen();
    }

    /// <summary>Leiste nach rechts/unten öffnen; wenn das nicht auf den Bildschirm passt, nach links/oben.</summary>
    private void RichtungPruefen()
    {
        KnopfFesthalten(() => LayoutRichtung(rechtsbuendig: false, nachOben: false));
        var bereich = BildschirmDesKnopfes();
        var rechtsbuendig = Left + ActualWidth > bereich.Right;
        var nachOben = Top + ActualHeight > bereich.Bottom;
        if (rechtsbuendig || nachOben)
            KnopfFesthalten(() => LayoutRichtung(rechtsbuendig, nachOben));
    }

    private void Einklappen()
    {
        if (!_ausgeklappt) return;
        _ausgeklappt = false;
        KnopfFesthalten(() =>
        {
            Leiste.Visibility = Visibility.Collapsed;
            LayoutRichtung(rechtsbuendig: false, nachOben: false);
        });
    }

    private void LayoutRichtung(bool rechtsbuendig, bool nachOben)
    {
        _nachOben = nachOben;
        var ausrichtung = rechtsbuendig ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        InfoKnopf.HorizontalAlignment = ausrichtung;
        Leiste.HorizontalAlignment = ausrichtung;
        Grid.SetRow(InfoKnopf, nachOben ? 1 : 0);
        Grid.SetRow(Leiste, nachOben ? 0 : 1);
        Leiste.Margin = nachOben ? new Thickness(0, 0, 0, 6) : new Thickness(0, 6, 0, 0);
    }

    private void AnkerHalten()
    {
        if (_positioniere || !_ausgeklappt || !_nachOben) return;
        Top = _ankerUnten - ActualHeight;
    }

    private void ImVordergrundHalten()
    {
        // Manche Anwendungen schieben sich trotz Topmost davor – kurz neu setzen.
        Topmost = false;
        Topmost = true;
    }

    private void PositionMerken()
    {
        var p = KnopfVersatz();
        _einstellungen.Links = Left + p.X;
        _einstellungen.Oben = Top + p.Y;
        _ankerUnten = Top + ActualHeight;
        Speicher.SpeichereEinstellungen(_einstellungen);
    }

    // ───────────── Info-Knopf: Klick vs. Ziehen ─────────────

    private void InfoKnopf_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _druckPunkt = e.GetPosition(this);
        InfoKnopf.CaptureMouse();
        e.Handled = true;
    }

    private void InfoKnopf_MouseMove(object sender, MouseEventArgs e)
    {
        if (_druckPunkt is not Point start || e.LeftButton != MouseButtonState.Pressed) return;
        var jetzt = e.GetPosition(this);
        if (Math.Abs(jetzt.X - start.X) < 4 && Math.Abs(jetzt.Y - start.Y) < 4) return;

        _druckPunkt = null;
        InfoKnopf.ReleaseMouseCapture();
        DragMove();
        PositionMerken();
    }

    private void InfoKnopf_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        InfoKnopf.ReleaseMouseCapture();
        if (_druckPunkt is null) return; // war ein Ziehen
        _druckPunkt = null;
        if (_ausgeklappt) Einklappen(); else Ausklappen();
        e.Handled = true;
    }

    private void Einklappen_Click(object sender, RoutedEventArgs e) => Einklappen();

    // ───────────── Infobereich-Symbol & Kontextmenü ─────────────

    private static System.Drawing.Icon SymbolLaden()
    {
        using var datei = typeof(MainWindow).Assembly.GetManifestResourceStream("Arbeitshelfer.info.ico");
        return datei is null
            ? System.Drawing.SystemIcons.Information
            : new System.Drawing.Icon(datei, Forms.SystemInformation.SmallIconSize);
    }

    private Forms.NotifyIcon SymbolErstellen()
    {
        var menue = new Forms.ContextMenuStrip();
        menue.Items.Add("Knopf anzeigen", null, (_, _) => HervorholenUndAusklappen());
        menue.Items.Add("Einstellungen", null, (_, _) => { HervorholenUndAusklappen(); BereichWaehlen("Einstellungen"); });
        menue.Items.Add("Position zurücksetzen", null, (_, _) => { PositionZuruecksetzen(); ImVordergrundHalten(); });
        var einfach = new Forms.ToolStripMenuItem("Einfache Darstellung (bei Remote-Desktop)")
        {
            Checked = _einstellungen.EinfacheDarstellung,
            ToolTipText = "Falls der Knopf unsichtbar bleibt. Startet die App neu.",
        };
        einfach.Click += (_, _) =>
        {
            _einstellungen.EinfacheDarstellung = !_einstellungen.EinfacheDarstellung;
            AllesSichern();
            ((App)Application.Current).Neustarten();
        };
        menue.Items.Add(einfach);
        menue.Items.Add("Update jetzt", null, (_, _) => _ = UpdatePruefenAsync(manuell: true));
        menue.Items.Add("Einstellungsordner öffnen", null, (_, _) => OrdnerOeffnen());
        menue.Items.Add(new Forms.ToolStripSeparator());
        menue.Items.Add("Beenden", null, (_, _) => Close());

        var symbol = new Forms.NotifyIcon
        {
            Icon = SymbolLaden(),
            Text = "Arbeitshelfer",
            ContextMenuStrip = menue,
            Visible = true,
        };
        symbol.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) HervorholenUndAusklappen();
        };
        return symbol;
    }

    private void MenuEinstellungen_Click(object sender, RoutedEventArgs e)
    {
        Ausklappen();
        BereichWaehlen("Einstellungen");
    }

    private void MenuOrdner_Click(object sender, RoutedEventArgs e) => OrdnerOeffnen();

    private void MenuUpdate_Click(object sender, RoutedEventArgs e) => _ = UpdatePruefenAsync(manuell: true);

    private void MenuBeenden_Click(object sender, RoutedEventArgs e) => Close();

    private static void OrdnerOeffnen()
    {
        Directory.CreateDirectory(App.Ordner);
        Process.Start(new ProcessStartInfo(App.Ordner) { UseShellExecute = true });
    }

    // ───────────── Symbolleiste ─────────────

    private void BereichZeigen(string bereich)
    {
        _einstellungen.Bereich = bereich is "ToDo" or "Einstellungen" or "Rdp" ? bereich : "Laps";
        var b = _einstellungen.Bereich;
        BereichTodo.Visibility = b == "ToDo" ? Visibility.Visible : Visibility.Collapsed;
        BereichLaps.Visibility = b == "Laps" ? Visibility.Visible : Visibility.Collapsed;
        BereichEinstellungen.Visibility = b == "Einstellungen" ? Visibility.Visible : Visibility.Collapsed;
        BereichRdp.Visibility = b == "Rdp" ? Visibility.Visible : Visibility.Collapsed;
        BtnRdp.Background = b == "Rdp" ? new SolidColorBrush(Color.FromRgb(0xDD, 0xE7, 0xF7)) : Brushes.Transparent;
        var aktiv = new SolidColorBrush(Color.FromRgb(0xDD, 0xE7, 0xF7));
        BtnTodo.Background = b == "ToDo" ? aktiv : Brushes.Transparent;
        BtnLaps.Background = b == "Laps" ? aktiv : Brushes.Transparent;
        BtnEinstellungen.Background = b == "Einstellungen" ? aktiv : Brushes.Transparent;
        if (b == "Einstellungen") EinstAutostart.IsChecked = AutostartAktiv();
    }

    private void BereichWaehlen(string bereich)
    {
        Ausklappen();
        BereichZeigen(bereich);
        FokusSetzen();
        Speicher.SpeichereEinstellungen(_einstellungen);
    }

    private void FokusSetzen()
    {
        Control? ziel = _einstellungen.Bereich switch
        {
            "ToDo" => TodoEingabe,
            "Laps" => _einstellungen.LapsAktiv ? LapsEingabe : null,
            "Rdp" => RdpDirekt,
            _ => null,
        };
        if (ziel is not null)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { ziel.Focus(); Keyboard.Focus(ziel); });
    }

    private void BtnTodo_Click(object sender, RoutedEventArgs e) => BereichWaehlen("ToDo");
    private void BtnLaps_Click(object sender, RoutedEventArgs e) => BereichWaehlen("Laps");
    private void BtnEinstellungen_Click(object sender, RoutedEventArgs e) => BereichWaehlen("Einstellungen");
    private void BtnKi_Click(object sender, RoutedEventArgs e) => KiOeffnen();
    private void BtnRdp_Click(object sender, RoutedEventArgs e) => BereichWaehlen("Rdp");

    // ───────────── RDP ─────────────

    private void RdpStarten(string host, bool admin)
    {
        host = host.Trim();
        if (host.Length == 0) return;
        try
        {
            var psi = new ProcessStartInfo("mstsc.exe") { UseShellExecute = false };
            psi.ArgumentList.Add($"/v:{host}");
            if (admin) psi.ArgumentList.Add("/admin");
            Process.Start(psi);
            Einklappen();
        }
        catch (Exception ex)
        {
            App.FehlerProtokollieren(ex);
            MessageBox.Show(this, $"Remotedesktop konnte nicht gestartet werden:\n{ex.Message}", "Arbeitshelfer",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RdpVerbinden_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is RdpServer s) RdpStarten(s.Host, s.Admin);
    }

    private void RdpDirekt_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        RdpStarten(RdpDirekt.Text, admin: Keyboard.Modifiers == ModifierKeys.Shift);
        RdpDirekt.Clear();
        e.Handled = true;
    }

    private void RdpNeu_Click(object sender, RoutedEventArgs e)
    {
        var s = new RdpServer();
        s.PropertyChanged += Eingabe_Geaendert;
        _rdp.Add(s);
    }

    private void RdpLoeschen_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not RdpServer s) return;
        if (MessageBox.Show(this, $"„{s.Anzeige}“ löschen?", "Arbeitshelfer", MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        s.PropertyChanged -= Eingabe_Geaendert;
        _rdp.Remove(s);
    }

    private void KiOeffnen()
    {
        if (_einstellungen.KiArt == "Programm")
        {
            if (string.IsNullOrWhiteSpace(_einstellungen.KiProgrammStart))
            {
                BereichWaehlen("Einstellungen");
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () => EinstKiProgramm.BringIntoView());
                return;
            }
            try
            {
                Einklappen();
                Programme.OeffnenOderHervorholen(_einstellungen.KiProgrammStart, _einstellungen.KiProgrammProzess);
            }
            catch (Exception ex)
            {
                App.FehlerProtokollieren(ex);
                MessageBox.Show(this, $"{_einstellungen.KiProgrammName} konnte nicht geöffnet werden:\n{ex.Message}",
                    "Arbeitshelfer", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }

        if (string.IsNullOrWhiteSpace(_einstellungen.KiAdresse))
        {
            // Noch keine Adresse hinterlegt: direkt zum Feld in den Einstellungen.
            BereichWaehlen("Einstellungen");
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { EinstKiAdresse.Focus(); EinstKiAdresse.BringIntoView(); });
            return;
        }
        try
        {
            Browser.Oeffnen(_einstellungen.KiAdresse, _einstellungen.KiBrowser, _einstellungen.KiProfil);
            Einklappen();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Browser konnte nicht geöffnet werden:\n{ex.Message}", "Arbeitshelfer",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ───────────── ToDo & Zeiterfassung ─────────────

    private void Todo_Geaendert(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TodoEintrag.Erledigt))
        {
            Speicher.SpeichereTodos(_todos);
            // Nach dem Klick (Häkchen sichtbar) aus der Liste nehmen.
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () => { _todoAnsicht.Refresh(); TodoLeerAnzeigen(); });
        }
        else if (e.PropertyName == nameof(TodoEintrag.Text))
        {
            Speicher.SpeichereTodos(_todos);
        }
        else if (e.PropertyName == nameof(TodoEintrag.Notiz))
        {
            // Beim Tippen nicht jede Taste einzeln speichern.
            _todoSpeichernTimer.Stop();
            _todoSpeichernTimer.Start();
        }
    }

    private readonly DispatcherTimer _todoSpeichernTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    private void TodoText_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || (sender as FrameworkElement)?.DataContext is not TodoEintrag t) return;
        t.Bearbeiten = true;
        e.Handled = true;
    }

    /// <summary>Eingeblendetes Bearbeitungs-/Notizfeld bekommt sofort den Fokus.</summary>
    private void FeldSichtbar_Fokus(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not TextBox feld || !feld.IsVisible) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            feld.Focus();
            Keyboard.Focus(feld);
            if (Equals(feld.Tag, "Bearbeiten")) feld.SelectAll();
            else feld.CaretIndex = feld.Text.Length;
        });
    }

    private void TodoUebernehmen(TextBox feld)
    {
        if (feld.DataContext is not TodoEintrag t || !t.Bearbeiten) return;
        var binding = feld.GetBindingExpression(TextBox.TextProperty);
        if (string.IsNullOrWhiteSpace(feld.Text)) binding?.UpdateTarget(); // leerer Text: alten behalten
        else
        {
            feld.Text = feld.Text.Trim();
            binding?.UpdateSource();
        }
        t.Bearbeiten = false;
    }

    private void TodoBearbeiten_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox feld) return;
        TodoUebernehmen(feld);
        e.Handled = true;
    }

    private void TodoBearbeiten_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox feld) TodoUebernehmen(feld);
    }

    private void TodoGriff_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement griff) Umsortieren.Starten<TodoEintrag>(griff);
        e.Handled = true;
    }

    private void RdpGriff_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement griff) Umsortieren.Starten<RdpServer>(griff);
        e.Handled = true;
    }

    private void NotizKlick_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is TodoEintrag t) t.NotizOffen = !t.NotizOffen;
    }

    private void TodosGeaendert(bool speichern = true)
    {
        TodoLeerAnzeigen();
        if (speichern) Speicher.SpeichereTodos(_todos);
    }

    private void TodoLeerAnzeigen()
    {
        var sichtbar = _todos.Count(t => _einstellungen.ErledigteEinblenden || !t.Erledigt);
        TodoLeer.Visibility = sichtbar == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void TodoHinzufuegen(bool zeitStarten)
    {
        var text = TodoEingabe.Text.Trim();
        if (text.Length == 0) return;
        var eintrag = new TodoEintrag { Text = text };
        eintrag.PropertyChanged += Todo_Geaendert;
        _todos.Insert(0, eintrag);
        TodoEingabe.Clear();
        if (zeitStarten) ZeitStarten(eintrag);
    }

    private void TodoEingabe_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        TodoHinzufuegen(zeitStarten: Keyboard.Modifiers == ModifierKeys.Shift);
        e.Handled = true;
    }

    private void TodoHinzufuegen_Click(object sender, RoutedEventArgs e) => TodoHinzufuegen(zeitStarten: false);

    private void ZeitStarten(TodoEintrag eintrag)
    {
        foreach (var t in _todos.Where(t => t != eintrag && t.Laeuft)) t.Pausieren(); // immer nur eine Uhr
        eintrag.Starten();
        Speicher.SpeichereTodos(_todos);
        Takt();
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not TodoEintrag eintrag) return;
        if (eintrag.Laeuft)
        {
            eintrag.Pausieren();
            Speicher.SpeichereTodos(_todos);
            Takt();
        }
        else
        {
            ZeitStarten(eintrag);
        }
    }

    private void SummeKlick_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is TodoEintrag eintrag)
            eintrag.BuchungenOffen = !eintrag.BuchungenOffen;
    }

    private void ErledigteEinblenden_Click(object sender, RoutedEventArgs e)
    {
        _einstellungen.ErledigteEinblenden = ErledigteEinblenden.IsChecked == true;
        _todoAnsicht.Refresh();
        TodoLeerAnzeigen();
        Speicher.SpeichereEinstellungen(_einstellungen);
    }

    // ───────────── LAPS ─────────────

    private void VerlaufAnzeigen()
    {
        LapsVerlaufLeer.Visibility = _verlauf.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LapsEingabe_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        _ = LapsAbfragenAsync(LapsEingabe.Text, eintippen: Keyboard.Modifiers == ModifierKeys.Shift);
        e.Handled = true;
    }

    private void LapsAbfragen_Click(object sender, RoutedEventArgs e) => _ = LapsAbfragenAsync(LapsEingabe.Text, eintippen: false);

    private void LapsVerlauf_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string rechner) _ = LapsAbfragenAsync(rechner, eintippen: true);
    }

    private void LapsVerlaufAnzeigen_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string rechner) _ = LapsAbfragenAsync(rechner, eintippen: false);
    }

    private async Task LapsAbfragenAsync(string eingabe, bool eintippen)
    {
        var rechner = eingabe.Trim().ToUpperInvariant();
        if (_abfrageLaeuft || rechner.Length == 0) return;
        if (!LapsAbfrage.IstGueltig(rechner))
        {
            Status($"„{eingabe.Trim()}“ ist kein gültiger Rechnername.", fehler: true);
            return;
        }

        _abfrageLaeuft = true;
        LapsAbfragenKnopf.IsEnabled = false;
        LapsVerlauf.IsEnabled = false;
        KennwortAusblenden();
        Status($"Frage {rechner} ab …", fehler: false);
        try
        {
            var ergebnis = await LapsAbfrage.AbfragenAsync(rechner);
            ImVerlaufMerken(rechner);
            LapsEingabe.Clear();

            if (eintippen)
            {
                Status("", fehler: false);
                await EintippenAsync(rechner, _einstellungen.LapsBenutzer, ergebnis.Kennwort, _einstellungen.EintippenMitEnter);
                return;
            }

            KennwortAnzeigen(rechner, ergebnis);
            var kopiert = KennwortKopieren();

            var text = kopiert ? "In die Zwischenablage kopiert." : "Kopieren fehlgeschlagen – bitte abtippen.";
            if (kopiert && _einstellungen.ZwischenablageLeerenNachSekunden > 0)
                text += $" Wird nach {_einstellungen.ZwischenablageLeerenNachSekunden} s gelöscht.";
            if (ergebnis.Ablauf is DateTime ablauf)
                text += $"\nGültig bis {ablauf:dd.MM.yyyy HH:mm}.";
            Status(text, fehler: !kopiert);
        }
        catch (LapsFehler ex)
        {
            Status(ex.Message, fehler: true);
        }
        catch (Exception ex)
        {
            App.FehlerProtokollieren(ex);
            Status($"Unerwarteter Fehler: {ex.Message}", fehler: true);
        }
        finally
        {
            _abfrageLaeuft = false;
            LapsAbfragenKnopf.IsEnabled = true;
            LapsVerlauf.IsEnabled = true;
        }
    }

    /// <summary>Auto-Type: ins zuletzt aktive Fenster wechseln, Benutzer TAB Kennwort (ENTER) tippen.</summary>
    private async Task EintippenAsync(string bezeichnung, string benutzer, string kennwort, bool mitEnter)
    {
        var titel = _eintipper.ZielTitel();
        Einklappen();
        try
        {
            await _eintipper.EintippenAsync(benutzer, kennwort, mitEnter);
            Status($"{bezeichnung}: eingetippt in „{Kuerzen(titel, 60)}“.", fehler: false);
        }
        catch (Exception ex)
        {
            Status($"Eintippen fehlgeschlagen: {ex.Message}", fehler: true);
            _symbol.ShowBalloonTip(5000, "Eintippen fehlgeschlagen", ex.Message, Forms.ToolTipIcon.Warning);
        }
    }

    private void KennwortEintippen_Click(object sender, RoutedEventArgs e)
    {
        if (_angezeigtesKennwort is string kennwort)
            _ = EintippenAsync(_kennwortRechner ?? "", _einstellungen.LapsBenutzer, kennwort, _einstellungen.EintippenMitEnter);
    }

    private string? _kennwortRechner;

    // ───────────── Eigene Tastatureingaben ─────────────

    private void Eingabe_Geaendert(object? sender, PropertyChangedEventArgs e) =>
        Speicher.SpeichereEinstellungen(_einstellungen);

    private void EingabeTippen_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not Eingabe eg) return;
        if (eg.Kennwort.Length == 0 && eg.Benutzer.Length == 0)
        {
            Status($"„{eg.Name}“ ist leer – unter ⚙ Einstellungen ausfüllen.", fehler: true);
            return;
        }
        _ = EintippenAsync(eg.Name, eg.Benutzer, eg.Kennwort, eg.MitEnter);
    }

    private void EingabeNeu_Click(object sender, RoutedEventArgs e)
    {
        var eg = new Eingabe { Name = "Neue Eingabe", Symbol = "Balken" };
        eg.PropertyChanged += Eingabe_Geaendert;
        _eingaben.Add(eg);
    }

    private void EingabeLoeschen_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not Eingabe eg) return;
        if (MessageBox.Show(this, $"„{eg.Name}“ löschen?", "Arbeitshelfer", MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        eg.PropertyChanged -= Eingabe_Geaendert;
        _eingaben.Remove(eg);
    }

    private void EingabeSymbolDatei_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not Eingabe eg) return;
        var dialog = new OpenFileDialog
        {
            Title = "Symbol wählen",
            Filter = "Programme und Symbole|*.exe;*.ico;*.lnk;*.png;*.jpg;*.bmp|Alle Dateien|*.*",
        };
        if (dialog.ShowDialog(this) == true)
            eg.Symbol = Symbole.DateiPraefix + dialog.FileName;
    }

    private void EingabeKennwort_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is PasswordBox box && box.Tag is Eingabe eg && box.Password != eg.Kennwort)
            box.Password = eg.Kennwort;
    }

    private void EingabeKennwort_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (sender is PasswordBox box && box.Tag is Eingabe eg && box.Password != eg.Kennwort)
            eg.Kennwort = box.Password;
    }

    private void KennwortAnzeigen(string rechner, LapsErgebnis ergebnis)
    {
        _kennwortRechner = rechner;
        _angezeigtesKennwort = ergebnis.Kennwort;
        KennwortRechner.Text = $"{rechner}  ·  blendet sich nach {_einstellungen.KennwortAnzeigenSekunden} s aus";
        KennwortText.Text = ergebnis.Kennwort;
        KennwortKasten.Visibility = Visibility.Visible;
        _kennwortTimer.Stop();
        _kennwortTimer.Interval = TimeSpan.FromSeconds(Math.Max(5, _einstellungen.KennwortAnzeigenSekunden));
        _kennwortTimer.Start();
    }

    private void KennwortAusblenden()
    {
        _kennwortTimer.Stop();
        _angezeigtesKennwort = null;
        KennwortText.Text = "";
        KennwortKasten.Visibility = Visibility.Collapsed;
    }

    private bool KennwortKopieren()
    {
        if (_angezeigtesKennwort is null) return false;
        try
        {
            SichereZwischenablage.Kopieren(_angezeigtesKennwort, _einstellungen.ZwischenablageLeerenNachSekunden);
            return true;
        }
        catch (Exception ex)
        {
            App.FehlerProtokollieren(ex);
            return false;
        }
    }

    private void KennwortKopieren_Click(object sender, RoutedEventArgs e)
    {
        if (KennwortKopieren()) Status("Erneut in die Zwischenablage kopiert.", fehler: false);
    }

    private void KennwortAusblenden_Click(object sender, RoutedEventArgs e) => KennwortAusblenden();

    private void ImVerlaufMerken(string rechner)
    {
        var vorhanden = _verlauf.IndexOf(rechner);
        if (vorhanden == 0) return;
        if (vorhanden > 0) _verlauf.RemoveAt(vorhanden);
        _verlauf.Insert(0, rechner);
        while (_verlauf.Count > MaxVerlauf) _verlauf.RemoveAt(_verlauf.Count - 1);
        _einstellungen.LetzteRechner = _verlauf.ToList();
        Speicher.SpeichereEinstellungen(_einstellungen);
    }

    private void Status(string text, bool fehler)
    {
        LapsStatus.Text = text;
        LapsStatus.Foreground = fehler
            ? new SolidColorBrush(Color.FromRgb(0xCF, 0x22, 0x2E))
            : (Brush)FindResource("TextGedimmt");
    }

    // ───────────── Einstellungen ─────────────

    private static bool AutostartAktiv()
    {
        using var k = Registry.CurrentUser.OpenSubKey(AutostartSchluessel);
        return k?.GetValue(AutostartName) is string;
    }

    private void EinstAutostart_Click(object sender, RoutedEventArgs e)
    {
        using var k = Registry.CurrentUser.CreateSubKey(AutostartSchluessel);
        if (EinstAutostart.IsChecked == true && Environment.ProcessPath is string pfad)
            k.SetValue(AutostartName, $"\"{pfad}\"");
        else
            k.DeleteValue(AutostartName, throwOnMissingValue: false);
    }

    private const string EigenPraefix = "Eigene Taste: ";

    private Kuerzel? EigenesKuerzel() =>
        _einstellungen.EigeneTasteVk == 0 || _einstellungen.EigeneTasteName is null
            ? null
            : new Kuerzel(_einstellungen.EigeneTasteName, (Modifikator)_einstellungen.EigeneTasteMods,
                _einstellungen.EigeneTasteVk, "selbst aufgenommen");

    private Kuerzel AktivesKuerzel() =>
        _einstellungen.Tastenkuerzel == "Eigen" && EigenesKuerzel() is Kuerzel eigen
            ? eigen
            : Tastenkuerzel.Finden(_einstellungen.Tastenkuerzel);

    private void KuerzelListeFuellen()
    {
        var namen = Tastenkuerzel.Auswahl.Select(k => k.Name).ToList();
        if (EigenesKuerzel() is Kuerzel eigen) namen.Insert(0, EigenPraefix + eigen.Name);
        EinstKuerzel.ItemsSource = namen;
        var aktiv = AktivesKuerzel();
        EinstKuerzel.SelectedItem = _einstellungen.Tastenkuerzel == "Eigen" ? EigenPraefix + aktiv.Name : aktiv.Name;
    }

    private void TasteAufnehmen_Click(object sender, RoutedEventArgs e)
    {
        _tastenkuerzel.Aufnahme = true;
        TasteAufnehmenKnopf.Content = "Jetzt Taste drücken …";
        EinstKuerzelHinweis.Text = "Gewünschte Taste drücken (gern mit Strg/Alt/Umschalt/Win). Esc bricht ab.";
    }

    private void TasteAufgenommen(Kuerzel? k, string? meldung)
    {
        TasteAufnehmenKnopf.Content = "Taste aufnehmen";
        if (k is null)
        {
            EinstKuerzelHinweis.Text = meldung ?? "";
            return;
        }
        _einstellungen.EigeneTasteName = k.Name;
        _einstellungen.EigeneTasteVk = k.Vk;
        _einstellungen.EigeneTasteMods = (int)k.Mods;
        _einstellungen.Tastenkuerzel = "Eigen";
        Speicher.SpeichereEinstellungen(_einstellungen);
        var war = _initialisiert;
        _initialisiert = false; // SelectionChanged beim Neufüllen ignorieren
        KuerzelListeFuellen();
        _initialisiert = war;
        KuerzelAnwenden();
        EinstKuerzelHinweis.Text = $"Übernommen: {k.Name}";
    }

    private void KuerzelAnwenden()
    {
        var k = AktivesKuerzel();
        _tastenkuerzel.Kuerzel = k;
        EinstKuerzelHinweis.Text = k.Hinweis;
        InfoKnopf.ToolTip = k.Vk == 0
            ? "Klick: auf-/zuklappen · Ziehen: verschieben · Rechtsklick: Menü"
            : $"Klick oder {k.Name}: auf-/zuklappen · Ziehen: verschieben · Rechtsklick: Menü";
    }

    private void EinstKuerzel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (EinstKuerzel.SelectedItem is not string name || !_initialisiert) return;
        _einstellungen.Tastenkuerzel = name.StartsWith(EigenPraefix) ? "Eigen" : name;
        KuerzelAnwenden();
        Speicher.SpeichereEinstellungen(_einstellungen);
    }

    private void EinstLapsBenutzer_LostFocus(object sender, RoutedEventArgs e)
    {
        _einstellungen.LapsBenutzer = EinstLapsBenutzer.Text.Trim();
        Speicher.SpeichereEinstellungen(_einstellungen);
    }

    private void EinstEnter_Click(object sender, RoutedEventArgs e)
    {
        _einstellungen.EintippenMitEnter = EinstEnter.IsChecked == true;
        Speicher.SpeichereEinstellungen(_einstellungen);
    }

    private void BrowserProfileLaden()
    {
        var art = EinstBrowser.SelectedItem as string ?? Browser.Standard;
        var profile = Browser.Profile(art);
        EinstProfil.ItemsSource = profile;
        EinstProfil.SelectedValue = _einstellungen.KiProfil;
        if (EinstProfil.SelectedValue is null && art != Browser.Standard && profile.Count > 0)
            EinstProfil.SelectedIndex = 0;
        var mitProfil = art != Browser.Standard;
        EinstProfilBereich.Visibility = mitProfil ? Visibility.Visible : Visibility.Collapsed;
        EinstProfilHinweis.Text = mitProfil && profile.Count == 0
            ? $"Keine {art}-Profile gefunden – es wird das zuletzt benutzte Profil verwendet."
            : "Die KI öffnet immer in diesem Profil, egal in welchem du gerade bist.";
    }

    private void EinstBrowser_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialisiert || EinstBrowser.SelectedItem is not string art) return;
        _einstellungen.KiBrowser = art;
        _einstellungen.KiProfil = null;
        BrowserProfileLaden();
        _einstellungen.KiProfil = EinstProfil.SelectedValue as string;
        Speicher.SpeichereEinstellungen(_einstellungen);
    }

    private void EinstProfil_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialisiert) return;
        _einstellungen.KiProfil = EinstProfil.SelectedValue as string;
        Speicher.SpeichereEinstellungen(_einstellungen);
    }

    private void KiTesten_Click(object sender, RoutedEventArgs e) => KiOeffnen();

    // ── KI als Programm ──

    private bool _programmeGeladen;

    private void KiArtAnzeigen()
    {
        var programm = _einstellungen.KiArt == "Programm";
        EinstKiWebBereich.Visibility = programm ? Visibility.Collapsed : Visibility.Visible;
        EinstKiProgrammBereich.Visibility = programm ? Visibility.Visible : Visibility.Collapsed;
        BtnKi.ToolTip = programm && _einstellungen.KiProgrammName is string n
            ? $"{n} öffnen (Strg+2)"
            : "KI im Browser öffnen (Strg+2)";
        KiProgrammHinweisSetzen();
        if (programm && !_programmeGeladen) _ = ProgrammlisteLadenAsync();
    }

    private void KiProgrammHinweisSetzen()
    {
        EinstKiProgrammHinweis.Text = string.IsNullOrEmpty(_einstellungen.KiProgrammStart)
            ? "Noch kein Programm gewählt."
            : $"Gewählt: {_einstellungen.KiProgrammName}";
    }

    private async Task ProgrammlisteLadenAsync()
    {
        _programmeGeladen = true;
        EinstKiProgrammHinweis.Text = "Lade installierte Programme …";
        List<StartApp> liste;
        try
        {
            liste = await Programme.StartAppsAsync();
        }
        catch (Exception ex)
        {
            App.FehlerProtokollieren(ex);
            liste = new();
        }

        // Bereits gewählte Datei (nicht aus dem Startmenü) mit aufnehmen.
        if (_einstellungen.KiProgrammStart is string start && liste.All(a => a.Start != start))
            liste.Insert(0, new StartApp(_einstellungen.KiProgrammName ?? start, start));

        var war = _initialisiert;
        _initialisiert = false;
        EinstKiProgramm.ItemsSource = liste;
        EinstKiProgramm.SelectedItem = liste.FirstOrDefault(a => a.Start == _einstellungen.KiProgrammStart);
        _initialisiert = war;

        // Noch nichts gewählt: Claude vorschlagen, falls installiert.
        if (EinstKiProgramm.SelectedItem is null &&
            liste.FirstOrDefault(a => a.Name.Equals("Claude", StringComparison.OrdinalIgnoreCase)) is StartApp claude)
        {
            EinstKiProgramm.SelectedItem = claude;
            ProgrammUebernehmen(claude);
        }

        KiProgrammHinweisSetzen();
        if (liste.Count == 0)
            EinstKiProgrammHinweis.Text = "Programmliste nicht verfügbar – bitte über „Datei …“ wählen.";
    }

    private void ProgrammUebernehmen(StartApp app)
    {
        _einstellungen.KiProgrammName = app.Name;
        _einstellungen.KiProgrammStart = app.Start;
        _einstellungen.KiProgrammProzess = Programme.ProzessRaten(app.Name, app.Start);
        Speicher.SpeichereEinstellungen(_einstellungen);
        KiArtAnzeigen();
    }

    private void EinstKiArt_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialisiert) return;
        _einstellungen.KiArt = EinstKiArt.SelectedIndex == 1 ? "Programm" : "Webseite";
        Speicher.SpeichereEinstellungen(_einstellungen);
        KiArtAnzeigen();
    }

    private void EinstKiProgramm_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialisiert || EinstKiProgramm.SelectedItem is not StartApp app) return;
        ProgrammUebernehmen(app);
    }

    private void EinstKiProgrammDatei_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Programm für die KI wählen",
            Filter = "Programme und Verknüpfungen|*.exe;*.lnk|Alle Dateien|*.*",
        };
        if (dialog.ShowDialog(this) != true) return;
        var app = new StartApp(Path.GetFileNameWithoutExtension(dialog.FileName), dialog.FileName);
        var liste = (EinstKiProgramm.ItemsSource as List<StartApp>) ?? new List<StartApp>();
        liste.Insert(0, app);
        var war = _initialisiert;
        _initialisiert = false;
        EinstKiProgramm.ItemsSource = null;
        EinstKiProgramm.ItemsSource = liste;
        EinstKiProgramm.SelectedItem = app;
        _initialisiert = war;
        ProgrammUebernehmen(app);
    }

    // ── LAPS an/aus ──

    private void LapsAktivAnwenden()
    {
        var an = _einstellungen.LapsAktiv;
        LapsTeil.Visibility = an ? Visibility.Visible : Visibility.Collapsed;
        EingabenTitel.Visibility = an ? Visibility.Collapsed : Visibility.Visible;
        EinstLapsBereich.Visibility = an ? Visibility.Visible : Visibility.Collapsed;
        BtnLaps.Content = an ? "\uE8D7" : "\uE765";
        BtnLaps.ToolTip = an ? "LAPS & Tastatureingaben (Strg+3)" : "Tastatureingaben (Strg+3)";
        if (!an) KennwortAusblenden();
    }

    private void EinstLapsAktiv_Click(object sender, RoutedEventArgs e)
    {
        _einstellungen.LapsAktiv = EinstLapsAktiv.IsChecked == true;
        Speicher.SpeichereEinstellungen(_einstellungen);
        LapsAktivAnwenden();
    }

    private void EinstKiAdresse_LostFocus(object sender, RoutedEventArgs e)
    {
        var adresse = EinstKiAdresse.Text.Trim();
        if (Uri.TryCreate(adresse, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            _einstellungen.KiAdresse = adresse;
            Speicher.SpeichereEinstellungen(_einstellungen);
        }
        else
        {
            EinstKiAdresse.Text = _einstellungen.KiAdresse;
        }
    }
}
