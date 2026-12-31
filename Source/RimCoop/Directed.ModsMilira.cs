using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop;

/// <summary>Milira, its library, MilianModification and PLAMilira.</summary>
internal static partial class Directed
{
    const string ModsMiliraHair = "Milira.CompMilianHairSwitch", ModsMiliraFighter = "AncotLibrary.CompMechAutoFight", ModsMiliraSuit = "AncotLibrary.CompIntegrationWeaponSystem",
        ModsMiliraWalls = "PLAMilira.MapComponent_LightWallShield", ModsMiliraBar = "AncotLibrary.Window_BossHealthBar", ModsMiliraSwitch = "AncotLibrary.CompAdditionalGraphicSwitch",
        ModsMiliraLoop = "Milira.CompClassAmplificationLoop", ModsMiliraTalk = "MilianModification.MermeisterDialogUtility", ModsMiliraFaction = "PLAMilira.PLAMilira_Faction_Handler",
        ModsMiliraOne = "Milira/Apparel/ConceptWeaponry/Cyclops/Cyclops", ModsMiliraTwo = "Milira/Apparel/ConceptWeaponry/Cyclops/CyclopsBG";
    /// <summary>Both sides know what the guest is going to choose. The host begins with the first style.</summary>
    const int ModsMiliraStyle = 3;
    static readonly Color ModsMiliraRed = new(0.9f, 0.2f, 0.3f);

    // ---- both sides

    static IEnumerable<IntVec3> ModsMiliraAround(IntVec3 center, params float[] distances)
    {
        foreach (float distance in distances)
            for (int angle = 0; angle < 360; angle += 30)
            {
                var cell = center + (Vector3.forward.RotatedBy((float)angle) * distance).ToIntVec3();
                if (cell.InBounds(map) && !cell.CloseToEdge(map, 14) && !cell.Fogged(map)) yield return cell;
            }
    }

    /// <summary>The colour of the hair is only used when this is switched on in the options of the mod.</summary>
    static void ModsMiliraOptions()
    {
        var options = ModType("Milira.MiliraRaceSettings");
        ModSet(options, "MiliraRace_ModSetting_MilianHairColor", true); ModSet(options, "MiliraRace_ModSetting_MilianHairColor_PlayerColorOverride", true);
    }

    /// <summary>No mod that is installed uses these two components, so a column gets them. It never ticks and is only drawn as a part of the map.</summary>
    static void ModsMiliraSpare()
    {
        var column = ThingDefOf.Column; if (column.comps.Exists(c => c.GetType().FullName == "AncotLibrary.CompProperties_AdditionalGraphicSwitch")) return;
        var pictures = (CompProperties)Activator.CreateInstance(ModType("AncotLibrary.CompProperties_AdditionalGraphicSwitch"))!; var choices = (IList)ModGet(pictures, "additionalGraph")!;
        foreach (var (label, path) in new[] { ("milira first", ModsMiliraOne), ("milira second", ModsMiliraTwo) })
        {
            object choice = Activator.CreateInstance(ModType("AncotLibrary.GraphLabelWithTextPath"))!; ModSet(choice, "label", label); ModSet(choice, "textPath", path); choices.Add(choice);
        }
        var loop = (CompProperties)Activator.CreateInstance(ModType("Milira.CompProperties_ClassAmplificationLoop"))!; ModSet(loop, "amplificationTickDuration", int.MaxValue);
        column.comps.Add(pictures); column.comps.Add(loop);
    }

    /// <summary>The pictures that are drawn now are those of the hair that has been chosen.</summary>
    static bool ModsMiliraHairShown(Pawn milian)
    {
        var hair = ModComp(milian, ModsMiliraHair); var colour = ModGet<Color>(hair, "colorOverride"); var nodes = SeenNodes(milian).ToList();
        bool Right(string kind, string path)
        {
            var all = nodes.Where(n => n.GetType().Name == kind).SelectMany(n => n.Graphics).Where(g => g != null).ToList();
            return all.Count > 0 && all.All(g => g.path == path && (colour == default || g.Color.IndistinguishableFrom(colour)));
        }
        return Right("PawnRenderNode_MilianHair", ModGet<string>(hair, "frontHairPath")) && Right("PawnRenderNode_MilianHairBG", ModGet<string>(hair, "behindHairPath"));
    }
    static bool ModsMiliraStyled(Pawn milian)
    {
        var hair = ModComp(milian, ModsMiliraHair);
        return ModGet<string>(hair, "frontHairPath") == ModGet<List<string>>(hair, "frontHairPaths")[ModsMiliraStyle] && ModGet<string>(hair, "behindHairPath") == ModGet<List<string>>(hair, "behindHairPaths")[ModsMiliraStyle];
    }

    static object ModsMiliraNet(IntVec3 cell) => ModDo(ModMapComp(ModsMiliraWalls, map), "NetworkForCell", map.cellIndices.CellToIndex(cell)) ?? throw new Exception("this wall is in no network");
    static float ModsMiliraStat(string thing, string stat) => ThingDef.Named(thing).statBases.First(s => s.stat.defName == stat).value;
    static object ModsMiliraChurch => ModGet(ModType(ModsMiliraFaction), "Instance") ?? throw new Exception("PLAMilira has no faction data");

    // ---- host

    /// <summary>The guest sees by the mark that something is right on the host.</summary>
    static void ModsMiliraProve(Thing marker, string name) { Mark(marker, name); ModsMiliraSend(marker); }
    static void ModsMiliraSend(Thing thing) => ThingSync.Hurry(new object[] { thing }, settling: false);

    static void ModsMiliraPrepare()
    {
        Setup("milira options", ModsMiliraOptions);
        Setup("milira marker", () => Build("PlantPot", "milira marker"));
        Setup("milira auto fight", () => Find.ResearchManager.FinishProject(DefDatabase<ResearchProjectDef>.GetNamed("Milira_MilianTech_AutoFight"), doCompletionDialog: false, doCompletionLetter: false));
        Setup("milira milian", () => ModDo(ModComp(MachinesMech("Milian_Mechanoid_PawnI", MachinesMechanitor("milira chief one"), "milira milian"), ModsMiliraHair), "ChangeGraphic", 0));
        Setup("milira bishop", () =>
        {
            var bishop = MachinesMech("Milian_Mechanoid_BishopII", MachinesMechanitor("milira chief two"), "milira bishop");
            // The shield unit needs what it is made of.
            object load = ModComp(bishop, "AncotLibrary.CompThingCarrier_Custom"); var steel = ThingMaker.MakeThing(ModGet<ThingDef>(ModGet(load, "Props")!, "fixedIngredient")); steel.stackCount = Math.Min(steel.def.stackLimit, 300);
            var inside = ModGet<ThingOwner>(load, "innerContainer"); for (int left = 400; left > 0; left -= steel.stackCount) { var part = ThingMaker.MakeThing(steel.def); part.stackCount = steel.stackCount; if (!inside.TryAdd(part)) break; }
        });
        Setup("milira gunner", () =>
        {
            var gunner = MachinesNamed(PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDef.Named("Milira_Colonist"), Faction.OfPlayer, forceGenerateNewPawn: true, mustBeCapableOfViolence: true)), "milira gunner");
            var suit = (Apparel)ThingMaker.MakeThing(ThingDef.Named("Milira_ConceptWeaponry_Cyclops")); gunner.apparel.Wear(suit, dropReplacedApparel: false);
            if (suit.Wearer != gunner) throw new Exception("the suit cannot be worn");
        });
        // The gun ends what it is doing when it leaves the hand, and for that asks whose it is.
        Setup("milira shooter", () =>
        {
            var shooter = Mark(Put(Colonist()), "milira shooter"); shooter.equipment.DestroyAllEquipment(); shooter.drafter.Drafted = true;
            shooter.equipment.AddEquipment(Mark((ThingWithComps)ThingMaker.MakeThing(ThingDef.Named("Milira_LaserMG")), "milira gun"));
        });
        Setup("milira plane", () =>
        {
            var plane = Build("Milira_HarrierFighter", "milira plane"); var room = plane.TryGetComp<CompTransporter>(); var shuttle = plane.TryGetComp<CompShuttle>();
            TransporterUtility.InitiateLoading(new[] { room });
            for (int i = 0; i < 6 && !shuttle.HasPilot; i++) room.innerContainer.TryAddOrTransfer(MachinesPawn("milira pilot " + i, spawn: false));
            if (!shuttle.HasPilot) throw new Exception("nobody can fly it");
        });
        Setup("milira apron", () =>
        {
            var shell = ThingMaker.MakeThing(ThingDef.Named("Shell_Firefoam"));
            if (!((ThingOwner)ModGet(Build("PLAMiliraApron_Harrier", "milira apron"), "Shells")!).TryAdd(shell)) throw new Exception("the shell does not fit in");
        });
        Setup("milira walls", () =>
        {
            var first = Build("PLAMilira_LightWall", "milira wall"); var second = ThingMaker.MakeThing(first.def, first.Stuff); second.SetFactionDirect(Faction.OfPlayer);
            GenSpawn.Spawn(second, first.Position + IntVec3.East, map);
        });
        Setup("milira techs", () => { ModDo(ModsMiliraChurch, "AdjustReinforcements", 3, false); ModDo(ModsMiliraChurch, "AdjustThreatPoints", 200, false); });
        // In a casket the boss is on the map without doing anything.
        Setup("milira boss", () =>
        {
            var enemy = Find.FactionManager.AllFactionsListForReading.First(f => !f.IsPlayer && !f.Hidden && f.def.humanlikeFaction && f.HostileTo(Faction.OfPlayer));
            var boss = Mark(PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, enemy, forceGenerateNewPawn: true)), "milira boss");
            if (!((Building_CryptosleepCasket)Build("CryptosleepCasket", "milira casket")).TryAcceptThing(boss, allowSpecialEffects: false)) throw new Exception("the boss does not fit in");
        });

        HostDoes("milira gun is dropped", gun => { var shooter = Marked<Pawn>("milira shooter"); if (!shooter.equipment.TryDropEquipment((ThingWithComps)gun!, out _, shooter.Position)) throw new Exception("the gun stays in the hand"); });
        HostDoes("milira hair is drawn", marker =>
        {
            if (!ModsMiliraHairShown(Marked<Pawn>("milira milian"))) throw new Exception("the host's pictures of the hair are old after another style");
            ModsMiliraProve(marker!, "milira hair drawn on the host");
        });
        HostDoes("milira hair is right", marker =>
        {
            var milian = Marked<Pawn>("milira milian"); var colour = ModGet<Color>(ModComp(milian, ModsMiliraHair), "colorOverride");
            if (!ModsMiliraStyled(milian) || !colour.IndistinguishableFrom(ModsMiliraRed)) throw new Exception("the host has another hair than the guest has chosen, " + colour);
            if (!ModsMiliraHairShown(milian)) throw new Exception("the host still draws the hair in the old colour");
            ModsMiliraProve(marker!, "milira hair right on the host");
        });
        HostDoes("milira wall is hit", wall =>
        {
            var at = wall!.Position; ModDo(ModMapComp(ModsMiliraWalls, map), "NotifyWallEmp", ModComp(wall, "PLAMilira.CompLightWallShieldNode"), at, 60000);
            var net = ModsMiliraNet(at); ModSet(net, "shield", 10f); ModSet(net, "rechargeDelayUntilTick", Find.TickManager.TicksGame + 60000);
        });
        HostDoes("milira tech", _ => ModDo(ModType("PLAMilira.PLAMilira_GameComponent"), "UnlockTech", "breakerA", true));
        HostDoes("milira recipe", _ =>
        {
            var known = ModGameComp("MilianModification.MiliraGameComponent_MilianComponentRecipe");
            var part = ((IEnumerable)ModGet(known, "milianComponentAll")!).Cast<ThingDef>().First(d => d.recipeMaker?.factionPrerequisiteTags is { Count: > 0 } tags && !(Faction.OfPlayer.def.recipePrerequisiteTags ?? new List<string>()).Contains(tags[0]));
            foreach (var needed in part.recipeMaker.researchPrerequisites ?? new List<ResearchProjectDef>()) if (!needed.IsFinished) Find.ResearchManager.FinishProject(needed, doCompletionDialog: false, doCompletionLetter: false);
            ModDo(known, "Notify_PlayerAcquireRecipeOf", part);
            var talk = ModType(ModsMiliraTalk); ModSet(talk, "dialogAvailable", !ModGet<bool>(talk, "dialogAvailable"));
        });
        HostDoes("milira boss comes", _ => ModDo(ModGameComp("AncotLibrary.GameComponent_BossTracker"), "Notify_BossGenerated", Marked<Pawn>("milira boss"), null, null, null, null));
        HostDoes("milira boss goes", _ => ModDo(ModGameComp("AncotLibrary.GameComponent_BossTracker"), "Notify_BossFightEnd", Marked<Pawn>("milira boss")));
        HostDoes("milira peace", _ =>
        {
            var story = ModGameComp("Milira.MiliraGameComponent_OverallControl"); ModSet(story, "turnToFriend_Pre", true); ModDo(story, "CheckMiliraPermanentEnemyStatus");
        });
        HostDoes("milira shield unit is away", bishop =>
        {
            ((Pawn)bishop!).abilities.AllAbilitiesForReading.First(a => a.def.defName == "Milian_BroadShieldAssist").StartCooldown(60000); ModsMiliraSend(bishop);
        });
        HostDoes("milira column", _ => { ModsMiliraSpare(); Build("Column", "milira column"); });
        // The value has no picture of its own, which is fine for a component that nothing draws here.
        HostDoes("milira loop", column => { ModSet(ModComp(column!, ModsMiliraLoop), "numDraw", 7); ModsMiliraSend(column!); });
    }

    // ---- guest

    /// <summary>Tells moving by itself from being moved by messages: what the host has sent stays the same, and the thing goes on nevertheless.</summary>
    sealed class ModsMiliraTrace
    {
        Vector2 at; string? sent; internal int Smooth;
        internal void See(Vector2 now, string host) { if (host == sent && (now - at).sqrMagnitude > 0.0001f) Smooth++; sent = host; at = now; }
    }

    static long modsMiliraAt;
    static void ModsMiliraNow() => modsMiliraAt = Stopwatch.GetTimestamp();
    /// <summary>So long after the click. By then the host has said what is true, and not only the guest's own click is seen.</summary>
    static bool ModsMiliraLater(double seconds) => Stopwatch.GetElapsedTime(modsMiliraAt).TotalSeconds > seconds;

    static IntVec3 modsMiliraCell; static PawnRenderNode? modsMiliraRoot; static int modsMiliraNumber; static bool modsMiliraFlag; static List<string> modsMiliraTags = new();

    static Pawn ModsMiliraMilian => Marked<Pawn>("milira milian");
    static Pawn ModsMiliraGunner => Marked<Pawn>("milira gunner");
    static ThingWithComps ModsMiliraWorn => ModsMiliraGunner.apparel.WornApparel.First(a => a.def.defName == "Milira_ConceptWeaponry_Cyclops");
    static List<ThingComp> ModsMiliraGuns(ThingWithComps of, string kind) => of.AllComps.Where(c => c.GetType().Name == kind).ToList();
    static LocalTargetInfo ModsMiliraForced(object gun) => ModGet<LocalTargetInfo>(gun, "forcedTarget");
    static string ModsMiliraFlight => ModGet(Marked<Thing>("milira plane"), "FlightState")!.ToString()!;
    static int ModsMiliraFighting(Pawn milian) => ModGet<List<Pawn>>(ModType("AncotLibrary.Alert_MechAutoFight"), "Targets").Count(p => p == milian);
    static bool ModsMiliraGlow(IntVec3 cell) => (bool)ModDo(ModMapComp(ModsMiliraWalls, map), "ShouldRenderGlow", cell)!;
    /// <summary>Why it does not float: what keeps its ability from being used.</summary>
    static bool ModsMiliraFloats()
    {
        if (ModsMiliraAssist) return true; var bishop = Marked<Pawn>("milira bishop"); var assist = bishop.abilities.AllAbilitiesForReading.Where(a => a.def.defName == "Milian_BroadShieldAssist").ToList();
        throw new Exception($"it does not float, drafted {bishop.Drafted}: " + (assist.Count == 0 ? "it has not got the ability" : string.Join("; ", assist.Select(a => a.GizmoDisabled(out string why) ? why : "nothing keeps it from that, " + a.CanCast.Reason))));
    }
    static bool ModsMiliraAssist => ModGet<bool>(ModComp(Marked<Pawn>("milira bishop"), "Milira.CompAdditionalGraphic_Ablity"), "drawGraphic");

    /// <summary>The button of one of several guns that look the same, and then a click on the map.</summary>
    static void ModsMiliraAim(Thing who, string kind, object gun, IntVec3 at)
    {
        Select(who);
        var button = Gizmos(who).FirstOrDefault(g => g.GetType().Name == kind && ((IList)ModGet(g, "comps")!).Contains(gun)) ?? throw new Exception($"{who} has no button for its second gun");
        ModDo(button, "ProcessTargetingInput"); Find.Targeter.action(at); Find.Targeter.StopTargeting();
    }

    /// <summary>First where the bombs begin and then the direction. Not every path can be flown, so it tries until the mod accepts one.</summary>
    static void ModsMiliraStrike(Thing apron)
    {
        foreach (var start in ModsMiliraAround(apron.Position, 40f, 34f, 50f))
            foreach (float turn in new[] { 0f, 45f, -45f })
            {
                var aim = start + ((start - apron.Position).ToVector3().normalized.RotatedBy(turn) * 10f).ToIntVec3(); if (!aim.InBounds(map)) continue;
                Click(apron, "BeginStrikeTargeting"); if (!Find.Targeter.targetParams.validator(new TargetInfo(start, map))) { Find.Targeter.StopTargeting(); continue; }
                Find.Targeter.action(start);
                bool good = Find.Targeter.targetValidator(aim); if (good) Find.Targeter.action(aim);
                Find.Targeter.StopTargeting(); if (good) return;
            }
        throw new Exception("there is no place on this map that the plane could fly to");
    }

    static IEnumerable<Case> ModsMiliraCases()
    {
        // The guest has to know the components before the first column with them arrives.
        Setup("milira options of the guest", ModsMiliraOptions); Setup("milira column of the guest", ModsMiliraSpare);

        // ---- hair

        yield return new(ModsMiliraHair + "::ChangeGraphic", () =>
        {
            var milian = ModsMiliraMilian; if (ModsMiliraStyled(milian)) throw new Exception("it has this hair already");
            SeenNodes(milian).Count(); Click(milian, "CompMilianHairSwitch"); ModsMiliraNow();
            var shown = ModGet<Pawn>(ModWindow("Milira.Dialog_MilianHairStyleConfig"), "milian"); var hair = ModComp(shown, ModsMiliraHair);
            ModDo(hair, "ChangeGraphic", ModsMiliraStyle); ModSet(hair, "num", ModsMiliraStyle); PortraitsCache.SetDirty(shown);
        }, () => ModsMiliraLater(2) && ModsMiliraStyled(ModsMiliraMilian) && ModsMiliraHairShown(ModsMiliraMilian), 12f);

        // The host makes its pictures before the colour changes, or it could not have old ones afterwards.
        yield return new(ModsMiliraHair + "::<CompGetGizmosExtra>b__18_1", () => Meanwhile("milira hair is drawn", Marked<Thing>("milira marker")), Then(() => Exists("milira hair drawn on the host"), Once(() =>
        {
            var milian = ModsMiliraMilian; SeenNodes(milian).Count(); Click(milian, "CompMilianHairSwitch"); ModsMiliraNow();
            ModGet<Action<Color>>(ModWindow("Milira.Dialog_MilianHairStyleConfig"), "action")(ModsMiliraRed); milian.Drawer.renderer.renderTree.SetDirty(); PortraitsCache.SetDirty(milian);
        }), () => ModsMiliraLater(2) && ModGet<Color>(ModComp(ModsMiliraMilian, ModsMiliraHair), "colorOverride").IndistinguishableFrom(ModsMiliraRed) && ModsMiliraHairShown(ModsMiliraMilian)), 15f);

        yield return new("host: it draws the hair as the guest has chosen it", () => Meanwhile("milira hair is right", Marked<Thing>("milira marker")), () => Exists("milira hair right on the host"), 8f);

        // ---- auto fight: every loading adds the pawn to the list of the alert once more

        yield return new(ModsMiliraFighter + "::<GetGizmos>b__19_0", () =>
        {
            var milian = ModsMiliraMilian; if (ModsMiliraFighting(milian) != 0) throw new Exception("it fights by itself already"); Click(milian, "CompMechAutoFight"); ModsMiliraNow();
        }, Then(() => ModsMiliraLater(3) && ModsMiliraHint() && ModGet<bool>(ModComp(ModsMiliraMilian, ModsMiliraFighter), "AutoFight") && ModsMiliraFighting(ModsMiliraMilian) == 1, Once(() => { Click(ModsMiliraMilian, "CompMechAutoFight"); ModsMiliraNow(); }),
            () => ModsMiliraLater(1) && !ModsMiliraHint() && !ModGet<bool>(ModComp(ModsMiliraMilian, ModsMiliraFighter), "AutoFight") && ModsMiliraFighting(ModsMiliraMilian) == 0), 18f);
        static bool ModsMiliraHint() => ModsMiliraMilian.health.hediffSet.HasHediff(ModGet<HediffDef>(ModGet(ModComp(ModsMiliraMilian, ModsMiliraFighter), "Props")!, "hediffDef"));

        // ---- a suit with two guns

        // Whether the suit is drawn is asked only when the picture is made anew, and that is what the button does where the game runs.
        yield return new(ModsMiliraSuit + "::<CompGetWornGizmosExtra>b__8_1", () =>
        {
            var gunner = ModsMiliraGunner; if (ModGet<bool>(ModComp(ModsMiliraWorn, ModsMiliraSuit), "activate")) throw new Exception("the suit is on already");
            SeenNodes(gunner).Count(); modsMiliraRoot = gunner.Drawer.renderer.renderTree.rootNode; Click(gunner, "CompIntegrationWeaponSystem");
        }, () => ModGet<bool>(ModComp(ModsMiliraWorn, ModsMiliraSuit), "activate") && !ReferenceEquals(ModsMiliraGunner.Drawer.renderer.renderTree.rootNode, modsMiliraRoot), 8f);

        // The target is too near to be shot at, so the gun only turns. It points up, and one that nobody turns points to the side.
        yield return new("intent.Draft + AncotLibrary.Gizmo_TurretGun::<ProcessTargetingInput>b__11_0", () => { ModsMiliraGunner.drafter.Drafted = true; ModsMiliraNow(); },
            Then(() => ModsMiliraLater(1.5) && ModsMiliraGunner.Drafted && ModGet<bool>(ModComp(ModsMiliraWorn, ModsMiliraSuit), "activate"), Once(() =>
            {
                var gunner = ModsMiliraGunner; modsMiliraCell = gunner.Position + new IntVec3(0, 0, 3); ModsMiliraNow();
                ModsMiliraAim(gunner, "Gizmo_TurretGun", ModsMiliraGuns(ModsMiliraWorn, "CompTurretGun_Custom")[1], modsMiliraCell);
            }), () =>
            {
                var guns = ModsMiliraGuns(ModsMiliraWorn, "CompTurretGun_Custom"); var forced = ModsMiliraForced(guns[1]);
                float wanted = (modsMiliraCell.ToVector3Shifted() - ModsMiliraGunner.DrawPos).AngleFlat() + ModGet<float>(ModGet(guns[1], "Props")!, "angleOffset");
                return ModsMiliraLater(2) && forced.IsValid && forced.Cell == modsMiliraCell && !ModsMiliraForced(guns[0]).IsValid && Mathf.Abs(Mathf.DeltaAngle(ModGet<float>(guns[1], "curRotation"), wanted)) < 5f;
            }), 14f);

        // Only the host's ticks let go of the target.
        yield return new("intent.Draft", () =>
        {
            if (!ModsMiliraForced(ModsMiliraGuns(ModsMiliraWorn, "CompTurretGun_Custom")[1]).IsValid) throw new Exception("the gun has no target that could be forgotten"); ModsMiliraGunner.drafter.Drafted = false;
        }, () => !ModsMiliraGunner.Drafted && !ModsMiliraForced(ModsMiliraGuns(ModsMiliraWorn, "CompTurretGun_Custom")[1]).IsValid, 10f);

        // ---- a gun that falls to the ground

        yield return new("host: a gun of a mod is dropped", () => { if (Marked<Pawn>("milira shooter").equipment.Primary != Marked<Thing>("milira gun")) throw new Exception("nobody has the gun"); Meanwhile("milira gun is dropped", Marked<Thing>("milira gun")); },
            () => Marked<Thing>("milira gun") is { Spawned: true } gun && gun.Map.thingGrid.ThingsListAt(gun.Position).Contains(gun) && Marked<Pawn>("milira shooter").equipment.Primary == null, 10f);

        // ---- an aircraft

        yield return new("AncotLibrary.Building_Aerocraft::<GetGizmos>b__55_2", () => Click(Marked<Thing>("milira plane"), "Building_Aerocraft.<GetGizmos>"), () => ModsMiliraFlight == "Flying", 10f);

        // The corner is out of range, so nothing is shot at.
        yield return new("AncotLibrary.Gizmo_TurretGunBuilding::<ProcessTargetingInput>b__12_0", () =>
        {
            var plane = Marked<ThingWithComps>("milira plane"); int x = map.Size.x - 4, z = map.Size.z - 4;
            modsMiliraCell = new[] { new IntVec3(3, 0, 3), new IntVec3(x, 0, 3), new IntVec3(3, 0, z), new IntVec3(x, 0, z) }.OrderByDescending(c => c.DistanceToSquared(plane.Position)).First();
            ModsMiliraAim(plane, "Gizmo_TurretGunBuilding", ModsMiliraGuns(plane, "CompTurretGun_Building")[1], modsMiliraCell); ModsMiliraNow();
        }, () =>
        {
            var guns = ModsMiliraGuns(Marked<ThingWithComps>("milira plane"), "CompTurretGun_Building"); var forced = ModsMiliraForced(guns[1]);
            return ModsMiliraLater(2) && forced.IsValid && forced.Cell == modsMiliraCell && !ModsMiliraForced(guns[0]).IsValid;
        }, 10f);

        var flight = new ModsMiliraTrace();
        yield return new("AncotLibrary.Building_Aerocraft::<GetGizmos>b__55_1", () =>
        {
            var plane = Marked<Thing>("milira plane"); Select(plane); modsMiliraCell = ModsMiliraAround(plane.Position, 80f, 65f, 50f, 40f).First();
            ((Action<IntVec3>)ModGet(Gizmos(plane).First(g => g.GetType().Name == "Command_Land"), "action_RightClickMap")!)(modsMiliraCell); ModsMiliraNow();
        }, () =>
        {
            var plane = Marked<Thing>("milira plane"); var at = ModGet<Vector2>(plane, "realPosition"); var aim = modsMiliraCell.ToVector3Shifted(); flight.See(at, plane.Position.ToString());
            // Time runs so fast here that it often flies over a whole cell in one frame.
            if (flight.Smooth >= 1 && plane.Position == modsMiliraCell && Mathf.Abs(at.x - aim.x) < 1f && Mathf.Abs(at.y - aim.z) < 1f) return true;
            return !ModsMiliraLater(14.4) ? false : throw new Exception($"it is {ModGet(plane, "FlightState")} at {at} in {plane.Position}, wants to {ModGet(plane, "targetPosition")}, was sent to {modsMiliraCell}, looks {ModGet(plane, "cachedCurDirection")}, turns {ModGet(plane, "deltaDirection")} by {ModGet(plane, "AngularVelocityPerTick")}, speed {ModGet(plane, "FlightSpeed")}, {flight.Smooth} smooth steps");
        }, 15f);

        yield return new("Designator_Land", () =>
        {
            var plane = Marked<Thing>("milira plane"); Click(plane, "Command_Land"); var landing = Find.DesignatorManager.SelectedDesignator ?? throw new Exception("there is nothing to choose a place with");
            modsMiliraCell = ModsMiliraAround(plane.Position, 40f, 30f, 50f, 22f).First(c => landing.CanDesignateCell(c).Accepted); landing.DesignateSingleCell(modsMiliraCell);
        }, () =>
        {
            var plane = Marked<ThingWithComps>("milira plane"); var at = ModGet<Vector2>(plane, "realPosition"); var aim = modsMiliraCell.ToVector3Shifted();
            // The gun's target is gone as well, and only the host's ticks have done that.
            return ModsMiliraFlight == "Grounded" && plane.Position == modsMiliraCell && Mathf.Abs(at.x - aim.x) < 1f && Mathf.Abs(at.y - aim.z) < 1f && !ModsMiliraForced(ModsMiliraGuns(plane, "CompTurretGun_Building")[1]).IsValid;
        }, 18f);

        // ---- the plane of an apron

        var strike = new ModsMiliraTrace(); bool away = false;
        yield return new("PLAMilira.Building_PLAMilira_Apron::StartStrike", () => ModsMiliraStrike(Marked<Thing>("milira apron")), () =>
        {
            var apron = Marked<Thing>("milira apron"); var planes = map.listerThings.ThingsOfDef(ThingDef.Named("PLAMiliraApronPlane_Harrier")); if (planes.Count != 1) return false;
            var at = planes[0].DrawPos - apron.TrueCenter(); float far = new Vector2(at.x, at.z).magnitude; string phase = ModGet(apron, "Phase")!.ToString()!;
            strike.See(new Vector2(at.x, at.z), ModGet<Vector2>(apron, "PlanePosition").ToString("F3")); if (far > 12f) away = true;
            return away && strike.Smooth >= 5 && phase == "Parked" && ModGet<int>(apron, "ShellCount") == 0 && ReferenceEquals(ModGet(planes[0], "owner"), apron) && far < 0.6f;
        }, 30f);

        // ---- light walls

        yield return new("host: the shield of the walls breaks down", () =>
        {
            var wall = Marked<Thing>("milira wall"); var net = ModsMiliraNet(wall.Position);
            if (!ModsMiliraGlow(wall.Position) || ModGet<float>(net, "shield") < 100f) throw new Exception("the shield is not up"); Meanwhile("milira wall is hit", wall);
        }, () =>
        {
            var at = Marked<Thing>("milira wall").Position; var net = ModsMiliraNet(at);
            return !ModsMiliraGlow(at) && !ModsMiliraGlow(at + IntVec3.East) && ModGet<float>(net, "shield") < 40f && Mathf.Abs(ModGet<float>(net, "capacity") - 150f) < 0.1f;
        }, 14f);

        // ---- techs

        yield return new("PLAMilira.Dialog_PLAMilira_TECUP_Window::UnlockTech + PLAMilira.PLAMilira_Faction_Handler::AdjustReinforcements", () =>
        {
            if (ModsMiliraStat("Milira_RaySG_Trident", "Ancot_EnergyWeaponResetTime") < 1000f) throw new Exception("the weapon is better already");
            modsMiliraNumber = ModGet<int>(ModsMiliraChurch, "Reinforcements"); if (modsMiliraNumber < 1) throw new Exception("there is nothing to pay with"); ModsMiliraNow();
            ModDo(ModType("PLAMilira.Dialog_PLAMilira_TECUP_Window"), "UnlockTech", "raySGUpA", true); ModDo(ModsMiliraChurch, "AdjustReinforcements", -1, true);
        }, () => ModsMiliraLater(1) && ModGet<int>(ModsMiliraChurch, "Reinforcements") == modsMiliraNumber - 1 && ModGet<bool>(ModGet(ModType("PLAMilira.PLAMilira_Tech_Handler"), "Instance")!, "raySGUpA")
            && Mathf.Abs(ModsMiliraStat("Milira_RaySG_Trident", "Ancot_EnergyWeaponResetTime") - 600f) < 0.1f, 14f);

        yield return new("host: a tech makes a weapon better", () =>
        {
            if (ModsMiliraStat("PLAMilira_Solar_Breaker", "AccuracyShort") > 0.5f) throw new Exception("the weapon is better already"); Meanwhile("milira tech");
        }, () => Mathf.Abs(ModsMiliraStat("PLAMilira_Solar_Breaker", "AccuracyShort") - 0.55f) < 0.001f, 14f);

        // ---- parts for Milians

        yield return new("host: a part for Milians is discovered", () =>
        {
            modsMiliraTags = new List<string>(Faction.OfPlayer.def.recipePrerequisiteTags ?? new List<string>()); modsMiliraFlag = ModGet<bool>(ModType(ModsMiliraTalk), "dialogAvailable"); Meanwhile("milira recipe");
        }, () => (Faction.OfPlayer.def.recipePrerequisiteTags ?? new List<string>()).Exists(t => !modsMiliraTags.Contains(t)) && ModGet<bool>(ModType(ModsMiliraTalk), "dialogAvailable") != modsMiliraFlag, 14f);

        // ---- what a boss has left, and peace

        yield return new("host: the bar of a boss opens and closes", () => { if (ModOpen(ModsMiliraBar)) throw new Exception("the bar is open already"); Meanwhile("milira boss comes"); },
            Then(() => ModOpen(ModsMiliraBar), Once(() => Meanwhile("milira boss goes")), () => !ModOpen(ModsMiliraBar)), 24f);

        yield return new("host: the Miliras are not enemies for ever", () => { if (ModsMiliraFriends()) throw new Exception("they can be friends already"); Meanwhile("milira peace"); }, ModsMiliraFriends, 14f);
        static bool ModsMiliraFriends() => DefDatabase<FactionDef>.GetNamed("Milira_Faction").permanentEnemyToEveryoneExcept?.Contains(Faction.OfPlayer.def) ?? false;

        // ---- a shield unit that floats beside its owner while it can be used, which is only so for a drafted one

        yield return new("intent.Draft", () => { var bishop = Marked<Pawn>("milira bishop"); if (ModsMiliraAssist) throw new Exception("it floats already"); Select(bishop); bishop.drafter.Drafted = true; },
            Then(ModsMiliraFloats, Once(() => Meanwhile("milira shield unit is away", Marked<Pawn>("milira bishop"))), () => !ModsMiliraAssist && Marked<Pawn>("milira bishop").Drafted), 18f);

        // ---- components that no installed mod uses

        yield return new(ModsMiliraSwitch + "+<>c__DisplayClass10_0::<GetGizmos>b__1", () => Meanwhile("milira column"), Then(() => Exists("milira column"), Once(() =>
        {
            var column = Marked<Thing>("milira column"); if (ModGet<Graphic>(ModComp(column, ModsMiliraSwitch), "Graphic").path != ModsMiliraOne) throw new Exception("it does not begin with the first picture");
            Click(column, "CompAdditionalGraphicSwitch"); Choose("milira second"); ModsMiliraNow();
        }), () =>
        {
            var pictures = ModComp(Marked<Thing>("milira column"), ModsMiliraSwitch);
            return ModsMiliraLater(1) && ModGet<string>(pictures, "graphicPath") == ModsMiliraTwo && ModGet<string>(pictures, "graphicLabel") == "milira second" && ModGet<Graphic>(pictures, "Graphic").path == ModsMiliraTwo;
        }), 16f);

        yield return new("host: which picture a class shows", () => Meanwhile("milira loop", Marked<Thing>("milira column")), () => ModGet<int>(ModComp(Marked<Thing>("milira column"), ModsMiliraLoop), "numDraw") == 7, 12f);
    }
}
