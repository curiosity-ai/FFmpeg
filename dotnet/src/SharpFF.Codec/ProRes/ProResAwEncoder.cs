// Port of libavcodec/proresenc_anatoliy.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using SharpFF.Util;

namespace SharpFF.Codec.ProRes;

/// <summary>The "prores" (alias "prores_aw") encoder: rate control by adapting the quantiser from slice to slice.</summary>
internal sealed class ProResAwEncoder : Encoder
{
    private const int SliceWidth = 8;
    private static ReadOnlySpan<int> QpStart => [8, 3, 2, 1, 1, 1];
    private static ReadOnlySpan<int> QpEnd => [13, 9, 6, 6, 5, 4];
    private static ReadOnlySpan<int> Bitrate => [1000, 2100, 3500, 5400, 7000, 10000];

    private readonly int _profile;
    private readonly bool _interlaced, _alpha, _is422;
    private readonly byte[] _vendor;
    private readonly byte[] _scan;
    private readonly byte[] _lumaMatrix, _chromaMatrix;
    private readonly short[][] _lumaQ = new short[16][], _chromaQ = new short[16][]; // in scan order
    private readonly ProResPlane[] _planes = [new(), new(), new()];
    private readonly byte[] _fill = new byte[SliceWidth * 16 * 16 * 2];
    private readonly ushort[] _fillAlpha = new ushort[SliceWidth * 256];
    private readonly byte[] _buffer;
    private readonly int[] _sizes = new int[3];

    public ProResAwEncoder(CodecParameters par, Rational timeBase, CodecOptions options) : base(par, timeBase, options)
    {
        Par.BitsPerRawSample = 10;
        _interlaced = options.TryGetValue("flags", out var flags) && flags.Contains("ildct");
        _scan = (_interlaced ? ProResData.InterlacedScan : ProResData.ProgressiveScan).ToArray();
        if ((Par.Width & 1) != 0) throw SharpFFException.InvalidArgument("frame width needs to be multiple of 2");
        if (Par.Width > 65534 || Par.Height > 65535) throw SharpFFException.InvalidArgument("The maximum dimensions are 65534x65535");
        _vendor = Encoding.Latin1.GetBytes(options.GetValueOrDefault("vendor", "fmpg"));
        if (_vendor.Length != 4) throw SharpFFException.InvalidArgument("vendor ID should be 4 bytes");
        int profile = ProResPlane.ParseProfile(options.GetValueOrDefault("profile"));
        bool is444 = Par.PixelFormat != PixelFormat.Yuv422p10le;
        if (profile == -99) profile = is444 ? 4 : 2;
        else if (profile is < 0 or > 5 || is444 != profile >= 4) throw SharpFFException.InvalidArgument($"profile {profile} does not fit the pixel format");
        _profile = Par.Profile = profile;
        _is422 = profile < 4;
        _alpha = Par.PixelFormat == PixelFormat.Yuva444p10le;
        if (_alpha) Par.BitsPerCodedSample = 32;
        Par.CodecTag = ProResPlane.Tag(profile);
        // QMAT_LUMA / QMAT_CHROMA
        _lumaMatrix = ProResData.QuantMatrix(profile switch { 0 => 0, 1 => 2, 2 => 3, 5 => 5, _ => 4 }).ToArray();
        _chromaMatrix = ProResData.QuantMatrix(profile switch { 0 => 1, 1 => 2, 2 => 3, _ => 4 }).ToArray();
        for (int q = 0; q < 16; q++)
        {
            _lumaQ[q] = new short[64];
            _chromaQ[q] = new short[64];
            for (int i = 0; i < 64; i++)
            {
                _lumaQ[q][i] = (short)(_lumaMatrix[_scan[i]] * (q + 1));
                _chromaQ[q][i] = (short)(_chromaMatrix[_scan[i]] * (q + 1));
            }
        }
        _buffer = new byte[checked((int)((long)MathUtil.Align(Par.Width, 16) * MathUtil.Align(Par.Height, 16) * 16 + 500 + 2 * 16384))];
    }

    protected override void Encode(Frame f)
    {
        const int headerSize = 148;
        var buf = _buffer.AsSpan();
        "icpf"u8.CopyTo(buf[4..]);
        var h = buf[8..];
        BinaryPrimitives.WriteUInt16BigEndian(h, headerSize);
        BinaryPrimitives.WriteUInt16BigEndian(h[2..], (ushort)(_is422 ? 0 : 1));
        _vendor.CopyTo(h[4..]);
        BinaryPrimitives.WriteUInt16BigEndian(h[8..], (ushort)Par.Width);
        BinaryPrimitives.WriteUInt16BigEndian(h[10..], (ushort)Par.Height);
        int flags = _is422 ? 0x80 : 0xC0;
        bool topFirst = false;
        if (_interlaced)
        {
            // progressive frames count as top field first
            topFirst = (f.Flags & FrameFlags.TopFieldFirst) != 0 || (f.Flags & FrameFlags.Interlaced) == 0;
            flags |= topFirst ? 0x04 : 0x08;
        }
        h[12] = (byte)flags;
        h[13] = 0;
        ProResPlane.WriteColour(h[14..], f);
        h[17] = (byte)(_alpha ? 2 : 0);
        h[18] = 0;
        h[19] = 3;
        _lumaMatrix.CopyTo(h[20..]);
        _chromaMatrix.CopyTo(h[84..]);
        int size = 8 + headerSize;
        size += EncodePicture(f, buf[size..], topFirst);
        if (_interlaced) size += EncodePicture(f, buf[size..], !topFirst);
        BinaryPrimitives.WriteInt32BigEndian(buf, size);
        var pkt = NewPacket();
        ProResPlane.FinishPacket(pkt, f, buf[..size], TimeBase);
        Output(pkt);
    }

    private int EncodePicture(Frame f, Span<byte> buf, bool topField)
    {
        int mbWidth = (Par.Width + 15) >> 4;
        int height = !_interlaced ? Par.Height : topField ? (Par.Height + 1) / 2 : Par.Height / 2;
        int mbHeight = (height + 15) >> 4;
        int perLine = mbWidth / SliceWidth + BitOperations.PopCount((uint)(mbWidth % SliceWidth));
        int qp = QpStart[_profile], table = 8, pos = 8 + perLine * mbHeight * 2;
        for (int mbY = 0; mbY < mbHeight; mbY++)
        {
            int count = SliceWidth;
            for (int mbX = 0; mbX < mbWidth; mbX += count)
            {
                while (mbWidth - mbX < count) count >>= 1;
                bool edge = (height & 15) != 0 && mbY == mbHeight - 1 || (Par.Width & 15) != 0 && mbX + count == mbWidth;
                int size = EncodeSlice(f, mbX, mbY, count, buf[pos..], edge, ref qp, topField);
                BinaryPrimitives.WriteUInt16BigEndian(buf[table..], (ushort)size);
                table += 2;
                pos += size;
            }
        }
        buf[0] = 8 << 3;
        BinaryPrimitives.WriteInt32BigEndian(buf[1..], pos);
        BinaryPrimitives.WriteUInt16BigEndian(buf[5..], (ushort)(perLine * mbHeight));
        buf[7] = 3 << 4;
        return pos;
    }

    private int EncodeSlice(Frame f, int mbX, int mbY, int mbCount, Span<byte> buf, bool edge, ref int qp, bool topField)
    {
        int header = _alpha ? 8 : 6, field = _interlaced ? 1 : 0;
        for (int p = 0; p < 3; p++)
        {
            bool half = p > 0 && _is422;
            int blocks = half ? 2 : 4, stride = f.Stride(p) << field, mbShift = half ? 3 : 4;
            if (edge)
            {
                int w = mbCount << mbShift;
                Fill(f, p, mbX << mbShift, mbY << 4, Par.Width >> (half ? 1 : 0), w, topField);
                _planes[p].Load(_fill, w * 2, mbCount, blocks, p > 0, _scan);
            }
            else
            {
                int pos = (mbY << 4) * stride + (mbX << (mbShift + 1));
                if (_interlaced && !topField) pos += f.Stride(p);
                _planes[p].Load(f.Data(p)[pos..], stride, mbCount, blocks, p > 0, _scan);
            }
        }

        var data = buf[header..];
        int size = EncodePlanes(data, qp);
        if (!edge)
        {
            int target = mbCount * Bitrate[_profile] >> 2;
            int low = (target - (target >> 3)) >> 3, high = (target + (target >> 3)) >> 3; // 12% bitrate fluctuation
            if (size > high)
                while (size > high && qp < QpEnd[_profile]) size = EncodePlanes(data, ++qp);
            else
                while (size < low && qp > QpStart[_profile]) size = EncodePlanes(data, --qp);
        }
        buf[0] = (byte)(header << 3);
        buf[1] = (byte)qp;
        BinaryPrimitives.WriteUInt16BigEndian(buf[2..], (ushort)_sizes[0]);
        BinaryPrimitives.WriteUInt16BigEndian(buf[4..], (ushort)_sizes[1]);
        if (!_alpha) return header + size;
        BinaryPrimitives.WriteUInt16BigEndian(buf[6..], (ushort)_sizes[2]);
        FillAlpha(f, mbX << 4, mbY << 4, mbCount << 4, topField);
        return header + size + ProResPlane.EncodeAlpha(data[size..], _fillAlpha.AsSpan(0, mbCount * 256), 16);
    }

    private int EncodePlanes(Span<byte> buf, int qp)
    {
        int size = 0;
        for (int p = 0; p < 3; p++) size += _sizes[p] = _planes[p].Encode(buf[size..], (p == 0 ? _lumaQ : _chromaQ)[qp - 1]);
        return size;
    }

    private (int Pos, int Stride, int Rows) Area(Frame f, int p, int x, int y, bool topField)
    {
        int stride = f.Stride(p);
        return !_interlaced ? (y * stride + x * 2, stride, Math.Min(Par.Height - y, 16))
            : (y * stride * 2 + x * 2 + (topField ? 0 : stride), stride * 2, Math.Min((Par.Height + (topField ? 1 : 0)) / 2 - y, 16));
    }

    /// <summary>subimage_with_fill: extends the picture to complete macroblocks.</summary>
    private void Fill(Frame f, int p, int x, int y, int planeWidth, int width, bool topField)
    {
        var (pos, stride, rows) = Area(f, p, x, y, topField);
        var src = f.Data(p)[pos..];
        int box = Math.Min(planeWidth - x, width) * 2, line = width * 2;
        for (int i = 0; i < 16; i++)
        {
            var d = _fill.AsSpan(i * line, line);
            if (i >= rows)
            {
                _fill.AsSpan((i - 1) * line, line).CopyTo(d);
                continue;
            }
            src.Slice(i * stride, box).CopyTo(d);
            for (int j = box; j < line; j++) d[j] = d[j - 2];
        }
    }

    /// <summary>subimage_alpha_with_fill: 10 to 16 bit; the padding is shifted twice, as in C.</summary>
    private void FillAlpha(Frame f, int x, int y, int width, bool topField)
    {
        var (pos, stride, rows) = Area(f, 3, x, y, topField);
        var src = f.Data(3)[pos..];
        int box = Math.Min(Par.Width - x, width);
        for (int i = 0; i < 16; i++)
        {
            var d = _fillAlpha.AsSpan(i * width, width);
            if (i >= rows)
            {
                _fillAlpha.AsSpan((i - 1) * width, width).CopyTo(d);
                continue;
            }
            Bytes.Read(src.Slice(i * stride, box * 2), d[..box]);
            for (int j = 0; j < box; j++) d[j] <<= 6;
            d[box..].Fill((ushort)(d[box - 1] << 6));
        }
    }
}
