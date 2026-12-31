using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimCoop;

/// <summary>
/// Everything the guest can do besides the few actions of <see cref="Intents"/>. The interface runs on
/// the guest against its copy of the world; the steps that would change that world are listed in
/// orders.tsv and are sent to the host, which does them with the same game code.
/// </summary>
internal static partial class Orders
{
    /// <summary>What the guest's own game does with a call it sends: nothing, nothing but say yes, the same as the host, or wait for the host's answer.</summary>
    /// <remarks>Two are not sent at all: only the host can do it and the player is told so, or a guest's game must never do it.</remarks>
    internal enum Kind : byte { Send, True, Echo, Wait, Host, Quiet }

    internal sealed record Order(int Index, MethodBase Method, Kind Kind, FieldInfo[] Statics)
    {
        internal readonly ParameterInfo[] Parameters = Method.GetParameters();
        internal readonly string Name = $"{Method.DeclaringType?.FullName}::{Method.Name}";
        /// <summary>For a setter: how to see whether it would change anything.</summary>
        internal readonly MethodInfo? Getter = Method is MethodInfo { IsStatic: false } && Method.Name.StartsWith("set_") && Method.GetParameters().Length == 1
            ? AccessTools.PropertyGetter(Method.DeclaringType, Method.Name[4..]) : null;
        /// <summary>Found by the search in another mod, or named in mods.tsv.</summary>
        internal bool FromMod, Pressed;
        internal OnceOnly.Looks LooksAt;
        /// <summary>Turned out to be upkeep, see <see cref="IsUpkeep"/>.</summary>
        internal bool Local; internal readonly Dictionary<int, int> Often = new(); internal long FirstAt;
        internal bool IsDesignator = typeof(Designator).IsAssignableFrom(Method.DeclaringType) && Method.Name is nameof(Designator.DesignateSingleCell) or nameof(Designator.DesignateMultiCell) or nameof(Designator.DesignateThing);
        /// <summary>The last call while the mouse button is held down, to drop repetitions of it.</summary>
        internal byte[]? Stroke; internal object? LastSelf; internal long LastAt;
    }

    static readonly List<Order> all = new();
    static readonly Dictionary<MethodBase, Order> byMethod = new();
    static readonly Dictionary<MethodBase, HashSet<FieldInfo>> storing = new();
    static readonly List<FieldInfo> storeFields = new();
    static readonly Dictionary<FieldInfo, int> storeIndex = new();
    static readonly Dictionary<string, Order> commands = new();
    static readonly Harmony harmony = new("rimcoop.orders");
    static bool armed;
    /// <summary>Both games have to list the same steps, or a number would mean different things.</summary>
    internal static uint ListHash { get; private set; }
    internal static readonly List<string> Unknown = new();
    internal static int Count => all.Count;
    internal static IReadOnlyList<Order> All => all;

    // ---- the list

    internal static string Resource(string name)
    {
        using var stream = typeof(Orders).Assembly.GetManifestResourceStream(name) ?? throw new FileNotFoundException(name);
        return new StreamReader(stream, Encoding.UTF8).ReadToEnd();
    }

    const BindingFlags Every = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    /// <summary>"RimWorld.Type+Nested::Method(Arg,Arg)", the way the analysis tool prints it.</summary>
    internal static MethodBase? Parse(string text) => Parse(text, typeof(Thing).Assembly);
    static MethodBase? Parse(string text, Assembly home)
    {
        int colons = text.IndexOf("::", StringComparison.Ordinal), open = text.LastIndexOf('(');
        if (colons < 0 || open < colons) return null;
        var type = home.GetType(text[..colons]); if (type == null) return null;
        string name = text[(colons + 2)..open], args = text[(open + 1)..^1];
        var named = type.GetMethods(Every).Cast<MethodBase>().Concat(type.GetConstructors(Every)).Where(m => m.Name == name).ToList();
        // Generic arguments contain commas only inside brackets, which the short names do not have.
        var exact = named.Where(m => string.Join(",", m.GetParameters().Select(p => p.ParameterType.Name)) == args).ToList();
        return exact.Count == 1 ? exact[0] : exact.Count == 0 && named.Count == 1 ? named[0] : null;
    }

    internal static void ReadList()
    {
        string orders = Resource("orders.tsv"), stores = Resource("stores.tsv");
        var types = typeof(Thing).Assembly.GetTypes();
        var chosen = new Dictionary<MethodBase, (Kind Kind, FieldInfo[] Statics)>(); var roots = new List<(MethodInfo Root, (Kind, FieldInfo[]) How)>();
        FieldInfo? Field(string name)
        {
            int dot = name.LastIndexOf('.'); string type = name[..dot], field = name[(dot + 1)..];
            var found = types.Where(t => (t.FullName == type || t.Name == type) && t.GetField(field, Every) != null).Select(t => t.GetField(field, Every)!).ToList();
            if (found.Count == 1) return found[0];
            Unknown.Add(name); return null;
        }
        foreach (var line in orders.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.TrimEnd('\r').Split('\t'); if (parts[0].Length == 0 || parts[0][0] == '#') continue;
            if (Parse(parts[0]) is not { } method) { Unknown.Add(parts[0]); continue; }
            var kind = parts.Length < 2 || parts[1] == "" ? Kind.Send : Enum.Parse<Kind>(parts[1], ignoreCase: true);
            var how = (kind, parts.Length > 2 ? parts[2].Split(',').Select(Field).OfType<FieldInfo>().ToArray() : Array.Empty<FieldInfo>());
            if (!method.IsAbstract) chosen[method] = how;
            // Whoever names a virtual method means every version of it.
            if (method is MethodInfo { IsVirtual: true, IsFinal: false } named) roots.Add((named, how));
            if (method is MethodInfo { IsVirtual: true, IsFinal: false } root)
                foreach (var type in types)
                    if (type != root.DeclaringType && root.DeclaringType!.IsAssignableFrom(type) && !type.IsInterface)
                        foreach (var version in Versions(type, root)) chosen.TryAdd(version, how);
        }
        // The same step in a class of another mod.
        foreach (var (root, how) in roots) foreach (var version in VersionsInMods(root)) chosen.TryAdd(version, how);
        // The mod's own commands: static methods that the guest calls by name and the host carries out.
        foreach (var method in typeof(Commands).GetMethods(Every).Where(m => m.GetCustomAttribute<CommandAttribute>() != null))
        { chosen[method] = (method.GetCustomAttribute<CommandAttribute>()!.Wait ? Kind.Wait : Kind.Send, Array.Empty<FieldInfo>()); commands[method.Name] = null!; }
        foreach (var (method, (kind, statics)) in chosen.Where(c => c.Key.GetMethodBody() != null && !c.Key.ContainsGenericParameters).OrderBy(c => c.Key.Module == typeof(Thing).Module ? -1 : mods.IndexOf(c.Key.Module.Assembly) is >= 0 and var place ? place + 1 : 0).ThenBy(c => c.Key.MetadataToken))
        {
            var order = new Order(all.Count, method, kind, statics); all.Add(order);
            if (commands.ContainsKey(method.Name) && method.DeclaringType == typeof(Commands)) commands[method.Name] = order; else byMethod[method] = order;
        }
        // Only asks a question; the version it goes on with is caught.
        foreach (var name in new[] { "RimWorld.Building_GeneExtractor::SelectPawn(Pawn)" }) if (Parse(name) is { } asks) byMethod.Remove(asks);
        foreach (var line in stores.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.TrimEnd('\r').Split('\t');
            if (Parse(parts[0]) is not { } method) { Unknown.Add(parts[0]); continue; }
            if (byMethod.ContainsKey(method) || method.ContainsGenericParameters || Field(parts[1]) is not { } field) continue;
            if (!storing.TryGetValue(method, out var fields)) storing[method] = fields = new();
            fields.Add(field);
        }
        foreach (var field in storing.Values.SelectMany(f => f).Distinct().OrderBy(f => f.MetadataToken)) { storeIndex[field] = storeFields.Count; storeFields.Add(field); }
        storesOfGame = storeFields.Count; uint hash = 2166136261;
        // Git may give the lists Windows line ends; that must not make two copies of the same source refuse each other.
        foreach (char c in orders + stores) if (c != '\r') unchecked { hash = (hash ^ c) * 16777619; }
        ListHash = hash;
        KeepWhole(byMethod.Keys.Concat(storing.Keys));
        foreach (var name in Unknown) RimCoopMod.Complain("not found in this version of the game: " + name);
    }

    static int storesOfGame;
    static List<(Type Type, MethodInfo[] Own)>? modTypes;
    static IEnumerable<MethodBase> VersionsInMods(MethodInfo root)
    {
        modTypes ??= mods.SelectMany(TypesOf).Where(t => !t.IsInterface && !t.ContainsGenericParameters).Select(t => (t, t.GetMethods(Every).Where(m => m.IsVirtual && !m.IsAbstract).ToArray())).ToList();
        var home = root.DeclaringType!; var first = root.GetBaseDefinition();
        foreach (var (type, own) in modTypes)
        {
            if (!home.IsAssignableFrom(type)) continue;
            if (home.IsInterface) { foreach (var one in Versions(type, root)) yield return one; continue; }
            foreach (var one in own) if (one.Name == root.Name && one.GetBaseDefinition() == first) yield return one;
        }
    }
    internal static Type[] TypesOf(Assembly assembly) { try { return assembly.GetTypes(); } catch (ReflectionTypeLoadException e) { return e.Types.Where(t => t != null).ToArray()!; } }

    static IEnumerable<MethodBase> Versions(Type type, MethodInfo root) => root.DeclaringType!.IsInterface
        ? (type.IsAbstract && type.IsInterface ? Array.Empty<MethodInfo>() : type.GetInterfaceMap(root.DeclaringType).TargetMethods.Where((_, i) => type.GetInterfaceMap(root.DeclaringType).InterfaceMethods[i] == root)).Where(m => m.DeclaringType == type)
        : type.GetMethods(Every).Where(m => m.IsVirtual && !m.IsAbstract && m.Name == root.Name && m.GetBaseDefinition() == root.GetBaseDefinition());

    /// <summary>
    /// Short methods are copied into their callers when the game gets warm, and a copy cannot be caught.
    /// This has to happen before the interface runs for the first time.
    /// </summary>
    static void KeepWhole(IEnumerable<MethodBase> methods)
    {
        var triple = typeof(Harmony).Assembly.GetType("MonoMod.Core.Platforms.PlatformTriple")?.GetProperty("Current", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null);
        var keep = triple?.GetType().GetMethod("TryDisableInlining", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (keep == null) { RimCoopMod.Complain("this Harmony cannot keep methods from being inlined"); return; }
        foreach (var method in methods)
            try { if (keep.Invoke(triple, new object?[] { method, default(RuntimeMethodHandle) }) is false) throw new NotSupportedException(); }
            catch (Exception e) { RimCoopMod.Complain($"{method.DeclaringType}::{method.Name} may be inlined: {e.Message}"); }
    }

    // ---- guest: catching

    /// <summary>Only a guest's game is changed, and only for as long as it is one.</summary>
    internal static void Arm()
    {
        if (armed) return;
        armed = true;
        long start = System.Diagnostics.Stopwatch.GetTimestamp(); int failed = 0;
        void Patch(MethodBase method, HarmonyMethod? prefix, HarmonyMethod? transpiler)
        {
            try { harmony.Patch(method, prefix: prefix, transpiler: transpiler); }
            catch (Exception e) { failed++; RimCoopMod.Complain($"cannot catch {method.DeclaringType}::{method.Name}: {e.InnerException?.Message ?? e.Message}"); }
        }
        // Before every other change to these methods: what has been sent must not also run here.
        var how = new Dictionary<Kind, HarmonyMethod>();
        foreach (var (kind, name) in new[] { (Kind.Send, nameof(Forward)), (Kind.True, nameof(ForwardTrue)), (Kind.Echo, nameof(ForwardEcho)), (Kind.Wait, nameof(ForwardWait)), (Kind.Host, nameof(Forward)), (Kind.Quiet, nameof(Forward)) }) how[kind] = new HarmonyMethod(typeof(Orders), name) { priority = Priority.First };
        var echoed = new HarmonyMethod(typeof(Orders), nameof(Echoed)); var waitVoid = new HarmonyMethod(typeof(Orders), nameof(ForwardWaitVoid)) { priority = Priority.First };
        foreach (var (method, order) in byMethod)
        {
            // Can be asked for by the host only.
            if (order.Method.DeclaringType!.ContainsGenericParameters) continue;
            bool isVoid = method is not MethodInfo { ReturnType: var type } || type == typeof(void);
            Patch(method, order.Kind == Kind.Wait && isVoid ? waitVoid : how[order.Kind], null);
            if (order.Kind == Kind.Echo) try { harmony.Patch(method, finalizer: echoed); } catch (Exception e) { failed++; RimCoopMod.Complain($"cannot catch the end of {order.Name}: {e.Message}"); }
        }
        var note = new HarmonyMethod(typeof(Orders), nameof(NoteStores));
        foreach (var method in storing.Keys) Patch(method, null, note);
        RimCoopMod.Say($"{all.Count} orders and {storing.Count} places that set values are watched ({failed} failed), {System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds:N0} ms");
    }

    internal static void Disarm() { if (!armed) return; harmony.UnpatchAll(harmony.Id); armed = false; Reset(); }
    internal static void Reset() { pending.Clear(); local.Clear(); Commands.Reset(); foreach (var order in all) { order.Stroke = null; order.LastSelf = null; } }

    /// <summary>Set while the replica takes over what the host sent: then the same methods are only the game keeping itself in order.</summary>
    internal static bool Applying;

    /// <summary>Set while the interface only works out what to show: nothing it calls then is the player's wish.</summary>
    internal static int Muted;
    /// <summary>A mod is just making something that belongs to this game alone, and fills it by the game's own methods.</summary>
    internal static int Making;
    /// <summary>Set while the player's interface runs. Outside of it nobody has pressed anything.</summary>
    internal static bool Interface;

    enum Verdict { Run, Skip, Sent }

    /// <summary>False: do not run it here.</summary>
    static bool Forward(MethodBase __originalMethod, object? __instance, object?[] __args) => Catch(__originalMethod, __instance, __args) == Verdict.Run;
    static bool ForwardTrue(MethodBase __originalMethod, object? __instance, object?[] __args, ref bool __result)
    {
        if (Catch(__originalMethod, __instance, __args) == Verdict.Run) return true;
        __result = true;
        return false;
    }
    /// <summary>Runs here as well; whatever it calls in turn has been sent with it.</summary>
    static bool ForwardEcho(MethodBase __originalMethod, object? __instance, object?[] __args, out bool __state)
    {
        var verdict = Catch(__originalMethod, __instance, __args);
        __state = verdict == Verdict.Sent && !Applying;
        if (__state) Applying = true;
        return verdict != Verdict.Skip;
    }
    static void Echoed(bool __state) { if (__state) Applying = false; }
    static bool ForwardWait(MethodBase __originalMethod, object? __instance, object?[] __args, ref object? __result)
    {
        if (Catch(__originalMethod, __instance, __args) is var verdict && verdict == Verdict.Run) return true;
        var type = ((MethodInfo)__originalMethod).ReturnType;
        __result = verdict == Verdict.Sent && answered && answer.Result is { } value && type.IsInstanceOfType(value) ? value : type.IsValueType ? Activator.CreateInstance(type) : null;
        TakeOuts(byMethod[__originalMethod], __args, verdict);
        return false;
    }
    static bool ForwardWaitVoid(MethodBase __originalMethod, object? __instance, object?[] __args)
    {
        var verdict = Catch(__originalMethod, __instance, __args); if (verdict == Verdict.Run) return true;
        TakeOuts(byMethod[__originalMethod], __args, verdict);
        return false;
    }
    static void TakeOuts(Order order, object?[] args, Verdict verdict)
    {
        if (verdict != Verdict.Sent || !answered) return;
        for (int i = 0, n = 0; i < args.Length; i++) if (order.Parameters[i].ParameterType.IsByRef && n < answer.Outs.Count) args[i] = answer.Outs[n++];
    }

    internal static bool Catches => Session.IsReplica && !Applying && Session.Stage != Stage.Loading && Scribe.mode == LoadSaveMode.Inactive && Current.ProgramState == ProgramState.Playing;

    /// <summary>Calls that came from somewhere else than the interface, for the test.</summary>
    internal static readonly Dictionary<string, int> Unprompted = new();
    internal static int Unchanged, Repeated;
    /// <summary>What was changed in objects that only this game has, for the test.</summary>
    internal static readonly Dictionary<string, int> OnlyHere = new();
    static void Here(string what) => OnlyHere[what] = OnlyHere.GetValueOrDefault(what) + 1;

    static Verdict Catch(MethodBase method, object? self, object?[] args)
    {
        if (!byMethod.TryGetValue(method, out var order)) { RimCoopMod.Complain("unlisted order " + method); return Verdict.Skip; }
        if (order.Kind == Kind.Quiet) return Session.IsReplica ? Verdict.Skip : Verdict.Run;
        if (!Catches) return Verdict.Run;
        return Decide(order, self, args);
    }

    static Verdict Decide(Order order, object? self, object?[] args)
    {
        if (Making > 0) return Verdict.Run;
        if (order.FromMod)
        {
            if (!(ByHand || order.Pressed && JustPressed) || Muted > 0 || order.Local) return Verdict.Run;
            if (order.Kind == Kind.Host) { Messages.Message("RimCoop.HostOnly".Translate(), MessageTypeDefOf.RejectInput, historical: false); return Verdict.Skip; }
            if (Session.Stage == Stage.Playing && IsDraft(self)) { Here($"{order.Name} of a draft"); return Verdict.Run; }
            if (IsUpkeep(order, self, args)) return Verdict.Run;
        }
        if (IsUnchanged(order, self, args)) { Unchanged++; return Verdict.Skip; }
        if (IsOnlyHere(self)) { Here($"{order.Name} of {self!.GetType().Name}"); return Verdict.Run; }
        if (Session.Stage != Stage.Playing || Muted > 0) return Verdict.Skip;
        if (!Interface) { Unprompted[order.Name] = Unprompted.GetValueOrDefault(order.Name) + 1; return Verdict.Skip; }
        if (order.IsDesignator) return Intents.Designate((Designator)self!, order, args) ? Verdict.Sent : Verdict.Run;
        Specials.BeforeSending(order, self, args);
        if (!Call(order, self, args)) return Verdict.Skip;
        Specials.AfterSending(order, self, args);
        return Verdict.Sent;
    }

    /// <summary>Many controls set their value again in every frame, whether somebody moved them or not.</summary>
    static bool IsUnchanged(Order order, object? self, object?[] args)
    {
        if (self is Gene_Resource resource && order.Method.Name == nameof(Gene_Resource.SetTargetValuePct)) return Mathf.Abs(resource.targetValue / resource.Max - (float)args[0]!) < 0.0005f;
        if (self is Pawn_FoodRestrictionTracker feeding && order.Method.Name == nameof(Pawn_FoodRestrictionTracker.SetBabyFoodAllowed)) return feeding.BabyFoodAllowed((ThingDef)args[0]!) == (bool)args[1]!;
        if (order.Getter == null || self == null) return false;
        // What was sent a moment ago may not have come back yet, so what is shown here is not what the host has.
        if (ReferenceEquals(order.LastSelf, self) && System.Diagnostics.Stopwatch.GetElapsedTime(order.LastAt).TotalSeconds < 1.5 && order.Kind != Kind.Echo) return false;
        object? now;
        try { now = order.Getter.Invoke(self, null); } catch { return false; }
        return now is float a && args[0] is float b ? Mathf.Abs(a - b) < 0.0005f : Equals(now, args[0]);
    }

    static readonly ConditionalWeakTable<object, object> local = new();
    static readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
    /// <summary>Some filters, settings and bills exist only in a window of this game, and the interface fills them with the same methods.</summary>
    static bool IsOnlyHere(object? self)
    {
        if (self is null or Window or Gizmo or InspectTabBase or WorldComponent or GameComponent || !(self is IExposable or ILoadReferenceable or ThingComp)) return false;
        if (self is Thing thing) return !Known.Has(thing);
        if (local.TryGetValue(self, out var until) && (long)until > clock.ElapsedMilliseconds) return true;
        if (Codec.CanName(self)) return false;
        local.AddOrUpdate(self, clock.ElapsedMilliseconds + 1000);
        return true;
    }

    internal static int Calls, Stores, Failed;
    /// <summary>For the test: every order as it is given.</summary>
    internal static Action<string>? Watch;

    /// <summary>One of the mod's own commands.</summary>
    internal static object? Give(string command, params object?[] args)
    {
        var order = commands[command];
        if (order.Kind != Kind.Wait) { Call(order, null, args); return null; }
        return Call(order, null, args) && answered ? answer.Result : null;
    }

    internal static bool Call(Order order, object? self, object?[] args)
    {
        Flush();
        bool sent = Ask(Act.Call, codec =>
        {
            codec.Out.Write((ushort)order.Index);
            codec.Write(self);
            for (int i = 0; i < args.Length; i++) codec.Write(order.Parameters[i].IsOut ? null : args[i]);
            // What is only this player's own affair may be about somebody whom the host does not know.
            foreach (var field in order.Statics) { var value = field.GetValue(null); codec.Write(order.FromMod && value is Thing or ThingComp && !Codec.CanName(value) ? null : value); }
        }, order.Name, order, self, args);
        if (sent) Calls++;
        if (sent && order.Kind == Kind.Wait) Wait(order.Name);
        return sent;
    }

    /// <summary>False when there is nothing to send, because it cannot be said or because it was said just now.</summary>
    internal static bool Ask(Act act, Action<Codec> write, string what, Order? order = null, object? self = null, object?[]? args = null)
    {
        var body = new MemoryStream(); Codec codec; int from;
        try
        {
            using var w = new BinaryWriter(body, Encoding.UTF8, leaveOpen: true);
            codec = new Codec(w);
            WriteScene(codec, OnceOnly.IsButton(order, self)); if (act == Act.Call) { PermitButton.Restore(self, args ?? Array.Empty<object?>()); var looked = Conditions.Look(order, self, args ?? Array.Empty<object?>()); w.Write((ushort)looked.Length); w.Write(looked); }
            w.Flush(); from = (int)body.Length;
            write(codec);
        }
        catch (Codec.Problem problem)
        {
            Failed++;
            RimCoopMod.Complain($"{what} cannot be sent: {problem.Message}");
            Messages.Message("RimCoop.NotYet".Translate(), MessageTypeDefOf.RejectInput, historical: false);
            return false;
        }
        if (order != null)
        {
            // While the button is held, lists that can be painted over ask for the same thing in every frame.
            if (!Input.GetMouseButton(0) || Event.current?.type == EventType.MouseDown) order.Stroke = null;
            var said = body.GetBuffer().AsSpan(from, (int)body.Length - from);
            if (order.Stroke != null && said.SequenceEqual(order.Stroke)) { Repeated++; return false; }
            order.Stroke = Input.GetMouseButton(0) ? said.ToArray() : null;
            order.LastSelf = self; order.LastAt = System.Diagnostics.Stopwatch.GetTimestamp();
        }
        Watch?.Invoke($"{what} {body.Length} bytes{(codec.Copied.Count > 0 ? ", copied " + string.Join(",", codec.Copied.GroupBy(c => c).Select(g => g.Count() > 1 ? $"{g.Key}x{g.Count()}" : g.Key)) : "")}");
        Intents.Ask(act, w => WriteBody(w, body));
        return true;
    }

    // ---- waiting for an answer

    static bool waiting, answered; static int awaited; static (object? Result, List<object?> Outs) answer = (null, new());
    internal static int Waits; internal static double WaitWorstMs;

    /// <summary>
    /// For the few steps that go on with what came out: the game stands still until the host has answered,
    /// a few hundredths of a second. When the host is saving it takes longer, but giving up would be worse:
    /// the order is done all the same, and the player would give it a second time.
    /// </summary>
    static void Wait(string what)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp(); waiting = true; answered = false; awaited = Intents.Asked; answer = (null, new());
        try
        {
            while (!answered && Session.Stage == Stage.Playing) { Session.Listen(); if (!answered) System.Threading.Thread.Sleep(1); }
        }
        finally { waiting = false; }
        Waits++; WaitWorstMs = Math.Max(WaitWorstMs, System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        if (!answered) { RimCoopMod.Complain("no answer to " + what); Messages.Message("RimCoop.NoAnswer".Translate(), MessageTypeDefOf.RejectInput, historical: false); }
    }

    internal static void Hear(BinaryReader r)
    {
        int number = r.ReadInt32(); r = ReadBody(r); var codec = new Codec(r);
        var result = codec.Read(optional: true); var outs = new List<object?>(); for (int n = r.ReadByte(); n > 0; n--) outs.Add(codec.Read(optional: true));
        if (waiting && number == awaited) { answer = (result, outs); answered = true; }
    }
    /// <summary>The order was refused, so there will be no answer.</summary>
    internal static void HearNo(int number) { if (waiting && number == awaited) answered = true; }

    internal static void WriteBody(BinaryWriter w, MemoryStream body)
    {
        bool pack = body.Length > 1500; w.Write(pack);
        if (pack) w.WriteBlock(body.ToArray()); else w.Write(body.GetBuffer(), 0, (int)body.Length);
    }
    internal static BinaryReader ReadBody(BinaryReader r) => r.ReadBoolean() ? new BinaryReader(new MemoryStream(r.ReadBlock(Session.IsReplica ? Packing.MaxUnpacked : Packing.MaxOrder), writable: false)) : r;

    static int askedIn = -1;
    /// <summary>What the guest has selected, where the mouse is, and which map is on the screen.</summary>
    /// <param name="button">The order is what a button of the selected things does.</param>
    static void WriteScene(Codec codec, bool button)
    {
        var w = codec.Out;
        w.Write(Find.CurrentMap?.uniqueID ?? -1);
        w.Write((byte)((Intents.Queueing ? 1 : 0) | (WorldRendererUtility.WorldSelected ? 2 : 0) | (button ? 4 : 0) | (askedIn == Time.frameCount ? 8 : 0))); askedIn = Time.frameCount;
        var mouse = Current.ProgramState == ProgramState.Playing && Find.CurrentMap != null ? UI.MouseMapPosition() : default;
        w.Write(mouse.x); w.Write(mouse.z);
        foreach (var chosen in new[] { Find.Selector.selected, Find.WorldSelector.selected.Cast<object>().ToList() })
        {
            var known = chosen.Where(o => o is ILoadReferenceable item && Known.Has(item)).ToList();
            w.Write((ushort)known.Count); foreach (var one in known) codec.Write(one);
        }
        codec.Write(Find.WorldSelector.selectedTile);
    }

    // ---- guest: values set directly

    static readonly Dictionary<(object Owner, int Field), object?> pending = new(new ByOwner());
    sealed class ByOwner : IEqualityComparer<(object Owner, int Field)>
    {
        public bool Equals((object Owner, int Field) a, (object Owner, int Field) b) => ReferenceEquals(a.Owner, b.Owner) && a.Field == b.Field;
        public int GetHashCode((object Owner, int Field) key) => RuntimeHelpers.GetHashCode(key.Owner) * 31 + key.Field;
    }

    /// <summary>Remembers a value just before the interface may change it.</summary>
    static IEnumerable<CodeInstruction> NoteStores(IEnumerable<CodeInstruction> code, ILGenerator generator, MethodBase original)
    {
        var fields = storing[original]; var note = AccessTools.Method(typeof(Orders), nameof(Note)); bool constrained = false;
        // Lists are changed after they are only read. Those of the game have methods for that, which are listed.
        static bool IsPlain(object? operand) => operand is not FieldInfo { FieldType: var type } field || type.IsValueType || !typeof(System.Collections.IEnumerable).IsAssignableFrom(type) || type == typeof(string) || storeIndex.GetValueOrDefault(field) < storesOfGame;
        foreach (var step in code)
        {
            if (step.operand is MethodInfo rule && (step.opcode == OpCodes.Call || step.opcode == OpCodes.Callvirt) && !constrained && atCall.TryGetValue((original, rule), out var asked))
            { yield return new CodeInstruction(OpCodes.Call, Stub(asked, step.opcode == OpCodes.Callvirt)) { labels = step.labels.ToList(), blocks = step.blocks.ToList() }; continue; }
            constrained = step.opcode == OpCodes.Constrained;
            // A list that a property hands out, and values that belong to nobody.
            var via = (step.opcode == OpCodes.Call || step.opcode == OpCodes.Callvirt) && !constrained && step.operand is MethodInfo getter && getter.GetParameters().Length == 0 ? ModScan.Behind(getter) : null;
            if (step.operand is FieldInfo { IsStatic: true } common && (step.opcode == OpCodes.Stsfld || step.opcode == OpCodes.Ldsflda || step.opcode == OpCodes.Ldsfld && !IsPlain(common)) || via is { IsStatic: true } && (common = via) != null)
            {
                if (fields.Contains(common) && storeIndex.TryGetValue(common, out int place))
                {
                    yield return new CodeInstruction(OpCodes.Ldnull) { labels = step.labels.ToList(), blocks = step.blocks.Where(b => b.blockType != ExceptionBlockType.EndExceptionBlock).ToList() }; step.labels.Clear(); step.blocks.RemoveAll(b => b.blockType != ExceptionBlockType.EndExceptionBlock);
                    yield return new CodeInstruction(OpCodes.Ldc_I4, place); yield return new CodeInstruction(OpCodes.Call, note);
                }
                yield return step; continue;
            }
            if (via is { DeclaringType.IsValueType: false } && fields.Contains(via) && storeIndex.TryGetValue(via, out int inside))
            {
                yield return new CodeInstruction(OpCodes.Dup) { labels = step.labels.ToList(), blocks = step.blocks.Where(b => b.blockType != ExceptionBlockType.EndExceptionBlock).ToList() }; step.labels.Clear(); step.blocks.RemoveAll(b => b.blockType != ExceptionBlockType.EndExceptionBlock);
                yield return new CodeInstruction(OpCodes.Ldc_I4, inside); yield return new CodeInstruction(OpCodes.Call, note);
                yield return step; continue;
            }
            if ((step.opcode == OpCodes.Stfld || step.opcode == OpCodes.Ldflda || step.opcode == OpCodes.Ldfld && !IsPlain(step.operand)) && step.operand is FieldInfo field && !field.DeclaringType!.IsValueType && fields.Contains(field) && storeIndex.TryGetValue(field, out int index))
            {
                var labels = step.labels.ToList(); step.labels.Clear();
                LocalBuilder? value = null;
                if (step.opcode == OpCodes.Stfld) { value = generator.DeclareLocal(field.FieldType); yield return new CodeInstruction(OpCodes.Stloc, value) { labels = labels }; labels = new(); }
                yield return new CodeInstruction(OpCodes.Dup) { labels = labels };
                yield return new CodeInstruction(OpCodes.Ldc_I4, index);
                yield return new CodeInstruction(OpCodes.Call, note);
                if (value != null) yield return new CodeInstruction(OpCodes.Ldloc, value);
            }
            yield return step;
        }
    }

    /// <summary>Stands for the owner of a value that belongs to nobody.</summary>
    static readonly object nobody = new();

    internal static void Note(object? owner, int field)
    {
        if (owner is Def || !Catches || Muted > 0 || Session.Stage != Stage.Playing || field >= storesOfGame && !HeldOrByHand) return;
        if (owner == null) { if (!storeFields[field].IsStatic) return; owner = nobody; }
        if (!pending.ContainsKey((owner, field))) { var value = storeFields[field].GetValue(owner); pending.Add((owner, field), field < storesOfGame ? value : Remember(value)); }
    }

    /// <summary>For the tests: what a page does that sets the value itself.</summary>
    internal static void SetByHand(object? owner, FieldInfo field, object? value) { if (!storeIndex.TryGetValue(field, out int at)) throw new Exception(field.Name + " is not sent"); Note(owner, at); field.SetValue(owner, value); }

    /// <summary>Sends the values that are different now. Called before the next order, so that the host sees both in the order in which they were given.</summary>
    /// <param name="over">The interface has run to its end. Before that a place that may still set a value stays noted: the game can give an order first and set the value after it.</param>
    internal static void Flush(bool over = false)
    {
        Commands.Flush();
        if (pending.Count == 0) return;
        if (Session.Stage != Stage.Playing) { pending.Clear(); return; }
        var noted = pending.ToList(); pending.Clear();
        foreach (var ((owner, index), before) in noted)
        {
            var field = storeFields[index]; var now = field.GetValue(owner);
            if (!over && SameAs(before, now)) { pending.TryAdd((owner, index), before); continue; }
            if (SameAs(before, now) || before is float a && now is float b && Mathf.Abs(a - b) < 0.00001f) continue;
            if (!ReferenceEquals(owner, nobody) && !Codec.CanName(owner)) { Here($"{field.DeclaringType!.Name}.{field.Name}"); continue; }
            Stores++; Specials.Stored(field);
            Ask(Act.Store, codec => { codec.Out.Write((ushort)index); AsBefore(field, owner, before, now, value => { codec.Write(ReferenceEquals(owner, nobody) ? null : owner); codec.Write(value); }); }, $"{field.DeclaringType!.Name}.{field.Name} = {now.ToStringSafe()}");
        }
    }

    // ---- host

    internal static Scene ReadScene(Codec codec, BinaryReader r)
    {
        var scene = new Scene { Map = r.ReadInt32() }; byte flags = r.ReadByte();
        scene.Queue = (flags & 1) != 0; scene.World = (flags & 2) != 0; scene.Button = (flags & 4) != 0; scene.Again = (flags & 8) != 0;
        scene.Mouse = new Vector3(r.ReadSingle(), 0, r.ReadSingle());
        for (int n = r.ReadUInt16(); n > 0; n--) if (codec.Read(optional: true) is { } one) scene.Selected.Add(one);
        for (int n = r.ReadUInt16(); n > 0; n--) if (codec.Read(optional: true) is WorldObject one) scene.WorldSelected.Add(one);
        scene.Tile = (PlanetTile)codec.Read()!;
        return scene;
    }

    internal sealed class Scene
    {
        internal int Map; /* Again: it belongs to the same click as the order before. */ internal bool Queue, World, Button, Again; internal Vector3 Mouse; internal PlanetTile Tile;
        internal readonly List<object> Selected = new(); internal readonly List<WorldObject> WorldSelected = new();
    }

    internal static readonly Dictionary<string, int> DoneByName = new();
    internal static string Last = "";

    /// <summary>Destroyed a moment ago, but still remembered. A dead pawn can be meant all the same.</summary>
    static bool IsGone(object? what) => (what as Thing ?? (what as ThingComp)?.parent) is { Destroyed: true } and not Pawn;

    /// <summary>Does what the guest's interface would have done. Whatever is wrong with the message ends here, before anything has changed.</summary>
    /// <param name="reply">Writes what came out, when the guest waits for it.</param>
    /// <param name="button">The guest pressed a button of what is selected.</param>
    internal static void Do(BinaryReader r, Codec codec, bool button, byte[] looked, out Action<Codec>? reply, out bool settling)
    {
        int index = r.ReadUInt16(); if (index >= all.Count) throw new Codec.Problem("order " + index);
        var order = all[index]; Last = order.Name; reply = null; 
        // Those whose new value the guest shows already. Its next click counts on from there.
        settling = order.Kind == Kind.Echo || order.Method.DeclaringType == typeof(Pawn_WorkSettings) && order.Method.Name == nameof(Pawn_WorkSettings.SetPriority);
        // What belongs to this order has to hear of it, even when it cannot be read any more.
        Conditions.Note(order, Conditions.Fate.Refused);
        var self = codec.Read(); var args = new object?[order.Parameters.Length];
        for (int i = 0; i < args.Length; i++) args[i] = codec.Read();
        var statics = order.Statics.Select(_ => codec.Read()).ToArray();
        if (!order.Method.IsStatic && (self == null || !order.Method.DeclaringType!.IsInstanceOfType(self))) throw new Codec.Problem($"{order.Name} on {self ?? "nothing"}");
        LocalIds.StopReplacing();
        bool meant = OnceOnly.Meant(order, self, args.Concat(statics)); var before = Conditions.Before(order);
        // Two players buy different things for the same price: the thing says what is meant twice, not the price.
        if (before == Conditions.Fate.Done) meant = false; else if (before != Conditions.Fate.Unknown) { OnceOnly.No(); meant = true; }
        Conditions.Note(order, meant ? Conditions.Fate.Dropped : Conditions.Fate.Refused);
        if (!meant && (IsGone(self) || args.Any(IsGone))) throw new RemoteHand.Refusal("RimCoop.Changed");
        // The guest stands still until it hears something.
        if (order.Kind == Kind.Wait) reply = answer => { answer.Write(null); answer.Out.Write((byte)0); };
        if (meant) { if (order.Kind == Kind.Wait) reply = OnceOnly.TwinReply ?? reply; return; }
        if (button) { bool grouped = OnceOnly.Grouped(order.Method); if (OnceOnly.Usable(order.Method, self) != true) { OnceOnly.Gone++; if (OnceOnly.Repeated || grouped) return; throw new RemoteHand.Refusal("RimCoop.Changed", "a button that is gone"); } }
        DoneByName[order.Name] = DoneByName.GetValueOrDefault(order.Name) + 1;
        var marks = order.FromMod ? Marks.Before(order.Method) : null; if (order.FromMod) Upkeep.FinishHiveMoves(order);
        for (int i = 0; i < statics.Length; i++) statics[i] = Exchange(order.Statics[i], statics[i]);
        try
        {
            if (!Conditions.Hold(order, self, args, Conditions.Read(looked, order)) || !Specials.StillPossible(order, self, args)) return;
            Conditions.Note(order, Conditions.Fate.Done);
            var watched = order.FromMod ? Upkeep.BeforeOrder(self) : null;
            object? result = order.Method is MethodInfo method ? Exactly(method, self, args) : null;
            Specials.Done(order, self, args); if (order.FromMod) { Upkeep.MoveHiveUnits(order, self); Upkeep.AfterOrder(watched); }
            if (order.Kind == Kind.Wait)
                reply = to =>
                {
                    to.Write(result); var outs = args.Where((_, i) => order.Parameters[i].ParameterType.IsByRef).ToList();
                    to.Out.Write((byte)outs.Count); foreach (var one in outs) to.Write(one);
                };
        }
        catch (TargetInvocationException e) when (e.InnerException != null) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.InnerException); }
        finally { for (int i = 0; i < statics.Length; i++) Exchange(order.Statics[i], statics[i]); Marks.After(marks); }
    }

    static readonly Dictionary<MethodInfo, Func<object, object?[], object?>> exact = new();
    /// <summary>
    /// The guest's game was about to run this very method, perhaps the one that a class further down calls
    /// after asking a question. Calling it the usual way would start again with the question.
    /// </summary>
    static object? Exactly(MethodInfo method, object? self, object?[] args)
    {
        if (self == null || !method.IsVirtual || method.IsFinal || method.GetParameters().Any(p => p.ParameterType.IsByRef) || method.DeclaringType == self.GetType()) return method.Invoke(self, args);
        if (!exact.TryGetValue(method, out var call))
        {
            var body = new DynamicMethod("Exactly", typeof(object), new[] { typeof(object), typeof(object[]) }, typeof(Orders).Module, true); var il = body.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, method.DeclaringType!);
            var parameters = method.GetParameters();
            for (int i = 0; i < parameters.Length; i++) { il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4, i); il.Emit(OpCodes.Ldelem_Ref); il.Emit(OpCodes.Unbox_Any, parameters[i].ParameterType); }
            il.Emit(OpCodes.Call, method);
            if (method.ReturnType == typeof(void)) il.Emit(OpCodes.Ldnull); else if (method.ReturnType.IsValueType) il.Emit(OpCodes.Box, method.ReturnType);
            il.Emit(OpCodes.Ret);
            exact[method] = call = body.CreateDelegate<Func<object, object?[], object?>>();
        }
        return call(self, args);
    }

    /// <summary>Puts a value into a static of the game and returns what was there. Lists keep their identity.</summary>
    static object? Exchange(FieldInfo field, object? value)
    {
        var now = field.GetValue(null);
        if (now is System.Collections.IList list && value is System.Collections.IEnumerable items)
        {
            var before = list.Cast<object?>().ToList(); var after = items.Cast<object?>().ToList();
            list.Clear(); foreach (var one in after) list.Add(one);
            return before;
        }
        field.SetValue(null, value);
        return now;
    }

    internal static void Set(BinaryReader r, Codec codec)
    {
        int index = r.ReadUInt16(); if (index >= storeFields.Count) throw new Codec.Problem("field " + index);
        var field = storeFields[index]; Last = field.DeclaringType!.Name + "." + field.Name;
        var owner = codec.Read(); var value = codec.Read();
        if (owner == null ? !field.IsStatic : !field.DeclaringType.IsInstanceOfType(owner)) throw new Codec.Problem($"{Last} of {owner ?? "nothing"}");
        DoneByName[Last] = DoneByName.GetValueOrDefault(Last) + 1;
        if (index < storesOfGame) field.SetValue(owner, value); else Put(field, owner!, value);
        Specials.Stored(field);
    }
}
