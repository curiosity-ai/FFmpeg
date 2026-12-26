// Port of libavfilter/avf_a3dscope.c, avf_abitscope.c, avf_ahistogram.c, avf_avectorscope.c and avf_showvolume.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;

using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class ThreeDScopeFilter : ScopeFilter
{
    private readonly record struct Row(float X, float Y, float Z, float W)
    {
        public Row Multiply(in Matrix m) => new(
            X * m.R0.X + Y * m.R1.X + Z * m.R2.X + W * m.R3.X, X * m.R0.Y + Y * m.R1.Y + Z * m.R2.Y + W * m.R3.Y,
            X * m.R0.Z + Y * m.R1.Z + Z * m.R2.Z + W * m.R3.Z, X * m.R0.W + Y * m.R1.W + Z * m.R2.W + W * m.R3.W);
        public float Dot(in Row o) => X * o.X + Y * o.Y + Z * o.Z;
    }

    private readonly record struct Matrix(Row R0, Row R1, Row R2, Row R3)
    {
        public Matrix Multiply(in Matrix m) => new(R0.Multiply(m), R1.Multiply(m), R2.Multiply(m), R3.Multiply(m));
    }

    private readonly Samples<float>?[] _frames = new Samples<float>?[60];
    private int _count;

    protected internal override void QueryFormats() => SetFormats(PixelFormat.Rgba, SampleFormat.FltP);
    protected override bool OnCommand(string cmd, string arg) => Options.SetRuntime(Name, cmd, arg);

    private Matrix View()
    {
        float Angle(string name) => (float)(Options.F(name) * Math.PI / 180f);
        float cr = MathF.Cos(Angle("roll")), sr = MathF.Sin(Angle("roll")), cp = MathF.Cos(Angle("pitch")), sp = MathF.Sin(Angle("pitch")), cy = MathF.Cos(Angle("yaw")), sy = MathF.Sin(Angle("yaw"));
        Matrix rx = new(new(Options.F("xzoom"), 0, 0, 0), new(0, cy, -sy, 0), new(0, sy, cy, 0), new(0, 0, 0, 1));
        Matrix ry = new(new(cp, 0, sp, 0), new(0, Options.F("yzoom"), 0, 0), new(-sp, 0, cp, 0), new(0, 0, 0, 1));
        Matrix rz = new(new(cr, -sr, 0, 0), new(sr, cr, 0, 0), new(0, 0, Options.F("zzoom"), 0), new(0, 0, 0, 1));
        var m = rz.Multiply(rx.Multiply(ry));
        Row eye = new(Options.F("xpos"), Options.F("ypos"), Options.F("zpos"), 0);
        return m with { R3 = m.R3 with { X = -m.R0.Dot(eye), Y = -m.R1.Dot(eye), Z = -m.R2.Dot(eye) } };
    }

    protected override void Draw(Frame f)
    {
        float halfW = (Width - 1) * 0.5f, halfH = (Height - 1) * 0.5f, scale = 1f / BlockSize;
        var o = NewVideo(Out);
        Clear(o);
        SetTime(o, f);
        int last = Math.Min(_count, 59);
        var s = _frames[last] ?? new();
        Array.Copy(_frames, 0, _frames, 1, last);
        _frames[0] = s.Load(f);
        _count = Math.Min(_count + 1, 60);
        float t = 1f / MathF.Tan((float)(Options.F("fov") * 0.5f * Math.PI / 180f));
        const float near = 0.1f, far = 1000000f;
        Matrix projection = new(new(t * (halfW / halfH), 0, 0, 0), new(0, t, 0, 0), new(0, 0, -(far + near) / (far - near), -1), new(0, 0, -(near * far) / (far - near), 0));
        var m = projection.Multiply(View());
        var d = o.Data(0);
        int stride = o.Stride(0);
        for (int k = Options.I("length") - 1; k >= 0; k--)
        {
            if (_frames[k] is not { } h || k >= _count) continue;
            float channels = h.Planes;
            for (int c = 0; c < h.Planes; c++)
            {
                float angle = (float)(c / (channels - 1) * Math.PI);
                int r = CMath.ToInt(128f + 127f * MathF.Sin(angle)), g = CMath.ToInt(128f + 127f * c / (channels - 1)), b = CMath.ToInt(128f + 127f * MathF.Cos(angle));
                var src = h.Span(c);
                float vy = c - (channels - 1) * 0.5f, xy = vy * m.R1.X, yy = vy * m.R1.Y, wy = vy * m.R1.W;
                var color = Vector128.Create(r, g, b, 255f);
                var (r0, r2, r3) = (m.R0, m.R2, m.R3);
                for (int n = src.Length - 1, nn = BlockSize * k; n >= 0; n--, nn++)
                {
                    float vx = src[n], vz = -0.1f + -nn * scale;
                    float dx = vx * r0.X + xy + vz * r2.X + r3.X, dy = vx * r0.Y + yy + vz * r2.Y + r3.Y, dw = vx * r0.W + wy + vz * r2.W + r3.W;
                    int x = CMath.ToInt(dx / dw * halfW + halfW), y = CMath.ToInt(dy / dw * halfH + halfH);
                    if ((uint)x >= (uint)Width || (uint)y >= (uint)Height) continue;
                    float z = CMath.Clip(1f / dw, 0f, 1f);
                    var v = Vector128.ConvertToInt32(color * z).AsByte();
                    BinaryPrimitives.WriteUInt32LittleEndian(d[(y * stride + x * 4)..], Vector128.Shuffle(v, Vector128.Create((byte)0, 4, 8, 12, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255)).AsUInt32()[0]);
                }
            }
        }
        Send(0, o);
    }
}

public sealed class BitScopeFilter : ScopeFilter
{
    private uint[] _colors = [];
    private readonly long[] _counts = new long[64];
    private int _row;

    protected internal override void QueryFormats() =>
        SetFormats(PixelFormat.Rgba, SampleFormat.S16P, SampleFormat.S32P, SampleFormat.U8P, SampleFormat.S64P, SampleFormat.FltP, SampleFormat.DblP);

    protected internal override void ConfigureInput(Link link)
    {
        base.ConfigureInput(link);
        _colors = ParseColors(Options.Str("colors"), link.Layout.Channels);
    }

    /// <summary>One color per channel, as little-endian RGBA; white where none is given.</summary>
    internal static uint[] ParseColors(string s, int count)
    {
        var names = s.Split([' ', '|'], StringSplitOptions.RemoveEmptyEntries);
        var r = new uint[count];
        for (int i = 0; i < count; i++)
        {
            r[i] = uint.MaxValue;
            if (i >= names.Length) continue;
            try
            {
                r[i] = BinaryPrimitives.ReverseEndianness(ParseUtils.Color(names[i]));
            }
            catch (SharpFFException e)
            {
                Log.Error(e.Message);
            }
        }
        return r;
    }

    private void Count(ReadOnlySpan<byte> s, int size)
    {
        Array.Clear(_counts);
        if (size == 2 && Vector256.IsHardwareAccelerated)
            for (int n; s.Length >= 32; s = s[n..])
            {
                n = Math.Min(s.Length & ~31, 32 * 65535);
                for (int b = 0; b < 16; b++)
                {
                    var (sum, bit) = (Vector256<ushort>.Zero, Vector256.Create((ushort)(1 << b)));
                    for (var t = s[..n]; t.Length >= 32; t = t[32..]) sum -= Vector256.Equals(Vector256.Create(t).AsUInt16() & bit, bit);
                    _counts[b] += Vector256.Sum(Vector256.WidenLower(sum) + Vector256.WidenUpper(sum));
                }
            }
        for (; s.Length >= size; s = s[size..])
        {
            ulong x = size switch { 1 => s[0], 2 => BinaryPrimitives.ReadUInt16LittleEndian(s), 4 => BinaryPrimitives.ReadUInt32LittleEndian(s), _ => BinaryPrimitives.ReadUInt64LittleEndian(s) };
            for (; x != 0; x &= x - 1) _counts[BitOperations.TrailingZeroCount(x)]++;
        }
    }

    protected override void Draw(Frame f)
    {
        bool trace = Options.I("mode") != 0;
        Frame o;
        if (trace) o = Clone(Begin(f));
        else
        {
            o = NewVideo(Out);
            Clear(o);
            SetTime(o, f);
        }
        int size = f.SampleFormat.BytesPerSample, depth = size * 8, channels = _colors.Length, w = Width / channels;
        var d = o.Data(0);
        int stride = o.Stride(0);
        for (int c = 0; c < channels; c++)
        {
            Count(f.AudioData(c), size);
            uint color = _colors[c];
            if (trace)
            {
                int wb = w / depth;
                for (int b = 0; b < depth; b++)
                {
                    uint wv = (uint)(_counts[depth - b - 1] * 255 / f.SampleCount), mixed = 0;
                    for (int k = 0; k < 32; k += 8) mixed |= (wv * (color >> k & 255) + 127) / 255 << k;
                    Fill(d.Slice(_row * stride + (w * c + wb * b) * 4, wb * 4), mixed);
                }
            }
            else
            {
                int h = Height / depth;
                for (int b = 0; b < depth; b++)
                {
                    int ww = CMath.ToInt(_counts[depth - b - 1] / (float)f.SampleCount * (w - 1));
                    if (ww > 0) for (int j = 1; j < h - 1; j++) Fill(d.Slice((b * h + j) * stride + w * c * 4, ww * 4), color);
                }
            }
        }
        if (++_row >= Height) _row = 0;
        Send(0, o);
    }
}

public sealed class AudioHistogramFilter : ScopeFilter
{
    private bool _separate, _signed, _log, _scroll;
    private int _scale, _count, _index, _hist, _y, _channels;
    private ulong[] _added = [], _removed = [];
    private float[] _combined = [];
    private Samples<float>[] _frames = [];
    private int _stored;

    protected internal override void QueryFormats() => SetFormats(PixelFormat.Yuva444p, SampleFormat.FltP);

    protected internal override void ConfigureInput(Link link)
    {
        base.ConfigureInput(link);
        (_separate, _signed, _log, _scroll) = (Options.I("dmode") == 1, Options.I("hmode") == 1, Options.I("ascale") == 1, Options.I("slide") == 1);
        (_scale, _count) = (Options.I("scale"), Options.I("acount"));
        _channels = _separate ? link.Layout.Channels : 1;
        (_added, _removed, _combined) = (new ulong[Width * _channels], new ulong[Width * _channels], new float[3 * Width]);
        _frames = new Samples<float>[Math.Max(1, _count + 1)];
        for (int i = 0; i < _frames.Length; i++) _frames[i] = new();
        _hist = _y = (int)(Height * Options.F("rheight"));
    }

    protected override void Clear(Frame f) => ClearRows(f, 0, Height);

    private void ClearRows(Frame f, int from, int to)
    {
        for (int p = 0; p < 4; p++)
            for (int y = from; y < to; y++) f.Row(p, y, Width).Fill((byte)(p is 1 or 2 ? 127 : 0));
    }

    private static int Round(float v) => (int)MathF.Round(v, MidpointRounding.ToEven);

    private void Count(ReadOnlySpan<float> s, Span<ulong> hist)
    {
        int w = Width;
        foreach (float v in s)
        {
            int bin;
            if (!_log) bin = Round(_signed ? (1f + CMath.Clip(v, -1f, 1f)) * 0.5f * (w - 1) : CMath.Clip(Math.Abs(v), 0f, 1f) * (w - 1));
            else
            {
                float l = CMath.Clip(1f + MathF.Log10(Math.Abs(v)) / 6f, 0f, 1f);
                bin = _signed ? Math.Min(w / 2 + (v > 0 ? 1 : -1) * Round(l * (w / 2)), w - 1) : Round(l * (w - 1));
            }
            if ((uint)bin < (uint)hist.Length) hist[bin]++;
        }
    }

    private static byte ClipByte(float v) => (byte)Math.Clamp(CMath.ToInt(v), 0, 255);

    protected override void Draw(Frame f)
    {
        int w = Width, hist = _hist;
        var o = Begin(f);
        ClearRows(o, 0, hist);
        for (int i = 0; i < _combined.Length; i += 3) (_combined[i], _combined[i + 1], _combined[i + 2]) = (0, 127.5f, 127.5f);
        var old = _frames[_index];
        for (int c = 0; c < In.Layout.Channels; c++)
        {
            int at = _separate ? c * w : 0;
            if (_stored > _index && _count >= 0) Count(old.Span(c)[..Math.Min(old.Length, f.SampleCount)], _removed.AsSpan(at, w));
        }
        old.Load(f);
        for (int c = 0; c < In.Layout.Channels; c++) Count(old.Span(c), _added.AsSpan(_separate ? c * w : 0, w));
        _stored = Math.Max(_stored, _index + 1);
        if (++_index > _count) _index = 0;
        ulong max = 1;
        for (int i = 0; i < _added.Length; i++) max = Math.Max(_added[i] - _removed[i], max);
        double norm = _scale switch { 0 => max, 1 => Math.Sqrt(max), 2 => Math.Cbrt(max), _ => Math.Log2(max + 1) };
        Span<byte> py = o.Data(0), pu = o.Data(1), pv = o.Data(2), pa = o.Data(3);
        int sy = o.Stride(0), su = o.Stride(1), sv = o.Stride(2), sa = o.Stride(3);
        bool below = Height > hist;
        for (int c = 0; c < _channels; c++)
        {
            float yf = 255f / _channels, uf = (float)(yf * Math.PI), vf = uf;
            uf = (float)(uf * (0.5 * Math.Sin(2 * Math.PI * c / _channels)));
            vf = (float)(vf * (0.5 * Math.Cos(2 * Math.PI * c / _channels)));
            byte cy = ClipByte(yf), cu = ClipByte(128f + uf), cv = ClipByte(128f + vf);
            for (int n = 0; n < w; n++)
            {
                double a = _added[c * w + n] - _removed[c * w + n], aa = _scale switch
                {
                    0 => a / norm,
                    1 => Math.Sqrt(a) / norm,
                    2 => Math.Cbrt(a) / norm,
                    3 => Math.Log2(a + 1) / norm,
                    _ => 1.0 - Math.Log2(a + 1) / norm,
                };
                if (_scale == 4 && aa == 1) aa = 0;
                int start = hist - CMath.ToInt(aa * (hist - 1));
                if (!_separate)
                {
                    for (int y = start; y < hist; y++) py[y * sy + n] = pa[y * sa + n] = 255;
                    if (!below) continue;
                    (py[_y * sy + n], pu[_y * su + n], pv[_y * sv + n], pa[_y * sa + n]) = ((byte)Math.Clamp(CMath.ToInt(aa * 255), 0, 255), 127, 127, 255);
                    continue;
                }
                byte before = start < hist ? py[start * sy + n] : (byte)0;
                for (int y = start; y < hist && py[y * sy + n] == before; y++) (py[y * sy + n], pu[y * su + n], pv[y * sv + n], pa[y * sa + n]) = (cy, cu, cv, 255);
                var t = _combined.AsSpan(3 * n, 3);
                t[0] = (float)(t[0] + aa * yf);
                t[1] = (float)(t[1] + aa * uf);
                t[2] = (float)(t[2] + aa * vf);
            }
        }
        if (below)
        {
            if (_separate)
                for (int n = 0; n < w; n++)
                    (py[_y * sy + n], pu[_y * su + n], pv[_y * sv + n], pa[_y * sa + n]) = ((byte)CMath.ToInt(_combined[3 * n]), ClipByte(_combined[3 * n + 1]), ClipByte(_combined[3 * n + 2]), 255);
            if (_scroll)
                for (int p = 0; p < 4; p++)
                    for (int y = Height - 1; y > hist; y--) o.Row(p, y - 1, w).CopyTo(o.Row(p, y, w));
            if (_scroll || ++_y >= Height) _y = hist;
        }
        Send(0, Clone(o));
    }
}

public sealed class VectorScopeFilter : ScopeFilter
{
    private uint _lastX, _lastY;
    private readonly int[] _contrast = new int[4];
    private bool _clip;
    private readonly Samples<short> _s16 = new();
    private readonly Samples<float> _flt = new();

    protected internal override void QueryFormats()
    {
        SetFormats(PixelFormat.Rgba, SampleFormat.S16, SampleFormat.Flt);
        In.In.Layouts = ValueSet<ChannelLayout>.Of(ChannelLayout.Stereo);
    }

    protected internal override void ConfigureOutput(Link link)
    {
        base.ConfigureOutput(link);
        (_lastX, _lastY) = ((uint)Width / 2, (uint)(Options.I("mode") == 2 ? Height - 1 : Height / 2));
    }

    protected override bool OnCommand(string cmd, string arg) => Options.SetRuntime(Name, cmd, arg);

    private void Dot(Span<byte> d, int stride, uint x, uint y, int value)
    {
        if (x >= (uint)Width || y >= (uint)Height)
        {
            if (_clip) return;
            (x, y) = (Math.Min(x, (uint)Width - 1), Math.Min(y, (uint)Height - 1));
        }
        var p = d.Slice((int)y * stride + (int)x * 4, 4);
        var c = _contrast;
        p[0] = (byte)Math.Min(p[0] + c[0], value);
        p[1] = (byte)Math.Min(p[1] + c[1], value);
        p[2] = (byte)Math.Min(p[2] + c[2], value);
        p[3] = (byte)Math.Min(p[3] + c[3], value);
    }

    private void Line(Span<byte> d, int stride, int x0, int y0, int x1, int y1)
    {
        int dx = Abs(x1 - x0), sx = x0 < x1 ? 1 : -1, dy = Abs(y1 - y0), sy = y0 < y1 ? 1 : -1, err = (dx > dy ? dx : -dy) / 2;
        while (true)
        {
            Dot(d, stride, (uint)x0, (uint)y0, 255);
            if (x0 == x1 && y0 == y1) return;
            int e = err;
            if (e > -dx)
            {
                err -= dy;
                x0 += sx;
            }
            if (e < dy)
            {
                err += dx;
                y0 += sy;
            }
        }
    }

    private static int Abs(int v) => v >= 0 ? v : -v;

    private void SmoothLine(Span<byte> d, int stride, int x0, int y0, int x1, int y1)
    {
        int sx = x0 < x1 ? 1 : -1, sy = y0 < y1 ? 1 : -1, dx = Abs(x1 - x0), dy = Abs(y1 - y0), sum = dx + dy;
        int e2 = dx * dx + dy * dy == 0 || sum == 0 ? 1 : 0xffffff / sum;
        dx *= e2;
        dy *= e2;
        int err = dx - dy;
        while (true)
        {
            Dot(d, stride, (uint)x0, (uint)y0, 255 - (Abs(err - dx + dy) >> 16));
            e2 = err;
            int x2 = x0;
            if (2 * e2 >= -dx)
            {
                if (x0 == x1) return;
                if (e2 + dy < 0xff0000) Dot(d, stride, (uint)x0, (uint)(y0 + sy), 255 - (e2 + dy >> 16));
                err -= dy;
                x0 += sx;
            }
            if (2 * e2 <= dy)
            {
                if (y0 == y1) return;
                if (dx - e2 < 0xff0000) Dot(d, stride, (uint)(x2 + sx), (uint)y0, 255 - (dx - e2 >> 16));
                err += dx;
                y0 += sy;
            }
        }
    }

    private void Fade(Frame f)
    {
        int r = Options.I("rf"), g = Options.I("gf"), b = Options.I("bf"), a = Options.I("af");
        if ((r | g | b) == 0) return;
        if (r == 255 && g == 255 && b == 255)
        {
            Clear(f);
            return;
        }
        var v = Vector256.Create((uint)(r | g << 8 | b << 16 | a << 24)).AsByte();
        for (int y = 0; y < Height; y++)
        {
            var d = f.Row(0, y, Width * 4);
            for (; d.Length >= 32; d = d[32..]) Vector256.SubtractSaturate(Vector256.Create<byte>(d), v).CopyTo(d);
            for (int i = 0; i < d.Length; i++) d[i] = (byte)Math.Max(0, d[i] - v[i & 3]);
        }
    }

    private static int Sign(float v) => v > 0 ? 1 : -1;

    private static float Scale(float v, int scale) => scale switch
    {
        1 => Sign(v) * MathF.Sqrt(Math.Abs(v)),
        2 => Sign(v) * MathF.Cbrt(Math.Abs(v)),
        3 => Sign(v) * MathF.Log(1 + Math.Abs(v)) / MathF.Log(2),
        _ => v,
    };

    protected override void Draw(Frame f)
    {
        var o = Begin(f);
        Fade(o);
        ReadOnlySpan<float> s;
        if (f.SampleFormat == SampleFormat.S16)
        {
            var t = _s16.Load(f).Span(0);
            _flt.Alloc(1, t.Length);
            var u = _flt.Span(0);
            for (int i = 0; i < u.Length; i++) u[i] = t[i] / 32767f;
            s = u;
        }
        else s = _flt.Load(f).Span(0);
        double zoom = Options.D("zoom");
        int scale = Options.I("scale"), mirror = Options.I("mirror"), mode = Options.I("mode"), draw = Options.I("draw"), hw = Width / 2, hh = mode == 2 ? Height - 1 : Height / 2, h = Height;
        bool swap = Options.B("swap");
        _clip = zoom > 1;
        (_contrast[0], _contrast[1], _contrast[2], _contrast[3]) = (Options.I("rc"), Options.I("gc"), Options.I("bc"), Options.I("ac"));
        if (zoom < 1)
        {
            float max = 0;
            foreach (float v in s) max = Math.Abs(v) > max ? Math.Abs(v) : max;
            max = scale switch { 1 => MathF.Sqrt(max), 2 => MathF.Cbrt(max), 3 => MathF.Log(1 + max) / MathF.Log(2), _ => max };
            if (max > 0) zoom = 1.0 / max;
        }
        var d = o.Data(0);
        int stride = o.Stride(0);
        uint px = _lastX, py = _lastY;
        for (int i = 0; i + 1 < s.Length; i += 2)
        {
            float a = Scale(s[i], scale), b = Scale(s[i + 1], scale);
            if ((mirror & 1) != 0) a = -a;
            if ((mirror & 2) != 0) b = -b;
            if (swap) (a, b) = (b, a);
            uint x, y;
            if (mode == 0) (x, y) = (ToUInt(((b - a) * zoom / 2 + 1) * hw), ToUInt((1.0 - (a + b) * zoom / 2) * hh));
            else if (mode == 1) (x, y) = (ToUInt((b * zoom + 1) * hw), ToUInt((a * zoom + 1) * hh));
            else
            {
                float sx = (float)(b * zoom), sy = (float)(a * zoom);
                float cx = sx * MathF.Sqrt((float)(1 - 0.5 * sy * sy)), cy = sy * MathF.Sqrt((float)(1 - 0.5 * sx * sx));
                (x, y) = (ToUInt(hw + hw * Sign(cx + cy) * (cx - cy) * .7), ToUInt(h - h * Math.Abs(cx + cy) * .7));
            }
            if (draw == 0) Dot(d, stride, x, y, 255);
            else if (draw == 1) Line(d, stride, (int)x, (int)y, (int)px, (int)py);
            else SmoothLine(d, stride, (int)x, (int)y, (int)px, (int)py);
            (px, py) = (x, y);
        }
        (_lastX, _lastY) = (px, py);
        Send(0, Clone(o));
    }
}

public sealed class ShowVolumeFilter : ScopeFilter
{
    private int _w, _h, _gap, _step, _channels, _holdFrames;
    private bool _vertical, _log, _rms;
    private uint[] _colors = [];
    private double[] _volume = [];
    private float[] _held = [];
    private int[] _heldCount = [];
    private readonly byte[] _fade = new byte[256], _fadeAlpha = new byte[256];
    private readonly Samples<float> _s = new();
    private uint _background, _holdColor;

    protected internal override void QueryFormats() => SetFormats(PixelFormat.Rgba, SampleFormat.FltP);

    protected internal override void ConfigureInput(Link link)
    {
        base.ConfigureInput(link);
        (_w, _h, _gap, _step, _channels) = (Options.I("w"), Options.I("h"), Options.I("b"), Options.I("s"), link.Layout.Channels);
        (_vertical, _log, _rms) = (Options.I("o") != 0, Options.I("ds") != 0, Options.I("m") != 0);
        double hold = Options.D("dm");
        if (hold > 0) _holdFrames = (int)CMath.Clip(Rate.ToDouble() * hold, 1, int.MaxValue);
        _holdColor = BinaryPrimitives.ReverseEndianness(ParseUtils.Color(Options.Str("dmc")));
        (_volume, _held, _heldCount) = (new double[_channels], new float[_channels], new int[_channels]);
        if ((long)_channels * (_h + _gap) > int.MaxValue) throw SharpFFException.InvalidArgument("showvolume: too many channels");
        int length = _h * _channels + (_channels - 1) * _gap;
        (Width, Height) = _vertical ? (length, _w) : (_w, length);
        var expr = Expr.Parse(Options.Str("c"), ["VOLUME", "CHANNEL", "PEAK"]);
        _colors = new uint[_channels * _w];
        Span<double> v = stackalloc double[3];
        for (int c = 0; c < _channels; c++)
            for (int i = 0; i < _w; i++)
            {
                float max = i / (float)(_w - 1);
                (v[0], v[1], v[2]) = (20.0 * Math.Log10(max), c, max);
                _colors[c * _w + i] = ToUInt(expr.Eval(v));
            }
        double f = Options.D("f");
        uint alpha = (uint)(Options.F("p") * 255);
        _background = alpha << 24;
        for (int i = 0; i < 256; i++) (_fade[i], _fadeAlpha[i]) = ((byte)(i * f), (byte)CMath.FFMax(i * f, alpha));
    }

    protected override void Clear(Frame f)
    {
        for (int y = 0; y < Height; y++) Fill(f.Row(0, y, Width * 4), _background);
    }

    private int Position(float max)
    {
        float v = _log ? CMath.Clip((float)(0.21 * Math.Log10(max) + 1), 0f, 1f) : max;
        return CMath.ToInt(_vertical ? Height - Height * v : _w * v);
    }

    protected override void Draw(Frame f)
    {
        var o = Begin(f);
        double fade = Options.D("f");
        if (fade == 0) Clear(o);
        else if (fade < 1)
            for (int y = 0; y < Height; y++)
            {
                var d = o.Row(0, y, Width * 4);
                for (; d.Length >= 4; d = d[4..]) (d[0], d[1], d[2], d[3]) = (_fade[d[0]], _fade[d[1]], _fade[d[2]], _fadeAlpha[d[3]]);
            }
        _s.Load(f);
        for (int c = 0; c < _channels; c++)
        {
            float max = 0;
            if (_rms)
            {
                foreach (float v in _s.Span(c)) max += v * v;
                max = MathF.Sqrt(max / f.SampleCount);
            }
            else foreach (float v in _s.Span(c)) max = Math.Abs(v) > max ? Math.Abs(v) : max;
            _volume[c] = 20.0 * Math.Log10(max);
            max = CMath.Clip(max, 0f, 1f);
            int end = Position(max), at = c * (_h + _gap);
            var colors = _colors.AsSpan(c * _w, _w);
            if (_vertical)
                for (int j = _w - 1; j >= end; j--)
                {
                    Fill(o.Row(0, j, Width * 4).Slice(at * 4, _h * 4), colors[_w - j - 1]);
                    if ((j & _step) != 0) j -= _step;
                }
            else
                for (int j = 0; j < _h; j++)
                {
                    var d = o.Row(0, at + j, Width * 4);
                    if (_step == 0)
                    {
                        MemoryCopy(colors[..end], d);
                        continue;
                    }
                    for (int k = 0; k < end; k++)
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(d[(k * 4)..], colors[k]);
                        if ((k & _step) != 0) k += _step;
                    }
                }
            if (_holdFrames == 0) continue;
            if (max >= _held[c] || _heldCount[c] >= _holdFrames) (_held[c], _heldCount[c]) = (max, 0);
            else _heldCount[c]++;
            int line = Math.Max(0, Position(_held[c]) - 1);
            if (_vertical) Fill(o.Row(0, line, Width * 4).Slice(at * 4, _h * 4), _holdColor);
            else for (int j = 0; j < _h; j++) BinaryPrimitives.WriteUInt32LittleEndian(o.Row(0, at + j, Width * 4)[(line * 4)..], _holdColor);
        }
        var r = Clone(o);
        bool names = _h >= 10 && Options.B("t"), numbers = _h >= 8 && Options.B("v");
        if (names || numbers) MakeWritable(r);
        for (int c = 0; c < _channels; c++)
        {
            int at = c * (_h + _gap);
            if (names)
            {
                string name = ChannelLayout.ChannelName(In.Layout.ChannelAt(c));
                if (_vertical) Text(r, at + (_h - 10) / 2, Height - 35, name, true);
                else Text(r, 2, at + (_h - 8) / 2, name);
            }
            if (!numbers) continue;
            string text = CFormat.F(_volume[c], 2);
            if (text.Length > 15) text = text[..15];
            if (_vertical) Text(r, at + (_h - 8) / 2, 2, text, true);
            else Text(r, Math.Max(0, _w - 8 * text.Length), at + (_h - 8) / 2, text);
        }
        Send(0, r);
    }

    private static void MemoryCopy(ReadOnlySpan<uint> s, Span<byte> d)
    {
        for (int i = 0; i < s.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(d.Slice(i * 4, 4), s[i]);
    }
}
