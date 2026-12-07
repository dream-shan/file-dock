using FileDockDemo.Features.DockShell;
using FileDockDemo.Features.Planner;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FileDockDemo;

public sealed class PinnedEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Path { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public int Order { get; set; }
    internal PinnedEntry Copy() => (PinnedEntry)MemberwiseClone();
}

public sealed class AppState
{
    public List<ApplicationEntry> Applications {get;set;}=[];
    public List<string> HiddenApplicationIds {get;set;}=[];
    public List<string> PromotedApplicationIds {get;set;}=[];
    public List<string> DemotedApplicationIds {get;set;}=[];
    public List<string> CommonApplicationOrder {get;set;}=[];
    public Dictionary<string,ShortcutBinding>? Shortcuts {get;set;}
    public List<AppShortcutGroup> AppShortcutGroups { get; set; } = [];
    public bool WindowPinHotkeyEnabled {get;set;}=true;
    public bool IncludeDockInScreenshot {get;set;}
    public uint WindowPinModifiers {get;set;}=3;
    public int WindowPinKey {get;set;}=0x54;
    public List<CountdownItem> Countdowns {get;set;}=[];
    public List<PlanItem> Plans { get; set; } = [];
    public int EmptyAreaTransparency {get;set;}=60;
    public int PanelGeometryVersion {get;set;}
    public int PlannerLevel { get; set; } = 3;
    public List<PinnedEntry> Pins { get; set; } = [];
    public string DockSide { get; set; } = "Right";
    public double DockTop { get; set; } = -1;
    public double PanelWidth {get;set;}=380;
    public double PanelHeight {get;set;}=500;
    public bool? PanelDocked {get;set;}
    public double? PanelLeft { get; set; }
    public double? PanelTop { get; set; }
    public string? PanelScreen { get; set; }
    public bool KeepOpen { get; set; }
    public bool AlwaysOnTop { get; set; }
    public bool AutoDesktop { get; set; } = true;
    public PanelDisplayMode? DisplayMode { get; set; }
    public PanelDisplayMode UnpinnedMode { get; set; } = PanelDisplayMode.Automatic;
    public string SelectedPage { get; set; } = "Performance";
    public string? PreferredBrightnessDisplayId {get;set;}
    public List<Features.ControlCenter.HardwarePerformancePreset> HardwarePresets { get; set; } = [];
    public string ThemeMode { get; set; } = "System";
    public DockSettings Dock { get; set; } = new();
    internal AppState Copy()
    {
        var copy = (AppState)MemberwiseClone();
        copy.Dock = (Dock ?? new DockSettings()).Copy();
        copy.Applications=Applications.Select(a=>a.Copy()).ToList();
        copy.HiddenApplicationIds=HiddenApplicationIds.ToList();
        copy.PromotedApplicationIds=PromotedApplicationIds.ToList();
        copy.DemotedApplicationIds=DemotedApplicationIds.ToList();
        copy.CommonApplicationOrder=CommonApplicationOrder.ToList();
        copy.Shortcuts=Shortcuts?.ToDictionary(p=>p.Key,p=>p.Value.Copy());
        copy.AppShortcutGroups = AppShortcutGroups.Select(group => group.Copy()).ToList();
        copy.Pins = Pins.Select(p => p.Copy()).ToList();
        copy.Plans = Plans.Select(p => p.Copy()).ToList();
        copy.Countdowns = Countdowns.Select(p => p.Copy()).ToList();
        copy.HardwarePresets = HardwarePresets.Select(p => p.Copy()).ToList();
        return copy;
    }
}
