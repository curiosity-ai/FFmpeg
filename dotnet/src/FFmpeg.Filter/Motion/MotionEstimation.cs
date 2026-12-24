// Port of libavfilter/motion_estimation.c and vf_mestimate.c, vf_codecview.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Util;

namespace FFmpeg.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterTransformCodec()
    {
        Add("mestimate", static () => new MEstimateFilter());
        Add("codecview", static () => new CodecViewFilter());
        Add("minterpolate", static () => new MInterpolateFilter());
        Add("deshake", static () => new DeshakeFilter());
        RegisterMotion();
    }

    static partial void RegisterMotion();
}

internal enum SearchMethod { Exhaustive = 1, ThreeStep, Tdls, NewThreeStep, FourStep, Diamond, Hexagon, Epzs, Umh }

internal enum MotionCost { Sad, SadOverlapped, BilateralOverlapped }

/// <summary>AVMotionEstContext: block searches on two luma planes without padding.</summary>
internal sealed class MotionEstimator
{
    private static ReadOnlySpan<sbyte> Square => [0, -1, 0, 1, -1, 0, 1, 0, -1, -1, -1, 1, 1, -1, 1, 1];
    private static ReadOnlySpan<sbyte> SmallDiamond => [-1, 0, 0, -1, 1, 0, 0, 1];
    private static ReadOnlySpan<sbyte> LargeDiamond => [-2, 0, -1, -1, 0, -2, 1, -1, 2, 0, 1, 1, 0, 2, -1, 1];
    private static ReadOnlySpan<sbyte> Hexagon => [-2, 0, -1, -2, -1, 2, 1, -2, 1, 2, 2, 0];
    // the first point is never tested
    private static ReadOnlySpan<sbyte> LargeHexagon => [-4, -1, -4, 0, -4, 1, -4, 2, 4, -2, 4, -1, 4, 0, 4, 1, 4, 2, -2, 3, 0, 4, 2, 3, -2, -3, 0, -4, 2, -3];

    public byte[] Cur = [], Ref = [];
    public int Stride, MbSize, SearchParam, PredX, PredY;
    public MotionCost Cost;
    private const int MinX = 0, MinY = 0;
    private int _xMax, _yMax;
    private readonly int[] _predictors = new int[2 * 12];
    private int _count;

    // the current search
    private int _x0, _y0, _x1, _y1, _mbX, _mbY, _bestX, _bestY;
    private ulong _best;

    public void Init(int mbSize, int searchParam, int stride, int xMax, int yMax) =>
        (MbSize, SearchParam, Stride, _xMax, _yMax, PredX, PredY) = (mbSize, searchParam, stride, xMax, yMax, 0, 0);

    public void ClearPredictors() => _count = 0;
    public void AddPredictor(int x, int y) => (_predictors[2 * _count], _predictors[2 * _count++ + 1]) = (x, y);

    /// <summary>pred_x and pred_y from the predictors added so far, of which the first one is 0, 0.</summary>
    public void SetMedian()
    {
        var p = _predictors;
        (PredX, PredY) = _count switch
        {
            4 => (MathUtil.MidPred(p[2], p[4], p[6]), MathUtil.MidPred(p[3], p[5], p[7])),
            3 => (MathUtil.MidPred(0, p[2], p[4]), MathUtil.MidPred(0, p[3], p[5])),
            2 => (p[2], p[3]),
            _ => (0, 0),
        };
    }

    /// <summary>Sum of absolute differences of two blocks at the given positions of the arrays.</summary>
    public static ulong Sad(ReadOnlySpan<byte> a, int pa, ReadOnlySpan<byte> b, int pb, int stride, int w, int h)
    {
        ulong sum = 0;
        for (int y = 0; y < h; y++, pa += stride, pb += stride)
        {
            ReadOnlySpan<byte> r = a.Slice(pa, w), s = b.Slice(pb, w);
            int i = 0;
            if (Sse2.IsSupported)
            {
                for (; i <= w - 16; i += 16)
                {
                    var d = Sse2.SumAbsoluteDifferences(Vector128.Create(r.Slice(i, 16)), Vector128.Create(s.Slice(i, 16))).AsUInt64();
                    sum += d.ToScalar() + d.GetElement(1);
                }
                for (; i <= w - 8; i += 8)
                    sum += Sse2.SumAbsoluteDifferences(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(r.Slice(i, 8))).AsByte(), Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(i, 8))).AsByte()).AsUInt64().ToScalar();
            }
            for (; i < r.Length; i++) sum += (ulong)Math.Abs(r[i] - s[i]);
        }
        return sum;
    }

    /// <summary>The cost of a block with the vector (x, y) - (mbX, mbY).</summary>
    public ulong GetCost(int mbX, int mbY, int x, int y)
    {
        int n = MbSize, s = Stride;
        if (Cost == MotionCost.Sad) return Sad(Ref, x + y * s, Cur, mbX + mbY * s, s, n, n);
        int half = n / 2, x0 = MinX + half, x1 = _xMax - half, y0 = MinY + half, y1 = _yMax - half;
        int vx = x - mbX, vy = y - mbY;
        ulong penalty = (ulong)((Math.Abs(vx - PredX) + Math.Abs(vy - PredY)) * 64);
        mbX = Clip(mbX, x0, x1);
        mbY = Clip(mbY, y0, y1);
        if (Cost == MotionCost.SadOverlapped) return penalty + Sad(Ref, Clip(x, x0, x1) - half + (Clip(y, y0, y1) - half) * s, Cur, mbX - half + (mbY - half) * s, s, half + n * 3 / 2, half + n * 3 / 2);
        return penalty + Bilateral(mbX, mbY, x, y, x0, x1, y0, y1, half, half + n * 3 / 2);
    }

    /// <summary>get_sbad.</summary>
    public ulong GetBilateral(int mbX, int mbY, int x, int y)
    {
        ulong penalty = (ulong)((Math.Abs(x - mbX - PredX) + Math.Abs(y - mbY - PredY)) * 64);
        return penalty + Bilateral(Clip(mbX, MinX, _xMax), Clip(mbY, MinY, _yMax), x, y, MinX, _xMax, MinY, _yMax, 0, MbSize);
    }

    private ulong Bilateral(int mbX, int mbY, int x, int y, int x0, int x1, int y0, int y1, int before, int size)
    {
        int mx = Math.Min(mbX - x0, x1 - mbX), my = Math.Min(mbY - y0, y1 - mbY), vx = Clip(x - mbX, -mx, mx), vy = Clip(y - mbY, -my, my);
        return Sad(Cur, mbX + vx - before + (mbY + vy - before) * Stride, Ref, mbX - vx - before + (mbY - vy - before) * Stride, Stride, size, size);
    }

    private static int Clip(int v, int lo, int hi) => v < lo ? lo : v > hi ? hi : v;

    private void Test(int x, int y)
    {
        ulong c = GetCost(_mbX, _mbY, x, y);
        if (c < _best) (_best, _bestX, _bestY) = (c, x, y);
    }

    private void TestInside(int x, int y)
    {
        if (x >= _x0 && x <= _x1 && y >= _y0 && y <= _y1) Test(x, y);
    }

    private void TestPattern(ReadOnlySpan<sbyte> p, int x, int y, int step)
    {
        for (int i = 0; i < p.Length; i += 2) TestInside(x + p[i] * step, y + p[i + 1] * step);
    }

    /// <summary>Repeats a pattern around the best position until that does not move.</summary>
    private void Follow(ReadOnlySpan<sbyte> p)
    {
        int x, y;
        do
        {
            (x, y) = (_bestX, _bestY);
            TestPattern(p, x, y, 1);
        } while (x != _bestX || y != _bestY);
    }

    /// <summary>One of the searches ff_me_search_*; EPZS and UMH use the predictors, the others start at mv.</summary>
    public ulong Search(SearchMethod method, int mbX, int mbY, ref int mvX, ref int mvY)
    {
        (_mbX, _mbY, _bestX, _bestY) = (mbX, mbY, mvX, mvY);
        (_x0, _y0) = (Math.Max(MinX, mbX - SearchParam), Math.Max(MinY, mbY - SearchParam));
        (_x1, _y1) = (Math.Min(mbX + SearchParam, _xMax), Math.Min(mbY + SearchParam, _yMax));
        if (method is SearchMethod.Epzs or SearchMethod.Umh)
        {
            _best = ulong.MaxValue;
            TestInside(mbX + PredX, mbY + PredY);
            for (int i = 0; i < _count; i++) TestInside(mbX + _predictors[2 * i], mbY + _predictors[2 * i + 1]);
            if (method == SearchMethod.Epzs) Follow(SmallDiamond);
            else Umh();
        }
        else
        {
            if (method is not (SearchMethod.Exhaustive or SearchMethod.Diamond or SearchMethod.Hexagon)) (_bestX, _bestY) = (mbX, mbY);
            _best = GetCost(mbX, mbY, mbX, mbY);
            if (_best != 0)
                switch (method)
                {
                    case SearchMethod.Exhaustive:
                        for (int y = _y0; y <= _y1; y++)
                            for (int x = _x0; x <= _x1; x++) Test(x, y);
                        break;
                    case SearchMethod.Diamond:
                        Follow(LargeDiamond);
                        TestPattern(SmallDiamond, _bestX, _bestY, 1);
                        break;
                    case SearchMethod.Hexagon:
                        Follow(Hexagon);
                        TestPattern(SmallDiamond, _bestX, _bestY, 1);
                        break;
                    default:
                        Steps(method);
                        break;
                }
        }
        (mvX, mvY) = (_bestX, _bestY);
        return _best;
    }

    /// <summary>The searches with a step size that is halved.</summary>
    private void Steps(SearchMethod method)
    {
        int step = method == SearchMethod.FourStep ? 2 : (SearchParam + 1) / 2;
        bool first = method == SearchMethod.NewThreeStep, wait = method is SearchMethod.Tdls or SearchMethod.FourStep;
        do
        {
            int x = _bestX, y = _bestY;
            TestPattern(method == SearchMethod.Tdls ? SmallDiamond : Square, x, y, step);
            if (first)
            {
                TestPattern(Square, x, y, 1);
                if (x == _bestX && y == _bestY) return;
                if (Math.Abs(x - _bestX) <= 1 && Math.Abs(y - _bestY) <= 1)
                {
                    TestPattern(Square, _bestX, _bestY, 1);
                    return;
                }
                first = false;
            }
            if (!wait || x == _bestX && y == _bestY) step >>= 1;
        } while (step > 0);
    }

    private void Umh()
    {
        int x = _bestX, y = _bestY;
        for (int d = 1; d <= SearchParam; d += 2)
        {
            TestInside(x - d, y);
            TestInside(x + d, y);
            if (d > SearchParam / 2) continue;
            TestInside(x, y - d);
            TestInside(x, y + d);
        }
        int endX = Math.Min(_bestX + 2, _x1), endY = Math.Min(_bestY + 2, _y1);
        for (y = Math.Max(_y0, _bestY - 2); y <= endY; y++)
            for (x = Math.Max(_x0, _bestX - 2); x <= endX; x++) TestInside(x, y);
        (x, y) = (_bestX, _bestY);
        for (int d = 1; d <= SearchParam / 4; d++) TestPattern(LargeHexagon, x, y, d);
        Follow(Hexagon);
        TestPattern(SmallDiamond, _bestX, _bestY, 1);
    }

    /// <summary>The predictors and the search of EPZS. The tables hold x, y for two directions per block: this frame and the two before.</summary>
    public void SearchEpzs(int[][] tables, int columns, int rows, int mbX, int mbY, int direction, int log2, ref int mvX, ref int mvY)
    {
        int i = mbX + mbY * columns;
        int[] now = tables[0], last = tables[1], older = tables[2];
        ClearPredictors();
        AddPredictor(0, 0);
        if (mbX > 0) From(now, i - 1);
        if (mbY > 0) From(now, i - columns);
        if (mbY > 0 && mbX + 1 < columns) From(now, i - columns + 1);
        SetMedian();
        From(last, i);
        int at = 4 * i + 2 * direction;
        AddPredictor(2 * last[at] - older[at], 2 * last[at + 1] - older[at + 1]);
        if (mbX > 0) From(last, i - 1);
        if (mbY > 0) From(last, i - columns);
        if (mbX + 1 < columns) From(last, i + 1);
        if (mbY + 1 < rows) From(last, i + columns);
        Search(SearchMethod.Epzs, mbX << log2, mbY << log2, ref mvX, ref mvY);
        (now[at], now[at + 1]) = (mvX - (mbX << log2), mvY - (mbY << log2));

        void From(int[] t, int block) => AddPredictor(t[4 * block + 2 * direction], t[4 * block + 2 * direction + 1]);
    }

    /// <summary>The predictors and the search of UMH from the vectors of this frame.</summary>
    public void SearchUmh(int[] table, int columns, int mbX, int mbY, int direction, int log2, ref int mvX, ref int mvY)
    {
        int i = mbX + mbY * columns, at = 4 * i + 2 * direction;
        ClearPredictors();
        AddPredictor(0, 0);
        if (mbX > 0) From(i - 1);
        if (mbY > 0)
        {
            From(i - columns);
            if (mbX + 1 < columns) From(i - columns + 1);
            else if (mbX > 0) From(i - columns - 1);
        }
        SetMedian();
        Search(SearchMethod.Umh, mbX << log2, mbY << log2, ref mvX, ref mvY);
        (table[at], table[at + 1]) = (mvX - (mbX << log2), mvY - (mbY << log2));

        void From(int block) => AddPredictor(table[4 * block + 2 * direction], table[4 * block + 2 * direction + 1]);
    }

    /// <summary>Copies a plane without padding.</summary>
    public static void Load(Frame f, int plane, int w, int h, byte[] d)
    {
        for (int y = 0; y < h; y++) f.Row(plane, y, w).CopyTo(d.AsSpan(y * w));
    }
}

/// <summary>AVMotionVector.</summary>
internal static class MotionVectors
{
    public const int SideDataType = 8, Size = 40;

    public static void Write(Span<byte> d, int source, int size, int srcX, int srcY, int dstX, int dstY)
    {
        BinaryPrimitives.WriteInt32LittleEndian(d, source);
        (d[4], d[5]) = ((byte)size, (byte)size);
        BinaryPrimitives.WriteInt16LittleEndian(d[6..], (short)srcX);
        BinaryPrimitives.WriteInt16LittleEndian(d[8..], (short)srcY);
        BinaryPrimitives.WriteInt16LittleEndian(d[10..], (short)dstX);
        BinaryPrimitives.WriteInt16LittleEndian(d[12..], (short)dstY);
    }
}

public sealed class MEstimateFilter : VideoFilter
{
    private readonly MotionEstimator _me = new();
    private readonly int[][] _tables = new int[3][];
    private readonly byte[][] _luma = [[], [], []];
    private Frame? _held;
    private SearchMethod _method;
    private int _log2, _columns, _rows;

    protected internal override void ConfigureInput(Link l)
    {
        _method = (SearchMethod)Options.I("method");
        _log2 = CeilLog2(Options.I("mb_size"));
        (_columns, _rows) = _log2 > 30 ? (0, 0) : (l.Width >> _log2, l.Height >> _log2);
        if (_columns * _rows == 0) throw Invalid("the frame is smaller than a block");
        for (int i = 0; i < 3; i++) (_tables[i], _luma[i]) = (new int[4 * _columns * _rows], new byte[l.Width * l.Height]);
        _me.Init(1 << _log2, Options.I("search_param"), l.Width, _columns - 1 << _log2, _rows - 1 << _log2);
    }

    internal static int CeilLog2(int v) => v <= 1 ? 0 : 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)v - 1);

    protected override void OnFrame(int pad, Frame f)
    {
        if (f.Pts == FFConst.NoPts)
        {
            Send(0, f);
            return;
        }
        Advance(f);
    }

    protected override void OnEof(int pad, long pts)
    {
        if (_held is not null) Advance(null);
        base.OnEof(pad, pts);
    }

    /// <summary>Searches the held frame in the one before it (the first frame: in itself) and in the new one.</summary>
    private void Advance(Frame? f)
    {
        (_luma[0], _luma[1], _luma[2]) = (_luma[1], _luma[2], _luma[0]);
        if (f is not null) MotionEstimator.Load(f, 0, In.Width, In.Height, _luma[2]);
        _tables[1].CopyTo(_tables[2], 0);
        _tables[0].CopyTo(_tables[1], 0);
        var o = _held;
        _held = f;
        if (o is null)
        {
            _luma[2].CopyTo(_luma[1], 0);
            return;
        }
        int directions = f is null ? 1 : 2, at = 0, half = _me.MbSize >> 1;
        var data = new byte[directions * _columns * _rows * MotionVectors.Size];
        _me.Cur = _luma[1];
        for (int d = 0; d < directions; d++)
        {
            _me.Ref = _luma[2 * d];
            for (int mbY = 0; mbY < _rows; mbY++)
                for (int mbX = 0; mbX < _columns; mbX++, at += MotionVectors.Size)
                {
                    int x = mbX << _log2, y = mbY << _log2, vx = x, vy = y;
                    if (_method == SearchMethod.Epzs) _me.SearchEpzs(_tables, _columns, _rows, mbX, mbY, d, _log2, ref vx, ref vy);
                    else if (_method == SearchMethod.Umh) _me.SearchUmh(_tables[0], _columns, mbX, mbY, d, _log2, ref vx, ref vy);
                    else _me.Search(_method, x, y, ref vx, ref vy);
                    MotionVectors.Write(data.AsSpan(at), d != 0 ? 1 : -1, _me.MbSize, vx + half, vy + half, x + half, y + half);
                }
        }
        (o.SideData ??= []).Add(new SideData(MotionVectors.SideDataType, data));
        Send(0, o);
    }

    public override void Dispose()
    {
        _held?.Dispose();
        base.Dispose();
    }
}

public sealed class CodecViewFilter : VideoFilter
{
    private readonly QpTable _table = new();
    private int _mv, _types, _frames;
    private bool _qp, _block;

    protected internal override void Init()
    {
        (_mv, _types, _frames) = (Options.I("mv"), Options.I("mv_type"), Options.I("frame_type"));
        (_qp, _block) = (Options.B("qp"), Options.B("block"));
    }

    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        int w = f.Width, h = f.Height;
        if (_qp)
        {
            _table.Extract(f);
            for (int y = 0; _table.Valid && y < PlaneH(In, 1); y++)
            {
                Span<byte> u = f.Row(1, y, PlaneW(In, 1)), v = f.Row(2, y, PlaneW(In, 1));
                for (int x = 0; x < u.Length; x++) u[x] = v[x] = (byte)(_table.Get(x >> 3, y >> 3) * 128 / 31);
            }
        }
        if (_block && f.SideData?.Find(static s => s.Type == QpTable.SideDataType)?.Data is { } par) DrawBlocks(f, par);
        if ((_mv | _types) != 0 && f.SideData?.Find(static s => s.Type == MotionVectors.SideDataType)?.Data is { } mvs)
        {
            bool isI = (_frames & 1) != 0 && f.PictureType == PictureType.I, isP = (_frames & 2) != 0 && f.PictureType == PictureType.P, isB = (_frames & 4) != 0 && f.PictureType == PictureType.B;
            for (int i = 0; i + MotionVectors.Size <= mvs.Length; i += MotionVectors.Size)
            {
                var m = mvs.AsSpan(i, MotionVectors.Size);
                bool back = BinaryPrimitives.ReadInt32LittleEndian(m) > 0, draw;
                if (_types != 0)
                {
                    bool fp = !back && (_types & 1) != 0, bp = back && (_types & 2) != 0;
                    draw = _frames == 0 && (fp || bp) || (isI || isB) && (fp || bp) || isP && fp;
                }
                else draw = !back && ((_mv & 1) != 0 && f.PictureType == PictureType.P || (_mv & 2) != 0 && f.PictureType == PictureType.B) || back && (_mv & 4) != 0 && f.PictureType == PictureType.B;
                if (!draw) continue;
                int sx = BinaryPrimitives.ReadInt16LittleEndian(m[6..]), sy = BinaryPrimitives.ReadInt16LittleEndian(m[8..]), dx = BinaryPrimitives.ReadInt16LittleEndian(m[10..]), dy = BinaryPrimitives.ReadInt16LittleEndian(m[12..]);
                if (back) DrawArrow(f, sx, sy, dx, dy, w, h);
                else DrawArrow(f, dx, dy, sx, sy, w, h);
            }
        }
        Send(0, f);
    }

    private static void DrawBlocks(Frame f, byte[] par)
    {
        int blocks = BinaryPrimitives.ReadInt32LittleEndian(par), at = (int)BinaryPrimitives.ReadInt64LittleEndian(par.AsSpan(8)), size = (int)BinaryPrimitives.ReadInt64LittleEndian(par.AsSpan(16));
        for (int i = 0; i < blocks; i++)
        {
            var b = par.AsSpan(at + i * size, 16);
            long bx = BinaryPrimitives.ReadInt32LittleEndian(b), by = BinaryPrimitives.ReadInt32LittleEndian(b[4..]);
            int x0 = (int)Math.Max(bx, 0), y0 = (int)Math.Max(by, 0);
            int x1 = (int)Math.Min(bx + BinaryPrimitives.ReadInt32LittleEndian(b[8..]), f.Width), y1 = (int)Math.Min(by + BinaryPrimitives.ReadInt32LittleEndian(b[12..]), f.Height);
            if (x1 <= x0 || y1 <= y0) continue;
            f.Row(0, y0, x1)[x0..].Fill(100);
            for (int y = y0; y < y1; y++)
            {
                var r = f.Row(0, y, x1);
                r[x0] = r[x1 - 1] = 100;
            }
        }
    }

    private static void DrawArrow(Frame f, int sx, int sy, int ex, int ey, int w, int h)
    {
        (sx, sy, ex, ey) = (Math.Clamp(sx, -100, w + 100), Math.Clamp(sy, -100, h + 100), Math.Clamp(ex, -100, w + 100), Math.Clamp(ey, -100, h + 100));
        int dx = ex - sx, dy = ey - sy;
        if (dx * dx + dy * dy > 9)
        {
            int rx = dx + dy, ry = -dx + dy, length = (int)Math.Sqrt(rx * (long)rx + ry * (long)ry << 8);
            rx = RoundedDiv(rx * 48, length);
            ry = RoundedDiv(ry * 48, length);
            DrawLine(f, sx, sy, sx + rx, sy + ry, w, h);
            DrawLine(f, sx, sy, sx - ry, sy + rx, w, h);
        }
        DrawLine(f, sx, sy, ex, ey, w, h);
    }

    private static int RoundedDiv(int a, int b) => (a >= 0 ? a + (b >> 1) : a - (b >> 1)) / b;

    private static bool ClipLine(ref int sx, ref int sy, ref int ex, ref int ey, int max)
    {
        if (sx > ex) return ClipLine(ref ex, ref ey, ref sx, ref sy, max);
        if (sx < 0)
        {
            if (ex < 0) return true;
            sy = (int)(ey + (sy - ey) * (long)ex / (ex - sx));
            sx = 0;
        }
        if (ex > max)
        {
            if (sx > max) return true;
            ey = (int)(sy + (ey - sy) * (long)(max - sx) / (ex - sx));
            ex = max;
        }
        return false;
    }

    private static void DrawLine(Frame f, int sx, int sy, int ex, int ey, int w, int h)
    {
        const int Color = 100;
        if (ClipLine(ref sx, ref sy, ref ex, ref ey, w - 1) || ClipLine(ref sy, ref sx, ref ey, ref ex, h - 1)) return;
        (sx, sy, ex, ey) = (Math.Clamp(sx, 0, w - 1), Math.Clamp(sy, 0, h - 1), Math.Clamp(ex, 0, w - 1), Math.Clamp(ey, 0, h - 1));
        Add(sx, sy, Color);
        bool wide = Math.Abs(ex - sx) > Math.Abs(ey - sy);
        if (wide ? sx > ex : sy > ey) (sx, sy, ex, ey) = (ex, ey, sx, sy);
        ex -= sx;
        ey -= sy;
        int length = wide ? ex : ey, slope = length == 0 ? 0 : (wide ? ey : ex) * 65536 / length;
        for (int i = 0; i <= length; i++)
        {
            int j = i * slope >> 16, fr = i * slope & 0xffff;
            if (wide)
            {
                Add(sx + i, sy + j, Color * (0x10000 - fr) >> 16);
                if (fr != 0) Add(sx + i, sy + j + 1, Color * fr >> 16);
            }
            else
            {
                Add(sx + j, sy + i, Color * (0x10000 - fr) >> 16);
                if (fr != 0) Add(sx + j + 1, sy + i, Color * fr >> 16);
            }
        }

        void Add(int x, int y, int v) => f.Row(0, y, w)[x] += (byte)v;
    }
}
