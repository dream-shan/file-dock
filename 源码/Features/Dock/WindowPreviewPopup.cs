using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace FileDockDemo.Features.DockShell;

internal sealed class WindowPreviewPopup : Window
{
    private readonly DockShellController _shell;
    private readonly Border _card;
    private readonly TextBlock _header;
    private readonly StackPanel _thumbsRow;
    private readonly List<(IntPtr ThumbHandle, Border Host)> _activeThumbs = [];
    private readonly DispatcherTimer _hideTimer;
    private int _showGeneration;
    private bool _dark;
    private bool _closed;

    internal WindowPreviewPopup(DockShellController shell)
    {
        _shell = shell;
        Title = "窗口预览";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        FontFamily = new FontFamily("Segoe UI Variable, Microsoft YaHei UI, Segoe UI");

        _header = new TextBlock { FontSize = 11.5, Margin = new Thickness(4, 0, 4, 8) };
        _thumbsRow = new StackPanel { Orientation = Orientation.Horizontal };
        var stack = new StackPanel();
        stack.Children.Add(_header);
        stack.Children.Add(_thumbsRow);

        _card = new Border
        {
            CornerRadius = new CornerRadius(16),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10),
            Child = stack
        };
        Content = _card;

        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            if (!IsMouseOver && !_shell.IsCursorOverDock()) HidePreview();
        };

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            NativeMethods.HideFromTaskSwitcher(hwnd);
            DockNative.ApplyCleanFramelessDwm(hwnd);
            NativeMethods.SetWindowDisplayAffinity(hwnd, 0);
        };
        MouseEnter += (_, _) => _hideTimer.Stop();
        MouseLeave += (_, _) => _hideTimer.Start();
        Closed += (_, _) => { _closed = true; UnregisterAllThumbnails(); };
    }

    internal void ApplyTheme(bool dark)
    {
        _dark = dark;
        _card.Background = DockThemeHelper.GlassSolid(dark);
        _card.BorderBrush = DockThemeHelper.GlassBorder(dark);
        _header.Foreground = DockThemeHelper.Muted(dark);
    }

    internal void ShowForApp(string appTitle, IReadOnlyList<RunningWindowInfo> windows, Rect anchorScreenDips)
    {
        if (_closed || windows.Count == 0) { HidePreview(); return; }
        _hideTimer.Stop();
        UnregisterAllThumbnails();
        _thumbsRow.Children.Clear();

        _header.Text = $"{appTitle} · {windows.Count} 个窗口";
        int shown = Math.Min(windows.Count, 4);
        var cards = new List<(RunningWindowInfo Info, Border Host)>();

        for (int i = 0; i < shown; i++)
        {
            var win = windows[i];
            var previewHost = new Border
            {
                Width = 176,
                Height = 104,
                CornerRadius = new CornerRadius(8),
                Background = DockThemeHelper.TileBg(_dark),
                BorderBrush = DockThemeHelper.GlassBorder(_dark),
                BorderThickness = new Thickness(1)
            };

            var titleRow = new DockPanel { Margin = new Thickness(2, 6, 0, 0), Width = 176 };
            var closeBtn = new Button
            {
                Content = "✕",
                Width = 20, Height = 20, FontSize = 10, Padding = new Thickness(0),
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Foreground = DockThemeHelper.Muted(_dark), Cursor = Cursors.Hand,
                ToolTip = "关闭此窗口"
            };
            closeBtn.SetResourceReference(FrameworkElement.StyleProperty, "QuietButton");
            closeBtn.Click += (_, e) =>
            {
                e.Handled = true;
                DockNative.CloseWindow(win.Handle);
                HidePreview();
                _shell.QueueDockRefresh();
            };
            DockPanel.SetDock(closeBtn, System.Windows.Controls.Dock.Right);
            titleRow.Children.Add(closeBtn);
            titleRow.Children.Add(new TextBlock
            {
                Text = win.Title,
                FontSize = 11.5,
                Foreground = DockThemeHelper.Ink(_dark),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            });

            var col = new StackPanel();
            col.Children.Add(previewHost);
            col.Children.Add(titleRow);

            var itemBorder = new Border
            {
                Padding = new Thickness(6),
                Margin = new Thickness(i > 0 ? 6 : 0, 0, 0, 0),
                CornerRadius = new CornerRadius(12),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Child = col
            };
            itemBorder.MouseEnter += (_, _) => itemBorder.Background = DockThemeHelper.TileHover(_dark);
            itemBorder.MouseLeave += (_, _) => itemBorder.Background = Brushes.Transparent;
            itemBorder.MouseLeftButtonUp += (_, _) =>
            {
                DockNative.ActivateWindow(win.Handle);
                HidePreview();
            };
            _thumbsRow.Children.Add(itemBorder);
            cards.Add((win, previewHost));
        }

        ApplyTheme(_dark);
        if (!IsVisible) Show();
        UpdateLayout();
        PositionBeside(anchorScreenDips);

        var destHwnd = new WindowInteropHelper(this).Handle;
        if (destHwnd != IntPtr.Zero)
        {
            int generation = ++_showGeneration;
            NativeMethods.RaiseWithoutActivation(destHwnd);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => RegisterThumbnails(destHwnd, cards, generation));
        }
    }

    private void RegisterThumbnails(IntPtr destHwnd, List<(RunningWindowInfo Info, Border Host)> cards, int generation)
    {
        if (_closed || !IsVisible || generation != _showGeneration) return;
        UnregisterAllThumbnails();
        var dpi = VisualTreeHelper.GetDpi(this);
        foreach (var (info, host) in cards)
        {
            if (!host.IsLoaded || !DockNative.IsWindow(info.Handle)) continue;
            if (DockNative.DwmRegisterThumbnail(destHwnd, info.Handle, out IntPtr thumb) != 0 || thumb == IntPtr.Zero) continue;
            try
            {
                var pt = host.TranslatePoint(new Point(0, 0), this);
                int left = (int)Math.Round(pt.X * dpi.DpiScaleX) + 2;
                int top = (int)Math.Round(pt.Y * dpi.DpiScaleY) + 2;
                int availW = Math.Max(16, (int)Math.Round(host.ActualWidth * dpi.DpiScaleX) - 4);
                int availH = Math.Max(16, (int)Math.Round(host.ActualHeight * dpi.DpiScaleY) - 4);

                int destW = availW, destH = availH;
                if (DockNative.DwmQueryThumbnailSourceSize(thumb, out var srcSize) == 0 && srcSize.cx > 0 && srcSize.cy > 0)
                {
                    double ratio = Math.Min((double)availW / srcSize.cx, (double)availH / srcSize.cy);
                    destW = Math.Max(16, (int)Math.Round(srcSize.cx * ratio));
                    destH = Math.Max(16, (int)Math.Round(srcSize.cy * ratio));
                }
                int ox = left + (availW - destW) / 2;
                int oy = top + (availH - destH) / 2;

                var props = new DockNative.DWM_THUMBNAIL_PROPERTIES
                {
                    dwFlags = DockNative.DWM_TNP_RECTDESTINATION | DockNative.DWM_TNP_VISIBLE | DockNative.DWM_TNP_OPACITY | DockNative.DWM_TNP_SOURCECLIENTAREAONLY,
                    rcDestination = new DockNative.RECT { Left = ox, Top = oy, Right = ox + destW, Bottom = oy + destH },
                    opacity = 255,
                    fVisible = true,
                    fSourceClientAreaOnly = false
                };
                DockNative.DwmUpdateThumbnailProperties(thumb, ref props);
                _activeThumbs.Add((thumb, host));
            }
            catch
            {
                DockNative.DwmUnregisterThumbnail(thumb);
            }
        }
    }

    private void PositionBeside(Rect anchor)
    {
        var area = _shell.GetEffectiveDockWorkAreaDips(this);
        double w = ActualWidth > 1 ? ActualWidth : 210;
        double h = ActualHeight > 1 ? ActualHeight : 156;
        double gap = 14;
        double x, y;
        switch (_shell.EffectiveDockEdge)
        {
            case DockEdge.Top:
                x = anchor.Left + (anchor.Width - w) / 2;
                y = anchor.Bottom + gap;
                break;
            case DockEdge.Left:
                x = anchor.Right + gap;
                y = anchor.Top + (anchor.Height - h) / 2;
                break;
            case DockEdge.Right:
                x = anchor.Left - w - gap;
                y = anchor.Top + (anchor.Height - h) / 2;
                break;
            default:
                x = anchor.Left + (anchor.Width - w) / 2;
                y = anchor.Top - h - gap;
                break;
        }
        Left = Math.Clamp(x, area.Left + 8, Math.Max(area.Left + 8, area.Right - w - 8));
        Top = Math.Clamp(y, area.Top + 8, Math.Max(area.Top + 8, area.Bottom - h - 8));
    }

    internal void ScheduleHide()
    {
        if (IsVisible) { _hideTimer.Stop(); _hideTimer.Start(); }
    }

    internal void HidePreview()
    {
        _showGeneration++;
        _hideTimer.Stop();
        UnregisterAllThumbnails();
        if (IsVisible) Hide();
    }

    private void UnregisterAllThumbnails()
    {
        foreach (var (thumb, _) in _activeThumbs)
        {
            try { DockNative.DwmUnregisterThumbnail(thumb); } catch { }
        }
        _activeThumbs.Clear();
    }
}
