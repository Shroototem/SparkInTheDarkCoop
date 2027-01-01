using System;
using System.Collections.Generic;
using System.Linq;
using Actions;
using HandItems;
using HarmonyLib;
using Management;
using NPC;
using SparkCoop.Core;
using SparkCoop.Net;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SparkCoop.Sync
{
    /// <summary>
    /// Doors, locks, chests, switches, gates, lamps, traps, breakable walls and quest places. Each one is
    /// watched for a change of state, whoever or whatever caused it, and the new state is sent. The others
    /// bring theirs to the same state with the game's own method, so it looks and sounds the same.
    /// </summary>
    internal sealed class Objects : Module
    {
        private sealed class Watched
        {
            public uint Name;
            public Component Object;
            public Func<string> Get;
            public Action<string> Set;
            public string Known, AtStart;
            /// <summary>No id in the game's saves, so a snapshot does not contain it.</summary>
            public bool NoId;
            /// <summary>How long it may take to get there after Set.</summary>
            public float Patience = 3f;
            public float PendingUntil;
            public int Tries;
        }

        public static readonly List<Container> Containers = new List<Container>();

        private static readonly List<Watched> _all = new List<Watched>();
        private static readonly Dictionary<uint, Watched> _byName = new Dictionary<uint, Watched>();
        private static readonly Dictionary<Component, string> _paths = new Dictionary<Component, string>();
        /// <summary>Things put into a container by somebody before we heard of them, like what a new hero brought along.</summary>
        private static readonly Dictionary<string, Watched> _expected = new Dictionary<string, Watched>();
        private static List<Watched> _near = new List<Watched>();
        private static int _at;
        private static float _nextNear, _nextNearScan;

        public override void Init()
        {
            Session.On(Msg.ObjectState, OnState);
            Session.On(Msg.HeroEvent, (from, r) => Items.Remote("hero event", () => Necropolis.Instance.CurrentHero.AddHeroEvent((HeroEvent)r.Int())));
        }

        // ---------------------------------------------------------------- what is watched

        /// <summary>
        /// Things without an id are named by their place in the scene. That has to be read before the game
        /// moves anything, and is the same on every machine.
        /// </summary>
        [HarmonyPatch(typeof(LevelManager), nameof(LevelManager.OnLevelFinishedLoading)), RequiredPatch("level loading")]
        private static class LevelLoaded
        {
            private static void Prefix() { if (CoopMod.Session.Active) Safe.Run("scene paths", NamePlaces); }
        }

        private static void NamePlaces()
        {
            _paths.Clear();
            var seen = new Dictionary<string, int>();
            foreach (var root in SceneManager.GetActiveScene().GetRootGameObjects())
            {
                seen.TryGetValue(root.name, out int n);
                seen[root.name] = n + 1;
                string path = root.name + "~" + n;
                foreach (var c in root.GetComponentsInChildren<MonoBehaviour>(true))
                    if (c is SwitchAction || c is DestroyObject || c is SteelGate || c is StaticLampAction || c is LiftActiveElement || c is ForgeAction || c is DummyAction) _paths[c] = path + PathOf(c.transform, root.transform);
            }
        }

        private static string PathOf(Transform t, Transform root) => t == root ? "" : PathOf(t.parent, root) + "/" + t.GetSiblingIndex();

        public override void WorldReady()
        {
            Forget();
            foreach (var root in SceneManager.GetActiveScene().GetRootGameObjects())
                foreach (var c in root.GetComponentsInChildren<MonoBehaviour>(true)) Watch(c);
            foreach (var w in _all) w.Known = w.AtStart = Read(w);
            Log.Info("Objects", $"Watching {_all.Count} objects.");
        }

        public override void WorldClosing() => Forget();

        private static void Forget() { _all.Clear(); _byName.Clear(); _near.Clear(); _expected.Clear(); Containers.Clear(); _at = 0; }

        private static bool Is(string s) => s == "1";
        private static string Flag(bool b) => b ? "1" : "0";

        private static void Watch(Component c)
        {
            if (!c || c.GetComponentInParent<TransitionWay>(true) || c.GetComponentInParent<MainChar>(true)) return;
            switch (c)
            {
                case DoorAction door:
                    var socket = door.GetComponent<DoorArtifactAction>();
                    Add(c, "door", () => (door.IsLocked() ? "L" : "U") + Flag(door.IsOpened), s =>
                    {
                        if (door.IsLocked() && s[0] == 'U')
                        {
                            if (socket && socket.ArtifactRequired) { socket.ArtifactRequired.gameObject.SetActive(true); socket.ActivateAndUnlock(true, false); }
                            else door.UnlockDoor(true, false, false);
                        }
                        if (door.IsOpened == (s[1] == '1')) return;
                        if (door.IsOpened) door.CloseDoor(true); else door.OpenDoor(true);
                    }, socket ? 12f : 3f);
                    break;
                case Lock l:
                    Add(c, "lock", () => l.IsLocked ? $"{l.Complexity}:{l.CrackingAttempts}:{Flag(l.TrapDetected)}:{Flag(l.OilApplied)}:{Flag(l.HasTrap)}" : "open", s =>
                    {
                        if (s == "open") { if (l.IsLocked && !l.GetComponent<DoorAction>()) l.Unlock(false); l.GetComponent<LockKeyAction>()?.Disable(); return; }
                        var p = s.Split(':');
                        l.Complexity = int.Parse(p[0]); l.CrackingAttempts = int.Parse(p[1]); l.TrapDetected = Is(p[2]); l.OilApplied = Is(p[3]); l.HasTrap = Is(p[4]);
                    });
                    break;
                case Container box:
                    Containers.Add(box);
                    Add(c, "box", () => Content(box), s => { });
                    break;
                case SwitchAction button:
                    if (UnityEngine.Object.FindObjectsOfType<TeralixorPortal>().Any(p => p.SwitchAction == button)) break;
                    var touch = button.GetComponent<ObjectInteraction>();
                    if (touch) Add(c, "switch", () => Flag(touch.enabled), s =>
                    {
                        if (Is(s)) return;
                        button.DisableSwitch(true);
                        if (button.StonePressurePlates != null) foreach (var plate in button.StonePressurePlates) if (plate) plate.DisableTraps();
                    });
                    break;
                case SteelGate gate:
                    Add(c, "gate", () => Flag(!gate.IsClosed), s => { if (Is(s) == gate.IsClosed) { if (gate.IsClosed) gate.OpenGate(true); else gate.CloseGate(); } }, 5f);
                    break;
                case MechanicBridge bridge:
                    Add(c, "bridge", () => Flag(bridge.BridgeState == BridgeState.Opened), s => { if (Is(s)) bridge.Activate(true); });
                    break;
                case OpenHiddenDoor hidden:
                    Add(c, "hidden", () => Flag(hidden._isOpened), s => { if (Is(s) && !hidden._isOpened) hidden.OpenDoor(true); });
                    break;
                case DestroyObject breakable:
                    Add(c, "broken", () => Flag(breakable.IsDestroyed), s => { if (Is(s) && !breakable.IsDestroyed) breakable.DestroyFromHit(breakable.transform.position + Vector3.up, true, false); });
                    break;
                case DummyAction dummy:
                    // How much it can still take, then what it has lost: right arm, left arm, and the shield of each.
                    string Dummy() { var d = (DummyAction.DummySaveData)dummy.GetSaveData(); return Mathf.RoundToInt(Mathf.Max(0f, d.Durability)) + ":" + Flag(d.DestroyedRightHand) + Flag(d.DestroyedLeftHand) + Flag(d.DetachedRightHandShield) + Flag(d.DetachedLeftHandShield); }
                    Add(c, "dummy", Dummy, s =>
                    {
                        var p = s.Split(':');
                        string now = Dummy().Split(':')[1];
                        bool Lost(int part) => Is(p[1][part].ToString()) && now[part] == '0';
                        float left = int.Parse(p[0]);
                        if (left < dummy.Durability && !dummy.Animation.isPlaying) dummy.Rotate();
                        // Only what it did not lose here yet: loading a state breaks things off once more.
                        if (dummy.Durability > 0f) dummy.ApplyState(new DummyAction.DummySaveData { DestroyedRightHand = Lost(0), DestroyedLeftHand = Lost(1), DetachedRightHandShield = Lost(2), DetachedLeftHandShield = Lost(3), InitDurability = dummy._initDurability, Durability = left });
                    });
                    break;
                case StaticLampAction lamp:
                    Add(c, "lamp", () => Flag(lamp.IsActive), s => { if (lamp.IsActive != Is(s)) lamp.SetActiveImmediately(Is(s)); });
                    break;
                case Trap trap:
                    // One in a hero's bag is not a trap in the world.
                    Add(c, "trap", () => trap.GetComponentInParent<MainChar>(true) || !trap.gameObject.activeInHierarchy ? null : Flag(trap.IsDeactivated) + Flag(trap.IsDestroyed),
                        s => { if (s[0] == '1' && !trap.IsDeactivated) trap.ActivateTrap(s[1] == '1', true, false); });
                    break;
                case Clothes clothes when clothes.GetComponent<MannequinStatic>() || clothes.GetComponent<WorkbenchRepairArmorAction>():
                    Add(c, "armor", () => clothes.Armor ? clothes.Armor.GetUniqueID() : "", s =>
                    {
                        if (s == "") { if (clothes.Armor) clothes.DetachArmor(); return; }
                        var armor = Items.Find(s);
                        if (!armor) return;
                        clothes.SetArmorObject(armor.gameObject);
                        clothes.GetComponent<ObjectInteraction>().enabled = true;
                    });
                    break;
                case ForgeAction forge:
                    Add(c, "forge", () => Flag(forge.IsBurning), s => { if (Is(s) && !forge.IsBurning) forge.Activate(); });
                    break;

                // Places for quest items: the item itself was put there by its own message.
                case AltarConsole console:
                    Add(c, "console", () => Flag(console._isActivated), s => { if (Is(s) && !console._isActivated) { Show(console.ArtifactRequired); console.SetArtifact(false); } }, 6f);
                    break;
                case AltarBurialAction burial:
                    Add(c, "burial", () => Flag(burial.StoneCoffinAction && burial.StoneCoffinAction.IsBurried), s => { if (Is(s) && !burial.StoneCoffinAction.IsBurried) burial.SuccessActivation(false); }, 12f);
                    break;
                case AvallorTombAction tomb:
                    Add(c, "tomb", () => Flag(tomb._isActivated), s =>
                    {
                        if (!Is(s) || tomb._isActivated) return;
                        tomb.ActivateTomb(true, false);
                        foreach (var sand in tomb.SandObjects) sand.SetActive(true);
                    });
                    break;
                case BatteryBoxAction battery when battery.BatteryRequired:
                    Add(c, "battery", () => Flag(battery.IsActivated), s =>
                    {
                        if (!Is(s) || battery.IsActivated) return;
                        Show(battery.BatteryRequired);
                        battery.StartCoroutine(battery.StartActivation(false));
                        battery.IsActivated = true;
                    });
                    break;
                case EnergyCoreSegmentAction segment:
                    Add(c, "segment", () => Flag(segment.IsActivated), s => { if (Is(s) && !segment.IsActivated) { Show(segment.ArtifactRequired); segment.ActivateBase(false); } }, 20f);
                    break;
                case HeroPedestalAction pedestal:
                    Add(c, "pedestal", () => Flag(pedestal.IsActivated), s => { if (Is(s) && !pedestal.IsActivated) { Show(pedestal.ArtifactRequired); pedestal.ActivateBase(true, true); } }, 20f);
                    break;
                case LockArtifactAction socketLock when socketLock.ArtifactPoint:
                    Add(c, "socket", () => Flag(socketLock.IsArtifactInstalled()), s =>
                    {
                        if (!Is(s) || socketLock.IsArtifactInstalled()) return;
                        Show(socketLock.ArtifactRequired);
                        socketLock.ActivateArtifactKey(true);
                        if (!socketLock.ExtractableArtifact) socketLock.GetComponent<ObjectInteraction>().enabled = false;
                    });
                    break;
                case LiftActiveElement sphere:
                    Add(c, "sphere", () => Flag(sphere.IsActivated), s =>
                    {
                        if (!Is(s) || sphere.IsActivated) return;
                        Show(sphere.RequiredElement);
                        sphere.IsActivated = true;
                        sphere.GetComponent<ObjectInteraction>().enabled = false;
                        sphere.PlaceElement();
                        sphere.RequiredElement.ShowFullLight();
                        sphere.StartCoroutine(sphere.ActivateItem());
                    });
                    break;
                case CortStatueLibraryController statue:
                    Add(c, "statue", () => Flag(statue.IsActivated), s => { if (Is(s)) statue.Activate(); });
                    break;
                case GreatBell bell:
                    Add(c, "bell", () => Flag(bell._isActivated), s =>
                    {
                        if (!Is(s) || bell._isActivated) return;
                        bell._isActivated = true;
                        SoundManager.Instance.PlayEffect3D(bell.StartSound, bell.SoundPoint.position);
                        bell.Animation.Play();
                    });
                    break;

                case SurvivedWarriorController warrior:
                    // His time runs in every game by itself. Loading a state starts it once more, so the running one has to stop.
                    string Warrior() { var data = (SurvivedWarriorController.SurvivedWarriorSaveData)warrior.GetSaveData(); data.DeathCounterTimer = 0f; data.IsKnownObject = false; return JsonUtility.ToJson(data); }
                    Add(c, "warrior", Warrior, s =>
                    {
                        var data = JsonUtility.FromJson<SurvivedWarriorController.SurvivedWarriorSaveData>(s);
                        data.DeathCounterTimer = warrior._deathCounterTimer;
                        data.IsKnownObject = ((SurvivedWarriorController.SurvivedWarriorSaveData)warrior.GetSaveData()).IsKnownObject;
                        if (warrior._countingDownToDeath != null) { warrior.StopCoroutine(warrior._countingDownToDeath); warrior._countingDownToDeath = null; }
                        warrior.LoadSaveData(JsonUtility.ToJson(data));
                    });
                    break;

                // These can take their saved state at any time.
                case RopeTransition _: case GrillTransition _: case GrillConstruction _: case LadderTransition _: case ReservoirTapAction _: case StellarAnvilAction _:
                case ThreeHeadedBookPedestal _: case YargeeController _: case GhostCorpseDeath _: case PedestalAction _: case StoneCoffinAction _: case AltarWarriorAction _:
                case SoolObeliskAction _: case AygredController _: case ThreeHeadedStatueController _:
                    var saved = (ISaveable)c;
                    Add(c, "state", () => Save(saved).Replace(KnownYes, KnownNo), s =>
                    {
                        // What this hero has seen before stays theirs.
                        saved.LoadSaveData(Save(saved).Contains(KnownYes) ? s.Replace(KnownNo, KnownYes) : s);
                    });
                    break;
            }
        }

        private const string KnownYes = "\"IsKnownObject\":true", KnownNo = "\"IsKnownObject\":false";
        private static string Save(ISaveable o) => JsonUtility.ToJson(o.GetSaveData());

        private static void Show(HandItem item) { if (item) item.gameObject.SetActive(true); }

        private static void Add(Component c, string kind, Func<string> get, Action<string> set, float patience = 3f)
        {
            string id = Items.IdOf(c);
            bool noId = id == null;
            if (noId && !_paths.TryGetValue(c, out id)) return;
            uint name = CreatureSync.Hash(kind + "#" + id);
            if (_byName.ContainsKey(name)) return;
            var w = new Watched { Name = name, Object = c, Get = get, Set = set, NoId = noId, Patience = patience };
            _byName[name] = w;
            _all.Add(w);
        }

        /// <summary>Something that came into the world later: a trap, a bundle of bolts, a creature.</summary>
        public static void WatchNew(GameObject o)
        {
            int before = _all.Count;
            foreach (var c in o.GetComponentsInChildren<MonoBehaviour>(true)) Watch(c);
            for (int i = before; i < _all.Count; i++)
            {
                _all[i].Known = _all[i].AtStart = Read(_all[i]);
                // Its content is filled in over the next moments; that is nothing to report.
                _all[i].PendingUntil = Time.time + 1f;
                _all[i].Tries = 3;
            }
        }

        // ---------------------------------------------------------------- containers

        private static string Content(Container box)
        {
            var lid = box.GetComponent<BoxAction>();
            var b = new System.Text.StringBuilder(lid && lid.State == BoxAction.BoxState.Opened ? "1" : "0").Append(Flag(box.IsStorage));
            foreach (var p in box.Prefabs)
            {
                if (!p || Items.Personal(p.GetComponent<HandItem>())) continue;
                if (Items.IdOf(p.transform) is string id) b.Append(',').Append(id);
            }
            return b.ToString();
        }

        /// <summary>This item is known now: into the container it was put in.</summary>
        public static void Arrived(string id, byte from)
        {
            if (!_expected.TryGetValue(id, out var w) || !_expected.Remove(id) || !w.Object) return;
            Fill(w, w.Known.Substring(0, 2) + ",+" + id, from);
            w.Known = Read(w);
        }

        private static void Fill(Watched w, string s, byte from)
        {
            var box = (Container)w.Object;
            box.IsStorage = s[1] == '1';
            foreach (string change in s.Split(',').Skip(1))
            {
                string id = change.Substring(1);
                var o = Items.Find(id);
                if (change[0] == '-') _expected.Remove(id); else if (!o) _expected[id] = w;
                if (!o) continue;
                if (change[0] == '-') { box.Prefabs.Remove(o.gameObject); continue; }
                if (Items.IsMine(id) || Items.BelongsToOther(id, from) || box.Prefabs.Contains(o.gameObject)) continue;
                o.transform.SetParent(box.transform);
                o.gameObject.SetActive(false);
                box.Prefabs.Add(o.gameObject);
            }
            box.Prefabs.RemoveAll(p => !p);
            var lid = box.GetComponent<BoxAction>();
            if (lid && lid.State == BoxAction.BoxState.Closed && s[0] == '1') lid.OpenBox();
            if (box.gameObject.activeInHierarchy) box.CheckInteraction();
            Items.RefreshDialog(box);
        }

        // ---------------------------------------------------------------- watching

        private static string Read(Watched w)
        {
            try { return w.Get(); }
            catch (Exception e) { Log.WarnRateLimited("read" + w.Name, "Objects", $"{w.Object}: {e.Message}", 60f); return w.Known; }
        }

        public override void LateUpdate()
        {
            if (!CoopMod.InWorld || !MainChar.Instance || _all.Count == 0) return;
            // Things close to the hero are what the hero changes: look at them often, at the rest once a second.
            if (Time.unscaledTime >= _nextNear)
            {
                _nextNear = Time.unscaledTime + 1f;
                var at = MainChar.Instance.transform.position;
                _all.RemoveAll(w => { if (w.Object) return false; _byName.Remove(w.Name); return true; });
                _near = _all.Where(w => (w.Object.transform.position - at).sqrMagnitude < 81f).ToList();
            }
            if (Time.unscaledTime >= _nextNearScan)
            {
                _nextNearScan = Time.unscaledTime + 0.15f;
                foreach (var w in _near) Check(w);
            }
            int count = Mathf.CeilToInt(_all.Count * Mathf.Min(Time.unscaledDeltaTime, 0.1f));
            for (int i = 0; i < count && _all.Count > 0; i++) Check(_all[_at = (_at + 1) % _all.Count]);
        }

        private static void Check(Watched w)
        {
            if (!w.Object) return;
            string now = Read(w);
            if (now == null) return;
            if (now == w.Known) { w.PendingUntil = 0f; return; }
            if (w.PendingUntil > 0f)
            {
                if (Time.time < w.PendingUntil) return;
                if (w.Tries++ < 3) { Apply(w); return; }
                w.PendingUntil = 0f;
                w.Known = now;
                return;
            }
            string before = w.Known;
            w.Known = now;
            Send(w, before);
        }

        private static void Send(Watched w, string before, byte to = Session.All)
        {
            var m = Session.Begin(Msg.ObjectState);
            m.UInt(w.Name);
            m.String(w.Object is Container ? Difference(before ?? "", w.Known) : w.Known);
            Session.Send(m, to);
        }

        /// <summary>Two players can use a chest at the same moment, so only what one of them took or put in is told.</summary>
        private static string Difference(string before, string now)
        {
            var old = before.Split(',').Skip(1).ToList();
            var ids = now.Split(',').Skip(1).ToList();
            return now.Substring(0, 2) + string.Concat(old.Except(ids).Select(i => ",-" + i)) + string.Concat(ids.Except(old).Select(i => ",+" + i));
        }

        /// <summary>Somebody else has this item now, and it left the chest because of that.</summary>
        public static void TakenOut(Container box, string id)
        {
            foreach (var w in _all) if (w.Object == box && w.Known != null) w.Known = w.Known.Replace("," + id, "");
        }

        /// <summary>Changes of the local player that were not noticed yet are sent before something else covers them.</summary>
        public static void Flush(GameObject o)
        {
            foreach (var w in On(o)) Check(w);
        }

        private static void OnState(byte from, NetReader r)
        {
            if (!_byName.TryGetValue(r.UInt(), out var w) || !w.Object) return;
            string state = r.String() ?? "";
            if (w.Object is Container)
            {
                Check(w);
                Items.Remote("container", () => Fill(w, state, from));
                w.Known = Read(w);
                w.PendingUntil = 0f;
                return;
            }
            w.Known = state;
            w.Tries = 0;
            if (Read(w) != state) Apply(w);
        }

        private static void Apply(Watched w)
        {
            w.PendingUntil = Time.time + w.Patience;
            Items.Remote($"{w.Object} to {w.Known}", () => w.Set(w.Known));
        }

        /// <summary>A death that was only replayed here may have changed the body's loot; the host's version counts.</summary>
        public static void Accept(GameObject o)
        {
            foreach (var w in On(o)) { w.Known = Read(w); w.PendingUntil = 0f; }
        }

        private static Watched[] On(GameObject o) => _all.Where(w => w.Object && w.Object.transform.IsChildOf(o.transform)).ToArray();

        public override void PlayerGotWorld(PlayerInfo player)
        {
            foreach (var w in _all)
                if (w.NoId && w.Object && w.Known != null && (w.Known != w.AtStart || w.Object is SteelGate || w.Object is StaticLampAction || (w.Object is SwitchAction && w.Known == "0") || (w.Object is DestroyObject && w.Known == "1") || w.Object is DummyAction))
                    Send(w, null, player.Id);
            var hero = Necropolis.Instance.CurrentHero;
            foreach (HeroEvent e in Enum.GetValues(typeof(HeroEvent))) if (IsShared(e) && hero.HasHeroEvent(e)) SendEvent(e, player.Id);
        }

        // ---------------------------------------------------------------- deeds that change the world

        private static bool IsShared(HeroEvent e) => e != HeroEvent.DeepTowerVisited && e != HeroEvent.TeralixorLegacyReceived;

        private static void SendEvent(HeroEvent e, byte to = Session.All)
        {
            var w = Session.Begin(Msg.HeroEvent);
            w.Int((int)e);
            Session.Send(w, to);
        }

        [HarmonyPatch(typeof(BestHero), nameof(BestHero.AddHeroEvent))]
        private static class Deed
        {
            private static void Prefix(HeroEvent heroEvent)
            {
                if (CoopMod.InWorld && !Items.Applying && IsShared(heroEvent) && !Necropolis.Instance.CurrentHero.HasHeroEvent(heroEvent)) SendEvent(heroEvent);
            }
        }
    }
}
