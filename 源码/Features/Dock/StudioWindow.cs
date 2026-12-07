using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace FileDockDemo.Features.DockShell;

// Centered Fluent Mica Studio Workbench (780x540): hosts Dock Appearance, Dock Items,
// and full-power views for Apps, Files, Planner, Control Center, Tools, Shortcuts & About.
internal sealed class StudioWindow : Window
{
    private readonly DockShellController _shell;
    private readonly Border _shellBorder;
    private readonly Border _sidebarBorder;
    private readonly StackPanel _navPanel = new();
    private readonly ScrollViewer _mainScroll;
    private readonly Grid _hostedContainer = new() { Visibility = Visibility.Collapsed };
    private readonly StackPanel _customContent = new();
    private readonly TextBlock _titleText;

    private string _currentPage = "look";
    private bool _dark;
    private bool _closed;
    private bool _allowClose;

    // Track any reparented MainWindow section so we ALWAYS restore it cleanly
    private FrameworkElement? _reparentedElement;
    private Action<FrameworkElement>? _restoreReparented;

    private static readonly (string Key, string Label, string Glyph)[] NavItems =
    [
        ("look", "Dock 外观", "\uE7F4"),
        ("items", "Dock 项目", "\uF0E2"),
        ("apps", "应用管理", "\uE71D"),
        ("files", "文件与常用", "\uE8B7"),
        ("plan", "计划管理", "\uE73A"),
        ("control", "控制与硬件", "\uE9E9"),
        ("tools", "工具与置顶", "\uE90F"),
        ("keys", "快捷键", "\uE765"),
        ("about", "关于", "\uE946")
    ];

    internal string CurrentPage => _currentPage;
    internal bool IsClosed => _closed;

    internal void ForceClose()
    {
        if (_closed) return;
        _allowClose = true;
        RestoreReparented();
        Close();
    }

    internal StudioWindow(DockShellController shell)
    {
        _shell = shell;
        Title = "文件坞 · 工作台";
        Width = 800;
        Height = 560;
        MinWidth = 680;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        ShowInTaskbar = true;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        FontFamily = new FontFamily("Segoe UI Variable, Microsoft YaHei UI, Segoe UI");

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(44) });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Top Title Bar (draggable)
        var topBar = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(16, 0, 10, 0),
            Background = Brushes.Transparent
        };
        var topDock = new DockPanel();
        var closeBtn = new Button
        {
            Content = "✕", Width = 32, Height = 30, FontSize = 12,
            Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand, ToolTip = "关闭工作台"
        };
        closeBtn.SetResourceReference(FrameworkElement.StyleProperty, "QuietButton");
        closeBtn.Click += (_, _) => HideStudio();
        DockPanel.SetDock(closeBtn, System.Windows.Controls.Dock.Right);
        topDock.Children.Add(closeBtn);

        var cmdBtn = new Button
        {
            Content = "\uE721  搜索命令 (Ctrl+K)", FontSize = 11.5, Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand, BorderThickness = new Thickness(1)
        };
        cmdBtn.SetResourceReference(FrameworkElement.StyleProperty, "QuietButton");
        cmdBtn.Click += (_, _) => _shell.OpenCommandPalette();
        DockPanel.SetDock(cmdBtn, System.Windows.Controls.Dock.Right);
        topDock.Children.Add(cmdBtn);

        _titleText = new TextBlock { Text = "文件坞 · 工作台", FontSize = 13.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        topDock.Children.Add(_titleText);
        topBar.Child = topDock;
        topBar.MouseLeftButtonDown += (_, e) => { if (e.ChangedButton == MouseButton.Left) try { DragMove(); } catch { } };
        layout.Children.Add(topBar);

        // Body: Left Nav + Right Main
        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(184) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(body, 1);

        _sidebarBorder = new Border
        {
            BorderThickness = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(10, 12, 10, 12),
            Child = _navPanel
        };
        body.Children.Add(_sidebarBorder);

        var rightGrid = new Grid();
        _mainScroll = new ScrollViewer
        {
            Padding = new Thickness(22, 18, 22, 22),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _customContent
        };
        _hostedContainer.Margin = new Thickness(18, 14, 18, 14);
        rightGrid.Children.Add(_mainScroll);
        rightGrid.Children.Add(_hostedContainer);
        Grid.SetColumn(rightGrid, 1);
        body.Children.Add(rightGrid);
        layout.Children.Add(body);

        _shellBorder = new Border
        {
            CornerRadius = new CornerRadius(18),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = layout
        };
        Content = _shellBorder;

        SourceInitialized += (_, _) => DockNative.ApplyCleanFramelessDwm(new WindowInteropHelper(this).Handle);
        Closing += (_, e) =>
        {
            RestoreReparented();
            if (!_allowClose && !_shell.Owner.IsQuitting && !App.IsSelfTest)
            {
                e.Cancel = true;
                Hide();
            }
        };
        Closed += (_, _) => { _closed = true; RestoreReparented(); };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
            {
                _shell.OpenCommandPalette();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                HideStudio();
                e.Handled = true;
            }
        };
    }

    internal void ApplyTheme(bool dark)
    {
        _dark = dark;
        _shellBorder.Background = DockThemeHelper.GlassSolid(dark);
        _shellBorder.BorderBrush = DockThemeHelper.GlassBorder(dark);
        _sidebarBorder.Background = DockThemeHelper.FreezeBrush(dark ? Color.FromArgb(40, 0, 0, 0) : Color.FromArgb(14, 0, 0, 0));
        _sidebarBorder.BorderBrush = DockThemeHelper.Hairline(dark);
        _titleText.Foreground = DockThemeHelper.Ink(dark);
        if (IsVisible) RenderCurrentPage();
    }

    internal void ShowPage(string page)
    {
        if (_closed) return;
        _currentPage = NavItems.Any(n => n.Key == page) ? page : "look";
        ApplyTheme(_shell.Owner.IsDarkTheme);
        RenderCurrentPage();
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    internal void HideStudio()
    {
        RestoreReparented();
        if (IsVisible) Hide();
    }

    private void RenderCurrentPage()
    {
        RenderNav();
        RestoreReparented();
        _customContent.Children.Clear();
        _hostedContainer.Visibility = Visibility.Collapsed;
        _mainScroll.Visibility = Visibility.Visible;

        switch (_currentPage)
        {
            case "look": RenderLookPage(); break;
            case "items": RenderItemsPage(); break;
            case "apps": _shell.Owner.EnsureApplicationsViewInitialized(); HostMainView(_shell.Owner.ApplicationsViewInstance, v => _shell.Owner.ApplicationsSection.Content = v, () => _ = _shell.Owner.RefreshInstalledApplicationsAsync()); break;
            case "files": RenderFilesPage(); break;
            case "plan": HostPlannerView(); break;
            case "control": _shell.Owner.EnsureControlCenterInitialized(); HostMainView(_shell.Owner.ControlCenterInstance, v => _shell.Owner.ControlSection.Content = v, () => _shell.Owner.ControlCenterInstance?.RefreshWireless()); break;
            case "tools": _shell.Owner.EnsureToolsViewInitialized(); HostMainView(_shell.Owner.ToolsViewElement, v => _shell.Owner.ToolsSection.Content = v, () => _shell.Owner.NotifyToolsShown(true)); break;
            case "keys": RenderShortcutsPage(); break;
            case "about": RenderAboutPage(); break;
        }
    }

    private void RenderNav()
    {
        _navPanel.Children.Clear();
        foreach (var (key, label, glyph) in NavItems)
        {
            bool active = _currentPage == key;
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(new TextBlock
            {
                Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 14,
                Foreground = active ? DockThemeHelper.Accent(_dark) : DockThemeHelper.Muted(_dark),
                Width = 22, VerticalAlignment = VerticalAlignment.Center
            });
            row.Children.Add(new TextBlock
            {
                Text = label, FontSize = 13,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = active ? DockThemeHelper.Ink(_dark) : DockThemeHelper.Muted(_dark),
                VerticalAlignment = VerticalAlignment.Center
            });

            var item = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 1.5, 0, 1.5),
                Background = active ? DockThemeHelper.TileHover(_dark) : Brushes.Transparent,
                Cursor = Cursors.Hand,
                Child = row
            };
            string k = key;
            item.MouseEnter += (_, _) => { if (_currentPage != k) item.Background = DockThemeHelper.TileBg(_dark); };
            item.MouseLeave += (_, _) => { if (_currentPage != k) item.Background = Brushes.Transparent; };
            item.MouseLeftButtonUp += (_, _) => { _currentPage = k; RenderCurrentPage(); };
            _navPanel.Children.Add(item);
        }
    }

    private void HostMainView(FrameworkElement? element, Action<FrameworkElement> restore, Action? onShown = null)
    {
        if (element == null)
        {
            _customContent.Children.Add(new TextBlock { Text = "模块正在初始化…", Foreground = DockThemeHelper.Muted(_dark) });
            return;
        }
        _shell.ClaimHostedView(this, element, RestoreReparented);
        if (element.Parent is ContentControl cc) cc.Content = null;
        else if (element.Parent is Panel p) p.Children.Remove(element);

        _reparentedElement = element;
        _restoreReparented = restore;
        _hostedContainer.Children.Clear();
        _hostedContainer.Children.Add(element);
        _mainScroll.Visibility = Visibility.Collapsed;
        _hostedContainer.Visibility = Visibility.Visible;
        onShown?.Invoke();
    }

    private void HostPlannerView()
    {
        var planner = _shell.Owner.Planner;
        _shell.ClaimHostedView(this, planner, RestoreReparented);
        if (planner.Parent is Panel p) p.Children.Remove(planner);
        _reparentedElement = planner;
        _restoreReparented = el =>
        {
            if (!_shell.Owner.PlannerSection.Children.Contains(el))
                _shell.Owner.PlannerSection.Children.Add(el);
        };
        _hostedContainer.Children.Clear();
        _hostedContainer.Children.Add(planner);
        _mainScroll.Visibility = Visibility.Collapsed;
        _hostedContainer.Visibility = Visibility.Visible;
        _shell.Owner.NotifyPlannerShown(true);
    }

    internal void RestoreReparented()
    {
        if (_reparentedElement == null) return;
        var el = _reparentedElement;
        var restore = _restoreReparented;
        _reparentedElement = null;
        _restoreReparented = null;
        _shell.ReleaseHostedView(this, el);
        _hostedContainer.Children.Clear();
        restore?.Invoke(el);
    }

    private void RenderLookPage()
    {
        var s = _shell.Settings;
        AddHeading("Dock 外观", "改动会实时同步到桌面的悬浮 Dock 与收起入口。");

        AddSettingRow("停靠位置", "任意屏幕边缘，可取代 Nexus 底部或侧边停靠",
            MakeSegmented([("Bottom", "底部"), ("Top", "顶部"), ("Left", "左侧"), ("Right", "右侧")], s.Edge, v =>
            {
                s.Edge = v;
                _shell.ApplySettingsChange();
                RenderCurrentPage();
            }));

        AddSettingRow("点开其他应用时的收起形态", "应用窗口遮挡 Dock 时的显示方式（推荐迷你胶囊）",
            MakeSegmented([("MiniCapsule", "迷你胶囊"), ("EdgeHandle", "极细光条"), ("ZeroPixel", "零像素隐藏")], s.CollapsedStyle, v =>
            {
                _shell.SetCollapsedStyle(v);
                RenderCurrentPage();
            }));

        if (s.ParsedCollapsedStyle == CollapsedEntryStyle.MiniCapsule)
        {
            AddSettingRow("迷你胶囊快速定位", "默认停靠右上角；也可直接按住胶囊拖到屏幕任意位置",
                MakeSegmented([("TopRight", "右上角"), ("TopCenter", "顶部"), ("LeftCenter", "左侧"), ("RightCenter", "右侧"), ("BottomCenter", "底部")], "", v =>
                {
                    _shell.CollapsedEntry?.PlaceAtPreset(v);
                    _shell.ShowToast("已移动迷你胶囊位置");
                }));

            AddSettingRow("迷你胶囊方向", "自动：拖到左/右侧边自动竖排，顶/底部自动横排",
                MakeSegmented([("Auto", "自动"), ("Vertical", "始终竖排"), ("Horizontal", "始终横排")], s.CapsuleOrientation, v =>
                {
                    s.CapsuleOrientation = v;
                    _shell.ApplySettingsChange();
                    RenderCurrentPage();
                }));

            AddToggleRow("按胶囊最近边缘展开 Dock（含无遮挡自动展开）", "桌面该侧边无窗口遮挡时，即使焦点在其他窗口也会在胶囊最近侧边静默展开；单击胶囊同样就近展开", s.ExpandDockNearCapsule, on =>
            {
                s.ExpandDockNearCapsule = on;
                _shell.Owner.Persist();
                _shell.QueuePresenceCheck();
            });

            AddToggleRow("迷你胶囊悬停自动展开（600ms）", "默认关闭以便顺畅按住拖动；开启后鼠标停留 0.6 秒自动展开", s.CapsuleHoverReveal, on =>
            {
                s.CapsuleHoverReveal = on;
                _shell.Owner.Persist();
            });

            AddToggleRow("闲置时贴边轻隐藏", "停靠在屏幕边缘时自动微缩半贴边，鼠标移近即刻滑出", s.CapsuleEdgeTuck, on =>
            {
                s.CapsuleEdgeTuck = on;
                _shell.ApplySettingsChange();
            });

            AddToggleRow("锁定迷你胶囊位置", "开启后点击胶囊直接展开，防止不小心拖偏", s.CapsuleLocked, on =>
            {
                s.CapsuleLocked = on;
                _shell.ApplySettingsChange();
            });
        }

        AddSliderRow("图标大小", 32, 72, s.IconSize,
            v => $"{Math.Round(v)} px（应用过多时自动启用滚动区，保持 ≥38px 不压扁）",
            v =>
            {
                s.IconSize = (int)Math.Round(v);
                _shell.ApplySettingsChange();
            });

        AddSliderRow("悬停放大倍率", 100, 220, Math.Round(s.MagnificationScale * 100),
            v => $"{Math.Round(v)}%",
            v =>
            {
                s.MagnificationScale = Math.Round(v / 100.0, 2);
                _shell.ApplySettingsChange();
            });

        AddToggleRow("悬停放大动画", "鼠标经过 Dock 时图标平滑微浮放大（无闪烁）", s.MagnificationEnabled, on =>
        {
            s.MagnificationEnabled = on;
            _shell.ApplySettingsChange();
        });

        AddToggleRow("经典波浪推开放大（可选）", "关闭时使用更稳的「原地微浮放大」；开启后相邻图标会向两侧推开", s.MagnificationWavePush, on =>
        {
            s.MagnificationWavePush = on;
            _shell.ApplySettingsChange();
        });

        AddToggleRow("启动弹跳效果", "点击未运行的应用时图标弹跳反馈", s.BounceOnLaunch, on =>
        {
            s.BounceOnLaunch = on;
            _shell.ApplySettingsChange();
        });

        AddSettingRow("主题外观", "支持跟随 Windows 系统、浅色或深色磨砂",
            MakeSegmented([("System", "跟随系统"), ("Light", "浅色"), ("Dark", "深色")], _shell.Owner.State.ThemeMode, v =>
            {
                _shell.Owner.SetThemeMode(v);
                RenderCurrentPage();
            }));

        AddSliderRow("玻璃底板透明度", 0, 85, _shell.Owner.State.EmptyAreaTransparency,
            v => $"{Math.Round(v)}%（数值越大越通透）",
            v =>
            {
                _shell.Owner.SetEmptyAreaTransparency((int)Math.Round(v));
                _shell.ApplyTheme(_shell.Owner.IsDarkTheme);
            });

        string curMode = _shell.Owner.State.DisplayMode?.ToString() ?? "Automatic";
        AddSettingRow("显示模式", "自动避让窗口、手动唤出或始终固定置顶",
            MakeSegmented([("Automatic", "自动避让"), ("Manual", "手动"), ("Pinned", "固定置顶")], curMode, v =>
            {
                if (Enum.TryParse<PanelDisplayMode>(v, out var mode))
                    _shell.Owner.SetDisplayMode(mode);
                RenderCurrentPage();
            }));

        // Multi-monitor selector
        var screens = Forms.Screen.AllScreens;
        if (screens.Length > 1)
        {
            var opts = new List<(string, string)> { ("", "主显示器") };
            for (int i = 0; i < screens.Length; i++)
                opts.Add((screens[i].DeviceName, $"显示器 {i + 1}"));
            AddSettingRow("显示屏幕", "多显示器环境下指定 Dock 所在屏幕",
                MakeSegmented(opts.ToArray(), s.MonitorDevice ?? "", v =>
                {
                    s.MonitorDevice = string.IsNullOrEmpty(v) ? null : v;
                    _shell.ApplySettingsChange();
                    RenderCurrentPage();
                }));
        }

        AddToggleRow("全屏应用允许边缘唤出", "关闭后玩全屏游戏或看全屏视频时不会误触发 Dock", s.EdgeRevealInFullscreen, on =>
        {
            s.EdgeRevealInFullscreen = on;
            _shell.Owner.Persist();
        });

        AddToggleRow("开机自动启动", "登录 Windows 后自动运行文件坞", IsStartupEnabled(), on =>
        {
            SetStartupEnabled(on);
        });
    }

    private void RenderItemsPage()
    {
        var s = _shell.Settings;
        AddHeading("Dock 项目", "选择在桌面 Dock 上显示的小组件与文件夹 Stack，也可直接将程序或文件夹拖到 Dock 上固定；全局搜索可直接按 Ctrl+Alt+K 打开命令面板。");

        var quickBtns = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        quickBtns.Children.Add(MakeActionPill("＋ 添加应用到 Dock", () => _shell.Owner.OpenAddApplicationsDialogFromDock()));
        quickBtns.Children.Add(MakeActionPill("＋ 添加文件夹 Stack", () => _shell.Owner.OpenAddFolderDialogFromDock()));
        _customContent.Children.Add(quickBtns);

        AddToggleRow("显示运行中的应用（取代任务栏/Nexus）", "自动在 Dock 显示当前打开的软件，悬停查看实时窗口缩略图", s.ShowRunningApps, v => { s.ShowRunningApps = v; _shell.ApplySettingsChange(); });
        AddToggleRow("合并文件夹为单个「我的文件」入口（省出空间）", "将多个常用文件夹合并为 1 个图标，点击弹出顶部多标签快速切换；关闭则展开为独立图标", s.MergeFolderStacks, v => { s.MergeFolderStacks = v; _shell.ApplySettingsChange(); });
        AddToggleRow("全部应用启动台按钮", "在 Dock 上放置启动台入口，一键打开四列可搜索的全部已安装软件面板", s.ShowAppLauncherDocklet, v => { s.ShowAppLauncherDocklet = v; _shell.ApplySettingsChange(); });
        AddToggleRow("时钟与日历小组件", "实时显示时间与星期，点击弹出月历", s.ShowClockDocklet, v => { s.ShowClockDocklet = v; _shell.ApplySettingsChange(); });
        AddToggleRow("今日安排小组件", "显示日期撕页与今日剩余待办红点", s.ShowPlannerDocklet, v => { s.ShowPlannerDocklet = v; _shell.ApplySettingsChange(); });
        AddToggleRow("性能仪表小组件", "常驻 CPU / GPU / 内存三色微柱，点击展开详细曲线", s.ShowPerformanceDocklet, v => { s.ShowPerformanceDocklet = v; _shell.ApplySettingsChange(); });
        AddToggleRow("控制中心小组件", "声音、亮度、Wi‑Fi、蓝牙、电源与硬件调节", s.ShowControlDocklet, v => { s.ShowControlDocklet = v; _shell.ApplySettingsChange(); });
        AddToggleRow("工具箱小组件", "窗口置顶、区域截图、内存整理与快捷键入口", s.ShowToolsDocklet, v => { s.ShowToolsDocklet = v; _shell.ApplySettingsChange(); });
        AddToggleRow("回收站小组件", "支持拖拽文件直接删除与一键清空", s.ShowRecycleBinDocklet, v => { s.ShowRecycleBinDocklet = v; _shell.ApplySettingsChange(); });

        // Zone ordering controls (strictly isolated blocks; also draggable on Dock via mouse long-press)
        s.Normalize();
        var zoneHeader = new DockPanel { Margin = new Thickness(2, 14, 0, 6) };
        if (!s.IsDefaultZoneOrder())
        {
            var resetZonesBtn = DockThemeHelper.MakeFlatButton(
                new TextBlock { Text = "恢复默认顺序", FontSize = 11.5, Foreground = DockThemeHelper.Accent(_dark) },
                () =>
                {
                    s.ZoneOrder = [.. DockSettings.DefaultZoneOrder];
                    _shell.ApplySettingsChange();
                    RenderCurrentPage();
                }, _dark, 6, new Thickness(7, 2, 7, 2));
            DockPanel.SetDock(resetZonesBtn, System.Windows.Controls.Dock.Right);
            zoneHeader.Children.Add(resetZonesBtn);
        }
        zoneHeader.Children.Add(new TextBlock
        {
            Text = "Dock 区块顺序（各区独立不跨区；在 Dock 长按图标可同区交换，拖到其他区块可交换整块）",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = DockThemeHelper.Ink(_dark),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        });
        _customContent.Children.Add(zoneHeader);

        var zoneList = new StackPanel();
        for (int idx = 0; idx < s.ZoneOrder.Count; idx++)
        {
            string zoneId = s.ZoneOrder[idx];
            bool canUp = idx > 0;
            bool canDown = idx < s.ZoneOrder.Count - 1;
            var row = new DockPanel { Margin = new Thickness(0, idx == 0 ? 0 : 4, 0, 0) };
            var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var upBtn = DockThemeHelper.MakeFlatButton(
                new TextBlock { Text = "↑", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = canUp ? DockThemeHelper.Ink(_dark) : DockThemeHelper.Muted(_dark) },
                () =>
                {
                    if (s.MoveZoneBy(zoneId, -1))
                    {
                        _shell.ApplySettingsChange();
                        RenderCurrentPage();
                    }
                }, _dark, 6, new Thickness(8, 2, 8, 2));
            upBtn.IsEnabled = canUp;
            upBtn.ToolTip = "前移此区块";

            var downBtn = DockThemeHelper.MakeFlatButton(
                new TextBlock { Text = "↓", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = canDown ? DockThemeHelper.Ink(_dark) : DockThemeHelper.Muted(_dark) },
                () =>
                {
                    if (s.MoveZoneBy(zoneId, 1))
                    {
                        _shell.ApplySettingsChange();
                        RenderCurrentPage();
                    }
                }, _dark, 6, new Thickness(8, 2, 8, 2));
            downBtn.IsEnabled = canDown;
            downBtn.ToolTip = "后移此区块";
            downBtn.Margin = new Thickness(4, 0, 0, 0);

            btns.Children.Add(upBtn);
            btns.Children.Add(downBtn);
            DockPanel.SetDock(btns, System.Windows.Controls.Dock.Right);
            row.Children.Add(btns);
            row.Children.Add(new TextBlock
            {
                Text = $"{idx + 1}. {DockSettings.GetZoneDisplayName(zoneId)}",
                FontSize = 12.5,
                Foreground = DockThemeHelper.Ink(_dark),
                VerticalAlignment = VerticalAlignment.Center
            });
            zoneList.Children.Add(row);
        }
        var zoneCard = DockThemeHelper.MakeSectionCard(zoneList, _dark, 12, new Thickness(12, 9, 10, 9));
        zoneCard.Margin = new Thickness(0, 0, 0, 6);
        _customContent.Children.Add(zoneCard);

        // App Groups (Sub-Docks) management
        _customContent.Children.Add(new TextBlock
        {
            Text = "应用分组（把同类软件收纳为 1 个四宫格图标，大幅节省 Dock 空间）",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = DockThemeHelper.Ink(_dark),
            Margin = new Thickness(2, 14, 0, 6),
            TextWrapping = TextWrapping.Wrap
        });

        var addGroupRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var newGroupInput = new TextBox
        {
            FontSize = 12.5,
            Padding = new Thickness(8, 5, 8, 5),
            Background = DockThemeHelper.TileBg(_dark),
            Foreground = DockThemeHelper.Ink(_dark),
            CaretBrush = DockThemeHelper.Ink(_dark),
            BorderBrush = DockThemeHelper.GlassBorder(_dark),
            BorderThickness = new Thickness(1),
            VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = "输入分组名称，例如：AI 工具、开发、办公"
        };
        var createGroupBtn = MakeActionPill("＋ 新建应用分组", () =>
        {
            string name = string.IsNullOrWhiteSpace(newGroupInput.Text)
                ? $"分组 {s.AppGroups.Count + 1}"
                : newGroupInput.Text.Trim();
            s.AppGroups.Add(new DockAppGroup { Name = name });
            _shell.ApplySettingsChange();
            RenderCurrentPage();
        });
        createGroupBtn.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(createGroupBtn, System.Windows.Controls.Dock.Right);
        addGroupRow.Children.Add(createGroupBtn);
        addGroupRow.Children.Add(newGroupInput);
        _customContent.Children.Add(addGroupRow);

        var allApps = _shell.Owner.State.Applications.ToList();
        if (s.AppGroups.Count == 0)
        {
            _customContent.Children.Add(DockThemeHelper.MakeSectionCard(new TextBlock
            {
                Text = "尚未创建应用分组。输入名称（如「AI 工具」「开发」）新建分组后，勾选成员应用即可折叠成 1 个四宫格入口。",
                FontSize = 11.5,
                Foreground = DockThemeHelper.Muted(_dark),
                TextWrapping = TextWrapping.Wrap
            }, _dark, 11, new Thickness(12, 9, 12, 9)));
        }
        else
        {
            foreach (var group in s.AppGroups.ToList())
            {
                var grp = group;
                var cardBody = new StackPanel();
                var topRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
                var delBtn = DockThemeHelper.MakeFlatButton(
                    new TextBlock { Text = "删除分组", FontSize = 11.5, Foreground = DockThemeHelper.FreezeBrush("#EF4444") },
                    () =>
                    {
                        s.AppGroups.RemoveAll(x => string.Equals(x.Id, grp.Id, StringComparison.OrdinalIgnoreCase));
                        _shell.ApplySettingsChange();
                        RenderCurrentPage();
                    }, _dark, 6, new Thickness(7, 2, 7, 2));
                DockPanel.SetDock(delBtn, System.Windows.Controls.Dock.Right);
                topRow.Children.Add(delBtn);
                topRow.Children.Add(new TextBlock
                {
                    Text = $"{grp.Name}（已选 {grp.ApplicationIds.Count} 个应用）",
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = DockThemeHelper.Ink(_dark),
                    VerticalAlignment = VerticalAlignment.Center
                });
                cardBody.Children.Add(topRow);

                if (allApps.Count == 0)
                {
                    cardBody.Children.Add(new TextBlock { Text = "请先在「应用管理」添加常用软件", FontSize = 11.5, Foreground = DockThemeHelper.Muted(_dark) });
                }
                else
                {
                    var wrap = new WrapPanel();
                    foreach (var app in allApps)
                    {
                        string appId = app.Id;
                        bool inGroup = grp.ApplicationIds.Contains(appId, StringComparer.OrdinalIgnoreCase);
                        var cb = new CheckBox
                        {
                            Content = app.DisplayName,
                            IsChecked = inGroup,
                            Foreground = DockThemeHelper.Ink(_dark),
                            FontSize = 11.5,
                            Margin = new Thickness(0, 3, 12, 3),
                            VerticalContentAlignment = VerticalAlignment.Center
                        };
                        cb.Click += (_, _) =>
                        {
                            if (cb.IsChecked == true)
                            {
                                // Ensure an app only belongs to one group cleanly
                                foreach (var other in s.AppGroups)
                                    other.ApplicationIds.RemoveAll(x => string.Equals(x, appId, StringComparison.OrdinalIgnoreCase));
                                grp.ApplicationIds.Add(appId);
                            }
                            else
                            {
                                grp.ApplicationIds.RemoveAll(x => string.Equals(x, appId, StringComparison.OrdinalIgnoreCase));
                            }
                            _shell.ApplySettingsChange();
                            RenderCurrentPage();
                        };
                        wrap.Children.Add(cb);
                    }
                    cardBody.Children.Add(wrap);
                }

                var grpCard = DockThemeHelper.MakeSectionCard(cardBody, _dark, 12, new Thickness(12, 9, 12, 9));
                grpCard.Margin = new Thickness(0, 0, 0, 7);
                _customContent.Children.Add(grpCard);
            }
        }

        var dirPins = _shell.Owner.State.Pins.Where(p => Directory.Exists(p.Path)).OrderBy(p => p.Order).ToList();
        if (dirPins.Count > 0)
        {
            _customContent.Children.Add(new TextBlock
            {
                Text = "文件夹 Stack", FontSize = 13, FontWeight = FontWeights.SemiBold,
                Foreground = DockThemeHelper.Ink(_dark), Margin = new Thickness(2, 14, 0, 6)
            });
            foreach (var pin in dirPins)
            {
                bool shown = !s.HiddenStackPinIds.Contains(pin.Id, StringComparer.OrdinalIgnoreCase);
                string id = pin.Id;
                AddToggleRow(string.IsNullOrWhiteSpace(pin.DisplayName) ? Path.GetFileName(pin.Path) : pin.DisplayName, pin.Path, shown, on =>
                {
                    if (on) s.HiddenStackPinIds.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
                    else if (!s.HiddenStackPinIds.Contains(id, StringComparer.OrdinalIgnoreCase)) s.HiddenStackPinIds.Add(id);
                    _shell.ApplySettingsChange();
                });
            }
        }
    }

    private void RenderFilesPage()
    {
        AddHeading("文件与常用", "管理固定在 Dock 上的常用文件与文件夹；点击文件夹可弹出网格 Stack 或直接打开。");
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        bar.Children.Add(MakeActionPill("＋ 添加文件夹", () => { _shell.Owner.OpenAddFolderDialogFromDock(); RenderCurrentPage(); }));
        bar.Children.Add(MakeActionPill("＋ 添加文件", () => { _shell.Owner.OpenAddFilesDialogFromDock(); RenderCurrentPage(); }));
        _customContent.Children.Add(bar);

        var pins = _shell.Owner.State.Pins.OrderBy(p => p.Order).ToList();
        if (pins.Count == 0)
        {
            _customContent.Children.Add(DockThemeHelper.MakeSectionCard(
                new TextBlock { Text = "尚未添加常用文件或文件夹", Foreground = DockThemeHelper.Muted(_dark), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 14) }, _dark));
            return;
        }
        foreach (var pin in pins)
        {
            bool isDir = Directory.Exists(pin.Path);
            var dp = new DockPanel();
            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            right.Children.Add(DockThemeHelper.MakeFlatButton(new TextBlock { Text = "打开", FontSize = 12, Foreground = DockThemeHelper.Accent(_dark) },
                () => { try { FileService.Open(pin.Path); } catch { } }, _dark, 6, new Thickness(8, 3, 8, 3)));
            if (!isDir)
                right.Children.Add(DockThemeHelper.MakeFlatButton(new TextBlock { Text = "预览", FontSize = 12, Foreground = DockThemeHelper.Ink(_dark) },
                    () => _shell.Owner.OpenFilePreviewDirect(pin.Path, [pin.Path]), _dark, 6, new Thickness(8, 3, 8, 3)));
            string id = pin.Id;
            right.Children.Add(DockThemeHelper.MakeFlatButton(new TextBlock { Text = "移除", FontSize = 12, Foreground = DockThemeHelper.FreezeBrush("#EF4444") },
                () => { _shell.Owner.RemovePinById(id); Dispatcher.BeginInvoke(RenderCurrentPage); }, _dark, 6, new Thickness(8, 3, 8, 3)));
            DockPanel.SetDock(right, System.Windows.Controls.Dock.Right);
            dp.Children.Add(right);

            var ico = DockThemeHelper.MakeIconSquircle(isDir ? "\uE8B7" : "\uE8A5",
                isDir ? DockThemeHelper.FreezeGradient("#F59E0B", "#FBBF24") : DockThemeHelper.FreezeGradient("#3B82F6", "#2563EB"), 32, 9, 14);
            ico.Margin = new Thickness(0, 0, 10, 0);
            DockPanel.SetDock(ico, System.Windows.Controls.Dock.Left);
            dp.Children.Add(ico);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(pin.DisplayName) ? Path.GetFileName(pin.Path) : pin.DisplayName, FontSize = 13, FontWeight = FontWeights.Medium, Foreground = DockThemeHelper.Ink(_dark) });
            info.Children.Add(new TextBlock { Text = pin.Path, FontSize = 11, Foreground = DockThemeHelper.Muted(_dark), TextTrimming = TextTrimming.CharacterEllipsis });
            dp.Children.Add(info);

            var card = DockThemeHelper.MakeSectionCard(dp, _dark, 12, new Thickness(12, 8, 8, 8));
            card.Margin = new Thickness(0, 0, 0, 6);
            _customContent.Children.Add(card);
        }
    }

    private void RenderShortcutsPage()
    {
        AddHeading("快捷键", "统一管理文件坞全局快捷键与软件内部快捷键目录（含 VS Code / Windows 终端导入与前台映射）。");

        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        bar.Children.Add(MakeActionPill("编辑全部全局快捷键…", () => _shell.Owner.OpenShortcutSettingsFromDock()));
        bar.Children.Add(MakeActionPill("软件内部快捷键目录与映射…", () => _shell.Owner.OpenAppShortcutCatalogDialog()));
        _customContent.Children.Add(bar);

        var items = _shell.Owner.ShortcutRegistryService?.Items ?? Array.Empty<ShortcutAction>();
        foreach (var item in items)
        {
            var dp = new DockPanel();
            var caps = DockThemeHelper.MakeKeycaps(item.Binding.Label, _dark);
            DockPanel.SetDock(caps, System.Windows.Controls.Dock.Right);
            dp.Children.Add(caps);
            var info = new StackPanel();
            info.Children.Add(new TextBlock { Text = item.Name, FontSize = 13, FontWeight = FontWeights.Medium, Foreground = DockThemeHelper.Ink(_dark) });
            info.Children.Add(new TextBlock { Text = $"{item.Scope} · {item.Status}", FontSize = 11, Foreground = DockThemeHelper.Muted(_dark) });
            dp.Children.Add(info);
            var card = DockThemeHelper.MakeSectionCard(dp, _dark, 12, new Thickness(12, 9, 12, 9));
            card.Margin = new Thickness(0, 0, 0, 6);
            _customContent.Children.Add(card);
        }
    }

    private void RenderAboutPage()
    {
        AddHeading("关于文件坞 2.0", App.VersionLabel + " · 无账号、无云同步、无遥测，全部配置保存在本地 Data 目录。");

        var btns = new WrapPanel { Margin = new Thickness(0, 4, 0, 12) };
        btns.Children.Add(MakeActionPill("打开 Data 配置目录", () => { try { FileService.Open(Path.Combine(AppContext.BaseDirectory, "Data")); } catch { } }));
        btns.Children.Add(MakeActionPill("恢复 Dock 默认外观", () =>
        {
            _shell.Owner.State.Dock = new DockSettings();
            _shell.ApplySettingsChange();
            _shell.ShowToast("已恢复 Dock 默认外观");
            RenderCurrentPage();
        }));
        btns.Children.Add(MakeActionPill("完全退出文件坞", () => _shell.Owner.Quit()));
        _customContent.Children.Add(btns);

        _customContent.Children.Add(DockThemeHelper.MakeSectionCard(new TextBlock
        {
            Text = "快捷键提示：\n• Ctrl + Alt + Space：展开 / 收起 Dock\n• Ctrl + Alt + K（或在文件坞内按 Ctrl + K）：打开全局命令面板\n• Ctrl + Alt + T：置顶 / 取消置顶当前窗口\n• Esc：优先返回浮层上一级或收起浮层",
            FontSize = 12.5, LineHeight = 22, Foreground = DockThemeHelper.Muted(_dark), TextWrapping = TextWrapping.Wrap
        }, _dark, 14, new Thickness(14, 12, 14, 12)));
    }

    private void AddHeading(string title, string subtitle)
    {
        _customContent.Children.Add(new TextBlock { Text = title, FontSize = 19, FontWeight = FontWeights.SemiBold, Foreground = DockThemeHelper.Ink(_dark) });
        _customContent.Children.Add(new TextBlock { Text = subtitle, FontSize = 12, Foreground = DockThemeHelper.Muted(_dark), Margin = new Thickness(0, 3, 0, 14), TextWrapping = TextWrapping.Wrap });
    }

    private void AddSettingRow(string title, string subtitle, UIElement control)
    {
        var dp = new DockPanel();
        DockPanel.SetDock(control, System.Windows.Controls.Dock.Right);
        dp.Children.Add(control);
        var txt = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        txt.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.Medium, Foreground = DockThemeHelper.Ink(_dark) });
        txt.Children.Add(new TextBlock { Text = subtitle, FontSize = 11.5, Foreground = DockThemeHelper.Muted(_dark), TextWrapping = TextWrapping.Wrap });
        dp.Children.Add(txt);
        var card = DockThemeHelper.MakeSectionCard(dp, _dark, 12, new Thickness(14, 10, 14, 10));
        card.Margin = new Thickness(0, 0, 0, 7);
        _customContent.Children.Add(card);
    }

    private void AddSliderRow(string title, double min, double max, double val, Func<double, string> formatSubtitle, Action<double> onChanged)
    {
        var subBlock = new TextBlock { Text = formatSubtitle(val), FontSize = 11.5, Foreground = DockThemeHelper.Muted(_dark) };
        var sl = new Slider { Minimum = min, Maximum = max, Value = val, Width = 180, VerticalAlignment = VerticalAlignment.Center, IsSnapToTickEnabled = true, TickFrequency = 1 };
        sl.SetResourceReference(FrameworkElement.StyleProperty, "AppleCapsuleSlider");
        var debounce = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(80)
        };
        double pendingValue = val;
        debounce.Tick += (_, _) =>
        {
            debounce.Stop();
            if (!_closed) onChanged(pendingValue);
        };
        sl.Unloaded += (_, _) => debounce.Stop();
        sl.ValueChanged += (_, _) =>
        {
            pendingValue = sl.Value;
            subBlock.Text = formatSubtitle(pendingValue);
            if (App.IsSelfTest) onChanged(pendingValue);
            else { debounce.Stop(); debounce.Start(); }
        };
        var dp = new DockPanel();
        DockPanel.SetDock(sl, System.Windows.Controls.Dock.Right);
        dp.Children.Add(sl);
        var txt = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        txt.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.Medium, Foreground = DockThemeHelper.Ink(_dark) });
        txt.Children.Add(subBlock);
        dp.Children.Add(txt);
        var card = DockThemeHelper.MakeSectionCard(dp, _dark, 12, new Thickness(14, 10, 14, 10));
        card.Margin = new Thickness(0, 0, 0, 7);
        _customContent.Children.Add(card);
    }

    private void AddToggleRow(string title, string subtitle, bool initial, Action<bool> onToggled)
    {
        var cb = new CheckBox { IsChecked = initial, VerticalAlignment = VerticalAlignment.Center };
        cb.Click += (_, _) => onToggled(cb.IsChecked == true);
        AddSettingRow(title, subtitle, cb);
    }

    private Border MakeSegmented((string Value, string Label)[] options, string current, Action<string> onSelect)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (v, label) in options)
        {
            bool active = string.Equals(v, current, StringComparison.OrdinalIgnoreCase);
            var btn = new Button
            {
                Content = label,
                FontSize = 11.5,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(1),
                Background = active ? DockThemeHelper.TileActive(_dark) : Brushes.Transparent,
                Foreground = active ? Brushes.White : DockThemeHelper.Muted(_dark),
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand
            };
            string val = v;
            btn.Click += (_, _) => onSelect(val);
            sp.Children.Add(btn);
        }
        return new Border
        {
            Background = DockThemeHelper.TileBg(_dark),
            BorderBrush = DockThemeHelper.GlassBorder(_dark),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = sp
        };
    }

    private Button MakeActionPill(string text, Action onClick)
    {
        var b = new Button
        {
            Content = text,
            FontSize = 12,
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 0, 8, 6),
            Background = DockThemeHelper.TileHover(_dark),
            Foreground = DockThemeHelper.Ink(_dark),
            BorderBrush = DockThemeHelper.GlassBorder(_dark),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand
        };
        b.Click += (_, _) => onClick();
        return b;
    }

    private static bool IsStartupEnabled() => StartupRegistration.IsEnabled();

    private void SetStartupEnabled(bool enable)
    {
        try
        {
            StartupRegistration.SetEnabled(enable);
            _shell.ShowToast(enable ? "已开启开机启动" : "已关闭开机启动");
        }
        catch (Exception ex) { _shell.ShowToast("设置失败：" + ex.Message); }
    }
}
