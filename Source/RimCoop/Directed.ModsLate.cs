using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop;

/// <summary>
/// Orders of other mods that come too late: somebody else has just done the same. So that it does not depend on who is faster,
/// the guest is given back by hand what it saw a moment before. What has to be so on the host is in Lists/conditions.tsv.
/// </summary>
internal static partial class Directed
{
    const string ModsLateAid = "AriandelLibrary.RoyalTitlePermitWorker_DropResources_Custom", ModsLateLetter = "OberoniaAurea.ChoiceLetter_ScienceDepartmentFriendly",
        ModsLatePlans = "DubsMintMenus.MainTabWindow_MintResearch+MysterBox", ModsLateTecs = "PLAMilira.Dialog_PLAMilira_TECUP_Window";

    static RoyalTitlePermitDef ModsLatePermit => DefDatabase<RoyalTitlePermitDef>.GetNamed("Milira_ImperiumPermit_DropSilver");
    static Faction ModsLateGiver => Find.FactionManager.FirstFactionOfDef(ModsLatePermit.faction) ?? throw new Exception("there is no " + ModsLatePermit.faction);
    static FactionPermit ModsLateUse => Marked<Pawn>("late noble").royalty.GetPermit(ModsLatePermit, ModsLateGiver) ?? throw new Exception("the noble has no permit");
    static void ModsLateCall()
    {
        var noble = Marked<Pawn>("late noble"); var worker = (RoyalTitlePermitWorker_Targeted)ModsLatePermit.Worker;
        ModDo(worker, "BeginCallResourcesCustom", noble, ModsLateGiver, map, true); Find.Targeter.StopTargeting(); worker.OrderForceTarget(noble.Position);
    }

    static List<ResearchProjectDef> ModsLateRow => (List<ResearchProjectDef>)ModGet(ModType("DubsMintMenus.HarmonyPatches+Patch_FinishProject"), "TargetProjectQueue")!;
    static ResearchProjectDef? ModsLateNow => ModGet(ModType("DubsMintMenus.HarmonyPatches+Patch_FinishProject"), "TargetProject") as ResearchProjectDef ?? Find.ResearchManager.GetProject();
    /// <summary>Three that can be begun, the same ones in both games.</summary>
    static List<ResearchProjectDef> ModsLateProjects() => DefDatabase<ResearchProjectDef>.AllDefsListForReading.Where(p => p.CanStartNow && p.knowledgeCategory == null).OrderBy(p => p.defName, StringComparer.Ordinal).Take(3).ToList();

    /// <summary>The small cross at what is being worked on: the page sets both to nothing itself and asks for the next one.</summary>
    static void ModsLateCross()
    {
        Orders.SetByHand(Find.ResearchManager, AccessTools.Field(typeof(ResearchManager), "currentProj"), null); Orders.SetByHand(null, AccessTools.Field(ModType("DubsMintMenus.HarmonyPatches+Patch_FinishProject"), "TargetProject"), null);
        ModDo(ModType(ModsLatePlans), "RollQueue");
    }

    const string ModsLateMarks = "UsefulMarks.PawnLabelCustomColors_WorldComponent", ModsLatePage = "UsefulMarks.Dialog_EditMarkers", ModsLateBench = "Rimatomics.Building_RimatomicsResearchBench";
    static object ModsLateHolder => ModGet(ModType(ModsLateMarks), "instance")!;
    static List<string> ModsLateNames => ((IEnumerable)ModGet(ModsLateHolder, "UserMarkers")!).Cast<object>().Select(m => ModGet<string>(m, "description")).ToList();
    static List<int> ModsLateChosen => (List<int>)ModGet(ModType(ModsLatePage), "MultiSelected")!;
    static string ModsLateTyped => ModGet<string>(ModType(ModsLatePage), "editBuffer");
    static void ModsLateChoose(int mark) { ModsLateChosen.Clear(); ModsLateChosen.Add(mark); ModSet(ModType(ModsLatePage), "editBuffer", ModsLateNames[mark]); }
    static HashSet<int> ModsLateGiven(string pawn) => ((IDictionary)ModGet(ModsLateHolder, "UserAssignedMarkers")!)[Marked<Pawn>(pawn)] as HashSet<int> ?? new();
    static object ModsLateCondition(int mark) => ((IList)ModGet(((IList)ModGet(ModsLateHolder, "UserMarkers")!)[mark]!, "conditions")!)[0]!;
    static List<int> ModsLateTicks(int mark) => (List<int>)ModGet(ModsLateCondition(mark), "Toggled")!;
    static void ModsLateConditionOf(int mark, string kind)
    {
        int place = ((IEnumerable)ModGet(ModType("UsefulMarks.Assets"), "markerConditionNodeTypes")!).Cast<(Type Kind, string)>().ToList().FindIndex(t => t.Kind == ModType("UsefulMarks." + kind));
        ModDo(ModsLateHolder, "MarkerClearConditions", mark); ModDo(ModsLateHolder, "SetMarkerCondition", mark, 0, place);
    }
    static FloatMenu? ModsLateMenu => Find.WindowStack.Windows.OfType<FloatMenu>().FirstOrDefault(w => w.GetType().Name == "FloatMenuToggleable");
    static List<Def> ModsLateReactor() => GenDefDatabase.GetAllDefsInDatabaseForDef(ModType("Rimatomics.RimatomicResearchDef")).Where(d => !(bool)ModDo(d, "get_IsFinished")!).OrderBy(d => d.defName, StringComparer.Ordinal).Take(2).ToList();
    static object? ModsLateWork => ModGet(Marked<Building>("late bench"), "currentProj");

    static Def ModsLateTec(Func<int, bool> costs) => GenDefDatabase.GetAllDefsInDatabaseForDef(ModType("PLAMilira.PLAMiliraFactionTecDef"))
        .First(d => costs(ModGet<int>(d, "reinforcements")) && ModGet<int>(d, "threatPoints") <= ModGet<int>(ModsMiliraChurch, "ThreatPoints") && !ModsLateHas(d));
    static bool ModsLateHas(Def tec) => (bool)ModDo(ModGet(ModType("PLAMilira.PLAMilira_Tech_Handler"), "Instance")!, "IsTechUnlocked", ModGet<string>(tec, "techName"))!;

    static ChoiceLetter? ModsLateFind(string label) => Find.LetterStack.LettersListForReading.OfType<ChoiceLetter>().FirstOrDefault(l => l.Label.ToString() == label);

    static void ModsLatePrepare()
    {
        void Say(string label) => LettersSend<ChoiceLetter>(DefDatabase<LetterDef>.GetNamed("OARK_ScienceDepartmentFriendlyLetter"), label, null, l => ModDo(l, "InitLetter"));
        Setup("late noble", () =>
        {
            var noble = LettersAble("late noble"); noble.royalty.SetTitle(ModsLateGiver, ModsLatePermit.minTitle, grantRewards: false, sendLetter: false); noble.royalty.AddPermit(ModsLatePermit, ModsLateGiver);
            map.roofGrid.SetRoof(noble.Position, null);
        });
        Setup("late letters", () => { Say("Late one"); Say("Late two"); });
        Setup("late points", () => { ModDo(ModsMiliraChurch, "AdjustReinforcements", 1 - ModGet<int>(ModsMiliraChurch, "Reinforcements"), false); ModDo(ModsMiliraChurch, "AdjustThreatPoints", 2000, false); });
        Setup("late research", () => { var three = ModsLateProjects(); Find.ResearchManager.SetCurrentProject(three[0]); ModsLateRow.Clear(); ModsLateRow.Add(three[1]); ModsLateRow.Add(three[2]); });
        Setup("late barriers", () =>
        {
            for (int i = 0; i < 3; i++) { var barrier = Build("VFES_ConcealedBarrier", "late barrier " + i); GenSpawn.Spawn(ThingMaker.MakeThing(ThingDef.Named("VanometricPowerCell")), GenAdj.CellsAdjacent8Way(barrier).First(), map).SetFaction(Faction.OfPlayer); }
        });
        Setup("late areas", () => { foreach (string who in new[] { "late here", "late there" }) LettersAble(who).playerSettings.AreaRestrictionInPawnCurrentMap = map.areaManager.Home; });
        Setup("late marks", () => { ModDo(ModsLateHolder, "EnsureHasAnyMarkerSettings"); while (ModsLateNames.Count < 4) ModDo(ModsLateHolder, "CreateNewMarker"); for (int i = 0; i < 4; i++) ModDo(ModsLateHolder, "SetMarkerDescription", i, "mark " + i); ModsLateConditionOf(2, "MarkerConditionImplant"); ModDo(ModsLateHolder, "ToggleMarkerConditionParam", 2, 0, 0); ModsLateConditionOf(3, "MarkerConditionTrait"); ModsLateChosen.Clear(); });
        HostDoes("late frame", _ => ModDo(ModsLateHolder, "ToggleAssign", Marked<Pawn>("late there"), 2));
        HostDoes("late faction", _ => { ModsLateConditionOf(3, "MarkerConditionFaction"); ModDo(ModsLateHolder, "ToggleMarkerConditionParam", 3, 0, 0); });
        HostDoes("late faction unknown", _ => { var known = (IList)ModGet(ModType("UsefulMarks.MarkerConditionFaction"), "trackableFactions")!; known.RemoveAt(known.Count - 1); });
        HostDoes("late condition gone", _ => ModDo(ModsLateHolder, "SetMarkerCondition", 3, 0, -1));
        Setup("late reactor", () => { Build("NuclearResearchBench", "late bench"); foreach (var project in ModsLateReactor()) ModSet(project, "price", 0); });
        HostDoes("late mark", _ => { ModDo(ModsLateHolder, "CreateNewMarker"); ModsLateChoose(2); });
        HostDoes("late marks right", _ =>
        {
            if (!ModsLateChosen.SequenceEqual(new[] { 1 }) || ModsLateTyped != "by a guest" || ModsLateNames[1] != "by a guest") throw new Exception($"the host has chosen {string.Join(", ", ModsLateChosen)}, its box says '{ModsLateTyped}', the marks are {string.Join(", ", ModsLateNames)}");
            Mark(Build("Heater", "late lamp"), "late marks right");
        });
        HostDoes("late rest", _ => ModSet(Marked<Building>("late bench"), "currentProj", null));
        // From here on the guest counts as somebody else, and then as itself again.
        HostDoes("late other", _ => OnceOnly.As = 1);
        HostDoes("late self", _ => OnceOnly.As = 0);
        HostDoes("late other closes", _ => { OnceOnly.As = 1; ModDo(ModType(ModsLatePlans), "NullOff"); });
        HostDoes("late plan", _ => { OnceOnly.As = 0; var three = ModsLateProjects(); ModsLateRow.Clear(); ModsLateRow.Add(three[1]); Find.ResearchManager.SetCurrentProject(three[0]); });
        HostDoes("late answer", _ => ModDo(ModsLateFind("Late two") ?? throw new Exception("the host has no such letter"), "Result_IV"));
        HostDoes("late roll", _ => { ModDo(ModType(ModsLatePlans), "NullOff"); ModDo(ModType(ModsLatePlans), "RollQueue"); });
        HostDoes("late points right", _ => { int left = ModGet<int>(ModsMiliraChurch, "Reinforcements"); if (left != 1) throw new Exception($"{left} points are left, not 1"); Mark(Build("Heater", "late heater"), "late points right"); });
    }

    static IEnumerable<Case> ModsLateCases()
    {
        // ---- help that a title gives

        yield return PeopleOnce(ModsLateAid + "::OrderForceTarget", () => { if (ModsLateUse.LastUsedTick >= 0) throw new Exception("it is used already"); ModsLateCall(); }, () => ModsLateUse.LastUsedTick >= 0, 8f);
        yield return PeopleSteps("refused: " + ModsLateAid + "::OrderForceTarget", 8f, () => refused.Count > 0, (() => true, () =>
        {
            var permit = ModsLateUse; int used = permit.LastUsedTick; if (used < 0) throw new Exception("it is not used yet");
            ModSet(permit, "lastUsedTick", -1); try { ModsLateCall(); } finally { ModSet(permit, "lastUsedTick", used); }
        }));

        // The page with the free help was opened before, and this game has long heard that it is gone.
        yield return PeopleSteps("refused: " + ModsLateAid + "::OrderForceTarget", 8f, () => refused.Count > 0, (() => true, () => { if (ModsLateUse.LastUsedTick < 0) throw new Exception("it is not used yet"); ModsLateCall(); }));

        // ---- one click for several things, and two clicks for different ones

        // The first of the three orders does it for all, and then there is nothing left to press for the others.
        yield return PeopleOnce("VFESecurity.CompConcealed::<CompGetGizmosExtra>b__19_4",
            () =>
            {
                var three = Enumerable.Range(0, 3).Select(i => Marked<Thing>("late barrier " + i)).ToList(); Select(three.ToArray<object>());
                foreach (var button in three.Select(t => Gizmos(t).First(g => ActionOf(g)?.Method.Name == "<CompGetGizmosExtra>b__19_4")).ToList()) { if (button.Disabled) throw new Exception("disabled: " + button.disabledReason); button.ProcessInput(new Event { type = EventType.Used }); }
            },
            () => Enumerable.Range(0, 3).All(i => ModComp(Marked<Thing>("late barrier " + i), "VFESecurity.CompConcealed") is var part && (ModGet<bool>(part, "submerged") || ModGet<int>(part, "transitionTicks") > 0)), 8f);

        const string free = "RimHUD.Interface.Hud.Models.Selectors.AreaSelector+<>c"; float began = 0;
        void Free(string who) { Select(Marked<Pawn>(who)); ModDo(ModGet(ModType(free), "<>9")!, "<DrawFloatMenu>b__13_0"); began = Time.realtimeSinceStartup; }
        static bool Fenced(string who) => Marked<Pawn>(who).playerSettings.AreaRestrictionInPawnCurrentMap != null;
        yield return PeopleSteps(free + "::<DrawFloatMenu>b__13_0", 8f, () => !Fenced("late here") && !Fenced("late there"),
            (() => true, () => { if (!Fenced("late here") || !Fenced("late there")) throw new Exception("joined without an area"); Free("late here"); Meanwhile("late other"); }),
            (() => Time.realtimeSinceStartup > began + 0.2f, () => { Free("late there"); Meanwhile("late self"); }));

        // The first one waits for what has been made. The second gets the same, not nothing.
        const string found = "VEF.Factions.NewFactionSpawningUtility"; Faction? one = null, two = null; FactionDef kind = null!; List<string>? names = null;
        Faction? Ask() { began = Time.realtimeSinceStartup; return ModDo(ModType(found), "SpawnWithoutSettlements", kind) as Faction; }
        yield return PeopleSteps(found + "::SpawnWithoutSettlements", 10f, () => one != null && one == two && Find.FactionManager.AllFactions.Count(f => f.def == kind) == 1
                && one.ideos?.PrimaryIdeo != null && Find.FactionManager.AllFactionsListForReading.All(f => f == one || f.RelationWith(one, allowNull: true) != null && one.RelationWith(f, allowNull: true) != null),
            (() => true, () =>
            {
                kind = DefDatabase<FactionDef>.AllDefsListForReading.Where(d => !d.isPlayer && d.humanlikeFaction && !d.hidden && d.fixedName == null && !Find.FactionManager.AllFactions.Any(f => f.def == d)).OrderBy(d => d.defName, StringComparer.Ordinal).First();
                one = Ask() ?? throw new Exception("no faction of the kind " + kind); Meanwhile("late other"); began = Time.realtimeSinceStartup;
            }),
            (() => Time.realtimeSinceStartup > began + 0.2f, () => { two = Ask(); Meanwhile("late self"); if (two == null) throw new Exception("the second one gets nothing"); }));

        // Once more, when it has long been there and this game knows that too.
        yield return PeopleSteps("refused: " + found + "::SpawnWithoutSettlements", 8f, () => refused.Count > 0 && Find.FactionManager.AllFactions.Count(f => f.def == kind) == 1, (() => Time.realtimeSinceStartup > began + 1f, () => Ask()));

        // ---- marks that go by their place in a list, while somebody else puts one in front

        yield return PeopleSteps("host: a mark in front of the others", 20f, () => names != null && (stuck = $"{names.Count} marks were there, now {ModsLateNames.Count}, chosen {string.Join(", ", ModsLateChosen)}, the box says '{ModsLateTyped}', in front {string.Join(", ", ModsLateNames.Take(4))}, open {string.Join(", ", Find.WindowStack.Windows.Select(w => w.GetType().Name))}") != null && ModsLateNames.Count == names.Count + 1 && ModsLateChosen.SequenceEqual(new[] { 2 }) && ModsLateTyped == "mark 1" && ModsLateNames[2] == "mark 1" && !Find.WindowStack.Windows.OfType<FloatMenuGrid>().Any(),
            (() => true, () =>
            {
                names = ModsLateNames; ModsLateChoose(1); ModDo(ModType("UsefulMarks.Patch_MainTabWindow_Inspect_DoInspectPaneButtons"), "SetupFloatMarkersMenu", Marked<Pawn>("late here"));
                if (!Find.WindowStack.Windows.OfType<FloatMenuGrid>().Any()) throw new Exception("there is no menu"); Meanwhile("late mark");
            }));
        // The host has chosen the same mark. Its page must not write the old name back, and has to follow when one goes.
        yield return PeopleSteps($"{ModsLateMarks}::SetMarkerDescription + {ModsLateMarks}::RemoveMarker", 10f, () => Exists("late marks right") && ModsLateNames[1] == "by a guest",
            (() => true, () => { ModDo(ModsLateHolder, "SetMarkerDescription", 2, "by a guest"); ModDo(ModsLateHolder, "RemoveMarker", 0); began = Time.realtimeSinceStartup; }),
            (() => Time.realtimeSinceStartup > began + 1f, () => Meanwhile("late marks right")));
        // The menu of a mark was open too long for it to be closed: the number of marks is another one by now.
        yield return PeopleSteps($"refused: {ModsLateMarks}::ToggleAssign", 8f, () => refused.Count > 0 && !(bool)ModDo(ModsLateHolder, "IsUserAssigned", 1, Marked<Pawn>("late there"))!, (() => true, () =>
        {
            var marks = (IList)ModGet(ModsLateHolder, "UserMarkers")!; var one = marks[0]; marks.Insert(0, one);
            try { ModDo(ModsLateHolder, "ToggleAssign", Marked<Pawn>("late there"), 1); } finally { marks.RemoveAt(0); }
        }));

        // What was refused for one player, because of what that one still saw, does not stand for the other.
        yield return PeopleSteps($"refused: {ModsLateMarks}::ToggleAssign", 8f, () => Time.realtimeSinceStartup > began + 1.5f && refused.Count > 0 && (bool)ModDo(ModsLateHolder, "IsUserAssigned", 1, Marked<Pawn>("late here"))!,
            (() => true, () =>
            {
                var marks = (IList)ModGet(ModsLateHolder, "UserMarkers")!; var one = marks[0]; marks.Insert(0, one);
                try { ModDo(ModsLateHolder, "ToggleAssign", Marked<Pawn>("late here"), 1); } finally { marks.RemoveAt(0); }
                Meanwhile("late other"); began = Time.realtimeSinceStartup;
            }),
            // The other player has not done it in his own picture yet.
            (() => Time.realtimeSinceStartup > began + 0.2f, () => { ModsLateGiven("late here").Remove(1); ModDo(ModsLateHolder, "ToggleAssign", Marked<Pawn>("late here"), 1); Meanwhile("late self"); began = Time.realtimeSinceStartup; }));
        // Two marks with the same picture have changed places, and this player does not know it yet.
        yield return PeopleSteps($"refused: {ModsLateMarks}::ToggleAssign", 8f, () => refused.Count > 0 && Time.realtimeSinceStartup > began + 1.5f && ModsLateGiven("late there").Count == 0, (() => true, () =>
        {
            var marks = (IList)ModGet(ModsLateHolder, "UserMarkers")!; string Said(int i, string of) => (string)ModGet(marks[i]!, of)!;
            var (a, b) = Enumerable.Range(0, marks.Count).SelectMany(i => Enumerable.Range(i + 1, marks.Count - i - 1).Select(j => (i, j))).FirstOrDefault(p => Said(p.i, "iconName") == Said(p.j, "iconName") && Said(p.i, "description") != Said(p.j, "description"));
            if (a == b) throw new Exception("all have different pictures: " + string.Join(", ", Enumerable.Range(0, marks.Count).Select(i => Said(i, "iconName") + " " + Said(i, "description"))));
            if (ModsLateGiven("late there").Count != 0) throw new Exception("it has a mark");
            void Swap() { var one = marks[a]; marks[a] = marks[b]; marks[b] = one; } Swap(); try { ModDo(ModsLateHolder, "ToggleAssign", Marked<Pawn>("late there"), a); } finally { Swap(); } began = Time.realtimeSinceStartup;
        }));
        // It has the mark already, but this player has not seen that. The click wants it on, not off.
        yield return PeopleSteps(ModsLateMarks + "::ToggleAssign", 8f, () => Time.realtimeSinceStartup > began + 1.5f && refused.Count == 0 && ModsLateGiven("late here").Contains(1),
            (() => true, () => began = Time.realtimeSinceStartup), (() => true, () => { if (!ModsLateGiven("late here").Remove(1)) throw new Exception("it has no mark"); ModDo(ModsLateHolder, "ToggleAssign", Marked<Pawn>("late here"), 1); began = Time.realtimeSinceStartup; }));
        // The menu of a pawn is open while somebody else gives it a mark: the frame has to come.
        yield return PeopleSteps("host: a mark is given while the menu is open", 20f, () => ModsLateGiven("late there").Contains(2) && Find.WindowStack.Windows.OfType<FloatMenuGrid>().FirstOrDefault() is { } open && ModGet<bool>(open.options.Where(o => o.GetType().Name == "FloatMenuGridOptionMarker").ElementAt(2), "alreadyAssigned"),
            (() => true, () => { ModDo(ModType("UsefulMarks.Patch_MainTabWindow_Inspect_DoInspectPaneButtons"), "SetupFloatMarkersMenu", Marked<Pawn>("late there")); Meanwhile("late frame"); }));

        // ---- a menu with ticks that stays open, and entries that are sorted by what they are called

        FloatMenu? ticks = null; bool Ticked(int entry) => ticks != null && ModGet<bool>(ticks.options[entry], "Selected");
        yield return PeopleSteps(ModsLateMarks + "::ToggleMarkerConditionParam", 8f, () => Time.realtimeSinceStartup > began + 1.5f && ModsLateMenu == ticks && Ticked(0) && !Ticked(1) && ModsLateTicks(3).SequenceEqual(new[] { 0 }), (() => true, () =>
        {
            ModsLateChoose(3); ModDo(ModsLateCondition(3), "OpenFloatMenuToggleable", 3, 0); ticks = ModsLateMenu ?? throw new Exception("there is no menu"); ticks.options[0].action(); began = Time.realtimeSinceStartup;
        }));
        // This player's game has another language, and with it another order: the third here is the fourth of the host.
        yield return PeopleSteps(ModsLateMarks + "::ToggleMarkerConditionParam", 8f, () => Time.realtimeSinceStartup > began + 1.5f && ModsLateTicks(3).OrderBy(i => i).SequenceEqual(new[] { 0, 3 }) && Ticked(3) && !Ticked(2), (() => true, () =>
        {
            var traits = (IList)ModGet(ModType("UsefulMarks.MarkerConditionTrait"), "trackableTraits")!; void Swap() { var one = traits[2]; traits[2] = traits[3]; traits[3] = one; }
            Swap(); try { ticks!.options[2].action(); } finally { Swap(); } began = Time.realtimeSinceStartup;
        }));
        yield return PeopleSteps("host: the condition goes away while its menu is open", 20f, () => ModsLateMenu == null && ((IList)ModGet(((IList)ModGet(ModsLateHolder, "UserMarkers")!)[3]!, "conditions")!).Count == 0, (() => true, () =>
        {
            ModsLateChoose(3); ModDo(ModsLateCondition(3), "OpenFloatMenuToggleable", 3, 0); if (ModsLateMenu == null) throw new Exception("there is no menu"); Meanwhile("late condition gone");
        }));
        // Two factions of one kind in the list of this game, which is worked out only while nothing is being loaded.
        yield return PeopleSteps("host: a mark for a faction", 20f, () => ((IList)ModGet(ModsLateHolder, "UserMarkers")!)[3] is { } mark && ((IList)ModGet(mark, "conditions")!).Count == 1 && ModsLateCondition(3) is { } of && of.GetType().Name == "MarkerConditionFaction"
                && ((List<FactionDef>)ModGet(of, "Tracking")!).SequenceEqual(new[] { Find.FactionManager.AllFactions.First(f => !f.IsPlayer).def }),
            (() => true, () => { var known = (List<FactionDef>)ModGet(ModType("UsefulMarks.MarkerConditionFaction"), "trackableFactions")!; var kind = Find.FactionManager.AllFactions.First(f => !f.IsPlayer).def; known.Clear(); known.Add(kind); known.Add(kind); Meanwhile("late faction"); }));
        // The host's list is older than a faction that this player can choose.
        FactionDef newest = null!;
        yield return PeopleSteps("RimCoop.Commands::Rehearse + " + ModsLateMarks + "::ToggleMarkerConditionParam", 10f, () => newest != null && Time.realtimeSinceStartup > began + 1.5f && refused.Count == 0 && ((List<FactionDef>)ModGet(ModsLateCondition(3), "Tracking")!).Contains(newest),
            (() => true, () => { Meanwhile("late faction unknown"); began = Time.realtimeSinceStartup; }),
            (() => Time.realtimeSinceStartup > began + 1f, () =>
            {
                var known = (List<FactionDef>)ModGet(ModType("UsefulMarks.MarkerConditionFaction"), "trackableFactions")!; newest = known[^1]; ModDo(ModsLateHolder, "ToggleMarkerConditionParam", 3, 0, known.Count - 1); began = Time.realtimeSinceStartup;
            }));
        // Twice before the box has changed: the second click asks for what is so already.
        int all = 0;
        yield return PeopleSteps(ModsLateMarks + "::SetMarkerConditionInverted", 8f, () => Time.realtimeSinceStartup > began + 1.5f && ModGet<bool>(ModsLateCondition(2), "Inverted") && !ModsLateTicks(2).Contains(0) && ModsLateTicks(2).Count == all - 1,
            (() => true, () => { all = ((List<string>)ModDo(ModsLateCondition(2), "Params")!).Count; if (!ModsLateTicks(2).SequenceEqual(new[] { 0 })) throw new Exception("the first is not chosen"); ModDo(ModsLateHolder, "SetMarkerConditionInverted", 2, 0, true); began = Time.realtimeSinceStartup; }),
            (() => Time.realtimeSinceStartup > began + 0.03f, () => { ModDo(ModsLateHolder, "SetMarkerConditionInverted", 2, 0, true); began = Time.realtimeSinceStartup; }));
        // One player wants a new one, and another wants three at the same moment: the first two are one wish.
        yield return PeopleSteps(ModsLateMarks + "::CreateNewMarker", 10f, () => Time.realtimeSinceStartup > began + 2f && ModsLateNames.Count == names!.Count + 3,
            (() => true, () => { names = ModsLateNames; ModDo(ModsLateHolder, "CreateNewMarker"); Meanwhile("late other"); began = Time.realtimeSinceStartup; }),
            (() => Time.realtimeSinceStartup > began + 0.2f, () => { for (int i = 0; i < 3; i++) ModDo(ModsLateHolder, "CreateNewMarker"); Meanwhile("late self"); began = Time.realtimeSinceStartup; }));

        // ---- what a bench is working on

        Def first = null!, second = null!; void Work(Def? project) { ModDo(Marked<Building>("late bench"), "SetProject", project); began = Time.realtimeSinceStartup; }
        yield return PeopleSteps(ModsLateBench + "::SetProject", 10f, () => Time.realtimeSinceStartup > began + 1.5f && ModsLateWork == second,
            (() => true, () => { first = ModsLateReactor()[0]; second = ModsLateReactor()[1]; Work(first); }), (() => Time.realtimeSinceStartup > began + 0.03f, () => Work(second)));
        // Somebody else has chosen the second one, and this player saw the first.
        yield return PeopleSteps($"refused: {ModsLateBench}::SetProject", 8f, () => refused.Count > 0 && ModsLateWork == second, (() => true, () => { ModSet(Marked<Building>("late bench"), "currentProj", first); Work(null); }));
        // It rests by now, so whatever this player wants is welcome.
        yield return PeopleSteps(ModsLateBench + "::SetProject", 10f, () => Time.realtimeSinceStartup > began + 1.5f && ModsLateWork == first,
            (() => true, () => Meanwhile("late rest")), (() => ModsLateWork == null, () => { ModSet(Marked<Building>("late bench"), "currentProj", second); Work(first); }));

        // This player saw it at rest, but somebody has given it something to do. Only the same is no contradiction.
        yield return PeopleSteps($"refused: {ModsLateBench}::SetProject", 8f, () => refused.Count > 0 && ModsLateWork == first, (() => true, () => { ModSet(Marked<Building>("late bench"), "currentProj", null); Work(second); }));
        yield return PeopleSteps(ModsLateBench + "::SetProject", 8f, () => Time.realtimeSinceStartup > began + 1.5f && refused.Count == 0 && ModsLateWork == first, (() => true, () => { ModSet(Marked<Building>("late bench"), "currentProj", null); Work(first); }));

        // ---- the answer to a letter

        yield return PeopleOnce(ModsLateLetter + "::Result_III", () => ModDo(ModsLateFind("Late one") ?? throw new Exception("there is no such letter"), "Result_III"), () => ModsLateFind("Late one") == null, 8f);
        ChoiceLetter? late = null;
        yield return PeopleSteps("refused: " + ModsLateLetter + "::Result_III", 10f, () => refused.Count > 0,
            (() => true, () => { late = ModsLateFind("Late two") ?? throw new Exception("there is no such letter"); Meanwhile("late answer"); }),
            (() => ModsLateFind("Late two") == null, () => { Find.LetterStack.letters.Add(late!); try { ModDo(late!, "Result_III"); } finally { Find.LetterStack.letters.Remove(late!); } }));

        // ---- the thing and its price in two orders

        Def tec = null!;
        yield return PeopleSteps($"refused: {ModsLateTecs}::UnlockTech + PLAMilira.PLAMilira_Faction_Handler::AdjustReinforcements", 12f, () => Exists("late points right") && !ModsLateHas(tec),
            (() => true, () =>
            {
                tec = ModsLateTec(c => c > 1); int cost = ModGet<int>(tec, "reinforcements"), had = ModGet<int>(ModsMiliraChurch, "Reinforcements"); if (had != 1) throw new Exception($"joined with {had} points");
                ModSet(ModsMiliraChurch, "reinforcements", cost);
                try { ModDo(ModType(ModsLateTecs), "UnlockTech", ModGet<string>(tec, "techName"), true); ModDo(ModsMiliraChurch, "AdjustReinforcements", -cost, true); } finally { ModSet(ModsMiliraChurch, "reinforcements", had); }
            }),
            (() => refused.Count > 0, () => Meanwhile("late points right")));

        // ---- a list that is addressed by its places

        var three = ModsLateProjects(); float at = float.MaxValue;
        yield return PeopleSteps("DubsMintMenus.MainTabWindow_MintResearch+MysterBox::OrderQueue", 8f, () => Time.realtimeSinceStartup > at + 1.5f && ModsLateRow.SequenceEqual(three.Skip(1)), (() => true, () =>
        {
            var row = ModsLateRow; if (!row.SequenceEqual(three.Skip(1))) throw new Exception("joined with " + string.Join(", ", row));
            row.Insert(0, three[0]); try { ModDo(ModType(ModsLatePlans), "OrderQueue", 0, 2); } finally { row.RemoveAt(0); }
            at = Time.realtimeSinceStartup;
        }));
        // The host has closed the first project, so the second has moved up. The guest closes the first as well: the second has to stay.
        yield return PeopleSteps($"{ModsLatePlans}::RollQueue", 14f, () => Time.realtimeSinceStartup > at + 2f && ModsLateNow == three[1] && ModsLateRow.SequenceEqual(three.Skip(2)),
            (() => true, () => { at = float.MaxValue; Meanwhile("late roll"); }),
            (() => ModsLateNow == three[1] && ModsLateRow.Count == 1, () =>
            {
                ModsLateRow.Insert(0, three[1]); try { ModsLateCross(); } finally { ModsLateRow.Remove(three[1]); }
                at = Time.realtimeSinceStartup;
            }));
        // What is being worked on is dragged to the end of the row, with the calls of the mod's own page: the next one moves up.
        yield return PeopleSteps($"{ModsLatePlans}::InsertQueue + {ModsLatePlans}::RollQueue", 14f, () => Time.realtimeSinceStartup > at + 1.5f && ModsLateNow == three[2] && ModsLateRow.SequenceEqual(three.Skip(1).Take(1)),
            (() => true, () => { ModDo(ModType(ModsLatePlans), "InsertQueue", 1, three[1]); ModDo(ModType(ModsLatePlans), "RollQueue"); at = Time.realtimeSinceStartup; }));
        // Two guests close what is worked on. The small cross sets it to nothing by hand each time, so the second "next one, please" is not one too many.
        yield return PeopleSteps($"{ModsLatePlans}::RollQueue", 14f, () => Time.realtimeSinceStartup > at + 2f && ModsLateNow == three[1] && ModsLateRow.Count == 0,
            (() => true, () => { ModsLateCross(); Meanwhile("late other closes"); at = Time.realtimeSinceStartup; }),
            (() => Time.realtimeSinceStartup > at + 0.2f, () =>
            {
                bool there = ModsLateRow.Contains(three[1]); if (!there) ModsLateRow.Insert(0, three[1]);
                try { ModDo(ModType(ModsLatePlans), "RollQueue"); } finally { if (!there) ModsLateRow.Remove(three[1]); }
                at = Time.realtimeSinceStartup;
            }));
        // Something is dragged to the first place, but by now something else is worked on there than this player saw.
        yield return PeopleSteps($"{ModsLatePlans}::InsertQueue + {ModsLatePlans}::NullOff + DubsMintMenus.MainTabWindow_MintResearch::NextResearchProject", 14f, () => Time.realtimeSinceStartup > at + 1.5f && ModsLateNow == three[2] && ModsLateRow.SequenceEqual(three.Take(2)),
            (() => true, () => { at = float.MaxValue; Meanwhile("late plan"); }),
            (() => ModsLateNow == three[0] && ModsLateRow.SequenceEqual(three.Skip(1).Take(1)), () =>
            {
                Find.ResearchManager.currentProj = three[1]; ModsLateRow.Clear();
                try { ModDo(ModType(ModsLatePlans), "InsertQueue", 0, three[1]); ModDo(ModType(ModsLatePlans), "NullOff"); ModDo(ModType(ModsLatePlans), "RemoveFromQueue", three[2]); ModDo(ModType("DubsMintMenus.MainTabWindow_MintResearch"), "NextResearchProject", three[2]); }
                finally { Find.ResearchManager.currentProj = three[0]; ModsLateRow.Add(three[1]); }
                at = Time.realtimeSinceStartup;
            }));
    }
}
