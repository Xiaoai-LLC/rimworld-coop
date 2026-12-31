using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop;

/// <summary>What the cases about other mods share. Those need not be there when this is compiled, so everything of theirs is named by text.</summary>
internal static partial class Directed
{
    /// <summary>A class of a mod by its full name; "+" before a class inside another.</summary>
    static Type ModType(string name) => AccessTools.TypeByName(name) ?? throw new Exception("there is no class " + name);

    static readonly BindingFlags anyMember = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    static MemberInfo ModMember(Type type, string name)
    {
        for (var t = type; t != null; t = t.BaseType) if ((t.GetField(name, anyMember) ?? (MemberInfo?)t.GetProperty(name, anyMember) ?? t.GetField($"<{name}>k__BackingField", anyMember)) is MemberInfo found) return found;
        throw new Exception($"{type} has no {name}");
    }
    /// <summary>The value of a field or property, also private, of an object, or of a class (static) when a Type is given.</summary>
    static object? ModGet(object of, string name) => ModMember(of as Type ?? of.GetType(), name) switch { FieldInfo f => f.GetValue(of is Type ? null : of), PropertyInfo p => p.GetValue(of is Type ? null : of), _ => null };
    static T ModGet<T>(object of, string name) => (T)ModGet(of, name)!;
    static void ModSet(object of, string name, object? value)
    {
        switch (ModMember(of as Type ?? of.GetType(), name)) { case FieldInfo f: f.SetValue(of is Type ? null : of, value); break; case PropertyInfo p: p.SetValue(of is Type ? null : of, value); break; }
    }
    /// <summary>Runs a method, also a private one, of an object, or of a class (static) when a Type is given. It is chosen by its name and the number of values.</summary>
    static object? ModDo(object of, string name, params object?[] values)
    {
        for (var t = of as Type ?? of.GetType(); t != null; t = t.BaseType)
            if (t.GetMethods(anyMember).FirstOrDefault(m => m.Name == name && !m.ContainsGenericParameters && m.GetParameters() is { } p && p.Length == values.Length && !p.Where((q, i) => values[i] != null && !(q.ParameterType.IsByRef ? q.ParameterType.GetElementType()! : q.ParameterType).IsInstanceOfType(values[i])).Any()) is { } method)
                return method.Invoke(method.IsStatic ? null : of, values);
        throw new Exception($"{of} has no {name} with {values.Length} values");
    }
    /// <summary>A component of a thing, or of the hediffs of a pawn, by the full name of its class.</summary>
    static object ModComp(Thing thing, string type)
    {
        var wanted = ModType(type);
        return (thing as ThingWithComps)?.AllComps.Find(wanted.IsInstanceOfType) ?? (thing as Pawn)?.health.hediffSet.hediffs.OfType<HediffWithComps>().SelectMany(h => h.comps).FirstOrDefault(wanted.IsInstanceOfType) ?? (object?)null ?? throw new Exception($"{thing} has no {type}");
    }
    static object ModGameComp(string type) => Current.Game.components.Find(ModType(type).IsInstanceOfType) ?? throw new Exception("the game has no " + type);
    static object ModMapComp(string type, Map? of = null) => (of ?? Find.CurrentMap).components.Find(ModType(type).IsInstanceOfType) ?? throw new Exception("the map has no " + type);
    static object ModWorldComp(string type) => Find.World.components.Find(ModType(type).IsInstanceOfType) ?? throw new Exception("the world has no " + type);
    static Window ModWindow(string type) => Find.WindowStack.Windows.FirstOrDefault(ModType(type).IsInstanceOfType) ?? throw new Exception(type + " is not open, only: " + string.Join(", ", Find.WindowStack.Windows.Select(w => w.GetType().Name)));
    static bool ModOpen(string type) => Find.WindowStack.Windows.Any(ModType(type).IsInstanceOfType);

    /// <summary>What the host does when a case asks for it by name with <see cref="Meanwhile"/>. Filled by ...Prepare, which runs on the host.</summary>
    static readonly Dictionary<string, Action<Thing?>> modPlays = new();
    static void HostDoes(string what, Action<Thing?> act) => modPlays[what] = act;
}
