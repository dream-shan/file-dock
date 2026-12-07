using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using FileDockDemo.Features.WindowPinning;
using Microsoft.Win32.SafeHandles;

namespace FileDockDemo;

public partial class MainWindow
{
    private bool SelectingAppShortcutTarget => _windowPicker != null && ActiveModuleDialog is AppShortcutCatalogDialog;

    private void PickAppShortcutTarget(Action<string, string> selected, Action cancelled) =>
        PickShortcutWindow((name,path,_) => selected(name,path), cancelled, "点击要登记的软件窗口 · Esc 取消");

    private void PickMenuWindow(Action<string,string,IntPtr> selected, Action cancelled) =>
        PickShortcutWindow(selected, cancelled, "点击要读取菜单的软件窗口 · Esc 取消");

    private void PickShortcutWindow(Action<string,string,IntPtr> selected, Action cancelled, string prompt)
    {
        var dialog = ActiveModuleDialog;
        if (dialog == null || !IsVisible || _windowPicker != null || _exitSaving || _quitting ||
            _dragging || _movingPanel || MemoryPaused || UpdateCaptureVisibility())
        {
            cancelled();
            return;
        }

        var focus = Keyboard.FocusedElement as UIElement;
        WindowPicker? picker = null;

        void Complete(IntPtr window)
        {
            if (!ReferenceEquals(_windowPicker, picker)) return;
            _windowPicker = null;
            if (_quitting || _exitSaving || Dispatcher.HasShutdownStarted ||
                !ReferenceEquals(ActiveModuleDialog, dialog)) return;

            // WindowPicker first hides its overlay, then resolves the window under the cursor.
            // Read the target before showing the dock, which may occupy that same location.
            var identity = AppShortcutTarget.Read(window);
            if (IsDock2Active && !App.IsSelfTest)
            {
                if (_dockDialogWindow != null)
                {
                    if (!_dockDialogWindow.IsVisible) _dockDialogWindow.Show();
                    _dockDialogWindow.Activate();
                }
                if (focus is { IsVisible: true, IsEnabled: true }) focus.Focus();
                else dialog.FocusInitial();
            }
            else
            {
                ShowPanel(activate: true, reposition: false);
                if (IsVisible)
                {
                    if (focus is { IsVisible: true, IsEnabled: true }) focus.Focus();
                    else dialog.FocusInitial();
                }
                else QueueDockRaise();
            }

            if (identity is { } app) selected(app.Name, app.Path, window);
            else if (window != IntPtr.Zero && dialog is AppShortcutCatalogDialog catalog)
            {
                catalog.ReportUnreadableWindow();
            }
            else cancelled();
        }

        picker = new WindowPicker(Complete);
        if (picker.Content is TextBlock hint) hint.Text = prompt;
        _windowPicker = picker;
        picker.Closed += (_, _) =>
        {
            // The selected-window callback runs just after Close. A delayed cancel
            // gives it the first chance to finish without revealing the dock early.
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () => Complete(IntPtr.Zero));
        };

        try
        {
            if (IsDock2Active && !App.IsSelfTest)
                _dockDialogWindow?.Hide();
            else
                CollapsePanelCore(manual: false);
            _dock?.Hide();
            picker.Show();
        }
        catch (InvalidOperationException)
        {
            picker.Close();
            Complete(IntPtr.Zero);
        }
    }
}

internal static class AppShortcutTarget
{
    internal static string? PackageWindowId(IntPtr window)
    {
        if (window == IntPtr.Zero) return null;
        uint thread = PinNative.GetWindowThreadProcessId(window, out uint pid);
        if (thread == 0 || pid == 0) return null;
        using var process = OpenProcess(0x1000, false, pid);
        if (process.IsInvalid) return null;

        uint length = 0;
        const int insufficientBuffer = 122;
        if (GetApplicationUserModelId(process, ref length, null) != insufficientBuffer || length is 0 or > 1024)
            return null;
        var id = new StringBuilder((int)length);
        if (GetApplicationUserModelId(process, ref length, id) != 0 ||
            PinNative.GetWindowThreadProcessId(window, out uint current) != thread || current != pid) return null;
        string value = id.ToString();
        return value.Contains('!') ? value : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetApplicationUserModelId(SafeProcessHandle process, ref uint length, StringBuilder? id);

    internal static (string Name, string Path)? Read(IntPtr window)
    {
        if (window == IntPtr.Zero || !PinNative.IsWindowVisible(window) ||
            new PinNative().Inspect(window) is not { } target) return null;

        string? executable = QueryProcessImagePath(target.Process);
        if (executable == null) return null;
        if (PinNative.GetWindowThreadProcessId(window, out uint current) != target.Thread ||
            current != target.Process || !PinNative.IsWindowVisible(window)) return null;

        if (!Path.IsPathFullyQualified(executable)) return null;
        string name = Path.GetFileNameWithoutExtension(executable);
        // Hosted Store windows can share this frame process across unrelated apps.
        if (string.IsNullOrWhiteSpace(name) || target.ClassName == "ApplicationFrameWindow" &&
            string.Equals(name, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase)) return null;
        return (name, executable);
    }

    // Lightweight foreground image lookup for the low-level keyboard hook / foreground
    // prewarm path: never calls GetWindowText (cross-process WM_GETTEXT), which can stall
    // on briefly hung windows and trigger Windows' LowLevelHooksTimeout silent unhook.
    internal static string? ReadImagePathFast(IntPtr window, uint expectedProcess, uint expectedThread)
    {
        if (window == IntPtr.Zero || expectedProcess == 0 || expectedThread == 0 || !PinNative.IsWindowVisible(window))
            return null;
        string? executable = QueryProcessImagePath(expectedProcess);
        if (executable == null) return null;
        if (PinNative.GetWindowThreadProcessId(window, out uint current) != expectedThread ||
            current != expectedProcess || !PinNative.IsWindowVisible(window)) return null;
        if (!Path.IsPathFullyQualified(executable)) return null;
        string name = Path.GetFileNameWithoutExtension(executable);
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (string.Equals(name, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
        {
            var className = new StringBuilder(64);
            if (GetClassName(window, className, className.Capacity) > 0 &&
                string.Equals(className.ToString(), "ApplicationFrameWindow", StringComparison.Ordinal))
                return null;
        }
        return executable;
    }

    private static string? QueryProcessImagePath(uint processId)
    {
        using var process = OpenProcess(0x1000, false, processId); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process.IsInvalid) return null;
        int capacity = 512;
        while (capacity <= 32768)
        {
            var path = new StringBuilder(capacity);
            uint length = (uint)path.Capacity;
            if (QueryFullProcessImageName(process, 0, path, ref length))
                return path.ToString(0, (int)length);
            if (Marshal.GetLastWin32Error() != 122 || capacity == 32768) return null;
            capacity = Math.Min(capacity * 4, 32768);
        }
        return null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(
        SafeProcessHandle process, uint flags, StringBuilder imageName, ref uint length);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW")]
    private static extern int GetClassName(IntPtr window, StringBuilder className, int maxCount);
}
