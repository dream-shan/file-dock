using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using FileDockDemo.Contracts;

namespace FileDockDemo;

// A store-package group carries an empty Path by design. Matching it against a Win32
// window used to call FileService.NormalizeKey("") and throw, which failed every
// ordinary single-window menu read as soon as one packaged application was saved.
internal static class AppMenuReadRegression
{
    internal static async Task Run(MainWindow window, string directory, Action<bool, string> check)
    {
        string appPath = Path.Combine(directory, "menu-read-win32.exe");
        var store = new AppShortcutGroup { Name = "商店版应用", AppId = "Vendor.StoreApp_8wekyb3d8bbwe!App", Path = "" };
        var win32 = new AppShortcutGroup { Name = "普通应用", Path = appPath };

        check(AppShortcutCatalogDialog.FindMenuGroup([store, win32], appPath) == win32 &&
              AppShortcutCatalogDialog.FindMenuGroup([store], appPath) == null &&
              AppShortcutCatalogDialog.FindMenuGroup([store, win32], "") == null,
            "Menu reads match only Win32 groups and never normalize an empty packaged-application path");

        AppShortcutGroup? saved = null;
        int saves = 0;
        var dialog = new AppShortcutCatalogDialog(window,
            () => [store, win32],
            () => [],
            candidate => { saved = candidate.Copy(); saves++; return Task.FromResult(true); },
            (_, _) => { },
            () => { },
            pickMenuWindow: (select, cancel) => select(win32.Name, win32.Path, new IntPtr(0x51A0)),
            getWindowPackageId: _ => null,
            readMenu: (_, _, _) => Task.FromResult(new List<ImportedAppShortcut>
            {
                new() { Key = "Ctrl+Shift+P", Command = "视图 / 命令面板" }
            }));
        window.ExpandPanel();
        ((IModuleHost)window).ShowDialog(dialog);
        try
        {
            var timer = Stopwatch.StartNew();
            Click("读取窗口菜单");
            while (dialog.HasChanges && timer.ElapsedMilliseconds < 10000) await Task.Delay(20);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            check(saves == 1 && saved != null &&
                  saved.MenuSource is { } source && source.Rules.Any(rule => rule.Key == "Ctrl+Shift+P") &&
                  string.Equals(saved.Path, appPath, StringComparison.OrdinalIgnoreCase),
                "A Win32 window menu read still succeeds while a packaged-application group exists");
        }
        finally { window.CloseModuleDialog(); }

        IEnumerable<T> Controls<T>() where T : FrameworkElement
        {
            window.UpdateLayout();
            return DisplayPowerViewVerification.Children<T>(dialog.View).Where(item => item.IsVisible);
        }
        void Click(string name) => Controls<Button>().Single(item =>
            AutomationProperties.GetName(item) == name || Equals(item.Content, name))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
}
