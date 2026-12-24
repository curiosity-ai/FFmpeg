// Port of libavfilter/vf_mcdeint.c and vf_uspp.c (GPL-2.0-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec;
using FFmpeg.Codec.MpegEncode;
using FFmpeg.Codec.Snow;
using FFmpeg.Util;

namespace FFmpeg.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterDenoiseLast()
    {
        Add("mcdeint", static () => new McDeintFilter());
        Add("uspp", static () => new UsppFilter());
        RegisterDenoiseFinal();
    }

    static partial void RegisterDenoiseFinal();
}

/// <summary>Motion compensating deinterlacer: the Snow encoder predicts the missing field from the last output.</summary>
public sealed class McDeintFilter : VideoFilter
{
    private SnowEncoder? _encoder;
    private int _parity, _quality;

    protected internal override void QueryFormats() => SetFormats([(int)PixelFormat.Yuv420p, (int)PixelFormat.Yuv444p]);

    protected internal override void ConfigureOutput(Link o)
    {
        (_parity, _quality) = (Options.I("parity"), unchecked(Options.I("qp") * 118));
        int mode = Options.I("mode");
        var c = new CodecOptions { ["q"] = "0.01", ["g"] = "2147483647", ["cmp"] = "sad", ["subcmp"] = "sad", ["mbcmp"] = "sse", ["memc_only"] = "1", ["no_bitstream"] = "1", ["flags"] = mode > 0 ? "qpel+mv4" : "qpel" };
        if (mode > 0) c["dia_size"] = "2";
        if (mode > 1) c["motion_est"] = "iter";
        if (mode > 2) c["refs"] = "3";
        _encoder?.Dispose();
        _encoder = new(new() { Width = In.Width, Height = In.Height, PixelFormat = In.PixelFormat }, new(1, 25), c);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewVideo(In);
        o.CopyProps(f);
        // the picture stays the reference of the encoder, and so do the changes made here
        var r = _encoder!.Reconstruct(f, _quality);
        for (int p = 0; p < 3; p++)
        {
            int w = PlaneW(p), h = PlaneH(p), stride = r.Stride(p);
            var filtered = r.B.AsSpan(r.Plane(p));
            for (int y = 0; y < h; y++)
            {
                if (((y ^ _parity) & 1) == 0) continue;
                var row = filtered.Slice(y * stride, w);
                if (y > 0 && y < h - 1) Row(row, filtered.Slice((y - 1) * stride, w), filtered.Slice((y + 1) * stride, w), f.Row(p, y - 1, w), f.Row(p, y + 1, w));
                row.CopyTo(o.Row(p, y, w));
            }
            for (int y = 0; y < h; y++)
            {
                if (((y ^ _parity) & 1) != 0) continue;
                f.Row(p, y, w).CopyTo(filtered[(y * stride)..]);
                f.Row(p, y, w).CopyTo(o.Row(p, y, w));
            }
        }
        _parity ^= 1;
        Graph.Recycle(f);
        Send(0, o);
    }

    private static void Row(Span<byte> d, ReadOnlySpan<byte> up, ReadOnlySpan<byte> down, ReadOnlySpan<byte> above, ReadOnlySpan<byte> below)
    {
        int last = d.Length - 1;
        up = up[..d.Length];
        down = down[..d.Length];
        above = above[..d.Length];
        below = below[..d.Length];
        for (int x = 0; x < d.Length; x++)
        {
            if (x == 3) x = RowVectors(d, up, down, above, below, x);
            if (x >= d.Length) break;
            int best = 0, score = (x < 3 || x > last - 3 ? EdgeScore(above, below, x, 0) : Score(above, below, x, 0)) - 1;
            for (int direction = -1; direction <= 1; direction += 2)
                for (int j = direction; j is >= -2 and <= 2; j += direction)
                {
                    int s = x < 3 || x > last - 3 ? EdgeScore(above, below, x, j) : Score(above, below, x, j);
                    if (s >= score) break;
                    (best, score) = (j, s);
                }
            int a = Math.Clamp(x + best, 0, last), b = Math.Clamp(x - best, 0, last), d0 = up[a] - above[a], d1 = down[b] - below[b], v = d[x];
            int half = Math.Abs(Math.Abs(d0) - Math.Abs(d1)) / 2;
            if (d0 + d1 > 0) v -= (d0 + d1 - half) / 2;
            else v -= (d0 + d1 + half) / 2;
            d[x] = (byte)Math.Clamp(v, 0, 255);
        }
    }

    /// <summary>The same for sixteen pixels at a time, away from the edges. Returns the next pixel.</summary>
    private static int RowVectors(Span<byte> d, ReadOnlySpan<byte> up, ReadOnlySpan<byte> down, ReadOnlySpan<byte> above, ReadOnlySpan<byte> below, int x)
    {
        for (; x + 19 <= d.Length; x += 16)
        {
            ReadOnlySpan<byte> a = above.Slice(x - 3, 22), b = below.Slice(x - 3, 22), u = up.Slice(x - 3, 22), w = down.Slice(x - 3, 22);
            var score = Sum(a, b, 0) - Vector256<short>.One;
            Vector256<short> d0 = Difference(u, a, 0), d1 = Difference(w, b, 0);
            var any = Better(u, w, a, b, -1, Vector256<short>.AllBitsSet, ref score, ref d0, ref d1);
            Better(u, w, a, b, -2, any, ref score, ref d0, ref d1);
            any = Better(u, w, a, b, 1, Vector256<short>.AllBitsSet, ref score, ref d0, ref d1);
            Better(u, w, a, b, 2, any, ref score, ref d0, ref d1);
            Vector256<short> sum = d0 + d1, half = Vector256.Abs(Vector256.Abs(d0) - Vector256.Abs(d1)) >> 1, sign = Vector256.GreaterThan(sum, default);
            // sum - half where the sum is positive, else sum + half; then half of that, rounded towards zero
            sum += (half ^ sign) - sign;
            sum = (sum - (sum >> 15)) >> 1;
            var v = Vector256.Min(Vector256.Max(Widen(d, x) - sum, default), Vector256.Create((short)255));
            Vector128.Narrow(v.GetLower().AsUInt16(), v.GetUpper().AsUInt16()).CopyTo(d.Slice(x, 16));
        }
        return x;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<short> Widen(ReadOnlySpan<byte> s, int i)
        {
            var v = Vector128.Create(s.Slice(i, 16));
            return Avx2.IsSupported ? Avx2.ConvertToVector256Int16(v) : Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v)).AsInt16();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<short> Difference(ReadOnlySpan<byte> p, ReadOnlySpan<byte> q, int j) => Widen(p, 3 + j) - Widen(q, 3 + j);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<short> Sum(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int j) => Vector256.Abs(Widen(a, 2 + j) - Widen(b, 2 - j)) + Vector256.Abs(Widen(a, 3 + j) - Widen(b, 3 - j)) + Vector256.Abs(Widen(a, 4 + j) - Widen(b, 4 - j));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<short> Better(ReadOnlySpan<byte> u, ReadOnlySpan<byte> w, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int j, Vector256<short> where, ref Vector256<short> score, ref Vector256<short> d0, ref Vector256<short> d1)
        {
            var s = Sum(a, b, j);
            where &= Vector256.LessThan(s, score);
            score = Vector256.ConditionalSelect(where, s, score);
            d0 = Vector256.ConditionalSelect(where, Difference(u, a, j), d0);
            d1 = Vector256.ConditionalSelect(where, Difference(w, b, -j), d1);
            return where;
        }
    }

    private static int Score(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int x, int j)
    {
        a = a.Slice(x + j - 1, 3);
        b = b.Slice(x - j - 1, 3);
        return Math.Abs(a[0] - b[0]) + Math.Abs(a[1] - b[1]) + Math.Abs(a[2] - b[2]);
    }

    private static int EdgeScore(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int x, int j)
    {
        int last = a.Length - 1, sum = 0;
        for (int k = -1; k <= 1; k++) sum += Math.Abs(a[Math.Clamp(x + k + j, 0, last)] - b[Math.Clamp(x + k - j, 0, last)]);
        return sum;
    }

    public override void Dispose() => _encoder?.Dispose();
}

/// <summary>Ultra simple postprocessing: the mean of the picture coded at up to 256 positions by as many encoders.</summary>
public sealed class UsppFilter : VideoFilter
{
    private const int Block = 16;
    private QpTable _table = new(), _nonB = new();
    private SnowEncoder[] _snow = [];
    /// <summary>Encoders of other codecs, which need a decoder to show their result.</summary>
    private (Encoder Encoder, Decoder Decoder)[] _coders = [];
    private readonly Frame _window = new(), _decoded = new();
    private readonly Packet _packet = new();
    private int _count;
    private readonly ushort[][] _sums = [[], [], []];
    private Frame? _padded;
    private int _qp;

    /// <summary>x and y nibbles; the entries for count positions start at count - 1.</summary>
    private static ReadOnlySpan<byte> Offsets =>
    [
        0x00, 0x00, 0x88, 0x00, 0x44, 0xC8, 0x8C, 0x00, 0xA2, 0x44, 0xE6, 0x88, 0x2A, 0xCC, 0x6E, 0x00, 0xA2, 0x44, 0xE6, 0x88, 0x2A, 0xCC, 0x6E, 0x51, 0xF3, 0x95, 0x37, 0xD9, 0x7B, 0x1D, 0xBF, 0x00,
        0x80, 0x08, 0x88, 0x51, 0xD1, 0x59, 0xD9, 0x22, 0xA2, 0x2A, 0xAA, 0x73, 0xF3, 0x7B, 0xFB, 0x44, 0xC4, 0x4C, 0xCC, 0x15, 0x95, 0x1D, 0x9D, 0x66, 0xE6, 0x6E, 0xEE, 0x37, 0xB7, 0x3F, 0xBF, 0x00,
        0x80, 0x08, 0x88, 0x40, 0xC0, 0x48, 0xC8, 0x11, 0x91, 0x19, 0x99, 0x51, 0xD1, 0x59, 0xD9, 0x32, 0xB2, 0x3A, 0xBA, 0x72, 0xF2, 0x7A, 0xFA, 0x23, 0xA3, 0x2B, 0xAB, 0x63, 0xE3, 0x6B, 0xEB, 0x04,
        0x84, 0x0C, 0x8C, 0x44, 0xC4, 0x4C, 0xCC, 0x15, 0x95, 0x1D, 0x9D, 0x55, 0xD5, 0x5D, 0xDD, 0x36, 0xB6, 0x3E, 0xBE, 0x76, 0xF6, 0x7E, 0xFE, 0x27, 0xA7, 0x2F, 0xAF, 0x67, 0xE7, 0x6F, 0xEF, 0x00,
        0x80, 0x08, 0x88, 0x02, 0x82, 0x0A, 0x8A, 0x04, 0x84, 0x0C, 0x8C, 0x06, 0x86, 0x0E, 0x8E, 0x11, 0x91, 0x19, 0x99, 0x13, 0x93, 0x1B, 0x9B, 0x15, 0x95, 0x1D, 0x9D, 0x17, 0x97, 0x1F, 0x9F, 0x20,
        0xA0, 0x28, 0xA8, 0x22, 0xA2, 0x2A, 0xAA, 0x24, 0xA4, 0x2C, 0xAC, 0x26, 0xA6, 0x2E, 0xAE, 0x31, 0xB1, 0x39, 0xB9, 0x33, 0xB3, 0x3B, 0xBB, 0x35, 0xB5, 0x3D, 0xBD, 0x37, 0xB7, 0x3F, 0xBF, 0x40,
        0xC0, 0x48, 0xC8, 0x42, 0xC2, 0x4A, 0xCA, 0x44, 0xC4, 0x4C, 0xCC, 0x46, 0xC6, 0x4E, 0xCE, 0x51, 0xD1, 0x59, 0xD9, 0x53, 0xD3, 0x5B, 0xDB, 0x55, 0xD5, 0x5D, 0xDD, 0x57, 0xD7, 0x5F, 0xDF, 0x60,
        0xE0, 0x68, 0xE8, 0x62, 0xE2, 0x6A, 0xEA, 0x64, 0xE4, 0x6C, 0xEC, 0x66, 0xE6, 0x6E, 0xEE, 0x71, 0xF1, 0x79, 0xF9, 0x73, 0xF3, 0x7B, 0xFB, 0x75, 0xF5, 0x7D, 0xFD, 0x77, 0xF7, 0x7F, 0xFF, 0x00,
        0x80, 0x08, 0x88, 0x44, 0xC4, 0x4C, 0xCC, 0x04, 0x84, 0x0C, 0x8C, 0x40, 0xC0, 0x48, 0xC8, 0x22, 0xA2, 0x2A, 0xAA, 0x66, 0xE6, 0x6E, 0xEE, 0x26, 0xA6, 0x2E, 0xAE, 0x62, 0xE2, 0x6A, 0xEA, 0x02,
        0x82, 0x0A, 0x8A, 0x46, 0xC6, 0x4E, 0xCE, 0x06, 0x86, 0x0E, 0x8E, 0x42, 0xC2, 0x4A, 0xCA, 0x20, 0xA0, 0x28, 0xA8, 0x64, 0xE4, 0x6C, 0xEC, 0x24, 0xA4, 0x2C, 0xAC, 0x60, 0xE0, 0x68, 0xE8, 0x11,
        0x91, 0x19, 0x99, 0x55, 0xD5, 0x5D, 0xDD, 0x15, 0x95, 0x1D, 0x9D, 0x51, 0xD1, 0x59, 0xD9, 0x33, 0xB3, 0x3B, 0xBB, 0x77, 0xF7, 0x7F, 0xFF, 0x37, 0xB7, 0x3F, 0xBF, 0x73, 0xF3, 0x7B, 0xFB, 0x13,
        0x93, 0x1B, 0x9B, 0x57, 0xD7, 0x5F, 0xDF, 0x17, 0x97, 0x1F, 0x9F, 0x53, 0xD3, 0x5B, 0xDB, 0x31, 0xB1, 0x39, 0xB9, 0x75, 0xF5, 0x7D, 0xFD, 0x35, 0xB5, 0x3D, 0xBD, 0x71, 0xF1, 0x79, 0xF9, 0x01,
        0x81, 0x09, 0x89, 0x45, 0xC5, 0x4D, 0xCD, 0x05, 0x85, 0x0D, 0x8D, 0x41, 0xC1, 0x49, 0xC9, 0x23, 0xA3, 0x2B, 0xAB, 0x67, 0xE7, 0x6F, 0xEF, 0x27, 0xA7, 0x2F, 0xAF, 0x63, 0xE3, 0x6B, 0xEB, 0x03,
        0x83, 0x0B, 0x8B, 0x47, 0xC7, 0x4F, 0xCF, 0x07, 0x87, 0x0F, 0x8F, 0x43, 0xC3, 0x4B, 0xCB, 0x21, 0xA1, 0x29, 0xA9, 0x65, 0xE5, 0x6D, 0xED, 0x25, 0xA5, 0x2D, 0xAD, 0x61, 0xE1, 0x69, 0xE9, 0x10,
        0x90, 0x18, 0x98, 0x54, 0xD4, 0x5C, 0xDC, 0x14, 0x94, 0x1C, 0x9C, 0x50, 0xD0, 0x58, 0xD8, 0x32, 0xB2, 0x3A, 0xBA, 0x76, 0xF6, 0x7E, 0xFE, 0x36, 0xB6, 0x3E, 0xBE, 0x72, 0xF2, 0x7A, 0xFA, 0x12,
        0x92, 0x1A, 0x9A, 0x56, 0xD6, 0x5E, 0xDE, 0x16, 0x96, 0x1E, 0x9E, 0x52, 0xD2, 0x5A, 0xDA, 0x30, 0xB0, 0x38, 0xB8, 0x74, 0xF4, 0x7C, 0xFC, 0x34, 0xB4, 0x3C, 0xBC, 0x70, 0xF0, 0x78, 0xF8,
    ];

    private static ReadOnlySpan<byte> Dither =>
    [
        0, 48, 12, 60, 3, 51, 15, 63, 32, 16, 44, 28, 35, 19, 47, 31, 8, 56, 4, 52, 11, 59, 7, 55, 40, 24, 36, 20, 43, 27, 39, 23,
        2, 50, 14, 62, 1, 49, 13, 61, 34, 18, 46, 30, 33, 17, 45, 29, 10, 58, 6, 54, 9, 57, 5, 53, 42, 26, 38, 22, 41, 25, 37, 21,
    ];

    protected internal override void QueryFormats() => SetFormats([(int)PixelFormat.Yuv444p, (int)PixelFormat.Yuv420p, (int)PixelFormat.Yuv410p, (int)PixelFormat.Gray]);

    protected internal override void ConfigureOutput(Link o)
    {
        _qp = Options.I("qp");
        Release();
        _count = 1 << Options.I("quality");
        string name = Options.Str("codec");
        var encoder = CodecRegistry.FindEncoder(name) ?? throw FFmpegException.InvalidArgument($"encoder {name} not found.");
        var decoder = CodecRegistry.FindDecoder(name) ?? throw FFmpegException.InvalidArgument($"decoder {name} not found.");
        if (encoder.PixelFormats is { } formats && Array.IndexOf(formats, In.PixelFormat) < 0) throw FFmpegException.InvalidArgument($"Specified pixel format {In.Desc.Name} is not supported by the {name} encoder.");
        var par = new CodecParameters { CodecType = MediaType.Video, CodecId = encoder.Id, Width = In.Width + Block, Height = In.Height + Block, PixelFormat = In.PixelFormat };
        // a global quality of 123; the frames have their own
        var options = new CodecOptions { ["q"] = "1.0424", ["g"] = "2147483647", ["bf"] = "0", ["flags"] = "+low_delay", ["strict"] = "-2" };
        if (name == "snow")
        {
            options["no_bitstream"] = "1";
            _snow = new SnowEncoder[_count];
            for (int i = 0; i < _count; i++) _snow[i] = new(par, new(1, 25), options);
        }
        else
        {
            _coders = new (Encoder, Decoder)[_count];
            for (int i = 0; i < _count; i++)
            {
                _coders[i].Encoder = encoder.Create(par, new(1, 25), options);
                _coders[i].Decoder = decoder.Create(new() { CodecType = MediaType.Video, CodecId = decoder.Id, Width = par.Width, Height = par.Height }, []);
            }
        }
        _padded = NewVideo(In.PixelFormat, In.Width + 2 * Block, In.Height + 2 * Block);
        for (int p = 0; p < In.Desc.PlaneCount; p++) _sums[p] = new ushort[PlaneW(p) * PlaneH(p)];
    }

    /// <summary>Copies a plane into the middle of the padded one and mirrors it at the edges.</summary>
    private void Pad(Frame f, int p, int w, int h, int bx, int by)
    {
        var d = _padded!;
        int full = w + 2 * bx;
        for (int y = 0; y < h; y++)
        {
            var r = d.Row(p, y + by, full);
            f.Row(p, y, w).CopyTo(r[bx..]);
            for (int x = 0; x < bx; x++) (r[bx - 1 - x], r[bx + w + x]) = (r[bx + x], r[bx + w - 1 - x]);
        }
        for (int y = 0; y < by; y++)
        {
            d.Row(p, by + y, full).CopyTo(d.Row(p, by - 1 - y, full));
            d.Row(p, h + by - 1 - y, full).CopyTo(d.Row(p, h + by + y, full));
        }
    }

    private int Quality(QpTable table)
    {
        if (_qp != 0) return _qp * 118;
        int w = In.Width >> 4, h = In.Height >> 4, sum = 0, n = w * h;
        if (n == 0) (sum, n) = (1, 1);
        for (int y = 0; y < h; y++) foreach (sbyte q in table.Data.AsSpan(y * table.Stride, w)) sum += q;
        int mean = (sum + n / 2) / n;
        return (table.Mpeg2 ? mean >> 1 : mean) * 118;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        bool useB = Options.B("use_bframe_qp"), valid = _qp != 0;
        if (_qp == 0 && (useB || f.PictureType != PictureType.B))
        {
            _table.Extract(f);
            if (!useB) (_table, _nonB) = (_nonB, _table);
        }
        var table = useB ? _table : _nonB;
        valid |= table.Valid;
        if (_count > 1 && Enabled && valid) Process(f, Quality(table));
        Send(0, f);
    }

    private void Process(Frame f, int quality)
    {
        var desc = In.Desc;
        int planes = desc.PlaneCount, count = _count, log2 = System.Numerics.BitOperations.Log2((uint)count);
        for (int p = 0; p < planes; p++)
        {
            Pad(f, p, PlaneW(p), PlaneH(p), p == 0 ? Block : Block >> desc.Log2ChromaW, p == 0 ? Block : Block >> desc.Log2ChromaH);
            Array.Clear(_sums[p]);
        }
        for (int i = 0; i < count; i++)
        {
            int at = Offsets[count - 1 + i], x1 = at >> 4, y1 = at & 15;
            if (_coders.Length > 0)
            {
                Code(i, quality, x1, y1);
                continue;
            }
            var r = _snow[i].Reconstruct(_padded!, quality, x1, y1);
            for (int p = 0; p < planes; p++)
            {
                int sx = p == 0 ? 0 : desc.Log2ChromaW, sy = p == 0 ? 0 : desc.Log2ChromaH, w = PlaneW(p), h = PlaneH(p), stride = r.Stride(p);
                int start = r.Plane(p) + (Block >> sx) - (x1 >> sx) + ((Block >> sy) - (y1 >> sy)) * stride;
                for (int y = 0; y < h; y++) Add(_sums[p].AsSpan(y * w, w), r.B.AsSpan(start + y * stride, w));
            }
        }
        MakeWritable(f);
        for (int p = 0; p < planes; p++)
        {
            int w = PlaneW(p), h = PlaneH(p);
            for (int y = 0; y < h; y++) Store(f.Row(p, y, w), _sums[p].AsSpan(y * w, w), Dither.Slice((y & 7) * 8, 8), 8 - log2);
        }
    }

    /// <summary>Codes the picture at one position and adds the result. As in C, a position that fails adds nothing.</summary>
    private void Code(int i, int quality, int x1, int y1)
    {
        var desc = In.Desc;
        var (encoder, decoder) = _coders[i];
        _window.Unref();
        _window.Ref(_padded!);
        (_window.Width, _window.Height, _window.Pts) = (In.Width + Block, In.Height + Block, FFConst.NoPts);
        for (int p = 0; p < _window.PlaneCount; p++) _window.Planes[p].Offset += p == 0 ? x1 + y1 * _window.Stride(0) : (x1 >> desc.Log2ChromaW) + (y1 >> desc.Log2ChromaH) * _window.Stride(p);
        try
        {
            encoder.FrameQuality = quality;
            encoder.Send(_window);
            if (!encoder.TryReceive(_packet)) return;
            decoder.Send(_packet);
            if (!decoder.TryReceive(_decoded)) return;
        }
        catch (FFmpegException e)
        {
            Log.Write(LogLevel.Error, $"[{Instance} @ 0x0] {e.Message}");
            return;
        }
        finally { _packet.Unref(); }
        if (_decoded.Width < _window.Width || _decoded.Height < _window.Height) return;
        for (int p = 0; p < desc.PlaneCount && (p == 0 || _decoded.PlaneCount > 2); p++)
        {
            int sx = p == 0 ? 0 : desc.Log2ChromaW, sy = p == 0 ? 0 : desc.Log2ChromaH, w = PlaneW(p), h = PlaneH(p), x = (Block >> sx) - (x1 >> sx), y0 = (Block >> sy) - (y1 >> sy);
            for (int y = 0; y < h; y++) Add(_sums[p].AsSpan(y * w, w), _decoded.Row(p, y0 + y, x + w).Slice(x, w));
        }
        _decoded.Unref();
    }

    private static void Add(Span<ushort> d, ReadOnlySpan<byte> s)
    {
        int x = 0;
        for (; x <= s.Length - 16; x += 16)
        {
            var (l, h) = Vector128.Widen(Vector128.Create(s.Slice(x, 16)));
            var t = d.Slice(x, 16);
            (Vector128.Create<ushort>(t[..8]) + l).CopyTo(t);
            (Vector128.Create<ushort>(t[8..]) + h).CopyTo(t[8..]);
        }
        for (; x < s.Length; x++) d[x] += s[x];
    }

    private static void Store(Span<byte> d, ReadOnlySpan<ushort> s, ReadOnlySpan<byte> dither, int shift)
    {
        s = s[..d.Length];
        for (int x = 0; x < d.Length; x++) d[x] = (byte)Math.Min((s[x] << shift) + 4 * dither[x & 7] >> 8, 255);
    }

    private void Release()
    {
        foreach (var e in _snow) e?.Dispose();
        foreach (var (e, d) in _coders)
        {
            e?.Dispose();
            d?.Dispose();
        }
        _window.Unref();
        _decoded.Unref();
        _padded?.Dispose();
        (_snow, _coders, _padded) = ([], [], null);
    }

    public override void Dispose() => Release();
}
