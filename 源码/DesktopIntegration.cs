using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace FileDockDemo;

internal static partial class NativeMethods
{
    internal const int HotkeyId = 0xD0C;
    private const int ExtendedStyleIndex = -20;
    private const long ToolWindowStyle = 0x00000080, AppWindowStyle = 0x00040000;
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)] private static extern IntPtr GetWindowLongPtr64(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)] private static extern int GetWindowLong32(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)] private static extern IntPtr SetWindowLongPtr64(IntPtr window, int index, IntPtr value);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)] private static extern int SetWindowLong32(IntPtr window, int index, int value);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    internal static long GetExtendedWindowStyle(IntPtr window)
    {
        Marshal.SetLastPInvokeError(0);
        long style = IntPtr.Size == 8 ? GetWindowLongPtr64(window, ExtendedStyleIndex).ToInt64() : GetWindowLong32(window, ExtendedStyleIndex);
        int error = Marshal.GetLastPInvokeError();
        if (style == 0 && error != 0) throw new Win32Exception(error);
        return style;
    }

    internal static void HideFromTaskSwitcher(IntPtr window)
    {
        // ShowInTaskbar alone does not exclude WPF windows from Alt+Tab.
        // Keep activation enabled so the panel still accepts clicks and typing.
        long style = (GetExtendedWindowStyle(window) | ToolWindowStyle) & ~AppWindowStyle;
        Marshal.SetLastPInvokeError(0);
        long previous = IntPtr.Size == 8
            ? SetWindowLongPtr64(window, ExtendedStyleIndex, new IntPtr(style)).ToInt64()
            : SetWindowLong32(window, ExtendedStyleIndex, unchecked((int)style));
        int error = Marshal.GetLastPInvokeError();
        if (previous == 0 && error != 0) throw new Win32Exception(error);
        // Refresh cached styles without moving, resizing, activating or reordering.
        if (!SetWindowPos(window, IntPtr.Zero, 0, 0, 0, 0, 0x0037))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    [DllImport("user32.dll", SetLastError = true)] internal static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] internal static extern bool UnregisterHotKey(IntPtr window, int id);
    [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    internal static bool IsAboveForeground(IntPtr window)
    {
        IntPtr foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero || foreground == window) return true;
        // Bound traversal because another process can destroy/reorder windows.
        IntPtr current = foreground;
        for (int i = 0; i < 512 && current != IntPtr.Zero; i++)
        {
            current = GetWindow(current, 3); // GW_HWNDPREV: next window above.
            if (current == window) return true;
        }
        return false;
    }
    internal delegate void WinEventCallback(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint threadId, uint time);
    [DllImport("user32.dll")] internal static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventCallback callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] internal static extern bool UnhookWinEvent(IntPtr hook);
    // HWND_TOPMOST, NOSIZE | NOMOVE | NOACTIVATE. Restore z-order without
    // stealing focus from the foreground application or polling every second.
    [DllImport("user32.dll")] internal static extern bool EnableWindow(IntPtr window, bool enabled);
    [DllImport("user32.dll")] internal static extern bool IsWindowEnabled(IntPtr window);
    // Change the target window's band without reordering its owner.
    private const uint KeepOwnerOrder = 0x0200;
    internal static bool SetCaptureTopmost(IntPtr window,bool topmost) =>
        SetWindowPos(window,new IntPtr(topmost ? -1 : -2),0,0,0,0,0x0013 | KeepOwnerOrder);
    internal static bool RaiseWithoutActivation(IntPtr window) =>
        SetWindowPos(window, new IntPtr(-1), 0, 0, 0, 0, 0x0013 | KeepOwnerOrder);
    internal static bool RaisePanelWithoutActivation(IntPtr window, bool topmost) =>
        SetWindowPos(window, topmost ? new IntPtr(-1) : IntPtr.Zero, 0, 0, 0, 0, 0x0013 | KeepOwnerOrder);
    internal static bool MoveWindowPhysical(IntPtr window, int x, int y) =>
        SetWindowPos(window, IntPtr.Zero, x, y, 0, 0, 0x0015); // SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int ellipseWidth, int ellipseHeight);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr region);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr window, IntPtr region, bool redraw);
    [DllImport("user32.dll", EntryPoint = "GetDpiForWindow")] internal static extern uint WindowDpi(IntPtr window);
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);
    internal static (double ScaleX, double ScaleY)? MonitorDpiScale(System.Drawing.Rectangle bounds)
    {
        try
        {
            var pt = new NativePoint { X = bounds.Left + bounds.Width / 2, Y = bounds.Top + bounds.Height / 2 };
            IntPtr monitor = MonitorFromPoint(pt, 2); // MONITOR_DEFAULTTONEAREST
            if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, 0, out uint dx, out uint dy) == 0 && dx >= 48 && dy >= 48)
                return (dx / 96d, dy / 96d);
        }
        catch { }
        return null;
    }
    internal static void RoundEdgeWindow(IntPtr window, double width, double height)
    {
        double scale = WindowDpi(window) / 96d;
        var region = CreateRoundRectRgn(0, 0, (int)Math.Ceiling(width * scale) + 1, (int)Math.Ceiling(height * scale) + 1, (int)(20 * scale), (int)(20 * scale));
        if (region != IntPtr.Zero && SetWindowRgn(window, region, true) == 0) DeleteObject(region);
    }
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int left,int top,int right,int bottom);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(IntPtr target,IntPtr first,IntPtr second,int mode);
    internal static void PlaceRail(IntPtr h,int x,int y,int width,int height)=>SetWindowPos(h,IntPtr.Zero,x,y,width,height,0x0014);
    internal static void ShapePagePanel(IntPtr window,double width,double height)
    {
        double scale=WindowDpi(window)/96d;
        var region=CreateRoundRectRgn(0,0,(int)Math.Round(width*scale)+1,(int)Math.Round(height*scale)+1,(int)Math.Round(36*scale),(int)Math.Round(36*scale));
        if(region!=IntPtr.Zero && SetWindowRgn(window,region,true)==0)DeleteObject(region);
    }
    internal static void ShapeRailWindow(IntPtr window,double scale,bool right,int selectedIndex,int count)
    {
        int P(double v)=>(int)Math.Round(v*scale);var region=CreateRectRgn(0,0,0,0);
        try{for(int i=0;i<count;i++){int top=i*52;bool selected=i==selectedIndex;
            var tab=CreateRoundRectRgn(P(right?0:selected?0:4),P(top),P(right?(selected?34:30):34)+1,P(top+44)+1,P(16),P(16));
            var join=CreateRectRgn(P(right?0:24),P(top),P(right?10:34)+1,P(top+44)+1);
            try{if(tab==IntPtr.Zero || join==IntPtr.Zero || CombineRgn(tab,tab,join,2)==0 || CombineRgn(region,region,tab,2)==0)return;}finally{if(tab!=IntPtr.Zero)DeleteObject(tab);if(join!=IntPtr.Zero)DeleteObject(join);}}
            if(SetWindowRgn(window,region,true)!=0)region=IntPtr.Zero;
        }finally{if(region!=IntPtr.Zero)DeleteObject(region);}
    }
}
