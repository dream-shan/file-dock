using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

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
    private static NamedPipeServerStream CreatePipeServer(string name, int bufferSize, PipeSecurity security) =>
        new NamedPipeServerStream(name, PipeDirection.InOut, 2,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, bufferSize, bufferSize, security);

    private static void ResetOrReplacePipe(ref NamedPipeServerStream? pipe, string name, int bufferSize, PipeSecurity security, bool forceReplace)
    {
        if (pipe == null) return;
        if (!forceReplace)
        {
            try
            {
                if (pipe.IsConnected) pipe.Disconnect();
                return;
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            catch (IOException) { }
        }
        NamedPipeServerStream? replacement = null;
        try { replacement = CreatePipeServer(name, bufferSize, security); }
        catch { /* Handled on the next loop iteration with backoff. */ }
        try { pipe.Dispose(); } catch { }
        pipe = replacement;
    }

    private async Task Serve()
    {
        var security = CreateLocalPipeSecurity();
        NamedPipeServerStream? pipe = null;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                bool forceReplace = false;
                try
                {
                    pipe ??= CreatePipeServer("FileDock.Temperature.v1", 256, security);
                    var activePipe = pipe;
                    // .NET Framework does not reliably cancel an already pending
                    // pipe read from its token alone. Closing the handle does.
                    using var stopRegistration = _stop.Token.Register(() => { try { activePipe.Dispose(); } catch { } });
                    await activePipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                    var auth = _authenticator.AuthenticateTemperaturePipe(activePipe);
                    if (!auth.Allowed)
                    {
                        _diagnostics.Write("auth", new UnauthorizedAccessException());
                        ResetOrReplacePipe(ref pipe, "FileDock.Temperature.v1", 256, security, forceReplace: false);
                        await Task.Delay(NextAuthBackoffMilliseconds(), _stop.Token).ConfigureAwait(false);
                        continue;
                    }
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    using var timeoutRegistration = deadline.Token.Register(() => { try { activePipe.Dispose(); } catch { } });
                    deadline.CancelAfter(1500);
                    var request = new byte[1];
                    if (await activePipe.ReadAsync(request, 0, 1, deadline.Token).ConfigureAwait(false) != 1 || request[0] > 1)
                    {
                        ResetOrReplacePipe(ref pipe, "FileDock.Temperature.v1", 256, security, forceReplace: false);
                        continue;
                    }
                    deadline.CancelAfter(8000);
                    if (request[0] == 1) _sampler.Sample();
                    var response = new byte[16];
                    Buffer.BlockCopy(BitConverter.GetBytes(_sampler.Temperature), 0, response, 0, 8);
                    Buffer.BlockCopy(BitConverter.GetBytes(_sampler.Samples), 0, response, 8, 8);
                    await activePipe.WriteAsync(response, 0, response.Length, deadline.Token).ConfigureAwait(false);
                    ResetOrReplacePipe(ref pipe, "FileDock.Temperature.v1", 256, security, forceReplace: false);
                }
                catch (OperationCanceledException) { forceReplace = true; }
                catch (ObjectDisposedException) { forceReplace = true; }
                catch (IOException)
                {
                    ResetOrReplacePipe(ref pipe, "FileDock.Temperature.v1", 256, security, forceReplace: true);
                    if (!_stop.IsCancellationRequested) await Task.Delay(100, _stop.Token).ConfigureAwait(false);
                }
                catch (UnauthorizedAccessException)
                {
                    try { pipe?.Dispose(); } catch { }
                    pipe = null;
                    await Task.Delay(1000, _stop.Token).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    _diagnostics.Write("update", error);
                    ResetOrReplacePipe(ref pipe, "FileDock.Temperature.v1", 256, security, forceReplace: true);
                    if (!_stop.IsCancellationRequested)
                        await Task.Delay(FailureBackoffMilliseconds, _stop.Token).ConfigureAwait(false);
                }
                finally
                {
                    if (forceReplace && !_stop.IsCancellationRequested)
                        ResetOrReplacePipe(ref pipe, "FileDock.Temperature.v1", 256, security, forceReplace: true);
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            try { pipe?.Dispose(); } catch { }
            _sampler.Dispose();
        }
    }
    private async Task ServeHardwareControl()
    {
        var security = CreateLocalPipeSecurity();
        var utf8 = new UTF8Encoding(false);
        NamedPipeServerStream? pipe = null;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                bool forceReplace = false;
                try
                {
                    pipe ??= CreatePipeServer("FileDock.HardwareControl.v1", 4096, security);
                    var activePipe = pipe;
                    using var stopRegistration = _stop.Token.Register(() => { try { activePipe.Dispose(); } catch { } });
                    await activePipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    using var timeoutRegistration = deadline.Token.Register(() => { try { activePipe.Dispose(); } catch { } });
                    deadline.CancelAfter(1500);

                    var auth = _authenticator.AuthenticateHardwarePipe(activePipe);
                    if (!auth.Allowed)
                    {
                        _diagnostics.Write("auth", new UnauthorizedAccessException());
                        byte[] denied = utf8.GetBytes("ERR|" + HardwareControlEngine.Escape(auth.Reason) + "\n");
                        // Never block on FlushAsync for unauthenticated clients: a malicious client
                        // that connects without reading would stall the single accept loop.
                        try { await activePipe.WriteAsync(denied, 0, denied.Length, deadline.Token).ConfigureAwait(false); }
                        catch (IOException) { }
                        ResetOrReplacePipe(ref pipe, "FileDock.HardwareControl.v1", 4096, security, forceReplace: false);
                        await Task.Delay(NextAuthBackoffMilliseconds(), _stop.Token).ConfigureAwait(false);
                        continue;
                    }

                    string? command = await PipeLineReader.ReadLineBoundedAsync(activePipe, MaxHardwareCommandBytes, utf8, deadline.Token).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(command))
                    {
                        ResetOrReplacePipe(ref pipe, "FileDock.HardwareControl.v1", 4096, security, forceReplace: false);
                        continue;
                    }

                    deadline.CancelAfter(8000);
                    string reply;
                    lock (_hardwareGate)
                    {
                        reply = _hardware.HandleCommand(command!.Trim()) + "\n";
                    }
                    byte[] payload = utf8.GetBytes(reply);
                    await activePipe.WriteAsync(payload, 0, payload.Length, deadline.Token).ConfigureAwait(false);
                    await activePipe.FlushAsync(deadline.Token).ConfigureAwait(false);
                    ResetOrReplacePipe(ref pipe, "FileDock.HardwareControl.v1", 4096, security, forceReplace: false);
                }
                catch (InvalidDataException)
                {
                    ResetOrReplacePipe(ref pipe, "FileDock.HardwareControl.v1", 4096, security, forceReplace: false);
                }
                catch (OperationCanceledException) { forceReplace = true; }
                catch (ObjectDisposedException) { forceReplace = true; }
                catch (IOException)
                {
                    ResetOrReplacePipe(ref pipe, "FileDock.HardwareControl.v1", 4096, security, forceReplace: true);
                    if (!_stop.IsCancellationRequested) await Task.Delay(100, _stop.Token).ConfigureAwait(false);
                }
                catch (UnauthorizedAccessException)
                {
                    try { pipe?.Dispose(); } catch { }
                    pipe = null;
                    await Task.Delay(1000, _stop.Token).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    _diagnostics.Write("update", error);
                    ResetOrReplacePipe(ref pipe, "FileDock.HardwareControl.v1", 4096, security, forceReplace: true);
                    if (!_stop.IsCancellationRequested)
                        await Task.Delay(FailureBackoffMilliseconds, _stop.Token).ConfigureAwait(false);
                }
                finally
                {
                    if (forceReplace && !_stop.IsCancellationRequested)
                        ResetOrReplacePipe(ref pipe, "FileDock.HardwareControl.v1", 4096, security, forceReplace: true);
                }
            }
        }
        catch (OperationCanceledException) { }
        finally { try { pipe?.Dispose(); } catch { } }
    }

    private static int NextAuthBackoffMilliseconds()
    {
        lock (BackoffRandom)
            return BackoffRandom.Next(AuthBackoffMinMilliseconds, AuthBackoffMaxMilliseconds + 1);
    }
}

internal static class PipeLineReader
{
    internal static Task<string?> ReadLineBoundedAsync(Stream stream, int maxBytes, Encoding encoding, CancellationToken token) =>
        FileDock.Shared.HardwareProtocolShared.ReadLineBoundedAsync(
            stream, maxBytes, encoding,
            "Command exceeded maximum length.",
            "Received more than one command line in a single read.",
            token);
}
