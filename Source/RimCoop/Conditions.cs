using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace RimCoop;

/// <summary>
/// Windows, menus and dialogs of other mods look once whether something can be done, when they draw it, and then do it. With
/// several players somebody else may have been faster. Lists/conditions.tsv says for single orders what has to be so. The guest
/// looks as well when it gives the order, and only what was so there is asked for here: a condition that is written too
/// narrowly never stands in the way of what the player could see and press. Where the condition is exactly what the mod asks
/// before it offers the step, the host always looks: a page or a menu that was opened earlier can still be pressed when the
/// guest has long heard that somebody else was faster.
/// </summary>
internal static class Conditions
{
    enum Kind : byte { Need, Ignore, Must, Skip, Same, Together, After, Each }
    internal enum Fate : byte { Unknown, Done, Refused, Dropped }

    sealed class Check(Kind kind, string text, string otherwise, MethodBase method, Assembly home)
    {
        internal readonly Kind Kind = kind; internal readonly string Text = text, Otherwise = otherwise;
        internal MethodBase? Before; Func<object?, object?[], object?>? rule; bool bad;
        internal object? Ask(object? self, object?[] args)
        {
            if (bad) return null;
            if (rule == null)
                try { rule = new Sentence(Text, home, method).Compile(); }
                catch (Exception e) { bad = true; RimCoopMod.Complain($"a condition for {method.DeclaringType}::{method.Name} cannot be understood: {e.Message} in: {Text}"); return null; }
            // Somebody has nothing in hand, a place in a list is not there: then it is not so.
            try { return rule(self, args); }
            catch (Exception e) when (e is NullReferenceException or ArgumentException or InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException) { return null; }
            catch (Exception e) { RimCoopMod.Say($"a condition for {method.DeclaringType}::{method.Name} cannot be answered: {e.GetType().Name} {e.Message}"); return null; }
        }
        internal bool Holds(object? self, object?[] args) => Ask(self, args) is true;
        /// <summary>What the guest tells about it. The rest the host finds out by itself.</summary>
        internal bool Sent => Kind is Kind.Need or Kind.Ignore or Kind.Same;
        /// <summary>For the test: whether every name in it is there.</summary>
        internal bool Understood() { if (Kind == Kind.Each) return true; if (Kind is Kind.Together or Kind.After) return Before != null; if (Kind == Kind.Same && Otherwise is not ("" or "ignore") && AccessTools.Method(typeof(Words), Otherwise.TrimStart('=')) == null) RimCoopMod.Complain($"a condition for {method.DeclaringType}::{method.Name} cannot be understood: there is no {Otherwise}"); try { new Sentence(Text, home, method).Compile(); return true; } catch (Exception e) { RimCoopMod.Complain($"a condition for {method.DeclaringType}::{method.Name} cannot be understood: {e.Message} in: {Text}"); return false; } }
    }

    static readonly Dictionary<MethodBase, List<Check>> checks = new();
    static readonly HashSet<MethodBase> watched = new();
    internal static int Count => checks.Values.Sum(c => c.Count);

    /// <param name="find">Assembly and method, as in mods.tsv.</param>
    /// <param name="has">Whether that mod is in use.</param>
    internal static void Read(string table, Func<string, Assembly?> has, Func<Assembly, string, MethodBase?> find, Func<MethodBase, bool> isOrder)
    {
        checks.Clear(); watched.Clear(); int unknown = 0;
        foreach (var line in table.Split('\n'))
        {
            var parts = line.TrimEnd('\r').Split('\t'); if (parts.Length < 4 || parts[0].StartsWith('#') || has(parts[0]) is not { } home) continue;
            MethodBase? Named(string text) => find(home, text) ?? Orders.Parse(text);
            if (Named(parts[1]) is not { } method || !isOrder(method)) { unknown++; RimCoopMod.Say($"a condition for something that is no order in this version of {parts[0]}: {parts[1]}"); continue; }
            var check = new Check(Enum.Parse<Kind>(parts[2], ignoreCase: true), parts[3], parts.Length > 4 ? parts[4] : "", method, home);
            if (check.Kind is Kind.Together or Kind.After) { check.Before = Named(parts[3]); if (check.Before == null) { unknown++; RimCoopMod.Say($"not found in this version of {parts[0]}: {parts[3]}"); continue; } watched.Add(check.Before); }
            if (!checks.TryGetValue(method, out var all)) checks[method] = all = new(); all.Add(check);
        }
        // The players of the tests want to know at once, not when somebody happens to press it.
        if (AutoTest.Requested) foreach (var check in checks.Values.SelectMany(c => c)) check.Understood();
        if (checks.Count > 0) RimCoopMod.Say($"{Count} conditions for steps of other mods, {unknown} of them for another version");
    }

    // ---- guest

    static bool Looked(Orders.Order order, object? self) => order.FromMod || order.Method.Module != typeof(Thing).Module && order.Method.Module != typeof(Conditions).Module || self is RoyalTitlePermitWorker && self.GetType().Assembly != typeof(Thing).Assembly;

    /// <summary>What was so here when the player pressed it.</summary>
    internal static byte[] Look(Orders.Order? order, object? self, object?[] args)
    {
        if (order == null || !Looked(order, self)) return Array.Empty<byte>();
        checks.TryGetValue(order.Method, out var all); Orders.Muted++;
        try
        {
            // The click has already sent something else, and that may be just what takes the letter away or uses the permit.
            bool first = sentIn != UnityEngine.Time.frameCount; if (first) { sentIn = UnityEngine.Time.frameCount; sentBy.Clear(); }
            bool before = all?.Exists(c => c.Sent || c.Kind is Kind.Must or Kind.Skip) == true && !sentBy.Add(order.Method.DeclaringType!);
            int marks = (first && HasLetter(self) ? 1 : 0) | (first && all?.Exists(c => c.Kind == Kind.After) != true && CanPay(self, args) != null ? 2 : 0);
            if (marks == 0 && all?.Exists(c => c.Sent) != true) return Array.Empty<byte>();
            var body = new MemoryStream(); using var w = new BinaryWriter(body); w.Write((byte)marks);
            if (all != null) foreach (var check in all)
                if (check.Kind is Kind.Need or Kind.Ignore) w.Write(check.Holds(self, args)); 
                // Another step of this click that is in the list too has changed what the places are counted in, and the host will have done that by then.
                else if (check.Kind == Kind.Same) w.Write(!before && check.Ask(self, args) is { } seen ? Say(seen) : "");
            w.Flush(); return body.ToArray();
        }
        finally { Orders.Muted--; }
    }
    static int sentIn = -1; static readonly HashSet<Type> sentBy = new();

    // ---- host

    internal sealed class Seen { internal byte Marks; internal readonly List<object> Each = new(); }
    internal static Seen? Read(byte[] looked, Orders.Order order)
    {
        if (looked.Length == 0) return null;
        using var r = new BinaryReader(new MemoryStream(looked, writable: false)); var seen = new Seen { Marks = r.ReadByte() };
        if (checks.TryGetValue(order.Method, out var all)) foreach (var check in all) if (check.Kind is Kind.Need or Kind.Ignore) seen.Each.Add(r.ReadBoolean()); else if (check.Kind == Kind.Same) seen.Each.Add(r.ReadString());
        return seen;
    }

    /// <summary>False: there is nothing left to do. Throws when the player has to be told.</summary>
    internal static bool Hold(Orders.Order order, object? self, object?[] args, Seen? seen)
    {
        void No(string what) { Refused++; if (!OnceOnly.Repeated) throw new RemoteHand.Refusal("RimCoop.Changed", what); OnceOnly.No(); }
        if (seen != null && (seen.Marks & 1) != 0 && !HasLetter(self)) { No("a letter that is answered"); return false; }
        if (seen != null && (seen.Marks & 2) != 0 && CanPay(self, args) != true) { No("a permit that is used"); return false; }
        if (!checks.TryGetValue(order.Method, out var all)) return true;
        int n = 0;
        foreach (var check in all)
            switch (check.Kind)
            {
                // What cannot be answered does not stand in the way: another version of the mod may call it something else.
                case Kind.Must: if (check.Ask(self, args) is false) { No(check.Text); return false; } break;
                case Kind.Skip: if (check.Ask(self, args) is false) { Refused++; return false; } break;
                case var _ when check.Sent && seen == null: break;
                case Kind.Need: if ((bool)seen!.Each[n++] && !check.Holds(self, args)) { No(check.Text); return false; } break;
                case Kind.Ignore: if ((bool)seen!.Each[n++] && !check.Holds(self, args)) { Refused++; OnceOnly.No(); return false; } break;
                case Kind.Same:
                    string there = (string)seen!.Each[n++], here = check.Ask(self, args) is { } now ? Say(now) : ""; if (there == here || there == "") break;
                    if (check.Otherwise == "ignore") { Refused++; OnceOnly.No(); return false; }
                    if (check.Otherwise != "") { Refused++; try { AccessTools.Method(typeof(Words), check.Otherwise.TrimStart('=')).Invoke(null, new[] { self, args, there }); } catch (TargetInvocationException e) when (e.InnerException is RemoteHand.Refusal no) { throw no; } return false; }
                    No($"{check.Text}: {there} there, {(here == "" ? "nothing" : here)} here"); return false;
            }
        return true;
    }
    internal static int Refused;

    // ---- what comes in two orders, first the thing and then its price

    static readonly Dictionary<(Guest, int Lane, MethodBase), (Fate Fate, int Click)> fates = new();
    /// <summary>What became of the order that this one belongs to.</summary>
    internal static Fate Before(Orders.Order order)
    {
        if (RemoteHand.Who is not { } who || !checks.TryGetValue(order.Method, out var all) || all.Find(c => c.Before != null) is not { } check) return Fate.Unknown;
        var key = (who, OnceOnly.Lane, check.Before!); var (fate, click) = fates.GetValueOrDefault(key);
        if (check.Kind == Kind.After)
        {
            if (fate == Fate.Refused && (OnceOnly.Lane & 3) == 0) throw new RemoteHand.Refusal("RimCoop.Changed", $" ({check.Before!.Name} was not carried out)");
            return fate == Fate.Done ? Fate.Unknown : fate;
        }
        // Not every click sends both. What was given with another one belongs to something else.
        return click == OnceOnly.Click ? fate : Fate.Unknown;
    }
    internal static void Note(Orders.Order order, Fate fate) { if (RemoteHand.Who is { } who && watched.Contains(order.Method)) fates[(who, OnceOnly.Lane, order.Method)] = (fate, OnceOnly.Click); }
    internal static void Reset() => fates.Clear();

    /// <summary>
    /// The very same order of two players is not one wish given twice, or it is, but what came before it in the same click was
    /// carried out both times: then the second has to be looked at as well.
    /// </summary>
    internal static bool Each(Orders.Order order) => checks.TryGetValue(order.Method, out var all) && all.Exists(c => c.Kind == Kind.Each || c.Kind == Kind.Same && c.Otherwise is not ("" or "ignore") && c.Otherwise[0] != '=');

    // ---- what holds for all mods

    /// <summary>The answer to a letter that is still there. Answers may come in several steps, and after the first of them it may be gone.</summary>
    static bool HasLetter(object? self) => (self as Letter ?? Specials.Inside<Letter>(self)) is { } letter && Find.LetterStack.letters.Contains(letter);

    /// <summary>
    /// Help that a title gives: whether it is free, or there is favour enough for it. What is paid in silver the mods look at
    /// themselves. Null: it is about something else, or cannot be said.
    /// </summary>
    static bool? CanPay(object? self, object?[] args)
    {
        if ((self as RoyalTitlePermitWorker ?? Specials.Inside<RoyalTitlePermitWorker>(self)) is not { } worker) return null;
        var aimed = worker as RoyalTitlePermitWorker_Targeted;
        var pawn = args.OfType<Pawn>().FirstOrDefault() ?? (Specials.Held(self, "pawn") ?? Specials.Held(self, "caller")) as Pawn ?? aimed?.caller;
        var faction = args.OfType<Faction>().FirstOrDefault() ?? Specials.Held(self, "faction") as Faction ?? Codec.Fields(worker.GetType()).Where(f => f.FieldType == typeof(Faction)).Select(f => f.GetValue(worker) as Faction).FirstOrDefault(f => f != null);
        bool? free = args.OfType<bool?>().FirstOrDefault() ?? (Specials.Held(self, "free") ?? Specials.Held(self, "isFree")) as bool? ?? aimed?.free;
        if (pawn?.royalty is not { } royalty || faction == null) return null;
        // Given back or lost by now. Many mods would hand out the goods first and only then look for it.
        if (royalty.GetPermit(worker.def, faction) is not { } permit) return false;
        if (permit.LastUsedTick < 0 || GenTicks.TicksGame - permit.LastUsedTick >= worker.def.CooldownTicks) return true;
        bool paid = free != true && (IsForSilver(worker.def) || worker.def.royalAid != null && royalty.GetFavor(faction) >= worker.def.royalAid.favorCost);
        return paid || free != null ? paid : null;
    }
    static bool IsForSilver(Def def) => def.modExtensions?.Exists(e => AccessTools.Field(e.GetType(), "silverCost")?.GetValue(e) is int cost && cost > 0) == true;

    static string Say(object value) => value switch
    {
        string text => text, Def def => def.defName, ILoadReferenceable one => one.GetUniqueLoadID(),
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture), _ => value.ToString() ?? "",
    };

    /// <summary>
    /// A condition as it is written in the list: fields, properties and methods of any class by their names, private ones too;
    /// && || ! == != &lt; &gt; &lt;= &gt;= + - and [ ] for a place in a list. Everything is looked up when it is read, so a name that is not there is found at once.
    /// </summary>
    sealed class Sentence(string text, Assembly home, MethodBase method)
    {
        const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        readonly ParameterExpression self = Expression.Parameter(typeof(object)), args = Expression.Parameter(typeof(object[]));
        readonly List<string> words = Split(text); int at;

        internal Func<object?, object?[], object?> Compile()
        {
            var all = Or(); if (at < words.Count) throw new Exception("what does " + words[at] + " mean here");
            return Expression.Lambda<Func<object?, object?[], object?>>(Expression.Convert(all, typeof(object)), self, args).Compile();
        }

        static List<string> Split(string text)
        {
            var words = new List<string>();
            for (int i = 0; i < text.Length;)
            {
                char c = text[i]; int from = i;
                if (char.IsWhiteSpace(c)) { i++; continue; }
                if (char.IsLetter(c) || c == '_') { while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_')) i++; }
                else if (char.IsDigit(c)) { while (i < text.Length && (char.IsDigit(text[i]) || text[i] == '.')) i++; }
                else if (c == '"') { i = text.IndexOf('"', i + 1) + 1; if (i == 0) throw new Exception("a text without end"); }
                // The full name of a class.
                else if (c == '{') { i = text.IndexOf('}', i) + 1; if (i == 0) throw new Exception("a class without end"); }
                else i += i + 1 < text.Length && text.Substring(i, 2) is "&&" or "||" or "==" or "!=" or "<=" or ">=" ? 2 : 1;
                words.Add(text[from..i]);
            }
            return words;
        }

        bool Next(string word) { if (at < words.Count && words[at] == word) { at++; return true; } return false; }
        void Need(string word) { if (!Next(word)) throw new Exception($"{word} is missing{(at < words.Count ? " before " + words[at] : "")}"); }
        Expression Or() { var a = And(); while (Next("||")) a = Expression.OrElse(a, And()); return a; }
        Expression And() { var a = Not(); while (Next("&&")) a = Expression.AndAlso(a, Not()); return a; }
        Expression Not() => Next("!") ? Expression.Not(Not()) : Compare();
        Expression Compare()
        {
            var a = Sum(); string sign = at < words.Count ? words[at] : ""; if (sign is not ("==" or "!=" or "<" or ">" or "<=" or ">=")) return a;
            at++; var b = Sum(); Even(ref a, ref b);
            return sign switch
            {
                "==" => a.Type.IsValueType || a.Type == typeof(string) ? Expression.Equal(a, b) : Expression.ReferenceEqual(a, b), "!=" => a.Type.IsValueType || a.Type == typeof(string) ? Expression.NotEqual(a, b) : Expression.ReferenceNotEqual(a, b),
                "<" => Expression.LessThan(a, b), ">" => Expression.GreaterThan(a, b), "<=" => Expression.LessThanOrEqual(a, b), _ => Expression.GreaterThanOrEqual(a, b),
            };
        }
        Expression Sum() { var a = One(); while (at < words.Count && words[at] is "+" or "-") { bool plus = words[at++] == "+"; var b = One(); Even(ref a, ref b); a = plus ? Expression.Add(a, b) : Expression.Subtract(a, b); } return a; }

        static bool IsNumber(Type type) => type.IsPrimitive && type != typeof(bool) && type != typeof(char);
        static void Even(ref Expression a, ref Expression b)
        {
            if (a.Type == b.Type) return;
            if (IsNumber(a.Type) && IsNumber(b.Type)) { a = Expression.Convert(a, typeof(double)); b = Expression.Convert(b, typeof(double)); return; }
            if (a is ConstantExpression { Value: null } && !b.Type.IsValueType) { a = Expression.Constant(null, b.Type); return; }
            if (b is ConstantExpression { Value: null } && !a.Type.IsValueType) { b = Expression.Constant(null, a.Type); return; }
            if (!a.Type.IsValueType && !b.Type.IsValueType) { a = Expression.Convert(a, typeof(object)); b = Expression.Convert(b, typeof(object)); return; }
            throw new Exception($"{a.Type.Name} and {b.Type.Name} cannot be compared");
        }

        Expression One()
        {
            if (at >= words.Count) throw new Exception("it stops too early");
            string word = words[at++]; Expression one; Type? common = null;
            if (word == "(") { one = Or(); Need(")"); }
            else if (word == "-") return Expression.Negate(One());
            else if (char.IsDigit(word[0])) one = word.Contains('.') ? Expression.Constant(double.Parse(word, CultureInfo.InvariantCulture)) : Expression.Constant(int.Parse(word, CultureInfo.InvariantCulture));
            else if (word[0] == '"') one = Expression.Constant(word[1..^1]);
            else if (word[0] == '{') { common = ClassOf(word[1..^1]); one = Expression.Constant(null); }
            else one = word switch
            {
                "true" => Expression.Constant(true), "false" => Expression.Constant(false), "null" => Expression.Constant(null), "self" => Self,
                "this" => Around(Self) ?? Self,
                "ticks" => Expression.Property(Expression.Property(null, typeof(Find), nameof(Find.TickManager)), nameof(TickManager.TicksGame)),
                // as(one, "class"), comp(thing, "class"), game("class")
                "as" => Special((what, type) => Expression.TypeAs(what!, type), true), "comp" => Special((what, type) => Expression.TypeAs(Expression.Call(typeof(Words), nameof(Words.Comp), null, Expression.Convert(what!, typeof(Thing)), Expression.Constant(type)), type), true),
                "game" => Special((_, type) => Expression.TypeAs(Expression.Call(typeof(Words), nameof(Words.Game), null, Expression.Constant(type)), type), false),
                _ when word.StartsWith("arg") && int.TryParse(word[3..], out int n) => Argument(n),
                _ => Variable(word),
            };
            while (true)
                if (Next(".")) { one = Member(common == null ? one : null, common ?? one.Type, words[at++]); common = null; }
                else if (Next("[")) { var place = Or(); Need("]"); one = one.Type.IsArray ? Expression.ArrayIndex(one, place) : Expression.Property(one, Up(one.Type).SelectMany(t => t.GetProperties(All)).First(p => p.GetIndexParameters() is [var key] && key.ParameterType.IsAssignableFrom(place.Type)), place); }
                else return one;
        }

        Expression Self => method.IsStatic ? throw new Exception("there is no self") : Expression.Convert(self, method.DeclaringType!);
        Expression Argument(int n)
        {
            var type = method.GetParameters()[n].ParameterType; if (type.IsByRef) type = type.GetElementType()!;
            return Expression.Convert(Expression.ArrayIndex(args, Expression.Constant(n)), type);
        }
        Expression Special(Func<Expression?, Type, Expression> make, bool about)
        {
            Need("("); Expression? what = null; if (about) { what = Or(); Need(","); } string name = words[at++]; Need(")");
            return make(what, ClassOf(name[1..^1]));
        }
        Type ClassOf(string name) => home.GetType(name) ?? typeof(Thing).Assembly.GetType(name) ?? typeof(Words).Assembly.GetType(name) ?? AccessTools.TypeByName(name) ?? throw new Exception("there is no class " + name);

        static bool Made(Type type) => type.Name.Contains('<');
        /// <summary>A variable of the closure, or of one around it.</summary>
        static Expression? Within(Expression closure, string name, int depth = 3)
        {
            var fields = closure.Type.GetFields(All & ~BindingFlags.Static);
            if (Array.Find(fields, f => f.Name == name) is { } found) return Expression.Field(closure, found);
            if (depth > 0) foreach (var field in fields) if (Made(field.FieldType) && Within(Expression.Field(closure, field), name, depth - 1) is { } one) return one;
            return null;
        }
        static Expression? Around(Expression closure) => Made(closure.Type) ? Within(closure, "<>4__this") : null;
        Expression Variable(string word)
        {
            if (method.IsStatic || !Made(method.DeclaringType!)) throw new Exception("there is no variable " + word);
            return Within(Self, word) ?? throw new Exception("there is no variable " + word);
        }

        static IEnumerable<Type> Up(Type type) { for (var t = type; t != null; t = t.BaseType) yield return t; foreach (var t in type.GetInterfaces()) yield return t; }
        Expression Member(Expression? of, Type type, string name)
        {
            if (Next("("))
            {
                var given = new List<Expression>(); while (!Next(")")) { given.Add(Or()); Next(","); }
                foreach (var rule in Up(type).SelectMany(t => t.GetMethods(All)).Where(m => m.Name == name && !m.ContainsGenericParameters && (m.IsStatic || of != null)))
                {
                    var wanted = rule.GetParameters(); var plain = wanted.Where(p => !p.IsOut).ToList();
                    if (given.Count > plain.Count || plain.Skip(given.Count).Any(p => !p.HasDefaultValue)) continue;
                    var fits = given.Select((g, i) => Fit(g, plain[i].ParameterType)).ToList(); if (fits.Contains(null)) continue;
                    var outs = new List<ParameterExpression>(); int n = 0; var sent = new List<Expression>();
                    foreach (var p in wanted)
                        if (p.IsOut) { var spare = Expression.Variable(p.ParameterType.GetElementType()!); outs.Add(spare); sent.Add(spare); }
                        else sent.Add(n < fits.Count ? fits[n++]! : p.DefaultValue == null || p.DefaultValue is DBNull ? Expression.Default(p.ParameterType) : Expression.Constant(p.ParameterType.IsEnum ? Enum.ToObject(p.ParameterType, p.DefaultValue) : p.DefaultValue, p.ParameterType));
                    return Expression.Block(outs, Expression.Call(rule.IsStatic ? null : of, rule, sent));
                }
                throw new Exception($"{type} has no fitting {name}(...)");
            }
            foreach (var t in Up(type))
            {
                if (t.GetField(name, All) is { } field) return Expression.Field(field.IsStatic ? null : of ?? throw new Exception(name + " is not static"), field);
                if (t.GetProperty(name, All) is { } property && property.GetGetMethod(true) is { } getter && getter.GetParameters().Length == 0) return Expression.Property(getter.IsStatic ? null : of ?? throw new Exception(name + " is not static"), property);
            }
            throw new Exception($"{type} has no {name}");
        }
        static Expression? Fit(Expression given, Type wanted) => wanted.IsAssignableFrom(given.Type) ? given.Type == wanted ? given : Expression.Convert(given, wanted)
            : given is ConstantExpression { Value: null } && !wanted.IsValueType ? Expression.Constant(null, wanted) : IsNumber(given.Type) && IsNumber(wanted) ? Expression.Convert(given, wanted)
            // Known here as something more general than it is.
            : !given.Type.IsValueType && given.Type.IsAssignableFrom(wanted) && !wanted.IsValueType ? Expression.TypeAs(given, wanted) : null;
    }

    /// <summary>For what does not fit into one line of the list.</summary>
    internal static class Words
    {
        internal static object? Comp(Thing? thing, Type type) => (thing as ThingWithComps)?.AllComps.Find(type.IsInstanceOfType);
        internal static object? Game(Type type) => Current.Game.components.Find(type.IsInstanceOfType) ?? Find.World?.components.Find(type.IsInstanceOfType) as object;

        /// <summary>As the window of the hirelings counts it.</summary>
        internal static int HireSilver(Map? map) => map == null || !Find.Maps.Contains(map) ? 0 : map.listerThings.ThingsOfDef(ThingDefOf.Silver).Where(t => !t.Position.Fogged(map) && (map.areaManager.Home[t.Position] || t.IsInAnyStorage())).Sum(t => t.stackCount);

        /// <summary>PLAMilira: whether there are points for the technology that is called this.</summary>
        internal static bool CanPayMilira(string name)
        {
            var type = AccessTools.TypeByName("PLAMilira.PLAMiliraFactionTecDef"); object handler = AccessTools.Property(AccessTools.TypeByName("PLAMilira.PLAMilira_Faction_Handler"), "Instance").GetValue(null)!;
            float Of(object one, string what) => Convert.ToSingle((AccessTools.Field(one.GetType(), what) is { } field ? field.GetValue(one) : AccessTools.Property(one.GetType(), what).GetValue(one))!);
            return GenDefDatabase.GetAllDefsInDatabaseForDef(type).Any(tech => AccessTools.Field(type, "techName").GetValue(tech) as string == name && Of(handler, "Reinforcements") >= Of(tech, "reinforcements") && Of(handler, "ThreatPoints") >= Of(tech, "threatPoints"));
        }

        /// <summary>Whether a caravan has all of this with it.</summary>
        internal static bool Carries(RimWorld.Planet.Caravan caravan, Dictionary<ThingDef, int> wanted)
        {
            var goods = RimWorld.Planet.CaravanInventoryUtility.AllInventoryItems(caravan);
            return wanted.All(w => w.Value <= 0 || goods.Where(g => g.def == w.Key).Sum(g => g.stackCount) >= w.Value);
        }

        /// <summary>Rimatomics: what the bench worked on there is over by now, so nobody minds. Anything else somebody has chosen.</summary>
        internal static void StartProject(object? self, object?[] args, string _)
        {
            var now = AccessTools.Field(self!.GetType(), "currentProj"); if (ReferenceEquals(now.GetValue(self), args[0])) return;
            if (now.GetValue(self) is { } project && AccessTools.Property(project.GetType(), "IsFinished").GetValue(project) is false) throw new RemoteHand.Refusal("RimCoop.Changed", "another project");
            now.SetValue(self, args[0]);
        }

        /// <summary>Useful Marks: what stands at this place of a menu with ticks, and whether it has one. The mod sorts it by what it is called, and not everybody plays in the same language.</summary>
        internal static string MarkEntry(object condition, int entry) => MarkEntries(condition) is { } all && entry >= 0 && entry < all.Count ? (((dynamic)condition).Toggled.Contains(entry) ? "+" : "-") + all[entry] : "-";
        static List<string>? MarkEntries(object condition)
        {
            var type = condition.GetType(); var list = (AccessTools.Property(type, "TrackableItems")?.GetValue(condition) ?? AccessTools.Field(type, "trackableTraits")?.GetValue(null)) as IEnumerable;
            return list?.Cast<dynamic>().Select(one => one is Def def ? def.defName : $"{(string)one.DefName}:{(int)one.index}").ToList();
        }
        internal static void TickEntry(object? self, object?[] args, string there)
        {
            dynamic condition = ((dynamic)self!).UserMarkers[(int)args[0]!].conditions[(int)args[1]!]; int place = MarkEntries((object)condition)?.IndexOf(there[1..]) ?? -1;
            if (place < 0) throw new RemoteHand.Refusal("RimCoop.Changed", there + " is not in the list");
            // It is already what this player wants.
            if ((bool)condition.Toggled.Contains(place) != (there[0] == '+')) return;
            condition.ToggleParam(place); ((dynamic)self!).SortMarkers();
        }

        internal static bool FactionIsMissing(FactionDef def) => LivingFactions(def) == 0;
        internal static int LivingFactions(FactionDef def) => Find.FactionManager.AllFactions.Count(f => f.def == def && !f.defeated);

        /// <summary>Hive: what it costs is worked out only while the page is on a screen. That is all this brings about.</summary>
        internal static bool CanEvolve(ThingComp hive, Def option)
        {
            AccessTools.Method(hive.GetType(), "TryRefreshMap").Invoke(hive, null);
            var progress = AccessTools.Property(hive.GetType(), "Progress")?.GetValue(hive); var can = AccessTools.GetDeclaredMethods(option.GetType()).First(m => m.Name == "CanEvolve");
            bool on = progress != null && ((IEnumerable)AccessTools.Field(progress.GetType(), "progresses").GetValue(progress)!).Cast<object>().Any(p => ReferenceEquals(AccessTools.Field(p.GetType(), "def")?.GetValue(p), option));
            if (on) return false;
            // An answer of the mod's own kind.
            var said = can.Invoke(option, new object[] { hive.parent, hive })!; return AccessTools.Property(said.GetType(), "Accepted").GetValue(said) is true;
        }

        /// <summary>Dubs Mint Menus: what is being worked on, or what that leads to.</summary>
        internal static string MintNow() => Mint()?.defName ?? "-";
        static ResearchProjectDef? Mint() => AccessTools.Field(AccessTools.TypeByName("DubsMintMenus.HarmonyPatches+Patch_FinishProject"), "TargetProject").GetValue(null) as ResearchProjectDef ?? Find.ResearchManager.currentProj;
        /// <summary>Dubs Mint Menus: something is begun in the place of what the player saw there, but by now something else is there. That goes back to the front of the row instead of being forgotten.</summary>
        internal static void KeepPlan(object? self, object?[] args, string there)
        {
            var row = (List<ResearchProjectDef>)AccessTools.PropertyGetter(AccessTools.TypeByName("DubsMintMenus.HarmonyPatches+Patch_FinishProject"), "TargetProjectQueue").Invoke(null, null)!; var wanted = (ResearchProjectDef)args[0]!;
            if (Mint() is { IsFinished: false, knowledgeCategory: null } now && now != wanted && wanted.knowledgeCategory == null && !row.Contains(now)) row.Insert(0, now);
            AccessTools.Method(AccessTools.TypeByName("DubsMintMenus.MainTabWindow_MintResearch"), "NextResearchProject").Invoke(null, new object[] { wanted });
        }

        /// <summary>Dubs Mint Menus: two players close the project that is worked on. The next one of the list has moved up for the first, and the second has only taken it away again.</summary>
        internal static void MoveUp(object? self, object?[] args, string next)
        {
            var target = AccessTools.Field(AccessTools.TypeByName("DubsMintMenus.HarmonyPatches+Patch_FinishProject"), "TargetProject");
            if (Find.ResearchManager.currentProj == null && target.GetValue(null) == null && DefDatabase<ResearchProjectDef>.GetNamedSilentFail(next) is { IsFinished: false } project)
                AccessTools.Method(AccessTools.TypeByName("DubsMintMenus.MainTabWindow_MintResearch"), "NextResearchProject").Invoke(null, new object[] { project });
        }
    }

    /// <summary>
    /// PipeSystem: a window for the speed remembers what it was when it was opened, and the work that is left is counted anew from
    /// that when it is closed. When two of them are open, the second counts from a speed that has been reckoned with already.
    /// </summary>
    internal static class Repairs
    {
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, object> counted = new(); static FieldInfo? machine, speed;
        internal static void Arm(Harmony harmony)
        {
            // Nice Inventory Tab: puts away what is in the hands before it looks for what it was asked for. Several menus lead here.
            if (AccessTools.TypeByName("NiceInventoryTab.CommandUtility") is { } hands && AccessTools.Method(hands, "CommandEquipWeaponFromInventory") is { } equip) harmony.Patch(equip, prefix: new HarmonyMethod(typeof(Repairs), nameof(StillCarried)));
            Marks.Arm(harmony);
            if (AccessTools.TypeByName("PipeSystem.Process") is not { } type || AccessTools.Method(type, "Notify_OverclockChange") is not { } change) return;
            machine = AccessTools.Field(type, "advancedProcessor"); speed = machine == null ? null : AccessTools.Field(machine.FieldType, "overclockMultiplier"); if (speed == null) return;
            harmony.Patch(change, prefix: new HarmonyMethod(typeof(Repairs), nameof(Prefix)), postfix: new HarmonyMethod(typeof(Repairs), nameof(Postfix)));
        }
        static bool StillCarried(Pawn __0, ThingWithComps __1) => Session.Stage != Stage.HostPlaying || __0?.inventory?.innerContainer.Contains(__1) == true;
        static void Prefix(object __instance, ref float __0) { if (Session.Stage == Stage.HostPlaying && counted.TryGetValue(__instance, out var was)) __0 = (float)was; }
        static void Postfix(object __instance) { if (Session.Stage == Stage.HostPlaying && machine!.GetValue(__instance) is { } of) counted.AddOrUpdate(__instance, speed!.GetValue(of)!); }
    }
}

/// <summary>A page of a dialog that asks the host for the next one gets none when it was too late. Then it stays where it is.</summary>
[HarmonyPatch(typeof(Dialog_NodeTree), nameof(Dialog_NodeTree.GotoNode))]
internal static class NoNextPage { static bool Prefix(DiaNode? node) => node != null || !Session.IsReplica; }
