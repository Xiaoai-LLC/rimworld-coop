using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimCoop;

/// <summary>Building styles, plans, areas, storage groups, names, designators, fishing zones, plants, storyteller and difficulty.</summary>
internal static partial class Directed
{
    const string WorksPlanName = "works plan", WorksFishingName = "works fishing", WorksAreaName = "works area";
    const int WorksAreaCells = 13;

    static void WorksPrepare()
    {
        // ---- looks
        Setup("styles", () => { Find.IdeoManager.classicMode = true; Find.IdeoManager.selectedStyleCategories = new List<StyleCategoryDef>(); });
        Setup("blueprint", () =>
        {
            var place = WorksGround(TerrainDefOf.Concrete);
            Mark(GenConstruct.PlaceBlueprintForBuild(ThingDef.Named("Stool"), place.CenterCell, map, Rot4.North, Faction.OfPlayer, ThingDefOf.WoodLog), "works blueprint");
        });

        // ---- plans and areas
        Setup("plan", () =>
        {
            var plan = new Plan(ColorDefOf.PlanGray, map.planManager) { label = WorksPlanName };
            foreach (var cell in WorksGround(TerrainDefOf.Concrete, 1)) plan.AddCell(cell);
        });
        Setup("area", () =>
        {
            if (!map.areaManager.TryMakeNewAllowed(out var area)) throw new Exception("there are too many areas already");
            area.SetLabel(WorksAreaName);
            foreach (var cell in WorksGround(TerrainDefOf.Concrete).Cells.Take(WorksAreaCells).ToList()) area[cell] = true;
        });

        // ---- storage
        Setup("storage group", () =>
        {
            var one = (IStorageGroupMember)Build("Shelf", "works grouped one"); var two = (IStorageGroupMember)Build("Shelf", "works grouped two");
            var group = map.storageGroups.NewGroup(); group.InitFrom(one);
            one.SetStorageGroup(group); two.SetStorageGroup(group);
        });
        Setup("shelves", () => { Build("Shelf", "works shelf one"); Build("Shelf", "works shelf two"); });
        Setup("bookcases", () =>
        {
            var from = WorksBookcase("works bookcase from", StoragePriority.Low); WorksBookcase("works bookcase to", StoragePriority.Critical);
            WorksBook(from, "works book to haul");
            WorksBook(WorksBookcase("works bookcase to empty", StoragePriority.Critical), "works book to drop");
            map.listerHaulables.RecalculateAllInHaulSources(map.haulDestinationManager.AllHaulSourcesListForReading);
        });

        // ---- ground
        Setup("bridge", () =>
        {
            var place = WorksGround(TerrainDefOf.Soil);
            foreach (var cell in place) map.terrainGrid.SetFoundation(cell, TerrainDefOf.Bridge);
            WorksSign(place.CenterCell, "works bridge");
        });
        Setup("painted floor", () =>
        {
            var place = WorksGround(TerrainDefOf.Concrete);
            foreach (var cell in place) map.terrainGrid.SetTerrainColor(cell, WorksPaint());
            WorksSign(place.CenterCell, "works painted floor");
        });
        Setup("painted wall", () => ((Building)Build("Wall", "works painted wall", ThingDefOf.WoodLog)).ChangePaint(WorksPaint()));
        Setup("ore", () =>
        {
            int count = 0; var place = WorksGround(TerrainDefOf.Soil);
            // A plus: five blocks that touch each other.
            foreach (var cell in GenAdj.CardinalDirectionsAndInside.Select(d => place.CenterCell + d)) Mark(GenSpawn.Spawn(ThingMaker.MakeThing(ThingDef.Named("MineableSteel")), cell, map), "works ore " + count++);
        });
        Setup("fishing", () =>
        {
            var place = WorksGround(TerrainDefOf.WaterShallow);
            var zone = new Zone_Fishing(map.zoneManager) { label = WorksFishingName }; map.zoneManager.RegisterZone(zone);
            foreach (var cell in place) zone.AddCell(cell);
        });

        // ---- plants
        Setup("seed", () =>
        {
            var place = WorksGround(TerrainDefOf.Soil);
            var seed = Mark(GenSpawn.Spawn(ThingMaker.MakeThing(ThingDef.Named("GauranlenSeed")), place.CenterCell + IntVec3.East, map), "works seed");
            seed.TryGetComp<CompPlantable>().plantCells.Add(place.CenterCell);
        });
        Setup("blighted rice", () =>
        {
            int count = 0; var place = WorksGround(TerrainDefOf.Soil);
            foreach (var cell in place.Cells.Take(3).ToList())
            {
                var rice = (Plant)ThingMaker.MakeThing(ThingDef.Named("Plant_Rice")); rice.Growth = 0.5f; rice.sown = true;
                GenSpawn.Spawn(rice, cell, map); Mark(rice, "works rice " + count++); rice.CropBlighted();
            }
        });

        // ---- things to designate
        Setup("forbidden steel", () => WorksSign(WorksGround(TerrainDefOf.Concrete).CenterCell, "works forbidden", ThingDefOf.Steel).SetForbidden(true, warnOnFail: false));
        Setup("chunks", () =>
        {
            var place = WorksGround(TerrainDefOf.Concrete);
            foreach (var (cell, name) in new[] { (place.CenterCell, "works chunk one"), (place.CenterCell + IntVec3.East, "works chunk two") })
                map.designationManager.AddDesignation(new Designation(WorksSign(cell, name, ThingDefOf.ChunkSlagSteel), DesignationDefOf.Haul));
        });
        Setup("deer", () => map.designationManager.AddDesignation(new Designation(Mark(Put(PawnGenerator.GeneratePawn(PawnKindDef.Named("Deer"))), "works deer"), DesignationDefOf.Hunt)));

        // ---- people
        Setup("baby", () => Mark(Put(PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, null, forceGenerateNewPawn: true, mustBeCapableOfViolence: false, developmentalStages: DevelopmentalStage.Newborn))), "works baby"));
        // Not next to it: he would take the book at once, and the game trips over that itself.
        Setup("hauler", () =>
        {
            var at = Marked<Building>("works bookcase from").Position; if (!CellFinder.TryFindRandomCellNear(at, map, 30, c => c.Standable(map) && c.DistanceTo(at) > 6 && map.reachability.CanReach(c, at, Verse.AI.PathEndMode.Touch, TraverseParms.For(TraverseMode.PassDoors)), out var cell)) throw new Exception("no place");
            var pawn = Mark(Colonist(), "works hauler"); GenSpawn.Spawn(pawn, cell, map);
        });
        // Nobody may carry away, cut, mine or hunt what the guest is about to order. What is ordered by hand works all the same.
        Setup("nobody works", () => { foreach (var pawn in map.mapPawns.FreeColonistsSpawned.ToList()) if (pawn.workSettings is { } work) { work.EnableAndInitializeIfNotAlreadyInitialized(); work.DisableAll(); } });

        // ---- difficulty: only with "Custom" does the game save the single values
        Setup("custom difficulty", () =>
        {
            var teller = Find.Storyteller; teller.difficultyDef = DefDatabase<DifficultyDef>.AllDefs.First(d => d.isCustom);
            teller.difficulty.AnomalyPlaystyleDef = DefDatabase<AnomalyPlaystyleDef>.GetNamed("AmbientHorror"); teller.difficulty.fixedWealthMode = true;
        });
    }

    static IEnumerable<Case> WorksCases()
    {
        // ---- books first: a colonist may take one to read

        yield return new("Verse.ThingOwner::TryDrop", () =>
        {
            // What the button in the tab of a bookcase does (ITab_ContentsBooks.DoRow).
            var shelf = Marked<Building_Bookcase>("works bookcase to empty"); var book = Marked<Book>("works book to drop"); Select(shelf);
            var cell = GenAdj.CellsAdjacent8Way(shelf).First(c => c.Walkable(shelf.Map));
            shelf.GetDirectlyHeldThings().TryDrop(book, cell, shelf.Map, ThingPlaceMode.Near, 1, out var dropped);
            if (dropped != null && dropped.TryGetComp(out CompForbiddable ban)) ban.Forbidden = true;
        }, () => Marked<Book>("works book to drop").Spawned, 10f);

        yield return new("RimWorld.HaulSourceUtility+<>c__DisplayClass0_0::<GetFloatMenuOptions>b__0",
            () => RightClick(Marked<Pawn>("works hauler"), Marked<Building_Bookcase>("works bookcase from").Position, "HaulSourceUtility"),
            () => !Marked<Building_Bookcase>("works bookcase from").HeldBooks.Contains(Marked<Book>("works book to haul")), 30f);

        // ---- looks

        yield return new("RimWorld.Blueprint_Build::ChangeStyleOfAllSelected", () => WorksRestyle("Morbid"), () => WorksLooks("Morbid"));
        // The second look also has to replace the picture that the guest has already made of the first.
        yield return new("RimWorld.Blueprint_Build::ChangeStyleOfAllSelected", () => { _ = Marked<Blueprint_Build>("works blueprint").Graphic; WorksRestyle("Totemic"); },
            () => WorksLooks("Totemic") && Marked<Blueprint_Build>("works blueprint") is var print && ReferenceEquals(print.Graphic, print.StyleDef.blueprintGraphicData.Graphic));

        yield return new("RimWorld.Dialog_StyleSelection+<>c__DisplayClass10_2::<DoWindowContents>b__2",
            () => WorksStyleMenu(window => WorksClosure(typeof(Dialog_StyleSelection), "<>c__DisplayClass10_2", WorksStyle("Totemic"), window), "<DoWindowContents>b__2"),
            () => WorksStyles("Totemic"), 14f);
        yield return new("RimWorld.Dialog_StyleSelection+<>c__DisplayClass10_1::<DoWindowContents>b__1",
            () => WorksStyleMenu(window => WorksClosure(typeof(Dialog_StyleSelection), "<>c__DisplayClass10_1", WorksStyle("Rustic"), WorksClosure(typeof(Dialog_StyleSelection), "<>c__DisplayClass10_0", WorksStyle("Totemic"), window)), "<DoWindowContents>b__1"),
            () => WorksStyles("Rustic"), 14f);
        yield return new("RimWorld.Dialog_StyleSelection+<>c__DisplayClass10_0::<DoWindowContents>b__0",
            () => WorksStyleMenu(window => WorksClosure(typeof(Dialog_StyleSelection), "<>c__DisplayClass10_0", WorksStyle("Rustic"), window), "<DoWindowContents>b__0"),
            () => WorksStyles(), 14f);

        // ---- plans

        yield return new("Verse.Plan::set_RenamableLabel", () => WorksRename(new Dialog_RenameBuildingStorage(WorksPlan(WorksPlanName)), WorksPlanName + " 2"), () => WorksPlan(WorksPlanName + " 2") != null);
        yield return new("Verse.Plan+<>c__DisplayClass45_0::<GetGizmos>b__1", () => WorksRecolor("PlanRed"), () => WorksPlan(WorksPlanName + " 2").Color.defName == "PlanRed");
        // The same once more, with a look at what is drawn.
        yield return new("Verse.Plan+<>c__DisplayClass45_0::<GetGizmos>b__1", () => { _ = WorksPlan(WorksPlanName + " 2").Material; WorksRecolor("PlanBlue"); },
            () => WorksPlan(WorksPlanName + " 2") is var plan && plan.Color.defName == "PlanBlue" && ReferenceEquals(plan.Material, plan.CreateMaterial()));
        yield return new("RimWorld.Command_Hide::TogglePlans", () =>
        {
            var plan = WorksPlan(WorksPlanName + " 2"); Select(plan);
            Choose(Gizmos(plan).OfType<Command_Hide_Plans>().First().RightClickFloatMenuOptions.ToList(), "HideAllZoneTypes".Translate("Planning".Translate()));
        }, () => map.planManager.AllPlans.Count > 0 && map.planManager.AllPlans.All(p => p.Hidden));

        // ---- areas

        yield return new("Verse.AreaManager::TryMakeNewAllowed + RimCoop.Commands::SetAreaCells", () =>
        {
            // The button "copy" of the window with the areas (Dialog_ManageAreas).
            var area = WorksArea(WorksAreaName);
            if (!map.areaManager.TryMakeNewAllowed(out var copy)) throw new Exception("no new area");
            foreach (var cell in area.ActiveCells) copy[cell] = true;
        }, () => map.areaManager.AllAreas.Any(a => a is Area_Allowed && a.Label != WorksAreaName && a.TrueCount == WorksAreaCells && WorksArea(WorksAreaName).ActiveCells.All(c => a[c])));
        yield return new("RimWorld.Area_Allowed::set_RenamableLabel", () => WorksRename(new Dialog_RenameArea(WorksArea(WorksAreaName)), WorksAreaName + " 2"), () => map.areaManager.GetLabeled(WorksAreaName + " 2") != null);
        Texture2D? painted = null; var shade = Color.white;
        yield return new("RimWorld.Area_Allowed::SetColor", () =>
        {
            var area = WorksArea(WorksAreaName + " 2"); painted = area.ColorTexture; shade = area.Color;
            Color.RGBToHSV(shade, out float hue, out _, out _);
            var window = new Dialog_AllowedAreaColorPicker(area); Find.WindowStack.Add(window); window.SaveColor(Color.HSVToRGB((hue + 0.5f) % 1f, 0.5f, 0.5f)); window.Close(doCloseSound: false);
        }, () => WorksArea(WorksAreaName + " 2") is var area && !area.Color.IndistinguishableFrom(shade) && !ReferenceEquals(area.ColorTexture, painted));

        // ---- storage groups

        yield return new("RimWorld.StorageGroup::set_RenamableLabel", () => WorksRename(new Dialog_RenameBuildingStorage(WorksGroup("works grouped one")), "works group"), () => WorksGroup("works grouped two")?.RenamableLabel == "works group");
        yield return new("RimWorld.StorageGroupUtility+<>c__DisplayClass5_0::<StorageGroupMemberGizmos>b__0", () =>
        {
            var one = Marked<Building_Storage>("works shelf one"); Select(one, Marked<Building_Storage>("works shelf two"));
            var link = one.GetGizmos().OfType<Command_Action>().First(g => g.action?.Method.Name == "<StorageGroupMemberGizmos>b__0");
            if (link.Disabled) throw new Exception("cannot be linked: " + link.disabledReason);
            link.ProcessInput(new Event { type = EventType.Used });
        }, () => WorksGroup("works shelf one") is { } group && group == WorksGroup("works shelf two") && group.MemberCount == 2);

        // ---- designators

        yield return new("Designator_RemoveFoundation", () => WorksCell<Designator_RemoveFoundation>(WorksBridge()), () => map.designationManager.DesignationAt(WorksBridge(), DesignationDefOf.RemoveFoundation) != null);
        yield return new("Designator_RemovePaint", () => WorksCell<Designator_RemovePaint>(Marked<Thing>("works painted floor").Position), () => WorksMarkedAt("works painted floor", DesignationDefOf.RemovePaintFloor));
        yield return new("RimWorld.Designator_RemovePaint::DesignateThing", () => WorksReverse<Designator_RemovePaint>(Marked<Building>("works painted wall")), () => WorksIsMarked("works painted wall", DesignationDefOf.RemovePaintBuilding));
        yield return new("Designator_MineVein", () => WorksCell<Designator_MineVein>(Marked<Thing>("works ore 0").Position), () => Enumerable.Range(0, 5).All(i => WorksMarkedAt("works ore " + i, DesignationDefOf.MineVein)));
        yield return new("Designator_Cancel", () => WorksCell<Designator_Cancel>(Marked<Thing>("works ore 0").Position), () => !Enumerable.Range(0, 5).Any(i => WorksMarkedAt("works ore " + i, DesignationDefOf.MineVein)));
        yield return new("RimWorld.Designator_Adopt::DesignateThing", () => WorksReverse<Designator_Adopt>(Marked<Pawn>("works baby")), () => Marked<Pawn>("works baby").Faction == Faction.OfPlayer);
        yield return new("RimCoop.Commands::DesignateFromMenu", () => Choose(DesignatorUtility.FindAllowedDesignator<Designator_Unforbid>().RightClickFloatMenuOptions.ToList(), "UnforbidAllItems".Translate()), () => !Marked<Thing>("works forbidden").IsForbidden(Faction.OfPlayer));
        yield return new("RimCoop.Commands::DesignateFromMenu", () => Choose(DesignatorUtility.FindAllowedDesignator<Designator_Haul>().RightClickFloatMenuOptions.ToList(), "RemoveAllDesignations".Translate()),
            () => !WorksIsMarked("works chunk one", DesignationDefOf.Haul) && !WorksIsMarked("works chunk two", DesignationDefOf.Haul));
        // The same tool has to be of use afterwards, too.
        yield return new("RimWorld.Designator_Haul::DesignateThing", () =>
        {
            var tool = DesignatorUtility.FindAllowedDesignator<Designator_Haul>(); var chunk = Marked<Thing>("works chunk one");
            if (!tool.CanDesignateThing(chunk).Accepted) throw new Exception("the chunk cannot be designated");
            tool.DesignateThing(chunk);
        }, () => WorksIsMarked("works chunk one", DesignationDefOf.Haul));
        yield return new("RimCoop.Commands::Unmark", () =>
        {
            // Takes the tick away in the tab with the wild animals.
            var tab = DefDatabase<MainButtonDef>.GetNamed("Wildlife"); Find.MainTabsRoot.SetCurrentTab(tab, playSound: false);
            ((PawnColumnWorker_Designator)DefDatabase<PawnColumnDef>.GetNamed("Hunt").Worker).SetValue(Marked<Pawn>("works deer"), false, ((MainTabWindow_PawnTable)tab.TabWindow).table);
        }, () => !WorksIsMarked("works deer", DesignationDefOf.Hunt));

        // ---- plants

        yield return new("RimWorld.CompPlantable::<CompGetGizmosExtra>b__8_0", () => Click(Marked<Thing>("works seed"), "<CompGetGizmosExtra>b__8_0"), () => Marked<Thing>("works seed").TryGetComp<CompPlantable>().plantCells.Count == 0);
        yield return new("RimWorld.Plant::<GetGizmos>b__119_0", () => Click(Marked<Plant>("works rice 0"), "<GetGizmos>b__119_0"), () => Enumerable.Range(0, 3).All(i => WorksIsMarked("works rice " + i, DesignationDefOf.CutPlant)));

        // ---- fishing: choosing how to repeat sets the numbers back, so it comes before them

        const string fishing = "RimWorld.ITab_Fishing::FillTab()";
        yield return new("RimWorld.ITab_Fishing+<>c__DisplayClass9_1::<FillTab>b__0", () =>
        {
            var zone = WorksZone(); Select(zone);
            WorksMenu("forever", WorksClosure(typeof(ITab_Fishing), "<>c__DisplayClass9_1", FishRepeatMode.DoForever, WorksClosure(typeof(ITab_Fishing), "<>c__DisplayClass9_0", zone)), "<FillTab>b__0");
        }, () => WorksZone().repeatMode == FishRepeatMode.DoForever);
        yield return new("Zone_Fishing.repeatCount", () => WorksField(fishing, WorksZone(), "repeatCount", 7), () => WorksZone().repeatCount == 7);
        yield return new("Zone_Fishing.targetCount", () => WorksField(fishing, WorksZone(), "targetCount", 33), () => WorksZone().targetCount == 33);
        yield return new("Zone_Fishing.pauseWhenSatisfied", () => WorksField(fishing, WorksZone(), "pauseWhenSatisfied", true), () => WorksZone().pauseWhenSatisfied);
        yield return new("Zone_Fishing.unpauseAtCount", () => WorksField(fishing, WorksZone(), "unpauseAtCount", 12), () => WorksZone().unpauseAtCount == 12);
        yield return new("Zone_Fishing.targetPopulationPct", () => WorksField(fishing, WorksZone(), "targetPopulationPct", 0.7f), () => WorksNear(WorksZone().targetPopulationPct, 0.7f));

        // ---- difficulty: the single values while it is "Custom", then the choice itself

        const string left = "RimWorld.StorytellerUI::DrawCustomLeft(Listing_Standard,Difficulty)", right = "RimWorld.StorytellerUI::DrawCustomRight(Listing_Standard,Difficulty)", page = "RimWorld.Page_SelectStorytellerInGame::DoWindowContents(Rect)";
        yield return new("Difficulty.childAgingRate", () => WorksField(left, Find.Storyteller.difficulty, "childAgingRate", 2f), () => WorksNear(Find.Storyteller.difficulty.childAgingRate, 2f), 14f);
        yield return new("Difficulty.overrideAnomalyThreatsFraction", () => WorksField(left, Find.Storyteller.difficulty, "overrideAnomalyThreatsFraction", 0.35f), () => Find.Storyteller.difficulty.overrideAnomalyThreatsFraction is { } part && WorksNear(part, 0.35f), 14f);
        yield return new("Difficulty.deepDrillInfestationChanceFactor", () => WorksField(right, Find.Storyteller.difficulty, "deepDrillInfestationChanceFactor", 2.5f), () => WorksNear(Find.Storyteller.difficulty.deepDrillInfestationChanceFactor, 2.5f), 14f);
        yield return new("Difficulty.fixedWealthTimeFactor", () => WorksField(right, Find.Storyteller.difficulty, "fixedWealthTimeFactor", 3f), () => WorksNear(Find.Storyteller.difficulty.fixedWealthTimeFactor, 3f), 14f);
        yield return new("Storyteller.difficultyDef", () => WorksField(page, Find.Storyteller, "difficultyDef", WorksDifficulty("Easy")), () => Find.Storyteller.difficultyDef == WorksDifficulty("Easy"), 14f);
        // The way it goes in the window: the numbers are copied first, which is an order of its own, and the choice is written down after that.
        yield return new("RimWorld.Difficulty::CopyFrom + Storyteller.difficultyDef", () =>
        {
            var teller = Find.Storyteller; var choice = WorksDifficulty("Extreme");
            Orders.Note(teller, WorksIndex(page, typeof(Storyteller), "difficultyDef", out _));
            teller.difficulty.CopyFrom(choice);
            teller.difficultyDef = choice;
        }, () => Find.Storyteller.difficultyDef == WorksDifficulty("Extreme") && WorksNear(Find.Storyteller.difficulty.threatScale, WorksDifficulty("Extreme").threatScale), 14f);
    }

    // ---- host

    /// <summary>A clean piece of ground of its own, from the same places as <see cref="Build"/>.</summary>
    static CellRect WorksGround(TerrainDef floor, int half = 2)
    {
        for (; spot < 400; spot++)
        {
            var rect = CellRect.CenteredOn(Spot(), half); var all = rect.ExpandedBy(1);
            if (!all.InBounds(map) || all.Cells.Any(c => map.edificeGrid[c] is { def.building.isNaturalRock: false } || c.GetFirstPawn(map) != null || map.zoneManager.ZoneAt(c) != null)) continue;
            spot++;
            foreach (var c in all.Cells.ToList())
            {
                foreach (var thing in c.GetThingList(map).ToList()) if (thing.def.destroyable) thing.Destroy();
                map.roofGrid.SetRoof(c, null); map.terrainGrid.SetTerrain(c, rect.Contains(c) ? floor : TerrainDefOf.Soil); map.fogGrid.Unfog(c);
            }
            return rect;
        }
        throw new Exception("no room left for " + floor.defName);
    }

    /// <summary>Something that lies on a cell, so that the guest finds the cell.</summary>
    static Thing WorksSign(IntVec3 cell, string name, ThingDef? kind = null) => Mark(GenSpawn.Spawn(ThingMaker.MakeThing(kind ?? ThingDefOf.WoodLog), cell, map), name);

    static ColorDef WorksPaint() => DefDatabase<ColorDef>.AllDefs.First(c => c.colorType == ColorType.Structure);

    static Building_Bookcase WorksBookcase(string name, StoragePriority priority)
    {
        var shelf = (Building_Bookcase)Build("BookcaseSmall", name); ((IStoreSettingsParent)shelf).GetStoreSettings().Priority = priority; return shelf;
    }

    static void WorksBook(Building_Bookcase shelf, string name)
    {
        var book = Mark(BookUtility.MakeBook(ThingDefOf.TextBook, ArtGenerationContext.Outsider), name);
        if (!shelf.GetDirectlyHeldThings().TryAdd(book)) throw new Exception("the bookcase does not take the book");
    }

    // ---- guest

    static Plan WorksPlan(string name) => map.planManager.AllPlans.Find(p => p.label == name) ?? throw new Exception("no plan " + name);
    static Area_Allowed WorksArea(string name) => map.areaManager.GetLabeled(name) as Area_Allowed ?? throw new Exception("no area " + name);
    static Zone_Fishing WorksZone() => map.zoneManager.AllZones.OfType<Zone_Fishing>().FirstOrDefault(z => z.label == WorksFishingName) ?? throw new Exception("no fishing zone");
    static StorageGroup? WorksGroup(string shelf) => ((IStorageGroupMember)Marked<Building_Storage>(shelf)).Group;
    static DifficultyDef WorksDifficulty(string name) => DefDatabase<DifficultyDef>.GetNamed(name);
    static StyleCategoryDef WorksStyle(string name) => DefDatabase<StyleCategoryDef>.GetNamed(name);
    static bool WorksStyles(params string[] names) => Find.IdeoManager.selectedStyleCategories.Select(s => s.defName).SequenceEqual(names);
    static bool WorksNear(float a, float b) => Mathf.Abs(a - b) < 0.001f;
    static bool WorksMarkedAt(string sign, DesignationDef def) => map.designationManager.DesignationAt(Marked<Thing>(sign).Position, def) != null;
    static bool WorksIsMarked(string name, DesignationDef def) => map.designationManager.DesignationOn(Marked<Thing>(name), def) != null;

    static void WorksRestyle(string style)
    {
        Click(Marked<Blueprint_Build>("works blueprint"), "ChangeStyle".Translate()); Choose(WorksStyle(style).LabelCap);
    }
    static bool WorksLooks(string style) => Marked<Blueprint_Build>("works blueprint") is { styleOverridden: true } print && print.StyleDef?.defName == style + "_Stool";

    static void WorksRecolor(string color)
    {
        Click(WorksPlan(WorksPlanName + " 2"), "CommandChangeColorPlanLabel".Translate());
        var menu = Open<FloatMenuGrid>(); int index = Designator_Plan_Add.Colors.ToList().FindIndex(c => c.defName == color);
        if (index < 0) throw new Exception("no colour " + color);
        menu.options[index].Chosen(); menu.Close(doCloseSound: false);
    }

    /// <summary>Drags a designator over one cell.</summary>
    /// <summary>The middle of the bridge. Not where its sign lies: somebody may have tidied that up.</summary>
    static IntVec3 WorksBridge() => map.AllCells.First(c => GenAdj.AdjacentCellsAndInside.All(a => (c + a).InBounds(map) && map.terrainGrid.FoundationAt(c + a) == TerrainDefOf.Bridge));

    static void WorksCell<T>(IntVec3 cell) where T : Designator
    {
        var tool = DesignatorUtility.FindAllowedDesignator<T>(); var may = tool.CanDesignateCell(cell);
        if (!may.Accepted) throw new Exception($"{typeof(T).Name} does not take {cell}: {may.Reason}");
        tool.DesignateSingleCell(cell);
    }

    /// <summary>The button of a designator that is shown for something selected.</summary>
    static void WorksReverse<T>(Thing thing) where T : Designator
    {
        Select(thing);
        var button = (Find.ReverseDesignatorDatabase.Get<T>() ?? throw new Exception("no button " + typeof(T).Name)).CreateReverseDesignationGizmo(thing) ?? throw new Exception($"{thing} does not show {typeof(T).Name}");
        if (button.Disabled) throw new Exception($"{typeof(T).Name} is disabled: {button.defaultDesc}");
        button.ProcessInput(new Event { type = EventType.Used });
    }

    /// <summary>Types a name and presses OK, as Dialog_Rename.DoWindowContents does it.</summary>
    static void WorksRename<T>(Dialog_Rename<T> window, string name) where T : class, IRenameable
    {
        Find.WindowStack.Add(window); window.curName = name; var valid = window.NameIsValid(name);
        if (!valid.Accepted) throw new Exception($"the name {name} is not taken: {valid.Reason}");
        window.renaming.RenamableLabel = name; window.OnRenamed(name); Find.WindowStack.TryRemove(window);
    }

    /// <summary>What the compiler makes for a menu entry that is written in the middle of a drawing method. Every field gets the value of its type.</summary>
    static object WorksClosure(Type outer, string nested, params object[] values)
    {
        var type = outer.GetNestedType(nested, BindingFlags.NonPublic | BindingFlags.Public) ?? throw new Exception($"{outer.Name} has no {nested}");
        var made = RuntimeHelpers.GetUninitializedObject(type);
        foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            field.SetValue(made, values.FirstOrDefault(v => field.FieldType.IsInstanceOfType(v)) ?? throw new Exception($"nothing for {nested}.{field.Name}"));
        return made;
    }

    static void WorksMenu(string label, object closure, string method)
    {
        var act = closure.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) ?? throw new Exception($"{closure.GetType().Name} has no {method}");
        Find.WindowStack.Add(new FloatMenu(new List<FloatMenuOption> { new(label, (Action)Delegate.CreateDelegate(typeof(Action), closure, act)) })); Choose(label);
    }

    static void WorksStyleMenu(Func<Dialog_StyleSelection, object> closure, string method)
    {
        var window = new Dialog_StyleSelection(); Find.WindowStack.Add(window); WorksMenu("style", closure(window), method);
    }

    static int WorksIndex(string method, Type type, string name, out FieldInfo field)
    {
        field = AccessTools.Field(type, name) ?? throw new Exception($"{type.Name} has no {name}");
        var places = (Dictionary<MethodBase, HashSet<FieldInfo>>)AccessTools.Field(typeof(Orders), "storing").GetValue(null)!; var numbers = (Dictionary<FieldInfo, int>)AccessTools.Field(typeof(Orders), "storeIndex").GetValue(null)!;
        if (Orders.Parse(method) is not { } place || !places.TryGetValue(place, out var fields) || !fields.Contains(field)) throw new Exception($"{method} is not watched for {type.Name}.{name}");
        return numbers[field];
    }

    /// <summary>
    /// A value that the interface writes while it draws: remembers it as the changed code of that method does, writes the new one
    /// and sends it. Then the old one is put back, so that the new one can only come from the host.
    /// </summary>
    static void WorksField(string method, object owner, string name, object value)
    {
        int index = WorksIndex(method, owner.GetType(), name, out var field); var before = field.GetValue(owner);
        if (Equals(before, value)) throw new Exception($"{name} is {value} already");
        Orders.Note(owner, index); field.SetValue(owner, value);
        try { Orders.Flush(); } finally { field.SetValue(owner, before); }
    }
}
