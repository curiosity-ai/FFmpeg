// Port of libavcodec/eatgq.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Images;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Games;

/// <summary>Electronic Arts TGQ video: macroblocks of DCT blocks, of blocks with one value each, or copied from the last picture.</summary>
internal sealed class EaTgqDecoder : GameVideoDecoder
{
    /// <summary>The kinds of macroblocks; larger numbers are the size of the coefficients.</summary>
    private const int Motion = 1, OneLuma = 3, Constant = 6, SpacedConstant = 12;

    private readonly int[] _quantizer = new int[64];
    private readonly short[] _blocks = new short[6 * 64];

    public EaTgqDecoder(CodecParameters par, CodecOptions o) : base(par, o) => (Par.PixelFormat, Par.FrameRate) = (PixelFormat.Yuv420p, new(15, 1));

    protected override bool DecodePicture(Packet pkt, Frame f)
    {
        var data = pkt.Data;
        if (data.Length < 16) throw SharpFFException.InvalidData("truncated header");
        bool bigEndian = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) > 0xFFFFF;
        var r = new ByteReader(data) { Position = 8 };
        int width = bigEndian ? r.BE16() : r.LE16(), height = bigEndian ? r.BE16() : r.LE16();
        ChangeSize(width, height);
        SetQuantizer(r.U8());
        r.Skip(3);
        if (r.Left < (width + 15 >> 4) * (height + 15 >> 4)) throw SharpFFException.InvalidData("packet too small");
        Allocate(f);
        f.IsKey = true;
        for (int y = 0; y < height; y += 16) for (int x = 0; x < width; x += 16) DecodeMacroblock(ref r, pkt, f, x, y);
        Keep(f);
        return true;
    }

    /// <summary>tgq_calculate_qtable.</summary>
    private void SetQuantizer(int quantizer)
    {
        int a = 14 * (100 - quantizer) / 100 + 1, b = 11 * (100 - quantizer) / 100 + 4;
        for (int i = 0; i < 64; i++) _quantizer[i] = (a * ((i >> 3) + (i & 7)) / (7 + 7) + b) * EaBlocks.InverseScales[i] >> 14 - 4;
    }

    private void DecodeMacroblock(ref ByteReader r, Packet pkt, Frame f, int x, int y)
    {
        int mode = r.U8();
        if (mode > SpacedConstant)
        {
            _blocks.AsSpan().Clear();
            int size = Math.Min(r.Left, mode);
            if (!ReadBlocks(pkt.PaddedData[r.Position..], size))
            {
                // The bits do not end with the macroblock. C reads on, but only a little: the slow way.
                _blocks.AsSpan().Clear();
                ReadDamagedBlocks(pkt.PaddedData[r.Position..], size);
            }
            for (int i = 0; i < 6; i++)
            {
                _blocks[64 * i] += 128 << 4;
                EaBlocks.Put(_blocks.AsSpan(64 * i, 64), Block(f, i, x, y, out int stride), stride);
            }
            r.Skip(mode);
            return;
        }
        ulong dc = 0;
        switch (mode)
        {
            case Motion:
                int v = r.U8();
                CopyMacroblock(f, x, y, x - ((v >> 4 ^ 8) - 8), y - ((v & 15 ^ 8) - 8));
                return;
            case OneLuma:
                dc = r.U8() * 0x01010101u;
                dc |= (ulong)r.U8() << 32;
                dc |= (ulong)r.U8() << 40;
                break;
            case Constant:
                if (r.Left < 6) throw SharpFFException.InvalidData("packet too small");
                for (int i = 0; i < 6; i++) dc |= (ulong)r.U8() << 8 * i;
                break;
            case SpacedConstant:
                for (int i = 0; i < 6; i++)
                {
                    dc |= (ulong)r.U8() << 8 * i;
                    r.Skip(1);
                }
                break;
            default: throw SharpFFException.InvalidData($"unsupported mb mode {mode}");
        }
        for (int i = 0; i < 6; i++, dc >>= 8) EaBlocks.PutConstant(MathUtil.ClipUInt8((sbyte)dc * _quantizer[0] + 2056 >> 4), Block(f, i, x, y, out int stride), stride);
    }

    /// <summary>One of the six blocks of the macroblock at x, y.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Span<byte> Block(Frame f, int i, int x, int y, out int stride)
    {
        int plane = Math.Max(i - 3, 0);
        stride = f.Stride(plane);
        return f.Data(plane)[(plane == 0 ? (y + (i & 2) * 4) * stride + x + (i & 1) * 8 : y / 2 * stride + x / 2)..];
    }

    private void CopyMacroblock(Frame f, int x, int y, int fromX, int fromY)
    {
        if (!Kept.HasBuffers) throw SharpFFException.InvalidData("missing reference frame");
        if (fromX < 0 || fromX + 16 > Par.Width || fromY < 0 || fromY + 16 > Par.Height) throw SharpFFException.InvalidData("invalid motion vector");
        int stride = f.Stride(0), oldStride = Kept.Stride(0);
        var dst = f.Data(0).Slice(y * stride + x, 15 * stride + 16);
        ReadOnlySpan<byte> src = Kept.Data(0).Slice(fromY * oldStride + fromX, 15 * oldStride + 16);
        for (int i = 0; i < 16; i++) Vector128.Create(src.Slice(i * oldStride, 16)).CopyTo(dst.Slice(i * stride, 16));
        for (int p = 1; p < 3; p++)
        {
            stride = f.Stride(p);
            oldStride = Kept.Stride(p);
            dst = f.Data(p).Slice(y / 2 * stride + x / 2, 7 * stride + 8);
            src = Kept.Data(p).Slice(fromY / 2 * oldStride + fromX / 2, 7 * oldStride + 8);
            for (int i = 0; i < 8; i++) BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(i * stride, 8), BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(i * oldStride, 8)));
        }
        f.IsKey = false;
    }

    /// <summary>
    /// The codes of the coefficients by the next eight bits: the length, by how many coefficients to go on, and the level of the first of
    /// them. The code for levels with eight more bits has no length.
    /// </summary>
    private static readonly (int Level, int Advance, int Length)[] s_codes = BuildCodes();

    private static (int Level, int Advance, int Length)[] BuildCodes()
    {
        var codes = new (int, int, int)[256];
        for (int i = 0; i < 256; i++)
            codes[i] = (i & 7) switch
            {
                0 => (0, 1, 3),
                4 => (0, 2, 3),
                2 => (1, 1, 3),
                6 => (-1, 1, 3),
                1 or 5 => (0, i >> 2, 8),
                _ => i >> 2 == 63 ? (0, 1, 0) : ((sbyte)i >> 2, 1, 8),
            };
        return codes;
    }

    /// <summary>tgq_decode_block for a macroblock. False if that takes more bits than there are; the values have no use then.</summary>
    private bool ReadBlocks(ReadOnlySpan<byte> data, int size)
    {
        ReadOnlySpan<byte> scan = Mpeg12Data.ZigZag;
        ReadOnlySpan<int> quantizer = _quantizer.AsSpan(0, 64);
        ReadOnlySpan<(int Level, int Advance, int Length)> codes = s_codes.AsSpan(0, 256);
        var r = new BitReaderLE(data, size);
        for (int b = 0; b < 6; b++)
        {
            var block = _blocks.AsSpan(64 * b, 64);
            block[0] = (short)(r.ReadSigned(8) * quantizer[0]);
            int i = 1;
            while (i < 64)
            {
                int bits = (int)r.Peek(16), j = scan[i & 63] & 63;
                var code = codes[bits & 255];
                int level = code.Level, length = code.Length;
                if (length == 0) (level, length) = ((sbyte)(bits >> 8), 16);
                block[j] = (short)(level * quantizer[j]);
                r.SkipUnchecked(length);
                i += code.Advance;
            }
            if (r.BitsLeft < 0) return false;
            if (i > 64) throw SharpFFException.InvalidData("too many coefficients");
        }
        return true;
    }

    /// <summary>The same with the checked bit reader of C, which stays one byte behind the end, but still sees what comes there.</summary>
    private void ReadDamagedBlocks(ReadOnlySpan<byte> data, int size)
    {
        int position = 0, end = 8 * size + 8;
        for (int b = 0; b < 6; b++)
        {
            var block = _blocks.AsSpan(64 * b, 64);
            block[0] = (short)((sbyte)Read(data, 8) * _quantizer[0]);
            for (int i = 1; i < 64;)
            {
                int j = Mpeg12Data.ZigZag[i], kind = Show(data, 3);
                if ((kind & 3) == 1)
                {
                    Read(data, 2);
                    int n = Read(data, 6);
                    if (n > 64 - i) throw SharpFFException.InvalidData("too many coefficients");
                    i += n;
                    continue;
                }
                if (kind == 4 && i == 63) throw SharpFFException.InvalidData("too many coefficients");
                int level = 0;
                Read(data, (kind & 3) == 3 ? 2 : 3);
                if ((kind & 3) == 2) level = kind == 2 ? 1 : -1;
                else if ((kind & 3) == 3)
                {
                    if (Show(data, 6) == 63)
                    {
                        Read(data, 6);
                        level = (sbyte)Read(data, 8);
                    }
                    else level = (Read(data, 6) ^ 32) - 32;
                }
                block[j] = (short)(level * _quantizer[j]);
                i += kind == 4 ? 2 : 1;
            }
        }

        int Show(ReadOnlySpan<byte> data, int n)
        {
            int p = position >> 3, v = 0;
            for (int k = 0; k < 2; k++) if (p + k < data.Length) v |= data[p + k] << 8 * k;
            return v >> (position & 7) & (1 << n) - 1;
        }

        int Read(ReadOnlySpan<byte> data, int n)
        {
            int v = Show(data, n);
            position = Math.Min(position + n, end);
            return v;
        }
    }
}
