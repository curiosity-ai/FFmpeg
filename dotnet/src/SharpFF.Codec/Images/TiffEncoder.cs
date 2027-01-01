// Port of libavcodec/tiffenc.c, rle.c (LGPL-2.1-or-later).
using SharpFF.Codec.Dsp;
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Codec.Images;

/// <summary>TIFF with one image file directory after the picture. The deflate stream depends on the zlib implementation.</summary>
internal sealed class TiffEncoder : Encoder
{
    public static readonly PixelFormat[] Formats = [PixelFormat.Rgb24, PixelFormat.Rgb48le, PixelFormat.Pal8, PixelFormat.Rgba, PixelFormat.Rgba64le,
        PixelFormat.Gray, PixelFormat.Ya8, PixelFormat.Gray16le, PixelFormat.Ya16le, PixelFormat.Monob, PixelFormat.Monow, PixelFormat.Yuv420p,
        PixelFormat.Yuv422p, PixelFormat.Yuv440p, PixelFormat.Yuv444p, PixelFormat.Yuv410p, PixelFormat.Yuv411p];

    private const int Raw = 1, LzwCompression = 5, Deflate = 32946, AdobeDeflate = 8, PackBits = 32773;
    private const int WhiteIsZero = 0, BlackIsZero = 1, Rgb = 2, Palette = 3, YCbCr = 6;
    private const ushort TypeString = 2, TypeShort = 3, TypeLong = 4, TypeRational = 5, TypeUndefined = 7;
    private const int EntrySize = 12, HeaderReserve = 16384;

    private readonly PixFmtDescriptor _desc;
    private readonly int _dpi, _compression, _photometric, _subX = 1, _subY = 1, _rowsPerStrip, _rowBytes;
    private readonly bool _yuv, _alpha;
    private readonly int[] _stripOffsets, _stripSizes;
    private readonly byte[] _line = [], _equal = [], _picture = [];
    private readonly byte[] _entries = new byte[32 * EntrySize], _values;
    private readonly LzwEncoder? _lzw;
    private int _entryCount, _pos;

    public TiffEncoder(CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o)
    {
        Par.CodecId = CodecId.Tiff;
        _dpi = o.GetInt("dpi", 72, 1, 65536);
        _compression = o.GetInt("compression_algo", PackBits, Raw, Deflate, ("packbits", PackBits), ("raw", Raw), ("lzw", LzwCompression), ("deflate", Deflate));
        if (_compression is not (PackBits or Raw or LzwCompression or Deflate or AdobeDeflate)) throw SharpFFException.InvalidArgument($"Unsupported compression method: {_compression}");
        _desc = PixelFormats.Get(par.PixelFormat);
        (_photometric, _alpha) = par.PixelFormat switch
        {
            PixelFormat.Rgba64le or PixelFormat.Rgba => (Rgb, true),
            PixelFormat.Rgb48le or PixelFormat.Rgb24 => (Rgb, false),
            PixelFormat.Ya8 or PixelFormat.Ya16le => (BlackIsZero, true),
            PixelFormat.Gray or PixelFormat.Gray16le or PixelFormat.Monob => (BlackIsZero, false),
            PixelFormat.Pal8 => (Palette, false),
            PixelFormat.Monow => (WhiteIsZero, false),
            _ => (YCbCr, false),
        };
        _yuv = _photometric == YCbCr;
        if (_yuv) (_subX, _subY) = (1 << _desc.Log2ChromaW, 1 << _desc.Log2ChromaH);
        long bpp = _desc.BitsPerPixel;
        int w = par.Width, h = par.Height;
        // one strip for the dictionary methods, else about 8 KB each
        long rows = _compression is Deflate or AdobeDeflate or LzwCompression ? h : Math.Max(8192 / ((w * bpp >> 3) + 1), 1);
        _rowsPerStrip = (int)((rows - 1) / _subY + 1) * _subY;
        _rowBytes = checked((int)((((w - 1L) / _subX + 1) * bpp * _subX * _subY + 7) >> 3));
        if (h > (int.MaxValue - HeaderReserve) / (2L * _rowBytes + 4)) throw SharpFFException.InvalidArgument("TIFF picture too large");
        int strips = (h - 1) / _rowsPerStrip + 1;
        (_stripOffsets, _stripSizes) = (new int[strips], new int[strips]);
        _values = new byte[Math.Max(4 * strips, 768 * 2)];
        if (_yuv) _line = new byte[_rowBytes];
        if (_compression == PackBits) _equal = new byte[ByteRuns.BitmapSize(_rowBytes)];
        else if (_compression == LzwCompression) _lzw = new(true);
        else if (_compression is Deflate or AdobeDeflate) _picture = new byte[checked(_rowBytes * _rowsPerStrip)];
    }

    protected override void Encode(Frame f)
    {
        int h = Par.Height;
        var icc = f.SideData?.Find(static s => s.Type == 15)?.Data ?? [];
        var pkt = NewPacket();
        var dst = pkt.Alloc(checked(h * (2 * _rowBytes + 4) + HeaderReserve + icc.Length + 1));
        BinaryPrimitives.WriteUInt32LittleEndian(dst, 0x002A4949); // "II", 42; the offset of the directory follows
        _pos = 8;
        EncodeStrips(f, dst);

        _entryCount = 0;
        AddLong(254, 0);
        AddLong(256, Par.Width);
        AddLong(257, h);
        Span<byte> v = _values;
        for (int i = 0; i < _desc.NbComponents; i++) BinaryPrimitives.WriteUInt16LittleEndian(v[(2 * i)..], (ushort)_desc.Comp[i].Depth);
        Add(dst, 258, TypeShort, _desc.NbComponents, v[..(2 * _desc.NbComponents)]);
        AddShort(259, _compression);
        AddShort(262, _photometric);
        Add(dst, 273, TypeLong, _stripOffsets.Length, Longs(v, _stripOffsets));
        if (f.SideData?.Find(static s => s.Type == 6) is { Data.Length: >= 36 } matrix && Exif.ToOrientation(matrix.Data) is >= 1 and <= 8 and var orientation)
            AddShort(274, orientation);
        AddShort(277, _desc.NbComponents);
        AddLong(278, _rowsPerStrip);
        Add(dst, 279, TypeLong, _stripSizes.Length, Longs(v, _stripSizes));
        Add(dst, 282, TypeRational, 1, Longs(v, [_dpi, 1]));
        var sar = Par.SampleAspectRatio;
        Rational y = sar.Num > 0 && sar.Den > 0 ? new Rational(_dpi, 1) * sar : new(_dpi, 1);
        Add(dst, 283, TypeRational, 1, Longs(v, [y.Num, y.Den]));
        AddShort(296, 2);
        if (!Options.BitExact)
        {
            var name = "Lavc63.36.102\0"u8;
            Add(dst, 305, TypeString, name.Length, name);
        }
        if (_photometric == Palette)
        {
            ReadOnlySpan<byte> pal = f.Row(1, 0, 1024);
            for (int i = 0; i < 256; i++)
                for (int c = 0; c < 3; c++) BinaryPrimitives.WriteUInt16LittleEndian(v[(2 * (i + 256 * c))..], (ushort)(pal[4 * i + 2 - c] * 257));
            Add(dst, 320, TypeShort, 768, v[..1536]);
        }
        if (_alpha) AddShort(338, 2);
        if (_yuv)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(v, (uint)(_subX | _subY << 16));
            Add(dst, 530, TypeShort, 2, v[..4]);
            if (Par.ChromaLocation == 3) AddShort(531, 2);
            Add(dst, 532, TypeRational, 6, Longs(v, [15, 1, 235, 1, 128, 1, 240, 1, 128, 1, 240, 1])); // CCIR Recommendation 601.1
        }
        if (icc.Length > 0) Add(dst, 34675, TypeUndefined, icc.Length, icc);

        BinaryPrimitives.WriteInt32LittleEndian(dst[4..], _pos);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[_pos..], (ushort)_entryCount);
        _entries.AsSpan(0, _entryCount * EntrySize).CopyTo(dst[(_pos + 2)..]);
        _pos += 2 + _entryCount * EntrySize;
        dst.Slice(_pos, 4).Clear();
        pkt.Shrink(_pos + 4);
        (pkt.Pts, pkt.Dts, pkt.Duration, pkt.Flags) = (f.Pts, f.Pts, f.Duration, PacketFlags.Key);
        Output(pkt);
    }

    // ------------------------------------------------------------------ picture

    private void EncodeStrips(Frame f, Span<byte> dst)
    {
        int h = Par.Height;
        if (_compression is Deflate or AdobeDeflate)
        {
            for (int y = 0, n = 0; y < h; y += _subY, n += _rowBytes) Row(f, y).CopyTo(_picture.AsSpan(n));
            int size = _rowBytes * ((h - 1) / _subY + 1);
            if (!ZLibEncoder.TryCompress(_picture.AsSpan(0, size), dst[_pos..], out int written, 6, 15)) throw SharpFFException.InvalidData("Encoding failed");
            (_stripOffsets[0], _stripSizes[0]) = (_pos, written);
            _pos += written;
            return;
        }
        if (_lzw is not null)
        {
            _lzw.Start();
            for (int y = 0; y < h; y += _subY) _lzw.Encode(Row(f, y), dst[_pos..]);
            _stripOffsets[0] = _pos;
            _stripSizes[0] = _lzw.Finish(dst[_pos..]);
            _pos += _stripSizes[0];
            return;
        }
        for (int s = 0; s < _stripOffsets.Length; s++)
        {
            int start = _pos;
            for (int y = s * _rowsPerStrip, end = Math.Min(y + _rowsPerStrip, h); y < end; y += _subY)
            {
                var row = Row(f, y);
                if (_compression == PackBits) _pos += ByteRuns.Encode(row, dst[_pos..], _equal, runXor: -1, runAdd: 258, rawAdd: -1);
                else
                {
                    row.CopyTo(dst[_pos..]);
                    _pos += row.Length;
                }
            }
            (_stripOffsets[s], _stripSizes[s]) = (start, _pos - start);
        }
    }

    private ReadOnlySpan<byte> Row(Frame f, int y)
    {
        if (!_yuv) return f.Row(0, y, _rowBytes);
        PackYuv(f, _line, y);
        return _line;
    }

    /// <summary>pack_yuv: the luma samples that share a chroma sample, row by row, then Cb and Cr. The last column and row are repeated.</summary>
    private void PackYuv(Frame f, Span<byte> dst, int y)
    {
        int w = Par.Width, units = (w - 1) / _subX + 1, step = _subX * _subY + 2;
        ReadOnlySpan<byte> u = f.Row(1, y / _subY, units), v = f.Row(2, y / _subY, units);
        for (int j = 0; j < _subY; j++)
        {
            ReadOnlySpan<byte> luma = f.Row(0, Math.Min(y + j, Par.Height - 1), w);
            for (int k = 0; k < _subX; k++)
                for (int x = k, o = j * _subX + k; o < dst.Length; x += _subX, o += step) dst[o] = luma[Math.Min(x, w - 1)];
        }
        for (int i = 0, o = step - 2; i < u.Length && i < v.Length; i++, o += step) (dst[o], dst[o + 1]) = (u[i], v[i]);
    }

    // ------------------------------------------------------------------ directory

    private static ReadOnlySpan<byte> Longs(Span<byte> to, ReadOnlySpan<int> values)
    {
        for (int i = 0; i < values.Length; i++) BinaryPrimitives.WriteInt32LittleEndian(to[(4 * i)..], values[i]);
        return to[..(4 * values.Length)];
    }

    private void AddShort(int tag, int value) => BinaryPrimitives.WriteUInt16LittleEndian(NewEntry(tag, TypeShort, 1), (ushort)value);
    private void AddLong(int tag, int value) => BinaryPrimitives.WriteInt32LittleEndian(NewEntry(tag, TypeLong, 1), value);

    /// <summary>add_entry: values that do not fit into the entry go to an even offset of the file. Strings never do.</summary>
    private void Add(Span<byte> dst, int tag, ushort type, int count, ReadOnlySpan<byte> values)
    {
        var place = NewEntry(tag, type, count);
        if (values.Length <= 4 && type != TypeString)
        {
            values.CopyTo(place);
            return;
        }
        if ((_pos & 1) != 0) dst[_pos++] = 0;
        BinaryPrimitives.WriteInt32LittleEndian(place, _pos);
        values.CopyTo(dst[_pos..]);
        _pos += values.Length;
    }

    /// <summary>Returns the 4 bytes for the value or its offset. As in C, bytes that a short value leaves keep what they had before.</summary>
    private Span<byte> NewEntry(int tag, ushort type, int count)
    {
        var e = _entries.AsSpan(_entryCount++ * EntrySize, EntrySize);
        BinaryPrimitives.WriteUInt16LittleEndian(e, (ushort)tag);
        BinaryPrimitives.WriteUInt16LittleEndian(e[2..], type);
        BinaryPrimitives.WriteInt32LittleEndian(e[4..], count);
        return e[8..];
    }
}
