// Port of libavcodec/fic.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.Images;
using SharpFF.Util;

namespace SharpFF.Codec.MiscVideo;

/// <summary>
/// Mirillis FIC: 8x8 DCT blocks with Golomb codes, which may also stay as they were. The mouse pointer comes as a picture of its own and is
/// blended into a copy.
/// </summary>
internal sealed class FicDecoder : KeptFrameDecoder
{
    private const int HeaderSize = 27, CursorSize = 32, CursorOffset = 59, CursorPixels = CursorSize * CursorSize;

    private readonly bool _skipCursor;
    /// <summary>What was shown last: the kept picture or a copy with a pointer.</summary>
    private readonly Frame _shown = new();
    private bool _shownIsKey;
    private readonly byte[] _cursor = new byte[4 * CursorPixels], _cursorChroma = new byte[3 * CursorPixels / 4];

    public FicDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        _skipCursor = options.GetBool("skip_cursor", 0) != 0;
        Par.PixelFormat = PixelFormat.Yuv420p;
        Par.BitsPerRawSample = 8;
    }

    protected override void ResetState()
    {
        base.ResetState();
        _shown.Unref();
    }

    protected override void Dispose(bool disposing)
    {
        _shown.Dispose();
        base.Dispose(disposing);
    }

    protected override void Decode(Packet packet)
    {
        ReadOnlySpan<byte> data = packet.Data;
        if (data.Length == 0) return;
        if (data.Length < HeaderSize + 4) throw SharpFFException.InvalidData("Frame data is too small.");
        bool repeat = data[17] != 0;
        if (repeat && !_shown.HasBuffers) throw SharpFFException.InvalidData("Initial frame is skipped");
        if (!repeat) DecodePicture(data);
        var frame = NewFrame();
        frame.Ref(_shown);
        ImageUtil.SetProps(frame, Par);
        (frame.IsKey, frame.PictureType) = (_shownIsKey, _shownIsKey ? PictureType.I : PictureType.P);
        SetTiming(frame, packet);
        Show(frame, packet);
    }

    private void DecodePicture(ReadOnlySpan<byte> data)
    {
        int width = Align16(Par.Width), height = Align16(Par.Height);
        int slices = data[13];
        if (slices == 0) throw SharpFFException.InvalidData("Zero slices found.");
        var matrix = data[23] != 0 ? HighQuality : LowQuality;
        int cursorSize = data[24] << 16 | data[25] << 8 | data[26];
        if (cursorSize > data.Length - HeaderSize) throw SharpFFException.InvalidData("Packet is too small to contain cursor");
        var offsets = data[(HeaderSize + cursorSize)..];
        int size = offsets.Length - 4 * slices;
        if (size <= width / 8 * (height / 8) / 8) throw SharpFFException.InvalidData("Not enough frame data to decode.");
        // Checked before anything is changed
        for (int i = 0; i < slices - 1; i++)
            if (BinaryPrimitives.ReadUInt32BigEndian(offsets[(4 * i + 4)..]) < BinaryPrimitives.ReadUInt32BigEndian(offsets[(4 * i)..]))
                throw SharpFFException.InvalidData("Slices are out of order");

        _shown.Unref(); // gives the kept picture back, for no copy to be necessary
        Reget();
        var payload = offsets[(4 * slices)..];
        int sliceHeight = height / slices & ~15;
        _shownIsKey = true;
        for (int i = 0; i < slices; i++)
        {
            bool last = i == slices - 1;
            uint start = BinaryPrimitives.ReadUInt32BigEndian(offsets[(4 * i)..]), end = last ? (uint)size : BinaryPrimitives.ReadUInt32BigEndian(offsets[(4 * i + 4)..]);
            if (end < start || end > size) continue;
            int top = sliceHeight * i;
            DecodeSlice(new FicBits(payload[(int)start..], (int)(end - start)), matrix, width, top, last ? Align16(Par.Height - top) : sliceHeight);
        }
        if (HasCursor(data, cursorSize))
        {
            _shown.AllocVideo(Kept.PixelFormat, Kept.Width, Kept.Height, pool: Pictures);
            Kept.CopyDataTo(_shown);
            _shown.CopyProps(Kept);
            DrawCursor(data.Slice(CursorOffset, 4 * CursorPixels), BinaryPrimitives.ReadUInt16LittleEndian(data[33..]), BinaryPrimitives.ReadUInt16LittleEndian(data[35..]));
        }
        else _shown.Ref(Kept);
    }

    private static int Align16(int v) => v + 15 & ~15;

    /// <summary>A slice ends at the first damaged block, and the rest stays as it was.</summary>
    private void DecodeSlice(FicBits bits, ReadOnlySpan<byte> matrix, int width, int top, int height)
    {
        Span<short> block = stackalloc short[64];
        for (int plane = 0; plane < 3; plane++)
        {
            int shift = plane > 0 ? 1 : 0, stride = Kept.Planes[plane].Stride;
            for (int y = 0; y < height >> shift; y += 8)
            {
                var row = Kept.Row(plane, (top >> shift) + y);
                for (int x = 0; x < width >> shift; x += 8)
                {
                    if (bits.Left < 8) return;
                    uint head = bits.Read8();
                    if (head >= 0x80)
                    {
                        bits.Back7();
                        _shownIsKey = false;
                        continue;
                    }
                    if (head > 64) return;
                    if (head > 1)
                    {
                        block.Clear();
                        if (!bits.ReadCoefficients(block, matrix, (int)head)) return;
                        PutTransformed(block, row[x..], stride);
                    }
                    else
                    {
                        int dc = 0;
                        if (head == 1 && !bits.ReadCoefficient(out dc)) return;
                        PutFlat((short)(dc * matrix[0]), row[x..], stride);
                    }
                }
            }
        }
    }

    /// <summary>The transform of a block with nothing but DC</summary>
    private static void PutFlat(short dc, Span<byte> to, int stride)
    {
        short column = (short)(dc * 32768 + (1 << 12) + (1 << 17) >> 13);
        ulong pixels = (byte)Math.Clamp(column * 32768 >> 20, 0, 255) * 0x0101010101010101UL;
        for (int y = 0; y < 8; y++) BinaryPrimitives.WriteUInt64LittleEndian(to[(y * stride)..], pixels);
    }

    private static void PutTransformed(ReadOnlySpan<short> block, Span<byte> to, int stride)
    {
        Vector128<short> v0 = Vector128.Create(block), v1 = Vector128.Create(block[8..]), v2 = Vector128.Create(block[16..]), v3 = Vector128.Create(block[24..]),
            v4 = Vector128.Create(block[32..]), v5 = Vector128.Create(block[40..]), v6 = Vector128.Create(block[48..]), v7 = Vector128.Create(block[56..]);
        Transform(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7, 13, Vector256.Create((1 << 12) + (1 << 17), 1 << 12, 1 << 12, 1 << 12, 1 << 12, 1 << 12, 1 << 12, 1 << 12));
        Simd.Transpose8(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Transform(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7, 20, Vector256<int>.Zero);
        Simd.Transpose8(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        PutTwo(Simd.PackUs(v0, v1), to, stride);
        PutTwo(Simd.PackUs(v2, v3), to[(2 * stride)..], stride);
        PutTwo(Simd.PackUs(v4, v5), to[(4 * stride)..], stride);
        PutTwo(Simd.PackUs(v6, v7), to[(6 * stride)..], stride);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PutTwo(Vector128<byte> lines, Span<byte> to, int stride)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(to, lines.AsUInt64().ToScalar());
        BinaryPrimitives.WriteUInt64LittleEndian(to[stride..], lines.AsUInt64().GetElement(1));
    }

    /// <summary>fic_idct for eight columns; only the lower 16 bits of the results count.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transform(ref Vector128<short> v0, ref Vector128<short> v1, ref Vector128<short> v2, ref Vector128<short> v3,
        ref Vector128<short> v4, ref Vector128<short> v5, ref Vector128<short> v6, ref Vector128<short> v7, int shift, Vector256<int> round)
    {
        Vector256<int> i0 = Widen(v0), i1 = Widen(v1), i2 = Widen(v2), i3 = Widen(v3), i4 = Widen(v4), i5 = Widen(v5), i6 = Widen(v6), i7 = Widen(v7);
        var half = Vector256.Create(0x800);
        var t0 = 27246 * i3 + 18405 * i5;
        var t1 = 27246 * i5 - 18405 * i3;
        var t2 = 6393 * i7 + 32139 * i1;
        var t3 = 6393 * i1 - 32139 * i7;
        var t4 = 5793 * (t2 + t0 + half >> 12);
        var t5 = 5793 * (t3 + t1 + half >> 12);
        var t6 = t2 - t0;
        var t7 = t3 - t1;
        var t8 = 17734 * i2 - 42813 * i6;
        var t9 = 17734 * i6 + 42814 * i2;
        var a = (i0 - i4 << 15) + round;
        var b = (i0 + i4 << 15) + round;
        v0 = Narrow(t4 + t9 + b >> shift);
        v1 = Narrow(t6 + t7 + t8 + a >> shift);
        v2 = Narrow(t6 - t7 - t8 + a >> shift);
        v3 = Narrow(t5 - t9 + b >> shift);
        v4 = Narrow(b - t5 - t9 >> shift);
        v5 = Narrow(a - (t6 - t7) - t8 >> shift);
        v6 = Narrow(a - (t6 + t7) + t8 >> shift);
        v7 = Narrow(b - t4 + t9 >> shift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Widen(Vector128<short> v) => Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Narrow(Vector256<int> v) => Vector128.Narrow(v.GetLower(), v.GetUpper());

    private bool HasCursor(ReadOnlySpan<byte> data, int size)
    {
        if (_skipCursor || size < 32 || data.Length < CursorOffset + 4 * CursorPixels) return false;
        return BinaryPrimitives.ReadUInt16LittleEndian(data[33..]) <= Par.Width && BinaryPrimitives.ReadUInt16LittleEndian(data[35..]) <= Par.Height
            && BinaryPrimitives.ReadUInt16LittleEndian(data[37..]) == CursorSize && BinaryPrimitives.ReadUInt16LittleEndian(data[39..]) == CursorSize;
    }

    /// <summary>Blends 32x32 RGBA pixels into the shown picture; with chroma one pixel too far to the right, as in C.</summary>
    private void DrawCursor(ReadOnlySpan<byte> pixels, int x, int y)
    {
        Span<byte> luma = _cursor.AsSpan(0, CursorPixels), alpha = _cursor.AsSpan(3 * CursorPixels, CursorPixels);
        for (int i = 0; i < CursorPixels; i++)
        {
            int r = pixels[4 * i], g = pixels[4 * i + 1], b = pixels[4 * i + 2];
            _cursor[i] = (byte)((25 * r + 129 * g + 66 * b) / 255 + 16);
            _cursor[CursorPixels + i] = (byte)((-38 * r + 112 * g - 74 * b) / 255 + 128);
            _cursor[2 * CursorPixels + i] = (byte)((-18 * r + 112 * g - 94 * b) / 255 + 128);
            alpha[i] = pixels[4 * i + 3];
        }
        const int Half = CursorSize / 2, Quarter = CursorPixels / 4;
        for (int plane = 0; plane < 3; plane++)
        {
            var from = _cursor.AsSpan((plane + 1) * CursorPixels, CursorPixels);
            for (int i = 0; i < Quarter; i++)
            {
                int at = 2 * CursorSize * (i / Half) + 2 * (i % Half);
                _cursorChroma[plane * Quarter + i] = (byte)(from[at] + from[at + 1] + from[at + CursorSize] + from[at + CursorSize + 1] >> 2);
            }
        }
        Span<byte> u = _cursorChroma.AsSpan(0, Quarter), v = _cursorChroma.AsSpan(Quarter, Quarter), chromaAlpha = _cursorChroma.AsSpan(2 * Quarter, Quarter);
        int width = Math.Min(CursorSize, Par.Width - x), height = Math.Min(CursorSize, Par.Height - y);
        for (int i = 0; i < height - 1; i += 2)
        {
            int line = i * CursorSize, chromaLine = i / 2 * Half, chromaY = (y >> 1) + i / 2;
            Blend(_shown.Row(0, y + i)[x..], luma.Slice(line, width), alpha[line..]);
            Blend(_shown.Row(0, y + i + 1)[x..], luma.Slice(line + CursorSize, width), alpha[(line + CursorSize)..]);
            Blend(_shown.Row(1, chromaY)[((x >> 1) + 1)..], u.Slice(chromaLine, width / 2), chromaAlpha[chromaLine..]);
            Blend(_shown.Row(2, chromaY)[((x >> 1) + 1)..], v.Slice(chromaLine, width / 2), chromaAlpha[chromaLine..]);
        }
    }

    private static void Blend(Span<byte> to, ReadOnlySpan<byte> from, ReadOnlySpan<byte> alpha)
    {
        for (int i = 0; i < from.Length; i++) to[i] += (byte)((from[i] - to[i]) * alpha[i] >> 8);
    }

    private static ReadOnlySpan<byte> HighQuality =>
    [
        1, 2, 2, 2, 3, 3, 3, 4, 2, 2, 2, 3, 3, 3, 4, 4, 2, 2, 3, 3, 3, 4, 4, 4, 2, 2, 3, 3, 3, 4, 4, 5,
        2, 3, 3, 3, 4, 4, 5, 6, 3, 3, 3, 4, 4, 5, 6, 7, 3, 3, 3, 4, 4, 5, 7, 7, 3, 3, 4, 4, 5, 7, 7, 7,
    ];

    private static ReadOnlySpan<byte> LowQuality =>
    [
        1, 5, 6, 7, 8, 9, 9, 11, 5, 5, 7, 8, 9, 9, 11, 12, 6, 7, 8, 9, 9, 11, 11, 12, 7, 7, 8, 9, 9, 11, 12, 13,
        7, 8, 9, 9, 10, 11, 13, 16, 8, 9, 9, 10, 11, 13, 16, 19, 8, 9, 9, 11, 12, 15, 18, 23, 9, 9, 11, 12, 15, 18, 23, 27,
    ];
}

/// <summary>
/// The bits of a slice. Data behind its end are read too, but not further than 8 bits: the position stays there, as in C.
/// </summary>
internal ref struct FicBits(ReadOnlySpan<byte> data, int size)
{
    private readonly ReadOnlySpan<byte> _data = data;
    private readonly int _bits = 8 * size, _end = 8 * size + 8;
    private int _position;

    public readonly int Left => _bits - _position;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Load(ReadOnlySpan<byte> data, int position)
    {
        int at = position >> 3;
        return (at + 8 <= data.Length ? BinaryPrimitives.ReadUInt64BigEndian(data[at..]) : LoadEnd(data, at)) << (position & 7);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong LoadEnd(ReadOnlySpan<byte> data, int at)
    {
        ulong v = 0;
        for (int i = 0; i < 8; i++) v = v << 8 | ((uint)(at + i) < (uint)data.Length ? data[at + i] : 0u);
        return v;
    }

    /// <summary>After a check that there are as many.</summary>
    public uint Read8()
    {
        uint v = (uint)(Load(_data, _position) >> 56);
        _position += 8;
        return v;
    }

    public void Back7() => _position -= 7;

    public bool ReadCoefficient(out int value) => Read(_data, ref _position, _end, out value);

    /// <summary>get_se_golomb; false if the value is not one of a coefficient.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Read(ReadOnlySpan<byte> data, ref int position, int end, out int value)
    {
        const int MaxZeros = 12;
        uint window = (uint)(Load(data, position) >> 32);
        int zeros = BitOperations.LeadingZeroCount(window);
        if (zeros > MaxZeros) return ReadLong(data, ref position, end, zeros, out value);
        uint code;
        if (zeros <= 4)
        {
            code = window >> 31 - 2 * zeros;
            position = Math.Min(position + 2 * zeros + 1, end);
        }
        else
        {   // C does this in two steps, which makes a difference at the end
            position = Math.Min(position + zeros, end);
            code = (uint)(Load(data, position) >> 63 - zeros);
            position = Math.Min(position + zeros + 1, end);
        }
        int sign = -(int)(code & 1);
        value = ((int)(code >> 1) ^ sign) - sign;
        return value is >= -2048 and <= 2048;
    }

    /// <summary>More zeros make values that are too large, except that C takes a cache of zeros (25 to 32 bits are valid in it) for 31 of them and a number of 32 bits.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ReadLong(ReadOnlySpan<byte> data, ref int position, int end, int zeros, out int value)
    {
        value = 0;
        if (zeros < 32 - (position & 7)) return false;
        position = Math.Min(position + 31, end);
        uint code = (uint)(Load(data, position) >> 32) & uint.MaxValue << (position & 7);
        position = Math.Min(position + 32, end);
        value = (code & 1) != 0 ? -(int)(code >> 1) : (int)(code >> 1);
        return value is >= -2048 and <= 2048;
    }

    public bool ReadCoefficients(scoped Span<short> block, ReadOnlySpan<byte> matrix, int count)
    {
        var data = _data;
        int position = _position, end = _end;
        block = block[..64];
        matrix = matrix[..64];
        foreach (byte zigzag in Canopus.Zigzag[..count])
        {
            if (!Read(data, ref position, end, out int value)) return false;
            int at = zigzag & 63;
            block[at] = (short)(value * matrix[at]);
        }
        _position = position;
        return true;
    }
}
