using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RimCoop;

/// <summary>
/// While the host acts for a guest, whatever would happen on a screen (a window, picking a target,
/// a message, a sound, the camera) belongs on that guest's screen. The call is sent there instead.
/// </summary>
[HarmonyPatch]
internal static class Screens
{
    static readonly List<MethodBase> mirrored = List();
    static readonly Dictionary<MethodBase, int> index = mirrored.Select((m, i) => (m, i)).ToDictionary(p => p.m, p => p.i);

    static List<MethodBase> List()
    {
        IEnumerable<MethodBase> Named(Type type, params string[] names) => AccessTools.GetDeclaredMethods(type).Where(m => names.Contains(m.Name)).Cast<MethodBase>();
        return Named(typeof(WindowStack), nameof(WindowStack.Add), nameof(WindowStack.TryRemove), nameof(WindowStack.TryRemoveAssignableFromType)).Where(m => !m.IsGenericMethod)
            .Concat(Named(typeof(Targeter), nameof(Targeter.BeginTargeting), nameof(Targeter.StopTargeting)))
            .Concat(Named(typeof(WorldTargeter), nameof(WorldTargeter.BeginTargeting), nameof(WorldTargeter.StopTargeting)))
            .Concat(Named(typeof(CameraJumper), nameof(CameraJumper.TryJumpAndSelect), nameof(CameraJumper.TrySelect), nameof(CameraJumper.TryJump), nameof(CameraJumper.TryHideWorld), nameof(CameraJumper.TryShowWorld)))
            .Concat(Named(typeof(MainTabsRoot), nameof(MainTabsRoot.EscapeCurrentTab), nameof(MainTabsRoot.SetCurrentTab), nameof(MainTabsRoot.ToggleTab)))
            .Concat(Named(typeof(SoundStarter), nameof(SoundStarter.PlayOneShotOnCamera)))
            .Concat(Named(typeof(DesignatorManager), nameof(DesignatorManager.Select), nameof(DesignatorManager.Deselect)))
            .OrderBy(m => m.MetadataToken).ToList();
    }

    static IEnumerable<MethodBase> TargetMethods() => mirrored;

    /// <summary>Whose screen it is: the one who has given the order being done, or whose colonist has just arrived.</summary>
    internal static Guest? Target => RemoteHand.Active ? RemoteHand.Who : RemoteOpen.Who;

    [HarmonyPriority(Priority.First)]
    static bool Prefix(MethodBase __originalMethod, object?[] __args)
    {
        if (!RemoteHand.Active && RemoteOpen.Current == null) return true;
        if (__args is [Window window] && __originalMethod.Name == nameof(WindowStack.Add))
        {
            // Only the host's game can go on from these. The one it trades with there exists nowhere else.
            if (window is Dialog_ChooseNewWanderers or Dialog_ChooseThingsForNewColony or Screen_ArchonexusSettlementCinematics || window is Dialog_Trade && !(TradeSession.trader is ILoadReferenceable trader && Known.Has(trader)))
            { if (RemoteHand.Active) Tell(Target, "Notice", "RimCoop.HostDecides"); return true; }
            // An order can open them at once, for example when the colonist stands next to the trader already.
            if (RemoteOpen.OpenedThere(window)) return false;
            if (SharedDialogs.IsForAll(window)) return true;
            if (!RemoteHand.Active) return !OpenThere(window);
        }
        // An answer of the guest closes the host's own window.
        if (__originalMethod.Name == nameof(WindowStack.TryRemove) && __args[0] is Window own && Find.WindowStack.windows.Contains(own)) return true;
        Mirror(index[__originalMethod], __args);
        return false;
    }

    /// <summary>What went out for the order being done, for the test.</summary>
    internal static int Mirrored;

    /// <summary>What is still to be sent. It goes out after the changes to the world, because it may name something new.</summary>
    /// <remarks>To null is to everybody.</remarks>
    static readonly List<(Guest? To, Msg Kind, Action<BinaryWriter, Codec> Write, string What)> outbox = new();

    static byte[] Written(Action<BinaryWriter, Codec> write)
    {
        var body = new MemoryStream();
        using (var w = new BinaryWriter(body, System.Text.Encoding.UTF8, leaveOpen: true)) write(w, new Codec(w));
        return body.ToArray();
    }

    internal static void Flush()
    {
        if (outbox.Count == 0) return;
        var all = outbox.ToList(); outbox.Clear();
        foreach (var (to, kind, write, what) in all)
            try { if (to != null && !Session.IsHere(to)) continue; var body = new MemoryStream(); body.Write(Written(write)); Session.SendTo(to, kind, w => Orders.WriteBody(w, body)); }
            catch (Codec.Problem problem)
            {
                RimCoopMod.Complain($"{what} cannot be shown to {to?.ToString() ?? "the guests"}: {problem.Message}");
                if (kind == Msg.Screen) Session.SendTo(to, Msg.IntentResult, w => { w.Write(-1); w.Write("RimCoop.NotYet"); w.Write(false); });
            }
    }

    internal static void Reset() { outbox.Clear(); inbox.Clear(); wanted.Clear(); }

    static void Mirror(int which, object?[] args)
    {
        var method = mirrored[which]; Mirrored++;
        args = args.ToArray();
        outbox.Add((Target, Msg.Screen, (w, codec) =>
        {
            w.Write((byte)which);
            // A window that came from the guest is still open there; its number is enough to close it.
            if (method.Name == nameof(WindowStack.TryRemove) && args[0] is Window window) { w.Write(true); w.Write(window.ID); }
            else { w.Write(false); foreach (var arg in args) codec.Write(arg); }
        }, $"{method.DeclaringType!.Name}.{method.Name}({string.Join(", ", args.Select(a => a?.GetType().Name ?? "null"))})"));
    }

    static readonly List<MethodInfo> shows = typeof(Show).GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(m => !m.Name.Contains('<')).OrderBy(m => m.Name, StringComparer.Ordinal).ToList();

    /// <summary>Has a guest's game run one of the methods of <see cref="RimCoop.Show"/>.</summary>
    /// <param name="to">Null for everybody.</param>
    internal static void Tell(Guest? to, string name, params object?[] args)
    {
        if (Session.Stage != Stage.HostPlaying) return;
        int which = shows.FindIndex(m => m.Name == name); if (which < 0) throw new MissingMethodException(nameof(RimCoop.Show), name);
        var named = args.OfType<object>().ToList(); ThingSync.Hurry(named, false); PartSync.Hurry(named, false);
        outbox.Add((to, Msg.Screen, (w, codec) => { w.Write((byte)(mirrored.Count + which)); w.Write(false); foreach (var arg in args) codec.Write(arg); }, name));
    }

    /// <summary>For windows that the host's running game opens because of something the guest ordered. False when the guest's game could not make it.</summary>
    internal static bool OpenThere(Window window)
    {
        try { Written((w, codec) => codec.Write(window)); } catch (Codec.Problem problem) { RimCoopMod.Complain($"{window.GetType().Name} stays on the host's screen: {problem.Message}"); return false; }
        Mirror(mirrored.FindIndex(m => m.DeclaringType == typeof(WindowStack) && m.Name == nameof(WindowStack.Add)), new object?[] { window });
        return true;
    }

    // ---- guest

    internal static int Shown;

    static readonly List<(byte[] Body, long Since)> inbox = new();

    /// <summary>Opening a window can ask the host for more, which is not possible in the middle of its messages.</summary>
    internal static void Hear(BinaryReader r) => inbox.Add((r.ReadBytes((int)(r.BaseStream.Length - r.BaseStream.Position)), Stopwatch.GetTimestamp()));

    internal static void Show()
    {
        if (inbox.Count == 0 || LongEventHandler.AnyEventNowOrWaiting) return;
        var all = inbox.ToList(); inbox.Clear();
        for (int i = 0; i < all.Count; i++)
        {
            var (body, since) = all[i]; bool applying = Orders.Applying, before = Orders.Interface;
            // What a window does when it opens is the interface at work, so changes it makes go to the host.
            Orders.Applying = false; Orders.Interface = true;
            try { using var r = new BinaryReader(new MemoryStream(body, writable: false)); Apply(r); }
            // It names something that has not come yet, or that is gone. The others wait as well: one of them may close what this one opens.
            catch (RemoteHand.Refusal) { if (Stopwatch.GetElapsedTime(since).TotalSeconds < 3) { inbox.InsertRange(0, all.Skip(i)); return; } }
            catch (Exception e) { RimCoopMod.Complain("could not show what the host sent: " + e); }
            finally { Orders.Applying = applying; Orders.Interface = before; }
        }
    }

    static void Apply(BinaryReader r)
    {
        r = Orders.ReadBody(r);
        int which = r.ReadByte(); if (which >= mirrored.Count + shows.Count) throw new Codec.Problem("screen " + which);
        var method = which < mirrored.Count ? mirrored[which] : shows[which - mirrored.Count];
        if (r.ReadBoolean()) { int id = r.ReadInt32(); if (Find.WindowStack.windows.Find(w => w.ID == id) is { } open) Find.WindowStack.TryRemove(open, doCloseSound: false); return; }
        var codec = new Codec(r); var args = new object?[method.GetParameters().Length];
        for (int i = 0; i < args.Length; i++) args[i] = codec.Read();
        object? self = method.IsStatic ? null : method.DeclaringType == typeof(WindowStack) ? Find.WindowStack : method.DeclaringType == typeof(Targeter) ? Find.Targeter :
            method.DeclaringType == typeof(WorldTargeter) ? Find.WorldTargeter : method.DeclaringType == typeof(DesignatorManager) ? Find.DesignatorManager : Find.MainTabsRoot;
        Shown++;
        try { method.Invoke(self, args); }
        catch (TargetInvocationException e) { RimCoopMod.Complain($"{method.Name} from the host failed: {e.InnerException}"); }
    }

    // ---- messages

    /// <summary>Set while the host's game time advances: what is reported then concerns everybody.</summary>
    internal static bool Ticking;
    /// <summary>While a guest's order is carried out, but this is for the one who sits here.</summary>
    internal static bool ForHost;

    internal static void SendMessage(Message message)
    {
        string text = message.text ?? "";
        outbox.Add((RemoteHand.Active ? RemoteHand.Who : null, Msg.Message, (w, codec) => { w.Write(text); codec.Write(message.def); codec.Write(message.lookTargets?.targets.Where(CanPointAt).ToList()); }, $"message \"{text}\""));
    }
    /// <summary>What it is about may have been destroyed in the same moment, and the guest has been told so already.</summary>
    static bool CanPointAt(GlobalTargetInfo t) => t.IsValid && (!t.HasThing || Known.Has(t.Thing) && (!t.Thing.Destroyed || t.Thing is Pawn)) && (!t.HasWorldObject || Known.Has(t.WorldObject)) && (t.Map == null || Find.Maps.Contains(t.Map));

    internal static void ApplyMessage(BinaryReader r)
    {
        r = Orders.ReadBody(r); var codec = new Codec(r);
        string text = r.ReadString(); var def = (MessageTypeDef)codec.Read()!; var targets = codec.Read(optional: true) as List<GlobalTargetInfo>;
        Messages.Message(text, targets == null ? LookTargets.Invalid : new LookTargets(targets), def, historical: false);
    }

    // ---- selection

    static readonly List<string> wanted = new(); static long wantedAt;

    /// <summary>An order such as "new stockpile" also selects what it made, which may arrive a moment later.</summary>
    internal static void WantSelected(List<string> ids) { wanted.Clear(); wanted.AddRange(ids); wantedAt = Stopwatch.GetTimestamp(); SelectWanted(); }

    internal static void SelectWanted()
    {
        if (wanted.Count == 0) return;
        if (Stopwatch.GetElapsedTime(wantedAt).TotalSeconds > 3) { wanted.Clear(); return; }
        var found = wanted.Select(id => (object?)Known.Resolve(id) ?? Find.Maps.SelectMany(m => m.zoneManager.AllZones).FirstOrDefault(z => z.GetUniqueLoadID() == id)).ToList();
        if (found.Any(f => f == null || f is Thing { Spawned: false } and not Pawn)) return;
        wanted.Clear();
        if (found[0] is WorldObject) { Find.WorldSelector.ClearSelection(); foreach (var one in found) Find.WorldSelector.Select((WorldObject)one!, playSound: false); return; }
        Find.Selector.ClearSelection();
        foreach (var one in found) Find.Selector.Select(one, playSound: false, forceDesignatorDeselect: false);
    }
}

[HarmonyPatch(typeof(Messages), nameof(Messages.Message), typeof(Message), typeof(bool))]
internal static class ShareMessages
{
    static bool Prefix(Message __0, bool __1)
    {
        if (Session.Stage != Stage.HostPlaying || Screens.ForHost || !RemoteHand.Active && !Screens.Ticking) return true;
        if (!Messages.AcceptsMessage(__0.text, __0.lookTargets)) return true;
        Screens.SendMessage(__0);
        if (!RemoteHand.Active) return true;
        // Only that guest did something; the host still keeps it in the history that all share.
        if (__1) Find.Archive?.Add(__0);
        return false;
    }
}
