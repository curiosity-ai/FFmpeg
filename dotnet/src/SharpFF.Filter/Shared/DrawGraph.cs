// Port of libavfilter/f_drawgraph.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>drawgraph and adrawgraph: plots metadata values.</summary>
public sealed class DrawGraphFilter : Filter
{
    private readonly string[] _keys = new string[4];
    private readonly Expr[] _colors = new Expr[4];
    private readonly int[] _previous = new int[4];
    private readonly bool[] _started = new bool[4];
    private readonly List<float>[] _values = [[], [], [], []];
    private readonly double[] _vars = new double[3];
    private int _w, _h, _mode, _slide, _x;
    private float _min, _max;
    private uint _bg;
    private long _previousPts = FFConst.NoPts;
    private Frame? _picture;

    public DrawGraphFilter(MediaType t) => (InputTypes, OutputTypes) = ([t], [MediaType.Video]);

    protected internal override void Init()
    {
        (_min, _max, _mode, _slide) = (Options.F("min"), Options.F("max"), Options.I("mode"), Options.I("slide"));
        if (_max <= _min) throw SharpFFException.InvalidArgument("max is same or lower than min");
        (_w, _h) = ParseUtils.VideoSize(Options.Str("size"));
        uint c = Options.Color("bg");
        _bg = BinaryPrimitives.ReverseEndianness(c);
        for (int i = 0; i < 4; i++)
        {
            _keys[i] = Options.Str($"m{i + 1}");
            _colors[i] = Expr.Parse(Options.Str($"fg{i + 1}"), ["MAX", "MIN", "VAL"]);
        }
        (_vars[0], _vars[1]) = (_max, _min);
    }

    protected internal override void QueryFormats() => Out.Out.Formats = ValueSet<int>.Of((int)PixelFormat.Rgba);

    protected internal override void ConfigureOutput(Link o)
    {
        var rate = ParseUtils.VideoRate(Options.Str("rate"));
        (o.Width, o.Height, o.Sar, o.FrameRate, o.TimeBase) = (_w, _h, new(1, 1), rate, rate.Invert());
    }

    private void Clear(Frame f)
    {
        for (int y = 0; y < _h; y++)
        {
            var r = f.Row(0, y, 4 * _w);
            for (int x = 0; x < r.Length; x += 4) BinaryPrimitives.WriteUInt32LittleEndian(r[x..], _bg);
        }
    }

    /// <summary>One column of the picture.</summary>
    private readonly ref struct Column(Frame f, int x)
    {
        private readonly Span<byte> _d = f.Data(0)[(4 * x)..];
        private readonly int _stride = f.Stride(0);
        public uint this[int y]
        {
            get => BinaryPrimitives.ReadUInt32LittleEndian(_d[(y * _stride)..]);
            set => BinaryPrimitives.WriteUInt32LittleEndian(_d[(y * _stride)..], value);
        }
    }

    private void Plot(Frame o, int i, float v, bool clear)
    {
        if (_x >= _w) return; // C writes behind the picture
        _vars[2] = v;
        double color = _colors[i].Eval(_vars);
        uint fg = color < 9.2e18 && color > -9.2e18 ? (uint)(long)color : 0;
        int y = (int)((_h - 1) * (1 - (v - _min) / (_max - _min)));
        var c = new Column(o, _x);
        switch (_mode)
        {
            case 0:
                if (clear) for (int j = 0; j < _h; j++) c[j] = _bg;
                uint old = c[y];
                for (int j = y; j < _h; j++)
                {
                    bool stop = old != _bg && c[j] != old || c[Math.Min(j + 1, _h - 1)] != old;
                    c[j] = fg;
                    if (stop) break;
                }
                break;
            case 1:
                if (clear) for (int j = 0; j < _h; j++) c[j] = _bg;
                c[y] = fg;
                break;
            case 2:
                if (!_started[i]) (_started[i], _previous[i]) = (true, y);
                if (clear) for (int j = 0; j < _h; j++) if (j != y) c[j] = _bg;
                for (int j = Math.Min(y, _previous[i]); j <= Math.Max(y, _previous[i]); j++) c[j] = fg;
                _previous[i] = y;
                break;
        }
    }

    private void Scroll(Frame o)
    {
        if (_slide == 0)
        {
            _x = 0;
            Clear(o);
        }
        else if (_slide == 1) _x = 0;
        else
        {
            _x = _slide == 2 ? _w - 1 : 0;
            for (int y = 0; y < _h; y++)
            {
                var r = o.Row(0, y, 4 * _w);
                if (_slide == 2) r[4..].CopyTo(r); else r[..^4].CopyTo(r[4..]);
            }
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_picture is null) Clear(_picture = NewVideo(Out));
        else if (_slide == 4) { }
        if (_slide != 4 || _values[0].Count == 0) _picture.CopyProps(f);
        bool first = true;
        for (int i = 0; i < 4; i++)
        {
            float v = float.NaN;
            if (_keys[i].Length > 0 && FrameMetadata.Get(f, _keys[i]) is { } s && FrameMetadata.TryNumber(s, out double d)) v = CMath.FFMin(CMath.FFMax((float)d, _min), _max);
            if (_slide == 4)
            {
                _values[i].Add(v);
                continue;
            }
            if (float.IsNaN(v)) continue;
            if (first)
            {
                MakeWritable(_picture);
                if (_x >= _w || _slide == 3) Scroll(_picture);
            }
            Plot(_picture, i, v, first && _slide > 0);
            first = false;
        }
        _x++;
        long pts = Rescale(f.Pts, In.TimeBase, Out.TimeBase), duration = Rescale(f.Duration, In.TimeBase, Out.TimeBase);
        Graph.Recycle(f);
        if (_slide == 4 || pts == _previousPts) return;
        var c = Clone(_picture);
        (c.Pts, c.Duration, _previousPts) = (pts, duration, pts);
        Send(0, c);
    }

    protected override void OnEof(int pad, long pts)
    {
        int n = _values[0].Count;
        if (_slide == 4 && n > 0)
        {
            _x = 0;
            MakeWritable(_picture!);
            int step = (int)(((long)n + _w - 1) / _w);
            for (int k = 0; k < n; k++)
            {
                for (int i = 0; i < 4; i++) if (!float.IsNaN(_values[i][k])) Plot(_picture!, i, _values[i][k], false);
                if ((k + 1) % step == 0) _x++;
            }
            _picture!.Pts = 0;
            Send(0, _picture);
            _picture = null;
        }
        base.OnEof(pad, pts);
    }

    public override void Dispose() => _picture?.Dispose();
}
