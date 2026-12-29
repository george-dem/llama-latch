using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Latch;

public partial class MainWindow : Window
{
    readonly App _app;
    readonly Dictionary<string, Row> _rows = [];
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    List<OllamaHost.Loaded> _models = [];
    bool _filling, _polling;

    class Row
    {
        public required Border Card; public required TextBlock Name, Info, State; public required CheckBox Switch; public required Button Folder; public required StackPanel Bars; public int[] Drawn = []; public string Location = "";
    }

    public MainWindow(App app)
    {
        _app = app;
        InitializeComponent();
        _filling = true; NewApps.SelectedIndex = (int)app.Store.Config.NewApps;
        CurrentVersion.Text = Updater.Current.ToString(3);
        foreach (var (text, hours) in new[] { ("30 min", 0.5), ("1 hour", 1), ("6 hours", 6), ("12 hours", 12), ("Daily", 24) })
        {
            var b = new RadioButton { Content = text, GroupName = "Every", Style = (Style)FindResource("Segment"), IsChecked = app.Store.Config.UpdateHours == hours };
            b.Checked += (_, _) => app.Store.Change(c => c.UpdateHours = hours);
            Every.Children.Add(b);
        }
        _filling = false;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && UpdatePanel.IsVisible) { ShowUpdates(false); e.Handled = true; } };
        _timer.Tick += (_, _) => Refresh();
        IsVisibleChanged += (_, _) => { if (IsVisible) { Refresh(); _timer.Start(); } else _timer.Stop(); };
    }

    protected override void OnClosing(CancelEventArgs e) { e.Cancel = true; Hide(); }     // stays in the tray

    async void Refresh()
    {
        bool on = _app.Gate.Listening, paused = _app.Store.Config.PausedAll;
        _filling = true; GateSwitch.IsChecked = on; _filling = false; GateSwitch.IsEnabled = !_app.Busy;
        GateLabel.Text = on ? "Latch on" : "Latch off";
        PauseButton.Content = paused ? "Unblock all" : "Block all"; PauseButton.IsEnabled = on;
        UnloadButton.IsEnabled = on && _models.Count > 0;

        Headline.Text = _app.Busy ? "One moment" : !on ? "Ollama is open to every app" : paused ? "All apps are blocked"
            : _app.Ollama.Ready ? "Ollama is guarded" : "Waiting for Ollama";
        Detail.Text = _app.Status ?? (!on ? "Turn Latch on to choose which apps can use it. Ollama restarts once, which takes a few seconds."
            : _app.Ollama.Problem ?? (_models.Count == 0 ? "No model is loaded, so the GPU is free."
            : string.Join(", ", _models.Select(m => $"{m.Name} is using {m.Gb:0.0} GB of GPU memory"))));

        RefreshUpdates();

        var apps = _app.Store.Apps().OrderBy(a => a.Access == Access.Ask && a.LastSeen is not null ? 0 : 1).ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        foreach (var gone in _rows.Keys.Except(apps.Select(a => a.Key)).ToList()) { List.Children.Remove(_rows[gone].Card); _rows.Remove(gone); }
        for (int i = 0; i < apps.Count; i++)
        {
            var a = apps[i];
            if (!_rows.TryGetValue(a.Key, out var r)) { _rows[a.Key] = r = MakeRow(a); List.Children.Insert(i, r.Card); }
            else if (List.Children.IndexOf(r.Card) != i && !r.Switch.IsKeyboardFocused) { List.Children.Remove(r.Card); List.Children.Insert(Math.Min(i, List.Children.Count), r.Card); }
            var u = _app.Store.Total(a.Key, 1);
            r.Name.Text = a.Name;
            r.Location = a.Location; r.Folder.ToolTip = "Show folder: " + a.Location; r.Folder.IsEnabled = System.IO.Path.IsPathFullyQualified(a.Location);
            r.Info.Text = a.LastSeen is null ? "Hasn't used Ollama yet"
                : $"Today: {Plural(u.Requests, "request")}, {Time(u.Seconds)} of AI time" + (u.Blocked > 0 ? $", {u.Blocked:N0} refused" : "") + (a.BlockedModels.Count > 0 ? $"  ·  {Plural(a.BlockedModels.Count, "model")} blocked" : "") + $"  ·  Last seen {Ago(a.LastSeen.Value)}";
            r.Info.ToolTip = $"Today: {u.TokensIn:N0} tokens read, {u.TokensOut:N0} written";
            bool working = _app.Gate.IsWorking(a.Key);
            r.State.Text = a.Access switch { Access.Ask => "Will ask", Access.Block => "Blocked", _ => paused ? "Paused" : working ? "Using it now" : "Allowed" };
            r.Bars.Visibility = ActualWidth < 860 ? Visibility.Collapsed : Visibility.Visible;
            DrawBars(r, _app.Store.Daily(a.Key, 7));
            r.State.FontWeight = working && a.Access == Access.Allow && !paused ? FontWeights.SemiBold : FontWeights.Normal;
            _filling = true; r.Switch.IsChecked = a.Access == Access.Allow; _filling = false;
        }

        if (ModelsTab.IsChecked != true)
            Note.Text = apps.Count == 0 ? (on ? "No app has used Ollama yet. Apps show up here the first time they do." : "Apps show up here the first time they use Ollama.") : "Turn an app off to stop it using Ollama.";
        RefreshModels(on, paused, apps);

        if (_polling) return;
        _polling = true;
        try { _models = await _app.Ollama.LoadedModels(); if (ModelsTab.IsChecked == true) _installed = await _app.Ollama.InstalledModels() ?? _installed; } finally { _polling = false; }
    }

    /// <summary>The app's picture, or its first letter until one is found. Clicking it lets you choose another.</summary>
    Border Tile(AppEntry a)
    {
        var letter = new TextBlock { Text = a.Name.Length > 0 ? a.Name[..1].ToUpperInvariant() : "?", FontSize = 16, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var box = new Border { Width = 36, Height = 36, CornerRadius = new(8), Child = letter, Margin = new(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Hand, ToolTip = "Choose a picture" };
        box.SetResourceReference(Border.BackgroundProperty, "ControlFillColorDefaultBrush");
        box.MouseLeftButtonUp += (_, _) => ChoosePicture(a.Key);
        ShowPicture(box, a);
        return box;
    }

    static async void ShowPicture(Border box, AppEntry a)
    {
        var picture = await Task.Run(() => AppIcon.Find(a));    // looking through folders shouldn't hold up the window
        if (picture is null) return;
        var image = new Image { Source = picture, Width = 36, Height = 36, Stretch = Stretch.UniformToFill, Clip = new RectangleGeometry(new Rect(0, 0, 36, 36), 8, 8) };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        AutomationProperties.SetName(image, "Picture of " + a.Name);
        box.Child = image;
        box.Background = Brushes.Transparent;
    }

    void ChoosePicture(string key)
    {
        var d = new Microsoft.Win32.OpenFileDialog { Title = "Choose a picture", Filter = "Pictures and programs|*.png;*.jpg;*.jpeg;*.ico;*.bmp;*.gif;*.exe" };
        if (d.ShowDialog(this) != true) return;
        if (!AppIcon.IsPicture(d.FileName)) { MessageBox.Show(this, "That file couldn't be opened as a picture.", "Latch"); return; }
        SetPicture(key, d.FileName);
    }

    void SetPicture(string key, string file)
    {
        _app.Store.Change(c => { if (c.Apps.Find(x => x.Key == key) is { } e) e.Picture = file; });
        if (_rows.Remove(key, out var r)) List.Children.Remove(r.Card);      // drawn again with the new picture
        Refresh();
    }

    /// <summary>Requests on each of the last seven days; today is the brass one.</summary>
    void DrawBars(Row r, int[] days)
    {
        if (r.Drawn.SequenceEqual(days)) return;
        r.Drawn = days;
        r.Bars.Children.Clear();
        double max = Math.Max(1, days.Max());
        for (int i = 0; i < days.Length; i++)
        {
            var bar = new Rectangle { Width = 6, RadiusX = 1.5, RadiusY = 1.5, Margin = new(1.5, 0, 1.5, 0), VerticalAlignment = VerticalAlignment.Bottom, Height = days[i] == 0 ? 2 : Math.Max(4, 28 * days[i] / max) };
            bar.SetResourceReference(Shape.FillProperty, i == days.Length - 1 && days[i] > 0 ? "Brass" : "ControlStrongFillColorDisabledBrush");
            r.Bars.Children.Add(bar);
        }
        r.Bars.ToolTip = "Requests, last 7 days: " + string.Join(", ", days.Select((n, i) => $"{DateTime.Now.AddDays(i - days.Length + 1):ddd} {n:N0}"));
        r.Bars.Background = Brushes.Transparent;                // so the tooltip works between the bars too
    }

    // ------------------------------------------------------------ updates
    void RefreshUpdates()
    {
        var u = _app.Updates; bool isNew = u.Newer is not null;
        UpdateButton.Tag = isNew ? "New" : null;
        AutomationProperties.SetName(UpdateButton, isNew ? $"Updates: {u.Newer} is available" : "Updates");
        if (!UpdatePanel.IsVisible) return;
        NewVersion.Text = isNew ? u.Newer!.ToString() : "–";
        if (isNew) { NewTile.Background = (Brush)FindResource("Brass"); NewVersion.FontWeight = FontWeights.SemiBold; }
        else { NewTile.SetResourceReference(Border.BackgroundProperty, "ControlFillColorDefaultBrush"); NewVersion.FontWeight = FontWeights.Normal; }
        foreach (var t in new[] { NewLabel, NewVersion }) t.SetResourceReference(TextBlock.ForegroundProperty, isNew ? "BrassInk" : "TextFillColorPrimaryBrush");
        var last = _app.Store.Config.LastLooked;
        UpdateText.Text = u.Looking ? "Looking…" : u.Message + (last is null ? "" : $" Looked {Ago(last.Value)}.");
        PageButton.Visibility = isNew ? Visibility.Visible : Visibility.Collapsed;
        PageColumn.Width = isNew ? new(1, GridUnitType.Star) : GridLength.Auto;
        LookButton.IsEnabled = !u.Looking;
    }

    void ShowUpdates(bool show) { UpdatePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed; RefreshUpdates(); if (!show) UpdateButton.Focus(); }
    void UpdatesClicked(object s, RoutedEventArgs e) => ShowUpdates(!UpdatePanel.IsVisible);
    void PageClicked(object s, RoutedEventArgs e) => _app.Updates.OpenPage();
    async void LookClicked(object s, RoutedEventArgs e) { var t = _app.Updates.Look(); RefreshUpdates(); await t; RefreshUpdates(); }

    void FoldersClicked(object s, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (UIElement)s, Placement = System.Windows.Controls.Primitives.PlacementMode.Top };
        foreach (var f in _app.Store.Config.ProjectFolders.ToList())
        {
            var m = new MenuItem { Header = new TextBlock { Text = "Remove " + f } };
            m.Click += (_, _) => _app.Store.Change(c => c.ProjectFolders.Remove(f));
            menu.Items.Add(m);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        var add = new MenuItem { Header = "Add a folder…" };
        add.Click += (_, _) =>
        {
            var d = new Microsoft.Win32.OpenFolderDialog { Title = "Choose the folder that holds your projects" };
            if (d.ShowDialog(this) == true) _app.Store.Change(c => { if (!c.ProjectFolders.Contains(d.FolderName, StringComparer.OrdinalIgnoreCase)) c.ProjectFolders.Add(d.FolderName); });
        };
        menu.Items.Add(add);
        menu.IsOpen = true;
    }

    // ------------------------------------------------------------ models
    class AppLine { public required FrameworkElement Root; public required TextBlock Info, State; public required CheckBox Switch; }
    class ModelCard
    {
        public required Border Root; public required TextBlock Info, State; public required CheckBox Switch; public required StackPanel Lines;
        public Dictionary<string, AppLine> Apps = [];
    }
    readonly Dictionary<string, ModelCard> _cards = [];
    List<OllamaHost.Installed> _installed = [];

    void TabChanged(object s, RoutedEventArgs e)
    {
        if (ModelsView is null) return;                         // still loading the window
        bool models = ModelsTab.IsChecked == true;
        Footer.Visibility = models ? Visibility.Collapsed : Visibility.Visible;
        ModelsView.Visibility = models ? Visibility.Visible : Visibility.Collapsed;
        AppsView.Visibility = models ? Visibility.Collapsed : Visibility.Visible;
        Refresh();
    }

    void RefreshModels(bool on, bool paused, List<AppEntry> apps)
    {
        if (ModelsTab.IsChecked != true) return;
        var blocked = _app.Store.BlockedModels();
        var names = _installed.Select(m => m.Name).Union(blocked).Union(apps.SelectMany(a => a.BlockedModels)).Union(_app.Store.UsedModels(7)).OrderBy(n => _installed.Exists(m => m.Name == n) ? 0 : 1).ThenBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        Note.Text = !on ? "Turn Latch on to see and block models." : names.Count == 0 ? "No models are installed."
            : "Turn a model off to block it for every app, or turn off single apps under it.";
        foreach (var gone in _cards.Keys.Except(names).ToList()) { ModelList.Children.Remove(_cards[gone].Root); _cards.Remove(gone); }
        for (int i = 0; i < names.Count; i++)
        {
            var name = names[i];
            if (!_cards.TryGetValue(name, out var c)) { _cards[name] = c = MakeCard(name); ModelList.Children.Insert(i, c.Root); }
            else if (ModelList.Children.IndexOf(c.Root) != i && !c.Root.IsKeyboardFocusWithin) { ModelList.Children.Remove(c.Root); ModelList.Children.Insert(Math.Min(i, ModelList.Children.Count), c.Root); }
            var inst = _installed.Find(m => m.Name == name);
            var loaded = _models.Find(m => Store.ModelName(m.Name) == name);
            bool off = blocked.Contains(name);
            c.Info.Text = (inst is null ? "Not installed" : inst.Gb < 0.01 ? "Runs in the cloud" : $"{inst.Gb:0.0} GB on disk" + (inst.Details.Length > 0 ? $"  ·  {inst.Details} parameters" : ""))
                + (loaded is null ? "" : $"  ·  Loaded, using {loaded.Gb:0.0} GB of GPU memory");
            c.State.Text = off ? "Blocked for all" : paused ? "Paused" : "Allowed";
            _filling = true; c.Switch.IsChecked = !off; _filling = false;

            foreach (var gone in c.Apps.Keys.Except(apps.Select(a => a.Key)).ToList()) { c.Lines.Children.Remove(c.Apps[gone].Root); c.Apps.Remove(gone); }
            int at = 0;                                         // the apps that use it come first
            foreach (var a in apps.OrderByDescending(a => _app.Store.Total(Store.ModelKey(a.Key, name), 7) is var t && t.Requests + t.Blocked > 0))
            {
                if (!c.Apps.TryGetValue(a.Key, out var l)) { c.Apps[a.Key] = l = MakeLine(name, a); c.Lines.Children.Add(l.Root); }
                var key = Store.ModelKey(a.Key, name);
                var u = _app.Store.Total(key, 1); var w = _app.Store.Total(key, 7);
                bool own = a.BlockedModels.Contains(name), working = _app.Gate.IsWorking(a.Key, name);
                if (c.Lines.Children.IndexOf(l.Root) != at && !l.Switch.IsKeyboardFocused) { c.Lines.Children.Remove(l.Root); c.Lines.Children.Insert(Math.Min(at, c.Lines.Children.Count), l.Root); }
                at++;
                // nothing to choose for a fully blocked model, so only its real users are worth showing
                l.Root.Visibility = off && w.Requests + w.Blocked == 0 ? Visibility.Collapsed : Visibility.Visible;
                l.Info.Text = w.Requests + w.Blocked == 0 ? "Hasn't used this model in the last 7 days"
                    : $"Today: {Plural(u.Requests, "request")}, {Time(u.Seconds)}" + (u.Blocked > 0 ? $", {u.Blocked:N0} refused" : "") + $"  ·  7 days: {w.Requests:N0}";
                l.State.Text = a.Access == Access.Block ? "App is blocked" : own ? "Blocked" : off ? "Model is blocked" : a.Access == Access.Ask ? "Will ask" : paused ? "Paused" : working ? "Using it now" : "Allowed";
                l.State.FontWeight = working ? FontWeights.SemiBold : FontWeights.Normal;
                l.Switch.IsEnabled = !off && a.Access != Access.Block;
                _filling = true; l.Switch.IsChecked = !own && !off && a.Access != Access.Block; _filling = false;
            }
        }
    }

    CheckBox MakeSwitch(string label, Action<bool> set)
    {
        var sw = new CheckBox { Style = (Style)FindResource("Switch"), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(sw, label);
        RoutedEventHandler flip = (_, _) => { if (_filling) return; set(sw.IsChecked == true); Refresh(); };
        sw.Checked += flip; sw.Unchecked += flip;
        return sw;
    }

    static (DockPanel, TextBlock info, TextBlock state) Line(string title, double size, CheckBox sw)
    {
        var name = new TextBlock { Text = title, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis };
        var info = new TextBlock { Margin = new(0, 2, 0, 0), FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis };
        info.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        var state = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new(12, 0, 10, 0) };
        var text = new StackPanel(); text.Children.Add(name); text.Children.Add(info);
        var dock = new DockPanel();
        DockPanel.SetDock(sw, Dock.Right); DockPanel.SetDock(state, Dock.Right);
        dock.Children.Add(sw); dock.Children.Add(state); dock.Children.Add(text);
        return (dock, info, state);
    }

    ModelCard MakeCard(string model)
    {
        var sw = MakeSwitch("Allow model " + model, async allow => await _app.BlockModel(model, !allow));
        var (head, info, state) = Line(model, 15, sw);
        ((TextBlock)((StackPanel)head.Children[2]).Children[0]).FontWeight = FontWeights.SemiBold;
        var lines = new StackPanel { Margin = new(16, 8, 0, 0) };
        var all = new StackPanel(); all.Children.Add(head); all.Children.Add(lines);
        var card = new Border { Child = all, Padding = new(16, 12, 12, 12), Margin = new(0, 0, 0, 8), CornerRadius = new(10), BorderThickness = new(1) };
        card.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        return new() { Root = card, Info = info, State = state, Switch = sw, Lines = lines };
    }

    AppLine MakeLine(string model, AppEntry a)
    {
        var sw = MakeSwitch($"Allow {model} for {a.Name}", allow => _app.Store.SetModelForApp(a.Key, model, !allow));
        var (root, info, state) = Line(a.Name, 14, sw);
        root.Margin = new(0, 8, 0, 0);
        return new() { Root = root, Info = info, State = state, Switch = sw };
    }

    static string Plural(int n, string s) => $"{n:N0} {s}{(n == 1 ? "" : "s")}";
    static string Time(double s) => s < 90 ? $"{s:0} s" : s < 5400 ? $"{s / 60:0} min" : $"{s / 3600:0.0} h";
    static string Ago(DateTime t) => (DateTime.Now - t) switch
    { { TotalSeconds: < 60 } => "just now", { TotalMinutes: < 60 } d => $"{d.TotalMinutes:0} min ago", { TotalHours: < 24 } d => $"{d.TotalHours:0} h ago", _ => t.ToString("d MMM") };

    Row MakeRow(AppEntry a)
    {
        var name = new TextBlock { FontSize = 15, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = a.Path };
        var info = new TextBlock { Margin = new(0, 3, 0, 0), FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis };
        info.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        var state = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new(12, 0, 10, 0) };
        var sw = new CheckBox { Style = (Style)FindResource("Switch"), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(sw, "Allow " + a.Name);
        // Checked/Unchecked rather than Click, so screen readers and other assistive tools work too
        RoutedEventHandler flip = (_, _) => { if (_filling) return; _app.Store.SetAccess(a.Key, sw.IsChecked == true ? Access.Allow : Access.Block); Refresh(); };
        sw.Checked += flip; sw.Unchecked += flip;

        var folder = new Button { Content = new TextBlock { Text = "\uE838", FontFamily = (FontFamily)FindResource("Glyphs"), FontSize = 15 }, Padding = new(9, 7, 9, 7), VerticalAlignment = VerticalAlignment.Center, Margin = new(12, 0, 0, 0) };
        ToolTipService.SetShowOnDisabled(folder, true);
        AutomationProperties.SetName(folder, "Show folder of " + a.Name);
        folder.Click += (_, _) => App.ShowFolder(_rows[a.Key].Location);

        var text = new StackPanel(); text.Children.Add(name); text.Children.Add(info);
        var dock = new DockPanel();
        DockPanel.SetDock(sw, Dock.Right); DockPanel.SetDock(state, Dock.Right); DockPanel.SetDock(folder, Dock.Right);
        state.MinWidth = 88; state.TextAlignment = TextAlignment.Right;
        dock.Children.Add(sw); dock.Children.Add(state); dock.Children.Add(folder);
        var bars = new StackPanel { Orientation = Orientation.Horizontal, Height = 28, VerticalAlignment = VerticalAlignment.Center, Margin = new(16, 0, 4, 0) };
        DockPanel.SetDock(bars, Dock.Right); dock.Children.Add(bars);
        var tile = Tile(a); DockPanel.SetDock(tile, Dock.Left); dock.Children.Add(tile);
        dock.Children.Add(text);
        var card = new Border { Child = dock, Padding = new(14, 12, 12, 12), Margin = new(0, 0, 0, 6), CornerRadius = new(10), BorderThickness = new(1) };
        card.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");

        MenuItem Item(string header, Action click) { var m = new MenuItem { Header = header }; m.Click += (_, _) => { click(); Refresh(); }; return m; }
        card.ContextMenu = new ContextMenu();
        card.ContextMenu.Items.Add(Item("Ask me next time", () => _app.Store.SetAccess(a.Key, Access.Ask)));
        card.ContextMenu.Items.Add(Item("Choose a picture…", () => ChoosePicture(a.Key)));
        if (a.Picture.Length > 0) card.ContextMenu.Items.Add(Item("Use the app's own picture", () => SetPicture(a.Key, "")));
        card.ContextMenu.Items.Add(Item("Forget this app", () => _app.Store.Change(c => c.Apps.RemoveAll(x => x.Key == a.Key))));
        return new() { Card = card, Name = name, Info = info, State = state, Switch = sw, Folder = folder, Bars = bars };
    }

    async void GateClicked(object s, RoutedEventArgs e)
    {
        if (_filling) return;
        var t = _app.Gate.Listening ? _app.TurnOff() : _app.TurnOn();
        Refresh(); await t; Refresh();
    }

    async void PauseClicked(object s, RoutedEventArgs e) { var t = _app.PauseAll(!_app.Store.Config.PausedAll); Refresh(); await t; Refresh(); }
    async void UnloadClicked(object s, RoutedEventArgs e) { await _app.Ollama.Unload(); Refresh(); }
    void NewAppsChanged(object s, SelectionChangedEventArgs e) { if (!_filling) _app.Store.Change(c => c.NewApps = (Access)NewApps.SelectedIndex); }
}
