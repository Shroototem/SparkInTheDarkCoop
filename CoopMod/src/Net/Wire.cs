using System;
using System.Text;
using UnityEngine;

namespace SparkCoop.Net
{
    /// <summary>Growable little-endian binary writer. Reused per send to avoid garbage.</summary>
    public sealed class NetWriter
    {
        private byte[] _buf;
        private int _pos;

        public NetWriter(int capacity = 256) { _buf = new byte[capacity]; }

        public int Length => _pos;
        public byte[] Buffer => _buf;

        public void Reset() => _pos = 0;

        private void Ensure(int extra)
        {
            if (_pos + extra <= _buf.Length) return;
            int size = _buf.Length * 2;
            while (size < _pos + extra) size *= 2;
            Array.Resize(ref _buf, size);
        }

        public void Byte(byte v) { Ensure(1); _buf[_pos++] = v; }
        public void Bool(bool v) => Byte(v ? (byte)1 : (byte)0);

        public void UShort(ushort v)
        {
            Ensure(2);
            _buf[_pos++] = (byte)v;
            _buf[_pos++] = (byte)(v >> 8);
        }

        public void Short(short v) => UShort(unchecked((ushort)v));

        public void Int(int v) => UInt(unchecked((uint)v));

        public void UInt(uint v)
        {
            Ensure(4);
            _buf[_pos++] = (byte)v;
            _buf[_pos++] = (byte)(v >> 8);
            _buf[_pos++] = (byte)(v >> 16);
            _buf[_pos++] = (byte)(v >> 24);
        }

        public unsafe void Float(float v) => UInt(*(uint*)&v);

        /// <summary>Variable-length unsigned int (7 bits per byte).</summary>
        public void VarUInt(uint v)
        {
            while (v >= 0x80)
            {
                Byte((byte)(v | 0x80));
                v >>= 7;
            }
            Byte((byte)v);
        }

        public void String(string s)
        {
            if (s == null) { VarUInt(0); return; }
            int n = Encoding.UTF8.GetByteCount(s);
            VarUInt((uint)n + 1);
            Ensure(n);
            Encoding.UTF8.GetBytes(s, 0, s.Length, _buf, _pos);
            _pos += n;
        }

        /// <summary>What another one holds, as if it had been written here.</summary>
        public void Append(NetWriter other) { Ensure(other._pos); System.Buffer.BlockCopy(other._buf, 0, _buf, _pos, other._pos); _pos += other._pos; }

        /// <summary>Data with its length in front.</summary>
        public void Bytes(byte[] data, int count)
        {
            VarUInt((uint)count);
            Ensure(count);
            System.Buffer.BlockCopy(data, 0, _buf, _pos, count);
            _pos += count;
        }

        public byte[] ToArray()
        {
            var data = new byte[_pos];
            System.Buffer.BlockCopy(_buf, 0, data, 0, _pos);
            return data;
        }

        /// <summary>A rotation in 4 bytes: the three smallest parts, 10 bits each, and which one is left out.</summary>
        public void Rotation(Quaternion q)
        {
            int largest = 0;
            for (int i = 1; i < 4; i++) if (Mathf.Abs(q[i]) > Mathf.Abs(q[largest])) largest = i;
            float sign = q[largest] < 0f ? -1f : 1f;
            uint packed = (uint)largest;
            for (int i = 0; i < 4; i++)
                if (i != largest) packed = (packed << 10) | (uint)Mathf.RoundToInt(Mathf.Clamp01(q[i] * sign * 0.70710678f + 0.5f) * 1023f);
            UInt(packed);
        }

        /// <summary>Long text or data, compressed.</summary>
        public void Packed(byte[] data, int count)
        {
            using (var memory = new System.IO.MemoryStream())
            {
                using (var zip = new System.IO.Compression.GZipStream(memory, System.IO.Compression.CompressionMode.Compress, true)) zip.Write(data, 0, count);
                Int(count);
                Bytes(memory.GetBuffer(), (int)memory.Length);
            }
        }

        public void PackedText(string text) { var data = Encoding.UTF8.GetBytes(text); Packed(data, data.Length); }

        public void Vec3(Vector3 v) { Float(v.x); Float(v.y); Float(v.z); }
        /// <summary>A place in a level in 6 bytes, to 2 cm.</summary>
        public void Place(Vector3 v) { for (int i = 0; i < 3; i++) Short((short)Mathf.Clamp(Mathf.RoundToInt(v[i] * 50f), -32768, 32767)); }
        /// <summary>A direction in one byte.</summary>
        public void Yaw(float degrees) => Byte((byte)(Mathf.RoundToInt(degrees * (256f / 360f)) & 255));
    }

    /// <summary>Bounds-checked reader. Throws <see cref="NetReadException"/> on truncated input.</summary>
    public sealed class NetReader
    {
        private readonly byte[] _buf;
        private readonly int _end;
        private int _pos;

        public NetReader(byte[] buf, int offset, int count)
        {
            _buf = buf;
            _pos = offset;
            _end = offset + count;
        }

        public int Remaining => _end - _pos;
        public Vector3 Place() => new Vector3(Short() / 50f, Short() / 50f, Short() / 50f);
        public float Yaw() => Byte() * (360f / 256f);

        /// <summary>The next bytes as a reader of their own.</summary>
        public NetReader Part(int count) { Need(count); var part = new NetReader(_buf, _pos, count); _pos += count; return part; }

        private void Need(int n)
        {
            if (n < 0 || n > _end - _pos) throw new NetReadException($"needed {n} bytes, {Remaining} left");
        }

        public byte Byte() { Need(1); return _buf[_pos++]; }
        public bool Bool() => Byte() != 0;

        public ushort UShort()
        {
            Need(2);
            ushort v = (ushort)(_buf[_pos] | (_buf[_pos + 1] << 8));
            _pos += 2;
            return v;
        }

        public short Short() => unchecked((short)UShort());

        public uint UInt()
        {
            Need(4);
            uint v = (uint)(_buf[_pos] | (_buf[_pos + 1] << 8) | (_buf[_pos + 2] << 16) | (_buf[_pos + 3] << 24));
            _pos += 4;
            return v;
        }

        public int Int() => unchecked((int)UInt());

        public unsafe float Float()
        {
            uint v = UInt();
            return *(float*)&v;
        }

        public uint VarUInt()
        {
            uint result = 0;
            int shift = 0;
            while (true)
            {
                byte b = Byte();
                result |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return result;
                shift += 7;
                if (shift > 28) throw new NetReadException("varint too long");
            }
        }

        public string String()
        {
            uint n = VarUInt();
            if (n == 0) return null;
            int len = (int)n - 1;
            Need(len);
            string s = Encoding.UTF8.GetString(_buf, _pos, len);
            _pos += len;
            return s;
        }

        public Quaternion Rotation()
        {
            uint packed = UInt();
            int largest = (int)(packed >> 30);
            float sum = 0f;
            var q = new Quaternion();
            for (int i = 3; i >= 0; i--)
            {
                if (i == largest) continue;
                float v = ((packed & 1023) / 1023f - 0.5f) * 1.41421356f;
                packed >>= 10;
                q[i] = v;
                sum += v * v;
            }
            q[largest] = Mathf.Sqrt(Mathf.Max(0f, 1f - sum));
            return q;
        }

        /// <summary>See <see cref="NetWriter.Packed"/>.</summary>
        public byte[] Packed()
        {
            int size = Int();
            if (size < 0 || size > 64 * 1024 * 1024) throw new NetReadException("packed size " + size);
            var zipped = Bytes();
            var data = new byte[size];
            using (var zip = new System.IO.Compression.GZipStream(new System.IO.MemoryStream(zipped), System.IO.Compression.CompressionMode.Decompress))
            {
                int at = 0;
                while (at < size)
                {
                    int n = zip.Read(data, at, size - at);
                    if (n <= 0) throw new NetReadException("packed data ends early");
                    at += n;
                }
            }
            return data;
        }

        public string PackedText() => Encoding.UTF8.GetString(Packed());

        public byte[] Bytes()
        {
            uint n = VarUInt();
            if (n > int.MaxValue) throw new NetReadException("length");
            Need((int)n);
            var data = new byte[n];
            System.Buffer.BlockCopy(_buf, _pos, data, 0, (int)n);
            _pos += (int)n;
            return data;
        }

        public Vector3 Vec3() => new Vector3(Float(), Float(), Float());
    }

    public sealed class NetReadException : Exception
    {
        public NetReadException(string message) : base(message) { }
    }
}
