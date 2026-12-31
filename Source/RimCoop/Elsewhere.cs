using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RimCoop;

/// <summary>
/// Some things the host's game makes only for the map that the host looks at. When a guest looks at another one, it does them there as well: for as long
/// as one such method runs, that map is the one being looked at, and whatever comes of it goes to the guests but not to the host's own screen.
/// </summary>
internal static class Elsewhere
{
    /// <summary>This is made for guests only.</summary>
    internal static bool Now;
    static sbyte before;

    /// <summary>A guest looks there, and the host does not.</summary>
    static bool Is(Map? map) => !Now && map != null && Find.CurrentMap != map && Effects.Recording && Pointers.Sees(map);

    static bool Begin(Map? map)
    {
        return Is(map) && Switch(map!);
    }
    static bool Switch(Map map)
    {
        if (Find.Maps.IndexOf(map) is var index && index < 0 || Pointers.View(map) is not { } view) return false;
        Now = true; before = Current.Game.currentMapIndex; Current.Game.currentMapIndex = (sbyte)index; CameraDriver.lastViewRect = view; CameraDriver.lastViewRectGetFrame = Time.frameCount; return true;
    }
    static void End(bool begun) { if (!begun) return; Now = false; if (Current.Game != null) Current.Game.currentMapIndex = before; CameraDriver.lastViewRectGetFrame = -1; }

    /// <summary>Works out how something looks there.</summary>
    internal static void Look(Map map, Action what) { bool begun = !Now && Switch(map); try { what(); } finally { End(begun); } }

    /// <summary>The marks of poison and frost of Ariandel's library.</summary>
    [HarmonyPatch]
    static class Marks
    {
        static MethodInfo? show, target;
        static bool Prepare() => (show ??= AccessTools.TypeByName("AriandelLibrary.StatusEffectBehavior_PrefabPresentation")?.GetMethod("UpdatePresentation")) is { } found && found.GetParameters().Length == 1 && (target ??= AccessTools.PropertyGetter(found.GetParameters()[0].ParameterType, "Target")) != null;
        static MethodBase TargetMethod() => show!;
        static void Prefix(object __0, out bool __state) => __state = Effects.Recording && target!.Invoke(__0, null) is Thing { Spawned: true } on && Begin(on.Map);
        static void Finalizer(bool __state) => End(__state);
    }

    // Only what makes a picture or a noise and nothing else. The host's own map must not be another one while somebody is killed or a window is opened.
    [HarmonyPatch]
    static class Things
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(CompEffecter), nameof(CompEffecter.CompTick)); yield return AccessTools.Method(typeof(CompCameraShaker), nameof(CompCameraShaker.CompTick));
            yield return AccessTools.Method(typeof(CompAnimalInsanityPulser), "DoAnimalInsanityPulse");
        }
        static void Prefix(ThingComp __instance, out bool __state) => __state = Begin(__instance.parent.MapHeld);
        static void Finalizer(bool __state) => End(__state);
    }
    [HarmonyPatch]
    static class Used
    {
        static IEnumerable<MethodBase> TargetMethods() { yield return AccessTools.Method(typeof(CompUseEffect), nameof(CompUseEffect.DoEffect)); yield return AccessTools.Method(typeof(CompUseEffect_PlaySound), nameof(CompUseEffect.DoEffect)); }
        static void Prefix(Pawn __0, out bool __state) => __state = Begin(__0?.Map);
        static void Finalizer(bool __state) => End(__state);
    }
    [HarmonyPatch(typeof(Building), "DoDestroyEffects")]
    static class Falls { static void Prefix(Map __0, out bool __state) => __state = Begin(__0); static void Finalizer(bool __state) => End(__state); }

    [HarmonyPatch(typeof(UndercaveMapComponent), nameof(UndercaveMapComponent.MapComponentTick))]
    static class Undercave
    {
        static void Prefix(UndercaveMapComponent __instance, out bool __state)
        {
            __state = Begin(__instance.map);
            // The rumble is either for the host or for the others.
            if (__instance.collapsingSustainer is not { Ended: false } rumble) return;
            // It goes on for hours. Whoever has come since it began has to hear of it as well.
            if (Sounds.IsSilent(rumble) != __state) rumble.End(); else if (!__state && Effects.Recording && Find.CurrentMap == __instance.map) Sounds.Everywhere(rumble, __instance.map);
        }
        static void Finalizer(bool __state) => End(__state);
    }

    [HarmonyPatch(typeof(Skyfaller), "Impact")]
    static class Lands { static void Prefix(Skyfaller __instance) { if (__instance.def.skyfaller.cameraShake > 0f && Is(__instance.Map)) Effects.Shake(__instance.Map, __instance.def.skyfaller.cameraShake); } }

    [HarmonyPatch(typeof(PitGate), "Tick")]
    static class Pit { static void Postfix(PitGate __instance) { if (__instance.Spawned && __instance.IsCollapsing && __instance.CollapseStage == 2 && Is(__instance.Map) && Rand.MTBEventOccurs(2f, 60f, 1f)) Effects.Shake(__instance.Map, 0.2f); } }

    /// <summary>The game ends its own two when the host looks away, so these are others.</summary>
    [HarmonyPatch(typeof(Building_VoidMonolith), "Tick")]
    static class Gleams
    {
        static Effecter? around, node;
        static void Postfix(Building_VoidMonolith __instance)
        {
            bool shown = __instance.Spawned && Find.Anomaly.Level == MonolithLevelDefOf.Gleaming.level && Begin(__instance.Map);
            try
            {
                if (shown)
                {
                    var at = __instance.EffecterInfo; around ??= EffecterDefOf.MonolithGleaming_Sustained.Spawn(); around.EffectTick(at, at);
                    node ??= EffecterDefOf.MonolithGleamingVoidNode.Spawn(__instance, __instance.Map); node.EffectTick(at, at);
                }
                else if (around != null || node != null) { around?.Cleanup(); node?.Cleanup(); around = node = null; }
            }
            finally { End(shown); }
        }
    }

    /// <summary>An animal calls where somebody can see it, and does not ask on which map that is.</summary>
    [HarmonyPatch(typeof(Pawn_CallTracker), "TryDoCall")]
    static class Calls
    {
        static void Postfix(Pawn_CallTracker __instance, Pawn ___pawn)
        {
            if (Now || !___pawn.Spawned || !Effects.Recording || !Pointers.Sees(___pawn.Map, ___pawn.Position) || Find.CameraDriver.CurrentViewRect.ExpandedBy(10).Contains(___pawn.Position)) return;
            if (___pawn.Downed || !___pawn.Awake() || ___pawn.IsPsychologicallyInvisible() || ___pawn.Position.Fogged(___pawn.Map) || ___pawn.IsColonyMech && ___pawn.IsCharging()) return;
            Now = true; try { __instance.DoCall(); } finally { Now = false; }
        }
    }
}
