// Shared base of the filters described by FilterTables.g.cs, and helpers that several C filters define for themselves (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>A filter whose flags, options and pixel formats come from the C library's declarations.</summary>
public abstract class VideoFilter : Filter
{
    private bool HasFlag(char c) => Options.Spec!.Flags.Contains(c);
    protected override bool GenericTimeline => HasFlag('g');
    protected override bool InternalTimeline => HasFlag('i');
    protected internal override bool MetadataOnly => HasFlag('m');
    protected override bool NeedsWritable => HasFlag('w');

    protected internal override void QueryFormats()
    {
        if (Options.Spec!.PixelFormats is { } f) SetFormats(f);
    }

    /// <summary>A format array of the C sources ("blend.pix_fmts").</summary>
    protected static int[] List(string name) => FilterSpec.List(name);

    /// <summary>ff_formats_pixdesc_filter.</summary>
    protected static int[] Formats(PixFmtFlags want, PixFmtFlags reject) => FormatLists.Where(d => (d.Flags & want) == want && (d.Flags & reject) == 0);

    protected static SharpFFException Invalid(string s) => SharpFFException.InvalidArgument(s);

    /// <summary>Samples per row and rows of plane p of a link.</summary>
    protected static int PlaneW(Link l, int p) => p is 1 or 2 ? MathUtil.CeilRShift(l.Width, l.Desc.Log2ChromaW) : l.Width;
    protected static int PlaneH(Link l, int p) => p is 1 or 2 ? MathUtil.CeilRShift(l.Height, l.Desc.Log2ChromaH) : l.Height;
    protected int PlaneW(int p) => PlaneW(In, p);
    protected int PlaneH(int p) => PlaneH(In, p);
    protected int Depth => In.Desc.Comp[0].Depth;

    /// <summary>av_image_copy_plane.</summary>
    protected static void CopyPlane(Frame d, int dp, Frame s, int sp, int bytes, int rows)
    {
        for (int y = 0; y < rows; y++) s.Row(sp, y, bytes).CopyTo(d.Row(dp, y, bytes));
    }

    /// <summary>A new frame for the output with the properties of <paramref name="f"/>.</summary>
    protected Frame NewLike(Frame f)
    {
        var o = NewVideo(Out);
        o.CopyProps(f);
        return o;
    }

    /// <summary>av_frame_side_data_remove_by_props(AV_SIDE_DATA_PROP_COLOR_DEPENDENT).</summary>
    internal static void DropColorSideData(Frame f) => f.SideData?.RemoveAll(static s => s.Type is 17 or 25 or 32 or 23 or 24 or 11 or 14 or 15 or 36 or 38);

    /// <summary>av_frame_side_data_remove_by_props(AV_SIDE_DATA_PROP_SIZE_DEPENDENT).</summary>
    internal static void DropSizeSideData(Frame f) => f.SideData?.RemoveAll(static s => s.Type is 0 or 8 or 13 or 18 or 22 or 27 or 28);

    /// <summary>C's conversion of a double to int on x86 (int.MinValue outside the range).</summary>
    protected static int ToInt32(double v) => v is > -2147483649.0 and < 2147483648.0 ? (int)v : int.MinValue;
    /// <summary>lrint as an int.</summary>
    protected static int Round(double v) => ToInt32(Math.Round(v));

    protected static void Meta(Frame f, string key, string value) => (f.Metadata ??= [])[key] = value;
    protected static void Meta(Frame f, string key, long value) => Meta(f, key, value.ToString(CultureInfo.InvariantCulture));
    protected static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
    /// <summary>printf("%f").</summary>
    protected static string CFloat(double v, int digits = 6) => double.IsNaN(v) ? double.IsNegative(v) ? "-nan" : "nan" : double.IsInfinity(v) ? v < 0 ? "-inf" : "inf" : v.ToString("F" + digits, CultureInfo.InvariantCulture);
    protected static bool WantInfo => Log.IsEnabled(LogLevel.Info);

    /// <summary>av_ts2timestr.</summary>
    protected static string TimeString(long ts, Rational tb)
    {
        if (ts == FFConst.NoPts) return "NOPTS";
        double v = tb.ToDouble() * ts, log = v == 0 ? double.NegativeInfinity : Math.Floor(Math.Log10(Math.Abs(v)));
        string s = v.ToString("F" + (double.IsFinite(log) && log < 0 ? (int)-log + 5 : 6), CultureInfo.InvariantCulture);
        s = s.TrimEnd('0');
        return s.EndsWith('.') ? s[..^1] : s;
    }

    protected static string PtsString(long ts) => ts == FFConst.NoPts ? "NOPTS" : ts.ToString(CultureInfo.InvariantCulture);

    protected static char TypeChar(PictureType t) => t switch { PictureType.I => 'I', PictureType.P => 'P', PictureType.B => 'B', PictureType.S => 'S', PictureType.SI => 'i', PictureType.SP => 'p', PictureType.BI => 'b', _ => '?' };

    /// <summary>printf("%g") with the given precision.</summary>
    protected static string G(double v, int precision = 6)
    {
        if (double.IsNaN(v)) return double.IsNegative(v) ? "-nan" : "nan";
        if (double.IsInfinity(v)) return v < 0 ? "-inf" : "inf";
        if (v == 0) return double.IsNegative(v) ? "-0" : "0";
        string e = v.ToString("E" + (precision - 1), CultureInfo.InvariantCulture);
        int at = e.IndexOf('E'), x = int.Parse(e.AsSpan(at + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        static string Trim(string s) => s.Contains('.') ? s.TrimEnd('0').TrimEnd('.') : s;
        if (x >= -4 && x < precision) return Trim(v.ToString("F" + (precision - 1 - x), CultureInfo.InvariantCulture));
        return Trim(e[..at]) + "e" + (x < 0 ? "-" : "+") + Math.Abs(x).ToString("00", CultureInfo.InvariantCulture);
    }

    /// <summary>av_div_q.</summary>
    protected static Rational Div(Rational a, Rational b) => Rational.Reduce(a.Num * (long)b.Den, a.Den * (long)b.Num);
    protected static double Seconds(long pts, Rational tb) => pts == FFConst.NoPts ? double.NaN : pts * tb.ToDouble();
}

/// <summary>A filter with several inputs that are joined by a <see cref="FrameSync"/>.</summary>
public abstract class SyncFilter : VideoFilter
{
    protected FrameSync Sync = null!;
    protected override bool UsesFrameSync => true;
    /// <summary>Frames that the synchroniser has not taken yet; in C they are still in the queue of the link.</summary>
    internal Queue<Frame> Waiting(int pad) => Sync[pad].Queue;

    /// <summary>Declares n video inputs and creates the synchroniser.</summary>
    protected void SetInputs(int n)
    {
        InputTypes = new MediaType[n];
        Array.Fill(InputTypes, MediaType.Video);
        Sync = new(this, n, i => Inputs[i]!.Src.Request(), OnEvent, pts => SendEof(0, Rescale(pts, Sync.TimeBase, Out.TimeBase)));
    }

    /// <summary>The usual set-up of filters that are not "dual input": all inputs at the same level.</summary>
    protected void ConfigureAll(SyncExtend before, SyncExtend after, uint sync = 1)
    {
        for (int i = 0; i < Inputs.Length; i++) (Sync[i].TimeBase, Sync[i].Sync, Sync[i].Before, Sync[i].After) = (Inputs[i]!.TimeBase, sync, before, after);
    }

    protected abstract void OnEvent();

    protected override void OnFrame(int pad, Frame f) => Sync.Push(pad, f);
    protected override void OnEof(int pad, long pts) => Sync.PushEof(pad, pts);
    protected internal override bool Request() => !Sync.Finished && Sync.Request();

    /// <summary>The time of the event for the output: av_rescale_q, so an event without a time gets a very early one, which -t does not take for the end.</summary>
    protected long SyncPts => MathUtil.RescaleQ(Sync.Pts, Sync.TimeBase, Out.TimeBase);

    /// <summary>ff_framesync_dualinput_get: the second frame is null while the filter is disabled.</summary>
    protected Frame DualGet(out Frame? second)
    {
        var m = Sync.Take(0) ?? throw Invalid("the main input has no frames"); // an assertion in the C code
        m.Pts = SyncPts;
        second = Enabled ? Sync.Peek(1) : null;
        return m;
    }

    protected Frame DualGetWritable(out Frame? second)
    {
        var m = DualGet(out second);
        MakeWritable(m);
        return m;
    }

    public override void Dispose() => Sync?.Dispose();
}

/// <summary>A filter that takes frames from queues at its inputs (the "activate" filters of the C library that are not based on framesync).</summary>
public abstract class QueueFilter : VideoFilter
{
    private Queue<Frame>[] _queues = [];
    private bool[] _ended = [];
    private long[] _endPts = [];
    private bool _busy;

    protected void SetInputs(int n)
    {
        InputTypes = new MediaType[n];
        Array.Fill(InputTypes, MediaType.Video);
        _queues = new Queue<Frame>[n];
        for (int i = 0; i < n; i++) _queues[i] = new();
        (_ended, _endPts) = (new bool[n], new long[n]);
    }

    protected bool HasFrame(int pad) => _queues[pad].Count > 0;
    protected Frame Take(int pad) => _queues[pad].Dequeue();
    /// <summary>The end was signalled and all frames were taken.</summary>
    protected bool Ended(int pad) => _ended[pad] && _queues[pad].Count == 0;
    protected long EndPts(int pad) => _endPts[pad];

    /// <summary>Makes one step of progress; false when more input is needed.</summary>
    protected abstract bool Step();
    /// <summary>Whether a frame of this input is needed next.</summary>
    protected abstract bool Wants(int pad);

    /// <summary>More frames can be made from the input at hand; they are only made on request, so that they do not pile up.</summary>
    protected virtual bool HasMore => false;

    private void Activate()
    {
        if (_busy) return;
        _busy = true;
        try { while (!AllOutputsDone && Step() && !HasMore) { } }
        finally { _busy = false; }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        _queues[pad].Enqueue(f);
        Activate();
    }

    protected override void OnEof(int pad, long pts)
    {
        (_ended[pad], _endPts[pad]) = (true, pts);
        Activate();
    }

    protected internal override bool Request()
    {
        if (HasMore && !_busy)
        {
            Activate();
            return true;
        }
        bool any = false;
        for (int i = 0; i < _queues.Length; i++) if (Wants(i) && Inputs[i] is { Eof: false, Closed: false } l) any |= l.Src.Request();
        return any;
    }

    public override void Dispose()
    {
        foreach (var q in _queues) while (q.TryDequeue(out var f)) f.Dispose();
    }
}

/// <summary>Sample access, used as a type argument so that loops are compiled once per sample size.</summary>
internal interface IPix
{
    static abstract int Size { get; }
    static abstract int Get(ReadOnlySpan<byte> s, int i);
    static abstract void Put(Span<byte> s, int i, int v);
    /// <summary>Eight samples from index i.</summary>
    static abstract Vector256<int> Load8(ReadOnlySpan<byte> s, int i);
    /// <summary>Stores the low bits of eight values.</summary>
    static abstract void Store8(Span<byte> s, int i, Vector256<int> v);
}

internal readonly struct U8 : IPix
{
    public static int Size => 1;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Get(ReadOnlySpan<byte> s, int i) => s[i];
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Put(Span<byte> s, int i, int v) => s[i] = (byte)v;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> Load8(ReadOnlySpan<byte> s, int i) =>
        Pix.Widen(Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(i, 8))).AsByte()));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Store8(Span<byte> s, int i, Vector256<int> v)
    {
        var w = Vector128.Narrow(v.GetLower(), v.GetUpper()).AsUInt16();
        BinaryPrimitives.WriteUInt64LittleEndian(s.Slice(i, 8), Vector128.Narrow(w, w).AsUInt64().ToScalar());
    }
}

internal readonly struct U16 : IPix
{
    public static int Size => 2;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Get(ReadOnlySpan<byte> s, int i) => BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(2 * i, 2));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Put(Span<byte> s, int i, int v) => BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(2 * i, 2), (ushort)v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> Load8(ReadOnlySpan<byte> s, int i) =>
        Pix.Widen(Vector128.Create(s.Slice(2 * i, 16)).AsUInt16());
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Store8(Span<byte> s, int i, Vector256<int> v) =>
        Vector128.Narrow(v.GetLower(), v.GetUpper()).AsByte().CopyTo(s.Slice(2 * i, 16));
}

internal static class Pix
{
    /// <summary>pmaddwd.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> MulAdd(Vector256<short> a, Vector256<short> b)
    {
        if (Avx2.IsSupported) return Avx2.MultiplyAddAdjacent(a, b);
        var (x, y) = (a.AsInt32(), b.AsInt32());
        return (x << 16 >> 16) * (y << 16 >> 16) + (x >> 16) * (y >> 16);
    }

    /// <summary>A factor for <see cref="Mul"/>.</summary>
    public static Vector256<int> Factor(int f) => Vector256.Create(f & 0xffff);
    /// <summary>Products of values that fit into 16 bits, faster than a 32-bit multiplication.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> Mul(Vector256<int> v, Vector256<int> factor) => MulAdd(v.AsInt16(), factor.AsInt16());

    /// <summary>Squares of values that fit into 16 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> Square(Vector256<int> v) => MulAdd(v.AsInt16(), (v & Vector256.Create(0xffff)).AsInt16());

    /// <summary>Widens a row of samples to ints.</summary>
    public static void Load<T>(ReadOnlySpan<byte> s, Span<int> d) where T : struct, IPix
    {
        int x = 0;
        for (; x <= d.Length - 8; x += 8) T.Load8(s, x).CopyTo(d[x..]);
        for (; x < d.Length; x++) d[x] = T.Get(s, x);
    }

    /// <summary>Stores a row of values that are in range.</summary>
    public static void Store<T>(ReadOnlySpan<int> s, Span<byte> d) where T : struct, IPix
    {
        int x = 0;
        for (; x <= s.Length - 8; x += 8) T.Store8(d, x, Vector256.Create(s.Slice(x, 8)));
        for (; x < s.Length; x++) T.Put(d, x, s[x]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> Widen(Vector128<ushort> v) =>
        Avx2.IsSupported ? Avx2.ConvertToVector256Int32(v) : Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v)).AsInt32();

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float F32(ReadOnlySpan<byte> s, int i) => BinaryPrimitives.ReadSingleLittleEndian(s.Slice(4 * i, 4));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void F32(Span<byte> s, int i, float v) => BinaryPrimitives.WriteSingleLittleEndian(s.Slice(4 * i, 4), v);

    /// <summary>ff_scene_sad: sum of absolute differences of two rows.</summary>
    public static ulong Sad(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, bool wide)
    {
        ulong total = 0;
        int i = 0;
        b = b[..a.Length];
        if (!wide)
        {
            if (Avx2.IsSupported)
            {
                var sum = Vector256<ulong>.Zero;
                for (; i <= a.Length - 32; i += 32) sum += Avx2.SumAbsoluteDifferences(Vector256.Create(a.Slice(i, 32)), Vector256.Create(b.Slice(i, 32))).AsUInt64();
                total = Vector256.Sum(sum);
            }
            if (Sse2.IsSupported)
                for (; i <= a.Length - 16; i += 16) total += Vector128.Sum(Sse2.SumAbsoluteDifferences(Vector128.Create(a.Slice(i, 16)), Vector128.Create(b.Slice(i, 16))).AsUInt64());
            for (; i < a.Length; i++) total += (ulong)Math.Abs(a[i] - b[i]);
            return total;
        }
        for (; i <= a.Length - 32;)
        {
            // at most 32768 / 2 sums of two 16-bit values fit into 32 bits
            var sum = Vector256<uint>.Zero;
            int end = Math.Min(a.Length - 32, i + 32 * 16384);
            for (; i <= end; i += 32)
            {
                var (x, y) = (Vector256.Create(a.Slice(i, 32)).AsUInt16(), Vector256.Create(b.Slice(i, 32)).AsUInt16());
                var d = Vector256.Max(x, y) - Vector256.Min(x, y);
                sum += (d.AsUInt32() >> 16) + (d.AsUInt32() & Vector256.Create(0xFFFFu));
            }
            var (l, h) = Vector256.Widen(sum);
            total += Vector256.Sum(l + h);
        }
        for (; i + 1 < a.Length; i += 2) total += (ulong)Math.Abs(U16.Get(a, i >> 1) - U16.Get(b, i >> 1));
        return total;
    }

    /// <summary>RGB_TO_Y_CCIR and friends of libavutil/colorspace.h.</summary>
    public static int RgbToYCcir(int r, int g, int b) => (263 * r + 516 * g + 100 * b + (512 + 16384)) >> 10;
    public static int RgbToUCcir(int r, int g, int b) => ((-152 * r - 298 * g + 450 * b + 512 - 1) >> 10) + 128;
    public static int RgbToVCcir(int r, int g, int b) => ((450 * r - 377 * g - 73 * b + 512 - 1) >> 10) + 128;
    public static int RgbToYBt709(int r, int g, int b) => (187 * r + 629 * g + 63 * b + (512 + 16384)) >> 10;
    public static int RgbToUBt709(int r, int g, int b) => ((-103 * r - 347 * g + 450 * b + 512 - 1) >> 10) + 128;
    public static int RgbToVBt709(int r, int g, int b) => ((450 * r - 409 * g - 41 * b + 512 - 1) >> 10) + 128;

    /// <summary>Fills a row with one sample value.</summary>
    public static void Fill(Span<byte> row, int v, bool wide)
    {
        if (!wide) { row.Fill((byte)v); return; }
        for (int i = 0; i + 1 < row.Length; i += 2) BinaryPrimitives.WriteUInt16LittleEndian(row[i..], (ushort)v);
    }
}
