using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace FileDockDemo.Features.DockShell;

internal enum DockItemKind
{
    PinToggle,
    PinnedApp,
    AppGroup,
    RunningApp,
    AppLauncher,
    FolderStack,
    MergedFolderStack,
    Clock,
    Planner,
    Performance,
    Control,
    Tools,
    Studio,
    RecycleBin
}

internal sealed class DockItemModel
{
    internal string Id { get; init; } = "";
    internal string ZoneId { get; init; } = "";
    internal string Label { get; init; } = "";
    internal DockItemKind Kind { get; init; }
    internal ApplicationEntry? AppEntry { get; init; }
    internal DockAppGroup? AppGroup { get; init; }
    internal IReadOnlyList<(string Name, ImageSource? Icon)>? GroupPreviewItems { get; init; }
    internal PinnedEntry? PinEntry { get; init; }
    internal RunningAppGroup? RunningGroup { get; init; }
    internal bool IsRunning => RunningGroup != null && RunningGroup.Windows.Count > 0;
    internal int BadgeCount { get; init; }
    internal string? SubBadgeText { get; init; }
    internal ImageSource? Icon { get; init; }
}

internal sealed partial class DockBarWindow : Window
{
    private readonly DockShellController _shell;
    private readonly Grid _canvasRoot = new();
    private readonly Border _glassPill;
    private readonly StackPanel _itemsPanel = new();
    private readonly StackPanel _appsZonePanel = new();
    private readonly ScrollViewer _appsScrollViewer;
    private readonly StackPanel _appsPanel = new();
    private readonly Border _scrollPrevBtn;
    private readonly Border _scrollNextBtn;
    private readonly TextBlock _scrollPrevText;
    private readonly TextBlock _scrollNextText;
    private readonly Popup _tooltipPopup;
    private readonly Border _tooltipBorder;
    private readonly TextBlock _tooltipText;
    private readonly List<DockTileSlot> _slots = [];
    private readonly List<DockZoneVisual> _zoneVisuals = [];
    private readonly DispatcherTimer _previewDelayTimer;
    private readonly DispatcherTimer _autoHideAfterRevealTimer;
    private readonly DispatcherTimer _longPressTimer;

    // Live docklet elements
    private TextBlock? _clockTimeText;
    private TextBlock? _clockDayText;
    private Border? _cpuBar;
    private Border? _gpuBar;
    private Border? _memBar;
    private TextBlock? _trashGlyph;

    private bool _dark;
    private double _effectiveIconSize = 46;
    private bool _appsOverflow;
    private double _appsScrollOffsetOrigin;
    private double? _mouseAxisInPanel;
    private double? _lastEvaluatedAxis;
    private bool _renderingHooked;
    private DockTileSlot? _hoveredSlot;
    private string? _activePopoverItemId;
    private string _lastBuildSignature = "";
    private string _lastClockText = "";
    private int _lastCpuBarInt = -1, _lastGpuBarInt = -1, _lastMemBarInt = -1;
    private long _lastTrashQueryTick;
    private volatile bool _recycleBinEmpty = true;
    private int _asyncRefreshRunning;
    private int _zoneDividerCount;
    private string? _pressZoneId;
    private string? _pressItemId;
    private Point _pressOrigin;
    private bool _isDraggingZone;
    private bool _dragSuppressedClick;
    private bool _pendingRebuildAfterDrag;
    private bool _suppressCaptureCancel;
    private string? _dragSourceZoneId;
    private string? _dragSourceItemId;
    private string? _dragTargetZoneId;
    private string? _dragTargetItemId;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _dirExistsCache = new(StringComparer.OrdinalIgnoreCase);
    private bool _closed;

    // Magnification headroom around the pill so zoomed icons never clip
    private const double ZoomHeadroom = 36;
    private const double PillPad = 8;
    private const double ZonePad = 3;
    private const double ItemGap = 6;
    private const double ScrollArrowThickness = 18;
    private const double DragStartDistance = 8;
    internal const double ComfortIconFloor = 38;

    internal double EffectiveIconSize => _effectiveIconSize;
    internal int SlotCount => _slots.Count;
    internal bool IsAppsScrollable => _appsOverflow;
    internal IReadOnlyList<string> VisibleZoneOrderForTest => _zoneVisuals.Select(z => z.ZoneId).ToArray();
    internal IReadOnlyList<string> SlotIdsForTest => _slots.Select(s => s.Model.Id).ToArray();
    internal IReadOnlyList<string> GetZoneSlotIdsForTest(string zoneId) =>
        _slots.Where(s => string.Equals(s.ZoneId, zoneId, StringComparison.OrdinalIgnoreCase)).Select(s => s.Model.Id).ToArray();
    internal int ZoneDividerCountForTest => _zoneDividerCount;

    private sealed class DockZoneVisual
    {
        internal string ZoneId { get; init; } = "";
        internal Border Box { get; init; } = null!;
        internal double StaticStart { get; set; }
        internal double StaticEnd { get; set; }
    }

    private sealed class DockTileSlot
    {
        internal DockItemModel Model { get; init; } = null!;
        internal string ZoneId { get; init; } = "";
        internal Grid Container { get; init; } = null!;
        internal Border Tile { get; init; } = null!;
        internal ScaleTransform Scale { get; init; } = null!;
        internal TranslateTransform HoverLift { get; init; } = null!;
        internal TranslateTransform Bounce { get; init; } = null!;
        internal bool InScrollZone { get; init; }
        internal double StaticCenter { get; set; }
        internal double CurrentScale { get; set; } = 1.0;
        internal double TargetScale { get; set; } = 1.0;
    }

    internal DockBarWindow(DockShellController shell)
    {
        _shell = shell;
        Title = "文件坞 Dock";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        AllowDrop = true;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        FontFamily = new FontFamily("Segoe UI Variable, Microsoft YaHei UI, Segoe UI");

        _appsScrollViewer = new ScrollViewer
        {
            Content = _appsPanel,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            CanContentScroll = false,
            Focusable = false,
            PanningMode = PanningMode.Both
        };
        _appsScrollViewer.ScrollChanged += (_, _) => UpdateScrollButtonVisuals();

        _scrollPrevText = new TextBlock { FontSize = 10, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _scrollNextText = new TextBlock { FontSize = 10, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _scrollPrevBtn = MakeScrollMicroButton(_scrollPrevText, () => ScrollAppsBy(-1));
        _scrollNextBtn = MakeScrollMicroButton(_scrollNextText, () => ScrollAppsBy(1));

        _appsZonePanel.Children.Add(_scrollPrevBtn);
        _appsZonePanel.Children.Add(_appsScrollViewer);
        _appsZonePanel.Children.Add(_scrollNextBtn);

        _glassPill = new Border
        {
            CornerRadius = new CornerRadius(20),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(PillPad),
            ClipToBounds = false,
            Child = _itemsPanel
        };
        _glassPill.PreviewMouseWheel += OnDockMouseWheel;

        _tooltipText = new TextBlock { FontSize = 11.5, FontWeight = FontWeights.Medium };
        _tooltipBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 5, 10, 5),
            IsHitTestVisible = false,
            Child = _tooltipText
        };
        _tooltipPopup = new Popup
        {
            AllowsTransparency = true,
            StaysOpen = true,
            IsHitTestVisible = false,
            Focusable = false,
            PopupAnimation = PopupAnimation.None,
            Placement = PlacementMode.Custom,
            CustomPopupPlacementCallback = PlaceTooltipPopup,
            Child = _tooltipBorder
        };
        _tooltipPopup.Opened += (_, _) =>
        {
            if (PresentationSource.FromVisual(_tooltipBorder) is HwndSource src && src.Handle != IntPtr.Zero)
                DockNative.MakeClickThrough(src.Handle);
        };

        // Keep ONLY _glassPill in _canvasRoot so DockBarWindow size NEVER mutates during hover!
        _canvasRoot.Children.Add(_glassPill);
        Content = _canvasRoot;

        _previewDelayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(360) };
        _previewDelayTimer.Tick += (_, _) =>
        {
            _previewDelayTimer.Stop();
            if (_hoveredSlot?.Model is { IsRunning: true } m && string.IsNullOrEmpty(_activePopoverItemId))
                _shell.ShowWindowPreview(m.Label, m.RunningGroup!.Windows, GetSlotScreenRect(_hoveredSlot));
        };

        _autoHideAfterRevealTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(380) };
        _autoHideAfterRevealTimer.Tick += (_, _) =>
        {
            _autoHideAfterRevealTimer.Stop();
            if (!_isDraggingZone && !IsMouseOver && !_shell.HasOpenPopover && !_shell.IsWindowPreviewHovered)
                _shell.OnDockMouseLeaveCheck();
        };

        _longPressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        _longPressTimer.Tick += (_, _) => OnLongPressTimerTick();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            NativeMethods.HideFromTaskSwitcher(hwnd);
            DockNative.ApplyCleanFramelessDwm(hwnd);
            NativeMethods.SetWindowDisplayAffinity(hwnd, 0);
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                FinishZoneDrag(commit: false);
                HideTooltip();
            }
        };
        Deactivated += (_, _) => FinishZoneDrag(commit: false);
        DpiChanged += (_, _) =>
        {
            if (!_closed && IsVisible) PositionSelf();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            FinishZoneDrag(commit: false);
            _longPressTimer.Stop();
            _previewDelayTimer.Stop();
            _autoHideAfterRevealTimer.Stop();
            HideTooltip();
            UnhookRendering();
        };

        PreviewMouseMove += OnDockMouseMove;
        PreviewMouseLeftButtonUp += OnDockPreviewMouseLeftButtonUp;
        PreviewMouseRightButtonDown += OnDockPreviewMouseRightButtonDown;
        LostMouseCapture += OnDockLostMouseCapture;
        MouseEnter += (_, _) => _autoHideAfterRevealTimer.Stop();
        MouseLeave += OnDockMouseLeave;
        DragOver += OnDockDragOver;
        Drop += OnDockDrop;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
            {
                _shell.OpenCommandPalette();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                if (_isDraggingZone)
                {
                    FinishZoneDrag(commit: false);
                    e.Handled = true;
                    return;
                }
                _shell.CloseActivePopover();
                e.Handled = true;
            }
        };
    }

    private Border MakeScrollMicroButton(TextBlock label, Action onClick)
    {
        var b = new Border
        {
            CornerRadius = new CornerRadius(7),
            Cursor = Cursors.Hand,
            Visibility = Visibility.Collapsed,
            Child = label
        };
        b.MouseEnter += (_, _) => b.Background = DockThemeHelper.TileHover(_dark);
        b.MouseLeave += (_, _) => b.Background = DockThemeHelper.TileBg(_dark);
        b.MouseLeftButtonUp += (_, e) => { e.Handled = true; onClick(); };
        return b;
    }

    private void ScrollAppsBy(int direction)
    {
        if (!_appsOverflow) return;
        double delta = (_effectiveIconSize + ItemGap) * 2.2 * direction;
        if (_shell.IsEffectiveHorizontal)
            _appsScrollViewer.ScrollToHorizontalOffset(Math.Clamp(_appsScrollViewer.HorizontalOffset + delta, 0, _appsScrollViewer.ScrollableWidth));
        else
            _appsScrollViewer.ScrollToVerticalOffset(Math.Clamp(_appsScrollViewer.VerticalOffset + delta, 0, _appsScrollViewer.ScrollableHeight));
        UpdateScrollButtonVisuals();
    }

    private void OnDockMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_appsOverflow) return;
        e.Handled = true;
        int dir = e.Delta > 0 ? -1 : 1;
        double step = (_effectiveIconSize + ItemGap) * 1.45 * dir;
        if (_shell.IsEffectiveHorizontal)
            _appsScrollViewer.ScrollToHorizontalOffset(Math.Clamp(_appsScrollViewer.HorizontalOffset + step, 0, _appsScrollViewer.ScrollableWidth));
        else
            _appsScrollViewer.ScrollToVerticalOffset(Math.Clamp(_appsScrollViewer.VerticalOffset + step, 0, _appsScrollViewer.ScrollableHeight));
        UpdateScrollButtonVisuals();
    }

    private void UpdateScrollButtonVisuals()
    {
        if (!_appsOverflow)
        {
            _scrollPrevBtn.Visibility = Visibility.Collapsed;
            _scrollNextBtn.Visibility = Visibility.Collapsed;
            return;
        }
        bool horiz = _shell.IsEffectiveHorizontal;
        double offset = horiz ? _appsScrollViewer.HorizontalOffset : _appsScrollViewer.VerticalOffset;
        double max = horiz ? _appsScrollViewer.ScrollableWidth : _appsScrollViewer.ScrollableHeight;
        _scrollPrevBtn.Visibility = Visibility.Visible;
        _scrollNextBtn.Visibility = Visibility.Visible;
        _scrollPrevBtn.Opacity = offset > 1.0 ? 0.95 : 0.28;
        _scrollNextBtn.Opacity = offset < max - 1.0 ? 0.95 : 0.28;
    }

    internal void ApplyTheme(bool dark)
    {
        _dark = dark;
        _glassPill.Background = DockThemeHelper.GlassShell(dark, _shell.Owner.State.EmptyAreaTransparency);
        _glassPill.BorderBrush = DockThemeHelper.GlassBorder(dark);
        _tooltipBorder.Background = DockThemeHelper.GlassSolid(dark);
        _tooltipBorder.BorderBrush = DockThemeHelper.GlassBorder(dark);
        _tooltipText.Foreground = DockThemeHelper.Ink(dark);
        _scrollPrevBtn.Background = _scrollNextBtn.Background = DockThemeHelper.TileBg(dark);
        _scrollPrevText.Foreground = _scrollNextText.Foreground = DockThemeHelper.Ink(dark);
        _lastBuildSignature = "";
        RebuildItems(force: true);
    }

    internal void SetActivePopoverItem(string? itemId)
    {
        _activePopoverItemId = itemId;
        foreach (var slot in _slots)
        {
            bool active = itemId != null && slot.Model.Id == itemId;
            slot.Tile.BorderThickness = new Thickness(active ? 2 : 0.75);
            slot.Tile.BorderBrush = active
                ? DockThemeHelper.Accent(_dark)
                : DockThemeHelper.FreezeBrush(Color.FromArgb(65, 255, 255, 255));
        }
    }

    internal void UpdateClockVisual()
    {
        if (_clockTimeText == null) return;
        string now = DateTime.Now.ToString("HH:mm");
        if (now == _lastClockText) return;
        _lastClockText = now;
        _clockTimeText.Text = now;
        if (_clockDayText != null) _clockDayText.Text = "周" + "日一二三四五六"[(int)DateTime.Now.DayOfWeek];
    }

    internal void UpdatePerformanceBars(double? cpu, double? gpu, double? mem)
    {
        if (_cpuBar == null && _gpuBar == null && _memBar == null) return;
        int ci = (int)Math.Round(Math.Clamp(cpu ?? 18, 0, 100));
        int gi = (int)Math.Round(Math.Clamp(gpu ?? 22, 0, 100));
        int mi = (int)Math.Round(Math.Clamp(mem ?? 45, 0, 100));
        if (ci == _lastCpuBarInt && gi == _lastGpuBarInt && mi == _lastMemBarInt) return;
        _lastCpuBarInt = ci; _lastGpuBarInt = gi; _lastMemBarInt = mi;

        double maxH = Math.Max(18, _effectiveIconSize * 0.58);
        if (_cpuBar != null) _cpuBar.Height = Math.Max(3, maxH * Math.Clamp(ci / 100.0, 0.08, 1.0));
        if (_gpuBar != null) _gpuBar.Height = Math.Max(3, maxH * Math.Clamp(gi / 100.0, 0.08, 1.0));
        if (_memBar != null)
        {
            _memBar.Height = Math.Max(3, maxH * Math.Clamp(mi / 100.0, 0.08, 1.0));
            _memBar.Background = DockThemeHelper.FreezeBrush(MemoryPressure.ColorFor(mi, true));
        }
    }

    private bool IsCachedDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (_dirExistsCache.TryGetValue(path, out bool isDir)) return isDir;
        return string.IsNullOrEmpty(System.IO.Path.GetExtension(path));
    }

    private void ApplyRecycleBinOpacity()
    {
        if (_trashGlyph != null) _trashGlyph.Opacity = _recycleBinEmpty ? 0.65 : 1.0;
    }

    internal void UpdateRecycleBinVisual(bool force = false)
    {
        ApplyRecycleBinOpacity();
        if (force) TriggerAsyncDataRefresh(forceTrash: true);
    }

    private static string GetFolderInitial(string label)
    {
        if (string.IsNullOrWhiteSpace(label)) return "";
        string t = label.Trim();
        return t[0] > 127 ? t[..1] : (t.Length >= 2 ? t[..2].ToUpperInvariant() : t.ToUpperInvariant());
    }

    private void SyncGlassPillSize()
    {
        _glassPill.Width = double.NaN;
        _glassPill.Height = double.NaN;
    }

    internal void PositionSelf()
    {
        if (_closed) return;
        UpdateLayout();
        var screen = _shell.GetEffectiveDockScreen();
        var (scaleX, scaleY) = DockShellController.GetScreenDpiScale(screen, this);
        var area = MainWindow.ToDips(screen.WorkingArea, scaleX, scaleY);
        double w = ActualWidth > 1 ? ActualWidth : DesiredSize.Width;
        double h = ActualHeight > 1 ? ActualHeight : DesiredSize.Height;
        double left, top;
        switch (_shell.EffectiveDockEdge)
        {
            case DockEdge.Top:
                left = area.Left + (area.Width - w) / 2;
                top = area.Top + 4;
                break;
            case DockEdge.Left:
                left = area.Left + 4;
                top = area.Top + (area.Height - h) / 2;
                break;
            case DockEdge.Right:
                left = area.Right - w - 4;
                top = area.Top + (area.Height - h) / 2;
                break;
            default:
                left = area.Left + (area.Width - w) / 2;
                top = area.Bottom - h - 4;
                break;
        }
        var currentDpi = VisualTreeHelper.GetDpi(this);
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero &&
            (Math.Abs(currentDpi.DpiScaleX - scaleX) > 0.01 || Math.Abs(currentDpi.DpiScaleY - scaleY) > 0.01))
        {
            // Moving across mixed-DPI monitors via WPF Left/Top scales by the old monitor's DPI;
            // position in target physical pixels so Windows delivers WM_DPICHANGED cleanly.
            NativeMethods.MoveWindowPhysical(hwnd, (int)Math.Round(left * scaleX), (int)Math.Round(top * scaleY));
        }
        else
        {
            Left = left;
            Top = top;
        }
    }

    internal Rect GetPillScreenRectDips()
    {
        if (!IsVisible) return new Rect(Left, Top, ActualWidth, ActualHeight);
        try
        {
            var pt = _glassPill.TranslatePoint(new Point(0, 0), this);
            return new Rect(Left + pt.X, Top + pt.Y, _glassPill.ActualWidth, _glassPill.ActualHeight);
        }
        catch { return new Rect(Left, Top, ActualWidth, ActualHeight); }
    }

    internal Rect EstimatePillScreenRectDips(DockEdge edge, Rect workArea)
    {
        bool targetHoriz = edge is DockEdge.Bottom or DockEdge.Top;
        double s = Math.Clamp(_effectiveIconSize > 1 ? _effectiveIconSize : _shell.Settings.IconSize, 32, 72);
        double thickness = s + PillPad * 2 + ZonePad * 2 + 4;
        double maxLen = Math.Max(200, (targetHoriz ? workArea.Width : workArea.Height) - 36);

        double len;
        if (IsVisible && _shell.IsEffectiveHorizontal == targetHoriz)
        {
            double actual = targetHoriz ? _glassPill.ActualWidth : _glassPill.ActualHeight;
            len = actual > 40 ? actual : Math.Min(maxLen, Math.Max(220, Math.Max(10, _slots.Count) * (s + ItemGap) + 40));
        }
        else
        {
            int count = _slots.Count > 0 ? _slots.Count : 14;
            len = Math.Min(maxLen, Math.Max(220, count * (s + ItemGap) + 40));
        }

        return edge switch
        {
            DockEdge.Top => new Rect(workArea.Left + (workArea.Width - len) / 2, workArea.Top + 4, len, thickness),
            DockEdge.Left => new Rect(workArea.Left + 4, workArea.Top + (workArea.Height - len) / 2, thickness, len),
            DockEdge.Right => new Rect(workArea.Right - thickness - 4, workArea.Top + (workArea.Height - len) / 2, thickness, len),
            _ => new Rect(workArea.Left + (workArea.Width - len) / 2, workArea.Bottom - thickness - 4, len, thickness)
        };
    }

    internal Rect GetItemScreenRectDips(string itemId)
    {
        var slot = _slots.FirstOrDefault(s => s.Model.Id == itemId);
        return slot != null ? GetSlotScreenRect(slot) : GetPillScreenRectDips();
    }

    private Rect GetSlotScreenRect(DockTileSlot slot)
    {
        try
        {
            var pt = slot.Container.TranslatePoint(new Point(0, 0), this);
            return new Rect(Left + pt.X, Top + pt.Y, slot.Container.ActualWidth, slot.Container.ActualHeight);
        }
        catch { return GetPillScreenRectDips(); }
    }

}
