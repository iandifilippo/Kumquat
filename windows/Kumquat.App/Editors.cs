using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Path = System.IO.Path;
using System.Windows.Threading;

namespace KumquatApp;

/// <summary>Small windows that ask for what a tool needs: an area, a size, a style, a password, pages or a text.</summary>
static class Editors
{
    public static void Open(ToolId tool, IReadOnlyList<string> files, Action<ToolParameters> done)
    {
        try
        {
            Window window = tool switch
            {
                ToolId.crop => Crop(files, done),
                ToolId.addBackground => Background(files, done),
                ToolId.resize => Resize(files, done),
                ToolId.watermark => Ask(L("Watermark"), L("Your text across every page"), Settings.Current.WatermarkText, L("Apply"), text =>
                {
                    Settings.Current.WatermarkText = text;
                    Settings.Current.Save();
                    done(new ToolParameters.Watermark(text));
                }),
                ToolId.pages => Ask(L("Pick Pages"), L("Pages to keep, in the order you want them. This PDF has %d.", Pdfs.PageCount(files[0])), "1-", L("Save"), text => done(new ToolParameters.Pages(text)),
                    text => KumquatCore.PageRange.Parse(text, Pdfs.PageCount(files[0])) != null),
                _ => Password(tool, done),
            };
            window.Show();
            window.Activate();
        }
        catch (Exception e) when (e is KumquatException or IOException or UnauthorizedAccessException) { Toast.Info(L("Couldn't finish"), e.Message, failed: true); }
    }

    static Window Make(string title, UIElement content, string apply, Func<bool> done, double width = 420)
    {
        var window = new Window { Title = title, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterScreen, MinWidth = width, Icon = App.Icon };
        var ok = Ui.Button(apply, () => { if (done()) window.Close(); }, accent: true);
        var cancel = Ui.Button(L("Cancel"), window.Close);
        cancel.IsCancel = true;
        var buttons = Ui.Row(8, cancel, ok);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var stack = Ui.Stack(18, content, buttons);
        stack.Margin = new(24);
        window.Content = stack;
        return window;
    }

    static Window Ask(string title, string explanation, string value, string apply, Action<string> done, Func<string, bool>? valid = null)
    {
        var box = new TextBox { Text = value, FontSize = 15 };
        var text = Ui.Text(explanation, dim: true);
        text.MaxWidth = 380;
        var window = Make(title, Ui.Stack(10, text, box), apply, () =>
        {
            var answer = box.Text.Trim();
            if (answer.Length == 0 || valid?.Invoke(answer) == false) { box.BorderBrush = Brushes.IndianRed; box.Focus(); return false; }
            done(answer);
            return true;
        });
        window.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return window;
    }

    static Window Password(ToolId tool, Action<ToolParameters> done)
    {
        var protect = tool == ToolId.protect;
        PasswordBox first = new() { FontSize = 15 }, second = new() { FontSize = 15 };
        var text = Ui.Text(L(protect ? "A protected copy is saved. The original stays as it is." : "Type the PDF's password. A copy without it is saved."), dim: true);
        text.MaxWidth = 380;
        var stack = Ui.Stack(10, text, Ui.Labeled(L("Password"), first));
        if (protect) stack.Children.Add(Ui.Labeled(L("Confirm password"), second));
        var window = Make(L(protect ? "Protect PDF" : "Unlock PDF"), stack, L(protect ? "Protect" : "Unlock"), () =>
        {
            if (first.Password.Length == 0) { first.Focus(); return false; }
            if (protect && first.Password != second.Password) { second.BorderBrush = Brushes.IndianRed; second.Clear(); second.Focus(); return false; }
            done(new ToolParameters.Password(first.Password));
            return true;
        });
        window.Loaded += (_, _) => first.Focus();
        return window;
    }

    static Window Resize(IReadOnlyList<string> files, Action<ToolParameters> done)
    {
        int w, h;
        using (var image = Images.Load(files[0])) (w, h) = ((int)image.Width, (int)image.Height);
        double scale = 0.5;
        TextBox width = new() { Width = 90, FontSize = 15 }, height = new() { Width = 90, FontSize = 15 };
        var typed = false;
        void Fill() { (width.Text, height.Text) = ($"{Math.Max(1, Math.Round(w * scale))}", $"{Math.Max(1, Math.Round(h * scale))}"); typed = false; }
        // Typing one side keeps the proportions.
        width.TextChanged += (_, _) => { if (width.IsKeyboardFocused && int.TryParse(width.Text, out var n) && n > 0) { height.Text = $"{Math.Max(1, (int)Math.Round((double)n * h / w))}"; scale = (double)n / w; typed = true; } };
        height.TextChanged += (_, _) => { if (height.IsKeyboardFocused && int.TryParse(height.Text, out var n) && n > 0) { width.Text = $"{Math.Max(1, (int)Math.Round((double)n * w / h))}"; scale = (double)n / h; typed = true; } };
        var presets = Ui.Row(8, new[] { 0.25, 0.5, 0.75, 2 }.Select(p => { var b = Ui.Button($"{p * 100:0}%", () => { scale = p; Fill(); }); b.MinWidth = 64; return (UIElement)b; }).ToArray());
        Fill();
        var note = files.Count > 1 ? L("%d images", files.Count) : $"{System.IO.Path.GetFileName(files[0])} · {w}×{h}";
        return Make(L("Resize"), Ui.Stack(14, Ui.Text(note, dim: true), presets, Ui.Row(8, width, Ui.Text("×"), height)), L("Apply"), () =>
        {
            if (!int.TryParse(width.Text, out var tw) || !int.TryParse(height.Text, out var th) || tw is < 1 or > 30000 || th is < 1 or > 30000) return false;
            // Several pictures keep their own proportions.
            done(files.Count > 1 || !typed ? new ToolParameters.Scale(scale) : new ToolParameters.Resize(tw, th));
            return true;
        });
    }

    static BitmapSource Preview(ImageMagick.MagickImage image, uint side)
    {
        using var small = new ImageMagick.MagickImage(image);
        if (Math.Max(small.Width, small.Height) > side) small.Resize(new ImageMagick.MagickGeometry(side, side));
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = new MemoryStream(small.ToByteArray(ImageMagick.MagickFormat.Png));
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    static Window Crop(IReadOnlyList<string> files, Action<ToolParameters> done)
    {
        using var image = Images.Load(files[0]);
        int w = (int)image.Width, h = (int)image.Height;
        var fit = Math.Min(1, Math.Min(760.0 / w, 480.0 / h));
        // Tiny pictures are shown bigger, so they can be cropped with the mouse.
        if (Math.Max(w, h) * fit < 300) fit = 300.0 / Math.Max(w, h);
        double vw = w * fit, vh = h * fit;
        var area = new Rect(vw * 0.1, vh * 0.1, vw * 0.8, vh * 0.8);
        double ratio = 0;
        var canvas = new Canvas { Width = vw, Height = vh, ClipToBounds = true, Background = Brushes.Transparent, Cursor = Cursors.Cross };
        canvas.Children.Add(new Image { Source = Preview(image, 1600), Width = vw, Height = vh, Stretch = Stretch.Fill });
        var shade = new System.Windows.Shapes.Path { Fill = Theme.Solid(130, 0), IsHitTestVisible = false };
        var frame = new Rectangle { Stroke = Brushes.White, StrokeThickness = 2, IsHitTestVisible = false };
        canvas.Children.Add(shade);
        canvas.Children.Add(frame);
        var size = Ui.Text("", 13, dim: true);

        void Show()
        {
            shade.Data = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(new(0, 0, vw, vh)), new RectangleGeometry(area));
            Canvas.SetLeft(frame, area.X); Canvas.SetTop(frame, area.Y);
            (frame.Width, frame.Height) = (area.Width, area.Height);
            var c = Pixels();
            size.Text = $"{c.Width}×{c.Height}";
        }
        ToolParameters.Crop Pixels()
        {
            int x = Math.Clamp((int)Math.Round(area.X / fit), 0, w - 1), y = Math.Clamp((int)Math.Round(area.Y / fit), 0, h - 1);
            return new(x, y, Math.Clamp((int)Math.Round(area.Width / fit), 1, w - x), Math.Clamp((int)Math.Round(area.Height / fit), 1, h - y));
        }
        // The largest area of that shape around the middle of the current one.
        void Shape()
        {
            if (ratio <= 0) return;
            var middle = new Point(area.X + area.Width / 2, area.Y + area.Height / 2);
            double nw = Math.Min(vw, vh * ratio) * 0.9, nh = nw / ratio;
            area = new(Math.Clamp(middle.X - nw / 2, 0, vw - nw), Math.Clamp(middle.Y - nh / 2, 0, vh - nh), nw, nh);
        }

        Point from = default;
        Rect before = default;
        var mode = 0; // 1 move, 2 draw from an anchor corner, 3 stretch one side
        int sideX = 0, sideY = 0;
        canvas.MouseLeftButtonDown += (_, e) =>
        {
            from = e.GetPosition(canvas);
            before = area;
            bool Near(double a, double b) => Math.Abs(a - b) < 12;
            var near = from.X > area.Left - 12 && from.X < area.Right + 12 && from.Y > area.Top - 12 && from.Y < area.Bottom + 12;
            sideX = !near ? 0 : Near(from.X, area.Left) ? -1 : Near(from.X, area.Right) ? 1 : 0;
            sideY = !near ? 0 : Near(from.Y, area.Top) ? -1 : Near(from.Y, area.Bottom) ? 1 : 0;
            if (sideX != 0 && sideY != 0) { from = new(sideX < 0 ? area.Right : area.Left, sideY < 0 ? area.Bottom : area.Top); mode = 2; }
            else if (sideX != 0 || sideY != 0) mode = ratio > 0 ? 1 : 3;
            else mode = area.Contains(from) ? 1 : 2;
            canvas.CaptureMouse();
        };
        canvas.MouseMove += (_, e) =>
        {
            if (mode == 0) return;
            var p = e.GetPosition(canvas);
            p = new(Math.Clamp(p.X, 0, vw), Math.Clamp(p.Y, 0, vh));
            if (mode == 1) area = new(Math.Clamp(before.X + p.X - from.X, 0, vw - before.Width), Math.Clamp(before.Y + p.Y - from.Y, 0, vh - before.Height), before.Width, before.Height);
            else if (mode == 3)
                area = new(new Point(sideX < 0 ? p.X : before.Left, sideY < 0 ? p.Y : before.Top), new Point(sideX > 0 ? p.X : before.Right, sideY > 0 ? p.Y : before.Bottom));
            else
            {
                double dx = p.X - from.X, dy = p.Y - from.Y;
                if (ratio > 0)
                {
                    var rw = Math.Min(Math.Max(Math.Abs(dx), Math.Abs(dy) * ratio), Math.Min(dx < 0 ? from.X : vw - from.X, (dy < 0 ? from.Y : vh - from.Y) * ratio));
                    (dx, dy) = (dx < 0 ? -rw : rw, (dy < 0 ? -rw : rw) / ratio);
                }
                if (Math.Abs(dx) > 3 && Math.Abs(dy) > 3) area = new(from, from + new Vector(dx, dy));
            }
            Show();
        };
        canvas.MouseLeftButtonUp += (_, _) => { mode = 0; canvas.ReleaseMouseCapture(); };

        var ratios = new (double, string)[] { (0, L("Free")), (1, "1:1"), (4 / 3.0, "4:3"), (3 / 2.0, "3:2"), (16 / 9.0, "16:9"), (9 / 16.0, "9:16"), (4 / 5.0, "4:5") };
        var bar = Ui.Row(12, Ui.Text(L("Aspect ratio"), dim: true), Ui.Choice(ratios, 0, r => { ratio = r; Shape(); Show(); }, 120), size);
        var help = Ui.Text(L("Drag the corners or edges, drag inside to move, or drag on the photo to draw a new area."), 12.5, dim: true);
        help.MaxWidth = Math.Max(380, vw);
        Show();
        return Make(L("Crop Image"), Ui.Stack(12, bar, canvas, help), L("Crop"), () => { done(Pixels()); return true; });
    }

    static Window Background(IReadOnlyList<string> files, Action<ToolParameters> done)
    {
        var style = Settings.Current.Background;
        // A small copy keeps the preview quick.
        var small = Images.Load(files[0]);
        if (Math.Max(small.Width, small.Height) > 560) small.Resize(new ImageMagick.MagickGeometry(560, 560));
        var picture = new Image { Width = 480, Height = 330 };
        var wait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        void Render()
        {
            using var made = BackgroundRenderer.Render(small, style);
            picture.Source = Preview(made, 960);
        }
        wait.Tick += (_, _) => { wait.Stop(); Render(); };
        void Change(BackgroundStyle next) { style = next; wait.Stop(); wait.Start(); }

        var swatches = new WrapPanel { Width = 480 };
        foreach (var colors in BackgroundStyle.Presets)
        {
            Brush fill = colors.Length switch { 0 => Theme.Solid(60, 128), 1 => new SolidColorBrush(Theme.ColorOf(colors[0])), _ => new LinearGradientBrush(Theme.ColorOf(colors[0]), Theme.ColorOf(colors[1]), 45) };
            var swatch = new Border { Width = 40, Height = 30, CornerRadius = new(6), Margin = new(0, 0, 8, 8), Background = fill, BorderBrush = Theme.Solid(80, 128), BorderThickness = new(1), Cursor = Cursors.Hand, ToolTip = colors.Length == 0 ? L("None") : string.Join(" → ", colors) };
            swatch.MouseLeftButtonUp += (_, _) => Change(style with { Colors = colors });
            swatches.Children.Add(swatch);
        }
        static string Percent(double v) => $"{v * 100:0}%";
        var controls = Ui.Stack(10, picture, swatches,
            Ui.Slider(L("Padding"), 0, 0.4, 0.01, style.Padding, Percent, v => Change(style with { Padding = v })),
            Ui.Slider(L("Corners"), 0, 0.2, 0.005, style.Corners, Percent, v => Change(style with { Corners = v })),
            Ui.Slider(L("Shadow"), 0, 0.15, 0.005, style.Shadow, Percent, v => Change(style with { Shadow = v })),
            Ui.Labeled(L("Ratio"), Ui.Choice(new (double, string)[] { (0, L("Auto")), (1, "1:1"), (4 / 3.0, "4:3"), (16 / 9.0, "16:9"), (9 / 16.0, "9:16"), (4 / 5.0, "4:5") }, style.Ratio, v => Change(style with { Ratio = v }), 140)));
        Render();
        var window = Make(L("Add Background"), controls, L("Save with Background"), () =>
        {
            Settings.Current.Background = style;
            Settings.Current.Save();
            done(new ToolParameters.Background(style));
            return true;
        });
        window.Closed += (_, _) => { wait.Stop(); small.Dispose(); };
        return window;
    }
}
