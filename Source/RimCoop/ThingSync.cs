using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

using Derived = RimCoop.Refresh;

namespace RimCoop;

/// <summary>
/// Everything lying, standing or growing on the maps. The host notices what appeared, went, moved or
/// changed and sends that; the replica applies it without running the rules behind it.
/// </summary>
internal static class ThingSync
{
    sealed class Shadow
    {
        internal Thing Thing = null!; internal int Id, Map, Stack, Hp; internal IntVec3 Pos; internal Rot4 Rot;
        internal bool HasDetail; internal int Detail, Exact, Seen, SeenAt, Job, Load; internal long DetailAt, HoldUntil, LookedAt; internal float Growth;
    }

    /// <summary>Searching for changes must never cost the host noticeable speed: what does not fit waits for the next frame.</summary>
    const double PawnBudgetMs = 1.0, OtherBudgetMs = 0.7;
    const int CountsPerFrame = 2500;

    static readonly Dictionary<int, Shadow> shadows = new();
    static readonly List<Shadow> all = new(), pawns = new(), others = new();
    static readonly HashSet<Thing> touched = new();
    static int countAt, pawnAt, otherAt;
    internal static bool Watching { get; private set; }
    /// <summary>How often every thing on the maps has been looked at.</summary>
    internal static int Rounds;
    internal static long Spawns, Removes, Moves, Counts, Growths, Details, DetailBytes;
    internal static readonly Dictionary<string, int> DetailsByDef = new();

    // ---- host

    /// <summary>The host's own list of what stands on the maps, by ID.</summary>
    internal static Thing? Spawned(int id) => shadows.TryGetValue(id, out var shadow) ? shadow.Thing : null;

    internal static bool Tracked(Thing thing) => thing.def.isSaveable && thing.def.HasThingIDNumber;

    /// <summary>Called with the world exactly as the guest receives it.</summary>
    /// <param name="somebodyStays">Somebody goes on with the world of before, and knows the numbers that only count time a little less exactly.</param>
    internal static void Begin(bool somebodyStays)
    {
        var told = new Dictionary<int, int>(); if (somebodyStays) foreach (var shadow in others) if (shadow.Thing != null) told[shadow.Id] = shadow.Exact;
        End();
        foreach (var map in Find.Maps)
            foreach (var thing in map.listerThings.AllThings)
                if (Tracked(thing)) Know(thing, map).Detail = 0;
        foreach (var shadow in others)
        {
            shadow.Detail = DetailHash(shadow.Thing, out int exact);
            shadow.Exact = told.TryGetValue(shadow.Id, out int before) && before != exact ? 0 : exact;
        }
        Watching = true;
    }

    internal static void End()
    {
        Watching = false;
        shadows.Clear(); all.Clear(); pawns.Clear(); others.Clear(); touched.Clear(); DetailsByDef.Clear(); hurried.Clear(); asked.Clear(); looks.Clear(); strangers.Clear();
        countAt = pawnAt = otherAt = 0;
        Rounds = 0;
        Spawns = Removes = Growths = Moves = Counts = Details = DetailBytes = 0;
    }

    static Shadow Know(Thing thing, Map map)
    {
        var shadow = new Shadow { Thing = thing, Id = thing.thingIDNumber, Map = map.uniqueID, Stack = thing.stackCount, Hp = thing.HitPoints, Pos = thing.Position, Rot = thing.Rotation };
        // Plain rock has nothing but hit points.
        shadow.HasDetail = thing is Pawn || thing.def.category != ThingCategory.Building || !(thing.def.building?.isNaturalRock ?? false);
        shadows[shadow.Id] = shadow;
        all.Add(shadow);
        if (thing is Plant plant) shadow.Growth = plant.growthInt;
        if (thing is Pawn) pawns.Add(shadow); else if (shadow.HasDetail) others.Add(shadow);
        return shadow;
    }

    static void Unknow(Shadow shadow)
    {
        shadows.Remove(shadow.Id);
        // The lists are only scanned, so a dead entry is dropped when the scan meets it.
        shadow.Thing = null!;
    }

    /// <summary>Most things on a map are plants and all of them grow all the time, so growth is sent as a number.</summary>
    static bool Simple(Thing thing) => thing.GetType() == typeof(Plant) && ((Plant)thing).comps.NullOrEmpty();

    /// <summary>Still being sown: nothing is drawn yet. The smallest plant has grown by hardly more than nothing.</summary>
    static bool IsSeed(float growth) => growth < 0.0001f;

    /// <param name="exact">Differs as well when only time has gone on a little.</param>
    static int DetailHash(Thing thing, out int exact)
    {
        long start = Stopwatch.GetTimestamp(); int hash = Hash(thing, out exact);
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds; if (ms > SlowestMs) { SlowestMs = ms; Slowest = thing.ToString(); }
        return hash;
    }
    /// <summary>What took longest in this frame.</summary>
    internal static double SlowestMs; internal static string Slowest = "";

    static int Hash(Thing thing, out int exact)
    {
        var hash = new HashCode();
        if (thing is Pawn whole) ModHelp.Complete(whole);
        if (Simple(thing)) { var plant = (Plant)thing; hash.Add(plant.madeLeaflessTick); hash.Add(plant.sown); return exact = hash.ToHashCode(); }
        var xml = Fragment.Save(new[] { thing }); hash.AddBytes(xml); exact = hash.ToHashCode();
        // Whatever flies or walks is only right with every number.
        if (thing is Pawn || thing.def.category is not (ThingCategory.Item or ThingCategory.Building or ThingCategory.Filth or ThingCategory.Plant) && thing is not Fire) return exact;
        return HashCode.Combine(Counters.Hash(xml, thing.thingIDNumber), (thing as ThingWithComps)?.GetComp<CompRottable>()?.Stage);
    }

    /// <summary>For the test: send everything exactly as it is.</summary>
    internal static bool Exactly;

    internal static void Touch(Thing thing) { if (Watching && Scribe.mode == LoadSaveMode.Inactive && Tracked(thing)) touched.Add(thing); }

    static readonly List<Shadow> counts = new(), moves = new(), growths = new();
    static readonly List<(int id, bool destroyed)> gone = new();
    static readonly List<Thing> arrivals = new(), details = new();

    /// <summary>One frame's changes in one message, in the order in which the replica has to apply them.</summary>
    internal static void Send(Net net, bool everything = false)
    {
        SlowestMs = 0; gone.Clear(); growths.Clear(); counts.Clear(); moves.Clear(); arrivals.Clear(); details.Clear();
        foreach (var thing in touched)
        {
            bool known = shadows.TryGetValue(thing.thingIDNumber, out var shadow);
            var map = thing.Spawned ? thing.Map : null;
            if (known && (map == null || map.uniqueID != shadow!.Map || !ReferenceEquals(shadow.Thing, thing) ||
                          shadow.Pos != thing.Position && thing.def.AffectsRegions))
            { gone.Add((shadow!.Id, thing.Destroyed)); Unknow(shadow); known = false; }
            if (map == null) continue;
            if (!known) { var fresh = Know(thing, map); arrivals.Add(thing); Flights.Seen(thing); fresh.DetailAt = Stopwatch.GetTimestamp(); continue; }
            if (thing is not Pawn && (shadow!.Pos != thing.Position || shadow.Rot != thing.Rotation))
            { shadow.Pos = thing.Position; shadow.Rot = thing.Rotation; moves.Add(shadow); }
            Compare(shadow!);
        }
        touched.Clear();

        // The lists get shorter on the way, so only from the start nothing is left out.
        if (everything) countAt = pawnAt = otherAt = 0;
        for (int left = everything ? all.Count : Math.Min(CountsPerFrame, all.Count); left > 0 && all.Count > 0; left--)
        {
            if (countAt >= all.Count) countAt = 0;
            if (all[countAt].Thing == null) { all.RemoveAt(countAt, swap: true); continue; }
            Compare(all[countAt++]);
        }
        FindHurried(); FindLookedAt(); FindAsked();
        FindDetails(pawns, ref pawnAt, everything ? double.MaxValue : PawnBudgetMs, everything);
        FindDetails(others, ref otherAt, everything ? double.MaxValue : OtherBudgetMs, everything);

        if (gone.Count + growths.Count + arrivals.Count + moves.Count + counts.Count + details.Count == 0) return;
        Upkeep.SendFirst(net, arrivals, details);
        Spawns += arrivals.Count; Removes += gone.Count; Moves += moves.Count; Counts += counts.Count; Growths += growths.Count; Details += details.Count;
        var body = new MemoryStream();
        using (var w = new BinaryWriter(body, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write(gone.Count); foreach (var (id, destroyed) in gone) { w.Write(id); w.Write(destroyed); }
            w.Write(arrivals.Count);
            if (arrivals.Count > 0)
            {
                foreach (var thing in arrivals) { if (thing is Pawn whole) ModHelp.Complete(whole); w.Write(thing.thingIDNumber); w.Write(thing.Map.uniqueID); }
                WriteXml(w, Known.Learned(() => Fragment.Save(WithBodies(arrivals))));
            }
            w.Write(moves.Count); foreach (var s in moves) { w.Write(s.Id); w.Write((ushort)s.Pos.x); w.Write((ushort)s.Pos.z); w.Write((byte)s.Rot.AsInt); }
            w.Write(counts.Count); foreach (var s in counts) { w.Write(s.Id); w.Write(s.Stack); w.Write(s.Hp); }
            w.Write(growths.Count); foreach (var s in growths) { w.Write(s.Id); w.Write(s.Growth); }
            w.Write(details.Count);
            if (AutoTest.AsksWhy) foreach (var thing in details) AutoTest.Why(thing, Fragment.Save(new[] { thing }));
            if (details.Count > 0) { var xml = Known.Learned(() => Fragment.Save(WithBodies(details))); DetailBytes += xml.Length; WriteXml(w, xml); }
        }
        long packed = Stopwatch.GetTimestamp(); net.Send(Msg.Things, w => w.WriteBlock(body.ToArray()));
        double took = Stopwatch.GetElapsedTime(packed).TotalMilliseconds; if (took > SlowestMs) { SlowestMs = took; Slowest = $"sending {body.Length / 1024} KB"; }
    }

    /// <summary>
    /// When someone is remembered, the game keeps the dead pawn in its list of world pawns and leaves
    /// only the pawn's ID in the corpse. The replica needs the pawn itself.
    /// </summary>
    static List<Thing> WithBodies(List<Thing> things)
    {
        if (!things.Exists(IsReference)) return things;
        var all = new List<Thing>(things.Count + 1);
        foreach (var thing in things) { if (IsReference(thing)) all.Add(((Corpse)thing).InnerPawn); all.Add(thing); }
        return all;
    }
    static bool IsReference(Thing thing) => thing is Corpse { InnerPawn: not null } corpse && corpse.innerContainer.contentsLookMode == LookMode.Reference;

    static void WriteXml(BinaryWriter w, byte[] xml) { w.Write(xml.Length); w.Write(xml); }

    static void Compare(Shadow shadow)
    {
        if (shadow.Thing.stackCount == shadow.Stack && shadow.Thing.HitPoints == shadow.Hp) return;
        shadow.Stack = shadow.Thing.stackCount; shadow.Hp = shadow.Thing.HitPoints;
        counts.Add(shadow);
    }

    static double Pause(Pawn pawn, Shadow shadow)
    {
        // What somebody picks up is gone from the ground at once, and must not be nowhere until the next look at the one who has it.
        if (LoadOf(pawn) != shadow.Load) return 0.1;
        if (Session.IsLookedAt(pawn.thingIDNumber)) return 0.5;
        // Somebody who has begun to do something else is worth looking at sooner.
        bool other = JobOf(pawn) != shadow.Job;
        return pawn.IsColonist || pawn.IsPrisonerOfColony ? other ? 1 : 3 : pawn.Faction == Faction.OfPlayerSilentFail ? other ? 1.5 : 8 : other ? 3 : 10;
    }
    static int LoadOf(Thing thing) => (thing as Pawn)?.carryTracker?.CarriedThing?.thingIDNumber ?? 0;
    static int JobOf(Thing thing) => (thing as Pawn)?.jobs?.curJob?.loadID ?? 0;

    /// <summary>What the guest's order makes others do, such as the animals of the one who was told to let them attack.</summary>
    [HarmonyPatch(typeof(Verse.AI.Pawn_JobTracker), nameof(Verse.AI.Pawn_JobTracker.StartJob))]
    static class OrderedToo { static void Postfix(Pawn ___pawn) { if (RemoteHand.Active && ___pawn.Spawned && !RemoteHand.Named.Contains(___pawn)) RemoteHand.Named.Add(___pawn); } }

    static readonly HashSet<Shadow> hurried = new();
    /// <summary>The guest has just changed something about these; see <see cref="PartSync.Hurry"/>.</summary>
    internal static void Hurry(IEnumerable<object> named, bool settling)
    {
        foreach (var one in named)
        {
            var thing = one as Thing ?? one switch
            {
                Bill bill => bill.billStack?.billGiver as Thing, Hediff hediff => hediff.pawn, Gene gene => gene.pawn, Ability ability => ability.pawn, ThingComp comp => comp.parent,
                Verb verb => verb.caster, _ => null,
            };
            // On a map that went away with the order.
            if (thing?.mapIndexOrState >= Find.Maps.Count) continue;
            if (thing == null || !shadows.TryGetValue((thing.SpawnedParentOrMe ?? thing).thingIDNumber, out var shadow)) continue;
            shadow.HoldUntil = settling ? Stopwatch.GetTimestamp() + (long)(0.4 * Stopwatch.Frequency) : 0;
            if (settling) shadow.Detail = 0;
            hurried.Add(shadow);
        }
    }

    /// <summary>A guest lacked something that it names. It has done without until now, so there is no hurry when there are many.</summary>
    internal static void Again(int id) { if (shadows.TryGetValue(id, out var shadow)) asked.Add(shadow); }
    static readonly HashSet<Shadow> asked = new();
    static void FindAsked()
    {
        if (asked.Count == 0) return;
        long start = Stopwatch.GetTimestamp();
        foreach (var shadow in asked)
        {
            if (shadow.HoldUntil > start) continue;
            asked.Remove(shadow); if (shadow.Thing == null || !shadow.HasDetail || details.Contains(shadow.Thing) || arrivals.Contains(shadow.Thing)) continue;
            shadow.Detail = DetailHash(shadow.Thing, out shadow.Exact); shadow.DetailAt = start; shadow.Job = JobOf(shadow.Thing); shadow.Load = LoadOf(shadow.Thing); details.Add(shadow.Thing);
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds > PawnBudgetMs) break;
        }
    }

    static void FindHurried()
    {
        if (hurried.Count == 0) return;
        long now = Stopwatch.GetTimestamp();
        foreach (var shadow in hurried.ToList())
        {
            if (shadow.HoldUntil > now) continue;
            hurried.Remove(shadow);
            if (shadow.Thing == null || !shadow.HasDetail || details.Contains(shadow.Thing) || arrivals.Contains(shadow.Thing)) continue;
            int hash = DetailHash(shadow.Thing, out int exact);
            if (hash == shadow.Detail && exact == shadow.Exact) continue;
            shadow.Detail = hash; shadow.Exact = exact; shadow.DetailAt = now; shadow.Job = JobOf(shadow.Thing); shadow.Load = LoadOf(shadow.Thing); details.Add(shadow.Thing);
        }
    }

    /// <summary>What a guest has selected shows its numbers, such as how long something still takes.</summary>
    static void FindLookedAt()
    {
        foreach (var guest in Session.Guests)
        {
            if (guest.Focus == 0 || !shadows.TryGetValue(guest.Focus, out var shadow) || shadow.Thing is null or Pawn || !shadow.HasDetail) continue;
            if (shadow.HoldUntil > Stopwatch.GetTimestamp() || Stopwatch.GetElapsedTime(shadow.LookedAt).TotalSeconds < 0.5 || details.Contains(shadow.Thing) || arrivals.Contains(shadow.Thing)) continue;
            shadow.LookedAt = Stopwatch.GetTimestamp(); int hash = DetailHash(shadow.Thing, out int exact);
            if (exact == shadow.Exact) continue;
            shadow.Detail = hash; shadow.Exact = exact; shadow.DetailAt = shadow.LookedAt; details.Add(shadow.Thing);
        }
    }

    /// <summary>A number that has come to its end, such as beer that is ready, may be less than a step away from what was sent. It is sent once more when it stands still.</summary>
    static bool Stopped(Shadow shadow, int exact)
    {
        int now = Find.TickManager.TicksGame;
        if (exact != shadow.Seen) { shadow.Seen = exact; shadow.SeenAt = now; return false; }
        // Much of the game looks at a thing only every 250 ticks, and at plants every 2000.
        return now - shadow.SeenAt > (shadow.Thing.def.tickerType == TickerType.Long ? 2100 : 300);
    }

    static void FindDetails(List<Shadow> list, ref int at, double budgetMs, bool everything)
    {
        long start = Stopwatch.GetTimestamp();
        for (int left = list.Count; left > 0 && list.Count > 0; left--)
        {
            if (at >= list.Count) { at = 0; if (list == others) Rounds++; }
            var shadow = list[at];
            if (shadow.Thing == null) { list.RemoveAt(at, swap: true); continue; }
            at++;
            if (shadow.HoldUntil > start && !everything) continue;
            // A pawn is never the same twice, so time decides; anything else is compared with what was sent last.
            if (shadow.Thing is Pawn pawn && !everything && Stopwatch.GetElapsedTime(shadow.DetailAt).TotalSeconds < Pause(pawn, shadow)) continue;
            shadow.Job = JobOf(shadow.Thing); shadow.Load = LoadOf(shadow.Thing);
            int hash = DetailHash(shadow.Thing, out int exact);
            // Steps too small to see, except the first, before which there is only bare ground, and the last, after which it can be harvested.
            if (shadow.Thing is Plant plant && Simple(plant) && plant.growthInt != shadow.Growth &&
                (Math.Abs(plant.growthInt - shadow.Growth) > 0.02f || plant.growthInt >= 1f || IsSeed(plant.growthInt) != IsSeed(shadow.Growth) || plant.growthInt >= plant.def.plant.harvestMinGrowth != shadow.Growth >= plant.def.plant.harvestMinGrowth))
            { shadow.Growth = plant.growthInt; growths.Add(shadow); }
            if (hash != shadow.Detail || exact != shadow.Exact && (Exactly || Stopped(shadow, exact)))
            {
                shadow.Detail = hash; shadow.Exact = exact; shadow.DetailAt = Stopwatch.GetTimestamp();
                if (!details.Contains(shadow.Thing)) details.Add(shadow.Thing);
                string def = shadow.Thing.def.defName;
                DetailsByDef[def] = DetailsByDef.GetValueOrDefault(def) + 1;
            }
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds > budgetMs) break;
        }
    }

    static void RemoveAt(this List<Shadow> list, int at, bool swap)
    {
        list[at] = list[^1];
        list.RemoveAt(list.Count - 1);
    }

    // ---- replica

    /// <summary>A building is being taken away because the host said so: nothing may fall out of it or slide off it.</summary>
    internal static bool Clearing { get; private set; }

    internal static void Apply(BinaryReader message)
    {
        // What appears and goes here makes no smoke and no noise: all of that comes from the host.
        Effects.Taking = true; try { Take(message); } finally { Effects.Taking = false; }
    }

    static void Take(BinaryReader message)
    {
        using var r = new BinaryReader(new MemoryStream(message.ReadBlock(), writable: false));
        for (int count = r.ReadInt32(); count > 0; count--)
        {
            int id = r.ReadInt32(); bool destroyed = r.ReadBoolean();
            if (Known.Thing(id) is not { } thing) continue;
            Guarded(thing, () => TakeAway(thing));
            if (!destroyed) continue;
            foreach (var map in Find.Maps) map.designationManager.RemoveAllDesignationsOn(thing);
            // Relatives, corpses and memories still refer to a pawn after its death.
            if (thing is not Pawn) Known.Forget(id);
        }
        int arriving = r.ReadInt32();
        if (arriving > 0)
        {
            var maps = new Dictionary<int, int>(arriving);
            for (int i = 0; i < arriving; i++) maps[r.ReadInt32()] = r.ReadInt32();
            var fresh = Fragment.Load(r.ReadBytes(r.ReadInt32())).OfType<Thing>().ToList(); LateNames.Came(fresh);
            foreach (var thing in fresh)
                if (Find.Maps.Find(m => m.uniqueID == maps.GetValueOrDefault(thing.thingIDNumber, -1)) is { } map)
                    Guarded(thing, () => Put(thing, map));
            Derived.After(fresh);
        }
        for (int count = r.ReadInt32(); count > 0; count--)
        {
            var thing = Known.Thing(r.ReadInt32());
            var pos = new IntVec3(r.ReadUInt16(), 0, r.ReadUInt16()); var rot = new Rot4(r.ReadByte());
            if (thing is not { Spawned: true }) continue;
            Guarded(thing, () => { thing.Position = pos; thing.Rotation = rot; });
        }
        for (int count = r.ReadInt32(); count > 0; count--)
        {
            var thing = Known.Thing(r.ReadInt32()); int stack = r.ReadInt32(), hp = r.ReadInt32();
            if (thing == null) continue;
            Guarded(thing, () =>
            {
                bool restacked = thing.stackCount != stack, damaged = thing.hitPointsInt != hp;
                thing.stackCount = stack; thing.hitPointsInt = hp;
                if (!thing.Spawned) return;
                if (restacked) thing.Map.listerMergeables.Notify_ThingStackChanged(thing);
                thing.DirtyMapMesh(thing.Map);
                if (damaged) Derived.HitPointsApplied(thing);
            });
        }
        for (int count = r.ReadInt32(); count > 0; count--)
        {
            int id = r.ReadInt32(); float growth = r.ReadSingle();
            if (Known.Thing(id) is not Plant plant) continue;
            plant.growthInt = growth;
            Guarded(plant, () => Refresh(plant));
        }
        if (r.ReadInt32() > 0)
        {
            var changed = Fragment.Load(r.ReadBytes(r.ReadInt32())).OfType<Thing>().ToList(); LateNames.Came(changed);
            foreach (var thing in changed) Guarded(thing, () => Refresh(thing));
            Derived.After(changed);
        }
    }

    /// <summary>One broken object must not stop the rest of the update.</summary>
    static void Guarded(Thing thing, Action act)
    {
        try { act(); }
        catch (Exception e) { Failures++; RimCoopMod.Complain($"could not update {thing.ToStringSafe()}: {e}"); }
    }
    internal static int Failures;

    static void TakeAway(Thing thing)
    {
        if (!thing.Spawned) return;
        if (thing is Pawn { jobs: { } jobs })
        {
            // Stopping a job properly drops what is carried and tells the pawn's group.
            jobs.curJob = null; jobs.curDriver = null; jobs.jobQueue?.jobs.Clear();
        }
        // The game does so when somebody dies. A dead bird does not go on beating its wings.
        if (thing is Pawn { Drawer.renderer: { renderTree.currentAnimation: not null } renderer }) try { renderer.SetAnimation(null); } catch (Exception e) { RimCoopMod.Complain($"{thing} goes on moving: {e.Message}"); }
        // Seen once with many other mods: the thing says that the map holds it, and the map's own list has not got it. It would stay for ever.
        if (thing.Map.spawnedThings is ThingOwner<Thing> holds && thing.holdingOwner == holds && holds.innerList.LastIndexOf(thing) < 0) { RimCoopMod.Say($"BOOKKEEPING the map did not hold {thing}"); holds.innerList.Add(thing); }
        bool terrain = false;
        var building = thing as Building;
        if (building != null) { terrain = building.canChangeTerrainOnDestroyed; building.canChangeTerrainOnDestroyed = false; }
        Clearing = true;
        // "Will be replaced" is the game's own way to skip most consequences of losing a building.
        try { thing.DeSpawn(building != null ? DestroyMode.WillReplace : DestroyMode.Vanish); }
        finally { Clearing = false; if (building != null) building.canChangeTerrainOnDestroyed = terrain; }
    }

    /// <summary>Out of a hand, a bag or a box. Whoever has held it is told, and what a mod does then may fail here: the thing is out of the list by that time and has to lie on the ground all the same.</summary>
    static void TakeOut(Thing thing)
    {
        if (thing.holdingOwner is not { } holder) return;
        // Its verbs have just been loaded as those of something that lies there, and belong to nobody. When somebody drops it they still belong to that pawn.
        if (holder.Owner is Pawn_EquipmentTracker { pawn: { } pawn } && (thing as ThingWithComps)?.GetComp<CompEquippable>()?.verbTracker?.verbs is { } verbs) foreach (var verb in verbs) verb.caster ??= pawn;
        Guarded(thing, () => holder.Remove(thing));
        if (thing.holdingOwner != null || holder.Contains(thing)) Fragment.LeaveHolder(thing);
    }

    static void Put(Thing thing, Map map)
    {
        if (thing.Spawned) return;
        TakeOut(thing);
        thing.SpawnSetup(map, respawningAfterLoad: true);
        if (thing is Pawn pawn) PawnMotion.Came(pawn); else { thing.PostMapInit(); Flights.Seen(thing); }
    }

    static readonly List<Thing> strangers = new();
    /// <summary>Some buildings of mods set up what belongs to them whenever they appear. What is real comes from the host, which has done the same.</summary>
    internal static void Stranger(Thing thing) { if (Tracked(thing)) strangers.Add(thing); }
    internal static void SendStrangersAway()
    {
        if (strangers.Count == 0) return;
        foreach (var thing in strangers) if (thing.Spawned) { RimCoopMod.Say($"{thing} was made here and is taken away"); Guarded(thing, () => TakeAway(thing)); }
        strangers.Clear();
    }

    static readonly Dictionary<int, int> looks = new();

    static void Refresh(Thing thing)
    {
        if (!thing.Spawned) return;
        if (thing is Plant plant) plant.cachedLabelMouseover = null;
        if (thing is not Pawn pawn) { thing.DirtyMapMesh(thing.Map); return; }
        pawn.Map.mapPawns.UpdateRegistryForPawn(pawn);
        // Rebuilding a pawn's picture is slow, so only when something visible changed.
        var look = new HashCode();
        if (pawn.apparel != null) foreach (var worn in pawn.apparel.WornApparel) { look.Add(worn.thingIDNumber); look.Add(worn.DrawColor); look.Add(worn.StyleDef?.shortHash ?? 0); }
        look.Add(pawn.equipment?.Primary?.thingIDNumber ?? 0);
        look.Add(pawn.health.hediffSet.hediffs.Count);
        look.Add(pawn.ageTracker.CurLifeStageIndex); look.Add(ModHelp.Look(pawn));
        if (pawn.story is { } story)
        {
            look.Add(story.hairDef?.shortHash ?? 0); look.Add(story.HairColor); look.Add(story.SkinColor);
            look.Add(story.headType?.shortHash ?? 0); look.Add(story.bodyType?.shortHash ?? 0); look.Add(story.furDef?.shortHash ?? 0);
        }
        if (pawn.style is { } style) { look.Add(style.beardDef?.shortHash ?? 0); look.Add(style.FaceTattoo?.shortHash ?? 0); look.Add(style.BodyTattoo?.shortHash ?? 0); }
        int now = look.ToHashCode();
        if (looks.TryGetValue(pawn.thingIDNumber, out int before) && before == now) return;
        looks[pawn.thingIDNumber] = now;
        pawn.Drawer.renderer.SetAllGraphicsDirty();
    }
}

[HarmonyPatch(typeof(Thing), nameof(Thing.SpawnSetup))]
internal static class SeeSpawn { static void Postfix(Thing __instance) { if (ThingSync.Watching) ThingSync.Touch(__instance); else if (__instance.thingIDNumber >= LocalIds.First && Session.IsReplica) ThingSync.Stranger(__instance); } }

[HarmonyPatch(typeof(Thing), nameof(Thing.DeSpawn))]
internal static class SeeDespawn { static void Postfix(Thing __instance) { if (ThingSync.Watching) ThingSync.Touch(__instance); } }

[HarmonyPatch(typeof(Thing), nameof(Thing.Position), MethodType.Setter)]
internal static class SeeMove { static void Postfix(Thing __instance) { if (ThingSync.Watching && __instance is not Pawn && __instance.Spawned) ThingSync.Touch(__instance); } }

[HarmonyPatch(typeof(Thing), nameof(Thing.Rotation), MethodType.Setter)]
internal static class SeeTurn { static void Postfix(Thing __instance) { if (ThingSync.Watching && __instance is not Pawn && __instance.Spawned) ThingSync.Touch(__instance); } }

/// <summary>A shelf that goes away would push its items to other cells. The host's own messages say where they end up.</summary>
[HarmonyPatch(typeof(GridsUtility), nameof(GridsUtility.GetItemCount))]
internal static class NoSpilling
{
    static bool Prefix(ref int __result) { if (!ThingSync.Clearing) return true; __result = 0; return false; }
}

/// <summary>Whoever is inside a pod or shuttle that leaves has gone with it on the host, or is put down by a message of its own.</summary>
[HarmonyPatch(typeof(ThingOwner), nameof(ThingOwner.TryDropAll))]
internal static class NothingFallsOut
{
    static bool Prefix(ref bool __result) { if (!ThingSync.Clearing) return true; __result = false; return false; }
}

/// <summary>The monolith makes its side pieces anew whenever it appears; the host's are on their way already.</summary>
[HarmonyPatch(typeof(Building_VoidMonolith), "UpdateAttachments")]
internal static class KeepMonolithPieces
{
    static bool Prefix() => Session.Stage != Stage.Loading && !Session.IsReplica;
}
