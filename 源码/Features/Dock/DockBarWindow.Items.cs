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

internal sealed partial class DockBarWindow
{
    internal void RebuildItems(bool force = false)
    {
        if (_closed) return;
        if (_isDraggingZone)
        {
            _pendingRebuildAfterDrag = true;
            return;
        }
        _pendingRebuildAfterDrag = false;

        var settings = _shell.Settings;
        settings.Normalize();
        var edge = _shell.EffectiveDockEdge;
        bool horiz = _shell.IsEffectiveHorizontal;

        var buckets = BuildZoneBuckets();
        var orderedZones = new List<(string ZoneId, List<DockItemModel> Items)>();
        foreach (var zoneId in settings.ZoneOrder)
        {
            if (buckets.TryGetValue(zoneId, out var list) && list.Count > 0)
                orderedZones.Add((zoneId, list));
        }

        string sig = $"{_dark}|{edge}|{_shell.Owner.IsPinned}|{_shell.GetEffectiveDockScreen().DeviceName}|{settings.IconSize}|" +
            $"{settings.MergeFolderStacks}|{settings.ShowAppLauncherDocklet}|{settings.MagnificationWavePush}|{_shell.Owner.State.EmptyAreaTransparency}|" +
            "Z:" + string.Join("|", orderedZones.Select(z => $"{z.ZoneId}={SignModels(z.Items)}"));

        if (!force && sig == _lastBuildSignature && _slots.Count > 0)
        {
            UpdateClockVisual();
            return;
        }
        _lastBuildSignature = sig;
        _lastClockText = "";
        _lastCpuBarInt = _lastGpuBarInt = _lastMemBarInt = -1;

        double prevScrollOffset = horiz ? _appsScrollViewer.HorizontalOffset : _appsScrollViewer.VerticalOffset;

        int appsCount = buckets.TryGetValue("apps", out var appsList) ? appsList.Count : 0;
        int totalItems = orderedZones.Sum(z => z.Items.Count);
        int fixedItems = totalItems - appsCount;
        int zoneCount = orderedZones.Count;
        int totalSeps = Math.Max(0, zoneCount - 1);
        int innerGaps = orderedZones.Sum(z => Math.Max(0, z.Items.Count - 1));

        var workArea = _shell.GetEffectiveDockWorkAreaDips(this);
        double avail = (horiz ? workArea.Width : workArea.Height) - 36;
        double zoneOverhead = zoneCount * (ZonePad * 2 + 2);
        double sepOverhead = totalSeps * 16;
        double totalGaps = innerGaps * ItemGap;
        double fitAll = totalItems > 0
            ? Math.Floor((avail - PillPad * 2 - zoneOverhead - sepOverhead - totalGaps) / totalItems)
            : settings.IconSize;

        double comfortFloor = Math.Min(settings.IconSize, ComfortIconFloor);
        if (appsCount > 2 && fitAll < comfortFloor)
        {
            // Keep icons crisp at >= 38px and make the Apps zone smoothly scrollable regardless of its zone position!
            _effectiveIconSize = Math.Clamp(comfortFloor, 32, 72);
            _appsOverflow = true;
        }
        else
        {
            _effectiveIconSize = Math.Clamp(Math.Min(settings.IconSize, fitAll), 32, 72);
            _appsOverflow = false;
        }

        if (_appsZonePanel.Parent is Decorator oldAppsHost)
            oldAppsHost.Child = null;
        else if (_appsZonePanel.Parent is Panel oldAppsPanel)
            oldAppsPanel.Children.Remove(_appsZonePanel);

        _itemsPanel.Children.Clear();
        _appsPanel.Children.Clear();
        _slots.Clear();
        _zoneVisuals.Clear();
        _zoneDividerCount = 0;
        _hoveredSlot = null;
        _mouseAxisInPanel = null;
        _lastEvaluatedAxis = null;
        HideTooltip();
        _clockTimeText = null;
        _clockDayText = null;
        _cpuBar = _gpuBar = _memBar = null;
        _trashGlyph = null;

        _itemsPanel.Orientation = horiz ? Orientation.Horizontal : Orientation.Vertical;
        _appsZonePanel.Orientation = horiz ? Orientation.Horizontal : Orientation.Vertical;
        _appsPanel.Orientation = horiz ? Orientation.Horizontal : Orientation.Vertical;

        double s = _effectiveIconSize;
        if (_appsOverflow)
        {
            int fixedInnerGaps = orderedZones.Where(z => z.ZoneId != "apps").Sum(z => Math.Max(0, z.Items.Count - 1));
            double fixedPx = fixedItems * s + fixedInnerGaps * ItemGap + zoneOverhead + sepOverhead + PillPad * 2 + (ScrollArrowThickness + 4) * 2 + 12;
            double appsBudget = Math.Max(s * 2 + ItemGap, avail - fixedPx);
            _appsScrollViewer.MaxWidth = horiz ? appsBudget : double.PositiveInfinity;
            _appsScrollViewer.MaxHeight = horiz ? double.PositiveInfinity : appsBudget;
            _appsScrollViewer.ClipToBounds = true;

            _scrollPrevText.Text = horiz ? "‹" : "▲";
            _scrollNextText.Text = horiz ? "›" : "▼";
            _scrollPrevBtn.Width = horiz ? ScrollArrowThickness : s * 0.74;
            _scrollPrevBtn.Height = horiz ? s * 0.74 : ScrollArrowThickness;
            _scrollNextBtn.Width = horiz ? ScrollArrowThickness : s * 0.74;
            _scrollNextBtn.Height = horiz ? s * 0.74 : ScrollArrowThickness;
            _scrollPrevBtn.Margin = horiz ? new Thickness(0, 0, 4, 0) : new Thickness(0, 0, 0, 4);
            _scrollNextBtn.Margin = horiz ? new Thickness(4, 0, 0, 0) : new Thickness(0, 4, 0, 0);
            _scrollPrevBtn.HorizontalAlignment = _scrollNextBtn.HorizontalAlignment = HorizontalAlignment.Center;
            _scrollPrevBtn.VerticalAlignment = _scrollNextBtn.VerticalAlignment = VerticalAlignment.Center;
            _scrollPrevBtn.ToolTip = horiz ? "向左滚动应用（也可直接滚动鼠标滚轮）" : "向上滚动应用（也可直接滚动鼠标滚轮）";
            _scrollNextBtn.ToolTip = horiz ? "向右滚动应用（也可直接滚动鼠标滚轮）" : "向下滚动应用（也可直接滚动鼠标滚轮）";
        }
        else
        {
            _appsScrollViewer.MaxWidth = double.PositiveInfinity;
            _appsScrollViewer.MaxHeight = double.PositiveInfinity;
            _appsScrollViewer.ClipToBounds = false;
            _scrollPrevBtn.Visibility = Visibility.Collapsed;
            _scrollNextBtn.Visibility = Visibility.Collapsed;
        }

        // Place headroom on the growth side of the Dock
        Thickness pillMargin = edge switch
        {
            DockEdge.Top => new Thickness(12, 4, 12, ZoomHeadroom),
            DockEdge.Left => new Thickness(4, 12, ZoomHeadroom, 12),
            DockEdge.Right => new Thickness(ZoomHeadroom, 12, 4, 12),
            _ => new Thickness(12, ZoomHeadroom, 12, 4)
        };
        _glassPill.Margin = pillMargin;
        _glassPill.HorizontalAlignment = horiz ? HorizontalAlignment.Center : (edge == DockEdge.Left ? HorizontalAlignment.Left : HorizontalAlignment.Right);
        _glassPill.VerticalAlignment = horiz ? (edge == DockEdge.Top ? VerticalAlignment.Top : VerticalAlignment.Bottom) : VerticalAlignment.Center;
        _itemsPanel.Margin = new Thickness(0);
        _itemsPanel.HorizontalAlignment = HorizontalAlignment.Center;
        _itemsPanel.VerticalAlignment = VerticalAlignment.Center;

        // Render each non-empty zone as a clearly separated draggable block in settings.ZoneOrder
        for (int zi = 0; zi < orderedZones.Count; zi++)
        {
            if (zi > 0)
            {
                _itemsPanel.Children.Add(MakeZoneDivider(horiz, s));
                _zoneDividerCount++;
            }

            var (zoneId, items) = orderedZones[zi];
            UIElement zoneContent;
            if (zoneId == "apps")
            {
                for (int i = 0; i < items.Count; i++)
                {
                    var slot = CreateSlot(items[i], zoneId, s, edge, inScrollZone: true);
                    if (i > 0) ApplySlotGap(slot.Container, horiz);
                    _slots.Add(slot);
                    _appsPanel.Children.Add(slot.Container);
                }
                _appsZonePanel.Margin = new Thickness(0);
                zoneContent = _appsZonePanel;
            }
            else
            {
                var zoneStack = new StackPanel
                {
                    Orientation = horiz ? Orientation.Horizontal : Orientation.Vertical,
                    ClipToBounds = false
                };
                for (int i = 0; i < items.Count; i++)
                {
                    var slot = CreateSlot(items[i], zoneId, s, edge, inScrollZone: false);
                    if (i > 0) ApplySlotGap(slot.Container, horiz);
                    _slots.Add(slot);
                    zoneStack.Children.Add(slot.Container);
                }
                zoneContent = zoneStack;
            }

            var zoneBox = new Border
            {
                Tag = zoneId,
                CornerRadius = new CornerRadius(Math.Round(s * 0.26) + 3),
                Padding = new Thickness(ZonePad),
                BorderThickness = new Thickness(1),
                Background = DockThemeHelper.ZoneBg(_dark),
                BorderBrush = DockThemeHelper.ZoneBorder(_dark),
                ClipToBounds = false,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = zoneContent
            };
            string capturedZoneId = zoneId;
            zoneBox.PreviewMouseLeftButtonDown += (_, e) => OnZonePointerDown(capturedZoneId, e);

            _zoneVisuals.Add(new DockZoneVisual { ZoneId = zoneId, Box = zoneBox });
            _itemsPanel.Children.Add(zoneBox);
        }

        UpdateClockVisual();
        UpdatePerformanceBars(_shell.LastCpuPercent, _shell.LastGpuPercent, _shell.LastMemoryPercent);
        ApplyRecycleBinOpacity();
        SetActivePopoverItem(_activePopoverItemId);

        UpdateLayout();
        if (_appsOverflow)
        {
            if (horiz) _appsScrollViewer.ScrollToHorizontalOffset(Math.Clamp(prevScrollOffset, 0, _appsScrollViewer.ScrollableWidth));
            else _appsScrollViewer.ScrollToVerticalOffset(Math.Clamp(prevScrollOffset, 0, _appsScrollViewer.ScrollableHeight));
        }
        else
        {
            _appsScrollViewer.ScrollToHorizontalOffset(0);
            _appsScrollViewer.ScrollToVerticalOffset(0);
        }
        UpdateScrollButtonVisuals();
        CacheStaticSlotCenters();
        SyncGlassPillSize();
        PositionSelf();
    }

    private static string SignModels(IEnumerable<DockItemModel?> models) =>
        string.Join(";", models.Select(m => m == null ? "-" : $"{m.Id}:{(m.IsRunning ? 1 : 0)}:{(m.Icon != null ? 1 : 0)}:{m.BadgeCount}:{m.SubBadgeText}:{m.Label}:{m.GroupPreviewItems?.Count ?? 0}"));

    private static void ApplySlotGap(FrameworkElement el, bool horiz) =>
        el.Margin = horiz ? new Thickness(ItemGap, 0, 0, 0) : new Thickness(0, ItemGap, 0, 0);

    private Border MakeZoneDivider(bool horiz, double s) => new()
    {
        Background = DockThemeHelper.ZoneDivider(_dark),
        CornerRadius = new CornerRadius(1.5),
        Width = horiz ? 2.5 : Math.Max(22, s * 0.68),
        Height = horiz ? Math.Max(22, s * 0.68) : 2.5,
        Margin = horiz ? new Thickness(7, 0, 7, 0) : new Thickness(0, 7, 0, 7),
        VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Center,
        IsHitTestVisible = false
    };

    private void CacheStaticSlotCenters()
    {
        bool horiz = _shell.IsEffectiveHorizontal;
        try
        {
            if (_appsZonePanel.IsDescendantOf(_itemsPanel))
            {
                var svOrigin = _appsScrollViewer.TranslatePoint(new Point(0, 0), _itemsPanel);
                _appsScrollOffsetOrigin = horiz ? svOrigin.X : svOrigin.Y;
            }
            else
            {
                _appsScrollOffsetOrigin = 0;
            }
        }
        catch { _appsScrollOffsetOrigin = 0; }

        foreach (var zv in _zoneVisuals)
        {
            try
            {
                var origin = zv.Box.TranslatePoint(new Point(0, 0), _itemsPanel);
                zv.StaticStart = horiz ? origin.X : origin.Y;
                zv.StaticEnd = zv.StaticStart + (horiz ? zv.Box.ActualWidth : zv.Box.ActualHeight);
            }
            catch
            {
                zv.StaticStart = 0;
                zv.StaticEnd = 0;
            }
        }

        foreach (var slot in _slots)
        {
            try
            {
                UIElement basis = slot.InScrollZone ? _appsPanel : _itemsPanel;
                var pt = slot.Container.TranslatePoint(new Point(_effectiveIconSize / 2, _effectiveIconSize / 2), basis);
                slot.StaticCenter = horiz ? pt.X : pt.Y;
            }
            catch
            {
                slot.StaticCenter = 0;
            }
        }
    }

    internal void TriggerAsyncDataRefresh(bool forceTrash = false)
    {
        if (_closed || App.IsSelfTest) return;
        if (System.Threading.Interlocked.Exchange(ref _asyncRefreshRunning, 1) != 0) return;

        bool showRunning = _shell.Settings.ShowRunningApps;
        var appRefs = _shell.Owner.State.Applications
            .Where(a => !string.IsNullOrWhiteSpace(a.Path) || !string.IsNullOrWhiteSpace(a.AppId))
            .Select(a => (a.Path, a.AppId))
            .ToArray();
        string[] pinPaths = _shell.Owner.State.Pins.Select(p => p.Path).Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
        bool needTrash = forceTrash || Environment.TickCount64 - System.Threading.Volatile.Read(ref _lastTrashQueryTick) >= 10_000;

        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                if (showRunning)
                    _shell.WindowTracker.Snapshot(force: true);
                foreach (var (path, appId) in appRefs)
                {
                    if (_closed) return;
                    if (_shell.WindowTracker.TryGetCachedAppIcon(path, appId) != null) continue;
                    var hiRes = await ApplicationIconLoader.LoadAsync(path, appId, System.Threading.CancellationToken.None).ConfigureAwait(false);
                    if (hiRes != null)
                        _shell.WindowTracker.CacheAppIcon(path, appId, hiRes);
                    else if (!string.IsNullOrWhiteSpace(path))
                        _shell.WindowTracker.GetOrExtractFileIcon(path);
                }
                foreach (var path in pinPaths)
                {
                    if (_closed) return;
                    _dirExistsCache[path] = Directory.Exists(path);
                }
                if (needTrash && !_closed)
                {
                    var info = RecycleBinService.Query();
                    _recycleBinEmpty = info.IsEmpty;
                    System.Threading.Volatile.Write(ref _lastTrashQueryTick, Environment.TickCount64);
                }
            }
            catch (Exception ex) { DiagnosticLog.Error("dock-async-refresh", ex); }
            finally
            {
                System.Threading.Interlocked.Exchange(ref _asyncRefreshRunning, 0);
            }

            if (!_closed)
            {
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (_closed || !IsVisible) return;
                    RebuildItems();
                    ApplyRecycleBinOpacity();
                }, DispatcherPriority.Background);
            }
        });
    }

    private Dictionary<string, List<DockItemModel>> BuildZoneBuckets()
    {
        var pin = new List<DockItemModel>();
        var apps = new List<DockItemModel>();
        var files = new List<DockItemModel>();
        var docklets = new List<DockItemModel>();
        var sys = new List<DockItemModel>();

        var state = _shell.Owner.State;
        var settings = _shell.Settings;

        // 0. Quick Pin-on-Top button
        pin.Add(new DockItemModel
        {
            Id = "sys:pin",
            ZoneId = "pin",
            Label = _shell.Owner.IsPinned ? "已固定置顶（点击取消固定）" : "固定置顶（保持在其他页面上方）",
            Kind = DockItemKind.PinToggle
        });

        // 0ms pure in-memory snapshot so click-to-appear never blocks on Win32 / disk I/O
        var runningGroups = settings.ShowRunningApps ? _shell.WindowTracker.CachedSnapshot : Array.Empty<RunningAppGroup>();
        var matchedRunningKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var allAppsById = state.Applications.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
        var groupedAppIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1a. User App Groups (Sub-Docks — each group collapses multiple apps into 1 Dock slot!)
        foreach (var group in settings.AppGroups)
        {
            var members = group.ApplicationIds
                .Where(id => allAppsById.ContainsKey(id))
                .Select(id => allAppsById[id])
                .ToList();
            if (members.Count == 0) continue;

            RunningAppGroup? anyRunning = null;
            var previews = new List<(string Name, ImageSource? Icon)>();
            foreach (var app in members)
            {
                groupedAppIds.Add(app.Id);
                string key = string.IsNullOrWhiteSpace(app.Path) ? "" : RunningWindowTracker.NormalizeAppKey(app.Path);
                var run = key.Length > 0 ? runningGroups.FirstOrDefault(g => string.Equals(g.AppKey, key, StringComparison.OrdinalIgnoreCase)) : null;
                if (run != null)
                {
                    matchedRunningKeys.Add(run.AppKey);
                    anyRunning ??= run;
                }
                if (previews.Count < 4)
                    previews.Add((app.DisplayName, run?.Icon ?? _shell.WindowTracker.TryGetCachedAppIcon(app.Path, app.AppId)));
            }

            apps.Add(new DockItemModel
            {
                Id = "group:" + group.Id,
                ZoneId = "apps",
                Label = $"{group.Name}（{members.Count} 个应用）",
                Kind = DockItemKind.AppGroup,
                AppGroup = group,
                GroupPreviewItems = previews,
                RunningGroup = anyRunning
            });
        }

        // 1b. Standalone Pinned Apps (excluding apps already collapsed into an AppGroup)
        var pinnedApps = state.Applications.Where(a => a.Pinned).ToList();
        if (pinnedApps.Count == 0) pinnedApps = state.Applications.Take(6).ToList();

        foreach (var app in pinnedApps)
        {
            if (groupedAppIds.Contains(app.Id)) continue;
            string key = string.IsNullOrWhiteSpace(app.Path) ? "" : RunningWindowTracker.NormalizeAppKey(app.Path);
            RunningAppGroup? runGroup = key.Length > 0 ? runningGroups.FirstOrDefault(g => string.Equals(g.AppKey, key, StringComparison.OrdinalIgnoreCase)) : null;
            if (runGroup != null) matchedRunningKeys.Add(runGroup.AppKey);

            var icon = runGroup?.Icon ?? _shell.WindowTracker.TryGetCachedAppIcon(app.Path, app.AppId);
            apps.Add(new DockItemModel
            {
                Id = "app:" + app.Id,
                ZoneId = "apps",
                Label = app.DisplayName,
                Kind = DockItemKind.PinnedApp,
                AppEntry = app,
                RunningGroup = runGroup,
                BadgeCount = runGroup is { Windows.Count: > 1 } ? runGroup.Windows.Count : 0,
                Icon = icon
            });
        }

        // 1c. Unpinned Running Apps
        if (settings.ShowRunningApps)
        {
            foreach (var runGroup in runningGroups.Where(g => !matchedRunningKeys.Contains(g.AppKey)).Take(10))
            {
                apps.Add(new DockItemModel
                {
                    Id = "run:" + runGroup.AppKey,
                    ZoneId = "apps",
                    Label = runGroup.DisplayName,
                    Kind = DockItemKind.RunningApp,
                    RunningGroup = runGroup,
                    BadgeCount = runGroup.Windows.Count > 1 ? runGroup.Windows.Count : 0,
                    Icon = runGroup.Icon
                });
            }
        }

        // 1d. All-Apps Launcher placed right inside the Apps zone alongside app icons
        if (settings.ShowAppLauncherDocklet)
            apps.Add(new DockItemModel { Id = "docklet:applauncher", ZoneId = "apps", Label = "全部应用启动台", Kind = DockItemKind.AppLauncher });

        // 2. Folder Stack(s) — Merged into 1 multi-tab "我的文件" icon by default to save 3-4 slots!
        var hiddenStacks = settings.HiddenStackPinIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var folderPins = state.Pins.OrderBy(p => p.Order)
            .Where(p => !hiddenStacks.Contains(p.Id) && IsCachedDirectory(p.Path))
            .Take(8)
            .ToList();
        if (folderPins.Count > 0)
        {
            if (settings.MergeFolderStacks)
            {
                files.Add(new DockItemModel
                {
                    Id = "stack:merged",
                    ZoneId = "files",
                    Label = folderPins.Count == 1
                        ? (string.IsNullOrWhiteSpace(folderPins[0].DisplayName) ? System.IO.Path.GetFileName(folderPins[0].Path.TrimEnd('\\')) : folderPins[0].DisplayName)
                        : $"我的文件（{folderPins.Count} 个文件夹）",
                    Kind = DockItemKind.MergedFolderStack,
                    PinEntry = folderPins[0],
                    SubBadgeText = folderPins.Count > 1 ? folderPins.Count.ToString() : GetFolderInitial(folderPins[0].DisplayName)
                });
            }
            else
            {
                foreach (var pinEntry in folderPins.Take(6))
                {
                    files.Add(new DockItemModel
                    {
                        Id = "stack:" + pinEntry.Id,
                        ZoneId = "files",
                        Label = string.IsNullOrWhiteSpace(pinEntry.DisplayName) ? System.IO.Path.GetFileName(pinEntry.Path.TrimEnd('\\')) : pinEntry.DisplayName,
                        Kind = DockItemKind.FolderStack,
                        PinEntry = pinEntry
                    });
                }
            }
        }

        // 3. Live Docklets
        if (settings.ShowClockDocklet)
            docklets.Add(new DockItemModel { Id = "docklet:clock", ZoneId = "docklets", Label = "时钟与日历", Kind = DockItemKind.Clock });
        if (settings.ShowPlannerDocklet)
            docklets.Add(new DockItemModel { Id = "docklet:planner", ZoneId = "docklets", Label = "今日安排", Kind = DockItemKind.Planner, BadgeCount = _shell.GetPendingTodayTodoCount() });
        if (settings.ShowPerformanceDocklet)
            docklets.Add(new DockItemModel { Id = "docklet:performance", ZoneId = "docklets", Label = "性能仪表", Kind = DockItemKind.Performance });
        if (settings.ShowControlDocklet)
            docklets.Add(new DockItemModel { Id = "docklet:control", ZoneId = "docklets", Label = "控制中心", Kind = DockItemKind.Control });
        if (settings.ShowToolsDocklet)
            docklets.Add(new DockItemModel { Id = "docklet:tools", ZoneId = "docklets", Label = "工具箱", Kind = DockItemKind.Tools });

        // 4. System Zone (Search icon thoroughly removed; Command Palette remains accessible via Ctrl+Alt+K)
        if (settings.ShowStudioButton)
            sys.Add(new DockItemModel { Id = "sys:studio", ZoneId = "system", Label = "工作台", Kind = DockItemKind.Studio });
        if (settings.ShowRecycleBinDocklet)
            sys.Add(new DockItemModel { Id = "docklet:trash", ZoneId = "system", Label = "回收站", Kind = DockItemKind.RecycleBin });

        return new Dictionary<string, List<DockItemModel>>(StringComparer.OrdinalIgnoreCase)
        {
            ["pin"] = settings.ApplyZoneItemOrder("pin", pin, m => m.Id),
            ["apps"] = settings.ApplyZoneItemOrder("apps", apps, m => m.Id),
            ["files"] = settings.ApplyZoneItemOrder("files", files, m => m.Id),
            ["docklets"] = settings.ApplyZoneItemOrder("docklets", docklets, m => m.Id),
            ["system"] = settings.ApplyZoneItemOrder("system", sys, m => m.Id)
        };
    }

    private DockTileSlot CreateSlot(DockItemModel model, string zoneId, double s, DockEdge edge, bool inScrollZone)
    {
        var scale = new ScaleTransform(1, 1);
        var hoverLift = new TranslateTransform(0, 0);
        var bounce = new TranslateTransform(0, 0);
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(hoverLift);
        group.Children.Add(bounce);

        Point origin = inScrollZone && _appsOverflow
            ? new Point(0.5, 0.5)
            : edge switch
            {
                DockEdge.Top => new Point(0.5, 0.0),
                DockEdge.Left => new Point(0.0, 0.5),
                DockEdge.Right => new Point(1.0, 0.5),
                _ => new Point(0.5, 1.0)
            };

        var tile = new Border
        {
            Width = s,
            Height = s,
            CornerRadius = new CornerRadius(Math.Round(s * 0.26)),
            BorderThickness = new Thickness(0.75),
            BorderBrush = DockThemeHelper.FreezeBrush(Color.FromArgb(65, 255, 255, 255)),
            RenderTransformOrigin = origin,
            RenderTransform = group,
            ClipToBounds = true,
            IsHitTestVisible = false,
            Child = BuildTileContent(model, s)
        };
        tile.Background = GetTileBackground(model);

        var container = new Grid
        {
            Width = s,
            Height = s,
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            AllowDrop = model.Kind is DockItemKind.PinnedApp or DockItemKind.RunningApp or DockItemKind.RecycleBin or DockItemKind.FolderStack,
            VerticalAlignment = edge == DockEdge.Top ? VerticalAlignment.Top : VerticalAlignment.Bottom,
            HorizontalAlignment = edge == DockEdge.Left ? HorizontalAlignment.Left : (edge == DockEdge.Right ? HorizontalAlignment.Right : HorizontalAlignment.Center)
        };
        container.Children.Add(tile);

        // Running indicator dot
        if (model.IsRunning)
        {
            var dot = new Ellipse
            {
                Width = 4.5,
                Height = 4.5,
                Fill = DockThemeHelper.Ink(_dark),
                Opacity = 0.9,
                IsHitTestVisible = false
            };
            dot.HorizontalAlignment = edge switch { DockEdge.Left => HorizontalAlignment.Left, DockEdge.Right => HorizontalAlignment.Right, _ => HorizontalAlignment.Center };
            dot.VerticalAlignment = edge switch { DockEdge.Top => VerticalAlignment.Top, DockEdge.Bottom => VerticalAlignment.Bottom, _ => VerticalAlignment.Center };
            dot.Margin = edge switch
            {
                DockEdge.Top => new Thickness(0, -6, 0, 0),
                DockEdge.Left => new Thickness(-6, 0, 0, 0),
                DockEdge.Right => new Thickness(0, 0, -6, 0),
                _ => new Thickness(0, 0, 0, -6)
            };
            container.Children.Add(dot);
        }

        // Badge (pending todos or multi-window count)
        if (model.BadgeCount > 0)
        {
            var badge = new Border
            {
                Background = DockThemeHelper.FreezeBrush(model.Kind == DockItemKind.Planner ? "#EF4444" : "#3B82F6"),
                CornerRadius = new CornerRadius(9),
                MinWidth = 17,
                Height = 17,
                Padding = new Thickness(4, 0, 4, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, -4, -4, 0),
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = model.BadgeCount > 99 ? "99" : model.BadgeCount.ToString(),
                    Foreground = Brushes.White,
                    FontSize = 10,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            container.Children.Add(badge);
        }

        var slot = new DockTileSlot
        {
            Model = model,
            ZoneId = zoneId,
            Container = container,
            Tile = tile,
            Scale = scale,
            HoverLift = hoverLift,
            Bounce = bounce,
            InScrollZone = inScrollZone
        };

        // Bind all pointer events to the IMMOVABLE static container (never to the transformed tile!)
        container.MouseLeftButtonUp += (_, e) =>
        {
            CancelPendingLongPress();
            if (_isDraggingZone || _dragSuppressedClick)
            {
                _dragSuppressedClick = false;
                e.Handled = true;
                return;
            }
            e.Handled = true;
            HideTooltip();
            _previewDelayTimer.Stop();
            _shell.HideWindowPreview();
            OnSlotClicked(slot);
        };
        container.MouseRightButtonUp += (_, e) =>
        {
            CancelPendingLongPress();
            if (_isDraggingZone)
            {
                FinishZoneDrag(commit: false);
                e.Handled = true;
                return;
            }
            e.Handled = true;
            HideTooltip();
            _previewDelayTimer.Stop();
            _shell.HideWindowPreview();
            OpenSlotContextMenu(slot);
        };
        container.MouseEnter += (_, _) =>
        {
            if (_isDraggingZone) return;
            _hoveredSlot = slot;
            ShowTooltipFor(slot);
            _previewDelayTimer.Stop();
            if (model.Kind is DockItemKind.PinnedApp or DockItemKind.RunningApp && model.IsRunning && string.IsNullOrEmpty(_activePopoverItemId))
                _previewDelayTimer.Start();
            else
                _shell.ScheduleHideWindowPreview();
        };
        container.MouseLeave += (_, _) =>
        {
            if (_hoveredSlot == slot)
            {
                _hoveredSlot = null;
                if (!_isDraggingZone) HideTooltip();
                _previewDelayTimer.Stop();
                _shell.ScheduleHideWindowPreview();
            }
        };
        container.Drop += (_, e) => OnSlotDrop(slot, e);

        return slot;
    }

    private Brush GetTileBackground(DockItemModel model) => model.Kind switch
    {
        DockItemKind.PinToggle => _shell.Owner.IsPinned
            ? DockThemeHelper.FreezeGradient("#3B82F6", "#2563EB")
            : DockThemeHelper.TileHover(_dark),
        DockItemKind.AppGroup => DockThemeHelper.FreezeBrush(_dark ? Color.FromArgb(62, 255, 255, 255) : Color.FromArgb(165, 255, 255, 255)),
        DockItemKind.PinnedApp or DockItemKind.RunningApp => model.Icon != null
            ? DockThemeHelper.FreezeBrush(_dark ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(145, 255, 255, 255))
            : DockThemeHelper.FreezeGradient("#2563EB", "#38BDF8"),
        DockItemKind.AppLauncher => DockThemeHelper.FreezeGradient("#4F46E5", "#0EA5E9"),
        DockItemKind.FolderStack or DockItemKind.MergedFolderStack => DockThemeHelper.FreezeGradient("#F59E0B", "#FBBF24"),
        DockItemKind.Clock => DockThemeHelper.FreezeGradient("#1F2937", "#0B1220", 160),
        DockItemKind.Planner => Brushes.White,
        DockItemKind.Performance => DockThemeHelper.FreezeGradient("#111827", "#1E293B", 160),
        DockItemKind.Control => DockThemeHelper.FreezeGradient("#8B5CF6", "#6366F1"),
        DockItemKind.Tools => DockThemeHelper.FreezeGradient("#EC4899", "#F43F5E"),
        DockItemKind.Studio => DockThemeHelper.FreezeGradient("#0EA5E9", "#6366F1"),
        DockItemKind.RecycleBin => DockThemeHelper.FreezeGradient("#CBD5E1", "#94A3B8", 160),
        _ => DockThemeHelper.TileBg(_dark)
    };

    private UIElement BuildTileContent(DockItemModel model, double s)
    {
        if (model.Kind == DockItemKind.AppGroup)
        {
            var grid = new UniformGrid { Rows = 2, Columns = 2, Margin = new Thickness(Math.Max(3, s * 0.1)) };
            var previews = model.GroupPreviewItems ?? Array.Empty<(string Name, ImageSource? Icon)>();
            double cell = Math.Max(10, s * 0.34);
            string[] palette = ["#3B82F6", "#10B981", "#F59E0B", "#EC4899"];
            for (int i = 0; i < 4; i++)
            {
                if (i < previews.Count)
                {
                    var (name, icon) = previews[i];
                    if (icon != null)
                    {
                        grid.Children.Add(new Image { Source = icon, Width = cell, Height = cell, Stretch = Stretch.Uniform, Margin = new Thickness(1) });
                    }
                    else
                    {
                        grid.Children.Add(new Border
                        {
                            Width = cell, Height = cell, CornerRadius = new CornerRadius(3), Margin = new Thickness(1),
                            Background = DockThemeHelper.FreezeBrush(palette[i % palette.Length]),
                            Child = new TextBlock
                            {
                                Text = string.IsNullOrWhiteSpace(name) ? "A" : name.Trim()[..1].ToUpperInvariant(),
                                Foreground = Brushes.White, FontSize = Math.Max(7.5, cell * 0.58), FontWeight = FontWeights.Bold,
                                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                            }
                        });
                    }
                }
                else
                {
                    grid.Children.Add(new Border
                    {
                        Width = cell * 0.72, Height = cell * 0.72, CornerRadius = new CornerRadius(3),
                        Background = DockThemeHelper.FreezeBrush(_dark ? Color.FromArgb(26, 255, 255, 255) : Color.FromArgb(26, 15, 23, 42)),
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                    });
                }
            }
            return grid;
        }

        if (model.Kind == DockItemKind.AppLauncher)
        {
            var grid = new UniformGrid { Rows = 3, Columns = 3, Width = s * 0.54, Height = s * 0.54, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            double dot = Math.Max(3.5, s * 0.125);
            var brush = DockThemeHelper.FreezeBrush(Color.FromArgb(242, 255, 255, 255));
            for (int i = 0; i < 9; i++)
            {
                grid.Children.Add(new Border
                {
                    Width = dot, Height = dot,
                    CornerRadius = new CornerRadius(dot * 0.35),
                    Background = brush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            return grid;
        }

        if (model.Kind is DockItemKind.PinnedApp or DockItemKind.RunningApp)
        {
            if (model.Icon != null)
            {
                return new Image
                {
                    Source = model.Icon,
                    Width = s * 0.72,
                    Height = s * 0.72,
                    Stretch = Stretch.Uniform
                };
            }
            return new TextBlock
            {
                Text = string.IsNullOrEmpty(model.Label) ? "A" : model.Label[..1].ToUpperInvariant(),
                Foreground = Brushes.White,
                FontSize = s * 0.42,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        if (model.Kind == DockItemKind.Clock)
        {
            _clockTimeText = new TextBlock
            {
                Text = DateTime.Now.ToString("HH:mm"),
                Foreground = Brushes.White,
                FontSize = Math.Max(9.5, s * 0.27),
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            _clockDayText = new TextBlock
            {
                Text = "周" + "日一二三四五六"[(int)DateTime.Now.DayOfWeek],
                Foreground = DockThemeHelper.FreezeBrush(Color.FromArgb(190, 226, 232, 240)),
                FontSize = Math.Max(8, s * 0.18),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            sp.Children.Add(_clockTimeText);
            sp.Children.Add(_clockDayText);
            return sp;
        }

        if (model.Kind == DockItemKind.Planner)
        {
            var g = new Grid();
            g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(0.34, GridUnitType.Star) });
            g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(0.66, GridUnitType.Star) });
            var top = new Border
            {
                Background = DockThemeHelper.FreezeBrush("#EF4444"),
                Child = new TextBlock
                {
                    Text = $"{DateTime.Today.Month}月",
                    Foreground = Brushes.White,
                    FontSize = Math.Max(8, s * 0.19),
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            var day = new TextBlock
            {
                Text = DateTime.Today.Day.ToString(),
                Foreground = DockThemeHelper.FreezeBrush("#111827"),
                FontSize = Math.Max(13, s * 0.41),
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetRow(day, 1);
            g.Children.Add(top);
            g.Children.Add(day);
            return g;
        }

        if (model.Kind == DockItemKind.Performance)
        {
            double barW = Math.Max(4, s * 0.14);
            double barH = Math.Max(18, s * 0.58);
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

            Border MakeBar(out Border fill, string hex)
            {
                fill = new Border
                {
                    Background = DockThemeHelper.FreezeBrush(hex),
                    CornerRadius = new CornerRadius(barW / 2),
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Height = barH * 0.35
                };
                return new Border
                {
                    Width = barW,
                    Height = barH,
                    Margin = new Thickness(barW * 0.35, 0, barW * 0.35, 0),
                    CornerRadius = new CornerRadius(barW / 2),
                    Background = DockThemeHelper.FreezeBrush(Color.FromArgb(44, 255, 255, 255)),
                    Child = fill
                };
            }

            row.Children.Add(MakeBar(out _cpuBar, "#3B82F6"));
            row.Children.Add(MakeBar(out _gpuBar, "#A855F7"));
            row.Children.Add(MakeBar(out _memBar, "#34D399"));
            return row;
        }

        if (model.Kind == DockItemKind.PinToggle)
        {
            bool pinned = _shell.Owner.IsPinned;
            return new TextBlock
            {
                Text = "\uE718",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = Math.Max(14, s * 0.44),
                Foreground = pinned ? Brushes.White : DockThemeHelper.Ink(_dark),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        if (model.Kind is DockItemKind.FolderStack or DockItemKind.MergedFolderStack)
        {
            var g = new Grid { Width = s, Height = s };
            g.Children.Add(new TextBlock
            {
                Text = "\uE8B7",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = Math.Max(15, s * 0.48),
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
            string initial = model.Kind == DockItemKind.MergedFolderStack
                ? (model.SubBadgeText ?? "文件")
                : GetFolderInitial(model.Label);
            if (!string.IsNullOrEmpty(initial))
            {
                g.Children.Add(new Border
                {
                    Background = DockThemeHelper.FreezeBrush(Color.FromArgb(145, 15, 23, 42)),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(3, 0, 3, 0),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, 3, 3),
                    Child = new TextBlock
                    {
                        Text = initial,
                        Foreground = Brushes.White,
                        FontSize = Math.Max(8.5, s * 0.22),
                        FontWeight = FontWeights.Bold
                    }
                });
            }
            return g;
        }

        string glyph = model.Kind switch
        {
            DockItemKind.Control => "\uE9E9",
            DockItemKind.Tools => "\uF0E2",
            DockItemKind.Studio => "\uE713",
            DockItemKind.RecycleBin => "\uE74D",
            _ => "\uE737"
        };
        var tb = new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = Math.Max(14, s * 0.45),
            Foreground = model.Kind == DockItemKind.RecycleBin ? DockThemeHelper.FreezeBrush("#1E293B") : Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (model.Kind == DockItemKind.RecycleBin) _trashGlyph = tb;
        return tb;
    }

}
