using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Management;
using SparkCoop.Core;
using Steamworks;

namespace SparkCoop.Net
{
    /// <summary>
    /// Steam Networking Sockets in peer-to-peer mode. Addresses are SteamID64 strings.
    /// Steam relays the traffic, so nobody needs to open ports, and NAT is handled for us.
    /// Callbacks are dispatched by the game's own SteamAPI.RunCallbacks() in SteamManager.
    /// </summary>
    public sealed class SteamTransport : ITransport
    {
        /// <summary>Port 0 is what everyone takes by default, so another mod may already use it. Steam advises to stay below 1000.</summary>
        private const int VirtualPort = 274;
        private const int MaxMessagesPerPoll = 256;

        private struct PendingEvent
        {
            public bool Connected;
            public uint Conn;
            public string Reason;
        }

        private readonly Callback<SteamNetConnectionStatusChangedCallback_t> _statusCallback;
        private readonly List<PendingEvent> _events = new List<PendingEvent>();
        private readonly HashSet<uint> _open = new HashSet<uint>();
        private readonly IntPtr[] _msgPtrs = new IntPtr[MaxMessagesPerPoll];

        private HSteamListenSocket _listen = HSteamListenSocket.Invalid;
        private HSteamNetPollGroup _pollGroup = HSteamNetPollGroup.Invalid;
        private HSteamNetConnection _outgoing = HSteamNetConnection.Invalid;

        public static bool Available
        {
            get
            {
                try { return SteamManager.Initialized; }
                catch { return false; }
            }
        }

        public SteamTransport()
        {
            _statusCallback = Callback<SteamNetConnectionStatusChangedCallback_t>.Create(OnStatusChanged);
            try { SteamNetworkingUtils.InitRelayNetworkAccess(); }
            catch (Exception e) { Log.Warn("Steam", "InitRelayNetworkAccess failed: " + e.Message); }
        }

        /// <summary>Who is on the other end. Steam vouches for it.</summary>
        public static CSteamID PlayerOf(int connection) =>
            SteamNetworkingSockets.GetConnectionInfo(new HSteamNetConnection((uint)connection), out var info) ? info.m_identityRemote.GetSteamID() : CSteamID.Nil;

        public bool Listen(out string error)
        {
            error = null;
            if (!Available) { error = "Steam is not running."; return false; }
            _listen = SteamNetworkingSockets.CreateListenSocketP2P(VirtualPort, 0, null);
            if (_listen == HSteamListenSocket.Invalid) { error = "Steam refused to open a listen socket."; return false; }
            _pollGroup = SteamNetworkingSockets.CreatePollGroup();
            Log.Info("Steam", "Listening for peer-to-peer connections.");
            return true;
        }

        public bool Connect(string address, out string error)
        {
            error = null;
            if (!Available) { error = "Steam is not running."; return false; }
            if (!ulong.TryParse(address, out ulong steamId)) { error = "Not a Steam ID: " + address; return false; }
            var identity = new SteamNetworkingIdentity();
            identity.SetSteamID64(steamId);
            _outgoing = SteamNetworkingSockets.ConnectP2P(ref identity, VirtualPort, 0, null);
            if (_outgoing == HSteamNetConnection.Invalid) { error = "Steam could not start the connection."; return false; }
            Log.Info("Steam", $"Connecting to {steamId}...");
            return true;
        }

        private void OnStatusChanged(SteamNetConnectionStatusChangedCallback_t cb)
        {
            uint conn = cb.m_hConn.m_HSteamNetConnection;
            bool ours = cb.m_hConn == _outgoing || (_listen != HSteamListenSocket.Invalid && cb.m_info.m_hListenSocket == _listen);
            if (!ours) return;

            switch (cb.m_info.m_eState)
            {
                case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connecting:
                    if (cb.m_hConn != _outgoing)
                    {
                        var result = SteamNetworkingSockets.AcceptConnection(cb.m_hConn);
                        if (result != EResult.k_EResultOK)
                        {
                            SteamNetworkingSockets.CloseConnection(cb.m_hConn, 0, "accept failed", false);
                            Log.Warn("Steam", "AcceptConnection failed: " + result);
                        }
                        else
                        {
                            SteamNetworkingSockets.SetConnectionPollGroup(cb.m_hConn, _pollGroup);
                        }
                    }
                    break;

                case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected:
                    if (_open.Add(conn)) _events.Add(new PendingEvent { Connected = true, Conn = conn });
                    break;

                case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer:
                case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ProblemDetectedLocally:
                    string reason = string.IsNullOrEmpty(cb.m_info.m_szEndDebug) ? cb.m_info.m_eState.ToString() : cb.m_info.m_szEndDebug;
                    SteamNetworkingSockets.CloseConnection(cb.m_hConn, 0, null, false);
                    bool wasOpen = _open.Remove(conn);
                    // A connection that never opened still has to be reported when it was our
                    // outgoing attempt, otherwise the UI sits on "Connecting..." forever.
                    if (wasOpen || cb.m_hConn == _outgoing)
                        _events.Add(new PendingEvent { Connected = false, Conn = conn, Reason = reason });
                    if (cb.m_hConn == _outgoing) _outgoing = HSteamNetConnection.Invalid;
                    break;
            }
        }

        public void Poll(ITransportEvents events)
        {
            if (_events.Count > 0)
            {
                // Copy first: handlers may disconnect, which can queue more events.
                var batch = _events.ToArray();
                _events.Clear();
                foreach (var ev in batch)
                {
                    if (ev.Connected) events.OnConnected(this, (int)ev.Conn);
                    else events.OnDisconnected(this, (int)ev.Conn, ev.Reason);
                }
            }

            // All there is: in a game that hardly draws, like behind another window, the rest would pile up.
            int count = MaxMessagesPerPoll;
            while (count == MaxMessagesPerPoll && _pollGroup != HSteamNetPollGroup.Invalid)
                Drain(events, count = SteamNetworkingSockets.ReceiveMessagesOnPollGroup(_pollGroup, _msgPtrs, MaxMessagesPerPoll));
            count = MaxMessagesPerPoll;
            while (count == MaxMessagesPerPoll && _outgoing != HSteamNetConnection.Invalid)
                Drain(events, count = SteamNetworkingSockets.ReceiveMessagesOnConnection(_outgoing, _msgPtrs, MaxMessagesPerPoll));
        }

        private void Drain(ITransportEvents events, int count)
        {
            for (int i = 0; i < count; i++)
            {
                IntPtr ptr = _msgPtrs[i];
                try
                {
                    var msg = SteamNetworkingMessage_t.FromIntPtr(ptr);
                    uint conn = msg.m_conn.m_HSteamNetConnection;
                    if (!_open.Contains(conn)) continue;
                    var data = new byte[msg.m_cbSize];
                    Marshal.Copy(msg.m_pData, data, 0, data.Length);
                    events.OnData(this, (int)conn, data);
                }
                finally
                {
                    SteamNetworkingMessage_t.Release(ptr);
                }
            }
        }

        public void Send(int connection, byte[] data, int count)
        {
            if (!_open.Contains((uint)connection)) return;
            // Everything in order and complete, like the TCP connection. Steam puts small messages together until Flush.
            int flags = Constants.k_nSteamNetworkingSend_Reliable;
            EResult result;
            unsafe
            {
                fixed (byte* ptr = data)
                {
                    result = SteamNetworkingSockets.SendMessageToConnection(new HSteamNetConnection((uint)connection), (IntPtr)ptr, (uint)count, flags, out _);
                }
            }
            if (result == EResult.k_EResultOK) return;
            // A lost message would leave the two games disagreeing for good.
            Log.Warn("Steam", $"Could not send {count} bytes: {result}.");
            Disconnect(connection, "The connection could not keep up.");
        }

        public void Flush() { foreach (uint conn in _open) SteamNetworkingSockets.FlushMessagesOnConnection(new HSteamNetConnection(conn)); }

        public void Disconnect(int connection, string reason)
        {
            uint conn = (uint)connection;
            // Linger so a final Reject/Kick message still reaches the peer.
            SteamNetworkingSockets.CloseConnection(new HSteamNetConnection(conn), 0, reason, true);
            if (_open.Remove(conn)) _events.Add(new PendingEvent { Connected = false, Conn = conn, Reason = reason });
            if (_outgoing.m_HSteamNetConnection == conn) _outgoing = HSteamNetConnection.Invalid;
        }

        /// <summary>Closed connections linger inside Steam, so a goodbye still gets out.</summary>
        public void ShutdownSoon()
        {
            foreach (uint conn in _open)
                SteamNetworkingSockets.CloseConnection(new HSteamNetConnection(conn), 0, "shutdown", true);
            _open.Clear();
            _events.Clear();
            if (_outgoing != HSteamNetConnection.Invalid)
            {
                SteamNetworkingSockets.CloseConnection(_outgoing, 0, "shutdown", true);
                _outgoing = HSteamNetConnection.Invalid;
            }
            if (_listen != HSteamListenSocket.Invalid)
            {
                SteamNetworkingSockets.CloseListenSocket(_listen);
                _listen = HSteamListenSocket.Invalid;
            }
            if (_pollGroup != HSteamNetPollGroup.Invalid)
            {
                SteamNetworkingSockets.DestroyPollGroup(_pollGroup);
                _pollGroup = HSteamNetPollGroup.Invalid;
            }
            _statusCallback.Dispose();
        }
    }
}
