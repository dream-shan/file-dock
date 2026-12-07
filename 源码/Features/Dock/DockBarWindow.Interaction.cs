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
    private void OnSlotClicked(DockTileSlot slot)
    {
        var m = slot.Model;
        switch (m.Kind)
        {
            case DockItemKind.PinToggle:
                _shell.TogglePinDockInPlace();
                break;
            case DockItemKind.PinnedApp:
                if (m.IsRunning)
                {
                    DockNative.ActivateWindow(m.RunningGroup!.Windows[0].Handle);
                }
                else if (m.AppEntry != null)
                {
                    TriggerBounce(slot);
                    _shell.Owner.LaunchApplication(m.AppEntry.Id);
                }
                break;
            case DockItemKind.RunningApp:
                if (m.IsRunning) DockNative.ActivateWindow(m.RunningGroup!.Windows[0].Handle);
                break;
            case DockItemKind.AppGroup:
            case DockItemKind.AppLauncher:
            case DockItemKind.MergedFolderStack:
            case DockItemKind.Clock:
            case DockItemKind.Planner:
            case DockItemKind.Performance:
            case DockItemKind.Control:
            case DockItemKind.Tools:
            case DockItemKind.RecycleBin:
                _shell.TogglePopover(m.Id, GetSlotScreenRect(slot));
                break;
            case DockItemKind.FolderStack:
                if (m.PinEntry != null) _shell.TogglePopover(m.Id, GetSlotScreenRect(slot));
                break;
            case DockItemKind.Studio:
                _shell.OpenStudio("look");
                break;
        }
    }

    private void TriggerBounce(DockTileSlot slot)
    {
        if (!_shell.Settings.BounceOnLaunch) return;
        var edge = _shell.EffectiveDockEdge;
        bool horiz = _shell.IsEffectiveHorizontal;
        double dir = edge is DockEdge.Bottom or DockEdge.Right ? -1 : 1;
        var anim = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(560) };
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(dir * 16, KeyTime.FromPercent(0.28), new QuadraticEase { EasingMode = EasingMode.EaseOut }));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromPercent(0.58), new QuadraticEase { EasingMode = EasingMode.EaseIn }));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(dir * 6, KeyTime.FromPercent(0.78), new QuadraticEase { EasingMode = EasingMode.EaseOut }));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromPercent(1.0)));
        slot.Bounce.BeginAnimation(horiz ? TranslateTransform.YProperty : TranslateTransform.XProperty, anim);
    }

    private void HideTooltip()
    {
        if (_tooltipPopup.IsOpen)
            _tooltipPopup.IsOpen = false;
    }

    private CustomPopupPlacement[] PlaceTooltipPopup(Size popupSize, Size targetSize, Point offset)
    {
        const double gap = PillPad + 12;
        Point pt = _shell.EffectiveDockEdge switch
        {
            DockEdge.Top => new Point((targetSize.Width - popupSize.Width) / 2, targetSize.Height + gap),
            DockEdge.Left => new Point(targetSize.Width + gap, (targetSize.Height - popupSize.Height) / 2),
            DockEdge.Right => new Point(-popupSize.Width - gap, (targetSize.Height - popupSize.Height) / 2),
            _ => new Point((targetSize.Width - popupSize.Width) / 2, -popupSize.Height - gap)
        };
        return [new CustomPopupPlacement(pt, PopupPrimaryAxis.Horizontal)];
    }

    private void ShowTooltipFor(DockTileSlot slot)
    {
        if (_closed || !IsVisible || _activePopoverItemId == slot.Model.Id)
        {
            HideTooltip();
            return;
        }
        _tooltipText.Text = slot.Model.Label;
        _tooltipPopup.PlacementTarget = slot.Container;
        if (_tooltipPopup.IsOpen)
        {
            // Force position recalculation cleanly without toggling window layout
            _tooltipPopup.HorizontalOffset += 0.001;
            _tooltipPopup.HorizontalOffset = 0;
        }
        else
        {
            _tooltipPopup.IsOpen = true;
        }
    }

    private void OpenSlotContextMenu(DockTileSlot slot)
    {
        var m = slot.Model;
        var menu = new ContextMenu();
        if (m.Kind == DockItemKind.PinnedApp && m.AppEntry != null)
        {
            AddMenuItem(menu, "打开 / 新建窗口", () => _shell.Owner.LaunchApplication(m.AppEntry.Id));
            if (!string.IsNullOrWhiteSpace(m.AppEntry.Path))
                AddMenuItem(menu, "打开所在位置", () => _shell.Owner.RevealApplicationLocation(m.AppEntry.Path));
            AddMenuItem(menu, "设置启动快捷键…", () => _shell.OpenStudio("keys"));

            if (_shell.Settings.AppGroups.Count > 0)
            {
                var grpMenu = new MenuItem { Header = "移入应用分组" };
                foreach (var g in _shell.Settings.AppGroups)
                {
                    var grp = g;
                    AddMenuItem(grpMenu, grp.Name, () =>
                    {
                        if (!grp.ApplicationIds.Contains(m.AppEntry.Id, StringComparer.OrdinalIgnoreCase))
                            grp.ApplicationIds.Add(m.AppEntry.Id);
                        _shell.ApplySettingsChange();
                        _shell.ShowToast($"已移入分组「{grp.Name}」");
                    });
                }
                menu.Items.Add(grpMenu);
            }
            AddMenuItem(menu, "管理应用分组…", () => _shell.OpenStudio("items"));
            menu.Items.Add(new Separator());
            AddMenuItem(menu, "从 Dock 取消固定", async () => { await _shell.Owner.SetApplicationPinnedAsync(m.AppEntry.Id, false); _shell.QueueDockRefresh(); });
            if (m.IsRunning)
                AddMenuItem(menu, "关闭全部窗口", () => { foreach (var w in m.RunningGroup!.Windows) DockNative.CloseWindow(w.Handle); _shell.QueueDockRefresh(); });
        }
        else if (m.Kind == DockItemKind.AppGroup && m.AppGroup != null)
        {
            AddMenuItem(menu, "展开分组", () => _shell.TogglePopover(m.Id, GetSlotScreenRect(slot)));
            AddMenuItem(menu, "编辑应用分组…", () => _shell.OpenStudio("items"));
            AddMenuItem(menu, "解散此分组（应用回到 Dock）", () =>
            {
                _shell.Settings.AppGroups.RemoveAll(g => string.Equals(g.Id, m.AppGroup.Id, StringComparison.OrdinalIgnoreCase));
                _shell.ApplySettingsChange();
                _shell.ShowToast($"已解散分组「{m.AppGroup.Name}」");
            });
        }
        else if (m.Kind == DockItemKind.RunningApp && m.RunningGroup != null)
        {
            AddMenuItem(menu, "切换到窗口", () => DockNative.ActivateWindow(m.RunningGroup.Windows[0].Handle));
            if (File.Exists(m.RunningGroup.ExecutablePath))
                AddMenuItem(menu, "固定到 Dock", async () => { await _shell.Owner.AddApplicationsAsync([m.RunningGroup.ExecutablePath], pinned: true); _shell.QueueDockRefresh(); });
            AddMenuItem(menu, "关闭窗口", () => { foreach (var w in m.RunningGroup.Windows) DockNative.CloseWindow(w.Handle); _shell.QueueDockRefresh(); });
        }
        else if (m.Kind == DockItemKind.MergedFolderStack)
        {
            AddMenuItem(menu, "打开「我的文件」浮层", () => _shell.TogglePopover(m.Id, GetSlotScreenRect(slot)));
            AddMenuItem(menu, "拆分为独立文件夹图标", () => { _shell.Settings.MergeFolderStacks = false; _shell.ApplySettingsChange(); });
            AddMenuItem(menu, "在工作台管理文件夹…", () => _shell.OpenStudio("files"));
        }
        else if (m.Kind == DockItemKind.FolderStack && m.PinEntry != null)
        {
            AddMenuItem(menu, "在资源管理器中打开", () => { try { FileService.Open(m.PinEntry.Path); } catch { } });
            AddMenuItem(menu, "合并为单个「我的文件」入口", () => { _shell.Settings.MergeFolderStacks = true; _shell.ApplySettingsChange(); });
            AddMenuItem(menu, "在工作台浏览", () => _shell.OpenStudio("files"));
            menu.Items.Add(new Separator());
            AddMenuItem(menu, "从 Dock 隐藏此文件夹", () =>
            {
                if (!_shell.Settings.HiddenStackPinIds.Contains(m.PinEntry.Id))
                    _shell.Settings.HiddenStackPinIds.Add(m.PinEntry.Id);
                _shell.Owner.Persist();
                _shell.QueueDockRefresh();
            });
        }
        else if (m.Kind == DockItemKind.RecycleBin)
        {
            AddMenuItem(menu, "打开回收站", () => RecycleBinService.OpenRecycleBin());
            AddMenuItem(menu, "清空回收站…", () => { RecycleBinService.EmptyRecycleBin(new WindowInteropHelper(this).Handle); UpdateRecycleBinVisual(force: true); });
        }
        else
        {
            AddMenuItem(menu, "Dock 外观与项目设置…", () => _shell.OpenStudio("items"));
        }

        if (!string.IsNullOrEmpty(slot.ZoneId))
        {
            bool horiz = _shell.IsEffectiveHorizontal;
            var zoneSlots = _slots.Where(s => string.Equals(s.ZoneId, slot.ZoneId, StringComparison.OrdinalIgnoreCase)).ToList();
            int itemIdx = zoneSlots.FindIndex(s => ReferenceEquals(s, slot));
            string zoneName = DockSettings.GetZoneDisplayName(slot.ZoneId);
            bool addedSep = false;

            if (zoneSlots.Count > 1 && itemIdx >= 0)
            {
                menu.Items.Add(new Separator());
                addedSep = true;
                var itemOrderMenu = new MenuItem { Header = $"图标位置（同区「{zoneName}」内，也可长按拖动交换）" };
                var visibleIds = zoneSlots.Select(s => s.Model.Id).ToList();

                var itemPrev = new MenuItem
                {
                    Header = horiz ? "向左交换图标" : "向上交换图标",
                    IsEnabled = itemIdx > 0
                };
                itemPrev.Click += (_, _) =>
                {
                    if (itemIdx > 0 && _shell.Settings.SwapZoneItems(slot.ZoneId, visibleIds, slot.Model.Id, zoneSlots[itemIdx - 1].Model.Id))
                        _shell.ApplySettingsChange();
                };
                itemOrderMenu.Items.Add(itemPrev);

                var itemNext = new MenuItem
                {
                    Header = horiz ? "向右交换图标" : "向下交换图标",
                    IsEnabled = itemIdx < zoneSlots.Count - 1
                };
                itemNext.Click += (_, _) =>
                {
                    if (itemIdx < zoneSlots.Count - 1 && _shell.Settings.SwapZoneItems(slot.ZoneId, visibleIds, slot.Model.Id, zoneSlots[itemIdx + 1].Model.Id))
                        _shell.ApplySettingsChange();
                };
                itemOrderMenu.Items.Add(itemNext);

                if (_shell.Settings.HasCustomZoneItemOrder(slot.ZoneId))
                {
                    itemOrderMenu.Items.Add(new Separator());
                    AddMenuItem(itemOrderMenu, $"恢复「{zoneName}」默认图标顺序", () =>
                    {
                        _shell.Settings.ResetZoneItemOrder(slot.ZoneId);
                        _shell.ApplySettingsChange();
                        _shell.ShowToast($"已恢复「{zoneName}」默认图标顺序");
                    });
                }
                menu.Items.Add(itemOrderMenu);
            }

            if (_zoneVisuals.Count > 1)
            {
                int visibleIdx = _zoneVisuals.FindIndex(z => string.Equals(z.ZoneId, slot.ZoneId, StringComparison.OrdinalIgnoreCase));
                if (!addedSep) menu.Items.Add(new Separator());
                var zoneMenu = new MenuItem { Header = $"区块位置「{zoneName}」（拖到其他区块可交换整块）" };
                var movePrev = new MenuItem
                {
                    Header = horiz ? "向左交换区块" : "向上交换区块",
                    IsEnabled = visibleIdx > 0
                };
                movePrev.Click += (_, _) =>
                {
                    if (visibleIdx > 0 && _shell.Settings.SwapZones(slot.ZoneId, _zoneVisuals[visibleIdx - 1].ZoneId))
                        _shell.ApplySettingsChange();
                };
                zoneMenu.Items.Add(movePrev);

                var moveNext = new MenuItem
                {
                    Header = horiz ? "向右交换区块" : "向下交换区块",
                    IsEnabled = visibleIdx >= 0 && visibleIdx < _zoneVisuals.Count - 1
                };
                moveNext.Click += (_, _) =>
                {
                    if (visibleIdx >= 0 && visibleIdx < _zoneVisuals.Count - 1 && _shell.Settings.SwapZones(slot.ZoneId, _zoneVisuals[visibleIdx + 1].ZoneId))
                        _shell.ApplySettingsChange();
                };
                zoneMenu.Items.Add(moveNext);

                if (!_shell.Settings.IsDefaultZoneOrder())
                {
                    zoneMenu.Items.Add(new Separator());
                    AddMenuItem(zoneMenu, "恢复默认区块顺序", () =>
                    {
                        _shell.Settings.ZoneOrder = [.. DockSettings.DefaultZoneOrder];
                        _shell.ApplySettingsChange();
                        _shell.ShowToast("已恢复默认区块顺序");
                    });
                }
                menu.Items.Add(zoneMenu);
            }
        }

        menu.Items.Add(new Separator());
        AddMenuItem(menu, "收起 Dock", () => _shell.CollapseDock(manual: true));
        AddMenuItem(menu, "工作台…", () => _shell.OpenStudio("look"));
        menu.PlacementTarget = slot.Container;
        menu.IsOpen = true;
    }

    private static void AddMenuItem(ItemsControl menu, string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }

    private static bool IsWithinElement(DependencyObject? source, DependencyObject ancestor)
    {
        var cur = source;
        while (cur != null)
        {
            if (ReferenceEquals(cur, ancestor)) return true;
            cur = cur is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(cur)
                : LogicalTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void OnZonePointerDown(string zoneId, MouseButtonEventArgs e)
    {
        if (_closed) return;
        if (e.OriginalSource is DependencyObject src && (IsWithinElement(src, _scrollPrevBtn) || IsWithinElement(src, _scrollNextBtn)))
            return;

        string? hitItemId = null;
        if (e.OriginalSource is DependencyObject dep)
        {
            foreach (var slot in _slots)
            {
                if (string.Equals(slot.ZoneId, zoneId, StringComparison.OrdinalIgnoreCase) && IsWithinElement(dep, slot.Container))
                {
                    hitItemId = slot.Model.Id;
                    break;
                }
            }
        }

        int zoneSlotCount = _slots.Count(s => string.Equals(s.ZoneId, zoneId, StringComparison.OrdinalIgnoreCase));
        if (_zoneVisuals.Count < 2 && (hitItemId == null || zoneSlotCount < 2))
            return;

        _dragSuppressedClick = false;
        _pressZoneId = zoneId;
        _pressItemId = hitItemId;
        _pressOrigin = e.GetPosition(_itemsPanel);
        _longPressTimer.Stop();
        _longPressTimer.Start();
    }

    private void CancelPendingLongPress()
    {
        _longPressTimer.Stop();
        _pressZoneId = null;
        _pressItemId = null;
    }

    private void OnLongPressTimerTick()
    {
        _longPressTimer.Stop();
        if (_closed || !IsVisible || _pressZoneId == null || Mouse.LeftButton != MouseButtonState.Pressed)
        {
            _pressZoneId = null;
            _pressItemId = null;
            return;
        }
        BeginZoneDrag(_pressZoneId, _pressItemId);
    }

    private void BeginZoneDrag(string zoneId, string? itemId)
    {
        int zoneSlotCount = _slots.Count(s => string.Equals(s.ZoneId, zoneId, StringComparison.OrdinalIgnoreCase));
        if (_zoneVisuals.Count < 2 && (itemId == null || zoneSlotCount < 2)) return;

        _isDraggingZone = true;
        _dragSuppressedClick = true;
        _dragSourceZoneId = zoneId;
        _dragSourceItemId = zoneSlotCount >= 2 ? itemId : null;
        _dragTargetZoneId = zoneId;
        _dragTargetItemId = _dragSourceItemId;
        _pressZoneId = null;
        _pressItemId = null;

        _previewDelayTimer.Stop();
        _shell.HideWindowPreview();
        _mouseAxisInPanel = null;
        _lastEvaluatedAxis = null;

        CacheStaticSlotCenters();
        Cursor = Cursors.SizeAll;
        ApplyZoneDragVisuals();

        if (_dragSourceItemId != null)
        {
            var srcSlot = _slots.FirstOrDefault(s => s.Model.Id == _dragSourceItemId);
            string label = srcSlot?.Model.Label ?? DockSettings.GetZoneDisplayName(zoneId);
            string hint = _zoneVisuals.Count >= 2
                ? $"拖动「{label}」：同区内交换图标，拖到其他区块交换整块（Esc 取消）"
                : $"拖动「{label}」至同区其他图标交换位置（Esc 取消）";
            if (srcSlot != null) ShowDragHintForElement(srcSlot.Container, hint);
            else ShowDragHintForZone(zoneId, hint);
        }
        else
        {
            ShowDragHintForZone(zoneId, $"拖动区块「{DockSettings.GetZoneDisplayName(zoneId)}」交换位置（松开确认 · Esc 取消）");
        }

        if (!App.IsSelfTest)
            CaptureMouse();
    }

    internal bool SimulateDragForTest(string sourceZoneId, string? sourceItemId, string targetZoneId, string? targetItemId, bool triggerBackgroundRebuildMidDrag = false)
    {
        BeginZoneDrag(sourceZoneId, sourceItemId);
        if (!_isDraggingZone) return false;
        if (triggerBackgroundRebuildMidDrag)
        {
            RebuildItems(force: false);
            if (!_isDraggingZone) return false;
        }
        _dragTargetZoneId = targetZoneId;
        _dragTargetItemId = string.Equals(sourceZoneId, targetZoneId, StringComparison.OrdinalIgnoreCase) ? targetItemId : null;
        ApplyZoneDragVisuals();
        FinishZoneDrag(commit: true);
        return !_isDraggingZone;
    }

    private void OnDockPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        CancelPendingLongPress();
        if (!_isDraggingZone) return;
        FinishZoneDrag(commit: true);
        e.Handled = true;
    }

    private void OnDockPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        CancelPendingLongPress();
        if (!_isDraggingZone) return;
        FinishZoneDrag(commit: false);
        e.Handled = true;
    }

    private void OnDockLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!_isDraggingZone || _suppressCaptureCancel) return;
        if (Mouse.LeftButton == MouseButtonState.Pressed && IsVisible)
        {
            if (CaptureMouse()) return;
        }
        FinishZoneDrag(commit: false);
    }

    private double GetSlotAxisCenterInItemsPanel(DockTileSlot slot)
    {
        if (!slot.InScrollZone) return slot.StaticCenter;
        double scrollOffset = _shell.IsEffectiveHorizontal ? _appsScrollViewer.HorizontalOffset : _appsScrollViewer.VerticalOffset;
        return _appsScrollOffsetOrigin + slot.StaticCenter - scrollOffset;
    }

    private void UpdateZoneDrag(Point posInItemsPanel)
    {
        if (!_isDraggingZone || _dragSourceZoneId == null) return;
        bool horiz = _shell.IsEffectiveHorizontal;
        double axis = horiz ? posInItemsPanel.X : posInItemsPanel.Y;
        double cross = horiz ? posInItemsPanel.Y : posInItemsPanel.X;
        double crossExtent = horiz ? _itemsPanel.ActualHeight : _itemsPanel.ActualWidth;

        string? nextTargetZone = null;
        string? nextTargetItem = null;

        if (cross >= -120 && cross <= crossExtent + 120 && _zoneVisuals.Count > 0)
        {
            double bestZoneDist = double.MaxValue;
            foreach (var zv in _zoneVisuals)
            {
                if (axis >= zv.StaticStart && axis <= zv.StaticEnd)
                {
                    nextTargetZone = zv.ZoneId;
                    break;
                }
                double center = (zv.StaticStart + zv.StaticEnd) * 0.5;
                double dist = Math.Abs(axis - center);
                if (dist < bestZoneDist)
                {
                    bestZoneDist = dist;
                    nextTargetZone = zv.ZoneId;
                }
            }

            // Inside the same zone: pick the closest icon slot for intra-zone icon swap (strictly non-crossing!)
            if (_dragSourceItemId != null &&
                nextTargetZone != null &&
                string.Equals(nextTargetZone, _dragSourceZoneId, StringComparison.OrdinalIgnoreCase))
            {
                double bestSlotDist = double.MaxValue;
                foreach (var slot in _slots)
                {
                    if (!string.Equals(slot.ZoneId, _dragSourceZoneId, StringComparison.OrdinalIgnoreCase)) continue;
                    double c = GetSlotAxisCenterInItemsPanel(slot);
                    double dist = Math.Abs(axis - c);
                    if (dist < bestSlotDist)
                    {
                        bestSlotDist = dist;
                        nextTargetItem = slot.Model.Id;
                    }
                }
            }
        }

        if (string.Equals(_dragTargetZoneId, nextTargetZone, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_dragTargetItemId, nextTargetItem, StringComparison.OrdinalIgnoreCase))
            return;

        _dragTargetZoneId = nextTargetZone;
        _dragTargetItemId = nextTargetItem;
        ApplyZoneDragVisuals();

        string srcZoneName = DockSettings.GetZoneDisplayName(_dragSourceZoneId);
        if (_dragTargetZoneId == null)
        {
            ShowDragHintForZone(_dragSourceZoneId, "移出过远，松开将取消拖动");
        }
        else if (!string.Equals(_dragTargetZoneId, _dragSourceZoneId, StringComparison.OrdinalIgnoreCase))
        {
            string dstZoneName = DockSettings.GetZoneDisplayName(_dragTargetZoneId);
            ShowDragHintForZone(_dragTargetZoneId, $"松开以交换区块「{srcZoneName}」↔「{dstZoneName}」");
        }
        else if (_dragSourceItemId != null && _dragTargetItemId != null &&
                 !string.Equals(_dragSourceItemId, _dragTargetItemId, StringComparison.OrdinalIgnoreCase))
        {
            var srcSlot = _slots.FirstOrDefault(s => s.Model.Id == _dragSourceItemId);
            var dstSlot = _slots.FirstOrDefault(s => s.Model.Id == _dragTargetItemId);
            string srcLabel = srcSlot?.Model.Label ?? _dragSourceItemId;
            string dstLabel = dstSlot?.Model.Label ?? _dragTargetItemId;
            if (dstSlot != null)
                ShowDragHintForElement(dstSlot.Container, $"松开以交换图标「{srcLabel}」↔「{dstLabel}」");
            else
                ShowDragHintForZone(_dragSourceZoneId, $"松开以交换图标「{srcLabel}」↔「{dstLabel}」");
        }
        else if (_dragSourceItemId != null)
        {
            var srcSlot = _slots.FirstOrDefault(s => s.Model.Id == _dragSourceItemId);
            string label = srcSlot?.Model.Label ?? srcZoneName;
            string hint = _zoneVisuals.Count >= 2
                ? $"拖动「{label}」：同区内交换图标，拖到其他区块交换整块（Esc 取消）"
                : $"拖动「{label}」至同区其他图标交换位置（Esc 取消）";
            if (srcSlot != null) ShowDragHintForElement(srcSlot.Container, hint);
            else ShowDragHintForZone(_dragSourceZoneId, hint);
        }
        else
        {
            ShowDragHintForZone(_dragSourceZoneId, $"拖动区块「{srcZoneName}」至其他区块以交换位置（Esc 取消）");
        }
    }

    private void ApplyZoneDragVisuals()
    {
        bool swappingDifferentZone = _isDraggingZone &&
            _dragTargetZoneId != null &&
            !string.Equals(_dragTargetZoneId, _dragSourceZoneId, StringComparison.OrdinalIgnoreCase);
        bool inItemSwapMode = _isDraggingZone && _dragSourceItemId != null && !swappingDifferentZone;

        foreach (var zv in _zoneVisuals)
        {
            bool isSource = _isDraggingZone && string.Equals(zv.ZoneId, _dragSourceZoneId, StringComparison.OrdinalIgnoreCase);
            bool isTarget = swappingDifferentZone && string.Equals(zv.ZoneId, _dragTargetZoneId, StringComparison.OrdinalIgnoreCase);
            if (isTarget)
            {
                zv.Box.Background = DockThemeHelper.ZoneDragFill(_dark);
                zv.Box.BorderBrush = DockThemeHelper.Accent(_dark);
                zv.Box.BorderThickness = new Thickness(2);
                zv.Box.Opacity = 1.0;
            }
            else if (isSource && inItemSwapMode)
            {
                // Keep source zone crisp and bright while swapping icons inside it
                zv.Box.Background = DockThemeHelper.ZoneBg(_dark);
                zv.Box.BorderBrush = DockThemeHelper.Accent(_dark);
                zv.Box.BorderThickness = new Thickness(1.5);
                zv.Box.Opacity = 1.0;
            }
            else if (isSource)
            {
                zv.Box.Background = DockThemeHelper.ZoneDragFill(_dark);
                zv.Box.BorderBrush = DockThemeHelper.Accent(_dark);
                zv.Box.BorderThickness = new Thickness(1.5);
                zv.Box.Opacity = 0.72;
            }
            else
            {
                zv.Box.Background = DockThemeHelper.ZoneBg(_dark);
                zv.Box.BorderBrush = DockThemeHelper.ZoneBorder(_dark);
                zv.Box.BorderThickness = new Thickness(1);
                zv.Box.Opacity = 1.0;
            }
        }

        foreach (var slot in _slots)
        {
            bool isSrcItem = inItemSwapMode && string.Equals(slot.Model.Id, _dragSourceItemId, StringComparison.OrdinalIgnoreCase);
            bool isDstItem = inItemSwapMode && !isSrcItem && string.Equals(slot.Model.Id, _dragTargetItemId, StringComparison.OrdinalIgnoreCase);
            if (isDstItem)
            {
                slot.Tile.Opacity = 1.0;
                slot.Tile.BorderThickness = new Thickness(3);
                slot.Tile.BorderBrush = DockThemeHelper.Accent(_dark);
                slot.TargetScale = 1.12;
            }
            else if (isSrcItem)
            {
                slot.Tile.Opacity = 0.45;
                slot.Tile.BorderThickness = new Thickness(2);
                slot.Tile.BorderBrush = DockThemeHelper.Accent(_dark);
                slot.TargetScale = 0.90;
            }
            else
            {
                slot.Tile.Opacity = 1.0;
                bool activePop = _activePopoverItemId != null && slot.Model.Id == _activePopoverItemId;
                slot.Tile.BorderThickness = new Thickness(activePop ? 2 : 0.75);
                slot.Tile.BorderBrush = activePop
                    ? DockThemeHelper.Accent(_dark)
                    : DockThemeHelper.FreezeBrush(Color.FromArgb(65, 255, 255, 255));
                if (_isDraggingZone) slot.TargetScale = 1.0;
            }
        }
        HookRendering();
    }

    private void ShowDragHintForZone(string zoneId, string text)
    {
        var zv = _zoneVisuals.FirstOrDefault(z => string.Equals(z.ZoneId, zoneId, StringComparison.OrdinalIgnoreCase));
        if (zv != null) ShowDragHintForElement(zv.Box, text);
    }

    private void ShowDragHintForElement(UIElement target, string text)
    {
        if (_closed || !IsVisible) return;
        _suppressCaptureCancel = true;
        try
        {
            _tooltipText.Text = text;
            _tooltipPopup.PlacementTarget = target;
            if (_tooltipPopup.IsOpen)
            {
                _tooltipPopup.HorizontalOffset += 0.001;
                _tooltipPopup.HorizontalOffset = 0;
            }
            else
            {
                _tooltipPopup.IsOpen = true;
            }
        }
        finally
        {
            _suppressCaptureCancel = false;
        }
    }

    private void FinishZoneDrag(bool commit)
    {
        CancelPendingLongPress();
        if (!_isDraggingZone) return;

        string? srcZone = _dragSourceZoneId;
        string? dstZone = _dragTargetZoneId;
        string? srcItem = _dragSourceItemId;
        string? dstItem = _dragTargetItemId;
        bool pendingRebuild = _pendingRebuildAfterDrag;
        _pendingRebuildAfterDrag = false;
        _isDraggingZone = false;
        _dragSourceZoneId = null;
        _dragSourceItemId = null;
        _dragTargetZoneId = null;
        _dragTargetItemId = null;

        if (IsMouseCaptured)
            ReleaseMouseCapture();
        ClearValue(CursorProperty);
        foreach (var slot in _slots) slot.TargetScale = 1.0;
        ApplyZoneDragVisuals();
        HideTooltip();

        bool committedChange = false;
        if (commit && srcZone != null && dstZone != null)
        {
            if (!string.Equals(srcZone, dstZone, StringComparison.OrdinalIgnoreCase))
            {
                if (_shell.Settings.SwapZones(srcZone, dstZone))
                {
                    committedChange = true;
                    _shell.ApplySettingsChange();
                    _shell.ShowToast($"已交换区块「{DockSettings.GetZoneDisplayName(srcZone)}」↔「{DockSettings.GetZoneDisplayName(dstZone)}」");
                }
            }
            else if (srcItem != null && dstItem != null && !string.Equals(srcItem, dstItem, StringComparison.OrdinalIgnoreCase))
            {
                var zoneSlots = _slots.Where(s => string.Equals(s.ZoneId, srcZone, StringComparison.OrdinalIgnoreCase)).ToList();
                var visibleIds = zoneSlots.Select(s => s.Model.Id).ToList();
                string srcLabel = zoneSlots.FirstOrDefault(s => s.Model.Id == srcItem)?.Model.Label ?? srcItem;
                string dstLabel = zoneSlots.FirstOrDefault(s => s.Model.Id == dstItem)?.Model.Label ?? dstItem;
                if (_shell.Settings.SwapZoneItems(srcZone, visibleIds, srcItem, dstItem))
                {
                    committedChange = true;
                    _shell.ApplySettingsChange();
                    _shell.ShowToast($"已交换图标「{srcLabel}」↔「{dstLabel}」");
                }
            }
        }

        if (!committedChange && pendingRebuild && !_closed)
            RebuildItems(force: false);
    }

    private void OnDockMouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(_itemsPanel);
        if (_isDraggingZone)
        {
            if (Mouse.LeftButton != MouseButtonState.Pressed)
            {
                FinishZoneDrag(commit: true);
                return;
            }
            UpdateZoneDrag(pos);
            return;
        }
        if (_pressZoneId != null)
        {
            if (Mouse.LeftButton != MouseButtonState.Pressed)
            {
                CancelPendingLongPress();
            }
            else if (Math.Abs(pos.X - _pressOrigin.X) >= DragStartDistance ||
                     Math.Abs(pos.Y - _pressOrigin.Y) >= DragStartDistance)
            {
                string zoneId = _pressZoneId;
                string? itemId = _pressItemId;
                _longPressTimer.Stop();
                BeginZoneDrag(zoneId, itemId);
                UpdateZoneDrag(pos);
                return;
            }
        }
        if (!_shell.Settings.MagnificationEnabled || _shell.Settings.MagnificationScale <= 1.01) return;
        double axis = _shell.IsEffectiveHorizontal ? pos.X : pos.Y;
        // Deadzone prevents micro-jitter from re-triggering target recalculations
        if (_lastEvaluatedAxis is double prev && Math.Abs(axis - prev) < 1.5)
            return;
        _lastEvaluatedAxis = axis;
        _mouseAxisInPanel = axis;
        ComputeMagnificationTargets();
        HookRendering();
    }

    private void OnDockMouseLeave(object sender, MouseEventArgs e)
    {
        if (_isDraggingZone) return;
        CancelPendingLongPress();
        _mouseAxisInPanel = null;
        _lastEvaluatedAxis = null;
        _hoveredSlot = null;
        HideTooltip();
        _previewDelayTimer.Stop();
        _shell.ScheduleHideWindowPreview();
        ComputeMagnificationTargets();
        HookRendering();
        _autoHideAfterRevealTimer.Stop();
        _autoHideAfterRevealTimer.Start();
    }

    internal static double ComputeCosineMagnification(double distance, double baseSize, double maxScale)
    {
        double range = baseSize * 2.8;
        if (maxScale <= 1.0 || distance >= range) return 1.0;
        return 1.0 + (maxScale - 1.0) * (1.0 + Math.Cos(Math.PI * distance / range)) * 0.5;
    }

    private void ComputeMagnificationTargets()
    {
        bool horiz = _shell.IsEffectiveHorizontal;
        double baseSize = _effectiveIconSize;
        bool wavePush = _shell.Settings.MagnificationWavePush;
        double configuredMax = _shell.Settings.MagnificationEnabled ? _shell.Settings.MagnificationScale : 1.0;
        // Default in-place mode uses a crisp, non-overlapping lift/scale (zero container mutation -> zero flicker!)
        double maxScale = wavePush
            ? configuredMax
            : Math.Min(configuredMax, _appsOverflow ? 1.15 : 1.24);
        double scrollOffset = horiz ? _appsScrollViewer.HorizontalOffset : _appsScrollViewer.VerticalOffset;

        foreach (var slot in _slots)
        {
            if (_mouseAxisInPanel is not double cursor)
            {
                slot.TargetScale = 1.0;
                continue;
            }
            // Strictly use cached static logical slot centers — NEVER read live mutated layout bounds!
            double center = slot.InScrollZone
                ? (_appsScrollOffsetOrigin + slot.StaticCenter - scrollOffset)
                : slot.StaticCenter;
            if (!wavePush)
            {
                // Tight single-icon focus in default in-place mode so adjacent icons stay rock steady
                double dist = Math.Abs(cursor - center);
                double tightRange = baseSize * 1.15;
                slot.TargetScale = dist >= tightRange
                    ? 1.0
                    : 1.0 + (maxScale - 1.0) * (1.0 + Math.Cos(Math.PI * dist / tightRange)) * 0.5;
            }
            else
            {
                slot.TargetScale = ComputeCosineMagnification(Math.Abs(cursor - center), baseSize, maxScale);
            }
        }
    }

    private void HookRendering()
    {
        if (_renderingHooked) return;
        _renderingHooked = true;
        CompositionTarget.Rendering += OnRenderFrame;
    }

    private void UnhookRendering()
    {
        if (!_renderingHooked) return;
        _renderingHooked = false;
        CompositionTarget.Rendering -= OnRenderFrame;
    }

    private void OnRenderFrame(object? sender, EventArgs e)
    {
        bool moving = false;
        bool wavePush = _shell.Settings.MagnificationWavePush;
        bool horiz = _shell.IsEffectiveHorizontal;
        var edge = _shell.EffectiveDockEdge;
        double liftDir = edge is DockEdge.Bottom or DockEdge.Right ? -1.0 : 1.0;

        foreach (var slot in _slots)
        {
            double diff = slot.TargetScale - slot.CurrentScale;
            if (Math.Abs(diff) < 0.004)
            {
                slot.CurrentScale = slot.TargetScale;
            }
            else
            {
                slot.CurrentScale += diff * 0.30;
                moving = true;
            }
            slot.Scale.ScaleX = slot.CurrentScale;
            slot.Scale.ScaleY = slot.CurrentScale;

            if (wavePush && !_isDraggingZone && (!slot.InScrollZone || !_appsOverflow))
            {
                slot.HoverLift.X = 0;
                slot.HoverLift.Y = 0;
                double pad = (_effectiveIconSize * (slot.CurrentScale - 1.0)) * 0.40;
                if (horiz)
                    slot.Container.Width = _effectiveIconSize + pad;
                else
                    slot.Container.Height = _effectiveIconSize + pad;
            }
            else
            {
                // Zero container size mutation -> impossible for adjacent icons to shift & oscillate!
                double liftProgress = Math.Clamp((slot.CurrentScale - 1.0) / 0.22, 0.0, 1.0);
                double liftPx = (slot.InScrollZone && _appsOverflow ? 0.0 : 3.5) * liftProgress * liftDir;
                if (horiz) { slot.HoverLift.X = 0; slot.HoverLift.Y = liftPx; }
                else { slot.HoverLift.X = liftPx; slot.HoverLift.Y = 0; }
            }
        }
        if (!moving)
            UnhookRendering();
    }

    private void OnDockDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDockDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;
        e.Handled = true;
        var apps = files.Where(ApplicationEntry.Supported).Where(File.Exists).ToArray();
        var dirs = files.Where(Directory.Exists).ToArray();
        if (apps.Length > 0) await _shell.Owner.AddApplicationsAsync(apps, pinned: true);
        if (dirs.Length > 0) _shell.Owner.AddPins(dirs);
        _shell.QueueDockRefresh();
    }

    private void OnSlotDrop(DockTileSlot slot, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;
        if (slot.Model.Kind == DockItemKind.RecycleBin)
        {
            e.Handled = true;
            if (RecycleBinService.SendToRecycleBin(files))
            {
                UpdateRecycleBinVisual(force: true);
                _shell.ShowToast($"已将 {files.Length} 个项目移至回收站");
            }
        }
        else if (slot.Model.Kind is DockItemKind.PinnedApp or DockItemKind.RunningApp)
        {
            string? exe = slot.Model.AppEntry?.Path ?? slot.Model.RunningGroup?.ExecutablePath;
            if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe) && !files.All(ApplicationEntry.Supported))
            {
                e.Handled = true;
                try
                {
                    string arg = string.Join(" ", files.Select(f => $"\"{f}\""));
                    using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, arg) { UseShellExecute = true });
                    TriggerBounce(slot);
                }
                catch { }
            }
        }
    }

    private ImageSource? GetCachedFileIcon(string? path) =>
        _shell.WindowTracker.TryGetCachedIcon(path);
}
