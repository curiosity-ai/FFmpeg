// Port of libavfilter/avf_showspectrum.c and vaf_spectrumsynth.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Filter;

/// <summary>What showspectrum and showspectrumpic share.</summary>
internal sealed class SpectrumDrawer
{
    private const int Replace = 0, Scroll = 1, FullFrame = 2, ReverseScroll = 3, LeftReplace = 4;
    private const int Log = 3;
    private const double Ln10 = 2.30258509299404568402;

    private readonly bool _separate, _logFrequency, _single;
    private readonly int _scale, _colorMode, _data, _start, _stop, _rate, _bins, _length;
    private readonly float _saturation, _rotation, _gain, _range, _limit, _opacity, _dmin, _dmax;
    private readonly ChannelLayout _layout;
    private readonly int _w, _h, _channels, _padX, _padY, _width, _height;
    private readonly ExactFft<float> _fft;
    private readonly ExactFft<float>? _ifft;
    private readonly float[] _window, _chirp = [], _in, _combined;
    private readonly float[][] _history, _spectra, _magnitudes, _phases;
    private readonly (int A, int B, float Delta)[] _positions = [];
    private readonly double _windowScale;
    private int _oldLength;

    public readonly bool Horizontal, Legend;
    public readonly int Slide, Size;
    public int Hop, X;
    public Frame? Picture;

    public SpectrumDrawer(FilterOptions options, Link input, Link link, bool single)
    {
        (_single, _layout, _rate, _channels) = (single, input.Layout, input.SampleRate, input.Layout.Channels);
        (_w, _h) = ParseUtils.VideoSize(options.Str("size"));
        (_separate, _logFrequency, Legend, Horizontal) = (options.I("mode") == 1, options.I("fscale") == 1, options.B("legend"), options.I("orientation") == 1);
        (_scale, _colorMode, _data, Slide) = (options.I("scale"), options.I("color"), single ? 0 : options.I("data"), single ? Replace : options.I("slide"));
        (_saturation, _rotation, _gain, _range) = (options.F("saturation"), options.F("rotation"), options.F("gain"), options.F("drange"));
        (_limit, _opacity) = (options.F("limit"), options.F("opacity"));
        _dmax = MathF.Exp((float)(_limit * Ln10 / 20f));
        _dmin = MathF.Exp((float)((_limit - _range) * Ln10 / 20f));
        (_start, _stop) = (options.I("start"), Math.Min(options.I("stop"), _rate / 2));
        if ((_stop | _start) != 0 && _stop <= _start) throw SharpFFException.InvalidArgument("Stop frequency should be greater than start.");
        (link.Width, link.Height, link.Sar) = (_w, _h, new(1, 1));
        if (Legend)
        {
            (_padX, _padY) = ((int)((Math.Log10(_rate) + 1) * 25), 64);
            link.Width += _padX * 2;
            link.Height += _padY * 2;
        }
        (_width, _height) = (link.Width, link.Height);
        _length = Horizontal ? _w : _h;
        _bins = _separate ? _length / _channels : _length;
        if (_bins < 1) throw SharpFFException.InvalidArgument("showspectrum: the picture is too small");
        Size = 2 * _bins;
        _fft = new(_stop != 0 ? 2 * Size : Size);
        _window = new float[Size];
        float overlap = WindowFunctions.Generate(_window, options.I("win_func"));
        if (single) overlap = 0;
        else if (options.F("overlap") != 1) overlap = options.F("overlap");
        Hop = (int)((1f - overlap) * Size);
        if (Hop < 1) throw SharpFFException.InvalidArgument("overlap too big");
        foreach (float v in _window) _windowScale += v * v;
        _windowScale = 1f / MathF.Sqrt((float)_windowScale);
        _in = new float[2 * _fft.Length];
        _combined = new float[4 * _length];
        float[][] Buffers(int n)
        {
            var r = new float[_channels][];
            for (int c = 0; c < r.Length; c++) r[c] = new float[n];
            return r;
        }
        (_history, _spectra, _magnitudes, _phases) = (Buffers(Size), Buffers(2 * _fft.Length), Buffers(_length), Buffers(_length));
        if (_stop != 0)
        {
            _ifft = new(_fft.Length, true);
            _chirp = new float[2 * _fft.Length];
        }
        if (!_logFrequency) return;
        _positions = new (int, int, float)[_bins];
        for (int i = 0; i < _bins; i++)
        {
            float range = _stop != 0 ? _stop - _start : _rate / 2, max = _start + range - _start;
            float pos = (20f * CMath.Exp2(i * (MathF.Log2(max) - MathF.Log2(20f)) / _bins) + 20f) * _bins / max;
            _positions[i] = (Math.Clamp(CMath.ToInt(pos), 0, _bins - 1), Math.Clamp(CMath.ToInt(pos + 1), 0, _bins - 1), pos - MathF.Floor(pos));
        }
    }

    public void CreatePicture(Frame o)
    {
        Picture = o;
        int planes = o.PixelFormat == PixelFormat.Yuva444p ? 4 : 3;
        for (int p = 0; p < planes; p++)
            for (int y = 0; y < _height; y++) o.Row(p, y, _width).Fill((byte)(p is 1 or 2 ? 128 : 0));
        o.ColorRange = ColorRange.Jpeg;
        if (!_single && Legend) DrawLegend(0);
        X = Slide == LeftReplace ? Limit - 1 : 0;
    }

    /// <summary>Lines in the direction of time.</summary>
    public int Limit => Horizontal ? _h : _w;

    /// <summary>run_channel_fft for all channels.</summary>
    public void Transform(Samples<float> s, int count)
    {
        for (int c = 0; c < _channels; c++)
        {
            var h = _history[c].AsSpan();
            h[Hop..].CopyTo(h);
            s.Span(c)[..count].CopyTo(h[(Size - Hop)..]);
            h[(Size - Hop + count)..].Clear();
            var g = _spectra[c];
            if (_stop != 0) Zoom(h, g);
            else
            {
                for (int n = 0; n < Size; n++) (_in[2 * n], _in[2 * n + 1]) = (h[n] * _window[n], 0);
                _fft.Transform(_in, g);
            }
        }
    }

    private static void Rotate(float[] g, int n, float c, float s)
    {
        float re = g[2 * n], im = g[2 * n + 1];
        (g[2 * n], g[2 * n + 1]) = (c * re - s * im, s * re + c * im);
    }

    /// <summary>The chirp z transform between two frequencies.</summary>
    private void Zoom(Span<float> samples, float[] g)
    {
        int total = _fft.Length, half = Size / 2;
        float phi = (float)(2.0 * Math.PI * (_stop - _start) / _rate / (half - 1)), theta = (float)(2.0 * Math.PI * _start / _rate);
        Array.Clear(g);
        for (int n = 0; n < Size; n++) g[2 * n] = samples[n] * _window[n];
        Array.Clear(_in);
        for (int n = 0; n < half; n++) (_in[2 * n], _in[2 * n + 1]) = (MathF.Cos(n * n / 2f * phi), MathF.Sin(n * n / 2f * phi));
        for (int n = total - Size, k = Size; n < total; n++, k--) (_in[2 * n], _in[2 * n + 1]) = (MathF.Cos(k * k / 2f * phi), MathF.Sin(k * k / 2f * phi));
        for (int n = 0; n < Size; n++)
        {
            float psi = n * theta + n * n / 2f * phi;
            Rotate(g, n, MathF.Cos(psi), -MathF.Sin(psi));
        }
        _fft.Transform(_in, _chirp);
        g.CopyTo(_in, 0);
        _fft.Transform(_in, g);
        for (int n = 0; n < total; n++)
        {
            float c = g[2 * n], s = g[2 * n + 1];
            _in[2 * n] = (c * _chirp[2 * n] - s * _chirp[2 * n + 1]) / total;
            _in[2 * n + 1] = (s * _chirp[2 * n] + c * _chirp[2 * n + 1]) / total;
        }
        _ifft!.Transform(_in, g);
        for (int n = 0; n < half; n++)
        {
            float psi = n * n / 2f * phi;
            Rotate(g, n, MathF.Cos(psi), -MathF.Sin(psi));
        }
    }

    public void Accumulate()
    {
        float f = (float)(_gain * (_windowScale * (_scale == Log ? _windowScale : 1)));
        for (int c = 0; c < _channels; c++)
        {
            var g = _spectra[c];
            var m = _magnitudes[c];
            for (int y = 0; y < _bins; y++) m[y] += ShowSpatialFilter.Hypot(g[2 * y], g[2 * y + 1]) * f;
        }
    }

    public void Average(float scale)
    {
        foreach (var m in _magnitudes) TensorPrimitives.Multiply(m, scale, m);
    }

    public void ClearMagnitudes()
    {
        foreach (var m in _magnitudes) Array.Clear(m);
    }

    /// <summary>calc_channel_magnitudes, calc_channel_phases or calc_channel_uphases.</summary>
    public void Measure()
    {
        if (_data == 0)
        {
            ClearMagnitudes();
            Accumulate();
            return;
        }
        for (int c = 0; c < _channels; c++)
        {
            var g = _spectra[c];
            var phases = _phases[c].AsSpan(0, _bins);
            if (_data == 1)
            {
                for (int y = 0; y < phases.Length; y++) phases[y] = (float)((MathF.Atan2(g[2 * y + 1], g[2 * y]) / Math.PI + 1) / 2);
                continue;
            }
            for (int y = 0; y < phases.Length; y++) phases[y] = MathF.Atan2(g[2 * y + 1], g[2 * y]);
            const float range = (float)(2.0 * Math.PI), tolerance = (float)Math.PI;
            float previous = 0, max = -float.MaxValue, min = float.MaxValue;
            for (int i = 0; i < phases.Length; i++)
            {
                float d = phases[Math.Min(i + 1, phases.Length - 1)] - phases[i];
                float p = MathF.Ceiling(Math.Abs(d) / range) * range * ((d < tolerance ? 1 : 0) - (d > -tolerance ? 1 : 0));
                phases[i] += p + previous;
                previous += p;
                max = Math.Max(phases[i], max);
                min = Math.Min(phases[i], min);
            }
            float scale = 1f / (max - min + 1.17549435e-38f);
            for (int i = 0; i < phases.Length; i++) phases[i] = Math.Abs((phases[i] - min) * scale);
        }
    }

    private Vector3 ColorRangeOf(int ch)
    {
        float y = _separate ? 256f : 256f / _channels, u = y, v = y;
        if (!_separate && _colorMode == 0) u = v = (float)(y * Math.PI);
        if (_colorMode == 0)
        {
            if (_channels > 1)
            {
                float angle = (float)(2 * Math.PI * ch / _channels + Math.PI * _rotation);
                u *= 0.5f * MathF.Sin(angle);
                v *= 0.5f * MathF.Cos(angle);
            }
            else
            {
                u *= 0.5f * MathF.Sin((float)(Math.PI * _rotation));
                v *= 0.5f * MathF.Cos((float)(Math.PI * _rotation + Math.PI / 2));
            }
        }
        else
        {
            u += u * MathF.Sin((float)(Math.PI * _rotation));
            v += v * MathF.Cos((float)(Math.PI * _rotation + Math.PI / 2));
        }
        return new(y, u * _saturation, v * _saturation);
    }

    /// <summary>Adds the color of a value to <paramref name="o"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddColor(Vector3 range, float a, Span<float> o)
    {
        float af = _opacity * 255f, y = a, u = a, v = a;
        if (_colorMode > 0)
        {
            var t = SpectrumColors.Table.AsSpan((_colorMode - 1) * 32, 32);
            int i = 1;
            while (i < 7 && !(t[4 * i] >= a)) i++;
            var p = t.Slice(4 * i - 4, 8);
            if (a <= p[0]) (y, u, v) = (p[1], p[2], p[3]);
            else if (a >= p[4]) (y, u, v) = (p[5], p[6], p[7]);
            else
            {
                float f = (a - p[0]) / (p[4] - p[0]);
                y = p[1] * (1f - f) + p[5] * f;
                u = p[2] * (1f - f) + p[6] * f;
                v = p[3] * (1f - f) + p[7] * f;
            }
        }
        o[0] += y * range.X;
        o[1] += u * range.Y;
        o[2] += v * range.Z;
        o[3] += a * af;
    }

    private float Value(float a)
    {
        a = CMath.Clip(a, _dmin, _dmax);
        if (_scale != Log) a = (a - _dmin) / (_dmax - _dmin);
        a = _scale switch
        {
            1 => MathF.Sqrt(a),
            2 => MathF.Cbrt(a),
            Log => (_range - _limit + MathF.Log10(a) * 20f) / _range,
            4 => MathF.Sqrt(MathF.Sqrt(a)),
            5 => MathF.Pow(a, 0.2f),
            _ => a,
        };
        return CMath.Clip(a, 0f, 1f);
    }

    private float Inverse(float a)
    {
        if (_scale == Log) return MathF.Exp((float)(Ln10 * (a * _range - _range + _limit) / 20f));
        a = _scale switch { 1 => a * a, 2 => a * a * a, 4 => a * a * a * a, 5 => a * a * a * a * a, _ => a };
        return a * (_dmax - _dmin) + _dmin;
    }

    /// <summary>The first part of plot_spectrum_column: draws the next line and moves on.</summary>
    public void DrawColumn(Frame o)
    {
        var combined = _combined;
        for (int i = 0; i < combined.Length; i += 4) (combined[i], combined[i + 1], combined[i + 2], combined[i + 3]) = (0, 127.5f, 127.5f, 0);
        for (int c = 0; c < _channels; c++)
        {
            var range = ColorRangeOf(c);
            var s = _data == 0 ? _magnitudes[c] : _phases[c];
            var d = combined.AsSpan(_separate ? 4 * c * _bins : 0, 4 * _bins);
            if (!_logFrequency) for (int y = 0; y < _bins; y++) AddColor(range, Value(s[y]), d.Slice(4 * y, 4));
            else
                for (int y = 0; y < _bins; y++)
                {
                    var (a, b, delta) = _positions[y];
                    float a0 = Value(s[a]), a1 = Value(s[b]);
                    AddColor(range, delta * a1 + (1f - delta) * a0, d.Slice(4 * y, 4));
                }
        }
        int planes = o.PixelFormat == PixelFormat.Yuva444p ? 4 : 3;
        if (Slide is Scroll or ReverseScroll)
        {
            bool forward = Slide == Scroll;
            for (int p = 0; p < planes; p++)
            {
                if (!Horizontal)
                    for (int y = 0; y < _h; y++)
                    {
                        var row = o.Row(p, y + _padY, _padX + _w)[_padX..];
                        if (forward) row[1..].CopyTo(row);
                        else row[..^1].CopyTo(row[1..]);
                    }
                else if (forward) for (int y = 1; y < _h; y++) o.Row(p, y + _padY, _padX + _w)[_padX..].CopyTo(o.Row(p, y - 1 + _padY, _padX + _w)[_padX..]);
                else for (int y = _h - 1; y >= 1; y--) o.Row(p, y - 1 + _padY, _padX + _w)[_padX..].CopyTo(o.Row(p, y + _padY, _padX + _w)[_padX..]);
            }
            X = forward ? Limit - 1 : 0;
        }
        for (int p = 0; p < planes; p++)
        {
            var d = o.Data(p);
            int step = Horizontal ? 1 : -o.Stride(p), at = Horizontal ? _padX + (X + _padY) * o.Stride(p) : _padX + (_height - 1 - _padY) * o.Stride(p) + X;
            for (int i = p; i < combined.Length; i += 4, at += step) d[at] = (byte)Math.Clamp(MathF.Round(combined[i], MidpointRounding.ToEven), 0, 255);
        }
    }

    public void Advance()
    {
        if (Slide == LeftReplace)
        {
            if (--X < 0) X = Limit - 1;
        }
        else if (++X >= Limit) X = 0;
    }

    private static string Time(float seconds, bool zero) => zero ? "0" : Math.Log10(seconds) switch
    {
        > 6 => CFormat.F(seconds / 3600, 2) + "h",
        > 3 => CFormat.F(seconds / 60, 2) + "m",
        _ => CFormat.F(seconds, 2) + "s",
    };

    /// <summary>The time under a moving picture.</summary>
    public void DrawTime(Frame o, long pts)
    {
        string s = Time(pts / (float)_rate, false);
        if (!Horizontal)
        {
            for (int y = 0; y < 10; y++) o.Row(0, _height - _padY / 2 - 20 + y, _width).Slice(Math.Max(0, _width / 2 - 4 * _oldLength), 10 * _oldLength).Clear();
            Text(o, _width / 2 - 4 * s.Length, _height - _padY / 2 - 20, s);
        }
        else
        {
            for (int y = 0; y < 10 * _oldLength; y++) o.Row(0, Math.Clamp(_height / 2 - 4 * _oldLength + y, 0, _height - 1), _width).Slice(_padX / 7 + 20, 10).Clear();
            Text(o, _padX / 7 + 20, _height / 2 - 4 * s.Length, s, true);
        }
        _oldLength = s.Length;
    }

    private void Text(Frame o, int x, int y, string s, bool vertical = false)
    {
        bool alpha = o.PixelFormat == PixelFormat.Yuva444p;
        for (int i = 0; i < s.Length; i++)
            for (int cy = 0; cy < 8; cy++)
            {
                int bits = VgaFont.Cga[(s[i] & 255) * 8 + cy];
                for (int cx = 0; cx < 8; cx++)
                {
                    int px = vertical ? x + 7 - cy : x + i * 8 + cx, py = vertical ? y + i * 10 + cx : y + cy;
                    if ((uint)px >= (uint)_width || (uint)py >= (uint)_height) continue;
                    if ((bits & 0x80 >> cx) != 0)
                    {
                        ref byte p = ref o.Row(0, py, _width)[px];
                        p = (byte)~p;
                    }
                    if (alpha) o.Row(3, py, _width)[px] = 255;
                }
            }
    }

    private float Hertz(float bin, float bins, float min, float max) => !_logFrequency ? min + bin / bins * (max - min)
        : min + CMath.Exp2((bin - 0) / (bins - 0) * (MathF.Log2(max - min) - MathF.Log2(20f)) + MathF.Log2(20f));

    private void Tick(int x, int y)
    {
        if ((uint)x < (uint)_width && (uint)y < (uint)_height) Picture!.Row(0, y, _width)[x] = 200;
    }

    public void DrawLegend(long samples)
    {
        var o = Picture!;
        int lines = Limit, strips = _separate ? _channels : 1, last;
        bool multi = _separate && _colorMode == 0;
        float perLine = samples / (float)lines;
        string text = $"{_rate} Hz | {_layout.Describe()}";
        Text(o, 2, _height - 10, "CREATED BY LIBAVFILTER");
        Text(o, _width - 2 - text.Length * 10, _height - 10, text);
        if (_stop != 0)
        {
            text = $"Zoom: {_start} Hz - {_stop} Hz";
            Text(o, _width - 2 - text.Length * 10, 3, text);
        }
        for (int x = 0; x <= _w; x++)
        {
            Tick(_padX - 1 + x, _padY - 1);
            Tick(_padX - 1 + x, _padY + _h);
        }
        for (int y = 0; y < _h + 2; y++)
        {
            Tick(_padX - 1, y + _padY - 1);
            Tick(_padX + _w, y + _padY - 1);
        }
        float range = _stop != 0 ? _stop - _start : _rate / 2;
        string Frequency(int at, int size) => Hertz(at, size, _start, _start + range) is var f && f == 0 ? "DC" : CFormat.F(f, 2);
        void Row(int from, int count, int step, int distance)
        {
            for (int x = 0; x < count; x += step)
            {
                Tick(from + x, _padY - distance);
                Tick(from + x, _h + _padY + distance - 1);
            }
        }
        void Side(int y, int distance)
        {
            Tick(_padX - distance, y);
            Tick(_padX + _w + distance - 1, y);
        }
        if (!Horizontal)
        {
            int h = _h / strips, rest = _separate ? 1 - _h % _channels : 1;
            for (int c = 0; c < strips; c++)
            {
                for (int y = 0; y < h; y += 20) Side(_padY + h * (c + 1) - y - rest, 2);
                for (int y = 0; y < h; y += 40) Side(_padY + h * (c + 1) - y - rest, 3);
                Row(_padX, _w, 40, 2);
                Row(_padX, _w, 80, 3);
                for (int y = 0; y < h; y += 40)
                {
                    string s = Frequency(y, h);
                    Text(o, _padX - 8 * s.Length - 4, h * (c + 1) + _padY - y - 4 - rest, s);
                }
            }
            for (int x = 0; x < _w && _single; x += 80)
            {
                string s = Time(x * perLine / _rate, x == 0);
                Text(o, _padX + x - 4 * s.Length, _h + _padY + 6, s);
                Text(o, _padX + x - 4 * s.Length, _padY - 12, s);
            }
            Text(o, _width / 2 - 4 * 4, _height - _padY / 2, "TIME");
            Text(o, _padX / 7, _height / 2 - 14 * 4, "FREQUENCY (Hz)", true);
        }
        else
        {
            int w = _w / strips;
            for (int y = 0; y < _h; y += 20) Side(_padY + y, 2);
            for (int y = 0; y < _h; y += 40) Side(_padY + y, 3);
            last = 0;
            for (int c = 0; c < strips; c++)
            {
                Row(_padX + w * c, w, 40, 2);
                Row(_padX + w * c, w, 80, 3);
                for (last = 0; last < w - 79; last += 80)
                {
                    string s = Frequency(last, w);
                    Text(o, _padX - 4 * s.Length + last + w * c, _padY - 12, s);
                    Text(o, _padX - 4 * s.Length + last + w * c, _h + _padY + 6, s);
                }
            }
            for (int y = 0; y < _h && _single; y += 40)
            {
                string s = Time(y * perLine / _rate, last == 0);
                Text(o, _padX - 8 * s.Length - 4, _padY + y - 4, s);
            }
            Text(o, _padX / 7, _height / 2 - 4 * 4, "TIME", true);
            Text(o, _width / 2 - 14 * 4, _height - _padY / 2, "FREQUENCY (Hz)");
        }
        DrawScale(o, multi);
    }

    private void DrawScale(Frame o, bool multi)
    {
        Span<float> color = stackalloc float[4];
        int planes = o.PixelFormat == PixelFormat.Yuva444p ? 4 : 3, strips = multi ? _channels : 1, h = _h / strips;
        for (int c = 0; c < strips; c++)
        {
            for (int y = 0; y < h; y++)
            {
                (color[0], color[1], color[2], color[3]) = (0, 127.5f, 127.5f, 0);
                for (int k = 0; k < (_separate ? 1 : _channels); k++) AddColor(ColorRangeOf(multi ? _channels - c - 1 : k), y / (float)h, color);
                for (int p = 0; p < planes; p++) o.Row(p, _padY + h * (c + 1) - y - 1, _width).Slice(_w + _padX + 20, 10).Fill((byte)Math.Clamp(CMath.ToInt(color[p]), 0, 255));
            }
            for (int y = 0; c == 0 && y < h + 5; y += 25)
            {
                float a = CMath.Clip(1f - y / (float)(h - 1), 0f, 1f), v = Inverse(a);
                Text(o, _w + _padX + 35, _padY + y - 3, _scale == Log ? CFormat.F(MathF.Log10(v) * 20f, 0) : CFormat.F(v, 3));
            }
        }
        if (_scale == Log) Text(o, _w + _padX + 22, _padY + _h + 20, "dBFS");
    }

    /// <summary>Clears what an incomplete picture of the slide mode fullframe did not reach.</summary>
    public void ClearRest(Frame o)
    {
        int planes = o.PixelFormat == PixelFormat.Yuva444p ? 4 : 3;
        for (int p = 0; p < planes; p++)
            for (int y = Horizontal ? X : 0; y < _height; y++) o.Row(p, y, _width)[(Horizontal ? 0 : X)..].Fill((byte)(p is 1 or 2 ? 128 : 0));
    }
}

public sealed class ShowSpectrumFilter : ActivateFilter
{
    private SpectrumDrawer? _s;
    private readonly Samples<float> _samples = new();
    private long _pts, _last = FFConst.NoPts, _inPts;

    public ShowSpectrumFilter() => (InputTypes, OutputTypes) = ([MediaType.Audio], [MediaType.Video]);

    internal static void Formats(Filter f)
    {
        f.Inputs[0]!.In.Formats = ValueSet<int>.Of((int)SampleFormat.FltP);
        f.Outputs[0]!.Out.Formats = ValueSet<int>.Of((int)PixelFormat.Yuv444p, (int)PixelFormat.Yuvj444p, (int)PixelFormat.Yuva444p);
    }

    protected internal override void QueryFormats() => Formats(this);

    protected internal override void ConfigureOutput(Link link)
    {
        _s = new(Options, In, link, false);
        Rational rate = new(In.SampleRate, _s.Hop);
        if (_s.Slide == 2) rate *= new Rational(1, _s.Limit);
        if (Options.Str("fps") != "auto") rate = ParseUtils.VideoRate(Options.Str("fps"));
        (link.FrameRate, link.TimeBase) = (rate, rate.Invert());
    }

    protected override bool Activate()
    {
        var s = _s!;
        if (s.Picture is null) s.CreatePicture(NewVideo(Out));
        bool full = s.Slide == 2;
        if (QueuedSamples(0) > 0 && TakeSamples(0, s.Hop) is { } f)
        {
            s.Transform(_samples.Load(f), f.SampleCount);
            s.Measure();
            if (!full || s.X == 0) _inPts = f.Pts;
            Plot(f);
            Graph.Recycle(f);
            return true;
        }
        if (!Ended(0)) return false;
        if (full && s.X > 0)
        {
            var o = s.Picture!;
            MakeWritable(o);
            s.ClearRest(o);
            o.Pts = _pts = Rescale(_inPts, In.TimeBase, Out.TimeBase);
            s.Picture = null;
            Send(0, o);
        }
        SendEof(0, _pts);
        return true;
    }

    private void Plot(Frame f)
    {
        var s = _s!;
        var o = s.Picture!;
        MakeWritable(o);
        s.DrawColumn(o);
        bool full = s.Slide == 2;
        if (!full || s.X == 0) _pts = o.Pts = Rescale(_inPts, In.TimeBase, Out.TimeBase);
        s.Advance();
        if (full ? s.X != 0 : _last >= o.Pts) return;
        if (s.Legend) s.DrawTime(o, f.Pts);
        _last = o.Pts;
        Send(0, Clone(o));
    }

    public override void Dispose()
    {
        base.Dispose();
        if (_s?.Picture is { } p) Graph.Recycle(p);
    }
}

public sealed class ShowSpectrumPictureFilter : Filter
{
    private readonly List<Frame> _frames = [];
    private SpectrumDrawer? _s;
    private long _total;

    public ShowSpectrumPictureFilter() => (InputTypes, OutputTypes) = ([MediaType.Audio], [MediaType.Video]);

    protected internal override void QueryFormats() => ShowSpectrumFilter.Formats(this);

    protected internal override void ConfigureOutput(Link link)
    {
        _s = new(Options, In, link, true);
        link.FrameRate = link.TimeBase = new(1, 1);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        _frames.Add(f);
        _total += f.SampleCount;
    }

    protected override void OnEof(int pad, long pts)
    {
        if (_total > 0) Draw();
        SendEof(0, Rescale(pts, In.TimeBase, Out.TimeBase));
    }

    private void Draw()
    {
        var s = _s!;
        s.CreatePicture(NewVideo(Out));
        var o = s.Picture!;
        int size = s.Limit, all = s.Size * size, consumed = 0;
        int block = Math.Max(1, (int)(s.Size * (_total / (all * Math.Ceiling(_total / (float)all)))));
        s.Hop = block;
        int perLine = (int)(_total / ((long)block * size) * block);
        Samples<float> b = new(), current = new();
        b.Alloc(In.Layout.Channels, block);
        b.Clear();
        int frame = 0, offset = 0;
        if (_frames.Count > 0) current.Load(_frames[0]);
        for (int x = 0; x < size;)
        {
            for (int n = 0; n < block && frame < _frames.Count;)
            {
                int k = Math.Min(block - n, current.Length - offset);
                for (int c = 0; c < b.Planes; c++) current.Span(c).Slice(offset, k).CopyTo(b.Span(c)[n..]);
                n += k;
                offset += k;
                if (offset < current.Length) continue;
                offset = 0;
                if (++frame < _frames.Count) current.Load(_frames[frame]);
            }
            s.Transform(b, block);
            s.Accumulate();
            consumed += block;
            if (consumed < perLine) continue;
            s.Average(1f / (consumed / block));
            s.DrawColumn(o);
            s.Advance();
            consumed = 0;
            x++;
            s.ClearMagnitudes();
        }
        o.Pts = 0;
        if (s.Legend) s.DrawLegend(_total);
        s.Picture = null;
        Send(0, o);
    }

    public override void Dispose()
    {
        base.Dispose();
        foreach (var f in _frames) Graph.Recycle(f);
        _frames.Clear();
    }
}

public sealed class SpectrumSynthFilter : ActivateFilter
{
    private readonly Frame?[] _staged = new Frame?[2];
    private int _channels, _size, _bins, _hop, _start, _end, _x, _lines;
    private bool _horizontal;
    private long _pts;
    private float _factor;
    private ExactFft<float>? _fft;
    private float[] _in = [], _out = [];
    private float[][] _buffers = [];
    private readonly float[] _magnitudes = new float[65536];
    private (double Cos, double Sin)[] _phases = [];

    public SpectrumSynthFilter() => (InputTypes, OutputTypes) = ([MediaType.Video, MediaType.Video], [MediaType.Audio]);

    protected internal override void QueryFormats()
    {
        var formats = ValueSet<int>.Of((int)PixelFormat.Gray, (int)PixelFormat.Gray16le, (int)PixelFormat.Yuv444p, (int)PixelFormat.Yuvj444p, (int)PixelFormat.Yuv444p16le);
        Inputs[0]!.In.Formats = Inputs[1]!.In.Formats = formats;
        var o = Out.Out;
        o.Formats = ValueSet<int>.Of((int)SampleFormat.FltP);
        o.Layouts = ValueSet<ChannelLayout>.Of(ChannelLayout.Unspecified(Options.I("channels")));
        o.SampleRates = ValueSet<int>.Of(Options.I("sample_rate"));
    }

    protected internal override void ConfigureOutput(Link link)
    {
        var (a, b) = (Inputs[0]!, Inputs[1]!);
        link.TimeBase = new(1, link.SampleRate);
        if (a.Width != b.Width || a.Height != b.Height) throw SharpFFException.InvalidData("Magnitude and Phase sizes differ");
        if (Rational.Compare(a.TimeBase, b.TimeBase) != 0) throw SharpFFException.InvalidData("Magnitude and Phase time bases differ");
        if (Rational.Compare(a.FrameRate, b.FrameRate) != 0) throw SharpFFException.InvalidData("Magnitude and Phase framerates differ");
        _channels = Options.I("channels");
        _horizontal = Options.I("orientation") == 1;
        _bins = (_horizontal ? a.Width : a.Height) / _channels;
        _lines = _horizontal ? a.Height : a.Width;
        _size = 2 * _bins;
        if (_size == 0) throw SharpFFException.InvalidArgument("spectrumsynth: the picture is too small");
        _fft = new(_size, true);
        (_in, _out, _buffers) = (new float[2 * _size], new float[2 * _size], new float[_channels][]);
        for (int c = 0; c < _channels; c++) _buffers[c] = new float[2 * _size];
        var window = new float[_size];
        float overlap = WindowFunctions.Generate(window, Options.I("win_func")), factor = 0;
        if (Options.F("overlap") != 1) overlap = Options.F("overlap");
        _hop = (int)((1 - overlap) * _size);
        foreach (float v in window) factor += v * v;
        _factor = factor / _size / CMath.FFMax(1 / (1 - overlap) - 1, 1);
        int max = a.PixelFormat is PixelFormat.Gray16le or PixelFormat.Yuv444p16le ? 65535 : 255;
        _phases = new (double, double)[max + 1];
        for (int i = 0; i <= max; i++)
        {
            _magnitudes[i] = (float)(Options.I("scale") == 0 ? i / (double)max : CMath.Exp10((i / (double)max - 1.0) * 6.0));
            float phase = (float)((i / (double)max * 2.0 - 1.0) * Math.PI);
            _phases[i] = (Math.Cos(phase), Math.Sin(phase));
        }
    }

    private int Sample(int input, int x, int y)
    {
        var f = _staged[input]!;
        if (_phases.Length == 256) return f.Row(0, y, x + 1)[x];
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(f.Row(0, y, 2 * x + 2)[(2 * x)..]);
    }

    private void Read(int line, int channel)
    {
        int start = _bins * (_channels - channel) - 1, end = _bins * (_channels - channel - 1);
        for (int f = 0; f < _bins; f++)
        {
            int x = _horizontal ? end + f : line, y = _horizontal ? line : start - f;
            float m = _magnitudes[Sample(0, x, y)];
            var (cos, sin) = _phases[Sample(1, x, y)];
            (_in[2 * f], _in[2 * f + 1]) = ((float)(m * cos), (float)(m * sin));
        }
        _in[2 * _bins] = _in[2 * _bins + 1] = 0;
        for (int y = _bins + 1, f = _bins - 1; y < _size; y++, f--) (_in[2 * y], _in[2 * y + 1]) = (_in[2 * f], -_in[2 * f + 1]);
    }

    private void Line(int line)
    {
        int start = _start, end = _end;
        for (int c = 0; c < _channels; c++)
        {
            Read(line, c);
            _fft!.Transform(_in, _out);
            var b = _buffers[c];
            start = _start;
            int i = 0, j = start;
            for (; j < _end && i < _size; i++, j++) b[j] += _out[2 * i];
            for (; i < _size; i++, j++) b[j] = _out[2 * i];
            start += _hop;
            end = j;
            if (start < _size) continue;
            start -= _size;
            end -= _size;
            if (c != _channels - 1) continue;
            var o = NewAudio(Out, _size);
            for (int k = 0; k < _channels; k++)
            {
                b = _buffers[k];
                for (int n = 0; n < _size; n++) _out[n] = b[n] * _factor;
                Samples<float>.Write(_out, 0, _size, o.AudioData(k));
                b.AsSpan(_size).CopyTo(b);
            }
            o.Pts = _pts;
            _pts += _size;
            Send(0, o);
        }
        (_start, _end) = (start, end);
    }

    private void Lines()
    {
        if (_staged[0] is null || _staged[1] is null) return;
        switch (Options.I("slide"))
        {
            case 0:
                Line(_x);
                if (++_x >= _lines) _x = 0;
                break;
            case 1: Line(_lines - 1); break;
            case 3: Line(0); break;
            default:
                for (int x = 0; x < _lines; x++) Line(x);
                break;
        }
        for (int i = 0; i < 2; i++)
        {
            Graph.Recycle(_staged[i]!);
            _staged[i] = null;
        }
    }

    protected override bool Activate()
    {
        for (int i = 0; i < 2; i++)
        {
            if (_staged[i] is not null) continue;
            _staged[i] = TakeFrame(i);
            if (_staged[i] is null) continue;
            Lines();
            return true;
        }
        for (int i = 0; i < 2; i++)
        {
            if (!Ended(i, out long pts)) continue;
            SendEof(0, pts);
            return true;
        }
        for (int i = 0; i < 2; i++) if (_staged[i] is null) Want(i);
        return false;
    }

    public override void Dispose()
    {
        base.Dispose();
        foreach (var f in _staged) if (f is not null) Graph.Recycle(f);
    }
}
