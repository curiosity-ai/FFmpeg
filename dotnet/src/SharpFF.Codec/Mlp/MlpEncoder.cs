// Port of libavcodec/mlpenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.LosslessAudio;
using SharpFF.Util;
using static SharpFF.Codec.Mlp.MlpCommon;

namespace SharpFF.Codec.Mlp;

/// <summary>MLP and TrueHD encoder: one restart interval of delay, one or (TrueHD, more than 2 channels) two substreams.</summary>
internal sealed class MlpEncoder : Encoder
{
    private const int MaxCoded = 8, HuffMin = -16384, HuffMax = 16383, ParamPresenceFlags = 256, CodebookChangeBits = 21;

    [InlineArray(MaxCoded)] private struct Coeffs { private int _v; }

    private struct FilterParams
    {
        public int Order, Shift, CoeffBits, CoeffShift;
        public Coeffs Coeff;

        public readonly bool Differs(in FilterParams f)
        {
            if (Order != f.Order) return true;
            if (Order == 0) return false;
            return Shift != f.Shift || !((ReadOnlySpan<int>)Coeff)[..Order].SequenceEqual(((ReadOnlySpan<int>)f.Coeff)[..Order]);
        }
    }

    /// <summary>The IIR filter is never used by the C encoder.</summary>
    private struct ChannelParams
    {
        public FilterParams Fir;
        public int HuffOffset, Codebook, HuffLsbs;
    }

    private struct BestOffset
    {
        public int Offset, LsbBits, Min, Max;
        public uint BitCount;
    }

    /// <summary>DecodingParams, MatrixParams and the ChannelParams of one block. At most one matrix is ever used.</summary>
    private sealed class Params
    {
        public int BlockSize, Flags, MatrixCount, MatrixOut, MatrixBits, MatrixCoeff0, MatrixCoeff1, Forco0, Forco1;
        public bool Bypass;
        public readonly int[] QuantStep = new int[MaxChannels], OutputShift = new int[MaxChannels];
        public readonly byte[] BypassedLsbs = new byte[MaxBlockSize];
        public readonly int[][] Samples = NewChannels();
        public readonly ChannelParams[] Channels = new ChannelParams[MaxChannels];

        public void Clear(int flags)
        {
            (BlockSize, Flags, MatrixCount, MatrixOut, MatrixBits, MatrixCoeff0, MatrixCoeff1, Bypass) = (0, flags, 0, 0, 0, 0, 0, false);
            Array.Clear(QuantStep);
            Array.Clear(OutputShift);
            foreach (ref var c in Channels.AsSpan()) (c.Fir, c.HuffOffset, c.Codebook, c.HuffLsbs) = (default, 0, 0, 24);
        }
    }

    private sealed class Block
    {
        public Params Next = new(), Major = new();
        public int LosslessCheck, MaxOutputBits, Changed;
        public readonly BestOffset[] Best = new BestOffset[MaxChannels * 4];
        public readonly int[][] Input = NewChannels();
    }

    private sealed class Substream
    {
        public int MinChannel, MaxChannel, MaxShift, MaxHuffLsbs, MaxOutputBits, LosslessCheck, CurSubblock, FilterSubblock;
        public uint NoiseSeed;
        public Block[] B = [];
    }

    private sealed class PathCounter
    {
        public readonly byte[] Path = new byte[130];
        public int Index;
        public uint BitCount;

        public void CopyFrom(PathCounter s)
        {
            s.Path.AsSpan(0, s.Index + 1).CopyTo(Path);
            (Index, BitCount) = (s.Index, s.BitCount);
        }
    }

    private static readonly BestOffset[] s_restartBest = new BestOffset[4];
    private static readonly Params s_restart = NewRestart();
    internal static readonly int[] Rates = [44100, 48000, 88200, 96000, 176400, 192000];
    internal static readonly SampleFormat[] Formats = [SampleFormat.S16P, SampleFormat.S32P];
    internal static readonly ChannelLayout[] MlpLayouts = [.. new[] { Fc, Stereo, L21, Quad, Stereo | Lfe, Surround, L40, L50Back, Surround | Lfe, L40 | Lfe, L51Back }.Select(ChannelLayout.FromMask)];
    internal static readonly ChannelLayout[] ThdLayouts = [.. new[] { Fc, Stereo, Stereo | Lfe, Surround, Surround | Lfe, L40, L40 | Lfe, Surround | Sl | Sr, Surround | Lfe | Sl | Sr }.Select(ChannelLayout.FromMask)];
    private static ReadOnlySpan<int> Extremes => [-9, 8, -8, 7, -15, 14];

    private readonly bool _mlp, _s32;
    private readonly int _interval, _precision, _method, _lpcType, _lpcPasses, _search, _rematrix, _channels, _frameSize, _rateCode, _fs, _peak, _info, _arrangement, _presentation;
    private readonly Substream[] _s;
    private readonly AudioFrameQueue _queue;
    private readonly Lpc _lpc = new();
    private readonly int[] _lpcSamples, _coefs = new int[Lpc.MaxOrder * Lpc.MaxOrder], _shifts = new int[Lpc.MaxOrder], _filterState, _residual;
    private readonly int[] _maxOrder = new int[MaxChannels];
    private readonly PathCounter[] _paths = [new(), new(), new(), new(), new()];
    private readonly byte[] _bitCounts = new byte[3 * 32];
    private int _lastFrames, _nextFrames, _frames, _frameIndex, _shortenBy, _outputTiming, _inputTiming;
    private long _frameNum;

    private static int[][] NewChannels()
    {
        var r = new int[MaxChannels][];
        for (int i = 0; i < r.Length; i++) r[i] = new int[MaxBlockSize];
        return r;
    }

    private static Params NewRestart()
    {
        var p = new Params();
        p.Clear(0xff);
        return p;
    }

    public MlpEncoder(CodecParameters par, Rational timeBase, CodecOptions options, bool mlp) : base(par, timeBase, options)
    {
        _mlp = mlp;
        _s32 = Par.SampleFormat == SampleFormat.S32P;
        if (!_s32 && Par.SampleFormat != SampleFormat.S16P) throw SharpFFException.InvalidArgument("the mlp encoders accept s16p and s32p");
        if (Array.IndexOf(Rates, Par.SampleRate) < 0) throw SharpFFException.InvalidArgument($"sample rate {Par.SampleRate} not supported");
        ulong mask = Par.ChannelLayout.Mask;
        if (Array.IndexOf(mlp ? MlpLayouts : ThdLayouts, Par.ChannelLayout) < 0) throw SharpFFException.InvalidArgument($"channel layout {Par.ChannelLayout} not supported");
        bool r441 = Par.SampleRate % 44100 == 0;
        int log = BitOperations.Log2((uint)(Par.SampleRate / 44100));
        _frameSize = 40 << log;
        _rateCode = (r441 ? 8 : 0) + log;
        _fs = 8 + 4 * log + (r441 ? 1 : 2);
        _peak = ((9600000 << 4) - 8) / Par.SampleRate;
        _channels = Par.ChannelLayout.Channels;
        _info = 4 | (log == 2 ? 2 : 0) | (_channels <= 2 ? 1 : 0);
        _inputTiming = -_frameSize;
        _interval = options.GetInt("max_interval", 16, 8, 128);
        _precision = options.GetInt("lpc_coeff_precision", 15, 0, 15);
        _search = options.GetInt("codebook_search", 3, 1, 100);
        _rematrix = options.GetInt("rematrix_precision", 1, 0, 14);
        _method = options.GetValueOrDefault("prediction_order") switch { "estimation" => Lpc.OrderEst, "search" => Lpc.OrderSearch, _ => options.GetInt("prediction_order", Lpc.OrderEst, Lpc.OrderEst, Lpc.OrderSearch) };
        _lpcType = options.GetValueOrDefault("lpc_type") switch { "levinson" => Lpc.TypeLevinson, "cholesky" => Lpc.TypeCholesky, _ => options.GetInt("lpc_type", Lpc.TypeLevinson, Lpc.TypeLevinson, Lpc.TypeCholesky) };
        _lpcPasses = options.GetInt("lpc_passes", 2, 1, int.MaxValue);
        if (mlp)
        {
            _arrangement = MlpLayout.IndexOf(mask);
            _s = [new() { MaxChannel = _channels - 1 }];
        }
        else
        {
            _arrangement = LayoutToMap(mask);
            _presentation = mask == Fc ? 3 : mask == Stereo ? 1 : 0;
            _s = _channels > 2 ? [new() { MaxChannel = 1 }, new() { MinChannel = 2, MaxChannel = _channels - 1 }] : [new() { MaxChannel = _channels - 1 }];
        }
        foreach (var s in _s)
        {
            s.B = new Block[_interval + 3];
            for (int i = 0; i < s.B.Length; i++) s.B[i] = new();
        }
        (Par.CodecId, Par.FrameSize, Par.BitsPerRawSample) = (mlp ? CodecId.Mlp : CodecId.Truehd, _frameSize, _s32 ? 24 : 16);
        _queue = new(Par.SampleRate, TimeBase, 0);
        _lpcSamples = new int[_interval * _frameSize];
        _filterState = new int[_interval * _frameSize];
        _residual = new int[_interval * _frameSize];
        for (int cb = 0; cb < 3; cb++)
            for (int i = 0; i < 18; i++) _bitCounts[cb * 32 + i] = HuffmanTables[(cb * 18 + i) * 2 + 1];
    }

    protected override void Encode(Frame frame)
    {
        if (frame.SampleCount < 1 || frame.SampleCount > _frameSize || frame.SampleFormat != Par.SampleFormat || frame.ChannelLayout.Channels != _channels)
            throw SharpFFException.InvalidArgument("frame does not match the mlp encoder configuration");
        EncodeOne(frame);
        _frameNum++;
    }

    protected override void Drain()
    {
        bool first = true;
        _lastFrames = (_queue.RemainingSamples + _frameSize - 1) / _frameSize;
        while (_lastFrames > 0)
        {
            _lastFrames--;
            EncodeOne(null);
            if (first) _frameNum++; // avcodec_send_frame(NULL) counts, too
            first = false;
        }
    }

    private void EncodeOne(Frame? frame)
    {
        if (frame is not null) _queue.Add(frame);
        _frameIndex = (int)(_frameNum % _interval);
        if (frame is null || _frameNum >= _interval)
        {
            bool restart = _frameIndex == 0;
            if (restart) foreach (var s in _s) SetMajorParams(s);
            var pkt = NewPacket();
            pkt.Shrink(WriteAccessUnit(pkt.Alloc(87500 * _channels), restart));
            _outputTiming += _frameSize;
            _inputTiming += _frameSize;
            _queue.Remove(_frameSize, pkt);
            pkt.Dts = pkt.Pts;
            pkt.Flags = restart ? PacketFlags.Key : 0;
            Output(pkt);
        }
        if (frame is not null)
        {
            _shortenBy = _mlp ? 0 : _frameSize - frame.SampleCount; // the generic code pads the last frame for MLP
            _nextFrames++;
            foreach (var s in _s) Input(s, frame);
        }
        if (_frameIndex + 1 == _interval)
        {
            _frames = _nextFrames;
            _nextFrames = 0;
            foreach (var s in _s)
            {
                for (int i = 0; i <= _interval; i++) s.B[i].Next.Clear(0xff);
                if (_frames > 0) Analyze(s);
            }
        }
        if (frame is null && _lastFrames < _interval - 1) _frameNum++;
    }

    private void Input(Substream s, Frame f)
    {
        var b = s.B[_frameIndex];
        int n = f.SampleCount, check = 0, bits = 0;
        for (int ch = 0; ch <= s.MaxChannel; ch++)
        {
            var d = b.Input[ch].AsSpan(0, _frameSize);
            d[n..].Clear();
            d = d[..n];
            var src = f.AudioData(ch);
            if (_s32) for (int i = 0; i < d.Length; i++) d[i] = BinaryPrimitives.ReadInt32LittleEndian(src[(4 * i)..]) >> 8;
            else for (int i = 0; i < d.Length; i++) d[i] = BinaryPrimitives.ReadInt16LittleEndian(src[(2 * i)..]) * 256;
            foreach (int v in d)
            {
                bits = Math.Max(bits, SignedBits(v));
                check ^= (v & 0xffffff) << ch;
            }
        }
        (b.MaxOutputBits, b.LosslessCheck) = (bits, check);
    }

    private static int SignedBits(int n) => 33 - BitOperations.LeadingZeroCount((uint)(n < 0 ? -n : n) | 1) - (n == 0 ? 1 : 0);
    private static int TrailingZeros(int sample, int max, int def) => sample != 0 ? Math.Min(max, BitOperations.TrailingZeroCount(sample)) : def;

    // --- analysis of a restart interval

    private void Analyze(Substream s)
    {
        for (int i = 1; i <= _frames; i++) s.B[i].Next.BlockSize = _frameSize;
        s.B[0].Next.BlockSize = 8;
        s.B[1].Next.BlockSize -= 8;
        for (int i = 1; i <= _frames; i++)
            for (int ch = 0; ch <= s.MaxChannel; ch++)
            {
                ReadOnlySpan<int> src = s.B[i - 1].Input[ch].AsSpan(0, _frameSize);
                if (i == 1)
                {
                    src[..8].CopyTo(s.B[0].Next.Samples[ch]);
                    src = src[8..];
                }
                src.CopyTo(s.B[i].Next.Samples[ch]);
            }
        var p1 = s.B[1].Next;
        for (int ch = 0; ch <= s.MaxChannel; ch++)
        {
            int shift = p1.OutputShift[ch] = TrailingZeros(SampleMask(s, ch), 7, 0);
            if (shift == 0) continue;
            for (int j = 0; j <= _frames; j++)
                foreach (ref int v in s.B[j].Next.Samples[ch].AsSpan(0, s.B[j].Next.BlockSize)) v >>= shift;
        }
        AdvanceNoise(s);
        if (_channels == 2)
        {
            EstimateMatrix(s, p1);
            if (p1.MatrixCount > 0) p1.MatrixBits = 14 - TrailingZeros(p1.MatrixCoeff0 | p1.MatrixCoeff1, 14, 14);
        }
        if (p1.MatrixCount > 0) RematrixChannels(s, p1);
        for (int ch = 0; ch <= s.MaxChannel; ch++) p1.QuantStep[ch] = TrailingZeros(SampleMask(s, ch), 15, 0);
        for (int ch = s.MinChannel; ch <= s.MaxChannel; ch++)
        {
            _maxOrder[ch] = 8;
            do SetFilter(s, ch);
            while (!ApplyFilter(s, ch));
        }
        for (int i = 0; i <= _frames; i++)
        {
            var p = s.B[i].Next;
            if (i != 1)
            {
                p.MatrixCount = p1.MatrixCount;
                if (p.MatrixCount > 0) (p.MatrixOut, p.MatrixBits, p.Bypass, p.MatrixCoeff0, p.MatrixCoeff1) = (p1.MatrixOut, p1.MatrixBits, p1.Bypass, p1.MatrixCoeff0, p1.MatrixCoeff1);
                p1.OutputShift.CopyTo(p.OutputShift, 0);
                p1.QuantStep.CopyTo(p.QuantStep, 0);
            }
            if (i > 1) for (int ch = 0; ch <= s.MaxChannel; ch++) p.Channels[ch].Fir = p1.Channels[ch].Fir;
        }
        for (int i = 0; i <= _frames; i++) DetermineBits(s, s.B[i]);
        for (int ch = s.MinChannel; ch <= s.MaxChannel; ch++) SetBestCodebook(s, ch);
    }

    private int SampleMask(Substream s, int ch)
    {
        int mask = 0;
        for (int j = 0; j <= _frames; j++)
            foreach (int v in s.B[j].Next.Samples[ch].AsSpan(0, s.B[j].Next.BlockSize)) mask |= v;
        return mask;
    }

    /// <summary>generate_2_noise_channels: only the seed matters, the noise is never used.</summary>
    private void AdvanceNoise(Substream s)
    {
        uint seed = s.NoiseSeed;
        for (int i = _frames * _frameSize; i > 0; i--)
        {
            uint t = (ushort)(seed >> 7);
            seed = seed << 16 ^ t ^ t << 5;
        }
        s.NoiseSeed = seed & 0xffffff;
    }

    private void EstimateMatrix(Substream s, Params mp)
    {
        int maxl = int.MinValue, maxr = int.MinValue, minl = int.MaxValue, minr = int.MaxValue, shift = 14 - _rematrix;
        long summ = 0, sums = 0, suml = 0, sumr = 0, enl = 0, enr = 0;
        for (int j = 0; j <= _frames; j++)
        {
            var p = s.B[j].Next;
            ReadOnlySpan<int> l = p.Samples[0].AsSpan(0, p.BlockSize), r = p.Samples[1].AsSpan(0, l.Length);
            for (int i = 0; i < l.Length; i++)
            {
                int lm = l[i], rm = r[i];
                enl += Math.Abs(lm);
                enr += Math.Abs(rm);
                summ += Math.Abs(lm + rm);
                sums += Math.Abs(lm - rm);
                suml += lm;
                sumr += rm;
                maxl = Math.Max(maxl, lm);
                maxr = Math.Max(maxr, rm);
                minl = Math.Min(minl, lm);
                minr = Math.Min(minr, rm);
            }
        }
        summ -= Math.Abs(suml + sumr);
        sums -= Math.Abs(suml - sumr);
        long ml = maxl - (long)minl, mr = maxr - (long)minr;
        if ((summ == 0 && sums == 0) || ml == 0 || mr == 0 || ml + mr >= 1 << 24) return;
        int cf = (int)(Math.Min(mr, ml) * (1L << 14) / Math.Max(ml, mr));
        cf = cf >> shift << shift;
        int d = sums > summ ? -cf : cf;
        int i1 = enl < enr ? 1 : 0;
        (mp.MatrixCount, mp.MatrixOut) = (1, i1);
        int a = Math.Clamp(d, -32768, 32767), b = Math.Clamp(-d, -32768, 32767);
        if (i1 == 0) (mp.MatrixCoeff0, mp.MatrixCoeff1, mp.Forco0, mp.Forco1) = (1 << 14, a, 1 << 14, b);
        else (mp.MatrixCoeff0, mp.MatrixCoeff1, mp.Forco0, mp.Forco1) = (a, 1 << 14, b, 1 << 14);
    }

    private void RematrixChannels(Substream s, Params mp)
    {
        int bypass = 0, dest = mp.MatrixOut;
        long f0 = mp.Forco0, f1 = mp.Forco1, c0 = mp.MatrixCoeff0, c1 = mp.MatrixCoeff1;
        for (int j = 0; j <= _frames; j++)
        {
            var p = s.B[j].Next;
            Span<int> l = p.Samples[0].AsSpan(0, p.BlockSize), r = p.Samples[1].AsSpan(0, l.Length), o = dest == 0 ? l : r;
            Span<byte> lsb = p.BypassedLsbs.AsSpan(0, l.Length);
            for (int i = 0; i < o.Length; i++)
            {
                int orig = o[i];
                o[i] = (int)((l[i] * f0 + r[i] * f1) >> 14);
                int bit = (int)((l[i] * c0 + r[i] * c1) >> 14) != orig ? 1 : 0;
                lsb[i] = (byte)bit;
                bypass |= bit;
            }
        }
        mp.Bypass = bypass != 0;
    }

    private void SetFilter(Substream s, int ch)
    {
        ref var f = ref s.B[1].Next.Channels[ch].Fir;
        if (_maxOrder[ch] == 0)
        {
            f.Order = 0;
            return;
        }
        int precision = Math.Max(_precision, 1), n = 0;
        for (int j = 0; j <= _frames; j++)
        {
            var p = s.B[j].Next;
            p.Samples[ch].AsSpan(0, p.BlockSize).CopyTo(_lpcSamples.AsSpan(n));
            n += p.BlockSize;
        }
        int order = _lpc.CalcCoefs(_lpcSamples.AsSpan(0, n), 1, _maxOrder[ch], precision, _coefs, _shifts, _method, Math.Max(0, 8 - (16 - precision)), 15, 8, _lpcType, _lpcPasses);
        (f.Order, f.Shift) = (order, _shifts[order - 1]);
        Span<int> c = f.Coeff;
        _coefs.AsSpan((order - 1) * Lpc.MaxOrder, order).CopyTo(c);
        if (f.Shift < 8)
        {
            for (int i = 0; i < order; i++) c[i] *= 1 << (8 - f.Shift);
            f.Shift = 8;
        }
        int mask = 0, bits = 0;
        foreach (int v in c[..order])
        {
            bits = Math.Max(bits, SignedBits(v));
            mask |= v;
        }
        int shift = Math.Min(7, mask != 0 ? BitOperations.TrailingZeroCount(mask) : 0);
        f.CoeffBits = Math.Max(1, bits - shift);
        f.CoeffShift = Math.Min(shift, 16 - f.CoeffBits);
    }

    /// <summary>apply_filter; when it fails the maximum order was lowered and the filter must be determined again.</summary>
    private bool ApplyFilter(Substream s, int ch)
    {
        // The codebook is still 0 here, so C's range check on the residual never fails
        var p1 = s.B[1].Next;
        var f = p1.Channels[ch].Fir;
        int n = 0, mask = -1 << p1.QuantStep[ch];
        for (int j = 0; j <= _frames; j++)
        {
            var p = s.B[j].Next;
            p.Samples[ch].AsSpan(0, p.BlockSize).CopyTo(_filterState.AsSpan(n));
            n += p.BlockSize;
        }
        Span<long> c = stackalloc long[8];
        c.Clear();
        for (int i = 0; i < f.Order; i++) c[i] = f.Coeff[i];
        long c0 = c[0], c1 = c[1], c2 = c[2], c3 = c[3], c4 = c[4], c5 = c[5], c6 = c[6], c7 = c[7];
        ReadOnlySpan<int> st = _filterState.AsSpan(0, n);
        var res = _residual.AsSpan(0, n);
        st[..8].CopyTo(res);
        for (int i = 8; i < res.Length; i++)
        {
            var h = st.Slice(i - 8, 9);
            long acc = h[7] * c0 + h[6] * c1 + h[5] * c2 + h[4] * c3 + h[3] * c4 + h[2] * c5 + h[1] * c6 + h[0] * c7;
            res[i] = (int)(h[8] - ((acc >> f.Shift) & mask));
        }
        n = 0;
        for (int j = 0; j <= _frames; j++)
        {
            var p = s.B[j].Next;
            res.Slice(n, p.BlockSize).CopyTo(p.Samples[ch]);
            n += p.BlockSize;
        }
        return true;
    }

    // --- choice of codebook and offset

    private static void NoCodebookOffset(int blockSize, int offset, int min, int max, ref BestOffset b)
    {
        int bits = Math.Max(SignedBits(min - offset), SignedBits(max - offset)) - 1;
        if (bits != 0) bits++;
        int unsign = bits > 0 ? 1 << (bits - 1) : 0;
        b = new() { Offset = offset, LsbBits = bits, BitCount = (uint)(bits * blockSize), Min = offset - unsign + 1, Max = offset + unsign };
    }

    private static void NoCodebook(int blockSize, int min, int max, ref BestOffset b)
    {
        if (min < HuffMin) max = Math.Max(max, 2 * HuffMin - min + 1);
        if (max > HuffMax) min = Math.Min(min, 2 * HuffMax - max - 1);
        int bits = Math.Max(SignedBits(min), SignedBits(max)), unsign = bits > 0 ? 1 << (bits - 1) : 0;
        b = new()
        {
            Offset = min + (max - min) / 2 + (bits != 0 ? 1 : 0), LsbBits = bits, BitCount = (uint)(bits * blockSize),
            Min = Math.Max(max - unsign + 1, HuffMin), Max = Math.Min(min + unsign, HuffMax),
        };
    }

    private void CodebookOffset(Params p, int ch, int codebook, int min, int max, int offset, out BestOffset b)
    {
        int cmin = Extremes[codebook * 2], cmax = Extremes[codebook * 2 + 1], index = 9 - codebook, unsignOffset = offset, lsb = 0;
        min -= offset;
        max -= offset;
        while (min < cmin || max > cmax)
        {
            lsb++;
            min >>= 1;
            max >>= 1;
        }
        int unsign = 1 << lsb, mask = unsign - 1, offMin = int.MaxValue, offMax = int.MaxValue, step = p.QuantStep[ch];
        if (codebook == 2)
        {
            unsignOffset -= unsign;
            lsb++;
        }
        uint count = 0;
        ReadOnlySpan<byte> table = _bitCounts.AsSpan(codebook * 32, 32);
        foreach (int v in p.Samples[ch].AsSpan(0, p.BlockSize))
        {
            int sample = (v >> step) - unsignOffset, t = sample & mask;
            offMin = Math.Min(offMin, t);
            offMax = Math.Min(offMax, mask - t);
            count += table[((sample >> lsb) + index) & 31];
        }
        b = new() { Offset = offset, LsbBits = lsb, BitCount = (uint)(lsb * p.BlockSize) + count, Min = Math.Max(offset - offMin, HuffMin), Max = Math.Min(offset + offMax, HuffMax) };
    }

    private void SearchOffset(Params p, int ch, int codebook, int offset, int min, int max, ref BestOffset b, bool up)
    {
        uint previous = uint.MaxValue;
        int greater = 0, lo = Math.Max(min, HuffMin), hi = Math.Min(max, HuffMax);
        while (offset <= hi && offset >= lo)
        {
            CodebookOffset(p, ch, codebook, min, max, offset, out var t);
            if (t.BitCount < previous)
            {
                if (t.BitCount < b.BitCount) b = t;
                greater = 0;
            }
            else if (++greater >= _search) break;
            previous = t.BitCount;
            offset = up ? t.Max + 1 : t.Min - 1;
        }
    }

    private void DetermineBits(Substream s, Block b)
    {
        var p = b.Next;
        for (int ch = s.MinChannel; ch <= s.MaxChannel; ch++)
        {
            int min = int.MaxValue, max = int.MinValue, average = 0, offset = 0;
            bool plain = p.Channels[ch].Fir.Order == 0;
            foreach (int v in p.Samples[ch].AsSpan(0, p.BlockSize))
            {
                int sample = v >> p.QuantStep[ch];
                min = Math.Min(min, sample);
                max = Math.Max(max, sample);
                average += sample;
            }
            average /= p.BlockSize;
            var best = b.Best.AsSpan(ch * 4, 4);
            if (plain)
            {
                NoCodebook(p.BlockSize, min, max, ref best[0]);
                offset = Math.Clamp(average, HuffMin, HuffMax);
            }
            else NoCodebookOffset(p.BlockSize, offset, min, max, ref best[0]);
            for (int i = 1; i < 4; i++)
            {
                CodebookOffset(p, ch, i - 1, min, max, offset, out best[i]);
                if (!plain) continue;
                int offsetMax = best[i].Max;
                SearchOffset(p, ch, i - 1, best[i].Min - 1, min, max, ref best[i], false);
                SearchOffset(p, ch, i - 1, offsetMax + 1, min, max, ref best[i], true);
            }
        }
    }

    private void SetBestCodebook(Substream s, int ch)
    {
        foreach (var p in _paths) (p.Path[0], p.Index, p.BitCount) = (0, 0, 0);
        ReadOnlySpan<BestOffset> prev = s_restartBest;
        int bestCodebook = 0;
        for (int index = 0; index <= _frames; index++)
        {
            uint best = uint.MaxValue;
            ReadOnlySpan<BestOffset> cur = s.B[index].Best.AsSpan(ch * 4, 4);
            for (int cb = 0; cb < 4; cb++)
            {
                uint prevBest = uint.MaxValue;
                var dst = _paths[cb];
                for (int last = 0; last < 2; last++)
                {
                    if (last == 0 && prev[cb].LsbBits != cur[cb].LsbBits) continue;
                    var src = _paths[last == 0 ? cb : 4];
                    // best_codebook_path_cost
                    int at = src.Index, was = src.Path[at];
                    var before = at != 0 ? s.B[at - 1].Best[ch * 4 + was] : s_restartBest[was];
                    var now = s.B[at].Best[ch * 4 + cb];
                    uint bits = src.BitCount + now.BitCount + (was != cb || before.LsbBits != now.LsbBits ? CodebookChangeBits : 0u);
                    if (bits < best) (best, bestCodebook) = (bits, cb);
                    if (bits >= prevBest) continue;
                    prevBest = bits;
                    if (src != dst) dst.CopyFrom(src);
                    if (dst.Index < dst.Path.Length - 1) dst.Path[++dst.Index] = (byte)cb;
                    dst.BitCount = bits;
                }
            }
            prev = cur;
            _paths[4].CopyFrom(_paths[bestCodebook]);
        }
        for (int index = 0; index <= _frames; index++)
        {
            var p = s.B[index].Next;
            int cb = _paths[4].Path[index + 1];
            var b = s.B[index].Best[ch * 4 + cb];
            ref var c = ref p.Channels[ch];
            (c.HuffOffset, c.HuffLsbs, c.Codebook) = (b.Offset, b.LsbBits + p.QuantStep[ch], cb);
        }
    }

    private void SetMajorParams(Substream s)
    {
        int lsbs = 0, bits = 0, shift = 0;
        for (int i = 0; i <= _interval; i++)
        {
            var b = s.B[i];
            (b.Major, b.Next) = (b.Next, b.Major);
            for (int ch = 0; ch <= s.MaxChannel; ch++) shift = Math.Max(shift, b.Major.OutputShift[ch]);
            for (int ch = s.MinChannel; ch <= s.MaxChannel; ch++) lsbs = Math.Max(lsbs, b.Major.Channels[ch].HuffLsbs);
        }
        for (int i = 0; i < _frames; i++) bits = Math.Max(bits, s.B[i].MaxOutputBits);
        (s.MaxHuffLsbs, s.MaxShift, s.MaxOutputBits, s.FilterSubblock, s.CurSubblock) = (lsbs, shift, bits, 1, 0);
        for (int i = 0; i <= _interval; i++) s.B[i].Changed = Compare(s, i > 0 ? s.B[i - 1].Major : s_restart, s.B[i].Major);
    }

    private static int Compare(Substream s, Params a, Params b)
    {
        int r = 0;
        if (a.Flags != b.Flags) r |= ParamPresenceFlags;
        if (a.BlockSize != b.BlockSize) r |= ParamBlockSize;
        if (a.MatrixCount != b.MatrixCount || (b.MatrixCount > 0 && (a.MatrixOut, a.MatrixBits, a.Bypass, a.MatrixCoeff0, a.MatrixCoeff1) != (b.MatrixOut, b.MatrixBits, b.Bypass, b.MatrixCoeff0, b.MatrixCoeff1)))
            r |= ParamMatrix;
        for (int ch = 0; ch <= s.MaxChannel; ch++)
        {
            if (a.OutputShift[ch] != b.OutputShift[ch]) r |= ParamOutShift;
            if (a.QuantStep[ch] != b.QuantStep[ch]) r |= ParamQuantStep;
        }
        for (int ch = s.MinChannel; ch <= s.MaxChannel; ch++)
        {
            ref var x = ref a.Channels[ch];
            ref var y = ref b.Channels[ch];
            if (x.Fir.Differs(y.Fir)) r |= ParamFir;
            if (x.HuffOffset != y.HuffOffset) r |= ParamHuffOffset;
            if (x.Codebook != y.Codebook || x.HuffLsbs != y.HuffLsbs) r |= ParamPresence;
        }
        return r;
    }

    // --- bitstream

    private int WriteAccessUnit(Span<byte> buf, bool restart)
    {
        int pos = 4;
        if (restart)
        {
            WriteMajorSync(buf.Slice(4, 28));
            pos += 28;
        }
        var headers = buf.Slice(pos, 2 * _s.Length);
        pos += headers.Length;
        int parity = 0, end = 0;
        for (int i = 0; i < _s.Length; i++)
        {
            int n = WriteSubstream(_s[i], buf[pos..], restart);
            pos += n;
            end += n;
            BinaryPrimitives.WriteUInt16BigEndian(headers[(2 * i)..], (ushort)((restart ? 0 : 1 << 14) | 1 << 13 | (end / 2 & 0xfff)));
            parity ^= headers[2 * i] ^ headers[2 * i + 1];
        }
        parity ^= (ushort)_inputTiming ^ pos / 2;
        parity ^= parity >> 8;
        parity ^= parity >> 4;
        BinaryPrimitives.WriteUInt16BigEndian(buf, (ushort)((parity & 15 ^ 15) << 12 | (pos / 2 & 0xfff)));
        BinaryPrimitives.WriteUInt16BigEndian(buf[2..], (ushort)_inputTiming);
        return pos;
    }

    private void WriteMajorSync(Span<byte> buf)
    {
        buf.Clear();
        var w = new BitWriter(buf);
        w.Write(24, 0xf8726f);
        if (_mlp)
        {
            w.Write(8, SyncMlp);
            w.Write(4, _s32 ? 2u : 0);
            w.Write(4, 15);
            w.Write(4, (uint)_rateCode);
            w.Write(4, 15);
            w.Write(11, 0);
            w.Write(5, (uint)_arrangement);
        }
        else
        {
            w.Write(8, SyncTrueHd);
            w.Write(4, (uint)_rateCode);
            w.Write(4, 0);
            // the 8 bits of channel_arrangement go into a field of 5: with a back center channel C overwrites a bit before it
            w.Write(9, (uint)(_presentation << 7 | _presentation << 5 | _arrangement & 0xff));
            w.Write(2, (uint)_presentation);
            w.Write(13, (uint)_arrangement);
        }
        w.Write(16, 0xB752);
        w.Write(16, _mlp ? 0x4000u : 0);
        w.Write(16, 0);
        w.Write(1, 1);
        w.Write(15, (uint)_peak);
        w.Write(4, (uint)_s.Length);
        w.Write(4, 0);
        if (_mlp)
        {
            w.Write(8, (uint)_info);
            w.Write(5, (uint)_fs);
            w.Write(5, _s32 ? 24u : 16);
            w.Write(6, ChannelInfo[_arrangement * 4]);
            w.Write(16, 0);
            w.Write(16, 0x8080);
            w.Write(11, 0);
            w.Write(5, ChannelInfo[_arrangement * 4 + 3]);
        }
        else w.Write(8, _channels <= 2 ? 0x14u : 0x3C);
        w.Flush();
        BinaryPrimitives.WriteUInt16LittleEndian(buf[26..], Checksum16(buf[..26]));
    }

    private int WriteSubstream(Substream s, Span<byte> buf, bool restart)
    {
        var w = new BitWriter(buf);
        for (int sub = 0; sub <= s.FilterSubblock; sub++)
        {
            var b = s.B[s.CurSubblock + sub];
            if (restart || b.Changed != 0)
            {
                w.Write(1, 1);
                w.WriteBit(restart);
                if (restart)
                {
                    WriteRestartHeader(s, ref w, buf);
                    s.LosslessCheck = 0;
                }
                WriteParams(s, ref w, b.Major, b.Changed);
            }
            else w.Write(1, 0);
            WriteBlock(s, ref w, b.Major);
            w.WriteBit(!restart);
            restart = false;
        }
        w.Write(-w.Position & 15, 0);
        s.LosslessCheck ^= s.B[_frameIndex].LosslessCheck;
        if (_lastFrames == 0 && _shortenBy != 0)
        {
            w.Write(16, 0xd234);
            w.Write(16, _mlp ? 0xd234 : (uint)(_shortenBy & 0x1FFF) | 0xE000);
        }
        w.Flush();
        ReadOnlySpan<byte> done = buf[..w.BytesWritten];
        byte parity = (byte)(Parity(done) ^ 0xa9), check = Checksum8(done);
        w.Write(8, parity);
        w.Write(8, check);
        w.Flush();
        s.CurSubblock += s.FilterSubblock + 1;
        s.FilterSubblock = 0;
        return w.BytesWritten;
    }

    private void WriteRestartHeader(Substream s, ref BitWriter w, ReadOnlySpan<byte> buf)
    {
        int start = w.Position;
        w.Write(14, 0x31ea);
        w.Write(16, (ushort)_outputTiming);
        w.Write(4, (uint)s.MinChannel);
        w.Write(4, (uint)s.MaxChannel);
        w.Write(4, (uint)s.MaxChannel);
        w.Write(4, s.NoiseSeed >> 23); // C puts 24 bits into the 23 bit seed field, the top one ends up in noise_shift
        w.Write(23, s.NoiseSeed & 0x7fffff);
        w.Write(4, (uint)s.MaxShift);
        w.Write(5, (uint)s.MaxHuffLsbs);
        w.Write(5, (uint)s.MaxOutputBits);
        w.Write(5, (uint)s.MaxOutputBits);
        w.Write(1, 0);
        w.Write(8, Xor32To8((uint)s.LosslessCheck));
        w.Write(16, 0);
        for (int ch = 0; ch <= s.MaxChannel; ch++) w.Write(6, (uint)ch);
        var t = w;
        t.Flush();
        w.Write(8, RestartChecksum(buf, w.Position - start));
    }

    private static void WriteParams(Substream s, ref BitWriter w, Params p, int changed)
    {
        bool present = p.Flags != 0xff && (changed & ParamPresenceFlags) != 0;
        w.WriteBit(present);
        if (present) w.Write(8, (uint)p.Flags);
        if (Has(ref w, p, changed, ParamBlockSize)) w.Write(9, (uint)p.BlockSize);
        if (Has(ref w, p, changed, ParamMatrix))
        {
            w.Write(4, (uint)p.MatrixCount);
            if (p.MatrixCount > 0)
            {
                w.Write(4, (uint)p.MatrixOut);
                w.Write(4, (uint)p.MatrixBits);
                w.WriteBit(p.Bypass);
                for (int i = 0; i < 2; i++)
                {
                    int c = i == 0 ? p.MatrixCoeff0 : p.MatrixCoeff1;
                    w.WriteBit(c != 0);
                    if (c != 0) w.WriteSigned(p.MatrixBits + 2, c >> (14 - p.MatrixBits));
                }
                w.Write(2, 0); // the two noise channels
            }
        }
        if (Has(ref w, p, changed, ParamOutShift)) for (int ch = 0; ch <= s.MaxChannel; ch++) w.WriteSigned(4, p.OutputShift[ch]);
        if (Has(ref w, p, changed, ParamQuantStep)) for (int ch = 0; ch <= s.MaxChannel; ch++) w.Write(4, (uint)p.QuantStep[ch]);
        for (int ch = s.MinChannel; ch <= s.MaxChannel; ch++)
        {
            ref var c = ref p.Channels[ch];
            w.WriteBit((p.Flags & 15) != 0);
            if ((p.Flags & 15) == 0) continue;
            if (Has(ref w, p, changed, ParamFir))
            {
                w.Write(4, (uint)c.Fir.Order);
                if (c.Fir.Order > 0)
                {
                    w.Write(4, (uint)c.Fir.Shift);
                    w.Write(5, (uint)c.Fir.CoeffBits);
                    w.Write(3, (uint)c.Fir.CoeffShift);
                    for (int i = 0; i < c.Fir.Order; i++) w.WriteSigned(c.Fir.CoeffBits, c.Fir.Coeff[i] >> c.Fir.CoeffShift);
                    w.Write(1, 0);
                }
            }
            if ((p.Flags & ParamIir) != 0) w.Write(1, 0);
            if (Has(ref w, p, changed, ParamHuffOffset)) w.WriteSigned(15, c.HuffOffset);
            w.Write(2, (uint)c.Codebook);
            w.Write(5, (uint)c.HuffLsbs);
        }

        static bool Has(ref BitWriter w, Params p, int changed, int flag)
        {
            if ((p.Flags & flag) == 0) return false;
            w.WriteBit((changed & flag) != 0);
            return (changed & flag) != 0;
        }
    }

    private static void WriteBlock(Substream s, ref BitWriter pb, Params p)
    {
        if (p.BlockSize == 0) return;
        var w = pb;
        int count = s.MaxChannel - s.MinChannel + 1;
        Span<int> offset = stackalloc int[MaxChannels], lsbs = stackalloc int[MaxChannels], book = stackalloc int[MaxChannels], step = stackalloc int[MaxChannels];
        for (int i = 0; i < count; i++)
        {
            int ch = s.MinChannel + i;
            ref var c = ref p.Channels[ch];
            step[i] = p.QuantStep[ch];
            lsbs[i] = c.HuffLsbs - step[i];
            book[i] = c.Codebook - 1;
            int shift = lsbs[i] + (c.Codebook != 0 ? 2 - c.Codebook : -1);
            offset[i] = c.HuffOffset - (c.Codebook > 0 ? 7 << lsbs[i] : 0) - (shift >= 0 ? 1 << shift : 0);
        }
        bool bypass = p.MatrixCount > 0 && p.Bypass;
        var tables = HuffmanTables;
        for (int n = 0; n < p.BlockSize; n++)
        {
            if (bypass) w.Write(1, p.BypassedLsbs[n]);
            for (int i = 0; i < count; i++)
            {
                int sample = (p.Samples[s.MinChannel + i][n] >> step[i]) - offset[i];
                if (book[i] >= 0)
                {
                    int e = (book[i] * 18 + (sample >> lsbs[i])) * 2;
                    w.Write(tables[e + 1], tables[e]);
                    sample &= (1 << lsbs[i]) - 1;
                }
                w.WriteSigned(lsbs[i], sample);
            }
        }
        pb = w;
    }
}
