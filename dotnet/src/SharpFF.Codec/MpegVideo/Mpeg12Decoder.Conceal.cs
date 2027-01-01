// Port of libavcodec/error_resilience.c and mpeg_er.c for MPEG-1/2 (LGPL-2.1-or-later).
// MPEG-1/2 pictures carry no motion vector tables (unless exported), so all guessed vectors are zero, as in the C code.
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.MpegVideo;

internal sealed partial class Mpeg12Decoder
{
    private const int VpStart = 1, AcError = 2, DcError = 4, MvError = 8, MbError = AcError | DcError | MvError, MbEnd = 16 | 32 | 64;
    private const MbType InterMask = MbType.Mv16x16 | MbType.Mv16x8;

    private readonly int _concealment;
    private byte[] _mbSkipTable = [], _errorStatus = [];
    private long _errorCount;
    private short[][] _dcVal = [];
    private int[] _guessColor = [], _guessDist = [];

    private int MbNum => _mbWidth * _mbHeight;
    private int Index2Xy(int i) => i >= MbNum ? (_mbHeight - 1) * _mbStride + _mbWidth : i / _mbWidth * _mbStride + i % _mbWidth;

    private void InitConcealment()
    {
        _mbSkipTable = new byte[_mbStride * _mbHeight + 1];
        _errorStatus = new byte[_mbStride * _mbHeight + 1];
        _dcVal = [];
        _guessColor = _guessDist = [];
    }

    /// <summary>ff_er_frame_start.</summary>
    private void ConcealmentFrameStart()
    {
        if (_concealment == 0) return;
        Array.Fill(_errorStatus, (byte)(MbError | VpStart | MbEnd));
        _errorCount = 3L * MbNum;
    }

    /// <summary>ff_er_add_slice, with all partitions either complete or damaged.</summary>
    private void AddSlice(int startX, int startY, int endX, int endY, bool ok)
    {
        if (_concealment == 0) return;
        int num = MbNum;
        int start = Math.Clamp(startX + startY * _mbWidth, 0, num - 1), end = Math.Clamp(endX + endY * _mbWidth, 0, num);
        int startXy = Index2Xy(start), endXy = Index2Xy(end);
        if (start > end || startXy > endXy) return;
        _errorCount += 3L * (start - end - 1);
        if (!ok) _errorCount = int.MaxValue;
        _errorStatus.AsSpan(startXy, endXy - startXy).Clear();
        if (end == num) _errorCount = int.MaxValue;
        else _errorStatus[endXy] = (byte)(ok ? MbEnd : MbError);
        _errorStatus[startXy] |= VpStart;
        if (startXy > 0 && !_cur!.FieldPicture && _skipTop * _mbWidth < start && (_errorStatus[Index2Xy(start - 1)] & ~VpStart) != MbEnd) _errorCount = int.MaxValue;
    }

    /// <summary>ff_er_frame_end.</summary>
    private void ConcealmentFrameEnd()
    {
        var cur = _cur!;
        if (_concealment == 0 || _errorCount == 0 || cur.FieldPicture || _errorCount == 3L * _mbWidth * (_skipTop + _skipBottom)) return;
        int num = MbNum, stride = _mbStride, w = _mbWidth, h = _mbHeight;
        byte[] status = _errorStatus;
        if (_mpeg2 && (MathUtil.Align(_codedHeight, 16) & 16) != 0 && _errorCount == 3L * w * (_skipTop + _skipBottom + 1) &&
            !status.AsSpan((h - 1) * stride, w).ContainsAnyExcept((byte)0x7F)) return; // ignoring last missing slice
        cur.F.HasDecodeErrors = true;

        // overlapping slices
        for (int type = 1; type <= 3; type++)
        {
            bool endOk = false;
            for (int i = num - 1; i >= 0; i--)
            {
                ref byte s = ref status[Index2Xy(i)];
                int error = s;
                if ((error & 9 << type) != 0) endOk = true;
                if (!endOk) s |= (byte)(1 << type);
                if ((error & VpStart) != 0) endOk = false;
            }
        }
        // handle missing slices
        if (Explode)
        {
            bool endOk = true;
            const int unset = VpStart | MbError | MbEnd;
            for (int i = num - 2; i >= w + 100; i--)
            {
                ref byte s = ref status[Index2Xy(i)];
                if ((s & VpStart) != 0) endOk = true;
                if (status[Index2Xy(i + 1)] == unset && s != unset && (s & MbEnd) != 0) endOk = false;
                if (!endOk) s |= MbError;
            }
        }
        // mark errors backwards
        int distance = 9999999;
        for (int type = 1; type <= 3; type++)
        {
            for (int i = num - 1; i >= 0; i--)
            {
                int xy = Index2Xy(i), error = status[xy];
                if (_mbSkipTable[xy] == 0) distance++;
                if ((error & 1 << type) != 0) distance = 0;
                if (distance < 50) status[xy] |= (byte)(1 << type);
                if ((error & VpStart) != 0) distance = 9999999;
            }
        }
        // mark errors forwards, and damage all partitions of a damaged macroblock
        int running = 0;
        for (int i = 0; i < num; i++)
        {
            ref byte s = ref status[Index2Xy(i)];
            if ((s & VpStart) != 0) running = s & MbError;
            else
            {
                running |= s & MbError;
                s |= (byte)running;
            }
        }
        int damaged = 0;
        for (int i = 0; i < num; i++)
        {
            ref byte s = ref status[Index2Xy(i)];
            if ((s & MbError) == 0) continue;
            s |= MbError;
            damaged++;
        }
        Log.Verbose($"concealing {damaged} DC, {damaged} AC, {damaged} MV errors in {cur.F.PictureType} frame");

        // set the unknown macroblock types to the most likely one
        bool haveLast = _last is not null, haveNext = _next is not null;
        var guess = IntraMoreLikely(num - damaged) ? MbType.Intra : MbType.Mv16x16 | MbType.Forward;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int xy = y * stride + x;
                if ((status[xy] & MbError) != 0) _mbType[xy] = guess;
                if (!haveLast && !haveNext && (_mbType[xy] & MbType.Intra) == 0) _mbType[xy] = MbType.Intra;
            }

        // damaged inter macroblocks: copy (or average) with zero vectors
        bool b = cur.F.PictureType == PictureType.B;
        var dir = b ? (haveLast ? MbType.Forward : 0) | (haveNext ? MbType.Backward : 0) : haveLast ? MbType.Forward : MbType.Backward;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int xy = y * stride + x;
                if ((_mbType[xy] & MbType.Intra) == 0 && (status[xy] & MvError) != 0) ConcealInter(x, y, dir);
            }

        ConcealIntra(cur);
        if ((_concealment & 2) != 0)
        {
            Deblock(cur.B0, cur.O0, w * 2, h * 2, _lineSize, 1);
            Deblock(cur.B1, cur.O1, w, h, _uvLineSize, 0);
            Deblock(cur.B2, cur.O2, w, h, _uvLineSize, 0);
        }
        if (!b)
            for (int i = 0; i < num; i++)
            {
                int xy = Index2Xy(i);
                if ((status[xy] & MbError) != 0) _mbSkipTable[xy] = 0;
            }
    }

    /// <summary>mpeg_er_decode_mb with a zero vector.</summary>
    private void ConcealInter(int x, int y, MbType dir)
    {
        (_mvDir, _mvType, _mbIntra, _mbSkipped, _mbX, _mbY) = (dir, MvType.Mv16x16, false, false, x, y);
        _codedBlocks = 0;
        _mv.AsSpan().Clear();
        InitDest();
        Reconstruct();
    }

    /// <summary>is_intra_more_likely.</summary>
    private bool IntraMoreLikely(int undamaged)
    {
        if (_last is null) return true;
        if ((_concealment & 256) != 0) return false; // FF_EC_FAVOR_INTER
        if (undamaged < 5) return false;
        int skip = Math.Max(undamaged / 50, 1), likely = 0, j = 0, line = _lineSize;
        var cur = _cur!;
        for (int y = 0; y < _mbHeight - 1; y++)
            for (int x = 0; x < _mbWidth; x++)
            {
                int xy = x + y * _mbStride;
                if ((_errorStatus[xy] & MbError) != 0 || ++j % skip != 0) continue;
                if (cur.F.PictureType == PictureType.I)
                {
                    int pos = x * 16 + y * 16 * line;
                    var last = _last.B0.AsSpan(_last.O0 + pos);
                    likely += Sad16(last, cur.B0.AsSpan(cur.O0 + pos), line) - Sad16(last, last[(line * 16)..], line);
                }
                else likely += (_mbType[xy] & MbType.Intra) != 0 ? 1 : -1;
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

    /// <summary>Replaces damaged intra macroblocks by flat blocks interpolated from the surrounding DC values.</summary>
    private void ConcealIntra(Picture cur)
    {
        int w = _mbWidth, h = _mbHeight, b8 = 2 * w;
        if (_dcVal.Length == 0) _dcVal = [new short[4 * w * h], new short[w * h], new short[w * h]];
        MeasureDc(cur.B0, cur.O0, _lineSize, b8, 2 * h, _dcVal[0]);
        MeasureDc(cur.B1, cur.O1, _uvLineSize, w, h, _dcVal[1]);
        MeasureDc(cur.B2, cur.O2, _uvLineSize, w, h, _dcVal[2]);
        GuessDc(_dcVal[0], b8, 2 * h, 1);
        GuessDc(_dcVal[1], w, h, 0);
        GuessDc(_dcVal[2], w, h, 0);
        Filter181(_dcVal[0], b8, 2 * h);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int xy = y * _mbStride + x;
                if ((_mbType[xy] & InterMask) != 0 || (_errorStatus[xy] & AcError) == 0) continue;
                for (int i = 0; i < 4; i++)
                {
                    int bx = x * 2 + (i & 1), by = y * 2 + (i >> 1);
                    Flat(cur.B0, cur.O0 + bx * 8 + by * 8 * _lineSize, _lineSize, _dcVal[0][bx + by * b8]);
                }
                Flat(cur.B1, cur.O1 + x * 8 + y * 8 * _uvLineSize, _uvLineSize, _dcVal[1][x + y * w]);
                Flat(cur.B2, cur.O2 + x * 8 + y * 8 * _uvLineSize, _uvLineSize, _dcVal[2][x + y * w]);
            }

        static void Flat(byte[] buf, int pos, int stride, int dc) => IdctDsp.FillBlock(buf.AsSpan(pos), stride, 8, 8, (byte)(Math.Clamp(dc, 0, 2040) / 8));

        static void MeasureDc(byte[] buf, int offset, int stride, int bw, int bh, short[] dc)
        {
            for (int by = 0; by < bh; by++)
                for (int bx = 0; bx < bw; bx++)
                {
                    int sum = 0;
                    for (int y = 0; y < 8; y++)
                        foreach (byte v in buf.AsSpan(offset + bx * 8 + (by * 8 + y) * stride, 8)) sum += v;
                    dc[bx + by * bw] = (short)((sum + 4) >> 3);
                }
        }
    }

    /// <summary>guess_dc: distance weighted average of the nearest undamaged blocks in the four directions.</summary>
    private void GuessDc(short[] dc, int w, int h, int luma)
    {
        if (_guessColor.Length < w * h * 4) (_guessColor, _guessDist) = (new int[w * h * 4], new int[w * h * 4]);
        int[] color = _guessColor, dist = _guessDist;
        bool Usable(int x, int y)
        {
            int xy = (x >> luma) + (y >> luma) * _mbStride;
            return (_mbType[xy] & MbType.Intra) == 0 || (_errorStatus[xy] & DcError) == 0;
        }

        void Scan(int x, int y, int dx, int dy, int n, int slot)
        {
            int c = 1024, last = -1;
            for (int i = 0; i < n; i++, x += dx, y += dy)
            {
                int p = x + y * w;
                if (Usable(x, y)) (c, last) = (dc[p], i);
                color[p * 4 + slot] = c;
                dist[p * 4 + slot] = last >= 0 ? i - last : 9999;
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
                int xy = (x >> luma) + (y >> luma) * _mbStride, p = x + y * w;
                if ((_mbType[xy] & InterMask) != 0 || (_errorStatus[xy] & DcError) == 0) continue;
                long sum = 0, weights = 0;
                for (int j = 0; j < 4; j++)
                {
                    long weight = 256 * 256 * 256 * 16L / Math.Max(dist[p * 4 + j], 1);
                    sum += weight * color[p * 4 + j];
                    weights += weight;
                }
                dc[p] = (short)((sum + weights / 2) / weights);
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
        for (int pass = 0; pass < 2; pass++)
        {
            int nx = pass == 0 ? 1 : 0, ny = pass, step = pass == 0 ? 1 : stride, along = pass == 0 ? stride : 1;
            for (int y = 0; y < h - ny; y++)
                for (int x = 0; x < w - nx; x++)
                {
                    int a = (x >> luma) + (y >> luma) * _mbStride, b = ((x + nx) >> luma) + ((y + ny) >> luma) * _mbStride;
                    bool first = (_errorStatus[a] & MbError) != 0, second = (_errorStatus[b] & MbError) != 0;
                    if (!first && !second || ((_mbType[a] | _mbType[b]) & MbType.Intra) == 0) continue;
                    var s = buf.AsSpan(offset + x * 8 + y * 8 * stride);
                    for (int i = 0; i < 8; i++) FilterEdge(s[(i * along)..], step, first, second);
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
