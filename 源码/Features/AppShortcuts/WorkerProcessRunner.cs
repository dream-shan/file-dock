using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace FileDockDemo;

internal readonly record struct WorkerProcessResult(int ExitCode, string StdOut, string StdErr);

// Shared isolated child-process runner for UIA / Win32 menu inspection workers.
// Guarantees tree termination on timeout/cancellation, drains stdout/stderr to avoid
// unobserved exceptions, and forwards bounded stderr diagnostics to DiagnosticLog.
internal static class WorkerProcessRunner
{
    private const int MaxStderrLogChars = 512;

    internal static async Task<WorkerProcessResult> RunAsync(
        string workerArgument,
        IEnumerable<string> arguments,
        TimeSpan timeout,
        string timeoutMessage,
        string launchErrorMessage,
        string diagnosticStage,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException(launchErrorMessage))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(WorkerProcessRunner).Assembly.Location);
        start.ArgumentList.Add(workerArgument);
        foreach (string arg in arguments)
            start.ArgumentList.Add(arg);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        using var worker = Process.Start(start) ?? throw new InvalidOperationException(launchErrorMessage);
        Task<string>? stdoutTask = null;
        Task<string>? stderrTask = null;
        try
        {
            stdoutTask = worker.StandardOutput.ReadToEndAsync();
            stderrTask = worker.StandardError.ReadToEndAsync();
            await worker.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);
            if (worker.ExitCode != 0 && !string.IsNullOrWhiteSpace(stderr))
            {
                string trimmed = stderr.Trim();
                if (trimmed.Length > MaxStderrLogChars) trimmed = trimmed[..MaxStderrLogChars];
                DiagnosticLog.Write(diagnosticStage, $"exitCode={worker.ExitCode}; stderr={trimmed.Replace('\r', ' ').Replace('\n', ' ')}");
            }
            return new WorkerProcessResult(worker.ExitCode, stdout, stderr);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            DiagnosticLog.Write(diagnosticStage, "timeout");
            throw new TimeoutException(timeoutMessage);
        }
        finally
        {
            if (!worker.HasExited)
            {
                try { worker.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (worker.HasExited) { }
                catch (Win32Exception) { }
                catch (NotSupportedException) { }
            }
            // Observe abandoned stream reads so a killed child never surfaces as an unobserved task exception.
            if (stdoutTask != null)
            {
                try { await stdoutTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                catch { }
            }
            if (stderrTask != null)
            {
                try { await stderrTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                catch { }
            }
        }
    }

    internal static string? QueryProcessImagePath(uint pid)
    {
        using var process = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process.IsInvalid) return null;
        int capacity = 512;
        while (capacity <= 32768)
        {
            var buffer = new StringBuilder(capacity);
            uint size = (uint)buffer.Capacity;
            if (QueryFullProcessImageName(process, 0, buffer, ref size))
            {
                string path = buffer.ToString(0, (int)size);
                return Path.IsPathFullyQualified(path) ? path : null;
            }
            if (Marshal.GetLastWin32Error() != 122 || capacity == 32768) return null;
            capacity = Math.Min(capacity * 4, 32768);
        }
        return null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(
        SafeProcessHandle process, uint flags, StringBuilder path, ref uint length);
}
