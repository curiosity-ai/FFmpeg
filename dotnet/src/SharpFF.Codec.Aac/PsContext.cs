// Port of libavcodec/aacps.c, aacps_common.c and aacpsdsp_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Codec.Aac;

/// <summary>Parametric stereo of one SBR context. Like in SbrContext, samples are stored as rows of all hybrid subbands per time slot.</summary>
internal sealed class PsContext
{
    private const int MaxEnv = 5, MaxPar = 34, Slots = 32, MaxDelay = 14, Links = 3, MaxLinkDelay = 5, HybridBands = 91;
    /// <summary>Row layout: offset of the imaginary parts and row size.</summary>
    private const int Im = 96, Stride = 192;
    private const int ApIm = 56, ApStride = 112, ApRows = Slots + MaxLinkDelay;

    private static readonly Vlc[] s_vlc = SbrContext.CreateVlcs(SbrTables.PsHuffman, SbrTables.PsHuffmanSizes, SbrTables.PsHuffmanOffsets, 9, 5);
    private static readonly float[] s_f20 = SplitFilter(SbrTables.Filter20_0), s_f34Of12 = SplitFilter(SbrTables.Filter34_0),
        s_f34Of8 = SplitFilter(SbrTables.Filter34_1), s_f34Of4 = SplitFilter(SbrTables.Filter34_2);
    private static readonly float[][] s_decay = [CreateDecay(10), CreateDecay(32)];
    /// <summary>Rows of 56 bands: [is34][re, im] phase and [is34][link][re, im] fractional delay.</summary>
    private static readonly float[][] s_phi = [CreatePhi(0), CreatePhi(1)], s_fract = [CreateFract(0), CreateFract(1)];

    private int _iidCount, _ipdCount, _iccCount, _iccMode, _envCount, _envCountOld;
    private bool _enableIid, _enableIcc, _enableExt, _enableIpd, _fineIid, _is34, _was34;
    private readonly int[] _border = new int[MaxEnv + 1];
    private readonly sbyte[] _iid = new sbyte[MaxEnv * MaxPar], _icc = new sbyte[MaxEnv * MaxPar], _ipd = new sbyte[MaxEnv * MaxPar], _opd = new sbyte[MaxEnv * MaxPar];

    private readonly float[] _inRe = new float[5 * 44], _inIm = new float[5 * 44];
    private readonly float[] _delay = new float[(MaxDelay + Slots) * Stride], _apDelay = new float[Links * ApRows * ApStride];
    private readonly float[] _peak = new float[40], _smooth = new float[40], _peakDiff = new float[40];
    /// <summary>H11, H12, H21, H22, then their imaginary parts: [8][env + 1][34].</summary>
    private readonly float[] _h = new float[8 * (MaxEnv + 1) * MaxPar];
    private readonly byte[] _opdHistory = new byte[MaxPar], _ipdHistory = new byte[MaxPar];

    // Scratch: interpolated matrix and steps per band, parameters remapped to the current resolution.
    private readonly float[] _m = new float[8 * Im], _step = new float[8 * Im], _wet = new float[Stride];
    private readonly sbyte[] _mapped = new sbyte[4 * MaxEnv * MaxPar];

    public bool Started { get; private set; }

    public void Clear()
    {
        _iidCount = _ipdCount = _iccCount = _iccMode = _envCount = _envCountOld = 0;
        _enableIid = _enableIcc = _enableExt = _enableIpd = _fineIid = _is34 = _was34 = Started = false;
        foreach (var a in (ReadOnlySpan<Array>)[_border, _iid, _icc, _ipd, _opd, _inRe, _inIm, _delay, _apDelay, _peak, _smooth, _peakDiff, _h, _opdHistory, _ipdHistory]) Array.Clear(a);
    }

    public PsContext Clone()
    {
        var c = new PsContext
        {
            _iidCount = _iidCount, _ipdCount = _ipdCount, _iccCount = _iccCount, _iccMode = _iccMode, _envCount = _envCount, _envCountOld = _envCountOld,
            _enableIid = _enableIid, _enableIcc = _enableIcc, _enableExt = _enableExt, _enableIpd = _enableIpd, _fineIid = _fineIid, _is34 = _is34, _was34 = _was34, Started = Started,
        };
        Copy(_border, c._border); Copy(_iid, c._iid); Copy(_icc, c._icc); Copy(_ipd, c._ipd); Copy(_opd, c._opd); Copy(_inRe, c._inRe); Copy(_inIm, c._inIm);
        Copy(_delay, c._delay); Copy(_apDelay, c._apDelay); Copy(_peak, c._peak); Copy(_smooth, c._smooth); Copy(_peakDiff, c._peakDiff); Copy(_h, c._h);
        Copy(_opdHistory, c._opdHistory); Copy(_ipdHistory, c._ipdHistory);
        return c;

        static void Copy<T>(T[] from, T[] to) => from.AsSpan().CopyTo(to);
    }

    // ---------------------------------------------------------------- tables

    /// <summary>Converts [band][8][re, im] to [tap][re, im][16 bands].</summary>
    private static float[] SplitFilter(ReadOnlySpan<float> f)
    {
        var r = new float[7 * 2 * 16];
        for (int q = 0; q < f.Length / 16; q++)
            for (int n = 0; n < 14; n++) r[n * 16 + q] = f[q * 16 + n];
        return r;
    }

    private static float[] CreateDecay(int cutoff)
    {
        ReadOnlySpan<float> a = [0.65143905753106f, 0.56471812200776f, 0.48954165955695f];
        var r = new float[Links * ApIm];
        for (int m = 0; m < Links; m++)
            for (int k = 0; k < ApIm; k++) r[m * ApIm + k] = a[m] * Math.Clamp(1.0f - 0.05f * (k - cutoff), 0, 1);
        return r;
    }

    private static float[] CreatePhi(int is34)
    {
        var r = new float[ApStride];
        for (int c = 0; c < 2; c++) SbrTables.PhiFract.Slice((is34 * 2 + c) * 50, 50).CopyTo(r.AsSpan(c * ApIm));
        return r;
    }

    private static float[] CreateFract(int is34)
    {
        var r = new float[Links * ApStride];
        for (int m = 0; m < Links; m++)
            for (int c = 0; c < 2; c++) SbrTables.QFract.Slice(((is34 * 2 + c) * Links + m) * 50, 50).CopyTo(r.AsSpan(m * ApStride + c * ApIm));
        return r;
    }

    // ---------------------------------------------------------------- bitstream

    private bool ReadParameters(ref BitReader br, sbyte[] par, int count, int table, int env, bool time, int mask, int limit)
    {
        var vlc = s_vlc[table];
        var row = par.AsSpan(env * MaxPar, count);
        ReadOnlySpan<sbyte> previous = par.AsSpan(Math.Max(env != 0 ? env - 1 : _envCountOld - 1, 0) * MaxPar, count);
        int val = 0;
        for (int b = 0; b < row.Length; b++)
        {
            val = ((time ? previous[b] : val) + br.ReadVlc(vlc)) & mask;
            row[b] = (sbyte)val;
            if (!Valid(row[b], limit)) return false;
        }
        return true;
    }

    /// <summary>limit 0: 0..7, otherwise the maximum magnitude.</summary>
    private static bool Valid(int v, int limit) => limit == 0 ? (uint)v <= 7 : Math.Abs(v) <= limit;

    private int IidLimit => _fineIid ? 15 : 7;

    /// <summary>ff_ps_read_data; returns the number of bits consumed.</summary>
    public int Read(ref BitReader host, int bitsLeft)
    {
        var br = host;
        int start = br.Position;
        bool header = false;
        if (ReadData(ref br, ref header))
        {
            if (header) Started = true;
            int consumed = br.Position - start;
            if (consumed <= bitsLeft)
            {
                host.Skip(consumed);
                return consumed;
            }
            Log.Error($"Expected to read {bitsLeft} PS bits actually read {consumed}.");
        }
        Started = false;
        host.Skip(bitsLeft);
        Array.Clear(_iid);
        Array.Clear(_icc);
        Array.Clear(_ipd);
        Array.Clear(_opd);
        return bitsLeft;
    }

    private bool ReadData(ref BitReader br, ref bool header)
    {
        ReadOnlySpan<byte> counts = [10, 20, 34, 10, 20, 34], ipdCounts = [5, 11, 17, 5, 11, 17], envCounts = [0, 1, 2, 4, 1, 2, 3, 4];
        header = br.ReadBit();
        if (header)
        {
            if (_enableIid = br.ReadBit())
            {
                int mode = (int)br.Read(3);
                if (mode > 5) return Fail($"iid_mode {mode} is reserved.");
                (_iidCount, _fineIid, _ipdCount) = (counts[mode], mode > 2, ipdCounts[mode]);
            }
            if (_enableIcc = br.ReadBit())
            {
                _iccMode = (int)br.Read(3);
                if (_iccMode > 5) return Fail($"icc_mode {_iccMode} is reserved.");
                _iccCount = counts[_iccMode];
            }
            _enableExt = br.ReadBit();
        }
        int frameClass = br.ReadBit1();
        _envCountOld = _envCount;
        _envCount = envCounts[frameClass * 4 + (int)br.Read(2)];
        _border[0] = -1;
        for (int e = 1; e <= _envCount; e++)
        {
            _border[e] = frameClass != 0 ? (int)br.Read(5) : (e * Slots >> System.Numerics.BitOperations.Log2((uint)_envCount)) - 1;
            if (_border[e] < _border[e - 1]) return Fail("border_position non monotone.");
        }

        if (_enableIid)
        {
            for (int e = 0; e < _envCount; e++)
            {
                bool time = br.ReadBit();
                if (!ReadParameters(ref br, _iid, _iidCount, (time ? 1 : 0) + (_fineIid ? 0 : 2), e, time, -1, IidLimit)) return Fail("illegal iid");
            }
        }
        else Array.Clear(_iid);
        if (_enableIcc)
        {
            for (int e = 0; e < _envCount; e++)
            {
                bool time = br.ReadBit();
                if (!ReadParameters(ref br, _icc, _iccCount, time ? 5 : 4, e, time, -1, 0)) return Fail("illegal icc");
            }
        }
        else Array.Clear(_icc);

        if (_enableExt)
        {
            int count = (int)br.Read(4);
            if (count == 15) count += (int)br.Read(8);
            count *= 8;
            while (count > 7)
            {
                int id = (int)br.Read(2), start = br.Position;
                count -= 2;
                if (id != 0) continue;
                if (_enableIpd = br.ReadBit())
                    for (int e = 0; e < _envCount; e++)
                    {
                        bool time = br.ReadBit();
                        ReadParameters(ref br, _ipd, _ipdCount, time ? 7 : 6, e, time, 7, 7);
                        time = br.ReadBit();
                        ReadParameters(ref br, _opd, _ipdCount, time ? 9 : 8, e, time, 7, 7);
                    }
                br.Skip(1); // reserved_ps
                count -= br.Position - start;
            }
            if (count < 0) return Fail($"ps extension overflow {count}");
            br.Skip(count);
        }

        // Fix up envelopes
        if (_envCount == 0 || _border[_envCount] < Slots - 1)
        {
            // Create a fake envelope
            int source = _envCount != 0 ? _envCount - 1 : _envCountOld - 1, target = _envCount * MaxPar;
            if (source >= 0 && source != _envCount)
            {
                if (_enableIid) _iid.AsSpan(source * MaxPar, MaxPar).CopyTo(_iid.AsSpan(target));
                if (_enableIcc) _icc.AsSpan(source * MaxPar, MaxPar).CopyTo(_icc.AsSpan(target));
                if (_enableIpd)
                {
                    _ipd.AsSpan(source * MaxPar, MaxPar).CopyTo(_ipd.AsSpan(target));
                    _opd.AsSpan(source * MaxPar, MaxPar).CopyTo(_opd.AsSpan(target));
                }
            }
            for (int b = 0; b < _iidCount; b++)
            {
                if (_enableIid && !Valid(_iid[target + b], IidLimit)) return Fail("iid_par invalid");
                if (_enableIcc && !Valid(_icc[target + b], 0)) return Fail("icc_par invalid");
            }
            _envCount++;
            _border[_envCount] = Slots - 1;
        }

        _was34 = _is34;
        if (_enableIid || _enableIcc) _is34 = _enableIid && _iidCount == 34 || _enableIcc && _iccCount == 34;
        // Baseline
        if (_enableIpd) return true;
        Array.Clear(_ipd);
        Array.Clear(_opd);
        return true;
    }

    private static bool Fail(string message)
    {
        Log.Error(message);
        return false;
    }

    /// <summary>The parametric stereo part of sbr_repeat.</summary>
    public void Repeat(int timeSlots)
    {
        if (!Started || _envCount <= 0) return;
        int last = _envCount - 1;
        if (last != 0)
            foreach (var par in (ReadOnlySpan<sbyte[]>)[_iid, _icc, _ipd, _opd]) par.AsSpan(last * MaxPar, MaxPar).CopyTo(par);
        _envCountOld = _envCount;
        _was34 = _is34;
        _envCount = 1;
        _border[0] = -1;
        _border[1] = 2 * timeSlots - 1;
    }

    // ---------------------------------------------------------------- parameter mapping

    /// <summary>Table 8.46: maps parameters of 10, 20 or 34 bands (5, 11, 17 when not full) to the current resolution.</summary>
    private Span<sbyte> Remap(sbyte[] par, int index, int count, bool full)
    {
        var all = _mapped.AsSpan(index * MaxEnv * MaxPar, MaxEnv * MaxPar);
        for (int e = 0; e < _envCount; e++)
        {
            var d = all.Slice(e * MaxPar, MaxPar);
            ReadOnlySpan<sbyte> s = par.AsSpan(e * MaxPar, MaxPar);
            if (_is34 && count is (20 or 11)) From20To34(d, s, full);
            else if (_is34 && count is (10 or 5)) From10To34(d, s, full);
            else if (!_is34 && count is (34 or 17)) From34To20(d, s, full);
            else if (!_is34 && count is (10 or 5)) From10To20(d, s, full);
            else s.CopyTo(d);
        }
        return all;
    }

    private static void From10To20(Span<sbyte> d, ReadOnlySpan<sbyte> s, bool full)
    {
        if (!full) d[10] = 0;
        for (int b = full ? 9 : 4; b >= 0; b--) d[2 * b + 1] = d[2 * b] = s[b];
    }

    private static void From34To20(Span<sbyte> d, ReadOnlySpan<sbyte> s, bool full)
    {
        d[0] = (sbyte)((2 * s[0] + s[1]) / 3);
        d[1] = (sbyte)((s[1] + 2 * s[2]) / 3);
        d[2] = (sbyte)((2 * s[3] + s[4]) / 3);
        d[3] = (sbyte)((s[4] + 2 * s[5]) / 3);
        d[4] = (sbyte)((s[6] + s[7]) / 2);
        d[5] = (sbyte)((s[8] + s[9]) / 2);
        d[6] = s[10];
        d[7] = s[11];
        d[8] = (sbyte)((s[12] + s[13]) / 2);
        d[9] = (sbyte)((s[14] + s[15]) / 2);
        d[10] = s[16];
        if (!full) return;
        d[11] = s[17];
        d[12] = s[18];
        d[13] = s[19];
        for (int i = 0; i < 4; i++) d[14 + i] = (sbyte)((s[20 + 2 * i] + s[21 + 2 * i]) / 2);
        d[18] = (sbyte)((s[28] + s[29] + s[30] + s[31]) / 4);
        d[19] = (sbyte)((s[32] + s[33]) / 2);
    }

    private static void From10To34(Span<sbyte> d, ReadOnlySpan<sbyte> s, bool full)
    {
        ReadOnlySpan<byte> map = [0, 0, 0, 1, 1, 1, 2, 2, 2, 2, 3, 3, 4, 4, 4, 4, 5, 5, 6, 6, 7, 7, 7, 7, 8, 8, 8, 8, 9, 9, 9, 9, 9, 9];
        for (int i = 0; i < (full ? 34 : 16); i++) d[i] = s[map[i]];
        if (!full) d[16] = 0;
    }

    private static ReadOnlySpan<byte> Map20To34 => [0, 0, 1, 2, 2, 3, 4, 4, 5, 5, 6, 7, 8, 8, 9, 9, 10, 11, 12, 13, 14, 14, 15, 15, 16, 16, 17, 17, 18, 18, 18, 18, 19, 19];

    private static void From20To34(Span<sbyte> d, ReadOnlySpan<sbyte> s, bool full)
    {
        for (int i = 0; i < (full ? 34 : 17); i++) d[i] = s[Map20To34[i]];
        d[1] = (sbyte)((s[0] + s[1]) / 2);
        d[4] = (sbyte)((s[2] + s[3]) / 2);
    }

    private static void From20To34(Span<float> p)
    {
        Span<float> s = stackalloc float[20];
        p[..20].CopyTo(s);
        for (int i = 0; i < 34; i++) p[i] = s[Map20To34[i]];
        p[1] = (s[0] + s[1]) * 0.5f;
        p[4] = (s[2] + s[3]) * 0.5f;
    }

    private static void From34To20(Span<float> p)
    {
        p[0] = (2 * p[0] + p[1]) * 0.33333333f;
        p[1] = (p[1] + 2 * p[2]) * 0.33333333f;
        p[2] = (2 * p[3] + p[4]) * 0.33333333f;
        p[3] = (p[4] + 2 * p[5]) * 0.33333333f;
        p[4] = (p[6] + p[7]) * 0.5f;
        p[5] = (p[8] + p[9]) * 0.5f;
        p[6] = p[10];
        p[7] = p[11];
        p[8] = (p[12] + p[13]) * 0.5f;
        p[9] = (p[14] + p[15]) * 0.5f;
        for (int i = 10; i < 14; i++) p[i] = p[i + 6];
        for (int i = 0; i < 4; i++) p[14 + i] = (p[20 + 2 * i] + p[21 + 2 * i]) * 0.5f;
        p[18] = (p[28] + p[29] + p[30] + p[31]) * 0.25f;
        p[19] = (p[32] + p[33]) * 0.5f;
    }

    private Span<float> H(int matrix, int env) => _h.AsSpan((matrix * (MaxEnv + 1) + env) * MaxPar, MaxPar);

    /// <summary>The mixing matrices of all envelopes (first part of stereo_processing).</summary>
    private void CalculateMatrices()
    {
        for (int m = 0; m < 8; m++)
        {
            var first = H(m, 0);
            if (_envCountOld != 0) H(m, _envCountOld).CopyTo(first);
            if (_is34 && !_was34) From20To34(first);
            else if (!_is34 && _was34) From34To20(first);
        }
        if (_is34 != _was34)
        {
            Array.Clear(_opdHistory);
            Array.Clear(_ipdHistory);
        }
        ReadOnlySpan<sbyte> iid = Remap(_iid, 0, _iidCount, true), icc = Remap(_icc, 1, _iccCount, true), ipd = default, opd = default;
        if (_enableIpd)
        {
            ipd = Remap(_ipd, 2, _ipdCount, false);
            opd = Remap(_opd, 3, _ipdCount, false);
        }
        ReadOnlySpan<float> lut = _iccMode < 3 ? SbrTables.HA : SbrTables.HB, reSmooth = SbrTables.PdReSmooth, imSmooth = SbrTables.PdImSmooth;
        int bands = _is34 ? 34 : 20, phaseBands = !_enableIpd ? 0 : _is34 ? 17 : 11, quant = 7 + (_fineIid ? 23 : 0);
        for (int e = 0; e < _envCount; e++)
            for (int b = 0; b < bands; b++)
            {
                int i = e * MaxPar + b;
                var h = lut.Slice(((iid[i] + quant) * 8 + icc[i]) * 4, 4);
                float h11 = h[0], h12 = h[1], h21 = h[2], h22 = h[3];
                if (b < phaseBands)
                {
                    int o = _opdHistory[b] * 8 + opd[i], p = _ipdHistory[b] * 8 + ipd[i];
                    float opdRe = reSmooth[o], opdIm = imSmooth[o], ipdRe = reSmooth[p], ipdIm = imSmooth[p];
                    _opdHistory[b] = (byte)(o & 0x3F);
                    _ipdHistory[b] = (byte)(p & 0x3F);
                    float adjRe = opdRe * ipdRe + opdIm * ipdIm, adjIm = opdIm * ipdRe - opdRe * ipdIm;
                    H(4, e + 1)[b] = h11 * opdIm;
                    H(5, e + 1)[b] = h12 * adjIm;
                    H(6, e + 1)[b] = h21 * opdIm;
                    H(7, e + 1)[b] = h22 * adjIm;
                    h11 *= opdRe;
                    h12 *= adjRe;
                    h21 *= opdRe;
                    h22 *= adjRe;
                }
                H(0, e + 1)[b] = h11;
                H(1, e + 1)[b] = h12;
                H(2, e + 1)[b] = h21;
                H(3, e + 1)[b] = h22;
            }
    }

    // ---------------------------------------------------------------- processing

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<float> L(ReadOnlySpan<float> s, int i) => Vector256.Create(s.Slice(i, 8));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void S(Vector256<float> v, Span<float> d, int i) => v.CopyTo(d.Slice(i, 8));
    /// <summary>a * b + c, rounded twice as in C: the all-pass filters are recursive.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<float> Mla(Vector256<float> a, Vector256<float> b, Vector256<float> c) => a * b + c;

    /// <summary>ff_ps_apply: splits the rows of QMF samples in left into left and right.</summary>
    /// <param name="top">Number of used QMF subbands.</param>
    public void Apply(float[] left, float[] right, int top)
    {
        bool is34 = _is34;
        int bands = is34 ? 91 : 71, allPass = is34 ? 50 : 30, shortDelay = is34 ? 62 : 42, parameters = is34 ? 34 : 20;
        int low = is34 ? 5 : 3, highStart = is34 ? 32 : 10; // QMF subbands split by the hybrid filterbank, and the first other hybrid band
        Array.Clear(right);
        top += bands - 64;
        for (int t = 0; t < MaxDelay; t++)
        {
            _delay.AsSpan(t * Stride + top, bands - top).Clear();
            _delay.AsSpan(t * Stride + Im + top, bands - top).Clear();
        }
        if (top < allPass)
            for (int t = 0; t < Links * ApRows; t++)
            {
                _apDelay.AsSpan(t * ApStride + top, allPass - top).Clear();
                _apDelay.AsSpan(t * ApStride + ApIm + top, allPass - top).Clear();
            }
        if (is34 != _was34)
            foreach (var state in (ReadOnlySpan<float[]>)[_peak, _smooth, _peakDiff, _delay, _apDelay]) Array.Clear(state);

        for (int i = 0; i < 5; i++)
            for (int j = 0; j < 38; j++)
            {
                _inRe[i * 44 + 6 + j] = left[j * SbrContext.HighStride + i];
                _inIm[i * 44 + 6 + j] = left[j * SbrContext.HighStride + SbrContext.HighIm + i];
            }
        CalculateMatrices();
        ReadOnlySpan<sbyte> bandMap = is34 ? SbrTables.KToI34 : SbrTables.KToI20;
        int next = 0;
        for (int e = 0; e < _envCount; e++)
        {
            int start = _border[e] + 1, stop = Math.Min(_border[e + 1] + 1, Slots);
            if (stop <= start) continue;
            PrepareInterpolation(e, 1.0f / (_border[e + 1] - _border[e]), bandMap);
            for (; next < stop; next++) ProcessSlot(next, _enableIpd);
        }
        if (next < Slots)
        {
            // The envelopes of a repeated frame of 960 samples end earlier: the reference leaves the dry and wet signals unmixed.
            Array.Clear(_m);
            Array.Clear(_step);
            _m.AsSpan(0, Im).Fill(1);
            _m.AsSpan(3 * Im, Im).Fill(1);
            for (; next < Slots; next++) ProcessSlot(next, false);
        }

        // Keep the last samples as history.
        for (int i = 0; i < 5; i++)
        {
            _inRe.AsSpan(i * 44 + 32, 6).CopyTo(_inRe.AsSpan(i * 44));
            _inIm.AsSpan(i * 44 + 32, 6).CopyTo(_inIm.AsSpan(i * 44));
        }
        _delay.AsSpan(Slots * Stride).CopyTo(_delay);
        for (int m = 0; m < Links; m++) _apDelay.AsSpan((m * ApRows + Slots) * ApStride, MaxLinkDelay * ApStride).CopyTo(_apDelay.AsSpan(m * ApRows * ApStride));

        void ProcessSlot(int n, bool phases)
        {
            Span<float> qmfLeft = left.AsSpan(n * SbrContext.HighStride, SbrContext.HighStride), qmfRight = right.AsSpan(n * SbrContext.HighStride, SbrContext.HighStride);
            var dry = _delay.AsSpan((MaxDelay + n) * Stride, Stride);
            Split(n, dry, is34);
            qmfLeft[low..64].CopyTo(dry[highStart..]);
            qmfLeft.Slice(SbrContext.HighIm + low, 64 - low).CopyTo(dry[(Im + highStart)..]);
            Decorrelate(n, dry, _wet, is34, bands, allPass, shortDelay, parameters);
            Mix(dry, qmfLeft, qmfRight, phases, is34, low, highStart, bands);
        }
    }

    /// <summary>Hybrid analysis of the lowest QMF subbands.</summary>
    private void Split(int n, Span<float> row, bool is34)
    {
        if (is34)
        {
            Filter(n, 0, s_f34Of12, 12, row);
            Filter(n, 1, s_f34Of8, 8, row[12..]);
            Filter(n, 2, s_f34Of4, 4, row[20..]);
            Filter(n, 3, s_f34Of4, 4, row[24..]);
            Filter(n, 4, s_f34Of4, 4, row[28..]);
            return;
        }
        Span<float> t = stackalloc float[Im + 16];
        Filter(n, 0, s_f20, 8, t);
        for (int c = 0; c <= Im; c += Im)
        {
            row[c] = t[c + 6];
            row[c + 1] = t[c + 7];
            row[c + 2] = t[c];
            row[c + 3] = t[c + 1];
            row[c + 4] = t[c + 2] + t[c + 5];
            row[c + 5] = t[c + 3] + t[c + 4];
        }
        // A symmetric real filter splits the subbands 1 and 2 into two.
        for (int c = 0; c <= Im; c += Im)
            for (int b = 1; b < 3; b++)
            {
                ReadOnlySpan<float> x = (c == 0 ? _inRe : _inIm).AsSpan(b * 44 + n, 13);
                float inPhase = 0.5f * x[6], outOfPhase = 0.01899487526049f * (x[1] + x[11]) + -0.07293139167538f * (x[3] + x[9]) + 0.30596630545168f * (x[5] + x[7]);
                (float sum, float difference) = (inPhase + outOfPhase, inPhase - outOfPhase);
                (row[c + 4 + 2 * b], row[c + 5 + 2 * b]) = b == 1 ? (difference, sum) : (sum, difference);
            }
    }

    /// <summary>ps_hybrid_analysis: a complex filter with the given number of outputs.</summary>
    private void Filter(int n, int band, float[] filter, int count, Span<float> row)
    {
        ReadOnlySpan<float> re = _inRe.AsSpan(band * 44 + n, 13), im = _inIm.AsSpan(band * 44 + n, 13), f = filter;
        for (int q = 0; q < count; q += 8)
        {
            var center = L(f, 12 * 16 + q);
            Vector256<float> sumRe = center * re[6], sumIm = center * im[6];
            for (int j = 0; j < 6; j++)
            {
                Vector256<float> fr = L(f, 2 * j * 16 + q), fi = L(f, (2 * j + 1) * 16 + q);
                sumRe = Mla(fr, Vector256.Create(re[j] + re[12 - j]), Mla(-fi, Vector256.Create(im[j] - im[12 - j]), sumRe));
                sumIm = Mla(fr, Vector256.Create(im[j] + im[12 - j]), Mla(fi, Vector256.Create(re[j] - re[12 - j]), sumIm));
            }
            S(sumRe, row, q);
            S(sumIm, row, q + Im);
        }
    }

    /// <summary>Decorrelation and transient reduction of one slot.</summary>
    private void Decorrelate(int n, ReadOnlySpan<float> dry, Span<float> wet, bool is34, int bands, int allPass, int shortDelay, int parameters)
    {
        ReadOnlySpan<sbyte> bandMap = is34 ? SbrTables.KToI34 : SbrTables.KToI20;
        Span<float> energy = stackalloc float[Im], power = stackalloc float[40], gain = stackalloc float[Im];
        power.Clear();
        for (int k = 0; k < bands; k += 8)
        {
            Vector256<float> re = L(dry, k), im = L(dry, k + Im);
            S(Mla(re, re, im * im), energy, k);
        }
        for (int k = 0; k < bandMap.Length; k++) power[bandMap[k]] += energy[k];

        // Transient detection
        for (int i = 0; i < parameters; i += 8)
        {
            var p = L(power, i);
            var peak = Vector256.MaxNative(L(_peak, i) * 0.76592833836465f, p);
            S(peak, _peak, i);
            Vector256<float> smooth = L(_smooth, i), difference = L(_peakDiff, i);
            smooth += 0.25f * (p - smooth);
            difference += 0.25f * (peak - p - difference);
            S(smooth, _smooth, i);
            S(difference, _peakDiff, i);
            var denominator = 1.5f * difference;
            S(Vector256.ConditionalSelect(Vector256.GreaterThan(denominator, smooth), smooth / denominator, Vector256<float>.One), power, i);
        }
        for (int k = 0; k < bandMap.Length; k++) gain[k] = power[bandMap[k]];

        // All-pass filters: the fractional delays z^-2 and z^-(3 + m) of the links
        ReadOnlySpan<float> source = _delay.AsSpan((MaxDelay + n - 2) * Stride, Stride), phi = s_phi[is34 ? 1 : 0], fract = s_fract[is34 ? 1 : 0], decay = s_decay[is34 ? 1 : 0];
        Span<float> links = _apDelay;
        for (int k = 0; k < allPass; k += 8)
        {
            Vector256<float> re = L(source, k), im = L(source, k + Im), fRe = L(phi, k), fIm = L(phi, k + ApIm);
            Vector256<float> inRe = Mla(re, fRe, -(im * fIm)), inIm = Mla(re, fIm, im * fRe);
            for (int m = 0; m < Links; m++)
            {
                Span<float> read = links.Slice((m * ApRows + n + 2 - m) * ApStride, ApStride), write = links.Slice((m * ApRows + n + 5) * ApStride, ApStride);
                var a = L(decay, m * ApIm + k);
                (re, im, fRe, fIm) = (L(read, k), L(read, k + ApIm), L(fract, m * ApStride + k), L(fract, m * ApStride + ApIm + k));
                Vector256<float> outRe = Mla(re, fRe, -(im * fIm)) - a * inRe, outIm = Mla(re, fIm, im * fRe) - a * inIm;
                S(Mla(a, outRe, inRe), write, k);
                S(Mla(a, outIm, inIm), write, k + ApIm);
                (inRe, inIm) = (outRe, outIm);
            }
            var g = L(gain, k);
            S(inRe * g, wet, k);
            S(inIm * g, wet, k + Im);
        }
        // The other bands are only delayed, by 14 slots and by one.
        source = _delay.AsSpan(n * Stride, Stride);
        for (int k = allPass; k < shortDelay; k += 8)
        {
            var g = L(gain, k);
            S(L(source, k) * g, wet, k);
            S(L(source, k + Im) * g, wet, k + Im);
        }
        source = _delay.AsSpan((MaxDelay + n - 1) * Stride, Stride);
        for (int k = shortDelay; k < bands; k += 8)
        {
            int at = Math.Min(k, Im - 8);
            var g = L(gain, at);
            S(L(source, at) * g, wet, at);
            S(L(source, at + Im) * g, wet, at + Im);
        }
    }

    private void PrepareInterpolation(int env, float width, ReadOnlySpan<sbyte> bandMap)
    {
        for (int m = 0; m < (_enableIpd ? 8 : 4); m++)
        {
            ReadOnlySpan<float> from = H(m, env), to = H(m, env + 1);
            Span<float> value = _m.AsSpan(m * Im, Im), step = _step.AsSpan(m * Im, Im);
            for (int k = 0; k < bandMap.Length; k++)
            {
                int b = bandMap[k];
                float h = from[b];
                if (m >= 4 && (_is34 ? k is >= 9 and <= 13 : k <= 1)) h = -h;
                value[k] = h;
                step[k] = (to[b] - h) * width;
            }
        }
    }

    /// <summary>Mixes the dry and wet signals to left and right, and the hybrid synthesis.</summary>
    private void Mix(ReadOnlySpan<float> dry, Span<float> left, Span<float> right, bool phases, bool is34, int low, int highStart, int bands)
    {
        Span<float> l = stackalloc float[Stride], r = stackalloc float[Stride], h = _m;
        ReadOnlySpan<float> step = _step, wet = _wet;
        for (int k = 0; k < bands; k += 8)
        {
            Vector256<float> h0 = L(h, k) + L(step, k), h1 = L(h, k + Im) + L(step, k + Im), h2 = L(h, k + 2 * Im) + L(step, k + 2 * Im), h3 = L(h, k + 3 * Im) + L(step, k + 3 * Im);
            S(h0, h, k);
            S(h1, h, k + Im);
            S(h2, h, k + 2 * Im);
            S(h3, h, k + 3 * Im);
            Vector256<float> sRe = L(dry, k), sIm = L(dry, k + Im), dRe = L(wet, k), dIm = L(wet, k + Im);
            Vector256<float> lRe = Mla(h0, sRe, h2 * dRe), lIm = Mla(h0, sIm, h2 * dIm), rRe = Mla(h1, sRe, h3 * dRe), rIm = Mla(h1, sIm, h3 * dIm);
            if (phases)
            {
                h0 = L(h, k + 4 * Im) + L(step, k + 4 * Im);
                h1 = L(h, k + 5 * Im) + L(step, k + 5 * Im);
                h2 = L(h, k + 6 * Im) + L(step, k + 6 * Im);
                h3 = L(h, k + 7 * Im) + L(step, k + 7 * Im);
                S(h0, h, k + 4 * Im);
                S(h1, h, k + 5 * Im);
                S(h2, h, k + 6 * Im);
                S(h3, h, k + 7 * Im);
                lRe -= Mla(h0, sIm, h2 * dIm);
                lIm += Mla(h0, sRe, h2 * dRe);
                rRe -= Mla(h1, sIm, h3 * dIm);
                rIm += Mla(h1, sRe, h3 * dRe);
            }
            S(lRe, l, k);
            S(lIm, l, k + Im);
            S(rRe, r, k);
            S(rIm, r, k + Im);
        }
        Join(l, left);
        Join(r, right);

        void Join(ReadOnlySpan<float> x, Span<float> qmf)
        {
            for (int c = 0; c < 2; c++, x = x[Im..], qmf = qmf[SbrContext.HighIm..])
            {
                if (is34)
                {
                    qmf[0] = Sum(x[..12]);
                    qmf[1] = Sum(x.Slice(12, 8));
                    for (int i = 0; i < 3; i++) qmf[2 + i] = Sum(x.Slice(20 + 4 * i, 4));
                }
                else
                {
                    qmf[0] = Sum(x[..6]);
                    qmf[1] = x[6] + x[7];
                    qmf[2] = x[8] + x[9];
                }
                x.Slice(highStart, 64 - low).CopyTo(qmf[low..]);
                if (c != 0) break;
            }
        }

        static float Sum(ReadOnlySpan<float> x)
        {
            float s = 0;
            foreach (float v in x) s += v;
            return s;
        }
    }
}
