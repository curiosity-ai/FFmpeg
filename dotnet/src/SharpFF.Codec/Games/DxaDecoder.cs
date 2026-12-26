// Port of libavcodec/dxa.c (LGPL-2.1-or-later).
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Codec.Games;

/// <summary>Feeble Files/ScummVM DXA: zlib around whole pictures, differences to the last one, or blocks of 4x4 pixels.</summary>
internal sealed class DxaDecoder : GameVideoDecoder
{
    private static ReadOnlySpan<byte> PaletteTag => "CMAP"u8;
    private static ReadOnlySpan<byte> EmptyTag => "NULL"u8;
    /// <summary>What a picture is.</summary>
    private const int Intra = 2, Difference = 3, OldIntra = 4, OldDifference = 5, Blocks12 = 12, Blocks13 = 13;
    /// <summary>A block may read as many bytes behind the end.</summary>
    private const int Padding = 16;

    private readonly byte[] _data;
    private int _size;
    private readonly ZLibDecoder _zlib = new();

    public DxaDecoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        if ((Par.Width & 3) != 0 || (Par.Height & 3) != 0) throw SharpFFException.InvalidData("dimensions are not a multiple of 4");
        Par.PixelFormat = PixelFormat.Pal8;
        _data = new byte[Par.Width * Par.Height * 2 + Padding];
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _zlib.Dispose();
        base.Dispose(disposing);
    }

    protected override bool DecodePicture(Packet pkt, Frame f)
    {
        var src = pkt.Data;
        if (src.StartsWith(PaletteTag))
        {
            src = src[4..];
            for (int i = 0; i < 256; i++)
            {
                uint color = 0;
                if (src.Length >= 3)
                {
                    color = (uint)(src[0] << 16 | src[1] << 8 | src[2]);
                    src = src[3..];
                }
                else src = default;
                BinaryPrimitives.WriteUInt32LittleEndian(Palette.AsSpan(4 * i), 0xFF000000 | color);
            }
        }
        Allocate(f);
        Palette.CopyTo(f.Data(1));
        if (src.StartsWith(EmptyTag)) Repeat(f);
        else
        {
            int kind = src.Length > 4 ? src[4] : 0;
            // the kind and the size
            if (kind != OldIntra) Decompress(src.Length > 9 ? src[9..] : default);
            DecodeKind(f, kind);
        }
        Keep(f);
        return true;
    }

    private static void SetType(Frame f, bool key) => (f.IsKey, f.PictureType) = (key, key ? PictureType.I : PictureType.P);

    private void Repeat(Frame f)
    {
        SetType(f, !Kept.HasBuffers);
        for (int y = 0; y < Par.Height; y++)
            if (Kept.HasBuffers) Kept.Row(0, y, Par.Width).CopyTo(f.Row(0, y, Par.Width));
            else f.Row(0, y, Par.Width).Clear();
    }

    private void Decompress(ReadOnlySpan<byte> src)
    {
        _zlib.Reset();
        if (_zlib.Decompress(src, _data.AsSpan(0, _data.Length - Padding), out _, out _size) != OperationStatus.Done) throw SharpFFException.InvalidData("Uncompress failed!");
        _data.AsSpan(_size, Padding).Clear();
    }

    private void DecodeKind(Frame f, int kind)
    {
        int width = Par.Width, height = Par.Height;
        if (kind is < Intra or > Blocks13 or (> OldDifference and < Blocks12)) throw SharpFFException.InvalidData($"Unknown/unsupported compression type {kind}");
        bool key = kind is Intra or OldIntra;
        if (!key && !Kept.HasBuffers) throw SharpFFException.InvalidData("Missing reference frame.");
        SetType(f, key);
        if (kind is Blocks12 or Blocks13) DecodeBlocks(f.Data(0), Kept.Data(0), f.Stride(0));
        else
            for (int y = 0; y < height; y++)
            {
                var line = _data.AsSpan(y * width, width);
                if (key) line.CopyTo(f.Row(0, y, width));
                else TensorPrimitives.Xor<byte>(line, Kept.Row(0, y, width), f.Row(0, y, width));
            }
    }

    /// <summary>Four bits of the coordinates of a motion vector: a sign and the size.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Signed(int v) => (v & 8) != 0 ? 8 - v : v;

    /// <summary>decode_13. Damaged data end the picture early.</summary>
    private void DecodeBlocks(Span<byte> dst, ReadOnlySpan<byte> reference, int stride)
    {
        int width = Par.Width, height = Par.Height, end = _size;
        ReadOnlySpan<byte> src = _data;
        uint dataSize = BinaryPrimitives.ReadUInt32BigEndian(src), vectorSize = BinaryPrimitives.ReadUInt32BigEndian(src[4..]);
        if (12L + (width * height >> 4) + dataSize + vectorSize > _size) return;
        // four streams: the kinds of the blocks, pixels, motion vectors, and masks
        int kinds = 12, data = kinds + (width * height >> 4), vectors = data + (int)dataSize, masks = vectors + (int)vectorSize;
        for (int y = 0; y < height; y += 4)
        {
            // Most blocks do not change.
            for (int i = 0; i < 4; i++) reference.Slice((y + i) * stride, width).CopyTo(dst[((y + i) * stride)..]);
            for (int x = 0; x < width; x += 4)
            {
                if (data > end || vectors > end || masks > end) return;
                int kind = src[kinds++], at = y * stride + x;
                if (kind is 0 or 5) continue;
                Vector128<byte> pixels;
                switch (kind)
                {
                    case 4:
                        int dx = Signed(src[vectors] >> 4), dy = Signed(src[vectors] & 15);
                        vectors++;
                        if (x < -dx || width - x - 4 < dx || y < -dy || height - y - 4 < dy) return;
                        pixels = Load(reference.Slice(at + dx + dy * stride, 3 * stride + 4), stride);
                        break;
                    case 1 or >= 10 and <= 15:
                        int mask = kind == 1 ? src[masks++] << 8 | src[masks++] : HalfMask(kind, src[masks++]);
                        pixels = Merge(src.Slice(data, 16), mask, Load(reference.Slice(at, 3 * stride + 4), stride));
                        data += BitOperations.PopCount((uint)mask);
                        break;
                    case 2:
                        pixels = Vector128.Create(src[data++]);
                        break;
                    case 3:
                        pixels = Vector128.Create(src.Slice(data, 16));
                        data += 16;
                        break;
                    case 8:
                        if (!DecodeParts(dst, reference, stride, x, y, src[masks++], ref data, ref vectors)) return;
                        continue;
                    case 32:
                        pixels = Vector128.ConditionalSelect(PixelMasks.FromLowest((uint)(src[masks] << 8 | src[masks + 1])), Vector128.Create(src[data + 1]), Vector128.Create(src[data]));
                        masks += 2;
                        data += 2;
                        break;
                    case 33 or 34:
                        // two bits for every pixel, from the lowest ones of a big-endian number
                        uint two = BinaryPrimitives.ReadUInt32BigEndian(src.Slice(masks, 4));
                        var v = Vector128.Create(two & 255, two >> 8 & 255, two >> 16 & 255, two >> 24);
                        v = (v | v << 6 | v << 12 | v << 18) & Vector128.Create(0x03030303u);
                        pixels = Vector128.ShuffleNative(Vector128.CreateScalar(BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(data, 4))).AsByte(), v.AsByte());
                        masks += 4;
                        data += kind - 30;
                        break;
                    default: return;
                }
                Store(pixels, dst.Slice(at, 3 * stride + 4), stride);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Load(ReadOnlySpan<byte> src, int stride) => Vector128.Create(
        BinaryPrimitives.ReadUInt32LittleEndian(src), BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(stride, 4)),
        BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(2 * stride, 4)), BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(3 * stride, 4))).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector128<byte> pixels, Span<byte> dst, int stride)
    {
        var rows = pixels.AsUInt32();
        BinaryPrimitives.WriteUInt32LittleEndian(dst, rows.ToScalar());
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(stride, 4), rows.GetElement(1));
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(2 * stride, 4), rows.GetElement(2));
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(3 * stride, 4), rows.GetElement(3));
    }

    /// <summary>The kinds from 10 to 15: 8 bits for one half of the pixels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int HalfMask(int kind, int bits)
    {
        ReadOnlySpan<byte> high = [0, 8, 8, 8, 4, 4, 0, 0], low = [0, 0, 8, 4, 0, 4, 0, 0];
        return (bits & 0xF0) << high[kind - 10] | (bits & 15) << low[kind - 10];
    }

    /// <summary>For the 8 bits of a mask, from the highest one, which of the new bytes each pixel is; 0x80 for old ones.</summary>
    private static readonly ulong[] s_expand = CreateExpand();

    private static ulong[] CreateExpand()
    {
        var t = new ulong[256];
        for (int m = 0; m < 256; m++)
        {
            ulong next = 0;
            for (int i = 0; i < 8; i++) t[m] |= ((m << i & 0x80) != 0 ? next++ : 0x80UL) << 8 * i;
        }
        return t;
    }

    /// <summary>Takes bytes of <paramref name="src"/> for the pixels whose bits are set.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Merge(ReadOnlySpan<byte> src, int mask, Vector128<byte> old)
    {
        int first = mask >> 8 & 255;
        var bytes = Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(src), BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(BitOperations.PopCount((uint)first), 8))).AsByte();
        var places = Vector128.Create(s_expand[first], s_expand[mask & 255] | 0x0808080808080808UL).AsByte();
        return Vector128.ConditionalSelect(Vector128.LessThan(places.AsSByte(), Vector128<sbyte>.Zero).AsByte(), old, Vector128.ShuffleNative(bytes, places & Vector128.Create((byte)15)));
    }

    /// <summary>The kind 8: four parts of 2x2 pixels. False: the data is damaged.</summary>
    private bool DecodeParts(Span<byte> dst, ReadOnlySpan<byte> reference, int stride, int x, int y, int mask, ref int data, ref int vectors)
    {
        ReadOnlySpan<byte> src = _data;
        for (int k = 0; k < 4; k++, mask <<= 2)
        {
            int px = x + (k & 1) * 2, py = y + (k & 2), at = py * stride + px;
            ushort first, second;
            switch (mask & 0xC0)
            {
                case 0x00: continue;
                case 0x40:
                    first = second = (ushort)(src[data++] * 0x0101);
                    break;
                case 0x80:
                    int dx = Signed(src[vectors] >> 4), dy = Signed(src[vectors] & 15);
                    vectors++;
                    if (px < -dx || Par.Width - px - 2 < dx || py < -dy || Par.Height - py - 2 < dy) return false;
                    int from = at + dx + dy * stride;
                    first = BinaryPrimitives.ReadUInt16LittleEndian(reference.Slice(from, 2));
                    second = BinaryPrimitives.ReadUInt16LittleEndian(reference.Slice(from + stride, 2));
                    break;
                default:
                    first = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(data, 2));
                    second = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(data + 2, 2));
                    data += 4;
                    break;
            }
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(at, 2), first);
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(at + stride, 2), second);
        }
        return true;
    }
}
