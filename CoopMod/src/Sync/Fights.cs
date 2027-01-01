using System.Collections.Generic;
using System.Linq;
using HandItems;
using HarmonyLib;
using Management;
using SparkCoop.Core;
using SparkCoop.Flow;
using SparkCoop.Net;
using UnityEngine;

namespace SparkCoop.Sync
{
    /// <summary>What the others see and hear of a player's shots and throws, and, if the host allows it, players hurting each other.</summary>
    internal sealed class Fights : Module
    {
        private const float Girth = 0.4f;

        private static readonly Dictionary<byte, Flying> _flying = new Dictionary<byte, Flying>();
        private static readonly HashSet<byte> _struck = new HashSet<byte>();
        private static Component _shot;
        private static Vector3 _shotAt;

        public override void Init()
        {
            Session.On(Msg.Shot, OnShot);
            Session.On(Msg.HeroHurt, OnHurt);
        }

        public override void WorldClosing() { foreach (var f in _flying.Values) if (f) Object.Destroy(f.gameObject); _flying.Clear(); _shot = null; }

        // ---------------------------------------------------------------- bolts and daggers in the air

        private static void Tell(HandItem item, Vector3 velocity, bool thrown)
        {
            _shot = item;
            _shotAt = item.transform.position;
            if (!CoopMod.InWorld || !(Items.IdOf(item) is string id)) return;
            var w = Session.Begin(Msg.Shot);
            w.String(id);
            w.String(ItemData.PrefabOf(item.GetComponent<SaveableObject>()));
            w.Place(item.transform.position);
            w.Vec3(velocity);
            w.Bool(thrown);
            Session.Send(w);
        }

        [HarmonyPatch(typeof(Crossbow), nameof(Crossbow.Shoot))]
        private static class Shoot
        {
            private static void Prefix(Crossbow __instance, out Bolt __state) => __state = __instance._isCrossbowCharged ? __instance.BoltPoint.GetComponentInChildren<Bolt>() : null;

            private static void Postfix(Bolt __state)
            {
                var body = __state && __state.IsFlying ? __state.GetComponent<Rigidbody>() : null;
                // The game pushes it: the speed is there with the next step of the physics.
                if (body) Tell(__state, body.velocity.sqrMagnitude > 1f ? body.velocity : body.GetAccumulatedForce() * Time.fixedDeltaTime / body.mass, false);
            }
        }

        [HarmonyPatch(typeof(Weapon), nameof(Weapon.Throw))]
        private static class Throw
        {
            private static void Prefix(Weapon __instance, out bool __state) => __state = !__instance._isThrown;
            private static void Postfix(Weapon __instance, bool __state) { if (__state) Tell(__instance, MainChar.Instance.transform.forward * __instance._throwForce / Mathf.Max(0.1f, __instance._rigidbody.mass), true); }
        }

        private static void OnShot(byte from, NetReader r)
        {
            string id = r.String(), prefab = r.String();
            var at = r.Place();
            var velocity = r.Vec3();
            bool thrown = r.Bool();
            if (!CoopMod.InWorld) return;
            Landed(from);
            var sounds = thrown ? SoundManager.Instance.MissedAttackLight : SoundManager.Instance.CrossbowShooting;
            SoundManager.Instance.PlayEffect3D(sounds[Random.Range(0, sounds.Count)], at);
            var o = Avatars.Copy(id, prefab);
            if (!o) return;
            o.transform.SetPositionAndRotation(at, Quaternion.LookRotation(velocity));
            var f = _flying[from] = o.AddComponent<Flying>();
            f.Velocity = velocity;
            f.Spin = thrown ? 1080f : 0f;
        }

        /// <summary>The shot of this player hit something: what is left of it comes as an item.</summary>
        public static void Landed(byte from)
        {
            if (_flying.TryGetValue(from, out var f) && f) Object.Destroy(f.gameObject);
            _flying.Remove(from);
        }

        private sealed class Flying : MonoBehaviour
        {
            public Vector3 Velocity;
            public float Spin;
            private float _until;

            private void Start() => _until = Time.time + 2f;

            private void Update()
            {
                var step = Velocity * Time.deltaTime;
                if (Time.time > _until || Physics.Raycast(transform.position, step, step.magnitude, ~0, QueryTriggerInteraction.Ignore)) { Destroy(gameObject); return; }
                transform.position += step;
                Velocity += Physics.gravity * Time.deltaTime;
                if (Spin > 0f) transform.Rotate(Vector3.right * (Spin * Time.deltaTime)); else transform.rotation = Quaternion.LookRotation(Velocity);
            }
        }

        // ---------------------------------------------------------------- players hurting each other

        public override void Update()
        {
            var hero = MainChar.Instance;
            if (!CoopMod.InWorld || !hero || !Rules.Has(Rule.FriendlyFire) || Downed.IsDown) { _shot = null; return; }
            var hands = new[] { HandOf(hero.GetRightHandWeapon(), hero.RightHandPoint), HandOf(hero.GetLeftHandWeapon(), hero.LeftHandPoint) };
            if (!hands.Any(h => h && h.IsAttacking)) _struck.Clear();
            foreach (var weapon in hands)
            {
                if (!weapon || !weapon.IsAttacking) continue;
                // Handle and blade are parts of their own.
                var blade = weapon.GetComponents<Collider>();
                foreach (var a in Targets())
                    if (!_struck.Contains(a.Id) && Heights.Any(h => blade.Any(b => b.bounds.SqrDistance(a.Position + Vector3.up * h) < Girth * Girth)))
                    {
                        _struck.Add(a.Id);
                        Hurt(a, hero.Character.GetWeaponDamage(weapon) * (weapon.AttackMultiplier > 0f ? weapon.AttackMultiplier : 1f), weapon);
                    }
            }
            FollowShot(hero);
        }

        private static readonly float[] Heights = { 0.3f, 0.7f, 1.1f, 1.5f };
        private static Weapon HandOf(Weapon held, Transform fist) => held ? held : fist.GetComponent<Weapon>();
        private static IEnumerable<Avatar> Targets() => Avatars.All.Where(a => a.Root && a.Root.activeSelf && !a.Down && (a.Flags & HeroFlags.Resting) == 0);

        private static void FollowShot(MainChar hero)
        {
            if (!_shot) return;
            var bolt = _shot as Bolt;
            var dagger = _shot as Weapon;
            if (!(bolt ? bolt.IsFlying : dagger._isThrown)) { _shot = null; return; }
            Vector3 from = _shotAt, to = _shot.transform.position;
            _shotAt = to;
            foreach (var a in Targets())
            {
                // The closest the shot came to them since the last frame, seen from above.
                Vector3 way = to - from, off = a.Position - from;
                way.y = off.y = 0f;
                float part = way.sqrMagnitude > 0f ? Mathf.Clamp01(Vector3.Dot(off, way) / way.sqrMagnitude) : 0f;
                float height = Mathf.Lerp(from.y, to.y, part) - a.Position.y;
                if ((off - way * part).sqrMagnitude > Girth * Girth || height < 0f || height > 1.9f) continue;
                Hurt(a, bolt ? bolt.Damage : hero.Character.GetWeaponDamage(dagger), dagger);
                _shot = null;
                if (bolt) { bolt.IsFlying = false; bolt.DestroyItem(); }
                else { dagger.SetAttackMode(false); dagger._isThrown = false; dagger._rigidbody.velocity = Vector3.zero; }
                return;
            }
        }

        private static void Hurt(Avatar a, float damage, Weapon weapon)
        {
            var at = a.Position + Vector3.up * 1.2f;
            EffectsManager.Instance.MakeBloodTrapEffect(DamageType.Normal, at);
            if (weapon) SoundManager.Instance.PlayEffectBodyHit(at, weapon); else SoundManager.Instance.PlayEffectBodyBolt(at, false);
            var w = Session.Begin(Msg.HeroHurt);
            w.Float(damage);
            Session.Send(w, a.Id);
        }

        private static void OnHurt(byte from, NetReader r)
        {
            float damage = r.Float();
            var hero = MainChar.Instance;
            var friend = Avatars.Of(from);
            if (!CoopMod.InWorld || !hero || friend == null || Downed.IsDown || hero.Character.IsDead || !Rules.Has(Rule.FriendlyFire)) return;
            // Whoever holds up a shield or weapon towards the blow has blocked it.
            if (hero.Character.IsDefensePosition && CreatureHelper.GetEnemySector(hero.transform, friend.Position) == EnemySector.FrontSector) return;
            hero.DamagedValue(DamageType.Normal, damage, MainChar.DeathType.DeadFromInjures);
        }
    }
}
