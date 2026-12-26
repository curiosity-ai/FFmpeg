// Port of libavcodec/rka.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessAudio;

/// <summary>RK Audio: long linear prediction with transmitted coefficients; everything is coded with adaptive models and a range coder.</summary>
internal sealed class RkaDecoder : Decoder
{
    /// <summary>Samples of the previous segment that stay in front of the new ones.</summary>
    private const int History = 2560;
    private const int BufferSize = 131072 + History, MaxOrder = 256, Shifts = 11;

    private readonly int _channels, _bits, _frameSamples, _lastSamples;
    private readonly bool _correlated;
    private readonly Channel[] _ch;
    private PtsCorrection _timestamps = new();

    // Models that both channels use
    private readonly AdaptiveModel _order = new(256), _coefficientBits = new(16);
    private readonly uint[] _signs = new uint[2 * (MaxOrder + 1)];

    /// <summary>The coefficients in the order of the samples, with zeros in front up to a multiple of the vector size.</summary>
    private readonly int[] _filter = new int[MaxOrder + 16];

    public RkaDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        ReadOnlySpan<byte> x = Par.ExtraData;
        if (x.Length < 16) throw SharpFFException.InvalidData("missing extradata");
        Par.BitsPerRawSample = _bits = x[13];
        Par.SampleFormat = _bits switch { 8 => SampleFormat.U8P, 16 => SampleFormat.S16P, _ => throw SharpFFException.InvalidData($"{_bits} bits per sample") };
        _channels = x[12];
        if (_channels is < 1 or > 2) throw SharpFFException.InvalidData($"{_channels} channels");
        Par.ChannelLayout = ChannelLayout.Unspecified(_channels);
        int align = _channels * (_bits >> 3);
        uint total = BinaryPrimitives.ReadUInt32LittleEndian(x[4..]) / (uint)align;
        _frameSamples = 131072 / align;
        _lastSamples = (int)(total % (uint)_frameSamples);
        _correlated = _channels == 2 && (x[15] & 1) != 0;

        int quantizer = x[14] & 0xf;
        bool variable = (x[15] & 4) != 0 && quantizer != 0;
        _ch = new Channel[_channels];
        for (int i = 0; i < _channels; i++)
            _ch[i] = new() { Quantizer = variable ? 2 : quantizer, Quality = variable ? Math.Min(quantizer, 8) : 0 };
    }

    protected override void ResetState() => _timestamps = new();

    protected override void Decode(Packet pkt)
    {
        if (pkt.Size == 0) return;
        var f = NewFrame();
        try
        {
            f.AllocAudio(Par.SampleFormat, Par.ChannelLayout, _frameSamples, Par.SampleRate);
            f.SampleCount = DecodeFrame(pkt.Data, f);
        }
        catch
        {
            Recycle(f);
            throw;
        }
        SetTiming(f, pkt);
        f.BestEffortTimestamp = _timestamps.Guess(f.Pts, f.PktDts);
        f.IsKey = true;
        Output(f);
    }

    /// <summary>Returns the number of samples. Segments of the channels alternate until the data ends.</summary>
    private int DecodeFrame(ReadOnlySpan<byte> data, Frame f)
    {
        var rc = new RangeDecoder(data);
        foreach (var c in _ch) c.Reset(Par.SampleRate);
        _order.Reset();
        _coefficientBits.Reset();
        Array.Fill(_signs, 1u);

        int n = 0;
        while (n < _frameSamples)
        {
            int count = 0;
            foreach (var c in _ch)
            {
                count = DecodeSegment(ref rc, c);
                if (count == 0) break;
                if (count < 0 || n + count > _frameSamples) throw SharpFFException.InvalidData("invalid segment");
            }
            if (count == 0) break;
            Store(f, n, count);
            n += count;
        }
        return n < _frameSamples && n > _lastSamples ? _lastSamples : n;
    }

    private void Store(Frame f, int start, int count)
    {
        ReadOnlySpan<int> a = _ch[0].Samples.AsSpan(History, count), b = _ch[^1].Samples.AsSpan(History, count);
        for (int ch = 0; ch < _channels; ch++)
        {
            var dst = f.AudioData(ch)[(start * (_bits >> 3))..];
            var s = ch == 0 ? a : b;
            if (_bits == 8)
                for (int i = 0; i < count; i++) dst[i] = (byte)((_correlated ? Middle(a[i], ch == 0 ? b[i] : -b[i]) : s[i]) + 0x7f);
            else
            {
                int i = 0;
                var low = Vector256.Create(0xffff);
                for (; i + 16 <= count; i += 16)
                {
                    Vector256<int> v = Vector256.Create(s.Slice(i, 8)), w = Vector256.Create(s.Slice(i + 8, 8));
                    if (_correlated) (v, w) = (Middle(a, b, i, ch), Middle(a, b, i + 8, ch));
                    Vector256.Narrow((v & low).AsUInt32(), (w & low).AsUInt32()).AsByte().CopyTo(dst.Slice(2 * i, 32));
                }
                for (; i < count; i++) BinaryPrimitives.WriteInt16LittleEndian(dst[(2 * i)..], (short)(_correlated ? Middle(a[i], ch == 0 ? b[i] : -b[i]) : s[i]));
            }
        }
    }

    private static int Middle(int a, int b) => a * 2 + b + 1 >> 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Middle(ReadOnlySpan<int> a, ReadOnlySpan<int> b, int i, int ch)
    {
        var d = Vector256.Create(b.Slice(i, 8));
        return Vector256.Create(a.Slice(i, 8)) * 2 + (ch == 0 ? d : -d) + Vector256<int>.One >> 1;
    }

    // ---------------------------------------------------------------- segments

    /// <summary>decode_ch_samples and decode_samples: a segment is one filter or is divided into two to four parts with their own.</summary>
    private int DecodeSegment(ref RangeDecoder rc, Channel c)
    {
        if (rc.AtEnd) return 0;
        c.Samples.AsSpan(c.LastCount, History).CopyTo(c.Samples);
        c.Deltas.AsSpan(c.LastCount, History).CopyTo(c.Deltas);

        int mode = (int)c.Division.Decode(ref rc, 5), size = c.SegmentSize, pos = History;
        if (mode == 5)
        {
            uint quarter = 0;
            if (!rc.Frequency((uint)c.SegmentSize >> 2, ref quarter)) throw SharpFFException.InvalidData("invalid segment size");
            rc.Update(quarter, 1);
            size = (int)quarter * 4;
            DecodePart(ref rc, c, ref pos, (uint)size);
        }
        else if (mode == 0) DecodePart(ref rc, c, ref pos, (uint)size);
        else
        {
            for (int half = 0; half < 2; half++)
            {
                if (half == 0 ? mode <= 2 : (mode & 1) != 0) DecodePart(ref rc, c, ref pos, (uint)size / 2);
                else
                {
                    DecodePart(ref rc, c, ref pos, (uint)size / 4);
                    DecodePart(ref rc, c, ref pos, (uint)size / 4);
                }
            }
        }
        return c.LastCount = size;
    }

    private static ReadOnlySpan<byte> LeastQuantizer => [3, 3, 2, 2, 1, 1, 1, 1];

    /// <summary>decode_filter: samples with the same coefficients. The precision of the residuals is adapted 2 to 16 times.</summary>
    private void DecodePart(ref RangeDecoder rc, Channel c, ref int pos, uint size)
    {
        int lowBits = c.Quantizer == 0 ? (int)(c.LowBits.Decode(ref rc, 15) & 31) : 0;
        int order = DecodeFilter(ref rc, c);
        if (size <= 1) return;
        uint step = size < 512 ? size / 2 : size >> 4;
        int last = 0;
        for (uint done = 0; done < size; done += step)
        {
            c.Shift = (int)(((uint)c.Shift + c.ShiftStep.Decode(ref rc, 10)) % Shifts);
            int n = (int)Math.Min(step, size - done);
            if (n > BufferSize - pos) throw SharpFFException.InvalidData("too many samples");
            c.Used = Math.Max(c.Used, pos + n);
            uint loudness = DecodeSamples(ref rc, c, pos, n, order, lowBits, ref last);
            pos += n;
            if (c.Quality == 0) continue;
            int bits = 32 - (int)uint.LeadingZeroCount((loudness << 6) / (uint)n);
            c.Quantizer = Math.Max(bits - (c.Quality + 7), LeastQuantizer[c.Quality - 1]);
        }
    }

    /// <summary>decode_filt_coeffs. Returns the number of coefficients, rounded up to whole vectors.</summary>
    private int DecodeFilter(ref RangeDecoder rc, Channel c)
    {
        int order = (int)_order.Decode(ref rc, 256);
        if (order == 0) return 0;
        uint bits = _coefficientBits.Decode(ref rc, 10);
        var filter = _filter.AsSpan();
        int width = Vector512.IsHardwareAccelerated ? 16 : 8, padded = (order + width - 1) / width * width;
        filter[..(padded - order)].Clear();
        for (int i = 0; i < order; i++)
        {
            if (i is 8 or 20 && bits > 0) bits--;
            if (bits > 10) throw SharpFFException.InvalidData("too many bits in filter");
            uint v = c.Coefficients[bits].Decode(ref rc, 31);
            if (v == 31)
            {
                rc.Frequency(65536, ref v);
                rc.Update(v, 1);
            }
            int coefficient = 0;
            if (v != 0)
            {
                uint low = 0;
                if (bits > 0)
                {
                    rc.Frequency(1u << (int)bits, ref low);
                    rc.Update(low, 1);
                }
                coefficient = (int)(low + 1 + (v - 1 << (int)bits));
                int negative = DecodeSign(ref rc, _signs.AsSpan(2 * i, 2));
                if (negative < 0) throw SharpFFException.InvalidData("coefficients are cut off");
                if (negative == 1) coefficient = -coefficient;
            }
            // the prediction counts the first ones twice
            filter[padded - 1 - i] = i < 15 ? coefficient * 2 : coefficient;
        }
        return padded;
    }

    private static int DecodeSign(ref RangeDecoder rc, Span<uint> counts)
    {
        if (counts[0] + counts[1] > 4096)
        {
            counts[0] = (counts[0] >> 1) + 1;
            counts[1] = (counts[1] >> 1) + 1;
        }
        int bit = rc.Bit(counts[0], counts[1]);
        if (bit >= 0) counts[bit]++;
        return bit;
    }

    /// <summary>The samples of a step: residual (in one of four models that the size of the last one selects) plus prediction. Returns the sum of the deltas.</summary>
    private uint DecodeSamples(ref RangeDecoder state, Channel c, int pos, int count, int order, int lowBits, ref int lastResidual)
    {
        var rc = state; // a copy whose address nobody takes stays in registers
        int shift = c.Shift, quantizer = c.Quantizer, last = lastResidual, limit = _bits == 16 ? short.MaxValue : sbyte.MaxValue;
        var models = c.Residuals.AsSpan(shift * 4, 4);
        ReadOnlySpan<int> filter = _filter.AsSpan(0, order);
        ReadOnlySpan<int> history = c.Deltas.AsSpan(pos - order, order + count);
        Span<int> deltas = c.Deltas.AsSpan(pos, count), samples = c.Samples.AsSpan(pos, count);
        int delta = c.Deltas[pos - 1], sample = c.Samples[pos - 1];
        uint loudness = 0;
        for (int i = 0; i < deltas.Length; i++)
        {
            int size = Math.Abs(last) >> shift;
            var model = models[size >= 15 ? 3 : size >= 7 ? 2 : size >= 4 ? 1 : 0];
            if (!DecodeResidual(ref rc, model, out int residual)) throw SharpFFException.InvalidData("samples are cut off");
            last = residual;

            int prediction = Predict(filter, history.Slice(i, filter.Length));
            if (quantizer == 0)
            {
                delta = lowBits == 0 ? prediction + residual : (residual + (prediction >> lowBits) << lowBits) + (delta & (1 << lowBits) - 1);
                sample += delta;
            }
            else
            {
                int v = Math.Min(Math.Max(prediction + sample + (residual << quantizer), ~limit), limit);
                delta = v - sample;
                sample = v;
                loudness += (uint)Math.Abs(delta);
            }
            deltas[i] = delta;
            samples[i] = sample;
        }
        lastResidual = last;
        state = rc;
        return loudness;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Predict(ReadOnlySpan<int> filter, ReadOnlySpan<int> history)
    {
        int sum = 32;
        if (Vector512.IsHardwareAccelerated)
        {
            var acc = Vector512<int>.Zero;
            for (; filter.Length >= 16 && history.Length >= 16; filter = filter[16..], history = history[16..])
                acc += Vector512.Create(filter) * Vector512.Create(history);
            sum += Vector512.Sum(acc);
        }
        else
        {
            var acc = Vector256<int>.Zero;
            for (; filter.Length >= 8 && history.Length >= 8; filter = filter[8..], history = history[8..])
                acc += Vector256.Create(filter) * Vector256.Create(history);
            sum += Vector256.Sum(acc);
        }
        return sum >> 6;
    }

    /// <summary>mdl64_decode: zero or not, sign, low bits, and the high bits in unary with an adaptive model per position.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool DecodeResidual(ref RangeDecoder rc, ResidualModel m, out int residual)
    {
        residual = 0;
        uint zero = m.Zero, other = m.NotZero;
        if (zero + other > 4000)
        {
            m.Zero = zero = (zero >> 1) + 1;
            m.NotZero = other = (other >> 1) + 1;
        }
        if (m.Positive + m.Negative > 4000)
        {
            m.Positive = (m.Positive >> 1) + 1;
            m.Negative = (m.Negative >> 1) + 1;
        }
        int bit = rc.Bit(zero, other);
        if (bit <= 0)
        {
            m.Zero = zero + 2;
            return bit == 0;
        }
        m.NotZero = other + 2;

        bit = rc.Bit(m.Positive, m.Negative);
        if (bit < 0) return false;
        int sign = -bit;
        if (bit == 0) m.Positive++;
        else m.Negative++;

        uint low = 0;
        if (m.Bits > 0)
        {
            rc.RawBits(m.Bits, ref low);
            rc.Update(low, 1);
        }

        var steps = m.Steps.AsSpan();
        int high = 0;
        for (; high < steps.Length; high++)
        {
            var (more, stop) = steps[high];
            if (more + stop > 2000) (more, stop) = ((ushort)((more >> 1) + 1), (ushort)((stop >> 1) + 1));
            bit = rc.Bit(more, stop);
            if (bit != 0)
            {
                steps[high] = (more, (ushort)(stop + 4));
                if (bit < 0) return false;
                break;
            }
            steps[high] = ((ushort)(more + 4), stop);
        }
        if (high == steps.Length)
        {
            var copy = rc;
            high = LongUnary(ref copy);
            rc = copy;
        }
        residual = (int)low + 1 + (high << m.Bits);
        residual = (residual ^ sign) - sign;
        return true;
    }

    private static int LongUnary(ref RangeDecoder rc)
    {
        uint high = 65, low = high;
        while (rc.EvenBit() == 0) high += 64;
        rc.Frequency(64, ref low);
        rc.Update(low, 1);
        return (int)(low + high);
    }

    // ---------------------------------------------------------------- models

    private sealed class Channel
    {
        public int Quantizer;
        /// <summary>Not 0: the quantizer follows the loudness.</summary>
        public int Quality;
        public int LastCount, SegmentSize, Shift, Used;

        public readonly AdaptiveModel ShiftStep = new(16), LowBits = new(32), Division = new(8);
        public readonly AdaptiveModel[] Coefficients = new AdaptiveModel[Shifts];
        /// <summary>[shift][size of the last residual].</summary>
        public readonly ResidualModel[] Residuals = new ResidualModel[Shifts * 4];
        public readonly int[] Samples = new int[BufferSize], Deltas = new int[BufferSize];

        public Channel()
        {
            for (int i = 0; i < Shifts; i++)
            {
                Coefficients[i] = new(32);
                for (int k = 0; k < 4; k++) Residuals[i * 4 + k] = new(i + k / 2);
            }
        }

        /// <summary>chctx_init.</summary>
        public void Reset(int sampleRate)
        {
            Samples.AsSpan(0, Used).Clear();
            Deltas.AsSpan(0, Used).Clear();
            SegmentSize = (int)(((long)sampleRate << 13) / 44100 & 0xFFFFFFFC);
            (Shift, Used) = (1, 0);
            foreach (var m in Coefficients) m.Reset();
            foreach (var m in Residuals) m.Reset();
            ShiftStep.Reset();
            LowBits.Reset();
            Division.Reset();
        }
    }

    private sealed class ResidualModel(int bits)
    {
        public readonly int Bits = bits;
        public uint Zero, NotZero, Positive, Negative;
        /// <summary>How often the unary code went on and stopped at each position.</summary>
        public readonly (ushort More, ushort Stop)[] Steps = new (ushort, ushort)[65];

        public void Reset()
        {
            Zero = Positive = Negative = 1;
            NotZero = (uint)Math.Min((1 << (Bits >> 1)) + 3, 20);
            Array.Fill(Steps, ((ushort)4, (ushort)1));
        }
    }

    /// <summary>Numbers below size with adaptive frequencies, summed up in a Fenwick tree. New numbers are escaped.</summary>
    private sealed class AdaptiveModel(int size)
    {
        private readonly ushort[] _sums = new ushort[size + 5], _seen = new ushort[size + 5];
        private int _last, _distinct;
        private short _limit;
        private ushort _total, _escape;

        public void Reset()
        {
            // the last number stays, but is read only after a new one was found
            _limit = 2000;
            _total = _escape = 0;
            _distinct = 0;
            Array.Clear(_sums);
            Array.Clear(_seen);
        }

        private void Add(int value, int difference)
        {
            _total += (ushort)difference;
            if (value <= 0) _sums[0] += (ushort)difference;
            else
                do
                {
                    _sums[value] += (ushort)difference;
                    value += value & -value;
                }
                while (value < size);
        }

        /// <summary>update_ch_subobj: halves all frequencies.</summary>
        private void Halve()
        {
            for (int i = size - 1; i >= 0; i--)
            {
                int frequency = _sums[i];
                if (i > 0)
                    for (int k = i - 1, end = i & i - 1; k != end; k &= k - 1) frequency -= _sums[k];
                Add(i, (frequency > 0 ? 1 : 0) - frequency >> 1);
            }
            if (_limit < 8000) _limit += 200;
            _escape = (ushort)(_escape + 1 >> 1);
        }

        /// <summary>amdl_decode_int. The number is at most <paramref name="max"/>.</summary>
        public uint Decode(ref RangeDecoder rc, uint max)
        {
            int limit = (int)Math.Min(max, (uint)size - 1);
            if (_total >= _limit) Halve();
            uint value;
            if (_escape != 0 && (_distinct == size || rc.Bit(_total, _escape) == 0))
            {
                if (_distinct <= 1) value = (uint)_last;
                else value = DecodeKnown(ref rc, limit);
                Add((int)value, 1);
                return value;
            }
            _escape++;
            uint position = (uint)limit;
            if (limit == size - 1) rc.Frequency((uint)(size - _distinct), ref position);
            else
            {
                uint free = 1;
                foreach (ushort seen in _seen.AsSpan(0, limit)) free += seen == 0 ? 1u : 0;
                rc.Frequency(free, ref position);
            }
            uint passed = 0;
            value = 0;
            for (; value < limit && passed < position; value++) passed += _seen[value] == 0 ? 1u : 0;
            if (_seen[value] != 0)
                do value++; while (value < size && _seen[value] != 0);
            rc.Update(passed, 1);
            _seen[value]++;
            _distinct++;
            Add((int)value, 1);
            _last = (int)value;
            return value;
        }

        private uint DecodeKnown(ref RangeDecoder rc, int limit)
        {
            uint frequency = _total;
            if (limit != size - 1)
            {
                frequency = _sums[0];
                for (int j = limit; j > 0; j &= j - 1) frequency += _sums[j];
            }
            rc.Frequency(frequency, ref frequency);
            uint value = 0, first = _sums[0];
            if (frequency >= first)
            {
                uint rest = frequency - first;
                for (int half = size >> 1; half != 0; half >>= 1)
                {
                    uint v = _sums[half + (int)value];
                    if (rest < v) continue;
                    value += (uint)half;
                    rest -= v;
                }
                frequency -= rest;
                value++;
            }
            else frequency = 0;
            int width = _sums[value];
            if (value > 0)
                for (uint k = value - 1; k != (value & value - 1); k &= k - 1) width -= _sums[k];
            rc.Update(frequency, (uint)width);
            return value;
        }
    }

    /// <summary>The range decoder. Low is kept as the encoder has it, so that carries are avoided the same way.</summary>
    [StructLayout(LayoutKind.Auto)]
    private ref struct RangeDecoder
    {
        private readonly ReadOnlySpan<byte> _data;
        private int _pos;
        private uint _low, _range, _value;

        public RangeDecoder(ReadOnlySpan<byte> data)
        {
            _data = data;
            _range = uint.MaxValue;
            if (data.Length >= 4) (_value, _pos) = (BinaryPrimitives.ReadUInt32BigEndian(data), 4);
            else _pos = data.Length;
        }

        public readonly bool AtEnd => _pos >= _data.Length;

        /// <summary>False if the data ends.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool Normalize()
        {
            while (true)
            {
                if ((_low ^ _low + _range) > 0xffffff)
                {
                    if (_range > 0xffff) return true;
                    _range = (ushort)-(int)_low;
                }
                if ((uint)_pos >= (uint)_data.Length) return false;
                _value = _value << 8 | _data[_pos++];
                _range <<= 8;
                _low <<= 8;
            }
        }

        /// <summary>A bit with the given frequencies of 0 and 1; -1 at the end of the data.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Bit(uint zeros, uint ones)
        {
            uint unit = _range / (zeros + ones), split = unit * zeros;
            if (_value - _low >= split)
            {
                _low += split;
                _range = unit * ones;
                return Normalize() ? 1 : -1;
            }
            _range = split;
            return Normalize() ? 0 : -1;
        }

        /// <summary>ac_dec_bit: a bit with equal probabilities.</summary>
        public int EvenBit()
        {
            _range >>= 1;
            int bit = _value - _low < _range ? 0 : 1;
            if (bit != 0) _low += _range;
            return Normalize() ? bit : -1;
        }

        /// <summary>ac_get_freq; without a result the position stays as it is.</summary>
        public bool Frequency(uint total, ref uint position)
        {
            if (total == 0) return false;
            _range /= total;
            if (_range == 0) return false;
            position = (_value - _low) / _range;
            return true;
        }

        /// <summary>Frequency(1 &lt;&lt; bits).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RawBits(int bits, ref uint position)
        {
            _range >>= bits;
            if (_range != 0) position = (_value - _low) / _range;
        }

        /// <summary>ac_update; the C code ignores that the data ends here.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Update(uint position, uint width)
        {
            _low += _range * position;
            _range *= width;
            Normalize();
        }
    }
}
