using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HandItems;
using HarmonyLib;
using Management;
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
        /// <summary>This hero died with a Dream Catcher: the game itself brings them back to their last campfire.</summary>
        public static bool Dreaming { get; private set; }
        /// <summary>This hero fell into an abyss. The body stays down there until the others rest.</summary>
        public static bool InAbyss { get; private set; }
        /// <summary>The last place where this hero stood on firm ground.</summary>
        public static Vector3 SafeSpot => _safeSpot;
        /// <summary>This player left while fallen and comes back now: they are down again until the next rest.</summary>
        public static HeroFlags StillFallen;
        /// <summary>How long the fallen can still leave, pause or wait when those who stood are gone.</summary>
        private const float LastChance = 15f;
        /// <summary>Seconds until the game is over for that reason, or 0.</summary>
        private static float _left;
        /// <summary>Host: who stood a moment ago.</summary>
        private static readonly HashSet<byte> _stood = new HashSet<byte>();
        private static bool _ending;
        private static Vector3 _safeSpot;
        private static float _nextSpot;

        public override void Init() => Session.On(Msg.LastChance, (from, r) => { if (Session.IsGuest) _left = r.Byte(); });
        public override void SessionEnded() => StillFallen = HeroFlags.None;
        public override void WorldReady()
        {
            Reset();
            var hero = MainChar.Instance;
            _safeSpot = hero.transform.position;
            if (StillFallen == HeroFlags.None) return;
            bool abyss = (StillFallen & HeroFlags.Hidden) != 0;
            StillFallen = HeroFlags.None;
            Fall(hero, abyss ? MainChar.DeathType.DeadFromAbyss : MainChar.DeathType.DeadFromCreatures, again: true);
            if (!abyss) return;
            hero.GetComponent<CapsuleCollider>().enabled = false;
            hero.GetComponent<Rigidbody>().isKinematic = true;
            hero.transform.position = _safeSpot + Vector3.down * 30f;
        }
        public override void WorldClosing()
        {
            // The host keeps the hero when the level changes: at the campfire between the levels everybody stands again.
            if (IsDown && MainChar.Instance) Stand(MainChar.Instance);
            EndDream();
            Reset();
        }

        private static void Reset()
        {
            IsDown = InAbyss = _ending = false;
            _left = 0f;
            _stood.Clear();
            Overlay.Hint = null;
        }

        /// <summary>The level ends before the Dream Catcher was used up: alive again, like after it.</summary>
        public static void EndDream()
        {
            var hero = MainChar.Instance;
            if (Dreaming && hero)
            {
                UserInterface.Instance.AlterDeathScreen.gameObject.SetActive(false);
                hero._animator.SetBool(MainCharAnimationParams.IsDead, false);
                var health = hero.Character.GetSpec(CharSpecType.Health);
                health.CurrentValue = health.MaxValue * 0.5f;
                hero.Character.Alive();
            }
            Dreaming = false;
        }

        // ---------------------------------------------------------------- falling

        private static void Fall(MainChar hero, MainChar.DeathType type, bool again = false)
        {
            if (IsDown) return;
            IsDown = true;
            Log.Info("Downed", $"The local hero is down ({type}).");
            if (Session.IsHost && !again) Remember();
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
            foreach (var item in held.Where(i => !again && Rules.Has(Rule.DropWeapons) && (i is Weapon || i is Shield)))
            {
                hero.Inventory.DropItem(item, !lost);
                if (lost) item.DestroyItem();
                else item.EnablePhysics(true, true);
            }
            // Something like picking a lock already put the weapons away, and remembers them.
            if (held.Any(i => i)) hero.TakeOffHandItems();
            InAbyss = lost;
            if (lost) MelonCoroutines.Start(IntoTheAbyss(hero));
            else LayDown(hero);
        }

        private static void LayDown(MainChar hero)
        {
            var body = hero.GetComponent<Rigidbody>();
            body.velocity = Vector3.zero;
            hero._animator.SetTrigger(MainCharAnimationParams.LayDown);
            hero.UpdateAnimationLayer();
        }

        /// <summary>They fall like in the game. Once out of sight the body stops, or it would fall for ever.</summary>
        private static IEnumerator IntoTheAbyss(MainChar hero)
        {
            yield return new WaitForSeconds(2.5f);
            if (InAbyss && hero) hero.GetComponent<Rigidbody>().isKinematic = true;
        }

        // ---------------------------------------------------------------- getting up

        /// <summary>The screen is black and the rest begins: on their feet beside the one who started it, at 1 health. The rest heals them like the others.</summary>
        public static void StandForRest(Vector3 friend)
        {
            if (!IsDown) return;
            var hero = MainChar.Instance;
            Overlay.Hint = null;
            hero.transform.position = WorldTransfer.NextTo(friend);
            Stand(hero);
            Game.IsPlayerControlLocked = true;
        }

        private static void Stand(MainChar hero)
        {
            IsDown = InAbyss = false;
            var body = hero.GetComponent<Rigidbody>();
            body.isKinematic = false;
            body.velocity = Vector3.zero;
            hero._animator.SetBool(MainCharAnimationParams.FallingFrontDeath, false);
            hero._animator.SetBool(MainCharAnimationParams.FallingBackDeath, false);
            hero._animator.ResetTrigger(MainCharAnimationParams.LayDown);
            hero._animator.Play("Idle_1S", 0);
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
            if (Dreaming && !hero.Character.IsDead) Dreaming = false;
            if (IsDown)
            {
                Spare(hero);
                hero.IgnoredForEnemy = true;
                Game.IsPlayerControlLocked = true;
                if (Session.IsGuest && _left > 0f) _left = Mathf.Max(0.01f, _left - Time.deltaTime);
                Overlay.Hint = _left > 0f ? LastWords() : "You have fallen. You come back when the others rest at a campfire." + Watching.Hint;
            }
            else if (Time.time > _nextSpot && !(TransitionWay.Instance && TransitionWay.Instance.Camera.enabled))
            {
                _nextSpot = Time.time + 0.5f;
                if (!hero.Character.IsJumping && NavMesh.SamplePosition(hero.transform.position, out var hit, 0.4f, NavMesh.AllAreas)) _safeSpot = hit.position;
            }
            if (Session.IsHost && !_ending) IsItOver();
        }

        private static string LastWords()
        {
            int seconds = Mathf.CeilToInt(_left);
            return "Nobody is left standing. The game is over " + (PauseVote.Paused ? seconds + " seconds after the pause." : "in " + seconds + " seconds.\nIn the pause menu you can still leave, or pause to wait for the others.");
        }

        /// <summary>
        /// Host. It is over at once when the last one who stood falls. When they left instead, or never came, the
        /// fallen get some time first: it may have been a crash or a lost connection.
        /// </summary>
        private static void IsItOver()
        {
            // Those who are still choosing a hero can't help; those who are loading can.
            var up = Session.Players.Where(p => p.IsHost ? !IsDown : (p.HasWorld || (Lobby.Seats.TryGetValue(p.Id, out var seat) && seat.Ready)) && Avatars.Of(p.Id)?.Down != true).Select(p => p.Id).ToList();
            if (up.Count > 0)
            {
                _stood.Clear();
                _stood.UnionWith(up.Where(id => id == Session.HostId || Avatars.Of(id)?.Motion.Any == true));
                if (_left > 0f) Count(0f);
                return;
            }
            if (_left <= 0f && !_stood.Any(id => Session.Player(id) != null)) { Count(LastChance); return; }
            _left -= Time.deltaTime;
            if (_left > 0f) return;
            _ending = true;
            Overlay.Hint = null;
            MelonCoroutines.Start(CoopMod.Get<Lobby>().AllFallen());
        }

        private static void Count(float seconds)
        {
            _left = seconds;
            var w = Session.Begin(Msg.LastChance);
            w.Byte((byte)seconds);
            Session.Send(w);
        }

        // ---------------------------------------------------------------- a fallen host loads the world again

        /// <summary>The save and when it was made. The next save, at a campfire, is another one, so this ends by itself.</summary>
        private static string Mark(string path) => !string.IsNullOrEmpty(path) && SaveGameSystem.GetShortSaveFileInfo(path) is ShortSaveFileInfo save ? System.IO.Path.GetFileName(path) + " " + save.SavedAtUtc.Ticks : "";
        public static bool FellIn(string save) => Settings.FallenIn.Value != "" && Settings.FallenIn.Value == Mark(save);
        public static void Remember() => Keep(Mark(SaveGameSystem.CurrentSaveFile));
        public static void Forget() => Keep("");
        private static void Keep(string mark)
        {
            if (Settings.FallenIn.Value == mark) return;
            Settings.FallenIn.Value = mark;
            Settings.Save();
        }

        // ---------------------------------------------------------------- hooks

        [HarmonyPatch(typeof(MainChar), nameof(MainChar.Death)), RequiredPatch("falling and getting up")]
        private static class InsteadOfDeath
        {
            private static bool Prefix(MainChar __instance, MainChar.DeathType deathType)
            {
                // Between two worlds nobody can die.
                if (!CoopMod.InWorld) return !CoopMod.Session.Active;
                if (Dreaming) return false;
                if (!IsDown && __instance.Inventory.HasDreamCatcher() && UserInterface.Instance.SleepingScreen.OriginalPlayerPosition != Vector3.zero) return Dreaming = true;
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

        /// <summary>Whoever loads this hero again must not start in the abyss.</summary>
        [HarmonyPatch(typeof(SaveGameSystem), nameof(SaveGameSystem.GetPlayerData)), RequiredPatch("saving")]
        private static class SavedOnFirmGround { private static void Postfix(PlayerData __result) { if (InAbyss && CoopMod.InWorld) __result.PlayerPosition = _safeSpot; } }

        /// <summary>It would fade the screen to black and switch the hero's animation off.</summary>
        [HarmonyPatch(typeof(MainChar), nameof(MainChar.FallAbyssCompletion)), RequiredPatch("falling and getting up")]
        private static class NoAbyssEnding
        {
            private static bool Prefix(ref IEnumerator __result)
            {
                if (!CoopMod.InWorld || Dreaming) return true;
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
            private static bool Prefix(MethodBase __originalMethod) => !CoopMod.InWorld || (Dreaming && __originalMethod.Name == "ShowAfterDeathEvent");
        }

        /// <summary>After a Dream Catcher the game sends every creature home. The others may be in the middle of a fight.</summary>
        [HarmonyPatch(typeof(CreatureHelper), nameof(CreatureHelper.SetAllCreaturesToHome))]
        private static class CreaturesStay { private static bool Prefix() => !CoopMod.InWorld; }
    }
}
