// Port of libavcodec/wma.c, wma.h and wma_common.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.Wma;

/// <summary>CoefVLCTable with the tables of init_coef_vlc: run and level per code.</summary>
internal sealed class CoefVlc
{
    public const int VlcBits = 9;
    public readonly Vlc Vlc;
    public readonly ushort[] Run, First, Levels;
    public readonly float[] Level;
    public readonly byte[] Bits;
    public readonly uint[] Codes;

    public CoefVlc(ReadOnlySpan<uint> codes, ReadOnlySpan<byte> bits, ReadOnlySpan<ushort> levels)
    {
        int n = bits.Length;
        Vlc = Vlc.Create(VlcBits, bits, codes);
        (Bits, Codes, Levels) = (bits.ToArray(), codes.ToArray(), levels.ToArray());
        (Run, First, Level) = (new ushort[n], new ushort[n], new float[n]);
        for (int i = 2, level = 1, k = 0; i < n; level++)
        {
            First[k] = (ushort)i;
            int l = levels[k++];
            for (int j = 0; j < l; j++, i++) (Run[i], Level[i]) = ((ushort)j, level);
        }
    }

    /// <summary>Tables of WMA Pro, with explicit runs and levels.</summary>
    public CoefVlc(Vlc vlc, ReadOnlySpan<ushort> run, ReadOnlySpan<float> level) =>
        (Vlc, Run, Level, First, Levels, Bits, Codes) = (vlc, run.ToArray(), level.ToArray(), [], [], [], []);

    private static readonly CoefVlc?[] s_wma = new CoefVlc?[6];

    /// <summary>coef_vlcs[i] of WMA 1 and 2.</summary>
    public static CoefVlc Wma(int i) => s_wma[i] ??= i switch
    {
        0 => new(WmaTables.Coef0Huffcodes, WmaTables.Coef0Huffbits, WmaTables.Levels0),
        1 => new(WmaTables.Coef1Huffcodes, WmaTables.Coef1Huffbits, WmaTables.Levels1),
        2 => new(WmaTables.Coef2Huffcodes, WmaTables.Coef2Huffbits, WmaTables.Levels2),
        3 => new(WmaTables.Coef3Huffcodes, WmaTables.Coef3Huffbits, WmaTables.Levels3),
        4 => new(WmaTables.Coef4Huffcodes, WmaTables.Coef4Huffbits, WmaTables.Levels4),
        _ => new(WmaTables.Coef5Huffcodes, WmaTables.Coef5Huffbits, WmaTables.Levels5),
    };
}

internal static class WmaCommon
{
    /// <summary>ff_wma_get_frame_len_bits.</summary>
    public static int FrameLenBits(int rate, int version, uint flags)
    {
        int bits = rate <= 16000 ? 9 : rate <= 22050 || (rate <= 32000 && version == 1) ? 10 : rate <= 48000 || version < 3 ? 11 : rate <= 96000 ? 12 : 13;
        if (version == 3) bits += (flags & 6) switch { 2 => 1, 4 => -1, 6 => -2, _ => 0 };
        return bits;
    }

    public static int TotalGainToBits(int gain) => gain < 15 ? 13 : gain < 32 ? 12 : gain < 40 ? 11 : gain < 45 ? 10 : 9;

    /// <summary>ff_exp10.</summary>
    public static double Exp10(double x) => Math.Pow(2, 3.32192809488736234787 * x);

    /// <summary>ff_wma_get_large_val.</summary>
    public static uint LargeValue(ref BitReader gb)
    {
        int n = 8;
        if (gb.ReadBit())
        {
            n += 8;
            if (gb.ReadBit())
            {
                n += 8;
                if (gb.ReadBit()) n += 7;
            }
        }
        return gb.Read(n);
    }

    /// <summary>ff_wma_run_level_decode; returns the end offset, or -1 on damaged data. The caller has cleared <paramref name="coefs"/>, whose length is the block length.</summary>
    public static int RunLevelDecode(ref BitReader reader, CoefVlc t, bool pro, Span<float> coefs, int offset, int count, int frameLenBits, int coefBits)
    {
        BitReader gb = reader;
        ReadOnlySpan<float> levels = t.Level;
        ReadOnlySpan<ushort> runs = t.Run.AsSpan(0, levels.Length);
        Vlc vlc = t.Vlc;
        int mask = coefs.Length - 1, start = offset;
        for (; offset < count; offset++)
        {
            int code = gb.ReadVlc(vlc);
            if (code > 1)
            {
                if ((uint)code >= (uint)levels.Length) break;
                offset += runs[code];
                float v = levels[code];
                int i = offset & mask;
                if ((uint)i < (uint)coefs.Length) coefs[i] = BitConverter.UInt32BitsToSingle(BitConverter.SingleToUInt32Bits(v) | (gb.ReadBit() ? 0u : 0x80000000u));
            }
            else if (code == 1) break;
            else
            {
                int level;
                if (!pro)
                {
                    level = (int)gb.Read(coefBits);
                    offset += (int)gb.Read(frameLenBits);
                }
                else
                {
                    level = (int)LargeValue(ref gb);
                    if (gb.ReadBit())
                    {
                        if (gb.ReadBit())
                        {
                            if (gb.ReadBit()) // broken escape sequence
                            {
                                reader = gb;
                                return -1;
                            }
                            offset += (int)gb.Read(frameLenBits) + 4;
                        }
                        else offset += (int)gb.Read(2) + 1;
                    }
                }
                int sign = gb.ReadBit1() - 1;
                coefs[offset & mask] = (level ^ sign) - sign;
            }
        }
        if (!pro && gb.BitsLeft < -8) return RunLevelDecodePastEnd(ref reader, t, coefs, start, count, frameLenBits, coefBits);
        reader = gb;
        return offset > count ? -1 : offset;
    }

    /// <summary>
    /// The same for WMA 1/2 when the codes go on after the end of the superframe. The checked reader of C stops 8 bits after the
    /// end and gives the bits found there again and again; they are not zero when the packet holds another superframe.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunLevelDecodePastEnd(ref BitReader gb, CoefVlc t, Span<float> coefs, int offset, int count, int frameLenBits, int coefBits)
    {
        coefs.Clear();
        int mask = coefs.Length - 1;
        StopAtEnd(ref gb);
        for (; offset < count; offset++)
        {
            int code = ReadVlc(ref gb, t.Vlc), sign;
            if (code == 1 || code >= t.Level.Length) break;
            if (code > 1)
            {
                offset += t.Run[code];
                sign = Read(ref gb, 1) - 1;
                coefs[offset & mask] = sign < 0 ? -t.Level[code] : t.Level[code];
                continue;
            }
            int level = Read(ref gb, coefBits);
            offset += Read(ref gb, frameLenBits);
            sign = Read(ref gb, 1) - 1;
            coefs[offset & mask] = (level ^ sign) - sign;
        }
        return offset > count ? -1 : offset;

        static int Read(ref BitReader gb, int n)
        {
            int r = (int)gb.Read(n);
            StopAtEnd(ref gb);
            return r;
        }
    }

    /// <summary>The position limit of the checked reader of C.</summary>
    private static void StopAtEnd(ref BitReader gb)
    {
        if (gb.BitsLeft < -8) gb.Seek(gb.SizeInBits + 8);
    }

    /// <summary>get_vlc2, also at the end of the superframe as in C.</summary>
    public static int ReadVlc(ref BitReader gb, Vlc vlc)
    {
        if (gb.BitsLeft >= 32) return gb.ReadVlc(vlc);
        StopAtEnd(ref gb);
        int bits = vlc.Bits, e = vlc.Table[(int)gb.Peek(bits)], len;
        while ((len = (sbyte)e) < 0)
        {
            gb.Skip(bits);
            StopAtEnd(ref gb);
            bits = -len;
            e = vlc.Table[(e >> 8) + (int)gb.Peek(bits)];
        }
        gb.Skip(len);
        StopAtEnd(ref gb);
        return e >> 8;
    }

    /// <summary>ff_sine_windows[bits]: the rising half of a sine window of 2^bits samples.</summary>
    public static float[] SineWindow(int bits)
    {
        if (s_sine[bits] is { } w) return w;
        int n = 1 << bits;
        w = new float[n];
        for (int i = 0; i < n; i++) w[i] = MathF.Sin((float)((i + 0.5) * (Math.PI / (2.0 * n))));
        return s_sine[bits] = w;
    }

    private static readonly float[]?[] s_sine = new float[14][];
}

/// <summary>ff_wma_init: what decoder and encoder of WMA 1 and 2 derive from the stream parameters.</summary>
internal sealed class WmaState
{
    public const int BlockMinBits = 7, BlockMaxBits = 11, BlockMaxSize = 1 << BlockMaxBits, BlockSizes = BlockMaxBits - BlockMinBits + 1;
    public const int NoiseSize = 8192, HighBandMax = 16, MaxSuperframe = 32768;

    public readonly int Version, Channels, FrameLenBits, FrameLen, NbBlockSizes, ByteOffsetBits, CoefsStart;
    public readonly bool UseNoise;
    public readonly int[] ExponentSizes = new int[BlockSizes], HighBandStart = new int[BlockSizes], CoefsEnd = new int[BlockSizes], HighSizes = new int[BlockSizes];
    public readonly ushort[][] ExponentBands = new ushort[BlockSizes][];
    public readonly int[][] HighBands = new int[BlockSizes][];
    public readonly float NoiseMult;
    public readonly float[] Noise = [];
    public readonly CoefVlc[] CoefVlcs;

    public WmaState(CodecParameters par, bool v1, int flags2, bool expVlc, bool variableBlocks)
    {
        int rate = par.SampleRate;
        Channels = par.ChannelLayout.Channels;
        if (rate > 50000 || rate <= 0 || Channels is > 2 or <= 0 || par.BitRate <= 0) throw SharpFFException.InvalidArgument("Unsupported WMA parameters");
        Version = v1 ? 1 : 2;
        FrameLenBits = WmaCommon.FrameLenBits(rate, Version, 0);
        FrameLen = 1 << FrameLenBits;
        NbBlockSizes = 1;
        if (variableBlocks)
        {
            int nb = ((flags2 >> 3) & 3) + 1;
            if (par.BitRate / Channels >= 32000) nb += 2;
            NbBlockSizes = Math.Min(nb, FrameLenBits - BlockMinBits) + 1;
        }

        UseNoise = true;
        float high = (float)(rate * 0.5);
        int rate1 = rate;
        if (Version == 2) rate1 = rate >= 44100 ? 44100 : rate >= 22050 ? 22050 : rate >= 16000 ? 16000 : rate >= 11025 ? 11025 : rate >= 8000 ? 8000 : rate;
        float bps = par.BitRate / (float)(Channels * rate);
        ByteOffsetBits = MathUtil.Log2((uint)(int)(bps * FrameLen / 8.0 + 0.5)) + 2;
        if (ByteOffsetBits + 3 > 25) throw SharpFFException.NotSupported("byte_offset_bits too large");
        float bps1 = Channels == 2 ? (float)(bps * 1.6) : bps;
        double factor = 1;
        switch (rate1)
        {
            case 44100:
                if (bps1 >= 0.61) UseNoise = false;
                else factor = 0.4;
                break;
            case 22050:
                if (bps1 >= 1.16) UseNoise = false;
                else factor = bps1 >= 0.72 ? 0.7 : 0.6;
                break;
            case 16000: factor = bps > 0.5 ? 0.5 : 0.3; break;
            case 11025: factor = 0.7; break;
            case 8000:
                if (bps <= 0.625) factor = 0.5;
                else if (bps > 0.75) UseNoise = false;
                else factor = 0.65;
                break;
            default: factor = bps >= 0.8 ? 0.75 : bps >= 0.6 ? 0.6 : 0.5; break;
        }
        high = (float)(high * factor);

        CoefsStart = Version == 1 ? 3 : 0;
        for (int k = 0; k < BlockSizes; k++) (ExponentBands[k], HighBands[k]) = (new ushort[25], new int[HighBandMax]);
        ReadOnlySpan<ushort> freqs = WmaTables.WmaCriticalFreqs;
        for (int k = 0; k < NbBlockSizes; k++)
        {
            int len = FrameLen >> k, last = 0, i;
            if (Version == 1)
            {
                for (i = 0; i < 25; i++)
                {
                    int p = Math.Min((len * 2 * freqs[i] + (rate >> 1)) / rate, len);
                    ExponentBands[0][i] = (ushort)(p - last);
                    if (p >= len)
                    {
                        i++;
                        break;
                    }
                    last = p;
                }
                ExponentSizes[0] = i;
            }
            else
            {
                int a = FrameLenBits - BlockMinBits - k;
                ReadOnlySpan<byte> table = a >= 3 ? default : rate >= 44100 ? WmaTables.ExponentBand44100 : rate >= 32000 ? WmaTables.ExponentBand32000 : rate >= 22050 ? WmaTables.ExponentBand22050 : default;
                if (table.Length > 0)
                {
                    table = table.Slice(a * 25, 25);
                    int cnt = ExponentSizes[k] = table[0];
                    for (i = 0; i < cnt; i++) ExponentBands[k][i] = table[i + 1];
                }
                else
                {
                    int j = 0;
                    for (i = 0; i < 25; i++)
                    {
                        int p = Math.Min((len * 2 * freqs[i] + (rate << 1)) / (4 * rate) << 2, len);
                        if (p > last) ExponentBands[k][j++] = (ushort)(p - last);
                        if (p >= len) break;
                        last = p;
                    }
                    ExponentSizes[k] = j;
                }
            }
            CoefsEnd[k] = (FrameLen - FrameLen * 9 / 100) >> k;
            HighBandStart[k] = (int)(len * 2 * high / rate + 0.5);
            int pos = 0, hi = 0;
            for (i = 0; i < ExponentSizes[k]; i++)
            {
                int start = pos;
                pos += ExponentBands[k][i];
                int end = Math.Min(pos, CoefsEnd[k]);
                start = Math.Max(start, HighBandStart[k]);
                if (end > start)
                {
                    if (hi >= HighBandMax) throw SharpFFException.InvalidArgument("Too many high bands");
                    HighBands[k][hi++] = end - start;
                }
            }
            HighSizes[k] = hi;
        }

        if (UseNoise)
        {
            NoiseMult = expVlc ? 0.02f : 0.04f;
            uint seed = 1;
            float norm = (float)(1.0 / (float)(1L << 31) * Math.Sqrt(3) * NoiseMult);
            Noise = new float[NoiseSize];
            for (int i = 0; i < NoiseSize; i++)
            {
                seed = seed * 314159 + 1;
                Noise[i] = (float)(int)seed * norm;
            }
        }
        int t = rate < 32000 ? 2 : bps1 < 0.72 ? 0 : bps1 < 1.16 ? 1 : 2;
        CoefVlcs = [CoefVlc.Wma(2 * t), CoefVlc.Wma(2 * t + 1)];
    }

    /// <summary>1 / (block length / 2), times its square root for version 1.</summary>
    public float MdctNorm(int blockLen)
    {
        int n4 = blockLen / 2;
        float norm = (float)(1.0 / n4);
        if (Version == 1) norm = (float)(norm * Math.Sqrt(n4));
        return norm;
    }
}
