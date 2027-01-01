using UnityEngine;

namespace SparkCoop.Sync
{
    /// <summary>Position and direction of something another player's game moves, shown a moment late and smooth in between.</summary>
    internal sealed class MotionBuffer
    {
        private struct Sample { public float Time; public Vector3 Pos; public float Yaw; }

        private const int Capacity = 24;
        private const float Teleport = 3f;

        private readonly Sample[] _ring = new Sample[Capacity];
        private int _head, _count;
        private float _interval = 0.08f, _jitter = 0.01f;

        private Sample Newest => _ring[(_head - 1 + Capacity) % Capacity];
        public Vector3 Latest => Newest.Pos;
        public bool Any => _count > 0;

        public void Add(Vector3 pos, float yaw)
        {
            float now = Time.unscaledTime;
            if (_count > 0)
            {
                var last = Newest;
                float dt = now - last.Time;
                if ((pos - last.Pos).sqrMagnitude > Teleport * Teleport) _count = 0;
                else if (dt > 0.3f) Push(new Sample { Time = now - _interval, Pos = last.Pos, Yaw = last.Yaw }); // It stood still until now.
                else if (dt > 0.001f)
                {
                    _jitter = Mathf.Lerp(_jitter, Mathf.Abs(dt - _interval), 0.1f);
                    _interval = Mathf.Lerp(_interval, dt, 0.1f);
                }
            }
            Push(new Sample { Time = now, Pos = pos, Yaw = yaw });
        }

        private void Push(Sample s)
        {
            _ring[_head] = s;
            _head = (_head + 1) % Capacity;
            if (_count < Capacity) _count++;
        }

        public bool Get(out Vector3 pos, out float yaw)
        {
            pos = Vector3.zero;
            yaw = 0f;
            if (_count == 0) return false;
            float t = Time.unscaledTime - Mathf.Clamp(_interval * 1.5f + _jitter * 2f, 0.06f, 0.35f);
            var b = Newest;
            for (int i = 2; i <= _count && t < b.Time; i++)
            {
                var a = _ring[(_head - i + Capacity) % Capacity];
                if (t >= a.Time)
                {
                    float k = Mathf.InverseLerp(a.Time, b.Time, t);
                    pos = Vector3.Lerp(a.Pos, b.Pos, k);
                    yaw = Mathf.LerpAngle(a.Yaw, b.Yaw, k);
                    return true;
                }
                b = a;
            }
            pos = b.Pos;
            yaw = b.Yaw;
            return true;
        }
    }
}
