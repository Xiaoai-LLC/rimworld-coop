using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace RimCoop;

/// <summary>
/// Buttons of other mods that do everything on the spot, in the middle of drawing the page, so that there is
/// no method which could be sent. The guest's half is in <see cref="Upkeep"/>, found through Lists/upkeep.tsv.
/// </summary>
internal static partial class Commands
{
    static object NewOf(object near, string type, params object[] args) => Activator.CreateInstance(TypeNear(near, type), args)!;
    static Type TypeNear(object near, string type) => AccessTools.TypeByName(type) ?? throw new TypeLoadException(type);
    static void Say(string key, MessageTypeDef kind, Thing? at = null) => Messages.Message(key.Translate(), at, kind);
    static RemoteHand.Refusal Changed => new("RimCoop.Changed");

    // ---- jobs that wait for their turn

    [Command]
    static void CancelQueued(Pawn pawn, int job)
    {
        if (pawn.jobs?.jobQueue?.FirstOrDefault(q => q.job.loadID == job) is not { } waiting) throw Changed;
        pawn.jobs.jobQueue.Extract(waiting.job)?.Cleanup(pawn, canReturnToPool: true);
    }

    /// <summary>A page about a pawn's jobs takes one out of the list by itself. The game has no button for that.</summary>
    [HarmonyPatch(typeof(JobQueue), nameof(JobQueue.Extract))]
    static class TakeFromQueue
    {
        static bool Prefix(JobQueue __instance, Job __0, ref QueuedJob? __result)
        {
            if (!Orders.Catches || !Wanted || !Orders.ByHand) return true;
            if (Find.Maps.SelectMany(m => m.mapPawns.AllPawnsSpawned).FirstOrDefault(p => p.jobs?.jobQueue == __instance) is not { } pawn) return true;
            __result = null; Orders.Give(nameof(CancelQueued), pawn, __0.loadID); return false;
        }
    }

    // ---- Hive Creature Framework

    const string Hive = "HiveCreatureFramework.";

    static dynamic HiveUnits(Map map) => map.components.First(c => c.GetType().FullName == Hive + "MapComponent_Unit");

    /// <summary>One more group of creatures, for a hive or for a creature that leads others.</summary>
    [Command]
    static void HiveAddGroup(object page)
    {
        dynamic one = page; var home = page is ThingComp comp ? comp.parent : ((HediffComp)page).Pawn;
        if (home is not { Spawned: true }) throw Changed;
        if (one.groups.Count >= one.GroupLimit) { Say("GroupCountReachedLimit", MessageTypeDefOf.RejectInput); return; }
        var faction = home.Faction ?? Find.FactionManager.FirstFactionOfDef((FactionDef?)one.Props.defaultFaction) ?? Faction.OfPlayer;
        object group = AccessTools.Method(page.GetType(), "MakeGroup").Invoke(page, null)!; dynamic made = group;
        if (made.lord is Lord old) { old.RemoveAllPawns(); old.Cleanup(); }
        made.lord = LordMaker.MakeNewLord(faction, (LordJob)NewOf(page, Hive + "LordJob_HiveGroup", group), home.Map);
        made.Spawn(home.Map);
    }

    /// <summary>Somebody else may have ordered the same a moment ago, or used what it costs.</summary>
    [Command]
    static void HiveUpgrade(ThingComp upgrader, Def wanted)
    {
        dynamic one = upgrader, wish = wanted; var hive = upgrader.parent; if (!hive.Spawned || !((IEnumerable)one.Props.upgrades).Cast<object>().Contains(wanted) || !wish.CanUnlock(one)) throw Changed;
        if (((IEnumerable)one.Upgrades).Cast<dynamic>().Any(u => ReferenceEquals(u.def, wanted))) throw Changed;
        if (((IEnumerable)one.Progress.progresses).Cast<object>().Any(p => p.GetType().Name == "UpgradeProgress" && ReferenceEquals(((dynamic)p).def, wanted))) throw Changed;
        foreach (dynamic cost in wish.resourceCosts) one.Resource.ConsumeResource(cost);
        one.Resource.ConsumeRequiredItems(wish.requiredItems);
        one.Progress.progresses.Add((dynamic)NewOf(upgrader, Hive + "UpgradeProgress", wanted, (float)wish.upgradeDay * 60000f)); Announce(upgrader, "NotifyHiveUpgrade", hive, wanted);
    }

    static bool IsBusy(dynamic units, Pawn pawn) => units.FusionRequirements.ContainsKey(pawn) || units.UnitsInSpecialState.Contains(pawn);

    /// <summary>A creature that is somewhere on the map has to come by itself.</summary>
    static void Fetch(dynamic units, Pawn pawn, Thing to)
    {
        units.FusionRequirements.Add(pawn, to);
        if (pawn.Spawned && pawn.CanReach(to, PathEndMode.Touch, Danger.Deadly)) pawn.jobs.TryTakeOrderedJob(JobMaker.MakeJob(DefDatabase<JobDef>.GetNamed("HCF_EnterFuser"), to), JobTag.Misc);
    }

    static void Announce(object near, string method, Thing hive, Def what) => AccessTools.Method(TypeNear(near, Hive + "HCFEventPool"), method).Invoke(null, new object[] { hive, what, false });

    [Command]
    static void HiveFuse(ThingComp fuser, List<int> places, List<Thing> things, Def expected)
    {
        dynamic one = fuser; var hive = fuser.parent; if (!hive.Spawned) throw Changed;
        dynamic units = HiveUnits(hive.Map); var chosen = (Dictionary<int, Thing?>)one.materials; var before = chosen.ToList(); var result = AccessTools.Field(fuser.GetType(), "cachedFusion");
        one.Cache();
        var stock = (one.Resource?.SpecialItems as IEnumerable)?.Cast<Thing>().ToHashSet() ?? new HashSet<Thing>(); var there = (List<Thing>)one.cachedThings;
        if (things.Any(t => !there.Contains(t) && !stock.Contains(t))) throw Changed;
        var used = new HashSet<Thing>();
        try
        {
            foreach (int place in chosen.Keys.ToList()) chosen[place] = null;
            for (int i = 0; i < places.Count; i++) chosen[places[i]] = things[i];
            one.UpdateFusion();
            if (result.GetValue(fuser) is not Def fusion || fusion != expected) throw Changed;
            if (things.OfType<Pawn>().Any(p => IsBusy(units, p))) { Say("UnitIsFusingOrModifying", MessageTypeDefOf.RejectInput); return; }
            dynamic work = NewOf(fuser, Hive + "FusionProgress"); dynamic recipe = fusion;
            work.time = recipe.progressTick; work.totalTime = recipe.progressTick; work.fusionDef = recipe;
            one.Progress.progresses.Add(work); Announce(fuser, "NotifyFusion", hive, fusion);
            var wanted = (List<Thing>)work.requiredThings; var inside = (List<Thing>)work.inners;
            foreach (var thing in things)
            {
                wanted.Add(thing); used.Add(thing);
                if (thing is Pawn pawn)
                {
                    if (IsContainer(pawn.ParentHolder)) { Take(pawn); wanted.Remove(pawn); inside.Add(pawn); units.UnitsInSpecialState.Add(pawn); }
                    else Fetch(units, pawn, hive);
                }
                else if (stock.Contains(thing)) { one.Resource.SpecialItems.Remove(thing); inside.Add(thing); wanted.Remove(thing); }
            }
            Say("AddFusionProgress", MessageTypeDefOf.PositiveEvent, hive);
        }
        finally
        {
            // What the host's own player has put there stays.
            foreach (var (place, thing) in before) chosen[place] = thing != null && used.Contains(thing) ? null : thing;
            one.Cache(); one.UpdateFusion();
        }
    }

    static bool IsContainer(object? holder) => holder != null && TypeNear(holder, Hive + "CompHiveContainer").IsInstanceOfType(holder);
    static void Take(Pawn pawn) => ((dynamic)pawn.ParentHolder).units.Remove(pawn);

    [Command]
    static void HiveModify(ThingComp modifier, Pawn unit, Def change)
    {
        dynamic one = modifier; var hive = modifier.parent; if (!hive.Spawned) throw Changed;
        dynamic units = HiveUnits(hive.Map); dynamic wish = change; Pawn? before = one.unit;
        one.Cache(); if (!((List<Thing>)one.cachedThings).Contains(unit)) throw Changed;
        try
        {
            one.unit = unit; one.UpdateModification();
            object? about = AccessTools.Method(TypeNear(modifier, Hive + "HCFGameUtility"), "GetUnitComp").Invoke(null, new object[] { unit }); dynamic state = about ?? throw Changed;
            if (!one.modifications.Contains(wish) || !wish.CanShow(one, unit, state) || !wish.CanUnlock(one) || state.WillToDoModifications.Contains(wish) || state.HasModification(wish)) throw Changed;
            if (IsBusy(units, unit)) { Say("UnitIsFusingOrModifying", MessageTypeDefOf.RejectInput); return; }
            dynamic work = NewOf(modifier, Hive + "ModificationProgress");
            work.time = wish.progressTick; work.totalTime = wish.progressTick; work.requiredUnit = unit; work.modificationDef = wish;
            one.Progress.progresses.Add(work); Announce(modifier, "NotifyModification", hive, change);
            if (IsContainer(unit.ParentHolder)) { Take(unit); work.unit = unit; units.UnitsInSpecialState.Add(unit); } else Fetch(units, unit, hive);
            foreach (dynamic cost in wish.resourceCosts) one.Resource.ConsumeResource(cost);
            one.Resource.ConsumeRequiredItems(wish.requiredItems);
            state.WillToDoModifications.Add(wish);
            Say("AddModificationProgress", MessageTypeDefOf.PositiveEvent, hive);
        }
        finally { one.unit = before == unit ? null : before; one.UpdateModification(); }
    }

    [Command]
    static void HivePromote(ThingComp promoter, Pawn target, Def option)
    {
        dynamic one = promoter; var hive = promoter.parent; if (!hive.Spawned) throw Changed;
        dynamic units = HiveUnits(hive.Map); dynamic wish = option; Pawn? before = one.target; var at = one.pos;
        one.Cache(); if (!((List<Thing>)one.cachedThings).Contains(target)) throw Changed;
        try
        {
            one.SetTarget(target);
            if (one.curOption != wish.origin || !wish.Unlocked(target, one).Accepted) throw Changed;
            if (IsBusy(units, target)) { Say("UnitIsFusingOrModifying", MessageTypeDefOf.RejectInput); return; }
            dynamic work = NewOf(promoter, Hive + "PromotionProgress"); work.time = wish.progressTick; work.totalTime = wish.progressTick;
            if (wish.requiredThings is ICollection { Count: > 0 }) one.Resource.ConsumeRequiredItems(wish.requiredThings);
            if (wish.resourceCounts is ICollection { Count: > 0 }) one.Resource.ConsumeResources(wish.resourceCounts);
            work.def = wish; work.pawn = target; one.Progress.progresses.Add(work);
            dynamic? container = one.Container;
            if (container != null && (bool)container.units.Contains(target))
            {
                ((ThingOwner)container.units).TryDrop(target, hive.Position, hive.Map, ThingPlaceMode.Direct, out Thing _);
                target.DeSpawn(); work.inner = target;
            }
            else units.FusionRequirements.Add(target, (Thing)hive);
            Say("AddPromotionProgress", MessageTypeDefOf.PositiveEvent, hive);
        }
        finally { one.SetTarget(before); one.pos = at; }
    }
}
