#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace FileDockDemo.Features.ControlCenter;

internal sealed partial class HardwareView
{
    private HardwareIdentity? _renderedProfileIdentity;

    private void RenderProfile(HardwareIdentity id)
    {
        // Static hardware identity (chassis, board, BIOS, CPU, physical GPUs) does not change
        // across telemetry refreshes; skip rebuilding the profile tree when unchanged.
        if (ReferenceEquals(_renderedProfileIdentity, id) ||
            (_renderedProfileIdentity != null && _renderedProfileIdentity.Equals(id)))
            return;
        _renderedProfileIdentity = id;

        _profilePanel.Children.Clear();
        AddInfoRow(_profilePanel, "机型", id.DisplayTitle + (id.Model.Length > 0 && !id.DisplayTitle.Contains(id.Model, StringComparison.OrdinalIgnoreCase) ? $" ({id.Model})" : ""));
        AddInfoRow(_profilePanel, "形态", id.FormFactorLabel);
        string board = string.Join(" ", new[] { id.BoardManufacturer, id.BoardProduct }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (id.BiosVersion.Length > 0) board = board.Length > 0 ? $"{board} · BIOS {id.BiosVersion}" : $"BIOS {id.BiosVersion}";
        AddInfoRow(_profilePanel, "主板与 BIOS", board.Length > 0 ? board : "未读出");

        string cpu = id.CpuName.Length > 0 ? id.CpuName : "未读出";
        if (id.CpuCores is { } cores && id.CpuThreads is { } threads)
            cpu += $"（{cores} 核 {threads} 线程）";
        AddInfoRow(_profilePanel, "处理器", cpu);

        if (id.PhysicalGpus.Count == 0)
        {
            AddInfoRow(_profilePanel, "物理显卡", "未检测到独立/集成物理显卡");
        }
        else
        {
            foreach (var gpu in id.PhysicalGpus)
            {
                string detail = string.IsNullOrWhiteSpace(gpu.DriverVersion) ? gpu.Name : $"{gpu.Name}（驱动 {gpu.DriverVersion}）";
                AddInfoRow(_profilePanel, "物理显卡", detail);
            }
        }
        if (id.FilteredVirtualGpuCount > 0)
        {
            var note = Ui.Text($"已自动过滤 {id.FilteredVirtualGpuCount} 个虚拟显示适配器。", 11);
            note.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            note.Margin = new Thickness(0, 2, 0, 0);
            _profilePanel.Children.Add(note);
        }
    }

    private void RenderTelemetry(GpuPowerTelemetry? gpu)
    {
        _telemetryPanel.Children.Clear();
        if (gpu == null)
        {
            var note = Ui.Text("未检测到支持 NVML 功耗与频率只读监测的 NVIDIA 显卡。", 11.5);
            note.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            _telemetryPanel.Children.Add(note);
            return;
        }

        AddInfoRow(_telemetryPanel, "显卡", gpu.GpuName);
        if (gpu.PowerDrawWatts is { } draw)
            AddInfoRow(_telemetryPanel, "当前功耗", $"{draw.ToString("F2", CultureInfo.InvariantCulture)} W");
        if (gpu.EnforcedLimitWatts is { } enforced)
            AddInfoRow(_telemetryPanel, "当前生效上限", $"{enforced.ToString("F1", CultureInfo.InvariantCulture)} W");
        if (gpu.DefaultLimitWatts is { } def)
            AddInfoRow(_telemetryPanel, "默认功耗上限", $"{def.ToString("F0", CultureInfo.InvariantCulture)} W");
        if (gpu.MinLimitWatts is { } min && gpu.MaxLimitWatts is { } max)
            AddInfoRow(_telemetryPanel, "硬件功耗范围", $"{min.ToString("F0", CultureInfo.InvariantCulture)} – {max.ToString("F0", CultureInfo.InvariantCulture)} W");
        if (gpu.GraphicsClockMhz is { } gr)
            AddInfoRow(_telemetryPanel, "核心频率", gpu.MaxGraphicsClockMhz is { } maxGr ? $"{gr} MHz（最高 {maxGr} MHz）" : $"{gr} MHz");
        if (gpu.MemoryClockMhz is { } mem)
            AddInfoRow(_telemetryPanel, "显存频率", gpu.MaxMemoryClockMhz is { } maxMem ? $"{mem} MHz（最高 {maxMem} MHz）" : $"{mem} MHz");
        if (gpu.TemperatureCelsius is { } temp)
            AddInfoRow(_telemetryPanel, "GPU 温度", $"{temp} °C");
        if (gpu.FanPercent is { } fan)
            AddInfoRow(_telemetryPanel, "GPU 风扇", $"{fan}%");
        if (gpu.PerformanceState is { } ps)
            AddInfoRow(_telemetryPanel, "性能状态", $"P{ps}");
    }

    private void RenderCapabilities(IReadOnlyList<HardwareCapabilityItem> items)
    {
        _capabilityPanel.Children.Clear();
        if (items.Count == 0)
        {
            var empty = Ui.Text("暂无能力探测结果，请点击顶部刷新。", 11.5);
            empty.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            _capabilityPanel.Children.Add(empty);
            return;
        }

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var row = new StackPanel { Margin = new Thickness(0, i == 0 ? 0 : 6, 0, 0) };
            var head = new DockPanel();
            var badge = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            var badgeText = Ui.Text(HardwareCapabilityEvaluator.StateLabel(item.State), 10.5);
            badgeText.Margin = new Thickness(0);
            badgeText.FontWeight = FontWeights.SemiBold;
            badge.Child = badgeText;
            bool highlighted = item.State is HardwareCapabilityState.AvailableControllable or HardwareCapabilityState.RequiresElevatedService;
            badge.SetResourceReference(Border.BackgroundProperty, highlighted ? "Accent" : "SliderTrack");
            badgeText.SetResourceReference(TextBlock.ForegroundProperty, highlighted ? "OnAccent" : "Ink");
            DockPanel.SetDock(badge, Dock.Right);
            head.Children.Add(badge);

            var title = Ui.Text(item.Title, 12);
            title.FontWeight = FontWeights.SemiBold;
            title.Margin = new Thickness(0);
            title.VerticalAlignment = VerticalAlignment.Center;
            head.Children.Add(title);
            row.Children.Add(head);

            var summary = Ui.Text(item.Summary, 11.5);
            summary.Margin = new Thickness(0, 2, 0, 1);
            row.Children.Add(summary);

            var detail = Ui.Text(item.Detail, 11);
            detail.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            detail.Margin = new Thickness(0);
            row.Children.Add(detail);

            if (i > 0)
            {
                var divider = new Border { Height = 1, Margin = new Thickness(0, 6, 0, 0) };
                divider.SetResourceReference(Border.BackgroundProperty, "PaneOutline");
                _capabilityPanel.Children.Add(divider);
            }
            _capabilityPanel.Children.Add(row);
        }
    }

    private static void AddInfoRow(Panel parent, string label, string value)
    {
        var text = Ui.Text($"{label}：{value}", 11.5);
        text.Margin = new Thickness(0, 0, 0, 3);
        parent.Children.Add(text);
    }
}
