// Port of libavcodec/mss1.c, mss2.c, mss2dsp.c and the initialisation of mss12.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using FFmpeg.Codec.CPort;
using FFmpeg.Codec.Vc1;
using FFmpeg.Util;
using static FFmpeg.Codec.CPort.Lib;

namespace FFmpeg.Codec.Mss;

internal static partial class Mss12
{
    private static int AcGetModelSym(ArithCoder c, Model m) => c.GetModelSym(m);
    private static int AcGetNumber(ArithCoder c, int n) => c.GetNumber(n);

    /// <summary>ff_mss12_decode_init.</summary>
    public static MSS12Context Init(CodecParameters par, int version, SliceContext sc1, SliceContext sc2)
    {
        byte[] x = par.ExtraData;
        if (x.Length < 52 + 256 * 3 || Rb(x, 0) < x.Length) throw FFmpegException.InvalidData("Insufficient extradata size");
        int cw = Math.Max((int)Rb(x, 20), par.Width), ch = Math.Max((int)Rb(x, 24), par.Height);
        if (cw is > 4096 or < 1 || ch is > 4096 or < 1 || par.Width < 1 || par.Height < 1) throw FFmpegException.InvalidData($"invalid frame dimensions {cw}x{ch}");
        if (version != (Rb(x, 4) > 1 ? 1 : 0)) throw FFmpegException.InvalidData("Header version doesn't match codec tag");
        var c = new MSS12Context { Avctx = new() { Width = par.Width, Height = par.Height, CodedWidth = cw, CodedHeight = ch } };
        uint free = Rb(x, 48);
        if (free > 256) throw FFmpegException.InvalidData("Incorrect number of changeable palette entries");
        c.FreeColours = (int)free;
        c.FullModelSyms = 256;
        if (version != 0)
        {
            if (x.Length < 60 + 256 * 3) throw FFmpegException.InvalidData("Insufficient extradata size for v2");
            c.SliceSplit = (int)Rb(x, 52);
            c.FullModelSyms = (int)Rb(x, 56);
            if (c.FullModelSyms is < 2 or > 256) throw FFmpegException.InvalidData("Incorrect number of used colours");
        }
        for (int i = 0; i < 256; i++) c.Pal[i] = 0xFFu << 24 | Rb24(x.AsSpan(52 + version * 8 + i * 3));
        c.MaskStride = Align(par.Width, 16);
        c.Mask = new byte[c.MaskStride * par.Height];
        sc1.C = sc2.C = c;
        SlicecontextInit(sc1, version, c.FullModelSyms);
        if (c.SliceSplit != 0) SlicecontextInit(sc2, version, c.FullModelSyms);
        return c;
    }

    private static uint Rb(byte[] x, int i) => BinaryPrimitives.ReadUInt32BigEndian(x.AsSpan(i));
    public static uint Rb24(ReadOnlySpan<byte> x) => (uint)(x[0] << 16 | x[1] << 8 | x[2]);
}

/// <summary>MS Screen 1.</summary>
internal sealed class Mss1Decoder : Decoder
{
    private readonly SliceContext _sc = new();
    private readonly MSS12Context _c;
    private readonly ArithCoder _ac = new();
    private readonly BitCtx _gb = new();
    private readonly byte[] _pic;

    public Mss1Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        _c = Mss12.Init(Par, 0, _sc, new());
        Par.PixelFormat = PixelFormat.Pal8;
        int w = Par.Width, h = Par.Height;
        _pic = new byte[w * h];
        (_c.PalPic, _c.PalStride) = (new(_pic, w * (h - 1)), -w);
    }

    protected override void Decode(Packet packet)
    {
        var (c, ac) = (_c, _ac);
        int w = Par.Width, h = Par.Height;
        Check(InitGetBits8(_gb, packet.Pointer, packet.Size), "invalid packet");
        ac.Init1(_gb);
        c.Keyframe = 1 - ac.GetBit();
        if (c.Keyframe != 0)
        {
            c.Corrupted = false;
            Mss12.Mss12SlicecontextReset(_sc);
            if (c.FreeColours != 0)
            {
                int n = ac.GetNumber(c.FreeColours + 1), at = 256 - c.FreeColours;
                for (int i = 0; i < n; i++)
                {
                    int r = ac.GetBits(8), g = ac.GetBits(8), b = ac.GetBits(8);
                    c.Pal[at++] = 0xFFu << 24 | (uint)(r << 16) | (uint)(g << 8) | (uint)b;
                }
            }
        }
        else if (c.Corrupted) throw FFmpegException.InvalidData("damaged reference frame");
        c.Corrupted = Mss12.Mss12DecodeRect(_sc, ac, 0, 0, w, h) != 0;
        if (c.Corrupted) throw FFmpegException.InvalidData("damaged MSS1 frame");
        var f = NewFrame();
        f.AllocVideo(PixelFormat.Pal8, w, h, pool: Pictures);
        for (int y = 0; y < h; y++) _pic.AsSpan(y * w, w).CopyTo(f.Data(0).Slice(y * f.Stride(0), w));
        for (int i = 0; i < 256; i++) BinaryPrimitives.WriteUInt32LittleEndian(f.Data(1)[(i * 4)..], c.Pal[i]);
        f.IsKey = c.Keyframe != 0;
        f.PictureType = f.IsKey ? PictureType.I : PictureType.P;
        SetTiming(f, packet);
        Output(f);
    }
}

/// <summary>MS Windows Media Video V9 Screen.</summary>
internal sealed class Mss2Decoder : Decoder
{
    private const int MaxRectangles = 20, Arith2Padding = 2;
    private struct Rect
    {
        public bool Coded;
        public int X, Y, W, H;
    }
    private struct Region
    {
        public int Left, Right, Top, Bottom;
    }

    private readonly SliceContext _sc0 = new(), _sc1 = new();
    private readonly MSS12Context _c;
    private readonly VC1Context _v;
    private readonly ArithCoder _ac = new();
    private readonly BitCtx _gb = new();
    private readonly Rect[] _rects = new Rect[MaxRectangles];
    private readonly byte[] _codeLengths = new byte[270];
    private readonly uint[] _codes = new uint[270];
    private byte[] _pic, _spare;
    private readonly int _stride;
    private int _splitPosition;
    /// <summary>Whether _pic holds a picture, and in which format.</summary>
    private PixelFormat _picFormat = PixelFormat.None;

    public Mss2Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        AllKeyFrames = false;
        Par.ChromaLocation = 1; // set by the embedded WMV9 decoder
        _c = Mss12.Init(Par, 1, _sc0, _sc1);
        int w = Par.Width, h = Par.Height;
        _stride = w * 3 + 3;
        (_pic, _spare) = (new byte[_stride * h], new byte[_stride * h]);
        _c.PalStride = _c.MaskStride;
        (_c.PalPic, _c.LastPalPic) = (new byte[_c.PalStride * h], new byte[_c.PalStride * h]);
        Par.PixelFormat = _c.FreeColours == 127 ? PixelFormat.Rgb555le : PixelFormat.Rgb24;
        // wmv9_init
        _c.Avctx.CodecId = (int)CodecId.Mss2;
        var s = new MpvCtx(_c.Avctx, static _ => { }) { Pictures = Pictures };
        s.Er.Options = Options;
        _v = new VC1Context { S = s, Pq = 0xff, Profile = 1, FrmrtqPostproc = 7, BitrtqPostproc = 31, ResFasttx = 1, Dquant = 1, Vstransform = 1, ResRtmFlag = 1 };
        (_v.Zz8x4, _v.Zz4x8) = (Vc1Tables.Wmv2ScantableA.H(), Vc1Tables.Wmv2ScantableB.H());
        Vc1Dec.Vc1InitTransposedScantables(_v);
        (s.Width, s.Height) = (_c.Avctx.CodedWidth, _c.Avctx.CodedHeight);
        s.Init();
        _v.AllocTables();
        s.LowDelay = 1;
    }

    protected override void ResetState() => _v.S.ReleasePictures();

    protected override void Dispose(bool disposing)
    {
        _v.S.ReleasePictures();
        base.Dispose(disposing);
    }

    private static FFmpegException Bad(string what = "damaged MSS2 frame") => FFmpegException.InvalidData(what);

    /// <summary>decode_555. The picture has 2 bytes per pixel.</summary>
    private static int Decode555(ReadOnlySpan<byte> src, HPtr<byte> dst, int stride, bool key, int w, int h)
    {
        int last = 0, repeat = 0, pos = 0;
        bool prev = false;
        if (!key)
        {
            int x = Next(src) << 4, t = Next(src);
            x |= t >> 4;
            int endX = (t & 15) << 8 | Next(src), y = Next(src) << 4;
            t = Next(src);
            y |= t >> 4;
            int endY = (t & 15) << 8 | Next(src);
            if (endX >= w || endY >= h || x > endX || y > endY) throw Bad();
            dst += x * 2 + stride * y;
            w = endX - x + 1;
            h = endY - y + 1;
            prev = y != 0;
        }
        for (; h > 0; h--, dst += stride, prev = true)
            for (int i = 0; i < w; i++)
            {
                if (repeat-- < 1)
                {
                    int b = Next(src);
                    if (b < 128) last = b << 8 | Next(src);
                    else if (b > 129)
                    {
                        repeat = 0;
                        while (b-- > 130)
                        {
                            if (repeat >= (int.MaxValue >> 8) - 1) throw Bad("repeat overflow");
                            repeat = (repeat << 8) + Next(src) + 1;
                        }
                        if (last == -2)
                        {
                            int skip = Math.Min(repeat, w - i);
                            repeat -= skip;
                            i += skip;
                        }
                    }
                    else last = 127 - b;
                }
                if (i >= w) i = w - 1; // C touches the pixel after the line; it is overwritten later or invisible
                else if (last >= 0) (dst[i * 2], dst[i * 2 + 1]) = ((byte)last, (byte)(last >> 8));
                else if (last == -1 && prev) (dst[i * 2], dst[i * 2 + 1]) = (dst[i * 2 - stride], dst[i * 2 + 1 - stride]);
            }
        return pos;

        int Next(ReadOnlySpan<byte> s) => pos < s.Length ? s[pos++] : 0;
    }

    /// <summary>decode_rle.</summary>
    private void DecodeRle(BitCtx gb, bool key, int split, int slice)
    {
        var c = _c;
        int w = Par.Width, h = Par.Height, last = 0, repeat = 0, alphabet = key ? 269 : 270, k = key ? 1 : 0;
        bool prev = false;
        HPtr<byte> pal = c.PalPic, rgb = c.RgbPic;
        if (!key)
        {
            int x = (int)GetBits(gb, 12), y = (int)GetBits(gb, 12), cw = (int)GetBits(gb, 12) + 1, ch = (int)GetBits(gb, 12) + 1;
            if (x + cw > w || y + ch > h) throw Bad();
            pal += c.PalStride * y + x;
            rgb += c.RgbStride * y + x * 3;
            (w, h) = (cw, ch);
            prev = y != 0;
        }
        else if (slice > 0)
        {
            pal += c.PalStride * split;
            rgb += c.RgbStride * split;
            prev = true;
            h -= split;
        }
        else h = split;

        // read explicit codes
        var lengths = _codeLengths;
        var codes = _codes;
        Array.Clear(lengths);
        int len = 0, read = 0, next = 0, current = 0, remaining;
        do
        {
            for (; current > 0; current--)
            {
                int symbol = (int)GetBits(gb, 8);
                if (symbol >= 204 - k) symbol += 14 - k;
                else if (symbol > 189) symbol = (int)GetBits1(gb) + (symbol << 1) - 190;
                if (symbol >= 270 || lengths[symbol] != 0) throw Bad();
                lengths[symbol] = (byte)len;
                codes[symbol] = (uint)next++;
                read++;
            }
            len++;
            next <<= 1;
            remaining = (1 << len) - next;
            int bits = remaining <= 0 ? 0 : 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)remaining); // av_ceil_log2(remaining + 1)
            current = bits == 0 ? 0 : (int)GetBits(gb, Math.Min(bits, 25));
            if (len > 22 || current > remaining) throw Bad();
        }
        while (current != remaining);

        remaining = alphabet - read;
        int surplus;
        // the minimum length to fit the rest of the alphabet
        while ((surplus = (2 << len) - (next << 1) - remaining) < 0)
        {
            len++;
            next <<= 1;
        }
        for (int i = 0; i < alphabet; i++)
        {
            if (lengths[i] != 0) continue;
            if (surplus-- == 0)
            {
                len++;
                next <<= 1;
            }
            lengths[i] = (byte)len;
            codes[i] = (uint)next++;
        }
        if (next != 1 << len) throw Bad();
        var vlc = Vlc.Create(9, lengths.AsSpan(0, alphabet), codes.AsSpan(0, alphabet));

        for (; h > 0; h--, pal += c.PalStride, rgb += c.RgbStride, prev = true)
            for (int i = 0; i < w; i++)
            {
                if (repeat-- < 1)
                {
                    int b = GetVlc2(gb, vlc, 9, 3);
                    if (b < 0) throw Bad();
                    if (b < 256) last = b;
                    else if (b < 268)
                    {
                        b -= 256;
                        if (b == 11) b = (int)GetBits(gb, 4) + 10;
                        repeat = b == 0 ? 0 : (int)GetBits(gb, b);
                        repeat += (1 << b) - 1;
                        if (last == -2)
                        {
                            int skip = Math.Min(repeat, w - i);
                            repeat -= skip;
                            i += skip;
                        }
                    }
                    else last = 267 - b;
                }
                if (i >= w) i = w - 1;
                else if (last >= 0)
                {
                    pal[i] = (byte)last;
                    uint p = c.Pal[last];
                    (rgb[i * 3], rgb[i * 3 + 1], rgb[i * 3 + 2]) = ((byte)(p >> 16), (byte)(p >> 8), (byte)p);
                }
                else if (last == -1 && prev)
                {
                    pal[i] = pal[i - c.PalStride];
                    (rgb + i * 3).CopyFrom(rgb + (i * 3 - c.RgbStride), 3);
                }
            }
    }

    /// <summary>mss2_blit_wmv9_template. Without a picture the area becomes gray.</summary>
    private void Blit(in Rect r, int maskColor, MpvWorkPic? pic)
    {
        var c = _c;
        for (int y = 0; y < r.H; y++)
        {
            var dst = (c.RgbPic + ((r.Y + y) * c.RgbStride + r.X * 3)).Span(r.W * 3);
            ReadOnlySpan<byte> mask = maskColor < 0 ? default : (c.PalPic + ((r.Y + y) * c.PalStride + r.X)).Span(r.W);
            if (pic is null)
            {
                if (maskColor < 0) dst.Fill(0x80);
                else
                    for (int i = 0; i < mask.Length; i++)
                        if (mask[i] == maskColor) dst.Slice(i * 3, 3).Fill(0x80);
                continue;
            }
            var ys = (pic.Data[0] + y * pic.Linesize[0]).Span(r.W);
            var us = (pic.Data[1] + (y >> 1) * pic.Linesize[1]).Span(r.W + 1 >> 1);
            var vs = (pic.Data[2] + (y >> 1) * pic.Linesize[1]).Span(r.W + 1 >> 1);
            for (int i = 0; i < ys.Length; i++)
            {
                if (maskColor >= 0 && mask[i] != maskColor) continue;
                int l = ys[i], u = us[i >> 1] - 128, v = vs[i >> 1] - 128;
                var d = dst.Slice(i * 3, 3);
                d[0] = ClipUInt8(l + (91881 * v + 32768 >> 16));
                d[1] = ClipUInt8(l + (-22554 * u - 46802 * v + 32768 >> 16));
                d[2] = ClipUInt8(l + (116130 * u + 32768 >> 16));
            }
        }
    }

    /// <summary>upsample_plane_c: doubles the size in place.</summary>
    private static void Upsample(HPtr<byte> plane, int stride, int w, int h)
    {
        if (w == 0 || h == 0) return;
        w += w & 1;
        h += h & 1;
        int j = h - 1;
        (plane + stride * j).CopyFrom(plane + stride * (j >> 1), w);
        while ((j -= 2) > 0)
        {
            HPtr<byte> d1 = plane + stride * (j + 1), d2 = plane + stride * j, s1 = plane + stride * (j + 1 >> 1), s2 = plane + stride * (j >> 1);
            for (int i = w - 1 >> 1; i >= 0; i--)
            {
                int a = s1[i], b = s2[i];
                d1[i] = (byte)(3 * a + b + 2 >> 2);
                d2[i] = (byte)(a + 3 * b + 2 >> 2);
            }
        }
        for (j = h - 1; j >= 0; j--)
        {
            var p = plane + stride * j;
            int i = w - 1;
            p[i] = p[i >> 1];
            while ((i -= 2) > 0)
            {
                int a = p[i >> 1], b = p[i + 1 >> 1];
                p[i] = (byte)(3 * a + b + 1 >> 2);
                p[i + 1] = (byte)(a + 3 * b + 1 >> 2);
            }
        }
    }

    /// <summary>decode_wmv9.</summary>
    private void DecodeWmv9(HPtr<byte> buf, int size, in Rect r, int mask)
    {
        var v = _v;
        var s = v.S;
        s.ReleasePictures();
        Check(InitGetBits8(v.Gb, buf, size), "invalid WMV9 rectangle");
        v.LoopFilter = 1;
        Check(Vc1Dec.Vc1ParseFrameHeader(v, v.Gb), "header error");
        if (s.PictType != MpvConst.AV_PICTURE_TYPE_I) throw Bad("expected I-frame");
        s.FrameStart();
        v.EndMbX = r.W + 15 >> 4;
        s.EndMbY = r.H + 15 >> 4;
        if ((v.Respic & 1) != 0) v.EndMbX = v.EndMbX + 1 >> 1;
        if ((v.Respic & 2) != 0) s.EndMbY = s.EndMbY + 1 >> 1;
        Vc1Dec.Vc1DecodeBlocks(v);
        if (v.EndMbX == s.MbWidth && s.EndMbY == s.MbHeight) s.Er.FrameEnd();
        if (v.Respic == 3)
        {
            Upsample(s.CurPic.Data[0], s.CurPic.Linesize[0], r.W, r.H);
            Upsample(s.CurPic.Data[1], s.CurPic.Linesize[1], r.W + 1 >> 1, r.H + 1 >> 1);
            Upsample(s.CurPic.Data[2], s.CurPic.Linesize[2], r.W + 1 >> 1, r.H + 1 >> 1);
        }
        Blit(r, mask, s.CurPic);
    }

    /// <summary>calc_draw_region, one direction.</summary>
    private static void Cut(ref int left, ref int right, int top, int bottom, int rLeft, int rRight, int rTop, int rBottom)
    {
        if (rTop > top || rBottom < bottom) return;
        if (rLeft <= left && rRight >= left) left = Math.Min(rRight, right);
        if (rRight < right) return;
        if (rLeft < left) right = left;
        else if (rLeft < right) right = rLeft;
    }

    protected override void Decode(Packet packet)
    {
        var (c, gb, ac) = (_c, _gb, _ac);
        int w = Par.Width, h = Par.Height, size = packet.Size, used = 0, mask = -1;
        HPtr<byte> buf = packet.Pointer;
        Check(InitGetBits8(gb, buf, size), "invalid packet");
        bool key = GetBits1(gb) != 0;
        if (key) SkipBits(gb, 7);
        bool wmv9 = GetBits1(gb) != 0, mv = !key && GetBits1(gb) != 0, rle = GetBits1(gb) != 0, is555 = rle && GetBits1(gb) != 0, implicitRect = false;
        if (c.SliceSplit > 0) _splitPosition = c.SliceSplit;
        else if (c.SliceSplit < 0)
        {
            if (GetBits1(gb) != 0) _splitPosition = GetBits1(gb) == 0 ? (int)GetBits(gb, 8) << 4 : (int)GetBits(gb, GetBits1(gb) != 0 ? 16 : 12);
            else if (key) _splitPosition = h / 2;
        }
        else _splitPosition = h;
        if (c.SliceSplit != 0 && (_splitPosition < (is555 ? 0 : 1) || _splitPosition > h - 1)) throw Bad();
        Skip(GetBitsCount(gb) + 7 >> 3);
        if (is555 && (wmv9 || mv || c.SliceSplit != 0 && _splitPosition != 0)) throw Bad();

        var format = Par.PixelFormat = is555 ? PixelFormat.Rgb555le : PixelFormat.Rgb24;
        if (_picFormat != format) _picFormat = PixelFormat.None;

        if (wmv9)
        {
            ac.Init2(buf, size + Arith2Padding);
            implicitRect = ac.GetBit() == 0;
            while (ac.GetBit() != 0)
            {
                if (used == MaxRectangles) throw Bad();
                ref var r = ref _rects[used];
                int from = used == 0 ? 0 : _rects[used - 1].X;
                r.X = ac.GetNumber(w - from) + from;
                r.Y = ac.GetNumber(h);
                r.W = ac.GetNumber(w - r.X) + 1;
                r.H = ac.GetNumber(h - r.Y) + 1;
                if ((uint)r.X >= (uint)w || (uint)r.Y >= (uint)h || r.W < 1 || r.X + r.W > w || r.H < 1 || r.Y + r.H > h) throw Bad();
                used++;
            }
            if (implicitRect && used != 0) throw Bad("implicit_rect && used_rects > 0");
            if (implicitRect)
            {
                _rects[0] = new() { W = w, H = h };
                used = 1;
            }
            for (int i = 0; i < used; i++)
            {
                if (!implicitRect && ac.GetBit() != 0) throw Bad("Unexpected grandchildren");
                if (i == 0)
                {
                    mask = ac.GetBit() - 1;
                    if (mask == 0) mask = ac.GetNumber(256);
                }
                _rects[i].Coded = ac.GetNumber(2) != 0;
            }
            Skip(ac.ConsumedBytes);
        }

        c.MvX = c.MvY = 0;
        if (key && !is555)
        {
            if (c.FreeColours != 0)
            {
                int n = buf[0];
                if (n > c.FreeColours || size - 1 < 2 + n * 3 - 1) throw Bad();
                for (int i = 0; i < n; i++) c.Pal[256 - c.FreeColours + i] = Mss12.Rb24((buf + (1 + 3 * i)).Span(3));
                buf += 1 + n * 3;
                size -= 1 + n * 3;
            }
        }
        else if (mv)
        {
            Skip(4);
            c.MvX = (buf[-4] << 8 | buf[-3]) - w;
            c.MvY = (buf[-2] << 8 | buf[-1]) - h;
        }

        bool other = c.MvX < 0 || c.MvY < 0;
        byte[] target = _pic;
        c.RgbStride = -_stride;
        c.LastRgbPic = default;
        if (other)
        {
            (c.PalPic, c.LastPalPic) = (c.LastPalPic, c.PalPic);
            if (_picFormat == PixelFormat.None) throw Bad("Missing keyframe");
            target = _spare;
            c.LastRgbPic = new(_pic, _stride * (h - 1));
        }
        else _picFormat = format;
        c.RgbPic = new(target, _stride * (h - 1));

        if (is555) size -= Decode555(buf.Span(size), c.RgbPic, c.RgbStride, key, w, h);
        else
        {
            if (key)
            {
                c.Corrupted = false;
                Mss12.Mss12SlicecontextReset(_sc0);
                if (c.SliceSplit != 0) Mss12.Mss12SlicecontextReset(_sc1);
            }
            if (rle)
            {
                Check(InitGetBits8(gb, buf, size), "invalid packet");
                DecodeRle(gb, key, _splitPosition, 0);
                AlignGetBits(gb);
                if (c.SliceSplit != 0) DecodeRle(gb, key, _splitPosition, 1);
                AlignGetBits(gb);
                buf += GetBitsCount(gb) >> 3;
                size -= GetBitsCount(gb) >> 3;
            }
            else if (!implicitRect || mask != -1)
            {
                if (c.Corrupted) throw Bad("damaged reference frame");
                ac.Init2(buf, size + Arith2Padding);
                c.Keyframe = key ? 1 : 0;
                var d = new Region { Right = w, Bottom = h };
                if (mask == -1)
                    foreach (ref var r in _rects.AsSpan(0, used))
                    {
                        Cut(ref d.Left, ref d.Right, d.Top, d.Bottom, r.X, r.X + r.W, r.Y, r.Y + r.H);
                        Cut(ref d.Top, ref d.Bottom, d.Left, d.Right, r.Y, r.Y + r.H, r.X, r.X + r.W);
                    }
                if (d.Left >= w || d.Right > w || d.Top >= h || d.Bottom > h) throw Bad();
                bool split = c.SliceSplit != 0 && d.Bottom - d.Top >= 10;
                if (split)
                {
                    if (d.Top != 0 || d.Bottom != h) _splitPosition = d.Top + _splitPosition * (d.Bottom - d.Top) / h;
                    _splitPosition = Math.Clamp(_splitPosition, d.Top + 1, d.Bottom - 1);
                }
                DecodeRect(_sc0, split ? 0 : d.Left, d.Top, split ? w : d.Right - d.Left, (split ? _splitPosition : d.Bottom) - d.Top);
                buf += ac.ConsumedBytes;
                size -= ac.ConsumedBytes;
                if (split)
                {
                    if (size < 1) throw Bad();
                    ac.Init2(buf, size + Arith2Padding);
                    DecodeRect(_sc1, 0, _splitPosition, w, d.Bottom - _splitPosition);
                    buf += ac.ConsumedBytes;
                    size -= ac.ConsumedBytes;
                }
            }
            else c.PalPic.Span(c.PalStride * h).Clear();
        }

        if (wmv9)
            for (int i = 0; i < used; i++)
            {
                if (!_rects[i].Coded)
                {
                    Blit(_rects[i], mask, null);
                    continue;
                }
                int n = size < 4 ? 0 : buf[0] | buf[1] << 8 | buf[2] << 16;
                if (n == 0) throw Bad();
                DecodeWmv9(buf + 3, size - 3, _rects[i], mask);
                n = Math.Min(n + 3, size);
                buf += n;
                size -= n;
            }
        if (other) (_pic, _spare) = (_spare, _pic);

        var f = NewFrame();
        f.AllocVideo(format, w, h, pool: Pictures);
        int row = is555 ? w * 2 : w * 3;
        for (int y = 0; y < h; y++) target.AsSpan(y * _stride, row).CopyTo(f.Data(0)[(y * f.Stride(0))..]);
        f.IsKey = key;
        f.PictureType = key ? PictureType.I : PictureType.P;
        f.ChromaLocation = Par.ChromaLocation;
        SetTiming(f, packet);
        Output(f);

        void Skip(int n)
        {
            if (size - n < 1) throw Bad();
            buf += n;
            size -= n;
        }
    }

    private void DecodeRect(SliceContext sc, int x, int y, int w, int h)
    {
        _c.Corrupted = Mss12.Mss12DecodeRect(sc, _ac, x, y, w, h) != 0;
        if (_c.Corrupted) throw Bad();
    }
}
