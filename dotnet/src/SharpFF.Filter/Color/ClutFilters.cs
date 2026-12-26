// Port of the haldclut and lut1d filters of libavfilter/vf_lut3d.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class HaldClutFilter : SyncFilter
{
    private readonly Lut3dRunner _run = new();
    private bool _loaded;

    protected internal override void Init() => SetInputs(2);
    protected internal override void QueryFormats() => SetFormats(Options.Spec!.PixelFormats!);

    protected internal override void ConfigureInput(Link l)
    {
        if (l.DstPad == 0) return;
        int w = Math.Min(l.Width, l.Height), level = 1;
        while (level * level * level < w) level++;
        if (level * level * level != w) throw SharpFFException.InvalidData("The Hald CLUT width does not match the level");
        level *= level;
        if (level > 256) throw Invalid("Too large Hald CLUT");
        _run.Lut = new(level);
    }

    protected internal override void ConfigureOutput(Link o)
    {
        (o.Width, o.Height, o.TimeBase) = (In.Width, In.Height, In.TimeBase);
        Sync.ConfigureDual(In, Inputs[1]!, Options);
    }

    protected override void OnEvent()
    {
        var f = DualGet(out var clut);
        if (clut is not null)
        {
            if (!_loaded || Options.I("clut") == 1)
            {
                var d = Inputs[1]!.Desc;
                if (d.Comp[0].Depth > 16) LoadFloat(clut, d);
                else if (d.Comp[0].Depth > 8) Load<U16>(clut, d);
                else Load<U8>(clut, d);
                _loaded = true;
            }
            MakeWritable(f);
            _run.Mode = Options.I("interp");
            _run.Apply(f, In.Desc);
            VideoFilter.DropColorSideData(f);
        }
        Send(0, f);
    }

    private void LoadFloat(Frame f, PixFmtDescriptor d)
    {
        int n = _run.Lut.Size, w = Math.Min(f.Width, f.Height);
        for (int y = 0, i = 0; y < w; y++)
        {
            ReadOnlySpan<byte> r = f.Row(d.Comp[0].Plane, y, 4 * w), g = f.Row(d.Comp[1].Plane, y, 4 * w), b = f.Row(d.Comp[2].Plane, y, 4 * w);
            for (int x = 0; x < 4 * w; x += 4, i++)
                _run.Lut.Values[(i % n * n + i / n % n) * n + i / (n * n)] =
                    Vector128.Create(BinaryPrimitives.ReadSingleLittleEndian(r[x..]), BinaryPrimitives.ReadSingleLittleEndian(g[x..]), BinaryPrimitives.ReadSingleLittleEndian(b[x..]), 0);
        }
    }

    private void Load<T>(Frame f, PixFmtDescriptor d) where T : struct, IPix
    {
        int n = _run.Lut.Size, w = Math.Min(f.Width, f.Height);
        var layout = new RgbLayout(d);
        float max = (1 << d.Comp[0].Depth) - 1;
        for (int y = 0, i = 0; y < w; y++)
        {
            ReadOnlySpan<byte> r = layout.Row(f, 0, y), g = layout.Row(f, 1, y), b = layout.Row(f, 2, y);
            for (int x = 0; x < w * layout.Step; x += layout.Step, i++)
                _run.Lut.Values[(i % n * n + i / n % n) * n + i / (n * n)] = Vector128.Create(T.Get(r, x) / max, T.Get(g, x) / max, T.Get(b, x) / max, 0);
        }
    }
}

public sealed class Lut1dFilter : VideoFilter
{
    private readonly float[] _scale = [1, 1, 1];
    private readonly float[][] _lut = new float[3][];
    private readonly ushort[][] _table = new ushort[3][];
    private int _mode;

    protected internal override void QueryFormats() => SetFormats(Options.Spec!.PixelFormats!);

    protected internal override void Init()
    {
        _mode = Options.I("interp");
        if (Options.Get("file") is not { } file)
        {
            SetSize(32);
            float c = (float)(1.0 / 31);
            foreach (float[] l in _lut) for (int i = 0; i < 32; i++) l[i] = i * c;
            return;
        }
        string text;
        try { text = File.ReadAllText(file, System.Text.Encoding.Latin1); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw Invalid($"{file}: {e.Message}"); }
        int dot = file.LastIndexOf('.');
        var r = new Lut3dTable.Reader(text);
        switch (dot < 0 ? "" : file[(dot + 1)..].ToLowerInvariant())
        {
            case "cube" or "1dlut": ReadCube(r); break;
            case "csp": ReadCineSpace(r); break;
            default: throw Invalid("Unrecognized file type");
        }
        if (_lut[0] is null) throw SharpFFException.InvalidData("1D LUT is empty");
    }

    private void SetSize(int size)
    {
        if (size is < 2 or > 65536) throw Invalid("Too large or invalid 1D LUT size");
        for (int i = 0; i < 3; i++) _lut[i] = new float[size];
    }

    private static void Floats(ReadOnlySpan<char> s, Span<float> v) => Lut3dTable.Reader.Floats(s, v);

    private void Entry(string line, int i)
    {
        Span<float> v = stackalloc float[3];
        Floats(line, v);
        for (int c = 0; c < 3; c++) _lut[c][i] = v[c];
    }

    private void SetScale(ReadOnlySpan<float> min, ReadOnlySpan<float> max)
    {
        for (int i = 0; i < 3; i++) _scale[i] = Math.Min(Math.Max((float)(1.0 / (max[i] - min[i])), 0), 1);
    }

    private void ReadCineSpace(Lut3dTable.Reader r)
    {
        Span<float> v = stackalloc float[2], min = [0, 0, 0], max = [1, 1, 1], range = stackalloc float[3];
        if (!r.Line().StartsWith("CSPLUTV100", StringComparison.Ordinal)) throw Invalid("Not cineSpace LUT format");
        if (!r.Line().StartsWith("1D", StringComparison.Ordinal)) throw Invalid("Not 1D LUT format");
        bool metadata = false;
        while (true)
        {
            string line = r.Line();
            if (line.StartsWith("BEGIN METADATA", StringComparison.Ordinal)) { metadata = true; continue; }
            if (line.StartsWith("END METADATA", StringComparison.Ordinal)) { metadata = false; continue; }
            if (metadata) continue;
            for (int i = 0; i < 3; i++)
            {
                if (Lut3dTable.Reader.Integer(line, 0) != 2) throw SharpFFException.NotSupported("Unsupported number of pre-lut points.");
                Floats(r.Line(), v);
                (min[i], max[i]) = (v[0], v[1]);
                Floats(r.Line(), v);
                range[i] = v[1] - v[0];
                line = r.Line();
            }
            SetSize(Lut3dTable.Reader.Integer(line, 0));
            for (int i = 0; i < _lut[0].Length; i++)
            {
                Entry(r.Line(), i);
                for (int c = 0; c < 3; c++) _lut[c][i] *= range[c];
            }
            break;
        }
        SetScale(min, max);
    }

    private void ReadCube(Lut3dTable.Reader r)
    {
        Span<float> min = [0, 0, 0], max = [1, 1, 1], v = stackalloc float[2];
        while (r.TryLine() is { } line)
        {
            if (!line.StartsWith("LUT_1D_SIZE", StringComparison.Ordinal)) continue;
            SetSize(Lut3dTable.Reader.Integer(line, 12));
            for (int i = 0; i < _lut[0].Length; i++)
            {
                do
                {
                    while (true)
                    {
                        line = r.Raw();
                        if (line.StartsWith("DOMAIN_", StringComparison.Ordinal))
                        {
                            if (line.AsSpan(7).StartsWith("MIN ")) Floats(line.AsSpan(11), min);
                            else if (line.AsSpan(7).StartsWith("MAX ")) Floats(line.AsSpan(11), max);
                            else throw SharpFFException.InvalidData("invalid LUT file");
                        }
                        else if (line.StartsWith("LUT_1D_INPUT_RANGE ", StringComparison.Ordinal))
                        {
                            Floats(line.AsSpan(19), v);
                            min.Fill(v[0]);
                            max.Fill(v[1]);
                        }
                        else if (!line.StartsWith("TITLE", StringComparison.Ordinal)) break;
                    }
                }
                while (Lut3dTable.Reader.Skipped(line));
                Entry(line, i);
            }
            break;
        }
        SetScale(min, max);
    }

    private float Interpolate(float[] lut, float s)
    {
        int last = lut.Length - 1;
        if (_mode == 0) return lut[Math.Clamp((int)(s + .5f), 0, last)];
        int prev = Math.Clamp((int)s, 0, last), next = Math.Min(prev + 1, last);
        float d = s - prev, p = lut[prev], n = lut[next];
        if (_mode == 1) return p + (n - p) * d;
        if (_mode == 3) return p + (n - p) * ((1f - MathF.Cos((float)(d * Math.PI))) * .5f);
        float y0 = lut[Math.Max(prev - 1, 0)], y3 = lut[Math.Min(next + 1, last)];
        if (_mode == 2)
        {
            float d2 = d * d, a0 = y3 - n - y0 + p, a1 = y0 - p - a0, a2 = n - y0;
            return a0 * d * d2 + a1 * d2 + a2 * d + p;
        }
        float c1 = .5f * (n - y0), c2 = y0 - 2.5f * p + 2f * n - .5f * y3, c3 = .5f * (y3 - y0) + 1.5f * (p - n);
        return ((c3 * d + c2) * d + c1) * d + p;
    }

    protected internal override void ConfigureInput(Link l)
    {
        if (Depth == 32) return;
        // the result depends on one sample only
        int max = (1 << Depth) - 1;
        float factor = max;
        for (int c = 0; c < 3; c++)
        {
            float scale = _scale[c] / factor * (_lut[c].Length - 1);
            var t = _table[c] = new ushort[Depth > 8 ? 65536 : 256];
            for (int i = 0; i < t.Length; i++) t[i] = i > max ? t[max] : (ushort)Floats32(Interpolate(_lut[c], i * scale) * factor, max);
        }
    }

    private static int Floats32(float v, int max) => SharpFF.Filter.Floats.Clip(v, max);

    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        var layout = new RgbLayout(In.Desc);
        for (int c = 0; c < 3; c++)
            for (int y = 0; y < f.Height; y++)
            {
                var r = layout.Row(f, c, y);
                if (Depth == 32)
                {
                    float top = _lut[c].Length - 1, scale = _scale[c] * top;
                    for (int x = 0; x < f.Width; x++)
                    {
                        float v = Pix.F32(r, x);
                        v = float.IsNaN(v) ? 0 : Math.Clamp(v, float.MinValue, float.MaxValue);
                        Pix.F32(r, x, Interpolate(_lut[c], Math.Min(Math.Max(v * scale, 0), top)));
                    }
                }
                else if (Depth > 8) Apply<U16>(r, _table[c], layout.Step, f.Width);
                else Apply<U8>(r, _table[c], layout.Step, f.Width);
            }
        Send(0, f);
    }

    private static void Apply<T>(Span<byte> r, ReadOnlySpan<ushort> t, int step, int w) where T : struct, IPix
    {
        for (int x = 0; x < w * step; x += step) T.Put(r, x, t[T.Get(r, x) & t.Length - 1]);
    }

    protected override void OnOptionsChanged()
    {
        Init();
        ConfigureInput(In);
    }
}
