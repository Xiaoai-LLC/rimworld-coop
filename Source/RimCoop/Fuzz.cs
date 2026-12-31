using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimCoop;

/// <summary>
/// Development only (-coopfuzz=SEED on the guest): plays by pressing everything there is. The interface
/// is run as the engine runs it, first to see which controls it has and then once more with one of them
/// "pressed", always the one that was pressed least often so far. Works without a window.
/// </summary>
internal static class Fuzz
{
    static System.Random dice = null!; static StreamWriter log = null!; static bool ready, quiet;
    internal static bool On => GenCommandLine.TryGetCommandLineArg("coopfuzz", out _);
    internal static int Presses, Lost, Errors, Scenes; static readonly Dictionary<string, int> pressed = new();
    internal static readonly List<string> ErrorLines = new();

    static readonly Dictionary<string, int> earlier = new();
    static string Memory => Path.GetFullPath(Path.Combine(GenFilePaths.SaveDataFolderPath, "..", "..", "fuzzseen"));
    static void Remember()
    {
        if (!Directory.Exists(Memory)) return;
        File.WriteAllLines(Path.Combine(Memory, $"{DateTime.Now:MMdd-HHmmss}-{Environment.ProcessId}.tsv"), pressed.Where(p => p.Value > earlier.GetValueOrDefault(p.Key)).Select(p => $"{p.Key.Replace('\n', ' ').Replace('\t', ' ').Replace('\r', ' ')}\t{p.Value - earlier.GetValueOrDefault(p.Key)}"));
    }

    static void Note(string text) { log.WriteLine($"{Find.TickManager?.TicksGame,7} {text}"); }

    static void Start()
    {
        ready = true;
        GenCommandLine.TryGetCommandLineArg("coopfuzz", out var seed); dice = new System.Random(int.TryParse(seed, out int number) ? number : 1);
        log = new StreamWriter(Path.Combine(GenFilePaths.SaveDataFolderPath, "fuzz.log")) { AutoFlush = true };
        var harmony = new Harmony("rimcoop.fuzz");
        HarmonyMethod Own(string name) => new(typeof(Fuzz), name);
        harmony.Patch(AccessTools.Method(typeof(GUI), "ButtonImpl"), postfix: Own(nameof(Button)));
        harmony.Patch(AccessTools.Method(typeof(Widgets), nameof(Widgets.ButtonInvisibleDraggable)), postfix: Own(nameof(Draggable)));
        harmony.Patch(AccessTools.Method(typeof(Mouse), nameof(Mouse.IsOver)), postfix: Own(nameof(Over)));
        harmony.Patch(AccessTools.Method(typeof(Input), nameof(Input.GetMouseButton)), postfix: Own(nameof(Held)));
        harmony.Patch(AccessTools.Method(typeof(Widgets), nameof(Widgets.HorizontalSlider), new[] { typeof(Rect), typeof(float), typeof(float), typeof(float), typeof(bool), typeof(string), typeof(string), typeof(string), typeof(float) }), postfix: Own(nameof(Slider)));
        harmony.Patch(AccessTools.Method(typeof(Widgets), nameof(Widgets.IntRange)), postfix: Own(nameof(Ints)));
        harmony.Patch(AccessTools.Method(typeof(Widgets), nameof(Widgets.FloatRange)), postfix: Own(nameof(Floats)));
        harmony.Patch(AccessTools.Method(typeof(Widgets), nameof(Widgets.QualityRange)), postfix: Own(nameof(Qualities)));
        harmony.Patch(AccessTools.Method(typeof(Widgets), nameof(Widgets.TextField), new[] { typeof(Rect), typeof(string) }), postfix: Own(nameof(Typed)));
        harmony.Patch(AccessTools.Method(typeof(Widgets), nameof(Widgets.TextArea)), postfix: Own(nameof(Typed)));
        harmony.Patch(AccessTools.Method(typeof(Widgets), nameof(Widgets.DraggableBar)), postfix: Own(nameof(Bar)));
        harmony.Patch(AccessTools.Method(typeof(Command), "GizmoOnGUIInt"), prefix: Own(nameof(InGizmo)), finalizer: Own(nameof(OutOf)));
        harmony.Patch(AccessTools.Method(typeof(FloatMenuOption), nameof(FloatMenuOption.DoGUI)), prefix: Own(nameof(InOption)), finalizer: Own(nameof(OutOf)));
        harmony.Patch(AccessTools.Method(typeof(Targeter), "CurrentTargetUnderMouse"), prefix: Own(nameof(Aimed)));
        harmony.Patch(AccessTools.Method(typeof(WorldTargeter), "CurrentTargetUnderMouse"), prefix: Own(nameof(AimedFar)));
        harmony.Patch(AccessTools.Method(typeof(Application), nameof(Application.OpenURL)), prefix: Own(nameof(Never)));
        // Menus go away when the mouse does, and there is none.
        harmony.Patch(AccessTools.Method(typeof(FloatMenu), "UpdateBaseColor"), prefix: Own(nameof(Skip)));
        // Offered when the colony is lost, and it would be the end of the test.
        harmony.Patch(AccessTools.Method(typeof(GenScene), nameof(GenScene.GoToMainMenu)), prefix: new HarmonyMethod(typeof(Fuzz), nameof(NotNow)) { priority = Priority.First });
        harmony.Patch(AccessTools.Method(typeof(Log), nameof(Log.Error), new[] { typeof(string) }), prefix: Own(nameof(Failed)));
        Orders.Watch = text => { Note("   -> " + text); string name = "-> " + text.Split(' ')[0]; pressed[name] = pressed.GetValueOrDefault(name) + 1; };
        harmony.Patch(AccessTools.Method(AccessTools.TypeByName("RimWorldWaylith.Imgui.ImguiDispatch"), "DispatchInput"), prefix: Own(nameof(Mouse_)));
        // What earlier runs have pressed, so that every run gets to something new.
        if (Directory.Exists(Memory)) foreach (string file in Directory.GetFiles(Memory, "*.tsv")) foreach (string line in File.ReadLines(file)) { int at = line.LastIndexOf('\t'); if (at > 0) pressed[line[..at]] = pressed.GetValueOrDefault(line[..at]) + int.Parse(line[(at + 1)..]); }
        foreach (var (key, times) in pressed) earlier[key] = times;
        // The new code around the controls is not there for callers that are warm already.
        Prefs.VolumeMaster = 0f;
    }

    static bool Skip() => false;
    static bool NotNow() { Note("   main menu, not now"); return false; }
    static bool Never(string __0) { Note("   link " + __0); return false; }
    static void Failed(string __0) { Errors++; string text = __0.Split('\n')[0]; Note("   !! " + __0.Replace("\n", "\n      ")); if (text.Contains("chunk faulted")) Note("   " + Integrity.Look()); if (ErrorLines.Count < 400) ErrorLines.Add($"{last} => {text}"); }

    // ---- one pass over the interface

    static bool pass, collecting, fired, holding; static int count, target = -1; static string mode = "up", context = "";
    static readonly List<(string? Sig, Window? In, Vector2? At)> seen = new(); static Vector2? spot;
    static LocalTargetInfo? aim; static GlobalTargetInfo? far; static string last = ""; internal static string Last => last;

    static readonly FieldInfo lastWindows = AccessTools.Field(typeof(GUI), "_lastWindows"); static readonly MethodInfo runWindow = AccessTools.Method(typeof(GUI), "RunPendingWindow");

    static void Run(EventType type, int button = 0)
    {
        var e = new Event { type = type, rawType = type, button = button, clickCount = 1, mousePosition = new Vector2(-9999f, -9999f), keyCode = KeyCode.None };
        Event.current = e; GUI.matrix = Matrix4x4.identity; GUI.tooltip = ""; GUIUtility.ResetControlIds(); GUIUtility.ResetGlobalState();
        count = 0; pass = type != EventType.Layout; context = "";
        try
        {
            // The engine gives a click only to the window under the mouse, before anything else sees it. Here each window gets it in turn.
            if (type is EventType.MouseDown or EventType.MouseUp)
                foreach (object window in ((System.Collections.IList)lastWindows.GetValue(null)!).Cast<object>().Reverse().ToArray())
                {
                    if (fired && !collecting) return;
                    e.type = type; try { runWindow.Invoke(null, new[] { window }); } finally { Find.WindowStack.currentlyDrawnWindow = null; }
                }
            if (fired && !collecting) return;
            e.type = type; Current.Root.OnGUI(); GUI.ProcessPendingWindows();
        }
        catch (Exception problem) { GUI.ClearPendingWindows(); Failed("interface: " + problem); }
        finally { pass = false; holding = false; Find.Selector.dragBox.active = false; Find.WorldSelector.dragBox.active = false; }
    }

    static void Collect(string how) { mode = how; collecting = true; fired = false; seen.Clear(); target = -1; Run(EventType.Layout); Run(how == "up" ? EventType.MouseUp : EventType.MouseDown); collecting = false; }

    static bool Press(string how, int index, int button)
    {
        mode = how; target = index; fired = false; holding = false;
        Run(EventType.Layout); Run(how == "up" ? EventType.MouseUp : EventType.MouseDown, button);
        target = -1; return fired;
    }

    /// <summary>Called for every control in the order in which they are drawn. True for the one that is to be pressed.</summary>
    static bool Leaf(string kind)
    {
        if (!pass || (kind == "over") != (mode == "down")) return false;
        if (!GUI.enabled || !Find.WindowStack.CurrentWindowGetsInput) return false;
        int index = count++;
        if (collecting) { seen.Add((Sign(kind), Find.WindowStack.currentlyDrawnWindow, kind == "button" ? spot : null)); spot = null; return false; }
        if (index != target || fired) return false;
        return fired = true;
    }

    static readonly string[] through = { "Verse.Widgets.", "UnityEngine.", "RimCoop.", "Verse.Listing", "Verse.GenUI.", "RimWorld.WidgetRow", "Verse.WidgetRow", "Verse.TabDrawer", "System.", "Verse.Mouse.", "Verse.Command.", "Verse.FloatMenuOption.", "Verse.DefaultWindowDrawing", "RimWorld.DefaultWindowDrawing", "Verse.GizmoGridDrawer" };
    static readonly string[] never = { "MainMenuDrawer", "CoopWindow", "Dialog_Options", "MainTabWindow_Menu", "Page_Mod", "Page_Create", "SaveFileList", "DebugWindows", "DevGUI", "SteamDeck", "LudeonTK", "MouseoverSounds", "TooltipHandler", "Dialog_Debug", "UIHighlighter", "Dialog_KeyBindings", "Dialog_FileList", "TutorialReadout", "ScreenshotMode", "LearningReadout", "Verse.Message+", "ResourceReadout", "CompassWidget" };
    static readonly Dictionary<MethodBase, string> names = new(); static readonly Dictionary<MethodBase, bool> usesMouse = new();

    static string NameOf(MethodBase method)
    {
        if (names.TryGetValue(method, out var name)) return name;
        return names[method] = Regex.Replace((method.DeclaringType != null ? method.DeclaringType.FullName + "." : "") + method.Name, @"_Patch\d+$", "");
    }

    /// <summary>Where in the game's code the control is, or null when it must not be pressed.</summary>
    static string? Sign(string kind)
    {
        var frames = new StackTrace(2, false).GetFrames(); var parts = new List<string>();
        foreach (var frame in frames)
        {
            if (frame.GetMethod() is not { } method) continue;
            string name = NameOf(method);
            if (parts.Count == 0 && through.Any(p => name.StartsWith(p, StringComparison.Ordinal))) continue;
            if (never.Any(name.Contains)) return null;
            if (parts.Count == 0 && kind == "over" && !UsesMouse(method, name)) return null;
            // The same button is drawn from several places.
            if (parts.Count == 0 && context != "" && (name.StartsWith("RimWorld.Map", StringComparison.Ordinal) || name.StartsWith("Verse.FloatMenu.", StringComparison.Ordinal) || name.StartsWith("RimWorld.Planet.WorldGizmo", StringComparison.Ordinal) || name.StartsWith("Verse.Gizmo", StringComparison.Ordinal))) break;
            if (parts.Count < 2) parts.Add(parts.Count == 0 ? $"{name}+{frame.GetILOffset()}" : name);
        }
        return $"{kind} {context}{string.Join(" < ", parts)}";
    }

    /// <summary>Most of the code that asks where the mouse is only wants to light something up.</summary>
    static bool UsesMouse(MethodBase method, string name)
    {
        if (usesMouse.TryGetValue(method, out bool uses)) return uses;
        MethodBase? source = method;
        if (method.DeclaringType == null) { int dot = name.LastIndexOf('.'); source = dot > 0 ? AccessTools.TypeByName(name[..dot]) is { } type ? AccessTools.GetDeclaredMethods(type).Find(m => m.Name == name[(dot + 1)..]) : null : null; }
        try { uses = source != null && PatchProcessor.ReadMethodBody(source).Any(step => step.Value is MethodInfo { Name: "GetMouseButton" or "GetMouseButtonDown" or "get_type" or "get_button" or "Use" } called && (called.DeclaringType == typeof(Input) || called.DeclaringType == typeof(Event))); }
        catch { uses = false; }
        return usesMouse[method] = uses;
    }

    static void Button(Rect __0, ref bool __result)
    {
        if (pass) spot = GUIUtility.GUIToScreenPoint(__0.center);
        if (Leaf("button")) { __result = true; Event.current.Use(); }
        else if (__result && !pass && click != Click.None) { reached = Sign("button"); Reached++; }
    }
    static void Draggable(Rect __0, ref Widgets.DraggableResult __result) { if (pass) spot = GUIUtility.GUIToScreenPoint(__0.center); if (Leaf("button")) { __result = Widgets.DraggableResult.Pressed; Event.current.Use(); } }
    static void Over(ref bool __result) { if (Leaf("over")) { __result = true; holding = true; } }
    static void Held(int __0, ref bool __result) { if (holding && __0 == 0) __result = true; }
    static void Slider(float __2, float __3, float __8, ref float __result) { if (Leaf("slider")) { float value = Mathf.Lerp(__2, __3, (float)dice.NextDouble()); __result = __8 > 0 ? Mathf.Round(value / __8) * __8 : value; } }
    static void Ints(ref IntRange __2, int __3, int __4) { if (Leaf("range")) { int a = dice.Next(__3, __4 + 1), b = dice.Next(__3, __4 + 1); __2 = new IntRange(Math.Min(a, b), Math.Max(a, b)); } }
    static void Floats(ref FloatRange __2, float __3, float __4) { if (Leaf("range")) { float a = Mathf.Lerp(__3, __4, (float)dice.NextDouble()), b = Mathf.Lerp(__3, __4, (float)dice.NextDouble()); __2 = new FloatRange(Math.Min(a, b), Math.Max(a, b)); } }
    static void Qualities(ref QualityRange __2) { if (Leaf("range")) { byte a = (byte)dice.Next(0, 7), b = (byte)dice.Next(0, 7); __2 = new QualityRange((QualityCategory)Math.Min(a, b), (QualityCategory)Math.Max(a, b)); } }
    static void Typed(ref string __result) { if (Leaf("text")) __result = dice.Next(2) == 0 ? dice.Next(0, 60).ToString() : (__result ?? "") + "x"; }
    static void Bar(ref float __6 /* barValue */, ref float __7) { if (Leaf("bar")) __7 = (float)dice.NextDouble(); }

    static void InGizmo(Command __instance)
    {
        var act = __instance switch { Command_Action a => a.action, Command_Toggle t => t.toggleAction, Command_Target g => g.action, _ => (Delegate?)null };
        string label = ""; try { label = __instance.Label ?? ""; } catch { }
        context = $"[{__instance.GetType().Name} {(act == null ? label.ToLowerInvariant() : act.Method.DeclaringType?.FullName + "." + act.Method.Name)}] ";
    }
    static void InOption(FloatMenuOption __instance) => context = $"<{(__instance.action is { } a ? a.Method.DeclaringType?.FullName + "." + a.Method.Name : "nothing")}> ";
    static void OutOf() => context = "";
    static bool Aimed(ref LocalTargetInfo __result) { if (aim is not { } wanted) return true; __result = wanted; return false; }
    static bool AimedFar(ref GlobalTargetInfo __result) { if (far is not { } wanted) return true; __result = wanted; return false; }

    // ---- with the mouse, all the way through the engine

    enum Click { None, Down, Up, Done }
    static Click click; static Vector2 clickAt; static int clickButton; static string? reached; internal static int Clicks, Reached; static bool? real;
    static bool InSight(Vector2 at, Window? of)
    {
        if (at.x < 1 || at.y < 1 || at.x > Screen.width - 2 || at.y > Screen.height - 2) return false;
        return Find.WindowStack.GetWindowAt(at / Prefs.UIScale) == of;
    }

    /// <summary>Runs just before the engine looks at the mouse, and hands it what a real one would: one frame down, the next one up. Without a window the engine has no mouse at all.</summary>
    static void Mouse_()
    {
        if (click is not (Click.Down or Click.Up)) return;
        var at = new Vector2(clickAt.x, Screen.height - 1f - clickAt.y);
        UnityEngine.InputSystem.InputSystem.QueueMouseMove(at); UnityEngine.InputSystem.InputSystem.QueueMouseButton(clickButton, click == Click.Down, at);
        click++;
    }

    // ---- playing

    static Type? wantedTab; static readonly HashSet<Type> openedHere = new(); static Window? lastTop; static int left, rest, aims, uses, stubborn, frame; static int lastCalls;

    /// <summary>One step of the player. False when there is no time left and the interface is quiet.</summary>
    internal static void Frame(bool stop)
    {
        if (!ready) Start();
        if (stop) { if (!quiet) { quiet = true; ByHand(() => Quiet(force: true)); Note("done"); Remember(); } return; }
        if (click != Click.None) { if (click == Click.Done) { click = Click.None; rest = 2; if (reached == null) Note("   the click reached nothing"); else if (!last.StartsWith(reached, StringComparison.Ordinal)) Note("   the click reached " + reached); } return; }
        if (rest-- > 0) return;
        lastCalls = Orders.Calls + Orders.Stores;
        long start = Stopwatch.GetTimestamp();
        try { do Step(); while (Orders.Calls + Orders.Stores == lastCalls && Stopwatch.GetElapsedTime(start).TotalMilliseconds < 11); }
        catch (Exception e) { Failed("driver: " + e); }
        // Let the host answer before looking again, as a person would.
        rest = Orders.Calls + Orders.Stores != lastCalls ? 3 : 0;
    }

    static T Least<T>(IEnumerable<T> from, Func<T, string> name)
    {
        var all = from.Select(x => (x, n: pressed.GetValueOrDefault(name(x)))).ToList(); int least = all.Min(a => a.n);
        var chosen = all.Where(a => a.n == least).ToList(); var one = chosen[dice.Next(chosen.Count)].x;
        pressed[name(one)] = least + 1; return one;
    }

    static void Step()
    {
        frame++;
        if (left-- <= 0) { ByHand(NewScene); return; }
        if (Find.TickManager.Paused && dice.Next(40) == 0) Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
        if (Find.DesignatorManager.SelectedDesignator is { } designator && Find.WindowStack.CurrentWindowGetsInput) { ByHand(() => Use(designator)); return; }
        if (Find.Targeter.IsTargeting) { Aim(); return; }
        if (Find.WorldTargeter.IsTargeting) { AimFar(); return; }
        if (Find.TilePicker.Active) { var picker = Find.TilePicker; for (int i = 0; i < 60; i++) { var tile = RandomTile(12); if (picker.validator(tile)) { Find.WorldInterface.SelectedTile = tile; break; } } }
        // Now and then as if it were drawn, which also shows what can be dragged.
        // Tabs, messages and the like only exist after a frame has been drawn.
        target = -1; mode = "none"; fired = false; Run(EventType.Layout); Run(EventType.Repaint); if (frame % 6 == 0 && Drag()) return;
        string how = dice.Next(5) == 0 ? "down" : "up";
        Collect(how);
        var found = seen.Select((s, i) => (s.Sig, s.In, s.At, Index: i)).Where(s => s.Sig != null).ToList();
        if (wantedTab is { } wanted && how == "up")
        {
            wantedTab = null; var pane = Find.WindowStack.WindowOfType<MainTabWindow_Inspect>();
            if (!seen.Any(s => s.In is ImmediateWindow && s.Sig != null && s.Sig.Contains("Tab"))) Note($"   tab {wanted.Name} shows nothing: open {pane?.OpenTabType?.Name ?? (pane == null ? "no pane" : "nothing")}, selected {Find.Selector.NumSelected}, tabs {string.Join(",", pane?.CurTabs?.Select(t => t.GetType().Name + (t.IsVisible ? "" : " hidden")) ?? Array.Empty<string>())}, controls {string.Join(" | ", seen.Where(s => s.In is ImmediateWindow).Take(4).Select(s => s.Sig ?? "none"))}, windows {string.Join(",", Find.WindowStack.Windows.Select(w => w.GetType().Name + " " + w.ID))}, screen {UI.screenWidth}x{UI.screenHeight}");
        }
        if (found.Count == 0) { if (how == "up") left -= 4; return; }
        var top = Find.WindowStack.Windows.LastOrDefault(w => w is not ImmediateWindow && w.layer is WindowLayer.Dialog or WindowLayer.Super);
        if (top != lastTop) { lastTop = top; if (top is Dialog_InfoCard or Dialog_MapSearch or Dialog_WorldSearch or Dialog_IdeosDuringLanding or Dialog_FactionDuringLanding) { top.Close(doCloseSound: false); lastTop = null; return; } if (top != null) { if (openedHere.Add(top.GetType())) left += 25; string opened = "window " + top.GetType().Name; pressed[opened] = pressed.GetValueOrDefault(opened) + 1; Note($"   {opened}"); } }
        if (dice.Next(100) < 85) { var inside = found.Where(s => top != null ? s.In == top : s.In != null || s.Sig!.Contains('[')).ToList(); if (inside.Count > 0) found = inside; }
        // Nothing new to see here: on to the next scene, or out of this window.
        if (found.Min(s => pressed.GetValueOrDefault(s.Sig!)) > 2 && dice.Next(4) != 0) { if (top != null && dice.Next(3) == 0) ByHand(() => Quiet()); left -= 5; return; }
        var one = Least(found, s => s.Sig!);
        int button = one.Sig!.Contains('[') && dice.Next(4) == 0 ? 1 : 0;
        last = $"{one.Sig}{(button == 1 ? " right" : "")} in {one.In?.GetType().Name ?? "-"}"; Presses++;
        Note($"{last}{(Find.Selector.NumSelected > 0 ? " on " + Find.Selector.FirstSelectedObject : "")}");
        if (how == "up" && one.At is { } at && (real ??= !Environment.GetCommandLineArgs().Any(a => a.Equals("-headless", StringComparison.OrdinalIgnoreCase))) && dice.Next(3) != 0 && InSight(at, one.In)) { Clicks++; clickAt = at; clickButton = button; click = Click.Down; reached = null; Note($"   with the mouse at {at}"); return; }
        if (!Press(how, one.Index, button)) { Lost++; Note("   not there any more"); }
    }

    static bool Drag()
    {
        var ways = new List<(string, Action)>();
        for (int g = 0; g < ReorderableWidget.groups.Count; g++)
        {
            int size = ReorderableWidget.reorderables.Count(r => r.groupID == g); var act = ReorderableWidget.groups[g].reorderedAction;
            if (size > 1 && act != null) ways.Add(($"reorder {act.Method.DeclaringType?.FullName}.{act.Method.Name}", () => act(dice.Next(size), dice.Next(size + 1))));
        }
        foreach (var area in DragAndDropWidget.dropAreas)
            if (DragAndDropWidget.draggables.Where(d => d.groupID == area.groupID).ToList() is { Count: > 0 } things && area.onDrop is { } drop)
                ways.Add(($"drop {drop.Method.DeclaringType?.FullName}.{drop.Method.Name}", () => drop(things[dice.Next(things.Count)].context)));
        if (ways.Count == 0 || dice.Next(3) != 0) return false;
        var (name, run) = Least(ways, w => w.Item1); last = name; Presses++; Note(name); ByHand(run);
        return true;
    }

    /// <summary>Where the game's code is called as the interface would, but not by running the interface. Everywhere else the mod has to notice by itself that it is the player who acts.</summary>
    static void ByHand(Action act) { Event.current ??= new Event { type = EventType.Used }; Orders.Interface = true; try { act(); } finally { Orders.Interface = false; } }

    static PlanetTile RandomTile(int away)
    {
        var home = Find.CurrentMap?.Tile ?? Find.WorldObjects.AllWorldObjects.First(o => o.Tile.Valid && o.Tile.LayerDef.isSpace == false).Tile;
        var from = (Find.WorldSelector.FirstSelectedObject?.Tile ?? home); if (!from.Valid) from = home;
        var tile = from; var near = new List<PlanetTile>();
        for (int n = dice.Next(1, away + 1); n > 0; n--) { near.Clear(); Find.WorldGrid.GetTileNeighbors(tile, near); tile = near[dice.Next(near.Count)]; }
        return tile;
    }

    static IntVec3 RandomCell(Map map, int around = 55) { var c = map.Center + new IntVec3(dice.Next(-around, around + 1), 0, dice.Next(-around, around + 1)); return c.InBounds(map) ? c : map.Center; }

    static void Aim()
    {
        var map = Find.CurrentMap; var targeter = Find.Targeter; var source = targeter.targetingSource; var how = source?.targetParams ?? targeter.targetParams;
        var things = map.mapPawns.AllPawnsSpawned.Cast<Thing>().Concat(Enumerable.Range(0, 250).Select(_ => map.listerThings.AllThings[dice.Next(map.listerThings.AllThings.Count)])).OrderBy(_ => dice.Next());
        bool Fits(LocalTargetInfo t)
        {
            if (how != null && !how.CanTarget(t.ToTargetInfo(map))) return false;
            Orders.Muted++; try { return source != null ? source.CanHitTarget(t) && source.ValidateTarget(t, showMessages: false) : targeter.targetValidator?.Invoke(t) ?? true; } finally { Orders.Muted--; }
        }
        var options = things.Select(t => (LocalTargetInfo)t).Concat(Enumerable.Range(0, 120).Select(_ => (LocalTargetInfo)RandomCell(map, 30)));
        LocalTargetInfo? chosen = null; foreach (var one in options) if (Fits(one)) { chosen = one; break; }
        if (chosen == null || ++aims > 5) { aims = 0; Note("   gives up aiming"); targeter.StopTargeting(); return; }
        last += $" at {chosen}"; Note($"   at {chosen}");
        aim = chosen; try { mode = "none"; fired = false; Run(EventType.Layout); Run(EventType.MouseDown); } finally { aim = null; }
    }

    static void AimFar()
    {
        var targeter = Find.WorldTargeter; var near = Find.WorldObjects.AllWorldObjects.OrderBy(_ => dice.Next()).Take(60).Select(o => new GlobalTargetInfo(o)).Concat(Enumerable.Range(0, 40).Select(_ => new GlobalTargetInfo(RandomTile(15))));
        GlobalTargetInfo? chosen = null; foreach (var one in near) if (targeter.canSelectTarget == null || targeter.canSelectTarget(one)) { chosen = one; if (dice.Next(3) == 0) break; }
        if (chosen == null || ++aims > 8) { aims = 0; Note("   gives up aiming on the world"); targeter.StopTargeting(); return; }
        last += $" at {chosen}"; Note($"   at {chosen}");
        far = chosen; try { mode = "none"; fired = false; Run(EventType.Layout); Run(EventType.MouseDown); } finally { far = null; }
    }

    static void Use(Designator d)
    {
        var map = Find.CurrentMap;
        if (uses++ > 1 || WorldRendererUtility.WorldSelected) { uses = 0; Find.DesignatorManager.Deselect(); left = 0; return; }
        if (d is Designator_Place place && dice.Next(2) == 0) place.placingRot = new Rot4(dice.Next(4));
        var cells = map.listerThings.AllThings.Where(t => t.Spawned).OrderBy(_ => dice.Next()).Take(250).Select(t => t.Position).Concat(Enumerable.Range(0, 250).Select(_ => RandomCell(map)));
        IntVec3 cell = IntVec3.Invalid; foreach (var c in cells) if (d.CanDesignateCell(c).Accepted) { cell = c; break; }
        string name = $"designator {d.GetType().Name} {d.Label}"; pressed[name] = pressed.GetValueOrDefault(name) + 1;
        if (!cell.IsValid) { Note($"   nowhere for {name}"); uses = 9; return; }
        last = $"{name} at {cell}"; Presses++; Note(last);
        if (d.DrawStyleCategory != null) { d.DesignateMultiCell(CellRect.CenteredOn(cell, dice.Next(1, 4)).Cells.Where(c => c.InBounds(map) && d.CanDesignateCell(c).Accepted).ToList()); return; }
        d.DesignateSingleCell(cell); d.Finalize(somethingSucceeded: true);
    }

    static void Quiet(bool force = false)
    {
        if (Find.Targeter.IsTargeting) Find.Targeter.StopTargeting(); if (Find.WorldTargeter.IsTargeting) Find.WorldTargeter.StopTargeting(); if (Find.TilePicker.Active) Find.TilePicker.StopTargeting();
        Find.DesignatorManager.Deselect(); aims = uses = 0;
        foreach (var window in Find.WindowStack.Windows.Where(w => w is not ImmediateWindow && w.layer != WindowLayer.GameUI).Reverse().ToList())
        {
            if (window.closeOnCancel && !force) window.OnCancelKeyPressed(); else if (force || stubborn > 3) { Note($"   closes {window.GetType().Name} by force"); window.Close(doCloseSound: false); }
        }
        stubborn = Find.WindowStack.Windows.Any(w => w is not ImmediateWindow && w.layer is WindowLayer.Dialog or WindowLayer.Super) ? stubborn + 1 : 0;
        if (Find.MainTabsRoot.OpenTab != null) Find.MainTabsRoot.EscapeCurrentTab(playSound: false);
    }

    static string KindOf(Thing t) => t is Pawn p ? $"{p.kindDef.defName} {p.Faction?.def.defName} {p.guest?.GuestStatus} {p.IsMutant} {p.DevelopmentalStage} {(p.IsColonist ? $"{p.genes?.Xenotype?.defName} {p.royalty?.MostSeniorTitle != null} {p.mechanitor != null}" : "")}" : t.def.defName;

    static void NewScene()
    {
        Quiet(); left = dice.Next(6, 22); Scenes++; openedHere.Clear();
        if (stubborn > 0) { Note($"scene: goes on with {Find.WindowStack.Windows.Last(w => w is not ImmediateWindow).GetType().Name}"); return; }
        if (Find.TickManager.Paused) Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
        var map = Find.CurrentMap ?? Find.Maps.FirstOrDefault(); int roll = map == null ? 99 : dice.Next(100);
        if (roll < 85) { if (WorldRendererUtility.WorldSelected) CameraJumper.TryHideWorld(); }
        var selector = Find.Selector; selector.ClearSelection(); last = "";
        if (roll < 28)
        {
            var kinds = map.listerThings.AllThings.Where(t => t.Spawned && !t.Fogged() && (t is Pawn || t.def.inspectorTabsResolved?.Count > 0) && ThingSelectionUtility.SelectableByMapClick(t)).GroupBy(KindOf).Select(g => g.ElementAt(dice.Next(g.Count())));
            var pairs = new List<(Thing thing, InspectTabBase tab)>();
            foreach (var one in kinds)
            {
                selector.ClearSelection(); selector.Select(one, playSound: false);
                foreach (var tab in one.GetInspectTabs() ?? Enumerable.Empty<InspectTabBase>()) if (tab.IsVisible && !tab.Hidden) pairs.Add((one, tab));
            }
            var (chosen, shown) = Least(pairs, p => $"tab {p.tab.GetType().Name} {(p.thing is Pawn ? p.thing.def.race.Humanlike ? "person" : "beast" : p.thing.def.thingClass.Name)}");
            selector.ClearSelection(); selector.Select(chosen, playSound: false); Find.MainTabsRoot.SetCurrentTab(MainButtonDefOf.Inspect, playSound: false);
            Find.WindowStack.WindowOfType<MainTabWindow_Inspect>().OpenTabType = shown.GetType(); wantedTab = shown.GetType(); left += 12; Note($"scene: {chosen} tab {shown.GetType().Name}");
        }
        else if (roll < 46)
        {
            var thing = Least(map.listerThings.AllThings.Where(t => t.Spawned && !t.Fogged() && (t is Pawn or Building || t.def.comps.Count > 0 || dice.Next(6) == 0) && ThingSelectionUtility.SelectableByMapClick(t)), t => "select " + KindOf(t));
            selector.Select(thing, playSound: false); Note($"scene: selects {thing}");
            Find.MainTabsRoot.SetCurrentTab(MainButtonDefOf.Inspect, playSound: false);
            var tabs = thing.GetInspectTabs()?.Where(t => t.IsVisible && !t.Hidden).ToList();
            if (tabs is { Count: > 0 } && dice.Next(10) < 7) { var tab = Least(tabs, t => "tab " + t.GetType().Name); Find.WindowStack.WindowOfType<MainTabWindow_Inspect>().OpenTabType = tab.GetType(); Note($"   tab {tab.GetType().Name}"); }
        }
        else if (roll < 60)
        {
            var pawns = map.mapPawns.AllPawnsSpawned.Where(p => p.IsPlayerControlled && !p.Downed).ToList(); if (pawns.Count == 0) return;
            var pawn = Least(pawns, p => "commands " + KindOf(p)); if (dice.Next(3) == 0 && pawn.drafter != null) pawn.drafter.Drafted = !pawn.Drafted;
            var chosen = new List<Pawn> { pawn }; if (dice.Next(4) == 0) chosen.AddRange(pawns.Where(p => p != pawn && p.Drafted == pawn.Drafted).Take(2));
            foreach (var p in chosen) selector.Select(p, playSound: false);
            for (int i = 0; i < 12; i++)
            {
                var goal = Least(map.listerThings.AllThings.Where(t => t.Spawned && !t.Fogged()), t => $"right {pawn.Drafted} {KindOf(t)}");
                var options = FloatMenuMakerMap.GetOptions(chosen, goal.DrawPos, out _); if (options.Count(o => !o.Disabled) == 0) continue;
                Note($"scene: {string.Join(", ", chosen)} right-click {goal}, {options.Count} options"); Find.WindowStack.Add(new FloatMenuMap(options, "", goal.DrawPos)); left = Math.Min(left, 8); break;
            }
        }
        else if (roll < 61) { Find.WindowStack.Add(new Page_SelectStorytellerInGame()); Note("scene: storyteller"); }
        else if (roll < 73)
        {
            var tab = Least(DefDatabase<MainButtonDef>.AllDefs.Where(d => d.tabWindowClass != null && d != MainButtonDefOf.Menu && d != MainButtonDefOf.Inspect && !d.Worker.Disabled), d => "main " + d.defName);
            Note($"scene: opens {tab.defName}"); Find.MainTabsRoot.SetCurrentTab(tab, playSound: false); left += 30;
        }
        else if (roll < 81)
        {
            var designator = Least(DefDatabase<DesignationCategoryDef>.AllDefs.SelectMany(c => c.ResolvedAllowedDesignators).Where(d => d.Visible && !d.Disabled), d => "build " + d.GetType().Name + d.Label);
            Note($"scene: {designator.GetType().Name} {designator.Label}"); designator.ProcessInput(new Event()); left = Math.Min(left, 8);
        }
        else if (roll < 85)
        {
            var zone = map.zoneManager.AllZones.Cast<object>().Concat(map.planManager.AllPlans).ToList(); if (zone.Count == 0) return;
            var one = Least(zone, z => "zone " + z.GetType().Name); Note($"scene: selects {one}"); selector.Select(one, playSound: false); Find.MainTabsRoot.SetCurrentTab(MainButtonDefOf.Inspect, playSound: false);
        }
        else
        {
            CameraJumper.TryShowWorld(); Find.WorldSelector.ClearSelection(); var caravans = Find.WorldObjects.Caravans.Where(c => c.IsPlayerControlled).ToList();
            if (dice.Next(3) == 0 && caravans.Count > 0)
            {
                var caravan = Least(caravans, c => "caravan " + caravans.IndexOf(c)); Find.WorldSelector.Select(caravan, playSound: false);
                foreach (var goal in Find.WorldObjects.AllWorldObjects.OrderBy(o => o.Tile == caravan.Tile ? 0 : 1 + dice.Next(100)).Take(20))
                {
                    var options = FloatMenuMakerWorld.ChoicesAtFor(goal.Tile, caravan); if (options.Count == 0 || dice.Next(3) == 0) continue;
                    Note($"scene: {caravan} right-click {goal}, {options.Count} options"); Find.WindowStack.Add(new FloatMenuWorld(options, "", default)); return;
                }
            }
            var place = Least(dice.Next(2) == 0 && caravans.Count > 0 ? caravans.Cast<WorldObject>() : Find.WorldObjects.AllWorldObjects, o => "place " + o.def.defName + o.Faction?.IsPlayer);
            Find.WorldSelector.Select(place, playSound: false); Note($"scene: selects {place}");
            var tabs = place.GetInspectTabs()?.Where(t => t.IsVisible && !t.Hidden).ToList(); Find.MainTabsRoot.EscapeCurrentTab(playSound: false);
            if (tabs is { Count: > 0 } && Find.World.UI.inspectPane is { } pane) { var tab = Least(tabs, t => "tab " + t.GetType().Name); pane.OpenTabType = tab.GetType(); }
        }
    }

    internal static string Report() => $"fuzz: {Presses} presses ({Clicks} with the mouse, {Reached} of them reached a control) in {Scenes} scenes, {pressed.Count} different, {Lost} lost, {Errors} errors, {Orders.Calls} orders, {Orders.Stores} values, {Orders.Failed} not sent, {Orders.Waits} waits (worst {Orders.WaitWorstMs:N0} ms), only here {Orders.OnlyHere.Values.Sum()}" +
        $"\n  only here: {string.Join(", ", Orders.OnlyHere.OrderByDescending(p => p.Value).Select(p => $"{p.Key} {p.Value}"))}" +
        $"\n  orders not from the interface: {string.Join(", ", Orders.Unprompted.OrderByDescending(p => p.Value).Select(p => $"{p.Key} {p.Value}"))}" +
        string.Concat(ErrorLines.GroupBy(l => Regex.Replace(l[(l.IndexOf(" => ", StringComparison.Ordinal) + 4)..], @"\d+", "#")).OrderByDescending(g => g.Count()).Take(60).Select(g => $"\n  error {g.Count()}x {g.First()}"));
}
