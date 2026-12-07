using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using FileDockDemo.Features.ControlCenter;
using FileDockDemo.Features.DockShell;
using FileDockDemo.Features.Planner;
using FileDockDemo.Features.WindowPinning;

namespace FileDockDemo;

public partial class MainWindow
{
    private DockShellController? _dockShell;
    private bool _dockPopoverPerfActive;

    internal DockShellController? DockShell => _dockShell;
    internal bool IsDock2Active => _dockShell is { IsActive: true };
    internal bool IsQuitting => _quitting;
    internal bool IsInDialogScope => _inDialog;

    internal WindowPinningModule? WindowPinningService => _windowPinning;
    internal FrameworkElement? ToolsViewElement => _toolsView?.View;
    internal ApplicationsView? ApplicationsViewInstance => _applicationsView;
    internal ControlCenterView? ControlCenterInstance => _controlCenter;
    internal ShortcutRegistry? ShortcutRegistryService => _shortcuts;

    internal async void StartHeadlessForDock2()
    {
        if (_quitting) return;
        // Create the native HWND for hotkeys/WndProc without showing or rendering the legacy WPF panel surface!
        _ = new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle();
        await InitializeFirstRunPinsIfNeededAsync();
        InitializeDock2();
        _ = LoadKindsAsync(State.Pins.Select(p => p.Path).ToArray());
        UpdatePerformanceActivity();
    }

    private async Task InitializeFirstRunPinsIfNeededAsync()
    {
        if (App.IsSelfTest) return;
        if (State.Pins.Count == 0 && !System.IO.File.Exists(System.IO.Path.Combine(_dataDirectory, "initialized")))
        {
            try
            {
                AddPins(new[] { AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) });
                await _pinOperations;
                if (!_saveFailed)
                {
                    System.IO.Directory.CreateDirectory(_dataDirectory);
                    System.IO.File.WriteAllText(System.IO.Path.Combine(_dataDirectory, "initialized"), "1");
                }
            }
            catch (Exception ex) { DiagnosticLog.Error("startup-init-marker", ex); }
        }
    }

    private void InitializeDock2()
    {
        if (_dockShell != null) return;
        _dockShell = new DockShellController(this);
        if (State.Dock.Enabled)
            _dockShell.Start();
    }

    internal MessageBoxResult ShowPrompt(string message, string caption, MessageBoxButton buttons, MessageBoxImage icon, MessageBoxResult defaultResult) =>
        IsVisible
            ? MessageBox.Show(this, message, caption, buttons, icon, defaultResult)
            : MessageBox.Show(message, caption, buttons, icon, defaultResult);

    internal void StartDock2ForSelfTest()
    {
        State.Dock.Enabled = true;
        _dockShell ??= new DockShellController(this);
        _dockShell.Start();
    }

    internal void SetDockPopoverPerformanceActive(bool active)
    {
        if (_dockPopoverPerfActive == active) return;
        _dockPopoverPerfActive = active;
        UpdatePerformanceActivity();
    }

    internal void TriggerPickPinWindow() => PickPinWindow();
    internal void TriggerScreenshot() => RunScreenshot();
    internal void TriggerUnpinAllWindows() => UnpinAllWindows();
    internal void OpenAppShortcutCatalogDialog()
    {
        if (!IsVisible && !IsDock2Active) ExpandPanel();
        OpenAppShortcutCatalog();
    }
    internal void OpenShortcutSettingsFromDock(string? action = null)
    {
        if (_shortcuts == null || _exitSaving) return;
        OpenModuleDialog(new ShortcutSettingsView(this, _shortcuts, ChangeShortcutAsync, action, OpenAppShortcutCatalog));
    }
    internal void OpenAddApplicationsDialogFromDock() => AddApplicationsDialog();
    internal void OpenAddFolderDialogFromDock() => AddFolderDialog();
    internal void OpenAddFilesDialogFromDock() => AddFilesDialog();
    internal void RemovePinById(string pinId) =>
        QueuePinOperation(async () =>
        {
            if (await SavePinsAsync(pins => pins.RemoveAll(p => p.Id == pinId)))
                _dockShell?.QueueDockRefresh();
        });

    internal void NotifyToolsShown(bool shown)
    {
        if (shown) _toolsView?.OnShown();
        else _toolsView?.OnHidden();
    }

    internal void NotifyPlannerShown(bool shown)
    {
        if (shown) _plannerModule.OnShown();
        else _plannerModule.OnHidden();
    }

    internal async Task<bool> CommitPlansChangeAsync(Action<List<PlanItem>> change)
    {
        bool saved = await _saves.CommitAsync(
            candidate => change(candidate.Plans),
            candidate => State.Plans = candidate.Plans);
        if (saved)
        {
            Planner.Render();
            _dockShell?.QueueDockRefresh();
        }
        return saved;
    }

    internal void OpenFilePreviewDirect(string path, string[] siblingPaths)
    {
        if (_quitting || _exitSaving || string.IsNullOrWhiteSpace(path)) return;
        string[] paths = siblingPaths.Length > 0 ? siblingPaths : [path];
        int index = Array.FindIndex(paths, p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        if (index < 0) { paths = [path]; index = 0; }
        var viewer = _filePreview ??= CreateFilePreviewWindow();
        int cur = index;
        void ShowIdx()
        {
            viewer.SetFileNavigation(cur, paths.Length, offset =>
            {
                int next = cur + offset;
                if (next < 0 || next >= paths.Length) return;
                cur = next;
                ShowIdx();
            });
            _ = viewer.ShowFileAsync(paths[cur]);
        }
        ShowIdx();
        if (!viewer.IsVisible) viewer.Show();
        if (viewer.WindowState == WindowState.Minimized) viewer.WindowState = WindowState.Normal;
        viewer.Activate();
    }

    private void DisposeDock2()
    {
        _dockShell?.Dispose();
        _dockShell = null;
    }
}
