// Port of libavcodec/notchlc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Images;
using SharpFF.Codec.MiscVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Intermediate;

/// <summary>
/// NotchLC: a compressed set of textures. Luma has blocks of 4x4 samples between two values, with 1 to 4 bits per sample; alpha and
/// chroma have blocks of 16x16 samples. All planes have the full size and 12 bits.
/// </summary>
internal sealed class NotchLcDecoder : PictureDecoder
{
    private const int FormatLzf = 0, FormatLz4 = 1, FormatRaw = 2, Opaque = 4095;

    /// <summary>Where the parts of the uncompressed data are.</summary>
    private struct Layout
    {
        public int UvOffsets, LumaBlocks, AlphaBlocks, Uv, Alpha, Luma, End, LumaRows;
        public bool HasAlpha;
    }

    private byte[] _data = [];

    public NotchLcDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        (Par.PixelFormat, Par.ColorRange) = (PixelFormat.Yuva444p12le, ColorRange.Jpeg);
        (Par.ColorSpace, Par.ColorPrimaries, Par.ColorTransfer) = (0, 1, 13); // RGB, BT.709, IEC 61966-2-1
    }

    protected override bool DecodePicture(Packet packet, Frame frame)
    {
        if (packet.Size <= 40) throw SharpFFException.InvalidData("NotchLC: packet too small");
        var r = new ByteReader(packet.Data);
        if (r.LE32() != 0x4E4C4331) // NLC1
            throw SharpFFException.InvalidData("NotchLC: no signature");
        uint size = r.LE32();
        r.LE32(); // compressed size
        uint format = r.LE32();
        ReadOnlySpan<byte> data;
        switch (format)
        {
            case FormatLzf:
                if (Lz.DecompressLzf(r.Rest, ref _data, (int)Math.Min(size, int.MaxValue / 2)) < size) throw SharpFFException.InvalidData("NotchLC: missing data");
                data = _data.AsSpan(0, (int)size);
                break;
            case FormatLz4:
                if (r.Left < size / 255) throw SharpFFException.InvalidData("NotchLC: missing data");
                if (_data.Length < size + Lz.Slack) _data = new byte[size + Lz.Slack];
                Lz.DecompressLz4(r.Rest, _data, (int)size);
                data = _data.AsSpan(0, (int)size);
                break;
            case FormatRaw: data = packet.Data; break;
            default: throw SharpFFException.NotSupported($"NotchLC format {format}");
        }
        DecodeBlocks(new ByteReader(data) { Position = format == FormatRaw ? r.Position : 0 }, data, size, frame);
        return true;
    }

    private void DecodeBlocks(ByteReader r, ReadOnlySpan<byte> data, uint size, Frame frame)
    {
        int width = (int)r.LE32(), height = (int)r.LE32();
        ImageUtil.SetDimensions(Par, width, height);
        var layout = ReadLayout(ref r, size);
        ImageUtil.GetBuffer(frame, Par, Pictures);
        DecodeLuma(data, layout, frame);
        if (layout.HasAlpha) DecodeAlpha(data, layout, frame);
        else
            for (int y = 0; y < height; y++) Fill(frame.Row(3, y, 2 * width), Opaque);
        DecodeChroma(data, layout, frame);
    }

    private static Layout ReadLayout(ref ByteReader r, uint size)
    {
        var l = new Layout
        {
            UvOffsets = Words(r.LE32(), size), LumaBlocks = Words(r.LE32(), size), AlphaBlocks = Words(r.LE32(), size), Uv = Words(r.LE32(), size),
        };
        uint lumaSize = r.LE32();
        if (lumaSize >= uint.MaxValue / 4) throw Damaged();
        l.Alpha = Words(r.LE32(), size);
        Words(r.LE32(), size); // size of the alpha counts
        uint end = r.LE32();
        if (end > size || end <= lumaSize || end - lumaSize <= l.Alpha) throw Damaged();
        (l.End, l.Luma, l.LumaRows) = ((int)end, (int)(end - lumaSize), r.Position);
        l.HasAlpha = l.Luma - l.Alpha != l.AlphaBlocks;
        return l;

        static int Words(uint words, uint size) => words < uint.MaxValue / 4 && words * 4 < size && words * 4 <= int.MaxValue ? (int)(words * 4) : throw Damaged();
    }

    private static SharpFFException Damaged() => SharpFFException.InvalidData("NotchLC: damaged header");

    private static void Fill(Span<byte> row, int value)
    {
        int i = 0;
        var v = Vector256.Create((ushort)value).AsByte();
        for (; i <= row.Length - 32; i += 32) v.CopyTo(row[i..]);
        for (; i < row.Length; i += 2) BinaryPrimitives.WriteUInt16LittleEndian(row[i..], (ushort)value);
    }

    /// <summary>A block has two values of 12 bits and for each line the number of bits per sample; the samples are in the bit stream of the row.</summary>
    private static void DecodeLuma(ReadOnlySpan<byte> data, in Layout layout, Frame frame)
    {
        int width = frame.Width, height = frame.Height, stride = frame.Stride(0), blocks = width + 3 >> 2;
        var rows = new ByteReader(data) { Position = layout.LumaRows };
        if (data.Length - layout.LumaBlocks < (height + 3 >> 2) * blocks * 4) throw Damaged();
        var headers = data[layout.LumaBlocks..];
        for (int y = 0; y < height; y += 4)
        {
            int start = Math.Clamp(layout.Luma + (int)rows.LE32(), 0, data.Length);
            DecodeLumaRow(headers[..(4 * blocks)], new BitReaderLE(data[start..]), frame.Row(0, y), stride);
            headers = headers[(4 * blocks)..];
        }
    }

    /// <summary>2^19 / (2^bits - 1), rounded up: exact for all quotients that occur.</summary>
    private static ReadOnlySpan<uint> Inverse => [0, 1 << 19, 174763, 74899, 34953];

    private static void DecodeLumaRow(ReadOnlySpan<byte> headers, BitReaderLE reader, Span<byte> rows, int stride)
    {
        var bits = reader;
        Span<byte> row0 = rows[..stride], row1 = rows.Slice(stride, stride), row2 = rows.Slice(2 * stride, stride), row3 = rows.Slice(3 * stride, stride);
        for (int i = 0; i + 4 <= headers.Length; i += 4)
        {
            uint item = BinaryPrimitives.ReadUInt32LittleEndian(headers.Slice(i, 4));
            uint min = item & 4095, difference = (item >> 12 & 4095) - min;
            DecodeLine(ref bits, min, difference, (int)(item >> 24 & 3) + 1, row0.Slice(2 * i, 8));
            DecodeLine(ref bits, min, difference, (int)(item >> 26 & 3) + 1, row1.Slice(2 * i, 8));
            DecodeLine(ref bits, min, difference, (int)(item >> 28 & 3) + 1, row2.Slice(2 * i, 8));
            DecodeLine(ref bits, min, difference, (int)(item >> 30) + 1, row3.Slice(2 * i, 8));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DecodeLine(ref BitReaderLE bits, uint min, uint difference, int n, Span<byte> to)
    {
        uint codes = bits.Read(4 * n), max = (1u << n) - 1;
        if ((int)difference < 0)
        {
            DecodeFallingLine(codes, min, difference, n, to);
            return;
        }
        var code = Vector128.Create(codes, codes >> n, codes >> 2 * n, codes >> 3 * n) & Vector128.Create(max);
        var v = Vector128.Create(min) + ((code * Vector128.Create(difference) + Vector128.Create(max - 1)) * Vector128.Create(Inverse[n]) >> 19);
        BinaryPrimitives.WriteUInt64LittleEndian(to, Vector128.Narrow(v, v).AsUInt64().ToScalar());
    }

    /// <summary>With the larger value first the difference wraps around, as in C.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DecodeFallingLine(uint codes, uint min, uint difference, int n, Span<byte> to)
    {
        uint max = (1u << n) - 1;
        for (int i = 0; i < 4; i++)
        {
            uint code = codes >> i * n & max;
            BinaryPrimitives.WriteUInt16LittleEndian(to[(2 * i)..], (ushort)Math.Clamp((int)(min + (difference * code + max - 1) / max), 0, 4095));
        }
    }

    /// <summary>Blocks of 4x4 samples in groups of 16: transparent, opaque, or between two values with 3 bits per sample.</summary>
    private static void DecodeAlpha(ReadOnlySpan<byte> data, in Layout layout, Frame frame)
    {
        int width = frame.Width, height = frame.Height, stride = frame.Stride(3);
        if (data.Length - layout.AlphaBlocks < (height + 15 >> 4) * (width + 15 >> 4) * 8) throw Damaged();
        var groups = new ByteReader(data) { Position = layout.AlphaBlocks };
        for (int y = 0; y < height; y += 16)
        {
            var rows = frame.Row(3, y);
            for (int x = 0; x < width; x += 16)
            {
                uint kinds = groups.LE32(), offset = groups.LE32();
                if (offset >= uint.MaxValue / 4) throw Damaged();
                offset = offset * 4 + (uint)layout.Uv + (uint)layout.Alpha;
                if (offset >= (uint)layout.End) throw Damaged();
                var r = new ByteReader(data) { Position = (int)offset };
                for (int block = 0; block < 16; block++, kinds >>= 2)
                {
                    var to = rows[((block >> 2) * 4 * stride + 2 * x + (block & 3) * 8)..];
                    switch (kinds & 3)
                    {
                        case 0: FillBlock(to, stride, 0); break;
                        case 1: FillBlock(to, stride, 0x0FFF0FFF0FFF0FFF); break;
                        case 2: DecodeAlphaBlock(r.LE64(), to, stride); break;
                        default: throw Damaged();
                    }
                }
            }
        }
    }

    private static void FillBlock(Span<byte> to, int stride, ulong line)
    {
        for (int i = 0; i < 4; i++) BinaryPrimitives.WriteUInt64LittleEndian(to[(i * stride)..], line);
    }

    private static void DecodeAlphaBlock(ulong bits, Span<byte> to, int stride)
    {
        int a = Expand((int)bits & 255), b = Expand((int)(bits >> 8) & 255);
        bits >>= 16;
        for (int i = 0; i < 4; i++)
        {
            var line = to.Slice(i * stride, 8);
            for (int j = 0; j < 8; j += 2, bits >>= 3)
            {
                int code = (int)bits & 7;
                BinaryPrimitives.WriteUInt16LittleEndian(line.Slice(j, 2), (ushort)((uint)(a * (7 - code) + b * code + 6) / 7));
            }
        }
    }

    /// <summary>8 to 12 bits.</summary>
    private static int Expand(int v) => v << 4 | v >> 4;

    /// <summary>A group of 16x16 samples has one block of 4x4 colours for all, or for each quarter a block of 4x4, four blocks of 4x4, or nothing.</summary>
    private static void DecodeChroma(ReadOnlySpan<byte> data, in Layout layout, Frame frame)
    {
        int width = frame.Width, height = frame.Height, strideU = frame.Stride(1), strideV = frame.Stride(2);
        var offsets = new ByteReader(data) { Position = layout.UvOffsets };
        var r = new ByteReader(data);
        for (int y = 0; y < height; y += 16)
        {
            Span<byte> rowsU = frame.Row(1, y), rowsV = frame.Row(2, y);
            for (int x = 0; x < width; x += 16)
            {
                r.Seek((int)((uint)layout.Uv + offsets.LE32() * 4));
                uint whole = r.LE16(), split = r.LE16();
                Span<byte> u = rowsU[(2 * x)..], v = rowsV[(2 * x)..];
                if ((whole | split) == 0)
                {
                    DecodeColours(ref r, u, v, strideU, strideV, 4);
                    continue;
                }
                for (int quarter = 0; quarter < 4; quarter++, whole >>= 1)
                {
                    int row = quarter >> 1 << 3, column = (quarter & 1) << 4;
                    Span<byte> qu = u[(row * strideU + column)..], qv = v[(row * strideV + column)..];
                    if ((whole & 1) != 0) DecodeColours(ref r, qu, qv, strideU, strideV, 2);
                    else if (split != 0)
                        for (int i = 0; i < 4; i++)
                            DecodeColours(ref r, qu[((i >> 1) * 4 * strideU + (i & 1) * 8)..], qv[((i >> 1) * 4 * strideV + (i & 1) * 8)..], strideU, strideV, 1);
                    else
                        for (int i = 0; i < 8; i++)
                        {
                            qu.Slice(i * strideU, 16).Clear();
                            qv.Slice(i * strideV, 16).Clear();
                        }
                }
            }
        }
    }

    /// <summary>For four codes of 2 bits: the shuffle that takes these 16 bit elements.</summary>
    private static readonly ulong[] s_shuffles = Shuffles();

    private static ulong[] Shuffles()
    {
        var table = new ulong[256];
        for (int i = 0; i < 1024; i++) table[i >> 2] |= (ulong)((i >> 2 >> 2 * (i & 3) & 3) * 0x0202 + 0x0100) << 16 * (i & 3);
        return table;
    }

    /// <summary>A block of 4x4 colours between two colours; each covers <paramref name="scale"/> samples in both directions.</summary>
    private static void DecodeColours(ref ByteReader r, Span<byte> u, Span<byte> v, int strideU, int strideV, int scale)
    {
        uint ends = r.LE32(), codes = r.LE32();
        uint u0 = (uint)Expand((byte)ends), v0 = (uint)Expand((byte)(ends >> 8)), u1 = (uint)Expand((byte)(ends >> 16)), v1 = (uint)Expand((int)(ends >> 24));
        var palette = Vector128.Create((ushort)u0, (ushort)((2 * u0 + u1 + 2) / 3), (ushort)((u0 + 2 * u1 + 2) / 3), (ushort)u1,
            (ushort)v0, (ushort)((2 * v0 + v1 + 2) / 3), (ushort)((v0 + 2 * v1 + 2) / 3), (ushort)v1).AsByte();
        ReadOnlySpan<ulong> shuffles = s_shuffles.AsSpan(0, 256);
        for (int i = 0; i < 4; i++, codes >>= 8)
        {
            ulong shuffle = shuffles[(byte)codes];
            var line = Vector128.ShuffleNative(palette, Vector128.Create(shuffle, shuffle + 0x0808080808080808).AsByte());
            if (scale == 1)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(u[(i * strideU)..], line.AsUInt64().ToScalar());
                BinaryPrimitives.WriteUInt64LittleEndian(v[(i * strideV)..], line.AsUInt64().GetElement(1));
                continue;
            }
            Vector128<byte> lineU = Vector128.ShuffleNative(line, Twice), lineV = Vector128.ShuffleNative(line, Twice + Vector128.Create((byte)8));
            for (int j = scale * i; j < scale * (i + 1); j++)
            {
                Span<byte> toU = u.Slice(j * strideU, 8 * scale), toV = v.Slice(j * strideV, 8 * scale);
                if (scale == 2)
                {
                    lineU.CopyTo(toU);
                    lineV.CopyTo(toV);
                }
                else
                {
                    Vector128.ShuffleNative(lineU, Twice).CopyTo(toU);
                    Vector128.ShuffleNative(lineU, Twice + Vector128.Create((byte)8)).CopyTo(toU[16..]);
                    Vector128.ShuffleNative(lineV, Twice).CopyTo(toV);
                    Vector128.ShuffleNative(lineV, Twice + Vector128.Create((byte)8)).CopyTo(toV[16..]);
                }
            }
        }
    }

    /// <summary>Doubles the four samples of the low half.</summary>
    private static Vector128<byte> Twice
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Vector128.Create((byte)0, 1, 0, 1, 2, 3, 2, 3, 4, 5, 4, 5, 6, 7, 6, 7);
    }
}
