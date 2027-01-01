// Port of libavcodec/error_resilience.c for H.264 (LGPL-2.1-or-later).
// Like the C code this works on bytes whatever the bit depth, and on the top left quarter of the chroma planes of 4:4:4.
using SharpFF.Codec.Dsp;
using SharpFF.Codec.Threading;
using SharpFF.Util;

namespace SharpFF.Codec.H264;

internal sealed class H264ErrorResilience(H264PicContext h)
{
    public const int VpStart = 1, AcError = 2, DcError = 4, MvError = 8, MbError = AcError | DcError | MvError, MbEnd = 16 | 32 | 64;
    private const byte Frozen = 8, Changed = 4, Unchanged = 2, Listed = 1;

    private byte[] _status = [], _fixed = [];
    private int[] _blockList = [], _nextBlockList = [];
    private int _nextCount;
    private int _errorCount;
    private short[][] _dcVal = [];
    private int[] _guessColor = [], _guessDist = [];

    // the picture being concealed
    private H264Picture _cur = null!;
    private H264Picture? _last, _next;
    private bool _errorOccurred;
    private int[] _mbType = [], _mv = [];
    private sbyte[] _ref = [];
    private int _w, _h, _stride, _bias, _mvStride;

    private int MbNum => h.MbWidth * h.MbHeight;
    private int Index2Xy(int i) => i >= MbNum ? (h.MbHeight - 1) * h.MbStride + h.MbWidth : i / h.MbWidth * h.MbStride + i % h.MbWidth;

    /// <summary>ff_er_frame_start.</summary>
    public void FrameStart()
    {
        if (_status.Length == 0) _status = new byte[h.MbStride * h.MbHeight + 1];
        Array.Fill(_status, (byte)(MbError | VpStart | MbEnd));
        _errorCount = 3 * MbNum;
        _errorOccurred = false;
    }

    /// <summary>ff_er_add_slice.</summary>
    public void AddSlice(int startX, int startY, int endX, int endY, int status)
    {
        int num = MbNum, w = h.MbWidth;
        int start = Math.Clamp(startX + startY * w, 0, num - 1), end = Math.Clamp(endX + endY * w, 0, num);
        int startXy = Index2Xy(start), endXy = Index2Xy(end);
        if (start > end || startXy > endXy) return;
        int mask = ~VpStart;
        for (int part = AcError; part <= MvError; part <<= 1)
        {
            if ((status & (part | part << 3)) == 0) continue;
            mask &= ~(part | part << 3);
            _errorCount += start - end - 1;
        }
        if ((status & MbError) != 0) (_errorCount, _errorOccurred) = (int.MaxValue, true);
        for (int i = startXy; i < endXy; i++) _status[i] &= (byte)mask;
        if (end == num) _errorCount = int.MaxValue;
        else _status[endXy] = (byte)(_status[endXy] & mask | status);
        _status[startXy] |= VpStart;
    }

    /// <summary>ff_er_frame_end; the references are those of the last slice, or the last short term reference if it had none.</summary>
    public void FrameEnd(H264Slice sl, H264Picture cur, int structure, in H264Ref lastRef)
    {
        ClearMissing(cur, structure);
        if (_errorOccurred) cur.F.HasDecodeErrors = true;
        if (cur.FieldPicture) return;
        if (_errorCount == 0 || h.Concealment == 0) return;
        bool useLast = lastRef.Parent is not null && sl.RefCount[0] == 0;
        if (useLast) sl.RefList[0] = lastRef;
        _cur = cur;
        cur.F.HasDecodeErrors = true;
        _last = Usable(sl.RefCount[0] != 0 || useLast ? sl.RefList[0].Parent : null);
        _next = Usable(sl.RefCount[1] != 0 ? sl.RefList[48].Parent : null);
        if (sl.WaitForReferences) sl.AwaitReferences(cur);
        Conceal(sl);
        if (useLast) sl.RefList[0] = default;
        _cur = null!;
        _last = _next = null;
    }

    /// <summary>
    /// In C missing macroblocks are left as they are in the frame buffer, unless they are concealed (never in fields): zero in a new
    /// one, anything in a recycled one. With threads it depends on timing which one is recycled, so they are zero first then.
    /// </summary>
    public void ClearMissing(H264Picture cur, int structure)
    {
        if (!h.Threaded) return;
        var planes = cur.F.Planes;
        var d = PixelFormats.Get(cur.F.PixelFormat);
        int size = d.Comp[0].Depth > 8 ? 2 : 1, bottom = structure == Pict.Bottom ? 1 : 0, field = structure == Pict.Frame ? 0 : 1;
        for (int row = bottom; row < h.MbHeight; row += 1 + field)
        {
            var slices = h.SliceTable.AsSpan(row * h.MbStride + h.MbBias, h.MbWidth);
            var status = _status.AsSpan(row * h.MbStride, h.MbWidth);
            if (!slices.Contains((ushort)0xFFFF) && (field == 0 || _errorCount == 0)) continue;
            for (int x = 0; x < h.MbWidth; x++)
            {
                if (slices[x] != 0xFFFF && (field == 0 || (status[x] & MbError) == 0)) continue;
                for (int p = 0; p < cur.F.PlaneCount; p++)
                {
                    int bytes = (16 >> (p > 0 ? d.Log2ChromaW : 0)) * size, lines = 16 >> (p > 0 ? d.Log2ChromaH : 0), stride = planes[p].Stride;
                    int o = planes[p].Offset + ((row >> field) * lines * (1 + field) + bottom) * stride + x * bytes;
                    for (int y = 0; y < lines; y++, o += stride << field) planes[p].Buffer!.Array.AsSpan(o, bytes).Clear();
                }
            }
        }
    }

    private H264Picture? Usable(H264Picture? p) =>
        p is { InUse: true, Tables: not null } && p.F.Width == _cur.F.Width && p.F.Height == _cur.F.Height && p.F.PixelFormat == _cur.F.PixelFormat ? p : null;

    private void Conceal(H264Slice sl)
    {
        (_w, _h, _stride, _bias, _mvStride) = (h.MbWidth, h.MbHeight, h.MbStride, h.MbBias, h.BStride);
        var t = _cur.Tables!;
        (_mbType, _mv, _ref) = (t.MbType, t.Mv[0], t.RefIndex[0]);
        int num = MbNum;
        MarkErrors(num);
        int damaged = 0;
        for (int i = 0; i < num; i++) if ((_status[Index2Xy(i)] & MbError) != 0) damaged++;
        Log.Verbose($"concealing {damaged} DC, {damaged} AC, {damaged} MV errors in {_cur.F.PictureType} frame");
        sl.PrepareConcealment(h);

        int guess = IntraMoreLikely(num - damaged) ? Mb.Intra4x4 : Mb.T16x16 | Mb.P0L0 | Mb.P1L0;
        for (int y = 0; y < _h; y++)
            for (int x = 0; x < _w; x++)
            {
                int xy = y * _stride + x;
                if ((_status[xy] & MbError) != 0) _mbType[xy + _bias] = guess;
                if (_last is null && _next is null && (_mbType[xy + _bias] & Mb.Intra) == 0) _mbType[xy + _bias] = Mb.Intra4x4;
            }

        if (_cur.F.PictureType == PictureType.B)
        {
            for (int y = 0; y < _h; y++)
                for (int x = 0; x < _w; x++)
                    if (NeedsMotion(x, y)) sl.ConcealMb(0, 0, x, y);
        }
        else GuessMv(sl);

        ConcealIntra();
        if ((h.Concealment & 2) == 0) return;
        var p = _cur.F.Planes;
        Deblock(p[0].Buffer!.Array, p[0].Offset, _w * 2, _h * 2, p[0].Stride, 1);
        if (p.Length < 3) return;
        Deblock(p[1].Buffer!.Array, p[1].Offset, _w, _h, p[1].Stride, 0);
        Deblock(p[2].Buffer!.Array, p[2].Offset, _w, _h, p[2].Stride, 0);
    }

    private bool NeedsMotion(int x, int y) => (_mbType[x + y * _stride + _bias] & Mb.Intra) == 0 && (_status[x + y * _stride] & MvError) != 0;

    private void MarkErrors(int num)
    {
        // overlapping slices
        for (int type = 1; type <= 3; type++)
        {
            bool endOk = false;
            for (int i = num - 1; i >= 0; i--)
            {
                ref byte s = ref _status[Index2Xy(i)];
                int error = s;
                if ((error & 9 << type) != 0) endOk = true;
                if (!endOk) s |= (byte)(1 << type);
                if ((error & VpStart) != 0) endOk = false;
            }
        }
        if (h.Explode)
        {   // handle missing slices
            bool endOk = true;
            for (int i = num - 2; i >= _w + 100; i--)
            {
                ref byte s = ref _status[Index2Xy(i)];
                int error1 = s, error2 = _status[Index2Xy(i + 1)];
                if ((error1 & VpStart) != 0) endOk = true;
                if (error2 == (VpStart | MbError | MbEnd) && error1 != (VpStart | MbError | MbEnd) && (error1 & MbEnd) != 0) endOk = false;
                if (!endOk) s |= MbError;
            }
        }
        // mark errors backwards
        int distance = 9999999;
        for (int type = 1; type <= 3; type++)
            for (int i = num - 1; i >= 0; i--)
            {
                ref byte s = ref _status[Index2Xy(i)];
                int error = s;
                distance++;
                if ((error & 1 << type) != 0) distance = 0;
                if (distance < 50) s |= (byte)(1 << type);
                if ((error & VpStart) != 0) distance = 9999999;
            }
        // mark errors forwards, and damage all partitions of a damaged macroblock
        int running = 0;
        for (int i = 0; i < num; i++)
        {
            ref byte s = ref _status[Index2Xy(i)];
            if ((s & VpStart) != 0) running = s & MbError;
            else
            {
                running |= s & MbError;
                s |= (byte)running;
            }
        }
        for (int i = 0; i < num; i++)
        {
            ref byte s = ref _status[Index2Xy(i)];
            if ((s & MbError) != 0) s |= MbError;
        }
    }

    /// <summary>is_intra_more_likely.</summary>
    private bool IntraMoreLikely(int undamaged)
    {
        if (_last is null) return true;
        if ((h.Concealment & 256) != 0) return false;
        if (undamaged < 5) return false;
        int skip = Math.Max(undamaged / 50, 1), likely = 0, j = 0;
        var cp = _cur.F.Planes[0];
        var lp = _last.F.Planes[0];
        for (int y = 0; y < _h - 1; y++)
            for (int x = 0; x < _w; x++)
            {
                int xy = x + y * _stride;
                if ((_status[xy] & MbError) != 0 || ++j % skip != 0) continue;
                if (_cur.F.PictureType == PictureType.I)
                {
                    int line = cp.Stride, pos = x * 16 + y * 16 * line;
                    var last = lp.Buffer!.Array.AsSpan(lp.Offset + pos);
                    likely += Sad16(last, cp.Buffer!.Array.AsSpan(cp.Offset + pos), line) - Sad16(last, last[(line * 16)..], line);
                }
                else likely += (_mbType[xy + _bias] & Mb.Intra) != 0 ? 1 : -1;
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

    // motion

    private void AddBlock(ref int[] list, int x, int y)
    {
        int xy = x + y * _stride;
        if (_fixed[xy] != 0) return;
        _fixed[xy] = Listed;
        list[_nextCount++] = y << 16 | x;
    }

    private void AddNeighbours(ref int[] list, int x, int y)
    {
        if (x > 0) AddBlock(ref list, x - 1, y);
        if (y > 0) AddBlock(ref list, x, y - 1);
        if (x + 1 < _w) AddBlock(ref list, x + 1, y);
        if (y + 1 < _h) AddBlock(ref list, x, y + 1);
    }

    /// <summary>guess_mv: tries the vectors of the neighbours and keeps the one that fits best along the borders.</summary>
    private void GuessMv(H264Slice sl)
    {
        if (_fixed.Length == 0)
        {
            _fixed = new byte[_stride * _h];
            _blockList = new int[_stride * _h];
            _nextBlockList = new int[_stride * _h];
        }
        int available = 0;
        for (int y = 0; y < _h; y++)
            for (int x = 0; x < _w; x++)
            {
                bool ok = !NeedsMotion(x, y);
                _fixed[x + y * _stride] = ok ? Frozen : (byte)0;
                if (ok) available++;
                else if (_last is not null)
                {
                    int m = 4 * x + 4 * y * _mvStride, r = 4 * (x + y * _stride + _bias);
                    _mv[m] = _last.Tables!.Mv[0][m];
                    _ref[r] = _last.Tables.RefIndex[0][r];
                }
            }
        if ((h.Concealment & 1) == 0 || available <= Math.Max(_w, _h) / 2)
        {
            for (int y = 0; y < _h; y++)
                for (int x = 0; x < _w; x++)
                    if (NeedsMotion(x, y)) sl.ConcealMb(0, 0, x, y);
            return;
        }
        _nextCount = 0;
        for (int y = 0; y < _h; y++)
            for (int x = 0; x < _w; x++)
                if (_fixed[x + y * _stride] == Frozen) AddNeighbours(ref _blockList, x, y);
        int count = _nextCount;
        while (true)
        {
            bool noneLeft = true;
            int changed = 1;
            for (int pass = 0; (changed != 0 || pass < 2) && pass < 10; pass++)
            {
                changed = 0;
                for (int i = 0; i < count; i++)
                {
                    int x = _blockList[i] & 0xFFFF, y = _blockList[i] >> 16;
                    if (((x ^ y ^ pass) & 1) != 0) continue;
                    int around = Fixed(x - 1, y) | Fixed(x + 1, y) | Fixed(x, y - 1) | Fixed(x, y + 1);
                    if ((around & Changed) == 0 && pass > 1) continue;
                    noneLeft = false;
                    if (GuessBlock(sl, x, y)) changed++;
                }
            }
            if (noneLeft) return;
            _nextCount = 0;
            for (int i = 0; i < count; i++)
            {
                int x = _blockList[i] & 0xFFFF, y = _blockList[i] >> 16;
                ref byte f = ref _fixed[x + y * _stride];
                if ((f & (Changed | Unchanged | Frozen)) == 0) continue;
                f = Frozen;
                AddNeighbours(ref _nextBlockList, x, y);
            }
            count = _nextCount;
            (_blockList, _nextBlockList) = (_nextBlockList, _blockList);
        }
    }

    private int Fixed(int x, int y) => (uint)x < (uint)_w && (uint)y < (uint)_h ? _fixed[x + y * _stride] : 0;

    /// <summary>True if the vector of the macroblock changed.</summary>
    private bool GuessBlock(H264Slice sl, int x, int y)
    {
        Span<int> px = stackalloc int[8], py = stackalloc int[8], pr = stackalloc int[8];
        int n = 0, m = 4 * x + 4 * y * _mvStride, r = 4 * (x + y * _stride + _bias);
        bool left = Fixed(x - 1, y) > 1, right = Fixed(x + 1, y) > 1, top = Fixed(x, y - 1) > 1, bottom = Fixed(x, y + 1) > 1;
        if (left) Add(px, py, pr, ref n, _mv[m - 4], _ref[r - 4]);
        if (right) Add(px, py, pr, ref n, _mv[m + 4], _ref[r + 4]);
        if (top) Add(px, py, pr, ref n, _mv[m - 4 * _mvStride], _ref[r - 4 * _stride]);
        if (bottom) Add(px, py, pr, ref n, _mv[m + 4 * _mvStride], _ref[r + 4 * _stride]);
        if (n == 0) return false;
        if (n > 1 && !pr[1..n].ContainsAnyExcept(pr[0]))
        {
            int sx = 0, sy = 0, maxX = 0, maxY = 0, minX = 0, minY = 0;
            if (n >= 3) (minX, minY, maxX, maxY) = (99999, 99999, -99999, -99999);
            for (int j = 0; j < n; j++)
            {
                sx += px[j];
                sy += py[j];
                (minX, maxX) = (Math.Min(minX, px[j]), Math.Max(maxX, px[j]));
                (minY, maxY) = (Math.Min(minY, py[j]), Math.Max(maxY, py[j]));
            }
            int div = n == 4 ? 2 : 1, sr = n * pr[0], maxR = n >= 3 ? pr[0] : Math.Max(0, pr[0]), minR = n >= 3 ? pr[0] : Math.Min(0, pr[0]);
            (px[n], py[n], pr[n]) = (sx / n, sy / n, pr[0]);
            (px[n + 1], py[n + 1], pr[n + 1]) = ((sx - maxX - minX) / div, (sy - maxY - minY) / div, (sr - maxR - minR) / div);
            n += 2;
        }
        (px[n], py[n], pr[n++]) = (0, 0, 0);
        int prev = _mv[m], best = 0, bestScore = 256 * 256 * 256 * 64;
        Add(px, py, pr, ref n, prev, _ref[r]);

        var plane = _cur.F.Planes[0];
        byte[] b = plane.Buffer!.Array;
        int line = plane.Stride, src = plane.Offset + x * 16 + y * 16 * line;
        for (int j = 0; j < n; j++)
        {
            int mv = Pack(px[j], py[j]);
            _mv[m] = mv;
            if (pr[j] < 0) continue;
            sl.ConcealMb(pr[j], mv, x, y);
            int score = 0;
            for (int k = 0; k < 16; k++)
            {
                if (left) score += Math.Abs(b[src + k * line - 1] - b[src + k * line]);
                if (right) score += Math.Abs(b[src + k * line + 15] - b[src + k * line + 16]);
                if (top) score += Math.Abs(b[src + k - line] - b[src + k]);
                if (bottom) score += Math.Abs(b[src + k + line * 15] - b[src + k + line * 16]);
            }
            if (score <= bestScore) (bestScore, best) = (score, j);
        }
        int v = Pack(px[best], py[best]);
        for (int j = 0; j < 4; j++) _mv.AsSpan(m + j * _mvStride, 4).Fill(v);
        sl.ConcealMb(pr[best], v, x, y);
        bool changed = px[best] != (short)prev || py[best] != prev >> 16;
        _fixed[x + y * _stride] = changed ? Changed : Unchanged;
        return changed;

        static int Pack(int x, int y) => (ushort)x | y << 16;
        static void Add(Span<int> px, Span<int> py, Span<int> pr, ref int n, int mv, int r) => (px[n], py[n], pr[n++]) = ((short)mv, mv >> 16, r);
    }

    // intra

    /// <summary>Replaces damaged intra macroblocks by flat blocks interpolated from the surrounding DC values.</summary>
    private void ConcealIntra()
    {
        int w = _w, b8 = 2 * w;
        if (_dcVal.Length == 0) _dcVal = [new short[4 * w * _h], new short[w * _h], new short[w * _h]];
        var planes = _cur.F.Planes;
        for (int p = 0; p < Math.Min(planes.Length, 3); p++)
        {
            int k = p == 0 ? 2 : 1;
            MeasureDc(planes[p], w * k, _h * k, _dcVal[p]);
            GuessDc(_dcVal[p], w * k, _h * k, k - 1);
        }
        Filter181(_dcVal[0], b8, 2 * _h);
        for (int y = 0; y < _h; y++)
            for (int x = 0; x < w; x++)
            {
                int xy = y * _stride + x;
                if ((_mbType[xy + _bias] & (Mb.T16x16 | Mb.T16x8 | Mb.T8x16 | Mb.T8x8)) != 0 || (_status[xy] & AcError) == 0) continue;
                for (int i = 0; i < 4; i++)
                {
                    int bx = x * 2 + (i & 1), by = y * 2 + (i >> 1);
                    Flat(planes[0], bx, by, _dcVal[0][bx + by * b8]);
                }
                for (int p = 1; p < Math.Min(planes.Length, 3); p++) Flat(planes[p], x, y, _dcVal[p][x + y * w]);
            }

        static void Flat(FramePlane p, int bx, int by, int dc) =>
            IdctDsp.FillBlock(p.Buffer!.Array.AsSpan(p.Offset + bx * 8 + by * 8 * p.Stride), p.Stride, 8, 8, (byte)(Math.Clamp(dc, 0, 2040) / 8));

        static void MeasureDc(FramePlane p, int bw, int bh, short[] dc)
        {
            for (int by = 0; by < bh; by++)
                for (int bx = 0; bx < bw; bx++)
                {
                    int sum = 0;
                    for (int y = 0; y < 8; y++)
                        foreach (byte v in p.Buffer!.Array.AsSpan(p.Offset + bx * 8 + (by * 8 + y) * p.Stride, 8)) sum += v;
                    dc[bx + by * bw] = (short)((sum + 4) >> 3);
                }
        }
    }

    /// <summary>guess_dc: distance weighted average of the nearest undamaged blocks in the four directions.</summary>
    private void GuessDc(short[] dc, int w, int h, int luma)
    {
        if (_guessColor.Length < w * h * 4) (_guessColor, _guessDist) = (new int[w * h * 4], new int[w * h * 4]);
        for (int y = 0; y < h; y++)
        {
            Scan(dc, w, luma, 0, y, 1, 0, w, 1);
            Scan(dc, w, luma, w - 1, y, -1, 0, w, 0);
        }
        for (int x = 0; x < w; x++)
        {
            Scan(dc, w, luma, x, 0, 0, 1, h, 3);
            Scan(dc, w, luma, x, h - 1, 0, -1, h, 2);
        }
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int xy = (x >> luma) + (y >> luma) * _stride, p = x + y * w;
                if ((_mbType[xy + _bias] & (Mb.T16x16 | Mb.T16x8 | Mb.T8x16 | Mb.T8x8)) != 0 || (_status[xy] & DcError) == 0) continue;
                long sum = 0, weights = 0;
                for (int j = 0; j < 4; j++)
                {
                    long weight = 256 * 256 * 256 * 16L / Math.Max(_guessDist[p * 4 + j], 1);
                    sum += weight * _guessColor[p * 4 + j];
                    weights += weight;
                }
                dc[p] = (short)((sum + weights / 2) / weights);
            }
    }

    private void Scan(short[] dc, int w, int luma, int x, int y, int dx, int dy, int n, int slot)
    {
        int c = 1024, last = -1;
        for (int i = 0; i < n; i++, x += dx, y += dy)
        {
            int p = x + y * w, xy = (x >> luma) + (y >> luma) * _stride;
            if ((_mbType[xy + _bias] & Mb.Intra) == 0 || (_status[xy] & DcError) == 0) (c, last) = (dc[p], i);
            _guessColor[p * 4 + slot] = c;
            _guessDist[p * 4 + slot] = last >= 0 ? i - last : 9999;
        }
    }

    private static void Filter181(short[] d, int w, int h)
    {
        static int F(int prev, int cur, int next) =>
            (Math.Clamp(-prev + cur * 8 - next, int.MinValue / 10923, int.MaxValue / 10923 - 32768) * 10923 + 32768) >> 16;
        for (int y = 1; y < h - 1; y++)
        {
            int prev = d[y * w];
            for (int x = 1; x < w - 1; x++)
            {
                int p = x + y * w, v = F(prev, d[p], d[p + 1]);
                prev = d[p];
                d[p] = (short)v;
            }
        }
        for (int x = 1; x < w - 1; x++)
        {
            int prev = d[x];
            for (int y = 1; y < h - 1; y++)
            {
                int p = x + y * w, v = F(prev, d[p], d[p + w]);
                prev = d[p];
                d[p] = (short)v;
            }
        }
    }

    /// <summary>h_block_filter and v_block_filter; w and h in 8x8 blocks.</summary>
    private void Deblock(byte[] buf, int offset, int w, int h, int stride, int luma)
    {
        int mvx = 4 >> luma, mvy = _mvStride * mvx;
        for (int pass = 0; pass < 2; pass++)
        {
            int nx = pass == 0 ? 1 : 0, ny = pass, step = pass == 0 ? 1 : stride, along = pass == 0 ? stride : 1;
            for (int y = 0; y < h - ny; y++)
                for (int x = 0; x < w - nx; x++)
                {
                    int a = (x >> luma) + (y >> luma) * _stride, b = ((x + nx) >> luma) + ((y + ny) >> luma) * _stride;
                    bool first = (_status[a] & MbError) != 0, second = (_status[b] & MbError) != 0;
                    if (!first && !second) continue;
                    if (((_mbType[a + _bias] | _mbType[b + _bias]) & Mb.Intra) == 0)
                    {
                        int m0 = _mv[mvy * y + mvx * x], m1 = _mv[mvy * (y + ny) + mvx * (x + nx)];
                        if (Math.Abs((short)m0 - (short)m1) + Math.Abs((m0 >> 16) + (m1 >> 16)) < 2) continue;
                    }
                    int o = offset + x * 8 + y * 8 * stride;
                    for (int i = 0; i < 8; i++) FilterEdge(buf.AsSpan(o + i * along), step, first, second);
                }
        }
    }

    private static void FilterEdge(Span<byte> p, int s, bool first, bool second)
    {
        static byte Clip(int v) => (byte)Math.Clamp(v, 0, 255);
        int a = p[7 * s] - p[6 * s], b = p[8 * s] - p[7 * s], c = p[9 * s] - p[8 * s];
        int d = Math.Max(Math.Abs(b) - ((Math.Abs(a) + Math.Abs(c) + 1) >> 1), 0);
        if (d == 0) return;
        if (b < 0) d = -d;
        if (!(first && second)) d = d * 16 / 9;
        for (int i = 0; i < 4; i++)
        {
            int delta = (d * (7 - 2 * i)) >> 4;
            if (first) p[(7 - i) * s] = Clip(p[(7 - i) * s] + delta);
            if (second) p[(8 + i) * s] = Clip(p[(8 + i) * s] - delta);
        }
    }
}
