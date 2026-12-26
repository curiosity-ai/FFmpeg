// Port of libavutil/hash.c, sha.c, sha512.c, ripemd.c and murmur3.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace SharpFF.Util;

/// <summary>AVHashContext: the checksums that the hash muxers offer, by name.</summary>
public sealed class HashContext
{
    private enum Kind { Md5, Murmur3, Ripemd128, Ripemd160, Ripemd256, Ripemd320, Sha160, Sha224, Sha256, Sha512_224, Sha512_256, Sha384, Sha512, Crc32, Adler32 }

    private static readonly string[] s_names = ["MD5", "murmur3", "RIPEMD128", "RIPEMD160", "RIPEMD256", "RIPEMD320", "SHA160", "SHA224", "SHA256", "SHA512/224", "SHA512/256", "SHA384", "SHA512", "CRC32", "adler32"];
    private static readonly int[] s_sizes = [16, 16, 16, 20, 32, 40, 20, 28, 32, 28, 32, 48, 64, 4, 4];

    private readonly Kind _kind;
    /// <summary>For the hashes that .NET has.</summary>
    private readonly IncrementalHash? _net;
    private readonly byte[] _block = [];
    private int _used;
    private ulong _count;
    private uint _crc;
    private readonly ulong[] _s = new ulong[8];
    private readonly uint[] _w = new uint[10];

    public string Name => s_names[(int)_kind];
    public int Size => s_sizes[(int)_kind];

    public HashContext(string name)
    {
        int i = Array.FindIndex(s_names, n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (i < 0) throw SharpFFException.InvalidArgument($"unknown hash {name}");
        _kind = (Kind)i;
        HashAlgorithmName? net = _kind switch
        {
            Kind.Md5 => HashAlgorithmName.MD5, Kind.Sha160 => HashAlgorithmName.SHA1, Kind.Sha256 => HashAlgorithmName.SHA256, Kind.Sha384 => HashAlgorithmName.SHA384, Kind.Sha512 => HashAlgorithmName.SHA512, _ => null,
        };
        if (net is { } n) _net = IncrementalHash.CreateHash(n);
        else if (_kind < Kind.Crc32) _block = new byte[_kind switch { Kind.Murmur3 => 16, Kind.Sha512_224 or Kind.Sha512_256 => 128, _ => 64 }];
        Reset();
    }

    /// <summary>av_hash_init. Not needed after <see cref="Final"/>.</summary>
    public void Reset()
    {
        (_used, _count, _crc) = (0, 0, _kind == Kind.Crc32 ? uint.MaxValue : 1);
        uint[] w = [], a = [0x67452301, 0xEFCDAB89, 0x98BADCFE, 0x10325476];
        switch (_kind)
        {
            case Kind.Murmur3: _s[0] = _s[1] = 0x725acc55daddca55; break;
            case Kind.Ripemd128: w = a; break;
            case Kind.Ripemd160: w = [.. a, 0xC3D2E1F0]; break;
            case Kind.Ripemd256: w = [.. a, 0x76543210, 0xFEDCBA98, 0x89ABCDEF, 0x01234567]; break;
            case Kind.Ripemd320: w = [.. a, 0xC3D2E1F0, 0x76543210, 0xFEDCBA98, 0x89ABCDEF, 0x01234567, 0x3C2D1E0F]; break;
            case Kind.Sha224: w = [0xC1059ED8, 0x367CD507, 0x3070DD17, 0xF70E5939, 0xFFC00B31, 0x68581511, 0x64F98FA7, 0xBEFA4FA4]; break;
            case Kind.Sha512_224:
                ((ReadOnlySpan<ulong>)[0x8C3D37C819544DA2, 0x73E1996689DCD4D6, 0x1DFAB7AE32FF9C82, 0x679DD514582F9FCF, 0x0F6D2B697BD44DA8, 0x77E36F7304C48942, 0x3F9D85A86A1D36C8, 0x1112E6AD91D692A1]).CopyTo(_s);
                break;
            case Kind.Sha512_256:
                ((ReadOnlySpan<ulong>)[0x22312194FC2BF72C, 0x9F555FA3C84C64C2, 0x2393B86B6F53B151, 0x963877195940EABD, 0x96283EE2A88EFFE3, 0xBE5E1E2553863992, 0x2B0199FC2C85B8AA, 0x0EB72DDC81C52CA2]).CopyTo(_s);
                break;
        }
        w.CopyTo(_w, 0);
    }

    public void Update(ReadOnlySpan<byte> d)
    {
        if (_net is not null) _net.AppendData(d);
        else if (_kind == Kind.Adler32) _crc = Adler32.Update(_crc, d);
        else if (_kind == Kind.Crc32) _crc = Crc.Crc32IeeeLe.Update(_crc, d);
        else
        {
            _count += (ulong)d.Length;
            if (_used > 0)
            {
                int n = Math.Min(d.Length, _block.Length - _used);
                d[..n].CopyTo(_block.AsSpan(_used));
                d = d[n..];
                if ((_used += n) < _block.Length) return;
                Transform(_block);
                _used = 0;
            }
            for (; d.Length >= _block.Length; d = d[_block.Length..]) Transform(d[.._block.Length]);
            d.CopyTo(_block);
            _used = d.Length;
        }
    }

    /// <summary>av_hash_final and av_hash_init.</summary>
    public ReadOnlySpan<byte> Final(Span<byte> dst)
    {
        dst = dst[..Size];
        if (_net is not null) _net.GetHashAndReset(dst);
        else
        {
            if (_kind == Kind.Adler32) BinaryPrimitives.WriteUInt32BigEndian(dst, _crc);
            else if (_kind == Kind.Crc32) BinaryPrimitives.WriteUInt32BigEndian(dst, ~_crc);
            else if (_kind == Kind.Murmur3) FinalMurmur(dst);
            else FinalBlock(dst);
            Reset();
        }
        return dst;
    }

    public string FinalHex() => Convert.ToHexStringLower(Final(stackalloc byte[64]));

    private void FinalBlock(Span<byte> dst)
    {
        ulong bits = _count << 3;
        int size = _block.Length, length = size == 128 ? 16 : 8;
        bool little = _kind <= Kind.Ripemd320;
        Span<byte> pad = stackalloc byte[256];
        pad.Clear();
        pad[0] = 0x80;
        int n = size - length - _used;
        if (n <= 0) n += size;
        var end = pad.Slice(n + length - 8, 8);
        if (little) BinaryPrimitives.WriteUInt64LittleEndian(end, bits);
        else BinaryPrimitives.WriteUInt64BigEndian(end, bits);
        Update(pad[..(n + length)]);
        if (size == 128)
        {
            for (int i = 0; i < dst.Length / 8; i++) BinaryPrimitives.WriteUInt64BigEndian(dst[(8 * i)..], _s[i]);
            if ((dst.Length & 4) != 0) BinaryPrimitives.WriteUInt32BigEndian(dst[^4..], (uint)(_s[dst.Length / 8] >> 32));
        }
        else
            for (int i = 0; i < dst.Length / 4; i++)
                if (little) BinaryPrimitives.WriteUInt32LittleEndian(dst[(4 * i)..], _w[i]);
                else BinaryPrimitives.WriteUInt32BigEndian(dst[(4 * i)..], _w[i]);
    }

    private void Transform(ReadOnlySpan<byte> d)
    {
        switch (_kind)
        {
            case Kind.Murmur3: Murmur(d); break;
            case Kind.Ripemd128 or Kind.Ripemd256: Ripemd4(d); break;
            case Kind.Ripemd160 or Kind.Ripemd320: Ripemd5(d); break;
            case Kind.Sha224: Sha2Small(d); break;
            default: Sha2Large(d); break;
        }
    }

    // ---------------------------------------------------------------- murmur3

    private static ulong K1(ReadOnlySpan<byte> d) => BitOperations.RotateLeft(BinaryPrimitives.ReadUInt64LittleEndian(d) * 0x87c37b91114253d5, 31) * 0x4cf5ad432745937f;
    private static ulong K2(ReadOnlySpan<byte> d) => BitOperations.RotateLeft(BinaryPrimitives.ReadUInt64LittleEndian(d[8..]) * 0x4cf5ad432745937f, 33) * 0x87c37b91114253d5;

    private void Murmur(ReadOnlySpan<byte> d)
    {
        ulong h1 = _s[0], h2 = _s[1];
        h1 = (BitOperations.RotateLeft(K1(d) ^ h1, 27) + h2) * 5 + 0x52dce729;
        h2 = (BitOperations.RotateLeft(K2(d) ^ h2, 31) + h1) * 5 + 0x38495ab5;
        (_s[0], _s[1]) = (h1, h2);
    }

    private void FinalMurmur(Span<byte> dst)
    {
        _block.AsSpan(_used).Clear();
        ulong h1 = _s[0] ^ K1(_block) ^ _count, h2 = _s[1] ^ K2(_block) ^ _count;
        h1 += h2;
        h2 += h1;
        (h1, h2) = (Mix(h1), Mix(h2));
        h1 += h2;
        h2 += h1;
        BinaryPrimitives.WriteUInt64LittleEndian(dst, h1);
        BinaryPrimitives.WriteUInt64LittleEndian(dst[8..], h2);

        static ulong Mix(ulong k)
        {
            k = (k ^ k >> 33) * 0xff51afd7ed558ccd;
            k = (k ^ k >> 33) * 0xc4ceb9fe1a85ec53;
            return k ^ k >> 33;
        }
    }

    // ---------------------------------------------------------------- SHA-2

    private static readonly ulong[] s_k =
    [
        0x428a2f98d728ae22, 0x7137449123ef65cd, 0xb5c0fbcfec4d3b2f, 0xe9b5dba58189dbbc, 0x3956c25bf348b538, 0x59f111f1b605d019, 0x923f82a4af194f9b, 0xab1c5ed5da6d8118,
        0xd807aa98a3030242, 0x12835b0145706fbe, 0x243185be4ee4b28c, 0x550c7dc3d5ffb4e2, 0x72be5d74f27b896f, 0x80deb1fe3b1696b1, 0x9bdc06a725c71235, 0xc19bf174cf692694,
        0xe49b69c19ef14ad2, 0xefbe4786384f25e3, 0x0fc19dc68b8cd5b5, 0x240ca1cc77ac9c65, 0x2de92c6f592b0275, 0x4a7484aa6ea6e483, 0x5cb0a9dcbd41fbd4, 0x76f988da831153b5,
        0x983e5152ee66dfab, 0xa831c66d2db43210, 0xb00327c898fb213f, 0xbf597fc7beef0ee4, 0xc6e00bf33da88fc2, 0xd5a79147930aa725, 0x06ca6351e003826f, 0x142929670a0e6e70,
        0x27b70a8546d22ffc, 0x2e1b21385c26c926, 0x4d2c6dfc5ac42aed, 0x53380d139d95b3df, 0x650a73548baf63de, 0x766a0abb3c77b2a8, 0x81c2c92e47edaee6, 0x92722c851482353b,
        0xa2bfe8a14cf10364, 0xa81a664bbc423001, 0xc24b8b70d0f89791, 0xc76c51a30654be30, 0xd192e819d6ef5218, 0xd69906245565a910, 0xf40e35855771202a, 0x106aa07032bbd1b8,
        0x19a4c116b8d2d0c8, 0x1e376c085141ab53, 0x2748774cdf8eeb99, 0x34b0bcb5e19b48a8, 0x391c0cb3c5c95a63, 0x4ed8aa4ae3418acb, 0x5b9cca4f7763e373, 0x682e6ff3d6b2b8a3,
        0x748f82ee5defb2fc, 0x78a5636f43172f60, 0x84c87814a1f0ab72, 0x8cc702081a6439ec, 0x90befffa23631e28, 0xa4506cebde82bde9, 0xbef9a3f7b2c67915, 0xc67178f2e372532b,
        0xca273eceea26619c, 0xd186b8c721c0c207, 0xeada7dd6cde0eb1e, 0xf57d4f7fee6ed178, 0x06f067aa72176fba, 0x0a637dc5a2c898a6, 0x113f9804bef90dae, 0x1b710b35131c471b,
        0x28db77f523047d84, 0x32caab7b40c72493, 0x3c9ebe0a15c9bebc, 0x431d67c49c100d4c, 0x4cc5d4becb3e42b6, 0x597f299cfc657e2a, 0x5fcb6fab3ad6faec, 0x6c44198c4a475817,
    ];

    private void Sha2Small(ReadOnlySpan<byte> d)
    {
        Span<uint> w = stackalloc uint[64];
        for (int i = 0; i < 16; i++) w[i] = BinaryPrimitives.ReadUInt32BigEndian(d[(4 * i)..]);
        for (int i = 16; i < 64; i++)
        {
            uint x = w[i - 15], y = w[i - 2];
            w[i] = w[i - 16] + w[i - 7] + (BitOperations.RotateRight(x, 7) ^ BitOperations.RotateRight(x, 18) ^ x >> 3) + (BitOperations.RotateRight(y, 17) ^ BitOperations.RotateRight(y, 19) ^ y >> 10);
        }
        var s = _w;
        uint a = s[0], b = s[1], c = s[2], e = s[4], f = s[5], g = s[6], h = s[7], dd = s[3];
        for (int i = 0; i < 64; i++)
        {
            uint t1 = h + (BitOperations.RotateRight(e, 6) ^ BitOperations.RotateRight(e, 11) ^ BitOperations.RotateRight(e, 25)) + (e & f ^ ~e & g) + (uint)(s_k[i] >> 32) + w[i];
            uint t2 = (BitOperations.RotateRight(a, 2) ^ BitOperations.RotateRight(a, 13) ^ BitOperations.RotateRight(a, 22)) + (a & b ^ a & c ^ b & c);
            (h, g, f, e, dd, c, b, a) = (g, f, e, dd + t1, c, b, a, t1 + t2);
        }
        s[0] += a; s[1] += b; s[2] += c; s[3] += dd; s[4] += e; s[5] += f; s[6] += g; s[7] += h;
    }

    private void Sha2Large(ReadOnlySpan<byte> d)
    {
        Span<ulong> w = stackalloc ulong[80];
        for (int i = 0; i < 16; i++) w[i] = BinaryPrimitives.ReadUInt64BigEndian(d[(8 * i)..]);
        for (int i = 16; i < 80; i++)
        {
            ulong x = w[i - 15], y = w[i - 2];
            w[i] = w[i - 16] + w[i - 7] + (BitOperations.RotateRight(x, 1) ^ BitOperations.RotateRight(x, 8) ^ x >> 7) + (BitOperations.RotateRight(y, 19) ^ BitOperations.RotateRight(y, 61) ^ y >> 6);
        }
        var s = _s;
        ulong a = s[0], b = s[1], c = s[2], e = s[4], f = s[5], g = s[6], h = s[7], dd = s[3];
        for (int i = 0; i < 80; i++)
        {
            ulong t1 = h + (BitOperations.RotateRight(e, 14) ^ BitOperations.RotateRight(e, 18) ^ BitOperations.RotateRight(e, 41)) + (e & f ^ ~e & g) + s_k[i] + w[i];
            ulong t2 = (BitOperations.RotateRight(a, 28) ^ BitOperations.RotateRight(a, 34) ^ BitOperations.RotateRight(a, 39)) + (a & b ^ a & c ^ b & c);
            (h, g, f, e, dd, c, b, a) = (g, f, e, dd + t1, c, b, a, t1 + t2);
        }
        s[0] += a; s[1] += b; s[2] += c; s[3] += dd; s[4] += e; s[5] += f; s[6] += g; s[7] += h;
    }

    // ---------------------------------------------------------------- RIPEMD

    private static ReadOnlySpan<uint> Ka => [0, 0x5a827999, 0x6ed9eba1, 0x8f1bbcdc, 0xa953fd4e];
    private static ReadOnlySpan<uint> Kb => [0x50a28be6, 0x5c4dd124, 0x6d703ef3, 0x7a6d76e9, 0];
    private static ReadOnlySpan<byte> RotA => [11, 14, 15, 12, 5, 8, 7, 9, 11, 13, 14, 15, 6, 7, 9, 8, 7, 6, 8, 13, 11, 9, 7, 15, 7, 12, 15, 9, 11, 7, 13, 12, 11, 13, 6, 7, 14, 9, 13, 15, 14, 8, 13, 6, 5, 12, 7, 5, 11, 12, 14, 15, 14, 15, 9, 8, 9, 14, 5, 6, 8, 6, 5, 12, 9, 15, 5, 11, 6, 8, 13, 12, 5, 12, 13, 14, 11, 8, 5, 6];
    private static ReadOnlySpan<byte> RotB => [8, 9, 9, 11, 13, 15, 15, 5, 7, 7, 8, 11, 14, 14, 12, 6, 9, 13, 15, 7, 12, 8, 9, 11, 7, 7, 12, 7, 6, 15, 13, 11, 9, 7, 15, 11, 8, 6, 6, 14, 12, 13, 5, 14, 13, 13, 7, 5, 15, 5, 8, 11, 14, 14, 6, 14, 6, 9, 12, 9, 12, 5, 15, 8, 8, 5, 12, 9, 12, 5, 14, 6, 8, 13, 6, 5, 15, 13, 11, 11];
    private static ReadOnlySpan<byte> WordA => [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 7, 4, 13, 1, 10, 6, 15, 3, 12, 0, 9, 5, 2, 14, 11, 8, 3, 10, 14, 4, 9, 15, 8, 1, 2, 7, 0, 6, 13, 11, 5, 12, 1, 9, 11, 10, 0, 8, 12, 4, 13, 3, 7, 15, 14, 5, 6, 2, 4, 0, 5, 9, 7, 12, 2, 10, 14, 1, 3, 8, 11, 6, 15, 13];
    private static ReadOnlySpan<byte> WordB => [5, 14, 7, 0, 9, 2, 11, 4, 13, 6, 15, 8, 1, 10, 3, 12, 6, 11, 3, 7, 0, 13, 5, 10, 14, 15, 8, 12, 4, 9, 1, 2, 15, 5, 1, 3, 7, 14, 6, 9, 11, 8, 12, 2, 10, 0, 4, 13, 8, 6, 4, 1, 3, 11, 15, 0, 5, 12, 2, 13, 9, 7, 10, 14, 12, 15, 10, 4, 1, 5, 8, 7, 6, 2, 13, 14, 0, 3, 9, 11];

    private static uint F(int round, uint b, uint c, uint d) => round switch { 0 => b ^ c ^ d, 1 => (c ^ d) & b ^ d, 2 => (~c | b) ^ d, 3 => (b ^ c) & d ^ c, _ => (~d | c) ^ b };

    private void Ripemd4(ReadOnlySpan<byte> x)
    {
        var s = _w;
        bool wide = _kind == Kind.Ripemd256;
        int o = wide ? 4 : 0;
        uint a = s[0], b = s[1], c = s[2], d = s[3], e = s[o], f = s[o + 1], g = s[o + 2], h = s[o + 3];
        for (int n = 0; n < 64; n++)
        {
            int r = n >> 4;
            a = BitOperations.RotateLeft(a + F(r, b, c, d) + W(x, WordA[n]) + Ka[r], RotA[n]);
            e = BitOperations.RotateLeft(e + F(3 - r, f, g, h) + W(x, WordB[n]) + (r == 3 ? 0 : Kb[r]), RotB[n]);
            (d, c, b, a) = (c, b, a, d);
            (h, g, f, e) = (g, f, e, h);
            if (!wide) continue;
            if (n == 15) (a, e) = (e, a);
            else if (n == 31) (b, f) = (f, b);
            else if (n == 47) (c, g) = (g, c);
            else if (n == 63) (d, h) = (h, d);
        }
        if (wide)
        {
            s[0] += a; s[1] += b; s[2] += c; s[3] += d; s[4] += e; s[5] += f; s[6] += g; s[7] += h;
            return;
        }
        h += c + s[1];
        s[1] = s[2] + d + e;
        s[2] = s[3] + a + f;
        s[3] = s[0] + b + g;
        s[0] = h;
    }

    private void Ripemd5(ReadOnlySpan<byte> x)
    {
        var s = _w;
        bool wide = _kind == Kind.Ripemd320;
        int o = wide ? 5 : 0;
        uint a = s[0], b = s[1], c = s[2], d = s[3], e = s[4], f = s[o], g = s[o + 1], h = s[o + 2], i = s[o + 3], j = s[o + 4];
        for (int n = 0; n < 80; n++)
        {
            int r = n >> 4;
            a = BitOperations.RotateLeft(a + F(r, b, c, d) + W(x, WordA[n]) + Ka[r], RotA[n]) + e;
            f = BitOperations.RotateLeft(f + F(4 - r, g, h, i) + W(x, WordB[n]) + Kb[r], RotB[n]) + j;
            c = BitOperations.RotateLeft(c, 10);
            h = BitOperations.RotateLeft(h, 10);
            (e, d, c, b, a) = (d, c, b, a, e);
            (j, i, h, g, f) = (i, h, g, f, j);
            if (!wide) continue;
            if (n == 15) (b, g) = (g, b);
            else if (n == 31) (d, i) = (i, d);
            else if (n == 47) (a, f) = (f, a);
            else if (n == 63) (c, h) = (h, c);
            else if (n == 79) (e, j) = (j, e);
        }
        if (wide)
        {
            s[0] += a; s[1] += b; s[2] += c; s[3] += d; s[4] += e; s[5] += f; s[6] += g; s[7] += h; s[8] += i; s[9] += j;
            return;
        }
        i += c + s[1];
        s[1] = s[2] + d + j;
        s[2] = s[3] + e + f;
        s[3] = s[4] + a + g;
        s[4] = s[0] + b + h;
        s[0] = i;
    }

    private static uint W(ReadOnlySpan<byte> x, int i) => BinaryPrimitives.ReadUInt32LittleEndian(x[(4 * i)..]);
}
