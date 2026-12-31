// Development only. Reads the game's assembly and lists every place where interface code changes
// something that a save contains: directly, or by calling game code that does.
//   Audit <Assembly-CSharp.dll> <output folder>
//   Audit <Assembly-CSharp.dll> --closures <type>...    names of the variables in closures, for check-names.py
using Mono.Cecil;
using Mono.Cecil.Cil;

var resolver = new DefaultAssemblyResolver(); resolver.AddSearchDirectory(Path.GetDirectoryName(args[0]));
var module = ModuleDefinition.ReadModule(args[0], new ReaderParameters { AssemblyResolver = resolver });
var types = module.GetTypes().ToList();
if (args[1] == "--closures")
{
    foreach (var t in types.Where(t => t.DeclaringType != null && args.Skip(2).Contains(t.DeclaringType.Name) && t.Name.Contains("DisplayClass")))
        Console.WriteLine($"{t.DeclaringType.Name}/{t.Name.Replace("<>c__", "")}: {string.Join(", ", t.Fields.Select(f => f.Name))}");
    return;
}
Directory.CreateDirectory(args[1]);
var methods = types.SelectMany(t => t.Methods).Where(m => m.HasBody).ToList();

T Safe<T>(Func<T> f) where T : class { try { return f(); } catch { return null; } }
var baseOf = new Dictionary<TypeDefinition, TypeDefinition>();
foreach (var t in types) if (t.BaseType != null) baseOf[t] = Safe(() => t.BaseType.Resolve());
bool Is(TypeDefinition t, params string[] names) { for (var x = t; x != null; x = baseOf.GetValueOrDefault(x)) if (names.Contains(x.FullName.Split('`')[0]) || names.Contains(x.Name.Split('`')[0])) return true; return false; }
TypeDefinition Outer(TypeDefinition t) { while (t.DeclaringType != null && (t.Name.StartsWith("<") || t.Name.Contains("DisplayClass"))) t = t.DeclaringType; return t; }
MethodDefinition Def(MethodReference r) => r.DeclaringType?.Module == module || r.DeclaringType?.Scope == module || true ? Safe(() => r.Resolve()) : null;

// ---- what a save contains: every field handed by reference to Scribe_*
var saved = new HashSet<string>();
foreach (var m in methods)
{
    bool scribes = m.Body.Instructions.Any(i => i.Operand is MethodReference r && r.DeclaringType.Name.StartsWith("Scribe"));
    if (!scribes) continue;
    foreach (var i in m.Body.Instructions)
        if (i.OpCode.Code is Code.Ldflda or Code.Ldsflda && i.Operand is FieldReference f) saved.Add(Key(f));
}
// State that is saved in another shape, or decides what happens without being saved.
string Key(FieldReference f) => f.DeclaringType.GetElementType().FullName + "::" + f.Name;

// ---- interface code
string[] uiBases = { "Window", "InspectTabBase", "PawnColumnWorker", "Gizmo", "MainButtonWorker", "Alert", "FloatMenuOptionProvider", "FloatMenuOption", "PawnTable", "Listing", "Letter", "ITargetingSource", "WITab", "Dialog_NodeTree", "WorldGizmo", "ColonistBar" };
string[] skip = { "Dialog_Debug", "DebugActions", "DebugTools", "Dialog_Dev", "EditWindow", "Page", "Dialog_Options", "Dialog_ModList", "Dialog_FileList", "ScenPart", "Dialog_KeyBindings", "Dialog_CameraConfig", "Dialog_Scenario", "DebugWindow", "Dialog_ModSettings", "Dialog_AdvancedGameConfig", "Dialog_DebugOption", "Dialog_ProfilerAssemblies", "Dialog_PawnTableTest", "DebugOutputs", "DebugLog", "Dialog_ResolutionConfirm", "DevGUI" };
bool Skipped(TypeDefinition t) { var o = Outer(t); for (var x = o; x != null; x = x.DeclaringType) if (skip.Any(s => x.Name.StartsWith(s)) || x.Namespace.StartsWith("LudeonTK") || Is(x, "Page", "ScenPart", "EditWindow")) return true; return false; }
bool DrawCall(MethodReference r) => r.DeclaringType.Name is "Widgets" or "GUI" or "GUILayout" or "WidgetRow" or "Listing_Standard" or "Listing" or "Mouse" or "TooltipHandler" or "GenUI" or "Text" or "GUIUtility" or "Event" or "FloatMenu" or "WindowStack" or "Targeter" or "WorldTargeter";
var ui = new HashSet<MethodDefinition>();
foreach (var m in methods)
{
    var t = Outer(m.DeclaringType);
    if (Skipped(t)) continue;
    bool family = Is(t, uiBases);
    bool draws = m.Body.Instructions.Any(i => i.Operand is MethodReference r && r.DeclaringType.Name is "Widgets" or "WidgetRow" or "Listing_Standard" or "GUI" || i.Operand is MethodReference { DeclaringType.Name: "Event", Name: "get_current" });
    if (family || draws) ui.Add(m);
}
// Code that runs on a click: delegates given to commands, menus, dialogs and targeting.
string[] clickOwners = { "Command", "Command_Action", "Command_Toggle", "Command_Target", "FloatMenuOption", "DiaOption", "Targeter", "WorldTargeter", "Dialog_MessageBox", "Dialog_Confirm", "Dialog_Slider", "FloatMenuGridOption", "Dialog_Rename", "TilePicker", "FloatMenuUtility", "WorldRoutePlanner", "DropdownMenuElement", "FloatMenuMap", "Command_ActionWithCooldown", "Command_ActionWithLimitedUseCount" };
var made = new Dictionary<MethodDefinition, List<(MethodDefinition by, string to)>>();
foreach (var m in methods)
{
    var body = m.Body.Instructions;
    for (int i = 0; i < body.Count; i++)
    {
        if (body[i].OpCode.Code is not (Code.Ldftn or Code.Ldvirtftn) || Def((MethodReference)body[i].Operand) is not { } target) continue;
        string to = "";
        for (int j = i + 1; j < Math.Min(body.Count, i + 40); j++)
        {
            if (body[j].OpCode.Code is Code.Ldftn) { if (to == "") continue; break; }
            if (body[j].OpCode.Code == Code.Stfld && body[j].Operand is FieldReference f && !f.DeclaringType.Name.Contains("DisplayClass") && !f.DeclaringType.Name.StartsWith("<")) { to = f.DeclaringType.Name + "." + f.Name; break; }
            if (body[j].OpCode.Code is Code.Newobj or Code.Call or Code.Callvirt && body[j].Operand is MethodReference r)
            {
                if (r.Name == ".ctor" && (r.DeclaringType.Name.StartsWith("Action") || r.DeclaringType.Name.StartsWith("Func") || Def(r)?.DeclaringType.BaseType?.Name == "MulticastDelegate")) continue;
                if (r.Parameters.Any(p => p.ParameterType.Name.StartsWith("Action") || p.ParameterType.Name.StartsWith("Func"))) { to = r.DeclaringType.Name + "." + r.Name; break; }
            }
        }
        if (!made.TryGetValue(target, out var list)) made[target] = list = new();
        list.Add((m, to));
        if (clickOwners.Any(c => to.StartsWith(c + ".") || to.StartsWith("Command_") || to.StartsWith("Designator")) && !Skipped(m.DeclaringType)) ui.Add(target);
    }
}

// ---- which methods change saved state, and how far away the change is
var calls = new Dictionary<MethodDefinition, HashSet<MethodDefinition>>();
var overrides = new Dictionary<MethodDefinition, List<MethodDefinition>>();
foreach (var m in types.SelectMany(t => t.Methods).Where(m => m.IsVirtual && !m.IsNewSlot))
    for (var b = baseOf.GetValueOrDefault(m.DeclaringType); b != null; b = baseOf.GetValueOrDefault(b))
        if (b.Methods.FirstOrDefault(x => x.Name == m.Name && x.IsVirtual && x.Parameters.Count == m.Parameters.Count && x.Parameters.Zip(m.Parameters).All(p => p.First.ParameterType.Name == p.Second.ParameterType.Name)) is { } root)
        { if (!overrides.TryGetValue(root, out var l)) overrides[root] = l = new(); l.Add(m); }
string[] mutators = { "Add", "Remove", "Clear", "set_Item", "Insert", "RemoveAt", "RemoveAll", "RemoveWhere", "AddRange", "Enqueue", "Dequeue", "Push", "Pop", "TryAdd", "UnionWith", "AddDistinct", "Reverse", "Sort", "SetOrAdd", "Swap", "Move", "SetValues", "Increment" };
var writes = new Dictionary<MethodDefinition, List<string>>();
List<string> Writes(MethodDefinition m)
{
    if (writes.TryGetValue(m, out var known)) return known;
    var list = new List<string>(); writes[m] = list;
    if (!m.HasBody || m.IsConstructor) return list;
    var body = m.Body.Instructions;
    if (body.Any(i => i.Operand is MethodReference r && r.DeclaringType.Name.StartsWith("Scribe_"))) return list;
    for (int i = 0; i < body.Count; i++)
    {
        if (body[i].Operand is not FieldReference f || !saved.Contains(Key(f))) continue;
        string name = f.DeclaringType.GetElementType().Name + "." + f.Name;
        switch (body[i].OpCode.Code)
        {
            case Code.Stfld or Code.Stsfld: list.Add("= " + name); break;
            case Code.Ldflda or Code.Ldsflda:
                for (int j = i + 1; j < Math.Min(body.Count, i + 14); j++)
                    if (body[j].Operand is MethodReference r && r.Parameters.Any(p => p.ParameterType.IsByReference) && j > i)
                    { if (r.DeclaringType.FullName is not ("System.Threading.Interlocked")) list.Add($"ref {name} -> {r.DeclaringType.Name}.{r.Name}"); break; }
                    else if (body[j].OpCode.Code is Code.Stfld or Code.Stind_I4 or Code.Stind_R4 or Code.Stobj) { list.Add("part of " + name); break; }
                    else if (body[j].Operand is MethodReference) break;
                break;
            case Code.Ldfld or Code.Ldsfld:
                int depth = 0;
                for (int j = i + 1; j < Math.Min(body.Count, i + 12); j++)
                {
                    if (body[j].Operand is MethodReference r)
                    {
                        if (mutators.Contains(r.Name) && r.HasThis | r.Parameters.Count > 0 && (r.DeclaringType.Namespace ?? "").StartsWith("System.Collections") | r.DeclaringType.Name is "GenCollection" or "DefMap`2") { list.Add($"{r.Name} on {name}"); break; }
                        if (++depth > 2) break;
                    }
                    if (body[j].OpCode.Code is Code.Stelem_Any or Code.Stelem_I4 or Code.Stelem_Ref or Code.Stelem_I1 or Code.Stelem_R4) { list.Add($"[] of {name}"); break; }
                    if (body[j].OpCode.Code is Code.Stfld or Code.Stloc or Code.Stloc_0 or Code.Stloc_1 or Code.Ret or Code.Br or Code.Brfalse_S or Code.Brtrue_S) break;
                }
                break;
        }
    }
    return list;
}
IEnumerable<MethodDefinition> Callees(MethodDefinition m, bool virtuals)
{
    if (!m.HasBody) yield break;
    foreach (var i in m.Body.Instructions)
    {
        if (i.OpCode.Code is not (Code.Call or Code.Callvirt or Code.Newobj) || Def((MethodReference)i.Operand) is not { } to || to.Module != module) continue;
        yield return to;
        if (virtuals && i.OpCode.Code == Code.Callvirt && to.IsVirtual && overrides.TryGetValue(to, out var all)) foreach (var o in all) yield return o;
    }
}
// Distance to the nearest write, counted in calls. The game's lazily filled values would make nearly
// everything "changing", so plain getters and drawing are walls.
string[] effects = { "GenSpawn::Spawn", "Thing::Destroy", "Thing::DeSpawn", "DesignationManager::AddDesignation", "WorldObjectsHolder::Add", "Pawn_JobTracker::StartJob" };
var distance = new Dictionary<MethodDefinition, (int d, string why)>();
var callers = new Dictionary<MethodDefinition, HashSet<MethodDefinition>>();
foreach (var m in methods) foreach (var c in Callees(m, true)) { if (!callers.TryGetValue(c, out var s)) callers[c] = s = new(); s.Add(m); }
bool Wall(MethodDefinition m) => m.IsGetter || m.IsConstructor || m.Name is "ToString" or "GetHashCode" or "Equals" or "ExposeData" || m.Name.StartsWith("Draw") || m.Name.StartsWith("Get") && m.Name.Contains("Gizmo") || m.Name.StartsWith("Log") || m.Name.Contains("Label") || m.Name.Contains("Tooltip") || m.Name.Contains("InspectString") || m.Name.StartsWith("CompInspect") || m.Name.StartsWith("Translate") || m.DeclaringType.Name is "Log" or "Messages" or "Rand" or "SoundStarter" or "Widgets" or "Text" or "WindowStack";
var queue = new Queue<MethodDefinition>();
foreach (var m in methods) if (Writes(m).Count > 0) { distance[m] = (0, Writes(m)[0]); queue.Enqueue(m); }
while (queue.Count > 0)
{
    var m = queue.Dequeue(); if (Wall(m) && distance[m].d > 0 || Wall(m) && m.IsGetter) continue;
    if (!callers.TryGetValue(m, out var from)) continue;
    foreach (var c in from) if (!distance.ContainsKey(c)) { distance[c] = (distance[m].d + 1, m.DeclaringType.Name + "." + m.Name); queue.Enqueue(c); }
}

string Name(MethodDefinition m) => m.DeclaringType.FullName.Replace('/', '+') + "::" + m.Name + "(" + string.Join(",", m.Parameters.Select(p => p.ParameterType.Name)) + ")";
string Region(MethodDefinition m) => Outer(m.DeclaringType).FullName;

// ---- the list: for each interface method, its own writes and its calls into code that changes things
var lines = new List<string>(); var boundary = new Dictionary<string, (int d, string why, SortedSet<string> from)>(); var fields = new SortedDictionary<string, SortedSet<string>>();
foreach (var m in ui.OrderBy(Name))
{
    string made_by = made.TryGetValue(m, out var makers) ? string.Join(" ", makers.Select(x => x.to).Distinct()) : "";
    foreach (var w in Writes(m))
    {
        lines.Add($"WRITE\t{Region(m)}\t{Name(m)}\t{made_by}\t{w}");
        if (!fields.TryGetValue(w, out var s)) fields[w] = s = new(); s.Add(Name(m));
    }
    foreach (var c in Callees(m, false).Distinct())
    {
        if (ui.Contains(c) || Wall(c) || !distance.TryGetValue(c, out var far)) continue;
        lines.Add($"CALL\t{Region(m)}\t{Name(m)}\t{made_by}\t{Name(c)}\t{far.d}\t{far.why}");
        if (!boundary.TryGetValue(Name(c), out var b)) boundary[Name(c)] = b = (far.d, far.why, new());
        b.from.Add(Name(m));
    }
}
// For the search in other mods: everything of the game that changes a saved value, with how many calls it takes to get there.
File.WriteAllLines(Path.Combine(args[1], "changes.tsv"), distance.Where(p => !Wall(p.Key) && !p.Key.DeclaringType.Name.Contains('<') && !p.Key.Name.Contains('<') && !p.Key.DeclaringType.HasGenericParameters && !p.Key.HasGenericParameters && !Skipped(p.Key.DeclaringType))
    .Select(p => $"{p.Value.d}\t{Name(p.Key)}\t{p.Value.why}").OrderBy(l => l, StringComparer.Ordinal));
File.WriteAllLines(Path.Combine(args[1], "sites.tsv"), lines);
File.WriteAllLines(Path.Combine(args[1], "fields.tsv"), fields.Select(p => $"{p.Key}\t{p.Value.Count}\t{string.Join(" | ", p.Value.Take(6))}"));
File.WriteAllLines(Path.Combine(args[1], "boundary.tsv"), boundary.OrderBy(p => p.Value.d).ThenByDescending(p => p.Value.from.Count).Select(p => $"{p.Value.d}\t{p.Key}\t{p.Value.why}\t{p.Value.from.Count}\t{string.Join(" | ", p.Value.from.Take(5))}"));
File.WriteAllLines(Path.Combine(args[1], "closures.tsv"), made.Where(p => ui.Contains(p.Key)).OrderBy(p => Name(p.Key)).Select(p => $"{Name(p.Key)}\t{string.Join(" ", p.Value.Select(x => x.to).Distinct())}\t{Name(p.Value[0].by)}\t{(distance.TryGetValue(p.Key, out var far) ? far.d + " " + far.why : "-")}"));
Console.WriteLine($"{types.Count} types, {methods.Count} methods, {saved.Count} saved fields, {ui.Count} interface methods; {fields.Count} kinds of direct write, {boundary.Count} changing methods called, {lines.Count} sites");
