using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using RimWorld.QuestGen;
using Verse;

namespace RimCoop;

/// <summary>Development only (-cooprich): a colony with one of nearly everything a player can give orders to.</summary>
internal static class Testbed
{
    static Map map = null!;
    static readonly List<string> failed = new();

    static void Try(string what, Action build)
    {
        try { build(); }
        catch (Exception e) { failed.Add($"{what}: {(e.InnerException ?? e).GetType().Name} {(e.InnerException ?? e).Message.Split('\n')[0]}"); }
    }

    static IntVec3 Near(IntVec3 cell, int radius = 12) => CellFinder.RandomClosewalkCellNear(cell, map, radius);
    static Pawn Put(Pawn pawn, IntVec3? at = null) { GenSpawn.Spawn(pawn, Near(at ?? map.Center, 20), map); return pawn; }
    static Pawn Colonist(DevelopmentalStage stage = DevelopmentalStage.Adult, XenotypeDef? kind = null, float? age = null) =>
        PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer, forceGenerateNewPawn: true, mustBeCapableOfViolence: stage == DevelopmentalStage.Adult, fixedBiologicalAge: age, forcedXenotype: kind, developmentalStages: stage, allowDowned: true));

    internal static void Build()
    {
        map = Find.CurrentMap; Rand.PushState(20261229);
        try
        {
            foreach (var project in DefDatabase<ResearchProjectDef>.AllDefs.Where(p => p.baseCost > 0 && p.techLevel < TechLevel.Ultra || p.knowledgeCost > 0 && p.defName.GetHashCode() % 3 != 0))
                Try("research", () => Find.ResearchManager.FinishProject(project, doCompletionDialog: false, doCompletionLetter: false));
            Try("colony", () => Autotests_ColonyMaker.MakeColony(ColonyMakerFlag.ConduitGrid, ColonyMakerFlag.PowerPlants, ColonyMakerFlag.Batteries, ColonyMakerFlag.WorkTables, ColonyMakerFlag.AllBuildings, ColonyMakerFlag.AllItems, ColonyMakerFlag.ColonistsMany, ColonyMakerFlag.ColonistsInjured, ColonyMakerFlag.Beds, ColonyMakerFlag.Stockpiles));
            Try("modded", Modded);
            Try("field", Field);
            Try("people", People);
            Try("others", Others);
            Try("groups", Groups);
            Try("world", OnTheWorld);
            Try("stock", Stock);
        }
        finally { Rand.PopState(); }
        RimCoopMod.Say($"rich colony: {map.listerThings.AllThings.Count} things, {map.listerThings.AllThings.Select(t => t.def).Distinct().Count()} kinds, {map.mapPawns.AllPawnsSpawnedCount} pawns, {Find.QuestManager.QuestsListForReading.Count} quests, {Find.LetterStack.LettersListForReading.Count} letters, {Find.WorldObjects.Caravans.Count} caravans{(failed.Count > 0 ? "; not made: " + string.Join("; ", failed) : "")}");
    }

    /// <summary>These cannot stand alone: they would have to carry somebody, or make creatures without end.</summary>
    static readonly System.Text.RegularExpressions.Regex unfit = new("HiveMound$|^Milian_Fortress|^PLAMilira_BladeUnitShield");
    /// <summary>One of each building and creature that has a part from another mod. The game's own colony leaves most of them out.</summary>
    static void Modded()
    {
        bool Odd(ThingDef def) => def.thingClass != null && Orders.Mods.Contains(def.thingClass.Assembly) || def.comps.Exists(c => c.compClass != null && Orders.Mods.Contains(c.compClass.Assembly));
        var present = map.listerThings.AllThings.Select(t => t.def).ToHashSet(); if (Orders.Mods.Count == 0) return;
        var wanted = DefDatabase<ThingDef>.AllDefsListForReading.Where(d => d.category == ThingCategory.Building && !d.IsFrame && !d.IsBlueprint && !d.mineable && !unfit.IsMatch(d.defName) && Odd(d) && !present.Contains(d)).OrderByDescending(d => d.Size.z).ThenBy(d => d.defName, StringComparer.Ordinal).ToList();
        var taken = new List<IntVec3>(); int placed = 0; long start = System.Diagnostics.Stopwatch.GetTimestamp(), slowest = 0; string slow = "";
        // In rows from the lower left corner on, around what is already built.
        int x = 14, z = 14, high = 0;
        RimCoopMod.Say($"rich colony: {wanted.Count} buildings of other mods to place");
        foreach (var def in wanted)
            Try("building " + def.defName, () =>
            {
                long began = System.Diagnostics.Stopwatch.GetTimestamp(); CellRect place;
                for (; ; x++)
                {
                    if (x + def.Size.x + 1 > map.Size.x - 14) { x = 14; z += high; high = 0; }
                    high = Math.Max(high, def.Size.z + 1); if (z + def.Size.z + 1 > map.Size.z - 14) throw new Exception("no room");
                    place = new CellRect(x, z, def.Size.x + 1, def.Size.z + 1);
                    if (place.Cells.All(p => map.edificeGrid[p] is null or { def.building.isNaturalRock: true })) break;
                }
                RimCoopMod.Say($"rich colony: {def.defName} at {x} {z}"); x += def.Size.x + 1; var spot = place.Cells.First(c => { var own = GenAdj.OccupiedRect(c, Rot4.North, def.Size); return own.minX == place.minX && own.minZ == place.minZ; });
                foreach (var cell in place)
                {
                    foreach (var thing in cell.GetThingList(map).ToList()) if (thing.def.destroyable && thing is not Pawn) thing.Destroy();
                    map.terrainGrid.SetTerrain(cell, TerrainDefOf.Concrete); map.roofGrid.SetRoof(cell, null); map.fogGrid.Unfog(cell); taken.Add(cell);
                    GenSpawn.Spawn(ThingDefOf.PowerConduit, cell, map).SetFactionDirect(Faction.OfPlayer);
                }
                var made = ThingMaker.MakeThing(def, def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null); if (def.CanHaveFaction) made.SetFactionDirect(Faction.OfPlayer);
                GenSpawn.Spawn(made, spot, map, Rot4.North); placed++; if (made.TryGetComp<CompRefuelable>() is { } fuel) fuel.Refuel(fuel.Props.fuelCapacity / 2);
                long took = System.Diagnostics.Stopwatch.GetTimestamp() - began; if (took > slowest) (slowest, slow) = (took, def.defName);
            });
        for (int i = 0; i < 20; i++) Try("power", () => { var cell = taken.Where(c => map.edificeGrid[c] == null).RandomElement(); var source = ThingMaker.MakeThing(ThingDef.Named("VanometricPowerCell")); source.SetFactionDirect(Faction.OfPlayer); GenSpawn.Spawn(source, cell, map); });
        int born = 0; var races = new HashSet<ThingDef>();
        foreach (var kind in DefDatabase<PawnKindDef>.AllDefsListForReading.Where(k => k.race != null && Odd(k.race) && k.modContentPack is { IsOfficialMod: false }).OrderBy(k => k.defName, StringComparer.Ordinal))
            if (races.Count < 70 && races.Add(kind.race)) Try("creature " + kind.defName, () => { Put(PawnGenerator.GeneratePawn(new PawnGenerationRequest(kind, Faction.OfPlayer, forceGenerateNewPawn: true))); born++; });
        RimCoopMod.Say($"rich colony: {placed} of {wanted.Count} buildings and {born} of {races.Count} creatures of other mods, {System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalSeconds:N1} s, slowest {slow} {slowest / (double)System.Diagnostics.Stopwatch.Frequency:N2} s");
    }

    static void Field()
    {
        var zone = new Zone_Growing(map.zoneManager); map.zoneManager.RegisterZone(zone);
        foreach (var cell in CellRect.CenteredOn(Near(map.Center, 60), 4).Cells.Where(c => c.InBounds(map) && map.zoneManager.ZoneAt(c) == null && c.GetEdifice(map) == null)) { map.terrainGrid.SetTerrain(cell, TerrainDefOf.Soil); zone.AddCell(cell); }
        foreach (var bench in map.listerBuildings.allBuildingsColonist.OfType<Building_WorkTable>())
            foreach (var recipe in bench.def.AllRecipes.Where(r => r.AvailableNow).Take(3)) bench.billStack.AddBill(recipe.MakeNewBill());
    }

    static void People()
    {
        var settled = map.mapPawns.FreeColonistsSpawned.ToList();
        // One who commands everything that nobles and psycasters can.
        Try("noble", () =>
        {
            var noble = settled[0]; noble.ChangePsylinkLevel(6, sendLetter: false);
            foreach (var ability in DefDatabase<AbilityDef>.AllDefs.Where(a => a.IsPsycast)) noble.abilities.GainAbility(ability);
            noble.royalty.SetFavor(Faction.OfEmpire, 60, notifyOnFavorChanged: false);
            noble.royalty.SetTitle(Faction.OfEmpire, DefDatabase<RoyalTitleDef>.AllDefs.Where(t => t.Awardable).OrderByDescending(t => t.seniority).First(), grantRewards: false, sendLetter: false);
            foreach (var permit in DefDatabase<RoyalTitlePermitDef>.AllDefs.Where(p => p.permitPointCost > 0)) noble.royalty.AddPermit(permit, Faction.OfEmpire);
        });
        // One with mechanoids.
        Try("mechanitor", () =>
        {
            var chief = settled[1]; chief.health.AddHediff(HediffDefOf.MechlinkImplant, chief.health.hediffSet.GetBrain());
            foreach (var kind in DefDatabase<PawnKindDef>.AllDefs.Where(k => k.RaceProps.IsMechanoid && MechanitorUtility.EverControllable(k.race.race == null ? null! : PawnGenerator.GeneratePawn(k, null))).Take(9))
                Try("mech " + kind.defName, () => { var mech = Put(PawnGenerator.GeneratePawn(kind, Faction.OfPlayer), chief.Position); chief.relations.AddDirectRelation(PawnRelationDefOf.Overseer, mech); });
        });
        Try("sanguophage", () => { var pawn = settled[2]; pawn.genes.SetXenotype(DefDatabase<XenotypeDef>.GetNamed("Sanguophage")); });
        Try("genes", () => { foreach (var gene in DefDatabase<GeneDef>.AllDefs.Where(g => g.abilities is { Count: > 0 })) settled[3].genes.AddGene(gene, xenogene: true); });
        Try("abilities", () => { foreach (var ability in DefDatabase<AbilityDef>.AllDefs.Where(a => !a.IsPsycast && a != AbilityDefOf.Speech)) Try("ability " + ability.defName, () => settled[4].abilities.GainAbility(ability)); });
        Try("ghoul", () => { var pawn = Put(Colonist()); MutantUtility.SetPawnAsMutantInstantly(pawn, MutantDefOf.Ghoul); });
        Try("child", () => { for (int i = 0; i < 2; i++) Put(Colonist(DevelopmentalStage.Child, age: 9)); });
        Try("baby", () => { for (int i = 0; i < 2; i++) Put(Colonist(DevelopmentalStage.Baby)); });
        Try("pregnant", () => { var pawn = settled.First(p => p.gender == Gender.Female); pawn.health.AddHediff(HediffDefOf.PregnantHuman); });
        for (int i = 0; i < 3; i++) Try("prisoner", () => { var pawn = Put(PawnGenerator.GeneratePawn(PawnKindDefOf.Villager, Find.FactionManager.RandomNonHostileFaction())); pawn.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Prisoner); });
        for (int i = 0; i < 2; i++) Try("slave", () => { var pawn = Put(Colonist()); pawn.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Slave); });
        Try("roles", () =>
        {
            int at = 5;
            foreach (var role in Faction.OfPlayer.ideos.PrimaryIdeo.RolesListForReading) if (at < settled.Count) role.Assign(settled[at++], addThoughts: false);
        });
        Try("growth", () =>
        {
            var pawn = map.mapPawns.FreeColonistsSpawned.First(p => p.DevelopmentalStage.Child());
            var letter = (ChoiceLetter_GrowthMoment)LetterMaker.MakeLetter(LetterDefOf.ChildBirthday);
            letter.ConfigureGrowthLetter(pawn, 2, 3, 2, new List<string>(), pawn.Name); letter.Label = "growth"; Find.LetterStack.ReceiveLetter(letter);
        });
    }

    static void Others()
    {
        foreach (var name in new[] { "Husky", "Muffalo", "Elephant", "Cow", "Chicken", "Dryad_Basic", "Thrumbo", "Cat" })
            Try(name, () => { var animal = Put(PawnGenerator.GeneratePawn(PawnKindDef.Named(name), Faction.OfPlayer)); foreach (var trick in DefDatabase<TrainableDef>.AllDefs) if (animal.training?.CanAssignToTrain(trick).Accepted ?? false) animal.training.Train(trick, null, complete: true); });
        foreach (var name in new[] { "Deer", "Megascarab", "Boomrat" }) Try(name, () => Put(PawnGenerator.GeneratePawn(PawnKindDef.Named(name))));
        var platforms = map.listerThings.AllThings.OfType<Building_HoldingPlatform>().ToList(); int next = 0;
        foreach (var name in new[] { "Sightstealer", "Gorehulk", "Metalhorror", "Revenant", "ShamblerSwarmer" })
            Try(name, () =>
            {
                var being = PawnGenerator.GeneratePawn(PawnKindDef.Named(name), Faction.OfEntities);
                if (next < platforms.Count && platforms[next].innerContainer.TryAdd(being)) { being.TryGetComp<CompHoldingPlatformTarget>()?.Notify_HeldOnPlatform(platforms[next].innerContainer); next++; return; }
                Put(being); HealthUtility.DamageUntilDowned(being);
            });
        Try("codex", () => { foreach (var entry in DefDatabase<EntityCodexEntryDef>.AllDefs.Take(20)) Find.EntityCodex.SetDiscovered(entry); });
        Try("dead", () => { var pawn = Put(Colonist()); pawn.Kill(null); });
        Try("downed", () => HealthUtility.DamageUntilDowned(Put(PawnGenerator.GeneratePawn(PawnKindDefOf.Villager, Find.FactionManager.RandomEnemyFaction()))));
        Try("wounded", () => { foreach (var pawn in map.mapPawns.FreeColonistsSpawned.Take(3).ToList()) pawn.health.AddHediff(HediffDefOf.Plague); });
    }

    static void Groups()
    {
        foreach (var incident in new[] { "TraderCaravanArrival", "VisitorGroup", "OrbitalTraderArrival", "OrbitalTraderArrival", "WandererJoin", "TravelerGroup" })
            Try(incident, () => { var def = DefDatabase<IncidentDef>.GetNamed(incident); var parms = StorytellerUtility.DefaultParmsNow(def.category, map); parms.forced = true; if (!def.Worker.TryExecute(parms)) failed.Add(incident + ": did not happen"); });
        int made = 0;
        foreach (var root in DefDatabase<QuestScriptDef>.AllDefs.Where(d => d.IsRootRandomSelected && d.rootSelectionWeight > 0).OrderBy(d => d.defName, StringComparer.Ordinal))
            Try("quest " + root.defName, () =>
            {
                var slate = new Slate(); slate.Set("points", 600f); slate.Set("map", map);
                if (made >= 14 || !root.CanRun(slate, map)) return;
                var quest = QuestUtility.GenerateQuestAndMakeAvailable(root, slate); made++; if (!quest.hidden) QuestUtility.SendLetterQuestAvailable(quest);
            });
    }

    static void OnTheWorld()
    {
        PlanetTile Free(int near) { TileFinder.TryFindPassableTileWithTraversalDistance(map.Tile, near, near + 4, out var tile, t => !Find.WorldObjects.AnyWorldObjectAt(t)); return tile; }
        for (int i = 0; i < 2; i++)
            Try("caravan", () =>
            {
                var people = new List<Pawn> { Colonist(), Colonist(), PawnGenerator.GeneratePawn(PawnKindDef.Named("Muffalo"), Faction.OfPlayer) };
                var caravan = CaravanMaker.MakeCaravan(people, Faction.OfPlayer, Free(1 + i), addToWorldPawnsIfNotAlready: true);
                foreach (var (def, count) in new[] { (ThingDefOf.Silver, 400), (ThingDefOf.MealSurvivalPack, 40), (ThingDefOf.MedicineIndustrial, 12), (ThingDefOf.WoodLog, 70) }) { var goods = ThingMaker.MakeThing(def); goods.stackCount = count; CaravanInventoryUtility.GiveThing(caravan, goods); }
                CaravanInventoryUtility.GiveThing(caravan, ThingMaker.MakeThing(ThingDef.Named("Gun_Revolver")));
            });
        Try("visiting", () =>
        {
            var town = Find.WorldObjects.Settlements.Where(s => s.Faction != Faction.OfPlayer && !s.Faction.HostileTo(Faction.OfPlayer) && s.Tile.Layer == map.Tile.Layer).MinBy(s => Find.WorldGrid.ApproxDistanceInTiles(map.Tile, s.Tile))!;
            CaravanMaker.MakeCaravan(new[] { Colonist(), Colonist() }, Faction.OfPlayer, town.Tile, addToWorldPawnsIfNotAlready: true);
        });
    }

    static void Stock()
    {
        foreach (var (def, count) in new[] { (ThingDefOf.Silver, 500), (ThingDefOf.Steel, 75), (ThingDefOf.WoodLog, 75), (ThingDefOf.ComponentIndustrial, 50), (ThingDefOf.ComponentSpacer, 25), (ThingDefOf.MealSurvivalPack, 10), (ThingDefOf.MedicineIndustrial, 25), (ThingDefOf.Chemfuel, 150), (ThingDefOf.Plasteel, 75), (ThingDefOf.Gold, 100) })
            for (int i = 0; i < 4; i++) Try("stock", () => { var goods = ThingMaker.MakeThing(def); goods.stackCount = Math.Min(count, def.stackLimit); GenPlace.TryPlaceThing(goods, Near(map.Center, 40), map, ThingPlaceMode.Near); });
    }
}
