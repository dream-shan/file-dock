using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Microsoft.Win32;

namespace FileDockDemo;

public partial class MainWindow
{
    private ApplicationsView? _applicationsView;
    private ShortcutRegistry? _shortcuts;
    private readonly AppMappingRuntime _appMappings = new();
    private readonly SemaphoreSlim _catalogGate=new(1);
    private Task _catalogOperations=Task.CompletedTask;
    private IReadOnlyList<DiscoveredApp> _discoveredApps=[];
    private bool _discoveredAppsLoaded,_discoveringApps;
    private string? _discoveryError;
    private CancellationTokenSource? _appDiscoveryCts;
    private readonly object _appDiscoveryGate=new();
    internal Func<CancellationToken,Task<IReadOnlyList<DiscoveredApp>>> DiscoverInstalledApps {get;set;}=InstalledAppDiscovery.ReadAsync;
    internal IReadOnlyList<DiscoveredApp> DiscoveredAppsSnapshot => _discoveredApps;
    internal bool IsDiscoveringApps => _discoveringApps;
    internal bool DiscoveredAppsLoaded => _discoveredAppsLoaded;

    private void InitializeApplications()
    {
        if (!App.IsSelfTest && State.Dock.Enabled) return;
        EnsureApplicationsViewInitialized();
    }

    internal void EnsureApplicationsViewInitialized()
    {
        if (_applicationsView != null || _quitting) return;
        _applicationsView=new ApplicationsView(
            ()=>State.Applications,
            ()=>(_discoveredApps,_discoveringApps,_discoveredAppsLoaded,_discoveryError,State.HiddenApplicationIds,State.PromotedApplicationIds,State.DemotedApplicationIds,State.CommonApplicationOrder),
            force=>RefreshInstalledApplicationsAsync(force),
            AddApplicationsDialog,paths=>AddApplicationsAsync(paths),
            app=>LaunchApplication(app.Id),
            LaunchDiscoveredApplication,
            PinDiscoveredApplicationAsync,
            SetApplicationPinnedAsync,
            HideApplicationEntryOrDiscoveredAsync,
            HideDiscoveredApplicationAsync,
            UnhideDiscoveredApplicationAsync,
            RestoreAllHiddenApplicationsAsync,
            RevealApplicationLocation,
            app=>OpenModuleDialog(new ApplicationEditorDialog(this,app,SaveApplicationAsync)),
            app=>OpenShortcutSettings(ShortcutCatalog.Application(app.Id)),MoveApplicationAsync,MoveCommonApplicationAsync,RemoveApplicationAsync,
            open=>{_menuOpen=open;if(!open)QueueAfterPanelInteraction();});
        ApplicationsSection.Content=_applicationsView;
    }

    internal Task<bool> SetApplicationPinnedAsync(string id, bool pinned)=>CatalogOperation(async()=>{
        var target=State.Applications.FirstOrDefault(a=>a.Id==id);
        if(target==null||target.Pinned==pinned)return false;
        bool saved=await _saves.CommitAsync(s=>{
            var item=s.Applications.FirstOrDefault(a=>a.Id==id);
            if(item!=null)item.Pinned=pinned;
        },s=>State.Applications=s.Applications);
        if(saved){_applicationsView?.Render();SetStatus(pinned?$"已固定到顶部：{target.DisplayName}":$"已取消固定，移至常用软件：{target.DisplayName}");}
        return saved;
    },false);

    internal Task<bool> HideApplicationEntryOrDiscoveredAsync(ApplicationEntry entry)=>CatalogOperation(async()=>{
        var matched=FindMatchingDiscovered(entry);
        string? hideId=!string.IsNullOrWhiteSpace(entry.AppId)?entry.AppId:matched?.Id;
        bool saved=await _saves.CommitAsync(s=>{
            s.Applications.RemoveAll(a=>a.Id==entry.Id);
            s.Shortcuts!.Remove(ShortcutCatalog.Application(entry.Id));
            ApplicationCatalog.DropOrderKeys(s.CommonApplicationOrder,ApplicationCatalog.EntryOrderKey(entry.Id));
            if(!string.IsNullOrWhiteSpace(hideId)&&ApplicationEntry.IsValidAppId(hideId))
            {
                ApplicationCatalog.DropOrderKeys(s.CommonApplicationOrder,ApplicationCatalog.AppOrderKey(hideId));
                s.PromotedApplicationIds.RemoveAll(x=>string.Equals(x,hideId,StringComparison.OrdinalIgnoreCase));
                s.DemotedApplicationIds.RemoveAll(x=>string.Equals(x,hideId,StringComparison.OrdinalIgnoreCase));
                if(!s.HiddenApplicationIds.Any(x=>string.Equals(x,hideId,StringComparison.OrdinalIgnoreCase)))
                    s.HiddenApplicationIds.Add(hideId);
            }
        },s=>{
            State.Applications=s.Applications;State.Shortcuts=s.Shortcuts;
            State.CommonApplicationOrder=s.CommonApplicationOrder;
            State.HiddenApplicationIds=s.HiddenApplicationIds;
            State.PromotedApplicationIds=s.PromotedApplicationIds;
            State.DemotedApplicationIds=s.DemotedApplicationIds;
        });
        if(saved)
        {
            _shortcuts?.Remove(ShortcutCatalog.Application(entry.Id));
            _appMappings.Update(State.AppShortcutGroups,State.Shortcuts);
            _applicationsView?.Render();
            SetStatus(hideId!=null?$"已隐藏：{entry.DisplayName}":$"已移除：{entry.DisplayName}");
        }
        return saved;
    },false);

    internal DiscoveredApp? FindMatchingDiscovered(ApplicationEntry entry)
    {
        if(!string.IsNullOrWhiteSpace(entry.AppId))
        {
            var byId=_discoveredApps.FirstOrDefault(a=>string.Equals(a.Id,entry.AppId,StringComparison.OrdinalIgnoreCase));
            if(byId!=null)return byId;
        }
        if(!string.IsNullOrWhiteSpace(entry.Path))
        {
            try
            {
                string key=FileService.NormalizeKey(entry.Path);
                string? targetKey=Path.GetExtension(entry.Path).Equals(".lnk",StringComparison.OrdinalIgnoreCase)
                    && ApplicationCatalog.ResolveShortcutTargetCached(entry.Path) is string t
                    ? FileService.NormalizeKey(t) : null;
                return _discoveredApps.FirstOrDefault(a=>a.Path!=null&&
                    (FileService.NormalizeKey(a.Path)==key||(targetKey!=null&&FileService.NormalizeKey(a.Path)==targetKey)));
            }
            catch(Exception){}
        }
        return null;
    }

    internal async Task RefreshInstalledApplicationsAsync(bool force=false)
    {
        if(_exitSaving||_quitting)return;
        if(!force&&(_discoveredAppsLoaded||_discoveringApps))return;
        var cts=new CancellationTokenSource();
        CancellationTokenSource? previous;
        lock(_appDiscoveryGate)
        {
            previous=_appDiscoveryCts;
            _appDiscoveryCts=cts;
        }
        // 旧 CTS 只取消不释放：它由发起它的那次调用在自己的 finally 中释放，避免重复 Dispose。
        if(previous!=null)
        {
            try{previous.Cancel();}
            catch(ObjectDisposedException){}
        }
        _discoveringApps=true;
        _discoveryError=null;
        _applicationsView?.Render();
        try
        {
            var apps=await DiscoverInstalledApps(cts.Token);
            if(cts.IsCancellationRequested||_quitting||_exitSaving)return;
            _discoveredApps=apps;
            _discoveredAppsLoaded=true;
            _discoveringApps=false;
            _applicationsView?.Render();
            if(force)SetStatus($"已扫描 {apps.Count} 个本机应用。");
        }
        catch(OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch(Exception error)
        {
            if(cts.IsCancellationRequested||_quitting)return;
            DiagnosticLog.Error("installed-app-discovery",error);
            _discoveringApps=false;
            _discoveryError="暂时无法读取本机已安装软件列表。";
            _applicationsView?.Render();
        }
        finally
        {
            bool current;
            lock(_appDiscoveryGate)
            {
                current=ReferenceEquals(_appDiscoveryCts,cts);
                if(current)_appDiscoveryCts=null;
            }
            if(current)_discoveringApps=false;
            cts.Dispose();
        }
    }

    private void DisposeApplications()
    {
        CancellationTokenSource? cts;
        lock(_appDiscoveryGate)
        {
            cts=_appDiscoveryCts;
            _appDiscoveryCts=null;
        }
        if(cts==null)return;
        // 只取消，由进行中的任务释放自身 CTS，避免与 finally 竞争造成双重 Dispose。
        try{cts.Cancel();}
        catch(ObjectDisposedException){}
    }

    internal Task<bool> PinDiscoveredApplicationAsync(DiscoveredApp app)=>CatalogOperation(async()=>{
        if(string.IsNullOrWhiteSpace(app.Name)||!ApplicationEntry.IsValidAppId(app.Id))return false;
        string? exePath=!string.IsNullOrWhiteSpace(app.Path)&&ApplicationEntry.Supported(app.Path)&&File.Exists(app.Path)
            ? Path.GetFullPath(app.Path) : null;
        var existing=State.Applications.FirstOrDefault(a=>
            (!string.IsNullOrWhiteSpace(a.AppId)&&string.Equals(a.AppId,app.Id,StringComparison.OrdinalIgnoreCase))||
            (exePath!=null&&!string.IsNullOrWhiteSpace(a.Path)&&FileService.NormalizeKey(a.Path)==FileService.NormalizeKey(exePath)));
        if(existing!=null)
        {
            if(existing.Pinned){SetStatus($"「{app.Name}」已在固定应用中。");return false;}
            bool promoted=await _saves.CommitAsync(s=>{
                var item=s.Applications.FirstOrDefault(a=>a.Id==existing.Id);
                if(item!=null)item.Pinned=true;
                // 同一应用被重复固定时同步解除隐藏，避免固定后仍残留在「已隐藏」列表。
                s.HiddenApplicationIds.RemoveAll(id=>string.Equals(id,app.Id,StringComparison.OrdinalIgnoreCase));
                if(!string.IsNullOrWhiteSpace(existing.AppId))
                    s.HiddenApplicationIds.RemoveAll(id=>string.Equals(id,existing.AppId,StringComparison.OrdinalIgnoreCase));
            },s=>{State.Applications=s.Applications;State.HiddenApplicationIds=s.HiddenApplicationIds;});
            if(promoted){_applicationsView?.Render();SetStatus($"已固定应用：{existing.DisplayName}");}
            return promoted;
        }
        var entry=new ApplicationEntry{DisplayName=app.Name.Trim(),Path=exePath??"",AppId=app.Id,Pinned=true};
        bool saved=await _saves.CommitAsync(s=>{
            s.Applications.Add(entry);
            s.HiddenApplicationIds.RemoveAll(id=>string.Equals(id,app.Id,StringComparison.OrdinalIgnoreCase));
        },s=>{State.Applications=s.Applications;State.HiddenApplicationIds=s.HiddenApplicationIds;});
        if(saved){RefreshApplicationActions();_applicationsView?.Render();SetStatus($"已固定应用：{entry.DisplayName}");}
        return saved;
    },false);

    internal Task<bool> PromoteDiscoveredApplicationAsync(string appId)=>CatalogOperation(async()=>{
        if(!ApplicationEntry.IsValidAppId(appId))return false;
        bool saved=await _saves.CommitAsync(s=>{
            s.HiddenApplicationIds.RemoveAll(id=>string.Equals(id,appId,StringComparison.OrdinalIgnoreCase));
            s.DemotedApplicationIds.RemoveAll(id=>string.Equals(id,appId,StringComparison.OrdinalIgnoreCase));
            if(!s.PromotedApplicationIds.Any(id=>string.Equals(id,appId,StringComparison.OrdinalIgnoreCase)))
                s.PromotedApplicationIds.Add(appId);
        },s=>{State.HiddenApplicationIds=s.HiddenApplicationIds;State.DemotedApplicationIds=s.DemotedApplicationIds;State.PromotedApplicationIds=s.PromotedApplicationIds;});
        if(saved){_applicationsView?.Render();SetStatus("已移到主列表。");}
        return saved;
    },false);

    internal Task<bool> DemoteDiscoveredApplicationAsync(string appId)=>CatalogOperation(async()=>{
        if(!ApplicationEntry.IsValidAppId(appId))return false;
        bool saved=await _saves.CommitAsync(s=>{
            s.PromotedApplicationIds.RemoveAll(id=>string.Equals(id,appId,StringComparison.OrdinalIgnoreCase));
            if(!s.DemotedApplicationIds.Any(id=>string.Equals(id,appId,StringComparison.OrdinalIgnoreCase)))
                s.DemotedApplicationIds.Add(appId);
        },s=>{State.PromotedApplicationIds=s.PromotedApplicationIds;State.DemotedApplicationIds=s.DemotedApplicationIds;});
        if(saved){_applicationsView?.Render();SetStatus("已收纳到「系统与其他工具」。");}
        return saved;
    },false);

    internal Task<bool> HideDiscoveredApplicationAsync(string appId)=>CatalogOperation(async()=>{
        if(!ApplicationEntry.IsValidAppId(appId))return false;
        if(State.HiddenApplicationIds.Any(id=>string.Equals(id,appId,StringComparison.OrdinalIgnoreCase)))return false;
        bool saved=await _saves.CommitAsync(s=>{
            s.PromotedApplicationIds.RemoveAll(id=>string.Equals(id,appId,StringComparison.OrdinalIgnoreCase));
            s.DemotedApplicationIds.RemoveAll(id=>string.Equals(id,appId,StringComparison.OrdinalIgnoreCase));
            if(!s.HiddenApplicationIds.Any(id=>string.Equals(id,appId,StringComparison.OrdinalIgnoreCase)))
                s.HiddenApplicationIds.Add(appId);
        },s=>{State.HiddenApplicationIds=s.HiddenApplicationIds;State.PromotedApplicationIds=s.PromotedApplicationIds;State.DemotedApplicationIds=s.DemotedApplicationIds;});
        if(saved){_applicationsView?.Render();SetStatus("已隐藏该应用，可从「已隐藏」恢复。");}
        return saved;
    },false);

    internal Task<bool> UnhideDiscoveredApplicationAsync(string appId)=>CatalogOperation(async()=>{
        bool saved=await _saves.CommitAsync(s=>{
            s.HiddenApplicationIds.RemoveAll(id=>string.Equals(id,appId,StringComparison.OrdinalIgnoreCase));
        },s=>State.HiddenApplicationIds=s.HiddenApplicationIds);
        if(saved){_applicationsView?.Render();SetStatus("已恢复显示该应用。");}
        return saved;
    },false);

    internal Task<bool> RestoreAllHiddenApplicationsAsync()=>CatalogOperation(async()=>{
        if(State.HiddenApplicationIds.Count==0)return false;
        bool saved=await _saves.CommitAsync(s=>s.HiddenApplicationIds.Clear(),s=>State.HiddenApplicationIds=s.HiddenApplicationIds);
        if(saved){_applicationsView?.Render();SetStatus("已恢复全部隐藏的应用。");}
        return saved;
    },false);

    internal void LaunchDiscoveredApplication(DiscoveredApp app)
    {
        if(_exitSaving||_quitting||_windowPicker!=null)return;
        try
        {
            ProcessStartInfo start=!string.IsNullOrWhiteSpace(app.Path)&&File.Exists(app.Path)
                ? new ProcessStartInfo(app.Path){UseShellExecute=true,WorkingDirectory=Path.GetDirectoryName(app.Path)!}
                : ApplicationEntry.BuildAppsFolderStartInfo(app.Id);
            using var process=Process.Start(start);
            SetStatus("已请求打开："+app.Name);
            if(IsVisible)CollapsePanel();
        }
        catch(Exception error){SetStatus("启动失败："+error.Message,true);}
    }

    internal void RevealApplicationLocation(string path)
    {
        if(string.IsNullOrWhiteSpace(path))return;
        try{FileService.Reveal(path);}
        catch(Exception error){SetStatus("无法打开位置："+error.Message,true);}
    }
    private Task<T> CatalogOperation<T>(Func<Task<T>> operation,T declined)
    {
        if(_exitSaving||_quitting)return Task.FromResult(declined);
        async Task<T> Run()
        {
            try{await _catalogGate.WaitAsync();}
            catch(ObjectDisposedException){return declined;}
            try{return await operation();}
            finally
            {
                try{_catalogGate.Release();}
                catch(ObjectDisposedException){}
            }
        }
        var task=Run();_catalogOperations=_catalogOperations.IsCompleted?task:Task.WhenAll(_catalogOperations,task);return task;
    }
    internal Task AddApplicationsAsync(string[] paths,bool pinned=false)=>CatalogOperation(async()=>{
        var additions=paths.Where(ApplicationEntry.Supported).Where(File.Exists)
            .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(path=>!State.Applications.Any(a=>!string.IsNullOrWhiteSpace(a.Path)&&FileService.NormalizeKey(a.Path)==FileService.NormalizeKey(path)))
            .Select(path=>new ApplicationEntry{Path=path,DisplayName=Path.GetFileNameWithoutExtension(path),Pinned=pinned}).ToList();
        if(additions.Count==0){SetStatus("请选择尚未添加的 .exe 或 .lnk 文件。",true);return false;}
        bool saved=await _saves.CommitAsync(s=>s.Applications.AddRange(additions),s=>State.Applications=s.Applications);
        if(saved){RefreshApplicationActions();_applicationsView?.Render();SetStatus($"已添加 {additions.Count} 个应用到常用软件。");}return saved;
    },false);
    private async void AddApplicationsDialog()
    {
        using var scope=EnterDialogScope();
        try{var dialog=new OpenFileDialog{Filter="应用或快捷方式|*.exe;*.lnk",Multiselect=true,DereferenceLinks=false};if(dialog.ShowDialog(this)==true)await AddApplicationsAsync(dialog.FileNames);}
        catch(Exception error){SetStatus("添加失败："+error.Message,true);}
        finally{QueueAfterPanelInteraction();}
    }
    internal Task<bool> SaveApplicationAsync(ApplicationEntry entry)=>CatalogOperation(async()=>{
        if(!State.Applications.Any(a=>a.Id==entry.Id))return false;
        bool saved=await _saves.CommitAsync(s=>{
            int index=s.Applications.FindIndex(a=>a.Id==entry.Id);
            if(index<0)return;
            s.Applications[index]=entry.Copy();
        },s=>State.Applications=s.Applications);
        if(saved){RefreshApplicationActions();_applicationsView?.Render();}return saved;
    },false);
    internal Task MoveApplicationAsync(string id,int position)=>CatalogOperation(async()=>{
        bool saved=await _saves.CommitAsync(s=>{int index=s.Applications.FindIndex(a=>a.Id==id);if(index<0)return;var entry=s.Applications[index];s.Applications.RemoveAt(index);s.Applications.Insert(Math.Clamp(position,0,s.Applications.Count),entry);},s=>State.Applications=s.Applications);
        if(saved)_applicationsView?.Render();return saved;
    },false);
    internal Task<bool> MoveCommonApplicationAsync(string draggedKey,string targetKey,IReadOnlyList<string> visibleKeys)=>CatalogOperation(async()=>{
        if(string.IsNullOrWhiteSpace(draggedKey)||string.IsNullOrWhiteSpace(targetKey)||string.Equals(draggedKey,targetKey,StringComparison.OrdinalIgnoreCase))return false;
        var reordered=ApplicationCatalog.ReorderKeys(visibleKeys,State.CommonApplicationOrder,draggedKey,targetKey);
        if(reordered.SequenceEqual(State.CommonApplicationOrder,StringComparer.OrdinalIgnoreCase))return false;
        bool saved=await _saves.CommitAsync(s=>s.CommonApplicationOrder=reordered.ToList(),s=>State.CommonApplicationOrder=s.CommonApplicationOrder);
        if(saved)_applicationsView?.Render();
        return saved;
    },false);
    internal Task RemoveApplicationAsync(string id)=>CatalogOperation(async()=>{
        bool saved=await _saves.CommitAsync(s=>{
            s.Applications.RemoveAll(a=>a.Id==id);
            s.Shortcuts!.Remove(ShortcutCatalog.Application(id));
            ApplicationCatalog.DropOrderKeys(s.CommonApplicationOrder,ApplicationCatalog.EntryOrderKey(id));
        },s=>{State.Applications=s.Applications;State.Shortcuts=s.Shortcuts;State.CommonApplicationOrder=s.CommonApplicationOrder;});
        if (saved)
        {
            _shortcuts?.Remove(ShortcutCatalog.Application(id));
            _appMappings.Update(State.AppShortcutGroups, State.Shortcuts);
            _applicationsView?.Render();
        }
        return saved;
    },false);
    internal void LaunchApplication(string id)
    {
        if(_exitSaving||_quitting||_windowPicker!=null)return;
        var app=State.Applications.FirstOrDefault(a=>a.Id==id);if(app==null)return;
        try{app.Launch();SetStatus("已请求打开："+app.DisplayName);if(IsVisible)CollapsePanel();}
        catch(Exception error){SetStatus("启动失败："+error.Message,true);if(!IsVisible&&!App.IsSelfTest&&_tray!=null){_tray.BalloonTipTitle="应用启动失败";_tray.BalloonTipText=error.Message;_tray.ShowBalloonTip(2500);}}
    }
    private void InitializeShortcuts()
    {
        _shortcuts=new ShortcutRegistry(new NativeShortcutBackend(_source!.Handle,!App.IsSelfTest));
        _shortcuts.Add(ShortcutCatalog.Wake,"唤出 / 收起文件坞",()=>{
            if(_exitSaving||_windowPicker!=null)return;RecordDiagnosticState("hotkey");if(!UpdateCaptureVisibility()){if(IsDock2Active)_dockShell!.ToggleDockWake();else if(IsVisible)CollapsePanel();else ExpandPanel();}
        },State.Shortcuts![ShortcutCatalog.Wake]);
        _shortcuts.Add(ShortcutCatalog.CommandPalette,"打开命令面板",()=>{
            if(!_exitSaving&&_windowPicker==null&&!_captureInteractionHeld)_dockShell?.OpenCommandPalette();
        },State.Shortcuts[ShortcutCatalog.CommandPalette]);
        _shortcuts.Add(ShortcutCatalog.Pin,"窗口置顶",()=>{
            if(!_exitSaving&&_windowPicker==null&&!_captureInteractionHeld&&_windowPinning!=null)NotifyWindowPin(_windowPinning.Toggle(NativeMethods.GetForegroundWindow()));
        },State.Shortcuts[ShortcutCatalog.Pin]);
        _shortcuts.Add(ShortcutCatalog.Screenshot,"截图",RunScreenshot,State.Shortcuts[ShortcutCatalog.Screenshot]);
        _shortcuts.Add(ShortcutCatalog.Preview,"文件预览",null,State.Shortcuts[ShortcutCatalog.Preview]);
        RefreshApplicationActions();UpdateShortcutHints();
        _appMappings.Update(State.AppShortcutGroups, State.Shortcuts);
    }
    private bool MatchesFilePreviewShortcut(KeyEventArgs e)
    {
        var key=e.Key==Key.System?e.SystemKey:e.Key;
        return MatchesFilePreviewShortcut((uint)Keyboard.Modifiers,KeyInterop.VirtualKeyFromKey(key));
    }
    private bool MatchesFilePreviewShortcut(uint modifiers,int key) =>
        IsFilesPage && !_quitting && !_exitSaving && !_inDialog && ActiveModuleDialog==null && !_captureInteractionHeld &&
        State.Shortcuts!.TryGetValue(ShortcutCatalog.Preview,out var binding) && binding.Matches(modifiers,key);
    private void RefreshApplicationActions()
    {
        if(_shortcuts==null)return;
        foreach(var app in State.Applications)
        {
            string id=app.Id,key=ShortcutCatalog.Application(id);
            _shortcuts.Add(key,"打开 "+app.DisplayName,()=>LaunchApplication(id),State.Shortcuts!.GetValueOrDefault(key)??new());
        }
    }
    internal Task<ShortcutResult> ChangeShortcutAsync(string action,ShortcutBinding binding)=>CatalogOperation(async()=>{
        if(_shortcuts==null)return new ShortcutResult(false,"快捷键管理尚未就绪。");
        var draft=binding.Copy();
        if (action != ShortcutCatalog.Preview && draft.Enabled)
        {
            var chord = new AppChord(draft.Modifiers, draft.Key);
            foreach (var group in State.AppShortcutGroups)
                if (AppMappingRules.Active(group).Any(rule => rule.Alias == chord || rule.Original == chord))
                    return new ShortcutResult(false, $"与「{group.Name}」的应用内映射冲突。请先暂停或更改该映射。");
        }
        var result=await _shortcuts.ChangeAsync(action,draft,()=>_saves.CommitAsync(s=>{
            s.Shortcuts![action]=draft.Copy();
            if(action==ShortcutCatalog.Pin){s.WindowPinHotkeyEnabled=draft.Enabled;s.WindowPinModifiers=draft.Modifiers;s.WindowPinKey=draft.Key;}
        },s=>{State.Shortcuts=s.Shortcuts;State.WindowPinHotkeyEnabled=s.WindowPinHotkeyEnabled;State.WindowPinModifiers=s.WindowPinModifiers;State.WindowPinKey=s.WindowPinKey;}));
        if (result.Success) _appMappings.Update(State.AppShortcutGroups, State.Shortcuts);
        UpdateShortcutHints();return result;
    },new ShortcutResult(false,"程序正在退出。"));
    private void UpdateShortcutHints()
    {
        if(_shortcuts==null)return;
        var wake=_shortcuts.Items.First(a=>a.Key==ShortcutCatalog.Wake);
        HotkeyHint.Text=wake.NativeId!=0?"快捷键唤出":wake.Binding.Enabled?"唤出快捷键不可用":"快捷键已禁用";
        HotkeyHint.ToolTip=wake.Binding.Label+" · "+wake.Status+"；可使用贴边入口或托盘。";
        if(_tray!=null)_tray.Text="文件坞 · "+(wake.NativeId!=0?wake.Binding.Label:"贴边入口 / 托盘唤出");
        var pin=_shortcuts.Items.First(a=>a.Key==ShortcutCatalog.Pin);
        _pinRegistrationStatus=pin.Binding.Label+" · "+pin.Status;
        _toolsView?.UpdateShortcut(pin.Binding,_pinRegistrationStatus);
    }
    internal void OpenShortcutSettings(string? action=null)
    {
        if(_shortcuts==null||_exitSaving)return;if(!IsVisible&&!IsDock2Active)ExpandPanel();
        OpenModuleDialog(new ShortcutSettingsView(this,_shortcuts,ChangeShortcutAsync,action,OpenAppShortcutCatalog));
    }

    private void OpenAppShortcutCatalog()
    {
        if (_exitSaving || _quitting) return;
        OpenModuleDialog(new AppShortcutCatalogDialog(this, () => State.AppShortcutGroups, () => State.Applications,
            SaveAppShortcutGroupAsync, PickAppShortcutTarget, () => OpenShortcutSettings(), () => State.Shortcuts!, PickMenuWindow,
            InstalledAppDiscovery.ReadAsync, scanOpenWindows: OpenWindowMenuScanner.ScanAsync));
    }

    internal Task<bool> SaveAppShortcutGroupAsync(AppShortcutGroup group)
    {
        if (!group.Valid()) return Task.FromResult(false);
        var draft = group.Copy();
        string key = draft.IdentityKey;
        return CatalogOperation(async () => {
            if (AppMappingRules.Conflict(draft, State.Shortcuts!) != null) return false;
            return await _saves.CommitAsync(state => {
                int index = state.AppShortcutGroups.FindIndex(item =>
                    string.Equals(item.IdentityKey, key, StringComparison.OrdinalIgnoreCase));
                if (draft.Manual.Count == 0 && draft.Sources.Count == 0 && draft.MenuSource == null && draft.LastMenuRead == null)
                {
                    if (index >= 0) state.AppShortcutGroups.RemoveAt(index);
                }
                else if (index >= 0) state.AppShortcutGroups[index] = draft;
                else state.AppShortcutGroups.Add(draft);
            }, state => {
                State.AppShortcutGroups = state.AppShortcutGroups;
                _appMappings.Update(State.AppShortcutGroups, State.Shortcuts);
            });
        }, false);
    }
}
