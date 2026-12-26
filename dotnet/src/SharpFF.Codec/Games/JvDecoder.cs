// Port of libavcodec/jvdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Images;
using SharpFF.Codec.MiscVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Games;

/// <summary>Bitmap Brothers JV video: blocks of 8x8 pixels with one or two colours, split into smaller ones if that is not enough.</summary>
internal sealed class JvDecoder : KeptFrameDecoder
{
    /// <summary>What a block is, two bits at every size. The parts of the smallest blocks are pixels.</summary>
    private const int Same = 0, OneColor = 1, TwoColors = 2;
    private const int HeaderSize = 5;

    public JvDecoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        if (Par.Width == 0 || Par.Height == 0 || (Par.Width & 7) != 0 || (Par.Height & 7) != 0) throw SharpFFException.InvalidArgument($"Invalid video dimensions: {Par.Width}x{Par.Height}");
        Par.PixelFormat = PixelFormat.Pal8;
    }

    /// <summary>C keeps the picture.</summary>
    protected override void ResetState() => ResetTimestamps();

    protected override void Decode(Packet pkt)
    {
        var data = pkt.Data;
        if (data.Length == 0) return;
        if (data.Length < 6) throw SharpFFException.InvalidData("packet too small");
        int size = BinaryPrimitives.ReadInt32LittleEndian(data), type = data[4], end = HeaderSize;
        if (size != 0)
        {
            if (size < 0 || size > data.Length - HeaderSize) throw SharpFFException.InvalidData($"video size {size} invalid");
            switch (type)
            {
                case 0 or 1:
                    Reget();
                    if (Par.Height / 8 * (Par.Width / 8) > 4L * size) throw SharpFFException.InvalidData("Insufficient input data for dimensions");
                    DecodeBlocks(new(pkt.PaddedData[HeaderSize..], size), Kept.Data(0), Kept.Stride(0));
                    end += size;
                    break;
                case 2:
                    Kept.Unref();
                    ImageUtil.GetBuffer(Kept, Par, Pictures);
                    for (int y = 0; y < Par.Height; y++) Kept.Row(0, y, Par.Width).Fill(data[HeaderSize]);
                    end++;
                    break;
                default: throw SharpFFException.InvalidData($"unsupported frame type {type}");
            }
        }
        if (data.Length - end >= 3 * 256) ReadPalette(data[end..]);
        if (size == 0) return;
        Palette.CopyTo(Kept.Data(1));
        OutputKept(pkt);
    }

    private void ReadPalette(ReadOnlySpan<byte> src)
    {
        for (int i = 0; i < 256; i++)
        {
            // from 6 to 8 bits
            uint v = (uint)(src[3 * i] << 16 | src[3 * i + 1] << 8 | src[3 * i + 2]);
            BinaryPrimitives.WriteUInt32LittleEndian(Palette.AsSpan(4 * i), 0xFF000000 | v << 2 | v >> 4 & 0x30303);
        }
    }

    private void DecodeBlocks(CheckedBitReader r, Span<byte> dst, int stride)
    {
        for (int y = 0; y < Par.Height; y += 8)
        {
            var line = dst.Slice(y * stride, 7 * stride + Par.Width);
            for (; line.Length >= 7 * stride + 8; line = line[8..])
            {
                switch (r.Read(2))
                {
                    case Same: break;
                    case OneColor:
                        ulong color = r.Read(8) * 0x0101010101010101UL;
                        for (int o = 0; o <= 7 * stride; o += stride) BinaryPrimitives.WriteUInt64LittleEndian(line.Slice(o, 8), color);
                        break;
                    case TwoColors:
                        ReadColors(ref r, out var zero, out var one);
                        // from the lowest line to the highest
                        for (int o = 6 * stride; o >= 0; o -= 2 * stride)
                        {
                            var v = Vector128.ConditionalSelect(PixelMasks.FromHighest(r.Read(16)), one, zero).AsUInt64();
                            BinaryPrimitives.WriteUInt64LittleEndian(line.Slice(o, 8), v.ToScalar());
                            BinaryPrimitives.WriteUInt64LittleEndian(line.Slice(o + stride, 8), v.GetElement(1));
                        }
                        break;
                    default:
                        for (int o = 0; o <= 4 * stride; o += 4 * stride)
                        {
                            DecodeBlock4(ref r, line.Slice(o, 3 * stride + 4), stride);
                            DecodeBlock4(ref r, line.Slice(o + 4, 3 * stride + 4), stride);
                        }
                        break;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ReadColors(ref CheckedBitReader r, out Vector128<byte> zero, out Vector128<byte> one)
    {
        uint colors = r.Read(16);
        (zero, one) = (Vector128.Create((byte)(colors >> 8)), Vector128.Create((byte)colors));
    }

    private static void DecodeBlock4(ref CheckedBitReader reader, Span<byte> dst, int stride)
    {
        var r = reader;
        switch (r.Read(2))
        {
            case Same: break;
            case OneColor:
                uint color = r.Read(8) * 0x01010101;
                for (int o = 0; o <= 3 * stride; o += stride) BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(o, 4), color);
                break;
            case TwoColors:
                ReadColors(ref r, out var zero, out var one);
                var v = Vector128.ConditionalSelect(PixelMasks.FromHighest(r.Read(16)), one, zero).AsUInt32();
                for (int y = 0; y < 4; y++) BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(y * stride, 4), v.GetElement(y));
                break;
            default:
                for (int i = 0; i < 4; i++)
                {
                    int o = (i & 2) * stride + (i & 1) * 2;
                    uint pixels;
                    switch (r.Read(2))
                    {
                        case Same: continue;
                        case OneColor:
                            pixels = r.Read(8) * 0x01010101;
                            break;
                        case TwoColors:
                            uint two = r.Read(20), map = two & 15;
                            two >>= 4;
                            // the first bit is that of the first pixel
                            pixels = 0;
                            for (int k = 0; k < 4; k++) pixels = pixels << 8 | ((map >> k & 1) != 0 ? two & 255 : two >> 8);
                            break;
                        default:
                            pixels = BinaryPrimitives.ReverseEndianness(r.Read(32));
                            break;
                    }
                    BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(o, 2), (ushort)pixels);
                    BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(o + stride, 2), (ushort)(pixels >> 16));
                }
                break;
        }
        reader = r;
    }
}
