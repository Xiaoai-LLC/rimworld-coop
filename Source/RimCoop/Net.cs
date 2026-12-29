using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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
    Snapshot = 3,   // host -> client: compressed save file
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
}

/// <summary>
/// Two reliable, ordered channels: one for the world and one for motion. Pointers may get lost, the next one
/// is on its way already. Everything runs on the game's main thread: LiteNetLib receives on its own thread and
/// hands over in <see cref="Poll"/>.
/// </summary>
internal sealed class Net : IDisposable
{
    internal const int Protocol = 6;
    /// <summary>With the host. Everybody needs a colour that can be told from the others.</summary>
    internal const int MaxPlayers = 8;
    const string Key = "rimcoop";
    const byte Reliable = 0, Motion = 1;

    readonly EventBasedNetListener listener = new();
    readonly NetManager manager;
    internal readonly bool IsHost;
    /// <summary>Who gets what is sent to everybody: the guests who have the world, or for a guest the host.</summary>
    internal readonly List<NetPeer> Listeners = new();
    internal long BytesSent, BytesReceived;
    internal event Action<NetPeer>? Connected;
    internal event Action<NetPeer, string>? Disconnected;
    internal event Action<NetPeer, Msg, BinaryReader>? Received;

    Net(bool host)
    {
        IsHost = host;
        manager = new NetManager(listener)
        {
            AutoRecycle = true,
            ChannelsCount = 2,
            // Loading a game blocks the main thread but not the network thread, which keeps answering pings.
            DisconnectTimeout = 30000,
        };
        listener.ConnectionRequestEvent += request =>
        {
            // One too many is let in to be told that the room is full.
            if (IsHost && manager!.ConnectedPeersCount < MaxPlayers + 4) request.AcceptIfKey(Key);
            else request.Reject();
        };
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
        using var body = new BinaryReader(new MemoryStream(bytes, 1, bytes.Length - 1, writable: false));
        Received?.Invoke(peer, (Msg)bytes[0], body);
    }

    /// <summary>For tests: what arrives waits for so many milliseconds, as if the players were far apart.</summary>
    static readonly double Lag = Verse.GenCommandLine.TryGetCommandLineArg("cooplag", out var ms) ? double.Parse(ms, System.Globalization.CultureInfo.InvariantCulture) : 0;
    readonly Queue<(long Arrived, NetPeer Peer, byte[] Bytes)> late = new();
    void Deliver(bool everything = false)
    {
        while (late.Count > 0 && (everything || Stopwatch.GetElapsedTime(late.Peek().Arrived).TotalMilliseconds >= Lag)) { var (_, peer, bytes) = late.Dequeue(); Deliver(peer, bytes); }
    }

    internal static Net Host(int port)
    {
        var net = new Net(true);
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

    internal void Poll() { manager.PollEvents(); if (Lag > 0) Deliver(); }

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
        var data = Compose(kind, write);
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

    internal void Drop(NetPeer peer) => manager.DisconnectPeer(peer);

    public void Dispose() => manager.Stop();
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

    internal static byte[] Unpack(byte[] packed, int size)
    {
        if (size < 0 || size > MaxUnpacked) throw new InvalidDataException($"Refused a message of {size} bytes");
        var raw = new byte[size];
        using var brotli = new BrotliStream(new MemoryStream(packed, writable: false), CompressionMode.Decompress);
        brotli.ReadExactly(raw);
        if (brotli.ReadByte() != -1) throw new InvalidDataException("A message is longer than it says");
        return raw;
    }

    internal static void WriteBlock(this BinaryWriter w, byte[] raw)
    {
        var packed = Pack(raw);
        w.Write(raw.Length); w.Write(packed.Length); w.Write(packed);
    }

    /// <summary>More than the largest order that anybody could give.</summary>
    internal const int MaxOrder = 32 * 1024 * 1024;

    internal static byte[] ReadBlock(this BinaryReader r, int most = MaxUnpacked)
    {
        int size = r.ReadInt32(), length = r.ReadInt32();
        if (length < 0 || length > r.BaseStream.Length - r.BaseStream.Position) throw new InvalidDataException("A block is cut short");
        if (size > most) throw new InvalidDataException($"Refused a block of {size} bytes");
        return Unpack(r.ReadBytes(length), size);
    }
}
