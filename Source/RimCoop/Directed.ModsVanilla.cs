using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop;

/// <summary>Vanilla Expanded (framework, pipes, factory, power, furniture), Alpha Animals, Humanoid Alien Races with the Milira, Facial Animation.</summary>
internal static partial class Directed
{
    // ---- both sides

    /// <summary>What the random table can look like, and in the end what it looks like when it comes: that is none of its choices.</summary>
    static readonly string[] modsVanillaPictures =
    {
        "Things/Building/Factories/AutomatedDrillPlatform/AutomatedDrillPlatform", "Things/Building/Factories/Autoloom/Autoloom", "Things/Building/Factories/AutomatedSmelter/AutomatedSmelter",
    };

    static bool modsVanillaParted;
    /// <summary>
    /// Some parts of the framework are used by none of the mods here. Host and guest add them in the same way to things of the game;
    /// only what is made after that has them, so nothing on the map changes.
    /// </summary>
    static void ModsVanillaParts()
    {
        if (modsVanillaParted) return; modsVanillaParted = true;
        Setup("van parts of a pelt", () =>
        {
            var pelt = HediffDef.Named("AA_JunglePelt"); if (pelt.comps is { Count: > 0 }) throw new Exception("the pelt has parts of its own now");
            pelt.comps = new List<HediffCompProperties>
            {
                (HediffCompProperties)Activator.CreateInstance(ModType("VEF.AnimalBehaviours.HediffCompProperties_Draftable"))!,
                (HediffCompProperties)Activator.CreateInstance(ModType("VEF.AnimalBehaviours.HediffCompProperties_Floating"))!,
            };
        });
        Setup("van parts of a table", () =>
        {
            var table = ThingDef.Named("EndTable"); if (table.graphicData.graphicClass != typeof(Graphic_Multi)) throw new Exception("the end table is drawn in another way now");
            var looks = (CompProperties)Activator.CreateInstance(ModType("VEF.Buildings.CompProperties_RandomBuildingGraphic"))!;
            ModSet(looks, "randomGraphics", modsVanillaPictures.Take(2).ToList()); ModSet(looks, "startAsRandom", false);
            looks.ResolveReferences(table); table.comps.Add(looks);
        });
        Setup("van parts of a tank", () =>
        {
            var goods = Activator.CreateInstance(ModType("PipeSystem.Resource"))!; ModSet(goods, "name", "brine"); ModSet(goods, "unit", "l"); ModSet(goods, "color", Color.cyan);
            var lines = Activator.CreateInstance(ModType("PipeSystem.OverlayOption"))!; ModSet(lines, "overlayColor", Color.cyan);
            var net = (Def)Activator.CreateInstance(ModType("PipeSystem.PipeNetDef"))!; net.defName = "RimCoopBrine"; net.label = "brine";
            ModSet(net, "resource", goods); ModSet(net, "overlayOptions", lines); ModSet(net, "pipeDefs", new List<ThingDef>()); net.ResolveReferences();
            ((IDictionary)ModGet(ModType("PipeSystem.LinkedPipes"), "overlayLinked")!)[net] =
                Activator.CreateInstance(ModType("PipeSystem.Graphic_LinkedOverlayPipe"), GraphicDatabase.Get<Graphic_Single>("Special/PSTransmitterAtlas", ShaderDatabase.MetaOverlay), net);
            var store = (CompProperties)Activator.CreateInstance(ModType("PipeSystem.CompProperties_ResourceStorage"))!;
            ModSet(store, "pipeNet", net); ModSet(store, "storageCapacity", 100f); ModSet(store, "addTransferGizmo", false); ModSet(store, "drawStorageBar", false);
            var tank = ThingDef.Named("Stool"); store.ResolveReferences(tank); tank.comps.Add(store);
        });
    }

    // ---- host

    /// <summary>The middle of an empty square of floor, eleven cells wide, for buildings that stand together.</summary>
    static IntVec3 ModsVanillaFloor()
    {
        for (; spot < 400; spot++)
        {
            var cell = Spot(); var rect = CellRect.CenteredOn(cell, 5);
            if (!rect.InBounds(map) || rect.Cells.Any(c => map.edificeGrid[c] is { def.building.isNaturalRock: false } || c.GetFirstPawn(map) != null || c.GetThingList(map).Any(t => t.questTags != null))) continue;
            spot++;
            foreach (var c in rect.Cells.ToList()) { foreach (var thing in c.GetThingList(map).ToList()) if (thing.def.destroyable) thing.Destroy(); map.terrainGrid.SetTerrain(c, TerrainDefOf.Concrete); map.roofGrid.SetRoof(c, null); map.fogGrid.Unfog(c); }
            return cell;
        }
        throw new Exception("no room left");
    }

    static Thing ModsVanillaPlace(string def, IntVec3 cell, Rot4 rot, string? mark = null, Action<Thing>? before = null)
    {
        var kind = ThingDef.Named(def); var made = ThingMaker.MakeThing(kind, !kind.MadeFromStuff ? null : def == "Wall" ? ThingDefOf.Steel : GenStuff.DefaultStuffFor(kind));
        if (kind.CanHaveFaction) made.SetFactionDirect(Faction.OfPlayer);
        if (mark != null) Mark(made, mark);
        before?.Invoke(made); GenSpawn.Spawn(made, cell, map, rot); return made;
    }

    static void ModsVanillaLoad(Thing belt, ThingDef goods)
    {
        var item = ThingMaker.MakeThing(goods); item.stackCount = 5;
        if (!((ThingOwner)ModDo(belt, "GetDirectlyHeldThings")!).TryAdd(item)) throw new Exception("the belt does not take " + goods);
    }

    static void ModsVanillaSplit(Thing belt, Rot4 to)
    {
        // Both ways are full, so the goods stay in the middle of the way that has been chosen.
        ModSet(belt, "itemProgress", 0.5f); ModSet(belt, "state", Enum.Parse(ModType("VanillaFurnitureExpandedFactory.Building_Conveyor+ConveyorState"), "Waiting"));
        ModSet(belt, "cachedSelectedOutput", to); ModSet(belt, "cachedForwardCell", IntVec3.Invalid);
    }

    static object ModsVanillaTank(Thing tank) => ModComp(tank, "PipeSystem.CompResourceStorage");

    static void ModsVanillaPrepare()
    {
        ModsVanillaParts();
        Setup("van belts", () =>
        {
            const string belt = "VFEFactory_Conveyor"; var middle = ModsVanillaFloor(); var up = IntVec3.North; var right = IntVec3.East;
            var splitter = ModsVanillaPlace(belt, middle, Rot4.East, "van-splitter"); var north = ModsVanillaPlace(belt, middle + up, Rot4.North); var south = ModsVanillaPlace(belt, middle - up, Rot4.South);
            foreach (var cell in new[] { middle + right, middle + up + up, middle - up - up }) ModsVanillaPlace("Wall", cell, Rot4.North);
            ModsVanillaLoad(north, ThingDefOf.WoodLog); ModsVanillaLoad(south, ThingDefOf.Cloth); ModsVanillaLoad(splitter, ThingDefOf.Steel);
            HostDoes("van split south", on => ModsVanillaSplit(on!, Rot4.South)); HostDoes("van split north", on => ModsVanillaSplit(on!, Rot4.North));

            var turn = middle - right * 4; ModsVanillaPlace(belt, turn, Rot4.East, "van-belt"); ModsVanillaPlace(belt, turn + up, Rot4.North, "van-next");
            HostDoes("van next gone", _ => Marked<Thing>("van-next").Destroy());
            HostDoes("van next again", _ => ModsVanillaPlace(belt, turn + up, Rot4.North, "van-next"));

            ModsVanillaPlace(belt, middle + new IntVec3(3, 0, -4), Rot4.North, "van-lone");
        });
        Setup("van hopper", () =>
        {
            var middle = ModsVanillaFloor(); ModsVanillaPlace("VFEFactory_FactoryHopper", middle + new IntVec3(0, 0, -2), Rot4.North, "van-hopper");
            HostDoes("van factory", _ => ModsVanillaPlace("VFEFactory_AutomatedDrillPlatform", middle, Rot4.North));
        });
        Setup("van drill", () =>
        {
            Build("VFEFactory_AutomatedDrillPlatform", "van-drill");
            HostDoes("van nearly done", on =>
            {
                var process = ModsVanillaProcess(on!); ModSet(process, "tickLeft", ModGet<int>(process, "ticksOrQualityTicks") / 10);
                ModSet(process, "Progress", 0.9f); ModSet(process, "currentQuality", QualityCategory.Masterwork);
            });
        });
        Setup("van reactor", () =>
        {
            var reactor = Build("VPE_NuclearGenerator", "van-reactor"); var room = reactor.OccupiedRect().ExpandedBy(1);
            // Without fuel it makes no heat of its own.
            if (reactor.TryGetComp<CompRefuelable>() is { } fuel) fuel.ConsumeFuel(fuel.Fuel);
            foreach (var cell in room.EdgeCells.ToList()) ModsVanillaPlace("Wall", cell, Rot4.North);
            foreach (var cell in room.Cells.ToList()) map.roofGrid.SetRoof(cell, RoofDefOf.RoofConstructed);
            HostDoes("van heat", on => { var inside = on!.GetRoom() ?? throw new Exception("the reactor is in no room"); inside.Temperature = 75f; });
            HostDoes("van open roof", on => map.roofGrid.SetRoof(on!.Position, null));
        });
        Setup("van wind", () =>
        {
            Build("VFE_AdvancedWindTurbine", "van-wind");
            HostDoes("van wind wall", on =>
            {
                var turbine = on!; var comp = ModComp(turbine, "VanillaPowerExpanded.CompPowerAdvancedWind"); var stopped = ModGet<List<IntVec3>>(comp, "windPathBlockedCells");
                var cell = ModGet<List<IntVec3>>(comp, "windPathCells").Where(c => c.InBounds(map) && !stopped.Contains(c) && map.edificeGrid[c] == null && c.GetFirstPawn(map) == null && !c.GetThingList(map).Any(t => t.questTags != null))
                    .OrderBy(c => c.DistanceToSquared(turbine.Position)).First();
                ModsVanillaPlace("Wall", cell, Rot4.North, "van-windwall");
            });
        });
        Setup("van water", () =>
        {
            var middle = ModsVanillaFloor(); ModsVanillaPlace("VFE_AdvancedWatermillGenerator", middle + new IntVec3(-3, 0, 0), Rot4.North, "van-mill");
            HostDoes("van other mill", _ => ModsVanillaPlace("VFE_AdvancedWatermillGenerator", middle + new IntVec3(2, 0, 0), Rot4.North, "van-othermill"));
        });
        Setup("van corner for furniture", () =>
        {
            var middle = ModsVanillaFloor();
            HostDoes("van table", _ => ModsVanillaPlace("EndTable", middle + new IntVec3(0, 0, 3), Rot4.North, "van-table",
                made => ModSet(ModComp(made, "VEF.Buildings.CompRandomBuildingGraphic"), "newGraphicPath", modsVanillaPictures[2])));
            HostDoes("van tanks", _ =>
            {
                foreach (var (x, amount, mark) in new[] { (-4, 30f, "van-tank1"), (-3, 45f, "van-tank2"), (3, 10f, "van-tank3") })
                    ModDo(ModsVanillaTank(ModsVanillaPlace("Stool", middle + new IntVec3(x, 0, -3), Rot4.North, mark)), "AddResource", amount);
            });
            HostDoes("van more", on => ModDo(ModsVanillaTank(on!), "AddResource", 20f));
        });
        Setup("van couch", () => Build("VFE_ModularCouch", "van-couch"));
        Setup("van styling", () =>
        {
            var station = Build("StylingStation", "van-mirror");
            var pawn = Mark(Put(PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDef.Named("Milira_Colonist"), Faction.OfPlayer, forceGenerateNewPawn: true)), station.InteractionCell, 3), "van-milira");
            // Its variants are chosen when it is drawn for the first time.
            pawn.mindState.nextApparelOptimizeTick = PeopleNever; pawn.Drawer.renderer.EnsureGraphicsInitialized();
        });
        Setup("van face", () => PeopleOne("van-face"));
        Setup("van yak", () =>
        {
            var middle = ModsVanillaFloor(); var pen = CellRect.CenteredOn(middle, 1);
            foreach (var cell in pen.ExpandedBy(1).EdgeCells.ToList()) ModsVanillaPlace("Wall", cell, Rot4.North);
            PeopleBeast("AA_ChameleonYak", "van-yak", middle, null);
            HostDoes("van sand", _ => { foreach (var cell in pen.Cells.ToList()) map.terrainGrid.SetTerrain(cell, TerrainDefOf.Sand); });
        });
        // It has a container of its own, and is a pawn: that must not be taken for what holds the pawn itself.
        Setup("van eater", () =>
        {
            PeopleBeast("AA_MatureFleshbeast", "van-eater", null, null);
            HostDoes("van eats", on => ((ThingOwner)ModGet(on!, "innerContainer")!).TryAdd(Mark(ThingMaker.MakeThing(ThingDefOf.Steel), "van-eaten")));
        });
        Setup("van lion", () =>
        {
            PeopleBeast("AA_ArcticLion", "van-lion", null, null);
            HostDoes("van lion learns", on => ((Pawn)on!).training.Train(DefDatabase<TrainableDef>.GetNamed("VEF_Beastmastery"), null, complete: true));
        });
        Setup("van pig", () =>
        {
            PeopleBeast("Pig", "van-pig", null, null);
            HostDoes("van pig eats", on => ((Pawn)on!).needs.food.CurLevelPercentage = 0.93f);
            HostDoes("van pelt", on => ((Pawn)on!).health.AddHediff(HediffDef.Named("AA_JunglePelt")));
        });
    }

    // ---- guest: controls

    static bool modsVanillaReady; static Func<Rect, bool>? modsVanillaCell; static float? modsVanillaSlide;

    /// <summary>Two more kinds of controls than <see cref="PeopleHooks"/> has: a place that can be clicked but has no text, and a slider.</summary>
    static void ModsVanillaHooks()
    {
        if (modsVanillaReady) return; modsVanillaReady = true;
        var harmony = new Harmony("rimcoop.directed.modsvanilla");
        harmony.Patch(AccessTools.Method(typeof(GUI), "ButtonImpl"), postfix: new HarmonyMethod(typeof(Directed), nameof(ModsVanillaButton)));
        harmony.Patch(AccessTools.Method(typeof(Widgets), nameof(Widgets.HorizontalSlider), new[] { typeof(Rect), typeof(float), typeof(float), typeof(float), typeof(bool), typeof(string), typeof(string), typeof(string), typeof(float) }),
            postfix: new HarmonyMethod(typeof(Directed), nameof(ModsVanillaSlider)));
    }
    static void ModsVanillaButton(Rect __0, ref bool __result) { if (modsVanillaCell != null && PeopleWanted($"cell {__0.width:N0}x{__0.height:N0}", modsVanillaCell(__0))) __result = true; }
    static void ModsVanillaSlider(ref float __result) { if (modsVanillaSlide is { } to && PeopleWanted("slider", true)) __result = to; }

    /// <summary>Clicks the place with this number, from 0, among those that have the right size.</summary>
    static void ModsVanillaPress(Func<Rect, bool> size, int number, Action draw)
    {
        int at = 0; modsVanillaCell = rect => size(rect) && at++ == number;
        try { PeopleDraw(draw, true); } finally { modsVanillaCell = null; }
    }

    // ---- guest: what is there

    static T? ModsVanillaFind<T>(string mark) where T : Thing => Everything().FirstOrDefault(t => t.questTags?.Contains("coop:" + mark) ?? false) as T;

    static bool ModsVanillaAbout(float a, float b, float off = 0.5f) => Mathf.Abs(a - b) < off;

    /// <summary>How far to the north of the belt's middle its goods lie.</summary>
    static float ModsVanillaAside(string belt) { var one = Marked<Thing>(belt); return ((Vector3)ModDo(one, "CalculateItemPosition")!).z - one.Position.ToVector3Shifted().z; }
    /// <summary>Where a belt sends its goods, seen from it.</summary>
    static IntVec3 ModsVanillaWay(string belt) { var one = Marked<Thing>(belt); return ModGet<IntVec3>(one, "ForwardCell") - one.Position; }

    static object ModsVanillaFactory => ModComp(Marked<Thing>("van-drill"), "PipeSystem.CompAdvancedResourceProcessor");
    static IList ModsVanillaProcesses(Thing drill) => (IList)ModGet(ModGet(ModComp(drill, "PipeSystem.CompAdvancedResourceProcessor"), "ProcessStack")!, "Processes")!;
    static object ModsVanillaProcess(Thing drill) { var all = ModsVanillaProcesses(drill); return all.Count > 0 ? all[0]! : throw new Exception("the drill has nothing to do"); }
    static object ModsVanillaWork => ModsVanillaProcess(Marked<Thing>("van-drill"));

    static bool ModsVanillaBar()
    {
        var work = ModsVanillaWork; var def = ModGet(work, "Def")!; float done = ModGet<float>(work, "Progress");
        return done > 0.85f && ModGet<QualityCategory>(work, "currentQuality") == QualityCategory.Masterwork
            && ReferenceEquals(ModGet(ModsVanillaFactory, "BarFilledMat"), SolidColorMaterials.SimpleSolidColorMaterial(Color.Lerp(ModGet<Color>(def, "lowProgressColor"), ModGet<Color>(def, "finishedColor"), done)));
    }

    static object ModsVanillaReactor => ModComp(Marked<Thing>("van-reactor"), "VanillaPowerExpanded.CompPowerPlantNuclear");

    static bool ModsVanillaObeys(string beast) { var pawn = Marked<Pawn>(beast); return pawn.drafter != null && (bool)ModDo(ModType("VEF.AnimalBehaviours.StaticCollectionsClass"), "IsDraftableControllableAnimal", pawn)!; }
    static bool ModsVanillaFloats(string beast) => (bool)ModDo(ModType("VEF.AnimalBehaviours.InjectedFields"), "get_floatingAnimal", Marked<Pawn>(beast))!;

    static string? ModsVanillaPath(Thing table) => ModGet(ModComp(table, "VEF.Buildings.CompRandomBuildingGraphic"), "newGraphicPath") as string;

    static float ModsVanillaStored(string mark) => ModsVanillaFind<Thing>(mark) is { } tank && ModGet(ModsVanillaTank(tank), "PipeNet") is { } net ? ModGet<float>(net, "Stored") : -1f;

    static string? ModsVanillaEyes => (ModGet(ModComp(Marked<Pawn>("van-face"), "FacialAnimation.EyeballControllerComp"), "FaceType") as Def)?.defName;

    // The styling station of the alien races keeps what it is working on in static fields, which are filled when the window is made.
    static Dialog_StylingStation? modsVanillaMirror; static object? modsVanillaPutBack; static Color modsVanillaHaloFirst; static Color? modsVanillaHaloWanted;
    static List<int>? modsVanillaVariants; static int modsVanillaAddon, modsVanillaVariant;

    static Type ModsVanillaStation => ModType("AlienRace.StylingStation");
    static object ModsVanillaAlien => ModComp(Marked<Pawn>("van-milira"), "AlienRace.AlienPartGenerator+AlienComp");
    static IList ModsVanillaRace(string list) => (IList)ModGet(ModGet(ModGet(ModGet(Marked<Pawn>("van-milira").def, "alienRace")!, "generalSettings")!, "alienPartGenerator")!, list)!;
    static Color ModsVanillaHalo => ModGet<Color>(ModDo(ModsVanillaAlien, "GetChannel", "halo")!, "first");
    static Dialog_StylingStation ModsVanillaOpenMirror() => new(Marked<Pawn>("van-milira"), Marked<Thing>("van-mirror"));

    static void ModsVanillaRecolour()
    {
        modsVanillaMirror = ModsVanillaOpenMirror(); modsVanillaHaloFirst = ModsVanillaHalo;
        var channels = ModsVanillaRace("colorChannels"); var halo = channels.Cast<object>().First(c => ModGet(c, "name") as string == "halo");
        PeopleIn(modsVanillaMirror, _ =>
        {
            ModSet(ModsVanillaStation, "editingFirstColor", true);
            var colours = (List<Color>)ModDo(ModsVanillaStation, "AvailableColors", halo, true)!; int number = colours.FindIndex(c => !c.IndistinguishableFrom(modsVanillaHaloFirst)); if (number < 0) throw new Exception("there is only one colour");
            ModsVanillaPress(r => ModsVanillaAbout(r.width, 16f) && ModsVanillaAbout(r.height, 16f), number, () => ModDo(ModsVanillaStation, "DoChannelInfo", new Rect(0f, 0f, 600f, 500f), halo, channels));
            modsVanillaHaloWanted = colours[number];
        });
    }

    static void ModsVanillaRevariant()
    {
        var pawn = Marked<Pawn>("van-milira"); pawn.Drawer.renderer.EnsureGraphicsInitialized();
        var addons = ModsVanillaRace("bodyAddons"); var addon = addons.Cast<object>().First(a => ModGet(a, "Name") as string == "milira ahoge"); modsVanillaAddon = addons.IndexOf(addon);
        var now = ModGet<List<int>>(ModsVanillaAlien, "addonVariants"); if (now == null || now.Count <= modsVanillaAddon) throw new Exception($"only {now?.Count ?? 0} addons have a variant");
        // Without its pictures the mod counts no variants. The host is only told the number.
        if (ModGet<int>(addon, "VariantCountMax") < 2) ModSet(addon, "variantCountMax", 3);
        modsVanillaVariant = (now[modsVanillaAddon] + 1) % ModGet<int>(addon, "VariantCountMax");
        PeopleIn(ModsVanillaOpenMirror(), _ =>
        {
            ModSet(ModsVanillaStation, "selectedIndexAddons", modsVanillaAddon);
            ModsVanillaPress(r => r.width > 40f && ModsVanillaAbout(r.width, r.height), modsVanillaVariant, () => ModDo(ModsVanillaStation, "DoAddonInfo", new Rect(0f, 0f, 600f, 500f), addon, addons));
        });
        modsVanillaVariants = now;
    }

    // ---- guest: the cases

    static IEnumerable<Case> ModsVanillaCases()
    {
        Setup("van hooks", () => { PeopleHooks(); ModsVanillaHooks(); });
        ModsVanillaParts();

        // Factory.
        yield return PeopleSteps("host: a splitter sends its goods to the south, then to the north", 14f, () => ModsVanillaAside("van-splitter") > 0.3f,
            (() => true, () => Meanwhile("van split south", Marked<Thing>("van-splitter"))),
            (() => ModsVanillaAside("van-splitter") < -0.3f, () => Meanwhile("van split north", Marked<Thing>("van-splitter"))));

        yield return PeopleSteps("host: the belt behind a turn is taken away", 12f, () => ModsVanillaWay("van-belt") == IntVec3.East && !ModGet<bool>(Marked<Thing>("van-belt"), "IsTurn"),
            (() => Exists("van-next") && ModsVanillaWay("van-belt") == IntVec3.North, () => Meanwhile("van next gone", Marked<Thing>("van-belt"))));

        yield return PeopleSteps("host: a belt is built there again", 12f, () => Exists("van-next") && ModsVanillaWay("van-belt") == IntVec3.North && ModGet<bool>(Marked<Thing>("van-belt"), "IsTurn"),
            (() => !Exists("van-next") && ModsVanillaWay("van-belt") == IntVec3.East, () => Meanwhile("van next again", Marked<Thing>("van-belt"))));

        yield return PeopleOnce("VanillaFurnitureExpandedFactory.Building_Conveyor+<>c__DisplayClass150_0::<GetGizmos>b__2",
            () => { Click(Marked<Thing>("van-lone"), "Building_Conveyor+<>c.<GetGizmos>b__150_0"); Choose("DisplayClass150_0.<GetGizmos>b__2"); },
            () => Marked<Thing>("van-lone").Rotation == Rot4.East && ModsVanillaWay("van-lone") == IntVec3.East, 8f);

        yield return PeopleOnce("host: a factory is built where a hopper stands", () => Meanwhile("van factory", Marked<Thing>("van-hopper")),
            () => ReferenceEquals(ModGet(Marked<Thing>("van-hopper"), "currentGraphic"), ModGet(ModType("VanillaFurnitureExpandedFactory.GraphicsCache"), "hopperOutput")), 10f);

        yield return PeopleOnce("VanillaFurnitureExpandedFactory.Building_FactoryHopper::<GetGizmos>b__5_1", () => Click(Marked<Thing>("van-hopper"), "Building_FactoryHopper.<GetGizmos>b__5_1"),
            () => !ModGet<bool>(Marked<Thing>("van-hopper"), "allowTaking"), 8f);

        // Work of a factory.
        yield return PeopleOnce("PipeSystem.CompAdvancedResourceProcessor+<>c__DisplayClass49_1::<get_ProcessesOptions>b__6",
            () => { Select(Marked<Thing>("van-drill")); Choose(ModGet<List<FloatMenuOption>>(ModsVanillaFactory, "ProcessesOptions"), "<get_ProcessesOptions>b__6"); },
            () => ModsVanillaProcesses(Marked<Thing>("van-drill")).Count == 1 && ModGet(ModsVanillaWork, "advancedProcessor") != null, 10f);

        yield return PeopleOnce("PipeSystem.Process::<get_Options>b__48_2",
            () => { Select(Marked<Thing>("van-drill")); Choose(ModGet<List<FloatMenuOption>>(ModsVanillaWork, "Options"), "<get_Options>b__48_2"); },
            () => ModGet(ModsVanillaWork, "repeatMode") == BillRepeatModeDefOf.Forever && ModGet<int>(ModsVanillaWork, "targetCount") == -1, 8f);

        int whole = 0;
        yield return PeopleOnce("CompAdvancedResourceProcessor.overclockMultiplier + PipeSystem.Process::Notify_OverclockChange",
            () =>
            {
                int ticks = ModGet<int>(ModsVanillaWork, "ticksOrQualityTicks");
                Click(Marked<Thing>("van-drill"), "CompAdvancedResourceProcessor+<>c__DisplayClass78_0.<CompGetGizmosExtra>b__2"); var window = ModWindow("PipeSystem.Window_Overclock");
                try { modsVanillaSlide = 1.5f; PeopleDraw(PeopleInside(window), true); } finally { modsVanillaSlide = null; window.Close(doCloseSound: false); }
                whole = ticks;
            },
            // The time only gets shorter on the host, and by the right part only if the new speed was there before the window was closed.
            () => whole > 0 && ModsVanillaAbout(ModGet<float>(ModsVanillaFactory, "overclockMultiplier"), 1.5f, 0.01f) && ModsVanillaAbout(ModGet<int>(ModsVanillaWork, "ticksOrQualityTicks") * 1.5f, whole, 3f), 10f);

        // Two players have the window open. The second one to close it must not count the same change once more.
        yield return PeopleOnce("CompAdvancedResourceProcessor.overclockMultiplier + PipeSystem.Process::Notify_OverclockChange",
            () =>
            {
                Window Open() { Click(Marked<Thing>("van-drill"), "CompAdvancedResourceProcessor+<>c__DisplayClass78_0.<CompGetGizmosExtra>b__2"); return ModWindow("PipeSystem.Window_Overclock"); }
                var first = Open(); var second = (Window)Activator.CreateInstance(first.GetType(), ModsVanillaFactory)!;
                try { modsVanillaSlide = 1f; PeopleDraw(PeopleInside(first), true); } finally { modsVanillaSlide = null; first.Close(doCloseSound: false); second.PostClose(); }
            },
            () => ModsVanillaAbout(ModGet<float>(ModsVanillaFactory, "overclockMultiplier"), 1f, 0.01f) && ModsVanillaAbout(ModGet<int>(ModsVanillaWork, "ticksOrQualityTicks"), whole, 4f), 10f);

        yield return PeopleSteps("host: the bar of a factory and its quality go up", 12f, ModsVanillaBar,
            // Once the guest has drawn the bar, it remembers its colour.
            (() => true, () => ModGet(ModsVanillaFactory, "BarFilledMat")),
            (() => true, () => Meanwhile("van nearly done", Marked<Thing>("van-drill"))));

        yield return PeopleKept("Process.suspended + PipeSystem.ProcessStack::Notify_ProcessChange",
            () => { var work = ModsVanillaWork; Select(Marked<Thing>("van-drill")); peoplePicture = TexButton.Suspend; PeopleDraw(() => ModDo(work, "DoInterface", 0f, 0f, 400f, 0), true); },
            () => ModGet<bool>(ModsVanillaWork, "suspended"), 8f);

        // Power.
        int? cool = null;
        yield return PeopleOnce("host: it gets hot in the room of a reactor", () => { int now = ModGet<int>(ModsVanillaReactor, "temperatureRightNow"); Meanwhile("van heat", Marked<Thing>("van-reactor")); cool = now; },
            () => cool is { } before && ModGet<int>(ModsVanillaReactor, "temperatureRightNow") > before + 12, 10f);

        yield return PeopleOnce("host: the roof over a reactor is opened", () => Meanwhile("van open roof", Marked<Thing>("van-reactor")), () => ModGet<bool>(ModsVanillaReactor, "noReactorRoom"), 10f);

        yield return PeopleOnce("host: a wall is built in the way of the wind", () => Meanwhile("van wind wall", Marked<Thing>("van-wind")),
            () => ModsVanillaFind<Thing>("van-windwall") is { } wall && ModGet<List<IntVec3>>(ModComp(Marked<Thing>("van-wind"), "VanillaPowerExpanded.CompPowerAdvancedWind"), "windPathBlockedCells").Contains(wall.Position), 10f);

        yield return PeopleOnce("host: a second mill uses the water of the first", () => Meanwhile("van other mill", Marked<Thing>("van-mill")),
            () => ModGet<bool>(ModComp(Marked<Thing>("van-mill"), "VanillaPowerExpanded.CompPowerAdvancedWater"), "waterDoubleUsed"), 10f);

        // Animals.
        yield return PeopleOnce("host: a fleshbeast swallows something", () => Meanwhile("van eats", Marked<Pawn>("van-eater")),
            () => Exists("van-eaten") && Marked<Pawn>("van-eater") is var eater && Marked<Thing>("van-eaten").holdingOwner?.Owner == eater && map.spawnedThings.Contains(eater) && map.spawnedThings.Count == map.listerThings.AllThings.Count, 10f);
        const string draft = "intent.Draft";
        yield return PeopleSteps(draft, 22f, () => Marked<Pawn>("van-lion").Drafted,
            (() => !ModsVanillaObeys("van-lion"), () => Meanwhile("van lion learns", Marked<Pawn>("van-lion"))),
            (() => ModsVanillaObeys("van-lion"), () => Click(Marked<Pawn>("van-lion"), "Draft")));

        yield return PeopleSteps(draft, 20f, () => Marked<Pawn>("van-pig").Drafted,
            (() => !ModsVanillaObeys("van-pig") && !ModsVanillaFloats("van-pig"), () => Meanwhile("van pelt", Marked<Pawn>("van-pig"))),
            (() => ModsVanillaObeys("van-pig") && ModsVanillaFloats("van-pig"), () => Click(Marked<Pawn>("van-pig"), "Draft")));
        // It has come more than once by then: what the old pelt leaves behind must not take away what the new one gives.
        yield return PeopleOnce("host: the pig with the pelt has eaten", () => Meanwhile("van pig eats", Marked<Pawn>("van-pig")),
            () => Marked<Pawn>("van-pig") is var pig && pig.needs.food.CurLevelPercentage is > 0.85f and < 0.94f && ModsVanillaObeys("van-pig") && ModsVanillaFloats("van-pig"), 14f);

        yield return PeopleOnce("host: a chameleon yak stands on sand", () => Meanwhile("van sand", Marked<Pawn>("van-yak")),
            () =>
            {
                var yak = Marked<Pawn>("van-yak"); var comp = ModComp(yak, "VEF.AnimalBehaviours.CompGraphicByTerrain");
                return ModGet(comp, "currentName") as string == "Sand" && ModGet<int>(comp, "indexTerrain") == 4 && SeenNodes(yak).SelectMany(n => n.Graphics).Any(g => g?.path?.EndsWith("_Desert", StringComparison.Ordinal) == true);
            }, 14f);

        // Looks of buildings.
        yield return PeopleSteps("VEF.Buildings.CompRandomBuildingGraphic::<CompGetGizmosExtra>b__10_0", 14f,
            () => ModsVanillaFind<Thing>("van-table") is { } table && table.Graphic.path != modsVanillaPictures[2] && modsVanillaPictures.Contains(table.Graphic.path) && table.Graphic.path == ModsVanillaPath(table),
            (() => true, () => Meanwhile("van table")),
            (() => ModsVanillaFind<Thing>("van-table") is { } table && table.Graphic.path == modsVanillaPictures[2], () => Click(Marked<Thing>("van-table"), "CompRandomBuildingGraphic.<CompGetGizmosExtra>b__10_0")));

        string? picture = null;
        yield return PeopleOnce("VEF.Buildings.Dialog_ChooseGraphic+<>c__DisplayClass10_1::<DoWindowContents>b__0",
            () =>
            {
                var table = Marked<Thing>("van-table"); int other = ModsVanillaPath(table) == modsVanillaPictures[0] ? 1 : 0;
                Click(table, "CompRandomBuildingGraphic.<CompGetGizmosExtra>b__10_2"); var window = ModWindow("VEF.Buildings.Dialog_ChooseGraphic");
                try { ModsVanillaPress(r => ModsVanillaAbout(r.width, 128f) && ModsVanillaAbout(r.height, 128f), other, PeopleInside(window)); } finally { if (Find.WindowStack.Windows.Contains(window)) window.Close(doCloseSound: false); }
                picture = modsVanillaPictures[other];
            },
            () => picture != null && ModsVanillaPath(Marked<Thing>("van-table")) == picture && Marked<Thing>("van-table").Graphic.path == picture, 8f);

        int piece = -1;
        yield return PeopleOnce("VEF.Buildings.CompCustomizableGraphic+<>c__DisplayClass6_2::<SelectGraphicMenu>b__4",
            () =>
            {
                var couch = Marked<Thing>("van-couch"); Click(couch, "CompCustomizableGraphic"); var menu = Find.WindowStack.WindowOfType<FloatMenu>() ?? throw new Exception("no menu is open");
                var choice = menu.options.First(o => o.action?.Method.Name == "<SelectGraphicMenu>b__4" && ModGet<int>(o.action.Target!, "index") != couch.overrideGraphicIndex); int index = ModGet<int>(choice.action.Target!, "index");
                choice.Chosen(false, menu); menu.Close(doCloseSound: false); piece = index;
            },
            () => piece >= 0 && Marked<Thing>("van-couch").overrideGraphicIndex == piece, 8f);

        // Styling station of the alien races.
        yield return PeopleOnce("AlienRace.AlienPartGenerator+AlienComp::OverwriteColorChannel", ModsVanillaRecolour, () => modsVanillaHaloWanted is { } wanted && ModsVanillaHalo.IndistinguishableFrom(wanted), 14f);

        yield return PeopleOnce("AlienRace.AlienPartGenerator+AlienComp::set_ColorChannels",
            () => PeopleIn(modsVanillaMirror ?? throw new Exception("the window was never made"), window =>
            {
                PeoplePress("Cancel".Translate(), () => window.DrawBottomButtons(new Rect(0f, 0f, 900f, 700f)));
                modsVanillaPutBack = ModGet(ModsVanillaAlien, "ColorChannels");
            }),
            // The guest puts the old colours back at once; another table of them can only have come from the host.
            () => modsVanillaPutBack != null && !ReferenceEquals(ModGet(ModsVanillaAlien, "ColorChannels"), modsVanillaPutBack) && ModsVanillaHalo.IndistinguishableFrom(modsVanillaHaloFirst), 14f);

        yield return PeopleOnce("AlienComp.addonVariants", ModsVanillaRevariant,
            () => modsVanillaVariants != null && ModGet(ModsVanillaAlien, "addonVariants") is List<int> now && !ReferenceEquals(now, modsVanillaVariants) && now.Count > modsVanillaAddon && now[modsVanillaAddon] == modsVanillaVariant, 14f);

        // Pipes.
        yield return PeopleSteps("host: two tanks that touch and one alone are built, then more flows in", 16f,
            () => ModsVanillaAbout(ModsVanillaStored("van-tank1"), 95f) && ModsVanillaAbout(ModsVanillaStored("van-tank2"), 95f) && ModsVanillaAbout(ModsVanillaStored("van-tank3"), 10f),
            (() => true, () => Meanwhile("van tanks")),
            (() => ModsVanillaAbout(ModsVanillaStored("van-tank1"), 75f) && ModsVanillaAbout(ModsVanillaStored("van-tank3"), 10f), () => Meanwhile("van more", Marked<Thing>("van-tank1"))));

        // Faces.
        string? eyes = null;
        yield return PeopleOnce("FacialAnimation.NL_SelectPartWindow+<>c__DisplayClass43_3::<DrawAnimationPawnParamFacial>b__7",
            () =>
            {
                string now = ModsVanillaEyes ?? throw new Exception("the face has no eyes yet"); var pawn = Marked<Pawn>("van-face");
                PeoplePress(now, () => ModDo(ModType("FacialAnimation.NL_SelectPartWindow"), "DrawAnimationPawnParamFacial", new Rect(0f, 0f, 800f, 600f), pawn));
                var menu = Find.WindowStack.WindowOfType<FloatMenu>() ?? throw new Exception("no menu is open"); var choice = menu.options.First(o => !o.Disabled && o.Label != now);
                string label = choice.Label; choice.Chosen(false, menu); menu.Close(doCloseSound: false); eyes = label;
            },
            () => eyes != null && ModsVanillaEyes == eyes, 12f);
    }
}
