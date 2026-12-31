using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop;

/// <summary>The steps of Lists/upkeep.tsv that need more than one call. "dynamic" stands for classes of mods that need not be there.</summary>
internal static partial class Upkeep
{
    static object? Get(object of, string field) => (AccessTools.Field(of.GetType(), field) ?? throw new MissingFieldException(of.GetType().Name, field)).GetValue(of);
    static void Set(object of, string field, object? value) => (AccessTools.Field(of.GetType(), field) ?? throw new MissingFieldException(of.GetType().Name, field)).SetValue(of, value);
    static object? Do(object of, string method, params object?[] args) => (AccessTools.Method(of.GetType(), method) ?? throw new MissingMethodException(of.GetType().Name, method)).Invoke(of, args);

    // ---- Rimatomics and Rimefeller

    /// <summary>The same field somewhere else. Which cells belong to it is only worked out once.</summary>
    static void ForgetOilFields(object one)
    {
        foreach (var name in new[] { "OilGrid", "DeepOilGrid" })
            if (Get(one, name) is { } grid) foreach (object field in (IEnumerable)Get(grid, "Fields")!) { Set(field, "_GridArea", new HashSet<IntVec3>()); ((CellBoolDrawer?)Get(field, "Drawer"))?.SetDirty(); }
    }

    /// <summary>The console has another reactor, or none.</summary>
    static void ShowReactor(object one) { if (Get(one, "CoreLink") != null) Do(one, "UpdateGraphicsCache"); FeedNets(one); }
    /// <summary>Which nets the reactor feeds. Without one the console would ask for the nets of nothing.</summary>
    static void FeedNets(object one) { if (Get(one, "CoreLink") is Thing { Spawned: true }) Do(one, "FindFedNets"); else ((IList)Get(one, "FedNets")!).Clear(); }

    /// <summary>The building chooses its pictures itself when its camouflage is set.</summary>
    static void RenewCamouflage(object one) { if (((Thing)one).Spawned) Do(one, "SetMode", Get(one, "camoMode")); }

    /// <summary>What each net has altogether. Its own step does that, but it also melts snow and pumps, which is up to the host.</summary>
    static void CountNets(object one)
    {
        foreach (object net in (IEnumerable)Get(one, "PipeNets")!)
        {
            if (net.GetType().Name == "SteamNet")
            {
                double heat = 0, need = 0;
                foreach (dynamic core in (IEnumerable)Get(net, "Cores")!) heat += (double)core.ThermalEnergy;
                foreach (dynamic turbine in (IEnumerable)Get(net, "Turbines")!) need += (double)turbine.GenerationCapacity;
                Set(net, "SteamLoopRatio", need > 0 ? (float)(heat / need) : 0f);
                continue;
            }
            // A tower finds out in its own tick that it stands under a roof.
            if (net.GetType().Name == "CoolingNet") foreach (object cooler in (IEnumerable)Get(net, "Coolers")!) if (cooler is Building { Spawned: true } tower && tower.GetType().Name == "CoolingTower") Set(tower, "Stalled", tower.OccupiedRect().Cells.Any(c => c.Roofed(tower.Map)));
            var tanks = new[] { "OilStorage", "FuelStorage" }.Select(f => AccessTools.Field(net.GetType(), f)?.GetValue(net) as IEnumerable).Where(l => l != null).SelectMany(l => l!.Cast<object>()).ToList();
            var held = tanks.Select(t => Traverse.Create(t).Field("Storage").GetValue()).ToList();
            Do(net, "Tick");
            for (int i = 0; i < tanks.Count; i++) if (held[i] != null) Traverse.Create(tanks[i]).Field("Storage").SetValue(held[i]);
        }
    }

    /// <summary>The fields are made anew with every change of the ground.</summary>
    static void FindOilField(object one)
    {
        var well = (Thing)one; if (well.Map.components.Find(c => c.GetType().FullName == "Rimefeller.MapComponent_Rimefeller") is not { } fields) return;
        var grid = Get(fields, (bool)Get(one, "Deep")! ? "DeepOilGrid" : "OilGrid"); if (grid != null) Set(one, "oilField", Do(grid, "GetFieldAt", well.Position));
    }

    /// <summary>The slick on the ground as it was drawn last.</summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, float[]> drawnOil = new();
    static void ForgetPictures() { drawnOil.Clear(); steps.Clear(); }
    static void RedrawOil(object one)
    {
        var map = ((MapComponent)one).map; if (Get(one, "OilSpillGrid") is not { } layer || Get(layer, "Grid") is not float[] now) return;
        if (drawnOil.TryGetValue(one, out var before) && before.Length == now.Length)
            for (int i = 0; i < now.Length; i++) if (now[i] != before[i]) map.mapDrawer.MapMeshDirty(map.cellIndices.IndexToCell(i), MapMeshFlagDefOf.Zone, regenAdjacentCells: true, regenAdjacentSections: false);
        drawnOil.AddOrUpdate(one, (float[])now.Clone());
        ((CellBoolDrawer)Get(layer, "Drawer")!).SetDirty();
    }

    // ---- Hive Creature Framework

    const string Hive = "HiveCreatureFramework.";

    /// <summary>Which buildings a group may use is remembered in the group only.</summary>
    static void FillHiveGroups(object one)
    {
        var tagged = AccessTools.TypeByName(Hive + "ITagBuilding"); List<object>? all = null; var add = AccessTools.Method(tagged, "AddForGroup"); var can = AccessTools.Method(tagged, "CanAdd");
        foreach (object group in ((IEnumerable)Get(one, "groups")!).Cast<object>().ToList())
        {
            if (group == null) continue;
            all ??= Find.Maps.SelectMany(m => m.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial).Concat(m.mapPawns.AllPawnsSpawned)).OfType<ThingWithComps>().SelectMany(t => t.AllComps).Where(tagged.IsInstanceOfType).Cast<object>().ToList();
            foreach (object comp in all) if (can.Invoke(comp, new[] { group }) is true) add.Invoke(comp, new[] { group });
        }
        foreach (var map in Find.Maps) RenewHiveUnits(map);
    }
    static void RefreshHiveUnits(object one) { if (((ThingComp)one).parent.Map is { } map) RenewHiveUnits(map); }
    static void RenewHiveUnits(Map map) { if (map.components.Find(c => c.GetType().FullName == Hive + "MapComponent_Unit") is { } units) Do(units, "RequestUnitCacheRefresh"); }

    /// <summary>On the host, after a guest's order: it carries out what was asked for only while the page is drawn, and moves creatures from one group to another only while the map is drawn, and the host may be looking at the world.</summary>
    internal static void MoveHiveUnits(Orders.Order order, object? self)
    {
        if (order.Method.DeclaringType?.Assembly.GetName().Name != "HiveCreatureFramework") return;
        if (order.Method.DeclaringType.Name.EndsWith("ProgressHolder", StringComparison.Ordinal) && self != null && order.Method.Name.StartsWith("Request", StringComparison.Ordinal)) Do(self, "ApplyPendingChanges");
        FinishHiveMoves(order);
    }

    /// <summary>Also before the order: what the host itself has asked for in this very moment comes first.</summary>
    internal static void FinishHiveMoves(Orders.Order order)
    {
        if (order.Method.DeclaringType?.Assembly.GetName().Name != "HiveCreatureFramework" || Current.Game.components.Find(c => c.GetType().FullName == Hive + "GameComponent_UnitGroup") is not { } groups) return;
        dynamic moves = Get(groups, "tranDatas")!; if (moves.Count == 0) return;
        foreach (dynamic move in Enumerable.ToArray(moves)) { if (move.from != null) move.from.RemoveUnit(move.unit); move.to.AcceptUnit(move.unit); }
        moves.Clear();
    }

    static void Upgrade(object upgrader) { if (LastAsked is (Def wanted, true)) Orders.Give("HiveUpgrade", upgrader, wanted); }
    static void AddHiveGroup(object page) => Orders.Give("HiveAddGroup", page);
    static void Fuse(object fuser)
    {
        dynamic one = fuser; if (Get(fuser, "cachedFusion") is not Def fusion) return;
        var chosen = (Dictionary<int, Thing?>)one.materials; var used = chosen.Where(p => p.Value != null).ToList();
        Orders.Give("HiveFuse", fuser, used.Select(p => p.Key).ToList(), used.Select(p => p.Value!).ToList(), fusion);
        foreach (int place in chosen.Keys.ToList()) chosen[place] = null;
        Set(fuser, "cachedFusion", null);
    }
    static void Modify(object modifier)
    {
        dynamic one = modifier; if (one.unit is not Pawn unit || LastAsked is not (Def change, true)) return;
        object about = AccessTools.Method(AccessTools.TypeByName(Hive + "HCFGameUtility"), "GetUnitComp").Invoke(null, new object[] { unit })!; dynamic state = about, wish = change;
        if (state.WillToDoModifications.Contains(wish) || state.HasModification(wish)) return;
        Orders.Give("HiveModify", modifier, unit, change); one.unit = null;
    }
    static void Promote(object promoter) { dynamic one = promoter; if (one.target is Pawn target && LastAsked is (Def option, _)) Orders.Give("HivePromote", promoter, target, option); }

    // ---- others

    static void RedrawSuit(object one) { if (Get(one, "dummy") is Pawn dummy) dummy.Drawer.renderer.SetAllGraphicsDirty(); }

    static void ReadyAriandel(object one) { foreach (string part in new[] { "statusAilmentRuntime", "skillHotbars" }) if (Get(one, part) is { } runtime) Do(runtime, "FinalizeInit"); }

    static void RenewPiles(object one)
    {
        if (((ThingComp)one).parent.Map is not { } map) return;
        if (AccessTools.Method(AccessTools.TypeByName("Fortified.MapComponent_PileNetwork"), "For").Invoke(null, new object[] { map }) is { } network) Do(network, "MarkDirty");
    }

    /// <summary>The aircraft is a thing of its own, and which one belongs to the apron is not saved. It follows the apron when that ticks.</summary>
    static void PlaceAircraft(object one)
    {
        var apron = (Building)one; dynamic known = one; var plane = Get(one, "aircraft") as Thing;
        var at = (Vector2)known.PlanePosition;
        if (plane is not { Spawned: true } || plane.Map != apron.Map)
        {
            plane = apron.Map.listerThings.ThingsOfDef((ThingDef)known.Props.aircraftDef).Where(p => Get(p, "owner") is not Thing { Spawned: true } owner || owner == apron).OrderBy(p => (p.Position.ToVector3Shifted() - new Vector3(at.x, 0, at.y)).sqrMagnitude).FirstOrDefault();
            Set(one, "aircraft", plane); if (plane == null) return;
            Do(plane, "AttachTo", apron);
        }
        // The plane itself is sent whenever it reaches another cell, and what the apron knows about the flight a little later.
        var cell = plane.Position.ToVector3Shifted(); var to = new Vector3(at.x, AltitudeLayer.MoteOverhead.AltitudeFor() + 0.035f, at.y);
        if (Math.Abs(cell.x - at.x) > 1.5f || Math.Abs(cell.z - at.y) > 1.5f) { to.x = cell.x; to.z = cell.z; }
        var from = (Vector3)Get(plane, "exactPosition")!; from.y = to.y;
        Do(plane, "SetVisual", (to - from).sqrMagnitude > 100f ? to : Vector3.Lerp(from, to, 1f - Mathf.Exp(-12f * Time.deltaTime)));
    }

    sealed class Step { internal int Tick; }
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, Step> steps = new();
    /// <summary>How much game time has gone by since this was asked last.</summary>
    static int Passed(object one) { int now = Find.TickManager.TicksGame; var step = steps.GetValue(one, _ => new Step { Tick = now }); int passed = now - step.Tick; step.Tick = now; return Mathf.Clamp(passed, 0, 30); }

    /// <summary>An aircraft goes on by itself until the host says again where it is. Its place on the map is only changed by the host.</summary>
    static void FlyOn(object one)
    {
        int passed = Passed(one); string state = Get(one, "FlightState")!.ToString()!; if (passed == 0 || state == "Grounded") return;
        var craft = (Building)one; dynamic known = one; int step = (int)Get(one, "lerpTick")!;
        if (state is "TakingOff") Set(one, "lerpTick", Math.Min(step + passed, Math.Max(step, 49))); else if (state == "Landing" && craft.Position == (IntVec3)Get(one, "targetPosition")!) { Set(one, "lerpTick", Math.Min(step + passed, Math.Max(step, 79))); return; }
        if (craft.Position == (IntVec3)Get(one, "targetPosition")!) return;
        var at = (Vector2)Get(one, "realPosition")!; var cell = craft.Position.ToVector3Shifted(); if ((at - new Vector2(cell.x, cell.z)).sqrMagnitude > 9f) return;
        Set(one, "realPosition", at.Moved((float)known.CurDirection - 90f, (float)known.FlightSpeed * passed));
    }

    static void AimCustom(object one)
    {
        dynamic gun = one; if (gun.PawnOwner is not Pawn { Spawned: true } owner) return;
        var target = (LocalTargetInfo)gun.currentTarget; if (target.IsValid) gun.curRotation = (target.Cell.ToVector3Shifted() - owner.DrawPos).AngleFlat() + (float)gun.Props.angleOffset;
    }

    /// <summary>It turns a little in every tick.</summary>
    static void TurnGun(object one)
    {
        int passed = Passed(one); if (!((LocalTargetInfo)Get(one, "currentTarget")!).IsValid) return;
        // The gun itself remembers what its building had before it was loaded again.
        var on = ((ThingComp)one).parent; if (on.GetComp<CompStunnable>()?.StunHandler.Stunned == true || on.GetComp<CompCanBeDormant>() is { Awake: false }) return;
        Rand.PushState(); try { for (; passed > 0; passed--) Do(one, "TickRotation"); } finally { Rand.PopState(); }
    }

    static void ShowBoss(object one)
    {
        var bosses = (IDictionary)Get(one, "bossTracker")!; bool open = Get(one, "healthBar") is Window { IsOpen: true };
        bool wanted = bosses.Keys.Cast<Pawn>().Any(p => p?.MapHeld == Find.CurrentMap) && AccessTools.Field(AccessTools.TypeByName("AncotLibrary.AncotLibrarySettings"), "bossFight_HealthBarEnable")?.GetValue(null) is not false;
        if (wanted != open) Do(one, wanted ? "OpenHealthBarWindow" : "CloseHealthBarWindow");
    }

    /// <summary>Every loading adds the pawn to the list once more.</summary>
    static void TidyAutoFight(object one)
    {
        var list = (List<Pawn>)AccessTools.Field(AccessTools.TypeByName("AncotLibrary.Alert_MechAutoFight"), "Targets").GetValue(null)!; var type = one.GetType();
        var keep = list.Distinct().Where(p => p is { Destroyed: false } && p.AllComps.Find(c => type.IsInstanceOfType(c)) is { } comp && ((dynamic)comp).AutoFight).ToList();
        list.Clear(); list.AddRange(keep);
    }

    /// <summary>The nets know what they have when they tick.</summary>
    static void CountPipes(object one)
    {
        Exception? trouble = null;
        foreach (object net in (IEnumerable)Get(one, "pipeNets")!)
            try
            {
                Do(net, "ReceiversDirty"); Do(net, "ProducersDirty");
                // Other mods have nets of their own that come from this one.
                var type = net.GetType(); while (type != null && type.FullName != "PipeSystem.PipeNet") type = type.BaseType;
                AccessTools.PropertySetter(type, "Stored").Invoke(net, new[] { Do(net, "CurrentStored") });
            }
            catch (Exception e) { trouble ??= e; }
        if (trouble != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(trouble);
    }

    static void RenewBelt(object one) { if (((Thing)one).Spawned) Do(one, "InvalidateCache"); }

    /// <summary>A hopper shows whether the machine next to it takes or gives.</summary>
    static void RenewHopper(object one)
    {
        var hopper = (Building)one; var now = Do(one, "CheckForFactories"); if (ReferenceEquals(now, Get(one, "currentGraphic"))) return;
        Set(one, "currentGraphic", now); hopper.DirtyMapMesh(hopper.Map);
    }

    static void RenewRandomGraphic(object one)
    {
        var thing = ((ThingComp)one).parent; if (thing.StyleDef != null || ((string?)Get(one, "newGraphicPath")).NullOrEmpty() && ((string?)Get(one, "newGraphicSinglePath")).NullOrEmpty()) return;
        Do(one, "ChangeGraphic", true, 0, false);
    }

    /// <summary>Somebody is no elite any more, but remembered as one by size.</summary>
    static void ForgetElite(object one)
    {
        var pawn = ((Hediff)one).pawn; if (pawn == null) return;
        if ((pawn.Spawned || pawn.ParentHolder != null || Find.WorldPawns.Contains(pawn)) && pawn.health.hediffSet.hediffs.Exists(h => h.GetType() == one.GetType())) return;
        ((IDictionary)AccessTools.Field(one.GetType().Assembly.GetType("EliteRaid.Pawn_BodySize_Patch"), "customBodySizeOffsets").GetValue(null)!).Remove(pawn);
    }

    /// <summary>How large an elite is.</summary>
    static void RestoreElite(object one) { if (Do(one, "GetEliteLevelData") is { } data) Do(one, "ApplyLevelEffects", data); }

    /// <summary>What the elites can do stands in one place for all of them, and counts for all as the mod has written it there last. So the host says what is written there.</summary>
    static string StageText(object one)
    {
        if (((Hediff)one).CurStage is not { } stage) return "";
        static string N(float number) => number.ToString("R", CultureInfo.InvariantCulture);
        static string Stats(List<StatModifier>? all) => all == null ? "" : string.Join(",", all.Select(s => s.stat.defName + "=" + N(s.value)));
        return $"{N(stage.painFactor)}|{Stats(stage.statOffsets)}|{Stats(stage.statFactors)}|{(stage.capMods == null ? "" : string.Join(",", stage.capMods.Select(c => $"{c.capacity.defName}={N(c.offset)}={N(c.postFactor)}={N(c.setMax)}")))}";
    }
    static void TakeStage(object one)
    {
        if (!heard.TryGetValue(one, out string? text) || text.Length == 0 || ((Hediff)one).CurStage is not { } stage || StageText(one) == text) return;
        static float N(string number) => float.Parse(number, CultureInfo.InvariantCulture);
        static string[][] Split(string part) => part.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=')).ToArray();
        static List<StatModifier> Stats(string part) => Split(part).Where(p => DefDatabase<StatDef>.GetNamedSilentFail(p[0]) != null).Select(p => new StatModifier { stat = StatDef.Named(p[0]), value = N(p[1]) }).ToList();
        var parts = text.Split('|'); stage.painFactor = N(parts[0]); stage.statOffsets = Stats(parts[1]); stage.statFactors = Stats(parts[2]);
        stage.capMods = Split(parts[3]).Where(p => DefDatabase<PawnCapacityDef>.GetNamedSilentFail(p[0]) != null)
            .Select(p => new PawnCapacityModifier { capacity = DefDatabase<PawnCapacityDef>.GetNamed(p[0]), offset = N(p[1]), postFactor = N(p[2]), setMax = N(p[3]) }).ToList();
        ((Hediff)one).pawn?.health?.capacities?.Notify_CapacityLevelsDirty();
    }

    /// <summary>Animals that have learned it can be drafted, and those that have forgotten it cannot.</summary>
    static void RenewDraftable(object one) { Do(one, "PostDeSpawn", ((ThingComp)one).parent.MapHeld, DestroyMode.Vanish); Do(one, "PostSpawnSetup", true); }

    /// <summary>A tank that is to be emptied into the others does not count for its net.</summary>
    static void MoveTank(object one)
    {
        dynamic tank = one; if (tank.PipeNet is not { } net) return;
        bool leaves = (bool)Get(one, "markedForTransfer")!; var from = (IList)Get(net, leaves ? "storages" : "markedForTransfer"); var to = (IList)Get(net, leaves ? "markedForTransfer" : "storages");
        while (from.Contains(one)) from.Remove(one); if (!to.Contains(one)) to.Add(one);
        if (Get(one, "pipeNetOverlayDrawer") is { } marks) Do(marks, "ToggleStatic", ((ThingComp)one).parent, AccessTools.Field(one.GetType().Assembly.GetType("PipeSystem.MaterialCreator"), "transferMat").GetValue(null), leaves);
    }

    // ---- Fortified

    static void OrderRelocation(object one)
    {
        if (((ThingComp)one).parent.MapHeld?.components.Find(c => c.GetType().FullName == "Fortified.MapComponent_RelocationTransit") is { } transit) Do(transit, (bool)Get(one, "hasOrder")! ? "RegisterOrder" : "DeregisterOrder", one);
    }
    static void RenewDocking(object one)
    {
        if (((ThingComp)one).parent.MapHeld?.components.Find(c => c.GetType().FullName == "Fortified.MapComponent_PileNetwork") is { } network) Do(network, "NotifyDockingChanged");
    }

    // ---- Dubs Mint Minimap

    /// <summary>The minimap warns of attacks while the game runs, which it does on the host only, but whether to warn is up to each player's own settings.</summary>
    static class Alerts
    {
        static MethodInfo? warn; static int last;
        internal static void Reset() => last = 0;
        internal static void Arm(Type type, string name)
        {
            warn = AccessTools.Method(type, name) ?? throw new MissingMethodException(type.Name, name);
            harmony.Patch(AccessTools.Method(typeof(Verb), nameof(Verb.WarmupComplete)), postfix: new HarmonyMethod(typeof(Alerts), nameof(Attacked)));
        }
        static void Attacked(Verb __instance)
        {
            if (Session.Stage != Stage.HostPlaying) return;
            int now = Find.TickManager.TicksGame; if (last > 0 && now <= last + 15000) return;
            if (!__instance.CasterIsPawn || __instance.CasterPawn.IsColonistPlayerControlled || __instance.currentTarget.Thing is not { MapHeld: { } map } target || target.Faction != Faction.OfPlayer) return;
            last = now; Screens.Tell(null, "Attacked", target.PositionHeld, map.uniqueID);
        }
        /// <summary>On the guest.</summary>
        internal static void Warn(IntVec3 at, int map)
        {
            if (warn == null || AccessTools.Field(warn.DeclaringType!.Assembly.GetType("DubsMintMinimap.DubsMintMinimapMod"), "Settings")?.GetValue(null) is not { } settings || Get(settings, "MinimapOpen") is not true || Get(settings, "AttackAlerts") is not true) return;
            bool before = Orders.Applying; Orders.Applying = true;
            try { warn.Invoke(null, new object[] { at, map }); } finally { Orders.Applying = before; }
        }
    }
    internal static void Warn(IntVec3 at, int map) => Alerts.Warn(at, map);

    // ---- buttons whose work stands right behind them, in the middle of drawing

    static readonly Dictionary<MethodBase, Dictionary<int, int>> buttons = new();
    static readonly List<Action<object>> pressed = new();
    /// <summary>What the page has asked last whether it can be done, and the answer: that is the line with the button.</summary>
    static (Def Of, bool Can) LastAsked;

    static void Button(Type type, string method, int number, Action<object> ask)
    {
        var drawing = AccessTools.Method(type, method) ?? throw new MissingMethodException(type.Name, method);
        if (!buttons.TryGetValue(drawing, out var own)) buttons[drawing] = own = new();
        own[number] = pressed.Count; pressed.Add(ask); found = 0;
        harmony.Unpatch(drawing, AccessTools.Method(typeof(Upkeep), nameof(Watch)));
        harmony.Patch(drawing, transpiler: new HarmonyMethod(typeof(Upkeep), nameof(Watch)));
        if (found != own.Count) throw new InvalidOperationException($"{found} of {own.Count} buttons");
    }

    static int found;
    static IEnumerable<CodeInstruction> Watch(IEnumerable<CodeInstruction> code, MethodBase original)
    {
        int number = 0;
        foreach (var step in code)
        {
            yield return step;
            if (step.operand is not MethodInfo { ReturnType: var type } called || type != typeof(bool) || called.DeclaringType != typeof(Widgets) || !called.Name.StartsWith("Button", StringComparison.Ordinal) || !buttons[original].TryGetValue(number++, out int which)) continue;
            found++;
            yield return new CodeInstruction(OpCodes.Ldarg_0); yield return new CodeInstruction(OpCodes.Ldc_I4, which); yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Upkeep), nameof(Press)));
        }
    }

    static bool Press(bool down, object page, int which)
    {
        if (!down || !Orders.Catches) return down;
        if (Orders.Interface && Orders.Muted == 0 && Session.Stage == Stage.Playing) try { pressed[which](page); } catch (Exception e) { RimCoopMod.Complain($"button of {page.GetType().Name} failed: {(e as TargetInvocationException)?.InnerException ?? e}"); }
        return false;
    }

    static void Asked(object __instance, object __result) => LastAsked = ((Def)__instance, __result as bool? ?? true);
}
