// Port of libavfilter/yadif_common.c, vf_yadif.c, vf_bwdif.c and bwdifdsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;
using static SharpFF.Util.PixelFormat;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    private static void RegisterDeinterlace()
    {
        Add("yadif", "mode=0 parity=-1 deint=0", static () => new YadifFilter());
        Add("bwdif", "mode=1 parity=-1 deint=0", static () => new BwdifFilter());
    }
}

/// <summary>The frame queue and timestamp logic shared by yadif and bwdif.</summary>
public abstract class DeinterlaceFilter : Filter
{
    protected enum Field { Normal, BackEnd, End }
    protected Frame? Prev, Cur, Next;
    protected Field CurrentField;
    protected int Mode;
    private int _parity, _multiplier;
    private bool _onlyInterlaced;
    private CaptionFifo _captions = null!;

    protected override bool InternalTimeline => true;

    protected internal override void Init()
    {
        Mode = Options.Int("mode", 0, this is YadifFilter ? 3 : 1, ("send_frame", 0), ("send_field", 1), ("send_frame_nospatial", 2), ("send_field_nospatial", 3));
        _parity = Options.Int("parity", -1, 1, ("tff", 0), ("bff", 1), ("auto", -1));
        _onlyInterlaced = Options.Int("deint", 0, 1, ("all", 0), ("interlaced", 1)) == 1;
    }

    protected internal override void ConfigureOutput(Link o)
    {
        var tb = In.TimeBase;
        (o.Width, o.Height) = (In.Width, In.Height);
        var half = Rational.Reduce(tb.Num, tb.Den * 2L);
        bool exact = (long)half.Num * tb.Den * 2 == (long)half.Den * tb.Num;
        (o.TimeBase, _multiplier) = exact ? (half, 2) : (tb, 1);
        if (o.Width < 3 || o.Height < 3) throw SharpFFException.InvalidArgument($"{Name}: Video of less than 3 columns or lines is not supported");
        if ((Mode & 1) != 0) o.FrameRate = In.FrameRate.Num == 0 ? In.FrameRate : Rational.Reduce(In.FrameRate.Num * 2L, In.FrameRate.Den);
        _captions = new(o.FrameRate);
    }

    /// <summary>Interpolates the lines of the other parity of plane <paramref name="p"/>.</summary>
    protected abstract void FilterPlane(Frame dst, int p, int w, int h, int parity, bool tff);

    private void Apply(Frame dst, int parity, bool tff)
    {
        var d = Out.Desc;
        for (int p = 0; p < d.Comp.Length; p++)
        {
            bool chroma = p is 1 or 2;
            FilterPlane(dst, p, chroma ? MathUtil.CeilRShift(dst.Width, d.Log2ChromaW) : dst.Width, chroma ? MathUtil.CeilRShift(dst.Height, d.Log2ChromaH) : dst.Height, parity, tff);
        }
        if (CurrentField == Field.End) CurrentField = Field.Normal;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        _captions.Extract(f);
        if (Prev is not null) Graph.Recycle(Prev);
        (Prev, Cur, Next) = (Cur, Next, f);
        if (Cur is null)
        {
            Cur = Clone(f);
            CurrentField = Field.End;
        }
        if (Prev is null) return;
        bool interlaced = (Cur.Flags & FrameFlags.Interlaced) != 0;
        if (!Enabled || _onlyInterlaced && (!interlaced || (Prev.Flags & FrameFlags.Interlaced) == 0 && Prev.RepeatPict != 0 || (Next.Flags & FrameFlags.Interlaced) == 0 && Next.RepeatPict != 0))
        {
            var c = Clone(Cur);
            Graph.Recycle(Prev);
            Prev = null;
            if (c.Pts != FFConst.NoPts) c.Pts *= _multiplier;
            c.Duration *= _multiplier;
            _captions.Inject(c);
            Send(0, c);
            return;
        }
        bool tff = _parity == -1 ? !interlaced || (Cur.Flags & FrameFlags.TopFieldFirst) != 0 : _parity == 0;
        var o = NewVideo(Out);
        o.CopyProps(Cur);
        o.Flags &= ~FrameFlags.Interlaced;
        if (o.Pts != FFConst.NoPts) o.Pts *= _multiplier;
        if ((Mode & 1) == 0) o.Duration *= _multiplier;
        else if (_multiplier == 1) o.Duration >>= 1;
        Apply(o, tff ? 0 : 1, tff);
        _captions.Inject(o);
        Send(0, o);
        if ((Mode & 1) == 0) return;

        o = NewVideo(Out);
        o.CopyProps(Cur);
        o.Flags &= ~FrameFlags.Interlaced;
        if (CurrentField == Field.BackEnd) CurrentField = Field.End;
        Apply(o, tff ? 1 : 0, tff);
        if (Next.Pts != FFConst.NoPts && Cur.Pts != FFConst.NoPts)
        {
            o.Pts = Cur.Pts + Next.Pts;
            if (_multiplier == 1)
            {
                o.Pts >>= 1;
                o.Duration >>= 1;
            }
        }
        else o.Pts = FFConst.NoPts;
        _captions.Inject(o);
        Send(0, o);
    }

    protected override void OnEof(int pad, long pts)
    {
        if (Cur is not null)
        {
            var n = Clone(Next!);
            CurrentField = Field.BackEnd;
            n.Pts = unchecked(Next!.Pts * 2 - Cur.Pts);
            OnFrame(0, n);
        }
        base.OnEof(pad, pts);
    }

    public override void Dispose()
    {
        Prev?.Dispose();
        Cur?.Dispose();
        Next?.Dispose();
    }

    // ----- sample access shared by both filters: lanes are short for up to 14 bits, int above -----

    /// <summary>The lane type T has to hold sums of the samples; bytes is the sample size.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected static Vector256<T> Load<T>(ReadOnlySpan<byte> s, int x, int bytes) where T : unmanaged
    {
        if (typeof(T) == typeof(short))
            return bytes == 1 ? Vector256.WidenLower(Vector128.Create(s.Slice(x, 16)).ToVector256()).As<ushort, T>() : Vector256.Create(s.Slice(2 * x, 32)).As<byte, T>();
        return Vector256.WidenLower(Vector128.Create(s.Slice(2 * x, 16)).ToVector256().AsUInt16()).As<uint, T>();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected static void Store<T>(Vector256<T> v, Span<byte> d, int x, int bytes) where T : unmanaged
    {
        if (typeof(T) == typeof(short))
        {
            var t = v.As<T, ushort>();
            if (bytes == 1) Vector128.Narrow(t.GetLower(), t.GetUpper()).CopyTo(d[x..]);
            else t.AsByte().CopyTo(d[(2 * x)..]);
        }
        else
        {
            var t = v.As<T, uint>();
            Vector128.Narrow(t.GetLower(), t.GetUpper()).AsByte().CopyTo(d[(2 * x)..]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected static int Get(ReadOnlySpan<byte> s, int x, int bytes) => bytes == 1 ? s[x] : BinaryPrimitives.ReadUInt16LittleEndian(s[(2 * x)..]);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected static void Put(Span<byte> s, int x, int bytes, int v)
    {
        if (bytes == 1) s[x] = (byte)v;
        else BinaryPrimitives.WriteUInt16LittleEndian(s[(2 * x)..], (ushort)v);
    }
    protected static int Max3(int a, int b, int c) => Math.Max(Math.Max(a, b), c);
    protected static int Min3(int a, int b, int c) => Math.Min(Math.Min(a, b), c);
}

public sealed class YadifFilter : DeinterlaceFilter
{
    protected internal override void QueryFormats() => SetFormats(FormatLists.Of(Yuv420p, Yuv422p, Yuv444p, Yuv410p, Yuv411p, Yuv440p, Gray, Gray16le, Yuvj420p, Yuvj422p, Yuvj444p, Yuvj440p,
        Yuv420p9le, Yuv422p9le, Yuv444p9le, Yuv420p10le, Yuv422p10le, Yuv444p10le, Yuv420p12le, Yuv422p12le, Yuv444p12le, Yuv420p14le, Yuv422p14le, Yuv444p14le,
        Yuv420p16le, Yuv422p16le, Yuv444p16le, Yuva420p, Yuva422p, Yuva444p, Gbrp, Gbrp9le, Gbrp10le, Gbrp12le, Gbrp14le, Gbrp16le, Gbrap));

    /// <summary>The input rows needed for one output row.</summary>
    private ref struct Rows
    {
        public ReadOnlySpan<byte> C, E, PrevC, PrevE, NextC, NextE, P2, N2, P2B, N2B, P2F, N2F;
    }

    protected override void FilterPlane(Frame dst, int p, int w, int h, int parity, bool tff)
    {
        int depth = Out.Desc.Comp[p].Depth, bytes = depth > 8 ? 2 : 1, n = w * bytes;
        bool second = (parity ^ (tff ? 1 : 0)) != 0;
        for (int y = 0; y < h; y++)
        {
            var d = dst.Row(p, y, n);
            if (((y ^ parity) & 1) == 0) { Cur!.Row(p, y, n).CopyTo(d); continue; }
            int up = y > 0 ? -1 : 1, down = y + 1 < h ? 1 : -1;
            int Clamp(int v) => Math.Clamp(v, 0, h - 1); // planes of one line
            Frame p2 = second ? Prev! : Cur!, n2 = second ? Cur! : Next!;
            int a = Clamp(y + up), b = Clamp(y + down), a2 = Clamp(y + 2 * up), b2 = Clamp(y + 2 * down);
            var r = new Rows
            {
                C = Cur!.Row(p, a, n), E = Cur.Row(p, b, n), PrevC = Prev!.Row(p, a, n), PrevE = Prev.Row(p, b, n), NextC = Next!.Row(p, a, n), NextE = Next.Row(p, b, n),
                P2 = p2.Row(p, y, n), N2 = n2.Row(p, y, n), P2B = p2.Row(p, a2, n), N2B = n2.Row(p, a2, n), P2F = p2.Row(p, b2, n), N2F = n2.Row(p, b2, n),
            };
            int mode = y == 1 || y + 2 == h ? 2 : Mode, x = Math.Min(3, w);
            Scalar(d, r, 0, x, bytes, mode, false);
            if (Vector256.IsHardwareAccelerated)
            {
                if (depth <= 8) x = Line<short>(d, r, x, w - 3, 1, mode);
                else if (depth <= 12) x = Line<short>(d, r, x, w - 3, 2, mode); // the 10-bit asm overflows at 14 bits, the C code does not
                else x = Line<int>(d, r, x, w - 3, 2, mode);
            }
            Scalar(d, r, x, w - 3, bytes, mode, true);
            Scalar(d, r, Math.Max(x, w - 3), w, bytes, mode, false);
        }
    }

    private static int Line<T>(Span<byte> d, in Rows r, int x, int end, int bytes, int mode) where T : unmanaged, IBinaryInteger<T>
    {
        var one = Vector256<T>.One;
        ReadOnlySpan<byte> cr = r.C, er = r.E;
        for (; x <= end - Vector256<T>.Count; x += Vector256<T>.Count)
        {
            Vector256<T> c = Load<T>(cr, x, bytes), e = Load<T>(er, x, bytes), p2 = Load<T>(r.P2, x, bytes), n2 = Load<T>(r.N2, x, bytes);
            var m = p2 + n2 >> 1;
            var diff = Vector256.Abs(p2 - n2) >> 1;
            diff = Vector256.Max(diff, Vector256.Abs(Load<T>(r.PrevC, x, bytes) - c) + Vector256.Abs(Load<T>(r.PrevE, x, bytes) - e) >> 1);
            diff = Vector256.Max(diff, Vector256.Abs(Load<T>(r.NextC, x, bytes) - c) + Vector256.Abs(Load<T>(r.NextE, x, bytes) - e) >> 1);
            var pred = c + e >> 1;

            Vector256<T> cm3 = Load<T>(cr, x - 3, bytes), cm2 = Load<T>(cr, x - 2, bytes), cm1 = Load<T>(cr, x - 1, bytes), c1 = Load<T>(cr, x + 1, bytes), c2 = Load<T>(cr, x + 2, bytes), c3 = Load<T>(cr, x + 3, bytes);
            Vector256<T> em3 = Load<T>(er, x - 3, bytes), em2 = Load<T>(er, x - 2, bytes), em1 = Load<T>(er, x - 1, bytes), e1 = Load<T>(er, x + 1, bytes), e2 = Load<T>(er, x + 2, bytes), e3 = Load<T>(er, x + 3, bytes);
            var score = Vector256.Abs(cm1 - em1) + Vector256.Abs(c - e) + Vector256.Abs(c1 - e1) - one;
            // direction -1, then -2 where -1 was better
            var s = Vector256.Abs(cm2 - e) + Vector256.Abs(cm1 - e1) + Vector256.Abs(c - e2);
            var k = Vector256.LessThan(s, score);
            score = Vector256.ConditionalSelect(k, s, score);
            pred = Vector256.ConditionalSelect(k, cm1 + e1 >> 1, pred);
            s = Vector256.Abs(cm3 - e1) + Vector256.Abs(cm2 - e2) + Vector256.Abs(cm1 - e3);
            k &= Vector256.LessThan(s, score);
            score = Vector256.ConditionalSelect(k, s, score);
            pred = Vector256.ConditionalSelect(k, cm2 + e2 >> 1, pred);
            // directions 1 and 2
            s = Vector256.Abs(c - em2) + Vector256.Abs(c1 - em1) + Vector256.Abs(c2 - e);
            k = Vector256.LessThan(s, score);
            score = Vector256.ConditionalSelect(k, s, score);
            pred = Vector256.ConditionalSelect(k, c1 + em1 >> 1, pred);
            s = Vector256.Abs(c1 - em3) + Vector256.Abs(c2 - em2) + Vector256.Abs(c3 - em1);
            k &= Vector256.LessThan(s, score);
            pred = Vector256.ConditionalSelect(k, c2 + em2 >> 1, pred);

            if ((mode & 2) == 0)
            {
                var b = (Load<T>(r.P2B, x, bytes) + Load<T>(r.N2B, x, bytes) >> 1) - c;
                var f = (Load<T>(r.P2F, x, bytes) + Load<T>(r.N2F, x, bytes) >> 1) - e;
                Vector256<T> de = m - e, dc = m - c;
                var max = Vector256.Max(Vector256.Max(de, dc), Vector256.Min(b, f));
                var min = Vector256.Min(Vector256.Min(de, dc), Vector256.Max(b, f));
                diff = Vector256.Max(Vector256.Max(diff, min), -max);
            }
            Store(Vector256.Min(Vector256.Max(pred, m - diff), m + diff), d, x, bytes);
        }
        return x;
    }

    private static void Scalar(Span<byte> dst, in Rows r, int x, int end, int bytes, int mode, bool spatial)
    {
        for (; x < end; x++)
        {
            int c = Get(r.C, x, bytes), e = Get(r.E, x, bytes), p2 = Get(r.P2, x, bytes), n2 = Get(r.N2, x, bytes), d = (p2 + n2) >> 1;
            int diff = Max3(Math.Abs(p2 - n2) >> 1, (Math.Abs(Get(r.PrevC, x, bytes) - c) + Math.Abs(Get(r.PrevE, x, bytes) - e)) >> 1, (Math.Abs(Get(r.NextC, x, bytes) - c) + Math.Abs(Get(r.NextE, x, bytes) - e)) >> 1);
            int pred = (c + e) >> 1;
            if (spatial)
            {
                int score = Score(r, x, 0, bytes) - 1;
                for (int dir = -1; dir <= 1; dir += 2)
                    for (int j = dir; Math.Abs(j) <= 2; j += dir)
                    {
                        int s = Score(r, x, j, bytes);
                        if (s >= score) break;
                        score = s;
                        pred = (Get(r.C, x + j, bytes) + Get(r.E, x - j, bytes)) >> 1;
                    }
            }
            if ((mode & 2) == 0)
            {
                int b = (Get(r.P2B, x, bytes) + Get(r.N2B, x, bytes)) >> 1, f = (Get(r.P2F, x, bytes) + Get(r.N2F, x, bytes)) >> 1;
                diff = Max3(diff, Min3(d - e, d - c, Math.Max(b - c, f - e)), -Max3(d - e, d - c, Math.Min(b - c, f - e)));
            }
            if (pred > d + diff) pred = d + diff;
            else if (pred < d - diff) pred = d - diff;
            Put(dst, x, bytes, pred);
        }
    }

    private static int Score(in Rows r, int x, int j, int bytes) =>
        Math.Abs(Get(r.C, x - 1 + j, bytes) - Get(r.E, x - 1 - j, bytes)) + Math.Abs(Get(r.C, x + j, bytes) - Get(r.E, x - j, bytes)) + Math.Abs(Get(r.C, x + 1 + j, bytes) - Get(r.E, x + 1 - j, bytes));
}

public sealed class BwdifFilter : DeinterlaceFilter
{
    protected internal override void QueryFormats() => SetFormats(FormatLists.Of(Yuv410p, Yuv411p, Yuv420p, Yuv422p, Yuv440p, Yuv444p, Yuvj411p, Yuvj420p, Yuvj422p, Yuvj440p, Yuvj444p,
        Yuv420p9le, Yuv422p9le, Yuv444p9le, Yuv420p10le, Yuv422p10le, Yuv444p10le, Yuv420p12le, Yuv422p12le, Yuv444p12le, Yuv420p14le, Yuv422p14le, Yuv444p14le, Yuv420p16le, Yuv422p16le, Yuv444p16le,
        Yuva420p, Yuva422p, Yuva444p, Yuva420p9le, Yuva422p9le, Yuva444p9le, Yuva420p10le, Yuva422p10le, Yuva444p10le, Yuva420p16le, Yuva422p16le, Yuva444p16le,
        Gbrp, Gbrp9le, Gbrp10le, Gbrp12le, Gbrp14le, Gbrp16le, Gbrap, Gbrap16le, Gray, Gray16le));

    protected internal override void ConfigureOutput(Link o)
    {
        base.ConfigureOutput(o);
        if (MathUtil.CeilRShift(o.Width, o.Desc.Log2ChromaW) < 3 || MathUtil.CeilRShift(o.Height, o.Desc.Log2ChromaH) < 4)
            throw SharpFFException.InvalidArgument("bwdif: Video with planes less than 3 columns or 4 lines is not supported");
    }

    /// <summary>c, e: neighbours in the current frame; P2/N2 with B, F at two and 4 at four lines distance; C3/E3 at three lines.</summary>
    private ref struct Rows
    {
        public ReadOnlySpan<byte> C, E, C3, E3, PrevC, PrevE, NextC, NextE, P2, N2, P2B, N2B, P2F, N2F, P2B4, N2B4, P2F4, N2F4;
    }

    protected override void FilterPlane(Frame dst, int p, int w, int h, int parity, bool tff)
    {
        int depth = Out.Desc.Comp[p].Depth, bytes = depth > 8 ? 2 : 1, n = w * bytes, clip = (1 << depth) - 1;
        bool second = (parity ^ (tff ? 1 : 0)) != 0;
        Frame p2 = second ? Prev! : Cur!, n2 = second ? Cur! : Next!;
        for (int y = 0; y < h; y++)
        {
            var d = dst.Row(p, y, n);
            if (((y ^ parity) & 1) == 0) { Cur!.Row(p, y, n).CopyTo(d); continue; }
            int up = y > 0 ? y - 1 : y + 1, down = y + 1 < h ? y + 1 : y - 1;
            var r = new Rows { C = Cur!.Row(p, up, n), E = Cur.Row(p, down, n) };
            if (CurrentField == Field.End)
            {
                r.E3 = Cur.Row(p, y + 3 < h ? y + 3 : y - 1, n);
                r.C3 = Cur.Row(p, y > 2 ? y - 3 : y + 1, n);
                Intra(d, r, w, bytes, clip);
                continue;
            }

            r.PrevC = Prev!.Row(p, up, n);
            r.PrevE = Prev.Row(p, down, n);
            r.NextC = Next!.Row(p, up, n);
            r.NextE = Next.Row(p, down, n);
            r.P2 = p2.Row(p, y, n);
            r.N2 = n2.Row(p, y, n);
            r.P2B = r.N2B = r.P2F = r.N2F = r.C3 = r.E3 = r.P2B4 = r.N2B4 = r.P2F4 = r.N2F4 = r.C;
            // 0: temporal only, 1: with spatial check, 2: complete filter
            int kind = y < 2 || y + 3 > h ? 0 : y < 4 || y + 5 > h ? 1 : 2, x = 0;
            if (kind > 0)
            {
                r.P2B = p2.Row(p, y - 2, n);
                r.N2B = n2.Row(p, y - 2, n);
                r.P2F = p2.Row(p, y + 2, n);
                r.N2F = n2.Row(p, y + 2, n);
            }
            if (kind > 1)
            {
                r.C3 = Cur.Row(p, y - 3, n);
                r.E3 = Cur.Row(p, y + 3, n);
                r.P2B4 = p2.Row(p, y - 4, n);
                r.N2B4 = n2.Row(p, y - 4, n);
                r.P2F4 = p2.Row(p, y + 4, n);
                r.N2F4 = n2.Row(p, y + 4, n);
            }
            if (Avx2.IsSupported)
            {
                if (depth <= 8) x = Line<short>(d, r, w, 1, kind, clip);
                else if (depth <= 12) x = Line<short>(d, r, w, 2, kind, clip);
                else x = Line<int>(d, r, w, 2, kind, clip);
            }
            Scalar(d, r, x, w, bytes, kind, clip);
        }
    }

    private static void Intra(Span<byte> d, in Rows r, int w, int bytes, int clip)
    {
        int x = 0;
        if (Vector256.IsHardwareAccelerated && bytes == 1)
            for (; x <= w - 16; x += 16)
            {
                Vector256<short> a = Load<short>(r.C, x, 1) + Load<short>(r.E, x, 1), b = Load<short>(r.C3, x, 1) + Load<short>(r.E3, x, 1);
                var (a0, a1) = Vector256.Widen(a);
                var (b0, b1) = Vector256.Widen(b);
                var lo = a0 * 5077 - b0 * 981 >> 13;
                var hi = a1 * 5077 - b1 * 981 >> 13;
                Store(Vector256.Min(Vector256.Max(Vector256.Narrow(lo, hi), Vector256<short>.Zero), Vector256.Create((short)clip)), d, x, 1);
            }
        for (; x < w; x++) Put(d, x, bytes, Math.Clamp((5077 * (Get(r.C, x, bytes) + Get(r.E, x, bytes)) - 981 * (Get(r.C3, x, bytes) + Get(r.E3, x, bytes))) >> 13, 0, clip));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Pair(Vector256<short> v, short a, short b) => Avx2.MultiplyAddAdjacent(v, Vector256.Create(a, b, a, b, a, b, a, b, a, b, a, b, a, b, a, b));

    private static int Line<T>(Span<byte> dst, in Rows r, int w, int bytes, int kind, int clip) where T : unmanaged, IBinaryInteger<T>
    {
        // rows of the same length need only one bounds check
        int x = 0, n = w * bytes;
        dst = dst[..n];
        ReadOnlySpan<byte> rC = r.C[..n], rE = r.E[..n], rP2 = r.P2[..n], rN2 = r.N2[..n];
        ReadOnlySpan<byte> rPrevC = r.PrevC[..n], rPrevE = r.PrevE[..n], rNextC = r.NextC[..n], rNextE = r.NextE[..n];
        ReadOnlySpan<byte> rP2B = r.P2B[..n], rN2B = r.N2B[..n], rP2F = r.P2F[..n], rN2F = r.N2F[..n];
        ReadOnlySpan<byte> rC3 = r.C3[..n], rE3 = r.E3[..n], rP2B4 = r.P2B4[..n], rN2B4 = r.N2B4[..n], rP2F4 = r.P2F4[..n], rN2F4 = r.N2F4[..n];
        var vmax = Vector256.Create(T.CreateTruncating(clip));
        for (; x <= w - Vector256<T>.Count; x += Vector256<T>.Count)
        {
            Vector256<T> c = Load<T>(rC, x, bytes), e = Load<T>(rE, x, bytes), p2 = Load<T>(rP2, x, bytes), n2 = Load<T>(rN2, x, bytes);
            var sum = p2 + n2;
            var d = sum >> 1;
            var t0 = Vector256.Abs(p2 - n2);
            var diff = t0 >> 1;
            diff = Vector256.Max(diff, Vector256.Abs(Load<T>(rPrevC, x, bytes) - c) + Vector256.Abs(Load<T>(rPrevE, x, bytes) - e) >> 1);
            diff = Vector256.Max(diff, Vector256.Abs(Load<T>(rNextC, x, bytes) - c) + Vector256.Abs(Load<T>(rNextE, x, bytes) - e) >> 1);
            var still = Vector256.Equals(diff, Vector256<T>.Zero);
            Vector256<T> s2 = default, interpol = c + e >> 1;
            if (kind > 0)
            {
                Vector256<T> sb = Load<T>(rP2B, x, bytes) + Load<T>(rN2B, x, bytes), sf = Load<T>(rP2F, x, bytes) + Load<T>(rN2F, x, bytes);
                Vector256<T> b = (sb >> 1) - c, f = (sf >> 1) - e, de = d - e, dc = d - c;
                s2 = sb + sf;
                var max = Vector256.Max(Vector256.Max(de, dc), Vector256.Min(b, f));
                var min = Vector256.Min(Vector256.Min(de, dc), Vector256.Max(b, f));
                diff = Vector256.Max(Vector256.Max(diff, min), -max);
            }
            if (kind > 1)
            {
                var ce = c + e;
                var ce3 = Load<T>(rC3, x, bytes) + Load<T>(rE3, x, bytes);
                var s4 = Load<T>(rP2B4, x, bytes) + Load<T>(rN2B4, x, bytes) + Load<T>(rP2F4, x, bytes) + Load<T>(rN2F4, x, bytes);
                var useHf = Vector256.GreaterThan(Vector256.Abs(c - e), t0);
                Vector256<T> hf, sp;
                if (typeof(T) == typeof(short))
                {
                    Vector256<short> vce = ce.As<T, short>(), vce3 = ce3.As<T, short>(), vs = sum.As<T, short>(), v2 = s2.As<T, short>(), v4 = s4.As<T, short>();
                    Vector256<short> cl = Avx2.UnpackLow(vce, vce3), ch = Avx2.UnpackHigh(vce, vce3);
                    sp = Avx2.PackSignedSaturate(Pair(cl, 5077, -981) >> 13, Pair(ch, 5077, -981) >> 13).As<short, T>();
                    var z = Vector256<short>.Zero;
                    var l = (Pair(Avx2.UnpackLow(vs, v2), 5570, -3801) + Pair(Avx2.UnpackLow(v4, z), 1016, 0) >> 2) + Pair(cl, 4309, -213) >> 13;
                    var h = (Pair(Avx2.UnpackHigh(vs, v2), 5570, -3801) + Pair(Avx2.UnpackHigh(v4, z), 1016, 0) >> 2) + Pair(ch, 4309, -213) >> 13;
                    hf = Avx2.PackSignedSaturate(l, h).As<short, T>();
                }
                else
                {
                    Vector256<int> vce = ce.As<T, int>(), vce3 = ce3.As<T, int>();
                    sp = (vce * 5077 - vce3 * 981 >> 13).As<int, T>();
                    hf = ((sum.As<T, int>() * 5570 - s2.As<T, int>() * 3801 + s4.As<T, int>() * 1016 >> 2) + vce * 4309 - vce3 * 213 >> 13).As<int, T>();
                }
                interpol = Vector256.ConditionalSelect(useHf, hf, sp);
            }
            interpol = Vector256.Min(Vector256.Max(interpol, d - diff), d + diff);
            if (bytes == 1)
            {
                // clips to 8 bits
                var v = Vector256.ConditionalSelect(still, d, interpol).As<T, short>();
                Sse2.PackUnsignedSaturate(v.GetLower(), v.GetUpper()).CopyTo(dst.Slice(x, 16));
                continue;
            }
            interpol = Vector256.Min(Vector256.Max(interpol, Vector256<T>.Zero), vmax);
            Store(Vector256.ConditionalSelect(still, d, interpol), dst, x, bytes);
        }
        return x;
    }

    private static void Scalar(Span<byte> dst, in Rows r, int x, int w, int bytes, int kind, int clip)
    {
        for (; x < w; x++)
        {
            int c = Get(r.C, x, bytes), e = Get(r.E, x, bytes), p2 = Get(r.P2, x, bytes), n2 = Get(r.N2, x, bytes), d = (p2 + n2) >> 1, t0 = Math.Abs(p2 - n2);
            int diff = Max3(t0 >> 1, (Math.Abs(Get(r.PrevC, x, bytes) - c) + Math.Abs(Get(r.PrevE, x, bytes) - e)) >> 1, (Math.Abs(Get(r.NextC, x, bytes) - c) + Math.Abs(Get(r.NextE, x, bytes) - e)) >> 1);
            if (diff == 0) { Put(dst, x, bytes, d); continue; }
            int interpol = (c + e) >> 1, s2 = 0;
            if (kind > 0)
            {
                int sb = Get(r.P2B, x, bytes) + Get(r.N2B, x, bytes), sf = Get(r.P2F, x, bytes) + Get(r.N2F, x, bytes), b = (sb >> 1) - c, f = (sf >> 1) - e;
                s2 = sb + sf;
                diff = Max3(diff, Min3(d - e, d - c, Math.Max(b, f)), -Max3(d - e, d - c, Math.Min(b, f)));
            }
            if (kind > 1)
            {
                int c3 = Get(r.C3, x, bytes) + Get(r.E3, x, bytes);
                interpol = Math.Abs(c - e) > t0
                    ? ((5570 * (p2 + n2) - 3801 * s2 + 1016 * (Get(r.P2B4, x, bytes) + Get(r.N2B4, x, bytes) + Get(r.P2F4, x, bytes) + Get(r.N2F4, x, bytes))) >> 2) + 4309 * (c + e) - 213 * c3 >> 13
                    : (5077 * (c + e) - 981 * c3) >> 13;
            }
            if (interpol > d + diff) interpol = d + diff;
            else if (interpol < d - diff) interpol = d - diff;
            Put(dst, x, bytes, Math.Clamp(interpol, 0, clip));
        }
    }
}
