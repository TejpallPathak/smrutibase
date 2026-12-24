using System.Buffers.Binary;
using System.Security.Cryptography;

namespace SmrutiBase;

/// <summary>
/// AES-GCM as Go's <c>cipher.NewGCM(aes.NewCipher(key))</c> does it: 16, 24 or 32-byte keys, a 12-byte nonce and a
/// 16-byte tag appended to the ciphertext. Managed and constant-time, so it needs no OpenSSL (.NET's AesGcm loads it
/// on Linux): the block cipher is BearSSL's bitsliced <c>aes_ct64</c> (four blocks at a time, no table lookups) and
/// GHASH its <c>ghash_ctmul64</c> (carry-less multiplication with integer multiplies), both ported from BearSSL
/// (MIT, Copyright (c) 2016 Thomas Pornin). Checked against the NIST vectors and the platform's AES-GCM in tests/crypto.
/// </summary>
internal sealed class ManagedAesGcm
{
    public const int NonceSize = 12, TagSize = 16;

    private readonly int _rounds;
    private readonly ulong[] _skey; // the expanded bitsliced round keys, 8 words per round
    private readonly byte[] _h = new byte[16]; // the GHASH key E(0)

    /// <summary>Go's aes.NewCipher: refuses any key that isn't 16, 24 or 32 bytes ("crypto/aes: invalid key size N").</summary>
    public ManagedAesGcm(ReadOnlySpan<byte> key)
    {
        if (key.Length is not (16 or 24 or 32)) throw new ArgumentException("crypto/aes: invalid key size " + key.Length);
        Span<ulong> comp = stackalloc ulong[30];
        _rounds = KeySchedule(comp, key);
        _skey = new ulong[(_rounds + 1) * 8];
        SkeyExpand(_skey, _rounds, comp);
        comp.Clear();
        Span<byte> zero = stackalloc byte[64];
        zero.Clear();
        EncryptBlocks(zero);
        zero[..16].CopyTo(_h);
        zero.Clear();
    }

    /// <summary>gcm.Seal(nonce, nonce, plaintext, aad) without the nonce: the ciphertext followed by the tag.</summary>
    public byte[] Seal(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> aad)
    {
        if (nonce.Length != NonceSize) throw new ArgumentException("crypto/cipher: incorrect nonce length given to GCM");
        var output = new byte[plaintext.Length + TagSize];
        plaintext.CopyTo(output);
        Ctr(nonce, 2, output.AsSpan(0, plaintext.Length));
        Tag(nonce, aad, output.AsSpan(0, plaintext.Length), output.AsSpan(plaintext.Length));
        return output;
    }

    /// <summary>gcm.Open: the plaintext, or null when the tag doesn't match (Go's "cipher: message authentication failed").</summary>
    public byte[]? Open(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertextAndTag, ReadOnlySpan<byte> aad)
    {
        if (nonce.Length != NonceSize) throw new ArgumentException("crypto/cipher: incorrect nonce length given to GCM");
        if (ciphertextAndTag.Length < TagSize) return null;
        var cipher = ciphertextAndTag[..^TagSize];
        Span<byte> expected = stackalloc byte[TagSize];
        Tag(nonce, aad, cipher, expected);
        if (!CryptographicOperations.FixedTimeEquals(expected, ciphertextAndTag[^TagSize..])) return null;
        var plain = cipher.ToArray();
        Ctr(nonce, 2, plain);
        return plain;
    }

    // The tag: GHASH over the additional data, the ciphertext and their bit lengths, XORed with E(J0) (counter 1).
    private void Tag(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> cipher, Span<byte> tag)
    {
        Span<byte> y = stackalloc byte[16];
        y.Clear();
        Ghash(y, _h, aad);
        Ghash(y, _h, cipher);
        Span<byte> lengths = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(lengths, (ulong)aad.Length << 3);
        BinaryPrimitives.WriteUInt64BigEndian(lengths[8..], (ulong)cipher.Length << 3);
        Ghash(y, _h, lengths);
        Span<byte> mask = stackalloc byte[16];
        mask.Clear();
        Ctr(nonce, 1, mask);
        for (var i = 0; i < 16; i++) tag[i] = (byte)(y[i] ^ mask[i]);
    }

    // br_aes_ct64_ctr_run: XORs data with E(nonce || counter), counter from cc upwards (32 bits, big-endian).
    private void Ctr(ReadOnlySpan<byte> nonce, uint cc, Span<byte> data)
    {
        Span<byte> block = stackalloc byte[64];
        while (data.Length > 0)
        {
            for (var i = 0; i < 4; i++)
            {
                nonce.CopyTo(block[(i * 16)..]);
                BinaryPrimitives.WriteUInt32BigEndian(block[(i * 16 + 12)..], unchecked(cc + (uint)i));
            }
            EncryptBlocks(block);
            var n = Math.Min(64, data.Length);
            for (var i = 0; i < n; i++) data[i] ^= block[i];
            data = data[n..];
            cc = unchecked(cc + 4);
        }
        block.Clear();
    }

    // Encrypts four 16-byte blocks in place.
    private void EncryptBlocks(Span<byte> blocks)
    {
        Span<uint> w = stackalloc uint[16];
        for (var i = 0; i < 16; i++) w[i] = BinaryPrimitives.ReadUInt32LittleEndian(blocks[(i * 4)..]);
        Span<ulong> q = stackalloc ulong[8];
        for (var i = 0; i < 4; i++) InterleaveIn(out q[i], out q[i + 4], w.Slice(i * 4, 4));
        Ortho(q);
        BitsliceEncrypt(_rounds, _skey, q);
        Ortho(q);
        for (var i = 0; i < 4; i++) InterleaveOut(w.Slice(i * 4, 4), q[i], q[i + 4]);
        for (var i = 0; i < 16; i++) BinaryPrimitives.WriteUInt32LittleEndian(blocks[(i * 4)..], w[i]);
        q.Clear();
        w.Clear();
    }

    // ---- BearSSL aes_ct64.c ----------------------------------------------------------------------------------------

    // br_aes_ct64_bitslice_Sbox: Boyar and Peralta's circuit ("A new combinational logic minimization technique with
    // applications to cryptology"); x0 is the high bit.
    private static void BitsliceSbox(Span<ulong> q)
    {
        ulong x0 = q[7], x1 = q[6], x2 = q[5], x3 = q[4], x4 = q[3], x5 = q[2], x6 = q[1], x7 = q[0];

        // Top linear transformation.
        var y14 = x3 ^ x5;
        var y13 = x0 ^ x6;
        var y9 = x0 ^ x3;
        var y8 = x0 ^ x5;
        var t0 = x1 ^ x2;
        var y1 = t0 ^ x7;
        var y4 = y1 ^ x3;
        var y12 = y13 ^ y14;
        var y2 = y1 ^ x0;
        var y5 = y1 ^ x6;
        var y3 = y5 ^ y8;
        var t1 = x4 ^ y12;
        var y15 = t1 ^ x5;
        var y20 = t1 ^ x1;
        var y6 = y15 ^ x7;
        var y10 = y15 ^ t0;
        var y11 = y20 ^ y9;
        var y7 = x7 ^ y11;
        var y17 = y10 ^ y11;
        var y19 = y10 ^ y8;
        var y16 = t0 ^ y11;
        var y21 = y13 ^ y16;
        var y18 = x0 ^ y16;

        // Non-linear section.
        var t2 = y12 & y15;
        var t3 = y3 & y6;
        var t4 = t3 ^ t2;
        var t5 = y4 & x7;
        var t6 = t5 ^ t2;
        var t7 = y13 & y16;
        var t8 = y5 & y1;
        var t9 = t8 ^ t7;
        var t10 = y2 & y7;
        var t11 = t10 ^ t7;
        var t12 = y9 & y11;
        var t13 = y14 & y17;
        var t14 = t13 ^ t12;
        var t15 = y8 & y10;
        var t16 = t15 ^ t12;
        var t17 = t4 ^ t14;
        var t18 = t6 ^ t16;
        var t19 = t9 ^ t14;
        var t20 = t11 ^ t16;
        var t21 = t17 ^ y20;
        var t22 = t18 ^ y19;
        var t23 = t19 ^ y21;
        var t24 = t20 ^ y18;

        var t25 = t21 ^ t22;
        var t26 = t21 & t23;
        var t27 = t24 ^ t26;
        var t28 = t25 & t27;
        var t29 = t28 ^ t22;
        var t30 = t23 ^ t24;
        var t31 = t22 ^ t26;
        var t32 = t31 & t30;
        var t33 = t32 ^ t24;
        var t34 = t23 ^ t33;
        var t35 = t27 ^ t33;
        var t36 = t24 & t35;
        var t37 = t36 ^ t34;
        var t38 = t27 ^ t36;
        var t39 = t29 & t38;
        var t40 = t25 ^ t39;

        var t41 = t40 ^ t37;
        var t42 = t29 ^ t33;
        var t43 = t29 ^ t40;
        var t44 = t33 ^ t37;
        var t45 = t42 ^ t41;
        var z0 = t44 & y15;
        var z1 = t37 & y6;
        var z2 = t33 & x7;
        var z3 = t43 & y16;
        var z4 = t40 & y1;
        var z5 = t29 & y7;
        var z6 = t42 & y11;
        var z7 = t45 & y17;
        var z8 = t41 & y10;
        var z9 = t44 & y12;
        var z10 = t37 & y3;
        var z11 = t33 & y4;
        var z12 = t43 & y13;
        var z13 = t40 & y5;
        var z14 = t29 & y2;
        var z15 = t42 & y9;
        var z16 = t45 & y14;
        var z17 = t41 & y8;

        // Bottom linear transformation.
        var t46 = z15 ^ z16;
        var t47 = z10 ^ z11;
        var t48 = z5 ^ z13;
        var t49 = z9 ^ z10;
        var t50 = z2 ^ z12;
        var t51 = z2 ^ z5;
        var t52 = z7 ^ z8;
        var t53 = z0 ^ z3;
        var t54 = z6 ^ z7;
        var t55 = z16 ^ z17;
        var t56 = z12 ^ t48;
        var t57 = t50 ^ t53;
        var t58 = z4 ^ t46;
        var t59 = z3 ^ t54;
        var t60 = t46 ^ t57;
        var t61 = z14 ^ t57;
        var t62 = t52 ^ t58;
        var t63 = t49 ^ t58;
        var t64 = z4 ^ t59;
        var t65 = t61 ^ t62;
        var t66 = z1 ^ t63;
        var s0 = t59 ^ t63;
        var s6 = t56 ^ ~t62;
        var s7 = t48 ^ ~t60;
        var t67 = t64 ^ t65;
        var s3 = t53 ^ t66;
        var s4 = t51 ^ t66;
        var s5 = t47 ^ t65;
        var s1 = t64 ^ ~s3;
        var s2 = t55 ^ ~t67;

        q[7] = s0;
        q[6] = s1;
        q[5] = s2;
        q[4] = s3;
        q[3] = s4;
        q[2] = s5;
        q[1] = s6;
        q[0] = s7;
    }

    private static void SwapN(ref ulong x, ref ulong y, ulong cl, ulong ch, int s)
    {
        ulong a = x, b = y;
        x = (a & cl) | ((b & cl) << s);
        y = ((a & ch) >> s) | (b & ch);
    }

    // br_aes_ct64_ortho
    private static void Ortho(Span<ulong> q)
    {
        const ulong c2l = 0x5555555555555555, c2h = 0xAAAAAAAAAAAAAAAA;
        const ulong c4l = 0x3333333333333333, c4h = 0xCCCCCCCCCCCCCCCC;
        const ulong c8l = 0x0F0F0F0F0F0F0F0F, c8h = 0xF0F0F0F0F0F0F0F0;
        SwapN(ref q[0], ref q[1], c2l, c2h, 1);
        SwapN(ref q[2], ref q[3], c2l, c2h, 1);
        SwapN(ref q[4], ref q[5], c2l, c2h, 1);
        SwapN(ref q[6], ref q[7], c2l, c2h, 1);

        SwapN(ref q[0], ref q[2], c4l, c4h, 2);
        SwapN(ref q[1], ref q[3], c4l, c4h, 2);
        SwapN(ref q[4], ref q[6], c4l, c4h, 2);
        SwapN(ref q[5], ref q[7], c4l, c4h, 2);

        SwapN(ref q[0], ref q[4], c8l, c8h, 4);
        SwapN(ref q[1], ref q[5], c8l, c8h, 4);
        SwapN(ref q[2], ref q[6], c8l, c8h, 4);
        SwapN(ref q[3], ref q[7], c8l, c8h, 4);
    }

    // br_aes_ct64_interleave_in
    private static void InterleaveIn(out ulong q0, out ulong q1, ReadOnlySpan<uint> w)
    {
        ulong x0 = w[0], x1 = w[1], x2 = w[2], x3 = w[3];
        x0 |= x0 << 16;
        x1 |= x1 << 16;
        x2 |= x2 << 16;
        x3 |= x3 << 16;
        x0 &= 0x0000FFFF0000FFFF;
        x1 &= 0x0000FFFF0000FFFF;
        x2 &= 0x0000FFFF0000FFFF;
        x3 &= 0x0000FFFF0000FFFF;
        x0 |= x0 << 8;
        x1 |= x1 << 8;
        x2 |= x2 << 8;
        x3 |= x3 << 8;
        x0 &= 0x00FF00FF00FF00FF;
        x1 &= 0x00FF00FF00FF00FF;
        x2 &= 0x00FF00FF00FF00FF;
        x3 &= 0x00FF00FF00FF00FF;
        q0 = x0 | (x2 << 8);
        q1 = x1 | (x3 << 8);
    }

    // br_aes_ct64_interleave_out
    private static void InterleaveOut(Span<uint> w, ulong q0, ulong q1)
    {
        var x0 = q0 & 0x00FF00FF00FF00FF;
        var x1 = q1 & 0x00FF00FF00FF00FF;
        var x2 = (q0 >> 8) & 0x00FF00FF00FF00FF;
        var x3 = (q1 >> 8) & 0x00FF00FF00FF00FF;
        x0 |= x0 >> 8;
        x1 |= x1 >> 8;
        x2 |= x2 >> 8;
        x3 |= x3 >> 8;
        x0 &= 0x0000FFFF0000FFFF;
        x1 &= 0x0000FFFF0000FFFF;
        x2 &= 0x0000FFFF0000FFFF;
        x3 &= 0x0000FFFF0000FFFF;
        w[0] = (uint)x0 | (uint)(x0 >> 16);
        w[1] = (uint)x1 | (uint)(x1 >> 16);
        w[2] = (uint)x2 | (uint)(x2 >> 16);
        w[3] = (uint)x3 | (uint)(x3 >> 16);
    }

    private static ReadOnlySpan<byte> Rcon => [0x01, 0x02, 0x04, 0x08, 0x10, 0x20, 0x40, 0x80, 0x1B, 0x36];

    private static uint SubWord(uint x)
    {
        Span<ulong> q = stackalloc ulong[8];
        q.Clear();
        q[0] = x;
        Ortho(q);
        BitsliceSbox(q);
        Ortho(q);
        return (uint)q[0];
    }

    // br_aes_ct64_keysched: the compressed bitsliced key schedule; returns the number of rounds.
    private static int KeySchedule(Span<ulong> compSkey, ReadOnlySpan<byte> key)
    {
        var rounds = key.Length switch { 16 => 10, 24 => 12, _ => 14 };
        var nk = key.Length >> 2;
        var nkf = (rounds + 1) << 2;
        Span<uint> skey = stackalloc uint[60];
        for (var i = 0; i < nk; i++) skey[i] = BinaryPrimitives.ReadUInt32LittleEndian(key[(i * 4)..]);
        var tmp = skey[nk - 1];
        for (int i = nk, j = 0, k = 0; i < nkf; i++)
        {
            if (j == 0)
            {
                tmp = (tmp << 24) | (tmp >> 8);
                tmp = SubWord(tmp) ^ Rcon[k];
            }
            else if (nk > 6 && j == 4)
            {
                tmp = SubWord(tmp);
            }
            tmp ^= skey[i - nk];
            skey[i] = tmp;
            if (++j == nk)
            {
                j = 0;
                k++;
            }
        }

        Span<ulong> q = stackalloc ulong[8];
        for (int i = 0, j = 0; i < nkf; i += 4, j += 2)
        {
            InterleaveIn(out q[0], out q[4], skey.Slice(i, 4));
            q[1] = q[0];
            q[2] = q[0];
            q[3] = q[0];
            q[5] = q[4];
            q[6] = q[4];
            q[7] = q[4];
            Ortho(q);
            compSkey[j] = (q[0] & 0x1111111111111111) | (q[1] & 0x2222222222222222)
                | (q[2] & 0x4444444444444444) | (q[3] & 0x8888888888888888);
            compSkey[j + 1] = (q[4] & 0x1111111111111111) | (q[5] & 0x2222222222222222)
                | (q[6] & 0x4444444444444444) | (q[7] & 0x8888888888888888);
        }
        skey.Clear();
        q.Clear();
        return rounds;
    }

    // br_aes_ct64_skey_expand
    private static void SkeyExpand(Span<ulong> skey, int rounds, ReadOnlySpan<ulong> compSkey)
    {
        var n = (rounds + 1) << 1;
        for (int u = 0, v = 0; u < n; u++, v += 4)
        {
            ulong x0, x1, x2, x3;
            x0 = x1 = x2 = x3 = compSkey[u];
            x0 &= 0x1111111111111111;
            x1 &= 0x2222222222222222;
            x2 &= 0x4444444444444444;
            x3 &= 0x8888888888888888;
            x1 >>= 1;
            x2 >>= 2;
            x3 >>= 3;
            skey[v] = unchecked((x0 << 4) - x0);
            skey[v + 1] = unchecked((x1 << 4) - x1);
            skey[v + 2] = unchecked((x2 << 4) - x2);
            skey[v + 3] = unchecked((x3 << 4) - x3);
        }
    }

    // ---- BearSSL aes_ct64_enc.c ------------------------------------------------------------------------------------

    private static void AddRoundKey(Span<ulong> q, ReadOnlySpan<ulong> sk)
    {
        for (var i = 0; i < 8; i++) q[i] ^= sk[i];
    }

    private static void ShiftRows(Span<ulong> q)
    {
        for (var i = 0; i < 8; i++)
        {
            var x = q[i];
            q[i] = (x & 0x000000000000FFFF)
                | ((x & 0x00000000FFF00000) >> 4)
                | ((x & 0x00000000000F0000) << 12)
                | ((x & 0x0000FF0000000000) >> 8)
                | ((x & 0x000000FF00000000) << 8)
                | ((x & 0xF000000000000000) >> 12)
                | ((x & 0x0FFF000000000000) << 4);
        }
    }

    private static ulong Rotr32(ulong x) => (x << 32) | (x >> 32);

    private static void MixColumns(Span<ulong> q)
    {
        ulong q0 = q[0], q1 = q[1], q2 = q[2], q3 = q[3], q4 = q[4], q5 = q[5], q6 = q[6], q7 = q[7];
        var r0 = (q0 >> 16) | (q0 << 48);
        var r1 = (q1 >> 16) | (q1 << 48);
        var r2 = (q2 >> 16) | (q2 << 48);
        var r3 = (q3 >> 16) | (q3 << 48);
        var r4 = (q4 >> 16) | (q4 << 48);
        var r5 = (q5 >> 16) | (q5 << 48);
        var r6 = (q6 >> 16) | (q6 << 48);
        var r7 = (q7 >> 16) | (q7 << 48);

        q[0] = q7 ^ r7 ^ r0 ^ Rotr32(q0 ^ r0);
        q[1] = q0 ^ r0 ^ q7 ^ r7 ^ r1 ^ Rotr32(q1 ^ r1);
        q[2] = q1 ^ r1 ^ r2 ^ Rotr32(q2 ^ r2);
        q[3] = q2 ^ r2 ^ q7 ^ r7 ^ r3 ^ Rotr32(q3 ^ r3);
        q[4] = q3 ^ r3 ^ q7 ^ r7 ^ r4 ^ Rotr32(q4 ^ r4);
        q[5] = q4 ^ r4 ^ r5 ^ Rotr32(q5 ^ r5);
        q[6] = q5 ^ r5 ^ r6 ^ Rotr32(q6 ^ r6);
        q[7] = q6 ^ r6 ^ r7 ^ Rotr32(q7 ^ r7);
    }

    // br_aes_ct64_bitslice_encrypt
    private static void BitsliceEncrypt(int rounds, ReadOnlySpan<ulong> skey, Span<ulong> q)
    {
        AddRoundKey(q, skey);
        for (var u = 1; u < rounds; u++)
        {
            BitsliceSbox(q);
            ShiftRows(q);
            MixColumns(q);
            AddRoundKey(q, skey[(u << 3)..]);
        }
        BitsliceSbox(q);
        ShiftRows(q);
        AddRoundKey(q, skey[(rounds << 3)..]);
    }

    // ---- BearSSL ghash_ctmul64.c -----------------------------------------------------------------------------------

    private static ulong Bmul64(ulong x, ulong y)
    {
        unchecked
        {
            var x0 = x & 0x1111111111111111;
            var x1 = x & 0x2222222222222222;
            var x2 = x & 0x4444444444444444;
            var x3 = x & 0x8888888888888888;
            var y0 = y & 0x1111111111111111;
            var y1 = y & 0x2222222222222222;
            var y2 = y & 0x4444444444444444;
            var y3 = y & 0x8888888888888888;
            var z0 = (x0 * y0) ^ (x1 * y3) ^ (x2 * y2) ^ (x3 * y1);
            var z1 = (x0 * y1) ^ (x1 * y0) ^ (x2 * y3) ^ (x3 * y2);
            var z2 = (x0 * y2) ^ (x1 * y1) ^ (x2 * y0) ^ (x3 * y3);
            var z3 = (x0 * y3) ^ (x1 * y2) ^ (x2 * y1) ^ (x3 * y0);
            z0 &= 0x1111111111111111;
            z1 &= 0x2222222222222222;
            z2 &= 0x4444444444444444;
            z3 &= 0x8888888888888888;
            return z0 | z1 | z2 | z3;
        }
    }

    private static ulong Rev64(ulong x)
    {
        x = ((x & 0x5555555555555555) << 1) | ((x >> 1) & 0x5555555555555555);
        x = ((x & 0x3333333333333333) << 2) | ((x >> 2) & 0x3333333333333333);
        x = ((x & 0x0F0F0F0F0F0F0F0F) << 4) | ((x >> 4) & 0x0F0F0F0F0F0F0F0F);
        x = ((x & 0x00FF00FF00FF00FF) << 8) | ((x >> 8) & 0x00FF00FF00FF00FF);
        x = ((x & 0x0000FFFF0000FFFF) << 16) | ((x >> 16) & 0x0000FFFF0000FFFF);
        return (x << 32) | (x >> 32);
    }

    // br_ghash_ctmul64: y = GHASH_h(y, data), a partial last block padded with zeros.
    private static void Ghash(Span<byte> y, ReadOnlySpan<byte> h, ReadOnlySpan<byte> data)
    {
        var y1 = BinaryPrimitives.ReadUInt64BigEndian(y);
        var y0 = BinaryPrimitives.ReadUInt64BigEndian(y[8..]);
        var h1 = BinaryPrimitives.ReadUInt64BigEndian(h);
        var h0 = BinaryPrimitives.ReadUInt64BigEndian(h[8..]);
        var h0r = Rev64(h0);
        var h1r = Rev64(h1);
        var h2 = h0 ^ h1;
        var h2r = h0r ^ h1r;
        Span<byte> tmp = stackalloc byte[16];
        while (data.Length > 0)
        {
            scoped ReadOnlySpan<byte> src;
            if (data.Length >= 16)
            {
                src = data[..16];
                data = data[16..];
            }
            else
            {
                tmp.Clear();
                data.CopyTo(tmp);
                src = tmp;
                data = default;
            }
            y1 ^= BinaryPrimitives.ReadUInt64BigEndian(src);
            y0 ^= BinaryPrimitives.ReadUInt64BigEndian(src[8..]);

            var y0r = Rev64(y0);
            var y1r = Rev64(y1);
            var y2 = y0 ^ y1;
            var y2r = y0r ^ y1r;

            var z0 = Bmul64(y0, h0);
            var z1 = Bmul64(y1, h1);
            var z2 = Bmul64(y2, h2);
            var z0h = Bmul64(y0r, h0r);
            var z1h = Bmul64(y1r, h1r);
            var z2h = Bmul64(y2r, h2r);
            z2 ^= z0 ^ z1;
            z2h ^= z0h ^ z1h;
            z0h = Rev64(z0h) >> 1;
            z1h = Rev64(z1h) >> 1;
            z2h = Rev64(z2h) >> 1;

            var v0 = z0;
            var v1 = z0h ^ z2;
            var v2 = z1 ^ z2h;
            var v3 = z1h;

            v3 = (v3 << 1) | (v2 >> 63);
            v2 = (v2 << 1) | (v1 >> 63);
            v1 = (v1 << 1) | (v0 >> 63);
            v0 <<= 1;

            v2 ^= v0 ^ (v0 >> 1) ^ (v0 >> 2) ^ (v0 >> 7);
            v1 ^= (v0 << 63) ^ (v0 << 62) ^ (v0 << 57);
            v3 ^= v1 ^ (v1 >> 1) ^ (v1 >> 2) ^ (v1 >> 7);
            v2 ^= (v1 << 63) ^ (v1 << 62) ^ (v1 << 57);

            y0 = v2;
            y1 = v3;
        }
        tmp.Clear();
        BinaryPrimitives.WriteUInt64BigEndian(y, y1);
        BinaryPrimitives.WriteUInt64BigEndian(y[8..], y0);
    }
}
