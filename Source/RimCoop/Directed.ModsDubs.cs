using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimCoop;

/// <summary>Rimatomics, Rimefeller, Dubs Mint Minimap and Dubs Mint Menus.</summary>
internal static partial class Directed
{
    const string ModsDubsTerminal = "Rimatomics.Dialog_ReactorConsole", ModsDubsShield = "Rimatomics.CompRimatomicsShield", ModsDubsUpgrades = "Rimatomics.CompUpgradable",
        ModsDubsTank = "Rimefeller.CompStorageTank", ModsDubsCracker = "Rimefeller.CompCrudeCracker", ModsDubsRefinery = "Rimefeller.CompRefinery", ModsDubsDerrick = "Rimefeller.CompOilDerrick",
        ModsDubsPinger = "DubsMintMinimap.MapPingTool", ModsDubsOwners = "DubsMintMenus.Dialog_AssignBuildingOwner";

    static object ModsDubsOil() => ModMapComp("Rimefeller.MapComponent_Rimefeller");
    static List<object> ModsDubsFields(object oil) => ((IEnumerable)ModGet(ModGet(oil, "OilGrid")!, "Fields")!).Cast<object>().ToList();
    static HashSet<IntVec3> ModsDubsArea(object field) => ModGet<HashSet<IntVec3>>(field, "GridArea");
    static object ModsDubsPart(string name) => ModGet(ModType("Rimatomics.DubDef"), name) ?? throw new Exception("there is no part " + name);

    // ---- host

    static bool ModsDubsFree(CellRect rect) => rect.InBounds(map)
        && rect.Cells.All(c => map.edificeGrid[c] is not { def.building.isNaturalRock: false } && c.GetFirstPawn(map) == null && !c.GetThingList(map).Any(t => t.questTags != null))
        // A wire of somebody else would switch the machines off.
        && rect.ExpandedBy(7).ClipInsideMap(map).Cells.All(c => c.GetTransmitter(map) == null);

    /// <summary>Clears the ground for several buildings that belong together, as near to the middle of the map as it can be.</summary>
    static IntVec3 ModsDubsSite(CellRect around, IEnumerable<IntVec3> among)
    {
        foreach (var cell in among.OrderBy(c => c.DistanceToSquared(map.Center)))
        {
            var rect = around.MovedBy(cell); if (!ModsDubsFree(rect)) continue;
            foreach (var c in rect.Cells.ToList())
            {
                foreach (var thing in c.GetThingList(map).ToList()) if (thing.def.destroyable) thing.Destroy();
                map.terrainGrid.SetTerrain(c, TerrainDefOf.Concrete); map.roofGrid.SetRoof(c, null); map.fogGrid.Unfog(c);
            }
            return cell;
        }
        return IntVec3.Invalid;
    }

    static Thing ModsDubsPlace(string def, IntVec3 cell, string mark)
    {
        var kind = ThingDef.Named(def); var made = ThingMaker.MakeThing(kind, kind.MadeFromStuff ? GenStuff.DefaultStuffFor(kind) : null); if (kind.CanHaveFaction) made.SetFactionDirect(Faction.OfPlayer);
        GenSpawn.Spawn(made, cell, map, Rot4.North);
        if (made.TryGetComp<CompPowerTrader>() is { } power) power.PowerOn = true;
        return Mark(made, mark);
    }

    static void ModsDubsPrepare()
    {
        Setup("ModsDubs research", () =>
        {
            object known = ModGet(ModType("Rimatomics.RimatomicsResearch"), "_instance") ?? throw new Exception("there is no research");
            foreach (string name in new[] { "NuclearReactor", "ATOMProject", "ResearchMEPS" })
                foreach (object step in (IEnumerable)ModGet(ModDo(ModType("Rimatomics.RimatomicResearchDef"), "Named", name)!, "Steps")!) ModDo(known, "Complete", step);
            // Otherwise the first one in the row is begun at once.
            Find.ResearchManager.SetCurrentProject(DefDatabase<ResearchProjectDef>.AllDefsListForReading.First(p => p.CanStartNow && p.knowledgeCategory == null));
        });
        HostDoes("ModsDubs sale", _ => ModSet(ModsDubsForSale(), "price", -1));
        Setup("ModsDubs radar", () =>
        {
            var radar = Build("RadarDish", "ModsDubs radar"); ModDo(radar, "SetMode", "woodland");
            // The button only comes once the building knows the part.
            ModDo(ModComp(radar, ModsDubsUpgrades), "Toggers", ModsDubsPart("ATOM"), Enum.Parse(ModType("Rimatomics.UpgradeState"), "None"));
        });
        Setup("ModsDubs shield", () =>
        {
            var shield = Build("RimatomicsShieldGenerator", "ModsDubs shield"); ModDo(shield, "SetMode", "woodland");
            ModDo(ModComp(shield, ModsDubsUpgrades), "InstallUpgrade", ModsDubsPart("MEPS"));
        });
        Setup("ModsDubs weapon", () => ModDo(Build("PPCADS", "ModsDubs weapon"), "SetMode", "woodland"));
        Setup("ModsDubs detector", () => Build("RadiationDetector", "ModsDubs detector"));
        Setup("ModsDubs bed", () => Build("Bed", "ModsDubs bed"));
        Setup("ModsDubs reactor", () =>
        {
            var at = ModsDubsSite(CellRect.FromLimits(-9, -6, 9, 9), map.AllCells); if (!at.IsValid) throw new Exception("no room for a reactor");
            // What needs a pipe between them stands wall to wall.
            var store = ModsDubsPlace("PPC", at + new IntVec3(-4, 0, 2), "ModsDubs capacitor"); store.TryGetComp<CompPowerBattery>().SetStoredEnergyPct(1f);
            ModsDubsPlace("ReactorControl", at, "ModsDubs console");
            ModsDubsPlace("ReactorCoreA", at + new IntVec3(0, 0, 4), "ModsDubs core");
            ModsDubsPlace("Turbine", at + new IntVec3(4, 0, 4), "ModsDubs turbine");
            ModsDubsPlace("Transformer", at + new IntVec3(7, 0, 4), "ModsDubs transformer");
            ModsDubsPlace("PPCWeaponsConsole", at + new IntVec3(-6, 0, -2), "ModsDubs weapons console");
            ModDo(ModMapComp("Rimatomics.MapComponent_Rimatomics"), "RegenGrids");
        });
        Setup("ModsDubs people", () =>
        {
            foreach (var (mark, x) in new[] { ("ModsDubs worker", 1), ("ModsDubs other", 3) })
            {
                var pawn = LettersAble(mark); pawn.DeSpawn(); pawn.workSettings?.DisableAll(); pawn.skills.GetSkill(SkillDefOf.Intellectual).Level = 20;
                GenSpawn.Spawn(pawn, Marked<Building>("ModsDubs console").InteractionCell + new IntVec3(x, 0, -2), map);
            }
        });
        Setup("ModsDubs refinery", () =>
        {
            var at = ModsDubsSite(CellRect.FromLimits(-6, -8, 7, 6), map.AllCells); if (!at.IsValid) throw new Exception("no room for a refinery");
            ModsDubsPlace("CrudeCracker", at, "ModsDubs cracker");
            ModSet(ModComp(ModsDubsPlace("OilStorage", at + new IntVec3(-4, 0, 0), "ModsDubs oil tank"), ModsDubsTank), "Storage", 2000.0);
            ModSet(ModComp(ModsDubsPlace("FuelStorage", at + new IntVec3(0, 0, 4), "ModsDubs fuel tank"), ModsDubsTank), "Storage", 1000.0);
            ModsDubsPlace("SynthreadRefiner", at + new IntVec3(5, 0, 0), "ModsDubs refinery");
            // Nobody goes there by himself.
            ModSet(ModsDubsPlace("ResourceConsole", at + new IntVec3(0, 0, -6), "ModsDubs oil console"), "OperatorSkillLimit", new IntRange(20, 20));
            ModDo(ModsDubsOil(), "RegenPipeGrids");
        });
        Setup("ModsDubs derrick", () =>
        {
            object oil = ModsDubsOil();
            for (int i = 0; i < 60; i++)
            {
                var at = ModsDubsSite(CellRect.FromLimits(-3, -3, 3, 3), ModsDubsFields(oil).SelectMany(ModsDubsArea).ToList());
                if (at.IsValid) { ModsDubsPlace("OilWell", at, "ModsDubs derrick"); return; }
                ModDo(oil, "RerollOilGrids");
            }
            throw new Exception("no oil that can be reached");
        });

        HostDoes("ModsDubs fuel", on => { ModDo(on!, "maxfuel"); ModSet(on!, "TargetControlRodTo", 0.02f); });
        HostDoes("ModsDubs rods", on => ModSet(on!, "TargetControlRodTo", 0.02f));
        HostDoes("ModsDubs scram", on => ModDo(on!, "SCRAM"));
        HostDoes("ModsDubs end job", on => ((Pawn)on!).jobs.EndCurrentJob(JobCondition.Succeeded));
        HostDoes("ModsDubs own console", on =>
        {
            var job = JobMaker.MakeJob(DefDatabase<JobDef>.GetNamed("UseReactorConsole"), Marked<Thing>("ModsDubs console"));
            if (!((Pawn)on!).jobs.TryTakeOrderedJob(job, JobTag.Misc)) throw new Exception("the host's colonist does not go");
        });
        HostDoes("ModsDubs drain", _ => Marked<Thing>("ModsDubs capacitor").TryGetComp<CompPowerBattery>().SetStoredEnergyPct(0.25f));
        HostDoes("ModsDubs camouflage", on => ModDo(on!, "SetMode", "desert"));
        HostDoes("ModsDubs break", on =>
        {
            object shield = ModComp(on!, ModsDubsShield); ModDo(shield, "BreakShield", new DamageInfo(DamageDefOf.EMP, 10f));
            ModSet(shield, "lastInterceptAngle", 123f); ModSet(shield, "lastInterceptTicks", Find.TickManager.TicksGame);
        });
        HostDoes("ModsDubs rads", on => ModDo(on!, "DetectRads", 7.5f));
        HostDoes("ModsDubs rads over", on => ModSet(on!, "TicksSinceDetection", 2));
        HostDoes("ModsDubs install", on => ModDo(ModComp(on!, ModsDubsUpgrades), "InstallUpgrade", ModsDubsPart("ATOM")));
        HostDoes("ModsDubs man", on => ModSet(on!, "lastTick", Find.TickManager.TicksGame + 100000));
        HostDoes("ModsDubs leave", on => ModSet(on!, "lastTick", -100000));
        HostDoes("ModsDubs oil", on => ModSet(ModComp(on!, ModsDubsTank), "Storage", 7500.0));
        HostDoes("ModsDubs drill", on => ModDo(ModComp(on!, ModsDubsDerrick), "debugDrill"));
        HostDoes("ModsDubs spill", on => ModDo(ModGet(ModsDubsOil(), "OilSpillGrid")!, "AddAt", on!.Position, 12f, true));
        HostDoes("ModsDubs ping", on => ModDo(ModType(ModsDubsPinger), "bint", on!.Position, map.uniqueID));
        HostDoes("ModsDubs attack", on =>
        {
            // Somebody else may have been attacked a moment ago, and then there is no second alarm for a while.
            ModDo(AccessTools.Inner(typeof(Upkeep), "Alerts"), "Reset");
            var rat = PawnGenerator.GeneratePawn(PawnKindDef.Named("Rat")); GenSpawn.Spawn(rat, GenAdj.CellsAdjacentCardinal(on!).First(c => c.InBounds(map) && c.Standable(map)), map);
            if (!rat.meleeVerbs.TryMeleeAttack(on!)) throw new Exception("the rat does not bite");
        });
        HostDoes("ModsDubs newcomer", on => Put(Mark(Colonist(), "ModsDubs newcomer"), on!.Position));
        HostDoes("ModsDubs seeds", _ =>
        {
            object oil = ModsDubsOil(); var old = ModsDubsFields(oil).Select(ModsDubsArea).ToList();
            for (int i = 0; i < 60; i++)
            {
                ModDo(oil, "RerollOilGrids"); var fresh = ModsDubsFields(oil);
                if (fresh.Count > 0 && fresh.Count >= old.Count && !old.Exists(area => area.Contains(ModGet<IntVec3>(fresh[0], "RootCell")))) return;
            }
            throw new Exception("no other fields come out");
        });
    }

    // ---- guest

    static double ModsDubsTime => System.Diagnostics.Stopwatch.GetElapsedTime(since).TotalSeconds;

    /// <summary>Like <see cref="Then"/>, and says at the end of the time what it is still waiting for.</summary>
    static Func<bool> ModsDubsSteps(float seconds, params (string What, Func<bool> Step)[] steps)
    {
        int at = 0;
        return () =>
        {
            while (at < steps.Length && steps[at].Step()) at++;
            if (at == steps.Length) return true;
            return ModsDubsTime > seconds - 0.5 ? throw new Exception("still waiting for " + steps[at].What) : false;
        };
    }

    static object ModsDubsResearch => ModDo(ModType("Rimatomics.DubUtils"), "GetResearch")!;
    static bool ModsDubsBought(object project) => (bool)ModDo(ModsDubsResearch, "IsPurchased", project)!;
    /// <summary>The same one in both games.</summary>
    static Def ModsDubsForSale() => GenDefDatabase.GetAllDefsInDatabaseForDef(ModType("Rimatomics.RimatomicResearchDef")).Where(d => !ModsDubsBought(d)).OrderBy(d => d.defName, StringComparer.Ordinal).First();
    static bool ModsDubsAtWork(string pawn) => Marked<Pawn>(pawn).CurJobDef?.defName == "UseReactorConsole";
    static string ModsDubsPicture(string mark) => Marked<Building>(mark).Graphic.path;
    static bool ModsDubsPinged(IntVec3 cell, bool alarm) => RealTime.moteList.allMotes.Any(m => m.GetType().FullName == "DubsMintMinimap.MotePlayerPing" && m.Position == cell && ModGet<bool>(m, "MinimapOnly") == alarm);

    static IEnumerable<Case> ModsDubsCases()
    {
        const string meanwhile = "RimCoop.Commands::Rehearse", takesConsole = "Rimatomics.ReactorControl+<>c__DisplayClass71_0::<GetFloatMenuOptions>b__0";
        object Console() => Marked<Building>("ModsDubs console");
        object Core() => Marked<Building>("ModsDubs core");
        void ToConsole() => RightClick(Marked<Pawn>("ModsDubs worker"), Marked<Building>("ModsDubs console"), "critManageReactor".Translate());

        // ---- the terminal of the reactor
        yield return new(takesConsole + " + " + meanwhile, ToConsole, ModsDubsSteps(20,
            ("the terminal", () => ModOpen(ModsDubsTerminal)),
            ("the right reactor and the right colonist in it", () => ReferenceEquals(ModGet(ModWindow(ModsDubsTerminal), "reactor"), Core()) && ReferenceEquals(ModGet(ModWindow(ModsDubsTerminal), "neg"), Marked<Pawn>("ModsDubs worker"))),
            ("the end", Once(() => Meanwhile("ModsDubs end job", Marked<Pawn>("ModsDubs worker")))),
            ("the terminal to close", () => !ModOpen(ModsDubsTerminal)),
            // The host has ended the work. The window that closes on this screen must not end it once more.
            ("nothing more to be sent", () => sent.Exists(s => s.EndsWith("::EndJob", StringComparison.Ordinal)) ? throw new Exception("the end of the work was sent back") : true)), 20);

        float warm = 0;
        yield return new(string.Join(" + ", takesConsole, meanwhile, "Rimatomics.reactorCore::Startup", "Rimatomics.ReactorControl::EngageAutoThrottle", "Rimatomics.ReactorControl::DisengageAutoThrottle", "Rimatomics.ReactorControl::EndJob"), () =>
        {
            warm = ModGet<float>(Core(), "RealTempPct"); if (warm > 0.3f) throw new Exception("the core is hot already: " + warm);
            Meanwhile("ModsDubs fuel", Marked<Building>("ModsDubs core")); ToConsole();
        }, ModsDubsSteps(30,
            ("the terminal", () => ModOpen(ModsDubsTerminal)),
            ("the buttons", Once(() => { var window = ModWindow(ModsDubsTerminal); ModDo(ModGet(window, "reactor")!, "Startup"); ModDo(ModGet(window, "rc")!, "EngageAutoThrottle"); })),
            ("the values of the automatic throttle", () => ModGet<bool>(Console(), "AutoThrottle") && ModGet(Console(), "ThrottleState")!.ToString() != "Off" && ModGet<float>(Console(), "ThrottleExcess") != 0f),
            ("the other buttons", Once(() => { ModDo(ModGet(ModWindow(ModsDubsTerminal), "rc")!, "DisengageAutoThrottle"); ModWindow(ModsDubsTerminal).Close(doCloseSound: false); })),
            ("the colonist to leave", () => !ModsDubsAtWork("ModsDubs worker") && !ModOpen(ModsDubsTerminal)),
            ("the throttle to be off", () => !ModGet<bool>(Console(), "AutoThrottle") && ModGet(Console(), "ThrottleState")!.ToString() == "Off"),
            // Without anything that cools, the automatic throttle has drawn the rods in at once.
            ("the rods", Once(() => Meanwhile("ModsDubs rods", Marked<Building>("ModsDubs core")))),
            ("a warm core", () => ModGet<float>(Core(), "RealTempPct") > warm + 0.2f && ModGet<float>(Core(), "MaxPowerPossible") > 0f && ModGet<float>(Core(), "MaxPowerForFuelLevel") > 0f)), 30);

        // The rods came while the guest was looking on, and the turbine stood still until the core was warm.
        yield return new("host: the rods in the core, and what the turbine makes of the steam", () => { }, ModsDubsSteps(15,
            ("the rods", () => ModGet<int>(Core(), "FuelCount") == ModGet<int>(Core(), "SlotCount") && ModGet<IDictionary>(Core(), "SlotStatus").Values.Cast<object>().Count(s => s.ToString() == "New") == ModGet<int>(Core(), "SlotCount")),
            ("the turbine", () => { object turbine = Marked<Building>("ModsDubs turbine"); return ModGet<float>(turbine, "UncappedPowerGeneration") > 0f && ModGet<float>(turbine, "UncooledWater") > 0f; }),
            ("the steam", () => ModGet<float>(ModGet(Marked<Building>("ModsDubs turbine"), "SteamNet")!, "SteamLoopRatio") > 0f && ModGet<float>(Core(), "totalPowerPct") > 0f),
            ("the end", Once(() => Meanwhile("ModsDubs scram", Marked<Building>("ModsDubs core"))))), 15);

        bool opened = false; double came = 0;
        yield return new("host: a colonist whom the host sends to the console", () => Meanwhile("ModsDubs own console", Marked<Pawn>("ModsDubs other")), ModsDubsSteps(20,
            ("the colonist at the console", () =>
            {
                opened |= ModOpen(ModsDubsTerminal); if (!ModsDubsAtWork("ModsDubs other") || Marked<Pawn>("ModsDubs other").Position != Marked<Building>("ModsDubs console").InteractionCell) return false;
                came = ModsDubsTime; return true;
            }),
            ("a moment without a terminal", () => { opened |= ModOpen(ModsDubsTerminal); return opened ? throw new Exception("the terminal of the host has opened on this screen") : ModsDubsTime > came + 2.5; }),
            ("the end", Once(() => Meanwhile("ModsDubs end job", Marked<Pawn>("ModsDubs other")))),
            ("the colonist to leave", () => !ModsDubsAtWork("ModsDubs other") && !ModOpen(ModsDubsTerminal))), 20);

        // ---- which reactor the console belongs to
        yield return new("Rimatomics.Command_SetModeulID+<>c__DisplayClass2_0::<ProcessInput>b__0", () =>
        {
            if (!ReferenceEquals(ModGet(Console(), "CoreLink"), Core())) throw new Exception("the console has no reactor to begin with");
            Click(Console(), "Command_SetModeulID"); Choose("Beta");
        }, ModsDubsSteps(20,
            ("the console to lose its reactor", () => ModGet(Console(), "CoreLink") == null && ModGet<IList>(Console(), "FedNets").Count == 0),
            ("the way back", Once(() =>
            {
                // What it shows must be made anew, not only be left over.
                ModSet(Console(), "fuelGrid", null); ModGet<IList>(Console(), "slotmats").Clear();
                Click(Console(), "Command_SetModeulID"); Choose("Alpha");
            })),
            ("its reactor again", () => ReferenceEquals(ModGet(Console(), "CoreLink"), Core())),
            ("the lights of the rods", () => ModGet(Console(), "fuelGrid") is Vector3[] lights && lights.Length == ModGet<IList>(Core(), "FuelCells").Count && ModGet<IList>(Console(), "slotmats").Count == lights.Length),
            ("the net that it feeds", () => Marked<Building>("ModsDubs transformer").TryGetComp<CompPowerTrader>().PowerNet is { } net && ModGet<IList>(Console(), "FedNets").Contains(net))), 20);

        // ---- weapons
        yield return new("Rimatomics.Command_SetCamoMode+<>c__DisplayClass3_0::<ProcessInput>b__0", () =>
        {
            // Drawn once, so that the old picture is remembered.
            if (!ModsDubsPicture("ModsDubs radar").EndsWith("-woodland", StringComparison.Ordinal)) throw new Exception("the radar looks like " + ModsDubsPicture("ModsDubs radar"));
            Click(Marked<Building>("ModsDubs radar"), "Command_SetCamoMode"); Choose("desert");
        }, () => ModsDubsPicture("ModsDubs radar").EndsWith("-desert", StringComparison.Ordinal) && ModGet<Graphic>(Marked<Building>("ModsDubs radar"), "turretMat").path.EndsWith("-desert", StringComparison.Ordinal), 12);

        string[] painted = { "ModsDubs radar", "ModsDubs shield", "ModsDubs weapon" };
        yield return new("Rimatomics.Command_SetCamoMode+<>c__DisplayClass3_1::<ProcessInput>b__1 + " + meanwhile, () =>
        {
            foreach (string mark in painted) if (ModsDubsPicture(mark).EndsWith("-snow", StringComparison.Ordinal)) throw new Exception(mark + " is white already");
            Click(Marked<Building>("ModsDubs radar"), "Command_SetCamoMode"); Choose("All snow");
        }, ModsDubsSteps(25,
            ("everything to be white", () => painted.All(mark => ModsDubsPicture(mark).EndsWith("-snow", StringComparison.Ordinal))),
            ("the brush of the host", Once(() => Meanwhile("ModsDubs camouflage", Marked<Building>("ModsDubs shield")))),
            ("the colour of the host", () => ModsDubsPicture("ModsDubs shield").EndsWith("-desert", StringComparison.Ordinal))), 25);

        float radius = 0; object Shield() => ModComp(Marked<Building>("ModsDubs shield"), ModsDubsShield); string Bubble() => ModGet(Shield(), "ShieldState")!.ToString()!;
        yield return new("Rimatomics.CompRimatomicsShield::<CompGetGizmosExtra>b__36_0 + " + meanwhile, () =>
        {
            if (Bubble() != "Active") throw new Exception("the shield is down"); radius = ModGet<float>(Shield(), "Radius"); Click(Marked<Building>("ModsDubs shield"), "Increase radius");
        }, ModsDubsSteps(30,
            ("a larger shield", () => ModGet<float>(Shield(), "Radius") > radius + 0.5f && Math.Abs(ModGet<float>(Shield(), "Radius") - ModGet<float>(Shield(), "targetRadius")) < 0.3f),
            ("the blow", Once(() => Meanwhile("ModsDubs break", Marked<Building>("ModsDubs shield")))),
            ("the shield to break", () => Bubble() == "Resetting" && ModGet<int>(Shield(), "lastInterceptTicks") > 0 && Math.Abs(ModGet<float>(Shield(), "lastInterceptAngle") - 123f) < 1f),
            ("the shield to come back", () => Bubble() == "Active")), 30);

        yield return new("host: the detector ticks, and falls silent", () =>
        {
            if (ModGet<int>(Marked<Building>("ModsDubs detector"), "TicksSinceDetection") > 0) throw new Exception("it ticks already"); Meanwhile("ModsDubs rads", Marked<Building>("ModsDubs detector"));
        }, ModsDubsSteps(20,
            ("the light", () => ModGet<int>(Marked<Building>("ModsDubs detector"), "TicksSinceDetection") > 0 && Math.Abs(ModGet<float>(Marked<Building>("ModsDubs detector"), "LastDetection") - 7.5f) < 0.1f),
            ("the end", Once(() => Meanwhile("ModsDubs rads over", Marked<Building>("ModsDubs detector")))),
            ("the dark", () => ModGet<int>(Marked<Building>("ModsDubs detector"), "TicksSinceDetection") <= 0)), 20);

        object Radar() => Marked<Building>("ModsDubs radar");
        yield return new("Rimatomics.CompUpgradable+<>c__DisplayClass15_0::<CompGetGizmosExtra>b__2 + " + meanwhile, () =>
        {
            if (ModGet<bool>(Radar(), "HasATOM")) throw new Exception("it is built in already"); Click(Radar(), "Gizmo_Upgrades");
        }, ModsDubsSteps(20,
            ("the wish", () => ModGet<bool>(ModComp((Thing)Radar(), ModsDubsUpgrades), "NeedsUpgrade")),
            ("the work", Once(() => Meanwhile("ModsDubs install", (Thing)Radar()))),
            // The radar only looks for the part when it is told that there is a new one.
            ("the radar to know it", () => ModGet<bool>(Radar(), "HasATOM"))), 20);

        yield return new("host: what is left in the capacitors", () =>
        {
            if (ModGet<float>(Marked<Building>("ModsDubs weapons console"), "currentPPC") < 2100f) throw new Exception("they are empty already"); Meanwhile("ModsDubs drain", Marked<Building>("ModsDubs weapons console"));
        },
            () => ModGet<float>(Marked<Building>("ModsDubs weapons console"), "currentPPC") is > 1000f and < 2000f && ModGet<float>(Marked<Building>("ModsDubs weapons console"), "totalPPC") is > 5900f and < 6100f, 15);

        // ---- oil
        object OilConsole() => Marked<Building>("ModsDubs oil console"); object Cracker() => ModComp(Marked<Building>("ModsDubs cracker"), ModsDubsCracker); object Refinery() => ModComp(Marked<Building>("ModsDubs refinery"), ModsDubsRefinery);
        yield return new("Rimefeller.Building_ResourceConsole::AddRefineryBill + " + meanwhile, () =>
        {
            if (ModGet<bool>(OilConsole(), "Manned")) throw new Exception("somebody sits there already"); ModDo(OilConsole(), "AddRefineryBill", ThingDef.Named("Synthread"));
        }, ModsDubsSteps(40,
            ("the bill", () => ((IBillGiver)OilConsole()).BillStack.Bills is [var bill] && ReferenceEquals(ModGet(bill, "product"), ThingDef.Named("Synthread"))),
            ("somebody at the console", Once(() => Meanwhile("ModsDubs man", (Thing)OilConsole()))),
            ("everything to run", () => ModGet<bool>(OilConsole(), "Manned") && ModGet<bool>(Cracker(), "HighPowerMode") && ModGet<bool>(Refinery(), "HighPowerMode")),
            ("nobody at the console", Once(() => Meanwhile("ModsDubs leave", (Thing)OilConsole()))),
            ("everything to rest", () => !ModGet<bool>(OilConsole(), "Manned") && !ModGet<bool>(Cracker(), "HighPowerMode") && !ModGet<bool>(Refinery(), "HighPowerMode"))), 40);

        yield return new("Rimefeller.CompStorageTank::DrainToggle + " + meanwhile, () =>
        {
            if (ModGet<bool>(Cracker(), "brokenPipe")) throw new Exception("the cracker has no tank to begin with"); Click(Marked<Building>("ModsDubs fuel tank"), "DrainToggle");
        }, ModsDubsSteps(40,
            ("the cracker to miss its tank", () => ModGet<bool>(Cracker(), "brokenPipe")),
            ("the switch again", Once(() => Click(Marked<Building>("ModsDubs fuel tank"), "DrainToggle"))),
            ("the cracker to have it again", () => !ModGet<bool>(Cracker(), "brokenPipe")),
            ("more oil", Once(() => Meanwhile("ModsDubs oil", Marked<Building>("ModsDubs oil tank")))),
            ("the sum of the net", () => ModGet(Cracker(), "pipeNet") is { } net && ModGet<double>(net, "TotalOil") is > 7000 and < 7600 && ModGet<float>(net, "OilCapPct") is > 0.7f and < 0.76f)), 40);

        object Derrick() => ModComp(Marked<Building>("ModsDubs derrick"), ModsDubsDerrick);
        yield return new("host: a well is drilled", () =>
        {
            if (ModGet<bool>(Derrick(), "IsDrilled")) throw new Exception("it is drilled already"); Meanwhile("ModsDubs drill", Marked<Building>("ModsDubs derrick"));
        }, ModsDubsSteps(25,
            ("the well", () => ModGet(Derrick(), "well") is Thing { Spawned: true }),
            ("its field of oil", () => ModGet(ModGet(Derrick(), "well")!, "oilField") is { } field && ModsDubsFields(ModsDubsOil()).Contains(field)),
            ("what it says", () => ModGet<bool>(Derrick(), "IsDrilled") && ModGet<float>(Derrick(), "Capacity") > 0f && !((string?)ModDo(Derrick(), "CompInspectStringExtra")).NullOrEmpty())), 25);

        float Spilt(object grid) => ModGet<float[]>(grid, "Grid")[map.cellIndices.CellToIndex(Marked<Building>("ModsDubs detector").Position)];
        yield return new("host: oil on the ground", () =>
        {
            if (Spilt(ModGet(ModsDubsOil(), "OilSpillGrid")!) > 0f) throw new Exception("there is some already"); Meanwhile("ModsDubs spill", Marked<Building>("ModsDubs detector"));
        }, ModsDubsSteps(15,
            ("the oil", () => Spilt(ModGet(ModsDubsOil(), "OilSpillGrid")!) > 5f),
            // What the ground is drawn from has to be the same thing, and it has to be drawn again.
            ("the ground that shows it", () => map.mapDrawer.SectionAt(Marked<Building>("ModsDubs detector").Position).GetLayer(ModType("Rimefeller.XSectionLayer_OilSpill")) is { } layer && Spilt(ModGet(layer, "grid")!) > 5f
                && ModGet<ConditionalWeakTable<object, float[]>>(typeof(Upkeep), "drawnOil").TryGetValue(ModsDubsOil(), out var drawn) && drawn[map.cellIndices.CellToIndex(Marked<Building>("ModsDubs detector").Position)] > 5f)), 15);

        // ---- the small map
        yield return new("DubsMintMinimap.MapPingTool::bint + " + meanwhile, () =>
        {
            ModDo(ModType(ModsDubsPinger), "bint", map.Center, map.uniqueID); if (ModsDubsPinged(map.Center, false)) throw new Exception("it did not wait for the host");
        }, ModsDubsSteps(10,
            ("the own ping", () => ModsDubsPinged(map.Center, false)),
            ("the host", Once(() => Meanwhile("ModsDubs ping", (Thing)Radar()))),
            ("the ping of the host", () => ModsDubsPinged(((Thing)Radar()).Position, false))), 10);

        int alarm = 0; bool shown = true; object Wishes() => ModGet(ModType("DubsMintMinimap.DubsMintMinimapMod"), "Settings")!; int Alarm() => ModGet<int>(ModType("DubsMintMinimap.MainTabWindow_MiniMap"), "AlertTicks");
        // The host itself has not asked for these alarms.
        yield return new("host: something of the colony is attacked", () => { shown = ModGet<bool>(Wishes(), "MinimapOpen"); ModSet(Wishes(), "MinimapOpen", true); ModSet(Wishes(), "AttackAlerts", true); alarm = Alarm(); Meanwhile("ModsDubs attack", Marked<Building>("ModsDubs bed")); }, ModsDubsSteps(10,
            ("the alarm", () => Alarm() != alarm && ModsDubsPinged(Marked<Building>("ModsDubs bed").Position, true)),
            ("the end", Once(() => { ModSet(Wishes(), "AttackAlerts", false); ModSet(Wishes(), "MinimapOpen", shown); }))), 10);

        // ---- the other menus
        List<Pawn> Listed(string list) => ModGet<List<Pawn>>(ModWindow(ModsDubsOwners), list);
        yield return new("RimWorld.CompAssignableToPawn_Bed::TryAssignPawn + " + meanwhile, () =>
        {
            Click(Marked<Building_Bed>("ModsDubs bed"), "CompAssignableToPawn.<CompGetGizmosExtra>");
            Meanwhile("ModsDubs newcomer", Marked<Building_Bed>("ModsDubs bed"));
        }, ModsDubsSteps(20,
            ("the newcomer in the open window", () => Exists("ModsDubs newcomer") && Listed("unassigned").Contains(Marked<Pawn>("ModsDubs newcomer"))),
            ("the button", Once(() => Marked<Building_Bed>("ModsDubs bed").CompAssignableToPawn.TryAssignPawn(Marked<Pawn>("ModsDubs newcomer")))),
            ("the owner in the open window", () => Listed("assigned").Contains(Marked<Pawn>("ModsDubs newcomer")) && !Listed("unassigned").Contains(Marked<Pawn>("ModsDubs newcomer")))), 20);

        const string plans = "DubsMintMenus.MainTabWindow_MintResearch+MysterBox"; ResearchProjectDef project = null!;
        List<ResearchProjectDef> Planned() => ModGet<List<ResearchProjectDef>>(ModType("DubsMintMenus.HarmonyPatches+Patch_FinishProject"), "TargetProjectQueue");
        yield return new($"{plans}::PushToQueue + {plans}::RemoveFromQueue", () =>
        {
            project = DefDatabase<ResearchProjectDef>.AllDefsListForReading.First(p => !p.IsFinished && p.knowledgeCategory == null && !Find.ResearchManager.IsCurrentProject(p) && !Planned().Contains(p));
            ModDo(ModType(plans), "PushToQueue", project); if (Planned().Contains(project)) throw new Exception("it did not wait for the host");
        }, ModsDubsSteps(20,
            ("the project in the row", () => Planned().Contains(project)),
            ("the other button", Once(() => ModDo(ModType(plans), "RemoveFromQueue", project))),
            ("the row without it", () => !Planned().Contains(project))), 20);

        // Dragged from the row to the first place, with the calls of the mod's own page. Nobody can begin with it, so it has to stay in the row, in front of what was being worked on.
        const string page = "DubsMintMenus.MainTabWindow_MintResearch"; ResearchProjectDef before = null!, later = null!; float dropped = 0;
        yield return new($"{plans}::PushToQueue + {plans}::InsertQueue + {plans}::NullOff + {plans}::RemoveFromQueue + DubsMintMenus.MainTabWindow_MintResearch::NextResearchProject", () =>
        {
            before = Find.ResearchManager.GetProject();
            later = DefDatabase<ResearchProjectDef>.AllDefsListForReading.First(p => !p.IsFinished && !p.CanStartNow && p.knowledgeCategory == null && !Planned().Contains(p) && !((IEnumerable)ModDo(ModType(page), "Steps", p)!).Cast<ResearchProjectDef>().Any(s => s.CanStartNow));
            ModDo(ModType(plans), "PushToQueue", later);
        }, ModsDubsSteps(20,
            ("the project in the row", () => Planned().Contains(later)),
            ("the drop", Once(() => { ModDo(ModType(plans), "InsertQueue", 0, before); ModDo(ModType(plans), "NullOff"); ModDo(ModType(plans), "RemoveFromQueue", later); ModDo(ModType(page), "NextResearchProject", later); dropped = Time.realtimeSinceStartup; })),
            // Somebody who looks for work at that moment begins with what can be done.
            ("both kept", () => Time.realtimeSinceStartup > dropped + 1.5f && (Planned().Contains(later) || ModGet(ModType("DubsMintMenus.HarmonyPatches+Patch_FinishProject"), "TargetProject") == later) && (Planned().Contains(before) || Find.ResearchManager.GetProject() == before))), 20);

        Def wanted = null!; float cheap = 0;
        yield return new("refused: Rimatomics.Building_RimatomicsResearchBench::BuyProject", () => { wanted = ModsDubsForSale(); cheap = Time.realtimeSinceStartup; Meanwhile("ModsDubs sale"); }, ModsDubsSteps(10,
            // What the host does for the test it does in its next frame.
            ("the price", () => Time.realtimeSinceStartup > cheap + 1),
            ("two clicks", Once(() => { for (int i = 0; i < 2; i++) ModDo(ModType("Rimatomics.Building_RimatomicsResearchBench"), "BuyProject", map.uniqueID, wanted); })),
            ("the project is bought", () => ModsDubsBought(wanted))), 10);

        // ---- last, because the derrick may stand beside its field afterwards
        int seed = 0;
        yield return new("host: other fields of oil", () => { seed = ModGet<int>(ModsDubsOil(), "ShallowReservoirSeed"); Meanwhile("ModsDubs seeds"); }, ModsDubsSteps(20,
            ("the other seed", () => ModGet<int>(ModsDubsOil(), "ShallowReservoirSeed") != seed),
            ("the ground of the other seed", () =>
            {
                var ground = ModGet<float[]>(ModGet(ModsDubsOil(), "OilGrid")!, "SeedGrid");
                return ModsDubsFields(ModsDubsOil()) is { Count: > 0 } fields && fields.All(f => ground[map.cellIndices.CellToIndex(ModGet<IntVec3>(f, "RootCell"))] > 0.01f);
            }),
            ("fields that lie where they begin", () => ModsDubsFields(ModsDubsOil()).All(f => ModsDubsArea(f).Contains(ModGet<IntVec3>(f, "RootCell"))))), 20);
    }
}
