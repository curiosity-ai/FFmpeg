// Port of libavcodec/lagarith.c and lagarithrac.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using FFmpeg.Util;

namespace FFmpeg.Codec.LosslessVideo;

public sealed class LagarithDecoder(CodecParameters par, CodecOptions o) : Decoder(par, o)
{
    private const int FrameURgb24 = 2, FrameArithYuy2 = 3, FrameArithRgb24 = 4, FrameSolidGray = 5, FrameSolidColor = 6,
        FrameArithRgba = 8, FrameSolidRgba = 9, FrameArithYv12 = 10;

    private readonly uint[] _prob = new uint[258];
    private readonly byte[] _hash = new byte[1024];
    private int _scale, _zeros, _zerosRem;

    protected override void Decode(Packet pkt)
    {
        ReadOnlySpan<byte> buf = pkt.PaddedData;
        int size = pkt.Data.Length, type = buf[0];
        long gu = BinaryPrimitives.ReadUInt32LittleEndian(buf[1..]), bv = BinaryPrimitives.ReadUInt32LittleEndian(buf[5..]), ry = 9;
        bool rgb24 = Par.BitsPerCodedSample == 24;
        Par.PixelFormat = type switch
        {
            FrameSolidRgba or FrameArithRgba => PixelFormat.Gbrap,
            FrameSolidGray or FrameSolidColor => rgb24 ? PixelFormat.Gbrp : PixelFormat.Gbrap,
            FrameArithRgb24 or FrameURgb24 => PixelFormat.Gbrp,
            FrameArithYuy2 => PixelFormat.Yuv422p,
            FrameArithYv12 => PixelFormat.Yuv420p,
            _ => throw FFmpegException.NotSupported($"Unsupported Lagarith frame type: {type:x}"),
        };
        int w = Par.Width, h = Par.Height, cw = (w + 1) / 2;
        var f = NewFrame();
        try
        {
            f.AllocVideo(Par.PixelFormat, w, h);
            switch (type)
            {
                case FrameSolidRgba:
                    Fill(f, buf[2], buf[1], buf[3], buf[4]);
                    break;
                case FrameSolidGray:
                    Fill(f, buf[1], buf[1], buf[1], buf[1]);
                    break;
                case FrameSolidColor:
                    Fill(f, buf[2], buf[1], buf[3], 0xFF);
                    break;
                case FrameArithRgba or FrameArithRgb24 or FrameURgb24:
                {
                    long alpha = 0;
                    if (type == FrameArithRgba) (alpha, ry) = (BinaryPrimitives.ReadUInt32LittleEndian(buf[9..]), 13);
                    if (Math.Max(Math.Max(gu, bv), Math.Max(ry, alpha)) >= size) throw FFmpegException.InvalidData("Invalid frame offsets");
                    // stored bottom-up in the order red, green, blue, alpha
                    Plane(f, 2, w, h, true, buf, (int)bv, size);
                    Plane(f, 0, w, h, true, buf, (int)gu, size);
                    Plane(f, 1, w, h, true, buf, (int)ry, size);
                    if (type == FrameArithRgba) Plane(f, 3, w, h, true, buf, (int)alpha, size);
                    for (int y = 0; y < h; y++)
                    {
                        ReadOnlySpan<byte> g = f.Row(0, y, w);
                        LosslessDsp.Add(f.Row(1, y, w), g);
                        LosslessDsp.Add(f.Row(2, y, w), g);
                    }
                    break;
                }
                default:
                {
                    if (Math.Max(Math.Max(gu, bv), ry) >= size) throw FFmpegException.InvalidData("Invalid frame offsets");
                    bool yv12 = type == FrameArithYv12;
                    int ch = yv12 ? (h + 1) / 2 : h;
                    Plane(f, 0, w, h, false, buf, (int)ry, size);
                    Plane(f, yv12 ? 2 : 1, cw, ch, false, buf, (int)gu, size);
                    Plane(f, yv12 ? 1 : 2, cw, ch, false, buf, (int)bv, size);
                    break;
                }
            }
        }
        catch
        {
            Recycle(f);
            throw;
        }
        f.PictureType = PictureType.I;
        f.IsKey = true;
        (f.ColorRange, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ChromaLocation) =
            (Par.ColorRange, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace, Par.ChromaLocation);
        f.SampleAspectRatio = Par.SampleAspectRatio;
        SetTiming(f, pkt);
        Output(f);
    }

    private static void Fill(Frame f, byte g, byte b, byte r, byte a)
    {
        for (int y = 0; y < f.Height; y++)
        {
            f.Row(0, y, f.Width).Fill(g);
            f.Row(1, y, f.Width).Fill(b);
            f.Row(2, y, f.Width).Fill(r);
            if (f.PixelFormat == PixelFormat.Gbrap) f.Row(3, y, f.Width).Fill(a);
        }
    }

    // ------------------------------------------------------------------ range coder

    /// <summary>lag_rac. Kept in locals of the row loop, hence a ref struct.</summary>
    private ref struct Rac
    {
        public uint Low, Range;
        public ReadOnlySpan<byte> Data;
        public ReadOnlySpan<uint> Prob;
        public ReadOnlySpan<byte> Hash;
        public int Pos, End, Overread, Scale, HashShift;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void Refill()
        {
            while (Range <= 0x800000)
            {
                Low <<= 8;
                Range <<= 8;
                Low |= (uint)(Data[Pos] << 8 | Data[Pos + 1]) >> 1 & 0xFF;
                if (Pos < End) Pos++; else Overread++;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public byte Get()
        {
            if (Range <= 0x800000) Refill();
            var prob = Prob[..258];
            uint scaled = Range >> Scale;
            int val;
            if (Low < scaled * prob[255])
            {
                if (Low < scaled * prob[1]) val = 0; // val = 0 is frequent enough to deserve a shortcut
                else
                {
                    val = Hash[(int)(Low / (scaled << HashShift))];
                    while (Low >= scaled * prob[val + 1]) val++;
                }
                Range = scaled * (prob[val + 1] - prob[val]);
            }
            else
            {
                val = 255;
                Range -= scaled * prob[255];
            }
            if (Range == 0) Range = 0x80;
            Low -= scaled * prob[val];
            return (byte)val;
        }
    }

    private static ReadOnlySpan<byte> LagBits =>
    [
        7, 7, 2, 7, 3, 4, 5, 6, 7, 7, 7, 7, 7, 6, 7, 4, 5, 7, 7, 7, 7,
        5, 6, 7, 7, 7, 7, 7, 7, 6, 7, 7, 7, 7, 7, 6, 7, 7, 7, 7, 7, 7, 7,
        7, 7, 7, 7, 7, 7, 7, 7, 7, 7,
    ];

    private static ReadOnlySpan<byte> LagCodes =>
    [
        0x01, 0x02, 0x03, 0x03, 0x03, 0x03, 0x03, 0x03, 0x04, 0x05,
        0x08, 0x09, 0x0A, 0x0B, 0x0B, 0x0B, 0x0B, 0x10, 0x11, 0x12, 0x13,
        0x13, 0x13, 0x14, 0x15, 0x20, 0x21, 0x22, 0x23, 0x23, 0x24, 0x25,
        0x28, 0x29, 0x2A, 0x2B, 0x2B, 0x40, 0x41, 0x42, 0x43, 0x44, 0x45,
        0x48, 0x49, 0x4A, 0x4B, 0x50, 0x51, 0x52, 0x53, 0x54, 0x55,
    ];

    private static ReadOnlySpan<byte> LagSymbols =>
    [
        20, 12, 0, 12, 1, 2, 4, 7, 7, 28, 4, 25, 17,
        10, 17, 3, 6, 2, 23, 15, 15, 5, 9, 10, 31, 1, 22,
        14, 14, 8, 9, 30, 6, 27, 19, 11, 19, 0, 21, 13, 13,
        8, 29, 5, 26, 18, 18, 3, 24, 16, 16, 11, 32,
    ];

    /// <summary>symbol &lt;&lt; 8 | length by 7 bits; symbol 255 for unused codes.</summary>
    private static readonly ushort[] s_probTable = BuildProbTable();

    private static ushort[] BuildProbTable()
    {
        var t = new ushort[128];
        Array.Fill(t, (ushort)0xFF00);
        for (int i = 0; i < LagBits.Length; i++) t.AsSpan(LagCodes[i] << 7 - LagBits[i], 1 << 7 - LagBits[i]).Fill((ushort)(LagSymbols[i] << 8 | LagBits[i]));
        return t;
    }

    private static uint DecodeProb(ref BitReader br)
    {
        int e = s_probTable[(int)br.Peek(7)], bits = e >> 8;
        br.Skip((byte)e);
        if (bits > 31) throw FFmpegException.InvalidData("Invalid probability encountered.");
        return bits == 0 ? 0 : (br.Read(bits) | 1U << bits) - 1;
    }

    /// <summary>The 52 bit mantissa of 1/(double)denom, rounded like x86.</summary>
    private static ulong SoftReciprocal(uint denom)
    {
        int shift = BitOperations.Log2(denom - 1) + 1;
        ulong ret = (1UL << 52) / denom, err = (1UL << 52) - ret * denom;
        ret <<= shift;
        err = (err << shift) + denom / 2;
        return ret + err / denom;
    }

    private static uint SoftMul(uint x, ulong mantissa)
    {
        ulong l = x * (mantissa & 0xFFFFFFFF), h = x * (mantissa >> 32);
        h += l >> 32;
        l = (l & 0xFFFFFFFF) + (1UL << BitOperations.Log2((uint)(h >> 21)));
        h += l >> 32;
        return (uint)(h >> 20);
    }

    private void ReadProbabilities(ref BitReader br)
    {
        var prob = _prob;
        uint cumul = 0, scaled = 0;
        int nnz = 0, i;
        prob[0] = 0;
        prob[257] = uint.MaxValue;
        for (i = 1; i < 257; i++)
        {
            uint p = prob[i] = DecodeProb(ref br);
            if ((ulong)cumul + p > uint.MaxValue) throw FFmpegException.InvalidData("Integer overflow encountered in cumulative probability calculation.");
            cumul += p;
            if (p != 0)
            {
                nnz++;
                continue;
            }
            int run = (int)Math.Min(DecodeProb(ref br), (uint)(256 - i));
            prob.AsSpan(i + 1, run).Clear();
            i += run;
        }
        if (cumul == 0) throw FFmpegException.InvalidData("All probabilities are 0!");
        if (nnz == 1 && (br.Peek(32) & 0xFFFFFF) != 0) throw FFmpegException.InvalidData("Invalid probabilities");

        // scale the probabilities so that their sum is a power of 2
        int scale = BitOperations.Log2(cumul);
        if ((cumul & cumul - 1) != 0)
        {
            ulong mul = SoftReciprocal(cumul);
            for (i = 1; i <= 128; i++) scaled += prob[i] = SoftMul(prob[i], mul);
            if (scaled == 0) throw FFmpegException.InvalidData("Scaled probabilities invalid");
            for (; i < 257; i++) scaled += prob[i] = SoftMul(prob[i], mul);
            if (++scale >= 32) throw FFmpegException.InvalidData("Invalid probabilities");
            uint target = 1U << scale;
            if (scaled > target) throw FFmpegException.InvalidData("Scaled probabilities are larger than target!");
            scaled = target - scaled;
            for (i = 1; scaled != 0; i = (i & 0x7F) + 1)
                if (prob[i] != 0)
                {
                    prob[i]++;
                    scaled--;
                }
        }
        if (scale > 23) throw FFmpegException.InvalidData("Invalid probabilities");
        _scale = scale;
        for (i = 1; i < 257; i++) prob[i] += prob[i - 1];
    }

    private Rac StartRac(ReadOnlySpan<byte> data, int size, ref BitReader br)
    {
        // the first byte is garbage according to the reference decoder; aligning skips it
        int pos = Math.Min(br.Position + 7 >> 3, size + 1);
        var r = new Rac
        {
            Data = data, Pos = pos, End = size, Range = 0x80, Low = (uint)data[pos] >> 1, Prob = _prob, Hash = _hash,
            Scale = _scale, HashShift = Math.Max(_scale, 10) - 10,
        };
        for (int i = 0, j = 0; i < 1024; i++)
        {
            uint v = (uint)i << r.HashShift;
            while (_prob[j + 1] <= v) j++;
            _hash[i] = (byte)j;
        }
        return r;
    }

    // ------------------------------------------------------------------ planes

    private static byte ZeroRun(byte x) => (byte)(x * 2 ^ (sbyte)x >> 7);

    /// <summary>lag_decode_line.</summary>
    private void DecodeLine(ref Rac rac, Span<byte> dst, int esc)
    {
        var r = rac;
        int i = 0, zeros = _zeros;
        if (esc == 0) esc = -1;
        while (true)
        {
            if (_zerosRem != 0)
            {
                int n = Math.Min(_zerosRem, dst.Length - i);
                dst.Slice(i, n).Clear();
                i += n;
                _zerosRem -= n;
            }
            bool run = false;
            while (i < dst.Length)
            {
                byte v = r.Get();
                dst[i++] = v;
                zeros = v != 0 ? 0 : zeros + 1;
                if (zeros == esc)
                {
                    run = true;
                    break;
                }
            }
            if (!run) break;
            zeros = 0;
            _zerosRem = ZeroRun(r.Get());
        }
        _zeros = zeros;
        rac = r;
    }

    /// <summary>lag_decode_zero_run_line: returns the bytes consumed.</summary>
    private int DecodeZeroRunLine(Span<byte> dst, ReadOnlySpan<byte> src, int esc)
    {
        int d = 0, s = 0, i = 0, end = dst.Length - 2;
        dst.Clear();
    zeros:
        if (_zerosRem != 0)
        {
            int count = Math.Min(_zerosRem, dst.Length - i);
            if (end - d < count) throw FFmpegException.InvalidData("Too many zeros remaining.");
            _zerosRem -= count;
            d += count;
        }
        while (d < end)
        {
            bool run = false;
            i = 0;
            while (!run && d + i < end)
            {
                i++;
                if (i + 2 >= src.Length - s) throw FFmpegException.InvalidData("lagarith: zero run data too short");
                run = src[s + i] == 0 && (esc >= 2 || src[s + i + 1] == 0) && (esc >= 3 || src[s + i + 2] == 0);
            }
            if (run)
            {
                i += esc;
                if (i > end - d || i >= src.Length - s) throw FFmpegException.InvalidData("lagarith: invalid zero run");
            }
            src.Slice(s, i).CopyTo(dst[d..]);
            d += i;
            s += i;
            if (!run) continue;
            _zerosRem = ZeroRun(src[s++]);
            goto zeros;
        }
        return s;
    }

    /// <summary>lag_decode_arith_plane. buf is the padded packet of the given size.</summary>
    private void Plane(Frame f, int p, int w, int h, bool bottomUp, ReadOnlySpan<byte> buf, int start, int size)
    {
        int n = size - start, esc = buf[start];
        _zeros = 0;
        if (n < 2) throw FFmpegException.InvalidData("lagarith: plane too small");
        if (esc == 0xFF)
        {
            for (int y = 0; y < h; y++) f.Row(p, y, w).Fill(buf[start + 1]);
            return; // prediction would give the same result
        }
        int first = bottomUp ? h - 1 : 0, step = bottomUp ? -1 : 1;
        if (esc < 4)
        {
            if (n < 5) throw FFmpegException.InvalidData("lagarith: plane too small");
            int skip = esc != 0 && BinaryPrimitives.ReadUInt32LittleEndian(buf[(start + 1)..]) < (uint)(w * h) ? 5 : 1;
            var data = buf[(start + skip)..];
            var br = new BitReader(data, n - skip);
            ReadProbabilities(ref br);
            var rac = StartRac(data, n - skip, ref br);
            for (int i = 0; i < h; i++)
            {
                if (rac.Overread > 4) throw FFmpegException.InvalidData("lagarith: plane data exhausted");
                DecodeLine(ref rac, f.Row(p, first + i * step, w), esc);
            }
        }
        else if (esc < 8)
        {
            var src = buf[(start + 1)..size];
            esc -= 4;
            if (esc == 0 && src.Length < w * h) throw FFmpegException.InvalidData("lagarith: raw plane too small");
            for (int i = 0; i < h; i++)
            {
                var dst = f.Row(p, first + i * step, w);
                if (esc == 0) src.Slice(i * w, w).CopyTo(dst);
                else src = src[DecodeZeroRunLine(dst, src, esc)..];
            }
        }
        else throw FFmpegException.InvalidData($"Invalid zero run escape code! ({esc:x})");

        var fmt = f.PixelFormat;
        bool yuy2 = fmt == PixelFormat.Yuv422p, luma = w == f.Width;
        ReadOnlySpan<byte> top = default, top2 = default;
        for (int i = 0; i < h; i++)
        {
            var row = f.Row(p, first + i * step, w);
            if (i == 0)
            {
                byte keep = row[0];
                if (yuy2 && luma) row[0] = 0;
                LosslessDsp.AddLeft(row, row, 0);
                if (yuy2 && luma) row[0] = keep;
            }
            else if (yuy2 && i == 1)
            {
                int head = Math.Min(luma ? 4 : 2, w);
                byte left = LosslessDsp.AddLeft(row[..head], row[..head], top[^1]), leftTop = top[head - 1];
                LosslessDsp.AddMedian(row[head..], top[head..], row[head..], ref left, ref leftTop);
            }
            else
            {
                byte left = top[^1], leftTop = i > 1 ? top2[^1] : fmt == PixelFormat.Yuv420p ? top[0] : left;
                if (yuy2) LosslessDsp.AddMedian(row, top, row, ref left, ref leftTop);
                else AddMedian(row, top, left, leftTop);
            }
            top2 = top;
            top = row;
        }
    }

    /// <summary>add_lag_median_prediction: unlike HuffYUV the gradient is not reduced modulo 256.</summary>
    private static void AddMedian(Span<byte> dst, ReadOnlySpan<byte> top, int l, int lt)
    {
        top = top[..dst.Length];
        for (int i = 0; i < dst.Length; i++)
        {
            int t = top[i];
            l = (byte)(MathUtil.MidPred(l, t, l + t - lt) + dst[i]);
            lt = t;
            dst[i] = (byte)l;
        }
    }
}
