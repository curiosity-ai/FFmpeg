// Port of libswresample/rematrix.c and x86/rematrix_init.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.SwResample;

/// <summary>Channel mixing coefficients [out * In + in] in all internal representations.</summary>
internal sealed class Rematrix
{
    private const double Sqrt1_2 = 0.70710678118654752440, Sqrt1_3 = 0.57735026918962576451, Sqrt2_3 = 0.81649658092772603273, Sqrt3_2 = 1.22474487139158904909;
    private const int FrontLeft = 0, FrontRight = 1, FrontCenter = 2, LowFrequency = 3, BackLeft = 4, BackRight = 5, FrontLeftOfCenter = 6, FrontRightOfCenter = 7,
        BackCenter = 8, SideLeft = 9, SideRight = 10, TopCenter = 11, TopFrontLeft = 12, TopFrontCenter = 13, TopFrontRight = 14, TopBackLeft = 15, TopBackCenter = 16,
        TopBackRight = 17, StereoLeft = 29, StereoRight = 30, LowFrequency2 = 35, TopSideLeft = 36, TopSideRight = 37, BottomFrontCenter = 38, BottomFrontLeft = 39,
        BottomFrontRight = 40, Named = 41;
    private const ulong CStereo = 3, CSurround = 7, CStereoDownmix = 3UL << StereoLeft,
        CBackCenter = 1UL << BackCenter, CBackLeft = 1UL << BackLeft, CBottomFrontCenter = 1UL << BottomFrontCenter, CBottomFrontLeft = 1UL << BottomFrontLeft,
        CFrontCenter = 1UL << FrontCenter, CFrontLeft = 1UL << FrontLeft, CFrontLeftOfCenter = 1UL << FrontLeftOfCenter, CLowFrequency = 1UL << LowFrequency,
        CLowFrequency2 = 1UL << LowFrequency2, CSideLeft = 1UL << SideLeft, CTopBackCenter = 1UL << TopBackCenter, CTopBackLeft = 1UL << TopBackLeft,
        CTopCenter = 1UL << TopCenter, CTopFrontCenter = 1UL << TopFrontCenter, CTopFrontLeft = 1UL << TopFrontLeft, CTopSideLeft = 1UL << TopSideLeft,
        CFrontRight = 1UL << FrontRight, CFrontRightOfCenter = 1UL << FrontRightOfCenter, CSideRight = 1UL << SideRight, CBackRight = 1UL << BackRight,
        CTopFrontRight = 1UL << TopFrontRight, CTopBackRight = 1UL << TopBackRight, CTopSideRight = 1UL << TopSideRight, CBottomFrontRight = 1UL << BottomFrontRight;

    public readonly int In, Out;
    /// <summary>s->matrix.</summary>
    public readonly double[] Dbl;
    public float[] Flt = [];
    /// <summary>17.15 coefficients: with the rounding error carried along the row (native_matrix) and plain (matrix32).</summary>
    public int[] Int = [], IntPlain = [];
    public int[] SimdCoef = [], SimdShift = [];
    public bool Clip;
    /// <summary>matrix_ch: inputs with a non zero coefficient for each output.</summary>
    public readonly int[][] Sources;
    /// <summary>The 5.1/7.1 to stereo downmix with symmetric coefficients (mix6to2, mix8to2).</summary>
    public readonly bool ToStereo;
    /// <summary>False when every output is a copy of one input, or silent; then <see cref="CopyMap"/> says which.</summary>
    public readonly bool Mixing;
    public readonly int[] CopyMap;

    public Rematrix(ChannelLayout inLayout, ChannelLayout outLayout, SampleFormat outFormat, ResamplerOptions o)
    {
        (In, Out) = (inLayout.Channels, outLayout.Channels);
        if (o.Matrix is { } custom)
        {
            if (custom.Length < In * Out) throw SharpFFException.InvalidArgument("rematrix coefficients missing");
            Dbl = custom[..(In * Out)];
        }
        else
        {
            double maxval = o.RematrixMaxValue > 0 ? o.RematrixMaxValue
                : outFormat.ToPacked() < SampleFormat.Flt || o.InternalFormat != SampleFormat.None && o.InternalFormat.ToPacked() < SampleFormat.Flt ? 1.0 : int.MaxValue;
            Dbl = Build(inLayout, outLayout, o.CenterMixLevel, o.SurroundMixLevel, o.LfeMixLevel, maxval, o.RematrixVolume, o.MatrixEncoding);
        }
        Sources = new int[Out][];
        CopyMap = new int[Out];
        for (int i = 0; i < Out; i++)
        {
            Sources[i] = [.. Enumerable.Range(0, In).Where(j => Dbl[i * In + j] != 0)];
            CopyMap[i] = Sources[i].Length == 0 ? -1 : Sources[i][0];
            Mixing |= Sources[i].Length > 1 || Sources[i].Length == 1 && Dbl[i * In + CopyMap[i]] != 1.0;
        }
        double M(int i, int j) => Dbl[i * In + j];
        ToStereo = outLayout == ChannelLayout.Stereo && (inLayout == s_5Point1 || inLayout == s_5Point1Back || inLayout == s_7Point1)
            && M(0, 2) == M(1, 2) && M(0, 3) == M(1, 3) && M(0, 1) == 0 && M(0, 5) == 0 && M(1, 0) == 0 && M(1, 4) == 0
            && (In == 6 || M(0, 7) == 0 && M(1, 6) == 0);
    }

    private static readonly ChannelLayout s_5Point1 = ChannelLayout.FromMask(0x60F), s_5Point1Back = ChannelLayout.FromMask(0x3F), s_7Point1 = ChannelLayout.FromMask(0x63F);

    /// <summary>swri_rematrix_init: quantises the matrix for the internal format.</summary>
    public void Quantize(SampleFormat format)
    {
        if (format == SampleFormat.DblP) return;
        if (format == SampleFormat.FltP)
        {
            Flt = Array.ConvertAll(Dbl, static d => (float)d);
            return;
        }
        Int = new int[Dbl.Length];
        IntPlain = Array.ConvertAll(Dbl, static d => (int)SampleConvert.Lrintf((float)(d * 32768)));
        SimdCoef = new int[Dbl.Length];
        SimdShift = new int[Dbl.Length];
        for (int i = 0; i < Out; i++)
        {
            double rem = 0;
            int sum = 0, max = 0;
            for (int j = i * In; j < (i + 1) * In; j++)
            {
                double target = Dbl[j] * 32768 + rem;
                Int[j] = (int)SampleConvert.Lrintf((float)target);
                rem += target - Int[j];
                sum += Math.Abs(Int[j]);
                max = Math.Max(max, Math.Abs(Int[j]));
            }
            Clip |= sum > 32768;
            int sh = Math.Max((max > 0 ? MathUtil.Log2((uint)max) : 0) - 14, 0);
            for (int j = i * In; j < (i + 1) * In; j++)
            {
                SimdCoef[j] = (short)((Int[j] + (1 << sh >> 1)) >> sh);
                SimdShift[j] = 15 - sh;
            }
        }
    }

    // ---- swr_build_matrix2 ----

    private static bool Even(ulong layout) => layout == 0 || (layout & (layout - 1)) != 0;

    private static ulong Subset(ChannelLayout l, ulong mask)
    {
        if (l.Order is ChannelOrder.Native or ChannelOrder.Ambisonic) return l.Mask & mask;
        ulong r = 0;
        foreach (int id in l.Map) if (id is >= 0 and < 64) r |= 1UL << id;
        return r & mask;
    }

    private static ChannelLayout CleanLayout(ChannelLayout l)
    {
        int used = l.Channels, idx = 0;
        if (l.Order == ChannelOrder.Custom && l.Channels > 1)
        {
            used = 0;
            for (int i = 0; i < l.Channels; i++)
                if (l.Map[i] != ChannelLayout.ChanUnused) { idx = i; used++; }
        }
        if (used != 1 || l.ChannelAt(idx) == FrontCenter) return l;
        if (l.Channels == 1) return ChannelLayout.Mono;
        int[] map = l.Map.ToArray();
        map[idx] = FrontCenter;
        return ChannelLayout.Custom(map);
    }

    private static ChannelLayout CleanDownmix(ChannelLayout l, ChannelLayout other)
    {
        if (Subset(l, ~0UL) != CStereoDownmix || Subset(other, CStereoDownmix) != 0) return l;
        return l.Order switch
        {
            ChannelOrder.Native => ChannelLayout.Stereo,
            ChannelOrder.Custom => ChannelLayout.Custom(Array.ConvertAll(l.Map.ToArray(), static id => id switch { StereoLeft => FrontLeft, StereoRight => FrontRight, _ => id })),
            _ => l,
        };
    }

    private static bool Sane(ChannelLayout l, bool mixed)
    {
        if (l.Channels > Resampler.MaxChannels) return false;
        if (l.Order == ChannelOrder.Custom)
        {
            foreach (int id in l.Map) if (id != ChannelLayout.ChanUnused && id is < 0 or >= 64) return false;
        }
        else if (l.Order != ChannelOrder.Native) return false;
        if (!mixed) return true;
        ulong mask = Subset(l, ~0UL);
        return (mask & CSurround) != 0 // at least one front speaker, and no asymmetric pairs
            && Even(mask & CStereo) && Even(mask & (CSideLeft | CSideRight)) && Even(mask & (CBackLeft | CBackRight))
            && Even(mask & (CFrontLeftOfCenter | CFrontRightOfCenter)) && Even(mask & (CTopFrontLeft | CTopFrontRight)) && Even(mask & (CTopBackLeft | CTopBackRight))
            && Even(mask & (CTopSideLeft | CTopSideRight)) && Even(mask & (CBottomFrontLeft | CBottomFrontRight));
    }

    private static SharpFFException Unsupported() => SharpFFException.InvalidArgument("unsupported channel layout conversion");

    public static double[] Build(ChannelLayout inLayout, ChannelLayout outLayout, double clev, double slev, double lfe, double maxval, double volume, MatrixEncoding encoding)
    {
        inLayout = CleanLayout(inLayout);
        outLayout = CleanLayout(outLayout);
        outLayout = CleanDownmix(outLayout, inLayout);
        inLayout = CleanDownmix(inLayout, outLayout);
        bool mixed = Subset(inLayout, ~0UL) != Subset(outLayout, ~0UL);
        if (!Sane(inLayout, mixed)) throw SharpFFException.InvalidArgument($"Input channel layout '{inLayout}' is not supported");
        if (!Sane(outLayout, mixed)) throw SharpFFException.InvalidArgument($"Output channel layout '{outLayout}' is not supported");

        int nIn = inLayout.Channels, nOut = outLayout.Channels;
        var result = new double[nIn * nOut];
        ulong inMask = Subset(inLayout, ~0UL), outMask = Subset(outLayout, ~0UL);
        double maxcoef = 0;
        var m = Named2D(inMask, outMask, clev, slev, lfe, encoding);
        for (int i = 0; i < 64; i++)
        {
            double sum = 0;
            int o = outLayout.IndexOf(i);
            if (o < 0) continue;
            for (int j = 0; j < 64; j++)
            {
                int n = inLayout.IndexOf(j);
                if (n < 0) continue;
                double v = i < Named && j < Named ? m[i, j] : i == j && (inMask & outMask & 1UL << i) != 0 ? 1 : 0;
                result[o * nIn + n] = v;
                sum += Math.Abs(v);
            }
            maxcoef = Math.Max(maxcoef, sum);
        }
        if (volume < 0) maxcoef = -volume;
        if (maxcoef > maxval || volume < 0)
        {
            maxcoef /= maxval;
            for (int i = 0; i < result.Length; i++) result[i] /= maxcoef;
        }
        if (volume > 0) for (int i = 0; i < result.Length; i++) result[i] *= volume;
        return result;
    }

    /// <summary>build_matrix for the channels that have mixing rules.</summary>
    private static double[,] Named2D(ulong inMask, ulong outMask, double clev, double slev, double lfe, MatrixEncoding encoding)
    {
        var m = new double[Named, Named];
        ulong unaccounted = inMask & ~outMask;
        for (int i = 0; i < Named; i++)
            if ((inMask & outMask & 1UL << i) != 0) m[i, i] = 1.0;

        if ((unaccounted & CFrontCenter) != 0) {
            if ((outMask & CStereo) == CStereo) {
                if ((inMask & CStereo) != 0) {
                    m[FrontLeft, FrontCenter] += clev;
                    m[FrontRight, FrontCenter] += clev;
                } else {
                    m[FrontLeft, FrontCenter] += Sqrt1_2;
                    m[FrontRight, FrontCenter] += Sqrt1_2;
                }
            } else
                throw Unsupported();
        }
        if ((unaccounted & CStereo) != 0) {
            if ((outMask & CFrontCenter) != 0) {
                m[FrontCenter, FrontLeft] += Sqrt1_2;
                m[FrontCenter, FrontRight] += Sqrt1_2;
                if ((inMask & CFrontCenter) != 0)
                    m[FrontCenter, FrontCenter] = clev * Math.Sqrt(2);
            } else
                throw Unsupported();
        }
        if ((unaccounted & CBackCenter) != 0) {
            if ((outMask & CBackLeft) != 0) {
                m[BackLeft, BackCenter] += Sqrt1_2;
                m[BackRight, BackCenter] += Sqrt1_2;
            } else if ((outMask & CSideLeft) != 0) {
                m[SideLeft, BackCenter] += Sqrt1_2;
                m[SideRight, BackCenter] += Sqrt1_2;
            } else if ((outMask & CFrontLeft) != 0) {
                if (encoding == MatrixEncoding.Dolby || encoding == MatrixEncoding.DolbyProLogic2) {
                    if ((unaccounted & (CBackLeft | CSideLeft)) != 0) {
                        m[FrontLeft, BackCenter] -= slev * Sqrt1_2;
                        m[FrontRight, BackCenter] += slev * Sqrt1_2;
                    } else {
                        m[FrontLeft, BackCenter] -= slev;
                        m[FrontRight, BackCenter] += slev;
                    }
                } else {
                    m[FrontLeft, BackCenter] += slev * Sqrt1_2;
                    m[FrontRight, BackCenter] += slev * Sqrt1_2;
                }
            } else if ((outMask & CFrontCenter) != 0) {
                m[FrontCenter, BackCenter] += slev * Sqrt1_2;
            } else
                throw Unsupported();
        }
        if ((unaccounted & CBackLeft) != 0) {
            if ((outMask & CBackCenter) != 0) {
                m[BackCenter, BackLeft] += Sqrt1_2;
                m[BackCenter, BackRight] += Sqrt1_2;
            } else if ((outMask & CSideLeft) != 0) {
                if ((inMask & CSideLeft) != 0) {
                    m[SideLeft, BackLeft] += Sqrt1_2;
                    m[SideRight, BackRight] += Sqrt1_2;
                } else {
                    m[SideLeft, BackLeft] += 1.0;
                    m[SideRight, BackRight] += 1.0;
                }
            } else if ((outMask & CFrontLeft) != 0) {
                if (encoding == MatrixEncoding.Dolby) {
                    m[FrontLeft, BackLeft] -= slev * Sqrt1_2;
                    m[FrontLeft, BackRight] -= slev * Sqrt1_2;
                    m[FrontRight, BackLeft] += slev * Sqrt1_2;
                    m[FrontRight, BackRight] += slev * Sqrt1_2;
                } else if (encoding == MatrixEncoding.DolbyProLogic2) {
                    m[FrontLeft, BackLeft] -= slev * Sqrt3_2;
                    m[FrontLeft, BackRight] -= slev * Sqrt1_2;
                    m[FrontRight, BackLeft] += slev * Sqrt1_2;
                    m[FrontRight, BackRight] += slev * Sqrt3_2;
                } else {
                    m[FrontLeft, BackLeft] += slev;
                    m[FrontRight, BackRight] += slev;
                }
            } else if ((outMask & CFrontCenter) != 0) {
                m[FrontCenter, BackLeft] += slev * Sqrt1_2;
                m[FrontCenter, BackRight] += slev * Sqrt1_2;
            } else
                throw Unsupported();
        }
        if ((unaccounted & CSideLeft) != 0) {
            if ((outMask & CBackLeft) != 0) {
                if ((inMask & CBackLeft) != 0) {
                    m[BackLeft, SideLeft] += Sqrt1_2;
                    m[BackRight, SideRight] += Sqrt1_2;
                } else {
                    m[BackLeft, SideLeft] += 1.0;
                    m[BackRight, SideRight] += 1.0;
                }
            } else if ((outMask & CBackCenter) != 0) {
                m[BackCenter, SideLeft] += Sqrt1_2;
                m[BackCenter, SideRight] += Sqrt1_2;
            } else if ((outMask & CFrontLeft) != 0) {
                if (encoding == MatrixEncoding.Dolby) {
                    m[FrontLeft, SideLeft] -= slev * Sqrt1_2;
                    m[FrontLeft, SideRight] -= slev * Sqrt1_2;
                    m[FrontRight, SideLeft] += slev * Sqrt1_2;
                    m[FrontRight, SideRight] += slev * Sqrt1_2;
                } else if (encoding == MatrixEncoding.DolbyProLogic2) {
                    m[FrontLeft, SideLeft] -= slev * Sqrt3_2;
                    m[FrontLeft, SideRight] -= slev * Sqrt1_2;
                    m[FrontRight, SideLeft] += slev * Sqrt1_2;
                    m[FrontRight, SideRight] += slev * Sqrt3_2;
                } else {
                    m[FrontLeft, SideLeft] += slev;
                    m[FrontRight, SideRight] += slev;
                }
            } else if ((outMask & CFrontCenter) != 0) {
                m[FrontCenter, SideLeft] += slev * Sqrt1_2;
                m[FrontCenter, SideRight] += slev * Sqrt1_2;
            } else
                throw Unsupported();
        }
        if ((unaccounted & CFrontLeftOfCenter) != 0) {
            if ((outMask & CFrontLeft) != 0) {
                m[FrontLeft, FrontLeftOfCenter] += 1.0;
                m[FrontRight, FrontRightOfCenter] += 1.0;
            } else if ((outMask & CFrontCenter) != 0) {
                m[FrontCenter, FrontLeftOfCenter] += Sqrt1_2;
                m[FrontCenter, FrontRightOfCenter] += Sqrt1_2;
            } else
                throw Unsupported();
        }
        if ((unaccounted & CTopFrontLeft) != 0) {
            if ((outMask & CTopFrontCenter) != 0) {
                m[TopFrontCenter, TopFrontLeft] += Sqrt1_2;
                m[TopFrontCenter, TopFrontRight] += Sqrt1_2;
                if ((inMask & CTopFrontCenter) != 0)
                    m[TopFrontCenter, TopFrontCenter] = clev * Math.Sqrt(2);
            } else if ((outMask & CFrontLeft) != 0) {
                m[FrontLeft, TopFrontLeft] += 1.0;
                m[FrontRight, TopFrontRight] += 1.0;
            } else if ((outMask & CFrontCenter) != 0) {
                m[FrontCenter, TopFrontLeft] += Sqrt1_2;
                m[FrontCenter, TopFrontRight] += Sqrt1_2;
            } else
                throw Unsupported();
        }
        if ((unaccounted & CTopFrontCenter) != 0) {
            if ((outMask & CTopFrontLeft) != 0) {
                m[TopFrontLeft, TopFrontCenter] += Sqrt1_2;
                m[TopFrontRight, TopFrontCenter] += Sqrt1_2;
            } else if ((outMask & CFrontCenter) != 0) {
                m[FrontCenter, TopFrontCenter] += 1.0;
            } else if ((outMask & CFrontLeft) != 0) {
                m[FrontLeft, TopFrontCenter] += clev;
                m[FrontRight, TopFrontCenter] += clev;
            } else
                throw Unsupported();
        }
        if ((unaccounted & CTopBackLeft) != 0) {
            if ((outMask & CTopBackCenter) != 0) {
                m[TopBackCenter, TopBackLeft] += Sqrt1_2;
                m[TopBackCenter, TopBackRight] += Sqrt1_2;
            } else if ((outMask & CTopFrontLeft) != 0) {
                m[TopFrontLeft, TopBackLeft] += Sqrt1_2;
                m[TopFrontRight, TopBackRight] += Sqrt1_2;
            } else if ((outMask & CBackLeft) != 0) {
                m[BackLeft, TopBackLeft] += 1.0;
                m[BackRight, TopBackRight] += 1.0;
            } else if ((outMask & CSideLeft) != 0) {
                m[SideLeft, TopBackLeft] += 1.0;
                m[SideRight, TopBackRight] += 1.0;
            } else if ((outMask & CFrontLeft) != 0) {
                m[FrontLeft, TopBackLeft] += slev;
                m[FrontRight, TopBackRight] += slev;
            } else if ((outMask & CFrontCenter) != 0) {
                m[FrontCenter, TopBackLeft] += slev * Sqrt1_2;
                m[FrontCenter, TopBackRight] += slev * Sqrt1_2;
            } else
                throw Unsupported();
        }
        if ((unaccounted & CTopBackCenter) != 0) {
            if ((outMask & CTopBackLeft) != 0) {
                m[TopBackLeft, TopBackCenter] += Sqrt1_2;
                m[TopBackRight, TopBackCenter] += Sqrt1_2;
            } else if ((outMask & CBackLeft) != 0) {
                m[BackLeft, TopBackCenter] += Sqrt1_2;
                m[BackRight, TopBackCenter] += Sqrt1_2;
            } else if ((outMask & CSideLeft) != 0) {
                m[SideLeft, TopBackCenter] += Sqrt1_2;
                m[SideRight, TopBackCenter] += Sqrt1_2;
            } else if ((outMask & CFrontLeft) != 0) {
                m[FrontLeft, TopBackCenter] += 0.5;
                m[FrontRight, TopBackCenter] += 0.5;
            } else if ((outMask & CFrontCenter) != 0)
                m[FrontCenter, TopBackCenter] += 0.5;
            else
                throw Unsupported();
        }
        if ((unaccounted & CTopSideLeft) != 0) {
            if ((outMask & (CTopFrontLeft | CTopBackCenter)) == (CTopFrontLeft | CTopBackCenter)) {
                m[TopFrontLeft, TopSideLeft] += Sqrt2_3;
                m[TopFrontRight, TopSideRight] += Sqrt2_3;
                m[TopBackCenter, TopSideLeft] += Sqrt1_3;
                m[TopBackCenter, TopSideRight] += Sqrt1_3;
            } else if ((outMask & (CTopFrontLeft | CTopBackLeft)) == (CTopFrontLeft | CTopBackLeft)) {
                m[TopFrontLeft, TopSideLeft] += Sqrt1_2;
                m[TopFrontRight, TopSideRight] += Sqrt1_2;
                m[TopBackLeft, TopSideLeft] += Sqrt1_2;
                m[TopBackRight, TopSideRight] += Sqrt1_2;
            } else if ((outMask & CTopFrontLeft) != 0 &&
                       ((outMask & (CBackLeft | CSideLeft)) != 0)) {
                m[TopFrontLeft, TopSideLeft] += Sqrt1_2;
                m[TopFrontRight, TopSideRight] += Sqrt1_2;
                if ((outMask & CBackLeft) != 0) {
                    m[BackLeft, TopSideLeft] += Sqrt1_2;
                    m[BackRight, TopSideRight] += Sqrt1_2;
                } else if ((outMask & CSideLeft) != 0) {
                    m[SideLeft, TopSideLeft] += Sqrt1_2;
                    m[SideRight, TopSideRight] += Sqrt1_2;
                }
            } else if ((outMask & CSideLeft) != 0) {
                m[SideLeft, TopSideLeft] += 1.0;
                m[SideRight, TopSideRight] += 1.0;
            } else if ((outMask & CFrontLeft) != 0) {
                m[FrontLeft, TopSideLeft] += slev;
                m[FrontRight, TopSideRight] += slev;
                if ((outMask & CBackLeft) != 0) {
                    m[BackLeft, TopSideLeft] += Sqrt1_2;
                    m[BackRight, TopSideRight] += Sqrt1_2;
                }
            } else if ((outMask & CFrontCenter) != 0) {
                m[FrontCenter, TopSideLeft] += slev * Sqrt1_2;
                m[FrontCenter, TopSideRight] += slev * Sqrt1_2;
            } else
                throw Unsupported();
        }
        if ((unaccounted & CTopCenter) != 0) {
            if ((outMask & (CTopFrontLeft | CTopBackLeft)) == (CTopFrontLeft | CTopBackLeft)) {
                m[TopFrontLeft, TopCenter] += 0.5;
                m[TopFrontRight, TopCenter] += 0.5;
                m[TopBackLeft, TopCenter] += 0.5;
                m[TopBackRight, TopCenter] += 0.5;
            } else if ((outMask & (CTopFrontLeft | CTopBackCenter)) == (CTopFrontLeft | CTopBackCenter)) {
                m[TopFrontLeft, TopCenter] += Sqrt1_3;
                m[TopFrontRight, TopCenter] += Sqrt1_3;
                m[TopBackCenter, TopCenter] += Sqrt1_3;
            } else if ((outMask & CTopFrontLeft) != 0 && (outMask & (CBackLeft | CSideLeft)) != 0) {
                m[TopFrontLeft, TopCenter] += 0.5;
                m[TopFrontRight, TopCenter] += 0.5;
                if ((outMask & CBackLeft) != 0) {
                    m[BackLeft, TopCenter] += 0.5;
                    m[BackRight, TopCenter] += 0.5;
                } else if ((outMask & CSideLeft) != 0) {
                    m[SideLeft, TopCenter] += 0.5;
                    m[SideRight, TopCenter] += 0.5;
                }
            } else if ((outMask & CFrontLeft) != 0) {
                m[FrontLeft, TopCenter] += 0.5;
                m[FrontRight, TopCenter] += 0.5;
                if ((outMask & CBackLeft) != 0) {
                    m[BackLeft, TopCenter] += 0.5;
                    m[BackRight, TopCenter] += 0.5;
                } else if ((outMask & CSideLeft) != 0) {
                    m[SideLeft, TopCenter] += 0.5;
                    m[SideRight, TopCenter] += 0.5;
                }
            } else if ((outMask & CFrontCenter) != 0) {
                m[FrontCenter, TopCenter] += 0.5;
            } else
                throw Unsupported();
        }
        if ((unaccounted & CBottomFrontCenter) != 0) {
            if ((outMask & CFrontCenter) != 0) {
                m[FrontCenter, BottomFrontCenter] += 1.0;
            } else if ((outMask & CFrontLeft) != 0) {
                m[FrontLeft, BottomFrontCenter] += clev;
                m[FrontRight, BottomFrontCenter] += clev;
            } else
                throw Unsupported();
        }
        if ((unaccounted & CBottomFrontLeft) != 0) {
            if ((outMask & CBottomFrontCenter) != 0) {
                m[BottomFrontCenter, BottomFrontLeft] += Sqrt1_2;
                m[BottomFrontCenter, BottomFrontRight] += Sqrt1_2;
                if ((inMask & CBottomFrontCenter) != 0)
                    m[BottomFrontCenter, BottomFrontCenter] = clev * Math.Sqrt(2);
            } else if ((outMask & CFrontLeft) != 0) {
                m[FrontLeft, BottomFrontLeft] += 1.0;
                m[FrontRight, BottomFrontRight] += 1.0;
            } else if ((outMask & CFrontCenter) != 0) {
                m[FrontCenter, BottomFrontLeft] += Sqrt1_2;
                m[FrontCenter, BottomFrontRight] += Sqrt1_2;
            } else
                throw Unsupported();
        }
        if ((unaccounted & CLowFrequency) != 0) {
            if ((outMask & CFrontCenter) != 0) {
                m[FrontCenter, LowFrequency] += lfe;
            } else if ((outMask & CFrontLeft) != 0) {
                m[FrontLeft, LowFrequency] += lfe * Sqrt1_2;
                m[FrontRight, LowFrequency] += lfe * Sqrt1_2;
            } else
                throw Unsupported();
        }
        if ((unaccounted & CLowFrequency2) != 0) {
            if ((outMask & CLowFrequency) != 0) {
                m[LowFrequency, LowFrequency2] += Sqrt1_2;
            } else if ((outMask & CFrontCenter) != 0) {
                m[FrontCenter, LowFrequency2] += lfe;
            } else if ((outMask & CFrontLeft) != 0) {
                m[FrontLeft, LowFrequency2] += lfe * Sqrt1_2;
                m[FrontRight, LowFrequency2] += lfe * Sqrt1_2;
            } else
                throw Unsupported();
        }
        return m;
    }
}
