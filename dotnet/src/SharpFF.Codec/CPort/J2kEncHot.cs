// Port of the tier-1 coder of libavcodec/j2kenc.c and mqcenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.CPort;

internal partial class J2kEnc
{
    // The flags of a sample as in jpeg2000.h: which neighbours are significant and their signs, and its own state
    private const int North = 0x0001, East = 0x0002, West = 0x0004, South = 0x0008, NorthEast = 0x0010, NorthWest = 0x0020, SouthEast = 0x0040, SouthWest = 0x0080;
    private const int Neighbours = 0xff, NegativeNorth = 0x0100, NegativeSouth = 0x0200, NegativeWest = 0x0400, NegativeEast = 0x0800;
    private const int Visited = 0x1000, Significant = 0x2000, Refined = 0x4000, Negative = 0x8000;
    private const ulong Each = 0x0001000100010001;
    private const int FractionBits = 6, Uniform = 17, RunLength = 18;

    // Columns one after the other, so that the four samples of a stripe are next to each other. A border of one sample, and three more
    // at the end because the flags of a stripe are read at once also where it has only one row
    private const int Border = 2 + 3;
    private byte[] _flags = [];
    private int[] _values = [];

    /// <summary>For each state of a context: the probability, the next state after the more and after the less probable symbol.</summary>
    private static readonly uint[] s_states = MakeStates();

    private static uint[] MakeStates()
    {
        var t = new uint[256];
        for (int i = 0; i < 94; i++) t[i] = ff_mqc_qe[i] | (uint)ff_mqc_nmps[i] << 16 | (uint)ff_mqc_nlps[i] << 24;
        return t;
    }

    /// <summary>The arithmetic coder; MqcState as a value for the time of a pass.</summary>
    private ref struct Coder
    {
        private uint _a, _c;
        private int _count, _at;
        private readonly Span<byte> _out, _contexts;
        private readonly ReadOnlySpan<uint> _states;

        public Coder(MqcState s)
        {
            (_a, _c, _count, _at) = (s.a, s.c, (int)s.ct, s.bp.O);
            _out = s.bp.A;
            _contexts = s.cx_states.Bytes(19);
            _states = s_states.AsSpan(0, 256);
        }

        public readonly void Store(MqcState s) => (s.a, s.c, s.ct, s.bp.O) = (_a, _c, (uint)_count, _at);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Encode(int context, int bit)
        {
            ref byte state = ref _contexts[context];
            uint entry = _states[state], qe = entry & 0xffff, a = _a - qe;
            if ((state & 1) == bit)
            {
                if ((a & 0x8000) != 0)
                {
                    _a = a;
                    _c += qe;
                    return;
                }
                if (a < qe) a = qe;
                else _c += qe;
                state = (byte)(entry >> 16);
            }
            else
            {
                if (a < qe) _c += qe;
                else a = qe;
                state = (byte)(entry >> 24);
            }
            // Shift until bit 15 is set
            int shift = BitOperations.LeadingZeroCount(a) - 16;
            _a = a << shift;
            if (shift < _count)
            {
                _c <<= shift;
                _count -= shift;
            }
            else Shift(shift);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void Shift(int n)
        {
            while (n >= _count)
            {
                _c <<= _count;
                n -= _count;
                PutByte();
            }
            _c <<= n;
            _count -= n;
        }

        /// <summary>byteout: a byte after 0xff has only 7 bits, and a carry goes to the byte before.</summary>
        private void PutByte()
        {
            if (_out[_at] != 0xff && (_c & 0x8000000) != 0)
            {
                _out[_at]++;
                _c &= 0x7ffffff;
            }
            if (_out[_at] == 0xff)
            {
                _out[++_at] = (byte)(_c >> 20);
                _c &= 0xfffff;
                _count = 7;
            }
            else
            {
                _out[++_at] = (byte)(_c >> 19);
                _c &= 0x7ffff;
                _count = 8;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Flag(ReadOnlySpan<byte> flags, int i) => BinaryPrimitives.ReadUInt16LittleEndian(flags.Slice(2 * i, 2));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add(Span<byte> flags, int i, int bits)
    {
        var s = flags.Slice(2 * i, 2);
        BinaryPrimitives.WriteUInt16LittleEndian(s, (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(s) | bits));
    }

    /// <summary>Codes the sign of a sample that becomes significant and tells its neighbours. Returns the gain of precision.</summary>
    private int PutSign(ref Coder mq, Span<byte> flags, int i, int step, int value, int plane)
    {
        int flag = Flag(flags, i), index = (flag & 15) * 16 + (flag >> 8 & 15), sign = flag >> 15;
        mq.Encode(ff_jpeg2000_sgnctxno_lut[index], sign ^ ff_jpeg2000_xorbit_lut[index]);
        Add(flags, i, Significant);
        // For the neighbour in the east this sample is in the west
        Add(flags, i + step - 1, SouthWest);
        Add(flags, i + step, sign != 0 ? West | NegativeWest : West);
        Add(flags, i + step + 1, NorthWest);
        Add(flags, i - 1, sign != 0 ? South | NegativeSouth : South);
        Add(flags, i + 1, sign != 0 ? North | NegativeNorth : North);
        Add(flags, i - step - 1, SouthEast);
        Add(flags, i - step, sign != 0 ? East | NegativeEast : East);
        Add(flags, i - step + 1, NorthEast);
        return plane > 0 ? lut_nmsedec_sig[value >> plane & 127] : lut_nmsedec_sig0[value & 127];
    }

    /// <summary>Samples that have significant neighbours but are not significant yet.</summary>
    private int SignificancePass(ref Coder mq, int width, int height, int band, int plane)
    {
        Span<byte> flags = _flags;
        ReadOnlySpan<int> values = _values;
        ReadOnlySpan<byte> contexts = ff_jpeg2000_sigctxno_lut.Bytes(1024);
        int step = height + Border, gain = 0;
        for (int y0 = 0; y0 < height; y0 += 4)
        {
            int n = Math.Min(4, height - y0);
            for (int x = 0, at = step + y0 + 1; x < width; x++, at += step)
            {
                if ((BinaryPrimitives.ReadUInt64LittleEndian(flags.Slice(2 * at, 8)) & Each * Neighbours) == 0) continue;
                for (int i = at; i < at + n; i++)
                {
                    int flag = Flag(flags, i);
                    if ((flag & Significant) != 0 || (flag & Neighbours) == 0) continue;
                    int value = values[i], bit = value >> plane + FractionBits & 1;
                    mq.Encode(contexts[(flag & Neighbours) * 4 + band], bit);
                    if (bit != 0) gain += PutSign(ref mq, flags, i, step, value, plane);
                    Add(flags, i, Visited);
                }
            }
        }
        return gain;
    }

    /// <summary>One more bit of the samples that were significant before this plane.</summary>
    private int RefinementPass(ref Coder mq, int width, int height, int plane)
    {
        Span<byte> flags = _flags;
        ReadOnlySpan<int> values = _values;
        ReadOnlySpan<int> gains = Table(plane > 0 ? lut_nmsedec_ref : lut_nmsedec_ref0, stackalloc int[128]);
        int step = height + Border, gain = 0;
        for (int y0 = 0; y0 < height; y0 += 4)
        {
            int n = Math.Min(4, height - y0);
            for (int x = 0, at = step + y0 + 1; x < width; x++, at += step)
            {
                ulong four = BinaryPrimitives.ReadUInt64LittleEndian(flags.Slice(2 * at, 8));
                if ((four & Each * Significant) == 0) continue;
                // Nothing in this pass changes what is tested
                for (int i = at; i < at + n; i++, four >>= 16)
                {
                    int flag = (int)four;
                    if ((flag & (Significant | Visited)) != Significant) continue;
                    int value = values[i];
                    gain += gains[value >> plane & 127];
                    mq.Encode((flag & Refined) != 0 ? 16 : (flag & Neighbours) != 0 ? 15 : 14, value >> plane + FractionBits & 1);
                    Add(flags, i, Refined);
                }
            }
        }
        return gain;
    }

    private static ReadOnlySpan<int> Table(PS32 from, Span<int> to)
    {
        for (int i = 0; i < to.Length; i++) to[i] = from[i];
        return to;
    }

    /// <summary>All samples that the other two passes left out.</summary>
    private int CleanupPass(ref Coder mq, int width, int height, int band, int plane)
    {
        Span<byte> flags = _flags;
        ReadOnlySpan<int> values = _values;
        ReadOnlySpan<byte> contexts = ff_jpeg2000_sigctxno_lut.Bytes(1024);
        int step = height + Border, gain = 0, mask = 1 << plane + FractionBits;
        for (int y0 = 0; y0 < height; y0 += 4)
        {
            int n = Math.Min(4, height - y0);
            for (int x = 0, at = step + y0 + 1; x < width; x++, at += step)
            {
                var place = flags.Slice(2 * at, 8);
                ulong four = BinaryPrimitives.ReadUInt64LittleEndian(place);
                int i = at, end = at + n;
                bool known = false;
                if (n == 4 && (four & Each * (Neighbours | Visited | Significant)) == 0)
                {
                    // Nothing near: the number of samples before the first significant one
                    var v = values.Slice(at, 4);
                    int run = (v[0] & mask) != 0 ? 0 : (v[1] & mask) != 0 ? 1 : (v[2] & mask) != 0 ? 2 : (v[3] & mask) != 0 ? 3 : 4;
                    mq.Encode(RunLength, run != 4 ? 1 : 0);
                    if (run == 4) continue;
                    mq.Encode(Uniform, run >> 1);
                    mq.Encode(Uniform, run & 1);
                    i += run;
                    known = true;
                }
                else if ((four & Each * (Visited | Significant)) == Each * Significant)
                    continue; // nothing to do and no flag to reset
                for (; i < end; i++, known = false)
                {
                    int flag = Flag(flags, i);
                    if ((flag & (Significant | Visited)) != 0) continue;
                    int value = values[i], bit = value >> plane + FractionBits & 1;
                    if (!known) mq.Encode(contexts[(flag & Neighbours) * 4 + band], bit);
                    if (bit != 0) gain += PutSign(ref mq, flags, i, step, value, plane);
                }
                BinaryPrimitives.WriteUInt64LittleEndian(place, BinaryPrimitives.ReadUInt64LittleEndian(place) & ~(Each * Visited));
            }
        }
        return gain;
    }

    public void encode_cblk(Jpeg2000EncoderContext s, Jpeg2000T1Context t1, Jpeg2000Cblk cblk, Jpeg2000Tile tile, int width, int height, int bandpos, int lev)
    {
        int max = LoadBlock(t1, width, height);
        cblk.nonzerobits = max == 0 ? (byte)0 : (byte)(BitOperations.Log2((uint)max) + 1 - FractionBits);
        int plane = cblk.nonzerobits - 1, pass = 0;
        cblk.data.V = 0;
        ff_mqc_initenc(t1.mqc, cblk.data + 1);

        long distortion = 0;
        for (int kind = 2; plane >= 0; pass++)
        {
            var mq = new Coder(t1.mqc);
            int gain = kind == 0 ? SignificancePass(ref mq, width, height, bandpos, plane) : kind == 1 ? RefinementPass(ref mq, width, height, plane)
                : CleanupPass(ref mq, width, height, bandpos, plane);
            mq.Store(t1.mqc);
            distortion += (long)gain << 2 * plane;
            cblk.passes[pass].disto = distortion;
            Flush(t1.mqc, cblk.passes[pass]);
            if (++kind == 3)
            {
                kind = 0;
                plane--;
            }
        }
        cblk.npasses = cblk.ninclpasses = (byte)pass;
    }

    private void Flush(MqcState mqc, Jpeg2000Pass pass)
    {
        int length = ff_mqc_flush_to(mqc, pass.flushed, ref pass.flushed_len);
        pass.rate = (ushort)(length - pass.flushed_len);
    }

    /// <summary>Splits the coefficients into magnitude and sign. Returns the largest magnitude.</summary>
    private int LoadBlock(Jpeg2000T1Context t1, int width, int height)
    {
        int step = height + Border, size = step * (width + 2);
        if (_values.Length < size) (_values, _flags) = (new int[size], new byte[2 * size]);
        _flags.AsSpan(0, 2 * size).Clear();
        Span<int> values = _values;
        Span<byte> flags = _flags;
        int all = 0;
        for (int y = 0; y < height; y++)
        {
            var row = t1.data.A.AsSpan(t1.data.O + 4 * y * t1.stride, 4 * width);
            int i = step + y + 1;
            for (; row.Length >= 4; row = row[4..], i += step)
            {
                int v = BinaryPrimitives.ReadInt32LittleEndian(row), sign = v >> 31;
                v = (v ^ sign) - sign;
                values[i] = v;
                all |= v;
                flags[2 * i + 1] = (byte)(sign & Negative >> 8);
            }
        }
        return all;
    }
}
