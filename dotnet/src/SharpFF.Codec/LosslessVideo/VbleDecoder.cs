// Port of libavcodec/vble.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Images;
using SharpFF.Codec.MiscVideo;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessVideo;

/// <summary>
/// VBLE: differences to the median prediction with variable lengths. The lengths of all samples (0-8 bits, as a number of 0 bits before
/// a 1) come first, then the bits of the samples; everything from the lowest bit on.
/// </summary>
internal sealed class VbleDecoder : PictureDecoder
{
    private const int MaxLength = 8;

    /// <summary>The length of each sample, and room for a vector after the last one.</summary>
    private readonly byte[] _lengths;
    private readonly int _size;
    private readonly byte[] _row;

    public VbleDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        (Par.PixelFormat, Par.BitsPerRawSample) = (PixelFormat.Yuv420p, 8);
        if (!ImageUtil.SizeOk(Par.Width, Par.Height)) throw SharpFFException.InvalidArgument("invalid picture size");
        _size = Par.Width * Par.Height + 2 * ((Par.Width + 1 >> 1) * (Par.Height + 1 >> 1));
        _lengths = new byte[_size + 64];
        _row = new byte[Par.Width + 16];
    }

    protected override bool DecodePicture(Packet packet, Frame frame)
    {
        if (packet.Size < 4 || packet.Size - 4 > int.MaxValue / 8) throw SharpFFException.InvalidData("Invalid packet size");
        ReadOnlySpan<byte> data = packet.PaddedData[4..];
        int end = 8 * (packet.Size - 4), position = ReadLengths(data, end, out int bits);
        if (position < 0 || end - position < bits) throw SharpFFException.InvalidData("Invalid Code");

        ImageUtil.GetBuffer(frame, Par, Pictures);
        int width = Par.Width, height = Par.Height, first = 0;
        for (int plane = 0; plane < 3; plane++)
        {
            RestorePlane(data, ref position, _lengths.AsSpan(first), frame, plane, width, height);
            first += width * height;
            if (plane == 0) (width, height) = (width / 2, height / 2);
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Window(ReadOnlySpan<byte> data, int position) => BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(position >> 3, 8)) >> (position & 7);

    /// <summary>vble_unpack: returns the position after the lengths, or -1.</summary>
    private int ReadLengths(ReadOnlySpan<byte> data, int end, out int sum)
    {
        var lengths = _lengths.AsSpan(0, _size);
        int position = 0, longest = 0, i = 0;
        sum = 0;
        while (i < lengths.Length)
        {
            if (position > end) return -1;
            // The bits that are 1 end the lengths. They follow each other closely, so one window has many of them.
            ulong window = Window(data, position);
            if (window == 0) return -1;
            int start = 0;
            foreach (ref byte length in lengths.Slice(i, Math.Min(BitOperations.PopCount(window), lengths.Length - i)))
            {
                int next = BitOperations.TrailingZeroCount(window);
                window &= window - 1;
                int n = next - start;
                length = (byte)n;
                longest = Math.Max(longest, n);
                sum += n;
                start = next + 1;
                i++;
            }
            position += start;
            if (longest > MaxLength) return -1;
        }
        return position;
    }

    private void RestorePlane(ReadOnlySpan<byte> data, ref int position, ReadOnlySpan<byte> lengths, Frame frame, int plane, int width, int height)
    {
        if (width == 0) return;
        var differences = _row.AsSpan(0, width);
        for (int y = 0; y < height; y++)
        {
            position = ReadRow(data, position, lengths.Slice(y * width, width + 16), _row.AsSpan(0, width + 16), width);
            var row = frame.Row(plane, y, width);
            if (y == 0)
            {
                LosslessDsp.AddLeft(row, differences, 0);
                continue;
            }
            var above = frame.Row(plane, y - 1, width);
            byte left = 0, aboveLeft = above[0];
            LosslessDsp.AddMedian(row, above, differences, ref left, ref aboveLeft);
        }
    }

    /// <summary>
    /// Reads the samples: with n bits v stands for v + 2^n - 1, which counts 0, -1, 1, -2, 2... Writes up to 15 bytes too much.
    /// </summary>
    private static int ReadRow(ReadOnlySpan<byte> data, int position, ReadOnlySpan<byte> lengths, Span<byte> to, int width)
    {
        int i = 0;
        if (Bmi2.X64.IsSupported && Vector128.IsHardwareAccelerated)
        {
            var masks = Vector128.Create((byte)0, 1, 3, 7, 15, 31, 63, 127, 255, 0, 0, 0, 0, 0, 0, 0);
            for (; i + 8 <= width; i += 8)
            {
                // One mask of bits per byte. All samples can have 64 bits together, but a window that starts within a byte has less.
                var max = Vector128.ShuffleNative(masks, Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(lengths.Slice(i, 8))).AsByte());
                ulong mask = max.AsUInt64().ToScalar();
                int count = BitOperations.PopCount(mask);
                ulong window = Window(data, position) | (ulong)data[(position >> 3) + 8] << 1 << 63 - (position & 7);
                position += count;
                var v = Vector128.CreateScalar(Bmi2.X64.ParallelBitDeposit(window, mask)).AsByte();
                var odd = (v ^ max) & Vector128<byte>.One;
                var half = (v & max) + (((v ^ max) & Vector128.Create((byte)0xFE)).AsUInt64() >> 1).AsByte();
                BinaryPrimitives.WriteUInt64LittleEndian(to.Slice(i, 8), (half ^ (Vector128<byte>.Zero - odd)).AsUInt64().ToScalar());
            }
        }
        for (; i < width; i++)
        {
            int n = lengths[i], v = ((int)Window(data, position) & (1 << n) - 1) + (1 << n) - 1;
            position += n;
            to[i] = (byte)(v >> 1 ^ -(v & 1));
        }
        return position;
    }
}
