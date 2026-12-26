// Port of libavcodec/eac3dec.c and the spectral extension syntax of ac3dec.c (LGPL-2.1-or-later).
using System.Numerics.Tensors;
using SharpFF.Util;

namespace SharpFF.Codec.Ac3;

internal sealed partial class Ac3Core
{
    // spectral extension
    private bool _spxInUse;
    private readonly bool[] _usesSpx = new bool[MaxChannels], _firstSpxCoords = new bool[MaxChannels];
    private readonly int[] _spxAttenCode = new int[MaxChannels];
    private int _spxSrcStart, _spxDstStart, _spxDstEnd, _numSpxBands;
    private readonly byte[] _spxBandStruct = new byte[SpxMaxBands], _spxBandSizes = new byte[SpxMaxBands + 5];
    private readonly float[] _spxNoiseBlend = new float[MaxChannels * SpxMaxBands], _spxSignalBlend = new float[MaxChannels * SpxMaxBands];

    // adaptive hybrid transform
    private readonly bool[] _usesAht = new bool[MaxChannels];
    private readonly byte[] _cplAhtBap = new byte[MaxCoefs];
    /// <summary>[(channel * 256 + bin) * 6 + block], allocated for the first frame that uses AHT.</summary>
    private int[]? _preMantissa;

    private bool SpxStrategy(ref BitReader br, int blk)
    {
        if (_channelMode == 1) _usesSpx[1] = true;
        else
            for (int ch = 1; ch <= _fbwChannels; ch++) _usesSpx[ch] = br.ReadBit();
        int dstStart = (int)br.Read(2), start = (int)br.Read(3) + 2;
        if (start > 7) start += start - 7;
        int end = (int)br.Read(3) + 5;
        if (end > 7) end += end - 7;
        dstStart = dstStart * 12 + 25;
        int srcStart = start * 12 + 25;
        if (start >= end) return Fail($"invalid spectral extension range ({start} >= {end})");
        if (dstStart >= srcStart) return Fail($"invalid spectral extension copy start bin ({dstStart} >= {srcStart})");
        (_spxDstStart, _spxSrcStart, _spxDstEnd) = (dstStart, srcStart, end * 12 + 25);
        _numSpxBands = BandStructure(ref br, blk, _eac3, start, end, Ac3Tables.DefaultSpxBandStruct, _spxBandSizes, _spxBandStruct);
        return true;
    }

    private void SpxCoordinates(ref BitReader br)
    {
        for (int ch = 1; ch <= _fbwChannels; ch++)
        {
            if (!_usesSpx[ch]) { _firstSpxCoords[ch] = true; continue; }
            if (!_firstSpxCoords[ch] && !br.ReadBit()) continue;
            _firstSpxCoords[ch] = false;
            float blend = br.Read(5) * (1f / 32);
            int master = (int)br.Read(2) * 3, bin = _spxSrcStart;
            for (int b = 0; b < _numSpxBands; b++)
            {
                int size = _spxBandSizes[b];
                float ratio = Math.Clamp((float)(bin + (size >> 1)) / _spxDstEnd - blend, 0f, 1f);
                float noise = MathF.Sqrt(3f * ratio), signal = MathF.Sqrt(1f - ratio); // noise is scaled by sqrt(3) to give unity variance
                bin += size;
                int exp = (int)br.Read(4), mant = (int)br.Read(2);
                if (exp == 15) mant <<= 1;
                else mant += 4;
                mant <<= 25 - exp - master;
                float coord = mant * (1f / (1 << 23));
                _spxNoiseBlend[ch * SpxMaxBands + b] = noise * coord;
                _spxSignalBlend[ch * SpxMaxBands + b] = signal * coord;
            }
        }
    }

    /// <summary>ff_eac3_apply_spectral_extension.</summary>
    private void ApplySpectralExtension()
    {
        Span<bool> wrap = stackalloc bool[SpxMaxBands];
        wrap.Clear();
        wrap[0] = true;
        Span<int> copies = stackalloc int[2 * SpxMaxBands + 1];
        Span<float> rms = stackalloc float[SpxMaxBands];
        int sections = 0, bin = _spxDstStart;
        ReadOnlySpan<byte> sizes = _spxBandSizes.AsSpan(0, _numSpxBands);
        for (int b = 0; b < sizes.Length; b++)
        {
            int size = sizes[b];
            if (bin + size > _spxSrcStart)
            {
                copies[sections++] = bin - _spxDstStart;
                bin = _spxDstStart;
                wrap[b] = true;
            }
            for (int i = 0, n; i < size; i += n)
            {
                if (bin == _spxSrcStart)
                {
                    copies[sections++] = bin - _spxDstStart;
                    bin = _spxDstStart;
                }
                n = Math.Min(size - i, _spxSrcStart - bin);
                bin += n;
            }
        }
        copies[sections++] = bin - _spxDstStart;

        for (int ch = 1; ch <= _fbwChannels; ch++)
        {
            if (!_usesSpx[ch]) continue;
            var c = Row(_transform, ch);
            bin = _spxSrcStart;
            foreach (int n in copies[..sections])
            {
                c.Slice(_spxDstStart, n).CopyTo(c[bin..]);
                bin += n;
            }

            bin = _spxSrcStart;
            for (int b = 0; b < sizes.Length; b++)
            {
                var band = c.Slice(bin, sizes[b]);
                rms[b] = MathF.Sqrt(TensorPrimitives.SumOfSquares((ReadOnlySpan<float>)band) / band.Length);
                bin += band.Length;
            }

            // notch filter at transitions between normal and extension bands and at all wrap points
            if (_spxAttenCode[ch] >= 0)
            {
                var a = Ac3Tables.SpxAtten.Slice(_spxAttenCode[ch] * 3, 3);
                bin = _spxSrcStart - 2;
                for (int b = 0; b < sizes.Length; b++)
                {
                    if (wrap[b])
                    {
                        var x = c.Slice(bin, 5);
                        x[0] *= a[0];
                        x[1] *= a[1];
                        x[2] *= a[2];
                        x[3] *= a[1];
                        x[4] *= a[0];
                    }
                    bin += sizes[b];
                }
            }

            // noise-blended scaling from the RMS energy, blending factors and SPX coordinates
            bin = _spxSrcStart;
            for (int b = 0; b < sizes.Length; b++)
            {
                float noise = _spxNoiseBlend[ch * SpxMaxBands + b] * rms[b] * (1f / int.MinValue), signal = _spxSignalBlend[ch * SpxMaxBands + b];
                foreach (ref float x in c.Slice(bin, sizes[b])) x = x * signal + noise * (int)_lfg.Next();
                bin += sizes[b];
            }
        }
    }

    /// <summary>idct6: 6-point IDCT of the pre-mantissas in 24-bit fixed point.</summary>
    private static void Idct6(Span<int> m)
    {
        const long c0 = 10273905, c1 = 11863283, c2 = 3070444;
        m = m[..6];
        int odd1 = m[1] - m[3] - m[5];
        int even2 = (int)((m[2] * c0) >> 23), tmp = (int)((m[4] * c1) >> 23), odd0 = (int)(((m[1] + m[5]) * c2) >> 23);
        int even0 = m[0] + (tmp >> 1), even1 = m[0] - tmp;
        tmp = even0;
        even0 = tmp + even2;
        even2 = tmp - even2;
        tmp = odd0;
        odd0 = tmp + m[1] + m[3];
        int odd2 = tmp + m[5] - m[3];
        m[0] = even0 + odd0;
        m[1] = even1 + odd1;
        m[2] = even2 + odd2;
        m[3] = even2 - odd2;
        m[4] = even1 - odd1;
        m[5] = even0 - odd0;
    }

    private static ReadOnlySpan<short> VqTable(int hebap) => hebap switch
    {
        1 => Ac3Tables.Vq1, 2 => Ac3Tables.Vq2, 3 => Ac3Tables.Vq3, 4 => Ac3Tables.Vq4, 5 => Ac3Tables.Vq5, 6 => Ac3Tables.Vq6, _ => Ac3Tables.Vq7,
    };

    /// <summary>ff_eac3_decode_transform_coeffs_aht_ch.</summary>
    private void DecodeAhtMantissas(ref BitReader reader, int ch)
    {
        _preMantissa ??= new int[MaxChannels * MaxCoefs * 6];
        var br = reader;
        ReadOnlySpan<byte> bap = Row(_bap, ch);
        int start = _startFreq[ch], end = _endFreq[ch];
        if (ch == 0) bap.CopyTo(_cplAhtBap); // later updates do not change already decoded mantissas
        Span<byte> gains = stackalloc byte[MaxCoefs + 3];
        int mode = (int)br.Read(2), endBap = mode < 2 ? 12 : 17, gs = 0;
        if (mode is 1 or 2)
        {
            for (int bin = start; bin < end; bin++)
                if (bap[bin] > 7 && bap[bin] < endBap) gains[gs++] = (byte)(br.Read(1) << (mode - 1));
        }
        else if (mode == 3)
        {
            int gc = 2;
            for (int bin = start; bin < end; bin++)
            {
                if (bap[bin] <= 7 || bap[bin] >= 17 || gc++ != 2) continue;
                int code = Math.Min((int)br.Read(5), 26);
                Ac3Tables.Ungroup3In5.Slice(code * 3, 3).CopyTo(gains[gs..]);
                gs += 3;
                gc = 0;
            }
        }

        gs = 0;
        for (int bin = start; bin < end; bin++)
        {
            int hebap = bap[bin], bits = Ac3Tables.BitsVsHebap[hebap];
            if (hebap == 0 && ch == 0)
            {   // independent dither for every coupled channel
                for (int c = 1; c <= _fbwChannels; c++)
                    if (_inCpl[c]) Dither(_preMantissa.AsSpan((c * 256 + bin) * 6, 6));
                continue;
            }
            var m = _preMantissa.AsSpan((ch * 256 + bin) * 6, 6);
            if (hebap == 0) { Dither(m); continue; }
            if (hebap < 8)
            {
                var v = VqTable(hebap).Slice((int)br.Read(bits) * 6, 6);
                for (int i = 0; i < m.Length; i++) m[i] = v[i] << 8;
            }
            else
            {   // gain adaptive quantization
                int gain = mode != 0 && hebap < endBap ? gains[gs++] : 0, gbits = bits - gain;
                for (int i = 0; i < m.Length; i++)
                {
                    int mant = br.ReadSigned(gbits);
                    if (gain != 0 && mant == -(1 << (gbits - 1)))
                    {   // large mantissa
                        int mbits = bits - (2 - gain);
                        mant = br.ReadSigned(mbits) << (23 - (mbits - 1));
                        int b = mant >= 0 ? 1 << (23 - gain) : Ac3Tables.GaqRemap24B[(hebap - 8) * 2 + gain - 1] * (1 << 8);
                        mant += (int)((Ac3Tables.GaqRemap24A[(hebap - 8) * 2 + gain - 1] * (long)mant) >> 15) + b;
                    }
                    else
                    {
                        mant *= 1 << (24 - bits);
                        if (gain == 0) mant += (int)((Ac3Tables.GaqRemap1[hebap - 8] * (long)mant) >> 15);
                    }
                    m[i] = mant;
                }
            }
            Idct6(m);
        }
        reader = br;
    }

    private void Dither(Span<int> m)
    {
        foreach (ref int x in m) x = (int)(_lfg.Next() & 0x7FFFFF) - 0x400000;
        Idct6(m);
    }

    /// <summary>ff_eac3_parse_header.</summary>
    private Ac3Error ParseEac3Header(ref BitReader br, in Ac3Header h)
    {
        if (_substreamId != 0) return Ac3Error.FrameType;
        if (_ba.SrCode == Ac3Header.SrCodeReduced) return Ac3Error.Unsupported;
        ParseVolume(h, false);
        _channelMap = h.ChannelMap;
        _preferredDownmix = h.PreferredDownmix;
        (_centerMixLtRt, _centerMix) = (h.CenterMixLevelLtRt, h.CenterMixLevel);
        (_surroundMixLtRt, _surroundMix) = (h.SurroundMixLevelLtRt, h.SurroundMixLevel);
        (_lfeMixExists, _lfeMixLevel) = (h.LfeMixLevelExists, h.LfeMixLevel);
        (_dolbySurround, _dolbyHeadphone, _dolbySurroundEx) = (h.DolbySurroundMode, h.DolbyHeadphoneMode, h.DolbySurroundExMode);
        _bitstreamMode = h.BitstreamMode;
        ExtensionTypeA = h.ExtensionTypeA;

        // audio frame syntax flags, strategy data, and per-frame data
        bool ac3Strategy = true, parseAht = false;
        if (NumBlocks == 6)
        {
            ac3Strategy = br.ReadBit();
            parseAht = br.ReadBit();
        }
        _snrOffsetStrategy = (int)br.Read(2);
        bool parseTransient = br.ReadBit();
        _blockSwitchSyntax = br.ReadBit();
        if (!_blockSwitchSyntax) _blockSwitch.AsSpan().Clear();
        _ditherSyntax = br.ReadBit();
        if (!_ditherSyntax) _dither.AsSpan(1, _fbwChannels).Fill(true);
        _dither[0] = _dither[_lfeCh] = false;
        _bitAllocSyntax = br.ReadBit();
        if (!_bitAllocSyntax)
        {
            _ba.SlowDecay = Ac3Tables.SlowDecay[2];
            _ba.FastDecay = Ac3Tables.FastDecay[1];
            _ba.SlowGain = Ac3Tables.SlowGain[1];
            _ba.DbPerBit = Ac3Tables.DbPerBit[2];
            _ba.Floor = Ac3Tables.Floor[7];
        }
        _fastGainSyntax = br.ReadBit();
        _dbaSyntax = br.ReadBit();
        _skipSyntax = br.ReadBit();
        bool parseSpxAtten = br.ReadBit();

        int cplBlocks = 0;
        if (_channelMode > 1)
            for (int blk = 0; blk < NumBlocks; blk++)
            {
                _cplStrategyExists[blk] = blk == 0 || br.ReadBit();
                _cplInUse[blk] = _cplStrategyExists[blk] ? br.ReadBit() : _cplInUse[blk - 1];
                if (_cplInUse[blk]) cplBlocks++;
            }
        else _cplInUse.AsSpan().Clear();

        if (ac3Strategy)
        {
            for (int blk = 0; blk < NumBlocks; blk++)
                for (int ch = _cplInUse[blk] ? 0 : 1; ch <= _fbwChannels; ch++) _expStrategy[blk * MaxChannels + ch] = (int)br.Read(2);
        }
        else
        {
            for (int ch = _channelMode > 1 && cplBlocks != 0 ? 0 : 1; ch <= _fbwChannels; ch++)
            {
                int code = (int)br.Read(5);
                for (int blk = 0; blk < 6; blk++) _expStrategy[blk * MaxChannels + ch] = Ac3Tables.FrmExpStr[code * 6 + blk];
            }
        }
        if (_lfeOn)
            for (int blk = 0; blk < NumBlocks; blk++) _expStrategy[blk * MaxChannels + _lfeCh] = br.ReadBit1();
        if (_frameType == Eac3FrameType.Independent && (NumBlocks == 6 || br.ReadBit())) br.Skip(5 * _fbwChannels); // converter channel exponent strategy

        if (parseAht)
        {
            // all blocks must reuse the exponents of the first one, and the coupling channel needs one strategy for all of them
            _usesAht[0] = false;
            for (int ch = cplBlocks != 6 ? 1 : 0; ch <= _channels; ch++)
            {
                bool use = true;
                for (int blk = 1; blk < 6 && use; blk++)
                    use = _expStrategy[blk * MaxChannels + ch] == ExpReuse && (ch != 0 || !_cplStrategyExists[blk]);
                _usesAht[ch] = use && br.ReadBit();
            }
        }
        else _usesAht.AsSpan().Clear();

        if (_snrOffsetStrategy == 0)
        {
            int csnr = ((int)br.Read(6) - 15) << 4, snr = (csnr + (int)br.Read(4)) << 2;
            _snrOffset.AsSpan(0, _channels + 1).Fill(snr);
        }
        if (parseTransient)
            for (int ch = 1; ch <= _fbwChannels; ch++)
                if (br.ReadBit()) br.Skip(18); // transient processing location and length
        for (int ch = 1; ch <= _fbwChannels; ch++) _spxAttenCode[ch] = parseSpxAtten && br.ReadBit() ? (int)br.Read(5) : -1;
        if (NumBlocks > 1 && br.ReadBit()) br.Skip((NumBlocks - 1) * (4 + System.Numerics.BitOperations.Log2((uint)(_frameSize - 2)))); // block start info

        _firstSpxCoords.AsSpan(1, _fbwChannels).Fill(true);
        _firstCplCoords.AsSpan(1, _fbwChannels).Fill(true);
        _firstCplLeak = true;
        return Ac3Error.None;
    }
}
