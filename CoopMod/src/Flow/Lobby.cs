using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Management;
using MelonLoader;
using SparkCoop.Core;
using SparkCoop.Net;
using SparkCoop.Sync;
using UI;
using UI.Screens;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SparkCoop.Flow
{
    internal enum Phase : byte { Lobby, ChooseHero, Loading, Playing }

    /// <summary>One player at the table, as everybody sees them.</summary>
    internal sealed class Seat
    {
        public bool Ready;
        /// <summary>This world already has a hero of theirs.</summary>
        public bool HasRecord;
        public string Hero = "";
        public CharacterClass Class;
        public string Look = "";
    }

    /// <summary>
    /// The way from the main menu into the game: lobby, new game or load save, everybody picks a hero and
    /// gets ready, everybody loads. The host decides the phase. Someone who joins later goes through the
    /// same steps by themselves while the others play on.
    /// </summary>
    internal sealed class Lobby : Module
    {
        public static Phase Phase { get; private set; }
        public static bool NewGame { get; private set; }
        /// <summary>The level the host plays or is about to load.</summary>
        public static string Level { get; private set; } = "";
        /// <summary>Host: the game starts when the host is ready, so the host comes last.</summary>
        public static bool OthersReady => Seats.All(s => s.Key == Session.HostId || s.Value.Ready);
        public static readonly SortedDictionary<byte, Seat> Seats = new SortedDictionary<byte, Seat>();
        public static Seat Mine => Seats.TryGetValue(Session.LocalId, out var s) ? s : null;
        /// <summary>Shown full screen while there is nothing to play yet.</summary>
        public static string Curtain { get; set; }

        private ShortSaveFileInfo _save;
        private readonly HashSet<byte> _waitForRecord = new HashSet<byte>(), _afterDeath = new HashSet<byte>();

        public override void Init()
        {
            Session.On(Msg.LobbyState, OnState);
            Session.On(Msg.HeroChosen, (from, r) => Choose(from, r.String(), (CharacterClass)r.Byte(), r.String()));
            Session.On(Msg.SetReady, (from, r) => SetReady(from, r.Bool()));
            Session.On(Msg.LevelChange, OnLevelChange);
            Session.On(Msg.LevelDone, (from, r) => OnLevelDone());
            Session.On(Msg.RunEnded, (from, r) => { if (!Session.IsGuest) return; Level = ""; LetGoOfWorld(r.String()); });
        }

        public override void SessionStarted()
        {
            Phase = Phase.Lobby;
            Level = "";
            Seats.Clear();
            _waitForRecord.Clear();
            _afterDeath.Clear();
            if (Session.IsHost) { Records.Clear(); Seats[Session.HostId] = new Seat(); }
        }

        public override void SessionEnded()
        {
            Curtain = null;
            Level = "";
            Application.backgroundLoadingPriority = ThreadPriority.BelowNormal;
            Seats.Clear();
            // A guest has no world of their own to go on with.
            if (Session.IsGuest)
            {
                Screens.LobbyWindow.Notice = Session.EndReason;
                ToMainMenu();
            }
            else if (LevelPreload.Active) ToMainMenu();
            Phase = Phase.Lobby;
        }

        public override void PlayerJoined(PlayerInfo player)
        {
            if (!Session.IsHost) return;
            Seats[player.Id] = new Seat();
            if (Phase != Phase.Lobby) FindRecord(player);
            Publish();
        }

        public override void PlayerLeft(PlayerInfo player)
        {
            Seats.Remove(player.Id);
            _waitForRecord.Remove(player.Id);
            _afterDeath.Remove(player.Id);
            if (Session.IsHost) Publish();
        }

        /// <summary>The game is going to the main menu already. Without this, leaving and going there would call each other forever.</summary>
        private static bool _onTheWay;

        public static void ToMainMenu()
        {
            Curtain = null;
            if (_onTheWay) return;
            CoopMod.CloseWorld();
            string scene = SceneManager.GetActiveScene().name;
            if (scene.StartsWith("Level") && LevelManager.Instance) LevelManager.LoadMainMenu();
            else if (scene != "StartMenu" || LevelPreload.Active) LeaveHeroScreen();
        }

        private static void LeaveHeroScreen()
        {
            if (CharacterSelection.Instance) Object.Destroy(CharacterSelection.Instance.gameObject);
            CharacterSelection.Instance = null;
            LevelPreload.Drop();
            _menu = SceneManager.LoadSceneAsync("StartMenu");
        }

        // ---------------------------------------------------------------- host: choosing the game

        public void StartNew()
        {
            _save = null;
            NewGame = true;
            Records.Clear();
            Enter(Phase.ChooseHero);
        }

        public void StartFrom(ShortSaveFileInfo save)
        {
            _save = save;
            NewGame = false;
            Records.Clear();
            foreach (var r in Records.InSave(save.FilePath)) Records.Current[r.Key] = r.Value;
            Enter(Phase.ChooseHero);
        }

        public void BackToLobby() => Enter(Phase.Lobby);

        private void Enter(Phase phase)
        {
            Phase = phase;
            Level = phase == Phase.Lobby ? "" : _save != null ? _save.LevelName : "Level1";
            foreach (var p in Session.Players)
            {
                bool hostHero = p.IsHost && phase == Phase.ChooseHero && !NewGame;
                Seats[p.Id] = hostHero ? new Seat { HasRecord = true, Hero = _save.HeroName, Class = _save.CharacterClass } : new Seat();
                if (phase == Phase.ChooseHero && !p.IsHost) FindRecord(p);
            }
            Publish();
            PhaseChanged();
        }

        private static void FindRecord(PlayerInfo player)
        {
            var seat = Seats[player.Id];
            seat.HasRecord = Records.Current.TryGetValue(player.Key, out var record);
            if (!seat.HasRecord) return;
            seat.Hero = record.HeroName;
            seat.Class = record.Data.CharacterClass;
            // Needed when everybody falls before the first save: the level starts over with new heroes.
            seat.Look = JsonUtility.ToJson(record.Data.Appearance);
            seat.Ready = Phase >= Phase.Loading; // Coming back to a running game needs no confirmation.
        }

        // ---------------------------------------------------------------- everybody: hero and ready

        public void ChooseMine(string name, CharacterPreset preset, CharacterAppearance look)
        {
            string json = JsonUtility.ToJson(look);
            Choose(Session.LocalId, name, preset.Class, json);
            if (!Session.IsGuest) return;
            var w = Session.Begin(Msg.HeroChosen);
            w.String(name);
            w.Byte((byte)preset.Class);
            w.String(json);
            Session.Send(w, Session.HostId);
        }

        private void Choose(byte id, string name, CharacterClass heroClass, string look)
        {
            if (!Seats.TryGetValue(id, out var seat) || seat.HasRecord) return;
            seat.Hero = name;
            seat.Class = heroClass;
            seat.Look = look;
            SetReady(id, true);
        }

        public void SetMineReady(bool ready)
        {
            SetReady(Session.LocalId, ready);
            if (!Session.IsGuest) return;
            var w = Session.Begin(Msg.SetReady);
            w.Bool(ready);
            Session.Send(w, Session.HostId);
        }

        private void SetReady(byte id, bool ready)
        {
            if (!Seats.TryGetValue(id, out var seat)) return;
            if (ready && id == Session.HostId && Session.IsHost && !OthersReady) return;
            seat.Ready = ready;
            if (Session.IsHost) Publish();
            if (id == Session.LocalId) LockHeroScreen(ready);
        }

        private static void LockHeroScreen(bool locked)
        {
            if (CharacterSelection.Instance) CharacterSelection.Instance.EventSystemObj.SetActive(!locked);
        }

        // ---------------------------------------------------------------- state for everybody

        private void Publish()
        {
            var w = Session.Begin(Msg.LobbyState);
            w.Byte((byte)Phase);
            w.Bool(NewGame);
            w.String(Level);
            w.Byte((byte)Seats.Count);
            foreach (var s in Seats)
            {
                w.Byte(s.Key); w.Bool(s.Value.Ready); w.Bool(s.Value.HasRecord); w.String(s.Value.Hero); w.Byte((byte)s.Value.Class); w.String(s.Value.Look);
            }
            Session.Send(w);
        }

        private void OnState(byte from, NetReader r)
        {
            if (!Session.IsGuest || from != Session.HostId) return;
            var before = Phase;
            Phase = (Phase)r.Byte();
            NewGame = r.Bool();
            Level = r.String() ?? "";
            Seats.Clear();
            for (int n = r.Byte(); n > 0; n--)
                Seats[r.Byte()] = new Seat { Ready = r.Bool(), HasRecord = r.Bool(), Hero = r.String() ?? "", Class = (CharacterClass)r.Byte(), Look = r.String() ?? "" };
            if (Phase != before) PhaseChanged();
        }

        private void PhaseChanged()
        {
            string scene = SceneManager.GetActiveScene().name;
            var mine = Mine;
            if (mine == null) return;
            switch (Phase)
            {
                case Phase.Lobby:
                    if (scene != "StartMenu" || LevelPreload.Active) ToMainMenu();
                    break;
                case Phase.ChooseHero:
                    if (!mine.HasRecord) ShowHeroScreen();
                    break;
                default:
                    // Joining a game that already runs: choose first, then the world comes.
                    if (Session.IsHost || CoopMod.InWorld || Curtain != null) break;
                    if (!mine.HasRecord && !mine.Ready) ShowHeroScreen();
                    else Curtain = "Waiting for the host's world...";
                    break;
            }
        }

        private static AsyncOperation _heroScreen, _menu;

        /// <summary>Once: a second copy of it would throw away what was chosen so far.</summary>
        private static void ShowHeroScreen()
        {
            bool leaving = _menu != null && !_menu.isDone;
            if ((SceneManager.GetActiveScene().name == "CharacterSelection" && !leaving) || (_heroScreen != null && !_heroScreen.isDone)) return;
            _heroScreen = SceneManager.LoadSceneAsync("CharacterSelection");
        }

        /// <summary>The level is read ahead when nothing else has to be loaded first.</summary>
        private static bool CanPreload()
        {
            if (Level == "" || Mine == null || CoopMod.InWorld || WorldTransfer.Loading || (Session.IsHost && Phase != Phase.ChooseHero)) return false;
            if (_heroScreen != null && !_heroScreen.isDone) return false;
            return Mine.HasRecord || Curtain != null || SceneManager.GetActiveScene().name == "CharacterSelection";
        }

        public override void Update()
        {
            // Behind the curtain nothing has to run smoothly.
            Application.backgroundLoadingPriority = Curtain != null ? ThreadPriority.High : ThreadPriority.BelowNormal;
            if (CanPreload()) LevelPreload.Start(Level);
            if (Session.IsGuest)
            {
                if (Phase >= Phase.Loading && !CoopMod.InWorld && Curtain == null && Mine != null && Mine.Ready) Curtain = "Waiting for the host's world...";
                return;
            }
            if (Phase == Phase.ChooseHero && Seats.Count == Session.PlayerCount && Seats.Values.All(s => s.Ready))
            {
                Phase = Phase.Loading;
                Publish();
                LoadHostWorld();
            }
            if (Phase == Phase.Playing && CoopMod.InWorld && MainChar.Instance && WorldTransfer.Settled)
                foreach (var p in Session.Players.ToArray())
                    if (!p.HasWorld && Seats[p.Id].Ready && !_waitForRecord.Contains(p.Id)) WorldTransfer.SendTo(p, Seats[p.Id], _afterDeath.Remove(p.Id));
        }

        // ---------------------------------------------------------------- the host's level

        private void LoadHostWorld()
        {
            Curtain = "Loading...";
            // It outlives the change of scene, and its last page would show again behind the lifting curtain.
            if (CharacterSelection.Instance) CharacterSelection.Instance.CharacterScreen.SetActive(false);
            Game.GameCompleted = false;
            Game.LoadSaveAfterDeath = false;
            Downed.StillFallen = _save != null && Downed.FellIn(_save.FilePath) ? HeroFlags.Down : HeroFlags.None;
            if (_save == null)
            {
                Game.LoadingType = LoadingType.NewGame;
                SaveGameSystem.CurrentSaveFile = string.Empty;
                Necropolis.Instance.CurrentHero = new BestHero();
                Bestiary.Instance.ResetCurrentKills();
                LevelPreload.Go("Level1");
            }
            else
            {
                Game.LoadingType = LoadingType.LoadFromSave;
                SaveGameSystem.CurrentSaveFile = _save.FilePath;
                LevelPreload.Go(_save.LevelName);
            }
        }

        /// <summary>A level finished loading on the host, by whatever way the game got there.</summary>
        [HarmonyPatch(typeof(LevelManager), nameof(LevelManager.OnLevelFinishedLoading)), RequiredPatch("level loading")]
        private static class LevelLoaded
        {
            private static void Postfix(bool __runOriginal)
            {
                if (!__runOriginal) return;
                if (CoopMod.Session.IsHost) MelonCoroutines.Start(HostReady());
                else if (!CoopMod.Session.Active && Game.LoadingType == LoadingType.NewGame) Records.Clear();
            }
        }

        private static IEnumerator HostReady()
        {
            // The game restores containers and equipment over the first frames.
            for (int i = 0; i < 10; i++) yield return null;
            if (!CoopMod.Session.IsHost || !MainChar.Instance) yield break;
            Curtain = null;
            // On a new level nothing was loaded, yet the game's parts wait for this before they accept a state.
            SaveGameSystem.IsLoaded = true;
            CoopMod.OpenWorld();
            Phase = Phase.Playing;
            CoopMod.Get<Lobby>().Publish();
        }

        /// <summary>Host: this level ends. Guests let go of it and get the next one like someone who just joined.</summary>
        private void CloseLevel(bool keepHeroes, string next)
        {
            if (!Session.IsHost) return;
            Level = next;
            Publish();
            CoopMod.CloseWorld();
            foreach (var p in Session.Players.Where(p => !p.IsHost))
            {
                if (p.HasWorld && keepHeroes) { _waitForRecord.Add(p.Id); Sync.Rest.Travels(p); }
                if (!keepHeroes) _afterDeath.Add(p.Id);
                p.HasWorld = false;
            }
            var w = Session.Begin(Msg.LevelChange);
            w.Bool(keepHeroes);
            w.Bool(next == "");
            Session.Send(w);
        }

        public void RecordArrived(PlayerInfo player) => _waitForRecord.Remove(player.Id);

        private void OnLevelChange(byte from, NetReader r)
        {
            if (Session.IsHost)
            {
                // A guest took the exit: the host's game goes, and with it everybody.
                string level = r.String();
                // Not while the host rests: what they carry lies at the campfire and would stay behind.
                if (CoopMod.InWorld && !Downed.Dreaming && !UserInterface.Instance.SleepingScreen.gameObject.activeSelf) (Object.FindObjectsOfType<Actions.NextLevelAction>().FirstOrDefault(a => (a.ManualLevelName ?? "") == level) ?? new GameObject("CoopExit").AddComponent<Actions.NextLevelAction>()).GotoNextLevel();
                return;
            }
            bool keepHero = r.Bool();
            // After the last level the main menu shows the game's page for it.
            Game.GameCompleted = r.Bool();
            if (!CoopMod.InWorld) return;
            Downed.EndDream();
            if (keepHero) CoopMod.Get<Records>().SendMine();
            LetGoOfWorld(keepHero ? "Travelling..." : "Everybody has fallen.\nBack to the last campfire...");
        }

        /// <summary>Guest: the host looks at the score of this level; here is this player's own.</summary>
        private static void OnLevelDone()
        {
            var ui = UserInterface.Instance;
            if (!Session.IsGuest || !CoopMod.InWorld || ui.SleepingScreen.gameObject.activeSelf || ui.ScoreScreen.gameObject.activeSelf) return;
            ui.HideAllDialogs();
            ui.GameMenu.SetActive(false);
            MainChar.Instance.Character.RemoveAllDebuffs();
            MainChar.Instance.ActionZone.ResetActiveObjects();
            ui.ScoreScreen.Show();
            ui.ScoreScreen.Hint.text = "Waiting for the host to go on.";
        }

        private static void LetGoOfWorld(string curtain)
        {
            UserInterface.Instance.ScoreScreen.gameObject.SetActive(false);
            Session.HoldWorldMessages();
            CoopMod.CloseWorld();
            Curtain = curtain;
            Game.IsPlayerControlLocked = true;
        }

        // ---------------------------------------------------------------- everybody has fallen

        /// <summary>
        /// Host. With a save (Explorer path) all go back to it; without one the level starts over. On the
        /// Survivor path the run is over, like in the game: the save is deleted and new heroes are needed.
        /// </summary>
        public IEnumerator AllFallen()
        {
            bool final = Game.Path == GamePath.Survivor;
            Downed.Forget();
            if (final)
            {
                const string text = "Everybody has fallen.\nThis journey is over.";
                var w = Session.Begin(Msg.RunEnded);
                w.String(text);
                Session.Send(w);
                CoopMod.CloseWorld();
                Level = "";
                Curtain = text;
                Necropolis.Instance.CompleteHero(false);
                SaveGameSystem.DeleteSaveFile();
                yield return new WaitForSecondsRealtime(5f);
                Curtain = null;
                if (Session.IsHost && LevelManager.Instance) LevelManager.LoadMainMenu();
                yield break;
            }
            Curtain = "Everybody has fallen.\nBack to the last campfire...";
            yield return new WaitForSecondsRealtime(3f);
            if (!Session.IsHost || !LevelManager.Instance) yield break;
            bool saved = SaveGameSystem.IsSaveFileValid();
            if (!saved) { Records.Clear(); Necropolis.Instance.CurrentHero = new BestHero(); Bestiary.Instance.ResetCurrentKills(); }
            LevelManager.Instance.ReloadLevel(saved);
        }

        /// <summary>The game keeps the hero, camera and interface between scenes; let them go with this one.</summary>
        public static void MoveToScene()
        {
            var scene = SceneManager.GetActiveScene();
            foreach (var o in new Component[] { UserInterface.Instance, ExperimentalCamera.Instance, MainChar.Instance, SaveGameManager.Instance, RestCamera.Instance })
                if (o) SceneManager.MoveGameObjectToScene(o.gameObject, scene);
        }

        // ---------------------------------------------------------------- hooks into the game's own screens

        [HarmonyPatch(typeof(CharacterSelection), nameof(CharacterSelection.Go)), RequiredPatch("choosing a hero")]
        private static class HeroPicked
        {
            private static bool Prefix(CharacterSelection __instance)
            {
                var session = CoopMod.Session;
                if (!session.Active || __instance.AppearancePanel.IsOpen) return true;
                // The host goes on to difficulty and path, which belong to the world.
                if (session.IsHost && !__instance.GamePathPanel.activeSelf) return true;
                var preset = __instance.GetCharacterPreset(false);
                Game.CharPreset = preset;
                Game.Appearance = __instance.GetCurrentAppearance().Clone();
                Game.CharName = __instance.CharName.text;
                if (session.IsHost)
                {
                    Game.CalendarEvent = __instance.HelloweenModeToggle.gameObject.activeSelf && __instance.HelloweenModeToggle.isOn ? CalendarEvent.Halloween : CalendarEvent.None;
                    Game.Path = __instance.SurvivorModeToggle.isOn ? GamePath.Survivor : GamePath.Explorer;
                    Game.Mode = __instance.GetGameModePreset(false).GameMode;
                }
                CoopMod.Get<Lobby>().ChooseMine(Game.CharName, preset, Game.Appearance);
                return false;
            }
        }

        [HarmonyPatch(typeof(CharacterSelection), nameof(CharacterSelection.Back))]
        private static class NoWayBack
        {
            private static bool Prefix(CharacterSelection __instance)
            {
                var session = CoopMod.Session;
                if (!session.Active || __instance.AppearancePanel.IsOpen) return true;
                var lobby = CoopMod.Get<Lobby>();
                if (Mine != null && Mine.Ready) { if (Phase == Phase.ChooseHero) lobby.SetMineReady(false); return false; }
                if (!__instance.CharacterPanel.activeSelf) return true;
                if (session.IsHost) lobby.BackToLobby(); else session.Leave();
                return false;
            }
        }

        [HarmonyPatch(typeof(Actions.NextLevelAction), nameof(Actions.NextLevelAction.GotoNextLevel)), RequiredPatch("level change")]
        private static class TakeExit
        {
            private static bool Prefix(Actions.NextLevelAction __instance)
            {
                LevelEnds = CoopMod.Session.IsHost;
                if (!CoopMod.Session.IsGuest) return true;
                var w = Session.Begin(Msg.LevelChange);
                w.String(__instance.ManualLevelName ?? "");
                Session.Send(w, Session.HostId);
                UserInterface.Instance.HideControls();
                return false;
            }

            private static void Postfix()
            {
                if (LevelEnds && CoopMod.InWorld && UserInterface.Instance.ScoreScreen.gameObject.activeSelf) Session.Send(Session.Begin(Msg.LevelDone));
                LevelEnds = false;
            }
        }

        /// <summary>Host: the level is over, and like in the game its creatures stop.</summary>
        public static bool LevelEnds { get; private set; }

        [HarmonyPatch(typeof(Actions.NextLevelAction), nameof(Actions.NextLevelAction.Activate)), RequiredPatch("level change")]
        private static class LeaveTogether
        {
            private static bool Prefix(Actions.NextLevelAction __instance) =>
                !CoopMod.InWorld || !Rules.Has(Rule.NearExit) || Avatars.AllNear(__instance.transform.position, "We go on together.");
        }

        /// <summary>The host goes on from the score, and everybody with them.</summary>
        [HarmonyPatch(typeof(ScoreScreen), nameof(ScoreScreen.OnSpace)), RequiredPatch("level change")]
        private static class HostGoesOn { private static bool Prefix() => !CoopMod.Session.IsGuest; }

        [HarmonyPatch(typeof(LevelManager), nameof(LevelManager.LoadNextLevel)), RequiredPatch("level change")]
        private static class NextLevel
        {
            private static void Prefix(string levelName)
            {
                if (string.IsNullOrEmpty(levelName)) levelName = Game.GetLevelNumber() == 4 || Game.IsDemo ? "" : "Level" + (Game.GetLevelNumber() + 1);
                CoopMod.Get<Lobby>().CloseLevel(true, levelName);
            }
        }

        [HarmonyPatch(typeof(LevelManager), nameof(LevelManager.ReloadLevel)), RequiredPatch("coming back after death")]
        private static class Reload
        {
            private static bool Prefix(bool loadFromSave)
            {
                if (CoopMod.Session.IsGuest) return false;
                CoopMod.Get<Lobby>().CloseLevel(false, loadFromSave ? SceneManager.GetActiveScene().name : "Level1");
                return true;
            }
        }

        [HarmonyPatch(typeof(LevelManager), nameof(LevelManager.LoadMainMenu)), RequiredPatch("leaving")]
        private static class MainMenu
        {
            private static void Prefix()
            {
                LevelPreload.Drop();
                var session = CoopMod.Session;
                if (_onTheWay || !session.Active) return;
                // The game's own way out: a guest leaves, a host takes everybody back to the lobby.
                _onTheWay = true;
                try
                {
                    if (session.IsHost) { CoopMod.CloseWorld(); foreach (var p in session.Players) p.HasWorld = p.IsHost; CoopMod.Get<Lobby>().Enter(Phase.Lobby); }
                    else if (Phase != Phase.Lobby && session.EndReason == null) session.Leave();
                }
                finally { _onTheWay = false; }
            }
        }

        /// <summary>The game's loading screen waits for a key. The others would wait with it, and the curtain hides the request.</summary>
        [HarmonyPatch(typeof(LoadingScreen), nameof(LoadingScreen.ShowContinueHint)), RequiredPatch("level change")]
        private static class GoOn { private static void Postfix(LoadingScreen __instance) { if (CoopMod.Session.Active) __instance._isContinueRequested = true; } }

        /// <summary>The world goes on while somebody has a menu open. Only all together can stop it.</summary>
        [HarmonyPatch(typeof(Game), nameof(Game.ApplyPauseState)), RequiredPatch("no pausing")]
        private static class NoPause { private static bool Prefix() => !CoopMod.Session.Active || PauseVote.Applying; }
    }
}
