// Port of libavcodec/flacenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using FFmpeg.Util;

namespace FFmpeg.Codec.LosslessAudio;

public sealed class FlacEncoder : Encoder
{
    private const int TypeConstant = 0, TypeVerbatim = 1, TypeFixed = 8, TypeLpc = 32;
    private const int MaxFixedOrder = 4, MaxPartitionOrder = 8, MaxPartitions = 1 << MaxPartitionOrder;
    private const int Rice = 4, Rice2 = 5; // CodingMode: number of parameter bits
    private const long NoBits = uint.MaxValue;

    private sealed class Subframe
    {
        public int Type, TypeCode, Obits, Wasted, Order, Shift;
        public readonly int[] Coefs = new int[Lpc.MaxOrder];
        public int CodingMode, POrder;
        public int[] Params = new int[MaxPartitions];
        public int[] Samples = [], Residual = [];
    }

    private readonly Subframe[] _sub;
    private long[] _samples33 = [];
    private uint[] _udata = [];
    private readonly ulong[] _sums = new ulong[32 * MaxPartitions];
    private int[] _tmpParams = new int[MaxPartitions];
    private readonly int[] _coefs = new int[Lpc.MaxOrder * Lpc.MaxOrder], _shift = new int[Lpc.MaxOrder];
    private readonly Lpc _lpc = new();
    private readonly IncrementalHash _md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
    private byte[] _md5Buffer = [];
    private readonly byte[] _md5Sum = new byte[16];

    private readonly int _channels, _sampleRate, _bps, _bpsCode, _srCode0, _srCode1, _maxBlockSize;
    private int _minFrameSize, _maxFrameSize, _maxEncodedFrameSize, _frameCount;
    private long _sampleCount, _nextPts = FFConst.NoPts;
    // current frame
    private int _blockSize, _bsCode0, _bsCode1, _chMode;
    private bool _verbatimOnly, _flushed;

    // CompressionOptions
    private readonly int _lpcType, _precision, _minOrder, _maxOrder, _orderMethod, _minPartition, _maxPartition, _chModeOption;
    private readonly bool _exactRice, _multiDimQuant;

    public FlacEncoder(CodecParameters par, Rational timeBase, CodecOptions options) : base(par, timeBase, options)
    {
        Par.CodecId = CodecId.Flac;
        switch (Par.SampleFormat)
        {
            case SampleFormat.S16: (_bps, _bpsCode) = (16, 4); break;
            case SampleFormat.S32:
                bool experimental = options.TryGetValue("strict", out var strict) && (strict == "experimental" || int.TryParse(strict, out int sv) && sv <= -2);
                if (Par.BitsPerRawSample <= 24 || !experimental)
                {
                    if (Par.BitsPerRawSample != 24) Log.Warn("encoding as 24 bits-per-sample");
                    (_bps, _bpsCode) = (24, 6);
                }
                else (_bps, _bpsCode) = (32, 7);
                break;
            default: throw FFmpegException.InvalidArgument("the flac encoder accepts s16 and s32");
        }
        Par.BitsPerRawSample = _bps;
        _channels = Par.ChannelLayout.Channels;
        if (_channels is < 1 or > Flac.MaxChannels) throw FFmpegException.InvalidArgument($"{_channels} channels not supported (max {Flac.MaxChannels})");

        int freq = Par.SampleRate;
        if (freq < 1) throw FFmpegException.InvalidArgument("invalid sample rate");
        _sampleRate = freq;
        int idx = Flac.SampleRates[1..12].IndexOf(freq);
        if (idx >= 0) _srCode0 = idx + 1;
        else if (freq % 1000 == 0 && freq < 255000) (_srCode0, _srCode1) = (12, freq / 1000);
        else if (freq % 10 == 0 && freq < 655350) (_srCode0, _srCode1) = (14, freq / 10);
        else if (freq < 65535) (_srCode0, _srCode1) = (13, freq);
        else if (freq >= 1048576) throw FFmpegException.InvalidArgument($"{freq} Hz not supported");

        int level = options.GetInt("compression_level", -1);
        if (level < 0) level = 5;
        if (level > 12) throw FFmpegException.InvalidArgument($"invalid compression level: {level}");
        _lpcType = Named("lpc_type", Lpc.TypeDefault, "none", "fixed", "levinson", "cholesky");
        if (_lpcType == Lpc.TypeDefault) _lpcType = level < 3 ? Lpc.TypeFixed : Lpc.TypeLevinson;
        if (_lpcType == Lpc.TypeCholesky) throw FFmpegException.NotSupported("lpc_type cholesky is not ported");
        _precision = options.GetInt("lpc_coeff_precision", 15);
        _minOrder = OrLevel("min_prediction_order", [2, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1]);
        _maxOrder = OrLevel("max_prediction_order", [3, 4, 4, 6, 8, 8, 8, 8, 12, 12, 12, 32, 32]);
        _orderMethod = Named("prediction_order_method", -1, "estimation", "2level", "4level", "8level", "search", "log");
        if (_orderMethod < 0) _orderMethod = ((ReadOnlySpan<int>)[0, 0, 0, 0, 0, 0, 2, 5, 2, 5, 4, 5, 4])[level];
        _minPartition = options.GetInt("min_partition_order", -1);
        _maxPartition = options.GetInt("max_partition_order", -1);
        if (_minPartition > _maxPartition) throw FFmpegException.InvalidArgument($"invalid partition orders: min={_minPartition} max={_maxPartition}");
        if (_minPartition < 0) _minPartition = level < 2 ? 2 : 0;
        if (_maxPartition < 0) _maxPartition = level < 2 ? 2 : level < 5 ? 3 : 8;
        _chModeOption = options.TryGetValue("ch_mode", out var cm) && cm == "auto" ? -1 : Named("ch_mode", -1, "indep", "left_side", "right_side", "mid_side");
        _exactRice = options.GetInt("exact_rice_parameters", 0) != 0;
        _multiDimQuant = options.GetInt("multi_dim_quant", 0) != 0;
        if (_precision is < 0 or > 15 || _maxOrder > Lpc.MaxOrder || _minOrder > Lpc.MaxOrder || _maxPartition > MaxPartitionOrder ||
            _orderMethod > Lpc.OrderLog || _chModeOption > Flac.MidSide || _lpcType > Lpc.TypeCholesky)
            throw FFmpegException.InvalidArgument("flac encoder option out of range");

        if (_lpcType == Lpc.TypeNone) _minOrder = _maxOrder = 0;
        else if (_lpcType == Lpc.TypeFixed)
        {
            _minOrder = Math.Min(_minOrder, MaxFixedOrder);
            _maxOrder = Math.Min(_maxOrder, MaxFixedOrder);
        }
        else _minOrder = Math.Max(_minOrder, Lpc.MinOrder);
        if (_maxOrder < _minOrder) throw FFmpegException.InvalidArgument($"invalid prediction orders: min={_minOrder} max={_maxOrder}");

        if (Par.FrameSize > 0)
        {
            if (Par.FrameSize is < Flac.MinBlockSize or > Flac.MaxBlockSize) throw FFmpegException.InvalidArgument($"invalid block size: {Par.FrameSize}");
        }
        else Par.FrameSize = SelectBlockSize(freq, level < 3 ? 27 : 105);
        _maxBlockSize = Par.FrameSize;
        _maxFrameSize = GetMaxFrameSize(Par.FrameSize);
        Par.ExtraData = StreamInfo(); // min_framesize is still 0 here
        _minFrameSize = _maxFrameSize;

        _sub = new Subframe[_channels];
        for (int c = 0; c < _channels; c++)
            _sub[c] = new() { Samples = new int[_maxBlockSize + 8], Residual = new int[_maxBlockSize + 8] };
        if (_bps == 32) _samples33 = new long[_maxBlockSize];

        int OrLevel(string name, ReadOnlySpan<int> def)
        {
            int v = Options.GetInt(name, -1);
            return v < 0 ? def[level] : v;
        }
        int Named(string name, int def, params ReadOnlySpan<string> names)
        {
            if (!Options.TryGetValue(name, out var s)) return def;
            int i = names.IndexOf(s);
            return i >= 0 ? i : int.TryParse(s, out int v) ? v : throw FFmpegException.InvalidArgument($"invalid value '{s}' for {name}");
        }
    }

    private static int SelectBlockSize(int rate, int blockTimeMs)
    {
        int target = rate * blockTimeMs / 1000, best = Flac.BlockSizes[1];
        foreach (int b in Flac.BlockSizes) if (target >= b && b > best) best = b;
        return best;
    }

    private int GetMaxFrameSize(int blockSize)
    {
        int count = 16 + _channels * ((7 + _bps + 7) / 8);
        count += _channels == 2 ? ((2 * _bps + 1) * blockSize + 7) / 8 : (_channels * _bps * blockSize + 7) / 8;
        return count + 2;
    }

    private byte[] StreamInfo()
    {
        var h = new byte[Flac.StreamInfoSize];
        var w = new BitWriter(h);
        w.Write(16, (uint)_maxBlockSize);
        w.Write(16, (uint)_maxBlockSize);
        w.Write(24, (uint)_minFrameSize);
        w.Write(24, (uint)_maxFrameSize);
        w.Write(20, (uint)_sampleRate);
        w.Write(3, (uint)(_channels - 1));
        w.Write(5, (uint)(_bps - 1));
        w.WriteLong(36, (ulong)_sampleCount & 0xFFFFFFFFF);
        w.Flush();
        _md5Sum.CopyTo(h, 18);
        return h;
    }

    protected override void Encode(Frame f)
    {
        int n = f.SampleCount;
        if (n > _maxBlockSize || f.SampleFormat != Par.SampleFormat || f.ChannelLayout.Channels != _channels || n == 0)
            throw FFmpegException.InvalidArgument("frame does not match the flac encoder configuration");
        if (n < _blockSize) _maxFrameSize = GetMaxFrameSize(n);
        InitFrame(n);
        CopySamples(f.AudioData(0));
        ChannelDecorrelation();
        RemoveWastedBits();
        long bytes = EncodeFrame();
        if (bytes > _maxFrameSize)
        {
            _verbatimOnly = true;
            bytes = EncodeFrame();
        }
        var pkt = NewPacket();
        int size = WriteFrame(pkt.Alloc(checked((int)bytes)));
        pkt.Shrink(size);
        _frameCount++;
        _sampleCount += n;
        UpdateMd5(f.AudioData(0));
        _maxEncodedFrameSize = Math.Max(_maxEncodedFrameSize, size);
        _minFrameSize = Math.Min(_minFrameSize, size);
        pkt.Pts = pkt.Dts = f.Pts;
        pkt.Duration = MathUtil.RescaleQ(n, new(1, _sampleRate), TimeBase);
        if (f.Pts != FFConst.NoPts) _nextPts = f.Pts + pkt.Duration;
        pkt.Flags = PacketFlags.Key;
        Output(pkt);
    }

    /// <summary>End of stream: an empty packet carries the final STREAMINFO.</summary>
    protected override void Drain()
    {
        if (_flushed) return;
        _flushed = true;
        _maxFrameSize = _maxEncodedFrameSize;
        _md5.GetHashAndReset(_md5Sum);
        Par.ExtraData = StreamInfo();
        var pkt = NewPacket();
        pkt.Alloc(0);
        pkt.SideData = [new SideData(1, Par.ExtraData)];
        pkt.Pts = pkt.Dts = _nextPts;
        pkt.Flags = PacketFlags.Key;
        Output(pkt);
    }

    protected override void Dispose(bool disposing)
    {
        _md5.Dispose();
        base.Dispose(disposing);
    }

    private void InitFrame(int n)
    {
        _blockSize = n;
        int i = Flac.BlockSizes.IndexOf(n);
        (_bsCode0, _bsCode1) = i >= 0 ? (i, 0) : (n <= 256 ? 6 : 7, n - 1);
        foreach (var s in _sub)
        {
            s.Wasted = 0;
            s.Obits = _bps;
            s.CodingMode = _bps > 16 ? Rice2 : Rice;
        }
        _verbatimOnly = false;
    }

    private void CopySamples(ReadOnlySpan<byte> src)
    {
        if (_channels == 2)
        {
            Span<int> l = _sub[0].Samples.AsSpan(0, _blockSize), r = _sub[1].Samples.AsSpan(0, _blockSize);
            if (_bps == 16) FlacEncDsp.Deinterleave16(src, l, r); else FlacEncDsp.Deinterleave32(src, l, r, 32 - _bps);
            return;
        }
        int bytes = _bps == 16 ? 2 : 4, step = bytes * _channels;
        for (int c = 0; c < _channels; c++)
        {
            var d = _sub[c].Samples.AsSpan(0, _blockSize);
            var s = src[(c * bytes)..];
            if (bytes == 2) for (int i = 0; i < d.Length; i++) d[i] = BinaryPrimitives.ReadInt16LittleEndian(s[(i * step)..]);
            else for (int i = 0; i < d.Length; i++) d[i] = BinaryPrimitives.ReadInt32LittleEndian(s[(i * step)..]) >> (32 - _bps);
        }
    }

    private void ChannelDecorrelation()
    {
        _chMode = Flac.IndependentMode;
        if (_channels != 2) return;
        Span<int> l = _sub[0].Samples.AsSpan(0, _blockSize), r = _sub[1].Samples.AsSpan(0, _blockSize);
        _chMode = _chModeOption >= 0 ? _chModeOption : EstimateStereoMode(l, r, (1 << _sub[0].CodingMode) - 2);
        if (_chMode == Flac.IndependentMode) return;
        if (_bps == 32)
        {
            var side = _samples33.AsSpan(0, _blockSize);
            for (int i = 0; i < side.Length; i++)
            {
                long a = l[i], b = r[i];
                if (_chMode == Flac.MidSide) l[i] = (int)((a + b) >> 1);
                side[i] = a - b;
            }
        }
        else if (_chMode == Flac.MidSide) FlacEncDsp.MidSide(l, r);
        else if (_chMode == Flac.LeftSide) FlacEncDsp.Difference(l, r, r);
        else FlacEncDsp.Difference(l, r, l);
        _sub[_chMode == Flac.RightSide ? 0 : 1].Obits++;
    }

    private int EstimateStereoMode(ReadOnlySpan<int> l, ReadOnlySpan<int> r, int maxParam)
    {
        Span<ulong> sum = stackalloc ulong[4], score = stackalloc ulong[4];
        sum.Clear();
        FlacEncDsp.StereoSums(l, r, sum, wide: _bps >= 30);
        int n = l.Length;
        for (int i = 0; i < 4; i++)
        {
            int k = OptimalParam(2 * sum[i], n, maxParam);
            sum[i] = RiceCount(2 * sum[i], n, k);
        }
        score[0] = sum[0] + sum[1];
        score[1] = sum[0] + sum[3];
        score[2] = sum[1] + sum[3];
        score[3] = sum[2] + sum[3];
        int best = 0;
        for (int i = 1; i < 4; i++) if (score[i] < score[best]) best = i;
        return best;
    }

    private void RemoveWastedBits()
    {
        foreach (var s in _sub)
        {
            var d = s.Samples.AsSpan(0, _blockSize);
            int wasted;
            if (s.Obits > 32)
            {
                long v = 0;
                var w = _samples33.AsSpan(0, _blockSize);
                foreach (long x in w) { v |= x; if ((v & 1) != 0) break; }
                if (v == 0 || (v & 1) != 0) return; // like C: gives up on the remaining channels too
                wasted = BitOperations.TrailingZeroCount(v);
                for (int i = 0; i < d.Length; i++) d[i] = (int)(w[i] >> wasted);
            }
            else
            {
                int v = 0;
                foreach (int x in d) { v |= x; if ((v & 1) != 0) break; }
                if (v == 0 || (v & 1) != 0) return;
                wasted = BitOperations.TrailingZeroCount(v);
                for (int i = 0; i < d.Length; i++) d[i] >>= wasted;
            }
            s.Wasted = wasted;
            s.Obits -= wasted;
            if (s.Obits <= 17) s.CodingMode = Rice;
        }
    }

    // ---- bit counting and Rice parameter search ----

    /// <summary>rice_encode_count.</summary>
    private static ulong RiceCount(ulong sum, int n, int k) => (ulong)(long)(n * (k + 1)) + ((sum - (ulong)(n >> 1)) >> k);

    private static int OptimalParam(ulong sum, int n, int maxParam)
    {
        if (sum <= (ulong)(n >> 1)) return 0;
        ulong q = (sum - (ulong)(n >> 1)) / (ulong)n;
        return Math.Min(MathUtil.Log2((uint)Math.Min(q, int.MaxValue)), maxParam);
    }

    private ulong SubframeCountExact(Subframe s, int predOrder)
    {
        ulong count = 8 + (ulong)s.Wasted;
        if (s.Type == TypeConstant) return count + (ulong)s.Obits;
        if (s.Type == TypeVerbatim) return count + (ulong)((long)_blockSize * s.Obits);
        count += (ulong)(predOrder * s.Obits);
        if (s.Type == TypeLpc) count += (ulong)(4 + 5 + predOrder * _precision);
        count += 2 + 4;
        int psize = _blockSize >> s.POrder, i = predOrder, end = psize;
        for (int p = 0; p < 1 << s.POrder; p++)
        {
            count += (ulong)s.CodingMode + FlacEncDsp.RiceCountExact(s.Residual.AsSpan(i, end - i), s.Params[p]);
            i = end;
            end = Math.Min(_blockSize, end + psize);
        }
        return count;
    }

    private static int MaxPOrder(int maxPOrder, int n, int order)
    {
        int p = Math.Min(maxPOrder, MathUtil.Log2((uint)(n ^ (n - 1))));
        return order > 0 ? Math.Min(p, MathUtil.Log2((uint)(n / order))) : p;
    }

    /// <summary>find_subframe_rice_params + calc_rice_params.</summary>
    private ulong FindRiceParams(Subframe s, int predOrder)
    {
        int pmin = MaxPOrder(_minPartition, _blockSize, predOrder), pmax = MaxPOrder(_maxPartition, _blockSize, predOrder);
        ulong bits = (ulong)(8 + predOrder * s.Obits + 2 + s.CodingMode);
        if (s.Type == TypeLpc) bits += (ulong)(4 + 5 + predOrder * _precision);

        int kmax = (1 << s.CodingMode) - 2, n = _blockSize, psize = n >> pmax, parts = 1 << pmax;
        var res = s.Residual.AsSpan(0, n);
        int start = predOrder;
        if (_exactRice)
        {
            if (_udata.Length < n) _udata = new uint[Math.Max(n, _maxBlockSize)];
            var u = _udata.AsSpan(0, n);
            for (int i = predOrder; i < n; i++) u[i] = (uint)(res[i] << 1 ^ res[i] >> 31);
            for (int k = 0; k <= kmax; k++)
            {
                start = predOrder;
                for (int i = 0; i < parts; i++)
                {
                    ulong sum = (ulong)((1L + k) * (psize * (i + 1) - start));
                    foreach (uint v in u[start..(psize * (i + 1))]) sum += v >> k;
                    _sums[k * MaxPartitions + i] = sum;
                    start = psize * (i + 1);
                }
            }
        }
        else
            for (int i = 0; i < parts; i++)
            {
                _sums[i] = FlacEncDsp.ZigZagSum(res[start..(psize * (i + 1))]);
                start = psize * (i + 1);
            }

        ulong best = pmax == pmin ? ulong.MaxValue : uint.MaxValue;
        bool any = false;
        for (int p = pmax; ; p--)
        {
            ulong b = OptimalRiceParams(p, n, predOrder, kmax);
            // C initialises bits[pmin] with UINT32_MAX and compares with bits[opt_porder]; opt_porder starts as pmin
            if (b < best || pmax == pmin)
            {
                best = b;
                any = true;
                s.POrder = p;
                (s.Params, _tmpParams) = (_tmpParams, s.Params);
            }
            if (p == pmin) { if (!any) best = b; break; }
            for (int k = 0; k <= (_exactRice ? kmax : 0); k++)
            {
                var sums = _sums.AsSpan(k * MaxPartitions, MaxPartitions);
                for (int i = 0; i < 1 << (p - 1); i++) sums[i] = sums[2 * i] + sums[2 * i + 1];
            }
        }
        return bits + best;
    }

    private ulong OptimalRiceParams(int porder, int n, int predOrder, int kmax)
    {
        int parts = 1 << porder, cnt = (n >> porder) - predOrder;
        ulong all = (ulong)(4 * parts);
        var pars = _tmpParams;
        for (int i = 0; i < parts; i++)
        {
            int k = 0;
            if (_exactRice)
            {
                long bestBits = long.MaxValue;
                for (int j = 0; j <= kmax; j++)
                {
                    long b = (long)_sums[j * MaxPartitions + i];
                    if (b < bestBits) (bestBits, k) = (b, j);
                }
                all += _sums[k * MaxPartitions + i];
            }
            else
            {
                k = OptimalParam(_sums[i], cnt, kmax);
                all += RiceCount(_sums[i], cnt, k);
            }
            pars[i] = k;
            cnt = n >> porder;
        }
        return all;
    }

    // ---- prediction ----

    /// <summary>lpc_encode_choose_datapath: false when a residual does not fit (INT32_MIN, INT32_MAX].</summary>
    private bool LpcEncode(Subframe s, int order, ReadOnlySpan<int> coefs, int shift)
    {
        long maxSample = 1L << (s.Obits - 1);
        ulong maxRes = 0;
        for (int i = 0; i < order; i++) maxRes += (ulong)Math.Abs(maxSample * coefs[i]);
        maxRes = (maxRes >> shift) + (ulong)maxSample;
        ReadOnlySpan<int> smp = s.Samples.AsSpan(0, _blockSize);
        var res = s.Residual.AsSpan(0, _blockSize);
        coefs = coefs[..order];
        if (s.Obits > 32) return FlacEncDsp.LpcEncodeLimited(res, _samples33.AsSpan(0, _blockSize), coefs, shift);
        if (maxRes > int.MaxValue) return FlacEncDsp.LpcEncodeLimited(res, smp, coefs, shift);
        if (s.Obits + _precision + MathUtil.Log2((uint)order) <= 32) FlacEncDsp.LpcEncode16(res, smp, coefs, shift);
        else FlacEncDsp.LpcEncode32(res, smp, coefs, shift);
        return true;
    }

    private bool FixedEncode(Subframe s, int order, bool limited)
    {
        var res = s.Residual.AsSpan(0, _blockSize);
        if (s.Obits == 33) return FlacEncDsp.FixedEncodeLimited(res, _samples33.AsSpan(0, _blockSize), order);
        ReadOnlySpan<int> smp = s.Samples.AsSpan(0, _blockSize);
        if (limited) return FlacEncDsp.FixedEncodeLimited(res, smp, order);
        FlacEncDsp.FixedEncode(res, smp, order);
        return true;
    }

    private ulong Verbatim(Subframe s)
    {
        s.Type = s.TypeCode = TypeVerbatim;
        if (s.Obits <= 32) s.Samples.AsSpan(0, _blockSize).CopyTo(s.Residual);
        return SubframeCountExact(s, 0);
    }

    /// <summary>encode_residual_ch: chooses the predictor and returns the exact subframe size in bits.</summary>
    private ulong EncodeResidual(Subframe s)
    {
        int n = _blockSize;
        var smp = s.Samples.AsSpan(0, n);
        bool constant = s.Obits > 32 ? !_samples33.AsSpan(0, n).ContainsAnyExcept(_samples33[0]) : !smp.ContainsAnyExcept(smp[0]);
        if (constant)
        {
            s.Type = s.TypeCode = TypeConstant;
            if (s.Obits <= 32) s.Residual[0] = smp[0];
            return SubframeCountExact(s, 0);
        }
        if (_verbatimOnly || n < 5) return Verbatim(s);

        s.Type = TypeFixed;
        if (_lpcType is Lpc.TypeNone or Lpc.TypeFixed || n <= _maxOrder)
        {
            int max = Math.Min(_maxOrder, MaxFixedOrder), opt = 0;
            Span<ulong> bits = stackalloc ulong[MaxFixedOrder + 1];
            bits.Fill(NoBits);
            for (int i = _minOrder; i <= max; i++)
            {
                if (!FixedEncode(s, i, s.Obits + i >= 32)) continue;
                bits[i] = FindRiceParams(s, i);
                if (bits[i] < bits[opt]) opt = i;
            }
            if (opt == 0 && bits[0] == NoBits) return Verbatim(s);
            s.Order = opt;
            s.TypeCode = s.Type | opt;
            if (opt != max)
            {
                FixedEncode(s, opt, s.Obits + Math.Max(max + 1, _minOrder) >= 32);
                FindRiceParams(s, opt);
            }
            return SubframeCountExact(s, opt);
        }

        s.Type = TypeLpc;
        if (s.Obits == 33) for (int i = 0; i < n; i++) smp[i] = (int)(_samples33[i] >> 1); // the LSB is dropped for the analysis only
        int order = _lpc.CalcCoefs(smp, _minOrder, _maxOrder, _precision, _coefs, _shift, _orderMethod, 0, 15, 0);
        order = SearchOrder(s, order);
        if (_multiDimQuant) QuantSearch(s, order);

        s.Order = order;
        s.TypeCode = s.Type | (order - 1);
        s.Shift = _shift[order - 1];
        _coefs.AsSpan((order - 1) * Lpc.MaxOrder, order).CopyTo(s.Coefs);
        if (!LpcEncode(s, order, s.Coefs, s.Shift)) return Verbatim(s);
        FindRiceParams(s, order);
        return SubframeCountExact(s, order);
    }

    /// <summary>Size in bits with the predictor of order i + 1, or null if it cannot be used.</summary>
    private bool TryOrder(Subframe s, int i, out ulong bits)
    {
        bits = NoBits;
        if (!LpcEncode(s, i + 1, _coefs.AsSpan(i * Lpc.MaxOrder, i + 1), _shift[i])) return false;
        bits = FindRiceParams(s, i + 1);
        return true;
    }

    private int SearchOrder(Subframe s, int estimated)
    {
        int min = _minOrder, max = _maxOrder, opt;
        switch (_orderMethod)
        {
            case Lpc.Order2Level or Lpc.Order4Level or Lpc.Order8Level:
            {
                int levels = 1 << _orderMethod, order = -1;
                ulong best = NoBits;
                opt = max - 1;
                for (int i = levels - 1; i >= 0; i--)
                {
                    int last = order;
                    order = Math.Clamp(min + (max - min + 1) * (i + 1) / levels - 1, min - 1, max - 1);
                    if (order == last || !TryOrder(s, order, out ulong b)) continue;
                    if (b < best) (best, opt) = (b, order);
                }
                return opt + 1;
            }
            case Lpc.OrderSearch:
            {
                ulong best = NoBits;
                opt = 0;
                for (int i = min - 1; i < max; i++)
                    if (TryOrder(s, i, out ulong b) && (b < best || i == 0 && b < NoBits)) (best, opt) = (b, i);
                return opt + 1;
            }
            case Lpc.OrderLog:
            {
                Span<ulong> bits = stackalloc ulong[Lpc.MaxOrder];
                bits.Fill(ulong.MaxValue);
                opt = min - 1 + (max - min) / 3;
                for (int step = 16; step > 0; step >>= 1)
                {
                    int last = opt;
                    for (int i = last - step; i <= last + step; i += step)
                    {
                        if (i < min - 1 || i >= max || bits[i] < uint.MaxValue) continue;
                        if (!TryOrder(s, i, out ulong b)) continue;
                        bits[i] = b;
                        if (b < bits[opt]) opt = i;
                    }
                }
                return opt + 1;
            }
            default: return estimated;
        }
    }

    private void QuantSearch(Subframe s, int order)
    {
        int all = 1, qmax = (1 << (_precision - 1)) - 1;
        for (int i = 0; i < order; i++) all *= 3;
        long best = long.MaxValue;
        Span<int> trial = stackalloc int[Lpc.MaxOrder];
        trial.Clear();
        var coefs = _coefs.AsSpan((order - 1) * Lpc.MaxOrder, Lpc.MaxOrder);
        bool improved;
        do
        {
            improved = false;
            for (int step = 0; step < all; step++)
            {
                int tmp = step, changed = 0;
                for (int i = 0; i < order; i++)
                {
                    int diff = (tmp + 1) % 3 - 1;
                    trial[i] = Math.Clamp(coefs[i] + diff, -qmax, qmax);
                    tmp /= 3;
                    if (diff != 0) changed++;
                }
                if (changed > 8 || !LpcEncode(s, order, trial, _shift[order - 1])) continue;
                long score = (long)FindRiceParams(s, order);
                if (score >= best) continue;
                best = score;
                trial[..order].CopyTo(coefs);
                improved = true;
            }
        } while (improved);
    }

    // ---- bitstream ----

    private static int Utf8Length(uint v) => v < 0x80 ? 1 : (BitOperations.Log2(v) + 4) / 5;

    private long EncodeFrame()
    {
        ulong count = 32 + (ulong)Utf8Length((uint)_frameCount) * 8;
        if (_bsCode0 == 6) count += 8; else if (_bsCode0 == 7) count += 16;
        count += _srCode0 == 12 ? 8u : _srCode0 > 12 ? 16u : 0;
        count += 8;
        foreach (var s in _sub) count += EncodeResidual(s);
        return (long)((count + 7 & ~7UL) + 16) >> 3;
    }

    private int WriteFrame(Span<byte> dst)
    {
        var w = new BitWriter(dst);
        w.Write(16, 0xFFF8);
        w.Write(4, (uint)_bsCode0);
        w.Write(4, (uint)_srCode0);
        w.Write(4, (uint)(_chMode == Flac.IndependentMode ? _channels - 1 : _chMode + Flac.MaxChannels - 1));
        w.Write(3, (uint)_bpsCode);
        w.Write(1, 0);
        uint val = (uint)_frameCount;
        int len = Utf8Length(val);
        if (len == 1) w.Write(8, val);
        else
        {
            int shift = (len - 1) * 6;
            w.Write(8, (byte)(256 - (256 >> len) | (int)(val >> shift)));
            while (shift >= 6) { shift -= 6; w.Write(8, 0x80 | val >> shift & 0x3F); }
        }
        if (_bsCode0 == 6) w.Write(8, (uint)_bsCode1); else if (_bsCode0 == 7) w.Write(16, (uint)_bsCode1);
        if (_srCode0 == 12) w.Write(8, (uint)_srCode1); else if (_srCode0 > 12) w.Write(16, (uint)_srCode1);
        w.Flush();
        w.Write(8, Crc.Crc8Atm.Update(0, dst[..w.BytesWritten]));
        foreach (var s in _sub) WriteSubframe(ref w, s);
        w.Flush();
        uint crc = Crc.Crc16Ansi.Update(0, dst[..w.BytesWritten]);
        w.Write(8, crc & 0xFF); // av_crc's state is byte swapped
        w.Write(8, crc >> 8 & 0xFF);
        w.Flush();
        return w.BytesWritten;
    }

    private void WriteSubframe(ref BitWriter w, Subframe s)
    {
        w.Write(1, 0);
        w.Write(6, (uint)s.TypeCode);
        w.WriteBit(s.Wasted != 0);
        if (s.Wasted > 0) w.Write(s.Wasted, 1);
        var res = s.Residual.AsSpan(0, _blockSize);
        var wide = s.Obits == 33 ? _samples33.AsSpan(0, _blockSize) : default;
        int warm = s.Type switch { TypeConstant => 1, TypeVerbatim => _blockSize, _ => s.Order };
        const ulong mask33 = (1UL << 33) - 1;
        if (s.Obits == 33) for (int i = 0; i < warm; i++) w.WriteLong(33, (ulong)wide[i] & mask33);
        else foreach (int v in res[..warm]) w.WriteSigned(s.Obits, v);
        if (s.Type is TypeConstant or TypeVerbatim) return;

        if (s.Type == TypeLpc)
        {
            w.Write(4, (uint)(_precision - 1));
            w.WriteSigned(5, s.Shift);
            for (int i = 0; i < s.Order; i++) w.WriteSigned(_precision, s.Coefs[i]);
        }
        w.Write(2, (uint)(s.CodingMode - 4));
        w.Write(4, (uint)s.POrder);
        int psize = _blockSize >> s.POrder, start = s.Order, end = psize;
        var bw = w;
        for (int p = 0; p < 1 << s.POrder; p++)
        {
            int k = s.Params[p];
            bw.Write(s.CodingMode, (uint)k);
            foreach (int r in res[start..end])
            {
                uint v = (uint)(r << 1 ^ r >> 31), e = (v >> k) + 1;
                while (e > 31) { bw.Write(31, 0); e -= 31; }
                if (e + (uint)k <= 32) bw.Write((int)e + k, 1u << k | v & ((1u << k) - 1));
                else
                {
                    bw.Write((int)e, 1);
                    bw.Write(k, v & ((1u << k) - 1));
                }
            }
            start = end;
            end = Math.Min(_blockSize, end + psize);
        }
        w = bw;
    }

    private void UpdateMd5(ReadOnlySpan<byte> samples)
    {
        if (_bps != 24) { _md5.AppendData(samples); return; }
        int n = samples.Length / 4;
        if (_md5Buffer.Length < n * 3) _md5Buffer = new byte[_maxBlockSize * _channels * 3];
        FlacEncDsp.Pack24(samples, _md5Buffer.AsSpan(0, n * 3));
        _md5.AppendData(_md5Buffer.AsSpan(0, n * 3));
    }
}
