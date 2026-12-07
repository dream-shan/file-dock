#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FileDock.Shared;

// Single source of truth compiled into both FileDock (.NET 10) and FileDockTemperature (.NET 4.8)
// so allow-listed feature metadata, single-line pipe escaping and bounded line reads never drift.
internal readonly struct SharedHardwareFeatureSpec
{
    internal readonly uint Id;
    internal readonly string Key;
    internal readonly string Name;
    internal readonly string Unit;
    internal readonly bool RequiresCustomMode;

    internal SharedHardwareFeatureSpec(uint id, string key, string name, string unit, bool requiresCustomMode)
    {
        Id = id;
        Key = key;
        Name = name;
        Unit = unit;
        RequiresCustomMode = requiresCustomMode;
    }
}

internal static class HardwareProtocolShared
{
    internal const int ModeQuiet = 1;
    internal const int ModeBalance = 2;
    internal const int ModePerformance = 3;
    internal const int ModeCustom = 255;
    internal const uint FeatureFanFullSpeed = 0x04020000;

    internal static readonly SharedHardwareFeatureSpec[] OrderedFeatures =
    {
        new SharedHardwareFeatureSpec(0x0102FF00, "cpu-pl1", "CPU 长期功耗上限 (PL1/SPL)", "W", true),
        new SharedHardwareFeatureSpec(0x0101FF00, "cpu-pl2", "CPU 短期功耗上限 (PL2/sPPT)", "W", true),
        new SharedHardwareFeatureSpec(0x0103FF00, "cpu-peak", "CPU 峰值功耗上限 (fPPT)", "W", true),
        new SharedHardwareFeatureSpec(0x0106FF00, "cpu-cross", "CPU 交叉负载功耗上限", "W", true),
        new SharedHardwareFeatureSpec(0x0104FF00, "cpu-temp", "CPU 温度上限", "°C", true),
        new SharedHardwareFeatureSpec(0x0202FF00, "gpu-ctgp", "GPU 可配置功耗上限 (cTGP)", "W", true),
        new SharedHardwareFeatureSpec(0x0201FF00, "gpu-boost", "GPU 动态加速功耗", "W", true),
        new SharedHardwareFeatureSpec(0x0203FF00, "gpu-temp", "GPU 温度上限", "°C", true),
    };

    internal static string Escape(string? text) =>
        (text ?? "").Replace("\\", "\\\\").Replace("|", "/").Replace("\r", " ").Replace("\n", " ");

    internal static string Unescape(string? text)
    {
        if (string.IsNullOrEmpty(text) || text!.IndexOf('\\') < 0) return text ?? "";
        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\\' && i + 1 < text.Length && text[i + 1] == '\\')
            {
                sb.Append('\\');
                i++;
                continue;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    internal static async Task<string?> ReadLineBoundedAsync(
        Stream stream,
        int maxBytes,
        Encoding encoding,
        string lengthExceededMessage,
        string multiLineMessage,
        CancellationToken token)
    {
        var block = new byte[256];
        var bytes = new List<byte>(128);
        int received = 0;
        while (true)
        {
            int read = await stream.ReadAsync(block, 0, block.Length, token).ConfigureAwait(false);
            if (read == 0) break;
            int end = Array.IndexOf(block, (byte)'\n', 0, read);
            int take = end < 0 ? read : end;
            for (int index = 0; index < take; index++)
            {
                if (++received > maxBytes)
                    throw new InvalidDataException(lengthExceededMessage);
                byte value = block[index];
                if (value == (byte)'\r') continue;
                bytes.Add(value);
            }
            if (end < 0) continue;
            if (end + 1 < read)
                throw new InvalidDataException(multiLineMessage);
            break;
        }
        return bytes.Count == 0 ? null : encoding.GetString(bytes.ToArray());
    }
}
