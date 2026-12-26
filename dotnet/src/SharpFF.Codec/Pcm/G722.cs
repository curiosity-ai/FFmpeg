// Port of libavcodec/g722.c, g722dsp.c, g722dec.c and g722enc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Codec.Pcm;

internal struct G722Band
{
    public int Predictor, ScaleFactor;
    private int _sZero, _part0, _part1, _prevReconst, _pole0, _pole1, _logFactor;
    // the zero section: six coefficients and past differences (the last two lanes stay unused)
    private Vector256<int> _diff, _zero;

    private static ReadOnlySpan<short> InvLog2 =>
    [
        2048, 2093, 2139, 2186, 2233, 2282, 2332, 2383, 2435, 2489, 2543, 2599, 2656, 2714, 2774, 2834,
        2896, 2960, 3025, 3091, 3158, 3228, 3298, 3371, 3444, 3520, 3597, 3676, 3756, 3838, 3922, 4008,
    ];
    public static ReadOnlySpan<short> HighInvQuant => [-926, -202, 926, 202];
    private static ReadOnlySpan<short> LowLogStep => [-60, 3042, 1198, 538, 334, 172, 58, -30, 3042, 1198, 538, 334, 172, 58, -30, -60];
    public static ReadOnlySpan<short> LowInvQuant4 => [0, -2557, -1612, -1121, -786, -530, -323, -150, 2557, 1612, 1121, 786, 530, 323, 150, 0];
    public static ReadOnlySpan<short> LowInvQuant5 =>
    [
        -35, -35, -2919, -2195, -1765, -1458, -1219, -1023, -858, -714, -587, -473, -370, -276, -190, -110,
        2919, 2195, 1765, 1458, 1219, 1023, 858, 714, 587, 473, 370, 276, 190, 110, 35, -35,
    ];
    public static ReadOnlySpan<short> LowInvQuant6 =>
    [
        -17, -17, -17, -17, -3101, -2738, -2376, -2088, -1873, -1689, -1535, -1399, -1279, -1170, -1072, -982,
        -899, -822, -750, -682, -618, -558, -501, -447, -396, -347, -300, -254, -211, -170, -130, -91,
        3101, 2738, 2376, 2088, 1873, 1689, 1535, 1399, 1279, 1170, 1072, 982, 899, 822, 750, 682,
        618, 558, 501, 447, 396, 347, 300, 254, 211, 170, 130, 91, 54, 17, -54, -17,
    ];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Clip16(int v) => Math.Clamp(v, short.MinValue, short.MaxValue);

    private void Adapt(int diff)
    {
        int part = _sZero + diff < 0 ? 1 : 0, sg0 = part != _part0 ? 1 : -1, sg1 = part == _part1 ? 1 : -1;
        (_part1, _part0) = (_part0, part);
        _pole1 = Math.Clamp((sg0 * Math.Clamp(_pole0, -8191, 8191) >> 5) + sg1 * 128 + (_pole1 * 127 >> 7), -12288, 12288);
        int limit = 15360 - _pole1;
        _pole0 = Math.Clamp(-192 * sg0 + (_pole0 * 255 >> 8), -limit, limit);

        var scale = Vector256.Create(diff != 0 ? 128 : 0);
        var negative = (_diff ^ Vector256.Create(diff)) >> 31;
        _zero = (_zero * 255 >> 8) + ((scale ^ negative) - negative);
        _diff = (Vector256.Shuffle(_diff, Vector256.Create(0, 0, 1, 2, 3, 4, 6, 6)) & Vector256.Create(0, -1, -1, -1, -1, -1, 0, 0)) | Vector256.CreateScalar(diff * 2);
        int zero = Vector256.Sum(_diff * _zero >> 15);
        _sZero = zero;

        int reconst = Clip16((Predictor + diff) * 2);
        Predictor = Clip16(zero + (_pole0 * reconst >> 15) + (_pole1 * _prevReconst >> 15));
        _prevReconst = reconst;
    }

    private static int LinearScale(int log)
    {
        int v = InvLog2[log >> 6 & 31], shift = log >> 11;
        return shift < 0 ? v >> -shift : v << shift;
    }

    public void UpdateLow(int code)
    {
        Adapt(ScaleFactor * LowInvQuant4[code] >> 10);
        _logFactor = Math.Clamp((_logFactor * 127 >> 7) + LowLogStep[code], 0, 18432);
        ScaleFactor = LinearScale(_logFactor - (8 << 11));
    }

    public void UpdateHigh(int diff, int code)
    {
        Adapt(diff);
        _logFactor = Math.Clamp((_logFactor * 127 >> 7) + ((code & 1) != 0 ? -214 : 798), 0, 22528);
        ScaleFactor = LinearScale(_logFactor - (10 << 11));
    }
}

/// <summary>History of the 24 tap quadrature mirror filter.</summary>
internal sealed class G722Qmf
{
    private readonly short[] _prev = new short[1024];
    private int _pos = 22;

    public (int X0, int X1) Push(int a, int b)
    {
        if (_pos + 2 > _prev.Length)
        {
            _prev.AsSpan(_pos - 22, 22).CopyTo(_prev);
            _pos = 22;
        }
        (_prev[_pos], _prev[_pos + 1]) = ((short)a, (short)b);
        _pos += 2;
        ReadOnlySpan<short> s = _prev.AsSpan(_pos - 24, 24);
        if (Avx2.IsSupported)
        {
            var a0 = Vector256.Create(s);
            var a1 = Vector128.Create(s[16..]);
            var p0 = Avx2.MultiplyAddAdjacent(a0, Vector256.Create(0, -11, 0, 53, 0, -156, 0, 362, 0, -805, 0, 3876, 0, 951, 0, -210));
            var q0 = Sse2.MultiplyAddAdjacent(a1, Vector128.Create(0, 32, 0, 12, 0, -11, 0, 3));
            var p1 = Avx2.MultiplyAddAdjacent(a0, Vector256.Create(3, 0, -11, 0, 12, 0, 32, 0, -210, 0, 951, 0, 3876, 0, -805, 0));
            var q1 = Sse2.MultiplyAddAdjacent(a1, Vector128.Create(362, 0, -156, 0, 53, 0, -11, 0));
            return (Vector128.Sum(p0.GetLower() + p0.GetUpper() + q0), Vector128.Sum(p1.GetLower() + p1.GetUpper() + q1));
        }
        return (s[1] * -11 + s[3] * 53 + s[5] * -156 + s[7] * 362 + s[9] * -805 + s[11] * 3876 + s[13] * 951 + s[15] * -210 + s[17] * 32 + s[19] * 12 + s[21] * -11 + s[23] * 3,
            s[0] * 3 + s[2] * -11 + s[4] * 12 + s[6] * 32 + s[8] * -210 + s[10] * 951 + s[12] * 3876 + s[14] * -805 + s[16] * 362 + s[18] * -156 + s[20] * 53 + s[22] * -11);
    }
}

public sealed class G722Decoder : Decoder
{
    private G722Band _low = new() { ScaleFactor = 8 }, _high = new() { ScaleFactor = 2 };
    private readonly G722Qmf _qmf = new();
    private readonly int _skip;

    public G722Decoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        Par.ChannelLayout = ChannelLayout.Mono;
        Par.SampleFormat = SampleFormat.S16;
        if (Par.SampleRate == 0) Par.SampleRate = 16000;
        _skip = 8 - Math.Clamp(o.GetInt("bits_per_codeword", 8), 6, 8);
    }

    protected override void Decode(Packet pkt)
    {
        var src = pkt.Data;
        if (src.IsEmpty) return;
        var f = NewFrame();
        f.AllocAudio(SampleFormat.S16, Par.ChannelLayout, checked(src.Length * 2), Par.SampleRate);
        var dst = f.AudioData(0);
        var table = _skip switch { 0 => G722Band.LowInvQuant6, 1 => G722Band.LowInvQuant5, _ => G722Band.LowInvQuant4 };
        for (int i = 0; i < src.Length; i++)
        {
            int high = src[i] >> 6, low = (src[i] & 63) >> _skip;
            int rlow = Math.Clamp((_low.ScaleFactor * table[low] >> 10) + _low.Predictor, -16384, 16383);
            _low.UpdateLow(low >> (2 - _skip));
            int dhigh = _high.ScaleFactor * G722Band.HighInvQuant[high] >> 10;
            int rhigh = Math.Clamp(dhigh + _high.Predictor, -16384, 16383);
            _high.UpdateHigh(dhigh, high);
            var (x0, x1) = _qmf.Push(rlow + rhigh, rlow - rhigh);
            var d = dst.Slice(i * 4, 4);
            BinaryPrimitives.WriteInt16LittleEndian(d, (short)Math.Clamp(x0 >> 11, short.MinValue, short.MaxValue));
            BinaryPrimitives.WriteInt16LittleEndian(d[2..], (short)Math.Clamp(x1 >> 11, short.MinValue, short.MaxValue));
        }
        SetTiming(f, pkt);
        f.IsKey = true;
        Output(f);
    }
}

public sealed class G722Encoder : Encoder
{
    private G722Band _low = new() { ScaleFactor = 8 }, _high = new() { ScaleFactor = 2 };
    private readonly G722Qmf _qmf = new();
    private readonly int _trellis;
    private readonly Search? _searchLow, _searchHigh;

    private static ReadOnlySpan<short> LowQuant =>
        [35, 72, 110, 150, 190, 233, 276, 323, 370, 422, 473, 530, 587, 650, 714, 786, 858, 940, 1023, 1121, 1219, 1339, 1458, 1612, 1765, 1980, 2195, 2557, 2919, 0, 0, 0, 0];

    public G722Encoder(CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o)
    {
        if (Par.ChannelLayout.Channels != 1) throw SharpFFException.InvalidArgument("Only mono is supported");
        _trellis = Math.Clamp(o.GetInt("trellis", 0), 0, 16);
        if (_trellis > 0) (_searchLow, _searchHigh) = (new(1 << _trellis), new(1 << _trellis));
        Par.CodecId = CodecId.Adpcm_g722;
        Par.SampleFormat = SampleFormat.S16;
        int size = Par.FrameSize;
        Par.BitRate = AudioUtil.BitRateOption(o);
        Par.FrameSize = size <= 0 ? 320 : size == 1 ? 2 : Math.Min(size & ~1, 32768);
        Par.InitialPadding = 22;
        Par.BitsPerCodedSample = AudioUtil.BitsPerSample(CodecId.Adpcm_g722);
    }

    private static int EncodeLow(in G722Band s, int x)
    {
        int diff = Math.Clamp(x - s.Predictor, short.MinValue, short.MaxValue), limit = (diff ^ diff >> 31) + 1 << 10, i = 0;
        if (limit > LowQuant[8] * s.ScaleFactor) i = 9;
        while (i < 29 && limit > LowQuant[i] * s.ScaleFactor) i++;
        return (diff < 0 ? i < 2 ? 63 : 33 : 61) - i;
    }

    private static int EncodeHigh(in G722Band s, int x)
    {
        int diff = Math.Clamp(x - s.Predictor, short.MinValue, short.MaxValue);
        return ((diff ^ diff >> 31) < 141 * s.ScaleFactor >> 8 ? 1 : 0) + (diff >= 0 ? 2 : 0);
    }

    private struct Node { public G722Band State; public uint Ssd; public int Path; }

    /// <summary>The survivors of one sub-band: a heap ordered by error, and the codes that led to them.</summary>
    private sealed class Search(int frontier)
    {
        public const int FreezeInterval = 128;
        private readonly Node[] _pool = new Node[2 * frontier];
        private int[] _heap = new int[frontier], _next = new int[frontier]; // indexes in _pool
        private readonly (int Value, int Prev)[] _paths = new (int, int)[frontier * FreezeInterval];
        private int _count, _nextCount, _filled, _pathCount, _free;

        public int Count => _count;
        public ref readonly Node this[int i] => ref _pool[_heap[i]];
        public ref G722Band State(int node) => ref _pool[node].State;
        public ref readonly (int Value, int Prev) Path(int i) => ref _paths[i];

        public void Start(in G722Band band)
        {
            _pathCount = 0;
            _heap[0] = frontier;
            _count = 1;
            _pool[frontier] = new() { State = band };
        }

        public void BeginStep(int i) => (_nextCount, _filled, _free) = (0, 0, frontier * (i & 1));

        /// <summary>STORE_NODE: keeps a candidate if it is good enough; its state still has to be updated.</summary>
        public bool Store(in Node cur, int error, int value, out int node)
        {
            node = 0;
            uint ssd = cur.Ssd + (uint)(error * error);
            if (ssd < cur.Ssd) return false;
            int pos;
            if (_filled < frontier)
            {
                pos = _filled++;
                _nextCount++;
                node = _next[pos] = _free++;
                _pool[node].Path = _pathCount++;
            }
            else
            {
                // try to replace one of the leaves, not always the same one
                pos = (frontier >> 1) + (_filled & (frontier >> 1) - 1);
                node = _next[pos];
                if (ssd >= _pool[node].Ssd) return false;
                _filled++;
            }
            ref var n = ref _pool[node];
            (n.Ssd, n.State) = (ssd, cur.State);
            _paths[n.Path] = (value, cur.Path);
            while (pos > 0)
            {
                int parent = pos - 1 >> 1;
                if (_pool[_next[parent]].Ssd <= ssd) break;
                (_next[parent], _next[pos]) = (_next[pos], _next[parent]);
                pos = parent;
            }
            return true;
        }

        public void EndStep()
        {
            (_heap, _next, _count) = (_next, _heap, _nextCount);
            uint best = this[0].Ssd;
            if (best <= 1 << 16) return;
            for (int k = 0; k < _count; k++) _pool[_heap[k]].Ssd -= best;
        }

        public void Freeze() => (_pathCount, _count) = (0, 1);
    }

    /// <summary>g722_encode_trellis.</summary>
    private void EncodeTrellis(Span<byte> dst, ReadOnlySpan<byte> src)
    {
        Search low = _searchLow!, high = _searchHigh!;
        int frontier = 1 << _trellis, froze = -1;
        low.Start(_low);
        high.Start(_high);
        for (int i = 0; i < dst.Length; i++)
        {
            low.BeginStep(i);
            high.BeginStep(i);
            var (x0, x1) = _qmf.Push(BinaryPrimitives.ReadInt16LittleEndian(src[(4 * i)..]), BinaryPrimitives.ReadInt16LittleEndian(src[(4 * i + 2)..]));
            int xlow = x0 + x1 >> 14, xhigh = x0 - x1 >> 14;
            for (int j = 0; j < low.Count; j++)
            {
                // only k >> 2 affects the future state, so other steps than 4 are useless
                int range = j < frontier / 2 ? 4 : 0;
                ref readonly var cur = ref low[j];
                int code = EncodeLow(cur.State, xlow);
                for (int k = code - range; k <= code + range && k <= 63; k += 4)
                {
                    if (k < 0) continue;
                    int decoded = Math.Clamp((cur.State.ScaleFactor * G722Band.LowInvQuant6[k] >> 10) + cur.State.Predictor, -16384, 16383);
                    if (low.Store(cur, xlow - decoded, k, out int n)) low.State(n).UpdateLow(k >> 2);
                }
            }
            for (int j = 0; j < high.Count; j++)
            {
                ref readonly var cur = ref high[j];
                for (int k = 0; k < 4; k++)
                {
                    int diff = cur.State.ScaleFactor * G722Band.HighInvQuant[k] >> 10, decoded = Math.Clamp(diff + cur.State.Predictor, -16384, 16383);
                    if (high.Store(cur, xhigh - decoded, k, out int n)) high.State(n).UpdateHigh(diff, k);
                }
            }
            low.EndStep();
            high.EndStep();
            if (i != froze + Search.FreezeInterval) continue;
            Trace(dst, i, froze);
            froze = i;
            low.Freeze();
            high.Freeze();
        }
        // as in C, whose index is one too high here: the codes since the last freeze are late by one, and the last one is written behind the end
        Trace(dst, dst.Length, froze);
        (_low, _high) = (low[0].State, high[0].State);

        void Trace(Span<byte> dst, int last, int first)
        {
            int l = low[0].Path, h = high[0].Path;
            for (int j = last; j > first; j--)
            {
                var (p, q) = (low.Path(l), high.Path(h));
                if (j < dst.Length) dst[j] = (byte)(q.Value << 6 | p.Value);
                (l, h) = (p.Prev, q.Prev);
            }
        }
    }

    protected override void Encode(Frame f)
    {
        var pkt = NewPacket();
        var src = f.AudioData(0);
        var dst = pkt.Alloc((f.SampleCount + 1) / 2);
        int done = _trellis > 0 ? f.SampleCount / 2 : 0;
        if (_trellis > 0) EncodeTrellis(dst[..done], src);
        for (int i = done; i < dst.Length; i++)
        {
            int a = BinaryPrimitives.ReadInt16LittleEndian(src[(4 * i)..]), b = 2 * i + 1 < f.SampleCount ? BinaryPrimitives.ReadInt16LittleEndian(src[(4 * i + 2)..]) : a;
            var (x0, x1) = _qmf.Push(a, b);
            int high = EncodeHigh(_high, x0 - x1 >> 14), low = EncodeLow(_low, x0 + x1 >> 14);
            _high.UpdateHigh(_high.ScaleFactor * G722Band.HighInvQuant[high] >> 10, high);
            _low.UpdateLow(low >> 2);
            dst[i] = (byte)(high << 6 | low);
        }
        pkt.Pts = pkt.Dts = f.Pts == FFConst.NoPts ? f.Pts : f.Pts - MathUtil.RescaleQ(Par.InitialPadding, new(1, Par.SampleRate), TimeBase);
        pkt.Flags = PacketFlags.Key;
        pkt.Duration = MathUtil.RescaleQ(f.SampleCount, new(1, Par.SampleRate), TimeBase);
        Output(pkt);
    }
}
