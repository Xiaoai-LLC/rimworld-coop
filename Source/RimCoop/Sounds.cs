using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RimCoop;

/// <summary>
/// What is heard on the map comes from the host: shots, steps of a machine, fire. A guest's own game would play some of it a second time and
/// never end the rest, so it stays silent there. What belongs to the screen, such as clicks, letters, music and rain, everybody makes for themselves.
/// </summary>
internal static class Sounds
{
    // ---- once

    internal static long Once; static int inFrame; static readonly Dictionary<(ushort, int), int> same = new();
    const int Most = 60, MostSame = 5;
    /// <summary>What is heard now belongs to something that everybody hears as a whole, or that a guest makes itself.</summary>
    static int quiet;

    [HarmonyPatch(typeof(SoundStarter), nameof(SoundStarter.PlayOneShot))]
    static class OnTheMap
    {
        [HarmonyPriority(Priority.First)]
        static bool Prefix(SoundDef __0, SoundInfo __1)
        {
            if (__1.IsOnCamera) return true;
            if (Session.IsReplica) { if (own == 0) Effects.Made("sound " + __0?.defName, held: true); return own > 0; }
            // Not only while time goes on: machines are switched on and off between two ticks as well.
            if (quiet > 0 || __0 == null || !Effects.Watched || !UnityData.IsInMainThread || __0.isUndefined || __0.sustain || __1.Maker.Map is not { } map || !Pointers.Sees(map)) return !Elsewhere.Now;
            // The game itself plays only a few of the same at once.
            if (++inFrame > Most) return !Elsewhere.Now; var key = (__0.shortHash, map.uniqueID); int count = same.GetValueOrDefault(key); if (count >= MostSame) return !Elsewhere.Now; same[key] = count + 1;
            Once++; var w = Effects.Add(Effects.Once.Sound, map); bool plain = __1.volumeFactor == 1f && __1.pitchFactor == 1f;
            w.Write(__0.shortHash); w.Write(__1.Maker.Cell); w.Write(plain); if (!plain) { w.Write((Half)__1.volumeFactor); w.Write((Half)__1.pitchFactor); }
            return !Elsewhere.Now;
        }
    }

    /// <summary>Thunder, the end of a quest: heard by everybody who is there, wherever they look.</summary>
    [HarmonyPatch(typeof(SoundStarter), nameof(SoundStarter.PlayOneShotOnCamera))]
    static class ForAll
    {
        static bool Prefix(SoundDef __0, Map __1)
        {
            // That of a message or a letter belongs to a window, which the host has as well.
            if (quiet > 0) return true;
            if (!Screens.Ticking || RemoteHand.Active || RemoteOpen.Current != null || __0 == null || !Effects.Recording) return !Elsewhere.Now;
            Once++; var w = Effects.Add(Effects.Once.SoundForAll, __1); w.Write(__0.shortHash); w.Write(__1 != null); return !Elsewhere.Now;
        }
    }

    internal static void ReadOne(BinaryReader r, Map? map, bool here)
    {
        var def = DefDatabase<SoundDef>.GetByShortHash(r.ReadUInt16()); var cell = r.ReadCell(); float volume = 1f, pitch = 1f; if (!r.ReadBoolean()) { volume = (float)r.ReadHalf(); pitch = (float)r.ReadHalf(); }
        if (!here || def == null || def.sustain) return;
        var info = SoundInfo.InMap(new TargetInfo(cell, map)); info.volumeFactor = volume; info.pitchFactor = pitch; Once++;
        own++; try { def.PlayOneShot(info); } finally { own--; }
    }
    internal static void ReadForAll(BinaryReader r, Map? map, bool late) { var def = DefDatabase<SoundDef>.GetByShortHash(r.ReadUInt16()); bool there = r.ReadBoolean(); if (late || def == null || there && map == null) return; Once++; def.PlayOneShotOnCamera(there ? map : null); }

    /// <summary>Everybody has these from their own game.</summary>
    [HarmonyPatch]
    static class Quiet
    {
        static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(Messages), nameof(Messages.Message), new[] { typeof(Message), typeof(bool) });
            yield return AccessTools.Method(typeof(LetterStack), nameof(LetterStack.ReceiveLetter), new[] { typeof(Letter), typeof(string), typeof(int), typeof(bool) });
            yield return AccessTools.Method(typeof(WindowStack), nameof(WindowStack.Add));
            yield return AccessTools.Method(typeof(DesignationManager), nameof(DesignationManager.AddDesignation));
            yield return AccessTools.Method(typeof(Sustainer), nameof(Sustainer.End)); yield return AccessTools.Method(typeof(Sustainer), "Cleanup");
        }
        static void Prefix(object? __instance) { quiet++; if (__instance is Sustainer) own++; }
        static void Finalizer(object? __instance) { quiet--; if (__instance is Sustainer) own--; }
    }
    /// <summary>What appears together with a mark on the map is made by the guest's own game.</summary>
    internal static bool IsQuiet => quiet > 0;

    // ---- what goes on until somebody ends it

    sealed class Told { internal int Id, Look; internal float Volume, Pitch, Size, At; internal int Params; }
    /// <summary>The rumble of a cave that falls in is everywhere on that map. The host's own is one of the game's; what only the others hear is only written down.</summary>
    static readonly Dictionary<Sustainer, (SoundDef Def, Map Map)> everywhere = new(ReferenceEqualityComparer.Instance);
    internal static bool IsSilent(Sustainer one) => one.def == silence;
    internal static void Everywhere(Sustainer one, Map map) => everywhere.TryAdd(one, (one.def, map));
    static readonly Dictionary<Sustainer, Told> told = new(ReferenceEqualityComparer.Instance); static int lastId, look; static bool again;
    internal static int Lasting => told.Count + wanted.Count;

    internal static void Again() => again = true;
    internal static void End()
    {
        told.Clear(); everywhere.Clear(); again = false; lastId = 0; Once = 0; inFrame = 0; same.Clear(); quiet = 0;
        foreach (var one in wanted.Values) Stop(one); wanted.Clear(); own = 0;
    }

    static float SizeOf(Sustainer one) => one.externalParams.sizeAggregator is { } size ? size.AggregateSize : -1f;

    internal static void Write()
    {
        inFrame = 0; same.Clear(); look++;
        if (Find.SoundRoot?.sustainerManager is not { } manager) return;
        float now = Time.realtimeSinceStartup;
        foreach (var sound in manager.AllSustainers) if (!sound.Ended && !sound.info.IsOnCamera && sound.def != null && sound.info.Maker.Map is { } map) Tell(sound, sound.def, map, now);
        if (everywhere.Count > 0) foreach (var (sound, (def, map)) in everywhere)
        {
            // Nobody but this looks after one that the host does not hear.
            if (!sound.Ended && IsSilent(sound) && Find.TickManager.TicksGame > sound.lastMaintainTick + 1) sound.End();
            if (sound.Ended) everywhere.Remove(sound); else Tell(sound, def, map, now);
        }
        again = false;
        foreach (var (sound, one) in told) if (one.Look != look) { told.Remove(sound); Effects.Add(Effects.Once.NoiseGone, null).Write7BitEncodedInt(one.Id); }
    }

    static void Tell(Sustainer sound, SoundDef def, Map map, float now)
    {
        bool fresh = !told.TryGetValue(sound, out var one); if (fresh) told[sound] = one = new Told { Id = ++lastId }; one!.Look = look;
        if (!fresh && !again) { if (now - one.At < 0.1f) return; one.At = now; }
        float size = SizeOf(sound); var parameters = sound.externalParams.storedParams; int sum = 0; foreach (var (name, value) in parameters) sum = HashCode.Combine(sum, name, value);
        if (!fresh && !again && one.Volume == sound.info.volumeFactor && one.Pitch == sound.info.pitchFactor && Math.Abs(size - one.Size) < 0.05f && sum == one.Params) return;
        one.At = now; one.Volume = sound.info.volumeFactor; one.Pitch = sound.info.pitchFactor; one.Size = size; one.Params = sum;
        var w = Effects.Add(Effects.Once.Noise, map); w.Write7BitEncodedInt(one.Id); w.Write(def.shortHash); bool all = sound.info.IsOnCamera; if (all) w.Write((byte)0); else Effects.Write(w, sound.info.Maker);
        w.Write((byte)((fresh && !again ? 1 : 0) | (all ? 2 : 0))); w.Write((Half)one.Volume); w.Write((Half)one.Pitch); w.Write((Half)size); w.Write((byte)Math.Min(parameters.Count, 20));
        int n = 0; foreach (var (name, value) in parameters) if (n++ < 20) { w.Write(name); w.Write(value); }
    }

    internal static void WriteAlive(BinaryWriter w) { w.Write7BitEncodedInt(told.Count); foreach (var one in told.Values) w.Write7BitEncodedInt(one.Id); }
    internal static void ReadAlive(BinaryReader r)
    {
        var alive = new HashSet<int>(); for (int n = r.Read7BitEncodedInt(); n > 0; n--) alive.Add(r.Read7BitEncodedInt());
        foreach (var (id, one) in wanted) if (!alive.Contains(id)) { wanted.Remove(id); Stop(one); }
    }

    sealed class Wanted : ISizeReporter
    {
        internal SoundDef Def = null!; internal TargetInfo At; internal Map? All; internal bool Fresh, Failed; internal float Volume, Pitch, Size; internal (string, float)[] Params = null!; internal Sustainer? Live;
        public float CurrentSize() => Size;
    }
    static readonly Dictionary<int, Wanted> wanted = new();
    /// <summary>A noise is made for the host now, or one of the host's ends.</summary>
    static int own;

    internal static void ReadNoise(BinaryReader r, Map? map)
    {
        int id = r.Read7BitEncodedInt(); var def = DefDatabase<SoundDef>.GetByShortHash(r.ReadUInt16()); var at = Effects.ReadTarget(r, map); byte flags = r.ReadByte(); bool fresh = (flags & 1) != 0, all = (flags & 2) != 0; float volume = (float)r.ReadHalf(), pitch = (float)r.ReadHalf(), size = (float)r.ReadHalf();
        var parameters = new (string, float)[r.ReadByte()]; for (int i = 0; i < parameters.Length; i++) parameters[i] = (r.ReadString(), r.ReadSingle());
        if (def is not { sustain: true } || (all ? map == null : !at.IsValid)) return;
        if (!wanted.TryGetValue(id, out var one) || one.Def != def) wanted[id] = one = new Wanted { Def = def, At = at, Fresh = fresh, All = all ? map : null };
        one.Volume = volume; one.Pitch = pitch; one.Size = size; one.Params = parameters; if (one.Live is { Ended: false }) Adjust(one);
    }
    internal static void NoiseGone(BinaryReader r) { if (wanted.Remove(r.Read7BitEncodedInt(), out var one)) Stop(one); }
    static void Stop(Wanted one) { if (one.Live is { Ended: false } live) try { live.End(); } catch (Exception e) { RimCoopMod.Complain($"a noise {one.Def} could not be ended: {e.Message}"); } one.Live = null; }

    static void Adjust(Wanted one)
    {
        var live = one.Live!; live.info.volumeFactor = one.Volume; live.info.pitchFactor = one.Pitch; foreach (var (name, value) in one.Params) live.externalParams[name] = value;
        if (one.Size >= 0f && live.externalParams.sizeAggregator == null) { live.externalParams.sizeAggregator = new SoundSizeAggregator(); live.externalParams.sizeAggregator.RegisterReporter(one); }
    }

    /// <summary>On a guest, in every frame. It ends by itself when nobody asks for it any more, also when this session breaks off.</summary>
    internal static void Frame()
    {
        if (wanted.Count == 0) return;
        foreach (var one in wanted.Values)
        {
            if (one.Failed) continue; if (one.All != null && one.All != Find.CurrentMap) { if (one.Live != null) Stop(one); continue; }
            try
            {
                if (one.Live is not { Ended: false })
                {
                    // Whoever has made it has gone from the map, or is only just coming.
                    if (one.All == null && one.At.HasThing && !one.At.Thing.SpawnedOrAnyParentSpawned) continue;
                    var info = one.All != null ? SoundInfo.OnCamera(MaintenanceType.PerFrame) : SoundInfo.InMap(one.At, MaintenanceType.PerFrame); info.volumeFactor = one.Volume; info.pitchFactor = one.Pitch; foreach (var (name, value) in one.Params) info.SetParameter(name, value);
                    own++; try { one.Live = one.Fresh ? one.Def.TrySpawnSustainer(info) : new Sustainer(one.Def, info); } finally { own--; }
                    one.Fresh = false; if (one.Live == null) { one.Failed = true; continue; }
                    Adjust(one);
                }
                one.Live.Maintain();
            }
            catch (Exception e) { one.Failed = true; RimCoopMod.Complain($"a noise {one.Def} fails: {e}"); }
        }
    }

    /// <summary>Nothing can be heard of it, and whoever holds it finds everything that belongs to one.</summary>
    static readonly SoundDef silence = new() { defName = "RimCoop_Silence", sustain = true, subSounds = new(), sustainFadeoutTime = 0f };
    static Sustainer Silent(SoundInfo info)
    {
        var one = (Sustainer)RuntimeHelpers.GetUninitializedObject(typeof(Sustainer));
        one.def = silence; one.info = info; one.endRealTime = -1f; one.subSustainers = new(); one.externalParams = new(); one.scopeFader = new(); return one;
    }

    [HarmonyPatch(typeof(SoundStarter), nameof(SoundStarter.TrySpawnSustainer))]
    static class Lasts
    {
        [HarmonyPriority(Priority.First)]
        static bool Prefix(SoundDef __0, SoundInfo __1, ref Sustainer? __result, out bool __state)
        {
            __state = false; if (Session.IsReplica && own == 0 && !__1.IsOnCamera) { Effects.Made("noise " + __0?.defName, held: true); __result = __0 == null ? null : Silent(__1); return false; }
            // With the noise that it begins with.
            bool all = __1.IsOnCamera && __1.Maintenance == MaintenanceType.PerTick && Effects.Recording && Find.CurrentMap != null && __0 != null;
            if (Elsewhere.Now && all) { __result = Silent(__1); __result.lastMaintainTick = Find.TickManager.TicksGame; everywhere[__result] = (__0!, Find.CurrentMap!); return false; }
            quiet++; __state = true; return true;
        }
        static void Postfix(SoundDef __0, SoundInfo __1, Sustainer? __result, bool __state)
        {
            if (__state && __result != null && __1.IsOnCamera && __1.Maintenance == MaintenanceType.PerTick && Effects.Recording && Find.CurrentMap is { } map) everywhere[__result] = (__0, map);
        }
        static void Finalizer(bool __state) { if (__state) quiet--; }
    }

    /// <summary>A fire that is seen here must not make the host's louder.</summary>
    [HarmonyPatch(typeof(SustainerAggregatorUtility), nameof(SustainerAggregatorUtility.AggregateOrSpawnSustainerFor))]
    static class Together
    {
        static bool Prefix(ISizeReporter __0, SoundInfo __2, ref Sustainer __result)
        {
            if (!Session.IsReplica) return true;
            __result = Silent(__2); __result.externalParams.sizeAggregator = new SoundSizeAggregator(); __result.externalParams.sizeAggregator.RegisterReporter(__0); return false;
        }
    }
}
