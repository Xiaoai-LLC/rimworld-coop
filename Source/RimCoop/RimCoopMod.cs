using HarmonyLib;
using Verse;

namespace RimCoop;

public sealed class RimCoopMod : Mod
{
    internal const string Tag = "[RimCoop] ";
    internal static RimCoopSettings Settings { get; private set; } = null!;

    public RimCoopMod(ModContentPack content) : base(content)
    {
        Orders.FindMods(); Orders.ReadList(); Orders.SearchMods();
        new Harmony("rimcoop.core").PatchAll(typeof(RimCoopMod).Assembly);
        Settings = GetSettings<RimCoopSettings>();
        Say("loaded, protocol " + Net.Protocol);
    }

    internal static void Say(string text) => Log.Message(Tag + text);
    internal static void Complain(string text) => Log.Error(Tag + text);
}

/// <summary>What was typed into the co-op window last time.</summary>
public sealed class RimCoopSettings : ModSettings
{
    internal string Address = "", Port = "27100", Name = "";
    public override void ExposeData() { Scribe_Values.Look(ref Name, "name", ""); Scribe_Values.Look(ref Address, "address", ""); Scribe_Values.Look(ref Port, "port", "27100"); }
}

/// <summary>Runs once a frame on the main thread, in the main menu, in a game and while the game loads.</summary>
[HarmonyPatch(typeof(Root), nameof(Root.Update))]
internal static class FrameHook
{
    static void Postfix() => Session.Frame();
}

/// <summary>The only place where simulated time advances. A replica takes its time from the host instead.</summary>
[HarmonyPatch(typeof(TickManager), nameof(TickManager.TickManagerUpdate))]
internal static class TickGate
{
    static bool Prefix(TickManager __instance)
    {
        if (Session.IsReplica) { ReplicaClock.Follow(__instance); return false; }
        return !Session.HoldTicks;
    }
}

[HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))]
internal static class SingleTickGate
{
    internal static int Blocked;
    static bool Prefix()
    {
        if (!Session.IsReplica) { Screens.Ticking = true; return true; }
        Blocked++;
        return false;
    }
    static void Finalizer() => Screens.Ticking = false;
}
