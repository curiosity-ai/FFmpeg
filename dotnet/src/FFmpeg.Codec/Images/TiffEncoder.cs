// Port of libavcodec/tiffenc.c, rle.c (LGPL-2.1-or-later).
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using FFmpeg.Util;

namespace FFmpeg.Codec.Images;

/// <summary>TIFF with one image file directory after the picture. The deflate stream depends on the zlib implementation.</summary>
internal sealed class TiffEncoder : Encoder
{
    public static readonly PixelFormat[] Formats = [PixelFormat.Rgb24, PixelFormat.Rgb48le, PixelFormat.Pal8, PixelFormat.Rgba, PixelFormat.Rgba64le,
        PixelFormat.Gray, PixelFormat.Ya8, PixelFormat.Gray16le, PixelFormat.Ya16le, PixelFormat.Monob, PixelFormat.Monow, PixelFormat.Yuv420p,
        PixelFormat.Yuv422p, PixelFormat.Yuv440p, PixelFormat.Yuv444p, PixelFormat.Yuv410p, PixelFormat.Yuv411p];

    private const int Raw = 1, LzwCompression = 5, Deflate = 32946, PackBits = 32773;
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
        _dpi = o.GetInt("dpi", 72);
        _compression = o.GetValueOrDefault("compression_algo") switch
        {
            null or "packbits" => PackBits, "raw" => Raw, "lzw" => LzwCompression, "deflate" => Deflate,
            var s => int.TryParse(s, out int v) && v is PackBits or Raw or LzwCompression or Deflate ? v
                : throw FFmpegException.InvalidArgument($"Unable to parse option value \"{s}\" for compression_algo"),
        };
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
        long rows = _compression is Deflate or LzwCompression ? h : Math.Max(8192 / ((w * bpp >> 3) + 1), 1);
        _rowsPerStrip = (int)((rows - 1) / _subY + 1) * _subY;
        _rowBytes = checked((int)((((w - 1L) / _subX + 1) * bpp * _subX * _subY + 7) >> 3));
        if (h > (int.MaxValue - HeaderReserve) / (2L * _rowBytes + 4)) throw FFmpegException.InvalidArgument("TIFF picture too large");
        int strips = (h - 1) / _rowsPerStrip + 1;
        (_stripOffsets, _stripSizes) = (new int[strips], new int[strips]);
        _values = new byte[Math.Max(4 * strips, 768 * 2)];
        if (_yuv) _line = new byte[_rowBytes];
        if (_compression == PackBits) _equal = new byte[_rowBytes + 64 + 32];
        else if (_compression == LzwCompression) _lzw = new(true);
        else if (_compression == Deflate) _picture = new byte[checked(_rowBytes * _rowsPerStrip)];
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
        if (_compression == Deflate)
        {
            for (int y = 0, n = 0; y < h; y += _subY, n += _rowBytes) Row(f, y).CopyTo(_picture.AsSpan(n));
            int size = _rowBytes * ((h - 1) / _subY + 1);
            if (!ZLibEncoder.TryCompress(_picture.AsSpan(0, size), dst[_pos..], out int written, 6, 15)) throw FFmpegException.InvalidData("Encoding failed");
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
                if (_compression == PackBits) _pos += EncodePackBits(row, dst[_pos..]);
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

    /// <summary>
    /// ff_rle_encode for single bytes: runs of equal bytes, and groups of others that end where at least three equal bytes start.
    /// A bitmap of the bytes that equal their successor tells where that is.
    /// </summary>
    private int EncodePackBits(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        const int maxCount = 127, window = 57; // bits that a load at any position gives at least
        FindEqual(src, _equal);
        ReadOnlySpan<byte> equal = _equal;
        int o = 0;
        for (int x = 0, count; x < src.Length; x += count)
        {
            int max = Math.Min(maxCount, src.Length - x);
            ulong bits = Window(equal, x);
            if ((bits & 1) != 0)
            {
                int same = BitOperations.TrailingZeroCount(~bits);
                while (same < maxCount && same % window == 0)
                {
                    int more = BitOperations.TrailingZeroCount(~Window(equal, x + same));
                    same += more;
                    if (more < window) break;
                }
                count = Math.Min(same + 1, max);
                dst[o + 1] = src[x];
                dst[o] = (byte)(257 - count);
                o += 2;
                continue;
            }
            count = max;
            for (int i = 0; ; bits = Window(equal, x + i))
            {
                ulong run = bits & bits >> 1;
                if (run != 0)
                {
                    count = i + BitOperations.TrailingZeroCount(run);
                    break;
                }
                i += window - 1;
                if (i >= max - 2) break;
            }
            // two equal bytes at the end of the group are a run as well
            if (count >= max - 2) count = max >= 2 && (Window(equal, x + max - 2) & 1) != 0 ? max - 2 : max;
            dst[o] = (byte)(count - 1);
            src.Slice(x, count).CopyTo(dst[(o + 1)..]);
            o += count + 1;
        }
        return o;
    }

    /// <summary>The bits from x on; the topmost 7 may be missing.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Window(ReadOnlySpan<byte> bitmap, int x) =>
        (BinaryPrimitives.ReadUInt64LittleEndian(bitmap.Slice(x >> 3, 8)) >> (x & 7)) & (1UL << 57) - 1;

    /// <summary>Bit i is set if src[i] == src[i + 1]; 128 zeros follow.</summary>
    private static void FindEqual(ReadOnlySpan<byte> src, Span<byte> bitmap)
    {
        int i = 0;
        for (; i + 65 <= src.Length; i += 64)
        {
            var s = src.Slice(i, 65);
            ulong m;
            if (Vector512.IsHardwareAccelerated) m = Vector512.Equals(Vector512.Create(s[..64]), Vector512.Create(s[1..])).ExtractMostSignificantBits();
            else
            {
                m = Vector256.Equals(Vector256.Create(s[..32]), Vector256.Create(s.Slice(1, 32))).ExtractMostSignificantBits()
                    | (ulong)Vector256.Equals(Vector256.Create(s.Slice(32, 32)), Vector256.Create(s.Slice(33, 32))).ExtractMostSignificantBits() << 32;
            }
            BinaryPrimitives.WriteUInt64LittleEndian(bitmap.Slice(i >> 3, 8), m);
        }
        ulong last = 0;
        for (int k = i; k + 1 < src.Length; k++) last |= (src[k] == src[k + 1] ? 1UL : 0) << (k - i);
        BinaryPrimitives.WriteUInt64LittleEndian(bitmap[(i >> 3)..], last);
        bitmap.Slice((i >> 3) + 8, 24).Clear();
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
