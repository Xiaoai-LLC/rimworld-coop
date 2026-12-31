using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using RimWorld;
using Verse;

namespace RimCoop;

/// <summary>Stockpiles, growing zones and the like, each replaced as a whole when anything about it changes.</summary>
internal static class ZoneSync
{
    static readonly Dictionary<int, int> sent = new();
    /// <summary>Those that a guest is changing by one click after the other. Older numbers must not come back in between.</summary>
    static readonly Dictionary<int, long> resting = new();
    static int turn;

    internal static void Begin() { End(); foreach (var map in Find.Maps) foreach (var zone in map.zoneManager.AllZones) sent[zone.ID] = Hash(zone, out _); }
    internal static void End() { sent.Clear(); resting.Clear(); turn = 0; }
    /// <summary>Sends these once more, although nothing has changed.</summary>
    internal static void Again(IEnumerable<object> named) { foreach (var zone in named.OfType<Zone>()) if (sent.ContainsKey(zone.ID)) sent[zone.ID] = 0; }

    internal static void Again(int id) { if (sent.ContainsKey(id)) sent[id] = 0; }

    /// <summary>The same, once the player's hand rests.</summary>
    internal static void Settle(IEnumerable<object> named) { foreach (var zone in named.OfType<Zone>()) resting[zone.ID] = Stopwatch.GetTimestamp() + (long)(0.4 * Stopwatch.Frequency); Again(named); }

    static int Hash(Zone zone, out byte[] xml)
    {
        // The game shuffles the cells whenever something reads them, which is not a change.
        var cells = zone.cells;
        zone.cells = cells.OrderBy(c => c.z).ThenBy(c => c.x).ToList();
        try { xml = Fragment.Save(new IExposable[] { zone }); } finally { zone.cells = cells; }
        var hash = new HashCode(); hash.AddBytes(xml);
        return hash.ToHashCode();
    }

    internal static void Send(Net net, bool everything = false)
    {
        var alive = Find.Maps.SelectMany(m => m.zoneManager.AllZones.Select(z => (map: m, zone: z))).ToList();
        if (sent.Count > 0)
        {
            var ids = alive.Select(a => a.zone.ID).ToHashSet();
            var gone = sent.Keys.Where(id => !ids.Contains(id)).ToList();
            if (gone.Count > 0)
            {
                foreach (int id in gone) sent.Remove(id);
                net.Send(Msg.Zones, w => { w.Write(-1); w.Write(gone.Count); gone.ForEach(w.Write); });
            }
        }
        if (alive.Count == 0) return;
        turn++;
        for (int i = 0; i < alive.Count; i++)
        {
            var (map, zone) = alive[i];
            // A new zone at once, the others one per frame.
            if (!everything && sent.ContainsKey(zone.ID) && i != turn % alive.Count) continue;
            if (!everything && resting.TryGetValue(zone.ID, out long until)) { if (Stopwatch.GetTimestamp() < until) continue; resting.Remove(zone.ID); }
            int hash = Hash(zone, out var xml);
            if (sent.TryGetValue(zone.ID, out int before) && before == hash) continue;
            sent[zone.ID] = hash;
            // From now on the guest can name it.
            Known.Learn(zone);
            net.Send(Msg.Zones, w => { w.Write(map.uniqueID); w.WriteBlock(xml); });
        }
    }

    internal static void Apply(BinaryReader r)
    {
        int mapId = r.ReadInt32();
        if (mapId == -1)
        {
            var gone = new HashSet<int>(); for (int n = r.ReadInt32(); n > 0; n--) gone.Add(r.ReadInt32());
            foreach (var m in Find.Maps)
                foreach (var zone in m.zoneManager.AllZones.Where(z => gone.Contains(z.ID)).ToList()) { Remove(m, zone); Find.Selector.Deselect(zone); }
            return;
        }
        var xml = r.ReadBlock();
        if (Find.Maps.Find(m => m.uniqueID == mapId) is not { } map) return;
        bool selected = false;
        var manager = map.zoneManager;
        var loaded = Fragment.Load(xml, fresh =>
        {
            foreach (var zone in fresh.OfType<Zone>())
            {
                if (manager.AllZones.Find(z => z.ID == zone.ID) is { } old) { selected = Find.Selector.IsSelected(old); Remove(map, old); Find.Selector.Deselect(old); }
                // The zone registers itself as a haul destination while it finishes loading, so it needs its map by then.
                zone.zoneManager = manager;
                manager.allZones.Add(zone);
                foreach (var cell in zone.cells)
                {
                    // Another zone gave this one up, and is only told of in a moment.
                    if (manager.ZoneAt(cell) is { } other && other != zone && other.cells.Remove(cell)) { manager.ClearZoneGridCell(cell); (other as ISlotGroupParent)?.GetSlotGroup()?.Notify_LostCell(cell); }
                    manager.AddZoneGridCell(zone, cell);
                }
            }
        });
        LateNames.Came(loaded.OfType<Zone>().ToList());
        foreach (var zone in loaded.OfType<Zone>())
        {
            // A new one only knows what grows there when somebody asks, and the text about it does not ask.
            if (zone is Zone_Growing field) _ = field.PlantDefToGrow;
            // Not possible while loading: nothing is redrawn then.
            foreach (var cell in zone.cells) map.mapDrawer.MapMeshDirty(cell, MapMeshFlagDefOf.Zone);
            if (selected) Find.Selector.Select(zone, playSound: false, forceDesignatorDeselect: false);
        }
    }

    /// <summary>Takes a zone off the map without the rules for losing one, such as resetting bills that point to it.</summary>
    static void Remove(Map map, Zone zone)
    {
        map.zoneManager.allZones.Remove(zone);
        foreach (var cell in zone.cells)
        {
            if (map.zoneManager.ZoneAt(cell) == zone) map.zoneManager.ClearZoneGridCell(cell);
            map.mapDrawer.MapMeshDirty(cell, MapMeshFlagDefOf.Zone);
        }
        if (zone is IHaulDestination destination) map.haulDestinationManager.RemoveHaulDestination(destination);
    }

    internal static string Describe() => string.Join(";", Find.Maps.SelectMany(m => m.zoneManager.AllZones).OrderBy(z => z.ID).Select(z => $"{z.ID}:{z.GetType().Name}:{z.cells.Count}"));
}
