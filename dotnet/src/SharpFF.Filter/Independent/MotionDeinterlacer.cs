// mcdeint: deinterlacing with motion compensation. Independent implementation (LGPL-2.1-or-later), not derived from the GPL file of FFmpeg.
// Sources: doc/filters.texi and "ffmpeg -h filter=mcdeint"; the snow encoder of SharpFF.Codec (LGPL) for the motion compensation;
// libavfilter/vf_yadif.c (LGPL) for the search of the direction of an edge. The rule for the correction of the prediction, the order of the
// fields and the options of the encoder were measured (dotnet/licences/independent-filters.md).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec;
using SharpFF.Codec.MpegEncode;
using SharpFF.Codec.Snow;
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

/// <summary>
/// Predicts each picture from the last output picture. The lines of the field that came with the picture stay. The other ones are taken from the
/// prediction, corrected by the errors that it has in the lines above and below, along the edge that goes through the sample.
/// </summary>
internal sealed class MotionDeinterlacer : VideoFilter
{
    private const int Pad = 16, Qp2Lambda = 118;

    private SnowEncoder? _encoder;
    private int _missing, _quality;
    private byte[] _lines = [];
    private int _stride;

    protected internal override void ConfigureInput(Link l)
    {
        int mode = Options.I("mode"), qp = Options.I("qp");
        _quality = Math.Clamp(qp, -(1 << 20), 1 << 20) * Qp2Lambda;
        _missing = 1 - Options.I("parity") & 1;
        var options = new CodecOptions { ["g"] = "2147483647", ["qscale"] = "1", ["memc_only"] = "1", ["no_bitstream"] = "1" };
        options["mbcmp"] = "sse";
        options["flags"] = mode == 0 ? "+qpel" : "+qpel+mv4";
        if (mode > 0) options["dia_size"] = "2";
        if (mode > 1) options["motion_est"] = "iter";
        if (mode > 2) options["refs"] = "3";
        var par = new CodecParameters { CodecType = MediaType.Video, CodecId = CodecId.Snow, Width = l.Width, Height = l.Height, PixelFormat = l.PixelFormat };
        _encoder = new(par, l.TimeBase, options);
        _stride = l.Width + 2 * Pad + 64;
        _lines = new byte[4 * _stride];
    }

    public override void Dispose()
    {
        _encoder?.Dispose();
        base.Dispose();
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var picture = _encoder!.Reconstruct(f, _quality);
        var o = NewLike(f);
        for (int p = 0; p < In.Desc.PlaneCount; p++) Complete(f, picture, p, o);
        _missing ^= 1;
        Graph.Recycle(f);
        Send(0, o);
    }

    private Span<byte> Line(int i) => _lines.AsSpan(i * _stride, _stride);

    /// <summary>Makes the output from the prediction, which it replaces: it is what the next picture is predicted from.</summary>
    private void Complete(Frame f, EncPic picture, int p, Frame o)
    {
        int w = PlaneW(In, p), h = PlaneH(In, p), stride = picture.Stride(p), start = picture.Plane(p);
        var b = picture.B;
        for (int y = _missing; y < h; y += 2)
        {
            // the first and the last line have no neighbours on one side
            if (y == 0 || y == h - 1) continue;
            Extend(f.Row(p, y - 1, w), Line(0));
            Extend(f.Row(p, y + 1, w), Line(1));
            Extend(b.AsSpan(start + (y - 1) * stride, w), Line(2));
            Extend(b.AsSpan(start + (y + 1) * stride, w), Line(3));
            Correct(b.AsSpan(start + y * stride, w));
        }
        for (int y = 1 - _missing; y < h; y += 2) f.Row(p, y, w).CopyTo(b.AsSpan(start + y * stride, w));
        for (int y = 0; y < h; y++) b.AsSpan(start + y * stride, w).CopyTo(o.Row(p, y, w));

        static void Extend(ReadOnlySpan<byte> s, Span<byte> d)
        {
            d[..Pad].Fill(s[0]);
            s.CopyTo(d[Pad..]);
            d.Slice(Pad + s.Length, Pad).Fill(s[^1]);
        }
    }

    private void Correct(Span<byte> d)
    {
        ReadOnlySpan<byte> above = Line(0), below = Line(1), oldAbove = Line(2), oldBelow = Line(3);
        Span<byte> rest = stackalloc byte[16];
        for (int x = 0; x < d.Length; x += 16)
        {
            // the lines have room for whole vectors behind their end
            int at = Pad + x;
            var least = Score(above, below, at, 0) - Vector256<short>.One;
            var up = Error(above, oldAbove, at);
            var down = Error(below, oldBelow, at);
            for (int side = -1; side <= 1; side += 2)
            {
                // the steeper direction is only tried where the first one is better
                var better = Vector256<short>.AllBitsSet;
                for (int step = side; step is >= -2 and <= 2; step += side)
                {
                    var s = Score(above, below, at, step);
                    better &= Vector256.LessThan(s, least);
                    if (better == Vector256<short>.Zero) break;
                    least = Vector256.ConditionalSelect(better, s, least);
                    up = Vector256.ConditionalSelect(better, Error(above, oldAbove, at + step), up);
                    down = Vector256.ConditionalSelect(better, Error(below, oldBelow, at - step), down);
                }
            }
            // a quarter of the sum, and if both errors have the same sign half of the smaller one more; rounded to the nearest, ties to zero
            var same = Vector256.GreaterThanOrEqual(up ^ down, Vector256<short>.Zero);
            var smaller = Vector256.ConditionalSelect(Vector256.LessThan(Vector256.Abs(up), Vector256.Abs(down)), up, down);
            var sum = up + down + ((smaller & same) << 1);
            var sign = sum >> 15;
            var change = (Vector256.Abs(sum) + Vector256<short>.One >> 2 ^ sign) - sign;
            bool whole = d.Length - x >= 16;
            if (!whole) d[x..].CopyTo(rest);
            var r = Widen(whole ? d.Slice(x, 16) : rest) + change;
            r = Vector256.Min(Vector256.Max(r, Vector256<short>.Zero), Vector256.Create((short)255));
            var bytes = Vector128.Narrow(r.GetLower().AsUInt16(), r.GetUpper().AsUInt16());
            if (whole) bytes.CopyTo(d.Slice(x, 16));
            else
            {
                bytes.CopyTo(rest);
                rest[..(d.Length - x)].CopyTo(d[x..]);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Widen(ReadOnlySpan<byte> s) => Vector256.WidenLower(Vector128.Create(s).ToVector256()).AsInt16();

    /// <summary>The errors of the prediction in 16 samples of a line that is known.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Error(ReadOnlySpan<byte> known, ReadOnlySpan<byte> predicted, int at) => Widen(known.Slice(at, 16)) - Widen(predicted.Slice(at, 16));

    /// <summary>How well three samples of the line above and three of the one below, moved by <paramref name="step"/> to both sides, fit together.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Score(ReadOnlySpan<byte> above, ReadOnlySpan<byte> below, int at, int step)
    {
        return Distance(above, below, at - 1, step) + Distance(above, below, at, step) + Distance(above, below, at + 1, step);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<short> Distance(ReadOnlySpan<byte> above, ReadOnlySpan<byte> below, int at, int step)
        {
            Vector128<byte> a = Vector128.Create(above.Slice(at + step, 16)), b = Vector128.Create(below.Slice(at - step, 16));
            return Vector256.WidenLower((Vector128.Max(a, b) - Vector128.Min(a, b)).ToVector256()).AsInt16();
        }
    }
}
