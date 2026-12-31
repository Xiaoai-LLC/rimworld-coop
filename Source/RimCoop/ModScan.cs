using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace RimCoop;

/// <summary>
/// Other mods have buttons, menus and windows of their own. This reads their compiled code and finds the
/// steps in it that change what a save contains, so that a guest sends them to the host instead of doing
/// them. Both games read the same files and come to the same list. Lists/mods.tsv has the last word.
/// </summary>
internal sealed class ModScan
{
    /// <summary>What the scan found out about one method.</summary>
    internal sealed record Found(MethodBase Method, Orders.Kind Kind, string Why);

    internal readonly List<Found> Orders = new();
    /// <summary>Interface code that sets a value of the world itself.</summary>
    internal readonly List<(MethodBase Method, FieldInfo Field)> Stores = new();
    /// <summary>Interface code that calls something of the game's rules which the game's own interface never calls.</summary>
    internal readonly List<(MethodBase Method, MethodInfo Rule, bool Used)> Rules = new();
    /// <summary>What the interface of this player remembers outside of the world and a step to be sent looks at, such as "the pawn whose tab was opened last".</summary>
    internal readonly Dictionary<MethodBase, FieldInfo[]> Statics = new();
    /// <summary>For whoever checks the result: kind, method, reason, where it was met. </summary>
    internal readonly List<string[]> Report = new();
    internal double Ms;
    internal int Methods;

    // ---- one method

    [Flags] enum Trait : short { None = 0, Draws = 1, Shows = 2, Asks = 4, Saves = 8, OwnWindow = 16, Static = 32 }

    /// <param name="Closed">For a method of a generic class: the one that is really called.</param>
    readonly record struct Call(int To, MethodBase? Game, bool Virtual, bool Click, bool Used, bool Input, MethodBase? Closed = null);
    readonly record struct Write(FieldInfo Field, bool Saved, bool Collection, bool Click);

    sealed class Node
    {
        internal MethodBase Method = null!; internal Type Owner = null!; internal int Home;
        internal Trait Traits; internal Call[] Calls = Array.Empty<Call>(); internal Write[] Writes = Array.Empty<Write>();
        internal (int Target, string To)[] Made = Array.Empty<(int, string)>();
        internal FieldInfo[] Reads = Array.Empty<FieldInfo>(), Sets = Array.Empty<FieldInfo>();
        /// <summary>Calls to the nearest change of a saved value, or of one that no save has. Minus one: there is none.</summary>
        internal int Far = -1, Loose = -1; internal string Why = "", LooseWhy = "";

    }

    // ---- the files

    sealed class File
    {
        internal Module Module = null!; internal int First; internal bool Game;
        internal readonly ConcurrentDictionary<int, MemberInfo?> Members = new();
    }

    readonly List<Type> contracts = new();
    readonly List<File> files = new(); readonly Dictionary<Module, File> byModule = new();
    Node?[] nodes = Array.Empty<Node?>();
    readonly HashSet<MethodBase> orders; readonly Assembly game = typeof(Thing).Assembly;

    ModScan(HashSet<MethodBase> orders) => this.orders = orders;

    static readonly OpCode[] one = new OpCode[256], two = new OpCode[256];
    static ModScan()
    {
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            if (field.GetValue(null) is OpCode code) { if (code.Size == 1) one[code.Value & 0xff] = code; else two[code.Value & 0xff] = code; }
    }

    const BindingFlags Every = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    /// <param name="mods">The assemblies of the other mods, in the order in which the game loaded them.</param>
    /// <param name="orders">Methods of the game that are sent already.</param>
    internal static ModScan Run(IReadOnlyList<Assembly> mods, IEnumerable<MethodBase> orders)
    {
        long start = Stopwatch.GetTimestamp(); var scan = new ModScan(orders.ToHashSet());
        if (mods.Count > 0) scan.Do(mods);
        scan.Ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        return scan;
    }

    /// <summary>Only what was written for the game. Libraries that mods bring along know nothing of it.</summary>
    internal static bool Concerns(Assembly assembly) => assembly != typeof(ModScan).Assembly && assembly.GetName().Name is { } name && name is not ("0MultiplayerAPI" or "MultiplayerAPI" or "0Harmony" or "HarmonyMod") &&
        assembly.GetReferencedAssemblies().Any(a => a.Name == typeof(Thing).Assembly.GetName().Name);

    void Do(IReadOnlyList<Assembly> mods)
    {
        var all = new List<(MethodBase Method, File File)>(); int next = 0;
        foreach (var assembly in mods.Where(Concerns).Prepend(game))
        {
            var file = new File { Module = assembly.ManifestModule, First = next, Game = assembly == game }; int last = 0;
            Type[] types; try { types = assembly.GetTypes(); } catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray()!; }
            foreach (var type in types)
            {
                // They have no code, but numbers like all others.
                if (type.IsInterface) { try { foreach (var method in type.GetMethods(Every)) last = Math.Max(last, method.MetadataToken & 0xffffff); } catch { } if (!file.Game) contracts.Add(type); continue; }
                MethodBase[] own; try { own = type.GetMethods(Every).Cast<MethodBase>().Concat(type.GetConstructors(Every)).ToArray(); } catch { continue; }
                foreach (var method in own) { all.Add((method, file)); last = Math.Max(last, method.MetadataToken & 0xffffff); }
            }
            files.Add(file); byModule[file.Module] = file; next += last + 1;
        }
        nodes = new Node?[next]; Methods = all.Count;
        FindSettings(all.Where(m => !m.File.Game).Select(m => m.Method.DeclaringType!).Distinct());
        var parts = Partitioner.Create(0, all.Count, 512); var threads = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 8) };
        // Which values are saved has to be known before anything can be said to change one.
        Parallel.ForEach(parts, threads, range => { for (int i = range.Item1; i < range.Item2; i++) FindSaved(all[i].Method, all[i].File); });
        Parallel.ForEach(parts, threads, range =>
        {
            for (int i = range.Item1; i < range.Item2; i++)
                if (Read(all[i].Method, all[i].File) is { } node) nodes[all[i].File.First + (all[i].Method.MetadataToken & 0xffffff)] = node;
        });
        FindOverrides(all); FindInput(); FindFar(); Decide();
    }

    // ---- reading the code

    struct Step { internal OpCode Code; internal int At, Operand; }

    static Step[]? Steps(byte[] il)
    {
        var steps = new List<Step>(il.Length / 2);
        for (int at = 0; at < il.Length;)
        {
            var step = new Step { At = at }; byte first = il[at++];
            step.Code = first == 0xfe && at < il.Length ? two[il[at++]] : one[first];
            switch (step.Code.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget: step.Operand = at + 1 + (sbyte)il[at]; at += 1; break;
                case OperandType.ShortInlineI or OperandType.ShortInlineVar: step.Operand = il[at]; at += 1; break;
                case OperandType.InlineVar: step.Operand = BitConverter.ToUInt16(il, at); at += 2; break;
                case OperandType.InlineI8 or OperandType.InlineR: at += 8; break;
                case OperandType.InlineSwitch: { int n = BitConverter.ToInt32(il, at); step.Operand = n; at += 4 + 4 * n; break; }
                case OperandType.InlineBrTarget: step.Operand = at + 4 + BitConverter.ToInt32(il, at); at += 4; break;
                default: step.Operand = BitConverter.ToInt32(il, at); at += 4; break;
            }
            steps.Add(step);
        }
        return steps.ToArray();
    }

    static byte[]? Body(MethodBase method) { try { return method.GetMethodBody()?.GetILAsByteArray(); } catch { return null; } }

    static MemberInfo? Member(File file, MethodBase inside, int token) => file.Members.TryGetValue(token, out var known) ? known : file.Members[token] = Resolve(file, inside, token);
    static MemberInfo? Resolve(File file, MethodBase inside, int token)
    {
        try
        {
            var type = inside.DeclaringType;
            return file.Module.ResolveMember(token, type is { IsGenericType: true } ? type.GetGenericArguments() : null, inside.IsGenericMethod ? inside.GetGenericArguments() : null);
        }
        catch { return null; }
    }

    int Number(MethodBase method) => byModule.TryGetValue(method.Module, out var file) && (method.MetadataToken >> 24) == 6 ? file.First + (method.MetadataToken & 0xffffff) : -1;

    static bool IsScribe(MemberInfo? member) => member is MethodBase { DeclaringType: { } type } && type.Namespace == "Verse" && type.Name.StartsWith("Scribe_", StringComparison.Ordinal);

    readonly ConcurrentDictionary<(Module, int), byte> saved = new();
    void FindSaved(MethodBase method, File file)
    {
        if (!method.Name.Contains("Expose") && !method.Name.Contains("Scribe") && !method.Name.Contains("Save") && !method.Name.Contains("Look") && method.Name != "SharedSettings" && file.Game) return;
        if (Body(method) is not { } il) return;
        var steps = Steps(il)!; bool any = false;
        foreach (var step in steps) if (step.Code.OperandType == OperandType.InlineMethod && IsScribe(Member(file, method, step.Operand))) { any = true; break; }
        // The camera and the like are kept in a save, and still belong to one player's screen.
        if (!any || typeof(UnityEngine.Object).IsAssignableFrom(Outer(method.DeclaringType!)) || typeof(ModSettings).IsAssignableFrom(Outer(method.DeclaringType!)) || settings.Contains(Outer(method.DeclaringType!))) return;
        foreach (var step in steps)
            if ((step.Code == OpCodes.Ldflda || step.Code == OpCodes.Ldsflda) && Member(file, method, step.Operand) is FieldInfo field) saved[(field.Module, field.MetadataToken)] = 1;
    }
    /// <summary>What only the settings of a mod are made of. Each player has their own.</summary>
    readonly HashSet<Type> settings = new();
    void FindSettings(IEnumerable<Type> types)
    {
        var uses = new Dictionary<Type, HashSet<Type>>();
        static IEnumerable<Type> In(Type type) => type.HasElementType ? In(type.GetElementType()!) : type.IsGenericType ? type.GetGenericArguments().SelectMany(In).Append(type.GetGenericTypeDefinition()) : new[] { type };
        HashSet<Type> Of(Type type)
        {
            if (uses.TryGetValue(type, out var known)) return known;
            try { return uses[type] = type.GetFields(Every).SelectMany(f => In(f.FieldType)).Where(t => t != type && t.IsClass && t.Module == type.Module).ToHashSet(); } catch { return uses[type] = new(); }
        }
        HashSet<Type> From(IEnumerable<Type> roots, HashSet<Type>? without = null)
        {
            var all = new HashSet<Type>(); var queue = new Queue<Type>(roots);
            while (queue.Count > 0) foreach (var next in Of(queue.Dequeue())) if (without?.Contains(next) != true && all.Add(next)) queue.Enqueue(next);
            return all;
        }
        var mine = types.ToList(); var theirs = From(mine.Where(t => typeof(ModSettings).IsAssignableFrom(t)));
        // What the world uses as well is not only a setting.
        var world = From(mine.Where(t => IsState(t) && !theirs.Contains(t)), theirs.Where(t => typeof(ModSettings).IsAssignableFrom(t)).ToHashSet());
        settings.UnionWith(theirs.Where(t => !world.Contains(t)));
    }
    bool IsSaved(FieldInfo field) => saved.ContainsKey((field.Module, field.MetadataToken));

    static readonly HashSet<string> mutators = new() { "Add", "Remove", "Clear", "set_Item", "Insert", "RemoveAt", "RemoveAll", "RemoveWhere", "AddRange", "RemoveRange", "Enqueue", "Dequeue", "Push", "Pop", "TryAdd", "UnionWith", "ExceptWith", "AddDistinct", "Reverse", "Sort", "SetOrAdd", "Swap", "Move", "SetValues", "Increment" };

    static bool Generated(Type type) => type.Name.StartsWith('<') || type.Name.Contains("DisplayClass");
    static Type Outer(Type type) { while (type.DeclaringType != null && Generated(type)) type = type.DeclaringType; return type; }

    static readonly Type[] interfaceTypes = { typeof(Window), typeof(InspectTabBase), typeof(PawnColumnWorker), typeof(Gizmo), typeof(MainButtonWorker), typeof(Alert), typeof(FloatMenuOptionProvider), typeof(FloatMenuOption), typeof(PawnTable), typeof(Listing), typeof(DiaOption), typeof(DiaNode), typeof(ModSettings), typeof(Mod),
        // What somebody is still putting together. Only the finished deal is a wish.
        typeof(Transferable), typeof(TradeDeal), typeof(TradeSession) };
    static readonly ConcurrentDictionary<Type, bool> isInterface = new(), isState = new();
    /// <summary>Belongs to one player's screen.</summary>
    static bool IsInterface(Type type) => isInterface.GetOrAdd(type, t => { for (var o = t; o != null; o = o.DeclaringType) if (interfaceTypes.Any(i => i.IsAssignableFrom(o))) return true; return false; });
    /// <summary>Belongs to the world, saved or not.</summary>
    static bool IsState(Type type) => isState.GetOrAdd(type, t => t.IsClass && !Generated(t) && !IsInterface(t) && !typeof(Def).IsAssignableFrom(t) &&
        (typeof(IExposable).IsAssignableFrom(t) || typeof(ILoadReferenceable).IsAssignableFrom(t) || typeof(ThingComp).IsAssignableFrom(t) || typeof(HediffComp).IsAssignableFrom(t) || typeof(AbilityComp).IsAssignableFrom(t) || typeof(WorldObjectComp).IsAssignableFrom(t) || typeof(Verb).IsAssignableFrom(t)));

    static readonly HashSet<string> drawing = new() { "Widgets", "WidgetRow", "Listing_Standard", "Listing", "GUI", "GUILayout", "Text", "TooltipHandler", "GenUI", "GenMapUI", "DevGUI" };

    /// <summary>Something is asked of the player: was it pressed?</summary>
    static bool IsInput(MethodBase method)
    {
        string type = method.DeclaringType?.Name ?? "", name = method.Name;
        if (method is not MethodInfo info) return false;
        if (info.ReturnType == typeof(bool)) return type is "Widgets" or "WidgetRow" or "Listing_Standard" or "GUI" or "GUILayout" or "DevGUI" && (name.Contains("Button") || name is "Toggle" or "SelectableDef" or "ClickedInsideRect") || type == "KeyBindingDef" || type == "Input" || type == "Mouse" && name == "IsOver" || type == "KeyPrefs" || type is "WidgetsWork" ||
            type.StartsWith("Widgets") && name.Contains("Button");
        return type == "Event" && name is "get_type" or "get_rawType" or "get_keyCode" or "get_button" or "get_clickCount";
    }

    /// <summary>Opens or closes something on the screen, moves the camera or changes what is selected.</summary>
    static bool IsShow(MethodBase method)
    {
        string type = method.DeclaringType?.Name ?? "", name = method.Name;
        return type switch
        {
            "WindowStack" => name is "Add" or "TryRemove" or "TryRemoveAssignableFromType",
            "Targeter" or "WorldTargeter" or "TilePicker" => name.StartsWith("Begin") || name.StartsWith("Start") || name.StartsWith("Stop"),
            "DesignatorManager" => name is "Select" or "Deselect",
            "CameraJumper" => name.StartsWith("Try") || name == "SetCenter",
            "MainTabsRoot" => name is "SetCurrentTab" or "ToggleTab" or "EscapeCurrentTab",
            "Selector" or "WorldSelector" => name is "Select" or "Deselect" or "ClearSelection",
            "FloatMenuUtility" => name.StartsWith("Make"),
            "Window" => name == "Close",
            "InspectPaneUtility" => name == "OpenTab",
            "Application" => name == "OpenURL",
            "WorldRoutePlanner" => name == "Start",
            _ => false,
        };
    }

    static readonly HashSet<OpCode> quiet = new()
    {
        OpCodes.Nop, OpCodes.Dup, OpCodes.Ldc_I4, OpCodes.Ldc_I4_S, OpCodes.Ldc_I4_0, OpCodes.Ldc_I4_1, OpCodes.Ldc_I4_2, OpCodes.Ldc_I4_3, OpCodes.Ldc_I4_4, OpCodes.Ldc_I4_5, OpCodes.Ldc_I4_6, OpCodes.Ldc_I4_7, OpCodes.Ldc_I4_8,
        OpCodes.Ldarg, OpCodes.Ldarg_S, OpCodes.Ldarg_0, OpCodes.Ldarg_1, OpCodes.Ldarg_2, OpCodes.Ldarg_3, OpCodes.Ceq, OpCodes.Not, OpCodes.And, OpCodes.Or, OpCodes.Conv_I4, OpCodes.Stloc, OpCodes.Stloc_S, OpCodes.Stloc_0, OpCodes.Stloc_1, OpCodes.Stloc_2, OpCodes.Stloc_3, OpCodes.Ldloc, OpCodes.Ldloc_S, OpCodes.Ldloc_0, OpCodes.Ldloc_1, OpCodes.Ldloc_2, OpCodes.Ldloc_3,
    };

    /// <summary>Which steps only run after the player has pressed something. Rather too many than too few.</summary>
    bool[] Clicks(Step[] steps, File file, MethodBase method, Func<MethodBase, bool> asks)
    {
        var click = new bool[steps.Length]; int IndexOf(int at) { int i = Array.BinarySearch(steps, new Step { At = at }, ByPlace.Instance); return i < 0 ? steps.Length : i; }
        for (int i = 0; i < steps.Length; i++)
        {
            var code = steps[i].Code; if (code.FlowControl != FlowControl.Cond_Branch) continue;
            int j = i - 1; while (j >= 0 && i - j < 8 && quiet.Contains(steps[j].Code)) j--;
            if (j < 0 || steps[j].Code.OperandType != OperandType.InlineMethod || Member(file, method, steps[j].Operand) is not MethodBase from || !asks(from)) continue;
            int to = code == OpCodes.Switch ? steps.Length : IndexOf(steps[i].Operand);
            bool skips = code == OpCodes.Brfalse || code == OpCodes.Brfalse_S || code == OpCodes.Bne_Un || code == OpCodes.Bne_Un_S;
            if (skips && to > i) for (int k = i + 1; k < to; k++) click[k] = true;
            else for (int k = Math.Min(i + 1, to); k < steps.Length; k++) click[k] = true;
        }
        return click;
    }
    sealed class ByPlace : IComparer<Step> { internal static readonly ByPlace Instance = new(); public int Compare(Step a, Step b) => a.At.CompareTo(b.At); }

    Node? Read(MethodBase method, File file)
    {
        if (Body(method) is not { } il || il.Length == 0) return null;
        var steps = Steps(il)!; var node = new Node { Method = method, Owner = Outer(method.DeclaringType!), Home = file.First };
        var calls = new List<Call>(); var writes = new List<Write>(); var made = new List<(int, string)>(); List<FieldInfo> reads = new(), sets = new();
        var click = file.Game ? null : Clicks(steps, file, method, from => IsInput(from) || from is MethodInfo { ReturnType: var type } && type == typeof(bool) && Number(from) is >= 0 and var number && byModule[from.Module].Game == false);
        bool saves = false;
        for (int i = 0; i < steps.Length; i++)
        {
            var step = steps[i]; var kind = step.Code.OperandType;
            if (kind == OperandType.InlineMethod)
            {
                if (Member(file, method, step.Operand) is not MethodBase to) continue;
                if (step.Code == OpCodes.Ldftn || step.Code == OpCodes.Ldvirtftn) {
                    if (!file.Game && Number(to) is >= 0 and var target && !byModule[to.Module].Game) 
                    {
                        string receiver = Receiver(steps, i, file, method);
                        // These run it for whoever hands it over.
                        if (receiver.StartsWith("LongEventHandler.") || receiver.StartsWith("GenCollection.") || receiver.StartsWith("Enumerable.") || receiver.EndsWith(".ForEach")) calls.Add(new Call(target, null, false, click?[i] ?? false, to is MethodInfo { ReturnType: var answers } && answers != typeof(void), false));
                        else if (!receiver.StartsWith("Application.") && !receiver.Contains(".Render") && !receiver.Contains(".Draw")) made.Add((target, receiver));
                    }
                    continue;
                }
                if (IsScribe(to)) saves = true;
                int number = Number(to); bool ours = number >= 0 && !byModule[to.Module].Game;
                if (!file.Game)
                {
                    if (to.DeclaringType is { } on && drawing.Contains(on.Name)) node.Traits |= Trait.Draws;
                    if (IsInput(to)) node.Traits |= Trait.Asks;
                    if (IsShow(to)) node.Traits |= Trait.Shows;
                }
                if (number < 0) continue;
                bool used = to is MethodInfo { ReturnType: var result } && result != typeof(void) && !(i + 1 < steps.Length && steps[i + 1].Code == OpCodes.Pop);
                bool closed = ours && !file.Game && to.DeclaringType is { IsGenericType: true, ContainsGenericParameters: false } && !to.IsGenericMethod;
                calls.Add(new Call(number, ours ? null : file.Game ? null : to, step.Code == OpCodes.Callvirt, click?[i] ?? false, used, !file.Game && IsInput(to), closed ? to : null));
                // A list is reached through a property as well.
                if (!method.IsConstructor && !file.Game && Behind(to) is { } behind) Note(steps, i, behind, file, method, click?[i] ?? false, writes, node);
            }
            else if (kind == OperandType.InlineField && !method.IsConstructor && Member(file, method, step.Operand) is FieldInfo field)
            {
                Note(steps, i, field, file, method, click?[i] ?? false, writes, node);
                if (!file.Game && field is { IsStatic: true, IsInitOnly: false, IsLiteral: false } && byModule.TryGetValue(field.Module, out var place) && !place.Game) (step.Code == OpCodes.Stsfld ? sets : reads).Add(field);
            }
        }
        node.Reads = reads.Distinct().ToArray(); node.Sets = sets.Distinct().ToArray();
        if (saves) node.Traits |= Trait.Saves;
        node.Calls = calls.Distinct().ToArray(); node.Writes = saves ? Array.Empty<Write>() : writes.Distinct().ToArray(); node.Made = made.Distinct().ToArray();
        return node;
    }

    void Note(Step[] steps, int i, FieldInfo field, File file, MethodBase method, bool click, List<Write> writes, Node node)
    {
        var code = steps[i].Code; var owner = field.DeclaringType!; bool known = IsSaved(field);
        bool sets = code == OpCodes.Stfld || code == OpCodes.Stsfld;
        if (sets && !file.Game && !known && !IsState(owner) && !(Generated(owner) && method.DeclaringType == owner && method.Name == "MoveNext"))
        {
            // The window's own field, or a variable that the menu around this shares with it.
            if (IsInterface(owner) || Generated(owner) && Generated(method.DeclaringType!)) node.Traits |= Trait.OwnWindow;
            if (field.IsStatic) node.Traits |= Trait.Static;
        }
        if (!sets && !file.Game && !known && !field.IsStatic && !IsState(owner) && IsInterface(owner) && (code == OpCodes.Ldfld || code.FlowControl == FlowControl.Call) && IsCollection(field.FieldType) && Changed(steps, i, file, method)) node.Traits |= Trait.OwnWindow;
        // Part of something bigger, whose own field is met as well, or only something being worked out.
        if (owner.IsValueType || !known && (file.Game || field.IsStatic || !IsState(owner) || settings.Contains(owner))) return;
        if (sets) { writes.Add(new Write(field, known, false, click)); return; }
        if (code == OpCodes.Ldflda || code == OpCodes.Ldsflda)
        {
            if (AddressChanged(steps, i, file, method)) writes.Add(new Write(field, known, false, click));
            return;
        }
        if (code != OpCodes.Ldfld && code != OpCodes.Ldsfld && code.FlowControl != FlowControl.Call || !IsCollection(field.FieldType)) return;
        // The way to something further inside.
        if (i + 1 < steps.Length && (steps[i + 1].Code == OpCodes.Ldfld || steps[i + 1].Code == OpCodes.Ldflda)) return;
        if (Changed(steps, i, file, method)) { writes.Add(new Write(field, known, true, click)); return; }
    }

    // ---- what becomes of a value: the code is followed the way the machine runs it, with everything that is put on top of the value and taken away again

    static (int Pop, int Push)? Effect(Step step, File file, MethodBase method)
    {
        if (step.Code.OperandType == OperandType.InlineMethod)
        {
            if (Member(file, method, step.Operand) is not MethodBase to) return null;
            if (step.Code == OpCodes.Ldftn) return (0, 1); if (step.Code == OpCodes.Ldvirtftn) return (1, 1);
            int given = Parameters(to).Length;
            return step.Code == OpCodes.Newobj ? (given, 1) : (given + (to.IsStatic ? 0 : 1), to is MethodInfo { ReturnType: var type } && type != typeof(void) ? 1 : 0);
        }
        int pop = step.Code.StackBehaviourPop switch
        {
            StackBehaviour.Pop0 => 0, StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
            StackBehaviour.Popi_popi_popi or StackBehaviour.Popref_popi_popi or StackBehaviour.Popref_popi_popi8 or StackBehaviour.Popref_popi_popr4 or StackBehaviour.Popref_popi_popr8 or StackBehaviour.Popref_popi_popref or StackBehaviour.Popref_popi_pop1 => 3,
            StackBehaviour.Varpop => -1, _ => 2,
        };
        return pop < 0 ? null : (pop, step.Code.StackBehaviourPush switch { StackBehaviour.Push0 => 0, StackBehaviour.Push1_push1 => 2, StackBehaviour.Varpush => 0, _ => 1 });
    }
    static int IndexOf(Step[] steps, int at) { int i = Array.BinarySearch(steps, new Step { At = at }, ByPlace.Instance); return i < 0 ? steps.Length : i; }

    /// <summary>The steps that take what step i has left on the stack, and as which of their values.</summary>
    static IEnumerable<(int Step, int Place)> Takers(Step[] steps, int i, File file, MethodBase method)
    {
        int above = 0;
        for (int j = i + 1; j < Math.Min(steps.Length, i + 120); j++)
        {
            var code = steps[j].Code;
            if (code == OpCodes.Br || code == OpCodes.Br_S) { int to = IndexOf(steps, steps[j].Operand); if (to <= j) yield break; j = to - 1; continue; }
            if (code.FlowControl is FlowControl.Return or FlowControl.Throw || code == OpCodes.Leave || code == OpCodes.Leave_S || Effect(steps[j], file, method) is not var (pop, push)) yield break;
            // Twice the same: the upper one is taken first.
            if (code == OpCodes.Dup && above == 0) { foreach (var other in Takers(steps, j, file, method)) yield return other; above = 1; continue; }
            if (pop > above) { yield return (j, pop - above - 1); yield break; }
            above += push - pop;
        }
    }

    static int Local(Step step)
    {
        string name = step.Code.Name!; int dot = name.IndexOf('.'); if (!name.StartsWith("ldloc") && !name.StartsWith("stloc")) return -1;
        return dot > 0 && name[dot + 1] is >= '0' and <= '3' ? name[dot + 1] - '0' : step.Operand;
    }

    /// <summary>Is something put in or taken out of the list that step i has left on the stack?</summary>
    static bool Changed(Step[] steps, int i, File file, MethodBase method, bool again = true)
    {
        foreach (var (j, place) in Takers(steps, i, file, method))
        {
            var code = steps[j].Code;
            if (code.OperandType == OperandType.InlineMethod)
            {
                if (place == 0 && code != OpCodes.Newobj && Member(file, method, steps[j].Operand) is MethodBase to && mutators.Contains(to.Name) && (to.DeclaringType?.Namespace?.StartsWith("System.Collections") == true || to.DeclaringType?.Name is "GenCollection" or "DefMap`2")) return true;
            }
            else if (code.Name!.StartsWith("stelem") && place == 0 || code == OpCodes.Ldelema && place == 0 && AddressChanged(steps, j, file, method)) return true;
            else if (again && code.Name.StartsWith("stloc"))
            {
                // Under another name until that is given to something else.
                int local = Local(steps[j]);
                for (int k = j + 1; k < steps.Length && !(steps[k].Code.Name!.StartsWith("stloc") && Local(steps[k]) == local); k++)
                    if (steps[k].Code.Name!.StartsWith("ldloc.") && Local(steps[k]) == local && Changed(steps, k, file, method, false)) return true;
            }
        }
        return false;
    }

    /// <summary>Is something written to the place whose address step i has left on the stack?</summary>
    static bool AddressChanged(Step[] steps, int i, File file, MethodBase method)
    {
        foreach (var (j, place) in Takers(steps, i, file, method))
        {
            var code = steps[j].Code;
            if (place == 0 && (code == OpCodes.Stfld || code == OpCodes.Stobj || code == OpCodes.Initobj || code.Name!.StartsWith("stind"))) return true;
            if (code == OpCodes.Ldflda && place == 0 && AddressChanged(steps, j, file, method)) return true;
            if (code.OperandType != OperandType.InlineMethod || Member(file, method, steps[j].Operand) is not MethodBase to || to.DeclaringType?.FullName == "System.Threading.Interlocked") continue;
            var taken = Parameters(to); int at = place - (to.IsStatic || code == OpCodes.Newobj ? 0 : 1);
            if (at >= 0 && at < taken.Length && taken[at] is { ParameterType.IsByRef: true, IsIn: false }) return true;
        }
        return false;
    }

    static readonly ConcurrentDictionary<MethodBase, FieldInfo?> behind = new();
    /// <summary>The list that a property does nothing else than hand out.</summary>
    internal static FieldInfo? Behind(MethodBase method) => method is MethodInfo { ReturnType: var type } && method.Name.StartsWith("get_", StringComparison.Ordinal) && !method.IsAbstract && IsCollection(type) ? behind.GetOrAdd(method, m =>
    {
        if (Body(m) is not { Length: < 24 } il) return null;
        var steps = Steps(il)!.Where(s => s.Code != OpCodes.Nop && s.Code != OpCodes.Stloc_0 && s.Code != OpCodes.Ldloc_0 && s.Code != OpCodes.Br_S && s.Code != OpCodes.Ldarg_0).ToArray();
        if (steps.Length != 2 || steps[1].Code != OpCodes.Ret || steps[0].Code != OpCodes.Ldfld && steps[0].Code != OpCodes.Ldsfld) return null;
        try { return m.Module.ResolveField(steps[0].Operand, m.DeclaringType is { IsGenericType: true } home ? home.GetGenericArguments() : null, null) is { } field && field.FieldType == ((MethodInfo)m).ReturnType && !field.DeclaringType!.IsValueType ? field : null; } catch { return null; }
    }) : null;

    static bool IsCollection(Type type) => type != typeof(string) && !typeof(Thing).IsAssignableFrom(type) && (type.IsArray || typeof(System.Collections.IEnumerable).IsAssignableFrom(type) || type.IsGenericType && type.Name == "DefMap`2");
    static ParameterInfo[] Parameters(MethodBase method) { try { return method.GetParameters(); } catch { return Array.Empty<ParameterInfo>(); } }

    /// <summary>What a piece of code is handed to: the field it is put in, or the method that takes it.</summary>
    static string Receiver(Step[] steps, int i, File file, MethodBase method)
    {
        for (int j = i + 1; j < Math.Min(steps.Length, i + 40); j++)
        {
            var code = steps[j].Code;
            if (code == OpCodes.Ldftn) return "";
            if (code == OpCodes.Stfld && Member(file, method, steps[j].Operand) is FieldInfo { DeclaringType: { } on } field && !Generated(on)) return on.Name + "." + field.Name;
            if (code.OperandType != OperandType.InlineMethod || Member(file, method, steps[j].Operand) is not MethodBase to) continue;
            if (to.IsConstructor && typeof(Delegate).IsAssignableFrom(to.DeclaringType)) continue;
            if (Parameters(to).Any(p => typeof(Delegate).IsAssignableFrom(p.ParameterType))) return to.DeclaringType!.Name + "." + to.Name;
        }
        return "";
    }

    // ---- putting it together

    readonly Dictionary<int, List<int>> overrides = new();
    void FindOverrides(List<(MethodBase Method, File File)> all)
    {
        foreach (var (method, _) in all)
        {
            if (method is not MethodInfo { IsVirtual: true } info || info.DeclaringType!.IsGenericType) continue;
            MethodInfo root; try { root = info.GetBaseDefinition(); } catch { continue; }
            if (root == info || Number(root) is not (>= 0 and var number)) continue;
            Version(number, info);
        }
        void Version(int number, MethodInfo info) { if (!overrides.TryGetValue(number, out var list)) overrides[number] = list = new(); if (!list.Contains(Number(info))) list.Add(Number(info)); }
        // What a mod asks for by a contract of its own is done by whatever has signed it.
        var signers = all.Where(m => !m.File.Game).Select(m => m.Method.DeclaringType!).Distinct().Where(t => !t.IsGenericType && !Generated(t)).ToList();
        foreach (var contract in contracts.Where(c => !c.IsGenericType))
            foreach (var type in signers)
            {
                if (!contract.IsAssignableFrom(type)) continue;
                InterfaceMapping map; try { map = type.GetInterfaceMap(contract); } catch { continue; }
                for (int i = 0; i < map.InterfaceMethods.Length; i++) if (map.TargetMethods[i] is { } done && Number(done) >= 0) Version(Number(map.InterfaceMethods[i]), done);
            }
    }

    /// <summary>A mod's own button is a question to the player as well.</summary>
    void FindInput()
    {
        var asks = new HashSet<int>(); bool more = true;
        while (more)
        {
            more = false;
            for (int i = 0; i < nodes.Length; i++)
                if (nodes[i] is { Home: > 0, Method: MethodInfo { ReturnType: var type } } node && type == typeof(bool) && !asks.Contains(i) && ((node.Traits & Trait.Asks) != 0 && (node.Traits & Trait.Draws) != 0 || node.Calls.Any(c => c.Game == null && asks.Contains(c.To)))) { asks.Add(i); more = true; }
        }
        // While reading, every own method that says yes or no was taken for one. Now it is known which are.
        for (int i = 0; i < nodes.Length; i++) if (nodes[i] is { Home: > 0 } node && node.Calls.Any(c => c.Click)) Reread(node, asks);
    }
    void Reread(Node node, HashSet<int> asks)
    {
        var file = byModule[node.Method.Module]; if (Body(node.Method) is not { } il) return;
        var steps = Steps(il)!; var click = Clicks(steps, file, node.Method, from => IsInput(from) || asks.Contains(Number(from)));
        var where = new Dictionary<int, bool>(); var stored = new Dictionary<FieldInfo, bool>();
        for (int i = 0; i < steps.Length; i++)
        {
            if (steps[i].Code.OperandType == OperandType.InlineMethod && Member(file, node.Method, steps[i].Operand) is MethodBase to && Number(to) is >= 0 and var number)
            {
                where[number] = where.GetValueOrDefault(number) || click[i];
                if (Behind(to) is { } list) stored[list] = stored.GetValueOrDefault(list) || click[i];
            }
            if (steps[i].Code.OperandType == OperandType.InlineField && Member(file, node.Method, steps[i].Operand) is FieldInfo field) stored[field] = stored.GetValueOrDefault(field) || click[i];
        }
        node.Calls = node.Calls.Select(c => c with { Click = where.GetValueOrDefault(c.To) }).Distinct().ToArray();
        node.Writes = node.Writes.Select(w => w with { Click = stored.GetValueOrDefault(w.Field) }).Distinct().ToArray();
    }

    /// <summary>Filling in a value the first time it is asked for is not a change that somebody made.</summary>
    static bool IsWall(Node node)
    {
        var m = node.Method; string name = m.Name, type = node.Owner.Name;
        return m.IsConstructor || name.StartsWith("get_") || name is "ToString" or "GetHashCode" or "Equals" or "ExposeData" or "PostExposeData" or "CompExposeData" || name.StartsWith("Draw") || name.StartsWith("Get") && name.Contains("Gizmo") || name.StartsWith("Log") ||
            name.Contains("Label") || name.Contains("Tooltip") || name.Contains("InspectString") || name.StartsWith("CompInspect") || name.StartsWith("Translate") || type is "Log" or "Messages" or "Rand" or "SoundStarter" or "Widgets" or "Text" or "WindowStack" or "LanguageDatabase" or "GenText" ||
            name == "MoveNext" && m.DeclaringType!.Name.Contains("Gizmo") || node.Home == 0 && (IsShow(m) || IsInterface(node.Owner) || type is "Targeter" or "WorldTargeter" or "Selector" or "WorldSelector" or "CameraJumper" or "PlayerKnowledgeDatabase" or "TutorSystem" or "LessonAutoActivator" or "LongEventHandler" or "Find" or "ModLister" or "GenThing") || (node.Traits & Trait.Saves) != 0;
    }

    /// <summary>How much of the game is believed to change something: further away it is mostly the search that is wrong.</summary>
    const int Reach = 3;

    void FindFar()
    {
        var callers = new Dictionary<int, List<int>>();
        for (int i = 0; i < nodes.Length; i++)
            if (nodes[i] is { } node)
                foreach (var call in node.Calls)
                {
                    void Add(int to) { if (!callers.TryGetValue(to, out var list)) callers[to] = list = new(); list.Add(i); }
                    Add(call.To); if (call.Virtual && overrides.TryGetValue(call.To, out var versions)) foreach (int version in versions) Add(version);
                }
        void Spread(Func<Node, Write?> direct, Func<Node, int> get, Action<Node, int, string> set, bool intoGame)
        {
            var queue = new Queue<int>();
            for (int i = 0; i < nodes.Length; i++)
            {
                if (nodes[i] is not { } node) continue;
                if (direct(node) is { } write) { set(node, 0, $"{write.Field.DeclaringType!.Name}.{write.Field.Name}{(write.Collection ? " (list)" : "")}"); queue.Enqueue(i); }
                else if (intoGame && node.Home == 0 && orders.Contains(node.Method)) { set(node, 0, "order"); queue.Enqueue(i); }
            }
            while (queue.Count > 0)
            {
                int at = queue.Dequeue(); var node = nodes[at]!; int far = get(node);
                if (IsWall(node) || node.Home == 0 && far >= Reach || !callers.TryGetValue(at, out var from)) continue;
                foreach (int caller in from) if (nodes[caller] is { } above && get(above) < 0) { set(above, far + 1, $"{node.Method.DeclaringType!.Name}.{node.Method.Name}"); queue.Enqueue(caller); }
            }
        }
        Spread(n => n.Writes.Where(w => w.Saved).Select(w => (Write?)w).FirstOrDefault(), n => n.Far, (n, far, why) => { n.Far = far; n.Why = why; }, true);
        Spread(n => n.Home == 0 ? null : n.Writes.Where(w => !w.Saved && !w.Field.IsStatic).Select(w => (Write?)w).FirstOrDefault(), n => n.Loose, (n, far, why) => { n.Loose = far; n.LooseWhy = why; }, false);
    }

    /// <summary>The way down through code of the mods only. A window that opens at the end of a long chain of rules does not make all of that a part of the interface: the host's game does it, and shows it on the guest's screen.</summary>
    bool Near(int at, Trait trait, int steps)
    {
        if (nodes[at] is not { Home: > 0 } node) return false;
        if ((node.Traits & trait) != 0) return true;
        if (steps > 0) foreach (var call in node.Calls) if (call.Game == null && Near(call.To, trait, steps - 1)) return true;
        return false;
    }
    bool OnScreen(int at) => Near(at, Trait.Shows, 1) || Near(at, Trait.Draws, 2);

    static readonly Type[] hostOnly = { typeof(JobDriver), typeof(LordJob), typeof(LordToil), typeof(ThinkNode), typeof(GenStep), typeof(IncidentWorker), typeof(Trigger), typeof(QuestPart), typeof(RimWorld.QuestGen.QuestNode), typeof(WorkGiver), typeof(MentalState), typeof(RoomContentsWorker), typeof(ScenPart) };

    readonly HashSet<MethodBase> chosen = new(); readonly HashSet<(MethodBase, FieldInfo)> stored = new(); readonly HashSet<(int, bool)> walked = new();
    void Say(string kind, Node node, string why, string from) => Report.Add(new[] { kind, node.Method.Module.Assembly.GetName().Name!, NameOf(node.Method), why, from });
    internal static string NameOf(MethodBase m) => $"{m.DeclaringType!.FullName}::{m.Name}({string.Join(",", Parameters(m).Select(p => p.ParameterType.Name))})";

    static bool CanBeCaught(MethodBase method) => !method.IsAbstract && !method.IsConstructor && !method.ContainsGenericParameters && !method.DeclaringType!.ContainsGenericParameters;

    static readonly string[] setting = { "set_", "Set", "Toggle", "Switch", "Change", "Apply", "Order" };
    static readonly string[] deeds = { "Try", "Do", "Add", "Remove", "Set", "Spawn", "Rotate", "Toggle", "Start", "Begin", "Accept", "Buy", "Sell", "Launch", "Call", "Give", "Take", "Place", "Use", "Apply", "Issue", "Order", "Request", "Send", "Assign", "Unassign", "Cancel", "Execute", "Perform", "Consume", "Pay", "Finish", "Complete", "Activate", "Deploy", "Install", "Uninstall", "Swap", "Move", "Transfer", "Drop", "Equip", "Unequip", "Load", "Unload", "Reload", "Eject", "Attach", "Detach", "Enqueue", "Register", "Unregister", "Create", "Destroy", "Delete", "Clear", "Reset", "Change", "Switch", "Commit", "Confirm", "Notify", "Submit", "Select", "Enter", "Withdraw", "Fire", "Shoot", "Attack", "Retarget" };
    /// <summary>Asked for what it answers. If it also tidies something up on the way, the host's game does the same when it asks.</summary>
    static bool IsQuestion(MethodInfo method)
    {
        string name = method.Name; if (name.Contains("g__")) name = name[(name.IndexOf("g__") + 3)..];
        return name.StartsWith("TryGet") || name.StartsWith("TryFind") || name.Contains("Reason") || !deeds.Any(d => name.StartsWith(d, StringComparison.Ordinal) && (name.Length == d.Length || !char.IsLower(name[d.Length])));
    }

    void Take(Node node, Orders.Kind kind, string why, string from)
    {
        if (!CanBeCaught(node.Method)) { Say("GENERIC", node, why, from); return; }
        if (!chosen.Add(node.Method)) return;
        Orders.Add(new Found(node.Method, kind, why)); Say(kind.ToString().ToUpperInvariant(), node, why, from);
    }

    void Decide()
    {
        // Buttons, menus and the like: code that is handed over to be run later.
        var pieces = new SortedDictionary<int, (string To, int By)>();
        for (int i = 0; i < nodes.Length; i++)
            if (nodes[i] is { Home: > 0 } node && !hostOnly.Any(t => t.IsAssignableFrom(node.Owner)))
                foreach (var (target, to) in node.Made) if (!to.StartsWith("Toil.") && !to.Contains("Debug") && !IsDebug(node) && (!pieces.TryGetValue(target, out var before) || before.To == "")) pieces[target] = (to, i);
        foreach (var (at, (to, by)) in pieces)
        {
            if (nodes[at] is not { } piece || piece.Method is not MethodInfo { ReturnType: var type }) continue;
            string from = $"{to} in {NameOf(nodes[by]!.Method)}";
            // Somebody asks this a question. What is found on the way to the answer is no order.
            if (type != typeof(void))
            {
                // Except when a place on the world has been clicked: then it says whether that was all.
                if (piece.Far >= 0 && type == typeof(bool) && Parameters(piece.Method) is [var only] && only.ParameterType == typeof(GlobalTargetInfo)) { Say("INSIDE", piece, piece.Why, from); Walk(at, true, from); }
                // Or when it is the next page of a talk.
                else if (piece.Far >= 0 && to == "DiaOption.linkLateBind") { Say("INSIDE", piece, piece.Why, from); Walk(at, true, from); }
                continue;
            }
            Handle(at, from);
        }
        // The game itself calls these when something has been pressed.
        for (int i = 0; i < nodes.Length; i++)
            if (nodes[i] is { Home: > 0 } node && !node.Method.IsStatic && Pressed.TryGetValue(node.Method.Name, out var where) && where.IsAssignableFrom(node.Owner) && !typeof(RoyalTitlePermitWorker).IsAssignableFrom(node.Owner))
            { if (where == typeof(ITargetingSource)) { if (node.Far >= 0 || node.Loose >= 0) Handle(i, "a target was chosen"); } else Walk(i, true, ""); }
        // Windows, tabs, and whatever else draws and asks.
        for (int i = 0; i < nodes.Length; i++)
            if (nodes[i] is { Home: > 0 } node && !node.Method.IsConstructor && (node.Traits & Trait.Saves) == 0 && !pieces.ContainsKey(i) && IsRoot(node)) Walk(i, false, "");
        // What others have marked for the other multiplayer mod is meant for this one as well.
        for (int i = 0; i < nodes.Length; i++)
            if (nodes[i] is { Home: > 0 } node && node.Method.CustomAttributes.Any(a => a.AttributeType.Name is "SyncMethodAttribute" or "MP" or "MPAttribute")) Take(node, KindFor(node, true), "marked by its author", "");
        FindStatics();
        foreach (var found in Orders) if (LooksAt(found.Method) is var looks && looks != 0) Say("LOOKS", nodes[Number(found.Method)]!, looks.ToString(), "");
        Report.RemoveAll(r => r[0] == "NOCLICK" && Report.Exists(o => o != r && o[2] == r[2] && o[1] == r[1] && o[0] != "NOCLICK"));
    }

    static readonly Dictionary<string, Type> Pressed = new()
    { ["ProcessInput"] = typeof(Gizmo), ["OpenLetter"] = typeof(Letter), ["OnAcceptKeyPressed"] = typeof(Window), ["OnCancelKeyPressed"] = typeof(Window), ["OrderForceTarget"] = typeof(ITargetingSource) };

    /// <summary>The host's interface has its own idea of "the pawn whose tab was opened last". The one that counts is that of whoever has pressed the button.</summary>
    void FindStatics()
    {
        var byHand = new HashSet<FieldInfo>();
        foreach (var node in nodes) if (node is { Home: > 0, Sets.Length: > 0 } && !node.Method.IsConstructor && (IsInterface(node.Owner) || IsRoot(node))) byHand.UnionWith(node.Sets);
        static bool Travels(Type type) => type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(Color) || typeof(Def).IsAssignableFrom(type) || typeof(Thing).IsAssignableFrom(type) || typeof(Faction) == type || typeof(ThingComp).IsAssignableFrom(type) ||
            type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>) && type.GetGenericArguments()[0] is var item && (item.IsPrimitive || item.IsEnum || typeof(Def).IsAssignableFrom(item) || typeof(Thing).IsAssignableFrom(item));
        byHand.RemoveWhere(f => !Travels(f.FieldType) || IsSaved(f) || f.DeclaringType!.ContainsGenericParameters || settings.Contains(f.DeclaringType!) || typeof(ModSettings).IsAssignableFrom(f.DeclaringType) || typeof(Mod).IsAssignableFrom(f.DeclaringType) ||
            new[] { "cache", "tmp", "temp", "scroll", "height", "width", "frame", "dirty", "init", "texture", "hash" }.Any(w => f.Name.Contains(w, StringComparison.OrdinalIgnoreCase)));
        if (byHand.Count == 0) return;
        foreach (var found in Orders)
        {
            var seen = new HashSet<int>(); var read = new HashSet<FieldInfo>(); var set = new HashSet<FieldInfo>();
            void Look(int at, int depth)
            {
                if (!seen.Add(at) || nodes[at] is not { Home: > 0 } node) return;
                read.UnionWith(node.Reads); if (at == Number(found.Method)) set.UnionWith(node.Sets);
                if (depth > 0) foreach (var call in node.Calls) if (call.Game == null) Look(call.To, depth - 1);
            }
            Look(Number(found.Method), 3); read.IntersectWith(byHand); read.ExceptWith(set);
            if (read.Count is 0 or > 12) continue;
            Statics[found.Method] = read.OrderBy(f => f.Module.Name, StringComparer.Ordinal).ThenBy(f => f.MetadataToken).ToArray();
            foreach (var field in Statics[found.Method]) Say("STATIC", nodes[Number(found.Method)]!, $"{field.DeclaringType!.FullName}.{field.Name}", "");
        }
    }

    /// <summary>
    /// Whether the code finds out by itself whom it is about: from what is selected, the map on the screen, the place of the mouse.
    /// The host has all that from the message, but two players who press the same mean different things by it.
    /// </summary>
    internal OnceOnly.Looks LooksAt(MethodBase method)
    {
        static OnceOnly.Looks Of(MethodBase rule) => rule.DeclaringType is not { } type ? 0
            : (type == typeof(Selector) || type == typeof(WorldSelector)) && rule.Name.StartsWith("get_") || typeof(InspectTabBase).IsAssignableFrom(type) && (rule.Name.StartsWith("get_Sel") || rule.Name.StartsWith("get_AllSel")) ? OnceOnly.Looks.Selection
            : type == typeof(Find) && rule.Name == "get_CurrentMap" ? OnceOnly.Looks.Map
            : type == typeof(UI) && rule.Name is nameof(UI.MouseCell) or nameof(UI.MouseMapPosition) ? OnceOnly.Looks.Mouse : 0;
        var looks = OnceOnly.Looks.None; int first = Number(method); if (first < 0) return looks;
        // Level by level, so that the short way to a method counts.
        var seen = new HashSet<int> { first }; var level = new List<int> { first };
        for (int depth = 0; depth < 5 && level.Count > 0; depth++)
        {
            var next = new List<int>();
            foreach (int at in level)
                if (nodes[at] is { Home: > 0 } node) foreach (var call in node.Calls) if (call.Game != null) looks |= Of(call.Game); else if (seen.Add(call.To)) next.Add(call.To);
            level = next;
        }
        // A window knows what it was opened for, and looks around only when it does not. "All lamps" still means those of this map.
        if (typeof(Window).IsAssignableFrom(method.DeclaringType)) looks &= Parameters(method) is { Length: > 0 } given && given.All(p => typeof(Def).IsAssignableFrom(p.ParameterType)) ? OnceOnly.Looks.Map : 0;
        return looks;
    }

    static bool IsDebug(Node node) => node.Owner.Name.Contains("Debug") || node.Owner.Namespace?.Contains("Debug") == true || node.Method.CustomAttributes.Any(a => a.AttributeType.Name.StartsWith("Debug"));

    static bool IsRoot(Node node)
    {
        if (IsDebug(node)) return false;
        if (typeof(ModSettings).IsAssignableFrom(node.Owner) || typeof(Mod).IsAssignableFrom(node.Owner)) return false;
        if (IsInterface(node.Owner)) return true;
        if (hostOnly.Any(t => t.IsAssignableFrom(node.Owner))) return false;
        return (node.Traits & (Trait.Draws | Trait.Asks)) != 0 || node.Method.Name is "GameComponentOnGUI" or "MapComponentOnGUI" or "WorldComponentOnGUI";
    }

    static Orders.Kind KindFor(Node node, bool used) => node.Method is MethodInfo { ReturnType: var type } && type != typeof(void) && used ? RimCoop.Orders.Kind.Wait : RimCoop.Orders.Kind.Send;

    /// <summary>Something that runs because of a click: all of it goes to the host, or only the steps in it that change something.</summary>
    void Handle(int at, string from)
    {
        var node = nodes[at]!;
        bool screen = OnScreen(at) || (node.Traits & Trait.OwnWindow) != 0;
        if (node.Far >= 0 && !screen) { Take(node, RimCoop.Orders.Kind.Send, node.Why, from); return; }
        if (node.Far < 0 && node.Loose < 0) { Say("NOTHING", node, screen ? "screen" : (node.Traits & Trait.Static) != 0 ? "static" : "", from); return; }
        if (node.Far < 0 && !screen && (node.Writes.Length == 0 || IsState(node.Owner))) { Take(node, RimCoop.Orders.Kind.Echo, node.LooseWhy, from); return; }
        Say("INSIDE", node, node.Far >= 0 ? node.Why : node.LooseWhy, from);
        Walk(at, true, from);
    }

    /// <summary>Runs on the guest. What it calls that changes something is sent, what it sets itself is sent as a value.</summary>
    void Walk(int at, bool click, string from)
    {
        if (!walked.Add((at, click))) return;
        var node = nodes[at]!; string here = NameOf(node.Method);
        foreach (var write in node.Writes)
        {
            if (write.Field.IsStatic && !write.Saved || write.Field.DeclaringType!.ContainsGenericParameters || node.Method.ContainsGenericParameters || node.Method.DeclaringType!.ContainsGenericParameters) continue;
            // What no save has and only the interface sets is mostly something of the interface.
            if (IsInterface(write.Field.DeclaringType!) || !write.Saved) continue;
            // Upkeep that some drawing asks for on the way. A slider hands its value to a setter, without anything having been pressed.
            if (!click && !write.Click && !IsInterface(node.Owner) && (node.Traits & (Trait.Draws | Trait.Asks)) == 0 && !setting.Any(s => node.Method.Name.StartsWith(s, StringComparison.Ordinal))) { Say("UPKEEP", node, $"{write.Field.DeclaringType!.FullName}.{write.Field.Name}", from); continue; }
            if (stored.Add((node.Method, write.Field))) { Stores.Add((node.Method, write.Field)); Say(write.Collection ? "LIST" : "STORE", node, $"{write.Field.DeclaringType.FullName}.{write.Field.Name}", click || write.Click ? "click" : "no click"); }
        }
        foreach (var call in node.Calls)
        {
            bool pressed = click || call.Click;
            if (call.Game != null)
            {
                if (!pressed || nodes[call.To] is not { } there || there.Far < 0 || call.Game is not MethodInfo rule || orders.Contains(rule) || IsWall(there) || IsInterface(there.Owner) || IsShow(rule) || !CanBeCaught(rule) || !CanBeCaught(node.Method)) continue;
                bool nothing = rule.ReturnType == typeof(void);
                if (there.Far > (nothing ? Reach : 1) || rule.Name == "set_CurrentMap" || !nothing && call.Used && IsQuestion(rule)) continue;
                Rules.Add((node.Method, rule, !nothing && call.Used)); Say("GAME", node, $"{NameOf(rule)} ({there.Far}: {there.Why})", call.Used && !nothing ? "used" : "");
                continue;
            }
            Step(call, call.To);
            if (call.Virtual && overrides.TryGetValue(call.To, out var versions)) foreach (int version in versions) Step(call, version);
        }
        void Step(Call call, int target)
        {
            bool pressed = click || call.Click;
            if (nodes[target] is not { } to || to.Method.IsConstructor || chosen.Contains(to.Method)) return;
            bool question = call.Used && to.Method is MethodInfo own && own.ReturnType != typeof(void) && IsQuestion(own);
            bool changes = to.Far >= 0 && !IsWall(to) && !question, loose = to.Loose >= 0 && !IsWall(to) && !question;
            bool local = OnScreen(target) || IsInterface(to.Owner) && (to.Traits & Trait.OwnWindow) != 0;
            if (!changes && !loose) { if (local) Walk(target, pressed, here); return; }
            if (local || !pressed) { if (!local && changes) Say("NOCLICK", to, to.Why, here); Walk(target, pressed, here); return; }
            if (!CanBeCaught(to.Method) && call.Closed is MethodInfo closed && CanBeCaught(node.Method))
            {
                // It can only be caught where it is called.
                bool answers = call.Used && closed.ReturnType != typeof(void); if (!changes || Rules.Contains((node.Method, closed, answers))) return;
                Rules.Add((node.Method, closed, answers)); Say("GAME", node, $"{NameOf(closed)} (generic: {to.Why})", answers ? "used" : ""); return;
            }
            if (changes) Take(to, KindFor(to, call.Used), to.Why, here);
            else Take(to, RimCoop.Orders.Kind.Echo, to.LooseWhy, here);
        }
    }
}
