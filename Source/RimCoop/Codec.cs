using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI.Group;

namespace RimCoop;

/// <summary>
/// Writes any value that an order needs, so that the other game can find or rebuild the same thing.
/// Objects both games have are named: by ID, by def name, or by the way that leads to them from such an
/// object. What only one game has (a new job, the state of a window) is copied.
/// </summary>
internal sealed class Codec
{
    enum Tag : byte { Null, Seen, Number, Text, Enum, Def, Thing, ById, Path, Xml, Type, Delegate, Array, List, Set, Map, Object, Struct, Game, Cell, Collection, BodyPart, Worker, Mark, Empty }

    const int MaxObjects = 4000;
    static readonly Module game = typeof(Thing).Module;
    /// <summary>The game and the mods that were written for it. Both sides have the same files, in the same order: that is looked at when somebody joins.</summary>
    static readonly List<Module> modules = new() { game };
    static readonly Dictionary<Module, int> places = new() { [game] = 0 };
    internal static void Include(Module module) { if (places.TryAdd(module, modules.Count)) modules.Add(module); }
    internal static bool Shared(Module module) => places.ContainsKey(module);
    internal static bool Shared(Type type) => type.Module == game || places.ContainsKey(type.Module);
    static Module ModuleAt(int place) => place < modules.Count ? modules[place] : throw new Problem("no module " + place);
    static readonly HashSet<string> allowed = new() { "System.Private.CoreLib", "System.Collections", "System.Linq", "System.Core", "mscorlib", typeof(UnityEngine.Vector3).Assembly.GetName().Name! };

    /// <summary>The two games disagree, or one of them asked for something that is not allowed.</summary>
    internal sealed class Problem(string what) : Exception(what);

    // ---- types and members

    internal static void WriteType(BinaryWriter w, Type type)
    {
        if (type.IsArray) { w.Write((byte)2); WriteType(w, type.GetElementType()!); }
        else if (type.IsConstructedGenericType)
        {
            w.Write((byte)1); WriteType(w, type.GetGenericTypeDefinition());
            var args = type.GetGenericArguments(); w.Write((byte)args.Length); foreach (var arg in args) WriteType(w, arg);
        }
        else if (type.Module == game) { w.Write((byte)0); w.Write(type.MetadataToken); }
        else if (places.TryGetValue(type.Module, out int place)) { w.Write((byte)4); w.Write((ushort)place); w.Write(type.MetadataToken); }
        else { w.Write((byte)3); w.Write(type.Assembly.GetName().Name!); w.Write(type.FullName!); }
    }

    internal static Type ReadType(BinaryReader r, int depth = 0)
    {
        // A type inside of a type and so on without end would bring the whole program down, and nothing could catch that.
        if (depth > 16) throw new Problem("a type is nested too deeply");
        switch (r.ReadByte())
        {
            case 0: return game.ResolveType(r.ReadInt32());
            case 1:
                var open = ReadType(r, depth + 1); var args = new Type[r.ReadByte()];
                for (int i = 0; i < args.Length; i++) args[i] = ReadType(r, depth + 1);
                return open.MakeGenericType(args);
            case 2: return ReadType(r, depth + 1).MakeArrayType();
            case 4: return ModuleAt(r.ReadUInt16()).ResolveType(r.ReadInt32());
            default:
                string assembly = r.ReadString(), name = r.ReadString();
                if (!allowed.Contains(assembly)) throw new Problem($"type {name} of {assembly} is not allowed");
                return Type.GetType($"{name}, {assembly}") ?? throw new Problem("no type " + name);
        }
    }

    static readonly Dictionary<Type, FieldInfo[]> fields = new();
    /// <summary>All instance fields, the inherited private ones included, in an order both games share.</summary>
    internal static FieldInfo[] Fields(Type type)
    {
        if (fields.TryGetValue(type, out var known)) return known;
        var all = new List<FieldInfo>();
        for (var t = type; t != null && t != typeof(object); t = t.BaseType)
            all.AddRange(t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).OrderBy(f => f.MetadataToken));
        return fields[type] = all.ToArray();
    }

    /// <summary>Pictures, sounds and system objects mean nothing to the other game.</summary>
    static bool Engine(Type type) => typeof(UnityEngine.Object).IsAssignableFrom(type) || typeof(UnityEngine.Event).IsAssignableFrom(type) || type.IsPointer ||
        type == typeof(IntPtr) || typeof(System.Threading.Tasks.Task).IsAssignableFrom(type) || typeof(System.Threading.Thread).IsAssignableFrom(type) || type.Namespace == "System.Reflection" && !typeof(Type).IsAssignableFrom(type);

    // ---- writing

    readonly Dictionary<object, int> written = new(ReferenceEqualityComparer.Instance);
    readonly BinaryWriter w = null!;
    /// <summary>What the message names, for whoever wants to refresh it afterwards.</summary>
    internal readonly List<object> Named = new();
    /// <summary>What had to be copied although it could have been expected on the other side.</summary>
    internal readonly List<string> Copied = new();
    int depth;

    internal Codec(BinaryWriter to) => w = to;
    internal BinaryWriter Out => w;

    /// <summary>Whether the other game has this object too, so that a value can be set on it.</summary>
    internal static bool CanName(object value) => value is Thing thing ? Known.Has(thing) : value is ILoadReferenceable item && Known.Has(item) || Shared(value.GetType()) && value is not (Window or Gizmo) && Paths.Find(value) != null;

    internal void Write(object? value)
    {
        if (value is Delegate or null || value is not ValueType) { WriteReference(value); return; }
        var type = value.GetType();
        if (type.IsEnum) { w.Write((byte)Tag.Enum); WriteType(w, type); w.Write(Convert.ToInt64(value)); return; }
        if (type.IsPrimitive || value is decimal) { w.Write((byte)Tag.Number); WriteNumber(value); return; }
        if (value is IntVec3 cell) { w.Write((byte)Tag.Cell); w.Write(cell.x); w.Write(cell.y); w.Write(cell.z); return; }
        w.Write((byte)Tag.Struct); WriteType(w, type);
        WriteFields(value, type);
    }

    /// <summary>Whether two calls ask for the same, roughly: objects by who they are, values by what they are.</summary>
    internal static int StableHash(object?[] args)
    { var sum = new HashCode(); foreach (var one in args) sum.Add(one is null ? 0 : one is ValueType or string ? one.GetHashCode() : one is IEnumerable and not Thing ? 1 : RuntimeHelpers.GetHashCode(one)); return sum.ToHashCode(); }

    void WriteNumber(object value)
    {
        var code = Type.GetTypeCode(value.GetType()); w.Write((byte)code);
        switch (value)
        {
            case bool x: w.Write(x); break; case int x: w.Write(x); break; case float x: w.Write(x); break; case double x: w.Write(x); break;
            case long x: w.Write(x); break; case byte x: w.Write(x); break; case short x: w.Write(x); break; case ushort x: w.Write(x); break;
            case uint x: w.Write(x); break; case ulong x: w.Write(x); break; case sbyte x: w.Write(x); break; case char x: w.Write((ushort)x); break;
            case decimal x: w.Write(x); break;
            default: throw new Problem("number " + value.GetType());
        }
    }

    static object ReadNumber(BinaryReader r) => (TypeCode)r.ReadByte() switch
    {
        TypeCode.Boolean => r.ReadBoolean(), TypeCode.Int32 => LocalIds.FromGuest(r.ReadInt32()), TypeCode.Single => r.ReadSingle(), TypeCode.Double => r.ReadDouble(),
        TypeCode.Int64 => r.ReadInt64(), TypeCode.Byte => r.ReadByte(), TypeCode.Int16 => r.ReadInt16(), TypeCode.UInt16 => r.ReadUInt16(),
        TypeCode.UInt32 => r.ReadUInt32(), TypeCode.UInt64 => r.ReadUInt64(), TypeCode.SByte => r.ReadSByte(), TypeCode.Char => (char)r.ReadUInt16(),
        TypeCode.Decimal => r.ReadDecimal(), var other => throw new Problem("number " + other),
    };

    /// <summary>Saved objects of mods that hold others, which the other game should find again instead of getting copies.</summary>
    internal static readonly HashSet<Type> ByFields = new();
    /// <summary>Fields with a moment on this computer's clock.</summary>
    internal static readonly HashSet<FieldInfo> Clocks = new();

    void WriteFields(object value, Type type) { foreach (var field in Fields(type)) Write(Clocks.Contains(field) ? (float)field.GetValue(value)! - UnityEngine.Time.realtimeSinceStartup : field.GetValue(value)); }

    void WriteReference(object? value)
    {
        if (value == null || Engine(value.GetType())) { w.Write((byte)Tag.Null); return; }
        var type = value.GetType();
        switch (value)
        {
            case string text: w.Write((byte)Tag.Text); w.Write(text); return;
            case Def def when Defs.IsNamed(def): w.Write((byte)Tag.Def); WriteType(w, type); w.Write(def.defName); return;
            case Type t: w.Write((byte)Tag.Type); WriteType(w, t); return;
            case Game: w.Write((byte)Tag.Game); return;
            case BodyPartRecord { body: { } body } part when body.AllParts.IndexOf(part) is >= 0 and var index: w.Write((byte)Tag.BodyPart); Write(body); w.Write(index); return;
            case WorkGiver { def: { } giver } worker when ReferenceEquals(giver.workerInt, worker): w.Write((byte)Tag.Worker); Write(giver); return;
            case Designation { designationManager.map: { } map } mark: w.Write((byte)Tag.Mark); w.Write(map.uniqueID); Write(mark.def); Write(mark.target); return;
        }
        if (written.TryGetValue(value, out int at)) { w.Write((byte)Tag.Seen); w.Write(at); return; }
        written.Add(value, written.Count);
        if (written.Count > MaxObjects) throw new Problem("too many objects in one order, the last one a " + type);
        if (value is Thing thing && Known.Has(thing)) { w.Write((byte)Tag.Thing); w.Write(thing.thingIDNumber); Named.Add(value); return; }
        if (value is ILoadReferenceable item && value is not Thing && Known.Has(item)) { w.Write((byte)Tag.ById); w.Write(item.GetUniqueLoadID()); Named.Add(value); return; }
        if (value is Delegate action) { WriteDelegate(action); return; }
        // Something to work with, whose contents do not matter.
        if (IsTool(type)) { w.Write((byte)Tag.Empty); WriteType(w, type); return; }
        if (value is Array array)
        {
            if (array.Rank != 1) throw new Problem("array " + type);
            w.Write((byte)Tag.Array); WriteType(w, type.GetElementType()!); w.Write(array.Length);
            foreach (var one in array) Write(one);
            return;
        }
        // Lazy sequences are worked out here: what they look at may be gone on the other side.
        if (value is IEnumerable sequence && Element(type) is { } element)
        {
            if (value is IDictionary map)
            {
                w.Write((byte)Tag.Map); WriteType(w, type); w.Write(map.Count);
                foreach (DictionaryEntry pair in map) { Write(pair.Key); Write(pair.Value); }
                return;
            }
            var items = sequence.Cast<object?>().ToList(); var kind = type.IsGenericType ? type.GetGenericTypeDefinition() : null;
            if (kind == typeof(Stack<>)) items.Reverse();
            bool special = kind == typeof(Queue<>) || kind == typeof(Stack<>) || kind == typeof(SortedSet<>) || kind == typeof(LinkedList<>);
            w.Write((byte)(special ? Tag.Collection : kind == typeof(HashSet<>) ? Tag.Set : Tag.List)); WriteType(w, special ? type : element); w.Write(items.Count);
            foreach (var one in items) Write(one);
            return;
        }
        if (!Shared(type)) throw new Problem("object " + type);
        bool plain = type.IsDefined(typeof(CompilerGeneratedAttribute), false) || value is Window or Gizmo or InspectTabBase or FloatMenuOption or DiaNode or DiaOption or RoyalTitlePermitWorker;
        // Made for this order, so there is no use in looking for them.
        bool made = value is Verse.AI.Job or RitualRoleAssignments or PsychicRitualRoleAssignments;
        if (!plain && !made && DefParts.Find(value) is { } piece) { WritePath(piece, type); return; }
        if (!plain && !made && Paths.Find(value, Named) is { } path) { WritePath(path, type); Named.Add(value); return; }
        if (!plain && !made) Copied.Add(type.Name);
        if (value is IExposable saved && value is not Pawn && !ByFields.Contains(type.IsGenericType ? type.GetGenericTypeDefinition() : type) && type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, Type.EmptyTypes) != null && Scribe.mode == LoadSaveMode.Inactive)
        {
            var xml = Fragment.Save(new[] { saved });
            w.Write((byte)Tag.Xml); w.Write(xml.Length); w.Write(xml);
            return;
        }
        if (value is Thing or Map or World) throw new Problem($"{value} exists only here");
        w.Write((byte)Tag.Object); WriteType(w, type);
        if (++depth > 200) throw new Problem("objects nested too deeply, the last one a " + type);
        WriteFields(value, type); depth--;
    }

    static bool IsTool(Type type) => type == typeof(System.Text.StringBuilder) || type == typeof(System.Diagnostics.Stopwatch) || type == typeof(Random);

    static Type? Element(Type type)
    {
        if (Shared(type) && !type.IsDefined(typeof(CompilerGeneratedAttribute), false)) return null;
        var sequence = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>) ? type :
            type.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>));
        return sequence?.GetGenericArguments()[0];
    }

    void WriteDelegate(Delegate action)
    {
        var parts = action.GetInvocationList();
        w.Write((byte)Tag.Delegate); WriteType(w, action.GetType()); w.Write((byte)parts.Length);
        foreach (var part in parts)
        {
            var method = part.Method;
            if (method.DeclaringType is not { } home || !places.TryGetValue(method.Module, out int place) || method.IsGenericMethod) throw new Problem("delegate " + method);
            w.Write((ushort)place); WriteType(w, home); w.Write(method.MetadataToken);
            Write(part.Target);
        }
    }

    void WritePath(Paths.Way path, Type type)
    {
        w.Write((byte)Tag.Path); Write(path.Root); w.Write((byte)path.Steps.Count);
        foreach (var step in path.Steps) WriteStep(step);
        WriteType(w, type);
    }

    void WriteStep(Paths.Step step)
    {
        if (step.Field != null) { w.Write((byte)0); WriteType(w, step.Field.DeclaringType!); w.Write(step.Field.MetadataToken); }
        else if (step.Key != null) { w.Write((byte)2); Write(step.Key); }
        else { w.Write((byte)1); w.Write(step.Index); Write(step.Mark); }
    }

    // ---- reading

    readonly List<object?> seen = new();
    readonly BinaryReader r = null!;

    internal Codec(BinaryReader from) => r = from;

    /// <param name="optional">Something that is gone by now is left out instead of ending the order.</param>
    internal object? Read(bool optional)
    {
        int from = seen.Count;
        try { return Read(); }
        catch (RemoteHand.Refusal) when (optional)
        {
            // It may be named again by what cannot do without it.
            for (int i = from; i < seen.Count; i++) if (ReferenceEquals(seen[i], unread)) seen[i] = gone;
            return null;
        }
    }
    static readonly object unread = new(), gone = new();

    internal object? Read()
    {
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack()) throw new Problem("nested too deeply");
        var tag = (Tag)r.ReadByte();
        switch (tag)
        {
            case Tag.Null: return null;
            case Tag.Number: return ReadNumber(r);
            case Tag.Text: return LocalIds.FromGuest(r.ReadString());
            case Tag.Enum: { var type = ReadType(r); return Enum.ToObject(type, r.ReadInt64()); }
            case Tag.Def: { var type = ReadType(r); string name = r.ReadString(); return GenDefDatabase.GetDefSilentFail(type, name) ?? throw new Problem($"no {type.Name} {name}"); }
            case Tag.Type: return ReadType(r);
            case Tag.Game: return Current.Game;
            case Tag.Seen: { var before = seen[r.ReadInt32()]; return ReferenceEquals(before, gone) ? throw new RemoteHand.Refusal("RimCoop.Changed") : ReferenceEquals(before, unread) ? null : before; }
            case Tag.BodyPart: { var parts = (Read() as BodyDef)?.AllParts; int index = r.ReadInt32(); return parts != null && index >= 0 && index < parts.Count ? parts[index] : throw new Problem("body part " + index); }
            case Tag.Worker: return (Read() as WorkGiverDef)?.Worker;
            case Tag.Mark:
            {
                int id = r.ReadInt32(); var def = Read() as DesignationDef; var at = (LocalTargetInfo)Read()!;
                var marks = Find.Maps.Find(m => m.uniqueID == id)?.designationManager;
                return (at.HasThing ? marks?.DesignationOn(at.Thing, def) : marks?.DesignationAt(at.Cell, def)) ?? throw new RemoteHand.Refusal("RimCoop.Changed");
            }
            case Tag.Cell: return new IntVec3(r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
            case Tag.Struct:
            {
                var type = ReadType(r); if (!type.IsValueType) throw new Problem("not a struct: " + type);
                var value = RuntimeHelpers.GetUninitializedObject(type);
                foreach (var field in Fields(type)) field.SetValue(value, Read());
                return value;
            }
        }
        int slot = seen.Count; seen.Add(unread);
        object? Keep(object? value) { seen[slot] = value; return value; }
        switch (tag)
        {
            case Tag.Thing: { int id = r.ReadInt32(); var thing = Known.Thing(id) ?? throw new RemoteHand.Refusal("RimCoop.Changed", id); Named.Add(thing); return Keep(thing); }
            case Tag.ById: { string id = r.ReadString(); var item = Known.Resolve(id); if (item == null || !Session.IsReplica && Known.IsLeft(item)) throw new RemoteHand.Refusal("RimCoop.Changed", id); Named.Add(item); return Keep(item); }
            case Tag.Path:
            {
                object? at = Read();
                for (int steps = r.ReadByte(); steps > 0; steps--)
                {
                    // Buildings of other mods make their settings when somebody looks at them for the first time, and here that may never have happened.
                    if (at is IStoreSettingsParent keeper) try { keeper.GetStoreSettings(); } catch (Exception) { }
                    at = Follow(at);
                }
                var type = ReadType(r);
                if (at?.GetType() != type) throw new RemoteHand.Refusal("RimCoop.Changed", type);
                Named.Add(at);
                return Keep(at);
            }
            case Tag.Empty: { var type = ReadType(r); return Keep(IsTool(type) ? Activator.CreateInstance(type) : throw new Problem("tool " + type)); }
            case Tag.Xml: return Keep(Fragment.LoadCopy(r.ReadBytes(r.ReadInt32())));
            case Tag.Delegate:
            {
                var type = ReadType(r); Delegate? all = null;
                for (int parts = r.ReadByte(); parts > 0; parts--)
                {
                    var module = ModuleAt(r.ReadUInt16()); var owner = ReadType(r); int token = r.ReadInt32();
                    var method = (MethodInfo)module.ResolveMethod(token, owner.IsGenericType ? owner.GetGenericArguments() : null, null)!;
                    if (method.DeclaringType!.IsGenericTypeDefinition) method = (MethodInfo)MethodBase.GetMethodFromHandle(method.MethodHandle, owner.TypeHandle)!;
                    var target = Read();
                    all = Delegate.Combine(all, method.IsStatic ? Delegate.CreateDelegate(type, method) : Delegate.CreateDelegate(type, target, method));
                }
                return Keep(all);
            }
            case Tag.Array:
            {
                var element = ReadType(r); int length = Count(r.ReadInt32()); var array = Array.CreateInstance(element, length); Keep(array);
                for (int i = 0; i < length; i++) array.SetValue(Read(), i);
                return array;
            }
            case Tag.List:
            {
                var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(ReadType(r)))!; Keep(list);
                for (int count = Count(r.ReadInt32()); count > 0; count--) list.Add(Read());
                return list;
            }
            case Tag.Set:
            {
                var type = typeof(HashSet<>).MakeGenericType(ReadType(r)); var set = Activator.CreateInstance(type)!; Keep(set);
                var add = type.GetMethod("Add")!;
                for (int count = Count(r.ReadInt32()); count > 0; count--) add.Invoke(set, new[] { Read() });
                return set;
            }
            case Tag.Collection:
            {
                var type = ReadType(r); var items = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(type.GetGenericArguments()[0]))!;
                for (int count = Count(r.ReadInt32()); count > 0; count--) items.Add(Read());
                return Keep(Activator.CreateInstance(type, items));
            }
            case Tag.Map:
            {
                var map = (IDictionary)Activator.CreateInstance(ReadType(r))!; Keep(map);
                for (int count = Count(r.ReadInt32()); count > 0; count--) { var key = Read()!; map[key] = Read(); }
                return map;
            }
            case Tag.Object:
            {
                var type = ReadType(r); if (!Shared(type) || type.IsValueType) throw new Problem("object " + type);
                var value = RuntimeHelpers.GetUninitializedObject(type); Keep(value);
                foreach (var field in Fields(type)) field.SetValue(value, Clocks.Contains(field) ? (float)Read()! + UnityEngine.Time.realtimeSinceStartup : Read());
                return value;
            }
            default: throw new Problem("tag " + tag);
        }
    }

    int Count(int count) => count < 0 || count > r.BaseStream.Length ? throw new Problem("a list of " + count) : count;

    object? Follow(object? from)
    {
        switch (r.ReadByte())
        {
            case 0:
                var owner = ReadType(r); var field = owner.Module.ResolveField(r.ReadInt32(), owner.IsGenericType ? owner.GetGenericArguments() : null, null)!;
                if (field.IsStatic ? !ReferenceEquals(from, owner) || !Shared(owner) : from == null || !field.DeclaringType!.IsInstanceOfType(from)) throw new RemoteHand.Refusal("RimCoop.Changed");
                return field.GetValue(from);
            case 2: { var key = Read()!; return from != null && Notes.IsOne(from.GetType()) ? Notes.Of(from, key) ?? throw new RemoteHand.Refusal("RimCoop.Changed") : from is IDictionary map && map.Contains(key) ? map[key] : throw new RemoteHand.Refusal("RimCoop.Changed"); }
            default:
                int index = r.ReadInt32(); var mark = Read();
                if (from is not IList list) throw new RemoteHand.Refusal("RimCoop.Changed");
                if (index >= 0 && index < list.Count && (mark == null || Paths.Bears(list[index], mark))) return list[index];
                foreach (var one in list) if (mark != null && Paths.Bears(one, mark)) return one;
                throw new RemoteHand.Refusal("RimCoop.Changed");
        }
    }
}

internal static class Defs
{
    static readonly Dictionary<Def, bool> named = new();
    /// <summary>Some defs are made while playing (a job's own think tree, a sketch); only those of the database have a name both games know.</summary>
    internal static bool IsNamed(Def def)
    {
        if (named.TryGetValue(def, out bool known)) return known;
        return named[def] = def.defName != null && ReferenceEquals(GenDefDatabase.GetDefSilentFail(def.GetType(), def.defName), def);
    }
}

/// <summary>What a mod has noted about a pawn or a building in a table of its own, outside of the world: found by the table and by whom it is about.</summary>
internal static class Notes
{
    static List<(FieldInfo Table, Type About, Type Note)>? tables;
    internal static bool IsOne(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ConditionalWeakTable<,>);

    internal static Paths.Way? Find(object target)
    {
        if (!Codec.Shared(target.GetType()) || Orders.Mods.Count == 0) return null;
        tables ??= Orders.Mods.SelectMany(Orders.TypesOf).Where(t => !t.ContainsGenericParameters).SelectMany(t => t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(f => f.FieldType.IsGenericType && f.FieldType.GetGenericArguments() is [{ } key, { IsValueType: false } note] && typeof(ILoadReferenceable).IsAssignableFrom(key) && Codec.Shared(note) && (IsOne(f.FieldType) || typeof(IDictionary).IsAssignableFrom(f.FieldType)))
            .Select(f => (f, f.FieldType.GetGenericArguments()[0], f.FieldType.GetGenericArguments()[1])).ToList();
        foreach (var (table, _, note) in tables)
        {
            if (!note.IsInstanceOfType(target) || table.GetValue(null) is not IEnumerable all) continue;
            foreach (var pair in all)
            {
                object? key, value;
                if (pair is DictionaryEntry entry) (key, value) = (entry.Key, entry.Value); else { var type = pair.GetType(); key = type.GetProperty("Key")!.GetValue(pair); value = type.GetProperty("Value")!.GetValue(pair); }
                if (ReferenceEquals(value, target) && key is ILoadReferenceable about && Known.Has(about)) return new Paths.Way(table.DeclaringType!, new List<Paths.Step> { new(table, 0, null, null), new(null, 0, key, null) });
            }
        }
        return null;
    }

    /// <summary>These tables are often filled when somebody first asks.</summary>
    internal static object? Of(object table, object about)
    {
        var args = new object?[] { about, null }; var type = table.GetType(); if (!type.GetGenericArguments()[0].IsInstanceOfType(about)) return null;
        if (type.GetMethod("TryGetValue")!.Invoke(table, args) is true) return args[1];
        return type.GetGenericArguments()[1].GetConstructor(Type.EmptyTypes) != null ? type.GetMethod("GetOrCreateValue")!.Invoke(table, new[] { about }) : null;
    }
}

/// <summary>Pieces of the defs of mods. A menu holds on to "the second product of this machine", and the machine compares it with what its def has.</summary>
internal static class DefParts
{
    static Dictionary<object, (object Parent, Paths.Step Step)>? all;

    /// <summary>It takes about a second, which is better spent while the world is loading than at the first click.</summary>
    internal static void Prepare() { if (Orders.Mods.Count > 0 && PlayDataLoader.Loaded) all ??= Collect(); }

    internal static Paths.Way? Find(object value)
    {
        if (Orders.Mods.Count == 0 || value is Def or Thing or ILoadReferenceable or ThingComp || !PlayDataLoader.Loaded) return null;
        if (!(all ??= Collect()).TryGetValue(value, out var found)) return null;
        var steps = new List<Paths.Step>();
        while (true) { steps.Add(found.Step); if (found.Parent is Def def) { if (!Defs.IsNamed(def)) return null; steps.Reverse(); return new Paths.Way(def, steps); } found = all[found.Parent]; }
    }

    static bool Skipped(FieldInfo field) => field.IsDefined(typeof(UnsavedAttribute), false) || field.FieldType.IsValueType || field.FieldType == typeof(string) || typeof(UnityEngine.Object).IsAssignableFrom(field.FieldType) || typeof(Delegate).IsAssignableFrom(field.FieldType) || typeof(Type).IsAssignableFrom(field.FieldType) ||
        field.Name.Contains("cache", StringComparison.OrdinalIgnoreCase) || field.Name.Contains("worker", StringComparison.OrdinalIgnoreCase) || field.Name.StartsWith("tmp", StringComparison.Ordinal);

    static Dictionary<object, (object, Paths.Step)> Collect()
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp(); var found = new Dictionary<object, (object, Paths.Step)>(ReferenceEqualityComparer.Instance); var queue = new Queue<(object Value, int Depth)>();
        static bool Mine(object? value) => value != null && value.GetType().Module != typeof(Thing).Module && Codec.Shared(value.GetType());
        void Visit(object parent, object? value, Paths.Step step, int depth)
        {
            if (value is null or Def or string or ValueType or Thing or Array { Rank: > 1 } || depth > 7 || !(value is IList || Codec.Shared(value.GetType())) || !found.TryAdd(value, (parent, step))) return;
            queue.Enqueue((value, depth));
        }
        foreach (var type in GenDefDatabase.AllDefTypesWithDatabases())
            foreach (var def in GenDefDatabase.GetAllDefsInDatabaseForDef(type))
                foreach (var field in Codec.Fields(def.GetType()))
                {
                    if (Skipped(field) || field.GetValue(def) is not { } value) continue;
                    if (Mine(def) || Mine(value)) { Visit(def, value, new Paths.Step(field, 0, null, null), 1); continue; }
                    // Of the game's own defs only what mods have hung on them.
                    if (value is not IList { Count: > 0 } list || field.Name is not ("comps" or "modExtensions")) continue;
                    for (int i = 0; i < list.Count; i++) if (Mine(list[i])) { found.TryAdd(list, (def, new Paths.Step(field, 0, null, null))); Visit(list, list[i], new Paths.Step(null, i, null, null), 2); }
                }
        while (queue.Count > 0)
        {
            var (value, depth) = queue.Dequeue();
            if (value is IList list) { if (list.Count <= 2000) for (int i = 0; i < list.Count; i++) Visit(value, list[i], new Paths.Step(null, i, null, null), depth + 1); continue; }
            foreach (var field in Codec.Fields(value.GetType())) if (!Skipped(field)) Visit(value, field.GetValue(value), new Paths.Step(field, 0, null, null), depth + 1);
        }
        RimCoopMod.Say($"{found.Count} pieces of defs of other mods, {System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds:N0} ms");
        return found;
    }
}

/// <summary>The way to an object that has no ID of its own, from one that has: "the refuelling component of that generator".</summary>
internal static class Paths
{
    internal sealed record Step(FieldInfo? Field, int Index, object? Key, object? Mark);
    internal sealed record Way(object Root, List<Step> Steps);

    const int MaxDepth = 8, MaxNodes = 30000;

    static readonly Dictionary<Type, FieldInfo[]> links = new(), sureLinks = new();
    /// <summary>What a game has only remembered to be faster can be empty, or something else, in the other game.</summary>
    static bool Remembered(FieldInfo field) => field.IsDefined(typeof(UnsavedAttribute), false) || field.Name.Contains("cache", StringComparison.OrdinalIgnoreCase) || field.Name.StartsWith("tmp", StringComparison.Ordinal);
    static FieldInfo[] SureLinks(Type type) => sureLinks.TryGetValue(type, out var known) ? known : sureLinks[type] = Links(type).Where(f => !Remembered(f)).ToArray();
    /// <summary>Fields that can lead to such an object: no text, numbers, defs or pictures.</summary>
    static FieldInfo[] Links(Type type)
    {
        if (links.TryGetValue(type, out var known)) return known;
        return links[type] = Codec.Fields(type).Where(f => f.FieldType.IsClass || f.FieldType.IsInterface)
            .Where(f => f.FieldType != typeof(string) && !typeof(Def).IsAssignableFrom(f.FieldType) && !typeof(UnityEngine.Object).IsAssignableFrom(f.FieldType) &&
                !typeof(Delegate).IsAssignableFrom(f.FieldType) && !typeof(Type).IsAssignableFrom(f.FieldType) && !typeof(CompProperties).IsAssignableFrom(f.FieldType) &&
                !(f.FieldType.IsArray && f.FieldType.GetElementType()!.IsPrimitive)).ToArray();
    }

    static readonly Dictionary<Type, FieldInfo?> defFields = new();
    /// <summary>What an item of a list is recognised by when the list has changed meanwhile.</summary>
    static object? MarkOf(object? value, IList list) => value switch
    {
        TransferableOneWay { HasAnyThing: true } transfer when Known.Has(transfer.AnyThing) => transfer.AnyThing,
        // Lists that a building keeps of parts of others are in no particular order.
        ThingComp { parent: { } owner } when !ReferenceEquals(owner.comps, list) && Known.Has(owner) => owner,
        _ => DefOf(value),
    };
    internal static bool Bears(object? value, object mark) => mark is not Thing thing ? ReferenceEquals(DefOf(value), mark) :
        value is TransferableOneWay transfer ? transfer.things.Contains(thing) : value is ThingComp part && ReferenceEquals(part.parent, thing);

    static object? DefOf(object? value)
    {
        if (value == null) return null;
        var type = value.GetType();
        if (!defFields.TryGetValue(type, out var field)) defFields[type] = field = Codec.Fields(type).FirstOrDefault(f => typeof(Def).IsAssignableFrom(f.FieldType) && f.Name is "def" or "drug" or "animal");
        return field?.GetValue(value) is Def def && Defs.IsNamed(def) ? def : null;
    }

    static bool IsRoot(object value) => value is Thing thing ? Known.Has(thing) : value is ILoadReferenceable item && Known.Has(item);

    /// <param name="first">Where it is likely to be found: what the same message has named before.</param>
    internal static Way? Find(object target, IEnumerable<object>? first = null)
    {
        if (target is ThingComp { parent: { comps: { } parts } owner } part && IsRoot(owner) && parts.IndexOf(part) is >= 0 and var place)
            return new Way(owner, new List<Step> { new(AccessTools.Field(typeof(ThingWithComps), "comps"), 0, null, null), new(null, place, null, null) });
        var tried = new HashSet<object>(ReferenceEqualityComparer.Instance);
        // Most parts know their owner.
        var above = new List<object> { target };
        for (int level = 0; level < 3 && above.Count > 0; level++)
        {
            var next = new List<object>();
            foreach (var known in above)
                // Its real owner before anything else that it knows.
                foreach (var field in Codec.Fields(known.GetType()).OrderBy(f => f.Name is "parent" or "pawn" ? 0 : 1))
                {
                    if (field.FieldType.IsValueType) continue;
                    var value = field.GetValue(known);
                    if (value is Delegate action) value = action.Target;
                    if (value is null or string or Def or IEnumerable || !tried.Add(value)) continue;
                    if (IsRoot(value)) { if (Search(value, target) is { } way) return way; }
                    else if (Codec.Shared(value.GetType()) && value is not Window) next.Add(value);
                }
            above = next.Count > 40 ? new List<object>() : next;
        }
        if (OfPawn(target) is { } pawn && Search(pawn, target) is { } inside) return inside;
        foreach (var chosen in (first ?? Array.Empty<object>()).Concat(Find_Selected()).ToList()) if (tried.Add(chosen) && IsRoot(chosen) && Search(chosen, target) is { } way) return way;
        if (Current.Game == null) return null;
        return Search(Current.Game, target) ?? Search(Current.Game.World, target) ?? Current.Game.Maps.Select(map => Search(map, target)).FirstOrDefault(way => way != null) ?? Notes.Find(target);
    }

    static readonly Dictionary<Type, (FieldInfo Part, FieldInfo Inner)[]> inPawns = new();
    /// <summary>Some small parts of a pawn know nothing of it.</summary>
    static Pawn? OfPawn(object target)
    {
        var type = target.GetType();
        if (!inPawns.TryGetValue(type, out var places))
            inPawns[type] = places = Codec.Fields(typeof(Pawn)).Where(f => f.FieldType.IsClass && Codec.Shared(f.FieldType) && !typeof(Thing).IsAssignableFrom(f.FieldType) && !typeof(Def).IsAssignableFrom(f.FieldType))
                .SelectMany(part => Codec.Fields(part.FieldType).Where(f => f.FieldType == type).Select(f => (part, f))).ToArray();
        if (places.Length == 0 || Current.Game == null) return null;
        foreach (var pawn in Current.Game.Maps.SelectMany(m => m.mapPawns.AllPawns).Concat(Verse.Find.WorldObjects.Caravans.SelectMany(c => c.PawnsListForReading)))
            foreach (var (part, inner) in places) if (part.GetValue(pawn) is { } held && ReferenceEquals(inner.GetValue(held), target)) return Known.Has(pawn) ? pawn : null;
        return null;
    }

    static IEnumerable<object> Find_Selected() => Current.ProgramState != ProgramState.Playing ? Array.Empty<object>() :
        Verse.Find.Selector.SelectedObjectsListForReading.Concat(Verse.Find.WorldSelector.SelectedObjects.Cast<object>()).ToList();

    /// <summary>Breadth first, so the way found is the shortest. Things and maps are not entered from outside.</summary>
    static Way? Search(object root, object target) => Search(root, target, SureLinks) ?? Search(root, target, Links);
    static Way? Search(object root, object target, Func<Type, FieldInfo[]> links)
    {
        var from = new List<(object Value, int Parent, Step? Step, int Depth)> { (root, -1, null, 0) };
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance) { root };
        for (int at = 0; at < from.Count && from.Count < MaxNodes; at++)
        {
            var (value, _, _, depth) = from[at];
            if (depth >= MaxDepth) continue;
            Way? Visit(object? next, Step step)
            {
                if (next == null || !visited.Add(next)) return null;
                from.Add((next, at, step, depth + 1));
                if (ReferenceEquals(next, target)) return Build(from);
                if (next is (Thing or Map or World or Game or string or Type or Window)) from.RemoveAt(from.Count - 1);
                return null;
            }
            if (value is Array { Rank: > 1 }) continue;
            if (value is IDictionary map)
            {
                if (map.Count > 400) continue;
                foreach (DictionaryEntry pair in map)
                    if (pair.Value is { } inside && !inside.GetType().IsValueType && pair.Key is (Def or string or int or ILoadReferenceable or Enum) && Visit(inside, new Step(null, 0, pair.Key, null)) is { } way) return way;
                continue;
            }
            if (value is IList list)
            {
                if (list.Count > 600 || list.Count > 0 && list[0] is (ValueType or string or Def)) continue;
                for (int i = 0; i < list.Count; i++) if (Visit(list[i], new Step(null, i, null, MarkOf(list[i], list))) is { } way) return way;
                continue;
            }
            if (!Codec.Shared(value.GetType())) continue;
            foreach (var field in links(value.GetType())) if (Visit(field.GetValue(value), new Step(field, 0, null, null)) is { } way) return way;
        }
        return null;
    }

    /// <summary>Starts at the last object on the way that has an ID, which survives changes to the lists before it.</summary>
    static Way Build(List<(object Value, int Parent, Step? Step, int Depth)> from)
    {
        var steps = new List<Step>(); int at = from.Count - 1;
        while (true)
        {
            var (value, parent, step, _) = from[at];
            if (parent < 0 || at != from.Count - 1 && IsRoot(value)) { steps.Reverse(); return new Way(value, steps); }
            steps.Add(step!); at = parent;
        }
    }
}
