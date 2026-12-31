using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimCoop;

/// <summary>The Fortified framework: ships of structural piles, buildings that are carried elsewhere, paint, strikes.</summary>
internal static partial class Directed
{
    // ---- on both sides, while the game starts

    /// <summary>
    /// The framework switches its parts on only when a building of some other mod uses them, and most of them are used by none of the mods in the list.
    /// So a few plain pieces of furniture get them here, just before the framework looks. Does nothing without -coopdirect=ModsFortified.
    /// </summary>
    [HarmonyPatch(typeof(StaticConstructorOnStartupUtility), nameof(StaticConstructorOnStartupUtility.CallAll))]
    static class ModsFortifiedStart
    {
        internal static readonly string[] Kinds = { "Stool", "Table1x2c", "Column", "Table2x2c", "DiningChair", "BilliardsTable", "Table2x4c" };

        static bool Prepare() => GenCommandLine.TryGetCommandLineArg("coopdirect", out var wanted) && wanted == "ModsFortified" && AccessTools.TypeByName("Fortified.CompProperties_StructuralPile") != null;

        static void Prefix()
        {
            try
            {
                // No material and endless work: only the host's cases finish a beam. The range reaches over the whole map.
                (string, object)[] pile = { ("coverageRadius", 2), ("linkRange", 200), ("beamWorkPerCell", 1000000f), ("drawBeams", false), ("drawLinkLines", false) };
                Give("Stool", "StructuralPile", pile);
                // A whole ship in one piece. It needs no fuel, nobody ever gets through with its launch procedure, and its countdown does not end in time.
                Give("Table1x2c", "StructuralPile", pile); Give("Table1x2c", "TransferConsole", ("operateTicks", 100000000), ("countdownTicks", 600000)); Give("Table1x2c", "TransferEngine", ("thrust", 100f), ("fuelFactor", 0f));
                var console = DefDatabase<ThingDef>.GetNamed("Table1x2c"); console.hasInteractionCell = true; console.interactionCellOffset = new IntVec3(0, 0, -1);
                Give("Column", "DockingClamp");
                // Nobody is good enough to look for this work, and putting it down again takes forever.
                Give("Table2x2c", "Relocatable", ("workTicksPickup", 60), ("workTicksPlace", 1000000), ("minConstructionSkill", 21));
                Give("DiningChair", "Paintable", ("allowGizmoForBuilding", true));
                Give("BilliardsTable", "StrikeConsole"); Give("Table2x4c", "ArtilleryStrike");
                // Such ships fly in space only, unless a layer of the planet says otherwise.
                var ground = DefDatabase<PlanetLayerDef>.GetNamed("Surface");
                (ground.modExtensions ??= new List<DefModExtension>()).Add((DefModExtension)Activator.CreateInstance(AccessTools.TypeByName("Fortified.TransferEnvironmentExtension"))!);
            }
            catch (Exception e) { RimCoopMod.Complain("directed: " + e); }
        }

        static void Give(string kind, string part, params (string Field, object Value)[] values)
        {
            var def = DefDatabase<ThingDef>.GetNamed(kind); var made = (CompProperties)Activator.CreateInstance(AccessTools.TypeByName("Fortified.CompProperties_" + part))!;
            foreach (var (field, value) in values) AccessTools.Field(made.GetType(), field).SetValue(made, value);
            def.comps.Add(made); made.ResolveReferences(def);
        }
    }

    // ---- helpers

    static object ModsFortifiedComp(string mark, string comp) => ModComp(Marked<Thing>(mark), "Fortified." + comp);
    static object ModsFortifiedPart(string name) => ModMapComp("Fortified." + name, Marked<Thing>("fort chair").Map);
    static object ModsFortifiedEnum(string type, string name) => Enum.Parse(ModType("Fortified." + type), name);
    static object ModsFortifiedNew(string type, params (string Name, object? Value)[] values)
    {
        var made = Activator.CreateInstance(ModType("Fortified." + type))!; foreach (var (name, value) in values) ModSet(made, name, value);
        return made;
    }
    static List<object> ModsFortifiedAll(object of, string name) => ((IEnumerable)ModGet(of, name)!).Cast<object>().ToList();
    static bool ModsFortifiedTold(string words) => Messages.liveMessages.Any(m => m.text.Contains(words, StringComparison.OrdinalIgnoreCase));
    static WorldObject? ModsFortifiedShip() => Find.WorldObjects.AllWorldObjects.Find(o => o.GetType().FullName == "Fortified.WorldObject_TransferShip");
    static Designator? ModsFortifiedLanding() => Find.DesignatorManager.SelectedDesignator is { } tool && tool.GetType().Name == "Designator_LandTransferShip" ? tool : null;

    /// <summary>The same order on both sides.</summary>
    static List<PlanetTile> ModsFortifiedAround(Map home) { var tiles = new List<PlanetTile>(); Find.WorldGrid.GetTileNeighbors(home.Tile, tiles); return tiles; }

    /// <summary>A place for the table a little away from where it stands.</summary>
    static IntVec3 ModsFortifiedRoom(Thing table)
    {
        var comp = ModComp(table, "Fortified.CompRelocatable");
        foreach (var cell in GenRadial.RadialCellsAround(table.Position, 9f, useCenter: false))
            if ((cell - table.Position).LengthHorizontal > 3f && ((AcceptanceReport)ModDo(comp, "CanPlaceAt", cell, Rot4.North, table.Map)!).Accepted) return cell;
        throw new Exception("no room for the table");
    }

    static bool ModsFortifiedJoined() => ModGet(ModsFortifiedComp("fort pile a", "CompStructuralPile"), "Network") is { } net && ReferenceEquals(net, ModGet(ModsFortifiedComp("fort pile b", "CompStructuralPile"), "Network"));

    static readonly Color ModsFortifiedRed = new(0.8f, 0.2f, 0.2f), ModsFortifiedGreen = new(0.2f, 0.6f, 0.2f), ModsFortifiedBlue = new(0.2f, 0.2f, 0.8f);

    // ---- host

    static void ModsFortifiedPrepare()
    {
        Setup("what is switched on", () =>
        {
            var off = new[] { "FFF_Feature_StructuralPiles", "FFF_Feature_Transfer", "FFF_Feature_Relocatable", "FFF_Feature_Missiles" }.Where(f => ModDo(ModType("Fortified.FFF_FeatureRegistry"), "IsEnabled", f) is not true).ToList();
            if (off.Count > 0) throw new Exception("still off: " + string.Join(", ", off));
        });
        Setup("furniture that was there", () =>
        {
            Prefs.GravshipCutscenes = false;
            foreach (var thing in map.listerThings.AllThings.Where(t => ModsFortifiedStart.Kinds.Contains(t.def.defName)).ToList()) thing.Destroy();
        });
        // The first one has the lower number, and the button for linking two of them belongs to that one.
        Setup("piles", () => { Build("Stool", "fort pile a"); Build("Stool", "fort pile b"); });
        Setup("console", () => Build("Table1x2c", "fort console"));
        Setup("clamp", () => Build("Column", "fort clamp"));
        Setup("table to carry", () =>
        {
            var table = Build("Table2x2c", "fort table");
            // Room for it to go to: otherwise the next free place may be the one it came from.
            foreach (var cell in CellRect.CenteredOn(table.Position, 6).ClipInsideMap(map).Cells.ToList())
            {
                foreach (var thing in cell.GetThingList(map).ToList()) if (thing.Faction == null && thing is not Pawn && thing.def.destroyable && thing.questTags == null) thing.Destroy();
                map.terrainGrid.SetTerrain(cell, TerrainDefOf.Concrete); map.roofGrid.SetRoof(cell, null); map.fogGrid.Unfog(cell);
            }
            Mark(Put(Colonist(), table.Position, 8), "fort mover");
        });
        Setup("chair", () => Build("DiningChair", "fort chair"));
        Setup("gun", () => Build("Table2x4c", "fort gun"));
        Setup("strike", () =>
        {
            Build("BilliardsTable", "fort strike");
            // One round is gone and the other is about to go, so nothing in this mission moves on by itself.
            var wave = ModsFortifiedNew("StrikeWave");
            foreach (string state in new[] { "Launched", "Queued" }) ModGet<IList>(wave, "slots").Add(ModsFortifiedNew("StrikeSlot", ("solved", true), ("state", ModsFortifiedEnum("StrikeSlotState", state))));
            var mission = ModsFortifiedNew("StrikeMission", ("id", 990), ("name", "Fort strike"), ("targetTile", map.Tile), ("solutionTile", map.Tile), ("state", ModsFortifiedEnum("StrikeMissionState", "Ready")));
            ModGet<IList>(mission, "waves").Add(wave);
            ModGet<IList>(mission, "sorties").Add(ModsFortifiedNew("StrikeSortie", ("stage", ModsFortifiedEnum("SortieStage", "Aborted"))));
            ModSet(ModsFortifiedComp("fort strike", "CompStrikeConsole"), "mission", mission);
        });
        // As after a flight: it waits next to the colony and wants to land there. The pile keeps its map from being removed.
        Setup("ship", () =>
        {
            var home = map;
            try
            {
                var ship = (SpaceMapParent)WorldObjectMaker.MakeWorldObject(DefDatabase<WorldObjectDef>.GetNamed("FFF_TransferShip"));
                ship.Tile = ModsFortifiedAround(home).First(t => !Find.WorldObjects.AnyWorldObjectAt(t)); ship.SetFaction(Faction.OfPlayer); ship.Name = "Fort ship";
                ModSet(ship, "landingTarget", home.Tile); Find.WorldObjects.Add(ship);
                var deck = MapGenerator.GenerateMap(new IntVec3(60, 1, 60), ship, DefDatabase<MapGeneratorDef>.GetNamed("FFF_ShipVoid"));
                foreach (var cell in CellRect.CenteredOn(deck.Center, 2)) { deck.terrainGrid.SetTerrain(cell, TerrainDefOf.Concrete); deck.fogGrid.Unfog(cell); }
                var pile = ThingMaker.MakeThing(ThingDefOf.Stool, ThingDefOf.WoodLog); pile.SetFactionDirect(Faction.OfPlayer); GenSpawn.Spawn(pile, deck.Center, deck, Rot4.North); Mark(pile, "fort deck");
            }
            finally { Current.Game.CurrentMap = home; }
        });

        // Without cutscenes it is over as soon as it opens.
        HostDoes("fort film", _ => Find.WindowStack.Add((Window)Activator.CreateInstance(ModType("Fortified.TransferTakeoffCutscene"), map, map.Center.ToVector3Shifted(), (Action)(() => { }), null, null)!));
        HostDoes("fort missile", _ =>
        {
            // There is no such kind of thing on the world map without a mod that has missiles. This one is gone again before anybody could be told about it.
            var kind = new WorldObjectDef { defName = "ModsFortifiedMissile", label = "fort missile", worldObjectClass = ModType("Fortified.WorldObject_OutgoingMissile"), useDynamicDrawer = true };
            var body = ModsFortifiedNew("MissileBodyDef", ("defName", "ModsFortifiedBody"), ("label", "fort missile"), ("builtInGuidance", ModsFortifiedNew("GuidanceType_TV")));
            var missile = WorldObjectMaker.MakeWorldObject(kind); missile.Tile = map.Tile; missile.SetFaction(Faction.OfPlayer);
            ModSet(missile, "config", ModsFortifiedNew("MissileConfig", ("body", body))); ModSet(missile, "destinationTile", map.Tile);
            Find.WorldObjects.Add(missile);
            try { ModDo(missile, "OnArrived", map); }
            finally
            {
                // Nothing comes down, neither here nor when the targeting is called off.
                Find.Targeter.actionWhenFinished = null; Find.Targeter.StopTargeting(); Find.TickManager.CurTimeSpeed = TimeSpeed.Superfast;
                ModGet<IDictionary>(ModGameComp("Fortified.GameComponent_StrikeMapTimers"), "times").Remove(map);
            }
        });
        HostDoes("fort plan", on =>
        {
            var console = ModComp(on!, "Fortified.CompTransferConsole"); var plan = ModGet(console, "plan") ?? throw new Exception("the plan has not come");
            if (ModGet(console, "State")!.ToString() != "Planned" || ModGet<PlanetTile>(plan, "origin") != map.Tile || ModGet<PlanetTile>(plan, "destination") != ModsFortifiedAround(map).Last() || ModGet<int>(plan, "distance") <= 0) throw new Exception($"another plan: {ModGet(console, "State")} to {ModGet(plan, "destination")}");
            // Any message that has a word of its own in it would do.
            Screens.Tell(null, "NoticeOf", "RimCoop.PlayerJoined", "fort plan");
        });
        HostDoes("fort countdown", on => ModDo(ModComp(on!, "Fortified.CompTransferConsole"), "BeginCountdown"));
        HostDoes("fort beam", on => { var pile = ModComp(on!, "Fortified.CompStructuralPile"); ModDo(pile, "CompleteOrder", ModsFortifiedAll(pile, "Orders")[0], null); });
        HostDoes("fort cut", _ => ModDo(ModType("Fortified.PileLinkUtility"), "RemoveLink", ModsFortifiedComp("fort pile a", "CompStructuralPile"), ModsFortifiedComp("fort pile b", "CompStructuralPile")));
        HostDoes("fort carry", _ =>
        {
            var table = Marked<Thing>("fort table"); ModDo(ModComp(table, "Fortified.CompRelocatable"), "SetOrder", ModsFortifiedRoom(table), Rot4.North);
            Marked<Pawn>("fort mover").jobs.StartJob(JobMaker.MakeJob(DefDatabase<JobDef>.GetNamed("FFF_RelocateBuilding"), table), JobCondition.InterruptForced);
        });
        HostDoes("fort put down", _ =>
        {
            var transit = ModsFortifiedPart("MapComponent_RelocationTransit"); var entry = ModDo(transit, "EntryFor", Marked<Thing>("fort table")) ?? throw new Exception("nobody carries the table");
            if (ModDo(transit, "Place", entry, null) is not true) throw new Exception("the table cannot be put down");
        });
        HostDoes("fort painted", on =>
        {
            var paint = ModComp(on!, "Fortified.CompPaintable"); ModSet(paint, "color1", ModsFortifiedRed); ModSet(paint, "color2", ModsFortifiedGreen); ModDo(paint, "Notify_ColorChanged");
        });
        HostDoes("fort reserved", on => { if (ModDo(ModsFortifiedPart("MapComponent_StrikePlanner"), "TryReserve", on, 990) is not true) throw new Exception("cannot be reserved"); });
        HostDoes("fort blocked", on => ModSet(ModsFortifiedAll(ModGet(ModComp(on!, "Fortified.CompStrikeConsole"), "mission")!, "sorties")[0], "blocked", "the gate is shut"));
        HostDoes("fort aims", on =>
        {
            var gun = ModComp(on!, "Fortified.CompArtilleryStrike"); ModDo(gun, "StartSustainedFire", ModsFortifiedAround(map).Last());
            ModSet(gun, "warmupEndTick", Find.TickManager.TicksGame + 500000);
        });
        HostDoes("fort films on", _ => Prefs.GravshipCutscenes = true);
    }

    // ---- guest

    static IEnumerable<Case> ModsFortifiedCases()
    {
        const string console = "CompTransferConsole", pile = "CompStructuralPile", carried = "CompRelocatable", paint = "CompPaintable", strike = "CompStrikeConsole", gun = "CompArtilleryStrike";
        static string State() => ModGet(ModsFortifiedComp("fort console", console), "State")!.ToString()!;
        static object Transit() => ModsFortifiedPart("MapComponent_RelocationTransit");
        static bool Ordered() { var comp = ModsFortifiedComp("fort table", carried); return ModsFortifiedAll(Transit(), "Orders").Contains(comp); }
        static object Mission() => ModGet(ModsFortifiedComp("fort strike", strike), "mission")!;

        yield return new("host: a ship takes off on the host's screen", () => { Messages.liveMessages.Clear(); Meanwhile("fort film"); }, () => ModsFortifiedTold("RimCoop.ShipMoves".Translate().ToString()), 8);
        yield return new("host: a missile that the host has to aim at last", () => { Messages.liveMessages.Clear(); Meanwhile("fort missile"); }, () => ModsFortifiedTold("RimCoop.HostDecides".Translate().ToString()), 8);

        // ---- the console of a ship

        // The guest sees its own plan at once, so the host has to say whether it has it.
        yield return new("host: the flight that the guest has planned", () =>
        {
            Messages.liveMessages.Clear(); var at = Marked<Thing>("fort console"); Select(at);
            ModDo(ModComp(at, "Fortified." + console), "SetPlan", Activator.CreateInstance(ModType("Fortified.TransferPlan"), at.Map.Tile, ModsFortifiedAround(at.Map).Last(), false));
        }, Then(() => Stopwatch.GetElapsedTime(since).TotalSeconds > 1, Once(() => Meanwhile("fort plan", Marked<Thing>("fort console"))), () => ModsFortifiedTold("fort plan") && State() == "Planned"), 8);

        yield return new("Fortified.CompTransferConsole::BeginLaunchSequence", () => Click(Marked<Thing>("fort console"), "CompTransferConsole.BeginLaunchSequence"), () => State() == "AwaitingOperator", 8);

        object? issues = null; int left = 0;
        yield return new("host: the countdown", () =>
        {
            var at = Marked<Thing>("fort console"); Select(at); issues = ModGet(ModComp(at, "Fortified." + console), "Issues"); Meanwhile("fort countdown", at);
        }, Then(() => State() == "Countdown" && !ReferenceEquals(ModGet(ModsFortifiedComp("fort console", console), "cachedIssues"), issues),
            () => (left = ModGet<int>(ModsFortifiedComp("fort console", console), "CountdownTicksLeft")) > 0,
            () => ModGet<int>(ModsFortifiedComp("fort console", console), "CountdownTicksLeft") is > 0 and var now && now < left), 12);

        yield return new("Fortified.CompTransferConsole::AbortPlan", () => Click(Marked<Thing>("fort console"), "CompTransferConsole.AbortPlan"), () => State() == "Idle" && ModGet(ModsFortifiedComp("fort console", console), "plan") == null, 8);

        // ---- piles

        // What a net knows about its ship is thrown away when a clamp opens. The net itself can be made anew at any time, and then there is nothing old in it either.
        object? net = null;
        static object Net() => ModGet(ModsFortifiedComp("fort pile a", pile), "Network") ?? throw new Exception("the pile has no net");
        void Warm() { net = Net(); if (ModGet(net, "Survey") == null || ModGet(net, "survey") == null) throw new Exception("the net knows nothing of its ship"); }
        yield return new("Fortified.CompDockingClamp::<CompGetGizmosExtra>b__16_1", () => { Warm(); Click(Marked<Thing>("fort clamp"), "CompDockingClamp.<CompGetGizmosExtra>b__16_1"); }, () =>
        {
            if (!ModGet<bool>(ModsFortifiedComp("fort clamp", "CompDockingClamp"), "Engaged")) return ModGet(net!, "survey") == null || !ReferenceEquals(Net(), net);
            if (!ReferenceEquals(Net(), net) || ModGet(net!, "survey") == null) Warm();
            return false;
        }, 8);

        yield return new("Fortified.CompStructuralPile+<>c__DisplayClass48_0::<CompGetGizmosExtra>b__0", () =>
        {
            Thing a = Marked<Thing>("fort pile a"), b = Marked<Thing>("fort pile b"); Select(a, b);
            var button = a.GetGizmos().FirstOrDefault(g => ActionOf(g)?.Method is { } m && $"{m.DeclaringType}.{m.Name}".Contains("DisplayClass48_0")) ?? throw new Exception("there is no button for linking the two piles");
            if (button.Disabled) throw new Exception("the button for linking is disabled: " + button.disabledReason);
            button.ProcessInput(new Event { type = EventType.Used });
        }, () => ModsFortifiedAll(ModsFortifiedComp("fort pile a", pile), "Orders") is { Count: 1 } orders && ModGet(orders[0], "target") is Thing to && to == Marked<Thing>("fort pile b"), 8);

        yield return new("host: a beam is done", () =>
        {
            if (ModsFortifiedJoined()) throw new Exception("the piles are one net already");
            var a = Marked<Thing>("fort pile a"); Select(a, Marked<Thing>("fort pile b")); Meanwhile("fort beam", a);
        }, () => ModsFortifiedJoined() && ModsFortifiedAll(ModsFortifiedComp("fort pile a", pile), "Orders").Count == 0, 12);

        yield return new("host: a beam is gone", () =>
        {
            if (!ModsFortifiedJoined()) throw new Exception("the piles are not one net");
            Meanwhile("fort cut");
        }, () => !ModsFortifiedJoined() && ModsFortifiedAll(ModsFortifiedComp("fort pile b", pile), "Links").Count == 0, 12);

        // ---- a building is carried to another place

        IntVec3 spot = default;
        yield return new("Designator_Relocate", () =>
        {
            var table = Marked<Thing>("fort table"); Click(table, "CompRelocatable.<CompGetGizmosExtra>b__18_0"); spot = ModsFortifiedRoom(table);
            var tool = Find.DesignatorManager.SelectedDesignator ?? throw new Exception("no tool is chosen");
            if (tool.CanDesignateCell(spot) is { Accepted: false } no) throw new Exception("not there: " + no.Reason);
            tool.DesignateSingleCell(spot);
        }, () => ModsFortifiedComp("fort table", carried) is var comp && ModGet<bool>(comp, "HasOrder") && ModGet<IntVec3>(comp, "TargetCell") == spot && Ordered(), 8);

        yield return new("Fortified.CompRelocatable::CancelOrder", () => Click(Marked<Thing>("fort table"), "CompRelocatable.CancelOrder"), () => !ModGet<bool>(ModsFortifiedComp("fort table", carried), "HasOrder") && !Ordered(), 8);

        IntVec3 start = default;
        yield return new("host: a table on its way", () => { start = Marked<Thing>("fort table").Position; Meanwhile("fort carry"); }, Then(
            () => !Marked<Thing>("fort table").Spawned && ModsFortifiedAll(Transit(), "Entries").Find(e => ModGet(e, "building") is Thing b && b == Marked<Thing>("fort table")) is { } entry && ModGet(entry, "carrier") is Pawn who && who == Marked<Pawn>("fort mover"),
            Once(() => Meanwhile("fort put down")),
            () => Marked<Thing>("fort table") is { Spawned: true } table && table.Position != start && ModsFortifiedAll(Transit(), "Entries").Count == 0 && !ModGet<bool>(ModComp(table, "Fortified." + carried), "HasOrder") && !Ordered()), 30);

        // ---- paint

        object? picture = null;
        yield return new("host: paints a chair", () =>
        {
            var chair = Marked<Thing>("fort chair"); Select(chair); picture = ModDo(ModComp(chair, "Fortified." + paint), "GetPaintedGraphic", chair.DefaultGraphic) ?? throw new Exception("the chair has no picture"); Meanwhile("fort painted", chair);
        }, () => ModsFortifiedComp("fort chair", paint) is var comp && ModGet<Color>(comp, "color1").IndistinguishableFrom(ModsFortifiedRed) && ModGet<Color>(comp, "color2").IndistinguishableFrom(ModsFortifiedGreen) && !ReferenceEquals(ModGet(comp, "cachedPaintedGraphic"), picture), 12);

        // There is no dye, so what is asked for stays asked for.
        yield return new("Fortified.CompPaintable::RequestPaint", () =>
        {
            var type = ModType("Fortified." + paint); ModSet(type, "clipColor1", ModsFortifiedBlue); ModSet(type, "clipColor2", ModsFortifiedGreen); ModSet(type, "clipColor3", ModsFortifiedRed); ModSet(type, "hasClipboard", true);
            Click(Marked<Thing>("fort chair"), "CompPaintable.RequestPaintFromClipboard");
        }, () => ModsFortifiedComp("fort chair", paint) is var comp && ModGet<bool>(comp, "activePaintRequest") && ModGet<Color>(comp, "requestColor").IndistinguishableFrom(ModsFortifiedBlue) && ModGet<Color>(comp, "requestColor3").IndistinguishableFrom(ModsFortifiedRed), 8);

        yield return new("Fortified.CompPaintable::CancelPaintRequest", () => Click(Marked<Thing>("fort chair"), "CompPaintable.CancelPaintRequest"), () => !ModGet<bool>(ModsFortifiedComp("fort chair", paint), "activePaintRequest"), 8);

        // ---- strikes

        yield return new("host: a round is reserved for a mission", () => Meanwhile("fort reserved", Marked<Thing>("fort gun")), () => ModDo(ModsFortifiedPart("MapComponent_StrikePlanner"), "OwnerOf", Marked<Thing>("fort gun")) is 990, 12);

        yield return new("host: why a sortie waits", () => { var at = Marked<Thing>("fort strike"); Select(at); Meanwhile("fort blocked", at); }, () => ModGet(ModsFortifiedAll(Mission(), "sorties")[0], "blocked") is "the gate is shut", 12);

        yield return new("Fortified.CompStrikeConsole::ApplyAdjustment", () =>
        {
            var at = ModsFortifiedComp("fort strike", strike); var waves = (IList)ModDo(at, "AdjustmentCopy")!; if (waves.Count != 1) throw new Exception($"{waves.Count} waves before");
            var slots = ModGet<IList>(waves[0]!, "slots"); var last = slots[1]!; slots.RemoveAt(1);
            var second = ModsFortifiedNew("StrikeWave"); ModGet<IList>(second, "slots").Add(last); waves.Add(second);
            ModDo(at, "ApplyAdjustment", waves, null);
        }, () => ModsFortifiedAll(Mission(), "waves") is { Count: 2 } waves && ModsFortifiedAll(waves[0], "slots") is { Count: 1 } first && ModGet(first[0], "state")!.ToString() == "Launched"
            && ModsFortifiedAll(waves[1], "slots") is { Count: 1 } then && ModGet(then[0], "state")!.ToString() == "Queued", 10);

        yield return new("host: a gun takes aim", () => { var at = Marked<Thing>("fort gun"); Select(at); Meanwhile("fort aims", at); },
            () => ModsFortifiedComp("fort gun", gun) is var comp && ModGet<bool>(comp, "IsSustainedFiring") && ModGet<int>(comp, "warmupEndTick") > Find.TickManager.TicksGame + 1000, 12);

        // ---- the guest lands a ship

        // The last one, because a map goes away and the guest gets the whole world again. The host would show its film now if this were its own landing.
        IntVec3 deck = default, moved = default; PlanetTile home = default; long chosen = 0; bool film = false;
        yield return new("Fortified.WorldObject_TransferShip::<GetGizmos>b__69_0 + Designator_LandTransferShip", () =>
        {
            Messages.liveMessages.Clear(); deck = Marked<Thing>("fort deck").Position; home = Marked<Thing>("fort chair").Map.Tile; Meanwhile("fort films on");
            Click(ModsFortifiedShip() ?? throw new Exception("there is no ship"), "WorldObject_TransferShip.<GetGizmos>b__69_0");
        }, Then(() => ModsFortifiedLanding() != null, Once(() => chosen = Stopwatch.GetTimestamp()), () => Stopwatch.GetElapsedTime(chosen).TotalSeconds > 1, () =>
        {
            var tool = ModsFortifiedLanding() ?? throw new Exception("the tool for landing is gone"); var site = Find.CurrentMap; if (site.Tile != home) throw new Exception("the guest looks at another map");
            var middle = ModGet<IntVec3>(tool, "center"); var asked = new object?[] { site, ModGet(tool, "cells"), site.Center + new IntVec3(site.Size.x / 4, 0, 0) - middle, null };
            if (ModDo(ModType("Fortified.TransferLandingUtility"), "TryFindLandingOffset", asked) is not true) throw new Exception("no room for the ship");
            moved = (IntVec3)asked[3]!; if (!tool.CanDesignateCell(middle + moved).Accepted) throw new Exception("the tool cannot be used");
            tool.DesignateSingleCell(middle + moved); return true;
        }, () =>
        {
            film |= ModsFortifiedTold("RimCoop.ShipMoves".Translate().ToString()); if (film) throw new Exception("the host had to watch a landing that a guest has ordered");
            // Somebody may have walked there in the meantime; then the host takes the next free place.
            return ModsFortifiedShip() == null && Marked<Thing>("fort deck") is { Spawned: true } landed && landed.Map.Tile == home && landed.Position.InHorDistOf(deck + moved, 12f);
        }), 100);
    }
}
