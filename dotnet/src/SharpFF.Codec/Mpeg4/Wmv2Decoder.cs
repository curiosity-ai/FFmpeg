// Port of libavcodec/wmv2dec.c (LGPL-2.1-or-later).
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.Mpeg4;

/// <summary>Windows Media Video 8.</summary>
internal sealed class Wmv2Decoder : MsMpeg4Decoder
{
    private static readonly Vlc[] s_cbp = [Pairs(Mpeg4Tables.MbNonIntra2), Pairs(Mpeg4Tables.MbNonIntra3), Pairs(Mpeg4Tables.MbNonIntra4), Pairs(Mpeg4Tables.MbNonIntra)];

    private readonly bool _mspelBit, _abtFlag, _jTypeBit, _topLeftMv, _perMbRlBit;
    private bool _mspel, _jType, _perMbAbt, _perBlockAbt;
    private int _abtType, _cbpIndex, _hshift;
    private readonly int[] _abtTypes = new int[6];
    private readonly short[] _abtBlock2 = new short[6 * 64];
    private readonly byte[] _mspelTmp = new byte[Wmv2Dsp.ScratchSize];
    private readonly IntraX8 _x8;

    protected override bool MSpel => _mspel;

    public Wmv2Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        Wmv2Transform = true;
        _x8 = new IntraX8(MbWidth, MbHeight);
        // decode_ext_header
        if (par.ExtraData is not { Length: >= 4 } x) return;
        uint v = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(x);
        _bitRate = (int)(v >> 16 & 0x7ff) * 1024;
        _mspelBit = (v >> 15 & 1) != 0;
        LoopFilterOn = (v >> 14 & 1) != 0;
        _abtFlag = (v >> 13 & 1) != 0;
        _jTypeBit = (v >> 12 & 1) != 0;
        _topLeftMv = (v >> 11 & 1) != 0;
        _perMbRlBit = (v >> 10 & 1) != 0;
        int code = (int)(v >> 7 & 7);
        if (code != 0) _sliceHeight = MbHeight / code;
    }

    // ---------------------------------------------------------------- headers

    protected override int DecodeHeader(ref BitReader gb)
    {
        PictType = gb.ReadBit() ? PictureType.P : PictureType.I;
        if (PictType == PictureType.I) gb.Skip(7);
        ChromaQScale = QScale = (int)gb.Read(5);
        if (QScale <= 0) return -1;
        if (PictType == PictureType.I || gb.Peek(1) == 0) return 0;
        var t = gb;
        int run = t.Read(2) == 3 ? MbWidth : MbHeight;
        while (run > 0)
        {
            int block = Math.Min(run, 25);
            if (t.Read(block) + 1 != 1u << block) break;
            run -= block;
        }
        return run == 0 ? FrameSkipped : 0;
    }

    /// <summary>ff_wmv2_decode_secondary_picture_header; returns 1 when the picture was an IntraX8 one.</summary>
    protected override int DecodeSecondHeader(ref BitReader gb)
    {
        if (PictType == PictureType.I)
        {
            CurPic!.MbType.AsSpan(0, MbHeight * MbStride).Clear();
            _jType = _jTypeBit && gb.ReadBit();
            if (!_jType)
            {
                _perMbRl = _perMbRlBit && gb.ReadBit();
                if (!_perMbRl)
                {
                    _rlChromaIndex = Decode012(ref gb);
                    _rlIndex = Decode012(ref gb);
                }
                _dcIndex = (int)gb.Read(1);
                // at least one bit per macroblock is needed in a valid frame
                if (gb.BitsLeft * 8L < (long)((Width + 15) / 16) * ((Height + 15) / 16)) return -1;
            }
            NoRounding = true;
        }
        else
        {
            _jType = false;
            if (!ParseMbSkip(ref gb)) return -1;
            int cbp = Decode012(ref gb), q = QScale > 20 ? 2 : QScale > 10 ? 1 : 0;
            ReadOnlySpan<byte> map = [0, 2, 1, 1, 0, 2, 2, 1, 0];
            _cbpIndex = map[3 * q + cbp];
            _mspel = _mspelBit && gb.ReadBit();
            if (_abtFlag)
            {
                _perMbAbt = !gb.ReadBit();
                if (!_perMbAbt) _abtType = Decode012(ref gb);
            }
            _perMbRl = _perMbRlBit && gb.ReadBit();
            if (!_perMbRl) _rlIndex = _rlChromaIndex = Decode012(ref gb);
            if (gb.BitsLeft < 2) return -1;
            _dcIndex = (int)gb.Read(1);
            _mvIndex = (int)gb.Read(1);
            NoRounding = !NoRounding;
        }
        _esc3Level = _esc3Run = 0;
        if (!_jType) return 0;

        var p = CurPic!;
        var (x, y) = _x8.DecodePicture(ref gb, [p.B0, p.B1, p.B2], [p.O0, p.O1, p.O2], LineSize, UvLineSize, p.QScale, 2 * QScale, (QScale - 1) | 1, LoopFilterOn);
        (MbX, MbY) = (x, y);
        AddSlice(0, 0, (x >> 1) - 1, (y >> 1) - 1, MbEnd);
        return 1;
    }

    private bool ParseMbSkip(ref BitReader gb)
    {
        const int Coded = Mb16x16 | MbForward, Skipped = Coded | MbSkip;
        int[] type = CurPic!.MbType;
        int coded = 0, w = MbWidth, h = MbHeight;
        int mode = (int)gb.Read(2);
        switch (mode)
        {
            case 0:
                for (int y = 0; y < h; y++) type.AsSpan(y * MbStride, w).Fill(Coded);
                break;
            case 1:
                if (gb.BitsLeft < h * w) return false;
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++) type[y * MbStride + x] = gb.ReadBit() ? Skipped : Coded;
                break;
            case 2:
                for (int y = 0; y < h; y++)
                {
                    if (gb.BitsLeft < 1) return false;
                    bool all = gb.ReadBit();
                    if (!all && gb.BitsLeft < w) return false;
                    for (int x = 0; x < w; x++) type[y * MbStride + x] = all || gb.ReadBit() ? Skipped : Coded;
                }
                break;
            default:
                for (int x = 0; x < w; x++)
                {
                    if (gb.BitsLeft < 1) return false;
                    bool all = gb.ReadBit();
                    if (!all && gb.BitsLeft < h) return false;
                    for (int y = 0; y < h; y++) type[y * MbStride + x] = all || gb.ReadBit() ? Skipped : Coded;
                }
                break;
        }
        for (int y = 0; y < h; y++)
            foreach (int t in type.AsSpan(y * MbStride, w))
                if ((t & MbSkip) == 0) coded++;
        return coded <= gb.BitsLeft;
    }

    // ---------------------------------------------------------------- macroblocks

    protected override int DecodeMb(ref BitReader gb)
    {
        int cbp;
        if (PictType == PictureType.P)
        {
            if ((CurPic!.MbType[MbY * MbStride + MbX] & MbSkip) != 0)
            {
                MbIntraFlag = false;
                BlockLastIndex.AsSpan().Fill(-1);
                (MvDir, MvType) = (DirForward, Mv16x16);
                Mv[0] = Mv[1] = 0;
                MbSkipped = true;
                _hshift = 0;
                return 0;
            }
            if (gb.BitsLeft <= 0) return SliceError;
            int code = gb.ReadVlc(s_cbp[_cbpIndex]);
            MbIntraFlag = (code & 0x40) == 0;
            cbp = code & 0x3f;
        }
        else
        {
            MbIntraFlag = true;
            if (gb.BitsLeft <= 0) return SliceError;
            cbp = PredictCbp(gb.ReadVlc(s_mbI));
        }

        if (MbIntraFlag)
        {
            AcPred = gb.ReadBit();
            if (_perMbRl && cbp != 0) _rlIndex = _rlChromaIndex = Decode012(ref gb);
            Block.AsSpan().Clear();
            for (int i = 0; i < 6; i++)
                if (DecodeBlock(ref gb, i, (cbp >> (5 - i) & 1) != 0) < 0) return SliceError;
            return 0;
        }

        int pred = PredictVector(ref gb);
        if (cbp != 0)
        {
            Block.AsSpan().Clear();
            if (_perMbRl) _rlIndex = _rlChromaIndex = Decode012(ref gb);
            _perBlockAbt = false;
            if (_abtFlag && _perMbAbt)
            {
                _perBlockAbt = gb.ReadBit();
                if (!_perBlockAbt) _abtType = Decode012(ref gb);
            }
        }
        int mv = DecodeVector(ref gb, X(pred), Y(pred));
        (Mv[0], Mv[1]) = (X(mv), Y(mv));
        _hshift = ((Mv[0] | Mv[1]) & 1) != 0 && _mspel ? (int)gb.Read(1) : 0;
        (MvDir, MvType) = (DirForward, Mv16x16);
        for (int i = 0; i < 6; i++)
            if (DecodeInterBlock(ref gb, i, (cbp >> (5 - i) & 1) != 0) < 0) return SliceError;
        return 0;
    }

    /// <summary>wmv2_pred_motion.</summary>
    private int PredictVector(ref BitReader gb)
    {
        int xy = BlockIndex[0] + MvOff, wrap = B8Stride;
        int[] t = CurPic!.MotionVal[0];
        int a = t[xy - 1];
        // the C code reads the row above the picture here, but does not use it
        if (FirstSliceLine) return a;
        int b = t[xy - wrap], c = t[xy + 2 - wrap];
        if (MbX != 0 && !_mspel && _topLeftMv && Math.Max(Math.Abs(X(a) - X(b)), Math.Abs(Y(a) - Y(b))) >= 8) return gb.ReadBit() ? b : a;
        return MidPredPacked(a, b, c);
    }

    private int DecodeInterBlock(ref BitReader gb, int n, bool coded)
    {
        if (!coded)
        {
            BlockLastIndex[n] = -1;
            return 0;
        }
        if (_perBlockAbt) _abtType = Decode012(ref gb);
        _abtTypes[n] = _abtType;
        if (_abtType == 0) return DecodeBlock(ref gb, n, true);

        var scan = _abtType == 1 ? Mpeg4Tables.Wmv2ScanA : Mpeg4Tables.Wmv2ScanB;
        int sub = Decode012(ref gb) switch { 0 => 2, 1 => 3, _ => 1 };
        if ((sub & 1) != 0 && DecodeBlock(ref gb, Block.AsSpan(n * 64, 64), n, true, scan) < 0) return -1;
        if ((sub & 2) != 0 && DecodeBlock(ref gb, _abtBlock2.AsSpan(n * 64, 64), n, true, scan) < 0) return -1;
        BlockLastIndex[n] = 63;
        return 0;
    }

    // ---------------------------------------------------------------- reconstruction

    protected override void Wmv2AddMb()
    {
        var p = CurPic!;
        AddBlock(0, p.B0, Dest0, LineSize);
        AddBlock(1, p.B0, Dest0 + 8, LineSize);
        AddBlock(2, p.B0, Dest0 + 8 * LineSize, LineSize);
        AddBlock(3, p.B0, Dest0 + 8 + 8 * LineSize, LineSize);
        AddBlock(4, p.B1, Dest1, UvLineSize);
        AddBlock(5, p.B2, Dest2, UvLineSize);
    }

    private void AddBlock(int n, byte[] buf, int offset, int stride)
    {
        if (BlockLastIndex[n] < 0) return;
        int type = _abtTypes[n];
        if (type == 0)
        {
            AddDct(n, buf, offset, stride);
            return;
        }
        Span<short> b1 = Block.AsSpan(n * 64, 64), b2 = _abtBlock2.AsSpan(n * 64, 64);
        if (type == 1)
        {
            Wmv2Dsp.Add84(b1, buf.AsSpan(offset), stride);
            Wmv2Dsp.Add84(b2, buf.AsSpan(offset + 4 * stride), stride);
        }
        else
        {
            Wmv2Dsp.Add48(b1, buf.AsSpan(offset), stride);
            Wmv2Dsp.Add48(b2, buf.AsSpan(offset + 4), stride);
        }
        b2.Clear();
    }

    /// <summary>ff_mspel_motion.</summary>
    protected override void MspelMotion(Picture r, int op)
    {
        int mx = Mv[0], my = Mv[1], mode = 2 * ((my & 1) << 1 | mx & 1) + _hshift;
        int x = Math.Clamp(MbX * 16 + (mx >> 1), -16, Width), y = Math.Clamp(MbY * 16 + (my >> 1), -16, Height);
        if (x <= -16 || x >= Width) mode &= ~3;
        if (y <= -16 || y >= Height) mode &= ~4;
        var cur = CurPic!;
        bool emu = x < 1 || y < 1 || x + 17 >= HEdgePos || y + 17 >= VEdgePos;
        if (emu) Wmv2Dsp.Mspel(cur.B0.AsSpan(Dest0), LineSize, Emulate(0, r.B0, r.O0, LineSize, 19, 19, x - 1, y - 1, HEdgePos, VEdgePos), EmuStride, mode, _mspelTmp);
        else Wmv2Dsp.Mspel(cur.B0.AsSpan(Dest0), LineSize, r.B0.AsSpan(r.O0 + (y - 1) * LineSize + x - 1), LineSize, mode, _mspelTmp);

        int dxy = ((mx & 3) != 0 ? 1 : 0) | ((my & 3) != 0 ? 2 : 0), w = Width >> 1, h = Height >> 1;
        x = Math.Clamp(MbX * 8 + (mx >> 2), -8, w);
        if (x == w) dxy &= ~1;
        y = Math.Clamp(MbY * 8 + (my >> 2), -8, h);
        if (y == h) dxy &= ~2;
        Chroma(op, cur.B1.AsSpan(Dest1), r.B1, r.O1, emu, x, y, dxy);
        Chroma(op, cur.B2.AsSpan(Dest2), r.B2, r.O2, emu, x, y, dxy);
    }

    private void Chroma(int op, Span<byte> dst, byte[] src, int origin, bool emu, int x, int y, int dxy)
    {
        if (emu) Hpel8(op, dst, UvLineSize, Emulate(0, src, origin, UvLineSize, 9, 9, x, y, HEdgePos >> 1, VEdgePos >> 1), EmuStride, 8, dxy);
        else Hpel8(op, dst, UvLineSize, src.AsSpan(origin + y * UvLineSize + x), UvLineSize, 8, dxy);
    }
}
