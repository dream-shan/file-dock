using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace FileDockDemo;

public partial class MainWindow
{
    private FileSystemWatcher? _folderWatcher;
    private DispatcherTimer? _folderRefreshTimer;
    private DispatcherTimer? _folderWatchRetry;
    private CancellationTokenSource? _liveRefreshCancellation;
    private int _watchGeneration;
    private int _retryGeneration;
    private int _watchNotificationQueued;
    private int _folderWatchFailures;
    private string? _watchFailurePath;
    private bool _liveDirty, _liveBusy, _keepFolderResultsDuringRefresh;
    // One notification per directory change can drop events; the default 8 KB buffer
    // overflows easily on a busy folder, and a recursive watch sees far more traffic.
    internal const int FlatWatcherBufferBytes = 16 * 1024;
    internal const int RecursiveWatcherBufferBytes = 64 * 1024;
    internal const int FolderWatchFailureLimit = 5;
    internal bool LiveFolderUpdatesEnabled = !App.IsSelfTest;
    internal bool FolderWatcherActive => _folderWatcher != null;
    internal FileSystemWatcher? CurrentFolderWatcher => _folderWatcher;
    internal bool FolderWatchRetryPending => _folderWatchRetry?.IsEnabled == true;
    internal int LiveFolderRefreshCount { get; private set; }
    internal int FolderWatcherBufferSize => _folderWatcher?.InternalBufferSize ?? 0;
    internal int FolderWatchFailures => _folderWatchFailures;

    private void InitializeLiveFolder()
    {
        _folderRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _folderRefreshTimer.Tick += async (_, _) => await RefreshLiveFolderAsync();
        IsVisibleChanged += (_, _) => UpdateFolderWatcher(refresh: IsVisible);
        // 只有 watcher 尚未运行时（首次激活或隐藏后重新显示）才需要全量重扫；
        // 已监视同一目录时再次激活不应重复扫描并清空全局缩略图缓存。
        Activated += (_, _) => UpdateFolderWatcher(refresh: _folderWatcher == null);
        SearchBox.TextChanged += (_, _) => { _keepFolderResultsDuringRefresh = false; UpdateFolderWatcher(); };
    }

    private void StopFolderWatcher(bool resetFailures = true)
    {
        ++_watchGeneration;
        Interlocked.Exchange(ref _watchNotificationQueued, 0);
        _folderWatcher?.Dispose(); _folderWatcher = null;
        StopLiveRefresh();
        _folderWatchRetry?.Stop();
        if (resetFailures) { _folderWatchFailures = 0; _watchFailurePath = null; }
        if (_liveBusy) CancelRecursiveFolderSearch();
    }

    /// <summary>停止待处理/进行中的增量刷新，但保留 watcher 订阅。</summary>
    private void StopLiveRefresh()
    {
        _folderRefreshTimer?.Stop();
        _liveDirty = false;
        try { _liveRefreshCancellation?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void UpdateFolderWatcher(bool refresh = false)
    {
        if (!LiveFolderUpdatesEnabled || _quitting || !IsVisible || !IsFilesPage || CurrentFolderPath == null)
        { StopFolderWatcher(); return; }
        bool sameFailurePath = string.Equals(_watchFailurePath, CurrentFolderPath, StringComparison.OrdinalIgnoreCase);
        if (!sameFailurePath) { _folderWatchFailures = 0; _watchFailurePath = CurrentFolderPath; }
        bool recursive = SearchBox.Text.Trim().Length > 0;
        if (_folderWatcher == null || _folderWatcher.Path != CurrentFolderPath || _folderWatcher.IncludeSubdirectories != recursive)
        {
            StopFolderWatcher(resetFailures: false);
            _watchFailurePath = CurrentFolderPath;
            try
            {
                int generation = _watchGeneration;
                var watcher = new FileSystemWatcher(CurrentFolderPath) {
                    IncludeSubdirectories = recursive,
                    InternalBufferSize = recursive ? RecursiveWatcherBufferBytes : FlatWatcherBufferBytes,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes
                };
                _folderWatcher = watcher;
                void Changed(object? sender, FileSystemEventArgs e)
                {
                    if (Dispatcher.HasShutdownStarted || Interlocked.Exchange(ref _watchNotificationQueued,1) != 0) return;
                    _folderWatchFailures = 0;
                    Dispatcher.BeginInvoke(() => {
                        Interlocked.Exchange(ref _watchNotificationQueued,0);
                        if (generation == _watchGeneration && !_quitting) QueueFolderRefresh();
                    }, DispatcherPriority.Background);
                }
                watcher.Created += Changed; watcher.Deleted += Changed; watcher.Changed += Changed; watcher.Renamed += (s,e) => Changed(s,e);
                watcher.Error += (_, args) =>
                {
                    if (Dispatcher.HasShutdownStarted) return;
                    Dispatcher.BeginInvoke(() => HandleFolderWatcherError(generation, args), DispatcherPriority.Background);
                };
                watcher.EnableRaisingEvents = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                _folderWatcher?.Dispose(); _folderWatcher = null;
                SetStatus("此目录暂不能自动同步，可使用刷新按钮或 F5。", true);
            }
        }
        if (refresh) QueueFolderRefresh();
    }

    internal void HandleFolderWatcherErrorForTest(Exception error) =>
        HandleFolderWatcherError(_watchGeneration, new ErrorEventArgs(error));

    private void HandleFolderWatcherError(int generation, ErrorEventArgs args)
    {
        if (Dispatcher.HasShutdownStarted || generation != _watchGeneration || _quitting) return;
        var error = args.GetException();
        if (error is InternalBufferOverflowException)
        {
            // Events were dropped but the folder is still watchable: one debounced
            // refresh resynchronises the listing without rebuilding the watcher.
            QueueFolderRefresh();
            return;
        }
        if (++_folderWatchFailures > FolderWatchFailureLimit)
        {
            StopFolderWatcher(resetFailures: false);
            SetStatus("文件夹自动同步已停止，请点击刷新或按 F5 手动更新。", true);
            return;
        }
        // Tear down the failed watcher so the scheduled retry actually builds a fresh one,
        // while keeping the failure counter for the current folder.
        StopFolderWatcher(resetFailures: false);
        ScheduleFolderWatcherRetry(_watchGeneration);
    }

    private void ScheduleFolderWatcherRetry(int generation)
    {
        _retryGeneration = generation;
        if (_folderWatchRetry == null)
        {
            _folderWatchRetry = new DispatcherTimer(DispatcherPriority.Background);
            _folderWatchRetry.Tick += (_, _) =>
            {
                _folderWatchRetry?.Stop();
                if (_retryGeneration == _watchGeneration && !_quitting) UpdateFolderWatcher(refresh: true);
            };
        }
        // Exponential backoff: a device that keeps failing must not spin rebuild loops.
        double delay = Math.Min(8000, 500 * Math.Pow(2, Math.Max(0, _folderWatchFailures - 1)));
        _folderWatchRetry.Interval = TimeSpan.FromMilliseconds(delay);
        _folderWatchRetry.Start();
    }

    private void QueueFolderRefresh()
    {
        _liveDirty = true;
        _folderRefreshTimer?.Start(); // Do not reset: continuous writes must not postpone updates forever.
    }

    private async Task RefreshLiveFolderAsync()
    {
        if (!_liveDirty) { _folderRefreshTimer?.Stop(); return; }
        if (_liveBusy || _folderLoading || _dragging || _dragEntry != null || _movingPanel) return;
        if (!LiveFolderUpdatesEnabled || !IsVisible || !IsFilesPage || CurrentFolderPath == null || _quitting) { StopFolderWatcher(); return; }
        _liveDirty = false; _liveBusy = true;
        int generation = _watchGeneration;
        string root = CurrentFolderPath, query = SearchBox.Text.Trim();
        using var cancellation = new CancellationTokenSource();
        _liveRefreshCancellation = cancellation;
        var token = cancellation.Token;
        bool Current() => !token.IsCancellationRequested && generation == _watchGeneration && CurrentFolderPath == root && SearchBox.Text.Trim() == query && IsVisible && IsFilesPage && !_quitting;
        var scroll = VisualChildren(FolderList).OfType<ScrollViewer>().FirstOrDefault();
        double offset = scroll?.VerticalOffset ?? 0;
        try
        {
            var items = await FolderBrowserService.LoadAsync(root, token);
            if (!Current()) return;
            ImageLoader.InvalidateThumbnails();
            _folderEntries = items.Select(item => {
                var view = MakeView(item.Path,item.Name,"",false,item.IsDirectory ? "›" : "",item.IsDirectory);
                view.Subtitle = item.IsDirectory ? "文件夹 · 点击进入" : FormatSize(item.Length);
                if (!item.IsDirectory && item.LastModified.HasValue) view.Subtitle += "  ·  " + item.LastModified.Value.ToString("yyyy-MM-dd HH:mm");
                return view;
            }).ToList();
            _folderFailed = false;
            if (query.Length > 0)
            {
                _keepFolderResultsDuringRefresh = true;
                CancelRecursiveFolderSearch(); ApplyFolderFilters();
                await _recursiveSearchTask;
            }
            else { ApplyFolderFilters(); SetStatus($"{items.Count} 个项目 · 已同步文件夹变化"); }
            if (!Current()) return;
            LiveFolderRefreshCount++;
            _ = Dispatcher.BeginInvoke(() => { if (Current()) scroll?.ScrollToVerticalOffset(offset); },DispatcherPriority.Loaded);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            if (!Current()) return;
            CancelRecursiveFolderSearch(); _folderEntries.Clear(); _folderFailed = true; ApplyFolderFilters();
            FolderEmptyText.Text = "此文件夹已删除、移动或暂时无法访问。\n可返回上一级，或点击刷新重试。";
            SetStatus("文件夹不可访问：" + ex.Message,true);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Error("live-folder-refresh", ex);
        }
        finally
        {
            _keepFolderResultsDuringRefresh = false; _liveBusy = false;
            if (ReferenceEquals(_liveRefreshCancellation,cancellation)) _liveRefreshCancellation = null;
            // 本轮已处理完且没有新的变更时立即停表，避免空闲期每 400ms 空转。
            if (!_liveDirty) _folderRefreshTimer?.Stop();
        }
    }
}
