// Port of the macroblock level of libavcodec/mpegvideo_enc.c, with set_direct_mv of libavcodec/mpeg4video.c and the table updates of
// libavcodec/mpegvideo.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.MpegEncode;

internal sealed partial class MpvContext
{
    public const int MaxMbBytes = 30 * 16 * 16 * 3 / 8 + 120;

    /// <summary>MBBackup.</summary>
    private sealed class MbBackup
    {
        public readonly int[] Mv = new int[16], LastMv = new int[8], LastDc = new int[3], LastIndex = new int[8];
        public int MvType, MvDir, QScale, MbSkipRun, MvBits, ITexBits, PTexBits, ICount, MiscBits, LastBits, DQuant, Esc3, BlockBase;
        public bool MbIntra, MbSkipped, InterlacedDct;
        public PutBits Pb, Pb2, TexPb;
    }

    private MbBackup _backup = new(), _best = new();
    private byte[][] _bitBuf = [[], [], [], [], [], []];
    private PutBits[] _pb = new PutBits[2], _pb2 = new PutBits[2], _tex = new PutBits[2];
    private short[] _weight = [], _orig = [];
    private int[] _qpDc = new int[6];
    private short[] _qpAc = new short[96];
    private long _dmin;
    private int _nextBlock;

    /// <summary>Allocates the buffers that every slice context has for itself.</summary>
    public void InitSliceBuffers()
    {
        _tmpBlock = new short[64];
        _rdTmp = new byte[128];
        _backup = new();
        _best = new();
        _pb = new PutBits[2];
        _pb2 = new PutBits[2];
        _tex = new PutBits[2];
        _qpDc = new int[6];
        _qpAc = new short[96];
        _bitBuf = new byte[6][];
        for (int i = 0; i < 6; i++) _bitBuf[i] = new byte[MaxMbBytes + 1500];
        if (M.Opt.NoiseShaping != 0) (_weight, _orig) = (new short[12 * 64], new short[12 * 64]);
    }

    /// <summary>ff_mpv_reallocate_putbitbuffer without a limit.</summary>
    public void EnsureSpace(int bytes = MaxMbBytes)
    {
        Grow(ref Pb, bytes);
        if (!PartitionedFrame) return;
        Grow(ref Pb2, bytes);
        Grow(ref TexPb, bytes);
    }

    private static void Grow(ref PutBits pb, int bytes)
    {
        if (pb.Buf is null || pb.BytesLeft >= bytes) return;
        long size = Math.Max((long)pb.Buf.Length * 2, pb.Pos + (long)bytes * 2);
        if (size > int.MaxValue / 8) throw SharpFFException.InvalidArgument("encoded frame too large");
        var b = new byte[size];
        pb.Rebase(b, 0, b.Length);
    }

    // ---------------------------------------------------------------- transform and quantisation of a macroblock

    private static ReadOnlySpan<byte> EliminationTab => [3, 2, 2, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1];

    /// <summary>dct_single_coeff_elimination.</summary>
    private void EliminateSingle(int n, int threshold)
    {
        int score = 0, run = 0, last = BlockLastIndex[n], skipDc = 1;
        var block = Block(n);
        var scan = M.IntraScan.Perm;
        if (threshold < 0)
        {
            skipDc = 0;
            threshold = -threshold;
        }
        if (last <= skipDc - 1) return;
        for (int i = 0; i <= last; i++)
        {
            int level = Math.Abs((int)block[scan[i]]);
            if (level == 1)
            {
                if (skipDc != 0 && i == 0) continue;
                score += run < 24 ? EliminationTab[run] : 0;
                run = 0;
            }
            else if (level > 1) return;
            else run++;
        }
        if (score >= threshold) return;
        for (int i = skipDc; i <= last; i++) block[scan[i]] = 0;
        BlockLastIndex[n] = block[0] != 0 ? 0 : -1;
    }

    private void ClipCoefficients(Span<short> block, int last)
    {
        int max = M.MaxQCoeff, min = M.MinQCoeff;
        var scan = M.IntraScan.Perm;
        for (int i = MbIntra ? 1 : 0; i <= last; i++)
        {
            ref short v = ref block[scan[i]];
            if (v > max) v = (short)max;
            else if (v < min) v = (short)min;
        }
    }

    private static void VisualWeight(Span<short> weight, ReadOnlySpan<byte> p, int stride)
    {
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < 8; x++)
            {
                int sum = 0, sqr = 0, count = 0;
                for (int y2 = Math.Max(y - 1, 0); y2 < Math.Min(8, y + 2); y2++)
                    for (int x2 = Math.Max(x - 1, 0); x2 < Math.Min(8, x + 2); x2++)
                    {
                        int v = p[x2 + y2 * stride];
                        sum += v;
                        sqr += v * v;
                        count++;
                    }
                weight[x + 8 * y] = (short)(36 * ISqrt((uint)(count * sqr - sum * sum)) / count);
            }
    }

    private void QuantizeBlocks(uint skip, int first, int last)
    {
        for (int i = first; i < last; i++)
        {
            if ((skip >> i & 1) == 0)
            {
                var b = Block(i);
                BlockLastIndex[i] = DctQuantize(b, i, QScale, out bool overflow);
                if (overflow) ClipCoefficients(b, BlockLastIndex[i]);
            }
            else BlockLastIndex[i] = -1;
        }
    }

    private int ChromaBlockOffset(int pair, int rowOffset) => ChromaXShift != 0 ? pair * rowOffset : (pair >> 1) * rowOffset + (pair & 1) * 8;

    /// <summary>encode_mb_internal.</summary>
    private void EncodeMb(int motionX, int motionY)
    {
        int mbH = 16 >> ChromaYShift, mbW = 16 >> ChromaXShift, count = 4 + (8 >> (ChromaXShift + ChromaYShift));
        int mbx = MbX, mby = MbY, wrapY = Line, wrapC = UvLine, dctOffset = wrapY * 8, uvOffset = wrapC * 8;
        bool gray = M.Has(Flag.Gray);
        uint skip = SkipDct;
        if (M.AdaptiveQuant)
        {
            int lastQp = QScale, xy = Xy();
            Lambda = (uint)LambdaTable[xy];
            Lambda2 = (Lambda * Lambda + 64) >> 7;
            if ((M.MpvFlags & MpvFlag.QpRd) == 0)
            {
                DQuant = Cur.QScale[xy] - lastQp;
                if (M.Format == OutFormat.H263)
                {
                    DQuant = Math.Clamp(DQuant, -2, 2);
                    if (M.Id == CodecId.Mpeg4 && !MbIntra)
                    {
                        if (PictType == PictureType.B && ((DQuant & 1) != 0 || (MvDir & MvDirect) != 0)) DQuant = 0;
                        if (MvType == Mv8x8) DQuant = 0;
                    }
                }
            }
            SetQScale(lastQp + DQuant);
        }
        else if ((M.MpvFlags & MpvFlag.QpRd) != 0) SetQScale(QScale + DQuant);

        byte[] src = New.B, srcC = src;
        int py = New.O0 + mby * 16 * wrapY + mbx * 16, pcb = New.O1 + mby * mbH * wrapC + mbx * mbW, pcr = New.O2 + mby * mbH * wrapC + mbx * mbW;
        if ((mbx * 16 + 16 > Width || mby * 16 + 16 > Height) && M.Id != CodecId.Amv)
        {
            int cw = (Width + ChromaXShift) >> ChromaXShift, ch = (Height + ChromaYShift) >> ChromaYShift;
            // see MpvEnc.CopyLastRow
            var (from, shift) = M.InPlace && mby * 16 >= Height ? (Cur, 16) : (New, 0);
            src = from.B;
            EmulatedEdge.Copy(EmuIn, 0, wrapY, src, from.O0 + shift, wrapY, 16, 16, mbx * 16, mby * 16, Width, Height, 1);
            EmulatedEdge.Copy(EmuIn, 16 * wrapY, wrapC, src, from.O1 + shift, wrapC, mbW, mbH, mbx * mbW, mby * mbH, cw, ch, 1);
            EmulatedEdge.Copy(EmuIn, 16 * wrapY + 16, wrapC, src, from.O2 + shift, wrapC, mbW, mbH, mbx * mbW, mby * mbH, cw, ch, 1);
            src = EmuIn;
            (py, pcb, pcr) = (0, 16 * wrapY, 16 * wrapY + 16);
        }
        bool ildct = ChromaFormat != 3 && M.Has(Flag.IlDct);
        if (MbIntra)
        {
            if (ildct)
            {
                int cmp = M.Opt.IldctCmp & 0xFF;
                InterlacedDct = false;
                int prog = CompareIntra(cmp, src, py, wrapY, 8) + CompareIntra(cmp, src, py + wrapY * 8, wrapY, 8) - 400;
                if (prog > 0 && prog > CompareIntra(cmp, src, py, wrapY * 2, 8) + CompareIntra(cmp, src, py + wrapY, wrapY * 2, 8))
                {
                    InterlacedDct = true;
                    dctOffset = wrapY;
                    uvOffset = wrapC;
                    wrapY <<= 1;
                    if (ChromaFormat == 2) wrapC <<= 1;
                }
            }
            if ((skip & 3) != 3) MpegEncode.MeCmp.GetPixels16x8(Blocks.AsSpan(BlockBase, 128), src, py, wrapY);
            if ((skip & 12) != 12) MpegEncode.MeCmp.GetPixels16x8(Blocks.AsSpan(BlockBase + 128, 128), src, py + dctOffset, wrapY);
            if (gray) skip |= 0xFF0;
            else
                for (int i = 4; i < count; i += 2)
                {
                    if ((skip >> i & 1) != 0) continue;
                    int o = ChromaBlockOffset((i - 4) / 2, uvOffset);
                    MpegEncode.MeCmp.GetPixels(Block(i), src, pcb + o, wrapC);
                    MpegEncode.MeCmp.GetPixels(Block(i + 1), src, pcr + o, wrapC);
                }
        }
        else
        {
            Predict();
            byte[] d = DestB;
            int d0 = Dest0, d1 = Dest1, d2 = Dest2;
            if (ildct)
            {
                int cmp = M.Opt.IldctCmp & 0xFF;
                InterlacedDct = false;
                int prog = Compare(cmp, 0, d, d0, src, py, wrapY, 8) + Compare(cmp, 0, d, d0 + wrapY * 8, src, py + wrapY * 8, wrapY, 8) - 400;
                if (M.Opt.IldctCmp == Cmp.Vsse) prog -= 400;
                if (prog > 0 && prog > Compare(cmp, 0, d, d0, src, py, wrapY * 2, 8) + Compare(cmp, 0, d, d0 + wrapY, src, py + wrapY, wrapY * 2, 8))
                {
                    InterlacedDct = true;
                    dctOffset = wrapY;
                    uvOffset = wrapC;
                    wrapY <<= 1;
                    if (ChromaFormat == 2) wrapC <<= 1;
                }
            }
            var (s0, s1) = MpegEncode.MeCmp.Diff16x8(Blocks.AsSpan(BlockBase, 128), src, py, d, d0, wrapY);
            var (s2, s3) = MpegEncode.MeCmp.Diff16x8(Blocks.AsSpan(BlockBase + 128, 128), src, py + dctOffset, d, d0 + dctOffset, wrapY);
            int s4 = 0, s5 = 0, s6 = 0, s7 = 0;
            bool checkSkip = McMbVar[MbStride * mby + mbx] < 2 * QScale * QScale;
            if (gray) skip |= 0xFF0;
            if (!gray || checkSkip)
            {
                // without chroma the differences are not used, but the bits of the lower blocks are
                s4 = MpegEncode.MeCmp.DiffSad8(Block(4), src, pcb, d, d1, wrapC);
                s5 = MpegEncode.MeCmp.DiffSad8(Block(5), src, pcr, d, d2, wrapC);
                if (ChromaYShift == 0)
                {
                    s6 = MpegEncode.MeCmp.DiffSad8(Block(6), src, pcb + uvOffset, d, d1 + uvOffset, wrapC);
                    s7 = MpegEncode.MeCmp.DiffSad8(Block(7), src, pcr + uvOffset, d, d2 + uvOffset, wrapC);
                }
            }
            if (checkSkip)
            {
                int limit = 20 * QScale;
                if (s0 < limit) skip |= 1;
                if (s1 < limit) skip |= 2;
                if (s2 < limit) skip |= 4;
                if (s3 < limit) skip |= 8;
                if (s4 < limit) skip |= 16;
                if (s5 < limit) skip |= 32;
                if (ChromaYShift == 0)
                {
                    if (s6 < limit) skip |= 64;
                    if (s7 < limit) skip |= 128;
                }
            }
        }
        bool shaping = M.Opt.NoiseShaping != 0;
        if (shaping)
        {
            for (int i = 0; i < count; i++)
            {
                if ((skip >> i & 1) != 0) continue;
                if (i < 4) VisualWeight(_weight.AsSpan(i * 64, 64), src.AsSpan(py + (i & 1) * 8 + (i >> 1) * dctOffset), wrapY);
                else VisualWeight(_weight.AsSpan(i * 64, 64), src.AsSpan(((i & 1) != 0 ? pcr : pcb) + ChromaBlockOffset((i - 4) / 2, uvOffset)), wrapC);
            }
            Blocks.AsSpan(BlockBase, count * 64).CopyTo(_orig);
        }
        if (M.IsMjpeg && ChromaYShift == 0)
        {
            int bottom = (int)(SkipDct & 1), chroma = count / 2 - 2;
            BlockLastIndex.AsSpan(0, count).Fill(-1);
            QuantizeBlocks(skip, bottom * 2, bottom * 2 + 2);
            QuantizeBlocks(skip, 4 + bottom * chroma, 4 + bottom * chroma + chroma);
        }
        else QuantizeBlocks(skip, 0, count);
        if (shaping)
            for (int i = 0; i < count; i++)
                if ((skip >> i & 1) == 0)
                    BlockLastIndex[i] = QuantizeRefine(Block(i), _weight.AsSpan(i * 64, 64), _orig.AsSpan(i * 64, 64), i, QScale);
        if (!MbIntra)
        {
            if (M.Opt.LumaElim != 0)
                for (int i = 0; i < 4; i++) EliminateSingle(i, M.Opt.LumaElim);
            if (M.Opt.ChromaElim != 0)
                for (int i = 4; i < count; i++) EliminateSingle(i, M.Opt.ChromaElim);
        }
        if ((M.MpvFlags & MpvFlag.CbpRd) != 0)
            for (int i = 0; i < count; i++)
                if (BlockLastIndex[i] == -1) CodedScore[i] = int.MaxValue / 256;
        if (gray && MbIntra)
        {
            int dc = M.H263Aic ? 1024 : (1024 + CDcScale / 2) / CDcScale;
            for (int i = 4; i < count; i++)
            {
                Block(i).Clear();
                BlockLastIndex[i] = 0;
                Block(i)[0] = (short)dc;
            }
        }
        if (M.AlternateScan && M.QuantKind != 1)
            for (int i = 0; i < count; i++)
            {
                if (BlockLastIndex[i] <= 0) continue;
                var b = Block(i);
                int j = 63;
                while (j > 0 && b[M.IntraScan.Perm[j]] == 0) j--;
                BlockLastIndex[i] = j;
            }
        M.EncodeMacroblock(this, motionX, motionY);
    }

    // ---------------------------------------------------------------- reconstruction

    private void PutDct(int i, int dest, int stride, int qscale)
    {
        if ((SkipDct >> i & 1) != 0) return;
        var b = Block(i);
        UnquantIntra(b, i, qscale);
        IdctPut(b, DestB.AsSpan(dest), stride);
    }

    private void AddDct(int i, int dest, int stride, int qscale)
    {
        if (BlockLastIndex[i] < 0) return;
        var b = Block(i);
        UnquantInter(b, i, qscale);
        IdctAdd(b, DestB.AsSpan(dest), stride);
    }

    /// <summary>mpv_reconstruct_mb.</summary>
    private void Reconstruct()
    {
        if ((1 << (int)PictType & M.ReconstructionMask) == 0) return;
        int il = InterlacedDct ? 1 : 0, ls = Line << il, off = il != 0 ? Line : Line * 8, d0 = Dest0, d1 = Dest1, d2 = Dest2, q = QScale, cq = ChromaQScale;
        if (!MbIntra)
        {
            AddDct(0, d0, ls, q);
            AddDct(1, d0 + 8, ls, q);
            AddDct(2, d0 + off, ls, q);
            AddDct(3, d0 + off + 8, ls, q);
            if (ChromaYShift != 0)
            {
                AddDct(4, d1, UvLine, cq);
                AddDct(5, d2, UvLine, cq);
                return;
            }
            ls >>= 1;
            off >>= 1;
            AddDct(4, d1, ls, cq);
            AddDct(5, d2, ls, cq);
            AddDct(6, d1 + off, ls, cq);
            AddDct(7, d2 + off, ls, cq);
            return;
        }
        PutDct(0, d0, ls, q);
        PutDct(1, d0 + 8, ls, q);
        PutDct(2, d0 + off, ls, q);
        PutDct(3, d0 + off + 8, ls, q);
        if (ChromaYShift != 0)
        {
            PutDct(4, d1, UvLine, cq);
            PutDct(5, d2, UvLine, cq);
            return;
        }
        int uls = UvLine << il, uoff = il != 0 ? UvLine : UvLine * 8;
        for (int i = 0; i < 4 >> ChromaXShift; i++)
        {
            int o = ChromaBlockOffset(i, uoff);
            PutDct(4 + 2 * i, d1 + o, uls, cq);
            PutDct(5 + 2 * i, d2 + o, uls, cq);
        }
    }

    // ---------------------------------------------------------------- macroblock decision

    private void BackupContext(MbBackup d)
    {
        LastMv.AsSpan().CopyTo(d.LastMv);
        LastDc.AsSpan().CopyTo(d.LastDc);
        (d.MbSkipRun, d.MvBits, d.ITexBits, d.PTexBits, d.ICount, d.MiscBits) = (MbSkipRun, MvBits, ITexBits, PTexBits, ICount, MiscBits);
        d.LastBits = 0;
        d.MbSkipped = false;
        (d.QScale, d.DQuant, d.Esc3) = (QScale, DQuant, Esc3LevelLength);
    }

    private void ResetContext(MbBackup s)
    {
        s.LastMv.AsSpan().CopyTo(LastMv);
        s.LastDc.AsSpan().CopyTo(LastDc);
        (MbSkipRun, MvBits, ITexBits, PTexBits, ICount, MiscBits) = (s.MbSkipRun, s.MvBits, s.ITexBits, s.PTexBits, s.ICount, s.MiscBits);
        LastBits = 0;
        MbSkipped = false;
        (QScale, DQuant, Esc3LevelLength) = (s.QScale, s.DQuant, s.Esc3);
    }

    private void SaveContext(MbBackup d)
    {
        Mv.AsSpan().CopyTo(d.Mv);
        LastMv.AsSpan().CopyTo(d.LastMv);
        LastDc.AsSpan().CopyTo(d.LastDc);
        (d.MbSkipRun, d.MvBits, d.ITexBits, d.PTexBits, d.ICount, d.MiscBits) = (MbSkipRun, MvBits, ITexBits, PTexBits, ICount, MiscBits);
        (d.MbIntra, d.MbSkipped, d.MvType, d.MvDir) = (MbIntra, MbSkipped, MvType, MvDir);
        d.Pb = Pb;
        if (M.DataPartitioning) (d.Pb2, d.TexPb) = (Pb2, TexPb);
        d.BlockBase = BlockBase;
        BlockLastIndex.AsSpan(0, 8).CopyTo(d.LastIndex);
        (d.InterlacedDct, d.QScale, d.Esc3) = (InterlacedDct, QScale, Esc3LevelLength);
    }

    private void StoreContext(MbBackup s)
    {
        s.Mv.AsSpan().CopyTo(Mv);
        s.LastMv.AsSpan().CopyTo(LastMv);
        s.LastDc.AsSpan().CopyTo(LastDc);
        (MbSkipRun, MvBits, ITexBits, PTexBits, ICount, MiscBits) = (s.MbSkipRun, s.MvBits, s.ITexBits, s.PTexBits, s.ICount, s.MiscBits);
        (MbIntra, MbSkipped, MvType, MvDir) = (s.MbIntra, s.MbSkipped, s.MvType, s.MvDir);
        Pb = s.Pb;
        if (M.DataPartitioning) (Pb2, TexPb) = (s.Pb2, s.TexPb);
        BlockBase = s.BlockBase;
        s.LastIndex.AsSpan().CopyTo(BlockLastIndex);
        (InterlacedDct, QScale, Esc3LevelLength) = (s.InterlacedDct, s.QScale, s.Esc3);
    }

    /// <summary>encode_mb_hq.</summary>
    private void EncodeMbHq(int motionX, int motionY)
    {
        ResetContext(_backup);
        int nb = _nextBlock;
        BlockBase = nb * 12 * 64;
        Pb = _pb[nb];
        if (M.DataPartitioning) (Pb2, TexPb) = (_pb2[nb], _tex[nb]);
        var (b, d0, d1, d2) = (DestB, Dest0, Dest1, Dest2);
        if (nb != 0) (DestB, Dest0, Dest1, Dest2) = (RdScratch, 0, 16 * Line, 16 * Line + 8);
        EncodeMb(motionX, motionY);
        long score = Pb.Count;
        if (M.DataPartitioning) score += Pb2.Count + TexPb.Count;
        if (M.Opt.Mbd == 2)
        {
            Reconstruct();
            score = score * Lambda2 + ((long)SseMb() << 7);
        }
        (DestB, Dest0, Dest1, Dest2) = (b, d0, d1, d2);
        if (score < _dmin)
        {
            _dmin = score;
            _nextBlock ^= 1;
            SaveContext(_best);
        }
    }

    private static int Sse(byte[] a, int ao, byte[] b, int bo, int w, int h, int stride)
    {
        if (w == 16 && h == 16) return MpegEncode.MeCmp.Sse16(a, ao, b, bo, stride, 16);
        if (w == 16 && h == 8) return MpegEncode.MeCmp.Sse8(a, ao, b, bo, stride, 8) + MpegEncode.MeCmp.Sse8(a, ao + 8, b, bo + 8, stride, 8);
        if (w == 8 && h == 8) return MpegEncode.MeCmp.Sse8(a, ao, b, bo, stride, 8);
        return MpegEncode.MeCmp.SseSmall(a, ao, b, bo, w, h, stride);
    }

    private int SseMb()
    {
        int w = Math.Min(16, Width - MbX * 16), h = Math.Min(16, Height - MbY * 16), cmw = 16 >> ChromaXShift, cmh = 16 >> ChromaYShift;
        int y = New.O0 + MbX * 16 + MbY * Line * 16, c = MbX * cmw + MbY * UvLine * cmh;
        byte[] n = New.B;
        if (w == 16 && h == 16)
        {
            int f = M.Opt.MbCmp == Cmp.Nsse ? Cmp.Nsse : Cmp.Sse;
            return Compare(f, 0, n, y, DestB, Dest0, Line, 16) + Compare(f, 1, n, New.O1 + c, DestB, Dest1, UvLine, cmh) + Compare(f, 1, n, New.O2 + c, DestB, Dest2, UvLine, cmh);
        }
        int cw = (w + ChromaXShift) >> ChromaXShift, ch = (h + ChromaYShift) >> ChromaYShift;
        return Sse(n, y, DestB, Dest0, w, h, Line) + Sse(n, New.O1 + c, DestB, Dest1, cw, ch, UvLine) + Sse(n, New.O2 + c, DestB, Dest2, cw, ch, UvLine);
    }

    // ---------------------------------------------------------------- threads

    /// <summary>pre_estimate_motion_thread.</summary>
    public void PreEstimateMotionThread()
    {
        PrePass = true;
        DiaSize = M.Opt.PreDiaSize;
        FirstSliceLine = true;
        for (MbY = EndMbY - 1; MbY >= StartMbY; MbY--)
        {
            for (MbX = MbWidth - 1; MbX >= 0; MbX--) PreEstimatePFrame();
            FirstSliceLine = false;
        }
        PrePass = false;
    }

    /// <summary>estimate_motion_thread.</summary>
    public void EstimateMotionThread()
    {
        DiaSize = M.Opt.DiaSize;
        FirstSliceLine = true;
        for (MbY = StartMbY; MbY < EndMbY; MbY++)
        {
            MbX = 0;
            InitBlockIndex();
            for (MbX = 0; MbX < MbWidth; MbX++)
            {
                for (int i = 0; i < 4; i++) BlockIndex[i] += 2;
                if (PictType == PictureType.B) EstimateBFrame();
                else EstimatePFrame();
            }
            FirstSliceLine = false;
        }
    }

    /// <summary>mb_var_thread.</summary>
    public void MbVarThread()
    {
        for (int y = StartMbY; y < EndMbY; y++)
            for (int x = 0; x < MbWidth; x++)
            {
                int o = New.O0 + y * 16 * Line + x * 16, sum = MpegEncode.MeCmp.PixSum(New.B, o, Line);
                int varc = (int)((uint)(MpegEncode.MeCmp.PixNorm(New.B, o, Line) - (int)((uint)sum * (uint)sum >> 8) + 500 + 128) >> 8);
                MbVar[MbStride * y + x] = (ushort)varc;
                MbMean[MbStride * y + x] = (byte)((sum + 128) >> 8);
                MbVarSumTemp += varc;
            }
    }

    /// <summary>get_bits_diff.</summary>
    public int BitsDiff()
    {
        int bits = Pb.Count, last = LastBits;
        LastBits = bits;
        return bits - last;
    }

    private void WriteSliceEnd(int lastMbY)
    {
        M.EndSlice(this, lastMbY);
        Pb.Flush();
        if (M.Has(Flag.Pass1) && !PartitionedFrame) MiscBits += BitsDiff();
    }

    private void UpdateMbInfo()
    {
        if (M.MbInfo == 0) return;
        if (Pb.Bytes - PrevMbInfo >= M.MbInfo)
        {
            MbInfoSize += 12;
            PrevMbInfo = LastMbInfo;
        }
        LastMbInfo = Pb.Bytes;
        if (MbInfoSize == 0) MbInfoSize += 12;
        if (MbInfoData!.Length < MbInfoSize) Array.Resize(ref MbInfoData, MbInfoSize * 2);
        var p = MbInfoData.AsSpan(MbInfoSize - 12, 12);
        PredMotion(0, 0, out int px, out int py);
        BinaryPrimitives.WriteInt32LittleEndian(p, Pb.Count);
        p[4] = (byte)QScale;
        p[5] = (byte)(MbY / M.GobIndex);
        BinaryPrimitives.WriteUInt16LittleEndian(p[6..], (ushort)(MbX + MbWidth * (MbY % M.GobIndex)));
        p[8] = (byte)px;
        p[9] = (byte)py;
        p[10] = p[11] = 0;
    }

    private void SetMv(int dir, Vec v) => (Mv[dir * 8], Mv[dir * 8 + 1]) = (v.X, v.Y);

    private void SetFieldMv(int dir)
    {
        int xy = Xy();
        for (int i = 0; i < 2; i++)
        {
            int j;
            Vec v;
            if (PictType == PictureType.B)
            {
                j = BFieldSelect[dir * 2 + i][xy];
                v = BFieldMvTable[dir * 4 + i * 2 + j][MvO + xy];
            }
            else
            {
                j = PFieldSelect[i][xy];
                v = PFieldMvTable[i * 2 + j][MvO + xy];
            }
            FieldSelect[dir * 2 + i] = j;
            Mv[dir * 8 + i * 2] = v.X;
            Mv[dir * 8 + i * 2 + 1] = v.Y;
        }
    }

    /// <summary>Sets up the vectors for a macroblock type; returns the motion vector passed to encode_mb.</summary>
    private (int X, int Y) SetupType(int type)
    {
        int xy = Xy();
        MvType = Mv16x16;
        // no candidate, which happens with intra_penalty: undefined in C (av_unreachable); keep the mode of the macroblock before
        if (type == 0) return (0, 0);
        MbIntra = false;
        switch (type)
        {
            case Cand.Intra:
                MvDir = 0;
                MbIntra = true;
                Mv[0] = Mv[1] = 0;
                return (0, 0);
            case Cand.Skipped:
                MvDir = DirForward;
                Mv[0] = Mv[1] = 0;
                return (0, 0);
            case Cand.Inter:
                MvDir = DirForward;
                SetMv(0, PMvTable[MvO + xy]);
                return (Mv[0], Mv[1]);
            case Cand.Forward:
                MvDir = DirForward;
                SetMv(0, BForwMvTable[MvO + xy]);
                return (Mv[0], Mv[1]);
            case Cand.Backward:
                MvDir = DirBackward;
                SetMv(1, BBackMvTable[MvO + xy]);
                return (Mv[8], Mv[9]);
            case Cand.Bidir:
                MvDir = DirForward | DirBackward;
                SetMv(0, BBidirForwMvTable[MvO + xy]);
                SetMv(1, BBidirBackMvTable[MvO + xy]);
                return (0, 0);
            case Cand.Inter4V:
                MvDir = DirForward;
                MvType = Mv8x8;
                for (int i = 0; i < 4; i++)
                {
                    var v = Cur.MotionVal[BlockIndex[i]];
                    Mv[2 * i] = v.X;
                    Mv[2 * i + 1] = v.Y;
                }
                return (0, 0);
            case Cand.InterI or Cand.ForwardI:
                MvDir = DirForward;
                MvType = MvField;
                SetFieldMv(0);
                return (0, 0);
            case Cand.BackwardI:
                MvDir = DirBackward;
                MvType = MvField;
                SetFieldMv(1);
                return (0, 0);
            case Cand.BidirI:
                MvDir = DirForward | DirBackward;
                MvType = MvField;
                SetFieldMv(0);
                SetFieldMv(1);
                return (0, 0);
            case Cand.Direct:
            {
                MvDir = DirForward | DirBackward | MvDirect;
                var v = BDirectMvTable[MvO + xy];
                SetDirectMv(v.X, v.Y);
                return (v.X, v.Y);
            }
            default: // Direct0
                MvDir = DirForward | DirBackward | MvDirect;
                SetDirectMv(0, 0);
                return (0, 0);
        }
    }

    private void SetOneDirectMv(int mx, int my, int i)
    {
        var p = Next!.MotionVal[BlockIndex[i]];
        int pp = (ushort)PpTime, pb = (ushort)PbTime;
        Mv[2 * i] = p.X * pb / pp + mx;
        Mv[8 + 2 * i] = mx != 0 ? Mv[2 * i] - p.X : p.X * (pb - pp) / pp;
        Mv[2 * i + 1] = p.Y * pb / pp + my;
        Mv[8 + 2 * i + 1] = my != 0 ? Mv[2 * i + 1] - p.Y : p.Y * (pb - pp) / pp;
    }

    /// <summary>ff_mpeg4_set_direct_mv.</summary>
    private void SetDirectMv(int mx, int my)
    {
        int xy = Xy();
        uint co = Next!.MbType[xy];
        if ((co & Mb8x8) != 0)
        {
            MvType = Mv8x8;
            for (int i = 0; i < 4; i++) SetOneDirectMv(mx, my, i);
        }
        else if ((co & MbInterlaced) != 0)
        {
            MvType = MvField;
            for (int i = 0; i < 2; i++)
            {
                int fs = Next.FieldRef[xy * 2 + i];
                FieldSelect[i] = fs;
                FieldSelect[2 + i] = i;
                // the encoder of C never sets pp_field_time and pb_field_time: both distances are fs - i, and 0 is a division by zero
                if (fs == i) throw SharpFFException.NotSupported("direct prediction from the field of the same parity");
                var p = PFieldMvTable[i * 2][MvO + xy];
                Mv[2 * i] = p.X + mx;
                Mv[2 * i + 1] = p.Y + my;
                Mv[8 + 2 * i] = mx;
                Mv[8 + 2 * i + 1] = my;
            }
        }
        else
        {
            SetOneDirectMv(mx, my, 0);
            for (int i = 1; i < 4; i++)
            {
                Mv[2 * i] = Mv[0];
                Mv[2 * i + 1] = Mv[1];
                Mv[8 + 2 * i] = Mv[8];
                Mv[8 + 2 * i + 1] = Mv[9];
            }
            MvType = M.QuarterSample ? Mv8x8 : Mv16x16;
        }
    }

    /// <summary>ff_clean_intra_table_entries.</summary>
    private void CleanIntraTableEntries()
    {
        int xy = BlockIndex[0], wrap = B8Stride, u = BlockIndex[4], v = BlockIndex[5];
        DcVal[xy] = DcVal[xy + 1] = DcVal[xy + wrap] = DcVal[xy + wrap + 1] = 1024;
        DcVal[u] = DcVal[v] = 1024;
        AcVal.AsSpan((xy + 1) * 16, 16).Clear();
        AcVal.AsSpan((xy + wrap) * 16, 32).Clear();
        AcVal.AsSpan(u * 16, 16).Clear();
        AcVal.AsSpan(v * 16, 16).Clear();
    }

    private static ReadOnlySpan<int> CandidateOrder => [
        Cand.Inter, Cand.InterI, Cand.Skipped, Cand.Inter4V, Cand.Forward, Cand.Backward, Cand.Bidir, Cand.ForwardI, Cand.BackwardI, Cand.BidirI, Cand.Intra];
    private static ReadOnlySpan<sbyte> DQuantTab => [-1, 1, -2, 2];

    private void EncodeBest(int type, int xy)
    {
        _nextBlock = 0;
        _dmin = long.MaxValue;
        BackupContext(_backup);
        _backup.Pb = Pb;
        if (M.DataPartitioning) (_backup.Pb2, _backup.TexPb) = (Pb2, TexPb);
        foreach (int t in CandidateOrder)
        {
            if ((type & t) == 0) continue;
            var (mx, my) = SetupType(t);
            EncodeMbHq(mx, my);
            if (t == Cand.Intra) MbIntraTable[xy] = 1;
        }
        if ((M.MpvFlags & MpvFlag.QpRd) != 0 && _dmin < long.MaxValue && _best.MvType == Mv16x16) QpRd();
        if ((type & Cand.Direct) != 0)
        {
            _backup.DQuant = 0;
            var (mx, my) = SetupType(Cand.Direct);
            EncodeMbHq(mx, my);
        }
        if ((type & Cand.Direct0) != 0)
        {
            _backup.DQuant = 0;
            SetupType(Cand.Direct0);
            EncodeMbHq(0, 0);
        }
        if (!_best.MbIntra && (M.MpvFlags & MpvFlag.SkipRd) != 0)
        {
            int count = 4 + (8 >> (ChromaXShift + ChromaYShift));
            bool coded = false;
            for (int i = 0; i < count; i++) coded |= _best.LastIndex[i] >= 0;
            if (coded)
            {
                _best.Mv.AsSpan().CopyTo(Mv);
                int mx, my;
                if ((_best.MvDir & MvDirect) != 0)
                {
                    mx = my = 0;
                    SetDirectMv(0, 0);
                }
                else if ((_best.MvDir & DirBackward) != 0) (mx, my) = (Mv[8], Mv[9]);
                else (mx, my) = (Mv[0], Mv[1]);
                (MvDir, MvType, MbIntra) = (_best.MvDir, _best.MvType, false);
                _backup.DQuant = 0;
                SkipDct = ~0u;
                EncodeMbHq(mx, my);
                SkipDct = 0;
            }
        }
        StoreContext(_best);
        int w = _nextBlock ^ 1, bits = Pb.Count;
        Pb.Flush();
        _backup.Pb.Copy(_bitBuf[w], 0, bits);
        Pb = _backup.Pb;
        if (M.DataPartitioning)
        {
            bits = Pb2.Count;
            Pb2.Flush();
            _backup.Pb2.Copy(_bitBuf[2 + w], 0, bits);
            Pb2 = _backup.Pb2;
            bits = TexPb.Count;
            TexPb.Flush();
            _backup.TexPb.Copy(_bitBuf[4 + w], 0, bits);
            TexPb = _backup.TexPb;
        }
        LastBits = Pb.Count;
        if (M.Format == OutFormat.H263 && PictType != PictureType.B) H263UpdateMb();
        if (_nextBlock == 0)
        {
            int h = 16 >> ChromaYShift;
            for (int y = 0; y < 16; y++) RdScratch.AsSpan(y * Line, 16).CopyTo(DestB.AsSpan(Dest0 + y * Line));
            for (int y = 0; y < h; y++)
            {
                RdScratch.AsSpan(16 * Line + y * UvLine, 8).CopyTo(DestB.AsSpan(Dest1 + y * UvLine));
                RdScratch.AsSpan(16 * Line + 8 + y * UvLine, 8).CopyTo(DestB.AsSpan(Dest2 + y * UvLine));
            }
        }
        if (M.Opt.Mbd == 1) Reconstruct();
    }

    private void QpRd()
    {
        int lastQp = _backup.QScale, qmax = M.QScaleType ? M.VbvQScaleMax() : M.QScaleMax(), mvdir = (_best.MvDir & DirBackward) != 0 ? 8 : 0;
        bool store = MbIntra && M.HasDcVal;
        (MvDir, MvType, MbIntra) = (_best.MvDir, Mv16x16, _best.MbIntra);
        (Mv[0], Mv[1], Mv[8], Mv[9]) = (_best.Mv[0], _best.Mv[1], _best.Mv[8], _best.Mv[9]);
        for (int i = PictType == PictureType.B ? 2 : 0; i < 4; i++)
        {
            int dq = DQuantTab[i], qp = lastQp + dq;
            if (qp < M.Opt.QMin || qp > qmax) continue;
            _backup.DQuant = dq;
            if (store)
                for (int k = 0; k < 6; k++)
                {
                    _qpDc[k] = DcVal[BlockIndex[k]];
                    AcVal.AsSpan(BlockIndex[k] * 16, 16).CopyTo(_qpAc.AsSpan(k * 16));
                }
            EncodeMbHq(Mv[mvdir], Mv[mvdir + 1]);
            if (_best.QScale != qp && store)
                for (int k = 0; k < 6; k++)
                {
                    DcVal[BlockIndex[k]] = (short)_qpDc[k];
                    _qpAc.AsSpan(k * 16, 16).CopyTo(AcVal.AsSpan(BlockIndex[k] * 16));
                }
        }
    }

    /// <summary>The packet header part of encode_thread.</summary>
    private void Resync(int mbX, int mbY)
    {
        int size = Pb.BytesUp - (PtrLastGob - Pb.Start);
        bool start = M.RtpPayload != 0 && size >= M.RtpPayload && mbY + mbX > 0;
        if (StartMbY == mbY && mbY > 0 && mbX == 0) start = true;
        if (!M.IsGobStart(this, start, mbX, mbY)) return;
        if (StartMbY != mbY || mbX != 0)
        {
            WriteSliceEnd(mbY - (mbX == 0 ? 1 : 0));
            if (PartitionedFrame) M.InitPartitions(this);
        }
        size = Pb.Pos - PtrLastGob;
        if (M.Opt.ErrorRate != 0 && ResyncMbX + ResyncMbY > 0)
        {
            int r = Pb.Bytes + PictureNumber + 16 + MbX + MbY, d = 100 / M.Opt.ErrorRate;
            if (d == 0) throw SharpFFException.InvalidArgument("error_rate above 100"); // C divides by zero
            if (r % d == 0)
            {
                size = 0;
                Pb.Pos = PtrLastGob;
            }
        }
        M.WriteResyncHeader(this, mbY);
        if (M.Has(Flag.Pass1))
        {
            int bits = Pb.Count;
            MiscBits += bits - LastBits;
            LastBits = bits;
        }
        PtrLastGob += size;
        FirstSliceLine = true;
        ResyncMbX = mbX;
        ResyncMbY = mbY;
    }

    /// <summary>encode_thread.</summary>
    public void EncodeThread()
    {
        int passes = M.IsMjpeg && ChromaYShift == 0 ? 2 : 1;
        bool gray = M.Has(Flag.Gray), psnr = M.Has(Flag.Psnr), psnrPerPass = passes == 2 && !gray;
        for (int i = 0; i < 2; i++)
        {
            _pb[i] = new(_bitBuf[i], 0, _bitBuf[i].Length);
            _pb2[i] = new(_bitBuf[2 + i], 0, _bitBuf[2 + i].Length);
            _tex[i] = new(_bitBuf[4 + i], 0, _bitBuf[4 + i].Length);
        }
        LastBits = Pb.Count;
        MvBits = MiscBits = ITexBits = PTexBits = ICount = 0;
        for (int i = 0; i < 3; i++)
        {
            LastDc[i] = 128 << M.IntraDcPrecision;
            EncodingError[i] = 0;
        }
        if (M.Id == CodecId.Amv) (LastDc[0], LastDc[1], LastDc[2]) = (128 * 8 / 13, 128 * 8 / 14, 128 * 8 / 14);
        else if (PartitionedFrame) M.InitPartitions(this);
        MbSkipRun = 0;
        LastMv.AsSpan().Clear();
        LastMvDir = 0;
        ResyncMbX = ResyncMbY = 0;
        FirstSliceLine = true;
        PtrLastGob = Pb.Start;
        for (int order = StartMbY * passes; order < EndMbY * passes; order++)
        {
            int pass = order % passes, mbY = M.MapRow(this, order, passes);
            bool hasBottom = passes == 2 && 16 * mbY + 8 < Height;
            if (pass != 0 && !hasBottom) break;
            SkipDct = passes == 1 ? 0u : ChromaFormat == 2 ? pass != 0 ? 0x033u : 0x0ccu : pass != 0 ? 0x0f3u : 0xf0cu;
            MbX = 0;
            MbY = mbY;
            SetQScale(QScale);
            InitBlockIndex();
            for (int mbX = 0; mbX < MbWidth; mbX++)
            {
                EnsureSpace();
                MbX = mbX;
                MbY = mbY;
                UpdateBlockIndex();
                if (M.Id == CodecId.H261) M.ReorderMbIndex(this);
                int xy = Xy(), type = MbType[xy];
                if (M.RtpMode && pass == 0) Resync(mbX, mbY);
                if (ResyncMbX == MbX && ResyncMbY + 1 == MbY) FirstSliceLine = false;
                MbSkipped = false;
                DQuant = 0;
                UpdateMbInfo();
                if ((type & (type - 1)) != 0 || (M.MpvFlags & MpvFlag.QpRd) != 0) EncodeBest(type, xy);
                else
                {
                    var (mx, my) = SetupType(type);
                    if (MbIntra && type != 0) MbIntraTable[xy] = 1;
                    EncodeMb(mx, my);
                    LastMvDir = MvDir;
                    if (M.Format == OutFormat.H263 && PictType != PictureType.B) H263UpdateMb();
                    Reconstruct();
                }
                Cur.QScale[xy] = (sbyte)QScale;
                if (MbIntra) PMvTable[MvO + xy] = default;
                else if (H263Pred != 0 || M.H263Aic)
                {
                    if (MbIntraTable[xy] != 0) CleanIntraTableEntries();
                    MbIntraTable[xy] = 0;
                }
                if (psnr && (psnrPerPass || pass != 0 || !hasBottom)) AddError(psnrPerPass, pass);
                if (M.LoopFilter && M.Format == OutFormat.H263) H263LoopFilter();
            }
        }
        M.EndThread(this);
        WriteSliceEnd(MbY);
    }

    private void AddError(bool perPass, int pass)
    {
        int line = perPass ? pass * 8 : 0, w = Math.Min(16, Width - 16 * MbX), h = Math.Min(perPass ? 8 : 16, Height - 16 * MbY - line);
        int y = (16 * MbY + line) * Line, c = ((16 >> ChromaYShift) * MbY + line) * UvLine;
        EncodingError[0] += Sse(New.B, New.O0 + MbX * 16 + y, DestB, Dest0 + line * Line, w, h, Line);
        int cw = (w + ChromaXShift) >> ChromaXShift, ch = (h + ChromaYShift) >> ChromaYShift, x = MbX * (16 >> ChromaXShift);
        EncodingError[1] += Sse(New.B, New.O1 + x + c, DestB, Dest1 + line * UvLine, cw, ch, UvLine);
        EncodingError[2] += Sse(New.B, New.O2 + x + c, DestB, Dest2 + line * UvLine, cw, ch, UvLine);
    }

    public void MergeAfterMe(MpvContext s)
    {
        SceneChangeScore += s.SceneChangeScore;
        McMbVarSumTemp += s.McMbVarSumTemp;
        MbVarSumTemp += s.MbVarSumTemp;
    }

    public void MergeAfterEncode(MpvContext s)
    {
        for (int i = 0; i < 2; i++)
        {
            DctCount[i] += s.DctCount[i];
            s.DctCount[i] = 0;
        }
        MvBits += s.MvBits;
        ITexBits += s.ITexBits;
        PTexBits += s.PTexBits;
        ICount += s.ICount;
        MiscBits += s.MiscBits;
        for (int i = 0; i < 3; i++) EncodingError[i] += s.EncodingError[i];
        if (DctErrorSum != null)
            for (int i = 0; i < 128; i++)
            {
                DctErrorSum[i] += s.DctErrorSum![i];
                s.DctErrorSum[i] = 0;
            }
        int bits = s.Pb.Count;
        EnsureSpace(bits / 8 + 64);
        Pb.Copy(s.Pb.Buf, s.Pb.Start, bits);
        Pb.Flush();
    }
}
