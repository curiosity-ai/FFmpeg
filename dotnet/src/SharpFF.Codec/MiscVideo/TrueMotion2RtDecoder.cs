// Port of libavcodec/truemotion2rt.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.Games;
using SharpFF.Codec.Images;
using SharpFF.Util;

namespace SharpFF.Codec.MiscVideo;

/// <summary>Duck TrueMotion 2.0 Real Time: YUV 4:1:0, every sample as the one above plus the sum of the differences in its line, which have 2 to 4 bits.</summary>
internal sealed class TrueMotion2RtDecoder : GameVideoDecoder
{
    /// <summary>What is written behind the end of a line.</summary>
    private const int Margin = 32;

    private byte[] _line = [], _shown = [];

    public TrueMotion2RtDecoder(CodecParameters par, CodecOptions o) : base(par, o) => Par.PixelFormat = PixelFormat.Yuv410p;

    protected override bool DecodePicture(Packet pkt, Frame f)
    {
        int headerSize = ReadHeader(pkt.Data, out int bits, out bool halfWidth), width = Par.Width, height = Par.Height;
        if ((halfWidth ? width + 1 >> 1 : width) * height * bits > pkt.Size * 8L * 4) throw SharpFFException.InvalidData("packet too small");
        Allocate(f);
        var r = new BitReaderLE(pkt.PaddedData[headerSize..], pkt.Size - headerSize);
        r.Skip(32);
        if (_line.Length < width + Margin) (_line, _shown) = (new byte[width + Margin], new byte[width + 2 * Margin]);
        DecodePlane(ref r, f, 0, width, height, bits, halfWidth);
        DecodePlane(ref r, f, 1, width >> 2, height >> 2, bits, halfWidth);
        DecodePlane(ref r, f, 2, width >> 2, height >> 2, bits, halfWidth);
        return true;
    }

    /// <summary>truemotion2rt_decode_header: sets the size of the picture and returns that of the header.</summary>
    private int ReadHeader(ReadOnlySpan<byte> data, out int bits, out bool halfWidth)
    {
        int size = (data[0] >> 5 | data[0] << 3) & 0x7F;
        if (size < 10) throw SharpFFException.InvalidData($"invalid header size ({size})");
        if (size + 1 > data.Length) throw SharpFFException.InvalidData($"input packet too small ({data.Length})");
        Span<byte> header = stackalloc byte[128];
        header.Clear();
        for (int i = 1; i < size; i++) header[i - 1] = (byte)(data[i] ^ data[i + 1]);
        (bits, halfWidth) = (header[1], header[3] != 0);
        if (bits is < 2 or > 4) throw SharpFFException.InvalidData($"invalid size of differences: {bits}");
        ImageUtil.SetDimensions(Par, BinaryPrimitives.ReadUInt16LittleEndian(header[7..]), BinaryPrimitives.ReadUInt16LittleEndian(header[5..]));
        return size;
    }

    private static ReadOnlySpan<short> Differences2 => [5, -7, 36, -36, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
    private static ReadOnlySpan<short> Differences3 => [2, -3, 8, -8, 18, -18, 36, -36, 0, 0, 0, 0, 0, 0, 0, 0];
    private static ReadOnlySpan<short> Differences4 => [1, -1, 2, -3, 8, -8, 18, -18, 36, -36, 54, -54, 96, -96, 144, -144];

    private void DecodePlane(ref BitReaderLE r, Frame f, int plane, int width, int height, int bits, bool halfWidth)
    {
        int count = halfWidth ? width + 1 >> 1 : width;
        // The samples of the last line as they were decoded, before the change for output.
        var line = _line.AsSpan(0, count + 7 & ~7);
        line.Fill((byte)(plane == 0 ? 0 : 128));
        for (int y = 0; y < height; y++)
        {
            DecodeLine(ref r, line, count, bits);
            if (halfWidth) Double(_line.AsSpan(0, count + 15 & ~15), _shown);
            var shown = _shown.AsSpan(0, width + 15 & ~15);
            if (plane == 0) StretchLuma(halfWidth ? shown : _line.AsSpan(0, shown.Length), shown);
            else StretchChroma(halfWidth ? shown : _line.AsSpan(0, shown.Length), shown);
            shown[..width].CopyTo(f.Row(plane, y));
        }
    }

    /// <summary>Adds the running sum of the differences to a line, eight samples at a time.</summary>
    private static void DecodeLine(ref BitReaderLE reader, Span<byte> line, int count, int bits)
    {
        // The table of differences, split into bytes.
        var differences = bits switch { 2 => Differences2, 3 => Differences3, _ => Differences4 };
        Vector128<short> first = Vector128.Create(differences), second = Vector128.Create(differences[8..]);
        Vector128<byte> low = Vector128.Narrow(first.AsUInt16(), second.AsUInt16()), high = Vector128.Narrow(first.AsUInt16() >>> 8, second.AsUInt16() >>> 8);
        ulong pairs = ((1UL << 2 * bits) - 1) * 0x1_00000001, singles = ((1UL << bits) - 1) * 0x0001_0001_0001_0001;
        var r = reader;
        int sum = 0;
        for (; count > 0 && line.Length >= 8; count -= 8, line = line[8..])
        {
            // eight indices from the next bits to a byte each
            ulong v = r.Peek(32);
            r.SkipUnchecked(Math.Min(count, 8) * bits);
            v = v & (1UL << 4 * bits) - 1 | v >> 4 * bits << 32;
            v = v & pairs | (v >> 2 * bits & pairs) << 16;
            v = v & singles | (v >> bits & singles) << 8;
            var indices = Vector128.CreateScalar(v).AsByte();
            var d = Simd.ZipLow(Vector128.ShuffleNative(low, indices), Vector128.ShuffleNative(high, indices)).AsInt16();
            // sums; far from the range of the samples it does not matter how far
            d += (d.AsUInt64() << 16).AsInt16();
            d += (d.AsUInt64() << 32).AsInt16();
            d += Vector128.Shuffle(d, Vector128.Create((short)8, 8, 8, 8, 3, 3, 3, 3));
            var above = Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(line)).AsByte()).AsInt16();
            above += d + Vector128.Create((short)Math.Clamp(sum, -20000, 20000));
            BinaryPrimitives.WriteUInt64LittleEndian(line, Simd.PackUs(above, above).AsUInt64().ToScalar());
            sum += d.GetElement(7);
        }
        reader = r;
    }

    /// <summary>Every sample twice.</summary>
    private static void Double(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        for (; src.Length >= 16 && dst.Length >= 32; src = src[16..], dst = dst[32..])
        {
            var v = Vector128.Create(src);
            Simd.ZipLow(v, v).CopyTo(dst);
            Simd.ZipHigh(v, v).CopyTo(dst[16..]);
        }
    }

    /// <summary>v + (v - 128) / 3.</summary>
    private static void StretchLuma(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        for (; src.Length >= 16 && dst.Length >= 16; src = src[16..], dst = dst[16..])
        {
            var v = Simd.Widen16(Vector128.Create(src));
            var d = v - Vector256.Create((short)128);
            // rounded to 0: with the absolute value, which 171 / 512 divides well enough
            var sign = d >> 15;
            d = (d ^ sign) - sign;
            d = d * 171 >> 9;
            Simd.PackUs(v + (d ^ sign) - sign).CopyTo(dst);
        }
    }

    /// <summary>v + (v - 128) / 8.</summary>
    private static void StretchChroma(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        for (; src.Length >= 16 && dst.Length >= 16; src = src[16..], dst = dst[16..])
        {
            var v = Simd.Widen16(Vector128.Create(src));
            var d = v - Vector256.Create((short)128);
            Simd.PackUs(v + (d + (d >> 15 & Vector256.Create((short)7)) >> 3) & Vector256.Create((short)0xFF)).CopyTo(dst); // C does not limit the result
        }
    }
}
