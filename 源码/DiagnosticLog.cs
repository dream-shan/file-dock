using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace FileDockDemo;

// Two bounded, local-only files. Never serialize exception messages, user paths,
// command lines, file entries or searches. Failure to log must not break the app.
internal sealed class DiagnosticWriter
{
    internal const long FileLimit = 512 * 1024;
    private readonly object _gate = new();
    private readonly string _directory;
    private readonly string _run = Guid.NewGuid().ToString("N");
    internal DiagnosticWriter(string directory) => _directory = directory;

    internal byte[] FormatRecord(string eventName, string detail = "")
    {
        if (detail.Length > 2048) detail = detail[..2048];
        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new {
            time = DateTimeOffset.Now, tick = Environment.TickCount64,
            pid = Environment.ProcessId, run = _run, eventName, detail
        }) + "\n");
    }

    internal bool WriteBytes(byte[] bytes)
    {
        try
        {
            lock (_gate)
            {
                Directory.CreateDirectory(_directory);
                string current = Path.Combine(_directory, "current.jsonl");
                if (File.Exists(current) && new FileInfo(current).Length + bytes.Length > FileLimit)
                    File.Move(current, Path.Combine(_directory, "previous.jsonl"), true);
                using var stream = new FileStream(current, FileMode.Append, FileAccess.Write, FileShare.Read);
                stream.Write(bytes);
            }
            return true;
        }
        catch { return false; }
    }

    internal bool Write(string eventName, string detail = "")
    {
        try { return WriteBytes(FormatRecord(eventName, detail)); }
        catch { return false; }
    }

    internal static string Describe(Exception? exception)
    {
        if (exception == null) return "NonException";
        try
        {
            var result = new StringBuilder();
            for (int depth = 0; exception != null && depth < 4; depth++, exception = exception.InnerException)
            {
                result.Append(exception.GetType().FullName).Append(" hr=").Append(exception.HResult.ToString("X8"));
                foreach (var frame in (new StackTrace(exception, false).GetFrames() ?? Array.Empty<StackFrame>()).Take(12))
                {
                    var method = frame.GetMethod();
                    result.Append(" > ").Append(method?.DeclaringType?.FullName).Append('.').Append(method?.Name);
                }
                result.Append("; ");
            }
            return result.ToString();
        }
        catch { return "ExceptionDetailsUnavailable"; }
    }
}

internal static class DiagnosticLog
{
    private const int QueueCapacity = 512;
    private static readonly object _stateGate = new();
    private static DiagnosticWriter? _writer;
    private static BlockingCollection<byte[]>? _queue;
    private static Thread? _worker;

    internal static bool Initialize(string dataDirectory)
    {
        Flush(200);
        var writer = new DiagnosticWriter(Path.Combine(dataDirectory, "Diagnostics"));
        bool ready = writer.Write("startup", $"version={App.VersionLabel}; os={Environment.OSVersion.Version}; runtime={Environment.Version}; selfTest={App.IsSelfTest}");
        var queue = new BlockingCollection<byte[]>(QueueCapacity);
        var worker = new Thread(() => Drain(writer, queue))
        {
            IsBackground = true,
            Name = "FileDock.Diagnostics"
        };
        lock (_stateGate)
        {
            _writer = writer;
            _queue = queue;
            _worker = worker;
        }
        worker.Start();
        return ready;
    }

    internal static void Write(string eventName, string detail = "")
    {
        DiagnosticWriter? writer;
        BlockingCollection<byte[]>? queue;
        lock (_stateGate) { writer = _writer; queue = _queue; }
        if (writer == null) return;
        byte[] bytes;
        try { bytes = writer.FormatRecord(eventName, detail); }
        catch { return; }
        if (queue != null && !queue.IsAddingCompleted)
        {
            try { if (queue.TryAdd(bytes)) return; }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }
        // Drop silently when queue is full rather than blocking UI or hook threads.
    }

    internal static void WriteImmediate(string eventName, string detail = "")
    {
        DiagnosticWriter? writer;
        lock (_stateGate) { writer = _writer; }
        writer?.Write(eventName, detail);
    }

    internal static void Flush(int timeoutMs = 1000)
    {
        BlockingCollection<byte[]>? queue;
        Thread? worker;
        lock (_stateGate) { queue = _queue; worker = _worker; _queue = null; _worker = null; }
        if (queue == null) return;
        try { queue.CompleteAdding(); } catch { }
        try { worker?.Join(timeoutMs); } catch { }
        try { queue.Dispose(); } catch { }
    }

    private static void Drain(DiagnosticWriter writer, BlockingCollection<byte[]> queue)
    {
        try
        {
            foreach (byte[] bytes in queue.GetConsumingEnumerable())
                writer.WriteBytes(bytes);
        }
        catch { }
    }

    internal static void Error(string eventName, Exception? exception) => Write(eventName, DiagnosticWriter.Describe(exception));
}
