// Port of libavcodec/dcaenc.c, dcaenc.h and dcaadpcm.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Codec.Dca;

/// <summary>DTS core encoder in fixed point: 512 samples per frame, 32 subbands, optional ADPCM.</summary>
internal sealed class DcaEncoder : Encoder
{
    private const int MaxCh = 6, Bands = 32, SubSamples = 16, FrameSamples = 512, LfeSamples = 8, AuBands = 25, CodeBooks = 10, SnrFudge = 128, Used1Abits = 1, Used26Abits = 4;

    internal static readonly int[] Rates = [8000, 16000, 32000, 11025, 22050, 44100, 12000, 24000, 48000];
    internal static readonly ChannelLayout[] Layouts = [.. new ulong[] { 4, 3, 0x603, 0x607, 0x60f }.Select(ChannelLayout.FromMask)];
    private static ReadOnlySpan<byte> RateCodes => [1, 2, 3, 6, 7, 8, 11, 12, 13];
    private static ReadOnlySpan<ushort> Centres => [50, 150, 250, 350, 450, 570, 700, 840, 1000, 1170, 1370, 1600, 1850, 2150, 2500, 2900, 3400, 4000, 4800, 5800, 7000, 8500, 10500, 13500, 17000];
    private static ReadOnlySpan<ushort> Erb => [80, 100, 100, 100, 110, 120, 140, 150, 160, 190, 210, 240, 280, 320, 380, 450, 550, 700, 900, 1100, 1300, 1800, 2500, 3500, 4500];
    private static ReadOnlySpan<int> StepInvM =>
    [
        0, 1342177360, 2147483647, 1342177360, 1819901661, 2147483647, 1278263843, 1579032492, 1412817763, 1220162327, 1118482133, 1917391412, 1766017772, 1525212826,
        1290553940, 2097179000, 1677683200, 1497972244, 1310893147, 1165354136, 1748031204, 1542092044, 1636178017, 1636178017, 1636178017, 1636178017, 1636178017,
    ];
    private static ReadOnlySpan<byte> StepInvE => [0, 21, 21, 20, 20, 20, 19, 19, 18, 17, 16, 16, 15, 14, 13, 13, 12, 11, 10, 9, 9, 8, 7, 6, 5, 4, 3];
    private static ReadOnlySpan<int> ScaleInvM =>
    [
        2147483647, 2147483647, 2147483647, 2147483647, 2147483647, 2147483647, 1431655765, 1431655765, 1431655765, 2147483647, 2147483647, 1717986918, 1431655765, 1227133513, 1227133513, 2147483647,
        1717986918, 1561806289, 1431655765, 1227133513, 2147483647, 1908874353, 1717986918, 1493901668, 1321528398, 1145324612, 2021161080, 1808407282, 1561806289, 1374389534, 1227133513, 2147483647,
        1908874353, 1676084798, 1477838209, 1296593900, 1145324612, 2021161080, 1773405851, 1561806289, 1374389534, 1216273924, 2139127680, 1882725390, 1660893697, 1462116526, 1287484341, 1135859119,
        1999112050, 1762037865, 1552982525, 1367551775, 1205604855, 2124660150, 1871509153, 1648443220, 1452459217, 1279990253, 1127704233, 1987368509, 1750814693, 1542632939, 1359099663, 1197398995,
        2109880792, 1858853132, 1638006149, 1443165385, 1271479187, 1120235993, 1973767086, 1739045674, 1532153461, 1349922194, 1189384493, 2095804865, 1846464029, 1626872524, 1433347133, 1262853884,
        1112619678, 1960569045, 1727349015, 1521881227, 1340842289, 1181357555, 2081669156, 1834047752, 1615889229, 1423675973, 1254322457, 1105123583, 1947330755, 1715693602, 1511607799, 1331801790,
        1173384427, 2067616532, 1821667648, 1604980024, 1414066955, 1245861410, 1097665748, 1934193616, 1704119624, 1501412075, 1322817107, 1165466323, 2053666205, 1809379407, 1594151671, 1404526328,
        1237455941, 1090259329, 1921143210, 1692621231, 1491281857, 1313892269, 1157603482, 2039810470, 1797172644, 1583396912, 1395050052, 1229107276, 1082903494, 1082903494, 1082903494, 1082903494,
    ];
    private static ReadOnlySpan<byte> ScaleInvE =>
    [
        1, 1, 2, 2, 2, 2, 2, 2, 2, 3, 3, 3, 3, 3, 3, 4, 4, 4, 4, 4, 5, 5, 5, 5, 5, 5, 6, 6, 6, 6, 6, 7, 7, 7, 7, 7, 7, 8, 8, 8, 8, 8, 9, 9, 9, 9, 9, 9, 10, 10, 10, 10, 10, 11, 11, 11, 11, 11, 11, 12, 12, 12, 12, 12,
        13, 13, 13, 13, 13, 13, 14, 14, 14, 14, 14, 15, 15, 15, 15, 15, 15, 16, 16, 16, 16, 16, 17, 17, 17, 17, 17, 17, 18, 18, 18, 18, 18, 19, 19, 19, 19, 19, 19, 20, 20, 20, 20, 20, 21, 21, 21, 21, 21, 21,
        22, 22, 22, 22, 22, 23, 23, 23, 23, 23, 23, 23, 23, 23,
    ];
    /// <summary>bit_consumption: bits of one subband (16 samples) without Huffman coding.</summary>
    private static ReadOnlySpan<short> PlainBits => [-8, 28, 40, 48, 52, 60, 68, 76, 80, 96, 112, 128, 144, 160, 176, 192, 208, 224, 240, 256, 272, 288, 304, 320, 336, 352, 368];

    private readonly struct SoftFloat(int m, int e)
    {
        public readonly int M = m, E = e;
    }

    private readonly bool _lfe, _adpcm;
    private readonly int _channels, _full, _config, _rateIndex, _bitRateIndex, _frameBits, _frameBytes, _lfeIndex;
    private readonly byte[] _order;
    private readonly int[] _windowCos = new int[512], _bandMatrix = new int[Bands * 32], _bandInterpolation = new int[512], _bandSpectrum = new int[8], _auf = new int[AuBands * 256],
        _cbToAdd = new int[257], _cbToLevel = new int[2048], _lfeFir = new int[512];
    private readonly int[] _quantLevels = new int[27], _stepSize = new int[27];
    private static readonly ushort[] s_quantCode = new ushort[CodeBooks * 7 * 129], s_allocCode = new ushort[5 * 13];
    private static readonly byte[] s_quantLen = new byte[CodeBooks * 7 * 129], s_allocLen = new byte[5 * 13];
    private static readonly int[] s_premultiplied = new int[4096 * 10];
    private readonly MdctInt32 _mdct = new(256, false);

    // Per channel: 512 samples of history followed by the current frame
    private readonly int[][] _pcm = new int[MaxCh][];
    private readonly int[] _subband = new int[MaxCh * Bands * (SubSamples + 4)], _quantized = new int[MaxCh * Bands * SubSamples], _adpcmHistory = new int[MaxCh * Bands * 8];
    private readonly int[] _prediction = new int[MaxCh * Bands], _peak = new int[MaxCh * Bands], _diffPeak = new int[MaxCh * Bands], _abits = new int[MaxCh * Bands], _scale = new int[MaxCh * Bands];
    private readonly SoftFloat[] _quant = new SoftFloat[MaxCh * Bands];
    private readonly int[] _bitAllocationSel = new int[MaxCh], _quantIndexSel = new int[MaxCh * CodeBooks], _downsampledLfe = new int[LfeSamples];
    private readonly int[] _masking = new int[512], _effMasking = new int[256], _bandMasking = new int[Bands], _power = new int[256], _unnorm = new int[256], _data = new int[512], _coeff = new int[256];
    private readonly uint[] _vlcBits = new uint[MaxCh * CodeBooks * 7];
    private readonly int[] _plainBits = new int[MaxCh * CodeBooks];
    private int _lfePeak, _lfeScale, _noise = -2047, _consumed, _consumedAdpcm;
    private SoftFloat _lfeQuant;

    static DcaEncoder()
    {
        int src = 0;
        var table = DcaTables.DcaVlcSrcTables;
        for (int i = 0; i < CodeBooks; i++)
            for (int j = 0; j < DcaTables.DcaQuantIndexGroupSize[i]; j++) Create(table, ref src, DcaTables.DcaBitallocSizes[i], s_quantCode.AsSpan((i * 7 + j) * 129), s_quantLen.AsSpan((i * 7 + j) * 129));
        for (int i = 0; i < 5; i++) Create(table, ref src, 12, s_allocCode.AsSpan(i * 13 + 1), s_allocLen.AsSpan(i * 13 + 1));

        for (int i = 0, id = 0; i < 4096; i++)
            for (int j = 0; j < 4; j++)
                for (int k = j; k < 4; k++) s_premultiplied[id++] = DcaTables.DcaAdpcmVb[i * 4 + j] * DcaTables.DcaAdpcmVb[i * 4 + k] * (j != k ? 2 : 1);

        static void Create(ReadOnlySpan<byte> t, ref int src, int count, Span<ushort> code, Span<byte> len)
        {
            int c = 0;
            for (int i = 0; i < count; i++, src += 2)
            {
                int d = t[src], n = t[src + 1];
                (code[d], len[d]) = ((ushort)((ushort)c >> (16 - n)), (byte)n);
                c += 1 << (16 - n);
            }
        }
    }

    public DcaEncoder(CodecParameters par, Rational timeBase, CodecOptions options) : base(par, timeBase, options)
    {
        if (Par.SampleFormat != SampleFormat.S32) throw SharpFFException.InvalidArgument("the dca encoder accepts s32");
        if (Array.IndexOf(Layouts, Par.ChannelLayout) < 0) throw SharpFFException.InvalidArgument($"channel layout {Par.ChannelLayout} not supported");
        _rateIndex = Array.IndexOf(Rates, Par.SampleRate);
        if (_rateIndex < 0) throw SharpFFException.InvalidArgument($"sample rate {Par.SampleRate} not supported");
        _channels = Par.ChannelLayout.Channels;
        _lfe = _channels == 6;
        _full = _channels - (_lfe ? 1 : 0);
        _config = _channels switch { 1 => 0, 2 => 2, 4 => 8, _ => 9 };
        _order = _config switch { 0 => [0], 2 => [0, 1], 8 => [0, 1, 2, 3], _ => _lfe ? [2, 0, 1, 4, 5] : [2, 0, 1, 3, 4] };
        _lfeIndex = 3;
        _adpcm = options.TryGetValue("dca_adpcm", out var a) && a is "1" or "true" or "yes" or "y" or "on" or "enable" or "enabled";
        long rate = Pcm.AudioUtil.BitRateOption(options, 1411200);
        if (rate is < 32000 or > 3840000) throw SharpFFException.InvalidArgument($"bit rate {rate} not supported");
        while (DcaTables.DcaBitRates[_bitRateIndex] < rate) _bitRateIndex++;
        _frameBits = (int)((rate * 512 + Par.SampleRate - 1) / Par.SampleRate + 31 & ~31);
        if (_frameBits < 132 + (493 + 28 * 32) * _full + (_lfe ? 72 : 0) || _frameBits > 16384 << 3) throw SharpFFException.InvalidArgument($"bit rate {rate} not supported");
        _frameBytes = _frameBits / 8;
        (Par.CodecId, Par.FrameSize, Par.BitRate) = (CodecId.Dts, FrameSamples, rate);

        for (int ch = 0; ch < _channels; ch++) _pcm[ch] = new int[1024];
        Array.Fill(_prediction, -1);
        Array.Fill(_bitAllocationSel, 6);
        for (int i = 0; i < _quantIndexSel.Length; i++) _quantIndexSel[i] = DcaTables.DcaQuantIndexGroupSize[i % CodeBooks];
        for (int i = 0; i < 27; i++) (_quantLevels[i], _stepSize[i]) = ((int)DcaTables.DcaQuantLevels[i], (int)(_bitRateIndex == 3 ? DcaTables.DcaLosslessQuant : DcaTables.DcaLossyQuant)[i]);

        var cos = new int[2048];
        (cos[0], cos[1024]) = (0x7fffffff, -0x7fffffff);
        for (int i = 1; i < 512; i++)
        {
            int v = (int)(0x7fffffff * Math.Cos(Math.PI * i / 1024));
            (cos[i], cos[1024 - i], cos[1024 + i], cos[2048 - i]) = (v, -v, -v, v);
        }
        for (int i = 0; i < 512; i++) _windowCos[i] = 0x3fffffff - (cos[(4 * i + 2) & 2047] >> 1);
        for (int band = 0; band < Bands; band++)
            for (int i = 0; i < 32; i++) _bandMatrix[band * 32 + i] = cos[((2 * band + 1) * (2 * (i + 32) + 1) << 3) & 2047];
        for (int i = 0; i < 2048; i++) _cbToLevel[i] = (int)(0x7fffffff * Exp10(-0.005 * i));
        for (int k = 0; k < 32; k++)
            for (int j = 0; j < 8; j++)
                _lfeFir[64 * j + k] = _lfeFir[64 * (7 - j) + (63 - k)] = (int)(0xffffff800000UL * (double)DcaTables.DcaLfeFir64[8 * k + j]);
        for (int i = 0; i < 512; i++) _bandInterpolation[i] = (int)(0x1000000000UL * DcaTables.DcaFir32bandsNonperfect[i]);
        for (int j = 0; j < AuBands; j++)
            for (int k = 0; k < 256; k++)
            {
                double f = Par.SampleRate * (k + 0.5) / 512;
                _auf[j * 256 + k] = (int)(10 * (Hom(f) + Gamma(j, f)));
            }
        for (int i = 0; i < 256; i++) _cbToAdd[i] = (int)(100 * Math.Log10(1 + Exp10(-0.01 * i)));
        for (int j = 0; j < 8; j++)
        {
            double accum = 0;
            for (int i = 0; i < 512; i++) accum += (double)(DcaTables.DcaFir32bandsNonperfect[i] * ((i & 64) != 0 ? -1 : 1)) * Math.Cos(2 * Math.PI * (i + 0.5 - 256) * (j + 0.5) / 512);
            _bandSpectrum[j] = (int)(200 * Math.Log10(accum));
        }
    }

    private static double Exp10(double x) => Math.Pow(2, 3.32192809488736234787 * x);
    private static double Hom(double f)
    {
        f /= 1000;
        return -3.64 * Math.Pow(f, -0.8) + 6.8 * Math.Exp(-0.6 * (f - 3.4) * (f - 3.4)) - 6.0 * Math.Exp(-0.15 * (f - 8.7) * (f - 8.7)) - 0.0006 * (f * f) * (f * f);
    }

    private static double Gamma(int i, double f)
    {
        double h = (f - Centres[i]) / Erb[i];
        h = 1 + h * h;
        return 20 * Math.Log10(1 / (h * h));
    }

    protected override void Encode(Frame f)
    {
        int n = f.SampleCount;
        if (n is < 1 or > FrameSamples || f.SampleFormat != SampleFormat.S32 || f.ChannelLayout.Channels != _channels)
            throw SharpFFException.InvalidArgument("frame does not match the dca encoder configuration");
        var src = f.AudioData(0);
        for (int ch = 0; ch < _channels; ch++)
        {
            int c = ch < _full ? _order[ch] : _lfeIndex;
            var d = _pcm[ch].AsSpan();
            d[FrameSamples..].CopyTo(d);
            d = d[FrameSamples..];
            d[n..].Clear();
            for (int i = 0; i < n; i++) d[i] = BinaryPrimitives.ReadInt32LittleEndian(src[(4 * (i * _channels + c))..]);
        }
        for (int ch = 0; ch < _full; ch++) SubbandTransform(ch);
        if (_lfe) DownsampleLfe();
        CalcMasking();
        if (_adpcm) AdpcmAnalysis();
        for (int ch = 0; ch < _full; ch++)
            for (int band = 0; band < Bands; band++) _peak[ch * Bands + band] = FindPeak(Sub(ch, band)[4..]);
        if (_lfe) _lfePeak = FindPeak(_downsampledLfe);
        AssignBits();
        if (_lfe) _lfeScale = CalcOneScale(_lfePeak, 11, out _lfeQuant);
        if (_adpcm) UpdateAdpcmHistory();

        var pkt = NewPacket();
        var buf = pkt.Alloc(_frameBytes);
        var w = new BitWriter(buf);
        WriteHeaders(ref w);
        WriteSubframe(ref w);
        w.Flush();
        buf[w.BytesWritten..].Clear();
        (pkt.Pts, pkt.Dts, pkt.Flags) = (f.Pts, f.Pts, PacketFlags.Key);
        pkt.Duration = MathUtil.RescaleQ(n, new(1, Par.SampleRate), TimeBase);
        if (n < FrameSamples)
        {
            var sd = new byte[10];
            BinaryPrimitives.WriteInt32LittleEndian(sd.AsSpan(4), FrameSamples - n);
            pkt.SetSideData(PacketSideDataType.SkipSamples, sd);
        }
        Output(pkt);
    }

    /// <summary>The 4 samples in front of a subband (ADPCM history) and its 16 samples.</summary>
    private Span<int> Sub(int ch, int band) => _subband.AsSpan((ch * Bands + band) * (SubSamples + 4), SubSamples + 4);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Mul32(int a, int b) => (int)(((long)a * b + 0x80000000L) >> 32);

    /// <summary>mul32 of 8 values.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Mul32(Vector256<int> a, Vector256<int> b)
    {
        if (!Avx2.IsSupported) return Vector256.Create(Mul32(a.GetLower(), b.GetLower()), Mul32(a.GetUpper(), b.GetUpper()));
        var r = Vector256.Create(0x80000000L);
        var even = (Avx2.Multiply(a, b) + r) >>> 32;
        var odd = Avx2.Multiply((a.AsUInt64() >>> 32).AsInt32(), (b.AsUInt64() >>> 32).AsInt32()) + r;
        return Avx2.Blend(even.AsInt32(), odd.AsInt32(), 0xAA);
    }

    private static Vector128<int> Mul32(Vector128<int> a, Vector128<int> b) =>
        Vector128.Create(Mul32(a[0], b[0]), Mul32(a[1], b[1]), Mul32(a[2], b[2]), Mul32(a[3], b[3]));

    private void SubbandTransform(int ch)
    {
        Span<int> accum = stackalloc int[64], folded = stackalloc int[32];
        ReadOnlySpan<int> coef = _bandInterpolation, matrix = _bandMatrix;
        for (int subs = 0; subs < SubSamples; subs++)
        {
            ReadOnlySpan<int> hist = _pcm[ch].AsSpan(subs * 32, 512);
            for (int k = 0; k < 64; k += 8)
            {
                var a = Vector256<int>.Zero;
                for (int j = k; j < 512; j += 64) a += Mul32(Vector256.Create(hist.Slice(j, 8)), Vector256.Create(coef.Slice(j, 8)));
                a.CopyTo(accum[k..]);
            }
            for (int k = 16; k < 32; k++) folded[k - 16] = accum[k] - accum[31 - k];
            for (int k = 32; k < 48; k++) folded[k - 16] = accum[k] + accum[95 - k];
            Vector256<int> f0 = Vector256.Create((ReadOnlySpan<int>)folded), f1 = Vector256.Create((ReadOnlySpan<int>)folded[8..]), f2 = Vector256.Create((ReadOnlySpan<int>)folded[16..]), f3 = Vector256.Create((ReadOnlySpan<int>)folded[24..]);
            for (int band = 0; band < Bands; band++)
            {
                var m = matrix.Slice(band * 32, 32);
                int resp = Vector256.Sum((Mul32(f0, Vector256.Create(m)) >> 3) + (Mul32(f1, Vector256.Create(m[8..])) >> 3) + (Mul32(f2, Vector256.Create(m[16..])) >> 3) + (Mul32(f3, Vector256.Create(m[24..])) >> 3));
                Sub(ch, band)[4 + subs] = ((band + 1) & 2) != 0 ? -resp : resp;
            }
        }
    }

    private void DownsampleLfe()
    {
        for (int i = 0; i < LfeSamples; i++)
        {
            ReadOnlySpan<int> hist = _pcm[_channels - 1].AsSpan(i * 64, 512), fir = _lfeFir;
            var a = Vector256<int>.Zero;
            for (int j = 0; j < 512; j += 8) a += Mul32(Vector256.Create(hist.Slice(j, 8)), Vector256.Create(fir.Slice(j, 8)));
            _downsampledLfe[i] = Vector256.Sum(a);
        }
    }

    // --- psychoacoustics

    private int GetCb(int v)
    {
        var t = _cbToLevel;
        int res = 0;
        v = v < 0 ? -v : v;
        for (int i = 1024; i > 0; i >>= 1) if (t[i + res] >= v) res += i;
        return -res;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AddCb(ReadOnlySpan<int> table, int a, int b)
    {
        int max = Math.Max(a, b), d = Math.Min(max - Math.Min(a, b), 256);
        return max + table[d];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> AddCb(ReadOnlySpan<int> table, Vector256<int> a, Vector256<int> b)
    {
        Vector256<int> max = Vector256.Max(a, b), d = Vector256.Min(max - Vector256.Min(a, b), Vector256.Create(256));
        return max + Vector256.Create(table[d[0]], table[d[1]], table[d[2]], table[d[3]], table[d[4]], table[d[5]], table[d[6]], table[d[7]]);
    }

    private void AdjustJnd(ReadOnlySpan<int> input, Span<int> output)
    {
        const int CaCb = -1114, CsCb = 928;
        for (int i = 0; i < 512; i++) _data[i] = DcaDsp.Norm(Mul32(input[i], _windowCos[i]), 4);
        _mdct.Transform(_data, _coeff);
        ReadOnlySpan<int> add = _cbToAdd.AsSpan(0, 257);
        for (int i = 0; i < 256; i++) _power[i] = GetCb(_coeff[i]) + add[0];
        Span<int> unnorm = _unnorm.AsSpan(0, 256);
        ReadOnlySpan<int> power = _power.AsSpan(0, 256);
        unnorm.Fill(-2047);
        for (int i = 0; i < AuBands; i++)
        {
            int denom = CaCb;
            ReadOnlySpan<int> auf = _auf.AsSpan(i * 256, 256);
            for (int j = 0; j < 256; j++) denom = AddCb(add, denom, power[j] + auf[j]);
            var d = Vector256.Create(denom);
            for (int j = 0; j < 256; j += 8) AddCb(add, Vector256.Create((ReadOnlySpan<int>)unnorm.Slice(j, 8)), Vector256.Create(auf.Slice(j, 8)) - d).CopyTo(unnorm[j..]);
        }
        for (int j = 0; j < 256; j++) output[j] = AddCb(add, output[j], -unnorm[j] - CaCb - CsCb);
    }

    private void CalcMasking()
    {
        _masking.AsSpan().Fill(-2047);
        for (int ssf = 0; ssf < 2; ssf++)
            for (int ch = 0; ch < _full; ch++) AdjustJnd(_pcm[ch].AsSpan(128 + 256 * ssf, 512), _masking.AsSpan(256 * ssf, 256));
        for (int i = 0; i < 256; i++) _effMasking[i] = Math.Min(2048, Math.Min(_masking[i], _masking[256 + i]));
        for (int band = 0; band < Bands; band++)
        {
            int m = 2048;
            if (band == 0) for (int f = 0; f < 4; f++) m = Math.Min(m, _effMasking[f]);
            else for (int f = 0; f < 8; f++) m = Math.Min(m, _effMasking[8 * band - 4 + f] - _bandSpectrum[7 - f]);
            if (band == 31) for (int f = 0; f < 4; f++) m = Math.Min(m, _effMasking[252 + f]);
            else for (int f = 0; f < 8; f++) m = Math.Min(m, _effMasking[8 * band + 4 + f] - _bandSpectrum[f]);
            _bandMasking[band] = m;
        }
    }

    private int FindPeak(ReadOnlySpan<int> v)
    {
        int m = 0;
        foreach (int s in v) m = Math.Max(m, s < 0 ? -s : s);
        return GetCb(m);
    }

    // --- ADPCM

    private void AdpcmAnalysis()
    {
        _consumedAdpcm = 0;
        Span<int> diff = stackalloc int[SubSamples];
        for (int i = 0; i < _full * Bands; i++)
        {
            int vq = AnalyseSubband(_subband.AsSpan(i * (SubSamples + 4), SubSamples + 4), diff);
            _prediction[i] = vq;
            if (vq < 0) continue;
            _consumedAdpcm += 12;
            _diffPeak[i] = FindPeak(diff);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Predict(int vq, ReadOnlySpan<int> x)
    {
        var c = DcaTables.DcaAdpcmVb.Slice(vq * 4, 4);
        return DcaDsp.Clip23(DcaDsp.Norm((long)x[3] * c[0] + (long)x[2] * c[1] + (long)x[1] * c[2] + (long)x[0] * c[3], 13));
    }

    private static int AnalyseSubband(ReadOnlySpan<int> input, Span<int> diff)
    {
        const int N = SubSamples + 4;
        Span<int> a = stackalloc int[N], b = stackalloc int[N];
        int max = 0;
        foreach (int v in input) max |= v < 0 ? -v : v;
        int shift = int.Log2(max | 1) - 11;
        for (int i = 0; i < N; i++) (a[i], b[i]) = (DcaDsp.Norm(input[i], 7), DcaDsp.Norm(input[i], shift));

        Span<long> corr = stackalloc long[15];
        for (int i = 0, k = 0; i <= 4; i++)
            for (int j = i; j <= 4; j++, k++)
            {
                long s = 0;
                for (int n = 4; n < N; n++) s += (long)b[n - i] * b[n - j];
                corr[k] = s;
            }
        int vq = -1;
        long minErr = 1L << 62;
        ReadOnlySpan<short> vb = DcaTables.DcaAdpcmVb;
        for (int i = 0; i < 4096; i++)
        {
            var c = vb.Slice(4 * i, 4);
            ReadOnlySpan<int> aa = s_premultiplied.AsSpan(10 * i, 10);
            long t = (c[0] * corr[1] + c[1] * corr[2] + c[2] * corr[3] + c[3] * corr[4] + (1 << 12)) >> 13;
            long err = corr[0] - 2 * (long)(int)t; // norm__ returns int in C
            t = corr[5] * aa[0] + corr[6] * aa[1] + corr[7] * aa[2] + corr[8] * aa[3] + corr[9] * aa[4] + corr[10] * aa[5] + corr[11] * aa[6] + corr[12] * aa[7] + corr[13] * aa[8] + corr[14] * aa[9];
            err = Math.Abs(err + (int)((t + (1 << 25)) >> 26));
            if (err < minErr) (minErr, vq) = (err, i);
        }
        if (vq < 0) return -1;
        long signal = 0, error = 0;
        for (int i = 0; i < SubSamples; i++)
        {
            int e = a[4 + i] - Predict(vq, a.Slice(i, 4));
            diff[i] = e << 7;
            signal += (long)a[4 + i] * a[4 + i];
            error += (long)e * e;
        }
        // C compares the unsigned gain, so "no error" (-1) passes
        return error != 0 && signal / error < 10 ? -1 : vq;
    }

    private void QuantizeAdpcm(int i)
    {
        _scale[i] = CalcOneScale(_diffPeak[i], _abits[i], out _quant[i]);
        int step = _stepSize[_abits[i]], scale = (int)DcaTables.DcaScaleFactorQuant7[_scale[i]], peak = _cbToLevel[-_diffPeak[i]];
        Span<int> work = stackalloc int[SubSamples + 4], d = stackalloc int[1];
        _adpcmHistory.AsSpan(i * 8, 4).CopyTo(work);
        ReadOnlySpan<int> input = _subband.AsSpan(i * (SubSamples + 4) + 4, SubSamples);
        var o = _quantized.AsSpan(i * SubSamples, SubSamples);
        for (int n = 0; n < SubSamples; n++)
        {
            int p = Predict(_prediction[i], work.Slice(n, 4));
            o[n] = Quantize((int)Math.Clamp(input[n] - ((long)p << 7), -peak, peak), _quant[i]);
            DcaDsp.Dequantize(d, o.Slice(n, 1), step, scale, false);
            work[4 + n] = p + d[0];
        }
        work[SubSamples..].CopyTo(_adpcmHistory.AsSpan(i * 8 + 4));
    }

    private void UpdateAdpcmHistory()
    {
        for (int i = 0; i < _full * Bands; i++)
        {
            var h = _adpcmHistory.AsSpan(i * 8, 8);
            if (_prediction[i] == -1) DcaDsp.Dequantize(h[..4], _quantized.AsSpan(i * SubSamples + 12, 4), _stepSize[_abits[i]], (int)DcaTables.DcaScaleFactorQuant7[_scale[i]], false);
            else h[4..].CopyTo(h);
            for (int k = 0; k < 4; k++) _subband[i * (SubSamples + 4) + k] = h[k] * 128;
        }
    }

    // --- quantisation and bit allocation

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Quantize(int v, SoftFloat q) => (Mul32(v, q.M) + (1 << (q.E - 1))) >> q.E;

    private int CalcOneScale(int peakCb, int abits, out SoftFloat quant)
    {
        int n = 127, peak = _cbToLevel[-peakCb], sm = StepInvM[abits], se = StepInvE[abits] - 17, limit = (_quantLevels[abits] - 1) / 2;
        for (int remove = 64; remove > 0; remove >>= 1)
        {
            int e = ScaleInvE[n - remove] + se;
            if (e <= 0 || limit < Quantize(peak, new(Mul32(ScaleInvM[n - remove], sm), e))) continue;
            n -= remove;
        }
        if (n >= 125) n = 124;
        quant = new(Mul32(ScaleInvM[n], sm), ScaleInvE[n] + se);
        return n;
    }

    private int BestAllocationCode(ReadOnlySpan<int> abits, out int sel)
    {
        int best = Bands * 5;
        sel = 6;
        foreach (int a in abits) if (a is 0 or > 12) return best;
        for (int i = 0; i < 5; i++)
        {
            int sum = 0;
            foreach (int a in abits) sum += s_allocLen[i * 13 + a];
            if (sum < best) (best, sel) = (sum, i);
        }
        return best;
    }

    private int InitNoise(int noise, bool forbidZero)
    {
        int ret = Used26Abits | Used1Abits;
        _consumed = 132 + 333 * _full + _consumedAdpcm + (_lfe ? 72 : 0);
        for (int ch = 0; ch < _full; ch++)
        {
            for (int band = 0; band < Bands; band++)
            {
                int snr = _peak[ch * Bands + band] - _bandMasking[band] - noise, a;
                if (snr >= 1312) (a, ret) = (26, ret & ~Used1Abits);
                else if (snr >= 222) (a, ret) = (8 + Mul32(snr - 222, 69000000), 0);
                else if (snr >= 0) (a, ret) = (2 + Mul32(snr, 106000000), 0);
                else if (forbidZero || snr >= -140) (a, ret) = (1, ret & ~Used26Abits);
                else (a, ret) = (0, 0);
                _abits[ch * Bands + band] = a;
            }
            _consumed += BestAllocationCode(_abits.AsSpan(ch * Bands, Bands), out _bitAllocationSel[ch]);
        }
        Array.Clear(_vlcBits);
        Array.Clear(_plainBits);
        for (int i = 0; i < _full * Bands; i++)
        {
            int abits = _abits[i];
            var q = _quantized.AsSpan(i * SubSamples, SubSamples);
            if (_prediction[i] >= 0) QuantizeAdpcm(i);
            else
            {
                _scale[i] = CalcOneScale(_peak[i], abits, out var quant);
                _quant[i] = quant;
                ReadOnlySpan<int> s = _subband.AsSpan(i * (SubSamples + 4) + 4, SubSamples);
                Vector256<int> m = Vector256.Create(quant.M), offset = Vector256.Create(1 << (quant.E - 1));
                ((Mul32(Vector256.Create(s), m) + offset) >> quant.E).CopyTo(q);
                ((Mul32(Vector256.Create(s[8..]), m) + offset) >> quant.E).CopyTo(q[8..]);
            }
            if (abits is 0 or > CodeBooks)
            {
                _consumed += PlainBits[abits];
                continue;
            }
            int id = abits - 1, ch = i / Bands, bias = -DcaTables.DcaBitallocOffsets[id];
            for (int sel = 0; sel < DcaTables.DcaQuantIndexGroupSize[id]; sel++)
            {
                uint sum = 0;
                ReadOnlySpan<byte> len = s_quantLen.AsSpan((id * 7 + sel) * 129, 129);
                foreach (int v in q) sum += len[v + bias];
                _vlcBits[(ch * CodeBooks + id) * 7 + sel] += sum;
            }
            _plainBits[ch * CodeBooks + id] += PlainBits[abits];
        }
        for (int i = 0; i < _full * CodeBooks; i++)
        {
            int groups = DcaTables.DcaQuantIndexGroupSize[i % CodeBooks], best = 0;
            var bits = _vlcBits.AsSpan(i * 7, 7);
            _quantIndexSel[i] = groups;
            if (bits[0] == 0) continue;
            for (int sel = 1; sel < groups; sel++) if (bits[sel] < bits[best] && bits[sel] != 0) best = sel;
            if (bits[best] + 2 < (uint)_plainBits[i])
            {
                _quantIndexSel[i] = best;
                _consumed += (int)bits[best] + 2;
            }
            else _consumed += _plainBits[i];
        }
        return ret;
    }

    private void AssignBits()
    {
        int used = 0, low, high;
        bool forbidZero = true;
    restart:
        InitNoise(_noise, forbidZero);
        low = high = _noise;
        if (_consumed > _frameBits)
            while (_consumed > _frameBits)
            {
                if (used == Used1Abits && forbidZero)
                {
                    forbidZero = false;
                    goto restart;
                }
                high += SnrFudge;
                used = InitNoise(high, forbidZero);
            }
        else
            while (_consumed <= _frameBits)
            {
                high = low;
                if (used == Used26Abits)
                {
                    _noise = high;
                    return;
                }
                low -= SnrFudge;
                used = InitNoise(low, forbidZero);
            }
        for (int down = SnrFudge >> 1; down != 0; down >>= 1)
        {
            InitNoise(high - down, forbidZero);
            if (_consumed <= _frameBits) high -= down;
        }
        InitNoise(high, forbidZero);
        _noise = high;
    }

    // --- bitstream

    private void WriteHeaders(ref BitWriter w)
    {
        w.Write(32, 0x7ffe8001);
        w.Write(1, 1);
        w.Write(5, 31);
        w.Write(1, 0);
        w.Write(7, SubSamples - 1);
        w.Write(14, (uint)_frameBytes - 1);
        w.Write(6, (uint)_config);
        w.Write(4, RateCodes[_rateIndex]);
        w.Write(5, (uint)_bitRateIndex);
        w.Write(10, 0);
        w.Write(2, _lfe ? 2u : 0);
        w.Write(1, 1); // predictor history
        w.Write(1, 0);
        w.Write(4, 7);
        w.Write(11, 0);

        w.Write(4, 0);
        w.Write(3, (uint)_full - 1);
        for (int ch = 0; ch < _full; ch++) w.Write(5, Bands - 2);
        for (int ch = 0; ch < _full; ch++) w.Write(5, Bands - 1);
        w.Write(5 * _full, 0);
        for (int ch = 0; ch < _full; ch++) w.Write(3, 6);
        for (int ch = 0; ch < _full; ch++) w.Write(3, (uint)_bitAllocationSel[ch]);
        for (int i = 0; i < CodeBooks; i++)
            for (int ch = 0; ch < _full; ch++) w.Write(DcaTables.DcaQuantIndexSelNbits[i], (uint)_quantIndexSel[ch * CodeBooks + i]);
        for (int i = 0; i < CodeBooks; i++)
            for (int ch = 0; ch < _full; ch++) if (_quantIndexSel[ch * CodeBooks + i] < DcaTables.DcaQuantIndexGroupSize[i]) w.Write(2, 0);
    }

    private void WriteSubframe(ref BitWriter w)
    {
        int count = _full * Bands;
        w.Write(2, 1);
        w.Write(3, 0);
        for (int i = 0; i < count; i++) w.WriteBit(_prediction[i] != -1);
        for (int i = 0; i < count; i++) if (_prediction[i] >= 0) w.Write(12, (uint)_prediction[i]);
        for (int i = 0; i < count; i++)
        {
            int sel = _bitAllocationSel[i / Bands], a = _abits[i];
            if (sel == 6) w.Write(5, (uint)a);
            else w.Write(s_allocLen[sel * 13 + a], s_allocCode[sel * 13 + a]);
        }
        for (int i = 0; i < count; i++) if (_abits[i] != 0) w.Write(1, 0);
        for (int i = 0; i < count; i++) if (_abits[i] != 0) w.Write(7, (uint)_scale[i]);
        if (_lfe)
        {
            foreach (int v in _downsampledLfe) w.Write(8, (byte)Quantize(v, _lfeQuant));
            w.Write(8, (uint)_lfeScale);
        }
        for (int ss = 0; ss < 2; ss++)
            for (int i = 0; i < count; i++) if (_abits[i] != 0) WriteSamples(ref w, i, _quantized.AsSpan(i * SubSamples + ss * 8, 8));
        w.Write(16, 0xffff);
    }

    private void WriteSamples(ref BitWriter w, int i, ReadOnlySpan<int> q)
    {
        int abits = _abits[i];
        if (abits <= CodeBooks)
        {
            int id = abits - 1, sel = _quantIndexSel[i / Bands * CodeBooks + id];
            if (sel < DcaTables.DcaQuantIndexGroupSize[id])
            {
                int at = (id * 7 + sel) * 129 - DcaTables.DcaBitallocOffsets[id];
                foreach (int v in q) w.Write(s_quantLen[at + v], s_quantCode[at + v]);
                return;
            }
            if (abits <= 7)
            {
                int levels = _quantLevels[abits];
                for (int k = 0; k < 8; k += 4)
                {
                    int sum = 0;
                    for (int j = 3; j >= 0; j--) sum = sum * levels + q[k + j] + (levels - 1) / 2;
                    w.Write(PlainBits[abits] / 4, (uint)sum);
                }
                return;
            }
        }
        int bits = PlainBits[abits] / 16;
        foreach (int v in q) w.WriteSigned(bits, v);
    }
}
