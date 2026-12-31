using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimCoop;

/// <summary>What only the host's game does, and the guest has to see.</summary>
internal static partial class Directed
{
    static IntVec3 SeenCell(int n) => map.Center + new IntVec3(n, 0, 30);
    static PlanetTile SeenTile { get { var near = new List<PlanetTile>(); Find.WorldGrid.GetTileNeighbors(map.Tile, near); return near.First(t => Find.WorldGrid[t] is SurfaceTile); } }
    static WeatherDef SeenWeather => DefDatabase<WeatherDef>.GetNamed("Fog");

    static void SeenPrepare()
    {
        map.weatherManager.curWeather = map.weatherManager.lastWeather = WeatherDefOf.Clear; map.weatherManager.curWeatherAge = 9000;
        map.weatherDecider.curWeatherDuration = 900000;
        for (int n = 0; n < 6; n++) { map.terrainGrid.SetTerrain(SeenCell(n), TerrainDefOf.Soil); map.fogGrid.Unfog(SeenCell(n)); foreach (var thing in SeenCell(n).GetThingList(map).ToList()) if (thing.def.destroyable) thing.Destroy(); }
        Find.WorldGrid[SeenTile].pollution = 0.1f;
        Setup("pod", () => { var pod = Build("TransportPod", "pod"); var going = Mark(Colonist(), "going"); if (going.Spawned) going.DeSpawn(); pod.TryGetComp<CompTransporter>().innerContainer.TryAdd(going); });
        Setup("beds", () => { var bed = (Building_Bed)Build("Bed", "bed one"); Build("Bed", "bed two"); Mark(Put(Colonist()), "sleeper").ownership.ClaimBedIfNonMedical(bed); });
        Setup("platforms", () =>
        {
            var first = (Building_HoldingPlatform)Build("HoldingPlatform", "platform"); Build("HoldingPlatform", "other platform");
            var being = PawnGenerator.GeneratePawn(PawnKindDef.Named("Gorehulk"), Faction.OfEntities); Mark(being, "being");
            first.innerContainer.TryAdd(being); being.TryGetComp<CompHoldingPlatformTarget>()?.Notify_HeldOnPlatform(first.innerContainer);
        });
        SeenPictures();
        // In the dark, so that it does not go on growing by itself: that would be told anyway after a while.
        Setup("seed", () => { map.roofGrid.SetRoof(SeenCell(1), RoofDefOf.RoofConstructed); var seed = (Plant)ThingMaker.MakeThing(ThingDef.Named("Plant_Rice")); seed.Growth = 0f; seed.sown = true; GenSpawn.Spawn(Mark(seed, "seed"), SeenCell(1), map); });
        Setup("barrel", () => { var barrel = (Building_FermentingBarrel)Build("FermentingBarrel", "barrel"); barrel.AddWort(25); barrel.Progress = 0.5f; });
        Setup("style", () => { Find.IdeoManager.classicMode = true; Find.IdeoManager.selectedStyleCategories = new List<StyleCategoryDef> { WorksStyle("Rustic") }; Specials.StylesChanged(); });
        // The Dark area goes on from the first level; here nobody has touched it yet.
        Setup("monolith", () =>
        {
            var monolith = Find.Anomaly.monolith; if (monolith == null) { if (!Find.Anomaly.TryGetCellForMonolithSpawn(map, out var cell)) throw new System.Exception("no room"); monolith = Find.Anomaly.SpawnNewMonolith(cell, map); }
            if (Find.Anomaly.Level != 0) throw new System.Exception("it has been touched"); GenSpawn.Spawn(Mark(Colonist(), "finder"), Near(monolith.InteractionCell, 6), map); Mark(monolith, "untouched monolith");
        });
        Setup("stock", () =>
        {
            var trade = SeenTown.trader; trade.RegenerateStock();
            var sold = Mark(PawnGenerator.GeneratePawn(PawnKindDef.Named("Muffalo")), "sold muffalo"); Find.WorldPawns.PassToWorld(sold, PawnDiscardDecideMode.KeepForever);
            trade.stock.TryAdd(sold, canMergeWithExistingStacks: false);
        });
    }

    // ---- what is found out only by looking at the pictures

    static readonly UnityEngine.Color SeenGreen = new(0.2f, 0.9f, 0.3f), SeenBlue = new(0.1f, 0.2f, 0.95f);
    static IEnumerable<PawnRenderNode> SeenNodes(Pawn pawn)
    {
        pawn.Drawer.renderer.EnsureGraphicsInitialized();
        IEnumerable<PawnRenderNode> Below(PawnRenderNode? node) => node == null ? Enumerable.Empty<PawnRenderNode>() : (node.children ?? System.Array.Empty<PawnRenderNode>()).SelectMany(Below).Prepend(node);
        return Below(pawn.Drawer.renderer.renderTree.rootNode);
    }
    static bool SeenIn<T>(Pawn pawn, System.Func<Graphic, bool> right) where T : PawnRenderNode => SeenNodes(pawn).OfType<T>().SelectMany(n => n.Graphics).Any(g => g != null && right(g));
    static Pawn SeenBody => ((Corpse)Marked<Thing>("body")).InnerPawn;
    static ScenPart_PursuingMechanoids SeenPursuers => Find.Scenario.AllParts.OfType<ScenPart_PursuingMechanoids>().Single();
    static Quest? SeenQuest => Find.QuestManager.QuestsListForReading.Find(q => q.root == QuestScriptDefOf.OpportunitySite_ItemStash);

    static void SeenPictures()
    {
        Setup("somebody to restyle", () =>
        {
            var one = Mark(Put(Colonist()), "restyled"); one.story.hairDef = DefDatabase<HairDef>.AllDefs.First(h => !h.noGraphic); one.story.HairColor = UnityEngine.Color.white; one.apparel.DestroyAll();
            var shirt = (Apparel)ThingMaker.MakeThing(ThingDef.Named("Apparel_BasicShirt"), ThingDefOf.Cloth); one.apparel.Wear(shirt); one.apparel.LockAll();
        });
        Setup("a body", () => { var dead = Colonist(); GenSpawn.Spawn(dead, SeenCell(2), map); dead.apparel.DestroyAll(); dead.Kill(null); Mark(dead.Corpse, "body"); });
        Setup("porter", () =>
        {
            var one = Mark(Colonist(), "porter"); GenSpawn.Spawn(one, SeenCell(3) + new IntVec3(0, 0, 3), map); one.workSettings.EnableAndInitializeIfNotAlreadyInitialized(); one.workSettings.DisableAll(); one.drafter.Drafted = true;
            var load = ThingMaker.MakeThing(ThingDefOf.Gold); load.stackCount = 20; GenSpawn.Spawn(Mark(load, "burden"), one.Position + new IntVec3(1, 0, 0), map); load.SetForbidden(true);
        });
        Setup("pursuers", () => { var part = (ScenPart_PursuingMechanoids)ScenarioMaker.MakeScenPart(DefDatabase<ScenPartDef>.GetNamed("PursuingMechanoids")); Find.Scenario.parts.Add(part); });
    }

    static void SeenHostLater()
    {
        // The last bit is less than a step. Nobody may take the beer away before the guest has looked.
        foreach (var worker in map.mapPawns.FreeColonistsSpawned) worker.workSettings?.DisableAll();
        ((Building_FermentingBarrel)Marked<Thing>("barrel")).Progress = 0.99999f;
        Find.IdeoManager.selectedStyleCategories.Clear(); Specials.StylesChanged();
        // Somebody who stands there drafted goes on with the same job, so nothing but the load in the hands is new.
        if (Marked<Pawn>("porter").carryTracker.TryStartCarry(Marked<Thing>("burden"), 20, reserve: false) == 0) throw new System.Exception("cannot carry it");
        var one = Marked<Pawn>("restyled"); one.style.nextHairColor = SeenGreen; one.style.FinalizeHairColor();
        one.apparel.WornApparel.Single().SetColor(SeenBlue);
        Marked<Thing>("body").TryGetComp<CompRottable>().RotProgress = 60000 * 200;
        SeenPursuers.questCompleted = true;
        // What somebody who sows does at the very end.
        Marked<Plant>("seed").Growth = Plant.BaseSownGrowthPercent;
        QuestUtility.GenerateQuestAndMakeAvailable(QuestScriptDefOf.OpportunitySite_ItemStash, 400);
    }

    static float seenLost;

    static IEnumerable<Case> SeenPictureCases()
    {
        // Everybody sees it on the ground or in somebody's hands, and never nowhere.
        yield return new("host: something is picked up", () => { }, () =>
        {
            if (!Exists("burden")) { seenLost += UnityEngine.Time.unscaledDeltaTime; return false; }
            if (Marked<Pawn>("porter").carryTracker.CarriedThing == null) return false;
            if (seenLost > 0.4f) throw new System.Exception($"it was nowhere for {seenLost:N1} s"); return true;
        }, 30f);
        yield return new("host: hair is dyed", () => { }, () => SeenIn<PawnRenderNode_Hair>(Marked<Pawn>("restyled"), g => g.Color.IndistinguishableFrom(SeenGreen)), 25f);
        yield return new("host: clothes are dyed", () => { }, () =>
        {
            var shirt = Marked<Pawn>("restyled").apparel.WornApparel.Single(); var lying = shirt.Graphic.ExtractInnerGraphicFor(shirt).Color;
            if (lying.IndistinguishableFrom(SeenBlue) && SeenIn<PawnRenderNode_Apparel>(Marked<Pawn>("restyled"), g => g.Color.IndistinguishableFrom(SeenBlue))) return true;
            throw new System.Exception($"{shirt} is {shirt.DrawColor}, its picture on the ground {lying}");
        }, 10f);
        yield return new("host: what has been sown comes up", () => { }, () => Marked<Plant>("seed") is { LifeStage: PlantLifeStage.Growing } seed && (seed.growthInt < 0.001f ? true : throw new System.Exception($"it has grown to {seed.growthInt}")), 25f);
        yield return new("host: beer is ready", () => { }, () => ((Building_FermentingBarrel)Marked<Thing>("barrel")).Fermented, 25f);
        yield return new("host: the last style is given up", () => { }, () => Find.IdeoManager.selectedStyleCategories.Count == 0 && Specials.StylesShown == "", 10f);
        yield return new("host: a body becomes a skeleton", () => { }, () => SeenIn<PawnRenderNode_Body>(SeenBody, g => g.path == SeenBody.story.bodyType.bodyDessicatedGraphicPath), 20f);
        yield return new("host: the scenario's mechanoids are called off", () => { }, () => SeenPursuers.questCompleted, 10f);
        yield return new("host: a new quest knows its place and what lies there", () => { },
            () => SeenQuest is { } quest && quest.QuestLookTargets.Any(t => t.HasWorldObject && t.WorldObject is Site) && quest.PartsListForReading.OfType<QuestPart_Choice>().SelectMany(c => c.choices).SelectMany(c => c.rewards).OfType<Reward_Items>().Any(r => r.items.Count > 0 && r.items.All(i => i != null)), 15f);
    }

    static Settlement SeenTown => Find.WorldObjects.Settlements.Where(s => s.Faction != Faction.OfPlayer && s.trader != null && s.trader.CanTradeNow).OrderBy(s => s.ID).First();
    static Pawn? SeenHeld(string platform) => ((Building_HoldingPlatform)Marked<Thing>(platform)!).HeldPawn;

    static void SeenHost()
    {
        map.weatherManager.TransitionTo(SeenWeather);
        for (int n = 0; n < 3; n++) map.deepResourceGrid.SetAt(SeenCell(n), ThingDefOf.Steel, 100 + n);
        map.sandGrid.SetDepth(SeenCell(4), 0.6f); map.snowGrid.SetDepth(SeenCell(5), 0.6f);
        WorldPollutionUtility.PolluteWorldAtTile(SeenTile, 0.3f);
        var extra = ThingMaker.MakeThing(ThingDefOf.Steel); extra.stackCount = 7;
        ((ThingWithComps)Marked<Thing>("pod")!).GetComp<CompTransporter>().innerContainer.TryAdd(extra);
        Marked<Pawn>("sleeper").ownership.ClaimBedIfNonMedical(Marked<Building_Bed>("bed two"));
        var being = SeenHeld("platform")!; var other = (Building_HoldingPlatform)Marked<Thing>("other platform")!;
        ((Building_HoldingPlatform)Marked<Thing>("platform")!).innerContainer.TryTransferToContainer(being, other.innerContainer);
        SeenTown.trader.stock.TryAdd(ThingMaker.MakeThing(ThingDefOf.Plasteel), canMergeWithExistingStacks: false); SeenTown.trader.lastStockGenerationTicks++;
    }

    static IEnumerable<Case> SeenCases()
    {
        yield return new("host: the style of the save is known", () => { }, () => Specials.StylesShown == "Rustic");
        // What follows on the host must reach a picture that has been made already.
        yield return new("host: pictures are made", () => { }, () => SeenIn<PawnRenderNode_Hair>(Marked<Pawn>("restyled"), g => g.Color.IndistinguishableFrom(UnityEngine.Color.white)) && SeenIn<PawnRenderNode_Apparel>(Marked<Pawn>("restyled"), g => !g.Color.IndistinguishableFrom(SeenBlue)) && SeenIn<PawnRenderNode_Body>(SeenBody, g => g.path == SeenBody.story.bodyType.bodyNakedGraphicPath));
        yield return new("host: nobody has promised to walk anywhere", () => { }, () => map.pawnDestinationReservationManager.reservedDestinations.Count == 0);
        yield return new("host: a field is only being sown", () => { }, () => Marked<Plant>("seed").LifeStage == PlantLifeStage.Sowing);
        yield return new("host: weather begins", () => { }, () => map.weatherManager.curWeather == SeenWeather, 12f);
        yield return new("host: weather goes on", () => { }, () => map.weatherManager.TransitionLerpFactor > 0.5f && map.weatherManager.CurWeatherPerceived == SeenWeather, 25f);
        yield return new("host: ore below is found", () => { }, () => map.deepResourceGrid.ThingDefAt(SeenCell(1)) == ThingDefOf.Steel && map.deepResourceGrid.CountAt(SeenCell(1)) == 101);
        yield return new("host: somebody in a pod stays there when it is loaded", () => { }, () => ((ThingWithComps)Marked<Thing>("pod")!).GetComp<CompTransporter>().innerContainer is var inside && inside.Any(t => t is Pawn) && inside.Any(t => t.def == ThingDefOf.Steel));
        yield return new("host: a being changes platforms", () => { }, () => SeenHeld("platform") == null && SeenHeld("other platform") != null);
        yield return new("host: animals for sale stay in the stock", () => { }, () => SeenTown.trader.stock is { } stock && stock.Any(t => t is Pawn p && p.kindDef.defName == "Muffalo") && stock.Any(t => t.def == ThingDefOf.Plasteel));
        yield return new("host: somebody gets another bed", () => { }, () => !Marked<Building_Bed>("bed one").OwnersForReading.Contains(Marked<Pawn>("sleeper")) && Marked<Building_Bed>("bed two").OwnersForReading.Contains(Marked<Pawn>("sleeper")) && Marked<Pawn>("sleeper").ownership.OwnedBed == Marked<Building_Bed>("bed two"));
        yield return new("host: sand", () => { }, () => map.sandGrid.GetDepth(SeenCell(4)) > 0.3f);
        yield return new("host: snow", () => { }, () => map.snowGrid.GetDepth(SeenCell(5)) > 0.3f);
        yield return new("host: pollution of the world", () => { }, () => Find.WorldGrid[SeenTile].pollution > 0.15f || new[] { SeenTile }.Any(t => { var near = new List<PlanetTile>(); Find.WorldGrid.GetTileNeighbors(t, near); return near.Any(o => Find.WorldGrid[o].pollution > 0.15f); }));
        foreach (var one in SeenPictureCases()) yield return one;
        // Last, because the question stops the game.
        yield return new("RimWorld.Building_VoidMonolith+<>c__DisplayClass80_0::<GetFloatMenuOptions>b__1", () => RightClick(Marked<Pawn>("finder"), Marked<Thing>("untouched monolith"), "Building_VoidMonolith+<>c__DisplayClass80_0.<GetFloatMenuOptions>b__1"),
            () => Marked<Pawn>("finder").CurJobDef == JobDefOf.InvestigateMonolith || Find.WindowStack.WindowOfType<Dialog_NodeTree>() != null);
    }
}
