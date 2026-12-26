// Port of libavfilter/vf_mpdecimate.c (GPL-2.0-or-later).
using SharpFF.Util;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Intrinsics;
using static SharpFF.Util.PixelFormat;

namespace SharpFF.Filter;

public sealed class MpDecimateFilter : VideoFilter
{
    protected override bool NeedsTopDown => true;

    private int _mode, _maxDrop, _drop, _maxKeep, _keep, _minDup, _dup, _high, _low;
    private float _fraction;
    private Frame? _ref;

    protected internal override void Init()
    {
        (_mode, _maxDrop, _maxKeep, _minDup, _fraction) = (Options.I("mode"), Options.I("max"), Options.I("keep"), Options.I("min"), Options.F("frac"));
    }

    protected internal override void ConfigureInput(Link l)
    {
        long scale = 1L << Depth - 8;
        _high = (int)Math.Clamp(Options.I("hi") * scale, int.MinValue, int.MaxValue);
        _low = (int)Math.Clamp(Options.I("lo") * scale, int.MinValue, int.MaxValue);
    }

    private static int Sad(ReadOnlySpan<byte> a, int sa, ReadOnlySpan<byte> b, int sb, bool wide)
    {
        int sum = 0;
        if (!wide)
        {
            if (!Sse2.IsSupported)
            {
                for (int y = 0; y < 8; y++) for (int x = 0; x < 8; x++) sum += Math.Abs(a[y * sa + x] - b[y * sb + x]);
                return sum;
            }
            var t = Vector128<ushort>.Zero;
            for (int y = 0; y < 8; y += 2)
                t += Sse2.SumAbsoluteDifferences(Vector128.Create(Vector64.Create(a.Slice(y * sa, 8)), Vector64.Create(a.Slice((y + 1) * sa, 8))), Vector128.Create(Vector64.Create(b.Slice(y * sb, 8)), Vector64.Create(b.Slice((y + 1) * sb, 8))));
            return t[0] + t[4];
        }
        for (int y = 0; y < 8; y++)
        {
            var (p, q) = (Vector128.Create(a.Slice(y * sa, 16)).AsUInt16(), Vector128.Create(b.Slice(y * sb, 16)).AsUInt16());
            var (l, h) = Vector128.Widen(Vector128.Max(p, q) - Vector128.Min(p, q));
            sum += (int)Vector128.Sum(l + h);
        }
        return sum;
    }

    private bool Differs(Frame cur, Frame r)
    {
        bool wide = Depth > 8;
        int bpp = wide ? 2 : 1;
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int w = PlaneW(p), h = PlaneH(p), c = 0, t = (int)(w / 16 * (h / 16) * _fraction), sa = cur.Stride(p), sb = r.Stride(p);
            ReadOnlySpan<byte> a = cur.Data(p), b = r.Data(p);
            for (int y = 0; y < h - 7; y += 4)
            {
                int x = 8;
                if (!wide && Avx2.IsSupported)
                {
                    // eight blocks at a time; the result does not depend on the order
                    var (high, low) = (Vector256.Create((long)_high), Vector256.Create((long)_low));
                    for (; x <= w - 36; x += 32)
                    {
                        Vector256<ushort> d0 = default, d1 = default;
                        ReadOnlySpan<byte> pa = a.Slice(y * sa + x, 7 * sa + 36), pb = b.Slice(y * sb + x, 7 * sb + 36);
                        for (int i = 0; i < 8; i++)
                        {
                            d0 += Avx2.SumAbsoluteDifferences(Vector256.Create(pa.Slice(i * sa, 32)), Vector256.Create(pb.Slice(i * sb, 32)));
                            d1 += Avx2.SumAbsoluteDifferences(Vector256.Create(pa.Slice(i * sa + 4, 32)), Vector256.Create(pb.Slice(i * sb + 4, 32)));
                        }
                        var (l0, l1) = (d0.AsInt64(), d1.AsInt64());
                        if (Vector256.GreaterThanAny(Vector256.Max(l0, l1), high)) return true;
                        if (!Vector256.GreaterThanAny(Vector256.Max(l0, l1), low)) continue;
                        c += System.Numerics.BitOperations.PopCount(Vector256.GreaterThan(l0, low).ExtractMostSignificantBits() | Vector256.GreaterThan(l1, low).ExtractMostSignificantBits() << 4);
                        if (c > t) return true;
                    }
                }
                for (; x < w - 7; x += 4)
                {
                    int d = Sad(a[(y * sa + x * bpp)..], sa, b[(y * sb + x * bpp)..], sb, wide);
                    if (d > _high || d > _low && ++c > t) return true;
                }
            }
        }
        return false;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        bool differs = _ref is null || Differs(f, _ref);
        if (differs)
        {
            if (_ref is not null) Graph.Recycle(_ref);
            _ref = Clone(f);
        }
        if (_mode != 0)
        {
            _dup = differs ? 0 : _dup + 1;
            if (_dup == _minDup) Send(0, Clone(_ref!));
            Graph.Recycle(f);
            return;
        }
        if (differs) _keep = 0;
        else if (_maxDrop > 0 && _drop >= _maxDrop || _maxDrop < 0 && _drop - 1 > _maxDrop) { }
        else if (_maxKeep > 0 && _keep > -1 && _keep < _maxKeep) _keep++;
        else
        {
            _drop = Math.Max(1, _drop + 1);
            _keep = -1;
            Graph.Recycle(f);
            return;
        }
        _drop = Math.Min(-1, _drop - 1);
        Send(0, f);
    }

    public override void Dispose() => _ref?.Dispose();
}
