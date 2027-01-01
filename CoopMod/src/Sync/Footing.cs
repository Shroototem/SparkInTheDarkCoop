using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using SparkCoop.Core;
using UnityEngine;

namespace SparkCoop.Sync
{
    /// <summary>
    /// Pressure plates and floors with spikes react to the other players too. Every game knows where everybody
    /// stands, so nothing is sent: each one lets its own plates and spikes run.
    /// </summary>
    internal sealed class Footing : Module
    {
        private sealed class Floor
        {
            public StonePressurePlate Plate;
            public StaticTrapZone Zone;
            public Collider[] Area;
            public bool Hero;
            public readonly HashSet<byte> Friends = new HashSet<byte>();
            public Object Thing => Plate ? (Object)Plate : Zone;
        }

        private const float Foot = 0.35f;
        private static readonly List<Floor> _all = new List<Floor>();

        public override void WorldReady()
        {
            _all.Clear();
            foreach (var p in Object.FindObjectsOfType<StonePressurePlate>(true)) Add(new Floor { Plate = p }, p);
            foreach (var z in Object.FindObjectsOfType<StaticTrapZone>(true)) Add(new Floor { Zone = z }, z);
        }

        private static void Add(Floor f, Component c)
        {
            f.Area = c.GetComponents<Collider>().Where(k => k.isTrigger).ToArray();
            if (f.Area.Length > 0) _all.Add(f);
        }

        public override void WorldClosing() => _all.Clear();

        public override void Update()
        {
            if (!CoopMod.InWorld || !CoopMod.OnBeat(2)) return;
            _all.RemoveAll(f => !f.Thing);
            foreach (var f in _all)
            {
                var c = (MonoBehaviour)f.Thing;
                foreach (var a in Avatars.All)
                {
                    bool on = c.isActiveAndEnabled && a.Root && a.Root.activeSelf && !a.Down && StandsOn(f, a.Position);
                    if (on == f.Friends.Contains(a.Id)) continue;
                    if (on) { f.Friends.Add(a.Id); Enter(f, a); } else Leave(f, a.Id);
                }
                foreach (byte gone in f.Friends.Where(id => Avatars.Of(id) == null).ToArray()) Leave(f, gone);
            }
        }

        private static bool StandsOn(Floor f, Vector3 feet)
        {
            feet.y += 0.1f;
            foreach (var area in f.Area) if (area.enabled && (area.ClosestPoint(feet) - feet).sqrMagnitude < Foot * Foot) return true;
            return false;
        }

        private static void Enter(Floor f, Avatar a) { if (f.Plate) f.Plate.OnTriggerEnter(a.Feet); else if (!f.Hero && f.Friends.Count == 1) f.Zone.StartTraps(); }

        private static void Leave(Floor f, byte id)
        {
            f.Friends.Remove(id);
            // The plate itself notices when somebody is gone from the world.
            if (f.Plate) { var a = Avatars.Of(id); if (a != null) f.Plate.OnTriggerExit(a.Feet); }
            else if (f.Zone && !f.Hero && f.Friends.Count == 0) f.Zone.StopTraps();
        }

        [HarmonyPatch(typeof(StonePressurePlate), nameof(StonePressurePlate.TryGetValidCreatureRoot))]
        private static class FriendsCount
        {
            private static bool Prefix(Collider other, ref Transform root, ref bool __result)
            {
                var a = CoopMod.InWorld ? Avatars.All.FirstOrDefault(f => f.Feet == other) : null;
                if (a == null) return true;
                root = a.Root.transform;
                __result = true;
                return false;
            }
        }

        [HarmonyPatch(typeof(StaticTrapZone), nameof(StaticTrapZone.OnTriggerEnter))]
        private static class HeroEnters { private static void Prefix(StaticTrapZone __instance, Collider other) => Hero(__instance, other, true); }

        [HarmonyPatch(typeof(StaticTrapZone), nameof(StaticTrapZone.OnTriggerExit))]
        private static class HeroLeaves { private static bool Prefix(StaticTrapZone __instance, Collider other) => !Hero(__instance, other, false); }

        /// <summary>Returns whether somebody else is still on this floor.</summary>
        private static bool Hero(StaticTrapZone zone, Collider other, bool on)
        {
            var f = CoopMod.InWorld && other.GetComponent<MainChar>() ? _all.FirstOrDefault(x => x.Zone == zone) : null;
            if (f == null) return false;
            f.Hero = on;
            return f.Friends.Count > 0;
        }
    }
}
