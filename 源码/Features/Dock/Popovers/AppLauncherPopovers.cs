using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace FileDockDemo.Features.DockShell.Popovers;

// App Group Sub-Dock Popover: 4-column grid of apps belonging to a user-defined DockAppGroup.
internal sealed class AppGroupPopoverView : IDockPopoverContent
{
    private readonly DockShellController _shell;
    private readonly string _groupId;
    private readonly StackPanel _root = new();
    private CancellationTokenSource? _iconCts;
    private bool _dark;
    private bool _disposed;

    public double PreferredWidth => 368;
    public UIElement View => _root;

    internal AppGroupPopoverView(DockShellController shell, string groupId)
    {
        _shell = shell;
        _groupId = groupId;
        _dark = shell.Owner.IsDarkTheme;
    }

    public void ApplyTheme(bool dark)
    {
        _dark = dark;
        Render();
    }

    public bool TryNavigateBack() => false;
    public void OnShown() => Render();
    public void OnHidden() => CancelIconLoads();
    public void Dispose()
    {
        _disposed = true;
        CancelIconLoads();
    }

    private void CancelIconLoads()
    {
        _iconCts?.Cancel();
        _iconCts?.Dispose();
        _iconCts = null;
    }

    private void Render()
    {
        CancelIconLoads();
        var cts = _iconCts = new CancellationTokenSource();
        _root.Children.Clear();
        var group = _shell.Settings.AppGroups.FirstOrDefault(g => string.Equals(g.Id, _groupId, StringComparison.OrdinalIgnoreCase));
        if (group == null)
        {
            _root.Children.Add(new TextBlock
            {
                Text = "该应用分组已移除",
                Foreground = DockThemeHelper.Muted(_dark),
                FontSize = 12.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 20, 0, 20)
            });
            return;
        }

        var appsById = _shell.Owner.State.Applications.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
        var members = group.ApplicationIds
            .Where(id => appsById.ContainsKey(id))
            .Select(id => appsById[id])
            .ToList();
        var running = _shell.WindowTracker.CachedSnapshot;

        // Header
        var header = new DockPanel { Margin = new Thickness(2, 0, 2, 10) };
        var editBtn = DockThemeHelper.MakeFlatButton(
            new TextBlock { Text = "编辑分组 ›", FontSize = 11.5, Foreground = DockThemeHelper.Accent(_dark) },
            () => { _shell.CloseActivePopover(); _shell.OpenStudio("items"); }, _dark, 7, new Thickness(7, 3, 7, 3));
        DockPanel.SetDock(editBtn, System.Windows.Controls.Dock.Right);
        header.Children.Add(editBtn);

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock
        {
            Text = group.Name,
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = DockThemeHelper.Ink(_dark),
            VerticalAlignment = VerticalAlignment.Center
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = $" · {members.Count}",
            FontSize = 12,
            Foreground = DockThemeHelper.Muted(_dark),
            VerticalAlignment = VerticalAlignment.Center
        });
        header.Children.Add(titleStack);
        _root.Children.Add(header);

        if (members.Count == 0)
        {
            _root.Children.Add(new TextBlock
            {
                Text = "此分组还没有应用，可在工作台 → Dock 项目中勾选添加",
                Foreground = DockThemeHelper.Muted(_dark),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(8, 16, 8, 16)
            });
            return;
        }

        var grid = new UniformGrid { Columns = 4 };
        foreach (var app in members)
        {
            string key = string.IsNullOrWhiteSpace(app.Path) ? "" : RunningWindowTracker.NormalizeAppKey(app.Path);
            var run = key.Length > 0 ? running.FirstOrDefault(g => string.Equals(g.AppKey, key, StringComparison.OrdinalIgnoreCase)) : null;
            var icon = run?.Icon ?? _shell.WindowTracker.TryGetCachedAppIcon(app.Path, app.AppId);
            grid.Children.Add(BuildAppTile(group, app, icon, run, cts.Token));
        }

        var scroll = new ScrollViewer
        {
            Content = grid,
            MaxHeight = 290,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        _root.Children.Add(scroll);
    }

    private Border BuildAppTile(DockAppGroup group, ApplicationEntry app, ImageSource? icon, RunningAppGroup? run, CancellationToken token)
    {
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var iconBox = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(11),
            Background = icon != null
                ? DockThemeHelper.FreezeBrush(_dark ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(145, 255, 255, 255))
                : DockThemeHelper.FreezeGradient("#2563EB", "#38BDF8"),
            BorderThickness = new Thickness(0.75),
            BorderBrush = DockThemeHelper.GlassBorder(_dark),
            Child = icon != null
                ? (UIElement)new Image { Source = icon, Width = 30, Height = 30, Stretch = Stretch.Uniform }
                : new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(app.DisplayName) ? "A" : app.DisplayName.Trim()[..1].ToUpperInvariant(),
                    Foreground = Brushes.White, FontSize = 18, FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
        };
        if (icon == null && !App.IsSelfTest && (!string.IsNullOrWhiteSpace(app.Path) || !string.IsNullOrWhiteSpace(app.AppId)))
            _ = LoadIconIntoBoxAsync(iconBox, app.Path, app.AppId, token);

        stack.Children.Add(iconBox);

        var nameRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 5, 0, 0) };
        if (run is { Windows.Count: > 0 })
        {
            nameRow.Children.Add(new Border
            {
                Width = 5, Height = 5, CornerRadius = new CornerRadius(3),
                Background = DockThemeHelper.Accent(_dark),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 3, 0)
            });
        }
        nameRow.Children.Add(new TextBlock
        {
            Text = app.DisplayName,
            FontSize = 11,
            Foreground = DockThemeHelper.Ink(_dark),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 68,
            TextAlignment = TextAlignment.Center
        });
        stack.Children.Add(nameRow);

        var tile = new Border
        {
            Margin = new Thickness(3),
            Padding = new Thickness(4, 7, 4, 6),
            CornerRadius = new CornerRadius(11),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = app.DisplayName,
            Child = stack
        };
        tile.MouseEnter += (_, _) => tile.Background = DockThemeHelper.TileHover(_dark);
        tile.MouseLeave += (_, _) => tile.Background = Brushes.Transparent;
        tile.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (run is { Windows.Count: > 0 })
                DockNative.ActivateWindow(run.Windows[0].Handle);
            else
                _shell.Owner.LaunchApplication(app.Id);
            _shell.CloseActivePopover();
        };
        tile.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            var menu = new ContextMenu();
            AddMenuItem(menu, "打开 / 新建窗口", () => { _shell.Owner.LaunchApplication(app.Id); _shell.CloseActivePopover(); });
            if (!string.IsNullOrWhiteSpace(app.Path))
                AddMenuItem(menu, "打开所在位置", () => _shell.Owner.RevealApplicationLocation(app.Path));
            menu.Items.Add(new Separator());
            AddMenuItem(menu, "从本分组移除（回到 Dock）", () =>
            {
                group.ApplicationIds.RemoveAll(id => string.Equals(id, app.Id, StringComparison.OrdinalIgnoreCase));
                _shell.ApplySettingsChange();
                Render();
            });
            menu.PlacementTarget = tile;
            menu.IsOpen = true;
        };
        return tile;
    }

    private async Task LoadIconIntoBoxAsync(Border iconBox, string? path, string? appId, CancellationToken token)
    {
        try
        {
            var loaded = await ApplicationIconLoader.LoadAsync(path, appId, token);
            if (loaded == null || token.IsCancellationRequested || _disposed) return;
            _shell.WindowTracker.CacheAppIcon(path, appId, loaded);
            await _shell.Owner.Dispatcher.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || _disposed) return;
                iconBox.Background = DockThemeHelper.FreezeBrush(_dark ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(145, 255, 255, 255));
                iconBox.Child = new Image { Source = loaded, Width = 30, Height = 30, Stretch = Stretch.Uniform };
            });
        }
        catch { }
    }

    private static void AddMenuItem(ItemsControl menu, string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }
}

// All-Apps Launcher Popover (Launchpad): 4-column searchable grid of pinned + primary installed apps
// (system & utility tools are hidden by default unless toggled on or explicitly searched),
// with full async high-res Shell/UWP icon loading via ApplicationIconLoader!
internal sealed class AllAppsPopoverView : IDockPopoverContent
{
    private readonly DockShellController _shell;
    private readonly StackPanel _root = new();
    private readonly TextBox _searchBox = new();
    private readonly TextBlock _searchPlaceholder = new();
    private readonly ContentPresenter _gridHost = new();
    private readonly TextBlock _footerStatus = new();
    private readonly ContentPresenter _systemToggleHost = new();
    private CancellationTokenSource? _iconCts;
    private bool _dark;
    private bool _disposed;
    private bool _showSystemTools;
    private List<LauncherEntry> _filtered = [];

    private sealed record LauncherEntry(
        string Key,
        string Name,
        string? Path,
        string? AppId,
        bool IsPinned,
        bool IsSystemTool,
        ApplicationEntry? AppEntry,
        DiscoveredApp? Discovered,
        RunningAppGroup? RunningGroup,
        ImageSource? Icon);

    public double PreferredWidth => 456;
    public UIElement View => _root;
    internal int VisibleEntryCount => _filtered.Count;
    internal bool ShowSystemTools => _showSystemTools;

    internal AllAppsPopoverView(DockShellController shell)
    {
        _shell = shell;
        _dark = shell.Owner.IsDarkTheme;
    }

    internal void SetSearchQueryForTest(string query) => _searchBox.Text = query;

    public void ApplyTheme(bool dark)
    {
        _dark = dark;
        BuildChrome();
        RenderEntries();
    }

    public bool TryNavigateBack()
    {
        if (!string.IsNullOrEmpty(_searchBox.Text))
        {
            _searchBox.Text = "";
            return true;
        }
        if (_showSystemTools)
        {
            _showSystemTools = false;
            RenderEntries();
            return true;
        }
        return false;
    }

    public void OnShown()
    {
        BuildChrome();
        RenderEntries();
        if (!App.IsSelfTest && !_shell.Owner.DiscoveredAppsLoaded)
            _ = LoadInstalledAsync();
    }

    public void OnHidden() => CancelIconLoads();

    public void Dispose()
    {
        _disposed = true;
        CancelIconLoads();
    }

    private void CancelIconLoads()
    {
        _iconCts?.Cancel();
        _iconCts?.Dispose();
        _iconCts = null;
    }

    private async Task LoadInstalledAsync()
    {
        try
        {
            await _shell.Owner.RefreshInstalledApplicationsAsync(force: false);
            if (_disposed) return;
            await _shell.Owner.Dispatcher.InvokeAsync(RenderEntries);
        }
        catch { }
    }

    private static void DetachFromParent(FrameworkElement el)
    {
        if (el.Parent is Panel p) p.Children.Remove(el);
        else if (el.Parent is ContentControl cc) cc.Content = null;
        else if (el.Parent is Decorator d) d.Child = null;
    }

    private void BuildChrome()
    {
        DetachFromParent(_searchBox);
        DetachFromParent(_searchPlaceholder);
        DetachFromParent(_gridHost);
        DetachFromParent(_footerStatus);
        DetachFromParent(_systemToggleHost);
        _root.Children.Clear();

        // Header
        var header = new DockPanel { Margin = new Thickness(2, 0, 2, 10) };
        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal };
        var addBtn = DockThemeHelper.MakeFlatButton(
            new TextBlock { Text = "＋ 添加应用", FontSize = 11.5, Foreground = DockThemeHelper.Accent(_dark) },
            () => { _shell.CloseActivePopover(); _shell.Owner.OpenAddApplicationsDialogFromDock(); }, _dark, 7, new Thickness(7, 3, 7, 3));
        var manageBtn = DockThemeHelper.MakeFlatButton(
            new TextBlock { Text = "管理 ›", FontSize = 11.5, Foreground = DockThemeHelper.Muted(_dark) },
            () => { _shell.CloseActivePopover(); _shell.OpenStudio("apps"); }, _dark, 7, new Thickness(7, 3, 7, 3));
        rightBtns.Children.Add(addBtn);
        rightBtns.Children.Add(manageBtn);
        DockPanel.SetDock(rightBtns, System.Windows.Controls.Dock.Right);
        header.Children.Add(rightBtns);

        header.Children.Add(new TextBlock
        {
            Text = "全部应用",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = DockThemeHelper.Ink(_dark),
            VerticalAlignment = VerticalAlignment.Center
        });
        _root.Children.Add(header);

        // Search input
        var searchGrid = new Grid();
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        searchGrid.Children.Add(new TextBlock
        {
            Text = "\uE721", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13,
            Foreground = DockThemeHelper.Muted(_dark), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0)
        });

        _searchBox.Background = Brushes.Transparent;
        _searchBox.BorderThickness = new Thickness(0);
        _searchBox.Foreground = DockThemeHelper.Ink(_dark);
        _searchBox.CaretBrush = DockThemeHelper.Ink(_dark);
        _searchBox.FontSize = 12.5;
        _searchBox.VerticalContentAlignment = VerticalAlignment.Center;
        _searchBox.TextChanged -= OnSearchChanged;
        _searchBox.TextChanged += OnSearchChanged;
        _searchBox.PreviewKeyDown -= OnSearchKeyDown;
        _searchBox.PreviewKeyDown += OnSearchKeyDown;

        _searchPlaceholder.Text = "搜索固定应用或本机已安装软件…（回车启动首项）";
        _searchPlaceholder.FontSize = 12;
        _searchPlaceholder.Foreground = DockThemeHelper.Muted(_dark);
        _searchPlaceholder.IsHitTestVisible = false;
        _searchPlaceholder.VerticalAlignment = VerticalAlignment.Center;
        _searchPlaceholder.Visibility = string.IsNullOrEmpty(_searchBox.Text) ? Visibility.Visible : Visibility.Collapsed;

        var overlay = new Grid();
        overlay.Children.Add(_searchBox);
        overlay.Children.Add(_searchPlaceholder);
        Grid.SetColumn(overlay, 1);
        searchGrid.Children.Add(overlay);

        var searchCard = DockThemeHelper.MakeSectionCard(searchGrid, _dark, 11, new Thickness(10, 6, 10, 6));
        searchCard.Margin = new Thickness(0, 0, 0, 10);
        _root.Children.Add(searchCard);

        // Scrollable 4-column grid
        var scroll = new ScrollViewer
        {
            Content = _gridHost,
            MaxHeight = 320,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        _root.Children.Add(scroll);

        // Footer (status + optional System Tools toggle)
        var footerRow = new DockPanel();
        DockPanel.SetDock(_systemToggleHost, System.Windows.Controls.Dock.Right);
        footerRow.Children.Add(_systemToggleHost);
        _footerStatus.FontSize = 11;
        _footerStatus.Foreground = DockThemeHelper.Muted(_dark);
        _footerStatus.VerticalAlignment = VerticalAlignment.Center;
        footerRow.Children.Add(_footerStatus);

        var footer = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = DockThemeHelper.Hairline(_dark),
            Margin = new Thickness(0, 10, 0, 0),
            Padding = new Thickness(2, 8, 2, 0),
            Child = footerRow
        };
        _root.Children.Add(footer);
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        _searchPlaceholder.Visibility = string.IsNullOrEmpty(_searchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        RenderEntries();
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _filtered.Count > 0)
        {
            e.Handled = true;
            LaunchEntry(_filtered[0]);
        }
    }

    private (List<LauncherEntry> Visible, int HiddenSystemToolCount) CollectEntries(string query)
    {
        var result = new List<LauncherEntry>();
        var state = _shell.Owner.State;
        var running = _shell.WindowTracker.CachedSnapshot;
        bool hasQuery = !string.IsNullOrEmpty(query);

        // 1. Saved / Pinned applications first
        foreach (var app in state.Applications
            .OrderByDescending(a => a.Pinned)
            .ThenBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase))
        {
            if (hasQuery &&
                !app.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrEmpty(app.Path) || !app.Path.Contains(query, StringComparison.OrdinalIgnoreCase)))
                continue;

            string runKey = string.IsNullOrWhiteSpace(app.Path) ? "" : RunningWindowTracker.NormalizeAppKey(app.Path);
            var run = runKey.Length > 0 ? running.FirstOrDefault(g => string.Equals(g.AppKey, runKey, StringComparison.OrdinalIgnoreCase)) : null;
            var icon = run?.Icon ?? _shell.WindowTracker.TryGetCachedAppIcon(app.Path, app.AppId);
            result.Add(new LauncherEntry("app:" + app.Id, app.DisplayName, app.Path, app.AppId, app.Pinned, false, app, null, run, icon));
        }

        // 2. Partition discovered apps using the app's official Primary vs Secondary (System & Utility Tools) classifier!
        var split = ApplicationCatalog.PartitionDiscovered(
            _shell.Owner.DiscoveredAppsSnapshot,
            state.Applications,
            state.HiddenApplicationIds,
            state.PromotedApplicationIds,
            state.DemotedApplicationIds,
            hasQuery ? query : null);

        void AppendDiscovered(IEnumerable<DiscoveredApp> apps, bool isSystemTool)
        {
            foreach (var d in apps.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                string runKey = string.IsNullOrWhiteSpace(d.Path) ? "" : RunningWindowTracker.NormalizeAppKey(d.Path);
                var run = runKey.Length > 0 ? running.FirstOrDefault(g => string.Equals(g.AppKey, runKey, StringComparison.OrdinalIgnoreCase)) : null;
                var icon = run?.Icon ?? _shell.WindowTracker.TryGetCachedAppIcon(d.Path, d.Id);
                result.Add(new LauncherEntry("disc:" + d.Id, d.Name, d.Path, d.Id, false, isSystemTool, null, d, run, icon));
            }
        }

        AppendDiscovered(split.Primary, isSystemTool: false);

        // System tools are hidden by default; show them only when user toggles them on OR explicitly searches!
        if (hasQuery || _showSystemTools)
            AppendDiscovered(split.Secondary, isSystemTool: true);

        return (result, hasQuery ? 0 : split.Secondary.Count);
    }

    private void RenderEntries()
    {
        CancelIconLoads();
        var cts = _iconCts = new CancellationTokenSource();

        string q = _searchBox.Text.Trim();
        var (visible, hiddenSystemCount) = CollectEntries(q);
        _filtered = visible;

        if (_filtered.Count == 0)
        {
            _gridHost.Content = new TextBlock
            {
                Text = _shell.Owner.IsDiscoveringApps ? "正在扫描本机已安装软件…" : "没有找到匹配的应用",
                Foreground = DockThemeHelper.Muted(_dark),
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 26, 0, 26)
            };
        }
        else
        {
            var grid = new UniformGrid { Columns = 4 };
            foreach (var entry in _filtered.Take(80))
                grid.Children.Add(BuildTile(entry, cts.Token));
            _gridHost.Content = grid;
        }

        if (hiddenSystemCount > 0 && string.IsNullOrEmpty(q))
        {
            string toggleText = _showSystemTools ? "隐藏系统工具" : $"系统工具 ({hiddenSystemCount})";
            _systemToggleHost.Content = DockThemeHelper.MakeFlatButton(
                new TextBlock { Text = toggleText, FontSize = 11, Foreground = _showSystemTools ? DockThemeHelper.Accent(_dark) : DockThemeHelper.Muted(_dark) },
                () => { _showSystemTools = !_showSystemTools; RenderEntries(); },
                _dark, 6, new Thickness(6, 2, 6, 2));
        }
        else
        {
            _systemToggleHost.Content = null;
        }

        string scanNote = _shell.Owner.IsDiscoveringApps ? " · 正在扫描…" : "";
        _footerStatus.Text = $"共 {_filtered.Count} 个应用 · 右键固定或分组{scanNote}";
    }

    private Border BuildTile(LauncherEntry entry, CancellationToken token)
    {
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var iconBox = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(11),
            Background = entry.Icon != null
                ? DockThemeHelper.FreezeBrush(_dark ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(145, 255, 255, 255))
                : DockThemeHelper.FreezeGradient(entry.IsPinned ? "#2563EB" : "#6366F1", entry.IsPinned ? "#38BDF8" : "#8B5CF6"),
            BorderThickness = new Thickness(0.75),
            BorderBrush = DockThemeHelper.GlassBorder(_dark),
            Child = entry.Icon != null
                ? (UIElement)new Image { Source = entry.Icon, Width = 30, Height = 30, Stretch = Stretch.Uniform }
                : new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(entry.Name) ? "A" : entry.Name.Trim()[..1].ToUpperInvariant(),
                    Foreground = Brushes.White, FontSize = 18, FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
        };
        if (entry.Icon == null && !App.IsSelfTest && (!string.IsNullOrWhiteSpace(entry.Path) || !string.IsNullOrWhiteSpace(entry.AppId)))
            _ = LoadIconIntoBoxAsync(iconBox, entry.Path, entry.AppId, token);

        stack.Children.Add(iconBox);

        var nameRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 5, 0, 0) };
        if (entry.RunningGroup is { Windows.Count: > 0 })
        {
            nameRow.Children.Add(new Border
            {
                Width = 5, Height = 5, CornerRadius = new CornerRadius(3),
                Background = DockThemeHelper.Accent(_dark),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 3, 0)
            });
        }
        nameRow.Children.Add(new TextBlock
        {
            Text = entry.Name,
            FontSize = 11,
            Foreground = DockThemeHelper.Ink(_dark),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 82,
            TextAlignment = TextAlignment.Center
        });
        stack.Children.Add(nameRow);

        var tile = new Border
        {
            Margin = new Thickness(3),
            Padding = new Thickness(4, 7, 4, 6),
            CornerRadius = new CornerRadius(11),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = entry.Name,
            Child = stack
        };
        tile.MouseEnter += (_, _) => tile.Background = DockThemeHelper.TileHover(_dark);
        tile.MouseLeave += (_, _) => tile.Background = Brushes.Transparent;
        tile.MouseLeftButtonUp += (_, e) => { e.Handled = true; LaunchEntry(entry); };
        tile.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            var menu = new ContextMenu();
            AddMenuItem(menu, "打开", () => LaunchEntry(entry));
            if (entry.AppEntry != null)
            {
                AddMenuItem(menu, entry.IsPinned ? "从 Dock 取消固定" : "固定到 Dock", async () =>
                {
                    await _shell.Owner.SetApplicationPinnedAsync(entry.AppEntry.Id, !entry.IsPinned);
                    _shell.QueueDockRefresh();
                    RenderEntries();
                });
                if (_shell.Settings.AppGroups.Count > 0)
                {
                    var grpMenu = new MenuItem { Header = "移入应用分组" };
                    foreach (var g in _shell.Settings.AppGroups)
                    {
                        var grp = g;
                        AddMenuItem(grpMenu, grp.Name, () =>
                        {
                            if (!grp.ApplicationIds.Contains(entry.AppEntry.Id, StringComparer.OrdinalIgnoreCase))
                                grp.ApplicationIds.Add(entry.AppEntry.Id);
                            _shell.ApplySettingsChange();
                            _shell.ShowToast($"已移入分组「{grp.Name}」");
                        });
                    }
                    menu.Items.Add(grpMenu);
                }
            }
            else if (entry.Discovered != null)
            {
                AddMenuItem(menu, "固定到 Dock", async () =>
                {
                    await _shell.Owner.PinDiscoveredApplicationAsync(entry.Discovered);
                    _shell.QueueDockRefresh();
                    RenderEntries();
                });
                AddMenuItem(menu, "隐藏此应用", async () =>
                {
                    await _shell.Owner.HideDiscoveredApplicationAsync(entry.Discovered.Id);
                    RenderEntries();
                });
            }
            if (!string.IsNullOrWhiteSpace(entry.Path) && File.Exists(entry.Path))
                AddMenuItem(menu, "打开所在位置", () => _shell.Owner.RevealApplicationLocation(entry.Path));
            menu.PlacementTarget = tile;
            menu.IsOpen = true;
        };
        return tile;
    }

    private async Task LoadIconIntoBoxAsync(Border iconBox, string? path, string? appId, CancellationToken token)
    {
        try
        {
            var loaded = await ApplicationIconLoader.LoadAsync(path, appId, token);
            if (loaded == null || token.IsCancellationRequested || _disposed) return;
            _shell.WindowTracker.CacheAppIcon(path, appId, loaded);
            await _shell.Owner.Dispatcher.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || _disposed) return;
                iconBox.Background = DockThemeHelper.FreezeBrush(_dark ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(145, 255, 255, 255));
                iconBox.Child = new Image { Source = loaded, Width = 30, Height = 30, Stretch = Stretch.Uniform };
            });
        }
        catch { }
    }

    private void LaunchEntry(LauncherEntry entry)
    {
        if (entry.RunningGroup is { Windows.Count: > 0 })
            DockNative.ActivateWindow(entry.RunningGroup.Windows[0].Handle);
        else if (entry.AppEntry != null)
            _shell.Owner.LaunchApplication(entry.AppEntry.Id);
        else if (entry.Discovered != null)
            _shell.Owner.LaunchDiscoveredApplication(entry.Discovered);
        _shell.CloseActivePopover();
    }

    private static void AddMenuItem(ItemsControl menu, string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }
}
