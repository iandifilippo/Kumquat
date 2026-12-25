using System.Globalization;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace KumquatApp;

/// <summary>Ring measurements, shared by drawing and hit testing. Same proportions as on the Mac.</summary>
readonly record struct RingGeometry(double Diameter)
{
    public double Hub => Diameter * 0.19;
    public double Inner => Hub + Diameter * 0.025;
    public double Outer => Diameter / 2 - Diameter * 0.03;
    public const int HubHit = -1, Outside = -2;

    /// <summary>The slice under a point relative to the center (0 = 12 o'clock, clockwise), the hub, or outside.</summary>
    public int Hit(Vector p, int count)
    {
        if (p.Length < Hub) return HubHit;
        if (p.Length > Diameter / 2 + 24 || count == 0) return Outside;
        var step = 2 * Math.PI / count;
        var angle = Math.Atan2(p.X, -p.Y);
        if (angle < 0) angle += 2 * Math.PI;
        return (int)((angle + step / 2) / step) % count;
    }
}

/// <summary>Draws the ring.</summary>
sealed class RingView : FrameworkElement
{
    public List<KQAction>[] Pages = [[], []];
    public IReadOnlyList<string> Files = [];
    public int Page, Hovered = RingGeometry.Outside;
    /// <summary>Null when idle, 0…1 when known, below 0 while unknown.</summary>
    public double? Progress;
    public bool? Finished;
    public int Chosen = -1;
    /// <summary>Drawn almost invisible while checking whether files are being dragged.</summary>
    public bool Probing;
    public bool ShowsHint = true;
    ImageSource? icon;

    public List<KQAction> Items => Pages[Page];
    public RingGeometry Geometry => new(Settings.Current.RingSize);
    public double Side => Settings.Current.RingSize * 1.34;

    public void Load(IReadOnlyList<string> files)
    {
        var s = Settings.Current;
        var kind = FileKinds.Of(files[0]);
        Files = files;
        var tools = Catalog.Tools(files).Where(a => s.IsShown(kind, a)).Take(12).ToList();
        Pages = [Catalog.Convert(files).Where(a => s.IsShown(kind, a)).Take(12).ToList(), tools];
        // A ring with no tools at all is never useful.
        if (tools.Count == 0) tools.AddRange(Catalog.Tools(files).TakeLast(1));
        Page = Pages[0].Count == 0 ? 1 : 0;
        (Hovered, Chosen, Progress, Finished, Probing) = (RingGeometry.Outside, -1, null, null, false);
        icon = IconOf(files[0]);
        InvalidateVisual();
    }

    static ImageSource? IconOf(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var ico = System.Drawing.Icon.ExtractAssociatedIcon(path);
            return ico == null ? null : System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(ico.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    public bool TogglePage()
    {
        if (Pages.Any(p => p.Count == 0)) return false;
        Page = 1 - Page;
        Hovered = RingGeometry.Outside;
        InvalidateVisual();
        return true;
    }

    protected override Size MeasureOverride(Size available) => new(Side, Side);

    protected override void OnRender(DrawingContext dc)
    {
        var g = Geometry;
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        if (Probing) { dc.DrawEllipse(Theme.Solid(1, 128), null, center, 40, 40); return; }
        var k = g.Diameter / 300;
        var dark = Theme.RingIsDark;
        var theme = Theme.Current;
        var text = dark ? Theme.Solid(235, 255) : Theme.Solid(205, 0);

        // Soft shadow, then the disc.
        for (var i = 8; i > 0; i--) dc.DrawEllipse(Theme.Solid(7, 0), null, center + new Vector(0, 3 * k), g.Diameter / 2 + i * 2 * k, g.Diameter / 2 + i * 2 * k);
        dc.DrawEllipse(Theme.Solid(240, dark ? (byte)38 : (byte)236), new Pen(Theme.Solid(dark ? (byte)40 : (byte)170, 255), 1), center, g.Diameter / 2, g.Diameter / 2);

        var labels = Settings.Current.Labels;
        for (var i = 0; i < Items.Count; i++)
        {
            var hot = i == Hovered || i == Chosen;
            var step = 2 * Math.PI / Items.Count;
            var mid = i * step;
            var at = center + new Vector(Math.Sin(mid), -Math.Cos(mid)) * ((g.Inner + g.Outer) / 2);
            var fill = hot ? theme.Brush : (Brush)Theme.Solid(255, dark ? (byte)56 : (byte)255);
            // While an action runs, everything but the chosen slice steps back.
            dc.PushOpacity(Progress != null && !hot ? 0.35 : 1);
            if (hot) dc.PushTransform(new ScaleTransform(1.035, 1.035, center.X, center.Y));
            var corner = 7 * k;
            // The outline in the same color, with round joins, gives the slice soft corners.
            dc.DrawGeometry(fill, new Pen(fill, corner * 2) { LineJoin = PenLineJoin.Round }, Sector(center, mid - step / 2, mid + step / 2, g.Inner + corner, g.Outer - corner, 5 * k + corner * 2));
            var ink = hot ? Brushes.White : text;
            var room = Math.Min(62 * k, step >= Math.PI ? 62 * k : 2 * Math.Sin(step / 2) * (g.Inner + g.Outer) / 2 - 8 * k);
            if (labels != "text") Draw(dc, Glyphs.For(Items[i]), Glyphs.Font, (labels == "icon" ? 21 : 15) * k, ink, at + new Vector(0, labels == "icon" ? 0 : -8 * k), 100, false);
            if (labels != "icon") DrawLabel(dc, Items[i].Title.ToUpper(CultureInfo.CurrentCulture), 10.5 * k, ink, at + new Vector(0, labels == "text" ? 0 : 8 * k), room);
            if (hot) dc.Pop();
            dc.Pop();
        }

        // The hub.
        dc.DrawEllipse(Theme.Solid(235, dark ? (byte)26 : (byte)255), new Pen(theme.Brush, 2 * k), center, g.Hub, g.Hub);
        if (Progress is { } progress)
        {
            var radius = g.Hub - 8 * k;
            dc.DrawEllipse(null, new Pen(Theme.Solid(40, 128), 5 * k), center, radius, radius);
            if (Finished is { } ok)
            {
                var color = ok ? theme.Brush : (Brush)Brushes.IndianRed;
                dc.DrawEllipse(null, new Pen(color, 5 * k), center, radius, radius);
                Draw(dc, ok ? Glyphs.Check : Glyphs.Cross, Glyphs.Font, 26 * k, color, center, 100, false);
            }
            else
            {
                // Unknown length: an arc that keeps turning.
                var start = progress < 0 ? Environment.TickCount64 % 900 / 900.0 * 2 * Math.PI : 0;
                var sweep = 2 * Math.PI * (progress < 0 ? 0.28 : Math.Clamp(progress, 0.04, 0.999));
                var arc = new StreamGeometry();
                using (var c = arc.Open())
                {
                    c.BeginFigure(center + new Vector(Math.Sin(start), -Math.Cos(start)) * radius, false, false);
                    c.ArcTo(center + new Vector(Math.Sin(start + sweep), -Math.Cos(start + sweep)) * radius, new(radius, radius), 0, sweep > Math.PI, SweepDirection.Clockwise, true, false);
                }
                dc.DrawGeometry(null, new Pen(theme.Brush, 5 * k) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, arc);
                Draw(dc, progress < 0 && Chosen >= 0 && Chosen < Items.Count ? Items[Chosen].Title : $"{Math.Max(0, progress) * 100:0}%", Face, 13 * k, theme.Brush, center, radius * 1.6, true);
            }
        }
        else if (Hovered >= 0 && Hovered < Items.Count)
        {
            Draw(dc, Glyphs.For(Items[Hovered]), Glyphs.Font, 20 * k, theme.Brush, center + new Vector(0, -11 * k), 100, false);
            Draw(dc, Items[Hovered].Title, Face, 12 * k, text, center + new Vector(0, 13 * k), g.Hub * 1.6, true);
        }
        else
        {
            var box = new Rect(center.X - 16 * k, center.Y - 27 * k, 32 * k, 32 * k);
            if (icon != null) dc.DrawImage(icon, box); else Draw(dc, "\uE8A5", Glyphs.Font, 28 * k, text, center + new Vector(0, -11 * k), 100, false);
            if (Files.Count > 1)
            {
                dc.DrawRoundedRectangle(theme.Brush, null, new(center.X + 8 * k, center.Y - 31 * k, 21 * k, 13 * k), 6.5 * k, 6.5 * k);
                Draw(dc, Files.Count > 999 ? "999+" : $"{Files.Count}", Face, 9 * k, Brushes.White, center + new Vector(18.5 * k, -24.5 * k), 19 * k, true);
            }
            Draw(dc, L(Page == 0 ? "Convert" : "Tools").ToUpper(CultureInfo.CurrentCulture), Face, 10 * k, theme.Brush, center + new Vector(0, 18 * k), g.Hub * 1.7, true);
        }

        // Which page is showing and the key that switches it.
        if (!ShowsHint || Progress != null || Pages.Any(p => p.Count == 0)) return;
        var y = center.Y + g.Diameter / 2 + 17 * k;
        var parts = new[] { (Settings.Current.Trigger, 0.55, true), (L("Convert"), Page == 0 ? 1 : 0.55, false), (L("Tools"), Page == 1 ? 1 : 0.55, false) }
            .Select(p => (Text: Format(p.Item1, Face, 10.5 * k, p.Item2 == 1 ? theme.Brush : text, true), Opacity: p.Item2, IsKey: p.Item3)).ToList();
        var width = parts.Sum(p => p.Text.Width) + 14 * k * parts.Count + 8 * k;
        dc.DrawRoundedRectangle(Theme.Solid(235, dark ? (byte)31 : (byte)255), new Pen(Theme.Solid(30, 128), 1), new(center.X - width / 2, y - 12 * k, width, 24 * k), 12 * k, 12 * k);
        var x = center.X - width / 2 + 11 * k;
        foreach (var part in parts)
        {
            dc.PushOpacity(part.Opacity);
            if (part.IsKey) dc.DrawRoundedRectangle(null, new Pen(text, 1), new(x - 4 * k, y - 8 * k, part.Text.Width + 8 * k, 16 * k), 4 * k, 4 * k);
            dc.DrawText(part.Text, new(x, y - part.Text.Height / 2));
            dc.Pop();
            x += part.Text.Width + 14 * k;
        }
    }

    static readonly FontFamily Face = new("Segoe UI Variable Text, Segoe UI");

    FormattedText Format(string text, FontFamily font, double size, Brush brush, bool bold) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface(font, FontStyles.Normal, bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal), size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    /// <summary>Two words that would get too small on one line go on two.</summary>
    void DrawLabel(DrawingContext dc, string text, double size, Brush brush, Point at, double room)
    {
        var space = text.IndexOf(' ');
        if (space < 0 || Format(text, Face, size, brush, true).Width * 0.85 <= room) { Draw(dc, text, Face, size, brush, at, room, true); return; }
        // Break where the longer line is shortest.
        for (var next = text.IndexOf(' ', space + 1); next > 0; next = text.IndexOf(' ', next + 1))
            if (Math.Max(next, text.Length - next) < Math.Max(space, text.Length - space)) space = next;
        size *= 0.88;
        Draw(dc, text[..space], Face, size, brush, at + new Vector(0, -size * 0.15), room, true);
        Draw(dc, text[(space + 1)..], Face, size, brush, at + new Vector(0, size * 0.95), room, true);
    }

    /// <summary>Centered on a point, shrunk down to half when the text is too wide.</summary>
    void Draw(DrawingContext dc, string text, FontFamily font, double size, Brush brush, Point at, double maxWidth, bool bold)
    {
        var t = Format(text, font, size, brush, bold);
        if (t.Width > maxWidth) t.SetFontSize(size * Math.Max(0.5, 0.97 * maxWidth / t.Width));
        if (t.Width > maxWidth) { t.MaxTextWidth = Math.Max(1, maxWidth); t.MaxLineCount = 1; t.Trimming = TextTrimming.CharacterEllipsis; }
        dc.DrawText(t, new(at.X - Math.Min(t.Width, maxWidth) / 2, at.Y - t.Height / 2));
    }

    /// <summary>A slice whose sides keep the same distance to their neighbors from the inside out.</summary>
    static StreamGeometry Sector(Point c, double start, double end, double inner, double outer, double gap)
    {
        Point At(double angle, double r) => c + new Vector(Math.Sin(angle), -Math.Cos(angle)) * r;
        double gi = gap / 2 / inner, go = gap / 2 / outer;
        // With many slices the inner edge would vanish; it becomes a point instead.
        if (end - start < 2 * gi) gi = (end - start) / 2 - 0.001;
        // A lone slice is a full circle, which one arc can't draw.
        if (end - start > 6.28) { gi = 0.02; go = 0.02; }
        var shape = new StreamGeometry();
        using var g = shape.Open();
        g.BeginFigure(At(start + go, outer), true, true);
        g.ArcTo(At(end - go, outer), new(outer, outer), 0, end - start - 2 * go > Math.PI, SweepDirection.Clockwise, true, true);
        g.LineTo(At(end - gi, inner), true, true);
        g.ArcTo(At(start + gi, inner), new(inner, inner), 0, end - start - 2 * gi > Math.PI, SweepDirection.Counterclockwise, true, true);
        return shape;
    }
}

/// <summary>The window under the cursor: takes the drop while dragging, or clicks when opened from elsewhere.</summary>
sealed class RingWindow : Window
{
    public static RingWindow Instance { get; } = new();
    readonly RingView view = new();
    readonly DispatcherTimer spin = new() { Interval = TimeSpan.FromMilliseconds(30) };
    readonly ScaleTransform zoom = new(1, 1);
    bool clickMode;
    int generation;

    public bool IsOpen => IsVisible && !view.Probing;
    public bool IsBusy => view.Progress != null;

    RingWindow()
    {
        (WindowStyle, AllowsTransparency, Background, ShowInTaskbar, ShowActivated, Topmost, AllowDrop, ResizeMode, Title) =
            (WindowStyle.None, true, Brushes.Transparent, false, false, true, true, ResizeMode.NoResize, "Kumquat ring");
        view.RenderTransform = zoom;
        view.RenderTransformOrigin = new(0.5, 0.5);
        Content = view;
        Native.MakeOverlay(this);
        spin.Tick += (_, _) => view.InvalidateVisual();
        DragEnter += OnDrag;
        DragOver += OnDrag;
        DragLeave += (_, _) => Hover(RingGeometry.Outside);
        Drop += OnDrop;
        MouseMove += (_, e) => { if (clickMode) Hover(HitTest(e.GetPosition(view))); };
        MouseLeave += (_, _) => Hover(RingGeometry.Outside);
        MouseLeftButtonDown += (_, e) =>
        {
            if (!clickMode || IsBusy) return;
            var hit = HitTest(e.GetPosition(view));
            if (hit == RingGeometry.HubHit) view.TogglePage();
            else if (hit == RingGeometry.Outside) Close(0);
            else Choose(hit, view.Files);
        };
        MouseRightButtonDown += (_, _) => { if (clickMode) view.TogglePage(); };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close(0);
            else if (e.Key is Key.Tab or Key.Space) view.TogglePage();
        };
        Deactivated += (_, _) => { if (clickMode && !IsBusy) Close(0); };
    }

    int HitTest(Point p) => view.Geometry.Hit(p - new Point(view.ActualWidth / 2, view.ActualHeight / 2), view.Items.Count);

    void Hover(int hit)
    {
        if (IsBusy || hit == view.Hovered) return;
        view.Hovered = hit;
        view.InvalidateVisual();
    }

    void PlaceAt(Native.POINT p)
    {
        var (work, scale) = Native.Monitor(p);
        var side = view.Side * scale;
        // Near an edge the disc moves inside; its shadow may stick out.
        var spill = (view.Side - view.Geometry.Diameter) / 2 * scale - 8;
        Native.Place(this, Math.Clamp(p.X - side / 2, work.Left - spill, Math.Max(work.Left - spill, work.Right + spill - side)),
            Math.Clamp(p.Y - side / 2, work.Top - spill, Math.Max(work.Top - spill, work.Bottom + spill - side)), side, side);
    }

    /// <summary>
    /// Windows doesn't say whether files are being dragged, so an all but invisible window goes under the
    /// cursor: if the drag carries files it is told so, and the ring opens. Otherwise it goes away again.
    /// </summary>
    public async void Probe()
    {
        if (IsVisible) return;
        var mine = ++generation;
        clickMode = false;
        view.Probing = true;
        view.BeginAnimation(OpacityProperty, null);
        view.Opacity = 1;
        view.InvalidateVisual();
        view.InvalidateMeasure();
        Native.GetCursorPos(out var p);
        Show();
        PlaceAt(p);
        for (var i = 0; i < 5 && view.Probing; i++)
        {
            Native.NudgeMouse();
            await Task.Delay(60);
        }
        if (view.Probing && mine == generation) { view.Probing = false; Hide(); }
    }

    public void OpenForClick(IReadOnlyList<string> files)
    {
        if (IsBusy || files.Count == 0) return;
        // Explorer sends a selection file by file; late ones join those the ring already shows.
        if (IsOpen && clickMode)
        {
            if (LoadFiles([.. view.Files.Union(files, StringComparer.OrdinalIgnoreCase)])) view.InvalidateVisual();
            return;
        }
        clickMode = true;
        generation++;
        if (!LoadFiles(files)) return;
        Native.GetCursorPos(out var p);
        view.InvalidateMeasure();
        Show();
        PlaceAt(p);
        Animate(true);
        Activate();
        Focus();
    }

    bool LoadFiles(IReadOnlyList<string> files)
    {
        view.Load(files);
        if (view.Pages.Any(p => p.Count > 0)) return true;
        Toast.Info(L("Nothing to do with this file"), Path.GetFileName(files[0]));
        Hide();
        return false;
    }

    void Animate(bool open)
    {
        var time = TimeSpan.FromMilliseconds(open ? 160 : 130);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        view.BeginAnimation(OpacityProperty, new DoubleAnimation(open ? 0 : 1, open ? 1 : 0, time));
        var grow = new DoubleAnimation(open ? 0.86 : 1, open ? 1 : 0.9, time) { EasingFunction = ease };
        zoom.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        zoom.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
    }

    public async void Close(int delay)
    {
        var mine = ++generation;
        await Task.Delay(delay);
        if (mine != generation) return;
        Animate(false);
        await Task.Delay(140);
        if (mine != generation) return;
        spin.Stop();
        view.Progress = null;
        clickMode = false;
        Hide();
    }

    public void TogglePage() { if (IsOpen && !IsBusy) view.TogglePage(); }

    void OnDrag(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (IsBusy || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (view.Probing)
        {
            generation++;
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files || !LoadFiles(files)) return;
            Animate(true);
        }
        // "Copy" tells the source to leave its files where they are.
        e.Effects = e.AllowedEffects.HasFlag(DragDropEffects.Copy) ? DragDropEffects.Copy : e.AllowedEffects & DragDropEffects.Link;
        Hover(HitTest(e.GetPosition(view)));
    }

    void OnDrop(object sender, DragEventArgs e)
    {
        OnDrag(sender, e);
        var hit = HitTest(e.GetPosition(view));
        if (IsBusy) return;
        if (hit < 0 || e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files) { Close(0); return; }
        // The app being dragged from waits until this returns, so the work starts afterwards.
        Dispatcher.BeginInvoke(() => Choose(hit, files));
    }

    void Choose(int index, IReadOnlyList<string> files)
    {
        if (index < 0 || index >= view.Items.Count || IsBusy) return;
        var action = view.Items[index];
        var mine = ++generation;
        view.Chosen = index;
        if (action.NeedsEditor) { Close(100); Runner.Start(action, files); return; }
        view.Progress = -1;
        spin.Start();
        view.InvalidateVisual();
        // Long work goes on in the notification, so the ring doesn't cover the screen.
        var longWork = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        longWork.Tick += (_, _) => { longWork.Stop(); if (mine == generation) Close(0); };
        longWork.Start();
        // By the time these are called the ring may have closed, or show other files.
        Runner.Start(action, files, p => { if (mine == generation) view.Progress = p; }, ok =>
        {
            longWork.Stop();
            if (mine != generation) return;
            view.Finished = ok;
            view.InvalidateVisual();
            Close(ok ? 700 : 1000);
        });
    }
}

/// <summary>Watches for "the trigger key was pressed while the mouse button is held".</summary>
sealed class DragMonitor
{
    readonly DispatcherTimer timer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(40) };
    bool wasDown, keyWasDown, moved;
    Native.POINT start;
    public bool Paused { get; set; }

    public DragMonitor() { timer.Tick += (_, _) => Tick(); timer.Start(); }

    void Tick()
    {
        var down = Native.DragButtonDown;
        if (down != wasDown)
        {
            wasDown = down;
            // Only look often while the button is held.
            timer.Interval = TimeSpan.FromMilliseconds(down ? 12 : 40);
            if (down) { Native.GetCursorPos(out start); moved = false; keyWasDown = Native.KeyDown(Settings.Current.Trigger); }
            else if (RingWindow.Instance.IsOpen && !RingWindow.Instance.IsBusy) _ = CloseUnlessDropped();
        }
        if (!down || Paused) return;
        Native.GetCursorPos(out var p);
        moved |= Math.Abs(p.X - start.X) > 4 || Math.Abs(p.Y - start.Y) > 4;
        var key = Native.KeyDown(Settings.Current.Trigger);
        if (key && !keyWasDown && moved)
        {
            if (RingWindow.Instance.IsOpen) RingWindow.Instance.TogglePage(); else RingWindow.Instance.Probe();
        }
        keyWasDown = key;
    }

    /// <summary>The button went up. If it was over the ring, the drop arrives a moment later.</summary>
    static async Task CloseUnlessDropped()
    {
        var ring = RingWindow.Instance;
        await Task.Delay(150);
        if (ring.IsOpen && !ring.IsBusy && !Native.DragButtonDown && !ring.IsActive) ring.Close(0);
    }
}
