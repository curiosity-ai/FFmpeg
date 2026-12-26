// Port of libavfilter/vf_framepack.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class FramePackFilter : QueueFilter
{
    private readonly Frame?[] _views = new Frame?[2];
    private int _format;

    protected internal override void Init()
    {
        SetInputs(2);
        _format = Options.I("format");
    }

    protected internal override void ConfigureOutput(Link o)
    {
        Link l = In, r = Inputs[1]!;
        if (l.Width != r.Width || l.Height != r.Height) throw SharpFFException.InvalidData("Left and right sizes differ");
        if (l.TimeBase != r.TimeBase) throw SharpFFException.InvalidData("Left and right time bases differ");
        if (l.FrameRate != r.FrameRate) throw SharpFFException.InvalidData("Left and right framerates differ");
        (o.Width, o.Height, o.TimeBase, o.FrameRate) = (l.Width, l.Height, l.TimeBase, l.FrameRate);
        switch (_format)
        {
            case 3:
                o.TimeBase = new(l.TimeBase.Num, l.TimeBase.Den * 2);
                o.FrameRate = new(l.FrameRate.Num * 2, l.FrameRate.Den);
                break;
            case 1 or 7: o.Width *= 2; break;
            case 2 or 6: o.Height *= 2; break;
            default: throw SharpFFException.InvalidData("Unknown frame packing format");
        }
    }

    protected override bool Wants(int pad) => _views[pad] == null && !HasFrame(pad);

    protected override bool Step()
    {
        for (int i = 0; i < 2; i++) if (_views[i] == null && HasFrame(i)) _views[i] = Take(i);
        if (_views[0] is { } l && _views[1] is { } r)
        {
            (_views[0], _views[1]) = (null, null);
            Pack(l, r);
            return true;
        }
        for (int i = 0; i < 2; i++)
            if (Ended(i)) SendEof(0, Rescale(EndPts(i), Inputs[i]!.TimeBase, Out.TimeBase));
        return false;
    }

    /// <summary>AVStereo3D side data.</summary>
    private void Mark(Frame f, int view)
    {
        var d = new byte[36];
        (d[0], d[8]) = ((byte)_format, (byte)view);
        // "unknown" rationals are 0/1
        (d[24], d[32]) = (1, 1);
        f.SideData ??= [];
        f.SideData.RemoveAll(static s => s.Type == 2);
        f.SideData.Add(new(2, d));
    }

    private void Pack(Frame l, Frame r)
    {
        if (_format == 3)
        {
            long pts = l.Pts, step = MathUtil.RescaleQ(1, new(Out.FrameRate.Den, Out.FrameRate.Num), Out.TimeBase);
            for (int i = 0; i < 2; i++)
            {
                var f = i == 0 ? l : r;
                if (pts != FFConst.NoPts) (f.Pts, f.Duration) = (i == 0 ? pts * 2 : pts * 2 + step, step);
                Mark(f, i + 1);
                Send(0, f);
            }
            return;
        }
        var o = NewVideo(Out);
        int bytes = Depth > 8 ? 2 : 1;
        for (int i = 0; i < 2; i++)
        {
            var s = i == 0 ? l : r;
            for (int p = 0; p < In.Desc.PlaneCount && _format != 7; p++)
            {
                int n = PlaneW(p) * bytes, h = PlaneH(p), stride = o.Stride(p), at, step = stride;
                if (_format == 1) at = i * (p is 1 or 2 ? bytes * In.Width >> In.Desc.Log2ChromaW : In.Width * bytes);
                else if (_format == 2) at = i * stride * (p is 1 or 2 ? In.Height >> In.Desc.Log2ChromaH : In.Height);
                else (at, step) = (i * stride, 2 * stride);
                var d = o.Data(p);
                for (int y = 0; y < h; y++) s.Row(p, y, n).CopyTo(d[(at + y * step)..]);
            }
        }
        if (_format == 7)
        {
            int length = In.Width, lines = In.Height;
            bool sub = In.Desc.Log2ChromaW != 0 || In.Desc.Log2ChromaH != 0;
            for (int p = 0; p < In.Desc.PlaneCount; p++)
            {
                // the size is not set back for the alpha plane
                if (p is 1 or 2) (length, lines) = (PlaneW(p), PlaneH(p));
                for (int y = 0; y < lines; y++)
                    if (bytes == 1) Interleave<U8>(l.Row(p, y, length), r.Row(p, y, length), o.Row(p, y, 2 * length), length, sub && p is 1 or 2);
                    else Interleave<U16>(l.Row(p, y, 2 * length), r.Row(p, y, 2 * length), o.Row(p, y, 4 * length), length, sub && p is 1 or 2);
            }
        }
        o.CopyProps(l);
        Mark(o, 0);
        Graph.Recycle(l);
        Graph.Recycle(r);
        Send(0, o);
    }

    private static void Interleave<T>(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> d, int n, bool mean) where T : struct, IPix
    {
        for (int x = 0; x < n; x++)
        {
            int u = T.Get(a, x), v = T.Get(b, x);
            if (mean) u = v = (u + v) / 2;
            T.Put(d, 2 * x, u);
            T.Put(d, 2 * x + 1, v);
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        foreach (var f in _views) f?.Dispose();
    }
}
