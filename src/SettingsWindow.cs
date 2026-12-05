using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using TaskDock.Native;
using TaskDock.Services;

namespace TaskDock;

/// <summary>
/// Alle Einstellungen an einem Ort (statt nur im Rechtsklick-Menü). Änderungen gelten sofort.
/// Das Fenster folgt dem Dock-Stil (hell/dunkel), weil es dieselben Farb-Ressourcen nutzt.
/// </summary>
internal sealed class SettingsWindow : Window
{
    private readonly Settings _s;
    private readonly MainWindow _dock;
    private readonly StackPanel _page = new() { Margin = new Thickness(28, 20, 28, 28) };
    private readonly StackPanel _nav = new() { Margin = new Thickness(12, 20, 12, 12) };
    private readonly ScrollViewer _scroll;
    private readonly Dictionary<string, FrameworkElement> _sections = new();
    private TextBlock? _hotkeyStatus, _cityText;

    public SettingsWindow(Settings settings, MainWindow dock)
    {
        _s = settings;
        _dock = dock;
        Title = "TaskDock – Einstellungen";
        Width = 860;
        Height = 780;
        MinWidth = 640;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = (FontFamily)FindResource("UiFont");
        FontSize = 13.5;
        SetResourceReference(BackgroundProperty, "MenuBg");
        SetResourceReference(ForegroundProperty, "TextPrimary");

        _scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _page };
        var navBorder = new Border { Width = 200, Child = _nav, BorderThickness = new Thickness(0, 0, 1, 0) };
        navBorder.SetResourceReference(Border.BorderBrushProperty, "MenuBorder");
        navBorder.SetResourceReference(Border.BackgroundProperty, "SoftBg");
        var root = new DockPanel();
        DockPanel.SetDock(navBorder, Dock.Left);
        root.Children.Add(navBorder);
        root.Children.Add(_scroll);
        Content = root;

        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 0, 0, 18) };
        header.Children.Add(new TextBlock { Text = "TaskDock", FontSize = 20, FontWeight = FontWeights.SemiBold });
        _nav.Children.Add(header);

        Build();
        SourceInitialized += (_, _) => ApplyTitleBar();
    }

    /// <summary>Dunkle oder helle Titelleiste passend zum Dock-Stil.</summary>
    public void ApplyTitleBar()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int dark = DockStyles.Resolve(_s.DockStyle) == "light" ? 0 : 1;
        Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
    }

    // ------------------------------------------------------------------ Seiten

    private void Build()
    {
        // ---------------- Dock
        Section("dock", "", "Dock");
        Choice("Stil", "Aussehen der Leiste, Ausklapp-Fenster und Menüs.",
            DockStyles.All, () => _s.DockStyle, id => { _dock.SetDockStyle(id); ApplyTitleBar(); });
        Choice("Animation beim Drüberfahren", "Wie die App-Symbole reagieren, wenn die Maus darüberfährt.", DockHoverFx.Modes,
            () => _s.DockHoverEffect ?? "lupe", id => _dock.SetHoverEffect(id));
        Choice("Form", null, new[] { ("float", "Schwebend mit runden Ecken"), ("edge", "Randlos wie Windows") },
            () => _s.DockFloating ? "float" : "edge", id => _dock.SetDockFloating(id == "float"));
        Choice("Größe", null, MainWindow.DockSizes.Select(d => (d.Id, d.Name)).ToArray(),
            () => _s.DockSize ?? "m", id => { _s.DockSize = id; _s.Save(); _dock.ApplyDockSize(); });
        Choice("Position", null, new[] { ("bottom", "Unten"), ("top", "Oben") }, () => _s.Edge, id => _dock.SetEdge(id));
        Toggle("Automatisch ausblenden", "Das Dock verschwindet und gleitet hervor, sobald die Maus an den Bildschirmrand stößt – " +
                                         "Fenster nutzen dann den ganzen Bildschirm.",
            () => _s.DockAutoHide, v => _dock.SetAutoHide(v));
        Toggle("Fenstervorschau beim Drüberfahren", "Live-Bild der offenen Fenster über dem App-Symbol.",
            () => _s.ShowPreviews, v => _dock.SetPreviews(v));
        Toggle("Einheitliche Symbol-Kacheln", "Jedes App-Symbol sitzt auf einer abgerundeten Kachel in seiner Farbe.",
            () => _s.IconTiles, v => _dock.SetExtra(() => _s.IconTiles = v));
        Toggle("Akzentfarbe aus dem Album-Cover", "Leuchtpunkte, Schalter und Fortschritt nehmen weich die Farbe des laufenden Songs an.",
            () => _s.CoverAccent, v => _dock.SetExtra(() => _s.CoverAccent = v));
        Toggle("Symbole gleiten und hüpfen", "Beim Öffnen/Schließen von Apps rücken die Symbole weich nach; gestartete Apps hüpfen, bis ihr Fenster da ist.",
            () => _s.AppAnimations, v => _dock.SetExtra(() => _s.AppAnimations = v));
        Toggle("Dynamic Island", "Kleine Pille über dem Dock für Lautstärke (Mausrad), Bluetooth, Timer und neue Songs.",
            () => _s.ShowIsland, v => _dock.SetExtra(() => _s.ShowIsland = v));
        Toggle("Neuer Song in der Dynamic Island", null, () => _s.IslandSongs, v => _dock.SetExtra(() => _s.IslandSongs = v));
        Toggle("Download-Stapel", "Ordner-Symbol im Dock: Klick fächert die neuesten Downloads auf.",
            () => _s.ShowDownloads, v => _dock.SetExtra(() => _s.ShowDownloads = v));
        Toggle("Dock auch auf weiteren Bildschirmen", "Zeigt dort die Apps, deren Fenster auf diesem Bildschirm liegen.",
            () => _s.SecondaryDocks, v => _dock.SetSecondaryDocks(v));
        Toggle("Windows-Taskleiste ausblenden", "Das Dock ersetzt die Taskleiste.",
            () => _s.HideWindowsTaskbar, v => { _s.HideWindowsTaskbar = v; _s.Save(); _dock.ApplyTaskbarHiding(); });
        Toggle("Infobereich-Symbole im Dock", "Symbole von Hintergrund-Apps (Discord, Steam …) mit Rechtsklick-Menü.",
            () => _s.ShowTray, v => { _s.ShowTray = v; _s.Save(); _dock.ApplyWidgetVisibility(); });
        Toggle("Mit Windows starten", null, Autostart.IsEnabled, Autostart.Set);
        Hint("Apps sortieren: Symbol mit der Maus ziehen. Laufende App bis zu den angehefteten ziehen = anheften, " +
             "angeheftete App nach oben aus dem Dock ziehen = lösen. Programme/Verknüpfungen aus dem Explorer aufs Dock ziehen = anheften.");

        // ---------------- Widgets
        Section("widgets", "", "Widgets im Dock");
        Toggle("Claude-Status", null, () => _s.ShowClaude, v => SetWidget(() => _s.ShowClaude = v));
        var limitsRow = Row("Claude-Limits (5 Stunden / Woche)",
            "Zeigt im Claude-Widget, wie viel deines Pro/Max-Limits genutzt ist. Dafür trägt TaskDock in Claude Code eine " +
            "Statuszeile ein (~/.claude/settings.json, vorher gesichert); Claude Code meldet die Werte nach jeder Antwort. " +
            "Es werden keine Anmeldedaten gelesen und nichts verschickt.");
        var limitsStatus = new TextBlock { FontSize = 12, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
        limitsStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        void ShowLimitsStatus() => limitsStatus.Text = ClaudeUsage.IsConnected()
            ? (ClaudeUsage.Read() is { } u ? $"Verbunden – zuletzt {u.At.ToLocalTime():t}." : "Verbunden – Werte kommen nach der nächsten Antwort von Claude.")
            : ClaudeUsage.OtherStatusLine() is { } other ? $"Nicht verbunden. Achtung: Claude Code hat schon eine eigene Statuszeile ({other}) – Verbinden ersetzt sie."
            : "Nicht verbunden.";
        ShowLimitsStatus();
        limitsRow.Children.Add(limitsStatus);
        var limitButtons = new StackPanel { Orientation = Orientation.Horizontal };
        limitButtons.Children.Add(Button("Verbinden", () =>
        {
            try { ClaudeUsage.Connect(); }
            catch (Exception ex) { Log.Error("Claude-Limits verbinden", ex); limitsStatus.Text = "Verbinden fehlgeschlagen: " + ex.Message; return Task.CompletedTask; }
            ShowLimitsStatus();
            return Task.CompletedTask;
        }));
        limitButtons.Children.Add(Button("Trennen", () =>
        {
            try { ClaudeUsage.Disconnect(); }
            catch (Exception ex) { Log.Error("Claude-Limits trennen", ex); }
            ShowLimitsStatus();
            return Task.CompletedTask;
        }));
        limitsRow.Children.Add(limitButtons);
        Toggle("Musik", null, () => _s.ShowMedia, v => SetWidget(() => _s.ShowMedia = v));
        Choice("Musik-App", "Nach dieser App richten sich Musik-Widget, Songtexte, Live-Hintergrund und Equalizer. " +
                            "Automatisch: Spotify oder Apple Music, sonst was gerade spielt.",
            MusicApps.Choices, () => MusicApps.Normalize(_s.MusicApp),
            id => { _s.MusicApp = id; _s.Save(); MediaService.Instance.SetPreferred(id); });
        Toggle("Fokus-Timer", null, () => _s.ShowFocus, v => SetWidget(() => _s.ShowFocus = v));
        Toggle("Wetter", null, () => _s.ShowWeather, v => SetWidget(() => _s.ShowWeather = v));
        Toggle("CPU, RAM & GPU", null, () => _s.ShowStats, v => SetWidget(() => _s.ShowStats = v));
        Toggle("Netzwerk-Tempo im Systemmonitor", "Down- und Upload pro Sekunde.", () => _s.ShowNetSpeed, v => _dock.SetExtra(() => _s.ShowNetSpeed = v));
        Toggle("Bluetooth", null, () => _s.ShowBluetooth, v => SetWidget(() => _s.ShowBluetooth = v));
        Toggle("Ton & Lautstärkemixer", null, () => _s.ShowSound, v => SetWidget(() => _s.ShowSound = v));
        Toggle("Netzwerk & Akku", null, () => _s.ShowSystem, v => SetWidget(() => _s.ShowSystem = v));

        var cityRow = Row("Wetter-Ort", null);
        var cityPanel = new StackPanel { Orientation = Orientation.Horizontal };
        _cityText = new TextBlock { Text = _s.WeatherCity ?? "nicht festgelegt", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        _cityText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        cityPanel.Children.Add(_cityText);
        cityPanel.Children.Add(Button("Ändern …", async () =>
        {
            await _dock.AskWeatherCityAsync();
            _cityText.Text = _s.WeatherCity ?? "nicht festgelegt";
        }));
        cityRow.Children.Add(cityPanel);

        Choice("Fokus-Zeit", null, new[] { ("15", "15 min"), ("25", "25 min"), ("45", "45 min"), ("50", "50 min"), ("60", "60 min") },
            () => _s.FocusMinutes.ToString(), id => { _s.FocusMinutes = int.Parse(id); _s.Save(); _dock.ApplyFocusSettings(); });
        Choice("Pause", null, new[] { ("3", "3 min"), ("5", "5 min"), ("10", "10 min"), ("15", "15 min") },
            () => _s.BreakMinutes.ToString(), id => { _s.BreakMinutes = int.Parse(id); _s.Save(); _dock.ApplyFocusSettings(); });

        // ---------------- Desktop
        Section("desktop", "", "Desktop");
        Toggle("Live-Hintergrund", "Bewegter Hintergrund in den Farben des Album-Covers, reagiert auf die Musik.",
            () => _s.DesktopWallpaper, v => { _s.DesktopWallpaper = v; _s.Save(); _dock.DesktopHost?.ApplyWallpaper(); });
        Toggle("Live-Hintergrund auch auf weiteren Bildschirmen", null,
            () => _s.WallpaperAllMonitors, v => { _s.WallpaperAllMonitors = v; _s.Save(); _dock.DesktopHost?.ApplyWallpaper(); });
        Toggle("Equalizer", "Balken im Takt der Musik (hört nur die Musik-App, sonst alles außer Discord).",
            () => _s.ShowEqualizer, v => { _s.ShowEqualizer = v; _s.Save(); _dock.DesktopHost?.ApplyWallpaper(); });
        Toggle("Desktop-Symbole ausblenden", "Für einen aufgeräumten Desktop – solange TaskDock läuft (die Windows-Einstellung bleibt unverändert).",
            () => _s.HideDesktopIcons, v => { _s.HideDesktopIcons = v; _s.Save(); _dock.DesktopHost?.ApplyWallpaper(); });
        Toggle("Songtexte", "Lyrics zum laufenden Song auf dem Hintergrund.",
            () => _s.DesktopLyrics, v => { _s.DesktopLyrics = v; _s.Save(); _dock.DesktopHost?.ApplyWallpaper(); });
        Choice("Songtext-Stil", null, Desktop.LyricsRenderer.Styles.Select(x => (x.Id, x.Name)).ToArray(),
            () => _s.LyricsStyle, id => { _s.LyricsStyle = id; _s.Save(); _dock.DesktopHost?.ApplyWallpaper(); });
        Choice("Songtext-Größe", null, new[] { ("s", "Klein"), ("m", "Mittel"), ("l", "Groß") },
            () => _s.LyricsSize ?? "m", id => { _s.LyricsSize = id; _s.Save(); _dock.DesktopHost?.ApplyWallpaper(); });
        FontChoice();
        Toggle("Weitere Songtext-Quellen",
            "Findet LRCLIB keine eindeutige Fassung, werden LyricsPlus, NetEase, Kugou, SyncLRC und Better Lyrics gefragt " +
            "(Titel, Interpret, Album und Länge werden dorthin geschickt). Gewählt wird das Timing, das die meisten bestätigen.",
            () => _s.LyricsExtraSources, v => { _s.LyricsExtraSources = v; _s.Save(); _dock.DesktopHost?.ApplyWallpaper(); });
        foreach (var (id, name) in Desktop.DesktopHost.Widgets)
        {
            var widgetId = id;
            Toggle("Widget: " + name, null, () => _dock.DesktopHost?.IsWidgetVisible(widgetId) ?? true,
                v => _dock.DesktopHost?.SetWidgetVisible(widgetId, v));
        }
        Choice("Uhr-Design", "Auch per Rechtsklick auf die Uhr. Farben und Schrift kommen vom Widget-Stil.", Desktop.DeskClock.Designs,
            () => _s.DeskClockDesign ?? "standard", id => _dock.DesktopHost?.SetClockDesign(id));
        Choice("Widget-Stil", null, Desktop.DeskThemes.All,
            () => _s.DeskStyle ?? "glass", id => { _s.DeskStyle = id; _s.Save(); _dock.DesktopHost?.ApplyDeskStyle(); });
        Choice("Widget-Größe (alle)", "Einzeln: Rechtsklick aufs Widget → Größe, oder Strg + Mausrad über dem Widget. " +
                                       "Beim Verschieben rasten Widgets an Rändern und aneinander ein (Alt halten = frei).",
            Desktop.DeskWidgetWindow.Sizes.Select(x => (x.Scale.ToString(System.Globalization.CultureInfo.InvariantCulture), x.Name)).ToArray(),
            () => (_s.DeskWidgets.Values.FirstOrDefault()?.Scale ?? 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
            id => _dock.DesktopHost?.SetAllWidgetScale(double.Parse(id, System.Globalization.CultureInfo.InvariantCulture)));
        var reset = Row("Widgets an ihren Startplatz", null);
        reset.Children.Add(Button("Zurücksetzen", () => { _dock.DesktopHost?.ResetPositions(); return Task.CompletedTask; }));

        // ---------------- Suche
        Section("search", "", "Schnellsuche");
        Choice("Tastenkürzel", "Öffnet die Suche von überall.",
            new[] { ("Alt+Space", "Alt + Leertaste"), ("Ctrl+Space", "Strg + Leertaste"), ("Ctrl+Alt+Space", "Strg + Alt + Leertaste"), ("Aus", "Aus") },
            () => _s.SearchHotkey ?? "Alt+Space",
            id => { _s.SearchHotkey = id; _s.Save(); _dock.RegisterSearchHotkey(); UpdateHotkeyStatus(); });
        _hotkeyStatus = Hint("");
        UpdateHotkeyStatus();
        Hint("Rechner: Einfach eine Rechnung tippen (z. B. 12*7, (3+4)^2, 20 % von 85) – Enter kopiert das Ergebnis.");
        var history = Row("Suchverlauf", "Häufig geöffnete Treffer stehen weiter oben.");
        history.Children.Add(Button("Löschen", () => { _s.SearchUsage.Clear(); _s.Save(); return Task.CompletedTask; }));

        // ---------------- Über
        Section("about", "", "Über TaskDock");
        var about = Row("Version " + (typeof(App).Assembly.GetName().Version?.ToString(3) ?? "1.0"), "Eigene Taskleiste mit Live-Widgets und Desktop.");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(Button("Protokoll", () => { Open(Path.Combine(AppPaths.DataDir, "log.txt")); return Task.CompletedTask; }));
        buttons.Children.Add(Button("Datenordner", () => { Open(AppPaths.DataDir); return Task.CompletedTask; }));
        about.Children.Add(buttons);
        var updates = Row("Updates", string.IsNullOrWhiteSpace(_s.UpdateRepo)
            ? "Noch kein GitHub-Repository eingetragen – Updates sind aus."
            : $"Neue Versionen kommen von github.com/{_s.UpdateRepo} (Releases).");
        var updateStatus = new TextBlock { FontSize = 12, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
        updateStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        updateStatus.Text = _dock.Updates.Available is { } avail ? $"Version {avail.Version.ToString(3)} ist verfügbar." : "";
        updates.Children.Add(updateStatus);
        var updateButtons = new StackPanel { Orientation = Orientation.Horizontal };
        updateButtons.Children.Add(Button("Jetzt suchen", async () =>
        {
            updateStatus.Text = "Suche …";
            var r = await _dock.Updates.CheckAsync(_s.UpdateRepo);
            updateStatus.Text = string.IsNullOrWhiteSpace(_s.UpdateRepo) ? "Kein Repository eingetragen."
                : r != null ? $"Version {r.Version.ToString(3)} ist verfügbar – „Installieren“ startet TaskDock neu."
                : $"Du hast die neueste Version ({Updater.Current.ToString(3)}).";
        }));
        updateButtons.Children.Add(Button("Installieren", () => _dock.InstallUpdateAsync()));
        updates.Children.Add(updateButtons);
        Toggle("Automatisch nach Updates suchen", "Beim Start und alle 6 Stunden (nur eine Abfrage bei GitHub).",
            () => _s.AutoUpdateCheck, v => { _s.AutoUpdateCheck = v; _s.Save(); });

        var exit = Row("TaskDock beenden", "Holt die Windows-Taskleiste zurück.");
        exit.Children.Add(Button("Beenden", () => { Close(); _dock.Close(); return Task.CompletedTask; }));
    }

    private void SetWidget(Action change)
    {
        change();
        _s.Save();
        _dock.ApplyWidgetVisibility();
    }

    private void UpdateHotkeyStatus()
    {
        if (_hotkeyStatus == null) return;
        var wanted = _s.SearchHotkey ?? "Alt+Space";
        var active = _dock.ActiveHotkey;
        _hotkeyStatus.Text = wanted.Equals("Aus", StringComparison.OrdinalIgnoreCase) ? "Kein Tastenkürzel – die Suche öffnest du über die Lupe im Dock."
            : active == null ? "Dieses Tastenkürzel ist schon von einem anderen Programm belegt."
            : active != wanted ? $"Belegt – stattdessen aktiv: {MainWindow.HotkeyLabel(active)}"
            : $"Aktiv: {MainWindow.HotkeyLabel(active)}";
    }

    private static void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("Öffnen " + path, ex); }
    }

    // ------------------------------------------------------------------ Bausteine

    private void Section(string id, string glyph, string title)
    {
        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, _sections.Count == 0 ? 0 : 28, 0, 10) };
        head.Children.Add(new TextBlock { Text = glyph, Style = (Style)FindResource("Glyph"), FontSize = 18, Margin = new Thickness(0, 0, 12, 0) });
        head.Children.Add(new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeights.SemiBold });
        _page.Children.Add(head);
        _sections[id] = head;

        var nav = new Button { Style = (Style)FindResource("FlyoutRow"), HorizontalContentAlignment = HorizontalAlignment.Left };
        var navContent = new StackPanel { Orientation = Orientation.Horizontal };
        navContent.Children.Add(new TextBlock { Text = glyph, Style = (Style)FindResource("Glyph"), FontSize = 14, Margin = new Thickness(0, 0, 12, 0) });
        navContent.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center });
        nav.Content = navContent;
        nav.Click += (_, _) =>
        {
            var pos = head.TransformToAncestor(_page).Transform(new Point(0, 0));
            _scroll.ScrollToVerticalOffset(pos.Y);
        };
        _nav.Children.Add(nav);
    }

    /// <summary>Karte mit Titel/Beschreibung links; das Bedienelement kommt als zweites Kind dazu.</summary>
    private StackPanel Row(string title, string? description)
    {
        var card = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 0, 0, 6) };
        card.SetResourceReference(Border.BackgroundProperty, "CardBg");
        var panel = new StackPanel();
        var text = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        text.Children.Add(new TextBlock { Text = title, FontSize = 14, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrEmpty(description))
        {
            var d = new TextBlock { Text = description, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
            d.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            text.Children.Add(d);
        }
        panel.Children.Add(text);
        card.Child = panel;
        _page.Children.Add(card);
        return panel;
    }

    private void Toggle(string title, string? description, Func<bool> get, Action<bool> set)
    {
        var card = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 0, 0, 6) };
        card.SetResourceReference(Border.BackgroundProperty, "CardBg");
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        text.Children.Add(new TextBlock { Text = title, FontSize = 14, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrEmpty(description))
        {
            var d = new TextBlock { Text = description, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
            d.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            text.Children.Add(d);
        }
        grid.Children.Add(text);
        var sw = new ToggleButton { Style = (Style)FindResource("SwitchToggle"), IsChecked = get(), VerticalAlignment = VerticalAlignment.Center };
        sw.Click += (_, _) =>
        {
            try { set(sw.IsChecked == true); }
            catch (Exception ex) { Log.Error("Einstellung " + title, ex); }
        };
        Grid.SetColumn(sw, 1);
        grid.Children.Add(sw);
        card.Child = grid;
        _page.Children.Add(card);
    }

    private void Choice(string title, string? description, (string Id, string Name)[] options, Func<string> get, Action<string> set)
    {
        var row = Row(title, description);
        var wrap = new WrapPanel();
        var buttons = new List<ToggleButton>();
        foreach (var (id, name) in options)
        {
            var b = new ToggleButton { Style = (Style)FindResource("ChipToggle"), Content = name, Tag = id, IsChecked = get() == id };
            b.Click += (_, _) =>
            {
                foreach (var other in buttons) other.IsChecked = other == b;
                try { set((string)b.Tag); }
                catch (Exception ex) { Log.Error("Einstellung " + title, ex); }
            };
            buttons.Add(b);
            wrap.Children.Add(b);
        }
        row.Children.Add(wrap);
    }

    /// <summary>Schrift-Auswahl: jeder Knopf in seiner eigenen Schrift.</summary>
    private void FontChoice()
    {
        var row = Row("Songtext-Schrift", null);
        var wrap = new WrapPanel();
        var buttons = new List<ToggleButton>();
        foreach (var (id, name, family) in Desktop.LyricsRenderer.Fonts)
        {
            var b = new ToggleButton
            {
                Style = (Style)FindResource("ChipToggle"),
                Content = new TextBlock { Text = name, FontSize = 14, FontFamily = family != null ? new FontFamily(family) : FontFamily },
                IsChecked = (_s.LyricsFont ?? "auto") == id,
                Tag = id,
            };
            b.Click += (_, _) =>
            {
                foreach (var other in buttons) other.IsChecked = other == b;
                _s.LyricsFont = (string)b.Tag;
                _s.Save();
                _dock.DesktopHost?.ApplyWallpaper();
            };
            buttons.Add(b);
            wrap.Children.Add(b);
        }
        row.Children.Add(wrap);
    }

    private TextBlock Hint(string text)
    {
        var t = new TextBlock { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 2, 4, 8) };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        _page.Children.Add(t);
        return t;
    }

    private FrameworkElement Button(string text, Func<Task> action)
    {
        var b = new Button { Style = (Style)FindResource("TextButton"), Content = new TextBlock { Text = text }, Margin = new Thickness(0, 0, 8, 0), HorizontalAlignment = HorizontalAlignment.Left };
        b.Click += async (_, _) =>
        {
            try { await action(); }
            catch (Exception ex) { Log.Error("Einstellung " + text, ex); }
        };
        return b;
    }

    /// <summary>Testmodus: Inhalt ohne Fenster zeichnen.</summary>
    internal FrameworkElement SnapshotContent()
    {
        var content = (FrameworkElement)Content;
        Content = null;
        var frame = new Border { Child = content, Width = 860 };
        frame.SetResourceReference(Border.BackgroundProperty, "MenuBg");
        TextElement.SetForeground(frame, (Brush)FindResource("TextPrimary"));
        TextElement.SetFontFamily(frame, FontFamily);
        TextElement.SetFontSize(frame, FontSize);
        _scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        return frame;
    }
}
