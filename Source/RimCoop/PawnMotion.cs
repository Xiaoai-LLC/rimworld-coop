using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimCoop;

/// <summary>Where pawns are and where they walk. One record per step; the replica fills in the time between.</summary>
internal static class PawnMotion
{
    struct Pose : IEquatable<Pose>
    {
        internal int Map; internal IntVec3 Pos, Next; internal byte Flags, Turn, Flight, Lift; internal ushort Moves; internal float Total, Left, Rate;
        // What is left of a step always changes, and so does the height of whoever takes off, so they are sent but not compared.
        public readonly bool Equals(Pose o) => Map == o.Map && Pos == o.Pos && Next == o.Next && Flags == o.Flags && Turn == o.Turn && Flight == o.Flight && Moves == o.Moves && Total == o.Total && Rate == o.Rate;
    }

    const byte Moving = 1, Blocked = 2, Flying = 4, Moves = 8;
    const int RepeatTicks = 120;
    static readonly Dictionary<int, Pose> sent = new();
    static readonly List<(int id, Pose pose)> changed = new();
    static readonly Dictionary<int, float> rates = new();
    static int lastTick; static bool stood;
    internal static long Records;

    internal static void Reset() { sent.Clear(); rates.Clear(); Records = 0; lastTick = -1; stood = false; early.Clear(); held.Clear(); lies.Clear(); angles.Clear(); }

    // ---- host

    /// <summary>Wings, and everything else that moves on a pawn by itself. It is in no save, and one that has come to its end is only taken away where the host looks.</summary>
    static ushort MovesOf(Pawn pawn) { var tree = pawn.Drawer.renderer.renderTree; return tree.AnimationFinished ? (ushort)0 : tree.currentAnimation?.shortHash ?? 0; }

    static Pose Read(Pawn pawn, int map)
    {
        var pather = pawn.pather;
        bool moving = pather is { moving: true };
        ushort moves = MovesOf(pawn); var flight = pawn.flight;
        return new Pose
        {
            Flight = (byte)(flight?.flightState ?? 0), Lift = (byte)Mathf.Clamp(flight?.lerpTick ?? 0, 0, 255), Moves = moves,
            Map = map, Pos = pawn.Position, Next = moving ? pather!.nextCell : pawn.Position,
            Flags = (byte)((moving ? Moving : 0) | (moving && pather!.cachedWillCollideNextCell ? Blocked : 0) | (flight is { Flying: true } ? Flying : 0) | (moves != 0 ? Moves : 0)),
            Turn = (byte)(pawn.Rotation.AsInt | ((int)(pawn.jobs?.posture ?? 0) << 2)),
            Total = moving ? pather!.nextCellCostTotal : 0, Left = moving ? pather!.nextCellCostLeft : 0,
            Rate = moving ? pather!.CostToPayThisTick() : 0,
        };
    }

    internal static void Send(Net net)
    {
        int tick = Find.TickManager.TicksGame;
        // When time stops, everybody is shown exactly where they stopped.
        bool standing = tick == lastTick, stopped = standing && !stood;
        lastTick = tick; stood = standing;
        changed.Clear(); int here = 0;
        foreach (var map in Find.Maps)
            foreach (var pawn in map.mapPawns.AllPawnsSpawned)
            {
                here++; var pose = Read(pawn, map.uniqueID);
                int id = pawn.thingIDNumber;
                bool repeat = (pose.Flags & Moving) != 0 && (stopped || !standing && (tick + id) % RepeatTicks == 0);
                if (!repeat && sent.TryGetValue(id, out var last) && last.Equals(pose)) continue;
                sent[id] = pose;
                changed.Add((id, pose));
            }
        // Whoever comes back is told of again, also when nothing about them has changed.
        if (sent.Count > here) { var all = new HashSet<int>(); foreach (var map in Find.Maps) foreach (var pawn in map.mapPawns.AllPawnsSpawned) all.Add(pawn.thingIDNumber); foreach (int id in sent.Keys) if (!all.Contains(id)) sent.Remove(id); }
        if (changed.Count == 0) return;
        Records += changed.Count;
        net.Send(Msg.Pawns, w =>
        {
            w.Write((ushort)Session.Generation);
            w.Write((ushort)changed.Count);
            foreach (var (id, p) in changed)
            {
                w.Write(id); w.Write(p.Flags); w.Write(p.Turn);
                w.Write((ushort)p.Pos.x); w.Write((ushort)p.Pos.z);
                if ((p.Flags & Flying) != 0) { w.Write(p.Flight); w.Write(p.Lift); } if ((p.Flags & Moves) != 0) w.Write(p.Moves);
                if ((p.Flags & Moving) == 0) continue;
                w.Write((short)p.Next.x); w.Write((short)p.Next.z);
                w.Write((Half)p.Total); w.Write((Half)p.Left); w.Write((Half)p.Rate);
            }
        }, motion: true);
    }

    /// <summary>Somebody who is tied to a platform struggles, and some of the dead twitch before they get up.</summary>
    static readonly Dictionary<int, (ushort Moves, int Look)> held = new(); static float heldAt; static int heldLook;
    internal static void Again() { held.Clear(); lies.Clear(); }
    internal static void WriteHeld()
    {
        if (Time.realtimeSinceStartup - heldAt < 0.2f) return; heldAt = Time.realtimeSinceStartup; heldLook++;
        foreach (var map in Find.Maps)
        {
            foreach (var thing in map.listerThings.ThingsInGroup(ThingRequestGroup.Corpse)) if (thing is Corpse { InnerPawn: { } dead }) { Lie(dead, map); if (ModsConfig.AnomalyActive) Compare(dead, map); }
            foreach (var pawn in map.mapPawns.SpawnedDownedPawns) Lie(pawn, map);
            if (!ModsConfig.AnomalyActive) continue;
            foreach (var platform in map.listerBuildings.AllBuildingsColonistOfClass<RimWorld.Building_HoldingPlatform>()) if (platform.HeldPawn is { } one) Compare(one, map);
        }
        if (held.Count > 0) foreach (var (id, one) in held) if (one.Look != heldLook) held.Remove(id);
        if (lies.Count > 0) foreach (var (id, one) in lies) if (one.Look != heldLook) lies.Remove(id);
    }
    static void Compare(Pawn pawn, Map map)
    {
        ushort moves = MovesOf(pawn); bool known = held.TryGetValue(pawn.thingIDNumber, out var last); if (!known && moves == 0) return;
        held[pawn.thingIDNumber] = (moves, heldLook); if (known && last.Moves == moves) return;
        var w = Effects.Add(Effects.Once.Moves, map); w.Write(pawn.thingIDNumber); w.Write(moves);
    }

    /// <summary>How somebody lies on the ground is chance in every game, and in no save. Whoever writhes comes back to where they lay, and does so in every game by itself.</summary>
    static readonly Dictionary<int, (float Told, float Seen, int Look)> lies = new();
    static void Lie(Pawn pawn, Map map)
    {
        float angle = pawn.Drawer.renderer.wiggler.downedAngle; bool known = lies.TryGetValue(pawn.thingIDNumber, out var last), tell = !known || angle == last.Seen && Mathf.Abs(angle - last.Told) > 0.5f;
        lies[pawn.thingIDNumber] = (tell ? angle : last.Told, angle, heldLook); if (!tell) return;
        var w = Effects.Add(Effects.Once.Lies, map); w.Write(pawn.thingIDNumber); w.Write((Half)angle);
    }

    // ---- replica

    static readonly Dictionary<int, float> angles = new();
    internal static void ReadLie(BinaryReader r) { int id = r.ReadInt32(); float angle = (float)r.ReadHalf(); angles[id] = angle; if (Known.Thing(id) is Pawn pawn) pawn.Drawer.renderer.wiggler.downedAngle = angle; }
    /// <summary>The body may come later than the word of how it lies.</summary>
    [HarmonyPatch(typeof(PawnDownedWiggler), MethodType.Constructor, typeof(Pawn))]
    static class LiesDown { static void Postfix(PawnDownedWiggler __instance, Pawn __0) { if (angles.Count > 0 && angles.TryGetValue(__0.thingIDNumber, out float angle)) __instance.downedAngle = angle; } }

    internal static void ReadHeld(BinaryReader r) { int id = r.ReadInt32(); ushort moves = r.ReadUInt16(); if (Known.Thing(id) is Pawn { Spawned: false, Destroyed: false } or Pawn { Dead: true }) Move((Pawn)Known.Thing(id)!, moves); }
    static void Move(Pawn pawn, ushort moves) { var renderer = pawn.Drawer.renderer; if ((renderer.renderTree.currentAnimation?.shortHash ?? 0) != moves) renderer.SetAnimation(moves == 0 ? null : DefDatabase<AnimationDef>.GetByShortHash(moves)); }

    internal static void Apply(BinaryReader r)
    {
        for (int count = r.ReadUInt16(); count > 0; count--)
        {
            int id = r.ReadInt32(); var pose = new Pose { Flags = r.ReadByte(), Turn = r.ReadByte(), Pos = new IntVec3(r.ReadUInt16(), 0, r.ReadUInt16()), Total = 1 }; pose.Next = pose.Pos;
            if ((pose.Flags & Flying) != 0) { pose.Flight = r.ReadByte(); pose.Lift = r.ReadByte(); } if ((pose.Flags & Moves) != 0) pose.Moves = r.ReadUInt16();
            if ((pose.Flags & Moving) != 0) { pose.Next = new IntVec3(r.ReadInt16(), 0, r.ReadInt16()); pose.Total = (float)r.ReadHalf(); pose.Left = (float)r.ReadHalf(); pose.Rate = (float)r.ReadHalf(); }
            // Not here yet, or just left: its own message comes on the other channel.
            if (Known.Thing(id) is Pawn { Spawned: true } pawn) Take(pawn, pose); else early[id] = (Time.realtimeSinceStartup, pose);
        }
    }

    /// <summary>What somebody did who had not come yet. Whoever then stands still would never be spoken of again.</summary>
    static readonly Dictionary<int, (float At, Pose Pose)> early = new();
    internal static void Came(Pawn pawn) { if (early.Remove(pawn.thingIDNumber, out var one) && Time.realtimeSinceStartup - one.At < 2f) Take(pawn, one.Pose); if (early.Count > 200) early.Clear(); }

    static void Take(Pawn pawn, in Pose pose)
    {
        if (!pose.Pos.InBounds(pawn.Map)) return;
        Place(pawn, pose.Pos);
        pawn.Rotation = new Rot4(pose.Turn & 3);
        if (pawn.jobs != null) pawn.jobs.posture = (RimWorld.PawnPosture)(pose.Turn >> 2);
        if (pawn.flight is { } flight) { flight.flightState = (RimWorld.Pawn_FlightTracker.FlightState)pose.Flight; flight.lerpTick = pose.Lift; }
        Move(pawn, pose.Moves);
        if (pawn.pather is not { } pather) return;
        pather.moving = (pose.Flags & Moving) != 0;
        pather.nextCell = pose.Next;
        pather.destination = pose.Next;
        pather.nextCellCostTotal = pose.Total;
        pather.nextCellCostLeft = pose.Left;
        pather.cachedWillCollideNextCell = (pose.Flags & Blocked) != 0;
        rates[pawn.thingIDNumber] = pose.Rate;
        ShowProgress(pather);
    }

    internal static void Place(Pawn pawn, IntVec3 pos)
    {
        if (pawn.Position == pos) return;
        bool far = !pawn.Position.InHorDistOf(pos, 3f);
        pawn.Position = pos;
        if (far) pawn.Drawer.tweener.Notify_Teleported();
    }

    static void ShowProgress(Pawn_PathFollower pather) => pather.cachedMovePercentage =
        pather.moving && pather.nextCellCostTotal > 0 ? Mathf.Clamp01(1f - pather.nextCellCostLeft / pather.nextCellCostTotal) : 0f;

    /// <summary>Between two messages a walking pawn keeps going, but never past the end of its step.</summary>
    internal static void Advance(int ticks)
    {
        foreach (var map in Find.Maps)
            foreach (var pawn in map.mapPawns.AllPawnsSpawned)
            {
                Stances.GoOn(pawn, ticks);
                // Up or down. That it has arrived there is said by the host.
                if (pawn.flight is { flightState: RimWorld.Pawn_FlightTracker.FlightState.TakingOff or RimWorld.Pawn_FlightTracker.FlightState.Landing } flight) flight.lerpTick = Math.Min(Math.Max(flight.lerpTick, 49), flight.lerpTick + ticks);
                if (pawn.pather is not { moving: true } pather || pather.cachedWillCollideNextCell) continue;
                pather.nextCellCostLeft = Mathf.Max(0f, pather.nextCellCostLeft - rates.GetValueOrDefault(pawn.thingIDNumber) * ticks);
                ShowProgress(pather);
            }
    }
}
