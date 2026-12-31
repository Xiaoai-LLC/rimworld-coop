using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace RimCoop;

/// <summary>
/// Game rules that run outside of ticks, or as a side effect of something appearing or leaving.
/// On a replica the host has already decided the outcome, so they must do nothing.
/// </summary>
[HarmonyPatch]
internal static class ReplicaGuards
{
    static IEnumerable<MethodBase> TargetMethods()
    {
        // Jobs and walking: the host sends the result.
        yield return Find(typeof(Pawn_JobTracker), "StartJob");
        yield return Find(typeof(Pawn_JobTracker), "EndCurrentJob");
        yield return Find(typeof(Pawn_JobTracker), "TryFindAndStartJob");
        yield return Find(typeof(JobDriver), "SetupToils");
        yield return Find(typeof(JobUtility), "TryStartErrorRecoverJob");
        yield return Find(typeof(Pawn_PathFollower), "StartPath");
        yield return Find(typeof(Pawn_PathFollower), "TryResumePathingAfterLoading");
        yield return Find(typeof(Pawn_PathFollower), "TryRecoverFromUnwalkablePosition");
        yield return Find(typeof(Pawn_RotationTracker), "UpdateRotation");
        yield return Find(typeof(Pawn_EquipmentTracker), "Notify_PawnSpawned");
        // Who belongs to which group comes with the group.
        yield return Find(typeof(Verse.AI.Group.Lord), "AddPawnInternal");
        yield return Find(typeof(Verse.AI.Group.Lord), "RemovePawn");
        // Queues that only a ticking game empties.
        yield return Find(typeof(TickList), "RegisterThing");
        yield return Find(typeof(TickList), "DeregisterThing");
        yield return AccessTools.Method(typeof(PathFinderMapData), "Notify_CellDelta", new[] { typeof(CellRect) });
        // Per-frame rules.
        yield return Find(typeof(ShipCountdown), "ShipCountdownUpdate");
        yield return Find(typeof(ArchonexusCountdown), "ArchonexusCountdownUpdate");
        yield return Find(typeof(LetterStack), "OpenAutomaticLetters");
        yield return AccessTools.Method(typeof(LetterStack), "ReceiveLetter", new[] { typeof(Letter), typeof(string), typeof(int), typeof(bool) });
        yield return Find(typeof(Building_CommsConsole), "AnnounceTradeShips");
        yield return Find(typeof(CompDissolutionEffect_Goodwill), "WorldUpdate");
        yield return Find(typeof(CompDissolutionEffect_Pollution), "WorldUpdate");
        yield return Find(typeof(WorldComponent_GravshipController), "WorldComponentUpdate");
        // Growing up, and values that loading makes up when there are none.
        yield return Find(typeof(LifeStageWorker), "Notify_LifeStageStarted");
        yield return Find(typeof(LifeStageWorker_HumanlikeChild), "Notify_LifeStageStarted");
        yield return Find(typeof(LifeStageWorker_HumanlikeAdult), "Notify_LifeStageStarted");
        yield return Find(typeof(Pawn_NeedsTracker), "AddOrRemoveNeedsAsAppropriate");
        yield return Find(typeof(Pawn_PsychicEntropyTracker), "SetInitialPsyfocusLevel");
        // Rituals that somebody still has to go through: the host's list is in its save.
        yield return Find(typeof(RitualObligationTrigger_EveryMember), "Notify_GameStarted");
        // Side effects of buildings and rooms.
        yield return Find(typeof(AutoHomeAreaMaker), "ShouldAdd");
        yield return Find(typeof(AutoBuildRoofAreaSetter), "TryGenerateAreaFor");
        yield return Find(typeof(FogGrid), "Notify_FogBlockerRemoved");
        yield return Find(typeof(FogGrid), "Notify_PawnEnteringDoor");
        yield return Find(typeof(RoofCollapseCellsFinder), "Notify_RoofHolderDespawned");
    }

    static MethodBase Find(Type type, string name) =>
        AccessTools.GetDeclaredMethods(type).Single(m => m.Name == name);

    static bool Prefix() => !Session.IsReplica;
}

/// <summary>
/// What comes from the host only goes when the host says so. Some buildings of other mods throw away what they have
/// made as soon as they are loaded, because in a running game they make it anew.
/// </summary>
[HarmonyPatch]
internal static class ReplicaKeeps
{
    internal static int Kept;

    static IEnumerable<MethodBase> TargetMethods() => typeof(Thing).AllSubclasses().Prepend(typeof(Thing)).Where(t => !t.ContainsGenericParameters)
        .Select(t => t.GetMethod("Destroy", BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly, null, new[] { typeof(DestroyMode) }, null)).Where(m => m is { IsAbstract: false })!;

    [HarmonyPriority(Priority.First)]
    static bool Prefix(Thing __instance)
    {
        if (!Session.IsReplica || Orders.Interface || __instance.thingIDNumber < 0 || __instance.thingIDNumber >= LocalIds.First) return true;
        Kept++; return false;
    }
}

/// <summary>Every reload of a pawn looks like a change of life stage. This flag would report it to the pawn's group.</summary>
[HarmonyPatch(typeof(Pawn_AgeTracker), "RecalculateLifeStageIndex")]
internal static class SameLifeStage
{
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Pawn, object> known = new();
    [ThreadStatic] internal static bool Quiet;

    static void Prefix(Pawn_AgeTracker __instance, out bool __state) { __state = __instance.lifeStageChange; Quiet = Session.IsReplica; }
    static void Finalizer(Pawn_AgeTracker __instance, bool __state)
    {
        if (!Quiet) return;
        Quiet = false; __instance.lifeStageChange = __state;
        int now = __instance.cachedLifeStageIndex;
        if (known.TryGetValue(__instance.pawn, out var before) && (int)before == now) return;
        known.AddOrUpdate(__instance.pawn, now);
        __instance.pawn.Drawer.renderer.SetAllGraphicsDirty();
    }
}

/// <summary>Building a pawn's picture again takes long, and doing it in the middle of drawing the pawn fails.</summary>
[HarmonyPatch(typeof(PawnRenderer), nameof(PawnRenderer.SetAllGraphicsDirty))]
internal static class KeepPicture { static bool Prefix() => !SameLifeStage.Quiet; }

/// <summary>Quitting must tell the other player at once, or they wait until the connection times out.</summary>
[HarmonyPatch(typeof(Root), nameof(Root.Shutdown))]
internal static class SayGoodbye { static void Prefix() { Session.Leave(null, toMenu: false); Net.FinishGoodbyes(); } }

[HarmonyPatch(typeof(GenScene), nameof(GenScene.GoToMainMenu))]
internal static class EndWithGame { static void Prefix(bool __runOriginal) { if (__runOriginal) Session.Leave(null, toMenu: false); } }

/// <summary>Another save is another world, so the session cannot go on in it.</summary>
[HarmonyPatch(typeof(GameDataSaveLoader), nameof(GameDataSaveLoader.LoadGame), typeof(string))]
internal static class EndWithOtherSave { static void Prefix() { if (Session.Stage is Stage.Loading or Stage.Off) return; Session.Leave(null, toMenu: false); Session.Forget(); } }

/// <summary>With only one save allowed, "save and quit" leaves the world by another way than the main menu's.</summary>
[HarmonyPatch(typeof(Verse.Profile.MemoryUtility), nameof(Verse.Profile.MemoryUtility.ClearAllMapsAndWorld))]
internal static class EndWithWorld { static void Prefix() { if (Session.Stage is not (Stage.Off or Stage.Joining or Stage.Loading)) Session.Leave(null, toMenu: false); } }

/// <summary>
/// IDs the replica makes for itself (rooms, menus, a bill just ordered) must never meet an ID of the host.
/// They tell which counter they stand for, so that the host can put a real one in their place.
/// </summary>
[HarmonyPatch(typeof(UniqueIDsManager), "GetNextID")]
internal static class LocalIds
{
    internal const int First = 1_500_000_000; const int PerCounter = 5_000_000;
    /// <summary>The game's counters, in the same order in both games.</summary>
    static readonly AccessTools.FieldRef<UniqueIDsManager, int>[] counters =
        AccessTools.GetDeclaredFields(typeof(UniqueIDsManager)).Where(f => !f.IsStatic && f.FieldType == typeof(int)).Select(f => AccessTools.FieldRefAccess<UniqueIDsManager, int>(f)).ToArray();
    /// <summary>How many were made for each counter. The last is for a number that belongs to none of them.</summary>
    static readonly int[] made = new int[counters.Length + 1];
    /// <summary>What the guest says it has made. Any other number in its message is just a number, however large: the seed of a precept, a colour.</summary>
    static readonly int[] theirs = new int[counters.Length];
    /// <summary>Set while the host reads what the guest sent; the same made-up ID always becomes the same real one.</summary>
    static Dictionary<int, int>? replacing;

    internal static bool IsLocal(int id) => id >= First;

    static bool Prefix(ref int __0, ref int __result)
    {
        if (!Session.IsReplica) return true;
        int counter = 0; var ids = Find.UniqueIDsManager;
        while (counter < counters.Length && !System.Runtime.CompilerServices.Unsafe.AreSame(ref counters[counter](ids), ref __0)) counter++;
        __result = First + counter * PerCounter + made[counter]++ % PerCounter;
        return false;
    }

    internal static void WriteMade(BinaryWriter w)
    {
        w.Write((byte)counters.Length);
        for (int i = 0; i < counters.Length; i++) w.Write7BitEncodedInt(made[i]);
    }

    internal static void StartReplacing(BinaryReader r)
    {
        if (r.ReadByte() != counters.Length) throw new Codec.Problem("other counters");
        for (int i = 0; i < counters.Length; i++) theirs[i] = r.Read7BitEncodedInt();
        replacing = new();
    }
    internal static void StopReplacing() => replacing = null;

    internal static int FromGuest(int id)
    {
        if (replacing == null || !IsLocal(id)) return id;
        int counter = (id - First) / PerCounter;
        if (counter >= counters.Length || (id - First) % PerCounter >= theirs[counter]) return id;
        if (replacing.TryGetValue(id, out int real)) return real;
        return replacing[id] = counters[counter](Find.UniqueIDsManager)++;
    }

    internal static string FromGuest(string text) => replacing == null || !text.Contains('1') ? text :
        System.Text.RegularExpressions.Regex.Replace(text, @"(?<!\d)1[5-8]\d{8}(?!\d)", m => FromGuest(int.Parse(m.Value)).ToString());
}

/// <summary>Drawing asks how fast the game runs. The answer is the host's speed, not whether a local window is open.</summary>
[HarmonyPatch(typeof(TickManager), nameof(TickManager.TickRateMultiplier), MethodType.Getter)]
internal static class ReplicaRate
{
    static void Postfix(ref float __result) { if (Session.IsReplica) __result = ReplicaClock.Rate; }
}

/// <summary>Only when a window on the host's screen stops time. An ordinary pause must leave the speed buttons usable.</summary>
[HarmonyPatch(typeof(TickManager), nameof(TickManager.ForcePaused), MethodType.Getter)]
internal static class ReplicaForcePause
{
    static void Postfix(ref bool __result) { if (Session.IsReplica) __result = ReplicaClock.Rate == 0f && Find.TickManager.curTimeSpeed != TimeSpeed.Paused; }
}

/// <summary>By default the game stops when its window is in the background; in a session that would freeze the other player.</summary>
[HarmonyPatch(typeof(PrefsData), nameof(PrefsData.Apply))]
internal static class KeepRunning
{
    static void Postfix() { if (Session.Stage != Stage.Off || AutoTest.Requested) UnityEngine.Application.runInBackground = true; }
}

/// <summary>The game waits for a repaint before slow work starts. Without a window that never comes.</summary>
[HarmonyPatch(typeof(LongEventHandler.QueuedLongEvent), nameof(LongEventHandler.QueuedLongEvent.ShouldWaitUntilDisplayed), MethodType.Getter)]
internal static class HeadlessLongEvents
{
    static void Postfix(ref bool __result) { if (AutoTest.Headless) __result = false; }
}

/// <summary>A funeral for somebody whose body has just been destroyed stays on the host's list for a while. Here there is nobody left to name in the button, and all the grave's buttons would fail with it.</summary>
[HarmonyPatch(typeof(RitualObligationTargetFilter), nameof(RitualObligationTargetFilter.CanUseTarget))]
internal static class RitualForNobody
{
    static bool Prefix(RitualObligationTargetFilter __instance, RitualObligation? obligation, ref RitualTargetUseReport __result)
    {
        if (!Session.IsReplica || obligation == null || obligation.targetA.Thing != null) return true;
        if (__instance is not (RitualObligationTargetWorker_GraveWithTarget or RitualObligationTargetWorker_AnyEmptyGrave or RitualObligationTargetWorker_AnyRitualSpotOrAltar_Scarification)) return true;
        __result = false; return false;
    }
}

/// <summary>The steps of a job exist in the host's game only. Whoever stands still while eating is taken to be chewing; it is for the arrow at the bar.</summary>
[HarmonyPatch]
internal static class Chewing
{
    static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (var type in new[] { typeof(JobDriver_Ingest), typeof(JobDriver_EatAtCannibalPlatter) }) yield return AccessTools.PropertyGetter(type, nameof(IEatingDriver.GainingNutritionNow));
    }
    static bool Prefix(JobDriver __instance, ref bool __result)
    {
        if (!Session.IsReplica) return true;
        __result = __instance.pawn.pather is { Moving: false } && __instance.job.targetA.Thing is { Destroyed: false } food && (__instance is not JobDriver_Ingest || food.def.IsNutritionGivingIngestible);
        return false;
    }
}

/// <summary>
/// Saving forgets a ship that is destroyed. The game ends such a ship one tick later and then fails, every tick
/// from there on, because there is no ship left to ask: here every new snapshot can fall between the two.
/// </summary>
[HarmonyPatch(typeof(TransportShip), nameof(TransportShip.Dispose))]
internal static class EndLostShip
{
    static bool Prefix(TransportShip __instance)
    {
        if (__instance.shipThing != null || !__instance.def.playerShuttle) return true;
        QuestUtility.SendQuestTargetSignals(__instance.questTags, "Disposed", __instance.Named("SUBJECT"));
        Find.TransportShipManager.DeregisterShipObject(__instance);
        return false;
    }
}

/// <summary>The letter's map can be gone. The host's letter still holds on to it, the guest's has nothing to look at, and the game does not expect that.</summary>
[HarmonyPatch(typeof(ChoiceLetter_AcceptJoiner), nameof(ChoiceLetter_AcceptJoiner.MapToUse), MethodType.Getter)]
internal static class JoinerWithoutMap
{
    static bool Prefix(ChoiceLetter_AcceptJoiner __instance, ref Map? __result)
    {
        if (__instance.lookTargets != null) return true;
        __result = __instance.overrideMap ?? Find.AnyPlayerHomeMap;
        return false;
    }
}
