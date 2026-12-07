using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace FileDockDemo;

internal static partial class NativeMethods
{
    [DllImport("user32.dll", SetLastError = true)] internal static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
    [DllImport("user32.dll", SetLastError = true)] internal static extern bool GetWindowDisplayAffinity(IntPtr window, out uint affinity);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out WindowRect rect);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    private struct WindowRect { public int Left, Top, Right, Bottom; }
    internal delegate IntPtr CaptureKeyCallback(int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll", SetLastError = true)] internal static extern IntPtr SetWindowsHookEx(int id, CaptureKeyCallback callback, IntPtr module, uint thread);
    [DllImport("user32.dll")] internal static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] internal static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr GetModuleHandle(string? name);
    [DllImport("dwmapi.dll")] internal static extern int DwmFlush();

    internal static bool IsCaptureShortcut(int key, bool allowBareF1, out uint modifiers)
    {
        // Read only modifiers, whose earlier events have already updated the
        // asynchronous state. The current key comes from the hook payload.
        modifiers=0;
        if (key is not (0x2C or 0x53 or 0x70)) return false;
        bool win = GetAsyncKeyState(0x5B) < 0 || GetAsyncKeyState(0x5C) < 0;
        bool shift = GetAsyncKeyState(0x10) < 0;
        bool alt = GetAsyncKeyState(0x12) < 0;
        bool ctrl = GetAsyncKeyState(0x11) < 0;
        modifiers=(win?8u:0)|(shift?4u:0)|(ctrl?2u:0)|(alt?1u:0);
        return key == 0x2C || (key == 0x53 && win && shift)
            || (key == 0x70 && !win && !alt && !shift && (allowBareF1 || ctrl)); // Snipaste F1 / Ctrl+F1.
    }

    internal static bool IsCaptureSurface(IntPtr window)
    {
        if (window == IntPtr.Zero || !IsWindowVisible(window) || IsIconic(window) || GetAncestor(window, 2) != window) return false;
        if (!GetWindowRect(window, out var rect)) return false;
        var screen = System.Windows.Forms.Screen.FromHandle(window).Bounds;
        if (rect.Right - rect.Left < screen.Width * 0.9 || rect.Bottom - rect.Top < screen.Height * 0.9) return false;
        GetWindowThreadProcessId(window, out uint pid);
        try
        {
            using var process = Process.GetProcessById((int)pid);
            if (process.ProcessName.Equals("Snipaste", StringComparison.OrdinalIgnoreCase))
            {
                var title = new StringBuilder(256); GetWindowText(window, title, title.Capacity);
                return title.ToString().Equals("Snipper - Snipaste", StringComparison.OrdinalIgnoreCase);
            }
            return process.ProcessName.Equals("ScreenClippingHost", StringComparison.OrdinalIgnoreCase)
                || process.ProcessName.Equals("SnippingTool", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }
}

public partial class MainWindow
{
    private IntPtr _captureHook;
    private NativeMethods.WinEventCallback? _captureCallback;
    private readonly HashSet<IntPtr> _captureSurfaces = new();
    private bool _captureActive;
    private DispatcherTimer? _captureRecovery;
    private IntPtr _captureKeyHook;
    private NativeMethods.CaptureKeyCallback? _captureKeyCallback;
    private long _capturePendingUntil;
    private long _snipasteCheckedAt;
    private int _snipasteChecking;
    private volatile bool _snipasteRunning;

    // Plain F1 only belongs to Snipaste. Probe process existence off the hook thread
    // so WH_KEYBOARD_LL never blocks on Process.GetProcessesByName.
    private void QueueSnipasteCheck()
    {
        long now = Environment.TickCount64;
        if (now - System.Threading.Volatile.Read(ref _snipasteCheckedAt) < 5000) return;
        if (System.Threading.Interlocked.Exchange(ref _snipasteChecking, 1) != 0) return;
        System.Threading.Volatile.Write(ref _snipasteCheckedAt, now);
        System.Threading.ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                var running = Process.GetProcessesByName("Snipaste");
                try { _snipasteRunning = running.Length > 0; }
                finally { foreach (var process in running) process.Dispose(); }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                or NotSupportedException) { _snipasteRunning = false; }
            finally
            {
                System.Threading.Interlocked.Exchange(ref _snipasteChecking, 0);
            }
        });
    }

    private void WatchCaptureWindows()
    {
        QueueSnipasteCheck();
        _captureRecovery = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _captureRecovery.Tick += (_, _) => UpdateCaptureVisibility();
        _captureKeyCallback = (code, message, data) =>
        {
            if (!_quitting && !_exitSaving && _appMappings.Handle(code, message, data)) return (IntPtr)1;
            if (code >= 0 && (message == (IntPtr)0x100 || message == (IntPtr)0x104) && !_quitting &&
                !AppMappingRuntime.IsMappingInput(data))
            {
                int key = Marshal.ReadInt32(data);
                if (key == 0x1B)
                {
                    if (_capturePendingUntil > 0 || _captureActive)
                        Dispatcher.BeginInvoke(CancelCaptureShortcutPending, DispatcherPriority.Send);
                }
                else if (key is 0x2C or 0x53 or 0x70)
                {
                    bool allowBareF1 = false;
                    if (key == 0x70)
                    {
                        allowBareF1 = _snipasteRunning;
                        QueueSnipasteCheck();
                    }
                    if (NativeMethods.IsCaptureShortcut(key, allowBareF1, out uint modifiers) &&
                        _shortcuts?.MatchesRegistered(ShortcutCatalog.Screenshot, modifiers, key) != true)
                    {
                        uint capturedModifiers = modifiers;
                        int capturedKey = key;
                        // Defer all WPF state/visual-tree checks and dock hiding off WH_KEYBOARD_LL
                        // so the hook callback never risks LowLevelHooksTimeout silent unhooking.
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (_quitting || ActiveModuleDialog is ShortcutSettingsView { Recording: true }) return;
                            if (IsActive && MatchesFilePreviewShortcut(capturedModifiers, capturedKey) && FocusedPreviewFile() != null) return;
                            BeginCaptureShortcut();
                        }, DispatcherPriority.Send);
                    }
                }
            }
            return NativeMethods.CallNextHookEx(_captureKeyHook, code, message, data);
        };
        _captureKeyHook = NativeMethods.SetWindowsHookEx(13, _captureKeyCallback, NativeMethods.GetModuleHandle(null), 0);
        if (_captureKeyHook == IntPtr.Zero) SetStatus("键盘监听未启动，本次运行的前台映射不可用。使用外部截图工具前请先收起文件坞。", true);

        // The low-level hook must answer mapping lookups from cache, so the foreground
        // executable is resolved from the existing EVENT_SYSTEM_FOREGROUND callback
        // (see PrewarmMappingForeground), where a slow process query cannot unhook us.
        _captureCallback = (_, eventType, window, objectId, childId, _, _) =>
        {
            if (objectId != 0 || childId != 0 || window == IntPtr.Zero) return;
            if (eventType == 0x8002 && !NativeMethods.IsCaptureSurface(window)) return;
            if (eventType == 0x8003 && !_captureActive) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (_quitting) return;
                if (eventType == 0x8002 && NativeMethods.IsCaptureSurface(window)) _captureSurfaces.Add(window);
                if (eventType == 0x8003) _captureSurfaces.Remove(window);
                UpdateCaptureVisibility();
            }, DispatcherPriority.Normal);
        };
        _captureHook = NativeMethods.SetWinEventHook(0x8002, 0x8003, IntPtr.Zero, _captureCallback, 0, 0, 2);
    }

    // Runs from the EVENT_SYSTEM_FOREGROUND callback on the UI thread. Resolving the
    // executable here keeps the process query out of the low-level keyboard hook.
    internal void PrewarmMappingForeground()
    {
        if (_quitting) return;
        _appMappings.PrewarmForeground();
        QueueSnipasteCheck();
    }

    internal void BeginCaptureShortcut()
    {
        if (_ownScreenshotActive || _quitting || (_dock == null && !IsDock2Active) || _captureActive) return;
        _capturePendingUntil = Environment.TickCount64 + 1500;
        _captureActive = true;
        RecordDiagnosticState("capture-shortcut");
        HoldCaptureInteraction();
        _dock?.Hide();
        _dockShell?.SetCaptureHidden(true);
        _captureRecovery?.Start();
    }

    internal bool UpdateCaptureVisibility()
    {
        if (_ownScreenshotActive) return true;
        _captureSurfaces.RemoveWhere(w => !NativeMethods.IsCaptureSurface(w));
        var foreground = NativeMethods.GetForegroundWindow();
        if (NativeMethods.IsCaptureSurface(foreground)) _captureSurfaces.Add(foreground);
        if (_captureSurfaces.Count > 0) _capturePendingUntil = 0;
        bool active = _captureSurfaces.Count > 0 || Environment.TickCount64 < _capturePendingUntil;
        bool wasActive = _captureActive;
        _captureActive = active;
        if (active != wasActive) RecordDiagnosticState("capture-state-changed");
        if (active) { HoldCaptureInteraction(); _dock?.Hide(); _dockShell?.SetCaptureHidden(true); _captureRecovery?.Start(); }
        else { RestoreCaptureInteraction(); _dockShell?.SetCaptureHidden(false); _captureRecovery?.Stop(); if (wasActive) { if (_isCollapsed) QueueDockRaise(); QueueDesktopPresence(); } }
        return active;
    }
}
