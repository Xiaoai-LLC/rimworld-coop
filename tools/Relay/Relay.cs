using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

/// <summary>
/// Stands between the players on one PC and makes the way between them long and narrow, like the internet:
/// Relay LISTENPORT HOSTPORT ONEWAYMS [LOSSPERCENT] [MBITPERSECOND] [SECONDS]. Every guest has a line of its own; the host's line is shared by all.
/// </summary>
internal sealed class Relay
{
    readonly record struct Packet(byte[] Data, Socket From, EndPoint To);
    readonly PriorityQueue<Packet, long> queue = new();
    readonly Dictionary<EndPoint, Socket> guests = new();
    readonly Random dice = new(1);
    readonly double lateness, loss, perByte;
    readonly long[] lineFree = new long[2];
    internal long Passed, Lost, Bytes;
    internal volatile bool Stop;

    internal Relay(double oneWayMs, double lossPercent, double megabits)
    {
        lateness = oneWayMs / 1000 * Stopwatch.Frequency; loss = lossPercent / 100; perByte = megabits > 0 ? Stopwatch.Frequency * 8 / (megabits * 1e6) : 0;
    }

    static Socket Open(int port)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveBufferSize = 8 << 20, SendBufferSize = 8 << 20 };
        // Windows reports a closed port of the other side as an error of this socket.
        if (OperatingSystem.IsWindows()) socket.IOControl(-1744830452, new byte[4], null);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, port)); return socket;
    }

    /// <param name="way">0 from the host, 1 to the host. What does not fit through the line at once waits, and what would wait for more than 0.3 s is lost, as in a real router.</param>
    void Take(byte[] data, Socket from, EndPoint to, int way)
    {
        long now = Stopwatch.GetTimestamp();
        lock (queue)
        {
            long starts = Math.Max(now, lineFree[way]);
            if (loss > 0 && dice.NextDouble() < loss || perByte > 0 && starts - now > 0.3 * Stopwatch.Frequency) { Lost++; return; }
            long ends = lineFree[way] = starts + (long)((data.Length + 28) * perByte);
            queue.Enqueue(new Packet(data, from, to), ends + (long)lateness); Passed++; Bytes += data.Length;
        }
    }

    void Listen(Socket socket, Action<byte[], EndPoint> got) => new Thread(() =>
    {
        var buffer = new byte[65536]; EndPoint from = new IPEndPoint(IPAddress.Any, 0);
        while (!Stop) { try { int n = socket.ReceiveFrom(buffer, ref from); got(buffer[..n], from); } catch (SocketException) { if (Stop) return; } catch (ObjectDisposedException) { return; } }
    }) { IsBackground = true }.Start();

    internal void Run(int port, int hostPort)
    {
        var front = Open(port); var host = new IPEndPoint(IPAddress.Loopback, hostPort);
        Listen(front, (data, guest) =>
        {
            if (!guests.TryGetValue(guest, out var line))
            {
                guests[guest] = line = Open(0);
                Listen(line, (back, _) => Take(back, front, guest, 0));
            }
            Take(data, line, host, 1);
        });
        // Sleeping is far too coarse for this.
        new Thread(() =>
        {
            while (!Stop)
            {
                Packet next; bool any;
                lock (queue) { any = queue.TryPeek(out next, out long due) && due <= Stopwatch.GetTimestamp(); if (any) queue.Dequeue(); }
                if (any) { try { next.From.SendTo(next.Data, next.To); } catch (SocketException) { } } else Thread.SpinWait(200);
            }
            front.Dispose(); foreach (var line in guests.Values) line.Dispose();
        }) { IsBackground = true }.Start();
    }

    static void Main(string[] args)
    {
        double Number(int at) => args.Length > at ? double.Parse(args[at], System.Globalization.CultureInfo.InvariantCulture) : 0;
        var relay = new Relay(Number(2), Number(3), Number(4)); relay.Run((int)Number(0), (int)Number(1));
        Console.WriteLine($"port {args[0]} leads to {args[1]}: {Number(2)} ms each way, {Number(3)}% lost, {(Number(4) > 0 ? Number(4) + " Mbit/s" : "any speed")}");
        double seconds = Number(5) > 0 ? Number(5) : 600; var clock = Stopwatch.StartNew(); while (clock.Elapsed.TotalSeconds < seconds) Thread.Sleep(200);
        Console.WriteLine($"{relay.Passed} packets, {relay.Bytes / 1024} KB, lost {relay.Lost}");
    }
}
