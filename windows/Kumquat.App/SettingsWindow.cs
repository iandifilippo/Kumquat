using Microsoft.Win32;

namespace KumquatApp;

sealed class SettingsWindow : Window
{
    static SettingsWindow? open;
    static Settings S => Settings.Current;
    readonly ListBox menu = new() { Width = 190, Margin = new(12), BorderThickness = new(0), Background = Brushes.Transparent };
    readonly ScrollViewer page = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new(20) };
    readonly (string Name, Func<UIElement> Make)[] pages;

    public static void Open(int index = 0)
    {
        open ??= new SettingsWindow();
        open.Closed += (_, _) => open = null;
        open.menu.SelectedIndex = index;
        open.Show();
        open.Activate();
    }

    internal SettingsWindow()
    {
        (Title, Width, Height, WindowStartupLocation, Icon) = ("Kumquat", 860, 640, WindowStartupLocation.CenterScreen, App.Icon);
        pages = [("General", General), ("Appearance", Appearance), ("Formats & Tools", FormatsAndTools), ("Saving", Saving), ("Quality", Quality), ("Automation", Automation), ("Engines", EnginesPage), ("About", About)];
        Fill();
        menu.SelectionChanged += (_, _) => { if (menu.SelectedIndex >= 0) { page.Content = pages[menu.SelectedIndex].Make(); page.ScrollToTop(); } };
        menu.SelectedIndex = 0;
        var dock = new DockPanel();
        DockPanel.SetDock(menu, Dock.Left);
        dock.Children.Add(menu);
        dock.Children.Add(page);
        Content = dock;
    }

    internal void Select(int index) => menu.SelectedIndex = index;
    void Fill()
    {
        // Segoe icons: settings, colour, grid, save, sliders, lightning, puzzle, info.
        const string icons = "\uE713\uE790\uF0E2\uE74E\uE9E9\uE945\uEA86\uE946";
        menu.ItemsSource = pages.Select((p, i) =>
        {
            var name = PageTitle(p.Name);
            var item = new ListBoxItem { Content = Ui.Row(12, new TextBlock { Text = icons[i].ToString(), FontFamily = Glyphs.Font, FontSize = 16, Foreground = Theme.Current.Brush, Width = 18 }, Ui.Text(name)), Style = MenuItem };
            System.Windows.Automation.AutomationProperties.SetName(item, name);
            return item;
        }).ToList();
    }
    void Reload() { var i = menu.SelectedIndex; Fill(); menu.SelectedIndex = i; page.Content = pages[i].Make(); }

    static readonly Style MenuItem = MakeMenuItem();
    static Style MakeMenuItem()
    {
        var back = new FrameworkElementFactory(typeof(Border), "back");
        back.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        back.SetValue(Border.PaddingProperty, new Thickness(12, 10, 12, 10));
        back.SetValue(Border.MarginProperty, new Thickness(0, 1, 0, 1));
        back.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        back.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        var template = new ControlTemplate(typeof(ListBoxItem)) { VisualTree = back };
        template.Triggers.Add(new Trigger { Property = UIElement.IsMouseOverProperty, Value = true, Setters = { new Setter(Border.BackgroundProperty, Theme.Solid(20, 128), "back") } });
        template.Triggers.Add(new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true, Setters = { new Setter(Border.BackgroundProperty, Theme.Solid(45, 128), "back") } });
        return new Style(typeof(ListBoxItem)) { Setters = { new Setter(Control.TemplateProperty, template) } };
    }

    // Listed here so scripts/check-translations.py sees every name.
    static string PageTitle(string name) => name switch
    {
        "General" => L("General"), "Appearance" => L("Appearance"), "Formats & Tools" => L("Formats & Tools"), "Saving" => L("Saving"),
        "Quality" => L("Quality"), "Automation" => L("Automation"), "Engines" => L("Engines"), _ => L("About"),
    };

    static UIElement Intro(string text) => new Border { Child = Dim(text), Margin = new Thickness(0, 0, 0, 14) };
    static UIElement Section(string? title, params UIElement[] rows)
    {
        var card = new Border { CornerRadius = new(8), Padding = new(16), BorderThickness = new(1), BorderBrush = Theme.Solid(40, 128), Background = Theme.Solid(Native.SystemIsDark ? (byte)14 : (byte)170, 255), Child = Ui.Stack(12, rows), Margin = new(0, 6, 0, 16) };
        return title == null ? card : Ui.Stack(0, Ui.Text(title, 14, bold: true), card);
    }

    static UIElement Toggle(string text, bool value, Action<bool> set) => Ui.Toggle(text, value, v => { set(v); S.Save(); });
    static UIElement Dim(string text) => Ui.Text(text, 12.5, dim: true);

    UIElement General() => Ui.Stack(0,
        Section(L("Gesture"),
            Ui.Labeled(L("Trigger key"), Ui.Choice([("Shift", "Shift"), ("Ctrl", "Ctrl"), ("Alt", "Alt")], S.Trigger, v => { S.Trigger = v; S.Save(); Reload(); })),
            Dim(L("Start dragging any file, then press %@. Drop it on a slice.", S.Trigger))),
        Section(L("Language"),
            Ui.Choice([("system", L("System language")), .. Loc.Languages], S.Language, v => { S.Language = v; S.Save(); Loc.Use(v); App.Tray?.Rebuild(); if (Integration.ContextMenu) Integration.ContextMenu = true; Reload(); })),
        Section(L("System"),
            Ui.Toggle(L("Open at login"), Integration.OpenAtLogin, v => Integration.OpenAtLogin = v),
            Ui.Toggle(L("Show “Convert with Kumquat” in the right-click menu"), Integration.ContextMenu, v => Integration.ContextMenu = v),
            Toggle(L("Play a sound when done"), S.Sounds, v => S.Sounds = v)),
        Section(L("File Explorer"),
            Ui.Toggle(L("Open large folders faster"), Integration.FastFolders, v => Integration.FastFolders = v),
            Dim(L("Stops File Explorer from scanning every folder to guess whether it holds music, pictures or documents. It applies to folders you open from now on, and turning it off undoes it."))),
        Ui.Row(8, Ui.Button(L("Show Welcome Screen"), () => new WelcomeWindow().Show())));

    UIElement Appearance()
    {
        var preview = new RingView { ShowsHint = false, HorizontalAlignment = HorizontalAlignment.Center };
        preview.Load([@"C:\sample.heic"]);
        preview.Hovered = 1;
        void Changed() { S.Save(); preview.InvalidateMeasure(); preview.InvalidateVisual(); }
        return Ui.Stack(0, preview,
            Section(L("Theme"), Ui.Choice(Theme.All.Select(t => (t.Id, t.Id switch { "sunset" => L("Sunset"), "lemon" => L("Lemon"), "mint" => L("Mint"), "ocean" => L("Ocean"), "grape" => L("Grape"), "rose" => L("Rosé"), "graphite" => L("Graphite"), _ => "Kumquat" })).ToList(), S.RingTheme, v => { S.RingTheme = v; Changed(); }),
                Ui.Labeled(L("Light or dark"), Ui.Choice([("system", L("Match system")), ("light", L("Light")), ("dark", L("Dark"))], S.RingScheme, v => { S.RingScheme = v; Changed(); }))),
            Section(L("Ring"),
                Ui.Labeled(L("Labels"), Ui.Choice([("both", L("Icon and text")), ("text", L("Text only")), ("icon", L("Icon only"))], S.Labels, v => { S.Labels = v; Changed(); })),
                Ui.Slider(L("Size"), 220, 440, 10, S.RingSize, v => $"{v:0}", v => { S.RingSize = v; Changed(); })));
    }

    UIElement FormatsAndTools()
    {
        var stack = Ui.Stack(0, Intro(L("Choose what appears on the ring for each kind of file. Fewer slices make bigger targets.")));
        foreach (var kind in Enum.GetValues<FileKind>().Where(k => k is not (FileKind.Other or FileKind.Folder)))
        {
            var (convert, tools) = Catalog.All(kind);
            var wrap = new WrapPanel();
            foreach (var action in convert.Concat(tools))
            {
                var id = $"{kind}/{action.Id}";
                var box = Ui.Toggle(action.Title, !S.Hidden.Contains(id), on => { if (on) S.Hidden.Remove(id); else S.Hidden.Add(id); S.Save(); });
                box.Width = 146;
                box.Margin = new(0, 0, 4, 4);
                if (action.Explanation.Length > 0) box.ToolTip = action.Explanation;
                wrap.Children.Add(box);
            }
            stack.Children.Add(Section(FileKinds.Title(kind), wrap));
        }
        return stack;
    }

    UIElement Saving()
    {
        var where = S.OutputFolder.Length == 0 ? "next" : Path.IsPathRooted(S.OutputFolder) ? "folder" : "sub";
        var rows = new List<UIElement>
        {
            Ui.Choice([("next", L("Next to the original")), ("sub", L("In a subfolder")), ("folder", L("In a folder I choose"))], where, v =>
            {
                if (v == "folder")
                {
                    var dialog = new OpenFolderDialog();
                    if (dialog.ShowDialog(this) == true) S.OutputFolder = dialog.FolderName;
                }
                else S.OutputFolder = v == "sub" ? "Kumquat" : "";
                S.Save();
                Dispatcher.BeginInvoke(Reload);
            }),
        };
        if (where == "folder") rows.Add(Dim(S.OutputFolder));
        if (where == "sub")
        {
            var name = new TextBox { Text = S.OutputFolder, Width = 260, HorizontalAlignment = HorizontalAlignment.Left };
            name.LostFocus += (_, _) =>
            {
                var clean = string.Concat(name.Text.Trim().Trim('.').Split(Path.GetInvalidFileNameChars()));
                name.Text = S.OutputFolder = clean.Length == 0 ? "Kumquat" : clean;
                S.Save();
            };
            rows.Add(Ui.Labeled(L("Subfolder name"), name));
        }
        rows.Add(Dim(L("Originals are never changed. If a name is taken, Kumquat adds a number.")));
        return Ui.Stack(0, Section(L("Save results"), [.. rows]),
            Section(L("After converting"),
                Toggle(L("Reveal the result in File Explorer"), S.Reveal, v => S.Reveal = v),
                Toggle(L("Move the original to the Recycle Bin"), S.RecycleOriginals, v => S.RecycleOriginals = v)));
    }

    UIElement Quality()
    {
        static string Percent(double v) => $"{v:0}%";
        UIElement Slide(string label, double min, double max, double step, double value, Func<double, string> show, Action<double> set) => Ui.Slider(label, min, max, step, value, show, v => { set(v); S.Save(); });
        return Ui.Stack(0,
            Section(L("Images"),
                Slide(L("Conversion quality"), 10, 100, 5, S.ImageQuality, Percent, v => S.ImageQuality = (int)v),
                Toggle(L("Keep metadata (camera, date, location)"), S.KeepMetadata, v => S.KeepMetadata = v)),
            Section(L("Compress"),
                Slide(L("Quality"), 10, 95, 5, S.CompressQuality, Percent, v => S.CompressQuality = (int)v),
                Ui.Labeled(L("Shrink to at most"), Ui.Choice([(0, L("Original size")), (3840, "3840 px"), (2560, "2560 px"), (1920, "1920 px"), (1280, "1280 px")], S.CompressMaxDimension, v => { S.CompressMaxDimension = v; S.Save(); }))),
            Section(L("Fit Size"),
                Ui.Labeled(L("Largest file"), Ui.Choice(new[] { 0.5, 1, 2, 5, 8, 10, 16, 20, 25, 50, 100 }.Select(m => (m, m < 1 ? "500 KB" : $"{m:0} MB")).ToList(), S.TargetMegabytes, v => { S.TargetMegabytes = v; S.Save(); })),
                Dim(L("Fit Size lowers quality just enough to get under this. Handy for e-mail and chat limits."))),
            Section("PDF",
                Slide(L("Page images resolution"), 72, 400, 4, S.PdfDpi, v => $"{v:0} dpi", v => S.PdfDpi = (int)v),
                Toggle(L("Combine several images into one PDF"), S.CombineImagesIntoPdf, v => S.CombineImagesIntoPdf = v),
                Ui.Labeled(L("Compress PDF"), Ui.Choice([(false, L("Balanced: text stays selectable")), (true, L("Strongest: pages become images"))], S.StrongPdfCompression, v => { S.StrongPdfCompression = v; S.Save(); }, 340)),
                Toggle(L("Use LibreOffice for Word → PDF when installed"), S.PreferLibreOffice, v => S.PreferLibreOffice = v)),
            Section("GIF",
                Slide(L("Frame rate"), 5, 30, 1, S.GifFps, v => $"{v:0} fps", v => S.GifFps = (int)v),
                Slide(L("Width"), 240, 1280, 40, S.GifMaxWidth, v => $"{v:0} px", v => S.GifMaxWidth = (int)v),
                Slide(L("Longest clip"), 3, 60, 1, S.GifMaxSeconds, v => $"{v:0} s", v => S.GifMaxSeconds = v)));
    }

    UIElement Automation()
    {
        var rows = new List<UIElement>();
        if (S.WatchRules.Count == 0) rows.Add(Dim(L("No folders yet. Add one and every file that lands in it is converted automatically.")));
        foreach (var rule in S.WatchRules)
        {
            void Replace(WatchRule next) { S.WatchRules[S.WatchRules.IndexOf(rule)] = next; S.Save(); App.RestartWatchers(); Reload(); }
            // Everything a watched file could become, once each.
            var actions = Enum.GetValues<FileKind>().Where(k => k is not (FileKind.Other or FileKind.Folder)).Select(Catalog.All).SelectMany(a => a.Convert.Concat(a.Tools)).Where(a => !a.NeedsEditor && a.Tool != ToolId.merge).DistinctBy(a => a.Title)
                .Select(a => (a.Id, a.Format != null ? L("Convert to %@", a.Title) : a.Title)).ToList();
            var remove = Ui.Button(Glyphs.Cross, () => { S.WatchRules.Remove(rule); S.Save(); App.RestartWatchers(); Reload(); });
            (remove.FontFamily, remove.MinWidth, remove.ToolTip) = (Glyphs.Font, 0, L("Clear"));
            rows.Add(Ui.Stack(6, Ui.Toggle(rule.Folder, rule.Enabled, v => Replace(rule with { Enabled = v })),
                Ui.Row(10, Ui.Choice(actions, rule.Action, v => Dispatcher.BeginInvoke(() => Replace(rule with { Action = v })), 230), Ui.Toggle(L("Move originals to “Originals”"), rule.MoveOriginals, v => Replace(rule with { MoveOriginals = v })), remove)));
        }
        rows.Add(Ui.Row(0, Ui.Button(L("Add Folder…"), () =>
        {
            var dialog = new OpenFolderDialog();
            if (dialog.ShowDialog(this) != true) return;
            S.WatchRules.Add(new(dialog.FolderName, "convert.jpg"));
            S.Save();
            App.RestartWatchers();
            Reload();
        })));
        return Ui.Stack(0,
            Section(L("Shortcuts"), Ui.Text(L("Shortcut for Explorer selection: %@", "Ctrl+Alt+K")), Dim(L("Select files in File Explorer, press the shortcut, and the ring opens."))),
            Section(L("Watch folders"), [.. rows]),
            Section(L("Command line"), new TextBox { Text = "kumquat help", IsReadOnly = true, FontFamily = new("Consolas"), Width = 260, HorizontalAlignment = HorizontalAlignment.Left }));
    }

    UIElement EnginesPage()
    {
        var e = Engines.Refresh();
        UIElement Row(string name, string? path, string what, string install)
        {
            var command = new TextBox { Text = install, IsReadOnly = true, FontFamily = new("Consolas"), FontSize = 12.5 };
            return Section(name, Ui.Text(path != null ? $"✓ {L("Installed")}  {path}" : L("Not installed"), 13), Dim(what), path != null ? Ui.Row(0) : Ui.Row(8, command, Ui.Button(L("Copy"), () => Clipboard.SetDataObject(install, true))));
        }
        return Ui.Stack(0, Intro(L("Kumquat converts most files on its own. These free tools add more formats. Kumquat never downloads them; install them and they're picked up automatically.")),
            Row("FFmpeg", e.FFmpeg, L("WebM, MKV, AVI, FLV and other video; MP3, OGG, OPUS; frames and GIFs from any video"), "winget install Gyan.FFmpeg"),
            Row("LibreOffice", e.SOffice, L("Excel, PowerPoint and OpenDocument to PDF; Word to PDF with exact layout"), "winget install TheDocumentFoundation.LibreOffice"),
            Row("Ghostscript", e.Ghostscript, L("Much better PDF compression that keeps text selectable"), "winget install ArtifexSoftware.GhostScript"),
            Ui.Row(0, Ui.Button(L("Look Again"), Reload)));
    }

    UIElement About() => Ui.Stack(12,
        new Image { Source = App.Icon, Width = 72, Height = 72, HorizontalAlignment = HorizontalAlignment.Left },
        Ui.Text("Kumquat", 24, bold: true), Ui.Text(L("Version %@", Updates.Version), dim: true),
        Section(L("Updates"), Toggle(L("Check for updates automatically"), S.CheckForUpdates, v => S.CheckForUpdates = v), Ui.Row(0, Ui.Button(L("Check Now"), () => _ = Updates.Check(true)))),
        Dim(L("Free and open source under the MIT license. Files never leave your PC: no accounts, no uploads, no tracking. The only network request is this update check, which asks GitHub for the latest version.")),
        Ui.Row(8, Ui.Button("GitHub", () => Runner.Open(Updates.Repository)), Ui.Button(L("Report a problem"), () => Runner.Open(Updates.Repository + "/issues"))));
}

sealed class WelcomeWindow : Window
{
    public WelcomeWindow()
    {
        (Title, Width, Height, ResizeMode, WindowStartupLocation, Icon) = ("Kumquat", 600, 700, ResizeMode.NoResize, WindowStartupLocation.CenterScreen, App.Icon);
        SizeToContent = SizeToContent.Height;
        var s = Settings.Current;
        var ring = new RingView { ShowsHint = false, LayoutTransform = new ScaleTransform(230 / s.RingSize, 230 / s.RingSize), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        ring.Load([@"C:\sample.heic"]);
        ring.Hovered = 1;
        var sky = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 1), GradientStops = { new(Theme.ColorOf("#FFC371"), 0), new(Theme.ColorOf("#FF5F6D"), 0.5), new(Theme.ColorOf("#A18CD1"), 1) } };
        UIElement Step(string glyph, string text, bool key = false)
        {
            var mark = new TextBlock { Text = glyph, FontFamily = key ? new("Segoe UI") : Glyphs.Font, FontSize = key ? 17 : 24, FontWeight = key ? FontWeights.Bold : FontWeights.Normal, Foreground = Theme.Current.Brush, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var words = Ui.Text(text, 12.5);
            words.TextAlignment = TextAlignment.Center;
            return new Border { Width = 165, Child = Ui.Stack(8, new Border { Width = 56, Height = 56, CornerRadius = new(12), Background = Theme.Solid(25, 128), Child = mark }, words) };
        }
        var title = Ui.Text(L("Welcome to Kumquat"), 26, bold: true);
        var steps = Ui.Row(10, Step("\uE7C9", L("Grab a file and move it a little. Keep holding.")), Step(s.Trigger, L("Tap %@. The ring appears right away.", s.Trigger), key: true), Step("\uE8FB", L("Drop it on a format or tool")));
        foreach (FrameworkElement step in steps.Children) step.VerticalAlignment = VerticalAlignment.Top;
        var note = Ui.Text(L("Tap %@ again while dragging to switch between Convert and Tools. Kumquat lives in your system tray.", s.Trigger), 12.5, dim: true);
        note.TextAlignment = TextAlignment.Center;
        var options = Ui.Row(18, Ui.Choice([("system", L("System language")), .. Loc.Languages], s.Language, v => { s.Language = v; s.Save(); Loc.Use(v); App.Tray?.Rebuild(); new WelcomeWindow().Show(); Close(); }, 190),
            Ui.Toggle(L("Open at login"), Integration.OpenAtLogin, v => Integration.OpenAtLogin = v));
        var start = Ui.Button(L("Get Started"), Close, accent: true);
        start.MinWidth = 220;
        var body = Ui.Stack(14, title, Ui.Text(L("Convert and edit files without opening a single app."), dim: true), steps, note, options, start);
        foreach (FrameworkElement e in body.Children) e.HorizontalAlignment = HorizontalAlignment.Center;
        body.Margin = new(24, 18, 24, 18);
        Content = Ui.Stack(0, new Border { Height = 270, Background = sky, Child = ring, ClipToBounds = true }, body);
        Closed += (_, _) => { s.Onboarded = true; s.Save(); };
    }
}
