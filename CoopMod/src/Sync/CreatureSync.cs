using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Creatures;
using HandItems;
using HarmonyLib;
using UI;
using Management;
using SparkCoop.Core;
using SparkCoop.Net;
using UnityEngine;
using UnityEngine.AI;
using Object = UnityEngine.Object;

namespace SparkCoop.Sync
{
    /// <summary>
    /// The host's game thinks for all creatures, and they hunt every player. Guests see them move and strike;
    /// whether a strike hits is decided by the game of the player who is struck. A guest's own hits are
    /// calculated by their game, with their skills and weapon, and applied by the host.
    /// </summary>
    internal sealed class CreatureSync : Core.Module
    {
        private const float Range = 40f, Close = 16f;
        private enum Fate : byte { Dead, ShieldDropped, WeaponDropped, Removed }

        private sealed class Linked
        {
            public uint Id;
            public Creature Creature;
            public AnimLink Anim;
            public readonly MotionBuffer Motion = new MotionBuffer();
            public Vector3 Pos;
            public float Yaw, NextTarget, Health = -1f;
            /// <summary>Guests in whose area it is, and those who were told that it is not: one bit for each player. Neither: not told anything yet.</summary>
            public int In, Out;
            /// <summary>It was in the world at some time, not only placed for later.</summary>
            public bool Shown;
            /// <summary>Has it really noticed the one it is after?</summary>
            public float Noticed = -9f;
            public bool Danger, KilledByMe;
            /// <summary>A dying body is still thrown about for a moment; until then its place is told.</summary>
            public float RestsAt;
            public byte Target = 255;
            public AnimatorCullingMode Culling;
        }

        private static readonly Dictionary<uint, Linked> _all = new Dictionary<uint, Linked>();
        private static readonly Dictionary<Creature, Linked> _byCreature = new Dictionary<Creature, Linked>();
        private static readonly NetWriter _one = new NetWriter(1024);
        private static bool _applying;
        private static Vector3? _blownFrom;

        public override void Init()
        {
            Session.On(Msg.CreatureMotion, OnMotion);
            Session.On(Msg.CreatureHit, OnHit);
            Session.On(Msg.CreatureDied, OnFate);
            Session.On(Msg.CreatureSpawned, OnSpawned);
            Session.On(Msg.CreatureCall, OnCall);
            Session.On(Msg.Noise, OnNoise);
            Session.On(Msg.CreatureBled, OnBled);
            Session.On(Msg.TrapCredit, OnTrapCredit);
        }

        public override void WorldReady()
        {
            WorldClosing();
            foreach (var c in Object.FindObjectsOfType<Creature>(true)) Add(c);
            Log.Info("Creatures", $"{_all.Count} creatures.");
        }

        public override void WorldClosing() { _all.Clear(); _byCreature.Clear(); }

        /// <summary>A guest who leaves goes to the main menu, and the host's creatures were never changed: nothing to undo.</summary>
        private static Linked Add(Creature c)
        {
            if (!c || c.IsEnvironment || _byCreature.ContainsKey(c) || c.GetComponentInParent<TransitionWay>(true)) return null;
            string id = Items.IdOf(c);
            if (id == null) return null;
            uint hash = Hash(id);
            if (_all.ContainsKey(hash)) return null;
            var l = new Linked { Id = hash, Creature = c, Shown = c.gameObject.activeSelf, Culling = c.Animator ? c.Animator.cullingMode : AnimatorCullingMode.AlwaysAnimate };
            _all[hash] = l;
            _byCreature[c] = l;
            if (Session.IsGuest && c.NavAgent) c.NavAgent.enabled = false;
            return l;
        }

        public static uint Hash(string s)
        {
            uint h = 2166136261;
            foreach (char c in s) h = (h ^ c) * 16777619;
            return h;
        }

        private static bool IsPuppet(Creature c) => Session.IsGuest && c && (_byCreature.ContainsKey(c) || !CoopMod.InWorld && !c.GetComponentInParent<TransitionWay>(true));
        private static CharSpec Health(Creature c) => c.Character.GetSpec(CharSpecType.Health);

        // ---------------------------------------------------------------- host: telling

        public override void LateUpdate()
        {
            if (!CoopMod.InWorld) return;
            if (Session.IsGuest) { foreach (var l in _all.Values) Follow(l); return; }
            if (!CoopMod.OnBeat(2)) return;
            var guests = Avatars.All.Where(a => a.Root && Session.Players.Any(p => p.Id == a.Id && p.HasWorld)).ToArray();
            if (guests.Length == 0) return;
            int present = 0;
            foreach (var g in guests) present |= 1 << g.Id;
            float now = Time.unscaledTime;
            bool scan = CoopMod.OnBeat(20);

            // Every guest is told about the creatures in their own area only.
            var news = new NetWriter[guests.Length];
            void Write(int to, NetWriter what)
            {
                for (int i = 0; i < guests.Length; i++)
                    if ((to & 1 << guests[i].Id) != 0) (news[i] = news[i] ?? Session.Begin(Msg.CreatureMotion)).Bytes(what.Buffer, what.Length);
            }

            foreach (var l in _all.Values.ToArray())
            {
                var c = l.Creature;
                if (c && c.gameObject.activeSelf) l.Shown = true;
                if (!c || (scan && !c.gameObject.activeSelf))
                {
                    if (c && !c.gameObject.activeSelf && !l.Shown) continue; // Placed, but not in the world yet.
                    _all.Remove(l.Id);
                    if (!ReferenceEquals(c, null)) _byCreature.Remove(c);
                    Tell(l.Id, Fate.Removed);
                    continue;
                }
                if (!c.gameObject.activeInHierarchy) continue;
                var at = c.transform.position;
                if (c.IsDead)
                {
                    if (l.RestsAt == 0f) l.RestsAt = now + 4f;
                    if ((l.In | l.Out) == 0 || now > l.RestsAt || (at - l.Pos).sqrMagnitude < 0.0006f) continue;
                    DescribePlace(l, at);
                    Write(present, _one);
                    continue;
                }
                int here = 0;
                float distance = float.MaxValue;
                foreach (var g in guests)
                {
                    float d = (Watching.EyesOf(g) - at).sqrMagnitude;
                    if (d < Range * Range) here |= 1 << g.Id;
                    distance = Mathf.Min(distance, d);
                }
                // The game stops the animation of what the host's camera does not see, and with it the creature.
                if ((here != 0) != (l.In != 0) && c.Animator) c.Animator.cullingMode = here != 0 ? AnimatorCullingMode.AlwaysAnimate : l.Culling;
                int came = here & ~l.In, left = present & ~here & ~l.Out;
                l.In = here;
                l.Out = present & ~here;
                if (left != 0)
                {
                    // Their copy waits deep below the level, so nobody meets it where it was last seen.
                    DescribePlace(l, at + Vector3.down * 300f);
                    Write(left, _one);
                }
                // Out of a guest's sight half as often is smooth enough.
                if (here == 0 || (came == 0 && distance > Close * Close && !CoopMod.OnBeat(4))) continue;
                if (Describe(l, came != 0)) Write(here, _one);
            }
            for (int i = 0; i < guests.Length; i++) if (news[i] != null) Session.Send(news[i], guests[i].Id);
        }

        /// <summary>Writes only where a creature is into <see cref="_one"/>.</summary>
        private static void DescribePlace(Linked l, Vector3 at)
        {
            l.Pos = at;
            l.Yaw = l.Creature.transform.eulerAngles.y;
            _one.Reset();
            _one.UInt(l.Id); _one.Byte(1); _one.Place(at); _one.Yaw(l.Yaw);
        }

        /// <summary>Writes one creature into <see cref="_one"/>: id, flags, position, health and target, animation.</summary>
        private static bool Describe(Linked l, bool full)
        {
            var c = l.Creature;
            var at = c.transform.position;
            float yaw = c.transform.eulerAngles.y, health = Health(c)?.CurrentValue ?? 0f;
            byte target = TargetOf(c);
            bool moved = full || (at - l.Pos).sqrMagnitude > 0.0006f || Mathf.Abs(Mathf.DeltaAngle(yaw, l.Yaw)) > 3f;
            bool danger = Time.time - l.Noticed < 1f;
            bool vital = full || Mathf.Abs(health - l.Health) > 0.5f || target != l.Target || danger != l.Danger;
            l.Danger = danger;
            _one.Reset();
            _one.UInt(l.Id);
            int flagsAt = _one.Length;
            _one.Byte(0);
            if (moved) { l.Pos = at; l.Yaw = yaw; _one.Place(at); _one.Yaw(yaw); }
            if (vital) { l.Health = health; l.Target = target; _one.UShort((ushort)Mathf.Clamp(Mathf.CeilToInt(health * 10f), 0, 65535)); _one.Byte(target); }
            if (l.Anim == null && c.Animator && c.Animator.isActiveAndEnabled && c.Animator.isInitialized) l.Anim = new AnimLink(c.Animator);
            bool anim = l.Anim != null && l.Anim.Collect(_one, full);
            _one.Buffer[flagsAt] = (byte)((moved ? 1 : 0) | (vital ? 2 : 0) | (anim ? 4 : 0) | (danger ? 8 : 0));
            return moved || vital || anim;
        }

        private static byte TargetOf(Creature c)
        {
            var enemy = c.EnemyCharacter;
            if (!enemy) return 255;
            if (enemy == MainChar.Instance.Character) return Session.HostId;
            return Avatars.Of(enemy)?.Id ?? 255;
        }

        public override void PlayerGotWorld(PlayerInfo player)
        {
            foreach (var l in _all.Values) { l.In &= ~(1 << player.Id); l.Out &= ~(1 << player.Id); }
        }

        private static void Tell(uint id, Fate fate, bool passive = false, bool silent = false, bool atOnce = false, Vector3? from = null)
        {
            var w = Session.Begin(Msg.CreatureDied);
            w.UInt(id);
            w.Byte((byte)fate);
            w.Bool(passive); w.Bool(silent); w.Bool(atOnce);
            w.Bool(from != null);
            if (from != null) w.Place(from.Value);
            Session.Send(w);
        }

        public static void Announce(SaveableObject o)
        {
            var c = o.GetComponent<Creature>();
            if (Add(c) == null) return;
            Objects.WatchNew(o.gameObject);
            Bodies.Add(c);
            var data = Flow.ItemData.Of(o);
            var w = Session.Begin(Msg.CreatureSpawned);
            data.Write(w);
            w.Vec3(o.transform.position);
            w.Rotation(o.transform.rotation);
            Session.Send(w);
        }

        // ---------------------------------------------------------------- guest: following

        private static void OnMotion(byte from, NetReader r)
        {
            if (!Session.IsGuest) return;
            while (r.Remaining > 0)
            {
                var part = r.Part((int)r.VarUInt());
                Safe.Run("creature motion", () => Move(part));
            }
        }

        private static void Move(NetReader r)
        {
            _all.TryGetValue(r.UInt(), out var l);
            int flags = r.Byte();
            var c = l?.Creature;
            if (!c) return;
            if ((flags & 1) != 0) { var at = r.Place(); l.Motion.Add(at, r.Yaw()); }
            if (c.IsDead) { l.RestsAt = Time.unscaledTime + 1f; return; }
            if ((flags & 2) != 0)
            {
                l.Danger = (flags & 8) != 0;
                float health = r.UShort() / 10f;
                byte target = r.Byte();
                var spec = Health(c);
                if (spec != null) { if (spec.MaxValue < health) spec.MaxValue = health; spec.CurrentValue = health; }
                if (target != l.Target || (target != 255 && !c.EnemyCharacter))
                {
                    l.Target = target;
                    c.SetEnemy(target == 255 ? null : target == Session.LocalId ? MainChar.Instance.Character : Avatars.Of(target)?.Character);
                }
            }
            if ((flags & 4) == 0 || !c.Animator || !c.Animator.isActiveAndEnabled) return;
            if (l.Anim == null) l.Anim = new AnimLink(c.Animator);
            l.Anim.Apply(r);
        }

        private static void Follow(Linked l)
        {
            var c = l.Creature;
            if (!c || !l.Motion.Any || (c.IsDead && Time.unscaledTime > l.RestsAt) || !l.Motion.Get(out var pos, out float yaw)) return;
            c.transform.SetPositionAndRotation(pos, Quaternion.Euler(0f, yaw, 0f));
            if (c.IsDead) return;
            var hero = MainChar.Instance;
            bool near = (pos - hero.transform.position).sqrMagnitude < 1600f;
            if (c.Animator && c.Animator.isActiveAndEnabled)
            {
                c.Animator.cullingMode = near ? AnimatorCullingMode.AlwaysAnimate : l.Culling;
                l.Anim?.Keep();
            }
            if (near && l.Danger && l.Target == Session.LocalId && (pos - hero.transform.position).sqrMagnitude < 225f)
            {
                hero.DangerousLevel = 3f;
                MusicEngine.Instance.PlaySecondaryAudio(MusicEngine.Instance.DangerSound, 2.5f);
            }
        }

        private static void OnFate(byte from, NetReader r)
        {
            uint id = r.UInt();
            var fate = (Fate)r.Byte();
            bool passive = r.Bool(), silent = r.Bool(), atOnce = r.Bool();
            Vector3? blown = r.Bool() ? r.Place() : (Vector3?)null;
            if (!_all.TryGetValue(id, out var l) || !l.Creature) return;
            var c = l.Creature;
            if (Session.IsHost)
            {
                // A guest stepped on a small spider.
                if (fate == Fate.Removed && c is SmallSpider) { c.gameObject.SetActive(false); l.Shown = true; }
                return;
            }
            Remote(true, () =>
            {
                switch (fate)
                {
                    case Fate.Dead:
                        Remote(false, () => Objects.Flush(c.gameObject));
                        Follow(l);
                        // Bled to death from what the local hero did.
                        var wound = passive && !l.KilledByMe ? c.Character.Buffs.FirstOrDefault(b => b && b.AddedBy == MainChar.Instance.Character && b.Target == CharSpecType.Health && b.BuffImpactType == BuffImpactType.PeriodicValue) : null;
                        if (wound)
                        {
                            Necropolis.Instance.CurrentHero.AddKilledCreature(c.Character, CreatureDeathType.Injures);
                            c.Character.AddRemainingExperienceForPeriodicDamage(wound);
                        }
                        if (blown != null) (c as CorpseController)?.TryBlowSkeleton(blown.Value);
                        c.Death(passive, silent, atOnce);
                        Objects.Accept(c.gameObject);
                        break;
                    case Fate.ShieldDropped: (c as CorpseController)?.DropShield(true); break;
                    case Fate.WeaponDropped: DropWeapon(c); break;
                    case Fate.Removed: c.gameObject.SetActive(false); _all.Remove(id); _byCreature.Remove(c); break;
                }
            });
        }

        /// <summary>Runs something as a deed of somebody else, or of the local player in the middle of one.</summary>
        private static void Remote(bool remote, Action deed)
        {
            bool before = _applying;
            _applying = Items.Applying = remote;
            try { deed(); }
            finally { _applying = Items.Applying = before; }
        }

        private static void DropWeapon(Creature c)
        {
            if (c is CorpseController corpse) corpse.DropWeapon(false);
            else if (c is CruelController cruel) cruel.DropWeapon();
        }

        private static void OnSpawned(byte from, NetReader r)
        {
            var data = Flow.ItemData.Read(r);
            var at = r.Vec3();
            var rotation = r.Rotation();
            if (!Session.IsGuest || Items.Find(data.Id)) return;
            Remote(true, () =>
            {
                var made = SaveGameManager.Instance.CreateSaveableObject(data.Prefab, at, rotation);
                var o = made.GetComponent<SaveableObject>();
                o.SetUniqueID(data.Id);
                SaveGameManager.Instance.RegisterSaveableObject(o);
                o.GetComponent<ISaveable>().LoadSaveData(data.Save);
                Add(made.GetComponent<Creature>());
                Objects.WatchNew(made);
                Bodies.Add(made.GetComponent<Creature>());
            });
        }

        // ---------------------------------------------------------------- hits by a guest

        private sealed class Hit
        {
            public float Before;
            public bool Kill, Passive, Shield;
            public int[] Pending;
            public Buff[] Old, Buffs;
        }

        private static Hit _hit;

        private static Hit StartHit(Creature c)
        {
            if (_hit != null || !IsPuppet(c) || c.IsDead) return null;
            // The game only refreshes a debuff the creature already has. Without the old one, every hit's debuff is new and is sent.
            var old = c.Character.Buffs.Where(b => b && b.AddedBy == MainChar.Instance.Character).ToArray();
            foreach (var b in old) c.Character.Buffs.Remove(b);
            return _hit = new Hit { Before = Health(c)?.CurrentValue ?? 0f, Pending = Pending(c), Old = old, Buffs = c.Character.Buffs.ToArray() };
        }

        private static void DropBuff(CharacterBase c, Buff b) { c.Buffs.Remove(b); Object.Destroy(b.gameObject); }

        private static int[] Pending(Creature c) => c.Animator.parameters.Where(p => p.type == AnimatorControllerParameterType.Trigger && c.Animator.GetBool(p.nameHash)).Select(p => p.nameHash).ToArray();

        private static void EndHit(Creature c, Hit hit)
        {
            if (hit == null || _hit != hit) return;
            _hit = null;
            var spec = Health(c);
            float damage = hit.Before - (spec?.CurrentValue ?? 0f);
            var triggers = Pending(c).Except(hit.Pending).ToArray();
            var buffs = c.Character.Buffs.Except(hit.Buffs).Where(b => b).ToArray();
            // What this hit did not renew goes on: whoever bleeds to death from it is this player's kill.
            foreach (var b in hit.Old.Where(b => b)) if (buffs.Any(n => n.Name == b.Name)) Object.Destroy(b.gameObject); else c.Character.Buffs.Add(b);
            if (damage <= 0f && triggers.Length == 0 && !hit.Kill && !hit.Shield && buffs.Length == 0) return;
            if (hit.Kill) _byCreature[c].KilledByMe = true;
            var w = Session.Begin(Msg.CreatureHit);
            w.UInt(_byCreature[c].Id);
            w.Float(Mathf.Max(0f, damage));
            w.Byte((byte)((hit.Kill ? 1 : 0) | (hit.Passive ? 2 : 0) | (hit.Shield ? 4 : 0)));
            w.Place(MainChar.Instance.transform.position);
            w.Byte((byte)triggers.Length);
            foreach (int t in triggers) w.Int(t);
            w.Byte((byte)buffs.Length);
            foreach (var b in buffs) { w.String(b.Name); w.Byte((byte)b.Strength); }
            Session.Send(w, Session.HostId);
        }

        private static void OnHit(byte from, NetReader r)
        {
            if (!Session.IsHost || !_all.TryGetValue(r.UInt(), out var l) || !l.Creature || l.Creature.IsDead) return;
            var c = l.Creature;
            float damage = r.Float();
            int bits = r.Byte();
            var at = r.Place();
            var spec = Health(c);
            if (spec != null) spec.CurrentValue = Mathf.Max(0f, spec.CurrentValue - damage);
            c.Character.DamagedCount++;
            for (int n = r.Byte(); n > 0; n--) c.Animator.SetTrigger(r.Int());
            for (int n = r.Byte(); n > 0; n--)
            {
                string name = r.String();
                var strength = (BuffStrength)r.Byte();
                Safe.Run("debuff", () => { var b = SaveGameManager.Instance.CreateBuff(name); if (b) { b.Strength = strength; c.Character.AddBuff(b, isSilent: true); } });
            }
            if ((bits & 4) != 0) (c as CorpseController)?.DropShield(true);
            var avatar = Avatars.Of(from);
            if (!c.EnemyCharacter) c.PostponedMovingTo = at;
            if ((bits & 1) != 0 || (spec != null && spec.CurrentValue <= 0f))
            {
                bool blown = c is CorpseController corpse && corpse.TryBlowSkeleton(at);
                c.Death(!blown && (bits & 2) != 0, false, blown);
            }
            else if (avatar != null && Within(avatar.Character, c.transform.position, c.GetEffectiveVisionRange()) && (!c.EnemyCharacter || (c.EnemyCharacter.transform.position - c.transform.position).sqrMagnitude > (at - c.transform.position).sqrMagnitude)) c.SetEnemy(avatar.Character);
        }

        private static MethodBase Damaged(params Type[] by) => AccessTools.Method(typeof(Creature), nameof(Creature.Damaged), by);

        [HarmonyPatch, RequiredPatch("fighting together")]
        private static class HitByWeapon
        {
            private static IEnumerable<MethodBase> TargetMethods() => new[] { Damaged(typeof(CharacterBase), typeof(Weapon), typeof(Weapon.AttackDirection)), Damaged(typeof(CharacterBase), typeof(Bolt)) };

            private static bool Prefix(Creature __instance, CharacterBase enemyChar, out Hit __state)
            {
                __state = null;
                if (!IsPuppet(__instance)) return true;
                if (!MainChar.Instance || enemyChar != MainChar.Instance.Character) return false;
                __state = StartHit(__instance);
                return true;
            }

            private static void Postfix(Creature __instance, CharacterBase enemyChar, DamageType __result, Hit __state, MethodBase __originalMethod)
            {
                EndHit(__instance, __state);
                if (__result <= DamageType.None || !CoopMod.InWorld || !MainChar.Instance || enemyChar != MainChar.Instance.Character || !_byCreature.TryGetValue(__instance, out var l)) return;
                var w = Session.Begin(Msg.CreatureBled);
                w.UInt(l.Id);
                w.Byte((byte)((int)__result | (__originalMethod.GetParameters()[1].ParameterType == typeof(Bolt) ? 4 : 0)));
                Session.Send(w);
            }
        }

        /// <summary>Another player hit a creature: the blood and the sound of it.</summary>
        private static void OnBled(byte from, NetReader r)
        {
            if (!CoopMod.InWorld || !_all.TryGetValue(r.UInt(), out var l) || !l.Creature) return;
            int bits = r.Byte();
            var type = (DamageType)(bits & 3);
            var c = l.Creature;
            bool bolt = (bits & 4) != 0;
            if (bolt) Fights.Landed(from);
            var friend = Avatars.Of(from);
            // Without the camera, like at a campfire, nobody sees it.
            if (friend == null || !c.BloodPoint || !Camera.main || (c.transform.position - Camera.main.transform.position).sqrMagnitude > 900f) return;
            if (bolt)
            {
                if (!c.MakeSkeletonDustEffect(c.BloodPoint.position)) EffectsManager.Instance.MakeBloodEffect(type, c.BloodPoint.position, c);
                SoundManager.Instance.PlayEffectBodyBolt(c.BloodPoint.position, false);
                return;
            }
            // Their weapon exists here too, hidden. The game takes the sound and the direction from it.
            var weapon = Items.Find(friend.Ids[1])?.GetComponent<Weapon>();
            if (weapon && !weapon.gameObject.activeInHierarchy) weapon.transform.position = friend.Position + Vector3.up;
            c.MakeBloodEffect(type, weapon ? weapon : MainChar.Instance.RightHandPoint.GetComponent<Weapon>());
        }

        /// <summary>Host: a creature steps on a trap that a guest has set. The guest learns from it, like the host does from their own.</summary>
        [HarmonyPatch(typeof(Creature), nameof(Creature.Damaged), typeof(Trap), typeof(bool))]
        private static class TrapOfGuest
        {
            private static void Prefix(Creature __instance, out float __state) => __state = __instance.IsDead ? 0f : Health(__instance)?.CurrentValue ?? 0f;

            private static void Postfix(Creature __instance, Trap trap, float __state)
            {
                if (!Session.IsHost || !CoopMod.InWorld || __state <= 0f || !_byCreature.TryGetValue(__instance, out var l) || !(Items.IdOf(trap) is string id) || !Items.TrapOwners.TryGetValue(id, out string key)) return;
                var owner = Session.Players.FirstOrDefault(p => p.Key == key && !p.IsLocal && p.HasWorld);
                var health = Health(__instance);
                float part = (__state - health.CurrentValue) / Mathf.Max(1f, health.MaxValue);
                if (owner == null || part <= 0f) return;
                var w = Session.Begin(Msg.TrapCredit);
                w.UInt(l.Id);
                w.Float(part);
                w.Bool(health.CurrentValue <= 0f);
                Session.Send(w, owner.Id);
            }
        }

        private static void OnTrapCredit(byte from, NetReader r)
        {
            if (!Session.IsGuest || !CoopMod.InWorld || !_all.TryGetValue(r.UInt(), out var l) || !l.Creature) return;
            var hero = MainChar.Instance;
            var c = l.Creature;
            float part = r.Float();
            if ((hero.Character.GetSkill(SkillType.KnowTraps) ?? hero.Character.GetSkill(SkillType.KnowTrapDisaming)) != null) hero.LevelUpTraps(20f * part);
            if (hero.IsPlayerAvailableWallsDoors(c.ControlPoint.position)) UI.UserInterface.Instance.HeroSpeech.SaySpeech(LocalizationManager.Instance.GetText("speech_creature_in_trap"), UI.Priority.Low);
            if (!r.Bool()) return;
            Bestiary.Instance.IncrementKilledCount(c.Character.CharacterName);
            Necropolis.Instance.CurrentHero.AddKilledCreature(c.Character, CreatureDeathType.Trap);
        }

        [HarmonyPatch, RequiredPatch("fighting together")]
        private static class HitBySpikesOrBlast
        {
            private static IEnumerable<MethodBase> TargetMethods() => new[] { AccessTools.Method(typeof(Creature), nameof(Creature.DamageShieldSpike)), Damaged(typeof(DamageType)) };
            private static void Prefix(Creature __instance, out Hit __state) => __state = StartHit(__instance);
            private static void Postfix(Creature __instance, Hit __state) => EndHit(__instance, __state);
        }

        [HarmonyPatch(typeof(Creature), nameof(Creature.Damaged), typeof(Trap), typeof(bool))]
        private static class HitByTrap
        {
            // Gas from a trap the local hero set off is the hero's deed; a creature's own step on a trap is seen by the host.
            private static bool Prefix(Creature __instance, bool isMassDamage, out Hit __state)
            {
                __state = isMassDamage ? StartHit(__instance) : null;
                return isMassDamage || !IsPuppet(__instance);
            }

            private static void Postfix(Creature __instance, Hit __state) => EndHit(__instance, __state);
        }

        [HarmonyPatch(typeof(Trap), nameof(Trap.OnTriggerEnter))]
        private static class StepOnTrap { private static bool Prefix(Collider other) => !Session.IsGuest || !IsPuppet(other.GetComponentInParent<Creature>()); }

        [HarmonyPatch(typeof(Creature), nameof(Creature.Damaged), typeof(float))]
        private static class HitByOther { private static bool Prefix(Creature __instance) => !IsPuppet(__instance); }

        // ---------------------------------------------------------------- death and drops: decided by the host

        [HarmonyPatch(typeof(Creature), nameof(Creature.Death)), RequiredPatch("fighting together")]
        private static class Dying
        {
            private static bool Prefix(Creature __instance, bool isPassiveDeath, out bool __state)
            {
                __state = !__instance.Character.IsDead;
                if (_applying || !SaveGameSystem.IsLoaded || !IsPuppet(__instance)) return true;
                if (_hit != null) { _hit.Kill = true; _hit.Passive = isPassiveDeath; }
                __state = false;
                return false;
            }

            private static void Postfix(Creature __instance, bool isPassiveDeath, bool isSilent, bool skipDeathAnimation, bool __state)
            {
                if (!__state || !Session.IsHost || !CoopMod.InWorld || !__instance.Character.IsDead || !_byCreature.TryGetValue(__instance, out var l)) return;
                if (l.Out != 0)
                {
                    // For those who don't see it: the body has to lie where it fell.
                    DescribePlace(l, __instance.transform.position);
                    var w = Session.Begin(Msg.CreatureMotion);
                    w.Bytes(_one.Buffer, _one.Length);
                    Session.Send(w);
                }
                Tell(l.Id, Fate.Dead, isPassiveDeath, isSilent, skipDeathAnimation, _blownFrom);
                _blownFrom = null;
            }
        }

        [HarmonyPatch(typeof(CorpseController), nameof(CorpseController.TryBlowSkeleton))]
        private static class Blown
        {
            private static bool Prefix(CorpseController __instance) => _applying || !IsPuppet(__instance);
            private static void Postfix(Vector3 forceOrigin, bool __result) { if (__result && Session.IsHost) _blownFrom = forceOrigin; }
        }

        [HarmonyPatch(typeof(CorpseController), nameof(CorpseController.DropShield))]
        private static class ShieldFalls
        {
            private static bool Prefix(CorpseController __instance, out HandItem __state)
            {
                __state = null;
                if (_applying) return true;
                if (IsPuppet(__instance)) { if (_hit != null && __instance.GetCreatureBackShield()) _hit.Shield = true; return false; }
                if (Session.IsHost && CoopMod.InWorld) __state = __instance.GetCreatureBackShield();
                return true;
            }

            private static void Postfix(CorpseController __instance, HandItem __state) => Dropped(__instance, __state, Fate.ShieldDropped);
        }

        [HarmonyPatch]
        private static class WeaponFalls
        {
            private static IEnumerable<MethodBase> TargetMethods() => new[] { AccessTools.Method(typeof(CorpseController), nameof(CorpseController.DropWeapon)), AccessTools.Method(typeof(CruelController), nameof(CruelController.DropWeapon)) };

            private static bool Prefix(Creature __instance, out HandItem __state)
            {
                __state = Session.IsHost && CoopMod.InWorld ? (__instance as CorpseController)?.Weapon ?? (__instance as CruelController)?.Weapon : null;
                return _applying || !IsPuppet(__instance);
            }

            private static void Postfix(Creature __instance, HandItem __state) => Dropped(__instance, __state, Fate.WeaponDropped);
        }

        private static void Dropped(Creature c, HandItem item, Fate fate)
        {
            if (!item || !_byCreature.TryGetValue(c, out var l)) return;
            if (!c.IsDead) Tell(l.Id, fate);
            Items.Dropped(item);
        }

        // ---------------------------------------------------------------- guests' creatures do not think

        [HarmonyPatch, RequiredPatch("creatures")]
        private static class NoThinking
        {
            private static IEnumerable<MethodBase> TargetMethods() => typeof(Creature).Assembly.GetTypes().Where(t => typeof(Creature).IsAssignableFrom(t))
                .SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                .Where(m => (m.Name == "Update" || m.Name == "CheckContinueAttackSerie") && m.ReturnType == typeof(void) && !m.IsAbstract);

            private static bool Prefix(Creature __instance)
            {
                if (!Session.IsGuest || !IsPuppet(__instance)) return true;
                if (__instance is GrueController grue && !grue.IsDead && !grue.IsAppearing() && grue._isPlayingAppearance) grue.FinishAppearing();
                else if (__instance is CruelController cruel) cruel.UpdateEyesEmission(cruel.EnemyCharacter);
                return false;
            }
        }

        [HarmonyPatch]
        private static class NoHealing
        {
            private static IEnumerable<MethodBase> TargetMethods() => new[] { AccessTools.Method(typeof(CharacterBase), "PerformBuffs"), AccessTools.Method(typeof(CharacterBase), "HealthStaminaRecovery") };

            private static bool Prefix(CharacterBase __instance, MethodBase __originalMethod)
            {
                if (!Session.IsGuest || __instance == MainChar.Instance?.Character || !IsPuppet(__instance.GetComponent<Creature>())) return true;
                if (__originalMethod.Name != "PerformBuffs" || __instance.Buffs.Count == 0) return false;
                // What a debuff does is up to the host. Here it only has to be seen, and to end.
                foreach (var b in __instance.Buffs.Where(b => b && b.Duration == BuffDuration.Short && (b.LifeTimeRemain -= 0.2f) <= 0f).ToArray()) DropBuff(__instance, b);
                var body = __instance._bodyEffectsController;
                if (body && !__instance.IsPoisoned()) body.HidePoison();
                if (body && !__instance.HasPeriodicDamage()) body.HideBleedingEffect();
                return false;
            }
        }

        [HarmonyPatch(typeof(NissScramblingAnimatorState), nameof(NissScramblingAnimatorState.OnStateExit))]
        private static class NoAgent { private static void Postfix(Animator animator) { if (Session.IsGuest) animator.GetComponent<NavMeshAgent>().enabled = false; } }

        [HarmonyPatch(typeof(PrisonerController), nameof(PrisonerController.AddCurseDebaffAfterTime))]
        private static class CurseTheRightOne
        {
            private static bool Prefix(PrisonerController __instance, ref IEnumerator __result)
            {
                if (!CoopMod.InWorld || (__instance.EnemyCharacter == MainChar.Instance.Character && !Downed.IsDown)) return true;
                __result = Nothing();
                return false;
            }

            private static IEnumerator Nothing() { yield break; }
        }

        [HarmonyPatch(typeof(SmallSpider), nameof(SmallSpider.OnTriggerEnter))]
        private static class Squashed
        {
            private static void Postfix(SmallSpider __instance, Collider other)
            {
                if (!Session.IsGuest || !CoopMod.InWorld || !other.GetComponent<MainChar>() || !_byCreature.TryGetValue(__instance, out var l)) return;
                if (Game.IsPlayerControlLocked || MainChar.Instance.x != 0f || MainChar.Instance.y != 0f) Tell(l.Id, Fate.Removed);
            }
        }

        // ---------------------------------------------------------------- host: creatures hunt everybody

        [HarmonyPatch(typeof(DetectionZone), nameof(DetectionZone.ScanForPlayer)), RequiredPatch("creatures")]
        private static class SeeEverybody
        {
            private static bool Prefix(DetectionZone __instance, Vector3? sightOrigin)
            {
                if (!Session.Active) return true;
                var c = __instance._creature;
                if (Session.IsGuest) return !IsPuppet(c);
                if (!CoopMod.InWorld || !_byCreature.TryGetValue(c, out var l)) return true;
                Look(c, l, sightOrigin);
                return false;
            }
        }

        private static void Look(Creature c, Linked l, Vector3? sightOrigin)
        {
            float range = c.GetEffectiveVisionRange();
            c.UpdateDetectionZoneRadius(range);
            var at = c.transform.position;
            var current = c.EnemyCharacter;
            if (current && (!CanBeSeen(current) || Within(current, at, range + 5f) && !Within(current, at, range))) { c.SetEnemy(null); current = null; }
            if (current && Time.time < l.NextTarget) return;
            l.NextTarget = Time.time + 1f;
            var eye = sightOrigin ?? (c.ControlPoint ? c.ControlPoint.position : at);
            CharacterBase best = null;
            float bestDistance = current ? (current.transform.position - at).magnitude * 0.7f : range;
            foreach (var who in Everybody())
            {
                float d = (who.transform.position - at).magnitude;
                if (who == current || d > bestDistance || d > range || !CanBeSeen(who) || !NoWall(eye, who)) continue;
                best = who;
                bestDistance = d;
            }
            if (best) c.SetEnemy(best);
        }

        private static IEnumerable<CharacterBase> Everybody()
        {
            yield return MainChar.Instance.Character;
            foreach (var a in Avatars.All) if (a.Root) yield return a.Character;
        }

        private static bool Within(CharacterBase who, Vector3 at, float range) => (who.transform.position - at).sqrMagnitude <= range * range;

        private static bool CanBeSeen(CharacterBase who)
        {
            if (who.IsDead) return false;
            if (who == MainChar.Instance.Character) return !MainChar.Instance.IgnoredForEnemy && !Downed.IsDown;
            var a = Avatars.Of(who);
            return a != null && (a.Flags & (HeroFlags.Down | HeroFlags.Ignored | HeroFlags.Hidden)) == 0;
        }

        private static bool NoWall(Vector3 eye, CharacterBase who)
        {
            var to = who.transform.position + Vector3.up * 1.5f;
            // Walls of a floor above the local hero are moved to a layer of their own.
            return !Physics.Linecast(eye, to, MainChar._wallsDoorsLayerMask | LayerMask.GetMask(Layers.HideableModules), QueryTriggerInteraction.Ignore);
        }

        [HarmonyPatch(typeof(Creature), nameof(Creature.GetHearingEnemyRange)), RequiredPatch("creatures")]
        private static class HearEverybody
        {
            private static bool Prefix(Creature __instance, CharacterBase enemyChar, ref float __result)
            {
                var a = Session.IsHost ? Avatars.Of(enemyChar) : null;
                if (a == null) return true;
                __result = __instance.GetEffectiveVisionRange() - a.Noiseless;
                return false;
            }
        }

        [HarmonyPatch(typeof(Creature), nameof(Creature.IsTargetDetectedInVisionSector)), RequiredPatch("creatures")]
        private static class NoticeEverybody
        {
            private static bool Prefix(Creature __instance, CharacterBase enemyChar, ref bool __result)
            {
                var a = Session.IsHost ? Avatars.Of(enemyChar) : null;
                if (a == null) return true;
                __result = false;
                var to = __instance.transform.position - enemyChar.transform.position;
                if (Vector3.Angle(__instance.transform.forward, to) <= 90f) return false;
                float range = __instance.GetEffectiveVisionRange();
                var eyes = __instance.Character.NightVision;
                float dark = eyes == BuffStrength.Low ? 0.4f : eyes == BuffStrength.Medium ? 0.6f : eyes == BuffStrength.High ? 0.8f : 1f;
                if (enemyChar.LightLevel <= 0f) range *= dark;
                else if (enemyChar.LightLevel <= 2f && (a.Flags & HeroFlags.ScoutLamp) != 0) range *= 0.5f + dark * 0.5f;
                __result = to.magnitude <= Mathf.Max(range, __instance.GetHearingEnemyRange(enemyChar));
                if (__result && _byCreature.TryGetValue(__instance, out var l)) l.Noticed = Time.time;
                return false;
            }
        }

        /// <summary>Ladders, ropes and level exits freeze every creature in the game for one player.</summary>
        [HarmonyPatch(typeof(Game), nameof(Game.FreezeCreatures)), RequiredPatch("creatures")]
        private static class NoFreezing { private static bool Prefix() => !Session.Active || Flow.Lobby.LevelEnds || (Flow.PauseVote.Applying && Session.IsHost); }

        // ---------------------------------------------------------------- noise

        [HarmonyPatch(typeof(EffectsManager), nameof(EffectsManager.SendSignal), typeof(Vector3), typeof(float), typeof(float), typeof(bool), typeof(string), typeof(bool), typeof(bool))]
        private static class Noise
        {
            private static bool Prefix(EffectsManager __instance, Vector3 position, float radius, float speed, bool checkRaycast, string familyId, bool isStandAllowed, bool playScream)
            {
                if (!CoopMod.InWorld) return true;
                if (Session.IsGuest)
                {
                    if (_applying || Items.Applying) return false;
                    var w = Session.Begin(Msg.Noise);
                    w.Place(position); w.Float(radius); w.Float(speed); w.Bool(checkRaycast); w.String(familyId ?? ""); w.Bool(isStandAllowed); w.Bool(playScream);
                    Session.Send(w, Session.HostId);
                    return false;
                }
                // The game drops noise far from the hero, though a guest may be right there.
                if ((MainChar.Instance.transform.position - position).sqrMagnitude <= 900f) return true;
                if (Avatars.All.Any(a => a.Root && (a.Position - position).sqrMagnitude <= 900f)) Emit(__instance, position, radius, speed, checkRaycast, familyId, isStandAllowed, playScream);
                return false;
            }
        }

        /// <summary>The game takes the height of a noise from the local hero, who may be on another floor than the one who made it.</summary>
        [HarmonyPatch(typeof(AiSignalizer), nameof(AiSignalizer.OnTriggerEnter))]
        private static class HearOnThisFloor
        {
            private static void Prefix(AiSignalizer __instance) { if (Session.IsHost && CoopMod.InWorld) _ear = __instance.transform.position; }
            private static void Finalizer() => _ear = null;
        }

        private static Vector3? _ear;

        [HarmonyPatch(typeof(CreatureHelper), nameof(CreatureHelper.GetRandomNavmeshPoint))]
        private static class FloorOfNoise
        {
            private static void Prefix(ref Vector3 pointPosition)
            {
                if (_ear is Vector3 at) pointPosition.y = Everybody().OrderBy(p => (p.transform.position - at).sqrMagnitude).First().transform.position.y;
            }
        }

        private static void Emit(EffectsManager effects, Vector3 position, float radius, float speed, bool checkRaycast, string familyId, bool isStandAllowed, bool playScream)
        {
            var free = effects.GetComponentsInChildren<AiSignalizer>(false).FirstOrDefault(s => s.IsReady);
            if (!free) free = Object.Instantiate(effects.AiSignalizedPrefab, effects.transform).GetComponent<AiSignalizer>();
            free.SendSignal(position, radius, speed, checkRaycast, familyId, isStandAllowed, playScream);
        }

        private static void OnNoise(byte from, NetReader r)
        {
            if (!Session.IsHost) return;
            Emit(EffectsManager.Instance, r.Place(), r.Float(), r.Float(), r.Bool(), r.String() ?? "", r.Bool(), r.Bool());
        }

        [HarmonyPatch(typeof(EffectsManager), nameof(EffectsManager.SendSignal), typeof(Vector3), typeof(float), typeof(Weapon))]
        private static class NoiseOfWeapon { private static bool Prefix(Weapon weapon) => !Session.IsGuest || !weapon.GetComponentInParent<Creature>(); }

        /// <summary>A guest walked into a place that calls creatures.</summary>
        [HarmonyPatch(typeof(CreatureCallTrigger), nameof(CreatureCallTrigger.OnTriggerEnter))]
        private static class Called
        {
            private static void Prefix(CreatureCallTrigger __instance, out bool __state) => __state = __instance.enabled;
            private static void Postfix(CreatureCallTrigger __instance, bool __state)
            {
                if (!Session.IsGuest || !CoopMod.InWorld || !__state || __instance.enabled) return;
                if (!(Items.IdOf(__instance) is string id)) return;
                var w = Session.Begin(Msg.CreatureCall);
                w.String(id);
                w.Place(MainChar.Instance.transform.position);
                Session.Send(w, Session.HostId);
            }
        }

        private static void OnCall(byte from, NetReader r)
        {
            var o = Items.Find(r.String());
            var trigger = o ? o.GetComponent<CreatureCallTrigger>() : null;
            var at = r.Place();
            if (!Session.IsHost || !trigger || !trigger.enabled) return;
            foreach (var c in trigger.Creatures)
                if (c && !c.IsDead && c.gameObject.activeSelf) trigger.StartCoroutine(trigger.MoveToPointWithDelay(c, trigger.CallPoint && c.IsPathAvailable(trigger.CallPoint.position) ? trigger.CallPoint.position : at));
            trigger.DisableTrigger();
        }
    }
}
