using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimCoop;

/// <summary>Where pawns are and where they walk. One record per step; the replica fills in the time between.</summary>
internal static class PawnMotion
{
    struct Pose : IEquatable<Pose>
    {
        internal int Map; internal IntVec3 Pos, Next; internal byte Flags, Turn; internal float Total, Left, Rate;
        // What is left of a step always changes, so it is sent but not compared.
        public readonly bool Equals(Pose o) => Map == o.Map && Pos == o.Pos && Next == o.Next && Flags == o.Flags && Turn == o.Turn && Total == o.Total && Rate == o.Rate;
    }

    const byte Moving = 1, Blocked = 2;
    const int RepeatTicks = 120;
    static readonly Dictionary<int, Pose> sent = new();
    static readonly List<(int id, Pose pose)> changed = new();
    static readonly Dictionary<int, float> rates = new();
    static int lastTick; static bool stood;
    internal static long Records;

    internal static void Reset() { sent.Clear(); rates.Clear(); Records = 0; lastTick = -1; stood = false; }

    // ---- host

    static Pose Read(Pawn pawn, int map)
    {
        var pather = pawn.pather;
        bool moving = pather is { moving: true };
        return new Pose
        {
            Map = map, Pos = pawn.Position, Next = moving ? pather!.nextCell : pawn.Position,
            Flags = (byte)((moving ? Moving : 0) | (moving && pather!.cachedWillCollideNextCell ? Blocked : 0)),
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
        changed.Clear();
        foreach (var map in Find.Maps)
            foreach (var pawn in map.mapPawns.AllPawnsSpawned)
            {
                var pose = Read(pawn, map.uniqueID);
                int id = pawn.thingIDNumber;
                bool repeat = (pose.Flags & Moving) != 0 && (stopped || !standing && (tick + id) % RepeatTicks == 0);
                if (!repeat && sent.TryGetValue(id, out var last) && last.Equals(pose)) continue;
                sent[id] = pose;
                changed.Add((id, pose));
            }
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
                if ((p.Flags & Moving) == 0) continue;
                w.Write((short)p.Next.x); w.Write((short)p.Next.z);
                w.Write((Half)p.Total); w.Write((Half)p.Left); w.Write((Half)p.Rate);
            }
        }, motion: true);
    }

    // ---- replica

    internal static void Apply(BinaryReader r)
    {
        for (int count = r.ReadUInt16(); count > 0; count--)
        {
            int id = r.ReadInt32(); byte flags = r.ReadByte(), turn = r.ReadByte();
            var pos = new IntVec3(r.ReadUInt16(), 0, r.ReadUInt16());
            var next = pos; float total = 1, left = 0, rate = 0;
            bool moving = (flags & Moving) != 0;
            if (moving) { next = new IntVec3(r.ReadInt16(), 0, r.ReadInt16()); total = (float)r.ReadHalf(); left = (float)r.ReadHalf(); rate = (float)r.ReadHalf(); }
            // Not here yet, or just left: its own message comes on the other channel.
            if (Known.Thing(id) is not Pawn { Spawned: true } pawn || !pos.InBounds(pawn.Map)) continue;
            Place(pawn, pos);
            pawn.Rotation = new Rot4(turn & 3);
            if (pawn.jobs != null) pawn.jobs.posture = (RimWorld.PawnPosture)(turn >> 2);
            if (pawn.pather is not { } pather) continue;
            pather.moving = moving;
            pather.nextCell = next;
            pather.destination = next;
            pather.nextCellCostTotal = total;
            pather.nextCellCostLeft = left;
            pather.cachedWillCollideNextCell = (flags & Blocked) != 0;
            rates[id] = rate;
            ShowProgress(pather);
        }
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
                if (pawn.pather is not { moving: true } pather || pather.cachedWillCollideNextCell) continue;
                pather.nextCellCostLeft = Mathf.Max(0f, pather.nextCellCostLeft - rates.GetValueOrDefault(pawn.thingIDNumber) * ticks);
                ShowProgress(pather);
            }
    }
}
