using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using FileDockDemo.Features.DockShell.Popovers;
using FileDockDemo.Features.Planner;
using Forms = System.Windows.Forms;

namespace FileDockDemo.Features.DockShell;

// Central orchestrator for FileDock 2.0 (DockBar + 3 Collapsed Styles + Lazy Popovers/Studio/Palette + Idle Memory Trim).
internal sealed class DockShellController : IDisposable
{
    internal MainWindow Owner { get; }
    internal DockSettings Settings => Owner.State.Dock;
    internal RunningWindowTracker WindowTracker { get; } = new();

    private DockBarWindow? _dockBar;
    private CollapsedEntryWindow? _collapsedEntry;
    private DockPopoverWindow? _popover;
    private WindowPreviewPopup? _windowPreview;
    private StudioWindow? _studio;
    private CommandPaletteWindow? _palette;
    private Window? _toastWindow;
    private TextBlock? _toastText;
    private DispatcherTimer? _toastTimer;
    private DispatcherTimer? _clockTimer;
    private DispatcherTimer? _presenceTimer;
    private DispatcherTimer? _idleTrimTimer;

    private bool _started;
    private bool _dockCollapsed;
    private bool _manualDismissed;
    private bool _tempRevealed;
    private bool _captureHidden;
    private bool _disposed;
    private readonly Dictionary<FrameworkElement, (object Host, Action Release)> _hostedViews = new();

    internal void ClaimHostedView(object host, FrameworkElement element, Action release)
    {
        if (_hostedViews.TryGetValue(element, out var current) && !ReferenceEquals(current.Host, host))
        {
            _hostedViews.Remove(element);
            try { current.Release(); } catch { }
        }
        _hostedViews[element] = (host, release);
    }

    internal void ReleaseHostedView(object host, FrameworkElement element)
    {
        if (_hostedViews.TryGetValue(element, out var current) && ReferenceEquals(current.Host, host))
            _hostedViews.Remove(element);
    }
    private bool _dockRefreshQueued;
    private bool _dockDirty = true;
    private DockEdge? _overrideRevealEdge;
    private Forms.Screen? _overrideRevealScreen;

    internal DockEdge EffectiveDockEdge => _overrideRevealEdge ?? Settings.ParsedEdge;
    internal bool IsEffectiveHorizontal => EffectiveDockEdge is DockEdge.Bottom or DockEdge.Top;

    internal double? LastCpuPercent { get; private set; }
    internal double? LastGpuPercent { get; private set; }
    internal double? LastMemoryPercent { get; private set; }
    internal event Action<PerformanceSnapshot>? PerformanceUpdated;

    internal bool IsActive => _started && !_disposed && Settings.Enabled;
    internal bool IsDockCollapsed => _dockCollapsed;
    internal bool HasOpenPopover => _popover?.IsVisible == true;
    internal bool IsWindowPreviewHovered => _windowPreview?.IsVisible == true && _windowPreview.IsMouseOver;
    internal bool IsDialogOpen => Owner.IsInDialogScope;
    internal DockBarWindow? DockBar => _dockBar;
    internal CollapsedEntryWindow? CollapsedEntry => _collapsedEntry;
    internal DockPopoverWindow? PopoverWindow => _popover;
    internal StudioWindow? Studio => _studio;
    internal CommandPaletteWindow? Palette => _palette;

    internal DockShellController(MainWindow owner)
    {
        Owner = owner;
    }

    internal void Start()
    {
        if (_started || _disposed || !Settings.Enabled) return;
        _started = true;

        // Only allocate lightweight primary surfaces at startup.
        // Popover, WindowPreview, Studio and CommandPalette are lazily created on first demand
        // and released automatically after idle collapse to keep memory footprint minimal.
        _dockBar = new DockBarWindow(this);
        _collapsedEntry = new CollapsedEntryWindow(this);
        _dockBar.ApplyTheme(Owner.IsDarkTheme);
        _collapsedEntry.ApplyTheme(Owner.IsDarkTheme);

        if (!App.IsSelfTest)
        {
            _clockTimer = new DispatcherTimer(DispatcherPriority.Background);
            _clockTimer.Tick += (_, _) =>
            {
                if (_disposed || Owner.MemoryPaused || Owner.IsQuitting) { _clockTimer.Stop(); return; }
                if (_dockBar is { IsVisible: true })
                {
                    _dockBar.UpdateClockVisual();
                    ScheduleNextMinuteClockTick();
                }
                else
                {
                    _clockTimer.Stop();
                }
            };

            _presenceTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(400) };
            _presenceTimer.Tick += (_, _) => { _presenceTimer.Stop(); ReconcileDockPresence(); };

            _idleTrimTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(15) };
            _idleTrimTimer.Tick += (_, _) => { _idleTrimTimer.Stop(); PerformIdleTrim(); };

            if (!Owner.IsPinned && Settings.ParsedCollapsedStyle == CollapsedEntryStyle.MiniCapsule && Settings.ExpandDockNearCapsule)
            {
                var (initEdge, initScreen) = ResolveAutoPresenceTarget();
                ApplyEffectiveTarget(initEdge, initScreen);
            }
            ShowDock(topmost: Owner.IsPinned);
            _dockBar.TriggerAsyncDataRefresh(forceTrash: true);
            QueuePresenceCheck();
            Owner.UpdateMemoryPollingCadence();
        }
    }

    private void ScheduleNextMinuteClockTick()
    {
        if (_clockTimer == null || _disposed || App.IsSelfTest || _dockBar?.IsVisible != true) return;
        var now = DateTime.Now;
        int ms = Math.Max(1000, (60 - now.Second) * 1000 - now.Millisecond + 150);
        _clockTimer.Interval = TimeSpan.FromMilliseconds(ms);
        if (!_clockTimer.IsEnabled) _clockTimer.Start();
    }

    private void ScheduleIdleTrim()
    {
        if (_idleTrimTimer == null || _disposed || App.IsSelfTest) return;
        _idleTrimTimer.Stop();
        _idleTrimTimer.Start();
    }

    private void CancelIdleTrim() => _idleTrimTimer?.Stop();

    internal void PerformIdleTrim()
    {
        if (_disposed || App.IsSelfTest || HasOpenPopover || _studio?.IsVisible == true || _palette?.IsVisible == true)
            return;

        // Release closed/hidden auxiliary WPF windows so their HWND and D3D/layered surfaces return to OS.
        if (_popover is { IsVisible: false })
        {
            try { _popover.Close(); } catch { }
            _popover = null;
        }
        if (_windowPreview is { IsVisible: false })
        {
            try { _windowPreview.Close(); } catch { }
            _windowPreview = null;
        }
        if (_studio is { IsVisible: false })
        {
            try { _studio.ForceClose(); } catch { }
            _studio = null;
        }
        if (_palette is { IsVisible: false })
        {
            try { _palette.Close(); } catch { }
            _palette = null;
        }
        if (_toastWindow is { IsVisible: false })
        {
            _toastTimer?.Stop();
            try { _toastWindow.Close(); } catch { }
            _toastWindow = null;
            _toastText = null;
        }

        WindowTracker.TrimCache();
        ImageLoader.InvalidateThumbnails();
        // Use non-blocking optimized GC instead of TrimOwnWorkingSet: evicting live WPF pages causes page-fault lag on next click!
        GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
    }

    private DockPopoverWindow EnsurePopover()
    {
        if (_popover == null)
        {
            var created = new DockPopoverWindow(this);
            created.Closed += (_, _) => { if (ReferenceEquals(_popover, created)) _popover = null; };
            created.ApplyTheme(Owner.IsDarkTheme);
            _popover = created;
        }
        return _popover;
    }

    private WindowPreviewPopup EnsureWindowPreview()
    {
        if (_windowPreview == null)
        {
            var created = new WindowPreviewPopup(this);
            created.Closed += (_, _) => { if (ReferenceEquals(_windowPreview, created)) _windowPreview = null; };
            created.ApplyTheme(Owner.IsDarkTheme);
            _windowPreview = created;
        }
        return _windowPreview;
    }

    internal StudioWindow EnsureStudio()
    {
        if (_studio == null || _studio.IsClosed)
        {
            var created = new StudioWindow(this);
            created.Closed += (_, _) => { if (ReferenceEquals(_studio, created)) _studio = null; };
            created.ApplyTheme(Owner.IsDarkTheme);
            _studio = created;
        }
        return _studio;
    }

    internal CommandPaletteWindow EnsurePalette()
    {
        if (_palette == null)
        {
            var created = new CommandPaletteWindow(this);
            created.Closed += (_, _) => { if (ReferenceEquals(_palette, created)) _palette = null; };
            created.ApplyTheme(Owner.IsDarkTheme);
            _palette = created;
        }
        return _palette;
    }

    internal void NotifyPerformanceSnapshot(PerformanceSnapshot snap)
    {
        LastCpuPercent = snap.CpuLoad;
        LastGpuPercent = snap.GpuLoad;
        if (snap.MemoryTotal > 0)
            LastMemoryPercent = Math.Clamp(snap.MemoryUsed * 100.0 / snap.MemoryTotal, 0, 100);
        if (_dockBar is { IsVisible: true })
            _dockBar.UpdatePerformanceBars(LastCpuPercent, LastGpuPercent, LastMemoryPercent);
        if (_collapsedEntry is { IsVisible: true })
            _collapsedEntry.UpdateState(LastMemoryPercent, GetPendingTodayTodoCount());
        PerformanceUpdated?.Invoke(snap);
    }

    internal void NotifyMemoryPercent(double? percent)
    {
        LastMemoryPercent = percent;
        if (_collapsedEntry is { IsVisible: true })
            _collapsedEntry.UpdateState(percent, GetPendingTodayTodoCount());
        if (_dockBar is { IsVisible: true })
            _dockBar.UpdatePerformanceBars(LastCpuPercent, LastGpuPercent, LastMemoryPercent);
    }

    internal void SetDockPerformanceSampling(bool active) => Owner.SetDockPopoverPerformanceActive(active);

    internal void ApplyTheme(bool dark)
    {
        _dockBar?.ApplyTheme(dark);
        _collapsedEntry?.ApplyTheme(dark);
        _popover?.ApplyTheme(dark);
        _windowPreview?.ApplyTheme(dark);
        _studio?.ApplyTheme(dark);
        _palette?.ApplyTheme(dark);
    }

    internal void ApplySettingsChange()
    {
        Settings.Normalize();
        Owner.Persist();
        _dockDirty = true;
        if (_dockBar is { IsVisible: true } || App.IsSelfTest)
        {
            _dockBar?.RebuildItems(force: true);
            _dockDirty = false;
        }
        _collapsedEntry?.RefreshVisuals(reposition: true);
        if (HasOpenPopover && _popover?.ActiveItemId is string id && _dockBar != null)
            _popover.Reposition(_dockBar.GetItemScreenRectDips(id));
        Owner.UpdateMemoryPollingCadence();
    }

    internal void SetCollapsedStyle(string style)
    {
        Settings.CollapsedStyle = style;
        Settings.Normalize();
        Owner.Persist();
        _collapsedEntry?.RefreshVisuals(reposition: true);
        Owner.UpdateMemoryPollingCadence();
    }

    internal void QueueDockRefresh()
    {
        if (_disposed || !_started) return;
        _dockDirty = true;
        // Skip expensive window enumeration & visual rebuilds while Dock is collapsed!
        if (_dockCollapsed || _dockBar?.IsVisible != true)
        {
            if (_collapsedEntry is { IsVisible: true })
                _collapsedEntry.UpdateState(LastMemoryPercent, GetPendingTodayTodoCount());
            return;
        }
        if (_dockRefreshQueued) return;
        _dockRefreshQueued = true;
        Owner.Dispatcher.BeginInvoke(() =>
        {
            _dockRefreshQueued = false;
            if (_disposed || !_started || _dockCollapsed || _dockBar?.IsVisible != true) return;
            _dockBar.RebuildItems();
            _dockBar.TriggerAsyncDataRefresh();
            _dockDirty = false;
        }, DispatcherPriority.Background);
    }

    internal void QueuePresenceCheck()
    {
        if (_disposed || !_started || App.IsSelfTest || _presenceTimer == null) return;
        if (!_presenceTimer.IsEnabled) _presenceTimer.Start();
    }

    internal (DockEdge Edge, Forms.Screen Screen) ResolveAutoPresenceTarget()
    {
        if (Settings.ParsedCollapsedStyle == CollapsedEntryStyle.MiniCapsule &&
            Settings.ExpandDockNearCapsule &&
            _collapsedEntry != null)
        {
            return (_collapsedEntry.ComputeNearestEdge(), _collapsedEntry.GetCapsuleScreen());
        }
        return (Settings.ParsedEdge, GetTargetScreen());
    }

    private void ApplyEffectiveTarget(DockEdge targetEdge, Forms.Screen targetScreen)
    {
        bool matchDefault = targetEdge == Settings.ParsedEdge &&
                            string.Equals(targetScreen.DeviceName, GetTargetScreen().DeviceName, StringComparison.OrdinalIgnoreCase);
        DockEdge? nextEdge = matchDefault ? null : targetEdge;
        Forms.Screen? nextScreen = matchDefault ? null : targetScreen;
        if (_overrideRevealEdge != nextEdge ||
            !string.Equals(_overrideRevealScreen?.DeviceName, nextScreen?.DeviceName, StringComparison.OrdinalIgnoreCase))
        {
            _overrideRevealEdge = nextEdge;
            _overrideRevealScreen = nextScreen;
            _dockDirty = true;
        }
    }

    internal void OnCapsulePositionChanged()
    {
        if (_disposed || !_started || App.IsSelfTest) return;
        _manualDismissed = false;
        ReconcileDockPresence(allowOwnForeground: true);
    }

    internal void ReconcileDockPresence(bool allowOwnForeground = false)
    {
        if (_disposed || !_started || App.IsSelfTest || _captureHidden || Owner.MemoryPaused || Owner.IsQuitting) return;
        if (HasOpenPopover || (_dockBar?.IsMouseOver == true) || IsWindowPreviewHovered) return;

        var mode = Owner.State.DisplayMode ?? PanelDisplayMode.Automatic;
        if (_manualDismissed)
        {
            CollapseDock(manual: false);
            return;
        }
        if (mode == PanelDisplayMode.Pinned)
        {
            _tempRevealed = false;
            ClearRevealOverride();
            ShowDock(topmost: true);
            return;
        }
        if (mode == PanelDisplayMode.Manual)
        {
            if (!_tempRevealed) CollapseDock(manual: false);
            return;
        }

        IntPtr fg = NativeMethods.GetForegroundWindow();
        if (!allowOwnForeground && fg != IntPtr.Zero && NativeMethods.IsOwnDesktopWindow(fg)) return;

        var (targetEdge, targetScreen) = ResolveAutoPresenceTarget();

        if (IsForegroundFullscreenOnScreen(targetScreen))
        {
            _tempRevealed = false;
            CollapseDock(manual: false);
            return;
        }

        bool occluded = IsDockAreaOccupiedByOtherWindow(targetEdge, targetScreen);
        if (occluded && !_tempRevealed)
        {
            CollapseDock(manual: false);
        }
        else if (!occluded)
        {
            // Even when focus is in another app window, silently auto-expand on the capsule's nearest edge if unobstructed!
            _tempRevealed = false;
            ApplyEffectiveTarget(targetEdge, targetScreen);
            ShowDock(topmost: false);
        }
    }

    internal bool IsForegroundFullscreenOnDockScreen() =>
        IsForegroundFullscreenOnScreen(ResolveAutoPresenceTarget().Screen);

    private bool IsForegroundFullscreenOnScreen(Forms.Screen screen)
    {
        IntPtr fg = NativeMethods.GetForegroundWindow();
        if (fg == IntPtr.Zero || NativeMethods.IsOwnDesktopWindow(fg)) return false;
        return NativeMethods.IsFullscreenOnScreenBounds(fg, screen.Bounds);
    }

    internal static (double ScaleX, double ScaleY) GetScreenDpiScale(Forms.Screen screen, Visual? fallback)
    {
        if (NativeMethods.MonitorDpiScale(screen.Bounds) is { } scale)
            return scale;
        if (fallback != null)
        {
            var dpi = VisualTreeHelper.GetDpi(fallback);
            return (Math.Max(0.5, dpi.DpiScaleX), Math.Max(0.5, dpi.DpiScaleY));
        }
        return (1.0, 1.0);
    }

    internal System.Drawing.Rectangle ComputeTargetDockPixelRect(DockEdge targetEdge, Forms.Screen targetScreen)
    {
        Visual dpiSource = (Visual?)_dockBar ?? (Visual?)_collapsedEntry ?? Owner;
        var (scaleX, scaleY) = GetScreenDpiScale(targetScreen, dpiSource);
        var workAreaDips = MainWindow.ToDips(targetScreen.WorkingArea, scaleX, scaleY);

        bool reuseLivePill = _dockBar is { IsVisible: true } &&
                             EffectiveDockEdge == targetEdge &&
                             string.Equals(GetEffectiveDockScreen().DeviceName, targetScreen.DeviceName, StringComparison.OrdinalIgnoreCase);

        Rect pillDips = reuseLivePill
            ? _dockBar!.GetPillScreenRectDips()
            : (_dockBar?.EstimatePillScreenRectDips(targetEdge, workAreaDips) ?? workAreaDips);

        double liveScaleX = scaleX, liveScaleY = scaleY;
        if (reuseLivePill && _dockBar != null)
        {
            var liveDpi = VisualTreeHelper.GetDpi(_dockBar);
            liveScaleX = Math.Max(0.5, liveDpi.DpiScaleX);
            liveScaleY = Math.Max(0.5, liveDpi.DpiScaleY);
        }

        int l = (int)Math.Floor(pillDips.Left * liveScaleX);
        int t = (int)Math.Floor(pillDips.Top * liveScaleY);
        int r = (int)Math.Ceiling(pillDips.Right * liveScaleX);
        int b = (int)Math.Ceiling(pillDips.Bottom * liveScaleY);
        return System.Drawing.Rectangle.FromLTRB(l, t, r, b);
    }

    private bool IsDockAreaOccupiedByOtherWindow(DockEdge targetEdge, Forms.Screen targetScreen)
    {
        if (_dockBar == null) return false;
        var dockHwnd = new WindowInteropHelper(_dockBar).Handle;
        var capHwnd = _collapsedEntry != null ? new WindowInteropHelper(_collapsedEntry).Handle : IntPtr.Zero;
        var targetPx = ComputeTargetDockPixelRect(targetEdge, targetScreen);
        return NativeMethods.IsRectOccupiedByOtherWindow(targetPx, dockHwnd, capHwnd) == true;
    }

    internal void ShowDock(bool topmost)
    {
        if (_disposed || !_started || _dockBar == null || _captureHidden) return;
        CancelIdleTrim();
        bool wasVisible = !_dockCollapsed && _dockBar.IsVisible;
        _dockCollapsed = false;
        _collapsedEntry?.Hide();

        if (!wasVisible)
        {
            if (_dockDirty)
            {
                _dockBar.RebuildItems();
                _dockDirty = false;
            }
            else
            {
                _dockBar.UpdateClockVisual();
            }
            // Put pixels on screen IMMEDIATELY from in-memory cache (<15ms), then refresh live windows/icons asynchronously!
            _dockBar.Show();
            _dockBar.PositionSelf();
            _dockBar.TriggerAsyncDataRefresh();
            ScheduleNextMinuteClockTick();
            Owner.UpdateMemoryPollingCadence();
        }
        else if (_dockDirty)
        {
            _dockBar.RebuildItems();
            _dockDirty = false;
        }

        var hwnd = new WindowInteropHelper(_dockBar).Handle;
        if (hwnd != IntPtr.Zero)
        {
            bool curTop = (NativeMethods.GetExtendedWindowStyle(hwnd) & 8) != 0;
            if (curTop != topmost) NativeMethods.SetCaptureTopmost(hwnd, topmost);
            if (topmost && !wasVisible)
            {
                NativeMethods.RaiseWithoutActivation(hwnd);
            }
            else if (!topmost)
            {
                // Keep non-topmost auto-expanded Dock politely behind foreground app (never steals focus, fully visible on empty side!)
                IntPtr fg = NativeMethods.GetForegroundWindow();
                if (fg != IntPtr.Zero && !NativeMethods.IsOwnDesktopWindow(fg))
                    NativeMethods.SetDesktopZOrder(hwnd, fg);
            }
        }
    }

    private void ClearRevealOverride()
    {
        if (_overrideRevealEdge != null || _overrideRevealScreen != null)
        {
            _overrideRevealEdge = null;
            _overrideRevealScreen = null;
            _dockDirty = true;
        }
    }

    internal void RevealDockFromCollapsed(bool activate, bool fromCapsule = false)
    {
        if (_disposed || !_started) return;
        _manualDismissed = false;
        _tempRevealed = true;
        if (fromCapsule && Settings.ExpandDockNearCapsule && _collapsedEntry != null)
        {
            _overrideRevealEdge = _collapsedEntry.ComputeNearestEdge();
            _overrideRevealScreen = _collapsedEntry.GetCapsuleScreen();
        }
        else
        {
            _overrideRevealEdge = null;
            _overrideRevealScreen = null;
        }
        _dockDirty = true;
        ShowDock(topmost: true);
        if (activate) _dockBar?.Activate();
    }

    internal void CollapseDock(bool manual)
    {
        if (_disposed || !_started) return;
        if (manual) _manualDismissed = true;
        _tempRevealed = false;
        ClearRevealOverride();

        // Strict idempotency: if already collapsed & entry visible, do ZERO work!
        if (_dockCollapsed && _dockBar?.IsVisible != true && (_captureHidden || App.IsSelfTest || _collapsedEntry?.IsVisible == true))
            return;

        CloseActivePopover();
        HideWindowPreview();
        _dockCollapsed = true;
        _clockTimer?.Stop();
        if (_dockBar is { IsVisible: true }) _dockBar.Hide();
        if (!_captureHidden && !App.IsSelfTest)
        {
            _collapsedEntry?.UpdateState(LastMemoryPercent, GetPendingTodayTodoCount());
            _collapsedEntry?.ShowEntry();
        }
        Owner.UpdateMemoryPollingCadence();
        ScheduleIdleTrim();
    }

    internal void TogglePinDockInPlace(bool fromCapsule = false)
    {
        if (_disposed || !_started) return;
        if (Owner.IsPinned)
        {
            Owner.SetDisplayMode(Owner.State.UnpinnedMode);
            _dockDirty = true;
            _dockBar?.RebuildItems(force: true);
            ShowToast("已取消固定置顶");
            QueuePresenceCheck();
        }
        else
        {
            // Keep Dock pinned right on the edge the user is looking at (including side edge revealed from capsule)!
            DockEdge targetEdge = fromCapsule && Settings.ExpandDockNearCapsule && _collapsedEntry != null
                ? _collapsedEntry.ComputeNearestEdge()
                : EffectiveDockEdge;
            var targetScreen = fromCapsule && _collapsedEntry != null
                ? _collapsedEntry.GetCapsuleScreen()
                : GetEffectiveDockScreen();

            Settings.Edge = targetEdge.ToString();
            Settings.MonitorDevice = targetScreen.DeviceName;
            _overrideRevealEdge = null;
            _overrideRevealScreen = null;
            _manualDismissed = false;
            _tempRevealed = false;
            Owner.SetDisplayMode(PanelDisplayMode.Pinned);
            _dockDirty = true;
            if (!App.IsSelfTest) ShowDock(topmost: true);
            _dockBar?.RebuildItems(force: true);
            ShowToast("已固定置顶在其他页面上方");
        }
    }

    internal void ToggleDockWake()
    {
        if (!IsActive) return;
        if (_dockCollapsed || _dockBar?.IsVisible != true) RevealDockFromCollapsed(activate: true);
        else CollapseDock(manual: true);
    }

    internal void OnDockMouseLeaveCheck()
    {
        if (!_tempRevealed) { QueuePresenceCheck(); return; }
        _tempRevealed = false;
        QueuePresenceCheck();
    }

    internal void SetCaptureHidden(bool hidden)
    {
        if (_captureHidden == hidden) return;
        _captureHidden = hidden;
        if (hidden)
        {
            CloseActivePopover();
            HideWindowPreview();
            _clockTimer?.Stop();
            _dockBar?.Hide();
            _collapsedEntry?.Hide();
        }
        else if (_started && !_disposed)
        {
            if (_dockCollapsed) _collapsedEntry?.ShowEntry();
            else ShowDock(topmost: Owner.IsPinned || _tempRevealed);
        }
    }

    internal void TogglePopover(string itemId, Rect anchorScreenDips)
    {
        CancelIdleTrim();
        HideWindowPreview();
        if (_popover is { IsVisible: true } && _popover.ActiveItemId == itemId)
        {
            CloseActivePopover();
            return;
        }
        IDockPopoverContent? content = CreatePopoverContent(itemId);
        if (content == null) return;
        _dockBar?.SetActivePopoverItem(itemId);
        EnsurePopover().ShowContent(itemId, content, anchorScreenDips);
    }

    internal IDockPopoverContent? CreatePopoverContent(string itemId)
    {
        if (itemId == "docklet:applauncher") return new AllAppsPopoverView(this);
        if (itemId == "docklet:tools") return new ToolsPopoverView(this);
        if (itemId == "docklet:control")
        {
            Owner.EnsureControlCenterInitialized();
            return new ControlCenterPopoverView(this);
        }
        if (itemId == "docklet:performance") return new PerformancePopoverView(this);
        if (itemId == "docklet:planner") return new PlannerPopoverView(this);
        if (itemId == "docklet:clock") return new CalendarPopoverView(this);
        if (itemId == "docklet:trash") return new RecycleBinPopoverView(this);
        if (itemId.StartsWith("group:", StringComparison.Ordinal))
        {
            string groupId = itemId[6..];
            if (Settings.AppGroups.Any(g => string.Equals(g.Id, groupId, StringComparison.OrdinalIgnoreCase)))
                return new AppGroupPopoverView(this, groupId);
        }
        if (itemId == "stack:merged")
        {
            var hidden = Settings.HiddenStackPinIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var folderPins = Owner.State.Pins.OrderBy(p => p.Order)
                .Where(p => !hidden.Contains(p.Id) && Directory.Exists(p.Path))
                .Take(8)
                .Select(p => (
                    Name: string.IsNullOrWhiteSpace(p.DisplayName) ? Path.GetFileName(p.Path.TrimEnd('\\')) : p.DisplayName,
                    p.Path))
                .ToList();
            if (folderPins.Count > 0)
                return new FileStackPopoverView(this, folderPins[0].Path, folderPins[0].Name, folderPins);
        }
        if (itemId.StartsWith("stack:", StringComparison.Ordinal))
        {
            string pinId = itemId[6..];
            var pin = Owner.State.Pins.FirstOrDefault(p => string.Equals(p.Id, pinId, StringComparison.OrdinalIgnoreCase));
            if (pin != null && Directory.Exists(pin.Path))
                return new FileStackPopoverView(this, pin.Path, pin.DisplayName);
        }
        return null;
    }

    internal void CloseActivePopover()
    {
        _popover?.ClosePopover();
        _dockBar?.SetActivePopoverItem(null);
    }

    internal void OnPopoverClosed()
    {
        _dockBar?.SetActivePopoverItem(null);
        QueuePresenceCheck();
        ScheduleIdleTrim();
    }

    internal void ShowWindowPreview(string appTitle, IReadOnlyList<RunningWindowInfo> windows, Rect anchorScreenDips)
    {
        CancelIdleTrim();
        EnsureWindowPreview().ShowForApp(appTitle, windows, anchorScreenDips);
    }

    internal void ScheduleHideWindowPreview() => _windowPreview?.ScheduleHide();
    internal void HideWindowPreview() => _windowPreview?.HidePreview();
    internal bool IsCursorOverDock() => _dockBar?.IsMouseOver == true;

    internal void OpenStudio(string page = "look")
    {
        CancelIdleTrim();
        CloseActivePopover();
        HideWindowPreview();
        if (page == "apps") Owner.EnsureApplicationsViewInitialized();
        else if (page == "control") Owner.EnsureControlCenterInitialized();
        else if (page == "tools") Owner.EnsureToolsViewInitialized();
        EnsureStudio().ShowPage(page);
    }

    internal void OpenCommandPalette()
    {
        CancelIdleTrim();
        CloseActivePopover();
        HideWindowPreview();
        EnsurePalette().OpenPalette();
    }

    internal int GetPendingTodayTodoCount()
    {
        DateTime today = PlanRules.Today;
        return Owner.State.Plans.Count(p => PlanRules.Appears(p, today) && !PlanRules.DoneToday(p, today));
    }

    internal async Task AddQuickTodayPlanAsync(string title)
    {
        var item = new PlanItem
        {
            Title = title.Trim(),
            Kind = "once",
            ScheduledDate = PlanRules.Today,
            ScheduleSchema = 1,
            PlanSchema = 1,
            Level = 3
        };
        PlanRules.Normalize(item);
        await Owner.CommitPlansChangeAsync(list => list.Add(item));
        QueueDockRefresh();
    }

    internal async Task ToggleTodayPlanDoneAsync(string planId)
    {
        DateTime today = PlanRules.Today;
        await Owner.CommitPlansChangeAsync(list =>
        {
            var p = list.FirstOrDefault(x => x.Id == planId);
            if (p != null) PlanRules.SetDone(p, !PlanRules.DoneToday(p, today), today);
        });
        QueueDockRefresh();
    }

    internal string GetShortcutLabel(string actionKey)
    {
        if (Owner.State.Shortcuts != null && Owner.State.Shortcuts.TryGetValue(actionKey, out var b) && b.Enabled)
            return b.Label;
        return "未设置";
    }

    internal void ShowToast(string message)
    {
        if (_disposed || App.IsSelfTest || string.IsNullOrWhiteSpace(message)) return;
        Owner.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            if (_toastWindow == null)
            {
                _toastText = new TextBlock { FontSize = 12.5, FontWeight = FontWeights.Medium };
                var b = new Border
                {
                    CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(1),
                    Padding = new Thickness(16, 8, 16, 8), Child = _toastText
                };
                _toastWindow = new Window
                {
                    WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent,
                    ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false, Topmost = true,
                    SizeToContent = SizeToContent.WidthAndHeight, Content = b, IsHitTestVisible = false,
                    FontFamily = new FontFamily("Segoe UI Variable, Microsoft YaHei UI, Segoe UI")
                };
                _toastWindow.SourceInitialized += (_, _) =>
                {
                    var h = new WindowInteropHelper(_toastWindow).Handle;
                    NativeMethods.HideFromTaskSwitcher(h);
                    DockNative.ApplyCleanFramelessDwm(h);
                };
                _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2100) };
                _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); _toastWindow?.Hide(); };
            }

            bool dark = Owner.IsDarkTheme;
            if (_toastWindow.Content is Border border)
            {
                border.Background = DockThemeHelper.GlassSolid(dark);
                border.BorderBrush = DockThemeHelper.GlassBorder(dark);
            }
            _toastText!.Foreground = DockThemeHelper.Ink(dark);
            _toastText.Text = message;
            if (!_toastWindow.IsVisible) _toastWindow.Show();
            _toastWindow.UpdateLayout();
            var area = GetTargetScreenWorkAreaDips(_toastWindow);
            _toastWindow.Left = area.Left + (area.Width - _toastWindow.ActualWidth) / 2;
            _toastWindow.Top = Settings.ParsedEdge == DockEdge.Top ? area.Bottom - _toastWindow.ActualHeight - 24 : area.Top + 20;
            _toastTimer!.Stop();
            _toastTimer.Start();
        });
    }

    internal Forms.Screen GetTargetScreen() =>
        Forms.Screen.AllScreens.FirstOrDefault(s => s.DeviceName == Settings.MonitorDevice)
        ?? Forms.Screen.PrimaryScreen
        ?? Forms.Screen.AllScreens[0];

    internal Forms.Screen GetEffectiveDockScreen() => _overrideRevealScreen ?? GetTargetScreen();

    internal Rect GetEffectiveDockWorkAreaDips(Visual target)
    {
        var screen = GetEffectiveDockScreen();
        var (scaleX, scaleY) = GetScreenDpiScale(screen, target);
        return MainWindow.ToDips(screen.WorkingArea, scaleX, scaleY);
    }

    internal Rect GetTargetScreenWorkAreaDips(Visual target)
    {
        var screen = GetTargetScreen();
        var (scaleX, scaleY) = GetScreenDpiScale(screen, target);
        return MainWindow.ToDips(screen.WorkingArea, scaleX, scaleY);
    }

    internal Rect GetTargetScreenBoundsDips(Visual target)
    {
        var screen = GetTargetScreen();
        var (scaleX, scaleY) = GetScreenDpiScale(screen, target);
        return MainWindow.ToDips(screen.Bounds, scaleX, scaleY);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _clockTimer?.Stop();
        _presenceTimer?.Stop();
        _idleTrimTimer?.Stop();
        _toastTimer?.Stop();
        try { _studio?.RestoreReparented(); } catch { }
        try { _popover?.ClosePopover(); _popover?.Close(); } catch { }
        try { _windowPreview?.HidePreview(); _windowPreview?.Close(); } catch { }
        try { _palette?.Close(); } catch { }
        try { _studio?.ForceClose(); } catch { }
        try { _collapsedEntry?.Close(); } catch { }
        try { _dockBar?.Close(); } catch { }
        try { _toastWindow?.Close(); } catch { }
    }
}
