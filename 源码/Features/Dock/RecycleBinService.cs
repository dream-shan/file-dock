using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FileDockDemo.Features.DockShell;

internal readonly record struct RecycleBinInfo(long ItemCount, long TotalBytes)
{
    internal bool IsEmpty => ItemCount <= 0;

    internal string FormatSummary()
    {
        if (ItemCount <= 0) return "回收站为空";
        return $"{ItemCount} 项 · {FormatBytes(TotalBytes)}";
    }

    internal static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.0} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):0.00} GB";
    }
}

internal static class RecycleBinService
{
    internal static RecycleBinInfo Query()
    {
        try
        {
            var info = new DockNative.SHQUERYRBINFO { cbSize = Marshal.SizeOf<DockNative.SHQUERYRBINFO>() };
            if (DockNative.SHQueryRecycleBinW(null, ref info) == 0)
                return new RecycleBinInfo(Math.Max(0, info.i64NumItems), Math.Max(0, info.i64Size));
        }
        catch { }
        return new RecycleBinInfo(0, 0);
    }

    internal static bool SendToRecycleBin(IEnumerable<string> paths) =>
        DockNative.SendFilesToRecycleBin(paths);

    internal static void OpenRecycleBin()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("explorer.exe", "shell:RecycleBinFolder") { UseShellExecute = true });
        }
        catch { }
    }

    internal static bool EmptyRecycleBin(IntPtr ownerHwnd)
    {
        try
        {
            // SHERB_NOSOUND = 0x00000004 (keep confirmation dialog for safety)
            return DockNative.SHEmptyRecycleBinW(ownerHwnd, null, 0x00000004) == 0;
        }
        catch { return false; }
    }
}
