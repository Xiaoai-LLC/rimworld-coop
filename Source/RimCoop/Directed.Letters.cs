using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace RimCoop;

/// <summary>
/// Letters with answers, talks with factions, names, the bestowing ceremony, monuments, permits, roles and
/// reform of the ideoligion, growing up, quests.
/// </summary>
internal static partial class Directed
{
    // ---- both sides

    const string LettersChanged = "Directed Reform";
    static int lettersSeeds;
    static int LettersSeeds() => Faction.OfPlayer.ideos.PrimaryIdeo.PreceptsListForReading.Count(p => p.randomSeed % 5_000_000 == 1_234_567);

    static string LettersSignal(Quest quest, string name) => $"Quest{quest.id}.{name}";
    static Quest LettersQuest(string name) => Find.QuestManager.QuestsListForReading.Find(q => q.name == name) ?? throw new Exception($"there is no quest '{name}'");
    static bool LettersOver(string quest) => LettersQuest(quest).State == QuestState.EndedSuccess;

    /// <summary>The same factions in the same order for both, whatever their goodwill is by now: they send traders and soldiers.</summary>
    static List<Faction> LettersAllies()
    {
        var all = Find.FactionManager.AllFactionsListForReading.Where(f => !f.IsPlayer && !f.Hidden && !f.temporary && !f.defeated && !f.def.permanentEnemy && f != Faction.OfEmpire && f.leader != null
            && f.def.canRequestTraders && f.def.canRequestMilitaryAid && f.def.techLevel >= TechLevel.Industrial && f.def.caravanTraderKinds.Any(t => t.requestable)).OrderBy(f => f.loadID).ToList();
        return all.Count > 0 ? all : throw new Exception("no faction can be an ally");
    }

    static Precept_Role LettersRole(bool several)
    {
        var roles = Faction.OfPlayer.ideos.PrimaryIdeo.RolesListForReading;
        return several ? roles.OfType<Precept_RoleMulti>().First() : roles.OfType<Precept_RoleSingle>().First(r => r.def.leaderRole);
    }

    // ---- host

    /// <summary>A quest that does nothing but end when the signal "end" comes. With it the guest sees that an answer has arrived.</summary>
    static Quest LettersNewQuest(string name, bool accepted = true, string end = "end", Func<Quest, IEnumerable<QuestPart>>? more = null)
    {
        var quest = Quest.MakeRaw(); quest.root = QuestScriptDefOf.DelayedRewardDropPods; quest.name = name; quest.description = "What the quest says.";
        quest.AddPart(new QuestPart_QuestEnd { inSignal = LettersSignal(quest, end), outcome = QuestEndOutcome.Success });
        if (more != null) foreach (var part in more(quest)) quest.AddPart(part);
        if (accepted) quest.SetInitiallyAccepted();
        Find.QuestManager.Add(quest);
        return quest;
    }

    static T LettersSend<T>(LetterDef def, string label, Quest? quest, Action<T> fill) where T : ChoiceLetter
    {
        var letter = (T)LetterMaker.MakeLetter(label, "What the letter says.", def, quest: quest); fill(letter);
        if (!letter.CanShowInLetterStack) throw new Exception($"the letter '{label}' cannot be shown");
        Find.LetterStack.ReceiveLetter(letter);
        return letter;
    }

    static Pawn LettersFind(string mark, Func<Pawn, bool> fits)
    {
        for (int i = 0; i < 80; i++)
        {
            var pawn = Colonist(); if (fits(pawn)) return Mark(Put(pawn), mark);
            Find.WorldPawns.PassToWorld(pawn, PawnDiscardDecideMode.Discard);
        }
        throw new Exception($"nobody is fit to be '{mark}'");
    }

    /// <summary>A colonist who can do everything, also talk.</summary>
    static Pawn LettersAble(string mark) => LettersFind(mark, p => p.CombinedDisabledWorkTags == WorkTags.None && !p.skills.GetSkill(SkillDefOf.Social).TotallyDisabled);

    static Pawn LettersNoble(string mark, string title)
    {
        var pawn = LettersAble(mark); pawn.royalty.SetTitle(Faction.OfEmpire, DefDatabase<RoyalTitleDef>.GetNamed(title), grantRewards: false, sendLetter: false);
        return pawn;
    }

    static RoyalTitlePermitDef LettersPermit => DefDatabase<RoyalTitlePermitDef>.GetNamed("SteelDrop");

    static void LettersBefriend(Faction faction)
    {
        faction.TryAffectGoodwillWith(Faction.OfPlayer, 200, canSendMessage: false, canSendHostilityLetter: false);
        if (faction.PlayerRelationKind != FactionRelationKind.Ally) throw new Exception($"{faction.Name} did not become an ally, goodwill {faction.PlayerGoodwill}");
    }

    static void LettersWall(ThingDef def, IntVec3 at) { var wall = ThingMaker.MakeThing(def, ThingDefOf.Steel); wall.SetFactionDirect(Faction.OfPlayer); GenSpawn.Spawn(wall, at, map); }

    /// <summary>Two walls without a material, so that the button asks for one.</summary>
    static void LettersMonument(string mark)
    {
        var marker = (MonumentMarker)Build("MonumentMarker", mark);
        marker.sketch.AddThing(ThingDefOf.Wall, new IntVec3(1, 0, 0), Rot4.North); marker.sketch.AddThing(ThingDefOf.Wall, new IntVec3(-1, 0, 0), Rot4.North);
    }

    /// <summary>
    /// Host only, and in no save: the colony ends when the guest asks for it, because nothing that the other
    /// cases need is left afterwards.
    /// </summary>
    sealed class LettersEnd : ISignalReceiver
    {
        internal const string Tag = "coop.letters.end";
        public void Notify_SignalReceived(Signal signal)
        {
            if (signal.tag != Tag) return;
            foreach (var pawn in PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive_OfPlayerFaction.ToList()) if (pawn.RaceProps.Humanlike && !pawn.Destroyed) pawn.Destroy();
            // The game waits for eight hours before it offers new people. The countdown is over already, so it sends no letter of its own.
            Find.GameEnder.gameEnding = true; Find.GameEnder.ticksToGameOver = -1;
            var letter = LetterMaker.MakeLetter("Directed game over", "What the letter says.", LetterDefOf.GameEnded); Find.LetterStack.ReceiveLetter(letter);
            letter.arrivalTick = Find.TickManager.TicksGame - GameEnder.NewWanderersDelay - 1;
        }
    }

    static void LettersPrepare()
    {
        // Buildings first, they need clean ground.
        Setup("silver", () =>
        {
            var beacon = Build("OrbitalTradeBeacon", "beacon");
            foreach (var cell in GenAdj.CellsAdjacent8Way(beacon).Take(6)) { var silver = ThingMaker.MakeThing(ThingDefOf.Silver); silver.stackCount = 500; GenSpawn.Spawn(silver, cell, map); }
        });
        Setup("prison", () =>
        {
            // The one who takes the prisoner must be able to walk there.
            var from = Near(map.Center); var door = IntVec3.Invalid; Building_Bed bed; CellRect rect;
            while (true)
            {
                bed = (Building_Bed)Build("Bed", "prison bed"); rect = bed.OccupiedRect().ExpandedBy(2);
                foreach (var side in Rot4.AllRotations)
                {
                    var cell = rect.GetCenterCellOnEdge(side); var outside = cell + side.FacingCell;
                    if (outside.InBounds(map) && outside.Standable(map) && map.reachability.CanReach(from, outside, PathEndMode.OnCell, TraverseParms.For(TraverseMode.NoPassClosedDoors))) door = cell;
                }
                if (door.IsValid) break;
                bed.Destroy();
            }
            foreach (var cell in rect.EdgeCells.ToList()) LettersWall(cell == door ? ThingDefOf.Door : ThingDefOf.Wall, cell);
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); bed.ForPrisoners = true;
            // A room asks whether it is a prison only when its shape changes; the game's button for the bed says so too.
            bed.GetRoom().Notify_RoomShapeChanged();
            if (!bed.Position.IsInPrisonCell(map)) throw new Exception("the cell is no prison");
        });
        Setup("monuments", () => { LettersMonument("monument to cancel"); LettersMonument("monument to plan"); LettersMonument("monument to plan in part"); });
        Setup("research", () => Find.ResearchManager.FinishProject(DefDatabase<ResearchProjectDef>.GetNamed("ShipBasics"), doCompletionDialog: false, doCompletionLetter: false));
        Setup("empire", () => LettersBefriend(Faction.OfEmpire));
        Setup("traders guild", () => LettersBefriend(Faction.OfTradersGuild ?? throw new Exception("there is no traders guild in this world")));
        Setup("allies", () => { foreach (var faction in LettersAllies()) Setup("ally " + faction.Name, () => LettersBefriend(faction)); });

        Setup("food", () => { for (int i = 0; i < 6; i++) { var meals = ThingMaker.MakeThing(ThingDefOf.MealSurvivalPack); meals.stackCount = 10; GenPlace.TryPlaceThing(meals, Near(map.Center), map, ThingPlaceMode.Near); } });
        Setup("negotiator", () => LettersAble("negotiator"));
        Setup("bystander", () => LettersAble("bystander"));

        Setup("ceremony", () =>
        {
            var at = Near(map.Center); var empire = Faction.OfEmpire;
            var bestower = PawnGenerator.GeneratePawn(PawnKindDefOf.Empire_Royal_Bestower, empire); bestower.inventory.innerContainer.TryAdd(ThingMaker.MakeThing(ThingDefOf.PsychicAmplifier));
            GenSpawn.Spawn(bestower, at, map); Mark(bestower, "bestower");
            // The first title needs no throne room.
            var target = LettersAble("honoured"); target.royalty.SetFavor(empire, 1, notifyOnFavorChanged: false); LettersAble("ceremony guest");
            var quest = LettersNewQuest("ceremony", end: "bestow.CeremonyFailed");
            var lord = LordMaker.MakeNewLord(empire, new LordJob_BestowingCeremony(bestower, target, at, at, null, LettersSignal(quest, "bestow.CeremonyFailed")), map, new[] { bestower });
            QuestUtility.AddQuestTag(ref lord.questTags, LettersSignal(quest, "bestow"));
            lord.GotoToil(lord.Graph.lordToils.OfType<LordToil_BestowingCeremony_Wait>().First());
        });

        // Letters.
        foreach (var answer in new[] { "accept", "capture", "reject" })
            Setup("creep joiner " + answer, () =>
            {
                var quest = LettersNewQuest("creep " + answer);
                string Signal(string which) => LettersSignal(quest, which == answer ? "end" : "wrong");
                LettersSend<ChoiceLetter_AcceptCreepJoiner>(LetterDefOf.AcceptCreepJoiner, "Directed creep " + answer, quest, l =>
                { l.signalAccept = Signal("accept"); l.signalCapture = Signal("capture"); l.signalReject = Signal("reject"); l.pawn = Marked<Pawn>("bystander"); l.speaker = Marked<Pawn>("negotiator"); });
            });
        Setup("joiner", () =>
        {
            var quest = LettersNewQuest("joiner");
            LettersSend<ChoiceLetter_AcceptJoiner>(LetterDefOf.AcceptJoiner, "Directed joiner", quest, l => { l.signalAccept = LettersSignal(quest, "end"); l.signalReject = LettersSignal(quest, "wrong"); l.overrideMap = map; });
        });
        foreach (bool accept in new[] { true, false })
            Setup("visitors", () =>
            {
                string name = accept ? "visitors in" : "visitors out"; var quest = LettersNewQuest(name);
                LettersSend<ChoiceLetter_AcceptVisitors>(LetterDefOf.AcceptVisitors, "Directed " + name, quest, l =>
                { l.pawns.Add(Marked<Pawn>("bystander")); l.acceptedSignal = LettersSignal(quest, accept ? "end" : "wrong"); l.rejectedSignal = LettersSignal(quest, accept ? "wrong" : "end"); });
            });
        Setup("choose pawn", () =>
        {
            var quest = LettersNewQuest("chosen");
            LettersSend<ChoiceLetter_ChoosePawn>(LetterDefOf.ChoosePawn, "Directed choice", quest, l => { l.pawns.Add(Marked<Pawn>("bystander")); l.pawns.Add(Marked<Pawn>("negotiator")); l.chosenPawnSignal = LettersSignal(quest, "end"); });
        });
        foreach (var fate in new[] { "stays", "is enslaved" })
            Setup("child " + fate, () =>
            {
                var child = Mark(Put(Colonist(DevelopmentalStage.Child, age: 3)), "child " + fate);
                var letter = (ChoiceLetter_BabyToChild)LetterMaker.MakeLetter("Directed child " + fate, "What the letter says.", LetterDefOf.BabyToChild, child); letter.Start(); letter.StartTimeout(600000); Find.LetterStack.ReceiveLetter(letter);
            });
        Setup("ransom", () =>
        {
            var faction = Faction.OfPirates ?? Find.FactionManager.RandomEnemyFaction(allowNonHumanlike: false); var pawn = LettersAble("kidnapped"); faction.kidnapped.Kidnap(pawn, null);
            LettersSend<ChoiceLetter_RansomDemand>(DefDatabase<LetterDef>.GetNamed("RansomDemand"), "Directed ransom", null, l => { l.map = map; l.faction = faction; l.kidnapped = pawn; l.fee = 100; l.title = "Directed ransom"; l.radioMode = true; l.relatedFaction = faction; });
        });
        Setup("growing up", () =>
        {
            var child = Mark(Put(Colonist(DevelopmentalStage.Child, age: 10)), "growing"); var letter = (ChoiceLetter_GrowthMoment)LetterMaker.MakeLetter(LetterDefOf.ChildBirthday);
            letter.ConfigureGrowthLetter(child, 2, 3, 1, new List<string>(), child.Name); letter.Label = "Directed growth"; Find.LetterStack.ReceiveLetter(letter);
        });

        // Quests.
        Setup("question", () =>
        {
            var quest = LettersNewQuest("question", more: q => new QuestPart[] { new QuestPart_Dialog { inSignal = LettersSignal(q, "ask"), title = "Directed question", text = "Shall it go on?", options = { new QuestPart_Dialog.Option { text = "Directed yes", outSignal = LettersSignal(q, "end") } } } });
            LettersSend<ChoiceLetter_AcceptJoiner>(LetterDefOf.AcceptJoiner, "Directed call", quest, l => { l.signalAccept = LettersSignal(quest, "ask"); l.signalReject = LettersSignal(quest, "wrong"); l.overrideMap = map; });
        });
        Setup("reward", () => LettersNewQuest("rewards", accepted: false, more: q =>
        {
            var first = new QuestPart_QuestEnd { inSignal = LettersSignal(q, "first") }; var second = new QuestPart_QuestEnd { inSignal = LettersSignal(q, "second") }; var choice = new QuestPart_Choice();
            foreach (var (part, amount) in new[] { (first, 5), (second, 10) }) choice.choices.Add(new QuestPart_Choice.Choice { questParts = { part }, rewards = { new Reward_Goodwill { amount = amount, faction = Faction.OfEmpire } } });
            return new QuestPart[] { first, second, choice };
        }));
        Setup("history", () => LettersNewQuest("history").End(QuestEndOutcome.Success, sendLetter: false, playSound: false));

        // Titles.
        Setup("title to renounce", () => LettersNoble("renouncer", "Yeoman"));
        Setup("title with an heir", () => LettersNoble("title holder", "Acolyte"));
        Setup("permit to choose", () => LettersNoble("permit taker", "Knight"));
        Setup("permit to give back", () => { var noble = LettersNoble("permit giver", "Knight"); noble.royalty.AddPermit(LettersPermit, Faction.OfEmpire); noble.royalty.SetFavor(Faction.OfEmpire, 8, notifyOnFavorChanged: false); });

        // Ideoligion.
        Setup("roles", () =>
        {
            var ideo = Faction.OfPlayer.ideos.PrimaryIdeo;
            if (!ideo.RolesListForReading.OfType<Precept_RoleMulti>().Any()) ideo.AddPrecept(PreceptMaker.MakePrecept(DefDatabase<PreceptDef>.AllDefs.First(d => d.preceptClass == typeof(Precept_RoleMulti))), init: true);
            foreach (bool several in new[] { false, true })
            {
                var role = LettersRole(several);
                LettersFind(several ? "specialist" : "leader", p => { p.ideo.SetIdeo(ideo); foreach (var skill in p.skills.skills) skill.Level = 14; return !role.IsAssigned(p) && role.RequirementsMet(p); });
            }
        });
        Setup("reform", () => { var ideo = Faction.OfPlayer.ideos.PrimaryIdeo; ideo.Fluid = true; ideo.development.points = ideo.development.NextReformationDevelopmentPoints;
            // As large as the numbers that a guest makes up for itself. The host once took them for those, and wrote where it must not.
            for (int i = 0; i < ideo.PreceptsListForReading.Count; i++) ideo.PreceptsListForReading[i].randomSeed = 1_500_000_000 + i % 64 * 5_000_000 + 1_234_567;
        });

        // Values.
        Setup("guilty", () => LettersAble("guilty").guilt.Notify_Guilty(600000));
        Setup("baby", () => Mark(Put(Colonist(DevelopmentalStage.Baby)), "baby").babyNamingDeadline = Find.TickManager.TicksGame + 600000);

        Setup("trader", () =>
        {
            var visit = IncidentDefOf.TraderCaravanArrival; var parms = StorytellerUtility.DefaultParmsNow(visit.category, map); parms.forced = true; parms.faction = LettersAllies()[0];
            if (!visit.Worker.TryExecute(parms)) throw new Exception("no caravan came");
            var trader = map.mapPawns.AllPawnsSpawned.First(p => p.Faction == parms.faction && p.TraderKind != null); trader.mindState.hasQuest = true; Mark(trader, "trader");
        });

        Setup("end", () =>
        {
            Find.SignalManager.RegisterReceiver(new LettersEnd()); var quest = LettersNewQuest("the end");
            LettersSend<ChoiceLetter_AcceptJoiner>(LetterDefOf.AcceptJoiner, "Directed last call", quest, l => { l.signalAccept = LettersEnd.Tag; l.signalReject = LettersSignal(quest, "wrong"); l.overrideMap = map; });
        });
    }

    // ---- guest

    static T LettersLetter<T>(string label) where T : Letter => Find.LetterStack.LettersListForReading.OfType<T>().FirstOrDefault(l => l.Label.ToString() == label)
        ?? throw new Exception($"no letter '{label}', only: {string.Join(" | ", Find.LetterStack.LettersListForReading.Select(l => $"{l.GetType().Name} {l.Label}"))}");

    static LordJob_BestowingCeremony LettersCeremony() => Marked<Pawn>("bestower").GetLord()?.LordJob as LordJob_BestowingCeremony ?? throw new Exception("the bestower is in no ceremony");

    /// <summary>Talks to a faction, as the colonist at the comms console does, and goes from answer to answer until the one that gives the order.</summary>
    static void LettersTalk(string negotiator, Faction faction, string method)
    {
        faction.TryOpenComms(Marked<Pawn>(negotiator)); var talk = Open<Dialog_Negotiation>();
        var seen = new HashSet<DiaNode>(); var offers = new List<string>();
        List<DiaOption>? Way(DiaNode page)
        {
            if (!seen.Add(page)) return null;
            foreach (var option in page.options)
            {
                offers.Add(option.text + (option.disabled ? $" (off: {option.disabledReason})" : " " + option.action?.Method.Name)); if (option.disabled) continue;
                if (option.action?.Method is { } does && $"{does.DeclaringType}.{does.Name}".Contains(method)) return new List<DiaOption> { option };
                if (option.link != null && Way(option.link) is { } rest) { rest.Insert(0, option); return rest; }
            }
            return null;
        }
        foreach (var option in Way(talk.curNode) ?? throw new Exception($"{faction.Name} does not offer '{method}', only: {string.Join(" | ", offers)}")) option.Activate();
    }

    /// <summary>
    /// The game writes some fields in the middle of a method that draws a whole window. There the mod notes the
    /// owner just before the store and sends the new value after it. This does the same without the window. The
    /// guest's own copy is put back at once, so that only the host's answer can change it.
    /// </summary>
    static void LettersField(object owner, string field, object? value)
    {
        var info = AccessTools.Field(owner.GetType(), field) ?? throw new MissingFieldException(owner.GetType().Name, field);
        var known = (Dictionary<FieldInfo, int>)AccessTools.Field(typeof(Orders), "storeIndex").GetValue(null)!;
        int index = known.First(p => p.Key.Name == info.Name && p.Key.DeclaringType == info.DeclaringType).Value; var before = info.GetValue(owner);
        Orders.Note(owner, index); info.SetValue(owner, value);
        try { Orders.Flush(); } finally { info.SetValue(owner, before); }
    }

    /// <summary>The button in the character card opens a menu of titles; its entry asks once more.</summary>
    static void LettersRenounce(Pawn pawn)
    {
        var closure = AccessTools.Inner(typeof(CharacterCardUtility), "<>c__DisplayClass31_0") ?? throw new Exception("the character card is not as it was"); var card = Activator.CreateInstance(closure, nonPublic: true)!;
        AccessTools.Field(closure, "pawn").SetValue(card, pawn);
        ((Action)AccessTools.Method(closure, "<DrawCharacterCard>b__2").Invoke(card, new object[] { pawn.royalty.AllTitlesForReading.First(t => t.faction == Faction.OfEmpire) })!)();
        Confirm();
    }

    static void LettersMaterial() => Choose(Find.WindowStack.WindowOfType<FloatMenu>()?.options.First(o => !o.Disabled && o.action != null).Label ?? throw new Exception("no material is asked for"));

    static bool LettersPlanned(string mark)
    {
        var marker = Marked<MonumentMarker>(mark);
        return marker.sketch.Things.All(t => (marker.Position + t.pos).GetThingList(marker.Map).Any(b => b is Blueprint_Build or RimWorld.Frame || b.def == ThingDefOf.Wall));
    }

    static IEnumerable<Case> LettersCases()
    {
        // The ceremony takes about 5000 ticks, and all three need the same one, so they come first and in this order.
        const string card = "LordJob_BestowingCeremony+<>c__DisplayClass45_0";
        yield return new("RimWorld.LordToil_BestowingCeremony_Wait::StartRitual", () => { Click(Marked<Pawn>("bestower"), nameof(Command_BestowerCeremony)); Open<Dialog_BeginRitual>().Start(); }, () => LettersCeremony().ceremonyStarted && Marked<Pawn>("ceremony guest").GetLord() != null, 10);
        yield return new("RimWorld.LordJob_BestowingCeremony+<>c__DisplayClass45_0::<GetPawnGizmos>b__0", () => Click(Marked<Pawn>("ceremony guest"), card + ".<GetPawnGizmos>b__0"), () => Marked<Pawn>("ceremony guest").GetLord() == null, 8);
        yield return new("RimWorld.LordJob_BestowingCeremony+<>c__DisplayClass45_0::<GetPawnGizmos>b__2", () => { Click(Marked<Pawn>("honoured"), card + ".<GetPawnGizmos>b__1"); Confirm(); }, () => LettersOver("ceremony"), 8);

        // The caravan goes away after some hours.
        yield return new("RimWorld.TradeUtility::ReceiveQuestFromTrader", () => { Find.WindowStack.Add(new Dialog_Trade(Marked<Pawn>("negotiator"), Marked<Pawn>("trader"))); Open<Dialog_Trade>().Close(); }, () => !Marked<Pawn>("trader").mindState.hasQuest, 10);

        // Letters.
        yield return new("RimWorld.ChoiceLetter_AcceptCreepJoiner::<get_Choices>b__10_0", () => Answer("Directed creep accept", "<get_Choices>b__10_0"), () => LettersOver("creep accept") && !LettersWaits("Directed creep accept"), 8);
        yield return new("RimWorld.ChoiceLetter_AcceptCreepJoiner::<get_Choices>b__10_1", () => Answer("Directed creep capture", "<get_Choices>b__10_1"), () => LettersOver("creep capture"), 8);
        yield return new("RimWorld.ChoiceLetter_AcceptCreepJoiner::<get_Choices>b__10_2", () => Answer("Directed creep reject", "<get_Choices>b__10_2"), () => LettersOver("creep reject") && !LettersWaits("Directed creep reject"), 8);
        yield return new("RimWorld.ChoiceLetter_AcceptJoiner::<get_Choices>b__10_0", () => Answer("Directed joiner", "<get_Choices>b__10_0"), () => LettersOver("joiner") && !LettersWaits("Directed joiner"), 8);
        yield return new("RimWorld.ChoiceLetter_AcceptVisitors::<get_Option_Accept>b__9_0", () => Answer("Directed visitors in", "<get_Option_Accept>b__9_0"), () => LettersOver("visitors in") && !LettersWaits("Directed visitors in"), 8);
        yield return new("RimWorld.ChoiceLetter_AcceptVisitors::<get_Option_RejectWithCharityConfirmation>b__11_1", () => Answer("Directed visitors out", "<get_Option_RejectWithCharityConfirmation>b__11_0"), () => LettersOver("visitors out") && !LettersWaits("Directed visitors out"), 8);
        yield return new("RimWorld.ChoiceLetter_ChoosePawn+<>c__DisplayClass8_0::<Option_ChoosePawn>b__0", () => Answer("Directed choice", Marked<Pawn>("negotiator").LabelCap), () => LettersOver("chosen") && !LettersWaits("Directed choice"), 8);
        yield return new("RimWorld.ChoiceLetter_BabyToChild::ChoseColonist", () => Answer("Directed child stays", "ChoseColonist"), () => !LettersWaits("Directed child stays") && !Marked<Pawn>("child stays").IsSlave);
        yield return new("RimWorld.ChoiceLetter_BabyToChild::ChoseSlave", () => Answer("Directed child is enslaved", "ChoseSlave"), () => !LettersWaits("Directed child is enslaved") && Marked<Pawn>("child is enslaved").IsSlave, 8);
        yield return new("RimWorld.ChoiceLetter_RansomDemand::<get_Choices>b__5_0", () => Answer("Directed ransom", "<get_Choices>b__5_0"), () => !LettersWaits("Directed ransom") && Marked<Pawn>("kidnapped").SpawnedOrAnyParentSpawned, 15);

        // What a quest asks on the host's screen is asked on the guest's too.
        bool answered = false;
        yield return new("RimCoop.Commands::Answer", () => Answer("Directed call", "<get_Choices>b__10_0"), () =>
        {
            if (!answered && Find.WindowStack.WindowOfType<Dialog_NodeTreeWithFactionInfo>()?.curNode.options.Find(o => (o.text ?? "").Contains("Directed yes")) is { } yes) { answered = true; yes.Activate(); }
            return answered && LettersOver("question");
        }, 12);

        SkillDef? skill = null; TraitDef? trait = null; var passion = Passion.None;
        yield return new("RimCoop.Commands::ChooseGrowth", () =>
        {
            var letter = LettersLetter<ChoiceLetter_GrowthMoment>("Directed growth"); letter.OpenLetter(); var window = Open<Dialog_GrowthMomentChoices>();
            if (letter.passionChoices.NullOrEmpty() || letter.traitChoices.NullOrEmpty()) throw new Exception("the letter offers nothing to choose from");
            skill = letter.passionChoices[^1]; trait = letter.traitChoices[^1].def; passion = letter.pawn.skills.GetSkill(skill).passion;
            window.chosenPassions.Add(skill); window.chosenTrait = letter.traitChoices[^1];
            if (!window.CanClose().Accepted) throw new Exception("the window does not accept the choice: " + window.CanClose().Reason);
            // Its button "OK".
            letter.MakeChoices(window.chosenPassions, window.chosenTrait); window.Close(); Find.LetterStack.RemoveLetter(letter);
        }, () => Marked<Pawn>("growing") is { } child && child.skills.GetSkill(skill).passion == passion.IncrementPassion() && child.story.traits.HasTrait(trait), 8);

        // The button below a reward chooses it and accepts the quest.
        yield return new("RimCoop.Commands::ChooseReward + RimWorld.Quest::Accept", () =>
        {
            var quest = LettersQuest("rewards"); var part = quest.PartsListForReading.OfType<QuestPart_Choice>().First(); var list = (MainTabWindow_Quests)MainButtonDefOf.Quests.TabWindow;
            list.Select(quest); list.AcceptQuestByInterface(() => part.Choose(part.choices[1]));
        }, () => LettersQuest("rewards") is { State: QuestState.Ongoing } quest && quest.PartsListForReading.OfType<QuestPart_Choice>().First().choices is [{ rewards: [Reward_Goodwill { amount: 10 }] }], 8);

        // Titles and permits.
        yield return new("RimWorld.CharacterCardUtility+<>c__DisplayClass31_1::<DrawCharacterCard>b__5", () => LettersRenounce(Marked<Pawn>("renouncer")), () => !Marked<Pawn>("renouncer").royalty.HasAnyTitleIn(Faction.OfEmpire), 8);
        yield return new("RimWorld.Pawn_RoyaltyTracker::AddPermit", () =>
        {
            var pawn = Marked<Pawn>("permit taker"); if (!LettersPermit.AvailableForPawn(pawn, Faction.OfEmpire)) throw new Exception("the permit is not on offer");
            pawn.royalty.AddPermit(LettersPermit, Faction.OfEmpire);
        }, () => Marked<Pawn>("permit taker").royalty.HasPermit(LettersPermit, Faction.OfEmpire), 8);
        yield return new("RimWorld.Pawn_RoyaltyTracker::RefundPermits", () => Marked<Pawn>("permit giver").royalty.RefundPermits(8, Faction.OfEmpire), () => Marked<Pawn>("permit giver").royalty is var royalty && !royalty.HasPermit(LettersPermit, Faction.OfEmpire) && royalty.GetFavor(Faction.OfEmpire) == 0, 8);

        // Ideoligion. The entry of the menu for roles that need no question: Dialog_BeginRitual.DrawRoleSelection.
        yield return new("RimWorld.Precept_RoleSingle::Assign", () => LettersRole(false).Assign(Marked<Pawn>("leader"), addThoughts: true), () => LettersRole(false).IsAssigned(Marked<Pawn>("leader")), 12);
        yield return new("RimWorld.Precept_RoleMulti::Assign", () => LettersRole(true).Assign(Marked<Pawn>("specialist"), addThoughts: true), () => LettersRole(true).IsAssigned(Marked<Pawn>("specialist")), 12);
        yield return new("RimCoop.Commands::ReformIdeo", () =>
        {
            var ideo = Faction.OfPlayer.ideos.PrimaryIdeo; lettersSeeds = LettersSeeds(); var window = new Dialog_ReformIdeo(ideo); Find.WindowStack.Add(window); window.newIdeo.name = LettersChanged;
            // Its button "Done".
            IdeoDevelopmentUtility.ConfirmChangesToIdeo(ideo, window.newIdeo, () => { IdeoDevelopmentUtility.ApplyChangesToIdeo(ideo, window.newIdeo); window.Close(); });
            if (Find.WindowStack.WindowOfType<Dialog_MessageBox>() != null) Confirm();
        }, () => Faction.OfPlayer.ideos.PrimaryIdeo is { name: LettersChanged, development.reformCount: 1 } && lettersSeeds > 10 && LettersSeeds() == lettersSeeds, 15);

        // Monuments.
        yield return new("RimWorld.MonumentMarker::<GetGizmos>b__29_1", () => { Click(Marked<MonumentMarker>("monument to cancel"), "MonumentMarker.<GetGizmos>b__29_0"); Confirm(); }, () => !Exists("monument to cancel") || !Marked<MonumentMarker>("monument to cancel").Spawned);
        yield return new("RimWorld.MonumentMarker::PlaceAllBlueprints", () => { Click(Marked<MonumentMarker>("monument to plan"), "MonumentMarker.<GetGizmos>b__29_2"); LettersMaterial(); }, () => LettersPlanned("monument to plan"));
        yield return new("RimWorld.MonumentMarker::PlaceBlueprintsSimilarTo", () => { Click(Marked<MonumentMarker>("monument to plan in part"), "<GetPlaceBlueprintsCommand>"); LettersMaterial(); }, () => LettersPlanned("monument to plan in part"));

        // Names.
        yield return new("RimWorld.NamePlayerFactionDialogUtility::Named", () => { var window = new Dialog_NamePlayerFaction(); Find.WindowStack.Add(window); window.curName = "Directed Colony"; window.Named(window.curName); window.Close(); }, () => Faction.OfPlayer.Name == "Directed Colony", 8);
        yield return new("RimWorld.NamePlayerSettlementDialogUtility::Named", () => { var window = new Dialog_NamePlayerSettlement((Settlement)map.Parent); Find.WindowStack.Add(window); window.curName = "Directed Town"; window.Named(window.curName); window.Close(); }, () => map.Parent is Settlement { Name: "Directed Town", namedByPlayer: true }, 10);

        // Values.
        yield return new("Pawn_GuiltTracker.awaitingExecution", () => LettersField(Marked<Pawn>("guilty").guilt, nameof(Pawn_GuiltTracker.awaitingExecution), true), () => Marked<Pawn>("guilty").guilt.awaitingExecution, 8);
        yield return new("Pawn.babyNamingDeadline", () => LettersField(Marked<Pawn>("baby"), nameof(Pawn.babyNamingDeadline), -1), () => Marked<Pawn>("baby").babyNamingDeadline == -1, 8);
        yield return new("Quest.hiddenInUI", () => LettersField(LettersQuest("history"), nameof(Quest.hiddenInUI), true), () => LettersQuest("history").hiddenInUI, 8);

        // Talks. Each costs goodwill, so the one that needs the least of it comes last with a faction that may be the same.
        yield return new("RimWorld.FactionDialogMaker+<>c__DisplayClass6_1::<RequestTraderOption>b__1", () => LettersTalk("negotiator", LettersAllies()[0], "<RequestTraderOption>b__1"), () => LettersAllies()[0].lastTraderRequestTick > 0, 10);
        yield return new("RimWorld.FactionDialogMaker+<>c__DisplayClass5_1::<RequestOrbitalTraderOption>b__1", () => LettersTalk("negotiator", Faction.OfTradersGuild, "<RequestOrbitalTraderOption>b__1"), () => Faction.OfTradersGuild.lastOrbitalTraderRequestTick > 0, 10);
        yield return new("RimWorld.FactionDialogMaker+<>c__DisplayClass9_1::<RoyalHeirChangeCandidates>b__0", () => LettersTalk("title holder", Faction.OfEmpire, "<RoyalHeirChangeCandidates>b__0"), () => Find.QuestManager.QuestsListForReading.Exists(q => q.root == QuestScriptDefOf.ChangeRoyalHeir), 12);
        yield return new("RimWorld.FactionDialogMaker::CallForAid", () => LettersTalk("negotiator", LettersAllies()[0], "<RequestMilitaryAidOption>"), () => LettersAllies()[0].lastMilitaryAidRequestTick > 0, 10);
        int stashes = 0;
        yield return new("RimWorld.FactionDialogMaker+<>c__DisplayClass3_0::<RequestAICoreQuest>b__0", () => { stashes = LettersStashes(); LettersTalk("negotiator", LettersAllies()[^1], "<RequestAICoreQuest>b__0"); },
            () => LettersStashes() > stashes && !Current.Game.GetComponent<GameComponent_OnetimeNotification>().sendAICoreRequestReminder, 15);

        // Last of all: the host's game stands still afterwards, with a window that only the host can answer.
        bool pressed = false; string notice = "RimCoop.HostDecides".Translate().ToString().CapitalizeFirst();
        yield return new("RimWorld.ChoiceLetter_GameEnded+<>c::<get_Choices>b__3_1", () => Answer("Directed last call", "<get_Choices>b__10_0"), () =>
        {
            if (pressed) return Messages.liveMessages.Exists(m => m.text == notice);
            var over = Find.LetterStack.LettersListForReading.OfType<ChoiceLetter_GameEnded>().FirstOrDefault()?.Choices.FirstOrDefault(c => c.action?.Method.Name == "<get_Choices>b__3_1");
            if (over is { disabled: false }) { pressed = true; over.action(); }
            return false;
        }, 40);
    }

    static bool LettersWaits(string label) => Find.LetterStack.LettersListForReading.Exists(l => l.Label.ToString() == label);
    static int LettersStashes() => Find.QuestManager.QuestsListForReading.Count(q => q.root == QuestScriptDefOf.OpportunitySite_ItemStash);
}
