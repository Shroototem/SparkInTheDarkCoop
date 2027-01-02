using System;
using System.Collections.Generic;
using System.Linq;
using Management;
using SparkCoop.Core;
using SparkCoop.Flow;
using SparkCoop.Net;
using SparkCoop.Sync;
using UI;
using UI.Dialogs;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace SparkCoop.Screens
{
    /// <summary>
    /// What co-op adds to the game's pause menu: the players at the top right, where all can vote to pause and the host can remove somebody,
    /// and for the host a page with the rules. Both are made from copies of the game's own menu and settings page.
    /// </summary>
    internal sealed class PauseMenu : Module
    {
        private static readonly Color Gold = new Color(0.67f, 0.536f, 0.256f), Green = new Color(0.498f, 0.659f, 0.42f);

        private static GameObject _button, _party;
        private static Page _page;
        private static string _drawn;
        private static readonly Dictionary<byte, Text> _pings = new Dictionary<byte, Text>();

        private static UserInterface Ui => UserInterface.Instance;

        /// <summary>The pause menu or a settings page is open: names and outlines would shine through.</summary>
        public static bool Covers => Ui.GameMenu.activeSelf || Ui.SettingsDialog.gameObject.activeSelf || (_page && _page.gameObject.activeSelf);

        public override void SessionEnded()
        {
            if (_button) Object.Destroy(_button);
            if (_party) Object.Destroy(_party);
            if (!_page) return;
            Ui.DialogsList.Remove(_page);
            Object.Destroy(_page.gameObject);
        }

        public override void Update()
        {
            if (!Ui || !CoopMod.InWorld) return;
            if (_page && _page.gameObject.activeSelf)
            {
                // The game itself closes it with Escape.
                if (Keyboard.current?.qKey.wasPressedThisFrame == true || Gamepad.current?.buttonEast.wasPressedThisFrame == true) _page.HideDialog();
                return;
            }
            if (!Ui.GameMenu.activeSelf) return;
            if (!_party) Build();
            string now = string.Join("|", Session.Players.Select(p => p.Id + p.Name + Fallen(p) + PauseVote.Agrees(p.Id)).ToArray()) + PauseVote.Paused;
            if (now != _drawn) { _drawn = now; DrawParty(); }
            // These change all the time. New buttons for it could swallow a click.
            foreach (var p in Session.Players) if (_pings.TryGetValue(p.Id, out var ping) && ping.text != PingOf(p)) ping.text = PingOf(p);
        }

        // ---------------------------------------------------------------- the players

        private static bool Fallen(PlayerInfo p) => p.IsLocal ? Downed.IsDown : Avatars.Of(p.Id)?.Down == true;

        private static string PingOf(PlayerInfo p) =>
            p.IsHost ? "Host"
            : !p.IsLocal && Avatars.Of(p.Id) == null ? "Joining"
            : p.PingMs >= 0 ? p.PingMs + " ms" : "";

        private static void Build()
        {
            var menu = Ui.GameMenu.transform;
            _party = new GameObject("CoopPlayers", typeof(RectTransform));
            _party.transform.SetParent(menu, false);
            Overlay.Place((RectTransform)_party.transform, Vector2.one, Vector2.one, Vector2.one, new Vector2(-70f, -70f), new Vector2(560f, 600f));
            _drawn = null;
            if (!Session.IsHost) return;
            var buttons = menu.Find("BUTTONS");
            _button = CopyButton(buttons, "CO-OP SETTINGS", OpenPage);
            _button.transform.SetSiblingIndex(buttons.childCount - 2);
        }

        private static void DrawParty()
        {
            foreach (Transform old in _party.transform) Object.Destroy(old.gameObject);
            _pings.Clear();
            Write("LOBBY", 30, Gold, TextAnchor.MiddleLeft, 0f, 0f, 200f);
            var pause = CopyButton(_party.transform, PauseVote.Paused ? "VOTE TO CONTINUE" : "VOTE TO PAUSE", PauseVote.Vote);
            Overlay.Place((RectTransform)pause.transform, Vector2.up, Vector2.up, Vector2.up, new Vector2(230f, 0f), new Vector2(330f, 44f));
            float y = -62f;
            foreach (var p in Session.Players)
            {
                byte id = p.Id;
                Write(p.Name, 24, Overlay.Light, TextAnchor.MiddleLeft, 0f, y, 330f);
                if (Fallen(p)) Icon(Skull, Ui.NegativeColor, -38f, y);
                if (PauseVote.Agrees(id)) Icon(Markers.Check, Green, -74f, y);
                _pings[id] = Write(PingOf(p), 20, Overlay.Grey, TextAnchor.MiddleRight, 330f, y, 100f);
                if (Session.IsHost && !p.IsLocal)
                {
                    var kick = CopyButton(_party.transform, "KICK", () => Session.Kick(id));
                    Overlay.Place((RectTransform)kick.transform, Vector2.up, Vector2.up, Vector2.up, new Vector2(450f, y), new Vector2(110f, 44f));
                }
                y -= 56f;
            }
        }

        private static Sprite _skull;
        /// <summary>The game's own, from one of its items.</summary>
        private static Sprite Skull => _skull ? _skull : _skull = Resources.FindObjectsOfTypeAll<Sprite>().FirstOrDefault(s => s.name == "Equip_Yargee_Skull");

        /// <summary>Left of a name: the skull beside it, the check mark always further out.</summary>
        private static void Icon(Sprite sprite, Color color, float x, float y) =>
            Overlay.Place(Markers.Picture("Icon", _party.transform, sprite, color).rectTransform, Vector2.up, Vector2.up, Vector2.up, new Vector2(x, y - 9f), new Vector2(26f, 26f));

        private static Text Write(string what, int size, Color color, TextAnchor anchor, float x, float y, float width)
        {
            var text = Object.Instantiate(Ui.GameMenu.transform.Find("PauseText").gameObject, _party.transform).GetComponent<Text>();
            Translated(text.gameObject);
            text.text = what;
            text.fontSize = size;
            text.color = color;
            text.alignment = anchor;
            text.horizontalOverflow = HorizontalWrapMode.Overflow;
            Overlay.Place(text.rectTransform, Vector2.up, Vector2.up, Vector2.up, new Vector2(x, y), new Vector2(width, 44f));
            return text;
        }

        private static GameObject CopyButton(Transform parent, string label, Action action)
        {
            var o = Object.Instantiate(Ui.GameMenu.transform.Find("BUTTONS/btnResumeGame").gameObject, parent);
            o.name = "btnCoop";
            Translated(o);
            o.GetComponentInChildren<Text>(true).text = label;
            LobbyWindow.OnClick(o.GetComponent<Button>(), action);
            return o;
        }

        /// <summary>The game would put its own text back.</summary>
        private static void Translated(GameObject o) { foreach (var t in o.GetComponentsInChildren<LocalizedText>(true)) Object.DestroyImmediate(t); }

        // ---------------------------------------------------------------- the host's page

        /// <summary>One of the game's dialogs, so the game closes it like the others.</summary>
        internal sealed class Page : Dialog
        {
            public override void HideDialog(bool hideControls) { Game.SetGamePause(false); base.HideDialog(hideControls); }
        }

        private static void OpenPage()
        {
            if (!_page) BuildPage();
            Ui.GameMenu.SetActive(false);
            _page.gameObject.SetActive(true);
            foreach (RectTransform part in _page.transform.Find("Panel")) if (part.name.Contains("divider")) Sharpen(part);
        }

        /// <summary>The game's lines are thinner than a pixel. Between two rows of the screen they would not show.</summary>
        private static void Sharpen(RectTransform line)
        {
            float y = line.TransformPoint(line.rect.center).y;
            line.position += Vector3.up * (Mathf.Floor(y) + 0.5f - y);
        }

        private static void BuildPage()
        {
            var o = Object.Instantiate(Ui.SettingsDialog.gameObject, Ui.SettingsDialog.transform.parent);
            o.name = "CoopSettings";
            o.SetActive(false);
            Translated(o);
            foreach (var c in o.GetComponentsInChildren<MonoBehaviour>(true).Where(c => c is SettingsPanel || c is PlayerInput || c is Dialog).ToArray()) Object.DestroyImmediate(c);
            _page = o.AddComponent<Page>();
            Ui.DialogsList.Add(_page);
            var p = o.transform.Find("Panel");

            void At(string name, float x, float y) => ((RectTransform)p.Find(name)).anchoredPosition = new Vector2(x, y);
            void Say(string name, string text) => p.Find(name).GetComponentInChildren<Text>(true).text = text;

            void Choice(string label, string box, float x, string title, string[] options, int now, Action<int> chosen)
            {
                Say(label, title);
                At(label, x, 312f);
                At(box, x, 269f);
                var d = p.Find(box).GetComponent<Dropdown>();
                d.onValueChanged = new Dropdown.DropdownEvent();
                d.options = options.Select(t => new Dropdown.OptionData(t)).ToList();
                d.SetValueWithoutNotify(now);
                d.RefreshShownValue();
                d.onValueChanged.AddListener(i => chosen(i));
            }

            var template = Object.Instantiate(p.Find("Checkbox_Vsync").gameObject, p);
            foreach (var t in p.GetComponentsInChildren<Toggle>(true)) if (t.transform.parent == p) t.gameObject.SetActive(false);
            void Check(Rule rule, float y, string text)
            {
                var box = Object.Instantiate(template, p);
                box.name = rule.ToString();
                box.SetActive(true);
                At(box.name, 48f, y);
                Say(box.name + "/Label", text);
                var t = box.GetComponent<Toggle>();
                t.onValueChanged = new Toggle.ToggleEvent();
                t.SetIsOnWithoutNotify(Rules.Has(rule));
                t.onValueChanged.AddListener(on => Rules.Set(rule, on));
            }

            foreach (string unused in new[] { "AntiAliasing", "Dropdown_Antialiasing", "FPS_Limit_label", "Dropdown_fps_limit", "CameraSensitivityLabel", "CameraSensitivity", "MusicVolume" }) p.Find(unused).gameObject.SetActive(false);
            Say("Title", "CO-OP SETTINGS");
            Choice("Resolution", "Dropdown_Resolution", -170f, "Who can join", new[] { "Steam friends", "Friends of friends" }, Rules.Has(Rule.FriendsOfFriends) ? 1 : 0, i => Rules.Set(Rule.FriendsOfFriends, i == 1));
            Choice("Quality", "Dropdown_Quality", 170f, "Player limit", Enumerable.Range(2, Session.MaxPlayers - 1).Select(n => n + " players").ToArray(), Mathf.Clamp(Settings.PlayerLimit.Value, 2, Session.MaxPlayers) - 2, i => { Settings.PlayerLimit.Value = i + 2; Settings.Save(); });
            Check(Rule.JoinWhilePlaying, 184f, "Players can join while the game is running");
            Check(Rule.Markers, 134f, "Show outlines and arrows for other players");
            At("top_divider (3)", -0.5f, 88f);
            Check(Rule.NearFire, 42f, "All players must be near the campfire to rest");
            Check(Rule.AgreeToWake, -8f, "All players must agree to leave the campfire");
            Check(Rule.NearExit, -58f, "All players must be near the exit to go to the next level");
            At("top_divider (2)", -0.5f, -104f);
            Check(Rule.DropWeapons, -150f, "Fallen players drop their weapon and shield");
            Check(Rule.FriendlyFire, -200f, "Players can hurt each other");
            var note = p.Find("MusicVolumeLabel").GetComponent<Text>();
            note.text = "Only the host sees this page. Changes apply to everybody at once.";
            note.alignment = TextAnchor.MiddleCenter;
            note.color = Overlay.Grey;
            note.fontSize = 16;
            note.rectTransform.sizeDelta = new Vector2(700f, 30f);
            At("MusicVolumeLabel", 0f, -256f);
            At("bottom_divider", -0.5f, 250f);
            At("btnClose", 0.6f, 207f);
            Say("btnClose", "CLOSE [Q]");
            LobbyWindow.OnClick(p.Find("btnClose").GetComponent<Button>(), () => _page.HideDialog());
        }
    }
}
