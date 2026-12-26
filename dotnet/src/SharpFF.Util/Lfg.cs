// Port of libavutil/lfg.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace SharpFF.Util;

/// <summary>AVLFG: additive lagged Fibonacci generator.</summary>
public sealed class Lfg
{
    private readonly uint[] _state = new uint[64];
    private uint _index;

    public Lfg(uint seed) => Init(seed);

    /// <summary>av_lfg_init.</summary>
    public void Init(uint seed)
    {
        Span<byte> tmp = stackalloc byte[16], hash = stackalloc byte[16];
        tmp.Clear();
        for (int i = 8; i < 64; i += 4)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(tmp, seed);
            tmp[4] = (byte)i;
            MD5.HashData(tmp, hash);
            hash.CopyTo(tmp);
            for (int j = 0; j < 4; j++) _state[i + j] = BinaryPrimitives.ReadUInt32LittleEndian(tmp[(4 * j)..]);
        }
        _index = 0;
    }

    /// <summary>av_lfg_init_from_data.</summary>
    public void InitFromData(ReadOnlySpan<byte> data)
    {
        _index = 0;
        uint crc = 1;
        int beg = 0;
        for (int i = 0; i < 64; i++)
        {
            int end = (int)((i + 1L) * data.Length / 64);
            _state[i] = crc = Crc.Crc32Ieee.Update(crc, data[beg..end]);
            beg = end;
        }
    }

    /// <summary>av_lfg_get.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Next()
    {
        var s = _state;
        uint i = _index;
        if (s.Length != 64) return 0;
        uint a = s[i & 63] = s[(i - 24) & 63] + s[(i - 55) & 63];
        _index = i + 1;
        return a;
    }
}
