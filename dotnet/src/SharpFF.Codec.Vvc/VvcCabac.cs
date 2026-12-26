// Port of libavcodec/cabac.c, cabac_functions.h and the arithmetic decoder of vvc/cabac.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.CPort;
using static SharpFF.Codec.CPort.Lib;

namespace SharpFF.Codec.Vvc;

/// <summary>CABACContext. The buffer needs readable bytes after the end.</summary>
internal sealed class VvcCabac
{
    public int Low, Range, Pos, End;
    public byte[] Buf = [];

    /// <summary>ff_init_cabac_decoder; false on invalid data.</summary>
    public bool Init(byte[] buf, int start, int end)
    {
        (Buf, Pos, End) = (buf, start, end);
        Low = (buf[start] << 18) + (buf[start + 1] << 10);
        // Two bytes at a time from even addresses (VvcPacket keeps them even): that decides where a decoder that reads on after the end stops.
        if ((start & 1) == 0)
        {
            Low += 1 << 9;
            Pos = start + 2;
        }
        else
        {
            Low += (buf[start + 2] << 2) + 2;
            Pos = start + 3;
        }
        Range = 0x1FE;
        return Range << 17 >= Low;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public int Fetch()
    {
        var b = new ReadOnlySpan<byte>(Buf, Pos, 2);
        int x = (b[0] << 9) + (b[1] << 1) - 0xFFFF;
        if (Pos < End) Pos += 2;
        return x;
    }
}

internal static partial class Vvc
{
    internal static int VvcGetCabac(VvcCabac c, HPtr<VvcCabacState> @base, int ctx)
    {
        ref var s = ref @base[ctx];
        int range = c.Range, low = c.Low;
        int state0 = s.State[0], state1 = s.State[1], state = state0 + state1;
        int mps = state >> 14;
        int probability = (state >> 9) ^ (-mps & 63);
        int lps = (((range >> 5) * probability) >> 1) + 4;
        range -= lps;
        int mask = ((range << 17) - low) >> 31;
        low -= (range << 17) & mask;
        range += (lps - range) & mask;
        int bit = mps ^ (mask & 1);
        int shift = BitOperations.LeadingZeroCount((uint)range) - 23;
        c.Range = range << shift;
        low <<= shift;
        s.State[0] = (ushort)(state0 + ((s.Bias[2 * bit] - state0) >> s.Shift[0]) * 16);
        s.State[1] = (ushort)(state1 + ((s.Bias[2 * bit + 1] - state1) >> s.Shift[1]));
        if ((low & 0xFFFF) == 0) low += c.Fetch() << (BitOperations.TrailingZeroCount(low) - 16);
        c.Low = low;
        return bit;
    }

    /// <summary>The same with the state of the decoder in local variables.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Bin(VvcCabac c, ref int low, ref int range, ref VvcCabacState s)
    {
        int state0 = s.State[0], state1 = s.State[1], state = state0 + state1;
        int mps = state >> 14;
        int probability = (state >> 9) ^ (-mps & 63);
        int lps = (((range >> 5) * probability) >> 1) + 4;
        int r = range - lps, scaled = r << 17;
        int mask = (scaled - low) >> 31;
        low -= scaled & mask;
        r += (lps - r) & mask;
        int bit = mps ^ (mask & 1);
        int shift = BitOperations.LeadingZeroCount((uint)r) - 23;
        range = r << shift;
        low <<= shift;
        s.State[0] = (ushort)(state0 + ((s.Bias[2 * bit] - state0) >> s.Shift[0]) * 16);
        s.State[1] = (ushort)(state1 + ((s.Bias[2 * bit + 1] - state1) >> s.Shift[1]));
        if ((low & 0xFFFF) == 0) low += c.Fetch() << (BitOperations.TrailingZeroCount(low) - 16);
        return bit;
    }

    /// <summary>GetCabacBypass with local state; <paramref name="range"/> is scaled by 1 &lt;&lt; 17.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Bypass(VvcCabac c, ref int low, int range)
    {
        low <<= 1;
        if ((low & 0xFFFF) == 0) low += c.Fetch();
        int mask = ~((low - range) >> 31);
        low -= range & mask;
        return mask & 1;
    }

    internal static int GetCabacBypass(VvcCabac c)
    {
        int low = c.Low << 1;
        if ((low & 0xFFFF) == 0) low += c.Fetch();
        int range = c.Range << 17, bit = 0;
        if (low >= range)
        {
            low -= range;
            bit = 1;
        }
        c.Low = low;
        return bit;
    }

    internal static int GetCabacBypassSign(VvcCabac c, int val) => GetCabacBypass(c) != 0 ? val : -val;

    /// <summary>Nonzero at the end.</summary>
    internal static int GetCabacTerminate(VvcCabac c)
    {
        c.Range -= 2;
        if (c.Low >= c.Range << 17) return 1;
        if (c.Range < 0x100)
        {
            c.Range <<= 1;
            c.Low <<= 1;
            if ((c.Low & 0xFFFF) == 0) c.Low += c.Fetch();
        }
        return 0;
    }

    /// <summary>skip_bytes; negative if the data ends.</summary>
    internal static int SkipBytes(VvcCabac c, int n)
    {
        int p = c.Pos;
        if ((c.Low & 1) != 0) p--;
        if ((c.Low & 0x1FF) != 0) p--;
        if (c.End - p < n) return -1;
        return c.Init(c.Buf, p + n, c.End) ? 0 : -1;
    }

    internal static int CabacSkipBytes(VvcCabac c) => SkipBytes(c, 0);
}
