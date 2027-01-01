using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HandItems;
using HarmonyLib;
using MelonLoader;
using SparkCoop.Core;
using SparkCoop.Flow;
using SparkCoop.Net;
using SparkCoop.Screens;
using UI;
using UI.Screens;
using UnityEngine;
using UnityEngine.AI;

namespace SparkCoop.Sync
{
    /// <summary>
    /// Nobody dies while others still stand. A fallen hero drops weapon and shield, keeps everything else and lies on
    /// the ground until the others rest: that brings them to the campfire, and they rest too. When everybody is down, the host's game does what the game does after a death.
    /// </summary>
    internal sealed class Downed : Core.Module
    {
        public static bool IsDown { get; private set; }
        private static bool _ending;
        private static Vector3 _safeSpot;
        private static float _nextSpot;

        public override void WorldReady() { Reset(); _safeSpot = MainChar.Instance.transform.position; }
        public override void WorldClosing()
        {
            // The host keeps the hero when the level changes: at the campfire between the levels everybody stands again.
            if (IsDown && MainChar.Instance) Stand(MainChar.Instance);
            Reset();
        }

        private static void Reset()
        {
            IsDown = _ending = false;
            Overlay.Hint = null;
        }

        // ---------------------------------------------------------------- falling

        private static void Fall(MainChar hero, MainChar.DeathType type)
        {
            if (IsDown) return;
            IsDown = true;
            Log.Info("Downed", $"The local hero is down ({type}).");
            hero.InterruptFirstAid();
            hero.InterruptWeaponForging();
            UserInterface.Instance.HideAllDialogs();
            hero.Character.RemoveAllDebuffs(onlyTemp: true);
            hero.IgnoredForEnemy = true;
            Game.IsPlayerControlLocked = true;
            hero.ActionZone.ClearActiveDisplay();
            hero.ActionZone.ResetActiveObjects();
            var way = TransitionWay.Instance;
            if (way && way.Camera.enabled)
            {
                // Nobody can reach a crawl tunnel: they lie where they went in.
                hero.EndTransitionAnimation();
                hero.SetRegularMoveSpeed();
                way.FinalizeTranzition();
                hero.GetComponent<Rigidbody>().isKinematic = false;
                hero.transform.position = _safeSpot;
            }
            var held = new[] { hero.GetLeftHandItem(), hero.GetRightHandItem() };
            bool lost = type == MainChar.DeathType.DeadFromAbyss;
            // They fall out of the hands like in the game's own death. In an abyss they are gone.
            foreach (var item in held.Where(i => i is Weapon || i is Shield))
            {
                hero.Inventory.DropItem(item, !lost);
                if (lost) item.DestroyItem();
                else item.EnablePhysics(true, true);
            }
            // Something like picking a lock already put the weapons away, and remembers them.
            if (held.Any(i => i)) hero.TakeOffHandItems();
            if (lost) MelonCoroutines.Start(OutOfTheAbyss(hero));
            else LayDown(hero);
        }

        private static void LayDown(MainChar hero)
        {
            var body = hero.GetComponent<Rigidbody>();
            body.velocity = Vector3.zero;
            hero._animator.SetTrigger(MainCharAnimationParams.LayDown);
            hero.UpdateAnimationLayer();
        }

        private static IEnumerator OutOfTheAbyss(MainChar hero)
        {
            yield return new WaitForSeconds(1.6f);
            if (!IsDown || !hero) yield break;
            hero._animator.SetBool(MainCharAnimationParams.FallingFrontDeath, false);
            hero._animator.SetBool(MainCharAnimationParams.FallingBackDeath, false);
            hero._animator.Play("Idle_1S", 0);
            hero.GetComponent<Rigidbody>().velocity = Vector3.zero;
            hero.transform.position = _safeSpot;
            hero.GetComponent<CapsuleCollider>().enabled = true;
            LayDown(hero);
        }

        // ---------------------------------------------------------------- getting up

        /// <summary>The screen is black and the rest begins: on their feet beside the one who started it, at 1 health. The rest heals them like the others.</summary>
        public static void StandForRest(Vector3 friend)
        {
            if (!IsDown) return;
            var hero = MainChar.Instance;
            Overlay.Hint = null;
            hero.GetComponent<Rigidbody>().velocity = Vector3.zero;
            hero.transform.position = WorldTransfer.NextTo(friend);
            hero._animator.SetBool(MainCharAnimationParams.FallingFrontDeath, false);
            hero._animator.SetBool(MainCharAnimationParams.FallingBackDeath, false);
            hero._animator.ResetTrigger(MainCharAnimationParams.LayDown);
            hero._animator.Play("Idle_1S", 0);
            Stand(hero);
            Game.IsPlayerControlLocked = true;
        }

        private static void Stand(MainChar hero)
        {
            IsDown = false;
            Spare(hero);
            // The blow that brought them down can poison them after they fell. At 1 health that would kill at once.
            hero.Character.RemoveAllDebuffs(onlyTemp: true);
            foreach (string poison in hero.Character.Buffs.Where(b => b.SpecialEffect == BuffSpecialEffect.Poison).Select(b => b.Name).ToArray()) hero.Character.RemoveBuff(poison);
            hero.GetComponent<CapsuleCollider>().enabled = true;
            hero.GotUp();
            hero.ActionZone.enabled = true;
            hero.TakeOnHandItems();
            Game.IsPlayerControlLocked = false;
        }

        /// <summary>Keeps the last bit of life. At 1 health the darkness gathered before would kill again at once.</summary>
        private static void Spare(MainChar hero)
        {
            hero.Character.GetSpec(CharSpecType.Health).CurrentValue = 1f;
            var darkness = hero.Character.GetSpec(CharSpecType.Darkness);
            if (darkness == null || darkness.CurrentValue <= 0f) return;
            darkness.CurrentValue = 0f;
            hero.Character.RemoveAllDebuffs(onlyTemp: true);
        }

        // ---------------------------------------------------------------- every frame

        public override void Update()
        {
            var hero = MainChar.Instance;
            if (!CoopMod.InWorld || !hero) return;
            if (IsDown)
            {
                Spare(hero);
                hero.IgnoredForEnemy = true;
                Game.IsPlayerControlLocked = true;
                Overlay.Hint = "You have fallen. You come back when the others rest at a campfire.";
            }
            else if (Time.time > _nextSpot && !(TransitionWay.Instance && TransitionWay.Instance.Camera.enabled))
            {
                _nextSpot = Time.time + 0.5f;
                if (!hero.Character.IsJumping && NavMesh.SamplePosition(hero.transform.position, out var hit, 0.4f, NavMesh.AllAreas)) _safeSpot = hit.position;
            }
            // Those who are still choosing a hero or loading can't help.
            if (Session.IsHost && IsDown && !_ending && Session.Players.Where(p => !p.IsHost && p.HasWorld).All(p => Avatars.Of(p.Id)?.Down == true))
            {
                _ending = true;
                Overlay.Hint = null;
                MelonCoroutines.Start(CoopMod.Get<Lobby>().AllFallen());
            }
        }

        // ---------------------------------------------------------------- hooks

        [HarmonyPatch(typeof(MainChar), nameof(MainChar.Death)), RequiredPatch("falling and getting up")]
        private static class InsteadOfDeath
        {
            private static bool Prefix(MainChar __instance, MainChar.DeathType deathType)
            {
                // Between two worlds nobody can die.
                if (!CoopMod.InWorld) return !CoopMod.Session.Active;
                Safe.Run("falling", () => Fall(__instance, deathType));
                return false;
            }
        }

        [HarmonyPatch(typeof(MainChar), nameof(MainChar.Update)), RequiredPatch("falling and getting up")]
        private static class NoMoving { private static bool Prefix() => !IsDown; }

        [HarmonyPatch(typeof(MainChar), nameof(MainChar.DoAction)), RequiredPatch("falling and getting up")]
        private static class NoActions { private static bool Prefix() => !IsDown; }

        [HarmonyPatch, RequiredPatch("falling and getting up")]
        private static class NoMoreDamage
        {
            private static IEnumerable<MethodBase> TargetMethods() => typeof(MainChar).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(m => m.Name.StartsWith("Damaged") || m.Name == "FallBack");
            private static bool Prefix() => !IsDown && (CoopMod.InWorld || !CoopMod.Session.Active);
        }

        /// <summary>It would fade the screen to black and switch the hero's animation off.</summary>
        [HarmonyPatch(typeof(MainChar), nameof(MainChar.FallAbyssCompletion)), RequiredPatch("falling and getting up")]
        private static class NoAbyssEnding
        {
            private static bool Prefix(ref IEnumerator __result)
            {
                if (!CoopMod.InWorld) return true;
                __result = new object[0].GetEnumerator();
                return false;
            }
        }

        /// <summary>The game's own end of a run is decided by the host.</summary>
        [HarmonyPatch, RequiredPatch("no lonely death screen")]
        private static class NoDeathScreen
        {
            private static IEnumerable<MethodBase> TargetMethods() => typeof(UserInterface).GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(m => m.Name == "ShowAfterDeathEvent" || m.Name == "Death")
                .Concat(typeof(DeathScreen).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(m => m.Name == "Show"));
            private static bool Prefix() => !CoopMod.InWorld;
        }
    }
}
