using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using SparkCoop.Core;

namespace SparkCoop.Net
{
    /// <summary>Receives transport events. All calls happen on the Unity main thread, inside Poll().</summary>
    public interface ITransportEvents
    {
        void OnConnected(ITransport on, int connection);
        void OnData(ITransport on, int connection, byte[] message);
        void OnDisconnected(ITransport on, int connection, string reason);
    }

    /// <summary>A way for messages to travel: direct TCP or Steam. A host can listen on both at once.</summary>
    public interface ITransport
    {
        bool Listen(out string error);
        bool Connect(string address, out string error);
        void Poll(ITransportEvents events);
        /// <summary>Goes out with the next <see cref="Flush"/>.</summary>
        void Send(int connection, byte[] data, int count);
        /// <summary>Once per frame: everything said since the last time travels together, as a packet's header is bigger than most messages.</summary>
        void Flush();
        void Disconnect(int connection, string reason);
        void ShutdownSoon();
    }

    /// <summary>
    /// Direct-IP transport over plain TCP. Used for LAN, VPNs (ZeroTier, Hamachi, Tailscale),
    /// port-forwarded hosting, and for testing two copies of the game on one PC.
    /// Every message has its length in front.
    /// Socket I/O runs on background threads and is handed to the main thread through queues.
    /// </summary>
    public sealed class TcpTransport : ITransport
    {
        private const int MaxMessage = 32 * 1024 * 1024;
        private const int ConnectTimeoutMs = 8000;
        /// <summary>Several seconds of the busiest traffic. A receiver this far behind is gone or will never catch up.</summary>
        private const int MaxQueuedBytes = 64 * 1024 * 1024;
        private const int MaxAcceptFailures = 10;

        private sealed class Conn
        {
            public int Id;
            public TcpClient Client;
            public NetworkStream Stream;
            /// <summary>Messages of this frame.</summary>
            public readonly NetWriter Next = new NetWriter(4096);
            public readonly BlockingCollection<byte[]> SendQueue = new BlockingCollection<byte[]>();
            public int Queued;
            public volatile bool Closed;
        }

        private enum EventKind { Connected, Data, Disconnected }

        private struct Event
        {
            public EventKind Kind;
            public int Conn;
            public byte[] Data;
            public string Reason;
        }

        private readonly int _port;
        private readonly ConcurrentQueue<Event> _events = new ConcurrentQueue<Event>();
        private readonly Dictionary<int, Conn> _conns = new Dictionary<int, Conn>();
        private readonly object _lock = new object();
        private TcpListener _listener;
        private Thread _acceptThread;
        private int _nextId = 1;
        private volatile bool _running = true;

        public TcpTransport(int port) { _port = port; }

        public bool Listen(out string error)
        {
            error = null;
            try
            {
                _listener = StartListener(_port);
            }
            catch (Exception e)
            {
                error = $"Could not listen on TCP port {_port}: {e.Message}";
                return false;
            }
            _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "Coop-TcpAccept" };
            _acceptThread.Start();
            Log.Info("TCP", $"Listening on port {_port}.");
            return true;
        }

        /// <summary>IPv6 and IPv4 on one socket; IPv4 only where the system has no IPv6.</summary>
        private static TcpListener StartListener(int port)
        {
            try
            {
                var both = new TcpListener(IPAddress.IPv6Any, port);
                both.Server.DualMode = true;
                both.Start();
                return both;
            }
            catch { } // No IPv6 on this system.
            var v4 = new TcpListener(IPAddress.Any, port);
            v4.Start();
            return v4;
        }

        public bool Connect(string address, out string error)
        {
            error = null;
            if (!TryParseEndpoint(address, _port, out string host, out int port))
            {
                error = "Enter an address like 192.168.1.20 or 192.168.1.20:7777";
                return false;
            }
            var thread = new Thread(() => ConnectWorker(host, port)) { IsBackground = true, Name = "Coop-TcpConnect" };
            thread.Start();
            Log.Info("TCP", $"Connecting to {host}:{port}...");
            return true;
        }

        public static bool TryParseEndpoint(string text, int defaultPort, out string host, out int port)
        {
            host = null;
            port = defaultPort;
            if (string.IsNullOrWhiteSpace(text)) return false;
            text = text.Trim();
            // [IPv6]:port
            int bracket = text.IndexOf(']');
            if (text[0] == '[' && bracket > 1)
            {
                host = text.Substring(1, bracket - 1);
                string rest = text.Substring(bracket + 1);
                return rest.Length == 0 || (rest[0] == ':' && int.TryParse(rest.Substring(1), out port) && port > 0 && port <= 65535);
            }
            int colon = text.LastIndexOf(':');
            // A single colon means host:port; more than one is a bare IPv6 address.
            if (colon > 0 && text.IndexOf(':') == colon)
            {
                if (!int.TryParse(text.Substring(colon + 1), out port) || port <= 0 || port > 65535) return false;
                host = text.Substring(0, colon);
            }
            else
            {
                host = text.Trim('[', ']');
            }
            return host.Length > 0;
        }

        private void ConnectWorker(string host, int port)
        {
            string reason = "No address found for " + host + ".";
            try
            {
                var addresses = IPAddress.TryParse(host, out var literal) ? new[] { literal } : Dns.GetHostAddresses(host);
                // IPv4 first: that is what most home networks and VPNs really route.
                Array.Sort(addresses, (a, b) => Rank(a).CompareTo(Rank(b)));
                foreach (var address in addresses)
                {
                    if (!_running) return;
                    if (TryConnect(address, port, out reason)) return;
                }
            }
            catch (Exception e)
            {
                reason = e.Message;
            }
            _events.Enqueue(new Event { Kind = EventKind.Disconnected, Conn = 0, Reason = reason });
        }

        private static int Rank(IPAddress a) => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1;

        private bool TryConnect(IPAddress address, int port, out string reason)
        {
            reason = null;
            TcpClient client = null;
            try
            {
                client = new TcpClient(address.AddressFamily);
                var ar = client.BeginConnect(address, port, null, null);
                if (ar.AsyncWaitHandle.WaitOne(ConnectTimeoutMs))
                {
                    client.EndConnect(ar);
                    Register(client);
                    return true;
                }
                reason = "Connection timed out.";
            }
            catch (Exception e)
            {
                reason = e.Message;
            }
            try { client?.Close(); } catch { }
            return false;
        }

        private void AcceptLoop()
        {
            int failures = 0;
            var listener = _listener;
            while (true)
            {
                TcpClient client;
                try
                {
                    client = listener.AcceptTcpClient();
                    failures = 0;
                }
                catch (Exception e)
                {
                    if (_listener == null) return;
                    if (++failures >= MaxAcceptFailures)
                    {
                        Log.Warn("TCP", "Accepting connections keeps failing (" + e.Message + "). Nobody else can join by IP until you host again.");
                        return;
                    }
                    Log.Warn("TCP", "Accept failed: " + e.Message);
                    Thread.Sleep(Math.Min(5000, 100 << failures));
                    continue;
                }
                try { Register(client); }
                catch { try { client.Close(); } catch { } } // That caller hung up again at once; the next one is unaffected.
            }
        }

        private void Register(TcpClient client)
        {
            client.NoDelay = true;
            var conn = new Conn { Client = client, Stream = client.GetStream() };
            lock (_lock)
            {
                if (!_running) { client.Close(); return; }
                conn.Id = _nextId++;
                _conns[conn.Id] = conn;
            }
            // Before the reader starts, or the first message could overtake it.
            _events.Enqueue(new Event { Kind = EventKind.Connected, Conn = conn.Id });
            new Thread(() => ReadLoop(conn)) { IsBackground = true, Name = "Coop-TcpRead" }.Start();
            new Thread(() => WriteLoop(conn)) { IsBackground = true, Name = "Coop-TcpWrite" }.Start();
        }

        private void ReadLoop(Conn conn)
        {
            var input = new BufferedStream(conn.Stream, 16384);
            string reason = "Connection closed.";
            try
            {
                while (!conn.Closed)
                {
                    int length = ReadLength(input);
                    if (length > MaxMessage) { reason = "Bad message length."; break; }
                    if (length < 0) break;
                    var data = new byte[length];
                    if (!ReadExact(input, data)) break;
                    _events.Enqueue(new Event { Kind = EventKind.Data, Conn = conn.Id, Data = data });
                }
            }
            catch (Exception e)
            {
                reason = e.Message;
            }
            Close(conn, reason);
        }

        /// <summary>See <see cref="NetWriter.VarUInt"/>. -1: the connection ended.</summary>
        private static int ReadLength(Stream s)
        {
            int length = 0;
            for (int shift = 0; shift < 28; shift += 7)
            {
                int b = s.ReadByte();
                if (b < 0) return -1;
                length |= (b & 127) << shift;
                if (b < 128) return length;
            }
            return int.MaxValue;
        }

        private static bool ReadExact(Stream s, byte[] buf)
        {
            int read = 0;
            while (read < buf.Length)
            {
                int n = s.Read(buf, read, buf.Length - read);
                if (n <= 0) return false;
                read += n;
            }
            return true;
        }

        private void WriteLoop(Conn conn)
        {
            try
            {
                foreach (var packet in conn.SendQueue.GetConsumingEnumerable())
                {
                    if (conn.Closed) break;
                    conn.Stream.Write(packet, 0, packet.Length);
                    Interlocked.Add(ref conn.Queued, -packet.Length);
                }
            }
            catch (Exception e)
            {
                Close(conn, e.Message);
            }
        }

        private void Close(Conn conn, string reason)
        {
            lock (_lock)
            {
                if (conn.Closed) return;
                conn.Closed = true;
                _conns.Remove(conn.Id);
            }
            try { conn.SendQueue.CompleteAdding(); } catch { }
            try { conn.Client.Close(); } catch { }
            _events.Enqueue(new Event { Kind = EventKind.Disconnected, Conn = conn.Id, Reason = reason });
        }

        public void Poll(ITransportEvents events)
        {
            while (_events.TryDequeue(out var ev))
            {
                switch (ev.Kind)
                {
                    case EventKind.Connected: events.OnConnected(this, ev.Conn); break;
                    case EventKind.Data: events.OnData(this, ev.Conn, ev.Data); break;
                    case EventKind.Disconnected: events.OnDisconnected(this, ev.Conn, ev.Reason); break;
                }
            }
        }

        private Conn Find(int connection) { lock (_lock) return _conns.TryGetValue(connection, out var conn) ? conn : null; }

        private Conn[] All { get { lock (_lock) return _conns.Values.ToArray(); } }

        public void Send(int connection, byte[] data, int count) => Find(connection)?.Next.Bytes(data, count);

        public void Flush() { foreach (var conn in All) Flush(conn); }

        private void Flush(Conn conn)
        {
            if (conn.Next.Length == 0) return;
            var packet = conn.Next.ToArray();
            conn.Next.Reset();
            if (Interlocked.Add(ref conn.Queued, packet.Length) > MaxQueuedBytes) { Close(conn, "The connection could not keep up."); return; }
            try { conn.SendQueue.Add(packet); } catch (InvalidOperationException) { }
        }

        public void Disconnect(int connection, string reason)
        {
            var conn = Find(connection);
            if (conn != null) CloseSoon(new[] { conn }, reason);
        }

        /// <summary>Lets what was said last, a refusal or a goodbye, out first.</summary>
        private void CloseSoon(Conn[] conns, string reason)
        {
            foreach (var conn in conns) { Flush(conn); try { conn.SendQueue.CompleteAdding(); } catch { } }
            ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(300); foreach (var conn in conns) Close(conn, reason); });
        }

        public void ShutdownSoon()
        {
            _running = false;
            var listener = _listener;
            _listener = null;
            try { listener?.Stop(); } catch { }
            CloseSoon(All, "Shutdown.");
        }
    }
}
