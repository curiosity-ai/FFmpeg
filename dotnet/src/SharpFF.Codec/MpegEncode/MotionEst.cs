// Port of libavcodec/motion_est.c and libavcodec/motion_est_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.Mpeg4;
using SharpFF.Util;

namespace SharpFF.Codec.MpegEncode;

internal sealed partial class MpvContext
{
    public const int MaxMv = 4096, MaxDmv = 2 * MaxMv, MaxFCode = 7;
    private const int MapSize = 64, MapShift = 3, MapMvBits = 11, MapMask = MapSize - 1;
    private const int FlagQpel = 1, FlagChroma = 2, FlagDirect = 4;

    /// <summary>A plane position.</summary>
    private struct Ptr(byte[] b, int o)
    {
        public byte[] B = b;
        public int O = o;
    }

    // ---- MotionEstContext
    /// <summary>The search of a block overwrites the predictions of the blocks before it, as in C, and the score of all four includes that.</summary>
    private bool _keepScratch;
    public bool MeSkip, PrePass, UnrestrictedMv;
    private int[] _coMv = new int[8], _directMv = new int[8]; // [block * 2 + xy]
    private uint _mapGeneration;
    private int _prePenalty, _penalty, _subPenalty, _mbPenalty;
    public int MeFlags, MeSubFlags, MeMbFlags;
    public int DiaSize;
    private int _xmin, _xmax, _ymin, _ymax, _predX, _predY;
    /// <summary>[index * 3 + plane].</summary>
    private Ptr[] _src = new Ptr[12], _ref = new Ptr[12];
    private int _stride, _uvStride;
    public long McMbVarSumTemp, MbVarSumTemp;
    public int SceneChangeScore;
    /// <summary>Comparison functions as Cmp.* values; index 2 (4x4) is a special case of the methods below.</summary>
    public int PreCmp, MeCmpType, SubCmp, MbCmp;
    public bool PreCmpChroma, MeCmpChroma, SubCmpChroma, MbCmpChroma;
    /// <summary>mv_penalty[f_code], origin at MaxDmv.</summary>
    public byte[][] MvPenalty = [];
    private byte[] _mvPen = [];
    private uint[] _map = new uint[MapSize];
    private int[] _scoreMap = new int[MapSize];
    private int[] _p = new int[20];

    private void InitMotionEstBuffers(MpvContext old)
    {
        _coMv = old._coMv;
        _directMv = old._directMv;
        _src = old._src;
        _ref = old._ref;
        _map = old._map;
        _scoreMap = old._scoreMap;
        _mapGeneration = old._mapGeneration;
        _p = old._p;
        _minima = old._minima;
        _bidirMap = old._bidirMap;
        _source = old._source;
        _bidirPred = old._bidirPred;
        (_predX, _predY, MeSkip) = (old._predX, old._predY, old.MeSkip);
        (_prePenalty, _penalty, _subPenalty, _mbPenalty, _mvPen) = (old._prePenalty, old._penalty, old._subPenalty, old._mbPenalty, old._mvPen);
    }

    private bool NoRndHpel => NoRounding;

    /// <summary>The luma source macroblock (index 0), its rows without gaps.</summary>
    private byte[] _source = new byte[256];

    private void PackSource()
    {
        ref var s = ref _src[0];
        HpelDsp.Put16(_source, 16, s.B.AsSpan(s.O), _stride, 16, 0);
    }

    /// <summary>ff_me_init_pic.</summary>
    public void MeInitPic()
    {
        _stride = Line;
        _uvStride = UvLine;
        SceneChangeScore = 0;
        MbVarSumTemp = McMbVarSumTemp = 0;
    }

    private uint UpdateMapGeneration()
    {
        _mapGeneration += 1 << (MapMvBits * 2);
        if (_mapGeneration == 0)
        {
            _mapGeneration = 1 << (MapMvBits * 2);
            _map.AsSpan().Clear();
        }
        return _mapGeneration;
    }

    // ---------------------------------------------------------------- pixel operations

    /// <summary>me.hpel_put[size][dxy]; the tables follow no_rounding.</summary>
    private void HpelPut(int size, int dxy, byte[] d, int dof, byte[] s, int so, int stride, int h)
    {
        if (Snow)
        {
            SnowPut(size, (dxy & 1) << 1, dxy & 2, d, dof, s, so, stride, h);
            return;
        }
        if (size == 0)
        {
            if (NoRndHpel) HpelDsp.PutNoRnd16(d.AsSpan(dof), stride, s.AsSpan(so), stride, h, dxy);
            else HpelDsp.Put16(d.AsSpan(dof), stride, s.AsSpan(so), stride, h, dxy);
        }
        else if (size == 1)
        {
            if (NoRndHpel) PutNoRnd8(d.AsSpan(dof), stride, s.AsSpan(so), stride, h, dxy);
            else HpelDsp.Put8(d.AsSpan(dof), stride, s.AsSpan(so), stride, h, dxy);
        }
        // size 2 is zero_hpel
    }

    private static void HpelAvg(int size, int dxy, byte[] d, int dof, byte[] s, int so, int stride, int h)
    {
        if (size == 0) HpelDsp.Avg16(d.AsSpan(dof), stride, s.AsSpan(so), stride, h, dxy);
        else HpelDsp.Avg8(d.AsSpan(dof), stride, s.AsSpan(so), stride, h, dxy);
    }

    private void QpelPut(int size, int dxy, byte[] d, int dof, byte[] s, int so, int stride)
    {
        if (Snow) SnowPut(size, dxy & 3, dxy >> 2, d, dof, s, so, stride, 16 >> size);
        else if (NoRndHpel) QpelDsp.PutNoRnd(size == 0 ? 16 : 8, d.AsSpan(dof), stride, s.AsSpan(so), stride, dxy, _qpelTmp);
        else QpelDsp.Put(size == 0 ? 16 : 8, d.AsSpan(dof), stride, s.AsSpan(so), stride, dxy, _qpelTmp);
    }

    private void QpelAvg(int size, int dxy, byte[] d, int dof, byte[] s, int so, int stride) =>
        QpelDsp.Avg(size == 0 ? 16 : 8, d.AsSpan(dof), stride, s.AsSpan(so), stride, dxy, _qpelTmp);

    private void InitRef(EncPic src, EncPic? r, EncPic? r2, int x, int y, int refIndex)
    {
        int o = y * _stride + x, uv = (y * _uvStride + x) >> (Snow ? ChromaXShift : 1);
        Set(_src, 0, src);
        if (r != null) Set(_ref, 0, r);
        if (refIndex != 0) Set(_ref, refIndex * 3, r2!);

        void Set(Ptr[] t, int i, EncPic p)
        {
            t[i] = new(p.B, p.O0 + o);
            t[i + 1] = new(p.B, p.O1 + uv);
            t[i + 2] = new(p.B, p.O2 + uv);
        }
    }

    // ---------------------------------------------------------------- scores

    /// <summary>Score of the comparison function type; fn: 0 = me, 1 = sub, 2 = mb, 3 = pre (matters only for the missing 4x4 functions).</summary>
    private int CmpChroma(int type, int fn, int size, byte[] a, int ao, byte[] b, int bo, int stride, int h)
    {
        if (size < 2) return Compare(type, size, a, ao, b, bo, stride, h);
        // cmp[2]: zero_cmp for me_cmp; me_sub_cmp only when there is no 4x4 function, which only SSE has
        return fn != 0 && type == Cmp.Sse ? MeCmp.Sse4(a, ao, b, bo, stride, h) : 0;
    }

    /// <summary>cmp_direct_inline.</summary>
    private int CmpDirect(int x, int y, int subx, int suby, int refIndex, int srcIndex, int type, bool qp)
    {
        int stride = _stride, q = qp ? 1 : 0;
        int hx = subx + (x << (1 + q)), hy = suby + (y << (1 + q));
        if (!(x >= _xmin && hx <= _xmax << (q + 1) && y >= _ymin && hy <= _ymax << (q + 1))) return 256 * 256 * 256 * 32;
        ref var r0 = ref _ref[refIndex * 3];
        ref var r8 = ref _ref[(refIndex + 2) * 3];
        ref var src = ref _src[srcIndex * 3];
        byte[] t = Scratch;
        int pp = PpTime, pb = PbTime, mask = 2 * q + 1, sh = 1 + q;
        int n = MvType == Mv8x8 ? 4 : 1;
        for (int i = 0; i < n; i++)
        {
            int fx = _directMv[i * 2] + hx, fy = _directMv[i * 2 + 1] + hy, cx = _coMv[i * 2], cy = _coMv[i * 2 + 1];
            int bx = hx != 0 ? fx - cx : cx * (pb - pp) / pp + ((i & 1) << (q + 4));
            int by = hy != 0 ? fy - cy : cy * (pb - pp) / pp + ((i >> 1) << (q + 4));
            int fxy = (fx & mask) + ((fy & mask) << (q + 1)), bxy = (bx & mask) + ((by & mask) << (q + 1));
            int dst = 8 * (i & 1) + 8 * stride * (i >> 1);
            int fo = r0.O + (fx >> sh) + (fy >> sh) * stride, bo = r8.O + (bx >> sh) + (by >> sh) * stride;
            if (n == 4)
            {
                if (qp)
                {
                    QpelPut(1, fxy, t, dst, r0.B, fo, stride);
                    QpelAvg(1, bxy, t, dst, r8.B, bo, stride);
                }
                else
                {
                    HpelPut(1, fxy, t, dst, r0.B, fo, stride, 8);
                    HpelAvg(1, bxy, t, dst, r8.B, bo, stride, 8);
                }
            }
            else if (qp)
            {
                for (int j = 0; j < 4; j++) QpelPut(1, fxy, t, Off(j), r0.B, fo + Off(j), stride);
                for (int j = 0; j < 4; j++) QpelAvg(1, bxy, t, Off(j), r8.B, bo + Off(j), stride);
            }
            else
            {
                HpelPut(0, fxy, t, 0, r0.B, fo, stride, 16);
                HpelAvg(0, bxy, t, 0, r8.B, bo, stride, 16);
            }
        }
        return Compare(type, 0, t, 0, src.B, src.O, stride, 16);

        int Off(int j) => 8 * (j & 1) + 8 * stride * (j >> 1);
    }

    /// <summary>cmp_inline / cmp_internal; flags selects quarter samples, chroma and direct mode.</summary>
    private int Score(int x, int y, int subx, int suby, int size, int h, int refIndex, int srcIndex, int type, int fn, int flags)
    {
        if ((flags & FlagDirect) != 0) return CmpDirect(x, y, subx, suby, refIndex, srcIndex, type, (flags & FlagQpel) != 0);
        int stride = _stride, q = flags & FlagQpel;
        ref var r0 = ref _ref[refIndex * 3];
        ref var s0 = ref _src[srcIndex * 3];
        int dxy = subx + (suby << (1 + q)), uvdxy, d, ro = r0.O + x + y * stride;
        byte[] t = Scratch;
        if (dxy != 0)
        {
            if (q != 0)
            {
                if (h << size == 16) QpelPut(size, dxy, t, 0, r0.B, ro, stride);
                else
                {
                    QpelPut(1, dxy, t, 0, r0.B, ro, stride);
                    QpelPut(1, dxy, t, 8, r0.B, ro + 8, stride);
                }
                int cx = (subx + (x << 2)) / 2, cy = (suby + (y << 2)) / 2;
                cx = cx >> 1 | cx & 1;
                cy = cy >> 1 | cy & 1;
                uvdxy = (cx & 1) + 2 * (cy & 1);
            }
            else
            {
                if (type == Cmp.Sad && !NoRndHpel && !Snow && !_keepScratch && (flags & FlagChroma) == 0)
                {
                    // the same as interpolating into the scratch buffer first
                    return size == 0 ? MeCmp.Sad16Hpel(s0.B, s0.O, r0.B, ro, stride, h, dxy, false) : MeCmp.Sad8Hpel(s0.B, s0.O, r0.B, ro, stride, h, dxy, false);
                }
                HpelPut(size, dxy, t, 0, r0.B, ro, stride, h);
                uvdxy = dxy | x & 1 | 2 * (y & 1);
            }
            d = Compare(type, size, t, 0, s0.B, s0.O, stride, h);
        }
        else
        {
            d = Compare(type, size, s0.B, s0.O, r0.B, ro, stride, h);
            uvdxy = (x & 1) + 2 * (y & 1);
        }
        if ((flags & FlagChroma) != 0)
        {
            int uvs = _uvStride, uvt = 16 * stride, o = (x >> 1) + (y >> 1) * uvs;
            ref var r1 = ref _ref[refIndex * 3 + 1];
            ref var r2 = ref _ref[refIndex * 3 + 2];
            HpelPut(size + 1, uvdxy, t, uvt, r1.B, r1.O + o, uvs, h >> 1);
            HpelPut(size + 1, uvdxy, t, uvt + 8, r2.B, r2.O + o, uvs, h >> 1);
            ref var s1 = ref _src[srcIndex * 3 + 1];
            ref var s2 = ref _src[srcIndex * 3 + 2];
            d += CmpChroma(type, fn, size + 1, t, uvt, s1.B, s1.O, uvs, h >> 1);
            d += CmpChroma(type, fn, size + 1, t, uvt + 8, s2.B, s2.O, uvs, h >> 1);
        }
        return d;
    }

    // ---------------------------------------------------------------- full-pel search

    /// <summary>The locals of the search functions of motion_est_template.c.</summary>
    private struct Search
    {
        public int X, Y, Dmin; // best[2] and dmin
        public int Last; // the score of the last vector that was compared
        public int Type, Fn, Flags, Size, H, Src, Ref, Penalty, Shift;
        public uint Generation;
        public bool Fast;
    }

    /// <summary>The score of a full-pel vector without the vector cost.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int FullScore(ref Search q, int x, int y)
    {
        if (q.Fast)
        {
            ref var r = ref _ref[q.Ref * 3];
            return MeCmp.SadPacked(_source, r.B, r.O + x + y * _stride, _stride);
        }
        // the full-pel functions pass FLAG_QPEL on only for direct mode
        return Score(x, y, 0, 0, q.Size, q.H, q.Ref, q.Src, q.Type, q.Fn, (q.Flags & FlagDirect) != 0 ? q.Flags : q.Flags & ~FlagQpel);
    }

    private int VecCost(int x, int y, int penalty) => (_mvPen[MaxDmv + x - _predX] + _mvPen[MaxDmv + y - _predY]) * penalty;

    /// <summary>CHECK_MV: true when the vector is the best one so far.</summary>
    private bool Check(ref Search q, int x, int y)
    {
        uint key = ((uint)y << MapMvBits) + (uint)x + q.Generation;
        int index = ((y << MapShift) + x) & MapMask;
        if (_map[index] == key) return false;
        int d = FullScore(ref q, x, y);
        _map[index] = key;
        _scoreMap[index] = d;
        d += VecCost(x << q.Shift, y << q.Shift, q.Penalty);
        q.Last = d;
        if (d >= q.Dmin) return false;
        q.Dmin = d;
        q.X = x;
        q.Y = y;
        return true;
    }

    private void CheckClipped(ref Search q, int x, int y) => Check(ref q, Math.Max(_xmin, Math.Min(x, _xmax)), Math.Max(_ymin, Math.Min(y, _ymax)));

    private void SmallDiamond(ref Search q)
    {
        int next = -1;
        {
            // the refinement needs the best point in the map
            uint key = ((uint)q.Y << MapMvBits) + (uint)q.X + q.Generation;
            int index = ((q.Y << MapShift) + q.X) & MapMask;
            if (_map[index] != key)
            {
                _scoreMap[index] = FullScore(ref q, q.X, q.Y);
                _map[index] = key;
            }
        }
        for (;;)
        {
            int dir = next, x = q.X, y = q.Y;
            next = -1;
            if (dir != 2 && x > _xmin && Check(ref q, x - 1, y)) next = 0;
            if (dir != 3 && y > _ymin && Check(ref q, x, y - 1)) next = 1;
            if (dir != 0 && x < _xmax && Check(ref q, x + 1, y)) next = 2;
            if (dir != 1 && y < _ymax && Check(ref q, x, y + 1)) next = 3;
            if (next == -1) return;
        }
    }

    private void FunnyDiamond(ref Search q)
    {
        for (int dia = 1; dia <= 4; dia++)
        {
            int x = q.X, y = q.Y;
            if ((dia & (dia - 1)) != 0) continue;
            if (x + dia > _xmax || x - dia < _xmin || y + dia > _ymax || y - dia < _ymin) continue;
            for (int dir = 0; dir < dia; dir += 2)
            {
                Check(ref q, x + dir, y + dia - dir);
                Check(ref q, x + dia - dir, y - dir);
                Check(ref q, x - dir, y - dia + dir);
                Check(ref q, x - dia + dir, y + dir);
            }
            if (x != q.X || y != q.Y) dia = 0;
        }
    }

    private void HexSearch(ref Search q, int dia)
    {
        bool dec = (dia & (dia - 1)) != 0;
        for (; dia != 0; dia = dec ? dia - 1 : dia >> 1)
        {
            int x, y;
            do
            {
                x = q.X;
                y = q.Y;
                CheckClipped(ref q, x - dia, y);
                CheckClipped(ref q, x + dia, y);
                CheckClipped(ref q, x + (dia >> 1), y + dia);
                CheckClipped(ref q, x + (dia >> 1), y - dia);
                if (dia > 1)
                {
                    CheckClipped(ref q, x + (-dia >> 1), y + dia);
                    CheckClipped(ref q, x + (-dia >> 1), y - dia);
                }
            } while (q.X != x || q.Y != y);
        }
    }

    private static ReadOnlySpan<sbyte> L2sHex => [-2, 0, -1, -1, 0, -2, 1, -1, 2, 0, 1, 1, 0, 2, -1, 1];

    private void L2sDiamond(ref Search q)
    {
        int dia = DiaSize & 0xFF, x, y;
        bool dec = (dia & (dia - 1)) != 0;
        for (; dia != 0; dia = dec ? dia - 1 : dia >> 1)
        {
            do
            {
                x = q.X;
                y = q.Y;
                for (int i = 0; i < 8; i++) CheckClipped(ref q, x + L2sHex[2 * i] * dia, y + L2sHex[2 * i + 1] * dia);
            } while (q.X != x || q.Y != y);
        }
        x = q.X;
        y = q.Y;
        CheckClipped(ref q, x + 1, y);
        CheckClipped(ref q, x, y + 1);
        CheckClipped(ref q, x - 1, y);
        CheckClipped(ref q, x, y - 1);
    }

    private static ReadOnlySpan<sbyte> UmhHex => [-4, -2, -4, -1, -4, 0, -4, 1, -4, 2, 4, -2, 4, -1, 4, 0, 4, 1, 4, 2, -2, 3, 0, 4, 2, 3, -2, -3, 0, -4, 2, -3];

    private void UmhSearch(ref Search q)
    {
        int dia = DiaSize & 0xFE, x = q.X, y = q.Y;
        for (int x2 = Math.Max(x - dia + 1, _xmin); x2 <= Math.Min(x + dia - 1, _xmax); x2 += 2) Check(ref q, x2, y);
        for (int y2 = Math.Max(y - dia / 2 + 1, _ymin); y2 <= Math.Min(y + dia / 2 - 1, _ymax); y2 += 2) Check(ref q, x, y2);
        x = q.X;
        y = q.Y;
        for (int y2 = Math.Max(y - 2, _ymin); y2 <= Math.Min(y + 2, _ymax); y2++)
            for (int x2 = Math.Max(x - 2, _xmin); x2 <= Math.Min(x + 2, _xmax); x2++) Check(ref q, x2, y2);
        for (int j = 1; j <= dia / 4; j++)
            for (int i = 0; i < 16; i++) CheckClipped(ref q, x + UmhHex[2 * i] * j, y + UmhHex[2 * i + 1] * j);
        HexSearch(ref q, 2);
    }

    private void FullSearch(ref Search q)
    {
        int dia = DiaSize & 0xFF;
        for (int y = Math.Max(-dia, _ymin); y <= Math.Min(dia, _ymax); y++)
            for (int x = Math.Max(-dia, _xmin); x <= Math.Min(dia, _xmax); x++) Check(ref q, x, y);
        // the last checks only fill the map for the sub-pel refinement: C returns the vector from before them, with the last score
        var (bx, by) = (q.X, q.Y);
        q.Last = q.Dmin;
        CheckClipped(ref q, bx, by);
        CheckClipped(ref q, bx + 1, by);
        CheckClipped(ref q, bx, by + 1);
        CheckClipped(ref q, bx - 1, by);
        CheckClipped(ref q, bx, by - 1);
        (q.X, q.Y, q.Dmin) = (bx, by, q.Last);
    }

    private struct Minimum
    {
        public int Height, X, Y;
        public bool Checked;
    }

    private Minimum[]? _minima;

    private void SabDiamond(ref Search q)
    {
        var minima = _minima ??= new Minimum[MapSize + 1];
        int count = Math.Abs(DiaSize), i, j;
        for (j = i = 0; i < MapSize; i++)
        {
            uint key = _map[i];
            key += (1 << (MapMvBits - 1)) + (1 << (2 * MapMvBits - 1));
            if ((key & unchecked((uint)-(1 << (2 * MapMvBits)))) != q.Generation) continue;
            int x = (int)(key & ((1 << MapMvBits) - 1)) - (1 << (MapMvBits - 1));
            key >>= MapMvBits;
            int y = (int)(key & ((1 << MapMvBits) - 1)) - (1 << (MapMvBits - 1));
            if (x > _xmax || x < _xmin || y > _ymax || y < _ymin) continue;
            int height = _scoreMap[i];
            if (x != 0 || y != 0) height += VecCost(x << q.Shift, y << q.Shift, q.Penalty);
            minima[j++] = new Minimum { Height = height, X = x, Y = y };
        }
        QSort(minima, j);
        for (; j < count; j++) minima[j] = new Minimum { Height = 256 * 256 * 256 * 64 };
        for (i = 0; i < count; i++)
        {
            int x = minima[i].X, y = minima[i].Y;
            if (minima[i].Checked) continue;
            if (x >= _xmax || x <= _xmin || y >= _ymax || y <= _ymin) continue;
            if (SabCheck(ref q, minima, count, x - 1, y) || SabCheck(ref q, minima, count, x + 1, y) || SabCheck(ref q, minima, count, x, y - 1) || SabCheck(ref q, minima, count, x, y + 1))
            {
                i = -1;
                continue;
            }
            minima[i].Checked = true;
        }
        q.X = minima[0].X;
        q.Y = minima[0].Y;
        q.Dmin = minima[0].Height;
        if (q.X < _xmax && q.X > _xmin && q.Y < _ymax && q.Y > _ymin)
        {
            // CHECK_MV moves best[] on the way if it finds something better
            Check(ref q, q.X - 1, q.Y);
            Check(ref q, q.X + 1, q.Y);
            Check(ref q, q.X, q.Y - 1);
            Check(ref q, q.X, q.Y + 1);
        }
    }

    private bool SabCheck(ref Search q, Minimum[] minima, int count, int x, int y)
    {
        uint key = ((uint)y << MapMvBits) + (uint)x + q.Generation;
        int index = ((y << MapShift) + x) & MapMask;
        if (_map[index] == key) return false;
        int d = FullScore(ref q, x, y);
        _map[index] = key;
        _scoreMap[index] = d;
        d += VecCost(x << q.Shift, y << q.Shift, q.Penalty);
        if (d >= minima[count - 1].Height) return false;
        int j = 0;
        while (d >= minima[j].Height) j++;
        Array.Copy(minima, j, minima, j + 1, count - j - 1);
        minima[j] = new Minimum { Height = d, X = x, Y = y };
        return true;
    }

    /// <summary>AV_QSORT, which is not stable: the order of equal scores matters.</summary>
    private static void QSort(Minimum[] p, int num)
    {
        Span<int> stack = stackalloc int[128];
        int sp = 1;
        stack[0] = 0;
        stack[1] = num - 1;
        while (sp != 0)
        {
            int start = stack[--sp * 2], end = stack[sp * 2 + 1];
            while (start < end)
            {
                if (start < end - 1)
                {
                    bool checkSort = false;
                    int right = end - 2, left = start + 1, mid = start + ((end - start) >> 1);
                    if (Gt(start, end))
                    {
                        if (Gt(end, mid)) Swap(start, mid);
                        else Swap(start, end);
                    }
                    else
                    {
                        if (Gt(start, mid)) Swap(start, mid);
                        else checkSort = true;
                    }
                    if (Gt(mid, end))
                    {
                        Swap(mid, end);
                        checkSort = false;
                    }
                    if (start == end - 2) break;
                    Swap(end - 1, mid);
                    while (left <= right)
                    {
                        while (left <= right && p[left].Height < p[end - 1].Height) left++;
                        while (left <= right && p[right].Height > p[end - 1].Height) right--;
                        if (left <= right)
                        {
                            Swap(left, right);
                            left++;
                            right--;
                        }
                    }
                    Swap(end - 1, left);
                    if (checkSort && (mid == left - 1 || mid == left))
                    {
                        mid = start;
                        while (mid < end && !Gt(mid, mid + 1)) mid++;
                        if (mid == end) break;
                    }
                    if (end - left < left - start)
                    {
                        stack[sp * 2] = start;
                        stack[sp++ * 2 + 1] = right;
                        start = left + 1;
                    }
                    else
                    {
                        stack[sp * 2] = left + 1;
                        stack[sp++ * 2 + 1] = end;
                        end = right;
                    }
                }
                else
                {
                    if (Gt(start, end)) Swap(start, end);
                    break;
                }
            }
        }

        bool Gt(int a, int b) => p[a].Height > p[b].Height;
        void Swap(int a, int b) => (p[a], p[b]) = (p[b], p[a]);
    }

    private void VarDiamond(ref Search q)
    {
        for (int dia = 1; dia <= DiaSize; dia++)
        {
            int x = q.X, y = q.Y, dir, end;
            for (dir = Math.Max(0, y + dia - _ymax), end = Math.Min(dia, _xmax - x + 1); dir < end; dir++) Check(ref q, x + dir, y + dia - dir);
            for (dir = Math.Max(0, x + dia - _xmax), end = Math.Min(dia, y - _ymin + 1); dir < end; dir++) Check(ref q, x + dia - dir, y - dir);
            for (dir = Math.Max(0, -y + dia + _ymin), end = Math.Min(dia, x - _xmin + 1); dir < end; dir++) Check(ref q, x - dir, y - dia + dir);
            for (dir = Math.Max(0, -x + dia + _xmin), end = Math.Min(dia, _ymax - y + 1); dir < end; dir++) Check(ref q, x - dia + dir, y + dir);
            if (x != q.X || y != q.Y) dia = 0;
        }
    }

    private void DiamondSearch(ref Search q)
    {
        // the diamond functions always use me_cmp, also in the pre pass
        q.Type = MeCmpType;
        q.Fn = 0;
        q.Fast = MeCmp.HasPacked && !Snow && q.Src == 0 && q.Type == Cmp.Sad && q.Flags == 0 && q.Size == 0 && q.H == 16;
        if (DiaSize == -1) FunnyDiamond(ref q);
        else if (DiaSize < -1) SabDiamond(ref q);
        else if (DiaSize < 2) SmallDiamond(ref q);
        else if (DiaSize > 1024) FullSearch(ref q);
        else if (DiaSize > 768) UmhSearch(ref q);
        else if (DiaSize > 512) HexSearch(ref q, DiaSize & 0xFF);
        else if (DiaSize > 256) L2sDiamond(ref q);
        else VarDiamond(ref q);
    }

    private void CheckLast(ref Search q, Vec[] last, int xy, int scale) =>
        CheckClipped(ref q, (last[xy].X * scale + (1 << 15)) >> 16, (last[xy].Y * scale + (1 << 15)) >> 16);

    /// <summary>ff_epzs_motion_search. P holds the candidates (x, y) of the caller.</summary>
    private int EpzsSearch(out int mx, out int my, int[] p, int srcIndex, int refIndex, Vec[] last, int scale, int size, int h)
    {
        int flags = MeFlags, stride = MbStride, xy = MvO + MbX + MbY * stride, shift = 1 + (flags & FlagQpel);
        var q = new Search { Flags = flags, Size = size, H = h, Src = srcIndex, Ref = refIndex, Shift = shift };
        if (PrePass) (q.Penalty, q.Type, q.Fn) = (_prePenalty, PreCmp, 3);
        else (q.Penalty, q.Type, q.Fn) = (_penalty, MeCmpType, 0);
        q.Fast = MeCmp.HasPacked && !Snow && q.Src == 0 && q.Type == Cmp.Sad && flags == 0 && size == 0 && h == 16;
        q.Generation = UpdateMapGeneration();
        q.Dmin = FullScore(ref q, 0, 0);
        _map[0] = q.Generation;
        _scoreMap[0] = q.Dmin;
        if (PictType == PictureType.B && (MeFlags & FlagDirect) == 0 || (M.MpvFlags & MpvFlag.Mv0) != 0)
            q.Dmin += (_mvPen[MaxDmv + _predX] + _mvPen[MaxDmv + _predY]) * q.Penalty;
        if (FirstSliceLine)
        {
            Check(ref q, p[2] >> shift, p[3] >> shift);
            CheckLast(ref q, last, xy, scale);
        }
        else
        {
            if (q.Dmin < (h * h * M.Opt.Mv0Threshold) >> 8 && (p[2] | p[3] | p[4] | p[5] | p[6] | p[7]) == 0)
            {
                mx = my = 0;
                MeSkip = true;
                return q.Dmin;
            }
            int mdx = p[8] >> shift, mdy = p[9] >> shift;
            Check(ref q, mdx, mdy);
            CheckClipped(ref q, mdx, mdy - 1);
            CheckClipped(ref q, mdx, mdy + 1);
            CheckClipped(ref q, mdx - 1, mdy);
            CheckClipped(ref q, mdx + 1, mdy);
            CheckLast(ref q, last, xy, scale);
            Check(ref q, p[2] >> shift, p[3] >> shift);
            Check(ref q, p[4] >> shift, p[5] >> shift);
            Check(ref q, p[6] >> shift, p[7] >> shift);
        }
        if (q.Dmin > h * h * 4)
        {
            if (PrePass)
            {
                CheckLast(ref q, last, xy - 1, scale);
                if (!FirstSliceLine) CheckLast(ref q, last, xy - stride, scale);
            }
            else
            {
                CheckLast(ref q, last, xy + 1, scale);
                if (MbY + 1 < EndMbY) CheckLast(ref q, last, xy + stride, scale);
            }
        }
        if (M.Opt.LastPred != 0)
        {
            int count = M.Opt.LastPred;
            int xs = Math.Max(0, MbX - count), ys = Math.Max(0, MbY - count), xe = Math.Min(MbWidth, MbX + count + 1), ye = Math.Min(MbHeight, MbY + count + 1);
            for (int y = ys; y < ye; y++)
                for (int x = xs; x < xe; x++)
                {
                    int i = MvO + x + 1 + (y + 1) * stride;
                    int lx = (last[i].X * scale + (1 << 15)) >> 16, ly = (last[i].Y * scale + (1 << 15)) >> 16;
                    if (lx > _xmax || lx < _xmin || ly > _ymax || ly < _ymin) continue;
                    Check(ref q, lx, ly);
                }
        }
        DiamondSearch(ref q);
        mx = q.X;
        my = q.Y;
        return q.Dmin;
    }

    /// <summary>epzs_motion_search2: h is always 8.</summary>
    private int EpzsSearch2(out int mx, out int my, int[] p, int srcIndex, int refIndex, Vec[] last, int scale, int size)
    {
        int flags = MeFlags, stride = MbStride, xy = MvO + MbX + MbY * stride, shift = 1 + (flags & FlagQpel);
        var q = new Search { Flags = flags, Size = size, H = 8, Src = srcIndex, Ref = refIndex, Shift = shift, Penalty = _penalty, Type = MeCmpType, Dmin = 1000000 };
        q.Generation = UpdateMapGeneration();
        if (FirstSliceLine)
        {
            Check(ref q, p[2] >> shift, p[3] >> shift);
            CheckLast(ref q, last, xy, scale);
            Check(ref q, p[18] >> shift, p[19] >> shift);
        }
        else
        {
            Check(ref q, p[18] >> shift, p[19] >> shift);
            Check(ref q, p[8] >> shift, p[9] >> shift);
            Check(ref q, p[2] >> shift, p[3] >> shift);
            Check(ref q, p[4] >> shift, p[5] >> shift);
            Check(ref q, p[6] >> shift, p[7] >> shift);
            CheckLast(ref q, last, xy, scale);
        }
        if (q.Dmin > 64 * 4)
        {
            CheckLast(ref q, last, xy + 1, scale);
            if (MbY + 1 < EndMbY) CheckLast(ref q, last, xy + stride, scale);
        }
        DiamondSearch(ref q);
        mx = q.X;
        my = q.Y;
        return q.Dmin;
    }

    // ---------------------------------------------------------------- sub-pel search

    /// <summary>me.sub_motion_search.</summary>
    private int SubSearch(ref int mx, ref int my, int dmin, int srcIndex, int refIndex, int size, int h)
    {
        switch (M.SubSearchKind)
        {
            case 0: // no_sub_motion_search
                mx *= 2;
                my *= 2;
                return dmin;
            case 1: return QpelSearch(ref mx, ref my, dmin, srcIndex, refIndex, size, h);
            case 2: return SadHpelSearch(ref mx, ref my, dmin, srcIndex, refIndex, size, h);
            default: return HpelSearch(ref mx, ref my, dmin, srcIndex, refIndex, size, h);
        }
    }

    /// <summary>sad_hpel_motion_search.</summary>
    private int SadHpelSearch(ref int mxp, ref int myp, int dmin, int srcIndex, int refIndex, int size, int h)
    {
        if (MeSkip)
        {
            mxp = myp = 0;
            return dmin;
        }
        int mx = mxp, my = myp, stride = _stride, best = dmin, dx = 0, dy = 0;
        if (mx > _xmin && mx < _xmax && my > _ymin && my < _ymax)
        {
            var pix = _src[srcIndex * 3];
            var rf = _ref[refIndex * 3];
            int ptr = rf.O + my * stride + mx, index = (my << MapShift) + mx;
            int t = _scoreMap[(index - (1 << MapShift)) & MapMask], l = _scoreMap[(index - 1) & MapMask], r = _scoreMap[(index + 1) & MapMask], b = _scoreMap[(index + (1 << MapShift)) & MapMask];
            bool approx = !M.BitExact, packed = MeCmp.HasPacked && approx && size == 0 && h == 16 && srcIndex == 0 && !Snow;
            int penX = MaxDmv + _predX + 2 * mx, penY = MaxDmv + _predY + 2 * my; // sic: C adds the predictor here
            if (t <= b)
            {
                Half(0, -1);
                if (l <= r)
                {
                    Half(-1, -1);
                    if (t + r <= b + l) Half(1, -1);
                    else Half(-1, 1);
                    Half(-1, 0);
                }
                else
                {
                    Half(1, -1);
                    if (t + l <= b + r) Half(-1, -1);
                    else Half(1, 1);
                    Half(1, 0);
                }
            }
            else
            {
                if (l <= r)
                {
                    if (t + l <= b + r) Half(-1, -1);
                    else Half(1, 1);
                    Half(-1, 0);
                    Half(-1, 1);
                }
                else
                {
                    if (t + r <= b + l) Half(1, -1);
                    else Half(-1, 1);
                    Half(1, 0);
                    Half(1, 1);
                }
                Half(0, 1);
            }
            mxp = 2 * mx + dx;
            myp = 2 * my + dy;
            return best;

            void Half(int x, int y)
            {
                int o = ptr + (x >> 1) + (y >> 1) * stride, dxy = (x & 1) + 2 * (y & 1);
                int d = packed ? MeCmp.SadPackedHpel(_source, rf.B, o, stride, dxy) : size == 0 ? MeCmp.Sad16Hpel(pix.B, pix.O, rf.B, o, stride, h, dxy, approx) : MeCmp.Sad8Hpel(pix.B, pix.O, rf.B, o, stride, h, dxy, approx);
                d += (_mvPen[penX + x] + _mvPen[penY + y]) * _subPenalty;
                if (d < best) (best, dx, dy) = (d, x, y);
            }
        }
        mxp = 2 * mx;
        myp = 2 * my;
        return best;
    }

    /// <summary>hpel_motion_search.</summary>
    private int HpelSearch(ref int mxp, ref int myp, int dmin, int srcIndex, int refIndex, int size, int h)
    {
        if (MeSkip)
        {
            mxp = myp = 0;
            return dmin;
        }
        int mx = mxp, my = myp, bx = 2 * mx, by = 2 * my, flags = MeSubFlags, pf = _subPenalty;
        if (M.Opt.MeCmp != M.Opt.SubCmp)
        {
            dmin = Score(mx, my, 0, 0, size, h, refIndex, srcIndex, SubCmp, 1, (flags & FlagDirect) != 0 ? flags : flags & ~FlagQpel);
            if (mx != 0 || my != 0 || size > 0) dmin += VecCost(2 * mx, 2 * my, pf);
        }
        if (mx > _xmin && mx < _xmax && my > _ymin && my < _ymax)
        {
            int index = (my << MapShift) + mx;
            int t = _scoreMap[(index - (1 << MapShift)) & MapMask] + VecCost(bx, by - 2, _penalty);
            int l = _scoreMap[(index - 1) & MapMask] + VecCost(bx - 2, by, _penalty);
            int r = _scoreMap[(index + 1) & MapMask] + VecCost(bx + 2, by, _penalty);
            int b = _scoreMap[(index + (1 << MapShift)) & MapMask] + VecCost(bx, by + 2, _penalty);
            if (t <= b)
            {
                Half(0, 1, mx, my - 1, ref bx, ref by);
                if (l <= r)
                {
                    Half(1, 1, mx - 1, my - 1, ref bx, ref by);
                    if (t + r <= b + l) Half(1, 1, mx, my - 1, ref bx, ref by);
                    else Half(1, 1, mx - 1, my, ref bx, ref by);
                    Half(1, 0, mx - 1, my, ref bx, ref by);
                }
                else
                {
                    Half(1, 1, mx, my - 1, ref bx, ref by);
                    if (t + l <= b + r) Half(1, 1, mx - 1, my - 1, ref bx, ref by);
                    else Half(1, 1, mx, my, ref bx, ref by);
                    Half(1, 0, mx, my, ref bx, ref by);
                }
            }
            else
            {
                if (l <= r)
                {
                    if (t + l <= b + r) Half(1, 1, mx - 1, my - 1, ref bx, ref by);
                    else Half(1, 1, mx, my, ref bx, ref by);
                    Half(1, 0, mx - 1, my, ref bx, ref by);
                    Half(1, 1, mx - 1, my, ref bx, ref by);
                }
                else
                {
                    if (t + r <= b + l) Half(1, 1, mx, my - 1, ref bx, ref by);
                    else Half(1, 1, mx - 1, my, ref bx, ref by);
                    Half(1, 0, mx, my, ref bx, ref by);
                    Half(1, 1, mx, my, ref bx, ref by);
                }
                Half(0, 1, mx, my, ref bx, ref by);
            }
        }
        mxp = bx;
        myp = by;
        return dmin;

        void Half(int dx, int dy, int x, int y, ref int bbx, ref int bby)
        {
            int hx = 2 * x + dx, hy = 2 * y + dy;
            int d = Score(x, y, dx, dy, size, h, refIndex, srcIndex, SubCmp, 1, flags & ~FlagQpel) + VecCost(hx, hy, pf);
            if (d < dmin) (dmin, bbx, bby) = (d, hx, hy);
        }
    }

    /// <summary>get_mb_score.</summary>
    public int GetMbScore(int mx, int my, int srcIndex, int refIndex, int size, int h, bool addRate)
    {
        // direct mode never reaches the macroblock comparison: mb_flags has no FLAG_DIRECT
        int flags = MeMbFlags, q = flags & FlagQpel, mask = 1 + 2 * q;
        int d = Score(mx >> (q + 1), my >> (q + 1), mx & mask, my & mask, size, h, refIndex, srcIndex, MbCmp, 2, flags);
        if (addRate && (mx != 0 || my != 0 || size > 0)) d += VecCost(mx, my, _mbPenalty);
        return d;
    }

    /// <summary>qpel_motion_search.</summary>
    private int QpelSearch(ref int mxp, ref int myp, int dmin, int srcIndex, int refIndex, int size, int h)
    {
        if (MeSkip)
        {
            mxp = myp = 0;
            return dmin;
        }
        int mx = mxp, my = myp, flags = MeSubFlags, pf = _subPenalty;
        int fullFlags = (flags & FlagDirect) != 0 ? flags : flags & ~FlagQpel;
        if (M.Opt.MeCmp != M.Opt.SubCmp)
        {
            dmin = Score(mx, my, 0, 0, size, h, refIndex, srcIndex, SubCmp, 1, fullFlags);
            if (mx != 0 || my != 0 || size > 0) dmin += VecCost(4 * mx, 4 * my, pf);
        }
        if (!(mx > _xmin && mx < _xmax && my > _ymin && my < _ymax))
        {
            mxp = 4 * mx;
            myp = 4 * my;
            return dmin;
        }
        int bx = 4 * mx, by = 4 * my, index = (my << MapShift) + mx;
        const int row = 1 << MapShift;
        int t = _scoreMap[(index - row) & MapMask], l = _scoreMap[(index - 1) & MapMask], r = _scoreMap[(index + 1) & MapMask], b = _scoreMap[(index + row) & MapMask], c = _scoreMap[index & MapMask];
        Span<int> best = stackalloc int[8], pos = stackalloc int[16];
        best.Fill(0x40404040);
        if (DiaSize >= 2)
        {
            int tl = _scoreMap[(index - row - 1) & MapMask], bl = _scoreMap[(index + row - 1) & MapMask], tr = _scoreMap[(index - row + 1) & MapMask], br = _scoreMap[(index + row + 1) & MapMask];
            for (int ny = -3; ny <= 3; ny++)
                for (int nx = -3; nx <= 3; nx++)
                {
                    long t2 = nx * nx * (tr + tl - 2 * t) + 4 * nx * (tr - tl) + 32 * t;
                    long c2 = nx * nx * (r + l - 2 * c) + 4 * nx * (r - l) + 32 * c;
                    long b2 = nx * nx * (br + bl - 2 * b) + 4 * nx * (br - bl) + 32 * b;
                    int score = (int)((ny * ny * (b2 + t2 - 2 * c2) + 4 * ny * (b2 - t2) + 32 * c2 + 512) >> 10);
                    if ((nx & 3) == 0 && (ny & 3) == 0) continue;
                    score += VecCost(4 * mx + nx, 4 * my + ny, pf);
                    Insert(best, pos, score, nx + 4 * mx, ny + 4 * my);
                }
        }
        else
        {
            int cx = 4 * (r - l), cx2 = r + l - 2 * c, cy = 4 * (b - t), cy2 = b + t - 2 * c;
            int tl = _map[(index - row - 1) & MapMask] == (uint)(((my - 1) << MapMvBits) + (mx - 1)) + _mapGeneration
                ? _scoreMap[(index - row - 1) & MapMask]
                : Score(mx - 1, my - 1, 0, 0, size, h, refIndex, srcIndex, MeCmpType, 0, fullFlags);
            int cxy = 2 * tl + (cx + cy) / 4 - (cx2 + cy2) - 2 * c;
            for (int ny = -3; ny <= 3; ny++)
                for (int nx = -3; nx <= 3; nx++)
                {
                    if ((nx & 3) == 0 && (ny & 3) == 0) continue;
                    int score = ny * nx * cxy + nx * nx * cx2 + ny * ny * cy2 + nx * cx + ny * cy + 32 * c;
                    score += 32 * VecCost(4 * mx + nx, 4 * my + ny, pf);
                    Insert(best, pos, score, nx + 4 * mx, ny + 4 * my);
                }
        }
        int quality = M.Opt.SubpelQuality;
        for (int i = 0; i < quality; i++)
        {
            int nx = pos[2 * i], ny = pos[2 * i + 1];
            // me_cmp, not me_sub_cmp: that is what C does
            int d = Score(nx >> 2, ny >> 2, nx & 3, ny & 3, size, h, refIndex, srcIndex, MeCmpType, 0, flags | FlagQpel) + VecCost(nx, ny, pf);
            if (d < dmin) (dmin, bx, by) = (d, nx, ny);
        }
        mxp = bx;
        myp = by;
        return dmin;

        static void Insert(Span<int> best, Span<int> pos, int score, int x, int y)
        {
            for (int i = 0; i < 8; i++)
                if (score < best[i])
                {
                    best[i..7].CopyTo(best[(i + 1)..]);
                    pos[(2 * i)..14].CopyTo(pos[(2 * i + 2)..]);
                    best[i] = score;
                    pos[2 * i] = x;
                    pos[2 * i + 1] = y;
                    return;
                }
        }
    }

    // ---------------------------------------------------------------- P frames

    private void SetPMvTables(int mx, int my, bool mv4)
    {
        var v = new Vec(mx, my);
        PMvTable[MvO + Xy()] = v;
        if (!mv4) return;
        int i = BlockIndex[0];
        var t = Cur.MotionVal;
        t[i] = t[i + 1] = v;
        i += B8Stride;
        t[i] = t[i + 1] = v;
    }

    /// <summary>get_limits.</summary>
    private void GetLimits(int x, int y, bool bframe)
    {
        int qs = 1 + (MeFlags & FlagQpel), range = M.Opt.MeRange >> qs, max = MaxMv >> qs;
        if (UnrestrictedMv) (_xmin, _ymin, _xmax, _ymax) = (-x - 16, -y - 16, -x + Width, -y + Height);
        else if (!bframe && M.Format == OutFormat.H261)
        {
            _xmin = x > 15 ? -15 : 0;
            _ymin = y > 15 ? -15 : 0;
            _xmax = x < MbWidth * 16 - 16 ? 15 : 0;
            _ymax = y < MbHeight * 16 - 16 ? 15 : 0;
        }
        else (_xmin, _ymin, _xmax, _ymax) = (-x, -y, -x + MbWidth * 16 - 16, -y + MbHeight * 16 - 16);
        if (range == 0 || range > max) range = max;
        _xmin = Math.Max(_xmin, -range);
        _xmax = Math.Min(_xmax, range);
        _ymin = Math.Max(_ymin, -range);
        _ymax = Math.Min(_ymax, range);
    }

    private static int MidPred(int a, int b, int c) => Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));

    private static int H263RoundChroma(int x)
    {
        ReadOnlySpan<byte> tab = [0, 0, 0, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 1, 1];
        return tab[x & 15] + (x >> 3);
    }

    /// <summary>h263_mv4_search.</summary>
    private int Mv4Search(int mx, int my, int shift)
    {
        int dminSum = 0, sx = 0, sy = 0, stride = _stride, ms = B8Stride;
        _keepScratch = M.Opt.SubCmpFn != M.Opt.MbCmpFn;
        bool same = true, clip = UnrestrictedMv && (Width & 15) != 0 && (Height & 15) != 0;
        int[] p = _p;
        for (int i = 1; i < 4; i++)
        {
            int o = (i & 1) * 8 + (i >> 1) * 8 * stride;
            _ref[i * 3] = new(_ref[0].B, _ref[0].O + o);
            _src[i * 3] = new(_src[0].B, _src[0].O + o);
        }
        var mv = Cur.MotionVal;
        ReadOnlySpan<sbyte> off = [2, 1, 1, -1];
        for (int block = 0; block < 4; block++)
        {
            int xy = BlockIndex[block];
            if (clip)
            {
                _xmax = -16 * MbX + Width - 8 * (block & 1);
                _ymax = -16 * MbY + Height - 8 * (block >> 1);
            }
            int xmin = _xmin << shift, xmax = _xmax << shift, ymax = _ymax << shift;
            p[2] = Math.Min(mv[xy - 1].X, xmax);
            p[3] = mv[xy - 1].Y;
            if (FirstSliceLine && block < 2)
            {
                _predX = p[2];
                _predY = p[3];
            }
            else
            {
                p[4] = mv[xy - ms].X;
                p[5] = Math.Min(mv[xy - ms].Y, ymax);
                p[6] = mv[xy - ms + off[block]].X;
                if (p[6] < xmin) p[6] = xmin;
                if (p[6] > xmax) p[6] = xmax;
                p[7] = Math.Min(mv[xy - ms + off[block]].Y, ymax);
                p[8] = _predX = MidPred(p[2], p[4], p[6]);
                p[9] = _predY = MidPred(p[3], p[5], p[7]);
            }
            int px = _predX, py = _predY;
            p[18] = mx;
            p[19] = my;
            if (clip)
                for (int i = 1; i < 10; i++)
                {
                    if (FirstSliceLine && block < 2 && i > 1 && i < 9) continue;
                    if (i > 4 && i < 9) continue;
                    if (p[2 * i] > xmax) p[2 * i] = xmax;
                    if (p[2 * i + 1] > ymax) p[2 * i + 1] = ymax;
                }
            int d4 = EpzsSearch2(out int mx4, out int my4, p, block, block, PMvTable, (1 << 16) >> shift, 1);
            d4 = SubSearch(ref mx4, ref my4, d4, block, block, 1, 8);
            if (M.Opt.SubCmpFn != M.Opt.MbCmpFn)
            {
                int o = ((block & 1) + (block >> 1) * stride) * 8;
                ref var rf = ref _ref[block * 3];
                if (M.QuarterSample) QpelPut(1, (my4 & 3) << 2 | mx4 & 3, Scratch, o, rf.B, rf.O + (mx4 >> 2) + (my4 >> 2) * stride, stride);
                else HpelPut(1, (my4 & 1) << 1 | mx4 & 1, Scratch, o, rf.B, rf.O + (mx4 >> 1) + (my4 >> 1) * stride, stride, 8);
                dminSum += (_mvPen[MaxDmv + mx4 - px] + _mvPen[MaxDmv + my4 - py]) * _mbPenalty;
            }
            else dminSum += d4;
            if (M.QuarterSample)
            {
                sx += mx4 / 2;
                sy += my4 / 2;
            }
            else
            {
                sx += mx4;
                sy += my4;
            }
            mv[xy] = new Vec(mx4, my4);
            if (mx4 != mx || my4 != my) same = false;
        }
        _keepScratch = false;
        if (same) return int.MaxValue;
        if (M.Opt.SubCmpFn != M.Opt.MbCmpFn) dminSum += Compare(MbCmp, 0, New.B, New.O0 + MbX * 16 + MbY * 16 * stride, Scratch, 0, stride, 16);
        if (MbCmpChroma)
        {
            int cx = H263RoundChroma(sx), cy = H263RoundChroma(sy), dxy = (cy & 1) << 1 | cx & 1;
            int o = MbX * 8 + (cx >> 1) + (MbY * 8 + (cy >> 1)) * UvLine, so = MbX * 8 + MbY * 8 * UvLine;
            HpelPut(1, dxy, Scratch, 0, Last!.B, Last.O1 + o, UvLine, 8);
            HpelPut(1, dxy, Scratch, 8, Last.B, Last.O2 + o, UvLine, 8);
            dminSum += Compare(MbCmp, 1, New.B, New.O1 + so, Scratch, 0, UvLine, 8);
            dminSum += Compare(MbCmp, 1, New.B, New.O2 + so, Scratch, 8, UvLine, 8);
        }
        _predX = mx;
        _predY = my;
        return MbCmp == Cmp.Rd ? dminSum : dminSum + 11 * _mbPenalty;
    }

    /// <summary>interlaced_search; tables are [field * 2 + select], fieldSelect [field].</summary>
    private int InterlacedSearch(int refIndex, Vec[][] tables, int tableBase, byte[][] fieldSelect, int selectBase, int mx, int my)
    {
        bool same = true;
        int stride = 2 * Line, dminSum = 0, ms = MbStride, xy = MvO + MbX + MbY * ms, sxy = MbX + MbY * ms;
        int[] p = _p;
        _ymin >>= 1;
        _ymax >>= 1;
        _stride <<= 1;
        _uvStride <<= 1;
        // init_interlaced_ref
        for (int i = 0; i < ((MeFlags & FlagChroma) != 0 ? 3 : 1); i++)
        {
            int l = i == 0 ? Line : UvLine;
            _ref[(1 + refIndex) * 3 + i] = new(_ref[refIndex * 3 + i].B, _ref[refIndex * 3 + i].O + l);
            _src[3 + i] = new(_src[i].B, _src[i].O + l);
        }
        for (int block = 0; block < 2; block++)
        {
            int bestDmin = int.MaxValue, bestField = -1;
            for (int select = 0; select < 2; select++)
            {
                var t = tables[tableBase + block * 2 + select];
                p[2] = Math.Min(t[xy - 1].X, _xmax << 1);
                p[3] = t[xy - 1].Y;
                _predX = p[2];
                _predY = p[3];
                if (!FirstSliceLine)
                {
                    p[4] = t[xy - ms].X;
                    p[5] = Math.Min(t[xy - ms].Y, _ymax << 1);
                    p[6] = t[xy - ms + 1].X;
                    if (p[6] < _xmin << 1) p[6] = _xmin << 1;
                    if (p[6] > _xmax << 1) p[6] = _xmax << 1;
                    p[7] = Math.Min(t[xy - ms + 1].Y, _ymax << 1);
                    p[8] = MidPred(p[2], p[4], p[6]);
                    p[9] = MidPred(p[3], p[5], p[7]);
                }
                p[18] = mx;
                p[19] = my / 2;
                int d = EpzsSearch2(out int mxi, out int myi, p, block, select + refIndex, t, (1 << 16) >> 1, 0);
                d = SubSearch(ref mxi, ref myi, d, block, select + refIndex, 0, 8);
                t[xy] = new Vec(mxi, myi);
                if (M.Opt.SubCmpFn != M.Opt.MbCmpFn)
                {
                    ref var rf = ref _ref[(select + refIndex) * 3];
                    HpelPut(0, (myi & 1) << 1 | mxi & 1, Scratch, 0, rf.B, rf.O + (mxi >> 1) + (myi >> 1) * stride, stride, 8);
                    d = Compare(MbCmp, 0, _src[block * 3].B, _src[block * 3].O, Scratch, 0, stride, 8);
                    d += (_mvPen[MaxDmv + mxi - _predX] + _mvPen[MaxDmv + myi - _predY] + 1) * _mbPenalty;
                }
                else d += _mbPenalty;
                if (select != block) d++;
                if (d < bestDmin) (bestDmin, bestField) = (d, select);
            }
            var v = tables[tableBase + block * 2 + bestField][xy];
            if (v.X != mx || (v.Y & 1) != 0 || v.Y * 2 != my || bestField != block) same = false;
            fieldSelect[selectBase + block][sxy] = (byte)bestField;
            dminSum += bestDmin;
        }
        _ymin *= 2;
        _ymax <<= 1;
        _stride >>= 1;
        _uvStride >>= 1;
        if (same) return int.MaxValue;
        return MbCmp == Cmp.Rd ? dminSum : dminSum + 11 * _mbPenalty;
    }

    private int GetPenaltyFactor(int type)
    {
        int lambda = (int)Lambda, lambda2 = (int)Lambda2;
        return type switch
        {
            Cmp.Dct => 3 * lambda >> 8,
            Cmp.W53 => 4 * lambda >> 7,
            Cmp.W97 or Cmp.Satd or Cmp.Dct264 => 2 * lambda >> 7,
            Cmp.Rd or Cmp.Psnr or Cmp.Sse or Cmp.Nsse => lambda2 >> 7,
            Cmp.MedianSad when Snow => lambda >> 7,
            Cmp.Bit or Cmp.MedianSad => 1,
            _ => lambda >> 7,
        };
    }

    private void SetPenalties()
    {
        _penalty = GetPenaltyFactor(MeCmpType);
        _subPenalty = GetPenaltyFactor(SubCmp);
        _mbPenalty = GetPenaltyFactor(MbCmp);
    }

    /// <summary>ff_sqrt.</summary>
    internal static int ISqrt(uint a)
    {
        uint r = (uint)Math.Sqrt(a);
        while ((ulong)r * r > a) r--;
        while ((ulong)(r + 1) * (r + 1) <= a) r++;
        return (int)r;
    }

    /// <summary>ff_estimate_p_frame_motion.</summary>
    public void EstimatePFrame()
    {
        int mbx = MbX, mby = MbY, mx = 0, my = 0, dmin = 0, shift = 1 + (M.QuarterSample ? 1 : 0), xy = Xy(), mbType = 0;
        int[] p = _p;
        var o = M.Opt;
        InitRef(New, Last, null, 16 * mbx, 16 * mby, 0);
        PackSource();
        SetPenalties();
        _mvPen = MvPenalty[FCode];
        GetLimits(16 * mbx, 16 * mby, false);
        MeSkip = false;
        var pix = _src[0];
        var (sum, norm) = MpegEncode.MeCmp.SumNormPacked(_source);
        int varc = norm - (int)((uint)sum * (uint)sum >> 8) + 500;
        MbMean[xy] = (byte)((sum + 128) >> 8);
        MbVar[xy] = (ushort)((varc + 128) >> 8);
        MbVarSumTemp += (varc + 128) >> 8;
        if (M.MotionEstMode != 0)
        {
            int ms = B8Stride, mxy = BlockIndex[0];
            var mv = Cur.MotionVal;
            p[2] = Math.Min(mv[mxy - 1].X, _xmax << shift);
            p[3] = mv[mxy - 1].Y;
            if (!FirstSliceLine)
            {
                p[4] = mv[mxy - ms].X;
                p[5] = Math.Min(mv[mxy - ms].Y, _ymax << shift);
                p[6] = Math.Max(mv[mxy - ms + 2].X, _xmin << shift);
                p[7] = Math.Min(mv[mxy - ms + 2].Y, _ymax << shift);
                p[8] = MidPred(p[2], p[4], p[6]);
                p[9] = MidPred(p[3], p[5], p[7]);
                int i = M.Format == OutFormat.H263 ? 8 : 2;
                _predX = p[i];
                _predY = p[i + 1];
            }
            else
            {
                _predX = p[2];
                _predY = p[3];
            }
            dmin = EpzsSearch(out mx, out my, p, 0, 0, PMvTable, (1 << 16) >> shift, 0, 16);
        }
        int vard = MpegEncode.MeCmp.SsePacked(_source, _ref[0].B, _ref[0].O + my * Line + mx, Line);
        McMbVar[xy] = (ushort)((vard + 128) >> 8);
        McMbVarSumTemp += (vard + 128) >> 8;
        int l2 = (int)(Lambda2 >> 7);
        int pScore = Math.Min(vard, varc - 500 + l2 * 100), iScore = varc - 500 + l2 * 20;
        if (o.Mbd > 0)
        {
            SceneChangeScore += ISqrt((uint)pScore) - ISqrt((uint)iScore);
            if (vard * 2 + 200 * 256 > varc && M.IntraPenalty == 0) mbType |= Cand.Intra;
            if (varc * 2 + 200 * 256 > vard || QScale > 24)
            {
                mbType |= Cand.Inter;
                SubSearch(ref mx, ref my, dmin, 0, 0, 0, 16);
                if ((M.MpvFlags & MpvFlag.Mv0) != 0 && (mx != 0 || my != 0)) mbType |= Cand.Skipped;
            }
            else
            {
                mx <<= shift;
                my <<= shift;
            }
            if (M.Has(Flag.Mv4) && !MeSkip && varc > 50 << 8 && vard > 10 << 8)
            {
                if (Mv4Search(mx, my, shift) < int.MaxValue) mbType |= Cand.Inter4V;
                SetPMvTables(mx, my, false);
            }
            else SetPMvTables(mx, my, true);
            if (M.Has(Flag.IlMe) && !MeSkip && InterlacedSearch(0, PFieldMvTable, 0, PFieldSelect, 0, mx, my) < int.MaxValue) mbType |= Cand.InterI;
        }
        else
        {
            mbType = Cand.Inter;
            dmin = SubSearch(ref mx, ref my, dmin, 0, 0, 0, 16);
            if (o.SubCmp != o.MbCmp && !MeSkip) dmin = GetMbScore(mx, my, 0, 0, 0, 16, true);
            if (M.Has(Flag.Mv4) && !MeSkip && varc > 50 << 8 && vard > 10 << 8)
            {
                int d4 = Mv4Search(mx, my, shift);
                if (d4 < dmin)
                {
                    mbType = Cand.Inter4V;
                    dmin = d4;
                }
            }
            if (M.Has(Flag.IlMe) && !MeSkip)
            {
                int di = InterlacedSearch(0, PFieldMvTable, 0, PFieldSelect, 0, mx, my);
                if (di < dmin)
                {
                    mbType = Cand.InterI;
                    dmin = di;
                }
            }
            SetPMvTables(mx, my, mbType != Cand.Inter4V);
            int intra;
            if (MbCmp == Cmp.Sse) intra = varc - 500;
            else
            {
                byte mean = (byte)((sum + 128) >> 8);
                var row = Vector128.Create(mean);
                for (int i = 0; i < 16; i++) row.CopyTo(Scratch.AsSpan(i * Line, 16));
                intra = Compare(MbCmp, 0, Scratch, 0, pix.B, pix.O, Line, 16);
            }
            intra += _mbPenalty * 16 + M.IntraPenalty;
            if (intra < dmin)
            {
                mbType = Cand.Intra;
                Cur.MbType[xy] = Cand.Intra;
            }
            else Cur.MbType[xy] = 0;
            SceneChangeScore += ISqrt((uint)pScore) - ISqrt((uint)iScore);
        }
        MbType[xy] = (ushort)mbType;
    }

    /// <summary>ff_pre_estimate_p_frame_motion.</summary>
    public void PreEstimatePFrame()
    {
        int shift = 1 + (M.QuarterSample ? 1 : 0), xy = MvO + Xy(), ms = MbStride;
        int[] p = _p;
        InitRef(New, Last, null, 16 * MbX, 16 * MbY, 0);
        PackSource();
        _prePenalty = GetPenaltyFactor(PreCmp);
        _mvPen = MvPenalty[FCode];
        GetLimits(16 * MbX, 16 * MbY, false);
        MeSkip = false;
        p[2] = Math.Max(PMvTable[xy + 1].X, _xmin << shift);
        p[3] = PMvTable[xy + 1].Y;
        if (FirstSliceLine)
        {
            _predX = p[2];
            _predY = p[3];
            p[4] = p[5] = p[6] = p[7] = p[8] = p[9] = 0;
        }
        else
        {
            p[4] = PMvTable[xy + ms].X;
            p[5] = Math.Max(PMvTable[xy + ms].Y, _ymin << shift);
            p[6] = Math.Min(PMvTable[xy + ms - 1].X, _xmax << shift);
            p[7] = Math.Max(PMvTable[xy + ms - 1].Y, _ymin << shift);
            p[8] = _predX = MidPred(p[2], p[4], p[6]);
            p[9] = _predY = MidPred(p[3], p[5], p[7]);
        }
        EpzsSearch(out int mx, out int my, p, 0, 0, PMvTable, (1 << 16) >> shift, 0, 16);
        PMvTable[xy] = new Vec(mx << shift, my << shift);
    }

    // ---------------------------------------------------------------- B frames

    /// <summary>estimate_motion_b.</summary>
    private int EstimateB(Vec[] table, int refIndex, int fCode)
    {
        int mx = 0, my = 0, dmin = 0, shift = 1 + (M.QuarterSample ? 1 : 0), ms = MbStride, xy = MvO + Xy();
        int[] p = _p;
        _mvPen = MvPenalty[fCode];
        GetLimits(16 * MbX, 16 * MbY, true);
        if (M.MotionEstMode != 0)
        {
            p[2] = Math.Min(table[xy - 1].X, _xmax << shift);
            p[3] = table[xy - 1].Y;
            if (!FirstSliceLine)
            {
                p[4] = table[xy - ms].X;
                p[5] = Math.Min(table[xy - ms].Y, _ymax << shift);
                p[6] = Math.Max(table[xy - ms + 1].X, _xmin << shift);
                p[7] = Math.Min(table[xy - ms + 1].Y, _ymax << shift);
                p[8] = MidPred(p[2], p[4], p[6]);
                p[9] = MidPred(p[3], p[5], p[7]);
            }
            _predX = p[2];
            _predY = p[3];
            long pp = Next!.Pts - Last!.Pts, pb = Cur.Pts - Last.Pts;
            int scale = ReferenceEquals(table, BForwMvTable) ? (int)((pb << (16 - shift)) / pp) : (int)((pb - pp) * (1 << (16 - shift)) / pp);
            dmin = EpzsSearch(out mx, out my, p, 0, refIndex, PMvTable, scale, 0, 16);
        }
        dmin = SubSearch(ref mx, ref my, dmin, 0, refIndex, 0, 16);
        if (M.Opt.SubCmp != M.Opt.MbCmp && !MeSkip) dmin = GetMbScore(mx, my, 0, refIndex, 0, 16, true);
        table[xy] = new Vec(mx, my);
        return dmin;
    }

    /// <summary>
    /// One prediction for each direction, their rows without gaps, and the vectors they belong to (y &lt;&lt; 16 | x). Most steps of the
    /// refinement change only one vector: then the other prediction is still there, and the new one is compared without storing it.
    /// </summary>
    private byte[] _bidirPred = new byte[2 * 256];
    private int _bidirForw, _bidirBack, _bidirBestBack;
    private bool _bidirFast;

    private void InitBidir(int bx, int by)
    {
        _bidirFast = MeCmp.HasPacked && MbCmp == Cmp.Sad && !M.QuarterSample;
        _bidirForw = _bidirBack = int.MinValue;
        _bidirBestBack = VecKey(bx, by);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int VecKey(int x, int y) => y << 16 | (ushort)x;

    /// <summary>SAD of the source and the average of both predictions.</summary>
    private int BidirSad(int fx, int fy, int bx, int by)
    {
        int f = VecKey(fx, fy), b = VecKey(bx, by), pred = 0, x = bx, y = by, r = 6;
        if (f != _bidirForw)
        {
            // one that differs from the best vector will hardly be used again
            if (b != _bidirBack && b == _bidirBestBack)
            {
                HpelPred(256, 6, bx, by);
                _bidirBack = b;
            }
            if (b == _bidirBack) (pred, x, y, r) = (256, fx, fy, 0);
            else
            {
                HpelPred(0, 0, fx, fy);
                _bidirForw = f;
            }
        }
        ref var p = ref _ref[r];
        return MeCmp.SadPackedAvg(_source, _bidirPred, pred, p.B, p.O + (y >> 1) * _stride + (x >> 1), _stride, (y & 1) << 1 | x & 1);
    }

    private void HpelPred(int to, int refIndex, int x, int y)
    {
        ref var r = ref _ref[refIndex];
        HpelDsp.Put16(_bidirPred.AsSpan(to, 256), 16, r.B.AsSpan(r.O + (y >> 1) * _stride + (x >> 1)), _stride, 16, (y & 1) << 1 | x & 1);
    }

    /// <summary>check_bidir_mv.</summary>
    private int CheckBidir(int fx, int fy, int bx, int by, int pfx, int pfy, int pbx, int pby)
    {
        int stride = _stride;
        if (_bidirFast)
        {
            byte[] f = MvPenalty[FCode], b = MvPenalty[BCode];
            int cost = (f[MaxDmv + fx - pfx] + f[MaxDmv + fy - pfy] + b[MaxDmv + bx - pbx] + b[MaxDmv + by - pby]) * _mbPenalty;
            return cost + BidirSad(fx, fy, bx, by);
        }
        ref var r0 = ref _ref[0];
        ref var r2 = ref _ref[6];
        ref var src = ref _src[0];
        byte[] t = Scratch;
        if (M.QuarterSample)
        {
            QpelDsp.Put(16, t, stride, r0.B.AsSpan(r0.O + (fy >> 2) * stride + (fx >> 2)), stride, (fy & 3) << 2 | fx & 3, _qpelTmp);
            QpelDsp.Avg(16, t, stride, r2.B.AsSpan(r2.O + (by >> 2) * stride + (bx >> 2)), stride, (by & 3) << 2 | bx & 3, _qpelTmp);
        }
        else
        {
            HpelDsp.Put16(t, stride, r0.B.AsSpan(r0.O + (fy >> 1) * stride + (fx >> 1)), stride, 16, (fy & 1) << 1 | fx & 1);
            HpelDsp.Avg16(t, stride, r2.B.AsSpan(r2.O + (by >> 1) * stride + (bx >> 1)), stride, 16, (by & 1) << 1 | bx & 1);
        }
        byte[] pf = MvPenalty[FCode], pb = MvPenalty[BCode];
        return (pf[MaxDmv + fx - pfx] + pf[MaxDmv + fy - pfy]) * _mbPenalty + (pb[MaxDmv + bx - pbx] + pb[MaxDmv + by - pby]) * _mbPenalty
            + Compare(MbCmp, 0, src.B, src.O, t, 0, stride, 16);
    }

    private static ReadOnlySpan<sbyte> BidirVect => [
        0, 0, 0, 1, 0, 0, 0, -1, 0, 0, 1, 0, 0, 0, -1, 0, 0, 1, 0, 0, 0, -1, 0, 0, 1, 0, 0, 0, -1, 0, 0, 0,
        0, 0, 1, 1, 0, 0, -1, -1, 0, 1, 1, 0, 0, -1, -1, 0, 1, 1, 0, 0, -1, -1, 0, 0, 1, 0, 0, 1, -1, 0, 0, -1,
        0, 1, 0, 1, 0, -1, 0, -1, 1, 0, 1, 0, -1, 0, -1, 0,
        0, 0, -1, 1, 0, 0, 1, -1, 0, -1, 1, 0, 0, 1, -1, 0, -1, 1, 0, 0, 1, -1, 0, 0, 1, 0, 0, -1, -1, 0, 0, 1,
        0, -1, 0, 1, 0, 1, 0, -1, -1, 0, 1, 0, 1, 0, -1, 0,
        0, 1, 1, 1, 0, -1, -1, -1, 1, 1, 1, 0, -1, -1, -1, 0, 1, 1, 0, 1, -1, -1, 0, -1, 1, 0, 1, 1, -1, 0, -1, -1,
        0, -1, 1, 1, 0, 1, -1, -1, -1, 1, 1, 0, 1, -1, -1, 0, 1, 1, 0, -1, -1, -1, 0, 1, 1, 0, -1, 1, -1, 0, 1, -1,
        0, 1, -1, 1, 0, -1, 1, -1, 1, -1, 1, 0, -1, 1, -1, 0, -1, 1, 0, 1, 1, -1, 0, -1, 1, 0, 1, -1, -1, 0, -1, 1,
        0, 1, 1, -1, 0, -1, -1, 1, 1, 1, -1, 0, -1, -1, 1, 0, 1, -1, 0, 1, -1, 1, 0, -1, -1, 0, 1, 1, 1, 0, -1, -1,
        1, 1, 1, 1, -1, -1, -1, -1,
        1, 1, 1, -1, -1, -1, -1, 1, 1, 1, -1, 1, -1, -1, 1, -1, 1, -1, 1, 1, -1, 1, -1, -1, -1, 1, 1, 1, 1, -1, -1, -1,
        1, 1, -1, -1, -1, -1, 1, 1, 1, -1, -1, 1, -1, 1, 1, -1, 1, -1, 1, -1, -1, 1, -1, 1];

    private byte[] _bidirMap = new byte[256];

    /// <summary>bidir_refine.</summary>
    private int BidirRefine()
    {
        int xy = MvO + Xy(), shift = 1 + (MeSubFlags & FlagQpel);
        int pfx = BBidirForwMvTable[xy - 1].X, pfy = BBidirForwMvTable[xy - 1].Y, pbx = BBidirBackMvTable[xy - 1].X, pby = BBidirBackMvTable[xy - 1].Y;
        int fx = BForwMvTable[xy].X, fy = BForwMvTable[xy].Y, bx = BBackMvTable[xy].X, by = BBackMvTable[xy].Y;
        int xmin = _xmin << shift, ymin = _ymin << shift, xmax = _xmax << shift, ymax = _ymax << shift;
        int hashidx = Hash(fx, fy, bx, by);
        var map = _bidirMap;
        Array.Clear(map);
        map[hashidx & 255] = 1;
        InitBidir(bx, by);
        int fbmin = CheckBidir(fx, fy, bx, by, pfx, pfy, pbx, pby);
        if (M.Opt.BidirRefine != 0)
        {
            ReadOnlySpan<byte> limits = [0, 8, 32, 64, 80];
            int limit = limits[M.Opt.BidirRefine];
            var vect = BidirVect;
            bool end;
            do
            {
                int borderdist = 0;
                end = true;
                for (int i = 0; i < 8; i++)
                {
                    int a = vect[4 * i], b = vect[4 * i + 1], c = vect[4 * i + 2], d = vect[4 * i + 3], hi = (hashidx + Hash(a, b, c, d)) & 255;
                    if (map[hi] != 0) continue;
                    if (!((a <= 0 || fx + a <= xmax) && (b <= 0 || fy + b <= ymax) && (c <= 0 || bx + c <= xmax) && (d <= 0 || by + d <= ymax)
                        && (a >= 0 || fx + a >= xmin) && (b >= 0 || fy + b >= ymin) && (c >= 0 || bx + c >= xmin) && (d >= 0 || by + d >= ymin))) continue;
                    map[hi] = 1;
                    int score = CheckBidir(fx + a, fy + b, bx + c, by + d, pfx, pfy, pbx, pby);
                    if (score >= fbmin) continue;
                    hashidx += Hash(a, b, c, d);
                    fbmin = score;
                    fx += a;
                    fy += b;
                    bx += c;
                    by += d;
                    _bidirBestBack = VecKey(bx, by);
                    end = false;
                }
                for (int i = 8; i < limit; i++)
                {
                    int nfx = fx + vect[4 * i], nfy = fy + vect[4 * i + 1], nbx = bx + vect[4 * i + 2], nby = by + vect[4 * i + 3];
                    int hash = (byte)Hash(vect[4 * i], vect[4 * i + 1], vect[4 * i + 2], vect[4 * i + 3]), hi = (hashidx + hash) & 255;
                    if (borderdist <= 0)
                    {
                        int a = xmax - Math.Max(nfx, nbx) | Math.Min(nfx, nbx) - xmin, b = ymax - Math.Max(nfy, nby) | Math.Min(nfy, nby) - ymin;
                        if ((a | b) < 0) map[hi] = 1;
                    }
                    if (map[hi] != 0) continue;
                    map[hi] = 1;
                    int score = CheckBidir(nfx, nfy, nbx, nby, pfx, pfy, pbx, pby);
                    if (score >= fbmin) continue;
                    hashidx += hash;
                    fbmin = score;
                    (fx, fy, bx, by) = (nfx, nfy, nbx, nby);
                    _bidirBestBack = VecKey(bx, by);
                    end = false;
                    borderdist--;
                    if (borderdist <= 0)
                    {
                        int a = Math.Min(xmax - Math.Max(fx, bx), Math.Min(fx, bx) - xmin), b = Math.Min(ymax - Math.Max(fy, by), Math.Min(fy, by) - ymin);
                        borderdist = Math.Min(a, b);
                    }
                }
            } while (!end);
        }
        BBidirForwMvTable[xy] = new Vec(fx, fy);
        BBidirBackMvTable[xy] = new Vec(bx, by);
        return fbmin;

        static int Hash(int fx, int fy, int bx, int by) => fx + 17 * fy + 63 * bx + 117 * by;
    }

    /// <summary>direct_search.</summary>
    private int DirectSearch()
    {
        int ms = MbStride, xy = MvO + Xy(), shift = 1 + (M.QuarterSample ? 1 : 0), pp = PpTime, pb = PbTime;
        int[] p = _p;
        var table = BDirectMvTable;
        _mvPen = MvPenalty[1];
        int xmin = -32 >> shift, ymin = xmin, xmax = 31 >> shift, ymax = xmax;
        MvType = (Next!.MbType[Xy()] & Mb8x8) != 0 ? Mv8x8 : Mv16x16;
        for (int i = 0; i < 4; i++)
        {
            var v = Next.MotionVal[BlockIndex[i]];
            int cx = _coMv[2 * i] = v.X, cy = _coMv[2 * i + 1] = v.Y;
            int bx = _directMv[2 * i] = cx * pb / pp + ((i & 1) << (shift + 3)), by = _directMv[2 * i + 1] = cy * pb / pp + ((i >> 1) << (shift + 3));
            int max = (Math.Max(bx, bx - cx) >> shift) + 16 * MbX + 1, min = (Math.Min(bx, bx - cx) >> shift) + 16 * MbX - 1;
            xmax = Math.Min(xmax, Width - max);
            xmin = Math.Max(xmin, -16 - min);
            max = (Math.Max(by, by - cy) >> shift) + 16 * MbY + 1;
            min = (Math.Min(by, by - cy) >> shift) + 16 * MbY - 1;
            ymax = Math.Min(ymax, Height - max);
            ymin = Math.Max(ymin, -16 - min);
            if (MvType == Mv16x16) break;
        }
        if (xmax < 0 || xmin > 0 || ymax < 0 || ymin > 0)
        {
            table[xy] = default;
            return 256 * 256 * 256 * 64 - 1;
        }
        (_xmin, _ymin, _xmax, _ymax) = (xmin, ymin, xmax, ymax);
        MeFlags |= FlagDirect;
        MeSubFlags |= FlagDirect;
        _predX = _predY = 0;
        ClipTo(2, table[xy - 1]);
        if (!FirstSliceLine)
        {
            ClipTo(4, table[xy - ms]);
            ClipTo(6, table[xy - ms + 1]);
            p[8] = MidPred(p[2], p[4], p[6]);
            p[9] = MidPred(p[3], p[5], p[7]);
        }
        int dmin = EpzsSearch(out int mx, out int my, p, 0, 0, table, 1 << (16 - shift), 0, 16);
        dmin = (MeSubFlags & FlagQpel) != 0 ? QpelSearch(ref mx, ref my, dmin, 0, 0, 0, 16) : HpelSearch(ref mx, ref my, dmin, 0, 0, 0, 16);
        if (M.Opt.SubCmp != M.Opt.MbCmp && !MeSkip) dmin = GetMbScore(mx, my, 0, 0, 0, 16, true);
        GetLimits(16 * MbX, 16 * MbY, true);
        table[xy] = new Vec(mx, my);
        MeFlags &= ~FlagDirect;
        MeSubFlags &= ~FlagDirect;
        return dmin;

        void ClipTo(int i, Vec v)
        {
            p[i] = Math.Clamp(v.X, xmin << shift, xmax << shift);
            p[i + 1] = Math.Clamp(v.Y, ymin << shift, ymax << shift);
        }
    }

    private static int BFrameMbVar(int score) => (int)Math.Min(((long)score * score + 32768) >> 16, 65535);

    /// <summary>ff_estimate_b_frame_motion.</summary>
    public void EstimateBFrame()
    {
        int xy = Xy(), fimin = int.MaxValue, bimin = int.MaxValue;
        InitRef(New, Last, Next, 16 * MbX, 16 * MbY, 2);
        PackSource();
        GetLimits(16 * MbX, 16 * MbY, true);
        MeSkip = false;
        bool mpeg4 = M.Id == CodecId.Mpeg4;
        if (mpeg4 && Next!.MbSkip[xy] != 0)
        {
            int s = BFrameMbVar(DirectSearch());
            McMbVarSumTemp += s;
            McMbVar[xy] = (ushort)s;
            MbType[xy] = Cand.Direct0;
            return;
        }
        SetPenalties();
        int dmin = mpeg4 ? DirectSearch() : int.MaxValue;
        MeSkip = false;
        int fmin = EstimateB(BForwMvTable, 0, FCode) + 3 * _mbPenalty;
        MeSkip = false;
        int bmin = EstimateB(BBackMvTable, 2, BCode) + 2 * _mbPenalty;
        MeSkip = false;
        int fbmin = BidirRefine() + _mbPenalty;
        if (M.Has(Flag.IlMe))
        {
            MeSkip = false;
            _mvPen = MvPenalty[FCode];
            var f = BForwMvTable[MvO + xy];
            fimin = InterlacedSearch(0, BFieldMvTable, 0, BFieldSelect, 0, f.X, f.Y);
            _mvPen = MvPenalty[BCode];
            var b = BBackMvTable[MvO + xy];
            bimin = InterlacedSearch(2, BFieldMvTable, 4, BFieldSelect, 2, b.X, b.Y);
        }
        int score = fmin, type = Cand.Forward;
        if (dmin <= score) (score, type) = (dmin, Cand.Direct);
        if (bmin < score) (score, type) = (bmin, Cand.Backward);
        if (fbmin < score) (score, type) = (fbmin, Cand.Bidir);
        if (fimin < score) (score, type) = (fimin, Cand.ForwardI);
        if (bimin < score) (score, type) = (bimin, Cand.BackwardI);
        score = BFrameMbVar(score);
        McMbVarSumTemp += score;
        McMbVar[xy] = (ushort)score;
        if (M.Opt.Mbd > 0)
        {
            type = Cand.Forward | Cand.Backward | Cand.Bidir | Cand.Direct;
            if (fimin < int.MaxValue) type |= Cand.ForwardI;
            if (bimin < int.MaxValue) type |= Cand.BackwardI;
            if (fimin < int.MaxValue && bimin < int.MaxValue) type |= Cand.BidirI;
            if (dmin > 256 * 256 * 16) type &= ~Cand.Direct;
            var d = BDirectMvTable[MvO + xy];
            if (mpeg4 && (type & Cand.Direct) != 0 && (M.MpvFlags & MpvFlag.Mv0) != 0 && (d.X | d.Y) != 0) type |= Cand.Direct0;
        }
        MbType[xy] = (ushort)type;
    }

    // ---------------------------------------------------------------- f_code

    /// <summary>ff_get_best_fcode.</summary>
    public int GetBestFCode(Vec[] table, int type)
    {
        if (M.MotionEstMode == 0) return 1;
        Span<int> score = stackalloc int[8];
        int range = M.Opt.MeRange != 0 ? M.Opt.MeRange : int.MaxValue / 2, best = -1, bestScore = -10000000;
        if (M.MsVersion != 0) range = Math.Min(range, 16);
        else if (M.Id == CodecId.Mpeg2video && M.Opt.Strict >= 0) range = Math.Min(range, 256);
        for (int i = 0; i < 8; i++) score[i] = MbNum * (8 - i);
        var tab = M.FCodeTab;
        for (int y = 0; y < MbHeight; y++)
            for (int x = 0, xy = y * MbStride; x < MbWidth; x++, xy++)
            {
                if ((MbType[xy] & type) == 0) continue;
                int mx = table[MvO + xy].X, my = table[MvO + xy].Y, fcode = Math.Max(tab[MaxMv + mx], tab[MaxMv + my]);
                if (mx >= range || mx < -range || my >= range || my < -range) continue;
                for (int j = 0; j < fcode && j < 8; j++)
                    if (PictType == PictureType.B || McMbVar[xy] < MbVar[xy]) score[j] -= 170;
            }
        for (int i = 1; i < 8; i++)
            if (score[i] > bestScore) (bestScore, best) = (score[i], i);
        return best;
    }

    private int FCodeRange(int fCode)
    {
        int range = (M.Format == OutFormat.Mpeg1 || M.MsVersion != 0 ? 8 : 16) << fCode;
        return M.Opt.MeRange != 0 && range > M.Opt.MeRange ? M.Opt.MeRange : range;
    }

    /// <summary>ff_fix_long_p_mvs.</summary>
    public void FixLongPMvs(int type)
    {
        int range = FCodeRange(FCode), wrap = B8Stride;
        if (!M.Has(Flag.Mv4)) return;
        for (int y = 0; y < MbHeight; y++)
            for (int x = 0, xy = BIdx + y * 2 * wrap, i = y * MbStride; x < MbWidth; x++, xy += 2, i++)
            {
                if ((MbType[i] & Cand.Inter4V) == 0) continue;
                for (int block = 0; block < 4; block++)
                {
                    var v = Cur.MotionVal[xy + (block & 1) + (block >> 1) * wrap];
                    if (v.X < range && v.X >= -range && v.Y < range && v.Y >= -range) continue;
                    MbType[i] = (ushort)(MbType[i] & ~Cand.Inter4V | type);
                    Cur.MbType[i] = (uint)type;
                }
            }
    }

    /// <summary>ff_fix_long_mvs.</summary>
    public void FixLongMvs(byte[]? fieldSelect, int select, Vec[] table, int fCode, int type, bool truncate)
    {
        int h = FCodeRange(fCode), v = fieldSelect != null ? h >> 1 : h;
        for (int y = 0; y < MbHeight; y++)
            for (int x = 0, xy = y * MbStride; x < MbWidth; x++, xy++)
            {
                if ((MbType[xy] & type) == 0 || fieldSelect != null && fieldSelect[xy] != select) continue;
                ref var m = ref table[MvO + xy];
                if (m.X < h && m.X >= -h && m.Y < v && m.Y >= -v) continue;
                if (truncate) m = new Vec(Math.Clamp(m.X, -h, h - 1), Math.Clamp(m.Y, -v, v - 1));
                else
                {
                    MbType[xy] = (ushort)(MbType[xy] & ~type | Cand.Intra);
                    m = default;
                }
            }
    }
}
