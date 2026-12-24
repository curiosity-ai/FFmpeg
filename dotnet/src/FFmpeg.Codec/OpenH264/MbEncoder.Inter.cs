// Port of openh264 codec/encoder/core/src/{svc_base_layer_md,svc_mode_decision,svc_encode_mb,svc_encode_slice}.cpp
// (BSD-2-Clause; Copyright (c) 2013, Cisco Systems). See licences/openh264.txt.
using FFmpeg.Codec.Dsp;
using FFmpeg.Codec.H264;

namespace FFmpeg.Codec.OpenH264;

internal sealed partial class MbEncoder
{
    /// <param name="lastQp">QP of the macroblock before, which a skipped one takes over.</param>
    public void EncodeInter(Mb mb, int lastQp)
    {
        _lambda = Tables.QpCost[mb.LumaQp];
        _search.SetLambda(_lambda);

        bool left = IsSkip(mb, Neighbour.Left, -1), top = IsSkip(mb, Neighbour.Top, -_mbWidth);
        bool topRight = IsSkip(mb, Neighbour.TopRight, 1 - _mbWidth);
        bool trySkip = left || top || topRight || IsSkip(mb, Neighbour.TopLeft, -_mbWidth - 1);
        var background = _analysis.Background;
        bool keepSkip = left && top && topRight && background[mb.Index - 1] == 0 && background[mb.Index - _mbWidth] == 0
            && background[mb.Index - _mbWidth + 1] == 0;

        if (IsBackground(mb))
        {
            EncodeBackground(mb, lastQp, Prediction.OfSkip(_cache).Bits == 0);
            return;
        }

        bool skip = false;
        if (trySkip || (!_ref.IsIntra && _cache.RefMbType is MbType.Skip or MbType.Background))
        {
            _expectedSkipSad = Prediction.SkipSad(_cache);
            skip = CanSkip(mb);
        }
        if (skip)
        {
            if (keepSkip)
            {
                Skip(mb, lastQp);
                return;
            }
        }
        else
        {
            _expectedSad = Prediction.Sad(_cache);
            _cost = Search16x16(mb);
            mb.Type = MbType.Inter16x16;
        }

        int intra = ChooseIntra16x16();
        if (intra < _cost)
        {
            mb.Type = MbType.Intra16x16;
            _cost = intra;
            FinishIntra(mb);
        }
        else if (skip)
        {
            Skip(mb, lastQp);
        }
        else
        {
            SearchPartitions(mb);
            Refine(mb);
            mb.Cbp = 0;
            EncodeResidual(mb);
            if (mb.Type == MbType.Inter16x16 && mb.Cbp == 0)
            {
                if (Prediction.OfSkip(_cache).Bits == mb.Mvs[0].Bits) mb.Type = MbType.Skip;
                _cache.Collocated = mb.Mvs[0].Bits == 0;
            }
        }
    }

    private bool IsSkip(Mb mb, int neighbour, int offset) => (mb.Neighbours & neighbour) != 0 && _mbs[mb.Index + offset].Type == MbType.Skip;

    /// <summary>After <see cref="EncodeInter"/>: keeps what the next picture needs, before the macroblock is written.</summary>
    public void StoreInter(Mb mb)
    {
        int i = mb.Index;
        _rec.SkipSad[i] = mb.Type == MbType.Skip ? _skipCost : 0;
        _rec.MbTypes[i] = mb.Type;
        // The QP that really made the pixels, when they only have been copied.
        _rec.MbQp[i] = mb.Cbp != 0 || _ref.IsIntra || !_cache.Collocated ? (byte)mb.LumaQp : _ref.MbQp[i];
        if (mb.Type == MbType.Background) mb.Type = MbType.Skip;
    }

    /// <summary>The same for macroblocks of an I slice, after writing.</summary>
    public void StoreIntra(Mb mb) => _rec.MbQp[mb.Index] = (byte)mb.LumaQp;

    /// <summary>Adds the residual, once it is sure that the macroblock stays as it is.</summary>
    public void Reconstruct(Mb mb)
    {
        if (mb.Cbp == 0 || mb.IsIntra || mb.Type == MbType.Skip) return;
        var rec = _rec.Data;
        ReadOnlySpan<short> coefs = _cache.Coefs;
        if ((mb.Cbp & 15) != 0)
        {
            int o = _rec.Y + _recY;
            for (int i = 0; i < 4; i++)
            {
                if ((mb.Cbp >> i & 1) == 0) continue;
                int at = o + (i >> 1) * 8 * _rec.Stride + (i & 1) * 8;
                Dct.Inverse8x8(rec, at, _rec.Stride, rec, at, _rec.Stride, coefs.Slice(i * 64, 64));
            }
        }
        if (mb.Cbp >> 4 == 0) return;
        Dct.Inverse8x8(rec, _rec.U + _recUv, _rec.StrideUv, rec, _rec.U + _recUv, _rec.StrideUv, coefs.Slice(256, 64));
        Dct.Inverse8x8(rec, _rec.V + _recUv, _rec.StrideUv, rec, _rec.V + _recUv, _rec.StrideUv, coefs.Slice(320, 64));
    }

    /// <summary>Is the macroblock unchanged background, chroma included?</summary>
    private bool IsBackground(Mb mb)
    {
        int i = mb.Index;
        if (_analysis.Background[i] == 0 || (_cache.RefMbType & MbType.IntraMask) != 0) return false;
        int refQp = _ref.MbQp[i];
        if (refQp - mb.LumaQp > 3 && refQp > 26) return false;

        const int tooLarge = 640, invisible = 128;
        int cb = Pixels.Sad8(_source.Data, _source.U + _sourceUv, _source.StrideUv, _ref.Data, _ref.U + _recUv, _ref.StrideUv, 8);
        int cr = Pixels.Sad8(_source.Data, _source.V + _sourceUv, _source.StrideUv, _ref.Data, _ref.V + _recUv, _ref.StrideUv, 8);
        int sad = cb + cr;
        _expectedSkipSad = Prediction.SkipSad(_cache);
        if (_expectedSkipSad > invisible && sad >= _expectedSkipSad) return false;
        if (!_ref.IsIntra && _cache.RefMbType == MbType.Skip && _ref.SkipSad[i] > invisible && sad >= _ref.SkipSad[i]) return false;
        return cb <= tooLarge && cr <= tooLarge;
    }

    /// <summary>Copies the reference: as a skipped macroblock when the prediction of the vector is zero.</summary>
    private void EncodeBackground(Mb mb, int lastQp, bool skip)
    {
        int refY = _ref.Y + _recY, refU = _ref.U + _recUv, refV = _ref.V + _recUv;
        mb.Cbp = 0;
        mb.Mv16x16 = default;
        _rec.Mvs[mb.Index] = default;
        _cache.Collocated = true;
        _cost = 0;
        mb.Sad = Pixels.Sad16(_source.Data, _source.Y + _sourceY, _source.Stride, _ref.Data, refY, _ref.Stride, 16);
        ((Span<Mv>)mb.Mvs).Clear();
        if (skip)
        {
            mb.Type = MbType.Background;
            SetQp(mb, lastQp);
            CopyMb(_rec, _ref);
            ((Span<sbyte>)mb.Counts).Clear();
            // What later pictures compare with is the source of the pixels shown.
            CopyMb(_source, _refSource);
            return;
        }
        mb.Type = MbType.Inter16x16;
        _cache.Mvps[0] = Prediction.Median(_cache, 0, 4);
        Pixels.Copy(_cache.PredY, 0, 16, _ref.Data, refY, _ref.Stride, 16, 16);
        Pixels.Copy(_cache.PredUv0, 0, 8, _ref.Data, refU, _ref.StrideUv, 8, 8);
        Pixels.Copy(_cache.PredUv0, 64, 8, _ref.Data, refV, _ref.StrideUv, 8, 8);
        _cost = mb.Sad;
        EncodeResidual(mb);
    }

    private static void SetQp(Mb mb, int qp)
    {
        mb.LumaQp = qp;
        mb.ChromaQp = Tables.ChromaQp[qp];
    }

    private void CopyMb(Picture to, Picture from)
    {
        // Source and reconstructed pictures have the same layout.
        Pixels.Copy(to.Data, to.Y + _recY, to.Stride, from.Data, from.Y + _recY, from.Stride, 16, 16);
        Pixels.Copy(to.Data, to.U + _recUv, to.StrideUv, from.Data, from.U + _recUv, from.StrideUv, 8, 8);
        Pixels.Copy(to.Data, to.V + _recUv, to.StrideUv, from.Data, from.V + _recUv, from.StrideUv, 8, 8);
    }

    private void Skip(Mb mb, int lastQp)
    {
        mb.Type = MbType.Skip;
        CopyToRec(_cache.Skip, 0, _cache.Skip, 256);
        ((Span<sbyte>)mb.Counts).Clear();
        mb.Cbp = 0;
        SetQp(mb, lastQp);
        _cache.Collocated = mb.Mvs[0].Bits == 0;
    }

    private void CopyToRec(byte[] luma, int y, byte[] chroma, int uv)
    {
        Pixels.Copy(_rec.Data, _rec.Y + _recY, _rec.Stride, luma, y, 16, 16, 16);
        Pixels.Copy(_rec.Data, _rec.U + _recUv, _rec.StrideUv, chroma, uv, 8, 8, 8);
        Pixels.Copy(_rec.Data, _rec.V + _recUv, _rec.StrideUv, chroma, uv + 64, 8, 8, 8);
    }

    private void PredictChroma(byte[] dst, int at, int x, int y, int width, int height, Mv mv)
    {
        int from = _recUv + (y + (mv.Y >> 3)) * _ref.StrideUv + x + (mv.X >> 3);
        H264Qpel.Chroma<Px8, H264Qpel.Put>(dst, at, 8, _ref.Data, _ref.U + from, _ref.StrideUv, width, height, mv.X & 7, mv.Y & 7);
        H264Qpel.Chroma<Px8, H264Qpel.Put>(dst, at + 64, 8, _ref.Data, _ref.V + from, _ref.StrideUv, width, height, mv.X & 7, mv.Y & 7);
    }

    /// <summary>Tries the vector of a skipped macroblock: good when the residual would be nothing or the cost is as low as that of skipped neighbours.</summary>
    private bool CanSkip(Mb mb)
    {
        var mv = Prediction.OfSkip(_cache);
        int fullX = mv.X >> 2, fullY = mv.Y >> 2;
        int x = mb.X * 16 + fullX, y = mb.Y * 16 + fullY;
        if (x < -29 || x > _mbWidth * 16 + 12 || y < -29 || y > _mbHeight * 16 + 12) return false;

        var skip = _cache.Skip;
        byte[] source = _source.Data;
        int sourceY = _source.Y + _sourceY, sourceU = _source.U + _sourceUv, sourceV = _source.V + _sourceUv;
        H264Qpel.Luma<Px8, H264Qpel.Put>(skip, 0, 16, _ref.Data, _ref.Y + _recY + fullY * _ref.Stride + fullX, _ref.Stride, 16, 16, mv.X & 3, mv.Y & 3);
        PredictChroma(skip, 256, 0, 0, 8, 8, mv);
        int luma = Pixels.Sad16(source, sourceY, _source.Stride, skip, 0, 16, 16);
        int sad = luma + Pixels.Sad8(source, sourceU, _source.StrideUv, skip, 256, 8, 8) + Pixels.Sad8(source, sourceV, _source.StrideUv, skip, 320, 8, 8);
        bool accept = sad == 0 || sad < _expectedSkipSad || (!_ref.IsIntra && _cache.RefMbType == MbType.Skip && sad < _ref.SkipSad[mb.Index]);
        if (!accept)
        {
            Dct.Forward16x16(_cache.Coefs, source, sourceY, _source.Stride, skip);
            if (!IsLumaNothing(mb.LumaQp)) return false;
            int qp = Tables.ChromaQp[mb.LumaQp];
            if (!IsChromaNothing(sourceU, 256, qp) || !IsChromaNothing(sourceV, 320, qp)) return false;
        }
        ((Span<Mv>)mb.Mvs).Fill(mv);
        mb.Sad = _cost = luma;
        _skipCost = sad;
        mb.Mv16x16 = mv;
        _rec.Mvs[mb.Index] = mv;
        return true;
    }

    private bool IsLumaNothing(int qp)
    {
        int cost = 0;
        for (int i = 0; i < 4; i++)
        {
            cost = AddCost(_cache.Coefs.AsSpan(i * 64, 64), qp, false, 6, cost);
            if (cost < 0) return false;
        }
        return true;
    }

    private bool IsChromaNothing(int source, int pred, int qp)
    {
        var coefs = _cache.Coefs.AsSpan(256, 64);
        Dct.Forward8x8(coefs, _source.Data, source, _source.StrideUv, _cache.Skip, pred, 8);
        return !Coefs.HasChromaDc(coefs, qp, qp) && AddCost(coefs, qp, true, 7, 0) >= 0;
    }

    /// <summary>Adds the cost of four blocks. -1 when it reaches the limit.</summary>
    private static int AddCost(Span<short> coefs, int qp, bool chroma, int limit, int cost)
    {
        Span<short> levels = stackalloc short[16];
        int mask = Coefs.QuantiseFour(coefs, qp, qp);
        if (mask >> 4 != 0) return -1;
        for (int i = 0; i < 4; i++)
        {
            if ((mask >> i & 1) == 0) continue;
            if (chroma) Coefs.ScanAc(levels, coefs.Slice(i * 16, 16));
            else Coefs.Scan(levels, coefs.Slice(i * 16, 16));
            cost += Coefs.SingleCost(levels);
            if (cost >= limit) return -1;
        }
        return cost;
    }

    private int Search16x16(Mb mb)
    {
        var candidates = _search.Candidates;
        int count = 1;
        candidates[0] = default;
        if ((mb.Neighbours & Neighbour.Left) != 0) candidates[count++] = _mbs[mb.Index - 1].Mv16x16;
        if ((mb.Neighbours & Neighbour.Top) != 0) candidates[count++] = _mbs[mb.Index - _mbWidth].Mv16x16;
        if (!_ref.IsIntra)
        {
            if (mb.X < _mbWidth - 1) candidates[count++] = _ref.Mvs[mb.Index + 1];
            if (mb.Y < _mbHeight - 1) candidates[count++] = _ref.Mvs[mb.Index + _mbWidth];
        }
        _p16x16.Predictor = Prediction.Median(_cache, 0, 4);
        _search.Search(_p16x16, count, _expectedSad);
        mb.Mv16x16 = _p16x16.Mv;
        _rec.Mvs[mb.Index] = _p16x16.Mv;
        return _p16x16.Cost;
    }

    /// <summary>Tries smaller partitions where the difference to the source of the last picture is uneven.</summary>
    private void SearchPartitions(Mb mb)
    {
        switch (Unevenness(_analysis.Sad8x8.AsSpan(mb.Index * 4, 4)))
        {
            case 15:
                break;
            case 3 or 12:
                Take(mb, MbType.Inter16x8, Search16x8(), _cost);
                break;
            case 5 or 10:
                Take(mb, MbType.Inter8x16, Search8x16(), _cost);
                break;
            case 6 or 9:
                Take(mb, MbType.Inter8x8, Search8x8(), _cost);
                break;
            default:
                if (!Take(mb, MbType.Inter8x8, Search8x8(), _cost)) break;
                Take(mb, MbType.Inter16x8, Search16x8(), _cost + 1);
                Take(mb, MbType.Inter8x16, Search8x16(), _cost + 1);
                break;
        }
    }

    private bool Take(Mb mb, int type, int cost, int limit)
    {
        if (cost >= limit) return false;
        _cost = cost;
        mb.Type = type;
        return true;
    }

    /// <summary>Which 8x8 blocks have a higher SAD than the average, first one in bit 3. 15 when they are all alike.</summary>
    private static int Unevenness(ReadOnlySpan<int> sad)
    {
        int average = (sad[0] + sad[1] + sad[2] + sad[3]) >> 2;
        int variance = 0, mask = 0;
        for (int i = 0; i < 4; i++)
        {
            int d = (sad[i] >> 6) - (average >> 6);
            variance += d * d;
            if (sad[i] > average) mask |= 8 >> i;
        }
        return variance < InterVariance ? 15 : mask;
    }

    private int Search16x8()
    {
        int cost = 0;
        _search.Candidates[0] = default;
        for (int i = 0; i < 2; i++)
        {
            var p = _p16x8[i];
            p.Predictor = Prediction.Of16x8(_cache, i);
            _search.Search(p, 1, _expectedSad >> 1);
            Prediction.Store8x8(_cache, i * 2, p.Mv);
            Prediction.Store8x8(_cache, i * 2 + 1, p.Mv);
            cost += p.Cost;
        }
        return cost;
    }

    private int Search8x16()
    {
        int cost = 0;
        _search.Candidates[0] = default;
        for (int i = 0; i < 2; i++)
        {
            var p = _p8x16[i];
            p.Predictor = Prediction.Of8x16(_cache, i);
            _search.Search(p, 1, _expectedSad >> 1);
            Prediction.Store8x8(_cache, i, p.Mv);
            Prediction.Store8x8(_cache, i + 2, p.Mv);
            cost += p.Cost;
        }
        return cost;
    }

    private int Search8x8()
    {
        int cost = 0;
        _search.Candidates[0] = default;
        for (int i = 0; i < 4; i++)
        {
            var p = _p8x8[i];
            p.Predictor = Prediction.Median(_cache, i * 4, 2);
            _search.Search(p, 1, _expectedSad >> 2);
            Prediction.Store8x8(_cache, i, p.Mv);
            cost += p.Cost;
        }
        return cost;
    }

    /// <summary>Quarter pixel vectors and the prediction for the chosen partitions.</summary>
    private void Refine(Mb mb)
    {
        byte[] predY = _cache.PredY, predUv = _cache.PredUv0;
        Span<Mv> mvs = mb.Mvs;
        switch (mb.Type)
        {
            case MbType.Inter16x16:
                _search.Refine(_p16x16, predY);
                var mv = _p16x16.Mv;
                mvs.Fill(mv);
                _cache.Mvps[0] = _p16x16.Predictor;
                PredictChroma(predUv, 0, 0, 0, 8, 8, mv);
                mb.Sad = _cost = _p16x16.Cost;
                _skipCost = Pixels.Sad16(_source.Data, _source.Y + _sourceY, _source.Stride, predY, 0, 16, 16)
                    + Pixels.Sad8(_source.Data, _source.U + _sourceUv, _source.StrideUv, predUv, 0, 8, 8)
                    + Pixels.Sad8(_source.Data, _source.V + _sourceUv, _source.StrideUv, predUv, 64, 8, 8);
                return;
            case MbType.Inter16x8:
                for (int i = 0; i < 2; i++)
                {
                    var p = _p16x8[i];
                    p.Predictor = _cache.Mvps[i] = Prediction.Of16x8(_cache, i);
                    _search.Refine(p, predY);
                    Prediction.Store8x8(_cache, i * 2, p.Mv);
                    Prediction.Store8x8(_cache, i * 2 + 1, p.Mv);
                    mvs.Slice(i * 8, 8).Fill(p.Mv);
                    PredictChroma(predUv, i * 32, 0, i * 4, 8, 4, p.Mv);
                }
                mb.Sad = _p16x8[0].Cost + _p16x8[1].Cost;
                break;
            case MbType.Inter8x16:
                for (int i = 0; i < 2; i++)
                {
                    var p = _p8x16[i];
                    p.Predictor = _cache.Mvps[i] = Prediction.Of8x16(_cache, i);
                    _search.Refine(p, predY);
                    Prediction.Store8x8(_cache, i, p.Mv);
                    Prediction.Store8x8(_cache, i + 2, p.Mv);
                    Store8x8(mvs, i, p.Mv);
                    Store8x8(mvs, i + 2, p.Mv);
                    PredictChroma(predUv, i * 4, i * 4, 0, 4, 8, p.Mv);
                }
                mb.Sad = _p8x16[0].Cost + _p8x16[1].Cost;
                break;
            default:
                mb.Sad = 0;
                for (int i = 0; i < 4; i++)
                {
                    var p = _p8x8[i];
                    p.Predictor = _cache.Mvps[(i & 1) * 2 + (i >> 1) * 8] = Prediction.Median(_cache, i * 4, 2);
                    _search.Refine(p, predY);
                    Prediction.Store8x8(_cache, i, p.Mv);
                    Store8x8(mvs, i, p.Mv);
                    PredictChroma(predUv, (i >> 1) * 32 + (i & 1) * 4, (i & 1) * 4, (i >> 1) * 4, 4, 4, p.Mv);
                    mb.Sad += p.Cost;
                }
                break;
        }
        _cost = mb.Sad;

        static void Store8x8(Span<Mv> mvs, int part, Mv mv)
        {
            int o = (part & 1) * 2 + (part >> 1) * 8;
            mvs[o] = mvs[o + 1] = mvs[o + 4] = mvs[o + 5] = mv;
        }
    }

    /// <summary>
    /// Transforms and quantises the difference to the prediction and puts the prediction into the picture.
    /// Blocks with a few small levels are not worth their bits and get none.
    /// </summary>
    private void EncodeResidual(Mb mb)
    {
        int qp = mb.LumaQp;
        var coefs = _cache.Coefs.AsSpan(0, 256);
        var levels = _cache.Levels.AsSpan(0, 256);
        Dct.Forward16x16(coefs, _source.Data, _source.Y + _sourceY, _source.Stride, _cache.PredY);
        Span<int> cost = stackalloc int[4];
        int total = 0;
        for (int i = 0; i < 4; i++)
        {
            var part = coefs.Slice(i * 64, 64);
            int mask = Coefs.QuantiseFour(part, qp, qp);
            int c = 0;
            for (int j = 0; j < 4; j++)
            {
                var block = levels.Slice((i * 4 + j) * 16, 16);
                if ((mask >> j & 1) == 0)
                {
                    block.Clear();
                    continue;
                }
                Coefs.Scan(block, part.Slice(j * 16, 16));
                if ((mask >> j & 16) != 0) c += 9;
                else if (c < 6) c += Coefs.SingleCost(block);
            }
            cost[i] = c;
            total += c;
        }
        Span<sbyte> counts = mb.Counts;
        counts[..16].Clear();
        if (total >= 6)
        {
            for (int i = 0; i < 4; i++)
            {
                if (cost[i] < 4) continue;
                for (int j = i * 4; j < i * 4 + 4; j++) counts[Tables.Scan4[j]] = (sbyte)Coefs.Count(levels.Slice(j * 16, 16));
                Coefs.Dequantise(coefs.Slice(i * 64, 64), 4, qp);
                mb.Cbp |= 1 << i;
            }
        }

        var chroma = _cache.PredUv0;
        Dct.Forward8x8(_cache.Coefs.AsSpan(256, 64), _source.Data, _source.U + _sourceUv, _source.StrideUv, chroma, 0, 8);
        Dct.Forward8x8(_cache.Coefs.AsSpan(320, 64), _source.Data, _source.V + _sourceUv, _source.StrideUv, chroma, 64, 8);
        QuantiseChroma(mb, 0, false);
        QuantiseChroma(mb, 1, false);
        CopyToRec(_cache.PredY, 0, chroma, 0);
    }
}
