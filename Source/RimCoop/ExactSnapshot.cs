using HarmonyLib;
using Verse;

namespace RimCoop;

/// <summary>
/// An ordinary save is close to the running game but not equal to it. The guest needs an equal one:
/// everything later is addressed by thing ID.
/// </summary>
internal static class ExactSnapshot
{
    internal static bool Saving;
}

/// <summary>Plain rock and similar things are normally saved as a grid of types and get new IDs when loaded.</summary>
[HarmonyPatch(typeof(CompressibilityDeciderUtility), nameof(CompressibilityDeciderUtility.IsSaveCompressible))]
internal static class KeepRockIds
{
    static bool Prefix(ref bool __result)
    {
        if (!ExactSnapshot.Saving) return true;
        __result = false;
        return false;
    }
}

/// <summary>Loading gives up a rock or wall when a pawn or an item is stuck inside it. The host still has it.</summary>
[HarmonyPatch(typeof(GenSpawn), nameof(GenSpawn.SpawnBuildingAsPossible))]
internal static class KeepOccupiedBuildings
{
    static bool Prefix(Building __0, Map __1, bool __2)
    {
        if (Session.Stage != Stage.Loading || !__0.OccupiedRect().InBounds(__1)) return true;
        GenSpawn.Spawn(__0, __0.Position, __1, __0.Rotation, WipeMode.FullRefund, __2);
        return false;
    }
}

/// <summary>Loading completes what an older version of the game had not saved yet. The host has not got it either, and its ID would be made up here.</summary>
[HarmonyPatch]
internal static class AddNothing
{
    static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(RimWorld.Ideo), nameof(RimWorld.Ideo.AddPrecept));
        yield return AccessTools.Method(typeof(RimWorld.Apparel), nameof(RimWorld.Apparel.FillOrUpdateAbilities));
    }
    static bool Prefix(object __instance) => Scribe.mode != LoadSaveMode.PostLoadInit || Session.Stage != Stage.Loading && !Session.IsReplica || __instance is RimWorld.Apparel { abilities: not null };
}

/// <summary>The spot arrives before the animals tied to it, and the game would untie them.</summary>
[HarmonyPatch(typeof(RimWorld.CompHitchingSpot), nameof(RimWorld.CompHitchingSpot.PostExposeData))]
internal static class KeepTied
{
    static bool Prefix(RimWorld.CompHitchingSpot __instance)
    {
        if (Scribe.mode != LoadSaveMode.PostLoadInit || Session.Stage != Stage.Loading && !Session.IsReplica) return true;
        __instance.ropedPawns?.RemoveAll(p => p == null); return false;
    }
}

/// <summary>Rock chunks are turned at random whenever they are placed, also while loading.</summary>
[HarmonyPatch(typeof(GenSpawn), nameof(GenSpawn.Spawn), typeof(Thing), typeof(IntVec3), typeof(Map), typeof(Rot4), typeof(WipeMode), typeof(bool), typeof(bool))]
internal static class KeepRotation
{
    static void Prefix(Rot4 __3, out Rot4 __state) => __state = __3;
    static void Postfix(Thing __0, Rot4 __state) { if (Session.Stage == Stage.Loading && __0.def.randomizeRotationOnSpawn) __0.rotationInt = __state; }
}

/// <summary>Loading places buildings last, and each one clears filth and the like from its cells. The host still has them.</summary>
[HarmonyPatch]
internal static class KeepThingsUnderBuildings
{
    static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(GenSpawn), nameof(GenSpawn.WipeExistingThings));
        yield return AccessTools.Method(typeof(GenSpawn), nameof(GenSpawn.WipeAndRefundExistingThings));
    }
    static bool Prefix() => Session.Stage != Stage.Loading;
}

/// <summary>
/// Beds, graves, thrones and their owners arrive one after the other. The game would strike out an owner whose
/// own news is not there yet, and have an owner claim the place again, with everything that follows from that.
/// </summary>
[HarmonyPatch]
internal static class KeepOwners
{
    static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(RimWorld.CompAssignableToPawn_Bed), "PostPostExposeData");
        yield return AccessTools.Method(typeof(RimWorld.CompAssignableToPawn_DeathrestCasket), "PostPostExposeData");
        yield return AccessTools.Method(typeof(RimWorld.Pawn_Ownership), "ExposeData");
    }
    internal static bool Prefix() => Scribe.mode != LoadSaveMode.PostLoadInit || Session.Stage != Stage.Loading && !Session.IsReplica;
}

/// <summary>The same for the kinds that do it in the middle of their own loading.</summary>
[HarmonyPatch]
internal static class KeepOtherOwners
{
    static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        foreach (var type in new[] { typeof(RimWorld.CompAssignableToPawn_Grave), typeof(RimWorld.CompAssignableToPawn_MeditationSpot), typeof(RimWorld.CompAssignableToPawn_Throne) })
            yield return AccessTools.DeclaredMethod(type, "PostExposeData");
    }
    static bool Prefix(RimWorld.CompAssignableToPawn __instance)
    {
        if (KeepOwners.Prefix()) return true;
        __instance.assignedPawns.RemoveAll(p => p == null); __instance.uninstalledAssignedPawns.RemoveAll(p => p == null);
        return false;
    }
}

/// <summary>
/// The game writes down when every meal was eaten and every word spoken, without end: a third of the save of an old colony.
/// The guest gets the latest of each kind. The rules that ask for more run on the host.
/// </summary>
[HarmonyPatch(typeof(RimWorld.HistoryEventsManager), nameof(RimWorld.HistoryEventsManager.ExposeData))]
internal static class ShortMemory
{
    const int Latest = 20;
    internal static bool On;
    static void Prefix(RimWorld.HistoryEventsManager __instance, out DefMap<RimWorld.HistoryEventDef, RimWorld.HistoryEventsManager.HistoryEventRecords>? __state)
    {
        __state = null; if (Scribe.mode != LoadSaveMode.Saving || !On && !ExactSnapshot.Saving) return;
        __state = __instance.colonistEvents; var few = new DefMap<RimWorld.HistoryEventDef, RimWorld.HistoryEventsManager.HistoryEventRecords>();
        foreach (var def in DefDatabase<RimWorld.HistoryEventDef>.AllDefsListForReading)
        {
            var all = __state[def]; if (all.ticksGame == null) continue;
            few[def] = new() { ticksGame = Last(all.ticksGame), customGoodwill = Last(all.customGoodwill) };
        }
        __instance.colonistEvents = few;
    }
    static System.Collections.Generic.List<int> Last(System.Collections.Generic.List<int> all) => all.Count <= Latest ? all : all.GetRange(all.Count - Latest, Latest);
    static void Finalizer(RimWorld.HistoryEventsManager __instance, DefMap<RimWorld.HistoryEventDef, RimWorld.HistoryEventsManager.HistoryEventRecords>? __state) { if (__state != null) __instance.colonistEvents = __state; }
}
