using System;
using System.Collections.Generic;
using System.Linq;

namespace FileDockDemo.Features.DockShell;

public enum DockEdge
{
    Bottom,
    Top,
    Left,
    Right
}

public enum CollapsedEntryStyle
{
    MiniCapsule,
    EdgeHandle,
    ZeroPixel
}

public sealed class DockAppGroup
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "应用分组";
    public List<string> ApplicationIds { get; set; } = [];

    internal DockAppGroup Copy() => new()
    {
        Id = Id,
        Name = Name,
        ApplicationIds = ApplicationIds?.ToList() ?? []
    };

    internal void Normalize()
    {
        if (string.IsNullOrWhiteSpace(Id))
            Id = Guid.NewGuid().ToString("N")[..8];
        Name = string.IsNullOrWhiteSpace(Name) ? "应用分组" : Name.Trim();
        if (Name.Length > 24) Name = Name[..24];
        ApplicationIds ??= [];
        ApplicationIds = ApplicationIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

public sealed class DockSettings
{
    public static readonly string[] DefaultZoneOrder = ["pin", "apps", "files", "docklets", "system"];

    public bool Enabled { get; set; } = true;
    public string Edge { get; set; } = "Bottom";
    public int IconSize { get; set; } = 46;
    public bool MagnificationEnabled { get; set; } = true;
    public double MagnificationScale { get; set; } = 1.65;
    public bool MagnificationWavePush { get; set; }
    public bool BounceOnLaunch { get; set; } = true;
    public string CollapsedStyle { get; set; } = "MiniCapsule";
    public double? CapsuleLeft { get; set; }
    public double? CapsuleTop { get; set; }
    public double? CapsuleRelX { get; set; }
    public double? CapsuleRelY { get; set; }
    public string? CapsuleMonitorDevice { get; set; }
    public bool CapsuleHoverReveal { get; set; }
    public bool CapsuleLocked { get; set; }
    public bool CapsuleEdgeTuck { get; set; } = true;
    public string CapsuleOrientation { get; set; } = "Auto";
    public bool ExpandDockNearCapsule { get; set; } = true;
    public bool ShowRunningApps { get; set; } = true;
    public bool ShowAppLauncherDocklet { get; set; } = true;
    public bool MergeFolderStacks { get; set; } = true;
    public bool ShowClockDocklet { get; set; } = true;
    public bool ShowPlannerDocklet { get; set; } = true;
    public bool ShowPerformanceDocklet { get; set; } = true;
    public bool ShowControlDocklet { get; set; } = true;
    public bool ShowToolsDocklet { get; set; } = true;
    public bool ShowStudioButton { get; set; } = true;
    public bool ShowRecycleBinDocklet { get; set; } = true;
    public bool EdgeRevealInFullscreen { get; set; }
    public string? MonitorDevice { get; set; }
    public List<string> HiddenStackPinIds { get; set; } = [];
    public List<DockAppGroup> AppGroups { get; set; } = [];
    public List<string> ZoneOrder { get; set; } = [.. DefaultZoneOrder];
    public Dictionary<string, List<string>> ZoneItemOrders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    internal static string GetZoneDisplayName(string zoneId) => zoneId switch
    {
        "pin" => "置顶开关",
        "apps" => "应用与分组",
        "files" => "文件夹",
        "docklets" => "小组件",
        "system" => "系统工具",
        _ => zoneId
    };

    internal bool SwapZones(string firstZoneId, string secondZoneId)
    {
        Normalize();
        int i = ZoneOrder.FindIndex(z => string.Equals(z, firstZoneId, StringComparison.OrdinalIgnoreCase));
        int j = ZoneOrder.FindIndex(z => string.Equals(z, secondZoneId, StringComparison.OrdinalIgnoreCase));
        if (i < 0 || j < 0 || i == j) return false;
        (ZoneOrder[i], ZoneOrder[j]) = (ZoneOrder[j], ZoneOrder[i]);
        return true;
    }

    internal bool MoveZoneBy(string zoneId, int delta)
    {
        Normalize();
        int i = ZoneOrder.FindIndex(z => string.Equals(z, zoneId, StringComparison.OrdinalIgnoreCase));
        int target = i + delta;
        if (i < 0 || target < 0 || target >= ZoneOrder.Count || target == i) return false;
        (ZoneOrder[i], ZoneOrder[target]) = (ZoneOrder[target], ZoneOrder[i]);
        return true;
    }

    internal bool IsDefaultZoneOrder()
    {
        Normalize();
        return ZoneOrder.SequenceEqual(DefaultZoneOrder, StringComparer.OrdinalIgnoreCase);
    }

    internal bool HasCustomZoneItemOrder(string zoneId) =>
        ZoneItemOrders != null && ZoneItemOrders.TryGetValue(zoneId, out var list) && list.Count > 0;

    internal void ResetZoneItemOrder(string zoneId)
    {
        ZoneItemOrders?.Remove(zoneId);
    }

    internal List<T> ApplyZoneItemOrder<T>(string zoneId, List<T> items, Func<T, string> getId)
    {
        if (items.Count <= 1 || ZoneItemOrders == null || !ZoneItemOrders.TryGetValue(zoneId, out var order) || order.Count == 0)
            return items;

        var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < order.Count; i++)
            rank.TryAdd(order[i], i);

        return items
            .Select((item, idx) => (item, orderRank: rank.TryGetValue(getId(item), out int r) ? r : int.MaxValue, idx))
            .OrderBy(x => x.orderRank)
            .ThenBy(x => x.idx)
            .Select(x => x.item)
            .ToList();
    }

    internal bool SwapZoneItems(string zoneId, IReadOnlyList<string> currentVisibleIds, string firstItemId, string secondItemId)
    {
        if (string.IsNullOrWhiteSpace(zoneId) ||
            string.IsNullOrWhiteSpace(firstItemId) ||
            string.IsNullOrWhiteSpace(secondItemId) ||
            string.Equals(firstItemId, secondItemId, StringComparison.OrdinalIgnoreCase))
            return false;

        Normalize();
        string key = zoneId.Trim().ToLowerInvariant();
        if (!DefaultZoneOrder.Contains(key, StringComparer.OrdinalIgnoreCase))
            return false;

        bool hasFirst = currentVisibleIds.Any(id => string.Equals(id, firstItemId, StringComparison.OrdinalIgnoreCase));
        bool hasSecond = currentVisibleIds.Any(id => string.Equals(id, secondItemId, StringComparison.OrdinalIgnoreCase));
        if (!hasFirst || !hasSecond) return false;

        // Preserve any currently hidden/closed item IDs while ensuring all current visible IDs are present
        var merged = ZoneItemOrders.TryGetValue(key, out var existing)
            ? existing.ToList()
            : new List<string>(currentVisibleIds.Count);
        var seen = new HashSet<string>(merged, StringComparer.OrdinalIgnoreCase);
        foreach (var id in currentVisibleIds)
        {
            if (!string.IsNullOrWhiteSpace(id) && seen.Add(id))
                merged.Add(id);
        }

        int i = merged.FindIndex(id => string.Equals(id, firstItemId, StringComparison.OrdinalIgnoreCase));
        int j = merged.FindIndex(id => string.Equals(id, secondItemId, StringComparison.OrdinalIgnoreCase));
        if (i < 0 || j < 0 || i == j) return false;

        (merged[i], merged[j]) = (merged[j], merged[i]);

        // Keep transient running-app history bounded while never trimming currently visible icons
        if (merged.Count > 120)
        {
            var visibleSet = new HashSet<string>(currentVisibleIds, StringComparer.OrdinalIgnoreCase);
            for (int k = merged.Count - 1; k >= 0 && merged.Count > 120; k--)
            {
                if (!visibleSet.Contains(merged[k]))
                    merged.RemoveAt(k);
            }
        }

        ZoneItemOrders[key] = merged;
        return true;
    }

    internal DockEdge ParsedEdge => Edge switch
    {
        "Top" => DockEdge.Top,
        "Left" => DockEdge.Left,
        "Right" => DockEdge.Right,
        _ => DockEdge.Bottom
    };

    internal CollapsedEntryStyle ParsedCollapsedStyle => CollapsedStyle switch
    {
        "EdgeHandle" => CollapsedEntryStyle.EdgeHandle,
        "ZeroPixel" => CollapsedEntryStyle.ZeroPixel,
        _ => CollapsedEntryStyle.MiniCapsule
    };

    internal bool IsHorizontal => ParsedEdge is DockEdge.Bottom or DockEdge.Top;

    internal DockSettings Copy()
    {
        var copy = (DockSettings)MemberwiseClone();
        copy.HiddenStackPinIds = HiddenStackPinIds?.ToList() ?? [];
        copy.AppGroups = AppGroups?.Select(g => g.Copy()).ToList() ?? [];
        copy.ZoneOrder = ZoneOrder?.ToList() ?? [.. DefaultZoneOrder];
        copy.ZoneItemOrders = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (ZoneItemOrders != null)
        {
            foreach (var kv in ZoneItemOrders)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                    copy.ZoneItemOrders[kv.Key] = kv.Value.ToList();
            }
        }
        return copy;
    }

    internal void Normalize()
    {
        if (Edge is not ("Bottom" or "Top" or "Left" or "Right"))
            Edge = "Bottom";
        IconSize = Math.Clamp(IconSize, 32, 72);
        if (!double.IsFinite(MagnificationScale))
            MagnificationScale = 1.65;
        MagnificationScale = Math.Clamp(MagnificationScale, 1.0, 2.2);
        if (CollapsedStyle is not ("MiniCapsule" or "EdgeHandle" or "ZeroPixel"))
            CollapsedStyle = "MiniCapsule";
        if (CapsuleOrientation is not ("Auto" or "Vertical" or "Horizontal"))
            CapsuleOrientation = "Auto";
        if (CapsuleLeft.HasValue != CapsuleTop.HasValue ||
            (CapsuleLeft.HasValue && (!double.IsFinite(CapsuleLeft.Value) || !double.IsFinite(CapsuleTop!.Value))))
        {
            CapsuleLeft = null;
            CapsuleTop = null;
        }
        if (CapsuleRelX.HasValue != CapsuleRelY.HasValue ||
            (CapsuleRelX.HasValue && (!double.IsFinite(CapsuleRelX.Value) || !double.IsFinite(CapsuleRelY!.Value))))
        {
            CapsuleRelX = null;
            CapsuleRelY = null;
        }
        else if (CapsuleRelX.HasValue)
        {
            CapsuleRelX = Math.Clamp(CapsuleRelX.Value, 0.0, 1.0);
            CapsuleRelY = Math.Clamp(CapsuleRelY!.Value, 0.0, 1.0);
        }
        HiddenStackPinIds ??= [];
        HiddenStackPinIds = HiddenStackPinIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        AppGroups ??= [];
        var seenGroupIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cleanGroups = new List<DockAppGroup>();
        foreach (var g in AppGroups)
        {
            if (g == null) continue;
            g.Normalize();
            if (seenGroupIds.Add(g.Id))
                cleanGroups.Add(g);
        }
        AppGroups = cleanGroups;

        ZoneOrder ??= [.. DefaultZoneOrder];
        var canonical = new HashSet<string>(DefaultZoneOrder, StringComparer.OrdinalIgnoreCase);
        var cleanZones = new List<string>(DefaultZoneOrder.Length);
        foreach (var z in ZoneOrder)
        {
            if (string.IsNullOrWhiteSpace(z)) continue;
            string key = z.Trim().ToLowerInvariant();
            if (canonical.Contains(key) && !cleanZones.Contains(key, StringComparer.OrdinalIgnoreCase))
                cleanZones.Add(key);
        }
        foreach (var def in DefaultZoneOrder)
        {
            if (!cleanZones.Contains(def, StringComparer.OrdinalIgnoreCase))
                cleanZones.Add(def);
        }
        ZoneOrder = cleanZones;

        var cleanItemOrders = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (ZoneItemOrders != null)
        {
            foreach (var kv in ZoneItemOrders)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value == null) continue;
                string key = kv.Key.Trim().ToLowerInvariant();
                if (!canonical.Contains(key)) continue;
                var list = kv.Value
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(120)
                    .ToList();
                if (list.Count > 0)
                    cleanItemOrders[key] = list;
            }
        }
        ZoneItemOrders = cleanItemOrders;
    }
}
