using System.Diagnostics;
using System.Windows.Threading;
using Microsoft.VisualBasic.FileIO;

namespace KumquatApp;

/// <summary>Runs a ring action: opens an editor first if the tool needs one, then reports in a notification.</summary>
static class Runner
{
    public static readonly List<string> Recent = [];

    public static void Start(KQAction action, IReadOnlyList<string> files, Action<double>? progress = null, Action<bool>? finished = null)
    {
        if (action.NeedsEditor) Editors.Open(action.Tool!.Value, files, p => _ = Run(action, files, p, null, null));
        else _ = Run(action, files, null, progress, finished);
    }

    static async Task Run(KQAction action, IReadOnlyList<string> files, ToolParameters? parameters, Action<double>? progress, Action<bool>? finished)
    {
        var settings = Settings.Current;
        using var cancel = new CancellationTokenSource();
        var toast = Toast.Progress(action.Format is { } f ? L("Converting to %@", f.Label()) : L("%@ in progress", action.Title), cancel.Cancel);
        var ui = Dispatcher.CurrentDispatcher;
        try
        {
            var outcome = await new Engine(settings.Options, settings.Planner()).Run(action, files, parameters, (done, total) => ui.BeginInvoke(() =>
            {
                toast.Update(done, total);
                if (total > 1) progress?.Invoke((double)done / total);
            }), cancel.Token);
            finished?.Invoke(true);
            Finish(outcome, action, files);
        }
        catch (KumquatException e) when (e.Problem is Problem.Cancelled or Problem.AlreadyFits or Problem.NotSmaller)
        {
            finished?.Invoke(false);
            if (e.Problem == Problem.Cancelled) Toast.Info(e.Message);
            else Toast.Info(L(e.Problem == Problem.AlreadyFits ? "Already small enough" : "Already optimized"), e.Message);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            finished?.Invoke(false);
            Toast.Info(L("Couldn't finish"), e.Message, failed: true);
        }
    }

    static void Finish(ActionOutcome outcome, KQAction action, IReadOnlyList<string> files)
    {
        var settings = Settings.Current;
        if (settings.Sounds) System.Media.SystemSounds.Asterisk.Play();
        if (settings.Reveal && outcome.Outputs.Count > 0) Reveal(outcome.Outputs[0]);
        var recycled = false;
        if (settings.RecycleOriginals && action.Format != null)
        {
            // Never the original of a file that couldn't be converted.
            foreach (var file in files.Except(outcome.Failures.Select(f => f.File))) recycled |= Recycle(file);
        }
        Recent.InsertRange(0, outcome.Outputs.Take(10));
        if (Recent.Count > 10) Recent.RemoveRange(10, Recent.Count - 10);

        var change = Bytes(outcome.OutputBytes);
        var detail = action.Tool switch
        {
            ToolId.extractText or ToolId.extractPDFText => CopyText(outcome),
            ToolId.compress or ToolId.compressPDF or ToolId.compressVideo or ToolId.fitSize or ToolId.fitVideo => Join(outcome.Detail, Change(outcome.InputBytes, outcome.OutputBytes)),
            ToolId.split => L("%d pages", outcome.Outputs.Count),
            ToolId.pages => Join(L("%d pages", outcome.Detail ?? "0"), change),
            ToolId.frames => L("%@ frames", outcome.Detail ?? "0"),
            ToolId.zip => Join(L("%d items", files.Count), Change(outcome.InputBytes, outcome.OutputBytes)),
            ToolId.extract => L("%d items", Directory.GetFileSystemEntries(outcome.Outputs[0]).Length),
            ToolId.merge => Join(L("%d files combined", files.Count), change),
            ToolId.protect => L("Password protected"),
            ToolId.stripMetadata => L("Location and camera data removed"),
            _ => Join(outcome.Detail, action.Format != null ? Change(outcome.InputBytes, outcome.OutputBytes) : change),
        };
        if (outcome.Failures is [var first, ..]) detail = Join(L("%d couldn't be converted", outcome.Failures.Count), first.Error.Message);
        Toast.Success(outcome.Outputs, detail, canUndo: !recycled);
    }

    static string Join(params string?[] parts) => string.Join(" · ", parts.Where(p => !string.IsNullOrEmpty(p)));

    /// <summary>Recognized text is most useful on the clipboard.</summary>
    static string CopyText(ActionOutcome outcome)
    {
        var text = string.Join("\n\n", outcome.Outputs.Select(File.ReadAllText));
        // Another program may be holding the clipboard for a moment.
        try { Clipboard.SetDataObject(text, true); }
        catch (System.Runtime.InteropServices.COMException) { return Bytes(outcome.OutputBytes); }
        return L("%d words · copied to the clipboard", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length);
    }

    public static bool Recycle(string path)
    {
        try
        {
            if (Directory.Exists(path)) FileSystem.DeleteDirectory(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            else FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException) { return false; }
    }

    public static void Reveal(string path) => Process.Start("explorer.exe", $"/select,\"{path}\"");

    public static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception e) { Toast.Info(L("Couldn't finish"), e.Message, failed: true); }
    }
}

/// <summary>Kumquat's own notification in the corner: progress, result, and what to do with it.</summary>
sealed class Toast : Window
{
    static Toast? current;
    readonly TextBlock title = Ui.Text("", 14, bold: true), detail = Ui.Text("", 12.5, dim: true);
    readonly StackPanel buttons = Ui.Row(8);
    readonly ProgressBar bar = new() { Height = 4, Margin = new(0, 8, 0, 0), Visibility = Visibility.Collapsed };
    readonly DispatcherTimer timer = new();

    Toast(string text, string? more, string glyph, Brush color)
    {
        (WindowStyle, AllowsTransparency, Background, ShowInTaskbar, ShowActivated, Topmost, SizeToContent, Width, Title) =
            (WindowStyle.None, true, Brushes.Transparent, false, false, true, SizeToContent.Height, 380, "Kumquat");
        title.Text = text;
        Detail(more);
        detail.MaxHeight = 70;
        detail.TextTrimming = TextTrimming.CharacterEllipsis;
        buttons.Margin = new(0, 10, 0, 0);
        buttons.Visibility = Visibility.Collapsed;
        var dark = Native.SystemIsDark;
        var icon = new TextBlock { Text = glyph, FontFamily = Glyphs.Font, FontSize = 20, Foreground = color, Margin = new(0, 2, 12, 0) };
        var close = new TextBlock { Text = Glyphs.Cross, FontFamily = Glyphs.Font, FontSize = 11, Opacity = 0.5, Padding = new(6), VerticalAlignment = VerticalAlignment.Top, Background = Brushes.Transparent };
        close.MouseLeftButtonUp += (_, _) => Close();
        DockPanel.SetDock(icon, Dock.Left);
        DockPanel.SetDock(close, Dock.Right);
        var dock = new DockPanel();
        dock.Children.Add(icon);
        dock.Children.Add(close);
        dock.Children.Add(Ui.Stack(2, title, detail, bar, buttons));
        Foreground = dark ? Brushes.White : Brushes.Black;
        Content = new Border
        {
            Margin = new(16), Padding = new(16, 12, 10, 14), CornerRadius = new(10), Child = dock,
            Background = Theme.Solid(255, dark ? (byte)43 : (byte)251), BorderBrush = Theme.Solid(50, 128), BorderThickness = new(1),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Opacity = 0.25 },
        };
        Native.MakeOverlay(this);
        timer.Tick += (_, _) => { if (!IsMouseOver) Close(); };
        Closed += (_, _) => { timer.Stop(); if (current == this) current = null; };
        SizeChanged += (_, _) => PlaceInCorner();
    }

    void Detail(string? text)
    {
        detail.Text = text ?? "";
        detail.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    void PlaceInCorner()
    {
        Left = SystemParameters.WorkArea.Right - ActualWidth;
        Top = SystemParameters.WorkArea.Bottom - ActualHeight;
    }

    Toast Present(double seconds)
    {
        current?.Close();
        current = this;
        PlaceInCorner();
        Show();
        if (seconds > 0) { timer.Interval = TimeSpan.FromSeconds(seconds); timer.Start(); }
        return this;
    }

    Toast With(string text, Action click)
    {
        buttons.Visibility = Visibility.Visible;
        var button = Ui.Button(text, click);
        button.MinWidth = 0;
        button.Padding = new(10, 4, 10, 4);
        button.FontSize = 12.5;
        if (buttons.Children.Count > 0) button.Margin = new(8, 0, 0, 0);
        buttons.Children.Add(button);
        return this;
    }

    public static Toast Progress(string text, Action cancel)
    {
        var toast = new Toast(text, null, "\uE895", Theme.Current.Brush);
        toast.bar.Visibility = Visibility.Visible;
        toast.bar.IsIndeterminate = true;
        return toast.With(L("Cancel"), cancel).Present(0);
    }

    public void Update(int done, int total)
    {
        if (total < 2) return;
        bar.IsIndeterminate = false;
        (bar.Maximum, bar.Value) = (total, done);
        Detail(L("%d of %d saved", done, total));
    }

    public static void Info(string text, string? more = null, bool failed = false, string? button = null, Action? click = null)
    {
        var toast = new Toast(text, more, failed ? "\uE7BA" : "\uE946", failed ? Brushes.IndianRed : Theme.Current.Brush);
        if (button != null) toast.With(button, () => { toast.Close(); click!(); });
        toast.Present(failed || button != null ? 9 : 5);
    }

    public static void Success(IReadOnlyList<string> outputs, string more, bool canUndo)
    {
        var toast = new Toast(outputs.Count == 1 ? Path.GetFileName(outputs[0]) : L("%d files saved", outputs.Count), more, "\uE73E", Theme.Current.Brush);
        toast.With(L("Show in Explorer"), () => { Runner.Reveal(outputs[0]); toast.Close(); });
        if (outputs.Count == 1) toast.With(L("Open"), () => { Runner.Open(outputs[0]); toast.Close(); });
        // With the original in the Recycle Bin, undoing would leave nothing on screen.
        if (canUndo) toast.With(L("Undo"), () => { foreach (var file in outputs) Runner.Recycle(file); toast.Close(); });
        toast.Present(7);
    }

    /// <summary>For the documentation pictures.</summary>
    internal static Toast Sample() => new Toast("Holiday Compressed.jpg", Change(4_800_000, 910_000), "\uE73E", Theme.Current.Brush).With(L("Show in Explorer"), () => { }).With(L("Open"), () => { }).With(L("Undo"), () => { });
}
