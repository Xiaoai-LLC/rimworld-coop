using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;

namespace RimCoop;

/// <summary>Development only: does the game's own bookkeeping know every object once, and nothing that is gone?</summary>
internal static class Integrity
{
    static readonly HashSet<int> missed = new(); static int frame;
    /// <summary>The map holds everything that lies on it. Asked now and then while a test runs, to see what has happened just before.</summary>
    internal static void Watch(Func<string> doing)
    {
        if (++frame % 15 != 0) return;
        foreach (var map in Find.Maps)
        {
            var holds = new HashSet<Thing>((IEnumerable<Thing>)map.spawnedThings, ReferenceEqualityComparer.Instance);
            foreach (var thing in map.listerThings.AllThings) if (!holds.Contains(thing) && missed.Add(thing.thingIDNumber)) RimCoopMod.Say($"BOOKKEEPING the map does not hold {thing} at {thing.Position}, held by {thing.holdingOwner?.Owner.ToStringSafe() ?? "nobody"}, map {map.Index}, frame {frame}: {doing()}");
        }
    }

    /// <summary>Something is wrong that must never be. A sleeping mechanoid that the list of pawns has not is no such thing, that is so on the host too.</summary>
    internal static bool Bad { get; private set; }
    internal static string Look()
    {
        var found = new List<string>();
        void Say(string what, IEnumerable<object?> of) { var list = of.ToList(); if (list.Count > 0) found.Add($"{what} {list.Count}: {string.Join(", ", list.Take(4))}"); }
        var held = new Dictionary<int, (Thing Thing, string Where)>();
        foreach (var map in Find.Maps)
        {
            var spawned = new HashSet<Thing>(map.listerThings.AllThings, ReferenceEqualityComparer.Instance);
            var holds = new HashSet<Thing>((IEnumerable<Thing>)map.spawnedThings, ReferenceEqualityComparer.Instance);
            Say("the map does not hold", map.listerThings.AllThings.Where(t => !holds.Contains(t)));
            void Only(string what, IEnumerable<Thing?> things)
            {
                var all = things.Where(t => t != null).Cast<Thing>().ToList();
                Say($"{what} knows what is not there", all.Where(t => !spawned.Contains(t)));
                Say($"{what} has twice", all.GroupBy(t => t, ReferenceEqualityComparer.Instance).Where(g => g.Count() > 1).Select(g => g.Key));
            }
            Say("spawned with the same number", map.listerThings.AllThings.Where(t => t is not Mote).GroupBy(t => t.thingIDNumber).Where(g => g.Count() > 1).Select(g => (object)g.First()));
            Say("not really spawned", map.listerThings.AllThings.Where(t => !t.Spawned || t.Map != map));
            Only("drawing", map.dynamicDrawManager.drawThings.Where(t => t is not Mote));
            Say("drawing has not", map.listerThings.AllThings.Where(t => t.def.drawerType is DrawerType.RealtimeOnly or DrawerType.MapMeshAndRealTime && !map.dynamicDrawManager.drawThings.Contains(t)));
            Only("list of pawns", map.mapPawns.AllPawnsSpawned);
            Say("list of pawns has not", map.listerThings.AllThings.Where(t => t is Pawn { Dead: false } p && p.Faction != Faction.OfEntities && !map.mapPawns.AllPawnsSpawned.Contains(p)));
            Only("list of buildings", map.listerBuildings.allBuildingsColonist); Only("list of other buildings", map.listerBuildings.allBuildingsNonColonist);
            Only("tooltips", map.tooltipGiverList.givers);
            Only("haulables", map.listerHaulables.haulables);
            Only("lights", map.glowGrid.litGlowers.Select(g => (Thing?)g.parent));
            Only("power", map.powerNetManager.AllNetsListForReading.SelectMany(n => n.transmitters.Concat(n.connectors).Distinct()).Select(c => (Thing?)c.parent));
            foreach (var cell in map.AllCells)
                foreach (var thing in map.thingGrid.ThingsListAtFast(cell))
                    if (thing is not Mote && !spawned.Contains(thing)) { found.Add($"cell {cell} has {thing}, which is not there"); break; }
            var inside = new List<Thing>();
            foreach (var thing in map.listerThings.AllThings)
            {
                if (thing is not IThingHolder && !(thing is ThingWithComps { AllComps.Count: > 0 } with && with.AllComps.Any(c => c is IThingHolder))) continue;
                inside.Clear();
                if (thing is IThingHolder holder) ThingOwnerUtility.GetAllThingsRecursively(holder, inside);
                else foreach (var comp in ((ThingWithComps)thing).AllComps.OfType<IThingHolder>()) { var more = new List<Thing>(); ThingOwnerUtility.GetAllThingsRecursively(comp, more); inside.AddRange(more); }
                foreach (var one in inside.Distinct())
                {
                    if (spawned.Contains(one)) found.Add($"{one} is on the map and in {thing}");
                    if (held.TryGetValue(one.thingIDNumber, out var other)) found.Add($"{one} is in {thing} and in {other.Where}{(ReferenceEquals(other.Thing, one) ? "" : ", as two objects")}"); else held[one.thingIDNumber] = (one, thing.ToString());
                    if (one.Destroyed && one is not Pawn { Dead: true }) found.Add($"{one} in {thing} is destroyed");
                }
            }
        }
        Bad = found.Any(f => !f.StartsWith("list of pawns has not", StringComparison.Ordinal));
        return found.Count == 0 ? "bookkeeping is clean" : $"BOOKKEEPING {found.Count}: {string.Join("\n    ", found.Take(25))}";
    }
}
