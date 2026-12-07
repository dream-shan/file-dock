using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace FileDockDemo.Features.DockShell.Popovers;

// Clean monthly calendar popover with today highlight and upcoming countdown dots.
internal sealed class CalendarPopoverView : IDockPopoverContent
{
    private readonly DockShellController _shell;
    private readonly StackPanel _root = new();
    private DateTime _displayMonth = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    private bool _dark;

    public double PreferredWidth => 304;
    public UIElement View => _root;

    internal CalendarPopoverView(DockShellController shell)
    {
        _shell = shell;
        _dark = shell.Owner.IsDarkTheme;
    }

    public void ApplyTheme(bool dark) { _dark = dark; Render(); }
    public bool TryNavigateBack() => false;
    public void OnShown() => Render();
    public void OnHidden() { }
    public void Dispose() { }

    private void Render()
    {
        _root.Children.Clear();
        DateTime today = DateTime.Today;

        var header = new DockPanel { Margin = new Thickness(2, 0, 2, 10) };
        var nav = new StackPanel { Orientation = Orientation.Horizontal };
        nav.Children.Add(DockThemeHelper.MakeFlatButton(new TextBlock { Text = "‹", FontSize = 15, Foreground = DockThemeHelper.Muted(_dark) },
            () => { _displayMonth = _displayMonth.AddMonths(-1); Render(); }, _dark, 7, new Thickness(7, 1, 7, 1)));
        nav.Children.Add(DockThemeHelper.MakeFlatButton(new TextBlock { Text = "今", FontSize = 11.5, Foreground = DockThemeHelper.Accent(_dark) },
            () => { _displayMonth = new DateTime(today.Year, today.Month, 1); Render(); }, _dark, 7, new Thickness(6, 2, 6, 2)));
        nav.Children.Add(DockThemeHelper.MakeFlatButton(new TextBlock { Text = "›", FontSize = 15, Foreground = DockThemeHelper.Muted(_dark) },
            () => { _displayMonth = _displayMonth.AddMonths(1); Render(); }, _dark, 7, new Thickness(7, 1, 7, 1)));
        DockPanel.SetDock(nav, System.Windows.Controls.Dock.Right);
        header.Children.Add(nav);
        header.Children.Add(new TextBlock
        {
            Text = $"{_displayMonth.Year}年{_displayMonth.Month}月",
            FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = DockThemeHelper.Ink(_dark),
            VerticalAlignment = VerticalAlignment.Center
        });
        _root.Children.Add(header);

        var markedDays = _shell.Owner.State.Countdowns
            .Select(c => c.Next(today))
            .Where(d => d.Year == _displayMonth.Year && d.Month == _displayMonth.Month)
            .Select(d => d.Day)
            .ToHashSet();

        var cal = new UniformGrid { Columns = 7 };
        foreach (var wd in new[] { "一", "二", "三", "四", "五", "六", "日" })
        {
            cal.Children.Add(new TextBlock
            {
                Text = wd, FontSize = 11.5, FontWeight = FontWeights.Medium,
                Foreground = DockThemeHelper.Muted(_dark),
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 6)
            });
        }

        int offset = ((int)_displayMonth.DayOfWeek + 6) % 7;
        for (int i = 0; i < offset; i++) cal.Children.Add(new Border());

        int daysInMonth = DateTime.DaysInMonth(_displayMonth.Year, _displayMonth.Month);
        for (int d = 1; d <= daysInMonth; d++)
        {
            bool isToday = _displayMonth.Year == today.Year && _displayMonth.Month == today.Month && d == today.Day;
            bool hasMark = markedDays.Contains(d);
            var cellGrid = new Grid { Height = 32 };
            cellGrid.Children.Add(new TextBlock
            {
                Text = d.ToString(),
                FontSize = 12,
                FontWeight = isToday ? FontWeights.Bold : FontWeights.Normal,
                Foreground = isToday ? Brushes.White : DockThemeHelper.Ink(_dark),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
            if (hasMark)
            {
                cellGrid.Children.Add(new Ellipse
                {
                    Width = 4, Height = 4,
                    Fill = DockThemeHelper.FreezeBrush("#F97316"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, 0, 3)
                });
            }
            cal.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(9),
                Background = isToday ? DockThemeHelper.TileActive(_dark) : Brushes.Transparent,
                Margin = new Thickness(1.5),
                Child = cellGrid
            });
        }
        _root.Children.Add(cal);

        var upcoming = _shell.Owner.State.Countdowns
            .Select(c => (c.Title, Days: c.Days(today)))
            .Where(x => x.Days >= 0)
            .OrderBy(x => x.Days)
            .Take(2)
            .ToList();
        string foot = upcoming.Count > 0
            ? "● " + string.Join(" · ", upcoming.Select(x => $"{x.Title} {(x.Days == 0 ? "今天" : x.Days + "天")}"))
            : $"{today:yyyy-MM-dd} · 周{"日一二三四五六"[(int)today.DayOfWeek]}";
        _root.Children.Add(new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = DockThemeHelper.Hairline(_dark),
            Margin = new Thickness(2, 10, 2, 0),
            Padding = new Thickness(0, 8, 0, 0),
            Child = new TextBlock { Text = foot, FontSize = 11, Foreground = DockThemeHelper.Muted(_dark), TextTrimming = TextTrimming.CharacterEllipsis }
        });
    }
}

// Real Windows Shell Recycle Bin popover (queries asynchronously so click-to-open is instantaneous).
internal sealed class RecycleBinPopoverView : IDockPopoverContent
{
    private readonly DockShellController _shell;
    private readonly StackPanel _root = new();
    private RecycleBinInfo _info;
    private bool _loaded;
    private bool _dark;

    public double PreferredWidth => 300;
    public UIElement View => _root;

    internal RecycleBinPopoverView(DockShellController shell)
    {
        _shell = shell;
        _dark = shell.Owner.IsDarkTheme;
    }

    public void ApplyTheme(bool dark) { _dark = dark; Render(); }
    public bool TryNavigateBack() => false;
    public void OnShown()
    {
        Render();
        if (!App.IsSelfTest) RefreshAsync();
    }
    public void OnHidden() { }
    public void Dispose() { }

    private void RefreshAsync()
    {
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            var info = RecycleBinService.Query();
            _root.Dispatcher.BeginInvoke(() => { _info = info; _loaded = true; Render(); });
        });
    }

    private void Render()
    {
        _root.Children.Clear();
        var info = _info;

        var header = new DockPanel { Margin = new Thickness(2, 0, 2, 10) };
        var summary = new TextBlock { Text = _loaded ? info.FormatSummary() : "正在读取…", FontSize = 11.5, Foreground = DockThemeHelper.Muted(_dark), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(summary, System.Windows.Controls.Dock.Right);
        header.Children.Add(summary);
        header.Children.Add(new TextBlock { Text = "回收站", FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = DockThemeHelper.Ink(_dark) });
        _root.Children.Add(header);

        var tipRow = new DockPanel();
        var ico = new TextBlock { Text = "\uE74D", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 18, Foreground = DockThemeHelper.Muted(_dark), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        DockPanel.SetDock(ico, System.Windows.Controls.Dock.Left);
        tipRow.Children.Add(ico);
        tipRow.Children.Add(new TextBlock
        {
            Text = "将桌面或文件夹中的文件直接拖到 Dock 回收站图标即可删除。",
            FontSize = 12, Foreground = DockThemeHelper.Muted(_dark), TextWrapping = TextWrapping.Wrap
        });
        _root.Children.Add(DockThemeHelper.MakeSectionCard(tipRow, _dark, 13, new Thickness(12, 10, 12, 10)));

        var btnGrid = new UniformGrid { Columns = 2, Margin = new Thickness(-4, 10, -4, 0) };
        var openBtn = new Button
        {
            Content = "打开回收站", Height = 34, Margin = new Thickness(4, 0, 4, 0),
            Background = DockThemeHelper.TileHover(_dark), Foreground = DockThemeHelper.Ink(_dark),
            BorderThickness = new Thickness(0), FontSize = 12.5, FontWeight = FontWeights.Medium, Cursor = System.Windows.Input.Cursors.Hand
        };
        openBtn.Click += (_, _) => { RecycleBinService.OpenRecycleBin(); _shell.CloseActivePopover(); };

        var emptyBtn = new Button
        {
            Content = "清空回收站", Height = 34, Margin = new Thickness(4, 0, 4, 0),
            Background = info.IsEmpty ? DockThemeHelper.TileBg(_dark) : DockThemeHelper.FreezeBrush("#EF4444"),
            Foreground = info.IsEmpty ? DockThemeHelper.Muted(_dark) : Brushes.White,
            IsEnabled = !info.IsEmpty,
            BorderThickness = new Thickness(0), FontSize = 12.5, FontWeight = FontWeights.SemiBold, Cursor = System.Windows.Input.Cursors.Hand
        };
        emptyBtn.Click += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(_shell.Owner).Handle;
            RecycleBinService.EmptyRecycleBin(hwnd);
            _shell.QueueDockRefresh();
            RefreshAsync();
        };

        btnGrid.Children.Add(openBtn);
        btnGrid.Children.Add(emptyBtn);
        _root.Children.Add(btnGrid);
    }
}
