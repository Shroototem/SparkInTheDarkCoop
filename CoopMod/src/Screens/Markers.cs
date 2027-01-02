using System.Collections.Generic;
using System.Linq;
using SparkCoop.Core;
using SparkCoop.Flow;
using SparkCoop.Net;
using SparkCoop.Sync;
using UI;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;
using Avatar = SparkCoop.Sync.Avatar;

namespace SparkCoop.Screens
{
    /// <summary>The names of the other players above their heads, a faint outline around them, and a small arrow at the edge of the screen for those who are not in view.</summary>
    internal sealed class Markers : Module
    {
        /// <summary>The outline from the outside in: distance in pixels at 1080 lines, and strength. A line with a little glow.</summary>
        private static readonly Vector2[] Rings = { new Vector2(6f, 0.012f), new Vector2(4.5f, 0.03f), new Vector2(3f, 0.06f), new Vector2(1.6f, 0.2f) };
        private const float ArrowSize = 32f, NameSize = 20f;
        /// <summary>Players can walk through each other. This close, an outline would look like the local hero's own.</summary>
        private const float Inside = 0.7f;

        /// <summary>How bright they look, compared to the strengths above. Chosen by the user.</summary>
        private const float Outline = 0.5f, ArrowEdge = 0.75f, ArrowBlack = 0.75f;

        /// <summary>The game blends light in linear steps, the eye does not.</summary>
        private static float Linear(float brightness) => Mathf.Pow(brightness, 2.2f);

        /// <summary>Asking a renderer for its materials makes garbage, so their number is kept.</summary>
        private struct Part { public Renderer Renderer; public int Materials; }

        private static readonly Dictionary<byte, Image> _arrows = new Dictionary<byte, Image>();
        private static readonly Dictionary<byte, Text> _names = new Dictionary<byte, Text>();
        private static readonly Dictionary<byte, Part[]> _bodies = new Dictionary<byte, Part[]>();
        private static readonly List<Part> _visible = new List<Part>(), _own = new List<Part>();
        private static Part[] _hero = new Part[0];
        private static Sprite _arrowEdge, _arrowBlack;
        private static GameObject _root;
        private static RawImage _picture;
        private static RenderTexture _edge;
        private static CommandBuffer _draw;
        private static float _nextBodies;
        private static bool _drawn;

        public override void Init() => Camera.onPostRender += AfterCamera;

        private static bool Wanted => CoopMod.InWorld && Lobby.Curtain == null && MainChar.Instance && Avatars.All.Any() && !UserInterface.Instance.ScoreScreen.gameObject.activeSelf && !PauseMenu.Covers;

        public override void WorldClosing()
        {
            _bodies.Clear();
            foreach (byte id in _names.Keys.Concat(_arrows.Keys).ToArray()) Forget(id);
            if (_root) _root.SetActive(false);
        }

        public override void PlayerLeft(PlayerInfo player) => Forget(player.Id);
        public override void SessionEnded() => FreeEdge();
        private static void FreeEdge() { if (_edge) { _edge.Release(); Object.Destroy(_edge); } _edge = null; }

        private static void Forget(byte id)
        {
            _bodies.Remove(id);
            if (_arrows.TryGetValue(id, out var arrow) && arrow) Object.Destroy(arrow.gameObject);
            if (_names.TryGetValue(id, out var name) && name) Object.Destroy(name.gameObject);
            _arrows.Remove(id);
            _names.Remove(id);
        }

        private static Part[] PartsOf(GameObject body) => body.GetComponentsInChildren<Renderer>().Where(r => r is SkinnedMeshRenderer || r is MeshRenderer).Select(r => new Part { Renderer = r, Materials = r.sharedMaterials.Length }).ToArray();

        public override void LateUpdate()
        {
            if (!_root) { if (!Wanted) return; Build(); }
            // Without a picture of this frame there is nothing to show: another camera is on, like at a campfire.
            bool show = Wanted && _drawn;
            _drawn = false;
            if (_root.activeSelf != show) _root.SetActive(show);
            if (!Wanted || Time.unscaledTime < _nextBodies) return;
            _nextBodies = Time.unscaledTime + 0.5f;
            foreach (var a in Avatars.All) if (a.Root) _bodies[a.Id] = PartsOf(a.Root);
            _hero = PartsOf(MainChar.Instance.gameObject);
        }

        private static void AfterCamera(Camera camera)
        {
            if (!_root || !Wanted || camera != Camera.main || camera.targetTexture) return;
            _drawn = true;
            _visible.Clear();
            _own.Clear();
            bool marked = Rules.Has(Rule.Markers);
            var hero = MainChar.Instance.transform.position;
            foreach (var a in Avatars.All)
            {
                if (!a.Root) continue;
                var at = camera.WorldToViewportPoint(a.Position + Vector3.up);
                bool here = a.Root.activeInHierarchy && !a.Hidden && _bodies.ContainsKey(a.Id);
                Name(a, camera, here);
                Point(a.Id, at, here && marked);
                if (here && marked && InView(at, 0.25f) && (Downed.IsDown || (a.Position - hero).sqrMagnitude > Inside * Inside)) AddShown(_bodies[a.Id], _visible);
            }
            // With nobody in view there is nothing to draw.
            _picture.enabled = _visible.Count > 0;
            if (_visible.Count == 0) return;
            float scale = Screen.height / 1080f;
            if (!_edge || _edge.width != Screen.width || _edge.height != Screen.height)
            {
                FreeEdge();
                _edge = new RenderTexture(Screen.width, Screen.height, 0, RenderTextureFormat.ARGBHalf) { antiAliasing = 4 };
                _picture.texture = _edge;
            }
            _draw.Clear();
            _draw.SetRenderTarget(_edge);
            _draw.ClearRenderTarget(false, true, Color.clear);
            foreach (var ring in Rings)
                for (int i = 0; i < 8; i++)
                {
                    float angle = i * Mathf.PI / 4f, far = ring.x * scale * 2f;
                    Body(camera, new Vector2(Mathf.Cos(angle) * far / Screen.width, Mathf.Sin(angle) * far / Screen.height), ring.y * Linear(Outline));
                }
            // The body itself stays as it is, and so does the local hero in front of or behind it.
            AddShown(_hero, _own);
            _visible.AddRange(_own);
            Body(camera, Vector2.zero, 0f);
            Graphics.ExecuteCommandBuffer(_draw);
        }

        private static void AddShown(Part[] parts, List<Part> to)
        {
            foreach (var part in parts) if (part.Renderer && part.Renderer.enabled && part.Renderer.gameObject.activeInHierarchy) to.Add(part);
        }

        private static bool InView(Vector3 at, float margin) => at.z > 0f && at.x > -margin && at.x < 1f + margin && at.y > -margin && at.y < 1f + margin;

        private static void Body(Camera camera, Vector2 shift, float strength)
        {
            _draw.SetViewProjectionMatrices(camera.worldToCameraMatrix, Matrix4x4.Translate(shift) * camera.projectionMatrix);
            var flat = Flat(strength);
            foreach (var part in _visible)
                for (int m = 0; m < part.Materials; m++) _draw.DrawRenderer(part.Renderer, flat, m, 0);
        }

        private static readonly Dictionary<float, Material> _flats = new Dictionary<float, Material>();

        /// <summary>White of one strength. It comes from a texture, as most shaders mix in the colours of the model: weapons are marked red where blood and poison go.</summary>
        private static Material Flat(float strength)
        {
            if (_flats.TryGetValue(strength, out var m) && m) return m;
            var dot = new Texture2D(1, 1, TextureFormat.RGBAHalf, false, true) { hideFlags = HideFlags.HideAndDontSave };
            dot.SetPixel(0, 0, new Color(strength, strength, strength, 1f));
            dot.Apply();
            return _flats[strength] = new Material(Shader.Find("Unlit/Texture")) { mainTexture = dot, hideFlags = HideFlags.HideAndDontSave };
        }

        // ---------------------------------------------------------------- names

        private static void Name(Avatar a, Camera camera, bool here)
        {
            if (!_names.TryGetValue(a.Id, out var name) || !name)
            {
                name = _names[a.Id] = Overlay.Label("Name", 20, TextAnchor.LowerCenter, _root.transform);
                name.horizontalOverflow = HorizontalWrapMode.Overflow;
                name.verticalOverflow = VerticalWrapMode.Overflow;
                name.rectTransform.sizeDelta = Vector2.zero;
            }
            // Above the head, also when they lie on the floor.
            var at = camera.WorldToViewportPoint(a.Down ? a.Hair.position + Vector3.up * 0.4f : a.Position + Vector3.up * 2.05f);
            bool visible = here && InView(at, 0.05f);
            if (name.gameObject.activeSelf != visible) name.gameObject.SetActive(visible);
            if (!visible) return;
            string text = Session.NameOf(a.Id);
            if (name.text != text) name.text = text;
            int size = Mathf.RoundToInt(NameSize * Screen.height / 1080f);
            if (name.fontSize != size) name.fontSize = size;
            name.rectTransform.anchoredPosition = new Vector2(Mathf.Round((at.x - 0.5f) * Screen.width), Mathf.Round((at.y - 0.5f) * Screen.height));
        }

        // ---------------------------------------------------------------- arrows

        private static void Point(byte id, Vector3 at, bool here)
        {
            if (!_arrows.TryGetValue(id, out var arrow) || !arrow)
            {
                // Black under all of it, so the edge shows on light ground too.
                arrow = Picture("Arrow", _root.transform, _arrowBlack, new Color(0f, 0f, 0f, 1f - Linear(1f - ArrowBlack)));
                Stretch(Picture("Edge", arrow.transform, _arrowEdge, new Color(1f, 1f, 1f, Rings[Rings.Length - 1].y * Linear(ArrowEdge))).rectTransform);
                _arrows[id] = arrow;
            }
            bool outside = here && !InView(at, 0f);
            if (arrow.gameObject.activeSelf != outside) arrow.gameObject.SetActive(outside);
            if (!outside) return;
            var way = new Vector2((at.x - 0.5f) * Screen.width, (at.y - 0.5f) * Screen.height) * (at.z < 0f ? -1f : 1f);
            float scale = Screen.height / 1080f, edge = 46f * scale;
            float reach = Mathf.Min((Screen.width / 2f - edge) / Mathf.Max(Mathf.Abs(way.x), 0.01f), (Screen.height / 2f - edge) / Mathf.Max(Mathf.Abs(way.y), 0.01f));
            arrow.rectTransform.sizeDelta = Vector2.one * ArrowSize * scale;
            arrow.rectTransform.anchoredPosition = way * reach;
            arrow.rectTransform.localRotation = Quaternion.Euler(0f, 0f, Mathf.Atan2(way.y, way.x) * Mathf.Rad2Deg);
        }

        internal static Image Picture(string name, Transform parent, Sprite sprite, Color color)
        {
            var image = new GameObject(name, typeof(Image)).GetComponent<Image>();
            image.transform.SetParent(parent, false);
            image.raycastTarget = false;
            image.sprite = sprite;
            image.color = color;
            return image;
        }

        private static void Stretch(RectTransform r) { r.anchorMin = Vector2.zero; r.anchorMax = Vector2.one; r.offsetMin = r.offsetMax = Vector2.zero; }

        /// <summary>A slim arrowhead with a notch, pointing right: only the line around it, or all of it.</summary>
        private static Sprite DrawArrow(bool filled) => Draw(p =>
        {
            float d = ToArrow(new Vector2(p.x, Mathf.Abs(p.y))) - 0.04f;
            return filled ? d : Mathf.Abs(d);
        });

        private static Sprite _check;
        public static Sprite Check => _check ? _check : _check = Draw(p =>
        {
            Vector2 left = new Vector2(-0.7f, 0f), low = new Vector2(-0.2f, -0.5f), high = new Vector2(0.75f, 0.6f);
            return Mathf.Min(ToLine(p, left, low), ToLine(p, low, high)) - 0.07f;
        });

        /// <summary>White where the distance is small, with a soft edge. The picture goes from -1 to 1 both ways.</summary>
        private static Sprite Draw(System.Func<Vector2, float> distance)
        {
            const int size = 96;
            const float soft = 0.06f;
            var t = new Texture2D(size, size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    var p = new Vector2(x + 0.5f, y + 0.5f) / size * 2f - Vector2.one;
                    float v = Mathf.Clamp01(1f - (distance(p) - 0.07f) / soft);
                    t.SetPixel(x, y, new Color(1f, 1f, 1f, v * v));
                }
            t.Apply();
            return Sprite.Create(t, new Rect(0, 0, size, size), Vector2.one / 2f);
        }

        private static float ToLine(Vector2 p, Vector2 a, Vector2 b) => Vector2.Distance(p, a + (b - a) * Mathf.Clamp01(Vector2.Dot(p - a, b - a) / (b - a).sqrMagnitude));

        /// <summary>Distance to the edge of the arrow's upper half, negative inside. The line between the halves is no edge.</summary>
        private static float ToArrow(Vector2 p)
        {
            Vector2 tip = new Vector2(0.75f, 0f), wing = new Vector2(-0.6f, 0.5f), notch = new Vector2(-0.25f, 0f);
            float Side(Vector2 u, Vector2 v) => (v.x - u.x) * (p.y - u.y) - (v.y - u.y) * (p.x - u.x);
            float d = Mathf.Min(ToLine(p, tip, wing), ToLine(p, wing, notch));
            return Side(tip, wing) > 0f && Side(wing, notch) > 0f ? -d : d;
        }

        private static void Build()
        {
            _draw = new CommandBuffer { name = "Coop outline" };
            _arrowEdge = DrawArrow(filled: false);
            _arrowBlack = DrawArrow(filled: true);

            _root = new GameObject("CoopMarkers", typeof(Canvas));
            Object.DontDestroyOnLoad(_root);
            var canvas = _root.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = -100; // Under everything the game shows.
            _picture = new GameObject("Outline", typeof(RawImage)).GetComponent<RawImage>();
            _picture.transform.SetParent(_root.transform, false);
            _picture.raycastTarget = false;
            // Adds its light to the picture, as it is.
            _picture.material = new Material(Shader.Find("Legacy Shaders/Particles/Additive"));
            _picture.material.SetColor("_TintColor", new Color(0.5f, 0.5f, 0.5f, 0.5f).gamma);
            Stretch(_picture.rectTransform);
        }
    }
}
