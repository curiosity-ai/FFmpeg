// Port of libavcodec/huffyuvdec.c and huffyuv.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessVideo;

/// <summary>HuffYUV, FFVHUFF and HYMT decoder.</summary>
public sealed class HuffYuvDecoder : Decoder
{
    private const int PredLeft = 0, PredPlane = 1, PredMedian = 2, MaxVlc = 16384;

    private readonly int _predictor, _bpp, _version, _bps = 8, _vlcN = 256, _hShift, _vShift;
    private readonly bool _interlaced, _decorrelate, _alpha, _chroma = true, _context;
    private readonly HuffTable[] _tables = [new(), new(), new(), new()];
    private readonly int[][] _joint = new int[4][];     // 8 bit YUV v2: YY YU YV; v3: one per plane; RGB: [0] = triples
    private readonly byte[] _len;
    private readonly byte[][] _temp = new byte[3][];
    private readonly ushort[] _temp16 = [], _row16 = [], _up16 = [];
    private byte[] _stream = [];

    public HuffYuvDecoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        int w = Par.Width, h = Par.Height, bpcs = Par.BitsPerCodedSample;
        if (w <= 0 || h <= 0 || (long)w * h > int.MaxValue / 8) throw SharpFFException.InvalidData("huffyuv: invalid picture size");
        ReadOnlySpan<byte> ex = Par.ExtraData;
        _interlaced = h > 288;
        _version = ex.Length == 0 ? 0 : (bpcs & 7) != 0 && bpcs != 12 ? 1 : ex.Length > 3 && ex[3] == 0 ? 2 : 3;
        bool yuv = false;
        if (_version >= 2)
        {
            if (ex.Length < 4) throw SharpFFException.InvalidData("huffyuv: extradata too small");
            _decorrelate = (ex[0] & 64) != 0;
            _predictor = ex[0] & 63;
            if (_version == 2) _bpp = ex[1] != 0 ? ex[1] : bpcs & ~7;
            else
            {
                _bps = (ex[1] >> 4) + 1;
                _vlcN = Math.Min(1 << _bps, MaxVlc);
                (_hShift, _vShift) = (ex[1] & 3, ex[1] >> 2 & 3);
                yuv = (ex[2] & 1) != 0;
                _chroma = (ex[2] & 3) != 0;
                _alpha = (ex[2] & 4) != 0;
            }
            int interlace = (ex[2] & 0x30) >> 4;
            if (interlace is 1 or 2) _interlaced = interlace == 1;
            _context = (ex[2] & 0x40) != 0;
        }
        else
        {
            (_predictor, _decorrelate) = (bpcs & 7) switch
            {
                2 => (PredLeft, true), 3 => (PredPlane, bpcs >= 24), 4 => (PredMedian, false), _ => (PredLeft, false),
            };
            _bpp = bpcs & ~7;
        }
        _len = new byte[_vlcN];
        for (int i = 0; i < 4; i++) _joint[i] = new int[1 << HuffTable.Bits];
        if (_version >= 2) ReadTables(ex[4..]);
        else ReadOldTables();

        if (_version <= 2)
        {
            Par.PixelFormat = _bpp switch
            {
                12 => PixelFormat.Yuv420p, 16 => PixelFormat.Yuv422p, 24 => PixelFormat.Bgr0, 32 => PixelFormat.Bgra,
                _ => throw SharpFFException.InvalidData($"huffyuv: unsupported bpp {_bpp}"),
            };
            var d = PixelFormats.Get(Par.PixelFormat);
            (_hShift, _vShift) = (d.Log2ChromaW, d.Log2ChromaH);
        }
        else Par.PixelFormat = SelectFormat(yuv);
        if (Par.PixelFormat is PixelFormat.Yuv422p or PixelFormat.Yuv420p && (w & 1) != 0)
            throw SharpFFException.InvalidData("width must be even for this colorspace");
        if (_predictor == PredMedian && Par.PixelFormat == PixelFormat.Yuv422p && w % 4 != 0)
            throw SharpFFException.InvalidData("width must be a multiple of 4 for this combination of colorspace and predictor type.");
        for (int i = 0; i < 3; i++) _temp[i] = new byte[4 * w + 16];
        if (_bps > 8) (_temp16, _row16, _up16) = (new ushort[w + 1], new ushort[w + 1], new ushort[w + 1]);
    }

    private PixelFormat SelectFormat(bool yuv)
    {
        int b = _bps;
        string? name = null;
        if (!_chroma) name = !yuv && !_alpha && (_hShift | _vShift) == 0 ? b switch { 8 => "gray", 16 => "gray16", _ => null } : null;
        else if (!yuv)
        {
            if ((_hShift | _vShift) == 0) name = _alpha ? (b == 8 ? "gbrap" : null) : b switch { 8 => "gbrp", 9 or 10 or 12 or 14 or 16 => $"gbrp{b}", _ => null };
        }
        else
        {
            string? sub = (_hShift, _vShift) switch { (0, 0) => "444", (1, 0) => "422", (2, 0) => "411", (0, 1) => "440", (1, 1) => "420", (2, 2) => "410", _ => null };
            bool ok = b == 8 ? !_alpha || sub is "444" or "422" or "420" : sub is "444" or "422" or "420" && (b is 9 or 10 or 16 || !_alpha && b is 12 or 14);
            if (sub is not null && ok) name = $"yuv{(_alpha ? "a" : "")}{sub}p{(b == 8 ? "" : b)}";
        }
        return name is null ? throw SharpFFException.InvalidData("huffyuv: unsupported pixel layout") : PixelFormats.FromName(name);
    }

    // ------------------------------------------------------------------ tables

    private int ReadLengths(ReadOnlySpan<byte> src, int pos)
    {
        for (int i = 0; i < _vlcN;)
        {
            if (pos >= src.Length) throw SharpFFException.InvalidData("Error reading huffman table");
            int repeat = src[pos] >> 5, val = src[pos++] & 31;
            if (repeat == 0)
            {
                if (pos >= src.Length) throw SharpFFException.InvalidData("Error reading huffman table");
                repeat = src[pos++];
            }
            if (i + repeat > _vlcN) throw SharpFFException.InvalidData("Error reading huffman table");
            _len.AsSpan(i, repeat).Fill((byte)val);
            i += repeat;
        }
        return pos;
    }

    /// <summary>read_huffman_tables; returns the number of bytes used.</summary>
    private int ReadTables(ReadOnlySpan<byte> src)
    {
        int count = _version > 2 ? 1 + (_alpha ? 1 : 0) + (_chroma ? 2 : 0) : 3, pos = 0;
        for (int i = 0; i < count; i++)
        {
            pos = ReadLengths(src, pos);
            _tables[i].Build(_len);
        }
        BuildJoint(count);
        return pos;
    }

    private void ReadOldTables()
    {
        ReadLengths(ShiftLuma, 0);
        _tables[0].Build(_len, AddLuma);
        if (_bpp >= 24)
            for (int i = 1; i < 3; i++) _tables[i].Build(_len, AddLuma);
        else
        {
            ReadLengths(ShiftChroma, 0);
            for (int i = 1; i < 3; i++) _tables[i].Build(_len, AddChroma);
        }
        BuildJoint(3);
    }

    private void BuildJoint(int count)
    {
        if (_version > 2)
        {
            if (_bps > 14) return;
            for (int i = 0; i < count; i++) HuffTable.BuildPairs(_joint[i], _tables[i], _tables[i], _bps <= 8 ? 8 : 14);
        }
        else if (_bpp < 24)
            for (int i = 0; i < count; i++) HuffTable.BuildPairs(_joint[i], _tables[0], _tables[i], 8);
        else
        {
            var j = _joint[0];
            if (!_decorrelate)
            {
                HuffTable.BuildTriples(j, _tables[0], _tables[1], _tables[2]);
                return;
            }
            // green comes first and is added to blue and red
            HuffTable.BuildTriples(j, _tables[1], _tables[0], _tables[2]);
            for (int i = 0; i < j.Length; i++)
            {
                int e = j[i], g = e & 255;
                j[i] = e & unchecked((int)0xF0000000) | (e >> 8) + g & 255 | g << 8 | ((e >> 16) + g & 255) << 16;
            }
        }
    }

    // ------------------------------------------------------------------ rows

    /// <summary>decode_422_bitstream: count luma samples into temp[0], half of it into temp[1] and temp[2].</summary>
    private void Read422(ref BitReader reader, int count)
    {
        count >>= 1;
        var br = reader;
        Span<byte> y = _temp[0].AsSpan(0, 2 * count), u = _temp[1].AsSpan(0, count), v = _temp[2].AsSpan(0, count);
        ReadOnlySpan<int> tu = _joint[1].AsSpan(0, 1 << HuffTable.Bits), tv = _joint[2].AsSpan(0, 1 << HuffTable.Bits);
        HuffTable ty = _tables[0], tU = _tables[1], tV = _tables[2];
        int safe = Math.Min(count, Math.Max(br.BitsLeft, 0) / 128), i = 0;
        for (; i < u.Length; i++)
        {
            if (i >= safe && br.BitsLeft <= 0) break;
            var d = y.Slice(2 * i, 2);
            uint e = (uint)tu[(int)(br.Peek(32) >> (32 - HuffTable.Bits))];
            if (e != 0)
            {
                br.SkipUnchecked((int)(e >> 28));
                d[0] = (byte)e;
                u[i] = (byte)(e >> 8);
            }
            else
            {
                d[0] = (byte)ty.Read(ref br);
                u[i] = (byte)tU.Read(ref br);
            }
            if (i >= safe && br.BitsLeft <= 0) break;
            e = (uint)tv[(int)(br.Peek(32) >> (32 - HuffTable.Bits))];
            if (e != 0)
            {
                br.SkipUnchecked((int)(e >> 28));
                d[1] = (byte)e;
                v[i] = (byte)(e >> 8);
            }
            else
            {
                d[1] = (byte)ty.Read(ref br);
                v[i] = (byte)tV.Read(ref br);
            }
        }
        y[(2 * i)..].Clear();
        u[i..].Clear();
        v[i..].Clear();
        reader = br;
    }

    private void ReadGray(ref BitReader br, int count) => HuffTable.ReadRow(ref br, _joint[0], _tables[0], _temp[0].AsSpan(0, count & ~1));

    private void ReadPlane(ref BitReader br, int width, int plane)
    {
        if (_bps <= 8) HuffTable.ReadRow(ref br, _joint[plane], _tables[plane], _temp[0].AsSpan(0, width));
        else if (_bps <= 14) HuffTable.ReadRow(ref br, _joint[plane], _tables[plane], _temp16.AsSpan(0, width));
        else
        {
            var t = _tables[plane];
            var dst = _temp16.AsSpan(0, width);
            for (int i = 0; i < width; i++)
            {
                // the end of the data is checked once per pair
                if ((i & 1) == 0 && br.BitsLeft <= 0)
                {
                    dst[i..].Clear();
                    return;
                }
                int s = t.Read(ref br) * 4;
                dst[i] = (ushort)(s + (int)br.Read(2));
            }
        }
    }

    /// <summary>decode_bgr_bitstream.</summary>
    private void ReadBgr(ref BitReader reader, int count)
    {
        var br = reader;
        var dst = _temp[0].AsSpan(0, 4 * count);
        ReadOnlySpan<int> tab = _joint[0].AsSpan(0, 1 << HuffTable.Bits);
        HuffTable t0 = _tables[0], t1 = _tables[1], t2 = _tables[2];
        bool alpha = _bpp != 24;
        int i = 0;
        for (; i < count && br.BitsLeft > 0; i++)
        {
            uint e = (uint)tab[(int)(br.Peek(32) >> (32 - HuffTable.Bits))];
            if (e != 0)
            {
                br.SkipUnchecked((int)(e >> 28));
                e &= 0xFFFFFF;
            }
            else if (_decorrelate)
            {
                int g = t1.Read(ref br), b = t0.Read(ref br) + g, r = t2.Read(ref br) + g;
                e = (byte)b | (uint)(byte)g << 8 | (uint)(byte)r << 16;
            }
            else
            {
                int b = t0.Read(ref br), g = t1.Read(ref br), r = t2.Read(ref br);
                e = (byte)b | (uint)(byte)g << 8 | (uint)(byte)r << 16;
            }
            if (alpha) e |= (uint)t2.Read(ref br) << 24;
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(4 * i, 4), e);
        }
        dst[(4 * i)..].Clear();
        reader = br;
    }

    // ------------------------------------------------------------------ frames

    protected override void Decode(Packet pkt)
    {
        ReadOnlySpan<byte> data = pkt.Data;
        int size = data.Length, w = Par.Width, h = Par.Height;
        if (size < (w * h + 7) / 8) throw SharpFFException.InvalidData("huffyuv: packet too small");
        if (_stream.Length < size + 64) _stream = new byte[size + size / 4 + 64];
        LosslessDsp.SwapWords(data, _stream);
        _stream.AsSpan(size & ~3, 64).Clear();
        int tableSize = _context ? ReadTables(_stream.AsSpan(0, size)) : 0;
        var f = NewFrame();
        try
        {
            f.AllocVideo(Par.PixelFormat, w, h, pool: Pictures);
            int slices = 1, sliceHeight = h, info = 0;
            if (Par.CodecId == CodecId.Hymt && size > 32 && Le(data, size - 16) == 0)
            {
                info = Le(data, size - 4);
                sliceHeight = Le(data, size - 8);
                slices = Le(data, size - 12);
                if (slices < 0 || info < 0 || slices * 8L + info > size - 16 || _vShift != 0 || sliceHeight <= 0 || slices * (long)sliceHeight > h)
                    throw SharpFFException.InvalidData("hymt: invalid slice table");
            }
            for (int s = 0; s < slices; s++)
            {
                int offset = 0, length = size, y = 0;
                if (slices > 1)
                {
                    (offset, length) = (Le(data, info + s * 8), Le(data, info + s * 8 + 4));
                    if (offset < 0 || length <= 0 || (offset & 3) != 0 || offset + (long)length > size) throw SharpFFException.InvalidData("hymt: invalid slice");
                    y = h - (s + 1) * sliceHeight;
                    LosslessDsp.SwapWords(data.Slice(offset, length), _stream);
                }
                if (length < tableSize) throw SharpFFException.InvalidData("hymt: slice too small");
                DecodeSlice(f, new BitReader(_stream.AsSpan(tableSize), length - tableSize), sliceHeight, y);
            }
        }
        catch (Exception e)
        {
            Recycle(f);
            if (e is ArgumentOutOfRangeException or IndexOutOfRangeException) throw SharpFFException.InvalidData("huffyuv: picture too small for its predictor");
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

    private static int Le(ReadOnlySpan<byte> d, int pos) => BinaryPrimitives.ReadInt32LittleEndian(d[pos..]);

    private void DecodeSlice(Frame f, BitReader br, int height, int y0)
    {
        if (_version > 2)
            for (int p = 0; p < 1 + (_chroma ? 2 : 0) + (_alpha ? 1 : 0); p++)
            {
                bool c = _chroma && p is 1 or 2;
                int w = c ? Par.Width >> _hShift : Par.Width, h = c ? height >> _vShift : height;
                if (w == 0 || h == 0) throw SharpFFException.InvalidData("huffyuv: empty plane");
                if (_bps <= 8) DecodePlane8(f, ref br, p, w, h);
                else DecodePlane16(f, ref br, p, w, h);
            }
        else if (_bpp < 24) DecodeYuv(f, ref br, height, y0);
        else DecodeRgb(f, ref br, height, y0);
    }

    private void DecodePlane8(Frame f, ref BitReader br, int p, int w, int h)
    {
        int up = _interlaced ? 2 : 1;
        byte left = 0, leftTop = 0;
        var temp = _temp[0].AsSpan(0, w);
        bool median = _predictor == PredMedian;
        for (int y = 0; y < h; y++)
        {
            ReadPlane(ref br, w, p);
            var row = f.Row(p, y, w);
            if (!median || y < up)
            {
                left = LosslessDsp.AddLeft(row, temp, left);
                if (_predictor == PredPlane && y >= up) LosslessDsp.Add(row, f.Row(p, y - up, w));
            }
            else if (_predictor <= PredMedian)
            {
                var top = f.Row(p, y - up, w);
                if (y == up) leftTop = top[0];
                LosslessDsp.AddMedian(row, top, temp, ref left, ref leftTop);
            }
        }
    }

    private void DecodePlane16(Frame f, ref BitReader br, int p, int w, int h)
    {
        int up = _interlaced ? 2 : 1;
        ushort left = 0, leftTop = 0, mask = (ushort)((1 << _bps) - 1);
        Span<ushort> temp = _temp16.AsSpan(0, w), row = _row16.AsSpan(0, w), top = _up16.AsSpan(0, w);
        for (int y = 0; y < h; y++)
        {
            ReadPlane(ref br, w, p);
            if (y >= up && _predictor != PredLeft) LosslessDsp.Load(f.Row(p, y - up, 2 * w), top);
            if (_predictor != PredMedian || y < up)
            {
                left = LosslessDsp.AddLeft(row, temp, mask, left);
                if (_predictor == PredPlane && y >= up) LosslessDsp.Add(row, top, mask);
            }
            else
            {
                if (y == up) leftTop = (byte)top[0];    // READ_LOWBYTE
                LosslessDsp.AddMedian(row, top, temp, mask, true, ref left, ref leftTop);
            }
            LosslessDsp.Store(row, f.Row(p, y, 2 * w));
        }
    }

    private void DecodeYuv(Frame f, ref BitReader br, int height, int y0)
    {
        int w = Par.Width, w2 = w >> 1, up = _interlaced ? 2 : 1;
        bool is420 = _bpp == 12;
        byte ltY = 0, ltU = 0, ltV = 0;
        byte lv = f.Row(2, y0, w2)[0] = (byte)br.Read(8);
        byte ly = f.Row(0, y0, w)[1] = (byte)br.Read(8);
        byte lu = f.Row(1, y0, w2)[0] = (byte)br.Read(8);
        f.Row(0, y0, w)[0] = (byte)br.Read(8);
        byte[] ty = _temp[0], tu = _temp[1], tv = _temp[2];
        if (_predictor > PredMedian) return;

        // the median predictor ignores the slice offset, as in C (HYMT does not use it)
        if (_predictor == PredMedian) y0 = 0;
        Read422(ref br, w - 2);
        LeftRow(f, y0, y0, 2, w);
        int cy = 1, y = 1;
        if (_predictor != PredMedian)
        {
            for (; y < height; y++, cy++)
            {
                if (is420)
                {
                    ReadGray(ref br, w);
                    var row = f.Row(0, y + y0, w);
                    ly = LosslessDsp.AddLeft(row, ty, ly);
                    if (_predictor == PredPlane && y >= up) LosslessDsp.Add(row, f.Row(0, y + y0 - up, w));
                    if (++y >= height) break;
                }
                Read422(ref br, w);
                LeftRow(f, y + y0, cy + y0, 0, w);
                if (_predictor != PredPlane || cy < up) continue;
                LosslessDsp.Add(f.Row(0, y + y0, w), f.Row(0, y + y0 - up, w));
                LosslessDsp.Add(f.Row(1, cy + y0, w2), f.Row(1, cy + y0 - up, w2));
                LosslessDsp.Add(f.Row(2, cy + y0, w2), f.Row(2, cy + y0 - up, w2));
            }
            return;
        }

        if (y >= height) return;
        if (_interlaced)
        {   // second line is left predicted
            Read422(ref br, w);
            LeftRow(f, 1, 1, 0, w);
            y++;
            cy++;
            if (y >= height) return;
        }
        // so are the next 4 pixels
        Read422(ref br, 4);
        LeftRow(f, up, up, 0, 4);
        ltY = f.Row(0, 0, w)[3];
        ltU = f.Row(1, 0, w2)[1];
        ltV = f.Row(2, 0, w2)[1];
        Read422(ref br, w - 4);
        MedianRow(f, up, up, 4, ref ltY, ref ltU, ref ltV);
        y++;
        cy++;
        for (; y < height; y++, cy++)
        {
            if (is420)
            {
                while (2 * cy > y)
                {
                    ReadGray(ref br, w);
                    LosslessDsp.AddMedian(f.Row(0, y, w), f.Row(0, y - up, w), ty, ref ly, ref ltY);
                    y++;
                }
                if (y >= height) break;
            }
            Read422(ref br, w);
            MedianRow(f, y, cy, 0, ref ltY, ref ltU, ref ltV);
        }

        void LeftRow(Frame f, int yy, int yc, int from, int to)
        {
            ly = LosslessDsp.AddLeft(f.Row(0, yy, w)[from..to], ty, ly);
            lu = LosslessDsp.AddLeft(f.Row(1, yc, w2)[(from / 2)..(to / 2)], tu, lu);
            lv = LosslessDsp.AddLeft(f.Row(2, yc, w2)[(from / 2)..(to / 2)], tv, lv);
        }

        void MedianRow(Frame f, int yy, int yc, int from, ref byte ltY, ref byte ltU, ref byte ltV)
        {
            LosslessDsp.AddMedian(f.Row(0, yy, w)[from..], f.Row(0, yy - up, w)[from..], ty, ref ly, ref ltY);
            LosslessDsp.AddMedian(f.Row(1, yc, w2)[(from / 2)..], f.Row(1, yc - up, w2)[(from / 2)..], tu, ref lu, ref ltU);
            LosslessDsp.AddMedian(f.Row(2, yc, w2)[(from / 2)..], f.Row(2, yc - up, w2)[(from / 2)..], tv, ref lv, ref ltV);
        }
    }

    /// <summary>RGB is stored bottom-up.</summary>
    private void DecodeRgb(Frame f, ref BitReader br, int height, int y0)
    {
        int w = Par.Width, up = _interlaced ? 2 : 1;
        Span<byte> left = stackalloc byte[4];
        if (_bpp == 32)
            for (int i = 0; i < 4; i++) left[3 - i] = (byte)br.Read(8);
        else
        {
            for (int i = 0; i < 3; i++) left[2 - i] = (byte)br.Read(8);
            left[3] = 255;
            br.Skip(8);
        }
        var row = f.Row(0, y0 + height - 1, 4 * w);
        left.CopyTo(row);
        if (_predictor > PredPlane)
        {
            Log.Error("prediction type not supported!");
            return;
        }
        ReadBgr(ref br, w - 1);
        LosslessDsp.AddLeft4(row[4..], _temp[0], left);
        for (int y = height - 2; y >= 0; y--)
        {
            ReadBgr(ref br, w);
            row = f.Row(0, y + y0, 4 * w);
            LosslessDsp.AddLeft4(row, _temp[0], left);
            if (_predictor != PredPlane) continue;
            if (_bpp != 32) left[3] = 0;
            if (y < height - up) LosslessDsp.Add(row, f.Row(0, y + y0 + up, 4 * w));
        }
    }

    // ------------------------------------------------------------------ the fixed tables of HuffYUV 1.x

    private static ReadOnlySpan<byte> ShiftLuma =>
    [
        34, 36, 35, 69, 135, 232, 9, 16, 10, 24, 11, 23, 12, 16, 13, 10, 14, 8, 15, 8, 16, 8, 17, 20, 16, 10, 207, 206, 205, 236, 11, 8,
        10, 21, 9, 23, 8, 8, 199, 70, 69, 68,
    ];

    private static ReadOnlySpan<byte> ShiftChroma =>
    [
        66, 36, 37, 38, 39, 40, 41, 75, 76, 77, 110, 239, 144, 81, 82, 83, 84, 85, 118, 183, 56, 57, 88, 89, 56, 89, 154, 57, 58, 57, 26, 141,
        57, 56, 58, 57, 58, 57, 184, 119, 214, 245, 116, 83, 82, 49, 80, 79, 78, 77, 44, 75, 41, 40, 39, 38, 37, 36, 34,
    ];

    private static ReadOnlySpan<byte> AddLuma =>
    [
        3, 9, 5, 12, 10, 35, 32, 29, 27, 50, 48, 45, 44, 41, 39, 37, 73, 70, 68, 65, 64, 61, 58, 56, 53, 50, 49, 46, 44, 41, 38, 36,
        68, 65, 63, 61, 58, 55, 53, 51, 48, 46, 45, 43, 41, 39, 38, 36, 35, 33, 32, 30, 29, 27, 26, 25, 48, 47, 46, 44, 43, 41, 40, 39,
        37, 36, 35, 34, 32, 31, 30, 28, 27, 26, 24, 23, 22, 20, 19, 37, 35, 34, 33, 31, 30, 29, 27, 26, 24, 23, 21, 20, 18, 17, 15, 29,
        27, 26, 24, 22, 21, 19, 17, 16, 14, 26, 25, 23, 21, 19, 18, 16, 15, 27, 25, 23, 21, 19, 17, 16, 14, 26, 25, 23, 21, 18, 17, 14,
        12, 17, 19, 13, 4, 9, 2, 11, 1, 7, 8, 0, 16, 3, 14, 6, 12, 10, 5, 15, 18, 11, 10, 13, 15, 16, 19, 20, 22, 24, 27, 15,
        18, 20, 22, 24, 26, 14, 17, 20, 22, 24, 27, 15, 18, 20, 23, 25, 28, 16, 19, 22, 25, 28, 32, 36, 21, 25, 29, 33, 38, 42, 45, 49,
        28, 31, 34, 37, 40, 42, 44, 47, 49, 50, 52, 54, 56, 57, 59, 60, 62, 64, 66, 67, 69, 35, 37, 39, 40, 42, 43, 45, 47, 48, 51, 52,
        54, 55, 57, 59, 60, 62, 63, 66, 67, 69, 71, 72, 38, 40, 42, 43, 46, 47, 49, 51, 26, 28, 30, 31, 33, 34, 18, 19, 11, 13, 7, 8,
    ];

    private static ReadOnlySpan<byte> AddChroma =>
    [
        3, 1, 2, 2, 2, 2, 3, 3, 7, 5, 7, 5, 8, 6, 11, 9, 7, 13, 11, 10, 9, 8, 7, 5, 9, 7, 6, 4, 7, 5, 8, 7,
        11, 8, 13, 11, 19, 15, 22, 23, 20, 33, 32, 28, 27, 29, 51, 77, 43, 45, 76, 81, 46, 82, 75, 55, 56, 144, 58, 80, 60, 74, 147, 63,
        143, 65, 66, 67, 68, 69, 70, 71, 72, 73, 74, 75, 76, 77, 78, 79, 80, 81, 82, 83, 84, 85, 86, 87, 88, 89, 90, 91, 27, 30, 21, 22,
        17, 14, 5, 6, 100, 54, 47, 50, 51, 53, 106, 107, 108, 109, 110, 111, 112, 113, 114, 115, 4, 117, 118, 92, 94, 121, 122, 3, 124, 103, 2, 1,
        0, 129, 130, 131, 120, 119, 126, 125, 136, 137, 138, 139, 140, 141, 142, 134, 135, 132, 133, 104, 64, 101, 62, 57, 102, 95, 93, 59, 61, 28, 97, 96,
        52, 49, 48, 29, 32, 25, 24, 46, 23, 98, 45, 44, 43, 20, 42, 41, 19, 18, 99, 40, 15, 39, 38, 16, 13, 12, 11, 37, 10, 9, 8, 36,
        7, 128, 127, 105, 123, 116, 35, 34, 33, 145, 31, 79, 42, 146, 78, 26, 83, 48, 49, 50, 44, 47, 26, 31, 30, 18, 17, 19, 21, 24, 25, 13,
        14, 16, 17, 18, 20, 21, 12, 14, 15, 9, 10, 6, 9, 6, 5, 8, 6, 12, 8, 10, 7, 9, 6, 4, 6, 2, 2, 3, 3, 3, 3, 2,
    ];
}
