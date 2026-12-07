using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using FileDockDemo.Features.WindowPinning;

namespace FileDockDemo.Features.DockShell.Popovers;

// Redesigned 3x2 compact Tools tile grid with in-place drilldowns and pinned window chips.
internal sealed class ToolsPopoverView : IDockPopoverContent
{
    private readonly DockShellController _shell;
    private readonly StackPanel _root = new();
    private bool _dark;
    private string? _subPage; // null = home, "pin" = pinned windows, "shot" = screenshot options
    private bool _subscribed;

    public double PreferredWidth => 364;
    public UIElement View => _root;

    internal ToolsPopoverView(DockShellController shell)
    {
        _shell = shell;
        _dark = shell.Owner.IsDarkTheme;
    }

    public void ApplyTheme(bool dark)
    {
        _dark = dark;
        Render();
    }

    public bool TryNavigateBack()
    {
        if (_subPage == null) return false;
        _subPage = null;
        Render();
        return true;
    }

    public void OnShown()
    {
        if (!_subscribed && _shell.Owner.WindowPinningService != null)
        {
            _shell.Owner.WindowPinningService.Changed += OnPinnedChanged;
            _subscribed = true;
        }
        _shell.Owner.WindowPinningService?.Refresh();
        Render();
    }

    public void OnHidden()
    {
        if (_subscribed && _shell.Owner.WindowPinningService != null)
        {
            _shell.Owner.WindowPinningService.Changed -= OnPinnedChanged;
            _subscribed = false;
        }
    }

    public void Dispose() => OnHidden();

    private void OnPinnedChanged() => _root.Dispatcher.BeginInvoke(Render);

    private void Render()
    {
        _root.Children.Clear();
        if (_subPage == "pin") RenderPinDetails();
        else if (_subPage == "shot") RenderShotOptions();
        else RenderHome();
    }

    private void RenderHome()
    {
        // Clean header
        var header = new DockPanel { Margin = new Thickness(2, 0, 2, 12) };
        var keyBtn = DockThemeHelper.MakeFlatButton(
            new TextBlock { Text = "\uE765", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 14, Foreground = DockThemeHelper.Muted(_dark) },
            () => { _shell.CloseActivePopover(); _shell.OpenStudio("keys"); }, _dark, 8, new Thickness(6));
        keyBtn.ToolTip = "统一快捷键管理";
        DockPanel.SetDock(keyBtn, System.Windows.Controls.Dock.Right);
        header.Children.Add(keyBtn);
        header.Children.Add(new TextBlock { Text = "工具箱", FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = DockThemeHelper.Ink(_dark), VerticalAlignment = VerticalAlignment.Center });
        _root.Children.Add(header);

        string pinKey = _shell.GetShortcutLabel(ShortcutCatalog.Pin);
        string shotKey = _shell.GetShortcutLabel(ShortcutCatalog.Screenshot);

        var grid = new UniformGrid { Columns = 3, Margin = new Thickness(-4, 0, -4, 0) };
        grid.Children.Add(MakeToolTile("窗口置顶", "\uE718", DockThemeHelper.FreezeGradient("#A855F7", "#9333EA"), pinKey,
            () => { _shell.CloseActivePopover(); _shell.Owner.TriggerPickPinWindow(); },
            () => { _subPage = "pin"; Render(); }));

        grid.Children.Add(MakeToolTile("区域截图", "\uE722", DockThemeHelper.FreezeGradient("#0EA5E9", "#2563EB"), shotKey,
            () => { _shell.CloseActivePopover(); _shell.Owner.TriggerScreenshot(); },
            () => { _subPage = "shot"; Render(); }));

        grid.Children.Add(MakeToolTile("整理内存", "\uE950", DockThemeHelper.FreezeGradient("#10B981", "#059669"), "",
            () => { _ = _shell.Owner.OrganizeMemoryAsync(); _shell.ShowToast("正在温和整理后台内存…"); }, null));

        grid.Children.Add(MakeToolTile("快捷键", "\uE765", DockThemeHelper.FreezeGradient("#6366F1", "#4F46E5"), "",
            () => { _shell.CloseActivePopover(); _shell.OpenStudio("keys"); }, null));

        grid.Children.Add(MakeToolTile("软件键位", "\uE82D", DockThemeHelper.FreezeGradient("#F59E0B", "#D97706"), "",
            () => { _shell.CloseActivePopover(); _shell.Owner.OpenAppShortcutCatalogDialog(); }, null));

        grid.Children.Add(MakeToolTile("设置", "\uE713", DockThemeHelper.FreezeGradient("#64748B", "#475569"), "",
            () => { _shell.CloseActivePopover(); _shell.OpenStudio("look"); }, null));

        _root.Children.Add(grid);

        // Compact bottom strip: Pinned windows chips (1-click unpin!)
        var pinned = _shell.Owner.WindowPinningService?.Items ?? Array.Empty<PinTarget>();
        var footBorder = new Border
        {
            BorderBrush = DockThemeHelper.Hairline(_dark),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Margin = new Thickness(2, 12, 2, 0),
            Padding = new Thickness(0, 10, 0, 0)
        };
        var footDock = new DockPanel();
        var lbl = new TextBlock
        {
            Text = "已置顶",
            FontSize = 11.5,
            Foreground = DockThemeHelper.Muted(_dark),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };
        DockPanel.SetDock(lbl, System.Windows.Controls.Dock.Left);
        footDock.Children.Add(lbl);

        var chips = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        if (pinned.Count == 0)
        {
            chips.Children.Add(new TextBlock { Text = "无（点击上方「窗口置顶」或按快捷键）", FontSize = 11.5, Foreground = DockThemeHelper.Muted(_dark), Opacity = 0.75 });
        }
        else
        {
            foreach (var p in pinned.Take(4))
            {
                string shortTitle = p.Title.Length > 10 ? p.Title[..10] + "…" : p.Title;
                var chipRow = new StackPanel { Orientation = Orientation.Horizontal };
                chipRow.Children.Add(new TextBlock { Text = shortTitle, FontSize = 11.5, Foreground = DockThemeHelper.Ink(_dark), VerticalAlignment = VerticalAlignment.Center });
                var close = new Button
                {
                    Content = "×",
                    FontSize = 12,
                    Width = 18, Height = 18, Padding = new Thickness(0), Margin = new Thickness(4, 0, 0, 0),
                    Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                    Foreground = DockThemeHelper.Muted(_dark), Cursor = Cursors.Hand,
                    ToolTip = "取消置顶：" + p.Title
                };
                close.SetResourceReference(FrameworkElement.StyleProperty, "QuietButton");
                var handle = p.Handle;
                close.Click += (_, _) =>
                {
                    string msg = _shell.Owner.WindowPinningService?.Remove(handle) ?? "";
                    if (!string.IsNullOrEmpty(msg)) _shell.ShowToast(msg);
                    Render();
                };
                chipRow.Children.Add(close);
                chips.Children.Add(new Border
                {
                    Background = DockThemeHelper.TileBg(_dark),
                    BorderBrush = DockThemeHelper.GlassBorder(_dark),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(11),
                    Padding = new Thickness(8, 2, 4, 2),
                    Margin = new Thickness(0, 2, 6, 2),
                    Child = chipRow
                });
            }
        }
        footDock.Children.Add(chips);
        footBorder.Child = footDock;
        _root.Children.Add(footBorder);
    }

    private Border MakeToolTile(string title, string glyph, Brush iconBg, string shortcut, Action onRun, Action? onMore)
    {
        var grid = new Grid();
        var stack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 12, 4, 10)
        };
        stack.Children.Add(DockThemeHelper.MakeIconSquircle(glyph, iconBg, 38, 11, 17));
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12.5,
            FontWeight = FontWeights.Medium,
            Foreground = DockThemeHelper.Ink(_dark),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 7, 0, 3)
        });
        var keyRow = DockThemeHelper.MakeKeycaps(shortcut, _dark);
        keyRow.MinHeight = 18;
        stack.Children.Add(keyRow);
        grid.Children.Add(stack);

        Button? moreBtn = null;
        if (onMore != null)
        {
            moreBtn = new Button
            {
                Content = "···",
                Width = 24, Height = 22, FontSize = 11, Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 5, 5, 0),
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Foreground = DockThemeHelper.Muted(_dark), Cursor = Cursors.Hand,
                Opacity = 0.0,
                ToolTip = title + " 选项"
            };
            moreBtn.SetResourceReference(FrameworkElement.StyleProperty, "QuietButton");
            moreBtn.Click += (_, e) => { e.Handled = true; onMore(); };
            grid.Children.Add(moreBtn);
        }

        var tile = new Border
        {
            Margin = new Thickness(4),
            CornerRadius = new CornerRadius(16),
            Background = DockThemeHelper.TileBg(_dark),
            BorderBrush = DockThemeHelper.GlassBorder(_dark),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Child = grid
        };
        tile.MouseEnter += (_, _) =>
        {
            tile.Background = DockThemeHelper.TileHover(_dark);
            if (moreBtn != null) moreBtn.Opacity = 1.0;
        };
        tile.MouseLeave += (_, _) =>
        {
            tile.Background = DockThemeHelper.TileBg(_dark);
            if (moreBtn != null) moreBtn.Opacity = 0.0;
        };
        tile.MouseLeftButtonUp += (_, e) =>
        {
            if (e.Handled) return;
            onRun();
        };
        return tile;
    }

    private void RenderPinDetails()
    {
        AddBackHeader("窗口置顶");
        var pickBtn = MakePrimaryButton("\uE718  选择要置顶的窗口", () => { _shell.CloseActivePopover(); _shell.Owner.TriggerPickPinWindow(); });
        _root.Children.Add(pickBtn);

        var items = _shell.Owner.WindowPinningService?.Items ?? Array.Empty<PinTarget>();
        var listHeader = new DockPanel { Margin = new Thickness(2, 12, 2, 6) };
        if (items.Count > 0)
        {
            var clearAll = DockThemeHelper.MakeFlatButton(
                new TextBlock { Text = "取消全部", FontSize = 11.5, Foreground = DockThemeHelper.Accent(_dark) },
                () => { _shell.Owner.WindowPinningService?.RestoreAll(); Render(); }, _dark, 6, new Thickness(6, 2, 6, 2));
            DockPanel.SetDock(clearAll, System.Windows.Controls.Dock.Right);
            listHeader.Children.Add(clearAll);
        }
        listHeader.Children.Add(new TextBlock { Text = $"由文件坞置顶 · {items.Count}", FontSize = 11.5, Foreground = DockThemeHelper.Muted(_dark), VerticalAlignment = VerticalAlignment.Center });
        _root.Children.Add(listHeader);

        if (items.Count == 0)
        {
            _root.Children.Add(DockThemeHelper.MakeSectionCard(
                new TextBlock { Text = "当前没有由文件坞置顶的窗口", FontSize = 12, Foreground = DockThemeHelper.Muted(_dark), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 6) },
                _dark, 12));
        }
        else
        {
            var list = new StackPanel();
            foreach (var p in items)
            {
                var row = new DockPanel();
                var unpin = DockThemeHelper.MakeFlatButton(
                    new TextBlock { Text = "✕", FontSize = 11, Foreground = DockThemeHelper.Muted(_dark) },
                    () => { _shell.Owner.WindowPinningService?.Remove(p.Handle); Render(); }, _dark, 8, new Thickness(6, 4, 6, 4));
                unpin.ToolTip = "取消置顶";
                DockPanel.SetDock(unpin, System.Windows.Controls.Dock.Right);
                row.Children.Add(unpin);
                var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                textStack.Children.Add(new TextBlock { Text = p.Title, FontSize = 12.5, Foreground = DockThemeHelper.Ink(_dark), TextTrimming = TextTrimming.CharacterEllipsis });
                textStack.Children.Add(new TextBlock { Text = PinNative.ProcessName(p.Process), FontSize = 11, Foreground = DockThemeHelper.Muted(_dark) });
                row.Children.Add(textStack);
                var card = DockThemeHelper.MakeSectionCard(row, _dark, 12, new Thickness(10, 7, 6, 7));
                card.Margin = new Thickness(0, 0, 0, 5);
                list.Children.Add(card);
            }
            _root.Children.Add(list);
        }

        // Shortcut row
        var keyRow = new DockPanel();
        var editBtn = DockThemeHelper.MakeFlatButton(
            new TextBlock { Text = "修改", FontSize = 12, Foreground = DockThemeHelper.Accent(_dark) },
            () => { _shell.CloseActivePopover(); _shell.OpenStudio("keys"); }, _dark, 6, new Thickness(6, 2, 6, 2));
        DockPanel.SetDock(editBtn, System.Windows.Controls.Dock.Right);
        keyRow.Children.Add(editBtn);
        var caps = DockThemeHelper.MakeKeycaps(_shell.GetShortcutLabel(ShortcutCatalog.Pin), _dark);
        caps.Margin = new Thickness(0, 0, 6, 0);
        DockPanel.SetDock(caps, System.Windows.Controls.Dock.Right);
        keyRow.Children.Add(caps);
        keyRow.Children.Add(new TextBlock { Text = "切换快捷键", FontSize = 12.5, Foreground = DockThemeHelper.Ink(_dark), VerticalAlignment = VerticalAlignment.Center });
        var keyCard = DockThemeHelper.MakeSectionCard(keyRow, _dark, 12, new Thickness(10, 8, 6, 8));
        keyCard.Margin = new Thickness(0, 10, 0, 0);
        _root.Children.Add(keyCard);
    }

    private void RenderShotOptions()
    {
        AddBackHeader("区域截图");
        var stack = new StackPanel();
        var includeCheck = new CheckBox
        {
            Content = "截图时包含文件坞窗口",
            IsChecked = _shell.Owner.State.IncludeDockInScreenshot,
            Foreground = DockThemeHelper.Ink(_dark),
            FontSize = 12.5,
            Margin = new Thickness(2, 4, 2, 8)
        };
        includeCheck.Click += (_, _) =>
        {
            _shell.Owner.State.IncludeDockInScreenshot = includeCheck.IsChecked == true;
            _shell.Owner.Persist();
        };
        stack.Children.Add(includeCheck);

        var keyRow = new DockPanel { Margin = new Thickness(2, 4, 0, 0) };
        var edit = DockThemeHelper.MakeFlatButton(
            new TextBlock { Text = "设置", FontSize = 12, Foreground = DockThemeHelper.Accent(_dark) },
            () => { _shell.CloseActivePopover(); _shell.OpenStudio("keys"); }, _dark, 6, new Thickness(6, 2, 6, 2));
        DockPanel.SetDock(edit, System.Windows.Controls.Dock.Right);
        keyRow.Children.Add(edit);
        string shotKey = _shell.GetShortcutLabel(ShortcutCatalog.Screenshot);
        keyRow.Children.Add(new TextBlock { Text = $"快捷键：{shotKey}", FontSize = 12, Foreground = DockThemeHelper.Muted(_dark), VerticalAlignment = VerticalAlignment.Center });
        stack.Children.Add(keyRow);

        _root.Children.Add(DockThemeHelper.MakeSectionCard(stack, _dark, 14, new Thickness(12, 10, 10, 10)));
        var startBtn = MakePrimaryButton("\uE722  开始区域截图", () => { _shell.CloseActivePopover(); _shell.Owner.TriggerScreenshot(); });
        startBtn.Margin = new Thickness(0, 10, 0, 0);
        _root.Children.Add(startBtn);
    }

    private void AddBackHeader(string title)
    {
        var back = DockThemeHelper.MakeFlatButton(
            new TextBlock { Text = $"‹  {title}", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = DockThemeHelper.Ink(_dark) },
            () => { _subPage = null; Render(); }, _dark, 8, new Thickness(4, 3, 10, 3));
        back.HorizontalAlignment = HorizontalAlignment.Left;
        back.Margin = new Thickness(0, 0, 0, 10);
        _root.Children.Add(back);
    }

    private Button MakePrimaryButton(string text, Action onClick)
    {
        var b = new Button
        {
            Content = text,
            Height = 36,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            Background = DockThemeHelper.TileActive(_dark),
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand
        };
        b.Click += (_, _) => onClick();
        return b;
    }
}
