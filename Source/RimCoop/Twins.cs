using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimCoop;

/// <summary>
/// Some mods give one thing several components of the same class, such as the guns of a ship. All of them save under
/// the same names, so whoever loads that gets the first one's values in each of them. Here every one after the first
/// gets a place of its own. Ordinary saves stay as they are.
/// </summary>
[HarmonyPatch]
internal static class Twins
{
    static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (var type in new[] { typeof(ThingWithComps), typeof(HediffWithComps), typeof(WorldObject), typeof(Ability) }) yield return AccessTools.DeclaredMethod(type, "ExposeData");
    }

    static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase original)
    {
        int found = 0;
        foreach (var step in code)
        {
            if (step.operand is MethodInfo { Name: "PostExposeData" or "CompExposeData", IsStatic: false } rule && Array.Find(typeof(Twins).GetMethods(BindingFlags.Static | BindingFlags.NonPublic), m => m.Name == nameof(Look) && m.GetParameters()[0].ParameterType == rule.DeclaringType) is { } own)
            { found++; step.opcode = OpCodes.Call; step.operand = own; }
            yield return step;
        }
        if (found != 1) RimCoopMod.Complain($"the components of {original.DeclaringType!.Name} are saved in {found} places");
    }

    static void Look(ThingComp one) { bool own = Enter(one, one.parent.comps); try { one.PostExposeData(); } finally { if (own) Scribe.ExitNode(); } }
    static void Look(HediffComp one) { bool own = Enter(one, one.parent.comps); try { one.CompExposeData(); } finally { if (own) Scribe.ExitNode(); } }
    static void Look(WorldObjectComp one) { bool own = Enter(one, one.parent.comps); try { one.PostExposeData(); } finally { if (own) Scribe.ExitNode(); } }
    static void Look(AbilityComp one) { bool own = Enter(one, one.parent.comps); try { one.PostExposeData(); } finally { if (own) Scribe.ExitNode(); } }

    /// <summary>Those that have been read from a place of their own. Their references are looked for there too.</summary>
    static readonly HashSet<object> apart = new(ReferenceEqualityComparer.Instance);
    internal static void Clear() => apart.Clear();

    static bool Enter<T>(T one, List<T> all) where T : class
    {
        int number = 0; var type = one.GetType();
        foreach (var other in all) { if (ReferenceEquals(other, one)) break; if (other.GetType() == type) number++; }
        if (number == 0) return false;
        string name = $"rimcoop_{type.Name}_{number}";
        switch (Scribe.mode)
        {
            case LoadSaveMode.Saving: if (!Fragment.Saving && !ExactSnapshot.Saving) return false; break;
            case LoadSaveMode.LoadingVars: if (Scribe.loader.curXmlParent?[name] == null) return false; apart.Add(one); break;
            case LoadSaveMode.ResolvingCrossRefs: if (!apart.Contains(one)) return false; break;
            case LoadSaveMode.PostLoadInit: if (!apart.Remove(one)) return false; break;
            default: return false;
        }
        return Scribe.EnterNode(name);
    }

    // ---- the same value saved twice by one class

    /// <summary>
    /// A class that saves again what the class it is made from has saved already loses its references when it is
    /// loaded: each can be fetched only once. The second time is left out, for saving and for loading.
    /// </summary>
    internal static void Arm(Harmony harmony, IEnumerable<Assembly> mods)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp(); int looked = 0; var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var assembly in mods)
            foreach (var type in AccessTools.GetTypesFromAssembly(assembly))
                foreach (var name in saves)
                {
                    if (type.IsGenericTypeDefinition || type.BaseType == null || type.BaseType == typeof(object) || !type.IsClass) break;
                    MethodInfo? own; try { own = type.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null); } catch (Exception) { continue; }
                    if (own == null || own.IsAbstract || own.GetMethodBody() == null) continue;
                    looked++;
                    try
                    {
                        var (values, basis) = Saved(own); if (values.Count == 0 || !basis) continue;
                        var before = new HashSet<(FieldInfo, string)>();
                        for (var above = type.BaseType; above != null && above != typeof(object); above = above.BaseType)
                            if (above.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null) is { IsAbstract: false } theirs) { var (more, goesOn) = Saved(theirs); before.UnionWith(more); if (!goesOn) break; }
                        values.IntersectWith(before); if (values.Count == 0) continue;
                        again[own] = values; harmony.Patch(own, transpiler: new HarmonyMethod(typeof(Twins), nameof(LeaveOut)) { priority = Priority.First }); names.Add(type.Name);
                    }
                    catch (Exception e) { RimCoopMod.Complain($"cannot read how {type} is saved: {(e.InnerException ?? e).Message}"); }
                }
        RimCoopMod.Say($"{looked} classes of other mods save something, {names.Count} of them a reference twice{(names.Count > 0 ? ": " + string.Join(", ", names) : "")}, {System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds:N0} ms");
    }

    static readonly string[] saves = { "ExposeData", "PostExposeData", "CompExposeData" };
    static readonly Dictionary<MethodBase, HashSet<(FieldInfo, string)>> again = new();

    static bool IsReference(object? operand) => operand is MethodInfo { Name: "Look" } look && (look.DeclaringType == typeof(Scribe_References) || look.DeclaringType == typeof(Scribe_TargetInfo));
    /// <summary>The references that a method saves, and whether the class above gets its turn too.</summary>
    static (HashSet<(FieldInfo, string)> Values, bool Basis) Saved(MethodInfo method)
    {
        var values = new HashSet<(FieldInfo, string)>(); bool basis = false; FieldInfo? field = null; string? label = null;
        foreach (var (code, operand) in PatchProcessor.ReadMethodBody(method))
        {
            if (code == OpCodes.Ldflda) field = operand as FieldInfo; else if (code == OpCodes.Ldstr) label = operand as string;
            else if (operand is MethodInfo called && called.Name == method.Name && called.DeclaringType!.IsAssignableFrom(method.DeclaringType)) basis = true;
            else if (IsReference(operand)) { if (field != null && label != null) values.Add((field, label)); field = null; label = null; }
        }
        return (values, basis);
    }
    static IEnumerable<CodeInstruction> LeaveOut(IEnumerable<CodeInstruction> code, MethodBase original)
    {
        FieldInfo? field = null; string? label = null; var twice = again[original];
        foreach (var step in code)
        {
            if (step.opcode == OpCodes.Ldflda) field = step.operand as FieldInfo; else if (step.opcode == OpCodes.Ldstr) label = step.operand as string;
            else if (IsReference(step.operand))
            {
                bool known = field != null && label != null && twice.Contains((field, label)); field = null; label = null;
                if (known)
                {
                    int values = ((MethodInfo)step.operand).GetParameters().Length; step.opcode = OpCodes.Pop; step.operand = null; yield return step;
                    for (int i = 1; i < values; i++) yield return new CodeInstruction(OpCodes.Pop); continue;
                }
            }
            yield return step;
        }
    }
}
