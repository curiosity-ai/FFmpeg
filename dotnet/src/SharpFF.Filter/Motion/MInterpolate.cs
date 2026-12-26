// Port of libavfilter/vf_minterpolate.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>Frame rate conversion with motion compensation, blending or duplication.</summary>
public sealed class MInterpolateFilter : VideoFilter
{
    private sealed class Block
    {
        public int X, Y, Cluster;
        public ulong Cost;
        public bool Split;
        public Block[]? Subs;
    }

    private const int Entries = 32, Clusters = 128, AlphaMax = 1024;

    private static ReadOnlySpan<byte> Window32 =>
    [
        0, 0, 0, 0, 4, 4, 4, 4, 4, 4, 4, 4, 8, 8, 8, 8, 8, 8, 8, 8, 4, 4, 4, 4, 4, 4, 4, 4, 0, 0, 0, 0,
        0, 4, 4, 4, 8, 8, 8, 12, 12, 16, 16, 16, 20, 20, 20, 24, 24, 20, 20, 20, 16, 16, 16, 12, 12, 8, 8, 8, 4, 4, 4, 0,
        0, 4, 8, 8, 12, 12, 16, 20, 20, 24, 28, 28, 32, 32, 36, 40, 40, 36, 32, 32, 28, 28, 24, 20, 20, 16, 12, 12, 8, 8, 4, 0,
        0, 4, 8, 12, 16, 20, 24, 28, 28, 32, 36, 40, 44, 48, 52, 56, 56, 52, 48, 44, 40, 36, 32, 28, 28, 24, 20, 16, 12, 8, 4, 0,
        4, 8, 12, 16, 20, 24, 28, 32, 40, 44, 48, 52, 56, 60, 64, 68, 68, 64, 60, 56, 52, 48, 44, 40, 32, 28, 24, 20, 16, 12, 8, 4,
        4, 8, 12, 20, 24, 32, 36, 40, 48, 52, 56, 64, 68, 76, 80, 84, 84, 80, 76, 68, 64, 56, 52, 48, 40, 36, 32, 24, 20, 12, 8, 4,
        4, 8, 16, 24, 28, 36, 44, 48, 56, 60, 68, 76, 80, 88, 96, 100, 100, 96, 88, 80, 76, 68, 60, 56, 48, 44, 36, 28, 24, 16, 8, 4,
        4, 12, 20, 28, 32, 40, 48, 56, 64, 72, 80, 88, 92, 100, 108, 116, 116, 108, 100, 92, 88, 80, 72, 64, 56, 48, 40, 32, 28, 20, 12, 4,
        4, 12, 20, 28, 40, 48, 56, 64, 72, 80, 88, 96, 108, 116, 124, 132, 132, 124, 116, 108, 96, 88, 80, 72, 64, 56, 48, 40, 28, 20, 12, 4,
        4, 16, 24, 32, 44, 52, 60, 72, 80, 92, 100, 108, 120, 128, 136, 148, 148, 136, 128, 120, 108, 100, 92, 80, 72, 60, 52, 44, 32, 24, 16, 4,
        4, 16, 28, 36, 48, 56, 68, 80, 88, 100, 112, 120, 132, 140, 152, 164, 164, 152, 140, 132, 120, 112, 100, 88, 80, 68, 56, 48, 36, 28, 16, 4,
        4, 16, 28, 40, 52, 64, 76, 88, 96, 108, 120, 132, 144, 156, 168, 180, 180, 168, 156, 144, 132, 120, 108, 96, 88, 76, 64, 52, 40, 28, 16, 4,
        8, 20, 32, 44, 56, 68, 80, 92, 108, 120, 132, 144, 156, 168, 180, 192, 192, 180, 168, 156, 144, 132, 120, 108, 92, 80, 68, 56, 44, 32, 20, 8,
        8, 20, 32, 48, 60, 76, 88, 100, 116, 128, 140, 156, 168, 184, 196, 208, 208, 196, 184, 168, 156, 140, 128, 116, 100, 88, 76, 60, 48, 32, 20, 8,
        8, 20, 36, 52, 64, 80, 96, 108, 124, 136, 152, 168, 180, 196, 212, 224, 224, 212, 196, 180, 168, 152, 136, 124, 108, 96, 80, 64, 52, 36, 20, 8,
        8, 24, 40, 56, 68, 84, 100, 116, 132, 148, 164, 180, 192, 208, 224, 240, 240, 224, 208, 192, 180, 164, 148, 132, 116, 100, 84, 68, 56, 40, 24, 8,
        8, 24, 40, 56, 68, 84, 100, 116, 132, 148, 164, 180, 192, 208, 224, 240, 240, 224, 208, 192, 180, 164, 148, 132, 116, 100, 84, 68, 56, 40, 24, 8,
        8, 20, 36, 52, 64, 80, 96, 108, 124, 136, 152, 168, 180, 196, 212, 224, 224, 212, 196, 180, 168, 152, 136, 124, 108, 96, 80, 64, 52, 36, 20, 8,
        8, 20, 32, 48, 60, 76, 88, 100, 116, 128, 140, 156, 168, 184, 196, 208, 208, 196, 184, 168, 156, 140, 128, 116, 100, 88, 76, 60, 48, 32, 20, 8,
        8, 20, 32, 44, 56, 68, 80, 92, 108, 120, 132, 144, 156, 168, 180, 192, 192, 180, 168, 156, 144, 132, 120, 108, 92, 80, 68, 56, 44, 32, 20, 8,
        4, 16, 28, 40, 52, 64, 76, 88, 96, 108, 120, 132, 144, 156, 168, 180, 180, 168, 156, 144, 132, 120, 108, 96, 88, 76, 64, 52, 40, 28, 16, 4,
        4, 16, 28, 36, 48, 56, 68, 80, 88, 100, 112, 120, 132, 140, 152, 164, 164, 152, 140, 132, 120, 112, 100, 88, 80, 68, 56, 48, 36, 28, 16, 4,
        4, 16, 24, 32, 44, 52, 60, 72, 80, 92, 100, 108, 120, 128, 136, 148, 148, 136, 128, 120, 108, 100, 92, 80, 72, 60, 52, 44, 32, 24, 16, 4,
        4, 12, 20, 28, 40, 48, 56, 64, 72, 80, 88, 96, 108, 116, 124, 132, 132, 124, 116, 108, 96, 88, 80, 72, 64, 56, 48, 40, 28, 20, 12, 4,
        4, 12, 20, 28, 32, 40, 48, 56, 64, 72, 80, 88, 92, 100, 108, 116, 116, 108, 100, 92, 88, 80, 72, 64, 56, 48, 40, 32, 28, 20, 12, 4,
        4, 8, 16, 24, 28, 36, 44, 48, 56, 60, 68, 76, 80, 88, 96, 100, 100, 96, 88, 80, 76, 68, 60, 56, 48, 44, 36, 28, 24, 16, 8, 4,
        4, 8, 12, 20, 24, 32, 36, 40, 48, 52, 56, 64, 68, 76, 80, 84, 84, 80, 76, 68, 64, 56, 52, 48, 40, 36, 32, 24, 20, 12, 8, 4,
        4, 8, 12, 16, 20, 24, 28, 32, 40, 44, 48, 52, 56, 60, 64, 68, 68, 64, 60, 56, 52, 48, 44, 40, 32, 28, 24, 20, 16, 12, 8, 4,
        0, 4, 8, 12, 16, 20, 24, 28, 28, 32, 36, 40, 44, 48, 52, 56, 56, 52, 48, 44, 40, 36, 32, 28, 28, 24, 20, 16, 12, 8, 4, 0,
        0, 4, 8, 8, 12, 12, 16, 20, 20, 24, 28, 28, 32, 32, 36, 40, 40, 36, 32, 32, 28, 28, 24, 20, 20, 16, 12, 12, 8, 8, 4, 0,
        0, 4, 4, 4, 8, 8, 8, 12, 12, 16, 16, 16, 20, 20, 20, 24, 24, 20, 20, 20, 16, 16, 16, 12, 12, 8, 8, 8, 4, 4, 4, 0,
        0, 0, 0, 0, 4, 4, 4, 4, 4, 4, 4, 4, 8, 8, 8, 8, 8, 8, 8, 8, 4, 4, 4, 4, 4, 4, 4, 4, 0, 0, 0, 0,
    ];

    private static ReadOnlySpan<byte> Window16 =>
    [
        0, 4, 4, 8, 8, 12, 12, 16, 16, 12, 12, 8, 8, 4, 4, 0, 4, 8, 16, 20, 28, 32, 40, 44, 44, 40, 32, 28, 20, 16, 8, 4,
        4, 16, 24, 36, 44, 56, 64, 76, 76, 64, 56, 44, 36, 24, 16, 4, 8, 20, 36, 48, 64, 76, 92, 104, 104, 92, 76, 64, 48, 36, 20, 8,
        8, 28, 44, 64, 80, 100, 116, 136, 136, 116, 100, 80, 64, 44, 28, 8, 12, 32, 56, 76, 100, 120, 144, 164, 164, 144, 120, 100, 76, 56, 32, 12,
        12, 40, 64, 92, 116, 144, 168, 196, 196, 168, 144, 116, 92, 64, 40, 12, 16, 44, 76, 104, 136, 164, 196, 224, 224, 196, 164, 136, 104, 76, 44, 16,
        16, 44, 76, 104, 136, 164, 196, 224, 224, 196, 164, 136, 104, 76, 44, 16, 12, 40, 64, 92, 116, 144, 168, 196, 196, 168, 144, 116, 92, 64, 40, 12,
        12, 32, 56, 76, 100, 120, 144, 164, 164, 144, 120, 100, 76, 56, 32, 12, 8, 28, 44, 64, 80, 100, 116, 136, 136, 116, 100, 80, 64, 44, 28, 8,
        8, 20, 36, 48, 64, 76, 92, 104, 104, 92, 76, 64, 48, 36, 20, 8, 4, 16, 24, 36, 44, 56, 64, 76, 76, 64, 56, 44, 36, 24, 16, 4,
        4, 8, 16, 20, 28, 32, 40, 44, 44, 40, 32, 28, 20, 16, 8, 4, 0, 4, 4, 8, 8, 12, 12, 16, 16, 12, 12, 8, 8, 4, 4, 0,
    ];

    private static ReadOnlySpan<byte> Window8 =>
    [
        4, 12, 20, 28, 28, 20, 12, 4, 12, 36, 60, 84, 84, 60, 36, 12, 20, 60, 100, 140, 140, 100, 60, 20, 28, 84, 140, 196, 196, 140, 84, 28,
        28, 84, 140, 196, 196, 140, 84, 28, 20, 60, 100, 140, 140, 100, 60, 20, 12, 36, 60, 84, 84, 60, 36, 12, 4, 12, 20, 28, 28, 20, 12, 4,
    ];

    private static ReadOnlySpan<byte> Window4 =>
    [
        16, 48, 48, 16, 48, 144, 144, 48, 48, 144, 144, 48, 16, 48, 48, 16,
    ];

    private readonly MotionEstimator _me = new();
    private int _mode, _log2, _size, _columns, _rows, _planes, _width, _height, _chromaW, _chromaH;
    private bool _adaptive, _bilateral, _variable, _detect, _changed;
    private SearchMethod _method;
    private double _threshold, _lastMafd;
    private Rational _rate;
    private long _outPts;
    // the four latest frames: planes without padding, time stamps, vectors of both directions
    private readonly byte[][][] _data = new byte[4][][];
    private readonly long[] _pts = new long[4];
    private int _filled;
    private readonly int[][] _vectors = new int[4][], _tables = new int[3][];
    private Block[] _blocks = [];
    private readonly (long X, long Y, int Count)[] _clusters = new (long, long, int)[Clusters];
    /// <summary>Per pixel up to 32 references: vector x and y (16 bits each), weight and, as the highest bit, the frame.</summary>
    private ulong[] _refs = [];
    private byte[] _refCount = [];

    protected internal override void ConfigureInput(Link l)
    {
        (_mode, _method, _adaptive, _bilateral) = (Options.I("mi_mode"), (SearchMethod)Options.I("me"), Options.I("mc_mode") == 1, Options.I("me_mode") == 1);
        (_variable, _detect, _threshold) = (Options.B("vsbmc"), Options.I("scd") == 1, Options.D("scd_threshold"));
        _log2 = MEstimateFilter.CeilLog2(Options.I("mb_size"));
        (_size, _width, _height, _planes) = (1 << _log2, l.Width, l.Height, l.Desc.PlaneCount);
        (_chromaW, _chromaH) = (l.Desc.Log2ChromaW, l.Desc.Log2ChromaH);
        (_columns, _rows) = (l.Width >> _log2, l.Height >> _log2);
        int n = _columns * _rows, pixels = l.Width * l.Height;
        for (int i = 0; i < 4; i++)
        {
            _data[i] = new byte[_planes][];
            for (int p = 0; p < _planes; p++) _data[i][p] = new byte[PlaneW(l, p) * PlaneH(l, p)];
            _vectors[i] = new int[4 * n];
        }
        if (_mode != 2) return;
        if (_columns < 2 || _rows < 2) throw Invalid("Height or width < 2 blocks");
        _me.Init(_size, Options.I("search_param"), l.Width, _columns - 1 << _log2, _rows - 1 << _log2);
        _me.Cost = _bilateral ? MotionCost.BilateralOverlapped : MotionCost.SadOverlapped;
        for (int i = 0; i < 3; i++) _tables[i] = new int[4 * n];
        _blocks = new Block[n];
        for (int i = 0; i < n; i++) _blocks[i] = new();
        _refs = new ulong[pixels * Entries];
        _refCount = new byte[pixels];
    }

    protected internal override void ConfigureOutput(Link o)
    {
        _rate = ParseUtils.VideoRate(Options.Str("fps"));
        o.FrameRate = _rate;
        o.TimeBase = new(_rate.Den, _rate.Num);
        (o.Width, o.Height) = (_width, _height);
    }

    /// <summary>search_mv.</summary>
    private void SearchBlock(int[] vectors, int mbX, int mbY, int direction)
    {
        int x = mbX << _log2, y = mbY << _log2, vx = x, vy = y;
        if (_method == SearchMethod.Epzs) _me.SearchEpzs(_tables, _columns, _rows, mbX, mbY, direction, _log2, ref vx, ref vy);
        else if (_method == SearchMethod.Umh) _me.SearchUmh(vectors, _columns, mbX, mbY, direction, _log2, ref vx, ref vy);
        else _me.Search(_method, x, y, ref vx, ref vy);
        int at = 4 * (mbX + mbY * _columns) + 2 * direction;
        (vectors[at], vectors[at + 1]) = (vx - x, vy - y);
    }

    /// <summary>inject_frame.</summary>
    private void Inject(Frame f)
    {
        var (d, v) = (_data[0], _vectors[0]);
        for (int i = 0; i < 3; i++) (_data[i], _vectors[i], _pts[i]) = (_data[i + 1], _vectors[i + 1], _pts[i + 1]);
        (_data[3], _vectors[3], _pts[3]) = (d, v, f.Pts);
        for (int p = 0; p < _planes; p++) MotionEstimator.Load(f, p, PlaneW(In, p), PlaneH(In, p), d[p]);
        _filled = Math.Min(_filled + 1, 4);
        if (_mode != 2) return;
        if (_method == SearchMethod.Epzs)
        {
            _tables[1].CopyTo(_tables[2], 0);
            _tables[0].CopyTo(_tables[1], 0);
        }
        if (!_bilateral)
        {
            if (_filled < 3) return;
            _me.Cur = _data[2][0];
            for (int direction = 0; direction < 2; direction++)
            {
                _me.Ref = _data[direction != 0 ? 3 : 1][0];
                for (int y = 0; y < _rows; y++)
                    for (int x = 0; x < _columns; x++) SearchBlock(_vectors[2], x, y, direction);
            }
            return;
        }
        if (_filled < 4) return;
        (_me.Cur, _me.Ref) = (_data[1][0], _data[2][0]);
        var vectors = _vectors[0]; // free in this mode
        Array.Clear(vectors);
        for (int y = 0; y < _rows; y++)
            for (int x = 0; x < _columns; x++)
            {
                SearchBlock(vectors, x, y, 0);
                int i = x + y * _columns;
                var b = _blocks[i];
                (b.X, b.Y, b.Cluster, b.Split) = (vectors[4 * i], vectors[4 * i + 1], 0, false);
            }
        if (_adaptive)
            for (int y = 0; y < _rows; y++)
                for (int x = 0; x < _columns; x++)
                {
                    var b = _blocks[x + y * _columns];
                    int bx = x << _log2, by = y << _log2;
                    b.Cost = _me.GetBilateral(bx, by, bx + b.X, by + b.Y);
                }
        if (!_variable) return;
        Array.Clear(_clusters);
        _clusters[0].Count = _blocks.Length;
        foreach (var b in _blocks)
        {
            _clusters[0].X += b.X;
            _clusters[0].Y += b.Y;
        }
        FindClusters();
    }

    /// <summary>cluster_mvs.</summary>
    private void FindClusters()
    {
        bool changed;
        int max = 0;
        do
        {
            changed = false;
            for (int my = 0; my < _rows; my++)
                for (int mx = 0; mx < _columns; mx++)
                {
                    var b = _blocks[mx + my * _columns];
                    ref var cluster = ref _clusters[b.Cluster];
                    int c = b.Cluster;
                    if (cluster.Count < 2 || Math.Abs((int)(cluster.X / cluster.Count) - b.X) <= 4 && Math.Abs((int)(cluster.Y / cluster.Count) - b.Y) <= 4) continue;
                    for (int d = 1; d < 5; d++)
                        for (int y = Math.Max(my - d, 0); y < Math.Min(my + d + 1, _rows); y++)
                            for (int x = Math.Max(mx - d, 0); x < Math.Min(mx + d + 1, _columns); x++)
                            {
                                int other = _blocks[x + y * _columns].Cluster;
                                if (other > b.Cluster && (other < c || c == b.Cluster)) c = other;
                            }
                    if (c == b.Cluster) c = max + 1;
                    if (c >= Clusters) continue;
                    ref var next = ref _clusters[c];
                    next = (next.X + b.X, next.Y + b.Y, next.Count + 1);
                    cluster = (cluster.X - b.X, cluster.Y - b.Y, cluster.Count - 1);
                    max = Math.Max(max, c);
                    b.Cluster = c;
                    changed = true;
                }
        } while (changed);

        // blocks at a boundary between clusters
        for (int my = 1; my < _rows - 1; my++)
            for (int mx = 1; mx < _columns - 1; mx++)
            {
                int i = mx + my * _columns, c = _blocks[i].Cluster;
                // neighbours in the order of the C loops: above, left, right, below
                for (int k = 0; k < 4; k++)
                {
                    int step = k switch { 0 => -_columns, 1 => -1, 2 => 1, _ => _columns };
                    if (c != _blocks[i + step].Cluster && c == _blocks[i - step].Cluster) Split(_blocks[i], mx << _log2, my << _log2, _log2);
                }
            }
    }

    /// <summary>var_size_bme.</summary>
    private void Split(Block b, int bx, int by, int n)
    {
        var (size, range) = (_me.MbSize, _me.SearchParam);
        _me.MbSize = 1 << n;
        ulong old = _me.GetCost(bx, by, bx + b.X, by + b.Y);
        _me.MbSize = size;
        b.Split = false;
        if (old == 0) return;
        b.Subs ??= [new(), new(), new(), new()];
        for (int i = 0; i < 4; i++)
        {
            var s = b.Subs[i];
            int x = bx + b.X, y = by + b.Y, vx = x, vy = y;
            (_me.MbSize, _me.SearchParam, _me.PredX, _me.PredY) = (1 << n - 1, 2, b.X, b.Y);
            ulong cost = _me.Search(SearchMethod.Diamond, x, y, ref vx, ref vy);
            (_me.MbSize, _me.SearchParam) = (size, range);
            if (cost >= old / 4) return;
            (s.X, s.Y) = (vx - bx, vy - by);
            if (n > 1) Split(s, bx + ((i & 1) << n - 1), by + ((i >> 1) << n - 1), n - 1);
            else s.Split = false;
        }
        b.Split = true;
    }

    private bool IsSceneChange()
    {
        if (!_detect) return false;
        ulong sad = MotionEstimator.Sad(_data[1][0], 0, _data[2][0], 0, _width, _width, _height);
        double mafd = sad * 100.0 / (_height * _width) / 256, diff = Math.Abs(mafd - _lastMafd);
        _lastMafd = mafd;
        return Math.Clamp((float)Math.Min(mafd, diff), 0f, 100f) >= _threshold;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (f.Pts == FFConst.NoPts)
        {
            Send(0, f);
            return;
        }
        if (_filled == 0 || f.Pts < _pts[3]) _outPts = MathUtil.RescaleQ(f.Pts, In.TimeBase, Out.TimeBase);
        if (_filled == 0) Inject(f);
        Inject(f);
        if (_filled == 4)
        {
            _changed = IsSceneChange();
            while (MathUtil.CompareTs(_outPts, Out.TimeBase, _pts[2], In.TimeBase) <= 0)
            {
                var o = NewLike(f);
                o.Pts = _outPts++;
                o.Duration = 1;
                Interpolate(o);
                Send(0, o);
            }
        }
        Graph.Recycle(f);
    }

    private void CopyFrom(int index, Frame o)
    {
        for (int p = 0; p < _planes; p++)
        {
            int w = PlaneW(In, p), h = PlaneH(In, p);
            for (int y = 0; y < h; y++) _data[index][p].AsSpan(y * w, w).CopyTo(o.Row(p, y, w));
        }
    }

    private void Interpolate(Frame o)
    {
        long pts = MathUtil.Rescale(o.Pts, (long)AlphaMax * Out.TimeBase.Num * In.TimeBase.Den, (long)Out.TimeBase.Den * In.TimeBase.Num);
        int alpha = _pts[2] > _pts[1] ? Math.Clamp((int)((pts - _pts[1] * AlphaMax) / (_pts[2] - _pts[1])), 0, AlphaMax) : 0;
        if (alpha is 0 or AlphaMax || _changed || _mode == 0) CopyFrom(alpha > AlphaMax / 2 ? 2 : 1, o);
        else if (_mode == 1) Blend(o, alpha);
        else
        {
            Array.Clear(_refCount);
            if (!_bilateral) CollectBidirectional(alpha);
            else
                for (int y = 0; y < _rows; y++)
                    for (int x = 0; x < _columns; x++)
                    {
                        var b = _blocks[x + y * _columns];
                        if (b.Split) CollectSplit(b, x << _log2, y << _log2, _log2, alpha);
                        CollectBilateral(b, x, y, alpha);
                    }
            for (int p = 0; p < _planes; p++) Render(o, p, alpha);
        }
    }

    private void Blend(Frame o, int alpha)
    {
        for (int p = 0; p < _planes; p++)
        {
            int w = PlaneW(In, p), h = PlaneH(In, p);
            for (int y = 0; y < h; y++)
            {
                ReadOnlySpan<byte> a = _data[1][p].AsSpan(y * w, w), b = _data[2][p].AsSpan(y * w, w);
                var d = o.Row(p, y, w);
                int x = 0;
                if (Avx2.IsSupported)
                {
                    // sums need 19 bits: signed 32-bit pairs
                    var weights = Vector256.Create((AlphaMax - alpha) | alpha << 16).AsInt16();
                    var round = Vector256.Create(512);
                    for (; x <= w - 16; x += 16)
                    {
                        var u = Avx2.ConvertToVector256Int16(Vector128.Create(a.Slice(x, 16)));
                        var v = Avx2.ConvertToVector256Int16(Vector128.Create(b.Slice(x, 16)));
                        var lo = Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(u, v), weights) + round >> 10;
                        var hi = Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(u, v), weights) + round >> 10;
                        var r = Avx2.PackUnsignedSaturate(lo, hi);
                        Vector128.Narrow(r.GetLower(), r.GetUpper()).CopyTo(d[x..]);
                    }
                }
                for (; x < w; x++) d[x] = (byte)(alpha * b[x] + (AlphaMax - alpha) * a[x] + 512 >> 10);
            }
        }
    }

    /// <summary>ADD_PIXELS.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddPixels(int pixel, uint weight, int ax, int ay, int bx, int by, int x, int y, int alpha)
    {
        int n = _refCount[pixel];
        if (weight == 0 || n + 1 >= Entries) return;
        ax = Math.Min(Math.Max(ax, -x), _width - x - 1);
        ay = Math.Min(Math.Max(ay, -y), _height - y - 1);
        bx = Math.Min(Math.Max(bx, -x), _width - x - 1);
        by = Math.Min(Math.Max(by, -y), _height - y - 1);
        var r = _refs.AsSpan(pixel * Entries + n, 2);
        r[1] = 1UL << 63 | (ulong)(weight * (uint)alpha) << 32 | (uint)by << 16 | (ushort)bx;
        r[0] = (ulong)(weight * (uint)(AlphaMax - alpha)) << 32 | (uint)ay << 16 | (ushort)ax;
        _refCount[pixel] = (byte)(n + 2);
    }

    private ReadOnlySpan<byte> Window => _log2 switch { 4 => Window32, 3 => Window16, 2 => Window8, _ => Window4 };

    private void CollectBidirectional(int alpha)
    {
        var window = Window;
        for (int direction = 0; direction < 2; direction++)
            for (int my = 0; my < _rows; my++)
                for (int mx = 0; mx < _columns; mx++)
                {
                    int a = direction != 0 ? alpha : AlphaMax - alpha, at = 4 * (mx + my * _columns) + 2 * direction;
                    int vx = _vectors[2 - direction][at], vy = _vectors[2 - direction][at + 1];
                    int startX = (mx << _log2) - _size / 2 + vx * a / AlphaMax, startY = (my << _log2) - _size / 2 + vy * a / AlphaMax;
                    if (direction != 0) (vx, vy) = (-vx, -vy);
                    int endX = Math.Clamp(startX + (2 << _log2), 0, _width - 1), endY = Math.Clamp(startY + (2 << _log2), 0, _height - 1), firstX = Math.Clamp(startX, 0, _width - 1);
                    int ax = vx * alpha / AlphaMax, ay = vy * alpha / AlphaMax, bx = -vx * (AlphaMax - alpha) / AlphaMax, by = -vy * (AlphaMax - alpha) / AlphaMax;
                    for (int y = Math.Clamp(startY, 0, _height - 1); y < endY; y++)
                    {
                        int row = (y - startY << _log2 + 1) - startX;
                        for (int x = firstX; x < endX; x++) AddPixels(x + y * _width, window[x + row], ax, ay, bx, by, x, y, alpha);
                    }
                }
    }

    /// <summary>var_size_bmc.</summary>
    private void CollectSplit(Block b, int bx, int by, int n, int alpha)
    {
        for (int i = 0; i < 4; i++)
        {
            var s = b.Subs![i];
            int x0 = bx + ((i & 1) << n - 1), y0 = by + ((i >> 1) << n - 1), size = 1 << n - 1;
            if (s.Split)
            {
                CollectSplit(s, x0, y0, n - 1, alpha);
                continue;
            }
            int vx = 2 * s.X, vy = 2 * s.Y;
            int ax = vx * alpha / AlphaMax, ay = vy * alpha / AlphaMax, cx = -vx * (AlphaMax - alpha) / AlphaMax, cy = -vy * (AlphaMax - alpha) / AlphaMax;
            for (int y = y0; y < y0 + size; y++)
                for (int x = x0; x < x0 + size; x++) AddPixels(x + y * _width, 255, ax, ay, cx, cy, x, y, alpha);
        }
    }

    private void CollectBilateral(Block b, int mx, int my, int alpha)
    {
        // for each quarter of the window the factor from the neighbour that it overlaps
        Span<int> phi = stackalloc int[16];
        phi.Fill(-1);
        if (_adaptive)
            for (int q = 0; q < 16; q++)
            {
                int nx = ((q & 3) * 2 - 3) / 2, ny = ((q >> 2) * 2 - 3) / 2;
                if ((nx | ny) == 0 || mx + nx < 0 || my + ny < 0 || mx + nx >= _columns || my + ny >= _rows) continue;
                int x = mx + nx << _log2, y = my + ny << _log2;
                ulong cost = _me.GetBilateral(x, y, x + b.X, y + b.Y);
                if (cost != 0) phi[q] = Math.Clamp((int)(AlphaMax * _blocks[mx + nx + (my + ny) * _columns].Cost / cost), 0, AlphaMax);
            }
        var window = Window;
        int vx = 2 * b.X, vy = 2 * b.Y, startX = (mx << _log2) - _size / 2, startY = (my << _log2) - _size / 2;
        int endX = Math.Clamp(startX + (2 << _log2), 0, _width - 1), endY = Math.Clamp(startY + (2 << _log2), 0, _height - 1), firstX = Math.Max(startX, 0);
        int ax = vx * alpha / AlphaMax, ay = vy * alpha / AlphaMax, bx = -vx * (AlphaMax - alpha) / AlphaMax, by = -vy * (AlphaMax - alpha) / AlphaMax;
        for (int y = Math.Max(startY, 0); y < endY; y++)
        {
            int row = (y - startY << _log2 + 1) - startX, quarter = (y - startY >> _log2 - 1) * 4;
            for (int x = firstX; x < endX; x++)
            {
                int weight = window[x + row], f = phi[quarter + (x - startX >> _log2 - 1)];
                if (f >= 0) weight = weight * f / AlphaMax;
                AddPixels(x + y * _width, (uint)weight, ax, ay, bx, by, x, y, alpha);
            }
        }
    }

    /// <summary>set_frame_data. A chroma sample gets the value of the last luma pixel that it belongs to.</summary>
    private void Render(Frame o, int plane, int alpha)
    {
        bool chroma = plane is 1 or 2;
        int sx = chroma ? _chromaW : 0, sy = chroma ? _chromaH : 0, w = PlaneW(In, plane), h = PlaneH(In, plane), rx = (1 << sx) - 1, ry = (1 << sy) - 1;
        ReadOnlySpan<byte> first = _data[1][plane], second = _data[2][plane];
        for (int y = 0; y < h; y++)
        {
            var d = o.Row(plane, y, w);
            int row = Math.Min((y << sy) + ry, _height - 1) * _width;
            for (int x = 0; x < d.Length; x++)
            {
                int pixel = Math.Min((x << sx) + rx, _width - 1) + row, at = x + y * w;
                uint sum = 0;
                int value = 0;
                foreach (ulong r in _refs.AsSpan(pixel * Entries, _refCount[pixel]))
                {
                    int vx = (short)r, vy = (short)(r >> 16);
                    if (chroma) (vx, vy) = (vx + (vx >> 31 & rx) >> sx, vy + (vy >> 31 & ry) >> sy);
                    uint weight = (uint)(r >> 32) & 0x7fffffff;
                    sum += weight;
                    value += (int)(weight * ((long)r < 0 ? second : first)[at + vx + vy * w]);
                }
                if (sum == 0) (sum, value) = (AlphaMax, (AlphaMax - alpha) * first[at] + alpha * second[at]);
                d[x] = (byte)((value + (int)(sum >> 1)) / (int)sum);
            }
        }
    }
}
