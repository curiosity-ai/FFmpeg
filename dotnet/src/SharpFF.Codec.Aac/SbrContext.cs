// Port of the parsing parts of libavcodec/aacsbr_template.c and aacsbr_common.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Aac;

/// <summary>Per channel SBR data.</summary>
internal sealed class SbrChannel
{
    public const int SynthesisSize = (1280 - 128) * 2, Bands = 48;

    public int FrameClass, EnvCount, NoiseCount, OldEnvEnd;
    public bool AddHarmonicFlag, AmpRes;
    public readonly byte[] FreqRes = new byte[9], TEnv = new byte[9], TNoise = new byte[3];
    public readonly bool[] DeltaEnv = new bool[9], DeltaNoise = new bool[2], AddHarmonic = new bool[Bands];
    /// <summary>[current, previous][5].</summary>
    public readonly byte[] InvfMode = new byte[10];
    /// <summary>l_APrev and l_A.</summary>
    public int EaPrevious, Ea;
    public readonly float[] Chirp = new float[6];
    /// <summary>Envelope and noise scalefactors [9 or 3][48 or 5].</summary>
    public readonly byte[] EnvQ = new byte[9 * Bands], NoiseQ = new byte[3 * 5], SIndex = new byte[9 * Bands];
    public readonly float[] Env = new float[9 * Bands], Noise = new float[3 * 5];
    public int NoiseIndex, SineIndex;

    // Filterbank state, see SbrContext.Process for the layouts.
    public readonly float[] Synthesis = new float[SynthesisSize], Analysis = new float[1312];
    public int SynthesisOffset = SynthesisSize - (1280 - 128), Current;
    public readonly float[] W = new float[2 * 32 * SbrContext.LowStride], Y = new float[2 * 38 * SbrContext.HighStride];
    public readonly float[] GTemp = new float[42 * SbrContext.GainStride], QTemp = new float[42 * SbrContext.GainStride];

    public void Clear()
    {
        FrameClass = EnvCount = NoiseCount = OldEnvEnd = EaPrevious = Ea = NoiseIndex = SineIndex = Current = 0;
        AddHarmonicFlag = AmpRes = false;
        foreach (var a in (ReadOnlySpan<Array>)[FreqRes, TEnv, TNoise, DeltaEnv, DeltaNoise, AddHarmonic, InvfMode, Chirp, EnvQ, NoiseQ, SIndex, Env, Noise, Synthesis, Analysis, W, Y, GTemp, QTemp])
            Array.Clear(a);
        SynthesisOffset = SynthesisSize - (1280 - 128);
    }

    public void CopyFrom(SbrChannel o)
    {
        (FrameClass, EnvCount, NoiseCount, OldEnvEnd, AddHarmonicFlag, AmpRes) = (o.FrameClass, o.EnvCount, o.NoiseCount, o.OldEnvEnd, o.AddHarmonicFlag, o.AmpRes);
        (EaPrevious, Ea, NoiseIndex, SineIndex, SynthesisOffset, Current) = (o.EaPrevious, o.Ea, o.NoiseIndex, o.SineIndex, o.SynthesisOffset, o.Current);
        Copy(o.FreqRes, FreqRes); Copy(o.TEnv, TEnv); Copy(o.TNoise, TNoise); Copy(o.InvfMode, InvfMode); Copy(o.EnvQ, EnvQ); Copy(o.NoiseQ, NoiseQ); Copy(o.SIndex, SIndex);
        Copy(o.DeltaEnv, DeltaEnv); Copy(o.DeltaNoise, DeltaNoise); Copy(o.AddHarmonic, AddHarmonic);
        Copy(o.Chirp, Chirp); Copy(o.Env, Env); Copy(o.Noise, Noise); Copy(o.Synthesis, Synthesis); Copy(o.Analysis, Analysis); Copy(o.W, W); Copy(o.Y, Y);
        Copy(o.GTemp, GTemp); Copy(o.QTemp, QTemp);
    }

    private static void Copy<T>(T[] from, T[] to) => from.AsSpan().CopyTo(to);
}

/// <summary>Spectral band replication of one channel element.</summary>
internal sealed partial class SbrContext(ElementType type) : IStereoReader
{
    /// <summary>Spectrum parameters that invoke a reset if they differ from the previous header.</summary>
    private record struct SpectrumParameters(int StartFreq, int StopFreq, int XoverBand, int FreqScale, int AlterScale, int NoiseBands);
    private static readonly SpectrumParameters s_none = new(-1, -1, -1, -1, -1, -1);

    private static readonly Vlc[] s_vlc = CreateVlcs(SbrTables.Huffman, SbrTables.HuffmanSizes, SbrTables.HuffmanOffsets, 9, 9);
    private const int TEnv15 = 0, FEnv15 = 1, TEnvBal15 = 2, FEnvBal15 = 3, TEnv30 = 4, FEnv30 = 5, TEnvBal30 = 6, FEnvBal30 = 7, TNoise30 = 8, TNoiseBal30 = 9;

    public int SampleRate;
    private int _type = (int)type;
    private bool _start, _ready, _reset, _pushed, _ampResHeader, _coupling, _interpolate = false;
    private bool _smoothing; // bs_smoothing_mode == 0
    private SpectrumParameters _spectrum = s_none;
    private int _limiterBands, _limiterGains;
    private int _k0, _k1, _k2, _kxOld, _kx = 32, _mOld, _m, _masterCount, _lowCount, _highCount, _noiseCount, _limCount, _patchCount;
    private int[] _master = new int[49], _low = new int[25], _high = new int[49], _noise = new int[6], _lim = new int[56], _patchSize = new int[6], _patchStart = new int[6];
    private readonly SbrChannel _ch0 = new() { Ea = -1 }, _ch1 = new() { Ea = -1 };
    private PsContext? _ps;

    internal static Vlc[] CreateVlcs(ReadOnlySpan<byte> table, ReadOnlySpan<byte> sizes, ReadOnlySpan<sbyte> offsets, int bits, int bitsFrom6)
    {
        var result = new Vlc[10];
        Span<sbyte> lengths = stackalloc sbyte[128];
        Span<int> symbols = stackalloc int[128];
        for (int i = 0; i < 10; i++)
        {
            int n = sizes[i];
            for (int j = 0; j < n; j++) (symbols[j], lengths[j]) = (table[2 * j], (sbyte)table[2 * j + 1]);
            result[i] = Vlc.FromLengths(i < 6 ? bits : bitsFrom6, lengths[..n], symbols[..n], offsets[i]);
            table = table[(2 * n)..];
        }
        return result;
    }

    /// <summary>A header was read and the frequency tables are valid; the same for parametric stereo.</summary>
    int IStereoReader.SampleRate => SampleRate;
    void IStereoReader.ReadExtension(BitReader reader, bool crc, int size, ref bool ps) => ReadExtension(reader, crc, size, ElementType.Sce, false, true, ref ps);
    public bool Started => _start;
    public bool PsStarted => _ps is { Started: true };
    public void StopPs() => _ps?.Clear();

    public void Reset()
    {
        _ch0.Clear();
        _ch1.Clear();
        _ps?.Clear();
        SampleRate = 0;
        _ready = _reset = _pushed = _ampResHeader = _coupling = _interpolate = _smoothing = false;
        _limiterBands = _limiterGains = _k0 = _k1 = _k2 = _kxOld = _mOld = _masterCount = _lowCount = _highCount = _noiseCount = _limCount = _patchCount = 0;
        foreach (var t in (ReadOnlySpan<int[]>)[_master, _low, _high, _noise, _lim, _patchSize, _patchStart]) Array.Clear(t);
        TurnOff();
    }

    /// <summary>A copy with its own filter history; the scratch buffers are shared.</summary>
    public SbrContext Clone()
    {
        var c = new SbrContext((ElementType)_type)
        {
            SampleRate = SampleRate, _usac = _usac, _start = _start, _ready = _ready, _reset = _reset, _pushed = _pushed, _ampResHeader = _ampResHeader, _coupling = _coupling,
            _interpolate = _interpolate, _smoothing = _smoothing, _spectrum = _spectrum, _limiterBands = _limiterBands, _limiterGains = _limiterGains,
            _k0 = _k0, _k1 = _k1, _k2 = _k2, _kxOld = _kxOld, _kx = _kx, _mOld = _mOld, _m = _m, _masterCount = _masterCount, _lowCount = _lowCount, _highCount = _highCount,
            _noiseCount = _noiseCount, _limCount = _limCount, _patchCount = _patchCount,
            _master = [.. _master], _low = [.. _low], _high = [.. _high], _noise = [.. _noise], _lim = [.. _lim], _patchSize = [.. _patchSize], _patchStart = [.. _patchStart],
            _ps = _ps?.Clone(), _work = _work,
        };
        c._ch0.CopyFrom(_ch0);
        c._ch1.CopyFrom(_ch1);
        return c;
    }

    /// <summary>Places SBR in pure upsampling mode.</summary>
    public void TurnOff()
    {
        _start = _ready = _usac = false;
        _kx = 32; // typo in the specification, kx' inits to 32
        _m = 0;
        _ch0.Ea = _ch1.Ea = -1;
        _spectrum = s_none;
    }

    // ---------------------------------------------------------------- frequency band tables

    private static bool Contains(ReadOnlySpan<int> table, int value) => table.Contains(value);

    /// <summary>Limiter frequency band table (14496-3 sp04 p198).</summary>
    private void MakeLimiterTable()
    {
        if (_limiterBands <= 0)
        {
            (_lim[0], _lim[1], _limCount) = (_low[0], _low[_lowCount], 1);
            return;
        }
        float bandsPerOctave = _limiterBands switch { 1 => 1.32715174233856803909f, 2 => 1.18509277094158210129f, _ => 1.11987160404675912501f };
        Span<int> borders = stackalloc int[7];
        borders[0] = _kx;
        for (int k = 1; k <= _patchCount; k++) borders[k] = borders[k - 1] + _patchSize[k - 1];
        borders = borders[..(_patchCount + 1)];
        var lim = _lim;
        _low.AsSpan(0, _lowCount + 1).CopyTo(lim);
        if (_patchCount > 1) borders[1.._patchCount].CopyTo(lim.AsSpan(_lowCount + 1));
        lim.AsSpan(0, _patchCount + _lowCount).Sort();
        _limCount = _lowCount + _patchCount - 1;
        for (int i = 1, o = 0; o < _limCount;)
        {
            if (lim[i] >= lim[o] * bandsPerOctave) lim[++o] = lim[i++];
            else if (lim[i] == lim[o] || !Contains(borders, lim[i]))
            {
                i++;
                _limCount--;
            }
            else if (!Contains(borders, lim[o]))
            {
                lim[o] = lim[i++];
                _limCount--;
            }
            else lim[++o] = lim[i++];
        }
    }

    private static void MakeBands(Span<int> bands, int start, int stop)
    {
        float step = MathF.Pow((float)stop / start, 1.0f / bands.Length), prod = start;
        int previous = start;
        for (int k = 0; k < bands.Length - 1; k++)
        {
            prod *= step;
            int present = (int)MathF.Round(prod);
            bands[k] = present - previous;
            previous = present;
        }
        if (bands.Length > 0) bands[^1] = stop - previous;
    }

    private bool CheckMaster()
    {
        if (_masterCount > 0 && _spectrum.XoverBand < _masterCount) return true;
        Log.Error(_masterCount <= 0 ? $"Invalid n_master: {_masterCount}" : $"Invalid bitstream, crossover band index beyond array bounds: {_spectrum.XoverBand}");
        return false;
    }

    /// <summary>Master frequency band table (14496-3 sp04 p194).</summary>
    private bool MakeMasterTable()
    {
        int row = SampleRate switch
        {
            16000 => 0, 22050 => 1, 24000 => 2, 32000 => 3, 44100 or 48000 or 64000 => 4, 88200 or 96000 or 128000 or 176400 or 192000 => 5, _ => -1,
        };
        if (row < 0) return Fail($"Unsupported sample rate for SBR: {SampleRate}");
        var sp = _spectrum;
        int temp = SampleRate < 32000 ? 3000 : SampleRate < 64000 ? 4000 : 5000;
        int startMin = ((temp << 7) + (SampleRate >> 1)) / SampleRate, stopMin = ((temp << 8) + (SampleRate >> 1)) / SampleRate;
        _k0 = startMin + SbrTables.FreqOffset[row * 16 + sp.StartFreq];
        if (sp.StopFreq < 14)
        {
            _k2 = stopMin;
            Span<int> stops = stackalloc int[13];
            MakeBands(stops, stopMin, 64);
            stops.Sort();
            foreach (int s in stops[..sp.StopFreq]) _k2 += s;
        }
        else _k2 = (sp.StopFreq - 12) * _k0;
        _k2 = Math.Min(64, _k2);

        // Requirements (14496-3 sp04 p205)
        int max = SampleRate <= 32000 ? 48 : SampleRate == 44100 ? 35 : 32;
        if (_k2 - _k0 > max) return Fail($"Invalid bitstream, too many QMF subbands: {_k2 - _k0}");

        var master = _master;
        if (sp.FreqScale == 0)
        {
            int dk = sp.AlterScale + 1;
            _masterCount = (_k2 - _k0 + (dk & 2)) >> dk << 1;
            if (!CheckMaster()) return false;
            master.AsSpan(1, _masterCount).Fill(dk);
            int diff = _k2 - _k0 - _masterCount * dk;
            if (diff < 0)
            {
                master[1]--;
                if (diff < -1) master[2]--;
            }
            else if (diff != 0) master[_masterCount]++;
            master[0] = _k0;
            for (int k = 1; k <= _masterCount; k++) master[k] += master[k - 1];
            return true;
        }

        int halfBands = 7 - sp.FreqScale; // bs_freq_scale = {1,2,3}
        bool two = 49 * _k2 > 110 * _k0;
        _k1 = two ? 2 * _k0 : _k2;
        int bands0 = (int)MathF.Round(halfBands * MathF.Log2(_k1 / (float)_k0)) * 2;
        if (bands0 is <= 0 or > 48) return Fail($"Invalid num_bands_0: {bands0}");
        Span<int> vk0 = stackalloc int[49];
        MakeBands(vk0.Slice(1, bands0), _k0, _k1);
        vk0.Slice(1, bands0).Sort();
        int max0 = vk0[bands0];
        vk0[0] = _k0;
        for (int k = 1; k <= bands0; k++)
        {
            if (vk0[k] <= 0) return Fail($"Invalid vDk0[{k}]: {vk0[k]}");
            vk0[k] += vk0[k - 1];
        }
        _masterCount = bands0;
        if (two)
        {
            Span<int> vk1 = stackalloc int[49];
            float invWarp = sp.AlterScale != 0 ? 0.76923076923076923077f : 1.0f;
            int bands1 = (int)MathF.Round(halfBands * invWarp * MathF.Log2(_k2 / (float)_k1)) * 2;
            if (bands1 is < 0 or > 48 || bands0 + bands1 > 48) return Fail($"Invalid num_bands_1: {bands1}");
            var v = vk1.Slice(1, bands1);
            MakeBands(v, _k1, _k2);
            v.Sort();
            if (bands1 > 0 && v[0] < max0)
            {
                int change = Math.Min(max0 - v[0], (v[^1] - v[0]) >> 1);
                v[0] += change;
                v[^1] -= change;
                v.Sort();
            }
            vk1[0] = _k1;
            for (int k = 1; k <= bands1; k++)
            {
                if (vk1[k] <= 0) return Fail($"Invalid vDk1[{k}]: {vk1[k]}");
                vk1[k] += vk1[k - 1];
            }
            _masterCount += bands1;
            if (!CheckMaster()) return false;
            v.CopyTo(master.AsSpan(bands0 + 1));
        }
        else if (!CheckMaster()) return false;
        vk0[..(bands0 + 1)].CopyTo(master);
        return true;
    }

    private static bool Fail(string message)
    {
        Log.Error(message);
        return false;
    }

    /// <summary>High frequency generation, patch construction (14496-3 sp04 p216 fig. 4.46).</summary>
    private bool MakePatches()
    {
        int lastK = -1, lastMsb = -1, sb = 0, msb = _k0, usb = _kx, k = 0;
        int goal = ((1000 << 11) + (SampleRate >> 1)) / SampleRate;
        _patchCount = 0;
        if (goal < _kx + _m) while (_master[k] < goal) k++;
        else k = _masterCount;
        do
        {
            int odd = 0;
            if (k == lastK && msb == lastMsb) return Fail("patch construction failed");
            (lastK, lastMsb) = (k, msb);
            for (int i = k; i == k || sb > _k0 - 1 + msb - odd; i--)
            {
                if (i < 0) return Fail("patch construction failed");
                sb = _master[i];
                odd = sb + _k0 & 1;
            }
            // Requirements (14496-3 sp04 p205) sets the maximum number of patches to 5. After this check the final number of
            // patches can still be six which is illegal however the Coding Technologies decoder check stream has a final count of 6.
            if (_patchCount > 5) return Fail($"Too many patches: {_patchCount}");
            int size = Math.Max(sb - usb, 0);
            (_patchSize[_patchCount], _patchStart[_patchCount]) = (size, _k0 - odd - size);
            if (size > 0)
            {
                usb = msb = sb;
                _patchCount++;
            }
            else msb = _kx;
            if (_master[k] - sb < 3) k = _masterCount;
        }
        while (sb != _kx + _m);
        if (_patchCount > 1 && _patchSize[_patchCount - 1] < 3) _patchCount--;
        return true;
    }

    /// <summary>Derived frequency band tables (14496-3 sp04 p197).</summary>
    private bool MakeDerivedTables()
    {
        _highCount = _masterCount - _spectrum.XoverBand;
        _lowCount = (_highCount + 1) >> 1;
        _master.AsSpan(_spectrum.XoverBand, _highCount + 1).CopyTo(_high);
        _m = _high[_highCount] - _high[0];
        _kx = _high[0];
        // Requirements (14496-3 sp04 p205)
        if (_kx + _m > 64) return Fail($"Stop frequency border too high: {_kx + _m}");
        if (_kx > 32) return Fail($"Start frequency border too high: {_kx}");
        _low[0] = _high[0];
        for (int k = 1; k <= _lowCount; k++) _low[k] = _high[2 * k - (_highCount & 1)];
        _noiseCount = Math.Max(1, (int)MathF.Round(_spectrum.NoiseBands * MathF.Log2(_k2 / (float)_kx))); // 0 <= bs_noise_bands <= 3
        if (_noiseCount > 5)
        {
            Log.Error($"Too many noise floor scale factors: {_noiseCount}");
            _noiseCount = 1;
            return false;
        }
        _noise[0] = _low[0];
        for (int k = 1, t = 0; k <= _noiseCount; k++)
        {
            t += (_lowCount - t) / (_noiseCount + 1 - k);
            _noise[k] = _low[t];
        }
        if (!MakePatches()) return false;
        MakeLimiterTable();
        _ch0.NoiseIndex = _ch1.NoiseIndex = 0;
        return true;
    }

    // ---------------------------------------------------------------- bitstream

    private void SetSpectrum(SpectrumParameters sp)
    {
        if (sp != _spectrum) _reset = true;
        _spectrum = sp;
    }

    private void ReadHeader(ref BitReader br, bool usac)
    {
        int oldLimiterBands = _limiterBands;
        _start = true;
        _ready = false;
        _usac = usac;
        if (!usac) _ampResHeader = br.ReadBit();
        SpectrumParameters sp = new((int)br.Read(4), (int)br.Read(4), usac ? _spectrum.XoverBand : (int)br.Read(3), 2, 1, 2);
        br.Skip(2); // bs_reserved
        bool extra1 = br.ReadBit(), extra2 = br.ReadBit();
        if (extra1) sp = sp with { FreqScale = (int)br.Read(2), AlterScale = br.ReadBit1(), NoiseBands = (int)br.Read(2) };
        SetSpectrum(sp);
        (_limiterBands, _limiterGains, _interpolate, _smoothing) = extra2 ? ((int)br.Read(2), (int)br.Read(2), br.ReadBit(), !br.ReadBit()) : (2, 2, true, false);
        if (_limiterBands != oldLimiterBands && !_reset) MakeLimiterTable();
    }

    private static void ReadBits(ref BitReader br, Span<bool> v)
    {
        foreach (ref bool b in v) b = br.ReadBit();
    }

    private static void ReadBits(ref BitReader br, Span<byte> v)
    {
        foreach (ref byte b in v) b = (byte)br.ReadBit1();
    }

    private bool ReadGrid(ref BitReader br, SbrChannel d, int slots)
    {
        ReadOnlySpan<byte> ceilLog2 = [0, 1, 2, 2, 3, 3];
        int pointer = 0, trail = slots, lead, trailing, old = d.EnvCount;
        d.FreqRes[0] = d.FreqRes[old];
        d.AmpRes = _ampResHeader;
        d.OldEnvEnd = d.TEnv[old];
        var t = d.TEnv;
        int frameClass = (int)br.Read(2), n;
        switch (frameClass)
        {
            case 0: // FIXFIX
                n = 1 << (int)br.Read(2);
                if (n > (_usac ? 8 : 5)) return Fail($"Invalid bitstream, too many SBR envelopes in FIXFIX type SBR frame: {n}");
                d.EnvCount = n;
                if (n == 1) d.AmpRes = false;
                t[0] = 0;
                t[n] = (byte)trail;
                trail = (trail + (n >> 1)) / n;
                for (int i = 0; i < n - 1; i++) t[i + 1] = (byte)(t[i] + trail);
                d.FreqRes.AsSpan(1, n).Fill((byte)br.ReadBit1());
                break;
            case 1: // FIXVAR
                trail += (int)br.Read(2);
                trailing = (int)br.Read(2);
                d.EnvCount = n = trailing + 1;
                t[0] = 0;
                t[n] = (byte)trail;
                for (int i = trailing; i > 0; i--) t[i] = (byte)(t[i + 1] - 2 * (int)br.Read(2) - 2);
                pointer = (int)br.Read(ceilLog2[n]);
                for (int i = 0; i < n; i++) d.FreqRes[n - i] = (byte)br.ReadBit1();
                break;
            case 2: // VARFIX
                t[0] = (byte)br.Read(2);
                lead = (int)br.Read(2);
                d.EnvCount = n = lead + 1;
                t[n] = (byte)trail;
                for (int i = 0; i < lead; i++) t[i + 1] = (byte)(t[i] + 2 * (int)br.Read(2) + 2);
                pointer = (int)br.Read(ceilLog2[n]);
                ReadBits(ref br, d.FreqRes.AsSpan(1, n));
                break;
            default: // VARVAR
                t[0] = (byte)br.Read(2);
                trail += (int)br.Read(2);
                lead = (int)br.Read(2);
                trailing = (int)br.Read(2);
                n = lead + trailing + 1;
                if (n > 5) return Fail($"Invalid bitstream, too many SBR envelopes in VARVAR type SBR frame: {n}");
                d.EnvCount = n;
                t[n] = (byte)trail;
                for (int i = 0; i < lead; i++) t[i + 1] = (byte)(t[i] + 2 * (int)br.Read(2) + 2);
                for (int i = n - 1; i >= n - trailing; i--) t[i] = (byte)(t[i + 1] - 2 * (int)br.Read(2) - 2);
                pointer = (int)br.Read(ceilLog2[n]);
                ReadBits(ref br, d.FreqRes.AsSpan(1, n));
                break;
        }
        d.FrameClass = frameClass;
        if (pointer > n + 1) return Fail($"Invalid bitstream, bs_pointer points to a middle noise border outside the time borders table: {pointer}");
        for (int i = 1; i <= n; i++)
            if (t[i - 1] >= t[i]) return Fail("Not strictly monotone time borders");

        d.NoiseCount = n > 1 ? 2 : 1;
        d.TNoise[0] = t[0];
        d.TNoise[d.NoiseCount] = t[n];
        if (n > 1)
            d.TNoise[1] = t[frameClass switch
            {
                0 => n >> 1,
                1 or 3 => n - Math.Max(pointer - 1, 1),
                _ => pointer == 0 ? 1 : pointer == 1 ? n - 1 : pointer - 1,
            }];
        d.EaPrevious = d.Ea != old ? -1 : 0;
        d.Ea = (frameClass & 1) != 0 && pointer != 0 ? n + 1 - pointer : frameClass == 2 && pointer > 1 ? pointer - 1 : -1;
        return true;
    }

    private static void CopyGrid(SbrChannel d, SbrChannel s)
    {
        // These variables are saved from the previous frame rather than copied.
        d.FreqRes[0] = d.FreqRes[d.EnvCount];
        d.OldEnvEnd = d.TEnv[d.EnvCount];
        d.EaPrevious = d.Ea != d.EnvCount ? -1 : 0;
        // These variables are read from the bitstream and therefore copied.
        s.FreqRes.AsSpan(1).CopyTo(d.FreqRes.AsSpan(1));
        s.TEnv.AsSpan().CopyTo(d.TEnv);
        s.TNoise.AsSpan().CopyTo(d.TNoise);
        (d.EnvCount, d.AmpRes, d.NoiseCount, d.FrameClass, d.Ea) = (s.EnvCount, s.AmpRes, s.NoiseCount, s.FrameClass, s.Ea);
    }

    /// <summary>read_sbr_dtdf; the first values of an independent USAC frame are not delta coded in time.</summary>
    private void ReadDelta(ref BitReader br, SbrChannel d, bool independent)
    {
        int first = independent && _usac ? 1 : 0; // a failed reset clears _usac
        d.DeltaEnv[0] = d.DeltaNoise[0] = false;
        ReadBits(ref br, d.DeltaEnv.AsSpan(first, d.EnvCount - first));
        ReadBits(ref br, d.DeltaNoise.AsSpan(first, d.NoiseCount - first));
    }

    private void ReadInverseFiltering(ref BitReader br, SbrChannel d)
    {
        d.InvfMode.AsSpan(0, 5).CopyTo(d.InvfMode.AsSpan(5));
        for (int i = 0; i < _noiseCount; i++) d.InvfMode[i] = (byte)br.Read(2);
    }

    private bool ReadEnvelope(ref BitReader br, SbrChannel d, bool second)
    {
        const int B = SbrChannel.Bands;
        bool balance = _coupling && second;
        int delta = balance ? 2 : 1, odd = _highCount & 1;
        int bits = balance ? d.AmpRes ? 5 : 6 : d.AmpRes ? 6 : 7;
        int table = balance ? d.AmpRes ? TEnvBal30 : TEnvBal15 : d.AmpRes ? TEnv30 : TEnv15;
        Vlc time = s_vlc[table], freq = s_vlc[table + 1];
        for (int i = 0; i < d.EnvCount; i++)
        {
            int res = d.FreqRes[i + 1], n = res != 0 ? _highCount : _lowCount;
            Span<byte> env = d.EnvQ.AsSpan((i + 1) * B, Math.Max(n, 1)) /* the start value is there even without a band */, previous = d.EnvQ.AsSpan(i * B, B);
            if (d.DeltaEnv[i])
            {
                bool same = res == d.FreqRes[i];
                for (int j = 0; j < n; j++)
                {
                    int k = same ? j : res != 0 ? (j + odd) >> 1 : j != 0 ? 2 * j - odd : 0;
                    byte v = (byte)(previous[k] + delta * br.ReadVlc(time));
                    env[j] = v; // also stored if invalid, as in the reference
                    if (v > 127) return Fail($"env_facs_q {v} is invalid");
                }
            }
            else
            {
                byte v = (byte)(delta * (int)br.Read(bits)); // bs_env_start_value_balance
                for (int j = 0; ; )
                {
                    env[j] = v;
                    if (++j >= n) break;
                    env[j] = v = (byte)(v + delta * br.ReadVlc(freq));
                    if (v > 127) return Fail($"env_facs_q {v} is invalid");
                }
            }
        }
        d.EnvQ.AsSpan(d.EnvCount * B, B).CopyTo(d.EnvQ); // the 0th elements are those of the previous frame
        return true;
    }

    private bool ReadNoise(ref BitReader br, SbrChannel d, bool second)
    {
        bool balance = _coupling && second;
        int delta = balance ? 2 : 1;
        Vlc time = s_vlc[balance ? TNoiseBal30 : TNoise30], freq = s_vlc[balance ? FEnvBal30 : FEnv30];
        for (int i = 0; i < d.NoiseCount; i++)
        {
            var q = d.NoiseQ.AsSpan((i + 1) * 5, _noiseCount);
            if (q.IsEmpty && !d.DeltaNoise[i]) d.NoiseQ[(i + 1) * 5] = (byte)(delta * (int)br.Read(5)); // there even without a band
            for (int j = 0; j < q.Length; j++)
            {
                byte v;
                if (d.DeltaNoise[i]) v = (byte)(d.NoiseQ[i * 5 + j] + delta * br.ReadVlc(time));
                else if (j == 0)
                {
                    q[0] = (byte)(delta * (int)br.Read(5)); // bs_noise_start_value_balance or bs_noise_start_value_level
                    continue;
                }
                else v = (byte)(q[j - 1] + delta * br.ReadVlc(freq));
                q[j] = v;
                if (v > 30) return Fail($"noise_facs_q {v} is invalid");
            }
        }
        d.NoiseQ.AsSpan(d.NoiseCount * 5, 5).CopyTo(d.NoiseQ);
        return true;
    }

    private void ReadHarmonics(ref BitReader br, SbrChannel d)
    {
        if (d.AddHarmonicFlag = br.ReadBit()) ReadBits(ref br, d.AddHarmonic.AsSpan(0, _highCount));
    }

    private bool ReadSingle(ref BitReader br, int slots)
    {
        if (br.ReadBit()) br.Skip(4); // bs_data_extra: bs_reserved
        return ReadSingleData(ref br, slots, false);
    }

    private bool ReadSingleData(ref BitReader br, int slots, bool independent)
    {
        if (!ReadGrid(ref br, _ch0, slots)) return false;
        ReadDelta(ref br, _ch0, independent);
        ReadInverseFiltering(ref br, _ch0);
        if (!ReadEnvelope(ref br, _ch0, false) || !ReadNoise(ref br, _ch0, false)) return false;
        ReadHarmonics(ref br, _ch0);
        return true;
    }

    private bool ReadPair(ref BitReader br, int slots)
    {
        if (br.ReadBit()) br.Skip(8); // bs_data_extra: bs_reserved
        return ReadPairData(ref br, slots, false);
    }

    private bool ReadPairData(ref BitReader br, int slots, bool independent)
    {
        if (_coupling = br.ReadBit())
        {
            if (!ReadGrid(ref br, _ch0, slots)) return false;
            CopyGrid(_ch1, _ch0);
            ReadDelta(ref br, _ch0, independent);
            ReadDelta(ref br, _ch1, independent);
            ReadInverseFiltering(ref br, _ch0);
            _ch1.InvfMode.AsSpan(0, 5).CopyTo(_ch1.InvfMode.AsSpan(5));
            _ch0.InvfMode.AsSpan(0, 5).CopyTo(_ch1.InvfMode);
            if (!ReadEnvelope(ref br, _ch0, false) || !ReadNoise(ref br, _ch0, false) || !ReadEnvelope(ref br, _ch1, true) || !ReadNoise(ref br, _ch1, true)) return false;
        }
        else
        {
            if (!ReadGrid(ref br, _ch0, slots) || !ReadGrid(ref br, _ch1, slots)) return false;
            ReadDelta(ref br, _ch0, independent);
            ReadDelta(ref br, _ch1, independent);
            ReadInverseFiltering(ref br, _ch0);
            ReadInverseFiltering(ref br, _ch1);
            if (!ReadEnvelope(ref br, _ch0, false) || !ReadEnvelope(ref br, _ch1, true) || !ReadNoise(ref br, _ch0, false) || !ReadNoise(ref br, _ch1, true)) return false;
        }
        ReadHarmonics(ref br, _ch0);
        ReadHarmonics(ref br, _ch1);
        return true;
    }

    private void ReadData(ref BitReader br, ElementType type, int slots, bool psAllowed, ref bool psFound)
    {
        _type = (int)type;
        _ready = true;
        bool ok = type switch
        {
            ElementType.Sce or ElementType.Cce => ReadSingle(ref br, slots),
            ElementType.Cpe => ReadPair(ref br, slots),
            _ => Fail($"Invalid bitstream - cannot apply SBR to element type {type}"),
        };
        if (!ok)
        {
            TurnOff();
            return;
        }
        if (!br.ReadBit()) return; // bs_extended_data
        int left = (int)br.Read(4); // bs_extension_size
        if (left == 15) left += (int)br.Read(8); // bs_esc_count
        left <<= 3;
        while (left > 7)
        {
            left -= 2;
            int id = (int)br.Read(2);
            if (id == 2 && psAllowed)
            {
                left -= (_ps ??= new()).Read(ref br, left);
                psFound = true;
                continue;
            }
            if (id == 2) Log.Error("Parametric Stereo signaled to be not-present but was found in the bitstream.");
            br.Skip(left); // bs_fill_bits
            left = 0;
        }
        if (left < 0) Log.Error("SBR Extension over read.");
        else br.Skip(left);
    }

    /// <summary>sbr_reset</summary>
    private void Rebuild()
    {
        if (MakeMasterTable() && MakeDerivedTables()) return;
        Log.Error("SBR reset failed. Switching SBR to pure upsampling mode.");
        TurnOff();
    }

    /// <summary>ff_sbr_decode_extension: reads the SBR data of a fill element of count bytes.</summary>
    public void ReadExtension(BitReader br, bool crc, int count, ElementType type, bool short960, bool psAllowed, ref bool psFound)
    {
        int start = br.Position;
        _reset = false;
        if (crc) br.Skip(10); // bs_sbr_crc_bits
        // Save some state from the previous frame.
        (_kxOld, _mOld, _pushed) = (_kx, _m, true);
        if (br.ReadBit()) ReadHeader(ref br, false); // bs_header_flag
        if (_reset) Rebuild();
        if (_start) ReadData(ref br, type, short960 ? 15 : 16, psAllowed, ref psFound);
        int bits = br.Position - start, read = (bits + ((count << 3) - 4 - bits & 7) + 4) >> 3;
        if (read <= count) return;
        Log.Error($"Expected to read {count} SBR bytes actually read {read}.");
        TurnOff();
    }

    /// <summary>sbr_repeat: repeats the last SBR data as one envelope and noise floor, without transient.</summary>
    public void Repeat(ElementType type, bool short960, bool ps)
    {
        int slots = short960 ? 15 : 16;
        if (!_start || _type != (int)type) return;
        _reset = false;
        for (int ch = 0; ch < (type == ElementType.Cpe ? 2 : 1); ch++)
        {
            var d = ch == 0 ? _ch0 : _ch1;
            int old = d.EnvCount;
            d.InvfMode.AsSpan(0, 5).CopyTo(d.InvfMode.AsSpan(5));
            d.FreqRes[0] = d.FreqRes[1] = d.FreqRes[old];
            d.OldEnvEnd = d.TEnv[old];
            if (old > 1) d.EnvQ.AsSpan(old * SbrChannel.Bands, SbrChannel.Bands).CopyTo(d.EnvQ.AsSpan(SbrChannel.Bands));
            if (d.NoiseCount > 1) d.NoiseQ.AsSpan(d.NoiseCount * 5, 5).CopyTo(d.NoiseQ.AsSpan(5));
            d.EnvCount = d.NoiseCount = 1;
            d.FrameClass = 0;
            d.TEnv[0] = d.TNoise[0] = (byte)Math.Max(d.OldEnvEnd - slots, 0);
            d.TEnv[1] = d.TNoise[1] = (byte)slots;
            d.EaPrevious = d.Ea != old ? -1 : 0;
            d.Ea = -1;
        }
        _ready = true;
        if (ps) _ps?.Repeat(slots);
    }
}

internal sealed partial class AacDecoder
{
    private void ReadSbr(ref BitReader br, ChannelElement che, bool crc, int count, ElementType type)
    {
        ref var m4 = ref _oc.M4;
        var sbr = che.Sbr;
        if (sbr.SampleRate == 0) sbr.SampleRate = 2 * m4.SampleRate;
        if (m4.ExtSampleRate == 0) m4.ExtSampleRate = 2 * m4.SampleRate;
        bool psFound = false;
        sbr.ReadExtension(br, crc, count, type, m4.FrameLengthShort, m4.Ps != 0, ref psFound);
        br.Skip(count * 8 - 4);
        if (psFound) Par.Profile = 28;
    }

    private void ApplySbr(SbrContext sbr, ChannelElement che, ElementType type, bool short960) =>
        sbr.Apply(type, short960, _oc.M4.ExtSampleRate < sbr.SampleRate, _oc.M4.Ps == 1, che.Ch0.Output, che.Ch1.Output);
}
