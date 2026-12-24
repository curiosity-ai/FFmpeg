// Port of the common paths of libavcodec/rawenc.c and rawdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using FFmpeg.Util;

namespace FFmpeg.Codec.Raw;

/// <summary>rawvideo encoder: tightly packed planes (av_image_copy_to_buffer, align 1).</summary>
public sealed class RawVideoEncoder : Encoder
{
    public RawVideoEncoder(CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o)
    {
        Par.CodecId = CodecId.Rawvideo;
        Par.BitsPerCodedSample = PixelFormats.Get(par.PixelFormat).BitsPerPixel;
        if (Par.CodecTag == 0) Par.CodecTag = RawPixelTags.Tag(par.PixelFormat);
        // ff_guess_coded_bitrate
        var fr = par.FrameRate is { Num: > 0, Den: > 0 } ? par.FrameRate : tb.Invert();
        if (fr is { Num: > 0, Den: > 0 }) Par.BitRate = (long)((Int128)Par.BitsPerCodedSample * par.Width * par.Height * fr.Num / fr.Den);
    }

    protected override void Encode(Frame f)
    {
        var d = PixelFormats.Get(f.PixelFormat);
        var pkt = NewPacket();
        var dst = pkt.Alloc(PixelFormats.GetBufferSize(f.PixelFormat, f.Width, f.Height));
        for (int p = 0; p < f.PlaneCount; p++)
        {
            int line = d.LineSize(p, f.Width), rows = d.PlaneHeight(p, f.Height);
            if (f.Stride(p) == line)
            {
                f.Data(p)[..(line * rows)].CopyTo(dst);
                dst = dst[(line * rows)..];
                continue;
            }
            for (int y = 0; y < rows; y++)
            {
                f.Row(p, y, line).CopyTo(dst);
                dst = dst[line..];
            }
        }
        (pkt.Pts, pkt.Dts, pkt.Duration, pkt.Flags) = (f.Pts, f.Pts, f.Duration, PacketFlags.Key);
        Output(pkt);
    }
}

/// <summary>rawvideo decoder, including the AVI/MOV/NUT quirks: bottom-up rows, padded rows, 1/2/4/8 bit palettes, swapped planes.</summary>
public sealed class RawVideoDecoder : Decoder
{
    private const string BitTag = "BIT\0";
    private readonly byte[] _palette = new byte[1024];
    private readonly bool _flip, _mono, _pal8, _nutMono, _nutPal8;
    private readonly int _tff;
    private byte[] _tmp = [];

    public RawVideoDecoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        uint tag = Par.CodecTag;
        int bpcs = Par.BitsPerCodedSample;
        if (tag == Bytes.Tag("raw ") || tag == Bytes.Tag("NO16")) Par.PixelFormat = RawPixelTags.FromMovDepth(bpcs);
        else if (tag == Bytes.Tag("WRAW")) Par.PixelFormat = RawPixelTags.FromAviDepth(bpcs);
        else if (tag != 0 && !IsBitTag && tag != Bytes.Tag("uncv")) Par.PixelFormat = RawPixelTags.Find(tag);
        else if (Par.PixelFormat == PixelFormat.None && bpcs != 0) Par.PixelFormat = RawPixelTags.FromAviDepth(bpcs);
        if (Par.PixelFormat == PixelFormat.None) throw FFmpegException.InvalidArgument("Invalid pixel format.");
        if (bpcs == 1) _palette.AsSpan(0, 4).Fill(0xFF);
        ReadOnlySpan<byte> ex = Par.ExtraData;
        _flip = ex.Length >= 9 && ex[^9..].SequenceEqual("BottomUp\0"u8) || tag == Bytes.Tag("cyuv") || tag == 3 || tag == Bytes.Tag("WRAW");
        _mono = Par.PixelFormat is PixelFormat.Monow or PixelFormat.Monob;
        _pal8 = Par.PixelFormat == PixelFormat.Pal8;
        _nutMono = tag == Bytes.Tag("B1W0") || tag == Bytes.Tag("B0W1");
        _nutPal8 = !_nutMono && tag == Bytes.Tag("PAL\x08");
        _tff = o.GetInt("top", -1);
        if (tag == Bytes.Tag("yuv2") && Par.PixelFormat == PixelFormat.Yuyv422)
        {   // QuickTime Component Video is full range BT.601
            if (Par.ColorRange == ColorRange.Unspecified) Par.ColorRange = ColorRange.Jpeg;
            if (Par.ColorSpace == 2) Par.ColorSpace = 6;
        }
    }

    private bool IsBitTag => (Par.CodecTag & 0xFFFFFF) == Bytes.Tag(BitTag);

    private static int Align(int v, int a) => v + a - 1 & -a;

    protected override void Decode(Packet pkt)
    {
        int w = Par.Width, h = Par.Height, bpcs = Par.BitsPerCodedSample;
        uint tag = Par.CodecTag;
        var fmt = Par.PixelFormat;
        var d = PixelFormats.Get(fmt);
        if (w <= 0 || h <= 0) throw FFmpegException.InvalidData("width or height is not set");
        ReadOnlySpan<byte> src = pkt.Data;
        int stride = _nutMono ? (w + 7) / 8 : _nutPal8 ? w : src.Length / h;
        if (stride == 0 || src.Length < (long)stride * h) throw FFmpegException.InvalidData($"Packet too small ({src.Length})");

        bool expand = (bpcs is 1 or 2 or 4 or 8 || bpcs == 0 && (_nutPal8 || _mono)) && (_mono || _pal8) && (tag == 0 || tag == Bytes.Tag("raw ") || _nutMono || _nutPal8);
        var f = NewFrame();
        try
        {
            f.AllocVideo(fmt, w, h, pool: Pictures);
            if (expand)
            {
                int bits = _mono ? 1 : bpcs != 0 ? bpcs : 8;
                if (stride < ((long)w * bits + 7) / 8) throw FFmpegException.InvalidData($"Packet too small ({src.Length})");
                for (int y = 0; y < h; y++)
                {
                    var row = f.Row(0, _flip ? h - 1 - y : y, _mono ? (w + 7) / 8 : w);
                    var s = src.Slice(y * stride, stride);
                    if (_mono || bits == 8) s[..row.Length].CopyTo(row);
                    else for (int x = 0; x < row.Length; x++) row[x] = (byte)(s[x * bits >> 3] >> 8 - bits - (x * bits & 7) & (1 << bits) - 1);
                }
                if (_pal8) SetPalette(f, pkt);
            }
            else
            {
                if (d.BitsPerPixel == 16 && bpcs is > 8 and < 16) src = Scale16(src, bpcs, d.Has(PixFmtFlags.BigEndian), w * h);
                CopyPlanes(f, d, src, pkt);
            }
        }
        catch
        {
            Recycle(f);
            throw;
        }
        SetTiming(f, pkt);
        f.PictureType = PictureType.I;
        f.IsKey = true;
        if (_tff >= 0) f.Flags |= FrameFlags.Interlaced | (_tff == 1 ? FrameFlags.TopFieldFirst : 0);
        if (Par.FieldOrder > FieldOrder.Progressive) f.Flags |= FrameFlags.Interlaced | (Par.FieldOrder is FieldOrder.TT or FieldOrder.TB ? FrameFlags.TopFieldFirst : 0);
        f.SampleAspectRatio = Par.SampleAspectRatio;
        (f.ColorRange, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ChromaLocation) =
            (Par.ColorRange, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace, Par.ChromaLocation);
        Output(f);
    }

    /// <summary>Scales samples of fewer than 16 significant bits to 16 bits (MKSCALE16).</summary>
    private ReadOnlySpan<byte> Scale16(ReadOnlySpan<byte> src, int bits, bool be, int samples)
    {
        bool packed = IsBitTag;
        int n = packed ? samples * 2 : src.Length & ~1;
        if (_tmp.Length < n) _tmp = new byte[n];
        var dst = _tmp.AsSpan(0, n);
        int Scale(int v) => v << 16 - bits | v >> 2 * bits - 16;
        if (packed)
        {
            int swap = (int)(Par.CodecTag >> 24);
            if (swap != 0)
            {
                if (swap is not (16 or 32)) throw FFmpegException.InvalidData("invalid raw bit packing");
                var t = src.ToArray();
                if (swap == 16) for (int i = 0; i + 1 < t.Length; i += 2) (t[i], t[i + 1]) = (t[i + 1], t[i]);
                else for (int i = 0; i + 3 < t.Length; i += 4) (t[i], t[i + 1], t[i + 2], t[i + 3]) = (t[i + 3], t[i + 2], t[i + 1], t[i]);
                src = t;
            }
            var gb = new BitReader(src);
            for (int i = 0; i < n; i += 2) Store(dst, i, Scale((int)gb.Read(bits)), be);
        }
        else
            for (int i = 0; i < n; i += 2) Store(dst, i, Scale(be ? src[i] << 8 | src[i + 1] : src[i] | src[i + 1] << 8), be);
        return dst;

        static void Store(Span<byte> d, int i, int v, bool be) => (d[i], d[i + 1]) = be ? ((byte)(v >> 8), (byte)v) : ((byte)v, (byte)(v >> 8));
    }

    /// <summary>av_image_fill_arrays plus the per-FourCC layout fix-ups of raw_decode.</summary>
    private void CopyPlanes(Frame f, PixFmtDescriptor d, ReadOnlySpan<byte> src, Packet pkt)
    {
        int w = Par.Width, h = Par.Height, size = src.Length, planes = _pal8 ? 1 : d.PlaneCount;
        uint tag = Par.CodecTag;
        var fmt = Par.PixelFormat;
        Span<int> off = stackalloc int[4], ls = stackalloc int[4];
        long total = 0;
        for (int p = 0; p < planes; p++)
        {
            off[p] = (int)total;
            ls[p] = d.LineSize(p, w);
            total += (long)ls[p] * d.PlaneHeight(p, h);
        }
        int frameSize = checked((int)(total + (_pal8 ? 1024 : 0))), b0 = 0;
        if (tag == Bytes.Tag("AV1x") || tag == Bytes.Tag("AVup")) b0 = Math.Max(size - frameSize, 0);
        if (size < total)
        {
            if (!IsBitTag) throw FFmpegException.InvalidArgument($"Invalid buffer size, packet size {size} < expected frame_size {total}");
            var t = new byte[total];
            src.CopyTo(t);
            src = t;
        }
        if (fmt is PixelFormat.Rgb24 or PixelFormat.Bgr24 or PixelFormat.Gray or PixelFormat.Rgb555le or PixelFormat.Rgb555be or PixelFormat.Rgb565le or
            PixelFormat.Monow or PixelFormat.Monob or PixelFormat.Pal8 && tag != Bytes.Tag("uncv") && (long)Align(ls[0], 4) * h <= size) ls[0] = Align(ls[0], 4);
        if (fmt == PixelFormat.Nv12 && tag == Bytes.Tag("NV12") && (long)Align(ls[0], 4) * h + (long)Align(ls[1], 4) * ((h + 1) / 2) <= size)
        {
            off[1] += (Align(ls[0], 4) - ls[0]) * h;
            (ls[0], ls[1]) = (Align(ls[0], 4), Align(ls[1], 4));
        }
        if (tag == Bytes.Tag("YV12") || tag == Bytes.Tag("YV16") || tag == Bytes.Tag("YV24") || tag == Bytes.Tag("YVU9")) (off[1], off[2]) = (off[2], off[1]);
        if (tag == Bytes.Tag("I420") && ((w | h) & 1) == 0 && (w + 1) * (h + 1) * 3 / 2 == size)
        {
            int extra = (w + 1) * (h + 1) - w * h;
            off[1] += extra;
            off[2] += extra * 5 / 4;
        }
        for (int p = 0; p < planes; p++)
        {
            int line = d.LineSize(p, w), rows = d.PlaneHeight(p, h);
            for (int y = 0; y < rows; y++)
                src.Slice(b0 + off[p] + y * ls[p], line).CopyTo(f.Row(p, _flip && p == 0 ? rows - 1 - y : y, line));
        }
        if (_pal8)
        {
            SetPalette(f, pkt);
            if (size >= frameSize) src.Slice((int)total, 1024).CopyTo(f.Data(1));
        }
        if (tag == Bytes.Tag("yuv2") && fmt == PixelFormat.Yuyv422)
            for (int y = 0; y < h; y++)
            {
                var row = f.Row(0, y, 2 * w);
                for (int x = 1; x < row.Length; x += 2) row[x] ^= 0x80;
            }
        if (tag == Bytes.Tag("b64a") && fmt == PixelFormat.Rgba64be)
            for (int y = 0; y < h; y++)
            {   // ARGB -> RGBA
                var row = f.Row(0, y, 8 * w);
                for (int x = 0; x < row.Length; x += 8)
                {
                    ulong v = BinaryPrimitives.ReadUInt64BigEndian(row[x..]);
                    BinaryPrimitives.WriteUInt64BigEndian(row[x..], v << 16 | v >> 48);
                }
            }
    }

    private void SetPalette(Frame f, Packet pkt)
    {
        if (pkt.GetSideData(0) is { Length: 1024 } s) s.CopyTo(_palette, 0);
        else if (_nutPal8)
        {
            int vid = Par.Width * Par.Height, n = pkt.Size - vid;
            if (n is > 0 and <= 1024) pkt.Data[vid..].CopyTo(_palette);
        }
        _palette.CopyTo(f.Data(1));
    }
}
