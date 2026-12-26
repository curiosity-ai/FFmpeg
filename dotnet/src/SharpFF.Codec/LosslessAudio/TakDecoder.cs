// Port of libavcodec/takdec.c and takdsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessAudio;

/// <summary>Tom's lossless Audio Kompressor: linear prediction with up to 256 coefficients in up to 8 parts of a frame.</summary>
internal sealed class TakDecoder : Decoder
{
    private const int MaxOrder = 256, MaxFrame = 16384;

    private readonly TakFrameHeader _header = new();
    /// <summary>Samples per coding mode of the residuals, and the unit of the lengths of subframes.</summary>
    private int _modeLength, _subframeUnit, _samples, _bits;
    private int _parametersRate;

    private int[][] _decoded = [];
    private readonly int[] _predictorMode = new int[16], _sampleShift = new int[16];
    private readonly sbyte[] _codingModes = new sbyte[128];

    private readonly int[] _lattice = new int[MaxOrder];
    private readonly short[] _predictors = new short[MaxOrder];
    /// <summary>Scaled samples of a subframe behind room for the longest filter.</summary>
    private readonly short[] _history = new short[Predictor.MaxLength + MaxFrame];
    private PtsCorrection _timestamps = new();

    public TakDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        SetSampleRate();
        SetFormat(Par.BitsPerCodedSample);
    }

    private void SetSampleRate()
    {
        _parametersRate = Par.SampleRate;
        int unit = MathUtil.Align((int)(_parametersRate + 511L >> 9), 4);
        _modeLength = unit << (_parametersRate < 11025 ? 3 : _parametersRate < 22050 ? 2 : _parametersRate < 44100 ? 1 : 0);
        _subframeUnit = unit << 1;
    }

    private void SetFormat(int bits)
    {
        Par.BitsPerRawSample = _bits = bits;
        Par.SampleFormat = bits switch
        {
            8 => SampleFormat.U8P, 16 => SampleFormat.S16P, 24 => SampleFormat.S32P,
            _ => throw SharpFFException.InvalidData($"invalid/unsupported bits per sample: {bits}"),
        };
    }

    protected override void ResetState() => _timestamps = new();

    protected override void Decode(Packet pkt)
    {
        if (pkt.Size == 0) return;
        if (pkt.Size < 8) throw SharpFFException.InvalidData("packet too short");
        var br = new BitReaderLE(pkt.Data);
        if (_header.Read(ref br) is { } error) throw SharpFFException.InvalidData(error);
        int headerSize = br.Position / 8;
        CheckCrc(pkt.Data[..headerSize]);
        if (_header.Codec is not (TakFrameHeader.MonoStereo or TakFrameHeader.MultiChannel)) throw SharpFFException.NotSupported($"TAK codec type {_header.Codec}");
        if (_header.DataType != 0) throw SharpFFException.InvalidData($"unsupported data type: {_header.DataType}");
        if (_header.DeclaredChannels > (_header.Codec == TakFrameHeader.MonoStereo ? 2 : 6)) throw SharpFFException.InvalidData($"invalid number of channels: {_header.DeclaredChannels}");
        if (_header.FrameSamples <= 0) throw SharpFFException.InvalidData("unsupported/invalid number of samples");

        SetFormat(_header.BitsPerSample);
        if (_header.SampleRate != Par.SampleRate) Par.SampleRate = _header.SampleRate;
        if (_parametersRate != Par.SampleRate) SetSampleRate();
        int channels = _header.Channels;
        Par.ChannelLayout = _header.ChannelMask != 0 ? ChannelLayout.FromMask(_header.ChannelMask) : ChannelLayout.Unspecified(channels);
        _samples = _header.Samples;
        if (_decoded.Length < channels)
        {
            int old = _decoded.Length;
            Array.Resize(ref _decoded, channels);
            for (int i = old; i < channels; i++) _decoded[i] = new int[MaxFrame];
        }

        ReadFrame(ref br, channels);

        br.AlignToByte();
        br.Skip(24);
        CheckCrc(pkt.Data[headerSize..Math.Clamp(br.Position / 8, headerSize, pkt.Size)]);

        var f = NewFrame();
        f.AllocAudio(Par.SampleFormat, Par.ChannelLayout, _samples, Par.SampleRate);
        for (int ch = 0; ch < channels; ch++) Store(_decoded[ch].AsSpan(0, _samples), f.AudioData(ch));
        SetTiming(f, pkt);
        f.BestEffortTimestamp = _timestamps.Guess(f.Pts, f.PktDts);
        f.IsKey = true;
        Output(f);
    }

    private void CheckCrc(ReadOnlySpan<byte> data)
    {
        if ((Detect & (ErrorDetection.CrcCheck | ErrorDetection.Compliant)) == 0 || TakFrameHeader.CheckCrc(data)) return;
        Log.Error("CRC error");
        if (Explode) throw SharpFFException.InvalidData("CRC error");
    }

    private void Store(ReadOnlySpan<int> s, Span<byte> dst)
    {
        int i = 0;
        if (_bits == 8)
        {
            for (; i < s.Length; i++) dst[i] = (byte)(s[i] + 0x80);
            return;
        }
        if (_bits == 24)
        {
            for (; i + 8 <= s.Length; i += 8) (Vector256.Create(s.Slice(i, 8)) << 8).AsByte().CopyTo(dst.Slice(4 * i, 32));
            for (; i < s.Length; i++) BinaryPrimitives.WriteInt32LittleEndian(dst[(4 * i)..], s[i] << 8);
            return;
        }
        for (; i + 16 <= s.Length; i += 16) Narrow(Vector256.Create(s.Slice(i, 8)), Vector256.Create(s.Slice(i + 8, 8))).AsByte().CopyTo(dst.Slice(2 * i, 32));
        for (; i < s.Length; i++) BinaryPrimitives.WriteInt16LittleEndian(dst[(2 * i)..], (short)s[i]);
    }

    /// <summary>The low halves.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Narrow(Vector256<int> a, Vector256<int> b)
    {
        var mask = Vector256.Create(0xffff);
        return Vector256.Narrow((a & mask).AsUInt32(), (b & mask).AsUInt32()).AsInt16();
    }

    // ---------------------------------------------------------------- frame

    private void ReadFrame(ref BitReaderLE br, int channels)
    {
        if (_samples < 16)
        {
            for (int ch = 0; ch < channels; ch++)
                foreach (ref int v in _decoded[ch].AsSpan(0, _samples)) v = br.ReadSigned(_bits);
            return;
        }
        if (_header.Codec == TakFrameHeader.MonoStereo)
        {
            for (int ch = 0; ch < channels; ch++) ReadChannel(ref br, ch);
            if (channels == 2)
            {
                if (br.ReadBit()) br.Skip(6);
                Decorrelate(ref br, (int)br.Read(3), 0, 1);
            }
        }
        else ReadMultiChannel(ref br, channels);

        for (int ch = 0; ch < channels; ch++)
        {
            var decoded = _decoded[ch].AsSpan(0, _samples);
            Integrate(decoded, _predictorMode[ch]);
            if (_sampleShift[ch] > 0) ShiftLeft(decoded, _sampleShift[ch]);
        }
    }

    private static void ShiftLeft(Span<int> s, int shift)
    {
        foreach (ref int v in s) v <<= shift;
    }

    private static ReadOnlySpan<byte> PairModes => [1, 3, 4, 6];

    /// <summary>Each channel comes alone or is predicted from another one, which comes just before it or was decoded earlier.</summary>
    private void ReadMultiChannel(ref BitReaderLE br, int channels)
    {
        if (!br.ReadBit())
        {
            for (int ch = 0; ch < channels; ch++) ReadChannel(ref br, ch);
            return;
        }
        int count = (int)br.Read(4) + 1, seen = 0;
        if (count > channels) throw SharpFFException.InvalidData("too many channels");
        Span<(int Channel, int Other, int Mode)> order = stackalloc (int, int, int)[6];
        order = order[..count];
        foreach (ref var c in order)
        {
            int channel = (int)br.Read(4), other = -1, mode = 0;
            if (channel >= channels || (seen >> channel & 1) != 0) throw SharpFFException.InvalidData("invalid channel");
            if (br.ReadBit())
            {
                mode = PairModes[(int)br.Read(2)];
                other = (int)br.Read(4);
                if (other >= channels) throw SharpFFException.InvalidData($"invalid channel 2 ({other}) for {channels} channel(s)");
                bool known = (seen >> other & 1) != 0;
                if (mode == PairModes[1] ? known || other == channel : !known) throw SharpFFException.InvalidData("invalid channel 2");
                seen |= 1 << other;
            }
            c = (channel, other, mode);
            seen |= 1 << channel;
        }
        if (seen != (1 << channels) - 1) throw SharpFFException.NotSupported("Channel list not covering all channels");

        foreach (var (channel, other, mode) in order)
        {
            if (mode == PairModes[1]) ReadChannel(ref br, other);
            ReadChannel(ref br, channel);
            if (other >= 0) Decorrelate(ref br, mode, other, channel);
        }
    }

    private static int ReadShift(ref BitReaderLE br) => br.ReadBit() ? (int)br.Read(4) + 1 : 0;

    private void ReadChannel(ref BitReaderLE br, int ch)
    {
        var decoded = _decoded[ch].AsSpan(0, _samples);
        _sampleShift[ch] = ReadShift(ref br);
        if (_sampleShift[ch] >= _bits) throw SharpFFException.InvalidData("invalid shift");
        decoded[0] = br.ReadSigned(_bits - _sampleShift[ch]);
        _predictorMode[ch] = (int)br.Read(2);

        int count = (int)br.Read(3) + 1, left = _samples - 1, end = 0;
        Span<int> lengths = stackalloc int[8];
        if (count > 1)
        {
            if (br.BitsLeft < (count - 1) * 6) throw SharpFFException.InvalidData("subframes are cut off");
            for (int i = 0; i < count - 1; i++)
            {
                int v = (int)br.Read(6);
                lengths[i] = (short)((v - end) * _subframeUnit);
                if (lengths[i] <= 0) throw SharpFFException.InvalidData("invalid subframe length");
                left -= lengths[i];
                end = v;
            }
            if (left <= 0) throw SharpFFException.InvalidData("invalid subframe length");
        }
        lengths[count - 1] = left;

        int pos = 1, before = 0;
        foreach (int length in lengths[..count])
        {
            ReadSubframe(ref br, decoded[..(pos + length)], pos, before);
            pos += length;
            before = length;
        }
    }

    // ---------------------------------------------------------------- prediction

    private static ReadOnlySpan<ushort> Orders => [4, 8, 12, 16, 24, 32, 48, 64, 80, 96, 128, 160, 192, 224, 256, 0];

    /// <summary>Decodes from start to the end of the buffer. The filter starts with the samples of the subframe before or with some that are coded without it.</summary>
    private void ReadSubframe(ref BitReaderLE br, Span<int> decoded, int start, int before)
    {
        if (!br.ReadBit())
        {
            ReadResiduals(ref br, decoded[start..]);
            return;
        }
        int order = Orders[(int)br.Read(4)];
        if (before > 0 && br.ReadBit())
        {
            if (order > before) throw SharpFFException.InvalidData("filter too long");
            decoded = decoded[(start - order)..];
        }
        else
        {
            decoded = decoded[start..];
            if (order > decoded.Length) throw SharpFFException.InvalidData("filter too long");
            int mode = (int)br.Read(2);
            if (mode > 2) throw SharpFFException.InvalidData("invalid mode");
            ReadResiduals(ref br, decoded[..order]);
            Integrate(decoded[..order], mode);
        }

        int shift = ReadShift(ref br), size = (br.ReadBit() ? 1 : 0) + 6, precision = 10;
        if (br.ReadBit())
        {
            precision -= (int)br.Read(3) + 1;
            if (precision < 3) throw SharpFFException.InvalidData("invalid precision");
        }
        if (br.BitsLeft < 2 * 10 + 2 * size) throw SharpFFException.InvalidData("filter is cut off");
        ReadPredictors(ref br, order, size);
        MakeLattice(order);

        // Coefficients in the order of the samples; zeros in front fill up whole vectors
        Span<short> filter = stackalloc short[Predictor.MaxLength];
        filter.Clear();
        int down = 15 - precision, round = 1 << down - 1;
        for (int i = 0; i < order; i++) filter[^(i + 1)] = (short)-(_lattice[i] + round >> down);

        ReadResiduals(ref br, decoded[order..]);
        Predictor.Run(_history, filter[^Predictor.Length(order)..], decoded, order, precision, shift);
    }

    private void ReadPredictors(ref BitReaderLE br, int order, int size)
    {
        var p = _predictors.AsSpan();
        p[0] = (short)br.ReadSigned(10);
        p[1] = (short)br.ReadSigned(10);
        p[2] = (short)(br.ReadSigned(size) << 10 - size);
        p[3] = (short)(br.ReadSigned(size) << 10 - size);
        if (order <= 4) return;
        int most = size - (br.ReadBit() ? 1 : 0), bits = 0;
        for (int i = 4; i < order; i++)
        {
            if ((i & 3) == 0) bits = most - (int)br.Read(2);
            p[i] = (short)(br.ReadSigned(bits) << 10 - size);
        }
    }

    /// <summary>Reflection coefficients to filter coefficients.</summary>
    private void MakeLattice(int order)
    {
        var t = _lattice.AsSpan();
        t[0] = _predictors[0] * 64;
        var reverse = Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0);
        for (int i = 1; i < order; i++)
        {
            int k = _predictors[i], low = 0, high = i - 1;
            for (; high - low >= 15; low += 8, high -= 8)
            {
                Span<int> l = t.Slice(low, 8), h = t.Slice(high - 7, 8);
                Vector256<int> a = Vector256.Create((ReadOnlySpan<int>)l), b = Vector256.Create((ReadOnlySpan<int>)h);
                (a + (Vector256.Shuffle(b, reverse) * k + Vector256.Create(256) >> 9)).CopyTo(l);
                (b + (Vector256.Shuffle(a, reverse) * k + Vector256.Create(256) >> 9)).CopyTo(h);
            }
            for (; low <= high; low++, high--)
            {
                int a = t[low], b = t[high];
                t[high] = b + (k * a + 256 >> 9);
                t[low] = a + (k * b + 256 >> 9);
            }
            t[i] = k * 64;
        }
    }

    /// <summary>
    /// The recursive filter. The two newest samples are multiplied separately, the eight before them are kept in a register, so that
    /// no vector load has to wait for samples that were written just before it.
    /// </summary>
    private static class Predictor
    {
        private const int Near = 10;
        /// <summary>Largest value of Length.</summary>
        public const int MaxLength = Near + MaxOrder;

        /// <summary>Length of a filter with zeros in front.</summary>
        public static int Length(int order) => Near + (Math.Max(order - Near, 0) + 15 & ~15);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Run(short[] history, ReadOnlySpan<short> filter, Span<int> decoded, int order, int precision, int shift)
        {
            // history[i + filter.Length] belongs to decoded[order + i]
            for (int i = 1; i <= filter.Length; i++) history[filter.Length - i] = i <= order ? (short)(decoded[order - i] >> shift) : (short)0;
            decoded = decoded[order..];
            int far = filter.Length - Near;
            ReadOnlySpan<short> farFilter = filter[..far];
            var nearFilter = Vector128.Create(filter.Slice(far, 8));
            var recent = Vector128.Create(new ReadOnlySpan<short>(history, far, 8));
            int f1 = filter[^2], f0 = filter[^1], h1 = history[filter.Length - 2], h0 = history[filter.Length - 1], round = 1 << precision - 1;
            var past = history.AsSpan(0, far + decoded.Length);
            var next = history.AsSpan(filter.Length, decoded.Length);
            for (int i = 0; i < next.Length; i++)
            {
                var sum = Vector256<int>.Zero;
                var h = past.Slice(i, farFilter.Length);
                var f = farFilter;
                for (; f.Length >= 16 && h.Length >= 16; f = f[16..], h = h[16..])
                    sum += Simd.MulAddPairs(Vector256.Create((ReadOnlySpan<short>)h), Vector256.Create(f));
                var near = Simd.MulAddPairs(recent, nearFilter) + sum.GetLower() + sum.GetUpper();
                int v = Vector128.Sum(near) + round + h1 * f1 + h0 * f0;
                recent = Vector128.Shuffle(recent, Vector128.Create(1, 2, 3, 4, 5, 6, 7, 0)).WithElement(7, (short)h1);
                v = (Math.Min(Math.Max(v >> precision, -8192), 8191) << shift) - decoded[i];
                decoded[i] = v;
                (h1, h0) = (h0, (short)(v >> shift));
                next[i] = (short)h0;
            }
        }
    }

    /// <summary>decode_lpc: undoes one, two or three differentiations.</summary>
    private static void Integrate(Span<int> s, int mode)
    {
        if (s.Length < 2 || mode == 0) return;
        int sum = s[0], slope = 0, curve = 0;
        s = s[1..];
        if (mode == 1)
            foreach (ref int v in s) v = sum += v;
        else if (mode == 2)
            foreach (ref int v in s) v = sum += slope += v;
        else
        {
            s[0] = sum += slope = s[0];
            foreach (ref int v in s[1..]) v = sum += slope += curve += v;
        }
    }

    // ---------------------------------------------------------------- residuals

    /// <summary>[mode - 1]: bits of the first part, first value with an extra bit, unit of the unary part, first value with it, start of the longest codes.</summary>
    private static ReadOnlySpan<int> Codes => [
        1, 1, 1, 3, 8, 2, 3, 1, 7, 6, 3, 5, 2, 14, 13, 3, 3, 3, 13, 24,
        4, 11, 4, 28, 25, 4, 6, 6, 26, 48, 5, 22, 8, 56, 50, 5, 12, 12, 52, 96,
        6, 44, 16, 112, 100, 6, 24, 24, 104, 192, 7, 88, 32, 224, 200, 7, 48, 48, 208, 384,
        8, 176, 64, 448, 400, 8, 96, 96, 416, 768, 9, 352, 128, 896, 800, 9, 192, 192, 832, 1536,
        10, 704, 256, 1792, 1600, 10, 384, 384, 1664, 3072, 11, 1408, 512, 3584, 3200, 11, 768, 768, 3328, 6144,
        12, 2816, 1024, 7168, 6400, 12, 1536, 1536, 6656, 12288, 13, 5632, 2048, 14336, 12800, 13, 3072, 3072, 13312, 24576,
        14, 11264, 4096, 28672, 25600, 14, 6144, 6144, 26624, 49152, 15, 22528, 8192, 57344, 51200, 15, 12288, 12288, 53248, 98304,
        16, 45056, 16384, 114688, 102400, 16, 24576, 24576, 106496, 196608, 17, 90112, 32768, 229376, 204800, 17, 49152, 49152, 212992, 393216,
        18, 180224, 65536, 458752, 409600, 18, 98304, 98304, 425984, 786432, 19, 360448, 131072, 917504, 819200, 19, 196608, 196608, 851968, 1572864,
        20, 720896, 262144, 1835008, 1638400, 20, 393216, 393216, 1703936, 3145728, 21, 1441792, 524288, 3670016, 3276800, 21, 786432, 786432, 3407872, 6291456,
        22, 2883584, 1048576, 7340032, 6553600, 22, 1572864, 1572864, 6815744, 12582912, 23, 5767168, 2097152, 14680064, 13107200, 23, 3145728, 3145728, 13631488, 25165824,
        24, 11534336, 4194304, 29360128, 26214400, 24, 6291456, 6291456, 27262976, 50331648, 25, 23068672, 8388608, 58720256, 52428800, 25, 12582912, 12582912, 54525952, 100663296,
        26, 46137344, 16777216, 117440512, 104857600, 26, 25165824, 25165824, 109051904, 201326592,
    ];

    /// <summary>decode_residues: one mode for all or one for each piece, which follow each other closely.</summary>
    private void ReadResiduals(ref BitReaderLE br, Span<int> decoded)
    {
        if (!br.ReadBit())
        {
            ReadSegment(ref br, (int)br.Read(6), decoded);
            return;
        }
        int count = decoded.Length / _modeLength, last = decoded.Length - count * _modeLength;
        if (last < _modeLength / 2) last += _modeLength;
        else count++;
        if (count is <= 1 or > 128) throw SharpFFException.InvalidData("invalid number of modes");

        var modes = _codingModes.AsSpan(0, count);
        int mode = (int)br.Read(6);
        modes[0] = (sbyte)mode;
        for (int i = 1; i < modes.Length; i++)
        {
            int step = 0;
            while (step < 6 && !br.ReadBit()) step++;
            if (step == 6) mode = (int)br.Read(6);
            else if (step >= 3) mode += br.ReadBit() ? 1 - step : step - 1;
            else if (step > 0) mode += step == 2 ? 1 : -1;
            modes[i] = (sbyte)mode;
        }

        for (int i = 0; i < modes.Length;)
        {
            int first = i, length = 0;
            do length += i == modes.Length - 1 ? last : _modeLength;
            while (++i < modes.Length && modes[i] == modes[first]);
            ReadSegment(ref br, modes[first], decoded[..length]);
            decoded = decoded[length..];
        }
    }

    /// <summary>decode_segment: a value is some bits, another one if they are large, and a unary part if they are very large with it.</summary>
    private static void ReadSegment(ref BitReaderLE reader, int mode, Span<int> decoded)
    {
        if (mode == 0)
        {
            decoded.Clear();
            return;
        }
        if (mode is < 0 or > 50) throw SharpFFException.InvalidData("invalid coding mode");
        var code = Codes.Slice(5 * (mode - 1), 5);
        int bits = code[0], escape = code[1], unary = code[3];
        var br = reader;
        for (int i = 0; i < decoded.Length; i++)
        {
            br.Fill();
            int x = (int)br.PeekUnchecked(bits);
            // the bit that follows is part of the value only from `escape` on; which values are is random, so no branch depends on it
            int large = escape - 1 - x >> 31;
            br.SkipUnchecked(bits);
            int extra = large & -(int)br.PeekUnchecked(1);
            br.SkipUnchecked(-large);
            x += extra & 1 << bits;
            if (x < unary) x -= extra & escape;
            else
            {
                int n = BitOperations.TrailingZeroCount(br.PeekUnchecked(9) | 1u << 9);
                br.SkipUnchecked(Math.Min(n + 1, 9));
                if (n < 9) x += code[2] * n - escape;
                else
                {
                    var copy = br;
                    x += code[4] + ReadLongest(ref copy, code[2]);
                    br = copy;
                }
            }
            decoded[i] = x >>> 1 ^ -(x & 1);
        }
        reader = br;
    }

    private static int ReadLongest(ref BitReaderLE br, int unit)
    {
        int bits = (int)br.Read(3);
        if (bits == 0) return 0;
        if (bits == 7)
        {
            bits += (int)br.Read(5);
            if (bits > 29) throw SharpFFException.InvalidData("residual too long");
        }
        return unit * ((int)br.Read(bits) + 1);
    }

    // ---------------------------------------------------------------- pairs of channels

    private void Decorrelate(ref BitReaderLE br, int mode, int first, int second)
    {
        Span<int> a = _decoded[first].AsSpan(0, _samples), b = _decoded[second].AsSpan(0, _samples);
        if (mode >= 6)
        {
            if (mode == 6) PredictPair(ref br, b[1..], a[1..]);
            else PredictPair(ref br, a[1..], b[1..]);
            return;
        }
        if (mode == 0) return;
        int a0 = a[0], b0 = b[0];
        switch (mode)
        {
            case 1:
                AddTo(b, a);
                break;
            case 2:
                Subtract(a, b);
                break;
            case 3:
                Middle(a, b);
                break;
            default:
                int shift = ReadShift(ref br), factor = br.ReadSigned(10);
                if (mode == 4) Subtract(b, a, shift, factor);
                else Subtract(a, b, shift, factor);
                break;
        }
        (a[0], b[0]) = (a0, b0);
    }

    /// <summary>d += s.</summary>
    private static void AddTo(Span<int> d, ReadOnlySpan<int> s)
    {
        int i = 0;
        for (; i + 8 <= d.Length; i += 8) (Vector256.Create((ReadOnlySpan<int>)d.Slice(i, 8)) + Vector256.Create(s.Slice(i, 8))).CopyTo(d.Slice(i, 8));
        for (; i < d.Length; i++) d[i] += s[i];
    }

    private static void Middle(Span<int> a, Span<int> b)
    {
        int i = 0;
        for (; i + 8 <= a.Length; i += 8)
        {
            Span<int> d = a.Slice(i, 8), e = b.Slice(i, 8);
            var side = Vector256.Create((ReadOnlySpan<int>)e);
            var v = Vector256.Create((ReadOnlySpan<int>)d) - (side >> 1);
            v.CopyTo(d);
            (v + side).CopyTo(e);
        }
        for (; i < a.Length; i++)
        {
            a[i] -= b[i] >> 1;
            b[i] += a[i];
        }
    }

    /// <summary>decorrelate_sr: d = s - d.</summary>
    private static void Subtract(Span<int> d, ReadOnlySpan<int> s)
    {
        int i = 0;
        for (; i + 8 <= d.Length; i += 8) (Vector256.Create(s.Slice(i, 8)) - Vector256.Create((ReadOnlySpan<int>)d.Slice(i, 8))).CopyTo(d.Slice(i, 8));
        for (; i < d.Length; i++) d[i] = s[i] - d[i];
    }

    /// <summary>decorrelate_sf: d = s * factor / 256 - d.</summary>
    private static void Subtract(Span<int> d, ReadOnlySpan<int> s, int shift, int factor)
    {
        int i = 0;
        var f = Vector256.Create(factor);
        for (; i + 8 <= d.Length; i += 8)
        {
            var v = (Vector256.Create(s.Slice(i, 8)) >> shift) * f + Vector256.Create(128) >> 8 << shift;
            (v - Vector256.Create((ReadOnlySpan<int>)d.Slice(i, 8))).CopyTo(d.Slice(i, 8));
        }
        for (; i < d.Length; i++) d[i] = (factor * (s[i] >> shift) + 128 >> 8 << shift) - d[i];
    }

    /// <summary>Modes 6 and 7: d is predicted from 8 or 16 samples of s around the same time.</summary>
    private static void PredictPair(ref BitReaderLE br, Span<int> d, ReadOnlySpan<int> s)
    {
        if (d.Length < 256) throw SharpFFException.InvalidData("too few samples");
        int shift = ReadShift(ref br), order = br.ReadBit() ? 16 : 8, half = order / 2;
        bool addStart = br.ReadBit(), addEnd = br.ReadBit();
        Span<short> filter = stackalloc short[16];
        int bits = 0;
        for (int i = 0; i < order; i++)
        {
            if ((i & 3) == 0) bits = 14 - (int)br.Read(3);
            filter[i] = (short)br.ReadSigned(bits);
        }
        int count = d.Length - (order - 1);
        if (addStart) AddTo(d[..half], s);
        if (addEnd) AddTo(d[(count + half)..], s[(count + half)..]);

        var history = System.Buffers.ArrayPool<short>.Shared.Rent(s.Length);
        {
            int i = 0;
            for (; i + 16 <= s.Length; i += 16) Narrow(Vector256.Create(s.Slice(i, 8)) >> shift, Vector256.Create(s.Slice(i + 8, 8)) >> shift).CopyTo(history.AsSpan(i, 16));
            for (; i < s.Length; i++) history[i] = (short)(s[i] >> shift);
        }
        Filter(filter[..order], history.AsSpan(0, s.Length), d.Slice(half, count), shift);
        System.Buffers.ArrayPool<short>.Shared.Return(history);
    }

    /// <summary>d[i] = the sum of filter[k] * s[i + k], scaled, - d[i].</summary>
    private static void Filter(ReadOnlySpan<short> filter, ReadOnlySpan<short> s, Span<int> d, int shift)
    {
        int i = 0;
        Span<Vector256<short>> pairs = stackalloc Vector256<short>[8];
        pairs = pairs[..(filter.Length / 2)];
        for (int k = 0; k < pairs.Length; k++) pairs[k] = Vector256.Create(filter[2 * k] & 0xffff | filter[2 * k + 1] << 16).AsInt16();
        for (; i + 16 <= d.Length && i + filter.Length + 15 <= s.Length; i += 16)
        {
            Vector256<int> even = Vector256.Create(512), odd = even;
            for (int k = 0; k < pairs.Length; k++)
            {
                even += Simd.MulAddPairs(Vector256.Create(s.Slice(i + 2 * k, 16)), pairs[k]);
                odd += Simd.MulAddPairs(Vector256.Create(s.Slice(i + 2 * k + 1, 16)), pairs[k]);
            }
            even = Vector256.Min(Vector256.Max(even >> 10, Vector256.Create(-8192)), Vector256.Create(8191)) << shift;
            odd = Vector256.Min(Vector256.Max(odd >> 10, Vector256.Create(-8192)), Vector256.Create(8191)) << shift;
            // both hold every second value: 0 2 4 .. and 1 3 5 ..
            Vector256<int> low = Vector256.Shuffle(even, Vector256.Create(0, 0, 1, 1, 2, 2, 3, 3)), high = Vector256.Shuffle(even, Vector256.Create(4, 4, 5, 5, 6, 6, 7, 7));
            Vector256<int> low2 = Vector256.Shuffle(odd, Vector256.Create(0, 0, 1, 1, 2, 2, 3, 3)), high2 = Vector256.Shuffle(odd, Vector256.Create(4, 4, 5, 5, 6, 6, 7, 7));
            var first = Vector256.Create(-1, 0, -1, 0, -1, 0, -1, 0);
            Span<int> a = d.Slice(i, 8), b = d.Slice(i + 8, 8);
            (Vector256.ConditionalSelect(first, low, low2) - Vector256.Create((ReadOnlySpan<int>)a)).CopyTo(a);
            (Vector256.ConditionalSelect(first, high, high2) - Vector256.Create((ReadOnlySpan<int>)b)).CopyTo(b);
        }
        for (; i < d.Length; i++)
        {
            int v = 512;
            for (int k = 0; k < filter.Length; k++) v += s[i + k] * filter[k];
            d[i] = (Math.Clamp(v >> 10, -8192, 8191) << shift) - d[i];
        }
    }
}
