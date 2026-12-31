using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using LiteNetLib;
using LiteNetLib.Utils;

namespace RimCoop;

/// <summary>Message kinds. The value is on the wire: append, never renumber.</summary>
internal enum Msg : byte
{
    Hello = 1,      // client -> host: protocol, game build, content fingerprint, name
    Refuse = 2,     // host -> client: reason
    Snapshot = 3,   // host -> client: a save file is on its way, and what comes after this is about that world
    Ready = 4,      // client -> host: the snapshot is loaded
    Clock = 5,      // host -> client: tick and speed
    Pawns = 6,      // host -> client: moving pawns
    Things = 7,     // host -> client: appeared, changed and gone things
    Intent = 8,     // client -> host: what the player did
    IntentResult = 9,
    Checksum = 10,  // host -> client: counts and hashes to compare
    Cells = 11,     // host -> client: changed ground, roof, fog and snow
    Marks = 12,     // host -> client: added and removed designations
    Zones = 13,     // host -> client: a changed zone, or removed ones
    Rooms = 15,     // host -> client: how warm each room is
    Screen = 16,    // host -> client: something for the guest's screen, such as a window
    Message = 17,   // host -> client: a line of text at the top left
    Parts = 18,     // host -> client: changed parts of the game that are not things
    Answer = 19,    // host -> client: what came out of an order the guest is waiting for
    Extras = 20,    // host -> client: what the game only works out while it runs
    Audit = 14,     // host -> client, development: a fingerprint of every object
    Players = 21,   // host -> client: who is in the game, and which of them the receiver is
    Pointer = 22,   // client -> host: where this player's mouse is
    Pointers = 23,  // host -> client: where everybody's mouse is
    WorldPart = 24, // host -> client: a slice of the packed save file that Snapshot has announced
    Stream = 25,    // host -> client: any other message, packed together with those before it
    Again = 26,     // client -> host: what to send once more, because it names what had not come yet
    Effects = 27,   // host -> client: what is seen and heard only for a moment, and what is in the air
}

/// <summary>
/// Reliable, ordered channels: one for the world, one for motion, and some for save files. Pointers may get lost,
/// the next one is on its way already. Everything runs on the game's main thread: LiteNetLib receives on its own thread and
/// hands over in <see cref="Poll"/>.
/// </summary>
internal sealed class Net : IDisposable
{
    internal const int Protocol = 9;
    /// <summary>With the host. Everybody needs a colour that can be told from the others.</summary>
    internal const int MaxPlayers = 8;
    const string Key = "rimcoop";
    const byte Reliable = 0, Motion = 1, World = 2;
    /// <summary>The library has only 64 packets of a channel on the way at a time. Over a long distance one channel would need ten seconds for a save file; many more would flood the line of a home.</summary>
    const int WorldChannels = 4;

    readonly EventBasedNetListener listener = new();
    readonly NetManager manager;
    internal readonly bool IsHost;
    /// <summary>Who gets what is sent to everybody: the guests who have the world, or for a guest the host.</summary>
    internal readonly List<NetPeer> Listeners = new();
    /// <summary>Without the save files.</summary>
    internal long BytesSent; internal long BytesReceived;
    /// <summary>How often each kind was sent, its size, and what was sent of it.</summary>
    internal static readonly System.Collections.Generic.Dictionary<Msg, (int Count, long Raw, long Sent)> Kinds = new();
    internal event Action<NetPeer>? Connected;
    internal event Action<NetPeer, string>? Disconnected;
    internal event Action<NetPeer, Msg, BinaryReader>? Received;

    Net(bool host)
    {
        IsHost = host;
        manager = new NetManager(listener)
        {
            AutoRecycle = true,
            ChannelsCount = World + WorldChannels,
            MtuDiscovery = true,
            UpdateTime = 5,
            // Until it knows how long the way is, the library takes it for very short and sends everything three or four times.
            PingInterval = 400,
            // Straight from the network thread, because the time counts.
            UnsyncedDeliveryEvent = true,
            // Loading a game blocks the main thread but not the network thread, which keeps answering pings.
            DisconnectTimeout = 30000,
        };
        listener.ConnectionRequestEvent += request =>
        {
            // One too many is let in to be told that the room is full.
            if (IsHost && manager!.ConnectedPeersCount < MaxPlayers + 4) request.AcceptIfKey(Key);
            else request.Reject();
        };
        listener.DeliveryEvent += (_, what) => { if (what is Slice slice) { slice.Arrived = Stopwatch.GetTimestamp(); arrived.Enqueue(slice); } };
        listener.PeerConnectedEvent += peer => { if (!IsHost) Listeners.Add(peer); Connected?.Invoke(peer); };
        listener.PeerDisconnectedEvent += (peer, info) => { Deliver(everything: true); Listeners.Remove(peer); Disconnected?.Invoke(peer, info.Reason.ToString()); };
        listener.NetworkReceiveEvent += (peer, reader, _, _) =>
        {
            var bytes = reader.GetRemainingBytes();
            if (bytes.Length == 0) return;
            BytesReceived += bytes.Length;
            if (Lag > 0) late.Enqueue((Stopwatch.GetTimestamp(), peer, bytes)); else Deliver(peer, bytes);
        };
    }

    void Deliver(NetPeer peer, byte[] bytes)
    {
        // What came together with the message that ended the session.
        if (over) return;
        if (bytes[0] == (byte)Msg.Stream && !IsHost) bytes = Unpack(bytes);
        using var body = new BinaryReader(new MemoryStream(bytes, 1, bytes.Length - 1, writable: false));
        Received?.Invoke(peer, (Msg)bytes[0], body);
    }

    /// <summary>For tests: what arrives waits for so many milliseconds, as if the players were far apart.</summary>
    internal static readonly double Lag = Verse.GenCommandLine.TryGetCommandLineArg("cooplag", out var ms) ? double.Parse(ms, System.Globalization.CultureInfo.InvariantCulture) : 0;
    readonly Queue<(long Arrived, NetPeer Peer, byte[] Bytes)> late = new();
    void Deliver(bool everything = false)
    {
        while (late.Count > 0 && (everything || Stopwatch.GetElapsedTime(late.Peek().Arrived).TotalMilliseconds >= Lag)) { var (_, peer, bytes) = late.Dequeue(); Deliver(peer, bytes); }
    }

    internal static Net Host(int port)
    {
        // The port may still be in use for the goodbyes of the last session.
        FinishGoodbyes(); var net = new Net(true);
        if (!net.manager.Start(port)) { net.Dispose(); throw new IOException($"UDP port {port} is not available"); }
        return net;
    }

    internal static Net Join(string address, int port)
    {
        var net = new Net(false);
        if (!net.manager.Start()) { net.Dispose(); throw new IOException("Could not open a UDP socket"); }
        try { net.manager.Connect(address, port, Key); } catch { net.Dispose(); throw; }
        return net;
    }

    internal void Poll() { manager.PollEvents(); if (Lag > 0) Deliver(); if (loads.Count > 0) GoOn(); }

    static byte[] Compose(Msg kind, Action<BinaryWriter>? write)
    {
        using var stream = new MemoryStream();
        stream.WriteByte((byte)kind);
        if (write != null)
            using (var body = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true)) write(body);
        return stream.ToArray();
    }

    /// <summary>To all who listen. It is written once, however many they are.</summary>
    internal void Send(Msg kind, Action<BinaryWriter>? write = null, bool motion = false) => SendTo(Listeners, kind, write, motion);

    internal void SendTo(IReadOnlyCollection<NetPeer> peers, Msg kind, Action<BinaryWriter>? write = null, bool motion = false)
    {
        if (peers.Count == 0) return;
        bool stream = IsHost && !motion && ReferenceEquals(peers, Listeners);
        Packing.Plain = stream; byte[] data; try { data = Compose(kind, write); } finally { Packing.Plain = false; }
        int size = data.Length; if (stream && size > 100) data = Pack(data);
        var (count, raws, sent) = Kinds.GetValueOrDefault(kind); Kinds[kind] = (count + 1, raws + size, sent + data.Length);
        // Its own channel, so that a large update of things does not hold up walking. A lost step would
        // leave a pawn standing in the wrong place, so motion is reliable as well.
        foreach (var peer in peers) { peer.Send(data, motion ? Motion : Reliable, DeliveryMethod.ReliableOrdered); BytesSent += data.Length; }
    }

    /// <summary>Only the newest counts, and a late one is dropped.</summary>
    internal void SendLoose(IReadOnlyCollection<NetPeer> peers, Msg kind, Action<BinaryWriter> write)
    {
        if (peers.Count == 0) return;
        var data = Compose(kind, write);
        foreach (var peer in peers) { peer.Send(data, Reliable, DeliveryMethod.Sequenced); BytesSent += data.Length; }
    }

    // ---- packing: most of what is sent was sent before in nearly the same form, so a message is packed as the continuation of those before it

    BrotliEncoder packer; BrotliDecoder unpacker; bool streaming, begins;
    readonly byte[] buffer = new byte[1 << 16];

    /// <summary>Somebody has begun to listen, who has not heard what came before.</summary>
    internal void BeginStream() { if (streaming) packer.Dispose(); packer = new BrotliEncoder(5, 24); streaming = begins = true; }

    byte[] Pack(byte[] raw)
    {
        if (!streaming) BeginStream();
        using var output = new MemoryStream(raw.Length / 4 + 16);
        output.WriteByte((byte)Msg.Stream); output.WriteByte(begins ? (byte)1 : (byte)0); begins = false;
        output.Write(BitConverter.GetBytes(raw.Length));
        for (ReadOnlySpan<byte> left = raw; left.Length > 0;)
        {
            if (packer.Compress(left, buffer, out int used, out int made, isFinalBlock: false) == System.Buffers.OperationStatus.InvalidData) throw new InvalidDataException("A message could not be packed");
            output.Write(buffer, 0, made); left = left[used..];
        }
        for (var state = System.Buffers.OperationStatus.DestinationTooSmall; state == System.Buffers.OperationStatus.DestinationTooSmall;)
        { state = packer.Flush(buffer, out int made); output.Write(buffer, 0, made); }
        return output.ToArray();
    }

    byte[] Unpack(byte[] message)
    {
        if (message.Length < 6) throw new InvalidDataException("A message is cut short");
        if (message[1] != 0) { unpacker.Dispose(); unpacker = new BrotliDecoder(); }
        int size = BitConverter.ToInt32(message, 2); if (size < 1 || size > Packing.MaxUnpacked) throw new InvalidDataException($"Refused a message of {size} bytes");
        var raw = new byte[size]; int got = 0; ReadOnlySpan<byte> left = message.AsSpan(6);
        while (got < size)
        {
            var state = unpacker.Decompress(left, raw.AsSpan(got), out int used, out int made); left = left[used..]; got += made;
            if (state is System.Buffers.OperationStatus.InvalidData or System.Buffers.OperationStatus.Done || used + made == 0) break;
        }
        // What is left over tells the unpacker that this message ends here.
        if (got == size && left.Length > 0) { unpacker.Decompress(left, Span<byte>.Empty, out int used, out _); left = left[used..]; }
        return got == size && left.Length == 0 ? raw : throw new InvalidDataException($"A message is damaged: {got} of {size} bytes, {left.Length} left over");
    }

    internal void Drop(NetPeer peer) => manager.DisconnectPeer(peer);

    /// <summary>
    /// A save file on its way to one guest. The library sends as fast as it can and does not notice when that is more than
    /// the line takes: half of it gets lost, with what the others who are playing should hear. So the slices are sent only
    /// so fast that each still arrives about as quickly as when the line was free.
    /// </summary>
    sealed class Load
    {
        internal NetPeer To = null!; internal byte[][] Slices = null!; internal int Next, Under;
        /// <summary>How many bytes may be under way.</summary>
        double window = 4 * SliceSize; bool feelingOut = true; double quickest = double.MaxValue; long shrunkAt;
        readonly double[] last = { double.MaxValue, double.MaxValue, double.MaxValue, double.MaxValue }; int at;
        internal readonly long Since = Stopwatch.GetTimestamp();
        internal bool Free => Under < window && (To.RoundTripTime > 0 || Stopwatch.GetElapsedTime(Since).TotalSeconds > 1);
        const double Bearable = 0.05;

        internal void Heard(Slice slice)
        {
            Under -= slice.Size; double took = Stopwatch.GetElapsedTime(slice.Sent, slice.Arrived).TotalSeconds; quickest = Math.Min(quickest, took);
            // A lost packet makes one slice late, a full line all of them.
            last[at++ % last.Length] = took; double waited = last.Min() - quickest;
            if (waited > Bearable)
            {
                feelingOut = false; if (Stopwatch.GetElapsedTime(shrunkAt, slice.Arrived).TotalSeconds < took) return;
                shrunkAt = slice.Arrived; window = Math.Max(SliceSize, window * (1 - 0.4 * Math.Min(1, waited / Bearable - 1)));
            }
            else if (feelingOut && waited < Bearable / 2) window += slice.Size;
            else { feelingOut = false; window += slice.Size * SliceSize * 2 / window * (1 - waited / Bearable); }
            window = Math.Min(window, 4 << 20);
        }
    }
    sealed class Slice { internal Load Of = null!; internal int Size; internal long Sent, Arrived; }
    const int SliceSize = 10000;
    readonly List<Load> loads = new(); readonly System.Collections.Concurrent.ConcurrentQueue<Slice> arrived = new();

    /// <summary>A packed save file, in slices: the guest can see how far it is. One that has not gone out yet is worth nothing any more.</summary>
    internal void SendWorld(IReadOnlyCollection<NetPeer> peers, int generation, byte[] packed, int size)
    {
        var slices = new byte[(packed.Length + SliceSize - 1) / SliceSize][];
        for (int i = 0; i < slices.Length; i++)
            slices[i] = Compose(Msg.WorldPart, w => { w.Write((ushort)generation); w.Write(size); w.Write((ushort)slices.Length); w.Write((ushort)i); w.Write(packed, i * SliceSize, Math.Min(SliceSize, packed.Length - i * SliceSize)); });
        loads.RemoveAll(l => Enumerable.Contains(peers, l.To));
        foreach (var peer in peers) loads.Add(new Load { To = peer, Slices = slices });
        GoOn();
    }

    void GoOn()
    {
        while (arrived.TryDequeue(out var slice)) slice.Of.Heard(slice);
        loads.RemoveAll(l => l.Next >= l.Slices.Length || l.To.ConnectionState != ConnectionState.Connected);
        foreach (var load in loads)
            while (load.Next < load.Slices.Length && load.Free)
            {
                byte channel = (byte)(World + load.Next % WorldChannels); var data = load.Slices[load.Next++]; load.Under += data.Length;
                load.To.SendWithDeliveryEvent(data, channel, DeliveryMethod.ReliableUnordered, new Slice { Of = load, Size = data.Length, Sent = Stopwatch.GetTimestamp() });
            }
    }

    bool over;
    /// <summary>A goodbye that gets lost would leave the others waiting for half a minute, so the library may repeat it for a moment while the game goes on.</summary>
    static System.Threading.Tasks.Task closing = System.Threading.Tasks.Task.CompletedTask;
    internal static void FinishGoodbyes() => closing.Wait(1500);
    public void Dispose()
    {
        if (over) return;
        over = true; if (streaming) packer.Dispose(); streaming = false; unpacker.Dispose(); unpacker = default;
        if (!manager.IsRunning || manager.ConnectedPeersCount == 0) { manager.Stop(); return; }
        manager.DisconnectAll(); closing = System.Threading.Tasks.Task.WhenAll(closing, System.Threading.Tasks.Task.Run(async () => { for (int i = 0; i < 50 && manager.GetPeersCount(ConnectionState.Any) > 0; i++) await System.Threading.Tasks.Task.Delay(20); manager.Stop(); }));
    }
}

internal static class Packing
{
    /// <summary>The most a peer may make us allocate for one message.</summary>
    internal const int MaxUnpacked = 512 * 1024 * 1024;

    internal static byte[] Pack(byte[] raw)
    {
        using var output = new MemoryStream();
        using (var brotli = new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true)) brotli.Write(raw, 0, raw.Length);
        return output.ToArray();
    }

    /// <summary>For a whole world: takes a fifth of a second, but not of the game's own time, and saves a third of the way.</summary>
    internal static byte[] PackWell(byte[] raw)
    {
        var packed = new byte[BrotliEncoder.GetMaxCompressedLength(raw.Length)];
        return BrotliEncoder.TryCompress(raw, packed, out int size, 5, 24) ? packed[..size] : throw new InvalidDataException("The world could not be packed");
    }

    internal static byte[] Unpack(byte[] packed, int size)
    {
        if (size < 0 || size > MaxUnpacked) throw new InvalidDataException($"Refused a message of {size} bytes");
        var raw = new byte[size];
        using var brotli = new BrotliStream(new MemoryStream(packed, writable: false), CompressionMode.Decompress);
        brotli.ReadExactly(raw);
        if (brotli.ReadByte() != -1) throw new InvalidDataException("A message is longer than it says");
        return raw;
    }

    /// <summary>The whole message is going to be packed.</summary>
    internal static bool Plain;

    internal static void WriteBlock(this BinaryWriter w, byte[] raw)
    {
        if (Plain) { w.Write(raw.Length); w.Write(-1); w.Write(raw); return; }
        var packed = Pack(raw);
        w.Write(raw.Length); w.Write(packed.Length); w.Write(packed);
    }

    /// <summary>More than the largest order that anybody could give.</summary>
    internal const int MaxOrder = 32 * 1024 * 1024;

    internal static byte[] ReadBlock(this BinaryReader r, int most = MaxUnpacked)
    {
        int size = r.ReadInt32(), length = r.ReadInt32();
        if (length == -1 && size >= 0 && size <= Math.Min(most, r.BaseStream.Length - r.BaseStream.Position)) return r.ReadBytes(size);
        if (length < 0 || length > r.BaseStream.Length - r.BaseStream.Position) throw new InvalidDataException("A block is cut short");
        if (size > most) throw new InvalidDataException($"Refused a block of {size} bytes");
        return Unpack(r.ReadBytes(length), size);
    }
}
