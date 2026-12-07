#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace FileDockTemperature;

internal readonly struct CapabilitySpec
{
    internal uint Id { get; }
    internal string Key { get; }
    internal string Name { get; }
    internal string Unit { get; }
    internal bool RequiresCustomMode { get; }
    internal CapabilitySpec(uint id, string key, string name, string unit, bool requiresCustomMode)
    {
        Id = id; Key = key; Name = name; Unit = unit; RequiresCustomMode = requiresCustomMode;
    }
}

internal sealed class HardwareFeatureLimit
{
    internal uint Id { get; }
    internal string Key { get; }
    internal string Name { get; }
    internal string Unit { get; }
    internal int Min { get; }
    internal int Max { get; }
    internal int Step { get; }
    internal int DefaultValue { get; }
    internal int? CurrentValue { get; }
    internal HardwareFeatureLimit(uint id, string key, string name, string unit, int min, int max, int step, int defaultValue, int? currentValue)
    {
        Id = id; Key = key; Name = name; Unit = unit; Min = min; Max = max; Step = step; DefaultValue = defaultValue; CurrentValue = currentValue;
    }
}

internal sealed class HardwareControlState
{
    internal bool Supported { get; }
    internal string VendorFamily { get; }
    internal int? ThermalMode { get; }
    internal bool SupportsCustomMode { get; }
    internal bool OnAcPower { get; }
    internal int? Fan1Rpm { get; }
    internal int? Fan2Rpm { get; }
    internal int? FanMaxRpm { get; }
    internal bool SupportsFanFullSpeed { get; }
    internal bool? FanFullSpeed { get; }
    internal IReadOnlyList<HardwareFeatureLimit> Features { get; }
    internal string? Message { get; }
    internal HardwareControlState(bool supported, string vendorFamily, int? thermalMode, bool supportsCustomMode,
        bool onAcPower, int? fan1Rpm, int? fan2Rpm, int? fanMaxRpm, bool supportsFanFullSpeed, bool? fanFullSpeed,
        IReadOnlyList<HardwareFeatureLimit> features, string? message)
    {
        Supported = supported; VendorFamily = vendorFamily; ThermalMode = thermalMode; SupportsCustomMode = supportsCustomMode;
        OnAcPower = onAcPower; Fan1Rpm = fan1Rpm; Fan2Rpm = fan2Rpm; FanMaxRpm = fanMaxRpm;
        SupportsFanFullSpeed = supportsFanFullSpeed; FanFullSpeed = fanFullSpeed; Features = features; Message = message;
    }
}

internal interface ILenovoWmiTransport
{
    bool HasGameZone();
    bool IsAcPowerConnected();
    int? GetSmartFanMode();
    void SetSmartFanMode(int mode);
    int? GetFan1Speed();
    int? GetFan2Speed();
    int? GetFanMaxSpeed();
    IReadOnlyList<(uint Id, int Min, int Max, int Step, int DefaultValue)> ReadCapabilityData01();
    int? GetFeatureValue(uint id);
    void SetFeatureValue(uint id, int value);
}

// Optional: a transport that can reuse its WMI objects across one logical read.
// Without it each value lookup re-enumerates the class, which made a single
// ReadState issue more than a dozen WMI queries.
internal interface IWmiBatchSource
{
    IDisposable Batch();
}

// Strict allow-list hardware control engine. Rejects unknown IDs, out-of-range
// values, misaligned steps and unsafe battery-mode writes before touching WMI.
internal sealed class HardwareControlEngine
{
    internal const int ModeQuiet = FileDock.Shared.HardwareProtocolShared.ModeQuiet;
    internal const int ModeBalance = FileDock.Shared.HardwareProtocolShared.ModeBalance;
    internal const int ModePerformance = FileDock.Shared.HardwareProtocolShared.ModePerformance;
    internal const int ModeCustom = FileDock.Shared.HardwareProtocolShared.ModeCustom;
    internal const uint FeatureFanFullSpeed = FileDock.Shared.HardwareProtocolShared.FeatureFanFullSpeed;
    private const uint FeatureCpuFanRpm = 0x04030001;
    private const uint FeatureGpuFanRpm = 0x04030002;

    internal static readonly IReadOnlyDictionary<uint, CapabilitySpec> AllowedFeatures =
        FileDock.Shared.HardwareProtocolShared.OrderedFeatures.ToDictionary(
            f => f.Id,
            f => new CapabilitySpec(f.Id, f.Key, f.Name, f.Unit, f.RequiresCustomMode));

    private static readonly uint[] OrderedFeatureIds =
        FileDock.Shared.HardwareProtocolShared.OrderedFeatures.Select(f => f.Id).ToArray();

    private readonly ILenovoWmiTransport _wmi;
    private readonly object _gate = new();

    internal HardwareControlEngine(ILenovoWmiTransport wmi) => _wmi = wmi;

    // Single source of truth for "a BIOS capability entry we are willing to expose
    // or write". Rejects negative minimums (a negative bound would later underflow
    // the `(uint)value` WMI argument), inverted or non-positive ranges and zero
    // steps, and collapses duplicate ids so a hostile or buggy BIOS table cannot
    // make one feature appear twice with different bounds.
    internal static Dictionary<uint, (uint Id, int Min, int Max, int Step, int DefaultValue)> FilterCapabilities(
        IEnumerable<(uint Id, int Min, int Max, int Step, int DefaultValue)> raw)
    {
        var result = new Dictionary<uint, (uint, int, int, int, int)>();
        if (raw == null) return result;
        foreach (var cap in raw)
        {
            if (!AllowedFeatures.ContainsKey(cap.Id)) continue;
            if (cap.Min < 0 || cap.Max < cap.Min || cap.Max <= 0 || cap.Step <= 0) continue;
            if (result.ContainsKey(cap.Id)) continue;
            result[cap.Id] = cap;
        }
        return result;
    }

    internal string HandleCommand(string rawCommand)
    {
        if (string.IsNullOrWhiteSpace(rawCommand) || rawCommand.Length > 512)
            return ErrorResponse("命令无效或超出长度限制。");

        string[] parts = rawCommand.Trim().Split([' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return ErrorResponse("命令为空。");

        lock (_gate)
        {
            using var batch = BeginBatch();
            try
            {
                return parts[0].ToUpperInvariant() switch
                {
                    "PING" => "OK|PONG|v1",
                    "READ" when parts.Length == 1 => FormatState(ReadState(null)),
                    "SET_MODE" when parts.Length == 2 => HandleSetMode(parts[1]),
                    "SET_FEATURE" when parts.Length == 3 => HandleSetFeature(parts[1], parts[2]),
                    "APPLY_BATCH" when parts.Length is 3 or 4 => HandleApplyBatch(parts[1], parts[2], parts.Length == 4 ? parts[3] : null),
                    "RESET_DEFAULTS" when parts.Length == 1 => HandleResetDefaults(),
                    _ => ErrorResponse("不支持的硬件控制命令。")
                };
            }
            catch (Exception ex)
            {
                return ErrorResponse("硬件服务执行失败：" + ex.GetType().Name);
            }
        }
    }

    private string HandleSetMode(string modeToken)
    {
        if (!int.TryParse(modeToken, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mode) ||
            mode is not (ModeQuiet or ModeBalance or ModePerformance or ModeCustom))
            return ErrorResponse("性能模式值不在允许范围内。");

        if (!_wmi.HasGameZone())
            return ErrorResponse("本机未检测到受支持的 Lenovo Legion WMI 接口。");

        bool onAc = _wmi.IsAcPowerConnected();
        if ((mode == ModePerformance || mode == ModeCustom) && !onAc)
            return ErrorResponse("电池供电下禁止切换到野兽模式或自定义模式，请先接通交流电源。");

        var caps = FilterCapabilities(_wmi.ReadCapabilityData01());
        if (mode == ModeCustom && caps.Count == 0)
            return ErrorResponse("当前 BIOS 未提供自定义功耗与温控上限表，不支持自定义模式。");

        _wmi.SetSmartFanMode(mode);
        return FormatState(ReadState("性能模式已切换。"));
    }

    private string HandleSetFeature(string idToken, string valueToken)
    {
        string hex = idToken.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? idToken.Substring(2) : idToken;
        if (!uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint id) ||
            !int.TryParse(valueToken, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
            return ErrorResponse("参数标识或数值格式无效。");

        if (!_wmi.HasGameZone())
            return ErrorResponse("本机未检测到受支持的 Lenovo Legion WMI 接口。");

        if (id == FeatureFanFullSpeed)
        {
            if (value is not (0 or 1))
                return ErrorResponse("全速散热开关仅允许 0 或 1。");
            if (_wmi.GetFeatureValue(FeatureFanFullSpeed) == null)
                return ErrorResponse("当前机型不支持全速散热开关。");
            _wmi.SetFeatureValue(FeatureFanFullSpeed, value);
            return FormatState(ReadState(value == 1 ? "已开启全速散热。" : "已关闭全速散热。"));
        }

        if (!AllowedFeatures.TryGetValue(id, out var spec))
            return ErrorResponse("该硬件特征不在安全白名单内，已拒绝写入。");

        if (!_wmi.IsAcPowerConnected())
            return ErrorResponse("电池供电下不允许修改自定义功耗或温度上限，请先接通交流电源。");

        int? currentMode = _wmi.GetSmartFanMode();
        if (spec.RequiresCustomMode && currentMode != ModeCustom)
            return ErrorResponse("修改自定义功耗或温度上限前，请先切换到「自定义」模式。");

        var cap = FilterCapabilities(_wmi.ReadCapabilityData01());
        if (!cap.TryGetValue(id, out var limit))
            return ErrorResponse($"当前 BIOS 未声明「{spec.Name}」的安全范围，已拒绝写入。");

        if (value < limit.Min || value > limit.Max)
            return ErrorResponse($"「{spec.Name}」目标值 {value} 超出 BIOS 安全范围 [{limit.Min}, {limit.Max}]。");

        if ((value - limit.Min) % limit.Step != 0)
            return ErrorResponse($"「{spec.Name}」目标值 {value} 未按 BIOS 步长 {limit.Step} 对齐。");

        _wmi.SetFeatureValue(id, value);
        return FormatState(ReadState($"已更新 {spec.Name} 为 {value}{spec.Unit}。"));
    }

    private string HandleApplyBatch(string modeToken, string fanToken, string? featuresToken)
    {
        if (!int.TryParse(modeToken, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mode) ||
            mode is not (ModeQuiet or ModeBalance or ModePerformance or ModeCustom))
            return ErrorResponse("性能模式值不在允许范围内。");

        if (!int.TryParse(fanToken, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fanOption) ||
            fanOption is not (-1 or 0 or 1))
            return ErrorResponse("全速散热选项无效。");

        var parsedFeatures = new List<(uint Id, int Value)>();
        if (!string.IsNullOrWhiteSpace(featuresToken) && featuresToken != "-")
        {
            string[] items = featuresToken!.Split([','], StringSplitOptions.RemoveEmptyEntries);
            if (items.Length > 16)
                return ErrorResponse("批量写入参数数量超出限制。");
            var seen = new HashSet<uint>();
            foreach (string item in items)
            {
                int eq = item.IndexOf('=');
                if (eq <= 0 || eq == item.Length - 1)
                    return ErrorResponse("批量参数格式无效。");
                string idToken = item.Substring(0, eq);
                string hex = idToken.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? idToken.Substring(2) : idToken;
                if (!uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint id) ||
                    !int.TryParse(item.Substring(eq + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int val) ||
                    !seen.Add(id))
                    return ErrorResponse("批量参数标识或数值格式无效。");
                if (!AllowedFeatures.ContainsKey(id))
                    return ErrorResponse("批量参数包含不在安全白名单内的硬件特征，已拒绝写入。");
                parsedFeatures.Add((id, val));
            }
        }

        if (!_wmi.HasGameZone())
            return ErrorResponse("本机未检测到受支持的 Lenovo Legion WMI 接口。");

        bool onAc = _wmi.IsAcPowerConnected();
        if ((mode == ModePerformance || mode == ModeCustom) && !onAc)
            return ErrorResponse("电池供电下禁止切换到野兽模式或自定义模式，请先接通交流电源。");

        var caps = FilterCapabilities(_wmi.ReadCapabilityData01());
        if (mode == ModeCustom && caps.Count == 0)
            return ErrorResponse("当前 BIOS 未提供自定义功耗与温控上限表，不支持自定义模式。");

        if (mode == ModeCustom && parsedFeatures.Count > 0)
        {
            foreach (var (id, val) in parsedFeatures)
            {
                var spec = AllowedFeatures[id];
                if (!caps.TryGetValue(id, out var limit))
                    return ErrorResponse($"当前 BIOS 未声明「{spec.Name}」的安全范围，已取消应用。");
                if (val < limit.Min || val > limit.Max)
                    return ErrorResponse($"「{spec.Name}」目标值 {val} 超出 BIOS 安全范围 [{limit.Min}, {limit.Max}]，已取消应用。");
                if ((val - limit.Min) % limit.Step != 0)
                    return ErrorResponse($"「{spec.Name}」目标值 {val} 未按 BIOS 步长 {limit.Step} 对齐，已取消应用。");
            }
        }

        int? currentMode = _wmi.GetSmartFanMode();
        if (currentMode != mode)
            _wmi.SetSmartFanMode(mode);

        var failures = new List<string>();
        int appliedCount = 0;
        if (mode == ModeCustom)
        {
            foreach (var (id, val) in parsedFeatures)
            {
                if (TryWrite(id, val)) appliedCount++;
                else failures.Add(AllowedFeatures[id].Name);
            }
        }

        if (fanOption is 0 or 1 && _wmi.GetFeatureValue(FeatureFanFullSpeed) is 0 or 1)
        {
            if (!TryWrite(FeatureFanFullSpeed, fanOption))
                failures.Add("全速散热开关");
        }

        string message = failures.Count == 0
            ? (appliedCount > 0 ? $"已应用性能设置（共更新 {appliedCount} 项参数）。" : "性能设置已应用。")
            : $"部分参数未能写入：{string.Join("、", failures)}。";
        return FormatState(ReadState(message));
    }

    private string HandleResetDefaults()
    {
        if (!_wmi.HasGameZone())
            return ErrorResponse("本机未检测到受支持的 Lenovo Legion WMI 接口。");

        bool onAc = _wmi.IsAcPowerConnected();
        var caps = FilterCapabilities(_wmi.ReadCapabilityData01());
        int? mode = _wmi.GetSmartFanMode();
        var failures = new List<string>();
        bool limitsSkipped = false;

        if (_wmi.GetFeatureValue(FeatureFanFullSpeed) is { } fullSpeed && fullSpeed != 0)
        {
            if (!TryWrite(FeatureFanFullSpeed, 0))
                failures.Add("全速散热开关");
        }

        // Custom power/temperature limits are only writable on AC power and only
        // while the machine is in Custom mode. Attempting them on battery would be
        // rejected by the BIOS, so report that honestly instead of swallowing it.
        if (mode == ModeCustom)
        {
            if (!onAc)
            {
                limitsSkipped = true;
            }
            else
            {
                foreach (uint id in OrderedFeatureIds)
                {
                    if (!caps.TryGetValue(id, out var cap)) continue;
                    if (cap.DefaultValue < cap.Min || cap.DefaultValue > cap.Max) continue;
                    if ((cap.DefaultValue - cap.Min) % cap.Step != 0) continue;
                    if (!TryWrite(id, cap.DefaultValue))
                        failures.Add(AllowedFeatures[id].Name);
                }
            }
        }

        _wmi.SetSmartFanMode(ModeBalance);
        return FormatState(ReadState(BuildResetMessage(failures, limitsSkipped)));
    }

    private static string BuildResetMessage(List<string> failures, bool limitsSkipped)
    {
        if (failures.Count == 0 && !limitsSkipped)
            return "已恢复 BIOS 默认参数并切回均衡模式。";
        string message = "已切回均衡模式";
        if (failures.Count > 0)
            message += "，但以下参数未能恢复默认值：" + string.Join("、", failures);
        if (limitsSkipped)
            message += (failures.Count > 0 ? "；" : "，") + "电池供电下未写入功耗上限，请接通电源后重试";
        return message + "。";
    }

    private bool TryWrite(uint id, int value)
    {
        try
        {
            _wmi.SetFeatureValue(id, value);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal HardwareControlState ReadState(string? message)
    {
        // Nested batches are counted by the transport, so a caller that already
        // opened one (HandleCommand) still gets a single WMI object set.
        using var batch = BeginBatch();
        if (!_wmi.HasGameZone())
        {
            return new HardwareControlState(false, "", null, false, _wmi.IsAcPowerConnected(),
                null, null, null, false, null, [], message ?? "未检测到受支持的 Lenovo Legion WMI 接口。");
        }

        int? mode = _wmi.GetSmartFanMode();
        bool onAc = _wmi.IsAcPowerConnected();
        int? fan1 = _wmi.GetFan1Speed() ?? _wmi.GetFeatureValue(FeatureCpuFanRpm);
        int? fan2 = _wmi.GetFan2Speed() ?? _wmi.GetFeatureValue(FeatureGpuFanRpm);
        int? fanMax = _wmi.GetFanMaxSpeed();
        int? fullSpeedRaw = _wmi.GetFeatureValue(FeatureFanFullSpeed);
        bool supportsFullSpeed = fullSpeedRaw is 0 or 1;
        bool? fullSpeed = supportsFullSpeed ? fullSpeedRaw == 1 : null;

        var rawCaps = FilterCapabilities(_wmi.ReadCapabilityData01());
        var features = new List<HardwareFeatureLimit>();
        foreach (uint id in OrderedFeatureIds)
        {
            if (!rawCaps.TryGetValue(id, out var cap)) continue;
            var spec = AllowedFeatures[id];
            int? current = _wmi.GetFeatureValue(id);
            features.Add(new HardwareFeatureLimit(id, spec.Key, spec.Name, spec.Unit,
                cap.Min, cap.Max, cap.Step, cap.DefaultValue, current));
        }

        return new HardwareControlState(
            true,
            "Lenovo Legion WMI",
            mode,
            features.Count > 0,
            onAc,
            NormalizeRpm(fan1),
            NormalizeRpm(fan2),
            NormalizeRpm(fanMax),
            supportsFullSpeed,
            fullSpeed,
            features,
            message);
    }

    private static int? NormalizeRpm(int? rpm) => rpm is >= 0 and <= 20000 ? rpm : null;

    private IDisposable BeginBatch() =>
        _wmi is IWmiBatchSource source ? source.Batch() : NoopDisposable.Instance;

    private sealed class NoopDisposable : IDisposable
    {
        internal static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }

    // Pipe replies are single-line `|`-delimited records, so the payload must not
    // contain either delimiter. The client reverses the `\\` doubling; `|` becomes
    // `/` because no user-facing message legitimately needs a pipe character.
    internal static string Escape(string? text) => FileDock.Shared.HardwareProtocolShared.Escape(text);

    private static string ErrorResponse(string message) => "ERR|" + Escape(message);

    internal static string FormatState(HardwareControlState state)
    {
        var sb = new StringBuilder(512);
        sb.Append("OK|STATE|");
        sb.Append(state.Supported ? "1" : "0").Append('|');
        sb.Append(Escape(state.VendorFamily)).Append('|');
        sb.Append(state.ThermalMode?.ToString(CultureInfo.InvariantCulture) ?? "").Append('|');
        sb.Append(state.SupportsCustomMode ? "1" : "0").Append('|');
        sb.Append(state.OnAcPower ? "1" : "0").Append('|');
        sb.Append(state.Fan1Rpm?.ToString(CultureInfo.InvariantCulture) ?? "").Append('|');
        sb.Append(state.Fan2Rpm?.ToString(CultureInfo.InvariantCulture) ?? "").Append('|');
        sb.Append(state.FanMaxRpm?.ToString(CultureInfo.InvariantCulture) ?? "").Append('|');
        sb.Append(state.SupportsFanFullSpeed ? "1" : "0").Append('|');
        sb.Append(state.FanFullSpeed.HasValue ? (state.FanFullSpeed.Value ? "1" : "0") : "").Append('|');
        sb.Append(Escape(state.Message)).Append('|');
        for (int i = 0; i < state.Features.Count; i++)
        {
            if (i > 0) sb.Append(';');
            var f = state.Features[i];
            sb.Append(f.Id.ToString("X8", CultureInfo.InvariantCulture)).Append(',')
              .Append(f.Key).Append(',')
              .Append(f.Min.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(f.Max.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(f.Step.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(f.DefaultValue.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(f.CurrentValue?.ToString(CultureInfo.InvariantCulture) ?? "");
        }
        return sb.ToString();
    }
}

internal sealed class WindowsLenovoWmiTransport : ILenovoWmiTransport, IWmiBatchSource
{
    private const string WmiScope = @"\\.\root\wmi";
    private const string GameZoneClass = "LENOVO_GAMEZONE_DATA";
    private const string OtherMethodClass = "LENOVO_OTHER_METHOD";

    // One ReadState used to re-enumerate the same WMI class for every value it
    // reported (mode, three fan speeds, full-speed flag, eight limits). Inside a
    // batch the class instances and the capability table are reused, which brings
    // the whole read down to three queries.
    private readonly object _cacheGate = new();
    private ManagementObject? _gameZone;
    private ManagementObject? _otherMethod;
    private List<(uint Id, int Min, int Max, int Step, int DefaultValue)>? _capabilities;
    private int _batchDepth;

    public IDisposable Batch()
    {
        lock (_cacheGate) _batchDepth++;
        return new BatchScope(this);
    }

    private void EndBatch()
    {
        ManagementObject? gameZone, otherMethod;
        lock (_cacheGate)
        {
            if (_batchDepth > 0) _batchDepth--;
            if (_batchDepth > 0) return;
            gameZone = _gameZone; otherMethod = _otherMethod;
            _gameZone = null; _otherMethod = null; _capabilities = null;
        }
        try { gameZone?.Dispose(); } catch { }
        try { otherMethod?.Dispose(); } catch { }
    }

    private sealed class BatchScope : IDisposable
    {
        private WindowsLenovoWmiTransport? _owner;
        internal BatchScope(WindowsLenovoWmiTransport owner) => _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.EndBatch();
    }

    // Returns an instance the caller may use but must not dispose when the
    // transport owns it for the duration of a batch.
    private ManagementObject? GetInstance(string className, out bool owned)
    {
        lock (_cacheGate)
        {
            if (_batchDepth > 0 && className is GameZoneClass or OtherMethodClass)
            {
                ManagementObject? cached = className == GameZoneClass ? _gameZone : _otherMethod;
                if (cached == null)
                {
                    cached = EnumerateFirst(className);
                    if (cached == null) { owned = false; return null; }
                    if (className == GameZoneClass) _gameZone = cached;
                    else _otherMethod = cached;
                }
                owned = false;
                return cached;
            }
            owned = true;
            return EnumerateFirst(className);
        }
    }

    public bool HasGameZone()
    {
        try
        {
            var instance = GetInstance(GameZoneClass, out bool owned);
            try { return instance != null; }
            finally { if (owned) instance?.Dispose(); }
        }
        catch { return false; }
    }

    public bool IsAcPowerConnected()
    {
        if (GetSystemPowerStatus(out var status))
            return status.ACLineStatus == 1;
        return false;
    }

    public int? GetSmartFanMode() => InvokeGameZoneOut("GetSmartFanMode");
    public int? GetFan1Speed() => InvokeGameZoneOut("GetFan1Speed");
    public int? GetFan2Speed() => InvokeGameZoneOut("GetFan2Speed");
    public int? GetFanMaxSpeed() => InvokeGameZoneOut("GetFanMaxSpeed");

    private static EnumerationOptions QueryOptions() => new EnumerationOptions { Timeout = TimeSpan.FromSeconds(4) };

    private static void ThrowIfMethodFailed(ManagementBaseObject? output, string methodName)
    {
        if (output == null) return;
        foreach (PropertyData prop in output.Properties)
        {
            if (string.Equals(prop.Name, "ReturnValue", StringComparison.OrdinalIgnoreCase) && prop.Value != null)
            {
                if (Convert.ToInt64(prop.Value, CultureInfo.InvariantCulture) != 0)
                    throw new InvalidOperationException($"{methodName} returned non-zero status.");
                break;
            }
        }
    }

    public void SetSmartFanMode(int mode)
    {
        var instance = GetInstance(GameZoneClass, out bool owned)
            ?? throw new InvalidOperationException("LENOVO_GAMEZONE_DATA unavailable.");
        try
        {
            using var parameters = instance.GetMethodParameters("SetSmartFanMode");
            parameters["Data"] = (uint)mode;
            using var output = instance.InvokeMethod("SetSmartFanMode", parameters, null);
            ThrowIfMethodFailed(output, "SetSmartFanMode");
        }
        finally { if (owned) instance.Dispose(); }
    }

    public IReadOnlyList<(uint Id, int Min, int Max, int Step, int DefaultValue)> ReadCapabilityData01()
    {
        lock (_cacheGate)
        {
            if (_capabilities != null) return _capabilities.ToArray();
        }
        var list = new List<(uint, int, int, int, int)>();
        bool succeeded = false;
        try
        {
            using var searcher = new ManagementObjectSearcher(new ManagementScope(WmiScope),
                new ObjectQuery("SELECT IDs, MinValue, MaxValue, Step, DefaultValue FROM LENOVO_CAPABILITY_DATA_01"),
                QueryOptions());
            using var results = searcher.Get();
            foreach (ManagementBaseObject obj in results)
            {
                using (obj)
                {
                    uint id = ToUInt(obj["IDs"]);
                    int min = ToInt(obj["MinValue"]);
                    int max = ToInt(obj["MaxValue"]);
                    int step = ToInt(obj["Step"]);
                    int def = ToInt(obj["DefaultValue"]);
                    if (id != 0) list.Add((id, min, max, step, def));
                }
            }
            succeeded = true;
        }
        catch { }
        if (succeeded)
        {
            lock (_cacheGate)
            {
                if (_batchDepth > 0) _capabilities = list;
            }
        }
        return list;
    }

    public int? GetFeatureValue(uint id)
    {
        try
        {
            var instance = GetInstance(OtherMethodClass, out bool owned);
            if (instance == null) return null;
            try
            {
                using var parameters = instance.GetMethodParameters("GetFeatureValue");
                parameters["IDs"] = id;
                using var output = instance.InvokeMethod("GetFeatureValue", parameters, null);
                return output?["value"] == null ? null : Convert.ToInt32(output["value"], CultureInfo.InvariantCulture);
            }
            finally { if (owned) instance.Dispose(); }
        }
        catch { return null; }
    }

    public void SetFeatureValue(uint id, int value)
    {
        var instance = GetInstance(OtherMethodClass, out bool owned)
            ?? throw new InvalidOperationException("LENOVO_OTHER_METHOD unavailable.");
        try
        {
            using var parameters = instance.GetMethodParameters("SetFeatureValue");
            parameters["IDs"] = id;
            parameters["value"] = (uint)value;
            using var output = instance.InvokeMethod("SetFeatureValue", parameters, null);
            ThrowIfMethodFailed(output, "SetFeatureValue");
        }
        finally { if (owned) instance.Dispose(); }
    }

    private int? InvokeGameZoneOut(string methodName)
    {
        try
        {
            var instance = GetInstance(GameZoneClass, out bool owned);
            if (instance == null) return null;
            try
            {
                using var output = instance.InvokeMethod(methodName, null, null);
                return output?["Data"] == null ? null : Convert.ToInt32(output["Data"], CultureInfo.InvariantCulture);
            }
            finally { if (owned) instance.Dispose(); }
        }
        catch { return null; }
    }

    private static ManagementObject? EnumerateFirst(string className)
    {
        using var searcher = new ManagementObjectSearcher(new ManagementScope(WmiScope),
            new ObjectQuery($"SELECT * FROM {className}"), QueryOptions());
        using var results = searcher.Get();
        foreach (ManagementBaseObject obj in results)
        {
            if (obj is ManagementObject mo) return mo;
            obj.Dispose();
        }
        return null;
    }

    private static uint ToUInt(object? value) =>
        value == null ? 0u : Convert.ToUInt32(value, CultureInfo.InvariantCulture);
    private static int ToInt(object? value) =>
        value == null ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}
