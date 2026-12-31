using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimCoop;

/// <summary>What the guest did, named so that the host can do the same thing itself with the game's own code.</summary>
internal enum Act : byte { Speed = 1, Look, Draft, Goto, Designate, Call, Store, Hold }

/// <summary>The guest's side: catches an action where the game would carry it out and sends it instead.</summary>
internal static class Intents
{
    /// <summary>Every order has a number, so that the answer to one is not taken for the answer to another.</summary>
    internal static int Asked;

    internal static void Ask(Act act, Action<BinaryWriter> write)
    {
        Asked++;
        if (act is Act.Goto or Act.Draft or Act.Speed) Orders.Watch?.Invoke("intent." + act);
        void All(BinaryWriter w) { if (act is Act.Designate or Act.Call or Act.Store) LocalIds.WriteMade(w); write(w); }
        if (!Twice) { Session.Send(Msg.Intent, w => { w.Write(Asked); w.Write((byte)act); All(w); }); return; }
        var body = new System.IO.MemoryStream(); using (var w = new BinaryWriter(body, System.Text.Encoding.UTF8, leaveOpen: true)) All(w);
        for (int i = 0; i < 2; i++) Session.Send(Msg.Intent, w => { w.Write(Asked + (Double && i == 0 ? 1 << 30 : 0)); w.Write((byte)act); w.Write(body.ToArray()); });
    }
    /// <summary>For the test (-coopdouble): every order comes twice, as if the player had clicked twice before the answer to the first came.</summary>
    static readonly bool Double = GenCommandLine.CommandLineArgPassed("coopdouble");
    /// <summary>For the test (-cooptwice): every order comes twice, as if two players had clicked the same thing at the same moment.</summary>
    internal static readonly bool Twice = Double || GenCommandLine.CommandLineArgPassed("cooptwice");

    internal static bool Queueing => Event.current != null && KeyBindingDefOf.QueueOrder.IsDownEvent;

    internal static void Goto(IntVec3 click, Pawn pawn, IntVec3 to) =>
        Ask(Act.Goto, w => { w.Write(pawn.thingIDNumber); w.Write(click); w.Write(to); w.Write(Queueing); });

    internal static void Draft(Pawn pawn, bool on) => Ask(Act.Draft, w => { w.Write(pawn.thingIDNumber); w.Write(on); });

    /// <summary>True when the player asked for this. Otherwise the game does it by itself, which is the host's business.</summary>
    internal static bool Wanted => Session.Stage == Stage.Playing && !Orders.Applying && Orders.Muted == 0;

    // ---- designators

    /// <summary>Those that only change what this player sees or has in hand.</summary>
    static bool OnlyLocal(Designator d, List<IntVec3>? cells) => d switch
    {
        Designator_Eyedropper or DesignatorWithEyedropper { eyedropMode: true } or Designator_Plan_CopySelection or Designator_MechControlGroup => true,
        // One click on a zone or a plan only selects it.
        Designator_ZoneAdd => cells is [var one] && d.Map.zoneManager.ZoneAt(one) != null,
        Designator_Plan_Copy or Designator_Plan_CopySelectionPaste => false,
        Designator_Plan_Add plan => cells is [var one] && d.Map.planManager.PlanAt(one) is { } there && there.Color == plan.colorDef,
        _ => false,
    };

    /// <summary>False when it is this game's own affair and should just run.</summary>
    internal static bool Designate(Designator d, Orders.Order order, object?[] args)
    {
        var cells = args[0] is IntVec3 cell ? new List<IntVec3> { cell } : (args[0] as IEnumerable<IntVec3>)?.ToList();
        if (OnlyLocal(d, cells)) return false;
        if (cells == null)
        {
            Orders.Call(order, d, args);
            // The button of a selected animal. The game warns when the tool is done, and only about what is on this list.
            if (args[0] is Pawn animal) (d switch { Designator_Hunt hunt => hunt.justDesignated, Designator_Slaughter slaughter => slaughter.justDesignated, Designator_Tame tame => tame.justDesignated, _ => null })?.Add(animal);
            return true;
        }
        if (d is Designator_MoveGravship move) { Commands.MoveGravship(move, cells[0]); return true; }
        Orders.Flush();
        bool multi = args[0] is not IntVec3;
        Orders.Ask(Act.Designate, codec =>
        {
            var w = codec.Out; codec.Write(d); codec.Write(Designator_AreaAllowed.selectedArea);
            w.Write(multi); w.Write(cells.Count); foreach (var one in cells) w.Write(one);
        }, d.GetType().Name);
        // These are done after one use.
        if (d is Designator_Install) Find.DesignatorManager.Deselect();
        return true;
    }

    // ---- windows that stop time

    /// <summary>What the host was told last.</summary>
    internal static bool Holding; static int lookedAt;
    /// <summary>A window that stops the game for one player stops it for all, as it would for a single one.</summary>
    internal static void Hold()
    {
        bool now = Find.WindowStack.WindowsForcePause || Find.TilePicker.Active;
        if (now && !Holding && AutoTest.Active && !Fuzz.On) RimCoopMod.Say("stops the time for all: " + string.Join(", ", Find.WindowStack.Windows.Where(w => w.forcePause).Select(w => w.GetType().Name)));
        if (now != Holding) { Holding = now; Ask(Act.Hold, w => w.Write(now)); }
        // What the player looks at is kept fresher than the rest.
        int seen = Find.Selector.SingleSelectedThing?.thingIDNumber ?? 0;
        if (seen != lookedAt) { lookedAt = seen; Ask(Act.Look, w => w.Write(seen)); }
    }
    internal static void Reset() { Holding = false; lookedAt = 0; }

    internal static void Write(this BinaryWriter w, IntVec3 c) { w.Write((short)c.x); w.Write((short)c.z); }
    /// <summary>No cell at all is one as well.</summary>
    internal static IntVec3 ReadCell(this BinaryReader r) { short x = r.ReadInt16(), z = r.ReadInt16(); return x == -1000 && z == -1000 ? IntVec3.Invalid : new IntVec3(x, 0, z); }
}

/// <summary>The host's side: does what the guest asked, as if the guest sat at this screen, and then puts everything back.</summary>
internal static class RemoteHand
{
    internal static bool Active { get; private set; }
    /// <summary>Who has given the order that is being carried out.</summary>
    internal static Guest? Who { get; private set; }
    /// <summary>The number that this order has there.</summary>
    internal static int Number;
    internal static bool Queue { get; private set; }
    internal static Vector3 Click { get; private set; }
    /// <summary>A window or a target to pick would open on the host's screen, where the guest cannot use it.</summary>
    internal static bool WantedScreen;
    internal static int Done, Refused;

    static Pawn PawnOf(int id) => Find.Maps.SelectMany(m => m.mapPawns.AllPawnsSpawned).FirstOrDefault(p => p.thingIDNumber == id) ?? throw new Refusal("RimCoop.NoPawn");

    /// <param name="about">For the log: what is not there any more.</param>
    internal sealed class Refusal(string why, object? about = null) : Exception(why)
    {
        internal string Detail => $"{(about == null ? "" : " about " + about)}{(StackTrace is { } trace ? ", in " + trace.Split('\n')[0].Trim() : "")}";
    }

    /// <summary>What the order was about, so that it can be sent back first.</summary>
    internal static readonly List<object> Named = new();
    /// <summary>The guest shows the new value already, so there is no hurry to send it back.</summary>
    internal static bool Settling { get; private set; }

    /// <summary>What is selected, picked and shown on the host's own screen, which an order must not disturb.</summary>
    sealed class OwnScreen
    {
        readonly Selector selector = Find.MapUI.selector; readonly DesignatorManager designators = Find.MapUI.designatorManager;
        readonly List<WorldObject> world = Find.WorldSelector.selected.ToList(); readonly PlanetTile tile = Find.WorldSelector.selectedTile; readonly PlanetLayer layer = Find.WorldSelector.selectedLayer;
        readonly Map? map = Find.CurrentMap; readonly Area area = Designator_AreaAllowed.selectedArea; readonly WorldRenderMode view = Find.World.renderer.wantedMode;
        readonly bool cutscene = WorldComponent_GravshipController.CutsceneInProgress; readonly object?[] switches = Upkeep.Act();

        internal OwnScreen()
        {
            Find.MapUI.selector = new Selector(); Find.MapUI.designatorManager = new DesignatorManager(); Find.WorldSelector.selected.Clear(); Find.WorldSelector.selectedTile = PlanetTile.Invalid;
        }

        internal void Restore()
        {
            Upkeep.ActNoMore(switches); if (Current.Game == null) return;
            Find.MapUI.selector = selector; Find.MapUI.designatorManager = designators;
            Find.WorldSelector.selected.Clear(); Find.WorldSelector.selected.AddRange(world.Where(o => o.Spawned)); Find.WorldSelector.selectedTile = tile; Find.WorldSelector.selectedLayer = layer;
            var stage = !cutscene && WorldComponent_GravshipController.CutsceneInProgress ? Find.CurrentMap : null;
            if (map != null && Find.Maps.Contains(map))
            {
                Current.Game.currentMapIndex = (sbyte)Find.Maps.IndexOf(map); Find.World.renderer.wantedMode = view;
                // The ship takes off or lands on the map it is on, and everybody watches.
                if (stage != null) { Find.World.renderer.wantedMode = WorldRenderMode.None; if (stage != map) Current.Game.CurrentMap = stage; }
            }
            // The map this player was on is gone with the order. The game has chosen what to show instead.
            else if (map != null) { Find.MapUI.Notify_SwitchedMap(); AmbientSoundManager.Notify_SwitchedMap(); return; }
            else
            {
                // There was no map at all, and the order has made one. This player goes on looking at the world, but can get there now.
                if (Find.CurrentMap == null && Find.Maps.Count > 0) Current.Game.CurrentMap = Find.Maps[^1];
                Find.World.renderer.wantedMode = view;
            }
            Designator_AreaAllowed.selectedArea = area;
            // What the order took away would have been deselected if it had been in this list.
            selector.selected.RemoveAll(o => o is Thing { Spawned: false } or Zone { Map: null } || o is Zone zone && !zone.Map.zoneManager.AllZones.Contains(zone) || o is Plan plan && !(plan.Map?.planManager.AllPlans.Contains(plan) ?? false));
        }
    }

    /// <summary>For the part of an order that runs after a loading screen.</summary>
    internal static void Continue(Guest who, Action rest)
    {
        if (Session.Stage != Stage.HostPlaying || !Session.IsHere(who)) { rest(); return; }
        var screen = new OwnScreen(); Active = true; Who = who;
        try { rest(); } finally { Active = false; Who = null; screen.Restore(); }
    }

    /// <summary>Null when done, otherwise the reason to show the guest.</summary>
    /// <param name="select">Load IDs of what the order selected, if it changed the selection.</param>
    /// <param name="reply">Writes what came out, when the guest waits for it.</param>
    internal static string? Carry(Guest who, BinaryReader r, out List<string>? select, out Action<Codec>? reply)
    {
        select = null; reply = null; Named.Clear(); Settling = false;
        var act = (Act)r.ReadByte();
        // Path searches run in the background between ticks and read what an order is about to change.
        if (act is not (Act.Look or Act.Hold or Act.Speed)) foreach (var map in Find.Maps) map.pathFinder.ForceCompleteScheduledJobs();
        var screen = new OwnScreen();
        Active = true; Who = who; WantedScreen = false; Queue = false; Click = default;
        string? problem = null; string detail = "";
        try
        {
            if (act is Act.Designate or Act.Call or Act.Store)
            {
                LocalIds.StartReplacing(r);
                using var body = Orders.ReadBody(r); var codec = new Codec(body);
                var scene = Orders.ReadScene(codec, body); var looked = act == Act.Call ? body.ReadBytes(body.ReadUInt16()) : Array.Empty<byte>();
                if (Find.Maps.Find(m => m.uniqueID == scene.Map) is { } map) Show(map);
                Find.World.renderer.wantedMode = scene.World ? WorldRenderMode.Planet : WorldRenderMode.None;
                Queue = scene.Queue; Click = scene.Mouse;
                OnceOnly.Clicked(scene.Again);
                Find.Selector.selected.AddRange(scene.Selected); Find.WorldSelector.selected.AddRange(scene.WorldSelected); Find.WorldSelector.selectedTile = scene.Tile;
                try
                {
                    if (act == Act.Call) { Orders.Do(body, codec, scene.Button, looked, out reply, out bool settling); Settling = settling; OnceOnly.Carried(reply); }
                    else if (act == Act.Store) { Orders.Set(body, codec); Settling = true; }
                    else Designate(body, codec);
                }
                finally { Named.AddRange(codec.Named); }
                if (!Find.Selector.selected.SequenceEqual(scene.Selected)) select = Find.Selector.selected.OfType<ILoadReferenceable>().Select(o => o.GetUniqueLoadID()).ToList();
                else if (!Find.WorldSelector.selected.SequenceEqual(scene.WorldSelected)) select = Find.WorldSelector.selected.Select(o => o.GetUniqueLoadID()).ToList();
            }
            else Do(act, r);
            if (WantedScreen) problem = "RimCoop.NotYet";
        }
        catch (Refusal refusal) { problem = refusal.Message; detail = refusal.Detail; if (act == Act.Call) OnceOnly.No(); }
        catch (Codec.Problem wrong) { RimCoopMod.Complain($"guest action {act} cannot be read: {wrong.Message}"); problem = "RimCoop.NotYet"; }
        catch (Exception e) { RimCoopMod.Complain($"guest action {act} {Orders.Last} failed: {e}"); problem = "RimCoop.WhyError"; }
        finally { Active = false; Who = null; LocalIds.StopReplacing(); screen.Restore(); }
        if (problem == null) Done++; else { Refused++; RimCoopMod.Say($"{act} {Orders.Last} of {who} was refused: {problem}{detail}"); }
        return problem;
    }

    internal const byte Resume = 255;

    static void Do(Act act, BinaryReader r)
    {
        switch (act)
        {
            case Act.Speed:
                byte speed = r.ReadByte(); var ticks = Find.TickManager;
                // Through the same door as the host's own key, which remembers how fast it was before.
                if (speed == Resume) { if (ticks.CurTimeSpeed == TimeSpeed.Paused) ticks.TogglePaused(); }
                else if (speed == (byte)TimeSpeed.Paused) { if (ticks.CurTimeSpeed != TimeSpeed.Paused) ticks.TogglePaused(); }
                // The fourth speed is only for those who develop, unless a mod has a button for it.
                else ticks.CurTimeSpeed = (TimeSpeed)Math.Min(speed, (byte)(Prefs.DevMode || ModHelp.FourSpeeds ? TimeSpeed.Ultrafast : TimeSpeed.Superfast));
                break;
            case Act.Look: Who!.Focus = r.ReadInt32(); break;
            case Act.Draft:
                var soldier = PawnOf(r.ReadInt32()); bool on = r.ReadBoolean();
                if (soldier.drafter == null || !soldier.IsPlayerControlled || soldier.IsMutant && !soldier.mutant.Def.canBeDrafted) throw new Refusal("RimCoop.NoDraft");
                soldier.drafter.Drafted = on;
                break;
            case Act.Goto:
                var walker = PawnOf(r.ReadInt32()); var click = r.ReadCell(); var to = r.ReadCell(); Queue = r.ReadBoolean();
                // Those sent along to a crate or a console are not drafted.
                if (!walker.IsPlayerControlled || !to.InBounds(walker.Map)) throw new Refusal("RimCoop.NoGoto");
                Show(walker.Map);
                FloatMenuOptionProvider_DraftedMove.PawnGotoAction(click, walker, to);
                break;
            case Act.Hold: Who!.Holds = r.ReadBoolean(); break;
            default: throw new Refusal("RimCoop.NotYet");
        }
    }

    static void Show(Map map) => Current.Game.currentMapIndex = (sbyte)Find.Maps.IndexOf(map);

    static void Designate(BinaryReader r, Codec codec)
    {
        var d = codec.Read() as Designator ?? throw new Refusal("RimCoop.NotYet");
        Designator_AreaAllowed.selectedArea = codec.Read(optional: true) as Area;
        bool multi = r.ReadBoolean(); var cells = new List<IntVec3>(); var map = Find.CurrentMap;
        for (int n = r.ReadInt32(); n > 0; n--) { var c = r.ReadCell(); if (c.InBounds(map)) cells.Add(c); }
        LocalIds.StopReplacing();
        Orders.Last = d.GetType().Name; Orders.DoneByName[Orders.Last] = Orders.DoneByName.GetValueOrDefault(Orders.Last) + 1;
        // Packed by now: the blueprint would wait for something that nobody can take out of the crate.
        if (d is Designator_Install install && (install.MiniToInstallOrBuildingToReinstall is not { Destroyed: false } what || what is Building { Spawned: false })) throw new Refusal("RimCoop.Changed");
        // The guest's own check is a moment old; meanwhile something may have been built there.
        if (multi) cells.RemoveAll(c => !d.CanDesignateCell(c).Accepted);
        // These do not look whether the floor is marked already.
        if (d is Designator_RemovePaint or Designator_RemoveFloorPaint && cells.RemoveAll(c => map.designationManager.DesignationAt(c, DesignationDefOf.RemovePaintFloor) != null && !c.GetThingList(map).Any(t => d.CanDesignateThing(t).Accepted)) > 0 && cells.Count == 0) return;
        if (cells.Count == 0) throw new Refusal("RimCoop.NotThere");
        if (multi) d.DesignateMultiCell(cells);
        else if (d.CanDesignateCell(cells[0]) is { Accepted: false } no) throw new Refusal(no.Reason.NullOrEmpty() ? "RimCoop.NotThere" : no.Reason);
        else d.DesignateSingleCell(cells[0]);
    }
}

// ---- where the game would act

[HarmonyPatch(typeof(TickManager), nameof(TickManager.CurTimeSpeed), MethodType.Setter)]
internal static class AskSpeed
{
    static bool Prefix(TimeSpeed __0) { if (!Session.IsReplica) return true; if (Intents.Wanted) Intents.Ask(Act.Speed, w => w.Write((byte)__0)); return false; }
}

[HarmonyPatch(typeof(TickManager), nameof(TickManager.TogglePaused))]
internal static class AskPause
{
    static bool Prefix(TickManager __instance)
    {
        if (!Session.IsReplica) return true;
        if (Session.Stage != Stage.Playing) return false;
        bool paused = __instance.curTimeSpeed == TimeSpeed.Paused;
        Intents.Ask(Act.Speed, w => w.Write(paused ? RemoteHand.Resume : (byte)TimeSpeed.Paused));
        return false;
    }
}

[HarmonyPatch(typeof(Pawn_DraftController), nameof(Pawn_DraftController.Drafted), MethodType.Setter)]
internal static class AskDraft
{
    static bool Prefix(Pawn_DraftController __instance, bool __0) { if (!Session.IsReplica) return true; if (Intents.Wanted) Intents.Draft(__instance.pawn, __0); return false; }
}

[HarmonyPatch(typeof(FloatMenuOptionProvider_DraftedMove), nameof(FloatMenuOptionProvider_DraftedMove.PawnGotoAction))]
internal static class AskGoto
{
    static bool Prefix(IntVec3 __0, Pawn __1, IntVec3 __2)
    {
        if (!Session.IsReplica) return true;
        if (!Intents.Wanted) return false;
        Intents.Goto(__0, __1, __2);
        FleckMaker.Static(__2, __1.Map, FleckDefOf.FeedbackGoto);
        return false;
    }
}

// ---- while the host acts for the guest

[HarmonyPatch(typeof(KeyBindingDef), nameof(KeyBindingDef.IsDownEvent), MethodType.Getter)]
internal static class RemoteKeys
{
    static bool Prefix(KeyBindingDef __instance, ref bool __result)
    {
        if (!RemoteHand.Active) return true;
        __result = __instance == KeyBindingDefOf.QueueOrder && RemoteHand.Queue;
        return false;
    }
}

[HarmonyPatch(typeof(UI), nameof(UI.MouseMapPosition))]
internal static class RemoteMouse { static bool Prefix(ref Vector3 __result) { if (!RemoteHand.Active) return true; __result = RemoteHand.Click; return false; } }

[HarmonyPatch(typeof(UI), nameof(UI.MouseCell))]
internal static class RemoteMouseCell { static bool Prefix(ref IntVec3 __result) { if (!RemoteHand.Active) return true; __result = RemoteHand.Click.ToIntVec3(); return false; } }

[HarmonyPatch(typeof(TickManager), nameof(TickManager.ForcePaused), MethodType.Getter)]
internal static class GuestWindowHolds { static void Postfix(ref bool __result) { if (!__result && Session.Stage == Stage.HostPlaying && Session.GuestHolds) __result = true; } }

/// <summary>An order looks at the guest's map for a moment. That must not close the host's windows or move the host's camera.</summary>
[HarmonyPatch]
internal static class KeepOwnMap
{
    static IEnumerable<System.Reflection.MethodBase> TargetMethods() { yield return AccessTools.Method(typeof(MapInterface), nameof(MapInterface.Notify_SwitchedMap)); yield return AccessTools.Method(typeof(AmbientSoundManager), nameof(AmbientSoundManager.Notify_SwitchedMap)); }
    static bool Prefix() => !RemoteHand.Active;
}
