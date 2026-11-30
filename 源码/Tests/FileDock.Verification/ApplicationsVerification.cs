using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace FileDockDemo;

internal sealed class LaunchProbeSession : IDisposable
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly NamedPipeServerStream _pipe;
    private readonly Task<(string WorkingDirectory, string Payload)?> _receive;

    internal string PipeName { get; }
    internal bool Received => _receive.IsCompletedSuccessfully && _receive.Result != null;

    internal LaunchProbeSession()
    {
        PipeName = VerificationRunner.LaunchProbePipePrefix + Guid.NewGuid().ToString("N");
        _pipe = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
        _receive = AcceptAsync(_pipe, _cancellation.Token);
    }

    internal string BuildArguments(string payload) => $"--launch-probe {PipeName} \"{payload}\"";

    internal async Task<(string WorkingDirectory, string Payload)?> WaitAsync(TimeSpan timeout)
    {
        var completed = await Task.WhenAny(_receive, Task.Delay(timeout)).ConfigureAwait(false);
        return completed == _receive ? await _receive.ConfigureAwait(false) : null;
    }

    private static async Task<(string WorkingDirectory, string Payload)?> AcceptAsync(NamedPipeServerStream pipe, CancellationToken token)
    {
        try
        {
            await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buffer = new byte[512];
            int total = 0;
            while (total < 8192)
            {
                int read = await pipe.ReadAsync(buffer, 0, Math.Min(buffer.Length, 8192 - total), token).ConfigureAwait(false);
                if (read <= 0) break;
                ms.Write(buffer, 0, read);
                total += read;
            }
            string text = new UTF8Encoding(false).GetString(ms.ToArray());
            int split = text.IndexOf('\n');
            return split >= 0 ? (text[..split], text[(split + 1)..]) : (text, "");
        }
        catch { return null; }
    }

    public void Dispose()
    {
        _cancellation.Cancel();
        _pipe.Dispose();
        _cancellation.Dispose();
    }
}

internal static class ApplicationsVerification
{
    internal static async Task Run(MainWindow window,string directory,Action<bool,string> check)
    {
        var original=window.State.Applications.Select(a=>a.Copy()).ToList();string page=window.State.SelectedPage;
        string blockedPath=Path.Combine(directory,"blocked-launch-probe.txt");
        check(VerificationRunner.RunLaunchProbe(blockedPath,"")!=0 && !File.Exists(blockedPath),"Launch probe rejects arbitrary file paths without writing to disk");
        string unicodePayload=Path.Combine(directory,"中文参数验证.txt");
        try
        {
            window.SelectPage("Applications");window.UpdateLayout();
            check(window.IsApplicationsPage&&window.ApplicationsSection.Visibility==Visibility.Visible&&window.FileSearchSurface.Visibility==Visibility.Collapsed,"Application page is independent of file search and tools");
            await window.AddApplicationsAsync(new[]{Environment.ProcessPath!,Environment.ProcessPath!,Path.Combine(directory,"no.exe")});
            check(window.State.Applications.Count==original.Count+1,"Application adding deduplicates paths and rejects missing targets");
            using var probe=new LaunchProbeSession();
            var app=window.State.Applications.Last().Copy();app.DisplayName="中文启动测试";app.Arguments=probe.BuildArguments(unicodePayload);app.WorkingDirectory=directory;
            check(await window.SaveApplicationAsync(app),"Application edits save through existing state coordinator");
            window.LaunchApplication(app.Id);
            var launched=await probe.WaitAsync(TimeSpan.FromSeconds(5));
            check(launched is var (cwd,payload)&&FileService.NormalizeKey(cwd)==FileService.NormalizeKey(directory)&&payload==unicodePayload,"Pinned application launches with Unicode arguments and working directory");
            var shortcut=new ApplicationEntry{Path=Path.Combine(directory,"entry.lnk"),Arguments="do not override",WorkingDirectory="invalid"};
            File.WriteAllText(shortcut.Path,"");var start=shortcut.BuildStartInfo();
            check(start.UseShellExecute&&start.Arguments==""&&start.WorkingDirectory=="","Shortcut launch delegates arguments and working directory unchanged to Windows shell");
            File.Delete(shortcut.Path);
            bool rejected=false;try{shortcut.BuildStartInfo();}catch(FileNotFoundException){rejected=true;}
            check(rejected,"Missing application target produces recoverable failure without removing its entry");
            var binding=new ShortcutBinding{Enabled=true,Modifiers=7,Key=0x75};var result=await window.ChangeShortcutAsync(ShortcutCatalog.Application(app.Id),binding);
            check(result.Success&&window.Storage.Load().Shortcuts!.ContainsKey(ShortcutCatalog.Application(app.Id)),"App shortcut saves in unified settings");
            string second=Path.Combine(directory,"排序测试.exe");File.WriteAllText(second,"test fixture, never launched");
            await window.AddApplicationsAsync(new[]{second});var secondId=window.State.Applications.Last().Id;
            await window.MoveApplicationAsync(secondId,0);
            check(window.State.Applications[0].Id==secondId&&window.Storage.Load().Applications[0].Id==secondId,"Application reordering survives persistence without launching an app");
            var copied=window.State.Copy();copied.Applications.Last().DisplayName="copy";check(window.State.Applications.Last().DisplayName=="中文启动测试","Application snapshots preserve live entry data");
            window.SelectPage("Applications",false);window.ExpandPanel();window.Width=380;window.Height=500;
            foreach(string theme in new[]{"Light","Dark"})
            {
                window.SetThemeMode(theme);window.UpdateLayout();await Task.Delay(120);DemoVerification.SaveRender(window,Path.Combine(directory,"applications-"+theme+".png"));
            }
            await window.RemoveApplicationAsync(app.Id);check(!window.State.Applications.Any(a=>a.Id==app.Id)&&!window.State.Shortcuts!.ContainsKey(ShortcutCatalog.Application(app.Id)),"Removing an app removes its stored shortcut and preserves original program");
            check(File.Exists(Environment.ProcessPath!),"Removing app entry does not remove the application file");
            await window.RemoveApplicationAsync(secondId);

            // Auto-discovered installed applications: three-tier filtering, deduplication, promote/demote, pinning shell apps, hide/restore, and search.
            var previousDiscover = window.DiscoverInstalledApps;
            var previousHidden = window.State.HiddenApplicationIds.ToList();
            var previousPromoted = window.State.PromotedApplicationIds.ToList();
            var previousDemoted = window.State.DemotedApplicationIds.ToList();
            var previousCommonOrder = window.State.CommonApplicationOrder.ToList();
            try
            {
                var fakeApps = new DiscoveredApp[]
                {
                    new("计算器", "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", null),
                    new("主力应用", "Demo.Main.App", Environment.ProcessPath!),
                    new("Anaconda Prompt", "anaconda.CmdExe.Anaconda3.base", null, Path.Combine(Environment.SystemDirectory, "cmd.exe")),
                    new("Database Configuration Assistant", "Microsoft.AutoGenerated.{11111111-1111-1111-1111-111111111111}", null, @"D:\oracle19c\bin\launch.exe"),
                    new("Uninstall Demo", "Demo.Uninstaller", null),
                    new("卸载工具", "Demo.ZhUninstaller", null)
                };
                window.DiscoverInstalledApps = _ => Task.FromResult<IReadOnlyList<DiscoveredApp>>(fakeApps);
                await window.RefreshInstalledApplicationsAsync(force: true);
                var partitioned = ApplicationCatalog.PartitionDiscovered(
                    fakeApps, window.State.Applications, window.State.HiddenApplicationIds,
                    window.State.PromotedApplicationIds, window.State.DemotedApplicationIds);
                check(partitioned.Primary.Count == 1 && partitioned.Primary[0].Id == fakeApps[1].Id &&
                      partitioned.Secondary.Count == 2 && partitioned.Secondary.Any(a => a.Id == fakeApps[0].Id) &&
                      partitioned.Secondary.Any(a => a.Id == fakeApps[2].Id),
                    "Three-tier classification puts third-party apps in primary, system/CLI tools in secondary, and excludes uninstallers/wizards");

                check(await window.PromoteDiscoveredApplicationAsync(fakeApps[0].Id) &&
                      window.Storage.Load().PromotedApplicationIds.Contains(fakeApps[0].Id, StringComparer.OrdinalIgnoreCase),
                    "Promoting a secondary system app moves it into primary and persists");
                check(await window.DemoteDiscoveredApplicationAsync(fakeApps[1].Id) &&
                      window.Storage.Load().DemotedApplicationIds.Contains(fakeApps[1].Id, StringComparer.OrdinalIgnoreCase),
                    "Demoting a primary app moves it into secondary and persists");
                var overridden = ApplicationCatalog.PartitionDiscovered(
                    fakeApps, window.State.Applications, window.State.HiddenApplicationIds,
                    window.State.PromotedApplicationIds, window.State.DemotedApplicationIds);
                check(overridden.Primary.Count == 1 && overridden.Primary[0].Id == fakeApps[0].Id &&
                      overridden.Secondary.Any(a => a.Id == fakeApps[1].Id),
                    "User promote/demote overrides take precedence over automatic classification");

                check(await window.PinDiscoveredApplicationAsync(fakeApps[0]), "Packaged shell app can be pinned to top");
                var pinnedShell = window.State.Applications.Last();
                check(pinnedShell.IsShellApp && pinnedShell.Pinned && pinnedShell.AppId == fakeApps[0].Id && window.Storage.Load().Applications.Any(a => a.AppId == fakeApps[0].Id),
                    "Pinned shell app persists cleanly through StorageService");
                var shellStart = pinnedShell.BuildStartInfo();
                check(shellStart.FileName == "explorer.exe" && shellStart.Arguments == $"shell:AppsFolder\\{fakeApps[0].Id}",
                    "Pinned shell app builds explorer AppsFolder launch info");

                check(await window.SetApplicationPinnedAsync(pinnedShell.Id, false) &&
                      !window.State.Applications.First(a => a.Id == pinnedShell.Id).Pinned &&
                      !window.Storage.Load().Applications.First(a => a.Id == pinnedShell.Id).Pinned,
                    "Pinned application can be unpinned into common apps without removing its entry");
                check(await window.SetApplicationPinnedAsync(pinnedShell.Id, true) &&
                      window.State.Applications.First(a => a.Id == pinnedShell.Id).Pinned,
                    "Unpinned application can be pinned back to top");

                var deduped = ApplicationCatalog.FilterDiscovered(fakeApps, window.State.Applications, window.State.HiddenApplicationIds);
                check(deduped.Count == 2 && deduped.All(a => a.Id != fakeApps[0].Id),
                    "Auto-discovered list deduplicates entries already pinned");

                check(await window.HideDiscoveredApplicationAsync(fakeApps[1].Id) &&
                    window.Storage.Load().HiddenApplicationIds.Contains(fakeApps[1].Id, StringComparer.OrdinalIgnoreCase),
                    "Hiding a discovered application persists in HiddenApplicationIds");
                var afterHide = ApplicationCatalog.FilterDiscovered(fakeApps, window.State.Applications, window.State.HiddenApplicationIds);
                check(afterHide.All(a => a.Id != fakeApps[1].Id), "Hidden discovered application is excluded from auto-discovered list");

                check(await window.RestoreAllHiddenApplicationsAsync() && window.State.HiddenApplicationIds.Count == 0,
                    "Restoring hidden applications clears HiddenApplicationIds");
                var searched = ApplicationCatalog.PartitionDiscovered(
                    fakeApps, window.State.Applications, window.State.HiddenApplicationIds,
                    window.State.PromotedApplicationIds, window.State.DemotedApplicationIds, "主力");
                check(searched.Primary.Count == 1 && searched.Primary[0].Id == fakeApps[1].Id,
                    "Application catalog search matches entries by display name");

                string keyA = ApplicationCatalog.AppOrderKey(fakeApps[1]);
                string keyB = ApplicationCatalog.AppOrderKey(fakeApps[2]);
                check(await window.MoveCommonApplicationAsync(keyB, keyA, [keyA, keyB]) &&
                      window.Storage.Load().CommonApplicationOrder.FirstOrDefault() == keyB,
                    "Common applications support drag reordering with persistent order");
                var ordered = ApplicationCatalog.OrderCommonItems(
                    new[] { fakeApps[1], fakeApps[2] },
                    ApplicationCatalog.AppOrderKey,
                    a => a.Name,
                    window.State.CommonApplicationOrder);
                check(ordered.Count == 2 && ordered[0].Id == fakeApps[2].Id && ordered[1].Id == fakeApps[1].Id,
                    "Common applications render according to saved drag order");

                await window.RemoveApplicationAsync(pinnedShell.Id);
            }
            finally
            {
                window.DiscoverInstalledApps = previousDiscover;
                await window.RestoreAllHiddenApplicationsAsync();
                foreach (var id in previousHidden) await window.HideDiscoveredApplicationAsync(id);
                window.State.PromotedApplicationIds = previousPromoted;
                window.State.DemotedApplicationIds = previousDemoted;
                window.State.CommonApplicationOrder = previousCommonOrder;
                window.Persist();
                await window.WaitForSavesAsync();
            }
        }
        finally{window.SelectPage(page,false);window.Width=380;window.Height=500;}
    }
}
