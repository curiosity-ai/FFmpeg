// Port of libavfilter/af_astats.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class StatsFilter : AudioFilter
{
    private const int HistogramSize = 8192;

    [Flags]
    private enum M
    {
        DcOffset = 1, MinLevel = 2, MaxLevel = 4, MinDifference = 8, MaxDifference = 16, MeanDifference = 32, RmsDifference = 64, PeakLevel = 128, RmsLevel = 256, RmsPeak = 512, RmsTrough = 1024,
        CrestFactor = 1 << 11, FlatFactor = 1 << 12, PeakCount = 1 << 13, BitDepth = 1 << 14, DynamicRange = 1 << 15, ZeroCrossings = 1 << 16, ZeroCrossingsRate = 1 << 17, NumberOfSamples = 1 << 18,
        NaNs = 1 << 19, Infs = 1 << 20, Denormals = 1 << 21, NoiseFloor = 1 << 22, NoiseFloorCount = 1 << 23, Entropy = 1 << 24, AbsPeakCount = 1 << 25,
    }

    private sealed class Stats
    {
        public double Last, LastNonZero, MinNonZero, Sigma, Sigma2, Avg, MinSigma, MaxSigma, Min, Max, NMin, NMax, MinRun, MaxRun, MinRuns, MaxRuns, MinDiff, MaxDiff, Diff, Diff2, AbsPeak, Noise, Entropy;
        public ulong Mask0, Mask1, Mask2, Mask3, MinCount, MaxCount, AbsPeakCount, NoiseCount, ZeroRuns, Count, NaNs, Infs, Denormals;
        public double[] Window = [], Sorted = [];
        public ulong[] Histogram = new ulong[HistogramSize];
        public long LastInt;
        public int Front, Back, Pos;
    }

    private Stats[] _s = [];
    private int _window, _reset, _frames, _bits;
    private double _mult;
    private M _perChannel, _overall;
    private bool _meta, _used, _float;

    protected internal override bool MetadataOnly => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.S16, SampleFormat.S16P, SampleFormat.S32, SampleFormat.S32P, SampleFormat.S64, SampleFormat.S64P, SampleFormat.Flt, SampleFormat.FltP, SampleFormat.Dbl, SampleFormat.DblP);

    protected internal override void ConfigureOutput(Link o)
    {
        double length = Options.D("length");
        _window = (int)Math.Max(length * o.SampleRate + .5, 1);
        _mult = Math.Exp(-1 / length / o.SampleRate);
        (_perChannel, _overall, _meta, _reset) = ((M)Options.I("measure_perchannel"), (M)Options.I("measure_overall"), Options.B("metadata"), Options.I("reset"));
        _bits = o.SampleFormat.BytesPerSample * 8;
        _float = o.SampleFormat.ToPacked() is SampleFormat.Flt or SampleFormat.Dbl;
        _s = new Stats[o.Layout.Channels];
        for (int i = 0; i < _s.Length; i++) _s[i] = new() { Window = new double[_window], Sorted = new double[_window] };
        Reset();
    }

    private void Reset()
    {
        foreach (var p in _s)
        {
            p.Min = p.NMin = p.MinSigma = p.MinNonZero = p.MinDiff = double.MaxValue;
            p.Max = p.NMax = p.MaxSigma = double.MinValue;
            p.AbsPeak = p.MaxDiff = p.Sigma = p.Sigma2 = p.Avg = p.MinRun = p.MaxRun = p.MinRuns = p.MaxRuns = p.Diff = p.Diff2 = p.Entropy = 0;
            p.Mask0 = p.Mask1 = p.Mask3 = p.MinCount = p.MaxCount = p.AbsPeakCount = p.ZeroRuns = p.Count = p.NaNs = p.Infs = p.Denormals = p.NoiseCount = 0;
            p.Mask2 = ulong.MaxValue;
            p.Last = p.Noise = CMath.NaN;
            p.Pos = p.Front = p.Back = 0;
            Array.Clear(p.Window);
            Array.Clear(p.Histogram);
            Array.Fill(p.Sorted, -1.0);
        }
    }

    private interface IFormat
    {
        static abstract int Size { get; }
        static abstract double Norm { get; }
        static abstract double Load(ReadOnlySpan<byte> s, out long i);
    }
    private readonly struct S16 : IFormat
    {
        public static int Size => 2;
        public static double Norm => short.MaxValue;
        public static double Load(ReadOnlySpan<byte> s, out long i) => i = BinaryPrimitives.ReadInt16LittleEndian(s);
    }
    private readonly struct S32 : IFormat
    {
        public static int Size => 4;
        public static double Norm => int.MaxValue;
        public static double Load(ReadOnlySpan<byte> s, out long i) => i = BinaryPrimitives.ReadInt32LittleEndian(s);
    }
    private readonly struct S64 : IFormat
    {
        public static int Size => 8;
        public static double Norm => long.MaxValue;
        public static double Load(ReadOnlySpan<byte> s, out long i) => i = BinaryPrimitives.ReadInt64LittleEndian(s);
    }
    private readonly struct Flt : IFormat
    {
        public static int Size => 4;
        public static double Norm => 1;
        public static double Load(ReadOnlySpan<byte> s, out long i)
        {
            float v = BinaryPrimitives.ReadSingleLittleEndian(s);
            i = CMath.LlRint(v * 2147483648f);
            return v;
        }
    }
    private readonly struct Dbl : IFormat
    {
        public static int Size => 8;
        public static double Norm => 1;
        public static double Load(ReadOnlySpan<byte> s, out long i)
        {
            double v = BinaryPrimitives.ReadDoubleLittleEndian(s);
            i = CMath.LlRint(v * 9223372036854775808.0);
            return v;
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_reset > 0)
        {
            if (_frames >= _reset)
            {
                Reset();
                _frames = 0;
            }
            _frames++;
        }
        _used |= f.SampleCount > 0;
        for (int c = 0; c < _s.Length; c++)
            switch (f.SampleFormat.ToPacked())
            {
                case SampleFormat.S16: Update<S16>(_s[c], f, c); break;
                case SampleFormat.S32: Update<S32>(_s[c], f, c); break;
                case SampleFormat.S64: Update<S64>(_s[c], f, c); break;
                case SampleFormat.Flt: Update<Flt>(_s[c], f, c); break;
                default: Update<Dbl>(_s[c], f, c); break;
            }
        if (_meta) SetMetadata(f.Metadata ??= []);
        Send(0, f);
    }

    private void Update<T>(Stats p, Frame f, int c) where T : struct, IFormat
    {
        bool planar = f.SampleFormat.IsPlanar;
        ReadOnlySpan<byte> s = f.AudioData(planar ? c : 0);
        int step = planar ? T.Size : T.Size * _s.Length, i = planar ? 0 : c * T.Size;
        if (((_overall | _perChannel) & ~(M.MinLevel | M.MaxLevel | M.PeakLevel)) == 0)
        {
            double min = p.Min, max = p.Max;
            for (; i < s.Length; i += step)
            {
                double d = T.Load(s[i..], out _);
                if (d < min) min = d;
                if (d > max) max = d;
            }
            (p.Min, p.Max, p.NMin, p.NMax) = (min, max, min / T.Norm, max / T.Norm);
            return;
        }
        double k = 1.0 - _mult;
        for (; i < s.Length; i += step)
        {
            double d = T.Load(s[i..], out long v), nd = d / T.Norm, abs = Math.Abs(d);
            if (p.AbsPeak < abs) (p.AbsPeak, p.AbsPeakCount) = (abs, 1);
            else if (p.AbsPeak == abs) p.AbsPeakCount++;
            if (d < p.Min) (p.Min, p.NMin, p.MinRun, p.MinRuns, p.MinCount) = (d, nd, 1, 0, 1);
            else if (d == p.Min)
            {
                p.MinCount++;
                p.MinRun = d == p.Last ? p.MinRun + 1 : 1;
            }
            else if (p.Last == p.Min) p.MinRuns += p.MinRun * p.MinRun;
            if (d != 0 && abs < p.MinNonZero) p.MinNonZero = abs;
            if (d > p.Max) (p.Max, p.NMax, p.MaxRun, p.MaxRuns, p.MaxCount) = (d, nd, 1, 0, 1);
            else if (d == p.Max)
            {
                p.MaxCount++;
                p.MaxRun = d == p.Last ? p.MaxRun + 1 : 1;
            }
            else if (p.Last == p.Max) p.MaxRuns += p.MaxRun * p.MaxRun;
            if (d != 0)
            {
                if (d > 0 != p.LastNonZero > 0) p.ZeroRuns++;
                p.LastNonZero = d;
            }
            p.Sigma += nd;
            p.Sigma2 += nd * nd;
            p.Avg = p.Avg * _mult + k * nd * nd;
            if (!double.IsNaN(p.Last))
            {
                double diff = d - p.Last, ad = Math.Abs(diff);
                p.MinDiff = CMath.FFMin(p.MinDiff, ad);
                p.MaxDiff = CMath.FFMax(p.MaxDiff, ad);
                p.Diff += ad;
                p.Diff2 += diff * diff;
                p.Mask3 |= (ulong)(v ^ p.LastInt);
            }
            p.Mask0 |= (ulong)(v < 0 ? unchecked(-v) : v);
            p.Mask1 |= (ulong)v;
            p.Mask2 &= (ulong)v;
            p.LastInt = v;
            p.Last = d;
            double drop = p.Window[p.Pos];
            p.Window[p.Pos] = nd;
            p.Histogram[Math.Clamp((int)CMath.LlRint(CMath.Clip(Math.Abs(nd), 0.0, 1.0) * (HistogramSize - 1)), 0, HistogramSize - 1)]++;
            if (++p.Pos >= _window) p.Pos = 0;
            if (p.Count >= (ulong)_window)
            {
                p.MaxSigma = CMath.FFMax(p.MaxSigma, p.Avg);
                p.MinSigma = CMath.FFMin(p.MinSigma, p.Avg);
            }
            p.Count++;
            double noise = NoiseFloor(p.Sorted, Math.Abs(nd), Math.Abs(drop), ref p.Front, ref p.Back);
            if (p.Count >= (ulong)_window)
            {
                if (double.IsNaN(p.Noise) || noise < p.Noise) (p.Noise, p.NoiseCount) = (noise, 1);
                else if (noise == p.Noise) p.NoiseCount++;
            }
            if (!_float) continue;
            if (T.Size == 4 ? float.IsSubnormal((float)d) : double.IsSubnormal(d)) p.Denormals++;
            else if (double.IsNaN(d)) p.NaNs++;
            else if (double.IsInfinity(d)) p.Infs++;
        }
    }

    private static double NoiseFloor(double[] ss, double x, double px, ref int f, ref int b)
    {
        int front = f, back = b, n = ss.Length;
        bool empty = front == back && ss[front] == -1.0;
        if (!empty && px == ss[front])
        {
            ss[front] = -1.0;
            if (back != front && --front < 0) front = n - 1;
            empty = front == back;
        }
        if (!empty && x >= ss[front])
            while (true)
            {
                ss[front] = -1.0;
                if (back == front) { empty = true; break; }
                if (--front < 0) front = n - 1;
            }
        while (!empty && x >= ss[back])
        {
            ss[back] = -1.0;
            if (back == front) { empty = true; break; }
            if (++back >= n) back = 0;
        }
        if (!empty && --back < 0) back = n - 1;
        ss[back] = x;
        (f, b) = (front, back);
        return ss[front];
    }

    private static double Db(double x) => Math.Log10(x) * 20;

    private static double CalcEntropy(Stats p)
    {
        double e = 0;
        foreach (ulong h in p.Histogram)
        {
            double entry = h / (double)p.Count;
            if (entry > 1e-8) e += entry * Math.Log2(entry);
        }
        return -e / Math.Log2(HistogramSize);
    }

    private (int A, int B, int C, int D) Depth(ulong m0, ulong m1, ulong m2, ulong m3)
    {
        ulong used = _bits == 64 ? ulong.MaxValue : (1UL << _bits) - 1, a = m1 & ~m2;
        int c = _bits;
        for (int i = 0; i < _bits && (a & 1) == 0; i++, a >>= 1) c--;
        return (BitOperations.PopCount(m0 & used), BitOperations.PopCount(m1 & used), c, BitOperations.PopCount(m3 & used));
    }

    /// <summary>The statistics of all channels: per channel ones are handed to <paramref name="channel"/>.</summary>
    private Stats Total(bool print, Action<Stats, int> channel)
    {
        var t = new Stats { Min = double.MaxValue, NMin = double.MaxValue, MinDiff = double.MaxValue, MinSigma = double.MaxValue, Max = double.MinValue, NMax = double.MinValue, MaxSigma = double.MinValue, Mask2 = ulong.MaxValue };
        for (int c = 0; c < _s.Length; c++)
        {
            var p = _s[c];
            if (print && p.Count == 0 && !_used) continue;
            if (p.Count < (ulong)_window) p.MinSigma = p.MaxSigma = p.Sigma2 / p.Count;
            t.Min = CMath.FFMin(t.Min, p.Min);
            t.Max = CMath.FFMax(t.Max, p.Max);
            t.NMin = CMath.FFMin(t.NMin, p.NMin);
            t.NMax = CMath.FFMax(t.NMax, p.NMax);
            t.MinDiff = CMath.FFMin(t.MinDiff, p.MinDiff);
            t.MaxDiff = CMath.FFMax(t.MaxDiff, p.MaxDiff);
            t.Diff += p.Diff;
            t.Diff2 += p.Diff2;
            t.MinSigma = CMath.FFMin(t.MinSigma, p.MinSigma);
            t.MaxSigma = CMath.FFMax(t.MaxSigma, p.MaxSigma);
            t.Sigma2 += p.Sigma2;
            t.Noise = CMath.FFMax(t.Noise, p.Noise);
            t.NoiseCount += p.NoiseCount;
            p.Entropy = CalcEntropy(p);
            t.Entropy += p.Entropy;
            t.MinCount += p.MinCount;
            t.MaxCount += p.MaxCount;
            t.AbsPeakCount += p.AbsPeakCount;
            t.MinRuns += p.MinRuns;
            t.MaxRuns += p.MaxRuns;
            t.Mask0 |= p.Mask0;
            t.Mask1 |= p.Mask1;
            t.Mask2 &= p.Mask2;
            t.Mask3 |= p.Mask3;
            t.Count += p.Count;
            t.NaNs += p.NaNs;
            t.Infs += p.Infs;
            t.Denormals += p.Denormals;
            if (Math.Abs(p.Sigma) > Math.Abs(t.Sigma)) t.Sigma = p.Sigma;
            channel(p, c);
        }
        return t;
    }

    private void SetMetadata(Dictionary<string, string> d)
    {
        string prefix = "";
        void Set(M mask, M flag, string key, double v)
        {
            if ((mask & flag) != 0) d[prefix + key] = CFormat.F(v);
        }
        var m = _perChannel;
        var t = Total(false, (p, c) =>
        {
            prefix = $"lavfi.astats.{c + 1}.";
            Set(m, M.DcOffset, "DC_offset", p.Sigma / p.Count);
            Set(m, M.MinLevel, "Min_level", p.Min);
            Set(m, M.MaxLevel, "Max_level", p.Max);
            Set(m, M.MinDifference, "Min_difference", p.MinDiff);
            Set(m, M.MaxDifference, "Max_difference", p.MaxDiff);
            Set(m, M.MeanDifference, "Mean_difference", p.Diff / unchecked(p.Count - 1));
            Set(m, M.RmsDifference, "RMS_difference", Math.Sqrt(p.Diff2 / unchecked(p.Count - 1)));
            Set(m, M.PeakLevel, "Peak_level", Db(CMath.FFMax(-p.NMin, p.NMax)));
            Set(m, M.RmsLevel, "RMS_level", Db(Math.Sqrt(p.Sigma2 / p.Count)));
            Set(m, M.RmsPeak, "RMS_peak", Db(Math.Sqrt(p.MaxSigma)));
            Set(m, M.RmsTrough, "RMS_trough", Db(Math.Sqrt(p.MinSigma)));
            Set(m, M.CrestFactor, "Crest_factor", p.Sigma2 != 0 ? CMath.FFMax(-p.Min, p.Max) / Math.Sqrt(p.Sigma2 / p.Count) : 1);
            Set(m, M.FlatFactor, "Flat_factor", Db((p.MinRuns + p.MaxRuns) / (p.MinCount + p.MaxCount)));
            Set(m, M.PeakCount, "Peak_count", (float)(p.MinCount + p.MaxCount));
            Set(m, M.AbsPeakCount, "Peak_count", p.AbsPeakCount);
            Set(m, M.NoiseFloor, "Noise_floor", Db(p.Noise));
            Set(m, M.NoiseFloorCount, "Noise_floor_count", p.NoiseCount);
            Set(m, M.Entropy, "Entropy", p.Entropy);
            var (d0, d1, d2, d3) = Depth(p.Mask0, p.Mask1, p.Mask2, p.Mask3);
            Set(m, M.BitDepth, "Bit_depth", d0);
            Set(m, M.BitDepth, "Bit_depth2", d1);
            Set(m, M.BitDepth, "Bit_depth3", d2);
            Set(m, M.BitDepth, "Bit_depth4", d3);
            Set(m, M.DynamicRange, "Dynamic_range", Db(2 * CMath.FFMax(Math.Abs(p.Min), Math.Abs(p.Max)) / p.MinNonZero));
            Set(m, M.ZeroCrossings, "Zero_crossings", p.ZeroRuns);
            Set(m, M.ZeroCrossingsRate, "Zero_crossings_rate", p.ZeroRuns / (double)p.Count);
            if (!_float) return;
            Set(m, M.NaNs, "Number of NaNs", p.NaNs);
            Set(m, M.Infs, "Number of Infs", p.Infs);
            Set(m, M.Denormals, "Number of denormals", p.Denormals);
        });
        m = _overall;
        ulong n = (ulong)_s.Length;
        prefix = "lavfi.astats.Overall.";
        Set(m, M.DcOffset, "DC_offset", t.Sigma / (t.Count / n));
        Set(m, M.MinLevel, "Min_level", t.Min);
        Set(m, M.MaxLevel, "Max_level", t.Max);
        Set(m, M.MinDifference, "Min_difference", t.MinDiff);
        Set(m, M.MaxDifference, "Max_difference", t.MaxDiff);
        Set(m, M.MeanDifference, "Mean_difference", t.Diff / unchecked(t.Count - n));
        Set(m, M.RmsDifference, "RMS_difference", Math.Sqrt(t.Diff2 / unchecked(t.Count - n)));
        Set(m, M.PeakLevel, "Peak_level", Db(CMath.FFMax(-t.NMin, t.NMax)));
        Set(m, M.RmsLevel, "RMS_level", Db(Math.Sqrt(t.Sigma2 / t.Count)));
        Set(m, M.RmsPeak, "RMS_peak", Db(Math.Sqrt(t.MaxSigma)));
        Set(m, M.RmsTrough, "RMS_trough", Db(Math.Sqrt(t.MinSigma)));
        Set(m, M.FlatFactor, "Flat_factor", Db((t.MinRuns + t.MaxRuns) / (t.MinCount + t.MaxCount)));
        Set(m, M.PeakCount, "Peak_count", (float)(t.MinCount + t.MaxCount) / (double)n);
        Set(m, M.AbsPeakCount, "Abs_Peak_count", (float)t.AbsPeakCount / (double)n);
        Set(m, M.NoiseFloor, "Noise_floor", Db(t.Noise));
        Set(m, M.NoiseFloorCount, "Noise_floor_count", t.NoiseCount / (double)n);
        Set(m, M.Entropy, "Entropy", t.Entropy / n);
        var (o0, o1, o2, o3) = Depth(t.Mask0, t.Mask1, t.Mask2, t.Mask3);
        Set(m, M.BitDepth, "Bit_depth", o0);
        Set(m, M.BitDepth, "Bit_depth2", o1);
        Set(m, M.BitDepth, "Bit_depth3", o2);
        Set(m, M.BitDepth, "Bit_depth4", o3);
        Set(m, M.NumberOfSamples, "Number_of_samples", t.Count / n);
        prefix = "lavfi.astats.";
        if (!_float) return;
        Set(m, M.NaNs, "Number of NaNs", t.NaNs / (float)n);
        Set(m, M.Infs, "Number of Infs", t.Infs / (float)n);
        Set(m, M.Denormals, "Number of denormals", t.Denormals / (float)n);
    }

    public override void Dispose()
    {
        if (_s.Length == 0 || !Log.IsEnabled(LogLevel.Info)) return;
        void Print(M mask, M flag, string label, double v)
        {
            if ((mask & flag) != 0) Info($"{label}: {CFormat.F(v)}");
        }
        void Count(M mask, M flag, string label, ulong v)
        {
            if ((mask & flag) != 0) Info($"{label}: {v}");
        }
        var m = _perChannel;
        var t = Total(true, (p, c) =>
        {
            if (m != 0) Info($"Channel: {c + 1}");
            Print(m, M.DcOffset, "DC offset", p.Sigma / p.Count);
            Print(m, M.MinLevel, "Min level", p.Min);
            Print(m, M.MaxLevel, "Max level", p.Max);
            Print(m, M.MinDifference, "Min difference", p.MinDiff);
            Print(m, M.MaxDifference, "Max difference", p.MaxDiff);
            Print(m, M.MeanDifference, "Mean difference", p.Diff / unchecked(p.Count - 1));
            Print(m, M.RmsDifference, "RMS difference", Math.Sqrt(p.Diff2 / unchecked(p.Count - 1)));
            Print(m, M.PeakLevel, "Peak level dB", Db(CMath.FFMax(-p.NMin, p.NMax)));
            Print(m, M.RmsLevel, "RMS level dB", Db(Math.Sqrt(p.Sigma2 / p.Count)));
            Print(m, M.RmsPeak, "RMS peak dB", Db(Math.Sqrt(p.MaxSigma)));
            if (p.MinSigma != 1) Print(m, M.RmsTrough, "RMS through dB", Db(Math.Sqrt(p.MinSigma)));
            Print(m, M.CrestFactor, "Crest factor", p.Sigma2 != 0 ? CMath.FFMax(-p.NMin, p.NMax) / Math.Sqrt(p.Sigma2 / p.Count) : 1);
            Print(m, M.FlatFactor, "Flat factor", Db((p.MinRuns + p.MaxRuns) / (p.MinCount + p.MaxCount)));
            Count(m, M.PeakCount, "Peak count", p.MinCount + p.MaxCount);
            Count(m, M.AbsPeakCount, "Abs Peak count", p.AbsPeakCount);
            Print(m, M.NoiseFloor, "Noise floor dB", Db(p.Noise));
            Count(m, M.NoiseFloorCount, "Noise floor count", p.NoiseCount);
            Print(m, M.Entropy, "Entropy", p.Entropy);
            var (d0, d1, d2, d3) = Depth(p.Mask0, p.Mask1, p.Mask2, p.Mask3);
            if ((m & M.BitDepth) != 0) Info($"Bit depth: {d0}/{d1}/{d2}/{d3}");
            Print(m, M.DynamicRange, "Dynamic range", Db(2 * CMath.FFMax(Math.Abs(p.Min), Math.Abs(p.Max)) / p.MinNonZero));
            Count(m, M.ZeroCrossings, "Zero crossings", p.ZeroRuns);
            Print(m, M.ZeroCrossingsRate, "Zero crossings rate", p.ZeroRuns / (double)p.Count);
            if (!_float) return;
            Count(m, M.NaNs, "Number of NaNs", p.NaNs);
            Count(m, M.Infs, "Number of Infs", p.Infs);
            Count(m, M.Denormals, "Number of denormals", p.Denormals);
        });
        if (t.Count == 0 && !_used) return;
        m = _overall;
        ulong n = (ulong)_s.Length;
        if (m != 0) Info("Overall");
        Print(m, M.DcOffset, "DC offset", t.Sigma / (t.Count / n));
        Print(m, M.MinLevel, "Min level", t.Min);
        Print(m, M.MaxLevel, "Max level", t.Max);
        Print(m, M.MinDifference, "Min difference", t.MinDiff);
        Print(m, M.MaxDifference, "Max difference", t.MaxDiff);
        Print(m, M.MeanDifference, "Mean difference", t.Diff / unchecked(t.Count - n));
        Print(m, M.RmsDifference, "RMS difference", Math.Sqrt(t.Diff2 / unchecked(t.Count - n)));
        Print(m, M.PeakLevel, "Peak level dB", Db(CMath.FFMax(-t.NMin, t.NMax)));
        Print(m, M.RmsLevel, "RMS level dB", Db(Math.Sqrt(t.Sigma2 / t.Count)));
        Print(m, M.RmsPeak, "RMS peak dB", Db(Math.Sqrt(t.MaxSigma)));
        if (t.MinSigma != 1) Print(m, M.RmsTrough, "RMS through dB", Db(Math.Sqrt(t.MinSigma)));
        Print(m, M.FlatFactor, "Flat factor", Db((t.MinRuns + t.MaxRuns) / (t.MinCount + t.MaxCount)));
        Print(m, M.PeakCount, "Peak count", (t.MinCount + t.MaxCount) / (double)n);
        Print(m, M.AbsPeakCount, "Abs Peak count", t.AbsPeakCount / (double)n);
        Print(m, M.NoiseFloor, "Noise floor dB", Db(t.Noise));
        Print(m, M.NoiseFloorCount, "Noise floor count", t.NoiseCount / (double)n);
        Print(m, M.Entropy, "Entropy", t.Entropy / n);
        var (o0, o1, o2, o3) = Depth(t.Mask0, t.Mask1, t.Mask2, t.Mask3);
        if ((m & M.BitDepth) != 0) Info($"Bit depth: {o0}/{o1}/{o2}/{o3}");
        Count(m, M.NumberOfSamples, "Number of samples", t.Count / n);
        if (!_float) return;
        Print(m, M.NaNs, "Number of NaNs", t.NaNs / (float)n);
        Print(m, M.Infs, "Number of Infs", t.Infs / (float)n);
        Print(m, M.Denormals, "Number of denormals", t.Denormals / (float)n);
    }
}
