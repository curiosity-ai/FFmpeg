// Port of libavcodec/dca_xll.c (LGPL-2.1-or-later).
using System.Numerics;
using SharpFF.Util;
using static SharpFF.Codec.Dca.DcaConst;

namespace SharpFF.Codec.Dca;

/// <summary>DCAXllDecoder: the lossless extension (DTS-HD MA) including the DTS:X height channels.</summary>
internal sealed class DcaXll
{
    private const int MaxChannels = 8, PredOrderMax = 16, DeciHistory = 8, PbrMax = 240 << 10, HeightFold = 23170,
        HeightMask = 1 << Lh | 1 << Rh | 1 << Lhr | 1 << Rhr;
    private static ReadOnlySpan<byte> HeightSpeakers => [Lh, Rh, Lhr, Rhr];
    private static ReadOnlySpan<byte> FoldSpeakers => [L, R, Lsr, Rsr];

    private sealed class Band
    {
        public bool DecorEnabled, DmixEmbedded;
        public int HighestPredOrder, LsbSectionSize;
        public readonly int[] OrigOrder = new int[MaxChannels], DecorCoeff = new int[MaxChannels / 2], AdaptPredOrder = new int[MaxChannels], FixedPredOrder = new int[MaxChannels],
            ScalableLsbs = new int[MaxChannels], BitWidthAdjust = new int[MaxChannels];
        public readonly int[,] ReflCoeff = new int[MaxChannels, PredOrderMax];
        /// <summary>Samples start at DeciHistory.</summary>
        public readonly int[][] Msb = [.. Enumerable.Repeat<int[]>([], MaxChannels)], Lsb = [.. Enumerable.Repeat<int[]>([], MaxChannels)];
    }

    private sealed class ChannelSet
    {
        public int Channels, ResidualEncode, PcmBitRes, StorageBitRes, Freq, DmixType, HierOfs, ChMask, FreqBands, Nabits;
        public bool Primary, DmixPresent, DmixEmbedded, Hier, SegCommon;
        public readonly int[] DmixCoeff = new int[2 * MaxChannels * MaxChannels], DmixScale = new int[2 * MaxChannels], DmixScaleInv = new int[2 * MaxChannels], Remap = new int[MaxChannels];
        public readonly Band[] Bands = [new(), new()];
        public readonly bool[] Rice = new bool[MaxChannels];
        public readonly int[] HybridLinear = new int[MaxChannels], PartA = new int[MaxChannels], PartB = new int[MaxChannels], SamplesA = new int[MaxChannels];
        public readonly int[][] Deci = [.. Enumerable.Range(0, MaxChannels).Select(static _ => new int[DeciHistory])];
        public readonly int[][] Assembled = [.. Enumerable.Repeat<int[]>([], MaxChannels)];
        public bool AllLossless => ResidualEncode == (1 << Channels) - 1;
        public bool IsHierDmix => !Primary && DmixEmbedded && Hier;
    }

    private readonly DcaDecoder _dca;
    private readonly ChannelSet[] _sets = [new(), new(), new()];
    private readonly ChannelSet _x = new();
    private int _frameSize, _nsets, _segs, _segSamplesLog2, _segSamples, _samples, _segSizeBits, _crcPresent, _maskBits, _fixedLsbWidth, _freqBands, _nch, _activeSets, _hdStreamId;
    private bool _scalableLsbs, _xSync, _xImaxSync, _xHeights, _xHeightsDecoded;
    private readonly int[] _navi = new int[1024], _naviX = new int[1024];
    private byte[]? _pbr;
    private int _pbrLength, _pbrDelay;
    private int _outputMask;
    /// <summary>Output per speaker, starting at DeciHistory for the single band case and at 0 for assembled bands.</summary>
    private readonly int[]?[] _out = new int[SpeakerCount][];
    private int[]? _silence;
    private readonly int[] _remap = new int[SpeakerCount];

    public DcaXll(DcaDecoder dca) => _dca = dca;
    public int Set0Freq => _sets[0].Freq;
    public int SetCount => _nsets;
    /// <summary>nreschsets &gt; 0.</summary>
    public bool HasResidualSets { get; private set; }

    private static int Linear(ref BitReader gb, int n)
    {
        uint v = gb.Read(n);
        return (int)(v >> 1) ^ -(int)(v & 1);
    }

    private static int RiceCode(ref BitReader gb, int k)
    {
        uint v = (uint)gb.ReadUnaryZeros() << k | gb.Read(k);
        return (int)(v >> 1) ^ -(int)(v & 1);
    }

    private static void ReadLinear(ref BitReader gb, Span<int> d, int n)
    {
        if (n == 0) d.Clear();
        else for (int i = 0; i < d.Length; i++) d[i] = Linear(ref gb, n);
    }

    private static void ReadRice(ref BitReader gbIn, Span<int> d, int k)
    {
        var gb = gbIn;
        for (int i = 0; i < d.Length; i++)
        {
            if (gb.BitsLeft <= k) throw Bad("XLL Rice codes");
            d[i] = RiceCode(ref gb, k);
        }
        gbIn = gb;
    }

    private static void ParseDmixCoeffs(ref BitReader gb, ChannelSet c)
    {
        int m = c.Primary ? DcaTables.DcaDmixPrimaryNch[c.DmixType] : c.HierOfs, at = 0;
        for (int i = 0; i < m; i++)
        {
            int inv = 0;
            if (!c.Primary)
            {
                int code = (int)gb.Read(9), sign = (code >> 8) - 1, index = (code & 0xff) - DmixTableOffset;
                if ((uint)index >= InvDmixTableSize) throw Bad("XLL downmix scale index");
                int scale = DcaTables.DcaDmixtable[index + DmixTableOffset];
                inv = (int)DcaTables.DcaInvDmixtable[index];
                c.DmixScale[i] = (scale ^ sign) - sign;
                c.DmixScaleInv[i] = (inv ^ sign) - sign;
            }
            for (int j = 0; j < c.Channels; j++)
            {
                int code = (int)gb.Read(9), sign = (code >> 8) - 1, index = code & 0xff;
                if (index >= DmixTableSize) throw Bad("XLL downmix coefficient index");
                int coeff = DcaTables.DcaDmixtable[index];
                if (!c.Primary) coeff = DcaDsp.Mul(inv, coeff, 16);
                c.DmixCoeff[at++] = (coeff ^ sign) - sign;
            }
        }
    }

    private void ParseSetHeader(ref BitReader gb, ChannelSet c, in DcaExss.Asset asset)
    {
        int pos = gb.Position, size = (int)gb.Read(10) + 1;
        CheckCrc(_dca.Detection, gb, pos, pos + size * 8, "XLL sub-header");
        var p = _sets[0];
        bool isX = c == _x;
        c.Channels = (int)gb.Read(4) + 1;
        if (c.Channels > MaxChannels) throw Unsupported($"{c.Channels} XLL channels");
        if (isX && c.Channels != 4) throw Bad("XLL X channel count");
        c.ResidualEncode = (int)gb.Read(c.Channels);
        c.PcmBitRes = (int)gb.Read(5) + 1;
        c.StorageBitRes = (int)gb.Read(5) + 1;
        if (c.StorageBitRes is not (16 or 20 or 24)) throw Unsupported($"{c.StorageBitRes}-bit XLL storage resolution");
        if (c.PcmBitRes > c.StorageBitRes) throw Bad("PCM bit resolution for XLL channel set");
        c.Freq = (int)DcaTables.DcaSamplingFreqs[(int)gb.Read(4)];
        if (c.Freq > 192000) throw Unsupported($"{c.Freq} Hz XLL sampling frequency");
        if (gb.Read(2) != 0) throw Unsupported("XLL sampling frequency modifier");
        if (gb.Read(2) != 0) throw Unsupported("XLL replacement set");
        if (isX)
        {
            if (gb.ReadBit()) throw Unsupported("XLL X extension flag");
            (c.Primary, c.DmixPresent, c.DmixEmbedded, c.Hier, c.ChMask) = (true, false, false, false, HeightMask);
            for (int i = 0; i < 4; i++) c.Remap[i] = HeightSpeakers[i];
        }
        else if (asset.OneToOneMap)
        {
            c.Primary = gb.ReadBit();
            if (c.Primary != (c == p)) throw Bad("XLL primary channel set");
            c.DmixPresent = gb.ReadBit();
            c.DmixEmbedded = c.DmixPresent && gb.ReadBit();
            if (c.DmixPresent && c.Primary && (c.DmixType = (int)gb.Read(3)) >= DmixTypeCount) throw Bad("XLL primary channel set downmix type");
            c.Hier = gb.ReadBit();
            if (!c.Hier && _nsets != 1) throw Unsupported("XLL channel set outside of hierarchy");
            if (c.DmixPresent) ParseDmixCoeffs(ref gb, c);
            if (!gb.ReadBit()) throw Unsupported("disabled XLL channel mask");
            c.ChMask = (int)gb.Read(_maskBits);
            if (PopCount(c.ChMask) != c.Channels) throw Bad("XLL channel mask");
            for (int i = 0, j = 0; i < _maskBits; i++) if ((c.ChMask & 1 << i) != 0) c.Remap[j++] = i;
        }
        else
        {
            if (c.Channels != 2 || _nsets != 1 || gb.ReadBit()) throw Unsupported("custom XLL channel to speaker mapping");
            (c.Primary, c.DmixPresent, c.DmixEmbedded, c.Hier, c.ChMask) = (true, false, false, false, LayoutStereo);
            (c.Remap[0], c.Remap[1]) = (L, R);
        }
        c.FreqBands = 1;
        if (c.Freq > 96000)
        {
            if (gb.ReadBit()) throw Unsupported("extra XLL frequency bands");
            c.FreqBands = 2;
            c.Freq >>= 1;
        }
        if (c != p && (c.FreqBands != p.FreqBands || c.Freq != p.Freq || (c.PcmBitRes != p.PcmBitRes && (!isX || c.PcmBitRes > p.PcmBitRes)) || c.StorageBitRes != p.StorageBitRes))
            throw Unsupported("different XLL audio characteristics");
        c.Nabits = c.StorageBitRes > 16 ? 5 : c.StorageBitRes > 8 ? 4 : 3;
        if ((_nsets > 1 || c.FreqBands > 1) && c.Nabits < 5) c.Nabits++;

        for (int band = 0; band < c.FreqBands; band++)
        {
            var b = c.Bands[band];
            if ((b.DecorEnabled = gb.ReadBit()) && c.Channels > 1)
            {
                int bits = 32 - BitOperations.LeadingZeroCount((uint)c.Channels - 1);
                for (int i = 0; i < c.Channels; i++) if ((b.OrigOrder[i] = (int)gb.Read(bits)) >= c.Channels) throw Bad("XLL original channel order");
                for (int i = 0; i < c.Channels / 2; i++) b.DecorCoeff[i] = gb.ReadBit() ? Linear(ref gb, 7) : 0;
            }
            else
            {
                for (int i = 0; i < c.Channels; i++) b.OrigOrder[i] = i;
                Array.Clear(b.DecorCoeff);
            }
            b.HighestPredOrder = 0;
            for (int i = 0; i < c.Channels; i++) b.HighestPredOrder = Math.Max(b.HighestPredOrder, b.AdaptPredOrder[i] = (int)gb.Read(4));
            if (b.HighestPredOrder > _segSamples) throw Bad("XLL adaptive prediction order");
            for (int i = 0; i < c.Channels; i++) b.FixedPredOrder[i] = b.AdaptPredOrder[i] != 0 ? 0 : (int)gb.Read(2);
            for (int i = 0; i < c.Channels; i++)
                for (int j = 0; j < b.AdaptPredOrder[i]; j++)
                {
                    int k = Linear(ref gb, 8);
                    if (k == -128) throw Bad("XLL reflection coefficient index");
                    b.ReflCoeff[i, j] = k < 0 ? -DcaTables.DcaXllReflCoeff[-k] : DcaTables.DcaXllReflCoeff[k];
                }
            b.DmixEmbedded = c.DmixEmbedded && (band == 0 || gb.ReadBit());
            Array.Clear(b.ScalableLsbs);
            b.LsbSectionSize = 0;
            if (band == 0 ? _scalableLsbs : gb.ReadBit())
            {
                b.LsbSectionSize = (int)gb.Read(_segSizeBits);
                if (b.LsbSectionSize < 0 || b.LsbSectionSize > _frameSize) throw Bad("LSB section size");
                if (b.LsbSectionSize != 0 && (_crcPresent > 2 || (band == 0 && _crcPresent > 1))) b.LsbSectionSize += 2;
                for (int i = 0; i < c.Channels; i++)
                    if ((b.ScalableLsbs[i] = (int)gb.Read(4)) != 0 && b.LsbSectionSize == 0) throw Bad("LSB section");
            }
            Array.Clear(b.BitWidthAdjust);
            if (band == 0 ? _scalableLsbs : gb.ReadBit())
                for (int i = 0; i < c.Channels; i++) b.BitWidthAdjust[i] = (int)gb.Read(4);
        }
        SeekTo(ref gb, pos + size * 8, "end of XLL sub-header");
    }

    private void AllocBands(ChannelSet c)
    {
        for (int i = 0; i < c.FreqBands; i++)
        {
            var b = c.Bands[i];
            for (int j = 0; j < c.Channels; j++)
            {
                if (b.Msb[j].Length < _samples + DeciHistory) b.Msb[j] = new int[_samples + DeciHistory];
                if (b.LsbSectionSize != 0 && b.Lsb[j].Length < _samples) b.Lsb[j] = new int[_samples];
            }
        }
    }

    private void ParseBand(ref BitReader gb, ChannelSet c, int band, int seg, int end)
    {
        var b = c.Bands[band];
        if (seg == 0 || !gb.ReadBit())
        {
            c.SegCommon = gb.ReadBit();
            int k = c.SegCommon ? 1 : c.Channels;
            for (int i = 0; i < k; i++)
            {
                c.Rice[i] = gb.ReadBit();
                c.HybridLinear[i] = !c.SegCommon && c.Rice[i] && gb.ReadBit() ? (int)gb.Read(c.Nabits) + 1 : 0;
            }
            for (int i = 0; i < k; i++)
            {
                (c.PartA[i], c.SamplesA[i]) = (0, 0);
                if (seg == 0)
                {
                    c.PartA[i] = (int)gb.Read(c.Nabits);
                    if (!c.Rice[i] && c.PartA[i] != 0) c.PartA[i]++;
                    c.SamplesA[i] = c.SegCommon ? b.HighestPredOrder : b.AdaptPredOrder[i];
                }
                c.PartB[i] = (int)gb.Read(c.Nabits);
                if (!c.Rice[i] && c.PartB[i] != 0) c.PartB[i]++;
            }
        }
        for (int i = 0; i < c.Channels; i++)
        {
            int k = c.SegCommon ? 0 : i;
            var all = b.Msb[i].AsSpan(DeciHistory + seg * _segSamples, _segSamples);
            Span<int> a = all[..c.SamplesA[k]], d = all[c.SamplesA[k]..];
            if (gb.BitsLeft < 0) throw Bad("XLL band data");
            if (!c.Rice[k])
            {
                ReadLinear(ref gb, a, c.PartA[k]);
                ReadLinear(ref gb, d, c.PartB[k]);
                continue;
            }
            ReadRice(ref gb, a, c.PartA[k]);
            if (c.HybridLinear[k] == 0)
            {
                ReadRice(ref gb, d, c.PartB[k]);
                continue;
            }
            int isolated = (int)gb.Read(_segSamplesLog2);
            d.Clear();
            for (int j = 0; j < isolated; j++)
            {
                int loc = (int)gb.Read(_segSamplesLog2);
                if (loc >= d.Length) throw Bad("isolated sample location");
                d[loc] = -1;
            }
            for (int j = 0; j < d.Length; j++) d[j] = d[j] != 0 ? Linear(ref gb, c.HybridLinear[k]) : RiceCode(ref gb, c.PartB[k]);
        }
        if (seg == 0 && band == 1)
        {
            int bits = (int)gb.Read(5) + 1;
            for (int i = 0; i < c.Channels; i++)
                for (int j = 1; j < DeciHistory; j++) c.Deci[i][j] = gb.ReadSigned(bits);
        }
        if (b.LsbSectionSize != 0)
        {
            SeekTo(ref gb, end - b.LsbSectionSize * 8, "XLL segment data");
            for (int i = 0; i < c.Channels; i++)
            {
                if (b.ScalableLsbs[i] == 0) continue;
                var l = b.Lsb[i].AsSpan(seg * _segSamples, _segSamples);
                for (int j = 0; j < l.Length; j++) l[j] = (int)gb.Read(b.ScalableLsbs[i]);
            }
        }
        SeekTo(ref gb, end, "XLL segment data");
    }

    private void ClearBand(ChannelSet c, int band, int seg)
    {
        var b = c.Bands[band];
        int offset = seg < 0 ? 0 : seg * _segSamples, n = seg < 0 ? _samples : _segSamples;
        for (int i = 0; i < c.Channels; i++)
        {
            b.Msb[i].AsSpan(DeciHistory + offset, n).Clear();
            if (b.LsbSectionSize != 0) b.Lsb[i].AsSpan(offset, n).Clear();
        }
        if (seg <= 0 && band != 0) foreach (var d in c.Deci) Array.Clear(d);
        if (seg < 0)
        {
            Array.Clear(b.ScalableLsbs);
            Array.Clear(b.BitWidthAdjust);
        }
    }

    private void FilterBand(ChannelSet c, int band)
    {
        var b = c.Bands[band];
        Span<int> coeff = stackalloc int[PredOrderMax];
        for (int i = 0; i < c.Channels; i++)
        {
            var buf = b.Msb[i].AsSpan(DeciHistory, _samples);
            int order = b.AdaptPredOrder[i];
            if (order > 0)
            {
                for (int j = 0; j < order; j++)
                {
                    int rc = b.ReflCoeff[i, j];
                    for (int k = 0; k < (j + 1) / 2; k++)
                    {
                        int t1 = coeff[k], t2 = coeff[j - k - 1];
                        coeff[k] = t1 + DcaDsp.Mul(rc, t2, 16);
                        coeff[j - k - 1] = t2 + DcaDsp.Mul(rc, t1, 16);
                    }
                    coeff[j] = rc;
                }
                coeff[..order].Reverse();
                ReadOnlySpan<int> cf = coeff[..order];
                for (int j = order; j < buf.Length; j++)
                {
                    long err = 1 << 15;
                    var h = buf.Slice(j - order, order);
                    for (int k = 0; k < h.Length; k++) err += (long)h[k] * cf[k];
                    buf[j] -= DcaDsp.Clip23((int)(err >> 16));
                }
            }
            else
                for (int j = 0; j < b.FixedPredOrder[i]; j++)
                {
                    int prev = buf[0];
                    for (int k = 1; k < buf.Length; k++) prev = buf[k] += prev;
                }
        }
        if (b.DecorEnabled)
        {
            for (int i = 0; i < c.Channels / 2; i++)
                if (b.DecorCoeff[i] != 0) DcaDsp.Decor(b.Msb[2 * i + 1].AsSpan(DeciHistory, _samples), b.Msb[2 * i].AsSpan(DeciHistory, _samples), b.DecorCoeff[i]);
            var tmp = new RefArray8();
            for (int i = 0; i < c.Channels; i++) tmp[i] = b.Msb[i];
            // Damaged streams may name a channel twice: C then uses one buffer for two channels, here each keeps its own
            int used = 0;
            for (int i = 0; i < c.Channels; i++) used |= 1 << b.OrigOrder[i];
            if (used == (1 << c.Channels) - 1)
                for (int i = 0; i < c.Channels; i++) b.Msb[b.OrigOrder[i]] = tmp[i]!;
        }
        if (c.FreqBands == 1)
            for (int i = 0; i < c.Channels; i++) _out[c.Remap[i]] = b.Msb[i];
    }

    [System.Runtime.CompilerServices.InlineArray(8)]
    private struct RefArray8 { private int[]? _e; }

    private int LsbWidth(ChannelSet c, int band, int ch)
    {
        int adj = c.Bands[band].BitWidthAdjust[ch], shift = c.Bands[band].ScalableLsbs[ch];
        return _fixedLsbWidth != 0 ? _fixedLsbWidth : shift != 0 && adj != 0 ? shift + adj - 1 : shift + adj;
    }

    private void AssembleLsbs(ChannelSet c, int band)
    {
        var b = c.Bands[band];
        for (int ch = 0; ch < c.Channels; ch++)
        {
            int shift = LsbWidth(c, band, ch);
            if (shift == 0) continue;
            var msb = b.Msb[ch].AsSpan(DeciHistory, _samples);
            if (b.ScalableLsbs[ch] != 0)
            {
                var lsb = b.Lsb[ch].AsSpan(0, _samples);
                int adj = b.BitWidthAdjust[ch];
                for (int n = 0; n < msb.Length; n++) msb[n] = (msb[n] << shift) + (lsb[n] << adj);
            }
            else
                for (int n = 0; n < msb.Length; n++) msb[n] <<= shift;
        }
    }

    /// <summary>parse_common_header; false (EAGAIN) without a sync word.</summary>
    private bool ParseCommonHeader(ref BitReader gb)
    {
        if (gb.Read(32) != SyncXll) return false;
        if (gb.Read(4) != 0) throw Unsupported("XLL stream version");
        int headerSize = (int)gb.Read(8) + 1;
        CheckCrc(_dca.Detection, gb, 32, headerSize * 8, "XLL common header");
        int sizeBits = (int)gb.Read(5) + 1;
        _frameSize = (int)gb.Read(sizeBits);
        if ((uint)_frameSize >= PbrMax) throw Bad("XLL frame size");
        _frameSize++;
        _nsets = (int)gb.Read(4) + 1;
        if (_nsets > 3) throw Unsupported($"{_nsets} XLL channel sets");
        int segsLog2 = (int)gb.Read(4);
        _segs = 1 << segsLog2;
        if (_segs > 1024) throw Bad("number of segments per XLL frame");
        _segSamplesLog2 = (int)gb.Read(4);
        _segSamples = 1 << _segSamplesLog2;
        if (_segSamplesLog2 == 0 || _segSamples > 512) throw Bad("samples per XLL segment");
        _samples = 1 << (_segSamplesLog2 + segsLog2);
        if (_samples > 65536) throw Bad("samples per XLL frame");
        _segSizeBits = (int)gb.Read(5) + 1;
        _crcPresent = (int)gb.Read(2);
        _scalableLsbs = gb.ReadBit();
        _maskBits = (int)gb.Read(5) + 1;
        _fixedLsbWidth = _scalableLsbs ? (int)gb.Read(4) : 0;
        SeekTo(ref gb, headerSize * 8, "end of XLL common header");
        return true;
    }

    private ChannelSet? NextHierDmix(ChannelSet c)
    {
        int i = Array.IndexOf(_sets, c);
        if (c.Hier && i >= 0)
            while (++i < _nsets) if (_sets[i].IsHierDmix) return _sets[i];
        return null;
    }

    private void ParseSubHeaders(ref BitReader gb, in DcaExss.Asset asset)
    {
        _freqBands = _nch = 0;
        HasResidualSets = false;
        for (int i = 0; i < _nsets; i++)
        {
            var c = _sets[i];
            c.HierOfs = _nch;
            ParseSetHeader(ref gb, c, asset);
            _freqBands = Math.Max(_freqBands, c.FreqBands);
            if (c.Hier) _nch += c.Channels;
            HasResidualSets |= !c.AllLossless;
        }
        for (int i = _nsets - 1; i > 0; i--)
        {
            var c = _sets[i];
            if (!c.IsHierDmix || NextHierDmix(c) is not { } o) continue;
            for (int j = 0, at = 0; j < c.HierOfs; j++)
            {   // prescale_down_mix
                int scale = o.DmixScale[j], inv = o.DmixScaleInv[j];
                c.DmixScale[j] = DcaDsp.Mul(c.DmixScale[j], scale, 15);
                c.DmixScaleInv[j] = DcaDsp.Mul(c.DmixScaleInv[j], inv, 16);
                for (int k = 0; k < c.Channels; k++, at++)
                    c.DmixCoeff[at] = DcaDsp.Mul(DcaDsp.Mul(c.DmixCoeff[at], inv, 16), o.DmixScale[c.HierOfs + k], 15);
            }
        }
        _activeSets = _dca.RequestLayout switch
        {
            0 => _nsets,
            LayoutStereo => 1,
            _ => _sets[0].Channels < 5 && _nsets > 1 ? 2 : 1,
        };
    }

    private int ReadNavi(ref BitReader gb)
    {
        int size = (int)gb.Read(_segSizeBits);
        return (uint)size < (uint)_frameSize ? size + 1 : throw Bad("NAVI segment size");
    }

    private void ParseNaviAndBands(ref BitReader gb)
    {
        if (_freqBands * _segs * _nsets > 1024) throw Bad("number of NAVI segments");
        int at = 0, start = gb.Position;
        for (int band = 0; band < _freqBands; band++)
            for (int seg = 0; seg < _segs; seg++)
                for (int i = 0; i < _nsets; i++) _navi[at++] = _sets[i].FreqBands > band ? ReadNavi(ref gb) : 0;
        gb.Skip(-gb.Position & 7);
        gb.Skip(16);
        CheckCrc(_dca.Detection, gb, start, gb.Position, "NAVI");

        for (int i = 0; i < _activeSets; i++) AllocBands(_sets[i]);
        int pos = gb.Position;
        at = 0;
        for (int band = 0; band < _freqBands; band++)
            for (int seg = 0; seg < _segs; seg++)
                for (int i = 0; i < _nsets; i++, at++)
                {
                    var c = _sets[i];
                    if (c.FreqBands <= band) continue;
                    pos += _navi[at] * 8;
                    if (pos > gb.SizeInBits) throw Bad("NAVI position");
                    if (i < _activeSets)
                        try { ParseBand(ref gb, c, band, seg, pos); }
                        catch (SharpFFException) when (!_dca.Exploding) { ClearBand(c, band, seg); }
                    gb.Seek(pos);
                }
    }

    private void ParseXHeights(ref BitReader gb, in DcaExss.Asset asset)
    {
        if (_freqBands != 1) throw Unsupported("DTS:X heights with several bands");
        gb.Skip(22 * 8);
        if (gb.BitsLeft < 0) throw Bad("DTS:X header");
        _x.HierOfs = 0;
        ParseSetHeader(ref gb, _x, asset);
        if (!_x.AllLossless) throw Unsupported("residual coded DTS:X heights");
        int start = gb.Position;
        for (int seg = 0; seg < _segs; seg++) _naviX[seg] = ReadNavi(ref gb);
        gb.Skip(-gb.Position & 7);
        gb.Skip(16);
        CheckCrc(_dca.Detection, gb, start, gb.Position, "DTS:X NAVI");
        AllocBands(_x);
        int pos = gb.Position;
        for (int seg = 0; seg < _segs; seg++)
        {
            pos += _naviX[seg] * 8;
            if (pos > _frameSize * 8) throw Bad("DTS:X band position");
            ParseBand(ref gb, _x, 0, seg, pos);
            gb.Seek(pos);
        }
        if (_frameSize * 8 - pos > 5 * 8) throw Bad("DTS:X size");
    }

    private bool ParseFrame(ReadOnlySpan<byte> data, int size, in DcaExss.Asset asset)
    {
        var gb = new BitReader(data, size);
        if (!ParseCommonHeader(ref gb)) return false;
        ParseSubHeaders(ref gb, asset);
        ParseNaviAndBands(ref gb);
        _xHeightsDecoded = false;
        if (_frameSize * 8 > MathUtil.Align(gb.Position, 32))
        {
            gb.Skip(-gb.Position & 31);
            uint sync = gb.Peek(32);
            if (sync == SyncXllX)
            {
                _xSync = true;
                if (_dca.RequestLayout == 0 && !_dca.BedOnly)
                {
                    int pos = gb.Position;
                    try
                    {
                        ParseXHeights(ref gb, asset);
                        _xHeightsDecoded = true;
                    }
                    catch (SharpFFException e) { Log.Warn(e.Message); }
                    gb.Seek(pos);
                    _xHeights = true;
                }
            }
            else if (sync >> 1 == SyncXllXImax >> 1) _xImaxSync = true;
        }
        SeekTo(ref gb, _frameSize * 8, "end of XLL frame");
        return true;
    }

    private void CopyToPbr(ReadOnlySpan<byte> data, int size, int delay)
    {
        if (size > PbrMax) throw Bad("PBR size");
        _pbr ??= new byte[PbrMax + FFConst.InputPadding];
        data[..size].CopyTo(_pbr);
        _pbr.AsSpan(size, FFConst.InputPadding).Clear();
        (_pbrLength, _pbrDelay) = (size, delay);
    }

    /// <summary>ff_dca_xll_parse; false when more packets are needed (EAGAIN).</summary>
    public bool Parse(ReadOnlySpan<byte> data, in DcaExss.Asset asset)
    {
        if (_hdStreamId != asset.HdStreamId)
        {
            Flush();
            _hdStreamId = asset.HdStreamId;
            _xHeights = false;
        }
        data = data[asset.XllOffset..];
        int size = asset.XllSize;
        if (_pbrLength != 0) return ParsePbr(data, size, asset);
        bool ok = ParseFrame(data, size, asset);
        if (!ok && asset.XllSyncPresent && (uint)asset.XllSyncOffset < (uint)size)
        {
            data = data[asset.XllSyncOffset..];
            size -= asset.XllSyncOffset;
            if (asset.XllDelayFrames > 0)
            {
                CopyToPbr(data, size, asset.XllDelayFrames);
                return false;
            }
            ok = ParseFrame(data, size, asset);
        }
        if (!ok) return false;
        if (_frameSize > size) throw Bad("XLL frame size");
        if (_frameSize < size) CopyToPbr(data[_frameSize..], size - _frameSize, 0);
        return true;
    }

    private bool ParsePbr(ReadOnlySpan<byte> data, int size, in DcaExss.Asset asset)
    {
        bool ok = false;
        try
        {
            if (size > PbrMax - _pbrLength) throw Bad("PBR size");
            data[..size].CopyTo(_pbr.AsSpan(_pbrLength));
            _pbrLength += size;
            _pbr.AsSpan(_pbrLength, FFConst.InputPadding).Clear();
            if (_pbrDelay > 0 && --_pbrDelay != 0)
            {
                ok = true;
                return false;
            }
            if (!ParseFrame(_pbr, _pbrLength, asset)) return false;
            if (_frameSize > _pbrLength) throw Bad("XLL frame size");
            ok = true;
            if (_frameSize == _pbrLength) Flush();
            else
            {
                _pbrLength -= _frameSize;
                _pbr.AsSpan(_frameSize, _pbrLength).CopyTo(_pbr);
            }
            return true;
        }
        finally { if (!ok) Flush(); }
    }

    /// <summary>undo_down_mix and scale_down_mix.</summary>
    private void ApplyDmix(ChannelSet o, int band, bool scaleOnly)
    {
        int nch = 0, at = 0;
        for (int i = 0; i < _activeSets; i++)
        {
            var c = _sets[i];
            if (!c.Hier) continue;
            for (int j = 0; j < c.Channels; j++)
            {
                var d = c.Bands[band].Msb[j].AsSpan(DeciHistory, _samples);
                if (scaleOnly)
                {
                    int scale = o.DmixScale[nch + j];
                    if (scale == 1 << 15) continue;
                    DcaDsp.Scale(d, scale, 15);
                    if (band != 0) DcaDsp.Scale(c.Deci[j], scale, 15);
                    continue;
                }
                for (int k = 0; k < o.Channels; k++)
                {
                    int coeff = o.DmixCoeff[at++];
                    if (coeff == 0) continue;
                    DcaDsp.MulSub(d, o.Bands[band].Msb[k].AsSpan(DeciHistory, _samples), coeff, 15);
                    if (band != 0) DcaDsp.MulSub(c.Deci[j], o.Deci[k], coeff, 15);
                }
            }
            nch += c.Channels;
            if (nch >= o.HierOfs) break;
        }
    }

    private void ForceLossy(ChannelSet c)
    {
        for (int band = 0; band < c.FreqBands; band++) ClearBand(c, band, -1);
        for (int ch = 0; ch < c.Channels; ch++)
            if ((c.ResidualEncode & 1 << ch) != 0 && _dca.Core.MapSpeaker(c.Remap[ch]) >= 0) c.ResidualEncode &= ~(1 << ch);
    }

    private void CombineResidual(ChannelSet c)
    {
        var core = _dca.Core;
        if ((_dca.PacketMask & DcaDecoder.PacketCore) == 0) throw SharpFFException.InvalidArgument("DTS: residual encoded channels are present without core");
        if (c.Freq != core.OutputRate) throw Bad("XLL sample rate (core differs)");
        if (_samples != core.PcmSamples) throw Bad("XLL sample count (core differs)");
        var o = NextHierDmix(c);
        for (int ch = 0; ch < c.Channels; ch++)
        {
            if ((c.ResidualEncode & 1 << ch) != 0) continue;
            int spkr = core.MapSpeaker(c.Remap[ch]);
            if (spkr < 0) throw Bad("residual encoded channel");
            int shift = 24 - c.PcmBitRes + LsbWidth(c, 0, ch);
            if (shift > 24) throw Bad("core shift");
            int round = shift > 0 ? 1 << (shift - 1) : 0;
            var src = core.Output[spkr].AsSpan(0, _samples);
            var dst = c.Bands[0].Msb[ch].AsSpan(DeciHistory, _samples);
            if (o is not null)
            {
                int inv = o.DmixScaleInv[c.HierOfs + ch];
                for (int n = 0; n < dst.Length; n++) dst[n] += DcaDsp.Clip23((DcaDsp.Mul(src[n], inv, 16) + round) >> shift);
            }
            else
                for (int n = 0; n < dst.Length; n++) dst[n] += (src[n] + round) >> shift;
        }
    }

    /// <summary>ff_dca_xll_filter_frame.</summary>
    public Frame FilterFrame()
    {
        var p = _sets[0];
        ref readonly var asset = ref _dca.Exss.A;
        if ((_dca.PacketMask & DcaDecoder.PacketRecovery) != 0)
        {
            for (int i = 0; i < _nsets; i++)
            {
                if (i < _activeSets) ForceLossy(_sets[i]);
                if (!_sets[i].Primary) _sets[i].DmixEmbedded = false;
            }
            _scalableLsbs = false;
            _fixedLsbWidth = 0;
        }
        _outputMask = 0;
        for (int i = 0; i < _activeSets; i++)
        {
            var c = _sets[i];
            FilterBand(c, 0);
            if (!c.AllLossless) CombineResidual(c);
            if (_scalableLsbs) AssembleLsbs(c, 0);
            if (c.FreqBands > 1)
            {
                FilterBand(c, 1);
                AssembleLsbs(c, 1);
            }
            _outputMask |= c.ChMask;
        }
        for (int i = 1; i < _nsets; i++)
        {
            var c = _sets[i];
            if (!c.IsHierDmix) continue;
            for (int j = 0; j < c.FreqBands; j++) if (c.Bands[j].DmixEmbedded) ApplyDmix(c, j, i >= _activeSets);
            if (i >= _activeSets) break;
        }
        int ofs = DeciHistory;
        if (_freqBands > 1)
        {
            ofs = 0;
            for (int i = 0; i < _activeSets; i++)
            {
                var c = _sets[i];
                for (int ch = 0; ch < c.Channels; ch++)
                {
                    c.Deci[ch].CopyTo(c.Bands[0].Msb[ch], 0);
                    if (c.Assembled[ch].Length < 2 * _samples) c.Assembled[ch] = new int[2 * _samples];
                    DcaDsp.AssembleFreqBands(c.Assembled[ch], c.Bands[0].Msb[ch], c.Bands[1].Msb[ch].AsSpan(DeciHistory), DcaTables.DcaXllBandCoeff, _samples);
                    _out[c.Remap[ch]] = c.Assembled[ch];
                }
            }
        }

        bool fold = false;
        if (_xHeights && _dca.RequestLayout == 0 && _freqBands == 1 && PopCount(_outputMask) == 8 &&
            (_outputMask & ~(1 << Ls | 1 << Rs | 1 << Lss | 1 << Rss)) == (Layout30 | 1 << Lfe1 | 1 << Lsr | 1 << Rsr))
        {
            if (_xHeightsDecoded && (_dca.PacketMask & DcaDecoder.PacketRecovery) == 0)
            {
                int adj = p.PcmBitRes - _x.PcmBitRes;
                FilterBand(_x, 0);
                if (_scalableLsbs) AssembleLsbs(_x, 0);
                if (adj != 0)
                    for (int i = 0; i < 4; i++) foreach (ref int v in Samples(HeightSpeakers[i], ofs)) v <<= adj;
                fold = true;
            }
            else
            {
                if (_silence is null || _silence.Length < _samples + ofs) _silence = new int[_samples + ofs];
                Array.Clear(_silence);
                for (int i = 0; i < 4; i++) _out[HeightSpeakers[i]] = _silence;
            }
            _outputMask |= HeightMask;
        }
        if (_dca.RequestLayout != 0)
        {
            if ((_outputMask & 1 << Lss) != 0)
            {
                _out[Ls] = _out[Lss];
                _outputMask = (_outputMask & ~(1 << Lss)) | 1 << Ls;
            }
            if ((_outputMask & 1 << Rss) != 0)
            {
                _out[Rs] = _out[Rss];
                _outputMask = (_outputMask & ~(1 << Rss)) | 1 << Rs;
            }
        }
        bool stereo = _dca.RequestLayout == LayoutStereo && (_outputMask & LayoutStereo) == LayoutStereo && p.DmixEmbedded && (p.DmixType is DmixLoRo or DmixLtRt);
        int request = stereo ? LayoutStereo : _outputMask;
        var layout = _dca.SetLayout(_remap, request);
        var par = _dca.Par;
        par.SampleRate = p.Freq << (_freqBands - 1);
        bool s16 = p.StorageBitRes == 16;
        int shift = (s16 ? 16 : 24) - p.PcmBitRes;
        par.SampleFormat = s16 ? SampleFormat.S16P : SampleFormat.S32P;
        if (fold)
            for (int i = 0; i < 4; i++)
            {
                Span<int> height = Samples(HeightSpeakers[i], ofs), bed = Samples(FoldSpeakers[i], ofs);
                for (int k = 0; k < height.Length; k++)
                {
                    height[k] <<= shift;
                    bed[k] = (bed[k] << shift) - DcaDsp.Mul(height[k], HeightFold, 15);
                }
            }
        par.Profile = _xImaxSync ? ProfileMaXImax : _xSync ? ProfileMaX : ProfileMa;
        par.BitsPerRawSample = p.StorageBitRes;
        par.BitRate = 0;
        int nsamples = _samples << (_freqBands - 1);
        if (request != _outputMask) DcaCore.DownmixStereo(_out, ofs, p.DmixCoeff, nsamples, _outputMask);
        var f = _dca.CreateFrame();
        f.AllocAudio(par.SampleFormat, layout, nsamples, par.SampleRate);
        const int Folded = HeightMask | 1 << L | 1 << R | 1 << Lsr | 1 << Rsr;
        for (int i = 0; i < layout.Channels; i++)
        {
            var s = _out[_remap[i]].AsSpan(ofs, nsamples);
            int sh = fold && (Folded & 1 << _remap[i]) != 0 ? 0 : shift;
            if (s16) WriteS16(s, f.AudioData(i), sh);
            else if (_out[_remap[i]] == _silence) f.AudioData(i).Clear();
            else DcaCore.WriteS32(s, f.AudioData(i), sh);
        }
        int matrix = 0;
        if (!asset.OneToOneMap) matrix = asset.RepresentationType switch { 2 => 1, 3 => 6, _ => 0 };
        else if (request != _outputMask && p.DmixType == DmixLtRt) matrix = 1;
        if (p.ChMask == _outputMask && _dca.RequestLayout == 0 && p.DmixEmbedded && (p.DmixType is DmixLoRo or DmixLtRt)) _dca.SetDownmixMatrix(f, p.DmixType, _outputMask, p.DmixCoeff, _remap);
        _dca.SetMatrixEncoding(f, matrix);
        return f;
    }

    private Span<int> Samples(int spkr, int ofs) => _out[spkr].AsSpan(ofs, _samples);

    private static void WriteS16(ReadOnlySpan<int> s, Span<byte> d, int shift)
    {
        for (int i = 0; i < s.Length; i++) System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(d[(2 * i)..], MathUtil.ClipInt16(s[i] << shift));
    }

    /// <summary>clear_pbr.</summary>
    public void Flush() => _pbrLength = _pbrDelay = 0;
}
