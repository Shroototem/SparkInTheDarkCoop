using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Actions;
using HandItems;
using HarmonyLib;
using Management;
using SparkCoop.Core;
using SparkCoop.Flow;
using SparkCoop.Net;
using UI;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SparkCoop.Sync
{
    [Flags]
    internal enum HeroFlags : byte { None = 0, Down = 1, Ignored = 2, ScoutLamp = 4, Running = 8, Jumping = 16, Resting = 32, Hidden = 64, Sneaking = 128 }

    /// <summary>Another player's hero in this world: the game's own hero doll, dressed and moved like theirs.</summary>
    internal sealed class Avatar
    {
        public byte Id;
        public GameObject Root;
        public CharacterBase Character;
        public AnimLink Anim;
        public Light Light;
        public readonly MotionBuffer Motion = new MotionBuffer();
        public HeroFlags Flags = HeroFlags.Hidden;
        public float Noiseless;

        public Transform[] Points;
        public GameObject[] Worn;
        public string[] WornKeys, Ids, Prefabs;
        public CharacterClass Class;
        public string Appearance = "";
        public int Bits;
        public byte Bolts = 255;
        /// <summary>Host: whom they watch while they are down.</summary>
        public byte Watches = 255;
        public readonly HeroBodyShape.State Shape = new HeroBodyShape.State();
        public Vector3 Pos;
        public float Yaw;
        public GameObject Body, Quiver;
        public GameObject[] Hands;
        public PlayerHead[] Heads;
        public Transform Hair, Bones;
        /// <summary>Which of the things they wear are poisoned, one bit for each.</summary>
        public int Poisoned;
        /// <summary>What they wear and hold, for the sounds of it.</summary>
        public SkillType Armor;
        public readonly HeroSounds.Weight[] Swings = new HeroSounds.Weight[3];
        /// <summary>For the plates on the floor, which count who stands on them. Far below the world, where it touches nothing.</summary>
        public Collider Feet;

        public bool Down => (Flags & HeroFlags.Down) != 0;
        public bool Hidden => (Flags & HeroFlags.Hidden) != 0;
        public Vector3 Position => Root.transform.position;
    }

    /// <summary>Sends where the local hero is, how it looks and moves, and shows the others.</summary>
    internal sealed class Avatars : Core.Module
    {
        private static readonly Dictionary<byte, Avatar> _all = new Dictionary<byte, Avatar>();
        private static readonly HashSet<Animator> _animators = new HashSet<Animator>();

        /// <summary>What the others know about the local hero. Only differences are sent.</summary>
        private AnimLink _mine;
        private readonly string[] _slots = new string[11];
        private string _person, _outfit, _lamp;
        private Vector3 _pos;
        private float _yaw;
        private int _flags, _vitals;
        private static bool _tellAll;

        public static IEnumerable<Avatar> All => _all.Values;
        public static Avatar Of(byte id) => _all.TryGetValue(id, out var a) && a.Root ? a : null;
        public static Avatar Of(CharacterBase character) => _all.Values.FirstOrDefault(a => a.Character == character);
        /// <summary>Null for the fallen, who may lie in an abyss, and for those in a tunnel: then their record knows better.</summary>
        public static Vector3? LastPosition(byte id) => Of(id) is Avatar a && !a.Down && !a.Hidden ? a.Position : (Vector3?)null;

        /// <summary>Is everybody who stands near this place? If not, the hero says who is missing.</summary>
        public static bool AllNear(Vector3 at, string why)
        {
            var missing = All.Where(a => a.Root && !a.Down && (a.Hidden || (a.Position - at).sqrMagnitude > Rules.Near * Rules.Near)).Select(a => Session.NameOf(a.Id)).ToArray();
            if (missing.Length > 0) UserInterface.Instance.HeroSpeech.SaySpeech(why + " Not here yet: " + string.Join(", ", missing) + ".");
            return missing.Length == 0;
        }

        public override void Init()
        {
            Session.On(Msg.HeroLook, OnLook);
            Session.On(Msg.HeroPose, OnPose);
            Session.On(Msg.HeroAnim, (from, r) => Of(from)?.Anim.Apply(r));
        }

        public override void WorldReady() => _tellAll = true;
        public override void WorldClosing() { foreach (byte id in _all.Keys.ToArray()) Remove(id); }
        public override void PlayerLeft(PlayerInfo player) => Remove(player.Id);
        public override void PlayerGotWorld(PlayerInfo player) => _tellAll = true;

        private static void Remove(byte id)
        {
            if (!_all.TryGetValue(id, out var a)) return;
            _all.Remove(id);
            // Off first: until it is gone its animation would act on the local hero.
            if (a.Root) { a.Root.SetActive(false); Object.Destroy(a.Root); }
            if (a.Anim != null) _animators.Remove(a.Anim.Animator);
        }

        // ---------------------------------------------------------------- the local hero

        public override void LateUpdate()
        {
            if (!CoopMod.InWorld || !MainChar.Instance) return;
            foreach (var a in _all.Values) Show(a);
            if (Session.PlayerCount < 2) return;
            if (CoopMod.OnBeat(5)) StandInTheirLight();

            var hero = MainChar.Instance;
            bool all = _tellAll;
            _tellAll = false;
            if (all || CoopMod.OnBeat(5)) SendLook(hero, all);
            if (all || CoopMod.OnBeat(2)) SendPose(hero, all);
            if (!all && !CoopMod.OnBeat()) return;
            if (_mine == null || _mine.Animator != hero._animator)
            {
                _mine = new AnimLink(hero._animator);
                // Which way the player steers; the hero leans into it gradually, here and there.
                _mine.Aim["Direction"] = () => MainChar.Instance.x;
                _mine.Aim["Speed"] = () => MainChar.Instance.y;
                all = true;
            }
            var w = Session.Begin(Msg.HeroAnim);
            if (_mine.Collect(w, all)) Session.Send(w); else Session.Discard(w);
        }

        /// <summary>The lantern of somebody else holds back the darkness like one's own, as far as it shines. It fades within two seconds, so four looks a second are enough.</summary>
        private static void StandInTheirLight()
        {
            var hero = MainChar.Instance.Character;
            if (hero.IsDead || Downed.IsDown || hero.LightLevel >= 2f) return;
            var eyes = MainChar.Instance.transform.position + Vector3.up * 1.5f;
            foreach (var a in _all.Values)
            {
                if (!a.Root || !a.Root.activeSelf || !a.Light.enabled) continue;
                var lamp = a.Position + Vector3.up * 1.5f;
                if ((lamp - eyes).sqrMagnitude > a.Light.range * a.Light.range || Physics.Linecast(lamp, eyes, LayerMask.GetMask(Layers.Walls, Layers.Doors))) continue;
                hero.LightLevel = 2f;
                return;
            }
        }

        private void SendPose(MainChar hero, bool all)
        {
            var c = hero.Character;
            bool resting = UserInterface.Instance.SleepingScreen.gameObject.activeSelf;
            var flags = HeroFlags.None;
            if (Downed.IsDown || (c.IsDead && !Downed.Dreaming)) flags |= HeroFlags.Down;
            if (hero.IgnoredForEnemy || resting || c.IsDead) flags |= HeroFlags.Ignored;
            var lamp = hero.GetLamp();
            if (lamp && lamp.LampMode == LampMode.On && lamp.Type == LampType.Scout) flags |= HeroFlags.ScoutLamp;
            if (c.IsRunning) flags |= HeroFlags.Running;
            if (c.IsJumping) flags |= HeroFlags.Jumping;
            if (resting) flags |= HeroFlags.Resting;
            if ((TransitionWay.Instance && TransitionWay.Instance.Camera.enabled) || (Downed.InAbyss && hero.GetComponent<Rigidbody>().isKinematic)) flags |= HeroFlags.Hidden;
            if (hero.IsSneakingState()) flags |= HeroFlags.Sneaking;
            // Creatures only ask whether it is dark, dim or lit around somebody.
            int light = c.LightLevel <= 0f ? 0 : c.LightLevel <= 2f ? 1 : 2;
            int noiseless = Mathf.Clamp(Mathf.RoundToInt(c.GetNoiseless(hero.GetArmor()) * 5f), 0, 255), health = Mathf.CeilToInt(Mathf.Clamp(c.GetHealthPercent(), 0f, 100f) / 10f);
            int vitals = light | health << 2 | noiseless << 8;

            var pos = hero.transform.position;
            float yaw = hero.transform.eulerAngles.y;
            bool moved = all || (pos - _pos).sqrMagnitude > 0.0006f, turned = all || Mathf.Abs(Mathf.DeltaAngle(yaw, _yaw)) > 2f;
            bool flagged = all || (int)flags != _flags, changed = all || vitals != _vitals;
            if (!moved && !turned && !flagged && !changed) return;
            var w = Session.Begin(Msg.HeroPose);
            w.Byte((byte)((moved ? 1 : 0) | (turned ? 2 : 0) | (flagged ? 4 : 0) | (changed ? 8 : 0)));
            if (moved) { _pos = pos; w.Place(pos); }
            if (turned) { _yaw = yaw; w.Yaw(yaw); }
            if (flagged) { _flags = (int)flags; w.Byte((byte)flags); }
            if (changed) { _vitals = vitals; w.UShort((ushort)vitals); }
            Session.Send(w);
        }

        private static Transform[] PointsOf(MainChar h) => new[] { h.ArmorPoint, h.RightHandPoint, h.LeftHandPoint, h.LampPoint, h.CrossbowPoint, h.TwoHandWeaponPoint, h.ShieldPoint, h.OnehandSwordPoint, h.AxeHammerPoint, h.RightWeaponPoint, h.LeftWeaponPoint };

        [Flags]
        private enum Look : ushort { Slots = 0x07FF, Person = 0x0800, Outfit = 0x1000, Lamp = 0x2000, All = 0x8000 }

        /// <summary>What they wear and hold. Every item exists in every game, so its id is enough; only what changed is sent.</summary>
        private void SendLook(MainChar hero, bool all)
        {
            var points = PointsOf(hero);
            var ids = new string[points.Length];
            var prefabs = new string[points.Length];
            Look changed = all ? Look.All : 0;
            for (int i = 0; i < points.Length; i++)
            {
                HandItem item = null;
                foreach (Transform child in points[i])
                    if (child.gameObject.activeSelf && (item = child.GetComponent<HandItem>())) break;
                ids[i] = Items.IdOf(item) ?? "";
                prefabs[i] = ids[i] != "" ? ItemData.PrefabOf(item.GetComponent<SaveableObject>()) : "";
                if (all || ids[i] != _slots[i]) changed |= (Look)(1 << i);
                _slots[i] = ids[i];
            }
            string appearance = JsonUtility.ToJson(Game.Appearance ?? CharacterAppearance.FromPreset(Game.CharPreset));
            string person = hero.Class + appearance;
            if (all || person != _person) { changed |= Look.Person; _person = person; }

            int bits = hero.Body.activeSelf ? 1 : 0;
            for (int i = 0; i < hero.Hands.Count && i < 4; i++) if (hero.Hands[i].activeSelf) bits |= 2 << i;
            if (hero.GetArmor() && hero.GetArmor().IsHelmetEnabled) bits |= 32;
            byte bolts = hero.Quiver.gameObject.activeSelf ? (byte)hero.Quiver.Bolts.Count(b => b.activeSelf) : (byte)255;
            int poisoned = 0;
            for (int i = 0; i < ids.Length; i++) if (ids[i] != "" && Items.Find(ids[i])?.GetComponent<Weapon>() is Weapon weapon && weapon.IsPoisoned()) poisoned |= 1 << i;
            string outfit = bits + "/" + bolts + "/" + poisoned;
            if (all || outfit != _outfit) { changed |= Look.Outfit; _outfit = outfit; }

            var lamp = hero.GetLamp();
            bool lit = lamp && lamp.LampMode == LampMode.On;
            var color = lit ? (Color32)lamp.PointLight.color : new Color32();
            byte intensity = lit ? (byte)Mathf.Clamp(lamp._originalIntensity * 20f, 1f, 255f) : (byte)0, range = lit ? (byte)Mathf.Clamp(lamp.GetTargetRange() * 4f, 0f, 255f) : (byte)0;
            string light = lit ? color + "/" + intensity + "/" + range : "";
            if (all || light != _lamp) { changed |= Look.Lamp; _lamp = light; }
            if (changed == 0) return;

            var w = Session.Begin(Msg.HeroLook);
            w.UShort((ushort)changed);
            for (int i = 0; i < ids.Length; i++) if ((changed & (Look)(1 << i)) != 0) { w.String(ids[i]); if (ids[i] != "") w.String(prefabs[i]); }
            if ((changed & Look.Person) != 0) { w.Byte((byte)hero.Class); w.String(appearance); }
            if ((changed & Look.Outfit) != 0) { w.Byte((byte)bits); w.Byte(bolts); w.UShort((ushort)poisoned); }
            if ((changed & Look.Lamp) != 0) { w.Byte(intensity); if (lit) { w.Byte(color.r); w.Byte(color.g); w.Byte(color.b); w.Byte(range); } }
            Session.Send(w);
        }

        // ---------------------------------------------------------------- the others

        private static void OnPose(byte from, NetReader r)
        {
            var a = Of(from);
            if (a == null) return;
            int parts = r.Byte();
            if ((parts & 1) != 0) a.Pos = r.Place();
            if ((parts & 2) != 0) a.Yaw = r.Yaw();
            if ((parts & 4) != 0) a.Flags = (HeroFlags)r.Byte();
            var c = a.Character;
            if ((parts & 8) != 0)
            {
                int vitals = r.UShort();
                c.LightLevel = (vitals & 3) * 1.5f;
                a.Noiseless = (vitals >> 8) / 5f;
                var health = c.GetSpec(CharSpecType.Health);
                if (health != null) { if (health.MaxValue <= 0f) health.MaxValue = 100f; health.CurrentValue = health.MaxValue * (vitals >> 2 & 63) / 10f; }
            }
            c.IsRunning = (a.Flags & HeroFlags.Running) != 0;
            c.IsJumping = (a.Flags & HeroFlags.Jumping) != 0;
            c.IsDead = a.Down;
            if ((parts & 7) == 0) return;
            var pos = a.Pos;
            float yaw = a.Yaw;
            if ((a.Flags & HeroFlags.Resting) != 0) SeatAtFire(a, ref pos, ref yaw);
            a.Motion.Add(pos, yaw);
        }

        /// <summary>The game has one seat at a campfire. Everybody sees themselves in it, and the others around the fire.</summary>
        private static void SeatAtFire(Avatar a, ref Vector3 pos, ref float yaw)
        {
            var at = pos;
            var place = Object.FindObjectsOfType<SleepingPlace>().OrderBy(s => (s.RestPlayerPoint.position - at).sqrMagnitude).FirstOrDefault();
            if (!place) return;
            int seat = 1 + _all.Values.Count(o => o.Id < a.Id && (o.Flags & HeroFlags.Resting) != 0);
            float turn = (seat % 2 == 1 ? 1f : -1f) * 55f * ((seat + 1) / 2);
            var fire = place.BonfireActive.transform.position;
            var offset = Quaternion.Euler(0f, turn, 0f) * (pos - fire);
            pos = new Vector3(fire.x + offset.x, pos.y, fire.z + offset.z);
            yaw += turn;
        }

        private static void Show(Avatar a)
        {
            if (!a.Root) return;
            bool visible = !a.Hidden && a.Motion.Any;
            if (a.Root.activeSelf != visible) { a.Root.SetActive(visible); if (visible) a.Anim.Restore(); }
            if (!visible || !a.Motion.Get(out var pos, out float yaw)) return;
            a.Root.transform.SetPositionAndRotation(pos, Quaternion.Euler(0f, yaw, 0f));
            a.Anim.Keep();
        }

        private static void OnLook(byte from, NetReader r)
        {
            var player = Session.Player(from);
            if (player == null || !CoopMod.InWorld) return;
            var changed = (Look)r.UShort();
            var a = Of(from);
            if (a == null)
            {
                if ((changed & Look.All) == 0) return; // They do not know yet that we are here.
                Remove(from);
                a = _all[from] = Make(from);
                _tellAll = true; // And they need to know how we look.
            }
            for (int i = 0; i < a.Ids.Length; i++) if ((changed & (Look)(1 << i)) != 0) { a.Ids[i] = r.String() ?? ""; a.Prefabs[i] = a.Ids[i] != "" ? r.String() : ""; }
            if ((changed & Look.Person) != 0) { a.Class = (CharacterClass)r.Byte(); a.Appearance = r.String(); }
            if ((changed & Look.Outfit) != 0) { a.Bits = r.Byte(); a.Bolts = r.Byte(); a.Poisoned = r.UShort(); }
            if ((changed & Look.Lamp) != 0)
            {
                a.Light.intensity = r.Byte() / 20f;
                a.Light.enabled = a.Light.intensity > 0f;
                if (a.Light.enabled) { a.Light.color = new Color32(r.Byte(), r.Byte(), r.Byte(), 255); a.Light.range = r.Byte() / 4f; }
            }

            bool helmet = (a.Bits & 32) != 0, lit = a.Light.enabled;
            if ((changed & Look.Person) != 0) HeroBodyShape.Apply(a.Bones, a.Class, a.Shape);
            for (int i = 0; i < a.Ids.Length; i++)
            {
                string key = a.Ids[i] + (i == 0 ? "|" + a.Class + a.Appearance + helmet : i == 3 ? "|" + lit : "");
                if (a.WornKeys[i] == key) continue;
                a.WornKeys[i] = key;
                if (a.Worn[i]) Object.Destroy(a.Worn[i]);
                a.Worn[i] = null;
                int slot = i;
                Safe.Run("look of " + player.Name, () => a.Worn[slot] = Dress(a, slot, a.Ids[slot], a.Prefabs[slot], a.Class, a.Appearance, helmet, lit));
            }
            if ((changed & (Look.Outfit | Look.Slots)) != 0) ShowPoison(a);
            a.Body.SetActive((a.Bits & 1) != 0);
            for (int i = 0; i < a.Hands.Length && i < 4; i++) a.Hands[i].SetActive((a.Bits & (2 << i)) != 0);
            if (!a.Quiver) return;
            a.Quiver.SetActive(a.Bolts != 255);
            if (a.Bolts != 255) a.Quiver.GetComponent<Quiver>().SetBoltsNumber(a.Bolts);
        }

        /// <summary>The green on a poisoned blade, the same way the game shows it.</summary>
        private static void ShowPoison(Avatar a)
        {
            for (int i = 1; i < a.Worn.Length; i++)
                if (a.Worn[i])
                    foreach (var part in a.Worn[i].GetComponentsInChildren<Renderer>(true))
                        foreach (var m in part.materials) if (m.HasProperty(Weapon.PoisonIntensity)) m.SetFloat(Weapon.PoisonIntensity, (a.Poisoned >> i & 1));
        }

        /// <summary>A copy of an item that can only be seen.</summary>
        public static GameObject Copy(string id, string prefab)
        {
            var holder = new GameObject("CoopWorkshop");
            holder.SetActive(false);
            var o = Raw(id, prefab, holder.transform);
            if (o)
            {
                Strip(o, _ => false);
                o.transform.SetParent(null);
                o.SetActive(true);
            }
            Object.Destroy(holder);
            return o;
        }

        private static GameObject Raw(string id, string prefab, Transform holder)
        {
            var real = Items.Find(id);
            if (real) return Object.Instantiate(real.gameObject, holder);
            var o = SaveGameManager.Instance.CreateSaveableObject(prefab, new Vector3(0f, -50f, 0f));
            if (o) o.transform.SetParent(holder);
            return o;
        }

        private static Avatar Make(byte id)
        {
            var hero = MainChar.Instance;
            var doll = TransitionWay.Instance.GetComponentInChildren<InventoryCharacterController>(true);
            // Nothing on the copy may wake up before it is stripped.
            var holder = new GameObject("CoopWorkshop");
            holder.SetActive(false);
            var root = Object.Instantiate(doll.gameObject, holder.transform);
            root.name = "CoopHero" + id;
            root.SetActive(true);
            var c = root.GetComponent<InventoryCharacterController>();
            var a = new Avatar
            {
                Id = id,
                Root = root,
                Points = new[] { c.ArmorPoint, c.RightHandPoint, c.LeftHandPoint, c.LampPoint, c.CrossbowPoint, c.TwoHandWeaponPoint, c.ShieldPoint, c.OnehandSwordPoint, c.AxeHammerPoint, c.RightWeaponPoint, c.LeftWeaponPoint },
                Body = c.Body,
                Hands = c.Hands.ToArray(),
                Heads = root.GetComponentsInChildren<PlayerHead>(true),
                Hair = c.HeadAppearanceRoot,
                Bones = c.BonesRoot,
                Quiver = root.GetComponentInChildren<Quiver>(true)?.gameObject,
            };
            // The head would dress itself like the local hero whenever it appears.
            foreach (var head in a.Heads) head.enabled = false;
            a.Worn = new GameObject[a.Points.Length];
            a.WornKeys = new string[a.Points.Length];
            a.Ids = new string[a.Points.Length];
            a.Prefabs = new string[a.Points.Length];
            foreach (var item in root.GetComponentsInChildren<HandItem>(true)) if (item) Object.DestroyImmediate(item.gameObject);
            foreach (var camera in root.GetComponentsInChildren<Camera>(true)) if (camera && camera.gameObject != root) Object.DestroyImmediate(camera.gameObject);
            Strip(root, k => k is PlayerHead || k is PlayerAppearancePart || k is Quiver);
            foreach (var t in root.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = 0;

            var animator = root.GetComponent<Animator>();
            animator.runtimeAnimatorController = hero._animator.runtimeAnimatorController;
            animator.applyRootMotion = false;
            root.AddComponent<HeroSounds>().Hero = a;
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            _animators.Add(animator);

            // What creatures look at. Without a hero or creature beside it, the game's script does nothing by itself.
            a.Character = root.AddComponent<CharacterBase>();
            a.Character.CharacterName = "coop-hero-" + id;
            a.Character.Specs = hero.Character.Specs.Select(s => new CharSpec { SpecType = s.SpecType, OriginalValue = s.OriginalValue, MaxValue = s.MaxValue, CurrentValue = s.CurrentValue, IsAttribute = s.IsAttribute }).ToList();

            var light = Object.Instantiate(hero.DefaultPointLight.gameObject, root.transform);
            light.transform.localPosition = hero.transform.InverseTransformPoint(hero.DefaultPointLight.transform.position);
            light.SetActive(true);
            a.Light = light.GetComponent<Light>();
            a.Light.enabled = false;

            var feet = new GameObject("Feet").AddComponent<SphereCollider>();
            feet.isTrigger = true;
            feet.radius = 0.1f;
            feet.transform.SetParent(root.transform, false);
            feet.transform.localPosition = Vector3.down * 1000f;
            a.Feet = feet;

            root.transform.SetParent(null);
            root.transform.position = hero.transform.position;
            Object.Destroy(holder);
            a.Anim = new AnimLink(animator);
            root.SetActive(false);
            return a;
        }

        private static GameObject Dress(Avatar a, int slot, string id, string prefab, CharacterClass heroClass, string appearance, bool helmet, bool lit)
        {
            GameObject o = null;
            Armor armor = null;
            var holder = new GameObject("CoopWorkshop");
            holder.SetActive(false);
            try
            {
                if (id != "") o = Raw(id, prefab, holder.transform);
                if (slot == 1 || slot == 2) a.Swings[slot] = HeroSounds.SwingOf(o ? o.GetComponent<Weapon>() : null);
                if (o)
                {
                    var lamp = o.GetComponent<Lamp>();
                    if (lamp && lamp.LampGlassActive && lamp.LampGlassNotActive)
                    {
                        var materials = o.GetComponent<MeshRenderer>().sharedMaterials;
                        if (materials.Length > 1) { materials[1] = lit ? lamp.LampGlassActive : lamp.LampGlassNotActive; o.GetComponent<MeshRenderer>().sharedMaterials = materials; }
                    }
                    armor = o.GetComponent<Armor>();
                    if (armor)
                    {
                        if (armor.OriginalObject) armor.OriginalObject.SetActive(true);
                        if (armor.ShellObject) armor.ShellObject.SetActive(false);
                        foreach (var part in armor.DisableOnCorpseObjects.Concat(armor.GlovesObjects)) if (part) part.SetActive(true);
                        foreach (var part in armor.HelmetObjects) if (part) part.SetActive(helmet);
                        armor.IsHelmetEnabled = helmet;
                        FitToBones(o, a.Bones);
                    }
                }
                if (slot == 0)
                {
                    a.Armor = armor ? armor.SkillType : SkillType.None;
                    var preset = SaveGameManager.Instance.GetCharacterPreset(heroClass);
                    PlayerHead.SelectHead(a.Heads, heroClass, a.Hair, armor, preset, JsonUtility.FromJson<CharacterAppearance>(appearance));
                }
                if (!o) return null;
                Strip(o, _ => false);
                foreach (var t in o.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = 0;
                var scale = o.transform.localScale;
                o.transform.SetParent(a.Points[slot], false);
                o.transform.localPosition = Vector3.zero;
                o.transform.localRotation = Quaternion.identity;
                o.transform.localScale = scale;
                o.SetActive(true);
                return o;
            }
            finally { Object.Destroy(holder); }
        }

        private static void FitToBones(GameObject armor, Transform root)
        {
            var bones = new Dictionary<string, Transform>();
            foreach (var b in root.GetComponentsInChildren<Transform>(true)) if (!bones.ContainsKey(b.name)) bones[b.name] = b;
            Transform Bone(Transform b) => b && bones.TryGetValue(b.name, out var mine) ? mine : null;
            foreach (var skin in armor.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                var mine = skin.bones.Select(Bone).ToArray();
                if (mine.All(b => !b)) continue;
                skin.bones = mine;
                skin.rootBone = Bone(skin.rootBone);
                skin.updateWhenOffscreen = true;
            }
            // Armour brings a skeleton of its own that nothing uses now. The animator finds its bones by name and
            // must not take these: the body would stand there with its arms out.
            foreach (var t in armor.GetComponentsInChildren<Transform>(true)) if (bones.ContainsKey(t.name)) t.name = "unused " + t.name;
        }

        /// <summary>Leaves only what can be seen.</summary>
        private static void Strip(GameObject root, Func<Component, bool> keep)
        {
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
            {
                var parts = t.GetComponents<Component>().Where(c => c && !(c is Transform || c is Renderer || c is MeshFilter || c is Animator || c is ParticleSystem) && !keep(c)).ToList();
                while (parts.Count > 0)
                {
                    var free = parts.Where(c => !parts.Any(o => o != c && Needs(o, c))).ToList();
                    if (free.Count == 0) free = parts.ToList();
                    foreach (var c in free) { Object.DestroyImmediate(c); parts.Remove(c); }
                }
                foreach (var trail in t.GetComponents<TrailRenderer>()) trail.enabled = false;
            }
        }

        private static bool Needs(Component a, Component b) => a.GetType().GetCustomAttributes(typeof(RequireComponent), true).Cast<RequireComponent>()
            .Any(r => new[] { r.m_Type0, r.m_Type1, r.m_Type2 }.Any(t => t != null && t.IsInstanceOfType(b)));

        // ---------------------------------------------------------------- the hero's animation scripts act on the local hero

        [HarmonyPatch, RequiredPatch("showing other players")]
        private static class OnlyForLocalHero
        {
            private static readonly string[] Names =
            {
                "AttackAnimatorState", "DamageAnimatorState", "DeathAnimatorState", "DeathStartAnimatorState", "DefenseAnimatorState", "DefenseHitBackAnimatorState", "DrinkBottleAnimatorState",
                "DrinkBottlePoisonAnimatorState", "FallBackAnimatorState", "FirstAidAnimatorState", "ForgeAnimatorState", "GetupAnimatorState", "HideBookAnimatorState", "HideBottleOnRest", "IdleAnimatorState",
                "JumpingAnimatorState", "PicklockAnimatorState", "RunAnimatorState", "SettingTrapAnimatorState", "SneakAnimatorState", "StartReadBookAnimatorState", "ThrowingWeaponAnimatorState",
                "UseCrowbarActionAnimatorState", "CounterAttackAnimatorState", "TrapDeactivationAnimatorState", "ReloadingCrossbowAnimatorState", "TiredAnimatorState", "RipperAnimatorState",
                "SharpeningAnimatorState", "WalkAnimatorState", "LayDownAnimatorState", "TargetingAnimatorState",
            };

            private static IEnumerable<MethodBase> TargetMethods() => typeof(MainChar).Assembly.GetTypes()
                .Where(t => typeof(StateMachineBehaviour).IsAssignableFrom(t) && Names.Contains(t.Name))
                .SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
                .Where(m => m.Name.StartsWith("OnState") && m.GetParameters().Length == 3 && !m.IsAbstract);

            private static bool Prefix(Animator __0) => _animators.Count == 0 || !_animators.Contains(__0);
        }
    }
}
