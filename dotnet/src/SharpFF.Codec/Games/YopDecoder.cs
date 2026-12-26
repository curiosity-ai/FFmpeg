// Port of libavcodec/yop.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Images;
using SharpFF.Codec.MiscVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Games;

/// <summary>Psygnosis YOP: blocks of 2x2 pixels with a palette. A nibble says which of them are the same, or that they are a copy of pixels close by.</summary>
internal sealed class YopDecoder : KeptFrameDecoder
{
    private const int CopyTag = 15;

    private readonly int _colors;
    /// <summary>Where the colours of even and of odd pictures begin in the palette.</summary>
    private readonly int _firstEven, _firstOdd;
    private bool _started;

    public YopDecoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        if ((Par.Width & 1 | Par.Height & 1) != 0 || !ImageUtil.SizeOk(Par.Width, Par.Height)) throw SharpFFException.InvalidData("YOP has invalid dimensions");
        if (Par.ExtraData.Length < 3) throw SharpFFException.InvalidData("Missing or incomplete extradata.");
        Par.PixelFormat = PixelFormat.Pal8;
        (_colors, _firstEven, _firstOdd) = (Par.ExtraData[0], Par.ExtraData[1], Par.ExtraData[2]);
        if (_colors + _firstEven > 256 || _colors + _firstOdd > 256) throw SharpFFException.InvalidData("Palette parameters invalid, header probably corrupt");
    }

    /// <summary>C keeps the picture.</summary>
    protected override void ResetState() => ResetTimestamps();

    protected override void Decode(Packet pkt)
    {
        var data = pkt.Data;
        if (data.Length == 0) return;
        if (data.Length < 4 + 3 * _colors) throw SharpFFException.InvalidData("Packet too small.");
        Reget();
        var palette = Kept.Data(1);
        if (!_started) palette[..1024].Clear();
        if (data[0] > 1) throw SharpFFException.InvalidData($"frame is too odd {data[0]}");
        palette = palette[(4 * (data[0] == 0 ? _firstEven : _firstOdd))..];
        for (int i = 0; i < _colors; i++)
        {
            uint v = (uint)(data[3 * i + 4] << 18 | data[3 * i + 5] << 10 | data[3 * i + 6] << 2);
            BinaryPrimitives.WriteUInt32LittleEndian(palette[(4 * i)..], v | 0xFF000000 | v >> 6 & 0x30303);
        }
        DecodeBlocks(pkt.PaddedData, data.Length, 4 + 3 * _colors, Kept.Data(0), Kept.Stride(0));
        OutputKept(pkt);
        _started = true;
    }

    /// <summary>paint_lut: which of the next bytes the four pixels are, line by line, and how many of these bytes there are.</summary>
    private static ReadOnlySpan<uint> Patterns =>
    [
        0x03020100, 0x00020100, 0x01020100, 0x02020100, 0x02000100, 0x00000100, 0x01000100, 0x02010100, 0x02010000, 0x00010000, 0x00010100, 0x01010000, 0x01000000, 0x00000000, 0x01010100, 0,
    ];

    /// <summary>motion_vector.</summary>
    private static ReadOnlySpan<sbyte> Vectors => [-4, -4, -2, -4, 0, -4, 2, -4, -4, -2, -4, 0, -3, -3, -1, -3, 1, -3, 3, -3, -3, -1, -2, -2, 0, -2, 2, -2, 4, -2, -2, 0];

    private void DecodeBlocks(ReadOnlySpan<byte> src, int size, int start, Span<byte> dst, int stride)
    {
        Span<int> offsets = stackalloc int[16];
        for (int i = 0; i < 16; i++) offsets[i] = Vectors[2 * i] + Vectors[2 * i + 1] * stride;
        ReadOnlySpan<uint> patterns = Patterns;
        ReadOnlySpan<byte> used = [4, 3, 3, 3, 3, 2, 2, 3, 3, 2, 2, 2, 2, 1, 2, 0];
        int s = start, waiting = -1; // the low nibble of the last byte, if it has not been used
        for (int y = 0; y < Par.Height; y += 2)
            for (int o = y * stride, end = o + Par.Width; o < end; o += 2)
            {
                if (s >= size) throw SharpFFException.InvalidData("Packet too small.");
                int tag;
                if (waiting >= 0) (tag, waiting) = (waiting, -1);
                else
                {
                    int v = src[s++];
                    (tag, waiting) = (v >> 4, v & 15);
                }
                uint pixels;
                if (tag != CopyTag)
                {
                    if (size - s < used[tag]) throw SharpFFException.InvalidData("Packet too small.");
                    var next = Vector128.CreateScalar(BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(s, 4))).AsByte();
                    pixels = Vector128.ShuffleNative(next, Vector128.CreateScalar(patterns[tag]).AsByte()).AsUInt32().ToScalar();
                    s += used[tag];
                }
                else
                {
                    if (waiting >= 0) (tag, waiting) = (waiting, -1);
                    else
                    {
                        int v = src[s++];
                        (tag, waiting) = (v >> 4, v & 15);
                    }
                    int from = o + offsets[tag];
                    if (from < 0) throw SharpFFException.InvalidData("File probably corrupt");
                    pixels = BinaryPrimitives.ReadUInt16LittleEndian(dst.Slice(from, 2)) | (uint)BinaryPrimitives.ReadUInt16LittleEndian(dst.Slice(from + stride, 2)) << 16;
                }
                BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(o, 2), (ushort)pixels);
                BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(o + stride, 2), (ushort)(pixels >> 16));
            }
    }
}
