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
/// The fields of a class, one by one, for what the game does not save: every kind of mote has its own, those of mods as well.
/// Both games have the same classes, so a field is known by its place.
/// </summary>
internal sealed class Parts
{
    internal abstract class Part
    {
        internal FieldInfo Field = null!;
        internal string Name => Field.Name;
        internal abstract void Write(BinaryWriter w, object of);
        internal abstract void Read(BinaryReader r, object of, Map? map);
        /// <summary>Over it, without using it.</summary>
        internal abstract void Pass(BinaryReader r, Map? map);
    }

    sealed class Part<TOwner, T>(AccessTools.FieldRef<TOwner, T> at, Action<BinaryWriter, T> put, Func<BinaryReader, Map?, T> get) : Part where TOwner : class
    {
        internal override void Write(BinaryWriter w, object of) => put(w, at((TOwner)of));
        internal override void Read(BinaryReader r, object of, Map? map) => at((TOwner)of) = get(r, map);
        internal override void Pass(BinaryReader r, Map? map) => get(r, map);
    }

    internal readonly Part[] All;
    /// <summary>Those that cannot be sent, such as the part of a mod that has made it. When something is in one of them, the object would not be the same without it.</summary>
    internal readonly FieldInfo[] Strange;
    /// <summary>What each field looks like in a new one, so that only the others are sent.</summary>
    int[]? blank;

    static readonly Dictionary<(Type, Type), Parts> known = new();
    /// <param name="upTo">The class whose own fields are the last to count.</param>
    internal static Parts Of(Type type, Type upTo)
    {
        if (!known.TryGetValue((type, upTo), out var parts)) known[(type, upTo)] = parts = new Parts(type, upTo);
        return parts;
    }

    /// <summary>These count time, or are thrown like dice for each one, and mean the same with other numbers.</summary>
    static readonly HashSet<string> own = new() { "lastMaintainTick", "spawnTick", "spawnRealTime", "currentAnimationTick", "pausedTicks", "skidSpeedMultiplierPerTick", "attacheeLastPosition" };
    /// <summary>What nobody sees: noises that come on their own way, and what is made anew when it is missing.</summary>
    static readonly HashSet<Type> unseen = new() { typeof(Verse.Sound.Sustainer), typeof(Effecter), typeof(Map), typeof(GUIContent) };

    Parts(Type type, Type upTo)
    {
        var line = new List<Type>(); for (var t = type; t != null && upTo.IsAssignableFrom(t); t = t.BaseType) line.Add(t);
        line.Reverse(); var all = new List<Part>(); var strange = new List<FieldInfo>();
        foreach (var field in line.SelectMany(t => t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)).OrderBy(f => line.IndexOf(f.DeclaringType!)).ThenBy(f => f.MetadataToken))
        {
            if (own.Contains(field.Name) || unseen.Contains(field.FieldType)) continue;
            // The shape of a bolt is thrown like dice. Any other is worked out when it is drawn, and so are lists of its corners.
            if (field.FieldType == typeof(Mesh) && upTo != typeof(WeatherEvent)) continue;
            if (Make(field) is { } part && all.Count < 64) { part.Field = field; all.Add(part); } else if (!IsMade(field.FieldType)) strange.Add(field);
        }
        All = all.ToArray(); Strange = strange.ToArray();
    }

    static bool IsMade(Type type) => type.IsValueType || typeof(System.Collections.IEnumerable).IsAssignableFrom(type) || typeof(UnityEngine.Object).IsAssignableFrom(type) || typeof(Graphic).IsAssignableFrom(type);

    static Part? Make(FieldInfo field)
    {
        var type = field.FieldType;
        if (type.IsEnum) return Build(field, nameof(PutEnum), nameof(GetEnum), type);
        if (Nullable.GetUnderlyingType(type) is { } inner) return Pair(inner) == null ? null : Build(field, nameof(PutMaybe), nameof(GetMaybe), inner, type);
        if (typeof(Def).IsAssignableFrom(type)) return Build(field, nameof(PutDef), nameof(GetDef), type);
        if (typeof(Thing).IsAssignableFrom(type)) return Build(field, nameof(PutThing), nameof(GetThing), type);
        if (Pair(type) is not { } pair) return null;
        return Finish(field, pair.Put, pair.Get);
    }

    static Part Build(FieldInfo field, string put, string get, Type of, Type? whole = null)
    {
        const BindingFlags here = BindingFlags.Static | BindingFlags.NonPublic; whole ??= of;
        return Finish(field, Delegate.CreateDelegate(typeof(Action<,>).MakeGenericType(typeof(BinaryWriter), whole), typeof(Parts).GetMethod(put, here)!.MakeGenericMethod(of)),
            Delegate.CreateDelegate(typeof(Func<,,>).MakeGenericType(typeof(BinaryReader), typeof(Map), whole), typeof(Parts).GetMethod(get, here)!.MakeGenericMethod(of)));
    }

    static Part Finish(FieldInfo field, Delegate put, Delegate get) =>
        (Part)typeof(Parts).GetMethod(nameof(Bind), BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(field.DeclaringType!, field.FieldType).Invoke(null, new object[] { field, put, get })!;
    static Part Bind<TOwner, T>(FieldInfo field, Delegate put, Delegate get) where TOwner : class =>
        new Part<TOwner, T>(AccessTools.FieldRefAccess<TOwner, T>(field), (Action<BinaryWriter, T>)put, (Func<BinaryReader, Map?, T>)get);

    // ---- values

    static readonly Dictionary<Type, (Delegate Put, Delegate Get)> pairs = new();
    static (Delegate Put, Delegate Get)? Pair(Type type) => pairs.TryGetValue(type, out var pair) ? pair : null;
    static void Add<T>(Action<BinaryWriter, T> put, Func<BinaryReader, Map?, T> get) => pairs[typeof(T)] = (put, get);

    static Parts()
    {
        Add<bool>((w, v) => w.Write(v), (r, _) => r.ReadBoolean()); Add<byte>((w, v) => w.Write(v), (r, _) => r.ReadByte()); Add<int>((w, v) => w.Write7BitEncodedInt(v), (r, _) => r.Read7BitEncodedInt());
        Add<float>((w, v) => w.Write(v), (r, _) => r.ReadSingle()); Add<double>((w, v) => w.Write(v), (r, _) => r.ReadDouble()); Add<long>((w, v) => w.Write(v), (r, _) => r.ReadInt64()); Add<uint>((w, v) => w.Write(v), (r, _) => r.ReadUInt32());
        Add<string>((w, v) => { w.Write(v != null); if (v != null) w.Write(v.Length > MostText ? v[..MostText] : v); }, (r, _) => r.ReadBoolean() ? r.ReadString() : null!);
        Add<Vector2>((w, v) => { w.Write(v.x); w.Write(v.y); }, (r, _) => new Vector2(r.ReadSingle(), r.ReadSingle()));
        Add<Vector3>((w, v) => { w.Write(v.x); w.Write(v.y); w.Write(v.z); }, (r, _) => new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()));
        Add<Quaternion>((w, v) => { w.Write(v.x); w.Write(v.y); w.Write(v.z); w.Write(v.w); }, (r, _) => new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()));
        Add<Color>(Put, (r, _) => GetColor(r)); Add<IntVec3>((w, v) => w.Write(v), (r, _) => r.ReadCell()); Add<Rot4>((w, v) => w.Write((byte)v.AsInt), (r, _) => new Rot4(r.ReadByte()));
        Add<TargetInfo>(PutTarget, Effects.ReadTarget); Add<LocalTargetInfo>((w, v) => PutTarget(w, v.HasThing ? new TargetInfo(v.Thing) : v.Cell.IsValid ? new TargetInfo(v.Cell, null, allowNullMap: true) : TargetInfo.Invalid), (r, map) => { var to = Effects.ReadTarget(r, map); return to.HasThing ? to.Thing : to.IsValid ? to.Cell : LocalTargetInfo.Invalid; });
        Add<MoteAttachLink>(PutLink, GetLink);
        Add<Texture2D>((w, v) => PutText(w, Pictures.NameOf(v)), (r, _) => Pictures.Find(GetText(r))!);
        Add<Material>(PutMaterial, (r, _) => GetMaterial(r)!);
        Add<Mesh>((w, v) => w.Write(v != null), (r, _) => r.ReadBoolean() ? RimWorld.LightningBoltMeshPool.RandomBoltMesh : null!);
        // Only the colour is ever set by the game: that of a symbol over somebody's head. Without one it is as good as none.
        Add<MaterialPropertyBlock>((w, v) => { bool has = v != null && v.HasColor(ShaderPropertyIDs.Color); w.Write(has); if (has) Put(w, v!.GetColor(ShaderPropertyIDs.Color)); },
            (r, _) => { if (!r.ReadBoolean()) return null!; var block = new MaterialPropertyBlock(); block.SetColor(ShaderPropertyIDs.Color, GetColor(r)); return block; });
    }

    const int MostText = 400;
    static void PutText(BinaryWriter w, string? text) => w.Write(text ?? "");
    static string GetText(BinaryReader r) => r.ReadString();

    /// <summary>Half as many digits are more than anybody sees.</summary>
    internal static void Put(BinaryWriter w, Vector3 v) { w.Write((Half)v.x); w.Write((Half)v.y); w.Write((Half)v.z); }
    internal static Vector3 GetVector(BinaryReader r) => new((float)r.ReadHalf(), (float)r.ReadHalf(), (float)r.ReadHalf());
    internal static void Put(BinaryWriter w, Color c) { w.Write((Half)c.r); w.Write((Half)c.g); w.Write((Half)c.b); w.Write((Half)c.a); }
    internal static Color GetColor(BinaryReader r) => new((float)r.ReadHalf(), (float)r.ReadHalf(), (float)r.ReadHalf(), (float)r.ReadHalf());

    /// <summary>Whoever walks is somewhere else all the time, and the link still leads to the same one.</summary>
    static bool comparing;
    static void PutTarget(BinaryWriter w, TargetInfo target) { if (comparing && target.Thing is { } thing) w.Write(thing.thingIDNumber); else Effects.Write(w, target); }

    /// <summary>What it hangs on, and where that is now. Many a bullet at the end of a beam is gone before anybody else hears of it.</summary>
    static void PutLink(BinaryWriter w, MoteAttachLink link)
    {
        w.Write(link.Linked); if (!link.Linked) return;
        var thing = link.Target.Thing; bool lives = !link.Target.ThingDestroyed; if (lives) link.UpdateDrawPos();
        bool named = lives && thing is { thingIDNumber: >= 0, SpawnedOrAnyParentSpawned: true }; w.Write(named ? thing!.thingIDNumber : -1); Put(w, link.offsetInt); w.Write(link.rotateWithTarget);
        if (comparing && named) return;
        w.Write(link.LastDrawPos.x); w.Write(link.LastDrawPos.z);
    }
    static MoteAttachLink GetLink(BinaryReader r, Map? map)
    {
        if (!r.ReadBoolean()) return MoteAttachLink.Invalid;
        var thing = r.ReadInt32() is >= 0 and var id ? Known.Thing(id) : null; var offset = GetVector(r); bool turns = r.ReadBoolean(); var at = new Vector3(r.ReadSingle(), 0f, r.ReadSingle());
        if (thing is { Destroyed: false, SpawnedOrAnyParentSpawned: true }) return new MoteAttachLink(thing, offset, turns);
        if (map == null) return MoteAttachLink.Invalid;
        var cell = at.ToIntVec3().ClampInsideMap(map); return new MoteAttachLink(new TargetInfo(cell, map), at - cell.ToVector3Shifted());
    }

    static void PutEnum<T>(BinaryWriter w, T v) where T : struct => w.Write(Convert.ToInt64(v));
    static T GetEnum<T>(BinaryReader r, Map? _) where T : struct => (T)Enum.ToObject(typeof(T), r.ReadInt64());
    static void PutMaybe<T>(BinaryWriter w, T? v) where T : struct { w.Write(v != null); if (v != null) ((Action<BinaryWriter, T>)pairs[typeof(T)].Put)(w, v.Value); }
    static T? GetMaybe<T>(BinaryReader r, Map? map) where T : struct => r.ReadBoolean() ? ((Func<BinaryReader, Map?, T>)pairs[typeof(T)].Get)(r, map) : null;
    static void PutDef<T>(BinaryWriter w, T v) where T : Def { w.Write(v?.defName ?? ""); if (v != null) w.Write(v.GetType() == typeof(T) ? "" : v.GetType().FullName!); }
    static T GetDef<T>(BinaryReader r, Map? _) where T : Def
    {
        string name = r.ReadString(); if (name == "") return null!; string kind = r.ReadString(); var type = kind == "" ? typeof(T) : AccessTools.TypeByName(kind);
        return type != null && typeof(T).IsAssignableFrom(type) ? (T)GenDefDatabase.GetDefSilentFail(type, name) : null!;
    }
    static void PutThing<T>(BinaryWriter w, T v) where T : Thing => w.Write(v == null || LocalIds.IsLocal(v.thingIDNumber) ? -1 : v.thingIDNumber);
    static T GetThing<T>(BinaryReader r, Map? _) where T : Thing { int id = r.ReadInt32(); return (id < 0 ? null : Known.Thing(id) as T)!; }

    static void PutMaterial(BinaryWriter w, Material? v)
    {
        string? picture = null, shader = null; MaterialRequest from = default;
        if (v != null && MaterialPool.TryGetRequestForMat(v, out from) && from.maskTex == null) { shader = Pictures.NameOf(from.shader); picture = from.mainTex is Texture2D main ? Pictures.NameOf(main) : null; }
        bool whole = shader != null && picture != null; w.Write(whole); if (!whole) return;
        w.Write(picture!); w.Write(shader!); Put(w, from.color); w.Write(from.renderQueue);
    }
    static Material? GetMaterial(BinaryReader r)
    {
        if (!r.ReadBoolean()) return null;
        var picture = Pictures.Find(r.ReadString()); var shader = Pictures.ShaderOf(r.ReadString()); var color = GetColor(r); int queue = r.ReadInt32();
        return picture == null || shader == null ? null : MaterialPool.MatFrom(picture, shader, color, queue);
    }

    // ---- the whole object

    static readonly MemoryStream scratch = new(); static readonly BinaryWriter pen = new(scratch);

    /// <summary>A number for how each field is now.</summary>
    internal int[] Look(object of)
    {
        var now = new int[All.Length];
        comparing = true; try { for (int i = 0; i < All.Length; i++) { scratch.SetLength(0); All[i].Write(pen, of); now[i] = Mix(); } } finally { comparing = false; }
        return now;
    }
    static int Mix() { var hash = new HashCode(); hash.AddBytes(scratch.GetBuffer().AsSpan(0, (int)scratch.Length)); return hash.ToHashCode(); }

    /// <summary>Which fields are not as they are in a new one.</summary>
    internal ulong Special(object of, int[] now)
    {
        if (blank == null) try { blank = Look(Activator.CreateInstance(of.GetType(), nonPublic: true)!); } catch { blank = new int[All.Length]; }
        ulong which = 0; for (int i = 0; i < All.Length; i++) if (now[i] != blank[i]) which |= 1ul << i;
        return which;
    }

    /// <summary>With its length in front: whoever cannot use it can go on after it.</summary>
    internal void Write(BinaryWriter w, object of, ulong which)
    {
        scratch.SetLength(0); pen.Write(which); for (int i = 0; i < All.Length; i++) if ((which >> i & 1) != 0) All[i].Write(pen, of);
        if (scratch.Length > ushort.MaxValue) throw new InvalidDataException($"{of} is too large"); w.Write((ushort)scratch.Length); w.Write(scratch.GetBuffer(), 0, (int)scratch.Length);
    }
    /// <param name="but">These go on by themselves here.</param>
    internal void Read(byte[] data, object of, Map? map, ulong but = 0)
    {
        using var r = new BinaryReader(new MemoryStream(data, writable: false)); ulong which = r.ReadUInt64();
        for (int i = 0; i < All.Length; i++) if ((which >> i & 1) == 0) continue; else if ((but >> i & 1) != 0) All[i].Pass(r, map); else All[i].Read(r, of, map);
    }

    internal static void WriteWhole(BinaryWriter w, object of, Type upTo) { var parts = Of(of.GetType(), upTo); parts.Write(w, of, parts.All.Length == 64 ? ulong.MaxValue : (1ul << parts.All.Length) - 1); }
    internal static void ReadWhole(byte[] data, object of, Type upTo, Map? map) => Of(of.GetType(), upTo).Read(data, of, map);
}

/// <summary>A picture by its file name, which is the same in both games. The game itself does not keep it.</summary>
internal static class Pictures
{
    static readonly Dictionary<Texture2D, string> names = new(); static readonly HashSet<Texture2D> nameless = new();
    static readonly Dictionary<string, Shader> shaders = new();
    /// <summary>All paths that some def names, by their last part. Going through the defs of a hundred mods takes a tenth of a second, so it is done once, while a world is sent or opened.</summary>
    static Dictionary<string, List<string>>? paths;

    internal static void Prepare()
    {
        if (paths != null) return; paths = new(StringComparer.Ordinal); var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string path in Asked()) if (path.Length < 200 && seen.Add(path)) { string file = path[(path.LastIndexOf('/') + 1)..]; if (!paths.TryGetValue(file, out var all)) paths[file] = all = new(); all.Add(path); }
        foreach (var mod in LoadedModManager.RunningModsListForReading) foreach (var (path, one) in mod.GetContentHolder<Texture2D>().contentList) if (one != null) names[one] = path;
        Shaders();
    }

    internal static string? NameOf(Texture2D? picture)
    {
        if (picture == null) return null;
        Prepare(); if (names.TryGetValue(picture, out var name)) return name; if (nameless.Contains(picture)) return null;
        // The game's own pictures are found only by somebody who asks for them by name: a def, nearly always.
        string file = picture.name;
        foreach (var path in (paths!.GetValueOrDefault(file) ?? new()).Concat(spoken)) if (path.EndsWith(file, StringComparison.Ordinal) && ContentFinder<Texture2D>.Get(path, reportFailure: false) == picture) return names[picture] = path;
        nameless.Add(picture); return null;
    }
    internal static void Learn(string path) { if (!path.NullOrEmpty()) spoken.Add(path); }
    static readonly HashSet<string> spoken = new() { "Things/Mote/SpeechSymbols/Speech", "Things/Mote/Disoriented", "Things/Mote/ThoughtSymbol/GenericGood", "Things/Mote/ThoughtSymbol/GenericBad" };

    static IEnumerable<string> Asked()
    {
        var defs = new[] { typeof(RimWorld.InteractionDef), typeof(RimWorld.ThoughtDef), typeof(RimWorld.IdeoIconDef), typeof(RimWorld.FactionDef), typeof(RimWorld.MemeDef), typeof(RimWorld.AbilityDef), typeof(RimWorld.PreceptDef), typeof(ThingDef) }
            .SelectMany(t => t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Where(f => f.FieldType == typeof(string) && f.DeclaringType != typeof(Def) && f.DeclaringType != typeof(Editable)).SelectMany(f => GenDefDatabase.GetAllDefsInDatabaseForDef(t).Select(d => (f, d))));
        foreach (var (field, of) in defs) if (field.GetValue(of) is string { Length: > 0 } path) yield return path;
        foreach (var kind in DefDatabase<ThingDef>.AllDefsListForReading) if (kind.graphicData?.texPath is { Length: > 0 } path) yield return path;
    }

    internal static Texture2D? Find(string name) => name == "" ? null : ContentFinder<Texture2D>.Get(name, reportFailure: false);

    static Dictionary<string, Shader> Shaders()
    {
        if (shaders.Count > 0) return shaders;
        foreach (var field in typeof(ShaderDatabase).GetFields(BindingFlags.Static | BindingFlags.Public)) if (field.GetValue(null) is Shader shader) shaders.TryAdd(shader.name, shader);
        foreach (var def in DefDatabase<ShaderTypeDef>.AllDefsListForReading) if (def.Shader is { } shader) shaders.TryAdd(shader.name, shader);
        return shaders;
    }
    internal static string? NameOf(Shader? shader) => shader != null && Shaders().ContainsKey(shader.name) ? shader.name : null;
    internal static Shader? ShaderOf(string name) => Shaders().GetValueOrDefault(name);

    [HarmonyPatch(typeof(RimWorld.MoteMaker), nameof(RimWorld.MoteMaker.MakeThoughtBubble))]
    static class HearPath { static void Prefix(string __1) => Learn(__1); }
}
