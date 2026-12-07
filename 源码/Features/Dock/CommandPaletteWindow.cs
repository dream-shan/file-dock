using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using FileDockDemo.Features.ControlCenter;
using FileDockDemo.Features.Planner;

namespace FileDockDemo.Features.DockShell;

internal sealed record PaletteCommand(
    string Group,
    string Title,
    string Subtitle,
    string Glyph,
    string AccentHex,
    string ShortcutHint,
    Action Execute);

// Global Spotlight-style Command Palette (Ctrl+Alt+K globally / Ctrl+K inside FileDock).
internal sealed class CommandPaletteWindow : Window
{
    private readonly DockShellController _shell;
    private readonly Border _frame;
    private readonly TextBox _input;
    private readonly TextBlock _placeholder;
    private readonly StackPanel _resultsPanel = new();
    private readonly ScrollViewer _scroll;

    private List<PaletteCommand> _allCommands = [];
    private List<PaletteCommand> _filtered = [];
    private readonly List<(Border Row, TextBlock Title, TextBlock? Subtitle)> _renderedRows = [];
    private int _selectedIndex;
    private bool _dark;
    private bool _closed;

    internal int FilteredCount => _filtered.Count;

    internal CommandPaletteWindow(DockShellController shell)
    {
        _shell = shell;
        Title = "文件坞命令面板";
        Width = 580;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 450;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        FontFamily = new FontFamily("Segoe UI Variable, Microsoft YaHei UI, Segoe UI");

        var searchRow = new Grid { Height = 50, Margin = new Thickness(14, 0, 14, 0) };
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        searchRow.Children.Add(new TextBlock
        {
            Text = "\uE721", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 16,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0),
            Opacity = 0.65
        });

        _input = new TextBox
        {
            Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            FontSize = 15, VerticalContentAlignment = VerticalAlignment.Center
        };
        _placeholder = new TextBlock
        {
            Text = "搜索应用、文件、工具命令、控制与待办…",
            FontSize = 14.5, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center
        };
        var inputGrid = new Grid();
        inputGrid.Children.Add(_input);
        inputGrid.Children.Add(_placeholder);
        Grid.SetColumn(inputGrid, 1);
        searchRow.Children.Add(inputGrid);

        var escCap = new Border
        {
            CornerRadius = new CornerRadius(6), Padding = new Thickness(6, 2, 6, 2),
            BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = "Esc", FontSize = 11 }
        };
        Grid.SetColumn(escCap, 2);
        searchRow.Children.Add(escCap);

        var topBorder = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = searchRow };

        _scroll = new ScrollViewer
        {
            MaxHeight = 350,
            Padding = new Thickness(6, 6, 6, 8),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _resultsPanel
        };

        var rootStack = new StackPanel();
        rootStack.Children.Add(topBorder);
        rootStack.Children.Add(_scroll);

        _frame = new Border
        {
            CornerRadius = new CornerRadius(18),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(6),
            Child = rootStack
        };
        Content = _frame;

        _input.TextChanged += (_, _) =>
        {
            _placeholder.Visibility = string.IsNullOrEmpty(_input.Text) ? Visibility.Visible : Visibility.Collapsed;
            _selectedIndex = 0;
            ApplyFilter(_input.Text);
        };
        PreviewKeyDown += OnKeyDown;
        Deactivated += (_, _) => { if (IsVisible && !_closed) Hide(); };
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            NativeMethods.HideFromTaskSwitcher(hwnd);
            DockNative.ApplyCleanFramelessDwm(hwnd);
        };
        Closed += (_, _) => _closed = true;
    }

    internal void ApplyTheme(bool dark)
    {
        _dark = dark;
        _frame.Background = DockThemeHelper.GlassSolid(dark);
        _frame.BorderBrush = DockThemeHelper.GlassBorder(dark);
        _input.Foreground = DockThemeHelper.Ink(dark);
        _input.CaretBrush = DockThemeHelper.Ink(dark);
        _placeholder.Foreground = DockThemeHelper.Muted(dark);
        if (_frame.Child is StackPanel sp && sp.Children[0] is Border tb)
            tb.BorderBrush = DockThemeHelper.Hairline(dark);
    }

    internal void OpenPalette()
    {
        if (_closed) return;
        ApplyTheme(_shell.Owner.IsDarkTheme);
        RebuildCommands();
        _input.Text = "";
        _selectedIndex = 0;
        ApplyFilter("");

        var area = _shell.GetTargetScreenWorkAreaDips(this);
        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Top + Math.Min(96, area.Height * 0.14);

        if (!IsVisible) Show();
        Activate();
        _input.Focus();
    }

    internal void RebuildCommands()
    {
        var cmds = new List<PaletteCommand>();
        var owner = _shell.Owner;
        var state = owner.State;

        // 1. Pinned Applications
        foreach (var app in state.Applications.Take(25))
        {
            string id = app.Id;
            cmds.Add(new PaletteCommand("应用", app.DisplayName, app.Path, "\uE71D", "#2563EB", "", () => owner.LaunchApplication(id)));
        }

        // 2. Tools
        cmds.Add(new PaletteCommand("工具", "区域截图", "框选屏幕区域并复制或保存 PNG", "\uE722", "#0EA5E9", _shell.GetShortcutLabel(ShortcutCatalog.Screenshot), () => owner.TriggerScreenshot()));
        cmds.Add(new PaletteCommand("工具", "窗口置顶", "点选任意窗口切换置顶", "\uE718", "#A855F7", _shell.GetShortcutLabel(ShortcutCatalog.Pin), () => owner.TriggerPickPinWindow()));
        cmds.Add(new PaletteCommand("工具", "取消全部窗口置顶", "恢复所有由文件坞置顶的窗口", "\uE711", "#9333EA", "", () => owner.TriggerUnpinAllWindows()));
        cmds.Add(new PaletteCommand("工具", "整理内存", "温和清理后台应用工作集", "\uE950", "#10B981", "", () => { _ = owner.OrganizeMemoryAsync(); _shell.ShowToast("正在温和整理后台内存…"); }));
        cmds.Add(new PaletteCommand("工具", "快捷键管理", "修改全局快捷键与冲突检测", "\uE765", "#6366F1", "", () => _shell.OpenStudio("keys")));
        cmds.Add(new PaletteCommand("工具", "软件内部快捷键目录", "扫描窗口菜单与前台键位映射", "\uE82D", "#F59E0B", "", () => owner.OpenAppShortcutCatalogDialog()));

        // 3. System Controls
        cmds.Add(new PaletteCommand("控制", "静音 / 取消静音", "切换当前输出设备静音状态", "\uE74F", "#64748B", "", () =>
        {
            owner.EnsureControlCenterInitialized();
            var o = owner.AudioControllerService?.Current.Output;
            if (o?.Target != null) owner.AudioControllerService!.SetLevel(o.Target, mute: !(o.Muted == true));
            _shell.ShowToast("已切换输出静音");
        }));
        foreach (var (choice, name) in new[] { (PowerModeChoice.Efficiency, "最佳能效"), (PowerModeChoice.Balanced, "平衡"), (PowerModeChoice.Performance, "最佳性能") })
        {
            var c = choice;
            cmds.Add(new PaletteCommand("控制", "电源模式：" + name, "切换系统电源性能偏好", "\uE945", "#F97316", "", () =>
            {
                owner.EnsureControlCenterInitialized();
                if (owner.PowerControllerService != null) owner.PowerControllerService.SetMode(c, owner.PowerControllerService.Current.Supply);
                _shell.ShowToast("电源模式：" + name);
            }));
        }
        foreach (int pct in new[] { 30, 50, 75, 100 })
        {
            int p = pct;
            cmds.Add(new PaletteCommand("控制", $"屏幕亮度 {p}%", "调节当前主屏幕亮度", "\uE706", "#EAB308", "", () =>
            {
                owner.EnsureControlCenterInitialized();
                var dev = owner.BrightnessControllerService?.Current.Devices.FirstOrDefault(d => d.Id == state.PreferredBrightnessDisplayId)
                    ?? owner.BrightnessControllerService?.Current.Devices.FirstOrDefault();
                if (dev != null) owner.BrightnessControllerService!.SetBrightness(dev.Target, p);
                _shell.ShowToast($"屏幕亮度已设为 {p}%");
            }));
        }

        // 4. Pinned Files & Folders (use cached kinds to avoid synchronous Directory.Exists stalls on offline shares)
        foreach (var pin in state.Pins.OrderBy(p => p.Order).Take(20))
        {
            string path = pin.Path;
            string name = string.IsNullOrWhiteSpace(pin.DisplayName) ? Path.GetFileName(path.TrimEnd('\\')) : pin.DisplayName;
            bool isDir = owner.TryGetCachedDirectoryKind(path, out bool cachedDir)
                ? cachedDir
                : path.EndsWith('\\') || path.EndsWith('/') || string.IsNullOrEmpty(Path.GetExtension(path));
            cmds.Add(new PaletteCommand("文件", name, path, isDir ? "\uE8B7" : "\uE8A5", isDir ? "#F59E0B" : "#3B82F6", "", () => { try { FileService.Open(path); } catch { } }));
        }

        // 5. Today's Todos
        DateTime today = PlanRules.Today;
        foreach (var plan in state.Plans.Where(p => PlanRules.Appears(p, today)).Take(12))
        {
            string id = plan.Id;
            bool done = PlanRules.DoneToday(plan, today);
            cmds.Add(new PaletteCommand("安排", plan.Title, done ? "今日已完成 · 回车取消完成" : "今日待办 · 回车标记完成", "\uE73A", "#22C55E", "", () => { _ = _shell.ToggleTodayPlanDoneAsync(id); _shell.ShowToast(done ? "已取消完成：" + plan.Title : "已完成：" + plan.Title); }));
        }

        // 6. Dock & Studio Settings
        cmds.Add(new PaletteCommand("外观与 Dock", "打开工作台 · Dock 外观", "调整停靠边缘、图标大小与放大倍率", "\uE713", "#0EA5E9", "", () => _shell.OpenStudio("look")));
        foreach (var (edge, label) in new[] { ("Bottom", "底部"), ("Top", "顶部"), ("Left", "左侧"), ("Right", "右侧") })
        {
            string e = edge;
            cmds.Add(new PaletteCommand("外观与 Dock", "Dock 停靠到" + label, "立即切换 Dock 屏幕停靠边缘", "\uE7F4", "#6366F1", "", () => { _shell.Settings.Edge = e; _shell.ApplySettingsChange(); _shell.ShowToast("Dock 已停靠到" + label); }));
        }
        foreach (var (style, label) in new[] { ("MiniCapsule", "迷你胶囊"), ("EdgeHandle", "极细呼吸光条"), ("ZeroPixel", "零像素隐藏") })
        {
            string st = style;
            cmds.Add(new PaletteCommand("外观与 Dock", "收起形态：" + label, "应用遮挡 Dock 时的收起样式", "\uE946", "#8B5CF6", "", () => { _shell.SetCollapsedStyle(st); _shell.ShowToast("收起形态已切换为：" + label); }));
        }
        cmds.Add(new PaletteCommand("外观与 Dock", "切换深色 / 浅色主题", "立即切换文件坞界面主题", "\uE793", "#EC4899", "", () => owner.SetThemeMode(owner.IsDarkTheme ? "Light" : "Dark")));

        _allCommands = cmds;
    }

    internal void ApplyFilter(string query)
    {
        string q = query.Trim();
        _filtered = q.Length == 0
            ? _allCommands.Take(16).ToList()
            : _allCommands.Where(c =>
                c.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Group.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase))
              .Take(24)
              .ToList();

        if (_selectedIndex >= _filtered.Count) _selectedIndex = Math.Max(0, _filtered.Count - 1);
        RenderResults();
    }

    private void RenderResults()
    {
        _resultsPanel.Children.Clear();
        _renderedRows.Clear();
        if (_filtered.Count == 0)
        {
            _resultsPanel.Children.Add(new TextBlock
            {
                Text = "没有匹配的命令、应用或文件",
                FontSize = 12.5, Foreground = DockThemeHelper.Muted(_dark),
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 22, 0, 22)
            });
            return;
        }

        string? lastGroup = null;
        for (int i = 0; i < _filtered.Count; i++)
        {
            var cmd = _filtered[i];
            if (cmd.Group != lastGroup)
            {
                lastGroup = cmd.Group;
                _resultsPanel.Children.Add(new TextBlock
                {
                    Text = cmd.Group, FontSize = 11, FontWeight = FontWeights.SemiBold,
                    Foreground = DockThemeHelper.Muted(_dark),
                    Margin = new Thickness(10, i == 0 ? 4 : 10, 10, 4)
                });
            }

            bool sel = i == _selectedIndex;
            var dp = new DockPanel();
            var ico = DockThemeHelper.MakeIconSquircle(cmd.Glyph, DockThemeHelper.FreezeBrush(cmd.AccentHex), 28, 8, 13);
            ico.Margin = new Thickness(0, 0, 10, 0);
            DockPanel.SetDock(ico, System.Windows.Controls.Dock.Left);
            dp.Children.Add(ico);

            if (!string.IsNullOrWhiteSpace(cmd.ShortcutHint) && cmd.ShortcutHint != "未设置")
            {
                var caps = DockThemeHelper.MakeKeycaps(cmd.ShortcutHint, _dark);
                DockPanel.SetDock(caps, System.Windows.Controls.Dock.Right);
                dp.Children.Add(caps);
            }

            var textCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var titleBlock = new TextBlock
            {
                Text = cmd.Title, FontSize = 13, FontWeight = FontWeights.Medium,
                Foreground = sel ? Brushes.White : DockThemeHelper.Ink(_dark),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            textCol.Children.Add(titleBlock);
            TextBlock? subtitleBlock = null;
            if (!string.IsNullOrEmpty(cmd.Subtitle))
            {
                subtitleBlock = new TextBlock
                {
                    Text = cmd.Subtitle, FontSize = 11,
                    Foreground = sel ? DockThemeHelper.FreezeBrush(Color.FromArgb(215, 255, 255, 255)) : DockThemeHelper.Muted(_dark),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                textCol.Children.Add(subtitleBlock);
            }
            dp.Children.Add(textCol);

            int idx = i;
            var row = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(2, 1, 2, 1),
                Background = sel ? DockThemeHelper.TileActive(_dark) : Brushes.Transparent,
                Cursor = Cursors.Hand,
                Child = dp
            };
            row.MouseEnter += (_, _) => SelectIndex(idx, bringIntoView: false);
            row.MouseLeftButtonUp += (_, _) => ExecuteIndex(idx);
            _renderedRows.Add((row, titleBlock, subtitleBlock));
            _resultsPanel.Children.Add(row);
        }
    }

    private void SelectIndex(int nextIndex, bool bringIntoView)
    {
        if (nextIndex < 0 || nextIndex >= _renderedRows.Count || nextIndex == _selectedIndex) return;
        int prev = _selectedIndex;
        _selectedIndex = nextIndex;
        ApplyRowSelectionStyle(prev, selected: false);
        ApplyRowSelectionStyle(nextIndex, selected: true);
        if (bringIntoView) _renderedRows[nextIndex].Row.BringIntoView();
    }

    private void ApplyRowSelectionStyle(int index, bool selected)
    {
        if (index < 0 || index >= _renderedRows.Count) return;
        var (row, title, subtitle) = _renderedRows[index];
        row.Background = selected ? DockThemeHelper.TileActive(_dark) : Brushes.Transparent;
        title.Foreground = selected ? Brushes.White : DockThemeHelper.Ink(_dark);
        if (subtitle != null)
            subtitle.Foreground = selected
                ? DockThemeHelper.FreezeBrush(Color.FromArgb(215, 255, 255, 255))
                : DockThemeHelper.Muted(_dark);
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Hide();
            e.Handled = true;
        }
        else if (e.Key == Key.Down && _filtered.Count > 0)
        {
            SelectIndex((_selectedIndex + 1) % _filtered.Count, bringIntoView: true);
            e.Handled = true;
        }
        else if (e.Key == Key.Up && _filtered.Count > 0)
        {
            SelectIndex((_selectedIndex - 1 + _filtered.Count) % _filtered.Count, bringIntoView: true);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && _filtered.Count > 0)
        {
            ExecuteIndex(_selectedIndex);
            e.Handled = true;
        }
    }

    private void ExecuteIndex(int idx)
    {
        if (idx < 0 || idx >= _filtered.Count) return;
        var cmd = _filtered[idx];
        Hide();
        try { cmd.Execute(); } catch (Exception ex) { _shell.ShowToast("执行失败：" + ex.Message); }
    }
}
