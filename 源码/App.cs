using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace FileDockDemo;

public sealed class App : Application
{
    private Mutex? _instanceMutex;
    private EventWaitHandle? _showEvent;
    private RegisteredWaitHandle? _showRegistration;
    public static bool IsSelfTest { get; internal set; }
    public static string VersionLabel => "文件坞 " +
        (typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "未知版本") + " · 开源候选版";

    [STAThread]
    public static int Main(string[] args)
    {
        if (MenuShortcutReader.TryRunWorker(args)) return Environment.ExitCode;
        if (OpenWindowMenuScanner.TryRunWorker(args)) return Environment.ExitCode;

        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) =>
        {
            DiagnosticLog.Error("dispatcher-exception", e.Exception);
            MessageBox.Show("文件坞遇到问题：\n" + e.Exception.Message, "文件坞", MessageBoxButton.OK, MessageBoxImage.Warning);
            e.Handled = true;
        };

        // Preserve legacy singleton names so renamed releases cannot run alongside older versions.
        app._instanceMutex = new Mutex(true, "Local\\FileDockDemo.0.1", out bool first);
        app._showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\FileDockDemo.Show.0.1");
        if (!first)
        {
            app._showEvent.Set();
            app._showEvent.Dispose();
            app._instanceMutex.Dispose();
            return 0;
        }

        string dataDirectory = Path.Combine(AppContext.BaseDirectory, "Data");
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
            MessageBox.Show("无法启动文件坞：" + ex.Message + "\n\n请检查此目录中的配置及写入权限：\n" + dataDirectory,
                "文件坞", MessageBoxButton.OK, MessageBoxImage.Warning);
            app._showEvent.Dispose();
            app._instanceMutex.ReleaseMutex();
            app._instanceMutex.Dispose();
            return 1;
        }

        app.MainWindow = window;
        if (!diagnosticReady) window.SetStatus("本地诊断记录暂不可写，其他功能仍可使用。", true);
        if (!StartupRegistration.MigrateLegacyPath())
            window.SetStatus("旧开机启动路径未能更新，请在设置中重新开启开机启动。");
        app._showRegistration = ThreadPool.RegisterWaitForSingleObject(app._showEvent, (_, _) => app.Dispatcher.BeginInvoke(() => {
            DiagnosticLog.Write("existing-instance-activation");
            if (window.IsDock2Active) window.DockShell!.RevealDockFromCollapsed(activate: true);
            else window.ExpandPanel();
        }), null, -1, false);
        app.Startup += (_, _) =>
        {
            if (window.State.Dock.Enabled)
                window.StartHeadlessForDock2();
            else
                window.Show();
        };

        int result = app.Run();
        DiagnosticLog.Write("message-loop-return", $"exitCode={result}");
        window.DisposeResources();
        DiagnosticLog.Flush(1000);
        app._showRegistration?.Unregister(null);
        app._showEvent?.Dispose();
        app._instanceMutex?.ReleaseMutex();
        app._instanceMutex?.Dispose();
        return result;
    }
}
