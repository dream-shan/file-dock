using System;
using System.Diagnostics;

namespace FileDockTemperature;

internal interface ITemperatureHardware
{
    void Open();
    double Read();
    void Close();
}

// All methods belong to the single pipe worker. Time limits gate future
// requests; they do not interrupt an in-flight native hardware call.
internal sealed class CpuTemperatureSampler : IDisposable
{
    private static readonly int[] RetryMilliseconds = { 2000, 5000, 15000, 30000 };
    // A handle that survives sleep/wake can keep answering successfully while
    // returning NaN. Treating that as "no sensor" left the service reporting an
    // unavailable temperature until it was restarted.
    private const int InvalidReadLimit = 3;
    private readonly Func<ITemperatureHardware> _create;
    private readonly Action<string, Exception> _report;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Func<long> _milliseconds;
    private ITemperatureHardware? _hardware;
    private long _nextAttempt;
    private int _failures;
    private int _invalidReads;
    private bool _disposed;

    internal CpuTemperatureSampler(Func<ITemperatureHardware> create,
        Action<string, Exception> report, Func<long>? milliseconds = null)
    {
        _create = create;
        _report = report;
        _milliseconds = milliseconds ?? (() => _clock.ElapsedMilliseconds);
    }

    internal double Temperature { get; private set; } = double.NaN;
    internal long Samples { get; private set; }

    internal void Sample()
    {
        if (_disposed || _milliseconds() < _nextAttempt) return;
        string stage = "initialize";
        ITemperatureHardware? candidate = null;
        try
        {
            if (_hardware == null)
            {
                candidate = _create();
                candidate.Open();
                _hardware = candidate;
                candidate = null;
            }
            stage = "update";
            double value = _hardware.Read();
            bool valid = value > 0 && value <= 130;
            Temperature = valid ? value : double.NaN;
            if (valid)
            {
                _failures = 0;
                _invalidReads = 0;
                _nextAttempt = _milliseconds() + 1000;
            }
            else
            {
                // 只有持续返回 NaN（睡眠唤醒后句柄失效的典型表现）才累计重建；
                // 越界读数属于另一类异常，出现时重置计数，避免把偶发异常当成句柄失效。
                _invalidReads = double.IsNaN(value) ? _invalidReads + 1 : 0;
                if (_invalidReads >= InvalidReadLimit)
                {
                    _invalidReads = 0;
                    RebuildHardware();
                    _failures = Math.Min(_failures + 1, RetryMilliseconds.Length);
                    _nextAttempt = _milliseconds() + RetryMilliseconds[_failures - 1];
                    Report("update", new InvalidOperationException("连续多次未读到有效温度，已重建温度硬件对象。"));
                }
                else _nextAttempt = _milliseconds() + 1000;
            }
        }
        catch (Exception error)
        {
            Temperature = double.NaN;
            Report(stage, error);
            Close(candidate);
            ResetHardware();
            _invalidReads = 0;
            _failures = Math.Min(_failures + 1, RetryMilliseconds.Length);
            _nextAttempt = _milliseconds() + RetryMilliseconds[_failures - 1];
        }
        finally { Samples++; }
    }

    private void ResetHardware()
    {
        var previous = _hardware;
        _hardware = null;
        Close(previous);
    }

    // 立即换一个新句柄（不再读取），下一次采样直接复用它；失败时按普通初始化失败处理。
    private void RebuildHardware()
    {
        ResetHardware();
        ITemperatureHardware? fresh = null;
        try
        {
            fresh = _create();
            fresh.Open();
            _hardware = fresh;
            fresh = null;
        }
        catch (Exception error)
        {
            Report("initialize", error);
            Close(fresh);
            ResetHardware();
        }
    }

    private void Close(ITemperatureHardware? hardware)
    {
        try { hardware?.Close(); }
        catch (Exception error) { Report("close", error); }
    }

    private void Report(string stage, Exception error)
    {
        try { _report(stage, error); }
        catch { /* Diagnostics must not prevent cleanup or a later retry. */ }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Temperature = double.NaN;
        ResetHardware();
    }
}
