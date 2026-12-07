using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace FileDockDemo.Features.DockShell;

internal interface IDockPopoverContent : IDisposable
{
    double PreferredWidth { get; }
    UIElement View { get; }
    void ApplyTheme(bool dark);
    bool TryNavigateBack();
    void OnShown();
    void OnHidden();
}

internal sealed class DockPopoverWindow : Window
{
    private readonly DockShellController _shell;
    private readonly Border _frame;
    private readonly ContentPresenter _contentHost = new();
    private readonly ScaleTransform _scale = new(0.96, 0.96);
    private IDockPopoverContent? _current;
    private Rect _anchorScreenDips;
    private bool _dark;
    private bool _closed;
    private bool _suppressDeactivate;

    internal string? ActiveItemId { get; private set; }
    internal IDockPopoverContent? ActiveContent => _current;

    internal DockPopoverWindow(DockShellController shell)
    {
        _shell = shell;
        Title = "文件坞浮层";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        MaxHeight = 640;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        FontFamily = new FontFamily("Segoe UI Variable, Microsoft YaHei UI, Segoe UI");

        _frame = new Border
        {
            CornerRadius = new CornerRadius(20),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14),
            Margin = new Thickness(6),
            RenderTransformOrigin = new Point(0.5, 1.0),
            RenderTransform = _scale,
            Child = _contentHost
        };
        Content = _frame;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            NativeMethods.HideFromTaskSwitcher(hwnd);
            DockNative.ApplyCleanFramelessDwm(hwnd);
            NativeMethods.SetWindowDisplayAffinity(hwnd, 0);
        };
        Deactivated += (_, _) =>
        {
            if (!_suppressDeactivate && IsVisible && !_closed && !_shell.IsDialogOpen)
                ClosePopover();
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
            {
                ClosePopover();
                _shell.OpenCommandPalette();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape)
            {
                if (_current?.TryNavigateBack() != true)
                    ClosePopover();
                e.Handled = true;
            }
        };
        SizeChanged += (_, _) => { if (IsVisible) PositionBesideAnchor(); };
        Closed += (_, _) =>
        {
            _closed = true;
            DetachCurrent();
        };
    }

    internal void ApplyTheme(bool dark)
    {
        _dark = dark;
        _frame.Background = DockThemeHelper.GlassSolid(dark);
        _frame.BorderBrush = DockThemeHelper.GlassBorder(dark);
        _current?.ApplyTheme(dark);
    }

    internal void ShowContent(string itemId, IDockPopoverContent content, Rect anchorScreenDips)
    {
        if (_closed) return;
        DetachCurrent();
        ActiveItemId = itemId;
        _current = content;
        _anchorScreenDips = anchorScreenDips;

        _frame.Width = content.PreferredWidth;
        _frame.MaxHeight = 600;
        _frame.RenderTransformOrigin = _shell.EffectiveDockEdge switch
        {
            DockEdge.Top => new Point(0.5, 0.0),
            DockEdge.Left => new Point(0.0, 0.5),
            DockEdge.Right => new Point(1.0, 0.5),
            _ => new Point(0.5, 1.0)
        };

        _contentHost.Content = content.View;
        ApplyTheme(_dark);

        _suppressDeactivate = true;
        try
        {
            if (!IsVisible) Show();
            UpdateLayout();
            PositionBesideAnchor();
            PlayShowAnimation();
            Activate();
            content.OnShown();
        }
        finally
        {
            Dispatcher.BeginInvoke(() => _suppressDeactivate = false, System.Windows.Threading.DispatcherPriority.Input);
        }
    }

    internal void Reposition(Rect anchorScreenDips)
    {
        _anchorScreenDips = anchorScreenDips;
        if (IsVisible) PositionBesideAnchor();
    }

    private void PositionBesideAnchor()
    {
        var area = _shell.GetEffectiveDockWorkAreaDips(this);
        double w = ActualWidth > 1 ? ActualWidth : _frame.Width + 12;
        double h = ActualHeight > 1 ? ActualHeight : 320;
        double gap = 4;
        double x, y;
        switch (_shell.EffectiveDockEdge)
        {
            case DockEdge.Top:
                x = _anchorScreenDips.Left + (_anchorScreenDips.Width - w) / 2;
                y = _anchorScreenDips.Bottom + gap;
                break;
            case DockEdge.Left:
                x = _anchorScreenDips.Right + gap;
                y = _anchorScreenDips.Top + (_anchorScreenDips.Height - h) / 2;
                break;
            case DockEdge.Right:
                x = _anchorScreenDips.Left - w - gap;
                y = _anchorScreenDips.Top + (_anchorScreenDips.Height - h) / 2;
                break;
            default:
                x = _anchorScreenDips.Left + (_anchorScreenDips.Width - w) / 2;
                y = _anchorScreenDips.Top - h - gap;
                break;
        }
        Left = Math.Clamp(x, area.Left + 4, Math.Max(area.Left + 4, area.Right - w - 4));
        Top = Math.Clamp(y, area.Top + 4, Math.Max(area.Top + 4, area.Bottom - h - 4));
    }

    private void PlayShowAnimation()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(90);
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.97, 1.0, dur) { EasingFunction = ease });
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.97, 1.0, dur) { EasingFunction = ease });
        _frame.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, 1.0, TimeSpan.FromMilliseconds(75)));
    }

    internal void ClosePopover()
    {
        if (ActiveItemId == null && !IsVisible) return;
        DetachCurrent();
        ActiveItemId = null;
        if (IsVisible) Hide();
        _shell.OnPopoverClosed();
    }

    private void DetachCurrent()
    {
        if (_current == null) return;
        try { _current.OnHidden(); } catch { }
        try { _current.Dispose(); } catch { }
        _current = null;
        _contentHost.Content = null;
    }
}
