using System;
using System.Collections.Generic;
using System.Linq;
using Creatures;
using HandItems;
using HarmonyLib;
using Management;
using SparkCoop.Core;
using SparkCoop.Flow;
using SparkCoop.Net;
using UI;
using UnityEngine;

namespace SparkCoop.Sync
{
    /// <summary>
    /// Every item exists once in the shared world. Instead of following each of the game's many ways to get
    /// or lose an item, this compares what the local hero carries a few times a second and tells the others:
    /// taken, placed somewhere, or gone. If two players grab the same thing, the host decides.
    /// Books, notes, diaries and recipes are knowledge: everybody finds their own copy.
    /// </summary>
    internal sealed class Items : Module
    {
        private sealed class Leaving { public HandItem Item; public float Since; }
        private sealed class Made { public SaveableObject Object; public int Frame; }

        /// <summary>A change that came from another player is being applied: do not report it back.</summary>
        public static bool Applying;

        /// <summary>Host: who carries what.</summary>
        private static readonly Dictionary<string, byte> _owner = new Dictionary<string, byte>();
        private static Dictionary<string, HandItem> _mine = new Dictionary<string, HandItem>();
        private static readonly Dictionary<string, Leaving> _leaving = new Dictionary<string, Leaving>(), _settling = new Dictionary<string, Leaving>();
        private static readonly List<Made> _made = new List<Made>();
        private static float _next;
        /// <summary>Host: the keys of those who set a trap. What it catches is theirs.</summary>
        public static readonly Dictionary<string, string> TrapOwners = new Dictionary<string, string>();

        public override void Init()
        {
            Session.On(Msg.ItemTaken, OnTaken);
            Session.On(Msg.ItemPlaced, OnPlaced);
            Session.On(Msg.ItemRefused, OnRefused);
            Session.On(Msg.ItemGone, OnGone);
        }

        public override void WorldReady()
        {
            _owner.Clear(); _leaving.Clear(); _settling.Clear(); _made.Clear(); TrapOwners.Clear();
            _mine = Carried();
            if (Session.IsHost) foreach (string id in _mine.Keys) _owner[id] = Session.HostId;
        }

        public override void WorldClosing() { _mine.Clear(); _owner.Clear(); _leaving.Clear(); _settling.Clear(); _made.Clear(); }

        public static bool Personal(Component o) => o is Note || o is Diary || o is Book || o is Recipe;
        public static bool IsMine(string id) => _mine.ContainsKey(id);
        /// <summary>Host: somebody other than this player carries it.</summary>
        public static bool BelongsToOther(string id, byte player) => _owner.TryGetValue(id, out byte owner) && owner != player;
        /// <summary>The name of a thing in the game's saves and in all messages, or null.</summary>
        public static string IdOf(Component c) { var o = c ? c.GetComponent<SaveableObject>() : null; var id = o ? o.GetUniqueID() : null; return string.IsNullOrEmpty(id) ? null : id; }
        public static SaveableObject Find(string id) => string.IsNullOrEmpty(id) ? null : SaveGameManager.Instance.GetSaveableObject(id);

        private static Dictionary<string, HandItem> Carried()
        {
            var result = new Dictionary<string, HandItem>();
            var hero = MainChar.Instance;
            foreach (var item in hero.Inventory.InventoryList.Concat(hero.GetComponentsInChildren<HandItem>(true)))
            {
                if (item && !Personal(item) && IdOf(item) is string id) result[id] = item;
            }
            return result;
        }

        // ---------------------------------------------------------------- watching the local hero's things

        public override void LateUpdate()
        {
            if (!CoopMod.InWorld || !MainChar.Instance || Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 0.1f;

            var now = Carried();
            foreach (string id in now.Keys)
                if (!_mine.ContainsKey(id) && !_leaving.Remove(id)) Take(id);
            foreach (var old in _mine)
                if (!now.ContainsKey(old.Key)) _leaving[old.Key] = new Leaving { Item = old.Value, Since = Time.time };
            _mine = now;

            foreach (var l in _leaving.ToArray())
                if (Time.time - l.Value.Since > 0.12f && Left(l.Key, l.Value)) _leaving.Remove(l.Key);
            foreach (var s in _settling.ToArray()) Settle(s.Key, s.Value);
            for (int i = _made.Count - 1; i >= 0; i--)
            {
                if (Time.frameCount < _made[i].Frame) continue;
                var o = _made[i].Object;
                _made.RemoveAt(i);
                if (o && !_mine.ContainsKey(o.GetUniqueID()) && !o.GetComponentInParent<MainChar>()) Announce(o);
            }
        }

        private static void Take(string id)
        {
            TrapOwners.Remove(id);
            var w = Session.Begin(Msg.ItemTaken);
            w.String(id);
            w.Byte(Session.LocalId);
            if (Session.IsHost) { _owner[id] = Session.HostId; Session.Send(w); }
            else Session.Send(w, Session.HostId);
        }

        /// <summary>Where did it go? False: too early to tell.</summary>
        private static bool Left(string id, Leaving l)
        {
            var item = l.Item;
            if (!item) { Gone(id); return true; }
            bool waited = Time.time - l.Since > 60f;
            var victim = item.GetComponentInParent<Creature>();
            // It walks around with the creature. The others get it as loot, when the creature has died.
            if (victim && !victim.IsDead && item.gameObject.activeInHierarchy) { Gone(id); return true; }
            var body = item.GetComponent<Rigidbody>();
            if (item.gameObject.activeInHierarchy && body && !body.isKinematic && body.velocity.magnitude > 3f && !waited) return false;
            if (!item.gameObject.activeInHierarchy && !item.GetComponentInParent<Container>(true)) { Gone(id); return true; }
            Place(id, item.GetComponent<SaveableObject>(), true);
            return true;
        }

        private static void Gone(string id)
        {
            _owner.Remove(id);
            var w = Session.Begin(Msg.ItemGone);
            w.String(id);
            Session.Send(w);
        }

        private static void Place(string id, SaveableObject o, bool withState)
        {
            _owner.Remove(id);
            var body = o.GetComponent<Rigidbody>();
            var touch = o.GetComponentInChildren<ObjectInteraction>(true);
            bool active = o.gameObject.activeInHierarchy, loose = active && body && !body.isKinematic;
            var w = Session.Begin(Msg.ItemPlaced);
            w.String(id);
            w.Bool(withState);
            if (withState) { var data = ItemData.Of(o); w.String(data.Prefab); w.String(data.Save); }
            w.Vec3(o.transform.position);
            var q = o.transform.rotation;
            w.Rotation(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w < 0.5f ? Quaternion.identity : q);
            w.Bool(active);
            w.Bool(loose);
            w.Bool(touch && touch.enabled);
            Session.Send(w);
            if (loose && withState) _settling[id] = new Leaving { Item = o.GetComponent<HandItem>(), Since = Time.time };
        }

        /// <summary>Once a dropped item lies still, the others get its exact place.</summary>
        private static void Settle(string id, Leaving s)
        {
            var body = s.Item && s.Item.gameObject.activeInHierarchy && !_mine.ContainsKey(id) ? s.Item.GetComponent<Rigidbody>() : null;
            if (!body || body.isKinematic) { _settling.Remove(id); return; }
            if (!body.IsSleeping() && Time.time - s.Since < 3f) return;
            _settling.Remove(id);
            Place(id, s.Item.GetComponent<SaveableObject>(), false);
        }

        /// <summary>It lies in the world now, like what a creature let go of.</summary>
        public static void Dropped(HandItem item) { if (IdOf(item) is string id) Place(id, item.GetComponent<SaveableObject>(), true); }

        /// <summary>Something new in the world: a trap, a bundle of bolts, loot.</summary>
        private static void Announce(SaveableObject o)
        {
            if (o.GetComponent<Creature>()) { if (Session.IsHost) CreatureSync.Announce(o); return; }
            foreach (var inner in o.GetComponentsInChildren<HandItem>(true))
                if (inner.gameObject != o.gameObject) Dropped(inner);
            if (o.GetComponent<ISaveable>() == null) return;
            Place(o.GetUniqueID(), o, true);
            Objects.WatchNew(o.gameObject);
        }

        // ---------------------------------------------------------------- what the others did

        private void OnTaken(byte from, NetReader r)
        {
            string id = r.String();
            byte owner = r.Byte();
            if (Session.IsHost)
            {
                // The host may have picked it up a moment ago, before the next look at what it carries.
                if (_mine.ContainsKey(id) || Carried().ContainsKey(id) || (_owner.TryGetValue(id, out byte other) && other != from && Session.Player(other) != null))
                {
                    var no = Session.Begin(Msg.ItemRefused);
                    no.String(id);
                    Session.Send(no, from);
                    return;
                }
                owner = from;
                _owner[id] = from;
                var w = Session.Begin(Msg.ItemTaken);
                w.String(id);
                w.Byte(from);
                Session.Send(w, Session.All, from);
            }
            if (owner == Session.LocalId) return;
            Remote("item taken", () => Hide(id));
        }

        /// <summary>Somebody was faster: it goes out of the inventory again.</summary>
        private void OnRefused(byte from, NetReader r)
        {
            string id = r.String();
            if (!_mine.TryGetValue(id, out var item) || !item) return;
            _mine.Remove(id);
            Remote("item refused", () => { MainChar.Instance.Inventory.DropItem(item, false); item.gameObject.SetActive(false); });
        }

        private void OnGone(byte from, NetReader r)
        {
            string id = r.String();
            _owner.Remove(id);
            Forget(from, id);
            if (!_mine.ContainsKey(id)) Remote("item gone", () => Hide(id));
        }

        private void OnPlaced(byte from, NetReader r)
        {
            var data = new ItemData { Id = r.String() };
            bool withState = r.Bool();
            if (withState) { data.Prefab = r.String(); data.Save = r.String(); }
            var at = r.Vec3();
            var rotation = r.Rotation();
            bool active = r.Bool(), loose = r.Bool(), usable = r.Bool();
            _owner.Remove(data.Id);
            Forget(from, data.Id);
            if (_mine.ContainsKey(data.Id)) return;
            Remote("item placed", () =>
            {
                var o = Find(data.Id);
                bool made = !o && withState;
                if (made) o = FindOrMake(data);
                if (!o) return;
                // Something with a content of its own only takes it while it is active.
                if (active) o.gameObject.SetActive(true);
                if (withState && ItemData.Of(o).Save != data.Save) o.GetComponent<ISaveable>().LoadSaveData(data.Save);
                if (!active) { Objects.Arrived(data.Id, from); if (!o.GetComponentInParent<Container>(true)) o.gameObject.SetActive(false); return; }
                RemoveFromContainers(o);
                // An artifact that is already in its socket stays a part of it.
                if ((o.transform.position - at).sqrMagnitude > 0.0025f || loose) o.transform.SetParent(null);
                o.transform.SetPositionAndRotation(at, rotation);
                o.gameObject.SetActive(true);
                if (made) Objects.WatchNew(o.gameObject);
                var item = o.GetComponent<HandItem>();
                if (!item) return;
                if (item is Armor && item.ShellObject) { item.ShellObject.SetActive(true); item.OriginalObject.SetActive(false); }
                if (item is Trap trap) { if (trap.IsOwnTrap) TrapOwners[data.Id] = Session.Player(from)?.Key; trap.IsOwnTrap = false; if (trap.IsDeactivated) trap.SetCollapsedVisual(); }
                item.EnablePhysics(loose, usable);
            });
        }

        /// <summary>Applies a change that came from another player.</summary>
        public static void Remote(string what, Action apply)
        {
            Applying = true;
            try { Safe.Run(what, apply); }
            finally { Applying = false; }
        }

        /// <summary>Takes an item out of the world here. It is kept, hidden: locks and quests look for this very object.</summary>
        private static void Hide(string id)
        {
            var o = Find(id);
            if (!o) return;
            RemoveFromContainers(o);
            var zone = MainChar.Instance.ActionZone;
            var active = zone.GetActiveObject();
            if (active && (active == o.gameObject || active.transform.IsChildOf(o.transform))) zone.ResetCurrentActiveObject();
            var stuck = o.GetComponent<StuckItem>();
            if (stuck) UnityEngine.Object.Destroy(stuck);
            var body = o.GetComponentInParent<Clothes>(true);
            o.transform.SetParent(null);
            if (body && body.Armor && body.Armor.gameObject == o.gameObject) body.DetachArmor();
            o.gameObject.SetActive(false);
        }

        private static void RemoveFromContainers(SaveableObject o)
        {
            foreach (var c in Objects.Containers)
            {
                if (!c || !c.Prefabs.Contains(o.gameObject)) continue;
                c.Prefabs.Remove(o.gameObject);
                Objects.TakenOut(c, o.GetUniqueID());
                c.CheckInteraction();
                RefreshDialog(c);
            }
        }

        /// <summary>An open container window works on its own copy of the list and would bring the item back.</summary>
        public static void RefreshDialog(Container c)
        {
            var dialog = UserInterface.Instance.ContainerDialog;
            if (!dialog.gameObject.activeSelf || dialog._container != c) return;
            dialog.Items = c.Prefabs.Where(p => p).Select(p => p.GetComponent<HandItem>()).ToList();
            dialog.RefreshList();
        }

        public static SaveableObject FindOrMake(ItemData item)
        {
            var o = Find(item.Id);
            if (o) return o;
            var made = SaveGameManager.Instance.CreateSaveableObject(item.Prefab, new Vector3(0f, -50f, 0f));
            if (!made) throw new InvalidOperationException("no prefab " + item.Prefab);
            o = made.GetComponent<SaveableObject>();
            o.SetUniqueID(item.Id);
            SaveGameManager.Instance.RegisteredObjects.Remove(item.Id);
            SaveGameManager.Instance.RegisterSaveableObject(o);
            made.SetActive(false);
            return o;
        }

        // ---------------------------------------------------------------- host: records and leaving

        private static void Forget(byte from, string id)
        {
            var player = Session.Player(from);
            if (Session.IsHost && player != null && Records.Current.TryGetValue(player.Key, out var record)) record.Items.RemoveAll(i => i.Id == id);
        }

        /// <summary>A record can be a few seconds old: what lies in the world again, or belongs to somebody else, is left out.</summary>
        public static void RemoveWhatIsNotTheirs(HeroRecord record, PlayerInfo player)
        {
            record.Items.RemoveAll(i =>
            {
                if (_mine.ContainsKey(i.Id) || (_owner.TryGetValue(i.Id, out byte other) && other != player.Id && Session.Player(other) != null)) return true;
                var o = Find(i.Id);
                if (!o || Personal(o.GetComponent<HandItem>())) return false;
                return o.gameObject.activeInHierarchy || Objects.Containers.Any(c => c && c.Prefabs.Contains(o.gameObject));
            });
            foreach (var i in record.Items) _owner[i.Id] = player.Id;
        }

        /// <summary>Keys and quest things of somebody who leaves stay in the world, or the others could not go on.</summary>
        public override void PlayerLeft(PlayerInfo player)
        {
            if (!Session.IsHost || !CoopMod.InWorld) return;
            Records.Current.TryGetValue(player.Key, out var record);
            Safe.Run("things left behind", () =>
            {
                var at = Avatars.LastPosition(player.Id) ?? (record != null ? record.Data.PlayerPosition : MainChar.Instance.transform.position);
                foreach (string id in _owner.Where(o => o.Value == player.Id).Select(o => o.Key).ToArray())
                {
                    var o = Find(id);
                    var item = o ? o.GetComponent<HandItem>() : null;
                    if (!item || o.gameObject.activeInHierarchy || _mine.ContainsKey(id)) continue;
                    // What they took in their last moments, before a lost connection, is in no record.
                    bool recorded = record != null && record.Items.Any(i => i.Id == id);
                    if (recorded && !(item is Key || item is Artifact || item is YargeeSkull)) continue;
                    if (recorded) record.Items.RemoveAll(i => i.Id == id);
                    o.transform.SetParent(null);
                    o.transform.SetPositionAndRotation(at + Vector3.up * 0.5f, Quaternion.identity);
                    o.gameObject.SetActive(true);
                    item.EnablePhysics(true, true);
                    Place(id, o, true);
                }
            });
            foreach (var id in _owner.Where(o => o.Value == player.Id).Select(o => o.Key).ToArray()) _owner.Remove(id);
        }

        [HarmonyPatch(typeof(SaveGameManager), nameof(SaveGameManager.CreateNewSaveableObject)), RequiredPatch("new items")]
        private static class Created
        {
            private static void Postfix(GameObject __result)
            {
                if (!CoopMod.InWorld || !__result) return;
                var o = __result.GetComponent<SaveableObject>();
                if (!o) return;
                // The host makes what comes out of a creature or a machine; a second one here would be a copy.
                if (Applying && Session.IsGuest) { SaveGameManager.Instance.UnregisterSaveableObject(o); UnityEngine.Object.Destroy(__result); }
                else _made.Add(new Made { Object = o, Frame = Time.frameCount + 2 });
            }
        }
    }
}
