// Port of libavcodec/eatqi.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.Images;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Games;

/// <summary>Electronic Arts TQI video: intra blocks of MPEG-1 with another IDCT.</summary>
internal sealed class EaTqiDecoder : GameVideoDecoder
{
    private const int HeaderSize = 8;

    private readonly ushort[] _matrix = new ushort[64];
    private readonly short[] _block = new short[6 * 64];
    private readonly int[] _lastDc = new int[3];
    private byte[] _bits = [];

    public EaTqiDecoder(CodecParameters par, CodecOptions o) : base(par, o) => (Par.PixelFormat, Par.FrameRate) = (PixelFormat.Yuv420p, new(15, 1));

    protected override bool DecodePicture(Packet pkt, Frame f)
    {
        var data = pkt.Data;
        if (data.Length < 12) throw SharpFFException.InvalidData("packet too small");
        int width = BinaryPrimitives.ReadUInt16LittleEndian(data), height = BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
        SetQuantizer(data[4]);
        ImageUtil.SetDimensions(Par, width, height);
        Allocate(f);

        // The bits are in words of 32 bits.
        int size = data.Length - HeaderSize, padded = size + 64;
        if (_bits.Length < padded) _bits = new byte[padded + padded / 16 + 32];
        EaBlocks.SwapBytes(data[HeaderSize..], _bits, 4);
        _bits.AsSpan(size, 64).Clear();
        var bits = new BitReader(_bits.AsSpan(0, size + 64), size);
        int position = -1;
        _lastDc.AsSpan().Clear();
        for (int y = 0; y < height; y += 16)
            for (int x = 0; x < width; x += 16)
            {
                Span<short> blocks = _block;
                blocks.Clear();
                // C shows what there is before the damage.
                for (int i = 0; i < 6; i++) if (!ReadBlock(ref bits, ref position, blocks.Slice(64 * i, 64), i)) return true;
                for (int i = 0; i < 6; i++)
                {
                    int plane = Math.Max(i - 3, 0), stride = f.Stride(plane);
                    int offset = plane == 0 ? (y + (i & 2) * 4) * stride + x + (i & 1) * 8 : y / 2 * stride + x / 2;
                    EaBlocks.Put(blocks.Slice(64 * i, 64), f.Data(plane)[offset..], stride);
                }
            }
        return true;
    }

    /// <summary>Reads a block, the slow way from the first block on that goes beyond the end of the data (<paramref name="position"/> is not negative then).</summary>
    private bool ReadBlock(ref BitReader r, ref int position, Span<short> block, int index)
    {
        if (position < 0)
        {
            int start = r.Position, component = Math.Max(index - 3, 0), dc = _lastDc[component];
            if (Mpeg12Vlc.DecodeMpeg1Intra(ref r, _matrix, Mpeg12Data.ZigZag, _lastDc, block, index, 1) && r.BitsLeft >= 0) return true;
            block.Clear();
            (_lastDc[component], position) = (dc, start);
        }
        return ReadDamagedBlock(r, ref position, block, index);
    }

    /// <summary>
    /// ff_mpeg1_decode_block_intra with the checked bit reader of C: it does not get farther than 8 bits behind the end, where it reads the
    /// same bits again and again.
    /// </summary>
    private bool ReadDamagedBlock(BitReader r, ref int position, Span<short> block, int index)
    {
        int end = r.SizeInBits + 8, component = Math.Max(index - 3, 0);
        r.Seek(position);
        int size = r.ReadVlc(component == 0 ? Mpeg12Vlc.DcLum : Mpeg12Vlc.DcChroma);
        r.Seek(Math.Min(r.Position, end));
        if (size > 0)
        {
            int v = (int)r.Read(size);
            _lastDc[component] += v >> size - 1 != 0 ? v : v - (1 << size) + 1;
        }
        block[0] = (short)(_lastDc[component] * _matrix[0]);
        r.Seek(Math.Min(r.Position, end));
        // The end of the block shows before the position is set back.
        for (int i = 0; r.Peek(2) != 2;)
        {
            r.Seek(Math.Min(r.Position, end));
            int e = Mpeg12Vlc.Rl1[(int)r.Peek(Mpeg12Vlc.TexBits)], length = (sbyte)e;
            if (length < 0)
            {
                r.Skip(Mpeg12Vlc.TexBits);
                e = Mpeg12Vlc.Rl1[(e >> 16) + (int)r.Peek(-length)];
                length = (sbyte)e;
            }
            r.Skip(length);
            int level = e >> 16;
            if (level != 0)
            {
                i += (byte)(e >> 8);
                if (r.ReadBit()) level = -level;
            }
            else
            {
                i += (int)r.Read(6) + 1;
                r.Seek(Math.Min(r.Position, end));
                level = r.ReadSigned(8);
                if (level == -128) level = (int)r.Read(8) - 256;
                else if (level == 0) level = (int)r.Read(8);
            }
            if (i > 63) return false;
            int j = Mpeg12Data.ZigZag[i], v = (Math.Abs(level) * _matrix[j] >> 4) - 1 | 1;
            block[j] = (short)(level < 0 ? -v : v);
        }
        position = Math.Min(r.Position + 2, end);
        return true;
    }

    /// <summary>tqi_calculate_qtable.</summary>
    private void SetQuantizer(int quantizer)
    {
        long scale = (215 - 2 * quantizer) * 5;
        ReadOnlySpan<ushort> scales = EaBlocks.InverseScales;
        ReadOnlySpan<byte> intra = Mpeg12Data.DefaultIntraMatrix;
        _matrix[0] = (ushort)(scales[0] * intra[0] >> 11);
        for (int i = 1; i < 64; i++) _matrix[i] = (ushort)(scales[i] * intra[i] * scale + 32 >> 14);
    }
}
