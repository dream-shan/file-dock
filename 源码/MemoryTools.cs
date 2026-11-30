using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Media;

namespace FileDockDemo;

internal readonly record struct MemoryReading(ulong Used, ulong Total)
{
    internal double? Percent => Total > 0 ? Math.Clamp(Used * 100d / Total, 0, 100) : null;
}

internal static class MemoryPressure
{
    internal static Color ColorFor(double percent, bool dark)
    {
        Color green = dark ? Color.FromRgb(48, 209, 88) : Color.FromRgb(52, 199, 89);
        Color yellow = dark ? Color.FromRgb(255, 159, 10) : Color.FromRgb(255, 149, 0);
        Color red = dark ? Color.FromRgb(255, 69, 58) : Color.FromRgb(255, 59, 48);
        return percent <= 50 ? green : percent < 65 ? Mix(green, yellow, (percent - 50) / 15) : Mix(yellow, red, (percent - 65) / 15);
    }
    internal static Color Mix(Color from, Color to, double t)
    {
        t = Math.Clamp(t, 0, 1);
        byte Lerp(byte a, byte b) => (byte)Math.Round(a + (b - a) * t);
        return Color.FromRgb(Lerp(from.R,to.R), Lerp(from.G,to.G), Lerp(from.B,to.B));
    }
    internal static bool Warning(bool previous, double? value) => value.HasValue && (previous ? value >= 78 : value > 80);
}

internal sealed class MemoryActionGate
{
    internal bool Busy { get; private set; }
    internal bool TryStart() { if (Busy) return false; Busy = true; return true; }
    internal void Complete() { Busy = false; }
}

internal readonly record struct MemoryCleanupResult(MemoryReading Before, MemoryReading After, int Trimmed, int Skipped);

/// <summary>整轮整理中复用的身份与缓冲区，避免为每个进程重复查询与分配。</summary>
internal sealed class TrimContext
{
    internal string? CurrentSid { get; private set; }
    internal string WindowsPrefix { get; private set; } = "";
    internal int CurrentSession { get; private set; } = -1;
    internal StringBuilder Path { get; } = new(32768);

    internal static TrimContext Create()
    {
        var context = new TrimContext();
        try
        {
            using var current = WindowsIdentity.GetCurrent();
            context.CurrentSid = current.User?.Value;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException) { }
        try { context.WindowsPrefix = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\"; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException) { }
        try
        {
            using var own = Process.GetCurrentProcess();
            context.CurrentSession = own.SessionId;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        return context;
    }
}

internal static class MemoryTools
{
    internal static MemoryReading Read()
    {
        var data = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref data) || data.Total == 0 || data.Available > data.Total) return default;
        return new(data.Total - data.Available, data.Total);
    }
    internal static uint ForegroundPid()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out uint pid); return pid;
    }
    internal static bool Eligible(int pid, int session, int currentSession, bool sameUser, bool elevated, bool critical, bool systemImage, uint protectedPid, uint foregroundPid) =>
        pid > 4 && pid != Environment.ProcessId && (uint)pid != protectedPid && (uint)pid != foregroundPid &&
        session == currentSession && sameUser && !elevated && !critical && !systemImage;

    internal static bool TryTrim(int pid, uint protectedPid, TrimContext? context = null)
    {
        if (pid <= 4 || pid == Environment.ProcessId || (uint)pid == protectedPid || (uint)pid == ForegroundPid()) return false;
        context ??= TrimContext.Create();
        IntPtr process = OpenProcess(0x1100, false, pid); // limited query + set quota; never request termination/debug rights.
        if (process == IntPtr.Zero) return false;
        try
        {
            if (!IsProcessCritical(process, out bool critical) || !OpenProcessToken(process, 8, out IntPtr token)) return false;
            bool sameUser, elevated; int session;
            try
            {
                using var identity = new WindowsIdentity(token);
                sameUser = identity.User is not null && context.CurrentSid is not null &&
                    string.Equals(identity.User.Value, context.CurrentSid, StringComparison.OrdinalIgnoreCase);
                if (!GetTokenInformation(token, 20, out int elevation, sizeof(int), out _)) return false;
                elevated = elevation != 0;
                // 令牌自带会话 ID，比再查一次 ProcessIdToSessionId 更准确且少一次内核调用。
                if (!GetTokenInformation(token, 12, out uint tokenSession, sizeof(uint), out _)) return false;
                session = (int)tokenSession;
            }
            finally { CloseHandle(token); }
            var path = context.Path;
            path.Clear(); uint size = (uint)path.Capacity;
            if (!QueryFullProcessImageName(process, 0, path, ref size)) return false;
            bool system = path.ToString().StartsWith(context.WindowsPrefix, StringComparison.OrdinalIgnoreCase);
            if (!Eligible(pid, session, context.CurrentSession, sameUser, elevated, critical, system, protectedPid, ForegroundPid())) return false;
            return K32EmptyWorkingSet(process);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or UnauthorizedAccessException) { return false; }
        finally { CloseHandle(process); }
    }
    internal static MemoryCleanupResult Cleanup(uint protectedPid, CancellationToken token)
    {
        if (App.IsSelfTest) throw new InvalidOperationException("Self-tests must not trim unrelated applications.");
        MemoryReading before = Read(); int trimmed = 0, skipped = 0;
        var clock = Stopwatch.StartNew();
        // 当前用户 SID、Windows 目录前缀与大缓冲区在整轮整理中复用，避免每个进程都重新分配。
        var context = TrimContext.Create();
        var processes = Process.GetProcesses();
        try
        {
            foreach (var process in processes)
            {
                token.ThrowIfCancellationRequested();
                if (clock.Elapsed > TimeSpan.FromSeconds(8)) break;
                if (TryTrim(process.Id, protectedPid, context)) trimmed++; else skipped++;
            }
        }
        finally { foreach (var process in processes) process.Dispose(); }
        return new(before, Read(), trimmed, skipped);
    }

    [StructLayout(LayoutKind.Sequential)] private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong Total, Available, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern bool IsProcessCritical(IntPtr process, out bool critical);
    [DllImport("kernel32.dll")] private static extern bool K32EmptyWorkingSet(IntPtr process);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder path, ref uint size);
    [DllImport("advapi32.dll",SetLastError=true)] private static extern bool OpenProcessToken(IntPtr process,uint access,out IntPtr token);
    [DllImport("advapi32.dll")] private static extern bool GetTokenInformation(IntPtr token,int info,out int data,int length,out int returned);
    [DllImport("advapi32.dll")] private static extern bool GetTokenInformation(IntPtr token,int info,out uint data,int length,out int returned);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window,out uint pid);
}
