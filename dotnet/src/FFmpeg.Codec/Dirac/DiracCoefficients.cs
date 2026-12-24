// Port of the coefficient decoding of libavcodec/diracdec.c and of libavcodec/dirac_vlc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using FFmpeg.Util;
using static FFmpeg.Codec.Dirac.DiracSamples;

namespace FFmpeg.Codec.Dirac;

/// <summary>What the picture header says about the wavelet transform, and the decoding of the coefficients of a picture.</summary>
internal sealed class DiracCoefficients
{
    public int Wavelet, Levels;
    /// <summary>2 bytes per coefficient for 8 bit video, else 4.</summary>
    public int SampleSize = 2;
    /// <summary>The picture has no residual data (zero_res).</summary>
    public bool NoResidual;
    /// <summary>Schroedinger before 1.0.8 stores no quantiser change for a band with only one codeblock.</summary>
    public bool OldDeltaQuant;

    private bool _codeblockQuant, _inter;
    private readonly (int Width, int Height)[] _codeblocks = new (int, int)[DiracPlane.MaxLevels + 1];
    private readonly byte[] _matrix = new byte[DiracPlane.MaxLevels * 4];
    /// <summary>Low delay syntax: slices per line and column, bytes per slice as a fraction; high quality: skipped bytes and unit of the lengths.</summary>
    private uint _slicesX, _slicesY, _prefixBytes, _sizeScaler;
    private int _bytesNum, _bytesDen;
    private DiracArith _arith;

    // ---- picture header ----

    /// <summary>dirac_unpack_idwt_params.</summary>
    public void ReadParameters(ref DiracBitReader r, bool inter, bool lowDelay, bool highQuality, int width, int height)
    {
        _inter = inter;
        r.Align();
        NoResidual = inter && r.ReadBit();
        if (NoResidual) return;
        Wavelet = (int)Checked(ref r, 0, 6, "wavelet_idx is too big");
        Levels = (int)Checked(ref r, 1, DiracPlane.MaxLevels, "invalid number of DWT decompositions");
        if (!lowDelay)
        {
            if (!r.ReadBit())
            {
                _codeblocks.AsSpan(0, Levels + 1).Fill((1, 1));
                return;
            }
            for (int i = 0; i <= Levels; i++)
            {
                _codeblocks[i].Width = (int)Checked(ref r, 1, width >> Levels - i, "codeblock width invalid");
                _codeblocks[i].Height = (int)Checked(ref r, 1, height >> Levels - i, "codeblock height invalid");
            }
            _codeblockQuant = Checked(ref r, 0, 1, "unknown codeblock mode") != 0;
            return;
        }

        (_slicesX, _slicesY) = (r.ReadUe(), r.ReadUe());
        if (_slicesX * _slicesY == 0 || (ulong)_slicesX * _slicesY > int.MaxValue || (ulong)_slicesX * (uint)width > int.MaxValue ||
            (ulong)_slicesY * (uint)height > int.MaxValue || _slicesX > width || _slicesY > height)
        {
            _slicesX = _slicesY = 0;
            throw FFmpegException.InvalidData("Invalid numx/y");
        }
        if (highQuality)
        {
            (_prefixBytes, _sizeScaler) = (r.ReadUe(), r.ReadUe());
            if (_prefixBytes >= int.MaxValue / 8) throw FFmpegException.InvalidData("too many prefix bytes");
        }
        else
        {
            (_bytesNum, _bytesDen) = ((int)r.ReadUe(), (int)r.ReadUe());
            if (_bytesDen <= 0) throw FFmpegException.InvalidData("Invalid lowdelay.bytes.den");
        }

        if (r.ReadBit())
            for (int level = 0; level < Levels; level++)
                for (int o = level > 0 ? 1 : 0; o < 4; o++) _matrix[level * 4 + o] = (byte)r.ReadUe();
        else
        {
            if (Levels > 4) throw FFmpegException.InvalidData($"Mandatory custom low delay matrix missing for depth {Levels}");
            for (int i = 0; i < Levels * 4; i++)
            {
                _matrix[i] = DiracTables.DefaultMatrix[Wavelet * 16 + i];
                // haar without shift differs for different depths
                if (Wavelet == 3) _matrix[i] += (byte)(4 * (Levels - 1 - (i >> 2)));
            }
        }
    }

    private static uint Checked(ref DiracBitReader r, int min, int max, string error)
    {
        uint v = r.ReadUe();
        return v >= (uint)min && v <= (uint)max ? v : throw FFmpegException.InvalidData(error);
    }

    // ---- core syntax ----

    /// <summary>decode_component: all subbands of a plane. <paramref name="data"/> is the array that r reads from <paramref name="start"/> on.</summary>
    public void DecodePlane(DiracPlane plane, ref DiracBitReader r, byte[] data, int start, bool arithmetic)
    {
        plane.ClearCoefficients();
        int bad = 0;
        for (int level = 0; level < Levels; level++)
        {
            for (int o = level > 0 ? 1 : 0; o < 4; o++)
            {
                var b = plane.Bands[level][o];
                r.Align();
                uint length = r.ReadUe();
                b.DataLength = (int)length;
                if (length == 0) continue;
                uint quant = r.ReadUe();
                b.Quant = quant < DiracTables.QuantCount ? (int)quant : 0;
                if (quant >= DiracTables.QuantCount) throw FFmpegException.InvalidData($"Unsupported quant {quant}");
                r.Align();
                b.DataStart = r.Position / 8;
                uint left = (uint)Math.Max(r.BitsLeft / 8, 0);
                if (length > left)
                {
                    b.DataLength = (int)left;
                    bad++;
                }
                r.Skip(b.DataLength * 8L);
            }
            // The contexts of a band depend on the level before.
            if (arithmetic)
                for (int o = level > 0 ? 1 : 0; o < 4; o++) if (!DecodeBand(plane, plane.Bands[level][o], r.Data, data, start, true)) bad++;
        }
        if (!arithmetic)
            for (int level = 0; level < Levels; level++)
                for (int o = level > 0 ? 1 : 0; o < 4; o++) if (!DecodeBand(plane, plane.Bands[level][o], r.Data, data, start, false)) bad++;
        if (bad > (Levels * 3 + 1) / 2) throw FFmpegException.InvalidData("too many damaged subbands");
    }

    /// <summary>decode_subband_internal; false when it is damaged.</summary>
    private bool DecodeBand(DiracPlane plane, DiracBand b, ReadOnlySpan<byte> bytes, byte[] data, int start, bool arithmetic)
    {
        if (b.DataLength == 0) return true;
        var r = new DiracBitReader(bytes[b.DataStart..], b.DataLength * 8);
        if (arithmetic) _arith.Init(data, start + b.DataStart, ref r, b.DataLength);
        var (columns, rows) = _codeblocks[b.Level + (b.Orientation != DiracBand.LL ? 1 : 0)];
        bool single = columns + rows == 2;
        int top = 0;
        for (int y = 0; y < rows; y++)
        {
            int bottom = (int)(b.Height * (y + 1L) / rows), left = 0;
            for (int x = 0; x < columns; x++)
            {
                int right = (int)(b.Width * (x + 1L) / columns);
                if (!DecodeCodeblock(plane, b, ref r, left, right, top, bottom, single, arithmetic)) return false;
                left = right;
            }
            top = bottom;
        }
        if (b.Orientation == DiracBand.LL && !_inter) PredictDc(plane);
        return true;
    }

    /// <summary>codeblock.</summary>
    private bool DecodeCodeblock(DiracPlane plane, DiracBand b, ref DiracBitReader r, int left, int right, int top, int bottom, bool single, bool arithmetic)
    {
        if (!single && (arithmetic ? _arith.Bit(DiracArith.ZeroBlock) != 0 : r.ReadBit())) return true;
        if (_codeblockQuant && !(OldDeltaQuant && single))
        {
            int delta = arithmetic ? _arith.Int(DiracArith.DeltaQuant, DiracArith.DeltaQuantData) : r.ReadSe();
            if (delta > int.MaxValue - b.Quant || b.Quant + delta < 0) return false;
            b.Quant += delta;
        }
        if (b.Quant >= DiracTables.QuantCount)
        {
            b.Quant = 0;
            return false;
        }
        int scale = DiracTables.Scale[b.Quant], offset = (_inter ? DiracTables.InterOffset : DiracTables.IntraOffset)[b.Quant] + 2;
        if (arithmetic)
            return SampleSize == 2 ? ArithmeticBlock16(plane, b, left, right, top, bottom, scale, offset) : ArithmeticBlock32(plane, b, left, right, top, bottom, scale, offset);
        for (int y = top; y < bottom; y++)
        {
            if (r.BitsLeft < 1) return false;
            var row = plane.Coefficients.AsSpan(b.Offset + y * b.Stride, right * SampleSize);
            for (int x = left; x < right; x++) PutSample(row, x, ReadCoefficient(ref r, scale, offset));
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PutSample(Span<byte> row, int x, int v)
    {
        if (SampleSize == 2) Put<short>(row, x * 2, v);
        else Put<int>(row, x * 4, v);
    }

    // One method per size, so that few variables compete for registers.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool ArithmeticBlock16(DiracPlane p, DiracBand b, int left, int right, int top, int bottom, int scale, int offset) => ArithmeticBlock<short>(p, b, left, right, top, bottom, scale, offset);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool ArithmeticBlock32(DiracPlane p, DiracBand b, int left, int right, int top, int bottom, int scale, int offset) => ArithmeticBlock<int>(p, b, left, right, top, bottom, scale, offset);

    /// <summary>coeff_unpack_arith over a codeblock.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ArithmeticBlock<E>(DiracPlane plane, DiracBand b, int left, int right, int top, int bottom, int scale, int offset)
    {
        ref var c = ref _arith;
        if (c.Error || right <= left) return top >= bottom || !c.Error;
        int size = typeof(E) == typeof(short) ? 2 : 4, orientation = b.Orientation;
        var (low, range, counter, position) = (c.Low, c.Range, c.Counter, c.Position);
        var src = c.Data.AsSpan(0, c.End);
        var next = DiracArith.Next;
        int y = top;
        for (; y < bottom && !c.Error; y++)
        {
            // Sample x of the line is at x + 1. The line above lies one stride before; the buffer has a margin.
            var row = plane.Coefficients.AsSpan(b.Offset + y * b.Stride - size, (right + 1) * size);
            var up = plane.Coefficients.AsSpan(b.Offset + (y - 1) * b.Stride - size, (right + 1) * size);
            Span<byte> parent = default;
            if (b.Parent is { } q) parent = plane.Coefficients.AsSpan(q.Offset + q.Stride * (y >> 1), ((right - 1) / 2 + 1) * size);
            int w = left == 0 ? 0 : Get<E>(row, left * size), nw = left == 0 ? 0 : Get<E>(up, left * size);
            for (int x = left; x < right; x++)
            {
                int n = Get<E>(up, (x + 1) * size), context = (w | n | nw) == 0 ? DiracArith.Zpzn1 + 1 : DiracArith.Zpzn1;
                if (!parent.IsEmpty && Get<E>(parent, (x >> 1) * size) != 0) context += 2;
                uint v = 1;
                while (DiracArith.Bit(ref c, src, context, ref low, ref range, ref counter, ref position) == 0)
                {
                    if (v >= 0x40000000)
                    {
                        c.Error = true;
                        v = 0;
                        break;
                    }
                    v = v * 2 + (uint)DiracArith.Bit(ref c, src, DiracArith.CoeffData, ref low, ref range, ref counter, ref position);
                    context = next[context & 31];
                }
                if (--v != 0)
                {
                    int predicted = orientation == DiracBand.HL ? n : orientation == DiracBand.LH ? w : 0;
                    v = (v * (uint)scale + (uint)offset) >> 2;
                    int sign = DiracArith.Bit(ref c, src, DiracArith.SignZero + Math.Sign(predicted), ref low, ref range, ref counter, ref position);
                    v = (v ^ (uint)-sign) + (uint)sign;
                }
                w = typeof(E) == typeof(short) ? (short)v : (int)v;
                nw = n;
                Put<E>(row, (x + 1) * size, w);
            }
        }
        (c.Low, c.Range, c.Counter, c.Position) = (low, range, counter, Math.Min(position, c.End));
        // C does not see an error in the last line.
        return y == bottom;
    }

    /// <summary>intra_dc_prediction.</summary>
    private void PredictDc(DiracPlane plane)
    {
        if (SampleSize == 2) PredictDc<short>(plane, plane.Bands[0][DiracBand.LL]);
        else PredictDc<int>(plane, plane.Bands[0][DiracBand.LL]);
    }

    private static void PredictDc<E>(DiracPlane plane, DiracBand b)
    {
        int size = typeof(E) == typeof(short) ? 2 : 4;
        Span<byte> up = default;
        for (int y = 0; y < b.Height; y++)
        {
            var row = plane.Coefficients.AsSpan(b.Offset + y * b.Stride, b.Width * size);
            int left = 0, corner = 0;
            for (int x = 0; x < row.Length; x += size)
            {
                int above = y == 0 ? 0 : Get<E>(up, x);
                int p = y == 0 ? left : x == 0 ? above : DiracMotion.Third(left + above + corner);
                Put<E>(row, x, Get<E>(row, x) + p);
                (left, corner) = (Get<E>(row, x), above);
            }
            up = row;
        }
    }

    // ---- low delay and high quality syntax ----

    /// <summary>decode_lowdelay.</summary>
    public void DecodeSlices(DiracPlane[] planes, ref DiracBitReader r, bool highQuality, bool dcPrediction)
    {
        r.Align();
        // The lengths are checked before any slice is decoded.
        for (int pass = 0; pass < 2; pass++)
        {
            int position = r.Position / 8, left = r.BitsLeft, number = 0, count = (int)(_slicesX * _slicesY);
            for (; number < count && left > 0; number++)
            {
                long bytes = highQuality ? HighQualitySize(r.Data[position..], left)
                    : (number + 1) * (long)_bytesNum / _bytesDen - number * (long)_bytesNum / _bytesDen;
                if (pass == 0 && (bytes >= int.MaxValue || bytes * 8 > left)) throw FFmpegException.InvalidData("too many bytes");
                if (pass == 1)
                {
                    var slice = new DiracBitReader(r.Data[position..], left);
                    int sx = number % (int)_slicesX, sy = number / (int)_slicesX;
                    if (highQuality) HighQualitySlice(planes, ref slice, sx, sy);
                    else LowDelaySlice(planes, ref slice, sx, sy, (int)bytes);
                }
                position += (int)bytes;
                left = left / 8 >= bytes ? left - (int)bytes * 8 : 0;
            }
            if (highQuality && number != count) throw FFmpegException.InvalidData("too few slices");
        }
        if (dcPrediction) foreach (var p in planes) PredictDc(p);
    }

    private long HighQualitySize(ReadOnlySpan<byte> data, int bits)
    {
        long bytes = _prefixBytes + 1;
        for (int i = 0; i < 3; i++) if (bytes <= bits / 8) bytes += (long)data[(int)bytes] * _sizeScaler + 1;
        return bytes;
    }

    /// <summary>decode_lowdelay_slice.</summary>
    private void LowDelaySlice(DiracPlane[] planes, ref DiracBitReader r, int sx, int sy, int bytes)
    {
        int quant = r.Read(7), lengthBits = BitOperations.Log2((uint)(8 * bytes) | 1) + 1;
        int lumaBits = (int)r.ReadLong(lengthBits), end = r.Position + Math.Min(lumaBits, r.BitsLeft);
        for (int level = 0; level < Levels; level++)
            for (int o = level > 0 ? 1 : 0; o < 4; o++) SliceBand(planes[0], null, level, o, ref r, quant, sx, sy, end);
        // The sign is that of the C code: it goes back when bits are left.
        r.Skip(r.Position - end);
        end = r.Position + Math.Min(8 * bytes - 7 - lengthBits - lumaBits, r.BitsLeft);
        for (int level = 0; level < Levels; level++)
            for (int o = level > 0 ? 1 : 0; o < 4; o++) SliceBand(planes[1], planes[2], level, o, ref r, quant, sx, sy, end);
    }

    /// <summary>decode_subband: coefficients of one plane, or of two alternately, until the bits of the slice end.</summary>
    private void SliceBand(DiracPlane p, DiracPlane? q, int level, int orientation, ref DiracBitReader r, int quant, int sx, int sy, int end)
    {
        quant = Math.Max(quant - _matrix[level * 4 + orientation], 0);
        DiracBand b = p.Bands[level][orientation];
        var (left, right, top, bottom) = SliceArea(b, sx, sy);
        if (quant >= DiracTables.QuantCount || r.Position >= end || right <= left) return;
        int scale = DiracTables.Scale[quant], offset = DiracTables.IntraOffset[quant] + 2;
        for (int y = top; y < bottom; y++)
        {
            var row = p.Coefficients.AsSpan(b.Offset + y * b.Stride, right * SampleSize);
            var row2 = q is null ? default : q.Coefficients.AsSpan(q.Bands[level][orientation].Offset + y * b.Stride, right * SampleSize);
            for (int x = left; x < right; x++)
            {
                PutSample(row, x, ReadCoefficient(ref r, scale, offset));
                if (r.Position >= end) return;
                if (row2.IsEmpty) continue;
                PutSample(row2, x, ReadCoefficient(ref r, scale, offset));
                if (r.Position >= end) return;
            }
        }
    }

    private (int Left, int Right, int Top, int Bottom) SliceArea(DiracBand b, int sx, int sy) =>
        ((int)((uint)(b.Width * sx) / _slicesX), (int)((uint)(b.Width * (sx + 1)) / _slicesX),
         (int)((uint)(b.Height * sy) / _slicesY), (int)((uint)(b.Height * (sy + 1)) / _slicesY));

    /// <summary>coeff_unpack_golomb.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadCoefficient(ref DiracBitReader r, int scale, int offset)
    {
        if (r.BitsLeft > 64)
        {
            ulong window = BinaryPrimitives.ReadUInt64BigEndian(r.Data[(r.Position >> 3)..]) << (r.Position & 7);
            int zeros = BitOperations.LeadingZeroCount(window & 0xAAAAAAAAAAAAAAAA);
            if (zeros == 0)
            {
                r.Position++;
                return 0;
            }
            if (zeros <= 48)
            {
                uint value = 1;
                int sign = (int)(window << zeros + 1 >> 63);
                r.Position += zeros + 2;
                for (window <<= 1; zeros > 0; zeros -= 2, window <<= 2) value = value << 1 | (uint)(window >> 63);
                int v = (int)(((value - 1) * (uint)scale + (uint)offset) >> 2);
                return (v ^ -sign) + sign;
            }
        }
        return ReadLastCoefficient(ref r, scale, offset);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadLastCoefficient(ref DiracBitReader r, int scale, int offset)
    {
        int v = r.ReadSe();
        return v == 0 ? 0 : Dequantize(v, scale, offset);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Dequantize(int v, int scale, int offset) =>
        v == 0 ? 0 : v < 0 ? -(int)((uint)(-v * scale + offset) >> 2) : (int)((uint)(v * scale + offset) >> 2);

    private byte[] _slice = [];

    /// <summary>decode_hq_slice. An error leaves the rest of the slice as it is.</summary>
    private void HighQualitySlice(DiracPlane[] planes, ref DiracBitReader r, int sx, int sy)
    {
        r.Skip(8L * _prefixBytes);
        int quant = r.Read(8);
        if (quant >= DiracTables.QuantCount) return;
        foreach (var plane in planes)
        {
            long length = (long)_sizeScaler * r.Read(8), end = r.Position + 8 * length;
            r.Align();
            if (length * 8 > r.BitsLeft) return;
            int count = 0;
            for (int level = 0; level < Levels; level++)
            {
                var (left, right, top, bottom) = SliceArea(plane.Bands[level][3], sx, sy);
                count += (right - left) * (bottom - top) * (level > 0 ? 3 : 4);
            }
            int bytes = count * SampleSize;
            if (_slice.Length < bytes + 64) _slice = new byte[2 * bytes + 64];
            var data = r.Data[(r.Position >> 3)..];
            int got = SampleSize == 2 ? ReadAll16(data, (int)length, _slice, count) : ReadAll32(data, (int)length, _slice, count);
            _slice.AsSpan(got * SampleSize, bytes - got * SampleSize).Clear();
            int o = 0;
            for (int level = 0; level < Levels; level++)
                for (int orientation = level > 0 ? 1 : 0; orientation < 4; orientation++)
                {
                    var b = plane.Bands[level][orientation];
                    var (left, right, top, bottom) = SliceArea(b, sx, sy);
                    int index = Math.Max(quant - _matrix[level * 4 + orientation], 0), n = (right - left) * SampleSize;
                    int scale = DiracTables.Scale[index], offset = DiracTables.IntraOffset[index] + 2;
                    // The x86 version for int does groups of four. What it writes too much can remain to the right of the last slice.
                    int all = SampleSize == 4 && right - left > 2 ? MathUtil.Align(n, 16) : n;
                    for (int y = top; y < bottom; y++, o += n)
                    {
                        var row = plane.Coefficients.AsSpan(b.Offset + y * b.Stride + left * SampleSize, all);
                        if (SampleSize == 2) DequantizeRow<short>(_slice.AsSpan(o, n), row, scale, offset);
                        else DequantizeRow<int>(_slice.AsSpan(o, all), row, scale, offset);
                    }
                }
            r.Skip(end - r.Position);
        }
    }

    /// <summary>dequant_subband.</summary>
    private static void DequantizeRow<E>(ReadOnlySpan<byte> s, Span<byte> d, int scale, int offset)
    {
        int size = typeof(E) == typeof(short) ? 2 : 4, x = 0;
        for (; x <= s.Length - 8 * size; x += 8 * size)
        {
            var c = LoadWide<E>(s, x);
            var sign = c >> 31;
            var v = (((c ^ sign) - sign) * scale + Vector256.Create(offset)).AsUInt32() >> 2;
            StoreWide<E>(d, x, Vector256.AndNot((v.AsInt32() ^ sign) - sign, Vector256.Equals(c, default)));
        }
        for (; x < s.Length; x += size) Put<E>(d, x, Dequantize(Get<E>(s, x), scale, offset));
    }

    // ---- dirac_vlc.c ----

    /// <summary>
    /// What a byte of Golomb codes does (LUTState): it ends up to eight values, the first of which can have begun before. An entry is for
    /// a state at the start of the byte and the byte.
    /// </summary>
    private struct GolombByte
    {
        /// <summary>The values that end after the first one, in elements 1 to 4. Later ones are always 0.</summary>
        public Vector128<short> Values;
        /// <summary>The first value goes on with these bits; this sign (0: the value is zero) and number of all values.</summary>
        public short First;
        public byte FirstBits, Count;
        public sbyte Sign;
        /// <summary>The start of the last value that does not end, if another one ends.</summary>
        public byte Rest;
        /// <summary>256 * the state after the byte.</summary>
        public ushort State;
    }

    /// <summary>What the next bit is: the start of a value (0 for more bits, 1 for the end), the same within a value, a data bit, a sign.</summary>
    private const int StateStart = 0, StateFollow = 1, StateData = 2, StateSign = 3;

    private static readonly GolombByte[] s_golomb = MakeGolomb();

    private static GolombByte[] MakeGolomb()
    {
        var table = new GolombByte[1024];
        Span<short> values = stackalloc short[8];
        for (int i = 0; i < table.Length; i++)
        {
            ref var t = ref table[i];
            int state = i >> 8, value = state == StateStart ? 1 : 0, bits = value;
            values.Clear();
            t.Sign = 1;
            for (int shift = 7; shift >= 0; shift--)
            {
                int bit = i >> shift & 1, sign = 0;
                if (state == StateData)
                {
                    (value, state) = (value * 2 + bit, StateFollow);
                    bits++;
                    continue;
                }
                if (state == StateSign) sign = 1 - 2 * bit;
                else if (bit == 0 || state == StateFollow)
                {
                    state = bit == 0 ? StateData : StateSign;
                    continue;
                }
                if (t.Count > 0) values[t.Count & 7] = (short)(sign * (value - 1));
                else (t.Sign, t.First, t.FirstBits) = ((sbyte)sign, (short)(sign == 0 ? 0 : value), (byte)(sign == 0 ? 0 : bits));
                t.Count++;
                (value, bits, state) = (1, 1, StateStart);
            }
            if (t.Count == 0) (t.First, t.FirstBits) = ((short)value, (byte)bits);
            else if (state != StateStart) t.Rest = (byte)value;
            t.State = (ushort)(state << 8);
            t.Values = Vector128.Create<short>(values);
        }
        return table;
    }

    /// <summary>ff_dirac_golomb_read_16bit: the number of values, at most count.</summary>
    private static int ReadAll16(ReadOnlySpan<byte> src, int length, Span<byte> dst, int count)
    {
        var table = s_golomb;
        ushort value = 0;
        int n = 0, state = 0;
        // Like C at least one byte.
        length = Math.Max(length, 1);
        for (int i = 0; i < length; i++)
        {
            ref readonly var t = ref table[(state | src[i]) & 1023];
            value = (ushort)(value << t.FirstBits | (ushort)t.First);
            var d = dst.Slice(n * 2, 16);
            t.Values.AsByte().CopyTo(d);
            Put<short>(d, 0, (value - 1) * t.Sign);
            if (t.Count != 0) value = t.Rest;
            n += t.Count;
            state = t.State;
            if (n >= count) return count;
        }
        // C looks at the state after the next byte.
        state = table[(state | src[length]) & 1023].State >> 8;
        if (state != StateStart) Put<short>(dst, n++ * 2, 1 - (state != StateSign ? value << 1 | 1 : value));
        return n;
    }

    /// <summary>ff_dirac_golomb_read_32bit.</summary>
    private static int ReadAll32(ReadOnlySpan<byte> src, int length, Span<byte> dst, int count)
    {
        var table = s_golomb;
        uint value = 0;
        int n = 0, state = 0;
        length = Math.Max(length, 1);
        for (int i = 0; i < length; i++)
        {
            ref readonly var t = ref table[(state | src[i]) & 1023];
            value = value << t.FirstBits | (ushort)t.First;
            var d = dst.Slice(n * 4, 32);
            Store(d, 0, Vector256.WidenLower(t.Values.ToVector256()));
            Put<int>(d, 0, (int)(value - 1) * t.Sign);
            if (t.Count != 0) value = t.Rest;
            n += t.Count;
            state = t.State;
            if (n >= count) return count;
        }
        state = table[(state | src[length]) & 1023].State >> 8;
        if (state != StateStart) Put<int>(dst, n++ * 4, 1 - (int)(state != StateSign ? value << 1 | 1 : value));
        return n;
    }
}
