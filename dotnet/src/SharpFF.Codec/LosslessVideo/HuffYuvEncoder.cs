// Port of libavcodec/huffyuvenc.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessVideo;

/// <summary>HuffYUV and FFVHUFF encoder. Two-pass statistics (-pass 1/2) are not supported.</summary>
public sealed class HuffYuvEncoder : Encoder
{
    private const int PredPlane = 1, PredMedian = 2, MaxVlc = 16384;

    private readonly int _predictor, _bpp, _version = 2, _bps, _mask, _vlcN, _hShift, _vShift;
    private readonly bool _interlaced, _decorrelate, _alpha, _chroma, _context;
    private readonly byte[][] _temp = new byte[3][];
    private readonly ushort[] _temp16 = [], _row = [], _up = [], _diff = [];
    private readonly ulong[][] _stats = new ulong[4][];
    private readonly ulong[][] _codes = new ulong[4][];  // code << 32 | length
    private readonly ulong[][] _packed = new ulong[4][]; // the first 256 codes as entries of CodePacker
    private readonly byte[] _len, _buf;
    private readonly HuffmanLengths _huffman;

    internal static readonly PixelFormat[] HuffYuvFormats = [PixelFormat.Yuv422p, PixelFormat.Rgb24, PixelFormat.Bgra];
    internal static readonly PixelFormat[] FfvhuffFormats = [.. new[]
    {
        "yuv420p", "yuv422p", "yuv444p", "yuv411p", "yuv410p", "yuv440p", "gbrp", "gbrp9", "gbrp10", "gbrp12", "gbrp14", "gbrp16", "gray", "gray16",
        "yuva420p", "yuva422p", "yuva444p", "gbrap", "yuv420p9", "yuv420p10", "yuv420p12", "yuv420p14", "yuv420p16",
        "yuv422p9", "yuv422p10", "yuv422p12", "yuv422p14", "yuv422p16", "yuv444p9", "yuv444p10", "yuv444p12", "yuv444p14", "yuv444p16",
        "yuva420p9", "yuva420p10", "yuva420p16", "yuva422p9", "yuva422p10", "yuva422p16", "yuva444p9", "yuva444p10", "yuva444p16", "rgb24", "bgra",
    }.Select(PixelFormats.FromName)];

    public HuffYuvEncoder(CodecId id, CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o)
    {
        Par.CodecId = id;
        if (Par.BitRate == 0) Par.BitRate = 200000;
        int w = Par.Width, h = Par.Height;
        var d = PixelFormats.Get(Par.PixelFormat);
        bool rgb = d.Has(PixFmtFlags.Rgb);
        _bps = d.Comp[0].Depth;
        bool yuv = !rgb && d.NbComponents >= 2;
        _chroma = d.NbComponents > 2;
        _alpha = d.Has(PixFmtFlags.Alpha);
        (_hShift, _vShift) = (d.Log2ChromaW, d.Log2ChromaH);
        _mask = (1 << _bps) - 1;
        _vlcN = Math.Min(1 << _bps, MaxVlc);
        _predictor = o.GetInt("pred", 0, 0, 2, "left", "plane", "median");
        o.GetBool("non_deterministic", 0); // the port always gives the output of one thread
        _context = id != CodecId.Huffyuv && o.GetInt("context", 0, 0, 1) != 0;
        _interlaced = (o.GetFlags("flags", 0, CPort.GenericOptions.Flags) & 1 << 29) != 0;
        switch (Par.PixelFormat)
        {
            case PixelFormat.Yuv420p or PixelFormat.Yuv422p:
                if ((w & 1) != 0) throw SharpFFException.InvalidArgument("Width must be even for this colorspace.");
                _bpp = Par.PixelFormat == PixelFormat.Yuv420p ? 12 : 16;
                break;
            case PixelFormat.Bgra: _bpp = 32; break;
            case PixelFormat.Rgb24: _bpp = 24; break;
            default: _version = 3; break;
        }
        Par.BitsPerCodedSample = _bpp;
        _decorrelate = _bpp >= 24;
        if (_bpp >= 24 && _predictor == PredMedian) throw SharpFFException.InvalidArgument("Error: RGB is incompatible with median predictor");
        if (_predictor == PredMedian && _version <= 2 && (w < 4 || h < (_interlaced ? 3 : 2) << _vShift))
            throw SharpFFException.InvalidArgument("Frame too small for the median predictor");

        _len = new byte[_vlcN];
        _huffman = new(_vlcN);
        _buf = new byte[checked(w * h * 12 + 16384)];
        for (int i = 0; i < 4; i++) (_stats[i], _codes[i], _packed[i]) = (new ulong[_vlcN], new ulong[_vlcN], new ulong[256]);
        for (int i = 0; i < 3; i++) _temp[i] = new byte[4 * w + 16];
        if (_bps > 8) (_temp16, _row, _up, _diff) = (new ushort[w], new ushort[w], new ushort[w], new ushort[w]);

        var ex = _buf.AsSpan();
        ex[0] = (byte)(_predictor | (_decorrelate ? 64 : 0));
        ex[2] = (byte)((_interlaced ? 0x10 : 0x20) | (_context ? 0x40 : 0));
        if (_version < 3) (ex[1], ex[3]) = ((byte)_bpp, 0);
        else
        {
            ex[1] = (byte)(_bps - 1 << 4 | _hShift | _vShift << 2);
            if (_chroma) ex[2] |= (byte)(yuv ? 1 : 2);
            if (_alpha) ex[2] |= 4;
            ex[3] = 1;
        }
        for (int i = 0; i < 4; i++) FillStats(_stats[i], 100000000);
        int size = 4 + StoreTables(ex[4..]);
        Par.ExtraData = ex[..size].ToArray();
        for (int i = 0; i < 4; i++)
            if (_context) FillStats(_stats[i], w * h / (i != 0 ? 40 : 10));
    }

    private static void FillStats(ulong[] stats, int scale)
    {
        for (int j = 0; j < stats.Length; j++)
        {
            int d = Math.Min(j, stats.Length - j);
            stats[j] = (ulong)(scale / (d * d + 1));
        }
    }

    /// <summary>store_huffman_tables: derives the codes from the statistics and writes their lengths.</summary>
    private int StoreTables(Span<byte> dst)
    {
        int count = _version > 2 ? 1 + (_alpha ? 1 : 0) + (_chroma ? 2 : 0) : 3, pos = 0;
        Span<int> lens = stackalloc int[33];
        Span<uint> next = stackalloc uint[33];
        for (int i = 0; i < count; i++)
        {
            _huffman.Generate(_len, _stats[i], false);
            lens.Clear();
            foreach (byte l in _len) lens[l]++;
            HuffTable.GenerateCodes(lens, next);
            for (int j = 0; j < _len.Length; j++) _codes[i][j] = (ulong)next[_len[j]]++ << 32 | _len[j];
            for (int j = 0; j < 256; j++) _packed[i][j] = CodePacker.Entry((uint)(_codes[i][j] >> 32), (int)(_codes[i][j] & 63));
            for (int j = 0; j < _len.Length;)
            {
                byte val = _len[j];
                int repeat = 0;
                for (; j < _len.Length && _len[j] == val && repeat < 255; j++) repeat++;
                if (repeat > 7)
                {
                    dst[pos++] = val;
                    dst[pos++] = (byte)repeat;
                }
                else dst[pos++] = (byte)(val | repeat << 5);
            }
        }
        return pos;
    }

    // ------------------------------------------------------------------ bit writing

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put(ref BitWriter bw, ulong code) => bw.Write((int)(code & 63), (uint)(code >> 32));

    private static bool HasRoom(in BitWriter bw, long bytes) => bw.BitsLeft >> 3 >= bytes;

    private void Write422(ref BitWriter writer, int offset, int count)
    {
        if (!HasRoom(in writer, 8L * count)) return;
        ReadOnlySpan<byte> y = _temp[0].AsSpan(offset, count), u = _temp[1].AsSpan(offset / 2, count / 2), v = _temp[2].AsSpan(offset / 2, count / 2);
        if (_context)
        {
            Count(_stats[0], y);
            Count(_stats[1], u);
            Count(_stats[2], v);
        }
        var bw = writer.BeginCodes();
        ReadOnlySpan<ulong> cy = _packed[0].AsSpan(0, 256), cu = _packed[1].AsSpan(0, 256), cv = _packed[2].AsSpan(0, 256);
        v = v[..u.Length];
        y = y[..(2 * u.Length)];
        for (int i = 0; i < u.Length; i++)
        {
            var p = y.Slice(2 * i, 2);
            bw.Write(cy[p[0]], cu[u[i]], cy[p[1]], cv[v[i]]);
        }
        writer.EndCodes(bw);
    }

    private static void Count(ulong[] stats, ReadOnlySpan<byte> src)
    {
        var s = stats.AsSpan(0, 256);
        foreach (byte b in src) s[b]++;
    }

    private void WriteBytes(ref BitWriter writer, int plane, ReadOnlySpan<byte> src)
    {
        if (_context) Count(_stats[plane], src);
        var bw = writer.BeginCodes();
        bw.Write(src, _packed[plane]);
        writer.EndCodes(bw);
    }

    private void WriteGray(ref BitWriter bw, int count)
    {
        if (HasRoom(in bw, 4L * count)) WriteBytes(ref bw, 0, _temp[0].AsSpan(0, count & ~1));
    }

    /// <summary>encode_plane_bitstream for more than 8 bits.</summary>
    private void WriteWords(ref BitWriter writer, int plane, ReadOnlySpan<ushort> src)
    {
        var bw = writer;
        ReadOnlySpan<ulong> c = _codes[plane];
        var stats = _stats[plane];
        if (_bps <= 14)
        {
            int mask = _mask;
            if (_context)
                foreach (ushort v in src) stats[v & mask]++;
            foreach (ushort v in src) Put(ref bw, c[v & mask]);
        }
        else
        {
            if (_context)
                foreach (ushort v in src) stats[v >> 2]++;
            foreach (ushort v in src)
            {
                Put(ref bw, c[v >> 2]);
                bw.Write(2, v & 3u);
            }
        }
        writer = bw;
    }

    private void WriteRgb(ref BitWriter writer, int count, int step)
    {
        if (!HasRoom(in writer, 4L * step * count)) return;
        var bw = writer;
        ReadOnlySpan<ulong> c0 = _codes[0].AsSpan(0, 256), c1 = _codes[1].AsSpan(0, 256), c2 = _codes[2].AsSpan(0, 256);
        ulong[] s0 = _stats[0], s1 = _stats[1], s2 = _stats[2];
        ReadOnlySpan<byte> src = _temp[0].AsSpan(0, count * step);
        int ri = step == 3 ? 0 : 2;
        for (; src.Length >= step; src = src[step..])
        {
            int g = src[1];
            byte b = (byte)(src[2 - ri] - g), r = (byte)(src[ri] - g);
            Put(ref bw, c1[g]);
            Put(ref bw, c0[b]);
            Put(ref bw, c2[r]);
            if (step == 4) Put(ref bw, c2[src[3]]);
            if (!_context) continue;
            s0[b]++;
            s1[g]++;
            s2[r]++;
            if (step == 4) s2[src[3]]++;
        }
        writer = bw;
    }

    // ------------------------------------------------------------------ prediction

    /// <summary>sub_left_prediction: returns the last source value.</summary>
    private static byte SubLeft(Span<byte> dst, ReadOnlySpan<byte> src, byte left)
    {
        if (src.IsEmpty) return left;
        dst[0] = (byte)(src[0] - left);
        LosslessDsp.Sub(dst[1..src.Length], src[1..], src);
        return src[^1];
    }

    /// <summary>The same for interleaved pixels of left.Length bytes.</summary>
    private static void SubLeft(Span<byte> dst, ReadOnlySpan<byte> src, Span<byte> left)
    {
        if (src.IsEmpty) return;
        int step = left.Length;
        for (int i = 0; i < step; i++) dst[i] = (byte)(src[i] - left[i]);
        LosslessDsp.Sub(dst[step..src.Length], src[step..], src);
        src[^step..].CopyTo(left);
    }

    protected override void Encode(Frame f)
    {
        int size = 0;
        if (_context)
        {
            size = StoreTables(_buf);
            foreach (var s in _stats)
                for (int j = 0; j < s.Length; j++) s[j] >>= 1;
        }
        var bw = new BitWriter(_buf.AsSpan(size));
        if (_version > 2) EncodePlanes(f, ref bw);
        else if (_bpp < 24) EncodeYuv(f, ref bw);
        else EncodeRgb(f, ref bw);
        size += (bw.Position + 31) / 8;
        bw.Write(31, 0);
        bw.Flush();
        size &= ~3;
        var pkt = NewPacket();
        LosslessDsp.SwapWords(_buf.AsSpan(0, size), pkt.Alloc(size));
        (pkt.Pts, pkt.Dts, pkt.Duration, pkt.Flags) = (f.Pts, f.Pts, f.Duration, PacketFlags.Key);
        Output(pkt);
    }

    private void EncodePlanes(Frame f, ref BitWriter bw)
    {
        int up = _interlaced ? 2 : 1;
        for (int p = 0; p < 1 + (_chroma ? 2 : 0) + (_alpha ? 1 : 0); p++)
        {
            bool c = _chroma && p is 1 or 2;
            int w = c ? Par.Width >> _hShift : Par.Width, h = c ? Par.Height >> _vShift : Par.Height;
            if (w == 0) continue;
            if (h == 0) h = 1; // C writes the first row without looking at the height
            long need = (w / 2) * _bps / 2;
            if (_bps <= 8)
            {
                byte left = 0, leftTop = 0;
                var temp = _temp[0].AsSpan(0, w);
                for (int y = 0; y < h; y++)
                {
                    var row = f.Row(p, y, w);
                    if (y < up || _predictor == 0) left = SubLeft(temp, row, left);
                    else if (_predictor == PredPlane)
                    {
                        LosslessDsp.Sub(_temp[1].AsSpan(0, w), row, f.Row(p, y - up, w));
                        left = SubLeft(temp, _temp[1].AsSpan(0, w), left);
                    }
                    else
                    {
                        var top = f.Row(p, y - up, w);
                        if (y == up) leftTop = top[0];
                        LosslessDsp.SubMedian(temp, top, row, ref left, ref leftTop);
                    }
                    if (HasRoom(in bw, need)) WriteBytes(ref bw, p, temp);
                }
            }
            else
            {
                ushort left = 0, leftTop = 0, mask = (ushort)_mask;
                Span<ushort> temp = _temp16.AsSpan(0, w), row = _row.AsSpan(0, w), top = _up.AsSpan(0, w), diff = _diff.AsSpan(0, w);
                for (int y = 0; y < h; y++)
                {
                    LosslessDsp.Load(f.Row(p, y, 2 * w), row);
                    if (y >= up && _predictor != 0) LosslessDsp.Load(f.Row(p, y - up, 2 * w), top);
                    if (y >= up && _predictor == PredMedian)
                    {
                        if (y == up) leftTop = (byte)top[0];
                        LosslessDsp.SubMedian(temp, top, row, mask, ref left, ref leftTop);
                    }
                    else
                    {
                        var src = row;
                        if (y >= up && _predictor == PredPlane)
                        {
                            LosslessDsp.Sub(diff, row, top, mask);
                            src = diff;
                        }
                        temp[0] = (ushort)(src[0] - left);
                        LosslessDsp.Sub(temp[1..], src[1..], src[..^1], mask);
                        left = src[^1];
                    }
                    if (HasRoom(in bw, need)) WriteWords(ref bw, p, temp);
                }
            }
        }
    }

    private void EncodeYuv(Frame f, ref BitWriter bw)
    {
        int w = Par.Width, w2 = w >> 1, h = Par.Height, up = _interlaced ? 2 : 1;
        bool is420 = _bpp == 12;
        byte[] ty = _temp[0], tu = _temp[1], tv = _temp[2];
        byte ly = 0, lu = 0, lv = 0;
        bw.Write(8, f.Row(2, 0, w2)[0]);
        bw.Write(8, f.Row(0, 0, w)[1]);
        bw.Write(8, f.Row(1, 0, w2)[0]);
        bw.Write(8, f.Row(0, 0, w)[0]);
        LeftRow(f, 0, 0, w);
        Write422(ref bw, 2, w - 2);
        int cy = 1, y = 1;
        if (_predictor == PredMedian)
        {
            if (_interlaced)
            {
                LeftRow(f, 1, 1, w);
                Write422(ref bw, 0, w);
                y++;
                cy++;
            }
            LeftRow(f, up, up, 4);
            Write422(ref bw, 0, 4);
            byte ltY = f.Row(0, 0, w)[3], ltU = f.Row(1, 0, w2)[1], ltV = f.Row(2, 0, w2)[1];
            MedianRow(f, up, up, 4, ref ltY, ref ltU, ref ltV);
            Write422(ref bw, 0, w - 4);
            y++;
            cy++;
            for (; y < h; y++, cy++)
            {
                if (is420)
                {
                    while (2 * cy > y)
                    {
                        LosslessDsp.SubMedian(ty.AsSpan(0, w), f.Row(0, y - up, w), f.Row(0, y, w), ref ly, ref ltY);
                        WriteGray(ref bw, w);
                        y++;
                    }
                    if (y >= h) break;
                }
                MedianRow(f, y, cy, 0, ref ltY, ref ltU, ref ltV);
                Write422(ref bw, 0, w);
            }
            return;
        }
        for (; y < h; y++, cy++)
        {
            if (is420)
            {
                PlaneRow(f, 0, y, w, _predictor == PredPlane && y >= up, ty, ref ly);
                WriteGray(ref bw, w);
                if (++y >= h) break;
            }
            bool plane = _predictor == PredPlane && cy >= up;
            PlaneRow(f, 0, y, w, plane, ty, ref ly);
            PlaneRow(f, 1, cy, w2, plane, tu, ref lu);
            PlaneRow(f, 2, cy, w2, plane, tv, ref lv);
            Write422(ref bw, 0, w);
        }

        void PlaneRow(Frame f, int p, int y, int w, bool plane, byte[] dst, ref byte left)
        {
            ReadOnlySpan<byte> row = f.Row(p, y, w);
            if (plane)
            {
                // the upper half of the output row serves as scratch space (rows are allocated with 4 bytes per pixel)
                var diff = dst.AsSpan(2 * Par.Width, w);
                LosslessDsp.Sub(diff, row, f.Row(p, y - up, w));
                row = diff;
            }
            left = SubLeft(dst, row, left);
        }

        void LeftRow(Frame f, int yy, int yc, int n)
        {
            ly = SubLeft(ty, f.Row(0, yy, w)[..n], ly);
            lu = SubLeft(tu, f.Row(1, yc, w2)[..(n / 2)], lu);
            lv = SubLeft(tv, f.Row(2, yc, w2)[..(n / 2)], lv);
        }

        void MedianRow(Frame f, int yy, int yc, int from, ref byte ltY, ref byte ltU, ref byte ltV)
        {
            LosslessDsp.SubMedian(ty.AsSpan(0, w - from), f.Row(0, yy - up, w)[from..], f.Row(0, yy, w)[from..], ref ly, ref ltY);
            from /= 2;
            LosslessDsp.SubMedian(tu.AsSpan(0, w2 - from), f.Row(1, yc - up, w2)[from..], f.Row(1, yc, w2)[from..], ref lu, ref ltU);
            LosslessDsp.SubMedian(tv.AsSpan(0, w2 - from), f.Row(2, yc - up, w2)[from..], f.Row(2, yc, w2)[from..], ref lv, ref ltV);
        }
    }

    /// <summary>RGB24 and BGRA, bottom-up.</summary>
    private void EncodeRgb(Frame f, ref BitWriter bw)
    {
        int w = Par.Width, h = Par.Height, step = _bpp / 8, up = _interlaced ? 2 : 1, n = w * step;
        Span<byte> left = stackalloc byte[step];
        var row = f.Row(0, h - 1, n);
        row[..step].CopyTo(left);
        if (step == 4)
            for (int i = 3; i >= 0; i--) bw.Write(8, left[i]);
        else
        {
            for (int i = 0; i < 3; i++) bw.Write(8, left[i]);
            bw.Write(8, 0);
        }
        SubLeft(_temp[0], row[step..], left);
        WriteRgb(ref bw, w - 1, step);
        for (int y = 1; y < h; y++)
        {
            row = f.Row(0, h - 1 - y, n);
            if (_predictor == PredPlane && y >= up)
            {
                var diff = _temp[1].AsSpan(0, n);
                LosslessDsp.Sub(diff, row, f.Row(0, h - 1 - y + up, n));
                row = diff;
            }
            SubLeft(_temp[0], row, left);
            WriteRgb(ref bw, w, step);
        }
    }
}
