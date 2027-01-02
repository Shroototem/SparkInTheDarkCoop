using System.Linq;
using Actions;
using HarmonyLib;
using SparkCoop.Core;
using SparkCoop.Net;
using UI;
using UnityEngine;
using UnityEngine.InputSystem;
using Object = UnityEngine.Object;

namespace SparkCoop.Sync
{
    /// <summary>
    /// A fallen player watches one who still stands. Camera, ears and the light around the hero go along, and the
    /// host sends the creatures of that area.
    /// </summary>
    internal sealed class Watching : Module
    {
        private const float FirstTheBody = 4f;

        private static Avatar _friend;
        private static float _from;
        private static Vector3 _ears, _light, _earsAt, _lightAt;
        private static bool _choice;

        public static string Hint => _friend == null ? "" : "\nWatching " + Session.NameOf(_friend.Id) + (_choice ? ". Click to watch somebody else." : ".");

        /// <summary>Host: where this guest looks.</summary>
        public static Vector3 EyesOf(Avatar guest)
        {
            if (!guest.Down || guest.Watches == Session.All) return guest.Motion.Latest;
            return guest.Watches == Session.HostId ? MainChar.Instance.transform.position : Avatars.Of(guest.Watches)?.Motion.Latest ?? guest.Motion.Latest;
        }

        public override void Init() => Session.On(Msg.Watch, (from, r) => { var a = Avatars.Of(from); if (a != null) a.Watches = r.Byte(); });
        public override void WorldClosing() { if (_friend != null) Look(null); }

        public override void Update()
        {
            if (!CoopMod.InWorld || !MainChar.Instance) return;
            if (!Downed.IsDown)
            {
                _from = Time.time + FirstTheBody;
                if (_friend != null) Look(null);
                return;
            }
            if (Time.time < _from) return;
            var standing = Avatars.All.Where(a => a.Root && !a.Down && !a.Hidden).OrderBy(a => a.Id).ToList();
            _choice = standing.Count > 1;
            int at = standing.IndexOf(_friend);
            bool next = _choice && !Cursor.visible && (Mouse.current?.leftButton.wasPressedThisFrame == true || Gamepad.current?.buttonSouth.wasPressedThisFrame == true);
            if (at < 0 || next) { var who = standing.Count == 0 ? null : standing[(at + 1) % standing.Count]; if (who != _friend) Look(who); }
        }

        public override void LateUpdate()
        {
            if (_friend == null || !_friend.Root) return;
            var hero = MainChar.Instance;
            hero.AudioListener.transform.position = _friend.Position + _ears;
            hero.DefaultPointLight.transform.position = _friend.Position + _light;
        }

        private static void Look(Avatar friend)
        {
            var hero = MainChar.Instance;
            if (!hero) { _friend = null; return; }
            var ears = hero.AudioListener.transform;
            var light = hero.DefaultPointLight.transform;
            if (_friend == null) { _ears = ears.position - hero.transform.position; _light = light.position - hero.transform.position; _earsAt = ears.localPosition; _lightAt = light.localPosition; }
            _friend = friend;
            if (friend == null) { ears.localPosition = _earsAt; light.localPosition = _lightAt; }
            var target = friend != null ? friend.Root.transform : hero.transform;
            if (ExperimentalCamera.Instance) ExperimentalCamera.Instance.Player = target;
            // Lights are only on near the player.
            foreach (var l in Object.FindObjectsOfType<StaticLightPoint>(true)) l._playerTransform = target;
            foreach (var l in Object.FindObjectsOfType<StaticLampAction>(true)) l._playerTransform = target;
            if (!Session.IsGuest) return;
            var w = Session.Begin(Msg.Watch);
            w.Byte(friend?.Id ?? Session.All);
            Session.Send(w, Session.HostId);
        }

        [HarmonyPatch(typeof(StaticLightPoint), nameof(StaticLightPoint.IsPlayerAvailable))]
        private static class LightSeesFriend
        {
            private static bool Prefix(StaticLightPoint __instance, ref bool __result)
            {
                if (_friend == null || !_friend.Root) return true;
                var eye = _friend.Position + Vector3.up * 1.5f;
                var lamp = __instance.PointLight.transform.position;
                lamp.y = eye.y + 1.5f;
                __result = !Physics.Raycast(lamp, eye - lamp, Vector3.Distance(lamp, eye), __instance._layerMask);
                return false;
            }
        }

        /// <summary>A lamp that somebody switches on meanwhile looks for the player again. The one who watches is not there.</summary>
        [HarmonyPatch(typeof(StaticLampAction), nameof(StaticLampAction.ApplyActiveRuntimeState))]
        private static class LampSeesFriend { private static void Postfix(StaticLampAction __instance) { if (_friend != null && _friend.Root) __instance._playerTransform = _friend.Root.transform; } }

        [HarmonyPatch(typeof(StaticLightPoint), nameof(StaticLightPoint.Start))]
        private static class NewLightSeesFriend { private static void Postfix(StaticLightPoint __instance) { if (_friend != null && _friend.Root) __instance._playerTransform = _friend.Root.transform; } }

        /// <summary>A healing lamp beside the friend heals the friend, not the one who watches.</summary>
        [HarmonyPatch(typeof(StaticLampAction), nameof(StaticLampAction.CheckPlayerHealing))]
        private static class NoHealingFromAfar { private static bool Prefix() => !Downed.IsDown; }

        /// <summary>The fallen can't move, but they can look around.</summary>
        [HarmonyPatch(typeof(ExperimentalCamera), nameof(ExperimentalCamera.IsRotationControlLocked), MethodType.Getter)]
        private static class LookAround { private static void Postfix(ref bool __result) { if (Downed.IsDown && !Cursor.visible) __result = false; } }
    }
}
