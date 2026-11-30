#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FileDockTemperature;

internal sealed class AllowedClientBinding
{
    internal string Path { get; }
    internal string Sha256 { get; }

    internal AllowedClientBinding(string path, string sha256)
    {
        Path = path;
        Sha256 = sha256;
    }
}

internal sealed class ClientProcessInfo
{
    internal uint Pid { get; }
    internal uint SessionId { get; }
    internal uint ActiveConsoleSessionId { get; }
    internal bool IsElevated { get; }
    internal bool IsAppContainer { get; }
    internal uint IntegrityRid { get; }
    internal string ImagePath { get; }
    internal long StartTimeTicks { get; }
    internal long FileLength { get; }
    internal long LastWriteTicks { get; }

    internal ClientProcessInfo(
        uint pid,
        uint sessionId,
        uint activeConsoleSessionId,
        bool isElevated,
        bool isAppContainer,
        uint integrityRid,
        string imagePath,
        long startTimeTicks,
        long fileLength,
        long lastWriteTicks)
    {
        Pid = pid;
        SessionId = sessionId;
        ActiveConsoleSessionId = activeConsoleSessionId;
        IsElevated = isElevated;
        IsAppContainer = isAppContainer;
        IntegrityRid = integrityRid;
        ImagePath = imagePath;
        StartTimeTicks = startTimeTicks;
        FileLength = fileLength;
        LastWriteTicks = lastWriteTicks;
    }
}

internal sealed class ClientAuthResult
{
    internal bool Allowed { get; }
    internal string Reason { get; }

    private ClientAuthResult(bool allowed, string reason)
    {
        Allowed = allowed;
        Reason = reason;
    }

    internal static ClientAuthResult Allow() => new ClientAuthResult(true, "");
    internal static ClientAuthResult Deny(string reason) => new ClientAuthResult(false, reason);
}

internal sealed class HardwareClientCache
{
    private readonly object _gate = new object();
    private readonly Dictionary<string, string> _verified = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    internal bool IsVerified(ClientProcessInfo client, string expectedSha256)
    {
        string key = BuildKey(client);
        lock (_gate)
        {
            return _verified.TryGetValue(key, out string? sha256) &&
                   string.Equals(sha256, expectedSha256, StringComparison.OrdinalIgnoreCase);
        }
    }

    internal void Remember(ClientProcessInfo client, string verifiedSha256)
    {
        string key = BuildKey(client);
        lock (_gate)
        {
            if (_verified.Count >= 8) _verified.Clear();
            _verified[key] = verifiedSha256;
        }
    }

    private static string BuildKey(ClientProcessInfo client) =>
        client.Pid.ToString() + "|" + client.StartTimeTicks.ToString() + "|" +
        client.FileLength.ToString() + "|" + client.LastWriteTicks.ToString() + "|" +
        PipeClientAuthenticator.NormalizePath(client.ImagePath);
}

internal sealed class PipeClientAuthenticator
{
    internal const uint SecurityMandatoryMediumRid = 0x2000;
    internal const string BindingFileName = "allowed-client.json";

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenElevationClass = 20;
    private const int TokenIntegrityLevelClass = 25;
    private const int TokenIsAppContainerClass = 29;
    private const uint InvalidSessionId = 0xFFFFFFFF;

    private readonly string _bindingPath;
    private readonly object _bindingGate = new object();
    private readonly HardwareClientCache _cache = new HardwareClientCache();
    private AllowedClientBinding? _cachedBinding;
    private long _cachedBindingLength = -1;
    private long _cachedBindingWriteTicks = -1;

    internal PipeClientAuthenticator(string? bindingPath = null)
    {
        _bindingPath = bindingPath ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, BindingFileName);
    }

    internal ClientAuthResult AuthenticateTemperaturePipe(NamedPipeServerStream pipe)
    {
        var client = InspectPipeClient(pipe);
        if (client == null)
            return ClientAuthResult.Deny("无法验证客户端进程身份。");
        return EvaluateTemperatureClient(client);
    }

    internal ClientAuthResult AuthenticateHardwarePipe(NamedPipeServerStream pipe)
    {
        var client = InspectPipeClient(pipe);
        if (client == null)
            return ClientAuthResult.Deny("无法验证客户端进程身份。");
        return EvaluateHardwareClient(client, LoadBinding(), ComputeFileSha256, _cache);
    }

    internal static ClientAuthResult EvaluateTemperatureClient(ClientProcessInfo client)
    {
        if (client.Pid <= 4)
            return ClientAuthResult.Deny("拒绝未知客户端进程。");
        if (client.IsAppContainer || client.IntegrityRid < SecurityMandatoryMediumRid)
            return ClientAuthResult.Deny("低完整性或沙盒进程无权访问服务。");
        if (client.SessionId == 0)
            return ClientAuthResult.Deny("仅允许交互式会话访问温度服务。");
        return ClientAuthResult.Allow();
    }

    internal static ClientAuthResult EvaluateHardwareClient(
        ClientProcessInfo client,
        AllowedClientBinding? binding,
        Func<string, string?> computeSha256,
        HardwareClientCache? cache = null)
    {
        if (client.Pid <= 4)
            return ClientAuthResult.Deny("拒绝未知客户端进程。");
        if (client.IsAppContainer || client.IntegrityRid < SecurityMandatoryMediumRid)
            return ClientAuthResult.Deny("低完整性或沙盒进程无权控制硬件。");
        if (client.SessionId == 0 ||
            (client.ActiveConsoleSessionId == InvalidSessionId && !client.IsElevated) ||
            (client.ActiveConsoleSessionId != InvalidSessionId &&
             client.SessionId != client.ActiveConsoleSessionId &&
             !client.IsElevated))
        {
            return ClientAuthResult.Deny("仅允许当前控制台会话中的已授权文件坞控制硬件。");
        }
        if (binding == null)
            return ClientAuthResult.Deny("提权服务尚未完成主程序授权绑定，请以管理员身份重新运行 Install.ps1。");

        string normalizedClient = NormalizePath(client.ImagePath);
        string normalizedAllowed = NormalizePath(binding.Path);
        if (normalizedClient.Length == 0 ||
            !string.Equals(normalizedClient, normalizedAllowed, StringComparison.OrdinalIgnoreCase))
        {
            return ClientAuthResult.Deny("未授权的客户端程序路径，请使用已绑定位置的文件坞或重新运行 Install.ps1。");
        }

        if (cache != null && cache.IsVerified(client, binding.Sha256))
            return ClientAuthResult.Allow();

        string? actualSha256 = computeSha256(client.ImagePath);
        if (!IsValidSha256(actualSha256) || !FixedTimeEqualsAsciiIgnoreCase(actualSha256!, binding.Sha256))
            return ClientAuthResult.Deny("主程序校验和与已授权绑定不一致，升级后请以管理员身份重新运行 Install.ps1。");

        cache?.Remember(client, binding.Sha256);
        return ClientAuthResult.Allow();
    }

    internal static AllowedClientBinding? ParseBindingJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 8192)
            return null;

        var fields = ParseFlatJsonStrings(json);
        if (fields == null)
            return null;

        if (!fields.TryGetValue("path", out string? path) ||
            !fields.TryGetValue("sha256", out string? sha256))
            return null;

        string normalized = NormalizePath(path);
        if (normalized.Length == 0 ||
            !Path.IsPathRooted(normalized) ||
            !string.Equals(Path.GetFileName(normalized), "FileDock.exe", StringComparison.OrdinalIgnoreCase))
            return null;

        if (!IsValidSha256(sha256))
            return null;

        return new AllowedClientBinding(normalized, sha256.ToLowerInvariant());
    }

    internal static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";
        try
        {
            return Path.GetFullPath(path!.Trim());
        }
        catch
        {
            return "";
        }
    }

    internal static bool IsValidSha256(string? value)
    {
        if (string.IsNullOrEmpty(value) || value!.Length != 64)
            return false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!hex) return false;
        }
        return true;
    }

    private AllowedClientBinding? LoadBinding()
    {
        lock (_bindingGate)
        {
            try
            {
                if (!File.Exists(_bindingPath))
                {
                    _cachedBinding = null;
                    _cachedBindingLength = -1;
                    _cachedBindingWriteTicks = -1;
                    return null;
                }

                var info = new FileInfo(_bindingPath);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length <= 0 || info.Length > 8192)
                {
                    _cachedBinding = null;
                    return null;
                }

                if (_cachedBinding != null &&
                    info.Length == _cachedBindingLength &&
                    info.LastWriteTimeUtc.Ticks == _cachedBindingWriteTicks)
                {
                    return _cachedBinding;
                }

                string content = File.ReadAllText(_bindingPath, Encoding.UTF8);
                _cachedBinding = ParseBindingJson(content);
                _cachedBindingLength = info.Length;
                _cachedBindingWriteTicks = info.LastWriteTimeUtc.Ticks;
                return _cachedBinding;
            }
            catch
            {
                _cachedBinding = null;
                return null;
            }
        }
    }

    private static string? ComputeFileSha256(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(stream);
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }
        catch
        {
            return null;
        }
    }

    private static ClientProcessInfo? InspectPipeClient(NamedPipeServerStream pipe)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid) || pid <= 4)
            return null;

        IntPtr process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process == IntPtr.Zero)
            return null;

        IntPtr token = IntPtr.Zero;
        try
        {
            if (!ProcessIdToSessionId(pid, out uint sessionId))
                return null;
            if (!GetProcessTimes(process, out long creationTicks, out _, out _, out _))
                return null;

            var pathBuilder = new StringBuilder(1024);
            uint capacity = (uint)pathBuilder.Capacity;
            if (!QueryFullProcessImageName(process, 0, pathBuilder, ref capacity) || capacity == 0)
                return null;
            string imagePath = pathBuilder.ToString();

            if (!OpenProcessToken(process, TokenQuery, out token))
                return null;

            // Fail closed: a token we cannot inspect must never be treated as an
            // ordinary interactive client. Previously a failed read returned 0,
            // which silently looked like "not elevated, not AppContainer".
            if (!TryReadTokenDword(token, TokenElevationClass, out int elevationValue) ||
                !TryReadTokenDword(token, TokenIsAppContainerClass, out int appContainerValue))
                return null;
            if (!TryBuildClientFlags(elevationValue, appContainerValue, out bool isElevated, out bool isAppContainer))
                return null;
            uint integrityRid = ReadTokenIntegrityRid(token);
            uint activeConsoleSession = WTSGetActiveConsoleSessionId();

            long fileLength = 0;
            long lastWriteTicks = 0;
            try
            {
                var fileInfo = new FileInfo(imagePath);
                if (fileInfo.Exists)
                {
                    fileLength = fileInfo.Length;
                    lastWriteTicks = fileInfo.LastWriteTimeUtc.Ticks;
                }
            }
            catch
            {
                // Non-fatal: cache key falls back to zeros and hash check still runs.
            }

            return new ClientProcessInfo(
                pid,
                sessionId,
                activeConsoleSession,
                isElevated,
                isAppContainer,
                integrityRid,
                imagePath,
                creationTicks,
                fileLength,
                lastWriteTicks);
        }
        finally
        {
            if (token != IntPtr.Zero) CloseHandle(token);
            CloseHandle(process);
        }
    }

    // Converts raw TOKEN_ELEVATION / TOKEN_IS_APP_CONTAINER values into client flags.
    // A missing value means the token could not be inspected, so the caller must
    // reject the client instead of assuming the least dangerous interpretation.
    internal static bool TryBuildClientFlags(int? elevationValue, int? appContainerValue,
        out bool isElevated, out bool isAppContainer)
    {
        isElevated = elevationValue is int elevation && elevation != 0;
        isAppContainer = appContainerValue is not int container || container != 0;
        return elevationValue.HasValue && appContainerValue.HasValue;
    }

    private static bool TryReadTokenDword(IntPtr token, int infoClass, out int value)
    {
        value = 0;
        IntPtr buffer = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            if (!GetTokenInformation(token, infoClass, buffer, sizeof(int), out _))
                return false;
            value = Marshal.ReadInt32(buffer);
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static uint ReadTokenIntegrityRid(IntPtr token)
    {
        GetTokenInformation(token, TokenIntegrityLevelClass, IntPtr.Zero, 0, out int required);
        if (required <= 0 || required > 4096)
            return 0;

        IntPtr buffer = Marshal.AllocHGlobal(required);
        try
        {
            if (!GetTokenInformation(token, TokenIntegrityLevelClass, buffer, required, out _))
                return 0;
            // TOKEN_MANDATORY_LABEL starts with SID_AND_ATTRIBUTES whose first field is PSID.
            IntPtr sid = Marshal.ReadIntPtr(buffer);
            if (sid == IntPtr.Zero)
                return 0;
            IntPtr countPtr = GetSidSubAuthorityCount(sid);
            if (countPtr == IntPtr.Zero)
                return 0;
            byte subAuthorityCount = Marshal.ReadByte(countPtr);
            if (subAuthorityCount == 0)
                return 0;
            IntPtr ridPtr = GetSidSubAuthority(sid, (uint)(subAuthorityCount - 1));
            return ridPtr == IntPtr.Zero ? 0u : unchecked((uint)Marshal.ReadInt32(ridPtr));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool FixedTimeEqualsAsciiIgnoreCase(string a, string b)
    {
        if (a.Length != b.Length)
            return false;
        int diff = 0;
        for (int i = 0; i < a.Length; i++)
        {
            char ca = char.ToLowerInvariant(a[i]);
            char cb = char.ToLowerInvariant(b[i]);
            diff |= ca ^ cb;
        }
        return diff == 0;
    }

    private static Dictionary<string, string>? ParseFlatJsonStrings(string json)
    {
        int index = 0;
        SkipWhitespace(json, ref index);
        if (index >= json.Length || json[index] != '{')
            return null;
        index++;

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            SkipWhitespace(json, ref index);
            if (index >= json.Length)
                return null;
            if (json[index] == '}')
            {
                index++;
                SkipWhitespace(json, ref index);
                return index == json.Length ? result : null;
            }

            if (result.Count > 0)
            {
                if (json[index] != ',') return null;
                index++;
                SkipWhitespace(json, ref index);
            }

            if (!TryReadJsonString(json, ref index, out string? key) || key == null)
                return null;
            SkipWhitespace(json, ref index);
            if (index >= json.Length || json[index] != ':')
                return null;
            index++;
            SkipWhitespace(json, ref index);
            if (!TryReadJsonString(json, ref index, out string? value) || value == null)
                return null;
            result[key] = value;
        }
    }

    private static void SkipWhitespace(string text, ref int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index]))
            index++;
    }

    private static bool TryReadJsonString(string text, ref int index, out string? value)
    {
        value = null;
        if (index >= text.Length || text[index] != '"')
            return false;
        index++;
        var sb = new StringBuilder();
        while (index < text.Length)
        {
            char c = text[index++];
            if (c == '"')
            {
                value = sb.ToString();
                return true;
            }
            if (c < 0x20)
                return false;
            if (c != '\\')
            {
                sb.Append(c);
                continue;
            }
            if (index >= text.Length)
                return false;
            char escaped = text[index++];
            switch (escaped)
            {
                case '"': sb.Append('"'); break;
                case '\\': sb.Append('\\'); break;
                case '/': sb.Append('/'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'u':
                    if (index + 4 > text.Length) return false;
                    if (!ushort.TryParse(text.Substring(index, 4), System.Globalization.NumberStyles.HexNumber,
                            System.Globalization.CultureInfo.InvariantCulture, out ushort codeUnit))
                        return false;
                    sb.Append((char)codeUnit);
                    index += 4;
                    break;
                default:
                    return false;
            }
        }
        return false;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder exeName, ref uint size);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint desiredAccess, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int tokenInfoClass, IntPtr tokenInfo, int tokenInfoLength, out int returnLength);

    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);

    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint subAuthority);
}
