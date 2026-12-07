using System;
using System.Collections.Generic;
using System.Collections.Specialized;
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

// Folder Stack Popover: breadcrumbs, recursive search, 4-column thumbnail grid or compact list,
// Ctrl+click multi-select action bar, Space preview, and drag-out to external apps.
internal sealed class FileStackPopoverView : IDockPopoverContent
{
    private readonly DockShellController _shell;
    private readonly IReadOnlyList<(string Name, string Path)>? _folderTabs;
    private string _rootPath;
    private string _rootName;
    private readonly StackPanel _root = new();
    private readonly StackPanel _tabsPanel = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _breadcrumbPanel = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _searchBox = new();
    private readonly TextBlock _searchPlaceholder = new();
    private readonly ContentPresenter _itemsHost = new();
    private readonly Border _footerBar = new();

    private string _currentPath;
    private bool _gridView = true;
    private bool _dark;
    private List<FolderItem> _items = [];
    private readonly HashSet<string> _selectedPaths = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _thumbCts;
    private Point _dragStart;
    private string? _dragCandidatePath;
    private bool _dragging;

    public double PreferredWidth => 448;
    public UIElement View => _root;
    internal int FolderTabCount => _folderTabs?.Count ?? 1;

    internal FileStackPopoverView(DockShellController shell, string rootPath, string rootName, IReadOnlyList<(string Name, string Path)>? folderTabs = null)
    {
        _shell = shell;
        _folderTabs = folderTabs is { Count: > 1 } ? folderTabs : null;
        _rootPath = Path.GetFullPath(rootPath);
        _rootName = string.IsNullOrWhiteSpace(rootName) ? Path.GetFileName(_rootPath.TrimEnd('\\')) : rootName;
        _currentPath = _rootPath;
        _dark = shell.Owner.IsDarkTheme;
    }

    public void ApplyTheme(bool dark)
    {
        _dark = dark;
        BuildChrome();
        RenderItems();
    }

    public bool TryNavigateBack()
    {
        if (!string.IsNullOrEmpty(_searchBox.Text))
        {
            _searchBox.Text = "";
            return true;
        }
        if (!string.Equals(_currentPath, _rootPath, StringComparison.OrdinalIgnoreCase))
        {
            string? parent = Path.GetDirectoryName(_currentPath.TrimEnd('\\'));
            if (!string.IsNullOrEmpty(parent) && parent.StartsWith(_rootPath, StringComparison.OrdinalIgnoreCase))
            {
                _currentPath = parent;
                _selectedPaths.Clear();
                _ = LoadCurrentAsync();
                return true;
            }
        }
        return false;
    }

    public void OnShown()
    {
        BuildChrome();
        _ = LoadCurrentAsync();
    }

    public void OnHidden()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        CancelThumbLoads();
    }

    private void CancelThumbLoads()
    {
        _thumbCts?.Cancel();
        _thumbCts?.Dispose();
        _thumbCts = null;
    }

    public void Dispose() => OnHidden();

    private static void DetachFromParent(FrameworkElement el)
    {
        if (el.Parent is Panel p) p.Children.Remove(el);
        else if (el.Parent is ContentControl cc) cc.Content = null;
        else if (el.Parent is Decorator d) d.Child = null;
    }

    private void BuildChrome()
    {
        DetachFromParent(_tabsPanel);
        DetachFromParent(_breadcrumbPanel);
        DetachFromParent(_searchBox);
        DetachFromParent(_searchPlaceholder);
        DetachFromParent(_itemsHost);
        DetachFromParent(_footerBar);
        _root.Children.Clear();

        // Optional multi-folder tab bar when opened from merged "我的文件" Dock icon
        if (_folderTabs is { Count: > 1 })
        {
            RenderFolderTabs();
            var tabScroll = new ScrollViewer
            {
                Content = _tabsPanel,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Margin = new Thickness(0, 0, 0, 8)
            };
            _root.Children.Add(tabScroll);
        }

        // Top bar: breadcrumbs + Grid/List toggle + Open in Explorer
        var header = new DockPanel { Margin = new Thickness(2, 0, 2, 10) };
        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal };
        var gridBtn = DockThemeHelper.MakeFlatButton(
            new TextBlock { Text = "\uF0E2", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13, Foreground = _gridView ? DockThemeHelper.Accent(_dark) : DockThemeHelper.Muted(_dark) },
            () => { _gridView = true; BuildChrome(); RenderItems(); }, _dark, 8, new Thickness(6, 4, 6, 4));
        gridBtn.ToolTip = "网格视图";
        var listBtn = DockThemeHelper.MakeFlatButton(
            new TextBlock { Text = "\uE8FD", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13, Foreground = !_gridView ? DockThemeHelper.Accent(_dark) : DockThemeHelper.Muted(_dark) },
            () => { _gridView = false; BuildChrome(); RenderItems(); }, _dark, 8, new Thickness(6, 4, 6, 4));
        listBtn.ToolTip = "列表视图";
        var openDirBtn = DockThemeHelper.MakeFlatButton(
            new TextBlock { Text = "\uE8A7", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13, Foreground = DockThemeHelper.Muted(_dark) },
            () => { try { FileService.Open(_currentPath); _shell.CloseActivePopover(); } catch { } }, _dark, 8, new Thickness(6, 4, 6, 4));
        openDirBtn.ToolTip = "在资源管理器中打开";

        rightBtns.Children.Add(gridBtn);
        rightBtns.Children.Add(listBtn);
        rightBtns.Children.Add(openDirBtn);
        DockPanel.SetDock(rightBtns, System.Windows.Controls.Dock.Right);
        header.Children.Add(rightBtns);

        header.Children.Add(new ScrollViewer
        {
            Content = _breadcrumbPanel,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        });
        _root.Children.Add(header);
        RenderBreadcrumbs();

        // Search bar
        var searchGrid = new Grid();
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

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

        _searchPlaceholder.Text = $"在「{Path.GetFileName(_currentPath.TrimEnd('\\'))}」及子文件夹中递归搜索";
        _searchPlaceholder.FontSize = 12;
        _searchPlaceholder.Foreground = DockThemeHelper.Muted(_dark);
        _searchPlaceholder.IsHitTestVisible = false;
        _searchPlaceholder.VerticalAlignment = VerticalAlignment.Center;
        _searchPlaceholder.Visibility = string.IsNullOrEmpty(_searchBox.Text) ? Visibility.Visible : Visibility.Collapsed;

        var inputOverlay = new Grid();
        inputOverlay.Children.Add(_searchBox);
        inputOverlay.Children.Add(_searchPlaceholder);
        Grid.SetColumn(inputOverlay, 1);
        searchGrid.Children.Add(inputOverlay);

        var hintCap = new Border
        {
            Background = DockThemeHelper.TileBg(_dark),
            BorderBrush = DockThemeHelper.GlassBorder(_dark),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(5, 1, 5, 1),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = "Ctrl F", FontSize = 10, Foreground = DockThemeHelper.Muted(_dark) }
        };
        Grid.SetColumn(hintCap, 2);
        searchGrid.Children.Add(hintCap);

        var searchBorder = DockThemeHelper.MakeSectionCard(searchGrid, _dark, 11, new Thickness(10, 6, 8, 6));
        searchBorder.Margin = new Thickness(0, 0, 0, 10);
        _root.Children.Add(searchBorder);

        // Scrollable content area
        var scroll = new ScrollViewer
        {
            Content = _itemsHost,
            MaxHeight = 320,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        scroll.PreviewKeyDown += OnListKeyDown;
        _root.Children.Add(scroll);

        _footerBar.Margin = new Thickness(0, 10, 0, 0);
        _root.Children.Add(_footerBar);
        RenderFooter();
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        _searchPlaceholder.Visibility = string.IsNullOrEmpty(_searchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        _ = LoadCurrentAsync();
    }

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            _searchBox.Focus();
            _searchBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && _selectedPaths.Count > 0)
        {
            CopySelectedFiles();
            e.Handled = true;
        }
        else if (e.Key == Key.Space && _selectedPaths.Count == 1)
        {
            string p = _selectedPaths.First();
            if (File.Exists(p)) _shell.Owner.OpenFilePreviewDirect(p, _items.Where(i => !i.IsDirectory).Select(i => i.Path).ToArray());
            e.Handled = true;
        }
    }

    private void RenderFolderTabs()
    {
        _tabsPanel.Children.Clear();
        if (_folderTabs == null) return;
        foreach (var tab in _folderTabs)
        {
            string fullPath = Path.GetFullPath(tab.Path);
            string label = string.IsNullOrWhiteSpace(tab.Name) ? Path.GetFileName(fullPath.TrimEnd('\\')) : tab.Name;
            bool active = string.Equals(_rootPath, fullPath, StringComparison.OrdinalIgnoreCase);
            var pill = new Border
            {
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 5, 0),
                Cursor = Cursors.Hand,
                Background = active ? DockThemeHelper.TileActive(_dark) : DockThemeHelper.TileBg(_dark),
                BorderThickness = new Thickness(1),
                BorderBrush = active ? DockThemeHelper.Accent(_dark) : DockThemeHelper.GlassBorder(_dark),
                Child = new TextBlock
                {
                    Text = label,
                    FontSize = 11.5,
                    FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = active ? Brushes.White : DockThemeHelper.Ink(_dark)
                }
            };
            pill.MouseEnter += (_, _) => { if (!active) pill.Background = DockThemeHelper.TileHover(_dark); };
            pill.MouseLeave += (_, _) => { if (!active) pill.Background = DockThemeHelper.TileBg(_dark); };
            pill.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                if (!string.Equals(_rootPath, fullPath, StringComparison.OrdinalIgnoreCase))
                {
                    _rootPath = fullPath;
                    _rootName = label;
                    _currentPath = fullPath;
                    _selectedPaths.Clear();
                    _searchBox.Text = "";
                    RenderFolderTabs();
                    _ = LoadCurrentAsync();
                }
            };
            _tabsPanel.Children.Add(pill);
        }
    }

    private void RenderBreadcrumbs()
    {
        _breadcrumbPanel.Children.Clear();
        var segments = new List<(string Label, string FullPath)> { (_rootName, _rootPath) };
        if (!string.Equals(_currentPath, _rootPath, StringComparison.OrdinalIgnoreCase) &&
            _currentPath.StartsWith(_rootPath, StringComparison.OrdinalIgnoreCase))
        {
            string rel = _currentPath[_rootPath.Length..].TrimStart('\\', '/');
            string acc = _rootPath;
            foreach (var part in rel.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
            {
                acc = Path.Combine(acc, part);
                segments.Add((part, acc));
            }
        }

        for (int i = 0; i < segments.Count; i++)
        {
            if (i > 0)
                _breadcrumbPanel.Children.Add(new TextBlock { Text = " › ", Foreground = DockThemeHelper.Muted(_dark), FontSize = 13, VerticalAlignment = VerticalAlignment.Center });

            var seg = segments[i];
            bool isLast = i == segments.Count - 1;
            var btn = DockThemeHelper.MakeFlatButton(
                new TextBlock
                {
                    Text = seg.Label,
                    FontSize = isLast ? 14.5 : 12.5,
                    FontWeight = isLast ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = isLast ? DockThemeHelper.Ink(_dark) : DockThemeHelper.Muted(_dark)
                },
                () =>
                {
                    if (!string.Equals(_currentPath, seg.FullPath, StringComparison.OrdinalIgnoreCase))
                    {
                        _currentPath = seg.FullPath;
                        _searchBox.Text = "";
                        _selectedPaths.Clear();
                        _ = LoadCurrentAsync();
                    }
                }, _dark, 7, new Thickness(4, 2, 4, 2));
            _breadcrumbPanel.Children.Add(btn);
        }
    }

    private async Task LoadCurrentAsync()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = _loadCts = new CancellationTokenSource();
        RenderBreadcrumbs();
        string query = _searchBox.Text.Trim();
        _searchPlaceholder.Text = $"在「{Path.GetFileName(_currentPath.TrimEnd('\\'))}」及子文件夹中递归搜索";

        try
        {
            if (query.Length > 0)
            {
                await Task.Delay(120, cts.Token);
                var result = await FolderSearchService.SearchAsync(_currentPath, query, cts.Token);
                if (cts.IsCancellationRequested) return;
                _items = result.Items.ToList();
            }
            else
            {
                var loaded = await FolderBrowserService.LoadAsync(_currentPath, cts.Token);
                if (cts.IsCancellationRequested) return;
                _items = loaded.ToList();
            }
            RenderItems();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _itemsHost.Content = new TextBlock
            {
                Text = "无法读取文件夹：" + ex.Message,
                Foreground = DockThemeHelper.Muted(_dark),
                FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 20, 8, 20),
                HorizontalAlignment = HorizontalAlignment.Center
            };
        }
    }

    private void RenderItems()
    {
        CancelThumbLoads();
        _thumbCts = new CancellationTokenSource();
        if (_items.Count == 0)
        {
            _itemsHost.Content = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(_searchBox.Text) ? "此文件夹为空" : "没有匹配的文件或文件夹",
                Foreground = DockThemeHelper.Muted(_dark),
                FontSize = 12, Margin = new Thickness(0, 26, 0, 26),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            RenderFooter();
            return;
        }

        if (_gridView)
        {
            var grid = new UniformGrid { Columns = 4 };
            foreach (var item in _items.Take(80))
                grid.Children.Add(BuildGridTile(item));
            _itemsHost.Content = grid;
        }
        else
        {
            var stack = new StackPanel();
            foreach (var item in _items.Take(120))
                stack.Children.Add(BuildListRow(item));
            _itemsHost.Content = stack;
        }
        RenderFooter();
    }

    private Border BuildGridTile(FolderItem item)
    {
        bool selected = _selectedPaths.Contains(item.Path);
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        stack.Children.Add(BuildThumbElement(item, 48));
        stack.Children.Add(new TextBlock
        {
            Text = item.Name,
            FontSize = 11.5,
            Foreground = DockThemeHelper.Ink(_dark),
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = 32,
            Margin = new Thickness(0, 6, 0, 0)
        });

        var border = new Border
        {
            Margin = new Thickness(3),
            Padding = new Thickness(4, 8, 4, 6),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1.5),
            Background = selected ? DockThemeHelper.FreezeBrush(Color.FromArgb(52, 59, 130, 246)) : Brushes.Transparent,
            BorderBrush = selected ? DockThemeHelper.Accent(_dark) : Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = item.Name,
            Child = stack
        };
        WireItemInteractions(border, item, selected);
        return border;
    }

    private Border BuildListRow(FolderItem item)
    {
        bool selected = _selectedPaths.Contains(item.Path);
        var dp = new DockPanel();
        var thumb = BuildThumbElement(item, 28);
        thumb.Margin = new Thickness(0, 0, 10, 0);
        DockPanel.SetDock(thumb, System.Windows.Controls.Dock.Left);
        dp.Children.Add(thumb);

        if (item.IsDirectory)
        {
            var chev = new TextBlock { Text = "›", FontSize = 16, Foreground = DockThemeHelper.Muted(_dark), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 2, 0) };
            DockPanel.SetDock(chev, System.Windows.Controls.Dock.Right);
            dp.Children.Add(chev);
        }

        var textCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        textCol.Children.Add(new TextBlock { Text = item.Name, FontSize = 12.5, FontWeight = FontWeights.Medium, Foreground = DockThemeHelper.Ink(_dark), TextTrimming = TextTrimming.CharacterEllipsis });
        string meta = item.IsDirectory ? "文件夹" : $"{(item.Length.HasValue ? RecycleBinInfo.FormatBytes(item.Length.Value) : "")}{(item.LastModified.HasValue ? $" · {item.LastModified.Value:MM-dd HH:mm}" : "")}";
        textCol.Children.Add(new TextBlock { Text = meta, FontSize = 10.5, Foreground = DockThemeHelper.Muted(_dark) });
        dp.Children.Add(textCol);

        var border = new Border
        {
            Margin = new Thickness(0, 1.5, 0, 1.5),
            Padding = new Thickness(8, 5, 8, 5),
            CornerRadius = new CornerRadius(11),
            BorderThickness = new Thickness(1.2),
            Background = selected ? DockThemeHelper.FreezeBrush(Color.FromArgb(52, 59, 130, 246)) : Brushes.Transparent,
            BorderBrush = selected ? DockThemeHelper.Accent(_dark) : Brushes.Transparent,
            Cursor = Cursors.Hand,
            Child = dp
        };
        WireItemInteractions(border, item, selected);
        return border;
    }

    private FrameworkElement BuildThumbElement(FolderItem item, double size)
    {
        if (item.IsDirectory)
        {
            return new Border
            {
                Width = size, Height = size * 0.86,
                CornerRadius = new CornerRadius(size * 0.22),
                Background = DockThemeHelper.FreezeBrush(Color.FromArgb(58, 245, 158, 11)),
                BorderBrush = DockThemeHelper.FreezeBrush(Color.FromArgb(120, 245, 158, 11)),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = "\uE8B7", FontFamily = new FontFamily("Segoe MDL2 Assets"),
                    FontSize = size * 0.5, Foreground = DockThemeHelper.FreezeBrush("#F59E0B"),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
            };
        }

        string ext = Path.GetExtension(item.Path).ToLowerInvariant();
        if (ImageFormats.IsBitmap(item.Path))
        {
            var img = new Image { Stretch = Stretch.UniformToFill };
            var frame = new Border
            {
                Width = size, Height = size * 0.84,
                CornerRadius = new CornerRadius(size * 0.18),
                Background = DockThemeHelper.TileBg(_dark),
                ClipToBounds = true,
                Child = img
            };
            _ = LoadImageThumbAsync(item.Path, img, _thumbCts?.Token ?? CancellationToken.None);
            return frame;
        }

        var (badgeHex, tag) = ext switch
        {
            ".doc" or ".docx" or ".rtf" => ("#2563EB", "DOC"),
            ".xls" or ".xlsx" or ".csv" => ("#16A34A", "XLS"),
            ".pdf" => ("#DC2626", "PDF"),
            ".ppt" or ".pptx" => ("#EA580C", "PPT"),
            ".md" or ".txt" or ".log" => ("#475569", ext.TrimStart('.').ToUpperInvariant()),
            ".zip" or ".rar" or ".7z" => ("#A16207", "ZIP"),
            ".exe" or ".lnk" => ("#7C3AED", "APP"),
            _ => ("#64748B", ext.Length is >= 2 and <= 4 ? ext.TrimStart('.').ToUpperInvariant() : "FILE")
        };

        return new Border
        {
            Width = size * 0.78, Height = size * 0.94,
            CornerRadius = new CornerRadius(5, 11, 5, 5),
            Background = DockThemeHelper.FreezeGradient("#FFFFFF", "#E2E8F0", 180),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new Border
            {
                Background = DockThemeHelper.FreezeBrush(badgeHex),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(3, 0.5, 3, 0.5),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, size * 0.14),
                Child = new TextBlock { Text = tag, Foreground = Brushes.White, FontSize = Math.Max(7.5, size * 0.2), FontWeight = FontWeights.Bold }
            }
        };
    }

    private static async Task LoadImageThumbAsync(string path, Image target, CancellationToken token)
    {
        try
        {
            if (token.IsCancellationRequested) return;
            var bmp = await ImageLoader.LoadAsync(path, preview: false, token);
            if (bmp != null && !token.IsCancellationRequested) target.Source = bmp;
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void WireItemInteractions(Border border, FolderItem item, bool selected)
    {
        border.MouseEnter += (_, _) => { if (!selected) border.Background = DockThemeHelper.TileBg(_dark); };
        border.MouseLeave += (_, _) => { if (!selected) border.Background = Brushes.Transparent; };
        border.MouseLeftButtonDown += (_, e) =>
        {
            _dragStart = e.GetPosition(border);
            _dragCandidatePath = item.Path;
            _dragging = false;
        };
        border.MouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || _dragCandidatePath != item.Path || _dragging) return;
            var cur = e.GetPosition(border);
            if (Math.Abs(cur.X - _dragStart.X) + Math.Abs(cur.Y - _dragStart.Y) > 7)
            {
                _dragging = true;
                var paths = _selectedPaths.Contains(item.Path) && _selectedPaths.Count > 1
                    ? _selectedPaths.ToArray()
                    : [item.Path];
                var data = new DataObject(DataFormats.FileDrop, paths);
                try { DragDrop.DoDragDrop(border, data, DragDropEffects.Copy); } catch { }
                _dragging = false;
                _dragCandidatePath = null;
            }
        };
        border.MouseLeftButtonUp += (_, e) =>
        {
            _dragCandidatePath = null;
            if (_dragging) return;
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                if (!_selectedPaths.Remove(item.Path)) _selectedPaths.Add(item.Path);
                RenderItems();
                return;
            }
            if (item.IsDirectory)
            {
                _currentPath = item.Path;
                _selectedPaths.Clear();
                _searchBox.Text = "";
                _ = LoadCurrentAsync();
            }
            else
            {
                try
                {
                    FileService.Open(item.Path);
                    _shell.CloseActivePopover();
                }
                catch (Exception ex) { _shell.ShowToast("无法打开：" + ex.Message); }
            }
        };
        border.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            var menu = new ContextMenu();
            AddMenuItem(menu, item.IsDirectory ? "打开文件夹" : "打开", () => { try { FileService.Open(item.Path); _shell.CloseActivePopover(); } catch { } });
            if (!item.IsDirectory)
                AddMenuItem(menu, "预览（空格）", () => _shell.Owner.OpenFilePreviewDirect(item.Path, _items.Where(i => !i.IsDirectory).Select(i => i.Path).ToArray()));
            AddMenuItem(menu, "复制文件", () =>
            {
                var col = new StringCollection { item.Path };
                try { Clipboard.SetFileDropList(col); _shell.ShowToast("已复制文件"); } catch { }
            });
            AddMenuItem(menu, "打开所在位置", () => { try { FileService.Reveal(item.Path); } catch { } });
            AddMenuItem(menu, "复制路径", () => { try { Clipboard.SetText(item.Path); _shell.ShowToast("已复制路径"); } catch { } });
            menu.PlacementTarget = border;
            menu.IsOpen = true;
        };
    }

    private void CopySelectedFiles()
    {
        if (_selectedPaths.Count == 0) return;
        var col = new StringCollection();
        foreach (var p in _selectedPaths) col.Add(p);
        try
        {
            Clipboard.SetFileDropList(col);
            int count = _selectedPaths.Count;
            _selectedPaths.Clear();
            RenderItems();
            _shell.ShowToast($"已复制 {count} 个项目");
        }
        catch { }
    }

    private void RenderFooter()
    {
        if (_selectedPaths.Count > 0)
        {
            var dp = new DockPanel();
            var clearBtn = DockThemeHelper.MakeFlatButton(new TextBlock { Text = "取消", FontSize = 11.5, Foreground = DockThemeHelper.Muted(_dark) },
                () => { _selectedPaths.Clear(); RenderItems(); }, _dark, 6, new Thickness(6, 2, 6, 2));
            var copyBtn = DockThemeHelper.MakeFlatButton(new TextBlock { Text = "复制", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = DockThemeHelper.Accent(_dark) },
                CopySelectedFiles, _dark, 6, new Thickness(8, 2, 8, 2));
            DockPanel.SetDock(clearBtn, System.Windows.Controls.Dock.Right);
            DockPanel.SetDock(copyBtn, System.Windows.Controls.Dock.Right);
            dp.Children.Add(clearBtn);
            dp.Children.Add(copyBtn);
            dp.Children.Add(new TextBlock { Text = $"已选 {_selectedPaths.Count} 项 · 可直接拖出", FontSize = 11.5, Foreground = DockThemeHelper.Ink(_dark), VerticalAlignment = VerticalAlignment.Center });

            _footerBar.Background = DockThemeHelper.FreezeBrush(Color.FromArgb(44, 59, 130, 246));
            _footerBar.BorderBrush = DockThemeHelper.FreezeBrush(Color.FromArgb(90, 96, 165, 250));
            _footerBar.BorderThickness = new Thickness(1);
            _footerBar.CornerRadius = new CornerRadius(10);
            _footerBar.Padding = new Thickness(10, 5, 6, 5);
            _footerBar.Child = dp;
        }
        else
        {
            var dp = new DockPanel();
            var studioBtn = DockThemeHelper.MakeFlatButton(
                new TextBlock { Text = "在工作台打开 ›", FontSize = 11.5, Foreground = DockThemeHelper.Accent(_dark) },
                () => { _shell.CloseActivePopover(); _shell.OpenStudio("files"); }, _dark, 6, new Thickness(6, 2, 6, 2));
            DockPanel.SetDock(studioBtn, System.Windows.Controls.Dock.Right);
            dp.Children.Add(studioBtn);
            dp.Children.Add(new TextBlock { Text = $"{_items.Count} 项 · Ctrl+单击多选 · 拖拽传出", FontSize = 11, Foreground = DockThemeHelper.Muted(_dark), VerticalAlignment = VerticalAlignment.Center });

            _footerBar.Background = Brushes.Transparent;
            _footerBar.BorderThickness = new Thickness(0, 1, 0, 0);
            _footerBar.BorderBrush = DockThemeHelper.Hairline(_dark);
            _footerBar.CornerRadius = new CornerRadius(0);
            _footerBar.Padding = new Thickness(2, 8, 2, 0);
            _footerBar.Child = dp;
        }
    }

    private static void AddMenuItem(ContextMenu menu, string label, Action action)
    {
        var item = new MenuItem { Header = label };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }
}
