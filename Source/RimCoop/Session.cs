using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using LiteNetLib;
using RimWorld;
using Verse;

namespace RimCoop;

/// <summary>The host plays from the moment in which the first guest gets the world.</summary>
internal enum Stage { Off, HostWaiting, HostPlaying, Joining, Loading, Playing }

/// <summary>One game with one host and several guests: who we are, how far joining has got, and what runs each frame.</summary>
internal static class Session
{
    const string JoinSave = "rimcoop-join";
    const int ClockEveryMs = 100;

    static Net? net;
    static byte[]? arrived;
    /// <summary>On a guest: a world is on its way, and the slices of it that have come. Those may be faster than the message that announces them.</summary>
    static bool coming; static int comingFrom, comingSize, comingCount; static byte[]?[] slices = Array.Empty<byte[]?>();
    internal static float Progress => slices.Length == 0 ? 0f : (float)comingCount / slices.Length;
    /// <summary>On the host: worlds that are still being packed, apart from the game.</summary>
    static readonly List<(System.Threading.Tasks.Task<byte[]> Packed, int Size, int Generation, List<Guest> To, long Since)> leaving = new();
    /// <summary>When this guest began to join, and when the last world had come.</summary>
    static long joiningAt, arrivedAt;
    static bool goToMenu;
    static string? endedBecause;
    static long lastClock;
    static float lastRate;
    internal static Stage Stage { get; private set; }
    internal static string? LastError { get; private set; }
    internal static long Sent => net?.BytesSent ?? 0;
    internal static long Got => net?.BytesReceived ?? 0;

    /// <summary>This game shows the host's world and must not simulate.</summary>
    internal static bool IsReplica => Stage is Stage.Loading or Stage.Playing || abandoned;
    /// <summary>The session is over but its world is still open. It must not start to run until it is closed.</summary>
    static bool abandoned;
    /// <summary>
    /// The host stands still while everybody loads again because a map has come or gone: nobody should miss the start of a fight.
    /// When somebody joins, the others play on, and the new one catches up after loading.
    /// </summary>
    internal static bool HoldTicks => Stage == Stage.HostPlaying && (holding || MapsChanged && !GameDataSaveLoader.SavingIsTemporarilyDisabled);
    static bool holding;
    static bool GameReady => Current.ProgramState == ProgramState.Playing && Current.Game != null && !LongEventHandler.AnyEventNowOrWaiting;

    /// <summary>Both games must agree on this, or a save from one does not mean the same in the other.</summary>
    static string Fingerprint { get { Orders.FinishMods(); return VersionControl.CurrentVersionStringWithRev + "|" + Orders.ListHash.ToString("x8") + "|" + ModCheck.AllDefs.ToString("x8"); } }

    internal static event Action<bool, StateHash, StateHash>? Joined;

    /// <summary>What looking for changes costs the host, in milliseconds per frame.</summary>
    static int collections;
    internal static double SyncMs, SyncFirstMs, ThingMs, MapMs, ZoneMs, PartMs, MotionMs, EffectMs, SyncWorstMs, ApplyMs, ApplyWorstMs;
    internal static int SyncFrames, SyncSlow;
    internal static string SyncWorst = "";

    // ---- who is here

    /// <summary>Everybody in the game, the host first.</summary>
    internal static IReadOnlyList<Player> Players => players;
    static List<Player> players = new();
    /// <summary>This player's own number.</summary>
    internal static byte Me { get; private set; }

    /// <summary>On the host: everybody who is connected, also those who are not in the game yet.</summary>
    static readonly List<Guest> guests = new();
    internal static IEnumerable<Guest> Guests => guests;
    /// <summary>Somebody has the world, and hears of everything that changes.</summary>
    internal static bool HasListeners => net is { Listeners.Count: > 0 };
    internal static int ReadyGuests => guests.Count(g => g.Ready);
    internal static bool IsHere(Guest guest) => guest.HasWorld && guests.Contains(guest);
    /// <summary>A guest has a window open that stops time.</summary>
    internal static bool GuestHolds { get { foreach (var guest in guests) if (guest.Holds) return true; return false; } }
    /// <summary>A guest has this pawn selected.</summary>
    internal static bool IsLookedAt(int id) { foreach (var guest in guests) if (guest.Focus == id) return true; return false; }

    /// <summary>From the host to everybody, from a guest to the host.</summary>
    internal static void Send(Msg kind, Action<BinaryWriter> write) => net?.Send(kind, write);
    /// <param name="to">Null for everybody.</param>
    internal static void SendTo(Guest? to, Msg kind, Action<BinaryWriter> write) { if (to == null) net?.Send(kind, write); else net?.SendTo(new[] { to.Peer }, kind, write); }
    internal static void SendLoose(Msg kind, Action<BinaryWriter> write) => net?.SendLoose(net.Listeners, kind, write);

    /// <summary>The maps the guests have. When one comes or goes, they load the whole game again: a map is most of it anyway.</summary>
    static readonly HashSet<int> mapsSent = new();
    static bool MapsChanged => Find.Maps.Count != mapsSent.Count || Find.Maps.Exists(m => !mapsSent.Contains(m.uniqueID));
    /// <summary>Counts how often all guests had to load again. Motion travels apart from the rest and could be about the world before or after.</summary>
    internal static int Generation { get; private set; }

    internal static void Host(int port)
    {
        if (!GameReady) throw new InvalidOperationException("Start or load a game first");
        if (TutorSystem.TutorialMode) throw new InvalidOperationException("RimCoop.NotInTutorial".Translate());
        Leave(null);
        net = Net.Host(port);
        Wire(net);
        net.Connected += peer => guests.Add(new Guest(peer));
        net.Disconnected += (peer, why) => { if (guests.Find(g => g.Peer == peer) is { } guest) GoneAway(guest, why); };
        Me = 0; players = new() { new Player(0, Player.Free(Player.OwnName, 0, Array.Empty<Player>())) };
        Stage = Stage.HostWaiting; Upkeep.Arm(); DefParts.Prepare();
        UnityEngine.Application.runInBackground = true;
        RimCoopMod.Say($"hosting on UDP {port}");
    }

    static void GoneAway(Guest guest, string why)
    {
        RimCoopMod.Say($"{guest} left: {why}");
        guests.Remove(guest);
        if (guest.Player is { } player) { players = players.Where(p => p != player).ToList(); Pointers.Forget(player.Number); TellPlayers(); }
        if (late.Count > 0) { var others = late.Where(o => o.Guest != guest).ToList(); late.Clear(); others.ForEach(late.Enqueue); }
        if (guest.Welcomed && Current.Game != null)
        {
            Messages.Message("RimCoop.PlayerLeft".Translate(guest.Player!.Name), MessageTypeDefOf.NeutralEvent, historical: false);
            Screens.Tell(null, "NoticeOf", "RimCoop.PlayerLeft", guest.Player.Name);
        }
        if (Stage != Stage.HostPlaying || guests.Exists(g => g.HasWorld)) return;
        Stage = Stage.HostWaiting;
        EndSync();
    }

    static void TellPlayers()
    {
        foreach (var guest in guests) if (guest.Player != null) SendTo(guest, Msg.Players, w =>
        {
            w.Write(guest.Player.Number); w.Write((byte)players.Count);
            foreach (var player in players) { w.Write(player.Number); w.Write(player.Name); }
        });
    }

    internal static void Join(string address, int port)
    {
        Leave(null); LastError = null;
        net = Net.Join(address, port);
        Wire(net);
        net.Connected += _ => net?.Send(Msg.Hello, w => { w.Write(Net.Protocol); w.Write(Fingerprint); w.Write(Player.OwnName); ModCheck.Write(w); });
        net.Disconnected += (_, why) => Leave(why == "RemoteConnectionClose" ? "RimCoop.WhyHostLeft" : "RimCoop.WhyLost");
        Stage = Stage.Joining; joiningAt = Stopwatch.GetTimestamp();
        // The game stops when another window is in front, unless the player has set it otherwise, and then it would never finish joining.
        UnityEngine.Application.runInBackground = true;
        RimCoopMod.Say($"joining {address}:{port}");
    }

    /// <param name="why">A translation key when the player should be told, null when they ended it themselves.</param>
    /// <param name="toMenu">A replica cannot go on by itself: half of what a running game needs was never sent.</param>
    internal static void Leave(string? why, bool toMenu = true)
    {
        if (IsReplica) { abandoned = true; goToMenu |= toMenu; }
        if (why != null && Stage != Stage.Off) endedBecause = why;
        net?.Dispose(); net = null; arrived = null; coming = false; slices = Array.Empty<byte[]?>(); comingFrom = comingCount = 0; leaving.Clear(); early.Clear(); guests.Clear(); players = new(); Me = 0; Generation = 0; Pointers.Reset();
        EndSync(); Known.Clear(); view = null; StackLimits.PutBack(); Upkeep.Reset();
        SyncMs = ThingMs = MapMs = ZoneMs = PartMs = MotionMs = EffectMs = SyncFirstMs = SyncWorstMs = ApplyMs = ApplyWorstMs = 0; SyncFrames = SyncSlow = 0;
        if (why != null) { LastError = why; RimCoopMod.Say("session ended, " + why); }
        // What the player has chosen counts again.
        if (Stage != Stage.Off) UnityEngine.Application.runInBackground = Prefs.RunInBackground || AutoTest.Requested;
        Stage = Stage.Off;
    }

    static void EndSync()
    {
        ThingSync.End(); MapSync.End(); ZoneSync.End(); PartSync.End(); Refresh.End(); PawnMotion.Reset(); Effects.End(); Screens.Reset(); SharedDialogs.Reset(); RemoteOpen.Reset(); Specials.Reset(); PlacesPromised.Reset(); OnceOnly.Reset(); Conditions.Reset(); LateNames.Forget();
        late.Clear(); mapsSent.Clear(); holding = false; settledAt = 0;
    }

    /// <summary>The player has loaded a game of their own: it is not a copy of anything.</summary>
    internal static void Forget() { abandoned = false; goToMenu = false; Orders.Disarm(); }

    static void Wire(Net on) => on.Received += (peer, kind, body) =>
    {
        // Messages that arrived together with the one that ended the session.
        if (net != on) return;
        if (on.IsHost)
        {
            if (guests.Find(g => g.Peer == peer) is not { RefusedAt: 0 } guest) return;
            try { HandleGuest(guest, kind, body); }
            // Whatever is wrong with one of them, the others play on.
            catch (Exception e) { RimCoopMod.Complain($"message {kind} of {guest} failed: {e}"); Refuse(guest, "RimCoop.WhyError"); }
            return;
        }
        long since = Stopwatch.GetTimestamp(); long size = body.BaseStream.Length;
        try { Handle(kind, body); AutoTest.Heard(kind, size, Stopwatch.GetElapsedTime(since).TotalMilliseconds); }
        catch (Exception e)
        {
            RimCoopMod.Complain($"message {kind} failed: {e}");
            Leave("RimCoop.WhyError");
        }
    };

    static void Refuse(Guest guest, string why, Action<BinaryWriter>? more = null)
    {
        SendTo(guest, Msg.Refuse, w => { w.Write(why); more?.Invoke(w); });
        guest.RefusedAt = Stopwatch.GetTimestamp(); guest.Holds = false; guest.Wants = false;
    }

    internal static void Frame()
    {
        try
        {
            if (abandoned && Current.Game == null && !LongEventHandler.AnyEventNowOrWaiting) { abandoned = false; Orders.Disarm(); }
            if ((goToMenu || endedBecause != null) && !LongEventHandler.AnyEventNowOrWaiting) TellTheEnd();
            // The way out that does not go through the main menu's own button.
            if (Stage is Stage.HostWaiting or Stage.HostPlaying or Stage.Playing && Current.ProgramState == ProgramState.Entry) Leave(null, toMenu: false);
            if (Stage == Stage.Playing && GameReady) { Commands.AfterDrawing(); Orders.Flush(over: true); Intents.Hold(); }
            long start = Stopwatch.GetTimestamp(); long before = Got;
            Listen();
            if (Stage == Stage.Playing) { ThingSync.SendStrangersAway(); Screens.Show(); Screens.SelectWanted(); if (GameReady) Sounds.Frame(); }
            if (Stage is Stage.Playing or Stage.HostPlaying && GameReady) { Specials.Frame(); Marks.Frame(); }
            // Any of them can start something that takes the game a while, like a new map, and the next has to wait for that.
            while (late.Count > 0 && Stage == Stage.HostPlaying && GameReady)
            {
                var (guest, number, order) = late.Dequeue(); if (guest.RefusedAt != 0) continue;
                try { TakeOrder(guest, number, new BinaryReader(new MemoryStream(order, writable: false))); }
                catch (Exception e) { RimCoopMod.Complain($"a late order of {guest} failed: {e}"); Refuse(guest, "RimCoop.WhyError"); }
            }
            if (Stage == Stage.Playing && Got > before) { double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds; ApplyMs += ms; ApplyWorstMs = Math.Max(ApplyWorstMs, ms); SyncFrames++; }
            switch (Stage)
            {
                case Stage.HostWaiting or Stage.HostPlaying: HostFrame(); break;
                case Stage.Playing when arrived != null && !LongEventHandler.AnyEventNowOrWaiting: LoadSnapshot(); break;
                case Stage.Joining when arrived != null && !LongEventHandler.AnyEventNowOrWaiting: LoadSnapshot(); break;
                case Stage.Loading when GameReady: FinishJoin(); break;
            }
            if (Stage is Stage.Playing or Stage.HostPlaying) Pointers.Frame();
            AutoTest.Frame();
        }
        catch (Exception e) { RimCoopMod.Complain("frame failed: " + e); Leave("RimCoop.WhyError"); }
    }

    static double Since(long then) => Stopwatch.GetElapsedTime(then).TotalSeconds;
    /// <summary>When a guest's click was carried out that the guest saw at once, and when time was stopped for a new map.</summary>
    static long settledAt, heldAt;

    static void HostFrame()
    {
        // Those who were told to go, and those who never say who they are.
        foreach (var guest in guests) if (guest.RefusedAt != 0 && Since(guest.RefusedAt) > 3 || guest.Player == null && Since(guest.CameAt) > 10) { net!.Drop(guest.Peer); break; }
        // Until the game can be saved, everybody goes on with the maps they have, and who wants to join has to wait.
        if (GameReady && !GameDataSaveLoader.SavingIsTemporarilyDisabled)
        {
            if (Stage == Stage.HostPlaying && MapsChanged) { heldAt = Stopwatch.GetTimestamp(); holding = true; foreach (var guest in guests) guest.Wants |= guest.HasWorld && guest.RefusedAt == 0; }
            // Somebody is changing a number by one click after the other, and the world as it is now would put an older one back. It never takes long.
            bool calm = Stage != Stage.HostPlaying || MapsChanged || Since(settledAt) > 0.5 || guests.Exists(g => g.Wants && Since(g.WantsAt) > 3);
            if (calm && guests.Exists(g => g.Wants)) SendSnapshot();
        }
        SendPacked();
        if (Stage != Stage.HostPlaying) return;
        // For those who were playing already. Whoever is only coming catches up, and so does somebody whose game takes far too long.
        if (holding && !MapsChanged && (Since(heldAt) > 90 || !guests.Exists(g => g.HasWorld && g.Welcomed && !g.Ready))) holding = false;
        SendClock();
        if (GameReady && Stage == Stage.HostPlaying) { SharedDialogs.Frame(); SendWorld(); Screens.Flush(); }
    }

    /// <summary>Takes in what the other player sent. What that sets off here is not something the player asked for.</summary>
    internal static void Listen()
    {
        bool before = Orders.Applying; Orders.Applying = true;
        try { net?.Poll(); Fragment.FinishLater(); if (Stage == Stage.Playing && GameReady && !LongEventHandler.AnyEventNowOrWaiting) { Upkeep.Frame(); LateNames.Frame(net!); } } finally { Orders.Applying = before; }
    }

    static void TellTheEnd()
    {
        if (goToMenu) { goToMenu = false; if (Current.Game != null) { GenScene.GoToMainMenu(); return; } }
        if (endedBecause == null) return;
        string why = endedBecause; endedBecause = null;
        Find.WindowStack.Add(new Dialog_MessageBox("RimCoop.Ended".Translate(why.CanTranslate() ? why.Translate().ToString() : why)));
    }

    static byte[] Rest(BinaryReader body) => body.ReadBytes((int)(body.BaseStream.Length - body.BaseStream.Position));

    /// <summary>On the host: what one of the guests has sent.</summary>
    static void HandleGuest(Guest guest, Msg kind, BinaryReader body)
    {
        switch (kind)
        {
            case Msg.Hello when guest.Player == null:
                int protocol = body.ReadInt32(); string theirs = body.ReadString(), name = protocol == Net.Protocol ? body.ReadString() : "";
                bool sameMods = protocol != Net.Protocol || ModCheck.Same(ModCheck.Own, ModCheck.Read(body));
                string? refuse = protocol != Net.Protocol ? "RimCoop.WhyVersion" : theirs.Split('|')[0] != Fingerprint.Split('|')[0] ? "RimCoop.WhyGame" : !sameMods ? "RimCoop.WhyMods" : theirs != Fingerprint ? "RimCoop.WhyDefs" : players.Count >= Net.MaxPlayers ? "RimCoop.WhyFull" : null;
                if (refuse != null) { Refuse(guest, refuse, refuse == "RimCoop.WhyMods" ? ModCheck.Write : null); RimCoopMod.Say($"refused a guest: {refuse}\n  host:  {Fingerprint}\n  guest: {theirs}"); return; }
                byte free = 1; while (players.Exists(p => p.Number == free)) free++;
                guest.Player = new Player(free, Player.Free(name, free, players));
                players = players.Append(guest.Player).OrderBy(p => p.Number).ToList(); TellPlayers();
                guest.Wants = true; guest.WantsAt = Stopwatch.GetTimestamp();
                break;
            case Msg.Ready when guest.HasWorld && body.ReadUInt16() == guest.Generation:
                var loaded = StateHash.Read(body);
                guest.Ready = true; PartSync.Again();
                if (!guest.Welcomed)
                {
                    guest.Welcomed = true; Messages.Message("RimCoop.PlayerJoined".Translate(guest.Player!.Name), MessageTypeDefOf.PositiveEvent, historical: false);
                    foreach (var other in guests) if (other != guest && other.Welcomed) Screens.Tell(other, "NoticeOf", "RimCoop.PlayerJoined", guest.Player.Name);
                }
                Joined?.Invoke(guest.Sent.SameWorld(loaded), guest.Sent, loaded);
                break;
            case Msg.Intent when guest.HasWorld:
                int number = body.ReadInt32();
                // While the game is being saved or loads a map, nothing can be done in it. It will be in a moment.
                if (Stage == Stage.HostPlaying && (!GameReady || late.Count > 0))
                {
                    var order = Rest(body);
                    if (guest.Ready && order.Length > 1 && order[0] == (byte)Act.Hold) guest.Holds = order[1] != 0;
                    late.Enqueue((guest, number, order));
                }
                else TakeOrder(guest, number, body);
                break;
            case Msg.Pointer when guest.Player != null && Stage == Stage.HostPlaying: Pointers.HearOne(guest.Player.Number, body); break;
            case Msg.Again when guest.HasWorld && Stage == Stage.HostPlaying: LateNames.Hear(body); break;
        }
    }

    /// <summary>On a guest: what the host has sent.</summary>
    static void Handle(Msg kind, BinaryReader body)
    {
        switch (kind)
        {
            case Msg.Refuse:
                string why = body.ReadString(); var others = why == "RimCoop.WhyMods" ? ModCheck.Read(body) : null;
                Leave(why); if (others != null) { endedBecause = null; Find.WindowStack.Add(new DifferentModsWindow(others)); }
                break;
            case Msg.Players:
                Me = body.ReadByte(); var all = new List<Player>(); for (int n = body.ReadByte(); n > 0; n--) all.Add(new Player(body.ReadByte(), body.ReadString()));
                players = all;
                break;
            case Msg.Pointers: if (Stage == Stage.Playing) Pointers.HearAll(body); break;
            case Msg.Snapshot:
                Generation = body.ReadUInt16(); StackLimits.Take(body); coming = true; early.RemoveAll(e => e.Generation < Generation);
                PutTogether();
                break;
            case Msg.WorldPart:
                int from = body.ReadUInt16(), size = body.ReadInt32(), count = body.ReadUInt16(), at = body.ReadUInt16();
                // Of a world that another has replaced meanwhile.
                if (from < Generation || from < comingFrom) break;
                if (from != comingFrom || slices.Length == 0) { comingFrom = from; comingSize = size; comingCount = 0; slices = new byte[]?[count]; }
                if (size != comingSize || count != slices.Length || at >= count || slices[at] != null) throw new InvalidDataException("The world came in pieces that do not fit together");
                slices[at] = Rest(body); comingCount++;
                PutTogether();
                break;
            case Msg.IntentResult:
                int about = body.ReadInt32(); string reason = body.ReadString();
                if (reason != "") { Directed.Heard(reason); Orders.HearNo(about); Messages.Message(reason.CanTranslate() ? reason.Translate().ToString() : reason, MessageTypeDefOf.RejectInput, historical: false); }
                if (body.ReadBoolean()) { var ids = new List<string>(); for (int n = body.ReadUInt16(); n > 0; n--) ids.Add(body.ReadString()); if (ids.Count > 0) Screens.WantSelected(ids); }
                break;
            case Msg.Pawns:
                int about2 = body.ReadUInt16();
                if (about2 < Generation) break;
                if (Loads || about2 > Generation) Keep(kind, about2, Rest(body)); else PawnMotion.Apply(body);
                break;
            default: if (Loads) Keep(kind, Generation, Rest(body)); else if (Stage == Stage.Playing) Apply(kind, body); break;
        }
    }

    /// <summary>A world has come or is on its way, and what else arrives is about that one.</summary>
    static bool Loads => coming || arrived != null || Stage is Stage.Joining or Stage.Loading;
    /// <summary>What the host has sent meanwhile, packed. Its game does not wait.</summary>
    static readonly List<(Msg Kind, int Generation, byte[] Body, int Size)> early = new();
    static void Keep(Msg kind, int generation, byte[] body) => early.Add((kind, generation, body.Length > 500 ? Packing.Pack(body) : body, body.Length));

    static void PutTogether()
    {
        if (!coming || comingFrom != Generation || slices.Length == 0 || comingCount < slices.Length) return;
        var packed = new byte[slices.Sum(s => s!.Length)]; int at = 0; foreach (var slice in slices) { slice!.CopyTo(packed, at); at += slice.Length; }
        arrivedAt = Stopwatch.GetTimestamp(); arrived = Packing.Unpack(packed, comingSize); coming = false; slices = Array.Empty<byte[]?>(); comingCount = 0;
    }

    /// <summary>What is being taken in now has happened while the world was loading.</summary>
    static bool catchingUp;
    static void CatchUp()
    {
        if (early.Count == 0) return;
        // Steps come on a channel of their own and may be about a world that is still on its way.
        var all = early.Where(e => e.Generation <= Generation).ToList(); early.RemoveAll(e => e.Generation <= Generation);
        // For the same reason they may have come before the pawn that takes them. The last step of each is where it stands now.
        all = all.OrderBy(e => e.Kind == Msg.Pawns).ToList();
        bool before = Orders.Applying; Orders.Applying = true; catchingUp = true;
        try { foreach (var (kind, _, body, size) in all) { using var r = new BinaryReader(new MemoryStream(size > 500 ? Packing.Unpack(body, size) : body, writable: false)); if (kind == Msg.Pawns) PawnMotion.Apply(r); else Apply(kind, r); if (Stage != Stage.Playing) return; } }
        finally { Orders.Applying = before; catchingUp = false; }
        RimCoopMod.Say($"caught up with {all.Count} messages of {all.Sum(e => (long)e.Size) / 1024} KB");
    }

    static void Apply(Msg kind, BinaryReader body)
    {
        switch (kind)
        {
            case Msg.Things: ThingSync.Apply(body); break;
            case Msg.Cells: MapSync.ApplyCells(body); break;
            case Msg.Rooms: MapSync.ApplyRooms(body); break;
            case Msg.Marks: MapSync.ApplyMarks(body); break;
            case Msg.Zones: ZoneSync.Apply(body); break;
            case Msg.Parts: PartSync.Apply(body); break;
            case Msg.Extras: Refresh.Apply(body); break;
            case Msg.Effects:
                // How old something is, and how long somebody still aims, counts from then and not from when this world was saved.
                if (catchingUp) ReplicaClock.Follow(Find.TickManager);
                Effects.Apply(body, late: catchingUp || UnityEngine.Time.unscaledDeltaTime > 2f); break;
            case Msg.Audit: AutoTest.Compare(body); break;
            case Msg.Answer: Orders.Hear(body); break;
            case Msg.Screen: Screens.Hear(body); break;
            case Msg.Message:
                // Nothing in the game depends on it.
                try { Screens.ApplyMessage(body); } catch (Exception e) when (e is RemoteHand.Refusal or Codec.Problem) { RimCoopMod.Complain("a message could not be shown: " + e.Message); }
                break;
            case Msg.Clock: ReplicaClock.Hear(body.ReadInt32(), body.ReadSingle(), (TimeSpeed)body.ReadByte()); break;
        }
    }

    /// <summary>Orders that came while the host's game was busy, in the order in which they were given.</summary>
    static readonly Queue<(Guest Guest, int Number, byte[] Order)> late = new();

    static void TakeOrder(Guest guest, int number, BinaryReader body)
    {
        void Answer(string? problem, List<string>? select) => SendTo(guest, Msg.IntentResult, w => { w.Write(number); w.Write(problem ?? ""); w.Write(select != null); if (select != null) { w.Write((ushort)select.Count); foreach (var id in select) w.Write(id); } });
        if (Stage != Stage.HostPlaying || !IsHere(guest)) return;
        // This guest is about to get the world anew, or has not seen the new one yet.
        if (!guest.Ready || MapsChanged) { Answer("RimCoop.HostIsBusy", null); return; }
        OnceOnly.Begin(guest, number);
        string? problem = RemoteHand.Carry(guest, body, out var select, out var reply);
        // The order may have ended the game that it was given in.
        if (Stage != Stage.HostPlaying || Current.Game == null) return;
        bool refused = problem != null; if (RemoteHand.Settling) settledAt = Stopwatch.GetTimestamp();
        ThingSync.Hurry(RemoteHand.Named, RemoteHand.Settling || refused); PartSync.Hurry(RemoteHand.Named, RemoteHand.Settling || refused, refused);
        // What the guest's window shows already did not happen, so it has to be told how things are.
        if (refused) ZoneSync.Again(RemoteHand.Named); else if (RemoteHand.Settling) ZoneSync.Settle(RemoteHand.Named);
        if (!refused && reply != null) Reply(guest, number, reply);
        if (refused || select != null) Answer(problem, select);
    }

    /// <summary>What came out of the order may be new, so the guest gets the world first and then the answer.</summary>
    static void Reply(Guest guest, int number, Action<Codec> reply)
    {
        SendWorld();
        var body = new MemoryStream();
        try { using var w = new BinaryWriter(body, System.Text.Encoding.UTF8, leaveOpen: true); reply(new Codec(w)); }
        catch (Codec.Problem problem)
        {
            RimCoopMod.Complain($"the answer to {Orders.Last} cannot be sent: {problem.Message}");
            body = new MemoryStream(); using var w = new BinaryWriter(body, System.Text.Encoding.UTF8, leaveOpen: true); new Codec(w).Write(null); w.Write((byte)0);
        }
        SendTo(guest, Msg.Answer, w => { w.Write(number); Orders.WriteBody(w, body); });
    }

    /// <summary>For everybody who waits for the world. The others stay in the one they have.</summary>
    static void SendSnapshot()
    {
        var to = guests.Where(g => g.Wants).ToList(); bool again = Stage == Stage.HostPlaying && MapsChanged;
        Specials.BeforeSnapshot();
        if (AutoTest.Active) AutoTest.BeforeSnapshot();
        var watch = Stopwatch.StartNew();
        // The search for changes starts anew with this moment, so those who are in the game already have to know everything up to it.
        if (Stage == Stage.HostPlaying && !again) { SharedDialogs.Frame(); SendWorld(everything: true); Screens.Flush(); }
        long flushedMs = watch.ElapsedMilliseconds;
        string path = GenFilePaths.FilePathForSavedGame(JoinSave);
        // SaveGame reports failure only in the log, so an old file must not pass for a new one.
        File.Delete(path);
        // This file is gone in a moment, so it does not count as the player's last save.
        foreach (var map in Find.Maps) foreach (var pawn in map.mapPawns.AllPawnsSpawned) ModHelp.Complete(pawn);
        ExactSnapshot.Saving = true; int savedAt = GameDataSaveLoader.lastSaveTick;
        try { GameDataSaveLoader.SaveGame(JoinSave); } finally { ExactSnapshot.Saving = false; GameDataSaveLoader.lastSaveTick = savedAt; }
        if (!File.Exists(path))
        {
            if (Stage != Stage.HostPlaying || again) throw new IOException("The game could not be saved for the guests");
            foreach (var guest in to) Refuse(guest, "RimCoop.WhyError");
            return;
        }
        // From here on, everything that changes is what the guests do not know yet.
        long writtenMs = watch.ElapsedMilliseconds;
        ThingSync.Begin(somebodyStays: Stage == Stage.HostPlaying && !again); MapSync.Begin(); ZoneSync.Begin(); PartSync.Begin(); Refresh.Begin(); PawnMotion.Reset(); Effects.Begin();
        long begunMs = watch.ElapsedMilliseconds;
        mapsSent.Clear(); foreach (var map in Find.Maps) mapsSent.Add(map.uniqueID);
        var raw = File.ReadAllBytes(path);
        File.Delete(path);
        if (again) Generation++;
        var world = StateHash.Take();
        foreach (var guest in to)
        {
            guest.Wants = guest.Ready = guest.Holds = false; guest.HasWorld = true; guest.Focus = 0; guest.Generation = Generation; guest.Sent = world;
            if (!net!.Listeners.Contains(guest.Peer)) net.Listeners.Add(guest.Peer);
        }
        net!.SendTo(to.Select(g => g.Peer).ToList(), Msg.Snapshot, w => { w.Write((ushort)Generation); StackLimits.Write(w); });
        net.BeginStream();
        leaving.Add((System.Threading.Tasks.Task.Run(() => Packing.PackWell(raw)), raw.Length, Generation, to, Stopwatch.GetTimestamp()));
        Stage = Stage.HostPlaying;
        SharedDialogs.Welcome(to);
        RimCoopMod.Say($"snapshot for {string.Join(", ", to)}: {raw.Length / 1024} KB; the game stood still for {watch.ElapsedMilliseconds} ms (others told {flushedMs}, saved {writtenMs - flushedMs}, looked at {begunMs - writtenMs}, rest {watch.ElapsedMilliseconds - begunMs}), {world}");
        if (AutoTest.Active) StateHash.Dump(Path.Combine(GenFilePaths.SaveDataFolderPath, "joined.tsv"));
    }

    static void SendPacked()
    {
        while (leaving.Count > 0 && leaving[0].Packed.IsCompleted)
        {
            var (packed, size, generation, to, since) = leaving[0]; leaving.RemoveAt(0);
            var peers = to.Where(g => guests.Contains(g) && g.Generation == generation && g.RefusedAt == 0).Select(g => g.Peer).ToList();
            var bytes = packed.GetAwaiter().GetResult(); net!.SendWorld(peers, generation, bytes, size);
            AutoTest.JoinSent(net.BytesSent);
            RimCoopMod.Say($"the world is on its way to {peers.Count}: {bytes.Length / 1024} KB, packed {Since(since) * 1000:N0} ms after it was saved");
        }
    }

    static void LoadSnapshot()
    {
        var raw = arrived!; arrived = null;
        Directory.CreateDirectory(Path.GetDirectoryName(GenFilePaths.FilePathForSavedGame(JoinSave))!);
        File.WriteAllBytes(GenFilePaths.FilePathForSavedGame(JoinSave), raw);
        // Again in the middle of the game: another map has come or gone. The player should find the screen as it was.
        if (Stage == Stage.Playing) view ??= View.Take();
        Stage = Stage.Loading;
        ThingSync.End(); MapSync.End(); ZoneSync.End(); PartSync.End(); Refresh.End(); PawnMotion.Reset(); Effects.End(); Screens.Reset(); Known.Clear(); PlacesPromised.Reset(); OnceOnly.Reset(); Conditions.Reset(); LateNames.Forget();
        Orders.Reset(); Orders.Arm(); Upkeep.Arm(); Upkeep.Reset(); DefParts.Prepare(); Intents.Reset();
        GameDataSaveLoader.LoadGame(JoinSave);
    }

    static void FinishJoin()
    {
        File.Delete(GenFilePaths.FilePathForSavedGame(JoinSave));
        ReplicaClock.Reset(Find.TickManager.TicksGame);
        UnityEngine.Application.runInBackground = true;
        PartSync.BeginReplica(); Refresh.BeginReplica(); Effects.Prepare(); Flights.Begin(); LateNames.Reset(); Specials.Joined();
        // Nobody walks here by a decision of this game, so nobody would ever give these up again, and others could not be sent there.
        foreach (var map in Find.Maps) map.pawnDestinationReservationManager.reservedDestinations.Clear();
        Stage = Stage.Playing; ThingSync.SendStrangersAway();
        // Another map came or went while this game was loading. The next world is here already.
        if (arrived != null || coming) return;
        var mine = StateHash.Take();
        net!.Send(Msg.Ready, w => { w.Write((ushort)Generation); mine.Write(w); });
        CatchUp(); if (Stage != Stage.Playing) return;
        view?.Restore(); view = null;
        RimCoopMod.Say($"joined: {mine}; the world came {Stopwatch.GetElapsedTime(joiningAt, arrivedAt).TotalSeconds:N1}s after asking for it, and was open {Since(arrivedAt):N1}s later");
        if (AutoTest.Active) StateHash.Dump(Path.Combine(GenFilePaths.SaveDataFolderPath, "joined.tsv"));
    }

    static View? view;

    /// <summary>Where the guest was looking, for the time in which the game loads again.</summary>
    sealed class View
    {
        readonly HashSet<int> maps = Find.Maps.Select(m => m.uniqueID).ToHashSet();
        int map; UnityEngine.Vector3 at; float size; bool world; List<string> selected = new();
        internal static View Take() => new()
        {
            map = Find.CurrentMap?.uniqueID ?? -1, at = Find.CameraDriver.rootPos, size = Find.CameraDriver.rootSize, world = RimWorld.Planet.WorldRendererUtility.WorldSelected,
            selected = Find.Selector.SelectedObjectsListForReading.OfType<ILoadReferenceable>().Select(o => o.GetUniqueLoadID()).ToList(),
        };
        internal void Restore()
        {
            // The ship has arrived somewhere and looks for a place to land. That is what the game itself would show now.
            if (Find.GravshipController?.landingMarker is { Spawned: true } marker && !maps.Contains(marker.Map.uniqueID)) { CameraJumper.TryJump(marker); return; }
            if (Find.Maps.Find(m => m.uniqueID == map) is not { } old) return;
            if (Find.CurrentMap != old) Current.Game.CurrentMap = old;
            Find.CameraDriver.SetRootPosAndSize(at, size);
            Find.World.renderer.wantedMode = world ? RimWorld.Planet.WorldRenderMode.Planet : RimWorld.Planet.WorldRenderMode.None;
            if (selected.Count > 0) Screens.WantSelected(selected);
        }
    }

    /// <param name="everything">Look at the whole world at once instead of a part per frame.</param>
    internal static void SendWorld(bool everything = false)
    {
        long start = Stopwatch.GetTimestamp(); var cleaned = GC.GetTotalPauseDuration();
        Upkeep.HostFrame(); ThingSync.Send(net!, everything); long things = Stopwatch.GetTimestamp();
        MapSync.Send(net!, everything); long map = Stopwatch.GetTimestamp();
        ZoneSync.Send(net!, everything); long zones = Stopwatch.GetTimestamp();
        PartSync.Send(net!, everything); Refresh.Send(net!, everything); long parts = Stopwatch.GetTimestamp();
        PawnMotion.Send(net!);
        MapSync.SendRooms(net!, everything); long motion = Stopwatch.GetTimestamp();
        Effects.Send(net!);
        if (everything) return;
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        SyncMs += ms; SyncFrames++;
        double Took(long from, long to) => Stopwatch.GetElapsedTime(from, to).TotalMilliseconds;
        ThingMs += Took(start, things); MapMs += Took(things, map); ZoneMs += Took(map, zones); PartMs += Took(zones, parts); MotionMs += Took(parts, motion); EffectMs += Took(motion, Stopwatch.GetTimestamp());
        int collected = GC.CollectionCount(0); bool cleaning = collected != collections; collections = collected;
        // The first frames also compile the code; that happens once per game start.
        if (SyncFrames <= 10) { SyncFirstMs = Math.Max(SyncFirstMs, ms); return; }
        if (ms > 5) SyncSlow++;
        if (ms <= SyncWorstMs) return;
        SyncWorstMs = ms;
        SyncWorst = $"frame {SyncFrames}: things {Stopwatch.GetElapsedTime(start, things).TotalMilliseconds:N1}, map {Stopwatch.GetElapsedTime(things, map).TotalMilliseconds:N1}, zones {Stopwatch.GetElapsedTime(map, zones).TotalMilliseconds:N1}, parts {Stopwatch.GetElapsedTime(zones, parts).TotalMilliseconds:N1}, motion {Stopwatch.GetElapsedTime(parts).TotalMilliseconds:N1}{(cleaning ? $", with a memory clean-up of {(GC.GetTotalPauseDuration() - cleaned).TotalMilliseconds:N1}" : "")}{(ThingSync.SlowestMs > 5 ? $", {ThingSync.SlowestMs:N1} of it for {ThingSync.Slowest}" : "")}";
    }

    static void SendClock()
    {
        if (Current.Game == null) { Leave(null); return; }
        var ticks = Find.TickManager;
        float rate = ticks.Paused ? 0f : ticks.TickRateMultiplier;
        if (rate == lastRate && Stopwatch.GetElapsedTime(lastClock).TotalMilliseconds < ClockEveryMs) return;
        lastClock = Stopwatch.GetTimestamp(); lastRate = rate;
        net!.Send(Msg.Clock, w => { w.Write(ticks.TicksGame); w.Write(rate); w.Write((byte)ticks.CurTimeSpeed); });
    }
}
