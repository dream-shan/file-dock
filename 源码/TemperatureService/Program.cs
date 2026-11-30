using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FileDockTemperature;

// Local-only elevated helper service with two isolated pipes:
// 1. FileDock.Temperature.v1: read-only CPU temperature sampling (no periodic timer).
// 2. FileDock.HardwareControl.v1: BIOS-bounded Lenovo Legion performance control,
//    restricted to the administrator-bound FileDock.exe client (path + SHA-256 + IL/session check).
internal sealed class TemperatureService : ServiceBase
{
    private const int MaxHardwareCommandBytes = 512;
    // A rejected pipe client costs almost nothing to trigger, so the accept loop
    // must not spin. The delay is deliberately short and jittered so a legitimate
    // client retrying after an upgrade still connects quickly.
    private const int AuthBackoffMinMilliseconds = 50;
    private const int AuthBackoffMaxMilliseconds = 150;
    private const int FailureBackoffMilliseconds = 250;
    private static readonly Random BackoffRandom = new Random();
    private readonly CancellationTokenSource _stop = new();
    private readonly object _hardwareGate = new();
    private readonly TemperatureDiagnosticLog _diagnostics = new();
    private readonly PipeClientAuthenticator _authenticator = new();
    private Task? _worker;
    private Task? _hardwareWorker;
    private readonly CpuTemperatureSampler _sampler;
    private readonly HardwareControlEngine _hardware = new(new WindowsLenovoWmiTransport());

    public TemperatureService()
    {
        ServiceName = "FileDockTemperature";
        CanStop = true; CanShutdown = true; AutoLog = false;
        _sampler = new CpuTemperatureSampler(() => new ComputerTemperatureHardware(), _diagnostics.Write);
    }
    public static int Main(string[] args)
    {
        Run(new TemperatureService());
        return 0;
    }
    protected override void OnStart(string[] args)
    {
        _worker = Task.Run(Serve);
        _hardwareWorker = Task.Run(ServeHardwareControl);
    }
    protected override void OnShutdown() => OnStop();
    protected override void OnStop()
    {
        _stop.Cancel();
        try { Task.WaitAll(new[] { _worker ?? Task.CompletedTask, _hardwareWorker ?? Task.CompletedTask }, 5000); }
        catch (AggregateException) { }
    }
    private static PipeSecurity CreateLocalPipeSecurity()
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return security;
    }
    private async Task Serve()
    {
        var security = CreateLocalPipeSecurity();
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream("FileDock.Temperature.v1", PipeDirection.InOut, 2,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 256, 256, security);
                    // .NET Framework does not reliably cancel an already pending
                    // pipe read from its token alone. Closing the handle does.
                    using var stopRegistration = _stop.Token.Register(() => pipe.Dispose());
                    await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                    var auth = _authenticator.AuthenticateTemperaturePipe(pipe);
                    if (!auth.Allowed)
                    {
                        _diagnostics.Write("auth", new UnauthorizedAccessException());
                        await Task.Delay(NextAuthBackoffMilliseconds(), _stop.Token).ConfigureAwait(false);
                        continue;
                    }
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    using var timeoutRegistration = deadline.Token.Register(() => pipe.Dispose());
                    deadline.CancelAfter(1500);
                    var request = new byte[1];
                    if (await pipe.ReadAsync(request, 0, 1, deadline.Token).ConfigureAwait(false) != 1 || request[0] > 1) continue;
                    deadline.CancelAfter(8000);
                    if (request[0] == 1) _sampler.Sample();
                    var response = new byte[16];
                    Buffer.BlockCopy(BitConverter.GetBytes(_sampler.Temperature), 0, response, 0, 8);
                    Buffer.BlockCopy(BitConverter.GetBytes(_sampler.Samples), 0, response, 8, 8);
                    await pipe.WriteAsync(response, 0, response.Length, deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (IOException) { if (!_stop.IsCancellationRequested) await Task.Delay(100, _stop.Token).ConfigureAwait(false); }
                catch (UnauthorizedAccessException) { await Task.Delay(1000, _stop.Token).ConfigureAwait(false); }
                catch (Exception error)
                {
                    _diagnostics.Write("update", error);
                    if (!_stop.IsCancellationRequested)
                        await Task.Delay(FailureBackoffMilliseconds, _stop.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
        finally { _sampler.Dispose(); }
    }
    private async Task ServeHardwareControl()
    {
        var security = CreateLocalPipeSecurity();
        var utf8 = new UTF8Encoding(false);
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream("FileDock.HardwareControl.v1", PipeDirection.InOut, 2,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, security);
                    using var stopRegistration = _stop.Token.Register(() => pipe.Dispose());
                    await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    using var timeoutRegistration = deadline.Token.Register(() => pipe.Dispose());
                    deadline.CancelAfter(1500);

                    var auth = _authenticator.AuthenticateHardwarePipe(pipe);
                    if (!auth.Allowed)
                    {
                        _diagnostics.Write("auth", new UnauthorizedAccessException());
                        byte[] denied = utf8.GetBytes("ERR|" + HardwareControlEngine.Escape(auth.Reason) + "\n");
                        await pipe.WriteAsync(denied, 0, denied.Length, deadline.Token).ConfigureAwait(false);
                        await pipe.FlushAsync(deadline.Token).ConfigureAwait(false);
                        await Task.Delay(NextAuthBackoffMilliseconds(), _stop.Token).ConfigureAwait(false);
                        continue;
                    }

                    string? command = await PipeLineReader.ReadLineBoundedAsync(pipe, MaxHardwareCommandBytes, utf8, deadline.Token).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(command)) continue;

                    deadline.CancelAfter(8000);
                    string reply;
                    lock (_hardwareGate)
                    {
                        reply = _hardware.HandleCommand(command!.Trim()) + "\n";
                    }
                    byte[] payload = utf8.GetBytes(reply);
                    await pipe.WriteAsync(payload, 0, payload.Length, deadline.Token).ConfigureAwait(false);
                    await pipe.FlushAsync(deadline.Token).ConfigureAwait(false);
                }
                catch (InvalidDataException) { }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (IOException) { if (!_stop.IsCancellationRequested) await Task.Delay(100, _stop.Token).ConfigureAwait(false); }
                catch (UnauthorizedAccessException) { await Task.Delay(1000, _stop.Token).ConfigureAwait(false); }
                catch (Exception error)
                {
                    _diagnostics.Write("update", error);
                    if (!_stop.IsCancellationRequested)
                        await Task.Delay(FailureBackoffMilliseconds, _stop.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private static int NextAuthBackoffMilliseconds()
    {
        lock (BackoffRandom)
            return BackoffRandom.Next(AuthBackoffMinMilliseconds, AuthBackoffMaxMilliseconds + 1);
    }
}

internal static class PipeLineReader
{
    internal static async Task<string?> ReadLineBoundedAsync(Stream stream, int maxBytes, Encoding encoding, CancellationToken token)
    {
        // Read in blocks: one ReadAsync per byte meant a syscall per character of
        // every command. The pipe protocol is strictly one line per request, so a
        // second line in the same block would be lost and is rejected instead.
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
                    throw new InvalidDataException("Command exceeded maximum length.");
                byte value = block[index];
                if (value == (byte)'\r') continue;
                bytes.Add(value);
            }
            if (end < 0) continue;
            if (end + 1 < read) throw new InvalidDataException("Received more than one command line in a single read.");
            break;
        }
        return bytes.Count == 0 ? null : encoding.GetString(bytes.ToArray());
    }
}
