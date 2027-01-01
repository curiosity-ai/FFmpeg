// Port of libavcodec/pngenc.c, PNG part (LGPL-2.1-or-later).
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Text;
using SharpFF.Util;

namespace SharpFF.Codec.Images;

/// <summary>The deflate stream depends on the zlib implementation; everything else matches the C encoder.</summary>
internal sealed class PngEncoder : Encoder
{
    private const int IoBuf = 4096, Mixed = 5;
    public static readonly PixelFormat[] Formats = [PixelFormat.Rgb24, PixelFormat.Rgba, PixelFormat.Rgb48be, PixelFormat.Rgba64be, PixelFormat.Pal8,
        PixelFormat.Gray, PixelFormat.Ya8, PixelFormat.Gray16be, PixelFormat.Ya16be, PixelFormat.Monob];

    private readonly ZLibEncoder _deflate;
    private readonly int _pred, _dpm, _bitDepth, _colorType, _bitsPerPixel;
    private readonly bool _progressive;
    private readonly byte[] _io = new byte[IoBuf];
    private byte[] _crow = [], _best = [], _progRow = [], _topRow = [];
    private int _ioFill;

    public PngEncoder(CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o)
    {
        int level = o.GetInt("compression_level", -1);
        _deflate = new ZLibEncoder(new ZLibCompressionOptions { CompressionLevel = level == -1 ? 6 : Math.Clamp(level, 0, 9) });
        _pred = o.GetInt("pred", 4, 0, Mixed, "none", "sub", "up", "avg", "paeth", "mixed");
        if (par.PixelFormat == PixelFormat.Monob) _pred = 0;
        int dpi = o.GetInt("dpi", 0, 0, 65536);
        _dpm = o.GetInt("dpm", 0, 0, 65536);
        if (dpi != 0 && _dpm != 0) throw SharpFFException.InvalidArgument("Only one of 'dpi' or 'dpm' options should be set");
        if (dpi != 0) _dpm = dpi * 10000 / 254;
        _progressive = (o.GetFlags("flags", 0, CPort.GenericOptions.Flags) & 1 << 18) != 0;
        (_bitDepth, _colorType) = par.PixelFormat switch
        {
            PixelFormat.Rgba64be => (16, 6),
            PixelFormat.Rgb48be => (16, 2),
            PixelFormat.Rgba => (8, 6),
            PixelFormat.Rgb24 => (8, 2),
            PixelFormat.Gray16be => (16, 0),
            PixelFormat.Gray => (8, 0),
            PixelFormat.Ya8 => (8, 4),
            PixelFormat.Ya16be => (16, 4),
            PixelFormat.Monob => (1, 0),
            PixelFormat.Pal8 => (8, 3),
            _ => throw SharpFFException.InvalidArgument("unsupported PNG pixel format"),
        };
        _bitsPerPixel = PngDsp.Channels(_colorType) * _bitDepth;
        Par.BitsPerCodedSample = par.PixelFormat switch
        {
            PixelFormat.Rgba => 32, PixelFormat.Rgb24 => 24, PixelFormat.Gray => 0x28, PixelFormat.Monob => 1, PixelFormat.Pal8 => 8, _ => Par.BitsPerCodedSample,
        };
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _deflate.Dispose();
        base.Dispose(disposing);
    }

    private static void Chunk(ref ByteWriter w, uint tag, scoped ReadOnlySpan<byte> data)
    {
        w.BE32((uint)data.Length);
        int start = w.Position;
        w.BE32(tag);
        w.Write(data);
        w.BE32(~Crc.Crc32IeeeLe.Update(~0u, w.Written[start..]));
    }

    protected override void Encode(Frame f)
    {
        int w = f.Width, h = f.Height, row = (int)(((long)w * _bitsPerPixel + 7) >> 3);
        var icc = f.SideData?.Find(static d => d.Type == 15);
        byte[]? exif = Exif.ForFrame(f);
        long bound = ZLibEncoder.GetMaxCompressedLength(row) + 32;
        long max = 16384 + h * (bound + 12 * ((bound + IoBuf - 1) / IoBuf)) + (icc is null ? 0 : ZLibEncoder.GetMaxCompressedLength(icc.Data.Length) + 128) + (exif is null ? 0 : exif.Length + 12);
        if (max > int.MaxValue - 64) throw SharpFFException.InvalidArgument("picture too large");
        if (_crow.Length < row + 1)
            (_crow, _best, _progRow, _topRow) = (new byte[row + 1], new byte[row + 1], new byte[row], new byte[row]);
        var pkt = NewPacket();
        var bs = new ByteWriter(pkt.Alloc((int)max));
        bs.BE32(0x89504e47);
        bs.BE32(0x0d0a1a0a);
        Headers(ref bs, f, icc, exif);

        _deflate.Reset();
        _ioFill = 0;
        if (_progressive)
        {
            for (int pass = 0; pass < PngDsp.Passes; pass++)
            {
                int n = PngDsp.PassRowSize(pass, _bitsPerPixel, w);
                if (n == 0) continue;
                bool top = false;
                for (int y = 0; y < h; y++)
                {
                    if ((PngDsp.PassYMask[pass] << (y & 7) & 0x80) == 0) continue;
                    (_progRow, _topRow) = (_topRow, _progRow);
                    InterlacedRow(_progRow.AsSpan(0, n), pass, f.Row(0, y, row), w);
                    Row(ref bs, _progRow.AsSpan(0, n), top ? _topRow.AsSpan(0, n) : default);
                    top = true;
                }
            }
        }
        else
            for (int y = 0; y < h; y++) Row(ref bs, f.Row(0, y, row), y > 0 ? f.Row(0, y - 1, row) : default);
        Deflate(ref bs, default, true);
        Chunk(ref bs, 0x49454E44, default);
        pkt.Shrink(bs.Position);
        (pkt.Pts, pkt.Dts, pkt.Duration, pkt.Flags) = (f.Pts, f.Pts, f.Duration, PacketFlags.Key);
        Output(pkt);
    }

    private void Deflate(ref ByteWriter bs, ReadOnlySpan<byte> src, bool final)
    {
        while (true)
        {
            var st = _deflate.Compress(src, _io.AsSpan(_ioFill), out int used, out int written, final);
            if (st == OperationStatus.InvalidData) throw SharpFFException.InvalidData("deflate failed");
            src = src[used..];
            _ioFill += written;
            bool done = final ? st == OperationStatus.Done : src.IsEmpty && _ioFill < IoBuf;
            if (_ioFill == IoBuf || (done && final && _ioFill > 0))
            {
                Chunk(ref bs, 0x49444154, _io.AsSpan(0, _ioFill));
                _ioFill = 0;
            }
            if (done || (!final && src.IsEmpty)) return;
        }
    }

    private void Row(ref ByteWriter bs, ReadOnlySpan<byte> src, ReadOnlySpan<byte> top)
    {
        int n = src.Length, bpp = _bitsPerPixel >> 3, pred = _pred;
        if (top.IsEmpty && pred != 0) pred = 1;
        if (pred != Mixed)
        {
            FilterRow(_crow.AsSpan(1, n), pred, src, top, bpp);
            _crow[0] = (byte)pred;
            Deflate(ref bs, _crow.AsSpan(0, n + 1), false);
            return;
        }
        int best = int.MaxValue;
        for (pred = 0; pred < 5; pred++)
        {
            FilterRow(_crow.AsSpan(1, n), pred, src, top, bpp);
            _crow[0] = (byte)pred;
            int cost = Cost(_crow.AsSpan(0, n + 1));
            if (cost >= best) continue;
            best = cost;
            (_crow, _best) = (_best, _crow);
        }
        Deflate(ref bs, _best.AsSpan(0, n + 1), false);
    }

    private static int Cost(ReadOnlySpan<byte> d)
    {
        int i = 0;
        var sum = Vector256<uint>.Zero;
        while (i <= d.Length - 32)
        {
            // at most 128 per byte and two bytes per lane and step: 255 steps fit in 16 bits
            var s16 = Vector256<ushort>.Zero;
            int end = Math.Min(d.Length - 32, i + 254 * 32);
            for (; i <= end; i += 32)
            {
                var v = Vector256.Abs(Vector256.Create(d.Slice(i, 32)).AsSByte()).AsByte();
                s16 += Vector256.WidenLower(v) + Vector256.WidenUpper(v);
            }
            sum += Vector256.WidenLower(s16) + Vector256.WidenUpper(s16);
        }
        int cost = (int)Vector256.Sum(sum);
        for (; i < d.Length; i++) cost += Math.Abs((int)(sbyte)d[i]);
        return cost;
    }

    private static void Diff(Span<byte> dst, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int n = dst.Length, i = 0;
        a = a[..n];
        b = b[..n];
        for (; i <= n - 32; i += 32) (Vector256.Create(a.Slice(i, 32)) - Vector256.Create(b.Slice(i, 32))).CopyTo(dst.Slice(i, 32));
        for (; i < n; i++) dst[i] = (byte)(a[i] - b[i]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Wide(ReadOnlySpan<byte> s, int i)
    {
        var v = Vector128.Create(s.Slice(i, 16));
        return Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v)).AsInt16();
    }

    private static void FilterRow(Span<byte> dst, int type, ReadOnlySpan<byte> src, ReadOnlySpan<byte> top, int bpp)
    {
        int n = dst.Length, i = 0;
        switch (type)
        {
            case 0: src.CopyTo(dst); break;
            case 1:
                src[..bpp].CopyTo(dst);
                Diff(dst[bpp..], src[bpp..], src);
                break;
            case 2: Diff(dst, src, top); break;
            case 3:
                top = top[..n];
                src = src[..n];
                for (; i < bpp; i++) dst[i] = (byte)(src[i] - (top[i] >> 1));
                for (; i <= n - 32; i += 32)
                {
                    var a = Vector256.Create(src.Slice(i - bpp, 32));
                    var b = Vector256.Create(top.Slice(i, 32));
                    (Vector256.Create(src.Slice(i, 32)) - ((a & b) + ((a ^ b) >>> 1))).CopyTo(dst.Slice(i, 32));
                }
                for (; i < n; i++) dst[i] = (byte)(src[i] - ((src[i - bpp] + top[i]) >> 1));
                break;
            case 4:
                top = top[..n];
                src = src[..n];
                for (; i < bpp; i++) dst[i] = (byte)(src[i] - top[i]);
                for (; i <= n - 16; i += 16)
                {
                    var a = Wide(src, i - bpp);
                    var b = Wide(top, i);
                    var c = Wide(top, i - bpp);
                    var pa = b - c;
                    var pb = a - c;
                    var pc = Vector256.Abs(pa + pb);
                    pa = Vector256.Abs(pa);
                    pb = Vector256.Abs(pb);
                    var min = Vector256.Min(pa, Vector256.Min(pb, pc));
                    var p = Vector256.ConditionalSelect(Vector256.Equals(min, pa), a, Vector256.ConditionalSelect(Vector256.Equals(min, pb), b, c)).AsUInt16();
                    (Vector128.Create(src.Slice(i, 16)) - Vector128.Narrow(p.GetLower(), p.GetUpper())).CopyTo(dst.Slice(i, 16));
                }
                for (; i < n; i++)
                {
                    int a = src[i - bpp], b = top[i], c = top[i - bpp], p = b - c, pc = a - c;
                    int pa = Math.Abs(p), pb = Math.Abs(pc);
                    pc = Math.Abs(p + pc);
                    dst[i] = (byte)(src[i] - (pa <= pb && pa <= pc ? a : pb <= pc ? b : c));
                }
                break;
        }
    }

    private void InterlacedRow(Span<byte> dst, int pass, ReadOnlySpan<byte> src, int w)
    {
        ReadOnlySpan<byte> masks = [0x80, 0x08, 0x88, 0x22, 0xaa, 0x55, 0xff];
        int mask = masks[pass], bpp = _bitsPerPixel >> 3, d = 0;
        if (bpp == 0) dst.Clear();
        for (int x = 0; x < w; x++)
        {
            int j = x & 7;
            if ((mask << j & 0x80) == 0) continue;
            if (bpp == 0)
            {
                dst[d >> 3] |= (byte)((src[x >> 3] >> (7 - j) & 1) << (7 - (d & 7)));
                d++;
            }
            else
            {
                src.Slice(x * bpp, bpp).CopyTo(dst.Slice(d, bpp));
                d += bpp;
            }
        }
    }

    /// <summary>PNG_Q2D for the rational number i of AVMasteringDisplayMetadata.</summary>
    private static long Scaled(ReadOnlySpan<byte> m, int i, int scale) =>
        (long)Math.Round(BinaryPrimitives.ReadInt32LittleEndian(m[(8 * i)..]) / (double)BinaryPrimitives.ReadInt32LittleEndian(m[(8 * i + 4)..]) * scale, MidpointRounding.ToEven);

    /// <summary>The content of the chunk sTER, cLLI or mDCV for side data of this type, also for APNG; its length, or 0.</summary>
    internal static int SideChunk(Frame f, int type, Span<byte> buf)
    {
        byte[]? d = null;
        if (f.SideData is { } list) foreach (var sd in list) if (sd.Type == type) { d = sd.Data; break; }
        if (d is null || d.Length < 8) return 0;
        if (type == PngDecoder.Stereo3d)
        {
            if (d[0] > 1) Log.Warn("Only side-by-side stereo3d flag can be defined within sTER chunk");
            buf[0] = (byte)(~d[4] & 1);
            return d[0] == 1 ? 1 : 0;
        }
        if (type == PngDecoder.ContentLight)
        {
            for (int i = 0; i < 8; i += 4) BinaryPrimitives.WriteUInt32BigEndian(buf[i..], BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(i)) * 10000);
            return 8;
        }
        if (d.Length < 88 || d[80] == 0 || d[84] == 0) return 0;
        for (int i = 0; i < 8; i++) BinaryPrimitives.WriteUInt16BigEndian(buf[(2 * i)..], (ushort)Scaled(d, i, 50000));
        BinaryPrimitives.WriteUInt32BigEndian(buf[16..], (uint)Scaled(d, 9, 10000));
        BinaryPrimitives.WriteUInt32BigEndian(buf[20..], (uint)Scaled(d, 8, 10000));
        return 24;
    }

    private void Headers(ref ByteWriter bs, Frame f, SideData? icc, byte[]? exif)
    {
        Span<byte> buf = stackalloc byte[1024];
        BinaryPrimitives.WriteInt32BigEndian(buf, f.Width);
        BinaryPrimitives.WriteInt32BigEndian(buf[4..], f.Height);
        (buf[8], buf[9], buf[10], buf[11], buf[12]) = ((byte)_bitDepth, (byte)_colorType, 0, 0, (byte)(_progressive ? 1 : 0));
        Chunk(ref bs, 0x49484452, buf[..13]);
        BinaryPrimitives.WriteInt32BigEndian(buf, _dpm != 0 ? _dpm : Par.SampleAspectRatio.Num);
        BinaryPrimitives.WriteInt32BigEndian(buf[4..], _dpm != 0 ? _dpm : Par.SampleAspectRatio.Den);
        buf[8] = (byte)(_dpm != 0 ? 1 : 0);
        Chunk(ref bs, 0x70485973, buf[..9]);
        if (SideChunk(f, PngDecoder.Stereo3d, buf) is > 0 and var stereo) Chunk(ref bs, 0x73544552, buf[..stereo]);
        if (exif is not null) Chunk(ref bs, 0x65584966, exif);
        if (icc is { Data.Length: > 0 })
        {
            int len = bs.Position;
            bs.BE32(0);
            bs.BE32(0x69434350);
            bs.Write(Encoding.Latin1.GetBytes(icc.Name is not { Length: > 0 } name ? "icc" : name.Length > 79 ? name[..79] : name));
            bs.BE16(0);
            _deflate.Reset();
            if (_deflate.Compress(icc.Data, bs.Rest, out _, out int n, true) != OperationStatus.Done) throw SharpFFException.InvalidData("deflate failed");
            bs.Position += n;
            BinaryPrimitives.WriteInt32BigEndian(bs.Written[len..], bs.Position - len - 8);
            bs.BE32(~Crc.Crc32IeeeLe.Update(~0u, bs.Written[(len + 4)..]));
        }
        if (f.ColorPrimaries == 1 && f.ColorTransfer == 13)
        {
            buf[0] = 1;
            Chunk(ref bs, 0x73524742, buf[..1]);
        }
        else if (f.ColorTransfer != 2 && icc is null)
        {
            (buf[0], buf[1], buf[2], buf[3]) = ((byte)f.ColorPrimaries, (byte)f.ColorTransfer, 0, (byte)(f.ColorRange == ColorRange.Mpeg ? 0 : 1));
            Chunk(ref bs, 0x63494350, buf[..4]);
        }
        if (SideChunk(f, PngDecoder.ContentLight, buf) is > 0 and var light) Chunk(ref bs, 0x634C4C49, buf[..light]);
        if (SideChunk(f, PngDecoder.MasteringDisplay, buf) is > 0 and var mastering) Chunk(ref bs, 0x6D444356, buf[..mastering]);
        var chrm = PngDecoder.Chromaticities(f.ColorPrimaries);
        if (!chrm.IsEmpty)
        {
            for (int i = 0; i < 8; i++) BinaryPrimitives.WriteInt32BigEndian(buf[(4 * i)..], chrm[i]);
            Chunk(ref bs, 0x6348524D, buf[..32]);
        }
        int gamma = f.ColorTransfer switch { 1 or 6 or 7 or 12 or 14 or 15 or 4 or 13 or 256 => 45455, 5 => 35714, 8 => 100000, 17 => 38462, _ => 0 };
        if (gamma != 0)
        {
            BinaryPrimitives.WriteInt32BigEndian(buf, gamma);
            Chunk(ref bs, 0x67414D41, buf[..4]);
        }
        int raw = Par.BitsPerRawSample;
        if (raw > 0 && raw < (_colorType == 3 ? 8 : _bitDepth))
        {
            int len = _colorType == 3 ? 3 : PngDsp.Channels(_colorType);
            buf[..len].Fill((byte)raw);
            Chunk(ref bs, 0x73424954, buf[..len]);
        }
        if (_colorType != 3) return;
        var pal = f.Row(1, 0, 1024);
        bool alpha = false;
        for (int i = 0; i < 256; i++)
        {
            (buf[3 * i], buf[3 * i + 1], buf[3 * i + 2], buf[768 + i]) = (pal[4 * i + 2], pal[4 * i + 1], pal[4 * i], pal[4 * i + 3]);
            alpha |= pal[4 * i + 3] != 255;
        }
        Chunk(ref bs, 0x504C5445, buf[..768]);
        if (alpha) Chunk(ref bs, 0x74524E53, buf[768..]);
    }
}
