// mpdecimate: drops frames that hardly differ from the last one. Independent implementation (LGPL-2.1-or-later), not derived from the GPL file of FFmpeg.
// Sources: doc/filters.texi, "ffmpeg -h filter=mpdecimate", and measurements with single pixels, flat frames and ramps (dotnet/licences/independent-filters.md).
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

/// <summary>
/// Two frames are similar when no 8x8 block has a sum of absolute differences above "hi" and at most the share "frac" of the picture has blocks above "lo".
/// The blocks overlap: they start at every fourth row and at every fourth column from the eighth on.
/// </summary>
internal sealed class DuplicateDropper : VideoFilter
{
    private const int Cell = 4, FirstColumn = 8;
    private Frame? _reference;
    private int _max, _keep, _hi, _lo, _min;
    private float _share;
    private bool _uniqueOnly;
    /// <summary>Frames sent in a row since one was dropped.</summary>
    private int _sent;
    /// <summary>Frames dropped in a row.</summary>
    private int _dropped;
    /// <summary>Similar frames that were let through in the current run; -1 once frames of the run have been dropped.</summary>
    private int _ignored;
    private int _duplicates;
    private int[] _above = [], _cells = [];

    protected internal override void Init()
    {
        (_max, _keep, _min) = (Options.I("max"), Options.I("keep"), Options.I("min"));
        (_share, _uniqueOnly) = (Options.F("frac"), Options.I("mode") == 1);
    }

    protected internal override void ConfigureInput(Link l)
    {
        (_hi, _lo) = (Options.I("hi") << Depth - 8, Options.I("lo") << Depth - 8);
        (_above, _cells) = (new int[l.Width / Cell + 8], new int[l.Width / Cell + 8]);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        bool similar = _reference is not null && Similar(_reference, f);
        if (_uniqueOnly) KeepRepresentative(f, similar);
        else DropSimilar(f, similar);
    }

    private void DropSimilar(Frame f, bool similar)
    {
        if (!similar) _ignored = 0;
        else if (_max == 0 || (_max > 0 ? _dropped < _max : _dropped == 0 && _sent >= -(long)_max - 1))
        {
            if (_ignored < 0 || _ignored >= _keep)
            {
                (_ignored, _sent) = (-1, 0);
                _dropped++;
                Graph.Recycle(f);
                return;
            }
            _ignored++;
        }
        _dropped = 0;
        _sent++;
        if (!similar) Replace(Clone(f)); // frames of a run are compared with its first one
        Send(0, f);
    }

    /// <summary>Sends the first frame of a run once the run is long enough.</summary>
    private void KeepRepresentative(Frame f, bool similar)
    {
        if (!similar)
        {
            _duplicates = 0;
            Replace(f);
            return;
        }
        Graph.Recycle(f);
        if (++_duplicates == _min) Send(0, Clone(_reference!));
    }

    private void Replace(Frame f)
    {
        if (_reference is not null) Graph.Recycle(_reference);
        _reference = f;
    }

    private bool Similar(Frame a, Frame b)
    {
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int w = PlaneW(p), h = PlaneH(p), allowed = (int)((w / 16) * (h / 16) * _share);
            int blocks = (w - FirstColumn) / Cell - 1, high = 0;
            if (blocks <= 0) continue;
            int bytes = (blocks + 1) * Cell, size = Depth > 8 ? 2 : 1;
            for (int y = 0; y + Cell <= h; y += Cell)
            {
                var c = _cells.AsSpan(0, blocks + 1);
                c.Clear();
                for (int i = 0; i < Cell; i++)
                {
                    ReadOnlySpan<byte> r = a.Row(p, y + i, w * size).Slice(FirstColumn * size, bytes * size), s = b.Row(p, y + i, w * size).Slice(FirstColumn * size, bytes * size);
                    if (size == 1) AddDifferences(r, s, c);
                    else AddDifferences16(r, s, c);
                }
                if (y > 0 && !Count(c, _above.AsSpan(0, blocks + 1), ref high)) return false;
                if (high > allowed) return false;
                (_cells, _above) = (_above, _cells);
            }
        }
        return true;
    }

    /// <summary>Counts the blocks above the lower threshold; false when a block is above the higher one.</summary>
    private bool Count(ReadOnlySpan<int> c, ReadOnlySpan<int> above, ref int high)
    {
        above = above[..c.Length];
        int x = 0;
        var (lo, hi) = (Vector256.Create(_lo), Vector256.Create(_hi));
        for (; x < c.Length - Vector256<int>.Count; x += Vector256<int>.Count)
        {
            var sum = Vector256.Create(c.Slice(x, 8)) + Vector256.Create(c.Slice(x + 1, 8)) + Vector256.Create(above.Slice(x, 8)) + Vector256.Create(above.Slice(x + 1, 8));
            if (Vector256.GreaterThanAny(sum, hi)) return false;
            high -= Vector256.Sum(Vector256.GreaterThan(sum, lo));
        }
        for (; x < c.Length - 1; x++)
        {
            int sum = c[x] + c[x + 1] + above[x] + above[x + 1];
            if (sum > _hi) return false;
            if (sum > _lo) high++;
        }
        return true;
    }

    private static void AddDifferences(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<int> sums)
    {
        while (Avx2.IsSupported && a.Length >= 32 && b.Length >= 32 && sums.Length >= 8)
        {
            var (x, y) = (Vector256.Create(a[..32]), Vector256.Create(b[..32]));
            var d = Vector256.Max(x, y) - Vector256.Min(x, y);
            var s = Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(d, Vector256.Create((sbyte)1)), Vector256.Create((short)1));
            (Vector256.Create((ReadOnlySpan<int>)sums[..8]) + s).CopyTo(sums);
            a = a[32..];
            b = b[32..];
            sums = sums[8..];
        }
        for (int i = 0; i < a.Length && i < b.Length; i++) sums[i / Cell] += Math.Abs(a[i] - b[i]);
    }

    private static void AddDifferences16(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<int> sums)
    {
        while (Avx2.IsSupported && a.Length >= 64 && b.Length >= 64 && sums.Length >= 8)
        {
            var s = Avx2.HorizontalAdd(Pairs(a, b), Pairs(a[32..], b[32..]));
            (Vector256.Create((ReadOnlySpan<int>)sums[..8]) + Avx2.Permute4x64(s.AsInt64(), 0b11011000).AsInt32()).CopyTo(sums);
            a = a[64..];
            b = b[64..];
            sums = sums[8..];
        }
        for (int i = 0; 2 * i < a.Length; i++) sums[i / Cell] += Math.Abs(U16.Get(a, i) - U16.Get(b, i));
    }

    private static Vector256<int> Pairs(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        var (x, y) = (Vector256.Create(a[..32]).AsUInt16(), Vector256.Create(b[..32]).AsUInt16());
        var d = (Vector256.Max(x, y) - Vector256.Min(x, y)).AsUInt32();
        return ((d >> 16) + (d & Vector256.Create(0xffffu))).AsInt32();
    }

    public override void Dispose() => _reference?.Dispose();
}
