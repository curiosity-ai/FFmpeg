// Port of decode_spectrum_and_dequant of libavcodec/aac/aacdec_proc_template.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Codec.Aac;

internal sealed partial class AacDecoder
{
    private int _random = 0x1f2e3d4c;

    /// <summary>Decodes, dequantizes and scales the spectral data; reference: table 4.50 and 4.6.3.3.</summary>
    private void ReadSpectrum(ref BitReader reader, SingleChannelElement sce)
    {
        var ics = sce.Ics;
        int maxSfb = ics.MaxSfb, idx = 0;
        ReadOnlySpan<ushort> offsets = ics.SwbOffset.AsSpan(0, maxSfb + 1);
        var coef = sce.Coeffs.AsSpan();
        int length = 1024 / ics.WindowCount;
        for (int w = 0; w < ics.WindowCount; w++) coef.Slice(w * 128 + offsets[maxSfb], length - offsets[maxSfb]).Clear();

        var br = reader;
        for (int g = 0; g < ics.GroupCount; g++)
        {
            int groupLength = ics.GroupLength[g];
            for (int i = 0; i < maxSfb; i++, idx++)
            {
                int type = sce.BandTypes[idx], start = offsets[i], size = offsets[i + 1] - start;
                float scale = sce.Scalefactors[idx];
                for (int w = 0; w < groupLength; w++)
                {
                    var c = coef.Slice(w * 128 + start, size);
                    switch (type)
                    {
                        case BandType.Zero or >= BandType.Intensity2:
                            c.Clear();
                            break;
                        case 1 or 2:
                            ReadQuads(ref br, c, AacCommon.Spectral[type - 1], scale);
                            break;
                        case 3 or 4:
                            ReadUnsignedQuads(ref br, c, AacCommon.Spectral[type - 1], scale);
                            break;
                        case 5 or 6:
                            ReadPairs(ref br, c, AacCommon.Spectral[type - 1], scale);
                            break;
                        case <= 10:
                            ReadUnsignedPairs(ref br, c, AacCommon.Spectral[type - 1], scale);
                            break;
                        case BandType.Esc:
                            ReadEscapePairs(ref br, c, scale);
                            break;
                        default:
                            FillNoise(c, scale);
                            break;
                    }
                }
            }
            coef = coef[(groupLength * 128)..];
        }
        reader = br;
    }

    private static void ReadQuads(ref BitReader reader, Span<float> c, Vlc vlc, float scale)
    {
        var br = reader;
        ReadOnlySpan<Vector128<float>> values = AacCommon.QuadSigned;
        for (; c.Length >= 4; c = c[4..]) (values[(byte)br.ReadVlc(vlc)] * scale).CopyTo(c);
        reader = br;
    }

    private static void ReadUnsignedQuads(ref BitReader reader, Span<float> c, Vlc vlc, float scale)
    {
        var br = reader;
        ReadOnlySpan<Vector128<float>> values = AacCommon.QuadUnsigned, signs = AacCommon.QuadSigns;
        for (; c.Length >= 4; c = c[4..])
        {
            int cb = br.ReadVlc(vlc);
            uint bits = br.Peek(4);
            br.SkipUnchecked(cb >> 8 & 15);
            (values[(byte)cb] * scale ^ signs[(cb >> 12 & 15) << 4 | (int)bits]).CopyTo(c);
        }
        reader = br;
    }

    private static void ReadPairs(ref BitReader reader, Span<float> c, Vlc vlc, float scale)
    {
        var br = reader;
        ReadOnlySpan<ulong> values = AacCommon.PairSigned;
        for (; c.Length >= 4; c = c[4..])
        {
            ulong a = values[(byte)br.ReadVlc(vlc)], b = values[(byte)br.ReadVlc(vlc)];
            (Vector128.Create(a, b).AsSingle() * scale).CopyTo(c);
        }
        reader = br;
    }

    private static void ReadUnsignedPairs(ref BitReader reader, Span<float> c, Vlc vlc, float scale)
    {
        var br = reader;
        ReadOnlySpan<ulong> values = AacCommon.PairUnsigned, signs = AacCommon.PairSigns;
        ReadOnlySpan<byte> nonZero = AacCommon.PairNonZero;
        for (; c.Length >= 4; c = c[4..])
        {
            int cb = br.ReadVlc(vlc);
            ulong a = values[(byte)cb] ^ signs[(nonZero[(byte)cb] << 2 | (int)br.Peek(2)) & 15];
            br.SkipUnchecked(cb >> 8 & 15);
            cb = br.ReadVlc(vlc);
            ulong b = values[(byte)cb] ^ signs[(nonZero[(byte)cb] << 2 | (int)br.Peek(2)) & 15];
            br.SkipUnchecked(cb >> 8 & 15);
            (Vector128.Create(a, b).AsSingle() * scale).CopyTo(c);
        }
        reader = br;
    }

    private static void ReadEscapePairs(ref BitReader reader, Span<float> c, float scale)
    {
        var br = reader;
        var vlc = AacCommon.Spectral[10];
        ReadOnlySpan<ulong> values = AacCommon.PairUnsigned, signs = AacCommon.PairSigns;
        ReadOnlySpan<byte> nonZero = AacCommon.PairNonZero;
        for (; c.Length >= 4; c = c[4..])
        {
            ulong a = ReadPair(ref br, vlc, values, signs, nonZero), b = ReadPair(ref br, vlc, values, signs, nonZero);
            (Vector128.Create(a, b).AsSingle() * scale).CopyTo(c);
        }
        reader = br;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        static ulong ReadPair(ref BitReader br, Vlc vlc, ReadOnlySpan<ulong> values, ReadOnlySpan<ulong> signs, ReadOnlySpan<byte> nonZero)
        {
            int cb = br.ReadVlc(vlc);
            uint escapes = (uint)cb >> 8 & 3;
            int count = cb >> 12 & 15;
            uint bits = br.Peek(2);
            br.SkipUnchecked(count);
            if (escapes == 0) return values[(byte)cb] ^ signs[(nonZero[(byte)cb] << 2 | (int)bits) & 15];
            return ReadEscapes(ref br, cb, escapes, bits);
        }
    }

    /// <summary>A pair with at least one escape coded magnitude.</summary>
    private static ulong ReadEscapes(ref BitReader br, int cb, uint escapes, uint bits)
    {
        ReadOnlySpan<float> pow = AacCommon.Cbrt43;
        ulong result = 0;
        bits <<= 30;
        for (int j = 0; j < 2; j++, cb >>= 4)
        {
            float v;
            if ((escapes >> j & 1) != 0)
            {
                // The total length of an escape sequence must be < 22 bits according to the specification.
                int ones = BitOperations.LeadingZeroCount(~br.Peek(32));
                if (ones > 8) throw SharpFFException.InvalidData("error in spectral data, ESC overflow");
                br.SkipUnchecked(ones + 1);
                ones += 4;
                v = pow[(1 << ones) + (int)br.Read(ones)];
            }
            else v = pow[cb & 15];
            if (v == 0) continue;
            result |= (ulong)(BitConverter.SingleToUInt32Bits(v) | bits & 1u << 31) << (32 * j);
            bits <<= 1;
        }
        return result;
    }

    /// <summary>Perceptual noise substitution.</summary>
    private void FillNoise(Span<float> c, float gain)
    {
        const uint A = 1664525, C = 1013904223, A2 = unchecked(A * A), C2 = unchecked(A * C + C);
        const uint A3 = unchecked(A2 * A), C3 = unchecked(A * C2 + C), A4 = unchecked(A3 * A), C4 = unchecked(A * C3 + C);
        if (c.IsEmpty) return;
        uint r = (uint)_random;
        var v = Vector128.Create(unchecked(r * A + C), unchecked(r * A2 + C2), unchecked(r * A3 + C3), unchecked(r * A4 + C4));
        var sum = Vector128<float>.Zero;
        for (var d = c; d.Length >= 4; d = d[4..])
        {
            var f = Vector128.ConvertToSingle(v.AsInt32());
            f.CopyTo(d);
            sum += f * f;
            r = v[3];
            v = v * A4 + Vector128.Create(C4);
        }
        _random = (int)r;
        FloatDsp.MulScalar(c, c, gain / MathF.Sqrt(Vector128.Sum(sum)));
    }

    private static void ApplyPulses(SingleChannelElement sce, in Pulse pulse)
    {
        var offsets = sce.Ics.SwbOffset;
        int band = 0;
        for (int i = 0; i < pulse.Count; i++)
        {
            int pos = pulse.Pos[i];
            while (offsets[band + 1] <= pos) band++;
            if (band >= sce.Ics.MaxSfb) continue;
            float sf = sce.Scalefactors[band], co = sce.Coeffs[pos], ico = -pulse.Amp[i];
            if (sce.BandTypes[band] == BandType.Noise || sf == 0) continue;
            if (co != 0)
            {
                co /= sf;
                ico = co / MathF.Sqrt(MathF.Sqrt(MathF.Abs(co))) + (co > 0 ? -ico : ico);
            }
            sce.Coeffs[pos] = MathF.Cbrt(MathF.Abs(ico)) * ico * sf;
        }
    }
}
