using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimCoop;

/// <summary>
/// State the game works out while it ticks and does not save. The replica never ticks and loads saved
/// values past the game's setters, so what the interface shows would stay as it was. The host sends
/// what only it can know; the rest is worked out here with methods that change nothing else.
/// </summary>
internal static class Refresh
{
    enum Kind : byte { End, Power, Vacuum, Crew, Fish, Gas, Pollution, Mood, Path }

    /// <summary>The same fault would come back in every frame, so each kind is told once.</summary>
    static readonly HashSet<string> told = new();
    static void Tell(string kind, Exception e) { if (told.Add(kind)) RimCoopMod.Complain($"could not refresh {kind}: {e}"); }

    static void Do<T>(string kind, T one, Action<T> act) { try { act(one); } catch (Exception e) { Tell(kind, e); } }
    /// <summary>One broken object must not stop the others.</summary>
    static void Each<T>(string kind, List<T> all, Action<T> act)
    {
        for (int i = 0; i < all.Count; i++) try { act(all[i]); } catch (Exception e) { Tell(kind, e); }
    }

    static Map? MapOf(int id) { foreach (var map in Find.Maps) if (map.uniqueID == id) return map; return null; }
    /// <summary>Different as soon as a map comes or goes.</summary>
    static int MapsNow() { int hash = 17; foreach (var map in Find.Maps) hash = hash * 31 + map.uniqueID; return hash; }

    static readonly Dictionary<Type, List<ThingDef>> defsOf = new();
    static List<ThingDef> Defs(Type type) => defsOf.TryGetValue(type, out var defs) ? defs : defsOf[type] = DefDatabase<ThingDef>.AllDefsListForReading
        .Where(d => typeof(ThingComp).IsAssignableFrom(type) ? d.HasAssignableCompFrom(type) : type.IsAssignableFrom(d.thingClass)).ToList();

    /// <summary>By kind of thing, because walking through all buildings for one component would take too long.</summary>
    static void Collect<T>(List<T> into) where T : class
    {
        into.Clear();
        foreach (var map in Find.Maps)
            foreach (var def in Defs(typeof(T)))
                foreach (var thing in map.listerThings.ThingsOfDef(def))
                {
                    if (thing is T whole) { into.Add(whole); continue; }
                    if (thing is ThingWithComps { comps: { } comps }) foreach (var comp in comps) if (comp is T part) into.Add(part);
                }
    }

    internal static void End()
    {
        watching = following = false;
        told.Clear(); defsOf.Clear();
        round.Clear(); wattsSent.Clear(); moodSent.Clear(); fishSent.Clear(); crewSent.Clear(); airSent.Clear(); walks.Clear(); grids.Clear(); crewed.Clear();
        roundAt = share = frame = slice = 0; roundBegan = 0;
        before.Clear(); watts.Clear(); moods.Clear(); crews.Clear(); walkers.Clear(); waters.Clear(); routes.Clear(); decay.Clear();
        doors.Clear(); wideDoors.Clear(); turrets.Clear(); gunComps.Clear(); air.Clear(); alerts.Clear();
        maps = finished = hostility = 0; goodwillDue = believersDue = false;
    }

    // ---- host

    const byte On = 1, Gives = 2, HighHeat = 4, HighUse = 8, Saving = 16;
    const byte Resting = 1, Enjoying = 2, OutUp = 4, OutDown = 8, InUp = 16, InDown = 32, Comfy = 64, Dismissed = 128;
    const int PathNodes = 200, Slices = 50;

    sealed class Walk { internal PawnPath Path = null!; internal int Count, Left, Until; internal IntVec3 Last; }

    static bool watching;
    static readonly List<(Kind Kind, object Item)> round = new();
    static int roundAt, share, frame, slice; static long roundBegan;
    static readonly Dictionary<int, (float Output, byte Flags)> wattsSent = new();
    static readonly Dictionary<int, (byte Bits, Half Comfort)> moodSent = new();
    static readonly Dictionary<(int Map, int Cell), float> fishSent = new();
    static readonly Dictionary<int, int> crewSent = new();
    static readonly Dictionary<int, (int Hash, int Age)> airSent = new();
    static readonly Dictionary<int, Walk> walks = new();
    static readonly Dictionary<int, (uint[] Gas, bool[]? Dirt)> grids = new();
    static readonly List<CompMannable> crewed = new();
    static readonly List<int> cells = new();
    static readonly MemoryStream body = new();
    static readonly BinaryWriter w = new(body);

    /// <summary>What is saved went with the world. The rest is unknown to the guest, so the first round sends all of it.</summary>
    internal static void Begin()
    {
        End();
        foreach (var map in Find.Maps)
        {
            grids[map.uniqueID] = ((uint[])map.gasGrid.gasDensity.Clone(), ModsConfig.BiotechActive ? (bool[]?)map.pollutionGrid?.grid?.arr?.Clone() : null);
            if (map.waterBodyTracker?.Bodies is { } bodies) foreach (var water in bodies) fishSent[(map.uniqueID, map.cellIndices.CellToIndex(water.rootCell))] = water.Population;
        }
        watching = true;
    }

    internal static void Send(Net net, bool everything = false)
    {
        if (!watching) return;
        body.SetLength(0);
        if (everything || roundAt >= round.Count && Stopwatch.GetElapsedTime(roundBegan).TotalSeconds >= 0.9) StartRound();
        for (int until = everything ? round.Count : Math.Min(round.Count, roundAt + share); roundAt < until; roundAt++)
        {
            var (kind, item) = round[roundAt];
            if (kind == Kind.Power) Put("power", (ThingWithComps)item, PutPower);
            else if (kind == Kind.Mood) Put("needs", (Pawn)item, PutMood);
            else Put("fish", (WaterBody)item, PutFish);
        }
        if (everything || ++frame % 6 == 0) foreach (var post in crewed) Put("a manned weapon", post, PutCrew);
        var player = Faction.OfPlayerSilentFail;
        foreach (var map in Find.Maps)
        {
            foreach (var pawn in map.mapPawns.AllPawnsSpawned) if (pawn.factionInt == player) Put("a path", pawn, PutPath);
            if (!grids.ContainsKey(map.uniqueID)) continue;
            Put("gas", map, everything ? PutAllGas : PutGas);
            Put("pollution", map, everything ? PutAllDirt : PutDirt);
        }
        slice = (slice + 1) % Slices;
        if (body.Length == 0) return;
        w.Write((byte)Kind.End);
        net.Send(Msg.Extras, m => { bool pack = body.Length > 1500; m.Write(pack); if (pack) m.WriteBlock(body.ToArray()); else m.Write(body.GetBuffer(), 0, (int)body.Length); });
    }

    /// <summary>Half a record would make the rest of the message unreadable.</summary>
    static void Put<T>(string kind, T one, Action<T> write)
    {
        long mark = body.Length;
        try { write(one); } catch (Exception e) { body.SetLength(mark); Tell(kind, e); }
    }

    static void StartRound()
    {
        roundBegan = Stopwatch.GetTimestamp(); roundAt = 0; round.Clear();
        foreach (var id in grids.Keys.ToList()) if (MapOf(id) == null) { grids.Remove(id); airSent.Remove(id); }
        foreach (var id in walks.Keys.ToList()) if (ThingSync.Spawned(id) == null) walks.Remove(id);
        foreach (var map in Find.Maps)
        {
            foreach (var thing in map.listerThings.ThingsInGroup(ThingRequestGroup.PowerTrader)) if (thing is ThingWithComps) round.Add((Kind.Power, thing));
            foreach (var pawn in map.mapPawns.AllPawnsSpawned) if (pawn.needs != null) round.Add((Kind.Mood, pawn));
            if (map.waterBodyTracker?.Bodies is { } bodies) foreach (var water in bodies) round.Add((Kind.Fish, water));
            if (map.Biome.inVacuum) Put("vacuum", map, PutVacuum);
        }
        foreach (var caravan in Find.WorldObjects.Caravans) foreach (var pawn in caravan.PawnsListForReading) if (pawn.needs != null) round.Add((Kind.Mood, pawn));
        share = round.Count / 45 + 1;
        // Buildings that are gone would otherwise stay in here for as long as the game runs.
        if (wattsSent.Count > round.Count + 200) foreach (var id in wattsSent.Keys.ToList()) if (ThingSync.Spawned(id) == null) wattsSent.Remove(id);
        if (moodSent.Count > round.Count + 200) moodSent.Clear();
        Collect(crewed);
    }

    static void PutPower(ThingWithComps thing)
    {
        if (!thing.Spawned) return;
        float output = 0; byte flags = 0;
        foreach (var comp in thing.comps)
            switch (comp)
            {
                case CompPowerTrader trader: output = trader.powerOutputInt; if (trader.powerOnInt) flags |= On; if (trader.powerLastOutputted) flags |= Gives; break;
                case CompTempControl { operatingAtHighPower: true }: flags |= HighHeat; break;
                case CompFacilityInUse { operatingAtHighPower: true }: flags |= HighUse; break;
                case CompLowPowerInSpace { lowPowerMode: true }: flags |= Saving; break;
            }
        if (wattsSent.TryGetValue(thing.thingIDNumber, out var last) && last.Flags == flags && Math.Abs(last.Output - output) < 1f && output == 0 == (last.Output == 0)) return;
        wattsSent[thing.thingIDNumber] = (output, flags);
        w.Write((byte)Kind.Power); w.Write(thing.thingIDNumber); w.Write(output); w.Write(flags);
    }

    static void PutMood(Pawn pawn)
    {
        if (pawn.needs is not { } needs) return;
        byte bits = 0; var comfort = Half.Zero;
        if (needs.rest is { Resting: true }) bits |= Resting;
        if (needs.joy is { GainingJoy: true }) bits |= Enjoying;
        if (needs.outdoors is { } outdoors) bits |= outdoors.lastEffectiveDelta > 0 ? OutUp : outdoors.lastEffectiveDelta < 0 ? OutDown : (byte)0;
        if (needs.indoors is { } indoors) bits |= indoors.lastEffectiveDelta > 0 ? InUp : indoors.lastEffectiveDelta < 0 ? InDown : (byte)0;
        if (needs.comfort is { } seat && seat.lastComfortUseTick >= Find.TickManager.TicksGame - 15) { bits |= Comfy; comfort = (Half)seat.lastComfortUsed; }
        if (pawn.mindState is { traderDismissed: true }) bits |= Dismissed;
        // Without an entry the guest may still have old ones, so then nothing at all is news too.
        if (moodSent.TryGetValue(pawn.thingIDNumber, out var last) && last == (bits, comfort)) return;
        moodSent[pawn.thingIDNumber] = (bits, comfort);
        w.Write((byte)Kind.Mood); w.Write(pawn.thingIDNumber); w.Write(bits); w.Write(comfort);
    }

    static void PutFish(WaterBody water)
    {
        if (water.map == null || MapOf(water.map.uniqueID) == null) return;
        var name = (water.map.uniqueID, water.map.cellIndices.CellToIndex(water.rootCell));
        if (fishSent.TryGetValue(name, out float last) && Math.Abs(last - water.Population) < 0.5f) return;
        fishSent[name] = water.Population;
        w.Write((byte)Kind.Fish); w.Write(name.Item1); w.Write(name.Item2); w.Write(water.Population);
    }

    static void PutCrew(CompMannable post)
    {
        if (!post.parent.Spawned) return;
        int id = post.parent.thingIDNumber, by = post.ManningPawn?.thingIDNumber ?? 0;
        if (crewSent.GetValueOrDefault(id) == by) return;
        crewSent[id] = by;
        w.Write((byte)Kind.Crew); w.Write(id); w.Write(by);
    }

    /// <summary>Repeated now and then, because the guest's rooms may have been divided anew since.</summary>
    static void PutVacuum(Map map)
    {
        var rooms = map.regionGrid.AllRooms.Where(room => !room.Regions.NullOrEmpty() && !room.ExposedToSpace && !room.IsDoorway).ToList();
        var hash = new HashCode();
        foreach (var room in rooms) { hash.Add(room.ID); hash.Add((Half)room.UnsanitizedVacuum); }
        int now = hash.ToHashCode();
        if (airSent.TryGetValue(map.uniqueID, out var last) && last.Hash == now && last.Age < 5) { airSent[map.uniqueID] = (now, last.Age + 1); return; }
        airSent[map.uniqueID] = (now, 0);
        w.Write((byte)Kind.Vacuum); w.Write(map.uniqueID); w.Write7BitEncodedInt(rooms.Count);
        foreach (var room in rooms) { w.Write7BitEncodedInt(map.cellIndices.CellToIndex(room.Regions[0].AnyCell)); w.Write((Half)room.UnsanitizedVacuum); }
    }

    static void PutGas(Map map) => PutGas(map, slice, slice + 1);
    static void PutAllGas(Map map) => PutGas(map, 0, Slices);
    static void PutGas(Map map, int from, int to)
    {
        uint[] now = map.gasGrid.gasDensity, last = grids[map.uniqueID].Gas;
        if (!Differ(now, last, from, to)) return;
        w.Write((byte)Kind.Gas); w.Write(map.uniqueID); w.Write7BitEncodedInt(cells.Count);
        int at = 0; foreach (int cell in cells) { w.Write7BitEncodedInt(cell - at); w.Write(now[cell]); last[cell] = now[cell]; at = cell; }
    }

    static void PutDirt(Map map) => PutDirt(map, slice, slice + 1);
    static void PutAllDirt(Map map) => PutDirt(map, 0, Slices);
    static void PutDirt(Map map, int from, int to)
    {
        if (grids[map.uniqueID].Dirt is not { } last) return;
        var now = map.pollutionGrid.grid.arr;
        if (!Differ(now, last, from, to)) return;
        w.Write((byte)Kind.Pollution); w.Write(map.uniqueID); w.Write7BitEncodedInt(cells.Count);
        int at = 0; foreach (int cell in cells) { w.Write7BitEncodedInt((cell - at) * 2 + (now[cell] ? 1 : 0)); last[cell] = now[cell]; at = cell; }
    }

    /// <summary>Fills <see cref="cells"/>. Almost always nothing has changed, which one comparison of the whole piece shows.</summary>
    static bool Differ<T>(T[] now, T[] last, int from, int to) where T : unmanaged, IEquatable<T>
    {
        int start = (int)((long)now.Length * from / Slices), end = (int)((long)now.Length * to / Slices);
        if (now.Length != last.Length || now.AsSpan(start, end - start).SequenceEqual(last.AsSpan(start, end - start))) return false;
        cells.Clear();
        for (int i = start; i < end; i++) if (!now[i].Equals(last[i])) cells.Add(i);
        return true;
    }

    /// <summary>The white line to where a selected colonist is going. The same path is only used up, so it is sent once, and a long one goes on before the guest has used up what it got.</summary>
    static void PutPath(Pawn pawn)
    {
        int id = pawn.thingIDNumber; var path = pawn.pather?.curPath;
        if (path is not { inUse: true, Found: true, curNodeIndex: >= 0 }) path = null;
        bool known = walks.TryGetValue(id, out var walk);
        if (path == null) { if (known) { walks.Remove(id); w.Write((byte)Kind.Path); w.Write(id); w.Write7BitEncodedInt(0); } return; }
        // The game uses its path objects again, so the object alone does not tell.
        if (known && ReferenceEquals(walk!.Path, path) && walk.Count == path.nodes.Count && walk.Last == path.nodes[0] && path.curNodeIndex <= walk.Left && path.curNodeIndex > walk.Until) { walk.Left = path.curNodeIndex; return; }
        if (!pawn.IsPlayerControlled) return;
        int count = Math.Min(path.NodesLeftCount, PathNodes), at = 0; var indices = pawn.Map.cellIndices;
        walks[id] = new Walk { Path = path, Count = path.nodes.Count, Last = path.nodes[0], Left = path.curNodeIndex, Until = count < path.NodesLeftCount ? path.curNodeIndex - PathNodes * 3 / 4 : -1 };
        w.Write((byte)Kind.Path); w.Write(id); w.Write7BitEncodedInt(count);
        for (int i = 0; i < count; i++) { int cell = indices.CellToIndex(path.Peek(i)), step = cell - at; w.Write7BitEncodedInt((step << 1) ^ (step >> 31)); at = cell; }
    }

    // ---- replica: what the host sends

    sealed class Mood { internal Pawn? Pawn; internal byte Bits; internal float Comfort; }

    static bool following;
    static readonly Dictionary<int, (float Output, byte Flags)> watts = new();
    static readonly Dictionary<int, Mood> moods = new();
    static readonly Dictionary<int, int> crews = new();
    static readonly List<Pawn> walkers = new();

    internal static void BeginReplica()
    {
        End();
        following = true; finished = FinishedProjects(); hostility = Hostility();
        // Not with the first tick: the interface asks for the number before that, also while the game is paused.
        Do("believers", 0, Believers);
        Look();
        Each("a caravan", Find.WorldObjects.Caravans, FindRoute);
    }

    internal static void Apply(BinaryReader message)
    {
        var r = message.ReadBoolean() ? new BinaryReader(new MemoryStream(message.ReadBlock(), writable: false)) : message;
        for (var kind = (Kind)r.ReadByte(); kind != Kind.End; kind = (Kind)r.ReadByte())
            switch (kind)
            {
                case Kind.Power: ReadPower(r); break;
                case Kind.Mood: ReadMood(r); break;
                case Kind.Fish: ReadFish(r); break;
                case Kind.Crew: ReadCrew(r); break;
                case Kind.Vacuum: ReadVacuum(r); break;
                case Kind.Gas: ReadGas(r); break;
                case Kind.Pollution: ReadDirt(r); break;
                case Kind.Path: ReadPath(r); break;
                default: throw new InvalidDataException($"Unknown kind of extra {kind}");
            }
    }

    static void ReadPower(BinaryReader r)
    {
        int id = r.ReadInt32(); float output = r.ReadSingle(); byte flags = r.ReadByte();
        watts[id] = (output, flags);
        if (Known.Thing(id) is ThingWithComps { Spawned: true } thing) Do("power", thing, SetPower);
    }

    /// <summary>Also repeated on its own: this game resets these values whenever it rebuilds a power net.</summary>
    static void SetPower(ThingWithComps thing)
    {
        if (!watts.TryGetValue(thing.thingIDNumber, out var now)) return;
        CompPowerTrader? switched = null;
        foreach (var comp in thing.comps)
            switch (comp)
            {
                case CompPowerTrader trader:
                    trader.powerOutputInt = now.Output; trader.powerLastOutputted = (now.Flags & Gives) != 0;
                    if (trader.powerOnInt == ((now.Flags & On) != 0)) break;
                    trader.powerOnInt = !trader.powerOnInt; switched = trader;
                    break;
                case CompTempControl heat: heat.operatingAtHighPower = (now.Flags & HighHeat) != 0; break;
                case CompFacilityInUse used: used.operatingAtHighPower = (now.Flags & HighUse) != 0; break;
                case CompLowPowerInSpace space: space.lowPowerMode = (now.Flags & Saving) != 0; break;
            }
        if (switched != null) PowerSwitched(switched);
    }

    /// <summary>The game's setter would also warn about buildings that should not run and play a sound for each.</summary>
    static void PowerSwitched(CompPowerTrader trader)
    {
        trader.parent.BroadcastCompSignal(trader.powerOnInt ? "PowerTurnedOn" : "PowerTurnedOff");
        if (trader.powerOnInt) trader.StartSustainerPoweredIfInactive(); else trader.EndSustainerPoweredIfActive();
        trader.parent.DirtyMapMesh(trader.parent.Map);
    }

    static void ReadMood(BinaryReader r)
    {
        int id = r.ReadInt32(); byte bits = r.ReadByte(); float comfort = (float)r.ReadHalf();
        if (!moods.TryGetValue(id, out var mood)) moods[id] = mood = new Mood();
        mood.Pawn = Known.Thing(id) as Pawn; mood.Bits = bits; mood.Comfort = comfort;
        Do("needs", mood, SetMood);
    }

    /// <summary>The game remembers when something last happened, so what goes on has to happen again all the time.</summary>
    static void SetMood(Mood mood)
    {
        if (mood.Pawn is not { needs: { } needs } pawn) return;
        int now = Find.TickManager.TicksGame;
        if (needs.rest != null && (mood.Bits & Resting) != 0) needs.rest.lastRestTick = now;
        if (needs.joy != null && (mood.Bits & Enjoying) != 0) needs.joy.lastGainTick = now;
        if (needs.outdoors != null) needs.outdoors.lastEffectiveDelta = (mood.Bits & OutUp) != 0 ? 1 : (mood.Bits & OutDown) != 0 ? -1 : 0;
        if (needs.indoors != null) needs.indoors.lastEffectiveDelta = (mood.Bits & InUp) != 0 ? 1 : (mood.Bits & InDown) != 0 ? -1 : 0;
        if (needs.comfort != null && (mood.Bits & Comfy) != 0) { needs.comfort.lastComfortUsed = mood.Comfort; needs.comfort.lastComfortUseTick = now; }
        if (pawn.mindState != null) pawn.mindState.traderDismissed = (mood.Bits & Dismissed) != 0;
    }

    static void ReadFish(BinaryReader r)
    {
        var map = MapOf(r.ReadInt32()); int cell = r.ReadInt32(); float population = r.ReadSingle();
        if (map?.waterBodyTracker?.Bodies is not { } bodies) return;
        foreach (var water in bodies) if (map.cellIndices.CellToIndex(water.rootCell) == cell) water.population = population;
    }

    static void ReadCrew(BinaryReader r)
    {
        int id = r.ReadInt32(), by = r.ReadInt32();
        if (by != 0) crews[id] = by;
        else if (crews.Remove(id) && (Known.Thing(id) as ThingWithComps)?.GetComp<CompMannable>() is { } post) post.lastManPawn = null;
    }

    static void ReadVacuum(BinaryReader r)
    {
        var map = MapOf(r.ReadInt32()); bool changed = false;
        for (int count = r.Read7BitEncodedInt(); count > 0; count--)
        {
            int cell = r.Read7BitEncodedInt(); float value = (float)r.ReadHalf();
            if (map == null || cell < 0 || cell >= map.cellIndices.NumGridCells) continue;
            if (map.cellIndices.IndexToCell(cell).GetRoom(map) is not { } room || Math.Abs(room.vacuum - value) < 0.002f) continue;
            changed = true;
            // The setter tells the things in the room, and of those only lamps listen.
            Do("vacuum", (room, value), static one => one.room.Vacuum = one.value);
        }
        if (changed) Do("the vacuum overlay", map!, static m => { if (m.GetComponent<VacuumComponent>() is { dirty: false } overlay) overlay.UpdateVacuumOverlay(); });
    }

    static readonly List<(Room Room, float Value)> air = new();
    /// <summary>Where air escapes is found by letting the pressures even out a step; the pressures themselves are the host's and are put back.</summary>
    static void ShowVacuum(Map map)
    {
        if (!map.Biome.inVacuum || map.GetComponent<VacuumComponent>() is not { } overlay) return;
        if (overlay.dirty) overlay.RebuildData();
        air.Clear(); foreach (var room in map.regionGrid.AllRooms) air.Add((room, room.vacuum));
        try { overlay.ExchangeRoomVacuum(); }
        finally { foreach (var (room, value) in air) room.vacuum = value; air.Clear(); }
        overlay.UpdateVacuumOverlay();
    }

    static void ReadGas(BinaryReader r)
    {
        var map = MapOf(r.ReadInt32()); int cell = 0; bool cleared = false;
        for (int count = r.Read7BitEncodedInt(); count > 0; count--)
        {
            cell += r.Read7BitEncodedInt(); uint density = r.ReadUInt32();
            if (map == null || cell < 0 || cell >= map.cellIndices.NumGridCells) continue;
            map.gasGrid.SetDirect(cell, density); cleared |= density == 0;
            map.mapDrawer.MapMeshDirty(map.cellIndices.IndexToCell(cell), MapMeshFlagDefOf.Gas);
        }
        if (cleared) map!.gasGrid.RecalculateEverHadGas();
    }

    static void ReadDirt(BinaryReader r)
    {
        var map = MapOf(r.ReadInt32()); int cell = 0;
        if (!ModsConfig.BiotechActive) map = null;
        for (int count = r.Read7BitEncodedInt(); count > 0; count--)
        {
            int step = r.Read7BitEncodedInt(); cell += step >> 1;
            if (map == null || cell < 0 || cell >= map.cellIndices.NumGridCells) continue;
            map.pollutionGrid.SetPolluted(map.cellIndices.IndexToCell(cell), (step & 1) != 0, silent: true);
        }
    }

    /// <summary>Not after each message: for the share of the ground that is polluted the game looks at every cell of the map.</summary>
    static void TileDirt(Map map)
    {
        if (map.pollutionGrid is not { dirty: true } grid) return;
        grid.dirty = false;
        if (!map.Tile.Valid) return;
        Find.WorldGrid[map.Tile].pollution = grid.TotalPollutionPercent;
        Find.World.renderer.Notify_TilePollutionChanged(map.Tile);
    }

    static void ReadPath(BinaryReader r)
    {
        int id = r.ReadInt32(), count = r.Read7BitEncodedInt(), cell = 0;
        var pawn = Known.Thing(id) as Pawn; var map = pawn is { Spawned: true, pather: not null } ? pawn.Map : null;
        var path = new PawnPath();
        for (; count > 0; count--)
        {
            int step = r.Read7BitEncodedInt(); cell += (int)((uint)step >> 1) ^ -(step & 1);
            if (map != null && cell >= 0 && cell < map.cellIndices.NumGridCells) path.AddNode(map.cellIndices.IndexToCell(cell));
        }
        if (pawn?.pather is not { } pather) return;
        pather.curPath = null; walkers.Remove(pawn);
        if (path.nodes.Count == 0) return;
        // The game keeps the end of a path first. Without a pool nobody else ever gets this object.
        path.nodes.Reverse(); path.curNodeIndex = path.nodes.Count - 1; path.inUse = true;
        pather.curPath = path; walkers.Add(pawn);
    }

    /// <summary>Steps come on the other channel; the line is cut off up to the cell the pawn walks to now.</summary>
    static void Walked(Pawn pawn)
    {
        if (pawn is not { Spawned: true, pather: { curPath: { curNodeIndex: >= 0 } path } pather }) return;
        for (int ahead = 0; ahead <= path.curNodeIndex && ahead < 30; ahead++)
            if (path.Peek(ahead) == pather.nextCell) { path.curNodeIndex -= ahead; return; }
    }

    // ---- replica: along with the clock

    static readonly List<Building_Door> doors = new();
    static readonly List<Building_MultiTileDoor> wideDoors = new();
    static readonly List<Building_TurretGun> turrets = new();
    static readonly List<CompTurretGun> gunComps = new();
    /// <summary>By reference: the hash code of a water body changes with its size.</summary>
    static readonly HashSet<WaterBody> waters = new(ReferenceEqualityComparer.Instance);
    static int maps, finished, hostility; static bool goodwillDue, believersDue;

    static void Look()
    {
        maps = MapsNow();
        Collect(doors); Collect(wideDoors); Collect(turrets); Collect(gunComps);
        walkers.RemoveAll(p => p is not { Spawned: true, pather.curPath: not null });
        waters.RemoveWhere(water => water.map == null || MapOf(water.map.uniqueID) == null);
        foreach (var (id, mood) in moods.ToList()) if (mood.Pawn == null || mood.Pawn.Discarded || mood.Pawn.Destroyed) mood.Pawn = Known.Thing(id) as Pawn;
        Do("quest alerts", 0, KnowAlerts);
    }

    /// <summary>For what is looked at once in a while: each kind of T is collected, used and dropped again.</summary>
    static class Rarely<T> where T : class
    {
        static readonly List<T> found = new();
        internal static void Do(string kind, Action<T> act) { try { Collect(found); Each(kind, found, act); } finally { found.Clear(); } }
    }

    internal static void Tick(int now, int passed)
    {
        if (!following || passed <= 0) return;
        // Not all on the same tick: together they could be felt.
        bool Every(int ticks, int shift) => (now + shift) / ticks != (now + shift - passed) / ticks;
        if (Every(60, 0) || maps != MapsNow()) Look();
        ticked = passed;
        Each("stock on the map", Find.Maps, static map =>
        {
            map.itemAvailability.Tick();
            for (int i = 0; i < Math.Min(ticked, 2); i++) map.listerHaulables.ListerHaulablesTick();
        });
        Each("a door", doors, Swing);
        // Before the turrets, which count down only while somebody is there on this very tick.
        foreach (var (id, by) in crews) Do("a manned weapon", (id, by, now), Man);
        Each("a turret", turrets, Aim);
        Each("a turret", gunComps, Aim);
        foreach (var mood in moods.Values) Do("needs", mood, SetMood);
        Each("a path", walkers, Walked);
        Each("a caravan", Find.WorldObjects.Caravans, Travel);
        Each("transport pods", Find.WorldObjects.TravellingTransporters, static pods => pods.traveledPct = Math.Max(pods.traveledPct, Math.Min(0.999f, pods.traveledPct + pods.TraveledPctStepPerTick * ticked)));

        if (Every(20, 3)) Each("power", Find.Maps, static map =>
        { foreach (var thing in map.listerThings.ThingsInGroup(ThingRequestGroup.PowerTrader)) if (thing is ThingWithComps whole) Do("power", whole, SetPower); });
        if (Every(30, 11) && ModsConfig.IdeologyActive) { Rarely<CompLoudspeaker>.Do("a loudspeaker", Listen); Rarely<CompLightball>.Do("a light ball", Listen); }
        if (Every(60, 7))
        {
            Each("a wide door", wideDoors, static door => { if (door.Spawned) door.tmpStuckOpen = door.StuckOpen; });
            Each("storage priorities", Find.Maps, static map => map.haulDestinationManager.Notify_HaulDestinationChangedPriority());
            foreach (var water in waters) Do("water", water, Survey);
            waters.Clear();
        }
        if (Every(60, 23))
        {
            Each("a caravan", Find.WorldObjects.Caravans, Settle);
            if (goodwillDue) { goodwillDue = false; Do("goodwill", 0, Goodwill); }
            if (believersDue) { believersDue = false; Do("believers", 0, Believers); }
            if (ModsConfig.AnomalyActive) Rarely<CompPsychicRitualSpot>.Do("a psychic ritual spot", Obstruct);
        }
        if (Every(120, 31)) Rarely<CompFacility>.Do("a facility", Relink);
        if (Every(150, 41)) foreach (var one in Find.Selector.selected) if (one is Pawn pawn) pawn.needs?.mood?.thoughts?.situational?.Notify_SituationalThoughtsDirty();
        if (Every(250, 53)) { Rarely<CompPowerPlantWind>.Do("a wind turbine", static turbine => { if (turbine.parent.Spawned) turbine.RecalculateBlockages(); }); believersDue = true; }
        if (Every(250, 97)) Rarely<CompSchedule>.Do("a schedule", Keep);
        if (Every(250, 139))
        {
            if (ModsConfig.OdysseyActive) Rarely<CompGravshipThruster>.Do("a thruster", static thruster => { thruster.RecalculateBlocked(); thruster.RecalculateOutdoors(); });
            Rarely<CompShipLandingBeacon>.Do("a landing area", static beacon => { if (beacon.LandingAreas is { } areas) foreach (var area in areas) area.RecalculateBlockingThing(); });
        }
        if (Every(250, 181)) { Each("the vacuum overlay", Find.Maps, ShowVacuum); Do("world paths", Find.WorldPathGrid, static grid => grid.WorldPathGridTick()); }
        if (Every(250, 223) && ModsConfig.BiotechActive) Each("the pollution of a tile", Find.Maps, TileDirt);
        if (Every(1000, 211)) goodwillDue = true;
        if (Every(1200, 307)) Rarely<CompPowerPlantWater>.Do("a watermill", static mill => { if (mill.parent.Spawned) mill.RebuildCache(); });
        if (ModsConfig.OdysseyActive) foreach (var one in Find.WorldObjects.AllWorldObjects) if (one is Gravship ship) Do("a gravship", ship, Fly);
    }

    /// <summary>For the functions that <see cref="Tick"/> passes on, so that they need no closure in every frame.</summary>
    static int ticked;

    static void Swing(Building_Door door)
    {
        if (!door.Spawned) return;
        if (!door.openInt) { if (door.ticksSinceOpen > 0) door.ticksSinceOpen = Math.Max(0, door.ticksSinceOpen - ticked); }
        else if (door.TicksToOpenNow is var full && door.ticksSinceOpen < full) door.ticksSinceOpen = Math.Min(full, door.ticksSinceOpen + ticked);
    }

    static void Aim(Building_TurretGun turret)
    {
        if (!turret.Spawned) return;
        if (turret.CurrentTarget.IsValid) turret.top.ForceFaceTarget(turret.CurrentTarget);
        if (turret.burstWarmupTicksLeft <= 0 && turret.burstCooldownTicksLeft <= 0) return;
        if (!turret.Active || turret.mannableComp is { MannedNow: false } || turret.IsStunned) return;
        CountDown(ref turret.burstWarmupTicksLeft, ref turret.burstCooldownTicksLeft);
    }
    static void Aim(CompTurretGun gun)
    {
        if (!gun.parent.Spawned || !gun.CanShoot) return;
        if (gun.currentTarget.IsValid) gun.curRotation = (gun.currentTarget.Cell.ToVector3Shifted() - gun.parent.DrawPos).AngleFlat() + gun.Props.angleOffset;
        CountDown(ref gun.burstWarmupTicksLeft, ref gun.burstCooldownTicksLeft);
    }

    /// <summary>The last tick of the warm-up is the shot, and that is the host's.</summary>
    static void CountDown(ref int warmup, ref int cooldown)
    {
        if (warmup > 0) warmup = Math.Max(1, warmup - ticked); else if (cooldown > 0) cooldown = Math.Max(0, cooldown - ticked);
    }

    static void Man((int Id, int By, int Now) one)
    {
        if ((Known.Thing(one.Id) as ThingWithComps)?.GetComp<CompMannable>() is not { } post || Known.Thing(one.By) is not Pawn pawn) return;
        post.lastManTick = one.Now; post.lastManPawn = pawn;
    }

    static void Listen(CompLoudspeaker speaker) { if (!speaker.parent.Spawned) return; speaker.compPowerCached ??= speaker.parent.GetComp<CompPowerTrader>(); speaker.UpdateInRitual(); speaker.UpdateOverlays(); }
    static void Listen(CompLightball ball)
    {
        if (!ball.parent.Spawned) return;
        ball.compPowerCached ??= ball.parent.GetComp<CompPowerTrader>(); ball.inRitual = ball.parent.IsRitualTarget();
        var room = ball.parent.GetRoom(); int playing = 0;
        foreach (var speaker in ball.parent.Map.listerBuldingOfDefInProximity.GetForCell(ball.parent.Position, ball.Props.maxSpeakerDistance, ThingDefOf.Loudspeaker))
            if (speaker.TryGetComp<CompPowerTrader>() is { PowerOn: true } && speaker.GetRoom() == room) playing++;
        ball.numActiveSpeakers = playing; ball.UpdateOverlays();
    }

    /// <summary>As the game does it, but without calling off the ritual.</summary>
    static void Obstruct(CompPsychicRitualSpot spot)
    {
        if (!spot.parent.Spawned || spot.occupiedCells == null) return;
        spot.obstructingThings.Clear();
        foreach (var cell in spot.occupiedCells)
            if (cell.InBounds(spot.parent.Map)) foreach (var thing in spot.parent.Map.thingGrid.ThingsListAt(cell)) if (thing.def.passability != Traversability.Standable) spot.obstructingThings.Add(thing);
    }

    /// <summary>The end of its hours switches a lamp off at once. The host's last word would light it again until the next one comes.</summary>
    static void Keep(CompSchedule schedule)
    {
        bool allowed = schedule.Allowed; int id = schedule.parent.thingIDNumber;
        schedule.RecalculateAllowed();
        if (allowed && !schedule.Allowed && watts.TryGetValue(id, out var known)) watts[id] = (known.Output, (byte)(known.Flags & ~On));
    }

    static void Relink(CompFacility facility)
    {
        if (!facility.parent.Spawned || !facility.Props.mustBePlacedFacingThingLinear) return;
        bool blocked = ContainmentUtility.IsLinearBuildingBlocked(facility.parent.def, facility.parent.Position, facility.parent.Rotation, facility.parent.Map);
        if (facility.linkedBuildings.Count > 0 == blocked) facility.Notify_ThingChanged();
    }

    // ---- replica: the world map

    static readonly ConditionalWeakTable<Caravan, WorldPath> routes = new();

    static void Travel(Caravan caravan)
    {
        var pather = caravan.pather;
        if (pather.nextTileCostLeft > 0 && pather.MovingNow) pather.nextTileCostLeft = Math.Max(0, pather.nextTileCostLeft - pather.CostToPayThisTick() * ticked);
        for (int i = Math.Min(ticked, 4); i > 0; i--) caravan.tweener.TweenerTickInterval(1);
    }

    /// <summary>These come new with every reload, and only their ticks fill them.</summary>
    static void Settle(Caravan caravan) { caravan.carryTracker?.CarryTrackerTickInterval(0); caravan.beds?.RecalculateUsedBeds(); }

    /// <summary>Arriving is the host's; until then it stays just in front of the end.</summary>
    static void Fly(Gravship ship) => ship.traveledPct = Math.Max(ship.traveledPct, Math.Min(0.999f, ship.traveledPct + ship.TraveledPctStepPerTick * ticked));

    static PlanetTile From(Caravan_PathFollower pather) => pather.nextTile.Valid && pather.IsNextTilePassable() ? pather.nextTile : pather.caravan.Tile;

    /// <summary>Takes the route found earlier if the caravan is still on it: finding one is slow, and a caravan is reloaded often.</summary>
    static bool KeepRoute(Caravan_PathFollower pather)
    {
        if (!routes.TryGetValue(pather.caravan, out var path) || path.nodes.Count == 0 || path.nodes[0] != pather.destTile) return false;
        int at = path.nodes.LastIndexOf(From(pather)); if (at < 0) return false;
        path.curNodeIndex = at; pather.curPath = path;
        return true;
    }

    /// <summary>For the line on the world map and the time of arrival.</summary>
    static void FindRoute(Caravan caravan)
    {
        if (caravan.pather is not { moving: true, destTile.Valid: true } pather || !caravan.Spawned || KeepRoute(pather)) return;
        var from = From(pather);
        var path = from.Layer.Pather.FindPath(from, pather.destTile, caravan);
        pather.curPath = null; routes.Remove(caravan);
        if (!path.Found) return;
        // The pool complains when there are more paths in it than caravans, and this one is kept.
        Find.WorldPathPool.paths.Remove(path);
        pather.curPath = path; routes.Add(caravan, path);
    }

    // ---- replica: around a reload

    /// <summary>What an object was before its saved values were overwritten.</summary>
    sealed class Old
    {
        internal bool Spawned, On, Switch, Broken, Forbidden, Gathers, Wick, Open, Hold, Medical; internal int Swing; internal BedOwnerType Owner;
        internal ThingStyleDef? Style; internal ColorDef? Paint; internal UnityEngine.Color Tint;
        internal Faction? Side; internal ColorInt? Color; internal CompPower? Power, Wire; internal int? Place;
    }
    static readonly Dictionary<Thing, Old> before = new(ReferenceEqualityComparer.Instance);

    static (ThingStyleDef?, ColorDef?, UnityEngine.Color) Look(Thing thing) => (thing.StyleDef, (thing as Building)?.PaintColorDef, (thing as ThingWithComps)?.GetComp<CompColorable>() is { Active: true } dyed ? dyed.Color : default);

    internal static void Before(Thing thing)
    {
        if (!following || thing is Plant || before.ContainsKey(thing)) return;
        try
        {
            var old = before[thing] = new Old { Spawned = thing.Spawned, Side = thing.factionInt, Place = (thing as Pawn)?.playerSettings?.displayOrder };
            if (thing is not Pawn) (old.Style, old.Paint, old.Tint) = Look(thing);
            if (thing is Building_Door door) (old.Open, old.Hold, old.Swing) = (door.openInt, door.holdOpenInt, door.ticksSinceOpen);
            if (thing is Building_Bed bed) (old.Owner, old.Medical) = (bed.forOwnerType, bed.medicalInt);
            if (thing is Pawn || thing is not ThingWithComps { comps: { } comps }) return;
            foreach (var comp in comps)
                switch (comp)
                {
                    case CompPower power:
                        if (power is CompPowerTrader trader) old.On = trader.powerOnInt;
                        // Nothing in the message says that a building has no connection any more, so that has to be the start.
                        if (power.connectParent != null && old.Power == null) { old.Power = power; old.Wire = power.connectParent; power.connectParent = null; }
                        break;
                    case CompFlickable flick: old.Switch = flick.switchOnInt; break;
                    case CompBreakdownable part: old.Broken = part.brokenDownInt; break;
                    case CompForbiddable ban: old.Forbidden = ban.forbiddenInt; break;
                    case CompGatherSpot spot: old.Gathers = spot.active; break;
                    case CompExplosive bomb: old.Wick = bomb.wickStarted; break;
                    case CompGlower lamp: old.Color = lamp.glowColorOverride; break;
                }
        }
        catch (Exception e) { Tell("a reload", e); }
    }

    internal static void After(IEnumerable<Thing> things)
    {
        if (!following) return;
        foreach (var thing in things) Do("a reload", thing, Loaded);
        // What was loaded inside of something else.
        if (before.Count > 0) foreach (var thing in before.Keys.ToList()) Do("a reload", thing, Loaded);
        before.Clear();
        if (!moved) return;
        moved = false; Find.ColonistBar.MarkColonistsDirty(); MainTabWindowUtility.NotifyAllPawnTables_PawnsChanged();
    }
    /// <summary>The other player has put the colonists into another order.</summary>
    static bool moved;

    static void Loaded(Thing thing)
    {
        if (thing is Plant) return;
        if (!before.Remove(thing, out var old)) old = null;
        if (old is { Power: { } power, Wire: { } wire } && power.connectParent != wire)
        {
            if (power.connectParent == null) Unplug(power, wire);
            if (thing.Spawned) thing.Map.powerNetManager.NotifyDrawersForWireUpdate(thing.Position);
        }
        if (thing is Pawn pawn) { if (old != null && pawn.playerSettings != null && old.Place != pawn.playerSettings.displayOrder) moved = true; Do("a pawn", pawn, LoadedPawn); return; }
        if (thing is Corpse body) Do("a corpse", body, Decay);
        // Clothes that somebody wears. Their own method would also change what the wearer can do; the wearer's picture is looked after with the wearer.
        if (!thing.Spawned) { if (old != null && (old.Style, old.Paint, old.Tint) != Look(thing)) thing.graphicInt = thing.styleGraphicInt = null; return; }
        var map = thing.Map;
        if (ModsConfig.AnomalyActive && (thing.def.IsStudiable || thing is Building_HoldingPlatform)) Find.StudyManager.UpdateStudiableCache(thing, map);
        // The message is newer than the last word about it in an extra one.
        if (watts.TryGetValue(thing.thingIDNumber, out var known) && (thing as ThingWithComps)?.GetComp<CompPowerTrader>() is { } trader)
            watts[thing.thingIDNumber] = (known.Output, (byte)(trader.powerOnInt ? known.Flags | On : known.Flags & ~On));
        // Appearing on the map has already done all of the following.
        if (old is not { Spawned: true }) return;
        // The game throws the picture away where these are set, not where they are loaded.
        if ((old.Style, old.Paint, old.Tint) != Look(thing)) thing.Notify_ColorChanged();
        if (thing is Building building)
        {
            if (building.factionInt != old.Side) Do("a change of sides", (building, old.Side), SideChanged);
            map.listerBuildingsRepairable.Notify_BuildingTookDamage(building);
        }
        if (thing is Building_Door door) Do("a door", (door, old), DoorLoaded);
        if (thing is Building_OutfitStand stand) Do("an outfit stand", stand, StandLoaded);
        if (thing is Building_GeneAssembler assembler) assembler.cachedComplexity = null;
        if (thing is Building_Bed bed && (bed.forOwnerType != old.Owner || bed.medicalInt != old.Medical)) Do("a bed", bed, BedChanged);
        if (thing is ThingWithComps { comps: not null } whole) Do("components", (whole, old), CompsLoaded);
        if (thing is IAttackTarget target) map.attackTargetsCache.UpdateTarget(target);
        if (thing is ISlotGroupParent store)
        {
            map.haulDestinationManager.Notify_HaulDestinationChangedPriority();
            map.listerHaulables.RecalcAllInCells(store.AllSlotCellsList());
        }
        if (thing is IHaulSource source) map.listerHaulables.RecalculateAllInHaulSource(source);
    }

    /// <summary>It draws what it remembers of its contents, and would go on drawing a weapon that has been taken.</summary>
    /// <summary>A body rots when its number passes a limit in a tick, and the picture that was made while it was alive stays until somebody says so.</summary>
    static readonly Dictionary<int, RotDrawMode> decay = new();
    static void Decay(Corpse corpse)
    {
        if (corpse.InnerPawn is not { } pawn) return;
        var now = corpse.CurRotDrawMode; if (decay.TryGetValue(corpse.thingIDNumber, out var before) && before == now) return;
        decay[corpse.thingIDNumber] = now;
        pawn.Drawer.renderer.SetAllGraphicsDirty(); pawn.Drawer.renderer.WoundOverlays.ClearCache();
    }

    static void StandLoaded(Building_OutfitStand stand)
    {
        stand.holdingWeaponCached = stand.innerContainer.InnerListForReading.Any(t => t is not Apparel && t.def.IsWeapon);
        stand.cachedBeauty = -1f; stand.DirtyRoomStats(); stand.RecacheGraphics();
    }

    static void LoadedPawn(Pawn pawn)
    {
        // Lists of abilities still hold the objects that the reload has replaced.
        pawn.abilities?.Notify_TemporaryAbilitiesChanged();
        pawn.apparel?.Notify_TitleChanged();
        if (moods.TryGetValue(pawn.thingIDNumber, out var mood)) { mood.Pawn = pawn; SetMood(mood); }
        if (!pawn.Spawned) return;
        pawn.Map.attackTargetsCache.UpdateTarget(pawn);
        if (pawn.def.IsStudiable) Find.StudyManager.UpdateStudiableCache(pawn, pawn.Map);
    }

    static void CompsLoaded((ThingWithComps Thing, Old Old) one)
    {
        var (thing, old) = one; var map = thing.Map;
        CompPowerTrader? trader = null; CompGlower? lamp = null; bool signs = false;
        foreach (var comp in thing.comps)
            switch (comp)
            {
                case CompPowerTrader power: trader = power; break;
                case CompGlower light: lamp = light; break;
                case CompTransporter load: load.massUsageDirty = true; break;
                case CompFlickable flick when flick.switchOnInt != old.Switch:
                    signs = true;
                    thing.BroadcastCompSignal(flick.switchOnInt ? "FlickedOn" : "FlickedOff");
                    map.mapDrawer.MapMeshDirty(thing.Position, (ulong)MapMeshFlagDefOf.Buildings | (ulong)MapMeshFlagDefOf.Things);
                    break;
                case CompBreakdownable part when part.brokenDownInt != old.Broken:
                    signs = true;
                    if (map.GetComponent<BreakdownManager>() is { } manager) { if (part.brokenDownInt) manager.Notify_BrokenDown(thing); else manager.Notify_Repaired(thing); }
                    part.UpdateOverlays();
                    break;
                case CompForbiddable ban when ban.forbiddenInt != old.Forbidden:
                    if (ban.forbiddenInt) { map.listerHaulables.Notify_Forbidden(thing); map.listerMergeables.Notify_Forbidden(thing); }
                    else { map.listerHaulables.Notify_Unforbidden(thing); map.listerMergeables.Notify_Unforbidden(thing); }
                    if (thing is Building_Door) map.reachability.ClearCache();
                    ban.UpdateOverlayHandle();
                    break;
                case CompGatherSpot spot when spot.active != old.Gathers:
                    if (spot.active) map.gatherSpotLister.RegisterActivated(spot); else map.gatherSpotLister.RegisterDeactivated(spot);
                    break;
                case CompExplosive bomb when bomb.wickStarted != old.Wick: bomb.UpdateOverlays(); break;
                case CompBiosculpterPod pod:
                    foreach (var (owner, pods) in CompBiosculpterPod.cachedBiotunedPods) if (owner != pod.biotunedTo) pods.Remove(pod);
                    break;
            }
        if (trader != null)
        {
            if (trader.powerOnInt != old.On) PowerSwitched(trader); else if (signs) trader.UpdateOverlays();
        }
        if (lamp != null) Relight(lamp, old.Color, map);
    }

    /// <summary>The grid of lights knows by itself what it holds, so that is compared and not what the lamp remembers.</summary>
    static void Relight(CompGlower lamp, ColorInt? color, Map map)
    {
        // A flare lights itself without telling its lamp.
        bool lit = lamp.glowOnInt || lamp.parent is Projectile { Spawned: true } and IThingGlower burns && burns.ShouldBeLitNow(), has = map.glowGrid.litGlowers.Contains(lamp), other = !Nullable.Equals(lamp.glowColorOverride, color);
        if (lit == has && !(lit && other)) return;
        if (has) map.glowGrid.DeRegisterGlower(lamp);
        if (lit) map.glowGrid.RegisterGlower(lamp);
        map.mapDrawer.MapMeshDirty(lamp.parent.Position, MapMeshFlagDefOf.Things);
    }

    static void DoorLoaded((Building_Door Door, Old Old) one)
    {
        var (door, old) = one; var map = door.Map;
        // Loading an open door sets it wide open at once. Let it slide.
        door.ticksSinceOpen = old.Swing;
        if (door.openInt == old.Open && door.holdOpenInt == old.Hold) return;
        map.reachability.ClearCache();
        if (door.openInt == old.Open) return;
        if (door.openInt) map.events.Notify_DoorOpened(door); else map.events.Notify_DoorClosed(door);
    }

    /// <summary>The game's way to do this makes every bed in a cell a prisoner's bed and throws the owners out.</summary>
    static void BedChanged(Building_Bed bed)
    {
        bed.Notify_ColorChanged();
        if (bed.GetRoom() is { } room)
        {
            room.isPrisonCell = Building_Bed.RoomCanBePrisonCell(room) && room.ContainedBeds.Any(b => b.ForPrisoners);
            room.statsAndRoleDirty = true;
        }
        Link(bed);
    }

    static void Link(ThingWithComps thing) { thing.GetComp<CompFacility>()?.Notify_ThingChanged(); thing.GetComp<CompAffectedByFacilities>()?.Notify_ThingChanged(); }

    static void SideChanged((Building Building, Faction? Before) one)
    {
        var (building, side) = one; var map = building.Map; var repairs = map.listerBuildingsRepairable;
        if (side != null) { repairs.ListFor(side).Remove(building); repairs.HashSetFor(side).Remove(building); }
        repairs.Notify_BuildingSpawned(building);
        map.listerBuildings.Remove(building); map.listerBuildings.Add(building);
        map.listerArtificialBuildingsForMeditation.Notify_BuildingSpawned(building);
        map.listerBuldingOfDefInProximity.Notify_BuildingSpawned(building);
        map.listerBuildingWithTagInProximity.Notify_BuildingSpawned(building);
        map.mapDrawer.MapMeshDirty(building.Position, MapMeshFlagDefOf.PowerGrid, regenAdjacentCells: true, regenAdjacentSections: false);
        if (building is Building_Door) map.reachability.ClearCache();
        Link(building);
    }

    internal static void HitPointsApplied(Thing thing)
    {
        if (!following || thing is not Building { Spawned: true } building) return;
        Do("repairs", building, static b =>
        {
            b.Map.listerBuildingsRepairable.Notify_BuildingTookDamage(b);
            if (b.def.drawDamagedOverlay) b.Map.mapDrawer.MapMeshDirty(b.Position, MapMeshFlagDefOf.BuildingsDamage);
        });
    }

    // ---- replica: after other messages

    internal static void PartApplied(string part, Map? map)
    {
        if (!following) return;
        if (before.Count > 0) After(Array.Empty<Thing>());
        switch (part)
        {
            case "areas": if (map != null) Do("filth", map, HomeFilth); break;
            case "storage groups": if (map != null) Do("storage", map, Storage); break;
            case "factions": goodwillDue = true; Do("hostility", 0, Hostile); Do("the colour of mechs", 0, Accent); break;
            case "ideos" or "ideology": goodwillDue = believersDue = true; Do("roles", 0, Roles); break;
            case "research": Do("research", 0, Research); break;
            case "quests": Do("quest alerts", 0, Alerts); break;
            case "world WorldComponent_GravshipController": Do("the ship", 0, Landed); break;
            case "places": Do("the ship", 0, Landed); Each("a caravan", Find.WorldObjects.Caravans, static caravan => { caravan.RecacheInventory(); FindRoute(caravan); Settle(caravan); }); break;
        }
    }

    /// <summary>Loading a ship makes it the one that is flying. The game forgets it at the end of the landing, which only the host sees.</summary>
    static void Landed(int _)
    {
        if (Current.Game.Gravship == null) return;
        var controller = Find.World.GetComponent<WorldComponent_GravshipController>();
        if (controller?.gravship != null || controller?.landingMarker != null || Find.WorldObjects.AllWorldObjects.Any(o => o is Gravship) || Find.Maps.Any(m => m.listerThings.AllThings.Any(t => t is GravshipLandingMarker))) return;
        Current.Game.Gravship = null;
    }

    static void HomeFilth(Map map)
    {
        var list = map.listerFilthInHomeArea.filthInHomeArea; var home = map.areaManager.Home;
        list.Clear();
        foreach (var filth in map.listerThings.ThingsInGroup(ThingRequestGroup.Filth)) if (home[filth.Position]) list.Add(filth);
    }

    static void Storage(Map map)
    {
        // A shelf can arrive before the new group it belongs to.
        foreach (var group in map.storageGroups.groups) foreach (var member in group.members) if (member.Group != group) member.Group = group;
        map.haulDestinationManager.Notify_HaulDestinationChangedPriority();
        foreach (var group in map.haulDestinationManager.AllGroupsListForReading) map.listerHaulables.RecalcAllInCells(group.CellsList);
        map.listerHaulables.RecalculateAllInHaulSources(map.haulDestinationManager.AllHaulSourcesListForReading);
    }

    static int Hostility()
    {
        var all = Find.FactionManager.AllFactionsListForReading; var hash = new HashCode();
        for (int i = 0; i < all.Count; i++) for (int j = i + 1; j < all.Count; j++) hash.Add(all[i].HostileTo(all[j]));
        return hash.ToHashCode();
    }

    static void Hostile(int _)
    {
        int now = Hostility(); if (now == hostility) return;
        hostility = now;
        foreach (var map in Find.Maps) { foreach (var target in map.attackTargetsCache.allTargets.ToList()) map.attackTargetsCache.UpdateTarget(target); map.reachability.ClearCache(); }
    }

    static Color? accent;
    static void Accent(int _)
    {
        var now = Faction.OfPlayer.allegianceColor; if (now == accent) return;
        accent = now;
        foreach (var map in Find.Maps) foreach (var mech in map.mapPawns.SpawnedColonyMechs) { mech.Drawer.renderer.SetAllGraphicsDirty(); PortraitsCache.SetDirty(mech); }
    }

    static void Goodwill(int _) => Find.GoodwillSituationManager.RecalculateAll(canSendHostilityChangedLetter: false);

    /// <summary>The game's own count also takes roles away and sends letters, and it starts by itself where there is no number yet.</summary>
    static void Believers(int _)
    {
        if (!ModsConfig.IdeologyActive) return;
        var colonists = PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive_FreeColonists_NoCryptosleep;
        foreach (var ideo in Find.IdeoManager.IdeosListForReading) ideo.colonistBelieverCountCached = colonists.Count(p => p.Ideo == ideo && !p.IsSlave && !p.IsQuestLodger());
    }

    static void Roles(int _)
    {
        // At once as well: the interface may ask for the number before the next tick.
        Believers(0);
        foreach (var map in Find.Maps) foreach (var pawn in map.mapPawns.FreeColonistsSpawned) { pawn.abilities?.Notify_TemporaryAbilitiesChanged(); pawn.apparel?.Notify_TitleChanged(); }
    }

    static int FinishedProjects() => DefDatabase<ResearchProjectDef>.AllDefsListForReading.Count(project => project.IsFinished);
    static void Research(int _)
    {
        int now = FinishedProjects(); if (now == finished) return;
        finished = now; Find.ResearchManager.ReapplyAllMods();
    }

    static readonly Dictionary<(int Quest, int Part), Alert> alerts = new();
    static void KnowAlerts(int _)
    {
        alerts.Clear();
        foreach (var quest in Find.QuestManager.QuestsListForReading)
            for (int i = 0; i < quest.PartsListForReading.Count; i++) if (quest.PartsListForReading[i] is QuestPartActivable { cachedAlert: { } alert }) alerts[(quest.id, i)] = alert;
    }

    /// <summary>
    /// A quest that was loaded again has new parts, and they go on with the alerts of the old ones. New alerts
    /// would ring the bell with every reload, and nobody would ever take the old ones off the screen.
    /// </summary>
    static void Alerts(int _)
    {
        if (Find.UIRoot is not UIRoot_Play { alerts: { } readout }) return;
        foreach (var quest in Find.QuestManager.QuestsListForReading)
            for (int i = 0; i < quest.PartsListForReading.Count; i++)
                if (quest.PartsListForReading[i] is QuestPartActivable { cachedAlert: null } part && alerts.TryGetValue((quest.id, i), out var alert)) part.cachedAlert = alert;
        KnowAlerts(0);
        var current = alerts.Values.ToHashSet();
        // Exactly these two types belong to quests; those of precepts and scenarios are derived from them.
        readout.activeAlerts.RemoveAll(alert => (alert.GetType() == typeof(Alert_Custom) || alert.GetType() == typeof(Alert_CustomCritical)) && !current.Contains(alert));
    }

    internal static void CellsApplied(Map map, IReadOnlyList<IntVec3> cells, bool ground, bool roof)
    {
        if (!following || cells.Count == 0) return;
        var districts = new HashSet<District>();
        foreach (var cell in cells)
        {
            if (map.regionGrid.GetRegionAt_NoRebuild_InvalidAllowed(cell)?.District is { } district) districts.Add(district);
            if (ground) Do("ground", (map, cell), GroundApplied);
        }
        foreach (var district in districts) Do("a district", (district, ground, roof), static one =>
        {
            if (one.ground) one.district.Notify_TerrainChanged();
            if (one.roof) one.district.Notify_RoofChanged();
        });
        if (ground && ModsConfig.OdysseyActive) Do("substructure", map, static m => m.substructureGrid?.MarkDirty());
        if (map.Biome.inVacuum) map.GetComponent<VacuumComponent>()?.Dirty();
    }

    /// <summary>What the game's setter does besides the grid, without what it does to things, zones and fish.</summary>
    static void GroundApplied((Map Map, IntVec3 Cell) one)
    {
        var (map, cell) = one; var terrain = map.terrainGrid;
        bool glows = terrain.TerrainAt(cell).glowRadius > 0;
        if (glows != map.glowGrid.litTerrain.Contains(cell)) { if (glows) map.glowGrid.RegisterTerrain(cell); else map.glowGrid.DeregisterTerrain(cell); }
        if (terrain.topGrid[map.cellIndices.CellToIndex(cell)]?.IsWater ?? false) terrain.waterCells.Add(cell); else terrain.waterCells.Remove(cell);
        if (map.waterBodyTracker is not { } tracker || !tracker.TryGetWaterBodyAt(cell, out var water)) return;
        if (cell.GetWaterBodyType(map) == WaterBodyType.None && water.cells.Count > 1 && cell != water.rootCell) { tracker.bodiesByCell.Remove(cell); water.cells.Remove(cell); water.CellCount = water.cells.Count; }
        waters.Add(water);
    }

    /// <summary>Its own way to count would draw new kinds of fish where there are none.</summary>
    static void Survey(WaterBody water)
    {
        var map = water.map; int frozen = 0, freezing = 0, polluted = 0;
        foreach (var cell in water.cells)
        {
            if (cell.GetTerrain(map) == TerrainDefOf.ThinIce) frozen++;
            if (map.terrainGrid.BaseTerrainAt(cell).canFreeze) freezing++;
            if (cell.IsPolluted(map)) polluted++;
        }
        (water.numCellsFrozen, water.numCellsCanFreeze, water.numCellsPolluted) = (frozen, freezing, polluted);
    }

    // ---- replica: what the game would do too much of

    static void Unplug(CompPower power, CompPower from)
    {
        from.transNet?.DeregisterConnector(power);
        if (from.connectChildren?.Remove(power) == true && from.connectChildren.Count == 0) from.connectChildren = null;
    }

    static void Plug(CompPower power, CompPower into)
    {
        if (before.TryGetValue(power.parent, out var old) && old.Power == power && old.Wire is { } wire && wire != into) Unplug(power, wire);
        power.connectParent = into;
        into.connectChildren ??= new List<CompPower>();
        if (!into.connectChildren.Contains(power)) into.connectChildren.Add(power);
        if (into.transNet is { } net && !net.connectors.Contains(power)) net.RegisterConnector(power);
    }

    /// <summary>Loading connects a building to the power net once more, but here it never lost its connection.</summary>
    [HarmonyPatch(typeof(CompPower), nameof(CompPower.ConnectToTransmitter))]
    static class ConnectOnce
    {
        static bool Prefix(CompPower __instance, CompPower transmitter, bool reconnectingAfterLoading)
        {
            if (!Session.IsReplica || !(Fragment.Loading && reconnectingAfterLoading) && transmitter.connectChildren?.Contains(__instance) != true) return true;
            Plug(__instance, transmitter);
            return false;
        }
    }

    /// <summary>
    /// Buildings are taken away here as if another one took their place, and then the power net would keep
    /// a conduit that is gone: its wires stay on the screen and a new one next to it is not connected.
    /// </summary>
    [HarmonyPatch(typeof(CompPower), nameof(CompPower.PostDeSpawn))]
    static class LeaveNet
    {
        static void Prefix(ref DestroyMode mode, out bool __state) { __state = Session.IsReplica && mode == DestroyMode.WillReplace; if (__state) mode = DestroyMode.Vanish; }
        // They have been told to look for another one. Later the net would cut them off once more.
        static void Postfix(CompPower __instance, bool __state) { if (__state && __instance.Props.transmitsPower) __instance.connectChildren = null; }
    }

    /// <summary>A reload makes new genes; the lists worked out from them still hold the old ones.</summary>
    [HarmonyPatch(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.ExposeData))]
    static class NewGenes
    {
        static void Prefix(Pawn_GeneTracker __instance) { if (Scribe.mode == LoadSaveMode.PostLoadInit) Forget(__instance); }
        static void Postfix(Pawn_GeneTracker __instance) { if (Scribe.mode == LoadSaveMode.LoadingVars) Forget(__instance); }
        static void Forget(Pawn_GeneTracker genes)
        {
            if (!Session.IsReplica || !Fragment.Loading) return;
            genes.cachedGenes = null; genes.cachedGenesAffectAge = null; genes.cachedCustomXenotype = null; genes.cachedHasCustomXenotype = null;
            genes.cachedTattoosVisible = null; genes.cachedWaterCellCost = null; genes.cachedDamageFactors.Clear(); genes.cachedAddictionChanceFactors.Clear();
        }
    }

    /// <summary>A loaded caravan sets out again, which can make it arrive, stop or turn around. Only its route is wanted, and that comes later.</summary>
    [HarmonyPatch(typeof(Caravan_PathFollower), nameof(Caravan_PathFollower.StartPath))]
    static class StayOnRoute
    {
        static bool Prefix(Caravan_PathFollower __instance, ref bool __result)
        {
            if (!Session.IsReplica || Scribe.mode != LoadSaveMode.PostLoadInit) return true;
            Do("a caravan", __instance, static pather => KeepRoute(pather));
            __result = true;
            return false;
        }
    }

    /// <summary>Goodwill is worked out again for the interface. Whether that ends a peace is for the host to say.</summary>
    [HarmonyPatch(typeof(GoodwillSituationManager), "CheckHostilityChanged")]
    static class KeepPeace { static bool Prefix() => !Session.IsReplica; }
}
