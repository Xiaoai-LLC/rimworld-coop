using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace RimCoop;

/// <summary>
/// Two players at the same thing. The guest opens a window, tells the host by name what the other player does
/// meanwhile, and goes on when it sees that in its own world.
/// </summary>
internal static partial class Directed
{
    // ---- host

    static readonly Queue<(string What, Thing? On)> asked = new();
    /// <summary>Not at once: that would count as the guest's own doing.</summary>
    internal static void Rehearse(string what, Thing? on) { if (Area != null) asked.Enqueue((what, on)); }

    static void Play(string what, Thing? on) => Setup("the host: " + what, () =>
    {
        switch (what)
        {
            case "caravan": BothForm((Pawn)on!); break;
            case "load": BothLoad(on!); break;
            case "portal": DarkLoad("b portal", Marked<Thing>("b freight")); break;
            case "portal again":
            {
                var window = new Dialog_EnterPortal(Marked<MapPortal>("b portal")); Find.WindowStack.Add(window); TravelRow(window.transferables, (Pawn)on!).AdjustTo(1);
                if (!window.TryAccept()) throw new Exception("the host cannot send anybody through"); break;
            }
            case "buy all":
            {
                Find.WindowStack.Add(new Dialog_Trade(Marked<Pawn>("b seller"), Marked<Pawn>("b trader"))); var row = BothRow(on!);
                row.AdjustTo(row.GetMaximumToTransfer()); TradeSession.deal.UpdateCurrencyCount();
                if (!TradeSession.deal.TryExecute(out bool traded) || !traded) throw new Exception("the host cannot buy it"); break;
            }
            // The host has the list open while the guest buys: looked at with "still wants".
            case "wants": { Find.WindowStack.Add(new Dialog_Trade(Marked<Pawn>("b seller"), Marked<Pawn>("b trader"))); BothRow(on!).AdjustTo(1); break; }
            case "still wants":
                if (TradeSession.deal == null || BothRow(on!).CountToTransfer != 1) throw new Exception("the host's own amount is gone");
                break;
            case "own window": Find.WindowStack.Add(new Dialog_LoadTransporters(map, new List<CompTransporter> { on!.TryGetComp<CompTransporter>() })); break;
            case "own window accepts":
            {
                if (Find.WindowStack.WindowOfType<Dialog_LoadTransporters>() != null) throw new Exception("the old window is still open");
                var window = new Dialog_LoadTransporters(map, new List<CompTransporter> { Marked<Thing>("b other ship").TryGetComp<CompTransporter>() }); Find.WindowStack.Add(window); if (!Commands.Began(window)) throw new Exception("this window should show the loading");
                // As it was before the guest's order: it must not take anybody away from the first caravan either.
                var taken = new TransferableOneWay(); taken.things.Add(Marked<Pawn>("b one")); taken.ForceTo(1); window.transferables.Add(taken);
                if (window.TryAccept()) throw new Exception("the host has taken somebody out of a caravan"); break;
            }
            case "place": { Select(on!); new Designator_Install().DesignateSingleCell(BothFree(on!, 0)); if (InstallBlueprintUtility.ExistingBlueprintFor(on!) == null) throw new Exception("the host cannot place it"); break; }
            case "ask for a name": Screens.Ticking = true; try { Find.WindowStack.Add(new Dialog_NamePlayerSettlement((Settlement)map.Parent)); } finally { Screens.Ticking = false; } break;
            case "name": { var window = Open<Dialog_NamePlayerSettlement>(); window.Named("Host Town"); window.Close(doCloseSound: false); break; }
            case "call": Find.TickManager.CurTimeSpeed = TimeSpeed.Normal; Marked<Building_CommsConsole>("b console").GiveUseCommsJob((Pawn)on!, LettersAllies()[0]); break;
            case "hung up": if (Find.WindowStack.WindowOfType<Dialog_Negotiation>() != null) throw new Exception("the talk is on the host's screen"); break;
            case "talks": Open<Dialog_Negotiation>(); break;
            default: if (modPlays.TryGetValue(what, out var act)) { act(on); break; } throw new Exception("what is " + what);
        }
    });
    /// <summary>In every frame of the host.</summary>
    static void PlayAsked()
    {
        if (asked.Count == 0) return;
        var (what, on) = asked.Dequeue();
        // These look at the window that the step before has opened.
        if (what is not ("own window accepts" or "name" or "still wants" or "hung up" or "talks")) CloseAll();
        Play(what, on);
    }

    static void BothForm(Pawn pawn) => TravelForm(new List<TransferableOneWay>(), pawn);
    static void BothLoad(Thing ship)
    {
        var load = ship.TryGetComp<CompTransporter>(); TransporterUtility.InitiateLoading(Gen.YieldSingle(load));
        var row = new TransferableOneWay(); row.things.Add(Marked<Thing>("b freight")); load.AddToTheToLoadList(row, 40);
    }

    /// <summary>Everybody can walk there, also those who come from outside.</summary>
    static IntVec3 BothPlace(IntVec3 near, int radius, Predicate<IntVec3>? fits = null)
    {
        var road = TraverseParms.For(TraverseMode.PassDoors);
        return CellFinder.TryFindRandomCellNear(near, map, radius, c => c.Standable(map) && !c.Fogged(map) && c.GetFirstItem(map) == null && map.reachability.CanReachMapEdge(c, road) && (fits == null || fits(c)), out var cell) ? cell : throw new Exception("no place that can be reached");
    }
    static T BothPut<T>(T thing, string? mark = null, int radius = 18) where T : Thing
    {
        var cell = BothPlace(map.Center, radius); GenSpawn.Spawn(thing, cell, map); map.areaManager.Home[cell] = true; if (mark != null) Mark(thing, mark); return thing;
    }
    static void BothBuild(string def, string mark)
    {
        for (int i = 0; i < 12; i++)
        {
            var made = Build(def); foreach (var cell in made.OccupiedRect().ExpandedBy(2).ClipInsideMap(map)) if (cell.Roofed(map)) map.roofGrid.SetRoof(cell, null);
            if (made.OccupiedRect().ExpandedBy(1).EdgeCells.Any(c => map.reachability.CanReachMapEdge(c, TraverseParms.For(TraverseMode.PassDoors)))) { Mark(made, mark); return; }
        }
        throw new Exception("nobody can get to any " + def);
    }

    static IntVec3 BothFree(Thing thing, int number)
    {
        Select(thing); var tool = new Designator_Install();
        return GenRadial.RadialCellsAround(thing.Position, 12, false).Where(c => c.DistanceTo(thing.Position) > 3 && tool.CanDesignateCell(c).Accepted).Skip(number * 40).First();
    }

    static void BothPrepare()
    {
        Setup("lamp", () => BothBuild("StandingLamp", "b lamp"));
        Setup("people", () => { foreach (string name in new[] { "b one", "b two", "b three", "b four" }) BothPut(Colonist(), name); });
        Setup("freight", () => BothPut(TravelGoods(ThingDefOf.Uranium, 60), "b freight"));
        Setup("ships", () => { foreach (string name in new[] { "b ship", "b other ship" }) BothBuild("PassengerShuttle", name); });
        Setup("portal", () => DarkPortal("b portal"));
        Setup("ideoligion", () => { var ideo = Faction.OfPlayer.ideos.PrimaryIdeo; ideo.Fluid = true; ideo.development.points = ideo.development.NextReformationDevelopmentPoints; if (!ideo.development.CanReformNow) throw new Exception("it cannot be reformed"); });
        Setup("seller", () => BothAble("b seller")); Setup("buyer", () => BothAble("b buyer"));
        Setup("silver", () => { for (int i = 0; i < 40; i++) BothPut(TravelGoods(ThingDefOf.Silver, 500), radius: 25); });
        Setup("trader", () =>
        {
            var visit = IncidentDefOf.TraderCaravanArrival; var parms = StorytellerUtility.DefaultParmsNow(visit.category, map); parms.forced = true; parms.faction = LettersAllies()[0];
            if (!visit.Worker.TryExecute(parms)) throw new Exception("no caravan came");
            Mark(map.mapPawns.AllPawnsSpawned.First(p => p.Faction == parms.faction && p.TraderKind != null), "b trader");
        });
        Setup("console", () =>
        {
            BothBuild("CommsConsole", "b console"); var console = Marked<Building>("b console");
            // Far enough away that the other player's order comes before the talk.
            foreach (string name in new[] { "b caller", "b other caller" })
            {
                var pawn = LettersAble(name); pawn.DeSpawn();
                GenSpawn.Spawn(pawn, BothPlace(console.Position, 60, c => c.DistanceTo(console.Position) > 35), map);
            }
        });
    }
    static void BothAble(string mark) { var pawn = LettersAble(mark); pawn.DeSpawn(); BothPut(pawn); }

    // ---- guest

    static void Meanwhile(string what, Thing? on = null) => Orders.Give("Rehearse", what, on);
    static Tradeable BothRow(Thing on) => TradeSession.deal.AllTradeables.Find(t => t.thingsTrader.Contains(on)) ?? throw new Exception(on + " is not for sale");
    static Tradeable? BothRowNow(int id) => TradeSession.deal?.AllTradeables.Find(t => t.thingsTrader.Exists(x => x.thingIDNumber == id));

    /// <summary>Goes through the steps one after the other, each as soon as it can.</summary>
    static Func<bool> Then(params Func<bool>[] steps) { int at = 0; return () => { for (; at < steps.Length; at++) { stuck = $"at step {at + 1} of {steps.Length}"; if (!steps[at]()) return false; } stuck = null; return true; }; }
    /// <summary>Which step of the case it waits for, for the report.</summary>
    static string? stuck, chosen;
    static Func<bool> Once(Action act) { bool did = false; return () => { if (!did) { did = true; act(); } return true; }; }

    static IEnumerable<Case> BothCases()
    {
        const string loads = "RimCoop.Commands::LoadTransporters", enters = "RimCoop.Commands::EnterPortal", trades = "RimCoop.Commands::Trade";
        static int Lord(string mark) => Marked<Pawn>(mark).GetLord()?.loadID ?? -1;
        static List<TransferableOneWay>? Loading(string mark) => Marked<Thing>(mark).TryGetComp<CompTransporter>().leftToLoad;
        static bool Freight(List<TransferableOneWay>? list) => list?.Any(t => t.things.Contains(Marked<Thing>("b freight"))) ?? false;

        // ---- the same people in two caravans
        int lord = -1; Dialog_FormCaravan form = null!;
        yield return new("host: a caravan with somebody who has just been taken", () =>
        {
            form = new Dialog_FormCaravan(map); Find.WindowStack.Add(form); TravelRow(form.transferables, Marked<Pawn>("b one")).AdjustTo(1); form.Notify_TransferablesChanged();
            Meanwhile("caravan", Marked<Pawn>("b one"));
        }, Then(() => (lord = Lord("b one")) >= 0, Once(() =>
        {
            if (form.TryFormAndSendCaravan()) throw new Exception("it has gone through"); if (form.transferables.Exists(r => r.things.Contains(Marked<Pawn>("b one")))) throw new Exception("still on the list");
        }), () => Lord("b one") == lord && sent.All(s => !s.Contains("FormCaravan"))), 12);
        yield return new("refused: RimCoop.Commands::FormCaravan", () =>
        {
            var start = CaravanExitMapUtility.BestExitTileToGoTo(TravelFree(map.Tile, 3), map);
            Orders.Give("FormCaravan", map, new List<List<Thing>> { new() { Marked<Pawn>("b one") }, new() { Marked<Pawn>("b two") } }, new List<int> { 1, 1 }, start, TravelFree(map.Tile, 3), IntVec3.Invalid);
        }, () => Lord("b one") == lord && Lord("b two") < 0, 12);

        // ---- the same ship
        Dialog_LoadTransporters load = null!;
        yield return new("host: a ship that somebody else is loading by now", () =>
        {
            load = new Dialog_LoadTransporters(map, new List<CompTransporter> { Marked<Thing>("b ship").TryGetComp<CompTransporter>() }); Find.WindowStack.Add(load);
            TravelRow(load.transferables, Marked<Pawn>("b two")).AdjustTo(1); Meanwhile("load", Marked<Thing>("b ship"));
        }, Then(() => Freight(Loading("b ship")), Once(() =>
        {
            if (load.TryAccept()) throw new Exception("it has gone through"); if (Find.WindowStack.Windows.Contains(load)) throw new Exception("the old window is still open");
        }), () => Freight(Loading("b ship"))), 12);
        yield return new("refused: " + loads, () => Orders.Give("LoadTransporters", map, new List<Thing> { Marked<Thing>("b ship") }, new List<List<Thing>> { new() { Marked<Pawn>("b two") } }, new List<int> { 1 }, false),
            () => Freight(Loading("b ship")) && Lord("b two") < 0, 12);
        // Opened while it is being loaded: that is what the window is for.
        yield return new(loads, () =>
        {
            Find.WindowStack.Add(load = new Dialog_LoadTransporters(map, new List<CompTransporter> { Marked<Thing>("b ship").TryGetComp<CompTransporter>() }));
            TravelRow(load.transferables, Marked<Pawn>("b two")).AdjustTo(1); if (!load.TryAccept()) throw new Exception("not accepted"); load.Close(doCloseSound: false);
        }, () => Freight(Loading("b ship")) && Lord("b two") >= 0, 12);
        yield return new("RimCoop.Commands::Rehearse + " + loads, () =>
        {
            Meanwhile("own window", Marked<Thing>("b other ship"));
            Find.WindowStack.Add(load = new Dialog_LoadTransporters(map, new List<CompTransporter> { Marked<Thing>("b other ship").TryGetComp<CompTransporter>() }));
        }, Then(() => since != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(since).TotalSeconds > 1, Once(() =>
        {
            TravelRow(load.transferables, Marked<Pawn>("b three")).AdjustTo(1); if (!load.TryAccept()) throw new Exception("not accepted"); load.Close(doCloseSound: false); Meanwhile("own window accepts");
        }), () => System.Diagnostics.Stopwatch.GetElapsedTime(since).TotalSeconds > 3 && Lord("b three") >= 0), 12);

        // ---- the same gate
        Dialog_EnterPortal enter = null!;
        yield return new("host: a gate that somebody else sends things through by now", () =>
        {
            enter = new Dialog_EnterPortal(Marked<MapPortal>("b portal")); Find.WindowStack.Add(enter); Meanwhile("portal");
        }, Then(() => Freight(Marked<MapPortal>("b portal").leftToLoad), Once(() =>
        {
            TravelRow(enter.transferables, Marked<Pawn>("b four")).AdjustTo(1);
            if (enter.TryAccept()) throw new Exception("it has gone through"); if (Find.WindowStack.Windows.Contains(enter)) throw new Exception("the old window is still open");
        }), () => Freight(Marked<MapPortal>("b portal").leftToLoad)), 12);
        yield return new("refused: " + enters, () => Orders.Give("EnterPortal", Marked<MapPortal>("b portal"), new List<List<Thing>> { new() { Marked<Pawn>("b four") } }, new List<int> { 1 }, false),
            () => Freight(Marked<MapPortal>("b portal").leftToLoad), 12);
        // Both have the window open while things are going through already.
        yield return new("refused: " + enters, () =>
        {
            Find.WindowStack.Add(enter = new Dialog_EnterPortal(Marked<MapPortal>("b portal"))); Meanwhile("portal again", Marked<Pawn>("b caller"));
        }, Then(() => Lord("b caller") >= 0 && !Find.WindowStack.Windows.Contains(enter), Once(() =>
            Orders.Give("EnterPortal", Marked<MapPortal>("b portal"), new List<List<Thing>> { new() { Marked<Pawn>("b four") } }, new List<int> { 1 }, true)), () => refused.Count > 0, () => Lord("b caller") >= 0 && Lord("b four") < 0), 12);
        // Somebody who belongs to a caravan by now.
        yield return new("refused: " + enters, () => { }, Then(() => System.Diagnostics.Stopwatch.GetElapsedTime(since).TotalSeconds > 3.5, Once(() =>
            Orders.Give("EnterPortal", Marked<MapPortal>("b portal"), new List<List<Thing>> { new() { Marked<Pawn>("b one") } }, new List<int> { 1 }, true)), () => refused.Count > 0, () => Lord("b one") == lord), 12);
        // ---- the same furniture is put somewhere else: the last place counts
        IntVec3 place = default; Blueprint_Install? Placed() => InstallBlueprintUtility.ExistingBlueprintFor(Marked<Building>("b lamp"));
        int Plans() => map.listerThings.AllThings.OfType<Blueprint_Install>().Count(b => b.MiniToInstallOrBuildingToReinstall == Marked<Building>("b lamp"));
        yield return new("Designator_Install", () => Meanwhile("place", Marked<Building>("b lamp")),
            Then(() => Placed() != null, Once(() => { place = BothFree(Marked<Building>("b lamp"), 1); new Designator_Install().DesignateSingleCell(place); }), () => Placed()?.Position == place && Plans() == 1), 12);
        yield return new("host: the furniture that the guest has placed is placed by the host", () => Meanwhile("place", Marked<Building>("b lamp")), () => Placed() is { } now && now.Position != place && Plans() == 1, 12);
        // Somebody means harm: the host has to say no and play on.
        yield return new("refused: RimCoop.Commands::ReformIdeo", () =>
            Orders.Give("ReformIdeo", Faction.OfPlayer.ideos.PrimaryIdeo, "<f><li Class=\"Ideo\"><def>" + string.Concat(Enumerable.Repeat("<a>", 60000)) + string.Concat(Enumerable.Repeat("</a>", 60000)) + "</def></li></f>"), () => true, 6);

        // ---- the same trader
        int first = 0, second = 0; string kind = "";
        yield return new("RimCoop.Commands::Rehearse + " + trades, () =>
        {
            Find.WindowStack.Add(new Dialog_Trade(Marked<Pawn>("b buyer"), Marked<Pawn>("b trader")));
            var rows = TradeSession.deal.AllTradeables.Where(t => !t.IsCurrency && t.thingsTrader.Count > 0 && t.AnyThing is not Pawn && t.thingsColony.Count == 0 && t.CountHeldBy(Transactor.Trader) >= 3).ToList();
            if (rows.Count < 2) throw new Exception("the trader has only " + string.Join(", ", TradeSession.deal.AllTradeables.Select(t => t.Label)));
            var cheap = rows.OrderBy(t => t.GetPriceFor(TradeAction.PlayerBuys) * t.CountHeldBy(Transactor.Trader)).Take(2).ToList(); cheap[0].AdjustTo(2); cheap[1].AdjustTo(3);
            first = cheap[0].FirstThingTrader.thingIDNumber; second = cheap[1].FirstThingTrader.thingIDNumber; kind = cheap[1].ThingDef.defName;
            Meanwhile("buy all", cheap[0].FirstThingTrader);
        }, Then(() => Messages.liveMessages.Any(m => m.text == "RimCoop.GoodsChanged".Translate()), Once(() =>
        {
            if (BothRowNow(first) is { CountToTransfer: not 0 } gone) throw new Exception("still on the list: " + gone.Label);
            if (BothRowNow(second)?.CountToTransfer != 3) throw new Exception("the other amount is gone");
            if (!TradeSession.deal.TryExecute(out bool traded) || !traded) throw new Exception("not bought");
        }), () => map.listerThings.AllThings.Any(t => t.GetInnerIfMinified().def.defName == kind)), 15);
        // The other list shows more than there is.
        yield return new("refused: " + trades, () =>
        {
            Find.WindowStack.Add(new Dialog_Trade(Marked<Pawn>("b buyer"), Marked<Pawn>("b trader")));
            var row = TradeSession.deal.AllTradeables.Where(t => !t.IsCurrency && t.thingsTrader.Count > 0 && t.AnyThing is not Pawn && t.GetMaximumToTransfer() is > 0 and < 400).OrderBy(t => t.GetPriceFor(TradeAction.PlayerBuys)).First();
            first = row.FirstThingTrader.thingIDNumber; second = row.GetMaximumToTransfer(); row.ForceTo(second + 1); TradeSession.deal.UpdateCurrencyCount();
            if (TradeSession.deal.TryExecute(out _)) throw new Exception("it has gone through");
        }, () => BothRowNow(first)?.CountToTransfer == second && Messages.liveMessages.Any(m => m.text == "RimCoop.GoodsChanged".Translate()), 12);
        // The host is looking at the list while the guest buys something else.
        yield return new("RimCoop.Commands::Rehearse + " + trades, () =>
        {
            Find.WindowStack.Add(new Dialog_Trade(Marked<Pawn>("b buyer"), Marked<Pawn>("b trader")));
            var rows = TradeSession.deal.AllTradeables.Where(t => !t.IsCurrency && t.thingsTrader.Count > 0 && t.AnyThing is not Pawn).OrderBy(t => t.GetPriceFor(TradeAction.PlayerBuys)).Take(2).ToList();
            Meanwhile("wants", rows[0].FirstThingTrader); rows[1].AdjustTo(1); if (!TradeSession.deal.TryExecute(out bool traded) || !traded) throw new Exception("not bought"); Meanwhile("still wants", rows[0].FirstThingTrader);
        }, () => System.Diagnostics.Stopwatch.GetElapsedTime(since).TotalSeconds > 2, 12);

        // ---- all are asked for the same name
        yield return new("host: somebody else has given the name", () => Meanwhile("ask for a name"), Then(() => Find.WindowStack.WindowOfType<Dialog_GiveName>() != null, Once(() => Meanwhile("name")),
            () => Find.WindowStack.WindowOfType<Dialog_GiveName>() == null && ((Settlement)map.Parent).Name == "Host Town"), 12);
        yield return new("refused: RimWorld.NamePlayerSettlementDialogUtility::Named", () => NamePlayerSettlementDialogUtility.Named((Settlement)map.Parent, "Late Town"), () => ((Settlement)map.Parent).Name == "Host Town", 6);

        // ---- the same call: whoever asks last gets the talk
        yield return new("RimCoop.Commands::Rehearse + Verse.AI.Pawn_JobTracker::TryTakeOrderedJob", () => Meanwhile("call", Marked<Pawn>("b caller")),
            Then(() => Marked<Pawn>("b caller").CurJobDef == JobDefOf.UseCommsConsole, Once(() => RightClick(Marked<Pawn>("b caller"), Marked<Thing>("b console"), LettersAllies()[0].Name)),
                () => Find.WindowStack.WindowOfType<Dialog_Negotiation>() != null, Once(() => Meanwhile("hung up"))), 40);
        yield return new("host: a call that the host has asked for last", () => RightClick(Marked<Pawn>("b other caller"), Marked<Thing>("b console"), LettersAllies()[0].Name),
            Then(() => Marked<Pawn>("b other caller").CurJobDef == JobDefOf.UseCommsConsole, Once(() => Meanwhile("call", Marked<Pawn>("b other caller"))),
                () => Messages.liveMessages.Any(m => m.text == "RimCoop.HostDecides".Translate()) ? true : Find.WindowStack.WindowOfType<Dialog_Negotiation>() != null ? throw new Exception("the talk is on the guest's screen") : false, Once(() => Meanwhile("talks"))), 40);
        yield return new("host: end", () => { }, () => System.Diagnostics.Stopwatch.GetElapsedTime(since).TotalSeconds > 1);
    }
}
