using System.Collections.Generic;
using System.Linq;
using System.Text;
using SparkCoop.Core;
using SparkCoop.Flow;
using UI.Screens;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace SparkCoop.Screens
{
    /// <summary>What the mod shows on top of the game: the curtain while a world loads, who is ready on the hero screen, and a line of help.</summary>
    internal static class Overlay
    {
        public static readonly Color Light = new Color(0.818f, 0.83f, 0.827f), Grey = new Color(0.521f, 0.528f, 0.527f);

        /// <summary>A line at the bottom of the screen, or null.</summary>
        public static string Hint;

        private static GameObject _root;
        private static Image _curtain, _picture;
        private static List<Sprite> _pictures;
        private static Text _curtainText, _party, _hint;
        private static float _alpha;

        public static Font GameFont => Resources.FindObjectsOfTypeAll<Font>().FirstOrDefault(f => f.name == "NotoSerif-Regular");

        public static void Tick()
        {
            if (!_root) { if (!GameFont) return; Build(); }
            string curtain = LevelPreload.Dropping ? Lobby.Curtain ?? "Loading..." : CoopMod.Session.Active ? Lobby.Curtain : null;
            _alpha = curtain != null ? 1f : Mathf.MoveTowards(_alpha, 0f, Time.unscaledDeltaTime * 1.2f);
            Show(_curtain.gameObject, _alpha > 0f);
            _curtain.color = new Color(0f, 0f, 0f, _alpha);
            _curtainText.color = new Color(Light.r, Light.g, Light.b, curtain != null ? 1f : 0f);
            _picture.color = new Color(1f, 1f, 1f, _alpha);
            if (curtain != null) SetCurtain(curtain);

            string party = CoopMod.Session.Active && curtain == null && SceneManager.GetActiveScene().name == "CharacterSelection" ? Party() : null;
            Show(_party.gameObject, party != null);
            if (party != null && _party.text != party) _party.text = party;

            string vote = PauseVote.Hint, hint = !CoopMod.InWorld || curtain != null ? "" : Hint == null || vote == null ? Hint ?? vote ?? "" : Hint + "\n" + vote;
            Show(_hint.gameObject, hint != "");
            if (_hint.text != hint) _hint.text = hint;
            // Above the list of keys in the pause menu.
            if (hint != "") _hint.rectTransform.anchoredPosition = new Vector2(0f, PauseMenu.Covers ? 240f : 190f);
        }

        /// <summary>The text with the game's own loading picture of the level to come, laid out like the game does it, or alone when no level follows.</summary>
        private static void SetCurtain(string text)
        {
            _curtainText.text = text;
            int level = LevelPreload.Dropping || Lobby.Level == "" ? 0 : Game.GetLevelNumber(Lobby.Level);
            var picture = level > 0 && level <= _pictures.Count ? _pictures[level - 1] : null;
            if (_picture.sprite == picture) return;
            _picture.sprite = picture;
            _picture.enabled = picture;
            if (picture) Place(_curtainText.rectTransform, new Vector2(0.5f, 0f), new Vector2(0.5f, 0f), new Vector2(0.5f, 0.5f), new Vector2(0f, 160f), new Vector2(1050f, 180f));
            else Place(_curtainText.rectTransform, Vector2.zero, Vector2.one, new Vector2(0.5f, 0.5f), Vector2.zero, Vector2.zero);
        }

        private static string Party()
        {
            var b = new StringBuilder("<color=#AB8941>Party</color>\n");
            foreach (var p in CoopMod.Session.Players)
            {
                Lobby.Seats.TryGetValue(p.Id, out var seat);
                b.Append(p.Name).Append(seat != null && seat.Ready ? "  <color=#7FA86B>ready</color>\n" : "  <color=#858786>choosing</color>\n");
            }
            var mine = Lobby.Mine;
            if (mine != null && mine.Ready) b.Append("\n<color=#858786>Waiting for the others.\nEsc: change your hero</color>");
            else if (CoopMod.Session.IsHost && !Lobby.OthersReady) b.Append("\n<color=#858786>You can start when\neverybody else is ready.</color>");
            return b.ToString();
        }

        private static void Show(GameObject o, bool visible) { if (o.activeSelf != visible) o.SetActive(visible); }

        private static void Build()
        {
            _root = new GameObject("CoopOverlay", typeof(Canvas), typeof(CanvasScaler));
            Object.DontDestroyOnLoad(_root);
            var canvas = _root.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 30000;
            var scaler = _root.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(2304f, 1296f);
            scaler.matchWidthOrHeight = 0.8f;

            _curtain = new GameObject("Curtain", typeof(Image)).GetComponent<Image>();
            Place(_curtain.rectTransform, Vector2.zero, Vector2.one, new Vector2(0.5f, 0.5f), Vector2.zero, Vector2.zero);
            _pictures = Resources.FindObjectsOfTypeAll<LoadingScreenStartMenu>().Select(l => l.BackgroundImages).FirstOrDefault() ?? new List<Sprite>();
            _picture = new GameObject("Picture", typeof(Image)).GetComponent<Image>();
            _picture.transform.SetParent(_curtain.transform, false);
            _picture.preserveAspect = true;
            _picture.enabled = false;
            Place(_picture.rectTransform, Vector2.zero, Vector2.one, new Vector2(0.5f, 0.5f), new Vector2(0f, 104f), new Vector2(0f, -208f));
            _curtainText = Label("Text", 28, TextAnchor.MiddleCenter);
            _curtainText.transform.SetParent(_curtain.transform, false);
            Place(_curtainText.rectTransform, Vector2.zero, Vector2.one, new Vector2(0.5f, 0.5f), Vector2.zero, Vector2.zero);
            _party = Label("Party", 22, TextAnchor.UpperRight);
            Place(_party.rectTransform, Vector2.one, Vector2.one, Vector2.one, new Vector2(-70f, -70f), new Vector2(600f, 500f));
            _hint = Label("Hint", 24, TextAnchor.LowerCenter);
            Place(_hint.rectTransform, new Vector2(0.5f, 0f), new Vector2(0.5f, 0f), new Vector2(0.5f, 0f), new Vector2(0f, 190f), new Vector2(1400f, 120f));
        }

        public static Text Label(string name, int size, TextAnchor anchor, Transform parent = null)
        {
            var text = new GameObject(name, typeof(Text), typeof(Shadow)).GetComponent<Text>();
            text.transform.SetParent(parent ? parent : _root.transform, false);
            text.font = GameFont;
            text.fontSize = size;
            text.color = Light;
            text.alignment = anchor;
            text.raycastTarget = false;
            return text;
        }

        public static void Place(RectTransform r, Vector2 min, Vector2 max, Vector2 pivot, Vector2 at, Vector2 size)
        {
            if (!r.parent) r.SetParent(_root.transform, false);
            r.anchorMin = min; r.anchorMax = max; r.pivot = pivot; r.anchoredPosition = at; r.sizeDelta = size;
        }
    }
}
