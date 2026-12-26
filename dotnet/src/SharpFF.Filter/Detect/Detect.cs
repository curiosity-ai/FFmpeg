// Port of libavfilter/vf_blackdetect.c, vf_freezedetect.c, vf_idet.c, idetdsp.c, vf_scdet.c, vf_bbox.c, bbox.c and vf_entropy.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;
using static SharpFF.Util.PixelFormat;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterQuality()
    {
        Add("blackdetect", static () => new BlackDetectFilter());
        Add("freezedetect", static () => new FreezeDetectFilter());
        Add("idet", static () => new IdetFilter());
        Add("scdet", static () => new SceneDetectFilter());
        Add("bbox", static () => new BBoxFilter());
        Add("entropy", static () => new EntropyFilter());
        Add("edgedetect", static () => new EdgeDetectFilter());
        Add("blurdetect", static () => new BlurDetectFilter());
        Add("signalstats", static () => new SignalStatsFilter());
        RegisterQualityMore();
    }

    static partial void RegisterQualityMore();
}

public sealed class BlackDetectFilter : VideoFilter
{
    private long _min, _start, _end, _last;
    private bool _alpha, _started;

    protected internal override void Init() => _alpha = Options.B("alpha");
    protected internal override void QueryFormats() => SetFormats(List(_alpha ? "blackdetect.yuva_formats" : "blackdetect.yuv_formats"));
    protected internal override void ConfigureInput(Link l) => _min = FilterUtil.ToLong(Options.D("black_min_duration") / l.TimeBase.ToDouble());

    private void Check()
    {
        if (_end - _start >= _min && WantInfo) Info($"black_start:{TimeString(_start, In.TimeBase)} black_end:{TimeString(_end, In.TimeBase)} black_duration:{TimeString(_end - _start, In.TimeBase)}");
    }

    protected override void OnFrame(int pad, Frame f)
    {
        int depth = Depth, max = (1 << depth) - 1, factor = 1 << depth - 8, plane = _alpha ? 3 : 0;
        double th = Options.D("pixel_black_th");
        bool full = f.ColorRange == ColorRange.Jpeg || FormatLists.IsForcedFullRange(In.PixelFormat) || _alpha;
        int limit = (int)(full ? th * max : 16 * factor + th * (235 - 16) * factor);
        long black = 0;
        for (int y = 0; y < f.Height; y++) black += Count(f.Row(plane, y, f.Width * (depth > 8 ? 2 : 1)), limit, depth > 8);
        double ratio = (double)black / (In.Width * In.Height);
        if (ratio >= Options.D("picture_black_ratio_th"))
        {
            if (!_started)
            {
                (_started, _start) = (true, f.Pts);
                Meta(f, "lavfi.black_start", TimeString(_start, In.TimeBase));
            }
        }
        else if (_started)
        {
            (_started, _end) = (false, f.Pts);
            Check();
            Meta(f, "lavfi.black_end", TimeString(_end, In.TimeBase));
        }
        _last = f.Pts;
        Send(0, f);
    }

    /// <summary>Samples that are not above the limit.</summary>
    internal static int Count(ReadOnlySpan<byte> r, int limit, bool wide)
    {
        int n = 0, i = 0;
        if (!wide)
        {
            var v = Vector256.Create((byte)limit);
            for (; i <= r.Length - 32; i += 32) n += System.Numerics.BitOperations.PopCount(Vector256.LessThanOrEqual(Vector256.Create(r.Slice(i, 32)), v).ExtractMostSignificantBits());
            for (; i < r.Length; i++) if (r[i] <= limit) n++;
            return n;
        }
        var w = Vector256.Create((ushort)limit);
        for (; i <= r.Length - 32; i += 32) n += System.Numerics.BitOperations.PopCount(Vector256.LessThanOrEqual(Vector256.Create(r.Slice(i, 32)).AsUInt16(), w).ExtractMostSignificantBits());
        for (; i < r.Length; i += 2) if (BinaryPrimitives.ReadUInt16LittleEndian(r[i..]) <= limit) n++;
        return n;
    }

    public override void Dispose()
    {
        if (!_started) return;
        _end = _last;
        Check();
    }
}

/// <summary>AVMotionVector (40 bytes).</summary>
internal readonly record struct MotionVector(int Source, byte W, byte H, short SrcX, short SrcY, short DstX, short DstY, ulong Flags, int MotionX, int MotionY, ushort Scale)
{
    /// <summary>AV_FRAME_DATA_MOTION_VECTORS.</summary>
    public const int SideDataType = 8;
    public const int Size = 40;

    public static List<MotionVector> Read(byte[] d)
    {
        var r = new List<MotionVector>(d.Length / Size);
        for (int o = 0; o + Size <= d.Length; o += Size)
        {
            var s = d.AsSpan(o, Size);
            r.Add(new(BinaryPrimitives.ReadInt32LittleEndian(s), s[4], s[5], BinaryPrimitives.ReadInt16LittleEndian(s[6..]), BinaryPrimitives.ReadInt16LittleEndian(s[8..]), BinaryPrimitives.ReadInt16LittleEndian(s[10..]),
                BinaryPrimitives.ReadInt16LittleEndian(s[12..]), BinaryPrimitives.ReadUInt64LittleEndian(s[16..]), BinaryPrimitives.ReadInt32LittleEndian(s[24..]), BinaryPrimitives.ReadInt32LittleEndian(s[28..]),
                BinaryPrimitives.ReadUInt16LittleEndian(s[32..])));
        }
        return r;
    }

    public void Write(Span<byte> s)
    {
        s[..Size].Clear();
        BinaryPrimitives.WriteInt32LittleEndian(s, Source);
        (s[4], s[5]) = (W, H);
        BinaryPrimitives.WriteInt16LittleEndian(s[6..], SrcX);
        BinaryPrimitives.WriteInt16LittleEndian(s[8..], SrcY);
        BinaryPrimitives.WriteInt16LittleEndian(s[10..], DstX);
        BinaryPrimitives.WriteInt16LittleEndian(s[12..], DstY);
        BinaryPrimitives.WriteUInt64LittleEndian(s[16..], Flags);
        BinaryPrimitives.WriteInt32LittleEndian(s[24..], MotionX);
        BinaryPrimitives.WriteInt32LittleEndian(s[28..], MotionY);
        BinaryPrimitives.WriteUInt16LittleEndian(s[32..], Scale);
    }
}

public sealed class FreezeDetectFilter : VideoFilter
{
    private Frame? _ref;
    private long _n, _refN, _duration;
    private double _noise;
    private bool _frozen;

    protected internal override void Init() => (_noise, _duration) = (Options.D("noise"), Options.L("duration"));

    private void Set(Frame f, string key, string value)
    {
        if (WantInfo) Info($"{key}: {value}");
        Meta(f, key, value);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        bool frozen = false;
        _n++;
        if (_ref is { } r)
        {
            long d = r.Pts == FFConst.NoPts || f.Pts == FFConst.NoPts || f.Pts < r.Pts
                ? In.FrameRate.Num > 0 ? MathUtil.RescaleQ(_n - _refN, In.FrameRate.Invert(), Rational.TimeBaseQ) : 0
                : MathUtil.RescaleQ(f.Pts - r.Pts, In.TimeBase, Rational.TimeBaseQ);
            ulong sad = SceneSad.Frames(In.Desc, r, f, In.Desc.PlaneCount, true, out ulong count);
            frozen = (double)sad / count / (1UL << Depth) <= _noise;
            if (d >= _duration)
            {
                if (!_frozen) Set(f, "lavfi.freezedetect.freeze_start", TimeString(r.Pts, In.TimeBase));
                if (!frozen)
                {
                    Set(f, "lavfi.freezedetect.freeze_duration", TimeString(d, Rational.TimeBaseQ));
                    Set(f, "lavfi.freezedetect.freeze_end", TimeString(f.Pts, In.TimeBase));
                }
                _frozen = frozen;
            }
        }
        if (!frozen)
        {
            if (_ref is not null) Graph.Recycle(_ref);
            _ref = Clone(f);
            _refN = _n;
        }
        Send(0, f);
    }

    public override void Dispose() => _ref?.Dispose();
}

internal static class SceneSad
{
    /// <summary>Sum of the plane SADs; chroma heights are rounded down as in the C filters.</summary>
    public static ulong Frames(PixFmtDescriptor d, Frame a, Frame b, int planes, bool byDepth, out ulong count)
    {
        ulong sad = 0;
        count = 0;
        bool wide = d.Comp[0].Depth + (byDepth ? 0 : d.Comp[0].Shift) > 8;
        for (int p = 0; p < planes; p++)
        {
            int n = d.LineSize(p, a.Width), h = p is 1 or 2 ? a.Height >> d.Log2ChromaH : a.Height;
            for (int y = 0; y < h; y++) sad += Pix.Sad(a.Row(p, y, n), b.Row(p, y, n), wide);
            count += (ulong)(n >> (wide ? 1 : 0)) * (ulong)h;
        }
        return sad;
    }
}

public sealed class SceneDetectFilter : VideoFilter
{
    private Frame? _prev;
    private double _prevMafd, _threshold;
    private bool _pass;

    protected internal override void Init() => (_threshold, _pass) = (Options.D("threshold"), Options.B("sc_pass"));

    protected override void OnFrame(int pad, Frame f)
    {
        double score = 0;
        var d = In.Desc;
        if (_prev is { } p && p.Width == f.Width && p.Height == f.Height)
        {
            bool yuv = !d.Has(PixFmtFlags.Rgb) && d.Has(PixFmtFlags.Planar) && d.NbComponents >= 3;
            ulong sad = SceneSad.Frames(d, p, f, yuv ? 1 : d.PlaneCount, false, out ulong count);
            double mafd = (double)sad * 100.0 / count / (1UL << d.Comp[0].Depth + d.Comp[0].Shift), diff = Math.Abs(mafd - _prevMafd);
            score = Math.Clamp((float)Math.Min(mafd, diff), 0f, 100f);
            _prevMafd = mafd;
        }
        if (_prev is not null) Graph.Recycle(_prev);
        _prev = Clone(f);
        Meta(f, "lavfi.scd.mafd", CFloat(_prevMafd, 3));
        Meta(f, "lavfi.scd.score", CFloat(score, 3));
        bool cut = score >= _threshold;
        if (cut)
        {
            string t = TimeString(f.Pts, In.TimeBase);
            if (WantInfo) Info($"lavfi.scd.score: {CFloat(score, 3)}, lavfi.scd.time: {t}");
            Meta(f, "lavfi.scd.time", t);
        }
        if (_pass && !cut) Graph.Recycle(f);
        else Send(0, f);
    }

    public override void Dispose() => _prev?.Dispose();
}

public sealed class BBoxFilter : VideoFilter
{
    protected override void OnFrame(int pad, Frame f)
    {
        bool found = Find(f, 0, In.Width, In.Height, Options.I("min_val"), Depth > 8, out int x1, out int y1, out int x2, out int y2);
        int w = x2 - x1 + 1, h = y2 - y1 + 1;
        string s = WantInfo ? $"n:{In.FrameCount} pts:{PtsString(f.Pts)} pts_time:{TimeString(f.Pts, In.TimeBase)}" : "";
        if (found)
        {
            Meta(f, "lavfi.bbox.x1", x1);
            Meta(f, "lavfi.bbox.x2", x2);
            Meta(f, "lavfi.bbox.y1", y1);
            Meta(f, "lavfi.bbox.y2", y2);
            Meta(f, "lavfi.bbox.w", w);
            Meta(f, "lavfi.bbox.h", h);
            if (WantInfo) s += $" x1:{x1} x2:{x2} y1:{y1} y2:{y2} w:{w} h:{h} crop={w}:{h}:{x1}:{y1} drawbox={x1}:{y1}:{w}:{h}";
        }
        if (WantInfo) Info(s);
        Send(0, f);
    }

    /// <summary>ff_calculate_bounding_box: the samples above min.</summary>
    internal static bool Find(Frame f, int plane, int w, int h, int min, bool wide, out int x1, out int y1, out int x2, out int y2)
    {
        (x1, y1, x2, y2) = (w, h, -1, -1);
        int size = wide ? 2 : 1;
        for (int y = 0; y < h; y++)
        {
            var r = f.Row(plane, y, w * size);
            int a = 0, b = w - 1;
            while (a < w && (wide ? U16.Get(r, a) : r[a]) <= min) a++;
            if (a == w) continue;
            while ((wide ? U16.Get(r, b) : r[b]) <= min) b--;
            (x1, x2) = (Math.Min(x1, a), Math.Max(x2, b));
            if (y1 == h) y1 = y;
            y2 = y;
        }
        if (x2 >= 0) return true;
        (x1, y1, x2, y2) = (0, 0, 0, 0);
        return false;
    }
}

public sealed class EntropyFilter : VideoFilter
{
    private long[] _hist = [];
    protected internal override void ConfigureInput(Link l) => _hist = new long[1 << (Depth > 8 ? 16 : 8)];

    protected override void OnFrame(int pad, Frame f)
    {
        var d = In.Desc;
        bool rgb = d.Has(PixFmtFlags.Rgb), diff = Options.I("mode") == 1;
        int depth = Depth;
        for (int p = 0; p < d.NbComponents; p++)
        {
            // the C code indexes the r, g, b map with the plane number
            int c = rgb ? d.Comp[p].Plane : p, w = PlaneW(p), h = PlaneH(p);
            char name = c == 3 ? 'A' : (rgb ? "RGB" : "YUV")[c];
            float total = w * h, entropy = 0;
            Array.Clear(_hist);
            for (int y = 0; y < h; y++)
                if (depth <= 8) foreach (byte b in f.Row(p, y, w)) _hist[b]++;
                else
                {
                    var r = f.Row(p, y, 2 * w);
                    for (int x = 0; x < w; x++) _hist[U16.Get(r, x)]++;
                }
            for (int i = 0; i < 1 << depth; i++)
            {
                long v = !diff ? _hist[i] : i > 0 ? Math.Abs(_hist[i] - _hist[i - 1]) : 0;
                if (v == 0) continue;
                float q = v / total;
                entropy = (float)(entropy + -Math.Log2(q) * q);
            }
            string k = diff ? "diff" : "normal";
            Meta(f, $"lavfi.entropy.entropy.{k}.{name}", CFloat(entropy));
            Meta(f, $"lavfi.entropy.normalized_entropy.{k}.{name}", CFloat(entropy / Math.Log2(1 << depth)));
        }
        Send(0, f);
    }
}

public sealed class IdetFilter : VideoFilter
{
    private const int Tff = 0, Bff = 1, Progressive = 2, Undetermined = 3, One = 1048576;
    private static readonly string[] s_types = ["tff", "bff", "progressive", "undetermined"], s_repeats = ["neither", "top", "bottom"];
    private float _interlace, _progressive, _repeat;
    private long _decay = One;
    private int _last = Undetermined, _analyze, _accuracy;
    private bool _done;
    private readonly int[] _history = [Undetermined, Undetermined, Undetermined, Undetermined];
    private readonly long[] _repeats = new long[3], _pre = new long[4], _post = new long[4], _totalRepeats = new long[3], _totalPre = new long[4], _totalPost = new long[4];
    private Frame? _prev, _cur, _next;

    protected internal override void Init()
    {
        (_interlace, _progressive, _repeat, _analyze) = (Options.F("intl_thres"), Options.F("prog_thres"), Options.F("rep_thres"), Options.I("analyze_interlaced_flag"));
        float half = Options.F("half_life");
        if (half > 0) _decay = (long)Math.Round(One * Math.Pow(2, -1.0 / half), MidpointRounding.ToEven);
    }

    /// <summary>ff_idet_filter_line: sum of |a + c - 2b|.</summary>
    private static long Line(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c, bool wide)
    {
        long sum = 0;
        int i = 0;
        if (!wide)
        {
            var t = Vector256<uint>.Zero;
            for (; i <= a.Length - 32; i += 32)
            {
                var (al, ah) = Vector256.Widen(Vector256.Create(a.Slice(i, 32)));
                var (bl, bh) = Vector256.Widen(Vector256.Create(b.Slice(i, 32)));
                var (cl, ch) = Vector256.Widen(Vector256.Create(c.Slice(i, 32)));
                var s = Vector256.Abs((al + cl - bl - bl).AsInt16()).AsUInt16() + Vector256.Abs((ah + ch - bh - bh).AsInt16()).AsUInt16();
                t += (s.AsUInt32() >> 16) + (s.AsUInt32() & Vector256.Create(0xFFFFu));
            }
            sum = Vector256.Sum(t);
            for (; i < a.Length; i++) sum += Math.Abs(a[i] + c[i] - 2 * b[i]);
            return sum;
        }
        for (; i < a.Length / 2; i++) sum += Math.Abs(U16.Get(a, i) + U16.Get(c, i) - 2 * U16.Get(b, i));
        return sum;
    }

    /// <summary>Sums of |a + c - 2b| for a row b of the previous, next and same frame between its neighbours a and c, and twice the difference to the previous frame.</summary>
    private struct RowSums
    {
        public long Prev, Next, Same, Repeat;

        public void Add(ulong prev, ulong next, ulong same, ulong repeat)
        {
            Prev += (long)prev;
            Next += (long)next;
            Same += (long)same;
            Repeat += (long)repeat;
        }
    }

    /// <summary>The four sums in one pass; returns the number of bytes done.</summary>
    private static int Rows8(ReadOnlySpan<byte> up, ReadOnlySpan<byte> down, ReadOnlySpan<byte> prev, ReadOnlySpan<byte> cur, ReadOnlySpan<byte> next, ref RowSums s)
    {
        int i = 0, n = up.Length;
        down = down[..n];
        prev = prev[..n];
        cur = cur[..n];
        next = next[..n];
        if (Avx512BW.IsSupported && n >= 64)
        {
            Vector512<ulong> p = default, x = default, m = default, r = default;
            for (; i <= n - 64; i += 64)
            {
                Vector512<byte> a = Vector512.Create(up.Slice(i, 64)), c = Vector512.Create(down.Slice(i, 64)), b = Vector512.Create(prev.Slice(i, 64)), d = Vector512.Create(cur.Slice(i, 64));
                p += Bend(a, b, c);
                x += Bend(a, Vector512.Create(next.Slice(i, 64)), c);
                m += Bend(a, d, c);
                r += Avx512BW.SumAbsoluteDifferences(d, b).AsUInt64();
            }
            s.Add(Vector512.Sum(p), Vector512.Sum(x), Vector512.Sum(m), 2 * Vector512.Sum(r));
        }
        if (Avx2.IsSupported && i <= n - 32)
        {
            Vector256<ulong> p = default, x = default, m = default, r = default;
            for (; i <= n - 32; i += 32)
            {
                Vector256<byte> a = Vector256.Create(up.Slice(i, 32)), c = Vector256.Create(down.Slice(i, 32)), b = Vector256.Create(prev.Slice(i, 32)), d = Vector256.Create(cur.Slice(i, 32));
                p += Bend(a, b, c);
                x += Bend(a, Vector256.Create(next.Slice(i, 32)), c);
                m += Bend(a, d, c);
                r += Avx2.SumAbsoluteDifferences(d, b).AsUInt64();
            }
            s.Add(Vector256.Sum(p), Vector256.Sum(x), Vector256.Sum(m), 2 * Vector256.Sum(r));
        }
        return i;
    }

    /// <summary>The same for 16-bit samples.</summary>
    private static int Rows16(ReadOnlySpan<byte> up, ReadOnlySpan<byte> down, ReadOnlySpan<byte> prev, ReadOnlySpan<byte> cur, ReadOnlySpan<byte> next, ref RowSums s)
    {
        int i = 0, n = up.Length;
        down = down[..n];
        prev = prev[..n];
        cur = cur[..n];
        next = next[..n];
        if (Vector512.IsHardwareAccelerated && n >= 64)
        {
            Vector512<uint> p = default, x = default, m = default, r = default;
            for (; i <= n - 64; i += 64)
            {
                Vector512<ushort> a = Vector512.Create(up.Slice(i, 64)).AsUInt16(), c = Vector512.Create(down.Slice(i, 64)).AsUInt16(), b = Vector512.Create(prev.Slice(i, 64)).AsUInt16(), d = Vector512.Create(cur.Slice(i, 64)).AsUInt16();
                p += Bend(a, b, c);
                x += Bend(a, Vector512.Create(next.Slice(i, 64)).AsUInt16(), c);
                m += Bend(a, d, c);
                r += Pairs(Distance(d, b));
            }
            s.Add(Vector512.Sum(Vector512.WidenLower(p) + Vector512.WidenUpper(p)), Vector512.Sum(Vector512.WidenLower(x) + Vector512.WidenUpper(x)), Vector512.Sum(Vector512.WidenLower(m) + Vector512.WidenUpper(m)), 2 * Vector512.Sum(Vector512.WidenLower(r) + Vector512.WidenUpper(r)));
        }
        if (Vector256.IsHardwareAccelerated && i <= n - 32)
        {
            Vector256<uint> p = default, x = default, m = default, r = default;
            for (; i <= n - 32; i += 32)
            {
                Vector256<ushort> a = Vector256.Create(up.Slice(i, 32)).AsUInt16(), c = Vector256.Create(down.Slice(i, 32)).AsUInt16(), b = Vector256.Create(prev.Slice(i, 32)).AsUInt16(), d = Vector256.Create(cur.Slice(i, 32)).AsUInt16();
                p += Bend(a, b, c);
                x += Bend(a, Vector256.Create(next.Slice(i, 32)).AsUInt16(), c);
                m += Bend(a, d, c);
                r += Pairs(Distance(d, b));
            }
            s.Add(Vector256.Sum(Vector256.WidenLower(p) + Vector256.WidenUpper(p)), Vector256.Sum(Vector256.WidenLower(x) + Vector256.WidenUpper(x)), Vector256.Sum(Vector256.WidenLower(m) + Vector256.WidenUpper(m)), 2 * Vector256.Sum(Vector256.WidenLower(r) + Vector256.WidenUpper(r)));
        }
        return i;
    }

    // |a + c - 2b| = |max(a - b, 0) - max(b - c, 0)| + |max(b - a, 0) - max(c - b, 0)|
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Bend(Vector256<byte> a, Vector256<byte> b, Vector256<byte> c) =>
        Avx2.SumAbsoluteDifferences(Avx2.SubtractSaturate(a, b), Avx2.SubtractSaturate(b, c)).AsUInt64() + Avx2.SumAbsoluteDifferences(Avx2.SubtractSaturate(b, a), Avx2.SubtractSaturate(c, b)).AsUInt64();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> Bend(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> c) =>
        Pairs(Distance(Vector256.SubtractSaturate(a, b), Vector256.SubtractSaturate(b, c))) + Pairs(Distance(Vector256.SubtractSaturate(b, a), Vector256.SubtractSaturate(c, b)));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> Distance(Vector256<ushort> a, Vector256<ushort> b) => Vector256.Max(a, b) - Vector256.Min(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> Pairs(Vector256<ushort> v) => (v.AsUInt32() >>> 16) + (v.AsUInt32() & Vector256.Create(0xFFFFu));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<ulong> Bend(Vector512<byte> a, Vector512<byte> b, Vector512<byte> c) =>
        Avx512BW.SumAbsoluteDifferences(Avx512BW.SubtractSaturate(a, b), Avx512BW.SubtractSaturate(b, c)).AsUInt64() + Avx512BW.SumAbsoluteDifferences(Avx512BW.SubtractSaturate(b, a), Avx512BW.SubtractSaturate(c, b)).AsUInt64();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<uint> Bend(Vector512<ushort> a, Vector512<ushort> b, Vector512<ushort> c) =>
        Pairs(Distance(Vector512.SubtractSaturate(a, b), Vector512.SubtractSaturate(b, c))) + Pairs(Distance(Vector512.SubtractSaturate(b, a), Vector512.SubtractSaturate(c, b)));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<ushort> Distance(Vector512<ushort> a, Vector512<ushort> b) => Vector512.Max(a, b) - Vector512.Min(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<uint> Pairs(Vector512<ushort> v) => (v.AsUInt32() >>> 16) + (v.AsUInt32() & Vector512.Create(0xFFFFu));

    private static string Fixed(long v)
    {
        v = MathUtil.Rescale(v, 100, One);
        return $"{v / 100}.{v % 100:00}";
    }

    private void Analyse()
    {
        Frame prev = _prev!, cur = _cur!, next = _next!;
        long a0 = 0, a1 = 0, delta = 0, g0 = 0, g1 = 0;
        var d = In.Desc;
        bool wide = Depth > 8;
        for (int p = 0; p < d.NbComponents; p++)
        {
            int n = PlaneW(p) * (wide ? 2 : 1), h = PlaneH(p);
            for (int y = 2; y < h - 2; y++)
            {
                ReadOnlySpan<byte> up = cur.Row(p, y - 1, n), down = cur.Row(p, y + 1, n), pr = prev.Row(p, y, n), c = cur.Row(p, y, n), nx = next.Row(p, y, n);
                var s = default(RowSums);
                int done = wide ? Rows16(up, down, pr, c, nx, ref s) : Rows8(up, down, pr, c, nx, ref s);
                if (done < n)
                {
                    up = up[done..];
                    down = down[done..];
                    pr = pr[done..];
                    c = c[done..];
                    nx = nx[done..];
                    s.Add((ulong)Line(up, pr, down, wide), (ulong)Line(up, nx, down, wide), (ulong)Line(up, c, down, wide), (ulong)Line(c, pr, c, wide));
                }
                long x = s.Prev, z = s.Next, g = s.Repeat;
                delta += s.Same;
                if ((y & 1) != 0) (a1, a0, g0) = (a1 + x, a0 + z, g0 + g);
                else (a0, a1, g1) = (a0 + x, a1 + z, g1 + g);
            }
        }
        int type = a0 > _interlace * a1 ? Tff : a1 > _interlace * a0 ? Bff : a1 > _progressive * delta ? Progressive : Undetermined;
        int repeat = g0 > _repeat * g1 ? 1 : g1 > _repeat * g0 ? 2 : 0;
        for (int i = 3; i > 0; i--) _history[i] = _history[i - 1];
        _history[0] = type;
        int best = Undetermined, match = 0;
        foreach (int t in _history)
        {
            if (t == Undetermined) continue;
            if (best == Undetermined) best = t;
            if (t != best) { match = 0; break; }
            match++;
        }
        if (_last == Undetermined ? match != 0 : match > 2) _last = best;
        cur.Flags = _last switch
        {
            Tff => cur.Flags | FrameFlags.Interlaced | FrameFlags.TopFieldFirst, Bff => cur.Flags & ~FrameFlags.TopFieldFirst | FrameFlags.Interlaced, Progressive => cur.Flags & ~FrameFlags.Interlaced, _ => cur.Flags,
        };
        for (int i = 0; i < 3; i++) _repeats[i] = MathUtil.Rescale(_repeats[i], _decay, One);
        for (int i = 0; i < 4; i++) (_pre[i], _post[i]) = (MathUtil.Rescale(_pre[i], _decay, One), MathUtil.Rescale(_post[i], _decay, One));
        _totalRepeats[repeat]++;
        _repeats[repeat] += One;
        _totalPre[type]++;
        _pre[type] += One;
        _totalPost[_last]++;
        _post[_last] += One;
        Meta(cur, "lavfi.idet.repeated.current_frame", s_repeats[repeat]);
        for (int i = 0; i < 3; i++) Meta(cur, "lavfi.idet.repeated." + s_repeats[i], Fixed(_repeats[i]));
        Meta(cur, "lavfi.idet.single.current_frame", s_types[type]);
        for (int i = 0; i < 4; i++) Meta(cur, "lavfi.idet.single." + s_types[i], Fixed(_pre[i]));
        Meta(cur, "lavfi.idet.multiple.current_frame", s_types[_last]);
        for (int i = 0; i < 4; i++) Meta(cur, "lavfi.idet.multiple." + s_types[i], Fixed(_post[i]));
    }

    protected override void OnFrame(int pad, Frame f)
    {
        bool interlaced = (f.Flags & FrameFlags.Interlaced) != 0;
        if (_analyze != 0 && !interlaced && _next is null) { Send(0, f); return; }
        if (_done)
        {
            if (interlaced && _accuracy < 0) f.Flags &= ~FrameFlags.Interlaced;
            Send(0, f);
            return;
        }
        if (_prev is not null) Graph.Recycle(_prev);
        (_prev, _cur, _next) = (_cur, _next, f);
        _cur ??= Clone(f);
        if (_prev is null) return;
        if (_analyze == 0) Analyse();
        else if ((_cur.Flags & FrameFlags.Interlaced) != 0)
        {
            _cur.Flags &= ~FrameFlags.Interlaced;
            Analyse();
            if (_last != Undetermined)
            {
                _accuracy += _last == Progressive ? -1 : 1;
                _analyze--;
            }
            if (_analyze == 1)
            {
                Send(0, Clone(_cur));
                if ((_next!.Flags & FrameFlags.Interlaced) != 0 && _accuracy < 0) _next.Flags &= ~FrameFlags.Interlaced;
                _done = true;
                if (WantInfo) Info($"Final flag accuracy {_accuracy}");
                Send(0, Clone(_next));
                return;
            }
        }
        Send(0, Clone(_cur));
    }

    protected override void OnEof(int pad, long pts)
    {
        if (_cur is not null && !_done) OnFrame(0, Clone(_next!));
        base.OnEof(pad, pts);
    }

    public override void Dispose()
    {
        if (WantInfo)
        {
            Info($"Repeated Fields: Neither:{_totalRepeats[0],6} Top:{_totalRepeats[1],6} Bottom:{_totalRepeats[2],6}");
            Info($"Single frame detection: TFF:{_totalPre[0],6} BFF:{_totalPre[1],6} Progressive:{_totalPre[2],6} Undetermined:{_totalPre[3],6}");
            Info($"Multi frame detection: TFF:{_totalPost[0],6} BFF:{_totalPost[1],6} Progressive:{_totalPost[2],6} Undetermined:{_totalPost[3],6}");
        }
        _prev?.Dispose();
        _cur?.Dispose();
        _next?.Dispose();
    }
}
