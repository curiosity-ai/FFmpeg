// Port of libavcodec/mjpegenc.c, mjpegenc_common.c and the intra path of mpegvideo_enc.c with x86/mpegvideoenc_template.c (LGPL-2.1-or-later).
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.Dsp;
using FFmpeg.Util;

namespace FFmpeg.Codec.Mjpeg;

/// <summary>Baseline JPEG encoder with a constant quantiser (-q:v); the bit rate control of mpegvideo is not implemented.</summary>
internal sealed class MjpegEncoder : Encoder
{
    public static readonly PixelFormat[] Formats =
        [PixelFormat.Yuvj420p, PixelFormat.Yuvj422p, PixelFormat.Yuvj444p, PixelFormat.Yuv420p, PixelFormat.Yuv422p, PixelFormat.Yuv444p];
    private const int DefaultQuantiser = 4, MaxLevel = 1023, IccSideData = 15, QualityStats = 8, IccChunk = 65535 - 16;

    private static ReadOnlySpan<byte> DefaultMatrix =>
    [
        8, 16, 19, 22, 26, 27, 29, 34, 16, 16, 22, 24, 27, 29, 34, 37, 19, 22, 26, 27, 29, 34, 34, 38, 22, 22, 26, 27, 29, 34, 37, 40,
        22, 26, 27, 29, 32, 35, 40, 48, 26, 27, 29, 32, 35, 40, 48, 58, 26, 27, 29, 34, 38, 46, 56, 69, 27, 29, 35, 38, 46, 56, 69, 83,
    ];
    private static readonly byte[] s_inverseZigZag = Invert();

    private static byte[] Invert()
    {
        var r = new byte[64];
        for (int i = 0; i < 64; i++) r[JpegTables.ZigZag[i]] = (byte)i;
        return r;
    }

    private readonly bool _optimal, _limitedRange;
    private readonly int _hs, _vs;
    private readonly byte[] _matrix = new byte[64];
    private readonly short[] _qmat = new short[64], _bias = new short[64];
    private readonly int[] _lastDc = new int[3];
    private readonly byte[] _stats = new byte[8]; // AV_PKT_DATA_QUALITY_STATS: lambda, picture type I, no error sums

    // coded symbols: bits 0-15 = extra bits, 16-23 = code (run << 4 | size), 24 = chroma, 25 = AC
    private uint[] _symbols = [];
    private int _symbolCount;
    private readonly int[] _histogram = new int[1024];
    private readonly uint[] _codes = new uint[1024]; // length | code << 8
    private readonly byte[][] _bits = [new byte[16], new byte[16], new byte[16], new byte[16]], _values = [new byte[256], new byte[256], new byte[256], new byte[256]];
    private readonly int[] _valueCount = new int[4];
    private readonly MjpegHuffmanBuilder _builder = new();

    public MjpegEncoder(CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o)
    {
        if (par.Width > 65500 || par.Height > 65500) throw FFmpegException.InvalidArgument("JPEG does not support resolutions above 65500x65500");
        if (o.GetInt("trellis", 0) != 0) throw FFmpegException.NotSupported("trellis quantisation");
        _optimal = o.GetValueOrDefault("huffman", "optimal") switch
        {
            "optimal" or "1" => true,
            "default" or "0" => false,
            var s => throw FFmpegException.InvalidArgument($"huffman: {s}"),
        };
        double q = o.GetDouble("q", o.GetDouble("qscale", -1));
        if (q < 0)
        {
            Log.Write(LogLevel.Warning, $"mjpeg: rate control is not implemented, using -q:v {DefaultQuantiser}");
            q = DefaultQuantiser;
        }
        int qmin = o.GetInt("qmin", 2), qmax = o.GetInt("qmax", 31);
        if (qmin > qmax || qmin <= 0) throw FFmpegException.InvalidArgument("qmin and or qmax are invalid, they must be 0 < min <= max");
        BinaryPrimitives.WriteInt32LittleEndian(_stats, (int)(118 * q));
        _stats[4] = 1;
        int qscale = (int)Math.Clamp(((long)(118 * q) * 139 + 128 * 64) >> 14, qmin, qmax);
        for (int i = 0; i < 64; i++)
        {
            _matrix[i] = i == 0 ? (byte)8 : MathUtil.ClipUInt8(DefaultMatrix[i] * qscale >> 3);
            int m = (2 << 16) / (16 * _matrix[i]);
            _qmat[i] = (short)m;
            _bias[i] = (short)((96 * 256 + (m >> 1)) / m);
        }
        var d = PixelFormats.Get(par.PixelFormat);
        (_hs, _vs) = (d.Log2ChromaW, d.Log2ChromaH);
        bool j = par.PixelFormat is PixelFormat.Yuvj420p or PixelFormat.Yuvj422p or PixelFormat.Yuvj444p;
        _limitedRange = !j && par.ColorRange != ColorRange.Jpeg || par.ColorRange == ColorRange.Mpeg;
        if (_optimal) return;
        SetTable(0, JpegTables.BitsDcLuma, JpegTables.ValDc);
        SetTable(1, JpegTables.BitsDcChroma, JpegTables.ValDc);
        SetTable(2, JpegTables.BitsAcLuma, JpegTables.ValAcLuma);
        SetTable(3, JpegTables.BitsAcChroma, JpegTables.ValAcChroma);
    }

    protected override void Dispose(bool disposing)
    {
        if (_symbols.Length != 0) ArrayPool<uint>.Shared.Return(_symbols);
        _symbols = [];
        base.Dispose(disposing);
    }

    private void SetTable(int t, ReadOnlySpan<byte> bits, ReadOnlySpan<byte> values)
    {
        bits.CopyTo(_bits[t]);
        values.CopyTo(_values[t]);
        BuildCodes(t);
    }

    /// <summary>ff_mjpeg_build_huffman_codes.</summary>
    private void BuildCodes(int t)
    {
        int k = 0, code = 0;
        for (int len = 1; len <= 16; len++, code <<= 1)
            for (int i = _bits[t][len - 1]; i > 0; i--) _codes[t << 8 | _values[t][k++]] = (uint)(len | code++ << 8);
        _valueCount[t] = k;
    }

    protected override void Encode(Frame f)
    {
        (int w, int h) = (Par.Width, Par.Height);
        if (f.PixelFormat != Par.PixelFormat || f.Width != w || f.Height != h) throw FFmpegException.InvalidArgument("mjpeg: the frame geometry changed");
        _histogram.AsSpan().Clear();
        _symbolCount = 0;
        _lastDc.AsSpan().Fill(128);
        CollectSymbols(f, w, h);
        if (_optimal)
            for (int t = 0; t < 4; t++)
            {
                _builder.Build(_histogram.AsSpan(t << 8, 256), _bits[t], _values[t]);
                BuildCodes(t);
            }

        long bits = 0;
        for (int i = 0; i < 1024; i++) bits += (long)_histogram[i] * ((_codes[i] & 0xFF) + (i & 15));
        int size = checked((int)((bits + 7) >> 3));
        byte[] scan = ArrayPool<byte>.Shared.Rent(size + 8);
        WriteSymbols(scan);
        ReadOnlySpan<byte> data = scan.AsSpan(0, size);
        byte[]? icc = f.SideData?.Find(static s => s.Type == IccSideData)?.Data;
        if (icc is { Length: > 255 * IccChunk }) throw FFmpegException.InvalidData("ICC profile too large for JPEG");
        int extra = icc is null ? 0 : icc.Length + 18 * (icc.Length / IccChunk + 1);
        var pkt = NewPacket();
        var o = pkt.Alloc(checked(2048 + extra + size + data.Count((byte)0xFF)));
        int p = WriteHeader(o, icc, w, h);
        // ff_mjpeg_escape_FF
        while (true)
        {
            int i = data.IndexOf((byte)0xFF);
            if (i < 0) break;
            data[..(i + 1)].CopyTo(o[p..]);
            p += i + 1;
            o[p++] = 0;
            data = data[(i + 1)..];
        }
        data.CopyTo(o[p..]);
        p += data.Length;
        ArrayPool<byte>.Shared.Return(scan);
        BinaryPrimitives.WriteUInt16BigEndian(o[p..], 0xFFD9);
        pkt.Shrink(p + 2);
        (pkt.Pts, pkt.Dts, pkt.Duration, pkt.Flags) = (f.Pts, f.Pts, f.Duration, PacketFlags.Key);
        pkt.SetSideData(QualityStats, _stats);
        Output(pkt);
    }

    // ---------------------------------------------------------------- headers

    /// <summary>ff_mjpeg_encode_picture_header.</summary>
    private int WriteHeader(Span<byte> o, byte[]? icc, int w, int h)
    {
        int p = 0;
        void Put(Span<byte> d, ReadOnlySpan<byte> s) { s.CopyTo(d[p..]); p += s.Length; }
        void Put16(Span<byte> d, int v) { BinaryPrimitives.WriteUInt16BigEndian(d[p..], (ushort)v); p += 2; }

        Put16(o, 0xFFD8);
        var sar = Par.SampleAspectRatio;
        if (sar.Num > 0 && sar.Den > 0)
        {
            if (sar.Num > 65535 || sar.Den > 65535) Rational.Reduce(out sar, sar.Num, sar.Den, 65535);
            Put(o, [0xFF, 0xE0, 0, 16, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 2, 0]);
            Put16(o, sar.Num);
            Put16(o, sar.Den);
            Put16(o, 0);
        }
        if (icc is { Length: > 0 })
        {
            int chunks = (icc.Length + IccChunk - 1) / IccChunk;
            for (int i = 0; i < chunks; i++)
            {
                var part = icc.AsSpan(i * IccChunk, Math.Min(IccChunk, icc.Length - i * IccChunk));
                Put16(o, 0xFFE2);
                Put16(o, part.Length + 16);
                Put(o, "ICC_PROFILE\0"u8);
                Put(o, [(byte)(i + 1), (byte)chunks]);
                Put(o, part);
            }
        }
        if (_limitedRange) Put(o, [0xFF, 0xFE, 0, 12, .. "CS=ITU601\0"u8]);
        Put(o, [0xFF, 0xDB, 0, 67, 0]);
        foreach (byte z in JpegTables.ZigZag) o[p++] = _matrix[z];
        Put16(o, 0xFFC4);
        int at = p;
        p += 2;
        for (int t = 0; t < 4; t++)
        {
            o[p++] = (byte)((t & 2) << 3 | t & 1);
            Put(o, _bits[t]);
            Put(o, _values[t].AsSpan(0, _valueCount[t]));
        }
        BinaryPrimitives.WriteUInt16BigEndian(o[at..], (ushort)(p - at));
        Put16(o, 0xFFC0);
        Put(o, [0, 17, 8]);
        Put16(o, h);
        Put16(o, w);
        byte luma = (byte)((_hs + 1) << 4 | (_vs + 1));
        Put(o, [3, 1, luma, 0, 2, 0x11, 0, 3, 0x11, 0]);
        Put(o, [0xFF, 0xDA, 0, 12, 3, 1, 0, 2, 0x11, 3, 0x11, 0, 63, 0]);
        return p;
    }

    /// <summary>mjpeg_encode_picture_frame, padded with ones; scan has 8 spare bytes.</summary>
    private void WriteSymbols(Span<byte> scan)
    {
        ulong acc = 0;
        int n = 0, p = 0;
        ReadOnlySpan<uint> codes = _codes.AsSpan(0, 1024);
        foreach (uint s in _symbols.AsSpan(0, _symbolCount))
        {
            uint c = codes[(int)(s >> 16) & 1023];
            int extra = (int)(s >> 16) & 15, len = (int)(c & 0xFF) + extra;
            acc = acc << len | (c >> 8) << extra | s & 0xFFFF;
            n += len;
            if (n >= 32)
            {
                n -= 32;
                BinaryPrimitives.WriteUInt32BigEndian(scan[p..], (uint)(acc >> n));
                p += 4;
            }
        }
        acc = acc << (32 - n) | uint.MaxValue >> n;
        BinaryPrimitives.WriteUInt32BigEndian(scan[p..], (uint)acc);
    }

    // ---------------------------------------------------------------- transform, quantisation

    private void CollectSymbols(Frame f, int w, int h)
    {
        int mcuW = 8 << _hs, mcuH = 8 << _vs, cw = MathUtil.CeilRShift(w, _hs), ch = MathUtil.CeilRShift(h, _vs);
        // every MCU row is coded from whole macroblocks of 16 pixels, except that a missing right half is left out in 4:4:4
        int mbW = (w + mcuW - 1) / mcuW, mbH = (h + mcuH - 1) / mcuH, blocks = (1 << (_hs + _vs)) + 2;
        ReadOnlySpan<byte> y = f.Data(0), cb = f.Data(1), cr = f.Data(2);
        int sy = f.Stride(0), scb = f.Stride(1), scr = f.Stride(2);
        for (int my = 0; my < mbH; my++)
        {
            int need = _symbolCount + mbW * blocks * 66;
            if (_symbols.Length < need) Grow(need);
            for (int mx = 0; mx < mbW; mx++)
            {
                for (int v = 0; v <= _vs; v++)
                    for (int u = 0; u <= _hs; u++) Block(y, sy, mcuW * mx + 8 * u, mcuH * my + 8 * v, w, h, 0);
                Block(cb, scb, 8 * mx, 8 * my, cw, ch, 1);
                Block(cr, scr, 8 * mx, 8 * my, cw, ch, 2);
            }
        }
    }

    private void Grow(int need)
    {
        var n = ArrayPool<uint>.Shared.Rent(Math.Max(need, _symbols.Length * 2));
        _symbols.AsSpan(0, _symbolCount).CopyTo(n);
        if (_symbols.Length != 0) ArrayPool<uint>.Shared.Return(_symbols);
        _symbols = n;
    }

    private void Block(ReadOnlySpan<byte> src, int stride, int x, int y, int w, int h, int component)
    {
        if (x + 8 <= w && y + 8 <= h) Block(src[(y * stride + x)..], stride, component);
        else
        {
            Span<byte> edge = stackalloc byte[64]; // emulated_edge_mc
            for (int i = 0; i < 64; i++) edge[i] = src[Math.Min(y + (i >> 3), h - 1) * stride + Math.Min(x + (i & 7), w - 1)];
            Block(edge, 8, component);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> TwoRows(ReadOnlySpan<byte> s, int y, int stride) => Avx2.ConvertToVector256Int16(Vector128.Create(
        BinaryPrimitives.ReadUInt64LittleEndian(s[(y * stride)..]), BinaryPrimitives.ReadUInt64LittleEndian(s[((y + 1) * stride)..])).AsByte());

    /// <summary>dct_quantize (without the DC term) for two rows.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Quantise(Vector256<short> v, ReadOnlySpan<short> qmat, ReadOnlySpan<short> bias)
    {
        var a = Avx2.MultiplyHigh(Avx2.AddSaturate(Avx2.Abs(v), Vector256.Create(bias).AsUInt16()).AsInt16(), Vector256.Create(qmat));
        return Avx2.Sign(Vector256.Min(a, Vector256.Create((short)MaxLevel)), v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint NonZero(Vector256<short> a, Vector256<short> b) =>
        ~Vector256.Equals(Avx2.Permute4x64(Avx2.PackSignedSaturate(a, b).AsInt64(), 0xD8).AsSByte(), default).ExtractMostSignificantBits();

    private void Block(ReadOnlySpan<byte> src, int stride, int component)
    {
        Span<short> block = stackalloc short[64];
        ulong natural;
        int dc;
        if (Avx2.IsSupported)
        {
            Vector256<short> r01 = TwoRows(src, 0, stride), r23 = TwoRows(src, 2, stride), r45 = TwoRows(src, 4, stride), r67 = TwoRows(src, 6, stride);
            FdctSse2.TransformAvx2(ref r01, ref r23, ref r45, ref r67);
            dc = r01.GetElement(0);
            ReadOnlySpan<short> m = _qmat.AsSpan(0, 64), b = _bias.AsSpan(0, 64);
            r01 = Quantise(r01, m[..16], b[..16]);
            r23 = Quantise(r23, m.Slice(16, 16), b.Slice(16, 16));
            r45 = Quantise(r45, m.Slice(32, 16), b.Slice(32, 16));
            r67 = Quantise(r67, m.Slice(48, 16), b.Slice(48, 16));
            natural = NonZero(r01, r23) | (ulong)NonZero(r45, r67) << 32;
            r01.CopyTo(block);
            r23.CopyTo(block[16..]);
            r45.CopyTo(block[32..]);
            r67.CopyTo(block[48..]);
        }
        else
        {
            for (int i = 0; i < 64; i++) block[i] = src[(i >> 3) * stride + (i & 7)];
            FdctSse2.Transform(block);
            dc = block[0];
            natural = 0;
            for (int i = 0; i < 64; i++)
            {
                int level = Math.Min((Math.Abs((int)block[i]) + _bias[i]) * _qmat[i] >> 16, MaxLevel);
                if (level != 0) natural |= 1UL << i;
                block[i] = (short)(block[i] < 0 ? -level : level);
            }
        }
        dc = ((dc >> 2) + 8) >> 4;

        // record_block
        Span<uint> symbols = _symbols.AsSpan(_symbolCount, 66);
        Span<int> histogram = _histogram.AsSpan(0, 1024);
        uint chroma = component == 0 ? 0 : 1u << 24;
        int n = 0;
        uint s = Symbol(dc - _lastDc[component], 0) | chroma;
        _lastDc[component] = dc;
        histogram[(int)(s >> 16) & 1023]++;
        symbols[n++] = s;
        chroma |= 1u << 25;

        ReadOnlySpan<byte> inverse = s_inverseZigZag.AsSpan(0, 64), scan = JpegTables.ZigZag;
        ulong zigzag = 0;
        for (natural &= ~1UL; natural != 0; natural &= natural - 1) zigzag |= 1UL << inverse[BitOperations.TrailingZeroCount(natural)];
        bool full = zigzag >> 63 != 0;
        int last = 0;
        for (; zigzag != 0; zigzag &= zigzag - 1)
        {
            int i = BitOperations.TrailingZeroCount(zigzag), run = i - last - 1;
            last = i;
            while (run >= 16)
            {
                s = 0xF0u << 16 | chroma;
                histogram[(int)(s >> 16) & 1023]++;
                symbols[n++] = s;
                run -= 16;
            }
            s = Symbol(block[scan[i & 63]], run) | chroma;
            histogram[(int)(s >> 16) & 1023]++;
            symbols[n++] = s;
        }
        if (!full)
        {
            histogram[(int)(chroma >> 16) & 1023]++;
            symbols[n++] = chroma;
        }
        _symbolCount += n;
    }

    /// <summary>mjpeg_encode_coef.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Symbol(int val, int run)
    {
        int size = 32 - BitOperations.LeadingZeroCount((uint)Math.Abs(val));
        return (uint)((run << 4 | size) << 16 | (val + (val >> 31)) & ((1 << size) - 1));
    }
}
