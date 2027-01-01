// Port of libavcodec/webp.c without the lossless pictures (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Text;
using SharpFF.Codec.Vpx;
using SharpFF.Util;

namespace SharpFF.Codec.Images;

/// <summary>The picture decoding shared by still and animated WebP (WebPContext).</summary>
internal sealed class WebpPicture(CodecParameters par, CodecOptions options, PicturePool pool) : IDisposable
{
    public const uint Vp8 = 0x20385056, Vp8L = 0x4C385056, Vp8X = 0x58385056, Alph = 0x48504C41, Exif = 0x46495845, Iccp = 0x50434349, Xmp = 0x20504D58;

    private readonly WebpLossless _lossless = new();
    private Vp8Decoder? _vp8;
    private bool _hasAlpha, _alphaCoded;
    private int _alphaFilter;

    /// <summary>Size of the picture; set from the container and corrected by the picture.</summary>
    public int Width, Height;

    public void Reset(int width, int height) => (Width, Height, _hasAlpha) = (width, height, false);

    public void Dispose() => _vp8?.Dispose();

    /// <summary>Reads the next chunk; false at the end or when the size does not fit (trailing junk).</summary>
    public static bool NextChunk(ReadOnlySpan<byte> d, ref int pos, out uint type, out int start, out int size)
    {
        (type, start, size) = (0, 0, 0);
        if (d.Length - pos <= 8) return false;
        type = BinaryPrimitives.ReadUInt32LittleEndian(d[pos..]);
        uint n = BinaryPrimitives.ReadUInt32LittleEndian(d[(pos + 4)..]);
        if (n == uint.MaxValue) throw SharpFFException.InvalidData("webp: invalid chunk size");
        n += n & 1;
        start = pos + 8;
        if (n > d.Length - start) return false;
        size = (int)n;
        pos = start + size;
        return true;
    }

    private void UpdateSize(int w, int h)
    {
        if (Width != 0 && Width != w) Log.Warn($"Width mismatch. {Width} != {w}");
        if (Height != 0 && Height != h) Log.Warn($"Height mismatch. {Height} != {h}");
        (Width, Height) = (w, h);
    }

    /// <summary>Parses the header of an ALPH chunk; its data replaces that of an earlier one even when the compression is unknown.</summary>
    public void SetAlpha(ReadOnlySpan<byte> chunk)
    {
        if (chunk.Length == 0) throw SharpFFException.InvalidData("invalid ALPHA chunk size");
        int compression = chunk[0] & 3;
        if (compression <= 1) (_hasAlpha, _alphaCoded, _alphaFilter) = (true, compression == 1, chunk[0] >> 2 & 3);
    }

    public void DecodeLossless(ReadOnlySpan<byte> d, Frame f)
    {
        par.PixelFormat = PixelFormat.Argb;
        var (w, h, alpha, version) = WebpLossless.ReadHeader(d);
        UpdateSize(w, h);
        ImageUtil.SetDimensions(par, w, h);
        _hasAlpha = alpha;
        if (version != 0) throw SharpFFException.InvalidData("Invalid WebP Lossless version");
        var pixels = _lossless.Decode(d[5..], w, h);
        ImageUtil.GetBuffer(f, par, pool);
        var swap = Vector256.Create((byte)3, 2, 1, 0, 7, 6, 5, 4, 11, 10, 9, 8, 15, 14, 13, 12, 19, 18, 17, 16, 23, 22, 21, 20, 27, 26, 25, 24, 31, 30, 29, 28);
        for (int y = 0; y < h; y++)
        {
            var src = pixels.Slice(y * w, w);
            var dst = f.Row(0, y, w * 4);
            int x = 0;
            for (; x <= w - 8; x += 8) Vector256.Shuffle(Vector256.Create(src.Slice(x, 8)).AsByte(), swap).CopyTo(dst.Slice(x * 4, 32));
            for (; x < w; x++) BinaryPrimitives.WriteUInt32BigEndian(dst.Slice(x * 4, 4), src[x]);
        }
        f.Flags |= FrameFlags.Lossless;
        ImageUtil.SetIntra(f);
    }

    /// <summary>vp8_lossy_decode_frame.</summary>
    /// <param name="packet">The whole packet with its padding.</param>
    /// <param name="alpha">Content of the ALPH chunk behind its header byte.</param>
    public void DecodeLossy(ReadOnlySpan<byte> packet, int start, int size, ReadOnlySpan<byte> alpha, Frame f)
    {
        _vp8 ??= new Vp8Decoder(new CodecParameters { CodecType = MediaType.Video, CodecId = CodecId.Vp8 }, options, webp: true);
        par.PixelFormat = _vp8.OutputFormat = _hasAlpha ? PixelFormat.Yuva420p : PixelFormat.Yuv420p;
        var pic = _vp8.DecodePicture(packet[start..], size) ?? throw SharpFFException.InvalidData("webp: invisible picture");
        ImageUtil.SetDimensions(par, pic.Width, pic.Height);
        (par.ColorRange, par.ColorSpace) = (_vp8.Par.ColorRange, _vp8.Par.ColorSpace);
        UpdateSize(pic.Width, pic.Height);
        if (_hasAlpha) DecodeAlpha(alpha, pic);
        f.Ref(pic);
        f.SampleAspectRatio = par.SampleAspectRatio;
    }

    private void DecodeAlpha(ReadOnlySpan<byte> d, Frame f)
    {
        int w = Width, h = Height;
        if (!_alphaCoded)
        {
            if (d.Length < (long)w * h) throw SharpFFException.InvalidData("webp: alpha data too short");
            for (int y = 0; y < h; y++) d.Slice(y * w, w).CopyTo(f.Row(3, y, w));
        }
        else
        {
            var pixels = _lossless.Decode(d, w, h);
            for (int y = 0; y < h; y++)
            {
                var src = pixels.Slice(y * w, w);
                var dst = f.Row(3, y, w);
                int x = 0;
                // the green component
                for (; x <= w - 16; x += 16)
                {
                    var a = Vector256.Create(src.Slice(x, 8)) >>> 8 & Vector256.Create(255u);
                    var b = Vector256.Create(src.Slice(x + 8, 8)) >>> 8 & Vector256.Create(255u);
                    var n = Vector256.Narrow(a, b);
                    Vector128.Narrow(n.GetLower(), n.GetUpper()).CopyTo(dst.Slice(x, 16));
                }
                for (; x < w; x++) dst[x] = (byte)(src[x] >> 8);
            }
        }
        if (_alphaFilter != 0) Unfilter(f, w, h);
    }

    /// <summary>alpha_inverse_prediction.</summary>
    private void Unfilter(Frame f, int w, int h)
    {
        var row = f.Row(3, 0, w);
        AddLeft(row);
        for (int y = 1; y < h; y++)
        {
            var up = row;
            row = f.Row(3, y, w);
            row[0] += up[0];
            up = up[..row.Length];
            switch (_alphaFilter)
            {
                case 1: AddLeft(row); break;
                case 2:
                {
                    int x = 1;
                    for (; x <= row.Length - 32; x += 32) (Vector256.Create<byte>(row.Slice(x, 32)) + Vector256.Create<byte>(up.Slice(x, 32))).CopyTo(row.Slice(x, 32));
                    for (; x < row.Length; x++) row[x] += up[x];
                    break;
                }
                default:
                {
                    int left = row[0], corner = up[0];
                    for (int x = 1; x < row.Length; x++)
                    {
                        int top = up[x];
                        left = (byte)(row[x] + MathUtil.ClipUInt8(left + top - corner));
                        row[x] = (byte)left;
                        corner = top;
                    }
                    break;
                }
            }
        }
    }

    private static void AddLeft(Span<byte> row)
    {
        int left = row[0];
        for (int x = 1; x < row.Length; x++) row[x] = (byte)(left = (byte)(left + row[x]));
    }
}

internal sealed class WebpDecoder : ImageDecoder
{
    private readonly WebpPicture _pic;

    public WebpDecoder(CodecParameters par, CodecOptions o) : base(par, o) => _pic = new(Par, o, Pictures);

    protected override void Dispose(bool disposing)
    {
        _pic.Dispose();
        base.Dispose(disposing);
    }

    protected override bool DecodeImage(Packet pkt, Frame f)
    {
        ReadOnlySpan<byte> d = pkt.Data, alpha = default;
        if (d.Length < 12 || BinaryPrimitives.ReadUInt32LittleEndian(d) != 0x46464952) throw SharpFFException.InvalidData("missing RIFF tag");
        if (d.Length - 8 < BinaryPrimitives.ReadUInt32LittleEndian(d[4..])) throw SharpFFException.InvalidData("webp: truncated file");
        if (BinaryPrimitives.ReadUInt32LittleEndian(d[8..]) != 0x50424557) throw SharpFFException.InvalidData("missing WEBP tag");
        int pos = 12;
        bool got = false;
        string? xmp = null;
        // side data is attached to the finished picture, in the order of the file
        (int At, int Size) icc = default, exif = default;
        _pic.Reset(0, 0);
        while (WebpPicture.NextChunk(d, ref pos, out uint type, out int start, out int size))
        {
            var chunk = d.Slice(start, size);
            switch (type)
            {
                case WebpPicture.Vp8 when !got:
                    _pic.DecodeLossy(pkt.PaddedData, start, size, alpha, f);
                    got = true;
                    break;
                case WebpPicture.Vp8L when !got:
                    _pic.DecodeLossless(chunk, f);
                    got = true;
                    break;
                case WebpPicture.Vp8X:
                    if (got || _pic.Width != 0 || _pic.Height != 0) throw SharpFFException.InvalidData("Canvas dimensions are already set");
                    var r = new ByteReader(chunk);
                    r.Skip(4);
                    (_pic.Width, _pic.Height) = ((int)r.LE24() + 1, (int)r.LE24() + 1);
                    if (!ImageUtil.SizeOk(_pic.Width, _pic.Height)) throw SharpFFException.InvalidData("webp: invalid canvas size");
                    break;
                case WebpPicture.Alph:
                    _pic.SetAlpha(chunk);
                    alpha = chunk[1..];
                    break;
                case WebpPicture.Iccp when icc.At == 0: icc = (start, size); break;
                case WebpPicture.Xmp:
                    if (xmp is null)
                    {
                        int end = chunk.IndexOf((byte)0);
                        xmp = Encoding.UTF8.GetString(end < 0 ? chunk : chunk[..end]);
                    }
                    break;
                case WebpPicture.Exif when exif.At == 0: exif = (start, size); break;
            }
        }
        if (!got) throw SharpFFException.InvalidData("image data not found");
        for (int i = 0; i < 2; i++)
        {
            if (i == 0 == icc.At < exif.At)
            {
                if (icc.At != 0) (f.SideData ??= []).Add(new(15, d.Slice(icc.At, icc.Size).ToArray())); // AV_FRAME_DATA_ICC_PROFILE
            }
            else if (exif.At != 0) Exif.Attach(f, Exif.Parse(d.Slice(exif.At, exif.Size)), d.Slice(exif.At, exif.Size).ToArray());
        }
        if (xmp is not null) (f.Metadata ??= [])["xmp"] = xmp;
        return true;
    }
}

/// <summary>Animated WebP: every packet is an ANMF chunk that is blended into a canvas.</summary>
internal sealed class WebpAnimDecoder : Decoder
{
    private const int Dispose_ = 1, NoBlend = 2;

    private readonly WebpPicture _pic;
    private readonly Frame _canvas = new(), _sub = new();
    private readonly int _width, _height;
    private int _flags, _x, _y, _prevFlags, _prevX, _prevY, _prevW, _prevH;
    private readonly byte[] _argb = new byte[4], _yuva = new byte[4];

    public WebpAnimDecoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        _pic = new(Par, o, Pictures);
        (_width, _height) = (Par.Width, Par.Height);
        if (Par.ExtraData is { Length: >= 4 } e) (_argb[0], _argb[1], _argb[2], _argb[3]) = (e[3], e[2], e[1], e[0]);
        int r = _argb[1], g = _argb[2], b = _argb[3];
        const double y = 219.0 / 255, c = 224.0 / 255;
        _yuva[0] = (byte)((Fix(0.29900 * y) * r + Fix(0.58700 * y) * g + Fix(0.11400 * y) * b + 512 + (16 << 10)) >> 10);
        _yuva[1] = (byte)(((-Fix(0.16874 * c) * r - Fix(0.33126 * c) * g + Fix(0.50000 * c) * b + 511) >> 10) + 128);
        _yuva[2] = (byte)(((Fix(0.50000 * c) * r - Fix(0.41869 * c) * g - Fix(0.08131 * c) * b + 511) >> 10) + 128);
        _yuva[3] = _argb[0];
    }

    private static int Fix(double v) => (int)(v * 1024 + 0.5);

    protected override void Dispose(bool disposing)
    {
        _pic.Dispose();
        _canvas.Dispose();
        _sub.Dispose();
        base.Dispose(disposing);
    }

    protected override void Decode(Packet pkt)
    {
        ReadOnlySpan<byte> d = pkt.Data, alpha = default;
        var r = new ByteReader(d);
        (_x, _y) = ((int)r.LE24() * 2, (int)r.LE24() * 2);
        _pic.Reset((int)r.LE24() + 1, (int)r.LE24() + 1);
        int duration = (int)r.LE24();
        _flags = r.U8();
        int pos = r.Position;
        bool key = (pkt.Flags & PacketFlags.Key) != 0, got = false;
        try
        {
            while (WebpPicture.NextChunk(d, ref pos, out uint type, out int start, out int size))
            {
                var chunk = d.Slice(start, size);
                switch (type)
                {
                    case WebpPicture.Alph:
                        _pic.SetAlpha(chunk);
                        alpha = chunk[1..];
                        break;
                    case WebpPicture.Vp8 when !got:
                        _lossy = true;
                        _pic.DecodeLossy(pkt.PaddedData, start, size, alpha, _sub);
                        PrepareCanvas(pkt, PixelFormat.Yuva420p);
                        got = true;
                        break;
                    case WebpPicture.Vp8L when !got:
                        _pic.DecodeLossless(chunk, _sub);
                        PrepareCanvas(pkt, PixelFormat.Argb);
                        got = true;
                        break;
                }
            }
            if (!got) throw SharpFFException.InvalidData("image data not found");
            if (_x + _pic.Width > _width || _y + _pic.Height > _height)
                throw SharpFFException.InvalidData($"Frame ({_pic.Width}x{_pic.Height} at pos {_x}x{_y}) does not fit into canvas ({_width}x{_height})");
            Blend();
        }
        finally { _sub.Unref(); }
        var f = NewFrame();
        f.Ref(_canvas);
        SetTiming(f, pkt);
        f.PictureType = key ? PictureType.I : PictureType.P;
        // every frame is a reference to the canvas, which has the properties of the packet it was allocated for
        (f.IsKey, f.PacketPosition, f.PacketSize) = (false, _canvasPosition, _canvasSize);
        if (_lossy) (f.ColorRange, f.ColorSpace) = (ColorRange.Mpeg, 5);
        f.Duration = duration;
        (_prevFlags, _prevW, _prevH, _prevX, _prevY) = (_flags, _pic.Width, _pic.Height, _x, _y);
        Output(f);
    }

    private long _canvasPosition;
    private int _canvasSize;
    private bool _lossy;

    private void AllocCanvas(PixelFormat fmt, Packet pkt)
    {
        (_canvasPosition, _canvasSize) = (pkt.Position, pkt.Size);
        Par.PixelFormat = fmt;
        ImageUtil.SetDimensions(Par, _width, _height);
        ImageUtil.GetBuffer(_canvas, Par, Pictures);
    }

    private void PrepareCanvas(Packet pkt, PixelFormat fmt)
    {
        if ((pkt.Flags & PacketFlags.Key) != 0 || (_flags & NoBlend) != 0 && _x == 0 && _pic.Width == _width && _y == 0 && _pic.Height == _height) _canvas.Unref();
        if (!_canvas.HasBuffers)
        {
            AllocCanvas(fmt, pkt);
            FillCanvas(0, 0, _width, _height);
            return;
        }
        if (fmt == PixelFormat.Argb && _canvas.PixelFormat == PixelFormat.Yuva420p)
        {
            // a lossless frame after a lossy one upgrades the canvas, but never the other way round
            using var old = new Frame();
            old.Ref(_canvas);
            _canvas.Unref();
            AllocCanvas(PixelFormat.Argb, pkt);
            YuvaToArgb(old, 0, 0, false);
        }
        else _canvas.MakeWritable();
        if ((_prevFlags & Dispose_) != 0) FillCanvas(_prevX, _prevY, _prevW, _prevH);
    }

    private void FillCanvas(int x, int y, int w, int h)
    {
        if (_canvas.PixelFormat == PixelFormat.Argb)
        {
            for (int i = 0; i < h; i++)
            {
                var row = _canvas.Row(0, y + i, (x + w) * 4)[(x * 4)..];
                if ((_argb[0] | _argb[1] | _argb[2] | _argb[3]) == 0) row.Clear();
                else
                    for (int k = 0; k < row.Length; k += 4) _argb.CopyTo(row[k..]);
            }
            return;
        }
        for (int p = 0; p < 4; p++)
        {
            int s = p is 1 or 2 ? 1 : 0, px = x >> s, pw = MathUtil.CeilRShift(w, s);
            for (int i = 0; i < MathUtil.CeilRShift(h, s); i++) _canvas.Row(p, (y >> s) + i, px + pw)[px..].Fill(_yuva[p]);
        }
    }

    /// <summary>blend_subframe_into_canvas.</summary>
    private void Blend()
    {
        int w = _pic.Width, h = _pic.Height;
        bool blend = (_flags & NoBlend) == 0 && _sub.PixelFormat != PixelFormat.Yuv420p;
        if (_canvas.PixelFormat == PixelFormat.Argb)
        {
            if (_sub.PixelFormat != PixelFormat.Argb) YuvaToArgb(_sub, _x, _y, blend);
            else if (blend) BlendArgb();
            else
                for (int i = 0; i < h; i++) _sub.Row(0, i, w * 4).CopyTo(_canvas.Row(0, _y + i, (_x + w) * 4)[(_x * 4)..]);
            return;
        }
        if (blend)
        {
            BlendYuva();
            return;
        }
        for (int p = 0; p < 4; p++)
        {
            int s = p is 1 or 2 ? 1 : 0, px = _x >> s, pw = MathUtil.CeilRShift(w, s);
            for (int i = 0; i < MathUtil.CeilRShift(h, s); i++)
            {
                var dst = _canvas.Row(p, (_y >> s) + i, px + pw)[px..];
                if (p < _sub.PlaneCount) _sub.Row(p, i, pw).CopyTo(dst); else dst.Fill(255);
            }
        }
    }

    /// <summary>Weights of one blended sample: result = ((src * srcAlpha + dst * Tmp) * Scale) >> 24.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (int Alpha, int Tmp, uint Scale) Weights(int src, int dst)
    {
        int tmp = (dst * (256 - src)) >> 8, a = src + tmp;
        return (a, tmp, (1u << 24) / (uint)a);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Mix(int s, int sa, int d, int tmp, uint scale) => (byte)((uint)(s * sa + d * tmp) * scale >> 24);

    private void BlendArgb()
    {
        for (int y = 0; y < _pic.Height; y++)
        {
            ReadOnlySpan<byte> src = _sub.Row(0, y, _pic.Width * 4);
            var dst = _canvas.Row(0, _y + y, (_x + _pic.Width) * 4)[(_x * 4)..];
            for (int x = 0; x < src.Length; x += 4)
            {
                var s = src.Slice(x, 4);
                var t = dst.Slice(x, 4);
                int sa = s[0];
                if (sa == 255) s.CopyTo(t);
                else if (sa != 0)
                {
                    var (a, tmp, scale) = Weights(sa, t[0]);
                    t[0] = (byte)a;
                    t[1] = Mix(s[1], sa, t[1], tmp, scale);
                    t[2] = Mix(s[2], sa, t[2], tmp, scale);
                    t[3] = Mix(s[3], sa, t[3], tmp, scale);
                }
            }
        }
    }

    private void BlendYuva()
    {
        int w = _pic.Width, h = _pic.Height, cw = (w + 1) >> 1, cx = _x >> 1;
        // chroma first, because it needs the old alpha
        for (int y = 0; y < (h + 1) >> 1; y++)
        {
            int th = Math.Min(h - y * 2, 2), dy = ((_y >> 1) + y) * 2;
            ReadOnlySpan<byte> su = _sub.Row(1, y, cw), sv = _sub.Row(2, y, cw), sa0 = _sub.Row(3, y * 2, w), sa1 = th == 2 ? _sub.Row(3, y * 2 + 1, w) : default;
            ReadOnlySpan<byte> da0 = _canvas.Row(3, dy, cx * 2 + w)[(cx * 2)..], da1 = th == 2 ? _canvas.Row(3, dy + 1, cx * 2 + w)[(cx * 2)..] : default;
            Span<byte> du = _canvas.Row(1, (_y >> 1) + y, cx + cw)[cx..], dv = _canvas.Row(2, (_y >> 1) + y, cx + cw)[cx..];
            for (int x = 0; x < cw; x++)
            {
                int tw = Math.Min(w - x * 2, 2), sa = 0, da = 0;
                for (int i = 2 * x; i < 2 * x + tw; i++)
                {
                    sa += sa0[i];
                    da += da0[i];
                    if (th != 2) continue;
                    sa += sa1[i];
                    da += da1[i];
                }
                int shift = (th == 2 ? 1 : 0) + (tw == 2 ? 1 : 0);
                sa = MathUtil.CeilRShift(sa, shift);
                da = MathUtil.CeilRShift(da, shift);
                if (sa == 255) (du[x], dv[x]) = (su[x], sv[x]);
                else if (sa != 0)
                {
                    var (_, tmp, scale) = Weights(sa, da);
                    du[x] = Mix(su[x], sa, du[x], tmp, scale);
                    dv[x] = Mix(sv[x], sa, dv[x], tmp, scale);
                }
            }
        }
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> sy = _sub.Row(0, y, w), sa = _sub.Row(3, y, w);
            Span<byte> dy = _canvas.Row(0, _y + y, _x + w)[_x..], da = _canvas.Row(3, _y + y, _x + w)[_x..];
            for (int x = 0; x < w; x++)
            {
                int s = sa[x];
                if (s == 255) (dy[x], da[x]) = (sy[x], 255);
                else if (s != 0)
                {
                    var (a, tmp, scale) = Weights(s, da[x]);
                    dy[x] = Mix(sy[x], s, dy[x], tmp, scale);
                    da[x] = (byte)a;
                }
            }
        }
    }

    /// <summary>copy_yuva2argb and blend_yuva2argb.</summary>
    private void YuvaToArgb(Frame src, int px, int py, bool blend)
    {
        const double c = 255.0 / 224.0;
        int w = src.Width, rv = Fix(1.40200 * c), gu = Fix(0.34414 * c), gv = Fix(0.71414 * c), bu = Fix(1.77200 * c), yy = Fix(255.0 / 219.0);
        bool alpha = src.PlaneCount > 3;
        for (int y = 0; y < src.Height; y++)
        {
            ReadOnlySpan<byte> sy = src.Row(0, y, w), su = src.Row(1, y >> 1, (w + 1) >> 1), sv = src.Row(2, y >> 1, (w + 1) >> 1), sa = alpha ? src.Row(3, y, w) : default;
            var dst = _canvas.Row(0, py + y, (px + w) * 4)[(px * 4)..];
            for (int x = 0; x < w; x++)
            {
                int a = alpha ? sa[x] : 255;
                if (blend && a == 0) continue;
                int l = (sy[x] - 16) * yy + 512, u = su[x >> 1] - 128, v = sv[x >> 1] - 128;
                byte r = MathUtil.ClipUInt8((l + rv * v) >> 10), g = MathUtil.ClipUInt8((l - gu * u - gv * v) >> 10), b = MathUtil.ClipUInt8((l + bu * u) >> 10);
                var t = dst.Slice(x * 4, 4);
                if (blend && a != 255)
                {
                    var (ba, tmp, scale) = Weights(a, t[0]);
                    t[0] = (byte)ba;
                    t[1] = Mix(r, a, t[1], tmp, scale);
                    t[2] = Mix(g, a, t[2], tmp, scale);
                    t[3] = Mix(b, a, t[3], tmp, scale);
                }
                else (t[0], t[1], t[2], t[3]) = ((byte)a, r, g, b);
            }
        }
    }
}
