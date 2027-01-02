using System.Collections.Generic;
using System.Linq;
using Actions;
using HarmonyLib;
using Management;
using SparkCoop.Core;
using SparkCoop.Flow;
using SparkCoop.Net;
using UI;
using UI.Screens;
using UnityEngine;

namespace SparkCoop.Sync
{
    /// <summary>
    /// Everybody who stands must be at the campfire, then all rest at the same time. The fallen are
    /// brought there at 1 health and rest too. They get up together, once everybody has chosen to. The host can
    /// switch both off: then those who are near rest while the others go on, and everybody gets up alone. The host
    /// saves when its own rest is over, and again when the last guest is done.
    /// </summary>
    internal sealed class Rest : Module
    {
        /// <summary>Host: guests who are still resting.</summary>
        private static readonly HashSet<byte> _waitFor = new HashSet<byte>();
        /// <summary>Host: guests on their way to the campfire between two levels.</summary>
        private static readonly HashSet<byte> _travelling = new HashSet<byte>();
        /// <summary>Host: who wants to get up.</summary>
        private static readonly HashSet<byte> _agreed = new HashSet<byte>();
        private static bool _resting, _remote, _savePending;
        /// <summary>This player: the campfire screen is open, they want to get up, everybody is getting up, and the game may close the screen.</summary>
        private static bool _onScreen, _mine, _leaving, _go;
        private static string _description;
        private static float _giveUp;
        /// <summary>Where the one who started the rest stood. Around the campfire itself there can be walls.</summary>
        private static Vector3 _startedAt;

        public override void Init()
        {
            Session.On(Msg.Rest, OnRest);
            Session.On(Msg.RestDone, (from, r) => Done(from));
            Session.On(Msg.Wake, OnWake);
        }

        public override void WorldReady()
        {
            Clear();
            if (!LevelManager.Instance.InitialSleepingPlace) _travelling.Clear();
        }

        public override void WorldClosing() { Clear(); _travelling.Clear(); }
        public static void Travels(PlayerInfo player) => _travelling.Add(player.Id);
        public override void PlayerLeft(PlayerInfo player) => Done(player.Id);
        private static void Clear() { _waitFor.Clear(); _agreed.Clear(); _resting = _savePending = _onScreen = _mine = _leaving = false; }

        public override void Update()
        {
            if (CoopMod.InWorld) WatchScreen();
            if (!_resting) return;
            // A rest that a creature interrupted ends without a save, as soon as none of its screens is open.
            var ui = UserInterface.Instance;
            if (ui.SleepingScreen.gameObject.activeSelf || ui.DreamScreen.gameObject.activeSelf || ui.Blackscreen.gameObject.activeSelf) _giveUp = Time.time + 2f;
            else if (Time.time > _giveUp) Finished();
        }

        private static void Begin(SleepingPlace place)
        {
            _resting = true;
            _giveUp = Time.time + 5f;
            if (Session.IsHost) WaitForGuests();
            if (_remote) return;
            var w = Session.Begin(Msg.Rest);
            w.String(place.GetComponent<SaveableObject>().GetUniqueID());
            w.Bool(place._isSafeSleeping);
            Session.Send(w);
        }

        private static void WaitForGuests()
        {
            _waitFor.Clear();
            foreach (var a in Avatars.All) if (Session.Player(a.Id) != null) _waitFor.Add(a.Id);
        }

        private static void OnRest(byte from, NetReader r)
        {
            var o = Items.Find(r.String());
            bool safe = r.Bool();
            var place = o ? o.GetComponent<SleepingPlace>() : null;
            if (Session.IsGuest && !place)
            {
                // Not resting, so the host must not wait for this one.
                CoopMod.Get<Records>().SendMine();
                Session.Send(Session.Begin(Msg.RestDone), Session.HostId);
            }
            if (!place || _resting) return;
            var hero = MainChar.Instance;
            if (!Rules.Has(Rule.NearFire) && !Downed.IsDown && (hero.transform.position - place.transform.position).sqrMagnitude > Rules.Near * Rules.Near)
            {
                // Too far away to rest with them.
                if (Session.IsHost) { WaitForGuests(); _savePending = true; }
                else { CoopMod.Get<Records>().SendMine(); Session.Send(Session.Begin(Msg.RestDone), Session.HostId); }
                return;
            }
            UserInterface.Instance.HideAllDialogs();
            place._isSafeSleeping = safe;
            place.GetDangerLevel();
            _startedAt = Avatars.LastPosition(from) ?? place.transform.position;
            _remote = true;
            try { place.StartSleep(); }
            finally { _remote = false; }
        }

        private static void Finished()
        {
            if (!_resting) return;
            _resting = false;
            if (Session.IsGuest) Session.Send(Session.Begin(Msg.RestDone), Session.HostId);
            else if (_agreed.Count > 0) CheckAgreed();
        }

        private static void Done(byte id)
        {
            bool waited = _travelling.Remove(id) | _waitFor.Remove(id);
            if (Session.IsHost && _agreed.Count > 0) CheckAgreed();
            if (!waited || _waitFor.Count + _travelling.Count > 0 || !_savePending || _resting) return;
            _savePending = false;
            if (Session.IsHost && CoopMod.InWorld) SaveGameSystem.SaveGame(showNotification: false);
        }

        /// <summary>
        /// The game wants to save. Guests hand their hero to the host instead. The host saves at once, so nothing is
        /// lost if it quits now, and once more with the guests as they are after their rest.
        /// </summary>
        public static bool MaySave()
        {
            if (!Session.Active) return true;
            // Reading a grimoire saves in the middle of a rest.
            bool screen = UserInterface.Instance && UserInterface.Instance.SleepingScreen.gameObject.activeSelf;
            if (Session.IsGuest)
            {
                if (CoopMod.InWorld && MainChar.Instance) CoopMod.Get<Records>().SendMine();
                if (!screen) Finished();
                return false;
            }
            if (!screen) Finished();
            _savePending = CoopMod.InWorld && _waitFor.Count + _travelling.Count > 0;
            return true;
        }

        // ---------------------------------------------------------------- getting up together

        private static void WatchScreen()
        {
            var screen = UserInterface.Instance.SleepingScreen;
            bool on = screen.gameObject.activeSelf;
            if (on && !_onScreen)
            {
                // The rest between two levels starts here.
                _resting = true;
                _giveUp = Time.time + 5f;
                _mine = _leaving = false;
                _description = screen.Description.text;
                if (Session.IsGuest) Agree(false);
            }
            _onScreen = on;
            // Who starts a book is not done yet.
            if (on && _mine && UserInterface.Instance.GrimoireScreen.IsReading) Agree(false);
        }

        private static void Agree(bool yes)
        {
            _mine = yes;
            if (Session.IsGuest)
            {
                var w = Session.Begin(Msg.Wake);
                w.Bool(yes);
                Session.Send(w, Session.HostId);
                return;
            }
            if (yes) _agreed.Add(Session.HostId); else _agreed.Remove(Session.HostId);
            CheckAgreed();
        }

        /// <summary>Host: everybody gets up when all who rest have agreed; until then they see who is missing.</summary>
        private static void CheckAgreed()
        {
            var all = new HashSet<byte>(_waitFor.Concat(_travelling));
            if (_resting) all.Add(Session.HostId);
            _agreed.IntersectWith(all);
            if (all.Count == 0) return;
            var w = Session.Begin(Msg.Wake);
            w.Byte((byte)all.Count);
            foreach (byte id in all) { w.Byte(id); w.Bool(_agreed.Contains(id)); }
            Session.Send(w);
            var ready = all.Where(_agreed.Contains).ToArray();
            var missing = all.Except(ready).ToArray();
            if (missing.Length == 0) _agreed.Clear();
            Show(ready, missing);
        }

        private static void OnWake(byte from, NetReader r)
        {
            if (Session.IsHost)
            {
                _travelling.Remove(from);
                _waitFor.Add(from);
                if (r.Bool()) _agreed.Add(from); else _agreed.Remove(from);
                CheckAgreed();
                return;
            }
            var ready = new List<byte>();
            var missing = new List<byte>();
            for (int i = r.Byte(); i > 0; i--) { byte id = r.Byte(); (r.Bool() ? ready : missing).Add(id); }
            Show(ready, missing);
        }

        private static void Show(ICollection<byte> ready, ICollection<byte> missing)
        {
            var screen = UserInterface.Instance.SleepingScreen;
            if (!_onScreen || _leaving || !screen.gameObject.activeSelf) return;
            string line = "";
            if (missing.Count == 0)
            {
                _mine = false;
                if (UserInterface.Instance.GrimoireScreen.IsReading) return;
                _leaving = _go = true;
                try { screen.HideScreen(); }
                finally { _go = false; }
            }
            else if (_mine) line = "Waiting for " + Names(missing) + ".";
            else if (ready.Count > 0) line = "Ready to get up: " + Names(ready) + ".";
            screen.Description.text = line == "" ? _description : _description + "\n<color=#AB8941>" + line + "</color>";
        }

        private static string Names(IEnumerable<byte> ids) => string.Join(", ", ids.Select(Session.NameOf).ToArray());

        /// <summary>The button that ends the rest says that this player is ready; pressed again, that they are not.</summary>
        [HarmonyPatch(typeof(SleepingScreen), nameof(SleepingScreen.HideScreen)), RequiredPatch("resting together")]
        private static class AskToGetUp
        {
            private static bool Prefix()
            {
                if (!CoopMod.InWorld || _go || !Rules.Has(Rule.AgreeToWake) || UserInterface.Instance.GrimoireScreen.IsReading) return true;
                if (_onScreen && !_leaving) Agree(!_mine);
                return false;
            }
        }

        // ---------------------------------------------------------------- hooks

        [HarmonyPatch(typeof(SleepingPlace), nameof(SleepingPlace.Activate)), RequiredPatch("resting together")]
        private static class AllTogether
        {
            private static bool Prefix(SleepingPlace __instance)
            {
                return !CoopMod.InWorld || !Rules.Has(Rule.NearFire) || Avatars.AllNear(__instance.transform.position, "We rest together.");
            }
        }

        /// <summary>The game wants some time between two rests. Somebody who has fallen does not have to wait for that.</summary>
        [HarmonyPatch(typeof(MainChar), nameof(MainChar.HasRestCooldown))]
        private static class NoWaitForFallen { private static void Postfix(ref bool __result) { if (__result && CoopMod.InWorld && Avatars.All.Any(a => a.Down)) __result = false; } }

        [HarmonyPatch(typeof(SleepingPlace), nameof(SleepingPlace.StartSleep)), RequiredPatch("resting together")]
        private static class Start
        {
            private static bool Prefix(SleepingPlace __instance)
            {
                if (!CoopMod.InWorld) return true;
                if (_resting || (Downed.IsDown && !_remote)) return false;
                Begin(__instance);
                return true;
            }
        }

        /// <summary>The screen is black.</summary>
        [HarmonyPatch(typeof(SleepingPlace), nameof(SleepingPlace.MiddleSleep)), RequiredPatch("resting together")]
        private static class FallenRestToo { private static void Prefix() { if (CoopMod.InWorld) Downed.StandForRest(_startedAt); } }

        /// <summary>What a dangerous rest does to the world is rolled once, by the host. Guests always rest.</summary>
        [HarmonyPatch(typeof(SleepingPlace), nameof(SleepingPlace.RestTypeSelection)), RequiredPatch("resting together")]
        private static class Dangers
        {
            private static bool Prefix()
            {
                if (!CoopMod.InWorld || Session.IsHost) return true;
                var hero = MainChar.Instance.Character;
                hero.RepairHealthAndStamina();
                hero.GetSpec(CharSpecType.Tiredness).CurrentValue = 0f;
                Game.AddHours(4);
                UserInterface.Instance.Blackscreen.ScreenFromBlack(SleepingPlace.UsualRest);
                return false;
            }
        }
    }
}
