using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Xml;
using RimWorld.Planet;
using Verse;

namespace RimCoop;

/// <summary>
/// Other mods save objects inside of objects: the plan of a console, the marks in a list. When the outer one is
/// loaded again, the inner ones have to stay the same objects as well. Windows hold on to them, an order that
/// names one could not be followed otherwise, and of some there may be only one.
/// </summary>
internal static class KeptParts
{
    sealed class Kept { internal string Name = ""; internal object? One; internal object?[]? Items; internal string[]? Keys; }

    static readonly Dictionary<object, List<Kept>> parts = new(ReferenceEqualityComparer.Instance);
    static readonly HashSet<object> taken = new(ReferenceEqualityComparer.Instance);
    static readonly Dictionary<Type, FieldInfo[]> fields = new();

    internal static void Clear() { if (parts.Count > 0) parts.Clear(); if (taken.Count > 0) taken.Clear(); }

    static bool IsPart(Type type) => type.IsClass && typeof(IExposable).IsAssignableFrom(type) && type.Module != typeof(Thing).Module && Codec.Shared(type) && !typeof(Thing).IsAssignableFrom(type) && !typeof(Def).IsAssignableFrom(type);
    static FieldInfo[] Fields(Type type) => fields.TryGetValue(type, out var known) ? known : fields[type] = Codec.Fields(type).Where(f =>
        IsPart(f.FieldType) || f.FieldType.IsArray && IsPart(f.FieldType.GetElementType()!) || typeof(IEnumerable).IsAssignableFrom(f.FieldType) && f.FieldType.IsGenericType && f.FieldType.GetGenericArguments().Any(IsPart)).ToArray();

    /// <summary>Before the outer object is loaded: its lists are emptied first.</summary>
    internal static void Remember(object outer) => Remember(outer, outer);
    internal static void Remember(object outer, object from)
    {
        Look(outer, from);
        // Components are loaded as a part of what they belong to.
        IEnumerable? comps = from switch { ThingWithComps thing => thing.comps, HediffWithComps hediff => hediff.comps, WorldObject place => place.comps, _ => null };
        if (comps != null) foreach (var comp in comps) if (comp != null) Look(outer, comp);
    }

    static void Look(object outer, object from)
    {
        var own = Fields(from.GetType()); if (own.Length == 0) return;
        if (!parts.TryGetValue(outer, out var list)) parts[outer] = list = new();
        foreach (var field in own)
        {
            if (field.GetValue(from) is not { } value) continue;
            string name = field.Name; if (name[0] == '<') name = name[1..name.IndexOf('>')];
            if (value is IDictionary map) list.Add(new Kept { Name = name, Items = map.Values.Cast<object?>().ToArray(), Keys = map.Keys.Cast<object?>().Select(Text).ToArray() });
            else if (value is IEnumerable all and not IExposable) list.Add(new Kept { Name = name, Items = all.Cast<object?>().ToArray() });
            else list.Add(new Kept { Name = name, One = value });
        }
    }
    static string Text(object? key) => key switch { null => "null", Def def => def.defName, ILoadReferenceable item => item.GetUniqueLoadID(), _ => key.ToString() ?? "" };

    /// <summary>The object that this node was saved from, as far as that can be told.</summary>
    internal static IExposable? Find(object? outer, Type type, XmlNode node)
    {
        if (outer == null || !IsPart(type) || !parts.TryGetValue(outer, out var list)) return null;
        object? found = null;
        if (node.Name != "li")
        {
            var ones = list.Where(k => k.One?.GetType() == type && !taken.Contains(k.One)).ToList();
            found = (ones.Find(k => Alike(k.Name, node.Name)) ?? (ones.Count == 1 ? ones[0] : null))?.One;
            if (found != null && SameId(found, node) is bool same ? !same : found is ILoadReferenceable) found = null;
        }
        else if (node.ParentNode is { } above)
        {
            bool isValue = above.Name == "values" && above.ParentNode != null; string label = isValue ? above.ParentNode!.Name : above.Name;
            var lists = list.Where(k => k.Items != null && k.Keys != null == isValue && Array.Exists(k.Items, i => i?.GetType() == type)).ToList();
            if ((lists.Find(k => Alike(k.Name, label)) ?? (lists.Count == 1 ? lists[0] : null)) is not { Items: { } items } kept) return null;
            int at = 0; for (var before = node.PreviousSibling; before != null; before = before.PreviousSibling) at++;
            if (isValue)
            {
                if (above.ParentNode!["keys"]?.ChildNodes[at]?.InnerText is { } key && Array.IndexOf(kept.Keys!, key) is >= 0 and var place) found = items[place];
            }
            else
            {
                bool named = false;
                foreach (var item in items) if (item?.GetType() == type && SameId(item, node) is bool same) { named = true; if (same) { found = item; break; } }
                // Without a number of their own: lists mostly grow at their end. Where something was taken out, nobody can tell.
                if (!named && above.ChildNodes.Count >= items.Length && at < items.Length && items[at] is not ILoadReferenceable && SameDef(items[at], node)) found = items[at];
            }
        }
        return found?.GetType() == type && taken.Add(found) ? found as IExposable : null;
    }

    static bool Alike(string field, string label) => string.Equals(field.Trim('_'), label.Trim('_'), StringComparison.OrdinalIgnoreCase) || string.Equals(field, label + "Int", StringComparison.OrdinalIgnoreCase);

    static readonly HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase) { "loadID", "id", "uniqueID", "uid", "guid", "uuid" };
    static readonly Dictionary<Type, (FieldInfo? Id, FieldInfo? Def)> marks = new();
    static (FieldInfo? Id, FieldInfo? Def) Marks(Type type) => marks.TryGetValue(type, out var known) ? known : marks[type] = (
        Codec.Fields(type).FirstOrDefault(f => ids.Contains(f.Name.Trim('_')) && (f.FieldType.IsPrimitive || f.FieldType == typeof(string))), Codec.Fields(type).FirstOrDefault(f => f.Name.Trim('_') is "def" && typeof(Def).IsAssignableFrom(f.FieldType)));
    static XmlNode? Child(XmlNode node, string name) { foreach (XmlNode one in node.ChildNodes) if (Alike(name, one.Name)) return one; return null; }

    /// <summary>Null when they have no number.</summary>
    static bool? SameId(object item, XmlNode node)
    {
        if (Marks(item.GetType()).Id is not { } field) return null;
        string own = field.GetValue(item)?.ToString() ?? "", theirs = Child(node, field.Name)?.InnerText ?? "";
        // What is still at its first value is not written.
        return own == theirs || theirs == "" && own is "0" or "-1" or "";
    }
    static bool SameDef(object? item, XmlNode node) => item != null && (Marks(item.GetType()).Def is not { } field || field.GetValue(item) is not Def def || Child(node, field.Name)?.InnerText is not { } name || name == def.defName);
}
