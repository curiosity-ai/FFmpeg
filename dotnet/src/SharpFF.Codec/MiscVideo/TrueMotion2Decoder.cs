// Port of libavcodec/truemotion2.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.Games;
using SharpFF.Util;

namespace SharpFF.Codec.MiscVideo;

/// <summary>
/// Duck TrueMotion 2.0: blocks of 4x4 pixels. Each line of a block goes on from the line above with a difference that changes from pixel to
/// pixel. Samples are not limited to 8 bits.
/// </summary>
internal sealed class TrueMotion2Decoder : KeptFrameDecoder
{
    private const int HeaderSize = 40;
    private const uint OldMagic = 0x100, NewMagic = 0x101;

    /// <summary>The types of blocks.</summary>
    private const int HighResolution = 0, MediumResolution = 1, LowResolution = 2, NoResolution = 3, Update = 4, Still = 5, Motion = 6;

    /// <summary>A picture. It has 4x4 samples of luma and 2x2 of each chroma for a block.</summary>
    private sealed class Planes(int width, int height)
    {
        public readonly int[] Y = new int[width * height], U = new int[width * height >> 2], V = new int[width * height >> 2];
    }

    private Planes _current, _previous;
    /// <summary>The last line of the blocks above, and the last lines of U and V, which have two samples for each block.</summary>
    private readonly int[] _above, _chromaAbove;
    /// <summary>The differences at the right end of the four lines in the block to the left, and of the two of U and of V.</summary>
    private Vector128<int> _differences;
    private readonly int[] _chromaDifferences = new int[4];
    private byte[] _swapped = [];

    private readonly TrueMotion2Tokens _chromaHigh = new(true), _chromaLow = new(true), _lumaHigh = new(true), _lumaLow = new(true), _update = new(true), _motion = new(true), _types = new(false);
    private readonly TrueMotion2Tokens[] _streams;

    public TrueMotion2Decoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        int width = Par.Width, height = Par.Height;
        if ((width & 3) != 0 || (height & 3) != 0) throw SharpFFException.InvalidArgument("Width and height must be multiple of 4");
        Par.PixelFormat = PixelFormat.Bgr24;
        (_current, _previous) = (new(width, height), new(width, height));
        (_above, _chromaAbove) = (new int[width], new int[width]);
        _streams = [_chromaHigh, _chromaLow, _lumaHigh, _lumaLow, _update, _motion, _types];
    }

    /// <summary>C keeps the picture.</summary>
    protected override void ResetState() => ResetTimestamps();

    protected override void Decode(Packet pkt)
    {
        if (pkt.Size == 0) return;
        int size = pkt.Size & ~3;
        Reget();
        if (_swapped.Length < size) _swapped = new byte[size];
        EaBlocks.SwapBytes(pkt.Data[..size], _swapped, 4);
        uint magic = size == 0 ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(_swapped);
        if (magic is not (OldMagic or NewMagic)) throw SharpFFException.InvalidData($"Not a TM2 header: 0x{magic:X8}");
        int offset = HeaderSize;
        foreach (var stream in _streams)
        {
            if (offset >= size) throw SharpFFException.InvalidData("no space for tm2_read_stream");
            int read = stream.Read(_swapped.AsSpan(offset, size - offset), size - offset);
            if (read < 0) throw SharpFFException.InvalidData("damaged stream");
            offset += read;
        }
        // Damaged blocks count as a key frame that shows the last picture.
        bool isKey = !DecodeBlocks(out bool refersToLast) || !refersToLast;
        (_current, _previous) = (_previous, _current);
        OutputKept(pkt, isKey, isKey ? PictureType.I : PictureType.P);
    }

    /// <summary>tm2_decode_blocks: false if the data has ended too early.</summary>
    private bool DecodeBlocks(out bool refersToLast)
    {
        int width = Par.Width >> 2, height = Par.Height >> 2;
        refersToLast = false;
        foreach (var stream in _streams) stream.Restart();
        if (_types.Count < width * height) return false;
        _above.AsSpan().Clear();
        _chromaAbove.AsSpan().Clear();
        for (int y = 0; y < height; y++)
        {
            _differences = default;
            _chromaDifferences.AsSpan().Clear();
            for (int x = 0; x < width; x++)
            {
                int type = _types.Take(1)[0];
                refersToLast |= type is Update or Still or Motion;
                if (!DecodeBlock(type, x, y)) return false;
            }
        }
        for (int y = 0; y < Par.Height; y++)
            Convert(_current.Y.AsSpan(y * Par.Width, Par.Width), _current.U.AsSpan((y >> 1) * (Par.Width >> 1), Par.Width >> 1), _current.V.AsSpan((y >> 1) * (Par.Width >> 1), Par.Width >> 1), Kept.Row(0, y, 3 * Par.Width));
        return true;
    }

    /// <summary>One block. If there are not enough values, it is completed with 0 before this returns false.</summary>
    private bool DecodeBlock(int type, int x, int y)
    {
        switch (type)
        {
            case HighResolution:
                var chroma = _chromaHigh.Take(8);
                AddChroma(_current.U, 0, x, y, chroma[0], chroma[2], chroma[4], chroma[6]);
                AddChroma(_current.V, 1, x, y, chroma[1], chroma[3], chroma[5], chroma[7]);
                AddLuma(_lumaHigh.Take(16), x, y);
                return !_chromaHigh.IsExhausted && !_lumaHigh.IsExhausted;
            case MediumResolution:
                AddLowChroma(x, y);
                AddLuma(_lumaHigh.Take(16), x, y);
                return !_chromaLow.IsExhausted && !_lumaHigh.IsExhausted;
            case LowResolution:
                AddLowChroma(x, y);
                AddLowLuma(x, y);
                return !_chromaLow.IsExhausted && !_lumaLow.IsExhausted;
            case NoResolution:
                InterpolateChroma(_current.U, 0, x, y, 0);
                InterpolateChroma(_current.V, 1, x, y, 0);
                InterpolateLuma(x, y);
                return true;
            case Update:
                UpdateBlock(x, y);
                return !_update.IsExhausted;
            case Still:
                CopyBlock(x, y, 0, 0);
                return true;
            case Motion:
                var motion = _motion.Take(2);
                int fromX = 4 * x + motion[0], fromY = 4 * y + motion[1];
                if (fromX >= 0 && fromY >= 0 && fromX + 4 <= Par.Width && fromY + 4 <= Par.Height) CopyBlock(x, y, motion[0], motion[1]);
                return !_motion.IsExhausted;
            default: return true;
        }
    }

    /// <summary>tm2_high_chroma: 2x2 samples of U (0) or V (1).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddChroma(int[] plane, int index, int x, int y, int d0, int d1, int d2, int d3)
    {
        int width = Par.Width >> 1;
        var above = _chromaAbove.AsSpan(4 * x + 2 * index, 2);
        var differences = _chromaDifferences.AsSpan(2 * index, 2);
        var samples = plane.AsSpan(2 * (y * width + x));
        int first = differences[0] + d0, second = differences[1] + d2;
        int left = above[0] + first, right = above[1] + (first += d1);
        samples[0] = left;
        samples[1] = right;
        samples[width] = above[0] = left + second;
        samples[width + 1] = above[1] = right + (second += d3);
        (differences[0], differences[1]) = (first, second);
    }

    /// <summary>tm2_low_chroma: the sample to the left above comes from those beside it.</summary>
    private void InterpolateChroma(int[] plane, int index, int x, int y, int d)
    {
        int at = 4 * x + 2 * index;
        var differences = _chromaDifferences.AsSpan(2 * index, 2);
        int left = x > 0 ? _chromaAbove[at - 3] : 0, sum = differences[0] + differences[1];
        _chromaAbove[at] = left - sum + _chromaAbove[at + 1] >> 1;
        differences[0] = sum >> 1;
        differences[1] = sum - (sum >> 1);
        AddChroma(plane, index, x, y, d, 0, 0, 0);
    }

    private void AddLowChroma(int x, int y)
    {
        var d = _chromaLow.Take(2);
        int u = d[0], v = d[1];
        InterpolateChroma(_current.U, 0, x, y, u);
        InterpolateChroma(_current.V, 1, x, y, v);
    }

    /// <summary>tm2_apply_deltas.</summary>
    private void AddLuma(ReadOnlySpan<int> deltas, int x, int y) =>
        AddLuma(Vector128.Create(deltas), Vector128.Create(deltas[4..]), Vector128.Create(deltas[8..]), Vector128.Create(deltas[12..]), x, y);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddLuma(Vector128<int> d0, Vector128<int> d1, Vector128<int> d2, Vector128<int> d3, int x, int y)
    {
        var start = _differences;
        // The difference at each sample is that at the end of the block to the left and all changes since then.
        d0 = Accumulate(d0) + Vector128.Shuffle(start, Vector128.Create(0, 0, 0, 0));
        d1 = Accumulate(d1) + Vector128.Shuffle(start, Vector128.Create(1, 1, 1, 1));
        d2 = Accumulate(d2) + Vector128.Shuffle(start, Vector128.Create(2, 2, 2, 2));
        d3 = Accumulate(d3) + Vector128.Shuffle(start, Vector128.Create(3, 3, 3, 3));
        _differences = LastColumn(d0, d1, d2, d3);
        int width = Par.Width;
        var above = _above.AsSpan(4 * x, 4);
        var samples = _current.Y.AsSpan(4 * (y * width + x));
        var line = Vector128.Create<int>(above) + d0;
        Limit(line).CopyTo(samples);
        line += d1;
        Limit(line).CopyTo(samples[width..]);
        line += d2;
        Limit(line).CopyTo(samples[(2 * width)..]);
        line += d3;
        Limit(line).CopyTo(samples[(3 * width)..]);
        line.CopyTo(above);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Accumulate(Vector128<int> v)
    {
        v += Vector128.Shuffle(v, Vector128.Create(4, 0, 1, 2));
        return v + Vector128.Shuffle(v, Vector128.Create(4, 4, 0, 1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Limit(Vector128<int> v) => Vector128.Min(Vector128.Max(v, Vector128<int>.Zero), Vector128.Create(255));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> LastColumn(Vector128<int> a, Vector128<int> b, Vector128<int> c, Vector128<int> d) => Simd.High64(Simd.ZipHigh(a, b), Simd.ZipHigh(c, d));

    /// <summary>The luma of tm2_low_res_block: one difference for 2x2 samples.</summary>
    private void AddLowLuma(int x, int y)
    {
        var d = _lumaLow.Take(4);
        var above = _above.AsSpan(4 * x, 4);
        int left = x > 0 ? _above[4 * x - 1] : 0, first = _differences.GetElement(0) + _differences.GetElement(1), second = _differences.GetElement(2) + _differences.GetElement(3);
        above[0] = left - first - second + above[1] >> 1;
        above[2] = above[1] + above[3] >> 1;
        _differences = Vector128.Create(first >> 1, first - (first >> 1), second >> 1, second - (second >> 1));
        AddLuma(Vector128.Create(d[0], 0, d[1], 0), default, Vector128.Create(d[2], 0, d[3], 0), default, x, y);
    }

    /// <summary>The luma of tm2_null_res_block.</summary>
    private void InterpolateLuma(int x, int y)
    {
        var above = _above.AsSpan(4 * x, 4);
        int sum = Vector128.Sum(_differences), left = x > 0 ? _above[4 * x - 1] - sum : 0, right = above[3], quarter = right - left >> 2;
        above[0] = left + quarter;
        above[1] = left + (right - left >> 1);
        above[2] = right - quarter;
        int d0 = sum >> 2, d1 = (sum >> 1) - d0, d2 = sum - (sum >> 2) - (sum >> 1);
        _differences = Vector128.Create(d0, d1, d2, sum >> 2);
        AddLuma(default, default, default, default, x, y);
    }

    /// <summary>tm2_still_block and tm2_motion_block.</summary>
    private void CopyBlock(int x, int y, int motionX, int motionY)
    {
        int width = Par.Width, from = (y * 2 + (motionY >> 1)) * (width >> 1) + 2 * x + (motionX >> 1);
        ReadOnlySpan<int> u = _previous.U.AsSpan(from), v = _previous.V.AsSpan(from), luma = _previous.Y.AsSpan((4 * y + motionY) * width + 4 * x + motionX);
        int second = width >> 1;
        SetChroma(_current.U, 0, x, y, u[0], u[1], u[second], u[second + 1]);
        SetChroma(_current.V, 1, x, y, v[0], v[1], v[second], v[second + 1]);
        SetLuma(Vector128.Create(luma), Vector128.Create(luma[width..]), Vector128.Create(luma[(2 * width)..]), Vector128.Create(luma[(3 * width)..]), x, y);
    }

    /// <summary>tm2_update_block.</summary>
    private void UpdateBlock(int x, int y)
    {
        int width = Par.Width, from = y * width + 2 * x, second = width >> 1;
        ReadOnlySpan<int> u = _previous.U.AsSpan(from), v = _previous.V.AsSpan(from), luma = _previous.Y.AsSpan(4 * (y * width + x)), d = _update.Take(8);
        SetChroma(_current.U, 0, x, y, u[0] + d[0], u[1] + d[2], u[second] + d[4], u[second + 1] + d[6]);
        SetChroma(_current.V, 1, x, y, v[0] + d[1], v[1] + d[3], v[second] + d[5], v[second + 1] + d[7]);
        d = _update.Take(16);
        SetLuma(Vector128.Create(luma) + Vector128.Create(d), Vector128.Create(luma[width..]) + Vector128.Create(d[4..]),
            Vector128.Create(luma[(2 * width)..]) + Vector128.Create(d[8..]), Vector128.Create(luma[(3 * width)..]) + Vector128.Create(d[12..]), x, y);
    }

    /// <summary>Stores 2x2 samples and what the next blocks need (TM2_RECALC_BLOCK).</summary>
    private void SetChroma(int[] plane, int index, int x, int y, int a, int b, int c, int d)
    {
        int width = Par.Width >> 1;
        var samples = plane.AsSpan(2 * (y * width + x));
        (samples[0], samples[1], samples[width], samples[width + 1]) = (a, b, c, d);
        var above = _chromaAbove.AsSpan(4 * x + 2 * index, 2);
        var differences = _chromaDifferences.AsSpan(2 * index, 2);
        (differences[0], differences[1]) = (b - above[1], d - b);
        (above[0], above[1]) = (c, d);
    }

    /// <summary>The same for 4x4 samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetLuma(Vector128<int> a, Vector128<int> b, Vector128<int> c, Vector128<int> d, int x, int y)
    {
        int width = Par.Width;
        var above = _above.AsSpan(4 * x, 4);
        var samples = _current.Y.AsSpan(4 * (y * width + x));
        var last = LastColumn(a, b, c, d);
        _differences = last - Vector128.Shuffle(last, Vector128.Create(4, 0, 1, 2)) - Vector128.CreateScalar(above[3]);
        a.CopyTo(samples);
        b.CopyTo(samples[width..]);
        c.CopyTo(samples[(2 * width)..]);
        d.CopyTo(samples[(3 * width)..]);
        d.CopyTo(above);
    }

    /// <summary>U is what red has more than green, and V the same for blue.</summary>
    private static void Convert(ReadOnlySpan<int> luma, ReadOnlySpan<int> u, ReadOnlySpan<int> v, Span<byte> dst)
    {
        var toBytes = Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 15, 15, 15, 15);
        int x = 0;
        for (; x <= luma.Length - 8; x += 8)
        {
            Vector128<int> y0 = Vector128.Create(luma.Slice(x, 4)), y1 = Vector128.Create(luma.Slice(x + 4, 4)), u01 = Vector128.Create(u.Slice(x >> 1, 4)), v01 = Vector128.Create(v.Slice(x >> 1, 4));
            var blue = Simd.PackSs(y0 + Simd.ZipLow(v01, v01), y1 + Simd.ZipHigh(v01, v01));
            var red = Simd.PackSs(y0 + Simd.ZipLow(u01, u01), y1 + Simd.ZipHigh(u01, u01));
            var blueRed = Simd.PackUs(blue, red);
            var greenZero = Simd.PackUs(Simd.PackSs(y0, y1), Vector128<short>.Zero);
            // B0 G0 B1 G1 .. and R0 0 R1 0 .. become B0 G0 R0 0 ..
            var blueGreen = Simd.ZipLow(blueRed, greenZero).AsInt16();
            var redZero = Simd.ZipHigh(blueRed, Vector128<byte>.Zero).AsInt16();
            var pixels = dst.Slice(3 * x, 24);
            Store12(Vector128.ShuffleNative(Simd.ZipLow(blueGreen, redZero).AsByte(), toBytes), pixels);
            Store12(Vector128.ShuffleNative(Simd.ZipHigh(blueGreen, redZero).AsByte(), toBytes), pixels[12..]);
        }
        for (; x < luma.Length; x++)
        {
            int y = luma[x];
            var pixel = dst.Slice(3 * x, 3);
            (pixel[0], pixel[1], pixel[2]) = (MathUtil.ClipUInt8(y + v[x >> 1]), MathUtil.ClipUInt8(y), MathUtil.ClipUInt8(y + u[x >> 1]));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store12(Vector128<byte> v, Span<byte> dst)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(dst, v.AsUInt64().ToScalar());
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(8, 4), v.AsUInt32().GetElement(2));
    }
}
