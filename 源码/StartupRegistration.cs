using System;
using System.IO;
using Microsoft.Win32;

namespace FileDockDemo;

internal static class StartupRegistration
{
    // Keep the registry value name compatible with existing installations.
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "FileDockDemo";

    internal static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            if (key?.GetValue(ValueName) is not string value || string.IsNullOrWhiteSpace(value)) return false;
            string? current = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(current)) return true;
            // A stale registry entry from before moving/renaming the folder must not read as enabled.
            string registered = value.Trim().Trim('"');
            try
            {
                registered = Path.GetFullPath(registered);
                current = Path.GetFullPath(current);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
            return string.Equals(registered, current, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    internal static void SetEnabled(bool enable)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey)
            ?? throw new InvalidOperationException("无法写入开机启动注册表项。");
        if (enable)
        {
            string executable = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定当前程序路径。");
            key.SetValue(ValueName, "\"" + executable + "\"");
        }
        else
        {
            key.DeleteValue(ValueName, false);
        }
    }

    internal static string? UpdatedCommand(string? command, string executable)
    {
        if (!string.Equals(Path.GetFileName(executable), "FileDock.exe", StringComparison.OrdinalIgnoreCase)) return null;
        string legacy = Path.Combine(Path.GetDirectoryName(executable)!, "FileDockDemo.exe");
        if (!string.Equals(command, "\"" + legacy + "\"", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(command, legacy, StringComparison.OrdinalIgnoreCase)) return null;
        return "\"" + executable + "\"";
    }

    internal static bool MigrateLegacyPath()
    {
        try
        {
            string? updated;
            using (var read = Registry.CurrentUser.OpenSubKey(RunKey))
                updated = UpdatedCommand(read?.GetValue("FileDockDemo") as string, Environment.ProcessPath!);
            if (updated is null) return true; // Never enable startup for someone who did not request it.
            using var write = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (write is null) return false;
            // Re-read in case the user changed startup while the key was being opened.
            updated = UpdatedCommand(write.GetValue("FileDockDemo") as string, Environment.ProcessPath!);
            if (updated is not null) write.SetValue("FileDockDemo", updated);
            return true;
        }
        catch { return false; } // File access and normal startup remain available without registry access.
    }
}
