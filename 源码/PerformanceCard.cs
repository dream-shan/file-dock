using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;

namespace FileDockDemo;

public sealed class PerformanceCard : Border
{
    private readonly TextBlock _label, _value, _detail, _temperature;
    private readonly PerformanceGraph _graph;
    private readonly Grid _grid;
    private readonly PerformanceRing _ring;
    private bool _ringMode;
    private readonly TextBlock _actionHintText=new() { FontSize=9.5, Margin=new Thickness(0,1,0,0), TextTrimming=TextTrimming.CharacterEllipsis, Visibility=Visibility.Collapsed };
    private bool _isAction, _actionMouseDown;
    internal event EventHandler? ActionRequested;
    internal bool ActionAvailable { get; set; }=true;
    internal string ActionHint { get=>_actionHintText.Text; set=>_actionHintText.Text=value; }
    internal bool IsAction {
        get=>_isAction;
        set { _isAction=value; Focusable=value; Cursor=value ? Cursors.Hand : null;
            _actionHintText.Visibility=value ? Visibility.Visible : Visibility.Collapsed;
            ApplyActionLayout();
        }
    }
    /// <summary>行数与跨行由 <see cref="Ring"/> 与 <see cref="IsAction"/> 共同决定，两个属性任意顺序设置都要得到同一布局。</summary>
    private void ApplyActionLayout()
    {
        int rows=_grid.RowDefinitions.Count;
        bool needsRow=_isAction && _ringMode;
        if(needsRow && rows==3) _grid.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto });
        else if(!needsRow && _ringMode && rows==4) _grid.RowDefinitions.RemoveAt(3);
        Grid.SetRow(_actionHintText,3); Grid.SetColumn(_actionHintText,1);
        if(_ringMode) Grid.SetRowSpan(_ring,_isAction ? 4 : 3);
    }
    internal void CancelPendingAction() => _actionMouseDown=false;
    protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); CancelPendingAction(); }
    internal void RequestAction() { if(IsAction && ActionAvailable) ActionRequested?.Invoke(this,EventArgs.Empty); }
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) {
        base.OnMouseLeftButtonDown(e); if(!IsAction)return; _actionMouseDown=true; Focus(); e.Handled=true;
    }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) {
        base.OnMouseLeftButtonUp(e); if(!IsAction)return;
        bool click=_actionMouseDown && IsMouseOver; _actionMouseDown=false; e.Handled=true; if(click)RequestAction();
    }
    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new MemoryActionPeer(this);
    private sealed class MemoryActionPeer : System.Windows.Automation.Peers.FrameworkElementAutomationPeer, System.Windows.Automation.Provider.IInvokeProvider {
        internal MemoryActionPeer(PerformanceCard owner):base(owner){}
        private PerformanceCard Card=>(PerformanceCard)Owner;
        protected override System.Windows.Automation.Peers.AutomationControlType GetAutomationControlTypeCore()=>Card.IsAction ? System.Windows.Automation.Peers.AutomationControlType.Button : System.Windows.Automation.Peers.AutomationControlType.Group;
        public override object? GetPattern(System.Windows.Automation.Peers.PatternInterface patternInterface)=>Card.IsAction && patternInterface==System.Windows.Automation.Peers.PatternInterface.Invoke ? this : base.GetPattern(patternInterface);
        public void Invoke(){ if(!Card.ActionAvailable)throw new System.Windows.Automation.ElementNotEnabledException(); Card.Dispatcher.BeginInvoke(Card.RequestAction); }
    }
    private string _baseLabel="", _notice="";
    public string Label { get => _baseLabel; set { _baseLabel=value; UpdateNotice(); _graph.MetricLabel=value; } }
    internal string Notice { get=>_notice; set { _notice=value; UpdateNotice(); } }
    private void UpdateNotice() { _label.Text=_baseLabel+(_notice.Length>0 ? " · "+_notice : ""); }
    public Brush Accent { get => _graph.Accent; set { _graph.Accent = value; _value.Foreground = value; _ring.Accent = value; _ring.InvalidateVisual(); } }
    public bool Ring
    {
        get => _ringMode;
        set
        {
            if (_ringMode == value) return;
            _ringMode = value;
            _grid.RowDefinitions.Clear(); _grid.ColumnDefinitions.Clear();
            _grid.VerticalAlignment = value ? VerticalAlignment.Center : VerticalAlignment.Stretch;
            _ring.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            _graph.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            _temperature.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            foreach (var text in new[] { _label, _value, _detail }) Grid.SetColumn(text, value ? 1 : 0);
            _grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _grid.RowDefinitions.Add(new RowDefinition { Height = value ? GridLength.Auto : new GridLength(1, GridUnitType.Star) });
            _grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            if (value)
            {
                Padding = new Thickness(12, 4, 12, 4);
                _value.FontSize = 23;
                _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Grid.SetRow(_label,0); Grid.SetRow(_value,1); Grid.SetRow(_detail,2);
                Grid.SetRowSpan(_ring,3); UpdateRingSize();
            }
            else { Padding = new Thickness(12, 6, 12, 6); _value.FontSize = 25; _grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(18) }); Trend = Trend; }
            ApplyActionLayout();
        }
    }
    private void UpdateRingSize()
    {
        if (!Ring) return;
        bool compact = _grid.ActualWidth > 0 && _grid.ActualWidth < 145;
        _ring.Width = _ring.Height = compact ? 40 : 50;
        _ring.Margin = new Thickness(0,0,compact ? 8 : 10,0);
    }
    public bool Trend
    {
        get => _graph.Trend;
        set
        {
            _graph.Trend = value;
            if (Ring) return;
            _grid.ColumnDefinitions.Clear();
            if(value)
            {
                _grid.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(100) });
                _grid.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(1,GridUnitType.Star) });
            }
            _grid.VerticalAlignment=VerticalAlignment.Center;
            _grid.RowDefinitions[1].Height = value ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
            _grid.RowDefinitions[2].Height = GridLength.Auto;
            _grid.RowDefinitions[3].Height = value ? GridLength.Auto : new GridLength(18);
            Grid.SetRow(_graph, value ? 0 : 3); Grid.SetRowSpan(_graph,value ? 3 : 1); Grid.SetColumn(_graph,value ? 1 : 0);
            Grid.SetRow(_temperature,value ? 3 : 0); Grid.SetColumn(_temperature,value ? 1 : 0); _temperature.HorizontalAlignment=HorizontalAlignment.Left;
            Grid.SetRow(_detail, value ? 3 : 2); Grid.SetColumn(_detail,value ? 1 : 0);
            _graph.MaxHeight = value ? 60 : double.PositiveInfinity;
            _graph.MinHeight = value ? 40 : 0;
            _graph.VerticalAlignment = VerticalAlignment.Stretch;
            _detail.Text = value ? "最近 60 秒" : "正在读取…";
            _detail.FontSize = 10;
            _detail.HorizontalAlignment=value ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
            _detail.Margin = value ? new Thickness(0, 2, 0, 0) : new Thickness(0);
        }
    }
    public string ValueText => _value.Text;
    public string TemperatureText => _temperature.Text;
    internal int HistoryCount => _graph.HistoryCount;
    internal PerformanceGraph Graph => _graph;
    internal string DetailText => _detail.Text;
    internal PerformanceRing RingChart => _ring;
    internal bool CapacityFits => _detail.ActualWidth >= new FormattedText(_detail.Text,
        System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
        new Typeface(_detail.FontFamily,_detail.FontStyle,_detail.FontWeight,_detail.FontStretch),
        _detail.FontSize,_detail.Foreground,VisualTreeHelper.GetDpi(this).PixelsPerDip).WidthIncludingTrailingWhitespace;
    internal void ApplyTheme(Brush accent)
    {
        SetResourceReference(BackgroundProperty, "PaneCard");
        SetResourceReference(BorderBrushProperty,"PaneOutline");
        _label.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        _temperature.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        _detail.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        _actionHintText.SetResourceReference(TextBlock.ForegroundProperty,"Muted");
        Accent = accent; _graph.Track = ThemePalette.Brush("Track"); _graph.InvalidateVisual();
        _ring.Track = ThemePalette.Brush("Track"); _ring.InvalidateVisual();
    }

    public PerformanceCard()
    {
        CornerRadius = new CornerRadius(14); Background = new SolidColorBrush(Color.FromRgb(245, 245, 247)); BorderThickness = new Thickness(1); Padding = new Thickness(12, 6, 12, 6);
        var grid = _grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(18) });
        _label = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(29, 29, 31)) };
        _temperature = new TextBlock { FontSize = 11, FontWeight = FontWeights.Medium, Foreground = Brushes.SlateGray, HorizontalAlignment = HorizontalAlignment.Right };
        System.Windows.Documents.Typography.SetNumeralAlignment(_temperature, FontNumeralAlignment.Tabular);
        _value = new TextBlock { Text = "—", FontSize = 25, FontFamily = new FontFamily("Segoe UI Variable, Segoe UI"), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        System.Windows.Documents.Typography.SetNumeralAlignment(_value, FontNumeralAlignment.Tabular);
        _detail = new TextBlock { Text = "正在读取…", FontSize = 10, Foreground = Brushes.SlateGray, TextTrimming = TextTrimming.CharacterEllipsis };
        System.Windows.Documents.Typography.SetNumeralAlignment(_detail, FontNumeralAlignment.Tabular);
        _graph = new PerformanceGraph();
        _ring = new PerformanceRing { Width=50,Height=50,VerticalAlignment=VerticalAlignment.Center,Visibility=Visibility.Collapsed };
        Grid.SetRow(_value, 1); Grid.SetRow(_detail, 2); Grid.SetRow(_graph, 3);
        grid.Children.Add(_label); grid.Children.Add(_temperature); grid.Children.Add(_value); grid.Children.Add(_detail); grid.Children.Add(_graph);
        grid.Children.Add(_ring); grid.Children.Add(_actionHintText); grid.SizeChanged += (_,_) => UpdateRingSize();
        Child = grid; Accent = new SolidColorBrush(Color.FromRgb(0, 122, 255));
        System.Windows.Automation.AutomationProperties.SetName(this, "性能指标");
    }
    internal void Set(double? percent, string detail, double? temperature = null, bool showTemperature = false)
    {
        if (Ring) percent = PerformanceRing.Normalize(percent);
        _value.Text = percent.HasValue ? $"{Math.Clamp(percent.Value, 0, 100):0}%" : "—";
        _detail.Text = Trend ? "最近 60 秒" : detail;
        _temperature.Text = showTemperature ? temperature.HasValue ? $"{temperature:0}°C" : "温度 —" : "";
        if (Ring) _ring.Set(percent); else _graph.Add(percent);
        System.Windows.Automation.AutomationProperties.SetName(this, $"{Label} {_value.Text} {_temperature.Text} {_detail.Text}");
    }
    internal void Reset()
    {
        _graph.Clear(); _value.Text = "—"; _detail.Text = Trend ? "最近 60 秒" : "正在读取…";
        _ring.Set(null);
        if (_temperature.Text.Length > 0) _temperature.Text = "温度 —";
    }
}

internal sealed class PerformanceRing : FrameworkElement
{
    internal Brush Accent = Brushes.Teal;
    private static readonly DependencyProperty DisplayPercentProperty=DependencyProperty.Register(nameof(DisplayPercent),typeof(double),typeof(PerformanceRing),new FrameworkPropertyMetadata(0d,FrameworkPropertyMetadataOptions.AffectsRender));
    internal double DisplayPercent { get=>(double)GetValue(DisplayPercentProperty); private set=>SetValue(DisplayPercentProperty,value); }
    internal bool OperationActive { get; private set; }
    private async System.Threading.Tasks.Task AnimateAsync(double target,int milliseconds,System.Threading.CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var animation=new System.Windows.Media.Animation.DoubleAnimation(DisplayPercent,target,TimeSpan.FromMilliseconds(milliseconds)) { FillBehavior=System.Windows.Media.Animation.FillBehavior.Stop };
        DisplayPercent=target; BeginAnimation(DisplayPercentProperty,animation);
        try { await System.Threading.Tasks.Task.Delay(milliseconds,token); }
        finally { BeginAnimation(DisplayPercentProperty,null); DisplayPercent=target; }
    }
    internal async System.Threading.Tasks.Task BeginOperationAsync(System.Threading.CancellationToken token)
    { OperationActive=true; await AnimateAsync(0,250,token); }
    internal async System.Threading.Tasks.Task FinishOperationAsync(System.Threading.CancellationToken token)
    { try { await AnimateAsync(Percent??0,500,token); } finally { AbortOperation(); } }
    internal void AbortOperation() { OperationActive=false;BeginAnimation(DisplayPercentProperty,null);DisplayPercent=Percent??0; }
    internal Brush Track = Brushes.LightGray;
    internal double? Percent { get; private set; }
    private Pen? _trackPen, _accentPen;
    private double _penThickness = -1;
    private Brush? _penAccent, _penTrack;
    internal static double? Normalize(double? value) => value.HasValue && double.IsFinite(value.Value) ? Math.Clamp(value.Value,0,100) : null;
    internal void Set(double? value) { Percent=Normalize(value); if(!OperationActive)DisplayPercent=Percent??0; InvalidateVisual(); }
    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        double size=Math.Min(ActualWidth,ActualHeight);
        if(size < 8) return;
        double thickness=size*.145, radius=(size-thickness)/2;
        var center=new Point(ActualWidth/2,ActualHeight/2);
        // 圆环随读数每秒重绘，画笔按线宽与颜色缓存，避免持续分配。
        if(_trackPen==null || _accentPen==null || _penThickness!=thickness || !ReferenceEquals(_penAccent,Accent) || !ReferenceEquals(_penTrack,Track))
        {
            _penThickness=thickness;_penAccent=Accent;_penTrack=Track;
            // 与图表一致：只在画刷已冻结时才冻结画笔，避免冻结共享的强调色画刷。
            var trackPen=new Pen(Track,thickness); if(Track.IsFrozen && trackPen.CanFreeze)trackPen.Freeze(); _trackPen=trackPen;
            var accentPen=new Pen(Accent,thickness) { StartLineCap=PenLineCap.Round,EndLineCap=PenLineCap.Round }; if(Accent.IsFrozen && accentPen.CanFreeze)accentPen.Freeze(); _accentPen=accentPen;
        }
        drawing.DrawEllipse(null,_trackPen,center,radius,radius);
        double shown=DisplayPercent;
        if(shown<=0) return;
        var pen=_accentPen;
        if(shown >= 100) { drawing.DrawEllipse(null,pen,center,radius,radius); return; }
        double angle=shown*Math.PI/50;
        var geometry=new StreamGeometry();
        using(var context=geometry.Open())
        {
            context.BeginFigure(new Point(center.X,center.Y-radius),false,false);
            context.ArcTo(new Point(center.X+radius*Math.Sin(angle),center.Y-radius*Math.Cos(angle)),
                new Size(radius,radius),0,shown>50,SweepDirection.Clockwise,true,false);
        }
        geometry.Freeze(); drawing.DrawGeometry(null,pen,geometry);
    }
}

internal sealed class PerformanceGraph : FrameworkElement
{
    internal const int MaximumSamples = 60;
    private readonly Queue<double?> _values = new();
    private readonly ToolTip _hoverTip = new() { Placement = System.Windows.Controls.Primitives.PlacementMode.Mouse, Content = "正在读取…" };
    private int _hoverIndex = -1;
    private Brush? _areaBrush, _areaAccent, _softTrack;
    private Pen? _gridPen, _baselinePen, _linePen;
    internal string MetricLabel = "";
    private Brush _accent = Brushes.RoyalBlue, _track = new SolidColorBrush(Color.FromRgb(224, 231, 242));
    internal Brush Accent { get => _accent; set { _accent = value; ResetRenderCache(); InvalidateVisual(); } }
    internal Brush Track { get => _track; set { _track = value; ResetRenderCache(); InvalidateVisual(); } }
    private bool _trend;
    internal bool Trend { get => _trend; set { _trend = value; ToolTip = value ? _hoverTip : null; } }
    internal int HistoryCount => _values.Count;
    /// <summary>主题或强调色变化后丢弃缓存的画笔/画刷，避免继续用旧颜色绘制。</summary>
    private void ResetRenderCache() { _areaBrush = null; _areaAccent = null; _softTrack = null; _gridPen = null; _baselinePen = null; _linePen = null; }
    /// <summary>
    /// 冻结画笔会连带冻结它引用的画刷；强调色画刷由内存卡片共享并需要继续做颜色动画，
    /// 因此只在画刷本身已冻结时才冻结画笔。
    /// </summary>
    private static Pen CreatePen(Brush brush, double thickness, bool round)
    {
        var pen = new Pen(brush, thickness);
        if (round) { pen.StartLineCap = PenLineCap.Round; pen.EndLineCap = PenLineCap.Round; pen.LineJoin = PenLineJoin.Round; }
        if (brush.IsFrozen && pen.CanFreeze) pen.Freeze();
        return pen;
    }
    internal PerformanceGraph()
    {
        ToolTipService.SetInitialShowDelay(this, 150);
        ToolTipService.SetShowDuration(this, 60000);
        MouseLeave += (_, _) => _hoverIndex = -1;
    }
    internal void Add(double? value)
    {
        _values.Enqueue(value.HasValue && double.IsFinite(value.Value) ? Math.Clamp(value.Value, 0, 100) : null);
        while (_values.Count > MaximumSamples) _values.Dequeue();
        _hoverIndex = -1;
        if (IsMouseOver) UpdateHover(Mouse.GetPosition(this).X);
        InvalidateVisual();
    }
    internal void Clear() { _values.Clear(); _hoverIndex = -1; _hoverTip.IsOpen = false; InvalidateVisual(); }
    internal static double PlotY(double percent, double height) => 3 + Math.Max(0, height - 6) * (1 - Math.Clamp(percent, 0, 100) / 100);
    internal string HoverText(double x, double width)
    {
        int slot = Math.Clamp((int)Math.Round(x / Math.Max(1, width) * (MaximumSamples - 1)), 0, MaximumSamples - 1);
        int index = slot - (MaximumSamples - _values.Count);
        if (index < 0 || index >= _values.Count) return "此时段暂无采样";
        double? value = _values.ElementAt(index);
        string age = slot == MaximumSamples - 1 ? "最新采样" : $"{MaximumSamples - 1 - slot} 秒前";
        return $"{MetricLabel} · {age} · " + (value.HasValue ? $"{value.Value:0.#}%" : "暂不可用");
    }
    private void UpdateHover(double x)
    {
        int slot = Math.Clamp((int)Math.Round(x / Math.Max(1, ActualWidth) * (MaximumSamples - 1)), 0, MaximumSamples - 1);
        if (_hoverIndex == slot) return;
        _hoverIndex = slot; _hoverTip.Content = HoverText(x, ActualWidth);
    }
    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if (Trend) UpdateHover(e.GetPosition(this).X); }
    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        double w = ActualWidth, h = ActualHeight - 6;
        if (w <= 0 || h <= 0) return;
        var background = Track;
        if (!Trend)
        {
            drawing.DrawRoundedRectangle(background, null, new Rect(0, h / 2, w, 4), 2, 2);
            double? last = null; foreach (var value in _values) last = value;
            if (last.HasValue) drawing.DrawRoundedRectangle(Accent, null, new Rect(0, h / 2, w * Math.Clamp(last.Value, 0, 100) / 100, 4), 2, 2);
            return;
        }
        // The transparent surface also makes the entire chart available for hover.
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, ActualHeight));
        // 每秒重绘多次时不能反复分配画笔与虚线样式，按 Track/Accent 缓存并冻结。
        if (_gridPen == null || _baselinePen == null || _softTrack == null)
        {
            var soft = background.Clone(); soft.Opacity *= .55; if (soft.CanFreeze) soft.Freeze(); _softTrack = soft;
            // 先设置虚线样式再冻结，冻结后 Pen 上的属性就不可再写。
            var gridPen = new Pen(_softTrack, .6) { DashStyle = new DashStyle(new[] { 2d, 4d }, 0) };
            if (_softTrack.IsFrozen && gridPen.CanFreeze) gridPen.Freeze();
            _gridPen = gridPen;
            _baselinePen = CreatePen(_softTrack, .8, false);
        }
        var gridPenCached = _gridPen!;
        foreach (double percent in new[] { 25d, 50d, 75d })
            drawing.DrawLine(gridPenCached, new Point(0, PlotY(percent, ActualHeight)), new Point(w, PlotY(percent, ActualHeight)));
        drawing.DrawLine(_baselinePen!, new Point(0, h + 3), new Point(w, h + 3));
        if (!ReferenceEquals(_areaAccent, Accent))
        {
            _areaAccent = Accent;
            if (Accent is SolidColorBrush solid)
            {
                var c = solid.Color;
                var gradient = new LinearGradientBrush(Color.FromArgb(72, c.R, c.G, c.B), Color.FromArgb(4, c.R, c.G, c.B), 90);
                if (gradient.CanFreeze) gradient.Freeze();
                _areaBrush = gradient;
            }
            else { var brush = Accent.Clone(); brush.Opacity *= .16; if (brush.CanFreeze) brush.Freeze(); _areaBrush = brush; }
        }
        _linePen ??= CreatePen(Accent, 2.2, true);
        var pen = _linePen;
        var segment = new List<Point>();
        void DrawSegment()
        {
            if (segment.Count == 0) return;
            var area = new StreamGeometry();
            using (var context = area.Open())
            {
                context.BeginFigure(new Point(segment[0].X, h + 3), true, true);
                foreach (var point in segment) context.LineTo(point, true, false);
                context.LineTo(new Point(segment[^1].X, h + 3), true, false);
            }
            area.Freeze(); drawing.DrawGeometry(_areaBrush, null, area);
            if (segment.Count == 1) drawing.DrawEllipse(Accent, null, segment[0], 2.2, 2.2);
            else
            {
                var line = new StreamGeometry();
                using (var context = line.Open()) { context.BeginFigure(segment[0], false, false); foreach (var point in segment.Skip(1)) context.LineTo(point, true, false); }
                line.Freeze(); drawing.DrawGeometry(null, pen, line);
                drawing.DrawEllipse(Accent, null, segment[^1], 2.3, 2.3);
            }
            segment.Clear();
        }
        int index = MaximumSamples - _values.Count;
        foreach (var value in _values)
        {
            if (value.HasValue)
            {
                segment.Add(new Point(index * w / (MaximumSamples - 1), PlotY(value.Value, ActualHeight)));
            }
            else DrawSegment();
            index++;
        }
        DrawSegment();
    }
}
