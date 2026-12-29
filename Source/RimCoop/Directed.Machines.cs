using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimCoop;

/// <summary>Gene machines, pods, caskets, mechs, turrets, outfit stands, plant growers, pens and fuel.</summary>
internal static partial class Directed
{
    // ---- host

    static int machinesNames;

    /// <summary>A cell next to a building where somebody can stand.</summary>
    static IntVec3 MachinesBeside(Thing thing) => thing.OccupiedRect().ExpandedBy(1).EdgeCells.First(c => c.InBounds(map) && c.Standable(map) && c.GetFirstPawn(map) == null);

    /// <summary>A colonist of its own with a name that no other name contains, who does not walk off to work. Beside a building, or somewhere near the middle.</summary>
    static Pawn MachinesPawn(string mark, Thing? beside = null, XenotypeDef? kind = null, float? age = null, bool spawn = true) => MachinesNamed(Colonist(kind: kind ?? XenotypeDefOf.Baseliner, age: age), mark, beside, spawn);
    static Pawn MachinesNamed(Pawn pawn, string mark, Thing? beside = null, bool spawn = true)
    {
        pawn.Name = new NameTriple("Coop", $"Qx{++machinesNames:00}", "Machine"); Mark(pawn, mark);
        if (ModsConfig.IdeologyActive && pawn.ideo != null && Faction.OfPlayer.ideos?.PrimaryIdeo is { } ideo && pawn.Ideo != ideo) pawn.ideo.SetIdeo(ideo);
        if (!spawn) return pawn;
        if (beside != null) GenSpawn.Spawn(pawn, MachinesBeside(beside), map); else Put(pawn);
        pawn.workSettings?.DisableAll();
        return pawn;
    }

    /// <summary>Somebody who can control mechs.</summary>
    static Pawn MachinesMechanitor(string mark, Thing? beside = null)
    {
        var pawn = MachinesPawn(mark, beside); pawn.health.AddHediff(HediffDefOf.MechlinkImplant, pawn.health.hediffSet.GetBrain()); return pawn;
    }
    static Pawn MachinesMech(string kind, Pawn chief, string mark)
    {
        var mech = Mark(PawnGenerator.GeneratePawn(PawnKindDef.Named(kind), Faction.OfPlayer), mark);
        Put(mech, chief.Position, 4); chief.relations.AddDirectRelation(PawnRelationDefOf.Overseer, mech);
        return mech;
    }

    /// <summary>Whoever carries the genes of a sanguophage has to sleep under a roof: the sun wakes them.</summary>
    static Pawn MachinesSleeper(string mark)
    {
        var pawn = MachinesPawn(mark, kind: XenotypeDefOf.Sanguophage, spawn: false);
        if (!CellFinder.TryFindRandomCellNear(map.Center, map, 45, c => c.Standable(map) && !c.Fogged(map) && c.GetFirstPawn(map) == null && !GenRadial.RadialCellsAround(c, 5f, true).Any(n => !n.InBounds(map) || n.GetEdifice(map) != null), out var bed)) throw new Exception("no room to sleep");
        foreach (var cell in GenRadial.RadialCellsAround(bed, 1.5f, true)) map.roofGrid.SetRoof(cell, RoofDefOf.RoofConstructed);
        GenSpawn.Spawn(pawn, bed, map);
        if (!SanguophageUtility.TryStartDeathrest(pawn, DeathrestStartReason.PlayerForced)) throw new Exception("does not deathrest");
        return pawn;
    }

    static Genepack MachinesPack(string mark, string gene)
    {
        var pack = Mark((Genepack)ThingMaker.MakeThing(ThingDefOf.Genepack), mark); pack.Initialize(new List<GeneDef> { DefDatabase<GeneDef>.GetNamed(gene) }); return pack;
    }
    static CompGenepackContainer MachinesFill(Thing bank, params Genepack[] packs)
    {
        var container = bank.TryGetComp<CompGenepackContainer>(); container.autoLoad = false;
        foreach (var pack in packs) if (!container.innerContainer.TryAdd(pack)) throw new Exception("the bank does not take " + pack);
        return container;
    }
    /// <summary>A gene assembler with its own bank on the same piece of floor.</summary>
    static Building_GeneAssembler MachinesAssembler(string mark, Genepack pack)
    {
        var assembler = (Building_GeneAssembler)Build("GeneAssembler", mark);
        var bank = ThingMaker.MakeThing(ThingDef.Named("GeneBank")); bank.SetFactionDirect(Faction.OfPlayer); GenSpawn.Spawn(bank, assembler.Position + new IntVec3(0, 0, -2), map, Rot4.North);
        bank.TryGetComp<CompPowerTrader>().PowerOn = true; MachinesFill(bank, pack);
        if (!assembler.GetGenepacks(includePowered: true, includeUnpowered: false).Contains(pack)) throw new Exception("the assembler does not see its bank");
        return assembler;
    }

    static CompBiosculpterPod MachinesPod(string mark)
    {
        var pod = Build("BiosculpterPod", mark).TryGetComp<CompBiosculpterPod>(); pod.liquifiedNutrition = 5f; return pod;
    }

    static Building_OutfitStand MachinesStand(string mark, params string[] clothes)
    {
        var stand = (Building_OutfitStand)Build("Building_OutfitStand", mark);
        foreach (string one in clothes) if (!stand.AddApparel(Mark((Apparel)ThingMaker.MakeThing(ThingDef.Named(one), ThingDefOf.Cloth), mark + " " + one))) throw new Exception("the stand does not take " + one);
        return stand;
    }

    static void MachinesLearn(params string[] things)
    {
        foreach (string name in things) foreach (var project in ThingDef.Named(name).researchPrerequisites ?? new()) if (!project.IsFinished) Find.ResearchManager.FinishProject(project, doCompletionDialog: false, doCompletionLetter: false);
    }

    /// <summary>The cell where a seed may be planted that is nearest to the middle of the map; with or without a building close to it.</summary>
    static IntVec3 MachinesPlot(CompPlantable seed, bool besideBuilding) => GenRadial.RadialCellsAround(map.Center, 55f, true).FirstOrDefault(c => c.InBounds(map) && seed.CanPlantAt(c, map).Accepted && (!besideBuilding || seed.ConnectionStrengthReducedByNearbyBuilding(c, out _)), IntVec3.Invalid);
    static void MachinesSeed(string def, string mark, bool besideBuilding)
    {
        var seed = Mark(Put(ThingMaker.MakeThing(ThingDef.Named(def))), mark).TryGetComp<CompPlantable>();
        if (MachinesPlot(seed, besideBuilding).IsValid) return;
        // Bare rock, sand or ice everywhere: then a little garden between the buildings, whose floors reach two cells far.
        foreach (var cell in GenRadial.RadialCellsAround(map.Center, 30f, true).Where(c => c.InBounds(map) && c.GetEdifice(map) == null && !c.GetTerrain(map).IsFloor).Take(200))
        {
            foreach (var plant in cell.GetThingList(map).OfType<Plant>().ToList()) plant.Destroy();
            map.terrainGrid.SetTerrain(cell, TerrainDefOf.Soil); map.fogGrid.Unfog(cell); map.roofGrid.SetRoof(cell, null);
        }
        if (!MachinesPlot(seed, besideBuilding).IsValid) throw new Exception("no place to plant " + def);
    }

    static void MachinesPrepare()
    {
        // What a random ideoligion may forbid, and what it has to want.
        Setup("ideoligion", () =>
        {
            if (!ModsConfig.IdeologyActive || Faction.OfPlayer.ideos?.PrimaryIdeo is not { } ideo) return;
            foreach (var precept in ideo.PreceptsListForReading.Where(p => p.def.comps.Any(c => c is PreceptComp_UnwillingToDo no && (no.eventDef == HistoryEventDefOf.BecomeNonPreferredXenotype || no.eventDef == HistoryEventDefOf.PropagateBloodfeederGene))).ToList()) ideo.RemovePrecept(precept);
            if (!ideo.HasPrecept(PreceptDefOf.AgeReversal_Demanded)) ideo.AddPrecept(PreceptMaker.MakePrecept(PreceptDefOf.AgeReversal_Demanded), init: true);
        });
        Setup("research", () => MachinesLearn("GeneAssembler", "GeneBank", "GeneExtractor", "GrowthVat", "BiosculpterPod", "BandNode", "WastepackAtomizer", "DeathrestCasket", "Turret_Mortar"));

        Setup("assembler", () => MachinesAssembler("assembler", MachinesPack("pack one", "Hands_Pig")));
        Setup("busy assembler", () =>
        {
            var pack = MachinesPack("pack two", "NakedSpeed"); var assembler = MachinesAssembler("busy assembler", pack);
            assembler.Start(new List<Genepack> { pack }, 0, "Machines busy", XenotypeIconDefOf.Basic);
        });
        Setup("template", () => Find.CustomXenogermDatabase.Add(new CustomXenogerm("Machines old", XenotypeIconDefOf.Basic, new List<Genepack> { MachinesPack("pack of the template", "WebbedPhalanges") })));
        Setup("full bank", () => MachinesFill(Build("GeneBank", "full bank"), MachinesPack("banked pack", "Tail_Smooth")));
        Setup("waiting bank", () => { MachinesFill(Build("GeneBank", "waiting bank")); Put(MachinesPack("loose pack", "ElongatedFingers")); });
        Setup("extractor", () => MachinesPawn("extracted", Build("GeneExtractor", "extractor"), DefDatabase<XenotypeDef>.GetNamed("Hussar")).health.AddHediff(HediffDefOf.XenogermReplicating));
        Setup("busy extractor", () =>
        {
            var extractor = (Building_GeneExtractor)Build("GeneExtractor", "busy extractor"); var inside = MachinesPawn("in the extractor", kind: DefDatabase<XenotypeDef>.GetNamed("Hussar"), spawn: false); extractor.SelectedPawn = inside; extractor.TryAcceptPawn(inside);
            if (!extractor.Working) throw new Exception("the extractor does not work");
        });
        Setup("vat", () =>
        {
            var vat = (Building_GrowthVat)Build("GrowthVat", "vat"); var child = MachinesNamed(Colonist(DevelopmentalStage.Child, XenotypeDefOf.Baseliner, 9), "in the vat", spawn: false);
            vat.SelectedPawn = child; vat.TryAcceptPawn(child); if (!vat.Working) throw new Exception("the vat does not work");
        });
        Setup("xenogerm", () =>
        {
            var germ = Mark((Xenogerm)ThingMaker.MakeThing(ThingDefOf.Xenogerm), "xenogerm"); germ.Initialize(new List<Genepack> { MachinesPack("pack of the germ", "Hands_Pig") }, "Machines germ", XenotypeIconDefOf.Basic);
            Put(germ); MachinesPawn("germ patient");
        });
        Setup("embryo", () =>
        {
            Pawn mother; int tries = 0;
            // At forty it is not certain to succeed, so the game asks first.
            do mother = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer, forceGenerateNewPawn: true, fixedBiologicalAge: 40, fixedGender: Gender.Female, forcedXenotype: XenotypeDefOf.Baseliner)); while (mother.Sterile() && ++tries < 10);
            MachinesNamed(mother, "mother"); if (PregnancyUtility.PregnancyChanceImplantEmbryo(mother) is <= 0 or >= 1) throw new Exception("the chance is " + PregnancyUtility.PregnancyChanceImplantEmbryo(mother));
            var father = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer, forceGenerateNewPawn: true, fixedGender: Gender.Male, forcedXenotype: XenotypeDefOf.Baseliner)); MachinesNamed(father, "father");
            var embryo = Mark((HumanEmbryo)ThingMaker.MakeThing(ThingDefOf.HumanEmbryo), "embryo"); var sources = embryo.TryGetComp<CompHasPawnSources>(); sources.AddSource(father); sources.AddSource(mother);
            embryo.TryPopulateGenes(); Put(embryo);
        });
        Setup("reimplanting", () =>
        {
            // Not a sanguophage: those have a gene that others may refuse.
            var giver = MachinesPawn("giver", kind: DefDatabase<XenotypeDef>.GetNamed("Hussar")); giver.genes.AddGene(GeneDefOf.XenogermReimplanter, xenogene: true);
            if (giver.health.hediffSet.GetFirstHediffOfDef(HediffDefOf.XenogermReplicating) is { } growing) giver.health.RemoveHediff(growing);
            giver.health.AddHediff(HediffDefOf.Anesthetic); if (!GeneUtility.CanAbsorbXenogerm(giver)) throw new Exception("nobody can take the genes of the giver");
            var absorber = MachinesNamed(Colonist(kind: XenotypeDefOf.Baseliner), "absorber", spawn: false); Put(absorber, giver.Position, 3); absorber.workSettings?.DisableAll();
            if (!CompAbilityEffect_ReimplantXenogerm.PawnIdeoCanAcceptReimplant(giver, absorber)) throw new Exception("the ideoligion forbids it");
        });

        Setup("pod", () => MachinesPawn("sculpted", MachinesPod("pod").parent));
        Setup("busy pod", () => { if (!MachinesPod("busy pod").TryAcceptPawn(MachinesPawn("in the pod", spawn: false), "medic")) throw new Exception("the pod does not take anybody"); });
        Setup("tuned pod", () => { var pod = MachinesPod("tuned pod"); pod.SetBiotuned(MachinesPawn("tuned", pod.parent, age: 45)); });
        Setup("casket", () => { if (!((Building_CryptosleepCasket)Build("Ship_CryptosleepCasket", "casket")).TryAcceptThing(MachinesPawn("in the casket", spawn: false))) throw new Exception("the casket does not take anybody"); });
        // Whoever lies on the ground would be carried to a bed by a doctor.
        Setup("no doctors", () => { foreach (var one in map.mapPawns.FreeColonistsSpawned) if (!one.WorkTypeIsDisabled(WorkTypeDefOf.Doctor)) one.workSettings.SetPriority(WorkTypeDefOf.Doctor, 0); });
        Setup("deathrest", () => { MachinesSleeper("auto sleeper"); MachinesSleeper("woken sleeper"); });
        Setup("hemogen", () => MachinesPawn("bloodfeeder", kind: XenotypeDefOf.Sanguophage));

        Setup("disconnected mech", () => MachinesMech("Mech_Lifter", MachinesMechanitor("first mechanitor"), "lifter"));
        Setup("war queen", () =>
        {
            var chief = MachinesMechanitor("second mechanitor"); var queen = MachinesMech("Mech_Warqueen", chief, "queen");
            if (!queen.IsColonyMechPlayerControlled) throw new Exception("the queen is not controlled"); if (!queen.TryGetComp<CompMechCarrier>().CanSpawn) throw new Exception("the queen cannot release anything");
        });
        Setup("band node", () => { MachinesMechanitor("third mechanitor", Build("BandNode", "band node")); });

        Setup("mortars", () =>
        {
            Build("Turret_Mortar", "aimed mortar");
            ((Building_TurretGun)Build("Turret_Mortar", "loaded mortar")).gun.TryGetComp<CompChangeableProjectile>().LoadShell(ThingDef.Named("Shell_HighExplosive"), 1);
        });
        Setup("stand to swap", () => MachinesPawn("swapper", MachinesStand("stand to swap", "Apparel_BasicShirt")));
        Setup("stand to order", () => MachinesPawn("ordered swapper", MachinesStand("stand to order", "Apparel_BasicShirt")));
        Setup("stand to empty", () => MachinesStand("stand to empty", "Apparel_BasicShirt", "Apparel_Pants"));
        Setup("stand to disarm", () => { if (!MachinesStand("stand to disarm").TryAddHeldWeapon(Mark(ThingMaker.MakeThing(ThingDef.Named("Gun_Revolver")), "displayed revolver"))) throw new Exception("the stand does not hold a weapon"); });
        Setup("armed stand", () =>
        {
            var stand = MachinesStand("armed stand"); if (!stand.TryAddHeldWeapon(Mark(ThingMaker.MakeThing(ThingDef.Named("Gun_Revolver")), "revolver"))) throw new Exception("the stand does not hold a weapon");
            var pawn = MachinesPawn("armed", stand); pawn.equipment.DestroyAllEquipment();
        });

        Setup("pot", () => Build("PlantPot", "pot"));
        Setup("pens", () => { Build("PenMarker", "pen to add"); Build("PenMarker", "pen to remove"); Build("PenMarker", "pen to rename"); });
        Setup("fires", () => { Build("Campfire", "fire one"); Build("Campfire", "fire two"); });
        Setup("lamp", () => Build("StandingLamp", "lamp"));
        Setup("terminal", () => Build("AncientTerminal_Worshipful", "terminal"));
        Setup("atomizer", () =>
        {
            var waste = Mark(ThingMaker.MakeThing(ThingDefOf.Wastepack), "waste"); waste.stackCount = 4;
            if (!Build("WastepackAtomizer", "atomizer").TryGetComp<CompAtomizer>().innerContainer.TryAdd(waste)) throw new Exception("the atomizer does not take anything");
        });

        Setup("meditation spots", () => { Build("MeditationSpot", "spot"); Build("MeditationSpot", "taken spot").TryGetComp<CompAssignableToPawn>().TryAssignPawn(MachinesPawn("owner of the spot")); MachinesPawn("meditator"); });
        Setup("graves", () => { ((Building_Grave)Build("Grave", "grave")).GetStoreSettings().filter.SetDisallowAll(); Build("Grave", "taken grave").TryGetComp<CompAssignableToPawn>().TryAssignPawn(MachinesPawn("owner of the grave")); MachinesPawn("mourner"); });
        Setup("deathrest caskets", () => { Build("DeathrestCasket", "deathrest casket"); Build("DeathrestCasket", "taken deathrest casket").TryGetComp<CompAssignableToPawn>().TryAssignPawn(MachinesPawn("owner of the casket", kind: XenotypeDefOf.Sanguophage)); MachinesPawn("rester", kind: XenotypeDefOf.Sanguophage); });
        Setup("thrones", () =>
        {
            Pawn Knight(string mark) { var pawn = MachinesPawn(mark); pawn.royalty.SetTitle(Faction.OfEmpire, RoyalTitleDefOf.Knight, grantRewards: false, sendLetter: false); return pawn; }
            Build("Throne", "throne"); Build("Throne", "taken throne").TryGetComp<CompAssignableToPawn>().TryAssignPawn(Knight("owner of the throne")); Knight("knight");
        });

        Setup("polux seed", () => MachinesSeed("PoluxSeed", "polux seed", besideBuilding: false));
        Setup("gauranlen seed", () => MachinesSeed("GauranlenSeed", "gauranlen seed", besideBuilding: true));
    }

    // ---- guest

    /// <summary>
    /// What the changed code of the game does in the middle of its big drawing methods: remembers the value, then sets it.
    /// See Orders.NoteStores; the assignment is sent in the same frame.
    /// </summary>
    static void MachinesField(object owner, Type type, string field, object value)
    {
        var info = AccessTools.Field(type, field); var index = (Dictionary<FieldInfo, int>)AccessTools.Field(typeof(Orders), "storeIndex").GetValue(null)!;
        Orders.Note(owner, index[info]); info.SetValue(owner, value);
    }

    /// <summary>For what the guest shows at once by itself: still there after the host has sent its own state again.</summary>
    static Func<bool> MachinesStays(Func<bool> there, double seconds = 2)
    {
        long from = 0;
        return () =>
        {
            if (!there()) { from = 0; return false; }
            if (from == 0) from = Stopwatch.GetTimestamp();
            return Stopwatch.GetElapsedTime(from).TotalSeconds >= seconds;
        };
    }

    static T MachinesComp<T>(string mark) where T : ThingComp => Marked<ThingWithComps>(mark).GetComp<T>() ?? throw new Exception(mark + " has no " + typeof(T).Name);

    /// <summary>The window with the owners of a building, and the button in the row of one of them.</summary>
    static void MachinesOwner(string building, string pawn, bool assign)
    {
        Click(Marked<Building>(building), "CompAssignableToPawn.<CompGetGizmosExtra>"); var dialog = Open<Dialog_AssignBuildingOwner>(); var who = Marked<Pawn>(pawn); var assignable = dialog.assignable;
        if (assign)
        {
            if (assignable.AssignedPawnsForReading.Contains(who) || !assignable.AssigningCandidates.Contains(who) || !assignable.CanAssignTo(who).Accepted) throw new Exception($"{who} is not offered for {building}");
            assignable.TryAssignPawn(who); if (assignable.MaxAssignedPawnsCount == 1) dialog.Close();
        }
        else
        {
            if (!assignable.AssignedPawnsForReading.Contains(who)) throw new Exception($"{who} is not an owner of {building}");
            assignable.TryUnassignPawn(who);
        }
    }

    static ITab_PenFood MachinesPenTab(string marker) { var pen = Marked<Building>(marker); Select(pen); return pen.GetInspectTabs().OfType<ITab_PenFood>().First(); }

    /// <summary>The window in which a xenogerm is put together, with one pack chosen and a name.</summary>
    static Dialog_CreateXenogerm MachinesRecombine(string name)
    {
        Click(Marked<Building_GeneAssembler>("assembler"), "Recombine".Translate()); var dialog = Open<Dialog_CreateXenogerm>(); var pack = Marked<Genepack>("pack one");
        if (!dialog.libraryGenepacks.Contains(pack)) throw new Exception("the pack is not offered");
        dialog.selectedGenepacks.Add(pack); dialog.OnGenesChanged(); dialog.xenotypeName = name; return dialog;
    }

    /// <summary>The click on the map while a target is being chosen.</summary>
    static void MachinesTarget(LocalTargetInfo target)
    {
        if (Find.Targeter.action is not { } action) throw new Exception("no target is being chosen");
        if (Find.Targeter.targetValidator is { } valid && !valid(target)) throw new Exception("not a target: " + target);
        action(target); Find.Targeter.StopTargeting();
    }

    static void MachinesPlant(string seed, bool besideBuilding)
    {
        var plantable = MachinesComp<CompPlantable>(seed); var cell = MachinesPlot(plantable, besideBuilding); if (!cell.IsValid) throw new Exception("no place to plant");
        machinesPlot = cell; Click(plantable.parent, "CompPlantable.BeginTargeting"); MachinesTarget(cell);
        if (besideBuilding) Confirm();
    }
    /// <summary>The button in a row of the outfit stand's tab (ITab_ContentsOutfitStand.DoRow).</summary>
    static void MachinesDrop(string mark, string what)
    {
        var stand = Marked<Building_OutfitStand>(mark); var thing = Marked<Thing>(what); Select(stand);
        if (!stand.OccupiedRect().AdjacentCells.Where(x => x.Walkable(stand.Map)).TryRandomElement(out var result)) result = stand.Position;
        stand.TryDrop(thing, result, ThingPlaceMode.Near, 1, out var dropped); if (dropped.TryGetComp(out CompForbiddable comp)) comp.Forbidden = true;
    }

    static IntVec3 machinesPlot = IntVec3.Invalid;

    static LocalTargetInfo machinesAim;

    static IEnumerable<Case> MachinesCases()
    {
        // ---- first those whose state changes by itself after a while

        yield return new("RimWorld.Gene_Deathrest::<GetGizmos>b__58_2", () => Click(Marked<Pawn>("auto sleeper"), "Gene_Deathrest.<GetGizmos>b__58_2"),
            () => Marked<Pawn>("auto sleeper").genes.GetFirstGeneOfType<Gene_Deathrest>().autoWake);
        yield return new("RimWorld.Gene_Deathrest::Wake", () => { Click(Marked<Pawn>("woken sleeper"), "Gene_Deathrest.<GetGizmos>b__58_0"); Confirm(); },
            () => !Marked<Pawn>("woken sleeper").Deathresting);
        yield return new("RimWorld.Building_GeneAssembler::Reset", () => Click(Marked<Building>("busy assembler"), "CancelXenogerm".Translate()),
            () => !Marked<Building_GeneAssembler>("busy assembler").Working);
        yield return new("RimWorld.CompBiosculpterPod::<CompGetGizmosExtra>b__91_1", () => Click(Marked<Building>("busy pod"), "CompBiosculpterPod.<CompGetGizmosExtra>b__91_1"),
            () => MachinesComp<CompBiosculpterPod>("busy pod").Occupant == null && Marked<Pawn>("in the pod").Spawned);
        yield return new("RimWorld.GeneUtility::GiveReimplantJob", () =>
        {
            Click(Marked<Pawn>("giver"), "ForceXenogermImplantation".Translate()); Choose(Marked<Pawn>("absorber").LabelShort);
            if (Find.WindowStack.WindowOfType<Dialog_MessageBox>() != null) Confirm();
        }, () => Marked<Pawn>("absorber").CurJobDef == JobDefOf.AbsorbXenogerm || Marked<Pawn>("absorber").genes.HasActiveGene(GeneDefOf.XenogermReimplanter), 10);

        // ---- gene machines

        yield return new("RimWorld.CustomXenogermDatabase::Add", () =>
        {
            var dialog = MachinesRecombine("Machines new"); var report = CustomXenogermUtility.SaveXenogermTemplate(dialog.xenotypeName, dialog.iconDef, dialog.selectedGenepacks); dialog.Close();
            if (!report.Reason.NullOrEmpty()) throw new Exception(report.Reason);
        }, () => Find.CustomXenogermDatabase.CustomXenogermsForReading.Any(x => x.name == "Machines new" && x.genesets.Count == 1));
        yield return new("RimCoop.Commands::DeleteXenogermTemplate", () =>
        {
            var old = Find.CustomXenogermDatabase.CustomXenogermsForReading.First(x => x.name == "Machines old"); Find.WindowStack.Add(new Dialog_XenogermList_Load(_ => { }));
            Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation("ConfirmDelete".Translate(old.name), () => Find.CustomXenogermDatabase.Remove(old), destructive: true)); Confirm(); Open<Dialog_XenogermList_Load>().Close();
        }, () => !Find.CustomXenogermDatabase.CustomXenogermsForReading.Any(x => x.name == "Machines old"));
        yield return new("RimWorld.Building_GeneAssembler::Start", () =>
        {
            var dialog = MachinesRecombine("Machines one"); if (!dialog.CanAccept()) { dialog.Close(); throw new Exception("the window does not accept it"); }
            dialog.Accept();
        }, () => Marked<Building_GeneAssembler>("assembler") is { Working: true, xenotypeName: "Machines one" });
        yield return new("RimWorld.CompGenepackContainer::<CompGetGizmosExtra>b__27_0", () => Click(Marked<Building>("full bank"), "CompGenepackContainer.<CompGetGizmosExtra>b__27_0"),
            () => !MachinesComp<CompGenepackContainer>("full bank").innerContainer.Any && Marked<Genepack>("banked pack").Spawned);
        // The row of the bank's tab only knows it from the mouse; this is what the mod sends for it (Commands.cs, GenepackRow).
        yield return new("RimCoop.Commands::SetGenepackLoad", () => { var bank = Marked<Building>("waiting bank"); Select(bank); Orders.Give("SetGenepackLoad", bank, Marked<Genepack>("loose pack"), true); },
            () => MachinesComp<CompGenepackContainer>("waiting bank") is var bank && (bank.leftToLoad.Contains(Marked<Genepack>("loose pack")) || bank.innerContainer.Contains(Marked<Genepack>("loose pack"))));
        yield return new("RimWorld.Building_GeneExtractor+<>c__DisplayClass36_0::<SelectPawn>b__0", () => { Click(Marked<Building>("extractor"), "InsertPerson".Translate()); Choose(Marked<Pawn>("extracted").LabelShortCap); Confirm(); },
            () => Marked<Building_GeneExtractor>("extractor").SelectedPawn == Marked<Pawn>("extracted"));
        yield return new("RimWorld.Building_GeneExtractor::<GetGizmos>b__38_0", () => Click(Marked<Building>("busy extractor"), "Building_GeneExtractor.<GetGizmos>b__38_0"),
            () => !Marked<Building_GeneExtractor>("busy extractor").Working && Marked<Pawn>("in the extractor").Spawned);
        yield return new("RimWorld.Building_GrowthVat::<GetGizmos>b__86_1", () => Click(Marked<Building>("vat"), "CommandCancelGrowth".Translate()),
            () => !Marked<Building_GrowthVat>("vat").Working && Marked<Pawn>("in the vat").Spawned);
        // Sets Xenogerm.targetPawn and Bill.xenogerm as well: the host does both while it carries out the order.
        yield return new("RimWorld.Xenogerm+<>c__DisplayClass11_0::<SetTargetPawn>b__1", () => { Click(Marked<Xenogerm>("xenogerm"), "ImplantXenogerm".Translate()); Choose(Marked<Pawn>("germ patient").LabelShortCap); Confirm(); },
            () => Marked<Xenogerm>("xenogerm").targetPawn == Marked<Pawn>("germ patient") && Marked<Pawn>("germ patient").BillStack.Bills.Any(b => b.xenogerm == Marked<Xenogerm>("xenogerm")), 8);
        yield return new("RimWorld.HumanEmbryo+<>c__DisplayClass17_0::<CanImplantFloatOption>b__1", () => { Click(Marked<HumanEmbryo>("embryo"), "ImplantLabel".Translate()); Choose(Marked<Pawn>("mother").LabelShort); Confirm(); },
            () => Marked<HumanEmbryo>("embryo").implantTarget == Marked<Pawn>("mother") && Marked<Pawn>("mother").BillStack.Bills.Any(b => b.recipe == RecipeDefOf.ImplantEmbryo), 8);

        // ---- pods and caskets

        yield return new("RimWorld.CompBiosculpterPod+<>c__DisplayClass114_0::<PrepareCycleJob>b__0", () =>
        {
            var pod = MachinesComp<CompBiosculpterPod>("pod"); Click(pod.parent, "BiosculpterPodCycleCommand".Translate(pod.AvailableCycles.First(c => c.Props.key == "pleasure").Props.label)); Choose(Marked<Pawn>("sculpted").Label);
        }, () => MachinesComp<CompBiosculpterPod>("pod") is var pod && (pod.Occupant == Marked<Pawn>("sculpted") || pod.queuedPawn == Marked<Pawn>("sculpted") && Marked<Pawn>("sculpted").CurJobDef == JobDefOf.EnterBiosculpterPod), 10);
        yield return new("RimWorld.CompBiosculpterPod::<CompGetGizmosExtra>b__91_5", () => Click(Marked<Building>("tuned pod"), "CompBiosculpterPod.<CompGetGizmosExtra>b__91_5"),
            () => MachinesComp<CompBiosculpterPod>("tuned pod").autoAgeReversal);
        yield return new("RimWorld.Building_CryptosleepCasket::EjectContents", () => Click(Marked<Building>("casket"), "CommandPodEject".Translate()),
            () => !Marked<Building_Casket>("casket").HasAnyContents && Marked<Pawn>("in the casket").Spawned);
        yield return new("RimWorld.CompAtomizer::EjectContents", () => Click(Marked<Building>("atomizer"), "CommandEjectContents".Translate()),
            () => MachinesComp<CompAtomizer>("atomizer").Empty);

        // ---- who a building belongs to: the window calls the version of the building's own kind

        yield return new("RimWorld.CompAssignableToPawn_MeditationSpot::TryAssignPawn", () => MachinesOwner("spot", "meditator", true), () => Marked<Pawn>("meditator").ownership.AssignedMeditationSpot == Marked<Building>("spot"));
        yield return new("RimWorld.CompAssignableToPawn_MeditationSpot::TryUnassignPawn", () => MachinesOwner("taken spot", "owner of the spot", false), () => Marked<Pawn>("owner of the spot").ownership.AssignedMeditationSpot == null && !MachinesComp<CompAssignableToPawn>("taken spot").AssignedPawns.Any());
        yield return new("RimWorld.CompAssignableToPawn_Grave::TryAssignPawn", () => MachinesOwner("grave", "mourner", true), () => Marked<Pawn>("mourner").ownership.AssignedGrave == Marked<Building>("grave"));
        yield return new("RimWorld.CompAssignableToPawn_Grave::TryUnassignPawn", () => MachinesOwner("taken grave", "owner of the grave", false), () => Marked<Pawn>("owner of the grave").ownership.AssignedGrave == null && !MachinesComp<CompAssignableToPawn>("taken grave").AssignedPawns.Any());
        yield return new("RimWorld.CompAssignableToPawn_DeathrestCasket::TryAssignPawn", () => MachinesOwner("deathrest casket", "rester", true), () => Marked<Pawn>("rester").ownership.AssignedDeathrestCasket == Marked<Building>("deathrest casket"));
        yield return new("RimWorld.CompAssignableToPawn_DeathrestCasket::TryUnassignPawn", () => MachinesOwner("taken deathrest casket", "owner of the casket", false), () => Marked<Pawn>("owner of the casket").ownership.AssignedDeathrestCasket == null && !MachinesComp<CompAssignableToPawn>("taken deathrest casket").AssignedPawns.Any());
        yield return new("RimWorld.CompAssignableToPawn_Throne::TryAssignPawn", () => MachinesOwner("throne", "knight", true), () => Marked<Pawn>("knight").ownership.AssignedThrone == Marked<Building>("throne"));
        yield return new("RimWorld.CompAssignableToPawn_Throne::TryUnassignPawn", () => MachinesOwner("taken throne", "owner of the throne", false), () => Marked<Pawn>("owner of the throne").ownership.AssignedThrone == null && !MachinesComp<CompAssignableToPawn>("taken throne").AssignedPawns.Any());

        // ---- mechs

        yield return new("MechanitorUtility::ForceDisconnectMechFromOverseer", () => { var mech = Marked<Pawn>("lifter"); RightClick(Marked<Pawn>("first mechanitor"), mech, "DisconnectMech".Translate(mech.LabelShort)); },
            () => Marked<Pawn>("lifter").GetOverseer() == null);
        yield return new("RimWorld.CompBandNode::TuneTo", () => { Click(Marked<Building>("band node"), "BandNodeTuneTo".Translate()); Choose(Marked<Pawn>("third mechanitor").Name.ToStringFull); },
            () => MachinesComp<CompBandNode>("band node") is var node && (node.tuningTo == Marked<Pawn>("third mechanitor") || node.tunedTo == Marked<Pawn>("third mechanitor")));
        yield return new("RimWorld.CompMechCarrier::<CompGetGizmosExtra>b__25_1", () => Click(Marked<Pawn>("queen"), "CompMechCarrier.<CompGetGizmosExtra>b__25_1"),
            () => MachinesComp<CompMechCarrier>("queen") is var carrier && carrier.spawnedPawns.Count > 0 && carrier.cooldownTicksRemaining > 0);
        bool fireAtWill = false;
        yield return new("RimWorld.CompTurretGun::<CompGetGizmosExtra>b__37_1", () => { fireAtWill = MachinesComp<CompTurretGun>("queen").fireAtWill; Click(Marked<Pawn>("queen"), "CompTurretGun.<CompGetGizmosExtra>b__37_1"); },
            () => MachinesComp<CompTurretGun>("queen").fireAtWill != fireAtWill);
        // The line in the bar of the gizmo, let go at 300.
        yield return new("CompMechCarrier.maxToFill", () => { Select(Marked<Pawn>("queen")); MachinesField(MachinesComp<CompMechCarrier>("queen"), typeof(CompMechCarrier), "maxToFill", 300); },
            MachinesStays(() => MachinesComp<CompMechCarrier>("queen").maxToFill == 300, 4.5), 9);
        yield return new("MechanitorControlGroup.mechRechargeThresholds", () =>
        {
            var group = Marked<Pawn>("second mechanitor").mechanitor.controlGroups[0]; Find.WindowStack.Add(new Dialog_RechargeSettings(group)); var dialog = Open<Dialog_RechargeSettings>(); dialog.range = new FloatRange(0.2f, 0.8f);
            MachinesField(group, typeof(MechanitorControlGroup), "mechRechargeThresholds", dialog.range); dialog.Close();
        }, MachinesStays(() => Marked<Pawn>("second mechanitor").mechanitor.controlGroups[0].mechRechargeThresholds == new FloatRange(0.2f, 0.8f), 4.5), 9);
        yield return new("RimWorld.Gene_Hemogen::SetTargetValuePct", () => { var pawn = Marked<Pawn>("bloodfeeder"); Select(pawn); Gizmos(pawn).OfType<GeneGizmo_ResourceHemogen>().First().Target = 0.3f; },
            MachinesStays(() => Marked<Pawn>("bloodfeeder").genes.GetFirstGeneOfType<Gene_Hemogen>() is var gene && Mathf.Abs(gene.targetValue - 0.3f * gene.Max) < 0.005f, 4.5), 9);

        // ---- turrets

        yield return new("RimWorld.Building_TurretGun::OrderAttack", () =>
        {
            var mortar = Marked<Building_TurretGun>("aimed mortar"); Click(mortar, "CommandSetForceAttackTarget".Translate()); if (Find.Targeter.targetingSource == null) throw new Exception("no target is being chosen");
            machinesAim = mortar.Position + new IntVec3(mortar.Position.x > map.Center.x ? -50 : 50, 0, 0);
            foreach (var turret in Find.Selector.SelectedObjects.OfType<Building_Turret>().ToList()) turret.OrderAttack(machinesAim);
            Find.Targeter.StopTargeting();
        }, MachinesStays(() => Marked<Building_TurretGun>("aimed mortar").ForcedTarget == machinesAim, 3), 8);
        yield return new("RimWorld.Building_TurretGun::<GetGizmos>b__71_0", () => Click(Marked<Building>("loaded mortar"), "Building_TurretGun.<GetGizmos>b__71_0"),
            () => !Marked<Building_TurretGun>("loaded mortar").gun.TryGetComp<CompChangeableProjectile>().Loaded);

        // ---- the rest of the buildings

        ThingDef? flower = null;
        yield return new("RimWorld.Building_PlantGrower::SetPlantDefToGrow", () =>
        {
            var pot = Marked<Building_PlantGrower>("pot"); flower = ThingDef.Named(pot.GetPlantDefToGrow().defName == "Plant_Rose" ? "Plant_Daylily" : "Plant_Rose"); Click(pot, nameof(Command_SetPlantToGrow)); Choose(flower.LabelCap);
        }, () => Marked<Building_PlantGrower>("pot").GetPlantDefToGrow() == flower);
        yield return new("RimWorld.CompAnimalPenMarker::AddForceDisplayedAnimal", () => MachinesPenTab("pen to add").AddExampleAnimal(null, ThingDef.Named("Muffalo")),
            MachinesStays(() => MachinesComp<CompAnimalPenMarker>("pen to add").ForceDisplayedAnimalDefs.Contains(ThingDef.Named("Muffalo"))));
        ThingDef? species = null;
        yield return new("RimWorld.CompAnimalPenMarker::RemoveForceDisplayedAnimal", () => { species = MachinesComp<CompAnimalPenMarker>("pen to remove").ForceDisplayedAnimalDefs.First(); MachinesPenTab("pen to remove").RemoveAnimal(null, new PenFoodCalculator.PenAnimalInfo(species)); },
            MachinesStays(() => !MachinesComp<CompAnimalPenMarker>("pen to remove").ForceDisplayedAnimalDefs.Contains(species!)));
        yield return new("RimWorld.CompAnimalPenMarker::set_RenamableLabel", () =>
        {
            var pen = MachinesComp<CompAnimalPenMarker>("pen to rename"); Select(pen.parent); Find.WindowStack.Add(new Dialog_RenameAnimalPen(map, pen)); var dialog = Open<Dialog_RenameAnimalPen>(); dialog.curName = "Machines pen";
            if (!dialog.NameIsValid(dialog.curName).Accepted) throw new Exception("the name is not accepted");
            dialog.renaming.RenamableLabel = dialog.curName; dialog.OnRenamed(dialog.curName); Find.WindowStack.TryRemove(dialog);
        }, () => MachinesComp<CompAnimalPenMarker>("pen to rename").label == "Machines pen");
        bool refuel = false;
        yield return new("RimWorld.CompRefuelable::<CompGetGizmosExtra>b__51_1", () =>
        {
            // The switch is only there when several are selected, and then it is pressed for each of them.
            var fires = new[] { Marked<Building>("fire one"), Marked<Building>("fire two") }; refuel = fires[0].GetComp<CompRefuelable>().allowAutoRefuel; Select(fires.Cast<object>().ToArray());
            foreach (var gizmo in fires.Select(f => Gizmos(f).First(g => ActionOf(g)?.Method is { Name: "<CompGetGizmosExtra>b__51_1" } m && m.DeclaringType == typeof(CompRefuelable))).ToList()) gizmo.ProcessInput(new Event { type = EventType.Used });
        }, () => MachinesComp<CompRefuelable>("fire one").allowAutoRefuel != refuel && MachinesComp<CompRefuelable>("fire two").allowAutoRefuel != refuel);
        bool lit = false;
        yield return new("RimWorld.CompFlickable::<CompGetGizmosExtra>b__20_1", () => { lit = MachinesComp<CompFlickable>("lamp").wantSwitchOn; Click(Marked<Building>("lamp"), "CompFlickable.<CompGetGizmosExtra>b__20_1"); },
            () => MachinesComp<CompFlickable>("lamp").wantSwitchOn != lit);
        bool autohack = false;
        yield return new("RimWorld.CompHackable::<CompGetGizmosExtra>b__51_1", () => { autohack = MachinesComp<CompHackable>("terminal").autohack; Click(Marked<Building>("terminal"), "CompHackable.<CompGetGizmosExtra>b__51_1"); },
            () => MachinesComp<CompHackable>("terminal").autohack != autohack);

        // ---- seeds

        yield return new("RimCoop.Commands::AddPlantCell", () => MachinesPlant("polux seed", besideBuilding: false), () => MachinesComp<CompPlantable>("polux seed").PlantCells.Contains(machinesPlot));
        yield return new("RimCoop.Commands::AddPlantCell", () => MachinesPlant("gauranlen seed", besideBuilding: true), () => MachinesComp<CompPlantable>("gauranlen seed").PlantCells.Contains(machinesPlot));

        // ---- outfit stands; the one with the weapon at the very end, see the remarks about Building_OutfitStand

        yield return new("RimWorld.Building_OutfitStand::TryDrop", () => MachinesDrop("stand to empty", "stand to empty Apparel_BasicShirt"), () => Marked<Apparel>("stand to empty Apparel_BasicShirt") is { Spawned: true } shirt && shirt.IsForbidden(Faction.OfPlayer));
        yield return new("RimWorld.Building_OutfitStand+<>c__DisplayClass90_0::<GetFloatMenuOptions>b__0", () => RightClick(Marked<Pawn>("swapper"), Marked<Building>("stand to swap"), "SwapOutfit".Translate()),
            () => Marked<Pawn>("swapper").CurJobDef == JobDefOf.UseOutfitStand || !Marked<Building_OutfitStand>("stand to swap").innerContainer.Contains(Marked<Apparel>("stand to swap Apparel_BasicShirt")));
        yield return new("RimWorld.Building_OutfitStand::<GetGizmos>b__97_1", () => { Click(Marked<Building>("stand to order"), "Building_OutfitStand.<GetGizmos>b__97_0"); MachinesTarget(Marked<Pawn>("ordered swapper")); },
            () => Marked<Pawn>("ordered swapper").CurJobDef == JobDefOf.UseOutfitStand || !Marked<Building_OutfitStand>("stand to order").innerContainer.Contains(Marked<Apparel>("stand to order Apparel_BasicShirt")));
        yield return new("RimWorld.Building_OutfitStand+<>c__DisplayClass93_0::<GetFloatMenuOptionToEquipWeapon>g__Equip|2", () => RightClick(Marked<Pawn>("armed"), Marked<Building>("armed stand"), "Equip".Translate(Marked<Thing>("revolver").LabelShort)),
            () => Marked<Pawn>("armed").CurJobDef == JobDefOf.Equip || Marked<Pawn>("armed").equipment.Primary == Marked<Thing>("revolver"));
        // The same drop with the weapon: the stand of the guest has to notice that its hand is empty.
        yield return new("RimWorld.Building_OutfitStand::TryDrop", () => MachinesDrop("stand to disarm", "displayed revolver"),
            () => Marked<Thing>("displayed revolver") is { Spawned: true } gun && gun.IsForbidden(Faction.OfPlayer) && !Marked<Building_OutfitStand>("stand to disarm").holdingWeaponCached);
    }
}
