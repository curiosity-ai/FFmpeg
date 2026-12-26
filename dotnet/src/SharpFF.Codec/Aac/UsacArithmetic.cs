// Port of libavcodec/aac/aacdec_ac.c and decode_spectrum_ac of aacdec_usac.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.Aac;

/// <summary>AACArith: the arithmetic decoder of USAC.</summary>
internal struct UsacArithmetic
{
    private int _low, _high, _value;

    public UsacArithmetic(ref BitReader br) => (_low, _high, _value) = (0, ushort.MaxValue, (int)br.Read(16));

    /// <summary>Decodes one symbol; cdf is a decreasing table that ends with 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Decode(ref BitReader br, ReadOnlySpan<ushort> cdf)
    {
        int range = _high - _low + 1, c = ((_value - _low + 1) << 14) - 1, symbol = 0;
        if (cdf.Length > 4)
        {
            if (cdf[0] * range > c)
            {
                symbol = 1;
                for (int i = 8; i >= 1; i >>= 1)
                    if (cdf[symbol + i - 1] * range > c) symbol += i;
            }
        }
        else
        {
            if (cdf[1] * range > c) symbol = 2;
            if (cdf[symbol] * range > c) symbol++;
        }
        int low = _low, high = _high, value = _value;
        if (symbol != 0) high = low + (range * cdf[symbol - 1] >> 14) - 1;
        low += range * cdf[symbol] >> 14;
        while (true)
        {
            if (high < 32768) { }
            else if (low >= 32768)
            {
                value -= 32768;
                low -= 32768;
                high -= 32768;
            }
            else if (low >= 16384 && high < 49152)
            {
                value -= 16384;
                low -= 16384;
                high -= 16384;
            }
            else break;
            low += low;
            high += high + 1;
            value = value << 1 | br.ReadBit1();
        }
        (_low, _high, _value) = (low, high, value);
        return symbol;
    }
}

/// <summary>AACUsacElemData: per channel state.</summary>
internal sealed class UsacChannel
{
    private const int MaxPairs = 512;
    /// <summary>Magnitude contexts of the previous spectrum, with one zero behind them.</summary>
    private readonly byte[] _last = new byte[MaxPairs + 1], _resampled = new byte[MaxPairs];
    private int _lastLength;
    public uint NoiseSeed;
    public int NoiseLevel, NoiseOffset, Grouping, PreviousGroupCount;
    public bool TnsPresent;

    public void Reset(uint seed)
    {
        Array.Clear(_last);
        _lastLength = NoiseLevel = NoiseOffset = Grouping = 0;
        TnsPresent = false;
        NoiseSeed = seed;
    }

    /// <summary>ff_aac_ac_map_process</summary>
    private void MapContext(bool reset, int n)
    {
        if (reset) Array.Clear(_last);
        else if (_lastLength != n)
        {
            _last.AsSpan(0, MaxPairs).CopyTo(_resampled);
            float ratio = _lastLength / (float)n;
            for (int i = 0; i < n / 2; i++) _last[i] = _resampled[(int)(i * ratio)];
            _last.AsSpan(n / 2).Clear();
        }
        _lastLength = n;
    }

    /// <summary>ff_aac_ac_get_pk: the probability table for a context.</summary>
    private static int TableIndex(uint c)
    {
        var hash = UsacTables.HashM;
        int min = -1, max = UsacTables.LookupM.Length - 1;
        while (max - min > 1)
        {
            int i = min + (max - min) / 2;
            uint j = hash[i];
            if (c < j >> 8) max = i;
            else if (c > j >> 8) min = i;
            else return (int)(j & 0xff);
        }
        return UsacTables.LookupM[max];
    }

    /// <summary>decode_spectrum_ac: decodes and dequantizes length of n coefficients; the others must already be zero.</summary>
    public void ReadSpectrum(ref BitReader reader, Span<float> coef, bool reset, int length, int n)
    {
        MapContext(reset, n);
        int pairs = length / 2, i = 0;
        if (length != 0)
        {
            var br = reader;
            var ac = new UsacArithmetic(ref br);
            Span<byte> last = _last;
            ReadOnlySpan<float> cbrt43 = AacCommon.Cbrt43;
            uint state = (uint)last[0] << 12;
            int c1 = 0, c2 = 0, c3 = 0;
            for (; i < pairs; i++)
            {
                uint c = state = ((state >> 8) + ((uint)last[i + 1] << 8) << 4) + (uint)c1;
                if (i > 3 && c1 + c2 + c3 < 5) c += 0x10000;
                int level = 0, escape = 0, m;
                while ((m = ac.Decode(ref br, UsacTables.MsbCdfs.Slice(TableIndex(c + ((uint)escape << 17)) * 17, 17))) >= 16)
                {
                    if (++level > 23) throw SharpFFException.InvalidData("invalid arithmetic coded escape");
                    escape = Math.Min(level, 7);
                }
                if (m == 0 && escape != 0) break; // ARITH_STOP
                int a = m & 3, b = m >> 2;
                for (int l = level; l > 0; l--)
                {
                    int r = ac.Decode(ref br, UsacTables.LsbCdfs.Slice((a == 0 ? 1 : b == 0 ? 0 : 2) * 4, 4));
                    a = a << 1 | r & 1;
                    b = b << 1 | r >> 1 & 1;
                }
                coef[2 * i] = (uint)a < (uint)cbrt43.Length ? cbrt43[a] : (float)(a * Math.Cbrt(a));
                coef[2 * i + 1] = (uint)b < (uint)cbrt43.Length ? cbrt43[b] : (float)(b * Math.Cbrt(b));
                int current = Math.Min((a & 0xffff) + (b & 0xffff) + 1, 15);
                (c3, c2, c1) = (c2, c1, current);
                last[i] = (byte)current;
            }
            // The arithmetic decoder has read 14 bits too many. Behind the end of the data, the position of the reference stops after 8 bits.
            reader.Seek(Math.Max(Math.Min(br.Position, reader.Position + Math.Max(reader.BitsLeft, 0) + 8) - 14, 0));
        }
        _last.AsSpan(i, n / 2 - i).Fill(1);
        _last.AsSpan(n / 2).Clear();
        if (length == 0) return;
        var signs = reader;
        foreach (ref float v in coef[..(2 * i)])
            if (v != 0 && !signs.ReadBit()) v = -v;
        reader = signs;
    }
}
