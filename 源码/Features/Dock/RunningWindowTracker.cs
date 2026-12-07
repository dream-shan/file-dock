using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Media;

namespace FileDockDemo.Features.DockShell;

internal sealed record RunningWindowInfo(
    IntPtr Handle,
    uint ProcessId,
    string Title,
    string ExecutablePath,
    string AppKey,
    bool IsMinimized);

internal sealed record RunningAppGroup(
    string AppKey,
    string DisplayName,
    string ExecutablePath,
    IReadOnlyList<RunningWindowInfo> Windows,
    ImageSource? Icon);

internal sealed class RunningWindowTracker
{
    internal const int MaxIconCacheSize = 128;
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, ImageSource? Icon)>> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Key, ImageSource? Icon)> _iconLru = new();
    private readonly Dictionary<uint, string?> _pidPathCache = new();
    private long _lastScanTick;
    private volatile IReadOnlyList<RunningAppGroup> _cached = Array.Empty<RunningAppGroup>();

    internal IReadOnlyList<RunningAppGroup> CachedSnapshot => _cached;

    private bool TryGetIconLocked(string key, out ImageSource? icon)
    {
        if (_iconCache.TryGetValue(key, out var node))
        {
            _iconLru.Remove(node);
            _iconLru.AddFirst(node);
            icon = node.Value.Icon;
            return true;
        }
        icon = null;
        return false;
    }

    private void PutIconLocked(string key, ImageSource? icon)
    {
        if (_iconCache.TryGetValue(key, out var existing))
        {
            _iconLru.Remove(existing);
            existing.Value = (key, icon);
            _iconLru.AddFirst(existing);
            return;
        }
        while (_iconCache.Count >= MaxIconCacheSize && _iconLru.Last is { } oldest)
        {
            _iconLru.RemoveLast();
            _iconCache.Remove(oldest.Value.Key);
        }
        var node = new LinkedListNode<(string Key, ImageSource? Icon)>((key, icon));
        _iconLru.AddFirst(node);
        _iconCache[key] = node;
    }

    private static string BuildAppIconKey(string? path, string? appId)
    {
        if (!string.IsNullOrWhiteSpace(appId)) return "appid:" + appId.Trim();
        if (!string.IsNullOrWhiteSpace(path)) return NormalizeAppKey(path);
        return "";
    }

    internal ImageSource? TryGetCachedIcon(string? path) => TryGetCachedAppIcon(path, null);

    internal ImageSource? TryGetCachedAppIcon(string? path, string? appId)
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                string pk = NormalizeAppKey(path);
                if (pk.Length > 0 && TryGetIconLocked(pk, out var byPath) && byPath != null)
                    return byPath;
            }
            string key = BuildAppIconKey(path, appId);
            if (key.Length > 0 && TryGetIconLocked(key, out var cached) && cached != null)
                return cached;
            return null;
        }
    }

    internal void CacheAppIcon(string? path, string? appId, ImageSource? icon)
    {
        if (icon == null) return;
        lock (_gate)
        {
            string key = BuildAppIconKey(path, appId);
            if (key.Length > 0) PutIconLocked(key, icon);
            if (!string.IsNullOrWhiteSpace(path))
            {
                string pk = NormalizeAppKey(path);
                if (pk.Length > 0) PutIconLocked(pk, icon);
            }
        }
    }

    internal ImageSource? GetOrExtractFileIcon(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string key = NormalizeAppKey(path);
        lock (_gate)
        {
            if (TryGetIconLocked(key, out var cached)) return cached;
        }
        var icon = DockNative.ExtractFileIcon(path, large: true);
        lock (_gate)
        {
            PutIconLocked(key, icon);
        }
        return icon;
    }

    internal void TrimCache()
    {
        lock (_gate)
        {
            // Keep app icons warm so next click appears instantaneously without SHGetFileInfoW/SendMessageTimeout.
            if (_pidPathCache.Count > 64) _pidPathCache.Clear();
        }
    }

    internal IReadOnlyList<RunningAppGroup> Snapshot(bool force = false)
    {
        long now = Environment.TickCount64;
        if (!force && now - System.Threading.Volatile.Read(ref _lastScanTick) < 400 && _cached.Count > 0)
            return _cached;
        System.Threading.Volatile.Write(ref _lastScanTick, now);

        var selfPid = (uint)Environment.ProcessId;
        var shellWnd = DockNative.GetShellWindow();
        var grouped = new Dictionary<string, List<RunningWindowInfo>>(StringComparer.OrdinalIgnoreCase);
        var activePids = new HashSet<uint>();

        DockNative.EnumWindows((hwnd, _) =>
        {
            if (hwnd == IntPtr.Zero || hwnd == shellWnd) return true;
            if (!DockNative.IsWindowVisible(hwnd)) return true;
            if (DockNative.GetWindow(hwnd, 4) != IntPtr.Zero) return true; // GW_OWNER != 0 (owned popup)

            long exStyle;
            try { exStyle = NativeMethods.GetExtendedWindowStyle(hwnd); }
            catch { return true; }
            if ((exStyle & 0x00000080L) != 0 && (exStyle & 0x00040000L) == 0) return true; // WS_EX_TOOLWINDOW without APPWINDOW
            if (DockNative.IsCloaked(hwnd)) return true;

            DockNative.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == selfPid) return true;

            string title = DockNative.GetWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title)) return true;

            string cls = DockNative.GetWindowClass(hwnd);
            if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
                or "Windows.UI.Core.CoreWindow" || (cls == "ApplicationFrameWindow" && title == "Program Manager"))
                return true;

            activePids.Add(pid);
            string? exePath;
            bool foundPid;
            lock (_gate) { foundPid = _pidPathCache.TryGetValue(pid, out exePath); }
            if (!foundPid)
            {
                exePath = DockNative.TryGetProcessPath(pid);
                lock (_gate) { _pidPathCache[pid] = exePath; }
            }
            if (string.IsNullOrWhiteSpace(exePath)) return true;

            string fileName = Path.GetFileName(exePath);
            if (fileName.Equals("TextInputHost.exe", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("SearchHost.exe", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("StartMenuExperienceHost.exe", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("ShellExperienceHost.exe", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("LockApp.exe", StringComparison.OrdinalIgnoreCase))
                return true;

            string appKey = NormalizeAppKey(exePath);
            var info = new RunningWindowInfo(hwnd, pid, title, exePath, appKey, DockNative.IsIconic(hwnd));
            if (!grouped.TryGetValue(appKey, out var list))
            {
                list = [];
                grouped[appKey] = list;
            }
            list.Add(info);
            return true;
        }, IntPtr.Zero);

        lock (_gate)
        {
            foreach (var stale in _pidPathCache.Keys.Where(p => !activePids.Contains(p)).ToArray())
                _pidPathCache.Remove(stale);
        }

        var result = new List<RunningAppGroup>(grouped.Count);
        foreach (var pair in grouped)
        {
            var first = pair.Value[0];
            string displayName = Path.GetFileNameWithoutExtension(first.ExecutablePath);
            ImageSource? icon;
            bool hasIcon;
            lock (_gate) { hasIcon = TryGetIconLocked(pair.Key, out icon); }
            if (!hasIcon)
            {
                icon = DockNative.ExtractWindowIcon(first.Handle, first.ExecutablePath);
                lock (_gate) { PutIconLocked(pair.Key, icon); }
            }
            result.Add(new RunningAppGroup(pair.Key, displayName, first.ExecutablePath, pair.Value, icon));
        }

        _cached = result;
        return result;
    }

    internal static string NormalizeAppKey(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            if (Path.GetExtension(full).Equals(".lnk", StringComparison.OrdinalIgnoreCase) &&
                ApplicationCatalog.ResolveShortcutTargetCached(full) is string resolved &&
                !string.IsNullOrWhiteSpace(resolved))
            {
                full = Path.GetFullPath(resolved);
            }
            return full.ToUpperInvariant();
        }
        catch { return path.Trim().ToUpperInvariant(); }
    }
}
