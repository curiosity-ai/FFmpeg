// The histeq filter. Independent implementation (LGPL-2.1-or-later), not derived from the GPL file of FFmpeg.
// Sources: doc/filters.texi and the textbook histogram equalisation (Gonzalez and Woods, "Digital Image Processing"). The luma weights, the
// blend of the equalised with the original luma and the rounding were found by fitting models to the output of the ffmpeg program.
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

/// <summary>Scales each pixel so that its luma moves towards the equalised one.</summary>
internal sealed class HistEqFilter : VideoFilter
{
    // the weights are the ones of all triples with this sum that explain the measured output
    private const int RedWeight = 55, GreenWeight = 182, BlueWeight = 19;

    private readonly long[] _histogram = new long[256];
    private readonly int[] _curve = new int[256], _limit = new int[256];
    // factors with 32 fractional bits; exact for the products that occur, x / d == x * ceil(2^32 / d) >> 32
    private readonly ulong[] _gain = new ulong[256], _toWhite = new ulong[256], _inverse = new ulong[256];
    private readonly Lfg _random = new(1);
    private byte[] _luma = [];
    private int _strength, _intensity, _antibanding;

    protected internal override void Init()
    {
        (_strength, _intensity, _antibanding) = ((int)(Options.F("strength") * 1000), (int)(Options.F("intensity") * 1000), Options.I("antibanding"));
        for (uint i = 1; i < 256; i++)
        {
            _inverse[i] = ((1UL << 32) + i - 1) / i;
            _toWhite[i] = 255 * _inverse[i];
        }
    }

    protected internal override void ConfigureInput(Link l) => _luma = new byte[l.Width * l.Height];

    protected override void OnFrame(int pad, Frame f)
    {
        int w = In.Width, h = In.Height, step = In.Desc.Comp[0].Step;
        int r = In.Desc.Comp[0].Offset, g = In.Desc.Comp[1].Offset, b = In.Desc.Comp[2].Offset, a = step == 4 ? 6 - r - g - b : -1;
        Measure(f, w, h, step, r, g, b);
        SetCurve((long)w * h);
        var o = NewLike(f);
        for (int y = 0; y < h; y++)
        {
            var luma = _luma.AsSpan(y * w, w);
            ReadOnlySpan<byte> s = f.Row(0, y, w * step);
            var d = o.Row(0, y, w * step)[..s.Length];
            for (int x = 0, i = 0; x < luma.Length; x++, i += step)
            {
                int l = luma[x], cr = s[i + r], cg = s[i + g], cb = s[i + b], max = Math.Max(cr, Math.Max(cg, cb));
                ulong gain = _gain[l];
                int limit = _limit[l], target = _curve[l];
                if (_antibanding != 0 && l != 0)
                {
                    target = Vary(l);
                    if (target < 0) (gain, limit) = (ulong.MaxValue, 255);
                    else (gain, limit) = ((ulong)target * _inverse[l], target == 0 ? 255 : (256 * l - 1) / target);
                }
                if (max > limit) gain = _toWhite[max];
                if (gain == ulong.MaxValue) (d[i + r], d[i + g], d[i + b]) = (Below(cr, target, l), Below(cg, target, l), Below(cb, target, l));
                else (d[i + r], d[i + g], d[i + b]) = ((byte)((ulong)cr * gain >> 32), (byte)((ulong)cg * gain >> 32), (byte)((ulong)cb * gain >> 32));
                // the program leaves the luma in the alpha channel
                if (a >= 0) d[i + a] = (byte)l;
            }
        }
        Graph.Recycle(f);
        Send(0, o);
    }

    private void Measure(Frame f, int w, int h, int step, int r, int g, int b)
    {
        var histogram = _histogram.AsSpan();
        histogram.Clear();
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> s = f.Row(0, y, w * step);
            var luma = _luma.AsSpan(y * w, w);
            for (int x = 0, i = 0; x < luma.Length; x++, i += step)
            {
                byte l = (byte)(RedWeight * s[i + r] + GreenWeight * s[i + g] + BlueWeight * s[i + b] >> 8);
                luma[x] = l;
                histogram[l]++;
            }
        }
    }

    /// <summary>The cumulative distribution up to the intensity limit, mixed with the identity by the strength in 1/255.</summary>
    private void SetCurve(long pixels)
    {
        long sum = 0;
        for (int l = 0; l < 256; l++)
        {
            sum += _histogram[l];
            int equalised = (int)(sum * _intensity / pixels), v = _strength * equalised / 255 + (255 - _strength) * l / 255;
            _curve[l] = v;
            // Strengths above 0.255 weigh the identity negatively, and then dark pixels can end up below zero.
            _gain[l] = l == 0 ? 0 : v < 0 ? ulong.MaxValue : (ulong)v * _inverse[l];
            _limit[l] = l == 0 || v <= 0 ? 255 : (256 * l - 1) / v; // brighter channels would pass 255
        }
    }

    /// <summary>Values below zero wrap around in 32 bits as they do in the program.</summary>
    private static byte Below(int c, int target, int l) => (byte)((uint)(c * target) / (uint)l);

    /// <summary>A random value between those of the next darker and the next brighter luma, or half-way to them, so that no gap is left.</summary>
    private int Vary(int l)
    {
        int middle = _curve[l], from = _curve[l - 1], to = _curve[Math.Min(l + 1, 255)];
        if (_antibanding == 1) (from, to) = ((from + middle) / 2, (middle + to) / 2);
        if (to < from) (from, to) = (to, from);
        return from + (int)((ulong)_random.Next() * (uint)(to - from + 1) >> 32);
    }
}
