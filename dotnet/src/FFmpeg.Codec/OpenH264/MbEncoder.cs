// Port of openh264 codec/encoder/core/src/{svc_base_layer_md,svc_mode_decision,svc_encode_mb,md}.cpp
// (BSD-2-Clause; Copyright (c) 2013, Cisco Systems). See licences/openh264.txt.
using FFmpeg.Codec.Dsp;
using FFmpeg.Codec.H264;

namespace FFmpeg.Codec.OpenH264;

/// <summary>Chooses the prediction of a macroblock and transforms and reconstructs it. Writing it is up to the caller.</summary>
internal sealed partial class MbEncoder
{
    private const int IntraVariance = 150, InterVariance = 20;

    private readonly int _mbWidth, _mbHeight, _range;
    private readonly MbCache _cache;
    private readonly Mb[] _mbs;
    private readonly MotionSearch _search = new();

    private readonly Partition _p16x16 = new(0, 0, 16, 16);
    private readonly Partition[] _p16x8 = [new(0, 0, 16, 8), new(0, 8, 16, 8)];
    private readonly Partition[] _p8x16 = [new(0, 0, 8, 16), new(8, 0, 8, 16)];
    private readonly Partition[] _p8x8 = [new(0, 0, 8, 8), new(8, 0, 8, 8), new(0, 8, 8, 8), new(8, 8, 8, 8)];

    // The pictures and the offsets of the macroblock in them.
    private Picture _source, _rec, _ref, _refSource;
    private int _sourceY, _sourceUv, _recY, _recUv;
    private Analysis _analysis;

    private int _lambda;
    private int _cost;
    /// <summary>SAD of all planes if the macroblock is skipped.</summary>
    private int _skipCost;
    private int _expectedSad, _expectedSkipSad;

    public MbEncoder(Settings settings, MbCache cache, Mb[] mbs, Picture any, Analysis analysis)
    {
        _mbWidth = settings.MbWidth;
        _mbHeight = settings.MbHeight;
        _range = settings.MvRange;
        _cache = cache;
        _mbs = mbs;
        _source = _rec = _ref = _refSource = any;
        _analysis = analysis;
    }

    /// <param name="refSource">What <paramref name="reference"/> was coded from.</param>
    public void StartPicture(Picture source, Picture rec, Picture reference, Picture refSource)
    {
        _source = source;
        _rec = rec;
        _ref = reference;
        _refSource = refSource;
        _search.StartPicture(source, reference);
    }

    /// <summary>Loads the neighbours. The QP of the macroblock is set already.</summary>
    public void Start(Mb mb, bool intraSlice)
    {
        _sourceY = (mb.X + mb.Y * _source.Stride) << 4;
        _sourceUv = (mb.X + mb.Y * _source.StrideUv) << 3;
        _recY = (mb.X + mb.Y * _rec.Stride) << 4;
        _recUv = (mb.X + mb.Y * _rec.StrideUv) << 3;
        mb.Cbp = 0;
        Prediction.LoadIntra(_cache, mb, _mbs, _mbWidth);
        _cache.PredY = _cache.PredY0;
        if (intraSlice) return;
        Prediction.LoadInter(_cache, mb, _mbs, _mbWidth, _rec.SkipSad, _analysis.Background);
        _cache.RefMbType = _ref.MbTypes[mb.Index];
        _cache.Collocated = false;
        mb.Mv16x16 = default;
        _rec.Mvs[mb.Index] = default;
        _search.StartMb(mb, _source.Y + _sourceY, _ref.Y + _recY, _mbWidth, _mbHeight, _range);
    }

    public void EncodeIntra(Mb mb)
    {
        _lambda = Tables.QpCost[mb.LumaQp];
        _cost = ChooseIntra16x16();
        mb.Type = MbType.Intra16x16;
        FinishIntra(mb);
    }

    /// <summary>Tries Intra4x4 as well, then codes luma and chroma.</summary>
    private void FinishIntra(Mb mb)
    {
        if (SourceVariance() >= IntraVariance)
        {
            int cost = Encode4x4(mb);
            if (cost < _cost)
            {
                mb.Type = MbType.Intra4x4;
                _cost = cost;
            }
        }
        if (mb.Type == MbType.Intra16x16)
        {
            mb.Cbp = 0;
            Encode16x16(mb);
        }
        EncodeIntraChroma(mb);
        mb.ChromaMode = _cache.ChromaMode;
        mb.Sad = 0;
    }

    /// <summary>Variance of the averages of the 4x4 blocks, times 16.</summary>
    private int SourceVariance()
    {
        int sum = 0, squares = 0;
        for (int y = 0; y < 16; y += 4)
        {
            for (int x = 0; x < 16; x += 4)
            {
                var block = Pixels.Block4(_source.Data, _source.Y + _sourceY + y * _source.Stride + x, _source.Stride);
                int average = Pixels.Sum(Pixels.Psad(block, default)) >> 4;
                sum += average;
                squares += average * average;
            }
        }
        return squares - ((sum * sum) >> 4);
    }

    private int ChooseIntra16x16()
    {
        byte[] source = _source.Data, rec = _rec.Data;
        int s = _source.Y + _sourceY, sStride = _source.Stride, o = _rec.Y + _recY, stride = _rec.Stride;
        int available = _cache.NeighbourIntra & 7;
        int mode, cost;
        if ((available & 3) == 3)
        {
            var (v, h, dc) = IntraPrediction.Compare16(source, s, sStride, rec, o, stride);
            mode = Intra.V16;
            cost = v + _lambda;
            if (h + 3 * _lambda < cost)
            {
                cost = h + 3 * _lambda;
                mode = Intra.H16;
            }
            if (dc + 3 * _lambda < cost)
            {
                cost = dc + 3 * _lambda;
                mode = Intra.Dc16;
            }
            if (available == 7)
            {
                IntraPrediction.Luma16(_cache.PredY1, Intra.Plane16, rec, o, stride);
                int plane = Pixels.Sad16(source, s, sStride, _cache.PredY1, 0, 16, 16) + 5 * _lambda;
                if (plane < cost)
                {
                    _cache.LumaMode = Intra.Plane16;
                    _cache.PredY = _cache.PredY1;
                    return plane;
                }
            }
            IntraPrediction.Luma16(_cache.PredY0, mode, rec, o, stride);
            _cache.PredY = _cache.PredY0;
        }
        else
        {
            var (dcMode, other) = available switch
            {
                1 or 5 => (Intra.DcLeft16, Intra.H16),
                2 or 6 => (Intra.DcTop16, Intra.V16),
                _ => (Intra.Dc128_16, -1),
            };
            mode = dcMode;
            byte[] best = _cache.PredY0, spare = _cache.PredY1;
            IntraPrediction.Luma16(best, dcMode, rec, o, stride);
            cost = Pixels.Sad16(source, s, sStride, best, 0, 16, 16) + 3 * _lambda;
            if (other >= 0)
            {
                IntraPrediction.Luma16(spare, other, rec, o, stride);
                int c = Pixels.Sad16(source, s, sStride, spare, 0, 16, 16) + (other == Intra.V16 ? 1 : 3) * _lambda;
                if (c < cost)
                {
                    cost = c;
                    mode = other;
                    best = spare;
                }
            }
            _cache.PredY = best;
        }
        _cache.LumaMode = mode;
        return cost;
    }

    private void Encode16x16(Mb mb)
    {
        int qp = mb.LumaQp;
        Span<short> dc = stackalloc short[16];
        var coefs = _cache.Coefs.AsSpan(0, 256);
        var levels = _cache.Levels.AsSpan(0, 256);
        Dct.Forward16x16(coefs, _source.Data, _source.Y + _sourceY, _source.Stride, _cache.PredY);
        Coefs.HadamardDc(dc, coefs);
        Coefs.QuantiseDc(dc, qp, qp + 6);
        Coefs.Scan(_cache.LumaDc, dc);
        Coefs.Quantise(coefs, 16, qp, qp + 6);
        Span<sbyte> counts = mb.Counts;
        int total = 0;
        for (int i = 0; i < 16; i++)
        {
            var block = levels.Slice(i * 16, 16);
            Coefs.ScanAc(block, coefs.Slice(i * 16, 16));
            int count = Coefs.Count(block);
            counts[Tables.Scan4[i]] = (sbyte)count;
            total += count;
        }
        bool hasDc = Coefs.NonZero(_cache.LumaDc) != 0;
        if (hasDc) Coefs.InverseDc(dc, qp);
        int o = _rec.Y + _recY;
        if (total > 0)
        {
            mb.Cbp = 15;
            Coefs.Dequantise(coefs, 16, qp);
            for (int i = 0; i < 16; i++) coefs[i * 16] = dc[Tables.Scan4[i]];
            Dct.Inverse16x16(_rec.Data, o, _rec.Stride, _cache.PredY, coefs);
        }
        else if (hasDc)
        {
            Dct.InverseDcOnly(_rec.Data, o, _rec.Stride, _cache.PredY, dc);
        }
        else
        {
            Pixels.Copy(_rec.Data, o, _rec.Stride, _cache.PredY, 0, 16, 16, 16);
        }
    }

    /// <summary>Chooses the chroma mode by SAD and codes chroma.</summary>
    private void EncodeIntraChroma(Mb mb)
    {
        ReadOnlySpan<byte> modes = (_cache.NeighbourIntra & 7) switch
        {
            1 or 5 => [Intra.DcLeftC, Intra.HC],
            2 or 6 => [Intra.DcTopC, Intra.VC],
            3 => [Intra.VC, Intra.HC, Intra.DcC],
            7 => [Intra.VC, Intra.HC, Intra.DcC, Intra.PlaneC],
            _ => [Intra.Dc128C],
        };
        int cb = _source.U + _sourceUv, cr = _source.V + _sourceUv, stride = _source.StrideUv;
        byte[] best = _cache.PredUv0, spare = _cache.PredUv1;
        int bestCost = int.MaxValue, bestMode = modes[0];
        foreach (int mode in modes)
        {
            IntraPrediction.Chroma(spare, mode, _rec.Data, _rec.U + _recUv, _rec.V + _recUv, _rec.StrideUv);
            int cost = Pixels.Sad8(_source.Data, cb, stride, spare, 0, 8, 8) + Pixels.Sad8(_source.Data, cr, stride, spare, 64, 8, 8);
            cost += _lambda * (mode switch { Intra.HC or Intra.VC => 3, Intra.PlaneC => 5, _ => 1 });
            if (cost >= bestCost) continue;
            bestCost = cost;
            bestMode = mode;
            (best, spare) = (spare, best);
        }
        _cache.ChromaMode = bestMode;

        for (int plane = 0; plane < 2; plane++)
        {
            int s = plane == 0 ? cb : cr, o = (plane == 0 ? _rec.U : _rec.V) + _recUv;
            var coefs = _cache.Coefs.AsSpan(256 + plane * 64, 64);
            Dct.Forward8x8(coefs, _source.Data, s, stride, best, plane * 64, 8);
            QuantiseChroma(mb, plane, true);
            Dct.Inverse8x8(_rec.Data, o, _rec.StrideUv, best, plane * 64, 8, coefs);
        }
    }

    /// <summary>Quantises a chroma plane, keeps the levels and leaves the dequantised coefficients.</summary>
    private void QuantiseChroma(Mb mb, int plane, bool intra)
    {
        int qp = mb.ChromaQp, offset = intra ? qp + 6 : qp;
        var coefs = _cache.Coefs.AsSpan(256 + plane * 64, 64);
        var levels = _cache.Levels.AsSpan(256 + plane * 64, 64);
        var dc = _cache.ChromaDc.AsSpan(plane * 4, 4);
        bool hasDc = Coefs.ChromaDc(coefs, dc, qp, offset) != 0;
        int mask = Coefs.QuantiseFour(coefs, qp, offset);
        int cost = 0;
        for (int i = 0; i < 4; i++)
        {
            var block = levels.Slice(i * 16, 16);
            if ((mask >> i & 1) == 0)
            {
                block.Clear();
                continue;
            }
            Coefs.ScanAc(block, coefs.Slice(i * 16, 16));
            if (intra || (mask >> i & 16) != 0) cost += 9;
            else if (cost < 7) cost += Coefs.SingleCost(block);
        }
        Span<sbyte> counts = mb.Counts;
        int first = 16 + 2 * plane;
        if (cost < 7)
        {
            coefs.Clear();
            counts[first] = counts[first + 1] = counts[first + 4] = counts[first + 5] = 0;
        }
        else
        {
            counts[first] = (sbyte)Coefs.Count(levels[..16]);
            counts[first + 1] = (sbyte)Coefs.Count(levels.Slice(16, 16));
            counts[first + 4] = (sbyte)Coefs.Count(levels.Slice(32, 16));
            counts[first + 5] = (sbyte)Coefs.Count(levels.Slice(48, 16));
            Coefs.Dequantise(coefs, 4, qp);
            mb.Cbp = (mb.Cbp & 15) | 0x20;
        }
        if (!hasDc) return;
        Coefs.InverseChromaDc(coefs, dc, qp);
        if (mb.Cbp >> 4 != 2) mb.Cbp |= 0x10;
    }
}
