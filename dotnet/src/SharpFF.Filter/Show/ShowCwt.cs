// Port of libavfilter/avf_showcwt.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Filter;

public sealed class ShowCwtFilter : ActivateFilter
{
    private const int LeftRight = 0, RightLeft = 1, UpDown = 2, DownUp = 3;
    private const int ReplaceMode = 0, ScrollMode = 1, FrameMode = 2;

    private int _w, _h, _direction, _slide, _mode, _scale, _barSize, _sonoSize, _bands, _channels;
    private int _padded, _outPadded, _hop, _outHop, _hopIndex, _outHopIndex, _x;
    private float _rotation, _min, _max, _logFactor;
    private bool _eof, _newFrame;
    private long _inPts = FFConst.NoPts, _oldPts = FFConst.NoPts, _eofPts = FFConst.NoPts;
    private float[][] _kernels = [], _cache = [], _spectra = [], _over = [], _rows = [];
    private int[] _starts = [];
    private float[] _in = [], _shifted = [], _back = [], _backOut = [];
    private ExactFft<float>? _fft, _ifft;
    private Frame? _picture;
    private readonly Samples<float> _samples = new();

    public ShowCwtFilter() => (InputTypes, OutputTypes) = ([MediaType.Audio], [MediaType.Video]);

    protected internal override void QueryFormats() => ShowSpectrumFilter.Formats(this);

    private bool Vertical => _direction >= UpDown;

    private static float ToScale(int scale, float f) => scale switch
    {
        1 => MathF.Log(f) / MathF.Log(2f),
        2 => 6f * MathF.Asinh(f / 600f),
        3 => 2595f * MathF.Log10(1f + f / 700f),
        4 => 11.17268f * MathF.Log(1f + 46.06538f * f / (f + 14678.49f)),
        5 => MathF.Sqrt(f),
        6 => MathF.Cbrt(f),
        7 => MathF.Pow(f, 0.25f),
        8 => MathF.Pow(9f * (f * f) / 4f, 1f / 3f),
        _ => f,
    };

    private static float Bands(float[] d, float range, float offset, int scale, float deviation)
    {
        float r = 0;
        int count = d.Length / 2;
        deviation = MathF.Sqrt((float)(deviation / (4.0 * Math.PI)));
        for (int y = 0; y < count; y++)
        {
            float f = range * (1f - (float)y / count) + offset, df = range / count;
            switch (scale)
            {
                case 1:
                    f = MathF.Pow(2f, f);
                    df *= MathF.Log(2f) * f;
                    break;
                case 2:
                    f = 600f * MathF.Sinh(f / 6f);
                    df *= MathF.Sqrt(f * f + 360000f) / 6f;
                    break;
                case 3:
                    f = 700f * (MathF.Pow(10f, f / 2595f) - 1f);
                    df *= (f + 700f) * MathF.Log(10f) / 2595f;
                    break;
                case 4:
                    f = 676170.4f / (47.06538f - MathF.Exp(f * 0.08950404f)) - 14678.49f;
                    df *= (f * f + 14990.4f * f + 4577850f) / 160514f;
                    break;
                case 5:
                    f = f * f;
                    df *= 2f * MathF.Sqrt(f);
                    break;
                case 6:
                    f = f * f * f;
                    df *= 3f * MathF.Pow(f, 2f / 3f);
                    break;
                case 7:
                    f = f * f * f * f;
                    df *= 4f * MathF.Pow(f, 3f / 4f);
                    break;
                case 8:
                    f = 2f * MathF.Pow(f, 3f / 2f) / 3f;
                    df *= MathF.Sqrt(f);
                    break;
            }
            d[2 * y] = f;
            d[2 * y + 1] = df * deviation;
            r = 1f / (df * deviation);
        }
        return r;
    }

    private static int NextPower(int v) => 1 << (32 - BitOperations.LeadingZeroCount((uint)v));

    protected internal override void ConfigureOutput(Link link)
    {
        int rate = In.SampleRate;
        float max = Math.Min(Options.F("max"), rate * 0.5f), min = Options.F("min"), bar = Options.F("bar");
        if (min >= max) throw SharpFFException.InvalidArgument("min frequency >= max frequency");
        (_w, _h) = ParseUtils.VideoSize(Options.Str("size"));
        (_direction, _slide, _mode, _scale) = (Options.I("direction"), Options.I("slide"), Options.I("mode"), Options.I("iscale"));
        (_rotation, _min, _max, _logFactor) = (Options.F("rotation"), Options.F("imin"), Options.F("imax"), 1f / MathF.Log(Options.F("logb")));
        int size = Vertical ? _h : _w, scale = Options.I("scale");
        _barSize = (int)(size * bar);
        _sonoSize = size - _barSize;
        _bands = Vertical ? _w : _h;
        (min, max) = (ToScale(scale, min), ToScale(scale, max));
        var bands = new float[2 * _bands];
        double samples = (float)rate * Bands(bands, max - min, min, scale, Options.F("deviation"));
        _channels = In.Layout.Channels;
        _hop = NextPower((int)CMath.Clip(samples, 1, 65536));
        _padded = NextPower(_hop);
        int count = (int)Math.Max(1, MathUtil.Rescale(_hop, Options.I("pps"), rate));
        _outPadded = NextPower(count);
        _outHop = _outPadded >> 1;
        (_fft, _ifft) = (new(_padded), new(_outPadded, true));
        (_in, _shifted, _back, _backOut) = (new float[2 * _padded], new float[2 * _padded], new float[2 * _outPadded], new float[2 * _outPadded]);
        (_cache, _spectra, _over, _rows) = (new float[_channels][], new float[_channels][], new float[_channels][], new float[_bands][]);
        for (int c = 0; c < _channels; c++) (_cache[c], _spectra[c], _over[c]) = (new float[_hop], new float[2 * _padded], new float[2 * _bands * _outHop]);
        for (int y = 0; y < _bands; y++) _rows[y] = new float[2 * _outHop * _channels];
        float factor = _padded / (float)rate;
        for (int i = 0; i < bands.Length; i++) bands[i] *= factor;
        string text = Options.Str("rate");
        var fps = text == "auto" ? new Rational(rate, _hop) : ParseUtils.VideoRate(text);
        (link.Width, link.Height, link.Sar, link.FrameRate, link.TimeBase) = (_w, _h, new(1, 1), fps, fps.Invert());
        ResetPosition();
        CreateKernels(bands, count);
    }

    private void ResetPosition() => _x = _direction is LeftRight or UpDown ? _barSize : Math.Max(_sonoSize - 1, 0);

    private void CreateKernels(float[] bands, int count)
    {
        (_kernels, _starts) = (new float[_bands][], new int[_bands]);
        var t = new float[_padded];
        for (int y = 0; y < _bands; y++)
        {
            float f = bands[2 * y], deviation = 1f / (bands[2 * y + 1] * count);
            int a = CMath.ToInt(CMath.FFMax(f - 12f * MathF.Sqrt(1f / deviation) - 0.5f, -_padded)), b = CMath.ToInt(CMath.FFMin(f + 12f * MathF.Sqrt(1f / deviation) - 0.5f, _padded + a));
            Array.Clear(t);
            int first = -1, last = -1;
            for (int n = a; n < b; n++)
            {
                float x = n + 0.5f - f, v = MathF.Exp(-x * x * deviation);
                t[n - a] = v;
                if (v == 0) continue;
                if (first < 0) first = n - a;
                last = n - a;
            }
            if (first < 0) throw SharpFFException.InvalidArgument("showcwt: a frequency band is empty");
            _starts[y] = first + a;
            var k = _kernels[y] = new float[2 * (last - first + 1)];
            for (int i = 0; i < k.Length; i++) k[i] = t[first + i / 2];
        }
    }

    /// <summary>run_channel_cwt_prepare; without a frame the samples are taken as they are.</summary>
    private void Prepare(Frame? f)
    {
        if (f is not null) _samples.Load(f);
        for (int c = 0; c < _channels; c++)
        {
            var cache = _cache[c].AsSpan();
            if (f is not null)
            {
                cache[f.SampleCount..].CopyTo(cache);
                _samples.Span(c).CopyTo(cache[(_hop - f.SampleCount)..]);
                if (_hopIndex + f.SampleCount < _hop) continue;
            }
            Array.Clear(_in);
            int offset = (_padded - _hop) >> 1;
            for (int n = 0; n < _hop; n++) _in[2 * (offset + n)] = cache[n];
            _fft!.Transform(_in, _spectra[c]);
        }
    }

    private void Transform(int c)
    {
        var spectrum = _spectra[c];
        int mask = 2 * _outPadded - 1, all = 2 * _padded, hop = 2 * _outHop;
        float scale = 1f / _padded;
        for (int y = 0; y < _bands; y++)
        {
            var kernel = _kernels[y];
            int start = 2 * _starts[y], n = kernel.Length;
            var s = _shifted.AsSpan(0, n);
            int before = Math.Clamp(-start, 0, n), inside = Math.Min(n - before, all - Math.Max(start, 0));
            if (before > 0) spectrum.AsSpan(all - before, before).CopyTo(s);
            spectrum.AsSpan(Math.Max(start, 0), Math.Max(inside, 0)).CopyTo(s[before..]);
            if (before + inside < n) s[(before + Math.Max(inside, 0))..].Clear();
            TensorPrimitives.Multiply(s, scale, s);
            TensorPrimitives.Multiply(s, kernel, s);
            Array.Clear(_back);
            var b = _back.AsSpan();
            // C subtracts a negative start.
            int target = Math.Abs(start);
            for (int i = 0; i < n;)
            {
                int at = target + i & mask, k = Math.Min(n - i, b.Length - at);
                TensorPrimitives.Add(b.Slice(at, k), s.Slice(i, k), b.Slice(at, k));
                i += k;
            }
            _ifft!.Transform(_back, _backOut);
            var over = _over[c].AsSpan(y * hop, hop);
            TensorPrimitives.Add(_backOut.AsSpan(0, hop), over, _rows[y].AsSpan(c * hop, hop));
            _backOut.AsSpan(hop, hop).CopyTo(over);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float Remap(float v)
    {
        v += _min;
        if (_scale == 0) v = _max - CMath.Clip(MathF.Log(v) * _logFactor, 0f, 1f);
        else
        {
            v = _max - MathF.Exp(v / _logFactor);
            v = _scale switch { 2 => MathF.Sqrt(v), 3 => MathF.Cbrt(v), 4 => MathF.Pow(v, 0.25f), _ => v };
        }
        return CMath.Clip(v, 0f, 1f);
    }

    private static byte Byte(float v) => (byte)Math.Clamp(CMath.ToInt(MathF.Round(v, MidpointRounding.ToEven)), 0, 255);

    private static float Abs(ReadOnlySpan<float> s, int i) => ShowSpatialFilter.Hypot(s[i], s[i + 1]);

    private void DrawBar(Frame o, int y, float v, float u, float w)
    {
        float inverse = 1f / (v + 0.0001f), step = 1f / _barSize;
        byte cu = Byte((u - 0.5f) * 128f + 128), cv = Byte((w - 0.5f) * 128f + 128);
        for (int i = 0; i < _barSize; i++)
        {
            float t = _direction is LeftRight or UpDown ? (_barSize - i) * step : i * step;
            var (x, row) = _direction switch { LeftRight => (i, y), RightLeft => (_w - _barSize + i, y), UpDown => (_w - 1 - y, i), _ => (_w - 1 - y, _sonoSize + i) };
            bool empty = v <= t;
            o.Row(0, row, _w)[x] = empty ? (byte)0 : Byte(v * ((v - t) * inverse) * 255f);
            o.Row(1, row, _w)[x] = empty ? (byte)128 : cu;
            o.Row(2, row, _w)[x] = empty ? (byte)128 : cv;
        }
    }

    private void DrawLine(Frame o)
    {
        bool alpha = o.PixelFormat == PixelFormat.Yuva444p;
        float sin = MathF.Sin((float)(_rotation * Math.PI)), cos = MathF.Cos((float)(_rotation * Math.PI));
        int hop = 2 * _outHop, planes = alpha ? 4 : 3;
        for (int y = 0; y < _bands; y++)
        {
            ReadOnlySpan<float> s = _rows[y].AsSpan(2 * _outHopIndex);
            if (_sonoSize > 0 && _slide == ScrollMode && !Vertical)
                for (int p = 0; p < planes; p++)
                {
                    var row = o.Row(p, y, _w);
                    if (_direction == RightLeft) row[1..].CopyTo(row);
                    else row[..^1].CopyTo(row[1..]);
                }
            float v, u = 0.5f, w = 0.5f;
            bool color = true;
            switch (_mode)
            {
                case 4:
                {
                    var t = _channels > 1 ? s[hop..] : s;
                    v = Remap(ShowSpatialFilter.Hypot(s[0] + t[0], s[1] + t[1]));
                    float a = Remap(Abs(s, 0)), b = Remap(Abs(t, 0)), du = MathF.Sin((float)((b - a) * (Math.PI / 2))), dv = MathF.Sin((float)((a - b) * (Math.PI / 2)));
                    u = 0.5f + 0.5f * v * (du * cos - dv * sin);
                    w = 0.5f + 0.5f * v * (du * sin + dv * cos);
                    break;
                }
                case 3:
                {
                    float part = 1f / _channels;
                    v = 0;
                    for (int c = 0; c < _channels; c++)
                    {
                        float z = Remap(Abs(s, c * hop)), angle = (float)(2.0 * Math.PI * (c * part + _rotation));
                        v += z * part;
                        u += z * part * MathF.Sin(angle);
                        w += z * part * MathF.Cos(angle);
                    }
                    break;
                }
                case 2:
                    v = Remap(Abs(s, 0));
                    u = (float)(0.5 + 0.5f * MathF.Atan2(s[1], s[0]) * v / Math.PI);
                    w = 1f - u;
                    break;
                case 1:
                    v = (float)(0.5 + 0.5f * MathF.Atan2(s[1], s[0]) / Math.PI);
                    color = false;
                    break;
                default:
                    v = Remap(Abs(s, 0));
                    color = false;
                    break;
            }
            if (_sonoSize > 0)
            {
                int x = Vertical ? _w - 1 - y : _x, row = Vertical ? _x : y;
                byte level = Byte(v * 255f);
                o.Row(0, row, _w)[x] = level;
                if (alpha) o.Row(3, row, _w)[x] = level;
                if (color) (o.Row(1, row, _w)[x], o.Row(2, row, _w)[x]) = (Byte(u * 255f), Byte(w * 255f));
            }
            if (_barSize > 0) DrawBar(o, y, v, u, w);
        }
    }

    private void ClearRest(Frame o)
    {
        for (int p = 0; p < o.PlaneCount; p++)
        {
            byte fill = (byte)(p is 1 or 2 ? 128 : 0);
            switch (_direction)
            {
                case LeftRight:
                    for (int y = 0; y < _h; y++) o.Row(p, y, _w)[_x..].Fill(fill);
                    break;
                case RightLeft:
                    for (int y = 0; y < _h; y++) o.Row(p, y, _w)[..Math.Min(_x + 1, _sonoSize)].Fill(fill);
                    break;
                case UpDown:
                    for (int y = _x; y < _h; y++) o.Row(p, y, _w).Fill(fill);
                    break;
                default:
                    for (int y = Math.Min(_x, _sonoSize - 1); y >= 0; y--) o.Row(p, y, _w).Fill(fill);
                    break;
            }
        }
    }

    /// <summary>output_frame: draws one line; true when that did not complete a picture.</summary>
    private bool Output()
    {
        var o = _picture!;
        MakeWritable(o);
        if (_slide == ScrollMode && Vertical)
            for (int p = 0; p < o.PlaneCount; p++)
            {
                if (_direction == UpDown) for (int y = _h - 1; y > _barSize; y--) o.Row(p, y - 1, _w).CopyTo(o.Row(p, y, _w));
                else for (int y = 0; y < _sonoSize - 1; y++) o.Row(p, y + 1, _w).CopyTo(o.Row(p, y, _w));
            }
        DrawLine(o);
        if (_slide == ScrollMode) ResetPosition();
        else
        {
            bool forward = _direction is LeftRight or UpDown;
            _x += forward ? 1 : -1;
            if (forward ? _x >= (Vertical ? _h : _w) : _x < 0)
            {
                ResetPosition();
                _newFrame = true;
            }
        }
        if (_slide == FrameMode && _eof) ClearRest(o);
        _newFrame = _slide == FrameMode && (_newFrame || _eof);
        if (_slide != FrameMode || _newFrame)
        {
            long offset = _newFrame ? 0 : MathUtil.Rescale(_outHopIndex, _hop, _outHop);
            offset = MathUtil.RescaleQ(offset - ((_padded - _hop) >> 1), new(1, In.SampleRate), In.TimeBase);
            o.Pts = _inPts == FFConst.NoPts ? _inPts : Rescale(_inPts + offset, In.TimeBase, Out.TimeBase);
            o.Duration = 1;
        }
        if (++_outHopIndex >= _outHop) _outHopIndex = _hopIndex = 0;
        if (_slide == FrameMode && !_newFrame || _oldPts >= o.Pts) return true;
        _oldPts = o.Pts;
        _newFrame = false;
        Send(0, Clone(o));
        return false;
    }

    protected override bool Activate()
    {
        if (_picture is null)
        {
            _picture = NewVideo(Out);
            for (int p = 0; p < _picture.PlaneCount; p++)
                for (int y = 0; y < _h; y++) _picture.Row(p, y, _w).Fill((byte)(p is 1 or 2 ? 128 : 0));
            _picture.ColorRange = ColorRange.Jpeg;
        }
        bool more = false;
        if (_hopIndex < _hop)
        {
            var f = _eof ? null : TakeSamples(0, 1, _hop - _hopIndex);
            if (f is not null || _eof)
            {
                more = true;
                Prepare(f);
                if (f is null) _hopIndex = _hop;
                else
                {
                    if (_hopIndex == 0)
                    {
                        _inPts = f.Pts;
                        if (_oldPts == FFConst.NoPts) _oldPts = Rescale(_inPts, In.TimeBase, Out.TimeBase) - 1;
                    }
                    _hopIndex += f.SampleCount;
                    Graph.Recycle(f);
                }
            }
        }
        if (_hopIndex >= _hop || _outHopIndex > 0)
        {
            if (_outHopIndex == 0) for (int c = 0; c < _channels; c++) Transform(c);
            if (!Output()) return true;
            more = true;
        }
        if (_eof)
        {
            if (_slide == FrameMode) Output();
            SendEof(0, _eofPts);
            return true;
        }
        if (!Ended(0, out long pts)) return more;
        _eof = true;
        _eofPts = Rescale(pts, In.TimeBase, Out.TimeBase);
        return true;
    }

    public override void Dispose()
    {
        base.Dispose();
        if (_picture is not null) Graph.Recycle(_picture);
    }
}
