// Port of libavcodec/eamad.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Images;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Games;

/// <summary>Electronic Arts Madcow video: intra blocks as in MPEG-1 with another IDCT, and copies of blocks of the last picture with an offset for their brightness.</summary>
internal sealed class EaMadDecoder : GameVideoDecoder
{
    private const uint InterTag = 'M' | 'A' << 8 | 'D' << 16 | (uint)'m' << 24, UnusedTag = 'M' | 'A' << 8 | 'D' << 16 | (uint)'e' << 24;
    private const int HeaderSize = 24;

    private readonly short[] _matrix = new short[64];
    private readonly short[] _block = new short[64];
    private byte[] _bits = [];

    public EaMadDecoder(CodecParameters par, CodecOptions o) : base(par, o) => Par.PixelFormat = PixelFormat.Yuv420p;

    protected override bool DecodePicture(Packet pkt, Frame f)
    {
        var r = new ByteReader(pkt.Data);
        uint type = r.LE32();
        r.Skip(10);
        Par.FrameRate = Rational.Reduce(1000, r.LE16(), 1 << 30);
        int width = r.LE16(), height = r.LE16();
        r.Skip(1);
        SetQuantizer(r.U8());
        r.Skip(2);
        if (r.Left < 2) throw SharpFFException.InvalidData("Input data too small");
        if (width < 16 || height < 16) throw SharpFFException.InvalidData("Dimensions too small");
        if ((Par.Width != width || Par.Height != height) && width * (long)height / 2048 * 7 > r.Left)
        {
            Kept.Unref();
            throw SharpFFException.InvalidData("Input data too small");
        }
        ChangeSize(width, height);
        Allocate(f);

        bool inter = type is InterTag or UnusedTag;
        if (inter && !Kept.HasBuffers) MakeReference();
        // The bits are in words of 16 bits.
        int size = pkt.Size - HeaderSize, padded = size + 64;
        if (_bits.Length < padded) _bits = new byte[padded + padded / 16 + 32];
        EaBlocks.SwapBytes(pkt.Data[HeaderSize..], _bits, 2);
        _bits.AsSpan(size, 64).Clear();
        var bits = new BitReader(_bits.AsSpan(0, size + 64), size);
        for (int y = 0; y < height; y += 16) for (int x = 0; x < width; x += 16) DecodeMacroblock(ref bits, f, x, y, inter);
        if (type != UnusedTag) Keep(f);
        return true;
    }

    /// <summary>A black picture in place of a missing one.</summary>
    private void MakeReference()
    {
        Allocate(Kept);
        for (int p = 0; p < 3; p++) Kept.Data(p)[..((p == 0 ? Par.Height : Par.Height / 2) * Kept.Stride(p))].Fill((byte)(p == 0 ? 0 : 0x80));
    }

    /// <summary>calc_quant_matrix.</summary>
    private void SetQuantizer(int scale)
    {
        ReadOnlySpan<ushort> scales = EaBlocks.InverseScales;
        ReadOnlySpan<byte> intra = Mpeg12Data.DefaultIntraMatrix;
        _matrix[0] = (short)(scales[0] * intra[0] >> 11);
        for (int i = 1; i < 64; i++) _matrix[i] = (short)(scales[i] * intra[i] * scale + 32 >> 10);
    }

    private void DecodeMacroblock(ref BitReader r, Frame f, int x, int y, bool inter)
    {
        // which blocks are copied
        uint moved = 0;
        int dx = 0, dy = 0;
        if (inter && (r.ReadBit() ? 0 : 2 - (r.ReadBit() ? 1 : 0)) is var kind and < 2)
        {
            // The vector is there even if no block uses it.
            moved = kind == 0 ? 63 : r.Read(6);
            dx = ReadMotion(ref r);
            dy = ReadMotion(ref r);
        }
        for (int i = 0; i < 6; i++, moved >>= 1)
        {
            int plane = Math.Max(i - 3, 0), bx = plane == 0 ? x + (i & 1) * 8 : x / 2, by = plane == 0 ? y + (i & 2) * 4 : y / 2;
            int stride = f.Stride(plane);
            var dst = f.Data(plane).Slice(by * stride + bx, 7 * stride + 8);
            if ((moved & 1) == 0)
            {
                _block.AsSpan().Clear();
                if (!ReadBlock(ref r, _block, _matrix)) throw SharpFFException.InvalidData("ac-tex damaged");
                EaBlocks.Put(_block, dst, stride);
                continue;
            }
            int add = 2 * ReadMotion(ref r), oldStride = Kept.Stride(plane);
            // As in C, a vector may point into the space between the lines, but not out of the plane.
            int offset = plane == 0 ? (by + dy) * oldStride + bx + dx : (by + dy / 2) * oldStride + bx + dx / 2, height = plane == 0 ? Par.Height : Par.Height / 2;
            if ((uint)offset < (uint)((height - 7) * oldStride - 7)) Copy(Kept.Data(plane).Slice(offset, 7 * oldStride + 8), oldStride, dst, stride, add);
        }
    }

    private static int ReadMotion(ref BitReader r) => !r.ReadBit() ? 0 : (r.ReadBit() ? -16 : 1) + (int)r.Read(4);

    /// <summary>comp.</summary>
    private static void Copy(ReadOnlySpan<byte> src, int srcStride, Span<byte> dst, int stride, int add)
    {
        Vector128<byte> up = Vector128.Create((byte)Math.Max(add, 0)), down = Vector128.Create((byte)Math.Max(-add, 0));
        for (int y = 0; y < 8; y++)
        {
            var v = Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(y * srcStride, 8))).AsByte();
            v = Vector128.SubtractSaturate(Vector128.AddSaturate(v, up), down);
            BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(y * stride, 8), v.AsUInt64().ToScalar());
        }
    }

    /// <summary>decode_block_intra: like that of MPEG-1, but the escape codes have the level first, with 10 bits. The block has to be zero.</summary>
    private static bool ReadBlock(ref BitReader reader, Span<short> block, ReadOnlySpan<short> matrix)
    {
        block = block[..64];
        matrix = matrix[..64];
        ReadOnlySpan<byte> scan = Mpeg12Data.ZigZag;
        ReadOnlySpan<int> codes = Mpeg12Vlc.Rl1;
        var r = reader;
        block[0] = (short)((128 + r.ReadSigned(8)) * matrix[0]);
        for (int i = 0; ;)
        {
            ulong c = r.PeekCache();
            int e = codes[(int)(c >> 64 - Mpeg12Vlc.TexBits)], length = (sbyte)e;
            if (length < 0)
            {
                r.SkipUnchecked(Mpeg12Vlc.TexBits);
                c <<= Mpeg12Vlc.TexBits;
                e = codes[(e >> 16) + (int)(c >> 64 + length)];
                length = (sbyte)e;
            }
            c <<= length;
            int level = e >> 16, sign;
            if (level == Mpeg12Vlc.Eob)
            {
                r.SkipUnchecked(length);
                break;
            }
            if (level != 0)
            {
                i += (byte)(e >> 8);
                sign = (int)((long)c >> 63);
                r.SkipUnchecked(length + 1);
            }
            else
            {
                level = (int)((long)c >> 54);
                i += (int)(c << 10 >> 58) + 1;
                r.SkipUnchecked(length + 16);
                sign = level >> 31;
                level = (level ^ sign) - sign;
            }
            if (i > 63) return false;
            int j = scan[i & 63] & 63;
            level = (level * matrix[j] >> 4) - 1 | 1;
            block[j] = (short)((level ^ sign) - sign);
        }
        reader = r;
        return true;
    }
}
