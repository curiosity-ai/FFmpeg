// Port of the signal processing parts of libavcodec/aacsbr.c, aacsbr_template.c and sbrdsp.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Codec.Aac;

/// <summary>
/// The reference stores the QMF samples per subband as interleaved complex numbers. Here all of them are stored as one row per
/// time slot, with the real parts of all subbands followed by the imaginary parts, so that every tool runs on whole vectors of
/// subbands. The rows are padded: loops over a range of subbands may write up to 7 samples behind it.
/// </summary>
internal sealed partial class SbrContext
{
    /// <summary>Rows of 32 low subbands: offset of the imaginary part and row size.</summary>
    public const int LowIm = 40, LowStride = 80;
    /// <summary>Rows of 64 subbands: offset of the imaginary part and row size.</summary>
    public const int HighIm = 72, HighStride = 144;
    /// <summary>Row size of values per subband of the replicated range.</summary>
    public const int GainStride = 56;
    private const int TimeSlots = 40, OutputSlots = 38, AdjustmentOffset = 2, NoiseTable = 512 + 64;

    /// <summary>Scratch buffers without any state.</summary>
    private sealed class Work
    {
        public readonly float[] XLow = new float[TimeSlots * LowStride], XHigh = new float[TimeSlots * HighStride];
        public readonly float[] X0 = new float[OutputSlots * HighStride], X1 = new float[OutputSlots * HighStride];
        /// <summary>First and second filter coefficients (re, im) per low band, and scaled by the chirp factors per high band.</summary>
        public readonly float[] A0Re = new float[40], A0Im = new float[40], A1Re = new float[40], A1Im = new float[40];
        public readonly float[] H0Re = new float[72], H0Im = new float[72], H1Re = new float[72], H1Im = new float[72];
        public readonly float[] EOrig = new float[8 * GainStride], QMapped = new float[8 * GainStride], SMapped = new float[8 * GainStride], SIndex = new float[8 * GainStride];
        public readonly float[] ECurr = new float[8 * GainStride], QM = new float[8 * GainStride], SM = new float[8 * GainStride], Gain = new float[8 * GainStride];
        public readonly float[] Limit = new float[GainStride], GFilt = new float[GainStride], QFilt = new float[GainStride];
        public readonly float[] Fold = new float[72], MdctIn = new float[64], Mdct0 = new float[64], Mdct1 = new float[64];
        // SBR requires samples to be scaled to +/-32768.0 to work correctly: the transforms scale up at analysis and down at synthesis.
        public readonly Mdct Analysis = new(64, true, -2.0f * 32768), Synthesis = new(64, true, 1.0f / (64 * 32768));
    }
    private Work? _work;

    private static readonly float[] s_windowReversed = Reversed(SbrTables.WindowDs), s_windowUs = SbrTables.WindowUs.ToArray();
    private static float[] Reversed(ReadOnlySpan<float> w)
    {
        var r = w.ToArray();
        Array.Reverse(r);
        return r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<float> L(ReadOnlySpan<float> s, int i) => Vector256.Create(s.Slice(i, 8));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void S(Vector256<float> v, Span<float> d, int i) => v.CopyTo(d.Slice(i, 8));
    /// <summary>a * b + c</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<float> Mla(Vector256<float> a, Vector256<float> b, Vector256<float> c) => Vector256.MultiplyAddEstimate(a, b, c);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<float> Reverse(Vector256<float> v) => Vector256.Shuffle(v, Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0));

    /// <summary>ff_sbr_apply: replaces the 1024 (960) core samples of the outputs by 2048 (1920) samples, or as many when downsampled.</summary>
    public void Apply(ElementType type, bool short960, bool downsampled, bool ps, float[] left, float[] right)
    {
        var w = _work ??= new();
        int slots = short960 ? 15 : 16, channels = type == ElementType.Cpe ? 2 : 1;
        if ((int)type != _type)
        {
            if (type != ElementType.Lfe) Log.Warn($"element type mismatch {type} != {(ElementType)_type}");
            TurnOff();
        }
        if (_start && !_ready)
        {
            Log.Error("No quantized data read for sbr_dequant.");
            TurnOff();
        }
        if (!_pushed) (_kxOld, _mOld) = (_kx, _m);
        _pushed = false;
        if (_start)
        {
            Dequant(type);
            _ready = false;
        }
        for (int ch = 0; ch < channels; ch++)
        {
            var d = ch == 0 ? _ch0 : _ch1;
            Analyse(w, d, ch == 0 ? left : right, slots);
            GenerateLow(w, d, slots);
            d.Current ^= 1;
            if (_start)
            {
                InverseFilter(w, _k0);
                UpdateChirp(d);
                GenerateHigh(w, d);
                if (Map(w, d))
                {
                    EstimateEnvelope(w, d);
                    CalculateGain(w, d);
                    Assemble(w, d);
                }
            }
            GenerateOutput(w, d, ch == 0 ? w.X0 : w.X1, slots);
        }
        if (ps)
        {
            if (_ps is { Started: true }) _ps.Apply(w.X0, w.X1, _kx + _m);
            else w.X0.AsSpan().CopyTo(w.X1);
            channels = 2;
        }
        for (int ch = 0; ch < channels; ch++) Synthesize(w, ch == 0 ? _ch0 : _ch1, ch == 0 ? w.X0 : w.X1, ch == 0 ? left : right, slots, downsampled);
    }

    // ---------------------------------------------------------------- dequantization

    /// <summary>2^x</summary>
    private static float Exp2(int x) => x is >= -126 and <= 127 ? BitConverter.Int32BitsToSingle((x + 127) << 23) : x > 0 ? float.PositiveInfinity : MathF.ScaleB(1, x);
    private static float HalfExp2(int x, int offset) => (float)(Exp2((x >> 1) + offset) * ((x & 1) != 0 ? 1.41421356237309504880 : 1));

    /// <summary>Dequantization and stereo decoding (14496-3 sp04 p203).</summary>
    private void Dequant(ElementType type)
    {
        const int B = SbrChannel.Bands;
        if (type == ElementType.Cpe && _coupling)
        {
            int pan = _ch0.AmpRes ? 12 : 24;
            for (int e = 1; e <= _ch0.EnvCount; e++)
                for (int k = e * B, end = k + (_ch0.FreqRes[e] != 0 ? _highCount : _lowCount); k < end; k++)
                {
                    int q0 = _ch0.EnvQ[k], q1 = pan - _ch1.EnvQ[k];
                    float t1 = _ch0.AmpRes ? Exp2(q0 + 7) : HalfExp2(q0, 7), t2 = _ch0.AmpRes ? Exp2(q1) : HalfExp2(q1, 0);
                    if (t1 > 1E20)
                    {
                        Log.Error("envelope scalefactor overflow in dequant");
                        t1 = 1;
                    }
                    float fac = t1 / (1.0f + t2);
                    _ch0.Env[k] = fac;
                    _ch1.Env[k] = fac * t2;
                }
            for (int e = 1; e <= _ch0.NoiseCount; e++)
                for (int k = e * 5; k < e * 5 + _noiseCount; k++)
                {
                    float t1 = Exp2(6 - _ch0.NoiseQ[k] + 1), t2 = Exp2(12 - _ch1.NoiseQ[k]), fac = t1 / (1.0f + t2);
                    _ch0.Noise[k] = fac;
                    _ch1.Noise[k] = fac * t2;
                }
            return;
        }
        for (int ch = 0; ch < (type == ElementType.Cpe ? 2 : 1); ch++)
        {
            var d = ch == 0 ? _ch0 : _ch1;
            for (int e = 1; e <= d.EnvCount; e++)
                for (int k = e * B, end = k + (d.FreqRes[e] != 0 ? _highCount : _lowCount); k < end; k++)
                {
                    float v = d.AmpRes ? Exp2(d.EnvQ[k] + 6) : HalfExp2(d.EnvQ[k], 6);
                    if (v > 1E20)
                    {
                        Log.Error("envelope scalefactor overflow in dequant");
                        v = 1;
                    }
                    d.Env[k] = v;
                }
            for (int e = 1; e <= d.NoiseCount; e++)
                for (int k = e * 5; k < e * 5 + _noiseCount; k++) d.Noise[k] = Exp2(6 - d.NoiseQ[k]);
        }
    }

    // ---------------------------------------------------------------- filterbanks

    /// <summary>Analysis QMF bank (14496-3 sp04 p206).</summary>
    private static void Analyse(Work w, SbrChannel d, ReadOnlySpan<float> input, int slots)
    {
        int n = slots * 64;
        var history = d.Analysis;
        history.AsSpan(n, 288).CopyTo(history);
        input[..n].CopyTo(history.AsSpan(288));
        Span<float> fold = w.Fold, mdctIn = w.MdctIn, mdctOut = w.Mdct0;
        ReadOnlySpan<float> window = s_windowReversed;
        for (int i = 0; i < slots * 2; i++)
        {
            // fold[1 + j] = u[j] is the windowed sum of 5 blocks, the reference's z[63 - j]
            ReadOnlySpan<float> x = history.AsSpan(i * 32, 320);
            for (int j = 0; j < 64; j += 8)
                S(Mla(L(x, j + 256), L(window, j + 256), Mla(L(x, j + 192), L(window, j + 192), Mla(L(x, j + 128), L(window, j + 128),
                    Mla(L(x, j + 64), L(window, j + 64), L(x, j) * L(window, j))))), fold, j + 1);
            fold[0] = -fold[64];
            // qmf_pre_shuffle: even inputs -fold[k], odd inputs u[62 - k]
            for (int k = 0; k < 32; k += 8)
            {
                var (evenLow, evenHigh) = Vector256.Widen((-L(fold, k)).AsUInt32());
                var (oddLow, oddHigh) = Vector256.Widen(Reverse(L(fold, 56 - k)).AsUInt32());
                S((evenLow | oddLow << 32).AsSingle(), mdctIn, 2 * k);
                S((evenHigh | oddHigh << 32).AsSingle(), mdctIn, 2 * k + 8);
            }
            w.Analysis.Transform(mdctIn, mdctOut);
            var row = d.W.AsSpan((d.Current * 32 + i) * LowStride, LowStride);
            for (int k = 0; k < 32; k += 8) S(-Reverse(L(mdctOut, 56 - k)), row, k);
            mdctOut[..32].CopyTo(row[LowIm..]);
        }
    }

    /// <summary>Synthesis QMF bank and downsampled synthesis QMF bank (14496-3 sp04 p206).</summary>
    private static void Synthesize(Work w, SbrChannel d, float[] rows, Span<float> output, int slots, bool downsampled)
    {
        const int Size = SbrChannel.SynthesisSize;
        int step = downsampled ? 64 : 128, saved = downsampled ? (1280 - 128) / 2 : 1280 - 128, offset = d.SynthesisOffset;
        var buffer = d.Synthesis;
        for (int i = 0; i < slots * 2; i++)
        {
            if (offset < step || offset > Size - saved)
            {
                buffer.AsSpan(0, saved).CopyTo(buffer.AsSpan(Size - saved));
                offset = Size - saved;
            }
            offset -= step;
            Span<float> re = rows.AsSpan(i * HighStride, 64), im = rows.AsSpan(i * HighStride + HighIm, 64), v = buffer.AsSpan(offset);
            if (downsampled)
            {
                for (int n = 0; n < 32; n++) (re[n], re[32 + n]) = (-re[n], im[31 - n]);
                w.Synthesis.Transform(re, w.Mdct0);
                ReadOnlySpan<float> m = w.Mdct0;
                for (int n = 0; n < 32; n++) (v[n], v[63 - n]) = (m[63 - 2 * n], -m[62 - 2 * n]);
                ReadOnlySpan<float> window = SbrTables.WindowDs;
                for (int n = 0; n < 32; n++)
                {
                    float sum = 0;
                    for (int j = 0; j < 5; j++) sum += v[n + 128 * j] * window[n + 64 * j] + v[n + 96 + 128 * j] * window[n + 32 + 64 * j];
                    output[n] = sum;
                }
                output = output[32..];
                continue;
            }
            var odd = Vector256.Create(0f, -0f, 0f, -0f, 0f, -0f, 0f, -0f);
            for (int n = 0; n < 64; n += 8) S(L(im, n) ^ odd, im, n);
            w.Synthesis.Transform(re, w.Mdct0);
            w.Synthesis.Transform(im, w.Mdct1);
            for (int n = 0; n < 64; n += 8)
            {
                Vector256<float> a = L(w.Mdct1, n), b = Reverse(L(w.Mdct0, 56 - n));
                S(a - b, v, n);
                S(Reverse(a + b), v, 120 - n);
            }
            ReadOnlySpan<float> win = s_windowUs, src = v[..1280];
            for (int n = 0; n < 64; n += 8)
            {
                var sum = Mla(L(src, n + 192), L(win, n + 64), L(src, n) * L(win, n));
                for (int j = 1; j < 5; j++) sum = Mla(L(src, n + 256 * j + 192), L(win, n + 128 * j + 64), Mla(L(src, n + 256 * j), L(win, n + 128 * j), sum));
                S(sum, output, n);
            }
            output = output[64..];
        }
        d.SynthesisOffset = offset;
    }

    // ---------------------------------------------------------------- high frequency generation

    /// <summary>Generates the subband filtered lowband: 8 slots of the previous frame followed by the current frame.</summary>
    private void GenerateLow(Work w, SbrChannel d, int slots)
    {
        Array.Clear(w.XLow);
        for (int t = 0; t < 8 + slots * 2; t++)
        {
            bool old = t < 8;
            int bands = old ? _kxOld : _kx, slot = old ? (1 - d.Current) * 32 + t + slots * 2 - 8 : d.Current * 32 + t - 8;
            var from = d.W.AsSpan(slot * LowStride, LowStride);
            var to = w.XLow.AsSpan(t * LowStride, LowStride);
            from[..bands].CopyTo(to);
            from.Slice(LowIm, bands).CopyTo(to[LowIm..]);
        }
    }

    /// <summary>Inverse filtering (14496-3 sp04 p214): calculates the prediction coefficients from the autocorrelation.</summary>
    private static void InverseFilter(Work w, int bands)
    {
        ReadOnlySpan<float> x = w.XLow;
        for (int k = 0; k < bands; k += 8)
        {
            Vector256<float> r0 = default, r1 = default, i1 = default, r2 = default, i2 = default;
            Vector256<float> aRe = L(x, k), aIm = L(x, k + LowIm), bRe = L(x, k + LowStride), bIm = L(x, k + LowStride + LowIm);
            Vector256<float> firstRe = aRe, firstIm = aIm, secondRe = bRe, secondIm = bIm;
            for (int i = 0; i < 38; i++)
            {
                int next = (i + 2) * LowStride + k;
                Vector256<float> cRe = L(x, next), cIm = L(x, next + LowIm);
                r2 = Mla(aRe, cRe, Mla(aIm, cIm, r2));
                i2 = Mla(aRe, cIm, i2) - aIm * cRe;
                if (i != 0)
                {
                    r0 = Mla(aRe, aRe, Mla(aIm, aIm, r0));
                    r1 = Mla(aRe, bRe, Mla(aIm, bIm, r1));
                    i1 = Mla(aRe, bIm, i1) - aIm * bRe;
                }
                (aRe, aIm, bRe, bIm) = (bRe, bIm, cRe, cIm);
            }
            // phi[lag][first or last] of the reference; a and b now hold the slots 38 and 39
            var phi21 = r0 + (firstRe * firstRe + firstIm * firstIm);
            var phi10 = r0 + (aRe * aRe + aIm * aIm);
            Vector256<float> p11Re = r1 + (firstRe * secondRe + firstIm * secondIm), p11Im = i1 + (firstRe * secondIm - firstIm * secondRe);
            Vector256<float> p00Re = r1 + (aRe * bRe + aIm * bIm), p00Im = i1 + (aRe * bIm - aIm * bRe);

            var dk = phi21 * phi10 - (p11Re * p11Re + p11Im * p11Im) / Vector256.Create(1.000001f);
            var valid = ~Vector256.Equals(dk, default);
            Vector256<float> a1Re = (p00Re * p11Re - p00Im * p11Im - r2 * phi10) / dk & valid, a1Im = (p00Re * p11Im + p00Im * p11Re - i2 * phi10) / dk & valid;
            valid = ~Vector256.Equals(phi10, default);
            Vector256<float> a0Re = -(p00Re + a1Re * p11Re + a1Im * p11Im) / phi10 & valid, a0Im = -(p00Im + a1Im * p11Re - a1Re * p11Im) / phi10 & valid;
            var limit = Vector256.Create(16f);
            var bad = Vector256.GreaterThanOrEqual(a1Re * a1Re + a1Im * a1Im, limit) | Vector256.GreaterThanOrEqual(a0Re * a0Re + a0Im * a0Im, limit);
            S(Vector256.AndNot(a0Re, bad), w.A0Re, k);
            S(Vector256.AndNot(a0Im, bad), w.A0Im, k);
            S(Vector256.AndNot(a1Re, bad), w.A1Re, k);
            S(Vector256.AndNot(a1Im, bad), w.A1Im, k);
        }
    }

    /// <summary>Chirp factors (14496-3 sp04 p214).</summary>
    private void UpdateChirp(SbrChannel d)
    {
        for (int i = 0; i < _noiseCount; i++)
        {
            float bw = d.InvfMode[i] + d.InvfMode[5 + i] == 1 ? 0.6f : d.InvfMode[i] switch { 0 => 0, 1 => 0.75f, 2 => 0.9f, _ => 0.98f }, old = d.Chirp[i];
            bw = bw < old ? 0.75f * bw + 0.25f * old : 0.90625f * bw + 0.09375f * old;
            d.Chirp[i] = bw < 0.015625f ? 0 : bw;
        }
    }

    /// <summary>High frequency generator (14496-3 sp04 p215).</summary>
    private void GenerateHigh(Work w, SbrChannel d)
    {
        int first = 2 * d.TEnv[0] + AdjustmentOffset, last = 2 * d.TEnv[d.EnvCount] + AdjustmentOffset, k = _kx, g = 0;
        for (int j = 0; j < _patchCount; j++)
        {
            int start = _patchStart[j], size = _patchSize[j];
            if (start < 0 || start + size > 32 || k + size > 64) // only in damaged streams
            {
                _patchCount = j;
                break;
            }
            for (int p = start; p < start + size; p++, k++)
            {
                while (g <= _noiseCount && k >= _noise[g]) g++;
                g--;
                float bw = d.Chirp[Math.Max(g, 0)];
                (w.H1Re[k], w.H1Im[k], w.H0Re[k], w.H0Im[k]) = (w.A1Re[p] * bw * bw, w.A1Im[p] * bw * bw, w.A0Re[p] * bw, w.A0Im[p] * bw);
                g = Math.Max(g, 0);
            }
        }
        ReadOnlySpan<float> h1Re = w.H1Re, h1Im = w.H1Im, h0Re = w.H0Re, h0Im = w.H0Im;
        for (int t = first; t < last; t++)
        {
            ReadOnlySpan<float> x = w.XLow.AsSpan((t - 2) * LowStride, 3 * LowStride);
            var row = w.XHigh.AsSpan(t * HighStride, HighStride);
            k = _kx;
            for (int j = 0; j < _patchCount; j++)
            {
                int p = _patchStart[j], size = _patchSize[j];
                for (int i = 0; i < size; i += 8)
                {
                    int s = p + i;
                    Vector256<float> a1r = L(h1Re, k + i), a1i = L(h1Im, k + i), a0r = L(h0Re, k + i), a0i = L(h0Im, k + i);
                    Vector256<float> x2r = L(x, s), x2i = L(x, s + LowIm), x1r = L(x, s + LowStride), x1i = L(x, s + LowStride + LowIm);
                    S(Mla(x2r, a1r, Mla(-x2i, a1i, Mla(x1r, a0r, Mla(-x1i, a0i, L(x, s + 2 * LowStride))))), row, k + i);
                    S(Mla(x2i, a1r, Mla(x2r, a1i, Mla(x1i, a0r, Mla(x1r, a0i, L(x, s + 2 * LowStride + LowIm))))), row, k + i + HighIm);
                }
                k += size;
            }
            int rest = _m + _kx - k;
            if (rest <= 0) continue;
            row.Slice(k, rest).Clear();
            row.Slice(k + HighIm, rest).Clear();
        }
    }

    // ---------------------------------------------------------------- high frequency adjustment

    /// <summary>High frequency adjustment and mapping (14496-3 sp04 p217).</summary>
    private bool Map(Work w, SbrChannel d)
    {
        const int B = SbrChannel.Bands;
        d.SIndex.AsSpan(B, 7 * B).Clear();
        for (int e = 0; e < d.EnvCount; e++)
        {
            bool high = d.FreqRes[e + 1] != 0;
            ReadOnlySpan<int> table = high ? _high.AsSpan(0, _highCount + 1) : _low.AsSpan(0, _lowCount + 1);
            if (_kx != table[0])
            {
                Log.Error("kx != f_table{high,low}[0]. Derived frequency tables were not regenerated.");
                TurnOff();
                return false;
            }
            var orig = w.EOrig.AsSpan(e * GainStride, GainStride);
            for (int i = 0; i < table.Length - 1; i++) orig[(table[i] - _kx)..(table[i + 1] - _kx)].Fill(d.Env[(e + 1) * B + i]);
            // bs_num_noise > 1 => 2 noise floors
            int floor = d.NoiseCount > 1 && d.TEnv[e] >= d.TNoise[1] ? 2 : 1;
            var q = w.QMapped.AsSpan(e * GainStride, GainStride);
            for (int i = 0; i < _noiseCount; i++) q[(_noise[i] - _kx)..(_noise[i + 1] - _kx)].Fill(d.Noise[floor * 5 + i]);

            var index = d.SIndex.AsSpan((e + 1) * B, B);
            if (d.AddHarmonicFlag)
                for (int i = 0; i < _highCount; i++)
                {
                    int m = ((_high[i] + _high[i + 1]) >> 1) - _kx;
                    index[m] = (byte)(d.AddHarmonic[i] && (e >= d.Ea || d.SIndex[m] == 1) ? 1 : 0);
                }
            var mapped = w.SMapped.AsSpan(e * GainStride, GainStride);
            for (int i = 0; i < table.Length - 1; i++)
            {
                int from = table[i] - _kx, to = table[i + 1] - _kx;
                mapped[from..to].Fill(index[from..to].Contains((byte)1) ? 1 : 0);
            }
            var indexF = w.SIndex.AsSpan(e * GainStride, GainStride);
            for (int m = 0; m < _m; m++) indexF[m] = index[m];
        }
        d.SIndex.AsSpan(d.EnvCount * B, B).CopyTo(d.SIndex);
        return true;
    }

    /// <summary>Estimation of the current envelope (14496-3 sp04 p218).</summary>
    private void EstimateEnvelope(Work w, SbrChannel d)
    {
        ReadOnlySpan<float> x = w.XHigh;
        for (int e = 0; e < d.EnvCount; e++)
        {
            int size = d.TEnv[e + 1] - d.TEnv[e], first = d.TEnv[e] * 2 + AdjustmentOffset, last = first + 2 * size;
            var curr = w.ECurr.AsSpan(e * GainStride, GainStride);
            var scale = Vector256.Create(_interpolate ? 0.5f / size : 1);
            for (int m = 0; m < _m; m += 8)
            {
                var sum = Vector256<float>.Zero;
                for (int t = first; t < last; t++)
                {
                    Vector256<float> re = L(x, t * HighStride + _kx + m), im = L(x, t * HighStride + HighIm + _kx + m);
                    sum = Mla(re, re, Mla(im, im, sum));
                }
                S(sum * scale, curr, m);
            }
            if (_interpolate) continue;
            ReadOnlySpan<int> table = d.FreqRes[e + 1] != 0 ? _high.AsSpan(0, _highCount + 1) : _low.AsSpan(0, _lowCount + 1);
            for (int p = 0; p < table.Length - 1; p++)
            {
                var band = curr[(table[p] - _kx)..(table[p + 1] - _kx)];
                float sum = 0;
                foreach (float v in band) sum += v;
                band.Fill(sum / (2 * size * band.Length));
            }
        }
    }

    /// <summary>Calculation of the levels of additional HF signal components and of the gain (14496-3 sp04 p219).</summary>
    private void CalculateGain(Work w, SbrChannel d)
    {
        const float Epsilon = 1.1920928955078125e-07f;
        float maxGain = _limiterGains switch { 0 => 0.70795f, 1 => 1.0f, 2 => 1.41254f, _ => 10000000000f };
        var one = Vector256<float>.One;
        var tiny = Vector256.Create(1.17549435082228750797e-38f);
        int bands = _m;
        Span<float> limit = w.Limit;
        // The limiter table may end before the last band (its last border is dropped if the last patch was removed). The reference
        // leaves the values of the bands behind it as they are, and the vectors below also write behind the last band.
        int covered = Math.Clamp(_lim[_limCount] - _kx, 0, bands), tail = (bands + 7 & ~7) - covered;
        Span<float> keep = stackalloc float[3 * GainStride];
        for (int e = 0; e < d.EnvCount; e++)
        {
            bool delta = e != d.Ea && e != d.EaPrevious;
            Span<float> eo = w.EOrig.AsSpan(e * GainStride, GainStride), q = w.QMapped.AsSpan(e * GainStride, GainStride), ec = w.ECurr.AsSpan(e * GainStride, GainStride);
            Span<float> qm = w.QM.AsSpan(e * GainStride, GainStride), sm = w.SM.AsSpan(e * GainStride, GainStride), gain = w.Gain.AsSpan(e * GainStride, GainStride);
            Span<float> mapped = w.SMapped.AsSpan(e * GainStride, GainStride), index = w.SIndex.AsSpan(e * GainStride, GainStride);
            var noiseMask = delta ? Vector256<float>.AllBitsSet : default;
            qm.Slice(covered, tail).CopyTo(keep);
            sm.Slice(covered, tail).CopyTo(keep[GainStride..]);
            gain.Slice(covered, tail).CopyTo(keep[(2 * GainStride)..]);
            for (int m = 0; m < bands; m += 8)
            {
                Vector256<float> orig = L(eo, m), noise = L(q, m), noise1 = one + noise, temp = orig / noise1, curr1 = one + L(ec, m);
                S(Vector256.Sqrt(temp * noise), qm, m);
                S(Vector256.Sqrt(temp * L(index, m)), sm, m);
                var plain = Vector256.Equals(L(mapped, m), default);
                var numerator = Vector256.ConditionalSelect(plain, orig, orig * noise);
                var denominator = curr1 * Vector256.ConditionalSelect(plain & ~noiseMask, one, noise1);
                S(Vector256.Sqrt(numerator / denominator) + tiny, gain, m);
            }
            for (int k = 0; k < _limCount; k++)
            {
                int from = _lim[k] - _kx, to = _lim[k + 1] - _kx;
                if (to <= from) continue;
                float s0 = 0, s1 = 0;
                for (int m = from; m < to; m++)
                {
                    s0 += eo[m];
                    s1 += ec[m];
                }
                limit[from..to].Fill(Math.Min(100000f, maxGain * MathF.Sqrt((Epsilon + s0) / (Epsilon + s1))));
            }
            for (int m = 0; m < bands; m += 8)
            {
                Vector256<float> max = L(limit, m), noise = L(qm, m), g = L(gain, m);
                S(Vector256.MinNative(noise, noise * max / g), qm, m);
                S(Vector256.MinNative(g, max), gain, m);
            }
            for (int k = 0; k < _limCount; k++)
            {
                int from = _lim[k] - _kx, to = _lim[k + 1] - _kx;
                if (to <= from) continue;
                float s0 = 0, s1 = 0;
                for (int m = from; m < to; m++)
                {
                    s0 += eo[m];
                    s1 += ec[m] * gain[m] * gain[m] + sm[m] * sm[m];
                    if (delta && sm[m] == 0) s1 += qm[m] * qm[m];
                }
                limit[from..to].Fill(Math.Min(1.584893192f, MathF.Sqrt((Epsilon + s0) / (Epsilon + s1))));
            }
            for (int m = 0; m < bands; m += 8)
            {
                var boost = L(limit, m);
                S(L(gain, m) * boost, gain, m);
                S(L(qm, m) * boost, qm, m);
                S(L(sm, m) * boost, sm, m);
            }
            keep[..tail].CopyTo(qm[covered..]);
            keep.Slice(GainStride, tail).CopyTo(sm[covered..]);
            keep.Slice(2 * GainStride, tail).CopyTo(gain[covered..]);
        }
    }

    /// <summary>Assembling HF signals (14496-3 sp04 p220).</summary>
    private void Assemble(Work w, SbrChannel d)
    {
        const int G = GainStride;
        int smooth = _smoothing ? 4 : 0, kx = _kx, bands = _m, firstSlot = 2 * d.TEnv[0], noiseIndex = d.NoiseIndex, sineIndex = d.SineIndex;
        Span<float> gTemp = d.GTemp, qTemp = d.QTemp;
        for (int i = 0; i < smooth; i++)
            if (_reset)
            {
                w.Gain.AsSpan(0, G).CopyTo(gTemp[((i + firstSlot) * G)..]);
                w.QM.AsSpan(0, G).CopyTo(qTemp[((i + firstSlot) * G)..]);
            }
            else
            {
                gTemp.Slice((i + 2 * d.OldEnvEnd) * G, G).CopyTo(gTemp[((i + firstSlot) * G)..]);
                qTemp.Slice((i + 2 * d.OldEnvEnd) * G, G).CopyTo(qTemp[((i + firstSlot) * G)..]);
            }
        for (int e = 0; e < d.EnvCount; e++)
            for (int i = 2 * d.TEnv[e]; i < 2 * d.TEnv[e + 1]; i++)
            {
                w.Gain.AsSpan(e * G, G).CopyTo(gTemp[((smooth + i) * G)..]);
                w.QM.AsSpan(e * G, G).CopyTo(qTemp[((smooth + i) * G)..]);
            }

        var alternate = Vector256.Create(1f, -1f, 1f, -1f, 1f, -1f, 1f, -1f);
        for (int e = 0; e < d.EnvCount; e++)
        {
            bool transient = e == d.EaPrevious || e == d.Ea;
            ReadOnlySpan<float> sm = w.SM.AsSpan(e * G, G);
            for (int i = 2 * d.TEnv[e]; i < 2 * d.TEnv[e + 1]; i++)
            {
                ReadOnlySpan<float> gFilt, qFilt;
                if (smooth != 0 && !transient)
                {
                    ReadOnlySpan<float> g = gTemp.Slice(i * G, 5 * G), q = qTemp.Slice(i * G, 5 * G);
                    Vector256<float> h0 = Vector256.Create(0.33333333333333f), h1 = Vector256.Create(0.30150283239582f), h2 = Vector256.Create(0.21816949906249f),
                        h3 = Vector256.Create(0.11516383427084f), h4 = Vector256.Create(0.03183050093751f);
                    for (int m = 0; m < bands; m += 8)
                    {
                        S(Mla(L(g, m), h4, Mla(L(g, m + G), h3, Mla(L(g, m + 2 * G), h2, Mla(L(g, m + 3 * G), h1, L(g, m + 4 * G) * h0)))), w.GFilt, m);
                        S(Mla(L(q, m), h4, Mla(L(q, m + G), h3, Mla(L(q, m + 2 * G), h2, Mla(L(q, m + 3 * G), h1, L(q, m + 4 * G) * h0)))), w.QFilt, m);
                    }
                    gFilt = w.GFilt;
                    qFilt = w.QFilt;
                }
                else
                {
                    gFilt = gTemp.Slice((i + smooth) * G, G);
                    qFilt = qTemp.Slice(i * G, G);
                }

                ReadOnlySpan<float> x = w.XHigh.AsSpan((i + AdjustmentOffset) * HighStride, HighStride);
                var y = d.Y.AsSpan((d.Current * OutputSlots + i) * HighStride, HighStride);
                ReadOnlySpan<float> noise = SbrTables.Noise.Slice(noiseIndex + 1 & 511);
                float sign = (kx & 1) != 0 ? -1 : 1;
                var (sineRe, sineIm) = sineIndex switch { 0 => (1f, 0f), 1 => (0f, sign), 2 => (-1f, 0f), _ => (0f, -sign) };
                Vector256<float> phiRe = Vector256.Create(sineRe), phiIm = alternate * sineIm, noiseMask = transient ? default : Vector256<float>.AllBitsSet;
                // Only the bands of this frame may change: gaps between the envelopes of two frames show older rows.
                Vector256<float> behindRe = L(y, kx + bands), behindIm = L(y, kx + bands + HighIm);
                for (int m = 0; m < bands; m += 8)
                {
                    Vector256<float> g = L(gFilt, m), s = L(sm, m), q = L(qFilt, m) & noiseMask & Vector256.Equals(s, default);
                    S(Mla(L(x, kx + m), g, Mla(q, L(noise, m), s * phiRe)), y, kx + m);
                    S(Mla(L(x, kx + m + HighIm), g, Mla(q, L(noise, m + NoiseTable), s * phiIm)), y, kx + m + HighIm);
                }
                S(behindRe, y, kx + bands);
                S(behindIm, y, kx + bands + HighIm);
                noiseIndex = noiseIndex + bands & 0x1ff;
                sineIndex = sineIndex + 1 & 3;
            }
        }
        d.NoiseIndex = noiseIndex;
        d.SineIndex = sineIndex;
    }

    /// <summary>sbr_x_gen: combines the low band and the adjusted high band to the input of the synthesis.</summary>
    private void GenerateOutput(Work w, SbrChannel d, float[] output, int slots)
    {
        int count = slots * 2, previous = Math.Max(2 * d.OldEnvEnd - count, 0);
        Array.Clear(output);
        for (int i = 0; i < OutputSlots; i++)
        {
            bool old = i < previous;
            int kx = old ? _kxOld : _kx, m = old ? _mOld : _m;
            var row = output.AsSpan(i * HighStride, HighStride);
            var low = w.XLow.AsSpan((i + AdjustmentOffset) * LowStride, LowStride);
            low[..kx].CopyTo(row);
            low.Slice(LowIm, kx).CopyTo(row[HighIm..]);
            if (m == 0 || !old && i >= count) continue;
            var high = d.Y.AsSpan(((old ? 1 - d.Current : d.Current) * OutputSlots + (old ? i + count : i)) * HighStride, HighStride);
            high.Slice(kx, m).CopyTo(row[kx..]);
            high.Slice(HighIm + kx, m).CopyTo(row[(HighIm + kx)..]);
        }
    }
}
