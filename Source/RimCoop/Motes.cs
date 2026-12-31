using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimCoop;

/// <summary>
/// Motes: numbers over somebody's head, beams, aiming lines, bars, speech bubbles. The game counts them as things but gives them no number
/// and does not save them. The host tells what is there, what somebody has changed about it, and when it is gone. What a mote does by
/// itself, such as flying and fading, it does here as well.
/// </summary>
internal static class Motes
{
    sealed class Told { internal int Id, Look; internal bool Kept, Driven; internal Parts Parts = null!; internal int[] Fields = null!; internal ulong Own, Said; internal float LookedAt; }
    static readonly Dictionary<Mote, Told> told = new(ReferenceEqualityComparer.Instance);
    static readonly Dictionary<Mote, string> left = new(ReferenceEqualityComparer.Instance);
    static int lastId, look;
    /// <summary>At one time, and in one frame. More sparks are not seen by anybody in such a crowd. A beam, a word or a bar is always sent.</summary>
    const int Most = 600, MostNew = 120;
    static bool IsSpark(Mote mote) => mote is MoteThrown and not MoteText && !IsDriven(mote);
    /// <summary>How often somebody may change one, in seconds.</summary>
    const float Often = 1 / 20f, Seldom = 0.2f;
    internal static long New, Changes; internal static readonly Dictionary<string, int> NotSent = new();

    internal static void End()
    {
        told.Clear(); left.Clear(); lastId = 0; New = Changes = 0; NotSent.Clear(); failing.Clear();
        here.Clear(); kept.Clear();
    }
    /// <summary>Somebody new is listening. The numbers stay: the others know them already.</summary>
    internal static void Again() { foreach (var one in told.Values) one.LookedAt = float.MinValue; }

    // ---- host

    static readonly Dictionary<Type, FieldInfo[]> maintained = new();
    static readonly Dictionary<FieldInfo, AccessTools.FieldRef<object, int>> ticks = new();
    /// <summary>Mote has a field for when somebody has last held on to it, and some mods add one of their own.</summary>
    static FieldInfo[] Maintained(Type type)
    {
        if (maintained.TryGetValue(type, out var known)) return known;
        var all = new List<FieldInfo>(); for (var t = type; t != null && typeof(Mote).IsAssignableFrom(t); t = t.BaseType) if (t.GetField("lastMaintainTick", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly) is { } field && field.FieldType == typeof(int)) { all.Add(field); ticks[field] = AccessTools.FieldRefAccess<object, int>(field); }
        return maintained[type] = all.ToArray();
    }
    internal static void Learn(Type type) { Parts.Of(type, typeof(Mote)); Maintained(type); }
    static bool IsDriven(Mote mote) => mote.def.mote.needsMaintenance || mote.def.mote.fadeOutUnmaintained || Maintained(mote.GetType()).Length > 1;
    /// <summary>Somebody holds on to it. Not everybody does that in every tick.</summary>
    static bool IsKept(Mote mote) { int now = Find.TickManager.TicksGame; foreach (var field in Maintained(mote.GetType())) if (now - ticks[field](mote) <= 4) return true; return false; }

    /// <summary>What a mote changes itself, or works out from what it hangs on.</summary>
    static ulong Own(Mote mote, Parts parts)
    {
        var how = mote.def.mote; bool linked = mote.link1.Linked, flies = mote is MoteThrown, spans = mote is MoteDualAttached; ulong own = 0;
        for (int i = 0; i < parts.All.Length; i++)
            if (parts.All[i].Name switch
                {
                    nameof(Mote.exactPosition) => linked || flies, nameof(Mote.exactRotation) => flies || mote.rotationRate != 0f || spans && how.rotateTowardsTarget,
                    nameof(Mote.linearScale) => how.growthRate != 0f || spans && how.scaleToConnectTargets, nameof(Mote.curvedScale) => how.scalers != null,
                    "velocity" or "airTimeLeft" or nameof(Mote.rotationRate) => flies, "startSpatialPosition" or "currentSpatialPosition" or "currentscale" => true, _ => false,
                }) own |= 1ul << i;
        return own;
    }

    /// <summary>A marker that answers a click, told by its own mod or by nobody.</summary>
    static bool IsPrivate(Mote mote) => mote.GetType().Name == "MotePlayerPing";

    internal static void Write()
    {
        if (RealTime.moteList is not { } list) return;
        look++; float now = Time.realtimeSinceStartup; int fresh = 0;
        foreach (var mote in list.allMotes)
        {
            if (mote is not { Spawned: true, Destroyed: false } || mote.def?.mote == null) continue;
            if (told.TryGetValue(mote, out var one))
            {
                one.Look = look; if (now - one.LookedAt < (one.Driven ? Often : Seldom)) continue;
                if (!Effects.Whole(mote, compare)) { told.Remove(mote); Leave(mote, mote.GetType().Name + " fails"); Effects.Add(Effects.Once.MoteGone, null).Write7BitEncodedInt(one.Id); }
                continue;
            }
            if (left.ContainsKey(mote) || !Pointers.Sees(mote.Map) || IsPrivate(mote)) continue;
            if (failing.Contains(mote.GetType())) continue; if ((told.Count >= Most || ++fresh > MostNew) && IsSpark(mote)) { Leave(mote, "too many"); continue; }
            if (!Effects.Whole(mote, begin)) failing.Add(mote.GetType());
        }
        if (told.Count + left.Count == 0) return;
        foreach (var (mote, one) in told) if (one.Look != look) { told.Remove(mote); Effects.Add(Effects.Once.MoteGone, null).Write7BitEncodedInt(one.Id); }
        if (left.Count > 0 && look % 60 == 0) foreach (var mote in left.Keys) if (!mote.Spawned) left.Remove(mote);
    }
    /// <summary>While a map is made for a caravan the game forgets all of them in every frame, and they are still there afterwards.</summary>
    [HarmonyPatch(typeof(RealtimeMoteList), nameof(RealtimeMoteList.Clear))]
    static class Remember { static bool Prefix() => Session.Stage != Stage.HostPlaying; }

    static readonly HashSet<Type> failing = new();
    static readonly Action<Mote> begin = Begin, compare = Compare;
    static void Begin(Mote mote)
    {
        var parts = Parts.Of(mote.GetType(), typeof(Mote));
        // It belongs to something that only the host's game has, and would fail here in every frame.
        if (parts.Strange.FirstOrDefault(f => f.GetValue(mote) != null) is { } strange) { Leave(mote, $"{mote.GetType().Name}.{strange.Name}"); return; }
        var one = new Told { Id = ++lastId, Look = look, LookedAt = Time.realtimeSinceStartup, Parts = parts, Driven = IsDriven(mote), Fields = parts.Look(mote), Own = Own(mote, parts) }; one.Kept = one.Driven && IsKept(mote);
        Write(mote, one); told[mote] = one; New++;
    }
    static void Compare(Mote mote)
    {
        var one = told[mote]; bool again = one.LookedAt == float.MinValue; one.LookedAt = Time.realtimeSinceStartup; bool kept = one.Driven && IsKept(mote); var fields = one.Parts.Look(mote); ulong changed = 0;
        for (int i = 0; i < fields.Length; i++) if (fields[i] != one.Fields[i]) changed |= 1ul << i;
        if (!again && kept == one.Kept && (changed & ~one.Own) == 0) return;
        one.Fields = fields; one.Kept = kept; one.Own = Own(mote, one.Parts); Changes++; Write(mote, one);
    }
    static void Leave(Mote mote, string why) { left[mote] = why; NotSent[why] = NotSent.GetValueOrDefault(why) + 1; }

    static void Write(Mote mote, Told one)
    {
        var w = Effects.Add(Effects.Once.Mote, mote.Map); w.Write7BitEncodedInt(one.Id); w.Write(mote.def.shortHash); w.Write(mote.Position); w.Write((byte)(mote.Rotation.AsInt | (one.Kept ? 4 : 0) | (one.Driven ? 8 : 0)));
        // The two clocks have nothing to do with each other, so it says how old it is.
        w.Write7BitEncodedInt(Math.Max(0, mote.def.mote.realTime ? (int)((Time.realtimeSinceStartup - mote.spawnRealTime) * 60f) : Find.TickManager.TicksGame - mote.spawnTick)); w.Write7BitEncodedInt(mote.pausedTicks);
        // Whoever has heard once of something hears of it again, also when it is as in a new one now.
        one.Said |= one.Parts.Special(mote, one.Fields); one.Parts.Write(w, mote, one.Said);
    }

    internal static void WriteAlive(BinaryWriter w) { w.Write7BitEncodedInt(told.Count); foreach (var one in told.Values) w.Write7BitEncodedInt(one.Id); }

    // ---- guest

    internal static void ReadAlive(BinaryReader r)
    {
        var alive = new HashSet<int>(); for (int n = r.Read7BitEncodedInt(); n > 0; n--) alive.Add(r.Read7BitEncodedInt());
        foreach (var (id, mote) in here) if (!alive.Contains(id)) { here.Remove(id); if (kept.Remove(id)) End(mote); }
    }

    static readonly Dictionary<int, Mote> here = new(); static readonly Dictionary<int, (Mote Mote, bool Kept)> kept = new();
    internal static int Shown => here.Count; internal static int Lasting => here.Count + told.Count;
    static bool showing;
    internal static IEnumerable<Mote> All => here.Values;

    internal static void Read(BinaryReader r, Map? map, bool late)
    {
        int id = r.Read7BitEncodedInt(); var def = DefDatabase<ThingDef>.GetByShortHash(r.ReadUInt16()); var cell = r.ReadCell(); byte flags = r.ReadByte(); int age = r.Read7BitEncodedInt(), paused = r.Read7BitEncodedInt(); var data = r.ReadBytes(r.ReadUInt16());
        bool driven = (flags & 8) != 0;
        if (map == null || def?.mote == null || !typeof(Mote).IsAssignableFrom(def.thingClass)) return;
        // It was over long before this world was open.
        if (late && !driven && def.mote.Lifespan < 10f) return;
        bool known = here.TryGetValue(id, out var mote) && mote is { Destroyed: false, Spawned: true } && mote.def == def; var parts = Parts.Of(def.thingClass, typeof(Mote));
        try
        {
            if (known) parts.Read(data, mote!, map, Own(mote!, parts));
            else
            {
                mote = (Mote)ThingMaker.MakeThing(def); parts.Read(data, mote, map); if (!cell.InBounds(map)) return;
                showing = true; try { GenSpawn.Spawn(mote, cell, map, new Rot4(flags & 3)); } finally { showing = false; }
                // Appearing changes some of them.
                parts.Read(data, mote, map); here[id] = mote;
            }
            mote!.spawnTick = Find.TickManager.TicksGame - age; mote.spawnRealTime = Time.realtimeSinceStartup - age / 60f; mote.pausedTicks = paused;
            // From now on it ends by itself unless the host goes on holding it. What needs nobody lasts until it is over.
            if (driven) { kept[id] = (mote, (flags & 4) != 0); Hold(mote); } else if (kept.Count > 0) kept.Remove(id);
        }
        catch (Exception e) { Drop(mote, e); here.Remove(id); kept.Remove(id); }
    }

    internal static void Gone(BinaryReader r) { int id = r.Read7BitEncodedInt(); kept.Remove(id); if (here.Remove(id, out var mote)) End(mote); }

    static void End(Mote mote) { try { if (!mote.Destroyed) mote.Destroy(); } catch (Exception e) { Drop(mote, e); } }
    static void Hold(Mote mote) { int now = Find.TickManager.TicksGame; foreach (var field in Maintained(mote.GetType())) ticks[field](mote) = now; }

    static readonly HashSet<Type> complained = new();
    static void Drop(Mote? mote, Exception e)
    {
        if (mote == null) return;
        if (complained.Add(mote.GetType())) RimCoopMod.Complain($"an effect {mote.def?.defName} of {mote.GetType().Name} fails: {e}");
        try { if (mote.Spawned) mote.DeSpawn(); } catch (Exception) { RealTime.moteList.allMotes.Remove(mote); }
    }

    static readonly List<Mote> going = new();
    internal static void Tick(int passed)
    {
        if (RealTime.moteList is not { allMotes: { Count: > 0 } all }) return;
        foreach (var (id, one) in kept) if (one.Mote.Destroyed) kept.Remove(id); else if (one.Kept) Hold(one.Mote);
        going.Clear(); going.AddRange(all);
        // What they set off while they fly has been set off in the host's game as well, and comes from there.
        bool before = Effects.Taking; Effects.Taking = true;
        try
        {
            // The guest makes some of its own, and nobody else would let them end.
            foreach (var mote in going) try { for (int i = 0; i < passed && mote is { Destroyed: false, Spawned: true }; i++) mote.Tick(); } catch (Exception e) { Drop(mote, e); }
        }
        finally { Effects.Taking = before; going.Clear(); }
        if (here.Count > 0) foreach (var (id, mote) in here) if (mote.Destroyed) here.Remove(id);
    }

    /// <summary>A thing of a mod that appears here may make one at once. The host's has done so too, and that one is on its way.</summary>
    [HarmonyPatch(typeof(GenSpawn), nameof(GenSpawn.Spawn), typeof(Thing), typeof(IntVec3), typeof(Map), typeof(Rot4), typeof(WipeMode), typeof(bool), typeof(bool))]
    static class OnlyTheHosts { static bool Prefix(Thing __0, ref Thing __result) { if (__0 is not Mote || !Session.IsReplica || showing) return true; Effects.Made("mote " + __0.def?.defName, Effects.Taking); if (!Effects.Taking) return true; __result = __0; return false; } }
}
