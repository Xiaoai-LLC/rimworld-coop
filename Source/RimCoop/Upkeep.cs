using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimCoop;

/// <summary>
/// A guest's game never ticks, and it loads into objects that are already there. Other mods count on both: they work
/// numbers out once in a while and keep them unsaved, or remember a picture until they themselves change it. Lists/upkeep.tsv
/// says for each such class what has to be thrown away, worked out again, or sent along by the host.
/// </summary>
internal static partial class Upkeep
{
    internal sealed class Rule
    {
        internal Type Type = null!; internal string When = "", Text = "";
        /// <summary>Only when one of these has become something else.</summary>
        internal FieldInfo[] Watched = Array.Empty<FieldInfo>();
        internal Action<object> Do = null!; internal int Complaints, Times;
    }
    sealed class Plan { internal bool Through; internal Rule[] Before = null!, After = null!, Now = null!, Gone = null!, Ordered = null!; internal Share[] Shares = null!; internal FieldInfo[] Own = null!; internal Told[] Told = null!; }

    static readonly List<Rule> rules = new();
    /// <summary>Components without anything to save, which are looked at when their owner is loaded.</summary>
    static readonly List<Type> through = new();
    static bool IsPart(Type type) => typeof(MapComponent).IsAssignableFrom(type) || typeof(GameComponent).IsAssignableFrom(type) || typeof(WorldComponent).IsAssignableFrom(type);
    static readonly List<Share> shares = new();
    /// <summary>What the host says in words about an object, because it is not kept in the object itself.</summary>
    sealed record Told(Type Type, string Label, Func<object, string> Say);
    static readonly List<Told> tolds = new();
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, string> heard = new();
    /// <summary>What all players choose for their own screens, although the mod keeps it with the world.</summary>
    static readonly List<(Type Type, FieldInfo Field)> owns = new();
    static readonly Dictionary<Type, Plan> plans = new();
    static readonly Harmony harmony = new("rimcoop.upkeep");
    static bool armed;
    /// <summary>For the test.</summary>
    internal static int Unknown, Runs, Failures; internal static double WorstMs; internal static string WorstWhat = "";

    internal static string Facts => Runs == 0 ? "" : $"\n  upkeep: {Runs} steps, {Failures} failed, worst {WorstMs:N1} ms ({WorstWhat}), {alive.Count} objects looked after" +
        $"\n  upkeep, never needed: {string.Join(", ", rules.Where(r => r.Times == 0).Select(r => r.When + " " + r.Text).Concat(shares.Where(s => s.Times == 0).Select(s => "share " + s.Text)))}";

    // ---- reading the list

    /// <summary>For as long as the game runs: outside of a session all of it does nothing.</summary>
    internal static void Arm()
    {
        if (armed) return;
        armed = true;
        long start = System.Diagnostics.Stopwatch.GetTimestamp(); var hooks = new HashSet<MethodBase>(); var missing = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var line in Orders.Resource("upkeep.tsv").Split('\n'))
        {
            var parts = line.TrimEnd('\r').Split('\t'); if (parts.Length < 4 || parts[0].StartsWith('#')) continue;
            if (Orders.Mods.FirstOrDefault(m => m.GetName().Name == parts[0]) is not { } home) { missing.Add(parts[0]); continue; }
            try { Read(home, parts[1], parts[2].Split(' '), parts[3], hooks); }
            catch (Exception e) { Unknown++; RimCoopMod.Say($"not found in this version of {parts[0]}: {string.Join(" ", parts.Skip(1))} ({(e.InnerException ?? e).Message})"); }
        }
        if (Orders.Mods.Count > 0) { Twins.Arm(harmony, Orders.Mods); LookOnly(); Conditions.Repairs.Arm(harmony); }
        if (rules.Count + shares.Count == 0) return;
        foreach (var method in hooks)
            try { harmony.Patch(method, new HarmonyMethod(typeof(Hook), nameof(Hook.Prefix)) { priority = Priority.First }, new HarmonyMethod(typeof(Hook), nameof(Hook.Postfix)), finalizer: new HarmonyMethod(typeof(Hook), nameof(Hook.Finalizer))); }
            catch (Exception e) { RimCoopMod.Complain($"cannot follow {method.DeclaringType}::{method.Name}: {(e.InnerException ?? e).Message}"); }
        RimCoopMod.Say($"upkeep of other mods: {rules.Count} rules, {shares.Count} values that the host sends along, {hooks.Count} places, {Unknown} for another version, {System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds:N0} ms{(missing.Count > 0 ? "; not here: " + string.Join(", ", missing) : "")}");
    }

    /// <summary>Opening the tab of a storage must not count as an order, even when its settings are made and filled only then.</summary>
    static void LookOnly()
    {
        foreach (var type in Orders.Mods.SelectMany(AccessTools.GetTypesFromAssembly).Where(t => t.IsClass && !t.ContainsGenericParameters && typeof(IStoreSettingsParent).IsAssignableFrom(t)))
            foreach (var method in AccessTools.GetDeclaredMethods(type).Where(m => m.Name.EndsWith("GetStoreSettings", StringComparison.Ordinal) && !m.IsAbstract && m.GetParameters().Length == 0))
                try { harmony.Patch(method, new HarmonyMethod(typeof(Upkeep), nameof(Hush)), finalizer: new HarmonyMethod(typeof(Upkeep), nameof(HushNoMore))); }
                catch (Exception e) { RimCoopMod.Complain($"cannot follow {type}::{method.Name}: {(e.InnerException ?? e).Message}"); }
    }
    static void Hush() { Orders.Muted++; Orders.Making++; }
    static void HushNoMore() { Orders.Muted--; Orders.Making--; }

    static void Read(Assembly home, string typeName, string[] when, string what, HashSet<MethodBase> hooks)
    {
        var type = home.GetType(typeName) ?? throw new MissingMemberException(typeName);
        void Follow()
        {
            string name = typeof(ThingComp).IsAssignableFrom(type) || typeof(WorldObjectComp).IsAssignableFrom(type) ? "PostExposeData" : typeof(HediffComp).IsAssignableFrom(type) ? "CompExposeData" : "ExposeData";
            var saves = AccessTools.Method(type, name) ?? throw new MissingMethodException(typeName, name); var owner = saves.DeclaringType!;
            if (owner.Assembly != typeof(Thing).Assembly) { hooks.Add(AccessTools.DeclaredMethod(owner, name)); return; }
            // It saves nothing of its own. The empty method of the game may be left out altogether where it is called, so whoever calls it is followed.
            if (typeof(ThingComp).IsAssignableFrom(type)) { through.Add(type); hooks.Add(AccessTools.DeclaredMethod(typeof(ThingWithComps), "ExposeData")); }
            else if (typeof(HediffComp).IsAssignableFrom(type)) { through.Add(type); hooks.Add(AccessTools.DeclaredMethod(typeof(HediffWithComps), "ExposeData")); }
            // The rules are only for this class, so all others of its kind pass quickly.
            else if (typeof(Thing).IsAssignableFrom(type)) hooks.Add(AccessTools.DeclaredMethod(owner, name));
            else if (!IsPart(type) || when[0] is not ("second" or "frame")) throw new NotSupportedException(typeName + " saves nothing");
        }
        if (when[0] == "share")
        {
            foreach (var name in what.Split(' ')) shares.Add(new Share(type, name.Split('.') is [var list, var inner] && !name.Contains("::") ? (FieldOf(home, type, list), inner) : (FieldOf(home, type, name), null)));
            Follow(); return;
        }
        if (when[0] == "recent") { shares.Add(new Share(type, (FieldOf(home, type, what), null), int.Parse(when[1]))); Follow(); return; }
        if (when[0] == "told") { tolds.Add(new Told(type, "rimcoop_" + what, (Func<object, string>)Delegate.CreateDelegate(typeof(Func<object, string>), AccessTools.Method(typeof(Upkeep), what) ?? throw new MissingMethodException(nameof(Upkeep), what)))); Follow(); return; }
        if (when[0] == "own") { foreach (var name in what.Split(' ')) owns.Add((type, FieldOf(home, type, name))); Follow(); return; }
        if (when[0] == "needs") { needs.Add((type, home.GetType(what) ?? throw new MissingMemberException(what))); return; }
        if (when[0] == "hurry") { eager.Add(new Eager { Type = type, Every = double.Parse(when[1], CultureInfo.InvariantCulture), Watched = what.Split(' ').Select(f => FieldOf(home, type, f)).ToArray() }); return; }
        if (when[0] == "goeson") { goesOn.Add(type); return; }
        if (when[0] == "acting") { var words = what.Split(' '); var field = FieldOf(home, type, words[0]); acting.Add((field, Constant(words[1], field.FieldType))); return; }
        if (when[0] == "station") { Station.Arm(type, what.Split(' ')); return; }
        if (when[0] == "alerts") { Alerts.Arm(type, what); return; }
        if (when[0] == "announce") { announced.Add((type, what)); return; }
        if (when[0] == "ensure")
        {
            // Made by the window that shows it, and needed by what goes on without it.
            var method = AccessTools.Method(type, when[1]) ?? throw new MissingMethodException(typeName, when[1]); var field = FieldOf(home, type, what);
            Ensured.Fields[method] = field; harmony.Patch(method, new HarmonyMethod(typeof(Ensured), nameof(Ensured.Prefix))); return;
        }
        if (when[0] == "skip")
        {
            var method = AccessTools.Method(type, when[1]) ?? throw new MissingMethodException(typeName, when[1]);
            Skipped.Fields[method] = what.Split(' ').Select(f => FieldOf(home, type, f)).ToArray(); harmony.Patch(method, new HarmonyMethod(typeof(Skipped), nameof(Skipped.Prefix))); return;
        }
        if (when[0] == "button") { Button(type, when[1], int.Parse(when[2]), Action(home, type, what)); return; }
        if (when[0] == "window") { windows[type] = Action(home, type, what); return; }
        if (when[0] == "fields") { Codec.ByFields.Add(type); return; }
        if (when[0] == "clock") { Codec.Clocks.Add(FieldOf(home, type, what)); return; }
        if (when[0] is "screen" or "everybody" or "hostpicks")
        {
            var words = what.Split(' ');
            var method = AccessTools.GetDeclaredMethods(type).Find(m => m.Name == words[0] && (words.Length < 2 || m.GetParameters().Length == int.Parse(words[1]))) ?? throw new MissingMethodException(typeName, what);
            if (method.GetParameters().Length > 4) throw new NotSupportedException(what);
            Shown.Methods[Shown.Key(method)] = (method, when[0] == "everybody", false);
            if (when[0] == "screen") harmony.Patch(method, new HarmonyMethod(typeof(Shown), nameof(Shown.ForOne)));
            else if (when[0] == "everybody") harmony.Patch(method, postfix: new HarmonyMethod(typeof(Shown), nameof(Shown.ForAll)));
            else harmony.Patch(method, new HarmonyMethod(typeof(Shown), nameof(Shown.Before)), new HarmonyMethod(typeof(Shown), nameof(Shown.Picking)));
            return;
        }
        if (when[0] == "asked") { harmony.Patch(AccessTools.Method(type, what) ?? throw new MissingMethodException(typeName, what), postfix: new HarmonyMethod(typeof(Upkeep), nameof(Asked))); return; }
        if (when[0] is not ("before" or "after" or "changed" or "second" or "frame" or "gone" or "ordered")) throw new FormatException(when[0]);
        rules.Add(new Rule
        {
            Type = type, When = when[0], Text = $"{type.Name} {what}", Do = Action(home, type, what),
            Watched = when is ["changed", "*"] ? Codec.Fields(type).Where(f => f.FieldType.IsPrimitive || f.FieldType.IsEnum || f.FieldType == typeof(string)).ToArray() : when.Skip(1).Select(f => FieldOf(home, type, f)).ToArray(),
        });
        if (when[0] == "ordered") ordering = true; else Follow();
    }

    static FieldInfo FieldOf(Assembly home, Type type, string name)
    {
        int colons = name.IndexOf("::", StringComparison.Ordinal); if (colons > 0) { type = home.GetType(name[..colons]) ?? throw new MissingMemberException(name); name = name[(colons + 2)..]; }
        return AccessTools.Field(type, name) ?? AccessTools.Field(type, $"<{name}>k__BackingField") ?? throw new MissingFieldException(type.Name, name);
    }

    static object? Constant(string text, Type type) => text switch
    {
        "null" => null,
        "new" => Activator.CreateInstance(type),
        _ when type.IsEnum => Enum.Parse(type, text),
        _ => Convert.ChangeType(text, type, CultureInfo.InvariantCulture),
    };

    static Action<object> Action(Assembly home, Type type, string what)
    {
        if (what.Contains("; ")) { var all = what.Split("; ").Select(one => Action(home, type, one)).ToArray(); return self => { foreach (var one in all) one(self); }; }
        var words = what.Split(' ');
        switch (words[0])
        {
            case "call":
            {
                string name = words[1]; var owner = type; int colons = name.IndexOf("::", StringComparison.Ordinal);
                if (colons > 0) { owner = home.GetType(name[..colons]) ?? throw new MissingMemberException(name); name = name[(colons + 2)..]; }
                var method = AccessTools.GetDeclaredMethods(owner).Concat(owner.GetMethods(AccessTools.all)).FirstOrDefault(m => m.Name == name && m.GetParameters().Length == words.Length - 2) ?? throw new MissingMethodException(owner.Name, name);
                var args = method.GetParameters().Select((p, i) => Constant(words[i + 2], p.ParameterType)).ToArray();
                return self => method.Invoke(method.IsStatic ? null : self, args.ToArray());
            }
            case "set": { var field = FieldOf(home, type, words[1]); var value = Constant(words[2], field.FieldType); return self => field.SetValue(field.IsStatic ? null : self, value); }
            case "clear":
            {
                var field = FieldOf(home, type, words[1]);
                return self => { switch (field.GetValue(field.IsStatic ? null : self)) { case null: break; case IDictionary map: map.Clear(); break; case IList list: list.Clear(); break; case var other: AccessTools.Method(other.GetType(), "Clear").Invoke(other, null); break; } };
            }
            case "signal": return self => ((self as ThingComp)?.parent ?? (ThingWithComps)self).BroadcastCompSignal(words[1]);
            // Whatever shows it has to be drawn anew.
            case "look": return self => Redraw(self as Thing ?? (self as ThingComp)?.parent ?? (self as HediffComp)?.Pawn ?? (self as Hediff)?.pawn);
            case "do": { var special = AccessTools.Method(typeof(Upkeep), words[1]) ?? throw new MissingMethodException(nameof(Upkeep), words[1]); return (Action<object>)Delegate.CreateDelegate(typeof(Action<object>), special); }
            default: throw new FormatException(what);
        }
    }

    static void Redraw(Thing? thing)
    {
        if (thing is Pawn pawn) pawn.Drawer?.renderer?.SetAllGraphicsDirty();
        else if (thing != null) { thing.Notify_ColorChanged(); if (thing.Spawned) thing.DirtyMapMesh(thing.Map); }
    }

    static Plan PlanOf(Type type)
    {
        if (plans.TryGetValue(type, out var plan)) return plan;
        var own = rules.Where(r => r.Type.IsAssignableFrom(type)).ToList();
        return plans[type] = new Plan
        {
            Through = through.Any(t => t.IsAssignableFrom(type)),
            Before = own.Where(r => r.When == "before").ToArray(), After = own.Where(r => r.When is "after" or "changed").ToArray(),
            Now = own.Where(r => r.When is "second" or "frame").ToArray(), Gone = own.Where(r => r.When == "gone").ToArray(), Ordered = own.Where(r => r.When == "ordered").ToArray(),
            Own = owns.Where(o => o.Type.IsAssignableFrom(type)).Select(o => o.Field).ToArray(), Shares = shares.Where(s => s.Type.IsAssignableFrom(type)).ToArray(), Told = tolds.Where(t => t.Type.IsAssignableFrom(type)).ToArray(),
        };
    }

    // ---- while something is loaded or saved

    /// <summary>This game takes over what the host has: the whole world, or a piece of it.</summary>
    static bool Taking => (Fragment.Loading && Session.IsReplica || Session.Stage == Stage.Loading) && !Fragment.Copying;
    static bool Sending => Scribe.mode == LoadSaveMode.Saving && (Fragment.Saving || ExactSnapshot.Saving);

    static class Hook
    {
        /// <summary>The method of a class calls the one of the class that it comes from. Only the outer one counts.</summary>
        static object? inside;

        internal static void Prefix(object __instance, out (object? Before, bool Mine, object?[]? Own) __state)
        {
            __state = (inside, !ReferenceEquals(inside, __instance), null); inside = __instance;
            if (!__state.Mine || Scribe.mode != LoadSaveMode.LoadingVars || !Taking) return;
            var plan = PlanOf(__instance.GetType());
            if (plan.Own.Length > 0 && Fragment.Loading) __state.Own = plan.Own.Select(f => f.GetValue(__instance)).ToArray();
            foreach (var rule in plan.Before) Run(rule, __instance);
            foreach (var rule in plan.After) if (rule.Watched.Length > 0 && Fragment.Loading) was.TryAdd((__instance, rule), TextOf(rule.Watched, __instance));
        }

        internal static void Postfix(object __instance, (object? Before, bool Mine, object?[]? Own) __state)
        {
            if (!__state.Mine) return;
            bool taking = Taking; if (!taking && !Sending) return;
            var plan = PlanOf(__instance.GetType());
            foreach (var share in plan.Shares) share.Look(__instance);
            foreach (var told in plan.Told)
            {
                string? text = Scribe.mode == LoadSaveMode.Saving ? told.Say(__instance) : null; if (Scribe.mode is not (LoadSaveMode.Saving or LoadSaveMode.LoadingVars)) continue;
                Scribe_Values.Look(ref text, told.Label); if (Scribe.mode == LoadSaveMode.LoadingVars && text != null) heard.AddOrUpdate(__instance, text);
            }
            bool loading = taking && Scribe.mode == LoadSaveMode.LoadingVars;
            if (__state.Own is { } kept) for (int i = 0; i < kept.Length; i++) plan.Own[i].SetValue(__instance, kept[i]);
            if (loading) Loaded(__instance, plan);
            if (through.Count == 0) return;
            if (__instance is ThingWithComps { comps: { } parts }) foreach (var part in parts) Silent(part, loading);
            else if (__instance is HediffWithComps { comps: { } others }) foreach (var part in others) Silent(part, loading);
        }

        /// <summary>A component that saves nothing itself.</summary>
        static void Silent(object part, bool loading)
        {
            if (PlanOf(part.GetType()) is not { Through: true } own) return;
            foreach (var share in own.Shares) share.Look(part);
            if (loading) Loaded(part, own);
        }

        static void Loaded(object one, Plan plan)
        {
            if (plan.Now.Length + plan.Gone.Length > 0) alive.Add(one);
            foreach (var rule in plan.After) if (queued.Add((one, rule))) queue.Add((one, rule));
        }

        internal static void Finalizer((object? Before, bool Mine, object?[]? Own) __state) => inside = __state.Before;
    }

    static class Ensured
    {
        internal static readonly Dictionary<MethodBase, FieldInfo> Fields = new();
        internal static void Prefix(object __instance, MethodBase __originalMethod) { if (Session.Stage != Stage.Off && Fields[__originalMethod] is var field && field.GetValue(__instance) == null) field.SetValue(__instance, Activator.CreateInstance(field.FieldType)); }
    }

    /// <summary>What happens on a screen, in the middle of what the host's game does.</summary>
    internal static class Shown
    {
        /// <summary>Applying: it belongs to the changes of the host. Closing: what the window does when it closes has happened on the host already.</summary>
        internal static readonly Dictionary<string, (MethodInfo Method, bool Applying, bool Closing)> Methods = new();
        internal static string Key(MethodBase method) => $"{method.DeclaringType!.FullName}::{method.Name}/{method.GetParameters().Length}";
        internal static void Tell(Guest? to, MethodBase method, object? self, object?[] args)
        {
            var all = new object?[4]; args.CopyTo(all, 0);
            Screens.Tell(to, "OfMod", Key(method), self, all[0], all[1], all[2], all[3]);
        }
        /// <summary>For whoever has given the order.</summary>
        internal static bool ForOne(MethodBase __originalMethod, object? __instance, object?[] __args)
        {
            if (Session.Stage != Stage.HostPlaying || Screens.Target is not { } who) return true;
            Tell(who, __originalMethod, __instance, __args); return false;
        }
        internal static void ForAll(MethodBase __originalMethod, object? __instance, object?[] __args) { if (Session.Stage == Stage.HostPlaying) Tell(null, __originalMethod, __instance, __args); }
        internal static void Before(out object? __state) => __state = Find.Targeter.action;
        /// <summary>The target can only be picked where the game runs. The others should know why time stands still.</summary>
        internal static void Picking(object? __state) { if (Session.Stage == Stage.HostPlaying && Find.Targeter.IsTargeting && !ReferenceEquals(Find.Targeter.action, __state)) Screens.Tell(null, "Notice", "RimCoop.HostDecides"); }

        /// <summary>On the guest.</summary>
        internal static void Run(string key, object? self, object?[] args)
        {
            if (!Methods.TryGetValue(key, out var known) || !known.Method.IsStatic && self == null) return;
            bool before = Orders.Applying; if (known.Applying) Orders.Applying = true; if (known.Closing) Orders.Muted++;
            try { known.Method.Invoke(self, args[..known.Method.GetParameters().Length]); } finally { Orders.Applying = before; if (known.Closing) Orders.Muted--; }
        }
    }

    static class Skipped
    {
        internal static readonly Dictionary<MethodBase, FieldInfo[]> Fields = new();
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, string> done = new();
        internal static bool Prefix(object __instance, MethodBase __originalMethod)
        {
            if (Session.Stage == Stage.Off) return true;
            string now = string.Join("|", Fields[__originalMethod].Select(f => Text(f.GetValue(__instance))));
            if (Fragment.Loading && Session.IsReplica && done.TryGetValue(__instance, out var last) && last == now) return false;
            done.AddOrUpdate(__instance, now); return true;
        }
    }

    // ---- afterwards, and from time to time

    static readonly Dictionary<(object, Rule), string> was = new(); static readonly HashSet<(object, Rule)> queued = new(); static readonly List<(object Of, Rule Rule)> queue = new();
    static readonly Dictionary<Type, Action<object>> windows = new();
    static readonly HashSet<object> alive = new(ReferenceEqualityComparer.Instance);
    static readonly Dictionary<(object, Rule), int> failed = new();
    static float nextSecond;

    internal static void Reset()
    {
        was.Clear(); queued.Clear(); queue.Clear(); alive.Clear(); failed.Clear(); Share.Reset(); nextSecond = 0;
        foreach (var rule in rules) rule.Complaints = 0;
        foreach (var one in eager) one.Seen.Clear();
        Station.Reset(); Alerts.Reset(); ForgetPictures();
    }

    /// <summary>In a guest's game, after the messages of the host.</summary>
    internal static void Frame()
    {
        if (rules.Count + windows.Count == 0) return;
        // What is gone lets go first: when its owner has been loaded again, something new of the same kind stands in its place, and what that one sets has to stay.
        alive.RemoveWhere(LetGo);
        if (queue.Count > 0)
        {
            var all = queue.ToArray(); queue.Clear(); queued.Clear();
            foreach (var (of, rule) in all)
            {
                // Its owner has been loaded twice since, and the second time without it.
                if (of is Hediff or HediffComp && IsGone(of)) continue;
                if (rule.Watched.Length == 0 || !was.TryGetValue((of, rule), out var before) || before != TextOf(rule.Watched, of)) Run(rule, of);
            }
            was.Clear();
        }
        bool second = Time.realtimeSinceStartup >= nextSecond; if (second) nextSecond = Time.realtimeSinceStartup + 1;
        if (second && windows.Count > 0)
            foreach (var window in Find.WindowStack.Windows.Where(w => windows.ContainsKey(w.GetType())).ToList())
                try { windows[window.GetType()](window); } catch (Exception e) { Failures++; RimCoopMod.Complain($"{window.GetType().Name} cannot be renewed: {(e as TargetInvocationException)?.InnerException ?? e}"); }
        if (second)
        {
            foreach (var part in Current.Game.components) if (PlanOf(part.GetType()).Now.Length > 0) alive.Add(part);
            foreach (var part in Find.World.components) if (PlanOf(part.GetType()).Now.Length > 0) alive.Add(part);
            foreach (var map in Find.Maps) foreach (var part in map.components) if (PlanOf(part.GetType()).Now.Length > 0) alive.Add(part);
        }
        foreach (var one in alive) foreach (var rule in PlanOf(one.GetType()).Now) if (second || rule.When == "frame") if (IsOnMap(one)) Run(rule, one);
    }

    static Thing? ThingOf(object one) => one as Thing ?? (one as ThingComp)?.parent ?? (one as HediffComp)?.Pawn ?? (one as Hediff)?.pawn;
    /// <summary>What comes back later is loaded again then.</summary>
    static bool IsGone(object one) => one switch
    {
        MapComponent { map: var map } => !Find.Maps.Contains(map),
        Hediff hediff => hediff.pawn is not { health: { } health } who || IsGone(who) || !health.hediffSet.hediffs.Contains(hediff),
        HediffComp { parent: var hediff } => hediff == null || IsGone(hediff),
        _ => ThingOf(one) is { } thing && (thing.Destroyed || !thing.Spawned && thing.ParentHolder == null),
    };
    static bool LetGo(object one) { if (!IsGone(one)) return false; foreach (var rule in PlanOf(one.GetType()).Gone) Run(rule, one); return true; }
    static bool IsOnMap(object one) => ThingOf(one) is not { } thing || thing.Spawned || thing is Apparel { Wearer.Spawned: true };

    static void Run(Rule rule, object of)
    {
        // One odd object must not cost all the others their upkeep.
        int times = failed.Count > 0 ? failed.GetValueOrDefault((of, rule)) : 0; if (times > 5) return;
        long start = System.Diagnostics.Stopwatch.GetTimestamp(); Runs++; rule.Times++;
        try { rule.Do(of); }
        catch (Exception e) { failed[(of, rule)] = times + 1; Failures++; if (rule.Complaints++ < 5) RimCoopMod.Complain($"upkeep of {rule.Text} failed: {(e as TargetInvocationException)?.InnerException ?? e}"); }
        double ms = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds; if (ms > WorstMs) (WorstMs, WorstWhat) = (ms, rule.Text);
    }

    static string TextOf(FieldInfo[] watched, object of) => string.Join("|", watched.Select(f => Text(f.GetValue(f.IsStatic ? null : of))));
    static string Text(object? value) => value switch
    {
        null => "-", string text => text, Def def => def.defName, Thing thing => thing.ThingID, DictionaryEntry pair => Text(pair.Key) + "=" + Text(pair.Value),
        IDictionary map => string.Join(",", map.Keys.Cast<object?>().Select(k => Text(k) + "=" + Text(map[k!]))), IEnumerable all => string.Join(",", all.Cast<object?>().Select(Text)),
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture), _ => value.ToString() ?? "",
    };

    // ---- values that are not saved but shown

    // ---- on the host

    /// <summary>What flies looks wrong when it is only sent whenever its turn comes.</summary>
    sealed class Eager { internal Type Type = null!; internal double Every; internal FieldInfo[] Watched = null!; internal List<ThingDef>? Defs; internal readonly Dictionary<int, (string Text, long At)> Seen = new(); }
    static readonly List<Eager> eager = new();
    /// <summary>These name objects that a component of the game keeps.</summary>
    static readonly List<(Type Type, Type Component)> needs = new();

    /// <summary>Before the changes of a frame are collected.</summary>
    internal static void HostFrame()
    {
        if (eager.Count == 0) return;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (var one in eager)
        {
            one.Defs ??= DefDatabase<ThingDef>.AllDefsListForReading.Where(d => d.thingClass != null && one.Type.IsAssignableFrom(d.thingClass)).ToList();
            foreach (var map in Find.Maps)
                foreach (var def in one.Defs)
                    foreach (var thing in map.listerThings.ThingsOfDef(def))
                    {
                        if (one.Seen.TryGetValue(thing.thingIDNumber, out var seen) && System.Diagnostics.Stopwatch.GetElapsedTime(seen.At, now).TotalSeconds < one.Every) continue;
                        string text = TextOf(one.Watched, thing); if (text == seen.Text) continue;
                        one.Seen[thing.thingIDNumber] = (text, now); if (seen.Text != null) ThingSync.Hurry(new[] { thing }, settling: false);
                    }
        }
    }

    /// <summary>The guest could not find what a new thing names, and would keep it without. What the component says about that thing can only be understood afterwards, so it goes out twice.</summary>
    internal static void SendFirst(Net net, List<Thing> arrivals, List<Thing> details)
    {
        foreach (var (type, component) in needs)
        {
            bool comes = arrivals.Exists(t => Has(t, type)); if (!comes && !details.Exists(t => Has(t, type))) continue;
            PartSync.SendNow(net, component, again: comes);
        }
    }
    static bool Has(Thing thing, Type type) => type.IsInstanceOfType(thing) || thing is ThingWithComps { comps: { } parts } && parts.Exists(type.IsInstanceOfType) ||
        typeof(HediffComp).IsAssignableFrom(type) && thing is Pawn { health: { } health } && health.hediffSet.hediffs.Exists(h => h is HediffWithComps { comps: { } own } && own.Exists(type.IsInstanceOfType));

    static bool ordering;
    /// <summary>An order only says what has been chosen. What the guest's window does besides when it is closed would be missing here.</summary>
    internal static List<(object Of, Rule Rule, string Before)>? BeforeOrder(object? self)
    {
        if (!ordering || self == null) return null;
        List<(object, Rule, string)>? all = null;
        void Look(object? one) { if (one != null) foreach (var rule in PlanOf(one.GetType()).Ordered) (all ??= new()).Add((one, rule, TextOf(rule.Watched, one))); }
        // Often it is a piece of a method that remembers what it is about.
        if (self.GetType().Name.StartsWith('<')) foreach (var field in Codec.Fields(self.GetType())) { if (!field.FieldType.IsValueType) Look(field.GetValue(self)); } else Look(self);
        return all;
    }
    internal static void AfterOrder(List<(object Of, Rule Rule, string Before)>? all) { if (all != null) foreach (var (of, rule, before) in all) if (TextOf(rule.Watched, of) != before) Run(rule, of); }

    /// <summary>Windows that stop time on the host's screen, and what the others are told then.</summary>
    static readonly List<(Type Type, string Key)> announced = new();
    internal static void Announce(Window window) { foreach (var (type, key) in announced) if (type.IsInstanceOfType(window)) Screens.Tell(null, "Notice", key); }

    /// <summary>Switches of mods that are set for as long as the host does something for a guest.</summary>
    static readonly List<(FieldInfo Field, object? Value)> acting = new();
    internal static object?[] Act() { if (acting.Count == 0) return Array.Empty<object?>(); var before = acting.Select(a => a.Field.GetValue(null)).ToArray(); foreach (var (field, value) in acting) field.SetValue(null, value); return before; }
    internal static void ActNoMore(object?[] before) { for (int i = 0; i < before.Length; i++) acting[i].Field.SetValue(null, before[i]); }

    /// <summary>Classes that finish what a guest has ordered after a loading screen, and need to know for whom.</summary>
    static readonly HashSet<Type> goesOn = new();
    internal static bool GoesOn(Delegate what)
    {
        if (goesOn.Count == 0) return false;
        for (var type = what.Method.DeclaringType; type != null; type = type.DeclaringType) if (goesOn.Contains(type)) return true;
        return false;
    }

    /// <summary>A window that is open for as long as a colonist works at something. It belongs to whoever has sent that colonist.</summary>
    static class Station
    {
        static readonly Dictionary<Thing, (int Job, Guest Who)> open = new();
        internal static void Reset() => open.Clear();
        internal static void Arm(Type type, string[] names)
        {
            var opening = AccessTools.Method(type, names[0], new[] { typeof(Pawn) }) ?? throw new MissingMethodException(type.Name, names[0]); var closing = AccessTools.Method(type, names[1], Type.EmptyTypes) ?? throw new MissingMethodException(type.Name, names[1]);
            Shown.Methods[Shown.Key(opening)] = (opening, false, false); Shown.Methods[Shown.Key(closing)] = (closing, false, true);
            harmony.Patch(opening, new HarmonyMethod(typeof(Station), nameof(Open))); harmony.Patch(closing, new HarmonyMethod(typeof(Station), nameof(Close)));
        }
        /// <summary>It is asked for in every tick until it is open, and here it never is.</summary>
        static bool Open(MethodBase __originalMethod, Thing __instance, object?[] __args)
        {
            if (Session.Stage != Stage.HostPlaying || __args[0] is not Pawn { CurJob: { } job } || RemoteOpen.OrderedBy(job) is not { } who) return true;
            if (open.TryGetValue(__instance, out var known) && known.Job == job.loadID && known.Who == who) return false;
            open[__instance] = (job.loadID, who); Shown.Tell(who, __originalMethod, __instance, __args); return false;
        }
        static void Close(MethodBase __originalMethod, Thing __instance) { if (Session.Stage == Stage.HostPlaying && open.Remove(__instance, out var known) && Session.IsHere(known.Who)) Shown.Tell(known.Who, __originalMethod, __instance, Array.Empty<object?>()); }
    }

    sealed class Share
    {
        internal readonly Type Type; readonly FieldInfo field; readonly string? inner; readonly string label; readonly Looker look; readonly bool linked;
        /// <summary>For a moment that only has to be recent: how many ticks ago it may be.</summary>
        readonly int limit;
        internal int Times; internal string Text => $"{Type.Name} {this.field.Name}{(inner == null ? "" : "." + inner)}";
        delegate void Looker(ref object? value, string label);
        static readonly HashSet<(object, Share)> waiting = new();
        /// <summary>The class may work the value out by itself in its last step of loading.</summary>
        static readonly Dictionary<(object, Share), object?> read = new();
        static readonly Dictionary<(object, Share), (object Keys, object Values)> halves = new();
        static object of = null!; static Share self = null!;

        internal static void Reset() { waiting.Clear(); halves.Clear(); read.Clear(); of = null!; }

        internal Share(Type type, (FieldInfo Field, string? Inner) what, int limit = 0)
        {
            Type = type; field = what.Field; inner = what.Inner; this.limit = limit; var kind = field.FieldType;
            string plain = field.Name.Replace("<", "").Replace(">k__BackingField", "");
            // Numbers whose name has "ticks" in it are taken for counters, see Counters. The moment something happened is not one.
            if (plain.StartsWith("last", StringComparison.OrdinalIgnoreCase)) plain = plain.Replace("icks", "ick");
            label = $"rimcoop_{type.Name}_{plain}{(inner == null ? "" : "_" + inner)}";
            string name; Type[] args = { kind };
            if (inner != null)
            {
                if (!typeof(IList).IsAssignableFrom(kind)) throw new NotSupportedException(field.Name + " is no list");
                name = nameof(Inner); args = new[] { FieldOf(type.Assembly, kind.GetGenericArguments()[0], inner).FieldType }; linked = true;
            }
            else if (limit > 0) { if (kind != typeof(int)) throw new NotSupportedException(field.Name + " is a " + kind); name = nameof(Recent); args = Type.EmptyTypes; }
            else if (kind == typeof(Rot4)) { name = nameof(Turned); args = Type.EmptyTypes; }
            else if (kind == typeof(float)) { name = nameof(Rounded); args = Type.EmptyTypes; }
            else if (kind == typeof(LocalTargetInfo)) { name = nameof(Target); args = Type.EmptyTypes; linked = true; }
            else if (typeof(Def).IsAssignableFrom(kind)) name = nameof(Named);
            else if (typeof(ILoadReferenceable).IsAssignableFrom(kind)) { name = nameof(Linked); linked = true; }
            else if (kind.IsGenericType && kind.GetGenericTypeDefinition() == typeof(Dictionary<,>) && typeof(ILoadReferenceable).IsAssignableFrom(kind.GetGenericArguments()[0]) && IsPlain(kind.GetGenericArguments()[1])) { name = nameof(Counted); args = kind.GetGenericArguments(); linked = true; }
            else if (IsPlain(kind)) name = nameof(Plain);
            else throw new NotSupportedException(field.Name + " is a " + kind);
            var method = AccessTools.Method(typeof(Share), name); look = (Looker)Delegate.CreateDelegate(typeof(Looker), args.Length == 0 ? method : method.MakeGenericMethod(args));
        }
        static bool IsPlain(Type type) => type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(Vector3) || type == typeof(IntVec3) || type == typeof(Color);

        /// <summary>A thing can have several components of one class, and all of them write into the same place.</summary>
        int NumberOf(object owner)
        {
            int number = 0;
            IEnumerable? all = owner switch { ThingComp { parent.comps: var own } => own, HediffComp { parent: HediffWithComps { comps: var own } } => own, WorldObjectComp { parent.comps: var own } => own, _ => null };
            if (all != null) foreach (var one in all) { if (ReferenceEquals(one, owner)) break; if (Type.IsInstanceOfType(one)) number++; }
            return number;
        }

        internal void Look(object owner)
        {
            var key = (owner, this); int number = NumberOf(owner); string name = number == 0 ? label : label + "_" + number; var target = field.IsStatic ? null : owner;
            switch (Scribe.mode)
            {
                case LoadSaveMode.Saving: break;
                // Without it the value stays as it is.
                case LoadSaveMode.LoadingVars: if (Scribe.loader.curXmlParent?[name] == null) return; Times++; if (linked) waiting.Add(key); break;
                case LoadSaveMode.PostLoadInit when !linked: if (read.Remove(key, out var again)) field.SetValue(target, again); return;
                default: if (!linked || !waiting.Contains(key)) return; if (Scribe.mode == LoadSaveMode.PostLoadInit) waiting.Remove(key); break;
            }
            of = owner; self = this;
            var value = field.GetValue(target);
            look(ref value, name);
            if (Scribe.mode == LoadSaveMode.Saving) return;
            if (inner == null) field.SetValue(target, value);
            if (Scribe.mode == LoadSaveMode.LoadingVars && !linked) read[key] = value;
        }

        static void Plain<T>(ref object? value, string label) { var v = (T?)value; Scribe_Values.Look(ref v, label, default, forceSave: true); value = v; }
        /// <summary>Nobody sees the fourth digit, and it would have the host send the whole thing again all the time.</summary>
        static void Rounded(ref object? value, string label)
        {
            float v = (float)value!; if (Scribe.mode == LoadSaveMode.Saving && v != 0 && float.IsFinite(v)) v = float.Parse(v.ToString("G3", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            Scribe_Values.Look(ref v, label, default, forceSave: true); value = v;
        }
        /// <summary>The game reads a direction that is none as north.</summary>
        static void Turned(ref object? value, string label) { int v = ((Rot4)value!).rotInt; Scribe_Values.Look(ref v, label, default, forceSave: true); value = new Rot4 { rotInt = (byte)v }; }
        /// <summary>The guest is told whether it still counts, and gets a moment that always does or never.</summary>
        static void Recent(ref object? value, string label)
        {
            bool v = Scribe.mode == LoadSaveMode.Saving && Find.TickManager.TicksGame - (long)(int)value! < self.limit;
            Scribe_Values.Look(ref v, label, default, forceSave: true); value = v ? int.MaxValue / 2 : -100000;
        }
        /// <summary>One value out of each object in a list. They are the same ones in the same order in both games.</summary>
        static void Inner<T>(ref object? value, string label) where T : ILoadReferenceable
        {
            var all = ((IList?)value)?.Cast<object>().ToList() ?? new(); var place = all.Count == 0 ? null : AccessTools.Field(all[0].GetType(), self.inner); var key = (of, self);
            List<T?>? held = Scribe.mode == LoadSaveMode.Saving ? all.Select(one => place!.GetValue(one) is T found && found is not Thing { Destroyed: true } ? found : default).ToList() : halves.TryGetValue(key, out var kept) ? (List<T?>)kept.Keys : null;
            Scribe_Collections.Look(ref held, label, LookMode.Reference);
            if (Scribe.mode == LoadSaveMode.Saving) return;
            if (Scribe.mode != LoadSaveMode.PostLoadInit) { if (held != null) halves[key] = (held, held); return; }
            halves.Remove(key); if (held != null) for (int i = 0; i < all.Count && i < held.Count; i++) place!.SetValue(all[i], held[i]);
        }
        static void Named<T>(ref object? value, string label) where T : Def, new() { var v = (T?)value; Scribe_Defs.Look(ref v, label); value = v; }
        static void Linked<T>(ref object? value, string label) where T : ILoadReferenceable { var v = (T?)value; if (Scribe.mode == LoadSaveMode.Saving && v is Thing { Destroyed: true }) v = default; Scribe_References.Look(ref v, label); value = v; }
        /// <summary>That there is no target any more has to be said as well.</summary>
        static void Target(ref object? value, string label) { var v = (LocalTargetInfo)value!; if (Scribe.mode == LoadSaveMode.Saving && v.Thing is { Destroyed: true }) v = LocalTargetInfo.Invalid; Scribe_TargetInfo.Look(ref v, false, label); value = v; }
        static void Counted<K, V>(ref object? value, string label) where K : ILoadReferenceable
        {
            var key = (of, self); var map = (Dictionary<K, V>?)value;
            if (Scribe.mode == LoadSaveMode.Saving) map = map?.Where(p => p.Key is not Thing { Destroyed: true }).ToDictionary(p => p.Key, p => p.Value);
            var (keys, values) = halves.TryGetValue(key, out var both) ? ((List<K>)both.Keys, (List<V>)both.Values) : (new List<K>(), new List<V>());
            Scribe_Collections.Look(ref map, label, LookMode.Reference, LookMode.Value, ref keys, ref values);
            if (Scribe.mode is LoadSaveMode.Saving or LoadSaveMode.PostLoadInit) halves.Remove(key); else halves[key] = (keys, values);
            value = map ?? new Dictionary<K, V>();
        }
    }
}
