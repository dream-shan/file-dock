#nullable enable
using System;
using System.Collections.Generic;

namespace FileDockTemperature;

internal static class HardwareControlEngineVerification
{
    internal static void Run(Action<bool, string> check)
    {
        var wmi = new FakeLenovoWmi();
        var engine = new HardwareControlEngine(wmi);

        check(engine.HandleCommand("PING") == "OK|PONG|v1", "Hardware service replies to PING");

        string readReply = engine.HandleCommand("READ");
        check(readReply.StartsWith("OK|STATE|1|Lenovo Legion WMI|2|1|1|2400|2600|5200|1|0|", StringComparison.Ordinal) &&
              readReply.Contains("0102FF00,cpu-pl1,30,115,5,65,65") &&
              readReply.Contains("0202FF00,gpu-ctgp,55,140,5,115,115"),
            "Hardware service reads Lenovo mode, fan speeds and BIOS capability limits");

        check(engine.HandleCommand("SET_FEATURE 0102FF00 80").StartsWith("ERR|", StringComparison.Ordinal) && wmi.Writes == 0,
            "Hardware service rejects custom power writes outside Custom mode");

        wmi.OnAc = false;
        check(engine.HandleCommand("SET_MODE 255").StartsWith("ERR|", StringComparison.Ordinal) &&
              engine.HandleCommand("SET_MODE 3").StartsWith("ERR|", StringComparison.Ordinal) &&
              wmi.Mode == 2,
            "Hardware service blocks Performance and Custom modes while on battery");

        wmi.OnAc = true;
        check(engine.HandleCommand("SET_MODE 255").StartsWith("OK|STATE|", StringComparison.Ordinal) && wmi.Mode == 255,
            "Hardware service switches to Custom mode on AC power");

        check(engine.HandleCommand("SET_FEATURE 0102FF00 120").StartsWith("ERR|", StringComparison.Ordinal) &&
              engine.HandleCommand("SET_FEATURE 0102FF00 25").StartsWith("ERR|", StringComparison.Ordinal) &&
              engine.HandleCommand("SET_FEATURE 0102FF00 67").StartsWith("ERR|", StringComparison.Ordinal) &&
              engine.HandleCommand("SET_FEATURE DEADBEEF 1").StartsWith("ERR|", StringComparison.Ordinal) &&
              wmi.Writes == 0,
            "Hardware service rejects out-of-range, misaligned-step and non-allowlisted feature writes");

        check(engine.HandleCommand("SET_FEATURE 0102FF00 85").StartsWith("OK|STATE|", StringComparison.Ordinal) &&
              wmi.Values[0x0102FF00] == 85 &&
              engine.HandleCommand("SET_FEATURE 04020000 1").StartsWith("OK|STATE|", StringComparison.Ordinal) &&
              wmi.Values[0x04020000] == 1,
            "Hardware service applies validated BIOS-bounded power limit and full-speed fan writes");

        string reset = engine.HandleCommand("RESET_DEFAULTS");
        check(reset.StartsWith("OK|STATE|", StringComparison.Ordinal) &&
              wmi.Mode == 2 && wmi.Values[0x0102FF00] == 65 && wmi.Values[0x04020000] == 0,
            "Reset defaults restores BIOS default values, clears full-speed fan and returns to Balance mode");

        check(engine.HandleCommand("UNKNOWN_CMD 1 2").StartsWith("ERR|", StringComparison.Ordinal) &&
              engine.HandleCommand("SET_MODE 99").StartsWith("ERR|", StringComparison.Ordinal),
            "Hardware service rejects malformed commands and invalid mode codes");

        VerifyCapabilityFiltering(check);
        VerifyResetDefaultsHonesty(check);
        VerifyClientAuthentication(check);
    }

    private static void VerifyCapabilityFiltering(Action<bool, string> check)
    {
        var filtered = HardwareControlEngine.FilterCapabilities(new (uint, int, int, int, int)[]
        {
            (0x0102FF00, -5, 115, 5, 65),   // negative minimum would underflow (uint)value
            (0x0101FF00, 30, 20, 5, 25),    // inverted range
            (0x0103FF00, 30, 0, 5, 30),     // non-positive maximum
            (0x0104FF00, 30, 100, 0, 65),   // zero step cannot be aligned
            (0x0202FF00, 55, 140, 5, 115),
            (0x0202FF00, 55, 200, 5, 115),  // duplicate id keeps the first row
            (0xDEADBEEF, 0, 100, 1, 50)     // not in the allow-list
        });
        check(filtered.Count == 1 && filtered[0x0202FF00].Max == 140,
            "Capability filtering drops negative, inverted, zero-step, duplicate and non-allowlisted BIOS rows");

        var negative = new FakeLenovoWmi
        {
            Capabilities = new (uint, int, int, int, int)[] { (0x0102FF00, -40, 115, 5, 65) }
        };
        var negativeEngine = new HardwareControlEngine(negative);
        string negativeRead = negativeEngine.HandleCommand("READ");
        check(negativeRead.StartsWith("OK|STATE|1|Lenovo Legion WMI|2|0|1|", StringComparison.Ordinal) &&
              !negativeRead.Contains("0102FF00") &&
              negativeEngine.HandleCommand("SET_FEATURE 0102FF00 65").StartsWith("ERR|", StringComparison.Ordinal) &&
              negative.Writes == 0,
            "Negative BIOS minimums are never exposed or written back as unsigned values");
    }

    private static void VerifyResetDefaultsHonesty(Action<bool, string> check)
    {
        var failing = new FakeLenovoWmi { Mode = HardwareControlEngine.ModeCustom, FailWriteId = 0x0102FF00 };
        string partial = new HardwareControlEngine(failing).HandleCommand("RESET_DEFAULTS");
        check(partial.StartsWith("OK|STATE|", StringComparison.Ordinal) &&
              partial.Contains("CPU 长期功耗上限") && partial.Contains("未能恢复默认值") &&
              failing.Mode == HardwareControlEngine.ModeBalance && failing.Values[0x04020000] == 0,
            "Reset defaults reports partially failed writes instead of claiming full success");

        var battery = new FakeLenovoWmi { Mode = HardwareControlEngine.ModeCustom, OnAc = false };
        battery.Values[0x0102FF00] = 90;
        string batteryReply = new HardwareControlEngine(battery).HandleCommand("RESET_DEFAULTS");
        check(batteryReply.StartsWith("OK|STATE|", StringComparison.Ordinal) &&
              batteryReply.Contains("电池供电") &&
              battery.Values[0x0102FF00] == 90 && battery.Values[0x04020000] == 0 &&
              battery.Mode == HardwareControlEngine.ModeBalance,
            "Reset defaults skips AC-only power-limit writes on battery and says so");

        var balanced = new FakeLenovoWmi { Mode = HardwareControlEngine.ModeBalance };
        balanced.Values[0x0102FF00] = 90;
        string balancedReply = new HardwareControlEngine(balanced).HandleCommand("RESET_DEFAULTS");
        check(balancedReply.StartsWith("OK|STATE|", StringComparison.Ordinal) &&
              balanced.Values[0x0102FF00] == 90 && balanced.Mode == HardwareControlEngine.ModeBalance,
            "Reset defaults leaves custom limits untouched outside Custom mode");
    }

    private static void VerifyClientAuthentication(Action<bool, string> check)
    {
        const string validHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        const string otherHash = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        const string allowedPath = @"C:\Apps\FileDock\FileDock.exe";

        var parsed = PipeClientAuthenticator.ParseBindingJson("{\"path\":\"C:\\\\Apps\\\\FileDock\\\\FileDock.exe\",\"sha256\":\"" + validHash.ToUpperInvariant() + "\"}");
        check(parsed != null &&
              string.Equals(parsed.Path, allowedPath, StringComparison.OrdinalIgnoreCase) &&
              parsed.Sha256 == validHash,
            "Allowed client binding JSON parses escaped Windows paths and normalizes SHA-256");

        check(PipeClientAuthenticator.ParseBindingJson("{\"path\":\"C:\\\\Apps\\\\Other.exe\",\"sha256\":\"" + validHash + "\"}") == null &&
              PipeClientAuthenticator.ParseBindingJson("{\"path\":\"C:\\\\Apps\\\\FileDock\\\\FileDock.exe\",\"sha256\":\"short\"}") == null,
            "Allowed client binding rejects non-FileDock executables and malformed SHA-256 values");

        ClientProcessInfo MakeClient(
            uint pid = 1234,
            uint session = 1,
            uint activeConsole = 1,
            bool elevated = false,
            bool appContainer = false,
            uint integrityRid = PipeClientAuthenticator.SecurityMandatoryMediumRid,
            string imagePath = allowedPath) =>
            new ClientProcessInfo(pid, session, activeConsole, elevated, appContainer, integrityRid, imagePath, 1000L, 4096L, 2000L);

        check(PipeClientAuthenticator.EvaluateTemperatureClient(MakeClient()).Allowed &&
              !PipeClientAuthenticator.EvaluateTemperatureClient(MakeClient(integrityRid: 0x1000)).Allowed &&
              !PipeClientAuthenticator.EvaluateTemperatureClient(MakeClient(appContainer: true)).Allowed &&
              !PipeClientAuthenticator.EvaluateTemperatureClient(MakeClient(session: 0)).Allowed,
            "Temperature pipe rejects low-integrity, AppContainer and session-0 clients");

        var binding = new AllowedClientBinding(allowedPath, validHash);
        int hashCalls = 0;
        var cache = new HardwareClientCache();
        Func<string, string?> goodHash = _ => { hashCalls++; return validHash; };

        check(!PipeClientAuthenticator.EvaluateHardwareClient(MakeClient(), null, goodHash, cache).Allowed,
            "Hardware control pipe fails closed when no administrator client binding exists");
        check(!PipeClientAuthenticator.TryBuildClientFlags(null, null, out _, out bool unknownContainer) && unknownContainer &&
              !PipeClientAuthenticator.TryBuildClientFlags(0, null, out _, out _) &&
              !PipeClientAuthenticator.TryBuildClientFlags(null, 0, out _, out _),
            "Unreadable token flags fail closed instead of looking like a plain interactive client");
        check(PipeClientAuthenticator.TryBuildClientFlags(1, 0, out bool elevatedFlag, out bool containerFlag) &&
              elevatedFlag && !containerFlag,
            "Readable token flags report elevation and AppContainer membership accurately");
        check(!PipeClientAuthenticator.EvaluateHardwareClient(MakeClient(integrityRid: 0x1000), binding, goodHash, cache).Allowed &&
              !PipeClientAuthenticator.EvaluateHardwareClient(MakeClient(appContainer: true), binding, goodHash, cache).Allowed,
            "Hardware control pipe rejects low-integrity and AppContainer clients");
        check(!PipeClientAuthenticator.EvaluateHardwareClient(MakeClient(session: 2, activeConsole: 1, elevated: false), binding, goodHash, cache).Allowed &&
              PipeClientAuthenticator.EvaluateHardwareClient(MakeClient(session: 2, activeConsole: 1, elevated: true), binding, goodHash, cache).Allowed,
            "Hardware control pipe restricts non-console sessions unless caller is elevated");
        check(!PipeClientAuthenticator.EvaluateHardwareClient(
                  MakeClient(session: 2, activeConsole: 0xFFFFFFFF, elevated: false), binding, goodHash, cache).Allowed &&
              PipeClientAuthenticator.EvaluateHardwareClient(
                  MakeClient(session: 2, activeConsole: 0xFFFFFFFF, elevated: true), binding, goodHash, cache).Allowed,
            "Hardware control pipe fails closed when no console session is active and caller is not elevated");
        check(!PipeClientAuthenticator.EvaluateHardwareClient(MakeClient(imagePath: @"C:\Temp\FileDock.exe"), binding, goodHash, cache).Allowed,
            "Hardware control pipe rejects renamed FileDock executables outside the bound path");
        check(!PipeClientAuthenticator.EvaluateHardwareClient(MakeClient(), binding, _ => otherHash, new HardwareClientCache()).Allowed,
            "Hardware control pipe rejects clients whose SHA-256 differs from the bound binary");

        hashCalls = 0;
        var freshCache = new HardwareClientCache();
        check(PipeClientAuthenticator.EvaluateHardwareClient(MakeClient(), binding, goodHash, freshCache).Allowed &&
              PipeClientAuthenticator.EvaluateHardwareClient(MakeClient(), binding, goodHash, freshCache).Allowed &&
              hashCalls == 1,
            "Hardware control pipe allows verified bound clients and caches per-process hash verification");

        bool crFloodRejected = false;
        try
        {
            using var flood = new System.IO.MemoryStream(System.Text.Encoding.ASCII.GetBytes(new string('\r', 600) + "\n"));
            _ = PipeLineReader.ReadLineBoundedAsync(flood, 512, System.Text.Encoding.UTF8, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (System.IO.InvalidDataException) { crFloodRejected = true; }
        using (var normal = new System.IO.MemoryStream(System.Text.Encoding.ASCII.GetBytes("PING\r\n")))
        {
            string? line = PipeLineReader.ReadLineBoundedAsync(normal, 512, System.Text.Encoding.UTF8, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            check(crFloodRejected && line == "PING",
                "Service pipe line reader rejects CR-only floods beyond maxBytes while trimming normal CRLF");
        }

        // Batch apply: single transaction validation + write + zero-RPM fan visibility
        var batchWmi = new FakeLenovoWmi { Mode = 2, Fan1 = 0, Fan2 = 0 };
        var batchEngine = new HardwareControlEngine(batchWmi);
        string zeroRpmRead = batchEngine.HandleCommand("READ");
        check(zeroRpmRead.StartsWith("OK|STATE|1|Lenovo Legion WMI|2|1|1|0|0|5200|", StringComparison.Ordinal),
            "Zero-RPM stopped fans are preserved as 0 instead of being dropped as unavailable");

        int beforeInvalid = batchWmi.Writes;
        string badBatch = batchEngine.HandleCommand("APPLY_BATCH 255 1 0102FF00=80,0202FF00=999");
        check(badBatch.StartsWith("ERR|", StringComparison.Ordinal) && batchWmi.Writes == beforeInvalid && batchWmi.Mode == 2,
            "APPLY_BATCH rejects out-of-range parameters up front without performing any partial writes");

        string goodBatch = batchEngine.HandleCommand("APPLY_BATCH 255 1 0102FF00=80,0202FF00=125");
        check(goodBatch.StartsWith("OK|STATE|1|", StringComparison.Ordinal) && batchWmi.Mode == 255 &&
              batchWmi.Values[0x0102FF00] == 80 && batchWmi.Values[0x0202FF00] == 125 && batchWmi.Values[0x04020000] == 1,
            "APPLY_BATCH switches mode, writes validated power limits and enables full-speed fan in one transaction");

        batchWmi.FailWriteId = 0x0202FF00;
        string partialBatch = batchEngine.HandleCommand("APPLY_BATCH 255 -1 0102FF00=85,0202FF00=130");
        check(partialBatch.StartsWith("OK|STATE|1|", StringComparison.Ordinal) && partialBatch.Contains("部分参数未能写入") &&
              batchWmi.Values[0x0102FF00] == 85,
            "APPLY_BATCH reports partial feature write failures transparently while returning refreshed state");
    }

    private sealed class FakeLenovoWmi : ILenovoWmiTransport
    {
        internal bool OnAc = true;
        internal int Mode = 2;
        internal int Fan1 = 2400;
        internal int Fan2 = 2600;
        internal int Writes;
        internal uint FailWriteId;
        internal IReadOnlyList<(uint Id, int Min, int Max, int Step, int DefaultValue)>? Capabilities;
        internal readonly Dictionary<uint, int> Values = new()
        {
            [0x0102FF00] = 65,
            [0x0202FF00] = 115,
            [0x04020000] = 0
        };

        public bool HasGameZone() => true;
        public bool IsAcPowerConnected() => OnAc;
        public int? GetSmartFanMode() => Mode;
        public void SetSmartFanMode(int mode) => Mode = mode;
        public int? GetFan1Speed() => Fan1;
        public int? GetFan2Speed() => Fan2;
        public int? GetFanMaxSpeed() => 5200;

        public IReadOnlyList<(uint Id, int Min, int Max, int Step, int DefaultValue)> ReadCapabilityData01() =>
            Capabilities ?? new (uint, int, int, int, int)[]
            {
                (0x0102FF00, 30, 115, 5, 65),
                (0x0102FF00, 30, 115, 5, 65),
                (0x0202FF00, 55, 140, 5, 115)
            };

        public int? GetFeatureValue(uint id) => Values.TryGetValue(id, out int v) ? v : null;

        public void SetFeatureValue(uint id, int value)
        {
            if (FailWriteId != 0 && id == FailWriteId)
                throw new InvalidOperationException("fixture-write");
            Writes++;
            Values[id] = value;
        }
    }
}
