using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI.Group;

namespace RimCoop;

/// <summary>Hive Creature Framework with its insects and titans, and the maintenance bay of Exosuit.</summary>
internal static partial class Directed
{
    const string modsHive = "HiveCreatureFramework.";
    static readonly Rect modsHiveRect = new(0f, 0f, 500f, 600f);
    static readonly Color modsHiveColour = new(0.2f, 0.4f, 0.6f);

    // ---- what both sides use

    static object ModsHiveAll => ModGameComp(modsHive + "GameComponent_UnitGroup");
    static List<object> ModsHiveList(object of, string name) => ((IEnumerable)(ModGet(of, name) ?? throw new Exception($"{of} has no {name} yet"))).Cast<object>().ToList();
    static object ModsHiveGroup(string name) => ModsHiveList(ModsHiveAll, "groups").Find(g => g != null && (string?)ModGet(g, "name") == name) ?? throw new Exception("no group is called " + name);
    static List<object> ModsHiveUnits(object group) => ModsHiveList(group, "units");
    /// <summary>The page with the groups, of a hive or of a creature that leads others.</summary>
    static object ModsHivePage(Thing home) => ModComp(home, modsHive + (home is Pawn ? "HediffComp_NodeUnit" : "CompHiveGroup"));
    static object ModsHiveHolder(Thing hive) => ModComp(hive, modsHive + "CompProgressHolder");
    static List<object> ModsHiveWork(Thing hive) => ModsHiveList(ModsHiveHolder(hive), "progresses");

    static bool modsHiveHasDefs;
    static object ModsHiveNew(string type) => Activator.CreateInstance(ModType(modsHive + type))!;
    static Def ModsHiveDef(string type, string name)
    {
        var def = (Def)ModsHiveNew(type); def.defName = name; def.label = name; def.description = "only for the test"; def.ResolveDefNameHash();
        AccessTools.Method(typeof(DefDatabase<>).MakeGenericType(def.GetType()), "Add", new[] { def.GetType() }).Invoke(null, new object[] { def }); return def;
    }
    /// <summary>
    /// No mod that is here has a building that changes or promotes creatures, or a creature that leads others. So both games
    /// get the same small definitions, before the first thing that is made from them. New components go to the end of the list.
    /// </summary>
    static void ModsHiveDefs()
    {
        if (modsHiveHasDefs) return; modsHiveHasDefs = true;
        ModSet(ModsHiveDef("UnitModificationDef", "ModsHiveChange"), "progressTick", 60000);
        ModDo(ModGet(ModType(modsHive + "HCFGameUtility"), "ResolvedThings")!, "Clear");

        var road = ModsHiveDef("Promotion.UnitPromotionMapDef", "ModsHiveRoad");
        var up = ModsHiveDef("Promotion.UnitPromotionOptionDef", "ModsHiveUp"); var down = ModsHiveDef("Promotion.UnitPromotionOptionDef", "ModsHiveDown");
        foreach (var (option, origin, kind, x) in new[] { (up, down, "HCI_Megascarab", 100f), (down, up, "HCI_Spelopede", 300f) })
        {
            ModSet(option, "map", road); ModSet(option, "origin", origin); ModSet(option, "originKind", PawnKindDef.Named(kind)); ModSet(option, "position", new Vector2(x, 100f)); ModSet(option, "progressTick", 60000);
        }
        ModDo(up, "ResolveReferences"); ModDo(down, "ResolveReferences");

        var promoter = (CompProperties)ModsHiveNew("CompPropertiesHivePromoter"); ((IList)ModGet(promoter, "availablePromotionMaps")!).Add(road);
        var titan = ThingDef.Named("HCF_TitanHive"); titan.comps.Add((CompProperties)ModsHiveNew("CompPropertiesUnitModifier")); titan.comps.Add(promoter);

        // It does not fill its groups up again by itself, so that there is room for one more.
        var leads = (HediffCompProperties)ModsHiveNew("HediffCompProperties_NodeUnit");
        ModSet(leads, "groupCount", 2); ModSet(leads, "groupCheckIntervalTicks", 0); ModSet(leads, "tags", new List<string> { "Insect" });
        HediffDef.Named("HCI_PowerMuscles").comps = new List<HediffCompProperties> { leads };
    }

    // ---- host

    static Pawn ModsHiveUnit(string kind, string mark, Thing near, object? group)
    {
        var one = PawnGenerator.GeneratePawn(PawnKindDef.Named(kind), Faction.OfPlayer); one.Name = new NameSingle(mark);
        Put(Mark(one, mark), near.Position, 5); if (group != null) ModDo(group, "AcceptUnit", one); return one;
    }

    static bool ModsHiveSuits => DefDatabase<ThingDef>.GetNamedSilentFail("DMS_Module_PF3_Core") != null;

    static void ModsHivePrepare()
    {
        Setup("hive", () =>
        {
            var hive = Build("HCF_Hive", "modshive hive"); var groups = ModsHiveList(ModsHivePage(hive), "groups");
            if (groups.Count != 3) throw new Exception($"it has {groups.Count} groups");
            var works = GenDefDatabase.GetAllDefsInDatabaseForDef(ModType(modsHive + "UnitWorkDef")).ToList();
            for (int i = 0; i < 3; i++)
            {
                ModSet(groups[i], "name", "modshive " + "abc"[i]);
                // They stay near the hive and leave the work alone.
                foreach (var work in works) ModDo(ModGet(groups[i], "disabledWorks")!, "Add", work);
            }
            ModDo(ModsHiveList(ModComp(hive, modsHive + "CompHiveResource"), "resources")[0], "IncreaseResource", 400f);
            // Else it lets healthy creatures out at once.
            ModSet(ModComp(hive, modsHive + "CompHiveContainer"), "autoRelease", false);
        });
        Setup("titan hive", () => Build("HCF_TitanHive", "modshive fuser"));
        Setup("creatures", () =>
        {
            var hive = Marked<Thing>("modshive hive"); var group = ModsHiveGroup("modshive a");
            for (int i = 0; i < 3; i++) ModsHiveUnit("HCI_Megascarab", "modshive scarab " + i, Marked<Thing>("modshive fuser"), group);
            ModsHiveUnit("HCI_Spelopede", "modshive mover", hive, group); ModsHiveUnit("HCI_Spelopede", "modshive extra", hive, group);
            ModsHiveUnit("HCI_Megascarab", "modshive altered", hive, group); ModsHiveUnit("HCI_Spelopede", "modshive promoted", hive, group);
        });
        // The only mod with suits needs another one that is not made for 1.7. Without it the bay stays empty, and nothing can be shown.
        if (ModsHiveSuits) Setup("maintenance bay", () =>
        {
            var bay = Build("MF_Building_MaintenanceBay", "modshive bay");
            foreach (string module in new[] { "DMS_Module_PF3_Core", "DMS_Module_Groyne_Helmet" }) ModDo(bay, "AddOrReplaceModule", ThingMaker.MakeThing(ThingDef.Named(module)));
            if (!ModGet<bool>(bay, "HasGearCore")) throw new Exception("there is no suit in it");
        });

        HostDoes("modshive renames a group", _ =>
        {
            ModSet(ModsHiveGroup("modshive c"), "name", "modshive c renamed");
            var extra = Marked<Pawn>("modshive extra"); ModDo(ModsHiveGroup("modshive a"), "RemoveUnit", extra); extra.Destroy();
        });
        HostDoes("modshive builds a hive", _ => Build("HCF_Hive", "modshive new hive"));
        HostDoes("modshive finishes the work", on => { foreach (object work in ModsHiveWork(on!)) ModSet(work, "time", 1f); });
        HostDoes("modshive takes a group away", on =>
        {
            object page = ModsHivePage(on!), last = ModsHiveList(page, "groups").Last(g => ModsHiveUnits(g).Count == 0);
            ModDo(last, "Remove"); ModDo(ModGet(page, "groups")!, "Remove", last);
        });
        HostDoes("modshive takes a creature in", on => ModDo(ModComp(Marked<Thing>("modshive hive"), modsHive + "CompHiveContainer"), "AddUnit", on));
        HostDoes("modshive brings a leader", _ =>
        {
            ModsHiveDefs(); var leader = PawnGenerator.GeneratePawn(PawnKindDef.Named("HCI_Spelopede"), Faction.OfPlayer); leader.Name = new NameSingle("modshive leader");
            leader.health.AddHediff(HediffDef.Named("HCI_PowerMuscles")); Put(Mark(leader, "modshive leader"), Marked<Thing>("modshive hive").Position, 5);
        });
        HostDoes("modshive builds a laboratory", _ => { ModsHiveDefs(); Build("HCF_TitanHive", "modshive lab"); });
        HostDoes("modshive changes the helmet", on => ModDo(on!, "AddOrReplaceModule", ThingMaker.MakeThing(ThingDef.Named("DMS_Module_Stahlhelm_Helmet"))));
    }

    // ---- guest: buttons

    static bool modsHiveReady, modsHiveLooking; static int modsHiveWanted, modsHiveSeen;
    static void ModsHiveButton(ref bool __result) { if (modsHiveLooking && modsHiveSeen++ == modsHiveWanted) __result = true; }
    /// <summary>Draws a page and presses one of its buttons, by its place among all that are drawn: most of them have no text.</summary>
    static void ModsHivePress(int which, Action draw)
    {
        if (!modsHiveReady) { modsHiveReady = true; new Harmony("rimcoop.directed.modshive").Patch(AccessTools.Method(typeof(GUI), "ButtonImpl"), postfix: new HarmonyMethod(typeof(Directed), nameof(ModsHiveButton))); }
        modsHiveSeen = 0; modsHiveWanted = which; modsHiveLooking = true;
        try { PeopleDraw(draw, false); } finally { modsHiveLooking = false; }
        if (modsHiveSeen <= which) throw new Exception($"only {modsHiveSeen} buttons are there");
    }
    /// <summary>Every page is drawn by "Draw" with a place, and answers how large it has become.</summary>
    static Action ModsHiveDraw(object page) => () => ModDo(page, "Draw", modsHiveRect, null);

    /// <summary>Only upgrades that can be chosen have a button.</summary>
    static void ModsHiveUpgrade(string wanted)
    {
        var hive = Marked<Thing>("modshive hive"); object page = ModComp(hive, modsHive + "CompHiveUpgrader"); int at = 0; bool found = false;
        foreach (Def one in ((IEnumerable)ModGet(ModGet(page, "Props")!, "upgrades")!).Cast<Def>().ToList())
        {
            bool open = !ModsHiveHas(page).Contains(one.defName) && !ModsHiveWork(hive).Exists(w => ModsHiveIs(w, "UpgradeProgress", "def", one.defName)) && ModDo(one, "CanUnlock", page) is true;
            if (one.defName == wanted) { if (!open) throw new Exception(wanted + " cannot be chosen"); found = true; break; }
            if (open) at++;
        }
        if (!found) throw new Exception("the hive has no " + wanted);
        ModsHivePress(at, ModsHiveDraw(page));
    }
    static List<string> ModsHiveHas(object upgrader) => ModsHiveList(upgrader, "Upgrades").Select(u => ((Def?)ModGet(u, "def"))?.defName ?? "").ToList();
    static bool ModsHiveIs(object work, string kind, string field, string def) => work.GetType().Name == kind && ((Def?)ModGet(work, field))?.defName == def;

    /// <summary>All buttons of a modification are there, also of those that cannot be chosen.</summary>
    static int ModsHiveChangeAt(object page, Pawn unit)
    {
        int at = 0; object about = ModComp(unit, modsHive + "UnitComp"); var all = ((IEnumerable)ModGet(page, "modifications")!).Cast<Def>().ToList();
        foreach (var one in all)
        {
            if (ModDo(one, "CanShow", page, unit, about) is not true) continue;
            if (one.defName == "ModsHiveChange") return at; at++;
        }
        throw new Exception("not among the modifications: " + string.Join(", ", all.Select(d => d.defName)));
    }

    // ---- guest: what it sees

    static float ModsHiveLimit() => (float)ModDo(ModsHiveList(ModComp(Marked<Thing>("modshive hive"), modsHive + "CompHiveResource"), "resources")[0], "GetLimit")!;
    static float ModsHiveSpeed() => ModGet<float>(ModsHiveHolder(Marked<Thing>("modshive hive")), "ProgressSpeed");

    /// <summary>What the game component works out from the groups has to agree with them. Null when it does.</summary>
    static string? ModsHiveWrong()
    {
        object all = ModsHiveAll; var groups = ModsHiveList(all, "groups"); if (groups.Contains(null!)) return "there is an empty group";
        var byTag = (IDictionary)ModGet(all, "groupsByTag")!; var tagged = byTag.Contains("Insect") ? ((IEnumerable)byTag["Insect"]!).Cast<object>().ToList() : new List<object>();
        var right = groups.Where(g => ((List<string>)ModGet(g, "tags")!).Contains("Insect")).ToList();
        if (tagged.Count != right.Count || right.Except(tagged).Any()) return $"{tagged.Count} groups are listed under the tag, and there are {right.Count}";
        var homes = (IDictionary)ModGet(all, "unitWithGroup")!; int count = 0;
        foreach (object group in groups)
            foreach (object unit in ModsHiveUnits(group))
            {
                if (unit == null) return "a group has an empty place"; count++;
                if (!homes.Contains(unit) || !ReferenceEquals(homes[unit], group)) return $"{unit} is listed with another group than its own";
            }
        return homes.Count == count ? null : $"{homes.Count} creatures are listed with a group, and there are {count}";
    }

    /// <summary>The groups of a hive or a leader have to be the host's own ones. Null when they are.</summary>
    static string? ModsHiveStrange(Thing home, int count)
    {
        var own = ModsHiveList(ModsHivePage(home), "groups"); var all = ModsHiveList(ModsHiveAll, "groups");
        if (own.Contains(null!)) return "one of its groups is not known here";
        if (own.Count != count) return $"it has {own.Count} groups instead of {count}";
        foreach (object group in own)
        {
            if (LocalIds.IsLocal(ModGet<int>(group, "id"))) return ModGet(group, "name") + " was made here";
            if (!all.Contains(group)) return ModGet(group, "name") + " is not one of the game's groups";
            if (!ReferenceEquals(ModGet(group, "hive"), home)) return ModGet(group, "name") + " does not know whose it is";
        }
        return null;
    }
    /// <summary>Each group has one lord, the host's, and none that was made here is left.</summary>
    static bool ModsHiveLed(Thing home)
    {
        foreach (object group in ModsHiveList(ModsHivePage(home), "groups"))
        {
            var lord = ModGet(group, "lord") as Lord ?? throw new Exception(ModGet(group, "name") + " has no lord");
            if (LocalIds.IsLocal(lord.loadID)) throw new Exception(ModGet(group, "name") + " has a lord that was made here");
            if (!map.lordManager.lords.Contains(lord)) throw new Exception($"{ModGet(group, "name")} has lord {lord.loadID}, which is not on the map");
        }
        return map.lordManager.lords.Find(l => LocalIds.IsLocal(l.loadID)) is { } made ? throw new Exception($"a lord was made here, for {made.LordJob}") : true;
    }

    /// <summary>A group remembers without saving it which buildings it may use.</summary>
    static string? ModsHiveUnfilled(Thing hive)
    {
        foreach (object group in ModsHiveList(ModsHivePage(hive), "groups"))
            foreach (var (list, comp) in new[] { ("Containers", "CompHiveContainer"), ("Resources", "CompHiveResource") })
                if (!ModsHiveList(group, list).Contains(ModComp(hive, modsHive + comp))) return $"{ModGet(group, "name")} does not know the {comp} of its hive";
        return null;
    }

    /// <summary>It has to be right soon after the thing has come. Later the periodic refresh could have repaired it.</summary>
    static Func<bool> ModsHiveSoon(string mark, Func<Thing, string?> wrong)
    {
        long came = 0; string? last = null;
        return () =>
        {
            if (came == 0) { if (!Exists(mark)) return false; came = Stopwatch.GetTimestamp(); }
            if (Stopwatch.GetElapsedTime(came).TotalSeconds > 2) throw new Exception("2 s after it had come: " + last);
            try { last = wrong(Marked<Thing>(mark)); } catch (Exception e) { last = (e.InnerException ?? e).Message; }
            return last == null;
        };
    }

    static bool ModsHiveIn(string unit, string group)
    {
        var one = Marked<Pawn>(unit); object home = ModsHiveGroup(group);
        if (!ReferenceEquals(ModGet(ModComp(one, modsHive + "UnitComp"), "group"), home) || ModsHiveList(ModsHiveAll, "groups").Exists(g => ModsHiveUnits(g).Contains(one) != ReferenceEquals(g, home))) return false;
        return ModsHiveWrong() is { } wrong ? throw new Exception(wrong) : true;
    }

    static object ModsHiveFuser => ModComp(Marked<Thing>("modshive fuser"), modsHive + "CompUnitFuser");
    /// <summary>Whether the page of the titan hive offers the creature. The page renews its list like this whenever it is drawn.</summary>
    static bool ModsHiveOffered(string unit)
    {
        ModDo(ModMapComp(modsHive + "MapComponent_Unit"), "RefreshUnitCaches"); return ((List<Thing>)ModGet(ModsHiveFuser, "cachedThings")!).Contains(Marked<Pawn>(unit));
    }
    static ThingOwner ModsHiveInside => (ThingOwner)ModGet(ModComp(Marked<Thing>("modshive hive"), modsHive + "CompHiveContainer"), "units")!;

    /// <summary>What is drawn on the dummy in the bay. As in the game, the pictures are only chosen anew when somebody has said that they are old.</summary>
    static List<string> ModsHiveWorn(Thing bay)
    {
        if (ModGet(bay, "dummy") is not Pawn dummy) return new List<string>();
        var tree = dummy.Drawer.renderer.renderTree; if (!tree.Resolved) tree.EnsureInitialized(PawnRenderFlags.DrawNow);
        static IEnumerable<PawnRenderNode> Below(PawnRenderNode? node) => node == null ? Enumerable.Empty<PawnRenderNode>() : (node.children ?? Array.Empty<PawnRenderNode>()).SelectMany(Below).Prepend(node);
        return Below(tree.rootNode).Where(n => n.apparel != null).Select(n => n.apparel.def.defName).Distinct().ToList();
    }

    // ---- guest: cases

    static float modsHiveLimit, modsHiveSpeed; static bool modsHiveRepairs;

    static IEnumerable<Case> ModsHiveCases()
    {
        const string upgrades = "RimCoop.Commands::HiveUpgrade", adds = "RimCoop.Commands::HiveAddGroup", helmet = "DMS_Apparel_Stahlhelm_Helmet", oldHelmet = "DMS_Apparel_Groyne_Helmet";
        PeopleHooks(); string? noDefs = null;
        try { ModsHiveDefs(); } catch (Exception e) { noDefs = "the definitions for this case: " + (e.InnerException ?? e).Message; }

        // ---- the game component

        yield return new("host: a group has another name, a creature is gone, and the guest keeps its own switches", () =>
        {
            ModSet(ModsHiveAll, "showGroupThumbnails", true); ModSet(ModsHiveAll, "showHiveGroupTargets", false); Meanwhile("modshive renames a group");
        }, () =>
        {
            ModsHiveGroup("modshive c renamed");
            if (!ModGet<bool>(ModsHiveAll, "showGroupThumbnails") || ModGet<bool>(ModsHiveAll, "showHiveGroupTargets")) throw new Exception("the host's switches have come instead of the guest's");
            return (ModsHiveWrong() ?? ModsHiveUnfilled(Marked<Thing>("modshive hive"))) is { } wrong ? throw new Exception(wrong) : true;
        }, 12f);
        ModSet(ModsHiveAll, "showGroupThumbnails", false); ModSet(ModsHiveAll, "showHiveGroupTargets", true);

        yield return new("host: a new hive comes with its groups", () => Meanwhile("modshive builds a hive"),
            Then(ModsHiveSoon("modshive new hive", hive => ModsHiveStrange(hive, 3) ?? ModsHiveUnfilled(hive)), () => ModsHiveLed(Marked<Thing>("modshive new hive")) && ModsHiveWrong() == null), 12f);

        // ---- upgrades and the row of work

        yield return new(upgrades, () =>
        {
            // The guest has looked at both numbers before, and at the page.
            modsHiveLimit = ModsHiveLimit(); modsHiveSpeed = ModsHiveSpeed(); ModsHiveUpgrade("HCF_Upgrade_Limit");
        }, () => ModsHiveWork(Marked<Thing>("modshive hive")).Exists(w => ModsHiveIs(w, "UpgradeProgress", "def", "HCF_Upgrade_Limit")), 8f);

        yield return new(upgrades + " + " + modsHive + "CompProgressHolder::RequestMoveUp", () =>
        {
            if (ModsHiveWork(Marked<Thing>("modshive hive")).Count != 1) throw new Exception("the first upgrade has not begun"); ModsHiveUpgrade("HCF_Upgrade_CoreOptimization");
        }, Then(() => ModsHiveWork(Marked<Thing>("modshive hive")).Count == 2,
            // Three buttons for each: up, down and away.
            Once(() => ModsHivePress(3, ModsHiveDraw(ModsHiveHolder(Marked<Thing>("modshive hive"))))),
            () => ModsHiveWork(Marked<Thing>("modshive hive")) is { Count: 2 } works && ModsHiveIs(works[0], "UpgradeProgress", "def", "HCF_Upgrade_CoreOptimization")), 12f);

        yield return new("host: both upgrades are done", () => Meanwhile("modshive finishes the work", Marked<Thing>("modshive hive")), () =>
        {
            object page = ModComp(Marked<Thing>("modshive hive"), modsHive + "CompHiveUpgrader"); var has = ModsHiveHas(page);
            if (!has.Contains("HCF_Upgrade_Limit") || !has.Contains("HCF_Upgrade_CoreOptimization")) return false;
            if (Math.Abs(ModsHiveLimit() - modsHiveLimit - 30f) > 0.1f) throw new Exception($"the limit is still {ModsHiveLimit()}, before it was {modsHiveLimit}");
            if (Math.Abs(ModsHiveSpeed() - modsHiveSpeed - 2f) > 0.01f) throw new Exception($"the speed is still {ModsHiveSpeed()}, before it was {modsHiveSpeed}");
            PeopleDraw(ModsHiveDraw(page), false); int shown = ((IDictionary)ModGet(page, "cachedUpgrades")!).Count;
            return shown == has.Count ? true : throw new Exception($"the page shows {shown} upgrades as done instead of {has.Count}");
        }, 12f);

        // ---- groups

        yield return new(modsHive + "UnitGroup::<Draw>b__45_0", () =>
        {
            ModsHivePress(2, ModsHiveDraw(ModsHiveGroup("modshive b"))); Choose((string)"Colorbase".Translate());
            var colours = Open<Dialog_ChooseColor>(); colours.selectedColor = modsHiveColour; PeoplePress((string)"OK".Translate(), colours);
        }, () => ModGet<Color>(ModsHiveGroup("modshive b"), "color").IndistinguishableFrom(modsHiveColour), 8f);

        yield return new(modsHive + "UnitGroup+<>c__DisplayClass45_2::<Draw>b__4", () =>
        {
            // Six buttons for the group itself, then one for each creature.
            object from = ModsHiveGroup("modshive a"); int at = ModsHiveUnits(from).Where(u => u is Pawn { Destroyed: false }).ToList().IndexOf(Marked<Pawn>("modshive mover")); if (at < 0) throw new Exception("it is not in the first group");
            ModsHivePress(6 + at, ModsHiveDraw(from)); Choose("modshive b");
        }, () => ModsHiveIn("modshive mover", "modshive b"), 10f);

        yield return new(modsHive + "UnitGroup::<Draw>b__45_2", () =>
        {
            if (!ModsHiveIn("modshive mover", "modshive b")) throw new Exception("it is not in the second group"); ModDo(ModsHiveGroup("modshive a"), "<Draw>b__45_2", Marked<Pawn>("modshive mover"));
        }, () => ModsHiveIn("modshive mover", "modshive a"), 10f);

        yield return new(adds, () => Meanwhile("modshive takes a group away", Marked<Thing>("modshive hive")), Then(
            () => ModsHiveList(ModsHivePage(Marked<Thing>("modshive hive")), "groups").Count == 2,
            Once(() => ModsHivePress(0, ModsHiveDraw(ModsHivePage(Marked<Thing>("modshive hive"))))),
            () => ModsHiveStrange(Marked<Thing>("modshive hive"), 3) is { } strange ? throw new Exception(strange) : ModsHiveLed(Marked<Thing>("modshive hive")) && ModsHiveWrong() == null && ModsHiveUnfilled(Marked<Thing>("modshive hive")) == null), 20f);

        // ---- who can be chosen on the pages

        yield return new("host: a creature goes into the hive", () =>
        {
            if (!ModsHiveOffered("modshive mover")) throw new Exception("the titan hive does not offer it now"); Meanwhile("modshive takes a creature in", Marked<Pawn>("modshive mover"));
        }, () => ModsHiveInside.Contains(Marked<Pawn>("modshive mover")) && !ModsHiveOffered("modshive mover"), 12f);

        yield return new(modsHive + "CompHiveContainer::<CompGetGizmosExtra>b__32_0", () => Click(Marked<Thing>("modshive hive"), "CompHiveContainer.<CompGetGizmosExtra>b__32_0"),
            () => Marked<Pawn>("modshive mover").Spawned && ModsHiveInside.Count == 0 && ModsHiveOffered("modshive mover"), 12f);

        // ---- fusion

        yield return new("RimCoop.Commands::HiveFuse", () =>
        {
            object page = ModsHiveFuser; var materials = (Dictionary<int, Thing?>)ModGet(page, "materials")!; for (int i = 0; i < 3; i++) materials[i] = Marked<Pawn>("modshive scarab " + i);
            ModDo(page, "UpdateFusion"); if (ModGet(page, "cachedFusion") is not Def { defName: "HCTI_Fusion_Titanicscarab" }) throw new Exception("three megascarabs make " + (ModGet(page, "cachedFusion") ?? "nothing"));
            PeoplePress((string)"Fuse".Translate(), () => ModDo(page, "DrawFusion", modsHiveRect));
        }, () => ((Dictionary<int, Thing?>)ModGet(ModsHiveFuser, "materials")!).Values.All(t => t == null)
            && ModsHiveWork(Marked<Thing>("modshive fuser")).Find(w => ModsHiveIs(w, "FusionProgress", "fusionDef", "HCTI_Fusion_Titanicscarab")) is { } work && ModsHiveList(work, "requiredThings").Count + ModsHiveList(work, "inners").Count == 3, 10f);

        // This player still sees one more in front, which is finished by now.
        yield return new("refused: " + modsHive + "CompProgressHolder::RequestCancel", () =>
        {
            object holder = ModsHiveHolder(Marked<Thing>("modshive fuser")); var works = (IList)ModGet(holder, "progresses")!; works.Insert(0, works[0]);
            try { ModDo(holder, "RequestCancel", works[1]); } finally { works.RemoveAt(0); }
        }, () => refused.Count > 0 && ModsHiveWork(Marked<Thing>("modshive fuser")).Count == 1, 8f);

        yield return new(modsHive + "CompProgressHolder::RequestCancel", () =>
        {
            if (ModsHiveWork(Marked<Thing>("modshive fuser")).Count == 0) throw new Exception("nothing is going on there"); ModsHivePress(2, ModsHiveDraw(ModsHiveHolder(Marked<Thing>("modshive fuser"))));
        }, () => ModsHiveWork(Marked<Thing>("modshive fuser")).Count == 0 && Enumerable.Range(0, 3).All(i => Exists("modshive scarab " + i) && Marked<Pawn>("modshive scarab " + i).Spawned)
            && ((IDictionary)ModGet(ModMapComp(modsHive + "MapComponent_Unit"), "FusionRequirements")!).Count == 0, 15f);

        // ---- the suit in the bay

        if (ModsHiveSuits) yield return new("host: the suit in the bay gets another helmet", () =>
        {
            var worn = ModsHiveWorn(Marked<Thing>("modshive bay")); if (!worn.Contains(oldHelmet)) throw new Exception("the first helmet is not in the picture, only: " + string.Join(", ", worn));
            Meanwhile("modshive changes the helmet", Marked<Thing>("modshive bay"));
        }, () => ModsHiveWorn(Marked<Thing>("modshive bay")) is { } worn && worn.Contains(helmet) && !worn.Contains(oldHelmet), 15f);

        if (ModsHiveSuits) yield return new("Exosuit.Building_MaintenanceBay::<GetGizmos>b__71_10", () =>
        {
            modsHiveRepairs = ModGet<bool>(Marked<Thing>("modshive bay"), "autoRepair"); Click(Marked<Thing>("modshive bay"), "Building_MaintenanceBay.<GetGizmos>b__71_10");
        }, () => ModGet<bool>(Marked<Thing>("modshive bay"), "autoRepair") != modsHiveRepairs && ModGet<bool>(Marked<Thing>("modshive bay"), "HasGearCore") && ModsHiveWorn(Marked<Thing>("modshive bay")).Contains(helmet), 8f);

        // ---- a creature that leads others

        yield return new("host: a creature comes with groups of its own", () => { if (noDefs != null) throw new Exception(noDefs); Meanwhile("modshive brings a leader"); },
            Then(ModsHiveSoon("modshive leader", leader => ModsHiveStrange(leader, 2)), () => ModsHiveLed(Marked<Thing>("modshive leader")) && ModsHiveWrong() == null), 12f);

        yield return new(adds, () => { if (noDefs != null) throw new Exception(noDefs); Meanwhile("modshive takes a group away", Marked<Thing>("modshive leader")); }, Then(
            () => ModsHiveList(ModsHivePage(Marked<Thing>("modshive leader")), "groups").Count == 1,
            Once(() => ModsHivePress(0, ModsHiveDraw(ModsHivePage(Marked<Thing>("modshive leader"))))),
            () => ModsHiveStrange(Marked<Thing>("modshive leader"), 2) is { } strange ? throw new Exception(strange) : ModsHiveLed(Marked<Thing>("modshive leader")) && ModsHiveWrong() == null), 20f);

        // ---- changing and promoting creatures

        yield return new("RimCoop.Commands::HiveModify", () => { if (noDefs != null) throw new Exception(noDefs); Meanwhile("modshive builds a laboratory"); }, Then(
            () => Exists("modshive lab"),
            Once(() =>
            {
                object page = ModComp(Marked<Thing>("modshive lab"), modsHive + "CompUnitModifier"); var unit = Marked<Pawn>("modshive altered");
                // Dropped on the page from the list below.
                ModDo(page, "<DrawModification>b__12_0", unit); ModsHivePress(ModsHiveChangeAt(page, unit), () => ModDo(page, "DrawModification", modsHiveRect));
            }),
            () => ModGet(ModComp(Marked<Thing>("modshive lab"), modsHive + "CompUnitModifier"), "unit") == null && ModsHiveWork(Marked<Thing>("modshive lab")).Find(w => ModsHiveIs(w, "ModificationProgress", "modificationDef", "ModsHiveChange")) is { } work
                && (ModGet(work, "unit") ?? ModGet(work, "requiredUnit")) is Pawn pawn && (pawn.questTags?.Contains("coop:modshive altered") ?? false)), 18f);

        yield return new("RimCoop.Commands::HivePromote", () =>
        {
            object page = ModComp(Marked<Thing>("modshive lab"), modsHive + "CompHivePromoter");
            // The only button with a text asks who it is about.
            peopleButton = _ => true; PeopleDraw(ModsHiveDraw(page), true); Choose("modshive promoted");
            if (ModGet(page, "target") is not Pawn || ModGet(page, "curOption") is not Def { defName: "ModsHiveDown" }) throw new Exception("the page does not know what it can become");
            ModsHivePress(0, () => ModDo(page, "DrawMap", modsHiveRect));
        }, () => ModsHiveWork(Marked<Thing>("modshive lab")).Find(w => ModsHiveIs(w, "PromotionProgress", "def", "ModsHiveUp")) is { } work && (ModGet(work, "inner") ?? ModGet(work, "pawn")) is Pawn pawn && (pawn.questTags?.Contains("coop:modshive promoted") ?? false), 10f);
    }
}
