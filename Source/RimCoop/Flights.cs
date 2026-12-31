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
/// Whatever is in the air: bullets, missiles, pods, somebody who jumps. Where it is drawn hangs on numbers that change with every tick, in each mod on
/// others, and many are in no save. So the host sends all of its numbers and how fast each of them changes. As long as they go on like that nothing
/// more has to be said; when one does not, it is sent again.
/// </summary>
internal static class Flights
{
    abstract class Field
    {
        internal string Name = ""; internal abstract int Width { get; }
        /// <summary>It is one thing or another and never grows.</summary>
        internal bool Steady;
        /// <summary>Counts, and is right only when it is exactly right.</summary>
        internal abstract bool Whole { get; }
        internal abstract void Get(object of, Span<double> into); internal abstract void Set(object of, ReadOnlySpan<double> from);
    }
    delegate void Out<T>(T value, Span<double> into); delegate T In<T>(ReadOnlySpan<double> from);
    sealed class Field<TOwner, T>(AccessTools.FieldRef<TOwner, T> at, int width, bool whole, Out<T> put, In<T> get) : Field where TOwner : class
    {
        internal override int Width => width; internal override bool Whole => whole;
        internal override void Get(object of, Span<double> into) => put(at((TOwner)of), into);
        internal override void Set(object of, ReadOnlySpan<double> from) => at((TOwner)of) = get(from);
    }

    /// <summary>A missile of a mod keeps its way in a struct of its own. This is slower, and there are never many of them.</summary>
    sealed class Inner<T>(FieldInfo within, FieldInfo field, int width, bool whole, Out<T> put, In<T> get) : Field
    {
        internal override int Width => width; internal override bool Whole => whole;
        internal override void Get(object of, Span<double> into) => put((T)field.GetValue(within.GetValue(of))!, into);
        internal override void Set(object of, ReadOnlySpan<double> from) { var all = within.GetValue(of)!; field.SetValue(all, get(from)); within.SetValue(of, all); }
    }
    /// <summary>One of several names.</summary>
    sealed class Choice(FieldInfo field) : Field
    {
        internal override int Width => 1; internal override bool Whole => true;
        internal override void Get(object of, Span<double> into) => into[0] = Convert.ToInt64(field.GetValue(of));
        internal override void Set(object of, ReadOnlySpan<double> from) => field.SetValue(of, Enum.ToObject(field.FieldType, (long)from[0]));
    }

    static readonly Dictionary<Type, (int Width, bool Whole, Delegate Out, Delegate In)> kinds = new();
    static void Add<T>(int width, bool whole, Out<T> put, In<T> get) => kinds[typeof(T)] = (width, whole, put, get);
    static Flights()
    {
        Add<bool>(1, true, (v, s) => s[0] = v ? 1 : 0, s => s[0] > 0.5); Add<byte>(1, true, (v, s) => s[0] = v, s => (byte)Math.Clamp(s[0], 0, 255)); Add<int>(1, true, (v, s) => s[0] = v, s => (int)Math.Round(s[0]));
        Add<float>(1, false, (v, s) => s[0] = v, s => (float)s[0]); Add<double>(1, false, (v, s) => s[0] = v, s => s[0]);
        Add<Vector2>(2, false, (v, s) => { s[0] = v.x; s[1] = v.y; }, s => new Vector2((float)s[0], (float)s[1])); Add<Vector3>(3, false, (v, s) => { s[0] = v.x; s[1] = v.y; s[2] = v.z; }, s => new Vector3((float)s[0], (float)s[1], (float)s[2]));
        Add<Quaternion>(4, false, (v, s) => { s[0] = v.x; s[1] = v.y; s[2] = v.z; s[3] = v.w; }, Turned);
        Add<IntVec3>(2, true, (v, s) => { s[0] = v.x; s[1] = v.z; }, s => new IntVec3((int)s[0], 0, (int)s[1]));
    }

    /// <summary>Only a turn that is exactly one long can be drawn.</summary>
    static Quaternion Turned(ReadOnlySpan<double> s) { double size = Math.Sqrt(s[0] * s[0] + s[1] * s[1] + s[2] * s[2] + s[3] * s[3]); return size < 1e-6 ? new Quaternion(0f, 0f, 0f, 0f) : new Quaternion((float)(s[0] / size), (float)(s[1] / size), (float)(s[2] / size), (float)(s[3] / size)); }

    /// <summary>What a class works out while it is drawn. Each game does that for itself, and nobody else needs it.</summary>
    static readonly HashSet<string> drawn = new() { "positionLastComputedTick", "groundPos", "effectivePos", "effectiveHeight", "tickDelta", "beamAlpha", "tipAlpha", "wobble" };

    sealed class Shape { internal Field[] Fields = null!; internal int Width; internal Load[] Loads = null!; internal MethodInfo? Shade, Light; }
    /// <summary>The shells of a bombardment, or the bolts of a chain of lightning: a list of its own, in which each has a number that counts down to its end.</summary>
    sealed record Load(FieldInfo List, FieldInfo Left, FieldInfo? Mesh, bool Saved)
    {
        internal static Load? Of(FieldInfo field)
        {
            if (!field.FieldType.IsGenericType || field.FieldType.GetGenericTypeDefinition() != typeof(List<>) || field.FieldType.GetGenericArguments()[0] is not { IsClass: true } one || !one.IsNested) return null;
            const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic; var left = one.GetField("lifeTime", any) ?? one.GetField("ticksLeft", any);
            return left?.FieldType != typeof(int) ? null : new Load(field, left, one.GetFields(any).FirstOrDefault(f => f.FieldType == typeof(Mesh)), typeof(IExposable).IsAssignableFrom(one));
        }
        internal void GoOn(object of, int passed)
        {
            if (List.GetValue(of) is not System.Collections.IList { Count: > 0 } list) return;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                int left = (int)Left.GetValue(list[i])! - passed; Left.SetValue(list[i], left); if (left > 0) continue;
                if (Mesh?.GetValue(list[i]) is Mesh mesh && mesh != null) UnityEngine.Object.Destroy(mesh); list.RemoveAt(i);
            }
        }
        internal object? Last(object of) => List.GetValue(of) is System.Collections.IList { Count: > 0 } list ? list[^1] : null;
    }
    static readonly Dictionary<Type, Shape> shapes = new();
    static Shape Of(Type type)
    {
        if (shapes.TryGetValue(type, out var known)) return known;
        var line = new List<Type>(); for (var t = type; t != null && t != typeof(Thing) && t != typeof(ThingWithComps); t = t.BaseType) line.Add(t); line.Reverse();
        // Of a building only what its mod has added. The rest is the same as in any other.
        if (typeof(Building).IsAssignableFrom(type)) line.RemoveAll(t => t.Assembly == typeof(Thing).Assembly);
        var all = new List<Field>(); var loads = new List<Load>();
        foreach (var field in line.SelectMany(t => t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).OrderBy(f => f.MetadataToken)))
        {
            if (Load.Of(field) is { } load) loads.Add(load);
            if (drawn.Contains(field.Name) || field.IsInitOnly || all.Count == 64) continue;
            if (!kinds.TryGetValue(field.FieldType, out var kind))
            {
                if (field.DeclaringType!.Assembly == typeof(Thing).Assembly || field.FieldType.Assembly != field.DeclaringType.Assembly || !field.FieldType.IsValueType) continue;
                if (field.FieldType.IsEnum) { all.Add(new Choice(field) { Name = field.Name, Steady = true }); continue; }
                foreach (var part in field.FieldType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)) if (all.Count < 64 && kinds.TryGetValue(part.FieldType, out var inner))
                {
                    var made = (Field)Activator.CreateInstance(typeof(Inner<>).MakeGenericType(part.FieldType), field, part, inner.Width, inner.Whole, inner.Out, inner.In)!;
                    made.Name = field.Name + "." + part.Name; made.Steady = IsSteady(part); all.Add(made);
                }
                continue;
            }
            var one = (Field)typeof(Flights).GetMethod(nameof(Bind), BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(field.DeclaringType!, field.FieldType).Invoke(null, new object[] { field, kind.Width, kind.Whole, kind.Out, kind.In })!;
            one.Name = field.Name; one.Steady = IsSteady(field); all.Add(one);
        }
        // What a class of a mod does after it has changed one of these: the shader of a picture that builds up, the light of a flare.
        MethodInfo? After(string name) => AccessTools.Method(type, name, Type.EmptyTypes) is { } method && method.DeclaringType!.Assembly != typeof(Thing).Assembly && method.ReturnType == typeof(void) ? method : null;
        return shapes[type] = new Shape { Fields = all.ToArray(), Width = all.Sum(f => f.Width), Loads = loads.ToArray(), Shade = After("PushShaderState"), Light = typeof(IThingGlower).IsAssignableFrom(type) ? After("RefreshGlower") : null };
    }
    static bool IsSteady(FieldInfo field) => field.FieldType == typeof(bool) || field.FieldType == typeof(IntVec3);
    static Field Bind<TOwner, T>(FieldInfo field, int width, bool whole, Delegate put, Delegate get) where TOwner : class => new Field<TOwner, T>(AccessTools.FieldRefAccess<TOwner, T>(field), width, whole, (Out<T>)put, (In<T>)get);

    /// <summary>The same things that <see cref="ThingSync"/> compares by every number.</summary>
    internal static bool Flies(Thing thing) => thing is not (Pawn or Mote or RimWorld.Fire or RimWorld.Gas) && thing.def.category is not (ThingCategory.Item or ThingCategory.Filth or ThingCategory.Plant) && (thing.def.category != ThingCategory.Building || Moves(thing.GetType())) && thing.def.tickerType == TickerType.Normal && ThingSync.Tracked(thing) && Of(thing.GetType()).Width > 0;

    /// <summary>A warship that flies over the map is a building to its mod, and so is a turret that keeps the way it points to itself. Those of the game are told of by <see cref="Stances"/>.</summary>
    static readonly Dictionary<Type, bool> moves = new();
    static bool Moves(Type type)
    {
        if (moves.TryGetValue(type, out bool known)) return known;
        return moves[type] = type.Assembly != typeof(Thing).Assembly && (typeof(RimWorld.Building_Turret).IsAssignableFrom(type) && !typeof(RimWorld.Building_TurretGun).IsAssignableFrom(type) || AccessTools.PropertyGetter(type, nameof(Thing.DrawPos))?.DeclaringType!.Assembly != typeof(Thing).Assembly);
    }

    /// <summary>One in the air: what each number was at some time, and how much it grows in a tick.</summary>
    sealed class Flight { internal Thing Thing = null!; internal Shape Shape = null!; internal double[] Base = null!, Speed = null!; internal int[] Since = null!; internal double[]? Before, Spare; internal int BeforeAt; internal bool Told, Failed, Lit; internal object?[]? Last; public override string ToString() => Thing.ToString(); }
    static readonly List<Flight> all = new();
    /// <summary>How fast the numbers of the last one of its kind went. The first message about a bullet is mostly the only one.</summary>
    static readonly Dictionary<ThingDef, double[]> usual = new();
    internal static long Records, Bytes; internal static int Count => all.Count;
    internal static IEnumerable<RimWorld.Building_Turret> Turrets() { foreach (var one in all) if (one.Thing is RimWorld.Building_Turret { Spawned: true } turret) yield return turret; }

    internal static void End() { all.Clear(); usual.Clear(); Records = Bytes = 0; }

    /// <summary>It has just appeared, on either side.</summary>
    internal static void Seen(Thing thing)
    {
        if (!Flies(thing) || all.Exists(f => ReferenceEquals(f.Thing, thing))) return;
        var shape = Of(thing.GetType()); all.Add(new Flight { Thing = thing, Shape = shape, Base = new double[shape.Width], Speed = new double[shape.Width], Since = new int[shape.Fields.Length], Lit = shape.Light != null && ((IThingGlower)thing).ShouldBeLitNow() });
    }
    /// <summary>All that are in the air, for a world that has just been sent or opened.</summary>
    internal static void Begin() { all.Clear(); foreach (var map in Find.Maps) foreach (var thing in map.listerThings.AllThings) if (Flies(thing)) Seen(thing); }

    // ---- host

    /// <summary>A place may be this far off, in cells. A share of a whole way may be so only by a part of that: nobody knows how long the way is.</summary>
    const double Near = 0.03, NearShare = 0.0004;

    internal static void Write()
    {
        all.RemoveAll(f => !f.Thing.Spawned); if (all.Count == 0) return;
        foreach (var one in all) if (!Effects.Whole(one, write)) one.Failed = true;
        all.RemoveAll(f => f.Failed);
    }

    static readonly Action<Flight> write = Write;
    static void Write(Flight one)
    {
        int now = Find.TickManager.TicksGame; var fields = one.Shape.Fields; int width = one.Shape.Width;
        if (one.Told && one.BeforeAt == now) return;
        var current = one.Spare ?? new double[width]; for (int i = 0, at = 0; i < fields.Length; at += fields[i++].Width) fields[i].Get(one.Thing, current.AsSpan(at, fields[i].Width));
        ulong which = 0;
        for (int i = 0, at = 0; i < fields.Length; at += fields[i++].Width)
        {
            bool off = !one.Told; double limit = fields[i].Whole ? 0.5 : fields[i].Width == 1 && Math.Abs(current[at]) <= 1 && Math.Abs(one.Base[at]) <= 1 ? NearShare : Near;
            for (int j = at; j < at + fields[i].Width && !off; j++) off = !(Math.Abs(one.Base[j] + one.Speed[j] * (now - one.Since[i]) - current[j]) < limit) && !(double.IsNaN(current[j]) && double.IsNaN(one.Base[j]));
            if (off) which |= 1ul << i;
        }
        if (which != 0)
        {
            var guess = one.Told ? null : usual.GetValueOrDefault(one.Thing.def); int gone = one.Before == null ? 0 : now - one.BeforeAt;
            var w = Effects.Add(Effects.Once.Flight, one.Thing.Map); w.Write(one.Thing.thingIDNumber); long from = w.BaseStream.Position; w.Write((ushort)0); w.Write(now); w.Write(which);
            for (int i = 0, at = 0; i < fields.Length; at += fields[i++].Width)
            {
                if ((which >> i & 1) == 0) continue; bool whole = fields[i].Whole; one.Since[i] = now;
                for (int j = at; j < at + fields[i].Width; j++)
                {
                    double speed = gone > 0 ? (current[j] - one.Before![j]) / gone : guess != null && whole && guess.Length == width ? guess[j] : 0;
                    // Something was set, and does not go on like that. What counts goes by one, or by a few.
                    if (!double.IsFinite(speed) || whole && (fields[i].Steady || Math.Abs(speed) > 4 || speed != Math.Floor(speed)) || !whole && Math.Abs(speed) > 5) speed = 0;
                    one.Base[j] = current[j]; one.Speed[j] = whole ? speed : (double)(float)(Half)speed;
                    if (whole) { w.Write7BitEncodedInt64((long)current[j]); w.Write((sbyte)speed); } else { w.Write((float)current[j]); w.Write((Half)speed); }
                }
            }
            long to = w.BaseStream.Position; w.BaseStream.Position = from; w.Write((ushort)(to - from - 2)); w.BaseStream.Position = to;
            one.Told = true; Records++; Bytes += to - from + 5;
        }
        else usual[one.Thing.def] = one.Speed;
        one.Spare = one.Before; one.Before = current; one.BeforeAt = now;
        // Such a list goes over with everything else about it, and at once when there is a new one in it.
        if (one.Shape.Loads.Length == 0) return; bool more = false; var last = one.Last ??= new object?[one.Shape.Loads.Length];
        for (int i = 0; i < last.Length; i++) if (one.Shape.Loads[i] is { Saved: true } load && load.Last(one.Thing) is var newest && !ReferenceEquals(newest, last[i])) { more |= newest != null; last[i] = newest; }
        if (more) ThingSync.Hurry(new object[] { one.Thing }, settling: false);
    }

    // ---- guest

    internal static void Read(BinaryReader r)
    {
        int id = r.ReadInt32(); long end = r.ReadUInt16() + r.BaseStream.Position; int tick = r.ReadInt32(); ulong which = r.ReadUInt64(); var thing = Known.Thing(id);
        var one = thing == null ? null : all.Find(f => ReferenceEquals(f.Thing, thing)); if (one == null && thing is { Spawned: true } && Flies(thing)) { Seen(thing); one = all[^1]; }
        if (one == null) { r.BaseStream.Position = end; return; }
        var fields = one.Shape.Fields; one.Told = true;
        for (int i = 0, at = 0; i < fields.Length; at += fields[i++].Width)
        {
            if ((which >> i & 1) == 0) continue; one.Since[i] = tick;
            for (int j = at; j < at + fields[i].Width; j++) if (fields[i].Whole) { one.Base[j] = r.Read7BitEncodedInt64(); one.Speed[j] = r.ReadSByte(); } else { one.Base[j] = r.ReadSingle(); one.Speed[j] = (double)(float)r.ReadHalf(); }
        }
        Show(one, which);
    }
    static void Show(Flight one, ulong which)
    {
        int now = Find.TickManager.TicksGame; Span<double> value = stackalloc double[4]; var fields = one.Shape.Fields;
        for (int i = 0, at = 0; i < fields.Length; at += fields[i++].Width)
        {
            if ((which >> i & 1) == 0) continue; int width = fields[i].Width, passed = now - one.Since[i];
            for (int j = 0; j < width; j++)
            {
                double from = one.Base[at + j], speed = one.Speed[at + j]; value[j] = from + speed * passed;
                // The end is up to the host, and what counts down to it must not go past it.
                if (fields[i].Whole && speed < 0 && from > 0) value[j] = Math.Max(1, value[j]);
            }
            fields[i].Set(one.Thing, value[..width]);
        }
        one.Shape.Shade?.Invoke(one.Thing, null);
        if (one.Shape.Light is { } light && ((IThingGlower)one.Thing).ShouldBeLitNow() is var lit && lit != one.Lit) { one.Lit = lit; if (lit) light.Invoke(one.Thing, null); }
    }

    internal static void Tick(int passed)
    {
        if (all.Count == 0) return;
        all.RemoveAll(f => !f.Thing.Spawned);
        foreach (var one in all)
        {
            foreach (var load in one.Shape.Loads) try { load.GoOn(one.Thing, passed); } catch (Exception e) { RimCoopMod.Complain($"what {one.Thing} has let go cannot go on: {e.Message}"); }
            if (!one.Told) continue; ulong moving = 0; var fields = one.Shape.Fields;
            for (int i = 0, at = 0; i < fields.Length; at += fields[i++].Width) for (int j = at; j < at + fields[i].Width; j++) if (one.Speed[j] != 0) moving |= 1ul << i;
            try { Show(one, moving); } catch (Exception e) { one.Told = false; RimCoopMod.Complain($"{one.Thing} cannot fly on: {e.Message}"); }
        }
    }

    /// <summary>With its beam, which begins in a part of it.</summary>
    [HarmonyPatch(typeof(RimWorld.OrbitalStrike), nameof(RimWorld.OrbitalStrike.StartStrike))]
    static class Strikes { static void Postfix(RimWorld.OrbitalStrike __instance) { if (Effects.Watched) ThingSync.Hurry(new object[] { __instance }, settling: false); } }

    /// <summary>Far from the host's camera a bullet goes on only every fifteenth tick. A guest may be looking at it.</summary>
    [HarmonyPatch(typeof(Projectile), nameof(Projectile.UpdateRateTicks), MethodType.Getter)]
    static class Smoothly { static void Postfix(Projectile __instance, ref int __result) { if (__result > 1 && Effects.Watched && __instance.Spawned && Pointers.Sees(__instance.Map)) __result = 1; } }
}
