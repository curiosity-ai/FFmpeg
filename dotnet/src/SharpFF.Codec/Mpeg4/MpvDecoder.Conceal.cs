// Port of libavcodec/error_resilience.c and mpeg_er.c for H.263 type codecs (LGPL-2.1-or-later).
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.Mpeg4;

internal abstract partial class MpvDecoder
{
    private const int EcGuessMvs = 1, EcDeblock = 2, EcFavorInter = 256;
    private const int MvFrozen = 8, MvChanged = 4, MvUnchanged = 2, MvListed = 1;

    private readonly int _errorConcealment;
    protected byte[] MbSkipTable = [], ErrorStatus = [];
    private long _errorCount;
    protected bool ErrorOccurred;
    /// <summary>Not supported by the concealment.</summary>
    /// <summary>Macroblock rows that DcVal has room for, if more than MbHeight.</summary>
    protected int DcRows;
    protected bool FieldPicture;
    protected bool Damaged => _errorConcealment != 0 && _errorCount != 0;
    private int[] _guessColor = [], _guessDist = [], _blockList = [], _nextBlockList = [];
    private byte[] _fixed = [];

    private void InitConcealment()
    {
        MbSkipTable = new byte[MbStride * MbHeight + 2];
        ErrorStatus = new byte[MbStride * MbHeight + 2];
        _guessColor = _guessDist = _blockList = _nextBlockList = [];
        _fixed = [];
    }

    /// <summary>ff_er_frame_start.</summary>
    protected void ConcealmentFrameStart()
    {
        if (_errorConcealment == 0) return;
        ErrorStatus.AsSpan(0, MbStride * MbHeight).Fill(MbError | VpStart | MbEnd);
        _errorCount = 3L * MbNum;
        ErrorOccurred = false;
    }

    /// <summary>ff_er_add_slice.</summary>
    protected void AddSlice(int startX, int startY, int endX, int endY, int status)
    {
        int start = Math.Clamp(startX + startY * MbWidth, 0, MbNum - 1), end = Math.Clamp(endX + endY * MbWidth, 0, MbNum);
        int startXy = _index2Xy[start], endXy = _index2Xy[end];
        if (start > end || startXy > endXy || _errorConcealment == 0) return;
        int mask = ~VpStart;
        if ((status & (AcError | AcEnd)) != 0) mask &= ~(AcError | AcEnd);
        if ((status & (DcError | DcEnd)) != 0) mask &= ~(DcError | DcEnd);
        if ((status & (MvError | MvEnd)) != 0) mask &= ~(MvError | MvEnd);
        _errorCount += (System.Numerics.BitOperations.PopCount((uint)~mask) - 1) / 2 * (start - end - 1);
        if ((status & MbError) != 0)
        {
            ErrorOccurred = true;
            _errorCount = int.MaxValue;
        }
        byte[] table = ErrorStatus;
        if (mask == ~0x7F) table.AsSpan(startXy, endXy - startXy).Clear();
        else for (int i = startXy; i < endXy; i++) table[i] &= (byte)mask;
        if (end == MbNum) _errorCount = int.MaxValue;
        else table[endXy] = (byte)(table[endXy] & mask | status);
        table[startXy] |= VpStart;
        if (startXy > 0 && start > 0 && !FieldPicture && _skipTop * MbWidth < start && (table[_index2Xy[start - 1]] & ~VpStart) != MbEnd)
        {
            ErrorOccurred = true;
            _errorCount = int.MaxValue;
        }
    }

    private bool NeedsConcealment => _errorConcealment != 0 && _errorCount != 0;

    /// <summary>ff_er_frame_end.</summary>
    protected void ConcealmentFrameEnd()
    {
        if (!NeedsConcealment || _errorCount == 3L * MbWidth * (_skipTop + _skipBottom)) return;
        var cur = CurPic!;
        byte[] status = ErrorStatus;
        int num = MbNum;
        int[] xyOf = _index2Xy;

        cur.F.HasDecodeErrors = true;
        // overlapping slices
        for (int type = 1; type <= 3; type++)
        {
            bool endOk = false;
            for (int i = num - 1; i >= 0; i--)
            {
                ref byte s = ref status[xyOf[i]];
                int error = s;
                if ((error & 9 << type) != 0) endOk = true;
                if (!endOk) s |= (byte)(1 << type);
                if ((error & VpStart) != 0) endOk = false;
            }
        }
        // slices with partitions of different length
        if (PartitionedFrame)
        {
            bool endOk = false;
            for (int i = num - 1; i >= 0; i--)
            {
                ref byte s = ref status[xyOf[i]];
                int error = s;
                if ((error & AcEnd) != 0) endOk = false;
                if ((error & (MvEnd | DcEnd | AcError)) != 0) endOk = true;
                if (!endOk) s |= AcError;
                if ((error & VpStart) != 0) endOk = false;
            }
        }
        // handle missing slices
        if (Explode)
        {
            bool endOk = true;
            const int unset = VpStart | MbError | MbEnd;
            for (int i = num - 2; i >= MbWidth + 100; i--)
            {
                ref byte s = ref status[xyOf[i]];
                if ((s & VpStart) != 0) endOk = true;
                if (status[xyOf[i + 1]] == unset && s != unset && (s & MbEnd) != 0) endOk = false;
                if (!endOk) s |= MbError;
            }
        }
        // mark errors backwards
        int distance = 9999999;
        for (int type = 1; type <= 3; type++)
        {
            int threshold = PartitionedFrame ? 100 : 50;
            for (int i = num - 1; i >= 0; i--)
            {
                int xy = xyOf[i], error = status[xy];
                if (MbSkipTable[xy] == 0) distance++;
                if ((error & 1 << type) != 0) distance = 0;
                if (distance < threshold) status[xy] |= (byte)(1 << type);
                if ((error & VpStart) != 0) distance = 9999999;
            }
        }
        // mark errors forwards
        int running = 0;
        for (int i = 0; i < num; i++)
        {
            ref byte s = ref status[xyOf[i]];
            if ((s & VpStart) != 0) running = s & MbError;
            else
            {
                running |= s & MbError;
                s |= (byte)running;
            }
        }
        int dcErrors = 0, acErrors = 0, mvErrors = 0;
        for (int i = 0; i < num; i++)
        {
            ref byte s = ref status[xyOf[i]];
            if (!PartitionedFrame && (s & MbError) != 0) s |= MbError;
            if ((s & DcError) != 0) dcErrors++;
            if ((s & AcError) != 0) acErrors++;
            if ((s & MvError) != 0) mvErrors++;
        }
        if (Log.IsEnabled(LogLevel.Verbose)) Log.Verbose($"concealing {dcErrors} DC, {acErrors} AC, {mvErrors} MV errors in {cur.Type} frame");

        // set the unknown macroblock types to the most likely one
        int guess = IntraMoreLikely() ? MbIntra : Mb16x16 | MbForward;
        int[] mbType = cur.MbType;
        bool haveLast = LastPic is not null, haveNext = NextPic is not null;
        for (int i = 0; i < num; i++)
        {
            int xy = xyOf[i];
            if ((status[xy] & (DcError | MvError)) == (DcError | MvError)) mbType[xy] = guess;
            if (!haveLast && !haveNext && (mbType[xy] & IntraMask) == 0) mbType[xy] = MbIntra;
        }

        // inter blocks with damaged AC
        int dir = haveLast ? 0 : 1;
        for (int y = 0; y < MbHeight; y++)
            for (int x = 0; x < MbWidth; x++)
            {
                int xy = y * MbStride + x, m = x * 2 + y * 2 * B8Stride + MvOff;
                if ((mbType[xy] & IntraMask) != 0 || (status[xy] & (MvError | AcError)) != AcError) continue;
                bool split = (mbType[xy] & Mb8x8) != 0;
                for (int j = 0; j < (split ? 4 : 1); j++) SetMv(j, cur.MotionVal[dir][m + (j & 1) + (j >> 1) * B8Stride]);
                ConcealInter(x, y, haveLast ? DirForward : DirBackward, split ? Mv8x8 : Mv16x16);
            }

        // guess vectors
        if (cur.Type == PictureType.B)
        {
            int mvDir = (haveLast ? DirForward : 0) | (haveNext ? DirBackward : 0);
            for (int y = 0; y < MbHeight; y++)
                for (int x = 0; x < MbWidth; x++)
                {
                    int xy = y * MbStride + x;
                    if ((mbType[xy] & IntraMask) != 0 || (status[xy] & (MvError | AcError)) != (MvError | AcError)) continue;
                    if (PpTime != 0)
                    {
                        int v = NextPic!.MotionVal[0][x * 2 + y * 2 * B8Stride + MvOff];
                        Mv[0] = X(v) * PbTime / PpTime;
                        Mv[1] = Y(v) * PbTime / PpTime;
                        Mv[8] = X(v) * (PbTime - PpTime) / PpTime;
                        Mv[9] = Y(v) * (PbTime - PpTime) / PpTime;
                    }
                    else Mv[0] = Mv[1] = Mv[8] = Mv[9] = 0;
                    ConcealInter(x, y, mvDir, Mv16x16);
                }
        }
        else GuessMv(cur);

        ConcealIntra(cur);
        if ((_errorConcealment & EcDeblock) != 0)
        {
            Deblock(cur, cur.B0, cur.O0, MbWidth * 2, MbHeight * 2, LineSize, 1);
            Deblock(cur, cur.B1, cur.O1, MbWidth, MbHeight, UvLineSize, 0);
            Deblock(cur, cur.B2, cur.O2, MbWidth, MbHeight, UvLineSize, 0);
        }
        for (int i = 0; i < num; i++)
        {
            int xy = xyOf[i];
            if (cur.Type != PictureType.B && (status[xy] & MbError) != 0) MbSkipTable[xy] = 0;
            MbIntraTable[xy] = 1;
        }
    }

    private void SetMv(int j, int v) => (Mv[j * 2], Mv[j * 2 + 1]) = (X(v), Y(v));

    /// <summary>mpeg_er_decode_mb.</summary>
    private void ConcealInter(int x, int y, int mvDir, int mvType)
    {
        (MvDir, MvType, MbIntraFlag, MbSkipped, MbX, MbY, McSel) = (mvDir, mvType, false, false, x, y, false);
        BlockLastIndex.AsSpan().Fill(-1);
        var p = CurPic!;
        Dest0 = p.O0 + y * 16 * LineSize + x * 16;
        Dest1 = p.O1 + y * 8 * UvLineSize + x * 8;
        Dest2 = p.O2 + y * 8 * UvLineSize + x * 8;
        Reconstruct();
    }

    private bool IntraMoreLikely()
    {
        if (LastPic is null) return true;
        if ((_errorConcealment & EcFavorInter) != 0) return false;
        int undamaged = 0;
        for (int i = 0; i < MbNum; i++)
            if ((ErrorStatus[_index2Xy[i]] & (DcError | MvError)) != (DcError | MvError)) undamaged++;
        if (undamaged < 5) return false;
        int skip = Math.Max(undamaged / 50, 1), likely = 0, j = 0, line = LineSize;
        var cur = CurPic!;
        for (int y = 0; y < MbHeight - 1; y++)
            for (int x = 0; x < MbWidth; x++)
            {
                int xy = x + y * MbStride;
                if ((ErrorStatus[xy] & (DcError | MvError)) == (DcError | MvError) || ++j % skip != 0) continue;
                if (cur.Type == PictureType.I)
                {
                    int pos = x * 16 + y * 16 * line;
                    var last = LastPic.B0.AsSpan(LastPic.O0 + pos);
                    likely += Sad16(last, cur.B0.AsSpan(cur.O0 + pos), line) - Sad16(last, last[(line * 16)..], line);
                }
                else likely += (cur.MbType[xy] & IntraMask) != 0 ? 1 : -1;
            }
        return likely > 0;
    }

    private static int Sad16(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int stride)
    {
        int sum = 0;
        for (int y = 0; y < 16; y++)
            for (int x = 0; x < 16; x++) sum += Math.Abs(a[y * stride + x] - b[y * stride + x]);
        return sum;
    }

    /// <summary>guess_mv.</summary>
    private void GuessMv(Picture cur)
    {
        int w = MbWidth, h = MbHeight, stride = MbStride, b8 = B8Stride;
        if (_fixed.Length == 0) (_fixed, _blockList, _nextBlockList) = (new byte[stride * h + 2], new int[stride * h], new int[stride * h]);
        byte[] fix = _fixed;
        int[] list = _blockList, next = _nextBlockList, mv = cur.MotionVal[0], type = cur.MbType;
        sbyte[] refIndex = cur.RefIndex;
        int available = 0, count = 0;
        for (int i = 0; i < MbNum; i++)
        {
            int xy = _index2Xy[i];
            bool frozen = (type[xy] & IntraMask) != 0 || (ErrorStatus[xy] & MvError) == 0;
            fix[xy] = frozen ? (byte)MvFrozen : (byte)0;
            if (frozen) available++;
            else if (LastPic is not null)
            {
                int m = (xy % stride + xy / stride * b8) * 2 + MvOff;
                mv[m] = LastPic.MotionVal[0][m];
                refIndex[4 * xy] = LastPic.RefIndex[4 * xy];
            }
        }

        if ((_errorConcealment & EcGuessMvs) == 0 || available <= Math.Max(w, h) / 2)
        {
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int xy = x + y * stride;
                    if ((type[xy] & IntraMask) != 0 || (ErrorStatus[xy] & MvError) == 0) continue;
                    Mv[0] = Mv[1] = 0;
                    ConcealInter(x, y, LastPic is not null ? DirForward : DirBackward, Mv16x16);
                }
            return;
        }

        void List(int[] l, ref int n, int xy)
        {
            if (fix[xy] != 0) return;
            fix[xy] = MvListed;
            l[n++] = xy;
        }

        void ListNeighbours(int[] l, ref int n, int xy)
        {
            int x = xy % stride, y = xy / stride;
            if (x > 0) List(l, ref n, xy - 1);
            if (y > 0) List(l, ref n, xy - stride);
            if (x + 1 < w) List(l, ref n, xy + 1);
            if (y + 1 < h) List(l, ref n, xy + stride);
        }

        for (int i = 0; i < MbNum; i++)
            if (fix[_index2Xy[i]] == MvFrozen) ListNeighbours(list, ref count, _index2Xy[i]);

        Span<int> px = stackalloc int[8], py = stackalloc int[8], pr = stackalloc int[8];
        byte[] luma = cur.B0;
        while (true)
        {
            bool noneLeft = true;
            int changed = 1;
            for (int pass = 0; (changed != 0 || pass < 2) && pass < 10; pass++)
            {
                changed = 0;
                for (int bi = 0; bi < count; bi++)
                {
                    int xy = list[bi], x = xy % stride, y = xy / stride;
                    if (((x ^ y ^ pass) & 1) != 0) continue;
                    int fl = x > 0 ? fix[xy - 1] : 0, fr = x + 1 < w ? fix[xy + 1] : 0, ft = y > 0 ? fix[xy - stride] : 0, fb = y + 1 < h ? fix[xy + stride] : 0;
                    if (((fl | fr | ft | fb) & MvChanged) == 0 && pass > 1) continue;
                    noneLeft = false;
                    int n = 0, m = (x + y * b8) * 2 + MvOff;
                    if (fl > 1) (px[n], py[n], pr[n++]) = (X(mv[m - 2]), Y(mv[m - 2]), refIndex[4 * (xy - 1)]);
                    if (fr > 1) (px[n], py[n], pr[n++]) = (X(mv[m + 2]), Y(mv[m + 2]), refIndex[4 * (xy + 1)]);
                    if (ft > 1) (px[n], py[n], pr[n++]) = (X(mv[m - 2 * b8]), Y(mv[m - 2 * b8]), refIndex[4 * (xy - stride)]);
                    if (fb > 1) (px[n], py[n], pr[n++]) = (X(mv[m + 2 * b8]), Y(mv[m + 2 * b8]), refIndex[4 * (xy + stride)]);
                    if (n == 0) continue;
                    if (n > 1 && !pr[..n].ContainsAnyExcept(pr[0]))
                    {
                        // mean and median
                        int j = n, sx = 0, sy = 0, minX = n >= 3 ? 99999 : 0, minY = minX, maxX = -minX, maxY = -minX;
                        for (int k = 0; k < n; k++)
                        {
                            sx += px[k];
                            sy += py[k];
                            (minX, maxX) = (Math.Min(minX, px[k]), Math.Max(maxX, px[k]));
                            (minY, maxY) = (Math.Min(minY, py[k]), Math.Max(maxY, py[k]));
                        }
                        // the reference index of the median follows the same formula
                        int r = pr[0], minR = n >= 3 ? 99999 : 0, maxR = -minR, medR = n * r - Math.Max(maxR, r) - Math.Min(minR, r);
                        (px[n], py[n], pr[n]) = (sx / j, sy / j, r);
                        (px[n + 1], py[n + 1], pr[n + 1]) = (sx - maxX - minX, sy - maxY - minY, medR);
                        if (n == 4)
                        {
                            px[n + 1] /= 2;
                            py[n + 1] /= 2;
                            pr[n + 1] /= 2;
                        }
                        n += 2;
                    }
                    (px[n], py[n], pr[n++]) = (0, 0, 0);
                    int prevX = X(mv[m]), prevY = Y(mv[m]);
                    (px[n], py[n], pr[n++]) = (prevX, prevY, refIndex[4 * xy]);

                    int best = 0, bestScore = 256 * 256 * 256 * 64, line = LineSize, src = cur.O0 + x * 16 + y * 16 * line;
                    for (int j = 0; j < n; j++)
                    {
                        mv[m] = Pack(px[j], py[j]);
                        if (pr[j] < 0) continue;
                        (Mv[0], Mv[1]) = (px[j], py[j]);
                        ConcealInter(x, y, DirForward, Mv16x16);
                        int score = 0;
                        if (fl > 1) for (int k = 0; k < 16; k++) score += Math.Abs(luma[src + k * line - 1] - luma[src + k * line]);
                        if (fr > 1) for (int k = 0; k < 16; k++) score += Math.Abs(luma[src + k * line + 15] - luma[src + k * line + 16]);
                        if (ft > 1) for (int k = 0; k < 16; k++) score += Math.Abs(luma[src + k - line] - luma[src + k]);
                        if (fb > 1) for (int k = 0; k < 16; k++) score += Math.Abs(luma[src + k + line * 15] - luma[src + k + line * 16]);
                        if (score <= bestScore) (bestScore, best) = (score, j);
                    }
                    (Mv[0], Mv[1]) = (px[best], py[best]);
                    mv[m] = mv[m + 1] = mv[m + b8] = mv[m + b8 + 1] = Pack(Mv[0], Mv[1]);
                    ConcealInter(x, y, DirForward, Mv16x16);
                    if (Mv[0] != prevX || Mv[1] != prevY)
                    {
                        fix[xy] = MvChanged;
                        changed++;
                    }
                    else fix[xy] = MvUnchanged;
                }
            }
            if (noneLeft) return;
            int nextCount = 0;
            for (int bi = 0; bi < count; bi++)
            {
                int xy = list[bi];
                if ((fix[xy] & (MvChanged | MvUnchanged | MvFrozen)) == 0) continue;
                fix[xy] = MvFrozen;
                ListNeighbours(next, ref nextCount, xy);
            }
            (list, next, count) = (next, list, nextCount);
        }
    }

    /// <summary>Replaces damaged intra macroblocks by flat blocks interpolated from the surrounding DC values.</summary>
    private void ConcealIntra(Picture cur)
    {
        int w = MbWidth, h = MbHeight, rows = Math.Max(h, DcRows), d0 = ValOff, d1 = d0 + B8Stride * 2 * rows + MbStride, d2 = d1 + MbStride * (rows + 1), line = LineSize, uv = UvLineSize;
        short[] dc = DcVal;
        int[] type = cur.MbType;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                if ((type[x + y * MbStride] & IntraMask) != 0 && PartitionedFrame) continue;
                for (int n = 0; n < 4; n++)
                {
                    int bx = x * 2 + (n & 1), by = y * 2 + (n >> 1);
                    dc[d0 + bx + by * B8Stride] = Sum(cur.B0, cur.O0 + bx * 8 + by * 8 * line, line);
                }
                dc[d1 + x + y * MbStride] = Sum(cur.B1, cur.O1 + x * 8 + y * 8 * uv, uv);
                dc[d2 + x + y * MbStride] = Sum(cur.B2, cur.O2 + x * 8 + y * 8 * uv, uv);
            }
        GuessDc(type, d0, w * 2, h * 2, B8Stride, 1);
        GuessDc(type, d1, w, h, MbStride, 0);
        GuessDc(type, d2, w, h, MbStride, 0);
        Filter181(dc.AsSpan(d0), w * 2, h * 2, B8Stride);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int xy = y * MbStride + x;
                if ((type[xy] & InterMask) != 0 || (ErrorStatus[xy] & AcError) == 0) continue;
                for (int n = 0; n < 4; n++)
                {
                    int bx = x * 2 + (n & 1), by = y * 2 + (n >> 1);
                    Flat(cur.B0, cur.O0 + bx * 8 + by * 8 * line, line, dc[d0 + bx + by * B8Stride]);
                }
                Flat(cur.B1, cur.O1 + x * 8 + y * 8 * uv, uv, dc[d1 + xy]);
                Flat(cur.B2, cur.O2 + x * 8 + y * 8 * uv, uv, dc[d2 + xy]);
            }

        static void Flat(byte[] buf, int pos, int stride, int dc) => IdctDsp.FillBlock(buf.AsSpan(pos), stride, 8, 8, (byte)(Math.Clamp(dc, 0, 2040) / 8));

        static short Sum(byte[] buf, int pos, int stride)
        {
            int sum = 0;
            for (int y = 0; y < 8; y++)
                foreach (byte v in buf.AsSpan(pos + y * stride, 8)) sum += v;
            return (short)((sum + 4) >> 3);
        }
    }

    /// <summary>guess_dc: distance weighted average of the nearest undamaged blocks in the four directions.</summary>
    private void GuessDc(int[] type, int offset, int w, int h, int stride, int luma)
    {
        if (_guessColor.Length < w * h * 4) (_guessColor, _guessDist) = (new int[w * h * 4], new int[w * h * 4]);
        int[] color = _guessColor, dist = _guessDist;
        short[] dc = DcVal;

        void Scan(int x, int y, int dx, int dy, int n, int slot)
        {
            int c = 1024, last = -1;
            for (int i = 0; i < n; i++, x += dx, y += dy)
            {
                int p = (x + y * w) * 4 + slot, xy = (x >> luma) + (y >> luma) * MbStride;
                if ((type[xy] & IntraMask) == 0 || (ErrorStatus[xy] & DcError) == 0) (c, last) = (dc[offset + x + y * stride], i);
                color[p] = c;
                dist[p] = last >= 0 ? i - last : 9999;
            }
        }

        for (int y = 0; y < h; y++)
        {
            Scan(0, y, 1, 0, w, 1);
            Scan(w - 1, y, -1, 0, w, 0);
        }
        for (int x = 0; x < w; x++)
        {
            Scan(x, 0, 0, 1, h, 3);
            Scan(x, h - 1, 0, -1, h, 2);
        }
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int xy = (x >> luma) + (y >> luma) * MbStride, p = (x + y * w) * 4;
                if ((type[xy] & InterMask) != 0 || (ErrorStatus[xy] & DcError) == 0) continue;
                long sum = 0, weights = 0;
                for (int j = 0; j < 4; j++)
                {
                    long weight = 256 * 256 * 256 * 16L / Math.Max(dist[p + j], 1);
                    sum += weight * color[p + j];
                    weights += weight;
                }
                dc[offset + x + y * stride] = (short)((sum + weights / 2) / weights);
            }
    }

    private static void Filter181(Span<short> d, int w, int h, int stride)
    {
        static int F(int prev, int cur, int next) =>
            (Math.Clamp(-prev + cur * 8 - next, int.MinValue / 10923, int.MaxValue / 10923 - 32768) * 10923 + 32768) >> 16;
        for (int y = 1; y < h - 1; y++)
        {
            int prev = d[y * stride];
            for (int x = 1; x < w - 1; x++)
            {
                int p = x + y * stride, v = F(prev, d[p], d[p + 1]);
                prev = d[p];
                d[p] = (short)v;
            }
        }
        for (int x = 1; x < w - 1; x++)
        {
            int prev = d[x];
            for (int y = 1; y < h - 1; y++)
            {
                int p = x + y * stride, v = F(prev, d[p], d[p + stride]);
                prev = d[p];
                d[p] = (short)v;
            }
        }
    }

    /// <summary>h_block_filter and v_block_filter; w and h in 8x8 blocks.</summary>
    private void Deblock(Picture cur, byte[] buf, int offset, int w, int h, int stride, int luma)
    {
        int[] type = cur.MbType, mv = cur.MotionVal[0];
        int mvStep = 2 >> luma;
        for (int pass = 0; pass < 2; pass++)
        {
            int nx = pass == 0 ? 1 : 0, ny = pass, step = pass == 0 ? 1 : stride, along = pass == 0 ? stride : 1;
            for (int y = 0; y < h - ny; y++)
                for (int x = 0; x < w - nx; x++)
                {
                    int a = (x >> luma) + (y >> luma) * MbStride, b = ((x + nx) >> luma) + ((y + ny) >> luma) * MbStride;
                    bool first = (ErrorStatus[a] & MbError) != 0, second = (ErrorStatus[b] & MbError) != 0;
                    if (!first && !second) continue;
                    if (((type[a] | type[b]) & IntraMask) == 0)
                    {
                        int m0 = mv[(x + y * B8Stride) * mvStep + MvOff], m1 = mv[(x + nx + (y + ny) * B8Stride) * mvStep + MvOff];
                        if (Math.Abs(X(m0) - X(m1)) + Math.Abs(Y(m0) + Y(m1)) < 2) continue;
                    }
                    var s = buf.AsSpan(offset + x * 8 + y * 8 * stride);
                    for (int i = 0; i < 8; i++) FilterEdge(s[(i * along)..], step, first, second);
                }
        }
    }

    private static void FilterEdge(Span<byte> p, int s, bool first, bool second)
    {
        int a = p[7 * s] - p[6 * s], b = p[8 * s] - p[7 * s], c = p[9 * s] - p[8 * s];
        int d = Math.Max(Math.Abs(b) - ((Math.Abs(a) + Math.Abs(c) + 1) >> 1), 0);
        if (d == 0) return;
        if (b < 0) d = -d;
        if (!(first && second)) d = d * 16 / 9;
        for (int i = 0; i < 4; i++)
        {
            int delta = (d * (7 - 2 * i)) >> 4;
            if (first) p[(7 - i) * s] = MathUtil.ClipUInt8(p[(7 - i) * s] + delta);
            if (second) p[(8 + i) * s] = MathUtil.ClipUInt8(p[(8 + i) * s] - delta);
        }
    }
}
