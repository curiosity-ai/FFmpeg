// Base of the audio filters that exist for float and double samples (LGPL-2.1-or-later).
using System.Numerics;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>
/// An audio filter with one input whose <see cref="Process{T}"/> gets the samples of each frame as float or double, planar or packed,
/// and overwrites them.
/// </summary>
public abstract class TypedFilter : AudioFilter
{
    private readonly Samples<float> _f = new();
    private readonly Samples<double> _d = new();
    private Array? _state;

    /// <summary>Uses one array of <paramref name="length"/> values per channel that starts as zero and lives as long as the filter.</summary>
    private protected T[][] State<T>(int length) where T : struct
    {
        if (_state is T[][] s) return s;
        s = new T[Channels][];
        for (int i = 0; i < s.Length; i++) s[i] = new T[length];
        _state = s;
        return s;
    }

    private protected abstract void Process<T>(Samples<T> s, int count) where T : struct, IBinaryFloatingPointIeee754<T>;

    protected override void OnFrame(int pad, Frame f)
    {
        if (f.SampleFormat.BytesPerSample == 4)
        {
            Process(_f.Load(f), f.SampleCount);
            Send(f, _f);
        }
        else
        {
            Process(_d.Load(f), f.SampleCount);
            Send(f, _d);
        }
    }
}

/// <summary>The option "channels" that many filters have: which channels to filter.</summary>
internal struct ChannelChoice
{
    private bool[]? _bypass;

    /// <summary>For each channel whether it stays as it is. A layout that does not parse means no channel, as in C.</summary>
    public bool[] Bypass(ChannelLayout layout, string choice)
    {
        if (_bypass is not null) return _bypass;
        bool valid = ChannelLayout.TryParse(choice, out var chosen);
        if (choice == "all") (valid, chosen) = (true, layout);
        var r = new bool[layout.Channels];
        for (int i = 0; i < r.Length; i++) r[i] = layout.ChannelAt(i) is var ch && (!valid || ch < 0 || chosen.IndexOf(ch) < 0);
        return _bypass = r;
    }

    public void Reset() => _bypass = null;
}
