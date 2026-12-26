// Port of libavfilter/vf_palettegen.c, vf_paletteuse.c, vf_showpalette.c, vf_elbg.c and libavcodec/elbg.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Text;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterPalettes()
    {
        Add("palettegen", static () => new PaletteGenFilter());
        Add("paletteuse", static () => new PaletteUseFilter());
        Add("showpalette", static () => new ShowPaletteFilter());
        Add("elbg", static () => new ElbgFilter());
        Add("haldclut", static () => new HaldClutFilter());
        Add("lut1d", static () => new Lut1dFilter());
        RegisterScopes();
    }

    static partial void RegisterScopes();
}

public sealed class PaletteGenFilter : VideoFilter
{
    private const int HistSize = 1 << 15;

    private struct Box
    {
        public uint Color;
        public Lab Average;
        public int Axis, Start, Length, SortedBy;
        public long Weight, Score;
    }

    // colours in the order in which they were found, chained by hash
    private readonly int[] _head = new int[HistSize], _tail = new int[HistSize];
    private int[] _next = new int[1024];
    private uint[] _color = new uint[1024];
    private Lab[] _lab = new Lab[1024];
    private long[] _count = new long[1024];
    private int[] _refs = [], _scratch = [];
    private long[] _keys = [];
    private int _colors, _boxes, _max, _mode;
    private readonly Box[] _box = new Box[256];
    private bool _reserve, _pushed;
    private Frame? _prev;

    protected internal override void Init()
    {
        (_max, _reserve, _mode) = (Options.I("max_colors"), Options.B("reserve_transparent"), Options.I("stats_mode"));
        if (_max - (_reserve ? 1 : 0) < 2) throw Invalid("max_colors=2 is only allowed without reserving a transparent color slot");
        _head.AsSpan().Fill(-1);
    }

    protected internal override void QueryFormats() => (In.In.Formats, Out.Out.Formats) = (ValueSet<int>.Of(List("palettegen.in_fmts")), ValueSet<int>.Of(List("palettegen.out_fmts")));
    protected internal override void ConfigureOutput(Link o) => (o.Width, o.Height, o.Sar) = (16, 16, new(1, 1));

    protected override void OnFrame(int pad, Frame f)
    {
        for (int y = 0; y < f.Height; y++)
        {
            ReadOnlySpan<byte> p = f.Row(0, y, f.Width * 4), q = _prev is null ? default : _prev.Row(0, y, f.Width * 4);
            // the previous frame's colours that changed
            if (q.IsEmpty) for (; p.Length >= 4; p = p[4..]) Count(BinaryPrimitives.ReadUInt32LittleEndian(p));
            else
                for (int x = 0; x < p.Length; x += 4)
                {
                    uint c = BinaryPrimitives.ReadUInt32LittleEndian(q[x..]);
                    if (BinaryPrimitives.ReadUInt32LittleEndian(p[x..]) != c) Count(c);
                }
        }
        if (_mode == 1)
        {
            if (_prev is not null) Graph.Recycle(_prev);
            _prev = f;
        }
        else if (_mode == 2 && _colors > 0)
        {
            var o = Palette();
            o.Pts = f.Pts;
            Graph.Recycle(f);
            _colors = _boxes = 0;
            _head.AsSpan().Fill(-1);
            Send(0, o);
        }
        else Graph.Recycle(f);
    }

    protected override void OnEof(int pad, long pts)
    {
        if (!_pushed && _colors > 0 && _mode != 2)
        {
            _pushed = true;
            Send(0, Palette());
        }
        base.OnEof(pad, pts);
    }

    private void Count(uint color)
    {
        uint h = OkLab.Hash(color) & HistSize - 1;
        for (int i = _head[h]; i >= 0; i = _next[i]) if (_color[i] == color) { _count[i]++; return; }
        int n = _colors++;
        if (n == _next.Length)
        {
            Array.Resize(ref _next, 2 * n);
            Array.Resize(ref _color, 2 * n);
            Array.Resize(ref _lab, 2 * n);
            Array.Resize(ref _count, 2 * n);
        }
        (_next[n], _color[n], _lab[n], _count[n]) = (-1, color, OkLab.FromSrgb(color), 1);
        if (_head[h] < 0) _head[h] = n;
        else _next[_tail[h]] = n;
        _tail[h] = n;
    }

    private Frame Palette()
    {
        if (_refs.Length < _colors) (_refs, _scratch, _keys) = (new int[_colors], new int[_colors], new long[_colors]);
        int k = 0;
        foreach (int h in _head) for (int i = h; i >= 0; i = _next[i]) _refs[k++] = i;
        _box[0] = new() { Length = _colors, SortedBy = -1 };
        Measure(ref _box[0]);
        _boxes = 1;
        for (int id = 0; id >= 0 && _box[id].Length > 1; id = NextBox())
        {
            ref var b = ref _box[id];
            if (b.SortedBy != b.Axis) Sort(ref b);
            long median = b.Weight + 1 >> 1, weight = 0;
            int i = b.Start;
            for (; i < b.Start + b.Length - 2; i++) if ((weight += _count[_refs[i]]) > median) break;
            ref var n = ref _box[_boxes++];
            n = new() { Start = i + 1, Length = b.Start + b.Length - i - 1, SortedBy = b.SortedBy };
            b.Length -= n.Length;
            Measure(ref b);
            Measure(ref n);
        }
        var o = NewVideo(Out);
        o.Pts = 0;
        double ratio = (double)_boxes / _colors;
        Meta(o, "lavfi.color_quant_ratio", CFloat(ratio));
        if (WantInfo) Info($"{_boxes}{(_reserve ? "(+1)" : "")} colors generated out of {_colors} colors; ratio={CFloat(ratio)}");
        var boxes = _box.AsSpan(0, _boxes);
        foreach (ref var b in boxes) b.Color = 0xffu << 24 | OkLab.ToSrgb8(b.Average);
        boxes.Sort(static (a, b) => a.Color.CompareTo(b.Color));
        for (int i = 0; i < 256; i++) BinaryPrimitives.WriteUInt32LittleEndian(o.Row(0, i >> 4, 64)[(4 * (i & 15))..], boxes[Math.Min(i, _boxes - 1)].Color);
        if (_reserve) BinaryPrimitives.WriteUInt32LittleEndian(o.Row(0, 15, 64)[60..], Options.Color("transparency_color") >> 8);
        return o;
    }

    /// <summary>Sorts by the major axis, then the other two; equal colours stay in order.</summary>
    private void Sort(ref Box b)
    {
        Span<long> keys = _keys.AsSpan(0, b.Length);
        Span<int> refs = _refs.AsSpan(b.Start, b.Length), at = _scratch.AsSpan(0, b.Length);
        for (int i = 0; i < keys.Length; i++)
        {
            var c = _lab[refs[i]];
            long l = c.L + (1 << 20), a = c.A + (1 << 20), v = c.B + (1 << 20);
            var (x, y, z) = b.Axis switch { 0 => (l, a, v), 1 => (l, v, a), 2 => (v, l, a), 3 => (a, l, v), 4 => (v, a, l), _ => (a, v, l) };
            (keys[i], at[i]) = (x << 42 | y << 21 | z, i);
        }
        keys.Sort(at);
        for (int i = 0; i < keys.Length;)
        {
            int e = i + 1;
            while (e < keys.Length && keys[e] == keys[i]) e++;
            if (e - i > 1) at[i..e].Sort();
            i = e;
        }
        for (int i = 0; i < at.Length; i++) at[i] = refs[at[i]];
        at.CopyTo(refs);
        b.SortedBy = b.Axis;
    }

    private void Measure(ref Box b)
    {
        long l = 0, a = 0, v = 0, w = 0, el = 0, ea = 0, ev = 0;
        ReadOnlySpan<int> refs = _refs.AsSpan(b.Start, b.Length);
        foreach (int r in refs)
        {
            var (c, n) = (_lab[r], _count[r]);
            (l, a, v, w) = (l + c.L * n, a + c.A * n, v + c.B * n, w + n);
        }
        b.Weight = w;
        b.Average = new((int)(l / w), (int)(a / w), (int)(v / w));
        foreach (int r in refs)
        {
            var (c, n) = (_lab[r], _count[r]);
            long dl = c.L - b.Average.L, da = c.A - b.Average.A, dv = c.B - b.Average.B;
            (el, ea, ev) = (el + dl * dl * n, ea + da * da * n, ev + dv * dv * n);
        }
        b.Axis = el >= ea ? ea >= ev ? 0 : el >= ev ? 1 : 2 : el >= ev ? 3 : ea >= ev ? 5 : 4;
        b.Score = Math.Max(Math.Max(el, ea), ev);
    }

    private int NextBox()
    {
        if (_boxes == _max - (_reserve ? 1 : 0)) return -1;
        int best = -1;
        long max = -1;
        for (int i = 0; i < _boxes; i++) if (_box[i].Length >= 2 && _box[i].Score > max) (best, max) = (i, _box[i].Score);
        return best;
    }

    public override void Dispose() => _prev?.Dispose();
}

public sealed class PaletteUseFilter : SyncFilter
{
    private struct Node
    {
        public Lab Lab;
        public uint Color;
        public int Id, Split, Left, Right;
        public readonly int this[int i] => i switch { 0 => Lab.L, 1 => Lab.A, _ => Lab.B };
    }

    private struct Range
    {
        [InlineArray(3)] public struct Three { private int _e; }
        public Three Min, Max;
    }

    private readonly uint[] _palette = new uint[256];
    private readonly Node[] _map = new Node[256];
    private readonly bool[] _used = new bool[256];
    private readonly int[] _ordered = new int[64];
    private uint[] _keys = new uint[1 << 16];
    private short[] _values = new short[1 << 16];
    private int _cached, _transparent = -1, _threshold, _nodes;
    private bool _loaded, _empty, _rectangle;
    // the current row and the next two, with a margin of two pixels
    private uint[] _row0 = [], _row1 = [], _row2 = [];
    private Frame? _lastIn, _lastOut;

    protected internal override void Init()
    {
        SetInputs(2);
        _threshold = Options.I("alpha_threshold");
        _rectangle = Options.I("diff_mode") == 1;
        _values.AsSpan().Fill(-1);
        int scale = Options.I("bayer_scale"), delta = 1 << 5 - scale;
        for (int p = 0; p < 64; p++)
        {
            int q = p ^ p >> 3;
            _ordered[p] = (((p & 4) >> 2 | (q & 4) >> 1 | (p & 2) << 1 | (q & 2) << 2 | (p & 1) << 4 | (q & 1) << 5) >> scale) - delta;
        }
    }

    protected internal override void QueryFormats()
    {
        In.In.Formats = ValueSet<int>.Of(List("paletteuse.in_fmts"));
        Inputs[1]!.In.Formats = ValueSet<int>.Of(List("paletteuse.inpal_fmts"));
        Out.Out.Formats = ValueSet<int>.Of(List("paletteuse.out_fmts"));
    }

    protected internal override void ConfigureInput(Link l)
    {
        if (l.DstPad == 1 && (long)l.Width * l.Height != 256) throw Invalid("Palette input must contain exactly 256 pixels.");
        if (l.DstPad == 0) (_row0, _row1, _row2) = (new uint[l.Width + 4], new uint[l.Width + 4], new uint[l.Width + 4]);
    }

    protected internal override void ConfigureOutput(Link o)
    {
        (o.Width, o.Height, o.TimeBase) = (In.Width, In.Height, In.TimeBase);
        (Sync[0].TimeBase, Sync[1].TimeBase) = (In.TimeBase, Inputs[1]!.TimeBase);
        (Sync[0].Sync, Sync[0].Before, Sync[0].After) = (2, SyncExtend.Stop, SyncExtend.Infinity);
        (Sync[1].Sync, Sync[1].Before, Sync[1].After) = (1, SyncExtend.Infinity, SyncExtend.Infinity);
        Sync.Configure(null);
    }

    protected override void OnEvent()
    {
        var f = DualGet(out var pal);
        if (pal is null) { Graph.Recycle(f); throw Invalid("no palette"); }
        if (!_loaded) Load(pal);
        var o = NewLike(f);
        var (x, y, w, h) = _rectangle && _lastIn is not null ? Window(f, o) : (0, 0, f.Width, f.Height);
        switch (Options.I("dither"))
        {
            case 1: Bayer(f, o); break;
            case 2: Dither<Heckbert>(f, o, x, y, w, h); break;
            case 3: Dither<FloydSteinberg>(f, o, x, y, w, h); break;
            case 4: Dither<Sierra2>(f, o, x, y, w, h); break;
            case 5: Dither<Sierra24a>(f, o, x, y, w, h); break;
            case 6: Dither<Sierra3>(f, o, x, y, w, h); break;
            case 7: Dither<Burkes>(f, o, x, y, w, h); break;
            case 8: Dither<Atkinson>(f, o, x, y, w, h); break;
            default: Plain(f, o); break;
        }
        var p = o.Row(1, 0, 1024);
        for (int i = 0; i < 256; i++) BinaryPrimitives.WriteUInt32LittleEndian(p[(4 * i)..], _palette[i]);
        if (_rectangle)
        {
            if (_lastIn is not null) Graph.Recycle(_lastIn);
            if (_lastOut is not null) Graph.Recycle(_lastOut);
            (_lastIn, _lastOut) = (f, Clone(o));
        }
        else Graph.Recycle(f);
        Send(0, o);

        void Bayer(Frame a, Frame b)
        {
            for (int j = y; j < y + h; j++)
            {
                ReadOnlySpan<byte> s = a.Row(0, j, 4 * a.Width);
                var d = b.Row(0, j, b.Width);
                for (int i = x; i < x + w; i++)
                {
                    int e = _ordered[(j & 7) << 3 | i & 7];
                    var q = s.Slice(4 * i, 4);
                    d[i] = Find((uint)q[3] << 24 | (uint)Math.Clamp(q[2] + e, 0, 255) << 16 | (uint)Math.Clamp(q[1] + e, 0, 255) << 8 | (uint)Math.Clamp(q[0] + e, 0, 255));
                }
            }
        }

        void Plain(Frame a, Frame b)
        {
            for (int j = y; j < y + h; j++)
            {
                ReadOnlySpan<byte> s = a.Row(0, j, 4 * a.Width);
                var d = b.Row(0, j, b.Width);
                for (int i = x; i < x + w; i++) d[i] = Find(BinaryPrimitives.ReadUInt32LittleEndian(s[(4 * i)..]));
            }
        }
    }

    /// <summary>set_processing_window: copies what did not change and returns the rest.</summary>
    private (int, int, int, int) Window(Frame f, Frame o)
    {
        int x0 = 0, y0 = 0, x1 = f.Width - 1, y1 = f.Height - 1;
        ReadOnlySpan<byte> New(int y) => f.Row(0, y, 4 * f.Width);
        ReadOnlySpan<byte> Old(int y) => _lastIn!.Row(0, y, 4 * f.Width);
        while (y0 < y1 && Old(y0).SequenceEqual(New(y0))) { CopyRow(y0, 0, f.Width); y0++; }
        while (y1 > y0 && Old(y1).SequenceEqual(New(y1))) { CopyRow(y1, 0, f.Width); y1--; }
        while (x0 < x1 && Same(x0)) x0++;
        while (x1 > x0 && Same(x1)) x1--;
        for (int y = y0; y <= y1; y++)
        {
            CopyRow(y, 0, x0);
            CopyRow(y, x1 + 1, f.Width);
        }
        return (x0, y0, x1 + 1 - x0, y1 + 1 - y0);

        void CopyRow(int y, int from, int to) => _lastOut!.Row(0, y, f.Width)[from..to].CopyTo(o.Row(0, y, f.Width)[from..]);
        bool Same(int x)
        {
            for (int y = y0; y <= y1; y++) if (!Old(y).Slice(4 * x, 4).SequenceEqual(New(y).Slice(4 * x, 4))) return false;
            return true;
        }
    }

    private void Load(Frame f)
    {
        _transparent = -1;
        if (Options.B("new"))
        {
            _cached = 0;
            _values.AsSpan().Fill(-1);
        }
        for (int y = 0, i = 0; y < f.Height; y++)
        {
            ReadOnlySpan<byte> r = f.Row(0, y, 4 * f.Width);
            for (int x = 0; x < f.Width; x++, i++)
            {
                _palette[i] = BinaryPrimitives.ReadUInt32LittleEndian(r[(4 * x)..]);
                if (_palette[i] >> 24 < _threshold) _transparent = i;
            }
        }
        if (_transparent >= 0)
        {
            (_palette[_transparent], _palette[255]) = (_palette[255], _palette[_transparent]);
            _transparent = 255;
        }
        // a stable sort by the colour without alpha
        var p = _palette.AsSpan(0, _transparent >= 0 ? 255 : 256);
        for (int i = 1; i < p.Length; i++)
        {
            uint v = p[i];
            int j = i - 1;
            for (; j >= 0 && (p[j] & 0xffffff) > (v & 0xffffff); j--) p[j + 1] = p[j];
            p[j + 1] = v;
        }
        uint last = 0;
        for (int i = 0; i < 256; i++)
        {
            uint c = _palette[i];
            _used[i] = i != 0 && c == last || c >> 24 < _threshold;
            last = c;
        }
        var box = new Range();
        for (int i = 0; i < 3; i++) (box.Min[i], box.Max[i]) = (-0xffff, 0xffff);
        _nodes = 0;
        _empty = Insert(box) < 0;
        if (Options.Get("debug_kdtree") is { Length: > 0 } file && !_empty) WriteTree(file);
        _loaded = !Options.B("new");
    }

    private int Insert(Range box)
    {
        int split = 0, id = NextColor(ref split, box);
        if (id < 0) return -1;
        int at = _nodes++;
        ref var n = ref _map[at];
        n = new() { Split = split, Id = id, Color = _palette[id], Lab = OkLab.FromSrgb(_palette[id]) };
        _used[id] = true;
        var (a, b) = (box, box);
        int v = n[split];
        a.Max[split] = v;
        b.Min[split] = Math.Min(v + 1, 0xffff);
        n.Left = Insert(a);
        n.Right = b.Min[split] <= b.Max[split] ? Insert(b) : -1;
        return at;
    }

    private int NextColor(ref int split, in Range box)
    {
        Span<(int Key, int Id)> found = stackalloc (int, int)[256];
        Span<Lab> labs = stackalloc Lab[256];
        int n = 0, l0 = 0xffff, a0 = 0xffff, b0 = 0xffff, l1 = -0xffff, a1 = -0xffff, b1 = -0xffff;
        for (int i = 0; i < 256; i++)
        {
            uint c = _palette[i];
            if (_used[i] || c >> 24 != 0xff) continue;
            var v = OkLab.FromSrgb(c);
            if (v.L < box.Min[0] || v.A < box.Min[1] || v.B < box.Min[2] || v.L > box.Max[0] || v.A > box.Max[1] || v.B > box.Max[2]) continue;
            (l0, a0, b0) = (Math.Min(l0, v.L), Math.Min(a0, v.A), Math.Min(b0, v.B));
            (l1, a1, b1) = (Math.Max(l1, v.L), Math.Max(a1, v.A), Math.Max(b1, v.B));
            labs[n] = v;
            found[n++].Id = i;
        }
        if (n == 0) return -1;
        int wl = l1 - l0, wa = a1 - a0, wb = b1 - b0;
        split = wl >= wa && wl >= wb ? 0 : wa >= wl && wa >= wb ? 1 : 2;
        for (int i = 0; i < n; i++) found[i].Key = split switch { 0 => labs[i].L, 1 => labs[i].A, _ => labs[i].B };
        QuickSort.Sort(found[..n]);
        return found[n >> 1].Id;
    }

    private void WriteTree(string file)
    {
        var s = new StringBuilder("digraph {\n    node [style=filled fontsize=10 shape=box]\n");
        Write(-1, 0, 0);
        s.Append("}\n");
        try { File.WriteAllText(file, s.ToString()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write(LogLevel.Error, $"Cannot open file '{file}' for writing: {e.Message}"); }

        void Write(int parent, int id, int depth)
        {
            var n = _map[id];
            string pad = new(' ', Math.Max(depth * 4, 1));
            s.Append(Inv($"{pad}node{n.Id} [label=\"{"[ "[Math.Min(n.Split, 1)]}{n.Lab.L}{"][ "[n.Split]}{n.Lab.A}{" ]["[n.Split]}{n.Lab.B}{" ] "[n.Split == 2 ? 1 : 0]}\" fillcolor=\"#{n.Color & 0xffffff:X6}\" fontcolor=\"#{(n.Lab.L > 0x7fff ? 0 : 0xffffff):X6}\"]\n"));
            if (parent >= 0) s.Append(Inv($"{pad}node{_map[parent].Id} -> node{n.Id}\n"));
            if (n.Left >= 0) Write(id, n.Left, depth + 1);
            if (n.Right >= 0) Write(id, n.Right, depth + 1);
        }
    }

    /// <summary>color_get: the palette entry for a colour.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte Find(uint c)
    {
        if (c >> 24 < _threshold && _transparent >= 0) return (byte)_transparent;
        uint[] keys = _keys;
        int i = (int)(OkLab.Hash(c) & (uint)keys.Length - 1);
        if (keys[i] == c && _values[i] is >= 0 and var v) return (byte)v;
        return FindSlow(c, i);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private byte FindSlow(uint c, int i)
    {
        for (; _values[i] >= 0; i = i + 1 & _keys.Length - 1) if (_keys[i] == c) return (byte)_values[i];
        if (_empty) throw Invalid("The palette has no opaque colors");
        int best = -1;
        long dist = int.MaxValue;
        Nearest(0, OkLab.FromSrgb(c), c >> 24 < _threshold, ref best, ref dist);
        int id = _map[Math.Max(best, 0)].Id;
        (_keys[i], _values[i]) = (c, (short)id);
        if (++_cached > _keys.Length / 2) Grow();
        return (byte)id;
    }

    private void Grow()
    {
        var (k, v) = (_keys, _values);
        (_keys, _values) = (new uint[2 * k.Length], new short[2 * k.Length]);
        _values.AsSpan().Fill(-1);
        for (int i = 0; i < k.Length; i++)
        {
            if (v[i] < 0) continue;
            int j = (int)(OkLab.Hash(k[i]) & (uint)_keys.Length - 1);
            while (_values[j] >= 0) j = j + 1 & _keys.Length - 1;
            (_keys[j], _values[j]) = (k[i], v[i]);
        }
    }

    private void Nearest(int at, Lab target, bool transparent, ref int best, ref long dist)
    {
        ref var n = ref _map[at];
        bool own = n.Color >> 24 < _threshold;
        long d = int.MaxValue - 1;
        if (own && transparent) d = 0;
        else if (own == transparent)
        {
            long l = target.L - n.Lab.L, a = target.A - n.Lab.A, b = target.B - n.Lab.B;
            d = Math.Min(l * l + a * a + b * b, int.MaxValue - 1);
        }
        if (d < dist) (best, dist) = (at, d);
        if ((n.Left & n.Right) == -1) return;
        long dx = (n.Split switch { 0 => target.L, 1 => target.A, _ => target.B }) - n[n.Split];
        var (near, far) = dx <= 0 ? (n.Left, n.Right) : (n.Right, n.Left);
        if (near != -1) Nearest(near, target, transparent, ref best, ref dist);
        if (far != -1 && dx * dx < dist) Nearest(far, target, transparent, ref best, ref dist);
    }

    /// <summary>Spreads the error of pixel x over its neighbours in three rows.</summary>
    private interface IKernel
    {
        static abstract void Spread(Span<uint> a, Span<uint> b, Span<uint> c, int er, int eg, int eb);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add(ref uint px, int er, int eg, int eb, int scale, int shift)
    {
        int d = 1 << shift;
        uint p = px;
        px = p & 0xff000000 | (uint)Math.Clamp((int)(p >> 16 & 0xff) + er * scale / d, 0, 255) << 16 | (uint)Math.Clamp((int)(p >> 8 & 0xff) + eg * scale / d, 0, 255) << 8 |
            (uint)Math.Clamp((int)(p & 0xff) + eb * scale / d, 0, 255);
    }

    // The spans start two pixels to the left of the current one.
    private struct Heckbert : IKernel
    {
        public static void Spread(Span<uint> a, Span<uint> b, Span<uint> c, int r, int g, int l)
        {
            Add(ref a[3], r, g, l, 3, 3);
            Add(ref b[2], r, g, l, 3, 3);
            Add(ref b[3], r, g, l, 2, 3);
        }
    }

    private struct FloydSteinberg : IKernel
    {
        public static void Spread(Span<uint> a, Span<uint> b, Span<uint> c, int r, int g, int l)
        {
            Add(ref a[3], r, g, l, 7, 4);
            Add(ref b[1], r, g, l, 3, 4);
            Add(ref b[2], r, g, l, 5, 4);
            Add(ref b[3], r, g, l, 1, 4);
        }
    }

    private struct Sierra2 : IKernel
    {
        public static void Spread(Span<uint> a, Span<uint> b, Span<uint> c, int r, int g, int l)
        {
            Add(ref a[3], r, g, l, 4, 4);
            Add(ref a[4], r, g, l, 3, 4);
            Add(ref b[0], r, g, l, 1, 4);
            Add(ref b[1], r, g, l, 2, 4);
            Add(ref b[2], r, g, l, 3, 4);
            Add(ref b[3], r, g, l, 2, 4);
            Add(ref b[4], r, g, l, 1, 4);
        }
    }

    private struct Sierra24a : IKernel
    {
        public static void Spread(Span<uint> a, Span<uint> b, Span<uint> c, int r, int g, int l)
        {
            Add(ref a[3], r, g, l, 2, 2);
            Add(ref b[1], r, g, l, 1, 2);
            Add(ref b[2], r, g, l, 1, 2);
        }
    }

    private struct Sierra3 : IKernel
    {
        public static void Spread(Span<uint> a, Span<uint> b, Span<uint> c, int r, int g, int l)
        {
            Add(ref a[3], r, g, l, 5, 5);
            Add(ref a[4], r, g, l, 3, 5);
            Add(ref b[0], r, g, l, 2, 5);
            Add(ref b[1], r, g, l, 4, 5);
            Add(ref b[2], r, g, l, 5, 5);
            Add(ref b[3], r, g, l, 4, 5);
            Add(ref b[4], r, g, l, 2, 5);
            Add(ref c[1], r, g, l, 2, 5);
            Add(ref c[2], r, g, l, 3, 5);
            Add(ref c[3], r, g, l, 2, 5);
        }
    }

    private struct Burkes : IKernel
    {
        public static void Spread(Span<uint> a, Span<uint> b, Span<uint> c, int r, int g, int l)
        {
            Add(ref a[3], r, g, l, 8, 5);
            Add(ref a[4], r, g, l, 4, 5);
            Add(ref b[0], r, g, l, 2, 5);
            Add(ref b[1], r, g, l, 4, 5);
            Add(ref b[2], r, g, l, 8, 5);
            Add(ref b[3], r, g, l, 4, 5);
            Add(ref b[4], r, g, l, 2, 5);
        }
    }

    private struct Atkinson : IKernel
    {
        public static void Spread(Span<uint> a, Span<uint> b, Span<uint> c, int r, int g, int l)
        {
            Add(ref a[3], r, g, l, 1, 3);
            Add(ref a[4], r, g, l, 1, 3);
            Add(ref b[1], r, g, l, 1, 3);
            Add(ref b[2], r, g, l, 1, 3);
            Add(ref b[3], r, g, l, 1, 3);
            Add(ref c[2], r, g, l, 1, 3);
        }
    }

    private void Dither<T>(Frame f, Frame o, int x0, int y0, int w, int h) where T : struct, IKernel
    {
        Read(y0, _row0);
        Read(y0 + 1, _row1);
        for (int y = y0; y < y0 + h; y++)
        {
            Read(y + 2, _row2);
            Span<uint> a = _row0.AsSpan(0, w + 4), b = _row1.AsSpan(0, w + 4), c = _row2.AsSpan(0, w + 4);
            var d = o.Row(0, y, o.Width).Slice(x0, w);
            for (int x = 0; x < d.Length; x++)
            {
                uint p = a[x + 2];
                byte id = Find(p);
                d[x] = id;
                if (id == _transparent) continue;
                uint q = _palette[id];
                int er = (int)(p >> 16 & 0xff) - (int)(q >> 16 & 0xff), eg = (int)(p >> 8 & 0xff) - (int)(q >> 8 & 0xff), eb = (int)(p & 0xff) - (int)(q & 0xff);
                if ((er | eg | eb) != 0) T.Spread(a.Slice(x, 5), b.Slice(x, 5), c.Slice(x, 5), er, eg, eb);
            }
            (_row0, _row1, _row2) = (_row1, _row2, _row0);
        }

        void Read(int y, uint[] row)
        {
            if (y >= y0 + h) return;
            var s = f.Row(0, y, 4 * f.Width).Slice(4 * x0, 4 * w);
            for (int x = 0; x < w; x++) row[x + 2] = BinaryPrimitives.ReadUInt32LittleEndian(s[(4 * x)..]);
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        _lastIn?.Dispose();
        _lastOut?.Dispose();
    }
}

/// <summary>AV_QSORT, which is not stable: the order of equal keys is part of the result.</summary>
internal static class QuickSort
{
    public static void Sort(Span<(int Key, int Id)> p)
    {
        Span<(int, int)> stack = stackalloc (int, int)[64];
        int sp = 1;
        stack[0] = (0, p.Length - 1);
        while (sp != 0)
        {
            var (start, end) = stack[--sp];
            while (start < end)
            {
                if (start >= end - 1)
                {
                    if (p[start].Key > p[end].Key) (p[start], p[end]) = (p[end], p[start]);
                    break;
                }
                bool check = false;
                int right = end - 2, left = start + 1, mid = start + ((end - start) >> 1);
                if (p[start].Key > p[end].Key)
                {
                    int s = p[end].Key > p[mid].Key ? mid : end;
                    (p[start], p[s]) = (p[s], p[start]);
                }
                else if (p[start].Key > p[mid].Key) (p[start], p[mid]) = (p[mid], p[start]);
                else check = true;
                if (p[mid].Key > p[end].Key)
                {
                    (p[mid], p[end]) = (p[end], p[mid]);
                    check = false;
                }
                if (start == end - 2) break;
                (p[end - 1], p[mid]) = (p[mid], p[end - 1]);
                while (left <= right)
                {
                    while (left <= right && p[left].Key < p[end - 1].Key) left++;
                    while (left <= right && p[right].Key > p[end - 1].Key) right--;
                    if (left <= right)
                    {
                        (p[left], p[right]) = (p[right], p[left]);
                        left++;
                        right--;
                    }
                }
                (p[end - 1], p[left]) = (p[left], p[end - 1]);
                if (check && (mid == left - 1 || mid == left))
                {
                    mid = start;
                    while (mid < end && p[mid].Key <= p[mid + 1].Key) mid++;
                    if (mid == end) break;
                }
                if (end - left < left - start)
                {
                    stack[sp++] = (start, right);
                    start = left + 1;
                }
                else
                {
                    stack[sp++] = (left + 1, end);
                    end = right;
                }
            }
        }
    }
}

public sealed class ShowPaletteFilter : VideoFilter
{
    protected internal override void QueryFormats() => (In.In.Formats, Out.Out.Formats) = (ValueSet<int>.Of(List("showpalette.in_fmts")), ValueSet<int>.Of(List("showpalette.out_fmts")));
    protected internal override void ConfigureOutput(Link o) => o.Width = o.Height = 16 * Options.I("s");

    protected override void OnFrame(int pad, Frame f)
    {
        int size = Options.I("s");
        var o = NewLike(f);
        ReadOnlySpan<byte> pal = f.Row(1, 0, 1024);
        for (int y = 0; y < o.Height; y++)
        {
            var d = o.Row(0, y, 4 * o.Width);
            if (y % size != 0) o.Row(0, y - 1, d.Length).CopyTo(d);
            else for (int i = 0; i < 16; i++, d = d[(4 * size)..])
                for (int x = 0; x < size; x++) pal.Slice(4 * (y / size * 16 + i), 4).CopyTo(d[(4 * x)..]);
        }
        Graph.Recycle(f);
        Send(0, o);
    }
}

public sealed class ElbgFilter : VideoFilter
{
    private readonly Elbg _elbg = new();
    private Lfg _random = null!;
    private int[] _points = [], _codebook = [], _closest = [];
    private bool _pal8;

    protected internal override void Init()
    {
        _pal8 = Options.B("pal8");
        if (_pal8 && Options.I("codebook_length") > 256) throw Invalid("pal8 output allows max 256 codebook length.");
        long seed = Options.L("seed");
        _random = new(seed == -1 ? (uint)Random.Shared.NextInt64(uint.MaxValue) : (uint)seed);
    }

    protected internal override void QueryFormats()
    {
        if (!_pal8) { SetFormats(List("elbg.pix_fmts")); return; }
        In.In.Formats = ValueSet<int>.Of(List("elbg.pix_fmts"));
        Out.Out.Formats = ValueSet<int>.Of(List("elbg.pal8_fmt"));
    }

    protected internal override void ConfigureInput(Link l)
    {
        int n = l.Width * l.Height;
        (_points, _closest) = (new int[4 * n], new int[n]);
        if (Options.I("codebook_length") > 1 << 24) throw Invalid("codebook_length is too large");
        _codebook = new int[4 * Options.I("codebook_length")];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var d = In.Desc;
        int step = d.NbComponents, w = f.Width;
        Span<int> map = stackalloc int[4];
        FilterUtil.RgbaMap(d, map);
        var (r, g, b, a) = (map[0], map[1], map[2], map[3]);
        bool alpha = step == 4 && Options.B("use_alpha");
        for (int y = 0, k = 0; y < f.Height; y++)
        {
            ReadOnlySpan<byte> s = f.Row(0, y, w * step);
            for (int x = 0; x < s.Length; x += step, k += 4)
                (_points[k], _points[k + 1], _points[k + 2], _points[k + 3]) = (s[x + b], s[x + g], s[x + r], alpha ? s[x + a] : 0xff);
        }
        _elbg.Run(_points, _codebook, Options.I("nb_steps"), _closest, _random);
        if (_pal8)
        {
            var o = NewLike(f);
            Graph.Recycle(f);
            var p = o.Row(1, 0, 1024);
            for (int i = 0; i < _codebook.Length; i += 4)
                BinaryPrimitives.WriteUInt32LittleEndian(p[i..], (alpha ? (uint)_codebook[i + 3] : 0xff) << 24 | (uint)(_codebook[i + 2] << 16 | _codebook[i + 1] << 8 | _codebook[i]));
            for (int y = 0, k = 0; y < o.Height; y++)
            {
                var s = o.Row(0, y, w);
                for (int x = 0; x < w; x++) s[x] = (byte)_closest[k++];
            }
            Send(0, o);
            return;
        }
        for (int y = 0, k = 0; y < f.Height; y++)
        {
            var s = f.Row(0, y, w * step);
            for (int x = 0; x < s.Length; x += step)
            {
                var c = _codebook.AsSpan(4 * _closest[k++], 4);
                (s[x + b], s[x + g], s[x + r]) = ((byte)c[0], (byte)c[1], (byte)c[2]);
                if (step == 4) s[x + a] = alpha ? (byte)c[3] : (byte)0xff;
            }
        }
        Send(0, f);
    }
}

/// <summary>avpriv_elbg_do for points of four values of 0..255.</summary>
internal sealed class Elbg
{
    private int[] _points = [], _book = [], _nearest = [], _temp = [], _cells = [], _next = [], _utility = [], _inc = [], _size = [], _columns = [];
    private int _pointsAt, _count;
    private long _error;
    private Lfg _random = null!;

    public void Run(int[] points, int[] codebook, int maxSteps, int[] closest, Lfg random)
    {
        int n = codebook.Length / 4, m = points.Length / 4;
        (_book, _count, _random, _nearest) = (codebook, n, random, closest);
        if (_cells.Length < n) (_cells, _utility, _inc, _size, _columns) = (new int[n], new int[n], new int[n], new int[n], new int[4 * (n + 7 & ~7)]);
        if (_next.Length < m) (_next, _temp) = (new int[m], new int[4 * (m / 7 + 1)]);
        Init(points, 0, 0, m, maxSteps);
        Search(points, 0, m, maxSteps);
    }

    private void Init(int[] points, int at, int temp, int n, int maxSteps)
    {
        const long Prime = 433494437;
        if (n > 24L * _count)
        {
            for (int i = 0; i < n / 8; i++) points.AsSpan(at + 4 * (int)(i * Prime % n), 4).CopyTo(_temp.AsSpan(temp + 4 * i));
            Init(_temp, temp, temp + 4 * (n / 8), n / 8, 2 * maxSteps);
            Search(_temp, temp, n / 8, 2 * maxSteps);
        }
        else for (int i = 0; i < _count; i++) points.AsSpan(at + 4 * (int)(i * Prime % n), 4).CopyTo(_book.AsSpan(4 * i));
    }

    private ReadOnlySpan<int> Point(int i) => _points.AsSpan(_pointsAt + 4 * i, 4);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Distance(ReadOnlySpan<int> a, ReadOnlySpan<int> b)
    {
        var d = Vector128.Create(a) - Vector128.Create(b);
        return Vector128.Sum(d * d);
    }

    private static int AddClipped(int a, int b) => a >= int.MaxValue - b ? int.MaxValue : a + b;

    private void Search(int[] points, int at, int n, int maxSteps)
    {
        (_points, _pointsAt, _error) = (points, at, long.MaxValue);
        int steps = 0, best = 0;
        long last;
        int stride = _count + 7 & ~7;
        do
        {
            last = _error;
            steps++;
            _utility.AsSpan(0, _count).Clear();
            _cells.AsSpan(0, _count).Fill(-1);
            _error = 0;
            // the codebook by component; the padding is far from every point
            for (int c = 0; c < 4; c++)
            {
                var col = _columns.AsSpan(c * stride, stride);
                for (int i = 0; i < _count; i++) col[i] = _book[4 * i + c];
                col[_count..].Fill(10000);
            }
            for (int i = 0; i < n; i++)
            {
                var p = Point(i);
                int dist = Closest(p, stride, ref best);
                _nearest[i] = best;
                _error += dist;
                _utility[best] = AddClipped(_utility[best], dist);
                _next[i] = _cells[best];
                _cells[best] = i;
            }
            Shift();
            var size = _size.AsSpan(0, _count);
            size.Clear();
            _book.AsSpan(0, 4 * _count).Clear();
            for (int i = 0; i < n; i++)
            {
                size[_nearest[i]]++;
                var c = _book.AsSpan(4 * _nearest[i], 4);
                (Vector128.Create((ReadOnlySpan<int>)c) + Vector128.Create(Point(i))).CopyTo(c);
            }
            for (int i = 0; i < _count; i++) Divide(_book.AsSpan(4 * i, 4), size[i]);
        }
        while (last - _error > 0.1 * _error && steps < maxSteps);
    }

    /// <summary>The first codebook entry with the smallest distance, but the previous one if that is as close.</summary>
    private int Closest(ReadOnlySpan<int> p, int stride, ref int best)
    {
        ReadOnlySpan<int> c0 = _columns.AsSpan(0, stride), c1 = _columns.AsSpan(stride, stride), c2 = _columns.AsSpan(2 * stride, stride), c3 = _columns.AsSpan(3 * stride, stride);
        var (p0, p1, p2, p3) = (Vector256.Create(p[0]), Vector256.Create(p[1]), Vector256.Create(p[2]), Vector256.Create(p[3]));
        int start = Distance(p, _book.AsSpan(4 * best, 4));
        var (min, at, index, eight) = (Vector256.Create(start), Vector256.Create(-1), Vector256<int>.Indices, Vector256.Create(8));
        for (int i = 0; i < c0.Length; i += 8)
        {
            var d0 = Vector256.Create(c0.Slice(i, 8)) - p0;
            var d1 = Vector256.Create(c1.Slice(i, 8)) - p1;
            var d2 = Vector256.Create(c2.Slice(i, 8)) - p2;
            var d3 = Vector256.Create(c3.Slice(i, 8)) - p3;
            var d = Pix.Square(d0) + Pix.Square(d1) + Pix.Square(d2) + Pix.Square(d3);
            var less = Vector256.LessThan(d, min);
            min = Vector256.Min(min, d);
            at = Vector256.ConditionalSelect(less, index, at);
            index += eight;
        }
        int m = start, k = best;
        for (int i = 0; i < 8; i++) if (min[i] < m || min[i] == m && m < start && at[i] < k) (m, k) = (min[i], at[i]);
        best = k;
        return m;
    }

    private static void Divide(Span<int> v, int n)
    {
        if (n <= 1) return;
        for (int i = 0; i < v.Length; i++) v[i] = (v[i] >= 0 ? v[i] + (n >> 1) : v[i] - (n >> 1)) / n;
    }

    private void UpdateIncrements()
    {
        long inc = 0;
        for (int i = 0; i < _count; i++)
        {
            if (_count * (long)_utility[i] > _error) inc += _utility[i];
            _inc[i] = (int)Math.Min(inc, int.MaxValue);
        }
    }

    private void Shift()
    {
        UpdateIncrements();
        for (int i = 0; i < _count; i++)
        {
            if (_count * (long)_utility[i] >= _error) continue;
            if (_inc[_count - 1] == 0) return;
            int high = HighUtility(), close = 0;
            for (int k = 0, min = int.MaxValue; k < _count; k++)
                if (k != i && Distance(_book.AsSpan(4 * k, 4), _book.AsSpan(4 * i, 4)) is var d && d < min) (close, min) = (k, d);
            if (high != i && high != close) TryShift(i, high, close);
        }
    }

    private int HighUtility()
    {
        uint top = (uint)_inc[_count - 1];
        ulong r;
        if (top < int.MaxValue) r = _random.Next() % top + 1;
        else
        {
            r = _random.Next();
            r = (_random.Next() + (r << 32)) % top + 1;
        }
        int i = 0;
        while ((ulong)_inc[i] < r) i++;
        return i;
    }

    private int CellError(ReadOnlySpan<int> centroid, int cell)
    {
        int e = 0;
        for (; cell >= 0; cell = _next[cell])
        {
            int d = Distance(centroid, Point(cell));
            if (e >= int.MaxValue - d) return int.MaxValue;
            e += d;
        }
        return e;
    }

    private void TryShift(int i0, int i1, int i2)
    {
        long old = (long)_utility[i0] + _utility[i1] + _utility[i2];
        Span<int> c0 = stackalloc int[4], c1 = stackalloc int[4], c2 = stackalloc int[4];
        int n = 0;
        var sum = Vector128<int>.Zero;
        for (int t = _cells[i0]; t >= 0; t = _next[t], n++) sum += Vector128.Create(Point(t));
        for (int t = _cells[i2]; t >= 0; t = _next[t], n++) sum += Vector128.Create(Point(t));
        sum.CopyTo(c2);
        Divide(c2, n);
        var (min, max) = (Vector128.Create(int.MaxValue), Vector128<int>.Zero);
        for (int t = _cells[i1]; t >= 0; t = _next[t])
        {
            var p = Vector128.Create(Point(t));
            (min, max) = (Vector128.Min(min, p), Vector128.Max(max, p));
        }
        for (int j = 0; j < 4; j++) (c0[j], c1[j]) = (min[j] + (max[j] - min[j]) / 3, min[j] + 2 * (max[j] - min[j]) / 3);
        int u2 = AddClipped(CellError(c2, _cells[i0]), CellError(c2, _cells[i2]));
        // simple_lbg
        Vector128<int> s0 = default, s1 = default;
        int n0 = 0, n1 = 0, u0 = 0, u1 = 0;
        for (int t = _cells[i1]; t >= 0; t = _next[t])
        {
            var p = Point(t);
            if (Distance(c0, p) >= Distance(c1, p)) (s1, n1) = (s1 + Vector128.Create(p), n1 + 1);
            else (s0, n0) = (s0 + Vector128.Create(p), n0 + 1);
        }
        s0.CopyTo(c0);
        s1.CopyTo(c1);
        Divide(c0, n0);
        Divide(c1, n1);
        for (int t = _cells[i1]; t >= 0; t = _next[t])
        {
            int d0 = Distance(c0, Point(t)), d1 = Distance(c1, Point(t));
            if (d0 > d1) u1 = AddClipped(u1, d1);
            else u0 = AddClipped(u0, d0);
        }
        int error = AddClipped(u2, AddClipped(u0, u1));
        if (old <= error) return;
        // shift_codebook: the cells of the first go to the third, those of the second are split
        if (_cells[i2] < 0) _cells[i2] = _cells[i0];
        else
        {
            int t = _cells[i2];
            while (_next[t] >= 0) t = _next[t];
            _next[t] = _cells[i0];
        }
        int data = _cells[i1];
        _cells[i0] = _cells[i1] = -1;
        while (data >= 0)
        {
            int next = _next[data], to = Distance(Point(data), c0) > Distance(Point(data), c1) ? i1 : i0;
            _next[data] = _cells[to];
            _cells[to] = data;
            data = next;
        }
        _error += error - old;
        Update(i0, u0);
        Update(i1, u1);
        Update(i2, u2);
        UpdateIncrements();
    }

    private void Update(int i, int utility)
    {
        _utility[i] = utility;
        for (int t = _cells[i]; t >= 0; t = _next[t]) _nearest[t] = i;
    }
}
