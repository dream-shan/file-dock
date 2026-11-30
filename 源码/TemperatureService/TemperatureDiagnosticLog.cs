using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace FileDockTemperature;

// The installed service directory is writable only by SYSTEM/administrators.
// Two bounded files, no exception messages, paths, sensor names or stack traces.
internal sealed class TemperatureDiagnosticLog
{
    internal const int FileLimit = 64 * 1024;
    // Hardware and temperature failures are rare, so one line per stage every
    // thirty seconds is enough. Rejected pipe clients are cheap to trigger from
    // an unprivileged process, so auth keeps its own shorter but still bounded
    // budget instead of starving the failure diagnostics.
    internal const int FailureIntervalMilliseconds = 30000;
    internal const int AuthIntervalMilliseconds = 10000;
    private readonly string _directory;
    private readonly object _gate = new object();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Func<long> _milliseconds;
    private readonly Dictionary<string, long> _nextWrite =
        new Dictionary<string, long>(StringComparer.Ordinal);

    internal TemperatureDiagnosticLog(string? directory = null, Func<long>? milliseconds = null)
    {
        _directory = directory ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Diagnostics");
        _milliseconds = milliseconds ?? (() => _clock.ElapsedMilliseconds);
    }

    internal void Write(string stage, Exception error)
    {
        lock (_gate)
        {
            try
            {
                string phase = stage == "initialize" || stage == "update" || stage == "close" || stage == "auth"
                    ? stage : "unknown";
                long now = _milliseconds();
                // Two budgets only: rejected pipe clients get their own window so a
                // local attacker cannot starve the rare hardware/temperature failures,
                // while initialize/update/close keep sharing one failure budget.
                string bucket = phase == "auth" ? "auth" : "failure";
                if (_nextWrite.TryGetValue(bucket, out long next) && now < next) return;
                _nextWrite[bucket] = now +
                    (bucket == "auth" ? AuthIntervalMilliseconds : FailureIntervalMilliseconds);
                string line = DateTimeOffset.UtcNow.ToString("O") + " stage=" + phase +
                    " type=" + error.GetType().FullName + " hr=" + error.HResult.ToString("X8") + "\n";
                byte[] bytes = Encoding.UTF8.GetBytes(line);
                Directory.CreateDirectory(_directory);
                string current = Path.Combine(_directory, "current.log");
                if (File.Exists(current) && new FileInfo(current).Length + bytes.Length > FileLimit)
                {
                    string previous = Path.Combine(_directory, "previous.log");
                    if (File.Exists(previous)) File.Delete(previous);
                    File.Move(current, previous);
                }
                using var stream = new FileStream(current, FileMode.Append, FileAccess.Write, FileShare.Read);
                stream.Write(bytes, 0, bytes.Length);
            }
            catch { /* Logging failures must not affect sampling or shutdown. */ }
        }
    }
}
