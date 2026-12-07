using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace FileDockDemo;

internal sealed class ApplicationsView : UserControl, IDisposable
{
    private const string DragFormat = "FileDock.ApplicationEntry";
    private const string CommonDragFormat = "FileDock.CommonApplication";
    private const int MaxCachedIcons = 320;

    private sealed class TileIconBinding(Button tile, Image target, TextBlock fallback, string cacheKey, string? path, string? appId)
    {
        internal Button Tile { get; } = tile;
        internal Image Target { get; } = target;
        internal TextBlock Fallback { get; } = fallback;
        internal string CacheKey { get; } = cacheKey;
        internal string? Path { get; } = path;
        internal string? AppId { get; } = appId;
        internal bool Requested { get; set; }
    }

    private readonly StackPanel _content = new();
    private readonly ScrollViewer _scroll;
    private readonly TextBox _searchBox;
    private readonly TextBlock _searchPlaceholder;
    private readonly Button _clearSearchButton;
    private readonly Button _refreshButton;
    private readonly Func<IReadOnlyList<ApplicationEntry>> _entries;
    private readonly Func<(IReadOnlyList<DiscoveredApp> Apps, bool Loading, bool Loaded, string? Error, IReadOnlyList<string> HiddenIds, IReadOnlyList<string> PromotedIds, IReadOnlyList<string> DemotedIds, IReadOnlyList<string> CommonOrder)> _discovered;
    private readonly Func<bool, Task> _refreshInstalled;
    private readonly Action<ApplicationEntry> _launch, _edit, _shortcut;
    private readonly Action<DiscoveredApp> _launchDiscovered;
    private readonly Func<DiscoveredApp, Task<bool>> _pinDiscovered;
    private readonly Func<string, bool, Task<bool>> _setPinned;
    private readonly Func<ApplicationEntry, Task<bool>> _hideOrRemoveEntry;
    private readonly Func<string, Task<bool>> _hideDiscovered, _unhideDiscovered;
    private readonly Func<Task<bool>> _restoreAllHidden;
    private readonly Action<string> _revealLocation;
    private readonly Func<string[], Task> _add;
    private readonly Func<string, int, Task> _move;
    private readonly Func<string, string, IReadOnlyList<string>, Task<bool>> _moveCommon;
    private readonly Func<string, Task> _remove;
    private readonly Action<bool> _menu;

    private readonly Dictionary<string, ImageSource> _icons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _iconOrder = new();
    private readonly List<TileIconBinding> _iconBindings = [];
    private readonly List<WrapPanel> _tilePanels = [];
    private readonly DispatcherTimer _searchDebounce;
    private List<string> _currentCommonKeys = [];
    private CancellationTokenSource? _renderIconsCts;
    private string? _pressed;
    private Point _start;
    private bool _suppressClick, _disposed;

    internal string SearchText
    {
        get => _searchBox.Text;
        set => _searchBox.Text = value ?? "";
    }

    internal ApplicationsView(
        Func<IReadOnlyList<ApplicationEntry>> entries,
        Func<(IReadOnlyList<DiscoveredApp> Apps, bool Loading, bool Loaded, string? Error, IReadOnlyList<string> HiddenIds, IReadOnlyList<string> PromotedIds, IReadOnlyList<string> DemotedIds, IReadOnlyList<string> CommonOrder)> discovered,
        Func<bool, Task> refreshInstalled,
        Action addLocalFileDialog,
        Func<string[], Task> add,
        Action<ApplicationEntry> launch,
        Action<DiscoveredApp> launchDiscovered,
        Func<DiscoveredApp, Task<bool>> pinDiscovered,
        Func<string, bool, Task<bool>> setPinned,
        Func<ApplicationEntry, Task<bool>> hideOrRemoveEntry,
        Func<string, Task<bool>> hideDiscovered,
        Func<string, Task<bool>> unhideDiscovered,
        Func<Task<bool>> restoreAllHidden,
        Action<string> revealLocation,
        Action<ApplicationEntry> edit,
        Action<ApplicationEntry> shortcut,
        Func<string, int, Task> move,
        Func<string, string, IReadOnlyList<string>, Task<bool>> moveCommon,
        Func<string, Task> remove,
        Action<bool> menu)
    {
        _entries = entries;
        _discovered = discovered;
        _refreshInstalled = refreshInstalled;
        _launch = launch;
        _launchDiscovered = launchDiscovered;
        _pinDiscovered = pinDiscovered;
        _setPinned = setPinned;
        _hideOrRemoveEntry = hideOrRemoveEntry;
        _hideDiscovered = hideDiscovered;
        _unhideDiscovered = unhideDiscovered;
        _restoreAllHidden = restoreAllHidden;
        _revealLocation = revealLocation;
        _edit = edit;
        _shortcut = shortcut;
        _move = move;
        _moveCommon = moveCommon;
        _remove = remove;
        _add = add;
        _menu = menu;

        var root = new Grid();
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new());

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        _refreshButton = new Button
        {
            Content = new TextBlock { Text = "\uE72C", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13 },
            ToolTip = "重新扫描本机已安装软件",
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 0, 2, 0)
        };
        _refreshButton.SetResourceReference(StyleProperty, "QuietButton");
        _refreshButton.SetResourceReference(ForegroundProperty, "Muted");
        System.Windows.Automation.AutomationProperties.SetName(_refreshButton, "刷新应用列表");
        _refreshButton.Click += async (_, _) => await _refreshInstalled(true);
        actions.Children.Add(_refreshButton);

        var addButton = Ui.Button("＋ 添加", addLocalFileDialog);
        addButton.SetResourceReference(StyleProperty, "QuietButton");
        addButton.SetResourceReference(ForegroundProperty, "Accent");
        addButton.Margin = new Thickness(0);
        addButton.ToolTip = "选择本地 .exe 或 .lnk 程序添加到常用软件";
        actions.Children.Add(addButton);

        DockPanel.SetDock(actions, Dock.Right);
        header.Children.Add(actions);

        var title = Ui.Text("应用", 18);
        title.FontWeight = FontWeights.SemiBold;
        title.Margin = new Thickness(0);
        title.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(title);
        root.Children.Add(header);

        var searchBorder = new Border
        {
            Height = 34,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 0, 6, 0),
            Margin = new Thickness(0, 0, 0, 10)
        };
        searchBorder.SetResourceReference(Border.BackgroundProperty, "PaneInput");
        searchBorder.SetResourceReference(Border.BorderBrushProperty, "PaneOutline");

        var searchGrid = new Grid();
        searchGrid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        searchGrid.ColumnDefinitions.Add(new());
        searchGrid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });

        var searchGlyph = new TextBlock
        {
            Text = "\uE721",
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        searchGlyph.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        searchGrid.Children.Add(searchGlyph);

        var inputHost = new Grid { VerticalAlignment = VerticalAlignment.Center };
        _searchBox = new TextBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            FontSize = 12.5,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        _searchBox.SetResourceReference(ForegroundProperty, "Ink");
        System.Windows.Automation.AutomationProperties.SetName(_searchBox, "搜索常用软件");
        _searchBox.GotKeyboardFocus += (_, _) => searchBorder.SetResourceReference(Border.BorderBrushProperty, "Accent");
        _searchBox.LostKeyboardFocus += (_, _) => searchBorder.SetResourceReference(Border.BorderBrushProperty, "PaneOutline");

        _searchPlaceholder = new TextBlock
        {
            Text = "搜索常用软件",
            FontSize = 12.5,
            IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center
        };
        _searchPlaceholder.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        inputHost.Children.Add(_searchBox);
        inputHost.Children.Add(_searchPlaceholder);
        Grid.SetColumn(inputHost, 1);
        searchGrid.Children.Add(inputHost);

        _clearSearchButton = new Button
        {
            Content = "✕",
            FontSize = 11,
            Padding = new Thickness(6, 2, 6, 2),
            Visibility = Visibility.Collapsed,
            ToolTip = "清空搜索"
        };
        _clearSearchButton.SetResourceReference(StyleProperty, "QuietButton");
        _clearSearchButton.SetResourceReference(ForegroundProperty, "Muted");
        System.Windows.Automation.AutomationProperties.SetName(_clearSearchButton, "清空应用搜索");
        _clearSearchButton.Click += (_, _) => { _searchBox.Text = ""; _searchBox.Focus(); };
        Grid.SetColumn(_clearSearchButton, 2);
        searchGrid.Children.Add(_clearSearchButton);

        _searchDebounce = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(120) };
        _searchDebounce.Tick += (_, _) =>
        {
            _searchDebounce.Stop();
            if (!_disposed) Render(preserveScroll: false);
        };
        _searchBox.TextChanged += (_, _) =>
        {
            bool hasText = _searchBox.Text.Length > 0;
            _searchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
            _clearSearchButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
            if (App.IsSelfTest || !hasText)
            {
                _searchDebounce.Stop();
                Render(preserveScroll: false);
            }
            else
            {
                _searchDebounce.Stop();
                _searchDebounce.Start();
            }
        };

        searchBorder.Child = searchGrid;
        Grid.SetRow(searchBorder, 1);
        root.Children.Add(searchBorder);

        _scroll = Ui.Scroll(_content);
        _scroll.ScrollChanged += (_, _) => LoadVisibleIcons();
        Grid.SetRow(_scroll, 2);
        root.Children.Add(_scroll);

        Content = root;
        AllowDrop = true;
        SizeChanged += (_, _) => { SizeTiles(); LoadVisibleIcons(); };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                _ = _refreshInstalled(false);
                Render();
            }
        };
        PreviewDragOver += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.Copy;
                e.Handled = true;
            }
            else if (!e.Data.GetDataPresent(DragFormat) && !e.Data.GetDataPresent(CommonDragFormat))
            {
                e.Effects = DragDropEffects.None;
                e.Handled = true;
            }
        };
        DragOver += (_, e) =>
        {
            if (e.Data.GetDataPresent(DragFormat) || e.Data.GetDataPresent(CommonDragFormat))
            {
                e.Effects = DragDropEffects.None;
                e.Handled = true;
            }
        };
        Drop += async (_, e) =>
        {
            e.Handled = true;
            if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) await _add(paths);
        };
    }

    internal void FocusSearch()
    {
        _searchBox.Focus();
        _searchBox.SelectAll();
    }

    internal bool TryClearSearch()
    {
        if (_searchBox.Text.Length == 0) return false;
        _searchBox.Text = "";
        return true;
    }

    internal void Render(bool preserveScroll = true)
    {
        if (_disposed) return;
        double offset = preserveScroll ? _scroll.VerticalOffset : 0;
        ResetIconQueue();
        _content.Children.Clear();
        _tilePanels.Clear();

        var allEntries = _entries();
        var (allDiscovered, loading, loaded, error, hiddenIds, promotedIds, demotedIds, commonOrder) = _discovered();
        _refreshButton.IsEnabled = !loading;

        string query = _searchBox.Text.Trim();
        bool allowReorder = query.Length == 0;
        var pinned = ApplicationCatalog.FilterPinned(allEntries.Where(a => a.Pinned).ToList(), query);
        var unpinnedEntries = ApplicationCatalog.FilterPinned(allEntries.Where(a => !a.Pinned).ToList(), query);
        var primaryDiscovered = ApplicationCatalog.PartitionDiscovered(
            allDiscovered, allEntries, hiddenIds, promotedIds, demotedIds, query).Primary;

        bool hasPinnedSection = pinned.Count > 0;
        if (hasPinnedSection)
        {
            _content.Children.Add(BuildSectionHeader("固定应用", pinned.Count.ToString()));
            var pinnedPanel = new WrapPanel();
            foreach (var entry in pinned)
                pinnedPanel.Children.Add(CreateEntryTile(entry, isPinnedSection: true, allowReorder));
            _tilePanels.Add(pinnedPanel);
            _content.Children.Add(pinnedPanel);

            var divider = new Border { Height = 1, Margin = new Thickness(2, 10, 2, 10) };
            divider.SetResourceReference(Border.BackgroundProperty, "PaneOutline");
            _content.Children.Add(divider);
        }

        int commonCount = unpinnedEntries.Count + primaryDiscovered.Count;
        string commonBadge = loading && !loaded
            ? "正在扫描…"
            : loading
                ? $"{commonCount} · 刷新中"
                : commonCount.ToString();
        Button? hiddenButton = hiddenIds.Count > 0 ? CreateHiddenMenuButton(allDiscovered, hiddenIds) : null;
        _content.Children.Add(BuildSectionHeader("常用软件", commonBadge, hiddenButton));
        _currentCommonKeys = [];

        if (!string.IsNullOrWhiteSpace(error) && commonCount == 0)
        {
            var errPanel = new StackPanel { Margin = new Thickness(2, 4, 2, 8) };
            errPanel.Children.Add(Ui.Text(error, 12));
            var retry = Ui.Button("重试扫描", async () => await _refreshInstalled(true));
            retry.HorizontalAlignment = HorizontalAlignment.Left;
            errPanel.Children.Add(retry);
            _content.Children.Add(errPanel);
        }
        else if (loading && !loaded && commonCount == 0)
        {
            var hint = Ui.Text("正在自动读取本机常用软件…", 12);
            hint.Margin = new Thickness(2, 6, 2, 8);
            _content.Children.Add(hint);
        }
        else if (commonCount > 0)
        {
            var commonPanel = new WrapPanel();
            var merged = ApplicationCatalog.OrderCommonItems(
                unpinnedEntries
                    .Select(entry => (Key: ApplicationCatalog.EntryOrderKey(entry), Name: entry.DisplayName, Entry: (ApplicationEntry?)entry, Discovered: (DiscoveredApp?)null))
                    .Concat(primaryDiscovered.Select(app => (Key: ApplicationCatalog.AppOrderKey(app), Name: app.Name, Entry: (ApplicationEntry?)null, Discovered: (DiscoveredApp?)app))),
                item => item.Key,
                item => item.Name,
                commonOrder);
            _currentCommonKeys = merged.Select(item => item.Key).ToList();
            foreach (var item in merged)
            {
                if (item.Entry != null)
                    commonPanel.Children.Add(CreateEntryTile(item.Entry, isPinnedSection: false, allowReorder));
                else if (item.Discovered != null)
                    commonPanel.Children.Add(CreateDiscoveredTile(item.Discovered, allowReorder));
            }
            _tilePanels.Add(commonPanel);
            _content.Children.Add(commonPanel);
        }
        else if (query.Length > 0)
        {
            if (!hasPinnedSection)
            {
                var empty = Ui.Text("未找到匹配的常用软件，可点击右上角“＋ 添加”选择本地程序。", 12);
                empty.Margin = new Thickness(2, 8, 2, 8);
                _content.Children.Add(empty);
            }
        }
        else
        {
            var empty = Ui.Text("暂无常用软件，可点击右上角“＋ 添加”或拖入程序。", 12);
            empty.Margin = new Thickness(2, 6, 2, 8);
            _content.Children.Add(empty);
        }

        SizeTiles();
        _scroll.ScrollToVerticalOffset(offset);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, LoadVisibleIcons);
    }

    private UIElement BuildSectionHeader(string title, string badge, UIElement? rightControl = null)
    {
        var bar = new DockPanel { Margin = new Thickness(2, 0, 2, 6) };
        if (rightControl != null)
        {
            DockPanel.SetDock(rightControl, Dock.Right);
            bar.Children.Add(rightControl);
        }
        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var label = new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        left.Children.Add(label);
        if (!string.IsNullOrWhiteSpace(badge))
        {
            var count = new TextBlock { Text = "  " + badge, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
            count.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            count.Opacity = 0.78;
            left.Children.Add(count);
        }
        bar.Children.Add(left);
        return bar;
    }

    private Button CreateHiddenMenuButton(IReadOnlyList<DiscoveredApp> allDiscovered, IReadOnlyList<string> hiddenIds)
    {
        var button = new Button
        {
            Content = $"已隐藏 ({hiddenIds.Count})",
            FontSize = 11,
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(0),
            ToolTip = "查看或恢复已隐藏的应用"
        };
        button.SetResourceReference(StyleProperty, "QuietButton");
        button.SetResourceReference(ForegroundProperty, "Muted");
        System.Windows.Automation.AutomationProperties.SetName(button, "已隐藏的应用");

        var byId = allDiscovered.ToDictionary(a => a.Id, a => a.Name, StringComparer.OrdinalIgnoreCase);
        var menu = new ContextMenu();
        foreach (var id in hiddenIds)
        {
            string display = byId.TryGetValue(id, out var name) ? name : id;
            var item = new MenuItem { Header = "恢复：" + display };
            string targetId = id;
            item.Click += async (_, _) => await _unhideDiscovered(targetId);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var restoreAll = new MenuItem { Header = "恢复全部已隐藏应用" };
        restoreAll.Click += async (_, _) => await _restoreAllHidden();
        menu.Items.Add(restoreAll);
        menu.Opened += (_, _) => _menu(true);
        menu.Closed += (_, _) => _menu(false);

        button.Click += (_, _) => { menu.PlacementTarget = button; menu.IsOpen = true; };
        return button;
    }

    private Button CreateEntryTile(ApplicationEntry entry, bool isPinnedSection, bool allowReorder)
    {
        string subtitle = entry.IsShellApp ? entry.AppId : entry.Path;
        var (button, image, fallback, iconPlate) = CreateTileShell(entry.DisplayName, entry.DisplayName + "\n" + subtitle, entry.Id);

        button.Click += (_, _) => { if (!_suppressClick) _launch(entry); };
        if (allowReorder)
        {
            if (isPinnedSection)
            {
                AttachSameSectionDrag(button, iconPlate, DragFormat, entry.Id, async draggedId =>
                {
                    int index = _entries().ToList().FindIndex(a => a.Id == entry.Id);
                    if (index >= 0) await _move(draggedId, index);
                });
            }
            else
            {
                string orderKey = ApplicationCatalog.EntryOrderKey(entry);
                AttachSameSectionDrag(button, iconPlate, CommonDragFormat, orderKey,
                    async draggedKey => await _moveCommon(draggedKey, orderKey, _currentCommonKeys));
            }
        }

        var menu = new ContextMenu();
        void Item(string text, Action action) { var item = new MenuItem { Header = text }; item.Click += (_, _) => action(); menu.Items.Add(item); }
        void AsyncItem(string text, Func<Task> action) => AddAsyncMenuItem(menu, text, action);

        if (isPinnedSection)
        {
            AsyncItem("取消固定", () => _setPinned(entry.Id, false));
            menu.Items.Add(new Separator());
            Item("编辑入口…", () => _edit(entry));
            Item("设置快捷键…", () => _shortcut(entry));
            if (!entry.IsShellApp) Item("打开所在位置", () => _revealLocation(entry.Path));
            menu.Items.Add(new Separator());
            AsyncItem("移除入口", () => _remove(entry.Id));
        }
        else
        {
            Item("打开", () => _launch(entry));
            AsyncItem("固定到顶部", () => _setPinned(entry.Id, true));
            Item("编辑入口…", () => _edit(entry));
            Item("设置快捷键…", () => _shortcut(entry));
            if (!entry.IsShellApp) Item("打开所在位置", () => _revealLocation(entry.Path));
            menu.Items.Add(new Separator());
            AsyncItem("隐藏或移除", () => _hideOrRemoveEntry(entry));
        }
        menu.Opened += (_, _) => _menu(true);
        menu.Closed += (_, _) => _menu(false);
        button.ContextMenu = menu;

        string cacheKey = !string.IsNullOrWhiteSpace(entry.Path) ? "path:" + entry.Path : "app:" + entry.AppId;
        RegisterTileIcon(button, image, fallback, cacheKey, entry.IsShellApp ? null : entry.Path, string.IsNullOrWhiteSpace(entry.AppId) ? null : entry.AppId);
        return button;
    }

    private Button CreateDiscoveredTile(DiscoveredApp app, bool allowReorder)
    {
        string tooltip = app.Path != null ? app.Name + "\n" + app.Path : app.Name;
        var (button, image, fallback, iconPlate) = CreateTileShell(app.Name, tooltip, app.Id);
        button.Click += (_, _) => { if (!_suppressClick) _launchDiscovered(app); };

        if (allowReorder)
        {
            string orderKey = ApplicationCatalog.AppOrderKey(app);
            AttachSameSectionDrag(button, iconPlate, CommonDragFormat, orderKey,
                async draggedKey => await _moveCommon(draggedKey, orderKey, _currentCommonKeys));
        }

        var menu = new ContextMenu();
        void Item(string text, Action action) { var item = new MenuItem { Header = text }; item.Click += (_, _) => action(); menu.Items.Add(item); }
        void AsyncItem(string text, Func<Task> action) => AddAsyncMenuItem(menu, text, action);
        Item("打开", () => _launchDiscovered(app));
        AsyncItem("固定到顶部", () => _pinDiscovered(app));
        if (!string.IsNullOrWhiteSpace(app.Path)) Item("打开所在位置", () => _revealLocation(app.Path));
        menu.Items.Add(new Separator());
        AsyncItem("隐藏此应用", () => _hideDiscovered(app.Id));
        menu.Opened += (_, _) => _menu(true);
        menu.Closed += (_, _) => _menu(false);
        button.ContextMenu = menu;

        string cacheKey = !string.IsNullOrWhiteSpace(app.Path) ? "path:" + app.Path : "app:" + app.Id;
        RegisterTileIcon(button, image, fallback, cacheKey, app.Path, app.Id);
        return button;
    }

    private void AddAsyncMenuItem(ContextMenu menu, string text, Func<Task> action)
    {
        var item = new MenuItem { Header = text };
        item.Click += async (_, _) =>
        {
            if (_disposed) return;
            try { await action(); }
            catch (Exception ex) { DiagnosticLog.Error("applications-menu-action", ex); }
        };
        menu.Items.Add(item);
    }

    private void AttachSameSectionDrag(Button button, Border iconPlate, string format, string dragKey, Func<string, Task> onDropKey)
    {
        button.AllowDrop = true;
        button.PreviewMouseLeftButtonDown += (_, e) => { _pressed = dragKey; _start = e.GetPosition(this); _suppressClick = false; };
        button.PreviewMouseMove += (_, e) =>
        {
            var point = e.GetPosition(this);
            if (e.LeftButton != MouseButtonState.Pressed || !string.Equals(_pressed, dragKey, StringComparison.OrdinalIgnoreCase) ||
                Math.Abs(point.X - _start.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(point.Y - _start.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;
            _pressed = null;
            _suppressClick = true;
            try { DragDrop.DoDragDrop(button, new DataObject(format, dragKey), DragDropEffects.Move); }
            finally { _suppressClick = false; }
        };

        void SetHighlight(bool active)
        {
            iconPlate.BorderThickness = active ? new Thickness(1.5) : new Thickness(1);
            iconPlate.SetResourceReference(Border.BorderBrushProperty, active ? "Accent" : "PaneOutline");
        }

        button.DragOver += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            bool match = e.Data.GetData(format) is string dragged && !string.Equals(dragged, dragKey, StringComparison.OrdinalIgnoreCase);
            e.Effects = match ? DragDropEffects.Move : DragDropEffects.None;
            SetHighlight(match);
            e.Handled = true;
        };
        button.DragLeave += (_, _) => SetHighlight(false);
        button.Drop += async (_, e) =>
        {
            SetHighlight(false);
            if (e.Data.GetData(format) is not string dragged) return;
            e.Handled = true;
            if (!string.Equals(dragged, dragKey, StringComparison.OrdinalIgnoreCase))
                await onDropKey(dragged);
        };
    }

    private (Button Button, Image Image, TextBlock Fallback, Border IconPlate) CreateTileShell(string name, string tooltip, string tag)
    {
        var image = new Image { Width = 34, Height = 34 };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        var fallback = new TextBlock
        {
            Text = "\uE7C3",
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 24,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        fallback.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        var iconPlate = new Border
        {
            Width = 46,
            Height = 46,
            CornerRadius = new CornerRadius(12),
            Margin = new Thickness(0, 0, 0, 6),
            BorderThickness = new Thickness(1)
        };
        iconPlate.SetResourceReference(Border.BackgroundProperty, "PaneCard");
        iconPlate.SetResourceReference(Border.BorderBrushProperty, "PaneOutline");
        var icon = new Grid();
        icon.Children.Add(fallback);
        icon.Children.Add(image);
        iconPlate.Child = icon;

        var content = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        content.Children.Add(iconPlate);
        var label = new TextBlock
        {
            Text = name,
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center
        };
        content.Children.Add(label);

        var button = new Button
        {
            Content = content,
            Height = 84,
            Margin = new Thickness(2),
            Padding = new Thickness(5, 6, 5, 5),
            ToolTip = tooltip,
            Tag = tag
        };
        button.SetResourceReference(StyleProperty, "QuietButton");
        button.SetResourceReference(ForegroundProperty, "Ink");
        System.Windows.Automation.AutomationProperties.SetName(button, name);
        return (button, image, fallback, iconPlate);
    }

    private void RegisterTileIcon(Button tile, Image image, TextBlock fallback, string cacheKey, string? path, string? appId)
    {
        if (_icons.TryGetValue(cacheKey, out var cached))
        {
            image.Source = cached;
            fallback.Visibility = Visibility.Collapsed;
            return;
        }
        _iconBindings.Add(new TileIconBinding(tile, image, fallback, cacheKey, path, appId));
    }

    private void SizeTiles()
    {
        double width = Math.Max(1, _scroll.ViewportWidth > 0 ? _scroll.ViewportWidth : ActualWidth);
        int columns = Math.Max(1, (int)(width / 78));
        double cell = Math.Max(50, Math.Floor(width / columns) - 4);
        foreach (var panel in _tilePanels)
            foreach (var button in panel.Children.OfType<Button>())
                button.Width = cell;
    }

    private void ResetIconQueue()
    {
        _renderIconsCts?.Cancel();
        _renderIconsCts?.Dispose();
        _renderIconsCts = new CancellationTokenSource();
        _iconBindings.Clear();
    }

    private void LoadVisibleIcons()
    {
        if (_disposed || !IsVisible || _iconBindings.Count == 0) return;
        var token = _renderIconsCts?.Token ?? CancellationToken.None;
        double viewport = _scroll.ViewportHeight;
        double top = Math.Max(0, _scroll.VerticalOffset - Math.Max(160, viewport * 0.5));
        double bottom = _scroll.VerticalOffset + (viewport > 0 ? viewport * 1.8 : 600);
        int fallbackBudget = 24;

        foreach (var binding in _iconBindings)
        {
            if (binding.Requested) continue;
            if (_icons.TryGetValue(binding.CacheKey, out var cached))
            {
                binding.Requested = true;
                binding.Target.Source = cached;
                binding.Fallback.Visibility = Visibility.Collapsed;
                continue;
            }

            bool inView;
            if (viewport > 0 && binding.Tile.IsLoaded)
            {
                try
                {
                    double y = binding.Tile.TransformToAncestor(_content).Transform(new Point(0, 0)).Y;
                    inView = y + binding.Tile.ActualHeight >= top && y <= bottom;
                }
                catch (InvalidOperationException) { inView = fallbackBudget-- > 0; }
            }
            else
            {
                inView = fallbackBudget-- > 0;
            }

            if (!inView) continue;
            binding.Requested = true;
            _ = LoadIconForBindingAsync(binding, token);
        }
    }

    private async Task LoadIconForBindingAsync(TileIconBinding binding, CancellationToken token)
    {
        try
        {
            var source = await ApplicationIconLoader.LoadAsync(binding.Path, binding.AppId, token);
            if (source == null || _disposed || token.IsCancellationRequested) return;
            CacheIcon(binding.CacheKey, source);
            binding.Target.Source = source;
            binding.Fallback.Visibility = Visibility.Collapsed;
        }
        catch (Exception)
        {
            // An unavailable shell icon keeps the fallback; launch still reports target failures.
        }
    }

    private void CacheIcon(string key, ImageSource source)
    {
        if (_icons.ContainsKey(key)) return;
        while (_icons.Count >= MaxCachedIcons && _iconOrder.Count > 0)
            _icons.Remove(_iconOrder.Dequeue());
        _icons[key] = source;
        _iconOrder.Enqueue(key);
    }

    public void Dispose()
    {
        _disposed = true;
        _searchDebounce.Stop();
        _renderIconsCts?.Cancel();
        _renderIconsCts?.Dispose();
        _renderIconsCts = null;
        _iconBindings.Clear();
        _icons.Clear();
        _iconOrder.Clear();
    }
}
