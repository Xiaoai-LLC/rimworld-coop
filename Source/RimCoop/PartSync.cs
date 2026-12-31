using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;
using Verse.AI.Group;
using Verse.Sound;

using Derived = RimCoop.Refresh;

namespace RimCoop;

/// <summary>Some fields of the running game, saved and loaded as if they were an object of their own.</summary>
public sealed class Piece : IExposable
{
    internal Action? Look;
    /// <summary>Whose fields they are.</summary>
    internal object? Of;
    public void ExposeData() => Look?.Invoke();
}

/// <summary>Who has reserved what. The order menu shows it; the job behind it does not exist on the replica.</summary>
public sealed class ReservationView : IExposable
{
    internal Pawn? Claimant; internal LocalTargetInfo Target; internal int MaxPawns, StackCount; internal ReservationLayerDef? Layer;
    public void ExposeData()
    {
        Scribe_References.Look(ref Claimant, "c"); Scribe_TargetInfo.Look(ref Target, "t");
        Scribe_Values.Look(ref MaxPawns, "m"); Scribe_Values.Look(ref StackCount, "s"); Scribe_Defs.Look(ref Layer, "l");
    }
}

/// <summary>
/// Everything in a save besides what is on the ground: research, policies, letters, quests, factions,
/// ideoligions, the world map, areas and so on. Each part is compared with what was sent last and
/// loaded into the objects that the replica already has.
/// </summary>
internal static class PartSync
{
    const double BudgetMs = 0.6;
    /// <summary>A part may use this share of the host's time at most, so what is slow to look at is looked at rarely.</summary>
    const double Share = 0.0012;

    // ---- one part or one item of a list

    sealed class Unit
    {
        internal Part Part = null!; internal object Item = null!; internal string Id = ""; internal int Hash;
        internal long NextAt, HoldUntil; internal double CostMs; internal bool Force, Hurry;
    }

    abstract class Part
    {
        internal string Name = ""; internal double Every; internal Map? Map; internal int Index;
        /// <summary>Which object the part shows, to find it again when an order has changed it.</summary>
        internal Func<object?>? Owner;
        internal readonly Dictionary<string, Unit> Units = new();
        internal List<string> Order = new(); internal bool OrderChanged;
        internal abstract void List(Action<string, object> found);
        internal abstract IExposable Saved(object item);
        internal abstract void Apply(List<string>? order, byte[]? xml);
    }

    sealed class Whole : Part
    {
        internal Action Look = null!; internal Action? Before, After;
        readonly Piece piece = new();
        internal override void List(Action<string, object> found) => found("", this);
        internal override IExposable Saved(object item) { piece.Look = Look; return piece; }
        internal override void Apply(List<string>? order, byte[]? xml)
        {
            if (xml == null) return;
            Before?.Invoke();
            try { LateNames.Came(Index, Map?.uniqueID ?? -1, Fragment.Load(xml, targets: new[] { new Piece { Look = Look, Of = Owner?.Invoke() } }), _ => ""); } finally { After?.Invoke(); }
        }
    }

    sealed class Many<T> : Part where T : class
    {
        internal Func<IEnumerable<T>> Get = null!; internal Func<T, string> Id = null!;
        /// <summary>Runs before references are resolved: an item often needs to know its list by then.</summary>
        internal Action<T>? Link;
        /// <summary>All items in order, those that are new, those that are gone, and those that were just loaded.</summary>
        internal Action<List<T>, List<T>, List<T>, List<T>> Set = null!;
        internal override void List(Action<string, object> found) { foreach (var item in Get()) if (item != null) found(Id(item), item); }
        internal override IExposable Saved(object item) => (IExposable)item;
        internal override void Apply(List<string>? order, byte[]? xml)
        {
            var before = Get().Where(x => x != null).ToList();
            var items = new Dictionary<string, T>(); foreach (var item in before) items[Id(item)] = item;
            var loaded = xml == null ? new List<T>() : Fragment.Load(xml, fresh => { if (Link != null) foreach (var one in fresh.OfType<T>()) Link(one); }).OfType<T>().ToList();
            foreach (var one in loaded) items[Id(one)] = one;
            if (xml != null) LateNames.Came(Index, Map?.uniqueID ?? -1, loaded.OfType<IExposable>(), one => one is T item ? Id(item) : "");
            var now = new List<T>();
            foreach (var id in order ?? before.Select(Id).Concat(loaded.Select(Id)).Distinct().ToList())
                if (items.TryGetValue(id, out var item)) now.Add(item); else Missing.Add($"{Name} {id}");
            var had = before.ToHashSet<T>(ReferenceEqualityComparer.Instance); var has = now.ToHashSet<T>(ReferenceEqualityComparer.Instance);
            Set(now, now.Where(x => !had.Contains(x)).ToList(), before.Where(x => !has.Contains(x)).ToList(), loaded);
        }
    }

    /// <summary>Items the host named but never sent. Should stay empty.</summary>
    internal static readonly List<string> Missing = new();
    /// <summary>What takes the host longest to look at.</summary>
    internal static string Slowest => string.Join(", ", units.OrderByDescending(u => u.CostMs).Take(6).Select(u => $"{u.Part.Name} {u.Id} {u.CostMs:N1} ms"));

    // ---- what there is

    static readonly List<Part> parts = new();
    static readonly List<Unit> units = new();
    static int at;
    internal static long Sent, Bytes, Checked;
    internal static readonly Dictionary<string, (int Count, long Bytes)> ByName = new();
    static readonly string[] noLabels = Array.Empty<string>();

    static void Add(Part part, string name, double every, Map? map = null) { part.Name = name; part.Every = every; part.Map = map; part.Index = parts.Count; parts.Add(part); }
    static void AddWhole(string name, double every, Func<object?> owner, Action look, Action? after = null, Action? before = null, Map? map = null) =>
        Add(new Whole { Look = look, Owner = owner, After = after, Before = before }, name, every, map);
    static void AddMany<T>(string name, double every, Func<IEnumerable<T>> get, Func<T, string> id, Action<List<T>, List<T>, List<T>, List<T>> set, Action<T>? link = null, Func<object?>? owner = null, Map? map = null) where T : class =>
        Add(new Many<T> { Get = get, Id = id, Set = set, Link = link, Owner = owner }, name, every, map);
    static void Fill<T>(List<T> list, List<T> now) { list.Clear(); list.AddRange(now); }

    /// <summary>The same list on both sides, so that a number is enough to name a part.</summary>
    static void Build()
    {
        parts.Clear();
        var game = Current.Game; var world = game.World;
        AddWhole("settings", 1, () => game.playSettings, SharedSettings);
        AddMany("outfits", 2, () => game.outfitDatabase.AllOutfits, p => p.id.ToString(), (now, _, _, _) => Fill(game.outfitDatabase.outfits, now), owner: () => game.outfitDatabase);
        AddMany("drugs", 2, () => game.drugPolicyDatabase.AllPolicies, p => p.id.ToString(), (now, _, _, _) => Fill(game.drugPolicyDatabase.policies, now), owner: () => game.drugPolicyDatabase);
        AddMany("food", 2, () => game.foodRestrictionDatabase.AllFoodRestrictions, p => p.id.ToString(), (now, _, _, _) => Fill(game.foodRestrictionDatabase.foodRestrictions, now), owner: () => game.foodRestrictionDatabase);
        AddMany("reading", 2, () => game.readingPolicyDatabase.AllReadingPolicies, p => p.id.ToString(), (now, _, _, _) => Fill(game.readingPolicyDatabase.readingPolicies, now), owner: () => game.readingPolicyDatabase);
        AddWhole("research", 2, () => game.researchManager, () => game.researchManager.ExposeData());
        AddWhole("analysis", 5, () => game.analysisManager, () => game.analysisManager.ExposeData());
        AddWhole("codex", 5, () => game.entityCodex, () => game.entityCodex.ExposeData());
        AddWhole("hidden", 5, () => game.hiddenItemsManager, () => game.hiddenItemsManager.ExposeData());
        AddWhole("rules", 10, () => game.rules, () => game.rules.ExposeData());
        AddWhole("ending", 2, () => game.gameEnder, () => game.gameEnder.ExposeData());
        AddWhole("storyteller", 5, () => game.storyteller, () => game.storyteller.ExposeData(), Specials.DifficultyMayDiffer);
        AddWhole("watcher", 20, () => game.storyWatcher, () => game.storyWatcher.ExposeData());
        // A faction needs what it believes in as soon as it is there.
        AddMany("ideos", 5, () => world.ideoManager.ideos, i => i.id.ToString(), (now, _, _, _) => Fill(world.ideoManager.ideos, now), owner: () => world.ideoManager);
        AddMany("factions", 3, () => world.factionManager.allFactions, f => f.loadID.ToString(), (now, _, _, _) => { Fill(world.factionManager.allFactions, now); world.factionManager.RecacheFactions(); ColoredText.ClearCache(); }, owner: () => world.factionManager);
        AddWhole("ideology", 5, () => world.ideoManager, () =>
        {
            Scribe_Values.Look(ref world.ideoManager.classicMode, "classicMode"); Scribe_Collections.Look(ref world.ideoManager.selectedStyleCategories, "styles", LookMode.Def);
            Scribe_Values.Look(ref world.ideoManager.lastPsychicRitualPerformedTick, "psychic"); Scribe_Values.Look(ref world.ideoManager.lastResettledTick, "resettled");
        }, Specials.StylesChanged);
        AddWhole("history", 30, () => game.history, () => LookHistory(game.history));
        AddMany("tales", 60, () => game.taleManager.tales, t => t.GetUniqueLoadID(), (now, _, _, _) => Fill(game.taleManager.tales, now));
        AddMany("playlog", 5, () => game.playLog.entries, e => e.GetUniqueLoadID(), (now, fresh, _, _) => { Fill(game.playLog.entries, now); ModHelp.Said(fresh); });
        AddMany("battles", 3, () => game.battleLog.battles, b => b.GetUniqueLoadID(), (now, _, _, _) => { Fill(game.battleLog.battles, now); game.battleLog.cachedActiveEntries = null; });
        AddMany("ships", 3, () => game.transportShipManager.ships, s => s.GetUniqueLoadID(), (now, _, _, _) => Fill(game.transportShipManager.ships, now), owner: () => game.transportShipManager);
        AddWhole("xenogerms", 5, () => game.customXenogermDatabase, () => game.customXenogermDatabase.ExposeData());
        AddWhole("xenotypes", 5, () => game.customXenotypeDatabase, () => game.customXenotypeDatabase.ExposeData());
        AddWhole("relationships", 30, () => game.relationshipRecords, () => game.relationshipRecords.ExposeData());
        AddWhole("story", 20, () => world.storyState, () => world.storyState.ExposeData());
        foreach (var component in game.components) AddWhole("game " + component.GetType().Name, 5, () => component, component.ExposeData);
        // The buttons for landing the ship depend on that one.
        foreach (var component in world.components.Where(c => c is not TileTemperaturesComp)) AddWhole("world " + component.GetType().Name, component is WorldComponent_GravshipController ? 1 : 10, () => component, component.ExposeData);
        // Pawns before the caravans that point to them.
        AddMany("pawns", 45, () => world.worldPawns.pawnsAlive, p => p.thingIDNumber.ToString(), (now, _, _, _) => SetPawns(world.worldPawns.pawnsAlive, now), owner: () => world.worldPawns);
        AddMany("mothballed", 120, () => world.worldPawns.pawnsMothballed, p => p.thingIDNumber.ToString(), (now, _, _, _) => SetPawns(world.worldPawns.pawnsMothballed, now));
        AddMany("dead", 120, () => world.worldPawns.pawnsDead, p => p.thingIDNumber.ToString(), (now, _, _, _) => SetPawns(world.worldPawns.pawnsDead, now));
        AddMany("places", 4, () => world.worldObjects.worldObjects.Where(o => o.def.saved), o => o.ID.ToString(), SetWorldObjects, RememberTile, () => world.worldObjects);
        // These point to places, to what lies there, and to pawns, and everything new goes out in this order.
        AddMany("quests", 2, () => game.questManager.allQuests, q => q.id.ToString(), SetQuests, owner: () => game.questManager);
        // Letters and messages live in the archive; the letter stack only points to them.
        AddMany<IArchivable>("archive", 2, () => game.history.archive.archivables, a => a.GetUniqueLoadID(), (now, _, _, loaded) =>
        { Fill(game.history.archive.archivables, now); foreach (var message in loaded.OfType<Message>()) message.startingTime = -99999f; }, owner: () => game.history.archive);
        AddMany("letters", 1, () => game.letterStack.letters, l => l.GetUniqueLoadID(), SetLetters, owner: () => game.letterStack);
        AddWhole("pins", 3, () => game.history, () => Scribe_Collections.Look(ref game.history.archive.pinnedArchivables, "pins", LookMode.Reference), () => game.history.archive.pinnedArchivables.RemoveWhere(p => p == null));
        AddMany("conditions", 2, () => world.gameConditionManager.activeConditions, c => c.uniqueID.ToString(), (now, _, _, _) => SetConditions(world.gameConditionManager, now), c => c.gameConditionManager = world.gameConditionManager);
        // The only part of a scenario that shows something while the game runs.
        foreach (var pursuers in Find.Scenario.AllParts.OfType<ScenPart_PursuingMechanoids>()) AddWhole("pursuers", 5, () => pursuers, pursuers.ExposeData, () => pursuers.alertCached = null);
        foreach (var map in game.Maps)
        {
            AddWhole("weather", 3, () => map.weatherManager, () => LookWeather(map.weatherManager), map: map);
            AddMany("areas", 1, () => map.areaManager.areas, a => a.ID.ToString(), (now, _, gone, loaded) =>
            {
                Fill(map.areaManager.areas, now); foreach (var area in loaded.Concat(gone)) { area.InvalidateColorTexture(); area.Drawer.SetDirty(); }
                if (gone.Contains(Designator_AreaAllowed.selectedArea!)) Designator_AreaAllowed.selectedArea = null;
            }, a => a.areaManager = map.areaManager, () => map.areaManager, map);
            AddMany("plans", 1, () => map.planManager.allPlans, p => p.ID.ToString(), (now, _, gone, loaded) =>
            {
                foreach (var plan in gone) { foreach (var cell in plan.cells) map.mapDrawer.MapMeshDirty(cell, MapMeshFlagDefOf.Plan); Find.Selector.Deselect(plan); }
                Fill(map.planManager.allPlans, now); map.planManager.RebuildPlanGrid();
                foreach (var plan in loaded) { plan.materialInt = null; foreach (var cell in plan.cells) map.mapDrawer.MapMeshDirty(cell, MapMeshFlagDefOf.Plan); }
            }, p => { foreach (var cell in map.planManager.allPlans.Find(x => x.ID == p.ID)?.cells ?? new()) dirtyLater.Add((map, cell)); p.planManager = map.planManager; }, () => map.planManager, map);
            AddMany("storage groups", 1, () => map.storageGroups.groups, g => g.loadID.ToString(), (now, _, _, _) => Fill(map.storageGroups.groups, now), g => g.map = map, () => map.storageGroups, map);
            AddWhole("slaughter", 3, () => map.autoSlaughterManager, () => map.autoSlaughterManager.ExposeData(), () => LimitsLoaded(map.autoSlaughterManager), () => KeepLimits(map.autoSlaughterManager), map);
            AddMany("map conditions", 2, () => map.gameConditionManager.activeConditions, c => c.uniqueID.ToString(), (now, _, _, _) => SetConditions(map.gameConditionManager, now), c => c.gameConditionManager = map.gameConditionManager, map: map);
            AddMany("traders", 2, () => map.passingShipManager.passingShips, s => s.loadID.ToString(), (now, _, _, _) => Fill(map.passingShipManager.passingShips, now), s => s.passingShipManager = map.passingShipManager, () => map.passingShipManager, map);
            AddMany("groups", 2, () => map.lordManager.lords, l => l.loadID.ToString(), (now, _, _, _) => SetLords(map, now), l => l.lordManager = map.lordManager, () => map.lordManager, map);
            AddWhole("reservations", 2, () => map.reservationManager, () => LookReservations(map), map: map);
            AddWhole("strikes", 20, () => map.mineStrikeManager, () => map.mineStrikeManager.ExposeData(), map: map);
            AddWhole("trees", 30, () => map.treeDestructionTracker, () => map.treeDestructionTracker.ExposeData(), map: map);
            foreach (var component in map.components) AddWhole("map " + component.GetType().Name, 5, () => component, component.ExposeData, map: map);
        }
    }

    static readonly List<(Map, IntVec3)> dirtyLater = new();

    // The window with the limits holds on to them, and to what is being typed.
    static readonly System.Reflection.FieldInfo[] limits = typeof(AutoSlaughterConfig).GetFields().Where(f => f.FieldType == typeof(int) && !f.IsLiteral).ToArray();
    static readonly List<(AutoSlaughterConfig, int[])> limitsBefore = new();
    static void KeepLimits(AutoSlaughterManager manager)
    { Fragment.Limits = manager.configs.ToList(); limitsBefore.Clear(); foreach (var one in manager.configs) limitsBefore.Add((one, limits.Select(f => (int)f.GetValue(one)!).ToArray())); }
    static void LimitsLoaded(AutoSlaughterManager manager)
    {
        Fragment.Limits = null;
        foreach (var (one, before) in limitsBefore)
            for (int i = 0; i < limits.Length; i++)
                if ((int)limits[i].GetValue(one)! != before[i]) typeof(AutoSlaughterConfig).GetField("uiM" + limits[i].Name[1..] + "Buffer")?.SetValue(one, null);
        limitsBefore.Clear(); manager.Notify_ConfigChanged();
    }

    /// <summary>Only the settings that are rules of the colony. Which overlays are shown is each player's own choice.</summary>
    static void SharedSettings()
    {
        var s = Current.Game.playSettings;
        Scribe_Values.Look(ref s.autoHomeArea, "autoHomeArea"); Scribe_Values.Look(ref s.autoRebuild, "autoRebuild"); Scribe_Values.Look(ref s.useWorkPriorities, "useWorkPriorities");
        foreach (var field in cares) { var care = (MedicalCareCategory)field.GetValue(s)!; Scribe_Values.Look(ref care, field.Name, forceSave: true); if (Scribe.mode == LoadSaveMode.LoadingVars) field.SetValue(s, care); }
    }
    static readonly System.Reflection.FieldInfo[] cares = Codec.Fields(typeof(PlaySettings)).Where(f => f.FieldType == typeof(MedicalCareCategory)).ToArray();
    internal static bool IsShared(System.Reflection.FieldInfo field) => field.DeclaringType != typeof(PlaySettings) || field.FieldType == typeof(MedicalCareCategory) || field.Name is "autoHomeArea" or "autoRebuild" or "useWorkPriorities";

    static void LookHistory(History h)
    {
        Scribe_Collections.Look(ref h.autoRecorderGroups, "groups", LookMode.Deep);
        ShortMemory.On = true; try { Scribe_Deep.Look(ref h.historyEventsManager, "events"); } finally { ShortMemory.On = false; }
        Scribe_Values.Look(ref h.lastPsylinkAvailable, "psylink"); Scribe_Values.Look(ref h.lastTickPlayerRaidedSomeone, "raided");
        Scribe_Values.Look(ref h.mechanitorEverDied, "m1"); Scribe_Values.Look(ref h.mechlinkEverAvailable, "m2"); Scribe_Values.Look(ref h.mechanoidDatacoreReadOrLost, "m3");
        Scribe_Values.Look(ref h.mechanoidDatacoreOpportunityAvailable, "m4"); Scribe_Values.Look(ref h.everThirdTrimesterPregnancy, "m5"); Scribe_Values.Look(ref h.everCapturedUnrecruitablePawn, "m6");
        Scribe_Values.Look(ref h.duplicateSicknessDiscovered, "m7");
    }

    static void LookWeather(WeatherManager m)
    {
        Scribe_Defs.Look(ref m.curWeather, "now"); Scribe_Defs.Look(ref m.lastWeather, "before"); Scribe_Values.Look(ref m.curWeatherAge, "curWeatherAge");
        Scribe_Values.Look(ref m.prevSkyTargetLerp, "prevSkyTargetLerp"); Scribe_Values.Look(ref m.currSkyTargetLerp, "currSkyTargetLerp");
    }

    static void LookReservations(Map map)
    {
        var manager = map.reservationManager; List<ReservationView>? views = null;
        if (Scribe.mode == LoadSaveMode.Saving)
            views = manager.reservations.Where(r => r.Claimant is { Spawned: true } && r.Target.IsValid && (!r.Target.HasThing || !r.Target.Thing.Destroyed))
                .Select(r => new ReservationView { Claimant = r.Claimant, Target = r.Target, MaxPawns = r.MaxPawns, StackCount = r.StackCount, Layer = r.Layer }).ToList();
        else views = loadingViews;
        Scribe_Collections.Look(ref views, "r", LookMode.Deep);
        loadingViews = Scribe.mode == LoadSaveMode.Saving ? null : views;
        if (Scribe.mode != LoadSaveMode.PostLoadInit) return;
        manager.reservations.Clear(); loadingViews = null;
        foreach (var v in views ?? new()) if (v.Claimant != null && v.Target.IsValid) manager.reservations.Add(new ReservationManager.Reservation(v.Claimant, shownJob ??= new Job(JobDefOf.Wait) { loadID = -1 }, v.MaxPawns, v.StackCount, v.Target, v.Layer));
    }
    static List<ReservationView>? loadingViews;
    static Job? shownJob; // made when needed: there are no defs yet when the game starts

    static void SetQuests(List<Quest> now, List<Quest> added, List<Quest> gone, List<Quest> loaded)
    {
        var manager = Current.Game.questManager; Fill(manager.allQuests, now);
        manager.cachedExtraFactionQuestParts.Clear(); manager.cachedSituationalThoughtQuestParts.Clear();
        manager.activeQuests.Clear(); manager.historicalQuests.Clear();
        // The game's own way of adding one sorts the whole list again each time, and an old colony has hundreds.
        Fill(manager.questsInDisplayOrder, now.OrderBy(q => q.TicksSinceAppeared).ToList());
        foreach (var quest in now)
        {
            foreach (var part in quest.PartsListForReading)
                if (part is QuestPart_SituationalThought thought) manager.cachedSituationalThoughtQuestParts.Add(thought); else if (part is QuestPart_ExtraFaction faction) manager.cachedExtraFactionQuestParts.Add(faction);
            (quest.Historical ? manager.historicalQuests : manager.activeQuests).Add(quest);
        }
    }

    static void SetLetters(List<Letter> now, List<Letter> added, List<Letter> gone, List<Letter> loaded)
    {
        Fill(Current.Game.letterStack.letters, now);
        foreach (var letter in added)
        {
            // The letter drops in from the top, on this computer's clock.
            letter.arrivalTime = UnityEngine.Time.time;
            if (letter.def.arriveSound is { } sound) sound.PlayOneShotOnCamera();
        }
        foreach (var letter in loaded) if (!added.Contains(letter) && letter.arrivalTime == 0) letter.arrivalTime = UnityEngine.Time.time - 10;
    }

    static void SetConditions(GameConditionManager manager, List<GameCondition> now) { Fill(manager.activeConditions, now); manager.RecalcAlwaysDark(); }

    static void SetPawns(HashSet<Pawn> set, List<Pawn> now) { set.Clear(); set.AddRange(now); }

    static readonly Dictionary<WorldObject, PlanetTile> tiles = new();
    /// <summary>Loading writes the new tile over the old one, but the world's own lists still go by the old one.</summary>
    static void RememberTile(WorldObject _) { }

    static void SetWorldObjects(List<WorldObject> now, List<WorldObject> added, List<WorldObject> gone, List<WorldObject> loaded)
    {
        var holder = Find.WorldObjects; var renderer = Find.World.renderer;
        foreach (var o in gone)
        {
            if (o.def.useDynamicDrawer) Find.WorldDynamicDrawManager.DeRegisterDrawable(o);
            Find.WorldSelector.Deselect(o);
        }
        foreach (var o in added) if (o.def.useDynamicDrawer) Find.WorldDynamicDrawManager.RegisterDrawable(o);
        var unsaved = holder.worldObjects.Where(o => !o.def.saved).ToList();
        Fill(holder.worldObjects, now); holder.worldObjects.AddRange(unsaved);
        holder.Recache();
        foreach (var o in loaded.Concat(gone))
        {
            if (!o.def.useDynamicDrawer) renderer.Notify_StaticWorldObjectPosChanged();
            if (o.Tile.Valid) o.Tile.Layer.FastTileFinder.DirtyTile(o.Tile);
        }
        foreach (var o in added) if (o is Caravan caravan) caravan.tweener.ResetTweenedPosToRoot();
        if (added.Count + gone.Count > 0 || loaded.Exists(o => o is Caravan)) Find.ColonistBar.MarkColonistsDirty();
    }

    static void SetLords(Map map, List<Lord> now)
    {
        Fill(map.lordManager.lords, now); var members = new HashSet<Pawn>();
        foreach (var lord in now) foreach (var pawn in lord.ownedPawns) { pawn.lord = lord; members.Add(pawn); }
        foreach (var pawn in map.mapPawns.AllPawns) if (pawn.lord != null && !members.Contains(pawn)) pawn.lord = null;
    }

    // ---- host

    /// <summary>Called with the world exactly as the guest receives it.</summary>
    internal static void Begin()
    {
        End(); Build();
        foreach (var part in parts)
        {
            Refresh(part); part.OrderChanged = false;
            foreach (var unit in part.Units.Values) { Measure(unit, out _); unit.Hurry = unit.Force = false; Later(unit); }
        }
        ByName.Clear(); Sent = Bytes = Checked = 0;
    }

    internal static void End() { parts.Clear(); units.Clear(); at = 0; Missing.Clear(); }

    /// <summary>Somebody has just opened the world. Components of other mods may have started anew there, with dice of their own, and nothing would tell the host.</summary>
    internal static void Again()
    {
        foreach (var unit in units) if (unit.Part is Whole { Owner: { } owner } && owner()?.GetType().Module is { } home && home != typeof(Thing).Module) unit.Force = unit.Hurry = true;
    }

    static void Refresh(Part part)
    {
        int n = 0; bool same = true;
        part.List((id, item) =>
        {
            if (n >= part.Order.Count || part.Order[n] != id) same = false;
            n++;
            if (part.Units.TryGetValue(id, out var unit)) { unit.Item = item; return; }
            unit = new Unit { Part = part, Item = item, Id = id, Hurry = true, Force = true }; part.Units.Add(id, unit); units.Add(unit);
        });
        if (same && n == part.Order.Count) return;
        part.OrderChanged = true; part.Order = new List<string>(n);
        part.List((id, _) => part.Order.Add(id));
        var alive = part.Order.ToHashSet();
        foreach (var id in part.Units.Keys.Where(id => !alive.Contains(id)).ToList()) { part.Units[id].Item = null!; part.Units.Remove(id); }
        units.RemoveAll(u => u.Item == null);
    }

    static byte[] Measure(Unit unit, out bool changed)
    {
        long start = Stopwatch.GetTimestamp();
        var xml = Fragment.Save(new[] { unit.Part.Saved(unit.Item) }); int hash = StableHash(xml);
        changed = hash != unit.Hash; unit.Hash = hash; if (unit.Item is Pawn pawn) AutoTest.Why(pawn, xml, unit.Part.Name);
        unit.CostMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds; Checked++;
        return xml;
    }

    static double Every(Unit unit) => unit.Item switch
    {
        Pawn pawn when pawn.IsCaravanMember() || pawn.IsColonist => 4,
        // Loading an ideoligion or a caravan again is work for the guest as well.
        _ => unit.Part.Every,
    };

    static void Later(Unit unit)
    {
        double seconds = Math.Max(Every(unit), unit.CostMs / 1000 / Share);
        unit.NextAt = Stopwatch.GetTimestamp() + (long)(seconds * Stopwatch.Frequency);
    }

    /// <summary>The map is gone, and the guest will hear of it as soon as the game can be saved.</summary>
    static bool Left(Part part) => part.Map != null && !Current.Game.Maps.Contains(part.Map);

    internal static void Send(Net net, bool everything = false)
    {
        if (parts.Count == 0) return;
        foreach (var part in parts) if (!Left(part)) Refresh(part);
        // Every faction remembers what it thinks of every other, so a new one changes them all, and nobody there can do without.
        foreach (var part in parts) if (part.OrderChanged && part.Name == "factions") foreach (var unit in part.Units.Values) unit.Hurry = true;
        long start = Stopwatch.GetTimestamp(); var due = new Dictionary<Part, List<byte[]>>();
        void Look(Unit unit)
        {
            unit.Hurry = false;
            if (Left(unit.Part)) { Later(unit); return; }
            byte[] xml;
            try { xml = Measure(unit, out bool changed); Later(unit); if (!changed && !unit.Force) return; }
            catch (Exception e) when (e is not InvalidOperationException) { Later(unit); RimCoopMod.Complain($"cannot save {unit.Part.Name} {unit.Id}: {e}"); return; }
            unit.Force = false;
            if (!due.TryGetValue(unit.Part, out var list)) due[unit.Part] = list = new();
            list.Add(xml); Learn(unit);
        }
        if (everything) foreach (var unit in units.ToList()) Look(unit);
        else
        {
            foreach (var unit in units.Where(u => u.Hurry && u.HoldUntil <= start).ToList()) Look(unit);
            for (int left = units.Count; left > 0 && units.Count > 0; left--)
            {
                if (at >= units.Count) at = 0;
                var unit = units[at++];
                if (unit.NextAt > start || unit.HoldUntil > start) continue;
                if (Stopwatch.GetElapsedTime(start).TotalMilliseconds + unit.CostMs > BudgetMs && due.Count + Checked % 2 > 0 && unit.CostMs < BudgetMs) break;
                Look(unit);
                if (Stopwatch.GetElapsedTime(start).TotalMilliseconds > BudgetMs) break;
            }
        }
        foreach (var part in parts)
        {
            due.TryGetValue(part, out var items);
            if (items != null || part.OrderChanged) Post(net, part, items);
        }
    }

    /// <summary>What goes out next names something in this component of the game.</summary>
    /// <param name="again">And the component names what goes out next.</param>
    internal static void SendNow(Net net, Type component, bool again)
    {
        if (units.Find(u => u.Part is Whole { Owner: { } owner } && component.IsInstanceOfType(owner())) is not { } unit) return;
        byte[] xml; bool changed;
        try { xml = Measure(unit, out changed); } catch (Exception e) when (e is not InvalidOperationException) { RimCoopMod.Complain($"cannot save {unit.Part.Name} {unit.Id}: {e}"); return; }
        if (changed || unit.Force) { Learn(unit); Post(net, unit.Part, new List<byte[]> { xml }); }
        // By then the new thing has come, and also whatever else the component names.
        unit.Force = again; if (again) { unit.Hurry = true; unit.HoldUntil = Stopwatch.GetTimestamp() + (long)(0.3 * Stopwatch.Frequency); }
    }

    static void Post(Net net, Part part, List<byte[]>? items)
    {
        {
            var order = part.OrderChanged ? part.Order : null; part.OrderChanged = false;
            var body = new MemoryStream();
            using (var w = new BinaryWriter(body, Encoding.UTF8, leaveOpen: true))
            {
                w.Write((ushort)part.Index); w.Write(part.Map?.uniqueID ?? -1);
                w.Write(order != null); if (order != null) { w.Write(order.Count); foreach (var id in order) w.Write(id); }
                w.Write(items != null); if (items != null) { var xml = Join(items); w.Write(xml.Length); w.Write(xml); }
            }
            Sent += items?.Count ?? 0; Bytes += body.Length;
            var (count, bytes) = ByName.GetValueOrDefault(part.Name); ByName[part.Name] = (count + Math.Max(1, items?.Count ?? 0), bytes + body.Length);
            net.Send(Msg.Parts, w => w.WriteBlock(body.ToArray()));
        }
    }

    /// <summary>Several fragments of one item each become one with all of them.</summary>
    static byte[] Join(List<byte[]> fragments)
    {
        if (fragments.Count == 1) return fragments[0];
        var all = new MemoryStream(); all.Write("<f>"u8);
        foreach (var one in fragments) { int from = Array.IndexOf(one, (byte)'>') + 1, to = Array.LastIndexOf(one, (byte)'<'); all.Write(one, from, to - from); }
        all.Write("</f>"u8);
        return all.ToArray();
    }

    /// <summary>From now on the guest can name these objects.</summary>
    static void Learn(Unit unit) { Fragment.Learning = true; try { Fragment.Save(new[] { unit.Part.Saved(unit.Item) }); } finally { Fragment.Learning = false; } }

    /// <summary>Numbers that only count time. The guest counts along, so they are no reason to send anything.</summary>
    static readonly HashSet<string> clocks = new() { "ticksInToil", "tickDelta", "curWeatherAge", "prevSkyTargetLerp", "currSkyTargetLerp", "ticksUntilDeparture", "nextTileCostLeft", "traveledPct", "naturalGoodwillTimer", "lastSeenTick", "ticksToNextGauranlenSpawn", "startingTime" };
    static readonly int longestClock = clocks.Max(c => c.Length);

    internal static int StableHash(ReadOnlySpan<byte> xml)
    {
        var hash = new HashCode(); int from = 0; Span<char> name = stackalloc char[longestClock]; var lookup = clocks.GetAlternateLookup<ReadOnlySpan<char>>();
        for (int i = xml.IndexOf((byte)'<'); i >= 0 && i < xml.Length;)
        {
            int n = 0, j = i + 1;
            while (j < xml.Length && xml[j] is not ((byte)'>' or (byte)' ' or (byte)'/') && n < longestClock) name[n++] = (char)xml[j++];
            if (j < xml.Length && xml[j] == (byte)'>' && lookup.Contains(name[..n]))
            {
                hash.AddBytes(xml[from..i]);
                int end = xml[j..].IndexOf((byte)'<'); if (end < 0) break;
                from = j + end;
            }
            int next = xml[(i + 1)..].IndexOf((byte)'<'); if (next < 0) break;
            i += 1 + next;
        }
        hash.AddBytes(xml[from..]);
        return hash.ToHashCode();
    }

    /// <summary>The guest has just changed something, so show the result at once instead of when its turn comes.</summary>
    /// <param name="settling">The guest shows the new value already; wait until the player's hand rests, then send what is true.</param>
    /// <param name="refused">Nothing has changed, but the guest may have taken something out of a list already.</param>
    internal static void Hurry(IEnumerable<object> named, bool settling, bool refused = false)
    {
        long wait = settling ? Stopwatch.GetTimestamp() + (long)(0.4 * Stopwatch.Frequency) : 0;
        var set = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var one in named)
        {
            set.Add(one);
            object? above = one switch { Precept precept => precept.ideo, QuestPart part => part.quest, FactionRelation relation => relation.other, WorldObjectComp comp => comp.parent, _ => null };
            if (above != null) set.Add(above);
        }
        if (refused) foreach (var part in parts) if (part.Owner?.Invoke() is { } list && set.Contains(list)) part.OrderChanged = true;
        foreach (var unit in units)
        {
            bool named1 = set.Contains(unit.Item) || unit.Item == unit.Part && unit.Part.Owner?.Invoke() is { } owner && set.Contains(owner);
            if (named1) { unit.Hurry = true; unit.Force |= settling; unit.HoldUntil = wait; }
            // An order often reaches further than what it names.
            else if (unit.CostMs < 0.15 && unit.Item is not Pawn) unit.NextAt = 0;
        }
    }

    /// <summary>A guest lacked something that this names.</summary>
    internal static void Again(int index, int map, string id)
    {
        if (index < 0 || index >= parts.Count || (parts[index].Map?.uniqueID ?? -1) != map || !parts[index].Units.TryGetValue(id, out var unit)) return;
        unit.Force = unit.Hurry = true;
    }

    // ---- replica

    internal static void BeginReplica() { End(); Build(); }
    internal static int Applied; internal static string LastApplied = "";

    internal static void Apply(BinaryReader message)
    {
        using var r = new BinaryReader(new MemoryStream(message.ReadBlock(), writable: false));
        int index = r.ReadUInt16(), map = r.ReadInt32(); List<string>? order = null; byte[]? xml = null;
        if (r.ReadBoolean()) { order = new(); for (int n = r.ReadInt32(); n > 0; n--) order.Add(r.ReadString()); }
        if (r.ReadBoolean()) xml = r.ReadBytes(r.ReadInt32());
        if (index >= parts.Count || (parts[index].Map?.uniqueID ?? -1) != map) throw new InvalidDataException($"part {index} of map {map}");
        LastApplied = parts[index].Name;
        try { var marks = Marks.Before(parts[index].Owner?.Invoke()); parts[index].Apply(order, xml); Marks.After(marks); Applied++; Derived.PartApplied(parts[index].Name, parts[index].Map); }
        catch (Exception e) { ThingSync.Failures++; RimCoopMod.Complain($"could not update {parts[index].Name}: {e}"); }
        foreach (var (where, cell) in dirtyLater) where.mapDrawer.MapMeshDirty(cell, MapMeshFlagDefOf.Plan);
        dirtyLater.Clear();
    }

    /// <summary>For the test: every part as it is saved, one file per side.</summary>
    internal static void Write(string path)
    {
        using var file = new StreamWriter(path);
        foreach (var part in parts)
            part.List((id, item) =>
            {
                string text;
                try { text = Encoding.UTF8.GetString(Fragment.Save(new[] { part.Saved(item) })); } catch (Exception e) { text = "cannot be saved: " + e.Message; }
                file.WriteLine($"{part.Name}\t{part.Map?.uniqueID ?? -1}\t{id}\t{text.Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ')}");
            });
    }
}
