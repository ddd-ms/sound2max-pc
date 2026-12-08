using System;
using System.Collections.Generic;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace Sound2Max
{
    internal static class ByteUtil
    {
        public static uint ReadLE32(byte[] buf, int off)
        {
            return (uint)(buf[off] | (buf[off + 1] << 8) | (buf[off + 2] << 16) | (buf[off + 3] << 24));
        }

        public static void WriteLE32(byte[] buf, int off, uint v)
        {
            buf[off] = (byte)(v & 0xFF);
            buf[off + 1] = (byte)((v >> 8) & 0xFF);
            buf[off + 2] = (byte)((v >> 16) & 0xFF);
            buf[off + 3] = (byte)((v >> 24) & 0xFF);
        }

        public static void WriteLE64(byte[] buf, int off, ulong v)
        {
            WriteLE32(buf, off, (uint)(v & 0xFFFFFFFFUL));
            WriteLE32(buf, off + 4, (uint)(v >> 32));
        }

        public static ushort ReadBE16(byte[] buf, int off)
        {
            return (ushort)((buf[off] << 8) | buf[off + 1]);
        }

        public static uint ReadBE32(byte[] buf, int off)
        {
            return ((uint)buf[off] << 24) | ((uint)buf[off + 1] << 16) | ((uint)buf[off + 2] << 8) | buf[off + 3];
        }

        public static ulong ReadBE64(byte[] buf, int off)
        {
            return ((ulong)ReadBE32(buf, off) << 32) | ReadBE32(buf, off + 4);
        }

        public static void WriteBE16(byte[] buf, int off, ushort v)
        {
            buf[off] = (byte)(v >> 8);
            buf[off + 1] = (byte)(v & 0xFF);
        }

        public static void WriteBE32(byte[] buf, int off, uint v)
        {
            buf[off] = (byte)(v >> 24);
            buf[off + 1] = (byte)((v >> 16) & 0xFF);
            buf[off + 2] = (byte)((v >> 8) & 0xFF);
            buf[off + 3] = (byte)(v & 0xFF);
        }

        public static void WriteBE64(byte[] buf, int off, ulong v)
        {
            WriteBE32(buf, off, (uint)(v >> 32));
            WriteBE32(buf, off + 4, (uint)(v & 0xFFFFFFFFUL));
        }

        public static byte[] Concat(params byte[][] parts)
        {
            int total = 0;
            for (int i = 0; i < parts.Length; i++) total += parts[i].Length;
            byte[] res = new byte[total];
            int pos = 0;
            for (int i = 0; i < parts.Length; i++)
            {
                Buffer.BlockCopy(parts[i], 0, res, pos, parts[i].Length);
                pos += parts[i].Length;
            }
            return res;
        }

        public static byte[] HexToBytes(string hex)
        {
            int len = hex.Length / 2;
            byte[] res = new byte[len];
            for (int i = 0; i < len; i++)
            {
                res[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            }
            return res;
        }

        public static byte[] RandomBytes(int count)
        {
            byte[] b = new byte[count];
            using (var rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(b);
            }
            return b;
        }
    }

    internal sealed class ChaCha20Poly1305Cipher
    {
        private readonly uint[] _key = new uint[8];

        public ChaCha20Poly1305Cipher(byte[] key)
        {
            if (key == null || key.Length != 32)
                throw new ArgumentException("ChaCha20-Poly1305 requires a 32-byte key");
            for (int i = 0; i < 8; i++)
                _key[i] = ByteUtil.ReadLE32(key, i * 4);
        }

        private static uint Rotl32(uint v, int c)
        {
            return (v << c) | (v >> (32 - c));
        }

        private static void QuarterRound(uint[] x, int a, int b, int c, int d)
        {
            x[a] += x[b]; x[d] = Rotl32(x[d] ^ x[a], 16);
            x[c] += x[d]; x[b] = Rotl32(x[b] ^ x[c], 12);
            x[a] += x[b]; x[d] = Rotl32(x[d] ^ x[a], 8);
            x[c] += x[d]; x[b] = Rotl32(x[b] ^ x[c], 7);
        }

        private void ChaChaBlock(uint counter, uint n0, uint n1, uint n2, byte[] outBlock)
        {
            uint[] state = new uint[16];
            state[0] = 0x61707865U;
            state[1] = 0x3320646eU;
            state[2] = 0x79622d32U;
            state[3] = 0x6b206574U;
            for (int i = 0; i < 8; i++) state[4 + i] = _key[i];
            state[12] = counter;
            state[13] = n0;
            state[14] = n1;
            state[15] = n2;

            uint[] x = new uint[16];
            Array.Copy(state, x, 16);

            for (int i = 0; i < 10; i++)
            {
                QuarterRound(x, 0, 4, 8, 12);
                QuarterRound(x, 1, 5, 9, 13);
                QuarterRound(x, 2, 6, 10, 14);
                QuarterRound(x, 3, 7, 11, 15);
                QuarterRound(x, 0, 5, 10, 15);
                QuarterRound(x, 1, 6, 11, 12);
                QuarterRound(x, 2, 7, 8, 13);
                QuarterRound(x, 3, 4, 9, 14);
            }

            for (int i = 0; i < 16; i++)
                ByteUtil.WriteLE32(outBlock, i * 4, x[i] + state[i]);
        }

        private byte[] ChaChaXor(byte[] nonce, uint initialCounter, byte[] input, int offset, int length)
        {
            uint n0 = ByteUtil.ReadLE32(nonce, 0);
            uint n1 = ByteUtil.ReadLE32(nonce, 4);
            uint n2 = ByteUtil.ReadLE32(nonce, 8);
            byte[] output = new byte[length];
            byte[] block = new byte[64];
            uint counter = initialCounter;
            int pos = 0;
            while (pos < length)
            {
                ChaChaBlock(counter++, n0, n1, n2, block);
                int take = Math.Min(64, length - pos);
                for (int i = 0; i < take; i++)
                    output[pos + i] = (byte)(input[offset + pos + i] ^ block[i]);
                pos += take;
            }
            return output;
        }

        private static byte[] Poly1305Tag(byte[] otk32, byte[] aad, byte[] ct)
        {
            // Poly1305-donna 26-bit limb arithmetic (RFC 8439)
            ulong r0 = (ByteUtil.ReadLE32(otk32, 0)) & 0x3ffffffUL;
            ulong r1 = (ByteUtil.ReadLE32(otk32, 3) >> 2) & 0x3ffff03UL;
            ulong r2 = (ByteUtil.ReadLE32(otk32, 6) >> 4) & 0x3ffc0ffUL;
            ulong r3 = (ByteUtil.ReadLE32(otk32, 9) >> 6) & 0x3f03fffUL;
            ulong r4 = (ByteUtil.ReadLE32(otk32, 12) >> 8) & 0x00fffffUL;

            ulong s1 = r1 * 5UL;
            ulong s2 = r2 * 5UL;
            ulong s3 = r3 * 5UL;
            ulong s4 = r4 * 5UL;

            ulong h0 = 0, h1 = 0, h2 = 0, h3 = 0, h4 = 0;

            int aadLen = aad != null ? aad.Length : 0;
            int ctLen = ct != null ? ct.Length : 0;
            int aadPad = (16 - (aadLen & 15)) & 15;
            int ctPad = (16 - (ctLen & 15)) & 15;
            int macLen = aadLen + aadPad + ctLen + ctPad + 16;
            byte[] macData = new byte[macLen];
            if (aadLen > 0) Buffer.BlockCopy(aad, 0, macData, 0, aadLen);
            if (ctLen > 0) Buffer.BlockCopy(ct, 0, macData, aadLen + aadPad, ctLen);
            ByteUtil.WriteLE64(macData, macLen - 16, (ulong)aadLen);
            ByteUtil.WriteLE64(macData, macLen - 8, (ulong)ctLen);

            for (int off = 0; off < macLen; off += 16)
            {
                h0 += (ByteUtil.ReadLE32(macData, off)) & 0x3ffffffUL;
                h1 += (ByteUtil.ReadLE32(macData, off + 3) >> 2) & 0x3ffffffUL;
                h2 += (ByteUtil.ReadLE32(macData, off + 6) >> 4) & 0x3ffffffUL;
                h3 += (ByteUtil.ReadLE32(macData, off + 9) >> 6) & 0x3ffffffUL;
                h4 += (ByteUtil.ReadLE32(macData, off + 12) >> 8) | (1UL << 24);

                ulong d0 = (h0 * r0) + (h1 * s4) + (h2 * s3) + (h3 * s2) + (h4 * s1);
                ulong d1 = (h0 * r1) + (h1 * r0) + (h2 * s4) + (h3 * s3) + (h4 * s2);
                ulong d2 = (h0 * r2) + (h1 * r1) + (h2 * r0) + (h3 * s4) + (h4 * s3);
                ulong d3 = (h0 * r3) + (h1 * r2) + (h2 * r1) + (h3 * r0) + (h4 * s4);
                ulong d4 = (h0 * r4) + (h1 * r3) + (h2 * r2) + (h3 * r1) + (h4 * r0);

                ulong c = d0 >> 26; h0 = d0 & 0x3ffffffUL;
                d1 += c; c = d1 >> 26; h1 = d1 & 0x3ffffffUL;
                d2 += c; c = d2 >> 26; h2 = d2 & 0x3ffffffUL;
                d3 += c; c = d3 >> 26; h3 = d3 & 0x3ffffffUL;
                d4 += c; c = d4 >> 26; h4 = d4 & 0x3ffffffUL;
                h0 += c * 5UL; c = h0 >> 26; h0 &= 0x3ffffffUL;
                h1 += c;
            }

            // Final carry + conditional subtract p = 2^130 - 5
            ulong fc = h1 >> 26; h1 &= 0x3ffffffUL;
            h2 += fc; fc = h2 >> 26; h2 &= 0x3ffffffUL;
            h3 += fc; fc = h3 >> 26; h3 &= 0x3ffffffUL;
            h4 += fc; fc = h4 >> 26; h4 &= 0x3ffffffUL;
            h0 += fc * 5UL; fc = h0 >> 26; h0 &= 0x3ffffffUL;
            h1 += fc;

            ulong g0 = h0 + 5UL; fc = g0 >> 26; g0 &= 0x3ffffffUL;
            ulong g1 = h1 + fc; fc = g1 >> 26; g1 &= 0x3ffffffUL;
            ulong g2 = h2 + fc; fc = g2 >> 26; g2 &= 0x3ffffffUL;
            ulong g3 = h3 + fc; fc = g3 >> 26; g3 &= 0x3ffffffUL;
            ulong g4 = unchecked(h4 + fc - (1UL << 26));

            ulong mask = (g4 >> 63) - 1UL;
            g0 &= mask; g1 &= mask; g2 &= mask; g3 &= mask; g4 &= mask;
            mask = ~mask;
            h0 = (h0 & mask) | g0;
            h1 = (h1 & mask) | g1;
            h2 = (h2 & mask) | g2;
            h3 = (h3 & mask) | g3;
            h4 = (h4 & mask) | g4;

            ulong f0 = (h0 | (h1 << 26)) & 0xffffffffUL;
            ulong f1 = ((h1 >> 6) | (h2 << 20)) & 0xffffffffUL;
            ulong f2 = ((h2 >> 12) | (h3 << 14)) & 0xffffffffUL;
            ulong f3 = ((h3 >> 18) | (h4 << 8)) & 0xffffffffUL;

            f0 += ByteUtil.ReadLE32(otk32, 16);
            f1 += (f0 >> 32) + ByteUtil.ReadLE32(otk32, 20);
            f2 += (f1 >> 32) + ByteUtil.ReadLE32(otk32, 24);
            f3 += (f2 >> 32) + ByteUtil.ReadLE32(otk32, 28);

            byte[] tag = new byte[16];
            ByteUtil.WriteLE32(tag, 0, (uint)f0);
            ByteUtil.WriteLE32(tag, 4, (uint)f1);
            ByteUtil.WriteLE32(tag, 8, (uint)f2);
            ByteUtil.WriteLE32(tag, 12, (uint)f3);
            return tag;
        }

        public byte[] Encrypt(byte[] nonce12, byte[] plaintext, byte[] aad)
        {
            byte[] block0 = new byte[64];
            ChaChaBlock(0, ByteUtil.ReadLE32(nonce12, 0), ByteUtil.ReadLE32(nonce12, 4), ByteUtil.ReadLE32(nonce12, 8), block0);
            byte[] ct = ChaChaXor(nonce12, 1, plaintext, 0, plaintext.Length);
            byte[] tag = Poly1305Tag(block0, aad, ct);
            byte[] res = new byte[ct.Length + 16];
            Buffer.BlockCopy(ct, 0, res, 0, ct.Length);
            Buffer.BlockCopy(tag, 0, res, ct.Length, 16);
            return res;
        }

        public byte[] Decrypt(byte[] nonce12, byte[] ciphertextWithTag, byte[] aad)
        {
            if (ciphertextWithTag.Length < 16)
                throw new CryptographicException("Ciphertext too short");
            int ctLen = ciphertextWithTag.Length - 16;
            byte[] ct = new byte[ctLen];
            Buffer.BlockCopy(ciphertextWithTag, 0, ct, 0, ctLen);

            byte[] block0 = new byte[64];
            ChaChaBlock(0, ByteUtil.ReadLE32(nonce12, 0), ByteUtil.ReadLE32(nonce12, 4), ByteUtil.ReadLE32(nonce12, 8), block0);
            byte[] expected = Poly1305Tag(block0, aad, ct);

            int diff = 0;
            for (int i = 0; i < 16; i++)
                diff |= expected[i] ^ ciphertextWithTag[ctLen + i];
            if (diff != 0)
                throw new CryptographicException("ChaCha20-Poly1305 authentication tag mismatch");

            return ChaChaXor(nonce12, 1, ct, 0, ctLen);
        }
    }

    internal static class HkdfSha512
    {
        public static byte[] DeriveKey(byte[] ikm, byte[] salt, byte[] info, int length)
        {
            byte[] prk;
            using (var hmac = new HMACSHA512(salt))
            {
                prk = hmac.ComputeHash(ikm);
            }
            byte[] okm = new byte[length];
            byte[] t = new byte[0];
            int pos = 0;
            byte counter = 1;
            using (var hmac = new HMACSHA512(prk))
            {
                while (pos < length)
                {
                    byte[] input = ByteUtil.Concat(t, info, new byte[] { counter++ });
                    t = hmac.ComputeHash(input);
                    int take = Math.Min(t.Length, length - pos);
                    Buffer.BlockCopy(t, 0, okm, pos, take);
                    pos += take;
                }
            }
            return okm;
        }
    }

    internal static class Srp6a
    {
        private static readonly byte[] PrimeBytes = ByteUtil.HexToBytes(
            "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E08" +
            "8A67CC74020BBEA63B139B22514A08798E3404DDEF9519B3CD3A431B" +
            "302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9" +
            "A637ED6B0BFF5CB6F406B7EDEE386BFB5A899FA5AE9F24117C4B1FE6" +
            "49286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8" +
            "FD24CF5F83655D23DCA3AD961C62F356208552BB9ED529077096966D" +
            "670C354E4ABC9804F1746C08CA18217C32905E462E36CE3BE39E772C" +
            "180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF695581718" +
            "3995497CEA956AE515D2261898FA051015728E5A8AAAC42DAD33170D" +
            "04507A33A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7D" +
            "B3970F85A6E1E4C7ABF5AE8CDB0933D71E8C94E04A25619DCEE3D226" +
            "1AD2EE6BF12FFA06D98A0864D87602733EC86A64521F2B18177B200C" +
            "BBE117577A615D6C770988C0BAD946E208E24FA074E5AB3143DB5BFC" +
            "E0FD108E4B82D120A93AD2CAFFFFFFFFFFFFFFFF"
        );

        public static readonly BigInteger N = FromBigEndianUnsigned(PrimeBytes);
        public static readonly BigInteger G = new BigInteger(5);

        private static readonly BigInteger KVal = FromBigEndianUnsigned(Sha512(PrimeBytes, ToBigEndianUnsigned(G, 384)));
        private static readonly byte[] XorNg = ComputeXorNg();
        private static readonly byte[] HashPairSetup = Sha512(Encoding.ASCII.GetBytes("Pair-Setup"));

        private static readonly object KeyPoolLock = new object();
        private static BigInteger _cachedPrivA;
        private static BigInteger _cachedPubA;
        private static bool _hasCachedPair;

        private static byte[] ComputeXorNg()
        {
            byte[] hN = Sha512(PrimeBytes);
            byte[] hG = Sha512(new byte[] { 5 });
            byte[] x = new byte[hN.Length];
            for (int i = 0; i < hN.Length; i++) x[i] = (byte)(hN[i] ^ hG[i]);
            return x;
        }

        public static void PrecomputeEphemeralAsync()
        {
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (KeyPoolLock)
                {
                    if (_hasCachedPair) return;
                }
                BigInteger a = FromBigEndianUnsigned(ByteUtil.RandomBytes(32));
                BigInteger A = BigInteger.ModPow(G, a, N);
                lock (KeyPoolLock)
                {
                    _cachedPrivA = a;
                    _cachedPubA = A;
                    _hasCachedPair = true;
                }
            });
        }

        private static void TakeEphemeral(out BigInteger a, out BigInteger A)
        {
            lock (KeyPoolLock)
            {
                if (_hasCachedPair)
                {
                    a = _cachedPrivA;
                    A = _cachedPubA;
                    _hasCachedPair = false;
                    PrecomputeEphemeralAsync();
                    return;
                }
            }
            a = FromBigEndianUnsigned(ByteUtil.RandomBytes(32));
            A = BigInteger.ModPow(G, a, N);
            PrecomputeEphemeralAsync();
        }

        public static BigInteger FromBigEndianUnsigned(byte[] be)
        {
            byte[] le = new byte[be.Length + 1];
            for (int i = 0; i < be.Length; i++)
                le[be.Length - 1 - i] = be[i];
            le[be.Length] = 0;
            return new BigInteger(le);
        }

        public static byte[] ToBigEndianUnsigned(BigInteger val, int fixedLen)
        {
            byte[] le = val.ToByteArray();
            int len = le.Length;
            while (len > 1 && le[len - 1] == 0) len--;
            byte[] minBe = new byte[len];
            for (int i = 0; i < len; i++)
                minBe[i] = le[len - 1 - i];
            if (fixedLen <= 0 || minBe.Length >= fixedLen)
                return minBe;
            byte[] padded = new byte[fixedLen];
            Buffer.BlockCopy(minBe, 0, padded, fixedLen - minBe.Length, minBe.Length);
            return padded;
        }

        public static byte[] Sha512(params byte[][] parts)
        {
            using (var sha = SHA512.Create())
            {
                return sha.ComputeHash(ByteUtil.Concat(parts));
            }
        }

        public static void ComputeClientStep(
            byte[] salt,
            byte[] serverPubB,
            out byte[] clientPubA,
            out byte[] clientProofM1,
            out byte[] expectedServerProofM2,
            out byte[] sessionKeyK)
        {
            BigInteger B = FromBigEndianUnsigned(serverPubB);
            BigInteger a, A;
            TakeEphemeral(out a, out A);
            byte[] aPad = ToBigEndianUnsigned(A, 384);
            byte[] bPad = ToBigEndianUnsigned(B, 384);
            BigInteger u = FromBigEndianUnsigned(Sha512(aPad, bPad));

            byte[] userPass = Encoding.ASCII.GetBytes("Pair-Setup:3939");
            BigInteger x = FromBigEndianUnsigned(Sha512(salt, Sha512(userPass)));

            BigInteger gx = BigInteger.ModPow(G, x, N);
            BigInteger baseVal = (B - ((KVal * gx) % N) + N) % N;
            BigInteger S = BigInteger.ModPow(baseVal, a + u * x, N);

            byte[] aMin = ToBigEndianUnsigned(A, 0);
            byte[] bMin = ToBigEndianUnsigned(B, 0);
            sessionKeyK = Sha512(ToBigEndianUnsigned(S, 0));

            clientPubA = aMin;
            clientProofM1 = Sha512(XorNg, HashPairSetup, salt, aMin, bMin, sessionKeyK);
            expectedServerProofM2 = Sha512(aMin, clientProofM1, sessionKeyK);
        }
    }

    internal static class Tlv8
    {
        public static byte[] Encode(params KeyValuePair<byte, byte[]>[] items)
        {
            var buf = new List<byte>();
            for (int idx = 0; idx < items.Length; idx++)
            {
                byte tag = items[idx].Key;
                byte[] val = items[idx].Value;
                if (val == null || val.Length == 0)
                {
                    buf.Add(tag);
                    buf.Add(0);
                }
                else
                {
                    int off = 0;
                    while (off < val.Length)
                    {
                        int chunk = Math.Min(255, val.Length - off);
                        buf.Add(tag);
                        buf.Add((byte)chunk);
                        for (int j = 0; j < chunk; j++) buf.Add(val[off + j]);
                        off += chunk;
                    }
                }
            }
            return buf.ToArray();
        }

        public static Dictionary<byte, byte[]> Decode(byte[] data)
        {
            var map = new Dictionary<byte, List<byte>>();
            int i = 0;
            while (i + 2 <= data.Length)
            {
                byte t = data[i];
                int len = data[i + 1];
                i += 2;
                if (i + len > data.Length) break;
                List<byte> list;
                if (!map.TryGetValue(t, out list))
                {
                    list = new List<byte>();
                    map[t] = list;
                }
                for (int j = 0; j < len; j++) list.Add(data[i + j]);
                i += len;
            }
            var res = new Dictionary<byte, byte[]>();
            foreach (var kv in map) res[kv.Key] = kv.Value.ToArray();
            return res;
        }
    }
}
