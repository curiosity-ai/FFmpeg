// Port of libswresample/resample.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.SwResample;

/// <summary>ResampleContext: polyphase filter bank and the position in it.</summary>
internal sealed class FilterBank<T, TOps> where T : unmanaged where TOps : ISampleOps<T>
{
    public T[] Filter = [];
    public int FilterLength, FilterAlloc, IdealDstIncr, DstIncr, DstIncrDiv, DstIncrMod, Index, Frac, SrcIncr, CompensationDistance, PhaseCount;
    public readonly bool Linear;
    private readonly int _phaseCountCompensation;
    private readonly double _factor, _kaiserBeta;
    private readonly FilterType _type;

    public FilterBank(int outRate, int inRate, ResamplerOptions o)
    {
        double cutoff = o.Cutoff != 0 ? o.Cutoff : 0.97;
        if (o.PhaseShift is < 0 or > 24 || o.FilterSize < 0 || cutoff is not (> 0 and <= 1)) throw SharpFFException.InvalidArgument("invalid resampler options");
        _factor = Math.Min(outRate * cutoff / inRate, 1.0);
        int phaseCount = 1 << o.PhaseShift;
        _phaseCountCompensation = phaseCount;
        if (o.FilterSize / _factor > int.MaxValue / 256) throw SharpFFException.InvalidArgument("Filter length too large");
        FilterLength = Math.Max((int)Math.Ceiling(o.FilterSize / _factor), 1);
        if (FilterLength > 1) FilterLength = MathUtil.Align(FilterLength, 2);
        if (o.ExactRational)
        {
            int exact = Rational.Reduce(outRate, inRate).Num;
            if (exact <= phaseCount)
            {
                _phaseCountCompensation = exact * (phaseCount / exact);
                phaseCount = exact;
            }
        }
        PhaseCount = phaseCount;
        Linear = o.LinearInterpolation;
        (_type, _kaiserBeta) = (o.FilterType, o.KaiserBeta);
        FilterAlloc = MathUtil.Align(FilterLength, 8);
        Filter = Build(phaseCount);
        if (!Rational.Reduce(out var r, outRate, inRate * (long)phaseCount, int.MaxValue / 2)) throw SharpFFException.InvalidArgument("unsupported sample rate ratio");
        SetIncrements(r);
        Index = -phaseCount * ((FilterLength - 1) / 2);
    }

    private void SetIncrements(Rational r)
    {
        (SrcIncr, DstIncr) = (r.Num, r.Den);
        while (DstIncr < 1 << 20 && SrcIncr < 1 << 20) { DstIncr *= 2; SrcIncr *= 2; }
        IdealDstIncr = DstIncr;
        UpdateDivMod();
    }

    private void UpdateDivMod() => (DstIncrDiv, DstIncrMod) = (DstIncr / SrcIncr, DstIncr % SrcIncr);

    private T[] Build(int phaseCount)
    {
        if ((long)FilterAlloc * (phaseCount + 1) > 1 << 28) throw SharpFFException.InvalidArgument("resampler filter bank too large");
        var bank = new T[FilterAlloc * (phaseCount + 1)];
        BuildFilter(bank, phaseCount);
        bank.AsSpan(0, FilterAlloc - 1).CopyTo(bank.AsSpan(FilterAlloc * phaseCount + 1));
        bank[FilterAlloc * phaseCount] = bank[FilterAlloc - 1];
        return bank;
    }

    private void BuildFilter(T[] filter, int phaseCount)
    {
        int tapCount = FilterLength, alloc = FilterAlloc;
        int phNb = phaseCount % 2 != 0 ? phaseCount : phaseCount / 2 + 1;
        var tab = new double[tapCount + 1];
        var sinLut = new double[phNb];
        int center = (tapCount - 1) / 2;
        double norm = 0, factor = Math.Min(_factor, 1.0);
        if (factor == 1.0)
            for (int ph = 0; ph < phNb; ph++) sinLut[ph] = Math.Sin(Math.PI * ph / phaseCount) * ((center & 1) != 0 ? 1 : -1);
        for (int ph = 0; ph < phNb; ph++)
        {
            double s = sinLut[ph];
            for (int i = 0; i < tapCount; i++)
            {
                double x = Math.PI * ((double)(i - center) - (double)ph / phaseCount) * factor, y, w, t;
                if (x == 0) y = 1.0;
                else if (factor == 1.0) y = s / x;
                else y = Math.Sin(x) / x;
                switch (_type)
                {
                    case FilterType.Cubic:
                        const float d = -0.5f;
                        x = Math.Abs(((double)(i - center) - (double)ph / phaseCount) * factor);
                        if (x < 1.0) y = 1 - 3 * x * x + 2 * x * x * x + d * (-x * x + x * x * x);
                        else y = d * (-4 + 8 * x - 5 * x * x + x * x * x);
                        break;
                    case FilterType.BlackmanNuttall:
                        w = 2.0 * x / (factor * tapCount);
                        t = -Math.Cos(w);
                        y *= 0.3635819 - 0.4891775 * t + 0.1365995 * (2 * t * t - 1) - 0.0106411 * (4 * t * t * t - 3 * t);
                        break;
                    default:
                        w = 2.0 * x / (factor * tapCount * Math.PI);
                        y *= BesselI0(_kaiserBeta * Math.Sqrt(Math.Max(1 - w * w, 0)));
                        break;
                }
                tab[i] = y;
                s = -s;
                if (ph == 0) norm += y;
            }
            for (int i = 0; i < tapCount; i++) filter[ph * alloc + i] = TOps.Coefficient(tab[i], norm);
            if (phaseCount % 2 != 0) continue;
            for (int i = 0; i < tapCount; i++) filter[(phaseCount - ph) * alloc + tapCount - 1 - i] = filter[ph * alloc + i];
        }
    }

    /// <summary>av_bessel_i0.</summary>
    private static double BesselI0(double x)
    {
        if (x == 0) return 1.0;
        x = Math.Abs(x);
        if (x <= 15)
        {
            double y = x * x;
            return Poly(
            [
                -2.2335582639474375249e+15, -5.5050369673018427753e+14, -3.2940087627407749166e+13, -8.4925101247114157499e+11, -1.1912746104985237192e+10,
                -1.0313066708737980747e+08, -5.9545626019847898221e+05, -2.4125195876041896775e+03, -7.0935347449210549190e+00, -1.5453977791786851041e-02,
                -2.5172644670688975051e-05, -3.0517226450451067446e-08, -2.6843448573468483278e-11, -1.5982226675653184646e-14, -5.2487866627945699800e-18,
            ], y) / Poly([-2.2335582639474375245e+15, 7.8858692566751002988e+12, -1.2207067397808979846e+10, 1.0377081058062166144e+07, -4.8527560179962773045e+03, 1.0], y);
        }
        else
        {
            double y = 1 / x - 1.0 / 15;
            double r = Poly(
            [
                -2.2210262233306573296e-04, 1.3067392038106924055e-02, -4.4700805721174453923e-01, 5.5674518371240761397e+00, -2.3517945679239481621e+01,
                3.1611322818701131207e+01, -9.6090021968656180000e+00,
            ], y) / Poly(
            [
                -5.5194330231005480228e-04, 3.2547697594819615062e-02, -1.1151759188741312645e+00, 1.3982595353892851542e+01, -6.0228002066743340583e+01,
                8.5539563258012929600e+01, -3.1446690275135491500e+01, 1.0,
            ], y);
            return Math.Exp(x) / Math.Sqrt(x) * r;
        }
    }

    private static double Poly(ReadOnlySpan<double> c, double x)
    {
        double sum = c[^1];
        for (int i = c.Length - 2; i >= 0; i--) { sum *= x; sum += c[i]; }
        return sum;
    }

    /// <summary>set_compensation.</summary>
    public void SetCompensation(int sampleDelta, int distance)
    {
        if (distance != 0 && sampleDelta != 0) RebuildForCompensation();
        CompensationDistance = distance;
        DstIncr = distance != 0 ? (int)(IdealDstIncr - IdealDstIncr * (long)sampleDelta / distance) : IdealDstIncr;
        UpdateDivMod();
    }

    private void RebuildForCompensation()
    {
        int phaseCount = _phaseCountCompensation;
        if (phaseCount == PhaseCount) return;
        var bank = Build(phaseCount);
        if (!Rational.Reduce(out var r, SrcIncr, DstIncr * (long)(phaseCount / PhaseCount), int.MaxValue / 2)) throw SharpFFException.InvalidArgument("unsupported compensation");
        SetIncrements(r);
        Index *= phaseCount / PhaseCount;
        PhaseCount = phaseCount;
        Filter = bank;
    }

    /// <summary>multiple_resample. Sources need 7 readable elements after srcSize. Returns the number of output samples.</summary>
    public int Resample(Channel<T>[] dst, int dstSize, Channel<T>[] src, int srcSize, int channels, out int consumed)
    {
        if (CompensationDistance != 0) dstSize = Math.Min(dstSize, CompensationDistance);
        srcSize = (int)Math.Min(srcSize, long.MaxValue / 2 / PhaseCount / SrcIncr);
        consumed = 0;
        if (FilterLength == 1 && PhaseCount == 1)
        {
            long index2 = (1L << 32) * Frac / SrcIncr + (1L << 32) * Index + 1;
            long incr = (1L << 32) * DstIncr / SrcIncr + 1;
            int newSize = (int)((srcSize * (long)SrcIncr - Frac + DstIncr - 1) / DstIncr);
            dstSize = Math.Max(Math.Min(dstSize, newSize), 0);
            if (dstSize > 0)
            {
                for (int c = 0; c < channels; c++)
                {
                    var d = dst[c].Span(dstSize);
                    var s = src[c].ToEnd;
                    long pos = index2;
                    for (int i = 0; i < d.Length; i++) { d[i] = s[(int)(pos >> 32)]; pos += incr; }
                }
                long f = Frac + dstSize * (long)DstIncrMod;
                consumed = Index + dstSize * DstIncrDiv + (int)(f / SrcIncr);
                Frac = (int)(f % SrcIncr);
                Index = 0;
            }
        }
        else
        {
            long endIndex = (1L + srcSize - FilterLength) * PhaseCount;
            long deltaFrac = (endIndex - Index) * SrcIncr - Frac;
            int deltaN = (int)((deltaFrac + DstIncr - 1) / DstIncr);
            dstSize = Math.Max(Math.Min(dstSize, deltaN), 0);
            if (dstSize > 0)
            {
                bool linear = Linear && (Frac != 0 || DstIncrMod != 0);
                for (int c = 0; c < channels; c++)
                {
                    var d = dst[c].Span(dstSize);
                    consumed = linear ? TOps.ResampleLinear(this, d, src[c].ToEnd, c == channels - 1) : TOps.ResampleCommon(this, d, src[c].ToEnd, c == channels - 1);
                }
            }
        }
        if (CompensationDistance != 0)
        {
            CompensationDistance -= dstSize;
            if (CompensationDistance == 0) { DstIncr = IdealDstIncr; UpdateDivMod(); }
        }
        return dstSize;
    }
}

/// <summary>One channel of an AudioData: a position in a (shared) sample array.</summary>
internal struct Channel<T>(T[] array, int offset)
{
    public T[] Array = array;
    public int Offset = offset;
    public readonly Span<T> Span(int n) => Array.AsSpan(Offset, n);
    public readonly Span<T> ToEnd => Array.AsSpan(Offset);
}
