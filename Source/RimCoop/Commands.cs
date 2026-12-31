using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI.Group;

namespace RimCoop;

/// <summary>A step that the guest asks for by name. With <see cref="Wait"/> the guest needs what comes out before it can go on.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class CommandAttribute : Attribute { public bool Wait; }

/// <summary>
/// What the guest's interface does in a way that is not one call of the game which could be sent as it
/// is: a window full of numbers, a list that is written to directly. The host's half is the method with
/// the attribute; the guest's half is the patch below it.
/// </summary>
internal static partial class Commands
{
    /// <summary>True when this is the guest's copy of the world, where the step itself must not run. It has then been sent, if the player asked for it.</summary>
    static bool Taken(string command, params object?[] args)
    {
        if (!Orders.Catches) return false;
        if (Wanted) Orders.Give(command, args);
        return true;
    }
    static bool Wanted => Orders.Interface && Orders.Muted == 0 && Session.Stage == Stage.Playing;
    static bool Ask(string command, params object?[] args) => Wanted && Orders.Give(command, args) is true;

    /// <summary>Only for the test: what the other player does now.</summary>
    [Command]
    static void Rehearse(string what, Thing? on) => Directed.Rehearse(what, on);

    // ---- areas

    [Command]
    static void SetAreaCells(Area area, List<IntVec3> on, List<IntVec3> off)
    {
        foreach (var cell in on) area[cell] = true;
        foreach (var cell in off) area[cell] = false;
    }

    static readonly Dictionary<Area, Dictionary<IntVec3, bool>> painted = new();

    /// <summary>Copying an area writes every cell of the new one.</summary>
    [HarmonyPatch(typeof(Area), "Set")]
    static class PaintArea
    {
        static bool Prefix(Area __instance, IntVec3 __0, bool __1)
        {
            if (!Orders.Catches) return true;
            if (!Wanted) return false;
            if (!painted.TryGetValue(__instance, out var cells)) painted[__instance] = cells = new();
            cells[__0] = __1;
            return false;
        }
    }

    /// <summary>Sends what has been collected since the last order.</summary>
    internal static void Flush()
    {
        if (painted.Count == 0) return;
        var all = painted.ToList(); painted.Clear();
        if (Session.Stage != Stage.Playing) return;
        foreach (var (area, cells) in all) Orders.Give(nameof(SetAreaCells), area, cells.Where(c => c.Value).Select(c => c.Key).ToList(), cells.Where(c => !c.Value).Select(c => c.Key).ToList());
    }
    internal static void Reset() { painted.Clear(); later = null; }

    // ---- schedules, policies, templates

    [Command]
    static void PasteTimetable(Pawn pawn, List<TimeAssignmentDef> hours) { for (int i = 0; i < 24 && i < hours.Count; i++) pawn.timetable.times[i] = hours[i]; }

    [HarmonyPatch(typeof(PawnColumnWorker_CopyPasteTimetable), "PasteTo")]
    static class PasteHours
    {
        static bool Prefix(Pawn __0) => !Orders.Catches || !Taken(nameof(PasteTimetable), __0, PawnColumnWorker_CopyPasteTimetable.clipboard.ToList());
    }

    [Command(Wait = true)]
    static Policy NewPolicy(int kind) => kind switch
    {
        0 => Current.Game.outfitDatabase.MakeNewOutfit(),
        1 => Current.Game.drugPolicyDatabase.MakeNewDrugPolicy(),
        2 => Current.Game.foodRestrictionDatabase.MakeNewFoodRestriction(),
        _ => Current.Game.readingPolicyDatabase.MakeNewReadingPolicy(),
    };

    /// <summary>What to do once the window has been drawn.</summary>
    static Action? later;
    internal static void AfterDrawing() { if (later is not { } act) return; later = null; act(); }
    /// <summary>The window goes on with the new policy at once. When the host did not make one, it gets one that belongs to nothing, and its old choice back.</summary>
    static T Made<T>(int kind, T blank, Func<T?> chosen, Action<T?> choose) where T : Policy
    {
        if (Wanted && Orders.Give(nameof(NewPolicy), kind) is T made) return made;
        var before = chosen(); later = () => choose(before);
        return blank;
    }

    [HarmonyPatch(typeof(Dialog_ManageApparelPolicies), "CreateNewPolicy")]
    static class NewOutfit { static bool Prefix(Dialog_ManageApparelPolicies __instance, ref ApparelPolicy __result) { if (!Orders.Catches) return true; __result = Made(0, new ApparelPolicy(-1, "-"), () => __instance.SelectedPolicy, p => __instance.SelectedPolicy = p); return false; } }
    [HarmonyPatch(typeof(Dialog_ManageDrugPolicies), "CreateNewPolicy")]
    static class NewDrugs { static bool Prefix(Dialog_ManageDrugPolicies __instance, ref DrugPolicy __result) { if (!Orders.Catches) return true; __result = Made(1, new DrugPolicy(-1, "-"), () => __instance.SelectedPolicy, p => __instance.SelectedPolicy = p); return false; } }
    [HarmonyPatch(typeof(Dialog_ManageFoodPolicies), "CreateNewPolicy")]
    static class NewFood { static bool Prefix(Dialog_ManageFoodPolicies __instance, ref FoodPolicy __result) { if (!Orders.Catches) return true; __result = Made(2, new FoodPolicy(-1, "-"), () => __instance.SelectedPolicy, p => __instance.SelectedPolicy = p); return false; } }
    [HarmonyPatch(typeof(Dialog_ManageReadingPolicies), "CreateNewPolicy")]
    static class NewReading { static bool Prefix(Dialog_ManageReadingPolicies __instance, ref ReadingPolicy __result) { if (!Orders.Catches) return true; __result = Made(3, new ReadingPolicy(-1, "-"), () => __instance.SelectedPolicy, p => __instance.SelectedPolicy = p); return false; } }

    [Command]
    static void DeleteXenogermTemplate(string name) => Current.Game.customXenogermDatabase.customXenogerms.RemoveAll(x => x.name == name);

    [HarmonyPatch(typeof(CustomXenogermDatabase), nameof(CustomXenogermDatabase.Remove))]
    static class ForgetXenogerm { static bool Prefix(CustomXenogerm __0, ref bool __result) { if (!Taken(nameof(DeleteXenogermTemplate), __0.name)) return true; __result = true; return false; } }

    // ---- people in machines

    /// <summary>With somebody inside, the same call kills them, and the game asks before. What the player saw decides which of the two was meant.</summary>
    [Command]
    static void EjectScanner(Building_SubcoreScanner scanner, Pawn? seen)
    {
        if (scanner.Occupant != seen) throw new RemoteHand.Refusal("RimCoop.Changed");
        scanner.EjectContents();
    }

    [HarmonyPatch(typeof(Building_SubcoreScanner), nameof(Building_SubcoreScanner.EjectContents))]
    static class EmptyScanner { static bool Prefix(Building_SubcoreScanner __instance) => !Orders.Catches || !Taken(nameof(EjectScanner), __instance, __instance.Occupant); }

    // ---- genepacks

    [Command]
    static void SetGenepackAutoLoad(Thing bank, bool on)
    {
        if (bank.TryGetComp<CompGenepackContainer>() is not { } container) return;
        container.autoLoad = on; container.leftToLoad.Clear();
    }

    [Command]
    static void SetGenepackLoad(Thing bank, Genepack genepack, bool on)
    {
        if (bank.TryGetComp<CompGenepackContainer>() is not { } container) return;
        if (!on) { genepack.targetContainer = null; container.leftToLoad.Remove(genepack); return; }
        if (container.leftToLoad.Contains(genepack)) return;
        // Somebody else wants it in another bank.
        if (genepack.ParentHolder is CompGenepackContainer || genepack.targetContainer != null && genepack.targetContainer != bank) throw new RemoteHand.Refusal("RimCoop.Changed");
        // The game drops those that have gone elsewhere only when the bank's tab is open.
        container.leftToLoad.RemoveAll(t => t is not Genepack { Destroyed: false, AutoLoad: true } waiting || waiting.MapHeld != bank.Map);
        if (!container.CanLoadMore) { Messages.Message("CanOnlyStoreNumGenepacks".Translate(bank, container.Props.maxCapacity).CapitalizeFirst(), bank, MessageTypeDefOf.RejectInput, historical: false); return; }
        genepack.targetContainer = bank; container.leftToLoad.Add(genepack);
    }

    [HarmonyPatch(typeof(ITab_ContentsGenepackHolder), "DoItemsLists")]
    static class GenepackAutoLoad
    {
        static void Prefix(ITab_ContentsGenepackHolder __instance, out (bool, List<Thing>?) __state) => __state = Orders.Catches ? (__instance.ContainerThing.autoLoad, __instance.ContainerThing.leftToLoad.ToList()) : default;
        static void Postfix(ITab_ContentsGenepackHolder __instance, (bool On, List<Thing>? Waiting) __state)
        {
            var container = __instance.ContainerThing; if (__state.Waiting == null || container.autoLoad == __state.On) return;
            bool on = container.autoLoad; container.autoLoad = __state.On; container.leftToLoad = __state.Waiting;
            Taken(nameof(SetGenepackAutoLoad), container.parent, on);
        }
    }

    [HarmonyPatch(typeof(ITab_ContentsGenepackHolder), "DoRow")]
    static class GenepackLoad
    {
        static void Prefix(Genepack __0, CompGenepackContainer __1, out (bool, Thing?) __state) => __state = (__1.leftToLoad.Contains(__0), __0.targetContainer);
        static void Postfix(Genepack __0, CompGenepackContainer __1, (bool Waiting, Thing? Target) __state)
        {
            if (!Orders.Catches) return;
            bool now = __1.leftToLoad.Contains(__0); if (now == __state.Waiting) return;
            if (now) __1.leftToLoad.Remove(__0); else __1.leftToLoad.Add(__0);
            __0.targetContainer = __state.Target;
            Taken(nameof(SetGenepackLoad), __1.parent, __0, now);
        }
    }

    // ---- letters and quests

    /// <param name="trait">Which of the traits on offer; -1 for the choice "no trait", -2 when there was none to choose.</param>
    [Command]
    static void ChooseGrowth(ChoiceLetter_GrowthMoment letter, List<SkillDef> skills, int trait)
    {
        if (letter.choiceMade || letter.ArchiveView) return;
        letter.MakeChoices(skills, trait == -1 ? ChoiceLetter_GrowthMoment.NoTrait : trait >= 0 && letter.traitChoices != null && trait < letter.traitChoices.Count ? letter.traitChoices[trait] : null);
    }

    /// <summary>The letter may have been loaded again since the window was opened, with new objects for the same traits.</summary>
    static int Offered(ChoiceLetter_GrowthMoment letter, Trait trait) => letter.traitChoices?.FindIndex(t => t.def == trait.def && t.Degree == trait.Degree) is >= 0 and var index ? index : -2;

    [HarmonyPatch(typeof(ChoiceLetter_GrowthMoment), nameof(ChoiceLetter_GrowthMoment.MakeChoices))]
    static class Grow
    {
        static bool Prefix(ChoiceLetter_GrowthMoment __instance, List<SkillDef>? __0, Trait? __1)
        {
            if (!Taken(nameof(ChooseGrowth), __instance, __0 ?? new List<SkillDef>(), __1 == null ? -2 : __1 == ChoiceLetter_GrowthMoment.NoTrait ? -1 : Offered(__instance, __1))) return true;
            // So that the window does not offer the choice again before the letter comes back.
            __instance.choiceMade = true;
            return false;
        }
    }

    [Command]
    static void ChooseReward(QuestPart_Choice part, int index, int of)
    {
        if (part.choices.Count != of || index < 0 || index >= of) throw new RemoteHand.Refusal("RimCoop.Changed");
        part.Choose(part.choices[index]);
    }

    [HarmonyPatch(typeof(QuestPart_Choice), nameof(QuestPart_Choice.Choose))]
    static class Reward { static bool Prefix(QuestPart_Choice __instance, QuestPart_Choice.Choice __0) => !Orders.Catches || !Taken(nameof(ChooseReward), __instance, __instance.choices.IndexOf(__0), __instance.choices.Count); }

    // ---- designations

    [Command]
    static void Unmark(Map map, DesignationDef def, LocalTargetInfo at)
    {
        var marks = map.designationManager; var mark = at.HasThing ? marks.DesignationOn(at.Thing, def) : marks.DesignationAt(at.Cell, def);
        if (mark != null) marks.RemoveDesignation(mark);
    }

    [HarmonyPatch(typeof(DesignationManager), nameof(DesignationManager.RemoveDesignation))]
    static class RemoveMark { static bool Prefix(DesignationManager __instance, Designation __0) => !Orders.Catches || !Taken(nameof(Unmark), __instance.map, __0.def, __0.target); }

    static bool RemovesAll(FloatMenuOption option) => option.action?.Target is Designator;

    /// <summary>The two entries in the menu of a designator's button that cover the whole map.</summary>
    [Command]
    static void DesignateFromMenu(Designator designator, bool removeAll) => designator.RightClickFloatMenuOptions.FirstOrDefault(o => FromDesignator(o) && RemovesAll(o) == removeAll)?.action();

    static bool FromDesignator(FloatMenuOption option) => option.action?.Method.DeclaringType is { } type && (type == typeof(Designator) || type.DeclaringType == typeof(Designator));

    [HarmonyPatch(typeof(Designator), nameof(Designator.RightClickFloatMenuOptions), MethodType.Getter)]
    static class DesignatorMenu
    {
        static void Postfix(Designator __instance, ref IEnumerable<FloatMenuOption> __result) { if (Orders.Catches) __result = Sending(__instance, __result); }
        static IEnumerable<FloatMenuOption> Sending(Designator designator, IEnumerable<FloatMenuOption> options)
        {
            foreach (var option in options)
            {
                // All marks on the map at this moment, which the host would look for in vain once they are gone.
                designator.tmpAllDesignations.Clear();
                if (FromDesignator(option)) { bool removes = RemovesAll(option); option.action = () => Taken(nameof(DesignateFromMenu), designator, removes); }
                yield return option;
            }
        }
    }

    [Command]
    static void AddPlantCell(Thing item, IntVec3 cell)
    {
        if (item.TryGetComp<CompPlantable>() is { } plantable && !plantable.plantCells.Contains(cell) && plantable.CanPlantAt(cell, item.MapHeld).Accepted) plantable.plantCells.Add(cell);
    }

    [HarmonyPatch]
    static class PlantHere
    {
        static readonly string[] names = { "RimWorld.CompPlantable::<BeginTargeting>b__9_0(LocalTargetInfo)", "RimWorld.CompPlantable+<>c__DisplayClass9_0::<BeginTargeting>b__3()" };
        static IEnumerable<MethodBase> TargetMethods() => names.Select(n => Orders.Parse(n) ?? throw new MissingMethodException(n));
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var add = AccessTools.Method(typeof(List<IntVec3>), nameof(List<IntVec3>.Add)); int found = 0;
            foreach (var step in code) { if (step.Calls(add)) { step.opcode = OpCodes.Call; step.operand = AccessTools.Method(typeof(PlantHere), nameof(Add)); found++; } yield return step; }
            if (found != 1) RimCoopMod.Complain("planting cannot be sent");
        }
        static void Add(List<IntVec3> cells, IntVec3 cell)
        {
            if (!Orders.Catches) { cells.Add(cell); return; }
            var item = Find.Selector.SelectedObjectsListForReading.OfType<Thing>().Concat(Find.CurrentMap.listerThings.AllThings).FirstOrDefault(t => ReferenceEquals(t.TryGetComp<CompPlantable>()?.plantCells, cells));
            if (item != null) Taken(nameof(AddPlantCell), item, cell);
        }
    }

    [Command]
    static void SetTargetable(Thing item, Thing? target) { if (item.TryGetComp<CompTargetable>() is { } targetable) targetable.selectedTarget = target; }

    /// <summary>The item remembers its target, and the job that is ordered next looks there.</summary>
    [HarmonyPatch(typeof(CompTargetable), nameof(CompTargetable.OrderForceTarget))]
    static class AimItem { static void Prefix(CompTargetable __instance, LocalTargetInfo __0) { if (Orders.Catches) Taken(nameof(SetTargetable), __instance.parent, __0.Thing); } }

    // ---- caravans, pods and gates

    static (List<List<Thing>>, List<int>) Chosen(List<TransferableOneWay> all, bool reform = false)
    {
        // Those who stay behind as well: the game asks whether somebody does. And, when a caravan is reformed, what is to be taken out of the bags.
        var chosen = all.Where(t => t.HasAnyThing && (t.CountToTransfer > 0 || t.AnyThing is Pawn || reform && t.things.Any(x => x.ParentHolder is Pawn_InventoryTracker))).ToList();
        return (chosen.Select(t => t.things.ToList()).ToList(), chosen.Select(t => t.CountToTransfer).ToList());
    }

    static List<TransferableOneWay> Rebuilt(List<List<Thing>> things, List<int> counts)
    {
        var all = new List<TransferableOneWay>();
        for (int i = 0; i < things.Count; i++)
        {
            var one = new TransferableOneWay(); one.things.AddRange(things[i].Where(t => t is { Destroyed: false }));
            if (one.things.Count == 0 && counts[i] == 0) continue;
            if (one.things.Count == 0) throw new RemoteHand.Refusal("RimCoop.Changed");
            one.ForceTo(one.ClampAmount(counts[i])); all.Add(one);
        }
        return all;
    }

    // Several players can have the same window open. The game trusts it, because nobody else is there to change anything:
    // with somebody who has left already it would make a caravan without people and lose what they carry.
    static bool Old(Dialog_FormCaravan d) => !Find.Maps.Contains(d.map) || d.transferables.Any(t => t.CountToTransfer > 0 && t.things.Any(x => x.MapHeld != d.map || x is Pawn pawn && Leaves(pawn)));
    /// <summary>Is getting ready to leave already, and would be taken away from those. The game does not offer them either.</summary>
    static bool Leaves(Pawn pawn) => pawn.GetLord() is { LordJob: not LordJob_VoluntarilyJoinable } lord && !lord.LordJob.IsCaravanSendable;
    static bool Old(Dialog_SplitCaravan d) => !d.caravan.Spawned || d.transferables.Any(t => t.things.Any(x => x is Pawn pawn ? !d.caravan.ContainsPawn(pawn) : t.CountToTransfer > 0 && CaravanInventoryUtility.GetOwnerOf(d.caravan, x) == null));
    static void Renew(Dialog_FormCaravan d) { if (Find.Maps.Contains(d.map)) d.CalculateAndRecacheTransferables(); else d.Close(doCloseSound: false); }
    static void Renew(Dialog_SplitCaravan d) { if (d.caravan.Spawned) d.CalculateAndRecacheTransferables(); else d.Close(doCloseSound: false); }

    /// <returns>Whether the window has to be looked through again first.</returns>
    static bool TooLate(bool old, Action renew)
    {
        if (!old || Session.Stage is not (Stage.HostPlaying or Stage.Playing)) return false;
        if (RemoteHand.Active) throw new RemoteHand.Refusal("RimCoop.Changed");
        renew(); Messages.Message("RimCoop.Changed".Translate(), MessageTypeDefOf.RejectInput, historical: false); return true;
    }

    /// <summary>The host's own windows, after a guest has sent people away.</summary>
    static bool Gone(bool done)
    {
        if (!done) return false;
        foreach (var window in Find.WindowStack.Windows.ToList())
            if (window is Dialog_FormCaravan form && Old(form)) Renew(form); else if (window is Dialog_SplitCaravan split && Old(split)) Renew(split);
        return true;
    }

    [Command(Wait = true)]
    static bool FormCaravan(Map map, List<List<Thing>> things, List<int> counts, PlanetTile start, PlanetTile destination, IntVec3 meeting) =>
        new Dialog_FormCaravan(map, designatedMeetingPoint: meeting) { transferables = Rebuilt(things, counts), startingTile = start, destinationTile = destination }.TryFormAndSendCaravan() is var done && Gone(done);

    [Command(Wait = true)]
    static bool ReformCaravan(Map map, List<List<Thing>> things, List<int> counts, PlanetTile destination, bool leaving) =>
        new Dialog_FormCaravan(map, reform: true, mapAboutToBeRemoved: leaving) { transferables = Rebuilt(things, counts), destinationTile = destination }.TryReformCaravan() is var done && Gone(done);

    [HarmonyPatch(typeof(Dialog_FormCaravan), "TryFormAndSendCaravan")]
    static class SendCaravan
    {
        static bool Prefix(Dialog_FormCaravan __instance, ref bool __result)
        {
            var d = __instance; if (TooLate(Old(d), () => Renew(d))) return __result = false;
            if (!Orders.Catches) return true;
            var (things, counts) = Chosen(d.transferables);
            __result = d.CheckForErrors(TransferableUtility.GetPawnsFromTransferables(d.transferables)) && Ask(nameof(FormCaravan), d.map, things, counts, d.startingTile, d.destinationTile, d.designatedMeetingPoint);
            return false;
        }
    }

    [HarmonyPatch(typeof(Dialog_FormCaravan), "TryReformCaravan")]
    static class SendReform
    {
        static bool Prefix(Dialog_FormCaravan __instance, ref bool __result)
        {
            var d = __instance; if (TooLate(Old(d), () => Renew(d))) return __result = false;
            if (!Orders.Catches) return true;
            var (things, counts) = Chosen(d.transferables, reform: true);
            __result = d.CheckForErrors(TransferableUtility.GetPawnsFromTransferables(d.transferables)) && Ask(nameof(ReformCaravan), d.map, things, counts, d.destinationTile, d.mapAboutToBeRemoved);
            return false;
        }
    }

    [Command(Wait = true)]
    static bool SplitCaravan(Caravan caravan, List<List<Thing>> things, List<int> counts) => new Dialog_SplitCaravan(caravan) { transferables = Rebuilt(things, counts) }.TrySplitCaravan() is var done && Gone(done);

    [HarmonyPatch(typeof(Dialog_SplitCaravan), "TrySplitCaravan")]
    static class SendSplit
    {
        static bool Prefix(Dialog_SplitCaravan __instance, ref bool __result)
        {
            var d = __instance; if (TooLate(Old(d), () => Renew(d))) return __result = false;
            if (!Orders.Catches) return true;
            var (things, counts) = Chosen(d.transferables);
            __result = d.CheckForErrors(TransferableUtility.GetPawnsFromTransferables(d.transferables)) && Ask(nameof(SplitCaravan), d.caravan, things, counts);
            return false;
        }
    }

    /// <summary>Those that showed what was being loaded when they were opened. In all others a loading that has begun since is somebody else's, and accepting would call it off.</summary>
    static readonly ConditionalWeakTable<Window, object> loading = new();
    internal static bool Began(Window window) => loading.TryGetValue(window, out _);
    static bool Loads(List<CompTransporter> pods) => pods.Any(p => p.LoadingInProgressOrReadyToLaunch);

    /// <summary>The game offers nobody who is getting ready to leave in some other way, but the window can be older than that.</summary>
    static bool Promised(List<TransferableOneWay> all, Predicate<LordJob> here) => TransferableUtility.GetPawnsFromTransferables(all).Exists(p => Leaves(p) && !here(p.GetLord().LordJob));

    static readonly ConditionalWeakTable<Thing, object> accepted = new();
    /// <summary>The order was given before the window there could be closed.</summary>
    static bool JustTaken(Thing target) => accepted.TryGetValue(target, out var last) && ((long At, Guest? By))last is var (at, by) && by != RemoteHand.Who && Stopwatch.GetElapsedTime(at).TotalSeconds < 3;

    /// <summary>On the host. The same window of the others shows a list that is no longer the right one, and accepting it would undo this one.</summary>
    static void Accepted(List<Thing> what, Window own)
    {
        if (Session.Stage != Stage.HostPlaying) return;
        foreach (var one in what) accepted.AddOrUpdate(one, (Stopwatch.GetTimestamp(), RemoteHand.Who));
        ThingSync.Hurry(what, false); PartSync.Hurry(what, false);
        Screens.ForHost = true; try { CloseLoading(what, own); } finally { Screens.ForHost = false; }
        foreach (var guest in Session.Guests) if (guest != RemoteHand.Who && guest.HasWorld) Screens.Tell(guest, "LoadingChanged", what);
    }

    internal static void CloseLoading(List<Thing> what, Window? own = null)
    {
        foreach (var window in Find.WindowStack.Windows.ToList())
        {
            if (window == own || !(window is Dialog_LoadTransporters load && load.transporters.Exists(t => what.Contains(t.parent)) || window is Dialog_EnterPortal enter && what.Contains(enter.portal))) continue;
            window.Close(doCloseSound: false); Messages.Message("RimCoop.Changed".Translate(), MessageTypeDefOf.RejectInput, historical: false);
        }
    }

    [HarmonyPatch(typeof(Dialog_LoadTransporters), nameof(Dialog_LoadTransporters.PostOpen))]
    static class LoadingOpened { static void Prefix(Dialog_LoadTransporters __instance) { if (Loads(__instance.transporters)) loading.AddOrUpdate(__instance, true); } }
    [HarmonyPatch(typeof(Dialog_EnterPortal), nameof(Dialog_EnterPortal.PostOpen))]
    static class EnteringOpened { static void Prefix(Dialog_EnterPortal __instance) { if (__instance.portal.LoadInProgress) loading.AddOrUpdate(__instance, true); } }

    [Command(Wait = true)]
    static bool LoadTransporters(Map map, List<Thing> pods, List<List<Thing>> things, List<int> counts, bool goesOn)
    {
        // Launched, or called off, while the window was open.
        if (pods.Exists(p => !p.Spawned || p.Map != map)) throw new RemoteHand.Refusal("RimCoop.Changed");
        var all = pods.Select(p => p.TryGetComp<CompTransporter>()).ToList(); if (goesOn != Loads(all) || pods.Exists(JustTaken)) throw new RemoteHand.Refusal("RimCoop.Changed");
        return new Dialog_LoadTransporters(map, all) { transferables = Rebuilt(things, counts) }.TryAccept();
    }

    [HarmonyPatch(typeof(Dialog_LoadTransporters), "TryAccept")]
    static class SendLoading
    {
        static void Postfix(Dialog_LoadTransporters __instance, bool __result) { if (__result) Accepted(__instance.transporters.Select(t => (Thing)t.parent).ToList(), __instance); }

        static bool Prefix(Dialog_LoadTransporters __instance, ref bool __result)
        {
            var d = __instance; bool taken = Promised(d.transferables, j => j is LordJob_LoadAndEnterTransporters l && l.transportersGroup == d.transporters[0].groupID);
            if (TooLate(taken || !RemoteHand.Active && !Began(d) && Loads(d.transporters), () => d.Close(doCloseSound: false))) return __result = false;
            if (!Orders.Catches) return true;
            var (things, counts) = Chosen(d.transferables);
            __result = d.CheckForErrors(TransferableUtility.GetPawnsFromTransferables(d.transferables)) && Ask(nameof(LoadTransporters), d.map, d.transporters.Select(t => (Thing)t.parent).ToList(), things, counts, Began(d));
            return false;
        }
    }

    [Command(Wait = true)]
    static bool EnterPortal(MapPortal portal, List<List<Thing>> things, List<int> counts, bool goesOn)
    {
        if (!goesOn && portal.LoadInProgress || JustTaken(portal)) throw new RemoteHand.Refusal("RimCoop.Changed");
        var rows = Rebuilt(things, counts);
        if (rows.Exists(t => t.CountToTransfer > 0 && t.things.Exists(x => x is Pawn && x.MapHeld != portal.Map))) throw new RemoteHand.Refusal("RimCoop.Changed");
        return new Dialog_EnterPortal(portal) { transferables = rows }.TryAccept();
    }

    [HarmonyPatch(typeof(Dialog_EnterPortal), "TryAccept")]
    static class SendEntering
    {
        static void Postfix(Dialog_EnterPortal __instance, bool __result) { if (__result) Accepted(new List<Thing> { __instance.portal }, __instance); }

        static bool Prefix(Dialog_EnterPortal __instance, ref bool __result)
        {
            var d = __instance; bool taken = Promised(d.transferables, j => j is LordJob_LoadAndEnterPortal l && l.portal == d.portal);
            if (TooLate(taken || !RemoteHand.Active && !Began(d) && d.portal.LoadInProgress, () => d.Close(doCloseSound: false))) return __result = false;
            if (!Orders.Catches) return true;
            var (things, counts) = Chosen(d.transferables);
            __result = Ask(nameof(EnterPortal), d.portal, things, counts, Began(d));
            return false;
        }
    }

    /// <summary>The window changes the numbers of the running loading itself, so the guest gives it copies.</summary>
    [HarmonyPatch(typeof(Dialog_EnterPortal), "CalculateAndRecacheTransferables")]
    static class CopyPortalLoad
    {
        static void Prefix(Dialog_EnterPortal __instance, out List<TransferableOneWay>? __state)
        {
            __state = Orders.Catches ? __instance.portal.leftToLoad : null; if (__state == null) return;
            __instance.portal.leftToLoad = __state.Select(t => { var copy = new TransferableOneWay(); copy.things.AddRange(t.things); copy.ForceTo(t.CountToTransfer); return copy; }).ToList();
        }
        static void Finalizer(Dialog_EnterPortal __instance, List<TransferableOneWay>? __state) { if (__state != null) __instance.portal.leftToLoad = __state; }
    }

    static WITab_Caravan_Gear Gear(Caravan caravan, Thing item)
    {
        Find.WorldSelector.selected.Clear(); Find.WorldSelector.selected.Add(caravan);
        if (!CaravanInventoryUtility.AllInventoryItems(caravan).Contains(item) && !caravan.PawnsListForReading.Any(p => p.apparel?.WornApparel.Contains(item) == true || p.equipment?.AllEquipmentListForReading.Contains(item) == true)) throw new RemoteHand.Refusal("RimCoop.Changed");
        return new WITab_Caravan_Gear { draggedItem = item };
    }

    [Command] static void EquipCaravanItem(Caravan caravan, Thing item, Pawn pawn) => Gear(caravan, item).TryEquipDraggedItem(pawn);
    [Command] static void StowCaravanItem(Caravan caravan, Thing item) => Gear(caravan, item).MoveDraggedItemToInventory();

    [HarmonyPatch(typeof(WITab_Caravan_Gear), "TryEquipDraggedItem")]
    static class EquipFromTab
    {
        static bool Prefix(WITab_Caravan_Gear __instance, Pawn __0)
        {
            if (!Orders.Catches) return true;
            Taken(nameof(EquipCaravanItem), Find.WorldSelector.SingleSelectedObject as Caravan ?? __0.GetCaravan(), __instance.draggedItem, __0);
            __instance.droppedDraggedItem = false; __instance.draggedItem = null;
            return false;
        }
    }

    [HarmonyPatch(typeof(WITab_Caravan_Gear), "MoveDraggedItemToInventory")]
    static class StowFromTab
    {
        static bool Prefix(WITab_Caravan_Gear __instance)
        {
            if (!Orders.Catches) return true;
            Taken(nameof(StowCaravanItem), Find.WorldSelector.SingleSelectedObject as Caravan, __instance.draggedItem);
            __instance.droppedDraggedItem = false; __instance.draggedItem = null;
            return false;
        }
    }

    // ---- trade

    /// <param name="counts">Bought when positive, sold when negative, as the window counts them.</param>
    /// <param name="silver">What the player is to get for it. The game asks before it sells for less, but only the player who has the window.</param>
    [Command(Wait = true)]
    static bool Trade(object trader, Pawn negotiator, bool gift, List<Thing> things, List<int> counts, int silver)
    {
        if (trader is not ITrader { CanTradeNow: true } seller || negotiator is { Dead: true }) throw new RemoteHand.Refusal("RimCoop.Changed");
        var before = (TradeSession.trader, TradeSession.playerNegotiator, TradeSession.deal, TradeSession.giftMode); bool done = false;
        try
        {
            TradeSession.SetupWith(seller, negotiator, gift); var deal = TradeSession.deal;
            for (int i = 0; i < things.Count; i++)
            {
                var one = deal.AllTradeables.Find(t => t.thingsColony.Contains(things[i]) || t.thingsTrader.Contains(things[i]));
                if (one == null || one.ClampAmount(counts[i]) != counts[i]) throw new RemoteHand.Refusal("RimCoop.Changed");
                one.ForceTo(counts[i]);
            }
            if (!gift)
            {
                deal.UpdateCurrencyCount();
                if (deal.CurrencyTradeable == null || deal.CurrencyTradeable.CountPostDealFor(Transactor.Colony) < 0 || Paid(deal) < silver - 1) throw new RemoteHand.Refusal("RimCoop.Changed");
            }
            if (!deal.TryExecute(out _)) return false;
            negotiator.GetCaravan()?.RecacheInventory();
            done = things.Count > 0; return true;
        }
        finally
        {
            (TradeSession.trader, TradeSession.playerNegotiator, TradeSession.deal, TradeSession.giftMode) = before;
            // The host may be trading too, and is the one to be told about that.
            if (done) { Screens.ForHost = true; try { RenewTrade(); } finally { Screens.ForHost = false; } }
        }
    }

    /// <summary>What the trader pays, and can pay.</summary>
    static int Paid(TradeDeal deal) => Math.Max(0, Math.Min(deal.CurrencyTradeable.CountToTransferToSource, deal.CurrencyTradeable.CountHeldBy(Transactor.Trader)));

    /// <summary>Somebody else has traded. What is on the list here could have changed hands, and nothing in the game looks again.</summary>
    internal static void RenewTrade()
    {
        var own = Find.WindowStack.WindowOfType<Dialog_Trade>(); var other = own == null ? ModHelp.TradeWindow() : null;
        if (TradeSession.deal is not { } deal || own == null && other == null) return;
        var chosen = deal.AllTradeables.Where(t => t.CountToTransfer != 0 && (!t.IsCurrency || TradeSession.giftMode)).Select(t => (Things: t.thingsColony.Concat(t.thingsTrader).ToHashSet(), Count: t.CountToTransfer)).ToList();
        deal.Reset(); own?.SetupPlayerCaravanVariables(); own?.CacheTradeables(); bool less = false;
        // What this player has entered stays, as far as it is still there.
        foreach (var (things, count) in chosen)
        {
            var row = deal.AllTradeables.Find(t => t.thingsColony.Exists(things.Contains) || t.thingsTrader.Exists(things.Contains));
            int now = row?.ClampAmount(count) ?? 0; row?.ForceTo(now); less |= now != count;
        }
        deal.UpdateCurrencyCount(); own?.CountToTransferChanged(); if (other != null) ModHelp.RenewTradeWindow(other);
        if (less) Messages.Message("RimCoop.GoodsChanged".Translate(), MessageTypeDefOf.CautionInput, historical: false);
    }

    [HarmonyPatch(typeof(TradeDeal), nameof(TradeDeal.TryExecute))]
    static class SendTrade
    {
        /// <summary>On the host, whoever has traded: the others may have the same goods on their lists.</summary>
        static void Postfix(bool __result, bool __0)
        {
            // A present that nobody is grateful for does not count as a trade, but the goods are gone.
            if (!__result || !__0 && !TradeSession.giftMode || Session.Stage != Stage.HostPlaying) return;
            // The goods first, and then the word that they are different.
            var stock = new List<object> { TradeSession.trader }; if (TradeSession.trader is Pawn chief && chief.GetLord() is { } lord) stock.AddRange(lord.ownedPawns);
            ThingSync.Hurry(stock, false); PartSync.Hurry(stock, false);
            foreach (var guest in Session.Guests) if (guest != RemoteHand.Who && guest.HasWorld) Screens.Tell(guest, "GoodsChanged");
        }

        static bool Prefix(TradeDeal __instance, ref bool __result, ref bool __0)
        {
            if (!Orders.Catches) return true;
            // Not enough silver: the game only makes the number flash.
            if (!TradeSession.giftMode && (__instance.CurrencyTradeable == null || __instance.CurrencyTradeable.CountPostDealFor(Transactor.Colony) < 0)) return true;
            var chosen = __instance.AllTradeables.Where(t => t.CountToTransfer != 0 && (!t.IsCurrency || TradeSession.giftMode)).ToList();
            __result = Ask(nameof(Trade), TradeSession.trader, TradeSession.playerNegotiator, TradeSession.giftMode, chosen.Select(t => t.FirstThingColony ?? t.FirstThingTrader).ToList(), chosen.Select(t => t.CountToTransfer).ToList(), TradeSession.giftMode ? 0 : Paid(__instance));
            __0 = __result && chosen.Count > 0;
            // Not possible any more: with the old list it would not be the next time either.
            if (!__result) RenewTrade();
            return false;
        }
    }

    [Command(Wait = true)]
    static bool PrepareStock(Settlement settlement) { _ = settlement.trader?.StockListForReading; return true; }

    /// <summary>A settlement makes up its goods when somebody looks at them for the first time.</summary>
    [HarmonyPatch(typeof(Dialog_Trade), MethodType.Constructor, typeof(Pawn), typeof(ITrader), typeof(bool))]
    static class StockFirst { static void Prefix(ITrader __1) { if (Orders.Catches && Wanted && __1 is Settlement { trader: { } tracker } settlement && (tracker.stock == null || tracker.stock.Count == 0)) Orders.Give(nameof(PrepareStock), settlement); } }

    [HarmonyPatch(typeof(Settlement_TraderTracker), "RegenerateStock")]
    static class NoOwnStock { static bool Prefix(Settlement_TraderTracker __instance) { if (!Session.IsReplica) return true; __instance.stock ??= new ThingOwner<Thing>(__instance); return false; } }

    [HarmonyPatch(typeof(Settlement_TraderTracker), nameof(Settlement_TraderTracker.TryDestroyStock))]
    static class KeepStock { static bool Prefix() => !Session.IsReplica; }

    // ---- rituals

    [Command]
    static void BeginRitual(TargetInfo target, Pawn organizer, Precept_Ritual ritual, RitualObligation obligation, RitualRoleAssignments assignments, bool forced, bool visitors, bool animals, bool mechs)
    {
        // All of this before anything is changed: the launch of a grav ship is prepared first and only then found to be on its way already.
        if (target.ThingDestroyed || target.Map == null || Busy(target, assignments) || ritual.behavior.CanStartRitualNow(target, ritual, null, assignments.ForcedRolesForReading) != null
            || !ritual.behavior.CanExecuteOn(target, obligation)) throw new RemoteHand.Refusal("RimCoop.Changed");
        if (ritual.behavior is RitualBehaviorWorker_GravshipLaunch launch) { launch.forceVisitorsToLeave = visitors; launch.boardColonyAnimals = animals; launch.boardColonyMechs = mechs; }
        if (ritual.outcomeEffect is { } outcome && outcome.def.comps != null)
            foreach (var comp in outcome.def.comps) comp.Notify_AssignmentsChanged(assignments, outcome.DataForComp(comp));
        var before = target.Map.lordManager.lords.ToList();
        ritual.behavior.TryExecuteOn(target, organizer, ritual, obligation, assignments, forced);
        RemoteOpen.Mark((target.Map.lordManager.lords.Find(l => !before.Contains(l)) ?? throw new RemoteHand.Refusal("RimCoop.Changed")).LordJob);
    }

    /// <summary>
    /// The window lists those who are free when it is opened. Whoever has gone to another ritual or a caravan since then would be taken
    /// away from there, and that would come to nothing. Only a party may lose its guests, as in the game.
    /// </summary>
    static bool Busy(TargetInfo target, RitualRoleAssignments assignments) => assignments.Participants.Any(p => p.Dead || p.MapHeld != target.Map
        || !assignments.Required(p) && p.GetLord()?.LordJob is { } job && (job is LordJob_Ritual || job is not LordJob_VoluntarilyJoinable));

    [HarmonyPatch]
    static class SendRitual
    {
        static IEnumerable<MethodBase> TargetMethods() => typeof(RitualBehaviorWorker).Assembly.GetTypes().Where(t => typeof(RitualBehaviorWorker).IsAssignableFrom(t))
            .Select(t => AccessTools.DeclaredMethod(t, nameof(RitualBehaviorWorker.TryExecuteOn))).Where(m => m != null);
        static bool Prefix(TargetInfo __0, Pawn __1, Precept_Ritual __2, RitualObligation __3, RitualRoleAssignments __4, bool __5)
        {
            if (Session.Stage == Stage.HostPlaying && !RemoteHand.Active && Busy(__0, __4))
            {
                Messages.Message("RimCoop.Changed".Translate(), MessageTypeDefOf.RejectInput, historical: false); return false;
            }
            if (!Orders.Catches) return true;
            var launch = __2.behavior as RitualBehaviorWorker_GravshipLaunch;
            Taken(nameof(BeginRitual), __0, __1, __2, __3, __4, __5, launch?.forceVisitorsToLeave ?? false, launch?.boardColonyAnimals ?? false, launch?.boardColonyMechs ?? false);
            return false;
        }
    }

    [Command]
    static void BeginPsychicRitual(PsychicRitualDef def, PsychicRitualRoleAssignments assignments)
    {
        if (!Find.PsychicRitualManager.CanInvoke(def, Find.CurrentMap).Accepted || assignments.AllAssignedPawns.Any(p => p.GetLord() != null)) throw new RemoteHand.Refusal("RimCoop.Changed");
        def.MakeNewLord(assignments);
        Find.PsychicRitualManager.RegisterCooldown(def);
    }

    [HarmonyPatch(typeof(PsychicRitualDef), nameof(PsychicRitualDef.MakeNewLord))]
    static class SendPsychicRitual { static bool Prefix(PsychicRitualDef __instance, PsychicRitualRoleAssignments __0) => !Taken(nameof(BeginPsychicRitual), __instance, __0); }

    [HarmonyPatch(typeof(GameComponent_PsychicRitualManager), nameof(GameComponent_PsychicRitualManager.RegisterCooldown))]
    static class NoOwnCooldown { static bool Prefix() => !Orders.Catches; }

    // ---- ideoligion

    [Command]
    static void ReformIdeo(Ideo ideo, string changed)
    {
        if (ideo.development == null || !ideo.development.CanReformNow) throw new RemoteHand.Refusal("RimCoop.Changed");
        if (Fragment.LoadCopy(Encoding.UTF8.GetBytes(changed)) is not Ideo copy) throw new RemoteHand.Refusal("RimCoop.Changed");
        KeepLife(ideo, copy);
        IdeoDevelopmentUtility.ApplyChangesToIdeo(ideo, copy);
    }

    [HarmonyPatch(typeof(IdeoDevelopmentUtility), nameof(IdeoDevelopmentUtility.ApplyChangesToIdeo))]
    static class SendReformation { static bool Prefix(Ideo __0, Ideo __1) => !Orders.Catches || !Taken(nameof(ReformIdeo), __0, Encoding.UTF8.GetString(Fragment.Save(new[] { __1 }))); }

    /// <summary>Who holds a role, which rituals are due and so on is not part of the reform, and the guest knows it only as it was a moment ago.</summary>
    static void KeepLife(Ideo from, Ideo to)
    {
        foreach (var precept in to.PreceptsListForReading)
        {
            var own = from.PreceptsListForReading.Find(p => p.Id == precept.Id && p.GetType() == precept.GetType()); if (own == null) continue;
            if (precept is Precept_Role role) role.active = ((Precept_Role)own).active;
            switch (precept)
            {
                case Precept_RoleSingle single: single.chosenPawn = ((Precept_RoleSingle)own).chosenPawn; break;
                case Precept_RoleMulti many:
                    many.chosenPawns.Clear(); many.chosenPawns.AddRange(((Precept_RoleMulti)own).chosenPawns);
                    many.chosenPawnsCache.Clear(); many.chosenPawnsCache.AddRange(((Precept_RoleMulti)own).chosenPawnsCache);
                    break;
                case Precept_Relic relic: relic.relicGenerated = ((Precept_Relic)own).relicGenerated; relic.generatedRelic = ((Precept_Relic)own).generatedRelic; break;
                case Precept_Ritual ritual:
                    var live = (Precept_Ritual)own;
                    ritual.activeObligations = live.activeObligations; ritual.completedObligations = live.completedObligations;
                    ritual.lastFinishedTick = live.lastFinishedTick; ritual.abilityOnCooldownUntilTick = live.abilityOnCooldownUntilTick;
                    break;
            }
        }
        to.relicsCollected = from.relicsCollected;
        if (to.development == null || from.development == null) return;
        to.development.points = from.development.points; to.development.reformCount = from.development.reformCount; to.development.lastTickRaidingApproved = from.development.lastTickRaidingApproved;
    }

    /// <summary>The copy that a reform works on shares these with the original, which the host would never notice and which would stay when the reform is cancelled.</summary>
    [HarmonyPatch(typeof(IdeoStyleTracker), nameof(IdeoStyleTracker.CopyTo))]
    static class OwnStyles
    {
        static void Postfix(IdeoStyleTracker __0)
        {
            if (!Session.IsReplica) return;
            Own(__0.hairFrequencies); Own(__0.beardFrequencies); Own(__0.tattooFrequencies);
        }
        static void Own<T>(DefMap<T, StyleItemSpawningProperties>? map) where T : Def, new()
        {
            if (map == null) return;
            for (int i = 0; i < map.values.Count; i++) if (map.values[i] is { } one) map.values[i] = new StyleItemSpawningProperties { frequency = one.frequency, gender = one.gender };
        }
    }

    // ---- the grav ship

    [Command]
    static void PlaceGravship(IntVec3 cell, Rot4 rotation)
    {
        var controller = Find.GravshipController; var marker = controller.landingMarker ?? throw new RemoteHand.Refusal("RimCoop.Changed");
        marker.GravshipRotation = rotation; marker.Position = cell;
        if (!marker.Spawned) GenSpawn.Spawn(marker, cell, controller.landingMap);
        marker.Notify_Moved();
        // The host's own tool would turn it back when it is put away.
        controller.MoveDesignator().deselectedRotation = rotation;
    }

    /// <summary>Instead of <see cref="Designator_MoveGravship.DesignateSingleCell"/>, which works with the position of the mouse.</summary>
    internal static void MoveGravship(Designator_MoveGravship designator, IntVec3 at)
    {
        var marker = designator.marker;
        Orders.Give(nameof(PlaceGravship), PrefabUtility.GetRoot(designator.GetSizeRotAdjustedCell(at), marker.gravship.Bounds.Size, marker.GravshipRotation), marker.GravshipRotation);
        designator.deselectedRotation = marker.GravshipRotation;
        Find.DesignatorManager.Deselect();
    }

    [Command]
    static void LandGravship()
    {
        var controller = Find.GravshipController; if (controller.landingMarker is not { Spawned: true } marker) throw new RemoteHand.Refusal("RimCoop.Changed");
        marker.BeginLanding(controller); controller.landingMarker = null;
    }

    [HarmonyPatch(typeof(GravshipLandingMarker), nameof(GravshipLandingMarker.BeginLanding))]
    static class SendLanding { static bool Prefix() => !Taken(nameof(LandGravship)); }

    [Command]
    static void NameGravship(Building_GravEngine engine, string name) { engine.RenamableLabel = name; engine.nameHidden = false; }

    [HarmonyPatch(typeof(Dialog_NamePlayerGravship), "Named")]
    static class SendShipName { static bool Prefix(Dialog_NamePlayerGravship __instance, string __0) => !Orders.Catches || !Taken(nameof(NameGravship), __instance.engine, __0); }

    // ---- windows that both players see

    [Command]
    static void Answer(int window, int page, int option) => SharedDialogs.Answered(window, page, option);
}
