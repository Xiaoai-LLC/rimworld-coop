using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace RimCoop;

/// <summary>
/// Two players press the same button at the same moment, or one presses it twice before the answer is there. The game's own
/// orders are looked at one by one in <see cref="Specials"/>. Those of other mods are far too many for that, so here is what
/// holds for all of them. What costs something and is asked for in a window has a line of its own in Lists/conditions.tsv.
/// </summary>
internal static class OnceOnly
{
    /// <summary>What an order looks at besides what it is given.</summary>
    [Flags] internal enum Looks : byte { None = 0, Selection = 1, Map = 2, Mouse = 4 }

    // ---- two players meant the same thing

    sealed record Heard(Guest Who, int As, int Number, int Lane, byte[] Said) { internal long At = Stopwatch.GetTimestamp(); internal bool Carried, Refused; internal Action<Codec>? Reply;
        /// <summary>Whom this one has stood for already, with the number of their order. A second click of theirs is a second wish.</summary>
        internal readonly Dictionary<(Guest, int As), int> Stood = new(); }
    static readonly List<Heard> heard = new();
    /// <summary>This order, and the one of the other player that stands for it.</summary>
    static Heard? mine, twin;
    /// <summary>For the tests: which copy of the order this is. Each has to be followed by itself.</summary>
    internal static int Lane { get; private set; }
    static (Guest? Who, int Number) last;
    /// <summary>For the tests: one guest plays two of them. What it gives from now on counts as from another one.</summary>
    internal static int As;
    internal static void Begin(Guest who, int number) { Lane = number >> 30 | (last == (who, number) ? 2 : 0) | As << 2; last = (who, number); RemoteHand.Number = number & ~(1 << 30); mine = twin = null; }
    internal static int Dropped, Gone;

    // ---- one click, several orders

    static readonly Dictionary<(Guest, int Lane), (int Click, MethodBase? Button)> clicks = new();
    /// <summary>Counts what this player has clicked. A click that needs several orders gives them all in one picture.</summary>
    internal static int Click { get; private set; }
    internal static void Clicked(bool again)
    {
        if (RemoteHand.Who is not { } who) return;
        var (click, button) = clicks.GetValueOrDefault((who, Lane)); if (!again) (click, button) = (click + 1, null);
        clicks[(who, Lane)] = (click, button); Click = click;
    }
    /// <summary>
    /// One click on a button counts for everything that is selected. Some mods do it for all of them at once, and then the
    /// button of the second is off already: it has been done, or has been refused with the first.
    /// </summary>
    internal static bool Grouped(MethodBase button)
    {
        if (RemoteHand.Who is not { } who) return false;
        var (click, last) = clicks.GetValueOrDefault((who, Lane)); clicks[(who, Lane)] = (click, button); return last == button;
    }

    // ---- the same thing twice

    /// <summary>The same player has just asked for the same. That may be meant, but when it cannot be done any more, it has been done and nobody has to be told.</summary>
    internal static bool Repeated;

    /// <summary>
    /// Whether another player has just asked for exactly this, and this one cannot have seen it yet: what happened there takes a
    /// moment to be sent, the way there and back, and nobody answers what they see in no time at all.
    /// </summary>
    internal static bool Meant(Orders.Order order, object? self, IEnumerable<object?> args)
    {
        mine = twin = null;
        // The test's own command is given twice only because everything is.
        bool rehearsal = order.Name == "RimCoop.Commands::Rehearse";
        Repeated = false;
        if (!order.FromMod && !rehearsal || RemoteHand.Who is not { } who) return false;
        // Written down anew: in the message, whatever was selected there is only named by its place in that list.
        var body = new MemoryStream(); using var w = new BinaryWriter(body); var codec = new Codec(w); w.Write(order.Index);
        try { codec.Write(self); foreach (var one in args) codec.Write(one); } catch (Codec.Problem) { return false; }
        // It does not say whom it is about, because it looks at what this player has selected, or where they are.
        if ((order.LooksAt & Looks.Selection) != 0) foreach (string id in Find.Selector.selected.Concat(Find.WorldSelector.selected).OfType<ILoadReferenceable>().Select(o => o.GetUniqueLoadID()).OrderBy(i => i, StringComparer.Ordinal)) w.Write(id);
        if ((order.LooksAt & Looks.Map) != 0) w.Write(Find.CurrentMap?.uniqueID ?? -1);
        if ((order.LooksAt & Looks.Mouse) != 0) { var cell = RemoteHand.Click.ToIntVec3(); w.Write(cell.x); w.Write(cell.z); }
        w.Flush(); var said = body.ToArray();
        double blind = 0.5 + Math.Max(who.Peer.RoundTripTime, 2 * Net.Lag) / 1000;
        heard.RemoveAll(h => Stopwatch.GetElapsedTime(h.At).TotalSeconds > 5);
        // The same number twice from one player is the test that stands for two (-cooptwice).
        var same = heard.Where(h => Stopwatch.GetElapsedTime(h.At).TotalSeconds < blind && h.Said.AsSpan().SequenceEqual(said)).ToList(); bool copy = (Lane & 3) == 2;
        Repeated = same.Exists(h => h.Who == who && h.As == As || h.Stood.ContainsKey((who, As)));
        // Some have to be carried out both times, and look themselves at what is left to do.
        if (!Conditions.Each(order) && same.Find(h => (h.Who != who || h.As != As) && !h.Refused && (!h.Stood.TryGetValue((who, As), out int number) || copy && number == RemoteHand.Number)
            || copy && h.Number == RemoteHand.Number || rehearsal && h.Lane != Lane) is { } other)
        {
            if (other.Who != who || other.As != As) other.Stood[(who, As)] = RemoteHand.Number;
            Dropped++; twin = other; return true;
        }
        heard.Add(mine = new(who, As, RemoteHand.Number, Lane, said));
        return false;
    }
    /// <summary>The order was not refused.</summary>
    /// <param name="reply">What the player who waits for it is told.</param>
    internal static void Carried(Action<Codec>? reply)
    {
        if (mine == null) return;
        // Nobody can have seen anything of it before it was done, and some take the host seconds.
        mine.Carried = true; mine.Reply = reply; mine.At = Stopwatch.GetTimestamp();
    }
    /// <summary>The order was refused, perhaps only because of what that player still saw. The next one is looked at by itself.</summary>
    internal static void No() { if (mine != null) mine.Refused = true; }
    /// <summary>Whoever meant the same hears the same.</summary>
    internal static Action<Codec>? TwinReply => twin == null ? null : twin.Carried ? twin.Reply : throw new RemoteHand.Refusal("RimCoop.Changed", ", and so was that of the other player");
    internal static void Reset() { heard.Clear(); mine = twin = null; clicks.Clear(); pressed = null; last = default; Lane = As = 0; }

    // ---- the button is no longer there

    static Gizmo? pressed;
    internal static void Press(Gizmo? button) { pressed = button; if (button is Command_Action { action.Target: { } closure }) PermitButton.Press(closure); }

    /// <summary>Guest: the order is what a button of something selected does, and this game finds that button there. So will the host, if nothing has happened.</summary>
    internal static bool IsButton(Orders.Order? order, object? self) => order is { FromMod: true } && pressed != null && ActionOf(pressed)?.Method == order.Method && Usable(order.Method, self) == true;

    static Delegate? ActionOf(Gizmo button) => button switch { Command_Action one => one.action, Command_Toggle one => one.toggleAction, _ => null };

    /// <summary>Whether what is selected has this button now, and it can be pressed. Null when there is none.</summary>
    internal static bool? Usable(MethodBase action, object? self)
    {
        bool? found = null; Orders.Muted++;
        try
        {
            foreach (var one in Find.Selector.selected.Concat(Find.WorldSelector.selected).OfType<ISelectable>().ToList())
                // Some are switched off only after they have been handed out.
                foreach (var button in one.GetGizmos().ToList())
                {
                    if (button == null || ActionOf(button) is not { } does || does.Method != action || !SameOwner(does.Target, self)) continue;
                    if (!button.Disabled) return true;
                    found = false;
                }
        }
        // The mod cannot say it, so nobody can.
        catch (Exception e) { RimCoopMod.Say($"the buttons cannot be listed for {action.DeclaringType?.Name}.{action.Name}: {e.GetType().Name} {e.Message}"); return true; }
        finally { Orders.Muted--; }
        return found;
    }

    /// <summary>A button is made anew every time, and with it what it remembers. It is the same one when it is about the same things.</summary>
    static bool SameOwner(object? there, object? asked, int depth = 2)
    {
        if (ReferenceEquals(there, asked)) return true;
        if (there == null || asked == null || there.GetType() != asked.GetType()) return false;
        if (!there.GetType().Name.Contains('<')) return there is not (Thing or ThingComp or RimWorld.Planet.WorldObjectComp or RimWorld.Planet.WorldObject or Hediff or HediffComp or Def or Ability or Map or Zone);
        foreach (var field in Codec.Fields(there.GetType()))
            if (!field.FieldType.IsValueType && field.FieldType != typeof(string) && depth > 0 && !SameOwner(field.GetValue(there), field.GetValue(asked), depth - 1)) return false;
        return true;
    }
}

[HarmonyPatch]
internal static class PressedButton
{
    static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(Command_Action), nameof(Command_Action.ProcessInput));
        yield return AccessTools.Method(typeof(Command_Toggle), nameof(Command_Toggle.ProcessInput));
    }
    static void Prefix(Gizmo __instance) => OnceOnly.Press(Session.IsReplica ? __instance : null);
    static void Finalizer() => OnceOnly.Press(null);
}
