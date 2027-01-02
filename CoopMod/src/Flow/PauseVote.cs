using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using SparkCoop.Core;
using SparkCoop.Net;
using SparkCoop.Screens;
using SparkCoop.Sync;
using UI;
using UnityEngine;

namespace SparkCoop.Flow
{
    /// <summary>
    /// The world stands still once all players have agreed to it in the pause menu, and goes on once all have agreed
    /// to that. It is the game's own pause, at the same time for everybody. The host counts.
    /// </summary>
    internal sealed class PauseVote : Module
    {
        public static bool Paused { get; private set; }
        /// <summary>This pause was agreed on. Every other one is held back while others play, see <see cref="Lobby"/>.</summary>
        public static bool Applying { get; private set; }

        /// <summary>Everybody who is in the world, and whether they agree to change it.</summary>
        private static readonly SortedDictionary<byte, bool> _votes = new SortedDictionary<byte, bool>();

        public static bool Agrees(byte id) => _votes.TryGetValue(id, out bool yes) && yes;

        /// <summary>A line for the bottom of the screen, or null. The pause menu shows who has voted.</summary>
        public static string Hint
        {
            get
            {
                if (_votes.Count == 0 || PauseMenu.Covers) return null;
                string[] ready = _votes.Where(v => v.Value).Select(v => Session.NameOf(v.Key)).ToArray(), missing = _votes.Where(v => !v.Value).Select(v => Session.NameOf(v.Key)).ToArray();
                string state = Paused ? "The game is paused. " : "", what = Paused ? "to go on" : "to pause";
                if (Agrees(Session.LocalId)) return state + "Waiting for " + string.Join(", ", missing) + " to agree " + what + ".";
                if (ready.Length > 0) return state + string.Join(", ", ready) + (ready.Length > 1 ? " want " : " wants ") + what + ". You can agree in the pause menu.";
                return Paused ? state + "It goes on when everybody agrees in the pause menu." : null;
            }
        }

        public override void Init()
        {
            Session.On(Msg.PauseVote, (from, r) => { if (Session.IsHost) Set(from, r.Bool()); });
            Session.On(Msg.PauseState, OnState);
        }

        /// <summary>The game stands still while the Steam overlay is open. Whoever joins from there would stay like that, in front of a black hero screen.</summary>
        public override void SessionStarted() => Apply(false);
        public override void WorldClosing() { Freeze(false); _votes.Clear(); }
        public override void PlayerGotWorld(PlayerInfo player) => Tell(player.Id);

        public static void Vote()
        {
            bool yes = !Agrees(Session.LocalId);
            if (Session.IsHost) { Set(Session.HostId, yes); return; }
            var w = Session.Begin(Msg.PauseVote);
            w.Bool(yes);
            Session.Send(w, Session.HostId);
        }

        public override void Update()
        {
            if (!CoopMod.InWorld) return;
            if (Session.IsHost && (Voters().Count() != _votes.Count || Voters().Any(id => !_votes.ContainsKey(id)))) Count();
            if (!Paused || !ExperimentalCamera.Instance) return;
            // The game blurs the picture behind a menu bit by bit, and stands still itself.
            var blur = ExperimentalCamera.Instance.BlurVolume;
            bool menu = PauseMenu.Covers || UserInterface.Instance.DialogsList.Any(d => d.gameObject.activeSelf);
            blur.weight = Mathf.MoveTowards(blur.weight, menu ? 1f : 0f, Time.unscaledDeltaTime * 4f);
        }

        // ---------------------------------------------------------------- host: counting

        private static IEnumerable<byte> Voters() => Session.Players.Where(p => p.IsHost || Avatars.Of(p.Id) != null).Select(p => p.Id);

        private static void Set(byte id, bool yes)
        {
            if (!CoopMod.InWorld) return;
            _votes[id] = yes;
            Count();
        }

        private static void Count()
        {
            var all = Voters().ToArray();
            foreach (byte gone in _votes.Keys.Except(all).ToArray()) _votes.Remove(gone);
            foreach (byte id in all) if (!_votes.ContainsKey(id)) _votes[id] = false;
            if (_votes.Values.All(v => v))
            {
                foreach (byte id in all) _votes[id] = false;
                Freeze(!Paused);
            }
            Tell(Session.All);
        }

        private static void Tell(byte to)
        {
            var w = Session.Begin(Msg.PauseState);
            w.Bool(Paused);
            w.Byte((byte)_votes.Count);
            foreach (var v in _votes) { w.Byte(v.Key); w.Bool(v.Value); }
            Session.Send(w, to);
        }

        // ---------------------------------------------------------------- everybody

        private static void OnState(byte from, NetReader r)
        {
            if (!Session.IsGuest || !CoopMod.InWorld) return;
            Freeze(r.Bool());
            _votes.Clear();
            for (int n = r.Byte(); n > 0; n--) { byte id = r.Byte(); _votes[id] = r.Bool(); }
        }

        private static void Freeze(bool on)
        {
            if (Paused == on) return;
            Paused = on;
            Log.Info("Pause", on ? "Everybody agreed: the game is paused." : "The game goes on.");
            Apply(on);
        }

        private static void Apply(bool on)
        {
            Applying = true;
            try { Game._steamOverlayPauseRequested = false; Game.SetGamePause(on); }
            finally { Applying = false; }
        }

        /// <summary>Nothing can be taken, used or dropped while the world stands still.</summary>
        [HarmonyPatch(typeof(UserInterface), nameof(UserInterface.CheckAvailability)), RequiredPatch("pausing")]
        private static class NoInventory { private static void Postfix(ref bool __result) { if (Paused) __result = false; } }
    }
}
