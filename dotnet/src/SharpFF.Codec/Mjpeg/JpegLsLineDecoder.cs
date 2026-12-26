// Port of libavcodec/jpeglsdec.c, jpegls.c, jpegls.h and get_ur_golomb_jpegls of golomb.h (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Mjpeg;

/// <summary>
/// The adaptive coding of the lines of JPEG-LS: a sample is predicted from its neighbours, and the differences between those choose one of
/// 365 contexts for the Golomb code of the error. Flat areas are coded as runs. Fill in <see cref="Data"/> and the parameters, then call
/// <see cref="Reset"/> at the start and after each restart marker.
/// </summary>
internal sealed class JpegLsLineDecoder
{
    private const int RunContext = 365, Overflow = -0x10000;

    private struct Context
    {
        /// <summary>The sums of the absolute errors and of the errors, how many there are, and the correction of the prediction.</summary>
        public int Magnitude, Bias, Count, Correction;
    }

    /// <summary>The coded data without stuffed bits, with <see cref="Padding"/> zeros at the end.</summary>
    public byte[] Data = [];
    public const int Padding = 64;
    public int DataBits;
    private int _position;

    /// <summary>The largest error; lossless if 0.</summary>
    public int Near;
    public int Bits, MaxValue, T1, T2, T3, ResetCount;

    private readonly Context[] _contexts = new Context[367];
    private readonly int[] _runIndex = new int[4];
    private int _limit, _escapeBits, _range;
    /// <summary>The classes of the differences of 8-bit samples.</summary>
    private readonly sbyte[] _classes = new sbyte[512];
    private (int, int, int, int) _classesFor;

    private static ReadOnlySpan<byte> Log2Run => [0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 9, 10, 11, 12, 13, 14, 15];

    /// <summary>ff_jpegls_reset_coding_parameters: puts the default in place of the parameters that are 0.</summary>
    public void SetDefaults()
    {
        if (MaxValue == 0) MaxValue = (1 << Bits) - 1;
        int t1, t2, t3;
        if (MaxValue >= 128)
        {
            int factor = Math.Min(MaxValue, 4095) + 128 >> 8;
            (t1, t2, t3) = (factor + 2 + 3 * Near, factor * 4 + 3 + 5 * Near, factor * 17 + 4 + 7 * Near);
        }
        else
        {
            int factor = 256 / (MaxValue + 1);
            (t1, t2, t3) = (Math.Max(2, 3 / factor + 3 * Near), Math.Max(3, 7 / factor + 5 * Near), Math.Max(4, 21 / factor + 7 * Near));
        }
        if (T1 == 0) T1 = Clip(t1, Near + 1);
        if (T2 == 0) T2 = Clip(t2, T1);
        if (T3 == 0) T3 = Clip(t3, T2);
        if (ResetCount == 0) ResetCount = 64;

        int Clip(int v, int min) => v > MaxValue || v < min ? min : v;
    }

    public bool ParametersAreValid => MaxValue < 1 << Bits && T1 <= T2 && T2 <= T3 && T3 <= MaxValue && ResetCount <= Math.Max(255, MaxValue);

    /// <summary>ff_jpegls_init_state, and starts to read <see cref="Data"/>.</summary>
    public void Reset()
    {
        _position = 0;
        int step = 2 * Near + 1;
        _range = (MaxValue + step - 1) / step + 1;
        _escapeBits = _range <= 1 ? 0 : BitOperations.Log2((uint)_range - 1) + 1;
        int bits = Math.Max(BitOperations.Log2((uint)MaxValue | 1) + 1, 2);
        _limit = 2 * (bits + Math.Max(bits, 8)) - _escapeBits;
        _contexts.AsSpan().Fill(new() { Magnitude = Math.Max(_range + 32 >> 6, 2), Count = 1 });
        Array.Clear(_runIndex);
        if (_classesFor == (T1, T2, T3, Near)) return;
        _classesFor = (T1, T2, T3, Near);
        for (int i = 0; i < 512; i++) _classes[i] = (sbyte)Classify(i - 256);
    }

    /// <summary>ff_jpegls_quantize.</summary>
    private int Classify(int v)
    {
        if (v < 0) return v <= -T3 ? -4 : v <= -T2 ? -3 : v <= -T1 ? -2 : v < -Near ? -1 : 0;
        return v <= Near ? 0 : v < T1 ? 1 : v < T2 ? 2 : v < T3 ? 3 : 4;
    }

    private interface ISample
    {
        static abstract int Size { get; }
        static abstract int Read(ReadOnlySpan<byte> line, int x);
        static abstract void Write(Span<byte> line, int x, int v);
    }

    private readonly struct Sample8 : ISample
    {
        public static int Size => 1;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Read(ReadOnlySpan<byte> line, int x) => line[x];
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(Span<byte> line, int x, int v) => line[x] = (byte)v;
    }

    private readonly struct Sample16 : ISample
    {
        public static int Size => 2;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Read(ReadOnlySpan<byte> line, int x) => BinaryPrimitives.ReadUInt16LittleEndian(line.Slice(2 * x, 2));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(Span<byte> line, int x, int v) => BinaryPrimitives.WriteUInt16LittleEndian(line.Slice(2 * x, 2), (ushort)v);
    }

    /// <summary>ls_decode_line: false if the data is damaged or ends.</summary>
    /// <param name="last">The line above; both begin with the first sample of the component.</param>
    /// <param name="aboveLeft">What was above the first sample of the line above.</param>
    /// <param name="width">The number of samples in a line, all components together.</param>
    public bool DecodeLine(ReadOnlySpan<byte> last, Span<byte> line, int aboveLeft, int width, int stride, int component) =>
        Bits <= 8 ? Decode<Sample8>(last, line, aboveLeft, width, stride, component) : Decode<Sample16>(last, line, aboveLeft, width, stride, component);

    private bool Decode<T>(ReadOnlySpan<byte> last, Span<byte> line, int aboveLeft, int width, int stride, int component) where T : struct, ISample
    {
        int length = (width - component) * T.Size;
        last = last[..length];
        line = line[..length];
        ReadOnlySpan<byte> data = Data;
        ReadOnlySpan<sbyte> classes = _classes.AsSpan(0, 512);
        Span<Context> contexts = _contexts;
        int position = _position, end = DataBits, near = Near, max = MaxValue, limit = _limit;
        int step = 2 * near + 1, wrap = _range * step;

        int above = T.Read(last, 0), left = above;
        int class1 = Class(classes, above - aboveLeft);
        for (int x = 0; x < width; x += stride)
        {
            if (position >= end) return false;
            int aboveRight = x >= width - stride ? above : T.Read(last, x + stride);
            int d0 = aboveRight - above, d1 = above - aboveLeft, d2 = aboveLeft - left;
            int value;
            if ((d0 | d1 | d2) == 0 || near != 0 && Math.Abs(d0) <= near && Math.Abs(d1) <= near && Math.Abs(d2) <= near)
            {
                _position = position;
                int next = ReadRun<T>(line, x, width, stride, component, left);
                if (next < 0) return false;
                if (next >= width) return true;
                x = next;
                above = T.Read(last, x);
                aboveRight = x >= width - stride ? above : T.Read(last, x + stride);
                value = ReadRunEnd(left, above, component);
                position = _position;
                class1 = Class(classes, aboveRight - above);
            }
            else
            {
                int class0 = Class(classes, d0), context = class0 * 81 + class1 * 9 + Class(classes, d2);
                class1 = class0; // the next sample has this difference again
                int sign = context >> 31; // the contexts are symmetric
                ref var c = ref contexts[(context ^ sign) - sign];

                // The median of the neighbours and of their plane
                int difference = left - above, larger = difference & ~(difference >> 31), smaller = difference & difference >> 31;
                int plane = left - aboveLeft; // relative to the sample above, as the two before
                plane -= plane - larger & ~(plane - larger >> 31);
                plane += smaller - plane & ~(smaller - plane >> 31);
                value = above + plane + ((c.Correction ^ sign) - sign);
                if ((uint)value > (uint)max) value = value < 0 ? 0 : max;

                // ls_get_code_regular
                int magnitude = c.Magnitude, count = c.Count, bias = c.Bias;
                int k = CodeBits((uint)count, (uint)magnitude);
                ulong bits = BinaryPrimitives.ReadUInt64BigEndian(data[(position >> 3)..]) << (position & 7);
                int zeros = BitOperations.LeadingZeroCount(bits), code;
                if (zeros + k < 56 && zeros + 1 < limit)
                {
                    code = (zeros << k) + (int)((bits << zeros << 1) >> 1 >> 63 - k);
                    position += zeros + 1 + k;
                }
                else code = ReadLongCode(ref position, k, limit);
                int error = code >> 1 ^ -(code & 1);
                if (k == 0 && near == 0 && 2 * bias <= -count) error = ~error;

                // ff_jpegls_update_state_regular
                int size = Math.Abs(error);
                if (size > 0xFFFF || size > int.MaxValue - magnitude) error = Overflow;
                else
                {
                    magnitude += size;
                    error *= step;
                    bias += error;
                    if (count == ResetCount)
                    {
                        magnitude >>= 1;
                        bias >>= 1;
                        count >>= 1;
                    }
                    count++;
                    if (bias <= -count)
                    {
                        bias = Math.Max(bias + count, 1 - count);
                        if (c.Correction > -128) c.Correction--;
                    }
                    else if (bias > 0)
                    {
                        bias = Math.Min(bias - count, 0);
                        if (c.Correction < 127) c.Correction++;
                    }
                    c.Magnitude = magnitude;
                    c.Bias = bias;
                    c.Count = count;
                }
                value += (error ^ sign) - sign;
            }
            if (near != 0)
            {
                if (value < -near) value += wrap;
                else if (value > max + near) value -= wrap;
                value = Math.Min(Math.Max(value, 0), max);
            }
            left = value & max;
            T.Write(line, x, left);
            aboveLeft = above;
            above = aboveRight;
        }
        _position = position;
        return true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int Class(ReadOnlySpan<sbyte> table, int v) => T.Size == 1 ? table[v + 256 & 511] : Classify(v);
    }

    /// <summary>The smallest k with count * 2^k >= sum.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CodeBits(uint count, uint sum)
    {
        int k = BitOperations.LeadingZeroCount(count) - BitOperations.LeadingZeroCount(sum);
        k &= ~(k >> 31);
        return count << k < sum ? k + 1 : k;
    }

    private uint Peek(int position, int count)
    {
        if (count == 0 || position >> 3 > Data.Length - 8) return 0;
        return (uint)(BinaryPrimitives.ReadUInt64BigEndian(Data.AsSpan(position >> 3)) << (position & 7) >> 64 - count);
    }

    /// <summary>get_ur_golomb_jpegls for codes that do not fit into the bits at hand; -1 if there are too many zeros.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int ReadLongCode(ref int position, int k, int limit)
    {
        const int AtOnce = 25; // MIN_CACHE_BITS
        int zeros = 0;
        for (; zeros + AtOnce <= limit && Peek(position, AtOnce) == 0; zeros += AtOnce)
        {
            if (position >= DataBits) return -1;
            position += AtOnce;
        }
        for (; zeros < limit && Peek(position, 1) == 0; zeros++) position++;
        position++;
        int code;
        if (zeros < limit - 1)
        {
            code = (int)Peek(position, k) + (zeros << k);
            position += k;
            return code;
        }
        if (_escapeBits == 0 || zeros != limit - 1) return -1;
        code = (int)Peek(position, _escapeBits) + 1;
        position += _escapeBits;
        return code;
    }

    /// <summary>Repeats the sample on the left. Returns the position of the sample after the run, or -1 for damaged data.</summary>
    private int ReadRun<T>(Span<byte> line, int x, int width, int stride, int component, int value) where T : struct, ISample
    {
        int position = _position;
        ref int index = ref _runIndex[component];
        int length;
        while (Peek(position++, 1) != 0)
        {
            int full = 1 << Log2Run[index];
            length = Math.Min(full, (width - x) / stride);
            x = Fill<T>(line, x, length, stride, value);
            if (length != full || x >= width)
            {
                if (length == full && index < 31) index++;
                _position = position;
                return width;
            }
            if (index < 31) index++;
        }
        int bits = Log2Run[index];
        length = Math.Min((int)Peek(position, bits), (width - x) / stride);
        _position = position + bits;
        x = Fill<T>(line, x, length, stride, value);
        return x < width ? x : -1;
    }

    private static int Fill<T>(Span<byte> line, int x, int count, int stride, int value) where T : struct, ISample
    {
        for (; count > 0; count--, x += stride) T.Write(line, x, value);
        return x;
    }

    /// <summary>The sample after a run, with ls_get_code_runterm.</summary>
    private int ReadRunEnd(int left, int above, int component)
    {
        ref int index = ref _runIndex[component];
        int type = Math.Abs(left - above) <= Near ? 1 : 0;
        ref var c = ref _contexts[RunContext + type];
        int k = CodeBits((uint)c.Count, (uint)(c.Magnitude + (type != 0 ? c.Count >> 1 : 0)));
        int code = ReadLongCode(ref _position, k, _limit - Log2Run[index] - 1), error = Overflow;
        if (code >= 0)
        {
            int map = k == 0 && (type != 0 || code != 0) && 2 * c.Bias < c.Count ? 1 : 0;
            code += type + map;
            error = code >> 1;
            if ((code & 1) != 0)
            {
                error = map - (code + 1 >> 1);
                c.Bias++;
            }
            int size = Math.Abs(error);
            if (size > 0xFFFF || size - type > int.MaxValue - c.Magnitude) error = Overflow;
            else
            {
                c.Magnitude += size - type;
                error *= 2 * Near + 1;
                if (c.Count == ResetCount)
                {
                    c.Magnitude >>= 1;
                    c.Bias >>= 1;
                    c.Count >>= 1;
                }
                c.Count++;
            }
        }
        if (index > 0) index--;
        return Near != 0 && type != 0 ? left + error : above < left ? above - error : above + error;
    }
}
