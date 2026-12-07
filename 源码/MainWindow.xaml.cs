using FileDockDemo.Features.Planner;
using FileDockDemo.Infrastructure;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace FileDockDemo;

public sealed class HalfWidthConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is double width ? Math.Max(130, (width - 14) / 2) : 153d;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class EntryView : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private bool _isChosen;
    public bool IsChosen { get => _isChosen; set { if (_isChosen != value) { _isChosen = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChosen))); } } }
    public string Id { get; set; } = "";
    public string Path { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string TimeLabel { get; set; } = "";
    public string IconGlyph { get; set; } = "FILE";
    public Brush IconBrush { get; set; } = Brushes.SlateBlue;
    public string Kind { get; set; } = "文档";
    public bool IsPinned { get; set; }
}

public partial class MainWindow : Window
{
    internal readonly StorageService Storage;
    private readonly PlannerModule _plannerModule;
    internal AppState State;
    internal bool PlannerMonitoring=>_plannerModule.IsMonitoring;
    private readonly string _dataDirectory;
    private List<EntryView> _displayPins = new();
    private bool _loaded, _quitting, _isCollapsed, _menuOpen;
    private int _dialogDepth;
    private bool _inDialog => _dialogDepth > 0;
    private IDisposable EnterDialogScope() { _dialogDepth++; return new DialogScope(this); }
    private sealed class DialogScope(MainWindow owner) : IDisposable
    {
        private int _disposed;
        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0 && owner._dialogDepth > 0) owner._dialogDepth--; }
    }
    private readonly Dictionary<string, bool> _directoryKinds = new(StringComparer.OrdinalIgnoreCase);
    internal int CachedPathKindCount => _directoryKinds.Count;
    internal bool TryGetCachedDirectoryKind(string path, out bool isDirectory) => _directoryKinds.TryGetValue(path, out isDirectory);
    private bool _dragging, _saveFailed;
    private Point _dragStart;
    private EntryView? _dragEntry;
    private DockTabWindow? _dock;
    internal DockTabWindow DockEntry => _dock!;
    private Forms.NotifyIcon? _tray;
    private System.Drawing.Icon? _trayIcon;
    private HwndSource? _source;
    private NativeMethods.WinEventCallback? _foregroundCallback;
    private IntPtr _foregroundHook, _locationHook, _reorderHook;
    private bool _foregroundUpdateQueued;
    private static readonly Dictionary<string, Brush> IconBrushes = new();
    private Forms.Screen _screen;

    public MainWindow(string dataDirectory)
    {
        _dataDirectory = dataDirectory;
        Storage = new StorageService(dataDirectory);
        State = Storage.Load();
        ShortcutCatalog.Normalize(State);
        _saves = new StateSaveCoordinator(State, Storage.Save, ReportSave);
        PageRailWindow.MigratePosition(State);
        DesktopPresence.NormalizeMode(State);
        _screen = Forms.Screen.AllScreens.FirstOrDefault(screen => screen.DeviceName == State.PanelScreen) ?? Forms.Screen.PrimaryScreen ?? Forms.Screen.AllScreens[0];
        State.ThemeMode = ThemePalette.Normalize(State.ThemeMode);
        ThemePalette.Apply(ThemePalette.Resolve(State.ThemeMode, ThemePalette.SystemAppsDark()));
        InitializeComponent();
        InitializeApplications();
        InitializeControlCenter();
        Width=State.PanelWidth;Height=State.PanelHeight;
        InitializeMovement();
        InitializeDesktopPresence();
        Activated += PanelActivatedForDesktop;
        Activated += (_, _) => UpdatePageRail();
        LocationChanged += (_, _) => QueueDesktopPresence();
        InitializeFolderBrowser();
        InitializeLiveFolder();
        InitializeTransfers();
        InitializePerformance();
        _plannerModule=new PlannerModule(Planner,new AppStatePlannerStore(State,_saves.CommitAsync),this);
        InitializePages();
        ApplyTheme();
        SizeChanged += (_, _) => { QueueDesktopPresence(); };
        SearchBox.TextChanged += (_, _) => ApplyFilters();
        KeepOpenButton.Click += (_, _) => SetDisplayMode(IsPinned ? State.UnpinnedMode : PanelDisplayMode.Pinned);
        CollapseButton.Click += (_, _) => CollapsePanel();
        SettingsButton.Click += (_, _) => OpenSettings();
        PinsList.ContextMenuOpening += Items_ContextMenuOpening;
        PinsList.ContextMenu = new ContextMenu();


        var addMenu = new ContextMenu();
        AddMenu(addMenu, "添加文件…", AddFilesDialog);
        AddMenu(addMenu, "添加文件夹…", AddFolderDialog);
        AddButton.ContextMenu = addMenu;
        AddButton.Click += (_, _) => { addMenu.PlacementTarget = AddButton; addMenu.IsOpen = true; };
        addMenu.Opened += (_, _) => _menuOpen = true;
        addMenu.Closed += (_, _) => { _menuOpen = false; QueueAfterPanelInteraction(); };
        SourceInitialized += (_, _) => InitializeNative();
        ApplyFilters();
    }

    private void InitializeNative()
    {
        NativeMethods.HideFromTaskSwitcher(new WindowInteropHelper(this).Handle); ApplyNativeCorners(new WindowInteropHelper(this).Handle);
        _source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        _source?.AddHook(WindowProc);
        InitializeShortcuts();
        InitializeWindowPinning();
        if (App.IsSelfTest || !State.Dock.Enabled)
            _dock = new DockTabWindow(this);
        _trayIcon = CreateTrayIcon();
        _tray = new Forms.NotifyIcon { Icon = _trayIcon, Text = "文件坞", Visible = !App.IsSelfTest };
        UpdateShortcutHints();
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开文件坞", null, (_, _) => { if (IsDock2Active) Dispatcher.Invoke(() => _dockShell!.RevealDockFromCollapsed(activate: true)); else QueueTrayReveal(); });
        menu.Items.Add("打开工作台…", null, (_, _) => Dispatcher.Invoke(() => _dockShell?.OpenStudio("look")));
        menu.Items.Add("命令面板 (Ctrl+Alt+K)", null, (_, _) => Dispatcher.Invoke(() => _dockShell?.OpenCommandPalette()));
        menu.Items.Add("收起到边缘 / 迷你胶囊", null, (_, _) => Dispatcher.Invoke(() => { if (IsDock2Active) _dockShell!.CollapseDock(manual: true); else CollapsePanel(); }));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("窗口置顶管理…", null, (_, _) => Dispatcher.Invoke(OpenWindowPinning));
        menu.Items.Add("选择窗口置顶 / 取消", null, (_, _) => Dispatcher.Invoke(PickPinWindow));
        menu.Items.Add("取消全部窗口置顶", null, (_, _) => Dispatcher.Invoke(UnpinAllWindows));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => Dispatcher.Invoke(Quit));
        _tray.ContextMenuStrip = menu;
        ApplyNativeTheme();
        _tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) { if (IsDock2Active) Dispatcher.Invoke(() => _dockShell!.ToggleDockWake()); else QueueTrayReveal(); } };
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += DisplaySettingsChanged;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += TrayPreferenceChanged;
        if (!App.IsSelfTest)
        {
            _foregroundCallback = (_, eventType, window, objectId, childId, _, _) =>
            {
                // Resolve the new foreground executable here so the low-level keyboard
                // hook can answer application mappings from cache instead of opening a
                // process handle while the OS times the callback.
                if (eventType == 3) { PrewarmMappingForeground(); RememberMemoryForeground(); _dockShell?.QueueDockRefresh(); }
                // Filter EVENT_OBJECT_LOCATIONCHANGE (0x800B) to the active foreground window only so
                // background animations/progress bars never cause event storms.
                bool locationOfForeground = eventType != 0x800B || window == NativeMethods.GetForegroundWindow();
                if (locationOfForeground && (eventType == 3 || (objectId == 0 && childId == 0 && (eventType == 0x8001 || NativeMethods.IsTopLevelDesktopEvent(window)))))
                {
                    if (!State.Dock.Enabled) QueueDesktopPresence();
                    _dockShell?.QueuePresenceCheck();
                }
                if (!State.Dock.Enabled && (eventType == 3 || (objectId == 0 && childId == 0 &&
                    (eventType == 0x8004 || window == NativeMethods.GetForegroundWindow())))) QueueDockRaise();
            };
            _foregroundHook = NativeMethods.SetWinEventHook(3, 3, IntPtr.Zero, _foregroundCallback, 0, 0, 2);
            _locationHook = NativeMethods.SetWinEventHook(0x800B, 0x800B, IntPtr.Zero, _foregroundCallback, 0, 0, 2);
            if (!State.Dock.Enabled)
                _reorderHook = NativeMethods.SetWinEventHook(0x8004, 0x8004, IntPtr.Zero, _foregroundCallback, 0, 0, 2);
            if (_foregroundHook == IntPtr.Zero || _locationHook == IntPtr.Zero || (!State.Dock.Enabled && _reorderHook == IntPtr.Zero))
                SetStatus("窗口变化通知不可用，仍可通过 Ctrl + Alt + Space 唤出。", true);
            WatchCaptureWindows();
            WatchDesktopPresence();
        }
        _dock?.SetMemoryPressure(_memoryPercent,false);
        InitializeDiagnostics();
    }

    internal void QueueDockRaise()
    {
        if (IsDock2Active && !App.IsSelfTest) return;
        if (_quitting || SelectingAppShortcutTarget || !_isCollapsed || _foregroundUpdateQueued) return;
        _foregroundUpdateQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _foregroundUpdateQueued = false;
            if (_quitting || SelectingAppShortcutTarget || !_isCollapsed || _dock == null) return;
            if (UpdateCaptureVisibility()) return;
            if (!_dock.IsVisible) _dock.Show();
            // Reorder events also occur while unrelated windows change. Avoid
            // redundant raises and feedback when we already sit above the app.
            if(!_dock.EnsureTopmost()) DiagnosticLog.Write("entry-zorder-restore-failed");
        }, DispatcherPriority.Background);
    }

    private IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (TrySuppressCaptureInput(msg, wParam, out IntPtr captureResult)) { handled = true; return captureResult; }
        if(msg==0x0232 && _loaded && !_movingPanel && !_quitting){Width=ActualWidth;Height=ActualHeight;if(State.PanelDocked==true)PositionPanel();RememberPanelSize();QueueDesktopPresence();}
        if (msg == 0x0312)
        {
            long chord=lParam.ToInt64();
            if(ActiveModuleDialog is ShortcutSettingsView editor&&editor.TryCaptureHotkey((uint)(chord&0xffff),(int)((chord>>16)&0xffff)))handled=true;
            else if(_shortcuts?.Dispatch(wParam.ToInt32())==true)handled=true;
        }
        if (msg == 0x001A || msg == 0x031A) QueueThemeRefresh();
        if (msg == 0x031E || msg == 0x031A) Dispatcher.BeginInvoke(UpdatePageRail);
        if (msg == 0x02E0 && !_movingPanel) Dispatcher.BeginInvoke(() => PositionPanel());
        return IntPtr.Zero;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        UpdateKeepOpen();
        if (!App.IsSelfTest)
        {
            if (State.Pins.Count == 0 && !File.Exists(System.IO.Path.Combine(_dataDirectory, "initialized")))
            {
                try
                {
                    AddPins(new[] { AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) });
                    await _pinOperations;
                    if (!_saveFailed)
                    {
                        Directory.CreateDirectory(_dataDirectory);
                        File.WriteAllText(System.IO.Path.Combine(_dataDirectory, "initialized"), "1");
                    }
                }
                catch (Exception ex)
                {
                    DiagnosticLog.Error("startup-init-marker", ex);
                }
            }
            PositionPanel();
            if (State.Dock.Enabled)
            {
                InitializeDock2();
                // Keep legacy side drawer hidden in Dock 2.0 mode; MainWindow stays alive as service host & shortcut window.
                Hide();
                _pageRailWindow?.Hide();
                _dock?.Hide();
            }
            else
            {
                QueueDesktopPresence();
            }
            _ = LoadKindsAsync(State.Pins.Select(p => p.Path).ToArray());
            UpdatePerformanceActivity();
        }
    }

    internal void AddPins(IEnumerable<string> paths)
    {
        var requested=paths.ToArray();
        QueuePinOperation(async()=>{
        int added=0;
        if(!await SavePinsAsync(pins=>{added=0;foreach (string raw in requested){
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string path;
            try { path = System.IO.Path.GetFullPath(raw); } catch { continue; }
            string key = FileService.NormalizeKey(path);
            if (pins.Any(p => FileService.NormalizeKey(p.Path) == key)) continue;
            pins.Add(new PinnedEntry { Id = Guid.NewGuid().ToString("N"), Path = path, DisplayName = FileName(path), Order = pins.Count });
            added++;
        }}))return;
        SetStatus(added > 0 ? $"已固定 {added} 个项目。拖动卡片可调整顺序。" : "这些项目已在常用中。");
        _ = LoadKindsAsync(State.Pins.Select(p => p.Path).ToArray());
        });
    }

    private static string FileName(string path)
    {
        string trimmed = path.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        string name = System.IO.Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? path : name;
    }

    internal void ApplyFilters()
    {
        if (PinsList == null) return;
        if (CurrentFolderPath != null) { ApplyFolderFilters(); return; }
        string query = SearchBox.Text.Trim();
        _displayPins = State.Pins.OrderBy(p => p.Order)
            .Select(p => MakeView(p.Path, p.DisplayName, p.Id, true, ""))
            .Where(e => query.Length == 0 || e.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) || e.Path.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        PinsList.ItemsSource = _displayPins;
        ReconcileFileSelection();
        PinsEmptyText.Visibility = _displayPins.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PinsEmptyText.Text = query.Length > 0 ? "没有匹配的常用项目" : "点击“＋ 添加”，选择常用文件或文件夹";
    }

    private EntryView MakeView(string path, string name, string id, bool pinned, string time, bool? directory = null)
    {
        string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        string glyph = "FILE", color = "#8E8E93", kind = "文档";
        bool isDirectory = directory ?? (_directoryKinds.TryGetValue(path, out var knownKind) ? knownKind : ext == "");
        if (isDirectory) { glyph = "▰"; color = "#007AFF"; kind = "文件夹"; }
        else if (ext is ".doc" or ".docx" or ".rtf") { glyph = "W"; color = "#007AFF"; }
        else if (ext is ".xls" or ".xlsx" or ".csv") { glyph = "X"; color = "#34C759"; kind = "表格"; }
        else if (ext == ".pdf") { glyph = "PDF"; color = "#FF3B30"; }
        else if (ImageFormats.IsBitmap(path) || ext == ".svg") { glyph = "IMG"; color = "#AF52DE"; kind = "图片"; }
        else if (ext is ".ppt" or ".pptx") { glyph = "P"; color = "#FF9500"; }
        else if (ext is ".exe" or ".lnk") { glyph = "APP"; color = "#5856D6"; }
        string parent = System.IO.Path.GetDirectoryName(path.TrimEnd('\\')) ?? path;
        if (!IconBrushes.TryGetValue(color, out Brush? iconBrush))
        {
            iconBrush = (Brush)new BrushConverter().ConvertFromString(color)!;
            iconBrush.Freeze(); IconBrushes[color] = iconBrush;
        }
        return new EntryView { Id = id, Path = path, DisplayName = string.IsNullOrEmpty(name) ? FileName(path) : name, Subtitle = parent, TimeLabel = time, IconGlyph = glyph, IconBrush = iconBrush, Kind = kind, IsPinned = pinned };
    }

    internal async Task LoadKindsAsync(string[] paths)
    {
        PruneDirectoryKinds();
        var pending = paths.Distinct(StringComparer.OrdinalIgnoreCase).Where(p => !_directoryKinds.ContainsKey(p)).ToArray();
        if (pending.Length == 0) return;
        var found = await Task.Run(() => pending.Select(p => (Path: p, IsDirectory: Directory.Exists(p))).ToArray());
        var active = State.Pins.Select(p => p.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string stale in _directoryKinds.Keys.Where(p => !active.Contains(p)).ToArray()) _directoryKinds.Remove(stale);
        foreach (var item in found) if (active.Contains(item.Path)) _directoryKinds[item.Path] = item.IsDirectory;
        ApplyFilters();
    }

    private void PruneDirectoryKinds()
    {
        if (_directoryKinds.Count == 0) return;
        var active = State.Pins.Select(p => p.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string stale in _directoryKinds.Keys.Where(p => !active.Contains(p)).ToArray()) _directoryKinds.Remove(stale);
    }

    private static Task<T> RunSta<T>(Func<T> action)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => { try { completion.SetResult(action()); } catch (Exception ex) { completion.SetException(ex); } }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); return completion.Task;
    }

    private void Item_Open(object sender, RoutedEventArgs e)
    {
        if (!_dragging && sender is FrameworkElement element && (element.Tag ?? element.DataContext) is EntryView entry) OpenEntry(entry);
        e.Handled = true;
    }
    private async void OpenEntry(EntryView entry) => await OpenEntryAsync(entry);
    internal async Task OpenEntryAsync(EntryView entry)
    {
        int request = ++_openRequestVersion;
        SetStatus("正在打开：" + entry.DisplayName);
        try
        {
            bool isDirectory = await FolderBrowserService.IsDirectoryAsync(entry.Path);
            if (request != _openRequestVersion || _quitting) return;
            if (isDirectory)
            {
                await NavigateToFolderAsync(entry.Path);
                return;
            }
            await RunSta(() => { FileService.Open(entry.Path); return true; });
            if (request != _openRequestVersion || _quitting) return;
            SetStatus("已请求系统打开：" + entry.DisplayName);
            if (!IsPinned && !_saveFailed) CollapsePanelCore(manual: false);
        }
        catch (Exception ex) { if (request == _openRequestVersion && !_quitting) SetStatus("无法打开。可右键重新定位。" + ex.Message, true); }
    }

    private static EntryView? FindEntry(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is FrameworkElement element && element.DataContext is EntryView entry) return entry;
            source = source is Visual || source is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return null;
    }

    private void Items_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        EntryView? entry = FindEntry(e.OriginalSource as DependencyObject) ?? (sender as ListBox)?.SelectedItem as EntryView;
        if (entry == null) { e.Handled = true; return; }
        if (!_selectedPaths.Contains(entry.Path)) SelectFile(entry, false);
        var menu = new ContextMenu();
        AddMenu(menu, _selectedPaths.Count > 1 ? $"复制 {_selectedPaths.Count} 个文件（Ctrl+C）" : "复制文件（Ctrl+C）", () => _ = CopySelectedFilesAsync());
        if (entry.Kind == "图片" && _selectedPaths.Count == 1 && ImageFormats.IsBitmap(entry.Path)) AddMenu(menu, "复制图片", () => _ = CopySelectedFilesAsync(true));
        menu.Items.Add(new Separator());
        AddMenu(menu, entry.Kind == "文件夹" ? "在文件坞中浏览" : "打开", () => OpenEntry(entry));
        if (entry.Kind != "文件夹") AddMenu(menu, "预览", () => PreviewFile(entry));
        if (entry.Kind == "文件夹") AddMenu(menu, "在文件管理器中打开", () => { try { FileService.Open(entry.Path); } catch (Exception ex) { SetStatus(ex.Message, true); } });
        AddMenu(menu, "打开所在位置", () => { try { FileService.Reveal(entry.Path); } catch (Exception ex) { SetStatus(ex.Message, true); } });
        AddMenu(menu, "复制路径", () => { try { Clipboard.SetText(entry.Path); SetStatus("已复制路径"); } catch (Exception ex) { SetStatus(ex.Message, true); } });
        menu.Items.Add(new Separator());
        if (entry.IsPinned)
        {
            AddMenu(menu, "修改显示名称…", () => RenameEntry(entry));
            AddMenu(menu, "重新定位…", () => RelocateEntry(entry));
            AddMenu(menu, "移到最前", () => QueuePinOperation(async()=>{await SavePinsAsync(pins=>{var pin=pins.FirstOrDefault(p=>p.Id==entry.Id);if(pin==null)return;pins.Remove(pin);pins.Insert(0,pin);});}));
            AddMenu(menu, "从常用移除", () => QueuePinOperation(async()=>{if(await SavePinsAsync(pins=>pins.RemoveAll(p=>p.Id==entry.Id)))SetStatus("已移除入口，原文件保留在原位置。");}));
        }
        else
        {
            AddMenu(menu, "固定到常用", () => AddPins(new[] { entry.Path }));
        }
        ShowMenu(menu, sender as UIElement); e.Handled = true;
    }
    private static void AddMenu(ContextMenu menu, string label, Action action)
    {
        var item = new MenuItem { Header = label }; item.Click += (_, _) => action(); menu.Items.Add(item);
    }
    private void ShowMenu(ContextMenu menu, UIElement? target)
    {
        menu.PlacementTarget = target; _menuOpen = true;
        menu.Closed += (_, _) => { _menuOpen = false; Dispatcher.BeginInvoke(QueueAfterPanelInteraction); };
        menu.IsOpen = true;
    }

    private void AddFilesDialog()
    {
        using var scope = EnterDialogScope();
        try { var dialog = new OpenFileDialog { Multiselect = true, Title = "选择要固定的文件", CheckFileExists = true }; if (dialog.ShowDialog(this) == true) AddPins(dialog.FileNames); }
        finally { Activate(); QueueDesktopPresence(); }
    }
    private void AddFolderDialog()
    {
        using var scope = EnterDialogScope();
        try { var dialog = new OpenFolderDialog { Title = "选择要固定的文件夹", Multiselect = true }; if (dialog.ShowDialog(this) == true) AddPins(dialog.FolderNames); }
        finally { Activate(); QueueDesktopPresence(); }
    }
    private void RenameEntry(EntryView entry)
    {
        using var scope = EnterDialogScope();
        try
        {
            var input = new TextBox { Text = entry.DisplayName, Margin = new Thickness(18), Padding = new Thickness(8), FontSize = 14 };
            var ok = new Button { Content = "保存", Width = 90, Height = 32, Margin = new Thickness(18, 0, 18, 18), HorizontalAlignment = HorizontalAlignment.Right, IsDefault = true };
            var panel = new StackPanel(); panel.Children.Add(input); panel.Children.Add(ok);
            var dialog = new Window { Title = "修改显示名称", Content = panel, Width = 340, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
            dialog.SetResourceReference(BackgroundProperty, "Surface"); dialog.SetResourceReference(ForegroundProperty, "Ink");
            bool saving=false;
            ok.Click += async (_, _) => {if(saving||string.IsNullOrWhiteSpace(input.Text))return;saving=true;ok.IsEnabled=input.IsEnabled=false;
                try{string name=input.Text.Trim();if(await SavePinsAsync(pins=>{var pin=pins.FirstOrDefault(p=>p.Id==entry.Id);if(pin!=null)pin.DisplayName=name;}))dialog.DialogResult=true;}
                catch(Exception ex){DiagnosticLog.Error("rename-pin",ex);SetStatus("保存失败："+ex.Message,true);}
                finally{saving=false;ok.IsEnabled=input.IsEnabled=true;}};
            dialog.Closing+=(_,e)=>{if(saving&&dialog.DialogResult!=true)e.Cancel=true;};
            dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
            dialog.ShowDialog();
        }
        finally { QueueDesktopPresence(); }
    }
    private async void RelocateEntry(EntryView entry)
    {
        using var scope = EnterDialogScope();
        try
        {
            string? path = null;
            if (entry.Kind == "文件夹") { var d = new OpenFolderDialog { Title = "重新选择文件夹" }; if (d.ShowDialog(this) == true) path = d.FolderName; }
            else { var d = new OpenFileDialog { Title = "重新选择文件" }; if (d.ShowDialog(this) == true) path = d.FileName; }
            if (path != null)
            {
                string selected = path;
                // 重新定位到一个已固定的位置时不再新增重复项。
                string? duplicate = State.Pins
                    .Where(p => p.Id != entry.Id)
                    .FirstOrDefault(p => string.Equals(FileService.NormalizeKey(p.Path), FileService.NormalizeKey(selected), StringComparison.OrdinalIgnoreCase))
                    ?.DisplayName;
                if (duplicate != null)
                {
                    SetStatus($"此位置已固定为「{duplicate}」，未重复添加。", true);
                    return;
                }
                QueuePinOperation(async()=>{if(await SavePinsAsync(pins=>{var pin=pins.FirstOrDefault(p=>p.Id==entry.Id);if(pin!=null)pin.Path=selected;}))_ = LoadKindsAsync(State.Pins.Select(p=>p.Path).ToArray());});await _pinOperations;
            }
        }
        catch (Exception ex) { DiagnosticLog.Error("relocate-pin", ex); SetStatus("重新定位失败：" + ex.Message, true); }
        finally { QueueDesktopPresence(); }
    }

    internal void OpenSettings()
    {
        var menu = new ContextMenu();
        menu.Items.Add(CreateAppearanceMenu());
        AddMenu(menu, "快捷键管理…", ()=>OpenShortcutSettings());
        menu.Items.Add(CreateTransparencyMenu());
        AddMenu(menu, "恢复默认大小", ResetPanelSize);
        var display = new MenuItem { Header = "显示模式" };
        foreach (var (mode, label) in new[] { (PanelDisplayMode.Automatic, "自动：无遮挡显示，遮挡时收起"),
            (PanelDisplayMode.Manual, "手动：主动唤出，点击外部收起"), (PanelDisplayMode.Pinned, "固定置顶：切换应用仍显示") })
        {
            var item = new MenuItem { Header = label, IsCheckable = true, IsChecked = State.DisplayMode == mode };
            item.Click += (_, _) => SetDisplayMode(mode);
            display.Items.Add(item);
        }
        menu.Items.Add(display);
        menu.Items.Add(new Separator());
        AddMenu(menu, "添加文件夹…", AddFolderDialog);
        AddMenu(menu, "贴到左侧", () => { State.PanelLeft = State.PanelTop = null; State.PanelDocked=true; State.DockSide = "Left"; PositionPanel(); PositionDock(); Persist(); });
        AddMenu(menu, "贴到右侧", () => { State.PanelLeft = State.PanelTop = null; State.PanelDocked=true; State.DockSide = "Right"; PositionPanel(); PositionDock(); Persist(); });
        var startup = new MenuItem { Header = "开机启动", IsCheckable = true, IsChecked = StartupEnabled() };
        startup.Click += (_, _) =>
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
                if (startup.IsChecked) key.SetValue("FileDockDemo", "\"" + Environment.ProcessPath + "\""); else key.DeleteValue("FileDockDemo", false);
                SetStatus(startup.IsChecked ? "已开启开机启动" : "已关闭开机启动");
            }
            catch (Exception ex) { SetStatus(ex.Message, true); }
        };
        menu.Items.Add(startup);
        menu.Items.Add(new Separator());
        AddMenu(menu, "使用说明", () => { using var scope = EnterDialogScope(); try { ShowThemedHelp("文件：点击“＋ 添加”固定文件或文件夹，拖动卡片排序；单击文件夹在面板内浏览，右键文件可预览；Ctrl+单击多选拖出或复制。\n应用：固定常用 .exe 与 .lnk，单击启动、拖动排序，右键编辑或配置快捷键。\n工具：提供整窗置顶、区域截图与统一快捷键管理（支持按需扫描本机应用、自动读取打开窗口菜单、只读导入 VS Code 与 Windows 终端配置及前台映射）。\n控制：集中调节声音、亮度、电源、Wi-Fi、蓝牙与硬件性能（支持按机型探测与本地提权服务受控调节）。\n性能：展开时每秒更新 CPU/GPU、内存、显存与网速，收起或切页后仅保留低频内存检查，点击内存卡片可手动整理。\n\n快捷键：Ctrl + Alt + Space 展开/收起；Esc 优先返回上一层或收起面板；Ctrl + F 聚焦文件搜索。\n配置保存在程序旁的 Data 文件夹。"); } finally { QueueDesktopPresence(); } });
        AddMenu(menu, "退出文件坞", Quit);
        ShowMenu(menu, SettingsButton);
    }
    private static bool StartupEnabled() => StartupRegistration.IsEnabled();

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent("FileDockPin") && CurrentFolderPath == null ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true;
    }
    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (CurrentFolderPath == null && e.Data.GetData("FileDockPin") is string id)
        {
            _internalPinDrop = _dragging && e.Data.GetData("FileDockSource") is true;
            var target = FindEntry(e.OriginalSource as DependencyObject);
            MovePin(id, target?.Id);
        }
        e.Effects = CurrentFolderPath == null && e.Data.GetDataPresent("FileDockPin") ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true;
    }
    internal void MovePin(string id, string? targetId)
    {
        if (targetId == id) return;
        QueuePinOperation(async()=>{await SavePinsAsync(pins=>{
        var pin = pins.FirstOrDefault(p => p.Id == id);
        if (pin == null) return;
        pins.Remove(pin);
        int index = targetId == null ? pins.Count : pins.FindIndex(p => p.Id == targetId);
        pins.Insert(index < 0 ? pins.Count : index, pin);
        });});
    }

    private void QueueTrayReveal() =>
        Dispatcher.BeginInvoke(() => ShowPanel(activate: false), DispatcherPriority.ApplicationIdle);

    public void ExpandPanel() => ShowPanel(activate: true);

    internal void ShowPanel(bool activate, bool reposition = true)
    {
        if (_quitting || SelectingAppShortcutTarget || UpdateCaptureVisibility()) return;
        if (IsDock2Active && !App.IsSelfTest)
        {
            _dock?.Hide();
            if (IsVisible) Hide();
            _dockShell!.RevealDockFromCollapsed(activate: activate, fromCapsule: true);
            return;
        }
        _desktopPresence.Reveal();
        _passiveRevealForeground = activate ? IntPtr.Zero : NativeMethods.GetForegroundWindow();
        RememberMemoryForeground();
        RecordDiagnosticState("expand-request");
        _isCollapsed = false; _dock?.Hide();
        if (reposition) PositionPanel();
        Show();
        if (activate)
        {
            if (!Activate()) _passiveRevealForeground = NativeMethods.GetForegroundWindow();
            if (IsFilesPage) SearchBox.Focus(); else if (IsPlannerPage) Planner.FocusAdd(); else Focus();
        }
        UpdatePageRail();
        ApplyPanelDisplay(new PanelDisplayDecision(true, true), reposition: false);
        UpdatePerformanceActivity();
    }
    internal void CollapsePanel() => CollapsePanelCore(manual: true);
    private void CollapsePanelCore(bool manual)
    {
        if (IsDock2Active && !App.IsSelfTest)
        {
            _dock?.Hide();
            if (IsVisible) Hide();
            return;
        }
        if (!_quitting && UpdateCaptureVisibility()) return;
        if (manual)
        {
            _passiveRevealForeground = IntPtr.Zero;
            _desktopPresence.Dismiss();
        }
        RecordDiagnosticState(manual ? "collapse-request" : "desktop-auto-collapsed");
        if (App.IsSelfTest) { _isCollapsed = true; Hide(); return; }
        _isCollapsed = true; Hide(); PositionDock(); if (_captureActive) return; _dock?.Show();
        if (_dock != null) NativeMethods.RaiseWithoutActivation(_dock.Handle);
    }
    internal void DockMoved(double left, double top)
    {
        double scale = _dock!.ScaleFactor;
        _screen = Forms.Screen.FromHandle(_dock!.Handle);
        State.DockSide = left * scale < _screen.WorkingArea.Left + _screen.WorkingArea.Width / 2 ? "Left" : "Right";
        State.PanelLeft = State.PanelTop = null; State.PanelDocked=true; State.PanelScreen = _screen.DeviceName; State.DockTop = top; PositionDock(); PositionPanel(); Persist(); QueueDesktopPresence();
    }
    private Rect WorkArea(Visual? target = null)
    {
        if (!Forms.Screen.AllScreens.Any(s => s.DeviceName == _screen.DeviceName)) _screen = Forms.Screen.AllScreens.FirstOrDefault(screen => screen.DeviceName == State.PanelScreen) ?? Forms.Screen.PrimaryScreen ?? Forms.Screen.AllScreens[0];
        // Left/Top/Width/Height are device-independent units at the window's
        // *current* DPI, not at the target monitor's. Dividing the target
        // monitor's physical rectangle by the target monitor's own scale shifts
        // the panel by the DPI ratio on mixed-DPI setups, so convert with the
        // window DPI that WPF will use to place it.
        var dpi = VisualTreeHelper.GetDpi(target ?? this);
        return ToDips(_screen.WorkingArea, dpi.DpiScaleX, dpi.DpiScaleY);
    }

    internal static Rect ToDips(System.Drawing.Rectangle physical, double scaleX, double scaleY)
    {
        double x = SafeScale(scaleX), y = SafeScale(scaleY);
        return new Rect(physical.Left / x, physical.Top / y, physical.Width / x, physical.Height / y);
    }

    private static double SafeScale(double value) => double.IsFinite(value) && value > 0 ? value : 1;
    private void PositionPanel()
    {
        UpdatePageRail();
        if (App.IsSelfTest) return;
        Rect area = WorkArea();
        MaxWidth=Math.Max(MinWidth,area.Width-20);Width=Math.Min(Width,MaxWidth);MaxHeight = Math.Max(480, area.Height - 20); Height = Math.Min(Height, MaxHeight);
        State.PanelDocked??=InferDocked(State,area,Width);
        Left = DockedLeft(State.DockSide,area,Width);
        Top = Math.Clamp(State.DockTop < 0 ? area.Top + (area.Height - Height) / 2 : State.DockTop - 30, area.Top + 6, Math.Max(area.Top + 6, area.Bottom - Height - 6));
        if (State.PanelLeft is double left && State.PanelTop is double top) { var saved = ConstrainPanel(new Rect(left, top, Width, Height), area); Left = State.PanelDocked==true ? DockedLeft(State.DockSide,area,Width) : saved.Left; Top = saved.Top; }
    }
    internal void PositionDock()
    {
        if (_dock == null || _dock.IsDisposed) return;
        if (!Forms.Screen.AllScreens.Any(s => s.DeviceName == _screen.DeviceName))
            _screen = Forms.Screen.AllScreens.FirstOrDefault(screen => screen.DeviceName == State.PanelScreen) ?? Forms.Screen.PrimaryScreen ?? Forms.Screen.AllScreens[0];
        var bounds = _screen.WorkingArea;
        double scale = NativeMethods.MonitorDpiScale(bounds)?.ScaleX ?? _dock.ScaleFactor;
        int widthPx = (int)Math.Round(_dock.Width * scale);
        int heightPx = (int)Math.Round(_dock.Height * scale);
        int x = State.DockSide == "Left" ? bounds.Left : bounds.Right - widthPx;
        int desiredY = State.DockTop < 0 ? bounds.Top + (bounds.Height - heightPx) / 2 : (int)Math.Round(State.DockTop * scale);
        int y = Math.Clamp(desiredY, bounds.Top, Math.Max(bounds.Top, bounds.Bottom - heightPx));
        _dock.PlacePhysical(x, y, widthPx, heightPx);
        _dock.Invalidate(); UpdatePageRail();
    }
    private static Button? FindButton(DependencyObject? source)
    {
        while (source != null) { if (source is Button button) return button; source = source is Visual ? VisualTreeHelper.GetParent(source) : null; } return null;
    }
    private void Window_Deactivated(object sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(QueueAfterPanelInteraction, DispatcherPriority.Background);
    }
    private bool AnyMenuOpen() => _menuOpen || AddButton.ContextMenu?.IsOpen == true;
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_captureInteractionHeld) { e.Handled = true; return; }
        if(ActiveModuleDialog!=null){ActiveModuleDialog.HandleWindowKey(e);return;}
        if (HandleFilePreviewKey(e)) return;
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (IsApplicationsPage) { _applicationsView?.FocusSearch(); e.Handled = true; return; }
            SelectPage("Files"); SearchBox.Focus(); SearchBox.SelectAll(); e.Handled = true; return;
        }
        if (Planner.IsKeyboardFocusWithin && e.Key != Key.Escape) return;
        if (HandleMemoryActionKey(e) || IsFilesPage && (HandleTransferKey(e) || HandleBrowserKey(e))) return;
        if (e.Key == Key.Escape)
        {
            if (IsApplicationsPage && _applicationsView?.TryClearSearch() == true) { e.Handled = true; return; }
            if (IsControlPage && _controlCenter?.TryNavigateBack() == true) { e.Handled = true; return; }
            if (Environment.TickCount64 >= _ignoreDragEscapeUntil) CollapsePanel();
            e.Handled = true;
        }
        if (IsFilesPage && e.Key == Key.Enter && !PageButtons.Any(tab=>tab.IsKeyboardFocused)) { var entry = PinsList.SelectedItem as EntryView ?? _displayPins.FirstOrDefault(); if (entry != null) OpenEntry(entry); e.Handled = true; }
        if (e.Key == Key.Down && SearchBox.IsKeyboardFocused && PinsList.Items.Count > 0) { PinsList.SelectedIndex = 0; PinsList.Focus(); e.Handled = true; }
    }
    private void Window_Closing(object? sender, CancelEventArgs e) { if(_exitSaving){e.Cancel=true;return;}if(!_quitting && ActiveModuleDialog!=null){e.Cancel=true;ActiveModuleDialog.RequestClose();return;} if (!_quitting && !App.IsSelfTest) { e.Cancel = true; CollapsePanel(); } }
    private void DisplaySettingsChanged(object? sender, EventArgs e) {
        DiagnosticLog.Write("display-settings-changed");
        Dispatcher.BeginInvoke(() => { PositionPanel(); PositionDock(); _dockShell?.ApplySettingsChange(); UpdateTrayIcon(); QueueDesktopPresence(); RecordDiagnosticState("display-state"); });
    }
    private void UpdateKeepOpen() { KeepOpenButton.ToolTip = IsPinned ? "已固定置顶，切换应用仍显示；点击取消" : "固定置顶：切换应用仍显示"; KeepOpenButton.SetResourceReference(Control.ForegroundProperty, IsPinned ? "Accent" : "Ink"); System.Windows.Automation.AutomationProperties.SetName(KeepOpenButton, IsPinned ? "取消固定置顶" : "固定置顶"); }
    internal void SetStatus(string text, bool error = false) { if (_saveFailed && !error) return; StatusText.Text = text; StatusText.SetResourceReference(TextBlock.ForegroundProperty, error ? "Error" : "Muted"); StatusText.ToolTip = text; }
    internal void Persist() => _saves.RequestSettingsSave();
    public async void Quit()
    {
        try { await QuitAsync(); }
        catch (Exception ex) { DiagnosticLog.Error("quit-unhandled", ex); SetStatus("退出时发生异常：" + ex.Message, true); }
    }
    public void DisposeResources()
    {
        _filePreview?.Close();
        DisposeDock2();
        DisposeWindowPinning();
        _controlCenter?.Dispose();
        _appMappings.Dispose();
        _shortcuts?.Dispose();DisposeApplications();_applicationsView?.Dispose();
        _saves.Dispose();
        _pageRailWindow?.DisposeRail();
        _plannerModule.Dispose();
        DisposeDiagnostics();
        RestoreCaptureInteraction();
        StopFolderWatcher();
        DisposePerformance();
        CancelFolderLoad();
        // 复制任务自行释放自己的 CTS，这里只取消，避免与它的 finally 竞争。
        try { _copyRequest?.Cancel(); } catch (ObjectDisposedException) { }
        try { _clipboardWorker.Dispose(); } catch (ObjectDisposedException) { }
        try { _catalogGate.Dispose(); } catch (ObjectDisposedException) { }
        DisposeDesktopPresence();
        if (_foregroundHook != IntPtr.Zero) { NativeMethods.UnhookWinEvent(_foregroundHook); _foregroundHook = IntPtr.Zero; }
        if (_locationHook != IntPtr.Zero) { NativeMethods.UnhookWinEvent(_locationHook); _locationHook = IntPtr.Zero; }
        if (_reorderHook != IntPtr.Zero) { NativeMethods.UnhookWinEvent(_reorderHook); _reorderHook = IntPtr.Zero; }
        _captureRecovery?.Stop();
        if (_captureKeyHook != IntPtr.Zero) { NativeMethods.UnhookWindowsHookEx(_captureKeyHook); _captureKeyHook = IntPtr.Zero; }
        if (_captureHook != IntPtr.Zero) { NativeMethods.UnhookWinEvent(_captureHook); _captureHook = IntPtr.Zero; }
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= DisplaySettingsChanged;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= TrayPreferenceChanged;
        if (_source != null) _source.RemoveHook(WindowProc);
        // NotifyIcon 不会释放它的下拉菜单，需显式释放以回收原生菜单句柄。
        if (_tray?.ContextMenuStrip is Forms.ContextMenuStrip trayMenu) { _tray.ContextMenuStrip = null; trayMenu.Dispose(); }
        _tray?.Dispose(); _tray = null; _trayIcon?.Dispose(); _trayIcon = null; _dock?.Close();
    }
}
