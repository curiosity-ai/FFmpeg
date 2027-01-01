// Port of libavfilter/vf_blackframe.c, vf_cropdetect.c, vf_find_rect.c and vf_cover_rect.c (GPL-2.0-or-later).
using SharpFF.SwScale;
using SharpFF.Util;
using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using static SharpFF.Util.PixelFormat;

namespace SharpFF.Filter;

public sealed class BlackFrameFilter : VideoFilter
{
    private int _amount, _threshold;
    private uint _frame, _lastKey;
    protected internal override void Init() => (_amount, _threshold) = (Options.I("amount"), Options.I("threshold"));

    protected override void OnFrame(int pad, Frame f)
    {
        long n = 0;
        if (_threshold > 0) for (int y = 0; y < f.Height; y++) n += BlackDetectFilter.Count(f.Row(0, y, f.Width), _threshold - 1, false);
        if (f.IsKey) _lastKey = _frame;
        uint black = (uint)n * 100u / (uint)(In.Width * In.Height);
        if ((int)black >= _amount)
        {
            if (WantInfo) Info(Inv($"frame:{_frame} pblack:{black} pts:{f.Pts} t:{(f.Pts == FFConst.NoPts ? -1 : f.Pts * In.TimeBase.ToDouble()):F6} type:{TypeChar(f.PictureType)} last_keyframe:{_lastKey}"));
            Meta(f, "lavfi.blackframe.pblack", black);
        }
        _frame++;
        Send(0, f);
    }
}

public sealed class CropDetectFilter : VideoFilter
{
    private int _x1, _y1, _x2, _y2, _round, _reset, _frame, _outliers, _mode, _window, _motion, _bpp, _low, _high;
    private float _limit, _scaled;
    private byte[] _blur = [], _tmp = [];
    private ushort[] _gradients = [];
    private sbyte[] _dir = [];
    private int[][] _boxes = [];
    private int[] _sorted = [];

    protected internal override void Init()
    {
        _limit = Options.F("limit");
        (_round, _reset, _outliers, _mode) = (Options.I("round"), Options.I("reset"), Options.I("max_outliers"), Options.I("mode"));
        _frame = -Options.I("skip");
        _low = (byte)(Options.F("low") * 255.0 + .5);
        _high = (byte)(Options.F("high") * 255.0 + .5);
        _motion = Options.I("mv_threshold");
    }

    private void Scale() => _scaled = _limit < 1.0 ? _limit * ((1 << Depth) - 1) : _limit;

    protected override void OnOptionsChanged()
    {
        float limit = Options.F("limit");
        if (limit == _limit) return;
        _limit = limit;
        Scale();
        _frame = _reset;
    }

    private void ResetBox() => (_x1, _y1, _x2, _y2) = (In.Width - 1, In.Height - 1, 0, 0);

    protected internal override void ConfigureInput(Link l)
    {
        _bpp = l.Desc.Comp[0].Step;
        Scale();
        ResetBox();
        _window = Math.Max(_reset, 15);
        if (_mode != 1) return;
        int n = l.Width * l.Height;
        (_blur, _tmp, _gradients, _dir) = (new byte[n * _bpp], new byte[n], new ushort[n], new sbyte[n]);
        _boxes = [new int[_window], new int[_window], new int[_window], new int[_window]];
    }

    /// <summary>checkline: average of a row or column.</summary>
    private int Line(Frame f, int at, bool row)
    {
        int total = 0, len = row ? f.Width : f.Height;
        if (row)
        {
            var r = f.Row(0, at, f.Width * _bpp);
            switch (_bpp)
            {
                case 1: foreach (byte b in r) total += b; break;
                case 2: for (int x = 0; x < len; x++) total += U16.Get(r, x); break;
                default: for (int x = 0; x < r.Length; x += _bpp) total += r[x] + r[x + 1] + r[x + 2]; break;
            }
        }
        else
            for (int y = 0; y < len; y++)
            {
                var r = f.Row(0, y, f.Width * _bpp)[(at * _bpp)..];
                total += _bpp == 1 ? r[0] : _bpp == 2 ? U16.Get(r, 0) : r[0] + r[1] + r[2];
            }
        return total / (_bpp >= 3 ? len * 3 : len);
    }

    private void Find(ref int dst, Frame f, int from, int limit, int inc, bool row, int threshold)
    {
        int outliers = 0, last = from;
        for (int y = from; inc > 0 ? y < limit : y > limit; y += inc)
        {
            if (Line(f, y, row) <= threshold) { last = y + inc; continue; }
            if (++outliers <= _outliers) continue;
            dst = last;
            break;
        }
    }

    private bool Empty(int offset, int step, int len)
    {
        for (; len > 0; len--, offset += step) if (_tmp[offset] != 0) return false;
        return true;
    }

    private void FindEdge(ref int dst, int end, int inc, int origin, int step0, int step1, int len)
    {
        int last = dst, y = dst;
        for (; inc < 0 ? y >= 0 : y < end; y += inc)
            if (Empty(origin + step0 * y, step1, len))
            {
                if (last + inc == y) { dst = y; break; }
                last = y;
            }
        if (!(inc < 0 ? y >= 0 : y < end)) dst = y - inc;
    }

    private void MotionBox(Frame f)
    {
        int w = In.Width, h = In.Height;
        (_x1, _y1, _x2, _y2) = (0, 0, w - 1, h - 1);
        if (f.SideData?.Find(static s => s.Type == MotionVector.SideDataType) is not { } sd) { Log.Warn($"[{Instance} @ 0x0] Cannot detect: no motion vectors available"); return; }
        if (_bpp == 2)
        {
            Edges.Blur<U16>(w, h, _blur, f, 0);
            Edges.Sobel<U16>(w, h, _gradients, _dir, _blur);
        }
        else
        {
            Edges.Blur<U8>(w, h, _blur, f, 0, _bpp);
            Edges.Sobel<U8>(w, h, _gradients, _dir, _blur, _bpp);
        }
        Array.Clear(_tmp);
        Edges.NonMaximumSuppression(w, h, _tmp, _dir, _gradients);
        Edges.DoubleThreshold(_low, _high, w, h, _tmp, w, _tmp);
        ResetBox();
        foreach (var m in MotionVector.Read(sd.Data))
        {
            int mx = m.DstX - m.SrcX, my = m.DstY - m.SrcY;
            if (m.DstX < 0 || m.DstX >= w || m.DstY < 0 || m.DstY >= h || m.SrcX < 0 || m.SrcX >= w || m.SrcY < 0 || m.SrcY >= h || mx * mx + my * my < _motion * _motion) continue;
            (_x1, _y1, _x2, _y2) = (Math.Min(_x1, m.DstX), Math.Min(_y1, m.DstY), Math.Max(_x2, m.DstX), Math.Max(_y2, m.DstY));
        }
        if (_x1 > _x2) (_x1, _x2) = (_x2, _x1);
        if (_y1 > _y2) (_y1, _y2) = (_y2, _y1);
        int sw = _x2 - _x1, sh = _y2 - _y1, rows = _x1, cols = _y1 * w;
        FindEdge(ref _y1, h, -1, rows, w, 1, sw);
        FindEdge(ref _y2, h, 1, rows, w, 1, sw);
        FindEdge(ref _x1, w, -1, cols, 1, w, sh);
        FindEdge(ref _x2, w, 1, cols, 1, w, sh);
        int at = (_frame - 1) % _window;
        (_boxes[0][at], _boxes[1][at], _boxes[2][at], _boxes[3][at]) = (_x1, _x2, _y1, _y2);
        int n = Math.Min(_frame, _window);
        // sorted in place: later entries overwrite positions of the sorted history, as in C
        foreach (var b in _boxes) Array.Sort(b, 0, n);
        (_x1, _x2, _y1, _y2) = (_boxes[0][n / 2], _boxes[1][n / 2], _boxes[2][n / 2], _boxes[3][n / 2]);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (++_frame > 0)
        {
            if (_reset > 0 && _frame > _reset)
            {
                ResetBox();
                _frame = 1;
            }
            int limit = (int)Math.Round(_scaled, MidpointRounding.ToEven);
            if (_mode == 0)
            {
                Find(ref _y1, f, 0, _y1, 1, true, limit);
                Find(ref _y2, f, f.Height - 1, Math.Max(_y2, _y1), -1, true, limit);
                Find(ref _x1, f, 0, _x1, 1, false, limit);
                Find(ref _x2, f, f.Width - 1, Math.Max(_x2, _x1), -1, false, limit);
            }
            else MotionBox(f);
            int x = _x1 + 1 & ~1, y = _y1 + 1 & ~1, w = _x2 - x + 1, h = _y2 - y + 1;
            if (_round <= 1) _round = 16;
            if (_round % 2 != 0) _round *= 2;
            int s = w % _round;
            w -= s;
            x += s / 2 + 1 & ~1;
            s = h % _round;
            h -= s;
            y += s / 2 + 1 & ~1;
            Meta(f, "lavfi.cropdetect.x1", _x1);
            Meta(f, "lavfi.cropdetect.x2", _x2);
            Meta(f, "lavfi.cropdetect.y1", _y1);
            Meta(f, "lavfi.cropdetect.y2", _y2);
            Meta(f, "lavfi.cropdetect.w", w);
            Meta(f, "lavfi.cropdetect.h", h);
            Meta(f, "lavfi.cropdetect.x", x);
            Meta(f, "lavfi.cropdetect.y", y);
            Meta(f, "lavfi.cropdetect.limit", CFloat(_limit));
            if (WantInfo)
                Info(Inv($"x1:{_x1} x2:{_x2} y1:{_y1} y2:{_y2} w:{w} h:{h} x:{x} y:{y} pts:{f.Pts} t:{(f.Pts == FFConst.NoPts ? -1 : f.Pts * In.TimeBase.ToDouble()):F6} limit:{_limit:F6} crop={w}:{h}:{x}:{y}"));
        }
        Send(0, f);
    }
}

public sealed class FindRectFilter : VideoFilter
{
    private sealed class Map(int w, int h)
    {
        public readonly int Width = w, Height = h;
        public readonly byte[] Data = new byte[w * h];
        public ReadOnlySpan<byte> Row(int x, int y, int n) => Data.AsSpan(y * Width + x, n);
    }

    private readonly Map[] _needle = new Map[5], _hay = new Map[5];
    private int _maps, _lastX, _lastY;

    protected internal override void Init()
    {
        if (Options.Str("object") is not { Length: > 0 } file) throw Invalid("object filename not set");
        _maps = Options.I("mipmaps");
        using var f = FilterGraph.LoadImage(file);
        if (f.PixelFormat != PixelFormat.Gray) throw Invalid("object image is not a grayscale image");
        _needle[0] = new(f.Width, f.Height);
        Copy(f, _needle[0]);
        for (int i = 1; i < _maps; i++) Down(_needle[i - 1], _needle[i] = Half(_needle[i - 1]));
    }

    private static Map Half(Map m) => new((m.Width + 1) / 2, (m.Height + 1) / 2);

    private static void Copy(Frame f, Map m)
    {
        for (int y = 0; y < m.Height; y++) f.Row(0, y, m.Width).CopyTo(m.Data.AsSpan(y * m.Width));
    }

    protected internal override void ConfigureInput(Link l)
    {
        _hay[0] = new(l.Width, l.Height);
        for (int i = 1; i < _maps; i++) _hay[i] = Half(_hay[i - 1]);
    }

    private static void Down(Map s, Map d)
    {
        int w2 = s.Width / 2, h2 = s.Height / 2;
        for (int y = 0; y < d.Height; y++)
        {
            ReadOnlySpan<byte> a = s.Row(0, 2 * y, s.Width), b = y < h2 ? s.Row(0, 2 * y + 1, s.Width) : a;
            var t = d.Data.AsSpan(y * d.Width, d.Width);
            int x = 0;
            if (y < h2) for (; x < w2; x++) t[x] = (byte)((a[2 * x] + a[2 * x + 1] + b[2 * x] + b[2 * x + 1] + 2) >> 2);
            for (; x < t.Length; x++) t[x] = (byte)((a[2 * x] + a[Math.Min(2 * x + 1, w2)] + b[2 * x] + b[Math.Min(2 * x + 1, w2)] + 2) >> 2);
        }
    }

    private static float Compare(Map hay, Map obj, int ox, int oy)
    {
        int o = 0, h = 0, w = obj.Width, n = w * obj.Height;
        long oo = 0, hh = 0, oh = 0;
        for (int y = 0; y < obj.Height; y++)
        {
            ReadOnlySpan<byte> a = obj.Row(0, y, w), b = hay.Row(ox, oy + y, w);
            int x = 0;
            Vector256<int> so = default, sh = default, soo = default, shh = default, soh = default;
            var one = Vector256.Create((short)1);
            for (; x <= w - 16; x += 16)
            {
                Vector256<short> u = Wide(a, x), v = Wide(b, x);
                so += Pix.MulAdd(u, one);
                sh += Pix.MulAdd(v, one);
                soo += Pix.MulAdd(u, u);
                shh += Pix.MulAdd(v, v);
                soh += Pix.MulAdd(u, v);
            }
            o += Vector256.Sum(so);
            h += Vector256.Sum(sh);
            oo += Total(soo);
            hh += Total(shh);
            oh += Total(soh);
            for (; x < w; x++)
            {
                int u = a[x], v = b[x];
                o += u;
                h += v;
                oo += u * u;
                hh += v * v;
                oh += u * v;
            }
        }
        long os = n * oo - o * (long)o, hs = n * hh - h * (long)h;
        if (os == 0 || hs == 0) return 1;
        float c = (float)((n * oh - o * (long)h) / (Math.Sqrt(os) * Math.Sqrt(hs)));
        return (float)(1 - Math.Abs((double)c));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Wide(ReadOnlySpan<byte> s, int x)
    {
        var (l, h) = Vector128.Widen(Vector128.Create(s.Slice(x, 16)));
        return Vector256.Create(l, h).AsInt16();
    }

    private static long Total(Vector256<int> v)
    {
        var (l, h) = Vector256.Widen(v.AsUInt32());
        return (long)Vector256.Sum(l + h);
    }

    private float Search(int pass, int last, int x0, int x1, int y0, int y1, ref int bx, ref int by, float best)
    {
        if (pass < last)
        {
            int sx = 0, sy = 0;
            Search(pass + 1, last, x0 >> 1, (x1 + 1) >> 1, y0 >> 1, (y1 + 1) >> 1, ref sx, ref sy, 2);
            (x0, x1, y0, y1) = (Math.Max(x0, 2 * sx - 4), Math.Min(x1, 2 * sx + 4), Math.Max(y0, 2 * sy - 4), Math.Min(y1, 2 * sy + 4));
        }
        Map h = _hay[pass], n = _needle[pass];
        // positions outside a scaled picture are not readable
        (x1, y1) = (Math.Min(x1, h.Width - n.Width), Math.Min(y1, h.Height - n.Height));
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                float s = Compare(h, n, x, y);
                if (s < best) (best, bx, by) = (s, x, y);
            }
        return best;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var n = _needle[0];
        int x0 = Options.I("xmin"), y0 = Options.I("ymin"), x1 = Math.Min(Options.I("xmax"), In.Width - n.Width), y1 = Math.Min(Options.I("ymax"), In.Height - n.Height), bx = 0, by = 0;
        if (x0 > x1 || y0 > y1) Log.Warn($"[{Instance} @ 0x0] x/y min/max are invalid for the current frame");
        Copy(f, _hay[0]);
        for (int i = 1; i < _maps; i++) Down(_hay[i - 1], _hay[i]);
        float best = Search(0, 0, Math.Max(x0, _lastX - 8), Math.Min(x1, _lastX + 8), Math.Max(y0, _lastY - 8), Math.Min(y1, _lastY + 8), ref bx, ref by, 2);
        best = Search(0, _maps - 1, x0, x1, y0, y1, ref bx, ref by, best);
        if (best > (float)Options.D("threshold"))
        {
            if (Options.B("discard")) Graph.Recycle(f);
            else Send(0, f);
            return;
        }
        if (WantInfo) Info(Inv($"Found at n={In.FrameCount} pts_time={CFloat(Seconds(f.Pts, In.TimeBase))} x={bx} y={by} with score={CFloat(best)}"));
        (_lastX, _lastY) = (bx, by);
        Meta(f, "lavfi.rect.w", n.Width);
        Meta(f, "lavfi.rect.h", n.Height);
        Meta(f, "lavfi.rect.x", bx);
        Meta(f, "lavfi.rect.y", by);
        Meta(f, "lavfi.rect.score", CFloat(best));
        Send(0, f);
    }
}

public sealed class CoverRectFilter : VideoFilter
{
    private Frame? _cover;

    protected internal override void Init()
    {
        if (Options.I("mode") != 0) return;
        if (Options.Str("cover") is not { Length: > 0 } file) throw Invalid("cover filename not set");
        _cover = FilterGraph.LoadImage(file);
        if (_cover.PixelFormat is not (PixelFormat.Yuv420p or PixelFormat.Yuvj420p)) throw Invalid("cover image is not a YUV420 image");
    }

    /// <summary>strtol that has to read the whole value; an empty value is 0.</summary>
    private static bool Get(Frame f, string key, out int v)
    {
        v = -1;
        if (f.Metadata is not { } m || !m.TryGetValue(key, out var s)) return false;
        v = 0;
        if (s.Length == 0) return true;
        int i = 0;
        while (i < s.Length && s[i] is ' ' or (>= '\t' and <= '\r')) i++;
        bool minus = i < s.Length && s[i] == '-';
        if (i < s.Length && s[i] is '-' or '+') i++;
        if (i == s.Length) return false;
        UInt128 u = 0, top = minus ? 1UL << 63 : long.MaxValue;
        for (; i < s.Length; i++)
        {
            if (!char.IsAsciiDigit(s[i])) return false;
            u = UInt128.Min(u * 10 + (uint)(s[i] - '0'), top);
        }
        v = (int)(minus ? -(long)u : (long)u);
        return true;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (!Get(f, "lavfi.rect.x", out int x) | !Get(f, "lavfi.rect.y", out int y) | !Get(f, "lavfi.rect.w", out int w) | !Get(f, "lavfi.rect.h", out int h)) { Send(0, f); return; }
        if (x < 0) (w, x) = (w + x, 0);
        if (y < 0) (h, y) = (h + y, 0);
        w = Math.Min(w, f.Width - x);
        h = Math.Min(h, f.Height - y);
        if (w > f.Width || h > f.Height || w <= 0 || h <= 0) throw Invalid("the rectangle is outside the picture");
        if (_cover != null && (w != _cover.Width || h != _cover.Height)) throw Invalid("the cover image has another size than the rectangle");
        MakeWritable(f);
        for (int p = 0; p < 3; p++)
        {
            int s = p > 0 ? 1 : 0, cw = MathUtil.CeilRShift(w, s), ch = MathUtil.CeilRShift(h, s), ox = x >> s, oy = y >> s;
            if (_cover != null) for (int j = 0; j < ch; j++) _cover.Row(p, j, cw).CopyTo(f.Row(p, oy + j, ox + cw)[ox..]);
            else Blur(f, p, ox, oy, cw, ch, MathUtil.CeilRShift(f.Width, s), MathUtil.CeilRShift(f.Height, s));
        }
        Send(0, f);
    }

    private static void Blur(Frame f, int p, int ox, int oy, int w, int h, int iw, int ih)
    {
        ReadOnlySpan<byte> above = oy > 0 ? f.Row(p, oy - 1, ox + w)[ox..] : default, below = oy + h < ih ? f.Row(p, oy + h, ox + w)[ox..] : default;
        for (int y = 0; y < h; y++)
        {
            var r = f.Row(p, oy + y, iw);
            for (int x = 0; x < w; x++)
            {
                int c = 0, s = 0, k;
                if (ox > 0) { k = 65536 / (x + 1); s += r[ox - 1] * k; c += k; }
                if (oy > 0) { k = 65536 / (y + 1); s += above[x] * k; c += k; }
                if (ox + w < iw) { k = 65536 / (w - x); s += r[ox + w] * k; c += k; }
                if (oy + h < ih) { k = 65536 / (h - y); s += below[x] * k; c += k; }
                r[ox + x] = (byte)(c != 0 ? (s + (c >> 1)) / c : 0);
            }
        }
    }

    public override void Dispose() => _cover?.Dispose();
}
