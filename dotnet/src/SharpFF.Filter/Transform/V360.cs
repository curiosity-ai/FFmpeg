// Port of libavfilter/vf_v360.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterLate()
    {
        Add("v360", static () => new V360Filter());
        RegisterLater();
    }

    static partial void RegisterLater();
}

/// <summary>Converts 360 degree videos between projections.</summary>
public sealed class V360Filter : VideoFilter
{
    private const int Equirect = 0, Cube3x2 = 1, Cube6x1 = 2, Eac = 3, Flat = 4, DualFisheye = 5, Barrel = 6, Cube1x6 = 7, Stereographic = 8, Mercator = 9, Ball = 10, Hammer = 11, Sinusoidal = 12,
        Fisheye = 13, Pannini = 14, Cylindrical = 15, Perspective = 16, Tetrahedron = 17, BarrelSplit = 18, TsPyramid = 19, HEquirect = 20, Equisolid = 21, Orthographic = 22, Octahedron = 23, CylindricalEa = 24;

    private delegate int OutTransform(int i, int j, int width, int height, Span<float> vec);
    private delegate int InTransform(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv);

    /// <summary>For every output sample of a plane size the input samples and their weights (sum 16384).</summary>
    private sealed class Map
    {
        /// <summary>Index of the first sample, or -1 if the window is not a plain block of samples.</summary>
        public int[] First = [];
        public int[] Positions = [];
        public short[] Weights = [];
        public int Width, Height, Stride;
    }

    private readonly V360Projections _p = new();
    private int _in, _out, _interp, _reset, _width, _height, _size;
    private float _yaw, _pitch, _roll, _dFov, _idFov, _hOffset, _vOffset;
    private bool _hFlip, _vFlip, _dFlip, _ihFlip, _ivFlip, _inTranspose, _outTranspose, _alpha;
    private readonly float[] _rotation = [1, 0, 0, 0], _inverse = new float[4];
    private readonly Map[] _maps = [new(), new()];
    private readonly int[] _inOffset = new int[4], _outOffsetX = new int[4], _outOffsetY = new int[4];
    private bool _stereo;
    private byte[]? _mask;
    private byte[] _plane = [];

    private static readonly string[] s_options =
    [
        "input", "output", "interp", "w", "h", "in_pad", "out_pad", "fin_pad", "fout_pad", "yaw", "pitch", "roll", "h_fov", "v_fov", "d_fov", "h_flip", "v_flip", "d_flip",
        "ih_flip", "iv_flip", "in_trans", "out_trans", "ih_fov", "iv_fov", "id_fov", "h_offset", "v_offset", "alpha_mask", "reset_rot",
    ];

    /// <summary>The C code changes its option fields while it configures the output, so a command must only set the field that it names.</summary>
    private void Read(string name)
    {
        float f = Options.F(name);
        int i = Options.I(name);
        switch (name)
        {
            case "input": _in = i; break;
            case "output": _out = i; break;
            case "interp": _interp = i; break;
            case "w": _width = i; break;
            case "h": _height = i; break;
            case "in_pad": _p._inPad = f; break;
            case "out_pad": _p._outPad = f; break;
            case "fin_pad": _p._finPad = i; break;
            case "fout_pad": _p._foutPad = i; break;
            case "yaw": _yaw = f; break;
            case "pitch": _pitch = f; break;
            case "roll": _roll = f; break;
            case "h_fov": _p._hFov = f; break;
            case "v_fov": _p._vFov = f; break;
            case "d_fov": _dFov = f; break;
            case "h_flip": _hFlip = i != 0; break;
            case "v_flip": _vFlip = i != 0; break;
            case "d_flip": _dFlip = i != 0; break;
            case "ih_flip": _ihFlip = i != 0; break;
            case "iv_flip": _ivFlip = i != 0; break;
            case "in_trans": _inTranspose = i != 0; break;
            case "out_trans": _outTranspose = i != 0; break;
            case "ih_fov": _p._ihFov = f; break;
            case "iv_fov": _p._ivFov = f; break;
            case "id_fov": _idFov = f; break;
            case "h_offset": _hOffset = f; break;
            case "v_offset": _vOffset = f; break;
            case "alpha_mask": _alpha = i != 0; break;
            case "reset_rot": _reset = i; break;
        }
    }

    protected internal override void Init()
    {
        foreach (string n in s_options) Read(n);
        _size = _interp switch { 0 => 1, 1 => 2, 2 => 3, _ => 4 };
    }

    protected internal override void QueryFormats() => SetFormats(List(_alpha ? "v360.alpha_pix_fmts" : "v360.pix_fmts"));

    protected override bool OnCommand(string cmd, string arg)
    {
        if (_reset <= 0) _yaw = _pitch = _roll = 0;
        if (_reset < 0) _reset = 0;
        if (!Options.SetRuntime(Name, cmd, arg)) return false;
        Read(cmd);
        if (_reset != 0) (_rotation[0], _rotation[1], _rotation[2], _rotation[3]) = (1, 0, 0, 0);
        ConfigureOutput(Out);
        return true;
    }

    private static float Radians(double degrees, float div) => (float)(degrees * Math.PI / div);
    private static float Degrees(float radians) => (float)(radians * 360f / Math.PI);

    private static void SetFieldOfView(int format, float fov, float w, float h, ref float hFov, ref float vFov)
    {
        static float Hypot(float a, float b) => (float)Math.Sqrt((double)a * a + (double)b * b);
        float d, l;
        switch (format)
        {
            case Equirect:
                (hFov, vFov) = (fov, fov * 0.5f);
                break;
            case Orthographic:
                d = 0.5f * Hypot(w, h);
                l = MathF.Sin(Radians(fov, 360f)) / d;
                (hFov, vFov) = (Degrees(MathF.Asin(w * 0.5f * l)), Degrees(MathF.Asin(h * 0.5f * l)));
                if (fov > 180f) (hFov, vFov) = (180f - hFov, 180f - vFov);
                break;
            case Equisolid:
                d = 0.5f * Hypot(w, h);
                l = d / MathF.Sin(Radians(fov, 720f));
                (hFov, vFov) = (Degrees(2f * MathF.Asin(w * 0.5f / l)), Degrees(2f * MathF.Asin(h * 0.5f / l)));
                break;
            case Stereographic:
                d = 0.5f * Hypot(w, h);
                l = d / MathF.Tan(Radians(fov, 720f));
                (hFov, vFov) = (Degrees(2f * MathF.Atan2(w * 0.5f, l)), Degrees(2f * MathF.Atan2(h * 0.5f, l)));
                break;
            case DualFisheye:
                d = Hypot(w * 0.5f, h);
                (hFov, vFov) = (0.5f * w / d * fov, h / d * fov);
                break;
            case Fisheye:
                d = Hypot(w, h);
                (hFov, vFov) = (w / d * fov, h / d * fov);
                break;
            default:
                float da = MathF.Tan(Radians(0.5f * Math.Min(fov, 359f), 180f));
                d = Hypot(w, h);
                (hFov, vFov) = (Degrees(MathF.Atan2(da * w, d)), Degrees(MathF.Atan2(da * h, d)));
                if (hFov < 0f) hFov += 360f;
                if (vFov < 0f) vFov += 360f;
                break;
        }
    }

    private static (int W, int H) MinSize(int projection) => projection switch
    {
        Cube3x2 => (3, 2),
        Cube1x6 => (1, 6),
        Cube6x1 => (6, 1),
        Eac => (5, 9),
        Barrel => (5, 2),
        BarrelSplit => (3, 4),
        DualFisheye => (2, 1),
        _ => (1, 1),
    };

    private void CheckSize(int projection, int w, int h, bool transposed, string what)
    {
        int cw = MathUtil.CeilRShift(w, In.Desc.Log2ChromaW), ch = MathUtil.CeilRShift(h, In.Desc.Log2ChromaH);
        if (transposed) (cw, ch) = (ch, cw);
        var (mw, mh) = MinSize(projection);
        if (cw < mw || ch < mh) throw Invalid($"{what} {cw}x{ch} is too small for the projection (requires at least {mw}x{mh} per plane)");
    }

    private void ReadCube(string prefix, int[] order, int[] rotation, bool byDirection)
    {
        string faces = Options.Get(prefix + "_forder") ?? "", turns = Options.Get(prefix + "_frot") ?? "";
        if (faces.Length < 6 || turns.Length < 6) throw Invalid($"Incomplete {prefix}_forder or {prefix}_frot option");
        for (int face = 0; face < 6; face++)
        {
            int direction = "rludfb".IndexOf(faces[face], StringComparison.Ordinal), turn = "0123".IndexOf(turns[face], StringComparison.Ordinal);
            if (direction < 0 || turn < 0) throw Invalid($"Incorrect symbol in {prefix}_forder or {prefix}_frot");
            if (byDirection) order[direction] = face;
            else order[face] = direction;
            rotation[face] = turn;
        }
    }

    private static (float H, float V) DefaultFieldOfView(int projection) => projection switch
    {
        Cylindrical or Flat => (90f, 45f),
        Equisolid or Orthographic or Stereographic or DualFisheye or Fisheye => (180f, 180f),
        _ => (360f, 180f),
    };

    private float Tan(float fov) => MathF.Tan(Radians(fov, 360f));

    private static int Dimension(float v) => float.IsFinite(v) && v >= 1f && v <= short.MaxValue ? Round(v) : throw SharpFFException.InvalidArgument($"Output size {v} is outside the allowed range");

    /// <summary>The conversion from vectors to the input and the size of an equivalent equirectangular picture.</summary>
    private InTransform PrepareInput(int w, int h, out float wf, out float hf)
    {
        var p = _p;
        (wf, hf) = (w, h);
        switch (_in)
        {
            case Equirect: p.PrepareEquirectIn(); return p.XyzToEquirect;
            case Cube3x2: ReadCube("in", p._inCubemapFaceOrder, p._inCubemapFaceRotation, true); wf = w / 3f * 4f; return p.XyzToCube3x2;
            case Cube1x6: ReadCube("in", p._inCubemapFaceOrder, p._inCubemapFaceRotation, true); (wf, hf) = (w * 4f, h / 3f); return p.XyzToCube1x6;
            case Cube6x1: ReadCube("in", p._inCubemapFaceOrder, p._inCubemapFaceRotation, true); (wf, hf) = (w / 3f * 2f, h * 2f); return p.XyzToCube6x1;
            case Eac: p.PrepareEacIn(); hf = h / 9f * 8f; return p.XyzToEac;
            case Flat: p.PrepareFlatIn(); return p.XyzToFlat;
            case DualFisheye: p.PrepareDfisheyeIn(); return p.XyzToDfisheye;
            case Barrel: wf = w / 5f * 4f; return p.XyzToBarrel;
            case Stereographic: p.PrepareStereographicIn(); hf = h / 2f; return p.XyzToStereographic;
            case Mercator: hf = h / 2f; return p.XyzToMercator;
            case Ball: hf = h / 2f; return p.XyzToBall;
            case Hammer: return p.XyzToHammer;
            case Sinusoidal: return p.XyzToSinusoidal;
            case Fisheye: p.PrepareFisheyeIn(); wf = w * 2; return p.XyzToFisheye;
            case Pannini: return p.XyzToPannini;
            case Cylindrical: p.PrepareCylindricalIn(); hf = h * 2f; return p.XyzToCylindrical;
            case CylindricalEa: p.PrepareCylindricaleaIn(); return p.XyzToCylindricalea;
            case Tetrahedron: return p.XyzToTetrahedron;
            case BarrelSplit: wf = w * 4f / 3f; return p.XyzToBarrelsplit;
            case TsPyramid: return p.XyzToTspyramid;
            case HEquirect: wf = w * 2f; return p.XyzToHequirect;
            case Equisolid: p.PrepareEquisolidIn(); hf = h / 2f; return p.XyzToEquisolid;
            case Orthographic: p.PrepareOrthographicIn(); hf = h / 2f; return p.XyzToOrthographic;
            case Octahedron: hf = h / 2f; return p.XyzToOctahedron;
            default: throw Invalid("Specified input format is not handled");
        }
    }

    private (OutTransform Transform, Action? Prepare, float W, float H) Output(float w, float h)
    {
        var p = _p;
        void Cube() => ReadCube("out", p._outCubemapDirectionOrder, p._outCubemapFaceRotation, false);
        return _out switch
        {
            Equirect => (p.EquirectToXyz, p.PrepareEquirectOut, w, h),
            Cube3x2 => (p.Cube3x2ToXyz, Cube, w / 4f * 3f, h),
            Cube1x6 => (p.Cube1x6ToXyz, Cube, w / 4f, h * 3f),
            Cube6x1 => (p.Cube6x1ToXyz, Cube, w / 2f * 3f, h / 2f),
            Eac => (p.EacToXyz, p.PrepareEacOut, w, h / 8f * 9f),
            Flat => (p.FlatToXyz, p.PrepareFlatOut, w, h),
            DualFisheye => (p.DfisheyeToXyz, p.PrepareFisheyeOut, w, h),
            Barrel => (p.BarrelToXyz, null, w / 4f * 5f, h),
            Stereographic => (p.StereographicToXyz, p.PrepareStereographicOut, w, h * 2f),
            Mercator => (p.MercatorToXyz, null, w, h * 2f),
            Ball => (p.BallToXyz, null, w, h * 2f),
            Hammer => (p.HammerToXyz, null, w, h),
            Sinusoidal => (p.SinusoidalToXyz, null, w, h),
            Fisheye => (p.FisheyeToXyz, p.PrepareFisheyeOut, w * 0.5f, h),
            Pannini => (p.PanniniToXyz, null, w, h),
            Cylindrical => (p.CylindricalToXyz, p.PrepareCylindricalOut, w, h * 0.5f),
            CylindricalEa => (p.CylindricaleaToXyz, p.PrepareCylindricaleaOut, w, h),
            Perspective => (p.PerspectiveToXyz, null, w / 2f, h),
            Tetrahedron => (p.TetrahedronToXyz, null, w, h),
            BarrelSplit => (p.BarrelsplitToXyz, null, w / 4f * 3f, h),
            TsPyramid => (p.TspyramidToXyz, null, w, h),
            HEquirect => (p.HequirectToXyz, null, w / 2f, h),
            Equisolid => (p.EquisolidToXyz, p.PrepareEquisolidOut, w, h * 2f),
            Orthographic => (p.OrthographicToXyz, p.PrepareOrthographicOut, w, h * 2f),
            Octahedron => (p.OctahedronToXyz, null, w, h * 2f),
            _ => throw Invalid("Specified output format is not handled"),
        };
    }

    protected internal override void ConfigureOutput(Link o)
    {
        var d = In.Desc;
        int inStereo = Options.I("in_stereo"), outStereo = Options.I("out_stereo");
        int w = inStereo == 1 ? In.Width / 2 : In.Width, h = inStereo == 2 ? In.Height / 2 : In.Height, inW = w, inH = h;
        int offsetX = inStereo == 1 ? w : 0, offsetY = inStereo == 2 ? h : 0;
        for (int i = 0; i < 4; i++)
        {
            int pw = PlaneW(In, i), ph = PlaneH(In, i), sx = i is 1 or 2 ? d.Log2ChromaW : 0, sy = i is 1 or 2 ? d.Log2ChromaH : 0;
            _inOffset[i] = Math.Min(MathUtil.CeilRShift(offsetX, sx), pw - MathUtil.CeilRShift(w, sx)) + Math.Min(MathUtil.CeilRShift(offsetY, sy), ph - MathUtil.CeilRShift(h, sy)) * pw;
        }
        var (dh, dv) = DefaultFieldOfView(_in);
        if (_p._ihFov == 0f) _p._ihFov = dh;
        if (_p._ivFov == 0f) _p._ivFov = dv;
        if (_idFov > 0f) SetFieldOfView(_in, _idFov, w, h, ref _p._ihFov, ref _p._ivFov);
        if (w is < 1 or > short.MaxValue || h is < 1 or > short.MaxValue) throw Invalid("Input dimensions are outside the allowed range");
        CheckSize(_in, w, h, _inTranspose, "Input");
        var input = PrepareInput(w, h, out float wf, out float hf);
        var (output, prepare, ow, oh) = Output(wf, hf);
        (w, h) = (Round(ow), Round(oh));
        bool byFov = _p._hFov > 0f && _p._vFov > 0f && _out == Flat && _dFov == 0f;
        if (_width > 0 && _height <= 0 && byFov) (w, h) = (_width, Dimension(_width / Tan(_p._hFov) * Tan(_p._vFov)));
        else if (_width <= 0 && _height > 0 && byFov) (w, h) = (Dimension(_height / Tan(_p._vFov) * Tan(_p._hFov)), _height);
        else if (_width > 0 && _height > 0) (w, h) = (_width, _height);
        else if (_width > 0 || _height > 0) throw Invalid("Both width and height values should be specified");
        else if (_outTranspose != _inTranspose) (w, h) = (h, w);
        if (w is < 1 or > short.MaxValue || h is < 1 or > short.MaxValue) throw Invalid($"Output dimensions {w}x{h} are outside the allowed range");
        (_width, _height) = (w, h);
        (dh, dv) = DefaultFieldOfView(_out);
        if (_p._hFov == 0f) _p._hFov = dh;
        if (_p._vFov == 0f) _p._vFov = dv;
        if (_dFov > 0f) SetFieldOfView(_out, _dFov, w, h, ref _p._hFov, ref _p._vFov);
        prepare?.Invoke();
        CheckSize(_out, w, h, _outTranspose, "Output");
        _stereo = outStereo != 0;
        for (int i = 0; i < 4; i++)
        {
            _outOffsetX[i] = outStereo == 1 ? MathUtil.CeilRShift(w, i is 1 or 2 ? d.Log2ChromaW : 0) : 0;
            _outOffsetY[i] = outStereo == 2 ? MathUtil.CeilRShift(h, i is 1 or 2 ? d.Log2ChromaH : 0) : 0;
        }
        (o.Width, o.Height) = (outStereo == 1 ? 2 * w : w, outStereo == 2 ? 2 * h : h);
        _plane = new byte[In.Width * In.Height * ((d.Comp[0].Depth + 7) >> 3)];
        _mask = _alpha && d.Has(PixFmtFlags.Alpha) ? new byte[w * h] : null;
        SetRotation();
        bool subsampled = (d.Log2ChromaW | d.Log2ChromaH) != 0;
        for (int i = 0; i < (subsampled ? 2 : 1); i++)
        {
            int sx = i * d.Log2ChromaW, sy = i * d.Log2ChromaH;
            BuildMap(i, input, output, MathUtil.CeilRShift(w, sx), MathUtil.CeilRShift(h, sy), MathUtil.CeilRShift(inW, sx), MathUtil.CeilRShift(inH, sy), PlaneW(In, i));
        }
    }

    private static void Multiply(Span<float> c, ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        c[0] = a[0] * b[0] - a[1] * b[1] - a[2] * b[2] - a[3] * b[3];
        c[1] = a[1] * b[0] + a[0] * b[1] + a[2] * b[3] - a[3] * b[2];
        c[2] = a[2] * b[0] + a[0] * b[2] + a[3] * b[1] - a[1] * b[3];
        c[3] = a[3] * b[0] + a[0] * b[3] + a[1] * b[2] - a[2] * b[1];
    }

    /// <summary>calculate_rotation: adds the rotation of the options to the one so far.</summary>
    private void SetRotation()
    {
        string order = Options.Get("rorder") ?? "";
        Span<int> axes = stackalloc int[3];
        for (int i = 0; i < 3; i++)
        {
            axes[i] = i < order.Length ? "ypr".IndexOf(char.ToLowerInvariant(order[i]), StringComparison.Ordinal) : -1;
            if (axes[i] >= 0) continue;
            (axes[0], axes[1], axes[2]) = (0, 1, 2);
            break;
        }
        float y = Radians(_yaw, 180f) * 0.5f, p = Radians(_pitch, 180f) * 0.5f, r = Radians(_roll, 180f) * 0.5f;
        ReadOnlySpan<float> m = [MathF.Cos(y), 0f, MathF.Sin(y), 0f, MathF.Cos(p), MathF.Sin(p), 0f, 0f, MathF.Cos(r), 0f, 0f, MathF.Sin(r)];
        Span<float> a = stackalloc float[4], b = stackalloc float[4];
        Multiply(a, _rotation, m.Slice(4 * axes[0], 4));
        Multiply(b, a, m.Slice(4 * axes[1], 4));
        Multiply(_rotation, b, m.Slice(4 * axes[2], 4));
        (_inverse[0], _inverse[1], _inverse[2], _inverse[3]) = (_rotation[0], -_rotation[1], -_rotation[2], -_rotation[3]);
    }

    private static void Normalize(Span<float> v)
    {
        float norm = MathF.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);
        v[0] /= norm;
        v[1] /= norm;
        v[2] /= norm;
    }

    /// <summary>v360_slice.</summary>
    private void BuildMap(int plane, InTransform input, OutTransform output, int width, int height, int inW, int inH, int stride)
    {
        var map = _maps[plane];
        int n = _size, size = n * n, count = width * height;
        if (map.First.Length != count) (map.First, map.Positions, map.Weights) = (new int[count], new int[n > 1 ? count * size : 0], new short[n > 1 ? count * size : 0]);
        (map.Width, map.Height, map.Stride) = (width, height, stride);
        Span<float> v = stackalloc float[4], q = stackalloc float[4], r = stackalloc float[4];
        Span<short> us = stackalloc short[16], vs = stackalloc short[16];
        us.Clear();
        vs.Clear();
        Span<float> cu = stackalloc float[4], cv = stackalloc float[4];
        float du = 0f, dv = 0f;
        int last = (PlaneH(In, plane) - 1) * stride + stride - 1, first = n switch { 4 => 0, _ => 1 };
        for (int j = 0; j < height; j++)
            for (int i = 0; i < width; i++)
            {
                int at = j * width + i;
                int visible = _outTranspose ? output(j, i, height, width, v) : output(i, j, width, height, v);
                if (!float.IsFinite(v[0]) || !float.IsFinite(v[1]) || !float.IsFinite(v[2])) (v[0], v[1], v[2]) = (0f, 0f, 1f);
                v[0] += _hOffset;
                v[1] += _vOffset;
                Normalize(v);
                (q[0], q[1], q[2], q[3]) = (0f, v[0], v[1], v[2]);
                Multiply(r, _rotation, q);
                Multiply(q, r, _inverse);
                (v[0], v[1], v[2]) = (q[1], q[2], q[3]);
                Normalize(v);
                if (_hFlip) v[0] = -v[0];
                if (_vFlip) v[1] = -v[1];
                if (_dFlip) v[2] = -v[2];
                visible &= _inTranspose ? input(v, inH, inW, vs, us, ref du, ref dv) : input(v, inW, inH, us, vs, ref du, ref dv);
                if (_ihFlip) foreach (ref short u in us) u = (short)(inW - 1 - u);
                if (_ivFlip) foreach (ref short u in vs) u = (short)(inH - 1 - u);
                if (plane == 0 && _mask is not null) _mask[at] = (byte)visible;
                if (n == 1)
                {
                    int k = (Round(dv) + 1 & 3) * 4 + (Round(du) + 1 & 3);
                    map.First[at] = Math.Clamp(vs[k] * stride + us[k], 0, last);
                    continue;
                }
                var positions = map.Positions.AsSpan(at * size, size);
                var weights = map.Weights.AsSpan(at * size, size);
                if (n == 2)
                {
                    weights[0] = (short)Round((1f - du) * (1f - dv) * 16385f);
                    weights[1] = (short)Round(du * (1f - dv) * 16385f);
                    weights[2] = (short)Round((1f - du) * dv * 16385f);
                    weights[3] = (short)Round(du * dv * 16385f);
                }
                else
                {
                    Coefficients(du, cu);
                    Coefficients(dv, cv);
                }
                bool block = true;
                for (int y = 0; y < n; y++)
                    for (int x = 0; x < n; x++)
                    {
                        int k = (y + first) * 4 + x + first, p = Math.Clamp(vs[k] * stride + us[k], 0, last);
                        positions[y * n + x] = p;
                        block &= p == positions[0] + y * stride + x;
                        if (n > 2) weights[y * n + x] = (short)Round(cu[x] * cv[y] * 16385f);
                    }
                map.First[at] = block ? positions[0] : -1;
            }
    }

    private void Coefficients(float t, Span<float> c)
    {
        float sum = 0f;
        switch (_interp)
        {
            case 2: // lagrange9
                c[0] = (t - 1f) * (t - 2f) * 0.5f;
                c[1] = -t * (t - 2f);
                c[2] = t * (t - 1f) * 0.5f;
                return;
            case 3: // cubic
                float tt = t * t, ttt = t * t * t;
                c[0] = -t / 3f + tt / 2f - ttt / 6f;
                c[1] = 1f - t / 2f - tt + ttt / 2f;
                c[2] = t + tt / 2f - ttt / 2f;
                c[3] = -t / 6f + ttt / 6f;
                return;
            case 5: // spline16
                c[0] = ((-1f / 3f * t + 0.8f) * t - 7f / 15f) * t;
                c[1] = ((t - 9f / 5f) * t - 0.2f) * t + 1f;
                c[2] = ((6f / 5f - t) * t + 0.8f) * t;
                c[3] = ((1f / 3f * t - 0.2f) * t - 2f / 15f) * t;
                return;
            case 7: // mitchell
                const float b = 1f / 3f;
                const float p0 = (6f - 2f * b) / 6f, p2 = (-18f + 12f * b + 6f * b) / 6f, p3 = (12f - 9f * b - 6f * b) / 6f;
                const float q0 = (8f * b + 24f * b) / 6f, q1 = (-12f * b - 48f * b) / 6f, q2 = (6f * b + 30f * b) / 6f, q3 = (-b - 6f * b) / 6f;
                for (int i = 0; i < 4; i++)
                {
                    float x = MathF.Abs(t - i + 1f);
                    c[i] = x < 1f ? (p0 + x * x * (p2 + x * p3)) * (p0 + x * x * (p2 + x * p3 / 2f) / 4f)
                        : x < 2f ? (q0 + x * (q1 + x * (q2 + x * q3))) * (q0 + x * (q1 + x * (q2 + x / 2f * q3) / 2f) / 2f) : 0f;
                    sum += c[i];
                }
                for (int i = 0; i < 4; i++) c[i] /= sum;
                return;
            default:
                for (int i = 0; i < 4; i++)
                {
                    float x = _interp == 4 ? (float)(Math.PI * (t - i + 1)) : t - (i - 1);
                    if (x == 0f) c[i] = 1f;
                    else if (_interp == 4) c[i] = MathF.Sin(x) * MathF.Sin(x / 2f) / (x * x / 2f);
                    else c[i] = MathF.Exp(-2f * x * x) * MathF.Exp(-x * x / 2f);
                    sum += c[i];
                }
                for (int i = 0; i < 4; i++) c[i] /= sum;
                return;
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        var d = In.Desc;
        int bytes = d.Comp[0].Depth > 8 ? 2 : 1;
        bool subsampled = (d.Log2ChromaW | d.Log2ChromaH) != 0;
        for (int p = 0; p < d.PlaneCount; p++)
        {
            var map = _maps[subsampled && p is 1 or 2 && subsampled ? 1 : 0];
            bool masked = p == 3 && _mask is not null;
            int pw = PlaneW(In, p) * bytes, ph = PlaneH(In, p), samples = PlaneW(In, p) * ph;
            if (!masked) for (int y = 0; y < ph; y++) f.Row(p, y, pw).CopyTo(_plane.AsSpan(y * pw));
            for (int eye = 0; eye < (_stereo ? 2 : 1); eye++)
            {
                int top = eye * _outOffsetY[p], left = eye * _outOffsetX[p], offset = eye * _inOffset[p], rows = Math.Min(map.Height, PlaneH(Out, p) - top);
                for (int y = 0; y < rows; y++)
                {
                    var row = o.Row(p, y + top, Math.Min(left + map.Width, PlaneW(Out, p)) * bytes)[(left * bytes)..];
                    if (masked) WriteMask(row, _mask.AsSpan(y * map.Width, map.Width), d.Comp[0].Depth);
                    else if (bytes == 1) Remap8(row, _plane.AsSpan(offset, samples - offset), map, y);
                    else Remap16(row, _plane.AsSpan(2 * offset, 2 * (samples - offset)), map, y);
                }
            }
        }
        Send(0, o);
        Graph.Recycle(f);
    }

    private static void WriteMask(Span<byte> d, ReadOnlySpan<byte> mask, int depth)
    {
        if (depth <= 8) for (int x = 0; x < d.Length; x++) d[x] = (byte)(255 * mask[x]);
        else for (int x = 0; x < d.Length / 2; x++) BinaryPrimitives.WriteUInt16LittleEndian(d[(2 * x)..], (ushort)(((1 << depth) - 1) * mask[x]));
    }

    /// <summary>Whole groups of 16 pixels: fetches the 2x2 samples of each one, then weights them together.</summary>
    private static int Linear8(Span<byte> d, ReadOnlySpan<byte> s, ReadOnlySpan<int> first, ReadOnlySpan<int> positions, ReadOnlySpan<short> weights, int stride)
    {
        Span<uint> quads = stackalloc uint[16];
        int x = 0;
        for (; x <= d.Length - 16; x += 16)
        {
            var f = first.Slice(x, 16);
            for (int i = 0; i < quads.Length; i++)
            {
                int p = f[i];
                if (p >= 0) quads[i] = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(p, 2)) | (uint)BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(p + stride, 2)) << 16;
                else
                {
                    var at = positions.Slice(4 * (x + i), 4);
                    quads[i] = (uint)(s[at[0]] | s[at[1]] << 8 | s[at[2]] << 16 | s[at[3]] << 24);
                }
            }
            var w = weights.Slice(4 * x, 64);
            Vector256<int> a = Weighted(quads, w), b = Weighted(quads[8..], w[32..]);
            var v = Avx2.PackSignedSaturate(a, b);
            var o = Vector128.Create(v.GetLower().AsInt64().ToScalar(), v.GetUpper().AsInt64().ToScalar());
            var h = Vector128.Create(v.GetLower().AsInt64().GetElement(1), v.GetUpper().AsInt64().GetElement(1));
            Sse2.PackUnsignedSaturate(o.AsInt16(), h.AsInt16()).CopyTo(d.Slice(x, 16));
        }
        return x;
    }

    /// <summary>Whole groups of eight pixels of 4 x 4 samples; returns the number of pixels.</summary>
    private static int Cubic<T>(Span<byte> d, ReadOnlySpan<byte> s, ReadOnlySpan<int> first, ReadOnlySpan<int> positions, ReadOnlySpan<short> weights, int stride) where T : struct, IPix
    {
        int x = 0, width = d.Length / T.Size;
        Span<ushort> t = stackalloc ushort[16];
        for (; x <= width - 8; x += 8)
        {
            var f = first.Slice(x, 8);
            var k = weights.Slice(x * 16, 128);
            Vector256<int> a = Avx2.HorizontalAdd(Avx2.HorizontalAdd(Pixel(f[0], positions, s, x, stride, t, k), Pixel(f[1], positions, s, x + 1, stride, t, k[16..])),
                Avx2.HorizontalAdd(Pixel(f[2], positions, s, x + 2, stride, t, k[32..]), Pixel(f[3], positions, s, x + 3, stride, t, k[48..])));
            Vector256<int> b = Avx2.HorizontalAdd(Avx2.HorizontalAdd(Pixel(f[4], positions, s, x + 4, stride, t, k[64..]), Pixel(f[5], positions, s, x + 5, stride, t, k[80..])),
                Avx2.HorizontalAdd(Pixel(f[6], positions, s, x + 6, stride, t, k[96..]), Pixel(f[7], positions, s, x + 7, stride, t, k[112..])));
            var sum = Avx2.Permute2x128(a, b, 0x20) + Avx2.Permute2x128(a, b, 0x31);
            T.Store8(d, x, Vector256.Min(Vector256.Max(sum >> 14, Vector256<int>.Zero), Vector256.Create(T.Size == 1 ? 255 : 65535)));
        }
        return x;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<int> Pixel(int p, ReadOnlySpan<int> positions, ReadOnlySpan<byte> s, int x, int stride, Span<ushort> t, ReadOnlySpan<short> k)
        {
            Vector256<short> v;
            if (p < 0) v = Vector256.Create<ushort>(Scattered<T>(s, positions.Slice(x * 16, 16), t)).AsInt16();
            else if (T.Size == 1) v = Avx2.ConvertToVector256Int16(Vector128.Create(U32(s, p), U32(s, p + stride), U32(s, p + 2 * stride), U32(s, p + 3 * stride)).AsByte());
            else v = Vector256.Create(U64(s, p), U64(s, p + stride), U64(s, p + 2 * stride), U64(s, p + 3 * stride)).AsInt16();
            return T.Size == 1 ? Avx2.MultiplyAddAdjacent(v, Vector256.Create(k[..16])) : Products(v, Vector256.Create(k[..16]));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ReadOnlySpan<ushort> Scattered<T>(ReadOnlySpan<byte> s, ReadOnlySpan<int> at, Span<ushort> t) where T : struct, IPix
    {
        for (int i = 0; i < at.Length; i++) t[i] = (ushort)T.Get(s, at[i]);
        return t;
    }

    /// <summary>pmaddwd for unsigned samples: samples - 32768, which is added again with the sum of the weights.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Products(Vector256<short> v, Vector256<short> k) =>
        Avx2.MultiplyAddAdjacent(v ^ Vector256.Create(short.MinValue), k) + (Avx2.MultiplyAddAdjacent(Vector256<short>.One, k) << 15);

    /// <summary>Whole groups of eight pixels of 2 x 2 samples of 16 bits; returns the number of pixels.</summary>
    private static int Linear16(Span<byte> d, ReadOnlySpan<byte> s, ReadOnlySpan<int> first, ReadOnlySpan<int> positions, ReadOnlySpan<short> weights, int stride)
    {
        int x = 0, below = 2 * stride;
        Span<ushort> t = stackalloc ushort[16];
        for (; x <= d.Length / 2 - 8; x += 8)
        {
            var f = first.Slice(x, 8);
            var k = weights.Slice(x * 4, 32);
            Vector256<short> a, b;
            if (Vector256.LessThanAny(Vector256.Create(f), Vector256<int>.Zero))
            {
                a = Vector256.Create<ushort>(Scattered<U16>(s, positions.Slice(4 * x, 16), t)).AsInt16();
                b = Vector256.Create<ushort>(Scattered<U16>(s, positions.Slice(4 * x + 16, 16), t)).AsInt16();
            }
            else
            {
                a = Vector256.Create(Vector128.Create(One(s, f[0], below), One(s, f[1], below)), Vector128.Create(One(s, f[2], below), One(s, f[3], below))).AsInt16();
                b = Vector256.Create(Vector128.Create(One(s, f[4], below), One(s, f[5], below)), Vector128.Create(One(s, f[6], below), One(s, f[7], below))).AsInt16();
            }
            var sum = Avx2.Permute4x64(Avx2.HorizontalAdd(Products(a, Vector256.Create(k[..16])), Products(b, Vector256.Create(k[16..]))).AsInt64(), 0xD8).AsInt32();
            U16.Store8(d, x, Vector256.Min(Vector256.Max(sum >> 14, Vector256<int>.Zero), Vector256.Create(65535)));
        }
        return x;

        // the 2 x 2 samples of one pixel
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static ulong One(ReadOnlySpan<byte> s, int p, int below) =>
            BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(2 * p, 4)) | (ulong)BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(2 * p + below, 4)) << 32;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Weighted(ReadOnlySpan<uint> quads, ReadOnlySpan<short> w)
    {
        var t = Vector256.Create(quads[..8]).AsByte();
        var lo = Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(t.GetLower()), Vector256.Create(w[..16]));
        var hi = Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(t.GetUpper()), Vector256.Create(w.Slice(16, 16)));
        return Vector256.Shuffle(Avx2.HorizontalAdd(lo, hi).AsInt64(), Vector256.Create(0L, 2, 1, 3)).AsInt32() >> 14;
    }

    private void Remap8(Span<byte> d, ReadOnlySpan<byte> s, Map map, int y)
    {
        int n = _size, size = n * n, stride = map.Stride;
        var first = map.First.AsSpan(y * map.Width, d.Length);
        if (n == 1)
        {
            for (int x = 0; x < d.Length; x++) d[x] = s[first[x]];
            return;
        }
        var weights = map.Weights.AsSpan(y * map.Width * size, d.Length * size);
        var positions = map.Positions.AsSpan(y * map.Width * size, d.Length * size);
        int done = !Avx2.IsSupported ? 0 : n == 2 ? Linear8(d, s, first, positions, weights, stride) : n == 4 ? Cubic<U8>(d, s, first, positions, weights, stride) : 0;
        weights = weights[(done * size)..];
        positions = positions[(done * size)..];
        for (int x = done; x < d.Length; x++)
        {
            int p = first[x], sum;
            var k = weights[..size];
            if (p >= 0 && n == 2 && Sse41.IsSupported)
            {
                uint t = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(p, 2)) | (uint)BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(p + stride, 2)) << 16;
                var m = Sse2.MultiplyAddAdjacent(Sse41.ConvertToVector128Int16(Vector128.CreateScalar(t).AsByte()), Vector128.CreateScalar(Pack(k)).AsInt16());
                sum = m.ToScalar() + m.GetElement(1);
            }
            else if (p >= 0 && n == 4 && Avx2.IsSupported)
            {
                var t = Vector128.Create(U32(s, p), U32(s, p + stride), U32(s, p + 2 * stride), U32(s, p + 3 * stride)).AsByte();
                sum = Vector256.Sum(Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(t), Vector256.Create<short>(k)));
            }
            else
            {
                var at = positions[..size];
                sum = 0;
                for (int i = 0; i < k.Length; i++) sum += k[i] * s[at[i]];
            }
            weights = weights[size..];
            positions = positions[size..];
            sum >>= 14;
            d[x] = (byte)((uint)sum > 255 ? ~sum >> 31 : sum);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint U32(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(at, 4));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Pack(ReadOnlySpan<short> k) => (ushort)k[0] | (ulong)(ushort)k[1] << 16 | (ulong)(ushort)k[2] << 32 | (ulong)(ushort)k[3] << 48;

    private void Remap16(Span<byte> d, ReadOnlySpan<byte> s, Map map, int y)
    {
        int n = _size, size = n * n, stride = map.Stride, w = d.Length / 2;
        var first = map.First.AsSpan(y * map.Width, w);
        if (n == 1)
        {
            for (int x = 0; x < w; x++) BinaryPrimitives.WriteUInt16LittleEndian(d.Slice(2 * x, 2), Sample(s, first[x]));
            return;
        }
        var weights = map.Weights.AsSpan(y * map.Width * size, w * size);
        var positions = map.Positions.AsSpan(y * map.Width * size, w * size);
        int done = !Avx2.IsSupported ? 0 : n == 2 ? Linear16(d, s, first, positions, weights, stride) : n == 4 ? Cubic<U16>(d, s, first, positions, weights, stride) : 0;
        weights = weights[(done * size)..];
        positions = positions[(done * size)..];
        for (int x = done; x < w; x++)
        {
            int p = first[x], sum = 0;
            var k = weights[..size];
            if (p >= 0 && n == 4 && Avx2.IsSupported)
            {
                // samples - 32768, which is added again with the sum of the weights
                var t = Vector256.Create(U64(s, p), U64(s, p + stride), U64(s, p + 2 * stride), U64(s, p + 3 * stride)).AsInt16() ^ Vector256.Create(short.MinValue);
                var v = Vector256.Create<short>(k);
                sum = Vector256.Sum(Avx2.MultiplyAddAdjacent(t, v) + (Avx2.MultiplyAddAdjacent(Vector256<short>.One, v) << 15));
            }
            else if (p >= 0 && n == 2) sum = k[0] * Sample(s, p) + k[1] * Sample(s, p + 1) + k[2] * Sample(s, p + stride) + k[3] * Sample(s, p + stride + 1);
            else
            {
                var at = positions[..size];
                for (int i = 0; i < k.Length; i++) sum += k[i] * Sample(s, at[i]);
            }
            weights = weights[size..];
            positions = positions[size..];
            BinaryPrimitives.WriteUInt16LittleEndian(d.Slice(2 * x, 2), (ushort)Math.Clamp(sum >> 14, 0, 65535));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong U64(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(2 * at, 8));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort Sample(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(2 * at, 2));
}
