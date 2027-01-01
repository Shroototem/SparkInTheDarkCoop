using System;
using System.Linq;
using HarmonyLib;
using Management;
using SparkCoop.Core;
using SparkCoop.Flow;
using SparkCoop.Net;
using UI;
using UI.Screens;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace SparkCoop.Screens
{
    /// <summary>
    /// The co-op page of the main menu. It is a copy of the game's own page of saved games, with other rows
    /// and buttons in it, so it looks like the rest of the menu.
    /// </summary>
    internal static class LobbyWindow
    {
        public static string Notice;

        private static StartMenu _menu;
        private static GameObject _panel, _buttonTemplate;
        private static Transform _rows, _buttons;
        private static Text _title, _note;
        private static Color _gold;
        private static readonly Color Warning = new Color(0.847f, 0.314f, 0.235f);
        private static bool _choosingSave, _typing;
        private static string _drawn, _address;

        private static Session Session => CoopMod.Session;
        private static Lobby Lobby => CoopMod.Get<Lobby>();
        private static bool IsOpen => _panel && _menu && !_menu.MenuObj.activeSelf;

        public static void Open()
        {
            if (!_menu) _menu = Object.FindObjectOfType<StartMenu>();
            if (!_menu) return;
            if (!_panel) Build();
            if (IsOpen) return;
            _choosingSave = false;
            _drawn = null;
            _address = _address ?? Settings.LastAddress.Value;
            _menu.LogoImage.color = _menu.DarkColor;
            _menu.MenuObj.SetActive(false);
            _menu.StartCoroutine(_menu.ShowingBlur(_panel));
        }

        private static void Close()
        {
            Listen(false);
            Object.Destroy(_panel);
            _panel = null;
            Notice = null;
            _menu.ShowMenu();
        }

        /// <summary>Copies the page once per visit to the main menu.</summary>
        private static void Build()
        {
            var original = _menu.ContinueGamePanel;
            _panel = Object.Instantiate(original.gameObject, original.transform.parent);
            _panel.name = "CoopPanel";
            _panel.SetActive(false);
            var page = _panel.GetComponent<ContinueGamePanel>();
            _rows = page.ItemsPanel.transform;
            _buttons = page.LoadBtn.transform.parent;
            _title = _panel.transform.Find("Title").GetComponent<Text>();
            _note = page.SaveFolderPathText;
            _gold = _title.color;
            _buttonTemplate = Object.Instantiate(page.LoadBtn.gameObject, _panel.transform);
            _buttonTemplate.SetActive(false);
            Object.DestroyImmediate(page.SaveDeletionConfirmation.gameObject);
            Object.DestroyImmediate(page);
            foreach (var c in _panel.GetComponentsInChildren<PlayerInput>(true)) Object.DestroyImmediate(c);
            foreach (var c in _panel.GetComponentsInChildren<LocalizedText>(true)) Object.DestroyImmediate(c);
            Clear(_rows);
            Clear(_buttons);
            _note.fontSize = 20;
            _note.color = Overlay.Grey;
            _note.alignment = TextAnchor.MiddleCenter;
            ((RectTransform)_buttons).sizeDelta = new Vector2(1060f, 82f);
        }

        private static void Clear(Transform t)
        {
            for (int i = t.childCount - 1; i >= 0; i--) Object.DestroyImmediate(t.GetChild(i).gameObject);
        }

        // ---------------------------------------------------------------- every frame

        public static void Tick()
        {
            // After the game's own page for a finished game the menu shows up, and the lobby is still there.
            if (Session.Active && _menu && _menu.MenuObj.activeInHierarchy) Open();
            if (!IsOpen || !_panel.activeSelf) { Listen(false); return; }
            var keyboard = Keyboard.current;
            Listen(Session.State == SessionState.Offline && Session.OtherVersion == null);
            if (keyboard != null)
            {
                if (_typing && keyboard.ctrlKey.isPressed && keyboard.vKey.wasPressedThisFrame) _address = Clean(_address + GUIUtility.systemCopyBuffer);
                if (keyboard.escapeKey.wasPressedThisFrame) { Back(); return; }
                if (_typing && keyboard.enterKey.wasPressedThisFrame) { Join(); return; }
            }
            string state = Describe();
            if (state == _drawn) return;
            _drawn = state;
            Draw();
        }

        private static void Listen(bool on)
        {
            if (on == _typing || Keyboard.current == null) return;
            _typing = on;
            if (on) Keyboard.current.onTextInput += Type; else Keyboard.current.onTextInput -= Type;
        }

        private static void Type(char c)
        {
            if (c == '\b') { if (_address.Length > 0) _address = _address.Substring(0, _address.Length - 1); }
            else _address = Clean(_address + c);
        }

        private static string Clean(string s)
        {
            s = new string((s ?? "").Where(c => c > ' ' && c < 127).ToArray());
            return s.Length > 100 ? s.Substring(0, 100) : s;
        }

        /// <summary>Everything that is on the page; it is drawn again when this changes.</summary>
        private static string Describe() => string.Join("|", new[]
        {
            Session.State.ToString(), Notice, Session.OtherVersion, Rules.Has(Rule.FriendsOfFriends).ToString(), _address, _choosingSave.ToString(), Lobby.Phase.ToString(), CoopMod.Get<SteamLobby>().Open.ToString(),
            // Reading the saves takes a moment, so that page is not drawn again for somebody's ping.
            _choosingSave ? "" : string.Join(",", Session.Players.Select(p => p.Name + p.PingMs / 10 + (Lobby.Seats.TryGetValue(p.Id, out var s) ? s.Ready + s.Hero + s.HasRecord : "")).ToArray()),
        });

        private static void Back()
        {
            if (Session.OtherVersion != null) Session.ForgetOtherVersion();
            else if (_choosingSave) _choosingSave = false;
            else if (Session.State == SessionState.Offline) Close();
            else if (Session.IsHost && Lobby.Phase == Phase.ChooseHero) Lobby.BackToLobby();
        }

        // ---------------------------------------------------------------- the page

        private static void Draw()
        {
            Clear(_rows);
            Clear(_buttons);
            _note.text = Notice ?? "";
            _title.color = _gold;
            if (PatchLoader.Problem != null)
            {
                _title.text = "CO-OP";
                _note.text = PatchLoader.Problem;
                Button("Close", Close);
            }
            else if (Session.OtherVersion != null) DrawWarning();
            else if (Session.State == SessionState.Offline)
            {
                _title.text = "CO-OP";
                var row = Row("Host's address", _address + "<color=#AB8941>|</color>");
                row.Date.text = "";
                if (Notice == null) _note.text = SteamTransport.Available ? "Friends can also join from the Steam overlay: Shift+Tab, then Join Game." : "Type the address of the host, then press Join.";
                Button("Host", () => { Notice = null; if (!Session.Host(Settings.Port.Value, out string error)) Notice = error; });
                Button("Join", Join);
                Button("Close", Close);
            }
            else if (Session.State == SessionState.Connecting)
            {
                _title.text = "CONNECTING...";
                Button("Cancel", () => { Session.Leave(); Notice = null; });
            }
            else if (_choosingSave) DrawSaves();
            else DrawParty();
        }

        /// <summary>Different versions of the mod don't understand all of each other's messages.</summary>
        private static void DrawWarning()
        {
            string theirs = Session.OtherVersion;
            bool older = Version.TryParse(theirs, out var host) && host < new Version(CoopMod.Version);
            bool same = theirs == CoopMod.Version;
            _title.text = same ? "WARNING: NOT THE SAME BUILD OF THE MOD" : older ? "WARNING: THE HOST'S MOD IS OUTDATED" : "WARNING: YOUR MOD IS OUTDATED";
            _title.color = Warning;
            _note.text = "";
            Centered(Row("Things will most likely break unless " + (same ? "both update!" : older ? "the host updates!" : "you update!"), (same ? "The version number is the same, but one of you has a newer build." : older ? "The host needs version " + CoopMod.Version + " of the mod to play together." : "You need version " + theirs + " of the mod to play together.")), 32, 24, Warning);
            Centered(Row("The host has version " + theirs, "You have version " + CoopMod.Version), 24, 24, Overlay.Light);
            Button("Go Back", Session.ForgetOtherVersion);
            Button("Join Anyway", () => Notice = Session.JoinAnyway());
        }

        private static void DrawParty()
        {
            bool choosing = Lobby.Phase == Phase.ChooseHero;
            _title.text = choosing ? "GET READY" : "LOBBY";
            foreach (var p in Session.Players)
            {
                Lobby.Seats.TryGetValue(p.Id, out var seat);
                string hero = seat != null && !string.IsNullOrEmpty(seat.Hero) ? NamingHelper.GetClassName(seat.Class) + " " + seat.Hero : choosing ? "Choosing a hero" : p.IsHost ? "Host" : "In the lobby";
                var row = Row(p.Name, hero);
                row.Time.text = p.IsLocal || p.PingMs < 0 ? "" : p.PingMs + " ms";
                row.Date.text = !choosing ? "" : seat != null && seat.Ready ? "<color=#7FA86B>Ready</color>" : "Not ready";
            }
            if (choosing)
            {
                bool ready = Lobby.Mine != null && Lobby.Mine.Ready;
                bool wait = Session.IsHost && !Lobby.OthersReady;
                if (Notice == null) _note.text = wait ? "You can start when everybody else is ready." : Session.IsHost ? "Everybody is ready." : "The host starts when everybody is ready.";
                if (!wait) Button(Session.IsHost ? "Start" : ready ? "Not ready" : "Ready", () => Lobby.SetMineReady(!ready));
                if (Session.IsHost) Button("Back", Lobby.BackToLobby);
            }
            else if (Session.IsHost)
            {
                if (Notice == null) _note.text = "Wait for your friends, then start. They can also join later.";
                Button("New Game", () => Lobby.StartNew());
                if (SaveGameSystem.HasAnySaveFile()) Button("Load Save", () => _choosingSave = true);
            }
            else if (Notice == null) _note.text = "The host chooses a new game or a saved one.";
            if ((Session.IsHost || Rules.Has(Rule.FriendsOfFriends)) && CoopMod.Get<SteamLobby>().Open) Button("Invite", () => CoopMod.Get<SteamLobby>().Invite());
            Button("Leave", () => { Session.Leave(); Notice = null; });
        }

        private static void DrawSaves()
        {
            _title.text = "LOAD SAVE";
            foreach (string path in SaveGameSystem.GetSaveFileList())
            {
                var save = SaveGameSystem.GetShortSaveFileInfo(path);
                if (save == null) continue;
                var row = Row("", "");
                row.Icon.gameObject.SetActive(true);
                row.SetItem(save);
                row.DeleteBtn.gameObject.SetActive(false);
                var others = Records.InSave(path).Values.Select(r => r.PlayerName).ToArray();
                if (others.Length > 0) row.Title.text += "  <color=#858786>with " + string.Join(", ", others) + "</color>";
                var button = row.GetComponent<Button>();
                button.interactable = true;
                OnClick(button, () => { _choosingSave = false; Lobby.StartFrom(save); });
            }
            Button("Back", () => _choosingSave = false);
        }

        private static void Join()
        {
            Notice = null;
            Settings.LastAddress.Value = _address;
            Settings.Save();
            if (string.IsNullOrEmpty(_address)) Notice = "Type the host's address first.";
            else if (!Session.Join(_address, Settings.Port.Value, out string error)) Notice = error;
        }

        private static LoadGameItem Row(string title, string text)
        {
            var row = Object.Instantiate(_menu.ContinueGamePanel.LoadGameItemPrefab, _rows).GetComponent<LoadGameItem>();
            row.gameObject.SetActive(true);
            row.Icon.gameObject.SetActive(false);
            row.HalloweenIcon.gameObject.SetActive(false);
            row.DeleteBtn.gameObject.SetActive(false);
            row.Title.text = title;
            row.Title.fontSize = row.Description.fontSize = 18;
            row.Description.text = text;
            row.Time.text = row.Date.text = "";
            var area = (RectTransform)row.Title.transform.parent;
            area.sizeDelta = new Vector2(area.sizeDelta.x + 60f, area.sizeDelta.y);
            row.GetComponent<Button>().interactable = false;
            var colors = row.GetComponent<Button>().colors;
            colors.disabledColor = colors.normalColor;
            row.GetComponent<Button>().colors = colors;
            return row;
        }

        /// <summary>Big text in the middle of its box, instead of a list entry.</summary>
        private static void Centered(LoadGameItem row, int title, int description, Color color)
        {
            var area = (RectTransform)row.Title.transform.parent;
            area.anchoredPosition = Vector2.zero;
            area.sizeDelta = new Vector2(0f, 90f);
            foreach (var t in new[] { row.Title, row.Description })
            {
                t.alignment = TextAnchor.MiddleCenter;
                t.resizeTextForBestFit = false;
                t.horizontalOverflow = HorizontalWrapMode.Overflow;
                t.verticalOverflow = VerticalWrapMode.Overflow;
                t.color = color;
            }
            row.Title.fontSize = title;
            row.Description.fontSize = description;
            row.Title.rectTransform.anchoredPosition = new Vector2(0f, 18f);
            row.Description.rectTransform.anchoredPosition = new Vector2(0f, -18f);
        }

        private static void Button(string label, Action action)
        {
            var button = Object.Instantiate(_buttonTemplate, _buttons);
            button.SetActive(true);
            button.GetComponentInChildren<Text>(true).text = label;
            OnClick(button.GetComponent<Button>(), action);
        }

        internal static void OnClick(Button button, Action action)
        {
            button.onClick = new Button.ButtonClickedEvent();
            button.onClick.AddListener(() =>
            {
                SoundManager.Instance.PlayAudioItem2D(SoundManager.Instance.ButtonClick);
                action();
            });
        }

        // ---------------------------------------------------------------- the main menu

        [HarmonyPatch(typeof(StartMenu), nameof(StartMenu.Start)), RequiredPatch("main menu")]
        private static class MenuOpened
        {
            private static void Prefix(out bool __state) => __state = Game.GameCompleted;

            private static void Postfix(StartMenu __instance, bool __state)
            {
                _menu = __instance;
                _panel = null;
                var button = Object.Instantiate(__instance.NewGameButton.gameObject, __instance.NewGameButton.transform.parent);
                button.name = "btnCoop";
                button.transform.SetSiblingIndex(__instance.ContinueGameButton.transform.GetSiblingIndex() + 1);
                foreach (var c in button.GetComponentsInChildren<LocalizedText>(true)) Object.DestroyImmediate(c);
                button.GetComponentInChildren<Text>(true).text = "Co-op";
                OnClick(button.GetComponent<Button>(), Open);
                if (!__state && (Session.Active || Notice != null)) Open();
            }
        }

        /// <summary>Escape on the co-op page is handled by the page.</summary>
        [HarmonyPatch(typeof(StartMenu), nameof(StartMenu.ShowMenu))]
        private static class StayOpen { private static bool Prefix() => !IsOpen; }
    }
}
