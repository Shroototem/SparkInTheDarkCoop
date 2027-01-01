using System;
using System.Linq;
using SparkCoop.Core;
using Management;
using SparkCoop.Flow;
using Steamworks;

namespace SparkCoop.Net
{
    /// <summary>
    /// A Steam lobby is what makes "Join Game" and invites appear in the Steam overlay. It only tells a
    /// friend whom to connect to; the game itself runs over <see cref="SteamTransport"/>. It is never public:
    /// Steam lets in friends of those who are inside and those they invite, and the host's settings can narrow that.
    /// </summary>
    internal sealed class SteamLobby : Module
    {
        private const string Tag = "spark_coop";

        private CallResult<LobbyCreated_t> _created;
        private CallResult<LobbyEnter_t> _entered;
        private Callback<GameLobbyJoinRequested_t> _joinRequested;
        private CSteamID _lobby = CSteamID.Nil;
        private ulong _joinHost;
        private bool _ready;

        public bool Open => _lobby.IsValid();

        /// <summary>Every frame until Steam runs; the game starts it by itself a little after the mod.</summary>
        public void Tick()
        {
            if (!_ready)
            {
                if (!Game.IsSteamBuild || !SteamTransport.Available) return;
                _ready = true;
                _created = CallResult<LobbyCreated_t>.Create(OnCreated);
                _entered = CallResult<LobbyEnter_t>.Create(OnEntered);
                _joinRequested = Callback<GameLobbyJoinRequested_t>.Create(e => Enter(e.m_steamIDLobby));
                var args = Environment.GetCommandLineArgs();
                int at = Array.IndexOf(args, "+connect_lobby");
                if (at >= 0 && at + 1 < args.Length && ulong.TryParse(args[at + 1], out ulong id)) Enter(new CSteamID(id));
                Log.Info("Steam", "Friends can join through the Steam overlay.");
            }
            // A game started by an invite first has to get to its main menu.
            if (_joinHost == 0 || Session.State != SessionState.Offline || !UnityEngine.Object.FindObjectOfType<UI.Screens.StartMenu>()) return;
            ulong host = _joinHost;
            _joinHost = 0;
            Screens.LobbyWindow.Open();
            if (!Session.JoinSteam(host, out string error)) Screens.LobbyWindow.Notice = error;
        }

        public override void SessionStarted()
        {
            if (!Session.IsHost || !_ready) return;
            _created.Set(SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, Session.MaxPlayers));
        }

        /// <summary>Host: may this player join? Friends always; friends of other players, if the host allows it, when Steam let them into the lobby.</summary>
        public static bool MayJoin(CSteamID player)
        {
            if (SteamFriends.HasFriend(player, EFriendFlags.k_EFriendFlagImmediate)) return true;
            var lobby = CoopMod.Get<SteamLobby>()._lobby;
            return Rules.Has(Rule.FriendsOfFriends) && lobby.IsValid() && Enumerable.Range(0, SteamMatchmaking.GetNumLobbyMembers(lobby)).Any(i => SteamMatchmaking.GetLobbyMemberByIndex(lobby, i) == player);
        }

        private int _told = -1;

        /// <summary>Host: "Join Game" is only offered by Steam while joining is possible.</summary>
        public override void Update()
        {
            if (!Session.IsHost || !Open) { _told = -1; return; }
            bool open = Session.PlayerCount < Settings.PlayerLimit.Value && (Lobby.Phase < Phase.Loading || Rules.Has(Rule.JoinWhilePlaying));
            if (_told == (open ? 1 : 0)) return;
            _told = open ? 1 : 0;
            SteamMatchmaking.SetLobbyJoinable(_lobby, open);
        }

        public override void SessionEnded() => Leave();

        private void OnCreated(LobbyCreated_t result, bool failed)
        {
            if (failed || result.m_eResult != EResult.k_EResultOK) { Log.Warn("Steam", "Steam did not open a lobby; joining by address still works."); return; }
            var lobby = new CSteamID(result.m_ulSteamIDLobby);
            if (!Session.IsHost) { SteamMatchmaking.LeaveLobby(lobby); return; }
            _lobby = lobby;
            SteamMatchmaking.SetLobbyData(lobby, Tag, "1");
            Log.Info("Steam", "Lobby open.");
        }

        private void Enter(CSteamID lobby)
        {
            bool idle = Session.State == SessionState.Offline && _joinHost == 0;
            if (lobby == _lobby && !idle) return;
            // An attempt that failed leaves its lobby open; without this a second try would do nothing.
            if (idle) Leave();
            _entered.Set(SteamMatchmaking.JoinLobby(lobby));
        }

        private void OnEntered(LobbyEnter_t e, bool failed)
        {
            var lobby = new CSteamID(e.m_ulSteamIDLobby);
            if (failed || e.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
            {
                Screens.LobbyWindow.Notice = "Could not join: that session has ended or is full.";
                return;
            }
            var owner = SteamMatchmaking.GetLobbyOwner(lobby);
            if (owner == SteamUser.GetSteamID() || SteamMatchmaking.GetLobbyData(lobby, Tag) != "1") { SteamMatchmaking.LeaveLobby(lobby); return; }
            if (Session.State != SessionState.Offline) Session.Leave();
            else if (LevelManager.Instance || UI.Screens.CharacterSelection.Instance) Lobby.ToMainMenu();
            _lobby = lobby;
            _joinHost = owner.m_SteamID;
        }

        public void Invite() { if (Open) SteamFriends.ActivateGameOverlayInviteDialog(_lobby); }

        private void Leave()
        {
            if (Open) SteamMatchmaking.LeaveLobby(_lobby);
            _lobby = CSteamID.Nil;
        }
    }
}
