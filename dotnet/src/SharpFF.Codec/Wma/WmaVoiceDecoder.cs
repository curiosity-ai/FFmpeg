// Port of libavcodec/wmavoice.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.Speech;
using SharpFF.Util;
using SharpFF.Util.Tx;
using static SharpFF.Codec.Wma.WmaVoiceTables;

namespace SharpFF.Codec.Wma;

/// <summary>Windows Media Audio Voice.</summary>
internal sealed class WmaVoiceDecoder : Decoder
{
    private const int MaxBlocks = 8, MaxLsps = 16, MaxFrames = 3, MaxFrameSize = 160, MaxHistory = 416, MaxSuperframe = MaxFrameSize * MaxFrames, CacheSize = 256;
    private const int AcbNone = 0, AcbAsymmetric = 1, AcbHamming = 2, FcbSilence = 0, FcbHardcoded = 1, FcbAwPulses = 2, FcbExcPulses = 3;

    private readonly record struct FrameDesc(int Blocks, int Log, int Acb, int Fcb, int DblPulses);

    private static readonly FrameDesc[] Descs =
    [
        new(1, 0, AcbNone, FcbSilence, 0), new(2, 1, AcbNone, FcbHardcoded, 0), new(2, 1, AcbAsymmetric, FcbAwPulses, 0),
        new(2, 1, AcbAsymmetric, FcbExcPulses, 2), new(2, 1, AcbAsymmetric, FcbExcPulses, 5), new(4, 2, AcbAsymmetric, FcbExcPulses, 0),
        new(4, 2, AcbAsymmetric, FcbExcPulses, 2), new(4, 2, AcbAsymmetric, FcbExcPulses, 5), new(2, 1, AcbHamming, FcbExcPulses, 0),
        new(2, 1, AcbHamming, FcbExcPulses, 2), new(2, 1, AcbHamming, FcbExcPulses, 5), new(4, 2, AcbHamming, FcbExcPulses, 0),
        new(4, 2, AcbHamming, FcbExcPulses, 2), new(4, 2, AcbHamming, FcbExcPulses, 5), new(8, 3, AcbHamming, FcbExcPulses, 0),
        new(8, 3, AcbHamming, FcbExcPulses, 2), new(8, 3, AcbHamming, FcbExcPulses, 5),
    ];
    private static readonly Vlc FrameTypeVlc = Vlc.FromLengths(6, [2, 2, 2, 4, 4, 4, 6, 6, 6, 8, 8, 8, 10, 10, 10, 12, 12, 12, 14, 14, 14, 14]);

    private readonly sbyte[] _vbmTree = new sbyte[25];
    private readonly int _spilloverBits, _history, _denoiseStrength, _dcLevel, _lsps, _lspQMode, _lspDefMode, _minPitch, _maxPitch, _pitchBits;
    private readonly int _blockPitchBits, _blockPitchRange, _blockDeltaBits, _blockDeltaHalf, _blockAlign;
    private readonly bool _apf, _denoiseTilt;
    private readonly int[] _conv = new int[4];

    private int _spillover, _skipBitsNext, _cacheBits, _lastPitch = 40, _lastAcb = AcbNone, _pitchDiff, _superframes, _frameCounter;
    private bool _residualLsps;
    private readonly byte[] _cache = new byte[CacheSize + 8];
    private int _cacheWritten;
    private readonly double[] _prevLsps = new double[MaxLsps];
    private float _silenceGain;
    private int _awIdxExt, _awPulseRange, _awNextPulseOff;
    private readonly int[] _awPulses = new int[2], _awFirstOff = new int[2], _pitch = new int[MaxBlocks];
    private readonly float[] _gainPredErr = new float[6];

    // Excitation and synthesis with their history in front
    private readonly float[] _excitation = new float[MaxHistory + MaxSuperframe + 12], _excHistory = new float[MaxHistory];
    private readonly float[] _synth = new float[MaxLsps + MaxSuperframe], _synthHistory = new float[MaxLsps];
    private readonly double[] _lspBuf = new double[MaxFrames * MaxLsps];
    private readonly SparseFixed _fcb = new() { PitchFac = 1 };
    private readonly float[] _samples = new float[MaxSuperframe];

    // Postfilter
    private readonly Rdft? _rdft, _irdft;
    private readonly DctI? _dct, _dst;
    private readonly float[] _sin = [], _cos = [];
    private float _agc;
    private readonly float[] _dcfMem = new float[2], _zeroExc = new float[MaxHistory + MaxSuperframe], _denoiseCache = new float[MaxFrameSize];
    private int _denoiseCacheSize;
    private readonly float[] _tiltedLpcs = new float[0x82], _denoiseCoefs = new float[0x82], _synthOut = new float[0x80 + MaxLsps];
    private readonly float[] _t0 = new float[0x82], _t1 = new float[0x82], _t2 = new float[0x82], _kalman = new float[MaxFrameSize / 2], _pulses = new float[MaxFrameSize / 2];

    public WmaVoiceDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        ReadOnlySpan<byte> x = Par.ExtraData;
        _blockAlign = Par.BlockAlign;
        if (x.Length != 46) throw SharpFFException.InvalidData($"Invalid extradata size {x.Length} (should be 46)");
        if (_blockAlign is <= 0 or > 1 << 22) throw SharpFFException.InvalidData($"Invalid block alignment {_blockAlign}.");
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(x[18..]);
        _spilloverBits = 3 + CeilLog2(_blockAlign);
        _apf = (flags & 1) != 0;
        if (_apf)
        {
            _rdft = new Rdft(128, false);
            _irdft = new Rdft(128, true);
            _dct = new DctI(64, false, 1f / 64);
            _dst = new DctI(64, true, 1f / 64);
            _sin = new float[511];
            _cos = new float[511];
            for (int i = 0; i < 256; i++) _cos[i] = (float)Math.Sin((i + 0.5) * (Math.PI / 512));
            _cos.AsSpan(0, 256).CopyTo(_sin.AsSpan(255));
            for (int n = 0; n < 255; n++)
            {
                _sin[n] = -_sin[510 - n];
                _cos[510 - n] = _cos[n];
            }
        }
        _denoiseStrength = (int)(flags >> 2) & 0xF;
        if (_denoiseStrength >= 12) throw SharpFFException.InvalidData($"Invalid denoise filter strength {_denoiseStrength} (max=11)");
        _denoiseTilt = (flags & 0x40) != 0;
        _dcLevel = (int)(flags >> 7) & 0xF;
        _lspQMode = (flags & 0x2000) != 0 ? 1 : 0;
        _lspDefMode = (flags & 0x4000) != 0 ? 1 : 0;
        _lsps = (flags & 0x1000) != 0 ? 16 : 10;
        InitLsps();
        var gb = new BitReader(x[22..]);
        Span<int> count = stackalloc int[8];
        count.Clear();
        _vbmTree.AsSpan().Fill(-1);
        for (int n = 0; n < 17; n++)
        {
            int res = (int)gb.Read(3);
            if (count[res] > 3) throw SharpFFException.InvalidData("Invalid VBM tree; broken extradata?");
            _vbmTree[res * 3 + count[res]++] = (sbyte)n;
        }
        int rate = Par.SampleRate;
        if (rate is <= 0 or >= int.MaxValue / (256 * 37)) throw SharpFFException.InvalidData("invalid sample rate");
        _minPitch = ((rate << 8) / 400 + 50) >> 8;
        _maxPitch = ((rate << 8) * 37 / 2000 + 50) >> 8;
        int range = _maxPitch - _minPitch;
        if (range <= 0) throw SharpFFException.InvalidData("Invalid pitch range; broken extradata?");
        _pitchBits = CeilLog2(range);
        _history = _maxPitch + 8;
        if (_minPitch < 1 || _history > MaxHistory) throw SharpFFException.NotSupported($"Unsupported samplerate {rate}");
        _conv[0] = _minPitch;
        _conv[1] = (range * 25) >> 6;
        _conv[2] = (range * 44) >> 6;
        _conv[3] = _maxPitch - 1;
        _blockDeltaHalf = (range >> 3) & ~0xF;
        if (_blockDeltaHalf <= 0) throw SharpFFException.InvalidData("Invalid delta pitch hrange; broken extradata?");
        _blockDeltaBits = 1 + CeilLog2(_blockDeltaHalf);
        _blockPitchRange = _conv[2] + _conv[3] + 1 + 2 * (_conv[1] - 2 * _minPitch);
        _blockPitchBits = CeilLog2(_blockPitchRange);
        Par.ChannelLayout = ChannelLayout.Default(1);
        Par.SampleFormat = SampleFormat.Flt;
    }

    private static int CeilLog2(int v)
    {
        int b = MathUtil.Log2((uint)v);
        return 1 << b < v ? b + 1 : b;
    }

    private void InitLsps()
    {
        for (int n = 0; n < _lsps; n++) _prevLsps[n] = Math.PI * (n + 1.0) / (_lsps + 1.0);
    }

    protected override void ResetState()
    {
        _agc = 0;
        _cacheBits = _skipBitsNext = 0;
        InitLsps();
        Array.Clear(_excHistory);
        Array.Clear(_synthHistory);
        Array.Clear(_gainPredErr);
        if (!_apf) return;
        _synthOut.AsSpan(MaxLsps - _lsps, _lsps).Clear();
        Array.Clear(_dcfMem);
        _zeroExc.AsSpan(0, _history).Clear();
        Array.Clear(_denoiseCache);
    }

    // ---- Postfilter ----

    private void GainControl(Span<float> o, ReadOnlySpan<float> v, ReadOnlySpan<float> speech, float alpha)
    {
        float se = 0, pe = 0, mem = _agc;
        for (int i = 0; i < o.Length; i++)
        {
            se += MathF.Abs(speech[i]);
            pe += MathF.Abs(v[i]);
        }
        float scale = pe == 0 ? 0 : (float)((1.0 - alpha) * se / pe);
        for (int i = 0; i < o.Length; i++)
        {
            mem = alpha * mem + scale;
            o[i] = v[i] * mem;
        }
        _agc = mem;
    }

    private bool Kalman(int pitch, int pos, Span<float> o, int size)
    {
        ReadOnlySpan<float> buf = _zeroExc, v = buf.Slice(pos, size);
        float optimal = 0, dot;
        int p = pos - Math.Max(_minPitch, pitch - 3), end = pos - Math.Min(_maxPitch, pitch + 3), best = 0;
        do
        {
            dot = Celp.Dot(v, buf[p..], size);
            if (dot > optimal) (optimal, best) = (dot, p);
        } while (--p >= end);
        if (optimal <= 0) return false;
        var h = buf.Slice(best, size);
        dot = Celp.Dot(h, h, size);
        if (dot <= 0) return false;
        dot = optimal <= dot ? (float)(dot / (dot + 0.6 * optimal)) : 0.625f;
        for (int n = 0; n < size; n++) o[n] = h[n] + dot * (v[n] - h[n]);
        return true;
    }

    private static float TiltFactor(ReadOnlySpan<float> lpcs, int n)
    {
        float rh0 = 1f + Celp.Dot(lpcs, lpcs, n), rh1 = lpcs[0] + Celp.Dot(lpcs, lpcs[1..], n - 1);
        return rh1 / rh0;
    }

    private static int Clip255(float v) => 255 + Math.Clamp(Celp.ToInt(v), -255, 255);

    private void InputResponse(Span<float> lpcsSrc, int fcbType, Span<float> dst, int remainder)
    {
        float min = 15f, max = -15f;
        Span<float> coefs = _t0, lpcs = _t1, lpcsDct = _t2;
        dst.CopyTo(coefs);
        _rdft!.Transform(lpcsSrc, lpcs);
        float last = Log(lpcs[64] * lpcs[64], ref min, ref max);
        for (int n = 1; n < 64; n++) lpcs[n] = Log(lpcs[n * 2] * lpcs[n * 2] + lpcs[n * 2 + 1] * lpcs[n * 2 + 1], ref min, ref max);
        lpcs[0] = Log(lpcs[0] * lpcs[0], ref min, ref max);
        float range = max - min;
        lpcs[64] = last;
        float irange = range > 0 ? (float)(64.0 / range) : 0;
        float gainMul = (float)(range * (fcbType == FcbHardcoded ? 5.0 / 13.0 : 5.0 / 14.7)), angleMul = (float)(gainMul * (8.0 * 2.30258509299404568402 / Math.PI));
        ReadOnlySpan<float> power = WmavoiceDenoisePowerTable.Slice(_denoiseStrength * 64, 64);
        for (int n = 0; n <= 64; n++)
        {
            int idx = Math.Clamp(Celp.ToInt(Math.Round((max - lpcs[n]) * irange - 1, MidpointRounding.ToEven)), 0, 63);
            float pwr = power[idx];
            lpcs[n] = angleMul * pwr;
            idx = (int)Math.Clamp((pwr * gainMul - 0.0295) * 70.570526123, 0, int.MaxValue / 2);
            coefs[n] = idx > 127 ? WmavoiceEnergyTable[127] * MathF.Pow(1.0331663f, idx - 127) : WmavoiceEnergyTable[idx];
        }
        _dct!.Transform(lpcs, lpcsDct);
        _dst!.Transform(lpcsDct, lpcs);
        ReadOnlySpan<float> cos = _cos, sin = _sin;
        coefs[0] *= cos[Clip255(lpcs[64])];
        last = coefs[64] * cos[Clip255(lpcs[64] - 2 * lpcs[63])];
        for (int n = 63; ; n--)
        {
            int idx = Clip255(-lpcs[64] - 2 * lpcs[n - 1]);
            coefs[n * 2 + 1] = coefs[n] * sin[idx];
            coefs[n * 2] = coefs[n] * cos[idx];
            if (--n == 0) break;
            idx = Clip255(lpcs[64] - 2 * lpcs[n - 1]);
            coefs[n * 2 + 1] = coefs[n] * sin[idx];
            coefs[n * 2] = coefs[n] * cos[idx];
        }
        coefs[64] = last;
        _irdft!.Transform(coefs, dst);
        dst[remainder..128].Clear();
        if (_denoiseTilt)
        {
            float mem = 0;
            dst[remainder - 1] = 0;
            Celp.TiltCompensation(ref mem, (float)(-1.8 * TiltFactor(dst, remainder - 1)), dst[..remainder]);
        }
        float sq = (float)(1.0 / 64.0 * MathF.Sqrt(1 / Celp.Dot(dst, dst, remainder)));
        for (int n = 0; n < remainder; n++) dst[n] *= sq;
    }

    private static float Log(float v, ref float min, ref float max)
    {
        float t = MathF.Log10(1e-31f > v ? 1e-31f : v);
        max = max > t ? max : t;
        min = min > t ? t : min;
        return t;
    }

    private void WienerDenoise(int fcbType, Span<float> pf, int size, ReadOnlySpan<float> lpcs)
    {
        int remainder = 0;
        if (fcbType != FcbSilence)
        {
            Span<float> tilted = _tiltedLpcs;
            float mem = 0;
            tilted[0] = 1;
            lpcs[.._lsps].CopyTo(tilted[1..]);
            tilted[(_lsps + 1)..128].Clear();
            Celp.TiltCompensation(ref mem, (float)(0.7 * TiltFactor(lpcs, _lsps)), tilted[..(_lsps + 2)]);
            remainder = Math.Min(127 - size, size - 1);
            InputResponse(tilted, fcbType, _denoiseCoefs, remainder);
            pf[size..128].Clear();
            Span<float> sf = _t0, cf = _t1;
            _rdft!.Transform(pf, sf);
            _rdft.Transform(_denoiseCoefs, cf);
            sf[0] *= cf[0];
            sf[1] *= cf[1];
            for (int n = 1; n <= 64; n++)
            {
                float v1 = sf[n * 2], v2 = sf[n * 2 + 1];
                sf[n * 2] = v1 * cf[n * 2] - v2 * cf[n * 2 + 1];
                sf[n * 2 + 1] = v2 * cf[n * 2] + v1 * cf[n * 2 + 1];
            }
            _irdft!.Transform(sf, pf);
        }
        Span<float> cache = _denoiseCache;
        if (_denoiseCacheSize != 0)
        {
            int lim = Math.Min(_denoiseCacheSize, size);
            for (int n = 0; n < lim; n++) pf[n] += cache[n];
            _denoiseCacheSize -= lim;
            cache.Slice(size, _denoiseCacheSize).CopyTo(cache);
        }
        if (fcbType != FcbSilence)
        {
            int lim = Math.Min(remainder, _denoiseCacheSize);
            for (int n = 0; n < lim; n++) cache[n] += pf[size + n];
            if (lim < remainder)
            {
                pf.Slice(size + lim, remainder - lim).CopyTo(cache[lim..]);
                _denoiseCacheSize = remainder;
            }
        }
    }

    private void PostFilter(int synthPos, Span<float> samples, int size, ReadOnlySpan<float> lpcs, int zeroPos, int fcbType, int pitch)
    {
        Span<float> pf = _synthOut.AsSpan(MaxLsps);
        ReadOnlySpan<float> synth = _synth, lp = lpcs[.._lsps], v = _zeroExc.AsSpan(zeroPos, size);
        Celp.ZeroSynthesis(_zeroExc.AsSpan(zeroPos), lp, synth, synthPos, size);
        if (fcbType >= FcbAwPulses && Kalman(pitch, zeroPos, _kalman, size)) v = _kalman;
        Celp.Synthesis(_synthOut, MaxLsps, lp, v, size);
        pf.Slice(size - _lsps, _lsps).CopyTo(_synthOut.AsSpan(MaxLsps - _lsps));
        WienerDenoise(fcbType, pf, size, lpcs);
        GainControl(samples[..size], pf, synth[synthPos..], 0.99f);
        if (_dcLevel > 8) Celp.Order2Transfer(samples, samples, -1.99997f, 1f, -1.9330735188f, 0.93589198496f, 0.93980580475f, _dcfMem, size);
    }

    // ---- LSPs ----

    private static void Dequant(scoped Span<double> lsps, scoped ReadOnlySpan<int> values, scoped ReadOnlySpan<int> sizes, scoped ReadOnlySpan<byte> table, scoped ReadOnlySpan<double> mulQ, scoped ReadOnlySpan<double> baseQ)
    {
        int num = lsps.Length;
        lsps.Clear();
        for (int n = 0; n < values.Length; n++)
        {
            var t = table.Slice(values[n] * num, num);
            double b = baseQ[n] * Math.PI, mul = mulQ[n];
            for (int m = 0; m < t.Length; m++) lsps[m] += b + mul * t[m];
            table = table[(sizes[n] * num)..];
        }
    }

    private static void Lsp10I(scoped ref BitReader gb, scoped Span<double> lsps)
    {
        ReadOnlySpan<int> v = [(int)gb.Read(8), (int)gb.Read(6), (int)gb.Read(5), (int)gb.Read(5)];
        Dequant(lsps[..10], v, [256, 64, 32, 32], WmavoiceDqLsp10i, [5.2187144800e-3, 1.4626986422e-3, 9.6179549166e-4, 1.1325736225e-3],
            [-2.15522e-1, -6.1646e-2, -3.3486e-2, -5.7408e-2]);
    }

    private static void Lsp16I(scoped ref BitReader gb, scoped Span<double> lsps)
    {
        ReadOnlySpan<int> v = [(int)gb.Read(8), (int)gb.Read(6), (int)gb.Read(7), (int)gb.Read(6), (int)gb.Read(7)], sizes = [256, 64, 128, 64, 128];
        ReadOnlySpan<double> mul = [3.3439586280e-3, 6.9908173703e-4, 3.3216608306e-3, 1.0334960326e-3, 3.1899104283e-3];
        ReadOnlySpan<double> b = [-1.27576e-1, -2.4292e-2, -1.28094e-1, -3.2128e-2, -1.29816e-1];
        Dequant(lsps[..5], v[..2], sizes, WmavoiceDqLsp16i1, mul, b);
        Dequant(lsps[5..10], v[2..4], sizes[2..], WmavoiceDqLsp16i2, mul[2..], b[2..]);
        Dequant(lsps[10..16], v[4..], sizes[4..], WmavoiceDqLsp16i3, mul[4..], b[4..]);
    }

    private void LspR(scoped ref BitReader gb, scoped Span<double> iLsps, scoped ReadOnlySpan<double> old, scoped Span<double> a1, scoped Span<double> a2)
    {
        int num = _lsps;
        if (num == 10) Lsp10I(ref gb, iLsps);
        else Lsp16I(ref gb, iLsps);
        int interpol = (int)gb.Read(5);
        ReadOnlySpan<int> v = num == 10 ? [(int)gb.Read(7), (int)gb.Read(6), (int)gb.Read(6)] : [(int)gb.Read(7), (int)gb.Read(7), (int)gb.Read(7)];
        ReadOnlySpan<float> ipol = num == 10 ? (_lspQMode != 0 ? WmavoiceLsp10IntercoeffB : WmavoiceLsp10IntercoeffA)
            : _lspQMode != 0 ? WmavoiceLsp16IntercoeffB : WmavoiceLsp16IntercoeffA;
        ipol = ipol.Slice(interpol * 2 * num, 2 * num);
        for (int n = 0; n < num; n++)
        {
            double delta = old[n] - iLsps[n];
            a1[n] = ipol[n] * delta + iLsps[n];
            a1[num + n] = ipol[num + n] * delta + iLsps[n];
        }
        if (num == 10)
            Dequant(a2[..20], v, [128, 64, 64], WmavoiceDqLsp10r, [2.5807601174e-3, 1.2354460219e-3, 1.1763821673e-3], [-1.07448e-1, -5.2706e-2, -5.1634e-2]);
        else
        {
            Dequant(a2[..10], v[..1], [128], WmavoiceDqLsp16r1, [1.2232979501e-3], [-5.5830e-2]);
            Dequant(a2[10..20], v[1..2], [128], WmavoiceDqLsp16r2, [1.4062241527e-3], [-5.2908e-2]);
            Dequant(a2[20..32], v[2..], [128], WmavoiceDqLsp16r3, [1.6114744851e-3], [-5.4776e-2]);
        }
    }

    private static void Stabilize(Span<double> l)
    {
        l[0] = Math.Max(l[0], 0.0015 * Math.PI);
        for (int n = 1; n < l.Length; n++) l[n] = Math.Max(l[n], l[n - 1] + 0.0125 * Math.PI);
        l[^1] = Math.Min(l[^1], 0.9985 * Math.PI);
        for (int n = 1; n < l.Length; n++)
        {
            if (!(l[n] < l[n - 1])) continue;
            for (int m = 1; m < l.Length; m++)
            {
                double tmp = l[m];
                int k = m - 1;
                for (; k >= 0 && !(l[k] <= tmp); k--) l[k + 1] = l[k];
                l[k + 1] = tmp;
            }
            break;
        }
    }

    // ---- Codebooks ----

    private static ReadOnlySpan<short> StartOffset =>
    [
        -11, -9, -7, -5, -3, -1, 1, 3, 5, 7, 9, 11, 13, 15, 18, 17, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 35, 37, 39, 41, 43,
        45, 47, 49, 51, 53, 55, 57, 59, 61, 63, 65, 67, 69, 71, 73, 75, 77, 79, 81, 83, 85, 87, 89, 91, 93, 95, 97, 99, 101, 103, 105, 107, 109, 111, 113, 115,
        117, 119, 121, 123, 125, 127, 129, 131, 133, 135, 137, 139, 141, 143, 145, 147, 149, 151, 153, 155, 157, 159,
    ];

    private void AwParseCoords(ref BitReader gb)
    {
        int p0 = _pitch[0], p1 = _pitch[1], bits = (int)gb.Read(6);
        _awIdxExt = 0;
        if (bits >= 54)
        {
            _awIdxExt = 1;
            bits += (bits - 54) * 3 + (int)gb.Read(2);
        }
        _awPulseRange = Math.Min(p0, p1) > 32 ? 24 : 16;
        int start = StartOffset[bits], offset = start;
        while (offset < 0) offset += p0;
        _awPulses[0] = (p0 - 1 + MaxFrameSize / 2 - offset) / p0;
        _awFirstOff[0] = offset - _awPulseRange / 2;
        offset += _awPulses[0] * p0;
        _awPulses[1] = (p1 - 1 + MaxFrameSize - offset) / p1;
        _awFirstOff[1] = offset - (MaxFrameSize + _awPulseRange) / 2;
        if (start >= MaxFrameSize / 2) return;
        while (_awFirstOff[1] - p1 + _awPulseRange > 0) _awFirstOff[1] -= p1;
        if (start < 0)
            while (_awFirstOff[0] - p0 + _awPulseRange > 0) _awFirstOff[0] -= p0;
    }

    private bool AwPulseSet2(ref BitReader gb, int block, SparseFixed fcb)
    {
        Span<ushort> mask = stackalloc ushort[9];
        const int M = 2;
        int off = _awFirstOff[block], startOff = 0, range, idx, n;
        bool has = _awPulses[block] > 0;
        if (has)
            while (off + _awPulseRange < 1) off += fcb.PitchLag;
        if (_awPulses[0] > 0)
        {
            range = block == 0 ? 32 : 8;
            if (block != 0 && has) off = _awNextPulseOff;
        }
        else range = 16;
        int pulseStart = has ? off - range / 2 : 0;
        mask.Clear();
        mask.Slice(M, 5).Fill(0xFFFF);
        if (has)
            for (idx = off; idx < MaxFrameSize / 2; idx += fcb.PitchLag)
            {
                int excl = _awPulseRange, p = M + (idx >> 4), first = 16 - (idx & 15);
                mask[p++] &= (ushort)(0xFFFF << first);
                excl -= first;
                if (excl >= 16)
                {
                    mask[p++] = 0;
                    mask[p] &= (ushort)(0xFFFF >> (excl - 16));
                }
                else mask[p] &= (ushort)(0xFFFF >> excl);
            }
        int aidx = (int)gb.Read(_awPulses[0] > 0 ? 5 - 2 * block : 4);
        for (n = 0; n <= aidx; pulseStart++)
        {
            for (idx = pulseStart; idx < 0; idx += fcb.PitchLag) { }
            if (idx >= MaxFrameSize / 2)
            {
                int w = 0;
                while (w < 5 && mask[M + w] == 0) w++;
                if (w == 5) return false;
                idx = w * 16 + 15 - MathUtil.Log2(mask[M + w]);
            }
            int bit = 0x8000 >> (idx & 15);
            if ((mask[M + (idx >> 4)] & bit) == 0) continue;
            mask[M + (idx >> 4)] &= (ushort)~bit;
            n++;
            startOff = idx;
        }
        fcb.X[fcb.N] = startOff;
        fcb.Y[fcb.N] = gb.ReadBit() ? -1f : 1f;
        fcb.N++;
        n = (MaxFrameSize / 2 - startOff) % fcb.PitchLag;
        _awNextPulseOff = n != 0 ? fcb.PitchLag - n : 0;
        return true;
    }

    private void AwPulseSet1(ref BitReader gb, int block, SparseFixed fcb)
    {
        int val = (int)gb.Read(12 - (_awIdxExt != 0 && block == 0 ? 2 : 0));
        if (_awPulses[block] > 0)
        {
            var (pulses, vMask, iMask, sh) = _awPulseRange == 24 ? (3, 8, 7, 4) : (4, 4, 3, 3);
            for (int n = pulses - 1; n >= 0; n--, val >>= sh)
            {
                fcb.Y[fcb.N] = (val & vMask) != 0 ? -1f : 1f;
                int x = (val & iMask) * pulses + n + _awFirstOff[block];
                while (x < 0) x += fcb.PitchLag;
                fcb.X[fcb.N] = x;
                if (x < MaxFrameSize / 2) fcb.N++;
            }
            return;
        }
        int num2 = (val & 0x1FF) >> 1, delta, idx;
        if (num2 < 1 * 79) (delta, idx) = (1, num2 + 1);
        else if (num2 < 2 * 78) (delta, idx) = (3, num2 + 1 - 1 * 77);
        else if (num2 < 3 * 77) (delta, idx) = (5, num2 + 1 - 2 * 76);
        else (delta, idx) = (7, num2 + 1 - 3 * 75);
        float v = (val & 0x200) != 0 ? -1f : 1f;
        fcb.NoRepeatMask |= 3 << fcb.N;
        fcb.X[fcb.N] = idx - delta;
        fcb.Y[fcb.N] = v;
        fcb.X[fcb.N + 1] = idx;
        fcb.Y[fcb.N + 1] = (val & 1) != 0 ? -v : v;
        fcb.N += 2;
    }

    private static int Random(int counter, int block, int size)
    {
        ReadOnlySpan<uint> div =
        [
            8332, 3 * 715827883U, 4545, 0, 3124, unchecked((uint)(11 * 268435456L)), 2380, unchecked((uint)(15 * 204522253L)),
            1922, unchecked((uint)(23 * 165191050L)), 1612, unchecked((uint)(23 * 138547333L)), 1388, unchecked((uint)(27 * 119304648L)),
            1219, 16 * 104755300U, 1086, unchecked((uint)(39 * 93368855L)),
        ];
        uint x = (uint)(block * 1877 + counter);
        if (x >= 0xFFFF) x -= 0xFFFF;
        uint y = x - 9 * (uint)((477218589L * (int)x) >> 32);
        uint z = (ushort)(x * div[(int)y * 2] + (uint)(((ulong)x * div[(int)y * 2 + 1]) >> 32));
        return (int)(z % (uint)(1000 - size));
    }

    private void HardcodedBlock(ref BitReader gb, int block, int size, FrameDesc desc, Span<float> exc)
    {
        float gain;
        int r;
        if (desc.Fcb == FcbSilence) (r, gain) = (Random(_frameCounter, block, size), _silenceGain);
        else
        {
            r = (int)gb.Read(8);
            gain = WmavoiceGainUniversal[(int)gb.Read(6)];
        }
        Array.Clear(_gainPredErr);
        var c = WmavoiceStdCodebook.Slice(r, size);
        for (int n = 0; n < c.Length; n++) exc[n] = c[n] * gain;
    }

    private void CodebookBlock(ref BitReader gb, int block, int size, int pitchSh2, FrameDesc desc, int excPos)
    {
        Span<float> pulses = _pulses.AsSpan(0, size), exc = _excitation;
        pulses.Clear();
        var fcb = _fcb;
        (fcb.PitchLag, fcb.NoRepeatMask, fcb.N) = (pitchSh2 >> 2, 0, 0);
        if (desc.Fcb == FcbAwPulses)
        {
            AwPulseSet1(ref gb, block, fcb);
            if (!AwPulseSet2(ref gb, block, fcb))
            {
                int r = Random(_frameCounter, block, size);
                for (int n = 0; n < size; n++) exc[excPos + n] = WmavoiceStdCodebook[r + n] * _silenceGain;
                gb.Skip(7 + 1);
                return;
            }
        }
        else
        {
            int bits = 5 - desc.Log;
            fcb.NoRepeatMask = -1;
            for (int n = 0; n < 5; n++)
            {
                float sign = gb.ReadBit() ? 1f : -1f;
                int pos1 = (int)gb.Read(bits);
                fcb.X[fcb.N] = n + 5 * pos1;
                fcb.Y[fcb.N++] = sign;
                if (n >= desc.DblPulses) continue;
                int pos2 = (int)gb.Read(bits);
                fcb.X[fcb.N] = n + 5 * pos2;
                fcb.Y[fcb.N++] = pos1 < pos2 ? -sign : sign;
            }
        }
        Celp.SetFixedVector(pulses, fcb, 1f, size);

        int idx = (int)gb.Read(7);
        float g = WmavoiceGainCodebookFcb[idx], acbGain = WmavoiceGainCodebookAcb[idx];
        float fcbGain = MathF.Exp((float)(Celp.Dot(_gainPredErr, [0.8169f, -0.06545f, 0.1726f, 0.0185f, -0.0359f, 0.0458f], 6) - 5.2409161640 + g));
        float predErr = Math.Clamp(g, -2.9957322736f, 1.6094379124f);
        int weight = 8 >> desc.Log;
        _gainPredErr.AsSpan(0, Math.Max(6 - weight, 0)).CopyTo(_gainPredErr.AsSpan(Math.Min(weight, 6)));
        _gainPredErr.AsSpan(0, Math.Min(weight, 6)).Fill(predErr);

        if (desc.Acb == AcbAsymmetric)
        {
            for (int n = 0, len; n < size; n += len)
            {
                int pitchSh16 = (_lastPitch << 16) + _pitchDiff * (block * size + n), pitch = (pitchSh16 + 0x6FFF) >> 16;
                int idxSh16 = ((pitch << 16) - pitchSh16) * 8 + 0x58000;
                idx = idxSh16 >> 16;
                if (_pitchDiff != 0)
                {
                    int next = _pitchDiff > 0 ? idxSh16 & ~0xFFFF : (idxSh16 + 0x10000) & ~0xFFFF;
                    len = Math.Clamp((idxSh16 - next) / _pitchDiff / 8, 1, size - n);
                }
                else len = size;
                Celp.Interpolate(exc, excPos + n, exc, excPos + n - pitch, WmavoiceIpol1Coeffs, 17, idx, 9, len);
            }
        }
        else
        {
            int pitch = pitchSh2 >> 2;
            idx = pitchSh2 & 3;
            if (idx != 0) Celp.Interpolate(exc, excPos, exc, excPos - pitch, WmavoiceIpol2Coeffs, 4, idx, 8, size);
            else for (int n = 0; n < size; n++) exc[excPos + n] = exc[excPos + n - pitch];
        }
        var e = exc.Slice(excPos, size);
        Celp.WeightedSum(e, e, pulses, acbGain, fcbGain);
    }

    private void Lpc(ReadOnlySpan<double> a, ReadOnlySpan<double> b, double fac, Span<float> lpcs)
    {
        Span<double> t = stackalloc double[MaxLsps];
        for (int n = 0; n < _lsps; n++) t[n] = Math.Cos(b.IsEmpty ? a[n] : a[n] + fac * (b[n] - a[n]));
        Celp.Lsp2Lpc(t, lpcs, _lsps >> 1);
    }

    private bool SynthFrame(ref BitReader gb, int frame, Span<float> samples, ReadOnlySpan<double> lsps, ReadOnlySpan<double> prev)
    {
        int excPos = _history + frame * MaxFrameSize, synthPos = _lsps + frame * MaxFrameSize, curPitch = 0, lastBlockPitch = 0;
        int sym = gb.ReadVlc(FrameTypeVlc), bd = (uint)sym < (uint)_vbmTree.Length ? _vbmTree[sym] : -1;
        if (bd < 0) return false;
        var desc = Descs[bd];
        int size = MaxFrameSize / desc.Blocks;
        Span<float> lpcs = stackalloc float[MaxLsps];
        Span<int> pitch = _pitch;
        pitch[0] = int.MaxValue;
        if (desc.Acb == AcbAsymmetric)
        {
            int x2 = desc.Blocks << 1;
            curPitch = Math.Min(_minPitch + (int)gb.Read(_pitchBits), _maxPitch - 1);
            if (_lastAcb == AcbNone || 20 * Math.Abs(curPitch - _lastPitch) > curPitch + _lastPitch) _lastPitch = curPitch;
            for (int n = 0; n < desc.Blocks; n++)
            {
                int fac = n * 2 + 1;
                pitch[n] = (fac * curPitch + (x2 - fac) * _lastPitch + desc.Blocks) >> (desc.Log + 1);
            }
            _pitchDiff = (curPitch - _lastPitch) * (1 << 16) / MaxFrameSize;
        }
        if (desc.Fcb == FcbSilence) _silenceGain = WmavoiceGainSilence[(int)gb.Read(8)];
        else if (desc.Fcb == FcbAwPulses) AwParseCoords(ref gb);

        for (int n = 0; n < desc.Blocks; n++)
        {
            int sh2 = 0;
            if (desc.Acb == AcbHamming)
            {
                int t1 = (_conv[1] - _conv[0]) << 2, t2 = (_conv[2] - _conv[1]) << 1, t3 = _conv[3] - _conv[2] + 1;
                int bp = n == 0 ? (int)gb.Read(_blockPitchBits) : lastBlockPitch - _blockDeltaHalf + (int)gb.Read(_blockDeltaBits);
                lastBlockPitch = Math.Clamp(bp, _blockDeltaHalf, _blockPitchRange - _blockDeltaHalf);
                if (bp < t1) sh2 = (_conv[0] << 2) + bp;
                else if ((bp -= t1) < t2) sh2 = (_conv[1] << 2) + (bp << 1);
                else if ((bp -= t2) < t3) sh2 = (_conv[2] + bp) << 2;
                else sh2 = _conv[3] << 2;
                pitch[n] = sh2 >> 2;
            }
            else if (desc.Acb == AcbAsymmetric) sh2 = pitch[n] << 2;
            int off = n * size;
            if (desc.Acb == AcbNone) HardcodedBlock(ref gb, n, size, desc, _excitation.AsSpan(excPos + off, size));
            else CodebookBlock(ref gb, n, size, sh2, desc, excPos + off);
            Lpc(prev, lsps, (float)((n + 0.5) / desc.Blocks), lpcs);
            Celp.Synthesis(_synth, synthPos + off, lpcs[.._lsps], _excitation.AsSpan(excPos + off, size), size);
        }
        if (_apf)
        {
            if (desc.Fcb >= FcbAwPulses && pitch[0] == int.MaxValue) return false;
            Span<double> t = stackalloc double[MaxLsps];
            for (int n = 0; n < _lsps; n++) t[n] = Math.Cos(0.5 * (prev[n] + lsps[n]));
            Celp.Lsp2Lpc(t, lpcs, _lsps >> 1);
            PostFilter(synthPos, samples, 80, lpcs, _history + MaxFrameSize * frame, desc.Fcb, pitch[0]);
            Lpc(lsps, default, 0, lpcs);
            PostFilter(synthPos + 80, samples[80..], 80, lpcs, _history + MaxFrameSize * frame + 80, desc.Fcb, pitch[0]);
        }
        else _synth.AsSpan(synthPos, MaxFrameSize).CopyTo(samples);
        if (++_frameCounter >= 0xFFFF) _frameCounter -= 0xFFFF;
        _lastAcb = desc.Acb;
        _lastPitch = desc.Acb switch { AcbNone => 0, AcbAsymmetric => curPitch, _ => pitch[desc.Blocks - 1] };
        return true;
    }

    /// <summary>synth_superframe: number of samples in _samples or -1.</summary>
    private int Superframe(ref BitReader gb)
    {
        int count = MaxSuperframe, l = _lsps;
        Span<double> all = _lspBuf;
        ReadOnlySpan<double> mean = l == 16 ? WmavoiceMeanLsf16.Slice(_lspDefMode * 16, 16) : WmavoiceMeanLsf10.Slice(_lspDefMode * 10, 10);
        _synthHistory.AsSpan(0, l).CopyTo(_synth);
        _excHistory.AsSpan(0, _history).CopyTo(_excitation);
        if (!gb.ReadBit()) return -1; // WMAPro-in-WMAVoice
        if (gb.ReadBit() && (count = (int)gb.Read(12)) > MaxSuperframe) return -1;
        if (_residualLsps)
        {
            Span<double> prev = stackalloc double[MaxLsps], a1 = stackalloc double[MaxLsps * 2], a2 = stackalloc double[MaxLsps * 2];
            for (int n = 0; n < l; n++) prev[n] = _prevLsps[n] - mean[n];
            Span<double> l0 = all[..l], l1 = all.Slice(MaxLsps, l), l2 = all.Slice(2 * MaxLsps, l);
            LspR(ref gb, l2, prev, a1, a2);
            for (int n = 0; n < l; n++)
            {
                l0[n] = mean[n] + (a1[n] - a2[n * 2]);
                l1[n] = mean[n] + (a1[l + n] - a2[n * 2 + 1]);
                l2[n] += mean[n];
            }
            Stabilize(l0);
            Stabilize(l1);
            Stabilize(l2);
        }
        for (int n = 0; n < MaxFrames; n++)
        {
            var cur = all.Slice(n * MaxLsps, l);
            if (!_residualLsps)
            {
                if (l == 10) Lsp10I(ref gb, cur);
                else Lsp16I(ref gb, cur);
                for (int m = 0; m < l; m++) cur[m] += mean[m];
                Stabilize(cur);
            }
            if (!SynthFrame(ref gb, n, _samples.AsSpan(n * MaxFrameSize, MaxFrameSize), cur, n == 0 ? _prevLsps : all.Slice((n - 1) * MaxLsps, l))) return -1;
        }
        if (gb.ReadBit()) gb.Skip(10 * ((int)gb.Read(4) + 1));
        if (gb.BitsLeft < 0)
        {
            ResetState();
            return -1;
        }
        all.Slice(2 * MaxLsps, l).CopyTo(_prevLsps);
        _synth.AsSpan(MaxSuperframe, l).CopyTo(_synthHistory);
        _excitation.AsSpan(MaxSuperframe, _history).CopyTo(_excHistory);
        if (_apf) _zeroExc.AsSpan(MaxSuperframe, _history).CopyTo(_zeroExc);
        return count;
    }

    // ---- Packets ----

    /// <summary>copy_bits: appends to the superframe cache; returns the number of bits C consumes from the reader.</summary>
    private int CopyBits(BitReader gb, int bits)
    {
        int left = gb.BitsLeft, consumed = Math.Min(left & 7, bits);
        if (left < bits || bits > CacheSize * 8 - _cacheWritten) return 0;
        for (int n; bits > 0; bits -= n)
        {
            int free = 8 - (_cacheWritten & 7);
            n = Math.Min(free, bits);
            uint v = gb.Read(n) << (free - n);
            ref byte b = ref _cache[_cacheWritten >> 3];
            b = (byte)(free == 8 ? v : b | v);
            _cacheWritten += n;
        }
        return consumed;
    }

    /// <summary>wmavoice_decode_packet: bytes consumed; count = samples decoded (-1: none).</summary>
    private int Step(ReadOnlySpan<byte> all, out int count)
    {
        count = -1;
        int size = all.Length;
        while (size > _blockAlign) size -= _blockAlign;
        var gb = new BitReader(all[..size]);
        if (size % _blockAlign == 0)
        {
            if (size == 0) _spillover = _superframes = 0;
            else
            {
                gb.Skip(4);
                _residualLsps = gb.ReadBit();
                int res, frames = 0;
                do
                {
                    if (gb.BitsLeft < 6 + _spilloverBits) throw SharpFFException.InvalidData("damaged WMA Voice packet header");
                    frames += res = (int)gb.Read(6);
                } while (res == 0x3F);
                _spillover = (int)gb.Read(_spilloverBits);
                if (gb.BitsLeft < 0) throw SharpFFException.InvalidData("damaged WMA Voice packet header");
                _superframes = frames;
            }
            if (_cacheBits > 0)
            {
                int cnt = gb.Position;
                if (cnt + _spillover > all.Length * 8) _spillover = all.Length * 8 - cnt;
                int consumed = CopyBits(gb, _spillover);
                var cached = new BitReader(_cache.AsSpan(0, (_cacheWritten + 7) >> 3));
                _cacheBits = 0;
                count = SuperframeOf(ref cached, _cacheWritten);
                if (count >= 0)
                {
                    cnt += _spillover;
                    _skipBitsNext = cnt & 7;
                    return cnt >> 3;
                }
                gb.Skip(Math.Min(_spillover + 2 * consumed, gb.BitsLeft + 8));
            }
            else if (_spillover != 0) gb.Skip(Math.Min(_spillover, gb.BitsLeft + 8));
        }
        else if (_skipBitsNext != 0) gb.Skip(_skipBitsNext);
        _cacheBits = _skipBitsNext = 0;
        int pos = gb.BitsLeft;
        if (_superframes-- == 0) return size;
        if (_superframes > 0)
        {
            count = Superframe(ref gb);
            if (count < 0) throw SharpFFException.InvalidData("damaged WMA Voice superframe");
            int cnt = gb.Position;
            _skipBitsNext = cnt & 7;
            return cnt >> 3;
        }
        if (pos > 0)
        {
            _cacheWritten = 0;
            CopyBits(gb, pos);
            _cacheBits = _cacheWritten;
        }
        return size;
    }

    private int SuperframeOf(ref BitReader gb, int bits)
    {
        int count = Superframe(ref gb);
        if (count < 0 || gb.Position <= bits) return count;
        ResetState();
        return -1;
    }

    private void Emit(int count, Packet? packet, bool first)
    {
        if (count <= 0) return;
        var f = NewFrame();
        f.AllocAudio(SampleFormat.Flt, Par.ChannelLayout, count, Par.SampleRate);
        Bytes.Write(_samples.AsSpan(0, count), f.AudioData(0));
        if (packet is null) (f.Pts, f.PktDts, f.BestEffortTimestamp, f.Duration) = (FFConst.NoPts, FFConst.NoPts, FFConst.NoPts, 0);
        else
        {
            SetTiming(f, packet);
            if (!first) (f.Pts, f.PktDts, f.BestEffortTimestamp) = (FFConst.NoPts, FFConst.NoPts, FFConst.NoPts);
        }
        Output(f);
    }

    protected override void Decode(Packet packet)
    {
        ReadOnlySpan<byte> all = packet.Data;
        bool first = true;
        for (int idle = 0; all.Length > 0 && idle < 64; first = false)
        {
            int used = Step(all, out int count);
            MoreInPacket = used < all.Length;
            Emit(count, packet, first);
            idle = used > 0 ? 0 : idle + 1;
            all = all[Math.Min(used, all.Length)..];
        }
        MoreInPacket = false;
    }

    protected override void Drain()
    {
        if (_cacheBits <= 0) return;
        Step(default, out int count);
        Emit(count, null, false);
    }
}
