// Port of kvazaar src/encoderstate.c, the part below frames (BSD-3-Clause; Copyright (c) 2021, Tampere University, ITU/ISO/IEC, project
// contributors). See licences/kvazaar.txt.
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Kvazaar;

/// <summary>Encodes the CTUs of a frame: search, quantisation, loop filters and the syntax of the slice data.</summary>
internal sealed partial class CtuEncoder
{
    private readonly EncoderControl _control;
    private readonly Config _cfg;
    private readonly RateControl _rate;
    private readonly ScalingLists _lists;
    /// <summary>Levels of the current CTU.</summary>
    private readonly LcuCoefficients _coeff;

    private StateNode S = null!;
    private FrameState Frame = null!;
    private Tile Tile = null!;
    private Picture _source = null!;
    private CodedPicture _rec = null!;

    public CtuEncoder(EncoderControl control, RateControl rate)
    {
        (_control, _cfg, _rate, _lists) = (control, control.Config, rate, control.ScalingLists);
        _workTree = new Lcu[5];
        for (int i = 0; i < _workTree.Length; i++) _workTree[i] = new Lcu(_sourcePixels, _top, _left);
        _coeff = _workTree[0].Coeff;
    }

    /// <summary>Encodes a frame into the streams of the tree.</summary>
    public void Encode(FrameState frame, StateNode main)
    {
        (Frame, _source, _rec) = (frame, frame.Source!, frame.Rec!);
        Start(main);
        Run(main);
    }

    private void Start(StateNode node)
    {
        node.Stream.Clear();
        foreach (StateNode child in node.Children) Start(child);
        if (!node.IsLeaf) return;
        node.Cabac.Start();
        node.Cabac.InitModels(_cfg.SetQpInCu ? 26 : Frame.Qp, Frame.SliceType);
    }

    private void Run(StateNode node)
    {
        for (int i = 0; i < node.Children.Count; i++) Run(node.Children[i]);
        if (!node.IsLeaf) return;
        (S, Tile) = (node, node.Tile);
        // With set-qp-in-cu, slices have the QP 26.
        node.LastQp = _cfg.SetQpInCu ? 26 : Frame.Qp;
        foreach (LcuPosition lcu in node.Lcus)
        {
            EncodeLcu(lcu);
            // The second CTU of a row passes its contexts to the row below.
            if (node.Type == NodeType.Row && lcu.Index == 1 && node.Row + 1 < node.Parent!.Children.Count)
                node.Parent.Children[node.Row + 1].Cabac.Models = node.Cabac.Models;
        }
    }

    private void EncodeLcu(LcuPosition lcu)
    {
        if (_cfg.RateAlgorithm == RateAlgorithm.Oba) _rate.SetLcuOba(Frame, S, lcu);
        else _rate.SetLcu(Frame, S, lcu);
        SearchLcu(lcu);
        SaveSearchBorders(lcu);
        if (Frame.HasQpDeltas)
        {
            int last = S.LastQp, previous = -1;
            SetQps(lcu.Px, lcu.Py, 0, ref last, ref previous);
        }
        if (_cfg.Deblock) Deblock(lcu);
        if (_cfg.Sao != SaoModes.None)
        {
            SaveSaoBorders(lcu);
            SearchSao(lcu);
            ReconstructSao(lcu);
        }
        WriteLcu(lcu);
    }

    private void WriteLcu(LcuPosition lcu)
    {
        long before = S.Stream.Bits;
        ref Cabac c = ref S.Cabac;
        c.Update = true;
        if (_cfg.Sao != SaoModes.None) EncodeSao(ref c, lcu);
        EncodeCodingTree(ref c, lcu.Px, lcu.Py, 0);

        bool end = (_cfg.Slices & SliceModes.Wpp) != 0 ? lcu.LastColumn
            : (_cfg.Slices & SliceModes.Tiles) != 0 ? lcu.LastColumn && lcu.LastRow
            : lcu.LastColumn && lcu.LastRow && Tile.Id == _cfg.TileColumns * _cfg.TileRows - 1;
        c.EncodeBinTerminate(end);
        if (lcu.LastColumn && (lcu.LastRow || _cfg.Wpp))
        {
            if (!end) c.EncodeBinTerminate(true);
            c.Finish();
            S.Stream.Put(1, 1);
            S.Stream.AlignZero();
            c.Start();
        }
        c.Update = false;

        uint bits = (uint)(S.Stream.Bits - before);
        Frame.FrameBits += bits;
        ref LcuStats stats = ref Frame.Stats[LcuIdOf(lcu)];
        if (!Frame.IsIrap) Frame.RemainingWeight -= stats.OriginalWeight;
        stats.Bits = bits;
        stats.Skipped = IsSkipped(lcu);
    }

    private bool IsSkipped(LcuPosition lcu)
    {
        for (int y = 0; y < 64; y += 8)
        {
            for (int x = 0; x < 64; x += 8)
            {
                if (!Cu(lcu.Px + x, lcu.Py + y).Skipped) return false;
            }
        }
        return true;
    }

    /// <summary>set_cu_qps: blocks without coefficients get the QP that the decoder predicts for them.</summary>
    private void SetQps(int x, int y, int depth, ref int last, ref int previous)
    {
        if (x >= Tile.Width || y >= Tile.Height) return;
        ref CuInfo cu = ref Cu(x, y);
        int size = 64 >> depth;
        if (depth == 0) previous = -1;
        if (cu.Depth > depth)
        {
            int half = size / 2;
            SetQps(x, y, depth + 1, ref last, ref previous);
            SetQps(x + half, y, depth + 1, ref last, ref previous);
            SetQps(x, y + half, depth + 1, ref last, ref previous);
            SetQps(x + half, y + half, depth + 1, ref last, ref previous);
            return;
        }
        bool found = previous >= 0;
        int step = 64 >> Math.Max((int)cu.TransformDepth, depth);
        for (int j = y; !found && j < y + size; j += step)
        {
            for (int i = x; !found && i < x + size; i += step) found = Cbf.IsSetAny(Cu(i, j).Cbf, cu.Depth);
        }
        byte qp = found ? cu.Qp : (byte)last;
        if (found) previous = qp;
        for (int j = y; j < y + size; j += 4)
        {
            for (int i = x; i < x + size; i += 4) Cu(i, j).Qp = qp;
        }
        if (IsLastInQpGroup(x, y, depth)) last = qp;
    }

    /// <summary>The block at a position in the tile.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref CuInfo Cu(int x, int y) => ref _rec.Cus.At(Tile.X + x, Tile.Y + y);

    /// <summary>A plane of a picture and where the tile starts in it.</summary>
    private byte[] PlaneOf(Picture picture, int plane, out int offset, out int stride)
    {
        stride = picture.PlaneStride(plane);
        offset = plane == 0 ? Tile.Y * stride + Tile.X : Tile.Y / 2 * stride + Tile.X / 2;
        return picture.Plane(plane);
    }

    private static int SkipContext(Lcu lcu, int x, int y) =>
        (x > 0 && lcu.At((x & 63) - 1, y & 63).Skipped ? 1 : 0) + (y > 0 && lcu.At(x & 63, (y & 63) - 1).Skipped ? 1 : 0);
}
