using System;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows;

namespace FileDockDemo;

internal static class VerificationRunner
{
    internal const string LaunchProbePipePrefix = "FileDock.LaunchProbe.";
    internal const string MemoryProbeEventPrefix = "Local\\FileDock.MemoryProbe.";

    [STAThread]
    public static int Main(string[] args)
    {
        if (MenuShortcutReader.TryRunWorker(args)) return Environment.ExitCode;
        if (OpenWindowMenuScanner.TryRunWorker(args)) return Environment.ExitCode;
        if (args.Length == 1 && args[0] == "--menu-shortcut-test") return MenuShortcutVerification.RunStandalone();
        if (args.Length is 2 or 3 && args[0] == "--launch-probe") return RunLaunchProbe(args[1], args.Length == 3 ? args[2] : "");
        if (args.Length == 2 && args[0] == "--memory-trim-probe") return RunMemoryProbe(args[1]);
        if (args.Length == 1 && args[0] == "--desktop-fixture") return DesktopInteractionVerification.RunFixture();

        bool desktopTest = args.Length == 2 && args[0] == "--desktop-test";
        if (desktopTest && Directory.Exists(Path.GetFullPath(args[1]))) return 2;

        bool audioTest = args.Length == 2 && args[0] == "--audio-test";
        bool controlTest = args.Length == 2 && args[0] == "--control-test";
        bool displayPowerTest = args.Length == 2 && args[0] == "--display-power-test";
        bool wirelessReadTest = args.Length == 2 && args[0] == "--wireless-read-test";
        bool selfTest = audioTest || controlTest || displayPowerTest || wirelessReadTest || (args.Length == 2 && args[0] == "--self-test");
        if (!selfTest && !desktopTest) return 2;

        App.IsSelfTest = selfTest;
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) =>
        {
            DiagnosticLog.Error("dispatcher-exception", e.Exception);
            if (App.IsSelfTest) return;
            MessageBox.Show("文件坞验证遇到问题：\n" + e.Exception.Message, "文件坞", MessageBoxButton.OK, MessageBoxImage.Warning);
            e.Handled = true;
        };

        Mutex? instanceMutex = null;
        EventWaitHandle? showEvent = null;
        RegisteredWaitHandle? showRegistration = null;
        if (!selfTest)
        {
            instanceMutex = new Mutex(true, "Local\\FileDockDemo.DesktopTest", out bool first);
            showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\FileDockDemo.DesktopTest.Show");
            if (!first)
            {
                showEvent.Set();
                showEvent.Dispose();
                instanceMutex.Dispose();
                return 0;
            }
        }

        string outputRoot = Path.GetFullPath(args[1]);
        string dataDirectory = Path.Combine(outputRoot, "data");
        bool diagnosticReady = DiagnosticLog.Initialize(dataDirectory);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => {
            DiagnosticLog.WriteImmediate("fatal-state", $"terminating={e.IsTerminating}");
            DiagnosticLog.WriteImmediate("unhandled-exception", DiagnosticWriter.Describe(e.ExceptionObject as Exception));
            DiagnosticLog.Flush(300);
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => {
            DiagnosticLog.Flush(500);
            DiagnosticLog.WriteImmediate("process-exit", $"exitCode={Environment.ExitCode}");
        };
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) => DiagnosticLog.Error("unobserved-task-exception", e.Exception);
        app.SessionEnding += (_, e) => DiagnosticLog.Write("session-ending", e.ReasonSessionEnding.ToString());
        app.Exit += (_, e) => DiagnosticLog.Write("application-exit", $"exitCode={e.ApplicationExitCode}");

        MainWindow window;
        try { window = new MainWindow(dataDirectory); }
        catch (Exception ex)
        {
            DiagnosticLog.Error("startup-failure", ex);
            DiagnosticLog.Flush(500);
            File.WriteAllText(Path.Combine(outputRoot, "failure.txt"), ex.ToString());
            showEvent?.Dispose();
            instanceMutex?.ReleaseMutex();
            instanceMutex?.Dispose();
            return 1;
        }

        app.MainWindow = window;
        if (!diagnosticReady) window.SetStatus("本地诊断记录暂不可写，其他功能仍可使用。", true);

        if (selfTest)
        {
            window.ShowActivated = false;
            window.Left = -10000;
            window.Top = -10000;
            app.Startup += async (_, _) =>
            {
                try
                {
                    if (wirelessReadTest) await WirelessVerification.NativeRead(outputRoot);
                    else if (displayPowerTest) await DisplayPowerDeviceVerification.Run(outputRoot);
                    else if (audioTest) await AudioDeviceVerification.Run(window, outputRoot);
                    else if (controlTest) await ControlFeatureVerification.Run(window, outputRoot);
                    else await DemoVerification.Run(window, outputRoot);
                    await window.WaitForSavesAsync();
                    app.Shutdown(0);
                }
                catch (Exception ex)
                {
                    File.WriteAllText(Path.Combine(outputRoot, "failure.txt"), ex.ToString());
                    app.Shutdown(1);
                }
            };
        }
        else
        {
            showRegistration = ThreadPool.RegisterWaitForSingleObject(showEvent!, (_, _) => app.Dispatcher.BeginInvoke(() => {
                DiagnosticLog.Write("existing-instance-activation");
                window.ExpandPanel();
            }), null, -1, false);
            app.Startup += async (_, _) =>
            {
                window.Show();
                try
                {
                    await DesktopInteractionVerification.Run(window, outputRoot);
                    app.Shutdown(0);
                }
                catch (Exception ex)
                {
                    File.WriteAllText(Path.Combine(outputRoot, "failure.txt"), ex.ToString());
                    app.Shutdown(1);
                }
            };
        }

        int result = app.Run();
        DiagnosticLog.Write("message-loop-return", $"exitCode={result}");
        window.DisposeResources();
        DiagnosticLog.Flush(1000);
        showRegistration?.Unregister(null);
        showEvent?.Dispose();
        instanceMutex?.ReleaseMutex();
        instanceMutex?.Dispose();
        return result;
    }

    internal static bool IsValidHexToken(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length != 32) return false;
        foreach (char c in value)
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))) return false;
        return true;
    }

    internal static bool IsValidLaunchProbePipe(string? pipeName) =>
        !string.IsNullOrEmpty(pipeName) &&
        pipeName.StartsWith(LaunchProbePipePrefix, StringComparison.Ordinal) &&
        IsValidHexToken(pipeName[LaunchProbePipePrefix.Length..]);

    internal static int RunLaunchProbe(string pipeName, string payload)
    {
        if (!IsValidLaunchProbePipe(pipeName)) return 2;
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.None, TokenImpersonationLevel.Identification);
            pipe.Connect(1500);
            string text = Environment.CurrentDirectory + "\n" + (payload ?? "");
            if (text.Length > 2048) text = text[..2048];
            byte[] bytes = new UTF8Encoding(false).GetBytes(text);
            pipe.Write(bytes, 0, bytes.Length);
            pipe.Flush();
            return 0;
        }
        catch { return 1; }
    }

    internal static int RunMemoryProbe(string token)
    {
        if (!IsValidHexToken(token)) return 2;
        if (!EventWaitHandle.TryOpenExisting(MemoryProbeEventPrefix + token + ".Ready", out var ready)) return 2;
        using (ready)
        {
            if (!EventWaitHandle.TryOpenExisting(MemoryProbeEventPrefix + token + ".Stop", out var stop)) return 2;
            using (stop)
            {
                byte[] pages = new byte[64 * 1024 * 1024];
                for (int i = 0; i < pages.Length; i += 4096) pages[i] = 1;
                ready.Set();
                stop.WaitOne(20000);
                GC.KeepAlive(pages);
                return 0;
            }
        }
    }
}
