// Port of libavfilter/vsrc_testsrc.c and vsrc_mptestsrc.c (GPL-2.0-or-later).
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using FFmpeg.Util;

namespace FFmpeg.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterPatterns()
    {
        Add("haldclutsrc", static () => new HaldClutSource());
        Add("rgbtestsrc", static () => new RgbTestSource());
        Add("yuvtestsrc", static () => new YuvTestSource());
        Add("pal75bars", static () => new BarsSource());
        Add("pal100bars", static () => new BarsSource());
        Add("smptebars", static () => new BarsSource());
        Add("smptehdbars", static () => new BarsSource());
        Add("allyuv", static () => new AllYuvSource());
        Add("allrgb", static () => new AllRgbSource());
        Add("colorspectrum", static () => new ColorSpectrumSource());
        Add("colorchart", static () => new ColorChartSource());
        Add("zoneplate", static () => new ZonePlateSource());
        Add("mptestsrc", static () => new MpTestSource());
    }
}

/// <summary>A source whose only picture is drawn once.</summary>
public abstract class StillSource : VideoSource
{
    protected override bool DrawOnce => true;
    protected int[] List(string name) => FilterSpec.List(name);
}

public sealed class HaldClutSource : StillSource
{
    protected internal override void QueryFormats() => SetFormats(List("testsrc.haldclutsrc_pix_fmts"));

    protected internal override void Init()
    {
        base.Init();
        int level = Options.I("level");
        Width = Height = level * level * level;
    }

    protected override void Draw(Frame f)
    {
        var desc = Out.Desc;
        int level = Options.I("level"), depth = desc.Comp[0].Depth, alpha = (1 << depth) - 1, size = depth > 8 ? 2 : 1, w = Width;
        bool planar = desc.Has(PixFmtFlags.Planar);
        int step = planar ? size : FilterUtil.PixelStep(desc, 0);
        level *= level;
        float scale = (float)alpha / (level - 1);
        Span<int> map = stackalloc int[4];
        FilterUtil.RgbaMap(desc, map);
        bool four = planar ? f.PlaneCount == 4 : step == 4 * size;
        for (int c = 0; c < (four ? 4 : 3); c++)
        {
            var d = f.Data(planar ? map[c] : 0);
            int stride = f.Stride(planar ? map[c] : 0), at = planar ? 0 : map[c] * size, divide = c switch { 0 => 1, 1 => level, _ => level * level };
            for (int i = 0, x = 0, y = 0; i < level * level * level; i++)
            {
                int v = c == 3 ? alpha : Math.Clamp((int)(i / divide % level * scale), 0, alpha), o = y * stride + x * step + at;
                if (size == 1) d[o] = (byte)v;
                else BinaryPrimitives.WriteUInt16LittleEndian(d[o..], (ushort)v);
                if (++x == w) (x, y) = (0, y + 1);
            }
        }
    }
}

/// <summary>Ramps of single components, written through the format descriptor.</summary>
public abstract class RampSource : StillSource
{
    protected static void Put(Frame f, ComponentDescriptor c, int x, int y, int v)
    {
        var d = f.Data(c.Plane)[(y * f.Stride(c.Plane) + x * c.Step + c.Offset)..];
        if (c.Shift + c.Depth <= 8 && c.Depth <= 8) d[0] |= (byte)(v << c.Shift);
        else BinaryPrimitives.WriteUInt16LittleEndian(d, (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(d) | v << c.Shift));
    }

    protected static void Clear(Frame f)
    {
        for (int p = 0; p < f.PlaneCount; p++) f.Data(p).Clear();
    }
}

public sealed class RgbTestSource : RampSource
{
    protected internal override void QueryFormats() => SetFormats(List("testsrc.rgbtest_pix_fmts"));

    protected override void Draw(Frame f)
    {
        var desc = Out.Desc;
        var comp = desc.Comp;
        int w = Width, h = Height, depth = comp[0].Depth, full = Math.Max(depth, 8);
        // C writes these formats with red and blue exchanged
        bool swap = desc.Format is PixelFormat.Bgr444le or PixelFormat.Rgb444le or PixelFormat.Bgr555le or PixelFormat.Rgb555le or PixelFormat.Bgr565le or PixelFormat.Rgb565le
            or PixelFormat.Rgb48le or PixelFormat.Bgr48le or PixelFormat.Rgba64le or PixelFormat.Bgra64le;
        bool complement = Options.B("complement");
        Clear(f);
        for (int y = 0; y < h; y++)
        {
            int set = complement ? 6 * y < h ? 1 : 6 * y < 2 * h ? 6 : 6 * y < 3 * h ? 2 : 6 * y < 4 * h ? 5 : 6 * y < 5 * h ? 4 : 3 : 3 * y < h ? 1 : 3 * y < 2 * h ? 2 : 4;
            for (int x = 0; x < w; x++)
            {
                int c = (1 << full) * x / w;
                for (int i = 0; i < 3; i++)
                    if ((set >> (swap ? 2 - i : i) & 1) != 0) Put(f, comp[i], x, y, c >> (full - (depth < 8 ? comp[i].Depth : full)));
                if (desc.NbComponents == 4) Put(f, comp[3], x, y, c);
                else if (desc.Format is PixelFormat.X2rgb10le or PixelFormat.X2bgr10le) f.Data(0)[y * f.Stride(0) + 4 * x + 3] |= 0xC0;
            }
        }
    }
}

public sealed class YuvTestSource : RampSource
{
    protected internal override void QueryFormats() => SetFormats(List("testsrc.yuvtest_pix_fmts"));

    protected override void Draw(Frame f)
    {
        var desc = Out.Desc;
        int w = Width, h = Height, factor = 1 << desc.Comp[0].Depth;
        Clear(f);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int c = factor * x / w, ramp = 3 * y < h ? 0 : 3 * y < 2 * h ? 1 : 2;
                for (int i = 0; i < 3; i++) Put(f, desc.Comp[i], x, y, i == ramp ? c : factor / 2);
                if (desc.NbComponents == 4) Put(f, desc.Comp[3], x, y, c);
                int at = y * f.Stride(0);
                switch (desc.Format)
                {
                    case PixelFormat.Vuyx: f.Data(0)[at + 4 * x + 3] = 255; break;
                    case PixelFormat.Xv30le: f.Data(0)[at + 4 * x + 3] |= 0xC0; break;
                    case PixelFormat.V30xle: f.Data(0)[at + 4 * x] |= 3; break;
                    case PixelFormat.Xv36le: BinaryPrimitives.WriteUInt16LittleEndian(f.Data(0)[(at + 8 * x + 6)..], 0xFFF0); break;
                    case PixelFormat.Xv48le: BinaryPrimitives.WriteUInt16LittleEndian(f.Data(0)[(at + 8 * x + 6)..], 0xFFFF); break;
                }
            }
    }
}

/// <summary>PAL and SMPTE colour bars.</summary>
public sealed class BarsSource : StillSource
{
    private static ReadOnlySpan<byte> Rainbow =>
    [
        180, 128, 128, 255, 162, 44, 142, 255, 131, 156, 44, 255, 112, 72, 58, 255, 84, 184, 198, 255, 65, 100, 212, 255, 35, 212, 114, 255,
    ];

    private static ReadOnlySpan<byte> Rainbow100 =>
    [
        235, 128, 128, 255, 210, 16, 146, 255, 170, 166, 16, 255, 145, 54, 34, 255, 106, 202, 222, 255, 81, 90, 240, 255, 41, 240, 110, 255,
    ];

    private static ReadOnlySpan<byte> RainbowHd =>
    [
        180, 128, 128, 255, 168, 44, 136, 255, 145, 147, 44, 255, 133, 63, 52, 255, 63, 193, 204, 255, 51, 109, 212, 255, 28, 212, 120, 255,
    ];

    private static ReadOnlySpan<byte> Wobnair =>
    [
        35, 212, 114, 255, 19, 128, 128, 255, 84, 184, 198, 255, 19, 128, 128, 255, 131, 156, 44, 255, 19, 128, 128, 255, 180, 128, 128, 255,
    ];

    private static ReadOnlySpan<byte> White => [235, 128, 128];
    private static ReadOnlySpan<byte> Neg4Ire => [7, 128, 128];
    private static ReadOnlySpan<byte> Pos4Ire => [24, 128, 128];
    private static ReadOnlySpan<byte> IPixel => [57, 156, 97];
    private static ReadOnlySpan<byte> QPixel => [44, 171, 147];
    private static ReadOnlySpan<byte> Gray40 => [104, 128, 128];
    private static ReadOnlySpan<byte> Gray15 => [49, 128, 128];
    private static ReadOnlySpan<byte> Cyan => [188, 154, 16];
    private static ReadOnlySpan<byte> Yellow => [219, 16, 138];
    private static ReadOnlySpan<byte> Blue => [32, 240, 118];
    private static ReadOnlySpan<byte> Red => [63, 102, 240];
    private static ReadOnlySpan<byte> Black0 => [16, 128, 128];
    private static ReadOnlySpan<byte> Black2 => [20, 128, 128];
    private static ReadOnlySpan<byte> Black4 => [25, 128, 128];
    private static ReadOnlySpan<byte> Neg2 => [12, 128, 128];

    protected internal override void QueryFormats()
    {
        // C compares the name of the instance, which is only the name of the filter if the user chose it
        SetCommon(ValueSet<int>.Of(Instance == "smptehdbars" ? 1 : 5), static (l, s) => l.ColorSpaces ??= s);
        SetCommon(ValueSet<int>.Of((int)ColorRange.Mpeg), static (l, s) => l.ColorRanges ??= s);
        SetFormats(List("testsrc.smptebars_pix_fmts"));
    }

    private void Bar(Frame f, ReadOnlySpan<byte> color, int x, int y, int w, int h)
    {
        x = Math.Min(x, Width - 1);
        y = Math.Min(y, Height - 1);
        w = Math.Max(Math.Min(w, Width - x), 0);
        h = Math.Max(Math.Min(h, Height - y), 0);
        for (int p = 0; p < 3; p++)
        {
            int sx = p == 0 ? 0 : Out.Desc.Log2ChromaW, sy = p == 0 ? 0 : Out.Desc.Log2ChromaH, n = MathUtil.CeilRShift(w, sx);
            // C fills the first row of the bar even when its height is 0
            for (int i = 0; i < Math.Max(MathUtil.CeilRShift(h, sy), 1); i++) f.Data(p).Slice(((y >> sy) + i) * f.Stride(p) + (x >> sx), n).Fill(color[p]);
        }
    }

    protected override void Draw(Frame f)
    {
        int ax = (1 << Out.Desc.Log2ChromaW) - 1, ay = (1 << Out.Desc.Log2ChromaH) - 1, w = Width, h = Height, x = 0;
        int AlignX(int v) => (v + ax) & ~ax;
        int AlignY(int v) => (v + ay) & ~ay;
        void Next(ReadOnlySpan<byte> c, int y, int width, int height)
        {
            Bar(f, c, x, y, width, height);
            x += width;
        }
        if (Name.StartsWith("pal"))
        {
            int r = AlignX((w + 7) / 8);
            bool full = Name == "pal100bars";
            for (int i = 0; i < 7; i++) Next(full ? Rainbow100[(4 * i)..] : i == 0 ? White : Rainbow[(4 * i)..], 0, r, h);
            Next(Black0, 0, r, h);
        }
        else if (Name == "smptebars")
        {
            int rw = AlignX((w + 6) / 7), rh = AlignY(h * 2 / 3), wh = AlignY(h * 3 / 4 - rh), pw = AlignX(rw * 5 / 4), ph = h - wh - rh, y = rh + wh;
            for (int i = 0; i < 7; i++)
            {
                Bar(f, Rainbow[(4 * i)..], x, 0, rw, rh);
                Next(Wobnair[(4 * i)..], rh, rw, wh);
            }
            x = 0;
            Next(IPixel, y, pw, ph);
            Next(White, y, pw, ph);
            Next(QPixel, y, pw, ph);
            Next(Black0, y, AlignX(5 * rw - x), ph);
            int t = AlignX(rw / 3);
            Next(Neg4Ire, y, t, ph);
            Next(Black0, y, t, ph);
            Next(Pos4Ire, y, t, ph);
            Next(Black0, y, w - x, ph);
        }
        else
        {
            int dw = AlignX(w / 8), rh = AlignY(h * 7 / 12), rw = AlignX((w + 3) / 4 * 3 / 7), y = 0;
            Next(Gray40, y, dw, rh);
            for (int i = 0; i < 7; i++) Next(RainbowHd[(4 * i)..], y, rw, rh);
            Next(Gray40, y, w - x, rh);
            y = rh;
            rh = AlignY(h / 12);
            Bar(f, Cyan, 0, y, dw, rh);
            x = dw;
            Next(IPixel, y, rw, rh);
            int t = rw * 6;
            Next(RainbowHd, y, t, rh);
            int left = x;
            Next(Blue, y, w - x, rh);
            y += rh;
            Bar(f, Yellow, 0, y, dw, rh);
            x = dw;
            Next(QPixel, y, rw, rh);
            Span<byte> ramp = [0, 128, 128];
            for (int i = 0; i < t; i += ax + 1)
            {
                ramp[0] = (byte)(i * 255 / t);
                Next(ramp, y, ax + 1, rh);
            }
            Next(Red, y, w - x, rh);
            y += rh;
            h -= y;
            Bar(f, Gray15, 0, y, dw, h);
            x = dw;
            Next(Black0, y, AlignX(rw * 3 / 2), h);
            Next(White, y, AlignX(rw * 2), h);
            Next(Black0, y, AlignX(rw * 5 / 6), h);
            t = AlignX(rw / 3);
            Next(Neg2, y, t, h);
            Next(Black0, y, t, h);
            Next(Black2, y, t, h);
            Next(Black0, y, t, h);
            Next(Black4, y, t, h);
            Next(Black0, y, left - x, h);
            Next(Gray15, y, w - x, h);
        }
    }
}

public sealed class AllYuvSource : StillSource
{
    protected internal override void QueryFormats() => SetFormats((int)PixelFormat.Yuv444p, (int)PixelFormat.Gbrp);

    protected internal override void Init()
    {
        base.Init();
        Width = Height = 4096;
    }

    protected override void Draw(Frame f)
    {
        for (int y = 0; y < 4096; y++)
        {
            Span<byte> a = f.Row(0, y, 4096), b = f.Row(1, y, 4096);
            for (int x = 0; x < 2048; x++)
            {
                a[x] = a[4095 - x] = (byte)(x / 8);
                int v = y % 16 + x % 8 * 16;
                b[x] = (byte)v;
                b[4095 - x] = (byte)(128 + v);
            }
            f.Row(2, y, 4096).Fill((byte)(y / 16));
        }
    }
}

public sealed class AllRgbSource : StillSource
{
    protected internal override void QueryFormats() => SetFormats((int)PixelFormat.Rgb24);

    protected internal override void Init()
    {
        base.Init();
        Width = Height = 4096;
    }

    protected override void Draw(Frame f)
    {
        for (int y = 0; y < 4096; y++)
        {
            var d = f.Row(0, y, 3 * 4096);
            for (int x = 0; x < 4096; x++) (d[3 * x], d[3 * x + 1], d[3 * x + 2]) = ((byte)x, (byte)y, (byte)(x >> 8 | y >> 8 << 4));
        }
    }
}

public sealed class ColorSpectrumSource : StillSource
{
    protected internal override void QueryFormats() => SetFormats((int)PixelFormat.Gbrpf32le);

    protected override void Draw(Frame f)
    {
        float w = Width - 1f, h = Height - 1f;
        int type = Options.I("type");
        for (int y = 0; y < Height; y++)
        {
            Span<byte> r = f.Row(2, y, 4 * Width), g = f.Row(0, y, 4 * Width), b = f.Row(1, y, 4 * Width);
            float yh = y / h, saturation = type == 2 ? yh > 0.5f ? 2f * (yh - 0.5f) : 1f - 2f * yh : type == 1 ? 1f - yh : yh;
            float target = type == 1 ? 1f : type == 2 ? yh > 0.5f ? 0f : 1f : 0f;
            for (int x = 0; x < Width; x++)
            {
                float hue = x / w;
                Pix.F32(r, x, Shade(hue, 0f, target, saturation));
                Pix.F32(g, x, Shade(hue, 4f, target, saturation));
                Pix.F32(b, x, Shade(hue, 2f, target, saturation));
            }
        }
    }

    private static float Shade(float hue, float offset, float target, float saturation)
    {
        float v = MathF.Abs((hue * 6f + offset) % 6f - 3f) - 1f;
        v = v < 1 ? v > 0 ? v : 0 : 1;
        return target * saturation + v * v * (3f - 2f * v) * (1f - saturation);
    }
}

public sealed class ColorChartSource : StillSource
{
    private static ReadOnlySpan<byte> Reference =>
    [
        115, 82, 68, 194, 150, 130, 98, 122, 157, 87, 108, 67, 133, 128, 177, 103, 189, 170, 214, 126, 44, 80, 91, 166, 193, 90, 99, 94, 60, 108, 157, 188, 64, 224, 163, 46, 56, 61, 150, 70, 148, 73, 175, 54, 60, 231, 199, 31, 187, 86, 149, 8, 133, 161, 243, 243, 242, 200, 200, 200, 160, 160, 160, 122, 122, 121, 85, 85, 85, 52, 52, 52,
    ];

    private static ReadOnlySpan<byte> Skin =>
    [
        54, 38, 43, 105, 43, 42, 147, 43, 43, 77, 41, 42, 134, 43, 41, 201, 134, 118, 59, 41, 41, 192, 103, 76, 208, 156, 141, 152, 82, 61, 162, 132, 118, 212, 171, 150, 205, 91, 31, 164, 100, 55, 204, 136, 95, 178, 142, 116, 210, 152, 108, 217, 167, 131, 206, 166, 126, 208, 163, 97, 245, 180, 0, 212, 184, 125, 179, 165, 150, 196, 184, 105,
    ];

    private int _w, _h;

    protected internal override void QueryFormats() => SetFormats((int)PixelFormat.Gbrp);

    protected internal override void Init()
    {
        base.Init();
        (_w, _h) = ParseUtils.VideoSize(Options.Str("patch_size"));
        (Width, Height) = (6 * _w, 4 * _h);
    }

    protected override void Draw(Frame f)
    {
        var colors = Options.I("preset") == 0 ? Reference : Skin;
        for (int i = 0; i < 24; i++)
            for (int c = 0; c < 3; c++)
                for (int y = 0; y < _h; y++) f.Data(c == 0 ? 2 : c - 1).Slice((i / 6 * _h + y) * f.Stride(c == 0 ? 2 : c - 1) + i % 6 * _w, _w).Fill(colors[3 * i + c]);
    }
}

public sealed class ZonePlateSource : VideoSource
{
    private byte[] _lut = [];
    private int[] _phases = [];

    protected internal override void QueryFormats()
    {
        SetCommon(ValueSet<int>.Of((int)ColorRange.Jpeg), static (l, s) => l.ColorRanges ??= s);
        SetFormats(FilterSpec.List("testsrc.zoneplate_pix_fmts"));
    }

    protected internal override void ConfigureOutput(Link l)
    {
        base.ConfigureOutput(l);
        if (Width < 2) throw FFmpegException.InvalidArgument("zoneplate: the picture must be at least 2 pixels wide");
        int size = 1 << Options.I("precision"), depth = l.Desc.Comp[0].Depth, bytes = depth > 8 ? 2 : 1;
        _phases = new int[Width];
        // two more bytes, so that 16-bit reads of the last entry stay inside
        _lut = new byte[size * bytes + 2];
        for (int i = 0; i < size; i++)
        {
            int v = (int)MathF.Round(((1 << depth) - 1) * (0.5f + 0.5f * MathF.Sin((float)(2f * Math.PI * i / size))));
            if (bytes == 1) _lut[i] = (byte)v;
            else U16.Put(_lut, i, v);
        }
    }

    protected override void Draw(Frame f)
    {
        int w = Width, h = Height, mask = (1 << Options.I("precision")) - 1;
        int t = (int)(Pts + Options.I("to")), kt2t = Options.I("kt2") * t * t, ktt = Options.I("kt") * t, kx = Options.I("kx"), ky = Options.I("ky"), ky2 = Options.I("ky2");
        int skxy = 0xffff / (w / 2), skx2 = 0xffff / w, dkxt = Options.I("kxt") * t, kyt = Options.I("kyt") * t, kxy = Options.I("kxy"), kx2 = Options.I("kx2");
        int xreset = -(w / 2) - Options.I("xo"), yreset = -(h / 2) - Options.I("yo"), depth = Out.Desc.Comp[0].Depth;
        Span<int> phases = _phases;
        for (int j = 0; j < h; j++)
        {
            int y = yreset + j, dkxy = kxy * y * skxy, step = kx + dkxt, akxy = dkxy * xreset;
            int phase = Options0 + (j + 1) * ky + ktt + (j + 1) * kyt + ky2 * y * y / h + (kt2t >> 1);
            for (int i = 0, x = xreset; i < phases.Length; i++, x++)
            {
                phase += step;
                akxy += dkxy;
                phases[i] = phase + (akxy >> 16) + (kx2 * x * x * skx2 >> 16);
            }
            for (int p = 0; p < 3; p++)
            {
                int offset = p == 0 ? 0 : p == 1 ? Options.I("ku") : Options.I("kv");
                if (depth == 8)
                {
                    var d = f.Row(p, j, w)[..phases.Length];
                    ReadOnlySpan<byte> lut = _lut.AsSpan(0, mask + 1);
                    for (int i = 0; i < d.Length; i++) d[i] = lut[phases[i] + offset & mask];
                }
                else
                {
                    var d = f.Row(p, j, 2 * w);
                    for (int i = 0; i < phases.Length; i++) U16.Put(d, i, U16.Get(_lut, phases[i] + offset & mask));
                }
            }
        }
    }

    private int Options0 => Options.I("k0");
}

/// <summary>vsrc_mptestsrc.c: the test patterns of MPlayer.</summary>
public sealed class MpTestSource : VideoSource
{
    private readonly double[] _c = new double[64], _temp = new double[64];
    private readonly int[] _block = new int[64];
    private long _end;

    protected override PictureType Type => default;
    protected internal override void QueryFormats() => SetFormats((int)PixelFormat.Yuv420p);

    protected internal override void Init()
    {
        base.Init();
        Width = Height = 512;
        long duration = Options.Given("duration") ? Options.Duration("duration", -1) : -1;
        _end = duration >= 0 ? MathUtil.RescaleQ(duration, Rational.TimeBaseQ, TimeBase) : long.MaxValue;
        for (int i = 0; i < 8; i++)
        {
            double s = i == 0 ? Math.Sqrt(0.125) : 0.5;
            for (int j = 0; j < 8; j++) _c[i * 8 + j] = s * Math.Cos(Math.PI / 8.0 * i * (j + 0.5));
        }
    }

    protected override void Produce()
    {
        if (Pts > _end) SendEof(0, Pts);
        else Next();
    }

    protected override void Draw(Frame f)
    {
        long m = Options.L("max_frames"), frame = Pts / m;
        int off = (int)(Pts % m), test = Options.I("test");
        Span<byte> luma = f.Data(0), u = f.Data(1);
        int ys = f.Stride(0), us = f.Stride(1);
        for (int y = 0; y < 512; y++) f.Row(0, y, 512).Clear();
        for (int y = 0; y < 256; y++)
        {
            f.Row(1, y, 256).Fill(128);
            f.Row(2, y, 256).Fill(128);
        }
        if (test == 10 && off != 0) test = (int)(frame % 10);
        switch (test)
        {
            case 0: Dc(luma, ys, off); break;
            case 1: Dc(u, us, off); break;
            case 2 or 3:
                for (int i = 0; i < 64; i++) Basis((test == 2 ? luma : u)[(i / 8 * 16 * (test == 2 ? ys : us) + i % 8 * 16)..], test == 2 ? ys : us, 4 * (96 + off), i);
                break;
            case 4 or 5:
                for (int i = 0; i < 256; i++) Basis((test == 4 ? luma : u)[(i / 16 * 16 * (test == 4 ? ys : us) + i % 16 * 16)..], test == 4 ? ys : us, 4 * (off + i), 1);
                break;
            case 6:
                for (int i = 0; i < 64; i++)
                {
                    int x = i % 8 * 16, y = i / 8 * 16, amp = (64 + off) * 4;
                    for (int k = 0; k < 4; k++) if ((i >> k & 1) != 0) Basis(luma[((y * 2 + k / 2 * 8) * ys + x * 2 + k % 2 * 8)..], ys, amp, 1);
                    if ((i & 16) != 0) Basis(u[(y * us + x)..], us, amp, 1);
                    if ((i & 32) != 0) Basis(f.Data(2)[(y * f.Stride(2) + x)..], f.Stride(2), amp, 1);
                }
                break;
            case 7:
                for (int y = 0; y < 256; y++) for (int x = 0; x < 256 && (y & 16) == 0; x++) luma[y * ys + x] = (byte)(x + off * 8 / (y / 32 + 1));
                break;
            case 8:
                int color = 0;
                for (int y = off; y < 256; y += 16)
                    for (int x = off; x < 256; x += 16, color++)
                        for (int i = 0; i < 16; i++) luma.Slice((y + i) * ys + x, 16).Fill((byte)((x + y & 16) != 0 ? color : -color));
                break;
            case 9:
                for (int y = 0; y < 256; y++)
                    for (int x = 0; x < 256; x++)
                    {
                        double d = double.Hypot(x - 128, y - 128), r = d / 20 - (int)(d / 20);
                        bool ring = r < off / 30.0;
                        luma[y * ys + x] = ring ? (byte)255 : (byte)x;
                        luma[y * ys + x + 256] = ring ? (byte)0 : (byte)x;
                    }
                break;
        }
    }

    private static void Dc(Span<byte> d, int stride, int color)
    {
        for (int i = 0; i < 256; i++, color++)
            for (int y = 0; y < 8; y++) d.Slice((i / 16 * 16 + y) * stride + i % 16 * 16, 8).Fill((byte)color);
    }

    private void Basis(Span<byte> d, int stride, int amp, int freq)
    {
        Array.Clear(_block);
        _block[0] = 128 * 8;
        if (amp != 0) _block[freq] = amp;
        for (int i = 0; i < 8; i++)
            for (int j = 0; j < 8; j++)
            {
                double sum = 0;
                for (int k = 0; k < 8; k++) sum += _c[k * 8 + j] * _block[8 * i + k];
                _temp[8 * i + j] = sum;
            }
        for (int j = 0; j < 8; j++)
            for (int i = 0; i < 8; i++)
            {
                double sum = 0;
                for (int k = 0; k < 8; k++) sum += _c[k * 8 + i] * _temp[8 * k + j];
                d[stride * i + j] = (byte)Math.Clamp(Math.Round(sum), 0, 255);
            }
    }
}
