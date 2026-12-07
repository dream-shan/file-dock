using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using FileDockDemo.Features.ControlCenter;

namespace FileDockDemo.Features.DockShell.Popovers;

// Win11 / macOS inspired Control Center Popover wired directly to real Audio, Brightness, Power, Wireless & Hardware controllers.
internal sealed class ControlCenterPopoverView : IDockPopoverContent
{
    private readonly DockShellController _shell;
    private readonly StackPanel _root = new();
    private readonly StackPanel _homeView = new();
    private readonly Grid _detailHost = new() { Visibility = Visibility.Collapsed };
    private readonly ContentPresenter _detailContent = new();
    private readonly TextBlock _detailTitle = new() { FontSize = 14, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };

    private sealed record QuickTileVisual(Border Pill, Button MainButton, TextBlock Icon, Border? Divider, Button? MoreButton, TextBlock SubText);

    // Live home controls
    private QuickTileVisual? _wifiTile, _btTile, _powerTile, _muteTile, _micTile, _pinTile;
    private TextBlock? _batteryText;
    private Slider? _volSlider, _briSlider;
    private TextBlock? _volNum, _briNum;
    private bool _dark;
    private bool _binding;
    private bool _subscribed;
    private bool _inDetail;
    private FrameworkElement? _reparentedControl;
    private Panel? _reparentedOriginalParent;

    internal string? WifiSummaryForTest => _wifiTile?.SubText.Text;
    internal string? BluetoothSummaryForTest => _btTile?.SubText.Text;

    public double PreferredWidth => 356;
    public UIElement View => _root;

    internal ControlCenterPopoverView(DockShellController shell)
    {
        _shell = shell;
        _dark = shell.Owner.IsDarkTheme;
    }

    public void ApplyTheme(bool dark)
    {
        _dark = dark;
        BuildLayout();
        SyncSnapshots();
    }

    public bool TryNavigateBack()
    {
        if (!_inDetail) return false;
        ExitDetail();
        return true;
    }

    public void OnShown()
    {
        BuildLayout();
        var o = _shell.Owner;
        o.EnsureControlCenterInitialized();
        if (!_subscribed)
        {
            if (o.AudioControllerService != null) o.AudioControllerService.Changed += OnAudioChanged;
            if (o.BrightnessControllerService != null) o.BrightnessControllerService.Changed += OnBrightnessChanged;
            if (o.PowerControllerService != null) o.PowerControllerService.Changed += OnPowerChanged;
            if (o.ControlCenterInstance != null)
            {
                o.ControlCenterInstance.WifiStateChanged += OnWifiChanged;
                o.ControlCenterInstance.BluetoothStateChanged += OnBluetoothChanged;
            }
            _subscribed = true;
        }
        o.AudioControllerService?.SetActive(true);
        o.BrightnessControllerService?.SetActive(true);
        o.PowerControllerService?.SetActive(true);
        o.HardwareControllerService?.SetActive(true);
        o.ControlCenterInstance?.SetExternalWirelessActive(true);
        o.ControlCenterInstance?.RefreshWireless();
        SyncSnapshots();
    }

    public void OnHidden()
    {
        var o = _shell.Owner;
        if (_subscribed)
        {
            if (o.AudioControllerService != null) o.AudioControllerService.Changed -= OnAudioChanged;
            if (o.BrightnessControllerService != null) o.BrightnessControllerService.Changed -= OnBrightnessChanged;
            if (o.PowerControllerService != null) o.PowerControllerService.Changed -= OnPowerChanged;
            if (o.ControlCenterInstance != null)
            {
                o.ControlCenterInstance.WifiStateChanged -= OnWifiChanged;
                o.ControlCenterInstance.BluetoothStateChanged -= OnBluetoothChanged;
            }
            _subscribed = false;
        }
        ExitDetail(closing: true);
        o.ControlCenterInstance?.SetExternalWirelessActive(false);
        if (!o.IsVisible || !o.IsControlPage)
        {
            o.AudioControllerService?.SetActive(false);
            o.BrightnessControllerService?.SetActive(false);
            o.PowerControllerService?.SetActive(false);
            o.HardwareControllerService?.SetActive(false);
        }
    }

    public void Dispose() => OnHidden();

    private void OnAudioChanged(AudioSnapshot snap) => _root.Dispatcher.BeginInvoke(() => BindAudio(snap));
    private void OnBrightnessChanged(BrightnessSnapshot snap) => _root.Dispatcher.BeginInvoke(() => BindBrightness(snap));
    private void OnPowerChanged(PowerSnapshot snap) => _root.Dispatcher.BeginInvoke(() => BindPower(snap));
    private void OnWifiChanged(WirelessQuickState state) => _root.Dispatcher.BeginInvoke(() => BindWifi(state));
    private void OnBluetoothChanged(WirelessQuickState state) => _root.Dispatcher.BeginInvoke(() => BindBluetooth(state));

    private static void DetachFromParent(FrameworkElement el)
    {
        if (el.Parent is Panel p) p.Children.Remove(el);
        else if (el.Parent is ContentControl cc) cc.Content = null;
        else if (el.Parent is Decorator d) d.Child = null;
    }

    private void BuildLayout()
    {
        ExitDetail();
        DetachFromParent(_detailTitle);
        DetachFromParent(_detailContent);
        _root.Children.Clear();
        _homeView.Children.Clear();
        _detailHost.Children.Clear();

        // Header
        var header = new DockPanel { Margin = new Thickness(2, 0, 2, 12) };
        var gearBtn = DockThemeHelper.MakeFlatButton(
            new TextBlock { Text = "\uE713", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 14, Foreground = DockThemeHelper.Muted(_dark) },
            () => { _shell.CloseActivePopover(); _shell.OpenStudio("control"); }, _dark, 8, new Thickness(6));
        gearBtn.ToolTip = "在工作台打开完整控制中心";
        DockPanel.SetDock(gearBtn, System.Windows.Controls.Dock.Right);
        header.Children.Add(gearBtn);

        var refreshBtn = DockThemeHelper.MakeFlatButton(
            new TextBlock { Text = "\uE72C", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13, Foreground = DockThemeHelper.Muted(_dark) },
            () =>
            {
                _shell.Owner.AudioControllerService?.Refresh();
                _shell.Owner.BrightnessControllerService?.Refresh();
                _shell.Owner.PowerControllerService?.Refresh();
                _shell.Owner.HardwareControllerService?.Refresh();
                _shell.Owner.ControlCenterInstance?.RefreshWireless();
            }, _dark, 8, new Thickness(6));
        refreshBtn.ToolTip = "刷新状态";
        DockPanel.SetDock(refreshBtn, System.Windows.Controls.Dock.Right);
        header.Children.Add(refreshBtn);

        header.Children.Add(new TextBlock { Text = "控制中心", FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = DockThemeHelper.Ink(_dark), VerticalAlignment = VerticalAlignment.Center });
        _homeView.Children.Add(header);

        // 3x2 Win11 Quick Tiles
        var grid = new UniformGrid { Columns = 3, Margin = new Thickness(-4, 0, -4, 0) };
        grid.Children.Add(BuildQuickTile("\uE701", "Wi‑Fi", "读取中…", out _wifiTile,
            () => _shell.Owner.ControlCenterInstance?.ToggleWifi(),
            () => OpenFullControlInDetail("Wi‑Fi", cc => cc.OpenWifiDetails())));

        grid.Children.Add(BuildQuickTile("\uE702", "蓝牙", "读取中…", out _btTile,
            () => _shell.Owner.ControlCenterInstance?.ToggleBluetooth(),
            () => OpenFullControlInDetail("蓝牙", cc => cc.OpenBluetoothDetails())));

        grid.Children.Add(BuildQuickTile("\uE945", "电源模式", "平衡", out _powerTile,
            CyclePowerMode,
            () => OpenFullControlInDetail("电源与计划", cc => cc.OpenPowerDetails())));

        grid.Children.Add(BuildQuickTile("\uE767", "静音", "关", out _muteTile, ToggleOutputMute, null));
        grid.Children.Add(BuildQuickTile("\uE720", "麦克风", "开", out _micTile, ToggleMicMute, null));
        grid.Children.Add(BuildQuickTile("\uE718", "固定置顶", _shell.Owner.IsPinned ? "开" : "关", out _pinTile, TogglePinDock, null));
        _homeView.Children.Add(grid);

        // Volume & Brightness Sliders
        _homeView.Children.Add(BuildSliderPill("\uE767", "音量", out _volSlider, out _volNum,
            val =>
            {
                var target = _shell.Owner.AudioControllerService?.Current.Output?.Target;
                if (target != null) _shell.Owner.AudioControllerService!.SetLevel(target, volume: val);
            },
            () => OpenFullControlInDetail("应用音量", cc => cc.OpenAudioSessions())));

        _homeView.Children.Add(BuildSliderPill("\uE706", "亮度", out _briSlider, out _briNum,
            val =>
            {
                var snap = _shell.Owner.BrightnessControllerService?.Current;
                var dev = snap?.Devices.FirstOrDefault(d => d.Id == _shell.Owner.State.PreferredBrightnessDisplayId)
                    ?? snap?.Devices.FirstOrDefault(d => d.Primary)
                    ?? snap?.Devices.FirstOrDefault();
                if (dev != null) _shell.Owner.BrightnessControllerService!.SetBrightness(dev.Target, val);
            },
            () => OpenFullControlInDetail("显示器亮度", cc => cc.OpenDisplayDetails())));

        // Footer: Power supply + Hardware & Legion Performance
        var footBorder = new Border
        {
            BorderBrush = DockThemeHelper.Hairline(_dark),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Margin = new Thickness(2, 12, 2, 0),
            Padding = new Thickness(0, 9, 0, 0)
        };
        var foot = new DockPanel();
        var hwBtn = DockThemeHelper.MakeFlatButton(
            new TextBlock { Text = "硬件与性能 ›", FontSize = 12, FontWeight = FontWeights.Medium, Foreground = DockThemeHelper.Accent(_dark) },
            () => OpenFullControlInDetail("硬件与性能", cc => cc.OpenHardwareDetails()), _dark, 6, new Thickness(6, 2, 6, 2));
        DockPanel.SetDock(hwBtn, System.Windows.Controls.Dock.Right);
        foot.Children.Add(hwBtn);
        _batteryText = new TextBlock { Text = "⚡ 供电状态读取中…", FontSize = 11.5, Foreground = DockThemeHelper.Muted(_dark), VerticalAlignment = VerticalAlignment.Center };
        foot.Children.Add(_batteryText);
        footBorder.Child = foot;
        _homeView.Children.Add(footBorder);

        // Detail subview host
        var detailStack = new StackPanel();
        var backRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var backBtn = DockThemeHelper.MakeFlatButton(
            new TextBlock { Text = "‹  返回控制中心", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = DockThemeHelper.Accent(_dark) },
            () => ExitDetail(), _dark, 8, new Thickness(4, 3, 8, 3));
        DockPanel.SetDock(backBtn, System.Windows.Controls.Dock.Left);
        backRow.Children.Add(backBtn);
        _detailTitle.Foreground = DockThemeHelper.Ink(_dark);
        _detailTitle.HorizontalAlignment = HorizontalAlignment.Right;
        backRow.Children.Add(_detailTitle);
        detailStack.Children.Add(backRow);
        detailStack.Children.Add(new ScrollViewer
        {
            Content = _detailContent,
            MaxHeight = 460,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        });
        _detailHost.Children.Add(detailStack);

        _root.Children.Add(_homeView);
        _root.Children.Add(_detailHost);
    }

    private StackPanel BuildQuickTile(string glyph, string title, string sub, out QuickTileVisual visual, Action onMain, Action? onMore)
    {
        var g = new Grid { Height = 44 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (onMore != null) g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });

        var iconBlock = new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = DockThemeHelper.Ink(_dark)
        };
        var mainBtn = new Button
        {
            Content = iconBlock,
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Cursor = Cursors.Hand,
            Foreground = DockThemeHelper.Ink(_dark)
        };
        mainBtn.SetResourceReference(FrameworkElement.StyleProperty, "QuietButton");
        mainBtn.Click += (_, _) => onMain();
        g.Children.Add(mainBtn);

        Border? sep = null;
        Button? moreBtn = null;
        if (onMore != null)
        {
            sep = new Border { BorderThickness = new Thickness(1, 0, 0, 0), BorderBrush = DockThemeHelper.Hairline(_dark), Margin = new Thickness(0, 9, 0, 9) };
            moreBtn = new Button
            {
                Content = "›", FontSize = 15, Padding = new Thickness(0), Background = Brushes.Transparent,
                BorderThickness = new Thickness(0), Cursor = Cursors.Hand, Foreground = DockThemeHelper.Muted(_dark),
                ToolTip = title + "详情"
            };
            moreBtn.SetResourceReference(FrameworkElement.StyleProperty, "QuietButton");
            moreBtn.Click += (_, _) => onMore();
            sep.Child = moreBtn;
            Grid.SetColumn(sep, 1);
            g.Children.Add(sep);
        }

        var pillBorder = new Border
        {
            CornerRadius = new CornerRadius(13),
            BorderThickness = new Thickness(1),
            Background = DockThemeHelper.TileBg(_dark),
            BorderBrush = DockThemeHelper.GlassBorder(_dark),
            Child = g
        };

        var subText = new TextBlock
        {
            Text = sub, FontSize = 11, Foreground = DockThemeHelper.Muted(_dark),
            HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
        };

        visual = new QuickTileVisual(pillBorder, mainBtn, iconBlock, sep, moreBtn, subText);

        var col = new StackPanel { Margin = new Thickness(4, 0, 4, 10) };
        col.Children.Add(pillBorder);
        col.Children.Add(new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeights.Medium, Foreground = DockThemeHelper.Ink(_dark), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 5, 0, 1) });
        col.Children.Add(subText);
        return col;
    }

    private Border BuildSliderPill(string glyph, string name, out Slider slider, out TextBlock numText, Action<int> onValue, Action onDetail)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var ico = new TextBlock
        {
            Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 14,
            Foreground = DockThemeHelper.Muted(_dark), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 10, 0)
        };
        g.Children.Add(ico);

        var sl = new Slider { Minimum = 0, Maximum = 100, IsSnapToTickEnabled = true, TickFrequency = 1, VerticalAlignment = VerticalAlignment.Center };
        sl.SetResourceReference(FrameworkElement.StyleProperty, "AppleCapsuleSlider");
        Grid.SetColumn(sl, 1);
        g.Children.Add(sl);
        slider = sl;

        var nt = new TextBlock { Text = "—", FontSize = 11.5, Foreground = DockThemeHelper.Muted(_dark), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 2, 0) };
        System.Windows.Documents.Typography.SetNumeralAlignment(nt, FontNumeralAlignment.Tabular);
        Grid.SetColumn(nt, 2);
        g.Children.Add(nt);
        numText = nt;

        sl.ValueChanged += (_, _) =>
        {
            if (_binding) return;
            int v = (int)Math.Round(sl.Value);
            nt.Text = v.ToString();
            onValue(v);
        };

        var more = DockThemeHelper.MakeFlatButton(
            new TextBlock { Text = "›", FontSize = 16, Foreground = DockThemeHelper.Muted(_dark) },
            onDetail, _dark, 8, new Thickness(6, 2, 6, 2));
        more.ToolTip = name + "详情";
        Grid.SetColumn(more, 3);
        g.Children.Add(more);

        var card = DockThemeHelper.MakeSectionCard(g, _dark, 13, new Thickness(8, 6, 4, 6));
        card.Margin = new Thickness(0, 6, 0, 0);
        return card;
    }

    private void SyncSnapshots()
    {
        var o = _shell.Owner;
        if (o.ControlCenterInstance != null)
        {
            BindWifi(o.ControlCenterInstance.WifiState);
            BindBluetooth(o.ControlCenterInstance.BluetoothState);
        }
        if (o.AudioControllerService != null) BindAudio(o.AudioControllerService.Current);
        if (o.BrightnessControllerService != null) BindBrightness(o.BrightnessControllerService.Current);
        if (o.PowerControllerService != null) BindPower(o.PowerControllerService.Current);
        SetTileActive(_pinTile, o.IsPinned, o.IsPinned ? "开" : "关");
    }

    private void BindWifi(WirelessQuickState state)
    {
        SetTileActive(_wifiTile, state.IsOn == true, state.Summary, state.Tooltip, state.CanToggle);
    }

    private void BindBluetooth(WirelessQuickState state)
    {
        SetTileActive(_btTile, state.IsOn == true, state.Summary, state.Tooltip, state.CanToggle);
    }

    private void BindAudio(AudioSnapshot snap)
    {
        _binding = true;
        try
        {
            if (snap.Output != null && _volSlider != null && _volNum != null)
            {
                _volSlider.IsEnabled = snap.Output.Error == null;
                _volSlider.Value = snap.Output.Volume;
                _volNum.Text = snap.Output.Volume.ToString();
                SetTileActive(_muteTile, snap.Output.Muted, snap.Output.Muted ? "已静音" : "关");
            }
            if (snap.Microphone != null)
            {
                bool muted = snap.Microphone.Muted;
                SetTileActive(_micTile, muted, muted ? "已静音" : "开");
            }
        }
        finally { _binding = false; }
    }

    private void BindBrightness(BrightnessSnapshot snap)
    {
        _binding = true;
        try
        {
            var dev = snap.Devices.FirstOrDefault(d => d.Id == _shell.Owner.State.PreferredBrightnessDisplayId)
                ?? snap.Devices.FirstOrDefault(d => d.Primary)
                ?? snap.Devices.FirstOrDefault();
            if (_briSlider != null && _briNum != null)
            {
                _briSlider.IsEnabled = dev is { Percent: not null };
                if (dev?.Percent is int p)
                {
                    _briSlider.Value = p;
                    _briNum.Text = p.ToString();
                }
                else _briNum.Text = "—";
            }
        }
        finally { _binding = false; }
    }

    private void BindPower(PowerSnapshot snap)
    {
        if (_batteryText != null) _batteryText.Text = "⚡ " + PowerView.SupplyText(snap);
        string modeLabel = snap.UserMode.HasValue ? PowerView.ModeName(snap.UserMode.Value) : "平衡";
        SetTileActive(_powerTile, snap.UserMode == PowerModeChoice.Performance, modeLabel);
    }

    private void SetTileActive(QuickTileVisual? tile, bool active, string subLabel, string? tooltip = null, bool? canToggle = null)
    {
        if (tile == null) return;
        tile.Pill.Background = active ? DockThemeHelper.TileActive(_dark) : DockThemeHelper.TileBg(_dark);
        tile.Pill.BorderBrush = active ? Brushes.Transparent : DockThemeHelper.GlassBorder(_dark);
        tile.Icon.Foreground = active ? Brushes.White : DockThemeHelper.Ink(_dark);
        tile.MainButton.Foreground = active ? Brushes.White : DockThemeHelper.Ink(_dark);
        if (tile.Divider != null)
            tile.Divider.BorderBrush = active ? DockThemeHelper.FreezeBrush(Color.FromArgb(95, 255, 255, 255)) : DockThemeHelper.Hairline(_dark);
        if (tile.MoreButton != null)
            tile.MoreButton.Foreground = active ? Brushes.White : DockThemeHelper.Muted(_dark);
        if (canToggle.HasValue)
            tile.MainButton.IsEnabled = canToggle.Value;
        tile.SubText.Text = subLabel;
        tile.SubText.ToolTip = tooltip ?? subLabel;
        tile.MainButton.ToolTip = tooltip ?? subLabel;
    }

    private void ToggleOutputMute()
    {
        var outLvl = _shell.Owner.AudioControllerService?.Current.Output;
        if (outLvl?.Target != null)
            _shell.Owner.AudioControllerService!.SetLevel(outLvl.Target, mute: !(outLvl.Muted == true));
    }

    private void ToggleMicMute()
    {
        var micLvl = _shell.Owner.AudioControllerService?.Current.Microphone;
        if (micLvl?.Target != null)
            _shell.Owner.AudioControllerService!.SetLevel(micLvl.Target, mute: !(micLvl.Muted == true));
    }

    private void CyclePowerMode()
    {
        var pc = _shell.Owner.PowerControllerService;
        if (pc == null || !pc.Current.CanSetMode) return;
        var next = pc.Current.UserMode switch
        {
            PowerModeChoice.Efficiency => PowerModeChoice.Balanced,
            PowerModeChoice.Balanced => PowerModeChoice.Performance,
            _ => PowerModeChoice.Efficiency
        };
        pc.SetMode(next, pc.Current.Supply);
        _shell.ShowToast("电源模式：" + PowerView.ModeName(next));
    }

    private void TogglePinDock()
    {
        var o = _shell.Owner;
        o.SetDisplayMode(o.IsPinned ? o.State.UnpinnedMode : PanelDisplayMode.Pinned);
        SetTileActive(_pinTile, o.IsPinned, o.IsPinned ? "开" : "关");
        _shell.ShowToast(o.IsPinned ? "已开启固定置顶" : "已取消固定置顶");
    }

    private void OpenFullControlInDetail(string title, Action<ControlCenterView> navigate)
    {
        var cc = _shell.Owner.ControlCenterInstance;
        if (cc == null) { _shell.CloseActivePopover(); _shell.OpenStudio("control"); return; }

        if (_reparentedControl == null)
        {
            _shell.ClaimHostedView(this, cc, () => ExitDetail(closing: false));
            if (cc.Parent is ContentControl ccHost)
                ccHost.Content = null;
            else if (cc.Parent is Panel panel)
            {
                _reparentedOriginalParent = panel;
                panel.Children.Remove(cc);
            }
            _reparentedControl = cc;
            _detailContent.Content = cc;
        }
        navigate(cc);
        _detailTitle.Text = title;
        _inDetail = true;
        _homeView.Visibility = Visibility.Collapsed;
        _detailHost.Visibility = Visibility.Visible;
    }

    private void ExitDetail(bool closing = false)
    {
        if (!_inDetail && _reparentedControl == null) return;
        _inDetail = false;
        _detailHost.Visibility = Visibility.Collapsed;
        _homeView.Visibility = Visibility.Visible;
        if (_reparentedControl != null)
        {
            var ctrl = _reparentedControl;
            _reparentedControl = null;
            _shell.ReleaseHostedView(this, ctrl);
            _detailContent.Content = null;
            if (ctrl is ControlCenterView cc) cc.TryNavigateBack();
            if (_reparentedOriginalParent != null)
            {
                if (!_reparentedOriginalParent.Children.Contains(ctrl))
                    _reparentedOriginalParent.Children.Add(ctrl);
                _reparentedOriginalParent = null;
            }
            else
            {
                _shell.Owner.ControlSection.Content = ctrl;
            }
        }
        if (!closing && _subscribed)
        {
            var o = _shell.Owner;
            o.AudioControllerService?.SetActive(true);
            o.BrightnessControllerService?.SetActive(true);
            o.PowerControllerService?.SetActive(true);
            o.HardwareControllerService?.SetActive(true);
            o.ControlCenterInstance?.SetExternalWirelessActive(true);
        }
        SyncSnapshots();
    }
}
