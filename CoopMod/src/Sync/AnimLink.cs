using System;
using System.Collections.Generic;
using SparkCoop.Net;
using UnityEngine;

namespace SparkCoop.Sync
{
    /// <summary>
    /// Makes one animator follow another with as little talk as possible. Only events are sent: an animation
    /// started, a switch flipped, another weapon stance. Everything in between, like blending from walking to
    /// standing, the other game's animator does by itself, because it is the same animator.
    /// </summary>
    internal sealed class AnimLink
    {
        private const float WeightSpeed = 3f, Damp = 0.1f;

        public readonly Animator Animator;
        /// <summary>Sender: a number to send in place of the animator's own, by name. The animator's follows it gradually, and so will the other one.</summary>
        public readonly Dictionary<string, Func<float>> Aim = new Dictionary<string, Func<float>>();

        private readonly AnimatorControllerParameter[] _switches, _numbers;
        private readonly float[] _goals, _before, _weights, _times, _wrongSince;
        private readonly int[] _states;
        private readonly bool[] _on, _seen;
        private uint _switchBits;
        private float _speed = -1f;
        private bool _any;

        public AnimLink(Animator animator)
        {
            Animator = animator;
            var switches = new List<AnimatorControllerParameter>();
            var numbers = new List<AnimatorControllerParameter>();
            foreach (var p in animator.parameters)
            {
                if (p.type == AnimatorControllerParameterType.Trigger || animator.IsParameterControlledByCurve(p.nameHash)) continue;
                if (p.type == AnimatorControllerParameterType.Bool) { if (switches.Count < 32) switches.Add(p); }
                else numbers.Add(p);
            }
            _switches = switches.ToArray();
            _numbers = numbers.ToArray();
            _goals = new float[_numbers.Length];
            _before = new float[_numbers.Length];
            int layers = animator.layerCount;
            _states = new int[layers];
            _on = new bool[layers];
            _seen = new bool[layers];
            _weights = new float[layers];
            _times = new float[layers];
            _wrongSince = new float[layers];
        }

        private AnimatorStateInfo Now(int layer) => Animator.IsInTransition(layer) ? Animator.GetNextAnimatorStateInfo(layer) : Animator.GetCurrentAnimatorStateInfo(layer);

        // ---------------------------------------------------------------- the one that is followed

        /// <summary>Writes what happened since the last call, or everything. False: nothing did.</summary>
        public bool Collect(NetWriter w, bool all)
        {
            int at = w.Length, flags = 0;
            w.Byte(0);

            uint bits = 0;
            for (int i = 0; i < _switches.Length; i++) if (Animator.GetBool(_switches[i].nameHash)) bits |= 1u << i;
            if (all || bits != _switchBits) { flags |= 1; _switchBits = bits; w.VarUInt(bits); }

            int countAt = w.Length, count = 0;
            for (int i = 0; i < _numbers.Length; i++)
            {
                var p = _numbers[i];
                bool whole = p.type == AnimatorControllerParameterType.Int;
                float v = whole ? Animator.GetInteger(p.nameHash) : Aim.TryGetValue(p.name, out var aim) ? aim() : Animator.GetFloat(p.nameHash);
                float off = Mathf.Abs(v - _goals[i]);
                // A number on its way somewhere is sent in a few steps, and once more when it got there.
                bool send = all || (whole ? off > 0.5f : off > 0.15f || (off > 0.015f && Mathf.Abs(v - _before[i]) < 0.01f));
                _before[i] = v;
                if (!send) continue;
                if (count++ == 0) w.Byte(0);
                _goals[i] = v;
                w.Byte((byte)i);
                w.Short((short)Mathf.Clamp(v * 100f, -32000f, 32000f));
            }
            if (count > 0) { flags |= 2; w.Buffer[countAt] = (byte)count; }

            bool covered = false;
            for (int l = 1; l < _on.Length; l++)
            {
                float weight = Animator.GetLayerWeight(l), change = weight - _weights[l];
                _weights[l] = weight;
                bool on = change > 0.001f || (change > -0.001f && weight >= 0.5f);
                covered |= on;
                Layer(w, l, on, on, all, ref countAt, ref count, ref flags);
            }
            // The ground layer is only looked at while no weapon stance covers it.
            if (_on.Length > 0) Layer(w, 0, true, !covered, all, ref countAt, ref count, ref flags);

            if (all || Mathf.Abs(Animator.speed - _speed) > 0.04f) { flags |= 8; _speed = Animator.speed; w.Byte((byte)Mathf.Clamp(_speed * 50f, 0f, 255f)); }
            w.Buffer[at] = (byte)flags;
            return flags != 0;
        }

        private void Layer(NetWriter w, int l, bool on, bool seen, bool all, ref int countAt, ref int count, ref int flags)
        {
            var s = Now(l);
            float time = s.normalizedTime * s.length;
            bool again = seen && _seen[l] && s.fullPathHash == _states[l] && s.normalizedTime < _times[l] - 0.05f;
            bool state = seen && (all || again || !_seen[l] || s.fullPathHash != _states[l]);
            bool turned = all || on != _on[l];
            _states[l] = s.fullPathHash;
            // Not in seconds: the game changes the speed of a swing on its way.
            _times[l] = s.normalizedTime;
            _seen[l] = seen;
            _on[l] = on;
            if (!state && !turned) return;
            if ((flags & 4) == 0) { flags |= 4; countAt = w.Length; count = 0; w.Byte(0); }
            w.Buffer[countAt] = (byte)++count;
            w.Byte((byte)(l | (again ? 128 : 0) | (state ? 64 : 0) | (on ? 32 : 0)));
            if (!state) return;
            float blend = 0f;
            if (Animator.IsInTransition(l))
            {
                var t = Animator.GetAnimatorTransitionInfo(l);
                blend = t.durationUnit == DurationUnit.Fixed ? t.duration : t.duration * Animator.GetCurrentAnimatorStateInfo(l).length;
            }
            w.Int(s.fullPathHash);
            w.Byte((byte)Mathf.Clamp(time * 50f, 0f, 255f));
            w.Byte((byte)Mathf.Clamp(blend * 100f, 0f, 255f));
        }

        // ---------------------------------------------------------------- the one that follows

        /// <summary>Reads what <see cref="Collect"/> wrote.</summary>
        public void Apply(NetReader r)
        {
            _any = true;
            int flags = r.Byte();
            if ((flags & 1) != 0) { _switchBits = r.VarUInt(); FlipSwitches(); }
            if ((flags & 2) != 0)
                for (int n = r.Byte(); n > 0; n--)
                {
                    int i = r.Byte();
                    float v = r.Short() / 100f;
                    if (i >= _numbers.Length) continue;
                    _goals[i] = v;
                    if (_numbers[i].type == AnimatorControllerParameterType.Int) Animator.SetInteger(_numbers[i].nameHash, Mathf.RoundToInt(v));
                }
            if ((flags & 4) != 0)
                for (int n = r.Byte(); n > 0; n--)
                {
                    int head = r.Byte(), l = head & 31, state = 0;
                    float time = 0f, blend = 0f;
                    if ((head & 64) != 0) { state = r.Int(); time = r.Byte() / 50f; blend = r.Byte() / 100f; }
                    if (l >= _states.Length) continue;
                    _on[l] = (head & 32) != 0;
                    if (state == 0) continue;
                    _states[l] = state;
                    _wrongSince[l] = 0f;
                    var now = Now(l);
                    if (now.fullPathHash != state || ((head & 128) != 0 && now.normalizedTime * now.length > 0.3f)) GoTo(l, time, Mathf.Max(blend, 0.08f));
                }
            if ((flags & 8) != 0) Animator.speed = _speed = r.Byte() / 50f;
        }

        private void FlipSwitches()
        {
            for (int i = 0; i < _switches.Length; i++)
            {
                bool on = (_switchBits & 1u << i) != 0;
                if (Animator.GetBool(_switches[i].nameHash) != on) Animator.SetBool(_switches[i].nameHash, on);
            }
        }

        private void GoTo(int layer, float time, float blend)
        {
            if (Animator.HasState(layer, _states[layer])) Animator.CrossFadeInFixedTime(_states[layer], blend, layer, time);
        }

        /// <summary>Every frame on the following side: blends, and corrects what the game's own scripts changed.</summary>
        public void Keep()
        {
            if (!_any) return;
            FlipSwitches();
            for (int i = 0; i < _numbers.Length; i++)
                if (_numbers[i].type == AnimatorControllerParameterType.Float) Animator.SetFloat(_numbers[i].nameHash, _goals[i], Damp, Time.deltaTime);
            for (int l = 0; l < _states.Length; l++)
            {
                if (l > 0)
                {
                    float weight = Animator.GetLayerWeight(l), goal = _on[l] ? 1f : 0f;
                    if (weight != goal) Animator.SetLayerWeight(l, Mathf.MoveTowards(weight, goal, WeightSpeed * Time.deltaTime));
                }
                if (!_on[l] || _states[l] == 0 || Now(l).fullPathHash == _states[l]) { _wrongSince[l] = 0f; continue; }
                if (_wrongSince[l] == 0f) _wrongSince[l] = Time.time;
                else if (Time.time - _wrongSince[l] > 0.6f) { _wrongSince[l] = 0f; GoTo(l, 0f, 0.15f); }
            }
        }

        /// <summary>An animator that was switched off starts from nothing.</summary>
        public void Restore()
        {
            if (!_any) return;
            FlipSwitches();
            for (int i = 0; i < _numbers.Length; i++)
                if (_numbers[i].type == AnimatorControllerParameterType.Int) Animator.SetInteger(_numbers[i].nameHash, Mathf.RoundToInt(_goals[i])); else Animator.SetFloat(_numbers[i].nameHash, _goals[i]);
            for (int l = 0; l < _states.Length; l++)
            {
                if (l > 0) Animator.SetLayerWeight(l, _on[l] ? 1f : 0f);
                if (_on[l] && _states[l] != 0 && Animator.HasState(l, _states[l])) Animator.Play(_states[l], l);
            }
            if (_speed >= 0f) Animator.speed = _speed;
        }
    }
}
