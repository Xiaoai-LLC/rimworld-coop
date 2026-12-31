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

/// <summary>What some mods draw in ways of their own, so that nothing the game knows of is made. Each is found by its name and left alone when its mod is not there.</summary>
internal static partial class Effects
{
    internal static class Named
    {
        internal const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        internal static MethodInfo? Method(string type, string name) => AccessTools.TypeByName(type)?.GetMethods(Any | BindingFlags.DeclaredOnly).FirstOrDefault(m => m.Name == name);
    }

    internal static int PrefabsShown => Prefabs.Shown;
    internal static int ChainsShown;
    static void PutPlace(BinaryWriter w, Vector3 v) { w.Write(v.x); w.Write(v.y); w.Write(v.z); }
    static Vector3 GetPlace(BinaryReader r) => new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());

    /// <summary>Lightning that jumps from one to the next belongs to the bullet, which is drawn as nothing itself.</summary>
    [HarmonyPatch]
    static class Chains
    {
        static IEnumerable<MethodBase> Found() => new[] { "PLAMilira.PLA_Link_Elc_Perlin", "PLAMilira.Projectile_Escalator" }.Select(t => Named.Method(t, "GenerateLightningMesh")).Where(m => m != null && m.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(Vector3), typeof(Vector3) }))!;
        static bool Prepare() => Found().Any();
        static IEnumerable<MethodBase> TargetMethods() => Found();
        static void Postfix(Thing __instance, Vector3 __0, Vector3 __1)
        {
            if (!Recording || !__instance.Spawned || !Pointers.Sees(__instance.Map)) return;
            Whole(__instance, one => { var w = Add(Once.Chain, one.Map); w.Write(one.thingIDNumber); PutPlace(w, __0); PutPlace(w, __1); });
        }
        internal static void Read(BinaryReader r, bool here)
        {
            int id = r.ReadInt32(); Vector3 from = GetPlace(r), to = GetPlace(r); if (!here || Known.Thing(id) is not { Spawned: true } bullet) return;
            AccessTools.Method(bullet.GetType(), "GenerateLightningMesh", new[] { typeof(Vector3), typeof(Vector3) })?.Invoke(bullet, new object[] { from, to }); ChainsShown++;
        }
    }

    /// <summary>The picture of somebody who is about to appear out of nothing. It is a thing on the map that no save and no list of motes knows.</summary>
    [HarmonyPatch]
    static class Visits
    {
        static MethodInfo? show; static readonly List<Thing> here = new(); static bool own;
        static bool Prepare() => (show ??= Named.Method("AriandelLibrary.WarpFx", "SpawnFxThing")) is { } found && found.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(Map), typeof(IntVec3), typeof(ThingDef), typeof(Pawn), typeof(ThingDef), typeof(int) });
        static MethodBase TargetMethod() => show!;
        static void Prefix(Map __0, IntVec3 __1, ThingDef __2, Pawn __3, ThingDef __4, int __5)
        {
            if (!Recording || __0 == null || __2 == null || __2.isSaveable && __2.HasThingIDNumber || typeof(Mote).IsAssignableFrom(__2.thingClass) || !Pointers.Sees(__0)) return;
            // Whoever is on the way is in a list of the mod, which has its turn only now and then.
            if (__3 is { Spawned: false }) PartSync.Hurry(__0.components.Where(c => c.GetType().Assembly == show!.DeclaringType!.Assembly).ToArray<object>(), settling: false);
            Whole(__2, _ => { var w = Add(Once.Visit, __0); w.Write(false); w.Write(__1); w.Write(__2.shortHash); w.Write(__3?.thingIDNumber ?? -1); w.Write(__4?.shortHash ?? 0); w.Write(__5); });
        }
        internal static void Read(BinaryReader r, Map? map)
        {
            if (r.ReadBoolean()) { Prints.Read(r, map); return; }
            var cell = r.ReadCell(); var def = DefDatabase<ThingDef>.GetByShortHash(r.ReadUInt16()); int who = r.ReadInt32(); ushort what = r.ReadUInt16(); int long_ = r.ReadInt32();
            if (map == null || def == null || show == null || !cell.InBounds(map)) return;
            own = true; try { show.Invoke(null, new object?[] { map, cell, def, who < 0 ? null : Known.Thing(who) as Pawn, what == 0 ? null : DefDatabase<ThingDef>.GetByShortHash(what), long_ }); } finally { own = false; }
        }
        [HarmonyPatch(typeof(GenSpawn), nameof(GenSpawn.Spawn), typeof(Thing), typeof(IntVec3), typeof(Map), typeof(Rot4), typeof(WipeMode), typeof(bool), typeof(bool))]
        static class Mine { static void Postfix(Thing __result) { if (own) { if (__result is { Spawned: true }) here.Add(__result); } else if (__result is { Spawned: true } && Recording) Prints.Tell(__result); } }

        /// <summary>The same picture for a building that is printed out of nothing, which its mod puts on the map by itself.</summary>
        [HarmonyPatch]
        static class Prints
        {
            static MethodInfo? start; static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Thing, object[]> made = new();
            static bool Prepare() => (start ??= Named.Method("AriandelLibrary.AL_TeleportPawnVisual", "InitForBuildingWarp")) is { } found && found.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(ThingDef), typeof(Rot4), typeof(int), typeof(bool), typeof(int), typeof(float), typeof(ThingDef), typeof(int) });
            static MethodBase TargetMethod() => start!;
            static void Postfix(Thing __instance, ThingDef __0, Rot4 __1, int __2, bool __3, int __4, float __5)
            {
                if (own || !Recording || __0 == null) return; made.AddOrUpdate(__instance, new object[] { __0, __1, __2, __3, __4, __5 }); if (__instance.Spawned) Tell(__instance);
            }
            internal static void Tell(Thing thing)
            {
                if (start == null || !made.TryGetValue(thing, out var how) || !Pointers.Sees(thing.Map)) return;
                made.Remove(thing); Whole(thing, _ => { var w = Add(Once.Visit, thing.Map); w.Write(true); w.Write(thing.Position); w.Write(thing.def.shortHash); w.Write(((ThingDef)how[0]).shortHash); w.Write((byte)((Rot4)how[1]).AsInt); w.Write((int)how[2]); w.Write((bool)how[3]); w.Write((int)how[4]); w.Write((float)how[5]); });
            }
            internal static void Read(BinaryReader r, Map? map)
            {
                var cell = r.ReadCell(); var def = DefDatabase<ThingDef>.GetByShortHash(r.ReadUInt16()); var what = DefDatabase<ThingDef>.GetByShortHash(r.ReadUInt16()); var turned = new Rot4(r.ReadByte()); int ticks = r.ReadInt32(); bool back = r.ReadBoolean(); int gone = r.ReadInt32(); float from = r.ReadSingle();
                if (map == null || def == null || what == null || start == null || !cell.InBounds(map) || !start.DeclaringType!.IsAssignableFrom(def.thingClass)) return;
                // What it leaves behind at its end is a thing of the host's.
                own = true; try { var picture = ThingMaker.MakeThing(def); start.Invoke(picture, new object?[] { what, turned, ticks, back, gone, from, null, 60 }); GenSpawn.Spawn(picture, cell, map); } finally { own = false; }
            }
        }

        /// <summary>Nobody else ticks them here, and each ends by itself.</summary>
        internal static void Tick(int passed)
        {
            if (here.Count == 0) return; bool before = Taking; Taking = true;
            try
            {
                for (int n = here.Count - 1; n >= 0; n--)
                {
                    var one = here[n];
                    try { for (int i = 0; i < passed && one is { Destroyed: false, Spawned: true }; i++) one.DoTick(); }
                    catch (Exception e) { RimCoopMod.Complain($"the picture {one.def?.defName} fails: {e.Message}"); here.RemoveAt(n); try { if (one.Spawned) one.DeSpawn(); } catch (Exception) { } continue; }
                    if (one.Destroyed || !one.Spawned) here.RemoveAt(n);
                }
            }
            finally { Taking = before; }
        }
        internal static void End() => here.Clear();
    }

    /// <summary>
    /// Ariandel's library draws with prefabs of its own: slashes, spears of lightning, marks of an illness. Each has a def, a seed, a place that may move, and a clock for its shader.
    /// The host tells of those that its game makes while time goes on; what comes from drawing alone every game makes for itself.
    /// Some last for minutes, so each is remembered from its beginning, also while nobody else is there.
    /// </summary>
    [HarmonyPatch]
    internal static class Prefabs
    {
        const string Type = "AriandelLibrary.Effects.PrefabWorldBinding";
        /// <summary>Known: guests have it. Said: whoever listens now has heard of all of it.</summary>
        sealed class Told { internal int Id; internal Def Def = null!; internal Map Map = null!; internal uint Seed; internal Matrix4x4 At; internal Color Tint; internal float Clock, SaidAt; internal bool Known, Said, Ends; }
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, Told> told = new(); static bool any; static int lastId;
        static readonly Dictionary<int, IDisposable> here = new(); static readonly HashSet<int> ending = new(); static bool own;
        /// <summary>What is made now belongs to a clock of the mod's that only the host has, or is drawn by every game for itself.</summary>
        static bool beside, drawn;
        static MethodInfo? create, play, age, fade, finish, renew; static AccessTools.FieldRef<object, Matrix4x4> lastAt = null!, fixedAt = null!; static AccessTools.FieldRef<object, Color> lastTint = null!, fixedTint = null!;
        static AccessTools.FieldRef<object, float> lastAge = null!, lastClock = null!, offset = null!; static AccessTools.FieldRef<object, bool> disposed = null!;
        internal static int Shown => here.Count; internal static int Lasting => here.Count + told.Count(t => t.Value.Known);

        static bool Prepare()
        {
            if (create != null) return true; if (AccessTools.TypeByName(Type) is not { } type) return false;
            try
            {
                AccessTools.FieldRef<object, T> Field<T>(string name) => AccessTools.FieldRefAccess<object, T>(type.GetField(name, Named.Any) ?? throw new MissingFieldException(Type, name));
                lastAt = Field<Matrix4x4>("lastMatrix"); fixedAt = Field<Matrix4x4>("fixedMatrix"); lastTint = Field<Color>("lastTint"); fixedTint = Field<Color>("fixedTint"); lastAge = Field<float>("lastAge"); lastClock = Field<float>("lastShaderSeconds"); offset = Field<float>("shaderAgeOffset"); disposed = Field<bool>("disposed");
                age = Named.Method(Type, "Age"); fade = Named.Method(Type, "BeginFade"); finish = Named.Method(Type, "FinishEmissionCore"); renew = type.GetMethod("Refresh", System.Type.EmptyTypes);
                play = type.GetMethods(Named.Any).FirstOrDefault(m => m.Name == "TryPlayAt" && m.GetParameters() is { Length: 5 } p && p[4].ParameterType == typeof(uint));
                var made = Named.Method(Type, "Create"); var takes = made?.GetParameters().Select(p => p.ParameterType).ToArray();
                if (age == null || fade == null || finish == null || renew == null || play == null || takes == null || takes.Length < 6 || !typeof(Def).IsAssignableFrom(takes[0]) || takes[1] != typeof(Map) || takes[5] != typeof(uint) || !typeof(IDisposable).IsAssignableFrom(type)) throw new MissingMethodException(Type);
                create = made; return true;
            }
            catch (Exception e) { RimCoopMod.Complain($"the prefabs of Ariandel's library are not as they were, and guests will not see them: {e.Message}"); return false; }
        }
        static MethodBase TargetMethod() => create!;

        [HarmonyPriority(Priority.First)]
        static bool Prefix(ref object? __result) { if (!Session.IsReplica || own) return true; if (beside) { __result = null; return false; } Made("prefab", Taking); if (!Taking) return true; __result = null; return false; }
        static void Postfix(Def __0, Map __1, uint __5, object? __result)
        {
            if (__result == null || Session.IsReplica || drawn || !(beside || Screens.Ticking) || __0 == null || __1 == null) return;
            told.AddOrUpdate(__result, new Told { Def = __0, Map = __1, Seed = __5 }); any = true;
        }

        /// <summary>A psionic jump makes its picture in every frame that has none, and only the host's game takes it away again.</summary>
        [HarmonyPatch]
        static class Jumps
        {
            static MethodInfo? update; static bool Prepare() => (update ??= Named.Method("AriandelLibrary.PsionicJumpPresentation", "Update")) != null; static MethodBase TargetMethod() => update!;
            static void Prefix() => beside = true; static void Finalizer() => beside = false;
        }
        /// <summary>This one is made by whoever comes first, the tick or the drawing. Guests draw it themselves.</summary>
        [HarmonyPatch]
        static class Blights
        {
            static MethodInfo? ensure; static bool Prepare() => (ensure ??= Named.Method("AriandelLibrary.DeathBlightPresentation", "EnsureVisual")) != null; static MethodBase TargetMethod() => ensure!;
            static void Prefix() => drawn = true; static void Finalizer() => drawn = false;
        }

        /// <summary>From here on it only fades, or lets go of what it has thrown out.</summary>
        [HarmonyPatch]
        static class Fades
        {
            static bool Prepare() => Prefabs.Prepare(); static MethodBase TargetMethod() => fade!;
            static void Postfix(object __instance, float __0, bool __1, bool __2) => Ending(__instance, 0, w => { w.Write(__0); w.Write(__1); w.Write(__2); });
        }
        [HarmonyPatch]
        static class Finishes
        {
            static bool Prepare() => Prefabs.Prepare(); static MethodBase TargetMethod() => finish!;
            static void Postfix(object __instance, float __0, bool __3, float __4, bool __5) => Ending(__instance, 1, w => { w.Write(__0); w.Write(__3); w.Write(__4); w.Write(__5); });
        }
        static void Ending(object binding, byte how, Action<BinaryWriter> put)
        {
            if (!told.TryGetValue(binding, out var one) || disposed(binding)) return;
            // It may be over in the same frame in which it began. But whoever could not see how it began does not see the end either.
            if (Watched && (one.Known || !one.Ends && Pointers.Sees(one.Map))) Whole(binding, _ => { Tell(binding, one); var w = Add(Once.PrefabEnds, one.Map); w.Write7BitEncodedInt(one.Id); w.Write(how); put(w); });
            one.Ends = true;
        }

        const byte New = 1, Turned = 2, Moved = 4, Coloured = 8, Clocked = 16;
        static bool SameTurn(in Matrix4x4 a, in Matrix4x4 b) { for (int i = 0; i < 12; i++) if (i % 4 != 3 && a[i] != b[i]) return false; return true; }
        /// <summary>The first time all about it, and then what has changed. One that flies does so in every frame, and may consist of many.</summary>
        static void Tell(object binding, Told one)
        {
            var at = lastAt(binding); var tint = lastTint(binding); float clock = lastClock(binding) - lastAge(binding);
            int what = !one.Said ? New | Turned | Moved | Coloured | Clocked : (SameTurn(at, one.At) ? 0 : Turned) | (at.m03 == one.At.m03 && at.m13 == one.At.m13 && at.m23 == one.At.m23 ? 0 : Moved) | (tint.IndistinguishableFrom(one.Tint) ? 0 : Coloured) | (Math.Abs(clock - one.Clock) < 0.05f ? 0 : Clocked);
            if (what == 0) return; if (!one.Known) one.Id = ++lastId;
            var w = Add(Once.Prefab, one.Map); w.Write7BitEncodedInt(one.Id); w.Write((byte)what);
            if ((what & New) != 0) { w.Write(one.Def.defName); w.Write(one.Seed); }
            if ((what & Turned) != 0) for (int i = 0; i < 12; i++) if (i % 4 != 3) w.Write(at[i]);
            if ((what & Moved) != 0) PutPlace(w, new Vector3(at.m03, at.m13, at.m23));
            if ((what & Coloured) != 0) Parts.Put(w, tint);
            if ((what & Clocked) != 0) w.Write(lastClock(binding));
            one.Known = one.Said = true; one.SaidAt = Time.realtimeSinceStartup; if ((what & Turned) != 0) one.At = at; one.At.m03 = at.m03; one.At.m13 = at.m13; one.At.m23 = at.m23; if ((what & Coloured) != 0) one.Tint = tint; if ((what & Clocked) != 0) one.Clock = clock;
        }
        internal static void Again() { foreach (var (_, one) in told) one.Said = false; }
        internal static void Write()
        {
            if (!any) return; any = false; bool tight = room < body.Length; float now = Time.realtimeSinceStartup;
            foreach (var (binding, one) in told)
            {
                if (disposed(binding) || !Find.Maps.Contains(one.Map)) { told.Remove(binding); if (one.Known) Add(Once.PrefabGone, null).Write7BitEncodedInt(one.Id); continue; }
                any = true;
                // Only when there is far too much of everything it goes in steps.
                if (one.Ends && !one.Said || !Pointers.Sees(one.Map) || one.Said && tight && now - one.SaidAt < 0.1f) continue;
                // Where the host does not look, it stands in the middle of a cell.
                if (one.Map != Find.CurrentMap) Elsewhere.Look(one.Map, () => renew!.Invoke(binding, null));
                if (!Whole(binding, _ => Tell(binding, one))) told.Remove(binding);
            }
        }
        internal static void WriteAlive(BinaryWriter w) { var alive = told.Where(t => t.Value.Known).Select(t => t.Value.Id).ToList(); w.Write7BitEncodedInt(alive.Count); foreach (int id in alive) w.Write7BitEncodedInt(id); }

        // ---- guest

        internal static void Read(BinaryReader r, Map? map)
        {
            int id = r.Read7BitEncodedInt(); byte what = r.ReadByte(); bool all = (what & New) != 0; string name = all ? r.ReadString() : ""; uint seed = all ? r.ReadUInt32() : 0;
            var turn = Matrix4x4.identity; if ((what & Turned) != 0) for (int i = 0; i < 12; i++) if (i % 4 != 3) turn[i] = r.ReadSingle();
            var place = (what & Moved) != 0 ? GetPlace(r) : default; var tint = (what & Coloured) != 0 ? Parts.GetColor(r) : default; float clock = (what & Clocked) != 0 ? r.ReadSingle() : 0f;
            if (play == null || map == null) return;
            if (!here.TryGetValue(id, out var one) || disposed(one))
            {
                // Its end may come a little earlier here than there.
                if (!all || ending.Contains(id) || GenDefDatabase.GetDefSilentFail(play.GetParameters()[0].ParameterType, name) is not { } def) return;
                var at = turn; at.m03 = place.x; at.m13 = place.y; at.m23 = place.z;
                own = true; try { one = play.Invoke(null, new object[] { def, map, at, 100_000f, seed }) as IDisposable; } finally { own = false; }
                if (one == null) return; here[id] = one;
            }
            ref var now = ref fixedAt(one);
            if ((what & Turned) != 0) for (int i = 0; i < 12; i++) if (i % 4 != 3) now[i] = turn[i];
            if ((what & Moved) != 0) { now.m03 = place.x; now.m13 = place.y; now.m23 = place.z; }
            if ((what & Coloured) != 0) fixedTint(one) = tint; if ((what & Clocked) != 0) offset(one) = clock - (float)age!.Invoke(one, new object[] { 0f })!;
        }
        internal static void ReadEnd(BinaryReader r)
        {
            int id = r.Read7BitEncodedInt(); byte how = r.ReadByte(); float seconds = r.ReadSingle(); bool a = r.ReadBoolean(); float stop = 0f; if (how == 1) stop = r.ReadSingle(); bool b = r.ReadBoolean();
            ending.Add(id); if (!here.TryGetValue(id, out var one) || disposed(one)) return;
            if (how == 0) { fade!.Invoke(one, new object[] { seconds, a, b }); return; }
            // It must not stop later than now.
            float now = (float)age!.Invoke(one, new object[] { 0f })! + offset(one); finish!.Invoke(one, new object[] { seconds, fixedAt(one), fixedTint(one), a, Mathf.Min(stop, now), b });
        }
        internal static void ReadGone(BinaryReader r) { int id = r.Read7BitEncodedInt(); ending.Remove(id); if (here.Remove(id, out var one)) Stop(one); }
        internal static void ReadAlive(BinaryReader r)
        {
            var alive = new HashSet<int>(); for (int n = r.Read7BitEncodedInt(); n > 0; n--) alive.Add(r.Read7BitEncodedInt());
            ending.IntersectWith(alive); foreach (var (id, one) in here) if (!alive.Contains(id)) { here.Remove(id); Stop(one); }
        }
        static void Stop(IDisposable one) { try { one.Dispose(); } catch (Exception e) { RimCoopMod.Complain($"a prefab could not be ended: {e.Message}"); } }
        internal static void End() { foreach (var (_, one) in told) one.Known = one.Said = false; lastId = 0; ending.Clear(); foreach (var one in here.Values) Stop(one); here.Clear(); own = false; }
    }
}
