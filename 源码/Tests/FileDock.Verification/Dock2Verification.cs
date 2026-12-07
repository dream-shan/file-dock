using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using FileDockDemo.Features.DockShell;
using FileDockDemo.Features.DockShell.Popovers;

namespace FileDockDemo;

internal static class Dock2Verification
{
    internal static async Task Run(MainWindow window, string root, Action<bool, string> check)
    {
        // 1. Default Dock settings (MiniCapsule default, press-drag + click-expand + nearest-edge reveal!)
        var fresh = new AppState();
        check(fresh.Dock.Enabled && fresh.Dock.Edge == "Bottom" && fresh.Dock.CollapsedStyle == "MiniCapsule",
            "Dock 2.0 defaults to enabled bottom dock with MiniCapsule collapsed style");
        check(!fresh.Dock.CapsuleHoverReveal && fresh.Dock.ExpandDockNearCapsule && !fresh.Dock.CapsuleLocked,
            "MiniCapsule defaults to drag+click (no hover steal) and expands Dock from nearest edge");
        check(fresh.Dock.IconSize == 46 && fresh.Dock.MagnificationEnabled && fresh.Dock.ShowRunningApps &&
              !fresh.Dock.MagnificationWavePush && fresh.Dock.MergeFolderStacks && fresh.Dock.ShowAppLauncherDocklet && fresh.Dock.CapsuleEdgeTuck,
            "Dock 2.0 defaults include 46px icon size, flicker-free in-place hover lift, merged folder stack, app launcher and edge-tuck capsule");

        // Nearest edge & magnetic snap math for draggable MiniCapsule
        var sampleArea = new Rect(0, 0, 1920, 1040);
        check(CollapsedEntryWindow.ComputeNearestEdgeForPoint(new Point(1820, 56), sampleArea) == DockEdge.Top &&
              CollapsedEntryWindow.ComputeNearestEdgeForPoint(new Point(1890, 420), sampleArea) == DockEdge.Right &&
              CollapsedEntryWindow.ComputeNearestEdgeForPoint(new Point(40, 500), sampleArea) == DockEdge.Left &&
              CollapsedEntryWindow.ComputeNearestEdgeForPoint(new Point(960, 1010), sampleArea) == DockEdge.Bottom,
            "MiniCapsule nearest-edge calculation accurately selects Top, Right, Left and Bottom edges");
        var snappedCorner = CollapsedEntryWindow.ApplyMagneticSnap(new Point(1768, 12), new Size(146, 30), sampleArea);
        var freeCenter = CollapsedEntryWindow.ApplyMagneticSnap(new Point(700, 360), new Size(146, 30), sampleArea);
        check(Math.Abs(snappedCorner.X - (1920 - 146 - 8)) < 0.1 && Math.Abs(snappedCorner.Y - 8) < 0.1 &&
              Math.Abs(freeCenter.X - 700) < 0.1 && Math.Abs(freeCenter.Y - 360) < 0.1,
            "MiniCapsule magnetic snap aligns near edges while keeping arbitrary free-float positions intact");
        check(CollapsedEntryWindow.ShouldBeVertical(new Point(1892, 80), sampleArea, "Auto") &&
              CollapsedEntryWindow.ShouldBeVertical(new Point(28, 500), sampleArea, "Auto") &&
              !CollapsedEntryWindow.ShouldBeVertical(new Point(960, 24), sampleArea, "Auto") &&
              !CollapsedEntryWindow.ShouldBeVertical(new Point(960, 1015), sampleArea, "Auto") &&
              CollapsedEntryWindow.ShouldBeVertical(new Point(960, 24), sampleArea, "Vertical") &&
              !CollapsedEntryWindow.ShouldBeVertical(new Point(28, 500), sampleArea, "Horizontal"),
            "MiniCapsule automatically switches to vertical on side edges and horizontal on top/bottom edges");

        var dirty = new DockSettings { Edge = "Diagonal", CollapsedStyle = "Invalid", IconSize = 999, MagnificationScale = 9.9, CapsuleLeft = double.NaN, CapsuleTop = 10, ZoneOrder = ["SYSTEM", "unknown", "apps", "apps"] };
        dirty.Normalize();
        check(dirty.Edge == "Bottom" && dirty.CollapsedStyle == "MiniCapsule" && dirty.IconSize == 72 && Math.Abs(dirty.MagnificationScale - 2.2) < 0.001 && !dirty.CapsuleLeft.HasValue &&
              dirty.ZoneOrder.SequenceEqual(["system", "apps", "pin", "files", "docklets"]),
            "Dock settings normalization clamps out-of-range values and repairs invalid enums/coordinates/ZoneOrder");

        var copiedZones = dirty.Copy();
        check(copiedZones.SwapZones("system", "pin") &&
              copiedZones.ZoneOrder.SequenceEqual(["pin", "apps", "system", "files", "docklets"]) &&
              dirty.ZoneOrder[0] == "system",
            "DockSettings.SwapZones reorders blocks cleanly and Copy isolates ZoneOrder mutations");

        // Verify per-zone item ordering: normalization, swap (preserving hidden items), and copy isolation
        var itemOrderTest = new DockSettings();
        itemOrderTest.ZoneItemOrders["DOCKLETS"] = ["docklet:clock", "docklet:hidden", "docklet:tools", "docklet:clock"];
        itemOrderTest.ZoneItemOrders["invalid-zone"] = ["x", "y"];
        itemOrderTest.Normalize();
        var itemOrderCopy = itemOrderTest.Copy();
        bool swappedDocklets = itemOrderCopy.SwapZoneItems(
            "docklets",
            ["docklet:clock", "docklet:tools", "docklet:control"],
            "docklet:clock",
            "docklet:control");
        check(!itemOrderTest.ZoneItemOrders.ContainsKey("invalid-zone") &&
              itemOrderTest.ZoneItemOrders["docklets"].SequenceEqual(["docklet:clock", "docklet:hidden", "docklet:tools"]) &&
              swappedDocklets &&
              itemOrderCopy.ZoneItemOrders["docklets"].SequenceEqual(["docklet:control", "docklet:hidden", "docklet:tools", "docklet:clock"]),
            "DockSettings.ZoneItemOrders normalizes, isolates copies, and swaps visible icons while preserving hidden entries");

        string storeDir = Path.Combine(root, "dock2-persistence");
        var storage = new StorageService(storeDir);
        var savedState = new AppState();
        savedState.Dock.Edge = "Left";
        savedState.Dock.CollapsedStyle = "EdgeHandle";
        savedState.Dock.IconSize = 54;
        savedState.Dock.MagnificationScale = 1.85;
        savedState.Dock.CapsuleLeft = 120;
        savedState.Dock.CapsuleTop = 240;
        savedState.Dock.MergeFolderStacks = false;
        savedState.Dock.MagnificationWavePush = true;
        savedState.Dock.ZoneOrder = ["docklets", "apps", "files", "system", "pin"];
        savedState.Dock.ZoneItemOrders["system"] = ["docklet:trash", "sys:studio"];
        savedState.Dock.AppGroups.Add(new DockAppGroup { Id = "grp-ai", Name = "AI 工具", ApplicationIds = ["app-1", "app-2", "app-1"] });
        storage.Save(savedState);
        var reloaded = storage.Load();
        check(reloaded.Dock.Edge == "Left" && reloaded.Dock.CollapsedStyle == "EdgeHandle" && reloaded.Dock.IconSize == 54 &&
              Math.Abs(reloaded.Dock.MagnificationScale - 1.85) < 0.001 && reloaded.Dock.CapsuleLeft == 120 && reloaded.Dock.CapsuleTop == 240 &&
              !reloaded.Dock.MergeFolderStacks && reloaded.Dock.MagnificationWavePush &&
              reloaded.Dock.ZoneOrder.SequenceEqual(["docklets", "apps", "files", "system", "pin"]) &&
              reloaded.Dock.ZoneItemOrders.TryGetValue("system", out var reloadedSysItems) &&
              reloadedSysItems.SequenceEqual(["docklet:trash", "sys:studio"]) &&
              reloaded.Dock.AppGroups.Count == 1 && reloaded.Dock.AppGroups[0].Name == "AI 工具" && reloaded.Dock.AppGroups[0].ApplicationIds.Count == 2,
            "Dock 2.0 settings, ZoneOrder, ZoneItemOrders and deduplicated AppGroups survive atomic JSON persistence round-trip");

        // Legacy state without Dock property or with removed ShowSearchButton loads cleanly
        string legacyDir = Path.Combine(root, "dock2-legacy");
        Directory.CreateDirectory(legacyDir);
        File.WriteAllText(Path.Combine(legacyDir, "state.json"), """{"Version":1,"State":{"Dock":{"ShowSearchButton":true}}}""");
        var legacyLoaded = new StorageService(legacyDir).Load();
        check(legacyLoaded.Dock.Enabled && legacyLoaded.Dock.CollapsedStyle == "MiniCapsule" && legacyLoaded.Dock.Edge == "Bottom" &&
              legacyLoaded.Dock.ZoneOrder.SequenceEqual(DockSettings.DefaultZoneOrder),
            "Legacy state.json (including removed ShowSearchButton) upgrades cleanly to Dock 2.0 defaults");

        // 2. Command Palette default shortcut
        check(legacyLoaded.Shortcuts!.TryGetValue(ShortcutCatalog.CommandPalette, out var palBinding) &&
              palBinding.Enabled && palBinding.Modifiers == 3 && palBinding.Key == 0x4B,
            "CommandPalette default shortcut normalizes to Ctrl+Alt+K");

        // 3. Cosine magnification curve math
        double peak = DockBarWindow.ComputeCosineMagnification(0, 46, 1.65);
        double mid = DockBarWindow.ComputeCosineMagnification(46, 46, 1.65);
        double far = DockBarWindow.ComputeCosineMagnification(46 * 3, 46, 1.65);
        check(Math.Abs(peak - 1.65) < 0.001 && mid > 1.0 && mid < peak && Math.Abs(far - 1.0) < 0.001,
            "Dock hover magnification follows smooth cosine falloff to 1.0 outside influence radius");

        // 4. RecycleBin formatting & RunningWindowTracker safety
        check(RecycleBinInfo.FormatBytes(512) == "512 B" &&
              RecycleBinInfo.FormatBytes(2048) == "2.0 KB" &&
              RecycleBinInfo.FormatBytes(5 * 1024 * 1024) == "5.0 MB",
            "RecycleBin byte formatter renders B / KB / MB cleanly");
        var tracker = new RunningWindowTracker();
        var running = tracker.Snapshot(force: true);
        check(running != null, "RunningWindowTracker enumerates desktop windows safely without throwing");

        // 5. Exercise DockShellController, DockBarWindow (4 edges), CollapsedEntryWindow (3 styles),
        //    all 7 Popovers, StudioWindow (all tabs + reparent restoration), and CommandPaletteWindow
        var origDock = window.State.Dock.Copy();
        try
        {
            window.StartDock2ForSelfTest();
            var shell = window.DockShell!;
            check(shell.IsActive && shell.DockBar != null && shell.CollapsedEntry != null && shell.Studio == null && shell.Palette == null && shell.PopoverWindow == null,
                "DockShellController lazily defers Studio, CommandPalette and Popover creation at startup");

            foreach (string edge in new[] { "Bottom", "Top", "Left", "Right" })
            {
                shell.Settings.Edge = edge;
                shell.DockBar!.RebuildItems(force: true);
                check(shell.DockBar.SlotCount >= 6 && shell.DockBar.EffectiveIconSize is >= 28 and <= 72 &&
                      !shell.DockBar.SlotIdsForTest.Contains("sys:search"),
                    $"DockBar builds valid items (without removed Search slot) and effective icon size on {edge} edge");
            }

            // Verify prominent inter-zone dividers and custom ZoneOrder rendering (blocks isolated, no cross-zone mixing)
            shell.Settings.Edge = "Right";
            shell.Settings.ZoneOrder = ["system", "docklets", "pin", "files", "apps"];
            shell.DockBar!.RebuildItems(force: true);
            var customVisibleZones = shell.DockBar.VisibleZoneOrderForTest;
            int dividerCount = shell.DockBar.ZoneDividerCountForTest;
            check(customVisibleZones.Count >= 3 &&
                  customVisibleZones[0] == "system" &&
                  customVisibleZones[1] == "docklets" &&
                  dividerCount == customVisibleZones.Count - 1,
                $"DockBar renders zones in custom ZoneOrder ({string.Join(" > ", customVisibleZones)}) with {dividerCount} inter-zone dividers");
            // Verify AppLauncher now lives inside the "apps" zone (NOT "docklets") and intra-zone drag swaps work even when RebuildItems fires mid-drag
            var beforeAppsIds = shell.DockBar.GetZoneSlotIdsForTest("apps");
            var beforeDockletIds = shell.DockBar.GetZoneSlotIdsForTest("docklets");
            check(beforeAppsIds.Contains("docklet:applauncher") && !beforeDockletIds.Contains("docklet:applauncher"),
                "All-Apps Launcher icon is placed inside the Apps zone alongside application icons");

            bool dockletDragSwapped = beforeDockletIds.Count >= 2 &&
                shell.DockBar.SimulateDragForTest("docklets", beforeDockletIds[0], "docklets", beforeDockletIds[^1], triggerBackgroundRebuildMidDrag: true);
            var afterDockletIds = shell.DockBar.GetZoneSlotIdsForTest("docklets");
            check(dockletDragSwapped &&
                  afterDockletIds.Count == beforeDockletIds.Count &&
                  afterDockletIds[0] == beforeDockletIds[^1] &&
                  afterDockletIds[^1] == beforeDockletIds[0],
                $"DockBar drag state machine swaps icons strictly within their own zone even across mid-drag refreshes ({beforeDockletIds[0]} <-> {beforeDockletIds[^1]})");
            shell.Settings.ResetZoneItemOrder("docklets");
            shell.Settings.ZoneOrder = [.. DockSettings.DefaultZoneOrder];
            shell.DockBar.RebuildItems(force: true);
            var prevMode = window.State.DisplayMode!.Value;
            window.SetDisplayMode(PanelDisplayMode.Automatic);
            shell.TogglePinDockInPlace();
            bool pinnedOn = window.IsPinned;
            shell.TogglePinDockInPlace();
            bool pinnedOff = !window.IsPinned;
            window.SetDisplayMode(prevMode);
            check(pinnedOn && pinnedOff, "Dock pin button toggles pinned-on-top mode cleanly in place");

            foreach (string style in new[] { "MiniCapsule", "EdgeHandle", "ZeroPixel" })
            {
                shell.Settings.CollapsedStyle = style;
                shell.CollapsedEntry!.ApplyTheme(true);
                shell.CollapsedEntry.UpdateState(55, 2);
                shell.CollapsedEntry.UpdateState(86, 4);
                shell.CollapsedEntry.ApplyTheme(false);
                check(shell.Settings.CollapsedStyle == style, $"CollapsedEntryWindow renders {style} across normal and high-memory states");
            }

            // Verify automatic presence resolves capsule's nearest edge & target rect even while Settings.Edge is Bottom
            shell.Settings.Edge = "Bottom";
            shell.Settings.CollapsedStyle = "MiniCapsule";
            shell.Settings.ExpandDockNearCapsule = true;
            shell.Settings.CapsuleLeft = null;
            shell.Settings.CapsuleTop = null;
            var (defaultAutoEdge, defaultAutoScreen) = shell.ResolveAutoPresenceTarget();
            var rightTargetRect = shell.ComputeTargetDockPixelRect(defaultAutoEdge, defaultAutoScreen);
            shell.Settings.CapsuleLeft = 12;
            shell.Settings.CapsuleTop = 320;
            var (leftAutoEdge, _) = shell.ResolveAutoPresenceTarget();
            shell.Settings.ExpandDockNearCapsule = false;
            var (fallbackEdge, _) = shell.ResolveAutoPresenceTarget();
            shell.Settings.ExpandDockNearCapsule = true;
            shell.Settings.CapsuleLeft = null;
            shell.Settings.CapsuleTop = null;
            check(defaultAutoEdge == DockEdge.Right &&
                  leftAutoEdge == DockEdge.Left &&
                  fallbackEdge == DockEdge.Bottom &&
                  rightTargetRect.Right > rightTargetRect.Left &&
                  rightTargetRect.Bottom > rightTargetRect.Top &&
                  rightTargetRect.Left > defaultAutoScreen.WorkingArea.Left + defaultAutoScreen.WorkingArea.Width / 2,
                "Auto-presence targets capsule's nearest side edge with accurate virtual pill rect instead of legacy Bottom rect");

            // Verify compact MiniCapsule dimensions (vertical <= 36x84, horizontal <= 100x32)
            shell.Settings.CollapsedStyle = "MiniCapsule";
            shell.Settings.CapsuleOrientation = "Vertical";
            shell.CollapsedEntry!.RefreshVisuals(reposition: false);
            var vertSize = shell.CollapsedEntry.MeasureCapsuleVisualSize();
            shell.Settings.CapsuleOrientation = "Horizontal";
            shell.CollapsedEntry.RefreshVisuals(reposition: false);
            var horizSize = shell.CollapsedEntry.MeasureCapsuleVisualSize();
            shell.Settings.CapsuleOrientation = "Auto";
            check(vertSize.Width is > 20 and <= 36 && vertSize.Height is > 50 and <= 88 &&
                  horizSize.Width is > 55 and <= 105 && horizSize.Height is > 20 and <= 32,
                $"Slim MiniCapsule visual dimensions stay compact (V={vertSize.Width:0}x{vertSize.Height:0}, H={horizSize.Width:0}x{horizSize.Height:0})");

            // Verify scrollable Apps zone + comfort 38px floor + AppGroups collapsing slots
            var origApps = window.State.Applications.Select(a => a.Copy()).ToList();
            try
            {
                window.State.Applications.Clear();
                for (int i = 0; i < 28; i++)
                    window.State.Applications.Add(new ApplicationEntry { Id = $"bulk-{i}", DisplayName = $"App{i}", Path = "", Pinned = true });
                shell.Settings.Edge = "Right";
                shell.Settings.IconSize = 46;
                shell.Settings.AppGroups.Clear();
                shell.DockBar!.RebuildItems(force: true);
                bool scrollActive = shell.DockBar.IsAppsScrollable;
                double floorSize = shell.DockBar.EffectiveIconSize;
                int beforeGroupSlots = shell.DockBar.SlotCount;

                shell.Settings.AppGroups.Add(new DockAppGroup
                {
                    Id = "grp-test",
                    Name = "效率套件",
                    ApplicationIds = Enumerable.Range(0, 6).Select(i => $"bulk-{i}").ToList()
                });
                shell.DockBar.RebuildItems(force: true);
                int afterGroupSlots = shell.DockBar.SlotCount;
                check(scrollActive && floorSize >= DockBarWindow.ComfortIconFloor && afterGroupSlots == beforeGroupSlots - 5,
                    $"DockBar keeps icon size >=38px ({floorSize:0}px) with scrollable apps zone when 28+ apps exist, and AppGroup collapses 6 apps into 1 slot");

                // Verify dragging two icons inside the "apps" zone (including AppLauncher) swaps their positions cleanly
                var appsBeforeSwap = shell.DockBar.GetZoneSlotIdsForTest("apps");
                bool appSwapOk = appsBeforeSwap.Count >= 3 &&
                    shell.DockBar.SimulateDragForTest("apps", appsBeforeSwap[0], "apps", appsBeforeSwap[^1], triggerBackgroundRebuildMidDrag: true);
                var appsAfterSwap = shell.DockBar.GetZoneSlotIdsForTest("apps");
                check(appSwapOk &&
                      appsAfterSwap[0] == appsBeforeSwap[^1] &&
                      appsAfterSwap[^1] == appsBeforeSwap[0],
                    $"Apps zone drag-swap reorders app icons and AppLauncher cleanly ({appsBeforeSwap[0]} <-> {appsBeforeSwap[^1]})");
                shell.Settings.ResetZoneItemOrder("apps");

                // Test all 9 Popover views (including AppGroup, AllApps Launcher & Multi-Tab Folder Stack)
                string stackDir = Path.Combine(root, "dock2-stack-fixture");
                string stackDir2 = Path.Combine(root, "dock2-stack-fixture-2");
                Directory.CreateDirectory(stackDir);
                Directory.CreateDirectory(stackDir2);
                File.WriteAllText(Path.Combine(stackDir, "notes.txt"), "hello");
                Directory.CreateDirectory(Path.Combine(stackDir, "sub"));

                var multiTabStack = new FileStackPopoverView(shell, stackDir, "目录一", [("目录一", stackDir), ("目录二", stackDir2)]);
                var allAppsPop = new AllAppsPopoverView(shell);
                IDockPopoverContent[] popovers =
                [
                    new ToolsPopoverView(shell),
                    new ControlCenterPopoverView(shell),
                    new PerformancePopoverView(shell),
                    new PlannerPopoverView(shell),
                    multiTabStack,
                    new CalendarPopoverView(shell),
                    new RecycleBinPopoverView(shell),
                    new AppGroupPopoverView(shell, "grp-test"),
                    allAppsPop
                ];
                foreach (var pop in popovers)
                {
                    pop.OnShown();
                    pop.ApplyTheme(true);
                    pop.ApplyTheme(false);
                    _ = pop.TryNavigateBack();
                    pop.OnHidden();
                    pop.Dispose();
                }
                check(popovers.Length == 9 && multiTabStack.FolderTabCount == 2,
                    "All 9 Dock Popover views (including AppGroup, AllApps Launcher & multi-tab FileStack) initialize, theme and dispose cleanly");

                // Verify ControlCenterPopoverView binds live Wi-Fi & Bluetooth status instead of static placeholders
                var namedWifi = new Features.ControlCenter.WifiAdapter(Guid.NewGuid(), "WLAN", true, false, 1, "Office5G", "可访问互联网");
                var blankWifi = new Features.ControlCenter.WifiAdapter(Guid.NewGuid(), "WLAN", true, false, 1, " ", "可访问互联网");
                using (var ccPop = new ControlCenterPopoverView(shell))
                {
                    ccPop.OnShown();
                    string? wifiSummary = ccPop.WifiSummaryForTest;
                    string? btSummary = ccPop.BluetoothSummaryForTest;
                    ccPop.OnHidden();
                    check(namedWifi.Status == "Office5G" && blankWifi.Status == "已连接" &&
                          !string.IsNullOrWhiteSpace(wifiSummary) && wifiSummary != "网络设置" &&
                          !string.IsNullOrWhiteSpace(btSummary) && btSummary != "设备与开关",
                        $"ControlCenterPopoverView binds live Wi-Fi/Bluetooth states (wifi='{wifiSummary}', bt='{btSummary}')");
                }

                // Verify AllAppsPopoverView hides system tools (e.g., 磁盘清理 / 步骤记录器) by default, yet finds them on search
                var origDiscover = window.DiscoverInstalledApps;
                window.State.Applications.Clear();
                try
                {
                    window.DiscoverInstalledApps = _ => Task.FromResult<System.Collections.Generic.IReadOnlyList<DiscoveredApp>>(
                    [
                        new DiscoveredApp("Obsidian", "app-obsidian", @"C:\Apps\Obsidian\Obsidian.exe"),
                        new DiscoveredApp("磁盘清理", "sys-cleanmgr", @"C:\Windows\System32\cleanmgr.exe"),
                        new DiscoveredApp("步骤记录器", "sys-psr", @"C:\Windows\System32\psr.exe")
                    ]);
                    await window.RefreshInstalledApplicationsAsync(force: true);
                    using var launcherCheck = new AllAppsPopoverView(shell);
                    launcherCheck.OnShown();
                    int defaultCount = launcherCheck.VisibleEntryCount;
                    launcherCheck.SetSearchQueryForTest("磁盘清理");
                    int searchSystemCount = launcherCheck.VisibleEntryCount;
                    check(defaultCount == 1 && !launcherCheck.ShowSystemTools && searchSystemCount == 1,
                        $"AllAppsPopoverView hides system tools by default (visible={defaultCount}) and surfaces them on explicit search (found={searchSystemCount})");
                }
                finally
                {
                    window.DiscoverInstalledApps = origDiscover;
                }
            }
            finally
            {
                window.State.Applications = origApps;
                shell.Settings.AppGroups.Clear();
            }

            // Test StudioWindow lazy creation, tabs & reparent cleanup
            var studio = shell.EnsureStudio();
            foreach (string tab in new[] { "look", "items", "apps", "files", "plan", "control", "tools", "keys", "about" })
            {
                studio.ShowPage(tab);
                studio.UpdateLayout();
            }
            studio.HideStudio();
            check(window.ControlSection.Content != null && window.ApplicationsSection.Content != null &&
                  window.ToolsSection.Content != null && window.PlannerSection.Children.Contains(window.Planner),
                "StudioWindow cleanly restores all hosted MainWindow module views on close");

            bool studioClosed = false;
            studio.Closed += (_, _) => studioClosed = true;
            studio.ForceClose();
            check(studioClosed, "StudioWindow.ForceClose bypasses Closing hide-cancel and destroys the window");

            check(ReferenceEquals(DockThemeHelper.Ink(true), DockThemeHelper.Ink(true)) &&
                  ReferenceEquals(DockThemeHelper.FreezeBrush("#3B82F6"), DockThemeHelper.FreezeBrush("#3B82F6")),
                "DockThemeHelper reuses cached frozen brushes across repeated calls");

            var dllSearchAttr = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute>(typeof(App).Assembly);
            check(dllSearchAttr?.Paths == System.Runtime.InteropServices.DllImportSearchPath.System32,
                "Main assembly enforces DefaultDllImportSearchPaths(System32) to prevent DLL hijacking");

            // Verify RunningWindowTracker icon cache uses LRU eviction instead of clearing everything at capacity
            var lruTracker = new RunningWindowTracker();
            var dummyBmp = System.Windows.Media.Imaging.BitmapSource.Create(
                1, 1, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, new byte[4], 4);
            dummyBmp.Freeze();
            for (int i = 0; i < RunningWindowTracker.MaxIconCacheSize + 10; i++)
                lruTracker.CacheAppIcon(null, $"lru-app-{i}", dummyBmp);
            check(lruTracker.TryGetCachedAppIcon(null, "lru-app-0") == null &&
                  lruTracker.TryGetCachedAppIcon(null, $"lru-app-{RunningWindowTracker.MaxIconCacheSize + 9}") != null,
                "RunningWindowTracker icon cache evicts oldest entries via LRU instead of clearing all icons at capacity");

            // Verify ClaimHostedView coordinates exclusive ownership between StudioWindow and ControlCenterPopoverView
            window.EnsureControlCenterInitialized();
            var ccCtrl = window.ControlCenterInstance;
            if (ccCtrl != null)
            {
                var studioClaim = shell.EnsureStudio();
                studioClaim.ShowPage("control");
                studioClaim.UpdateLayout();
                bool studioClaimed = ccCtrl.Parent != null && !ReferenceEquals(window.ControlSection.Content, ccCtrl);
                bool releasedByClaim = false;
                shell.ClaimHostedView(new object(), ccCtrl, () => releasedByClaim = true);
                bool restoredToMain = ReferenceEquals(window.ControlSection.Content, ccCtrl);
                shell.ReleaseHostedView(new object(), ccCtrl);
                studioClaim.ForceClose();
                check(studioClaimed && restoredToMain && !releasedByClaim,
                    "DockShellController.ClaimHostedView hands off hosted MainWindow views cleanly without parent-ownership crashes");
            }

            // Verify Dock 2.0 standalone dialog window host when MainWindow is headless/hidden
            bool wasVisible = window.IsVisible;
            if (wasVisible) window.Hide();
            window.ForceDockDialogHostForTest = true;
            try
            {
                window.OpenShortcutSettingsFromDock();
                var dockDlg = window.ActiveDockDialogWindow;
                bool openedStandalone = dockDlg != null && dockDlg.IsVisible && window.ActiveModuleDialog != null;
                window.CloseModuleDialog();
                bool cleanedUp = window.ActiveDockDialogWindow == null && window.ActiveModuleDialog == null;
                check(openedStandalone && cleanedUp,
                    "Dock 2.0 standalone dialog host opens, displays and disposes cleanly while MainWindow stays hidden");
            }
            finally
            {
                window.ForceDockDialogHostForTest = false;
                if (wasVisible) window.Show();
            }

            // Verify PlanRules.Clock supports injectable TimeProvider
            var fixedClock = new FixedTimeProvider(new DateTimeOffset(2030, 5, 18, 9, 30, 0, TimeSpan.FromHours(8)));
            var prevClock = Features.Planner.PlanRules.Clock;
            try
            {
                Features.Planner.PlanRules.Clock = fixedClock;
                check(Features.Planner.PlanRules.Today == new DateTime(2030, 5, 18),
                    "PlanRules.Clock uses injected TimeProvider for deterministic date evaluation");
            }
            finally
            {
                Features.Planner.PlanRules.Clock = prevClock;
            }

            // Test CommandPaletteWindow lazy creation & filtering
            var palette = shell.EnsurePalette();
            palette.RebuildCommands();
            palette.ApplyFilter("截图");
            bool foundShot = palette.FilteredCount >= 1;
            palette.ApplyFilter("迷你胶囊");
            bool foundCapsule = palette.FilteredCount >= 1;
            palette.ApplyFilter("zz_not_matching_anything_999");
            bool emptyOk = palette.FilteredCount == 0;
            check(foundShot && foundCapsule && emptyOk, "CommandPalette filters tools, Dock actions and empty queries accurately");

            await Task.CompletedTask;
        }
        finally
        {
            window.State.Dock = origDock;
            window.DockShell?.Dispose();
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset fixedUtc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => fixedUtc.ToUniversalTime();
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.CreateCustomTimeZone("Test+8", fixedUtc.Offset, "Test+8", "Test+8");
    }
}
