// Port of the -force_key_frames handling of fftools/ffmpeg_mux_init.c and fftools/ffmpeg_enc.c (LGPL-2.1-or-later).
using SharpFF.Format;
using SharpFF.Util;

namespace SharpFF.Transcode;

/// <summary>KeyframeForceCtx: which frames an encoder must code as key frames.</summary>
internal sealed class ForcedKeyFrames
{
    private static readonly string[] s_names = ["n", "n_forced", "prev_forced_n", "prev_forced_t", "t"];
    private readonly Expr? _expr;
    private readonly double[] _values = [0, 0, double.NaN, double.NaN, 0];
    private readonly long[] _times = [];
    private readonly bool _source, _sceneChange;
    private long _reference = FFConst.NoPts;
    private int _index;

    /// <param name="spec">"expr:EXPRESSION", "source", "scd_metadata", or a list of times and "chapters[OFFSET]".</param>
    public ForcedKeyFrames(string spec, IReadOnlyList<Chapter> chapters)
    {
        if (spec.StartsWith("expr:", StringComparison.Ordinal)) { _expr = Expr.Parse(spec[5..], s_names); return; }
        if (spec == "source") { _source = true; return; }
        if (spec == "scd_metadata") { _sceneChange = true; return; }
        var times = new List<long>();
        foreach (string p in spec.Split(','))
        {
            if (!p.StartsWith("chapters", StringComparison.Ordinal)) { times.Add(ParseUtils.Duration(p)); continue; }
            long offset = p.Length > 8 ? ParseUtils.Duration(p[8..]) : 0;
            foreach (var c in chapters) times.Add(MathUtil.RescaleQ(c.Start, c.TimeBase, Rational.TimeBaseQ) + offset);
        }
        times.Sort();
        _times = [.. times];
    }

    /// <summary>forced_kf_apply: I for a forced key frame, else None.</summary>
    public PictureType Apply(Frame f)
    {
        if (_reference == FFConst.NoPts) _reference = f.Pts;
        if (_index < _times.Length && MathUtil.CompareTs(f.Pts, f.TimeBase, _times[_index], Rational.TimeBaseQ) >= 0)
        {
            _index++;
            return PictureType.I;
        }
        if (_expr is not null)
        {
            double t = _values[4] = (f.Pts - _reference) * f.TimeBase.ToDouble();
            bool force = _expr.Eval(_values) != 0; // NaN counts
            double n = _values[0]++;
            if (!force) return PictureType.None;
            (_values[2], _values[3]) = (n, t);
            _values[1]++;
            return PictureType.I;
        }
        return _source && f.IsKey || _sceneChange && f.Metadata?.ContainsKey("lavfi.scd.time") == true ? PictureType.I : PictureType.None;
    }
}
