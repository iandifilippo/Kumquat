using System.Globalization;
using System.Windows.Media.Effects;

namespace KumquatApp;

/// <summary>The ring's colors: the same themes as on the Mac.</summary>
sealed record Theme(string Id, string Name, string First, string Second)
{
    public static readonly Theme[] All =
    [
        new("kumquat", "Kumquat", "#FFA62B", "#FF5E1A"), new("sunset", "Sunset", "#FF7E5F", "#E8467C"), new("lemon", "Lemon", "#FFD23F", "#F59E0B"),
        new("mint", "Mint", "#4ADE80", "#0EA5A4"), new("ocean", "Ocean", "#38BDF8", "#4F46E5"), new("grape", "Grape", "#C084FC", "#7C3AED"),
        new("rose", "Rosé", "#FB7185", "#DB2777"), new("graphite", "Graphite", "#9CA3AF", "#374151"),
    ];
    public static Theme Current => All.FirstOrDefault(t => t.Id == Settings.Current.RingTheme) ?? All[0];

    public LinearGradientBrush Brush { get; } = Frozen(new LinearGradientBrush(ColorOf(First), ColorOf(Second), 45));

    public static bool RingIsDark => Settings.Current.RingScheme switch { "dark" => true, "light" => false, _ => Native.SystemIsDark };
    public static Color ColorOf(string hex) => (Color)ColorConverter.ConvertFromString(hex);
    public static SolidColorBrush Solid(byte a, byte grey) => Frozen(new SolidColorBrush(Color.FromArgb(a, grey, grey, grey)));
    static T Frozen<T>(T brush) where T : Freezable { brush.Freeze(); return brush; }
}

static class Glyphs
{
    /// <summary>Windows 11's icon font, or Windows 10's; the codes used here exist in both.</summary>
    public static readonly FontFamily Font = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    public const string Check = "\uE73E", Cross = "\uE711";

    public static string For(KQAction action) => action.Tool switch
    {
        ToolId.compress or ToolId.compressPDF or ToolId.compressVideo => "\uE73F",
        ToolId.fitSize or ToolId.fitVideo => "\uE715",
        ToolId.resize => "\uE740",
        ToolId.crop => "\uE7A8",
        ToolId.addBackground => "\uE790",
        ToolId.removeBackground => "\uE75C",
        ToolId.rotate or ToolId.rotatePDF => "\uE7AD",
        ToolId.flip => "\uE8AB",
        ToolId.grayscale => "\uE7A1",
        ToolId.stripMetadata => "\uE8EC",
        ToolId.extractText or ToolId.extractPDFText => "\uE8D2",
        ToolId.merge => "\uE8B5",
        ToolId.split => "\uE8C6",
        ToolId.pages => "\uE8FD",
        ToolId.watermark => "\uE76D",
        ToolId.numberPages => "\uE8EF",
        ToolId.protect => "\uE72E",
        ToolId.unlock => "\uE785",
        ToolId.longImage => "\uE8A1",
        ToolId.mute => "\uE74F",
        ToolId.frames => "\uE8B9",
        ToolId.zip => "\uE7B8",
        ToolId.extract => "\uE838",
        _ => action.Format switch
        {
            <= OutputFormat.psd => "\uE91B",
            OutputFormat.pdf => "\uEA90",
            OutputFormat.epub => "\uE736",
            OutputFormat.pptx => "\uE7F4",
            OutputFormat.html or OutputFormat.json or OutputFormat.jsonl or OutputFormat.yaml => "\uE943",
            OutputFormat.csv or OutputFormat.tsv or OutputFormat.xlsx => "\uE80A",
            OutputFormat.srt or OutputFormat.vtt => "\uE7F0",
            >= OutputFormat.mp4 and <= OutputFormat.avi => "\uE714",
            >= OutputFormat.m4a and <= OutputFormat.opus => "\uE8D6",
            OutputFormat.zip or OutputFormat.tgz => "\uE7B8",
            _ => "\uE8A5",
        },
    };
}

/// <summary>Small helpers so windows can be written as plain code.</summary>
static class Ui
{
    public static TextBlock Text(string text, double size = 14, bool bold = false, bool dim = false) => new()
    {
        Text = text, FontSize = size, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, Opacity = dim ? 0.65 : 1, TextWrapping = TextWrapping.Wrap,
    };

    public static StackPanel Stack(double gap, params UIElement[] children) => Stack(gap, false, children);
    public static StackPanel Row(double gap, params UIElement[] children) => Stack(gap, true, children);
    static StackPanel Stack(double gap, bool row, UIElement[] children)
    {
        var panel = new StackPanel { Orientation = row ? Orientation.Horizontal : Orientation.Vertical };
        foreach (var child in children)
        {
            if (panel.Children.Count > 0 && child is FrameworkElement e) e.Margin = row ? new(e.Margin.Left + gap, e.Margin.Top, e.Margin.Right, e.Margin.Bottom) : new(e.Margin.Left, e.Margin.Top + gap, e.Margin.Right, e.Margin.Bottom);
            if (row && child is FrameworkElement r) r.VerticalAlignment = VerticalAlignment.Center;
            panel.Children.Add(child);
        }
        return panel;
    }

    public static Button Button(string text, Action click, bool accent = false)
    {
        var button = new Button { Content = text, MinWidth = 90, Padding = new(14, 6, 14, 6), IsDefault = accent };
        if (accent && Application.Current?.TryFindResource("AccentButtonStyle") is Style style) button.Style = style;
        button.Click += (_, _) => click();
        return button;
    }

    public static CheckBox Toggle(string text, bool value, Action<bool> changed)
    {
        var box = new CheckBox { Content = Text(text), IsChecked = value };
        box.Click += (_, _) => changed(box.IsChecked == true);
        return box;
    }

    public static ComboBox Choice<T>(IReadOnlyList<(T Value, string Name)> options, T value, Action<T> changed, double width = 260) where T : notnull
    {
        var box = new ComboBox { Width = width, HorizontalAlignment = HorizontalAlignment.Left, ItemsSource = options.Select(o => o.Name).ToList(), SelectedIndex = Math.Max(0, options.ToList().FindIndex(o => o.Value.Equals(value))) };
        box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0) changed(options[box.SelectedIndex].Value); };
        return box;
    }

    public static UIElement Labeled(string label, UIElement control) => Stack(4, Text(label, 13, dim: true), control);

    public static UIElement Slider(string label, double min, double max, double step, double value, Func<double, string> show, Action<double> changed)
    {
        var amount = Text(show(value), 13, dim: true);
        var slider = new Slider { Minimum = min, Maximum = max, Value = value, TickFrequency = step, IsSnapToTickEnabled = true, Width = 260 };
        slider.ValueChanged += (_, e) => { amount.Text = show(e.NewValue); changed(e.NewValue); };
        return Labeled(label, Row(12, slider, amount));
    }
}
