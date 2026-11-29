using System;
using System.Buffers.Binary;

namespace Robust.Shared.Utility
{
    /// <summary>
    /// Minimal managed BLAKE2b (RFC 7693), digest 32 bytes, empty key.
    /// Used on browser-WASM where libsodium is unavailable (the string-package integrity hash);
    /// desktop/server keep the native libsodium path. Verified against hashlib.blake2b.
    /// </summary>
    internal sealed class ManagedBlake2B
    {
        private const int BlockBytes = 128;
        private const int DigestBytes = 32;

        private static readonly ulong[] Iv = new ulong[]
        {
            0x6a09e667f3bcc908, 0xbb67ae8584caa73b, 0x3c6ef372fe94f82b, 0xa54ff53a5f1d36f1,
            0x510e527fade682d1, 0x9b05688c2b3e6c1f, 0x1f83d9abfb41bd6b, 0x5be0cd19137e2179,
        };

        private static readonly byte[][] Sigma = {
            new byte[] {0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15},
            new byte[] {14,10,4,8,9,15,13,6,1,12,0,2,11,7,5,3},
            new byte[] {11,8,12,0,5,2,15,13,10,14,3,6,7,1,9,4},
            new byte[] {7,9,3,1,13,12,11,14,2,6,5,10,4,0,15,8},
            new byte[] {9,0,5,7,2,4,10,15,14,1,11,12,6,8,3,13},
            new byte[] {2,12,6,10,0,11,8,3,4,13,7,5,15,14,1,9},
            new byte[] {12,5,1,15,14,13,4,10,0,7,6,3,9,2,8,11},
            new byte[] {13,11,7,14,12,1,3,9,5,0,15,4,8,6,2,10},
            new byte[] {6,15,14,9,11,3,0,8,12,2,13,7,1,4,10,5},
            new byte[] {10,2,8,4,7,6,1,5,15,11,9,14,3,12,13,0},
        };

        private readonly ulong[] _h = new ulong[8];
        private readonly byte[] _buf = new byte[BlockBytes];
        private int _bufLen;
        private ulong _counter; // bytes processed

        public ManagedBlake2B()
        {
            // Params block: digest_length, key_length(0), fanout(1), depth(1)
            _h[0] = 0x01010000 ^ (ulong)DigestBytes; // fanout<<24 | depth<<16 | keylen<<8 | digest
            for (var i = 1; i < 8; i++)
                _h[i] = 0;
        }

        public void Update(ReadOnlySpan<byte> data)
        {
            if (_bufLen > 0)
            {
                var take = Math.Min(BlockBytes - _bufLen, data.Length);
                data[..take].CopyTo(_buf.AsSpan(_bufLen));
                _bufLen += take;
                data = data[take..];
                if (_bufLen == BlockBytes)
                {
                    Compress(_buf, 0, final: false);
                    _counter += BlockBytes;
                    _bufLen = 0;
                }
            }

            while (data.Length >= BlockBytes)
            {
                Compress(data, 0, final: false);
                _counter += BlockBytes;
                data = data[BlockBytes..];
            }

            if (data.Length > 0)
            {
                data.CopyTo(_buf.AsSpan(_bufLen));
                _bufLen += data.Length;
            }
        }

        public byte[] Final()
        {
            // final partial block; t = total bytes including the block being hashed
            var total = _counter + (ulong)_bufLen;
            // zero-pad the remainder (buffer already zero-initialized)
            Compress(_buf, 0, final: true, totalBytes: total);
            var output = new byte[DigestBytes];
            for (var i = 0; i < DigestBytes / 8; i++)
                BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(i * 8, 8), _h[i]);
            return output;
        }

        private void Compress(ReadOnlySpan<byte> block, int offset, bool final, ulong totalBytes = 0)
        {
            Span<ulong> m = stackalloc ulong[16];
            for (var i = 0; i < 16; i++)
                m[i] = BinaryPrimitives.ReadUInt64LittleEndian(block.Slice(offset + i * 8, 8));

            Span<ulong> v = stackalloc ulong[16];
            for (var i = 0; i < 8; i++)
            {
                v[i] = _h[i];
                v[i + 8] = Iv[i];
            }

            var t0 = totalBytes;
            var t1 = 0UL;
            v[12] ^= t0;
            v[13] ^= t1;
            if (final)
                v[14] = ~v[14];

            for (var r = 0; r < 12; r++)
            {
                var s = Sigma[r % 10];
                G(v, 0, 4, 8, 12, m[s[0]], m[s[1]]);
                G(v, 1, 5, 9, 13, m[s[2]], m[s[3]]);
                G(v, 2, 6, 10, 14, m[s[4]], m[s[5]]);
                G(v, 3, 7, 11, 15, m[s[6]], m[s[7]]);
                G(v, 0, 5, 10, 15, m[s[8]], m[s[9]]);
                G(v, 1, 6, 11, 12, m[s[10]], m[s[11]]);
                G(v, 2, 7, 8, 13, m[s[12]], m[s[13]]);
                G(v, 3, 4, 9, 14, m[s[14]], m[s[15]]);
            }

            for (var i = 0; i < 8; i++)
                _h[i] ^= v[i] ^ v[i + 8];
        }

        private static void G(Span<ulong> v, int a, int b, int c, int d, ulong x, ulong y)
        {
            v[a] = v[a] + v[b] + x;
            v[d] = Ror(v[d] ^ v[a], 32);
            v[c] = v[c] + v[d];
            v[b] = Ror(v[b] ^ v[c], 24);
            v[a] = v[a] + v[b] + y;
            v[d] = Ror(v[d] ^ v[a], 16);
            v[c] = v[c] + v[d];
            v[b] = Ror(v[b] ^ v[c], 63);
        }

        private static ulong Ror(ulong x, int n) => (x >> n) | (x << (64 - n));
    }
}
