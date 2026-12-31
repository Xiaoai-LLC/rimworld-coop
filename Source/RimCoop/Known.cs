using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace RimCoop;

/// <summary>
/// Everything one game can name to the other by ID. The replica fills it with what it loads, the host
/// with what it has sent, so whatever the guest can point at is found again.
/// </summary>
internal static class Known
{
    static readonly Dictionary<int, object> things = new();
    static readonly Dictionary<string, object> others = new();
    static readonly Dictionary<(int kind, int id), object> numbers = new();
    internal static int Count => things.Count + others.Count;

    internal static void Clear() { things.Clear(); others.Clear(); numbers.Clear(); sweepAt = FirstSweep; }

    // The host must not keep things alive that its game has finished with. Nor does the replica keep jobs: every pawn gets a new one every few seconds.
    static object Hold(object item) => Session.IsReplica && item is not Job ? item : new WeakReference(item);
    static object? Get(object? held) => held is WeakReference weak ? weak.Target : held;

    internal static Thing? Thing(int id) => ThingSync.Spawned(id) ?? Get(things.GetValueOrDefault(id)) as Thing;
    internal static void Forget(int id) => things.Remove(id);
    internal static bool Has(Thing thing) => !LocalIds.IsLocal(thing.thingIDNumber) && ReferenceEquals(Thing(thing.thingIDNumber), thing);
    internal static bool Has(ILoadReferenceable item)
    {
        if (item is Thing thing) return Has(thing);
        // Its ID is not saved, so each game has made up its own. It is found through the group that holds the ritual.
        if (item is PsychicRitual) return false;
        // Reforming an ideoligion works on a copy with the same IDs. Otherwise a new copy may have replaced the object that an open window still shows, so the ID decides and not the object.
        try { return Resolve(item.GetUniqueLoadID()) is { } found && found.GetType() == item.GetType() && (item is not (Ideo or Precept) || ReferenceEquals(found, item)); }
        catch (NullReferenceException) { return false; }
    }

    internal static void Learn(ILoadReferenceable item)
    {
        if (item is Thing thing)
        {
            if (!Session.IsReplica && thing.Spawned && ThingSync.Watching) return;
            if (!ReferenceEquals(Get(things.GetValueOrDefault(thing.thingIDNumber)), thing)) things[thing.thingIDNumber] = Hold(thing);
            return;
        }
        string id;
        try { id = item.GetUniqueLoadID(); } catch (NullReferenceException) { return; }
        if (id == null) return;
        if (!ReferenceEquals(Get(others.GetValueOrDefault(id)), item)) others[id] = Hold(item);
        if (others.Count >= sweepAt) Sweep();
        if (Kind(item.GetType()) is >= 0 and var kind) numbers[(kind, (int)kinds[kind].Id.GetValue(item)!)] = Hold(item);
    }

    const int FirstSweep = 5000;
    static int sweepAt = FirstSweep;
    internal static int Swept;
    /// <summary>Takes out the names of what is not in memory any more. Seldom enough that it does not cost anything.</summary>
    static void Sweep()
    {
        static int From<T>(Dictionary<T, object> all) where T : notnull
        {
            int before = all.Count; foreach (var (key, held) in all) if (held is WeakReference { IsAlive: false }) all.Remove(key);
            return before - all.Count;
        }
        Swept += From(others) + From(numbers) + From(things);
        sweepAt = Math.Max(FirstSweep, others.Count * 2);
    }

    internal static byte[] Learned(Func<byte[]> save) { Fragment.Learning = true; try { return save(); } finally { Fragment.Learning = false; } }

    // ---- IDs as numbers: how an object is recognised while it is only a piece of a save

    sealed record Numbered(Type Root, string Label, FieldInfo Id);
    static readonly Numbered[] kinds = new[]
    {
        (typeof(ArchivedDialog), "ID"), (typeof(Bill), "loadID"), (typeof(Faction), "loadID"), (typeof(GameCondition), "uniqueID"), (typeof(Ideo), "id"),
        (typeof(PassingShip), "loadID"), (typeof(ApparelPolicy), "id"), (typeof(DrugPolicy), "id"), (typeof(FoodPolicy), "id"), (typeof(ReadingPolicy), "id"), (typeof(Precept), "ID"), (typeof(Quest), "id"), (typeof(RelationshipRecord), "id"),
        (typeof(RitualObligation), "ID"), (typeof(ShipJob), "loadID"), (typeof(StorageGroup), "loadID"), (typeof(Tale), "id"), (typeof(TransportShip), "loadID"),
        (typeof(WorldObject), "ID"), (typeof(Area), "ID"), (typeof(Battle), "loadID"), (typeof(Letter), "ID"), (typeof(LogEntry), "logID"),
        (typeof(Message), "ID"), (typeof(Plan), "ID"),
    }.Select(k => new Numbered(k.Item1, k.Item2, AccessTools.Field(k.Item1, k.Item2) ?? throw new MissingFieldException(k.Item1.Name, k.Item2))).ToArray();
    static readonly Dictionary<Type, int> kindOf = new();
    static int Kind(Type type)
    {
        if (kindOf.TryGetValue(type, out int kind)) return kind;
        return kindOf[type] = Array.FindIndex(kinds, k => k.Root.IsAssignableFrom(type));
    }

    internal static bool IsNumbered(Type type) => Kind(type) >= 0;
    /// <summary>The object that a saved node describes, when this game already has it.</summary>
    internal static IExposable? Existing(Type type, System.Xml.XmlNode node)
    {
        int kind = Kind(type); if (kind < 0) return null;
        if (node[kinds[kind].Label]?.InnerText is not { } text) text = "0";
        if (!int.TryParse(text, out int id)) return null;
        return Get(numbers.GetValueOrDefault((kind, id))) is { } found && found.GetType() == type ? found as IExposable : null;
    }

    /// <summary>Removed from the game a moment ago, but still in memory. Things are not meant here: a dead pawn still has relatives.</summary>
    internal static bool IsLeft(object item) => item switch
    {
        Zone zone => zone.zoneManager == null || !zone.zoneManager.AllZones.Contains(zone),
        Plan plan => plan.planManager == null || !plan.planManager.AllPlans.Contains(plan),
        Area area => area.areaManager == null || !area.areaManager.AllAreas.Contains(area),
        Bill bill => bill.deleted,
        WorldObject place => place.Destroyed,
        Policy policy => !Policies().Contains(policy),
        // A caravan that has left or was called off.
        Lord lord => lord.lordManager == null || !lord.lordManager.lords.Contains(lord),
        StorageGroup group => group.Map == null || !group.Map.storageGroups.HasStorageGroup(group),
        PassingShip ship => ship.passingShipManager == null || !ship.passingShipManager.passingShips.Contains(ship),
        _ => false,
    };

    internal static ILoadReferenceable? Resolve(string id)
    {
        if (Get(others.GetValueOrDefault(id)) is ILoadReferenceable found) return found;
        if (id.StartsWith("Thing_")) return ThingBy(id);
        // The name of a policy is part of its ID, so the players may know the same policy by different ones.
        if (id.StartsWith("Area_") && AreaBy(id) is { } area) return area;
        int last = id.LastIndexOf('_');
        if (last > 0 && id.Contains("Policy") && int.TryParse(MemoryExtensions.AsSpan(id, last + 1), out int number))
            foreach (var policy in Policies()) if (policy.id == number && id.StartsWith(policy.LoadKey + "_")) return policy;
        // Some mods have things that are in no save, only their names are, and tell the game so.
        return Scribe.mode == LoadSaveMode.Inactive && Scribe.loader.crossRefs.loadedObjectDirectory.allObjectsByLoadID.TryGetValue(id, out var told) && told is not Verse.Thing ? told : null;
    }

    /// <summary>The same goes for areas that the player named.</summary>
    static Area? AreaBy(string id)
    {
        var parts = id.Split('_'); if (parts.Length < 3 || !int.TryParse(parts[1], out int number)) return null;
        foreach (var map in Find.Maps) foreach (var area in map.areaManager.AllAreas) if (area.ID == number) return area;
        return null;
    }

    static IEnumerable<Policy> Policies() => Current.Game == null ? Array.Empty<Policy>() : ((IEnumerable<Policy>)Current.Game.outfitDatabase.AllOutfits)
        .Concat(Current.Game.drugPolicyDatabase.AllPolicies).Concat(Current.Game.foodRestrictionDatabase.AllFoodRestrictions).Concat(Current.Game.readingPolicyDatabase.AllReadingPolicies);

    static Thing? ThingBy(string loadId)
    {
        // "Thing_" + def name + number. Other IDs end in a number too, so the whole ID has to agree.
        int digits = loadId.Length;
        while (digits > 0 && char.IsAsciiDigit(loadId[digits - 1])) digits--;
        // A def name may end in digits itself ("Mech2" + "15"): try the longest number first.
        for (int at = digits; at < loadId.Length; at++)
            if (int.TryParse(MemoryExtensions.AsSpan(loadId, at), out int id) && Thing(id) is { } thing && thing.GetUniqueLoadID() == loadId) return thing;
        return null;
    }

    [HarmonyPatch(typeof(CrossRefHandler), nameof(CrossRefHandler.Clear))]
    static class LearnLoaded
    {
        static void Prefix(CrossRefHandler __instance)
        {
            if (Session.IsReplica) foreach (var item in __instance.loadedObjectDirectory.allObjectsByLoadID.Values) if (item != null) Learn(item);
        }
    }

    [HarmonyPatch(typeof(DebugLoadIDsSavingErrorsChecker), nameof(DebugLoadIDsSavingErrorsChecker.RegisterDeepSaved))]
    static class LearnSaved
    {
        static void Prefix(object __0) { if (__0 is ILoadReferenceable item && (ExactSnapshot.Saving || Fragment.Learning) && !Session.IsReplica) Learn(item); }
    }
}
