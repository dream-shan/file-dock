using System;
using System.Drawing;
using System.Windows.Forms;

namespace FileDockDemo;

// A native utility form keeps the small translucent entry independent of the
// WPF per-pixel window surface used by the main panel.
internal sealed class DockTabWindow : Form
{
    private readonly MainWindow _owner;
    private Point _start;
    private bool _moved;
    private bool _dark;
    private double? _memoryPercent;
    private bool _memoryWarning, _hovered;
    private double _entryOpacity=.38, _fromOpacity, _toOpacity=.38;
    private readonly ToolTip _memoryTip = new();
    internal bool MemoryWarning => _memoryWarning;
    internal double MemoryIdleOpacity => _entryOpacity;
    private Color _entryAccent, _entryBorder, _entryBackground;
    private Timer? _pressureTimer;
    private long _pressureStart;
    private Color _fromAccent,_fromBorder,_fromBackground,_toAccent,_toBorder,_toBackground;
    internal Color MemoryAccentColor=>_entryAccent;
    internal void SetMemoryPressure(double? percent,bool animate=true)
    {
        _memoryPercent=percent;
        _memoryWarning=MemoryPressure.Warning(_memoryWarning,percent);
        _memoryTip.SetToolTip(this,percent.HasValue ? $"内存占用 {percent.Value:0}%，点击展开整理" : "点击展开文件坞");
        Color normalAccent=_dark ? Color.FromArgb(10,132,255) : Color.FromArgb(0,122,255);
        Color normalBorder=_dark ? Color.FromArgb(99,99,102) : Color.FromArgb(209,209,214);
        Color normalBackground=_dark ? Color.FromArgb(44,44,46) : Color.White;
        double value=percent.HasValue && double.IsFinite(percent.Value) ? Math.Clamp(percent.Value,0,100) : 0;
        double blend=Math.Clamp((value-65)/15,0,1);
        Color amber=_dark ? Color.FromArgb(255,159,10) : Color.FromArgb(255,149,0);
        Color red=_dark ? Color.FromArgb(255,69,58) : Color.FromArgb(255,59,48);
        Color Mix(Color a,Color b,double t) { t=Math.Clamp(t,0,1); return Color.FromArgb((int)Math.Round(a.R+(b.R-a.R)*t),(int)Math.Round(a.G+(b.G-a.G)*t),(int)Math.Round(a.B+(b.B-a.B)*t)); }
        Color fill=value<=65 ? normalBackground : value<=75 ? Mix(normalBackground,amber,Math.Clamp((value-65)/10,0,1)*.72) : Mix(Mix(normalBackground,amber,.72),red,(value-75)/5);
        _toBackground=_memoryWarning ? red : fill;
        _toBorder=_memoryWarning ? (_dark ? Color.FromArgb(255,145,151) : Color.FromArgb(139,15,29)) : Mix(normalBorder,value<=75 ? amber : red,blend);
        _toAccent=_memoryWarning ? Color.White : Mix(Mix(normalAccent,_dark ? Color.FromArgb(255,238,197) : Color.FromArgb(93,59,0),blend),Color.White,Math.Clamp((value-70)/5,0,1));
        _toOpacity=_memoryWarning ? .95 : value<=75 ? .38+.27*Math.Clamp((value-65)/10,0,1) : .65+.20*Math.Clamp((value-75)/5,0,1);
        _pressureTimer?.Stop();
        if(!animate || !Visible || _entryAccent.IsEmpty) { _entryAccent=_toAccent;_entryBorder=_toBorder;_entryBackground=_toBackground;BackColor=_entryBackground;_entryOpacity=_toOpacity;ApplyEntryOpacity();Invalidate();return; }
        if(_entryAccent==_toAccent && _entryBorder==_toBorder && _entryBackground==_toBackground && Math.Abs(_entryOpacity-_toOpacity)<.001)return;
        _fromAccent=_entryAccent;_fromBorder=_entryBorder;_fromBackground=_entryBackground;_fromOpacity=_entryOpacity;_pressureStart=Environment.TickCount64;
        if(_pressureTimer==null){_pressureTimer=new Timer {Interval=30};_pressureTimer.Tick+=(_,_)=>{
            double t=Math.Clamp((Environment.TickCount64-_pressureStart)/300d,0,1);
            _entryAccent=Mix(_fromAccent,_toAccent,t);_entryBorder=Mix(_fromBorder,_toBorder,t);_entryBackground=Mix(_fromBackground,_toBackground,t);
            BackColor=_entryBackground;_entryOpacity=_fromOpacity+(_toOpacity-_fromOpacity)*t;ApplyEntryOpacity();Invalidate();if(t>=1)_pressureTimer.Stop();
        };}
        _pressureTimer.Start();
    }
    internal void ApplyTheme(bool dark)
    {
        _dark = dark;
        SetMemoryPressure(_memoryPercent,false);
        if (ContextMenuStrip != null) ThemeMenus.Apply(ContextMenuStrip, dark);
        Invalidate();
    }
    internal bool IsVisible => Visible;
    internal double ScaleFactor => NativeMethods.WindowDpi(Handle) / 96d;
    internal new double Width => 20;
    internal new double Height => 48;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal new double Left { get => base.Left / ScaleFactor; set => base.Left = (int)Math.Round(value * ScaleFactor); }
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal new double Top { get => base.Top / ScaleFactor; set => base.Top = (int)Math.Round(value * ScaleFactor); }
    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams { get { var p = base.CreateParams; p.ExStyle = (p.ExStyle | 0x80) & ~0x40000; return p; } }

    internal DockTabWindow(MainWindow owner)
    {
        _owner = owner; Text = "文件坞入口";
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true;
        AutoScaleMode = AutoScaleMode.None; StartPosition = FormStartPosition.Manual;
        BackColor = Color.White; Opacity = 0.38; Cursor = Cursors.Hand;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        var menu = new ContextMenuStrip();
        menu.Items.Add("展开文件坞", null, (_, _) => _owner.ExpandPanel());
        menu.Items.Add("退出", null, (_, _) => _owner.Quit()); ContextMenuStrip = menu;
    }
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        NativeMethods.HideFromTaskSwitcher(Handle);
        // Remote desktop is also screen capture: permanent exclusion would
        // leave an invisible but clickable entry in the remote user's view.
        NativeMethods.SetWindowDisplayAffinity(Handle, 0);
    }
    private void UpdateShape()
    {
        ClientSize = new Size((int)Math.Round(Width * ScaleFactor), (int)Math.Round(Height * ScaleFactor));
        NativeMethods.RoundEdgeWindow(Handle, Width, Height);
    }
    internal bool NativeTopmost => IsHandleCreated && !IsDisposed && (NativeMethods.GetExtendedWindowStyle(Handle)&8)!=0;
    internal bool EnsureTopmost()
    {
        if(IsDisposed || !Visible)return false;
        // WinForms may still cache TopMost=true after a native z-order change.
        // Check the actual HWND, and restore without activating the entry.
        if(!NativeTopmost || !NativeMethods.IsAboveForeground(Handle))
            if(!NativeMethods.RaiseWithoutActivation(Handle))return false;
        return NativeTopmost;
    }
    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        // React to actual demotion rather than polling. Screenshot hiding is
        // handled by the owner's capture gate and is never overridden here.
        if(m.Msg==0x0047 && IsHandleCreated && Visible && !IsDisposed && !NativeTopmost)
            _owner?.QueueDockRaise();
    }
    internal new void Show()
    {
        SetMemoryPressure(_memoryPercent,false);
        UpdateShape(); _hovered=false; ApplyEntryOpacity(); base.Show();
        NativeMethods.SetWindowDisplayAffinity(Handle, 0);
        EnsureTopmost();Invalidate();
    }
    private bool _repositioning;
    internal void PlacePhysical(int x, int y, int widthPx, int heightPx)
    {
        _repositioning = true;
        try
        {
            SetBounds(x, y, widthPx, heightPx);
            if (IsHandleCreated) NativeMethods.RoundEdgeWindow(Handle, Width, Height);
        }
        finally { _repositioning = false; }
    }
    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        UpdateShape();
        if (!_repositioning && !IsDisposed) _owner?.Dispatcher.BeginInvoke(() => _owner.PositionDock());
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e); float scale = (float)ScaleFactor;
        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var path = new System.Drawing.Drawing2D.GraphicsPath();
        float radius = 9f * scale;
        float w = ClientSize.Width - 1, h = ClientSize.Height - 1;
        path.AddArc(0, 0, radius * 2, radius * 2, 180, 90);
        path.AddArc(Math.Max(0, w - radius * 2), 0, radius * 2, radius * 2, 270, 90);
        path.AddArc(Math.Max(0, w - radius * 2), Math.Max(0, h - radius * 2), radius * 2, radius * 2, 0, 90);
        path.AddArc(0, Math.Max(0, h - radius * 2), radius * 2, radius * 2, 90, 90);
        path.CloseFigure();
        using var border = new Pen(_entryBorder, scale);
        e.Graphics.DrawPath(border, path);
        using var pen = new Pen(_entryAccent, 1.8f * scale) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round, LineJoin = System.Drawing.Drawing2D.LineJoin.Round };
        float center = ClientSize.Width / 2f, y = ClientSize.Height / 2f;
        float direction = _owner.State.DockSide == "Left" ? -1 : 1;
        e.Graphics.DrawLines(pen, new[] { new PointF(center + direction * 2f * scale, y - 4.5f * scale), new PointF(center - direction * 2f * scale, y), new PointF(center + direction * 2f * scale, y + 4.5f * scale) });
    }
    private void ApplyEntryOpacity() => Opacity = _hovered || Capture ? Math.Max(.9,_entryOpacity) : _entryOpacity;
    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovered=true; ApplyEntryOpacity(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hovered=false; ApplyEntryOpacity(); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e); if (e.Button != MouseButtons.Left) return;
        _start = e.Location; _moved = false; Capture = true;
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e); if (!Capture || e.Button != MouseButtons.Left) return;
        int dx = e.X - _start.X, dy = e.Y - _start.Y;
        if (Math.Abs(dx) + Math.Abs(dy) > 4 * ScaleFactor) _moved = true;
        if (_moved) { base.Left += dx; base.Top += dy; }
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e); if (e.Button != MouseButtons.Left || !Capture) return;
        Capture = false; _hovered=ClientRectangle.Contains(PointToClient(Cursor.Position)); ApplyEntryOpacity();
        if (_moved) _owner.DockMoved(Left, Top); else _owner.ExpandPanel();
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) { _pressureTimer?.Dispose(); _memoryTip.Dispose(); ContextMenuStrip?.Dispose(); }
        base.Dispose(disposing);
    }
}
