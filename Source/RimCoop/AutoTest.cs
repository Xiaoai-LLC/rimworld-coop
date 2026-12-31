using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop;

/// <summary>
/// Development only. -coophost=PORT hosts the first game that is ready, -coopjoin=IP:PORT joins from the
/// main menu, -coopsave=NAME loads that save for the host, -cooptest=SECONDS lets both play that long while the guest gives a few orders. Then the
/// host stops time and sends a fingerprint of every object, and the guest compares it with its own world.
/// </summary>
internal static class AutoTest
{
    static bool started, over, stopped, audited, loading;
    /// <summary>How many worlds were loaded, and how many of them were not what was sent.</summary>
    static int joins, badJoins;
    static bool joinedOk => joins > 0 && badJoins == 0;
    /// <summary>The time of the test begins when this many guests are in the game.</summary>
    static readonly int wantedGuests = GenCommandLine.TryGetCommandLineArg("coopguests", out var many) && int.TryParse(many, out int number) ? number : 1;
    static int startTick, seconds, step;
    static long joinedAt, stoppedAt, lastFrame;
    internal static bool Active => seconds > 0;
    internal static readonly bool Requested = Environment.GetCommandLineArgs().Any(a => a.TrimStart('-').StartsWith("cooptest", StringComparison.OrdinalIgnoreCase));
    internal static readonly bool Headless = Environment.GetCommandLineArgs().Any(a => a.TrimStart('-').Equals("headless", StringComparison.OrdinalIgnoreCase));

    static AutoTest() => Session.Joined += (same, host, guest) =>
    {
        joins++; if (!same) badJoins++;
        RimCoopMod.Say($"SNAPSHOT {(same ? "MATCH" : "MISMATCH")}\n  host:  {host}\n  guest: {guest}");
    };

    static double Since(long at) => Stopwatch.GetElapsedTime(at).TotalSeconds;

    /// <summary>How long the whole game was busy with each frame, without the waiting for the next one. Nothing is drawn in games without a window.</summary>
    static readonly List<float> frames = new(), ticking = new();
    /// <summary>-coopsolo: nobody joins, to see what the same game costs without this mod's work.</summary>
    static readonly bool solo = Requested && GenCommandLine.CommandLineArgPassed("coopsolo");

    static double tickMs;
    /// <summary>What the game itself needs for its rules, so that it can be told from what the mod adds.</summary>
    [HarmonyLib.HarmonyPatch(typeof(TickManager), nameof(TickManager.TickManagerUpdate))]
    static class TimeTicks
    {
        static bool Prepare() => Requested;
        [HarmonyLib.HarmonyPriority(HarmonyLib.Priority.First)] static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();
        [HarmonyLib.HarmonyPriority(HarmonyLib.Priority.Last)] static void Postfix(long __state) => tickMs += Stopwatch.GetElapsedTime(__state).TotalMilliseconds;
    }

    /// <summary>-coopwhy: which fields made a thing worth sending again.</summary>
    internal static readonly bool AsksWhy = Requested && GenCommandLine.CommandLineArgPassed("coopwhy");
    static readonly Dictionary<int, Dictionary<string, string>> seenAs = new();
    static readonly Dictionary<string, (int Times, int Alone, long Bytes)> why = new();
    internal static void Why(Thing thing, byte[] xml, string? who = null)
    {
        if (!AsksWhy) return;
        var now = new Dictionary<string, string>();
        void Walk(System.Xml.XmlNode node, string path)
        {
            bool leaf = true; int n = 0;
            foreach (System.Xml.XmlNode child in node.ChildNodes) if (child is System.Xml.XmlElement) { leaf = false; Walk(child, path + "/" + child.Name + (child.Name == "li" ? n++.ToString() : "")); }
            if (leaf) now[path] = node.InnerText;
        }
        var document = new System.Xml.XmlDocument(); document.Load(new MemoryStream(xml)); Walk(document.DocumentElement!, "");
        if (seenAs.TryGetValue(thing.thingIDNumber, out var before))
        {
            var fields = now.Keys.Concat(before.Keys).Distinct().Where(k => now.GetValueOrDefault(k) != before.GetValueOrDefault(k))
                .Select(k => (who ?? (thing is Pawn ? "pawn" : thing is Corpse ? "corpse" : "thing")) + "\t" + k[(k.LastIndexOf('/') + 1)..].TrimEnd("0123456789".ToCharArray()) + "\t" + string.Join("/", k.Split('/').SkipLast(1).TakeLast(2)).Replace("li0", "li")).Distinct().ToList();
            foreach (var field in fields) { var (times, alone, bytes) = why.GetValueOrDefault(field); why[field] = (times + 1, alone + (fields.Count == 1 ? 1 : 0), bytes + xml.Length); }
        }
        seenAs[thing.thingIDNumber] = now;
    }
    static void WriteWhy()
    {
        if (AsksWhy) File.WriteAllLines(Path.Combine(GenFilePaths.SaveDataFolderPath, "why.tsv"), why.OrderByDescending(p => p.Value.Times).Select(p => $"{p.Value.Times}\t{p.Value.Alone}\t{p.Value.Bytes / 1024} KB\t{p.Key}"));
    }
    static string FrameFacts()
    {
        if (frames.Count == 0) return "no frames";
        var sorted = frames.OrderBy(f => f).ToList(); float At(double share) => sorted[Math.Min(sorted.Count - 1, (int)(share * sorted.Count))];
        return $"  frames: {frames.Count}, median {At(0.5):N1} ms, 95% under {At(0.95):N1}, 99% under {At(0.99):N1}, worst {sorted[^1]:N0} (number {frames.IndexOf(sorted[^1]) + 1}), {sorted.Count(f => f > 50)} over 50 ms, {sorted.Count(f => f > 200)} over 200 ms; of that the game's rules: median {ticking.Order().ElementAt(ticking.Count / 2):N1} ms, 95% under {ticking.Order().ElementAt((int)(0.95 * ticking.Count)):N1}, all together {ticking.Sum() / Math.Max(1, frames.Sum()):P0} of the time; " +
            $"memory {Environment.WorkingSet >> 20} MB, of it {GC.GetTotalMemory(false) >> 20} MB objects, clean-ups {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}, paused for them {GC.GetTotalPauseDuration().TotalMilliseconds:N0} ms{Upkeep.Facts}{LateNames.Facts}";
    }

    internal static void Frame()
    {
        // Two windows on one screen: only one of them can have the focus.
        if (Requested) UnityEngine.Application.runInBackground = true;
        if (Shots && over && shootAt != 0)
        {
            if (!shot && Since(shootAt) > 1.5) { shot = true; ScreenshotTaker.TakeNonSteamShot("play"); }
            if (menuShots < 10 && Since(shootAt) > 2.2) { menuShots = 10; Find.WindowStack.Add(new CoopWindow()); }
            if (menuShots == 10 && Since(shootAt) > 3.2) { menuShots = 11; ScreenshotTaker.TakeNonSteamShot("players"); }
            if (Since(shootAt) > 4.5) { shootAt = 0; Root.Shutdown(); }
        }
        if (Shots && audited && !shot && Session.Stage == Stage.HostPlaying && Since(stoppedAt) > 2.3) { shot = true; ScreenshotTaker.TakeNonSteamShot("play"); }
        // Without a window the game runs at hundreds of frames per second, which no player has.
        if (Active && (solo && joinedAt != 0 || Session.Stage is Stage.HostPlaying or Stage.Playing))
        {
            double worked = Stopwatch.GetElapsedTime(lastFrame).TotalMilliseconds, left = 1000.0 / 60 - worked;
            if (joinedAt != 0 && !stopped && lastFrame != 0) { frames.Add((float)worked); ticking.Add((float)tickMs); }
            tickMs = 0;
            if (left > 1) System.Threading.Thread.Sleep((int)left);
            lastFrame = Stopwatch.GetTimestamp();
            // The game stops writing to its log after a thousand lines.
            Log.ResetMessageCount();
        }
        if (over || LongEventHandler.AnyEventNowOrWaiting || !PlayDataLoader.Loaded) return;
        if (!started) { Begin(); return; }
        if (seconds <= 0) return;
        if ((Fuzz.On || GenCommandLine.CommandLineArgPassed("cooprich")) && Session.Stage is Stage.Playing or Stage.HostPlaying && Current.ProgramState == ProgramState.Playing) Integrity.Watch(() => Fuzz.Last);
        // Some mods greet the player with a window that stops the game, and nobody sits here to close it.
        if (Current.ProgramState == ProgramState.Playing && !Fuzz.On) foreach (var news in Find.WindowStack.Windows.Where(w => w.forcePause && Orders.Mods.Contains(w.GetType().Assembly)).ToList()) { RimCoopMod.Say("closed " + news.GetType().Name); news.Close(doCloseSound: false); }
        if (solo)
        {
            if (Since(joinedAt) < seconds) { Find.TickManager.CurTimeSpeed = GenCommandLine.TryGetCommandLineArg("coopspeed", out var kept) ? (TimeSpeed)int.Parse(kept) : TimeSpeed.Superfast; return; }
            stopped = true; int ran = Find.TickManager.TicksGame - startTick;
            Finish(true, $"alone: {ran} ticks in {Since(joinedAt):N0}s, tick {Find.TickManager.MeanTickTime:N2} ms\n{FrameFacts()}"); return;
        }
        if (joinedAt != 0 && Session.LastError != null && GenCommandLine.CommandLineArgPassed("coopexpectquit"))
        {
            bool told = Find.WindowStack.IsOpen<Dialog_MessageBox>();
            if (!told && Since(joinedAt) < seconds + 20) return;
            Finish(told && Current.ProgramState == ProgramState.Entry && Current.Game == null, $"after the host left: {Session.LastError}, state {Current.ProgramState}, player told {told}");
            return;
        }
        // Trying again would not help.
        if (Session.LastError is "RimCoop.WhyMods" or "RimCoop.WhyDefs" or "RimCoop.WhyGame" or "RimCoop.WhyVersion") { ModCheck.WriteNames(Path.Combine(GenFilePaths.SaveDataFolderPath, "defs.txt")); Finish(false, Session.LastError); return; }
        // The host may still be loading its game.
        if (Session.LastError != null && joinedAt == 0 && target != null && Session.Stage == Stage.Off && Since(begun) < 240) { JoinTarget(); return; }
        if (Session.LastError != null) { Finish(false, Session.LastError); return; }
        // The guest leaves when it has compared.
        if (stopped && Session.Stage == Stage.HostWaiting) { Finish(joinedOk, HostFacts + $"; {joins} worlds loaded, {badJoins} of them wrong; {most} guests at once"); return; }
        if (Session.Stage is not (Stage.HostPlaying or Stage.Playing)) return;
        if (Session.Stage == Stage.HostPlaying) most = Math.Max(most, Session.ReadyGuests);
        if (Session.Stage == Stage.Playing && joinedAt != 0 && leaveAfter > 0 && Since(joinedAt) > leaveAfter)
        {
            RimCoopMod.Say("pointers before leaving: " + Pointers.Describe()); Session.Leave(null);
            Finish(true, $"this guest left after {leaveAfter}s as planned"); return;
        }
        if (joinedAt == 0)
        {
            if (Session.Stage == Stage.HostPlaying && Session.ReadyGuests < wantedGuests) return;
            joinedAt = Stopwatch.GetTimestamp(); startTick = Find.TickManager.TicksGame;
            if (Session.Stage == Stage.HostPlaying) Find.TickManager.CurTimeSpeed = GenCommandLine.TryGetCommandLineArg("coopspeed", out var speed) ? (TimeSpeed)int.Parse(speed) : TimeSpeed.Superfast;
            return;
        }
        if (Session.Stage == Stage.Playing && Directed.Area != null) { Directed.Frame(); if (Directed.Finished && !File.Exists(DoneFile("guest"))) File.WriteAllText(DoneFile("guest"), ""); }
        else if (Session.Stage == Stage.Playing && Fuzz.On) Fuzz.Frame(stop: Since(joinedAt) > seconds - 4);
        else if (Session.Stage == Stage.Playing && Session.Me == 1) { Orders.Interface = true; try { GuestScript(Since(joinedAt)); } catch (Exception e) { RimCoopMod.Complain("test script: " + e); } finally { Orders.Interface = false; } }
        else if (Session.Stage == Stage.HostPlaying) HostScript();
    }

    /// <summary>Both games look at the same place, so the pictures can be compared.</summary>
    static Pawn? Star => Find.CurrentMap?.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).FirstOrDefault();

    /// <summary>There is only one mouse on this PC, and in the pictures everybody should have one.</summary>
    static Vector2 Circle()
    {
        var at = Star?.DrawPos ?? Find.CurrentMap.Center.ToVector3Shifted(); float turn = Time.realtimeSinceStartup * 0.6f + Session.Me * 1.7f;
        return new Vector2(at.x + Mathf.Cos(turn) * (4f + Session.Me * 1.5f), at.z + Mathf.Sin(turn) * (3f + Session.Me));
    }

    static int most;
    static readonly int leaveAfter = GenCommandLine.TryGetCommandLineArg("coopleave", out var leave) && int.TryParse(leave, out int after) ? after : 0;
    static long shootAt; static bool shot;
    static int hostStep; static Pawn? loved;
    static string facts = "";
    static string HostFacts => facts;

    static string DoneFile(string side) => Path.GetFullPath(Path.Combine(GenFilePaths.SaveDataFolderPath, "..", side, "done.txt"));

    static string stillFor = "";
    static string StandsStill() => string.Join(", ", new[]
    {
        Find.TickManager.CurTimeSpeed == TimeSpeed.Paused ? "paused" : "", Session.HoldTicks ? "somebody loads" : "",
        string.Join(" ", Session.Guests.Where(g => g.Holds).Select(g => "held by player " + g.Player?.Number)), string.Join(" ", Find.WindowStack.Windows.Where(w => w.forcePause).Select(w => w.GetType().Name)),
    }.Where(s => s != ""));

    static void HostScript()
    {
        double t = Since(joinedAt);
        if (hostStep == 0 && t > 1.5) { hostStep = 1; if (GenCommandLine.CommandLineArgPassed("coopraid")) Raid(); }
        if (loved != null && t > 5) { var dog = loved; loved = null; dog.Kill(null); RimCoopMod.Say($"{dog} died, body kept as {(dog.Corpse?.innerContainer.contentsLookMode)}"); }
        if (Directed.Area != null) Directed.HostFrame(t);
        string still = StandsStill(); if (still != stillFor) { RimCoopMod.Say($"time {(still == "" ? "runs" : "stands still: " + still)} at {t:N1}s, tick {Find.TickManager.TicksGame}"); stillFor = still; }
        // The guest may be through with its list before the time is up.
        if (t < seconds && !(Directed.Area != null && File.Exists(DoneFile("guest")))) return;
        if (GenCommandLine.CommandLineArgPassed("coopquit")) { over = true; RimCoopMod.Say("RESULT PASS host quits in the middle"); Root.Shutdown(); return; }
        if (!stopped)
        {
            stopped = true; stoppedAt = Stopwatch.GetTimestamp();
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            int ticks = Find.TickManager.TicksGame - startTick; int frames = Math.Max(1, Session.SyncFrames);
            RimCoopMod.Say(FrameFacts()); RimCoopMod.Say(Effects.Describe()); WriteWhy();
            RimCoopMod.Say("  parts sent: " + string.Join(", ", PartSync.ByName.OrderByDescending(p => p.Value.Bytes).Take(12).Select(p => $"{p.Key} {p.Value.Count} ({p.Value.Bytes / 1024} KB)")));
            RimCoopMod.Say("  parts sent, by kind: " + string.Join(", ", Net.Kinds.OrderByDescending(p => p.Value.Sent).Take(12).Select(p => $"{p.Key} {p.Value.Count} ({p.Value.Raw / 1024} KB as {p.Value.Sent / 1024} KB)")) + "; slowest parts: " + PartSync.Slowest);
            facts = $"{ticks} ticks in {t:N0}s, tick {Find.TickManager.MeanTickTime:N2} ms, sync {Session.SyncMs / frames:N2} ms per frame (things {Session.ThingMs / frames:N2}, map {Session.MapMs / frames:N2}, zones {Session.ZoneMs / frames:N2}, motion {Session.MotionMs / frames:N2}, effects {Session.EffectMs / frames:N2}; first {Session.SyncFirstMs:N1}, later worst {Session.SyncWorstMs:N1} = {Session.SyncWorst}; over 5 ms {Session.SyncSlow} times) over {frames} frames, {ThingSync.Rounds} full rounds, pawns {(Find.CurrentMap?.mapPawns.AllPawnsSpawnedCount ?? 0)}, " +
                $"sent {(Session.Sent - joinBytes) / 1024} KB = {(Session.Sent - joinBytes) / 1024 / t:N1} KB/s; appeared {ThingSync.Spawns}, gone {ThingSync.Removes}, moved {ThingSync.Moves}, counts {ThingSync.Counts}, growth {ThingSync.Growths}, " +
                $"details {ThingSync.Details} ({ThingSync.DetailBytes / 1024} KB), steps {PawnMotion.Records}, cells {MapSync.Cells}, marks {MapSync.MarkChanges}, orders {RemoteHand.Done} done {RemoteHand.Refused} refused ({OnceOnly.Gone} because their button was gone), {OnceOnly.Dropped} meant by two" +
                "\n  details by def: " + string.Join(", ", ThingSync.DetailsByDef.OrderByDescending(p => p.Value).Take(12).Select(p => $"{p.Key} {p.Value}"));
            return;
        }
        if (audited || Since(stoppedAt) < 0.8) return;
        Look();
        audited = true;
        var sentBefore = PartSync.ByName.ToDictionary(p => p.Key, p => p.Value); long since = Stopwatch.GetTimestamp();
        ThingSync.Exactly = true; Session.SendWorld(everything: true); ThingSync.Exactly = false;
        RimCoopMod.Say($"  parts sent at the end, {Stopwatch.GetElapsedTime(since).TotalMilliseconds:N0} ms: " + string.Join(", ", PartSync.ByName.Select(p => (p.Key, Count: p.Value.Count - sentBefore.GetValueOrDefault(p.Key).Count, Bytes: p.Value.Bytes - sentBefore.GetValueOrDefault(p.Key).Bytes)).Where(p => p.Count > 0).OrderByDescending(p => p.Bytes).Take(12).Select(p => $"{p.Key} {p.Count} ({p.Bytes / 1024} KB)"))); WriteWhy();
        var hash = StateHash.Take(); ulong map = MapSync.Hash(); string zones = ZoneSync.Describe();
        Session.Send(Msg.Audit, w => { hash.Write(w); w.Write(map); w.Write(zones); var warmth = MapSync.Warmth(); w.Write(warmth.Count); foreach (var (cell, degrees) in warmth) { w.Write(cell); w.Write(degrees); } });
        WriteObjects(); WriteRooms(); PartSync.Write(Path.Combine(GenFilePaths.SaveDataFolderPath, "parts.xml")); books = Integrity.Look(); RimCoopMod.Say(books); RimCoopMod.Say(Pointers.Describe());
        RimCoopMod.Say("orders done: " + string.Join(", ", Orders.DoneByName.OrderByDescending(p => p.Value).Select(p => $"{p.Key[(p.Key.LastIndexOf('.') + 1)..]} {p.Value}")));
    }
    /// <summary>On a guest: what made the picture stand still for a moment.</summary>
    internal static void Heard(Msg kind, long size, double ms) { if (Active && ms > 25 && !stopped) RimCoopMod.Say($"slow: {kind}{(kind == Msg.Parts ? " " + PartSync.LastApplied : "")} of {size / 1024} KB took {ms:N0} ms" + (joinedAt != 0 ? $", {Since(joinedAt):N1}s after joining" : "") + $"; {GC.GetTotalPauseDuration().TotalMilliseconds:N0} ms of clean-ups so far"); }
    static long joinBytes;
    internal static void JoinSent(long bytes) { joinBytes = bytes; Net.Kinds.Clear(); }

    /// <summary>Awkward cases that a random map only sometimes has.</summary>
    internal static void BeforeSnapshot()
    {
        if (Find.CurrentMap is not { } map) return;
        var rock = map.listerThings.AllThings.Find(t => t.def.building?.isNaturalRock ?? false);
        if (rock == null) return;
        var stuck = PawnGenerator.GeneratePawn(PawnKindDef.Named("Rat")); GenSpawn.Spawn(stuck, rock.Position, map, WipeMode.Vanish);
        RimCoopMod.Say($"{stuck} stuck in {rock}: rock still there {rock.Spawned}, same cell {stuck.Position == rock.Position}");
    }

    static void Raid()
    {
        var map = Find.CurrentMap; var parms = StorytellerUtility.DefaultParmsNow(IncidentCategoryDefOf.ThreatBig, map);
        parms.points = 700; parms.forced = true; parms.faction = Find.FactionManager.RandomEnemyFaction(minTechLevel: TechLevel.Industrial);
        parms.raidStrategy = RaidStrategyDefOf.ImmediateAttack; parms.raidArrivalMode = PawnsArrivalModeDefOf.CenterDrop;
        // Something that carries a pawn through the air.
        var bird = PawnGenerator.GeneratePawn(PawnKindDef.Named("Crow"));
        GenSpawn.Spawn(SkyfallerMaker.MakeSkyfaller(ThingDef.Named("FlyerLeaving"), bird), CellFinder.RandomClosewalkCellNear(map.Center, map, 8), map);
        // An animal that somebody loves dies.
        var owner = map.mapPawns.FreeColonistsSpawned[0]; var dog = PawnGenerator.GeneratePawn(PawnKindDef.Named("YorkshireTerrier"), Faction.OfPlayer);
        GenSpawn.Spawn(dog, CellFinder.RandomClosewalkCellNear(owner.Position, map, 4), map);
        owner.relations.AddDirectRelation(PawnRelationDefOf.Bond, dog); loved = dog;
        RimCoopMod.Say("raid started: " + IncidentDefOf.RaidEnemy.Worker.TryExecute(parms));
    }

    /// <summary>How the map is divided into rooms, one line per room.</summary>
    static void WriteRooms()
    {
        foreach (var map in Find.Maps) map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
        WriteRooms("rooms.tsv");
        // Worked out from nothing: shows which side was out of date when the two lists differ.
        foreach (var map in Find.Maps) map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        WriteRooms("rooms-fresh.tsv");
    }

    static void WriteRooms(string file)
    {
        File.WriteAllLines(Path.Combine(GenFilePaths.SaveDataFolderPath, file), Find.Maps.SelectMany(map => map.regionGrid.AllRooms.Select(room =>
        {
            var cells = room.Cells.Select(c => map.cellIndices.CellToIndex(c)).ToList(); int first = cells.Count == 0 ? -1 : cells.Min();
            string on = first < 0 ? "" : string.Join(",", map.cellIndices.IndexToCell(first).GetThingList(map).Where(t => t is Building).Select(t => t.ToString()));
            return $"{map.uniqueID}\t{first}\t{(first < 0 ? "" : map.cellIndices.IndexToCell(first).ToString())}\tcells {cells.Count}\tregions {room.Regions.Count}\tdoor {room.IsDoorway}\tedge {room.TouchesMapEdge}\t{on}";
        })).OrderBy(line => line, StringComparer.Ordinal));
    }

    /// <summary>Every object in saved form, for tools/compare.py.</summary>
    static void WriteObjects() => File.WriteAllBytes(Path.Combine(GenFilePaths.SaveDataFolderPath, "end.xml"),
        Fragment.Save(Find.Maps.SelectMany(m => m.listerThings.AllThings).Where(t => ThingSync.Tracked(t) && !(t.def.building?.isNaturalRock ?? false)).ToArray()));

    /// <summary>A colony much larger than the usual one, to see what a host has to compute.</summary>
    static void Crowd(int count)
    {
        var map = Find.CurrentMap;
        for (int i = 0; i < count; i++)
        {
            var pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer));
            GenSpawn.Spawn(pawn, CellFinder.RandomClosewalkCellNear(map.Center, map, 25), map);
        }
    }

    // ---- guest

    static Pawn? soldier; static IntVec3 goal; static int wantedMarks; static string orderGiven = "none";
    static IntVec3 site; static bool paused, resumed;

    static void GuestScript(double t)
    {
        var map = Find.CurrentMap;
        if (step == 0 && t > 1)
        {
            step = 1; soldier = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => !p.Downed);
            if (soldier != null) { Intents.Ask(Act.Look, w => w.Write(soldier.thingIDNumber)); soldier.drafter.Drafted = true; }
        }
        if (step == 1 && t > 2)
        {
            step = 2;
            var from = soldier?.Position ?? map.Center;
            goal = GenRadial.RadialCellsAround(from, 14, true).FirstOrDefault(c => c.InBounds(map) && !c.InHorDistOf(from, 7) && c.Standable(map) && !c.Fogged(map) && map.reachability.CanReach(from, c, Verse.AI.PathEndMode.OnCell, TraverseMode.NoPassClosedDoors));
            if (soldier != null) FloatMenuOptionProvider_DraftedMove.PawnGotoAction(goal, soldier, goal);
            var mine = new Designator_Mine();
            var cells = map.AllCells.Where(c => !c.Fogged(map) && mine.CanDesignateCell(c).Accepted).OrderBy(c => c.DistanceToSquared(from)).Take(12).ToList();
            wantedMarks = cells.Count;
            if (cells.Count > 0) mine.DesignateMultiCell(cells);
            var wall = new Designator_Build(ThingDefOf.Wall); wall.SetStuffDef(ThingDefOf.WoodLog);
            site = GenRadial.RadialCellsAround(map.Center, 40, true).FirstOrDefault(c => wall.CanDesignateCell(c).Accepted);
            wall.DesignateMultiCell(new[] { site });
            var stock = new Designator_ZoneAddStockpile_Resources();
            stock.DesignateMultiCell(CellRect.CenteredOn(from, 6).Cells.Where(c => stock.CanDesignateCell(c).Accepted).ToList());
        }
        // The guest stops time and lets it go on again.
        if (step == 3 && t > 5) { step = 4; Find.TickManager.TogglePaused(); }
        if (step == 4 && t > 6) { step = 5; paused = ReplicaClock.Rate == 0f && !Find.TickManager.ForcePaused; Find.TickManager.TogglePaused(); }
        if (step == 5 && t > 7) { step = 6; resumed = ReplicaClock.Rate > 0f; }
        if (step == 2 && t > 3)
        {
            step = 3;
            foreach (var worker in map.mapPawns.FreeColonistsSpawned.Where(p => p != soldier && !p.Downed).ToList())
            {
                foreach (var thing in map.listerThings.AllThings.Where(x => x.def.EverHaulable || x is Plant).OrderBy(x => x.Position.DistanceToSquared(worker.Position)).Take(40).ToList())
                {
                    var options = FloatMenuMakerMap.GetOptions(new List<Pawn> { worker }, thing.DrawPos, out _);
                    if (options.Find(o => !o.Disabled && o.action != null && !o.isGoto && !o.Label.EndsWith("...")) is not { } option) continue;
                    orderGiven = $"{worker.LabelShort}: {option.Label}";
                    option.Chosen(true, null);
                    return;
                }
            }
        }
    }

    internal static void Compare(BinaryReader r)
    {
        var host = StateHash.Read(r); ulong mapHash = r.ReadUInt64(); string zones = r.ReadString();
        var warmth = new Dictionary<int, float>(); for (int n = r.ReadInt32(); n > 0; n--) warmth[r.ReadInt32()] = r.ReadSingle();
        var mine = StateHash.Take(); var map = Find.CurrentMap;
        var here = MapSync.Warmth(); float coldest = 0;
        foreach (var (cell, degrees) in here) if (warmth.TryGetValue(cell, out float there)) coldest = Math.Max(coldest, Math.Abs(there - degrees));
        bool warm = warmth.Count == here.Count && here.Keys.All(warmth.ContainsKey) && coldest < 0.3f;
        WriteObjects(); WriteRooms(); PartSync.Write(Path.Combine(GenFilePaths.SaveDataFolderPath, "parts.xml"));
        RimCoopMod.Say(Effects.Describe()); books = Integrity.Look(); RimCoopMod.Say(books); RimCoopMod.Say(Pointers.Describe() + "; players " + string.Join(", ", Session.Players.Select(p => $"{p.Number} {p.Name}")));
        if (Fuzz.On) RimCoopMod.Say(Fuzz.Report());
        if (Directed.Area != null) RimCoopMod.Say(Directed.Report());
        bool things = host.SameThings(mine), pawns = host.PawnHash == mine.PawnHash, cells = mapHash == MapSync.Hash(), zoned = zones == ZoneSync.Describe();
        double t = Since(joinedAt); int frames = Math.Max(1, Session.SyncFrames);
        var text = new StringBuilder();
        text.AppendLine($"guest after {t:N0}s: things {(things ? "SAME" : "DIFFERENT")}, pawn places {(pawns ? "SAME" : "DIFFERENT")}, cells and marks {(cells ? "SAME" : "DIFFERENT")}, zones {(zoned ? "SAME" : "DIFFERENT")}, {here.Count - 1} rooms {(warm ? "SAME" : "DIFFERENT, host has " + (warmth.Count - 1))}, temperature within {coldest:N2}");
        text.AppendLine($"  host:  {host}\n  guest: {mine}");
        if (map != null) text.AppendLine($"  orders: drafted {soldier?.Drafted}, at goal {soldier?.Position == goal} ({soldier?.Position} of {goal}), wall planned {site.GetThingList(map).Any(x => x.def.IsBlueprint || x.def.IsFrame || x.def == ThingDefOf.Wall)}, " +
            $"mine marks {map.designationManager.AllDesignations.Count(d => d.def == DesignationDefOf.Mine)} of {wantedMarks}, zones {map.zoneManager.AllZones.Count}, work order '{orderGiven}', guest paused {paused} and resumed {resumed}");
        text.AppendLine(FrameFacts());
        text.Append($"  applying took {Session.ApplyMs / frames:N2} ms per update (worst {Session.ApplyWorstMs:N1}), got {Session.Got / 1024} KB, failures {ThingSync.Failures}, reused {Fragment.Reused}, created {Fragment.Created}, blocked ticks {SingleTickGate.Blocked}");
        StateHash.Dump(Path.Combine(GenFilePaths.SaveDataFolderPath, "end.tsv"));
        Finish(things && pawns && cells && zoned && warm && (Fuzz.On || Directed.Area != null || Session.Me != 1 || paused && resumed) && ThingSync.Failures == 0, text.ToString());
    }

    static string books = "";
    static string? target; static long begun, opened; static int menuShots;
    static readonly bool Shots = GenCommandLine.CommandLineArgPassed("coopshots");

    /// <summary>Pictures of the menu with its new entry and of the co-op window. True when both are taken.</summary>
    static bool MenuShown(MainButtonDef? tab)
    {
        if (menuShots > 0 && Since(opened) < 1) return false;
        opened = Stopwatch.GetTimestamp();
        switch (menuShots++)
        {
            case 0: Prefs.VolumeMaster = 0f; if (tab != null) Find.MainTabsRoot.SetCurrentTab(tab, playSound: false); return false;
            case 1: ScreenshotTaker.TakeNonSteamShot("menu"); return false;
            case 2: if (tab != null) Find.MainTabsRoot.EscapeCurrentTab(playSound: false); Find.WindowStack.Add(new CoopWindow()); return false;
            case 3: ScreenshotTaker.TakeNonSteamShot("window"); return false;
            default: Find.WindowStack.TryRemove(typeof(CoopWindow)); return true;
        }
    }

    static void Look()
    {
        if (!Shots || Star is not { } pawn) return;
        Find.WindowStack.TryRemove(typeof(CoopWindow)); Find.LetterStack.letters.Clear();
        Find.CameraDriver.SetRootPosAndSize(pawn.Position.ToVector3Shifted(), 18f);
    }

    static void JoinTarget() { int colon = target!.LastIndexOf(':'); Session.Join(target[..colon], int.Parse(target[(colon + 1)..])); }

    static void Begin()
    {
        if (GenCommandLine.TryGetCommandLineArg("cooptest", out var text)) int.TryParse(text, out seconds);
        if (GenCommandLine.TryGetCommandLineArg("coophost", out var port))
        {
            if (Current.ProgramState == ProgramState.Entry && !loading && GenCommandLine.TryGetCommandLineArg("coopsave", out var save)) { loading = true; begun = Stopwatch.GetTimestamp(); GameDataSaveLoader.LoadGame(save); }
            if (Current.ProgramState != ProgramState.Playing) return;
            if (loading) RimCoopMod.Say($"the save was loaded in {Since(begun):N1}s: {Find.Maps.Count} maps, {Find.Maps.Sum(m => m.listerThings.AllThings.Count)} things, {Find.Maps.Sum(m => m.mapPawns.AllPawnsSpawnedCount)} pawns on them, {Find.WorldPawns.AllPawnsAliveOrDead.Count} elsewhere");
            if (Shots && !MenuShown(MainButtonDefOf.Menu)) return;
            started = true;
            Prefs.AutomaticPauseMode = AutomaticPauseMode.Never;
            if (Shots) { Prefs.VolumeMaster = 0f; Pointers.Pretend = Circle; }
            if (solo) { joinedAt = Stopwatch.GetTimestamp(); startTick = Find.TickManager.TicksGame; Find.TickManager.CurTimeSpeed = GenCommandLine.TryGetCommandLineArg("coopspeed", out var pace) ? (TimeSpeed)int.Parse(pace) : TimeSpeed.Superfast; return; }
            if (GenCommandLine.TryGetCommandLineArg("coopcrowd", out var crowd)) Crowd(int.Parse(crowd));
            if (GenCommandLine.CommandLineArgPassed("cooprich")) Testbed.Build();
            if (Directed.Area != null) Directed.Prepare();
            ModCheck.WriteNames(Path.Combine(GenFilePaths.SaveDataFolderPath, "defs.txt"));
            Session.Host(int.Parse(port));
        }
        else if (GenCommandLine.TryGetCommandLineArg("coopjoin", out target))
        {
            if (Shots && !Fuzz.On) Pointers.Pretend = Circle;
            if (Shots && !MenuShown(null)) return;
            started = true; begun = Stopwatch.GetTimestamp(); File.Delete(DoneFile("guest"));
            JoinTarget();
        }
        else over = true;
    }

    static void Finish(bool pass, string facts)
    {
        over = true; if (Integrity.Bad) pass = false;
        // The last lines of the log can be lost when the game ends.
        File.WriteAllText(Path.Combine(GenFilePaths.SaveDataFolderPath, "result.txt"), $"RESULT {(pass ? "PASS" : "FAIL")} {facts}\n{books}\n{(Fuzz.On && Session.IsReplica ? Fuzz.Report() : Directed.Area != null && Session.IsReplica ? Directed.Report() : "")}\n");
        bool refused = Find.WindowStack.WindowOfType<DifferentModsWindow>() != null; if (refused) menuShots = 11;
        if (Shots && (refused || Session.Stage == Stage.Playing)) { if (!refused) Look(); shootAt = Stopwatch.GetTimestamp(); RimCoopMod.Say($"RESULT {(pass ? "PASS" : "FAIL")} {facts}"); return; }
        if (audited) StateHash.Dump(Path.Combine(GenFilePaths.SaveDataFolderPath, "end.tsv"));
        RimCoopMod.Say($"RESULT {(pass ? "PASS" : "FAIL")} {facts}");
        Root.Shutdown();
    }
}
