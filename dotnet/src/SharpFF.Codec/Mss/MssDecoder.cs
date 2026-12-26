// Port of libavcodec/mss1.c, mss2.c and the initialisation of mss12.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.CPort;
using SharpFF.Codec.Vc1;
using SharpFF.Util;
using static SharpFF.Codec.CPort.Lib;

namespace SharpFF.Codec.Mss;

/// <summary>ff_mss12_decode_init: the header that both versions have.</summary>
internal static class MssHeader
{
    public static MssPicture Read(CodecParameters par, int version, out int colors)
    {
        byte[] x = par.ExtraData;
        if (x.Length < 52 + 256 * 3 || Number(x, 0) < x.Length) throw SharpFFException.InvalidData("Insufficient extradata size");
        int cw = Math.Max((int)Number(x, 20), par.Width), ch = Math.Max((int)Number(x, 24), par.Height);
        if (cw is > 4096 or < 1 || ch is > 4096 or < 1 || par.Width < 1 || par.Height < 1) throw SharpFFException.InvalidData($"invalid frame dimensions {cw}x{ch}");
        if (version != (Number(x, 4) > 1 ? 1 : 0)) throw SharpFFException.InvalidData("Header version doesn't match codec tag");
        uint free = Number(x, 48);
        if (free > 256) throw SharpFFException.InvalidData("Incorrect number of changeable palette entries");
        var c = new MssPicture(par.Width, par.Height) { FreeColors = (int)free };
        colors = 256;
        if (version != 0)
        {
            if (x.Length < 60 + 256 * 3) throw SharpFFException.InvalidData("Insufficient extradata size for v2");
            c.SliceSplit = (int)Number(x, 52);
            colors = (int)Number(x, 56);
            if (colors is < 2 or > 256) throw SharpFFException.InvalidData("Incorrect number of used colours");
        }
        for (int i = 0; i < 256; i++) c.Palette[i] = 0xFFu << 24 | Color(x.AsSpan(52 + version * 8 + i * 3));
        int stride = Align(par.Width, 16);
        c.Mask = new(new byte[stride * par.Height], 0, stride);
        return c;
    }

    private static uint Number(byte[] x, int i) => BinaryPrimitives.ReadUInt32BigEndian(x.AsSpan(i));
    public static uint Color(ReadOnlySpan<byte> x) => (uint)(x[0] << 16 | x[1] << 8 | x[2]);
}

/// <summary>MS Screen 1.</summary>
internal sealed class Mss1Decoder : Decoder
{
    private readonly MssPicture _c;
    private readonly RegionDecoder _regions;
    private readonly ArithCoder _ac = new();

    public Mss1Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        _c = MssHeader.Read(Par, 0, out int colors);
        _regions = new(_c, 0, colors);
        Par.PixelFormat = PixelFormat.Pal8;
        _c.Indices = new(new byte[Par.Width * Par.Height], Par.Width * (Par.Height - 1), -Par.Width);
    }

    protected override void Decode(Packet packet)
    {
        var (c, ac) = (_c, _ac);
        int w = Par.Width, h = Par.Height;
        if (packet.Size == 0) return;
        ac.StartBits(packet.Pointer.A!, packet.Pointer.O, packet.Size);
        c.IsKey = !ac.ReadBit();
        if (c.IsKey)
        {
            c.IsDamaged = false;
            _regions.Reset();
            if (c.FreeColors != 0)
            {
                int n = ac.ReadNumber(c.FreeColors + 1), at = 256 - c.FreeColors;
                for (int i = 0; i < n; i++)
                {
                    int r = ac.ReadByte(), g = ac.ReadByte(), b = ac.ReadByte();
                    c.Palette[at++] = 0xFFu << 24 | (uint)(r << 16) | (uint)(g << 8) | (uint)b;
                }
            }
        }
        else if (c.IsDamaged) throw SharpFFException.InvalidData("damaged reference frame");
        c.IsDamaged = !_regions.Decode(ac, 0, 0, w, h);
        if (c.IsDamaged) throw SharpFFException.InvalidData("damaged MSS1 frame");
        var f = NewFrame();
        f.AllocVideo(PixelFormat.Pal8, w, h, pool: Pictures);
        for (int y = 0; y < h; y++) c.Indices.Line(0, h - 1 - y, w).CopyTo(f.Data(0).Slice(y * f.Stride(0), w));
        for (int i = 0; i < 256; i++) BinaryPrimitives.WriteUInt32LittleEndian(f.Data(1)[(i * 4)..], c.Palette[i]);
        f.IsKey = c.IsKey;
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

    private readonly MssPicture _c;
    /// <summary>The first slice and the second one, if there can be one.</summary>
    private readonly RegionDecoder _slice0;
    private readonly RegionDecoder? _slice1;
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
        _c = MssHeader.Read(Par, 1, out int colors);
        _slice0 = new(_c, 1, colors);
        if (_c.SliceSplit != 0) _slice1 = new(_c, 1, colors);
        int w = Par.Width, h = Par.Height;
        _stride = w * 3 + 3;
        (_pic, _spare) = (new byte[_stride * h], new byte[_stride * h]);
        int stride = _c.Mask.Stride;
        (_c.Indices, _c.LastIndices) = (new(new byte[stride * h], 0, stride), new(new byte[stride * h], 0, stride));
        Par.PixelFormat = _c.FreeColors == 127 ? PixelFormat.Rgb555le : PixelFormat.Rgb24;
        // wmv9_init
        var avctx = new AvCtx
        {
            CodecId = (int)CodecId.Mss2, Width = w, Height = h,
            CodedWidth = Math.Max(BinaryPrimitives.ReadInt32BigEndian(Par.ExtraData.AsSpan(20)), w), CodedHeight = Math.Max(BinaryPrimitives.ReadInt32BigEndian(Par.ExtraData.AsSpan(24)), h),
        };
        var s = new MpvCtx(avctx, static _ => { }) { Pictures = Pictures };
        s.Er.Options = Options;
        _v = new VC1Context { S = s, Pq = 0xff, Profile = 1, FrmrtqPostproc = 7, BitrtqPostproc = 31, ResFasttx = 1, Dquant = 1, Vstransform = 1, ResRtmFlag = 1 };
        (_v.Zz8x4, _v.Zz4x8) = (Vc1Tables.Wmv2ScantableA.H(), Vc1Tables.Wmv2ScantableB.H());
        Vc1Dec.Vc1InitTransposedScantables(_v);
        (s.Width, s.Height) = (avctx.CodedWidth, avctx.CodedHeight);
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

    private static SharpFFException Bad(string what = "damaged MSS2 frame") => SharpFFException.InvalidData(what);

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
        int left = 0, top = 0;
        if (!key)
        {
            int x = (int)GetBits(gb, 12), y = (int)GetBits(gb, 12), cw = (int)GetBits(gb, 12) + 1, ch = (int)GetBits(gb, 12) + 1;
            if (x + cw > w || y + ch > h) throw Bad();
            (left, top) = (x, y);
            (w, h) = (cw, ch);
            prev = y != 0;
        }
        else if (slice > 0)
        {
            top = split;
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

        for (; h > 0; h--, top++, prev = true)
        {
            Span<byte> pal = c.Indices.Line(left, top, w), rgb = c.Rgb.Line(3 * left, top, 3 * w);
            ReadOnlySpan<byte> palAbove = default, rgbAbove = default;
            if (prev)
            {
                palAbove = c.Indices.Line(left, top - 1, w);
                rgbAbove = c.Rgb.Line(3 * left, top - 1, 3 * w);
            }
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
                    MssPicture.Colorize(pal.Slice(i, 1), c.Palette, rgb.Slice(3 * i, 3));
                }
                else if (last == -1 && prev)
                {
                    pal[i] = palAbove[i];
                    rgbAbove.Slice(3 * i, 3).CopyTo(rgb.Slice(3 * i, 3));
                }
            }
        }
    }

    /// <summary>mss2_blit_wmv9_template. Without a picture the area becomes gray.</summary>
    private void Blit(in Rect r, int maskColor, MpvWorkPic? pic)
    {
        for (int y = 0; y < r.H; y++)
        {
            var dst = _c.Rgb.Line(r.X * 3, r.Y + y, r.W * 3);
            ReadOnlySpan<byte> mask = maskColor < 0 ? default : _c.Indices.Line(r.X, r.Y + y, r.W);
            if (pic is null)
            {
                if (maskColor < 0) dst.Fill(0x80);
                else
                    for (int i = 0; i < mask.Length; i++)
                        if (mask[i] == maskColor) dst.Slice(i * 3, 3).Fill(0x80);
                continue;
            }
            Mss2Dsp.ConvertLine(dst, mask, maskColor, (pic.Data[0] + y * pic.Linesize[0]).Span(r.W), (pic.Data[1] + (y >> 1) * pic.Linesize[1]).Span(r.W + 1 >> 1),
                (pic.Data[2] + (y >> 1) * pic.Linesize[1]).Span(r.W + 1 >> 1));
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
            Mss2Dsp.DoubleSize(s.CurPic.Data[0].Rest(), s.CurPic.Linesize[0], r.W, r.H);
            Mss2Dsp.DoubleSize(s.CurPic.Data[1].Rest(), s.CurPic.Linesize[1], r.W + 1 >> 1, r.H + 1 >> 1);
            Mss2Dsp.DoubleSize(s.CurPic.Data[2].Rest(), s.CurPic.Linesize[2], r.W + 1 >> 1, r.H + 1 >> 1);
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
            ac.StartBytes(buf.A!, buf.O, size + Arith2Padding);
            implicitRect = !ac.ReadBit();
            while (ac.ReadBit())
            {
                if (used == MaxRectangles) throw Bad();
                ref var r = ref _rects[used];
                int from = used == 0 ? 0 : _rects[used - 1].X;
                r.X = ac.ReadNumber(w - from) + from;
                r.Y = ac.ReadNumber(h);
                r.W = ac.ReadNumber(w - r.X) + 1;
                r.H = ac.ReadNumber(h - r.Y) + 1;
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
                if (!implicitRect && ac.ReadBit()) throw Bad("Unexpected grandchildren");
                if (i == 0)
                {
                    mask = ac.ReadBit() ? ac.ReadNumber(256) : -1;
                }
                _rects[i].Coded = ac.ReadNumber(2) != 0;
            }
            Skip(ac.ConsumedBytes);
        }

        c.MotionX = c.MotionY = 0;
        if (key && !is555)
        {
            if (c.FreeColors != 0)
            {
                int n = buf[0];
                if (n > c.FreeColors || size - 1 < 2 + n * 3 - 1) throw Bad();
                for (int i = 0; i < n; i++) c.Palette[256 - c.FreeColors + i] = MssHeader.Color((buf + (1 + 3 * i)).Span(3));
                buf += 1 + n * 3;
                size -= 1 + n * 3;
            }
        }
        else if (mv)
        {
            Skip(4);
            c.MotionX = (buf[-4] << 8 | buf[-3]) - w;
            c.MotionY = (buf[-2] << 8 | buf[-1]) - h;
        }

        bool other = c.MotionX < 0 || c.MotionY < 0;
        byte[] target = _pic;
        c.LastRgb = default;
        if (other)
        {
            (c.Indices, c.LastIndices) = (c.LastIndices, c.Indices);
            if (_picFormat == PixelFormat.None) throw Bad("Missing keyframe");
            target = _spare;
            c.LastRgb = new(_pic, _stride * (h - 1), -_stride);
        }
        else _picFormat = format;
        c.Rgb = new(target, _stride * (h - 1), -_stride);

        if (is555) size -= Decode555(buf.Span(size), new(target, c.Rgb.Start), -_stride, key, w, h);
        else
        {
            if (key)
            {
                c.IsDamaged = false;
                _slice0.Reset();
                _slice1?.Reset();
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
                if (c.IsDamaged) throw Bad("damaged reference frame");
                ac.StartBytes(buf.A!, buf.O, size + Arith2Padding);
                c.IsKey = key;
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
                DecodeRect(_slice0, split ? 0 : d.Left, d.Top, split ? w : d.Right - d.Left, (split ? _splitPosition : d.Bottom) - d.Top);
                buf += ac.ConsumedBytes;
                size -= ac.ConsumedBytes;
                if (split)
                {
                    if (size < 1) throw Bad();
                    ac.StartBytes(buf.A!, buf.O, size + Arith2Padding);
                    DecodeRect(_slice1!, 0, _splitPosition, w, d.Bottom - _splitPosition);
                    buf += ac.ConsumedBytes;
                    size -= ac.ConsumedBytes;
                }
            }
            else c.Indices.Data.AsSpan().Clear();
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

    private void DecodeRect(RegionDecoder slice, int x, int y, int w, int h)
    {
        _c.IsDamaged = !slice.Decode(_ac, x, y, w, h);
        if (_c.IsDamaged) throw Bad();
    }
}
