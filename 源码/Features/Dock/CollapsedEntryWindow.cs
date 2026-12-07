using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace FileDockDemo.Features.DockShell;

internal sealed class CollapsedEntryWindow : Window
{
    private readonly DockShellController _shell;
    private readonly Border _capsuleOuter;
    private readonly Border _capsuleInnerHighlight;
    private readonly TranslateTransform _tuckTransform = new(0, 0);

    // Vertical side capsule elements (30 x 76)
    private readonly StackPanel _vLayout;
    private readonly Border _vGrip;
    private readonly Ellipse _vRingBg;
    private readonly Path _vRingArc;
    private readonly TextBlock _vMemText;
    private readonly Border _vSep;
    private readonly Ellipse _vTodoDot;
    private readonly TextBlock _vTodoText;

    // Horizontal top/bottom capsule elements (86 x 26)
    private readonly StackPanel _hLayout;
    private readonly Border _hGrip;
    private readonly Ellipse _hRingBg;
    private readonly Path _hRingArc;
    private readonly TextBlock _hMemText;
    private readonly Border _hSep;
    private readonly Ellipse _hTodoDot;
    private readonly TextBlock _hTodoText;

    private readonly Border _handleBar;
    private readonly Border _zeroStrip;
    private readonly Grid _root = new();
    private readonly DispatcherTimer _hoverRevealTimer;

    private bool _dark;
    private double? _memoryPercent;
    private bool _memoryWarning;
    private int _pendingTodos;
    private int _lastPctInt = int.MinValue;
    private bool _lastWarning;
    private int _lastTodos = -1;
    private string _lastStyleKey = "";
    private bool _isVerticalCapsule;
    private bool _dragging;
    private bool _moved;
    private DockNative.POINT _dragStartCursorPx;
    private double _dragStartLeft, _dragStartTop;
    private bool _closed;
    private HwndSource? _hwndSource;

    private const double EdgeSnapThreshold = 18.0;
    private const double EdgeSnapMargin = 8.0;
    private const double SideVerticalBand = 58.0;
    internal const double VerticalCapsuleWidth = 30.0;
    internal const double VerticalCapsuleHeight = 76.0;
    internal const double HorizontalCapsuleWidth = 86.0;
    internal const double HorizontalCapsuleHeight = 26.0;

    internal bool IsVerticalCapsule => _isVerticalCapsule;
    internal Size MeasureCapsuleVisualSize()
    {
        _capsuleOuter.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return _capsuleOuter.DesiredSize;
    }

    internal CollapsedEntryWindow(DockShellController shell)
    {
        _shell = shell;
        Title = "文件坞收起入口";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        MinWidth = 0;
        MinHeight = 0;
        MaxWidth = 320;
        MaxHeight = 200;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        FontFamily = new FontFamily("Segoe UI Variable, Microsoft YaHei UI, Segoe UI");

        // --- Vertical Capsule (30 x 76, for Left / Right screen edges) ---
        _vGrip = new Border
        {
            Width = 10, Height = 2, CornerRadius = new CornerRadius(1),
            Opacity = 0.42, Margin = new Thickness(0, 0, 0, 5),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var vRingCanvas = new Canvas { Width = 18, Height = 18, HorizontalAlignment = HorizontalAlignment.Center };
        _vRingBg = new Ellipse { Width = 14, Height = 14, StrokeThickness = 2.2 };
        Canvas.SetLeft(_vRingBg, 2);
        Canvas.SetTop(_vRingBg, 2);
        _vRingArc = new Path
        {
            StrokeThickness = 2.2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        vRingCanvas.Children.Add(_vRingBg);
        vRingCanvas.Children.Add(_vRingArc);

        _vMemText = new TextBlock
        {
            Text = "—", FontSize = 9.5, FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 3, 0, 4)
        };
        System.Windows.Documents.Typography.SetNumeralAlignment(_vMemText, FontNumeralAlignment.Tabular);

        _vSep = new Border { Width = 12, Height = 1, Margin = new Thickness(0, 0, 0, 4), HorizontalAlignment = HorizontalAlignment.Center };

        _vTodoDot = new Ellipse { Width = 4.5, Height = 4.5, Fill = DockThemeHelper.FreezeBrush("#38BDF8"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 2.5, 0) };
        _vTodoText = new TextBlock { Text = "0", FontSize = 10, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var vTodoRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        vTodoRow.Children.Add(_vTodoDot);
        vTodoRow.Children.Add(_vTodoText);

        _vLayout = new StackPanel { Width = 28, Margin = new Thickness(0, 6, 0, 6), HorizontalAlignment = HorizontalAlignment.Center };
        _vLayout.Children.Add(_vGrip);
        _vLayout.Children.Add(vRingCanvas);
        _vLayout.Children.Add(_vMemText);
        _vLayout.Children.Add(_vSep);
        _vLayout.Children.Add(vTodoRow);

        // --- Horizontal Capsule (86 x 26, for Top / Bottom edges) ---
        _hGrip = new Border
        {
            Width = 2, Height = 10, CornerRadius = new CornerRadius(1),
            Opacity = 0.42, Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var hRingCanvas = new Canvas { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0) };
        _hRingBg = new Ellipse { Width = 12, Height = 12, StrokeThickness = 2.1 };
        Canvas.SetLeft(_hRingBg, 2);
        Canvas.SetTop(_hRingBg, 2);
        _hRingArc = new Path
        {
            StrokeThickness = 2.1,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        hRingCanvas.Children.Add(_hRingBg);
        hRingCanvas.Children.Add(_hRingArc);

        _hMemText = new TextBlock { Text = "—", FontSize = 10.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        System.Windows.Documents.Typography.SetNumeralAlignment(_hMemText, FontNumeralAlignment.Tabular);

        _hSep = new Border { Width = 1, Height = 11, Margin = new Thickness(5.5, 0, 5.5, 0), VerticalAlignment = VerticalAlignment.Center };

        _hTodoDot = new Ellipse { Width = 4.5, Height = 4.5, Fill = DockThemeHelper.FreezeBrush("#38BDF8"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 3, 0) };
        _hTodoText = new TextBlock { Text = "0", FontSize = 10.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };

        _hLayout = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Height = 24,
            Margin = new Thickness(7, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        _hLayout.Children.Add(_hGrip);
        _hLayout.Children.Add(hRingCanvas);
        _hLayout.Children.Add(_hMemText);
        _hLayout.Children.Add(_hSep);
        _hLayout.Children.Add(_hTodoDot);
        _hLayout.Children.Add(_hTodoText);

        var capContent = new Grid();
        capContent.Children.Add(_vLayout);
        capContent.Children.Add(_hLayout);

        _capsuleInnerHighlight = new Border
        {
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = capContent
        };

        _capsuleOuter = new Border
        {
            CornerRadius = new CornerRadius(15),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransform = _tuckTransform,
            Child = _capsuleInnerHighlight
        };

        // 2. Edge Handle (5px ultra-thin breathing bar)
        _handleBar = new Border
        {
            CornerRadius = new CornerRadius(3),
            Cursor = Cursors.Hand,
            Visibility = Visibility.Collapsed
        };

        // 3. Zero-Pixel invisible hotzone strip
        _zeroStrip = new Border
        {
            Background = DockThemeHelper.FreezeBrush(Color.FromArgb(1, 0, 0, 0)),
            Cursor = Cursors.Arrow,
            Visibility = Visibility.Collapsed
        };

        _root.ClipToBounds = true;
        _root.Children.Add(_capsuleOuter);
        _root.Children.Add(_handleBar);
        _root.Children.Add(_zeroStrip);
        Content = _root;

        _hoverRevealTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(150) };
        _hoverRevealTimer.Tick += (_, _) =>
        {
            _hoverRevealTimer.Stop();
            if (!_dragging && IsVisible && IsMouseOver)
            {
                bool isCapsule = _shell.Settings.ParsedCollapsedStyle == CollapsedEntryStyle.MiniCapsule;
                _shell.RevealDockFromCollapsed(activate: false, fromCapsule: isCapsule);
            }
        };

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            _hwndSource = HwndSource.FromHwnd(hwnd);
            _hwndSource?.AddHook(WndProc);
            NativeMethods.HideFromTaskSwitcher(hwnd);
            DockNative.ApplyCleanFramelessDwm(hwnd);
            NativeMethods.SetWindowDisplayAffinity(hwnd, 0);
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _hoverRevealTimer.Stop();
            _hwndSource?.RemoveHook(WndProc);
            _hwndSource = null;
        };
        DpiChanged += (_, _) =>
        {
            if (!_closed && !_dragging && IsVisible) RefreshVisuals(reposition: true);
        };

        MouseEnter += (_, _) =>
        {
            if (_dragging) return;
            var style = _shell.Settings.ParsedCollapsedStyle;
            if (style == CollapsedEntryStyle.ZeroPixel && !_shell.Settings.EdgeRevealInFullscreen && _shell.IsForegroundFullscreenOnDockScreen())
                return;
            Opacity = 1.0;
            _vGrip.Opacity = _hGrip.Opacity = _shell.Settings.CapsuleLocked ? 0.14 : 0.85;
            UpdateEdgeTuck(tucked: false);

            if (style == CollapsedEntryStyle.MiniCapsule && !_shell.Settings.CapsuleHoverReveal)
                return;

            _hoverRevealTimer.Interval = TimeSpan.FromMilliseconds(style == CollapsedEntryStyle.MiniCapsule ? 600 : 120);
            _hoverRevealTimer.Stop();
            _hoverRevealTimer.Start();
        };
        MouseLeave += (_, _) =>
        {
            _hoverRevealTimer.Stop();
            _vGrip.Opacity = _hGrip.Opacity = _shell.Settings.CapsuleLocked ? 0.12 : 0.42;
            ApplyIdleOpacity();
            UpdateEdgeTuck(tucked: true);
        };
        PreviewMouseLeftButtonDown += OnMouseDown;
        PreviewMouseMove += OnMouseMove;
        PreviewMouseLeftButtonUp += OnMouseUp;
        MouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle)
            {
                e.Handled = true;
                _shell.OpenCommandPalette();
            }
        };
        MouseRightButtonUp += (_, _) => OpenContextMenu();
    }

    // Override Windows' SM_CXMINTRACK (~112-136px) so the vertical MiniCapsule stays truly 30px slim!
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == DockNative.WM_GETMINMAXINFO && lParam != IntPtr.Zero)
        {
            var mmi = Marshal.PtrToStructure<DockNative.MINMAXINFO>(lParam);
            mmi.ptMinTrackSize.X = 1;
            mmi.ptMinTrackSize.Y = 1;
            Marshal.StructureToPtr(mmi, lParam, false);
            handled = true;
        }
        return IntPtr.Zero;
    }

    internal void ApplyTheme(bool dark)
    {
        _dark = dark;
        _lastStyleKey = "";
        RefreshVisuals(reposition: true);
    }

    internal void UpdateState(double? memoryPercent, int pendingTodos)
    {
        _memoryPercent = memoryPercent;
        _memoryWarning = MemoryPressure.Warning(_memoryWarning, memoryPercent);
        _pendingTodos = Math.Max(0, pendingTodos);
        if (!IsVisible && !App.IsSelfTest) return;
        int pctInt = _memoryPercent.HasValue && double.IsFinite(_memoryPercent.Value)
            ? (int)Math.Round(Math.Clamp(_memoryPercent.Value, 0, 100)) : -1;
        string styleKey = BuildStyleKey();
        if (pctInt == _lastPctInt && _memoryWarning == _lastWarning && _pendingTodos == _lastTodos && styleKey == _lastStyleKey)
            return;
        RefreshVisuals(reposition: styleKey != _lastStyleKey);
    }

    private string BuildStyleKey()
    {
        var s = _shell.Settings;
        return $"{_dark}|{s.CollapsedStyle}|{s.Edge}|{s.CapsuleOrientation}|{_isVerticalCapsule}|{_shell.Owner.State.EmptyAreaTransparency}|{s.CapsuleLocked}|{s.CapsuleEdgeTuck}";
    }

    internal static bool ShouldBeVertical(Point center, Rect area, string orientationPreference = "Auto")
    {
        if (orientationPreference == "Vertical") return true;
        if (orientationPreference == "Horizontal") return false;
        if (center.X - area.Left <= SideVerticalBand || area.Right - center.X <= SideVerticalBand)
            return true;
        var edge = ComputeNearestEdgeForPoint(center, area);
        return edge is DockEdge.Left or DockEdge.Right;
    }

    private bool ResolveVerticalForCurrentPosition()
    {
        var s = _shell.Settings;
        if (s.CapsuleOrientation == "Vertical") return true;
        if (s.CapsuleOrientation == "Horizontal") return false;
        var area = GetCapsuleScreenWorkAreaDips();
        if (s.CapsuleLeft is double lx && s.CapsuleTop is double ty)
        {
            double w = ActualWidth > 1 ? ActualWidth : (_isVerticalCapsule ? VerticalCapsuleWidth : HorizontalCapsuleWidth);
            double h = ActualHeight > 1 ? ActualHeight : (_isVerticalCapsule ? VerticalCapsuleHeight : HorizontalCapsuleHeight);
            return ShouldBeVertical(new Point(lx + w / 2, ty + h / 2), area, "Auto");
        }
        // Default initial position is Top-Right side edge -> sleek vertical capsule!
        return true;
    }

    internal void RefreshVisuals(bool reposition = true)
    {
        if (_closed) return;
        var settings = _shell.Settings;
        var style = settings.ParsedCollapsedStyle;
        bool horiz = settings.IsHorizontal;
        _isVerticalCapsule = ResolveVerticalForCurrentPosition();

        int pctInt = _memoryPercent.HasValue && double.IsFinite(_memoryPercent.Value)
            ? (int)Math.Round(Math.Clamp(_memoryPercent.Value, 0, 100)) : -1;
        _lastPctInt = pctInt;
        _lastWarning = _memoryWarning;
        _lastTodos = _pendingTodos;
        _lastStyleKey = BuildStyleKey();

        _capsuleOuter.Visibility = style == CollapsedEntryStyle.MiniCapsule ? Visibility.Visible : Visibility.Collapsed;
        _handleBar.Visibility = style == CollapsedEntryStyle.EdgeHandle ? Visibility.Visible : Visibility.Collapsed;
        _zeroStrip.Visibility = style == CollapsedEntryStyle.ZeroPixel ? Visibility.Visible : Visibility.Collapsed;

        double pct = _memoryPercent.HasValue && double.IsFinite(_memoryPercent.Value) ? Math.Clamp(_memoryPercent.Value, 0, 100) : 0;
        Color memColor = _memoryPercent.HasValue ? MemoryPressure.ColorFor(pct, _dark) : DockThemeHelper.ParseColor("#34D399");
        var ringBrush = DockThemeHelper.FreezeBrush(memColor);
        var trackBrush = DockThemeHelper.FreezeBrush(_dark ? Color.FromArgb(40, 255, 255, 255) : Color.FromArgb(30, 15, 23, 42));
        var inkBrush = DockThemeHelper.Ink(_dark);
        var mutedBrush = DockThemeHelper.Muted(_dark);
        var hairBrush = DockThemeHelper.Hairline(_dark);

        string pctLabel = _memoryPercent.HasValue ? $"{pct:0}%" : "—";
        bool hasTodos = _pendingTodos > 0;
        string todoLabel = hasTodos ? _pendingTodos.ToString() : "✓";

        if (style == CollapsedEntryStyle.MiniCapsule)
        {
            _vLayout.Visibility = _isVerticalCapsule ? Visibility.Visible : Visibility.Collapsed;
            _hLayout.Visibility = _isVerticalCapsule ? Visibility.Collapsed : Visibility.Visible;
            _capsuleOuter.CornerRadius = new CornerRadius(_isVerticalCapsule ? 15 : 13);
            _capsuleInnerHighlight.CornerRadius = new CornerRadius(_isVerticalCapsule ? 14 : 12);

            _vGrip.Visibility = _hGrip.Visibility = settings.CapsuleLocked ? Visibility.Collapsed : Visibility.Visible;
            _vGrip.Background = _hGrip.Background = mutedBrush;
            _vSep.Background = _hSep.Background = hairBrush;

            _vRingBg.Stroke = _hRingBg.Stroke = trackBrush;
            _vRingArc.Stroke = _hRingArc.Stroke = ringBrush;
            _vRingArc.Data = BuildArcGeometry(pct, cx: 9, cy: 9, r: 7);
            _hRingArc.Data = BuildArcGeometry(pct, cx: 8, cy: 8, r: 6);

            _vMemText.Text = _hMemText.Text = pctLabel;
            _vMemText.Foreground = _hMemText.Foreground = _memoryWarning ? ringBrush : inkBrush;

            _vTodoDot.Visibility = _hTodoDot.Visibility = hasTodos ? Visibility.Visible : Visibility.Collapsed;
            _vTodoText.Text = _hTodoText.Text = todoLabel;
            _vTodoText.Foreground = _hTodoText.Foreground = hasTodos ? inkBrush : mutedBrush;

            // Refined translucent obsidian / frosted mica shell — warning uses crisp coral-red rim instead of harsh full-red block!
            _capsuleOuter.Background = DockThemeHelper.FreezeBrush(_dark
                ? Color.FromArgb(218, 24, 27, 37)
                : Color.FromArgb(228, 250, 251, 254));
            _capsuleOuter.BorderBrush = _memoryWarning
                ? DockThemeHelper.FreezeBrush(Color.FromArgb(210, 248, 113, 113))
                : DockThemeHelper.FreezeBrush(_dark ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(30, 15, 23, 42));
            _capsuleInnerHighlight.BorderBrush = _memoryWarning
                ? DockThemeHelper.FreezeBrush(Color.FromArgb(95, 254, 202, 202))
                : DockThemeHelper.FreezeBrush(_dark ? Color.FromArgb(44, 255, 255, 255) : Color.FromArgb(210, 255, 255, 255));

            string dragTip = settings.CapsuleLocked ? "已锁定位置（右键可解锁）" : "按住可拖到任意位置（侧边自动竖排）";
            _capsuleOuter.ToolTip = _memoryPercent.HasValue
                ? $"文件坞 · 内存 {pct:0}% · 今日待办 {_pendingTodos} 项\n单击就近展开 Dock · {dragTip} · 中键搜索"
                : $"文件坞 · 单击就近展开 Dock · {dragTip}";
        }
        else if (style == CollapsedEntryStyle.EdgeHandle)
        {
            _handleBar.Width = horiz ? 120 : 6;
            _handleBar.Height = horiz ? 6 : 92;
            _handleBar.Margin = new Thickness(horiz ? 8 : 2, horiz ? 2 : 8, horiz ? 8 : 2, horiz ? 2 : 8);
            if (_memoryWarning)
                _handleBar.Background = DockThemeHelper.FreezeBrush(Color.FromArgb(240, 239, 68, 68));
            else if (pct >= 65)
                _handleBar.Background = ringBrush;
            else
                _handleBar.Background = DockThemeHelper.FreezeBrush(_dark ? Color.FromArgb(180, 235, 240, 250) : Color.FromArgb(170, 50, 56, 68));
            _handleBar.ToolTip = _memoryPercent.HasValue ? $"文件坞 · 内存 {pct:0}%（碰边或点击唤出）" : "文件坞（碰边或点击唤出）";
        }
        else
        {
            var area = _shell.GetTargetScreenWorkAreaDips(this);
            _zeroStrip.Width = horiz ? Math.Max(220, area.Width * 0.45) : 4;
            _zeroStrip.Height = horiz ? 4 : Math.Max(200, area.Height * 0.45);
        }

        ApplyIdleOpacity();
        if (reposition) PositionSelf();
        UpdateEdgeTuck(tucked: !IsMouseOver && !_dragging);
    }

    private void UpdateEdgeTuck(bool tucked)
    {
        double tx = 0, ty = 0;
        if (tucked && !_dragging && _shell.Settings.ParsedCollapsedStyle == CollapsedEntryStyle.MiniCapsule && _shell.Settings.CapsuleEdgeTuck)
        {
            var area = GetCapsuleScreenWorkAreaDips();
            double w = ActualWidth > 1 ? ActualWidth : (_isVerticalCapsule ? VerticalCapsuleWidth : HorizontalCapsuleWidth);
            double h = ActualHeight > 1 ? ActualHeight : (_isVerticalCapsule ? VerticalCapsuleHeight : HorizontalCapsuleHeight);
            const double tuckPx = 4.0;
            if (area.Right - (Left + w) <= 14) tx = tuckPx;
            else if (Left - area.Left <= 14) tx = -tuckPx;
            else if (Top - area.Top <= 14) ty = -tuckPx;
            else if (area.Bottom - (Top + h) <= 14) ty = tuckPx;
        }
        if (App.IsSelfTest)
        {
            _tuckTransform.X = tx;
            _tuckTransform.Y = ty;
            return;
        }
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var dur = new Duration(TimeSpan.FromMilliseconds(120));
        _tuckTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(tx, dur) { EasingFunction = ease });
        _tuckTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(ty, dur) { EasingFunction = ease });
    }

    private void ApplyIdleOpacity()
    {
        if (IsMouseOver || _dragging) { Opacity = 1.0; return; }
        Opacity = _shell.Settings.ParsedCollapsedStyle switch
        {
            CollapsedEntryStyle.MiniCapsule => _memoryWarning ? 0.98 : 0.90,
            CollapsedEntryStyle.EdgeHandle => _memoryWarning ? 0.95 : 0.62,
            _ => 1.0
        };
    }

    internal Forms.Screen GetCapsuleScreen()
    {
        var screens = Forms.Screen.AllScreens;
        if (!string.IsNullOrWhiteSpace(_shell.Settings.CapsuleMonitorDevice))
        {
            var saved = screens.FirstOrDefault(s => s.DeviceName == _shell.Settings.CapsuleMonitorDevice);
            if (saved != null) return saved;
        }
        if (IsVisible)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero) return Forms.Screen.FromHandle(hwnd);
        }
        return _shell.GetTargetScreen();
    }

    internal Rect GetCapsuleScreenWorkAreaDips()
    {
        var screen = GetCapsuleScreen();
        var (scaleX, scaleY) = DockShellController.GetScreenDpiScale(screen, this);
        return MainWindow.ToDips(screen.WorkingArea, scaleX, scaleY);
    }

    internal DockEdge ComputeNearestEdge()
    {
        var area = GetCapsuleScreenWorkAreaDips();
        var s = _shell.Settings;
        double w = IsVisible && ActualWidth > 1 ? ActualWidth : (_isVerticalCapsule ? VerticalCapsuleWidth : HorizontalCapsuleWidth);
        double h = IsVisible && ActualHeight > 1 ? ActualHeight : (_isVerticalCapsule ? VerticalCapsuleHeight : HorizontalCapsuleHeight);

        double x, y;
        if (IsVisible && double.IsFinite(Left) && double.IsFinite(Top))
        {
            x = Left;
            y = Top;
        }
        else if (s.CapsuleLeft is double sx && s.CapsuleTop is double sy)
        {
            if ((sx < area.Left - 20 || sx > area.Right || sy < area.Top - 20 || sy > area.Bottom) &&
                s.CapsuleRelX is double rx && s.CapsuleRelY is double ry)
            {
                sx = area.Left + rx * Math.Max(0, area.Width - w);
                sy = area.Top + ry * Math.Max(0, area.Height - h);
            }
            x = Math.Clamp(sx, area.Left + 4, Math.Max(area.Left + 4, area.Right - w - 4));
            y = Math.Clamp(sy, area.Top + 4, Math.Max(area.Top + 4, area.Bottom - h - 4));
        }
        else
        {
            // Default initial Top-Right side safe zone -> Right edge
            x = Math.Max(area.Left + EdgeSnapMargin, area.Right - w - EdgeSnapMargin);
            y = Math.Min(Math.Max(area.Top + EdgeSnapMargin, area.Top + 48), Math.Max(area.Top + EdgeSnapMargin, area.Bottom - h - EdgeSnapMargin));
        }

        return ComputeNearestEdgeForPoint(new Point(x + w / 2, y + h / 2), area);
    }

    internal static DockEdge ComputeNearestEdgeForPoint(Point center, Rect area)
    {
        double dTop = Math.Max(0, center.Y - area.Top);
        double dBottom = Math.Max(0, area.Bottom - center.Y);
        double dLeft = Math.Max(0, center.X - area.Left);
        double dRight = Math.Max(0, area.Right - center.X);

        double min = dTop;
        DockEdge best = DockEdge.Top;
        if (dBottom < min) { min = dBottom; best = DockEdge.Bottom; }
        if (dLeft < min) { min = dLeft; best = DockEdge.Left; }
        if (dRight < min) { best = DockEdge.Right; }
        return best;
    }

    internal static Point ApplyMagneticSnap(Point desiredTopLeft, Size size, Rect area)
    {
        double maxX = Math.Max(area.Left + EdgeSnapMargin, area.Right - size.Width - EdgeSnapMargin);
        double maxY = Math.Max(area.Top + EdgeSnapMargin, area.Bottom - size.Height - EdgeSnapMargin);
        double x = Math.Clamp(desiredTopLeft.X, area.Left + EdgeSnapMargin, maxX);
        double y = Math.Clamp(desiredTopLeft.Y, area.Top + EdgeSnapMargin, maxY);

        if (x - area.Left <= EdgeSnapThreshold) x = area.Left + EdgeSnapMargin;
        else if (area.Right - (x + size.Width) <= EdgeSnapThreshold) x = maxX;

        if (y - area.Top <= EdgeSnapThreshold) y = area.Top + EdgeSnapMargin;
        else if (area.Bottom - (y + size.Height) <= EdgeSnapThreshold) y = maxY;

        return new Point(x, y);
    }

    internal void PlaceAtPreset(string preset)
    {
        var area = GetCapsuleScreenWorkAreaDips();
        bool wantVert = _shell.Settings.CapsuleOrientation == "Vertical" ||
            (_shell.Settings.CapsuleOrientation == "Auto" && preset is "TopRight" or "LeftCenter" or "RightCenter");
        _isVerticalCapsule = wantVert;
        double w = wantVert ? VerticalCapsuleWidth : HorizontalCapsuleWidth;
        double h = wantVert ? VerticalCapsuleHeight : HorizontalCapsuleHeight;
        double x, y;
        switch (preset)
        {
            case "TopCenter":
                x = area.Left + (area.Width - w) / 2;
                y = area.Top + 10;
                break;
            case "LeftCenter":
                x = area.Left + 8;
                y = area.Top + (area.Height - h) / 2;
                break;
            case "RightCenter":
                x = area.Right - w - 8;
                y = area.Top + (area.Height - h) / 2;
                break;
            case "BottomCenter":
                x = area.Left + (area.Width - w) / 2;
                y = area.Bottom - h - 10;
                break;
            default: // TopRight side safe zone (clear of window close buttons)
                x = area.Right - w - 8;
                y = area.Top + 48;
                break;
        }
        Left = Math.Clamp(x, area.Left + EdgeSnapMargin, Math.Max(area.Left + EdgeSnapMargin, area.Right - w - EdgeSnapMargin));
        Top = Math.Clamp(y, area.Top + EdgeSnapMargin, Math.Max(area.Top + EdgeSnapMargin, area.Bottom - h - EdgeSnapMargin));
        SaveCurrentCapsulePosition(area, w, h);
        RefreshVisuals(reposition: true);
        _shell.OnCapsulePositionChanged();
    }

    private void SaveCurrentCapsulePosition(Rect area, double w, double h)
    {
        var settings = _shell.Settings;
        settings.CapsuleLeft = Left;
        settings.CapsuleTop = Top;
        double availW = Math.Max(1, area.Width - w);
        double availH = Math.Max(1, area.Height - h);
        settings.CapsuleRelX = Math.Clamp((Left - area.Left) / availW, 0.0, 1.0);
        settings.CapsuleRelY = Math.Clamp((Top - area.Top) / availH, 0.0, 1.0);
        var screen = GetCapsuleScreen();
        settings.CapsuleMonitorDevice = screen.DeviceName;
        _shell.Owner.Persist();
    }

    internal void PositionSelf()
    {
        if (_closed) return;
        UpdateLayout();
        var settings = _shell.Settings;
        var style = settings.ParsedCollapsedStyle;
        double w = ActualWidth > 1 ? ActualWidth : (style == CollapsedEntryStyle.MiniCapsule ? (_isVerticalCapsule ? VerticalCapsuleWidth : HorizontalCapsuleWidth) : style == CollapsedEntryStyle.EdgeHandle ? (settings.IsHorizontal ? 136 : 10) : 260);
        double h = ActualHeight > 1 ? ActualHeight : (style == CollapsedEntryStyle.MiniCapsule ? (_isVerticalCapsule ? VerticalCapsuleHeight : HorizontalCapsuleHeight) : style == CollapsedEntryStyle.EdgeHandle ? (settings.IsHorizontal ? 10 : 108) : 4);

        if (style == CollapsedEntryStyle.MiniCapsule)
        {
            var area = GetCapsuleScreenWorkAreaDips();
            if (settings.CapsuleLeft is double sx && settings.CapsuleTop is double sy)
            {
                double maxX = Math.Max(area.Left + 4, area.Right - w - 4);
                double maxY = Math.Max(area.Top + 4, area.Bottom - h - 4);
                if ((sx < area.Left - 20 || sx > area.Right || sy < area.Top - 20 || sy > area.Bottom) &&
                    settings.CapsuleRelX is double rx && settings.CapsuleRelY is double ry)
                {
                    sx = area.Left + rx * Math.Max(0, area.Width - w);
                    sy = area.Top + ry * Math.Max(0, area.Height - h);
                }
                Left = Math.Clamp(sx, area.Left + 4, maxX);
                Top = Math.Clamp(sy, area.Top + 4, maxY);
                return;
            }
            // Default: sleek Top-Right side edge (below title bar - □ ✕)
            Left = Math.Max(area.Left + 8, area.Right - w - 8);
            Top = Math.Min(Math.Max(area.Top + 8, area.Top + 48), Math.Max(area.Top + 8, area.Bottom - h - 8));
        }
        else
        {
            var area = _shell.GetTargetScreenWorkAreaDips(this);
            var bounds = _shell.GetTargetScreenBoundsDips(this);
            var target = style == CollapsedEntryStyle.ZeroPixel ? bounds : area;
            switch (settings.ParsedEdge)
            {
                case DockEdge.Top:
                    Left = target.Left + (target.Width - w) / 2;
                    Top = target.Top;
                    break;
                case DockEdge.Left:
                    Left = target.Left;
                    Top = target.Top + (target.Height - h) / 2;
                    break;
                case DockEdge.Right:
                    Left = target.Right - w;
                    Top = target.Top + (target.Height - h) / 2;
                    break;
                default:
                    Left = target.Left + (target.Width - w) / 2;
                    Top = target.Bottom - h;
                    break;
            }
        }
    }

    internal void ShowEntry()
    {
        if (_closed || !_shell.IsDockCollapsed || _shell.DockBar?.IsVisible == true) return;
        RefreshVisuals(reposition: true);
        if (!IsVisible) Show();
        PositionSelf();
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero) NativeMethods.RaiseWithoutActivation(hwnd);
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        _hoverRevealTimer.Stop();
        if (_shell.Settings.ParsedCollapsedStyle == CollapsedEntryStyle.MiniCapsule)
        {
            if (_shell.Settings.CapsuleLocked)
            {
                _shell.RevealDockFromCollapsed(activate: true, fromCapsule: true);
                e.Handled = true;
                return;
            }
            _dragging = true;
            _moved = false;
            UpdateEdgeTuck(tucked: false);
            DockNative.GetCursorPos(out _dragStartCursorPx);
            _dragStartLeft = Left;
            _dragStartTop = Top;
            Opacity = 1.0;
            CaptureMouse();
            e.Handled = true;
        }
        else
        {
            _shell.RevealDockFromCollapsed(activate: true, fromCapsule: false);
            e.Handled = true;
        }
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        if (!DockNative.GetCursorPos(out var curPx)) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        double dx = (curPx.X - _dragStartCursorPx.X) / Math.Max(0.5, dpi.DpiScaleX);
        double dy = (curPx.Y - _dragStartCursorPx.Y) / Math.Max(0.5, dpi.DpiScaleY);
        if (Math.Abs(dx) + Math.Abs(dy) > 4) _moved = true;
        if (_moved)
        {
            Cursor = Cursors.SizeAll;
            var screens = Forms.Screen.AllScreens;
            int minPxX = screens.Min(s => s.Bounds.Left);
            int maxPxX = screens.Max(s => s.Bounds.Right);
            int minPxY = screens.Min(s => s.Bounds.Top);
            int maxPxY = screens.Max(s => s.Bounds.Bottom);
            double scaleX = Math.Max(0.5, dpi.DpiScaleX);
            double scaleY = Math.Max(0.5, dpi.DpiScaleY);
            double minL = minPxX / scaleX;
            double maxL = maxPxX / scaleX - ActualWidth;
            double minT = minPxY / scaleY;
            double maxT = maxPxY / scaleY - ActualHeight;
            Left = Math.Clamp(_dragStartLeft + dx, minL, Math.Max(minL, maxL));
            Top = Math.Clamp(_dragStartTop + dy, minT, Math.Max(minT, maxT));
        }
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        Cursor = Cursors.Hand;
        ReleaseMouseCapture();
        if (_moved)
        {
            DockNative.GetCursorPos(out var endPx);
            var screen = Forms.Screen.FromPoint(new System.Drawing.Point(endPx.X, endPx.Y));
            var (scaleX, scaleY) = DockShellController.GetScreenDpiScale(screen, this);
            var area = MainWindow.ToDips(screen.WorkingArea, scaleX, scaleY);
            var curDpi = VisualTreeHelper.GetDpi(this);
            double centerPxX = (Left + ActualWidth / 2) * Math.Max(0.5, curDpi.DpiScaleX);
            double centerPxY = (Top + ActualHeight / 2) * Math.Max(0.5, curDpi.DpiScaleY);
            var center = new Point(centerPxX / scaleX, centerPxY / scaleY);

            // Auto-morph orientation between vertical (on left/right side) and horizontal (on top/bottom)!
            bool nextVert = ShouldBeVertical(center, area, _shell.Settings.CapsuleOrientation);
            Size finalSize = nextVert ? new Size(VerticalCapsuleWidth, VerticalCapsuleHeight) : new Size(HorizontalCapsuleWidth, HorizontalCapsuleHeight);
            var desiredTopLeft = new Point(center.X - finalSize.Width / 2, center.Y - finalSize.Height / 2);
            var snapped = ApplyMagneticSnap(desiredTopLeft, finalSize, area);
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero &&
                (Math.Abs(curDpi.DpiScaleX - scaleX) > 0.01 || Math.Abs(curDpi.DpiScaleY - scaleY) > 0.01))
                NativeMethods.MoveWindowPhysical(hwnd, (int)Math.Round(snapped.X * scaleX), (int)Math.Round(snapped.Y * scaleY));
            else
            {
                Left = snapped.X;
                Top = snapped.Y;
            }
            _shell.Settings.CapsuleMonitorDevice = screen.DeviceName;
            SaveCurrentCapsulePosition(area, finalSize.Width, finalSize.Height);
            RefreshVisuals(reposition: true);
            _shell.OnCapsulePositionChanged();
        }
        else
        {
            _shell.RevealDockFromCollapsed(activate: true, fromCapsule: true);
        }
        ApplyIdleOpacity();
        e.Handled = true;
    }

    private void OpenContextMenu()
    {
        var menu = new ContextMenu();
        AddMenuItem(menu, "就近展开 Dock", () => _shell.RevealDockFromCollapsed(activate: true, fromCapsule: true));
        var pinDockItem = new MenuItem { Header = "固定置顶 Dock（显示在其他页面上方）", IsCheckable = true, IsChecked = _shell.Owner.IsPinned };
        pinDockItem.Click += (_, _) => _shell.TogglePinDockInPlace(fromCapsule: true);
        menu.Items.Add(pinDockItem);
        AddMenuItem(menu, "命令面板 (Ctrl+Alt+K)", () => _shell.OpenCommandPalette());
        AddMenuItem(menu, "打开工作台…", () => _shell.OpenStudio("look"));
        menu.Items.Add(new Separator());

        if (_shell.Settings.ParsedCollapsedStyle == CollapsedEntryStyle.MiniCapsule)
        {
            var presetMenu = new MenuItem { Header = "快速移动到" };
            foreach (var (key, label) in new[]
            {
                ("TopRight", "右上角（默认）"),
                ("TopCenter", "顶部居中"),
                ("LeftCenter", "左侧居中"),
                ("RightCenter", "右侧居中"),
                ("BottomCenter", "底部居中")
            })
            {
                string k = key;
                var pi = new MenuItem { Header = label };
                pi.Click += (_, _) => PlaceAtPreset(k);
                presetMenu.Items.Add(pi);
            }
            menu.Items.Add(presetMenu);

            var orientMenu = new MenuItem { Header = "胶囊方向" };
            foreach (var (key, label) in new[]
            {
                ("Auto", "自动（侧边竖排 / 顶底横排）"),
                ("Vertical", "始终竖排"),
                ("Horizontal", "始终横排")
            })
            {
                string k = key;
                var oi = new MenuItem { Header = label, IsCheckable = true, IsChecked = _shell.Settings.CapsuleOrientation == k };
                oi.Click += (_, _) =>
                {
                    _shell.Settings.CapsuleOrientation = k;
                    _shell.Owner.Persist();
                    RefreshVisuals(reposition: true);
                };
                orientMenu.Items.Add(oi);
            }
            menu.Items.Add(orientMenu);

            var tuckItem = new MenuItem { Header = "闲置时贴边轻隐藏", IsCheckable = true, IsChecked = _shell.Settings.CapsuleEdgeTuck };
            tuckItem.Click += (_, _) =>
            {
                _shell.Settings.CapsuleEdgeTuck = !_shell.Settings.CapsuleEdgeTuck;
                _shell.Owner.Persist();
                RefreshVisuals(reposition: false);
            };
            menu.Items.Add(tuckItem);

            var lockItem = new MenuItem { Header = "锁定胶囊位置（防误拖）", IsCheckable = true, IsChecked = _shell.Settings.CapsuleLocked };
            lockItem.Click += (_, _) =>
            {
                _shell.Settings.CapsuleLocked = !_shell.Settings.CapsuleLocked;
                _shell.Owner.Persist();
                RefreshVisuals(reposition: false);
            };
            menu.Items.Add(lockItem);

            var nearItem = new MenuItem { Header = "从胶囊最近边缘展开 Dock", IsCheckable = true, IsChecked = _shell.Settings.ExpandDockNearCapsule };
            nearItem.Click += (_, _) =>
            {
                _shell.Settings.ExpandDockNearCapsule = !_shell.Settings.ExpandDockNearCapsule;
                _shell.Owner.Persist();
            };
            menu.Items.Add(nearItem);
            menu.Items.Add(new Separator());
        }

        var styleMenu = new MenuItem { Header = "收起形态" };
        foreach (var (key, label) in new[] { ("MiniCapsule", "迷你胶囊（默认）"), ("EdgeHandle", "极细呼吸光条"), ("ZeroPixel", "零像素完全隐藏") })
        {
            var mi = new MenuItem { Header = label, IsCheckable = true, IsChecked = _shell.Settings.CollapsedStyle == key };
            mi.Click += (_, _) => _shell.SetCollapsedStyle(key);
            styleMenu.Items.Add(mi);
        }
        menu.Items.Add(styleMenu);
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "退出文件坞", () => _shell.Owner.Quit());
        menu.PlacementTarget = this;
        menu.IsOpen = true;
    }

    private static void AddMenuItem(ContextMenu menu, string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }

    private static Geometry BuildArcGeometry(double percent, double cx, double cy, double r)
    {
        double clamped = Math.Clamp(percent, 1, 99.9);
        double angle = clamped / 100.0 * 360.0;
        double rad = (angle - 90.0) * Math.PI / 180.0;
        double sx = cx, sy = cy - r;
        double ex = cx + r * Math.Cos(rad);
        double ey = cy + r * Math.Sin(rad);
        var fig = new PathFigure { StartPoint = new Point(sx, sy), IsClosed = false };
        fig.Segments.Add(new ArcSegment(new Point(ex, ey), new Size(r, r), 0, angle > 180, SweepDirection.Clockwise, true));
        var geo = new PathGeometry();
        geo.Figures.Add(fig);
        geo.Freeze();
        return geo;
    }
}
