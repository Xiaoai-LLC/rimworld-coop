using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop;

/// <summary>What belongs to cells rather than to things: ground, roofs, fog, snow, and the players' marks.</summary>
internal static class MapSync
{
    enum Layer : byte { Top, Under, Foundation, Temporary, Color, Roof, Fog, Snow, Sand }
    static readonly Layer[] layers = Enum.GetValues<Layer>().Where(l => l != Layer.Sand || ModsConfig.OdysseyActive).ToArray();

    readonly record struct Mark(ushort Def, int Thing, int Cell, ushort Color);

    static readonly Dictionary<(int, Layer), Array> shadows = new();
    static readonly Dictionary<int, HashSet<Mark>> marks = new();
    static readonly List<(int cell, ushort value)> diff = new();
    static int turn;
    internal static bool MarksDirty;
    internal static long Cells, MarkChanges;

    internal static void Begin()
    {
        End();
        foreach (var map in Find.Maps)
        {
            foreach (var layer in layers) 
                if (Defs(map, layer) is { } grid) shadows[(map.uniqueID, layer)] = Array.ConvertAll(grid, d => d);
                else { var copy = new ushort[map.cellIndices.NumGridCells]; for (int i = 0; i < copy.Length; i++) copy[i] = Read(map, layer, i); shadows[(map.uniqueID, layer)] = copy; }
            marks[map.uniqueID] = Marks(map);
        }
    }

    internal static void End() { shadows.Clear(); marks.Clear(); turn = 0; MarksDirty = false; Cells = MarkChanges = 0; }

    static Def?[]? Defs(Map map, Layer layer) => layer switch
    {
        Layer.Top => map.terrainGrid.topGrid,
        Layer.Under => map.terrainGrid.underGrid,
        Layer.Foundation => map.terrainGrid.foundationGrid,
        Layer.Temporary => map.terrainGrid.tempGrid,
        Layer.Color => map.terrainGrid.colorGrid,
        Layer.Roof => map.roofGrid.roofGrid,
        _ => null,
    };

    static ushort Read(Map map, Layer layer, int i) => layer switch
    {
        Layer.Fog => map.fogGrid.IsFogged(i) ? (ushort)1 : (ushort)0,
        // In steps of 1/50: finer changes cannot be seen.
        Layer.Snow => (ushort)Mathf.RoundToInt(map.snowGrid.DepthGrid_Unsafe[i] * 50f),
        Layer.Sand => ModsConfig.OdysseyActive ? (ushort)Mathf.RoundToInt(map.sandGrid.DepthGrid_Unsafe[i] * 50f) : (ushort)0,
        _ => Defs(map, layer)![i]?.shortHash ?? 0,
    };

    /// <summary>Runs over every cell of the map, so it is kept as plain as possible.</summary>
    static void Scan(Map map, Layer layer, Array shadow)
    {
        if (Defs(map, layer) is { } grid)
        {
            var before = (Def?[])shadow;
            for (int i = 0; i < grid.Length && i < before.Length; i++)
                if (!ReferenceEquals(grid[i], before[i])) { before[i] = grid[i]; diff.Add((i, grid[i]?.shortHash ?? 0)); }
            return;
        }
        var numbers = (ushort[])shadow;
        for (int i = 0; i < numbers.Length; i++)
        {
            ushort now = Read(map, layer, i);
            if (now != numbers[i]) { numbers[i] = now; diff.Add((i, now)); }
        }
    }

    static HashSet<Mark> Marks(Map map)
    {
        var set = new HashSet<Mark>();
        foreach (var d in map.designationManager.AllDesignations)
            set.Add(new Mark(d.def.shortHash, d.target.HasThing ? d.target.Thing.thingIDNumber : 0, d.target.HasThing ? 0 : map.cellIndices.CellToIndex(d.target.Cell), d.colorDef?.shortHash ?? 0));
        return set;
    }

    internal static void Send(Net net, bool everything = false)
    {
        // One layer of every map per frame: each is looked at several times a second.
        foreach (var layer in everything ? layers : new[] { layers[turn++ % layers.Length] })
            foreach (var map in Find.Maps)
            {
                if (!shadows.TryGetValue((map.uniqueID, layer), out var shadow)) continue;
                diff.Clear();
                Scan(map, layer, shadow);
                if (diff.Count == 0) continue;
                Cells += diff.Count;
                var body = new MemoryStream();
                using (var w = new BinaryWriter(body, System.Text.Encoding.UTF8, leaveOpen: true))
                { w.Write(diff.Count); foreach (var (cell, value) in diff) { w.Write(cell); w.Write(value); } }
                net.Send(Msg.Cells, w => { w.Write(map.uniqueID); w.Write((byte)layer); w.WriteBlock(body.ToArray()); });
            }
        if (!MarksDirty && !everything) return;
        MarksDirty = false;
        foreach (var map in Find.Maps)
        {
            if (!marks.TryGetValue(map.uniqueID, out var before)) continue;
            var now = Marks(map);
            var added = new List<Mark>(); foreach (var mark in now) if (!before.Contains(mark)) added.Add(mark);
            var removed = new List<Mark>(); foreach (var mark in before) if (!now.Contains(mark)) removed.Add(mark);
            marks[map.uniqueID] = now;
            if (added.Count + removed.Count == 0) continue;
            MarkChanges += added.Count + removed.Count;
            net.Send(Msg.Marks, w =>
            {
                w.Write(map.uniqueID);
                foreach (var list in new[] { removed, added })
                { w.Write(list.Count); foreach (var m in list) { w.Write(m.Def); w.Write(m.Thing); w.Write(m.Cell); w.Write(m.Color); } }
            });
        }
    }

    static long roomsAt;

    /// <summary>Rooms have no IDs that both games share, so each one is named by a cell in it.</summary>
    internal static void SendRooms(Net net, bool now = false)
    {
        if (!now && System.Diagnostics.Stopwatch.GetElapsedTime(roomsAt).TotalSeconds < 1) return;
        roomsAt = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (var map in Find.Maps)
        {
            var rooms = map.regionGrid.AllRooms.Where(room => !room.Regions.NullOrEmpty()).ToList();
            net.Send(Msg.Rooms, w =>
            {
                w.Write(map.uniqueID); w.Write(rooms.Count);
                foreach (var room in rooms) { w.Write(map.cellIndices.CellToIndex(room.Regions[0].AnyCell)); w.Write((Half)room.Temperature); }
            });
        }
    }

    internal static void ApplyRooms(BinaryReader r)
    {
        var map = MapOf(r.ReadInt32());
        for (int count = r.ReadInt32(); count > 0; count--)
        {
            int cell = r.ReadInt32(); float warmth = (float)r.ReadHalf();
            if (map != null && cell >= 0 && cell < map.cellIndices.NumGridCells && map.cellIndices.IndexToCell(cell).GetRoom(map) is { } room) room.Temperature = warmth;
        }
    }

    /// <summary>For the test: outdoor temperature and that of every room, by the lowest cell of the room.</summary>
    internal static SortedDictionary<int, float> Warmth()
    {
        var all = new SortedDictionary<int, float>();
        foreach (var map in Find.Maps)
        {
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); int first = map.uniqueID * 1000000;
            all[first - 1] = map.mapTemperature.OutdoorTemp;
            // The game keeps some empty rooms around after rebuilding; they are nowhere on the map.
            foreach (var room in map.regionGrid.AllRooms)
                if (room.CellCount > 0) all[first + room.Cells.Min(c => map.cellIndices.CellToIndex(c))] = room.Temperature;
        }
        return all;
    }

    static Map? MapOf(int id) => Find.Maps.Find(m => m.uniqueID == id);
    static T? Named<T>(ushort hash) where T : Def, new() => hash == 0 ? null : DefDatabase<T>.GetByShortHash(hash);

    internal static void ApplyCells(BinaryReader r)
    {
        var map = MapOf(r.ReadInt32()); var layer = (Layer)r.ReadByte();
        using var body = new BinaryReader(new MemoryStream(r.ReadBlock(), writable: false));
        if (map == null) return;
        var ground = map.terrainGrid; var changed = new List<IntVec3>();
        for (int count = body.ReadInt32(); count > 0; count--)
        {
            int i = body.ReadInt32(); ushort value = body.ReadUInt16();
            if (i < 0 || i >= map.cellIndices.NumGridCells) throw new InvalidDataException("A cell outside the map");
            var c = map.cellIndices.IndexToCell(i); changed.Add(c);
            switch (layer)
            {
                case Layer.Roof: map.roofGrid.SetRoof(c, Named<RoofDef>(value)); continue;
                case Layer.Snow: map.snowGrid.SetDepth(c, value / 50f); map.snowGrid.MakeMeshDirty(c); continue;
                case Layer.Sand: if (ModsConfig.OdysseyActive) { map.sandGrid.SetDepth(c, value / 50f); map.sandGrid.MakeMeshDirty(c); } continue;
                case Layer.Fog when value == 0: map.fogGrid.Unfog(c); continue;
                case Layer.Fog:
                    map.fogGrid.FogGrid_Unsafe.Set(i, true);
                    map.mapDrawer.MapMeshDirty(c, (ulong)MapMeshFlagDefOf.FogOfWar | (ulong)MapMeshFlagDefOf.Things);
                    continue;
                case Layer.Color: ground.colorGrid[i] = Named<ColorDef>(value); break;
                case Layer.Top: ground.topGrid[i] = Named<TerrainDef>(value); break;
                case Layer.Under: ground.underGrid[i] = Named<TerrainDef>(value); break;
                case Layer.Foundation: ground.foundationGrid[i] = Named<TerrainDef>(value); break;
                case Layer.Temporary: ground.tempGrid[i] = Named<TerrainDef>(value); break;
            }
            // The game's own setter would also destroy plants, filth and blueprints here; the host sends that separately.
            map.mapDrawer.MapMeshDirty(c, MapMeshFlagDefOf.Terrain, regenAdjacentCells: true, regenAdjacentSections: false);
            map.pathing.RecalculatePerceivedPathCostAt(c);
            ground.drawerInt?.SetDirty();
            map.fertilityGrid.Drawer.SetDirty();
        }
        bool isGround = layer is Layer.Color or Layer.Top or Layer.Under or Layer.Foundation or Layer.Temporary;
        if (isGround || layer == Layer.Roof) Refresh.CellsApplied(map, changed, isGround, layer == Layer.Roof);
    }

    internal static void ApplyMarks(BinaryReader r)
    {
        var map = MapOf(r.ReadInt32());
        for (int adding = 0; adding < 2; adding++)
            for (int count = r.ReadInt32(); count > 0; count--)
            {
                var def = Named<DesignationDef>(r.ReadUInt16()); int id = r.ReadInt32(), cell = r.ReadInt32(); var color = Named<ColorDef>(r.ReadUInt16());
                if (map == null || def == null) continue;
                LocalTargetInfo target;
                if (id != 0) { if (Known.Thing(id) is not { } thing) continue; target = thing; }
                else target = map.cellIndices.IndexToCell(cell);
                var manager = map.designationManager;
                var existing = id != 0 ? manager.DesignationOn(target.Thing, def) : manager.DesignationAt(target.Cell, def);
                if (existing != null) manager.RemoveDesignation(existing);
                if (adding == 1) manager.AddDesignation(new Designation(target, def, color));
            }
    }

    /// <summary>A number both games must agree on.</summary>
    internal static ulong Hash()
    {
        ulong hash = 14695981039346656037UL;
        void Mix(int value) { unchecked { hash = (hash ^ (uint)value) * 1099511628211UL; } }
        foreach (var map in Find.Maps)
        {
            foreach (var layer in layers)
                // These are rounded on the way, so the two sides may differ by a step.
                if (layer is not (Layer.Snow or Layer.Sand)) for (int i = 0; i < map.cellIndices.NumGridCells; i++) Mix(Read(map, layer, i));
            ulong sum = 0;
            foreach (var m in Marks(map)) unchecked { sum += (ulong)(m.Def * 31 + m.Thing) * 1000003UL + (ulong)(m.Cell * 7 + m.Color); }
            Mix((int)sum); Mix((int)(sum >> 32));
        }
        return hash;
    }
}

[HarmonyPatch(typeof(DesignationManager), "IndexDesignation")]
internal static class SeeMark { static void Postfix() => MapSync.MarksDirty = true; }
[HarmonyPatch(typeof(DesignationManager), nameof(DesignationManager.RemoveDesignation))]
internal static class SeeUnmark { static void Postfix() => MapSync.MarksDirty = true; }
