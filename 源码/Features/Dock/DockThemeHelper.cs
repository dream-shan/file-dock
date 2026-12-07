using System;
using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FileDockDemo.Features.DockShell;

internal static class DockThemeHelper
{
    private static readonly ConcurrentDictionary<Color, SolidColorBrush> BrushCache = new();
    private static readonly ConcurrentDictionary<(string From, string To, double Angle), LinearGradientBrush> GradientCache = new();
    private static readonly FontFamily SegoeMdl2Font = new("Segoe MDL2 Assets");

    private static readonly SolidColorBrush GlassSolidDark = CreateFrozenBrush(Color.FromArgb(242, 28, 30, 39));
    private static readonly SolidColorBrush GlassSolidLight = CreateFrozenBrush(Color.FromArgb(245, 250, 251, 254));
    private static readonly SolidColorBrush GlassBorderDark = CreateFrozenBrush(Color.FromArgb(44, 255, 255, 255));
    private static readonly SolidColorBrush GlassBorderLight = CreateFrozenBrush(Color.FromArgb(30, 0, 0, 0));
    private static readonly SolidColorBrush TileBgDark = CreateFrozenBrush(Color.FromArgb(22, 255, 255, 255));
    private static readonly SolidColorBrush TileBgLight = CreateFrozenBrush(Color.FromArgb(14, 0, 0, 0));
    private static readonly SolidColorBrush TileHoverDark = CreateFrozenBrush(Color.FromArgb(38, 255, 255, 255));
    private static readonly SolidColorBrush TileHoverLight = CreateFrozenBrush(Color.FromArgb(26, 0, 0, 0));
    private static readonly SolidColorBrush TileActiveDark = CreateFrozenBrush(Color.FromRgb(47, 123, 246));
    private static readonly SolidColorBrush TileActiveLight = CreateFrozenBrush(Color.FromRgb(10, 100, 216));
    private static readonly SolidColorBrush InkDark = CreateFrozenBrush(Color.FromRgb(245, 245, 247));
    private static readonly SolidColorBrush InkLight = CreateFrozenBrush(Color.FromRgb(29, 29, 31));
    private static readonly SolidColorBrush MutedDark = CreateFrozenBrush(Color.FromArgb(168, 235, 235, 245));
    private static readonly SolidColorBrush MutedLight = CreateFrozenBrush(Color.FromArgb(170, 60, 60, 67));
    private static readonly SolidColorBrush AccentDark = CreateFrozenBrush(Color.FromRgb(90, 166, 255));
    private static readonly SolidColorBrush AccentLight = CreateFrozenBrush(Color.FromRgb(10, 100, 216));
    private static readonly SolidColorBrush HairlineDark = CreateFrozenBrush(Color.FromArgb(34, 255, 255, 255));
    private static readonly SolidColorBrush HairlineLight = CreateFrozenBrush(Color.FromArgb(24, 0, 0, 0));
    private static readonly SolidColorBrush ZoneBgDark = CreateFrozenBrush(Color.FromArgb(22, 255, 255, 255));
    private static readonly SolidColorBrush ZoneBgLight = CreateFrozenBrush(Color.FromArgb(14, 15, 23, 42));
    private static readonly SolidColorBrush ZoneBorderDark = CreateFrozenBrush(Color.FromArgb(52, 255, 255, 255));
    private static readonly SolidColorBrush ZoneBorderLight = CreateFrozenBrush(Color.FromArgb(38, 15, 23, 42));
    private static readonly SolidColorBrush ZoneDividerDark = CreateFrozenBrush(Color.FromArgb(135, 255, 255, 255));
    private static readonly SolidColorBrush ZoneDividerLight = CreateFrozenBrush(Color.FromArgb(95, 15, 23, 42));
    private static readonly SolidColorBrush ZoneDragFillDark = CreateFrozenBrush(Color.FromArgb(54, 59, 130, 246));
    private static readonly SolidColorBrush ZoneDragFillLight = CreateFrozenBrush(Color.FromArgb(40, 37, 99, 235));

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    internal static Color ParseColor(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    internal static SolidColorBrush FreezeBrush(Color color) =>
        BrushCache.GetOrAdd(color, static c => CreateFrozenBrush(c));

    internal static SolidColorBrush FreezeBrush(string hex) => FreezeBrush(ParseColor(hex));

    internal static LinearGradientBrush FreezeGradient(string fromHex, string toHex, double angle = 135) =>
        GradientCache.GetOrAdd((fromHex, toHex, angle), static key =>
        {
            var rad = key.Angle * Math.PI / 180.0;
            var dx = Math.Cos(rad) * 0.5;
            var dy = Math.Sin(rad) * 0.5;
            var b = new LinearGradientBrush(
                ParseColor(key.From),
                ParseColor(key.To),
                new Point(0.5 - dx, 0.5 - dy),
                new Point(0.5 + dx, 0.5 + dy));
            b.Freeze();
            return b;
        });

    internal static SolidColorBrush GlassShell(bool dark, int emptyTransparency = 60)
    {
        double opacity = Math.Clamp(1.0 - emptyTransparency / 100.0 * 0.62, 0.42, 0.94);
        byte a = (byte)Math.Round(opacity * 255);
        return FreezeBrush(dark ? Color.FromArgb(a, 24, 26, 35) : Color.FromArgb(a, 248, 249, 252));
    }

    internal static SolidColorBrush GlassSolid(bool dark) => dark ? GlassSolidDark : GlassSolidLight;

    internal static SolidColorBrush GlassBorder(bool dark) => dark ? GlassBorderDark : GlassBorderLight;

    internal static SolidColorBrush TileBg(bool dark) => dark ? TileBgDark : TileBgLight;

    internal static SolidColorBrush TileHover(bool dark) => dark ? TileHoverDark : TileHoverLight;

    internal static SolidColorBrush TileActive(bool dark) => dark ? TileActiveDark : TileActiveLight;

    internal static SolidColorBrush Ink(bool dark) => dark ? InkDark : InkLight;

    internal static SolidColorBrush Muted(bool dark) => dark ? MutedDark : MutedLight;

    internal static SolidColorBrush Accent(bool dark) => dark ? AccentDark : AccentLight;

    internal static SolidColorBrush Hairline(bool dark) => dark ? HairlineDark : HairlineLight;

    internal static SolidColorBrush ZoneBg(bool dark) => dark ? ZoneBgDark : ZoneBgLight;

    internal static SolidColorBrush ZoneBorder(bool dark) => dark ? ZoneBorderDark : ZoneBorderLight;

    internal static SolidColorBrush ZoneDivider(bool dark) => dark ? ZoneDividerDark : ZoneDividerLight;

    internal static SolidColorBrush ZoneDragFill(bool dark) => dark ? ZoneDragFillDark : ZoneDragFillLight;

    internal static Border MakeIconSquircle(string glyph, Brush background, double size = 38, double radius = 11, double fontSize = 17)
    {
        var icon = new TextBlock
        {
            Text = glyph,
            FontFamily = SegoeMdl2Font,
            FontSize = fontSize,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(radius),
            Background = background,
            Child = icon
        };
    }

    internal static StackPanel MakeKeycaps(string shortcutLabel, bool dark)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        if (string.IsNullOrWhiteSpace(shortcutLabel) || shortcutLabel == "未设置") return panel;
        foreach (var part in shortcutLabel.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var cap = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(1.5, 0, 1.5, 0),
                Background = TileBg(dark),
                BorderBrush = GlassBorder(dark),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = part,
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Muted(dark)
                }
            };
            panel.Children.Add(cap);
        }
        return panel;
    }

    internal static Border MakeSectionCard(UIElement child, bool dark, double radius = 14, Thickness? padding = null)
    {
        return new Border
        {
            Background = TileBg(dark),
            BorderBrush = GlassBorder(dark),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(radius),
            Padding = padding ?? new Thickness(10),
            Child = child
        };
    }

    internal static Button MakeFlatButton(object content, Action onClick, bool dark, double radius = 10, Thickness? padding = null)
    {
        var btn = new Button
        {
            Content = content,
            Padding = padding ?? new Thickness(8, 5, 8, 5),
            Cursor = System.Windows.Input.Cursors.Hand,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = Ink(dark)
        };
        btn.SetResourceReference(FrameworkElement.StyleProperty, "QuietButton");
        btn.Click += (_, _) => onClick();
        return btn;
    }
}
