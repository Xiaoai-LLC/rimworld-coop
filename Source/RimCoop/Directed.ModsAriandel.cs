using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimCoop;

/// <summary>Ariandel Library with Milira Imperium, Elite Raid and Oberonia Aurea: what their rules in Lists/upkeep.tsv promise.</summary>
internal static partial class Directed
{
    const string modsAriandelPlot = "AriandelLibrary.CompPeriodicGenerator_Selectable", modsAriandelStill = "AriandelLibrary.CompGenerator_Periodic_WithResources", modsAriandelSpot = "AriandelLibrary.CompShroudRitualSpot",
        modsAriandelHead = "AriandelLibrary.Milira.CompMilianHeadSwitch", modsAriandelShip = "OberoniaAurea.CompCrashedScienceShip", modsAriandelRegulator = "OberoniaAurea.CompCircuitRegulator";
    const string modsAriandelAilment = "AL_StatusAilment_Poison", modsAriandelRepair = "OA_RK_RepairCircuitRegulator";

    static void ModsAriandelPrepare()
    {
        Setup("soil unit", () => Build("Milira_Soilponics", "ax plot"));
        Setup("crystal still", () => Build("MI_Building_PsyChicCrystal", "ax still"));
        Setup("ritual spot", () => Build("AL_RitualSpot", "ax spot"));
        Setup("patient", () => ModsAriandelOne("AxPatient", "ax patient"));
        Setup("milian", () =>
        {
            var chief = ModsAriandelOne("AxChief", "ax chief"); chief.health.AddHediff(HediffDefOf.MechlinkImplant, chief.health.hediffSet.GetBrain());
            var mech = Mark(PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDef.Named("Milian_Mechanoid_PawnI"), Faction.OfPlayer, forceGenerateNewPawn: true)), "ax milian");
            Put(mech, chief.Position, 4); chief.relations.AddDirectRelation(PawnRelationDefOf.Overseer, mech);
        });
        Setup("crashed ship", ModsAriandelCrash);
        Setup("regulator", () =>
        {
            var box = Build("OA_RK_CircuitRegulator", "ax regulator");
            // It plays the generator later on. Whatever stands within six cells connects itself.
            var lamp = ThingMaker.MakeThing(ThingDef.Named("StandingLamp")); lamp.SetFactionDirect(Faction.OfPlayer); GenSpawn.Spawn(Mark(lamp, "ax lamp"), box.Position + new IntVec3(0, 0, -2), map);
        });
        Setup("mechanic", () => ModsAriandelOne("AxMechanic", "ax mechanic", Exists("ax ship") ? Marked<Thing>("ax ship").InteractionCell : null));

        // ---- what the host does during a case

        HostDoes("ax other crop", on => { var unit = ModComp(on!, modsAriandelPlot); ModSet(unit, "currentModeIndex", 4); ModSet(unit, "tickNum", 0); ModSet(unit, "cachedGizmo", null); ModDo(unit, "UpdateSelectableAddonGraphic"); });
        HostDoes("ax feeds", on =>
        {
            var store = ModsAriandelStore(on!);
            foreach (int count in new[] { 50, 10 }) { var crystals = ThingMaker.MakeThing(ThingDef.Named("Milira_SolarCrystal")); crystals.stackCount = count; if (!store.TryAdd(crystals)) throw new Exception("it takes no crystals"); }
            on!.TryGetComp<CompPowerTrader>().PowerOn = true;
        });
        HostDoes("ax empties", on => ModsAriandelStore(on!).ClearAndDestroyContents());
        HostDoes("ax obstructs", on => { var wall = ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel); wall.SetFactionDirect(Faction.OfPlayer); GenSpawn.Spawn(Mark(wall, "ax wall"), on!.Position + new IntVec3(3, 0, 0), on.Map); });
        HostDoes("ax clears", on => on!.Destroy());
        HostDoes("ax poisons", on =>
        {
            var ailments = ModsAriandelPart("StatusAilments"); var ailment = GenDefDatabase.GetDef(ModType("AriandelLibrary.StatusAilmentDef"), modsAriandelAilment);
            var result = ModDo(ailments, "Apply", Activator.CreateInstance(ModType("AriandelLibrary.BuildUpInput"), new object?[] { on, ailment, 400f, null }))!;
            if (!ModGet<bool>(result, "Accepted")) throw new Exception("not poisoned: " + ModGet(result, "Rejection"));
            // Otherwise it is over within seconds at this speed.
            ModDo(ailments, "NotifyStoragePauseChanged", on, true);
        });
        HostDoes("ax cures", on => ModDo(ModsAriandelPart("StatusAilments"), "ClearBuildUp", on, ModGet(ModType("AriandelLibrary.StatusAilmentSelection"), "All")));
        HostDoes("ax first head", on => ModDo(ModComp(on!, modsAriandelHead), "ChangeHead", 0));
        HostDoes("ax elites", _ => { for (int i = 1; i <= 3; i++) ModsAriandelRaider("ax elite " + i); });
        HostDoes("ax elites suffer", on => { var stage = ((Hediff)ModsAriandelStatus((Pawn)on!)!).CurStage; stage.painFactor = 0.55f; stage.statOffsets.Add(new StatModifier { stat = StatDefOf.MoveSpeed, value = 0.7f }); });
        HostDoes("ax elite dies", on => ((Pawn)on!).Kill(null));
        HostDoes("ax elite joins", on => ((Pawn)on!).SetFaction(Faction.OfPlayer));
        HostDoes("ax elite goes", on => on!.Destroy());
        HostDoes("ax ship repairs", on => { var ship = ModComp(on!, modsAriandelShip); ModDo(ship, "MechanicalRepaired", Marked<Pawn>("ax mechanic")); ModSet(ship, "gravitationalCount", 2); });
        HostDoes("ax load", on =>
        {
            var source = Marked<Thing>("ax lamp").TryGetComp<CompPowerTrader>(); if (source.PowerNet == null || source.PowerNet != on!.TryGetComp<CompPower>().PowerNet) throw new Exception("the lamp is not connected to the regulator");
            source.PowerOutput = 5000f; source.PowerOn = true; ModSet(ModComp(on!, modsAriandelRegulator), "ticksRemaining", 0);
        });
        HostDoes("ax wear", on =>
        {
            // Busy with waiting, so that the mechanic does not find this work without being told.
            var mechanic = Marked<Pawn>("ax mechanic"); mechanic.workSettings.SetPriority(WorkTypeDefOf.Construction, 1); mechanic.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Wait, 200000), JobCondition.InterruptForced);
            ModSet(ModComp(on!, modsAriandelRegulator), "curCircuitStability", 0.1f);
        });
    }

    static Pawn ModsAriandelOne(string nick, string mark, IntVec3? at = null)
    {
        Pawn one; int tries = 0; do one = Colonist(); while (one.WorkTypeIsDisabled(WorkTypeDefOf.Construction) && ++tries < 30);
        one.Name = new NameTriple("Coop", nick, "Ariandel"); Put(Mark(one, mark), at, at == null ? 14 : 4); one.workSettings?.DisableAll(); return one;
    }

    static ThingOwner ModsAriandelStore(Thing still) => ((CompThingContainer)ModGet(ModComp(still, modsAriandelStill), "Container")!).innerContainer;
    /// <summary>One of the parts of the library's game component.</summary>
    static object ModsAriandelPart(string name) => ModGet(ModGet(ModType("AriandelLibrary.AriandelLibrary_GameComponent"), "Instance")!, name)!;

    /// <summary>A ship as the quest makes it, but with troubles that are known, and without raids.</summary>
    static void ModsAriandelCrash()
    {
        const string shape = "OberoniaAurea.ScienceShipRecord";
        object One(string kind, int value) => Enum.ToObject(ModType(shape + "+" + kind), value);
        var ship = ModComp(Build("OARK_CrashedScienceShip", "ax ship"), modsAriandelShip);
        var about = Activator.CreateInstance(ModType(shape), new object[] { "Coop", One("ShipType", 0), One("EnvirAffectType", 0) })!;
        ModDo(about, "AddTrouble", One("TroubleType", 1)); ModDo(about, "AddTrouble", One("TroubleType", 4)); ModSet(ship, "shipRecord", about);
        ModSet(ship, "mechanicalCount", 5); ModSet(ship, "gravitationalCount", 3); ModSet(ship, "mainGravIndex", 3); ModSet(ship, "subGravIndex", 3);
        ModSet(ship, "ticksToNextRaid", 100000000); ModSet(ship, "extaRaidRemaining", 0);
    }

    /// <summary>Somebody of no faction, whom the mod lets stay an elite, and who does not get away.</summary>
    static void ModsAriandelRaider(string mark)
    {
        var raider = Put(Mark(PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.WildMan, null, forceGenerateNewPawn: true)), mark)); raider.stances.stunner.StunFor(200000, null, addBattleLog: false);
        var level = Activator.CreateInstance(ModType("EliteRaid.EliteLevel"), new object[] { 6, 1.5f, 1.2f, 1.5f, 3, false })!;
        // The talents are drawn by lot.
        foreach (var talent in level.GetType().GetFields().Where(f => f.FieldType == typeof(bool))) talent.SetValue(level, talent.Name is "armorEnhance" or "consciousnessEnhance");
        var tools = ModType("EliteRaid.PowerupUtility"); var status = ModDo(tools, "SetPowerupHediff", raider, 1, true) ?? throw new Exception("no elite");
        if (ModDo(tools, "TrySetStatModifierToHediff", status, level) is not true) throw new Exception("the elite has no level");
    }

    // ---- guest

    static string ModsAriandelMode(int mode, string what) => ModGet(((IList)ModGet(ModGet(ModComp(Marked<Thing>("ax plot"), modsAriandelPlot), "Props")!, "modes")!)[mode]!, what)!.ToString()!;
    /// <summary>The value, the button and the picture. Looking at the buttons makes the unit remember the one of now.</summary>
    static bool ModsAriandelGrows(int mode)
    {
        var plot = Marked<Thing>("ax plot"); var unit = ModComp(plot, modsAriandelPlot); _ = Gizmos(plot).ToList();
        return ModGet<int>(unit, "currentModeIndex") == mode && (ModGet(unit, "cachedGizmo") as Command)?.defaultLabel == ModsAriandelMode(mode, "LabelCap") && (ModGet(unit, "cachedSelectableAddonGraphic") as Graphic)?.path == ModsAriandelMode(mode, "addonSelectableTexPath");
    }
    static void ModsAriandelReplant(int mode)
    {
        var unit = ModComp(Marked<Thing>("ax plot"), modsAriandelPlot); ModSet(unit, "currentModeIndex", mode); ModSet(unit, "cachedGizmo", null); ModDo(unit, "UpdateSelectableAddonGraphic");
        if (!ModsAriandelGrows(mode)) throw new Exception("the unit does not show crop " + mode);
    }
    /// <summary>The labels of the crops can contain each other.</summary>
    static void ModsAriandelPick(string label)
    {
        var menu = Open<FloatMenu>(); var one = menu.options.Find(o => o.Label == label) ?? throw new Exception($"the menu has no '{label}', only: {string.Join(" | ", menu.options.Select(o => o.Label))}");
        one.Chosen(false, menu); menu.Close(doCloseSound: false);
    }

    static bool ModsAriandelIdle => ModGet<bool>(ModComp(Marked<Thing>("ax still"), modsAriandelStill), "isIdleCached");
    static bool ModsAriandelFree
    {
        get { var spot = ModComp(Marked<Thing>("ax spot"), modsAriandelSpot); return ((ICollection)ModGet(spot, "obstructingThings")!).Count == 0 && ((AcceptanceReport)ModDo(spot, "CanUseNow")!).Accepted; }
    }

    static float ModsAriandelPoison()
    {
        var one = ((IEnumerable)ModDo(ModsAriandelPart("StatusAilments"), "Observe", Marked<Pawn>("ax patient"))!).Cast<object>().FirstOrDefault(o => ((Def)ModGet(o, "Definition")!).defName == modsAriandelAilment);
        return one == null ? 0f : ModGet<float>(one, "BuildUp");
    }
    /// <summary>While this is false, nobody has a bar for psionic skills.</summary>
    static bool ModsAriandelBars => ModGet<bool>(ModsAriandelPart("SkillHotbars"), "ready");

    static List<string> ModsAriandelHeads => (List<string>)ModGet(ModGet(ModComp(Marked<Pawn>("ax milian"), modsAriandelHead), "Props")!, "headGraphicPaths")!;
    static bool ModsAriandelWears(int head)
    {
        var milian = Marked<Pawn>("ax milian"); string path = ModsAriandelHeads[head];
        return ModGet<int>(ModComp(milian, modsAriandelHead), "headIndex") == head && SeenNodes(milian).Where(n => n.GetType().Name == "PawnRenderNode_MilianHead").SelectMany(n => n.Graphics).Any(g => g?.path == path);
    }
    static void ModsAriandelPutHead(int head)
    {
        var milian = Marked<Pawn>("ax milian"); var part = ModComp(milian, modsAriandelHead); ModSet(part, "headIndex", head); ModSet(part, "selectedHeadPath", ModsAriandelHeads[head]); milian.Drawer.renderer.renderTree.SetDirty();
        if (!ModsAriandelWears(head)) throw new Exception("the milian does not show head " + head);
    }

    static Hediff? ModsAriandelStatus(Pawn pawn) => pawn.health.hediffSet.hediffs.Find(ModType("EliteRaid.CR_Powerup").IsInstanceOfType);
    /// <summary>How much bigger somebody is as an elite. By number, because a body can hold another object for the same person.</summary>
    static float ModsAriandelGrown(int id)
    {
        foreach (DictionaryEntry one in (IDictionary)ModGet(ModType("EliteRaid.Pawn_BodySize_Patch"), "customBodySizeOffsets")!) if (((Pawn)one.Key).thingIDNumber == id) return (float)one.Value!;
        return 0f;
    }
    static float ModsAriandelPain(string mark) => ((Hediff)ModsAriandelStatus(Marked<Pawn>(mark))!).CurStage.painFactor;
    static bool ModsAriandelElite(string mark)
    {
        var pawn = Marked<Pawn>(mark);
        return ModsAriandelStatus(pawn) is { } status && !status.Label.NullOrEmpty() && status.CurStage is { statOffsets.Count: > 0, statFactors.Count: > 0, capMods.Count: > 0 } && ModsAriandelGrown(pawn.thingIDNumber) is > 0.4f and < 0.6f;
    }
    static Case ModsAriandelNoMore(string order, string mark, string play, Func<bool> seen)
    {
        int id = -1;
        return new(order, () => { var one = Marked<Pawn>(mark); id = one.thingIDNumber; if (ModsAriandelGrown(id) == 0f) throw new Exception(mark + " has never been bigger here"); Meanwhile(play, one); }, () =>
        {
            if (!seen()) throw new Exception("it is as it was"); if (ModsAriandelGrown(id) == 0f) return true;
            var pawn = Known.Thing(id) as Pawn; throw new Exception($"still bigger: {(pawn == null ? "nobody" : $"spawned {pawn.Spawned}, destroyed {pawn.Destroyed}, held by {pawn.ParentHolder}, of the world {Find.WorldPawns.Contains(pawn)}, elite {ModsAriandelStatus(pawn) != null}")}, {((IDictionary)ModGet(ModType("EliteRaid.Pawn_BodySize_Patch"), "customBodySizeOffsets")!).Keys.Cast<Pawn>().Count(p => p.thingIDNumber == id)} listed, {(pawn != null && ((IDictionary)ModGet(ModType("EliteRaid.Pawn_BodySize_Patch"), "customBodySizeOffsets")!).Contains(pawn) ? "the same" : "another one")}");
        }, 12);
    }

    static (int Mechanical, int Gravitational) ModsAriandelTroubles
    {
        get { var ship = ModComp(Marked<Thing>("ax ship"), modsAriandelShip); return (ModGet<int>(ship, "mechanicalCount"), ModGet<int>(ship, "gravitationalCount")); }
    }

    static object ModsAriandelBox => ModComp(Marked<Thing>("ax regulator"), modsAriandelRegulator);
    /// <summary>The slider is only there while the regulator alone is selected.</summary>
    static Gizmo ModsAriandelSlider()
    {
        var box = Marked<Thing>("ax regulator"); Select(box); return Gizmos(box).FirstOrDefault(g => g.GetType().Name == "Gizmo_CircuitRegulator") ?? throw new Exception("the regulator has no slider");
    }

    static bool modsAriandelHooked, modsAriandelPress;
    static void ModsAriandelPressed(Rect __0, ref bool __result) { if (modsAriandelPress && __0.width == 24f) { modsAriandelPress = false; __result = true; } }
    /// <summary>The switch for repairs is a picture in the corner of the slider. It is drawn, and answers that it has been pressed.</summary>
    static void ModsAriandelSwitch()
    {
        if (!modsAriandelHooked) { modsAriandelHooked = true; new Harmony("rimcoop.directed.ariandel").Patch(AccessTools.Method(typeof(Widgets), nameof(Widgets.ButtonInvisible)), postfix: new HarmonyMethod(typeof(Directed), nameof(ModsAriandelPressed))); }
        var slider = ModsAriandelSlider(); bool pressed; modsAriandelPress = true;
        try { PeopleDraw(() => slider.GizmoOnGUI(new Vector2(10f, 200f), 500f, default), false); } finally { pressed = !modsAriandelPress; modsAriandelPress = false; }
        if (!pressed) throw new Exception("the switch has not been drawn");
    }

    static IEnumerable<Case> ModsAriandelCases()
    {
        // Where the guest's own click changes something here at once, it is taken back: what counts is what comes from the host.

        // ---- Ariandel Library and Milira Imperium
        yield return new(modsAriandelPlot + "+<>c__DisplayClass20_0::<CompGetGizmosExtra>b__1",
            () => { if (!ModsAriandelGrows(0)) throw new Exception("it does not begin with the first crop"); Click(Marked<Thing>("ax plot"), modsAriandelPlot + ".<CompGetGizmosExtra>b__20_0"); ModsAriandelPick(ModsAriandelMode(2, "LabelCap")); },
            Then(() => sent.Count > 0, Once(() => ModsAriandelReplant(0)), () => ModsAriandelGrows(2)), 10);
        yield return new("host: another crop is chosen", () => { ModsAriandelReplant(2); Select(Marked<Thing>("ax plot")); Meanwhile("ax other crop", Marked<Thing>("ax plot")); }, () => ModsAriandelGrows(4), 10);

        yield return new(modsAriandelStill + "::<CompGetGizmosExtra>b__10_1", () =>
        {
            var still = Marked<Thing>("ax still"); if (!ModGet<bool>(ModComp(still, modsAriandelStill), "allowResourceFilling")) throw new Exception("filling is not allowed from the beginning");
            Click(still, modsAriandelStill + ".<CompGetGizmosExtra>b__10_1");
        }, () => !ModGet<bool>(ModComp(Marked<Thing>("ax still"), modsAriandelStill), "allowResourceFilling"), 8);
        yield return new("host: the still gets what it needs and works", () => { if (!ModsAriandelIdle) throw new Exception("it works already"); Select(Marked<Thing>("ax still")); Meanwhile("ax feeds", Marked<Thing>("ax still")); }, () => !ModsAriandelIdle, 10);
        yield return new("host: the still has nothing left", () => { if (ModsAriandelIdle) throw new Exception("it does not work"); Meanwhile("ax empties", Marked<Thing>("ax still")); }, () => ModsAriandelIdle, 10);

        yield return new("host: a wall next to the ritual spot", () => { if (!ModsAriandelFree) throw new Exception("something is there already"); Meanwhile("ax obstructs", Marked<Thing>("ax spot")); }, () => Exists("ax wall") && !ModsAriandelFree, 8);
        yield return new("host: the wall is gone again", () => { if (ModsAriandelFree) throw new Exception("nothing is there"); Meanwhile("ax clears", Marked<Thing>("ax wall")); }, () => ModsAriandelFree, 8);

        yield return new("host: poison builds up in somebody", () => { if (ModsAriandelPoison() > 0f) throw new Exception("poisoned already"); Meanwhile("ax poisons", Marked<Pawn>("ax patient")); }, () => ModsAriandelPoison() > 100f && ModsAriandelBars, 12);
        yield return new("host: the poison is gone", () => { if (ModsAriandelPoison() == 0f) throw new Exception("not poisoned"); Meanwhile("ax cures", Marked<Pawn>("ax patient")); }, () => ModsAriandelPoison() == 0f && ModsAriandelBars, 12);

        yield return new(modsAriandelHead + "::ChangeHead", () =>
        {
            var milian = Marked<Pawn>("ax milian"); if (!ModsAriandelWears(0)) throw new Exception("it does not show the first head");
            Click(milian, "CompMilianHeadSwitch"); if (!ModOpen("AriandelLibrary.Milira.Dialog_MilianHeadStyleConfig")) throw new Exception("the window for the head is not open");
            // The pictures in the window call this when they are clicked.
            ModDo(ModComp(milian, modsAriandelHead), "ChangeHead", 1);
        }, Then(() => sent.Count > 0, Once(() => ModsAriandelPutHead(0)), () => ModsAriandelWears(1)), 13);
        yield return new("host: the milian gets its first head back", () => { ModsAriandelPutHead(1); Select(Marked<Pawn>("ax milian")); Meanwhile("ax first head", Marked<Pawn>("ax milian")); }, () => ModsAriandelWears(0), 13);

        // ---- Elite Raid
        yield return new("host: elites come", () => { if (Exists("ax elite 1")) throw new Exception("they are here already"); Meanwhile("ax elites"); }, () => ModsAriandelElite("ax elite 1") && ModsAriandelElite("ax elite 2") && ModsAriandelElite("ax elite 3"), 12);
        // They all share one place for this in the mod, so it is only right when it says what it says on the host.
        yield return new("host: the elites get other values", () => { ModsAriandelPain("ax elite 1"); Meanwhile("ax elites suffer", Marked<Pawn>("ax elite 1")); }, () => Math.Abs(ModsAriandelPain("ax elite 1") - 0.55f) < 0.001f && Math.Abs(ModsAriandelPain("ax elite 3") - 0.55f) < 0.001f
            && ((Hediff)ModsAriandelStatus(Marked<Pawn>("ax elite 1"))!).CurStage.statOffsets.Exists(s => s.stat == StatDefOf.MoveSpeed && Math.Abs(s.value - 0.7f) < 0.001f), 12);
        yield return ModsAriandelNoMore("host: an elite dies", "ax elite 1", "ax elite dies", () => Marked<Pawn>("ax elite 1").Dead);
        yield return ModsAriandelNoMore("host: an elite joins the colony", "ax elite 2", "ax elite joins", () => Marked<Pawn>("ax elite 2") is var one && one.Faction == Faction.OfPlayer && ModsAriandelStatus(one) == null);
        // It stays among the people of the world for a while, and stays an elite there.
        yield return new("host: an elite is no longer there", () => Meanwhile("ax elite goes", Marked<Pawn>("ax elite 3")), () => Marked<Pawn>("ax elite 3") is { Spawned: false } gone && ModsAriandelStatus(gone) != null, 12);

        // ---- Oberonia Aurea
        yield return new("host: the crashed ship is repaired a little", () => { if (ModsAriandelTroubles != (5, 3)) throw new Exception("joined with " + ModsAriandelTroubles); Meanwhile("ax ship repairs", Marked<Thing>("ax ship")); }, () => ModsAriandelTroubles == (4, 2), 10);
        yield return new(modsAriandelShip + "+<>c__DisplayClass53_1::<JobFloatMenu>b__0", () =>
        {
            if (ModsAriandelTroubles.Mechanical != 4) throw new Exception("there are not four repairs left");
            Click(Marked<Thing>("ax ship"), "OARK_ScienceShip_MechanicalJob".Translate()); Choose(Marked<Pawn>("ax mechanic").LabelShortCap);
        }, () => Marked<Pawn>("ax mechanic").CurJobDef == ModGet<JobDef>(ModGet(ModComp(Marked<Thing>("ax ship"), modsAriandelShip), "Props")!, "mechanicalJob"), 15);

        yield return new("host: the regulator gets a load", () => { if (ModGet<float>(ModsAriandelBox, "curLoadElectricity") != 0f) throw new Exception("it has a load already"); Select(Marked<Thing>("ax regulator")); Meanwhile("ax load", Marked<Thing>("ax regulator")); },
            () => Mathf.Abs(ModGet<float>(ModsAriandelBox, "curLoadElectricity") - 5000f) < 1f && Mathf.Abs(ModGet<float>(ModsAriandelBox, "curCircuitStabilityLoss") - 0.001f) < 0.00001f, 10);
        // The guest gives these two orders. They are stored values, and have no name of their own.
        yield return new("host: hears from the guest how stable the circuit has to be", () => ModSet(ModsAriandelSlider(), "Target", 0.8f),
            Then(() => sent.Count > 0, Once(() => ModSet(ModsAriandelBox, "targetCircuitStability", 0.4f)), () => Mathf.Abs(ModGet<float>(ModsAriandelBox, "targetCircuitStability") - 0.8f) < 0.001f), 8);
        yield return new("host: hears from the guest that the regulator may be repaired", () => { if (ModGet<bool>(ModsAriandelBox, "repairmentEnabled")) throw new Exception("repairs are allowed already"); ModsAriandelSwitch(); },
            Then(() => sent.Count > 0, Once(() => ModSet(ModsAriandelBox, "repairmentEnabled", false)), () => ModGet<bool>(ModsAriandelBox, "repairmentEnabled")), 8);
        yield return new("Verse.AI.Pawn_JobTracker::TryTakeOrderedJobPrioritizedWork", () => { Select(Marked<Thing>("ax regulator")); Meanwhile("ax wear", Marked<Thing>("ax regulator")); }, Then(
            () => ModGet<float>(ModsAriandelBox, "curCircuitStability") < 0.2f && Marked<Pawn>("ax mechanic") is var one && one.workSettings.GetPriority(WorkTypeDefOf.Construction) > 0 && one.CurJobDef == JobDefOf.Wait,
            Once(() => { var box = Marked<Thing>("ax regulator"); RightClick(Marked<Pawn>("ax mechanic"), box, box.Label); }),
            () => Marked<Pawn>("ax mechanic").CurJobDef?.defName == modsAriandelRepair), 15);
    }
}
