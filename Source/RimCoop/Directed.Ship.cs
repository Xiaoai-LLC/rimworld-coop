using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RimCoop;

/// <summary>
/// The grav ship and the old ship to the stars. The cases build on each other, because the game knows one landing at a
/// time: the ship waits for a landing place on the first map, is moved, gives up and flies on to a new map, lands
/// there, and only then the second ship takes off. Until the landing is over the game stands still, as it always does.
/// </summary>
internal static partial class Directed
{
    // ---- host

    static void ShipPrepare()
    {
        Setup("ship: what the game knows", () => { Find.ResearchManager.gravEngineInspected = true; Prefs.PauseOnLoad = false; });
        Setup("ship: film", ShipFilm);
        // With an anchor the colony stays when the second ship leaves.
        Setup("ship: anchor", () => Build("GravAnchor", "anchor"));
        Setup("ship: reactor", () => Build("Ship_Reactor", "reactor"));
        Setup("ship: ship to the stars", ShipToTheStars);
        // Only one engine at a time: the parts of a ship are out of order as long as any other engine of the map is too far away.
        Setup("ship: ship that lands", () =>
        {
            var engine = ShipBuild("landing", out var at); engine.RenamableLabel = "Albatros";
            var traveller = Mark(Colonist(), "traveller"); GenSpawn.Spawn(traveller, at + new IntVec3(7, 0, 4), map);
            engine.launchInfo = new LaunchInfo { pilot = traveller, quality = 1f };
            var ship = GravshipUtility.GenerateGravship(engine);
            GravshipUtility.TravelTo(ship, map.Tile, map.Tile); GravshipUtility.ArriveExistingMap(ship);
            Find.DesignatorManager.Deselect();
            if (Find.GravshipController is not { landingMarker: { Spawned: false }, landingMap: not null }) throw new Exception("the ship does not wait for a place to land");
        });
        Setup("ship: ship that takes off", () =>
        {
            var engine = ShipBuild("flying", out _); engine.launchInfo = new LaunchInfo { quality = 1f };
            if (engine.MaxLaunchDistance < 5 || engine.TotalFuel < 300f) throw new Exception($"it cannot fly: range {engine.MaxLaunchDistance}, fuel {engine.TotalFuel}, parts {engine.GravshipComponents.Count}, floor {engine.ValidSubstructure.Count}");
        });
    }

    /// <summary>A clean piece of open ground that nothing else uses. The corner with the lowest coordinates.</summary>
    static IntVec3 ShipPlace(int width, int height)
    {
        bool Free(IntVec3 c, bool open) => map.edificeGrid[c] is not { } wall ? map.terrainGrid.FoundationAt(c) == null && c.GetFirstPawn(map) == null && (!open || c.GetRoof(map) == null) : !open && wall.def.building.isNaturalRock;
        foreach (bool open in new[] { true, false })
            foreach (var cell in map.AllCells.Where(c => !c.InHorDistOf(map.Center, 16f)).OrderBy(c => c.DistanceToSquared(map.Center)))
            {
                var rect = new CellRect(cell.x, cell.z, width, height);
                if (!rect.ExpandedBy(12).InBounds(map) || rect.Cells.Any(c => !Free(c, open))) continue;
                foreach (var c in rect.Cells.ToList())
                {
                    foreach (var thing in c.GetThingList(map).ToList()) if (thing.def.destroyable) thing.Destroy();
                    map.terrainGrid.SetTerrain(c, TerrainDefOf.Soil); map.roofGrid.SetRoof(c, null); map.fogGrid.Unfog(c);
                }
                return cell;
            }
        throw new Exception($"no open ground of {width} x {height}");
    }

    /// <summary>Puts a building down by its corner with the lowest coordinates.</summary>
    static T ShipPart<T>(string def, IntVec3 corner, string? mark = null) where T : Thing
    {
        var kind = ThingDef.Named(def); var made = ThingMaker.MakeThing(kind, kind.MadeFromStuff ? GenStuff.DefaultStuffFor(kind) : null);
        if (kind.CanHaveFaction) made.SetFactionDirect(Faction.OfPlayer);
        var min = GenAdj.OccupiedRect(corner, Rot4.North, kind.Size).Min;
        GenSpawn.Spawn(made, corner + (corner - min), map, Rot4.North);
        if (made.TryGetComp<CompRefuelable>() is { } fuel) fuel.Refuel(fuel.Props.fuelCapacity);
        if (mark != null) Mark(made, mark);
        return (T)made;
    }

    /// <summary>A small grav ship of 9 x 9. With more than 90 cells the game would ask for a name by itself.</summary>
    static Building_GravEngine ShipBuild(string name, out IntVec3 at)
    {
        // The thrusters blow to the south, so that side stays free.
        at = ShipPlace(13, 20) + new IntVec3(2, 0, 9);
        foreach (var c in new CellRect(at.x, at.z, 9, 9).Cells) map.terrainGrid.SetFoundation(c, TerrainDefOf.Substructure);
        var engine = ShipPart<Building_GravEngine>("GravEngine", at + new IntVec3(3, 0, 5), name + " engine");
        ShipPart<Building>("PilotConsole", at + new IntVec3(3, 0, 2), name + " console");
        ShipPart<Building>("LargeChemfuelTank", at + new IntVec3(0, 0, 5), name + " tank");
        ShipPart<Building>("SmallThruster", at + new IntVec3(1, 0, 0)); ShipPart<Building>("SmallThruster", at + new IntVec3(7, 0, 0));
        return engine;
    }

    /// <summary>Everything that the ship to the stars has to have, in one piece, with its reactor running and somebody asleep on board.</summary>
    static void ShipToTheStars()
    {
        var at = ShipPlace(21, 12) + new IntVec3(2, 0, 2);
        var reactor = ShipPart<Building>("Ship_Reactor", at); ShipPart<Building>("Ship_Beam", at + new IntVec3(6, 0, 0));
        foreach (int x in new[] { 8, 11, 14 }) ShipPart<Building>("Ship_Engine", at + new IntVec3(x, 0, 0));
        var core = ShipPart<Building_ShipComputerCore>("Ship_ComputerCore", at + new IntVec3(8, 0, 4), "core"); ShipPart<Building>("Ship_SensorCluster", at + new IntVec3(10, 0, 4));
        var casket = ShipPart<Building_CryptosleepCasket>("Ship_CryptosleepCasket", at + new IntVec3(6, 0, 6));
        if (!casket.TryAcceptThing(Colonist(), allowSpecialEffects: false)) throw new Exception("nobody fits into the casket");
        reactor.GetComp<CompHibernatable>().State = HibernatableStateDefOf.Running;
        var missing = ShipUtility.LaunchFailReasons(core).ToList(); if (missing.Count > 0) throw new Exception(string.Join(", ", missing));
    }

    /// <summary>
    /// Before a ship flies the game takes a picture of it, and it waits for that picture. A game without a window never
    /// draws one, so the host would stand still for ever. There a grey picture does, and the film is left out.
    /// </summary>
    static void ShipFilm()
    {
        var harmony = new Harmony("rimcoop.directed.ship");
        harmony.Patch(AccessTools.Method(typeof(ShipCountdown), nameof(ShipCountdown.ShipCountdownUpdate)), prefix: new HarmonyMethod(typeof(Directed), nameof(ShipStays)));
        if (!AutoTest.Headless) return;
        Prefs.GravshipCutscenes = false;
        harmony.Patch(AccessTools.Method(typeof(GravshipCapturer), nameof(GravshipCapturer.BeginGravshipRender)), prefix: new HarmonyMethod(typeof(Directed), nameof(ShipPicture)));
        harmony.Patch(AccessTools.Method(typeof(GravshipCapturer), nameof(GravshipCapturer.BeginTerrainRender)), prefix: new HarmonyMethod(typeof(Directed), nameof(ShipGround)));
        harmony.Patch(AccessTools.Method(typeof(WorldComponent_GravshipController), nameof(WorldComponent_GravshipController.WorldComponentUpdate)), prefix: new HarmonyMethod(typeof(Directed), nameof(ShipButtons)));
    }

    /// <summary>If nobody stops the countdown, the host does it at the last moment: the game must not end here.</summary>
    static void ShipStays() { if (ShipCountdown.timeLeft is > 0f and < 0.7f) { RimCoopMod.Say("DIRECT the host had to stop the ship to the stars"); ShipCountdown.CancelCountdown(); } }

    /// <summary>What drawing the landing buttons does besides.</summary>
    static void ShipButtons(WorldComponent_GravshipController __instance) { if (__instance.landingMarker != null) __instance.MoveDesignator(); }

    static bool ShipPicture(GravshipCapturer __instance, Building_GravEngine __0, Action<Capture> __1) => ShipDrawn(__instance, __0, CellRect.FromCellList(__0.ValidSubstructure).ExpandedBy(1), __1);
    static bool ShipGround(GravshipCapturer __instance, CellRect __0, Action<Capture> __1) => ShipDrawn(__instance, null, __0, __1);
    static bool ShipDrawn(GravshipCapturer capturer, Building_GravEngine? engine, CellRect rect, Action<Capture> next)
    {
        RimCoopMod.Say("DIRECT the host takes a picture of " + (engine != null ? "the ship" : "the ground")); var sizes = Find.CameraDriver.config.sizeRange;
        if (engine != null) GravshipCapturer.GravshipCaptureBounds = rect;
        capturer.captureInProgress = new Capture(engine)
        {
            capture = new SavedTexture2D(new Texture2D(4, 4, TextureFormat.ARGB32, false)), captureBounds = rect, captureCenter = rect.CenterVector3,
            drawSize = new Vector3(rect.Width, 1f, rect.Height), minCameraSize = sizes.max / 2f, maxCameraSize = sizes.max,
        };
        capturer.onComplete = next; capturer.IsCaptureComplete = false; capturer.framesToWait = 1;
        return false;
    }

    // ---- guest

    /// <summary>The map that the colony started on, and the place that was chosen for the ship.</summary>
    static int shipHome; static IntVec3 shipCell;

    static WorldComponent_GravshipController ShipControl => Find.GravshipController;
    static Building_GravEngine? ShipEngine(string name) => Find.Maps.SelectMany(m => m.listerThings.ThingsOfDef(ThingDefOf.GravEngine)).FirstOrDefault(t => t.questTags?.Contains($"coop:{name} engine") ?? false) as Building_GravEngine;
    static GravshipLandingMarker? ShipMarker() => Find.Maps.SelectMany(m => m.listerThings.ThingsOfDef(ThingDefOf.GravshipLandingMarker)).FirstOrDefault() as GravshipLandingMarker;
    static CompPilotConsole ShipConsole(string name) => Marked<ThingWithComps>(name + " console").GetComp<CompPilotConsole>();

    static IEnumerable<Case> ShipCases()
    {
        // OK in the window that asks for a name.
        yield return new("RimCoop.Commands::NameGravship", () =>
        {
            var window = new Dialog_NamePlayerGravship(Marked<Building_GravEngine>("flying engine")); Find.WindowStack.Add(window);
            window.curName = "Abendstern"; window.Named(window.curName); Find.WindowStack.TryRemove(window);
        }, () => ShipEngine("flying") is { nameHidden: false, RenamableLabel: "Abendstern" });

        // OK in the window behind the pencil of the pilot console.
        yield return new("RimWorld.Building_GravEngine::set_RenamableLabel", () =>
        {
            var console = ShipConsole("flying"); Select(console.parent);
            var window = new Dialog_RenameGravship(console.engine ?? throw new Exception("the console does not know its engine")); Find.WindowStack.Add(window);
            window.curName = "Morgenrot"; window.renaming.RenamableLabel = window.curName; window.OnRenamed(window.curName); Find.WindowStack.TryRemove(window);
        }, () => ShipEngine("flying") is { RenamableLabel: "Morgenrot" });

        yield return new("RimWorld.ShipUtility::StartupHibernatingParts", () =>
        {
            Click(Marked<Building>("reactor"), "ShipStartupGizmos"); string yes = "Confirm".Translate();
            var options = Open<Dialog_NodeTree>().curNode.options; (options.Find(o => o.text == yes) ?? throw new Exception("no such answer, only: " + string.Join(" | ", options.Select(o => o.text)))).Activate();
        }, () => Marked<Building>("reactor").GetComp<CompHibernatable>().State == HibernatableStateDefOf.Starting);

        // Seven seconds later the game would be over, so the next case has to follow at once. The host has a last resort in ShipStays.
        yield return new("RimWorld.Building_ShipComputerCore::TryLaunch", () => Click(Marked<Building>("core"), "TryLaunch"), () => ShipCountdown.CountingDown, 3f);
        // Opening the menu stops it.
        yield return new("RimWorld.ShipCountdown::CancelCountdown", () =>
        {
            if (!ShipCountdown.CountingDown) throw new Exception("nothing is counting down");
            Find.MainTabsRoot.SetCurrentTab(MainButtonDefOf.Menu, playSound: false);
        }, () => !ShipCountdown.CountingDown, 3f);

        // "Choose landing area", turned once with the key, and a click on the map.
        yield return new("RimCoop.Commands::PlaceGravship", () =>
        {
            CameraJumper.TryHideWorld(); var here = Find.CurrentMap; shipHome = here.uniqueID;
            if (ShipControl.landingMarker == null) throw new Exception("no ship is waiting for a place to land");
            var designator = ShipControl.MoveDesignator(); Find.DesignatorManager.Select(designator); var marker = designator.marker;
            marker.GravshipRotation = marker.GravshipRotation.Rotated(RotationDirection.Clockwise);
            foreach (var cell in here.AllCells.OrderBy(c => c.DistanceToSquared(here.Center)))
            {
                if (!designator.CanDesignateCell(cell).Accepted) continue;
                shipCell = PrefabUtility.GetRoot(designator.GetSizeRotAdjustedCell(cell), marker.gravship.Bounds.Size, marker.GravshipRotation);
                designator.DesignateSingleCell(cell); return;
            }
            throw new Exception("the ship fits nowhere on this map");
        }, () => ShipMarker() is { } marker && marker.Position == shipCell && marker.GravshipRotation == Rot4.East && ShipControl.landingMarker == marker, 10f);

        // "Abort landing". The host makes a new map, saves, and the guest loads everything again.
        yield return new("Verse.WorldComponent_GravshipController::AbortLanding", () =>
        {
            var control = ShipControl; if (control is not { landingMap: not null, landingMarker: not null }) throw new Exception("there is no landing to give up");
            Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation("AbortLandConfirmation".Translate(), control.AbortLanding)); Confirm();
        }, () => ShipMarker() is { } marker && marker.Map.uniqueID != shipHome && ShipControl is { landingMap: null } control && control.landingMarker == marker, 120f);

        // "Confirm landing" on the new map.
        yield return new("RimCoop.Commands::LandGravship", () =>
        {
            var control = ShipControl; var designator = control.MoveDesignator(); var marker = control.landingMarker ?? throw new Exception("no ship is waiting for a place to land");
            CameraJumper.TryJump(marker, CameraJumper.MovementMode.Cut);
            if (!marker.Spawned || Find.DesignatorManager.SelectedDesignator == designator) throw new Exception("the game would say that no place is chosen");
            marker.BeginLanding(control); control.landingMarker = null; SoundDefOf.Gravship_Land.PlayOneShotOnCamera();
        }, () => ShipMarker() == null && ShipEngine("landing") is { } engine && engine.Map.uniqueID != shipHome && Marked<Pawn>("traveller").Map == engine.Map, 60f);

        // The last one: from here on the host's game stands still until the ship is in the air. What the guest sees when the ritual is over, and "Next".
        yield return new("RimWorld.CompPilotConsole+<>c__DisplayClass14_1::<StartChoosingDestination_NewTemp>b__5", () =>
        {
            var console = ShipConsole("flying"); CameraJumper.TryJump(console.parent, CameraJumper.MovementMode.Cut);
            console.StartChoosingDestination_NewTemp(); var picker = Find.TilePicker; if (!picker.Active) throw new Exception("the console does not know its engine");
            var tile = ShipFar(console.parent.Map.Tile, Math.Min(console.engine.MaxLaunchDistance, 25), picker.validator); Find.WorldInterface.SelectedTile = tile;
            picker.StopTargetingInt(); picker.tileChosen(tile);
            if (Find.WindowStack.WindowOfType<Dialog_MessageBox>() != null) Confirm();
        }, () => Find.WorldObjects.AllWorldObjects.Any(o => o is Gravship { Engine: { } engine } && (engine.questTags?.Contains("coop:flying engine") ?? false)), 60f);
    }

    /// <summary>The farthest place that the ship may fly to, so that it is still on its way when the test ends.</summary>
    static PlanetTile ShipFar(PlanetTile from, int steps, Func<PlanetTile, bool> allowed)
    {
        var all = new List<PlanetTile> { from }; var seen = new HashSet<PlanetTile> { from }; var next = new List<PlanetTile>();
        for (int step = 0, at = 0; step < steps; step++)
            for (int end = all.Count; at < end; at++)
            {
                next.Clear(); Find.WorldGrid.GetTileNeighbors(all[at], next);
                foreach (var tile in next) if (seen.Add(tile)) all.Add(tile);
            }
        for (int i = all.Count - 1; i > 0; i--) if (!Find.WorldObjects.AnyWorldObjectAt(all[i]) && allowed(all[i])) return all[i];
        throw new Exception($"the ship can fly nowhere within {steps} tiles");
    }
}
