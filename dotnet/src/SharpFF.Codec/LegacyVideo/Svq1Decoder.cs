// Port of libavcodec/svq1dec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.Mpeg4;
using SharpFF.Util;

namespace SharpFF.Codec.LegacyVideo;

internal sealed class Svq1Decoder : Decoder
{
    private static readonly Vlc s_blockType = H263Vlc.Pairs(3, Svq1Data.BlockType), s_motion = H263Vlc.Pairs(7, Mpeg4Tables.MvTab);
    private static readonly Vlc[] s_intraStages = Stages(4, Svq1Data.IntraMultistage), s_interStages = Stages(3, Svq1Data.InterMultistage);
    private static readonly Vlc s_intraMean = Pairs16(8, Svq1Data.IntraMean), s_interMean = Pairs16(9, Svq1Data.InterMean);

    private Frame? _prev;
    private byte[] _swapped = [];
    private (int X, int Y)[] _pmv = [];
    private int _width, _height, _lastTempRef = 0xFF;
    private readonly int[] _list = new int[63];

    public Svq1Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        (_width, _height) = (par.Width + 3 & ~3, par.Height + 3 & ~3);
        Par.PixelFormat = PixelFormat.Yuv410p;
    }

    private static Vlc[] Stages(int bits, ReadOnlySpan<byte> t)
    {
        var r = new Vlc[6];
        for (int i = 0; i < 6; i++) r[i] = H263Vlc.Pairs(bits, t.Slice(i * 16, 16));
        return r;
    }

    private static Vlc Pairs16(int bits, ReadOnlySpan<ushort> t)
    {
        var code = new uint[t.Length / 2];
        var len = new byte[t.Length / 2];
        for (int i = 0; i < code.Length; i++) (code[i], len[i]) = (t[2 * i], (byte)t[2 * i + 1]);
        return Vlc.Create(bits, len, code);
    }

    protected override void ResetState()
    {
        if (_prev is not null) Recycle(_prev);
        _prev = null;
    }

    protected override void Dispose(bool disposing)
    {
        ResetState();
        base.Dispose(disposing);
    }

    protected override bool HandlesSkipFrame => true;

    protected override void Decode(Packet packet)
    {
        var data = packet.PaddedData;
        int size = packet.Size;
        if (size == 0) return;
        var br = new BitReader(data, size);
        int code = (int)br.Read(22);
        if ((code & ~0x70) != 0 || (code & 0x60) == 0) throw SharpFFException.InvalidData("invalid frame code");
        if (code != 0x20)
        {
            if (size < 36) throw SharpFFException.InvalidData("Input packet too small");
            if (_swapped.Length < data.Length) _swapped = new byte[data.Length + data.Length / 4];
            data.CopyTo(_swapped);
            var w = _swapped.AsSpan(4, 32);
            for (int i = 0; i < 4; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(w[(4 * i)..], uint.RotateLeft(BinaryPrimitives.ReadUInt32LittleEndian(w[(4 * i)..]), 16) ^ BinaryPrimitives.ReadUInt32LittleEndian(w[(28 - 4 * i)..]));
            br = new BitReader(_swapped.AsSpan(0, data.Length), size);
            br.Skip(22);
        }

        int tempRef = (int)br.Read(8);
        bool buggy = tempRef == 0 && _lastTempRef == 0 && Par.ExtraData.Length == 0;
        _lastTempRef = tempRef;
        int type = (int)br.Read(2);
        if (type == 3) throw SharpFFException.InvalidData("Invalid frame type.");
        bool intra = type == 0, nonRef = type == 2;
        var (width, height) = (_width, _height);
        if (intra) ReadKeyHeader(ref br, code, ref width, ref height);
        if (br.ReadBit())
        {
            br.Skip(2); // packet and component checksums
            if (br.Read(2) != 0) throw SharpFFException.InvalidData("invalid header");
        }
        if (br.ReadBit())
        {
            br.Skip(8);
            do
            {
                if (br.BitsLeft <= 0) throw SharpFFException.InvalidData("truncated header");
                if (!br.ReadBit()) break;
                br.Skip(8);
            } while (true);
        }
        if (br.BitsLeft <= 0) throw SharpFFException.InvalidData("truncated header");
        (_width, _height) = (width, height);
        if (SkipFrame >= CodecOptions.DiscardNonRef && (nonRef || !intra && SkipFrame >= CodecOptions.DiscardNonKey || SkipFrame >= CodecOptions.DiscardAll)) return;
        if (width != Par.Width || height != Par.Height) Images.ImageUtil.SetDimensions(Par, width, height);
        int aw = MathUtil.Align(width, 16), ah = MathUtil.Align(height, 16);
        if (br.BitsLeft < aw * ah / 256) throw SharpFFException.InvalidData("packet too small");

        var cur = NewFrame();
        try
        {
            // The chroma planes are coded in multiples of 16 as well.
            cur.AllocVideo(PixelFormat.Yuv410p, MathUtil.Align(width, 64), MathUtil.Align(height, 64), pool: Pictures);
            (cur.Width, cur.Height) = (width, height);
            Images.ImageUtil.SetProps(cur, Par);
            if (_pmv.Length < aw / 8 + 5) _pmv = new (int, int)[aw / 8 + 5];
            if (!intra && (_prev is null || _prev.Width != width || _prev.Height != height)) throw SharpFFException.InvalidData("Missing reference frame.");
            for (int i = 0; i < 3; i++)
            {
                int w = i == 0 ? aw : MathUtil.Align(width / 4, 16), h = i == 0 ? ah : MathUtil.Align(height / 4, 16);
                ref var p = ref cur.Planes[i];
                byte[] dst = p.Buffer!.Array;
                if (intra)
                {
                    for (int y = 0; y < h; y += 16)
                        for (int x = 0; x < w; x += 16) DecodeIntra(ref br, dst, p.Offset + y * p.Stride + x, p.Stride);
                    continue;
                }
                ref var q = ref _prev!.Planes[i];
                var src = q.Buffer!.Array.AsSpan(q.Offset);
                Array.Clear(_pmv);
                for (int y = 0; y < h; y += 16)
                {
                    for (int x = 0; x < w; x += 16) DecodeDelta(ref br, dst, p.Offset + y * p.Stride + x, p.Stride, src, q.Stride, x, y, w, h, buggy);
                    _pmv[0] = default;
                }
            }
        }
        catch
        {
            Recycle(cur);
            throw;
        }
        (cur.PictureType, cur.IsKey) = (intra ? PictureType.I : PictureType.P, intra);
        SetTiming(cur, packet);
        if (!nonRef)
        {
            _prev ??= NewFrame();
            _prev.Unref();
            _prev.Ref(cur);
        }
        Output(cur);
    }

    private static void ReadKeyHeader(ref BitReader br, int code, ref int width, ref int height)
    {
        if (code is 0x50 or 0x60) br.Skip(16); // checksum
        if ((code ^ 0x10) >= 0x50) br.Skip((int)br.Read(8) * 8); // embedded message
        br.Skip(5);
        int n = (int)br.Read(3);
        (width, height) = n == 7 ? ((int)br.Read(12), (int)br.Read(12)) : (Svq1Data.FrameSize[2 * n], Svq1Data.FrameSize[2 * n + 1]);
        if (width == 0 || height == 0) throw SharpFFException.InvalidData("invalid dimensions");
    }

    /// <summary>svq1_decode_block_intra.</summary>
    private void DecodeIntra(ref BitReader reader, byte[] dst, int pixels, int stride)
    {
        var br = reader;
        int[] list = _list;
        list[0] = pixels;
        for (int i = 0, m = 1, n = 1, level = 5; i < n; i++)
        {
            Split(ref br, list, ref i, ref m, ref n, ref level, stride);
            int o = list[i], width = 1 << (4 + level) / 2, height = 1 << (3 + level) / 2;
            int stages = br.ReadVlc(s_intraStages[level]) - 1;
            if (stages <= 0)
            {
                byte v = stages < 0 ? (byte)0 : (byte)br.ReadVlc(s_intraMean);
                for (int y = 0; y < height; y++) dst.AsSpan(o + y * stride, width).Fill(v);
                continue;
            }
            if (level >= 4) throw SharpFFException.InvalidData("invalid vector");
            int mean = br.ReadVlc(s_intraMean);
            AddCodebook<IntraOp>(ref br, Svq1Data.IntraCodebooks, dst.AsSpan(o), stride, level, stages, mean);
        }
        reader = br;
    }

    /// <summary>svq1_decode_block_non_intra.</summary>
    private void DecodeInter(ref BitReader reader, byte[] dst, int pixels, int stride, bool buggy)
    {
        var br = reader;
        int[] list = _list;
        list[0] = pixels;
        for (int i = 0, m = 1, n = 1, level = 5; i < n; i++)
        {
            Split(ref br, list, ref i, ref m, ref n, ref level, stride);
            int stages = br.ReadVlc(s_interStages[level]) - 1;
            if (stages < 0) continue;
            if (stages > 0 && level >= 4) throw SharpFFException.InvalidData("invalid vector");
            int mean = br.ReadVlc(s_interMean) - 256;
            if (buggy && mean is 128 or -128) mean = -mean;
            AddCodebook<InterOp>(ref br, Svq1Data.InterCodebooks, dst.AsSpan(list[i]), stride, level, stages, mean);
        }
        reader = br;
    }

    /// <summary>SVQ1_PROCESS_VECTOR: divides the vector while the next bit is set.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Split(ref BitReader br, int[] list, ref int i, ref int m, ref int n, ref int level, int stride)
    {
        for (; level > 0; i++)
        {
            if (i == m)
            {
                m = n;
                if (--level == 0) break;
            }
            if (!br.ReadBit()) break;
            list[n++] = list[i];
            list[n++] = list[i] + (((level & 1) != 0 ? stride : 1) << (level >> 1) + 1);
        }
    }

    private interface IOp { static abstract bool Inter { get; } }
    private readonly struct IntraOp : IOp { public static bool Inter => false; }
    private readonly struct InterOp : IOp { public static bool Inter => true; }

    /// <summary>Adds the mean and up to 6 code book entries (of blocks up to 8x8) to the prediction or to 0.</summary>
    private static void AddCodebook<T>(ref BitReader br, ReadOnlySpan<sbyte> books, Span<byte> dst, int stride, int level, int stages, int mean) where T : IOp
    {
        int width = 1 << (4 + level) / 2, height = 1 << (3 + level) / 2, size = 8 << level;
        Span<short> sum = stackalloc short[256];
        sum = sum[..(width * height)];
        if (level >= 4) sum.Fill((short)mean); // 16x16 and 16x8 have no code book
        else
        {
            var a = Vector128.Create((short)mean);
            var (b, c, d) = (a, a, a);
            var (e, f, g, h) = (a, a, a, a);
            uint bits = stages > 0 ? br.Read(4 * stages) : 0;
            var book = books.Slice((size - 8) * 96, size * 96);
            for (int j = 0; j < stages; j++)
            {
                var entry = book.Slice((int)(bits >> 4 * (stages - j - 1) & 15) * size + 16 * j * size, size);
                if (size == 8)
                {
                    a += Vector128.WidenLower(Vector64.Create(entry).ToVector128());
                    continue;
                }
                var x = Vector128.Create(entry[..16]);
                a += Vector128.WidenLower(x);
                b += Vector128.WidenUpper(x);
                if (size == 16) continue;
                x = Vector128.Create(entry.Slice(16, 16));
                c += Vector128.WidenLower(x);
                d += Vector128.WidenUpper(x);
                if (size == 32) continue;
                x = Vector128.Create(entry.Slice(32, 16));
                e += Vector128.WidenLower(x);
                f += Vector128.WidenUpper(x);
                x = Vector128.Create(entry.Slice(48, 16));
                g += Vector128.WidenLower(x);
                h += Vector128.WidenUpper(x);
            }
            a.CopyTo(sum);
            if (size >= 16) b.CopyTo(sum[8..]);
            if (size >= 32)
            {
                c.CopyTo(sum[16..]);
                d.CopyTo(sum[24..]);
            }
            if (size == 64)
            {
                e.CopyTo(sum[32..]);
                f.CopyTo(sum[40..]);
                g.CopyTo(sum[48..]);
                h.CopyTo(sum[56..]);
            }
        }
        for (int y = 0; y < height; y++, sum = sum[width..])
        {
            var row = dst.Slice(y * stride, width);
            if (width == 4)
            {
                var s = Vector64.Create<short>(sum[..4]).ToVector128();
                if (T.Inter) s += Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt32LittleEndian(row)).AsByte()).AsInt16();
                BinaryPrimitives.WriteUInt32LittleEndian(row, Simd.PackUs(s, s).AsUInt32()[0]);
                continue;
            }
            for (int x = 0; x < width; x += 8)
            {
                var s = Vector128.Create<short>(sum.Slice(x, 8));
                var r = row.Slice(x, 8);
                if (T.Inter) s += Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(r)).AsByte()).AsInt16();
                BinaryPrimitives.WriteUInt64LittleEndian(r, Simd.PackUs(s, s).AsUInt64()[0]);
            }
        }
    }

    private static int Median(int a, int b, int c) => Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));

    private static (int X, int Y) ReadVector(ref BitReader br, (int X, int Y) a, (int X, int Y) b, (int X, int Y) c) =>
        (ReadComponent(ref br, Median(a.X, b.X, c.X)), ReadComponent(ref br, Median(a.Y, b.Y, c.Y)));

    private static int ReadComponent(ref BitReader br, int prediction)
    {
        int d = br.ReadVlc(s_motion);
        if (d < 0) throw SharpFFException.InvalidData("invalid motion vector");
        if (d != 0 && br.ReadBit()) d = -d;
        return (d + prediction) << 26 >> 26;
    }

    /// <summary>svq1_decode_delta_block.</summary>
    private void DecodeDelta(ref BitReader br, byte[] dst, int o, int stride, ReadOnlySpan<byte> prev, int ps, int x, int y, int width, int height, bool buggy)
    {
        var pmv = _pmv;
        int k = x / 8, type = br.ReadVlc(s_blockType);
        switch (type)
        {
            case 0 or 3:
                pmv[0] = pmv[k + 2] = pmv[k + 3] = default;
                if (type == 0) HpelDsp.Put16(dst.AsSpan(o), stride, prev[(y * ps + x)..], ps, 16, 0);
                else DecodeIntra(ref br, dst, o, stride);
                return;
            case 1:
            {
                var a = pmv[0];
                var mv = y == 0 ? ReadVector(ref br, a, a, a) : ReadVector(ref br, a, pmv[k + 2], pmv[k + 4]);
                pmv[0] = pmv[k + 2] = pmv[k + 3] = mv;
                int mx = Math.Clamp(mv.X, -2 * x, 2 * (width - x - 16)), my = Math.Clamp(mv.Y, -2 * y, 2 * (height - y - 16));
                HpelDsp.Put16(dst.AsSpan(o), stride, prev[((y + (my >> 1)) * ps + x + (mx >> 1))..], ps, 16, (my & 1) << 1 | mx & 1);
                break;
            }
            case 2:
            {
                // the order of the assignments matters: the entries alias for x = 0
                var a = pmv[0];
                var mv = y == 0 ? ReadVector(ref br, a, a, a) : ReadVector(ref br, a, pmv[k + 2], pmv[k + 4]);
                pmv[0] = y == 0 ? ReadVector(ref br, mv, mv, mv) : ReadVector(ref br, mv, pmv[k + 3], pmv[k + 4]);
                pmv[k + 2] = ReadVector(ref br, mv, pmv[0], pmv[k + 1]);
                pmv[k + 3] = ReadVector(ref br, mv, pmv[0], pmv[k + 2]);
                for (int i = 0; i < 4; i++)
                {
                    var v = i switch { 0 => mv, 1 => pmv[0], 2 => pmv[k + 2], _ => pmv[k + 3] };
                    int mx = Math.Clamp(v.X + (i & 1) * 16, -2 * x, 2 * (width - x - 8)), my = Math.Clamp(v.Y + (i >> 1) * 16, -2 * y, 2 * (height - y - 8));
                    HpelDsp.Put8(dst.AsSpan(o + (i & 1) * 8 + (i >> 1) * 8 * stride), stride, prev[((y + (my >> 1)) * ps + x + (mx >> 1))..], ps, 8, (my & 1) << 1 | mx & 1);
                }
                break;
            }
            default:
                throw SharpFFException.InvalidData("invalid block type");
        }
        DecodeInter(ref br, dst, o, stride, buggy);
    }
}
