using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Xml;
using HarmonyLib;
using Verse;

namespace RimCoop;

/// <summary>
/// A few objects in the game's own save format. Whatever a class saves is copied, so this also works
/// for things added by other mods. Loading updates the objects the replica already has instead of
/// making new ones, because lists, grids and open windows hold on to them.
/// </summary>
internal static class Fragment
{
    static readonly XmlWriterSettings Compact = new() { OmitXmlDeclaration = true, Encoding = new UTF8Encoding(false), CheckCharacters = false };
    internal static bool Loading { get; private set; }
    internal static bool Saving { get; private set; }
    /// <summary>What is saved now is on its way to the guest, who can name it from then on.</summary>
    internal static bool Learning;
    internal static int Reused, Created;

    internal static byte[] Save(IReadOnlyList<IExposable> items)
    {
        if (Scribe.mode != LoadSaveMode.Inactive) throw new InvalidOperationException("The game is saving or loading");
        var stream = new MemoryStream();
        try
        {
            Scribe.saver.writer = XmlWriter.Create(stream, Compact);
            Scribe.saver.savingForDebug = true;
            Saving = true;
            Scribe.mode = LoadSaveMode.Saving;
            Scribe.saver.EnterNode("f");
            foreach (var item in items)
            {
                var one = item;
                // Whoever has died is destroyed for the game, and goes along with the corpse.
                Scribe_Deep.Look(ref one, true, "li");
            }
            Scribe.saver.ExitNode();
        }
        finally { Saving = false; Scribe.saver.ForceStop(); }
        return stream.ToArray();
    }

    static readonly List<Action> later = new();
    /// <summary>Some mods finish loading a building a moment later, when it has been put on the map. Here that is after the whole message. The game's own ships only want to move the camera, which is not wanted here at all.</summary>
    [HarmonyPatch(typeof(LongEventHandler), nameof(LongEventHandler.ExecuteWhenFinished))]
    static class NotYet { static bool Prefix(Action __0) { if (!Loading || __0.Method.Module == typeof(Thing).Module) return true; later.Add(__0); return false; } }
    internal static void FinishLater()
    {
        if (later.Count == 0) return;
        var now = later.ToArray(); later.Clear();
        foreach (var act in now) try { act(); } catch (Exception e) { RimCoopMod.Complain($"could not finish {act.Method.DeclaringType}::{act.Method.Name}: {e}"); }
    }

    struct Place { internal Thing Thing; internal sbyte Map; internal IntVec3 Pos; internal Rot4 Rot; }
    static readonly List<Place> places = new();
    static readonly Dictionary<Pawn, Dictionary<Type, IExposable>> trackers = new();
    /// <summary>Objects without an ID that open windows and menus hold on to, and where to find them again.</summary>
    static readonly Dictionary<RimWorld.Pawn_MechanitorTracker, Queue<RimWorld.MechanitorControlGroup>> mechGroups = new(ReferenceEqualityComparer.Instance);
    internal static List<AutoSlaughterConfig>? Limits;
    static XmlNode? node;
    /// <summary>Objects without an ID that the first level of the message belongs to.</summary>
    static readonly Queue<IExposable> into = new();
    /// <summary>The host rebuilds something of the guest's: it must never write into its own objects.</summary>
    static bool copying;
    internal static bool Copying => copying;

    internal static IExposable? LoadCopy(byte[] xml)
    {
        xml = Encoding.UTF8.GetBytes(LocalIds.FromGuest(Encoding.UTF8.GetString(xml)));
        // The game reads this with one call inside the other for each level. Too many would end the whole program; a whole save has fewer than twenty.
        using (var look = XmlReader.Create(new MemoryStream(xml, writable: false), new XmlReaderSettings { CheckCharacters = false }))
            while (look.Read()) if (look.Depth > 64) throw new Codec.Problem("nested too deeply");
        copying = true;
        try { return Load(xml).FirstOrDefault(); }
        finally { copying = false; }
    }

    /// <summary>Things that are on the map stay where they are: only the host's move messages move them.</summary>
    /// <param name="targets">For parts of the game that exist once, such as the research manager: load into these, in this order.</param>
    internal static List<IExposable> Load(byte[] xml, Action<List<IExposable>>? beforeLinking = null, IEnumerable<IExposable>? targets = null)
    {
        if (Scribe.mode != LoadSaveMode.Inactive) throw new InvalidOperationException("The game is saving or loading");
        var document = new XmlDocument();
        document.Load(new MemoryStream(xml, writable: false));
        var loaded = new List<IExposable>();
        // A job on what somebody has used up by now. Read any further, it would look like one without a target, and cost the pawn its other orders.
        if (copying) foreach (XmlNode child in document.DocumentElement!.ChildNodes) foreach (string label in new[] { "targetA", "targetB", "targetC" })
            if (child[label]?.InnerText is { } id && id.StartsWith("Thing_") && Known.Resolve(id) is null or Thing { Destroyed: true } and not Pawn) throw new RemoteHand.Refusal("RimCoop.Changed");
        places.Clear(); trackers.Clear(); mechGroups.Clear(); into.Clear();
        KeptParts.Clear(); Unknown.Clear(); ends.Clear();
        if (targets != null) foreach (var target in targets) into.Enqueue(target);
        Loading = true;
        // Much of the game asks this to tell loading from things that really happen: no letters, no
        // new stats for a pawn that is only half there.
        var state = Current.programStateInt; Current.programStateInt = ProgramState.MapInitializing;
        try
        {
            Scribe.loader.curXmlParent = document.DocumentElement;
            Scribe.mode = LoadSaveMode.LoadingVars;
            foreach (XmlNode child in document.DocumentElement!.ChildNodes)
                if (ScribeExtractor.SaveableFromNode<IExposable>(child, null) is { } item) { loaded.Add(item); ends.Add((item, Scribe.loader.crossRefs.loadIDs.idsRead.Count, Scribe.loader.crossRefs.loadIDs.idListsRead.Count)); }
            foreach (var place in places)
            { place.Thing.mapIndexOrState = place.Map; place.Thing.positionInt = place.Pos; place.Thing.rotationInt = place.Rot; }
            beforeLinking?.Invoke(loaded);
            OfferLiveObjects();
            var pawns = Scribe.loader.crossRefs.crossReferencingExposables.OfType<Pawn>().ToList();
            Scribe.loader.FinalizeLoading();
            // Otherwise this is worked out while the pawn is being drawn, which throws its picture away.
            foreach (var pawn in pawns) if (pawn.ageTracker != null) _ = pawn.ageTracker.CurLifeStageIndex;
        }
        catch { Scribe.loader.ForceStop(); throw; }
        finally { Current.programStateInt = state; Loading = false; node = null; places.Clear(); trackers.Clear(); mechGroups.Clear(); into.Clear(); ends.Clear(); KeptParts.Clear(); Twins.Clear(); }
        return loaded;
    }

    /// <summary>The game looks for references only among what it has just loaded; the rest of the world is in the index.</summary>
    static void OfferLiveObjects()
    {
        var refs = Scribe.loader.crossRefs;
        var own = refs.crossReferencingExposables.OfType<ILoadReferenceable>().Select(o => o.GetUniqueLoadID()).ToHashSet();
        var known = refs.loadedObjectDirectory.allObjectsByLoadID;
        void Offer(string? id)
        {
            if (id.NullOrEmpty() || id == "null" || own.Contains(id!) || known.ContainsKey(id!)) return;
            // Null is a valid answer (something the replica does not have) and avoids a warning for each.
            known[id!] = Known.Resolve(id!)!;
        }
        foreach (var record in refs.loadIDs.idsRead.Values) Offer(record.targetLoadID);
        foreach (var record in refs.loadIDs.idListsRead.Values)
            if (record.targetLoadIDs != null) foreach (var id in record.targetLoadIDs) Offer(id);
        if (copying) return;
        // They are listed in the order in which they were read, so the numbers tell which object they belong to.
        int which = 0, n = 0;
        foreach (var record in refs.loadIDs.idsRead.Values) { n++; while (which < ends.Count - 1 && n > ends[which].Singles) which++; Miss(record.targetLoadID); }
        which = n = 0;
        foreach (var record in refs.loadIDs.idListsRead.Values) { n++; while (which < ends.Count - 1 && n > ends[which].Lists) which++; if (record.targetLoadIDs != null) foreach (var id in record.targetLoadIDs) Miss(id); }
        // Everybody has a new job every few seconds, and it comes with whoever has it.
        void Miss(string? id) { if (ends.Count > 0 && id != null && !own.Contains(id) && known.TryGetValue(id, out var found) && found == null && !id.StartsWith("Job_", StringComparison.Ordinal)) Unknown.Add((ends[which].Root, id)); }
    }

    /// <summary>On a guest: what the last message names and this game has not got, with the object of the message that names it.</summary>
    internal static readonly List<(IExposable Root, string Name)> Unknown = new();
    static readonly List<(IExposable Root, int Singles, int Lists)> ends = new();

    // Not what every thing has: who holds it is not a part of it, and a pawn of a mod with a container of its own would have been loaded over all that the map holds.
    // Nor what has an ID, such as its faction and its group.
    static readonly FieldInfo[] trackerFields = typeof(Pawn).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
        .Where(f => f.DeclaringType == typeof(Pawn) && typeof(IExposable).IsAssignableFrom(f.FieldType) && f.FieldType.IsClass && !typeof(ILoadReferenceable).IsAssignableFrom(f.FieldType) && !typeof(ThingOwner).IsAssignableFrom(f.FieldType) &&
            !typeof(Thing).IsAssignableFrom(f.FieldType) && !typeof(Name).IsAssignableFrom(f.FieldType)).ToArray();

    static IExposable? Existing(Type type, object[]? args)
    {
        if (copying) return null;
        if (into.Count > 0 && into.Peek().GetType() == type) return into.Dequeue();
        if (typeof(Thing).IsAssignableFrom(type))
        {
            if (node?["id"]?.InnerText is not { } name || node["def"]?.InnerText is not { } def) return null;
            if (!name.StartsWith(def) || !int.TryParse(MemoryExtensions.AsSpan(name, def.Length), out int id)) return null;
            if (Known.Thing(id) is not { } thing || thing.GetType() != type || thing.def.defName != def) return null;
            Refresh.Before(thing);
            // The host has it in here now, so it is no longer where it was, even when the news about that place comes later.
            if (node.ParentNode?.Name == "innerList") LeaveHolder(thing);
            if (thing.Spawned) places.Add(new Place { Thing = thing, Map = thing.mapIndexOrState, Pos = thing.positionInt, Rot = thing.rotationInt });
            if (thing is Pawn pawn)
            {
                var own = trackers[pawn] = new Dictionary<Type, IExposable>();
                foreach (var field in trackerFields)
                    if (field.GetValue(pawn) is IExposable tracker) own[tracker.GetType()] = tracker;
            }
            return thing;
        }
        if (args is [Pawn owner] && trackers.TryGetValue(owner, out var parts) && parts.Remove(type, out var part))
        {
            if (part is RimWorld.Pawn_MechanitorTracker { controlGroups: { } groups } mechs) mechGroups[mechs] = new(groups);
            return part;
        }
        // They are only added and removed at the end of the list.
        if (type == typeof(RimWorld.MechanitorControlGroup) && args is [RimWorld.Pawn_MechanitorTracker keeper]) return mechGroups.TryGetValue(keeper, out var left) && left.Count > 0 ? left.Dequeue() : null;
        if (type == typeof(AutoSlaughterConfig) && Limits != null) { string? animal = node?["animal"]?.InnerText; return Limits.Find(l => l.animal?.defName == animal); }
        if (node == null) return null;
        return Known.Existing(type, node) ?? (Known.IsNumbered(type) ? null : KeptParts.Find(Scribe.loader.curParent, type, node));
    }

    /// <summary>Out of the list of whatever holds it, without any of what the game does when something is taken out.</summary>
    internal static void LeaveHolder(Thing thing)
    {
        if (thing.holdingOwner is not { } holder) return;
        (AccessTools.Field(holder.GetType(), "innerList")?.GetValue(holder) as System.Collections.IList)?.Remove(thing);
        thing.holdingOwner = null;
    }

    /// <summary>
    /// These save people and animals only by name and put them back at the end, which the game refuses
    /// for somebody who is held already: here that is the same place before the reload.
    /// </summary>
    [HarmonyPatch]
    static class PutBack
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(RimWorld.Planet.Settlement_TraderTracker), "ExposeData");
            yield return AccessTools.Method(typeof(RimWorld.CompTransporter), "PostExposeData");
            yield return AccessTools.Method(typeof(RimWorld.ActiveTransporterInfo), "ExposeData");
        }
        static void Prefix(List<Pawn> ___tmpSavedPawns)
        {
            if (!Loading || copying || Scribe.mode != LoadSaveMode.PostLoadInit || ___tmpSavedPawns == null) return;
            foreach (var pawn in ___tmpSavedPawns) if (pawn != null) LeaveHolder(pawn);
        }
    }

    [HarmonyPatch(typeof(BackCompatibility), nameof(BackCompatibility.GetBackCompatibleType))]
    static class SeeNode { static void Postfix(XmlNode __2) { if (Loading || Session.IsReplica) node = __2; } }

    static readonly Dictionary<Type, ConstructorInfo?> odd = new();
    /// <summary>
    /// A few classes of mods cannot be made the way the game makes them while loading, because the constructor for it
    /// is missing. Their pawn would lose all it has of that kind. Null when the game can do it itself.
    /// </summary>
    static IExposable? Make(Type type, object[]? args)
    {
        if (args is not { Length: > 0 } || type.Module == typeof(Thing).Module || type.IsAbstract) return null;
        if (!odd.TryGetValue(type, out var other))
        {
            var all = type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            bool Fits(ConstructorInfo c, bool exactly) { var p = c.GetParameters(); return (exactly ? p.Length == args.Length : p.Length > args.Length) && args.Select((a, i) => a == null ? !p[i].ParameterType.IsValueType : p[i].ParameterType.IsInstanceOfType(a)).All(fits => fits); }
            odd[type] = other = all.Any(c => Fits(c, true)) ? null : all.Where(c => Fits(c, false)).OrderBy(c => c.GetParameters().Length).FirstOrDefault();
        }
        if (other == null) return null;
        var values = other.GetParameters().Select((p, i) => i < args.Length ? args[i] : typeof(Def).IsAssignableFrom(p.ParameterType) && node?["def"]?.InnerText is { } name ? GenDefDatabase.GetDefSilentFail(p.ParameterType, name) : p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
        try { return (IExposable)other.Invoke(values); } catch { return null; }
    }

    [HarmonyPatch(typeof(ScribeExtractor), "CreateInstance")]
    static class ReuseInstance
    {
        static bool Prefix(Type __0, object[] __1, ref IExposable __result)
        {
            if (!Loading) return !Session.IsReplica || (__result = Make(__0, __1)!) == null;
            if (Existing(__0, __1) is not { } existing) { Created++; return (__result = Make(__0, __1)!) == null; }
            Reused++;
            if (existing is Piece { Of: { } real }) KeptParts.Remember(existing, real); else KeptParts.Remember(existing);
            __result = existing;
            return false;
        }
        /// <summary>The order of a machine from another mod, for example: whoever adds it on the host also tells it where it stands.</summary>
        static void Postfix(IExposable __result)
        {
            if (!Loading || copying || __result == null) return;
            var type = __result.GetType();
            if (!settles.TryGetValue(type, out var settle)) settles[type] = settle = type.Module != typeof(Thing).Module && __result is not (Thing or ThingComp or RimWorld.Planet.WorldObject) ? AccessTools.DeclaredMethod(type, "PostSpawnSetup", Type.EmptyTypes) : null;
            if (settle != null) later.Add(() => settle.Invoke(__result, null));
        }
        static readonly Dictionary<Type, MethodInfo?> settles = new();
    }

    /// <summary>
    /// Counts up every tick, so every ticking thing would look changed, and so would every box, corpse
    /// and pawn that holds one.
    /// </summary>
    [HarmonyPatch(typeof(Thing), nameof(Thing.ExposeData))]
    static class LeaveOutTickDelta
    {
        static void Prefix(Thing __instance, out int __state) { __state = __instance.tickDelta; if (Saving) __instance.tickDelta = 0; }
        static void Postfix(Thing __instance, int __state) { if (Saving) __instance.tickDelta = __state; }
    }

    /// <summary>Power, light and overlays know a building by its components, so those must stay the same objects.</summary>
    [HarmonyPatch(typeof(ThingWithComps), nameof(ThingWithComps.InitializeComps))]
    static class KeepComps { static bool Prefix(ThingWithComps __instance) => !Loading || copying || __instance.comps == null; }

    /// <summary>The same for places on the world, which would get another set of them every time.</summary>
    [HarmonyPatch(typeof(RimWorld.Planet.WorldObject), "InitializeComps")]
    static class KeepPlaceComps { static bool Prefix(RimWorld.Planet.WorldObject __instance) => !Loading || copying || __instance.comps.Count == 0; }

}
