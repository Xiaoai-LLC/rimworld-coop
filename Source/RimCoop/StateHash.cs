using System.Collections.Generic;
using System.IO;
using Verse;

namespace RimCoop;

/// <summary>What two games compare to know whether they show the same world.</summary>
internal struct StateHash
{
    internal int Tick, Maps, Things, Pawns;
    internal ulong ThingHash, PawnHash;

    internal static StateHash Take()
    {
        var hash = new StateHash { Tick = Find.TickManager.TicksGame, Maps = Find.Maps.Count, ThingHash = Seed, PawnHash = Seed };
        var things = new List<Thing>();
        foreach (var map in Find.Maps)
        {
            things.Clear();
            things.AddRange(map.listerThings.AllThings);
            things.Sort(static (a, b) => a.thingIDNumber.CompareTo(b.thingIDNumber));
            foreach (var thing in things)
            {
                // Visual-only things are made locally by each game and never saved.
                if (!thing.def.isSaveable) continue;
                hash.Things++;
                Mix(ref hash.ThingHash, thing.thingIDNumber); Mix(ref hash.ThingHash, thing.def.shortHash);
                Mix(ref hash.ThingHash, thing.stackCount); Mix(ref hash.ThingHash, thing.HitPoints);
                if (thing is Pawn pawn)
                {
                    hash.Pawns++;
                    Mix(ref hash.PawnHash, pawn.thingIDNumber); Mix(ref hash.PawnHash, map.cellIndices.CellToIndex(pawn.Position));
                }
                else Mix(ref hash.ThingHash, map.cellIndices.CellToIndex(thing.Position));
            }
        }
        return hash;
    }

    /// <summary>Development: one line per thing, to compare two games with an ordinary diff.</summary>
    internal static void Dump(string path)
    {
        var lines = new List<string>();
        foreach (var map in Find.Maps)
            foreach (var thing in map.listerThings.AllThings)
                if (thing.def.isSaveable) lines.Add($"{thing.def.defName}\t{thing.Position.x},{thing.Position.z}\t{thing.thingIDNumber}\tx{thing.stackCount}\thp{thing.HitPoints}");
        lines.Sort(string.CompareOrdinal);
        File.WriteAllLines(path, lines);
    }

    const ulong Seed = 14695981039346656037UL;
    static void Mix(ref ulong hash, int value) { unchecked { hash = (hash ^ (uint)value) * 1099511628211UL; } }

    internal void Write(BinaryWriter w)
    { w.Write(Tick); w.Write(Maps); w.Write(Things); w.Write(Pawns); w.Write(ThingHash); w.Write(PawnHash); }

    internal static StateHash Read(BinaryReader r) => new()
    { Tick = r.ReadInt32(), Maps = r.ReadInt32(), Things = r.ReadInt32(), Pawns = r.ReadInt32(), ThingHash = r.ReadUInt64(), PawnHash = r.ReadUInt64() };

    internal readonly bool SameWorld(StateHash other) => Maps == other.Maps && Things == other.Things && Pawns == other.Pawns &&
        ThingHash == other.ThingHash && PawnHash == other.PawnHash;

    internal readonly bool SameThings(StateHash other) => Maps == other.Maps && Things == other.Things && Pawns == other.Pawns && ThingHash == other.ThingHash;

    public override readonly string ToString() => $"tick {Tick}, maps {Maps}, things {Things}, pawns {Pawns}, {ThingHash:x16}/{PawnHash:x16}";
}
