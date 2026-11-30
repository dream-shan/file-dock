using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace FileDockDemo;

public partial class MainWindow
{
    internal string? CurrentFolderPath { get; private set; }
    private readonly Stack<string> _folderBack = new();
    private string? _folderRoot;
    private List<EntryView> _folderEntries = new();
    private CancellationTokenSource? _folderCancellation;
    private int _folderRequestVersion, _openRequestVersion;
    private bool _folderLoading, _folderFailed, _updatingNavigation;
    private string _homeSearch = "";

    private void InitializeFolderBrowser()
    {
        SizeChanged += (_, _) => BreadcrumbScroll.Visibility = ActualHeight < 560 ? Visibility.Collapsed : Visibility.Visible;
        FolderBackButton.Click += async (_, _) => await GoBackAsync();
        FolderUpButton.Click += async (_, _) => await GoUpAsync();
        FolderHomeButton.Click += (_, _) => GoHome();
        FolderRefreshButton.Click += async (_, _) =>
        {
            if (CurrentFolderPath != null) await NavigateToFolderAsync(CurrentFolderPath, false, true);
        };
        FolderFilterComboBox.SelectionChanged += (_, _) => { _keepFolderResultsDuringRefresh = false; ApplyFolderFilters(); };
        FolderList.ContextMenu = new ContextMenu();
        FolderList.ContextMenuOpening += Items_ContextMenuOpening;
    }

    internal async Task NavigateToFolderAsync(string path, bool addHistory = true, bool preserveSearch = false)
    {
        string fullPath;
        try { fullPath = Path.GetFullPath(path); }
        catch (Exception ex) { SetStatus("无法浏览此路径：" + ex.Message, true); return; }
        SelectPage("Files");
        bool sameFolder = CurrentFolderPath != null && FileService.NormalizeKey(CurrentFolderPath) == FileService.NormalizeKey(fullPath);
        // 同一目录刷新（F5 / 刷新按钮）保留现有 watcher，避免重建造成事件空档；
        // 仅切换目录时才彻底停用监视。
        if (sameFolder) StopLiveRefresh(); else StopFolderWatcher();
        ClearFileSelection();
        ++_openRequestVersion;
        CancelFolderLoad();
        int request = _folderRequestVersion;
        var cancellation = _folderCancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        if (CurrentFolderPath == null) _homeSearch = SearchBox.Text;
        if (CurrentFolderPath == null || !IsInBrowserRoot(fullPath))
        {
            _folderRoot = fullPath;
            _folderBack.Clear();
        }
        else if (addHistory && FileService.NormalizeKey(CurrentFolderPath) != FileService.NormalizeKey(fullPath)) _folderBack.Push(CurrentFolderPath);
        CurrentFolderPath = fullPath;
        UpdatePerformanceActivity();
        _folderLoading = true;
        _folderFailed = false;
        _folderEntries.Clear();
        UpdatePageLayout();
        UpdateFolderSearchHint();
        FolderTitle.Text = FileName(fullPath);
        FolderPathText.Text = fullPath;
        FolderUpButton.IsEnabled = CanGoUp;
        FolderUpButton.Visibility = CanGoUp ? Visibility.Visible : Visibility.Collapsed;
        FolderRefreshButton.IsEnabled = false;
        BuildBreadcrumbs(fullPath);
        // 清空搜索框与筛选下拉会各自触发一次筛选，导航过程中统一抑制，只在前后各应用一次。
        _updatingNavigation = true;
        try { if (!preserveSearch) { SearchBox.Clear(); FolderFilterComboBox.SelectedIndex = 0; } }
        finally { _updatingNavigation = false; }
        UpdateFolderWatcher();
        ApplyFolderFilters();
        SetStatus("正在读取文件夹内容…");
        try
        {
            var items = await FolderBrowserService.LoadAsync(fullPath, token);
            if (token.IsCancellationRequested || request != _folderRequestVersion || _quitting) return;
            foreach (var item in items)
            {
                var view = MakeView(item.Path, item.Name, "", false, item.IsDirectory ? "›" : "", item.IsDirectory);
                view.Subtitle = item.IsDirectory ? "文件夹 · 点击进入" : FormatSize(item.Length);
                if (!item.IsDirectory && item.LastModified.HasValue) view.Subtitle += "  ·  " + item.LastModified.Value.ToString("yyyy-MM-dd HH:mm");
                _folderEntries.Add(view);
            }
            _folderLoading = false;
            ApplyFolderFilters();
            SetStatus($"{items.Count} 个项目 · 单击文件夹进入，单击文件打开");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested || request != _folderRequestVersion) return;
            _folderLoading = false;
            _folderFailed = true;
            _folderEntries.Clear();
            ApplyFolderFilters();
            FolderEmptyText.Text = ex is UnauthorizedAccessException
                ? "没有权限读取此文件夹。\n可以返回，或选择其他文件夹。"
                : "无法读取此文件夹。\n请检查路径或连接后点击刷新。";
            SetStatus("读取失败：" + ex.Message, true);
        }
        finally
        {
            if (request == _folderRequestVersion) FolderRefreshButton.IsEnabled = true;
        }
    }

    private void ApplyFolderFilters()
    {
        if (_updatingNavigation) return;
        if (CurrentFolderPath == null || FolderList == null) return;
        string query = SearchBox.Text.Trim();
        string filter = (FolderFilterComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "全部";
        if (query.Length > 0 && !_folderLoading && !_folderFailed)
        {
            // A complete, non-truncated All-kind result set can be filtered in place
            // synchronously. Otherwise push the selected type chip down into the scan so
            // pre-selected or truncated filters never exhaust the 1000-row budget on
            // unrelated file kinds.
            bool hasCompleteAll = _recursiveSearchRoot == CurrentFolderPath &&
                                  _recursiveSearchQuery == query &&
                                  _recursiveSearchKind == FolderSearchKind.All &&
                                  !_recursiveSearchPending &&
                                  !_recursiveSearchTruncated;
            StartRecursiveFolderSearch(query, hasCompleteAll ? null : filter);
            ShowRecursiveFolderSearch(filter);
            return;
        }
        bool wasRecursiveSearch = _recursiveSearchRoot != null;
        CancelRecursiveFolderSearch();
        var visible = _folderEntries.Where(e => (query.Length == 0 || e.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)) && (filter == "全部" || e.Kind == filter)).ToList();
        FolderList.ItemsSource = visible;
        ReconcileFileSelection();
        FolderCountText.Text = _folderLoading ? "正在读取…" : _folderFailed ? "读取失败" : query.Length > 0 || filter != "全部" ? $"{visible.Count} / {_folderEntries.Count} 个项目" : $"{visible.Count} 个项目";
        FolderEmptyText.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_folderFailed) return;
        FolderEmptyText.Text = _folderLoading ? "正在读取文件夹内容…" : _folderEntries.Count == 0 ? "这个文件夹是空的" : "没有匹配的项目\n试试其他关键词，或切换到“全部”";
        if (wasRecursiveSearch && !_folderLoading) SetStatus($"当前层显示 {visible.Count} 个项目");
    }

    internal async Task GoBackAsync()
    {
        if (_folderBack.TryPop(out string? previous)) await NavigateToFolderAsync(previous, false);
        else GoHome();
    }

    internal async Task GoUpAsync()
    {
        if (CanGoUp && ParentPath(CurrentFolderPath!) is string parent && IsInBrowserRoot(parent))
            await NavigateToFolderAsync(parent);
    }

    internal void GoHome()
    {
        SelectPage("Files");
        if (CurrentFolderPath == null) return;
        StopFolderWatcher();
        ClearFileSelection();
        ++_openRequestVersion;
        CancelFolderLoad();
        CurrentFolderPath = null;
        _folderRoot = null;
        UpdatePerformanceActivity();
        _folderBack.Clear();
        _folderEntries.Clear();
        FolderList.ItemsSource = null;
        UpdatePageLayout();
        SearchPlaceholder.Text = "搜索常用文件或路径";
        SearchBox.ToolTip = null;
        SearchBox.Text = _homeSearch;
        ApplyFilters();
        SetStatus("文件夹内浏览 · 文件单击打开");
    }

    private void CancelFolderLoad()
    {
        CancelRecursiveFolderSearch();
        ++_folderRequestVersion;
        _folderCancellation?.Cancel();
        _folderCancellation?.Dispose();
        _folderCancellation = null;
    }

    private static string? ParentPath(string path) => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path));
    private bool CanGoUp => CurrentFolderPath != null && _folderRoot != null &&
        FileService.NormalizeKey(CurrentFolderPath) != FileService.NormalizeKey(_folderRoot);

    private bool IsInBrowserRoot(string path)
    {
        if (_folderRoot == null) return false;
        string relative = Path.GetRelativePath(_folderRoot, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private void BuildBreadcrumbs(string path)
    {
        Breadcrumbs.Children.Clear();
        var ancestors = new Stack<string>();
        for (string? item = path; item != null && IsInBrowserRoot(item); item = ParentPath(item))
            ancestors.Push(item);
        var home = new Button { Content = "我的常用", Style = (Style)FindResource("QuietButton"),
            FontSize = 11, Padding = new Thickness(6, 2, 6, 2) };
        home.SetResourceReference(Control.ForegroundProperty, "Accent");
        home.Click += (_, _) => GoHome();
        Breadcrumbs.Children.Add(home);
        var homeSeparator = new TextBlock { Text = "›", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 2, 0) };
        homeSeparator.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        Breadcrumbs.Children.Add(homeSeparator);
        while (ancestors.TryPop(out string? item))
        {
            string target = item;
            bool isCurrent = FileService.NormalizeKey(item) == FileService.NormalizeKey(path);
            var button = new Button
            {
                Content = FileName(item), ToolTip = item, Style = (Style)FindResource("QuietButton"),
                FontSize = 11, FontWeight = isCurrent ? FontWeights.SemiBold : FontWeights.Normal,
                Padding = new Thickness(6, 2, 6, 2),
                IsEnabled = !isCurrent
            };
            button.Click += async (_, _) => await NavigateToFolderAsync(target);
            Breadcrumbs.Children.Add(button);
            if (ancestors.Count > 0) { var separator = new TextBlock { Text = "›", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 2, 0) }; separator.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); Breadcrumbs.Children.Add(separator); }
        }
        Dispatcher.BeginInvoke(() => BreadcrumbScroll.ScrollToRightEnd(), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private static string FormatSize(long? bytes) => bytes switch
    {
        null => "文件",
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024d:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024d * 1024):0.#} MB",
        _ => $"{bytes / (1024d * 1024 * 1024):0.#} GB"
    };

    private bool HandleBrowserKey(KeyEventArgs e)
    {
        if (CurrentFolderPath == null) return false;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if ((Keyboard.Modifiers == ModifierKeys.Alt && key == Key.Left) || (key == Key.Back && Keyboard.Modifiers == ModifierKeys.None && Keyboard.FocusedElement is not TextBox))
        { _ = GoBackAsync(); e.Handled = true; return true; }
        if (Keyboard.Modifiers == ModifierKeys.Alt && key == Key.Up) { _ = GoUpAsync(); e.Handled = true; return true; }
        if (key == Key.F5) { _ = NavigateToFolderAsync(CurrentFolderPath, false, true); e.Handled = true; return true; }
        if (key == Key.Enter)
        {
            if (Keyboard.FocusedElement is System.Windows.Controls.Primitives.ButtonBase || FolderFilterComboBox.IsKeyboardFocusWithin) return true;
            var entry = FolderList.SelectedItem as EntryView ?? FolderList.Items.Cast<EntryView>().FirstOrDefault();
            if (entry != null) OpenEntry(entry);
            e.Handled = true; return true;
        }
        if (key == Key.Down && SearchBox.IsKeyboardFocused)
        {
            if (FolderList.Items.Count > 0) { FolderList.SelectedIndex = 0; FolderList.Focus(); }
            e.Handled = true; return true;
        }
        return false;
    }
}
