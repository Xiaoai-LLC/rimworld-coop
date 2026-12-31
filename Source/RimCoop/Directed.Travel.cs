using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace RimCoop;

/// <summary>Caravans, transport pods and shuttles.</summary>
internal static partial class Directed
{
    // ---- host

    static PlanetTile TravelFree(PlanetTile from, int near)
    {
        if (!TileFinder.TryFindPassableTileWithTraversalDistance(from, near, near + 4, out var tile, t => !Find.WorldObjects.AnyWorldObjectAt(t)) || !tile.Valid) throw new Exception($"no free tile {near} steps from {from}");
        return tile;
    }

    /// <summary>A building under the open sky, wherever the map has room for it.</summary>
    static T TravelBuild<T>(string def, string mark) where T : Thing
    {
        var made = Build(def, mark);
        foreach (var cell in made.OccupiedRect().ExpandedBy(2).ClipInsideMap(map)) if (cell.Roofed(map)) map.roofGrid.SetRoof(cell, null);
        return made as T ?? throw new Exception($"{def} is a {made.GetType().Name}");
    }

    static Pawn TravelBeside(Pawn pawn, Thing place, string mark)
    {
        GenSpawn.Spawn(pawn, CellFinder.RandomClosewalkCellNear(place.InteractionCell, map, 1), map);
        return Mark(pawn, mark);
    }

    static Pawn TravelPilot()
    {
        for (int i = 0; i < 40; i++) { var pawn = Colonist(); if (!StatDefOf.PilotingAbility.Worker.IsDisabledFor(pawn) && pawn.GetStatValue(StatDefOf.PilotingAbility) > 0.1f) return pawn; }
        throw new Exception("nobody can fly");
    }

    static Thing TravelGoods(ThingDef def, int count) { var goods = ThingMaker.MakeThing(def); goods.stackCount = count; return goods; }

    /// <summary>A shuttle of the empire that has landed and waits, as after a quest or a permit has called it.</summary>
    static Building TravelShuttle(string mark, bool permit)
    {
        var shuttle = TravelBuild<Building>("Shuttle", mark); shuttle.SetFaction(null);
        var comp = shuttle.TryGetComp<CompShuttle>(); comp.permitShuttle = permit; comp.acceptChildren = true;
        var ship = TransportShipMaker.MakeTransportShip(TransportShipDefOf.Ship_Shuttle, null, shuttle);
        ship.AddJob(ShipJobDefOf.WaitForever); ship.Start();
        if (ship.curJob is not ShipJob_Wait) throw new Exception("the shuttle does not wait");
        return shuttle;
    }

    static Caravan TravelCaravan(PlanetTile tile, params Pawn[] people)
    {
        var caravan = CaravanMaker.MakeCaravan(people, Faction.OfPlayer, tile, addToWorldPawnsIfNotAlready: true);
        CaravanInventoryUtility.GiveThing(caravan, TravelGoods(ThingDefOf.MealSurvivalPack, 10));
        return caravan;
    }

    /// <summary>A caravan that is being formed. Its people stand still, so it stays like this until the guest does something.</summary>
    static void TravelForm(List<TransferableOneWay> goods, params Pawn[] people)
    {
        var from = people[0].Position; var to = TravelFree(map.Tile, 3);
        if (!RCellFinder.TryFindClosestEdgeCellTo(from, map, out var exit)) throw new Exception("no way off the map");
        CaravanFormingUtility.StartFormingCaravan(people.ToList(), new List<Pawn>(), Faction.OfPlayer, goods, from, exit, CaravanExitMapUtility.BestExitTileToGoTo(to, map), to);
        foreach (var pawn in people)
        {
            if (!pawn.IsFormingCaravan()) throw new Exception(pawn + " does not go along");
            pawn.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Wait, 10000000), JobCondition.InterruptForced, tag: JobTag.Misc);
        }
    }

    static void TravelPrepare()
    {
        PlanetTile Tile(int near) => TravelFree(map.Tile, near);
        var home = map.mapPawns.FreeColonistsSpawned[0].Position;

        // On the map: the colony's own shuttles.
        Setup("shuttle with fuel aboard", () => TravelBuild<Building_PassengerShuttle>("PassengerShuttle", "t fuel ship").TransporterComp.innerContainer.TryAdd(TravelGoods(ThingDefOf.Chemfuel, 100)));
        Setup("shuttle to launch", () =>
        {
            var ship = TravelBuild<Building_PassengerShuttle>("PassengerShuttle", "t launch ship");
            if (!ship.TransporterComp.innerContainer.TryAdd(Mark(TravelPilot(), "t pilot"))) throw new Exception("the pilot is not in");
            TransporterUtility.InitiateLoading(Gen.YieldSingle(ship.TransporterComp));
        });
        Setup("shuttle to load", () => TravelBeside(Colonist(), TravelBuild<Building_PassengerShuttle>("PassengerShuttle", "t load ship"), "t loader"));
        Setup("shuttle half loaded", () =>
        {
            var ship = TravelBuild<Building_PassengerShuttle>("PassengerShuttle", "t half ship"); var load = ship.TransporterComp;
            var wood = TravelGoods(ThingDefOf.WoodLog, 75); GenSpawn.Spawn(wood, ship.InteractionCell, map);
            load.innerContainer.TryAdd(TravelGoods(ThingDefOf.Steel, 50));
            TransporterUtility.InitiateLoading(Gen.YieldSingle(load));
            var rest = new TransferableOneWay(); rest.things.Add(wood); load.AddToTheToLoadList(rest, 60);
        });

        // On the map: shuttles of the empire.
        Setup("shuttle to enter", () => TravelBeside(Colonist(), TravelShuttle("t enter ship", permit: true), "t boarder"));
        Setup("shuttle to dismiss", () => TravelShuttle("t dismiss ship", permit: true));
        Setup("shuttle to send", () => TravelShuttle("t send ship", permit: false));
        Setup("shuttle to fly", () =>
        {
            var load = TravelShuttle("t permit ship", permit: true).TryGetComp<CompTransporter>();
            if (!load.innerContainer.TryAdd(Mark(Colonist(), "t passenger"))) throw new Exception("the passenger is not in");
            TransporterUtility.InitiateLoading(Gen.YieldSingle(load));
        });
        Setup("shuttle for somebody", () =>
        {
            var shuttle = TravelShuttle("t wanting ship", permit: false);
            shuttle.TryGetComp<CompShuttle>().requiredPawns.Add(TravelBeside(Colonist(), shuttle, "t wanted"));
        });

        // On the map: the rest.
        Setup("packing spot", () => TravelBuild<Building>("CaravanPackingSpot", "t spot"));
        Setup("launcher", () => TravelBuild<Building>("PodLauncher", "t launcher"));
        Setup("gene bank", () =>
        {
            if (!TravelBuild<Building>("GeneBank", "t bank").TryGetComp<CompGenepackContainer>().innerContainer.TryAdd(Mark(ThingMaker.MakeThing(ThingDefOf.Genepack), "t pack"))) throw new Exception("the pack is not in");
        });

        // In the world.
        Setup("caravan to split", () => TravelCaravan(Tile(2), Mark(Colonist(), "t split a"), Mark(Colonist(), "t split b")));
        Setup("caravans to merge", () => { var tile = Tile(2); TravelCaravan(tile, Mark(Colonist(), "t merge a")); TravelCaravan(tile, Mark(Colonist(), "t merge b")); });
        Setup("caravan with weapons", () =>
        {
            var bearer = Mark(Colonist(), "t bearer"); bearer.equipment.DestroyAllEquipment();
            bearer.equipment.AddEquipment((ThingWithComps)ThingMaker.MakeThing(ThingDef.Named("Gun_Revolver")));
            // Some of these swords never bond, and then nothing is asked.
            var sword = Enumerable.Range(0, 60).Select(_ => ThingMaker.MakeThing(ThingDef.Named("MeleeWeapon_MonoSwordBladelink"))).First(s => s.TryGetComp<CompBladelinkWeapon>().Biocodable);
            CaravanInventoryUtility.GiveThing(TravelCaravan(Tile(2), bearer), sword);
        });
        Setup("caravan with shuttle", () =>
        {
            var ship = TravelBuild<Building_PassengerShuttle>("PassengerShuttle", "t road ship"); ship.DeSpawn();
            var caravan = TravelCaravan(Tile(2), Mark(Colonist(), "t driver"));
            CaravanInventoryUtility.GiveThing(caravan, ship); CaravanInventoryUtility.GiveThing(caravan, TravelGoods(ThingDefOf.Chemfuel, 100)); caravan.RecacheInventory();
            if (caravan.Shuttle != ship) throw new Exception("the caravan has no shuttle");
        });
        Setup("caravan at a town", () =>
        {
            var towns = Find.WorldObjects.Settlements.Where(s => s.Faction != Faction.OfPlayer && s.Tile.Layer == map.Tile.Layer && !s.HasMap).OrderBy(s => Find.WorldGrid.ApproxDistanceInTiles(map.Tile, s.Tile)).ToList();
            var town = towns.Find(s => s.Visitable) ?? towns.Find(s => !s.Faction.def.permanentEnemy) ?? throw new Exception("no town would trade");
            if (!town.Visitable) town.Faction.SetRelationDirect(Faction.OfPlayer, FactionRelationKind.Neutral, canSendHostilityLetter: false);
            var wish = town.GetComponent<TradeRequestComp>(); wish.requestThingDef = ThingDefOf.WoodLog; wish.requestCount = 20; wish.expiration = Find.TickManager.TicksGame + 1800000;
            CaravanInventoryUtility.GiveThing(TravelCaravan(town.Tile, Mark(Colonist(), "t trader")), TravelGoods(ThingDefOf.WoodLog, 50));
        });
        Setup("noble on the road", () =>
        {
            if (Faction.OfEmpire.HostileTo(Faction.OfPlayer)) Faction.OfEmpire.SetRelationDirect(Faction.OfPlayer, FactionRelationKind.Neutral, canSendHostilityLetter: false);
            Pawn Noble(string mark)
            {
                var noble = Mark(Colonist(), mark);
                noble.royalty.SetTitle(Faction.OfEmpire, DefDatabase<RoyalTitleDef>.GetNamed("Knight"), grantRewards: false, sendLetter: false);
                noble.royalty.SetFavor(Faction.OfEmpire, 40, notifyOnFavorChanged: false);
                foreach (var permit in new[] { "SteelDrop", "CallTransportShuttle" }) noble.royalty.AddPermit(DefDatabase<RoyalTitlePermitDef>.GetNamed(permit), Faction.OfEmpire);
                return noble;
            }
            TravelCaravan(Tile(2), Noble("t noble"), Noble("t other noble"));
        });
        Setup("camp", () =>
        {
            var tile = Tile(4); var caravan = TravelCaravan(tile, Mark(Colonist(), "t camp goes"), Mark(Colonist(), "t camp stays"));
            try
            {
                var camp = GetOrGenerateMapUtility.GetOrGenerateMap(tile, new IntVec3(110, 1, 110), WorldObjectDefOf.Camp);
                camp.Parent.SetFaction(Faction.OfPlayer);
                CaravanEnterMapUtility.Enter(caravan, camp, CaravanEnterMode.Center, CaravanDropInventoryMode.DoNotDrop, draftColonists: false, c => c.GetRoom(camp) is { CellCount: >= 600 } && !c.GetTerrain(camp).IsWater);
            }
            finally { Current.Game.CurrentMap = map; }
            // A bad knife in the bag and a good one on the ground.
            Thing Knife(QualityCategory quality, string mark) { var knife = ThingMaker.MakeThing(ThingDef.Named("MeleeWeapon_Knife"), ThingDefOf.Steel); knife.TryGetComp<CompQuality>().SetQuality(quality, ArtGenerationContext.Colony); return Mark(knife, mark); }
            var goes = Marked<Pawn>("t camp goes"); goes.inventory.innerContainer.TryAdd(Knife(QualityCategory.Awful, "t bad knife"));
            GenSpawn.Spawn(Knife(QualityCategory.Masterwork, "t good knife"), goes.Position, goes.Map); if (!Marked<Thing>("t good knife").Spawned) throw new Exception("no knife on the ground");
        });

        // On the map: caravans that are being formed. After all buildings, which clear the ground they need.
        Setup("forming caravan 1", () =>
        {
            var guide = Mark(Put(Colonist(), home), "t guide"); var lost = Mark(Put(Colonist(), guide.Position, 5), "t lost");
            var steel = new TransferableOneWay();
            for (int i = 0; i < 3; i++) { if (!GenPlace.TryPlaceThing(TravelGoods(ThingDefOf.Steel, 75), guide.Position, map, ThingPlaceMode.Near, out var bars)) throw new Exception("no room for steel"); steel.things.Add(bars); }
            steel.AdjustTo(200);
            TravelForm(new List<TransferableOneWay> { steel }, guide, lost);
        });
        Setup("forming caravan 2", () => TravelForm(new List<TransferableOneWay>(), Mark(Put(Colonist(), home), "t stayer")));
        Setup("late", () => Mark(Put(Colonist(), home), "t late"));
        Setup("walker", () => Mark(Put(Colonist(), home), "t walker"));

        // Otherwise the others would load what the cases are about.
        Setup("nobody hauls", () => { foreach (var pawn in map.mapPawns.FreeColonistsSpawned.ToList()) if (pawn.workSettings is { EverWork: true }) pawn.workSettings.Disable(WorkTypeDefOf.Hauling); });
    }

    // ---- guest

    /// <summary>Selects something and presses its button with exactly this label of the game.</summary>
    static void TravelClick(object of, string key)
    {
        Select(of); TravelPress(of, key);
    }
    static void TravelPress(object of, string key)
    {
        string label = key.Translate(); var all = Gizmos(of).OfType<Command>().ToList();
        var button = all.Find(c => c.defaultLabel == label) ?? throw new Exception($"{of} has no button '{label}', only: {string.Join(" | ", all.Select(c => c.defaultLabel))}");
        if (button.Disabled) throw new Exception($"the button '{label}' of {of} is disabled: {button.disabledReason}");
        button.ProcessInput(new Event { type = EventType.Used });
    }

    static bool TravelAsked => Find.WindowStack.WindowOfType<Dialog_MessageBox>() != null;

    /// <summary>What a click on a tile does while a destination is being chosen.</summary>
    static void TravelAim(PlanetTile tile)
    {
        var targeter = Find.WorldTargeter; if (!targeter.IsTargeting) throw new Exception("no destination is being asked for");
        var target = new GlobalTargetInfo(tile);
        if (targeter.canSelectTarget != null && !targeter.canSelectTarget(target) || !targeter.action(target)) throw new Exception("this destination is not taken: " + (Find.WindowStack.WindowOfType<FloatMenu>()?.options.Select(o => o.Label).ToCommaList() ?? Messages.liveMessages.LastOrDefault()?.text));
        targeter.StopTargeting();
        if (TravelAsked) Confirm();
    }

    /// <summary>The OK of a slider.</summary>
    static void TravelSlide(int value)
    {
        var slider = Open<Dialog_Slider>(); slider.curValue = Mathf.Clamp(value, slider.from, slider.to);
        slider.Close(); slider.confirmAction(slider.curValue);
    }

    /// <summary>What the button of the first noble says.</summary>
    static string TravelHelp(string permit) => DefDatabase<RoyalTitlePermitDef>.GetNamed(permit).LabelCap + " (" + Marked<Pawn>("t noble").LabelShort + ")";
    static int TravelIron => CaravanInventoryUtility.AllInventoryItems(TravelCaravanOf("t noble")).Where(t => t.def == ThingDefOf.Steel).Sum(t => t.stackCount);
    static Caravan TravelCaravanOf(string mark) => Marked<Pawn>(mark).GetCaravan() ?? throw new Exception(mark + " is in no caravan");
    static bool TravelLeft(int caravan) => !Find.WorldObjects.Caravans.Exists(c => c.ID == caravan);
    static bool TravelGone(string mark) => !Everything().Any(t => t.Spawned && (t.questTags?.Contains("coop:" + mark) ?? false));

    static TransferableOneWay TravelRow(List<TransferableOneWay> rows, Pawn pawn) => rows.Find(r => r.things.Contains(pawn)) ?? throw new Exception(pawn + " is not on the list");

    /// <summary>The window has made way for the world, where the route is planned. Sets a destination and presses Accept.</summary>
    static Dialog_FormCaravan TravelRoute(PlanetTile tile)
    {
        var planner = Find.WorldRoutePlanner; var window = planner.currentFormCaravanDialog ?? throw new Exception("no route is being planned");
        planner.TryAddWaypoint(tile, playSound: false); if (planner.waypoints.Count < 2) throw new Exception("the destination is not taken");
        Find.WindowStack.Add(window); window.Notify_ChoseRoute(planner.waypoints[1].Tile); planner.Stop();
        return window;
    }

    /// <summary>The button beside a row of the tab of a caravan that is being formed.</summary>
    static void TravelRemove(Pawn pawn, TransferableOneWay row)
    {
        Select(pawn); var tab = pawn.GetInspectTabs().OfType<ITab_Pawn_FormingCaravan>().First(); var def = row.AnyThing.GetInnerIfMinified().def;
        var kind = typeof(ITab_Pawn_FormingCaravan).GetNestedTypes(AccessTools.all).First(k => k.GetMethods(AccessTools.all).Any(m => m.Name.Contains("DoDropThing")));
        var closure = Activator.CreateInstance(kind)!;
        foreach (var field in kind.GetFields(AccessTools.all))
        {
            object? value = field.FieldType == typeof(ITab_Pawn_FormingCaravan) ? tab : field.FieldType == typeof(Thing) ? row.things.Count == 1 ? row.things[0] : null
                : field.FieldType == typeof(ThingDef) ? def : field.FieldType == typeof(int) ? row.CountToTransfer : throw new Exception("what is " + field);
            field.SetValue(closure, value);
        }
        var drop = (Action<int>)Delegate.CreateDelegate(typeof(Action<int>), closure, kind.GetMethods(AccessTools.all).First(m => m.Name.Contains("DoDropThing")));
        Find.WindowStack.Add(new Dialog_Slider("RemoveSliderText".Translate(def.label), 1, row.CountToTransfer, drop));
    }
    static TransferableOneWay? TravelSteel(Pawn pawn) => (pawn.GetLord()?.LordJob as LordJob_FormAndSendCaravan)?.transferables.Find(t => t.HasAnyThing && t.ThingDef == ThingDefOf.Steel);
    static TransferableOneWay? TravelWood(CompTransporter load) => load.leftToLoad?.Find(t => t.HasAnyThing && t.ThingDef == ThingDefOf.WoodLog);

    static IEnumerable<Case> TravelCases()
    {
        int before = 0, was = 0; float fuel = 0;

        // ---- caravans that are being formed; first, before their people get tired of standing still

        yield return new("RimWorld.Planet.CaravanFormingUtility::RemovePawnFromCaravan", () => TravelClick(Marked<Pawn>("t lost"), "CommandRemoveFromCaravan"),
            () => !Marked<Pawn>("t lost").IsFormingCaravan() && Marked<Pawn>("t guide").IsFormingCaravan(), 10);
        yield return new("RimWorld.ITab_Pawn_FormingCaravan+<>c__DisplayClass33_0::<DoThingRow>g__DoDropThing|0", () =>
        {
            var guide = Marked<Pawn>("t guide"); var row = TravelSteel(guide) ?? throw new Exception("nothing left to load"); before = row.CountToTransfer;
            TravelRemove(guide, row); TravelSlide(120);
        }, () => (TravelSteel(Marked<Pawn>("t guide"))?.CountToTransfer ?? 0) <= before - 120, 10);
        yield return new("RimWorld.Planet.CaravanFormingUtility::LateJoinFormingCaravan", () =>
        {
            TravelClick(Marked<Pawn>("t late"), "CommandAddToCaravan");
            if (Find.WindowStack.WindowOfType<FloatMenu>() != null) Choose("Caravan".Translate() + " 1");
        }, () => Marked<Pawn>("t late").IsFormingCaravan(), 10);
        yield return new("RimWorld.Planet.CaravanFormingUtility::StopFormingCaravan", () => TravelClick(Marked<Pawn>("t stayer"), "CommandCancelFormingCaravan"), () => !Marked<Pawn>("t stayer").IsFormingCaravan(), 10);
        yield return new("RimWorld.Planet.CaravanFormingUtility::ForceCaravanDepart", () => { TravelClick(Marked<Pawn>("t guide"), "CommandForceCaravanDepart"); Confirm(); },
            () => Marked<Pawn>("t guide") is var guide && (!guide.Spawned || guide.GetLord()?.CurLordToil is LordToil_PrepareCaravan_Leave), 10);
        yield return new("RimCoop.Commands::FormCaravan", () =>
        {
            TravelClick(Marked<Building>("t spot"), "CommandFormCaravan");
            var window = TravelRoute(TravelFree(map.Tile, 3)); TravelRow(window.transferables, Marked<Pawn>("t walker")).AdjustTo(1); window.Notify_TransferablesChanged();
            window.TrySend(); if (TravelAsked) Confirm();
        }, () => Marked<Pawn>("t walker") is var walker && (walker.IsFormingCaravan() || walker.GetCaravan() != null), 15);

        // ---- the colony's own shuttles

        yield return new("RimWorld.Building_PassengerShuttle+<>c__DisplayClass28_0::<GetGizmos>b__2", () =>
        {
            var ship = Marked<Building_PassengerShuttle>("t fuel ship"); fuel = ship.FuelLevel;
            TravelClick(ship, "CommandRefuelShuttleFromCargo"); TravelSlide(40);
        }, () => Marked<Building_PassengerShuttle>("t fuel ship").FuelLevel > fuel + 39);
        yield return new("RimWorld.Building_PassengerShuttle::set_RenamableLabel", () =>
        {
            var ship = Marked<Building_PassengerShuttle>("t fuel ship"); Select(ship);
            var window = new Dialog_RenameBuildingStorage(ship); Find.WindowStack.Add(window); window.curName = "Swallow";
            if (!window.NameIsValid(window.curName).Accepted) throw new Exception("the name is not taken");
            window.renaming.RenamableLabel = window.curName; window.OnRenamed(window.curName); Find.WindowStack.TryRemove(window);
        }, () => Marked<Building_PassengerShuttle>("t fuel ship").RenamableLabel == "Swallow");
        yield return new("RimWorld.CompLaunchable::TryLaunch", () => { TravelClick(Marked<Thing>("t launch ship"), "CommandLaunchGroup"); TravelAim(TravelFree(map.Tile, 5)); }, () => TravelGone("t launch ship"), 10);
        yield return new("RimCoop.Commands::LoadTransporters", () =>
        {
            Click(Marked<Thing>("t load ship"), nameof(Command_LoadToTransporter)); var window = Open<Dialog_LoadTransporters>();
            TravelRow(window.transferables, Marked<Pawn>("t loader")).AdjustTo(1); window.CountToTransferChanged(); window.onAcceptButton(); if (TravelAsked) Confirm();
        }, () => Marked<Building_PassengerShuttle>("t load ship").TransporterComp.LoadingInProgressOrReadyToLaunch, 10);
        yield return new("RimWorld.ITab_ContentsTransporter::OnDropToLoadThing", () =>
        {
            var ship = Marked<Building_PassengerShuttle>("t half ship"); Select(ship); var tab = ship.GetInspectTabs().OfType<ITab_ContentsTransporter>().First();
            var row = TravelWood(ship.TransporterComp) ?? throw new Exception("nothing left to load"); before = row.CountToTransfer;
            // Something was carried in while the slider was open: the list has been made anew, and the slider still has the old row.
            var old = new TransferableOneWay(); old.things.AddRange(row.things); old.AdjustTo(row.CountToTransfer); row = old;
            Find.WindowStack.Add(new Dialog_Slider("RemoveSliderText".Translate(row.ThingDef.label), 1, row.CountToTransfer, count => tab.OnDropToLoadThing(row, count))); TravelSlide(20);
        }, () => TravelWood(Marked<Building_PassengerShuttle>("t half ship").TransporterComp)?.CountToTransfer == before - 20);
        yield return new("RimWorld.CompTransporter::CancelLoad", () =>
        {
            var ship = Marked<Building_PassengerShuttle>("t half ship"); TravelClick(ship, ship.TransporterComp.AnythingLeftToLoad ? "CommandCancelLoad" : "CommandUnload");
        }, () => !Marked<Building_PassengerShuttle>("t half ship").TransporterComp.LoadingInProgressOrReadyToLaunch);

        // ---- shuttles of the empire

        yield return new("RimWorld.CompShuttle+<>c__DisplayClass55_0::<CompFloatMenuOptions>b__0", () => RightClick(Marked<Pawn>("t boarder"), Marked<Thing>("t enter ship"), "EnterShuttle".Translate()),
            () => Marked<Pawn>("t boarder") is var boarder && (!boarder.Spawned || boarder.CurJobDef == JobDefOf.EnterTransporter), 10);
        yield return new("RimWorld.CompShuttle::<CompGetGizmosExtra>b__54_1", () => TravelClick(Marked<Thing>("t wanting ship"), "CommandAutoloadTransporters"), () => Marked<Thing>("t wanting ship").TryGetComp<CompShuttle>().Autoload);
        yield return new("RimWorld.ShipJob_Wait::<GetJobGizmos>b__12_0", () => TravelClick(Marked<Thing>("t dismiss ship"), "CommandShuttleDismiss"), () => TravelGone("t dismiss ship"), 15);
        yield return new("RimWorld.ShipJob_Wait::<GetJobGizmos>b__12_1", () => TravelClick(Marked<Thing>("t send ship"), "CommandSendShuttle"), () => TravelGone("t send ship"), 15);
        yield return new("RimWorld.ShipJob_Wait::Launch", () => { TravelClick(Marked<Thing>("t permit ship"), "CommandLaunchGroup"); TravelAim(TravelFree(map.Tile, 5)); }, () => TravelGone("t permit ship"), 15);

        // ---- the rest of the map

        yield return new("RimWorld.Designator_EjectFuel::DesignateThing", () =>
        {
            var launcher = Marked<Building>("t launcher"); Select(launcher);
            var button = Find.ReverseDesignatorDatabase.Get<Designator_EjectFuel>().CreateReverseDesignationGizmo(launcher) ?? throw new Exception("the fuel cannot be taken out");
            if (button.Disabled) throw new Exception("disabled: " + button.disabledReason); button.ProcessInput(new Event { type = EventType.Used });
        }, () => Marked<Building>("t launcher") is var launcher && (map.designationManager.DesignationOn(launcher, DesignationDefOf.EjectFuel) != null || !launcher.TryGetComp<CompRefuelable>().HasFuel));
        yield return new("RimWorld.ITab_ContentsBase::OnDropThing", () =>
        {
            var bank = Marked<Building>("t bank"); Select(bank); var tab = bank.GetInspectTabs().OfType<ITab_ContentsGenepackHolder>().First(); var pack = Marked<Genepack>("t pack");
            Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation("ConfirmRemoveGenepack".Translate(pack.LabelNoCount), () => tab.OnDropThing(pack, pack.stackCount))); Confirm();
        }, () => Marked<Genepack>("t pack").Spawned);

        // ---- caravans on the road

        yield return new("RimCoop.Commands::SplitCaravan", () =>
        {
            TravelClick(TravelCaravanOf("t split a"), "CommandSplitCaravan"); var window = Open<Dialog_SplitCaravan>();
            TravelRow(window.transferables, Marked<Pawn>("t split b")).AdjustTo(1); window.CountToTransferChanged(); if (window.TrySplitCaravan()) window.Close(doCloseSound: false);
        }, () => TravelCaravanOf("t split a") != TravelCaravanOf("t split b"), 15);
        // Both players had the window open, and the other one was first.
        yield return new("host: an old window to split with looks again", () =>
        {
            var window = new Dialog_SplitCaravan(TravelCaravanOf("t split a")); Find.WindowStack.Add(window); var left = Marked<Pawn>("t split b");
            window.AddToTransferables(left); TravelRow(window.transferables, left).AdjustTo(1); window.CountToTransferChanged();
            if (window.TrySplitCaravan()) throw new Exception("it has gone through"); if (window.transferables.Exists(r => r.things.Contains(left))) throw new Exception("the one who has left is still on the list");
        }, () => true);
        yield return new("refused: RimCoop.Commands::SplitCaravan", () =>
            Orders.Give("SplitCaravan", TravelCaravanOf("t split a"), new List<List<Thing>> { new() { Marked<Pawn>("t split a") }, new() { Marked<Pawn>("t split b") } }, new List<int> { 0, 1 }),
            () => Find.WorldObjects.Caravans.TrueForAll(c => c.PawnsListForReading.Count > 0) && TravelCaravanOf("t split a") != TravelCaravanOf("t split b"), 10);
        yield return new("RimWorld.Planet.CaravanMergeUtility::MergeCaravans", () =>
        {
            var one = TravelCaravanOf("t merge a"); Select(one, TravelCaravanOf("t merge b")); TravelPress(one, "CommandMergeCaravans");
        }, () => TravelCaravanOf("t merge a") == TravelCaravanOf("t merge b"), 15);
        yield return new("RimCoop.Commands::StowCaravanItem", () =>
        {
            var bearer = Marked<Pawn>("t bearer"); var caravan = TravelCaravanOf("t bearer"); Select(caravan); var tab = caravan.GetInspectTabs().OfType<WITab_Caravan_Gear>().First();
            tab.draggedItem = bearer.equipment.Primary ?? throw new Exception("nothing in hand"); tab.MoveDraggedItemToInventory();
        }, () => Marked<Pawn>("t bearer").equipment.Primary == null && CaravanInventoryUtility.AllInventoryItems(TravelCaravanOf("t bearer")).Exists(t => t.def.defName == "Gun_Revolver"), 15);
        yield return new("RimCoop.Commands::EquipCaravanItem + RimWorld.Planet.WITab_Caravan_Gear+<>c__DisplayClass41_0::<TryEquipDraggedItem>g__AddEquipment|0", () =>
        {
            var caravan = TravelCaravanOf("t bearer"); Select(caravan); var tab = caravan.GetInspectTabs().OfType<WITab_Caravan_Gear>().First();
            tab.draggedItem = CaravanInventoryUtility.AllInventoryItems(caravan).Find(t => t.def.defName == "MeleeWeapon_MonoSwordBladelink") ?? throw new Exception("no sword"); tab.TryEquipDraggedItem(Marked<Pawn>("t bearer"));
        }, () =>
        {
            // The question whether to bond with it comes from the host.
            if (TravelAsked) Confirm();
            return Marked<Pawn>("t bearer").equipment.Primary?.def.defName == "MeleeWeapon_MonoSwordBladelink";
        }, 20);
        yield return new("RimWorld.Planet.Caravan+<>c__DisplayClass125_0::<GetRefuelGizmo>b__2", () =>
        {
            var caravan = TravelCaravanOf("t driver"); fuel = Marked<Building_PassengerShuttle>("t road ship").FuelLevel;
            TravelClick(caravan, "CommandRefuelShuttleFromCargo"); TravelSlide(40);
        }, () => TravelCaravanOf("t driver").Shuttle.FuelLevel > fuel + 39, 15);
        yield return new("RimWorld.Planet.CaravanShuttleUtility::LaunchShuttle", () =>
        {
            var caravan = TravelCaravanOf("t driver"); was = caravan.ID;
            TravelClick(caravan, "CommandLaunchGroup"); TravelAim(TravelFree(caravan.Tile, 5));
        }, () => TravelLeft(was), 15);
        yield return new("RimWorld.Planet.TradeRequestComp::Fulfill", () => { TravelClick(TravelCaravanOf("t trader"), "CommandFulfillTradeOffer"); Confirm(); },
            () => !Find.WorldObjects.SettlementAt(TravelCaravanOf("t trader").Tile).GetComponent<TradeRequestComp>().ActiveRequest, 15);
        yield return new("RimWorld.RoyalTitlePermitWorker_DropResources::CallResourcesToCaravan", () =>
        {
            Click(TravelCaravanOf("t noble"), TravelHelp("SteelDrop")); if (TravelAsked) Confirm();
        }, () => TravelIron > 0, 15);
        // Both hold the permit, and only the other one's is still free. The one who asks pays, and the other keeps it.
        yield return new("RimWorld.RoyalTitlePermitWorker_DropResources::CallResourcesToCaravan", () =>
        {
            before = TravelIron; Click(TravelCaravanOf("t noble"), TravelHelp("SteelDrop")); if (TravelAsked) Confirm();
        }, () => TravelIron > before && Marked<Pawn>("t noble").royalty.GetFavor(Faction.OfEmpire) < 40 && Marked<Pawn>("t other noble").royalty.GetPermit(DefDatabase<RoyalTitlePermitDef>.GetNamed("SteelDrop"), Faction.OfEmpire).LastUsedTick < 0, 15);
        yield return new("RimWorld.RoyalTitlePermitWorker_CallShuttle+<>c__DisplayClass10_0::<CallShuttleToCaravan>g__Launch|0", () =>
        {
            var caravan = TravelCaravanOf("t noble"); was = caravan.ID;
            Click(caravan, TravelHelp("CallTransportShuttle")); TravelAim(TravelFree(caravan.Tile, 5));
        }, () => TravelLeft(was), 15);

        // ---- last, because the guest would load the game again if the camp were left by everyone

        yield return new("RimCoop.Commands::ReformCaravan", () =>
        {
            var goes = Marked<Pawn>("t camp goes"); var camp = goes.Map.Parent;
            TravelClick(camp, "CommandReformCaravan"); var window = TravelRoute(TravelFree(camp.Tile, 1));
            foreach (var row in window.transferables) if (row.AnyThing is Pawn) row.AdjustTo(row.things.Contains(goes) ? 1 : 0);
            window.transferables.Find(r => r.things.Contains(Marked<Thing>("t bad knife")))!.AdjustTo(0); window.transferables.Find(r => r.things.Contains(Marked<Thing>("t good knife")))!.AdjustTo(1);
            window.Notify_TransferablesChanged(); window.TrySend(); if (TravelAsked) Confirm();
        }, () => Marked<Pawn>("t camp goes").GetCaravan() is { } gone && Marked<Pawn>("t camp stays").Spawned && CaravanInventoryUtility.AllInventoryItems(gone) is var bags && bags.Contains(Marked<Thing>("t good knife")) && !bags.Contains(Marked<Thing>("t bad knife")), 20);
    }
}
