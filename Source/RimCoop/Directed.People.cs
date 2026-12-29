using System;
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

/// <summary>Abilities, looks, clothes, food, bills, beds, schedules, animals, trees, jobs, carrying.</summary>
internal static partial class Directed
{
    /// <summary>So far ahead that a change can only come from the order.</summary>
    const int PeopleNever = 10_000_000;

    // ---- host

    static Pawn PeopleOne(string mark, IntVec3? at = null, int radius = 14) => Mark(Put(Colonist(), at, radius), mark);

    static Apparel PeopleWear(Pawn pawn, string def)
    {
        var kind = ThingDef.Named(def); var worn = (Apparel)ThingMaker.MakeThing(kind, kind.MadeFromStuff ? ThingDefOf.Cloth : null);
        pawn.apparel.Wear(worn, dropReplacedApparel: false); return worn;
    }

    static Pawn PeopleBeast(string kind, string mark, IntVec3? at, Pawn? master, params TrainableDef[] tricks)
    {
        var beast = Mark(Put(PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDef.Named(kind), Faction.OfPlayer, forceGenerateNewPawn: true, fixedBiologicalAge: 3f)), at, 5), mark);
        foreach (var trick in tricks) beast.training.Train(trick, null, complete: true);
        if (master != null) beast.playerSettings.Master = master;
        return beast;
    }

    static Bill_Production PeopleMakeBill(Thing bench, string recipe, Action<Bill_Production>? settings = null)
    {
        // Nobody is to work on it, so that only the orders change it.
        var bill = (Bill_Production)DefDatabase<RecipeDef>.GetNamed(recipe).MakeNewBill(); bill.suspended = true;
        ((Building_WorkTable)bench).billStack.AddBill(bill); settings?.Invoke(bill); return bill;
    }

    static Pawn PeoplePsycaster(string mark)
    {
        for (int i = 0; i < 40; i++)
        {
            var pawn = Colonist(); if (pawn.GetStatValue(StatDefOf.PsychicSensitivity) < 0.5f) continue;
            // The first call only gives the first level.
            pawn.ChangePsylinkLevel(1, sendLetter: false); pawn.ChangePsylinkLevel(5, sendLetter: false); if (pawn.GetPsylinkLevel() < 5) throw new Exception("level " + pawn.GetPsylinkLevel());
            pawn.abilities.GainAbility(DefDatabase<AbilityDef>.GetNamed("Farskip")); pawn.psychicEntropy.OffsetPsyfocusDirectly(1f);
            return Mark(pawn, mark);
        }
        throw new Exception("nobody is sensitive");
    }

    static void PeopleCaravan(int near, params Pawn[] people)
    {
        if (!TileFinder.TryFindPassableTileWithTraversalDistance(map.Tile, near, near + 4, out var tile, t => !Find.WorldObjects.AnyWorldObjectAt(t))) throw new Exception("no place for a caravan");
        var caravan = CaravanMaker.MakeCaravan(people, Faction.OfPlayer, tile, addToWorldPawnsIfNotAlready: true);
        var food = ThingMaker.MakeThing(ThingDefOf.MealSurvivalPack); food.stackCount = 10; CaravanInventoryUtility.GiveThing(caravan, food);
    }

    /// <summary>As far from everybody as the map allows.</summary>
    static IntVec3 PeopleAway()
    {
        for (int far = 60; far > 6; far -= 6)
            if (CellFinderLoose.TryFindRandomNotEdgeCellWith(6, c => c.Standable(map) && !c.Fogged(map) && c.DistanceTo(map.Center) > far && !map.mapPawns.AllPawnsSpawned.Any(p => p.Position.DistanceTo(c) < 12), map, out var cell)) return cell;
        throw new Exception("no lonely place");
    }

    static void PeoplePrepare()
    {
        Setup("carrying", () =>
        {
            var carrier = PeopleOne("people-carrier"); carrier.drafter.Drafted = true;
            // Of a friendly faction: nobody of the colony comes to rescue him.
            var load = Mark(Put(PawnGenerator.GeneratePawn(PawnKindDefOf.Villager, Find.FactionManager.RandomNonHostileFaction(allowNonHumanlike: false)), carrier.Position, 3), "people-load");
            HealthUtility.DamageLegsUntilIncapableOfMoving(load, allowBleedingWounds: false); load.health.AddHediff(HediffDefOf.Anesthetic); if (!load.Downed || load.Dead) throw new Exception("the one to carry is " + (load.Dead ? "dead" : "on his feet"));
        });
        Setup("smoke", () => { var pawn = PeopleOne("people-smoker"); PeopleWear(pawn, "Apparel_SmokepopBelt"); pawn.drafter.Drafted = true; });
        for (int i = 1; i <= 3; i++)
        {
            string number = i.ToString();
            Setup("attacker " + number, () =>
            {
                var beside = Build("Wall", "people-wall" + number, ThingDefOf.Steel).Position + new IntVec3(2, 0, 0);
                var master = PeopleOne("people-master" + number, beside, 4);
                PeopleBeast("Warg", "people-warg" + number, beside, master, TrainableDefOf.Obedience, TrainableDefOf.Release, TrainableDefOf.AttackTarget);
                master.drafter.Drafted = true;
            });
        }
        Setup("digger", () => PeopleBeast("Megavole", "people-digger", null, null, TrainableDefOf.Dig));
        Setup("forager", () => PeopleBeast("Pig", "people-forager", null, null, TrainableDefOf.Forage));
        Setup("bed", () =>
        {
            var bed = (Building_Bed)Build("Bed", "people-bed"); bed.Medical = true;
            var patient = PeopleOne("people-patient", bed.Position + new IntVec3(2, 0, 0), 3);
            // He would go to bed by himself.
            patient.workSettings.EnableAndInitializeIfNotAlreadyInitialized();
            foreach (string work in new[] { "Patient", "PatientBedRest" }) patient.workSettings.SetPriority(DefDatabase<WorkTypeDef>.GetNamed(work), 0);
            var cut = HediffMaker.MakeHediff(HediffDefOf.Cut, patient, patient.RaceProps.body.corePart); cut.Severity = 8f; patient.health.AddHediff(cut, patient.RaceProps.body.corePart); cut.Tended(1f, 1f);
            if (!HealthAIUtility.ShouldSeekMedicalRest(patient)) throw new Exception("the patient is too well");
        });
        Setup("look", () =>
        {
            var station = Build("StylingStation", "people-mirror"); var pawn = PeopleOne("people-model", station.InteractionCell, 3);
            Mark(PeopleWear(pawn, "Apparel_Duster"), "people-model-coat"); pawn.mindState.nextApparelOptimizeTick = PeopleNever;
        });
        Setup("colour", () =>
        {
            var station = Build("StylingStation", "people-dyeing"); var pawn = PeopleOne("people-painted", station.InteractionCell, 3);
            var coat = PeopleWear(pawn, "Apparel_Duster"); coat.DesiredColor = new Color(0.9f, 0.15f, 0.1f); pawn.mindState.nextApparelOptimizeTick = PeopleNever;
            var dye = ThingMaker.MakeThing(ThingDefOf.Dye); dye.stackCount = 10; Put(dye, station.InteractionCell, 3);
        });
        for (int i = 1; i <= 2; i++)
        {
            string number = i.ToString();
            Setup("tree " + number, () =>
            {
                var keeper = PeopleOne("people-keeper" + number); var tree = (Plant)Mark(Put(ThingMaker.MakeThing(ThingDefOf.Plant_TreeGauranlen)), "people-tree" + number); tree.Growth = 1f;
                var link = tree.GetComp<CompTreeConnection>(); link.ConnectToPawn(keeper, 1f); if (!link.Connected) throw new Exception("not connected");
                if (number == "1") Mark(Put(link.GenerateNewDryad(PawnKindDefOf.Dryad_Basic), tree.Position, 5), "people-dryad");
            });
        }
        Setup("shelf", () =>
        {
            var zone = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager); map.zoneManager.RegisterZone(zone); zone.label = "people shelf";
            foreach (var cell in CellRect.CenteredOn(Near(map.Center, 20), 1).Cells) if (cell.InBounds(map) && cell.Standable(map) && map.zoneManager.ZoneAt(cell) == null) zone.AddCell(cell);
            zone.settings.filter.SetDisallowAll(); zone.settings.filter.SetAllow(ThingDef.Named("Apparel_BasicShirt"), true);
        });
        Setup("tailor", () =>
        {
            var bench = Build("HandTailoringBench", "people-tailor"); const string shirt = "Make_Apparel_BasicShirt";
            for (int i = 0; i < 4; i++) PeopleMakeBill(bench, shirt);
            PeopleMakeBill(bench, shirt, b => { b.repeatMode = BillRepeatModeDefOf.TargetCount; b.targetCount = 5; });
            PeopleMakeBill(bench, shirt, b => { b.repeatMode = BillRepeatModeDefOf.TargetCount; b.targetCount = 5; b.unpauseWhenYouHave = 1; b.pauseWhenSatisfied = true; b.paused = true; });
        });
        Setup("sculptor", () =>
        {
            var bench = Build("TableSculpting", "people-sculptor"); const string statue = "Make_SculptureSmall"; var made = ThingDef.Named("SculptureSmall");
            PeopleMakeBill(bench, statue);
            var style = made.RelevantStyleCategories.SelectMany(c => c.thingDefStyles).First(s => s.ThingDef == made && s.StyleDef.Graphic is Graphic_Random { SubGraphicsCount: > 1 }).StyleDef;
            PeopleMakeBill(bench, statue, b => { b.globalStyle = false; b.style = style; b.graphicIndexOverride = 1; });
        });
        Setup("policies", () =>
        {
            var clothes = Current.Game.outfitDatabase.MakeNewOutfit(); clothes.label = "people clothes"; clothes.filter.SetDisallowAll(); clothes.filter.SetAllow(ThingDef.Named("Apparel_Duster"), true);
            var food = Current.Game.foodRestrictionDatabase.MakeNewFoodRestriction(); food.label = "people food"; food.filter.SetDisallowAll(); food.filter.SetAllow(ThingDefOf.MealSimple, true);
            Current.Game.foodRestrictionDatabase.MakeNewFoodRestriction().label = "people leftovers";
        });
        for (int i = 1; i <= 2; i++) { string mark = "people-forced" + i; Setup(mark, () => { var pawn = PeopleOne(mark); pawn.outfits.forcedHandler.SetForced(PeopleWear(pawn, "Apparel_Duster"), true); }); }
        Setup("schedules", () =>
        {
            PeopleOne("people-early"); PeopleOne("people-copy"); var strict = PeopleOne("people-strict");
            for (int hour = 0; hour < 24; hour++) strict.timetable.SetAssignment(hour, TimeAssignmentDefOf.Work);
        });
        Find.PlaySettings.useWorkPriorities = true;
        Setup("bonded", () => PeopleBeast("Pig", "people-bonded", null, null, TrainableDefOf.Tameness).relations.AddDirectRelation(PawnRelationDefOf.Bond, PeopleOne("people-friend")));
        Setup("idlers", () => { PeopleOne("people-idler1"); PeopleOne("people-idler2"); });
        Setup("worker", () => { for (int i = 0; ; i++) { var one = Colonist(); if (one.WorkTypeIsDisabled(WorkTypeDefOf.Hauling) && i < 30) continue; Mark(Put(one), "people-worker"); one.workSettings.SetPriority(WorkTypeDefOf.Hauling, 1); return; } });
        Setup("caravans", () => { PeopleCaravan(2, Mark(Colonist(), "people-goal"), Colonist()); PeopleCaravan(3, PeoplePsycaster("people-rider"), Colonist()); });
        // After all the others, because it looks for a place away from them.
        Setup("walker", () => { var walker = PeoplePsycaster("people-walker"); GenSpawn.Spawn(walker, PeopleAway(), map); walker.drafter.Drafted = true; });
        // The bar gives everybody a place when it is first drawn.
    }

    // ---- guest: controls that are drawn in the middle of a window

    static bool peopleReady, peopleLooking, peopleFired; static readonly List<string> peopleSeen = new();
    static Func<string, bool>? peopleButton; static string? peopleBox; static Texture2D? peoplePicture; static int peopleRange; static FloatRange peopleFloats; static QualityRange peopleQualities;

    /// <summary>The control that is wanted answers that it has been pressed, and all others answer what they always do. Without a wish nothing changes.</summary>
    static void PeopleHooks()
    {
        if (peopleReady) return; peopleReady = true;
        var harmony = new Harmony("rimcoop.directed.people"); HarmonyMethod Own(string name) => new(typeof(Directed), name);
        harmony.Patch(AccessTools.Method(typeof(Widgets), "ButtonTextWorker"), postfix: Own(nameof(PeopleTextButton)));
        harmony.Patch(AccessTools.Method(typeof(Widgets), nameof(Widgets.ButtonImage), new[] { typeof(Rect), typeof(Texture2D), typeof(Color), typeof(Color), typeof(bool), typeof(string) }), postfix: Own(nameof(PeoplePictureButton)));
        harmony.Patch(AccessTools.Method(typeof(Widgets), nameof(Widgets.CheckboxLabeled)), postfix: Own(nameof(PeopleCheckbox)));
        harmony.Patch(AccessTools.Method(typeof(Widgets), nameof(Widgets.FloatRange)), postfix: Own(nameof(PeopleFloatRange)));
        harmony.Patch(AccessTools.Method(typeof(Widgets), nameof(Widgets.QualityRange)), postfix: Own(nameof(PeopleQualityRange)));
    }

    static bool PeopleWanted(string seen, bool wanted)
    {
        if (!peopleLooking) return false;
        peopleSeen.Add(seen); if (!wanted || peopleFired) return false;
        peopleFired = true; Event.current?.Use(); return true;
    }
    static void PeopleTextButton(string __1, ref Widgets.DraggableResult __result) { if (peopleLooking && PeopleWanted(__1, peopleButton?.Invoke(__1 ?? "") ?? false)) __result = Widgets.DraggableResult.Pressed; }
    static void PeoplePictureButton(Texture2D __1, ref bool __result) { if (peopleLooking && PeopleWanted("picture " + __1?.name, peoplePicture != null && ReferenceEquals(__1, peoplePicture))) __result = true; }
    static void PeopleCheckbox(string __1, ref bool __2) { if (peopleLooking && PeopleWanted("box " + __1, peopleBox != null && __1 == peopleBox)) __2 = !__2; }
    static void PeopleFloatRange(int __1, ref FloatRange __2) { if (peopleLooking && PeopleWanted("range " + __1, __1 == peopleRange)) __2 = peopleFloats; }
    static void PeopleQualityRange(int __1, ref QualityRange __2) { if (peopleLooking && PeopleWanted("qualities " + __1, __1 == peopleRange)) __2 = peopleQualities; }

    /// <summary>Draws something as the game does when the mouse button goes up, with the mouse far away from everything.</summary>
    static void PeopleDraw(Action draw, bool wish)
    {
        var before = Event.current; peopleFired = false; peopleSeen.Clear(); peopleLooking = wish;
        Event.current = new Event { type = EventType.MouseUp, rawType = EventType.MouseUp, button = 0, clickCount = 1, mousePosition = new Vector2(-9999f, -9999f), keyCode = KeyCode.None };
        GUI.matrix = Matrix4x4.identity; GUIUtility.ResetControlIds(); GUIUtility.ResetGlobalState();
        try { draw(); }
        finally
        {
            peopleLooking = false; peopleButton = null; peopleBox = null; peoplePicture = null; peopleRange = 0;
            Find.WindowStack.currentlyDrawnWindow = null; Find.Selector.dragBox.active = false; Find.WorldSelector.dragBox.active = false;
            Text.Font = GameFont.Small; Text.Anchor = TextAnchor.UpperLeft; GUI.color = Color.white; Event.current = before;
        }
        if (wish && !peopleFired) throw new Exception("the control is not there, only: " + string.Join(" | ", peopleSeen.Distinct()));
    }
    static Action PeopleInside(Window window) => () => window.InnerWindowOnGUI(window.ID);

    static void PeoplePress(string label, Action draw) { peopleButton = l => l == label; PeopleDraw(draw, true); }
    static void PeoplePress(string label, Window window) => PeoplePress(label, PeopleInside(window));
    static void PeoplePress(Texture2D picture, Window window) { peoplePicture = picture; PeopleDraw(PeopleInside(window), true); }
    static void PeopleFlip(string label, Window window) { peopleBox = label; PeopleDraw(PeopleInside(window), true); }

    /// <summary>Opens a window, does something in it and closes it again: some of them stop the time for both players.</summary>
    static void PeopleIn<T>(T window, Action<T> act) where T : Window
    {
        Find.WindowStack.Add(window);
        try { if (!Find.WindowStack.Windows.Contains(window)) throw new Exception(typeof(T).Name + " did not open"); act(window); }
        finally { if (Find.WindowStack.Windows.Contains(window)) window.Close(doCloseSound: false); }
    }

    static Bill_Production PeopleBill(string bench, int index) => (Bill_Production)((Building_WorkTable)Marked<Thing>(bench)).billStack.Bills[index];
    static void PeopleInBill(string bench, int index, Action<Dialog_BillConfig> act) => PeopleIn(new Dialog_BillConfig(PeopleBill(bench, index), Marked<Thing>(bench).Position), act);
    /// <summary>The button for the look of the product is only there in the classic mode, which is chosen before the game begins. The host does not ask for it.</summary>
    static void PeopleStyle(Bill_Production bill, Func<string, bool> button, string option)
    {
        PeopleIn(new Dialog_BillConfig(bill, IntVec3.Zero), window =>
        {
            bool classic = Find.IdeoManager.classicMode; Find.IdeoManager.classicMode = true;
            try { peopleButton = button; PeopleDraw(PeopleInside(window), true); } finally { Find.IdeoManager.classicMode = classic; }
            Choose(option);
        });
    }

    // ---- guest: targets

    static void PeopleAim(LocalTargetInfo at)
    {
        var targeter = Find.Targeter; if (targeter.action == null) throw new Exception("no target is asked for");
        if (targeter.targetParams != null && !targeter.targetParams.CanTarget(at.ToTargetInfo(map))) throw new Exception(at + " cannot be a target");
        var act = targeter.action; targeter.StopTargeting(); act(at);
    }
    static void PeopleAimFar(GlobalTargetInfo at)
    {
        var targeter = Find.WorldTargeter; if (!targeter.IsTargeting) throw new Exception("no target on the world is asked for");
        try { if (targeter.canSelectTarget != null && !targeter.canSelectTarget(at) || !targeter.action(at)) throw new Exception(at + " cannot be a target"); }
        finally { targeter.StopTargeting(); CameraJumper.TryHideWorld(); }
    }

    // ---- guest: kinds of cases

    /// <summary>One thing after the other, each as soon as it is possible. Just before the last one the result must not be there yet.</summary>
    static Case PeopleSteps(string order, float seconds, Func<bool> done, params (Func<bool> When, Action Do)[] steps)
    {
        int at = 0; Exception? trouble = null;
        void Go()
        {
            if (trouble != null) throw new Exception($"step {at} of {steps.Length}: " + trouble.Message, trouble.InnerException);
            while (at < steps.Length && steps[at].When())
            {
                if (at == steps.Length - 1 && done()) { trouble = new Exception("the result is there before the order"); throw trouble; }
                try { steps[at++].Do(); } catch (Exception e) { trouble = e; throw; }
            }
        }
        return new Case(order, Go, () => { Go(); return at == steps.Length && done(); }, seconds);
    }
    static Case PeopleOnce(string order, Action act, Func<bool> done, float seconds = 5f) => PeopleSteps(order, seconds, done, (() => true, act));
    /// <summary>For what the guest changes at once by itself: it still has to be so when the host's answer has come.</summary>
    static Case PeopleKept(string order, Action act, Func<bool> holds, float seconds = 6f)
    {
        long since = 0;
        return new Case(order, () => { if (holds()) throw new Exception("the result is there before the order"); act(); since = Stopwatch.GetTimestamp(); }, () => Stopwatch.GetElapsedTime(since).TotalSeconds > 1.5 && holds(), seconds);
    }
    static (Func<bool>, Action) PeopleDraft(string mark) => (() => true, () => { var pawn = Marked<Pawn>(mark); if (!pawn.Drafted) pawn.drafter.Drafted = true; });
    static bool PeopleAttacks(string beast, string wall) => Marked<Pawn>(beast) is { CurJobDef: { } job } pawn && job == JobDefOf.AttackMelee && pawn.training.attackTarget == Marked<Thing>(wall);

    static IEnumerable<Case> PeopleCases()
    {
        PeopleHooks();

        yield return new("RimWorld.Designator_Slaughter::DesignateThing", () =>
        {
            var pig = Marked<Pawn>("people-bonded"); Select(pig); Messages.Clear();
            var button = Find.ReverseDesignatorDatabase.AllDesignators.OfType<Designator_Slaughter>().Single().CreateReverseDesignationGizmo(pig) ?? throw new Exception("no button for the pig");
            button.ProcessInput(new Event { type = EventType.Used });
        }, () => map.designationManager.DesignationOn(Marked<Pawn>("people-bonded"), DesignationDefOf.Slaughter) != null && Messages.liveMessages.Any(m => m.text.Contains(Marked<Pawn>("people-friend").LabelShort)));

        // One click in each frame, and each goes on from the number that is shown, as the box in the work table does.
        int clicks = 0, wanted = 0, jumps = 0; float last = 0; var job = WorkTypeDefOf.Hauling;
        yield return new("RimWorld.Pawn_WorkSettings::SetPriority", () => { if (!Find.PlaySettings.useWorkPriorities) throw new Exception("the numbers are not in use"); wanted = Marked<Pawn>("people-worker").workSettings.GetPriority(job); }, () =>
        {
            var work = Marked<Pawn>("people-worker").workSettings; if (work.GetPriority(job) != wanted) jumps++;
            if (clicks < 40) { work.SetPriority(job, wanted = (work.GetPriority(job) + 4) % 5); clicks++; last = Time.realtimeSinceStartup; return false; }
            if (jumps > 0) throw new Exception($"the number jumped {jumps} times");
            return Time.realtimeSinceStartup - last > 2f;
        }, 10f);

        // First those whose people would walk away or lie down after a while.
        yield return PeopleSteps("Verse.Pawn_CarryTracker::<GetGizmos>b__22_0", 20f, () => Marked<Pawn>("people-carrier").carryTracker.CarriedThing == null,
            PeopleDraft("people-carrier"),
            (() => Marked<Pawn>("people-carrier").Drafted, () => RightClick(Marked<Pawn>("people-carrier"), Marked<Pawn>("people-load"), "FloatMenuOptionProvider_CarryPawn+")),
            (() => Marked<Pawn>("people-carrier").carryTracker.CarriedThing is Pawn, () => Click(Marked<Pawn>("people-carrier"), "Pawn_CarryTracker.<GetGizmos>b__22_0")));

        CompApparelReloadable Belt() => Marked<Pawn>("people-smoker").apparel.WornApparel.First(a => a.def.defName == "Apparel_SmokepopBelt").GetComp<CompApparelReloadable>();
        yield return PeopleSteps("Verse.Verb::TryStartCastOn", 8f, () => Belt().RemainingCharges < Belt().MaxCharges,
            PeopleDraft("people-smoker"),
            (() => Marked<Pawn>("people-smoker").Drafted, () => Click(Marked<Pawn>("people-smoker"), Belt().parent.def.Verbs[0].label)));

        yield return PeopleSteps("RimWorld.Pawn_PlayerSettings::<GetGizmos>b__36_2", 8f, () => PeopleAttacks("people-warg1", "people-wall1"),
            PeopleDraft("people-master1"),
            (() => Marked<Pawn>("people-master1").Drafted, () => { Click(Marked<Pawn>("people-master1"), "Pawn_PlayerSettings.<GetGizmos>b__36_2"); PeopleAim(Marked<Thing>("people-wall1")); }));

        yield return PeopleOnce("RimWorld.Pawn_TrainingTracker+<>c__DisplayClass25_0::<GetGizmos>b__0",
            () => { Click(Marked<Pawn>("people-warg2"), "Pawn_TrainingTracker+<>c__DisplayClass25_0.<GetGizmos>b__0"); PeopleAim(Marked<Thing>("people-wall2")); },
            () => PeopleAttacks("people-warg2", "people-wall2"), 8f);

        yield return PeopleSteps("RimWorld.Pawn_TrainingTracker+<>c::<GetGizmos>b__25_3", 12f, () => Marked<Pawn>("people-warg3").training.attackTarget == null,
            (() => true, () => { Click(Marked<Pawn>("people-warg3"), "Pawn_TrainingTracker+<>c__DisplayClass25_0.<GetGizmos>b__0"); PeopleAim(Marked<Thing>("people-wall3")); }),
            (() => PeopleAttacks("people-warg3", "people-wall3"), () => Click(Marked<Pawn>("people-warg3"), "Pawn_TrainingTracker+<>c.<GetGizmos>b__25_3")));

        yield return PeopleOnce("RimWorld.Building_Bed+<>c__DisplayClass58_0::<GetBedRestFloatMenuOption>b__0",
            () => RightClick(Marked<Pawn>("people-patient"), Marked<Thing>("people-bed"), "Building_Bed+<>c__DisplayClass58_0.<GetBedRestFloatMenuOption>b__0"),
            () => Marked<Pawn>("people-patient") is { CurJobDef: { } job } patient && job == JobDefOf.LayDown && patient.CurJob.targetA.Thing == Marked<Thing>("people-bed"), 8f);

        // From the map into a caravan: he first has to warm up. Then from one caravan into another, where the host does it at once.
        string farskip = DefDatabase<AbilityDef>.GetNamed("Farskip").LabelCap; Caravan Goal() => Marked<Pawn>("people-goal").GetCaravan();
        yield return PeopleSteps("RimWorld.Ability+<>c__DisplayClass85_0::<QueueCastingJob>b__0", 30f, () => Marked<Pawn>("people-walker").GetCaravan() is { } caravan && caravan == Goal(),
            PeopleDraft("people-walker"),
            (() => Marked<Pawn>("people-walker").Drafted, () => { Click(Marked<Pawn>("people-walker"), farskip); PeopleAimFar(Goal()); }));
        yield return PeopleOnce("RimWorld.Ability+<>c__DisplayClass85_0::<QueueCastingJob>b__0",
            () => { Click(Marked<Pawn>("people-rider").GetCaravan(), farskip); PeopleAimFar(Goal()); },
            () => Marked<Pawn>("people-rider").GetCaravan() is { } caravan && caravan == Goal(), 12f);

        yield return PeopleOnce("RimWorld.Building_StylingStation+<>c__DisplayClass0_0::<GetFloatMenuOptions>b__1",
            () => RightClick(Marked<Pawn>("people-painted"), Marked<Thing>("people-dyeing"), "Building_StylingStation+<>c__DisplayClass0_0.<GetFloatMenuOptions>b__1"),
            () => Marked<Pawn>("people-painted").CurJobDef == JobDefOf.RecolorApparel, 8f);

        HairDef? hair = null; var blue = new Color(0.15f, 0.3f, 0.9f);
        yield return PeopleOnce("RimWorld.Pawn_StyleTracker::SetupNextLookChangeData + RimWorld.Apparel::set_DesiredColor + Verse.AI.Pawn_MindState::Notify_OutfitChanged",
            () =>
            {
                var pawn = Marked<Pawn>("people-model");
                PeopleIn(new Dialog_StylingStation(pawn, Marked<Thing>("people-mirror")), window =>
                {
                    // What choosing a hair style and a colour does.
                    hair = DefDatabase<HairDef>.AllDefs.First(h => h != pawn.story.hairDef && h != pawn.style.nextHairDef); pawn.story.hairDef = hair;
                    window.apparelColors[Marked<Apparel>("people-model-coat")] = blue;
                    PeoplePress("Accept".Translate(), () => window.DrawBottomButtons(new Rect(0f, 0f, 900f, 700f)));
                });
            },
            () =>
            {
                if (hair == null) return false;
                var pawn = Marked<Pawn>("people-model"); var coat = Marked<Apparel>("people-model-coat");
                return (pawn.style.nextHairDef == hair || pawn.story.hairDef == hair) && (coat.DesiredColor is { } wanted && wanted.IndistinguishableFrom(blue) || coat.DrawColor.IndistinguishableFrom(blue)) && pawn.mindState.nextApparelOptimizeTick != PeopleNever;
            }, 12f);

        yield return PeopleOnce("RimWorld.Pawn_ConnectionsTracker::<GetGizmos>b__10_3", () => Click(Marked<Pawn>("people-dryad"), "Pawn_ConnectionsTracker.<GetGizmos>b__10_3"), () => Marked<Pawn>("people-dryad").mindState.returnToHealingPod);

        CompTreeConnection Tree(string number) => Marked<ThingWithComps>("people-tree" + number).GetComp<CompTreeConnection>();
        yield return PeopleKept("RimWorld.CompTreeConnection::set_DesiredConnectionStrength",
            () =>
            {
                // The bar while it is being dragged, and the mouse button goes up.
                Select(Marked<Thing>("people-tree1")); var bar = Gizmos(Marked<Thing>("people-tree1")).OfType<Gizmo_PruningConfig>().First();
                bar.draggingBar = true; bar.selectedStrengthTarget = 0.8f; PeopleDraw(() => bar.GizmoOnGUI(new Vector2(10f, 200f), 500f, default), false);
                if (bar.draggingBar) throw new Exception("the bar has not been let go");
            },
            () => Mathf.Abs(Tree("1").DesiredConnectionStrength - 0.8f) < 0.001f);

        GauranlenTreeModeDef? caste = null;
        yield return PeopleKept("CompTreeConnection.desiredMode",
            () =>
            {
                Click(Marked<Thing>("people-tree2"), "ChangeMode".Translate()); var window = Open<Dialog_ChangeDryadCaste>();
                caste = DefDatabase<GauranlenTreeModeDef>.AllDefs.First(m => m != window.currentMode && window.MeetsRequirements(m)); window.selectedMode = caste;
                try { PeoplePress("Accept".Translate(), window); Confirm(); } finally { if (Find.WindowStack.Windows.Contains(window)) window.Close(doCloseSound: false); }
            },
            () => caste != null && Tree("2").desiredMode == caste);

        // What the boxes of the animal tab do. The boxes are only there for those who have learned it.
        yield return PeopleKept("Pawn_PlayerSettings.animalDig",
            () => { var pawn = Marked<Pawn>("people-digger"); var column = new PawnColumnWorker_AnimalDig(); if (!column.HasCheckbox(pawn)) throw new Exception("there is no box"); column.SetValue(pawn, !column.GetValue(pawn), null!); },
            () => !Marked<Pawn>("people-digger").playerSettings.animalDig);
        yield return PeopleKept("Pawn_PlayerSettings.animalForage",
            () => { var pawn = Marked<Pawn>("people-forager"); var column = new PawnColumnWorker_AnimalForage(); if (!column.HasCheckbox(pawn)) throw new Exception("there is no box"); column.SetValue(pawn, !column.GetValue(pawn), null!); },
            () => !Marked<Pawn>("people-forager").playerSettings.animalForage);

        // Dragging the first of the bar behind the second. Without a screen the width is 0, and the game would look for room for the bar for ever.
        Pawn? dragged = null; int placeBefore = 0; Dictionary<Pawn, int>? wantedPlaces = null;
        yield return PeopleKept("Pawn_PlayerSettings.displayOrder",
            () =>
            {
                if (UI.screenWidth < 1000) UI.screenWidth = 1280; Find.ColonistBar.MarkColonistsDirty(); var home = Find.ColonistBar.Entries.Where(e => e.pawn != null && e.map == map).ToList(); dragged = home[0].pawn; placeBefore = dragged.playerSettings.displayOrder;
                home[0].reorderAction(0, 2); wantedPlaces = home.ToDictionary(e => e.pawn, e => e.pawn.playerSettings.displayOrder);
                if (dragged.playerSettings.displayOrder == placeBefore) throw new Exception("the bar has not changed");
            },
            () => dragged != null && wantedPlaces != null && dragged.playerSettings.displayOrder != placeBefore && wantedPlaces.All(p => p.Key.playerSettings.displayOrder == p.Value));

        yield return PeopleKept("RimWorld.Pawn_TimetableTracker::SetAssignment", () => Marked<Pawn>("people-early").timetable.SetAssignment(13, TimeAssignmentDefOf.Joy), () => Marked<Pawn>("people-early").timetable.GetAssignment(13) == TimeAssignmentDefOf.Joy);
        yield return PeopleOnce("RimCoop.Commands::PasteTimetable",
            () => { var column = new PawnColumnWorker_CopyPasteTimetable(); column.CopyFrom(Marked<Pawn>("people-strict")); column.PasteTo(Marked<Pawn>("people-copy")); },
            () => Marked<Pawn>("people-copy").timetable.times.All(t => t == TimeAssignmentDefOf.Work));

        // ---- policies

        var duster = ThingDef.Named("Apparel_Duster");
        yield return PeopleOnce("RimCoop.Commands::NewPolicy + RimWorld.ApparelPolicy::CopyFrom",
            () => PeopleIn(new Dialog_ManageApparelPolicies(Current.Game.outfitDatabase.AllOutfits.First(p => p.label == "people clothes")), window => PeoplePress(TexUI.CopyTex, window)),
            () => Current.Game.outfitDatabase.AllOutfits.Any(p => p.label != "people clothes" && p.filter.AllowedDefCount == 1 && p.filter.Allows(duster)));
        yield return PeopleOnce("RimCoop.Commands::NewPolicy + RimWorld.FoodPolicy::CopyFrom",
            () => PeopleIn(new Dialog_ManageFoodPolicies(Current.Game.foodRestrictionDatabase.AllFoodRestrictions.First(p => p.label == "people food")), window => PeoplePress(TexUI.CopyTex, window)),
            () => Current.Game.foodRestrictionDatabase.AllFoodRestrictions.Any(p => p.label != "people food" && p.filter.AllowedDefCount == 1 && p.filter.Allows(ThingDefOf.MealSimple)));
        yield return PeopleOnce("RimWorld.FoodRestrictionDatabase::TryDelete",
            () => PeopleIn(new Dialog_ManageFoodPolicies(Current.Game.foodRestrictionDatabase.AllFoodRestrictions.First(p => p.label == "people leftovers")), window => { PeoplePress(TexUI.DismissTex, window); Confirm(); }),
            () => !Current.Game.foodRestrictionDatabase.AllFoodRestrictions.Any(p => p.label == "people leftovers"));

        void ClearForced(Pawn pawn) => PeoplePress("ClearForcedApparel".Translate(), () => new PawnColumnWorker_Outfit().DoCell(new Rect(0f, 0f, 300f, 30f), pawn, null!));
        yield return PeopleKept("RimWorld.OutfitForcedHandler::Reset",
            () => { Select(Marked<Pawn>("people-forced1")); ClearForced(Marked<Pawn>("people-forced1")); },
            () => !Marked<Pawn>("people-forced1").outfits.forcedHandler.SomethingIsForced);
        // As it mostly is in the assign tab: nobody is selected.
        yield return PeopleKept("RimWorld.OutfitForcedHandler::Reset",
            () => { CameraJumper.TryHideWorld(); Find.Selector.ClearSelection(); ClearForced(Marked<Pawn>("people-forced2")); },
            () => !Marked<Pawn>("people-forced2").outfits.forcedHandler.SomethingIsForced);

        // ---- bills

        const string tailor = "people-tailor", sculptor = "people-sculptor";
        void Worker(int index, string who) => PeopleInBill(tailor, index, window => { PeoplePress("AnyWorker".Translate(), window); Choose(who.Translate()); });
        yield return PeopleOnce("RimWorld.Bill::SetAnySlaveRestriction", () => Worker(0, "AnySlave"), () => PeopleBill(tailor, 0).SlavesOnly);
        yield return PeopleOnce("RimWorld.Bill::SetAnyMechRestriction", () => Worker(1, "AnyMech"), () => PeopleBill(tailor, 1).MechsOnly);
        yield return PeopleOnce("RimWorld.Bill::SetAnyNonMechRestriction", () => Worker(2, "AnyNonMech"), () => PeopleBill(tailor, 2).NonMechsOnly);
        yield return PeopleOnce("RimWorld.Bill_Production::SetStoreMode",
            () => PeopleInBill(tailor, 3, window => { PeoplePress(string.Format(window.bill.GetStoreMode().LabelCap, ""), window); Choose("people shelf"); }),
            () => PeopleBill(tailor, 3).GetStoreMode() == BillStoreModeDefOf.SpecificStockpile && PeopleBill(tailor, 3).GetSlotGroup() is { } group && SlotGroup.GetGroupLabel(group).Contains("people shelf"));

        yield return PeopleKept("Bill_Production.includeEquipped", () => PeopleInBill(tailor, 4, window => PeopleFlip("IncludeEquipped".Translate(), window)), () => PeopleBill(tailor, 4).includeEquipped);
        yield return PeopleKept("Bill_Production.includeTainted", () => PeopleInBill(tailor, 4, window => PeopleFlip("IncludeTainted".Translate(), window)), () => PeopleBill(tailor, 4).includeTainted);
        yield return PeopleKept("Bill_Production.limitToAllowedStuff", () => PeopleInBill(tailor, 4, window => PeopleFlip("LimitToAllowedStuff".Translate(), window)), () => PeopleBill(tailor, 4).limitToAllowedStuff);
        yield return PeopleKept("Bill_Production.hpRange",
            () => PeopleInBill(tailor, 4, window => { peopleRange = 975643279; peopleFloats = new FloatRange(0.2f, 0.8f); PeopleDraw(PeopleInside(window), true); }),
            () => PeopleBill(tailor, 4).hpRange is var range && Mathf.Abs(range.min - 0.2f) < 0.001f && Mathf.Abs(range.max - 0.8f) < 0.001f);
        yield return PeopleKept("Bill_Production.qualityRange",
            () => PeopleInBill(tailor, 4, window => { peopleRange = 1098906561; peopleQualities = new QualityRange(QualityCategory.Good, QualityCategory.Masterwork); PeopleDraw(PeopleInside(window), true); }),
            () => PeopleBill(tailor, 4).qualityRange is { min: QualityCategory.Good, max: QualityCategory.Masterwork });
        yield return PeopleKept("Bill_Production.paused", () => PeoplePress("Unpause".Translate(), () => PeopleBill(tailor, 5).DoStatusLineInterface(new Rect(0f, 0f, 300f, 60f))), () => !PeopleBill(tailor, 5).paused);

        yield return PeopleKept("Bill.style + Bill.globalStyle + Bill.graphicIndexOverride",
            () => PeopleStyle(PeopleBill(sculptor, 0), label => label.StartsWith("UseGlobalStyle".Translate(), StringComparison.Ordinal), "Dialog_BillConfig+<>c__DisplayClass22_3.<DoWindowContents>b__13"),
            () => PeopleBill(sculptor, 0) is { globalStyle: false, style: not null, graphicIndexOverride: not null });
        // From a numbered look back to the plain one: the number has to go too.
        yield return PeopleKept("Bill.style + Bill.graphicIndexOverride",
            () => { var bill = PeopleBill(sculptor, 1); string now = bill.style.Category.LabelCap + " " + (bill.graphicIndexOverride!.Value + 1); PeopleStyle(bill, label => label == now, "Dialog_BillConfig.<DoWindowContents>b__22_11"); },
            () => PeopleBill(sculptor, 1) is { globalStyle: false, style: null, graphicIndexOverride: null });

        // ---- no button of the game leads here except inside other orders: only the way to the host and back is looked at

        void Wait(string mark) { var job = JobMaker.MakeJob(JobDefOf.Wait_MaintainPosture); job.expiryInterval = 5000; Marked<Pawn>(mark).jobs.StartJob(job, JobCondition.InterruptForced); }
        bool Waits(string mark) => Marked<Pawn>(mark).CurJob is { expiryInterval: 5000 } job && job.def == JobDefOf.Wait_MaintainPosture;
        yield return PeopleOnce("Verse.AI.Pawn_JobTracker::StartJob", () => Wait("people-idler1"), () => Waits("people-idler1"));
        yield return PeopleSteps("Verse.AI.Pawn_JobTracker::EndCurrentJob", 10f, () => !Waits("people-idler2"),
            (() => true, () => Wait("people-idler2")),
            (() => Waits("people-idler2"), () => Marked<Pawn>("people-idler2").jobs.EndCurrentJob(JobCondition.InterruptForced)));
    }
}
