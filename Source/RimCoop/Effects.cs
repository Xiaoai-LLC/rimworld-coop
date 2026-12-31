using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop;

/// <summary>
/// What is seen and heard only for a moment: smoke, sparks, beams, numbers over somebody's head, shots, a jolt. The host's game makes it
/// while time goes on. Nothing in the world depends on it, so it is sent as it is made, and never compared.
/// Two kinds: what happens once goes out with the frame (<see cref="Once"/>); what lasts is compared with what the guests have, like
/// everything else (<see cref="Motes"/>, <see cref="Sounds"/>).
/// </summary>
internal static partial class Effects
{
    /// <summary>Everything about one map follows the line that names it. Up to Shot these are over in a moment; the others say how something is from now on.</summary>
    internal enum Once : byte { End, Map, Fleck, Sound, SoundForAll, Shake, LongShake, Blast, Quake, Sky, Hurt, Deflected, Blow, Shot, Shield, Dome, Aim, Stance, Mote, MoteGone, Noise, NoiseGone, Flight, Moves, Lies, Chain, Visit, Prefab, PrefabEnds, PrefabGone, Alive }

    /// <summary>In bytes for a second and at one time. A wood on fire makes more smoke than anybody can see, and it must not take the place of what matters: only flecks are left out.</summary>
    const double Flow = 60_000, Pool = 25_000;

    static readonly MemoryStream body = new(); static readonly BinaryWriter w = new(body);
    static int mapNow = -1; static float sentAt, checkedAt; static double room = Pool;
    /// <summary>The player's own click starts a job at once, and with it the first of what is seen of it.</summary>
    static int starting;
    internal static long Flecks, Bytes, Dropped, Shown, Failed;
    /// <summary>How often each kind was sent or shown.</summary>
    internal static readonly long[] Count = new long[Enum.GetValues<Once>().Length];

    // ---- host

    /// <summary>Somebody listens.</summary>
    internal static bool Watched => Session.Stage == Stage.HostPlaying && ThingSync.Watching && Session.HasListeners;
    /// <summary>And time goes on, or an order is carried out. What the game draws around that, a guest's game draws itself: breath, footprints.</summary>
    internal static bool Recording => (Screens.Ticking || RemoteHand.Active || starting > 0) && Watched && UnityData.IsInMainThread;

    [HarmonyPatch(typeof(Verse.AI.Pawn_JobTracker), nameof(Verse.AI.Pawn_JobTracker.StartJob))]
    static class Starting { static void Prefix() => starting++; static void Finalizer() => starting--; }

    /// <summary>The world is about to go out as a whole. Who gets it has to hear about everything that goes on in it.</summary>
    internal static void Begin() { Prepare(); Motes.Again(); Sounds.Again(); Prefabs.Again(); Flights.Begin(); PawnMotion.Again(); }

    static bool prepared;
    /// <summary>What takes longer the first time. In the middle of a fight that would be felt.</summary>
    internal static void Prepare()
    {
        if (prepared) return; prepared = true; Pictures.Prepare();
        foreach (var type in DefDatabase<ThingDef>.AllDefsListForReading.Where(d => d.mote != null && d.thingClass != null && typeof(Mote).IsAssignableFrom(d.thingClass)).Select(d => d.thingClass).Distinct())
            try { Motes.Learn(type); } catch (Exception e) { RimCoopMod.Complain($"effects of {type} cannot be sent: {e.Message}"); }
    }

    internal static void End()
    {
        body.SetLength(0); mapNow = -1; shakes.Clear(); room = Pool; starting = 0; Flecks = Bytes = Dropped = Shown = Failed = 0; Array.Clear(Count); made.Clear(); showing = false;
        Motes.End(); Sounds.End(); Prefabs.End(); Visits.End(); Stances.End(); Flights.End();
    }

    /// <summary>The next thing to write down happens on this map. Without a map, it does not matter where.</summary>
    internal static BinaryWriter Add(Once kind, Map? map)
    {
        if (map != null && map.uniqueID != mapNow) { w.Write((byte)Once.Map); w.Write(mapNow = map.uniqueID); }
        Count[(int)kind]++; w.Write((byte)kind); return w;
    }

    /// <summary>One of these at a time, and whole or not at all. Much of it runs through code of mods, and no picture is worth more than the host's game.</summary>
    /// <returns>Whether it is written.</returns>
    internal static bool Whole<T>(T about, Action<T> write)
    {
        long before = body.Length; int map = mapNow;
        try { write(about); return true; }
        catch (Exception e) { body.SetLength(before); mapNow = map; if (Failed++ < 20) RimCoopMod.Complain($"an effect of {about} cannot be sent: {e}"); return false; }
    }

    /// <summary>After everything else of a frame: whatever is named here has arrived by then.</summary>
    internal static void Send(Net net)
    {
        Pointers.LookAround(); float now = Time.realtimeSinceStartup; room = Math.Min(Pool, room + Flow * Math.Min(1f, now - sentAt)); sentAt = now;
        foreach (var (map, (more, least)) in shakes) { var w = Add(Once.Shake, map); w.Write((Half)more); w.Write((Half)least); } shakes.Clear();
        Flights.Write(); PawnMotion.WriteHeld(); Stances.Write(); Motes.Write(); Sounds.Write(); Prefabs.Write();
        // Whatever should have ended and has not, for whatever reason, does so now.
        if (now - checkedAt > 5f) { checkedAt = now; var w = Add(Once.Alive, null); Motes.WriteAlive(w); Sounds.WriteAlive(w); Prefabs.WriteAlive(w); }
        if (body.Length == 0) return;
        Bytes += body.Length; room = Math.Max(-Pool, room - body.Length); net.Send(Msg.Effects, m => m.Write(body.GetBuffer(), 0, (int)body.Length));
        body.SetLength(0); mapNow = -1;
    }

    internal static void Write(BinaryWriter w, TargetInfo target)
    {
        var thing = target.Thing; bool named = thing is { thingIDNumber: >= 0 } && !LocalIds.IsLocal(thing.thingIDNumber);
        var cell = thing != null ? thing.PositionHeld : target.Cell; w.Write((byte)(named ? 2 : cell.IsValid ? 1 : 0));
        if (named) w.Write(thing!.thingIDNumber); if (named || cell.IsValid) w.Write(cell);
    }

    /// <summary>The thing, as long as it is on a map, otherwise the place where it was.</summary>
    internal static TargetInfo ReadTarget(BinaryReader r, Map? map)
    {
        byte kind = r.ReadByte(); if (kind == 0) return TargetInfo.Invalid;
        var thing = kind == 2 ? Known.Thing(r.ReadInt32()) : null; var cell = r.ReadCell();
        return thing is { Destroyed: false, SpawnedOrAnyParentSpawned: true } ? new TargetInfo(thing) : map != null && cell.InBounds(map) ? new TargetInfo(cell, map) : TargetInfo.Invalid;
    }

    // ---- a small picture that flies, grows and fades by itself

    [Flags] enum Has : ushort { Rotation = 1, Size = 2, Color = 4, Direction = 8, Velocity = 16, Spin = 32, Solid = 64, Air = 128, Link = 256, Target = 512, Orbit = 1024, Age = 2048 }

    static void Write(in FleckCreationData f, Map map)
    {
        // These answer a click, and whoever has clicked sees them already.
        if (f.def == null || f.def == FleckDefOf.FeedbackGoto || f.def == FleckDefOf.FeedbackShoot || f.def == FleckDefOf.FeedbackMelee || f.def == FleckDefOf.FeedbackEquip) return;
        if (room < body.Length) { Dropped++; return; }
        Has has = 0;
        if (f.rotation != 0f) has |= Has.Rotation; if (f.exactScale != null) has |= Has.Size; if (f.instanceColor != null) has |= Has.Color; if (f.velocitySpeed != 0f) has |= Has.Direction;
        if (f.velocity != null) has |= Has.Velocity; if (f.rotationRate != 0f) has |= Has.Spin; if (f.solidTimeOverride != null) has |= Has.Solid; if (f.airTimeLeft != null) has |= Has.Air;
        if (f.link.Linked) has |= Has.Link; if (f.targetSize != 0f) has |= Has.Target; if (f.orbitSpeed != 0f) has |= Has.Orbit; if (f.ageTicksOverride != -1) has |= Has.Age;
        var w = Add(Once.Fleck, map); Flecks++;
        w.Write(f.def.shortHash); w.Write((ushort)has); w.Write(f.spawnPosition.x); w.Write(f.spawnPosition.z); w.Write((Half)f.scale);
        if ((has & Has.Rotation) != 0) w.Write((Half)f.rotation); if ((has & Has.Size) != 0) Parts.Put(w, f.exactScale!.Value); if ((has & Has.Color) != 0) Parts.Put(w, f.instanceColor!.Value);
        if ((has & Has.Direction) != 0) { w.Write((Half)f.velocityAngle); w.Write((Half)f.velocitySpeed); } if ((has & Has.Velocity) != 0) Parts.Put(w, f.velocity!.Value);
        if ((has & Has.Spin) != 0) w.Write((Half)f.rotationRate); if ((has & Has.Solid) != 0) w.Write((Half)f.solidTimeOverride!.Value); if ((has & Has.Air) != 0) w.Write(f.airTimeLeft!.Value);
        if ((has & Has.Link) != 0) { Write(w, f.link.Target); w.Write(f.link.detachAfterTicks); }
        if ((has & Has.Target) != 0) w.Write((Half)f.targetSize); if ((has & Has.Orbit) != 0) { w.Write((Half)f.orbitSpeed); w.Write((Half)f.orbitSnapStrength); }
        if ((has & Has.Age) != 0) w.Write(f.ageTicksOverride);
    }

    static FleckCreationData ReadFleck(BinaryReader r, Map? map)
    {
        ushort name = r.ReadUInt16(); var has = (Has)r.ReadUInt16();
        var f = new FleckCreationData { def = DefDatabase<FleckDef>.GetByShortHash(name), spawnPosition = new Vector3(r.ReadSingle(), 0f, r.ReadSingle()), scale = (float)r.ReadHalf(), ageTicksOverride = -1 };
        if ((has & Has.Rotation) != 0) f.rotation = (float)r.ReadHalf(); if ((has & Has.Size) != 0) f.exactScale = Parts.GetVector(r); if ((has & Has.Color) != 0) f.instanceColor = Parts.GetColor(r);
        if ((has & Has.Direction) != 0) { f.velocityAngle = (float)r.ReadHalf(); f.velocitySpeed = (float)r.ReadHalf(); } if ((has & Has.Velocity) != 0) f.velocity = Parts.GetVector(r);
        if ((has & Has.Spin) != 0) f.rotationRate = (float)r.ReadHalf(); if ((has & Has.Solid) != 0) f.solidTimeOverride = (float)r.ReadHalf(); if ((has & Has.Air) != 0) f.airTimeLeft = r.ReadSingle();
        if ((has & Has.Link) != 0) { var to = ReadTarget(r, map); int until = r.ReadInt32(); f.link = to.IsValid ? new FleckAttachLink(to) { detachAfterTicks = until } : FleckAttachLink.Invalid; }
        if ((has & Has.Target) != 0) f.targetSize = (float)r.ReadHalf(); if ((has & Has.Orbit) != 0) { f.orbitSpeed = (float)r.ReadHalf(); f.orbitSnapStrength = (float)r.ReadHalf(); }
        if ((has & Has.Age) != 0) f.ageTicksOverride = r.ReadInt32();
        // It goes round something that is not here.
        if ((has & Has.Orbit) != 0 && !f.link.Linked) f.def = null;
        return f;
    }

    [HarmonyPatch(typeof(FleckManager), nameof(FleckManager.CreateFleck))]
    static class SeeFleck
    {
        [HarmonyPriority(Priority.First)]
        static bool Prefix(FleckManager __instance, FleckCreationData __0)
        {
            if (Session.IsReplica) { if (!showing) Made(__0.def?.defName, Taking); return !Taking; }
            if (!Sounds.IsQuiet && Recording && __instance.parent is { } map && Pointers.Sees(map, __0.spawnPosition.ToIntVec3())) Write(__0, map);
            return true;
        }
    }

    /// <summary>The host's game makes little where the host does not look. Now it matters where anybody looks.</summary>
    [HarmonyPatch(typeof(GenView), nameof(GenView.ShouldSpawnMotesAt), typeof(IntVec3), typeof(Map), typeof(bool))]
    static class SeeElsewhere { static void Postfix(IntVec3 __0, Map __1, ref bool __result) { if (!__result && Recording && Pointers.Sees(__1, __0) && __0.InBounds(__1)) __result = true; } }

    // ---- a jolt

    /// <summary>What shakes depends on how far away the camera is, and that is another one for everybody.</summary>
    static int measured;

    [HarmonyPatch(typeof(DamageWorker), nameof(DamageWorker.ExplosionStart))]
    static class SeeBlast
    {
        static void Prefix(Explosion __0)
        {
            measured++; if (!Recording || !__0.doVisualEffects || !Pointers.Sees(__0.Map)) return;
            var w = Add(Once.Blast, __0.Map); w.Write(__0.Position); w.Write((Half)(4f * __0.radius * __0.screenShakeFactor));
        }
        static void Finalizer() => measured--;
    }

    [HarmonyPatch(typeof(SubEffecter_CameraShake), nameof(SubEffecter_CameraShake.DoShake))]
    static class SeeQuake
    {
        static void Prefix(SubEffecter_CameraShake __instance, TargetInfo __0)
        {
            measured++; if (!Recording || !Pointers.Sees(__0.Map)) return;
            var w = Add(Once.Quake, __0.Map); w.Write(__0.Cell); w.Write((Half)__instance.def.cameraShake.Average); w.Write((Half)__instance.def.distanceAttenuationMax); w.Write((Half)__instance.def.distanceAttenuationScale);
        }
        static void Finalizer() => measured--;
    }

    /// <summary>In this frame: what is added to the shaking, and how much it is at least. Something that trembles for a while says the second in every tick.</summary>
    static readonly Dictionary<Map, (float More, float Least)> shakes = new();
    internal static void Shake(Map? map, float more, float least = 0f)
    {
        if (map == null || !Pointers.Sees(map)) return;
        var now = shakes.GetValueOrDefault(map); shakes[map] = (Mathf.Clamp(now.More + more, 0f, 10f), Mathf.Clamp(least, now.Least, 10f));
    }

    [HarmonyPatch(typeof(CameraShaker), nameof(CameraShaker.DoShake), typeof(float))]
    static class SeeShake { static bool Prefix(float __0) { if (measured == 0 && Screens.Ticking && Recording) Shake(Find.CurrentMap, __0); return !Elsewhere.Now; } }
    [HarmonyPatch(typeof(CameraShaker), nameof(CameraShaker.SetMinShake))]
    static class SeeLeastShake { static bool Prefix(float __0) { if (measured == 0 && Screens.Ticking && Recording) Shake(Find.CurrentMap, 0f, __0); return !Elsewhere.Now; } }
    [HarmonyPatch(typeof(CameraShaker), nameof(CameraShaker.DoShake), typeof(float), typeof(int))]
    static class SeeLongShake { static bool Prefix(float __0, int __1) { if (measured == 0 && Screens.Ticking && Recording) { var w = Add(Once.LongShake, null); w.Write((Half)__0); w.Write(__1); } return !Elsewhere.Now; } }

    static void Quake(IntVec3 at, float strength, float far, float share)
    {
        var camera = Find.CameraDriver; float near = 1f - Mathf.Clamp01((at - camera.MapPosition).LengthHorizontal / far); near *= 1f - camera.ZoomRootSize.Remap(11f, 60f, 0f, 1f);
        camera.shaker.DoShake(strength * Mathf.Lerp(1f, near, share));
    }

    // ---- guest

    /// <summary>What the host has sent is being put in place. Smoke and noise that come from that are not what has happened: it comes from the host as well.</summary>
    internal static bool Taking;
    static bool showing;
    /// <summary>What this game has made without being told, or would have made: whatever the host sends as well would be there twice.</summary>
    static readonly Dictionary<string, int> made = new();
    internal static void Made(string? what, bool held) { string name = (held ? "-" : "") + what; made[name] = made.GetValueOrDefault(name) + 1; }

    /// <param name="late">This has happened while the world was still loading.</param>
    internal static void Apply(BinaryReader r, bool late)
    {
        Map? map = null; Once kind = Once.End, before = Once.End;
        // Nothing in the game depends on it. Every one of these is read to its end before anything is done with it, so when one fails the next can still be read.
        while (r.BaseStream.Position < r.BaseStream.Length)
        {
            try
            {
                before = kind; kind = (Once)r.ReadByte();
                if (kind == Once.Map) { int id = r.ReadInt32(); map = Find.Maps.Find(m => m.uniqueID == id); continue; }
                // Only what is on the screen now. Nobody sees the rest, and it is over in a moment.
                bool here = !late && map != null && map == Find.CurrentMap; Shown++; if ((int)kind < Count.Length) Count[(int)kind]++;
                switch (kind)
                {
                    case Once.Fleck: var fleck = ReadFleck(r, map); if (here && fleck.def != null) { Flecks++; showing = true; try { map!.flecks.CreateFleck(fleck); } finally { showing = false; } } break;
                    case Once.Sound: Sounds.ReadOne(r, map, here); break;
                    case Once.SoundForAll: Sounds.ReadForAll(r, map, late); break;
                    case Once.Shake: float more = (float)r.ReadHalf(), least = (float)r.ReadHalf(); if (!here) break; Find.CameraDriver.shaker.DoShake(more); if (least > 0f) Find.CameraDriver.shaker.SetMinShake(least); break;
                    case Once.LongShake: float all = (float)r.ReadHalf(); int ticks = r.ReadInt32(); if (!late) Find.CameraDriver.shaker.DoShake(all, ticks); break; // The game does not ask either which map is shown.
                    case Once.Blast: var blast = r.ReadCell(); float power = (float)r.ReadHalf(); if (here) Find.CameraDriver.shaker.DoShake(power / Mathf.Max(1f, (blast.ToVector3Shifted() - Find.Camera.transform.position).magnitude)); break;
                    case Once.Quake: var at = r.ReadCell(); float a = (float)r.ReadHalf(), b = (float)r.ReadHalf(), c = (float)r.ReadHalf(); if (here && b > 0f) Quake(at, a, b, c); break;
                    case Once.Sky: ReadSky(r, here ? map : null); break;
                    case Once.Hurt or Once.Deflected or Once.Blow or Once.Shot or Once.Shield or Once.Dome or Once.Aim or Once.Stance: Stances.Read(kind, r, map, late); break;
                    case Once.Mote: Motes.Read(r, map, late); break;
                    case Once.MoteGone: Motes.Gone(r); break;
                    case Once.Noise: Sounds.ReadNoise(r, map); break;
                    case Once.NoiseGone: Sounds.NoiseGone(r); break;
                    case Once.Flight: Flights.Read(r); break;
                    case Once.Moves: PawnMotion.ReadHeld(r); break;
                    case Once.Lies: PawnMotion.ReadLie(r); break;
                    case Once.Alive: Motes.ReadAlive(r); Sounds.ReadAlive(r); Prefabs.ReadAlive(r); break;
                    case Once.Chain: Chains.Read(r, here); break;
                    case Once.Visit: Visits.Read(r, here ? map : null); break;
                    case Once.Prefab: Prefabs.Read(r, map); break;
                    case Once.PrefabEnds: Prefabs.ReadEnd(r); break;
                    case Once.PrefabGone: Prefabs.ReadGone(r); break;
                    default: throw new InvalidDataException($"an effect of kind {(byte)kind}");
                }
            }
            catch (Exception e)
            {
                if (Failed++ < 20) RimCoopMod.Complain($"an effect ({kind} after {before}) could not be shown: {e}");
                if (e is InvalidDataException or EndOfStreamException) return;
            }
        }
    }

    /// <summary>With every step of the guest's clock.</summary>
    internal static void Tick(int passed)
    {
        Flights.Tick(passed); Motes.Tick(Math.Min(passed, 15)); Visits.Tick(passed);
        foreach (var map in Find.Maps) if (map.weatherManager.eventHandler is { liveEvents.Count: > 0 } sky) for (int i = Math.Min(passed, 60); i > 0; i--) sky.WeatherEventHandlerTick();
    }

    internal static string Describe() => "effects: " + string.Join(", ", Enum.GetValues<Once>().Where(k => Count[(int)k] > 0).Select(k => $"{Count[(int)k]} {k}")) +
        $"; there now: {Motes.Lasting} motes, {Sounds.Lasting} noises, {Prefabs.Lasting} prefabs, {Flights.Count} that fly; {Dropped} flecks left out, {Failed} failed; {Flights.Bytes / 1024} KB for what flies" + (Bytes > 0 ? $", {Bytes / 1024} KB in all" : "") + (Motes.NotSent.Count > 0 ? "; motes not sent: " + string.Join(", ", Motes.NotSent.Select(n => $"{n.Value} {n.Key}")) : "")
        + (made.Count > 0 ? "\n  effects made here (with -: held back): " + string.Join(", ", made.OrderByDescending(m => m.Value).Take(40).Select(m => $"{m.Value} {m.Key}")) : "");
}
