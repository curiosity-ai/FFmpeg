// Port of the encoder side of libavcodec/rl.c and libavcodec/rl.h (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.MpegEncode;

/// <summary>Run/level code table for encoding.</summary>
internal sealed class EncRl
{
    /// <summary>[last * 4096 + run * 64 + level] = code index + 1, 0 = escape.</summary>
    private readonly byte[] _index = new byte[2 * 64 * 64];
    /// <summary>Same index: (code * 2) * 256 + length + 1 (the sign is the low bit of the code), 0 = escape.</summary>
    public readonly uint[] Packed = new uint[2 * 64 * 64];
    public readonly ushort[] Vlc;
    /// <summary>[last * 64 + run] and [last * 64 + level].</summary>
    public readonly byte[] MaxLevel = new byte[128], MaxRun = new byte[128];
    public readonly int N, Last;
    public readonly int EscCode, EscBits;

    public EncRl(ReadOnlySpan<ushort> vlc, ReadOnlySpan<sbyte> run, ReadOnlySpan<sbyte> level, int last)
    {
        Vlc = vlc.ToArray();
        N = vlc.Length / 2 - 1;
        Last = last;
        (EscCode, EscBits) = (vlc[2 * N], vlc[2 * N + 1]);
        for (int i = 0; i < N; i++)
        {
            int l = i >= last ? 1 : 0, k = l << 12 | run[i] << 6 | (byte)level[i];
            _index[k] = (byte)(i + 1);
            Packed[k] = (uint)vlc[2 * i] << 9 | (uint)vlc[2 * i + 1] + 1;
            MaxLevel[l * 64 + run[i]] = Math.Max(MaxLevel[l * 64 + run[i]], (byte)level[i]);
            MaxRun[l * 64 + level[i]] = Math.Max(MaxRun[l * 64 + level[i]], (byte)run[i]);
        }
    }

    /// <summary>get_rl_index: N for combinations without a code.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Index(int last, int run, int level)
    {
        if (level >= 64) return N;
        int i = _index[last << 12 | run << 6 | level];
        return i == 0 ? N : i - 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Code(int last, int run, int level) => (uint)level < 64 ? Packed[last << 12 | run << 6 | level] : 0;

    public int Bits(int i) => Vlc[2 * i + 1];
    public int CodeOf(int i) => Vlc[2 * i];
}
