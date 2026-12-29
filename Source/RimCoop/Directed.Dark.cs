using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI.Group;

namespace RimCoop;

/// <summary>
/// The dark things: held entities, study, the monolith, the cube, void nodes, psychic rituals, map portals and items
/// that are aimed at something. No case ends the game or makes a new map: where the game would go that way, the host
/// stops it one step before (see <see cref="DarkCalm"/>). The cases that slow the game down or stop it come last.
/// </summary>
internal static partial class Directed
{
    // ---- host

    static void DarkPrepare()
    {
        Setup("dark: calm", DarkCalm);
        Setup("dark: research", () => Find.ResearchManager.FinishProject(DefDatabase<ResearchProjectDef>.GetNamed("BasicPsychicRituals"), doCompletionDialog: false, doCompletionLetter: false));
        // A colony that abhors them would refuse to take part.
        Setup("dark: beliefs", () => { foreach (var ideo in Find.IdeoManager.IdeosListForReading) foreach (var precept in ideo.PreceptsListForReading.Where(p => p.def.defName == "PsychicRituals_Abhorrent").ToList()) ideo.RemovePrecept(precept); });
        Setup("dark: monolith", () =>
        {
            var monolith = Find.Anomaly.monolith;
            if (monolith == null)
            {
                if (!Find.Anomaly.TryGetCellForMonolithSpawn(map, out var cell)) throw new Exception("no room for a monolith");
                monolith = Find.Anomaly.SpawnNewMonolith(cell, map);
            }
            Mark(monolith, "monolith"); if (monolith.TryGetComp<CompProximityLetter>() is { } near) near.letterSent = true;
            // First the discoveries, then the level: before the first level the game writes no letters about them.
            foreach (var entry in DefDatabase<EntityCodexEntryDef>.AllDefs.Where(e => e.category.defName == "Basic")) Find.EntityCodex.SetDiscovered(entry);
            Find.Anomaly.SetLevel(DefDatabase<MonolithLevelDef>.GetNamed("Stirring"), silent: true);
            foreach (string name in new[] { "GoldenCube", "MonolithFragment", "Shard", "Bioferrite", "Gorehulk", "Nociosphere" }) Find.HiddenItemsManager.SetDiscovered(ThingDef.Named(name));
            if (!monolith.CanActivate(out string why, out _)) throw new Exception("the monolith cannot go on: " + why);
        });

        // Buildings first: Build clears its piece of floor and would take things and plants with it.
        Setup("dark: harvester", () => ((Building_BioferriteHarvester)Build("BioferriteHarvester", "harvester")).containedBioferrite = 20f);
        Setup("dark: obelisk", () => Build("WarpedObelisk_Mutator", "obelisk").TryGetComp<CompActivity>().SetActivity(0.05f));
        Setup("dark: crater", () => Build("CraterSmall", "crater"));
        Setup("dark: ritual spot", () => Build("PsychicRitualSpot", "ritual spot"));
        // Nobody can reach the first two, so that what the player says about them is all that happens.
        Setup("dark: platforms", () => { DarkWalls(Build("HoldingPlatform", "platform chosen")); DarkWalls(Build("HoldingPlatform", "platform called off")); Build("HoldingPlatform", "platform to carry to"); Build("HoldingPlatform", "platform of the sphere"); });
        Setup("dark: portals", () => { foreach (string name in new[] { "portal to load", "portal with a mistake", "portal to call off" }) DarkPortal(name); });
        Setup("dark: void nodes", () => { Build("VoidNode", "node to disrupt"); Build("VoidNode", "node to close"); Build("VoidNode", "node to touch"); });
        Setup("dark: core", () =>
        {
            var core = Mark(DarkBuildFor("CerebrexCore", Faction.OfMechanoids), "core").TryGetComp<CompCerebrexCore>(); core.stabilizersRemaining = 0; core.defencesLowered = true;
        });

        Setup("dark: cube", () =>
        {
            var at = DarkOpenGround(2f); var cube = Mark(DarkItem("GoldenCube", 1, at), "cube"); DarkItem("Shard", 1, at);
            var study = cube.TryGetComp<CompStudyUnlocks>(); study.nextIndex = study.studyProgress = study.Props.studyNotes.Count;
            DarkPawn("cube breaker", cube.Position, 5);
        });
        Setup("dark: fragment", () => Mark(DarkItem("MonolithFragment", 1, DarkOpenGround(1f)), "fragment"));
        Setup("dark: death refused", () =>
        {
            var pawn = DarkPawn("undying", DarkOpenGround(2f), 3); pawn.health.AddHediff(HediffDefOf.DeathRefusal); pawn.Kill(null);
            if (pawn.Corpse is not { Spawned: true } || pawn.health.hediffSet.GetFirstHediff<Hediff_DeathRefusal>() is not { UsesLeft: 1 }) throw new Exception("there is no body that can come back");
        });
        Setup("dark: serum", () =>
        {
            var at = DarkOpenGround(2f); var patient = DarkPawn("patient", at, 3); patient.Kill(null); if (patient.Corpse is not { Spawned: true }) throw new Exception("there is no body");
            Mark(DarkItem("MechSerumResurrector", 1, patient.Corpse.Position), "serum"); DarkPawn("healer", patient.Corpse.Position, 5);
        });
        Setup("dark: entities", () =>
        {
            DarkEntity("entity chosen", DarkBeside(Marked<Thing>("platform chosen")));
            DarkEntity("entity called off", DarkBeside(Marked<Thing>("platform called off"))).TryGetComp<CompHoldingPlatformTarget>().targetHolder = Marked<Thing>("platform called off");
            var open = DarkBeside(Marked<Thing>("platform to carry to")); DarkEntity("entity to carry", open); DarkPawn("carrier", open, 6);
        });
        Setup("dark: sphere", () =>
        {
            var platform = (Building_HoldingPlatform)Marked<Thing>("platform of the sphere"); var sphere = Mark(PawnGenerator.GeneratePawn(PawnKindDef.Named("Nociosphere"), Faction.OfEntities), "sphere");
            if (!platform.innerContainer.TryAdd(sphere)) throw new Exception("the platform does not take it");
            sphere.TryGetComp<CompHoldingPlatformTarget>()?.Notify_HeldOnPlatform(platform.innerContainer); sphere.TryGetComp<CompActivity>().SetActivity(0f);
            var study = sphere.TryGetComp<CompStudyUnlocks>(); study.nextIndex = study.studyProgress = 2;
            // It hurts to be near it.
            DarkPawn("sender", DarkBeside(platform), 16, 8);
        });
        Setup("dark: monolith users", () => { var at = Marked<Thing>("monolith").InteractionCell; DarkPawn("activator one", at, 6); DarkPawn("activator two", at, 6); });
        Setup("dark: harbinger tree", () =>
        {
            var at = DarkOpenGround(2f, soil: true); var tree = (Plant)ThingMaker.MakeThing(ThingDefOf.Plant_TreeHarbinger); tree.Growth = 0.5f;
            foreach (var thing in at.GetThingList(map).ToList()) if (thing.def.destroyable) thing.Destroy();
            Mark(GenSpawn.Spawn(tree, at, map), "tree");
        });
        Setup("dark: freight", () =>
        {
            Mark(DarkItem("Uranium", 50, DarkOpenGround(1f)), "freight");
            DarkLoad("portal with a mistake", DarkItem("Jade", 50, DarkOpenGround(1f))); DarkLoad("portal to call off", DarkItem("Plasteel", 50, DarkOpenGround(1f)));
        });
        Setup("dark: ritual pawns", () => { var at = DarkBeside(Marked<Thing>("ritual spot")); DarkPawn("invoker", at, 6); DarkPawn("chanter", at, 6); });
        Setup("dark: node toucher", () => DarkPawn("toucher", DarkBeside(Marked<Thing>("node to touch")), 6));
    }

    /// <summary>What these things do in the end would stop the run or throw the colony about, and is not what is tested. Only in the host's game.</summary>
    static void DarkCalm()
    {
        var harmony = new Harmony("rimcoop.directed.dark"); var stopped = new HarmonyMethod(typeof(Directed), nameof(DarkStopped));
        void Stop(Type type, string name) => harmony.Patch(AccessTools.Method(type, name) ?? throw new MissingMethodException(type.Name, name), prefix: stopped);
        Stop(typeof(CompCerebrexCore), "DeactivateCore"); Stop(typeof(Building_VoidMonolith), "Activate"); Stop(typeof(CompNociosphere), "OnInteracted"); Stop(typeof(CompHoldingPlatformTarget), "Escape"); Stop(typeof(CompGoldenCube), "GiveHediff");
        harmony.Patch(AccessTools.Method(typeof(CompVoidNode), "CompTick"), prefix: new HarmonyMethod(typeof(Directed), nameof(DarkNodeWaits)));
    }
    static bool DarkStopped() => false;
    static bool DarkNodeWaits(CompVoidNode __instance) => __instance.closeTick <= 0;

    /// <summary>A free cell in front of a building, on the floor that Build has cleared.</summary>
    static IntVec3 DarkBeside(Thing thing) => new(thing.Position.x, 0, thing.OccupiedRect().minZ - 2);

    /// <summary>A place that colonists can reach and where nothing stands.</summary>
    static IntVec3 DarkOpenGround(float radius, bool soil = false)
    {
        bool Free(IntVec3 c) => c.InBounds(map) && c.Standable(map) && !c.Fogged(map) && c.GetEdifice(map) == null && c.GetFirstItem(map) == null && c.GetFirstPawn(map) == null && map.zoneManager.ZoneAt(c) == null && (!soil || c.GetTerrain(map) is { fertility: >= 0.5f });
        for (int reach = 15; reach < 90; reach += 15)
            if (CellFinder.TryFindRandomCellNear(map.Center, map, reach, c => GenRadial.RadialCellsAround(c, radius, useCenter: true).All(Free) && map.reachability.CanReachColony(c), out var cell)) return cell;
        throw new Exception("no open ground");
    }

    /// <summary>A colonist of its own for one case: awake, fed and without work, so that it stands about until the case needs it.</summary>
    static Pawn DarkPawn(string mark, IntVec3 at, int radius, float farther = 0f)
    {
        bool Able(Pawn p) => p.GetStatValue(StatDefOf.PsychicSensitivity) > 0f && !p.Downed && p.health.capacities.CapableOf(PawnCapacityDefOf.Manipulation) && !p.WorkTagIsDisabled(WorkTags.ManualDumb) && !p.WorkTagIsDisabled(WorkTags.Intellectual);
        var pawn = Colonist(age: 30f);
        // Discarded properly: it may have become somebody's mother, and the snapshot could not name her.
        for (int tries = 0; tries < 30 && !Able(pawn); tries++) { Find.WorldPawns.PassToWorld(pawn, PawnDiscardDecideMode.Discard); pawn = Colonist(age: 30f); }
        var cell = Near(at, radius); for (int i = 0; i < 60 && cell.DistanceTo(at) < farther; i++) cell = Near(at, radius);
        GenSpawn.Spawn(pawn, cell, map); Mark(pawn, mark);
        pawn.workSettings.EnableAndInitializeIfNotAlreadyInitialized(); pawn.workSettings.DisableAll();
        for (int hour = 0; hour < 24; hour++) pawn.timetable.SetAssignment(hour, TimeAssignmentDefOf.Work);
        foreach (var need in pawn.needs.AllNeeds) need.CurLevelPercentage = 1f;
        return pawn;
    }

    /// <summary>Puts down a stack of its own, in the home area, where the colony counts it.</summary>
    static Thing DarkItem(string def, int count, IntVec3 at)
    {
        var made = ThingMaker.MakeThing(ThingDef.Named(def)); made.stackCount = count;
        if (!GenPlace.TryPlaceThing(made, at, map, ThingPlaceMode.Near, out var item) || item == null) throw new Exception("no room for " + def);
        map.areaManager.Home[item.Position] = true; return item;
    }

    static Pawn DarkEntity(string mark, IntVec3 at)
    {
        var being = PawnGenerator.GeneratePawn(PawnKindDef.Named("Gorehulk"), Faction.OfEntities); GenSpawn.Spawn(being, Near(at, 4), map);
        HealthUtility.DamageUntilDowned(being, allowBleedingWounds: false); if (!being.Dead) HealthUtility.TryAnesthetize(being);
        if (being.Dead || !being.Downed) throw new Exception($"{mark} is {(being.Dead ? "dead" : "on its feet")}");
        return Mark(being, mark);
    }

    static void DarkWalls(Thing around)
    {
        foreach (var cell in around.OccupiedRect().ExpandedBy(1).EdgeCells) { var wall = ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel); wall.SetFactionDirect(Faction.OfPlayer); GenSpawn.Spawn(wall, cell, map); }
    }

    /// <summary>An open hatch behind walls: whoever went in would make a new map, and then the guest loads the game anew.</summary>
    static void DarkPortal(string mark)
    {
        var portal = (MapPortal)Build("AncientHatch", mark); var lockOf = portal.GetComp<CompHackable>(); lockOf.progress = lockOf.defence; lockOf.hacked = true; DarkWalls(portal);
        if (!portal.IsEnterable(out string why)) throw new Exception("the hatch is not open: " + why);
    }
    static void DarkLoad(string portal, Thing item)
    {
        var load = new TransferableOneWay(); load.things.Add(item); load.AdjustTo(30); var to = Marked<MapPortal>(portal); to.leftToLoad = new List<TransferableOneWay> { load }; to.notifiedCantLoadMore = true;
    }

    /// <summary>Like Build, for a building of somebody else.</summary>
    static Thing DarkBuildFor(string def, Faction faction)
    {
        var kind = ThingDef.Named(def);
        for (; spot < 400; spot++)
        {
            var cell = map.Center + new IntVec3((spot % 9 - 4) * 11, 0, (spot / 9 % 9 - 4) * 11); var rect = GenAdj.OccupiedRect(cell, Rot4.North, kind.Size).ExpandedBy(2);
            if (!rect.InBounds(map) || rect.Cells.Any(c => map.edificeGrid[c] is { def.building.isNaturalRock: false } || c.GetFirstPawn(map) != null)) continue;
            spot++;
            foreach (var c in rect.Cells.ToList()) { foreach (var thing in c.GetThingList(map).ToList()) if (thing.def.destroyable) thing.Destroy(); map.terrainGrid.SetTerrain(c, TerrainDefOf.Concrete); map.fogGrid.Unfog(c); }
            var made = ThingMaker.MakeThing(kind); made.SetFactionDirect(faction); return GenSpawn.Spawn(made, cell, map, Rot4.North);
        }
        throw new Exception("no room left for " + def);
    }

    // ---- guest

    /// <summary>What the game's drawing code does when a checkbox or a button in the middle of it changes a field (see Orders.NoteStores).</summary>
    static void DarkField(object owner, string name, object value)
    {
        var field = AccessTools.Field(owner.GetType(), name) ?? throw new MissingFieldException(owner.GetType().Name, name); field = AccessTools.DeclaredField(field.DeclaringType, name);
        var numbers = (Dictionary<FieldInfo, int>)AccessTools.Field(typeof(Orders), "storeIndex").GetValue(null)!;
        Orders.Note(owner, numbers.TryGetValue(field, out int number) ? number : throw new Exception($"{field.DeclaringType!.Name}.{name} is not on the list")); field.SetValue(owner, value);
    }

    /// <summary>A value is shown by the guest at once. It has come from the host when it is still there after everything has been sent anew.</summary>
    static Func<bool> DarkStays(Func<bool> wanted, float seconds = 2f)
    {
        long from = 0;
        return () =>
        {
            if (!wanted()) { from = 0; return false; }
            if (from == 0) from = Stopwatch.GetTimestamp();
            return Stopwatch.GetElapsedTime(from).TotalSeconds >= seconds;
        };
    }

    /// <summary>A left click while the game asks for a target: what Targeter.ProcessInputEvents does with what is under the mouse.</summary>
    static void DarkAim(LocalTargetInfo at)
    {
        var aim = Find.Targeter; if (!aim.IsTargeting) throw new Exception("the game does not ask for a target");
        var over = at.ToTargetInfo(map); aim.needsStopTargetingCall = true;
        if (aim.targetingSource is { } source)
        {
            if (!source.targetParams.CanTarget(over, source) || !source.ValidateTarget(at)) throw new Exception($"{source} does not take {at}");
            source.OrderForceTarget(at);
        }
        else
        {
            if (aim.targetParams is { } kind && !kind.CanTarget(over) || aim.targetValidator is { } valid && !valid(at)) throw new Exception($"{at} is not a possible target");
            aim.action(at);
        }
        // Not when the click has asked for the next target.
        if (aim.needsStopTargetingCall) aim.StopTargeting();
    }

    /// <summary>Answers the question that a colonist's work has opened, as soon as the guest sees it.</summary>
    static bool DarkOption(string key)
    {
        if (Find.WindowStack.WindowOfType<Dialog_NodeTreeWithFactionInfo>() is not { } tree) return false;
        var option = tree.curNode.options.Find(o => !o.disabled && o.text == key.Translate().ToString()) ?? throw new Exception($"the question has no '{key.Translate()}', only: {string.Join(" | ", tree.curNode.options.Select(o => o.text))}");
        option.dialog = tree; option.Activate(); return true;
    }

    static CompHoldingPlatformTarget DarkHeld(string mark) => Marked<Pawn>(mark).TryGetComp<CompHoldingPlatformTarget>();
    static T DarkComp<T>(string mark) where T : ThingComp => Marked<Thing>(mark).TryGetComp<T>() ?? throw new Exception($"{mark} has no {typeof(T).Name}");
    static bool DarkLoads(string portal, Func<TransferableOneWay, bool> what) => Marked<MapPortal>(portal).leftToLoad?.Any(what) ?? false;
    static PsychicRitual? DarkRitual() => DarkComp<CompPsychicRitualSpot>("ritual spot").GetPsychicRitual();

    static IEnumerable<Case> DarkCases()
    {
        // ---- the cube, bodies, items

        yield return new("RimWorld.CompGoldenCube+<>c__DisplayClass20_0::<OrderDeactivation>b__4",
            () => { var cube = Marked<Thing>("cube"); RightClick(Marked<Pawn>("cube breaker"), cube, "CompGoldenCube"); Confirm(); },
            () => !Exists("cube") || Marked<Pawn>("cube breaker").CurJobDef == JobDefOf.InteractThing);

        yield return new("Verse.Hediff_DeathRefusal::Use",
            () => Click(Marked<Pawn>("undying").Corpse, "Hediff_DeathRefusal"),
            () => Marked<Pawn>("undying") is { Dead: false } || Marked<Pawn>("undying").health.hediffSet.GetFirstHediff<Hediff_DeathRefusal>() is { UsesLeft: 0 }, 10f);

        yield return new("RimWorld.Building_BioferriteHarvester::<GetGizmos>b__31_2",
            () => Click(Marked<Thing>("harvester"), "Building_BioferriteHarvester.<GetGizmos>b__31_2"),
            () => Marked<Building_BioferriteHarvester>("harvester").containedBioferrite < 1f);

        // The healer walks to the serum, takes it to the body and works there for ten seconds.
        yield return new("RimCoop.Commands::SetTargetable",
            () => { RightClick(Marked<Pawn>("healer"), Marked<Thing>("serum"), "CompUsable"); DarkAim(Marked<Pawn>("patient").Corpse); },
            () => !Marked<Pawn>("patient").Dead, 40f);

        // ---- study and suppression

        bool studied = false;
        yield return new("RimWorld.CompStudiable::<CompGetGizmosExtra>b__48_1",
            () => { studied = DarkComp<CompStudiable>("fragment").studyEnabled; Click(Marked<Thing>("fragment"), "CompStudiable.<CompGetGizmosExtra>b__48_1"); },
            () => DarkComp<CompStudiable>("fragment").studyEnabled != studied);

        // The checkbox of the tab with the study notes.
        yield return new("CompStudiable.studyEnabled",
            () => { Select(Marked<Thing>("obelisk")); var study = DarkComp<CompStudiable>("obelisk"); studied = study.studyEnabled; DarkField(study, "studyEnabled", !studied); },
            DarkStays(() => DarkComp<CompStudiable>("obelisk").studyEnabled != studied), 8f);

        // The bar is dragged, then its checkbox is pressed.
        yield return new("CompActivity.suppressIfAbove",
            () => { var obelisk = Marked<Thing>("obelisk"); Select(obelisk); (Gizmos(obelisk).OfType<ActivityGizmo>().FirstOrDefault() ?? throw new Exception("the obelisk has no bar")).Target = 0.7f; },
            DarkStays(() => Mathf.Abs(DarkComp<CompActivity>("obelisk").suppressIfAbove - 0.7f) < 0.001f), 8f);

        bool suppressed = false;
        yield return new("CompActivity.suppressionEnabled",
            () => { Select(Marked<Thing>("obelisk")); var activity = DarkComp<CompActivity>("obelisk"); suppressed = activity.suppressionEnabled; DarkField(activity, "suppressionEnabled", !suppressed); },
            DarkStays(() => DarkComp<CompActivity>("obelisk").suppressionEnabled != suppressed), 8f);

        // ---- entities

        yield return new("RimWorld.StudyUtility+<>c__DisplayClass0_0::<TargetHoldingPlatformForEntity>b__2",
            () => { Click(Marked<Pawn>("entity chosen"), "CompHoldingPlatformTarget.<CompGetGizmosExtra>b__"); DarkAim(Marked<Thing>("platform chosen")); },
            () => DarkHeld("entity chosen").targetHolder == Marked<Thing>("platform chosen"));

        yield return new("CompHoldingPlatformTarget.targetHolder",
            () => { if (DarkHeld("entity called off").targetHolder == null) throw new Exception("nobody is to capture it"); Click(Marked<Pawn>("entity called off"), "CompHoldingPlatformTarget.<CompGetGizmosExtra>b__38_0"); },
            DarkStays(() => DarkHeld("entity called off").targetHolder == null), 8f);

        // The same value and the order after it: the host has to know the platform before the carrier sets off.
        yield return new("CompHoldingPlatformTarget.targetHolder + Verse.AI.Pawn_JobTracker::TryTakeOrderedJob",
            () => RightClick(Marked<Pawn>("carrier"), Marked<Pawn>("entity to carry"), "FloatMenuOptionProvider_CaptureEntity+<>c__DisplayClass9_0.<GetOptionsFor>b__2"),
            () => Marked<Building_HoldingPlatform>("platform to carry to").HeldPawn == Marked<Pawn>("entity to carry"), 25f);

        IntVec3 goal = IntVec3.Invalid; bool went = false;
        yield return new("RimWorld.CompNociosphere+<>c__DisplayClass60_0::<TargetLocation>b__1",
            () => { var sender = Marked<Pawn>("sender"); RightClick(sender, Marked<Thing>("platform of the sphere"), "CompNociosphere"); goal = sender.Position; DarkAim(goal); },
            () => { went |= Marked<Pawn>("sender").CurJobDef == JobDefOf.InteractThing; return went && DarkComp<CompNociosphere>("sphere").sendLocation == goal; }, 15f);

        // ---- the land

        yield return new("RimWorld.Designator_FillIn::DesignateThing",
            () =>
            {
                var crater = Marked<Thing>("crater"); Select(crater);
                var button = Find.ReverseDesignatorDatabase.Get<Designator_FillIn>().CreateReverseDesignationGizmo(crater) ?? throw new Exception("the crater has no such button");
                if (button.Disabled) throw new Exception("the button is disabled: " + button.disabledReason); button.ProcessInput(new Event { type = EventType.Used });
            },
            () => !Exists("crater") || map.designationManager.DesignationOn(Marked<Thing>("crater"), DesignationDefOf.FillIn) != null);

        yield return new("RimWorld.HarbingerTree::CreateCorpseStockpile",
            () => Click(Marked<Thing>("tree"), "HarbingerTree.CreateCorpseStockpile"),
            () => map.zoneManager.ZoneAt(Marked<Thing>("tree").Position) is Zone_Stockpile zone && zone.CellCount > 5);

        // ---- the way down

        yield return new("RimCoop.Commands::EnterPortal",
            () =>
            {
                Click(Marked<Thing>("portal to load"), "MapPortal.<GetGizmos>b__"); var window = Open<Dialog_EnterPortal>(); var freight = Marked<Thing>("freight");
                (window.transferables.Find(t => t.things.Contains(freight)) ?? throw new Exception("the uranium is not on the list")).AdjustTo(30);
                if (!window.TryAccept()) throw new Exception("not accepted"); window.Close(doCloseSound: false);
            },
            () => DarkLoads("portal to load", t => t.things.Contains(Marked<Thing>("freight")) && t.CountToTransfer == 30));

        yield return new("RimWorld.ITab_ContentsMapPortal::OnDropToLoadThing",
            () =>
            {
                var portal = Marked<MapPortal>("portal with a mistake"); Select(portal); var load = portal.leftToLoad.Single(); if (load.CountToTransfer != 30) throw new Exception($"{load.CountToTransfer} are to be loaded, not 30");
                var tab = portal.GetInspectTabs().OfType<ITab_ContentsMapPortal>().Single(); if (!tab.IsVisible) throw new Exception("the tab is not shown"); tab.OnDropToLoadThing(load, 10);
            },
            () => DarkLoads("portal with a mistake", t => t.CountToTransfer == 20));

        yield return new("RimWorld.MapPortal::CancelLoad",
            () => { if (!Marked<MapPortal>("portal to call off").LoadInProgress) throw new Exception("nothing is to be loaded"); Click(Marked<Thing>("portal to call off"), "MapPortal.CancelLoad"); },
            () => !Marked<MapPortal>("portal to call off").LoadInProgress);

        // ---- psychic rituals: the second case ends what the first has begun

        yield return new("RimCoop.Commands::BeginPsychicRitual",
            () =>
            {
                var ritual = (PsychicRitualDef_InvocationCircle)DefDatabase<PsychicRitualDef>.GetNamed("VoidProvocation"); Click(Marked<Thing>("ritual spot"), ritual.LabelCap.ToString());
                var window = Open<Dialog_BeginPsychicRitual>();
                foreach (var (name, role) in new[] { ("invoker", ritual.InvokerRole), ("chanter", ritual.ChanterRole) })
                    if (!window.assignments.TryAssign(Marked<Pawn>(name), role, out var reason)) throw new Exception($"{name} cannot take part: {reason.ToPlayerReadable()}");
                if (!window.CanBegin) throw new Exception("it cannot begin: " + string.Join(" ", window.BlockingIssues())); window.Start();
            },
            () => DarkRitual() != null && Marked<Pawn>("invoker").GetLord() != null, 10f);

        yield return new("Verse.AI.Group.PsychicRitualGizmo+<>c__DisplayClass1_0::<CancelGizmo>b__1",
            () => { if (DarkRitual() == null) throw new Exception("no ritual is going on"); Click(Marked<Thing>("ritual spot"), "PsychicRitualGizmo+<>c__DisplayClass1_0.<CancelGizmo>b__0"); Confirm(); },
            () => DarkRitual() == null, 10f);

        // ---- the monolith: from here on the host's game runs slowly

        yield return new("Verse.AI.Pawn_JobTracker::TryTakeOrderedJob",
            () => { Click(Marked<Thing>("monolith"), "Building_VoidMonolith.<GetGizmos>b__"); DarkAim(Marked<Pawn>("activator one")); },
            () => Marked<Pawn>("activator one").CurJobDef == JobDefOf.ActivateMonolith);

        yield return new("Verse.AI.Pawn_JobTracker::TryTakeOrderedJob",
            () => { Marked<Pawn>("activator one").drafter.Drafted = true; RightClick(Marked<Pawn>("activator two"), Marked<Thing>("monolith"), "Building_VoidMonolith+<>c__DisplayClass80_0.<GetFloatMenuOptions>b__0"); },
            () => Marked<Pawn>("activator two").CurJobDef == JobDefOf.ActivateMonolith);

        // ---- the ends of the game, up to the point where the countdown begins

        yield return new("RimWorld.CompVoidNode::DisruptNode",
            () => { Select(Marked<Thing>("node to disrupt")); DarkComp<CompVoidNode>("node to disrupt").DisruptNode(); },
            () => DarkComp<CompVoidNode>("node to disrupt") is { activated: true, embracing: false });

        yield return new("RimWorld.CompVoidNode::CloseNode",
            () => { Select(Marked<Thing>("node to close")); DarkComp<CompVoidNode>("node to close").CloseNode(embraceVoid: true, 300, 0); },
            () => DarkComp<CompVoidNode>("node to close") is { activated: true, embracing: true });

        yield return new("RimWorld.CompCerebrexCore::StartCoreDeactivation",
            () => { Select(Marked<Thing>("core")); DarkComp<CompCerebrexCore>("core").StartCoreDeactivation(scavenge: false); },
            () => DarkComp<CompCerebrexCore>("core").deactivated);

        // How a player comes to it: the colonist arrives, the host's game stops and asks, and the guest answers. Last, because the game stands still until then.
        bool answered = false;
        yield return new("Verse.AI.Pawn_JobTracker::TryTakeOrderedJob + RimCoop.Commands::Answer",
            () => RightClick(Marked<Pawn>("toucher"), Marked<Thing>("node to touch"), "CompInteractable"),
            () => { answered = answered || DarkOption("VoidNodeEmbrace"); return answered && DarkComp<CompVoidNode>("node to touch") is { activated: true, embracing: true }; }, 60f);
    }
}
