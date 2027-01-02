using System;
using System.Collections.Generic;
using System.Linq;
using Creatures;
using HandItems;
using SparkCoop.Core;
using SparkCoop.Net;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SparkCoop.Sync
{
    /// <summary>
    /// Bodies are loose: what touches them moves them, in the game where it happens. Whoever moves one tells the
    /// others where its middle is, and there the middle glides along and drags the limbs. Once it lies still, the
    /// exact place of every part is told, one time, so it lies the same for everybody. How a fresh body lies is up to
    /// the player next to it, who would see a correction. Everything else that no player does is up to the host; a
    /// guest's bodies are fixed while the guest is not near.
    /// </summary>
    internal sealed class Bodies : Core.Module
    {
        private const float Reach = 3f, Step = 0.05f, Exact = 0.01f, Glide = 0.2f, Hold = 3f, Watch = 20f;

        private sealed class Body
        {
            public uint Id;
            public GameObject Object;
            public Creature Creature;
            public Rigidbody Middle;
            /// <summary>In the same order in every game.</summary>
            public Rigidbody[] Parts;
            public bool Dead;
            public float MovedAt, ToldAt = -9f, HeardAt, Time = Glide;
            /// <summary>Who is moving it now.</summary>
            public byte Mover = Session.All;
            /// <summary>Where its middle is for everybody, and how it lies for everybody. Null while nobody told.</summary>
            public Pose? Known;
            public Pose[] Rest;
            /// <summary>It glides from here to the known place, or to how it lies.</summary>
            public Pose? From;
            public Pose[] FromAll;
            /// <summary>What it looked like a moment ago, and for how long it did not change.</summary>
            public Pose[] Last;
            public int Still;
            /// <summary>Which parts are loose when it is not fixed.</summary>
            public bool[] Loose;
            public bool Fixed;
            /// <summary>Its death is still played.</summary>
            public bool Falling => Creature && Creature.Animator && Creature.Animator.enabled;
            public bool Here => Object && Middle && Middle.gameObject.activeInHierarchy;
        }

        private static readonly Dictionary<uint, Body> _all = new Dictionary<uint, Body>();

        public override void Init()
        {
            Session.On(Msg.BodyMoved, OnMoved);
            Session.On(Msg.BodyRests, OnRests);
        }

        public override void WorldReady()
        {
            _all.Clear();
            foreach (var c in Object.FindObjectsOfType<Creature>(true)) Add(c);
            foreach (var d in Object.FindObjectsOfType<DeadCreature>(true)) Add(d);
        }

        public override void WorldClosing() => _all.Clear();

        /// <summary>A creature, or a body that was put into the level as one.</summary>
        public static void Add(Component body)
        {
            var creature = body as Creature;
            if ((creature && creature.IsEnvironment) || !(Items.IdOf(body) is string id)) return;
            var ragdoll = body.GetComponent<RagdollBehavior>();
            // What it holds goes with it or is an item of its own. Its loot is switched off until somebody takes it, so that counts too.
            var middle = ragdoll && ragdoll.BonesRoot ? ragdoll.BonesRoot.GetComponentsInChildren<Rigidbody>(true).FirstOrDefault(p => !p.GetComponentInParent<HandItem>(true)) : body.GetComponent<Rigidbody>();
            // Some bodies of the level never move.
            if (!middle || (!creature && middle.isKinematic)) return;
            // By name, because a skeleton that falls apart gets another order.
            var parts = middle.gameObject == body.gameObject ? new[] { middle } : body.GetComponentsInChildren<Rigidbody>(true).Where(p => p.gameObject != body.gameObject && !p.GetComponentInParent<HandItem>(true)).OrderBy(p => p.name, StringComparer.Ordinal).Take(64).ToArray();
            var b = new Body { Id = CreatureSync.Hash(id), Object = body.gameObject, Creature = creature, Middle = middle, Parts = parts, Dead = !creature || creature.IsDead, MovedAt = Time.unscaledTime };
            _all[b.Id] = b;
        }

        private static Pose At(Rigidbody part) => part ? new Pose(part.transform.position, part.transform.rotation) : default;
        private static Pose[] Now(Body b) => b.Parts.Select(At).ToArray();

        private static bool Differs(Body b, Pose[] from, float distance, float angle)
        {
            for (int i = 0; i < b.Parts.Length; i++)
            {
                var p = b.Parts[i];
                if (p && p.gameObject.activeInHierarchy && ((p.transform.position - from[i].position).sqrMagnitude > distance * distance || Quaternion.Angle(p.transform.rotation, from[i].rotation) > angle)) return true;
            }
            return false;
        }

        // ---------------------------------------------------------------- telling

        public override void LateUpdate()
        {
            if (!CoopMod.InWorld || !MainChar.Instance) return;
            foreach (var b in _all.Values) if (b.From != null || b.FromAll != null) Follow(b);
            if (!CoopMod.OnBeat(4)) return;
            float now = Time.unscaledTime;
            foreach (var b in _all.Values)
            {
                if (!b.Here) continue;
                if (!b.Dead) { b.Dead = b.Creature && b.Creature.IsDead; continue; }
                if (b.Falling) { b.MovedAt = now; continue; }
                if (b.From != null || b.FromAll != null) continue;
                if (b.Mover != Session.LocalId && !IsMine(b, now))
                {
                    if (!Session.IsGuest || b.Rest == null) continue;
                    if (Differs(b, b.Rest, Exact, 2f)) LieDown(b);
                    else Fix(b, true);
                    continue;
                }
                if (b.Fixed) { Fix(b, false); continue; }

                // Legs may twitch for long. That is still enough.
                if (b.Last == null || Differs(b, b.Last, 0.02f, 8f)) { b.Last = Now(b); b.Still = 0; } else b.Still++;
                if (b.Known != null && (b.Middle.transform.position - b.Known.Value.position).sqrMagnitude > Step * Step) TellPlace(b);
                else if ((b.Still >= 3 || now > b.MovedAt + 4f) && (b.Rest == null || Differs(b, b.Rest, 0.05f, 25f) || (now > b.ToldAt + 5f && Differs(b, b.Rest, Exact, 2f))))
                {
                    TellRest(b, Session.All);
                    Fix(b, true);
                    Fix(b, false);
                }
            }
        }

        private static float Distance(Body b, Vector3 to) => (b.Middle.transform.position - to).magnitude;
        private static bool Near(Body b) => Distance(b, MainChar.Instance.transform.position) < Reach;

        /// <summary>Is it up to this game to tell about the body, while nobody else moves it?</summary>
        private static bool IsMine(Body b, float now)
        {
            if (b.Mover != Session.All && Session.Player(b.Mover) != null) return false;
            if (b.Rest != null) return Session.IsHost || Near(b);
            // A fresh one: whoever is next to it.
            byte next = Session.HostId;
            float nearest = Watch;
            foreach (var a in Avatars.All) if (a.Root && Distance(b, a.Position) < nearest) { nearest = Distance(b, a.Position); next = a.Id; }
            if (Distance(b, MainChar.Instance.transform.position) < nearest) next = Session.LocalId;
            return next == Session.LocalId || (Session.IsHost && now > b.MovedAt + 6f);
        }

        private static void TellPlace(Body b)
        {
            b.Known = At(b.Middle);
            b.Rest = null;
            b.Mover = Session.LocalId;
            b.MovedAt = Time.unscaledTime;
            var w = Session.Begin(Msg.BodyMoved);
            w.UInt(b.Id);
            w.Place(b.Known.Value.position);
            w.Rotation(b.Known.Value.rotation);
            Session.Send(w);
        }

        /// <summary>The middle to the millimetre, and the other parts from there.</summary>
        private static void TellRest(Body b, byte to)
        {
            b.Rest = Now(b);
            b.Known = At(b.Middle);
            b.ToldAt = Time.unscaledTime;
            b.Mover = Session.All;
            ulong which = 0;
            for (int i = 0; i < b.Parts.Length; i++) if (b.Parts[i] && b.Parts[i].gameObject.activeInHierarchy) which |= 1ul << i;
            var w = Session.Begin(Msg.BodyRests);
            w.UInt(b.Id);
            w.Vec3(b.Known.Value.position);
            w.VarUInt((uint)which);
            w.VarUInt((uint)(which >> 32));
            for (int i = 0; i < b.Parts.Length; i++)
            {
                if ((which & 1ul << i) == 0) continue;
                var off = (b.Rest[i].position - b.Known.Value.position) * 1000f;
                for (int n = 0; n < 3; n++) w.Short((short)Mathf.Clamp(Mathf.RoundToInt(off[n]), -32768, 32767));
                w.Rotation(b.Rest[i].rotation);
            }
            Session.Send(w, to);
        }

        public override void PlayerGotWorld(PlayerInfo player)
        {
            // The game saves where a creature died, not how its body lies or where it was pushed to.
            foreach (var b in _all.Values)
            {
                if (!b.Dead || !b.Here || b.Falling) continue;
                var (rest, known, mover, told) = (b.Rest, b.Known, b.Mover, b.ToldAt);
                TellRest(b, player.Id);
                // The others were not told.
                (b.Rest, b.Known, b.Mover, b.ToldAt) = (rest, known, mover, told);
            }
        }

        // ---------------------------------------------------------------- following

        /// <summary>Two push the same body: the one with the lower number leads.</summary>
        private static bool Ignores(Body b, byte from) => b.Mover == Session.LocalId && Session.LocalId < from;

        private static void OnMoved(byte from, NetReader r)
        {
            if (!_all.TryGetValue(r.UInt(), out var b) || !b.Here || Ignores(b, from)) return;
            b.Known = new Pose(r.Place(), r.Rotation());
            b.Rest = b.FromAll = null;
            b.Mover = from;
            Fix(b, false);
            b.From = At(b.Middle);
            b.HeardAt = Time.unscaledTime;
        }

        private static void OnRests(byte from, NetReader r)
        {
            if (!_all.TryGetValue(r.UInt(), out var b) || !b.Object || Ignores(b, from)) return;
            // Both told at once. Everybody has to end with the same.
            if (Session.LocalId < from && Time.unscaledTime < b.ToldAt + 0.5f && b.Rest != null) { TellRest(b, Session.All); return; }
            var middle = r.Vec3();
            ulong which = r.VarUInt() | (ulong)r.VarUInt() << 32;
            var rest = Now(b);
            for (int i = 0; i < 64; i++)
            {
                if ((which & 1ul << i) == 0) continue;
                var at = new Pose(middle + new Vector3(r.Short(), r.Short(), r.Short()) / 1000f, r.Rotation());
                if (i < rest.Length) rest[i] = at;
            }
            b.Rest = rest;
            b.Known = new Pose(middle, rest[Array.IndexOf(b.Parts, b.Middle)].rotation);
            b.Mover = Session.All;
            LieDown(b);
        }

        /// <summary>From here on it glides to how it lies for everybody.</summary>
        private static void LieDown(Body b)
        {
            b.From = null;
            b.FromAll = Now(b);
            b.HeardAt = Time.unscaledTime;
            // The more there is to move, the longer it takes, so that it settles and does not jump.
            b.Time = Glide;
            for (int i = 0; i < b.Parts.Length; i++)
                if (b.Parts[i]) b.Time = Mathf.Max(b.Time, Mathf.Min(1.2f, Glide + (b.FromAll[i].position - b.Rest[i].position).magnitude * 1.5f + Quaternion.Angle(b.FromAll[i].rotation, b.Rest[i].rotation) / 200f));
        }

        private static void Follow(Body b)
        {
            if (!b.Here) return;
            float now = Time.unscaledTime;
            // It still dies here; it takes its place afterwards.
            if (!b.Dead || b.Falling) { b.HeardAt = now; if (b.From != null) b.From = At(b.Middle); else LieDown(b); return; }
            float k = Mathf.Clamp01((now - b.HeardAt) / Glide);
            if (b.FromAll != null)
            {
                k = Mathf.SmoothStep(0f, 1f, (now - b.HeardAt) / b.Time);
                Fix(b, true);
                Put(b, i => new Pose(Vector3.Lerp(b.FromAll[i].position, b.Rest[i].position, k), Quaternion.Slerp(b.FromAll[i].rotation, b.Rest[i].rotation, k)));
                if (k < 1f) return;
                b.FromAll = null;
                if (Session.IsHost || Near(b)) Fix(b, false);
                return;
            }
            var gap = b.Known.Value.position - b.Middle.transform.position;
            if (gap.sqrMagnitude > 2f)
            {
                // Too far to be dragged there.
                var all = Now(b);
                Put(b, i => new Pose(all[i].position + gap, all[i].rotation));
                b.From = b.Known;
            }
            b.Middle.isKinematic = true;
            b.Middle.MovePosition(Vector3.Lerp(b.From.Value.position, b.Known.Value.position, k));
            b.Middle.MoveRotation(Quaternion.Slerp(b.From.Value.rotation, b.Known.Value.rotation, k));
            // Whoever moved it is gone, or it is still on its way.
            if (now < b.HeardAt + Hold) return;
            b.Middle.isKinematic = false;
            b.From = null;
            b.Mover = Session.All;
        }

        private static void Put(Body b, Func<int, Pose> place)
        {
            // Those that carry others come first.
            foreach (int i in Enumerable.Range(0, b.Parts.Length).Where(i => b.Parts[i]).OrderBy(i => Depth(b.Parts[i].transform)))
            {
                var at = place(i);
                b.Parts[i].transform.SetPositionAndRotation(at.position, at.rotation);
            }
        }

        private static int Depth(Transform t) { int depth = 0; while (t = t.parent) depth++; return depth; }

        /// <summary>A fixed body cannot be moved by anything. One that is let go lies still until something touches it.</summary>
        private static void Fix(Body b, bool on)
        {
            if (b.Fixed == on) return;
            b.Fixed = on;
            if (on)
            {
                // The middle is held while somebody moves the body.
                b.Loose = b.Parts.Select(p => p && (!p.isKinematic || p == b.Middle)).ToArray();
                foreach (var p in b.Parts) if (p) p.isKinematic = true;
                return;
            }
            for (int i = 0; i < b.Parts.Length; i++) if (b.Parts[i] && b.Loose[i]) { b.Parts[i].isKinematic = false; b.Parts[i].velocity = b.Parts[i].angularVelocity = Vector3.zero; }
            // Only now, because a part that is let go wakes those it hangs on.
            for (int i = 0; i < b.Parts.Length; i++) if (b.Parts[i] && b.Loose[i]) b.Parts[i].Sleep();
        }
    }
}
