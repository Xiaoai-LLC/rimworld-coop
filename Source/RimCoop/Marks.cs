using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop;

/// <summary>
/// Useful Marks calls its marks by their place in a list, and so do its page, what is chosen there, and its menus. When somebody
/// else adds one, moves one or takes one away, all of that would be about the neighbour. So what is chosen moves along, and a
/// menu that is open is closed. The page also writes the name in its text box to the mark again and again, which would undo
/// what another player has just typed. The conditions of a mark go by their place as well.
/// </summary>
internal static class Marks
{
    static bool sought; static Type? home, page; static FieldInfo all = null!, chosen = null!, typed = null!, dragged = null!, dragging = null!;
    static bool There
    {
        get
        {
            if (!sought && (sought = true) && AccessTools.TypeByName("UsefulMarks.PawnLabelCustomColors_WorldComponent") is { } type && AccessTools.TypeByName("UsefulMarks.Dialog_EditMarkers") is { } dialog)
            {
                all = AccessTools.Field(type, "UserMarkers"); chosen = AccessTools.Field(dialog, "MultiSelected"); typed = AccessTools.Field(dialog, "editBuffer");
                dragged = AccessTools.Field(dialog, "draggedIndex"); dragging = AccessTools.Field(dialog, "isDragging");
                if (new[] { all, chosen, typed, dragged, dragging }.All(f => f != null)) { home = type; page = dialog; }
            }
            return home != null;
        }
    }

    internal sealed class Was { internal object Of = null!; internal List<object> Marks = new(); internal List<string> Looks = new(), Names = new(), Kinds = new(); internal List<(object Of, List<int>? Ticked)> Conditions = new(); }

    /// <summary>Before something comes from another player. Null: it has nothing to do with this mod.</summary>
    internal static Was? Before(object? component) => component != null && There && home!.IsInstanceOfType(component) && KnowFactions() ? Look(component) : null;
    internal static Was? Before(MethodBase order) => order.DeclaringType!.Assembly is var of && There && home!.Assembly == of && Find.World?.components.Find(home.IsInstanceOfType) is { } component && GrowFactions() ? Look(component) : null;

    static string known = ""; static int knownPlace = -1; static float typedAt = -10;
    /// <summary>Guest: the name that came while this player was writing. If nothing newer comes, it is the one that counts.</summary>
    static (object Of, string Name)? held;
    /// <summary>Guest: the chosen mark is not in what has come. It may only be too new for that.</summary>
    static (string Look, float At)? lost;
    static string Typed { get => (string?)typed.GetValue(null) ?? ""; set { typed.SetValue(null, value); known = value; } }
    static int Place => (List<int>)chosen.GetValue(null)! is { Count: > 0 } picked ? picked[^1] : -1;
    /// <summary>In every frame: notes when this player writes something in the box.</summary>
    internal static void Frame()
    {
        if (!There) return;
        foreach (var window in Find.WindowStack.Windows) if (window is FloatMenuGrid menu) Frames(menu);
        string text = Typed; int place = Place; if (place == knownPlace && text != known) typedAt = Time.realtimeSinceStartup;
        if (held is { } name)
        {
            // What this player writes now comes back from the host anyway.
            if (place != knownPlace || text != known || all.GetValue(name.Of) is not IList marks || place < 0 || place >= marks.Count) held = null;
            else if (Time.realtimeSinceStartup > typedAt + 1.5f) { held = null; dynamic mark = marks[place]!; mark.description = name.Name; text = Typed = name.Name; }
        }
        known = text; knownPlace = place;
    }

    // ---- the condition "faction" has a list of its own, of what is in the world, and loading asks for it while the world does not count as open

    static FieldInfo? factions; static MethodInfo? scan;
    internal static void Arm(Harmony harmony)
    {
        if (!There || AccessTools.TypeByName("UsefulMarks.MarkerConditionFaction") is not { } type) return;
        factions = AccessTools.Field(type, "trackableFactions"); scan = AccessTools.Method(type, "Scan");
        if (factions == null || scan == null) return;
        harmony.Patch(scan, postfix: new HarmonyMethod(typeof(Marks), nameof(EachOnce)));
        // The list may be older than this session. The marks of the host hold places in it.
        var with = new List<object>();
        if (Find.World?.components.Find(home!.IsInstanceOfType) is { } component && all.GetValue(component) is IList marks)
            foreach (dynamic mark in marks) if (mark?.conditions is IList conditions) with.AddRange(conditions.Cast<object?>().Where(type.IsInstanceOfType)!);
        EachOnce();
        foreach (dynamic condition in with) { var kinds = (List<FactionDef>)condition.Tracking; var once = kinds.Distinct().ToList(); kinds.Clear(); kinds.AddRange(once); condition.UpdateToggledIndices(); }
    }
    /// <summary>Two factions of one kind make loading fail.</summary>
    static void EachOnce() { if (factions!.GetValue(null) is List<FactionDef> all) { var once = all.Distinct().ToList(); all.Clear(); all.AddRange(once); } }
    /// <summary>Guest, before a state is taken over. The host's marks hold places in that list, so there it stays as it is.</summary>
    static bool KnowFactions()
    {
        if (scan != null && factions!.GetValue(null) is List<FactionDef> all && (all.Count == 0 || all.Distinct().Count() != all.Count || Find.FactionManager.AllFactions.Any(f => !f.IsPlayer && !all.Contains(f.def)))) scan.Invoke(null, null);
        return true;
    }

    /// <summary>Host, before an order: the mod looks only once at what factions there are. New ones go to the end, so that the places of the others stay.</summary>
    static bool GrowFactions()
    {
        if (factions?.GetValue(null) is List<FactionDef> known) foreach (var faction in Find.FactionManager.AllFactions) if (!faction.IsPlayer && !known.Contains(faction.def)) known.Add(faction.def);
        return true;
    }

    // ---- the menu of a pawn draws a frame around the marks it had when the menu was opened

    static FieldInfo? framed;
    static void Frames(FloatMenuGrid menu)
    {
        foreach (var option in menu.options)
            if (option.GetType().Name == "FloatMenuGridOptionMarker" && Specials.Held(option.action?.Target, "pawn") is Pawn pawn && Specials.Held(option.action?.Target, "idx") is int mark && Find.World.components.Find(home!.IsInstanceOfType) is { } component)
                (framed ??= AccessTools.Field(option.GetType(), "alreadyAssigned")).SetValue(option, (bool)((dynamic)component).IsUserAssigned(mark, pawn));
    }

    /// <summary>First whether this player has written something since the last frame.</summary>
    static Was Look(object component) { Frame(); return Note(component); }

    static Was Note(object component)
    {
        var was = new Was { Of = component };
        foreach (object mark in (IEnumerable?)all.GetValue(component) ?? Array.Empty<object>()) { was.Marks.Add(mark); was.Looks.Add(LookOf(mark)); was.Names.Add(NameOf(mark)); NoteConditions(was, mark); }
        return was;
    }
    static void NoteConditions(Was was, dynamic mark)
    {
        string kinds = "";
        foreach (object? one in (IEnumerable?)mark.conditions ?? Array.Empty<object>()) { kinds += one?.GetType().Name + ","; if (one != null) was.Conditions.Add((one, ((dynamic)one).Toggled as List<int>)); }
        was.Kinds.Add(kinds);
    }
    static string NameOf(dynamic mark) => (string?)mark.description ?? "";
    // A colour loses a little when it is written down, so it is not taken too exactly.
    static string LookOf(dynamic mark) => $"{(string?)mark.iconName}|{NameOf(mark)}|{(int)mark.atSide}|{(int)mark.priority}|{((Color)mark.color).ToString("F2")}|{((Color)mark.colorAccent).ToString("F2")}";

    internal static void After(Was? was)
    {
        if (was == null) return;
        held = null; if (Session.IsReplica) KeepLists(was);
        var now = Note(was.Of); int n = was.Marks.Count, m = now.Marks.Count; var places = Enumerable.Repeat(-1, n).ToArray(); var taken = new bool[m];
        // The host's marks stay the same objects. A guest fills the ones it has from the front, whichever they were.
        bool objects = !Session.IsReplica;
        bool Same(int i, int j) => objects ? ReferenceEquals(was.Marks[i], now.Marks[j]) : was.Looks[i] == now.Looks[j];
        void Put(int i, int j) { places[i] = j; taken[j] = true; }
        // A new one comes in front, and may look like the one that was there.
        int tail = 0, head = 0; while (tail < n && tail < m && Same(n - 1 - tail, m - 1 - tail)) { Put(n - 1 - tail, m - 1 - tail); tail++; }
        while (head < n - tail && head < m - tail && Same(head, head)) { Put(head, head); head++; }
        for (int i = head; i < n - tail; i++) for (int j = head; j < m - tail; j++) if (!taken[j] && Same(i, j)) { Put(i, j); break; }
        // One that has only been changed.
        if (n == m) for (int i = 0; i < n; i++) if (places[i] < 0 && !taken[i]) Put(i, i);

        int To(int i) => i >= 0 && i < n ? places[i] : -1;
        var picked = (List<int>)chosen.GetValue(null)!; int last = Place;
        if (last >= 0 && last < n)
        {
            // Whoever is writing at this moment goes on: what comes in may be older than the last letters.
            if (places[last] < 0) Typed = ""; else if (Typed == was.Names[last] && Time.realtimeSinceStartup > typedAt + 1) Typed = now.Names[places[last]];
            else if (Session.IsReplica && Typed != now.Names[places[last]]) held = (was.Of, now.Names[places[last]]);
        }
        var before = lost; if (Session.IsReplica && last >= 0 && last < n) lost = places[last] < 0 ? (was.Looks[last], Time.realtimeSinceStartup) : null;
        bool other = last >= 0 && last < n && places[last] >= 0 && was.Kinds[last] != now.Kinds[places[last]];
        if (n == m && places.Select((to, i) => to == i).All(x => x)) { if (other) CloseMenus(); return; }
        var moved = picked.Select(To).Where(i => i >= 0).ToList(); if (last >= 0 && To(last) < 0) moved.Clear();
        picked.Clear(); picked.AddRange(moved);
        if (last < 0 && before is { } gone && Time.realtimeSinceStartup < gone.At + 2 && Enumerable.Range(0, m).Where(j => !taken[j] && now.Looks[j] == gone.Look).Append(-1).First() is >= 0 and var back)
        { lost = null; picked.Add(back); Typed = now.Names[back]; }
        knownPlace = Place;
        foreach (var window in Find.WindowStack.Windows.ToList())
            if (page!.IsInstanceOfType(window)) { int to = To((int)dragged.GetValue(window)!); dragged.SetValue(window, to); if (to < 0) dragging.SetValue(window, false); }
        CloseMenus();
    }

    static void CloseMenus() { foreach (var window in Find.WindowStack.Windows.ToList()) if (IsMenu(window)) window.Close(doCloseSound: false); }

    /// <summary>A menu with ticks looks at the list that the condition had when it was opened, and loading makes a new one.</summary>
    static void KeepLists(Was was)
    {
        foreach (var (of, ticked) in was.Conditions)
        {
            dynamic one = of; if (ticked == null || one.Toggled is not List<int> fresh || ReferenceEquals(fresh, ticked)) continue;
            ticked.Clear(); ticked.AddRange(fresh); one.Toggled = ticked;
        }
    }

    static bool IsMenu(Window window) => window switch
    {
        FloatMenu menu => menu.options.Exists(o => IsHere(o.action)),
        FloatMenuGrid grid => grid.options.Exists(o => IsHere(o.action)),
        _ => false,
    };
    static bool IsHere(Delegate? action) => action?.Method.DeclaringType?.Assembly == home!.Assembly;
}
