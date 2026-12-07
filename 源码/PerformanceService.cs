using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace FileDockDemo;

internal sealed record PerformanceSnapshot(double? CpuLoad, double? CpuTemperature, string CpuName,
    double? GpuLoad, double? GpuTemperature, string GpuName, ulong MemoryUsed, ulong MemoryTotal,
    ulong? VramUsed, ulong? VramTotal, double? Download, double? Upload, string NetworkName, string TemperatureStatus, string GpuUsageStatus);

// Owned by one sampling worker. No polling threads, child processes or logs.
internal sealed class PerformanceService : IDisposable
{
    private bool _initialized;
    private string _cpuName = "CPU";
    private readonly NvidiaMetrics _nvidia = new();
    private readonly GpuEngineMetrics _gpuEngines = new();
    private ulong _idle, _kernel, _user;
    private bool _cpuBaseline;
    private long _networkTick;
    private Dictionary<string, (long Received, long Sent)> _networkBytes = new();
    internal int SampleCount { get; private set; }

    internal PerformanceSnapshot Sample(bool resetBaseline, Func<TemperatureReading> readTemperature)
    {
        if (!_initialized)
        {
            _initialized = true;
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                _cpuName = (key?.GetValue("ProcessorNameString") as string)?.Trim() ?? "CPU";
            }
            catch { _cpuName = "CPU"; }
        }
        if (resetBaseline) { _cpuBaseline = false; _networkTick = 0; _networkBytes.Clear(); }
        double? load = ReadCpuLoad();
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref memory)) memory = default;
        var gpu = _nvidia.Read();
        var gpuUsage = _gpuEngines.Read(gpu.Name, gpu.Pci, resetBaseline);
        var network = ReadNetwork();
        // Only read the cache; never wait for pipe connection or hardware work.
        var temperature = readTemperature();
        SampleCount++;
        // Without a driver-reported name the DXGI description is the only real one.
        string gpuName = gpu.HasDriverName ? gpu.Name : _gpuEngines.AdapterName ?? gpu.Name;
        return new PerformanceSnapshot(load, temperature.Value, _cpuName, gpuUsage.Percent, gpu.Temperature, gpuName,
            memory.TotalPhysical >= memory.AvailablePhysical ? memory.TotalPhysical - memory.AvailablePhysical : 0,
            memory.TotalPhysical, gpu.Used, gpu.Total, network.Down, network.Up, network.Name, temperature.Status, _gpuEngines.Status);
    }

    internal static double? CalculateCpuLoad(ulong idle, ulong kernel, ulong user, ulong oldIdle, ulong oldKernel, ulong oldUser)
    {
        if (idle < oldIdle || kernel < oldKernel || user < oldUser) return null;
        double total = (double)(kernel - oldKernel) + (user - oldUser);
        return total <= 0 ? null : Math.Clamp(100 * (1 - (idle - oldIdle) / total), 0, 100);
    }
    internal static double? ValidTemperature(double? value) => value is > 0 and <= 130 && double.IsFinite(value.Value) ? value : null;
    // A sub-second interval turns a tiny byte delta into a huge rate; wait for a real sample.
    internal const double MinimumRateInterval = 0.25;
    internal static double? ByteRate(long current, long previous, double seconds) =>
        seconds >= MinimumRateInterval && current >= previous ? (current - previous) / seconds : null;
    private double? ReadCpuLoad()
    {
        if (!GetSystemTimes(out ulong idle, out ulong kernel, out ulong user)) return null;
        double? result = _cpuBaseline ? CalculateCpuLoad(idle, kernel, user, _idle, _kernel, _user) : null;
        _idle = idle; _kernel = kernel; _user = user; _cpuBaseline = true;
        return result;
    }
    private (double? Down, double? Up, string Name) ReadNetwork()
    {
        long tick = Environment.TickCount64;
        double seconds = (tick - _networkTick) / 1000d;
        var current = new Dictionary<string, (long Received, long Sent)>();
        var names = new List<string>();
        double down = 0, up = 0; bool hasDelta = false;
        foreach (var adapter in NetworkTraffic.Read())
        {
            current[adapter.Id] = (adapter.Received, adapter.Sent);
            names.Add(adapter.Name);
            if (_networkTick != 0 && seconds >= MinimumRateInterval &&
                _networkBytes.TryGetValue(adapter.Id, out var previous))
            {
                double? receive = ByteRate(adapter.Received, previous.Received, seconds), send = ByteRate(adapter.Sent, previous.Sent, seconds);
                if (receive.HasValue && send.HasValue) { down += receive.Value; up += send.Value; hasDelta = true; }
            }
        }
        // Too-short intervals keep the previous baseline so the next usable sample covers
        // the whole gap instead of reporting a spike from a few milliseconds of traffic.
        if (_networkTick == 0 || seconds >= MinimumRateInterval) { _networkTick = tick; _networkBytes = current; }
        return (hasDelta ? down : null, hasDelta ? up : null, names.Count == 0 ? "未检测到活动网络" : string.Join("、", names));
    }
    public void Dispose() { _gpuEngines.Dispose(); _nvidia.Dispose(); }

    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [StructLayout(LayoutKind.Sequential)] private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }
}

internal sealed class NvidiaMetrics : IDisposable
{
    // Shown only until the driver supplies a real model name.
    internal const string PlaceholderName = "GPU";
    private const int PciInfoBytes = 128;
    // nvmlPciInfo_t layout (v1..v3):
    //   0..15  char busIdLegacy[16]  ("0000:01:00.0")
    //  16..19  uint domain
    //  20..23  uint bus
    //  24..27  uint device
    //  28..31  uint pciDeviceId      (NOT function!)
    //  32..35  uint pciSubSystemId
    //  36..67  char busId[32]        (v3: "00000000:01:00.0")
    private const int PciLegacyIdOffset = 0, PciLegacyIdLength = 16;
    private const int PciBusOffset = 20, PciDeviceOffset = 24;
    private const int PciBusIdOffset = 36, PciBusIdLength = 32;
    private IntPtr _library, _device;
    private bool _permanentlyUnavailable;
    private long _nextAttemptTick;
    private string _name = PlaceholderName;
    private GpuPciAddress? _pci;
    private NvmlSimple? _shutdown;
    private NvmlTemperature? _temperature;
    private NvmlMemory? _memory;
    private NvmlPciInfo? _pciInfo;

    internal readonly record struct Reading(double? Temperature, string Name, ulong? Used, ulong? Total, GpuPciAddress? Pci)
    {
        internal bool HasDriverName => !string.Equals(Name, PlaceholderName, StringComparison.Ordinal);
    }

    internal Reading Read()
    {
        if (_device == IntPtr.Zero && !_permanentlyUnavailable && Environment.TickCount64 >= _nextAttemptTick)
        {
            _nextAttemptTick = Environment.TickCount64 + 15_000;
            try
            {
                _library = NativeLibrary.Load(Path.Combine(Environment.SystemDirectory, "nvml.dll"));
                if (Get<NvmlSimple>("nvmlInit_v2")() != 0) { ReleaseLibrary(); return new(null, _name, null, null, null); }
                _shutdown = Get<NvmlSimple>("nvmlShutdown");
                if (Get<NvmlDevice>("nvmlDeviceGetHandleByIndex_v2")(0, out _device) != 0) { ReleaseLibrary(); return new(null, _name, null, null, null); }
                var name = new System.Text.StringBuilder(128);
                if (Get<NvmlName>("nvmlDeviceGetName")(_device, name, (uint)name.Capacity) == 0) _name = name.ToString();
                _temperature = Get<NvmlTemperature>("nvmlDeviceGetTemperature");
                _memory = Get<NvmlMemory>("nvmlDeviceGetMemoryInfo");
                _pciInfo = TryGet<NvmlPciInfo>("nvmlDeviceGetPciInfo_v3") ?? TryGet<NvmlPciInfo>("nvmlDeviceGetPciInfo_v2");
                _pci = ReadPci();
            }
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException)
            {
                _permanentlyUnavailable = true;
                ReleaseLibrary();
            }
            catch (EntryPointNotFoundException)
            {
                ReleaseLibrary();
            }
        }
        if (_device == IntPtr.Zero || _temperature == null || _memory == null) return new(null, _name, null, null, null);
        int tempStatus = _temperature(_device, 0, out uint degrees);
        int memStatus = _memory(_device, out var memory);
        // After a GPU TDR or D3cold power transition NVML returns non-zero on both calls;
        // tear down and retry after the backoff interval so telemetry self-heals.
        if (tempStatus != 0 && memStatus != 0)
        {
            ReleaseLibrary();
            _nextAttemptTick = Environment.TickCount64 + 15_000;
            return new(null, _name, null, null, null);
        }
        double? temperature = tempStatus == 0 ? PerformanceService.ValidTemperature(degrees) : null;
        bool hasMemory = memStatus == 0 && memory.Total > 0;
        return new(temperature, _name, hasMemory ? memory.Used : null, hasMemory ? memory.Total : null, _pci);
    }

    // The PCI address is the only identity that stays unique when two identical
    // cards are installed, so it is preferred over the model name for matching.
    private GpuPciAddress? ReadPci()
    {
        if (_device == IntPtr.Zero || _pciInfo == null) return null;
        IntPtr buffer = IntPtr.Zero;
        try
        {
            buffer = Marshal.AllocHGlobal(PciInfoBytes);
            for (int offset = 0; offset < PciInfoBytes; offset += 8) Marshal.WriteInt64(buffer, offset, 0);
            if (_pciInfo(_device, buffer) != 0) return null;
            byte[] raw = new byte[PciInfoBytes];
            Marshal.Copy(buffer, raw, 0, raw.Length);
            return ParseNvmlPciInfo(raw);
        }
        catch (OutOfMemoryException) { return null; }
        finally { if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer); }
    }

    internal static GpuPciAddress? ParseNvmlPciInfo(ReadOnlySpan<byte> raw)
    {
        if (raw.Length < PciDeviceOffset + 4) return null;
        uint bus = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(PciBusOffset, 4));
        uint device = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(PciDeviceOffset, 4));
        uint? function = TryParseBusIdFunction(raw.Slice(PciLegacyIdOffset, PciLegacyIdLength));
        if (!function.HasValue && raw.Length >= PciBusIdOffset + PciBusIdLength)
            function = TryParseBusIdFunction(raw.Slice(PciBusIdOffset, PciBusIdLength));
        if (!function.HasValue) return null;
        return GpuEngineMetrics.IsPhysicalAddress(bus, device, function.Value)
            ? new GpuPciAddress(bus, device, function.Value)
            : null;
    }

    private static uint? TryParseBusIdFunction(ReadOnlySpan<byte> ascii)
    {
        int nul = ascii.IndexOf((byte)0);
        var slice = nul >= 0 ? ascii[..nul] : ascii;
        int dot = slice.LastIndexOf((byte)'.');
        if (dot < 0 || dot + 1 >= slice.Length) return null;
        uint value = 0;
        for (int i = dot + 1; i < slice.Length; i++)
        {
            byte c = slice[i];
            if (c < (byte)'0' || c > (byte)'9') return null;
            value = value * 10 + (uint)(c - '0');
            if (value > 7) return null;
        }
        return value;
    }

    private T Get<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_library, name));

    private T? TryGet<T>(string name) where T : Delegate
    {
        try { return Get<T>(name); }
        catch (EntryPointNotFoundException) { return null; }
    }

    private void ReleaseLibrary()
    {
        _shutdown?.Invoke(); _shutdown = null; _temperature = null; _memory = null; _device = IntPtr.Zero; _pciInfo = null; _pci = null;
        if (_library != IntPtr.Zero) { NativeLibrary.Free(_library); _library = IntPtr.Zero; }
    }

    public void Dispose() => ReleaseLibrary();
    [StructLayout(LayoutKind.Sequential)] private struct Memory { public ulong Total, Free, Used; }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlSimple();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDevice(uint index, out IntPtr device);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)] private delegate int NvmlName(IntPtr device, System.Text.StringBuilder name, uint length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlTemperature(IntPtr device, uint sensor, out uint temperature);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlMemory(IntPtr device, out Memory memory);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlPciInfo(IntPtr device, IntPtr info);
}



