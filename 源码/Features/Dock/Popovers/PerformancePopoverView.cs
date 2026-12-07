using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace FileDockDemo.Features.DockShell.Popovers;

// Compact 2x2 live Performance dashboard + dual network pills.
internal sealed class PerformancePopoverView : IDockPopoverContent
{
    private readonly DockShellController _shell;
    private readonly StackPanel _root = new();
    private readonly Queue<double> _cpuHistory = new();
    private readonly Queue<double> _gpuHistory = new();

    private TextBlock? _cpuPct, _cpuTemp, _gpuPct, _gpuTemp, _memPct, _memCap, _vramPct, _vramCap, _netDown, _netUp, _hintText;
    private Polyline? _cpuLine, _gpuLine;
    private Polygon? _cpuArea, _gpuArea;
    private Path? _memArc, _vramArc;
    private Border? _memCard;
    private bool _dark;
    private bool _subscribed;

    public double PreferredWidth => 380;
    public UIElement View => _root;

    internal PerformancePopoverView(DockShellController shell)
    {
        _shell = shell;
        _dark = shell.Owner.IsDarkTheme;
    }

    public void ApplyTheme(bool dark)
    {
        _dark = dark;
        BuildUi();
        if (_shell.Owner.LastPerformanceSnapshot is { } snap)
            UpdateSnapshot(snap);
    }

    public bool TryNavigateBack() => false;

    public void OnShown()
    {
        if (!_subscribed)
        {
            _shell.PerformanceUpdated += OnPerformanceUpdated;
            _subscribed = true;
        }
        BuildUi();
        _shell.SetDockPerformanceSampling(true);
        if (_shell.Owner.LastPerformanceSnapshot is { } snap)
            UpdateSnapshot(snap);
    }

    public void OnHidden()
    {
        if (_subscribed)
        {
            _shell.PerformanceUpdated -= OnPerformanceUpdated;
            _subscribed = false;
        }
        _shell.SetDockPerformanceSampling(false);
    }

    public void Dispose() => OnHidden();

    private void OnPerformanceUpdated(PerformanceSnapshot snap) =>
        _root.Dispatcher.BeginInvoke(() => UpdateSnapshot(snap));

    private void BuildUi()
    {
        _root.Children.Clear();

        var header = new DockPanel { Margin = new Thickness(2, 0, 2, 10) };
        _hintText = new TextBlock { Text = "实时 · 1 秒", FontSize = 11.5, Foreground = DockThemeHelper.Muted(_dark), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(_hintText, System.Windows.Controls.Dock.Right);
        header.Children.Add(_hintText);
        header.Children.Add(new TextBlock { Text = "性能", FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = DockThemeHelper.Ink(_dark) });
        _root.Children.Add(header);

        var grid = new UniformGrid { Columns = 2, Margin = new Thickness(-4, 0, -4, 0) };
        grid.Children.Add(BuildSparkCard("CPU", "#38BDF8", Color.FromArgb(48, 56, 189, 248), out _cpuPct, out _cpuTemp, out _cpuLine, out _cpuArea));
        grid.Children.Add(BuildSparkCard("GPU", "#C084FC", Color.FromArgb(48, 192, 132, 252), out _gpuPct, out _gpuTemp, out _gpuLine, out _gpuArea));

        _memCard = BuildRingCard("内存", "#34D399", out _memPct, out _memCap, out _memArc, clickable: true);
        _memCard.ToolTip = "点击温和整理后台内存工作集";
        _memCard.MouseLeftButtonUp += (_, _) =>
        {
            _ = _shell.Owner.OrganizeMemoryAsync();
            _shell.ShowToast("正在温和整理后台内存…");
        };
        grid.Children.Add(_memCard);
        grid.Children.Add(BuildRingCard("显存", "#FB923C", out _vramPct, out _vramCap, out _vramArc, clickable: false));
        _root.Children.Add(grid);

        var netGrid = new UniformGrid { Columns = 2, Margin = new Thickness(-4, 6, -4, 0) };
        netGrid.Children.Add(BuildNetPill("下载", "#34D399", out _netDown));
        netGrid.Children.Add(BuildNetPill("上传", "#38BDF8", out _netUp));
        _root.Children.Add(netGrid);

        _root.Children.Add(new TextBlock
        {
            Text = "点击内存卡片温和整理后台工作集 · 收起即停止高频采样",
            FontSize = 11,
            Foreground = DockThemeHelper.Muted(_dark),
            Margin = new Thickness(2, 10, 2, 0)
        });
    }

    private Border BuildSparkCard(string label, string accentHex, Color fillColor,
        out TextBlock pctText, out TextBlock tempText, out Polyline line, out Polygon area)
    {
        var accent = DockThemeHelper.FreezeBrush(accentHex);
        var top = new DockPanel();
        tempText = new TextBlock { Text = "—", FontSize = 11.5, Foreground = DockThemeHelper.Muted(_dark) };
        DockPanel.SetDock(tempText, System.Windows.Controls.Dock.Right);
        top.Children.Add(tempText);
        top.Children.Add(new TextBlock { Text = label, FontSize = 11.5, Foreground = DockThemeHelper.Muted(_dark) });

        pctText = new TextBlock { Text = "—", FontSize = 23, FontWeight = FontWeights.SemiBold, Foreground = accent, Margin = new Thickness(0, 1, 0, 2) };
        System.Windows.Documents.Typography.SetNumeralAlignment(pctText, FontNumeralAlignment.Tabular);

        var canvas = new Canvas { Width = 146, Height = 40, ClipToBounds = true, Margin = new Thickness(0, 2, 0, 0) };
        area = new Polygon { Fill = DockThemeHelper.FreezeBrush(fillColor) };
        line = new Polyline { Stroke = accent, StrokeThickness = 1.8, StrokeLineJoin = PenLineJoin.Round };
        canvas.Children.Add(area);
        canvas.Children.Add(line);

        var sp = new StackPanel();
        sp.Children.Add(top);
        sp.Children.Add(pctText);
        sp.Children.Add(canvas);

        var card = DockThemeHelper.MakeSectionCard(sp, _dark, 15, new Thickness(11, 9, 11, 9));
        card.Margin = new Thickness(4);
        return card;
    }

    private Border BuildRingCard(string label, string accentHex,
        out TextBlock pctText, out TextBlock capText, out Path arcPath, bool clickable)
    {
        var accent = DockThemeHelper.FreezeBrush(accentHex);
        var ringCanvas = new Grid { Width = 50, Height = 50, Margin = new Thickness(0, 0, 10, 0) };
        ringCanvas.Children.Add(new Ellipse
        {
            Width = 44, Height = 44, StrokeThickness = 5.5,
            Stroke = DockThemeHelper.FreezeBrush(_dark ? Color.FromArgb(32, 255, 255, 255) : Color.FromArgb(26, 0, 0, 0))
        });
        arcPath = new Path
        {
            Stroke = accent, StrokeThickness = 5.5,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
        };
        ringCanvas.Children.Add(arcPath);

        pctText = new TextBlock { Text = "—", FontSize = 19, FontWeight = FontWeights.SemiBold, Foreground = accent };
        System.Windows.Documents.Typography.SetNumeralAlignment(pctText, FontNumeralAlignment.Tabular);
        capText = new TextBlock { Text = "暂不可用", FontSize = 11, Foreground = DockThemeHelper.Muted(_dark) };

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock { Text = label, FontSize = 11.5, Foreground = DockThemeHelper.Muted(_dark) });
        info.Children.Add(pctText);
        info.Children.Add(capText);

        var row = new DockPanel();
        DockPanel.SetDock(ringCanvas, System.Windows.Controls.Dock.Left);
        row.Children.Add(ringCanvas);
        row.Children.Add(info);

        var card = DockThemeHelper.MakeSectionCard(row, _dark, 15, new Thickness(10, 9, 10, 9));
        card.Margin = new Thickness(4);
        if (clickable)
        {
            card.Cursor = Cursors.Hand;
            card.MouseEnter += (_, _) => card.Background = DockThemeHelper.TileHover(_dark);
            card.MouseLeave += (_, _) => card.Background = DockThemeHelper.TileBg(_dark);
        }
        return card;
    }

    private Border BuildNetPill(string label, string accentHex, out TextBlock valueText)
    {
        var row = new DockPanel();
        valueText = new TextBlock { Text = "—", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = DockThemeHelper.FreezeBrush(accentHex) };
        System.Windows.Documents.Typography.SetNumeralAlignment(valueText, FontNumeralAlignment.Tabular);
        DockPanel.SetDock(valueText, System.Windows.Controls.Dock.Right);
        row.Children.Add(valueText);
        row.Children.Add(new TextBlock { Text = label, FontSize = 11.5, Foreground = DockThemeHelper.Muted(_dark) });
        var pill = DockThemeHelper.MakeSectionCard(row, _dark, 12, new Thickness(11, 7, 11, 7));
        pill.Margin = new Thickness(4, 2, 4, 2);
        return pill;
    }

    private void UpdateSnapshot(PerformanceSnapshot snap)
    {
        if (_cpuPct == null) return;
        if (snap.CpuLoad.HasValue)
        {
            _cpuPct.Text = $"{snap.CpuLoad.Value:0}%";
            PushHistory(_cpuHistory, snap.CpuLoad.Value);
            RenderSpark(_cpuHistory, _cpuLine!, _cpuArea!);
        }
        _cpuTemp!.Text = snap.CpuTemperature.HasValue ? $"{snap.CpuTemperature.Value:0}°C" : "—";

        if (snap.GpuLoad.HasValue)
        {
            _gpuPct!.Text = $"{snap.GpuLoad.Value:0}%";
            PushHistory(_gpuHistory, snap.GpuLoad.Value);
            RenderSpark(_gpuHistory, _gpuLine!, _gpuArea!);
        }
        _gpuTemp!.Text = snap.GpuTemperature.HasValue ? $"{snap.GpuTemperature.Value:0}°C" : "—";

        double? memPct = snap.MemoryTotal > 0
            ? Math.Clamp(snap.MemoryUsed * 100.0 / snap.MemoryTotal, 0, 100) : null;
        if (memPct.HasValue)
        {
            var color = MemoryPressure.ColorFor(memPct.Value, _dark);
            var brush = DockThemeHelper.FreezeBrush(color);
            _memPct!.Text = $"{memPct.Value:0}%";
            _memPct.Foreground = brush;
            _memArc!.Stroke = brush;
            _memArc.Data = BuildRingArc(memPct.Value);
            _memCap!.Text = $"{snap.MemoryUsed / 1073741824.0:0.0} / {snap.MemoryTotal / 1073741824.0:0.#} GB";
        }

        double? vramPct = snap.VramUsed.HasValue && snap.VramTotal is > 0
            ? Math.Clamp(snap.VramUsed.Value * 100.0 / snap.VramTotal.Value, 0, 100) : null;
        if (vramPct.HasValue)
        {
            _vramPct!.Text = $"{vramPct.Value:0}%";
            _vramArc!.Data = BuildRingArc(vramPct.Value);
            _vramCap!.Text = $"{snap.VramUsed!.Value / 1073741824.0:0.0} / {snap.VramTotal!.Value / 1073741824.0:0.#} GB";
        }

        _netDown!.Text = "↓ " + MainWindow.FormatRate(snap.Download);
        _netUp!.Text = "↑ " + MainWindow.FormatRate(snap.Upload);
    }

    private static void PushHistory(Queue<double> q, double val)
    {
        q.Enqueue(Math.Clamp(val, 0, 100));
        while (q.Count > 40) q.Dequeue();
    }

    private static void RenderSpark(Queue<double> q, Polyline line, Polygon area)
    {
        if (q.Count < 2) return;
        const double w = 146, h = 40;
        var pts = new PointCollection(q.Count);
        var areaPts = new PointCollection(q.Count + 2);
        int idx = 0, n = q.Count;
        foreach (double v in q)
        {
            double x = idx * w / (n - 1);
            double y = h - 2 - (v / 100.0) * (h - 5);
            pts.Add(new Point(x, y));
            areaPts.Add(new Point(x, y));
            idx++;
        }
        areaPts.Add(new Point(w, h));
        areaPts.Add(new Point(0, h));
        line.Points = pts;
        area.Points = areaPts;
    }

    private static Geometry BuildRingArc(double percent)
    {
        double clamped = Math.Clamp(percent, 1, 99.9);
        double angle = clamped / 100.0 * 360.0;
        double rad = (angle - 90.0) * Math.PI / 180.0;
        const double cx = 25, cy = 25, r = 22;
        double ex = cx + r * Math.Cos(rad);
        double ey = cy + r * Math.Sin(rad);
        var fig = new PathFigure { StartPoint = new Point(cx, cy - r), IsClosed = false };
        fig.Segments.Add(new ArcSegment(new Point(ex, ey), new Size(r, r), 0, angle > 180, SweepDirection.Clockwise, true));
        var geo = new PathGeometry();
        geo.Figures.Add(fig);
        geo.Freeze();
        return geo;
    }
}
