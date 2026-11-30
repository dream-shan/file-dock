using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FileDockDemo.Features.WindowPinning;

namespace FileDockDemo;

internal static class WindowPinningVerification
{
    private static IEnumerable<T> FindControls<T>(DependencyObject root) where T:DependencyObject
    {
        if(root is T found)yield return found;
        foreach(var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach(var nested in FindControls<T>(child))yield return nested;
    }
    private sealed class Desktop : IPinDesktop
    {
        internal readonly Dictionary<IntPtr,PinTarget> Targets=new();
        internal readonly HashSet<IntPtr> Top=new();
        internal readonly HashSet<IntPtr> Hung=new();
        internal bool Fail;
        internal int Writes;
        public PinTarget? Inspect(IntPtr h)=>Targets.GetValueOrDefault(h);
        public bool IsTopmost(IntPtr h)=>Top.Contains(h);
        public bool IsHung(IntPtr h)=>Hung.Contains(h);
        public bool SetTopmost(IntPtr h,bool value)
        {
            Writes++;
            if(Fail)return false;
            // Simulate SWP_ASYNCWINDOWPOS on a hung window: call succeeds asynchronously
            // without synchronously flipping WS_EX_TOPMOST until the target pumps messages.
            if(Hung.Contains(h))return true;
            if(value)Top.Add(h);else Top.Remove(h);
            return true;
        }
    }
    internal static void Run(MainWindow host,string directory,Action<bool,string> check)
    {
        var desktop=new Desktop();var a=new IntPtr(100);var b=new IntPtr(200);
        desktop.Targets[a]=new(a,1,2,"test","教程窗口");desktop.Targets[b]=new(b,2,3,"test","文字窗口");
        using var module=new WindowPinningModule(desktop,false);
        check(module.Toggle(IntPtr.Zero).Contains("不可")&&desktop.Writes==0,"Pinning rejects invalid targets without changing desktop");
        var observed=new List<(uint Min,uint Max,uint Flags)>();
        WindowPinningModule.HookObserver=(min,max,flags)=>observed.Add((min,max,flags));
        try
        {
            using(var watched=new WindowPinningModule(desktop,true))
            {
                watched.Toggle(a);
                check(observed.Count==2&&observed.All(o=>o.Flags==2&&o.Min==o.Max)&&
                    observed.Select(o=>o.Min).OrderBy(v=>v).SequenceEqual(new uint[]{0x8001,0x800C}),
                    "Window pinning watches only destroy and name-change events and skips its own process");
                check(watched.Hooked,"Pinning installs native hooks only while windows are managed");
                watched.RestoreAll();
                check(!watched.Hooked,"Removing the last pin releases both native hooks");
            }
            check(!observed.Any(o=>o.Min is 0x800A or 0x800B),"Window pinning never subscribes to desktop-wide state or location events");
        }
        finally{WindowPinningModule.HookObserver=null;desktop.Writes=0;}
        module.Toggle(a);module.Toggle(b);
        check(module.Items.Count==2&&desktop.Top.Count==2,"Pinning manages multiple independent windows");
        desktop.Fail=true;module.Remove(a);
        check(module.Items.Count==2&&module.RestoreAll()==2,"Failed unpin preserves ownership for retry and exit reporting");
        desktop.Fail=false;module.Toggle(a);
        check(module.Items.Count==1&&!desktop.Top.Contains(a),"Pin hotkey toggles managed window off");
        module.RestoreAll();desktop.Top.Add(a);int writes=desktop.Writes;module.Toggle(a);
        check(module.Items.Count==0&&desktop.Writes==writes,"Originally topmost window is not adopted or changed");
        desktop.Top.Remove(a);module.Toggle(a);desktop.Targets[a]=new(a,99,99,"other","replacement");writes=desktop.Writes;module.RestoreAll();
        check(module.Items.Count==0&&desktop.Writes==writes,"Reused HWND with different identity is never modified during cleanup");
        desktop.Top.Remove(a);module.Toggle(a);desktop.Top.Remove(a);module.Refresh();
        check(module.Items.Count==0,"Externally revoked topmost is reconciled without fighting application");
        module.Toggle(b);desktop.Targets.Remove(b);module.Refresh();
        check(module.Items.Count==0,"Closed windows are removed from session records");
        desktop.Targets[b]=new(b,2,3,"test","文字窗口");desktop.Top.Remove(b);module.Toggle(b);
        int picks=0;
        var view=new WindowPinningView(host,module,()=>picks++,true,3,0x54,(_,_,_)=>"saved","快捷键已启用：Ctrl + Alt + T");
        var surface=view.View;surface.Width=300;
        var frame=new System.Windows.Controls.Border{Child=surface,Padding=new Thickness(16),Width=332};frame.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty,"Surface");
        frame.Measure(new Size(332,700));frame.Arrange(new Rect(0,0,332,frame.DesiredSize.Height));frame.UpdateLayout();
        var pick=FindControls<System.Windows.Controls.Button>(surface).SingleOrDefault(b=>Equals(b.Content,"窗口置顶"));
        check(pick!=null,"Compact tool row provides a direct window pin button");
        pick!.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        check(picks==1,"Tools card starts window selection directly");
        var details=FindControls<System.Windows.Controls.Button>(surface).Single(b=>Equals(b.Content,"›"));
        details.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        check(picks==1 && FindControls<System.Windows.Controls.Expander>(surface).Any(e=>e.IsExpanded && e.Header?.ToString()?.StartsWith("已置顶")==true),"Details control opens the pinned list without selecting a window");
        var pins=FindControls<System.Windows.Controls.Expander>(surface).First();view.OnShown();
        check(view.AutoRefreshing,"A visible pin manager polls external unpins on a slow timer");
        module.Remove(b);check(Equals(pins.Header,"已置顶 0 个窗口"),"Visible tools card refreshes pinned window count");
        view.OnHidden();check(!view.AutoRefreshing,"A hidden pin manager stops the unpin poll");
        module.Toggle(b);check(Equals(pins.Header,"已置顶 0 个窗口"),"Hidden tools card pauses window-list updates");
        view.OnShown();check(Equals(pins.Header,"已置顶 1 个窗口"),"Returning to tools refreshes the pinned window count");
        var back=FindControls<System.Windows.Controls.Button>(surface).Single(b=>Equals(b.Content,"← 工具"));
        back.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        check(pick.IsVisible || pick.Visibility==Visibility.Visible,"Back returns to compact tool row");
        var bitmap=new RenderTargetBitmap(332,(int)Math.Ceiling(frame.ActualHeight),96,96,PixelFormats.Pbgra32);bitmap.Render(frame);
        var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bitmap));using(var stream=File.Create(Path.Combine(directory,"window-pinning.png")))png.Save(stream);
        view.OnClosed();
        check(surface.ActualWidth==300,"Pin manager renders at compact panel width with scrollable content");
        using(var target=new System.Windows.Forms.Form{Text="FileDock pin verification",ShowInTaskbar=false,StartPosition=System.Windows.Forms.FormStartPosition.Manual,Left=-15000,Top=-15000})
        {
            target.Show();var native=new PinNative(true);var hwnd=target.Handle;var foreground=NativeMethods.GetForegroundWindow();
            using var real=new WindowPinningModule(native,false);
            real.Toggle(hwnd);
            check(real.Items.Count==1&&native.IsTopmost(hwnd),"Native pin operation sets WS_EX_TOPMOST on actual HWND");
            check(NativeMethods.GetForegroundWindow()==foreground,"Pin operation preserves foreground focus");
            real.RestoreAll();check(!native.IsTopmost(hwnd),"Native cleanup restores ordinary window z-order");
            check(new PinNative().Inspect(hwnd)==null,"Production provider excludes FileDock owned windows");
            real.Toggle(hwnd);target.Hide();real.Refresh();
            check(real.Items.Count==1,"Hidden pinned window remains owned for later restoration");
            real.RestoreAll();check(!native.IsTopmost(hwnd),"Exit restoration also clears topmost from hidden windows");
            target.Show();
            real.Toggle(hwnd);target.Close();real.Refresh();check(real.Items.Count==0,"Native closed target is safely forgotten");
        }
        var store=new StorageService(Path.Combine(directory,"pin-config"));var state=new AppState{WindowPinHotkeyEnabled=false,WindowPinModifiers=6,WindowPinKey=0x50};store.Save(state);var loaded=store.Load();
        check(!loaded.WindowPinHotkeyEnabled&&loaded.WindowPinModifiers==6&&loaded.WindowPinKey==0x50,"Custom pin shortcut persists through existing storage");
        state.WindowPinKey=-1;store.Save(state);check(store.Load().WindowPinKey==0x54,"Invalid persisted pin shortcut normalizes safely");
        module.Dispose();check(!desktop.Top.Contains(b),"Module disposal restores only owned windows");

        check((PinNative.TopmostFlags(true) & 0x4000u) == 0x4000u && (PinNative.TopmostFlags(true) & 0x0400u) == 0 &&
              (PinNative.TopmostFlags(false) & 0x4000u) == 0,
            "Hung-window topmost calls use SWP_ASYNCWINDOWPOS (0x4000) rather than SWP_NOSENDCHANGING (0x0400)");
        var hungDesktop = new Desktop();
        var hungHwnd = new IntPtr(300);
        hungDesktop.Targets[hungHwnd] = new(hungHwnd, 5, 6, "hung", "卡死窗口");
        using var hungModule = new WindowPinningModule(hungDesktop, false);
        hungDesktop.Hung.Add(hungHwnd);
        hungModule.Toggle(hungHwnd);
        check(hungModule.Items.Count == 0 && hungDesktop.Writes == 0,
            "Pinning refuses to take ownership of an already-hung window");
        hungDesktop.Hung.Remove(hungHwnd);
        hungModule.Toggle(hungHwnd);
        hungDesktop.Hung.Add(hungHwnd);
        hungModule.Refresh();
        int writesBeforeRestore = hungDesktop.Writes;
        int remaining = hungModule.RestoreAll();
        check(remaining == 0 && hungDesktop.Writes == writesBeforeRestore + 1,
            "A pinned window that becomes hung is retained across refresh and still receives async unpin on restore");
    }
}
