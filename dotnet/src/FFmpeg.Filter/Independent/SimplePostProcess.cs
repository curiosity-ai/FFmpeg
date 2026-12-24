// spp: deblocking by averaging over shifted transforms. Independent implementation (LGPL-2.1-or-later), not derived from the GPL file of FFmpeg.
// Sources: doc/filters.texi, "ffmpeg -h filter=spp" and those of ShiftedTransform.
using FFmpeg.Util;

namespace FFmpeg.Filter;

internal sealed class SimplePostProcess : VideoFilter
{
    private readonly ShiftedTransform[] _planes = new ShiftedTransform[3];
    private QuantiserMap _quantisers = null!;
    private int _quality, _fixed;
    private bool _soft, _bFrames;

    protected internal override void Init() => (_quality, _fixed, _soft, _bFrames) = (Options.I("quality"), Options.I("qp"), Options.I("mode") == 1, Options.B("use_bframe_qp"));

    protected internal override void ConfigureInput(Link l)
    {
        _quantisers = new(l.Width, l.Height);
        for (int p = 0; p < l.Desc.PlaneCount; p++) _planes[p] = new(PlaneW(l, p), PlaneH(l, p), Depth > 8);
    }

    protected override bool OnCommand(string cmd, string arg)
    {
        if (cmd is not ("quality" or "level")) return false;
        int q = arg == "max" ? 6 : int.TryParse(arg, out int n) ? n : -1;
        if (q is < 0 or > 6) throw Invalid($"spp: '{arg}' is not a quality from 0 to 6");
        _quality = q;
        return true;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        bool known = _fixed > 0 || _quantisers.Update(f, _bFrames);
        if (!known || _quality == 0)
        {
            Send(0, f);
            return;
        }
        var o = NewLike(f);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
            _planes[p].Run(f, o, p, _quality, _fixed, _fixed > 0 ? null : _quantisers, p == 0 ? 0 : In.Desc.Log2ChromaW, p == 0 ? 0 : In.Desc.Log2ChromaH, _soft);
        Graph.Recycle(f);
        Send(0, o);
    }
}
