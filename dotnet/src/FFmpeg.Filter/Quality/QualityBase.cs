// Shared parts of the filters that compare two videos (LGPL-2.1-or-later).
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Util;

namespace FFmpeg.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterQualityMore()
    {
        Add("psnr", static () => new PsnrFilter());
        Add("ssim", static () => new SsimFilter());
        Add("identity", static () => new IdentityFilter());
        Add("msad", static () => new IdentityFilter());
        Add("corr", static () => new CorrFilter());
        Add("siti", static () => new SitiFilter());
        Add("vif", static () => new VifFilter());
        Add("vmafmotion", static () => new VmafMotionFilter());
        Add("xpsnr", static () => new XpsnrFilter());
        Add("ssim360", static () => new Ssim360Filter());
        RegisterQualityEnd();
    }

    static partial void RegisterQualityEnd();
}

/// <summary>Per-frame statistics for a file or the standard output.</summary>
internal sealed class StatsFile : IDisposable
{
    private readonly StreamWriter _w;

    private StatsFile(Stream s) => _w = new(s) { NewLine = "\n" };

    public static StatsFile? Open(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        try { return new(name == "-" ? Console.OpenStandardOutput() : File.Create(name)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw FFmpegException.InvalidArgument($"Could not open stats file {name}: {e.Message}");
        }
    }

    public void Write(string s) => _w.Write(s);
    public void Write(FormattableString s) => _w.Write(s.ToString(CultureInfo.InvariantCulture));
    public void Dispose() => _w.Dispose();
}

/// <summary>A filter that passes the frames of its first input and compares them with those of the second.</summary>
public abstract class CompareFilter : SyncFilter
{
    private protected StatsFile? Stats;
    protected int Components;
    protected bool IsRgb;
    protected readonly int[] Map = [0, 1, 2, 3], Max = new int[4];
    protected string Letters = "";
    protected long Count;

    protected internal override void Init()
    {
        SetInputs(2);
        if (Options.Spec!.Options.Exists(static o => o.Name == "stats_file")) Stats = StatsFile.Open(Options.Str("stats_file"));
    }

    protected internal override void ConfigureOutput(Link o)
    {
        CheckSize();
        SetUp(In.Desc);
        Sync.ConfigureDual(In, Inputs[1]!, Options);
    }

    protected void CheckSize()
    {
        if (In.Width != Inputs[1]!.Width || In.Height != Inputs[1]!.Height) throw Invalid("Width and height of input videos must be same.");
    }

    protected void SetUp(PixFmtDescriptor d)
    {
        Components = d.NbComponents;
        IsRgb = d.Has(PixFmtFlags.Rgb);
        for (int i = 0; i < Components; i++) (Map[i], Max[i]) = (d.Comp[i].Plane, (1 << d.Comp[i].Depth) - 1);
        Letters = IsRgb ? "RGBA" : "YUVA";
    }

    /// <summary>The plane that is shown at position j.</summary>
    protected int Plane(int j) => IsRgb ? Map[j] : j;

    protected override void OnEvent()
    {
        var f = DualGet(out var r);
        if (r != null) Compare(f, r);
        Send(0, f);
    }

    protected abstract void Compare(Frame f, Frame r);

    public override void Dispose()
    {
        base.Dispose();
        if (Count > 0) Summary();
        Count = 0;
        Stats?.Dispose();
        Stats = null;
    }

    protected virtual void Summary() { }
}

internal static class QualityMath
{
    /// <summary>Sum of squared differences of two rows.</summary>
    public static ulong Sse8(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        ulong total = 0;
        int x = 0;
        b = b[..a.Length];
        while (x <= a.Length - 32)
        {
            var sum = Vector256<int>.Zero;
            for (int end = Math.Min(a.Length - 32, x + 32 * 4096); x <= end; x += 32)
            {
                var (p, q) = (Vector256.Create(a.Slice(x, 32)), Vector256.Create(b.Slice(x, 32)));
                var d = Vector256.Max(p, q) - Vector256.Min(p, q);
                var (l, h) = Vector256.Widen(d);
                sum += Pix.MulAdd(l.AsInt16(), l.AsInt16()) + Pix.MulAdd(h.AsInt16(), h.AsInt16());
            }
            total += (ulong)Sum64(sum);
        }
        for (; x < a.Length; x++) total += (ulong)((a[x] - b[x]) * (a[x] - b[x]));
        return total;
    }

    public static long Sum64(Vector256<int> v)
    {
        var (l, h) = Vector256.Widen(v);
        return Vector256.Sum(l + h);
    }

    /// <summary>The same for 16-bit samples.</summary>
    public static ulong Sse16(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        var sum = Vector256<ulong>.Zero;
        int x = 0;
        b = b[..a.Length];
        for (; x <= a.Length - 32; x += 32)
        {
            var (p, q) = (Vector256.Create(a.Slice(x, 32)).AsUInt16(), Vector256.Create(b.Slice(x, 32)).AsUInt16());
            sum += Squares(Vector256.Max(p, q) - Vector256.Min(p, q));
        }
        ulong total = Vector256.Sum(sum);
        for (; x + 1 < a.Length; x += 2)
        {
            long d = U16.Get(a, x >> 1) - U16.Get(b, x >> 1);
            total += (ulong)(d * d);
        }
        return total;
    }

    /// <summary>The same as the SSE2 code of the reference does it, also where 16-bit samples overflow it.</summary>
    public static ulong Sse(ReadOnlySpan<short> a, ReadOnlySpan<short> b)
    {
        var sum = Vector128<ulong>.Zero;
        int x = 0;
        b = b[..a.Length];
        for (; x <= a.Length - 32; x += 32)
        {
            Vector256<short> d = Vector256.Create(a.Slice(x, 16)) - Vector256.Create(b.Slice(x, 16)), e = Vector256.Create(a.Slice(x + 16, 16)) - Vector256.Create(b.Slice(x + 16, 16));
            var s = Pix.MulAdd(d, d) + Pix.MulAdd(e, e);
            var (l, h) = Vector128.Widen((s.GetLower() + s.GetUpper()).AsUInt32());
            sum += l + h;
        }
        ulong total = Vector128.Sum(sum);
        for (; x < a.Length; x++)
        {
            int d = (ushort)a[x] - (ushort)b[x];
            total += (uint)(d * d);
        }
        return total;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Squares(Vector256<ushort> d)
    {
        Vector256<uint> e = d.AsUInt32() & Vector256.Create(0xffffu), o = d.AsUInt32() >> 16;
        return Halves(e * e) + Halves(o * o);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Halves(Vector256<uint> v) => (v.AsUInt64() & Vector256.Create(0xffffffffUL)) + (v.AsUInt64() >> 32);

    /// <summary>Number of equal samples.</summary>
    public static long Equal<T>(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) where T : unmanaged
    {
        int size = typeof(T) == typeof(byte) ? 1 : 2, x = 0;
        long n = 0;
        b = b[..a.Length];
        for (; x <= a.Length - 32; x += 32)
            n += BitOperations.PopCount(Vector256.Equals(RowOps.V<T>(a, x), RowOps.V<T>(b, x)).AsByte().ExtractMostSignificantBits()) / size;
        for (; x + size <= a.Length; x += size) if (a[x] == b[x] && a[x + size - 1] == b[x + size - 1]) n++;
        return n;
    }
}

/// <summary>Sums of samples, squares and products over a row of 4x4 blocks, for SSIM.</summary>
internal sealed class SsimSums(int width)
{
    private readonly int[] _i = new int[4 * (width / 4 + 24)];
    private readonly long[] _l = new long[4 * (width / 4 + 24)];
    private readonly int _n = width / 4 + 24;

    public void Load(Frame a, Frame b, int p, int y, int blocks, int depth)
    {
        if (blocks <= 0) return;
        if (depth <= 8) Load8(a, b, p, y, blocks);
        else Load16(a, b, p, y, blocks);
    }

    private void Load8(Frame a, Frame b, int p, int y, int blocks)
    {
        Span<int> s1 = _i.AsSpan(0, _n), s2 = _i.AsSpan(_n, _n), ss = _i.AsSpan(2 * _n, _n), s12 = _i.AsSpan(3 * _n, _n);
        int w = blocks * 4, x = 0;
        ReadOnlySpan<byte> a0 = a.Row(p, y, w), a1 = a.Row(p, y + 1, w), a2 = a.Row(p, y + 2, w), a3 = a.Row(p, y + 3, w);
        ReadOnlySpan<byte> b0 = b.Row(p, y, w), b1 = b.Row(p, y + 1, w), b2 = b.Row(p, y + 2, w), b3 = b.Row(p, y + 3, w);
        for (; x <= w - 16; x += 16)
        {
            Vector256<int> v1 = Vector256<int>.Zero, v2 = v1, vs = v1, v12 = v1;
            Row(a0, b0, x, ref v1, ref v2, ref vs, ref v12);
            Row(a1, b1, x, ref v1, ref v2, ref vs, ref v12);
            Row(a2, b2, x, ref v1, ref v2, ref vs, ref v12);
            Row(a3, b3, x, ref v1, ref v2, ref vs, ref v12);
            int z = x / 4;
            Pairs(v1).CopyTo(s1[z..]);
            Pairs(v2).CopyTo(s2[z..]);
            Pairs(vs).CopyTo(ss[z..]);
            Pairs(v12).CopyTo(s12[z..]);
        }
        for (; x < w; x += 4)
        {
            int t1 = 0, t2 = 0, ts = 0, t12 = 0;
            for (int i = 0; i < 16; i++)
            {
                int at = x + (i & 3), u, v;
                (u, v) = (i >> 2) switch { 0 => (a0[at], b0[at]), 1 => (a1[at], b1[at]), 2 => (a2[at], b2[at]), _ => (a3[at], b3[at]) };
                t1 += u;
                t2 += v;
                ts += u * u + v * v;
                t12 += u * v;
            }
            (s1[x / 4], s2[x / 4], ss[x / 4], s12[x / 4]) = (t1, t2, ts, t12);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Row(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int x, ref Vector256<int> s1, ref Vector256<int> s2, ref Vector256<int> ss, ref Vector256<int> s12)
    {
        Vector256<short> u = Widen(a, x), v = Widen(b, x);
        s1 += Pix.MulAdd(u, Vector256<short>.One);
        s2 += Pix.MulAdd(v, Vector256<short>.One);
        ss += Pix.MulAdd(u, u) + Pix.MulAdd(v, v);
        s12 += Pix.MulAdd(u, v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Widen(ReadOnlySpan<byte> s, int x)
    {
        var v = Vector128.Create(s.Slice(x, 16));
        return Avx2.IsSupported ? Avx2.ConvertToVector256Int16(v) : Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v)).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Pairs(Vector256<int> v)
    {
        var s = v + Vector256.ShiftRightLogical(v.AsUInt64(), 32).AsInt32();
        return Vector256.Narrow(s.AsInt64(), s.AsInt64()).GetLower();
    }

    private void Load16(Frame a, Frame b, int p, int y, int blocks)
    {
        Span<long> s1 = _l.AsSpan(0, _n), s2 = _l.AsSpan(_n, _n), ss = _l.AsSpan(2 * _n, _n), s12 = _l.AsSpan(3 * _n, _n);
        s1.Clear();
        s2.Clear();
        ss.Clear();
        s12.Clear();
        for (int i = 0; i < 4; i++)
        {
            ReadOnlySpan<byte> r = a.Row(p, y + i, blocks * 8), t = b.Row(p, y + i, blocks * 8);
            for (int z = 0; z < blocks; z++, r = r[8..], t = t[8..])
            {
                long u0 = U16.Get(r, 0), u1 = U16.Get(r, 1), u2 = U16.Get(r, 2), u3 = U16.Get(r, 3), v0 = U16.Get(t, 0), v1 = U16.Get(t, 1), v2 = U16.Get(t, 2), v3 = U16.Get(t, 3);
                s1[z] += u0 + u1 + u2 + u3;
                s2[z] += v0 + v1 + v2 + v3;
                ss[z] += u0 * u0 + u1 * u1 + u2 * u2 + u3 * u3 + v0 * v0 + v1 * v1 + v2 * v2 + v3 * v3;
                s12[z] += u0 * v0 + u1 * v1 + u2 * v2 + u3 * v3;
            }
        }
    }

    /// <summary>The SSIM of n overlapping 8x8 blocks, made of the sums of two rows.</summary>
    public static void End(SsimSums a, SsimSums b, int n, int max, Span<float> d)
    {
        if (max > 255) { End16(a, b, n, max, d); return; }
        const int c1 = (int)(.01 * .01 * 255 * 255 * 64 + .5), c2 = (int)(.03 * .03 * 255 * 255 * 64 * 63 + .5);
        var (k1, k2) = (Vector256.Create(c1), Vector256.Create(c2));
        for (int x = 0; x < n; x += 8)
        {
            Vector256<int> s1 = Four(a, b, 0, x), s2 = Four(a, b, 1, x), ss = Four(a, b, 2, x), s12 = Four(a, b, 3, x);
            Vector256<int> p11 = s1 * s1, p22 = s2 * s2, p12 = s1 * s2, vars = (ss << 6) - p11 - p22, covar = (s12 << 6) - p12;
            var v = Vector256.ConvertToSingle((p12 << 1) + k1) * Vector256.ConvertToSingle((covar << 1) + k2) / (Vector256.ConvertToSingle(p11 + p22 + k1) * Vector256.ConvertToSingle(vars + k2));
            v.CopyTo(d[x..]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Four(SsimSums a, SsimSums b, int k, int x)
    {
        ReadOnlySpan<int> p = a._i.AsSpan(k * a._n + x, 9), q = b._i.AsSpan(k * b._n + x, 9);
        return Vector256.Create(p) + Vector256.Create(p[1..]) + Vector256.Create(q) + Vector256.Create(q[1..]);
    }

    private static void End16(SsimSums a, SsimSums b, int n, int max, Span<float> d)
    {
        long c1 = (long)(.01 * .01 * max * max * 64 + .5), c2 = (long)(.03 * .03 * max * max * 64 * 63 + .5);
        int w = a._n;
        ReadOnlySpan<long> p = a._l, q = b._l;
        ReadOnlySpan<long> p1 = p[..w], p2 = p.Slice(w, w), ps = p.Slice(2 * w, w), p12 = p.Slice(3 * w, w), q1 = q[..w], q2 = q.Slice(w, w), qs = q.Slice(2 * w, w), q12 = q.Slice(3 * w, w);
        for (int i = 0; i < n; i++)
        {
            long s1 = p1[i] + p1[i + 1] + q1[i] + q1[i + 1], s2 = p2[i] + p2[i + 1] + q2[i] + q2[i + 1];
            long ss = ps[i] + ps[i + 1] + qs[i] + qs[i + 1], s12 = p12[i] + p12[i + 1] + q12[i] + q12[i + 1];
            long vars = ss * 64 - s1 * s1 - s2 * s2, covar = s12 * 64 - s1 * s2;
            d[i] = (float)(2 * s1 * s2 + c1) * (float)(2 * covar + c2) / ((float)(s1 * s1 + s2 * s2 + c1) * (float)(vars + c2));
        }
    }
}
