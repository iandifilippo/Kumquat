using System.IO.Pipes;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace KumquatApp;

sealed class App : Application
{
    // One Kumquat per person signed in.
    static readonly string Name = "Kumquat-" + Environment.UserName + "-" + System.Diagnostics.Process.GetCurrentProcess().SessionId;
    // Loaded on first use: pack:// addresses only work once the Application exists.
    static BitmapFrame? icon;
    public static BitmapFrame Icon => icon ??= BitmapDecoder.Create(new Uri("pack://application:,,,/KumquatApp;component/kumquat.ico"), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames.MaxBy(f => f.PixelWidth)!;
    public static Tray? Tray { get; private set; }
    public static DragMonitor? Monitor { get; private set; }
    static readonly List<FolderWatcher> watchers = [];

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--uninstall"])
        {
            // Asks a running Kumquat to close, then takes back everything the settings can switch on.
            Send(["--quit"]);
            using var running = new Mutex(false, Name);
            try { running.WaitOne(15_000); } catch (AbandonedMutexException) { }
            (Integration.OpenAtLogin, Integration.ContextMenu) = (false, false);
            if (Settings.Current.MadeFoldersFast) Integration.FastFolders = false;
            return 0;
        }
        var files = args.SkipWhile(a => a != "--open").Skip(1).ToList();
        using var mutex = new Mutex(true, Name, out var first);
        if (!first) { Send(files); return 0; }

        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown, ThemeMode = ThemeMode.System };
        // Buttons and check marks in Kumquat's orange, dark enough for white text on it.
        string[] filled =
        [
            "AccentButtonBackground", "CheckBoxCheckBackgroundFillChecked", "CheckBoxCheckBackgroundStrokeChecked", "SliderTrackValueFill", "SliderThumbBackground",
            "ComboBoxItemPillFillBrush", "ComboBoxBorderBrushFocused", "ProgressBarForeground", "TextControlFocusedBorderBrush",
        ];
        var orange = Theme.ColorOf("#C2410C");
        foreach (var key in filled)
        {
            app.Resources[key] = new SolidColorBrush(orange);
            app.Resources[key + "PointerOver"] = new SolidColorBrush(orange) { Opacity = 0.9 };
            app.Resources[key + "Pressed"] = new SolidColorBrush(orange) { Opacity = 0.8 };
        }
        foreach (var key in new[] { "AccentButtonForeground", "CheckBoxCheckGlyphForeground" })
            foreach (var state in new[] { "", "PointerOver", "Pressed" }) app.Resources[key + state] = Brushes.White;
        Loc.Use(Settings.Current.Language);
        if (args is ["--screenshots", var folder, ..])
        {
            Directory.CreateDirectory(folder);
            try { Screenshots.Save(folder); return 0; }
            catch (Exception e) { File.WriteAllText(Path.Combine(folder, "error.txt"), e.ToString()); return 1; }
        }
        // A bug in one window shouldn't take the ring away; say what happened instead.
        app.DispatcherUnhandledException += (_, e) => { e.Handled = true; Toast.Info(L("Couldn't finish"), e.Exception.Message, failed: true); };
        app.Startup += (_, _) =>
        {
            Tray = new Tray();
            Monitor = new DragMonitor();
            _ = RingWindow.Instance; // Built ahead, so the first ring opens at once.
            RegisterHotkey();
            _ = Listen();
            RestartWatchers();
            _ = Updates.Loop();
            if (files.Count > 0) Gather(files);
            else if (!Settings.Current.Onboarded) new WelcomeWindow().Show();
        };
        app.Exit += (_, _) =>
        {
            Tray?.Dispose();
            foreach (var w in watchers) w.Dispose();
            Runner.StopAll();
            Task.WaitAll([.. watchers.Select(w => w.Finished)], 3000);
        };
        return app.Run();
    }

    static void Send(List<string> files)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", Name, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(files is ["--quit"] ? 1000 : 10_000);
            pipe.Write(JsonSerializer.SerializeToUtf8Bytes(files.Select(f => f == "--quit" ? f : Path.GetFullPath(f))));
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException) { }
    }

    static readonly List<string> waiting = [];
    static DispatcherTimer? gather;

    /// <summary>Explorer starts Kumquat once per selected file; they are gathered into one ring.</summary>
    static void Gather(List<string> more)
    {
        waiting.AddRange(more);
        if (gather == null)
        {
            gather = new() { Interval = TimeSpan.FromMilliseconds(350) };
            gather.Tick += (_, _) =>
            {
                gather.Stop();
                var files = waiting.Where(Path.Exists).Distinct().ToList();
                waiting.Clear();
                if (files.Count > 0) RingWindow.Instance.OpenForClick(files); else SettingsWindow.Open();
            };
        }
        gather.Stop();
        gather.Start();
    }

    static async Task Listen()
    {
        while (true)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(Name, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync();
                if (await JsonSerializer.DeserializeAsync<List<string>>(pipe) is { } files)
                {
                    if (files is ["--quit"]) { Current.Shutdown(); return; }
                    Gather(files);
                }
            }
            catch (Exception e) when (e is IOException or JsonException) { await Task.Delay(200); }
        }
    }

    static void RegisterHotkey()
    {
        var source = new HwndSource(new HwndSourceParameters("Kumquat hotkey") { ParentWindow = -3 });
        source.AddHook((nint window, int message, nint id, nint data, ref bool handled) =>
        {
            if (message == 0x0312) ConvertSelection();
            return 0;
        });
        Native.RegisterHotKey(source.Handle, 1, 0x4003, 'K'); // Ctrl+Alt+K, no repeat
    }

    public static void ConvertSelection()
    {
        var files = Native.ExplorerSelection();
        if (files.Count > 0) RingWindow.Instance.OpenForClick(files);
        else Toast.Info(L("Select some files in File Explorer first"), L("Then press %@ to open the ring.", "Ctrl+Alt+K"));
    }

    public static void RestartWatchers()
    {
        var before = watchers.ToList();
        watchers.Clear();
        foreach (var rule in Settings.Current.WatchRules.Where(r => r.Enabled))
        {
            // Unchanged ones go on, with whatever they are converting.
            if (before.Find(w => w.Rule == rule) is { } same) { before.Remove(same); watchers.Add(same); continue; }
            var old = before.Find(w => w.Rule.Folder == rule.Folder);
            old?.Dispose();
            watchers.Add(new FolderWatcher(rule, Settings.Current, text => Current.Dispatcher.BeginInvoke(() => Toast.Info(text)), old));
        }
        foreach (var w in before) w.Dispose();
    }
}

/// <summary>The icon next to the clock.</summary>
sealed class Tray : IDisposable
{
    readonly Forms.NotifyIcon icon = new() { Text = "Kumquat", Visible = true };

    public Tray()
    {
        using var stream = Application.GetResourceStream(new Uri("pack://application:,,,/KumquatApp;component/kumquat.ico")).Stream;
        icon.Icon = new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
        icon.DoubleClick += (_, _) => SettingsWindow.Open();
        Rebuild();
    }

    public void Rebuild()
    {
        var menu = new Forms.ContextMenuStrip();
        void Add(string text, Action click) => menu.Items.Add(text, null, (_, _) => click());
        var paused = App.Monitor?.Paused == true;
        if (paused) { menu.Items.Add(new Forms.ToolStripMenuItem(L("Kumquat is paused")) { Enabled = false }); menu.Items.Add(new Forms.ToolStripSeparator()); }
        Add(L("Convert a File…"), () =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Multiselect = true };
            if (dialog.ShowDialog() == true) RingWindow.Instance.OpenForClick(dialog.FileNames);
        });
        var recent = new Forms.ToolStripMenuItem(L("Recent"));
        recent.DropDownItems.Add(L("Nothing yet"));
        recent.DropDownOpening += (_, _) =>
        {
            recent.DropDownItems.Clear();
            foreach (var file in Runner.Recent) recent.DropDownItems.Add(Path.GetFileName(file).Replace("&", "&&"), null, (_, _) => Runner.Reveal(file));
            if (Runner.Recent.Count == 0) recent.DropDownItems.Add(new Forms.ToolStripMenuItem(L("Nothing yet")) { Enabled = false });
        };
        menu.Items.Add(recent);
        menu.Items.Add(new Forms.ToolStripSeparator());
        Add(L(paused ? "Resume" : "Pause"), () => { App.Monitor!.Paused = !paused; Rebuild(); });
        Add(L("Settings…"), () => SettingsWindow.Open());
        Add(L("Check for Updates…"), () => _ = Updates.Check(true));
        menu.Items.Add(new Forms.ToolStripSeparator());
        Add(L("Quit Kumquat"), () => Application.Current.Shutdown());
        icon.ContextMenuStrip?.Dispose();
        icon.ContextMenuStrip = menu;
    }

    public void Dispose() { icon.Visible = false; icon.Dispose(); }
}

/// <summary>Asks GitHub whether a newer release exists: Kumquat's only network request, and it can be turned off.</summary>
static class Updates
{
    public const string Repository = "https://github.com/iandifilippo/Kumquat";
    public static string Version => Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    public static async Task Loop()
    {
        await Task.Delay(TimeSpan.FromSeconds(15));
        while (true)
        {
            if (Settings.Current.CheckForUpdates) await Check(false);
            await Task.Delay(TimeSpan.FromHours(12));
        }
    }

    public static async Task Check(bool asked)
    {
        string? latest = null;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Kumquat");
            using var json = JsonDocument.Parse(await http.GetStringAsync("https://api.github.com/repos/iandifilippo/Kumquat/releases/latest"));
            // Only when that release has a Windows download.
            if (json.RootElement.GetProperty("assets").EnumerateArray().Any(a => a.GetProperty("name").GetString()!.EndsWith(".exe"))) latest = json.RootElement.GetProperty("tag_name").GetString()!.TrimStart('v');
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException) { if (asked) { Toast.Info(L("Couldn't finish"), e.Message, failed: true); return; } }
        if (latest != null && IsNewer(latest, Version)) Toast.Info(L("Kumquat %@ is available", latest), null, false, L("Open the Download Page"), () => Runner.Open(Repository + "/releases/latest"));
        else if (asked) Toast.Info(L("You're up to date"), L("Kumquat %@ is the latest version.", Version));
    }

    internal static bool IsNewer(string a, string b) => System.Version.TryParse(a, out var x) && System.Version.TryParse(b.Split('-')[0], out var y) && x > y;
}

/// <summary>Draws the app's windows to PNG files, for the documentation and for checking them in CI.</summary>
static class Screenshots
{
    public static void Save(string folder)
    {
        Directory.CreateDirectory(folder);
        void Draw(UIElement element, string name)
        {
            element.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
            element.Arrange(new(element.DesiredSize));
            element.UpdateLayout();
            Png(element.DesiredSize, name, element);
        }
        void Png(Size size, string name, params Visual[] layers)
        {
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(size.Width * 2), (int)Math.Ceiling(size.Height * 2), 192, 192, PixelFormats.Pbgra32);
            foreach (var layer in layers) bitmap.Render(layer);
            var png = new PngBitmapEncoder { Frames = { BitmapFrame.Create(bitmap) } };
            using var file = File.Create(Path.Combine(folder, name + ".png"));
            png.Save(file);
        }
        void Shot(Window window, string name)
        {
            (window.ShowActivated, window.WindowStartupLocation, window.Left, window.Top) = (false, WindowStartupLocation.Manual, 0, 0);
            window.Show();
            // Lets layout, styles and images settle.
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var root = (FrameworkElement)VisualTreeHelper.GetChild(window, 0);
            var back = new DrawingVisual();
            if (window is not Toast) using (var dc = back.RenderOpen()) dc.DrawRectangle(Theme.Solid(255, 243), null, new(root.RenderSize));
            Png(root.RenderSize, name, back, root);
            window.Close();
        }

        var s = Settings.Current;
        s.RingScheme = "light";
        foreach (var (name, file, page, hover) in new[] { ("ring-convert", "a.heic", 0, 1), ("ring-tools", "a.heic", 1, 3), ("ring-pdf", "a.pdf", 1, 5), ("ring-idle", "a.csv", 0, -2) })
        {
            var ring = new RingView();
            ring.Load([file]);
            (ring.Page, ring.Hovered) = (page, hover);
            Draw(ring, name);
        }
        s.RingScheme = "dark";
        var busy = new RingView();
        busy.Load(["a.heic", "b.heic", "c.heic"]);
        (busy.Progress, busy.Chosen) = (0.62, 0);
        Draw(busy, "ring-progress-dark");
        s.RingScheme = "light";

        Shot(Toast.Sample(), "toast");
        Shot(new WelcomeWindow(), "welcome");
        for (var i = 0; i < 8; i++) { var window = new SettingsWindow(); window.Select(i); Shot(window, $"settings-{i}"); }
        foreach (var language in new[] { "es", "de", "ru", "ja" })
        {
            Loc.Use(language);
            var ring = new RingView();
            ring.Load(["a.heic"]);
            ring.Page = 1;
            Draw(ring, "ring-tools-" + language);
        }
    }
}
