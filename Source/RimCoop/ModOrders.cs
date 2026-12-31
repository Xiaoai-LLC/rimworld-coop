using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop;

/// <summary>
/// The part of the orders that belongs to other mods: what <see cref="ModScan"/> has found, and what
/// Lists/mods.tsv says about the ones it cannot understand by itself.
/// </summary>
internal static partial class Orders
{
    /// <summary>The assemblies of the other mods that were written for the game, in the order in which they were loaded. The same in both games.</summary>
    internal static IReadOnlyList<Assembly> Mods => mods;
    static List<Assembly> mods = new();
    static Task<ModScan>? searching; static bool finished = true;
    internal static ModScan? Search { get; private set; }

    /// <summary>All mods are in memory by now, and none has been asked for anything yet.</summary>
    internal static void FindMods()
    {
        mods = LoadedModManager.RunningModsListForReading.SelectMany(m => m.assemblies.loadedAssemblies.OrderBy(a => a.GetName().Name, StringComparer.Ordinal)).Distinct().Where(ModScan.Concerns).ToList();
        foreach (var line in Resource("mods.tsv").Split('\n'))
        {
            var parts = line.TrimEnd('\r').Split('\t'); if (parts.Length < 3 || parts[1] != "*" || mods.Find(m => m.GetName().Name == parts[0]) is not { } whole) continue;
            mods.Remove(whole); if (parts[2] == "host") hostOnly.Add(whole);
        }
        foreach (var assembly in mods) Codec.Include(assembly.ManifestModule);
    }

    internal static void SearchMods()
    {
        if (mods.Count == 0) return;
        finished = false; var known = byMethod.Keys.ToList();
        searching = Task.Run(() => ModScan.Run(mods, known));
        LongEventHandler.ExecuteWhenFinished(FinishMods);
    }

    /// <summary>Has to be done before anything is sent or anybody is let in.</summary>
    internal static void FinishMods()
    {
        if (finished) return;
        finished = true;
        try { Search = searching!.Result; Add(Search); }
        catch (Exception e) { RimCoopMod.Complain("the other mods could not be searched: " + e); }
        searching = null;
    }

    /// <summary>Some mods are one big workshop for changing everything, too much to send piece by piece.</summary>
    static readonly HashSet<Assembly> hostOnly = new();
    [HarmonyPatch(typeof(WindowStack), nameof(WindowStack.Add))]
    static class NotForGuests
    {
        static bool Prefix(Window __0)
        {
            if (hostOnly.Count == 0 || !Session.IsReplica || !hostOnly.Contains(__0.GetType().Assembly)) return true;
            Messages.Message("RimCoop.HostOnly".Translate(), MessageTypeDefOf.RejectInput, historical: false); return false;
        }
    }

    static readonly Dictionary<string, Assembly> byName = new();
    static MethodBase? ParseIn(string assembly, string text)
    {
        if (byName.Count == 0) foreach (var one in mods) byName.TryAdd(one.GetName().Name!, one);
        return byName.TryGetValue(assembly, out var home) ? Parse(text, home) : null;
    }
    static FieldInfo? FieldIn(string text)
    {
        int dot = text.LastIndexOf('.'); if (dot < 0) return null;
        foreach (var assembly in mods.Prepend(typeof(Thing).Assembly)) if (assembly.GetType(text[..dot]) is { } type) return type.GetField(text[(dot + 1)..], Every);
        return null;
    }

    static void Add(ModScan scan)
    {
        var chosen = new List<(MethodBase Method, Kind Kind)>(); var place = new Dictionary<MethodBase, int>();
        void Choose(MethodBase method, Kind kind) { if (place.TryGetValue(method, out int at)) chosen[at] = (method, kind); else { place[method] = chosen.Count; chosen.Add((method, kind)); } }
        var stores = scan.Stores.ToHashSet(); var rules = scan.Rules.ToHashSet(); var never = new HashSet<MethodBase>();
        foreach (var found in scan.Orders) if (!byMethod.ContainsKey(found.Method)) Choose(found.Method, found.Kind);
        int said = 0, unknown = 0; var with = new Dictionary<MethodBase, List<FieldInfo>>(); var pressed = new HashSet<MethodBase>();
        foreach (var line in Resource("mods.tsv").Split('\n'))
        {
            var parts = line.TrimEnd('\r').Split('\t'); if (parts.Length < 3 || parts[0].StartsWith('#') || parts[1] == "*" || !mods.Exists(m => m.GetName().Name == parts[0])) continue;
            // Another version of that mod may not have it any more.
            if (ParseIn(parts[0], parts[1]) is not { } method) { unknown++; RimCoopMod.Say($"not found in this version of {parts[0]}: {parts[1]}"); continue; }
            said++;
            switch (parts[2])
            {
                case "local": never.Add(method); stores.RemoveWhere(s => s.Method == method); rules.RemoveWhere(r => r.Method == method); break;
                case "nostore": stores.RemoveWhere(s => s.Method == method && (parts.Length < 4 || s.Field == FieldIn(parts[3]))); break;
                case "store": if (parts.Length > 3 && FieldIn(parts[3]) is { } field) stores.Add((method, field)); else unknown++; break;
                // A value of this player's own screen that the method reads or overwrites.
                case "with": if (parts.Length > 3 && FieldIn(parts[3]) is { IsStatic: true } own) { if (!with.TryGetValue(method, out var more)) with[method] = more = new(); more.Add(own); } else unknown++; break;
                // The mod looks for the key itself while it draws.
                case "pressed": pressed.Add(method); break;
                case var kind when Enum.TryParse<Kind>(kind, ignoreCase: true, out var how): Choose(method, how); break;
                default: unknown++; break;
            }
        }
        // The search runs on many threads, and both games have to come to the same numbers.
        int At(MethodBase method) => mods.IndexOf(method.Module.Assembly);
        foreach (var (method, kind) in chosen.OrderBy(c => At(c.Method)).ThenBy(c => c.Method.MetadataToken).ToList())
        {
            if (never.Contains(method) || byMethod.ContainsKey(method) || method.ContainsGenericParameters || method.GetMethodBody() == null) continue;
            var order = new Order(all.Count, method, kind, (scan.Statics.GetValueOrDefault(method) ?? Array.Empty<FieldInfo>()).Union(with.GetValueOrDefault(method) ?? new()).ToArray()) { FromMod = true, Pressed = pressed.Contains(method), LooksAt = scan.LooksAt(method) }; all.Add(order); byMethod[method] = order;
        }
        foreach (var (method, rule, used) in rules.OrderBy(r => At(r.Method)).ThenBy(r => r.Method.MetadataToken).ThenBy(r => At(r.Rule)).ThenBy(r => r.Rule.MetadataToken).ThenBy(r => r.Rule.DeclaringType!.ToString(), StringComparer.Ordinal).ThenBy(r => r.Used))
        {
            if (byMethod.ContainsKey(method) || rule.GetParameters().Any(p => p.ParameterType.IsByRef) || rule.DeclaringType!.IsValueType) continue;
            var kind = used ? Kind.Wait : Kind.Send;
            if (!ruleOrders.TryGetValue((rule, kind), out var order)) { order = new Order(all.Count, rule, kind, Array.Empty<FieldInfo>()) { FromMod = true }; all.Add(order); ruleOrders[(rule, kind)] = order; }
            atCall[(method, rule)] = order; if (!storing.ContainsKey(method)) storing[method] = new();
        }
        foreach (var (method, field) in stores)
        {
            if (byMethod.ContainsKey(method) || method.GetMethodBody() == null) continue;
            if (!storing.TryGetValue(method, out var fields)) storing[method] = fields = new();
            fields.Add(field);
            if (!storeIndex.ContainsKey(field)) { storeIndex[field] = storeFields.Count; storeFields.Add(field); }
        }
        var order2 = mods.Select((m, i) => (m.ManifestModule, i)).ToDictionary(p => p.ManifestModule, p => p.i);
        // Sets have no order of their own, so the numbers are given again, in one that both games share.
        int first = storesOfGame; var later = storeFields.Skip(first).OrderBy(f => order2.GetValueOrDefault(f.Module, -1)).ThenBy(f => f.MetadataToken).ToList();
        storeFields.RemoveRange(first, storeFields.Count - first); foreach (var field in later) { storeIndex[field] = storeFields.Count; storeFields.Add(field); }
        Conditions.Read(Resource("conditions.tsv"), name => mods.Find(m => m.GetName().Name == name), (home, text) => Parse(text, home), m => byMethod.ContainsKey(m) || ruleOrders.Keys.Any(k => k.Item1 == m));
        uint hash = ListHash; void Mix(string text) { foreach (char c in text) unchecked { hash = (hash ^ c) * 16777619; } }
        foreach (var order in all.Where(o => o.FromMod)) Mix(order.Kind + order.Name + order.Method.MetadataToken + string.Concat(order.Statics.Select(f => f.Name)));
        foreach (var field in later) Mix(field.DeclaringType!.FullName + field.Name);
        ListHash = hash;
        KeepWhole(byMethod.Where(p => p.Value.FromMod).Select(p => p.Key).Concat(storing.Keys));
        RimCoopMod.Say($"other mods: {mods.Count} assemblies searched in {scan.Ms:N0} ms, {all.Count(o => o.FromMod)} steps of theirs go to the host, {stores.Count} values are watched, {said} corrections, {unknown} of them for another version");
    }

    // ---- rules of the game that only a mod's interface calls: caught where it calls them

    static readonly Dictionary<(MethodInfo, Kind), Order> ruleOrders = new();
    static readonly Dictionary<(MethodBase Method, MethodBase Rule), Order> atCall = new();
    static readonly List<DynamicMethod> stubs = new();

    static MethodInfo Stub(Order order, bool isVirtual)
    {
        var rule = (MethodInfo)order.Method; var parameters = order.Parameters.Select(p => p.ParameterType).ToArray();
        var all = rule.IsStatic ? parameters : parameters.Prepend(rule.DeclaringType!).ToArray();
        var stub = new DynamicMethod("Ask_" + rule.Name, rule.ReturnType, all, typeof(Orders).Module, true); var il = stub.GetILGenerator();
        var args = il.DeclareLocal(typeof(object[])); var result = il.DeclareLocal(typeof(object)); var run = il.DefineLabel(); int from = rule.IsStatic ? 0 : 1;
        il.Emit(OpCodes.Ldc_I4, parameters.Length); il.Emit(OpCodes.Newarr, typeof(object)); il.Emit(OpCodes.Stloc, args);
        for (int i = 0; i < parameters.Length; i++) { il.Emit(OpCodes.Ldloc, args); il.Emit(OpCodes.Ldc_I4, i); il.Emit(OpCodes.Ldarg, i + from); if (parameters[i].IsValueType) il.Emit(OpCodes.Box, parameters[i]); il.Emit(OpCodes.Stelem_Ref); }
        il.Emit(OpCodes.Ldc_I4, order.Index); if (rule.IsStatic) il.Emit(OpCodes.Ldnull); else il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, args); il.Emit(OpCodes.Ldloca, result); il.Emit(OpCodes.Call, AccessTools.Method(typeof(Orders), nameof(AskRule))); il.Emit(OpCodes.Brtrue, run);
        if (rule.ReturnType != typeof(void)) { il.Emit(OpCodes.Ldloc, result); il.Emit(OpCodes.Unbox_Any, rule.ReturnType); }
        il.Emit(OpCodes.Ret); il.MarkLabel(run);
        for (int i = 0; i < all.Length; i++) il.Emit(OpCodes.Ldarg, i);
        il.Emit(isVirtual ? OpCodes.Callvirt : OpCodes.Call, rule); il.Emit(OpCodes.Ret);
        stubs.Add(stub); return stub;
    }

    /// <summary>True: it is this game's own affair.</summary>
    static bool AskRule(int index, object? self, object?[] args, out object? result)
    {
        var order = all[index]; var type = ((MethodInfo)order.Method).ReturnType; result = type.IsValueType && type != typeof(void) ? Activator.CreateInstance(type) : null;
        if (!Catches) return true;
        var verdict = Decide(order, self, args); if (verdict == Verdict.Run) return true;
        if (verdict == Verdict.Sent && order.Kind == Kind.Wait && answered && answer.Result is { } value && type.IsInstanceOfType(value)) result = value;
        return false;
    }

    // ---- lists that the interface of a mod changes itself

    /// <summary>What was in it before the interface ran.</summary>
    sealed record Content(object List, object?[] Items);
    static object?[] Items(object list) => list is IDictionary map ? Pairs(map) : ((IEnumerable)list).Cast<object?>().ToArray();
    static object?[] Pairs(IDictionary map) { var all = new List<object?>(map.Count); foreach (DictionaryEntry pair in map) all.Add(pair); return all.ToArray(); }
    static object? Remember(object? value) => value is IEnumerable and not (string or Thing or IExposable) ? new Content(value, Items(value)) : value;
    static bool SameAs(object? before, object? now) => before is Content content ? ReferenceEquals(content.List, now) && Items(now).SequenceEqual(content.Items) : Equals(before, now);

    /// <summary>
    /// While a new value is written down, everything is once more as it was before: the way to an object without a number
    /// of its own ("the third of that list") has to be the one that the host knows, and what is new has no way at all and
    /// travels as a copy.
    /// </summary>
    static void AsBefore(FieldInfo field, object? owner, object? before, object? now, Action<object?> write)
    {
        void Fill(object list, object?[] items)
        {
            if (list is IDictionary map) { map.Clear(); foreach (DictionaryEntry pair in items!) map[pair.Key] = pair.Value; }
            else if (list is Array array) for (int i = 0; i < items.Length; i++) array.SetValue(items[i], i);
            else { var plain = (IList)list; plain.Clear(); foreach (var one in items) plain.Add(one); }
        }
        if (before is Content content && ReferenceEquals(content.List, now) && now is IDictionary or IList { IsReadOnly: false, IsFixedSize: false } or Array { Rank: 1 })
        {
            var kind = now!.GetType(); if (now is Array ? ((Array)now).Length != content.Items.Length : !kind.IsGenericType || kind.GetConstructor(Type.EmptyTypes) == null) { write(now); return; }
            var after = Items(now); var copy = now is Array ? Array.CreateInstance(kind.GetElementType()!, after.Length) : Activator.CreateInstance(kind)!; Fill(copy, after);
            Fill(now, ((Content)before).Items); try { write(copy); } finally { Fill(now, after); }
            return;
        }
        // Something new in the place of something else.
        if (now is null or ValueType or string or Def or Thing || now is ILoadReferenceable item && Known.Has(item)) { write(now); return; }
        field.SetValue(owner, before is Content old ? old.List : before); try { write(now); } finally { field.SetValue(owner, now); }
    }

    /// <summary>Lists keep their identity: windows and other parts of a mod may hold on to them.</summary>
    static void Put(FieldInfo field, object owner, object? value)
    {
        var now = field.GetValue(owner);
        if (now is IList { IsFixedSize: false } list && value is IEnumerable items && !ReferenceEquals(now, value)) { var fresh = items.Cast<object?>().ToList(); list.Clear(); foreach (var one in fresh) list.Add(one); return; }
        if (now is IDictionary map && value is IDictionary other && !ReferenceEquals(now, value)) { map.Clear(); foreach (DictionaryEntry pair in other) map[pair.Key] = pair.Value; return; }
        if (value != null && !field.FieldType.IsInstanceOfType(value) && value is IEnumerable all && field.FieldType is { IsAbstract: false, IsArray: false })
        {
            // A set, a queue or something of the mod's own that can be filled.
            var made = Activator.CreateInstance(field.FieldType)!; var add = new[] { "Add", "Enqueue", "Push" }.Select(n => AccessTools.Method(field.FieldType, n)).FirstOrDefault(m => m?.GetParameters().Length == 1) ?? throw new Codec.Problem("a list of the kind " + field.FieldType);
            foreach (var one in all) add.Invoke(made, new[] { one });
            value = made;
        }
        if (value is Array array && field.FieldType.IsArray && now is Array { Rank: 1 } there && there.Length == array.Length) { Array.Copy(array, there, array.Length); return; }
        field.SetValue(owner, value);
    }

    // ---- by hand or by itself

    /// <summary>The engine runs the interface for every click and key, and again to draw it. Only the first can be somebody's wish: a mod that changes something while it is drawing only keeps itself in order.</summary>
    internal static bool ByHand => Interface && Painted.Now == 0 && Event.current is { } now && (now.type is not (EventType.Repaint or EventType.Layout) || Dropped.Now);
    /// <summary>In the picture in which a key or a button of the mouse went down.</summary>
    static bool JustPressed => Interface && Painted.Now == 0 && Event.current?.type == EventType.Repaint && Input.anyKeyDown;
    /// <summary>A value can also be changed for as long as the button is held, which some controls do whenever they are drawn.</summary>
    static bool HeldOrByHand => ByHand || Interface && Painted.Now == 0 && Event.current?.type == EventType.Repaint && Input.GetMouseButton(0);

    /// <summary>What is dragged with the mouse arrives while the screen is drawn: that is when the game knows where everything is.</summary>
    [HarmonyPatch]
    static class Dropped
    {
        internal static bool Now;
        static readonly FieldInfo item = AccessTools.Field(typeof(DragAndDropWidget), "released"), row = AccessTools.Field(typeof(ReorderableWidget), "released");
        static IEnumerable<MethodBase> TargetMethods() => new[] { AccessTools.Method(typeof(DragAndDropWidget), nameof(DragAndDropWidget.DragAndDropWidgetOnGUI_AfterWindowStack)), AccessTools.Method(typeof(ReorderableWidget), nameof(ReorderableWidget.ReorderableWidgetOnGUI_AfterWindowStack)) };
        static void Prefix(MethodBase __originalMethod) => Now = (bool)(__originalMethod.DeclaringType == typeof(DragAndDropWidget) ? item : row).GetValue(null)!;
        static void Finalizer() => Now = false;
    }

    /// <summary>A pawn's picture is being made. What a mod writes down while doing that is nobody's wish either.</summary>
    [HarmonyPatch]
    internal static class Painted
    {
        internal static int Now;
        static IEnumerable<MethodBase> TargetMethods() => new[] { AccessTools.Method(typeof(PawnRenderTree), nameof(PawnRenderTree.EnsureInitialized)), AccessTools.Method(typeof(PawnRenderTree), "TrySetupGraphIfNeeded") };
        [HarmonyPriority(Priority.First)] static void Prefix(out bool __state) { __state = UnityData.IsInMainThread; if (__state) Now++; }
        static void Finalizer(bool __state) { if (__state) Now--; }
    }

    /// <summary>
    /// Upkeep that a mod does whenever anything is pressed looks like a wish as well. Nobody asks for the very same thing
    /// this often, so from then on it stays here.
    /// </summary>
    static bool IsUpkeep(Order order, object? self, object?[] args)
    {
        if (order.Local) return true;
        // It can also be two or three things in turn.
        int what = HashCode.Combine(self == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(self), Codec.StableHash(args)); long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (System.Diagnostics.Stopwatch.GetElapsedTime(order.FirstAt).TotalSeconds > 3 || order.Often.Count > 200) { order.Often.Clear(); order.FirstAt = now; }
        if ((order.Often[what] = order.Often.GetValueOrDefault(what) + 1) < 60) return false;
        order.Local = true; RimCoopMod.Say($"{order.Name} runs again and again by itself and is not sent any more"); return true;
    }

    /// <summary>A menu may work on something that only this window has, such as a plan that is not decided yet.</summary>
    static bool IsDraft(object? self)
    {
        if (self == null || !self.GetType().IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false) && self is not Window) return false;
        bool any = false; var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        bool Look(object holder, int depth)
        {
            if (!seen.Add(holder)) return false;
            foreach (var field in Codec.Fields(holder.GetType()))
            {
                if (field.FieldType.IsValueType || field.GetValue(holder) is not { } value || value is Def or string or Delegate) continue;
                if (value is Window || value.GetType().IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false)) { if (depth < 3 && Look(value, depth + 1)) return true; continue; }
                if (value is not (IExposable or ILoadReferenceable or ThingComp or HediffComp or RimWorld.Planet.WorldObjectComp)) continue;
                any = true; if (value is Map or RimWorld.Planet.World or Game || Codec.CanName(value)) return true;
            }
            return false;
        }
        return !Look(self, 0) && any;
    }
}
