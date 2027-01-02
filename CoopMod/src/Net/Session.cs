using System;
using System.Collections.Generic;
using System.Linq;
using SparkCoop.Core;
using SparkCoop.Flow;
using UnityEngine;

namespace SparkCoop.Net
{
    public enum SessionState { Offline, Connecting, Hosting, Guest }

    public sealed class PlayerInfo
    {
        public byte Id;
        public string Name;
        /// <summary>Recognises a returning player. Known to the host only.</summary>
        public string Key;
        public int PingMs = -1;
        public bool IsLocal;
        /// <summary>Host: the world was sent to this player, so world messages may follow.</summary>
        public bool HasWorld;
        public bool IsHost => Id == Session.HostId;
    }

    /// <summary>
    /// Who is connected, the handshake, and moving messages. Everybody talks to the host only; the host
    /// passes on what is meant for others. A message is: type, sender, receiver, content.
    ///
    /// Joining and leaving can happen at any moment. A player without the world (in the lobby, choosing a
    /// hero, loading) is never sent world messages; from the snapshot on they get all of them, and hold
    /// them back until the world is loaded. So nothing is lost and nothing arrives too early.
    /// </summary>
    public sealed class Session : ITransportEvents
    {
        /// <summary>Goes up when the messages change. The version number only changes when the mod is published, so builds in between are told apart by this.</summary>
        public const ushort Protocol = 12;
        public const byte HostId = 0;
        public const byte All = 255;
        public const byte FirstWorldMsg = 64;
        public const int MaxPlayers = 8;
        private const int HeaderSize = 3;
        /// <summary>A lost connection is usually noticed at once. This is for silence, and a slow PC is silent while it loads a level.</summary>
        private const float TimeoutSeconds = 45f, HandshakeSeconds = 10f, ConnectSeconds = 30f, PingEvery = 3f;

        public delegate void Handler(byte from, NetReader reader);

        private sealed class Peer
        {
            public ITransport Transport;
            public int Connection;
            public PlayerInfo Player;
            public float ConnectedAt, LastHeard;
        }

        private readonly Handler[] _handlers = new Handler[256];
        private readonly List<Peer> _peers = new List<Peer>();
        private readonly SortedDictionary<byte, PlayerInfo> _players = new SortedDictionary<byte, PlayerInfo>();
        private readonly Stack<NetWriter> _pool = new Stack<NetWriter>();
        private readonly List<byte[]> _held = new List<byte[]>();
        private readonly List<ITransport> _transports = new List<ITransport>();
        private float _nextPing, _hostHeard, _connectStarted;
        private bool _gateOpen;

        public SessionState State { get; private set; }
        public byte LocalId { get; private set; } = All;
        public string EndReason { get; private set; }
        /// <summary>Joining stopped because the host has this other version of the mod. The player may insist with <see cref="JoinAnyway"/>.</summary>
        public string OtherVersion { get; private set; }
        private Func<string> _again;
        private bool _insist;

        public bool Active => State == SessionState.Hosting || State == SessionState.Guest;
        public bool IsHost => State == SessionState.Hosting;
        public bool IsGuest => State == SessionState.Guest;
        public IEnumerable<PlayerInfo> Players => _players.Values;
        public int PlayerCount => _players.Count;
        public PlayerInfo Local => Player(LocalId);
        public PlayerInfo Player(byte id) => _players.TryGetValue(id, out var p) ? p : null;
        public string NameOf(byte id) => Player(id)?.Name ?? "?";

        public event Action Started;
        /// <summary>The local player is about to leave on purpose; there is still time to send something.</summary>
        public event Action Leaving;
        public event Action<string> Ended;
        public event Action<PlayerInfo> Joined;
        public event Action<PlayerInfo, string> Left;

        public Session()
        {
            On(Msg.Challenge, OnChallenge);
            On(Msg.Hello, OnHello);
            On(Msg.Welcome, OnWelcome);
            On(Msg.Refuse, (from, r) => { if (!IsHost) End(r.String()); });
            On(Msg.PlayerJoined, OnPlayerJoined);
            On(Msg.PlayerLeft, OnPlayerLeft);
            On(Msg.Ping, OnPing);
            On(Msg.Pong, OnPong);
            On(Msg.Goodbye, (from, r) =>
            {
                string reason = r.String();
                if (IsGuest) End(reason);
                else Drop(PeerOf(from), reason);
            });
        }

        // ---------------------------------------------------------------- start and end

        public bool Host(int port, out string error)
        {
            error = null;
            if (State != SessionState.Offline) { error = "Already in a session."; return false; }
            // Friends come in through Steam, everybody else by address. One of the two is enough.
            if (SteamTransport.Available) Listen(new SteamTransport(), ref error);
            Listen(new TcpTransport(port), ref error);
            if (_transports.Count == 0) return false;
            if (error != null) Log.Warn("Session", error);
            error = null;
            LocalId = HostId;
            _players.Clear();
            _players[HostId] = new PlayerInfo { Id = HostId, Name = Settings.LocalName(), Key = Settings.PlayerKey.Value, IsLocal = true, PingMs = 0, HasWorld = true };
            State = SessionState.Hosting;
            EndReason = null;
            Log.Info("Session", $"Hosting ({string.Join(" and ", _transports.Select(t => t is SteamTransport ? "Steam" : "TCP port " + port).ToArray())}).");
            Raise(Started);
            return true;
        }

        private void Listen(ITransport transport, ref string error)
        {
            if (transport.Listen(out string problem)) { _transports.Add(transport); return; }
            transport.ShutdownSoon();
            error = error == null ? problem : error + " " + problem;
        }

        public bool Join(string address, int defaultPort, out string error) => Join(() => new TcpTransport(defaultPort), address, out error);

        public bool JoinSteam(ulong host, out string error) => Join(() => new SteamTransport(), host.ToString(), out error);

        private bool Join(Func<ITransport> by, string address, out string error)
        {
            _insist = false;
            _again = () => { Connect(by(), address, out string problem); return problem; };
            return Connect(by(), address, out error);
        }

        /// <summary>The player has seen the warning about <see cref="OtherVersion"/>. Returns what went wrong, or null.</summary>
        public string JoinAnyway() { _insist = true; return _again(); }
        public void ForgetOtherVersion() => OtherVersion = null;

        private bool Connect(ITransport transport, string address, out string error)
        {
            error = OtherVersion = null;
            if (State != SessionState.Offline) error = "Already in a session.";
            if (error != null || !transport.Connect(address, out error)) { transport.ShutdownSoon(); return false; }
            _transports.Add(transport);
            _connectStarted = Time.realtimeSinceStartup;
            State = SessionState.Connecting;
            EndReason = null;
            return true;
        }

        /// <summary>Leaves on purpose. The others are told, so they don't have to wait for a timeout.</summary>
        public void Leave(string reason = null)
        {
            if (Active)
            {
                Raise(Leaving);
                var w = Begin(Msg.Goodbye);
                w.String(IsHost ? reason ?? "The host ended the session." : reason ?? "left");
                Send(w, IsHost ? All : HostId);
            }
            End(reason ?? "You left the session.");
        }

        private void End(string reason)
        {
            if (State == SessionState.Offline) return;
            Log.Info("Session", "Session ended: " + reason);
            bool wasActive = Active;
            var transports = _transports.ToArray();
            _transports.Clear();
            // Handlers still see who they were and who was there.
            EndReason = reason;
            if (wasActive) Raise(Ended, reason);
            else if (OtherVersion == null) Screens.LobbyWindow.Notice = reason; // Not let in: say why.
            State = SessionState.Offline;
            _peers.Clear();
            _players.Clear();
            _held.Clear();
            _gateOpen = false;
            LocalId = All;
            foreach (var t in transports) t.ShutdownSoon();
        }

        public void Update()
        {
            if (State == SessionState.Offline) return;
            foreach (var t in _transports.ToArray()) t.Poll(this);
            float now = Time.realtimeSinceStartup;
            if (State == SessionState.Connecting && now - _connectStarted > ConnectSeconds) End("Could not reach the host.");
            else if (State == SessionState.Guest && now - _hostHeard > TimeoutSeconds) End("Lost the connection to the host.");
            else if (State == SessionState.Hosting) UpdateHost(now);
        }

        private void UpdateHost(float now)
        {
            foreach (var peer in _peers.ToArray())
            {
                if (peer.Player == null && now - peer.ConnectedAt > HandshakeSeconds) Drop(peer, "No answer.");
                else if (peer.Player != null && now - peer.LastHeard > TimeoutSeconds) Drop(peer, "lost the connection");
            }
            if (now < _nextPing || _peers.Count == 0) return;
            _nextPing = now + PingEvery;
            var ping = Begin(Msg.Ping);
            ping.Float(now);
            foreach (var p in _players.Values) if (!p.IsHost) { ping.Byte(p.Id); ping.Short((short)Mathf.Clamp(p.PingMs, -1, 9999)); }
            Send(ping);
        }

        // ---------------------------------------------------------------- sending

        public void On(Msg type, Handler handler) => _handlers[(byte)type] = handler;

        /// <summary>A message to fill in and pass to <see cref="Send(NetWriter, byte)"/>.</summary>
        public NetWriter Begin(Msg type)
        {
            var w = _pool.Count > 0 ? _pool.Pop() : new NetWriter(512);
            w.Reset();
            w.Byte((byte)type);
            w.Byte(LocalId);
            w.Byte(All);
            return w;
        }

        /// <summary>
        /// Sends to one player, or to everybody else. Guests can address other guests; the host passes it
        /// on. World messages skip players who don't have the world.
        /// </summary>
        public void Send(NetWriter w, byte to = All, byte except = All)
        {
            w.Buffer[2] = to;
            if (State == SessionState.Hosting) Deliver(w.Buffer, w.Length, to, except);
            else if (State != SessionState.Offline && _peers.Count > 0) SendRaw(_peers[0], w.Buffer, w.Length);
            Discard(w);
        }

        /// <summary>At the end of a frame: what was said in it goes out.</summary>
        public void Flush() { foreach (var t in _transports) t.Flush(); }

        /// <summary>A message that turned out to have nothing to say.</summary>
        public void Discard(NetWriter w) { if (_pool.Count < 8 && w.Buffer.Length <= 65536) _pool.Push(w); }

        private void Deliver(byte[] data, int length, byte to, byte except)
        {
            bool world = data[0] >= FirstWorldMsg;
            for (int i = 0; i < _peers.Count; i++)
            {
                var player = _peers[i].Player;
                if (player == null || player.Id == except || (to != All && player.Id != to) || (world && !player.HasWorld)) continue;
                SendRaw(_peers[i], data, length);
            }
        }

        private static void SendRaw(Peer peer, byte[] data, int length) => peer.Transport.Send(peer.Connection, data, length);

        private Peer PeerOf(ITransport on, int connection) => _peers.FirstOrDefault(p => p.Connection == connection && p.Transport == on);

        // ---------------------------------------------------------------- receiving

        public void OnConnected(ITransport on, int connection)
        {
            float now = Time.realtimeSinceStartup;
            var peer = new Peer { Transport = on, Connection = connection, ConnectedAt = now, LastHeard = now };
            _peers.Add(peer);
            if (State != SessionState.Hosting) { _hostHeard = now; return; }
            var w = Begin(Msg.Challenge);
            w.UShort(Protocol);
            w.String(CoopMod.Version);
            w.String(CoopMod.GameBuild);
            SendRaw(peer, w.Buffer, w.Length);
            Discard(w);
        }

        public void OnDisconnected(ITransport on, int connection, string reason)
        {
            if (State == SessionState.Hosting)
            {
                var peer = PeerOf(on, connection);
                if (peer != null) Remove(peer, "lost the connection");
            }
            else End(State == SessionState.Connecting ? "Could not connect: " + reason : "Lost the connection to the host.");
        }

        public void OnData(ITransport on, int connection, byte[] data)
        {
            if (data.Length < HeaderSize || State == SessionState.Offline) return;
            byte type = data[0], to = data[2];
            if (State != SessionState.Hosting)
            {
                _hostHeard = Time.realtimeSinceStartup;
                if (type >= FirstWorldMsg && !_gateOpen) _held.Add(data); else Dispatch(data);
                return;
            }
            var peer = PeerOf(on, connection);
            if (peer == null) return;
            peer.LastHeard = Time.realtimeSinceStartup;
            // The first thing they say is who they are, and only then.
            if ((peer.Player == null) != (type == (byte)Msg.Hello)) return;
            if (peer.Player == null) { _greeting = peer; Dispatch(data); return; }
            // What a guest still sends about the world after it was reset (a level change) is out of date.
            if (type >= FirstWorldMsg && !peer.Player.HasWorld) return;
            // The sender is who the connection belongs to, whatever the message says.
            data[1] = peer.Player.Id;
            if (to != HostId) Deliver(data, data.Length, to, peer.Player.Id);
            if (to == HostId || to == All) Dispatch(data);
        }

        private void Dispatch(byte[] data)
        {
            byte type = data[0], from = data[1];
            var handler = _handlers[type];
            if (handler == null) return;
            try { handler(from, new NetReader(data, HeaderSize, data.Length - HeaderSize)); }
            catch (NetReadException e) { Log.WarnRateLimited("read-" + type, "Session", $"Malformed {(Msg)type} from {NameOf(from)}: {e.Message}"); }
            catch (Exception e) { Log.WarnRateLimited("handle-" + type, "Session", $"{(Msg)type} from {NameOf(from)} failed: {e}"); }
        }

        /// <summary>Guest: a new world is about to load; what arrives from now on waits for it.</summary>
        public void HoldWorldMessages()
        {
            _gateOpen = false;
            _held.Clear();
        }

        /// <summary>Guest: the world is loaded; catch up on what happened meanwhile, in order.</summary>
        public void ReleaseWorldMessages()
        {
            if (_gateOpen) return;
            _gateOpen = true;
            var held = _held.ToArray();
            _held.Clear();
            foreach (var m in held) Dispatch(m);
        }

        // ---------------------------------------------------------------- handshake

        private Peer _greeting;

        private void OnChallenge(byte _, NetReader r)
        {
            if (State != SessionState.Connecting) return;
            ushort protocol = r.UShort();
            string modVersion = r.String(), build = r.String();
            if (build != CoopMod.GameBuild) { End("The host has another version of the game. Everyone needs the same one."); return; }
            if (!_insist && (protocol != Protocol || modVersion != CoopMod.Version)) { OtherVersion = modVersion ?? "?"; End("The host has another version of the mod."); return; }
            var w = Begin(Msg.Hello);
            w.String(Settings.LocalName());
            w.String(Settings.PlayerKey.Value);
            Send(w, HostId);
        }

        private void OnHello(byte _, NetReader r)
        {
            var peer = _greeting;
            string name = r.String() ?? "Player", key = r.String() ?? "";
            // The same player again: the old connection is dead but has not timed out yet.
            float alive = Time.realtimeSinceStartup - PingEvery * 2f;
            var old = _peers.FirstOrDefault(p => p.Player != null && p.Player.Key == key && key.Length > 0 && p.LastHeard < alive);
            if (old != null) Drop(old, "came back on a new connection");
            // Two games started from one folder share the settings file, and with it the key.
            if (key.Length > 0)
            {
                string shared = key;
                for (int n = 2; key == Settings.PlayerKey.Value || _players.Values.Any(p => p.Key == key); n++) key = shared + "+" + n;
            }
            string why = WhyNot(peer);
            if (why != null)
            {
                var no = Begin(Msg.Refuse);
                no.String(why);
                SendRaw(peer, no.Buffer, no.Length);
                Discard(no);
                Log.Info("Session", $"Refused '{name}': {why}");
                Drop(peer, why);
                return;
            }

            byte id = 1;
            while (_players.ContainsKey(id)) id++;
            var player = new PlayerInfo { Id = id, Name = UniqueName(name.Length > 24 ? name.Substring(0, 24) : name), Key = key };
            peer.Player = player;
            _players[id] = player;

            var w = Begin(Msg.Welcome);
            w.Byte(id);
            w.Byte((byte)_players.Count);
            foreach (var p in _players.Values) { w.Byte(p.Id); w.String(p.Name); }
            Send(w, id);
            var joined = Begin(Msg.PlayerJoined);
            joined.Byte(id);
            joined.String(player.Name);
            Send(joined, All, id);
            Log.Info("Session", $"'{player.Name}' joined as player {id}.");
            Raise(Joined, player);
        }

        /// <summary>The host's settings decide who gets in. Returns what the one who can't is told, or null.</summary>
        private string WhyNot(Peer peer)
        {
            if (_players.Count >= Settings.PlayerLimit.Value) return $"The lobby is full ({Settings.PlayerLimit.Value} players).";
            if (Lobby.Phase >= Phase.Loading && !Rules.Has(Rule.JoinWhilePlaying)) return "The game is already running, and the host does not let anybody join now.";
            if (peer.Transport is SteamTransport && !SteamLobby.MayJoin(SteamTransport.PlayerOf(peer.Connection)))
                return Rules.Has(Rule.FriendsOfFriends) ? "Only friends of the players can join." : "Only Steam friends of the host can join.";
            return null;
        }

        /// <summary>Host: this player has to leave. They can come back unless the host's settings say otherwise.</summary>
        public void Kick(byte id)
        {
            var peer = PeerOf(id);
            if (!IsHost || peer == null) return;
            var w = Begin(Msg.Goodbye);
            w.String("The host removed you from the game.");
            Send(w, id);
            Drop(peer, "removed by the host");
        }

        private string UniqueName(string name)
        {
            string candidate = name;
            for (int n = 2; _players.Values.Any(p => p.Name == candidate); n++) candidate = $"{name} ({n})";
            return candidate;
        }

        private void OnWelcome(byte _, NetReader r)
        {
            if (State != SessionState.Connecting) return;
            LocalId = r.Byte();
            _players.Clear();
            for (int n = r.Byte(); n > 0; n--)
            {
                byte id = r.Byte();
                _players[id] = new PlayerInfo { Id = id, Name = r.String(), IsLocal = id == LocalId };
            }
            State = SessionState.Guest;
            HoldWorldMessages();
            Log.Info("Session", $"Joined as player {LocalId}, {_players.Count} players.");
            Raise(Started);
            foreach (var p in _players.Values.Where(p => !p.IsLocal).ToArray()) Raise(Joined, p);
        }

        private void OnPlayerJoined(byte _, NetReader r)
        {
            byte id = r.Byte();
            if (!IsGuest || _players.ContainsKey(id)) return;
            var player = _players[id] = new PlayerInfo { Id = id, Name = r.String() };
            Raise(Joined, player);
        }

        private void OnPlayerLeft(byte _, NetReader r)
        {
            if (!IsGuest || !_players.TryGetValue(r.Byte(), out var player)) return;
            Raise(Left, player, r.String());
            _players.Remove(player.Id);
        }

        private Peer PeerOf(byte id) => _peers.FirstOrDefault(p => p.Player?.Id == id);

        private void Drop(Peer peer, string reason)
        {
            if (peer == null) return;
            peer.Transport.Disconnect(peer.Connection, reason);
            Remove(peer, reason);
        }

        private void Remove(Peer peer, string reason)
        {
            if (!_peers.Remove(peer) || peer.Player == null) return;
            var player = peer.Player;
            Log.Info("Session", $"'{player.Name}' left: {reason}");
            var w = Begin(Msg.PlayerLeft);
            w.Byte(player.Id);
            w.String(reason);
            Send(w);
            Raise(Left, player, reason);
            _players.Remove(player.Id);
        }

        private void OnPong(byte from, NetReader r)
        {
            var player = Player(from);
            int ms = Mathf.RoundToInt((Time.realtimeSinceStartup - r.Float()) * 1000f);
            if (player != null && ms >= 0) player.PingMs = player.PingMs < 0 ? ms : (player.PingMs * 3 + ms) / 4;
        }

        private void OnPing(byte _, NetReader r)
        {
            var w = Begin(Msg.Pong);
            w.Float(r.Float());
            Send(w, HostId);
            while (r.Remaining > 0)
            {
                var player = Player(r.Byte());
                int ms = r.Short();
                if (player != null) player.PingMs = ms;
            }
        }

        // One failing listener must not keep the others from hearing about it.
        private static void Raise(Action e) => Each(e, d => ((Action)d)());
        private static void Raise<T>(Action<T> e, T a) => Each(e, d => ((Action<T>)d)(a));
        private static void Raise<T, U>(Action<T, U> e, T a, U b) => Each(e, d => ((Action<T, U>)d)(a, b));

        private static void Each(Delegate e, Action<Delegate> call)
        {
            if (e == null) return;
            foreach (var d in e.GetInvocationList())
                try { call(d); } catch (Exception x) { Log.Error("Session", "A session listener failed", x); }
        }
    }
}
