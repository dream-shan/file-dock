using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FileDockDemo.Features.Planner;

namespace FileDockDemo.Features.DockShell.Popovers;

// Compact Today's Planner popover: countdown cards + progress bar + checklist + single-line Enter quick-add.
internal sealed class PlannerPopoverView : IDockPopoverContent
{
    private readonly DockShellController _shell;
    private readonly StackPanel _root = new();
    private bool _dark;

    public double PreferredWidth => 340;
    public UIElement View => _root;

    internal PlannerPopoverView(DockShellController shell)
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
        DateTime today = PlanRules.Today;

        // Header
        var header = new DockPanel { Margin = new Thickness(2, 0, 2, 10) };
        var dateTxt = new TextBlock
        {
            Text = $"{today.Month}月{today.Day}日 周{"日一二三四五六"[(int)today.DayOfWeek]}",
            FontSize = 11.5, Foreground = DockThemeHelper.Muted(_dark), VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(dateTxt, System.Windows.Controls.Dock.Right);
        header.Children.Add(dateTxt);
        header.Children.Add(new TextBlock { Text = "今日安排", FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = DockThemeHelper.Ink(_dark) });
        _root.Children.Add(header);

        // Countdown horizontal cards (up to 3 nearest)
        var upcoming = _shell.Owner.State.Countdowns
            .Select(c => (Item: c, Days: c.Days(today)))
            .Where(x => x.Days >= 0)
            .OrderBy(x => x.Days)
            .Take(3)
            .ToList();

        if (upcoming.Count > 0)
        {
            var cdGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            for (int i = 0; i < upcoming.Count; i++)
                cdGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            for (int i = 0; i < upcoming.Count; i++)
            {
                var (c, days) = upcoming[i];
                var sp = new StackPanel();
                var numRow = new StackPanel { Orientation = Orientation.Horizontal };
                numRow.Children.Add(new TextBlock
                {
                    Text = days == 0 ? "今天" : days.ToString(),
                    FontSize = days == 0 ? 16 : 20,
                    FontWeight = FontWeights.Bold,
                    Foreground = i == 0 ? DockThemeHelper.FreezeBrush("#F97316") : DockThemeHelper.Ink(_dark)
                });
                if (days > 0)
                    numRow.Children.Add(new TextBlock { Text = " 天", FontSize = 11, Foreground = DockThemeHelper.Muted(_dark), VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 3) });
                sp.Children.Add(numRow);
                sp.Children.Add(new TextBlock { Text = c.Title, FontSize = 11.5, Foreground = DockThemeHelper.Ink(_dark), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) });

                var card = DockThemeHelper.MakeSectionCard(sp, _dark, 13, new Thickness(10, 7, 10, 7));
                card.Margin = new Thickness(i == 0 ? 0 : 4, 0, i == upcoming.Count - 1 ? 0 : 4, 0);
                Grid.SetColumn(card, i);
                cdGrid.Children.Add(card);
            }
            _root.Children.Add(cdGrid);
        }

        // Today's checklist
        var todayPlans = _shell.Owner.State.Plans
            .Where(p => PlanRules.Appears(p, today))
            .OrderBy(p => PlanRules.DoneToday(p, today))
            .ThenBy(p => p.CreatedAt)
            .ToList();

        int doneCount = todayPlans.Count(p => PlanRules.DoneToday(p, today));
        var progRow = new DockPanel { Margin = new Thickness(2, 2, 2, 6) };
        var countTxt = new TextBlock { Text = $"{doneCount} / {todayPlans.Count}", FontSize = 11.5, Foreground = DockThemeHelper.Muted(_dark) };
        DockPanel.SetDock(countTxt, System.Windows.Controls.Dock.Right);
        progRow.Children.Add(countTxt);
        progRow.Children.Add(new TextBlock { Text = "今日清单", FontSize = 12, FontWeight = FontWeights.Medium, Foreground = DockThemeHelper.Ink(_dark) });
        _root.Children.Add(progRow);

        var track = new Border
        {
            Height = 4, CornerRadius = new CornerRadius(2), Margin = new Thickness(2, 0, 2, 8),
            Background = DockThemeHelper.TileHover(_dark), ClipToBounds = true
        };
        double ratio = todayPlans.Count > 0 ? (double)doneCount / todayPlans.Count : 0;
        track.Child = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            Width = Math.Round((PreferredWidth - 36) * ratio),
            Background = DockThemeHelper.FreezeGradient("#22C55E", "#10B981", 0),
            CornerRadius = new CornerRadius(2)
        };
        _root.Children.Add(track);

        var listStack = new StackPanel();
        if (todayPlans.Count == 0)
        {
            listStack.Children.Add(new TextBlock
            {
                Text = "今天暂无待办，在下方直接输入回车添加",
                FontSize = 12, Foreground = DockThemeHelper.Muted(_dark),
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 12)
            });
        }
        else
        {
            foreach (var plan in todayPlans.Take(10))
                listStack.Children.Add(BuildTodoRow(plan, today));
        }

        _root.Children.Add(new ScrollViewer
        {
            Content = listStack,
            MaxHeight = 230,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        });

        // Quick-add input row
        var addBox = new TextBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = DockThemeHelper.Ink(_dark),
            CaretBrush = DockThemeHelper.Ink(_dark),
            FontSize = 12.5,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        var placeholder = new TextBlock
        {
            Text = "＋ 添加今日待办，回车保存",
            FontSize = 12.5,
            Foreground = DockThemeHelper.Muted(_dark),
            IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center
        };
        addBox.TextChanged += (_, _) => placeholder.Visibility = string.IsNullOrEmpty(addBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        addBox.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            string title = addBox.Text.Trim();
            if (title.Length == 0) return;
            e.Handled = true;
            addBox.Text = "";
            await _shell.AddQuickTodayPlanAsync(title);
            Render();
        };

        var inputGrid = new Grid();
        inputGrid.Children.Add(addBox);
        inputGrid.Children.Add(placeholder);
        var addBorder = new Border
        {
            Margin = new Thickness(0, 8, 0, 0),
            Padding = new Thickness(10, 7, 10, 7),
            CornerRadius = new CornerRadius(11),
            BorderThickness = new Thickness(1),
            BorderBrush = DockThemeHelper.GlassBorder(_dark),
            Background = DockThemeHelper.TileBg(_dark),
            Child = inputGrid
        };
        _root.Children.Add(addBorder);

        // Footer
        var foot = new DockPanel { Margin = new Thickness(2, 10, 2, 0) };
        var allBtn = DockThemeHelper.MakeFlatButton(
            new TextBlock { Text = "全部计划 ›", FontSize = 12, FontWeight = FontWeights.Medium, Foreground = DockThemeHelper.Accent(_dark) },
            () => { _shell.CloseActivePopover(); _shell.OpenStudio("plan"); }, _dark, 6, new Thickness(6, 2, 6, 2));
        DockPanel.SetDock(allBtn, System.Windows.Controls.Dock.Right);
        foot.Children.Add(allBtn);
        foot.Children.Add(new TextBlock { Text = "循环规律与七天预览在工作台管理", FontSize = 11, Foreground = DockThemeHelper.Muted(_dark), VerticalAlignment = VerticalAlignment.Center });
        _root.Children.Add(foot);
    }

    private Border BuildTodoRow(PlanItem plan, DateTime today)
    {
        bool done = PlanRules.DoneToday(plan, today);
        var dp = new DockPanel();
        var box = new Border
        {
            Width = 18, Height = 18, CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1.5),
            BorderBrush = done ? DockThemeHelper.FreezeBrush("#22C55E") : DockThemeHelper.Muted(_dark),
            Background = done ? DockThemeHelper.FreezeBrush("#22C55E") : Brushes.Transparent,
            Margin = new Thickness(0, 0, 9, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = done ? new TextBlock { Text = "✓", Foreground = Brushes.White, FontSize = 11, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } : null
        };
        DockPanel.SetDock(box, System.Windows.Controls.Dock.Left);
        dp.Children.Add(box);

        if (plan.Kind == "repeat")
        {
            string tag = plan.RepeatRule switch { "daily" => "每天", "weekdays" => "每周", "cycle" => "循环", _ => "重复" };
            var pill = new Border
            {
                Background = DockThemeHelper.TileBg(_dark),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = tag, FontSize = 10.5, Foreground = DockThemeHelper.Muted(_dark) }
            };
            DockPanel.SetDock(pill, System.Windows.Controls.Dock.Right);
            dp.Children.Add(pill);
        }

        var title = new TextBlock
        {
            Text = plan.Title,
            FontSize = 12.5,
            Foreground = done ? DockThemeHelper.Muted(_dark) : DockThemeHelper.Ink(_dark),
            TextDecorations = done ? TextDecorations.Strikethrough : null,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        dp.Children.Add(title);

        var row = new Border
        {
            Padding = new Thickness(7, 6, 7, 6),
            CornerRadius = new CornerRadius(9),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Child = dp
        };
        row.MouseEnter += (_, _) => row.Background = DockThemeHelper.TileBg(_dark);
        row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
        row.MouseLeftButtonUp += async (_, _) =>
        {
            await _shell.ToggleTodayPlanDoneAsync(plan.Id);
            Render();
        };
        return row;
    }
}
