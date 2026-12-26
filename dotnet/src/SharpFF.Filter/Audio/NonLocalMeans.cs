// Port of libavfilter/af_anlmdn.c and x86/af_anlmdn.asm (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class NlmDenoiseFilter : ActivateAudioFilter
{
    private const int LutSize = 1 << 20;

    private readonly float[] _lut = new float[LutSize];
    private readonly Samples<float> _s = new();
    private float[][] _window = [], _cache = [];
    private float _a, _m, _scale;
    private int _k, _r, _h, _n, _mode;
    private bool _reconfigure;

    protected override bool InternalTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.FltP);
    protected override void OnOptionsChanged() => (_reconfigure, _a, _m, _mode) = (true, Options.F("strength"), Options.F("smooth"), Options.I("output"));

    protected internal override void ConfigureOutput(Link link)
    {
        int n = link.Layout.Channels;
        (_window, _cache) = (new float[n][], new float[n][]);
        OnOptionsChanged();
        Configure();
    }

    private void Configure()
    {
        _reconfigure = false;
        _k = (int)MathUtil.Rescale(Options.L("patch"), Out.SampleRate, FFConst.TimeBase);
        _r = (int)MathUtil.Rescale(Options.L("research"), Out.SampleRate, FFConst.TimeBase);
        _h = _k * 2 + 1;
        _n = _h + (_k + _r) * 2;
        for (int c = 0; c < _window.Length; c++)
        {
            if ((_cache[c]?.Length ?? 0) < 2 * _r) Array.Resize(ref _cache[c], 2 * _r);
            if ((_window[c]?.Length ?? 0) < _n) Array.Resize(ref _window[c], _n);
        }
        _scale = 1f / _m * LutSize;
        for (int i = 0; i < LutSize; i++) _lut[i] = MathF.Exp(-i / _scale);
    }

    /// <summary>compute_distance_ssd_sse: sums in four lanes.</summary>
    private static float Distance(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        b = b[..a.Length];
        var sum = Vector128<float>.Zero;
        for (; a.Length >= 4 && b.Length >= 4; a = a[4..], b = b[4..])
        {
            var d = Vector128.Create(a) - Vector128.Create(b);
            sum += d * d;
        }
        float r = sum[0] + sum[2] + (sum[1] + sum[3]);
        for (int i = 0; i < a.Length && i < b.Length; i++)
        {
            float d = a[i] - b[i];
            r += d * d;
        }
        return r;
    }

    /// <summary>compute_cache: moves the distances on by one sample; old and next are the samples that leave and enter the patches.</summary>
    private static void Advance(Span<float> cache, float oldRef, ReadOnlySpan<float> old, float nextRef, ReadOnlySpan<float> next)
    {
        old = old[..cache.Length];
        next = next[..cache.Length];
        Vector256<float> o = Vector256.Create(oldRef), n = Vector256.Create(nextRef);
        for (; cache.Length >= 8 && old.Length >= 8 && next.Length >= 8; cache = cache[8..], old = old[8..], next = next[8..])
        {
            Vector256<float> a = o - Vector256.Create(old), b = n - Vector256.Create(next);
            (Vector256.Create<float>(cache) + (b * b - a * a)).CopyTo(cache);
        }
        for (int i = 0; i < cache.Length; i++)
        {
            float a = oldRef - old[i], b = nextRef - next[i];
            cache[i] += b * b - a * a;
        }
    }

    private void Filter(int c, Span<float> d)
    {
        int s = _r, k = _k, offset = _n - _h, count = d.Length;
        var w = _window[c].AsSpan(0, _n);
        w[_h..].CopyTo(w);
        d.CopyTo(w[offset..]);
        w[(offset + count)..].Clear();
        var cache = _cache[c].AsSpan(0, 2 * s);
        float sw = 65536f / (4 * k + 2) / MathF.Sqrt(_a), smooth = MathF.Min(_m, LutSize / _scale);
        Vector256<float> vsw = Vector256.Create(sw), vsmooth = Vector256.Create(smooth), vscale = Vector256.Create(_scale);
        Span<int> index = stackalloc int[8];
        // the C code indexes from the centre of the first patch: f[x] is w[k + x]
        for (int i = s; i < count + s; i++)
        {
            if (i == s)
                for (int j = 0, v = 0; j <= 2 * s; j++)
                {
                    if (j != i) cache[v++] = Distance(w.Slice(i, 2 * k + 1), w.Slice(j, 2 * k + 1));
                }
            else
            {
                Advance(cache[..s], w[i - 1], w.Slice(i - s - 1, s), w[i + 2 * k], w.Slice(i - s + 2 * k, s));
                Advance(cache[s..], w[i - 1], w.Slice(i, s), w[i + 2 * k], w.Slice(i + 1 + 2 * k, s));
            }
            float p = 0, q = 0;
            if (Enabled)
                for (int half = 0; half < 2; half++)
                {
                    var dist = cache.Slice(half * s, s);
                    ReadOnlySpan<float> x = w.Slice(k + i - s + half * (s + 1), s);
                    while (dist.Length >= 8 && x.Length >= 8)
                    {
                        // C keeps a distance that is not below zero
                        var v = Vector256.Create<float>(dist);
                        v = Vector256.ConditionalSelect(Vector256.LessThan(v, Vector256<float>.Zero), Vector256<float>.Zero, v);
                        v.CopyTo(dist);
                        v *= vsw;
                        uint use = Vector256.LessThan(v, vsmooth).ExtractMostSignificantBits();
                        if (use != 0)
                        {
                            Vector256.ConvertToInt32(v * vscale).CopyTo(index);
                            for (; use != 0; use &= use - 1)
                            {
                                int b = BitOperations.TrailingZeroCount(use);
                                float g = _lut[Math.Min((uint)index[b], LutSize - 1)];
                                p += g * x[b];
                                q += g;
                            }
                        }
                        dist = dist[8..];
                        x = x[8..];
                    }
                    for (int j = 0; j < dist.Length; j++)
                    {
                        if (dist[j] < 0) dist[j] = 0;
                        float g = dist[j] * sw;
                        if (!(g < smooth)) continue;
                        g = _lut[Math.Min((uint)(g * _scale), LutSize - 1)];
                        p += g * x[j];
                        q += g;
                    }
                }
            float y = w[k + i];
            p += y;
            q += 1;
            d[i - s] = _mode switch { 0 => y, 1 => p / q, _ => y - p / q };
        }
    }

    protected override bool Activate()
    {
        if (_reconfigure) Configure();
        if (TakeSamples(0, _h) is not { } f)
        {
            ForwardStatus();
            return false;
        }
        _s.Load(f);
        for (int c = 0; c < _s.Planes; c++) Filter(c, _s.Span(c));
        Send(f, _s);
        return true;
    }
}
