// Port of openh264 codec/encoder/core/src/{svc_encode_slice,slice_multi_threading,svc_set_mb_syn_cavlc,svc_set_mb_syn_cabac}.cpp
// (BSD-2-Clause; Copyright (c) 2013, Cisco Systems). See licences/openh264.txt.
using SharpFF.Util;

namespace SharpFF.Codec.OpenH264;

internal sealed partial class FrameEncoder
{
    /// <summary>State before a macroblock, to code it again with a higher QP or in the next slice.</summary>
    private struct Checkpoint
    {
        public BitWriter Bits;
        public CabacWriter Cabac;
        public (int Position, byte Value) Carry;
        public int LastQp, SkipRun;
    }

    private readonly byte[] _savedContexts = new byte[CabacWriter.ContextCount];

    private Slice GetSlice(int i)
    {
        while (_slices.Count <= i) _slices.Add(new(_cache));
        return _slices[i];
    }

    /// <summary>Codes all macroblocks and returns the number of slices.</summary>
    private int EncodeSlices(bool intra)
    {
        int count = 0;
        for (int first = 0; first < _mbs.Length; count++)
        {
            var slice = GetSlice(count);
            slice.FirstMb = first;
            slice.MbCount = _s.SliceMode == SliceMode.Size ? _mbs.Length - first : _s.SliceMbs[count];
            slice.IsIntra = intra;
            slice.Capacity = _capacity;
            slice.SkipRun = 0;
            _rate.StartSlice(slice);
            slice.LastQp = _rate.GlobalQp;
            slice.Bits = new(_raw, _rawPosition);
            WriteHeader(ref slice.Bits, slice);
            int end;
            if (_s.Parameters.Cabac)
            {
                slice.Bits.AlignOnes();
                CabacWriter.InitContexts(slice.Contexts, intra ? 0 : 1, slice.LastQp);
                slice.Cabac.Start(_raw, slice.Bits.Position, slice.Contexts);
                first = EncodeMbs(slice);
                slice.Cabac.Finish();
                end = slice.Cabac.Position;
            }
            else
            {
                first = EncodeMbs(slice);
                if (slice.SkipRun != 0) slice.Bits.PutUe(slice.SkipRun);
                slice.Bits.PutTrailing();
                end = slice.Bits.Position;
            }
            AddNal(intra ? NalIdr : NalSlice, end);
        }
        return count;
    }

    private void WriteHeader(ref BitWriter w, Slice slice)
    {
        w.PutUe(slice.FirstMb);
        w.PutUe(slice.IsIntra ? 2 : 0);
        w.PutUe(0);
        w.Put(ParameterSets.FrameNumBits, (uint)_frameNum);
        if (slice.IsIntra)
        {
            w.PutUe(_idrId);
            w.Put(2, 0); // no long term references
        }
        else
        {
            w.PutFlag(true); // one reference
            w.PutUe(0);
            w.PutFlag(true); // the list starts with the picture before, which it does anyway
            w.PutUe(0);
            w.PutUe(0);
            w.PutUe(3);
            w.PutFlag(false);
            if (_s.Parameters.Cabac) w.PutUe(0);
        }
        w.PutSe(_rate.GlobalQp - 26);
        w.PutUe(_s.Parameters.LoopFilter ? 0 : 1);
        if (!_s.Parameters.LoopFilter) return;
        w.PutSe(0);
        w.PutSe(0);
    }

    /// <summary>Codes the macroblocks of a slice and returns the first one of the next.</summary>
    private int EncodeMbs(Slice slice)
    {
        bool cabac = _s.Parameters.Cabac, bySize = _s.SliceMode == SliceMode.Size, stash = !cabac || bySize;
        int start = Position(slice), end = slice.FirstMb + slice.MbCount;
        Checkpoint before = default;
        for (int i = slice.FirstMb; i < end; i++)
        {
            var mb = _mbs[i];
            if (stash) Save(slice, ref before);
            SetNeighbours(mb, slice.FirstMb);
            _rate.StartMb(slice, mb, Position(slice));
            _encoder.Start(mb, slice.IsIntra);
            EncodeMb(slice, mb, before);
            if (bySize)
            {
                int bytes = (Position(slice) - start + 7) >> 3;
                const int reserve = 100;
                if (i > slice.FirstMb && i < end - 1 && bytes > _s.MaxSliceSize - reserve)
                {
                    Restore(slice, before);
                    return i;
                }
            }
            if (!slice.IsIntra) _encoder.Reconstruct(mb);
            else if (!bySize) _encoder.StoreIntra(mb);
            _rate.EndMb(slice, mb, Position(slice));
        }
        return end;
    }

    /// <summary>Codes a macroblock, with CAVLC several times if a level or the picture gets too large.</summary>
    private void EncodeMb(Slice slice, Mb mb, in Checkpoint before)
    {
        while (true)
        {
            if (slice.IsIntra)
            {
                _encoder.EncodeIntra(mb);
            }
            else
            {
                _encoder.EncodeInter(mb, slice.LastQp);
                _encoder.StoreInter(mb);
            }
            Prediction.StoreCounts(_cache, mb);
            if (_s.Parameters.Cabac)
            {
                CabacSyntax.Write(slice, mb, _mbs, _s.MbWidth);
                return;
            }
            if (CavlcSyntax.Write(slice, mb)) return;
            if (mb.LumaQp >= 50) throw new SharpFFException(ErrorCode.Unknown, "EncodeFrame failed: the coded picture is too large");
            Restore(slice, before);
            mb.LumaQp += 2;
            mb.ChromaQp = Tables.ChromaQp[mb.LumaQp];
        }
    }

    private int Position(Slice slice) => _s.Parameters.Cabac ? slice.Cabac.BitCount : slice.Bits.BitCount;

    private void Save(Slice slice, ref Checkpoint to)
    {
        to.LastQp = slice.LastQp;
        to.SkipRun = slice.SkipRun;
        if (!_s.Parameters.Cabac)
        {
            to.Bits = slice.Bits;
            return;
        }
        to.Cabac = slice.Cabac;
        to.Carry = slice.Cabac.SaveCarry();
        slice.Contexts.CopyTo(_savedContexts, 0);
    }

    private void Restore(Slice slice, in Checkpoint from)
    {
        slice.LastQp = from.LastQp;
        slice.SkipRun = from.SkipRun;
        if (!_s.Parameters.Cabac)
        {
            slice.Bits = from.Bits;
            return;
        }
        slice.Cabac = from.Cabac;
        slice.Cabac.RestoreCarry(from.Carry);
        _savedContexts.CopyTo(slice.Contexts, 0);
    }

    /// <summary>Which macroblocks around belong to the same slice, that is, come after its first one.</summary>
    private void SetNeighbours(Mb mb, int first)
    {
        int width = _s.MbWidth, above = mb.Index - width, bits = 0;
        if (mb.X > 0 && mb.Index - 1 >= first) bits |= Neighbour.Left;
        if (above >= first)
        {
            bits |= Neighbour.Top;
            if (mb.X < width - 1) bits |= Neighbour.TopRight;
        }
        else if (above + 1 >= first && above + 1 >= 0 && mb.Y > 0 && mb.X < width - 1)
        {
            bits |= Neighbour.TopRight;
        }
        if (mb.X > 0 && mb.Y > 0 && above - 1 >= first) bits |= Neighbour.TopLeft;
        mb.Neighbours = bits;
    }
}
