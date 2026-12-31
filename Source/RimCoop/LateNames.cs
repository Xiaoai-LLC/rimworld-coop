using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Verse;

namespace RimCoop;

/// <summary>
/// On a guest: something that has come names something else that is still on its way, such as a group of creatures its lord.
/// Its place stays empty, and nothing would fill it, because on the host nothing changes any more. So the guest remembers the
/// name, and once it stands for something it asks the host to send whatever names it again.
/// </summary>
internal static class LateNames
{
    enum Kind : byte { Thing, Part, Zone }
    /// <summary>Things and zones by their number, parts by their place in the list, their map and the item.</summary>
    readonly record struct Owner(Kind Kind, int Number, int Map = -1, string Id = "");

    static readonly Dictionary<Owner, HashSet<string>> waiting = new();
    /// <summary>When it was asked for last, and how often without an answer.</summary>
    static readonly Dictionary<Owner, (long At, int Tries)> askedAt = new();
    /// <summary>On the host: when it was sent again.</summary>
    static readonly Dictionary<Owner, long> answeredAt = new();
    static readonly Dictionary<string, int> kinds = new();
    static long nextAt; static int asked;
    const int Most = 3000, MostAtOnce = 200;

    internal static void Reset() { Forget(); askedAt.Clear(); kinds.Clear(); nextAt = 0; asked = 0; }
    /// <summary>These objects hold on to the world that they belong to, and it must not stay when another one is loaded.</summary>
    internal static void Forget() { waiting.Clear(); answeredAt.Clear(); Fragment.Unknown.Clear(); }
    internal static string Facts => asked == 0 && waiting.Count == 0 ? "" : $"\n  names that came late: asked again for {asked} objects, because of {string.Join(", ", kinds.OrderByDescending(k => k.Value).Take(8).Select(k => $"{k.Key} {k.Value}"))}; {waiting.Count} objects still wait for {string.Join(", ", waiting.Values.SelectMany(n => n).GroupBy(Sort).OrderByDescending(g => g.Count()).Take(8).Select(g => $"{g.Key} {g.Count()}"))}";
    static string Sort(string name) { int end = name.IndexOf('_'); return end > 0 ? name[..end] : name; }

    internal static void Came(IEnumerable<Thing> things)
    {
        if (waiting.Count > 0) foreach (var thing in things) Arrived(new Owner(Kind.Thing, NumberOf(thing)));
        foreach (var (root, name) in Fragment.Unknown)
        {
            // Every wound names the blow that made it, and the log of the fight comes every few seconds. So does the pawn, by itself.
            if (root is not Thing thing || thing is Pawn { Spawned: true } && (name.StartsWith("LogEntry_", StringComparison.Ordinal) || name.StartsWith("Battle_", StringComparison.Ordinal))) continue;
            Wait(new Owner(Kind.Thing, NumberOf(thing)), name);
        }
        Fragment.Unknown.Clear();
    }
    /// <summary>The host sends a body as a whole, and somebody dead is only a part of it.</summary>
    static int NumberOf(Thing thing) => (thing is Pawn { Dead: true, Corpse: { } body } ? body : thing).thingIDNumber;
    internal static void Came(IEnumerable<Zone> zones)
    {
        foreach (var zone in zones) Arrived(new Owner(Kind.Zone, zone.ID));
        foreach (var (root, name) in Fragment.Unknown) if (root is Zone zone) Wait(new Owner(Kind.Zone, zone.ID), name);
        Fragment.Unknown.Clear();
    }
    /// <param name="id">Which item of the part, for an object that has just been loaded.</param>
    internal static void Came(int part, int map, IEnumerable<IExposable> items, Func<IExposable, string> id)
    {
        foreach (var item in items) Arrived(new Owner(Kind.Part, part, map, id(item)));
        foreach (var (root, name) in Fragment.Unknown) Wait(new Owner(Kind.Part, part, map, id(root)), name);
        Fragment.Unknown.Clear();
    }
    static void Arrived(Owner owner) { if (waiting.Remove(owner) && askedAt.TryGetValue(owner, out var before)) askedAt[owner] = (before.At, 0); }

    static void Wait(Owner owner, string name)
    {
        if (waiting.TryGetValue(owner, out var names)) { names.Add(name); return; }
        if (waiting.Count >= Most) waiting.Remove(waiting.Keys.First());
        waiting[owner] = new() { name };
    }

    /// <summary>After what the host has sent has been taken in.</summary>
    internal static void Frame(Net net)
    {
        long now = Stopwatch.GetTimestamp(); if (waiting.Count == 0 || now < nextAt) return; nextAt = now + Stopwatch.Frequency / 5;
        List<Owner>? ready = null;
        foreach (var (owner, names) in waiting)
        {
            // It may be that the two always change together. Then it is enough to ask now and then.
            if (askedAt.TryGetValue(owner, out var before) && Stopwatch.GetElapsedTime(before.At, now).TotalSeconds < 3) continue;
            if (names.FirstOrDefault(n => Known.Resolve(n) != null) is not { } name) continue;
            kinds[Sort(name)] = kinds.GetValueOrDefault(Sort(name)) + 1; (ready ??= new()).Add(owner); if (ready.Count >= MostAtOnce) break;
        }
        if (ready == null) return;
        // It waits until the answer is here. The host may not have it any more, then none comes.
        foreach (var owner in ready) { int tries = askedAt.GetValueOrDefault(owner).Tries + 1; if (tries >= 3) { waiting.Remove(owner); tries = 0; } askedAt[owner] = (now, tries); }
        asked += ready.Count;
        net.Send(Msg.Again, w => { w.Write((ushort)ready.Count); foreach (var one in ready) { w.Write((byte)one.Kind); w.Write(one.Number); w.Write(one.Map); w.Write(one.Id); } });
    }

    /// <summary>On the host. All guests lack the same at the same time, and what is sent goes to all of them.</summary>
    internal static void Hear(BinaryReader r)
    {
        long now = Stopwatch.GetTimestamp(); if (answeredAt.Count > Most) answeredAt.Clear();
        for (int n = Math.Min((int)r.ReadUInt16(), MostAtOnce); n > 0; n--)
        {
            var kind = (Kind)r.ReadByte(); int number = r.ReadInt32(), map = r.ReadInt32(); string id = r.ReadString(); var owner = new Owner(kind, number, map, id);
            if (answeredAt.TryGetValue(owner, out long before) && Stopwatch.GetElapsedTime(before, now).TotalSeconds < 1) continue; answeredAt[owner] = now;
            switch (kind) { case Kind.Thing: ThingSync.Again(number); break; case Kind.Part: PartSync.Again(number, map, id); break; case Kind.Zone: ZoneSync.Again(number); break; }
        }
    }
}
