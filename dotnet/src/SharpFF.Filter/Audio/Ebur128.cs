// Port of libavfilter/ebur128.c (LGPL-2.1-or-later; based on libebur128, MIT).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Filter;

/// <summary>FFEBUR128State with the modes I, S, LRA and SAMPLE_PEAK for interleaved doubles.</summary>
internal sealed class Ebur128
{
    private const int Unused = 0, DualMono = 6;
    private static readonly double[] s_energies = Energies(), s_boundaries = Boundaries();

    private readonly int _channels, _frames, _in100ms;
    private readonly int[] _map;
    private readonly double[] _data, _peak;
    private readonly double[] _a = new double[5], _b = new double[5], _v = new double[5 * 5];
    private readonly int[] _blocks = new int[1000], _shortBlocks = new int[1000];
    private int _index, _needed, _shortCounter;

    private static double[] Energies()
    {
        var r = new double[1000];
        for (int i = 0; i < 1000; i++) r[i] = Math.Pow(10.0, (i / 10.0 - 69.95 + 0.691) / 10.0);
        return r;
    }

    private static double[] Boundaries()
    {
        var r = new double[1001];
        r[0] = Math.Pow(10.0, (-70.0 + 0.691) / 10.0);
        for (int i = 1; i < 1001; i++) r[i] = Math.Pow(10.0, (i / 10.0 - 70.0 + 0.691) / 10.0);
        return r;
    }

    public Ebur128(int channels, int rate, bool dualMono)
    {
        _channels = channels;
        _map = new int[channels];
        ReadOnlySpan<int> map = channels switch { 4 => [1, 2, 4, 5], 5 => [1, 2, 3, 4, 5], _ => [1, 2, 3, Unused, 4, 5] };
        for (int i = 0; i < channels; i++) _map[i] = i < map.Length ? map[i] : Unused;
        if (dualMono) _map[0] = DualMono;
        _peak = new double[channels];
        _in100ms = (rate + 5) / 10;
        int frames = rate * 3;
        if (frames % _in100ms != 0) frames += _in100ms - frames % _in100ms;
        _frames = frames;
        _data = new double[frames * channels];
        InitFilter(rate);
        _needed = _in100ms * 4;
    }

    private void InitFilter(double rate)
    {
        double f0 = 1681.974450955533, g = 3.999843853973347, q = 0.7071752369554196, k = Math.Tan(Math.PI * f0 / rate);
        double vh = Math.Pow(10.0, g / 20.0), vb = Math.Pow(vh, 0.4996667741545416), a0 = 1.0 + k / q + k * k;
        double pb0 = (vh + vb * k / q + k * k) / a0, pb1 = 2.0 * (k * k - vh) / a0, pb2 = (vh - vb * k / q + k * k) / a0;
        double pa1 = 2.0 * (k * k - 1.0) / a0, pa2 = (1.0 - k / q + k * k) / a0;
        f0 = 38.13547087602444;
        q = 0.5003270373238773;
        k = Math.Tan(Math.PI * f0 / rate);
        double ra1 = 2.0 * (k * k - 1.0) / (1.0 + k / q + k * k), ra2 = (1.0 - k / q + k * k) / (1.0 + k / q + k * k);
        const double rb0 = 1.0, rb1 = -2.0, rb2 = 1.0, pa0 = 1.0, ra0 = 1.0;
        _b[0] = pb0 * rb0;
        _b[1] = pb0 * rb1 + pb1 * rb0;
        _b[2] = pb0 * rb2 + pb1 * rb1 + pb2 * rb0;
        _b[3] = pb1 * rb2 + pb2 * rb1;
        _b[4] = pb2 * rb2;
        _a[0] = pa0 * ra0;
        _a[1] = pa0 * ra1 + pa1 * ra0;
        _a[2] = pa0 * ra2 + pa1 * ra1 + pa2 * ra0;
        _a[3] = pa1 * ra2 + pa2 * ra1;
        _a[4] = pa2 * ra2;
    }

    public double Peak(int channel) => _peak[channel];

    private void Filter(ReadOnlySpan<double> src)
    {
        int ch = _channels;
        var dst = _data.AsSpan(_index, src.Length);
        for (int c = 0; c < ch;)
        {
            if (c + 1 < ch && _map[c] is > Unused and < DualMono && _map[c + 1] is > Unused and < DualMono)
            {
                FilterPair(src, dst, c);
                c += 2;
                continue;
            }
            double max = 0;
            for (int i = c; i < src.Length; i += ch) max = Math.Abs(src[i]) > max ? Math.Abs(src[i]) : max;
            if (max > _peak[c]) _peak[c] = max;
            if (_map[c] != Unused) FilterOne(src, dst, c);
            c++;
        }
    }

    private static double Flush(double v) => Math.Abs(v) < 2.2250738585072014e-308 ? 0.0 : v;

    private void FilterOne(ReadOnlySpan<double> src, Span<double> dst, int c)
    {
        var s = _v.AsSpan((_map[c] == DualMono ? 0 : _map[c] - 1) * 5, 5);
        double v1 = s[1], v2 = s[2], v3 = s[3], v4 = s[4], a1 = _a[1], a2 = _a[2], a3 = _a[3], a4 = _a[4], b0 = _b[0], b1 = _b[1], b2 = _b[2], b3 = _b[3], b4 = _b[4];
        for (int i = c; i < src.Length; i += _channels)
        {
            double v0 = src[i] - a1 * v1 - a2 * v2 - a3 * v3 - a4 * v4;
            dst[i] = b0 * v0 + b1 * v1 + b2 * v2 + b3 * v3 + b4 * v4;
            (v4, v3, v2, v1) = (v3, v2, v1, v0);
        }
        (s[1], s[2], s[3], s[4]) = (Flush(v1), Flush(v2), Flush(v3), Flush(v4));
    }

    /// <summary>Two adjacent channels at once: the same operations in the same order in each lane.</summary>
    private void FilterPair(ReadOnlySpan<double> src, Span<double> dst, int c)
    {
        Span<double> s = _v.AsSpan((_map[c] - 1) * 5, 5), t = _v.AsSpan((_map[c + 1] - 1) * 5, 5);
        Vector128<double> v1 = Vector128.Create(s[1], t[1]), v2 = Vector128.Create(s[2], t[2]), v3 = Vector128.Create(s[3], t[3]), v4 = Vector128.Create(s[4], t[4]);
        Vector128<double> a1 = Vector128.Create(_a[1]), a2 = Vector128.Create(_a[2]), a3 = Vector128.Create(_a[3]), a4 = Vector128.Create(_a[4]);
        Vector128<double> b0 = Vector128.Create(_b[0]), b1 = Vector128.Create(_b[1]), b2 = Vector128.Create(_b[2]), b3 = Vector128.Create(_b[3]), b4 = Vector128.Create(_b[4]);
        var max = Vector128.Create(_peak[c], _peak[c + 1]);
        for (int i = c; i < src.Length; i += _channels)
        {
            var x = Vector128.Create(src.Slice(i, 2));
            var abs = Vector128.Abs(x);
            max = Vector128.ConditionalSelect(Vector128.GreaterThan(abs, max), abs, max);
            var v0 = x - a1 * v1 - a2 * v2 - a3 * v3 - a4 * v4;
            (b0 * v0 + b1 * v1 + b2 * v2 + b3 * v3 + b4 * v4).CopyTo(dst.Slice(i, 2));
            v4 = v3;
            v3 = v2;
            v2 = v1;
            v1 = v0;
        }
        (_peak[c], _peak[c + 1]) = (max[0], max[1]);
        (s[1], s[2], s[3], s[4]) = (Flush(v1[0]), Flush(v2[0]), Flush(v3[0]), Flush(v4[0]));
        (t[1], t[2], t[3], t[4]) = (Flush(v1[1]), Flush(v2[1]), Flush(v3[1]), Flush(v4[1]));
    }

    private static double Loudness(double energy) => 10 * Math.Log10(energy) - 0.691;

    private static int HistogramIndex(double energy)
    {
        int lo = 0, hi = 1000;
        do
        {
            int mid = (lo + hi) / 2;
            if (energy >= s_boundaries[mid]) lo = mid; else hi = mid;
        } while (hi - lo != 1);
        return lo;
    }

    /// <summary>ebur128_calc_gating_block: mean energy of the last frames.</summary>
    private double Energy(int frames)
    {
        double sum = 0;
        int end = _index, len = frames * _channels;
        ReadOnlySpan<double> first = end < len ? _data.AsSpan(0, end) : _data.AsSpan(end - len, len);
        ReadOnlySpan<double> second = end < len ? _data.AsSpan(_data.Length - (len - end)) : default;
        for (int c = 0; c < _channels;)
        {
            if (_map[c] == Unused) { c++; continue; }
            if (c + 1 < _channels && _map[c + 1] is > Unused and < DualMono && _map[c] != DualMono)
            {
                var s2 = Vector128<double>.Zero;
                Pair(first, c, _channels, ref s2);
                Pair(second, c, _channels, ref s2);
                sum += s2[0] * Weight(c);
                sum += s2[1] * Weight(c + 1);
                c += 2;
                continue;
            }
            double s = 0;
            for (int i = c; i < first.Length; i += _channels) s += first[i] * first[i];
            for (int i = c; i < second.Length; i += _channels) s += second[i] * second[i];
            sum += s * Weight(c);
            c++;
        }
        return sum / frames;

        static void Pair(ReadOnlySpan<double> d, int c, int step, ref Vector128<double> sum)
        {
            var s = sum;
            for (int i = c; i < d.Length; i += step)
            {
                var x = Vector128.Create(d.Slice(i, 2));
                s += x * x;
            }
            sum = s;
        }
    }

    private double Weight(int c) => _map[c] switch { 4 or 5 => 1.41, DualMono => 2.0, _ => 1.0 };

    public void Add(ReadOnlySpan<double> src)
    {
        while (!src.IsEmpty)
        {
            int frames = src.Length / _channels;
            if (frames < _needed)
            {
                Filter(src);
                _index += src.Length;
                _shortCounter += frames;
                _needed -= frames;
                return;
            }
            int n = _needed * _channels;
            Filter(src[..n]);
            src = src[n..];
            _index += n;
            double e = Energy(_in100ms * 4);
            if (e >= s_boundaries[0]) _blocks[HistogramIndex(e)]++;
            _shortCounter += _needed;
            if (_shortCounter == _in100ms * 30)
            {
                e = Energy(_in100ms * 30);
                if (e >= s_boundaries[0]) _shortBlocks[HistogramIndex(e)]++;
                _shortCounter = _in100ms * 20;
            }
            _needed = _in100ms;
            if (_index == _data.Length) _index = 0;
        }
    }

    private int Threshold(out double threshold)
    {
        int n = 0;
        double t = 0;
        for (int j = 0; j < 1000; j++)
        {
            t += _blocks[j] * s_energies[j];
            n += _blocks[j];
        }
        if (n != 0)
        {
            t /= n;
            t *= 0.1; // pow(10.0, -10.0 / 10.0)
        }
        threshold = t;
        return n;
    }

    private static int FirstBin(double energy)
    {
        if (energy < s_boundaries[0]) return 0;
        int i = HistogramIndex(energy);
        return energy > s_energies[i] ? i + 1 : i;
    }

    public double RelativeThreshold() => Threshold(out double t) == 0 ? -70.0 : Loudness(t);

    public double Global()
    {
        if (Threshold(out double t) == 0) return double.NegativeInfinity;
        double sum = 0;
        long n = 0;
        for (int j = FirstBin(t); j < 1000; j++)
        {
            sum += _blocks[j] * s_energies[j];
            n += _blocks[j];
        }
        return n == 0 ? double.NegativeInfinity : Loudness(sum / n);
    }

    public double ShortTerm()
    {
        double e = Energy(_in100ms * 30);
        return e <= 0.0 ? double.NegativeInfinity : Loudness(e);
    }

    /// <summary>EBU TECH 3342.</summary>
    public double Range()
    {
        long size = 0;
        double power = 0;
        for (int j = 0; j < 1000; j++)
        {
            size += _shortBlocks[j];
            power += _shortBlocks[j] * s_energies[j];
        }
        if (size == 0) return 0;
        power /= size;
        int index = FirstBin(0.01 * power); // pow(10.0, -20.0 / 10.0)
        size = 0;
        for (int j = index; j < 1000; j++) size += _shortBlocks[j];
        if (size == 0) return 0;
        long low = (long)((size - 1) * 0.1 + 0.5), high = (long)((size - 1) * 0.95 + 0.5);
        size = 0;
        int k = index;
        while (size <= low) size += _shortBlocks[k++];
        double l = s_energies[k - 1];
        while (size <= high) size += _shortBlocks[k++];
        return Loudness(s_energies[k - 1]) - Loudness(l);
    }
}
