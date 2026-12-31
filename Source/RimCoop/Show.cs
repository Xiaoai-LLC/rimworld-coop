using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimCoop;

/// <summary>
/// What the host makes a guest's screen do. Called on the host as <c>Screens.Tell(who, nameof(Show.X), …)</c>,
/// carried out here on the guest, where the windows are made from the guest's own copy of the world.
/// </summary>
internal static class Show
{
    static void OpenComms(Pawn pawn, object target) => ((ICommunicable)target).TryOpenComms(pawn);

    static void OpenTrade(Pawn negotiator, object trader, bool gifts) { if (trader is ITrader { CanTradeNow: true } other) Find.WindowStack.Add(new Dialog_Trade(negotiator, other, gifts)); }

    static void StylingStation(Pawn pawn, Thing station) => Find.WindowStack.Add(new Dialog_StylingStation(pawn, station));

    static void LaunchRitual(Pawn pawn, Thing console) => ((Precept_Ritual)pawn.Ideo.GetPrecept(PreceptDefOf.GravshipLaunch)).ShowRitualBeginWindow(console, null, pawn);

    /// <summary>The host has stopped time for this; it goes on when nothing is being chosen any more.</summary>
    static void ChooseDestination(Thing console, bool launching) { Intents.Holding = true; console.TryGetComp<CompPilotConsole>()?.StartChoosingDestination_NewTemp(launching); }

    static void Fade(float r, float g, float b, float a, float duration, float delay) => ScreenFader.StartFade(new Color(r, g, b, a), duration, delay);

    /// <summary>The seconds before the ship or the archonexus takes the colonists away.</summary>
    static void Countdown(bool running) => Countdowns.Running = running;

    static void Credits(string text, SongDef? song, bool toMenu, float songDelay) { Countdowns.Running = false; GameVictoryUtility.ShowCredits(text, song, toMenu, songDelay); }

    /// <summary>Tiles of the world that have become dirtier or cleaner. Those with a map look after themselves.</summary>
    static void Pollution(List<PlanetTile> tiles, List<float> amounts)
    {
        for (int i = 0; i < tiles.Count; i++) { Find.WorldGrid[tiles[i]].pollution = amounts[i]; Find.World.renderer.Notify_TilePollutionChanged(tiles[i]); }
    }

    static void Ore(Map map, List<IntVec3> cells, List<int> kinds, List<int> counts)
    { for (int i = 0; i < cells.Count; i++) map.deepResourceGrid.SetAt(cells[i], DefDatabase<ThingDef>.GetByShortHash((ushort)kinds[i]), counts[i]); }

    static void Attacked(IntVec3 at, int map) => Upkeep.Warn(at, map);
    static void OfMod(string method, object? self, object? a, object? b, object? c, object? d) => Upkeep.Shown.Run(method, self, new[] { a, b, c, d });
    static void Notice(string key) => Messages.Message(key.Translate(), MessageTypeDefOf.NeutralEvent, historical: false);
    static void NoticeOf(string key, string name) => Messages.Message(key.Translate(name), MessageTypeDefOf.NeutralEvent, historical: false);
    static void GoodsChanged() => Commands.RenewTrade();
    static void LoadingChanged(List<Thing> what) => Commands.CloseLoading(what);

    static void Dialog(int number, int page, string title, string text, List<string> options, List<string?> refused, List<bool> leave, Faction? faction, float r, float g, float b, float a) =>
        SharedDialogs.ShowPage(number, page, title, text, options, refused, leave, faction, new Color(r, g, b, a));
    static void CloseDialog(int number) => SharedDialogs.ClosePage(number);

    /// <summary>The colony, the settlement or the ship wants a name; whoever is first gives it.</summary>
    static void Naming(string kind, Settlement? settlement, Building_GravEngine? engine)
    {
        Window? window = kind switch
        {
            nameof(Dialog_NamePlayerFaction) => new Dialog_NamePlayerFaction(), nameof(Dialog_NamePlayerFactionAndSettlement) => new Dialog_NamePlayerFactionAndSettlement(settlement),
            nameof(Dialog_NamePlayerSettlement) => new Dialog_NamePlayerSettlement(settlement), nameof(Dialog_NamePlayerGravship) => new Dialog_NamePlayerGravship(engine), _ => null,
        };
        if (window != null) Find.WindowStack.Add(window);
    }
    static void CloseNaming() { foreach (var window in Find.WindowStack.windows.OfType<Dialog_GiveName>().ToList()) Find.WindowStack.TryRemove(window, doCloseSound: false); }
}

/// <summary>
/// Windows that the running game opens and that ask something: all players see them, the first answer
/// counts, and the host carries it out. A guest's window is only a picture of the host's.
/// </summary>
internal static class SharedDialogs
{
    sealed class Open { internal Window Window = null!; internal object? Page; internal int Number; }
    static readonly List<Open> open = new();
    static bool naming, namedHere; static long namedAt; static Guest? namedBy;

    internal static void Reset() { open.Clear(); naming = namedHere = false; namedAt = 0; namedBy = null; Survey.Reset(); }

    // ---- host

    internal static bool Shares(Window window) => window.GetType() == typeof(Dialog_NodeTree) || window.GetType() == typeof(Dialog_NodeTreeWithFactionInfo) ||
        window.GetType() == typeof(Dialog_MessageBox) && window is Dialog_MessageBox box && (box.buttonAAction ?? box.buttonBAction ?? box.buttonCAction) != null;

    /// <summary>Set while a quest asks something: what follows from the answer happens in the host's game, whoever sent the colonist there.</summary>
    internal static bool QuestAsks;
    /// <summary>What a colonist sent by a guest sets off by arriving somewhere is asked like anything else that the running game asks.</summary>
    internal static bool IsForAll(Window window) => (QuestAsks || RemoteOpen.Current != null) && Shares(window);

    /// <summary>What the running game has asked, also before anybody came.</summary>
    static readonly ConditionalWeakTable<Window, object> asked = new();
    static object PageOf(Window window) => (window as Dialog_NodeTree)?.curNode ?? (object)window;

    /// <summary>These have just been sent the world. When it is loaded they have nothing open.</summary>
    internal static void Welcome(List<Guest> guests)
    {
        foreach (var window in Find.WindowStack.windows.ToList())
        {
            if (window is Dialog_GiveName) { naming = true; foreach (var guest in guests) TellNaming(guest, window); }
            else if (Shares(window) && asked.TryGetValue(window, out _) && !open.Exists(o => o.Window == window)) open.Add(new Open { Window = window });
        }
        foreach (var one in open) if (one.Page != null) foreach (var guest in guests) TellPage(guest, one);
        if (Countdowns.Running) foreach (var guest in guests) Screens.Tell(guest, "Countdown", true);
    }

    static void TellNaming(Guest? to, Window window) => Screens.Tell(to, "Naming", window.GetType().Name,
        (window as Dialog_NamePlayerSettlement)?.settlement ?? (window as Dialog_NamePlayerFactionAndSettlement)?.settlement, (window as Dialog_NamePlayerGravship)?.engine);

    internal static void Opened(Window window)
    {
        if (Shares(window)) { open.Add(new Open { Window = window }); Frame(); }
        else if (window is Dialog_GiveName) { naming = true; namedAt = 0; TellNaming(null, window); }
        else if (window.forcePause && window is not Screen_Credits) Screens.Tell(null, "Notice", "RimCoop.HostDecides");
    }

    static void TellPage(Guest? to, Open one)
    {
        string title, text; List<string> options; List<string?> refused; var fill = Color.clear; Faction? faction = null;
        if (one.Window is Dialog_NodeTree tree)
        {
            title = tree.title ?? ""; text = tree.curNode.text.RawText ?? ""; fill = tree.screenFillColor; faction = (tree as Dialog_NodeTreeWithFactionInfo)?.faction;
            options = tree.curNode.options.Select(o => o.text ?? "").ToList(); refused = tree.curNode.options.Select(o => o.disabled ? o.disabledReason ?? "" : null).ToList();
        }
        else
        {
            var box = (Dialog_MessageBox)one.Window; title = box.title ?? ""; text = box.text.RawText ?? "";
            options = new[] { box.buttonAText, box.buttonBText, box.buttonCText }.Select(t => t ?? "").ToList(); refused = options.Select(o => o == "" ? "" : null).ToList();
        }
        Screens.Tell(to, "Dialog", one.Window.ID, one.Number, title, text, options, refused, options.Select(IsLeaving).ToList(), faction, fill.r, fill.g, fill.b, fill.a);
    }

    /// <summary>Tells the guests about new pages and closed windows.</summary>
    internal static void Frame()
    {
        var windows = Find.WindowStack.windows; Survey.Send();
        for (int i = open.Count - 1; i >= 0; i--)
        {
            var one = open[i];
            if (!windows.Contains(one.Window)) { open.RemoveAt(i); Screens.Tell(null, "CloseDialog", one.Window.ID); continue; }
            object page = PageOf(one.Window);
            if (ReferenceEquals(page, one.Page)) continue;
            one.Page = page; one.Number++; TellPage(null, one);
        }
        if (naming && !windows.Exists(w => w is Dialog_GiveName)) { naming = false; if (!namedHere) { namedAt = Stopwatch.GetTimestamp(); namedBy = null; } namedHere = false; Screens.Tell(null, "CloseNaming"); }
        bool scene = WorldComponent_GravshipController.CutsceneInProgress;
        if (scene != cutscene) { cutscene = scene; if (scene) Screens.Tell(null, "Notice", "RimCoop.ShipMoves"); }
    }
    static bool cutscene;

    /// <summary>"Main menu" after the end of the colony: that is for each player to do alone.</summary>
    static bool IsLeaving(string option) => option == "GameOverMainMenu".Translate().ToString();

    internal static void Answered(int number, int page, int option)
    {
        if (open.Find(o => o.Window.ID == number) is not { } one || one.Number != page) return;
        // Another player was faster, or this is the second click on the same button.
        if (!Find.WindowStack.windows.Contains(one.Window) || !ReferenceEquals(PageOf(one.Window), one.Page)) return;
        // The host is still trading with those that this is about, in the window that it opened from here.
        var all = Find.WindowStack.windows; if (all.FindIndex(w => w is Dialog_Trade || w == ModHelp.TradeWindow()) > all.IndexOf(one.Window)) throw new RemoteHand.Refusal("RimCoop.Changed");
        if (one.Window is Dialog_NodeTree tree)
        {
            if (option < 0 || option >= tree.curNode.options.Count || tree.curNode.options[option] is not { disabled: false } chosen || IsLeaving(chosen.text ?? "")) return;
            chosen.dialog = tree; chosen.Activate();
            return;
        }
        var box = (Dialog_MessageBox)one.Window;
        (option switch { 0 => box.buttonAAction, 1 => box.buttonBAction, _ => box.buttonCAction })?.Invoke();
        if (option != 2 || box.buttonCClose) box.Close();
    }

    /// <summary>A guest was first.</summary>
    internal static void Named()
    {
        var windows = Find.WindowStack.windows.OfType<Dialog_GiveName>().ToList(); if (windows.Count == 0) return;
        foreach (var window in windows) window.Close(doCloseSound: false);
        (namedHere, namedAt, namedBy) = (true, Stopwatch.GetTimestamp(), RemoteHand.Who);
    }
    /// <summary>All are asked at the same time. The first name counts, and not the one that was already on its way when the others' windows closed.</summary>
    internal static bool TooLateToName(Guest? who) =>
        // Whoever sits here was first, and Frame has not looked yet.
        naming && !namedHere && !Find.WindowStack.windows.Exists(w => w is Dialog_GiveName) || namedAt != 0 && namedBy != who && Stopwatch.GetElapsedTime(namedAt).TotalSeconds < 10;

    // ---- guest

    sealed class Picture : Dialog_NodeTreeWithFactionInfo
    {
        internal readonly int Number;
        internal Picture(int number, DiaNode page, Faction? faction, string title) : base(page, faction, delayInteractivity: true, title: title == "" ? null : title) { Number = number; onlyOneOfTypeAllowed = false; }
    }

    internal static void ShowPage(int number, int page, string title, string text, List<string> options, List<string?> refused, List<bool> leave, Faction? faction, Color fill)
    {
        var node = new DiaNode(new TaggedString(text));
        for (int i = 0; i < options.Count; i++)
        {
            if (options[i] == "") continue;
            int choice = i; var option = new DiaOption(options[i]);
            if (leave[i]) { option.action = GenScene.GoToMainMenu; option.resolveTree = true; }
            else if (refused[i] is { } why) option.Disable(why); else option.action = () => Orders.Give("Answer", number, page, choice);
            node.options.Add(option);
        }
        if (Find.WindowStack.windows.OfType<Picture>().FirstOrDefault(p => p.Number == number) is { } shown) { shown.GotoNode(node); return; }
        Find.WindowStack.Add(new Picture(number, node, faction, title) { screenFillColor = fill });
    }

    internal static void ClosePage(int number) { foreach (var shown in Find.WindowStack.windows.OfType<Picture>().Where(p => p.Number == number).ToList()) Find.WindowStack.TryRemove(shown); }

    [HarmonyPatch(typeof(WindowStack), nameof(WindowStack.Add))]
    static class SeeOpened
    {
        static void Postfix(Window __0, bool __runOriginal)
        {
            if (!__runOriginal || Session.IsReplica) return;
            if (Session.Stage == Stage.HostPlaying) Upkeep.Announce(__0);
            bool forAll = IsForAll(__0);
            // The ship asks for its name while it is drawn, and not in a tick.
            if (!forAll && __0 is not Dialog_NamePlayerGravship && (!Screens.Ticking || RemoteHand.Active)) return;
            if (Shares(__0)) asked.AddOrUpdate(__0, __0);
            if (Session.Stage == Stage.HostPlaying) Opened(__0);
        }
    }

    [HarmonyPatch(typeof(QuestPart_Dialog), nameof(QuestPart_Dialog.Notify_QuestSignalReceived))]
    static class QuestsAsk
    {
        static void Prefix(out bool __state) { __state = QuestAsks; QuestAsks = true; }
        static void Finalizer(bool __state) => QuestAsks = __state;
    }
}

/// <summary>
/// A guest orders a colonist to the comms console; minutes later the colonist arrives and the game
/// wants to open a window. It belongs on that guest's screen, so what a guest ordered is marked.
/// </summary>
internal static class RemoteOpen
{
    static readonly ConditionalWeakTable<object, Guest> marked = new();
    static int marks;
    /// <summary>What a guest ordered and what is being carried out right now by the running game.</summary>
    internal static object? Current { get; private set; }
    /// <summary>The guest who ordered it.</summary>
    internal static Guest? Who { get; private set; }

    internal static void Reset() { marked.Clear(); marks = 0; Current = null; Who = null; shaded = false; Countdowns.Running = false; }
    internal static void Mark(object? what) { if (what == null || RemoteHand.Who is not { } who) return; marked.AddOrUpdate(what, who); marks++; }
    /// <summary>When the one who ordered it has left the game, the window opens on the host's screen.</summary>
    internal static Guest? OrderedBy(object? what) => marks > 0 && what != null && Session.Stage == Stage.HostPlaying && marked.TryGetValue(what, out var who) && Session.IsHere(who) ? who : null;

    static void Begin(object? what, out (object?, Guest?) before, bool always = false)
    {
        before = (Current, Who); var who = OrderedBy(what);
        if (who != null) (Current, Who) = (what, who); else if (always && marks > 0) (Current, Who) = (null, null);
    }
    static void End((object?, Guest?) before) => (Current, Who) = before;

    [HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.StartJob))]
    static class Started { static void Prefix(Job __0) { if (RemoteHand.Active) Mark(__0); } }
    [HarmonyPatch(typeof(JobQueue), nameof(JobQueue.EnqueueFirst))]
    static class QueuedFirst { static void Prefix(Job __0) { if (RemoteHand.Active) Mark(__0); } }
    [HarmonyPatch(typeof(JobQueue), nameof(JobQueue.EnqueueLast))]
    static class QueuedLast { static void Prefix(Job __0) { if (RemoteHand.Active) Mark(__0); } }
    /// <summary>Somebody else sends the same colonist to the same place: the game changes nothing then. Who asked last gets the window.</summary>
    [HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.TryTakeOrderedJob))]
    static class SameAgain
    {
        static void Prefix(Pawn_JobTracker __instance, Pawn ___pawn, Job __0)
        {
            if (Session.Stage != Stage.HostPlaying || __instance.curJob is not { } now || now == __0 || !now.JobIsSameAs(___pawn, __0)) return;
            if (RemoteHand.Active) Mark(now); else marked.Remove(now);
        }
    }
    /// <summary>The game uses the same objects again for other jobs.</summary>
    [HarmonyPatch(typeof(JobMaker), nameof(JobMaker.ReturnToPool))]
    static class Ended { static void Prefix(Job __0) { if (marks > 0) marked.Remove(__0); } }

    [HarmonyPatch(typeof(JobDriver), "TryActuallyStartNextToil")]
    static class Working
    {
        static void Prefix(JobDriver __instance, out (object?, Guest?) __state) { Begin(__instance.job, out __state, always: true); if (Current == __instance.job) Current = __instance; }
        static void Finalizer((object?, Guest?) __state) => End(__state);
    }

    [HarmonyPatch]
    static class Arriving
    {
        static IEnumerable<System.Reflection.MethodBase> TargetMethods() => typeof(CaravanArrivalAction).Assembly.GetTypes()
            .Where(t => typeof(CaravanArrivalAction).IsAssignableFrom(t) || typeof(TransportersArrivalAction).IsAssignableFrom(t))
            .Select(t => AccessTools.DeclaredMethod(t, "Arrived")).Where(m => m is { IsAbstract: false });
        static void Prefix(object __instance, out (object?, Guest?) __state) => Begin(__instance, out __state);
        static void Finalizer((object?, Guest?) __state) => End(__state);
    }

    [HarmonyPatch(typeof(RitualOutcomeEffectWorker_GravshipLaunch), nameof(RitualOutcomeEffectWorker_GravshipLaunch.Apply))]
    static class Launching
    {
        static void Prefix(LordJob_Ritual __2, out (object?, Guest?) __state) => Begin(__2, out __state);
        static void Finalizer((object?, Guest?) __state) => End(__state);
    }

    [HarmonyPatch(typeof(CompPilotConsole), nameof(CompPilotConsole.StartChoosingDestination_NewTemp))]
    static class Choosing
    {
        static bool Prefix(CompPilotConsole __instance, bool __0)
        {
            if (Session.Stage != Stage.HostPlaying || Screens.Target is not { } who) return true;
            // Nobody may walk off the ship meanwhile.
            who.Holds = true;
            Screens.Tell(who, "ChooseDestination", __instance.parent, __0);
            return false;
        }
    }

    [HarmonyPatch(typeof(ScreenFader), nameof(ScreenFader.StartFade), typeof(Color), typeof(float), typeof(float))]
    static class Fading { static void Postfix(Color __0, float __1, float __2) { if (Session.Stage == Stage.HostPlaying && (Screens.Ticking || RemoteHand.Active || shaded && __0.a == 0f)) Shade(__0, __1, __2); } }

    /// <summary>The guests' screens are covered and have to be uncovered again.</summary>
    static bool shaded;
    internal static void Shade(Color to, float duration, float delay) { shaded = to.a > 0f; Screens.Tell(null, "Fade", to.r, to.g, to.b, to.a, duration, delay); }

    [HarmonyPatch(typeof(ScreenFader), nameof(ScreenFader.SetColor))]
    static class Uncovering { static void Postfix(Color __0) { if (Session.Stage == Stage.HostPlaying && shaded && __0.a == 0f) Shade(Color.clear, 0f, 0f); } }

    [HarmonyPatch(typeof(GameVictoryUtility), nameof(GameVictoryUtility.ShowCredits), typeof(string), typeof(SongDef), typeof(bool), typeof(float))]
    static class Winning
    {
        static bool Prefix(string __0, SongDef __1, bool __2, float __3)
        {
            if (Session.Stage == Stage.HostPlaying) { Countdowns.Running = false; Screens.Tell(null, "Credits", __0, __1, __2, __3); }
            // Whoever ends the game, everybody sees it.
            return true;
        }
    }

    /// <summary>Some windows cannot be sent, but the guest can make the same one.</summary>
    internal static bool OpenedThere(Window window)
    {
        var to = Screens.Target;
        switch (window)
        {
            case Dialog_Trade trade: Screens.Tell(to, "OpenTrade", TradeSession.playerNegotiator, TradeSession.trader, trade.giftsOnly); TradeKept.PutBack(); return true;
            case Dialog_Negotiation talk: Screens.Tell(to, "OpenComms", talk.negotiator, talk.commTarget); return true;
            case Dialog_StylingStation style: Screens.Tell(to, "StylingStation", style.pawn, style.stylingStation); return true;
            // Asked and answered on the guest's screen, before the colonist set out.
            case Dialog_MessageBox box when Current is JobDriver_EnterCryptosleepCasket or JobDriver_ActivateMonolith: box.buttonAAction?.Invoke(); return true;
            case Dialog_BeginRitual when Current is JobDriver { TargetThingA: { } console } driver: Screens.Tell(to, "LaunchRitual", driver.pawn, console); return true;
            default: return false;
        }
    }
}

/// <summary>Making a trade window sets up the game's only trade, also when the window is meant for the guest and the host is trading as well.</summary>
[HarmonyPatch(typeof(TradeSession), nameof(TradeSession.SetupWith))]
internal static class TradeKept
{
    static (ITrader?, Pawn?, TradeDeal?, bool) kept;
    static void Prefix() { if (Session.Stage == Stage.HostPlaying && (RemoteHand.Active || RemoteOpen.Current != null)) kept = (TradeSession.trader, TradeSession.playerNegotiator, TradeSession.deal, TradeSession.giftMode); }
    internal static void PutBack() { (TradeSession.trader, TradeSession.playerNegotiator, TradeSession.deal, TradeSession.giftMode) = kept; kept = default; }
}

/// <summary>The ship and the archonexus count down in the host's game only. The guest's buttons have to know.</summary>
[HarmonyPatch]
internal static class Countdowns
{
    internal static bool Running;

    [HarmonyPatch(typeof(ShipCountdown), nameof(ShipCountdown.CountingDown), MethodType.Getter), HarmonyPostfix]
    static void Ship(ref bool __result) => __result |= Running && Session.IsReplica;
    [HarmonyPatch(typeof(ArchonexusCountdown), nameof(ArchonexusCountdown.CountdownActivated), MethodType.Getter), HarmonyPostfix]
    static void Archonexus(ref bool __result) => __result |= Running && Session.IsReplica;

    [HarmonyPatch(typeof(ShipCountdown), nameof(ShipCountdown.InitiateCountdown), typeof(Building)), HarmonyPostfix]
    static void ShipStarts() => Starts(7.2f);
    [HarmonyPatch(typeof(ShipCountdown), nameof(ShipCountdown.InitiateCountdown), typeof(string)), HarmonyPostfix]
    static void OtherShipStarts() => Starts(7.2f);
    [HarmonyPatch(typeof(ArchonexusCountdown), nameof(ArchonexusCountdown.InitiateCountdown)), HarmonyPostfix]
    static void ArchonexusStarts() => Starts(6f);

    static void Starts(float seconds)
    {
        if (Session.Stage != Stage.HostPlaying) return;
        Running = true; Screens.Tell(null, "Countdown", true);
        // Pressed by the host: then nothing else has told the guests.
        if (!Screens.Ticking && !RemoteHand.Active) RemoteOpen.Shade(Color.white, seconds, 0f);
    }

    [HarmonyPatch(typeof(ShipCountdown), nameof(ShipCountdown.CancelCountdown)), HarmonyPostfix]
    static void ShipStops() => Stops();
    [HarmonyPatch(typeof(ArchonexusCountdown), nameof(ArchonexusCountdown.CancelCountdown)), HarmonyPostfix]
    static void ArchonexusStops() => Stops();
    static void Stops() { if (Session.Stage == Stage.HostPlaying && Running) { Running = false; Screens.Tell(null, "Countdown", false); } }
}

/// <summary>The ship's flight is a film on the host's screen. The guest does not see it and must not be locked out for as long as it runs.</summary>
[HarmonyPatch(typeof(WorldComponent_GravshipController), nameof(WorldComponent_GravshipController.ExposeData))]
internal static class NoCutscene { static void Postfix() { if (Session.IsReplica && Scribe.mode != LoadSaveMode.Saving) WorldComponent_GravshipController.cutsceneInProgress = false; } }

/// <summary>What is known of places nobody is at, and of the ground below: it changes rarely, and nothing else of it is watched.</summary>
internal static class Survey
{
    static readonly HashSet<PlanetTile> tiles = new(); static readonly HashSet<(Map Map, IntVec3 Cell)> ore = new(); static int at;
    static bool Watched => Session.Stage != Stage.Off && !Session.IsReplica;

    [HarmonyPatch(typeof(WorldRenderer), nameof(WorldRenderer.Notify_TilePollutionChanged))]
    static class Polluted { static void Postfix(PlanetTile __0) { if (Watched) tiles.Add(__0); } }

    [HarmonyPatch(typeof(DeepResourceGrid), nameof(DeepResourceGrid.SetAt))]
    static class Dug { static void Postfix(DeepResourceGrid __instance, IntVec3 __0) { if (Watched) ore.Add((__instance.map, __0)); } }

    internal static void Send()
    {
        if (tiles.Count + ore.Count == 0 || Time.frameCount - at < 60) return;
        at = Time.frameCount;
        var dirty = tiles.Where(t => t.Valid).ToList(); tiles.Clear();
        if (dirty.Count > 0) Screens.Tell(null, "Pollution", dirty, dirty.Select(t => Find.WorldGrid[t].pollution).ToList());
        foreach (var group in ore.GroupBy(o => o.Map).Where(g => Find.Maps.Contains(g.Key)))
        {
            var cells = group.Select(o => o.Cell).ToList(); var grid = group.Key.deepResourceGrid;
            Screens.Tell(null, "Ore", group.Key, cells, cells.Select(c => (int)(grid.ThingDefAt(c)?.shortHash ?? 0)).ToList(), cells.Select(grid.CountAt).ToList());
        }
        ore.Clear();
    }
    internal static void Reset() { tiles.Clear(); ore.Clear(); }
}
