// Port of libavfilter/vf_psnr.c, vf_ssim.c, vf_identity.c and vf_corr.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class PsnrFilter : CompareFilter
{
    private readonly double[] _weight = new double[4], _total = new double[4], _mse = new double[4];
    private int _averageMax;
    private double _sum, _min = double.PositiveInfinity, _max = double.NegativeInfinity;
    private string[] _mseKeys = [], _psnrKeys = [];
    private bool _header;

    protected internal override void Init()
    {
        base.Init();
        if (Stats != null && Options.I("stats_version") < 2 && Options.B("output_max")) throw Invalid("stats_add_max was specified but stats_version < 2.");
    }

    protected internal override void ConfigureOutput(Link o)
    {
        base.ConfigureOutput(o);
        Letters = Letters.ToLowerInvariant();
        uint sum = 0;
        for (int i = 0; i < Components; i++) sum += (uint)(PlaneW(i) * PlaneH(i));
        double avg = 0;
        for (int i = 0; i < Components; i++)
        {
            _weight[i] = (double)PlaneH(i) * PlaneW(i) / sum;
            avg += Max[i] * _weight[i];
        }
        _averageMax = Round(avg);
        _mseKeys = [.. Letters.Select(static c => "lavfi.psnr.mse." + c)];
        _psnrKeys = [.. Letters.Select(static c => "lavfi.psnr.psnr." + c)];
    }

    private static double Psnr(double mse, long frames, int max) => 10.0 * Math.Log10((uint)max * (uint)max / (mse / frames));

    protected override void Compare(Frame f, Frame r)
    {
        double mse = 0;
        for (int p = 0; p < Components; p++)
        {
            int w = PlaneW(p), h = PlaneH(p);
            ulong sum = 0;
            for (int y = 0; y < h; y++) sum += Depth <= 8 ? QualityMath.Sse8(f.Row(p, y, w), r.Row(p, y, w)) : QualityMath.Sse16(f.Row(p, y, 2 * w), r.Row(p, y, 2 * w));
            _mse[p] = sum / ((double)w * h);
        }
        for (int p = 0; p < Components; p++)
        {
            mse += _mse[p] * _weight[p];
            _total[p] += _mse[p];
        }
        _min = Math.Min(_min, mse);
        _max = Math.Max(_max, mse);
        _sum += mse;
        Count++;
        for (int j = 0; j < Components; j++)
        {
            int c = Plane(j);
            Meta(f, _mseKeys[j], CFloat((float)_mse[c]));
            Meta(f, _psnrKeys[j], CFloat((float)Psnr(_mse[c], 1, Max[c])));
        }
        Meta(f, "lavfi.psnr.mse_avg", CFloat((float)mse));
        Meta(f, "lavfi.psnr.psnr_avg", CFloat((float)Psnr(mse, 1, _averageMax)));
        if (Stats is not { } s) return;
        int version = Options.I("stats_version");
        bool max = Options.B("output_max");
        if (version == 2 && !_header)
        {
            string l = Letters[..Components];
            s.Write("psnr_log_version:2 fields:n,mse_avg" + string.Concat(l.Select(static c => ",mse_" + c)) + ",psnr_avg" + string.Concat(l.Select(static c => ",psnr_" + c)));
            if (max) s.Write(",max_avg" + string.Concat(l.Select(static c => ",max_" + c)));
            s.Write("\n");
            _header = true;
        }
        s.Write($"n:{Count} mse_avg:{CFloat(mse, 2)} ");
        for (int j = 0; j < Components; j++) s.Write($"mse_{Letters[j]}:{CFloat(_mse[Plane(j)], 2)} ");
        s.Write($"psnr_avg:{CFloat(Psnr(mse, 1, _averageMax), 2)} ");
        for (int j = 0; j < Components; j++) s.Write($"psnr_{Letters[j]}:{CFloat(Psnr(_mse[Plane(j)], 1, Max[Plane(j)]), 2)} ");
        if (version == 2 && max)
        {
            s.Write($"max_avg:{_averageMax} ");
            for (int j = 0; j < Components; j++) s.Write($"max_{Letters[j]}:{Max[Plane(j)]} ");
        }
        s.Write("\n");
    }

    protected override void Summary()
    {
        string s = "PSNR";
        for (int j = 0; j < Components; j++) s += $" {Letters[j]}:{CFloat(Psnr(_total[Plane(j)], Count, Max[Plane(j)]))}";
        Info($"{s} average:{CFloat(Psnr(_sum, Count, _averageMax))} min:{CFloat(Psnr(_max, 1, _averageMax))} max:{CFloat(Psnr(_min, 1, _averageMax))}");
    }
}

public sealed class SsimFilter : CompareFilter
{
    private readonly double[] _coef = new double[4], _total = new double[4], _c = new double[4];
    private double _sum;
    private SsimSums _a = new(0), _b = new(0);
    private float[] _row = [];
    private string[] _keys = [];

    protected internal override void ConfigureOutput(Link o)
    {
        base.ConfigureOutput(o);
        int sum = 0;
        for (int i = 0; i < Components; i++) sum += PlaneW(i) * PlaneH(i);
        for (int i = 0; i < Components; i++) _coef[i] = (double)PlaneH(i) * PlaneW(i) / sum;
        (_a, _b, _row) = (new(o.Width), new(o.Width), new float[o.Width / 4 + 16]);
        _keys = [.. Letters.Select(static c => "lavfi.ssim." + c)];
    }

    private static double Db(double ssim, double weight) => Math.Abs(weight - ssim) > 1e-9 ? 10.0 * Math.Log10(weight / (weight - ssim)) : double.PositiveInfinity;

    protected override void Compare(Frame f, Frame r)
    {
        Count++;
        double all = 0;
        for (int p = 0; p < Components; p++)
        {
            int w = PlaneW(p) >> 2, h = PlaneH(p) >> 2;
            double ssim = 0;
            if (h > 1) _a.Load(f, r, p, 0, w, Depth);
            for (int y = 1; y < h; y++)
            {
                (_a, _b) = (_b, _a);
                _a.Load(f, r, p, 4 * y, w, Depth);
                if (w < 2) continue;
                SsimSums.End(_a, _b, w - 1, Max[0], _row);
                ReadOnlySpan<float> row = _row.AsSpan(0, w - 1);
                if (Depth <= 8) foreach (float v in row) ssim += v;
                else
                {
                    float t = 0;
                    foreach (float v in row) t += v;
                    ssim += t;
                }
            }
            _c[p] = ssim / ((w - 1) * (h - 1));
        }
        for (int i = 0; i < Components; i++)
        {
            all += _coef[i] * _c[i];
            _total[i] += _c[i];
        }
        for (int i = 0; i < Components; i++) Meta(f, _keys[i], CFloat((float)_c[Plane(i)]));
        _sum += all;
        Meta(f, "lavfi.ssim.All", CFloat((float)all));
        Meta(f, "lavfi.ssim.dB", CFloat((float)Db(all, 1.0)));
        if (Stats is not { } s) return;
        s.Write($"n:{Count} ");
        for (int i = 0; i < Components; i++) s.Write($"{Letters[i]}:{CFloat(_c[Plane(i)])} ");
        s.Write($"All:{CFloat(all)} ({CFloat(Db(all, 1.0))})\n");
    }

    protected override void Summary()
    {
        string s = "SSIM";
        for (int i = 0; i < Components; i++) s += $" {Letters[i]}:{CFloat(_total[Plane(i)] / Count)} ({CFloat(Db(_total[Plane(i)], Count))})";
        Info($"{s} All:{CFloat(_sum / Count)} ({CFloat(Db(_sum, Count))})");
    }
}

/// <summary>A filter that reports one score per component and their average.</summary>
public abstract class ScoreFilter : CompareFilter
{
    protected readonly double[] Score = new double[4];
    private readonly double[] _total = new double[4];
    private double _sum, _min = double.PositiveInfinity, _max = double.NegativeInfinity;
    private string[] _keys = [];
    private string _average = "";

    protected internal override void ConfigureOutput(Link o)
    {
        base.ConfigureOutput(o);
        _keys = [.. Letters.Select(c => $"lavfi.{Name}.{Name}.{c}")];
        _average = $"lavfi.{Name}.{Name}_avg";
    }

    protected void Report(Frame f)
    {
        double score = 0;
        for (int c = 0; c < Components; c++) score += Score[c];
        score /= Components;
        _min = Math.Min(_min, score);
        _max = Math.Max(_max, score);
        _sum += score;
        for (int c = 0; c < Components; c++) _total[c] += Score[c];
        Count++;
        for (int j = 0; j < Components; j++) Meta(f, _keys[j], CFloat((float)Score[Plane(j)]));
        Meta(f, _average, CFloat((float)score));
    }

    protected override void Summary()
    {
        string s = Name;
        for (int j = 0; j < Components; j++) s += $" {Letters[j]}:{CFloat(_total[Plane(j)] / Count)}";
        Info($"{s} average:{CFloat(_sum / Count)} min:{CFloat(_min)} max:{CFloat(_max)}");
    }
}

/// <summary>identity and msad.</summary>
public sealed class IdentityFilter : ScoreFilter
{
    protected override void Compare(Frame f, Frame r)
    {
        bool wide = Depth > 8, sad = Name == "msad";
        for (int p = 0; p < Components; p++)
        {
            int w = PlaneW(p), h = PlaneH(p), n = wide ? 2 * w : w;
            ulong sum = 0;
            for (int y = 0; y < h; y++)
            {
                ReadOnlySpan<byte> a = f.Row(p, y, n), b = r.Row(p, y, n);
                sum += sad ? Pix.Sad(a, b, wide) : (ulong)(wide ? QualityMath.Equal<ushort>(a, b) : QualityMath.Equal<byte>(a, b));
            }
            Score[p] = sum / ((double)w * h);
            if (sad) Score[p] /= Max[p];
        }
        Report(f);
    }
}

public sealed class CorrFilter : ScoreFilter
{
    protected override void Compare(Frame f, Frame r)
    {
        for (int p = 0; p < Components; p++) Score[p] = Depth <= 8 ? Plane<U8>(f, r, p, PlaneW(p), PlaneH(p)) : Plane<U16>(f, r, p, PlaneW(p), PlaneH(p));
        Report(f);
    }

    private double Plane<T>(Frame f, Frame r, int p, int w, int h) where T : struct, IPix
    {
        ulong s1 = 0, s2 = 0;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> a = f.Row(p, y, w * T.Size), b = r.Row(p, y, w * T.Size);
            for (int x = 0; x < w; x++)
            {
                s1 += (uint)T.Get(a, x);
                s2 += (uint)T.Get(b, x);
            }
        }
        // the reference keeps the sums as float
        (s1, s2) = ((ulong)(float)s1, (ulong)(float)s2);
        float scale = 1f / Max[p], m1 = (float)((double)scale * (s1 / (double)(w * h))), m2 = (float)((double)scale * (s2 / (double)(w * h)));
        float s12 = 0, q1 = 0, q2 = 0;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> a = f.Row(p, y, w * T.Size), b = r.Row(p, y, w * T.Size);
            for (int x = 0; x < w; x++)
            {
                float u = scale * T.Get(a, x) - m1, v = scale * T.Get(b, x) - m2;
                s12 += u * v;
                q1 += u * u;
                q2 += v * v;
            }
        }
        double q = Math.Sqrt((double)q1 * q2);
        return q > 0 ? Math.Clamp(s12 / q, -1, 1) : 0;
    }
}
