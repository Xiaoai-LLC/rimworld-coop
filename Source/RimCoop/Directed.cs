using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimCoop;

/// <summary>
/// Development only (-coopdirect=AREA on both sides): one case for every order that the automatic player hardly
/// ever finds. The host sets up what is needed, then the guest does in its interface what a player would do, and
/// looks whether the result comes back from the host.
/// </summary>
internal static partial class Directed
{
    /// <param name="Order">The order as it is called in Lists/orders.tsv, without its parameters. Several with " + " between them. With "host: " before it, it is something that only the host does and the guest has to see.</param>
    /// <param name="Act">What the player does: runs on the guest, as if its interface ran.</param>
    /// <param name="Done">Whether the guest's own world shows the result. Asked until it is true or the time is up.</param>
    internal sealed record Case(string Order, Action Act, Func<bool> Done, float Seconds = 5f);

    internal static readonly string? Area = GenCommandLine.TryGetCommandLineArg("coopdirect", out var area) && !GenCommandLine.CommandLineArgPassed("coopwatch") ? area : null; // -coopwatch: another guest that only looks on
    static Map map = null!;
    static readonly List<string> bad = new(), good = new(); static readonly List<string> sent = new(); static readonly List<string> refused = new(); static readonly List<string> troubles = new();
    static IEnumerator<Case>? cases; static Case? now; static long since, woken; static int settled; static bool over; static float wait;
    internal static bool Finished => over;

    static T Try<T>(string what, Func<T> get) { try { return get(); } catch (Exception e) { throw new Exception(what + ": " + (e.InnerException ?? e).Message, e); } }

    // ---- host

    static void Setup(string what, Action build)
    {
        RimCoopMod.Say("directed: " + what);
        try { build(); } catch (Exception e) { RimCoopMod.Say($"DIRECT SETUP {what}: {(e.InnerException ?? e).ToString().Split('\n').Take(4).Aggregate((a, b) => a + b)}"); }
    }

    internal static void Prepare()
    {
        map = Find.CurrentMap; Rand.PushState(77);
        try { (AccessTools.Method(typeof(Directed), Area + "Prepare") ?? throw new MissingMethodException(Area + "Prepare")).Invoke(null, null); } finally { Rand.PopState(); }
        RimCoopMod.Say($"directed cases of {Area} are ready");
    }

    static bool hosted, hostedAgain;
    /// <summary>What the host does once the guest is there, when the area has a method for it.</summary>
    internal static void HostFrame(double t)
    {
        PlayAsked();
        if (!hosted && t >= 1.5) { hosted = true; AccessTools.Method(typeof(Directed), Area + "Host")?.Invoke(null, null); }
        // By then the guest has made its pictures.
        if (!hostedAgain && t >= 12) { hostedAgain = true; AccessTools.Method(typeof(Directed), Area + "HostLater")?.Invoke(null, null); }
    }

    /// <summary>The guest finds the thing again by this name.</summary>
    static T Mark<T>(T thing, string name) where T : Thing { (thing.questTags ??= new List<string>()).Add("coop:" + name); return thing; }

    static IntVec3 Near(IntVec3 cell, int radius = 12) => CellFinder.RandomClosewalkCellNear(cell, map, radius);
    static Pawn Colonist(DevelopmentalStage stage = DevelopmentalStage.Adult, XenotypeDef? kind = null, float? age = null) =>
        PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer, forceGenerateNewPawn: true, mustBeCapableOfViolence: stage == DevelopmentalStage.Adult, fixedBiologicalAge: age, forcedXenotype: kind, developmentalStages: stage));
    static T Put<T>(T thing, IntVec3? at = null, int radius = 14) where T : Thing { GenSpawn.Spawn(thing, Near(at ?? map.Center, radius), map); return thing; }

    static int spot;
    /// <summary>81 places in a square, and when those are full, others between them.</summary>
    static IntVec3 Spot() => map.Center + new IntVec3((spot % 9 - 4) * 11 + spot / 81 * 4, 0, (spot / 9 % 9 - 4) * 11 + spot / 81 * 3);
    /// <summary>Puts a building of the colony on a clean piece of floor of its own.</summary>
    static Thing Build(string def, string? mark = null, ThingDef? stuff = null)
    {
        var kind = ThingDef.Named(def); var size = kind.Size;
        for (; spot < 400; spot++)
        {
            var cell = Spot();
            var rect = GenAdj.OccupiedRect(cell, Rot4.North, size).ExpandedBy(2);
            if (!rect.InBounds(map) || rect.Cells.Any(c => map.edificeGrid[c] is { def.building.isNaturalRock: false } || c.GetFirstPawn(map) != null || c.GetThingList(map).Any(t => t.questTags != null))) continue;
            spot++;
            foreach (var c in rect.Cells.ToList()) { foreach (var thing in c.GetThingList(map).ToList()) if (thing.def.destroyable) thing.Destroy(); map.terrainGrid.SetTerrain(c, TerrainDefOf.Concrete); map.roofGrid.SetRoof(c, null); map.fogGrid.Unfog(c); }
            var made = ThingMaker.MakeThing(kind, kind.MadeFromStuff ? stuff ?? GenStuff.DefaultStuffFor(kind) : null); if (kind.CanHaveFaction) made.SetFactionDirect(Faction.OfPlayer);
            GenSpawn.Spawn(made, cell, map, Rot4.North);
            if (made.TryGetComp<CompRefuelable>() is { } fuel) fuel.Refuel(fuel.Props.fuelCapacity / 2);
            if (made.TryGetComp<CompPowerTrader>() is { } power) power.PowerOn = true;
            if (mark != null) Mark(made, mark);
            return made;
        }
        throw new Exception("no room left for " + def);
    }

    // ---- guest

    static IEnumerable<Thing> Everything()
    {
        var all = new List<Thing>();
        foreach (var one in Find.Maps) { ThingOwnerUtility.GetAllThingsRecursively(one, all, allowUnreal: true); foreach (var thing in all) yield return thing; }
        foreach (var caravan in Find.WorldObjects.Caravans) foreach (var thing in caravan.AllThings.Concat(caravan.PawnsListForReading).ToList()) yield return thing;
        foreach (var pawn in Find.WorldPawns.AllPawnsAliveOrDead) yield return pawn;
    }
    static T Marked<T>(string name) where T : Thing => Everything().FirstOrDefault(t => t.questTags?.Contains("coop:" + name) ?? false) as T ?? throw new Exception($"nothing is marked {name}");
    static bool Exists(string name) => Everything().Any(t => t.questTags?.Contains("coop:" + name) ?? false);

    static void Select(params object[] what)
    {
        if (what[0] is WorldObject) { CameraJumper.TryShowWorld(); Find.WorldSelector.ClearSelection(); foreach (WorldObject one in what) Find.WorldSelector.Select(one, playSound: false); return; }
        CameraJumper.TryHideWorld(); Find.Selector.ClearSelection(); foreach (var one in what) Find.Selector.Select(one, playSound: false, forceDesignatorDeselect: false);
    }

    static IEnumerable<Gizmo> Gizmos(object of) => of switch { Thing t => t.GetGizmos(), Zone z => z.GetGizmos(), WorldObject w => w.GetGizmos(), Plan p => p.GetGizmos(), _ => throw new Exception("no gizmos on " + of) };

    static Delegate? ActionOf(Gizmo gizmo) => gizmo switch { Command_Action a => a.action, Command_Toggle t => t.toggleAction, Command_Target g => g.action, _ => null };

    /// <summary>Selects something and presses the button whose label, or whose action's name in the game's code, contains the text.</summary>
    static Gizmo Click(object of, string text)
    {
        Select(of); var all = Gizmos(of).ToList();
        var gizmo = all.Find(g => ActionOf(g)?.Method is { } m && $"{m.DeclaringType}.{m.Name}".Contains(text)) ?? all.Find(g => g is Command c && (c.LabelCap ?? "").ToString().Contains(text, StringComparison.OrdinalIgnoreCase)) ?? all.Find(g => g.GetType().Name == text)
            ?? throw new Exception($"{of} has no button '{text}', only: {string.Join(" | ", all.Select(g => (g as Command)?.LabelCap + " " + ActionOf(g)?.Method.Name))}");
        if (gizmo.Disabled) throw new Exception($"the button '{text}' of {of} is disabled: {gizmo.disabledReason}");
        gizmo.ProcessInput(new Event { type = EventType.Used }); return gizmo;
    }

    /// <summary>Chooses from the menu that is open.</summary>
    static void Choose(string text)
    {
        var menu = Find.WindowStack.WindowOfType<FloatMenu>() ?? throw new Exception("no menu is open"); Choose(menu.options, text, menu);
    }
    static void Choose(List<FloatMenuOption> options, string text, FloatMenu? menu = null)
    {
        var usable = options.Where(o => !o.Disabled && o.action != null).ToList();
        var one = usable.Find(o => o.Label.Contains(text, StringComparison.OrdinalIgnoreCase)) ?? usable.Find(o => $"{o.action.Method.DeclaringType}.{o.action.Method.Name}".Contains(text))
            ?? throw new Exception($"the menu has no '{text}', only: {string.Join(" | ", options.Select(o => o.Label + (o.Disabled ? " (off)" : " " + o.action?.Method.Name)))}");
        chosen = one.Label; one.Chosen(false, menu); menu?.Close(doCloseSound: false);
    }

    /// <summary>Right-clicks something with a colonist and chooses from the menu.</summary>
    static void RightClick(Pawn pawn, LocalTargetInfo target, string text)
    {
        Select(pawn); Choose(FloatMenuMakerMap.GetOptions(new List<Pawn> { pawn }, target.CenterVector3, out _), text);
    }

    /// <summary>The window of this kind that is open.</summary>
    static T Open<T>() where T : Window => Find.WindowStack.WindowOfType<T>() ?? throw new Exception(typeof(T).Name + " is not open");
    /// <summary>Presses OK in a question that the game asks, or another button by its text.</summary>
    static void Confirm(string? button = null)
    {
        if (Find.WindowStack.WindowOfType<Dialog_MessageBox>() is { } box)
        {
            bool second = button != null && (box.buttonBText ?? "").Contains(button, StringComparison.OrdinalIgnoreCase);
            var act = second ? box.buttonBAction : box.buttonAAction; box.Close(doCloseSound: false); act?.Invoke(); return;
        }
        if (Find.WindowStack.WindowOfType<Dialog_Confirm>() is { } confirm) { var act = confirm.onConfirm; confirm.Close(doCloseSound: false); act?.Invoke(); return; }
        throw new Exception("nothing is being asked");
    }
    /// <summary>A letter of the stack, by a part of its label, and one of its answers.</summary>
    static void Answer(string letter, string text)
    {
        var one = Find.LetterStack.LettersListForReading.Find(l => l.Label.ToString().Contains(letter)) as ChoiceLetter ?? throw new Exception($"no letter {letter}, only: {string.Join(" | ", Find.LetterStack.LettersListForReading.Select(l => $"{l.GetType().Name} {l.Label}"))}");
        var choice = one.Choices.FirstOrDefault(c => !c.disabled && (c.text.Contains(text, StringComparison.OrdinalIgnoreCase) || c.action != null && $"{c.action.Method.DeclaringType}.{c.action.Method.Name}".Contains(text))) ?? throw new Exception($"the letter has no '{text}', only: {string.Join(" | ", one.Choices.Select(c => c.text + (c.disabled ? " (off)" : " " + c.action?.Method.Name)))}");
        choice.action?.Invoke();
    }

    internal static void Heard(string? problem) { if (problem != null) refused.Add(problem); }

    static void CloseAll()
    {
        if (Find.Targeter.IsTargeting) Find.Targeter.StopTargeting(); if (Find.WorldTargeter.IsTargeting) Find.WorldTargeter.StopTargeting(); if (Find.TilePicker.Active) Find.TilePicker.StopTargeting();
        Find.DesignatorManager.Deselect();
        foreach (var window in Find.WindowStack.Windows.Where(w => w is not ImmediateWindow && w.layer != WindowLayer.GameUI).ToList()) window.Close(doCloseSound: false);
        if (Find.MainTabsRoot.OpenTab != null) Find.MainTabsRoot.EscapeCurrentTab(playSound: false);
    }

    static T ByHand<T>(Func<T> act) { Event.current ??= new Event { type = EventType.Used }; Orders.Interface = true; try { return act(); } finally { Orders.Interface = false; } }

    /// <summary>Called in every frame of the guest until all cases are through.</summary>
    internal static void Frame()
    {
        if (over) return;
        if (cases == null)
        {
            map = Find.CurrentMap; Orders.Watch = text => sent.Add(text.Split(' ')[0]);
            new Harmony("rimcoop.directed").Patch(AccessTools.Method(typeof(Log), nameof(Log.Error), new[] { typeof(string) }), prefix: new HarmonyMethod(typeof(Directed), nameof(Trouble)));
            cases = ((IEnumerable<Case>)(AccessTools.Method(typeof(Directed), Area + "Cases") ?? throw new MissingMethodException(Area + "Cases")).Invoke(null, null)!).GetEnumerator();
        }
        if (Stopwatch.GetElapsedTime(since).TotalSeconds < wait) return;
        if (now != null)
        {
            bool done; string? why = null;
            try { done = ByHand(now.Done); } catch (Exception e) { done = false; why = (e.InnerException ?? e).Message; }
            double time = Stopwatch.GetElapsedTime(since).TotalSeconds;
            // "refused: " in front: the host has to say no to it.
            bool no = now.Order.StartsWith("refused: ", StringComparison.Ordinal); var missing = (no ? now.Order[9..] : now.Order).Split(" + ").Where(o => !now.Order.StartsWith("host: ", StringComparison.Ordinal) && !sent.Any(s => Same(s, o))).ToList();
            // Something has stopped the game after the case began, such as a letter about an attack.
            if (time > 1.5 && Find.TickManager.CurTimeSpeed == TimeSpeed.Paused && Stopwatch.GetElapsedTime(woken).TotalSeconds > 1) { woken = Stopwatch.GetTimestamp(); ByHand(() => { Find.TickManager.CurTimeSpeed = TimeSpeed.Superfast; return true; }); }
            // Everything asked for twice: it has to come out the same, and the second one may be refused. That one takes a moment longer.
            if ((!done || missing.Count > 0 || no && refused.Count == 0) && (no || refused.Count == 0 || Intents.Twice) && time < now.Seconds) return;
            if (Intents.Twice && done && settled++ < 30) return;
            string facts = $"{now.Order}: {(missing.Count > 0 ? "not sent " + string.Join(", ", missing) + ", " : "")}{(done ? "result seen" : "no result")} after {time:N1}s{(!done && stuck != null ? ", " + stuck : "")}{(!done && chosen != null ? $", chose '{chosen}'" : "")}{(why != null ? ", " + why : "")}{(refused.Count > 0 ? ", refused: " + string.Join(", ", refused) : "")}, sent {(sent.Count == 0 ? "nothing" : string.Join(", ", sent.Distinct()))}{(troubles.Count > 0 ? ", errors: " + string.Join(" / ", troubles.Take(3)) : "")}";
            End(done && missing.Count == 0 && (Intents.Twice && !no || refused.Count > 0 == no) && troubles.Count == 0, facts); return;
        }
        sent.Clear(); refused.Clear(); troubles.Clear(); settled = 0; stuck = chosen = null;
        try { if (!ByHand(cases.MoveNext)) { over = true; return; } }
        catch (Exception e) { bad.Add("the list of cases ends early: " + e); over = true; return; }
        now = cases.Current; since = Stopwatch.GetTimestamp(); wait = 0;
        // Some of what a case does stops the game, and the next one may need somebody to walk.
        if (Find.TickManager.CurTimeSpeed == TimeSpeed.Paused) ByHand(() => { Find.TickManager.CurTimeSpeed = TimeSpeed.Superfast; return true; });
        try { ByHand(() => { now.Act(); return true; }); }
        catch (Exception e) { End(false, $"{now.Order}: could not be done, {(e.InnerException ?? e).Message.Replace('\n', ' ')} at {(e.InnerException ?? e).StackTrace?.Split('\n').FirstOrDefault(l => l.Contains("Directed."))?.Trim()}"); }
    }

    static bool Same(string sent, string wanted) => sent == wanted || sent.EndsWith("." + wanted, StringComparison.Ordinal) || sent.EndsWith("::" + wanted, StringComparison.Ordinal);
    static void Trouble(string __0) => troubles.Add(__0.Split('\n')[0]);
    static void End(bool pass, string facts)
    {
        if (!pass && Messages.liveMessages.Count > 0) facts += ". On the screen: " + string.Join(" | ", Messages.liveMessages.Select(m => m.text));
        (pass ? good : bad).Add(facts); RimCoopMod.Say($"DIRECT {(pass ? "ok  " : "FAIL")} {facts}"); now = null; since = Stopwatch.GetTimestamp(); wait = 0.25f;
        try { ByHand(() => { CloseAll(); return true; }); } catch (Exception e) { RimCoopMod.Say("DIRECT closing: " + e.Message); }
    }

    internal static string Report() => $"direct {Area}: {good.Count} fine, {bad.Count} not{(over ? "" : ", NOT FINISHED at " + now?.Order)}{string.Concat(bad.Select(b => "\n  FAIL " + b))}{string.Concat(good.Select(b => "\n  ok " + b))}";
}
