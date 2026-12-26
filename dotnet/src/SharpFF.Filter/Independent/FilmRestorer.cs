// pullup: inverse telecine. Independent implementation (LGPL-2.1-or-later), not derived from the GPL file of FFmpeg.
// Sources: the field sequence of 2:3 pulldown and the recovery of film frames by matching neighbouring fields, as in the
// introduction of doc/filters.texi for fieldmatch and pullup; "ffmpeg -h filter=pullup" for the options. When frames come out was measured
// (dotnet/licences/independent-filters.md). The measure for combing, the rules for groups of fields and the thresholds are own work; they were set
// with clips made by the telecine filter.
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

/// <summary>
/// Splits the sequence of fields into groups of one to three fields that show the same moment, and makes one frame of each group.
/// A field in the middle belongs to the neighbour with which it shows less combing. Where that is not clear (nothing moves, or everything does,
/// as in video with 50 or 60 moments per second) fields stay together as they came. A single field between two groups is dropped.
/// A field that is the same as the last one of its kind, while the picture moves, is the repeated one of a group of three.
/// As in C, a group comes out with the input frame that has the third field after its first one, and gets the time stamp of that frame. Groups
/// for which there is no such frame, at the end, are lost.
/// </summary>
internal sealed class FilmRestorer : VideoFilter
{
    private const int Block = 8;

    private readonly record struct Field(Frame Frame, int Parity);

    /// <summary>The fields that are not in an output frame yet, and for each of them the combing with the next one, per block.</summary>
    private readonly List<Field> _fields = [];
    private readonly List<ushort[]> _combing = [];
    /// <summary>The difference of field i and field i + 2, in the block where it is largest.</summary>
    private readonly List<int> _change = [];
    private readonly Stack<ushort[]> _spare = new();
    private ushort[] _sums = [];
    private int _plane, _left, _top, _columns, _rows;
    private int _threshold, _ratio;

    protected internal override void ConfigureInput(Link l)
    {
        _plane = Math.Min(Options.I("mp"), l.Desc.PlaneCount - 1);
        // strict: a field is separated from its neighbour with less evidence
        (_threshold, _ratio) = Options.B("sb") ? (64, 5) : (128, 8);
        int w = PlaneW(l, _plane), h = PlaneH(l, _plane);
        (_left, _top) = (Block * Options.I("jl"), 2 * Options.I("jt"));
        _columns = (int)Math.Max(0, (w - (long)_left - Block * (long)Options.I("jr")) / Block);
        _rows = (int)Math.Max(0, (h - (long)_top - 2 * (long)Options.I("jb")) / Block);
        _sums = new ushort[_columns * Block + 32];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        int first = (f.Flags & FrameFlags.Interlaced) == 0 || (f.Flags & FrameFlags.TopFieldFirst) != 0 ? 0 : 1;
        Add(new(f, first));
        Add(new(f, 1 - first));
        // the end of a group of three depends on the field after it
        while (_fields.Count >= 4) Emit(f.Pts);
    }

    protected override void OnEof(int pad, long pts)
    {
        while (_fields.Count > 0) Remove();
        base.OnEof(pad, pts);
    }

    private void Add(Field f)
    {
        if (_fields.Count > 0)
        {
            var c = _spare.TryPop(out var s) ? s : new ushort[_columns * _rows];
            Measure(_fields[^1], f, c);
            _combing.Add(c);
        }
        if (_fields.Count > 1) _change.Add(Difference(_fields[^2], f));
        _fields.Add(f);
    }

    /// <param name="pts">The time stamp of the input frame that brought the third field after the first one of the group.</param>
    private void Emit(long pts)
    {
        int n = Math.Min(2, _fields.Count);
        if (n == 2)
        {
            int repeated = _change.Count < 2 ? 0 : IsRepeat(_change[0], _change[1]) ? 1 : IsRepeat(_change[1], _change[0]) ? 2 : 0;
            if (repeated != 0) n = repeated == 1 ? 3 : 1;
            else if (Belongs(0) > 0) n = 1;
            else if (_fields.Count >= 4 && Belongs(1) < 0) n = 3;
        }
        if (n > 1)
        {
            // two fields of an input frame are that frame
            int a = n == 3 && _fields[0].Frame != _fields[1].Frame ? 1 : 0;
            var o = _fields[a].Frame == _fields[a + 1].Frame ? Clone(_fields[a].Frame) : Weave(_fields[a], _fields[a + 1]);
            o.Pts = pts;
            Send(0, o);
        }
        for (int i = 0; i < n; i++) Remove();
    }

    private bool IsRepeat(int change, int other) => other > 2 * _threshold && other > 4 * change;

    private void Remove()
    {
        var f = _fields[0].Frame;
        _fields.RemoveAt(0);
        if (_combing.Count > 0)
        {
            _spare.Push(_combing[0]);
            _combing.RemoveAt(0);
        }
        if (_change.Count > 0) _change.RemoveAt(0);
        if (_fields.Count == 0 || _fields[0].Frame != f) Graph.Recycle(f);
    }

    /// <summary>To which neighbour the field after field <paramref name="i"/> belongs: -1 to that field, 1 to the one behind it, 0 if that is not clear.</summary>
    private int Belongs(int i)
    {
        if (i + 1 >= _combing.Count) return 0;
        ReadOnlySpan<ushort> a = _combing[i], b = _combing[i + 1].AsSpan(0, a.Length);
        int before = 0, after = 0;
        long allBefore = 0, allAfter = 0;
        for (int k = 0; k < a.Length; k++)
        {
            int d = a[k] - b[k];
            after = Math.Max(after, d);
            before = Math.Max(before, -d);
            allAfter += Math.Max(d, 0);
            allBefore += Math.Max(-d, 0);
        }
        // a small object that moves is seen in single blocks; slow motion only in all of them together, where noise is the same on both sides
        int local = Compare(before, after, _threshold), global = Compare(allBefore, allAfter, a.Length / 4);
        return local != 0 ? local : global;
    }

    private int Compare(long before, long after, int threshold) =>
        after > threshold && 4 * after > _ratio * before ? 1 : before > threshold && 4 * before > _ratio * after ? -1 : 0;

    /// <summary>
    /// Combing of the frame that two fields would give: for each block of 8x8 samples, by how much samples are outside of the range of those above and below.
    /// </summary>
    private void Measure(Field a, Field b, ushort[] result)
    {
        var (top, bottom) = a.Parity == 0 ? (a.Frame, b.Frame) : (b.Frame, a.Frame);
        int n = _columns * Block, width = _left + n;
        for (int r = 0; r < _rows && n > 0; r++)
        {
            var sums = _sums.AsSpan(0, n);
            sums.Clear();
            for (int y = _top + r * Block; y < _top + (r + 1) * Block; y++)
            {
                var (own, other) = (y & 1) == 0 ? (top, bottom) : (bottom, top);
                AddOutside(own.Row(_plane, y, width)[_left..], other.Row(_plane, y - 1, width)[_left..], other.Row(_plane, y + 1, width)[_left..], sums);
            }
            var o = result.AsSpan(r * _columns, _columns);
            for (int c = 0; c < o.Length; c++) o[c] = Vector128.Sum(Vector128.Create((ReadOnlySpan<ushort>)sums.Slice(c * Block, Block)));
        }
    }

    private int Difference(Field a, Field b)
    {
        int n = _columns * Block, width = _left + n;
        uint most = 0;
        for (int r = 0; r < _rows && n > 0; r++)
        {
            var sums = _sums.AsSpan(0, n);
            sums.Clear();
            for (int y = _top + r * Block + a.Parity; y < _top + (r + 1) * Block; y += 2)
                AddDistance(a.Frame.Row(_plane, y, width)[_left..], b.Frame.Row(_plane, y, width)[_left..], sums);
            for (int x = 0; x < n; x += Block) most = Math.Max(most, Vector128.Sum(Vector128.Create((ReadOnlySpan<ushort>)sums.Slice(x, Block))));
        }
        return (int)most;
    }

    private static void AddDistance(ReadOnlySpan<byte> s, ReadOnlySpan<byte> t, Span<ushort> sums)
    {
        int x = 0;
        for (; x <= sums.Length - 16; x += 16)
        {
            Vector128<byte> a = Vector128.Create(s.Slice(x, 16)), b = Vector128.Create(t.Slice(x, 16));
            var d = sums.Slice(x, 16);
            (Vector256.Create((ReadOnlySpan<ushort>)d) + Vector256.WidenLower((Vector128.Max(a, b) - Vector128.Min(a, b)).ToVector256())).CopyTo(d);
        }
        for (; x < sums.Length; x++) sums[x] += (ushort)Math.Abs(s[x] - t[x]);
    }

    private static void AddOutside(ReadOnlySpan<byte> s, ReadOnlySpan<byte> above, ReadOnlySpan<byte> below, Span<ushort> sums)
    {
        int x = 0;
        for (; x <= sums.Length - 16; x += 16)
        {
            Vector128<byte> v = Vector128.Create(s.Slice(x, 16)), a = Vector128.Create(above.Slice(x, 16)), b = Vector128.Create(below.Slice(x, 16));
            var o = Vector128.Max(v, Vector128.Max(a, b)) - Vector128.Max(a, b) + Vector128.Min(a, b) - Vector128.Min(v, Vector128.Min(a, b));
            var d = sums.Slice(x, 16);
            (Vector256.Create((ReadOnlySpan<ushort>)d) + Vector256.WidenLower(o.ToVector256())).CopyTo(d);
        }
        for (; x < sums.Length; x++)
        {
            int lo = Math.Min(above[x], below[x]), hi = Math.Max(above[x], below[x]);
            sums[x] += (ushort)(Math.Max(0, s[x] - hi) + Math.Max(0, lo - s[x]));
        }
    }

    private Frame Weave(Field a, Field b)
    {
        var (top, bottom) = a.Parity == 0 ? (a.Frame, b.Frame) : (b.Frame, a.Frame);
        var o = NewLike(a.Frame);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int h = PlaneH(In, p), bytes = In.Desc.LineSize(p, In.Width);
            for (int y = 0; y < h; y++) ((y & 1) == 0 ? top : bottom).Row(p, y, bytes).CopyTo(o.Row(p, y, bytes));
        }
        return o;
    }
}
