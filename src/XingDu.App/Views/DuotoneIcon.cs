using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Xml.Linq;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Size = System.Windows.Size;

namespace XingDu.Views;

/// <summary>
/// 线框 SVG 图标控件。
/// 图标为内嵌资源 Resources/Icons/*.svg（文件名即图标名，如 Icon="settings"）。
/// 仅绘制主层线条并跟随 Foreground，默认不绘制次层填充，保持纯线条镂空风格；
/// 便于在 hover、深色背景、强调色等场景下自动适配主题。
/// </summary>
public sealed class DuotoneIcon : FrameworkElement
{
    private const double DefaultSize = 20;
    private const double ViewBoxSize = 1024;
    private const string ResourcePrefix = "XingDu.Resources.Icons.";

    private sealed record IconGeometry(Geometry Primary, Geometry? Secondary);

    private static readonly ConcurrentDictionary<string, IconGeometry?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static readonly IReadOnlyList<string> AvailableIcons = LoadAvailableIcons();

    public static readonly DependencyProperty IconProperty =
        DependencyProperty.Register(
            nameof(Icon),
            typeof(string),
            typeof(DuotoneIcon),
            new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsRender)
        );

    public static readonly DependencyProperty ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner(
            typeof(DuotoneIcon),
            new FrameworkPropertyMetadata(
                Brushes.Black,
                FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender
            )
        );

    /// <summary>
    /// 次层填充画刷（线框模式下默认不启用，SecondaryOpacity 为 0）。
    /// </summary>
    public static readonly DependencyProperty SecondaryBrushProperty =
        DependencyProperty.Register(
            nameof(SecondaryBrush),
            typeof(Brush),
            typeof(DuotoneIcon),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender)
        );

    public static readonly DependencyProperty SecondaryOpacityProperty =
        DependencyProperty.Register(
            nameof(SecondaryOpacity),
            typeof(double),
            typeof(DuotoneIcon),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender)
        );

    public string Icon
    {
        get => (string)GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    public Brush Foreground
    {
        get => (Brush)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public Brush? SecondaryBrush
    {
        get => (Brush?)GetValue(SecondaryBrushProperty);
        set => SetValue(SecondaryBrushProperty, value);
    }

    public double SecondaryOpacity
    {
        get => (double)GetValue(SecondaryOpacityProperty);
        set => SetValue(SecondaryOpacityProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double w = double.IsNaN(Width) ? DefaultSize : Width;
        double h = double.IsNaN(Height) ? DefaultSize : Height;
        if (!double.IsInfinity(availableSize.Width)) w = Math.Min(w, availableSize.Width);
        if (!double.IsInfinity(availableSize.Height)) h = Math.Min(h, availableSize.Height);
        return new Size(w, h);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);

        var geometry = GetGeometry(Icon);
        if (geometry == null) return;

        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 0 || height <= 0) return;

        var foreground = Foreground ?? Brushes.Black;
        Brush? secondary = SecondaryBrush;
        if (secondary == null && SecondaryOpacity > 0)
        {
            var clone = foreground.CloneCurrentValue();
            clone.Opacity = SecondaryOpacity;
            clone.Freeze();
            secondary = clone;
        }

        double scale = Math.Min(width, height) / ViewBoxSize;
        double offsetX = (width - ViewBoxSize * scale) / 2;
        double offsetY = (height - ViewBoxSize * scale) / 2;

        drawingContext.PushTransform(new MatrixTransform(scale, 0, 0, scale, offsetX, offsetY));
        if (secondary != null && geometry.Secondary != null)
        {
            drawingContext.DrawGeometry(secondary, null, geometry.Secondary);
        }
        drawingContext.DrawGeometry(foreground, null, geometry.Primary);
        drawingContext.Pop();
    }

    private static IconGeometry? GetGeometry(string? icon)
    {
        if (string.IsNullOrWhiteSpace(icon)) return null;

        string name = icon.Trim();
        if (name.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }
        return Cache.GetOrAdd(name, LoadGeometry);
    }

    private static IconGeometry? LoadGeometry(string name)
    {
        try
        {
            using var stream = typeof(DuotoneIcon).Assembly.GetManifestResourceStream(ResourcePrefix + name + ".svg");
            if (stream == null) return null;

            var doc = XDocument.Load(stream);
            var primary = new GeometryGroup { FillRule = FillRule.Nonzero };
            var secondary = new GeometryGroup { FillRule = FillRule.Nonzero };

            foreach (var path in doc.Descendants().Where(e => e.Name.LocalName == "path"))
            {
                string? data = path.Attribute("d")?.Value;
                if (string.IsNullOrWhiteSpace(data)) continue;

                // SVG 默认 fill-rule 为 nonzero，WPF 默认 EvenOdd，需显式指定 F1
                var geometry = Geometry.Parse("F1 " + data);
                geometry.Freeze();

                string fill = path.Attribute("fill")?.Value?.Trim() ?? string.Empty;
                if (string.Equals(fill, "#E2DFDA", StringComparison.OrdinalIgnoreCase))
                {
                    secondary.Children.Add(geometry);
                }
                else
                {
                    primary.Children.Add(geometry);
                }
            }

            if (primary.Children.Count == 0 && secondary.Children.Count == 0) return null;

            primary.Freeze();
            Geometry? secondaryGeometry = secondary.Children.Count > 0 ? secondary : null;
            secondaryGeometry?.Freeze();
            return new IconGeometry(primary, secondaryGeometry);
        }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyList<string> LoadAvailableIcons()
    {
        var assembly = typeof(DuotoneIcon).Assembly;
        var names = new List<string>();
        foreach (string resource in assembly.GetManifestResourceNames())
        {
            if (!resource.StartsWith(ResourcePrefix, StringComparison.Ordinal) ||
                !resource.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            names.Add(resource[ResourcePrefix.Length..^4]);
        }
        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }
}
