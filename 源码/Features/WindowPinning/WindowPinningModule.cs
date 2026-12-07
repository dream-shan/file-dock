using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace FileDockDemo.Features.WindowPinning;

internal sealed record PinTarget(IntPtr Handle, uint Process, uint Thread, string ClassName, string Title);

internal interface IPinDesktop
{
    PinTarget? Inspect(IntPtr window);
    bool IsTopmost(IntPtr window);
    bool SetTopmost(IntPtr window, bool value);
    bool IsHung(IntPtr window) => false;
}

// Session records only: never persist HWNDs or window titles.
internal sealed class WindowPinningModule : IDisposable
{
    // Only low-frequency, per-window events are watched. EVENT_OBJECT_STATECHANGE and
    // EVENT_OBJECT_LOCATIONCHANGE fire for the whole desktop many times per second and
    // never identify a pinned window, so they are deliberately not subscribed.
    private const uint EventObjectDestroy = 0x8001;
    private const uint EventObjectNameChange = 0x800C;
    private const uint WineventSkipOwnProcess = 0x0002;

    private readonly IPinDesktop _desktop;
    private readonly Dictionary<IntPtr, PinTarget> _pins = new();
    private readonly Dictionary<uint, string> _processNameCache = new();
    private readonly PinNative.EventCallback _callback;
    private System.Windows.Threading.DispatcherTimer? _nameChangeThrottle;
    private IntPtr _destroyHook, _nameHook;
    private readonly bool _watch;
    internal event Action? Changed;
    // Verification-only observer for the native subscriptions actually installed.
    internal static Action<uint, uint, uint>? HookObserver;
    internal bool Hooked => _destroyHook != IntPtr.Zero || _nameHook != IntPtr.Zero;
    internal WindowPinningModule(IPinDesktop desktop, bool watch = true)
    {
        _desktop = desktop; _watch = watch;
        _callback = (_, evt, hwnd, obj, child, _, _) => {
            if(obj!=0||child!=0)return;
            if(evt==EventObjectDestroy && _pins.Remove(hwnd)) { PruneProcessNameCache(); UpdateHook(); Changed?.Invoke(); }
            else if(evt==EventObjectNameChange && _pins.ContainsKey(hwnd)) QueueNameChangeRefresh();
        };
    }

    internal string ProcessNameFor(uint pid)
    {
        if (_processNameCache.TryGetValue(pid, out var cached)) return cached;
        string name = PinNative.ProcessName(pid);
        _processNameCache[pid] = name;
        return name;
    }

    private void PruneProcessNameCache()
    {
        if (_processNameCache.Count == 0) return;
        var activePids = new HashSet<uint>(_pins.Values.Select(p => p.Process));
        foreach (uint pid in _processNameCache.Keys.Where(p => !activePids.Contains(p)).ToArray())
            _processNameCache.Remove(pid);
    }

    private void QueueNameChangeRefresh()
    {
        if (App.IsSelfTest || System.Windows.Threading.Dispatcher.FromThread(System.Threading.Thread.CurrentThread) == null)
        {
            Refresh();
            return;
        }
        _nameChangeThrottle ??= CreateNameChangeThrottle();
        if (!_nameChangeThrottle.IsEnabled) _nameChangeThrottle.Start();
    }

    private System.Windows.Threading.DispatcherTimer CreateNameChangeThrottle()
    {
        var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        timer.Tick += (_, _) => { timer.Stop(); Refresh(); };
        return timer;
    }
    private void UpdateHook()
    {
        if (_watch && _pins.Count>0)
        {
            if (_destroyHook==IntPtr.Zero)
            {
                HookObserver?.Invoke(EventObjectDestroy,EventObjectDestroy,WineventSkipOwnProcess);
                _destroyHook=PinNative.SetWinEventHook(EventObjectDestroy,EventObjectDestroy,IntPtr.Zero,_callback,0,0,WineventSkipOwnProcess);
            }
            if (_nameHook==IntPtr.Zero)
            {
                HookObserver?.Invoke(EventObjectNameChange,EventObjectNameChange,WineventSkipOwnProcess);
                _nameHook=PinNative.SetWinEventHook(EventObjectNameChange,EventObjectNameChange,IntPtr.Zero,_callback,0,0,WineventSkipOwnProcess);
            }
        }
        if (_pins.Count==0) Unhook();
    }
    private void Unhook()
    {
        _nameChangeThrottle?.Stop();
        if (_destroyHook!=IntPtr.Zero) { PinNative.UnhookWinEvent(_destroyHook); _destroyHook=IntPtr.Zero; }
        if (_nameHook!=IntPtr.Zero) { PinNative.UnhookWinEvent(_nameHook); _nameHook=IntPtr.Zero; }
    }
    internal IReadOnlyList<PinTarget> Items { get { Refresh(); return _pins.Values.ToArray(); } }
    private bool Same(PinTarget saved, PinTarget? current) => current != null &&
        saved.Process == current.Process && saved.Thread == current.Thread && saved.ClassName == current.ClassName;
    internal void Refresh()
    {
        bool changed = false;
        foreach (var pin in _pins.Values.ToArray()) {
            var current=_desktop.Inspect(pin.Handle);
            if (!Same(pin, current) || !_desktop.IsTopmost(pin.Handle))
                changed |= _pins.Remove(pin.Handle);
            else if(current!=null && !_desktop.IsHung(pin.Handle) && current.Title!=pin.Title) {_pins[pin.Handle]=current;changed=true;}
        }
        if (changed) { PruneProcessNameCache(); UpdateHook(); Changed?.Invoke(); }
    }
    internal string Toggle(IntPtr hwnd)
    {
        Refresh();
        if (_pins.ContainsKey(hwnd)) return Remove(hwnd);
        if (_desktop.IsHung(hwnd)) return "此窗口暂时无响应，暂不可置顶。";
        var target = _desktop.Inspect(hwnd);
        if (target == null) return "此窗口不可置顶，请选择普通应用窗口。";
        if (_desktop.IsTopmost(hwnd)) return "此窗口原本已置顶，不由文件坞接管。";
        if (!_desktop.SetTopmost(hwnd, true) || !_desktop.IsTopmost(hwnd))
            return "置顶失败：目标可能受权限限制或已关闭。";
        // Recheck identity before owning a window which may have disappeared during the call.
        if (!Same(target, _desktop.Inspect(hwnd))) return "目标窗口已变化，请重新选择。";
        _pins[hwnd] = target; UpdateHook(); Changed?.Invoke(); return "已置顶：" + target.Title;
    }
    internal string Remove(IntPtr hwnd)
    {
        if (!_pins.TryGetValue(hwnd, out var target)) return "此窗口不在管理列表中。";
        if (!Same(target, _desktop.Inspect(hwnd))) { _pins.Remove(hwnd); UpdateHook(); Changed?.Invoke(); return "窗口已关闭或变化。"; }
        bool hung = _desktop.IsHung(hwnd);
        if (!_desktop.SetTopmost(hwnd, false))
        {
            // The window may have closed between Inspect and SetWindowPos. For the
            // user that is a success, not a permission failure.
            if (!Same(target, _desktop.Inspect(hwnd)))
            {
                _pins.Remove(hwnd); UpdateHook(); Changed?.Invoke();
                return "窗口已关闭，置顶状态已释放。";
            }
            return "取消失败：目标可能受权限限制，请重试。";
        }
        // When the target is hung, SetTopmost posts asynchronously (SWP_ASYNCWINDOWPOS),
        // so WS_EX_TOPMOST is not cleared until the hung thread pumps messages again.
        if (!hung && _desktop.IsTopmost(hwnd))
        {
            if (!Same(target, _desktop.Inspect(hwnd)))
            {
                _pins.Remove(hwnd); UpdateHook(); Changed?.Invoke();
                return "窗口已关闭，置顶状态已释放。";
            }
            return "取消失败：目标可能受权限限制，请重试。";
        }
        _pins.Remove(hwnd); UpdateHook(); Changed?.Invoke();
        return (hung ? "已异步请求取消置顶：" : "已取消置顶：") + target.Title;
    }
    internal int RestoreAll()
    {
        Refresh(); foreach (var hwnd in _pins.Keys.ToArray()) Remove(hwnd); return _pins.Count;
    }
    public void Dispose()
    {
        RestoreAll();
        Unhook();
        _processNameCache.Clear();
        Changed = null;
    }
}

internal sealed class PinNative : IPinDesktop
{
    private readonly bool _allowOwnProcess;
    internal PinNative(bool allowOwnProcess = false) => _allowOwnProcess = allowOwnProcess;
    internal const uint SwpAsyncWindowPos = 0x4000u;
    internal const uint SwpBaseFlags = 0x0010u | 0x0001u | 0x0002u | 0x0200u; // NOACTIVATE | NOSIZE | NOMOVE | NOOWNERZORDER
    internal static uint TopmostFlags(bool isHung) => isHung ? SwpBaseFlags | SwpAsyncWindowPos : SwpBaseFlags;

    public bool IsHung(IntPtr hwnd) => hwnd != IntPtr.Zero && IsHungAppWindow(hwnd);

    public PinTarget? Inspect(IntPtr hwnd)
    {
        // Hidden windows can return later: retain identity so exit cleanup still restores them.
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || GetAncestor(hwnd, 2) != hwnd) return null;
        uint thread = GetWindowThreadProcessId(hwnd, out uint pid);
        if (thread == 0 || (!_allowOwnProcess && pid == Environment.ProcessId)) return null;
        var cls = new StringBuilder(256); GetClassName(hwnd, cls, cls.Capacity);
        string className = cls.ToString();
        if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "#32768") return null;
        // GetWindowText sends WM_GETTEXT to the owning thread and would block on a hung
        // window; retain the window's identity using its class name so Remove/RestoreAll
        // still unpin it instead of mistaking it for closed.
        if (IsHungAppWindow(hwnd)) return new PinTarget(hwnd, pid, thread, className, className);
        var title = new StringBuilder(512); GetWindowText(hwnd, title, title.Capacity);
        return new PinTarget(hwnd, pid, thread, className, title.Length == 0 ? className : title.ToString());
    }
    public bool IsTopmost(IntPtr hwnd) => (GetWindowLongPtr(hwnd, -20).ToInt64() & 8) != 0;
    public bool SetTopmost(IntPtr hwnd, bool value)
    {
        // A hung window would block SetWindowPos until it times out; post the change
        // with SWP_ASYNCWINDOWPOS (0x4000) so the UI thread and exit path stay responsive.
        return SetWindowPos(hwnd, value ? new IntPtr(-1) : new IntPtr(-2), 0, 0, 0, 0, TopmostFlags(IsHungAppWindow(hwnd)));
    }
    internal static string ProcessName(uint pid) { try { using var p = Process.GetProcessById((int)pid); return p.ProcessName; } catch { return "应用已退出"; } }
    internal delegate void EventCallback(IntPtr hook, uint evt, IntPtr hwnd, int obj, int child, uint thread, uint time);
    [DllImport("user32.dll")] internal static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, EventCallback callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] internal static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] internal static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] internal static extern bool IsHungAppWindow(IntPtr hwnd);
    [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] internal static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder text, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int length);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", SetLastError = true)] internal static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [StructLayout(LayoutKind.Sequential)] internal struct ScreenPoint { internal int X, Y; }
    [DllImport("user32.dll")] internal static extern bool GetCursorPos(out ScreenPoint point);
    [DllImport("user32.dll")] internal static extern IntPtr WindowFromPoint(ScreenPoint point);
}
