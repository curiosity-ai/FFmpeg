// Port of the lut3d filter of libavfilter/vf_lut3d.c and x86/vf_lut3d.asm (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    private static void RegisterLut3d() => Add("lut3d", static () => new Lut3dFilter());
}

public sealed class Lut3dFilter : Filter
{
    private readonly Lut3dRunner _run = new();

    protected override bool GenericTimeline => true;
    protected override bool NeedsWritable => true;
    protected internal override void QueryFormats() => SetFormats(FormatLists.Of([.. FilterRegistry.RgbFormats, PixelFormat.Gbrpf32le, PixelFormat.Gbrapf32le]));

    protected internal override void Init()
    {
        _ = Options.Int("clut", 0, 1, ("first", 0), ("all", 1));
        _run.Mode = Options.Int("interp", 0, 4, ("nearest", 0), ("trilinear", 1), ("tetrahedral", 2), ("pyramid", 3), ("prism", 4));
        _run.Lut = Options.Get("file") is { } file ? Lut3dTable.Load(file) : Lut3dTable.Identity(32);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        _run.Apply(f, In.Desc);
        VideoFilter.DropColorSideData(f);
        Send(0, f);
    }

    protected override void OnOptionsChanged() => _run.Mode = Options.I("interp");
}

/// <summary>Applies a 3D lut to frames in place, for lut3d and haldclut.</summary>
internal sealed class Lut3dRunner
{
    /// <summary>Interpolates one position; the operations are those of the C code on r, g and b at once.</summary>
    private interface IInterpolation
    {
        static abstract Vector128<float> At(ReadOnlySpan<Vector128<float>> lut, int size, float r, float g, float b);
    }

    public Lut3dTable Lut = null!;
    public int Mode;
    private float[] _rows = [];

    public void Apply(Frame f, PixFmtDescriptor d)
    {
        int depth = d.Comp[0].Depth, w = f.Width, n = w + 7 & ~7, bytes = depth > 16 ? 4 : depth > 8 ? 2 : 1;
        bool planar = d.Has(PixFmtFlags.Planar), asm = planar && depth >= 16 && Mode == 2, fma = asm && Fma.IsSupported;
        if (_rows.Length < 3 * n) _rows = new float[3 * n];
        float max = depth > 16 ? 1 : (1 << depth) - 1;
        for (int y = 0; y < f.Height; y++)
        {
            for (int c = 0; c < 3; c++)
            {
                var p = d.Comp[c];
                var t = _rows.AsSpan(c * n, n);
                Load(f.Row(planar ? p.Plane : 0, y, w * p.Step)[p.Offset..], t[..w], p.Step, bytes);
                Scale(t, 1.0f / max, c, asm && bytes == 4, fma);
            }
            Span<float> r = _rows.AsSpan(0, n), g = _rows.AsSpan(n, n), b = _rows.AsSpan(2 * n, n);
            switch (Mode)
            {
                case 0: Nearest(r, g, b); break;
                case 1: Run<Trilinear>(r[..w], g, b); break;
                case 2: if (fma) Tetrahedral<FmaOp>(r, g, b); else Tetrahedral<PlainOp>(r, g, b); break;
                case 3: Run<Pyramid>(r[..w], g, b); break;
                default: Run<Prism>(r[..w], g, b); break;
            }
            for (int c = 0; c < 3; c++)
            {
                var p = d.Comp[c];
                Store(_rows.AsSpan(c * n, n), f.Row(planar ? p.Plane : 0, y, w * p.Step)[p.Offset..], w, p.Step, bytes, max, asm);
            }
        }
    }

    private static void Load(ReadOnlySpan<byte> s, Span<float> d, int step, int bytes)
    {
        if (bytes == 4)
        {
            for (; d.Length >= 8; d = d[8..], s = s[32..]) Vector256.Create(s).AsSingle().CopyTo(d);
            for (int i = 0; i < d.Length; i++) d[i] = BinaryPrimitives.ReadSingleLittleEndian(s[(4 * i)..]);
            return;
        }
        if (bytes == 2)
        {
            if (step == 2)
                for (; d.Length >= 8; d = d[8..], s = s[16..])
                    Vector256.ConvertToSingle(Vector256.WidenLower(Vector128.Create(s).AsUInt16().ToVector256()).AsInt32()).CopyTo(d);
            for (int i = 0, o = 0; i < d.Length; i++, o += step) d[i] = BinaryPrimitives.ReadUInt16LittleEndian(s[o..]);
            return;
        }
        if (step == 1)
            for (; d.Length >= 8; d = d[8..], s = s[8..])
                Vector256.ConvertToSingle(Vector256.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s)).AsByte()).ToVector256()).AsInt32()).CopyTo(d);
        for (int i = 0, o = 0; i < d.Length; i++, o += step) d[i] = s[o];
    }

    private static void Store(ReadOnlySpan<float> s, Span<byte> d, int w, int step, int bytes, float max, bool saturate)
    {
        if (bytes == 4)
        {
            s = s[..w];
            for (; s.Length >= 8; s = s[8..], d = d[32..]) Vector256.Create(s).AsByte().CopyTo(d);
            for (int i = 0; i < s.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(d[(4 * i)..], s[i]);
            return;
        }
        var vm = Vector256.Create(max);
        var top = Vector256.Create((int)max);
        Span<int> t = stackalloc int[8];
        for (int x = 0; x < w; x += 8, s = s[8..])
        {
            var v = Vector256.Create(s) * vm;
            if (saturate) v = Vector256.MaxNative(Vector256.MinNative(v, vm), Vector256<float>.Zero);
            var q = Vector256.Min(Vector256.Max(Vector256.ConvertToInt32Native(v), Vector256<int>.Zero), top);
            int left = w - x;
            if (left >= 8 && step == bytes)
            {
                var h = Vector128.Narrow(q.GetLower().AsUInt32(), q.GetUpper().AsUInt32());
                if (bytes == 2) h.AsByte().CopyTo(d[(2 * x)..]);
                else BinaryPrimitives.WriteUInt64LittleEndian(d[x..], Vector128.Narrow(h, h).AsUInt64().ToScalar());
                continue;
            }
            q.CopyTo(t);
            if (bytes == 2) for (int i = 0, o = x * step; i < Math.Min(left, 8); i++, o += step) BinaryPrimitives.WriteUInt16LittleEndian(d[o..], (ushort)t[i]);
            else for (int i = 0, o = x * step; i < Math.Min(left, 8); i++, o += step) d[o] = (byte)t[i];
        }
    }

    /// <summary>Normalises, applies the 1D lut of component c and scales to lut positions.</summary>
    private void Scale(Span<float> t, float scale, int c, bool raw, bool fma)
    {
        float top = Lut.Size - 1;
        var (v0, v1, vmax) = (Vector256.Create(scale), Vector256.Create(Lut.Scale[c] * top), Vector256.Create(top));
        for (var s = t; s.Length >= 8; s = s[8..])
        {
            var v = Vector256.Create((ReadOnlySpan<float>)s) * v0;
            if (Lut.Pre is not null) v = PreLut(v, c, raw, fma);
            Vector256.MinNative(Vector256.MaxNative(v * v1, Vector256<float>.Zero), vmax).CopyTo(s);
        }
    }

    private Vector256<float> PreLut(Vector256<float> v, int c, bool raw, bool fma)
    {
        ReadOnlySpan<float> lut = Lut.Pre![c].AsSpan(0, Lut3dTable.PreSize);
        var top = Vector256.Create((float)(Lut3dTable.PreSize - 1));
        // like sanitizef: NaN is 0 and infinities are the largest finite values; the assembly for float samples has no such step
        if (!raw) v = Vector256.ConditionalSelect(Vector256.IsNaN(v), Vector256<float>.Zero, Vector256.Min(Vector256.Max(v, Vector256.Create(float.MinValue)), Vector256.Create(float.MaxValue)));
        v = Vector256.MinNative(Vector256.MaxNative((v - Vector256.Create(Lut.PreMin[c])) * Vector256.Create(Lut.PreScale[c]), Vector256<float>.Zero), top);
        var i = Vector256.ConvertToInt32Native(v);
        var d = v - Vector256.ConvertToSingle(i);
        Span<float> p = stackalloc float[8], n = stackalloc float[8];
        for (int k = 0; k < 8; k++)
        {
            int e = i[k];
            p[k] = lut[e];
            n[k] = lut[Math.Min(e + 1, lut.Length - 1)];
        }
        var a = Vector256.Create((ReadOnlySpan<float>)p);
        var diff = Vector256.Create((ReadOnlySpan<float>)n) - a;
        return fma ? Vector256.FusedMultiplyAdd(diff, d, a) : a + diff * d;
    }

    private void Run<T>(Span<float> r, Span<float> g, Span<float> b) where T : struct, IInterpolation
    {
        ReadOnlySpan<Vector128<float>> lut = Lut.Values;
        int size = Lut.Size;
        g = g[..r.Length];
        b = b[..r.Length];
        for (int i = 0; i < r.Length; i++)
        {
            var v = T.At(lut, size, r[i], g[i], b[i]);
            r[i] = v[0];
            g[i] = v[1];
            b[i] = v[2];
        }
    }

    /// <summary>The rows have whole groups of eight positions.</summary>
    private void Nearest(Span<float> pr, Span<float> pg, Span<float> pb)
    {
        ReadOnlySpan<Vector128<float>> lut = Lut.Values;
        var size = Vector256.Create(Lut.Size);
        for (; pr.Length >= 8; pr = pr[8..], pg = pg[8..], pb = pb[8..])
        {
            var at = (Round(Vector256.Create((ReadOnlySpan<float>)pr)) * size + Round(Vector256.Create((ReadOnlySpan<float>)pg))) * size + Round(Vector256.Create((ReadOnlySpan<float>)pb));
            Four(lut, at.GetLower(), pr, pg, pb);
            Four(lut, at.GetUpper(), pr[4..], pg[4..], pb[4..]);
        }

        // (int)(v + 0.5) in double precision
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<int> Round(Vector256<float> v)
        {
            var i = Vector256.ConvertToInt32Native(v);
            return i - Vector256.GreaterThanOrEqual(v - Vector256.ConvertToSingle(i), Vector256.Create(0.5f)).AsInt32();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Four(ReadOnlySpan<Vector128<float>> lut, Vector128<int> at, Span<float> r, Span<float> g, Span<float> b)
        {
            Vector128<float> v0 = lut[at[0]], v1 = lut[at[1]], v2 = lut[at[2]], v3 = lut[at[3]];
            Vector128<float> x = Vector128.ZipLower(v0, v2), y = Vector128.ZipLower(v1, v3);
            Vector128.ZipLower(x, y).CopyTo(r);
            Vector128.ZipUpper(x, y).CopyTo(g);
            Vector128.ZipLower(Vector128.ZipUpper(v0, v2), Vector128.ZipUpper(v1, v3)).CopyTo(b);
        }
    }

    private interface IMadd { static abstract Vector128<float> Add(Vector128<float> sum, Vector128<float> a, Vector128<float> b); }
    private struct PlainOp : IMadd
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<float> Add(Vector128<float> sum, Vector128<float> a, Vector128<float> b) => sum + a * b;
    }
    /// <summary>The AVX2 code of C fuses these operations.</summary>
    private struct FmaOp : IMadd
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<float> Add(Vector128<float> sum, Vector128<float> a, Vector128<float> b) => Vector128.FusedMultiplyAdd(a, b, sum);
    }

    private void Tetrahedral<T>(Span<float> pr, Span<float> pg, Span<float> pb) where T : struct, IMadd
    {
        ReadOnlySpan<Vector128<float>> lut = Lut.Values;
        int size = Lut.Size;
        var (one, last, sr, sg) = (Vector256<float>.One, Vector256.Create(size - 1), Vector256.Create(size * size), Vector256.Create(size));
        Span<int> i0 = stackalloc int[8], i1 = stackalloc int[8], i2 = stackalloc int[8], i3 = stackalloc int[8];
        Span<float> w0 = stackalloc float[8], w1 = stackalloc float[8], w2 = stackalloc float[8], w3 = stackalloc float[8];
        for (; pr.Length >= 8; pr = pr[8..], pg = pg[8..], pb = pb[8..])
        {
            var r = Vector256.Create((ReadOnlySpan<float>)pr);
            var g = Vector256.Create((ReadOnlySpan<float>)pg);
            var b = Vector256.Create((ReadOnlySpan<float>)pb);
            var (qr, qg, qb) = (Vector256.ConvertToInt32Native(r), Vector256.ConvertToInt32Native(g), Vector256.ConvertToInt32Native(b));
            r -= Vector256.ConvertToSingle(qr);
            g -= Vector256.ConvertToSingle(qg);
            b -= Vector256.ConvertToSingle(qb);
            var p0 = qr * sr + qg * sg + qb;
            // distance to the next entry, 0 at the end
            var (nr, ng, nb) = (Vector256.LessThan(qr, last) & sr, Vector256.LessThan(qg, last) & sg, Vector256.LessThan(qb, last) & Vector256<int>.One);
            var p3 = p0 + nr + ng + nb;
            var (rg, gb, br) = (Vector256.GreaterThan(r, g).AsInt32(), Vector256.GreaterThan(g, b).AsInt32(), Vector256.GreaterThan(b, r).AsInt32());
            var p1 = p0 + (Vector256.AndNot(rg, br) & nr) + (Vector256.AndNot(gb, rg) & ng) + (Vector256.AndNot(br, gb) & nb);
            var p2 = p3 - (Vector256.AndNot(br, rg) & nr) - (Vector256.AndNot(rg, gb) & ng) - (Vector256.AndNot(gb, br) & nb);
            var (lo, hi) = (Vector256.MinNative(r, g), Vector256.MaxNative(r, g));
            var (x2, x0, x1) = (Vector256.MinNative(lo, b), Vector256.MaxNative(hi, b), Vector256.MinNative(hi, Vector256.MaxNative(lo, b)));
            p0.CopyTo(i0);
            p1.CopyTo(i1);
            p2.CopyTo(i2);
            p3.CopyTo(i3);
            (one - x0).CopyTo(w0);
            (x0 - x1).CopyTo(w1);
            (x1 - x2).CopyTo(w2);
            x2.CopyTo(w3);
            for (int k = 0; k < 8; k++)
            {
                var v = lut[i0[k]] * w0[k];
                v = T.Add(v, lut[i1[k]], Vector128.Create(w1[k]));
                v = T.Add(v, lut[i2[k]], Vector128.Create(w2[k]));
                v = T.Add(v, lut[i3[k]], Vector128.Create(w3[k]));
                pr[k] = v[0];
                pg[k] = v[1];
                pb[k] = v[2];
            }
        }
    }

    /// <summary>The corners of the cell around a position; the letters are r, g, b.</summary>
    private readonly ref struct Cell
    {
        private readonly ReadOnlySpan<Vector128<float>> _t;
        private readonly int _o, _r, _g, _b;
        public readonly float R, G, B;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Cell(ReadOnlySpan<Vector128<float>> lut, int size, float r, float g, float b)
        {
            int pr = (int)r, pg = (int)g, pb = (int)b;
            (R, G, B) = (r - pr, g - pg, b - pb);
            _t = lut;
            _o = (pr * size + pg) * size + pb;
            _r = pr < size - 1 ? size * size : 0;
            _g = pg < size - 1 ? size : 0;
            _b = pb < size - 1 ? 1 : 0;
        }

        public Vector128<float> C000 => _t[_o];
        public Vector128<float> C001 => _t[_o + _b];
        public Vector128<float> C010 => _t[_o + _g];
        public Vector128<float> C011 => _t[_o + _g + _b];
        public Vector128<float> C100 => _t[_o + _r];
        public Vector128<float> C101 => _t[_o + _r + _b];
        public Vector128<float> C110 => _t[_o + _r + _g];
        public Vector128<float> C111 => _t[_o + _r + _g + _b];
    }

    private struct Trilinear : IInterpolation
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<float> Lerp(Vector128<float> a, Vector128<float> b, float f) => a + (b - a) * f;

        public static Vector128<float> At(ReadOnlySpan<Vector128<float>> lut, int size, float r, float g, float b)
        {
            var c = new Cell(lut, size, r, g, b);
            Vector128<float> c00 = Lerp(c.C000, c.C100, c.R), c10 = Lerp(c.C010, c.C110, c.R), c01 = Lerp(c.C001, c.C101, c.R), c11 = Lerp(c.C011, c.C111, c.R);
            return Lerp(Lerp(c00, c10, c.G), Lerp(c01, c11, c.G), c.B);
        }
    }

    private struct Pyramid : IInterpolation
    {
        public static Vector128<float> At(ReadOnlySpan<Vector128<float>> lut, int size, float r, float g, float b)
        {
            var c = new Cell(lut, size, r, g, b);
            Vector128<float> c000 = c.C000, c111 = c.C111;
            if (c.G > c.R && c.B > c.R)
            {
                Vector128<float> c001 = c.C001, c010 = c.C010, c011 = c.C011;
                return c000 + (c111 - c011) * c.R + (c010 - c000) * c.G + (c001 - c000) * c.B + (c011 - c001 - c010 + c000) * c.G * c.B;
            }
            if (c.R > c.G && c.B > c.G)
            {
                Vector128<float> c001 = c.C001, c100 = c.C100, c101 = c.C101;
                return c000 + (c100 - c000) * c.R + (c111 - c101) * c.G + (c001 - c000) * c.B + (c101 - c001 - c100 + c000) * c.R * c.B;
            }
            else
            {
                Vector128<float> c010 = c.C010, c110 = c.C110, c100 = c.C100;
                return c000 + (c100 - c000) * c.R + (c010 - c000) * c.G + (c111 - c110) * c.B + (c110 - c100 - c010 + c000) * c.R * c.G;
            }
        }
    }

    private struct Prism : IInterpolation
    {
        public static Vector128<float> At(ReadOnlySpan<Vector128<float>> lut, int size, float r, float g, float b)
        {
            var c = new Cell(lut, size, r, g, b);
            Vector128<float> c000 = c.C000, c010 = c.C010, c101 = c.C101, c111 = c.C111;
            if (c.B > c.R)
            {
                Vector128<float> c001 = c.C001, c011 = c.C011;
                return c000 + (c001 - c000) * c.B + (c101 - c001) * c.R + (c010 - c000) * c.G + (c000 - c010 - c001 + c011) * c.B * c.G + (c001 - c011 - c101 + c111) * c.R * c.G;
            }
            Vector128<float> c110 = c.C110, c100 = c.C100;
            return c000 + (c101 - c100) * c.B + (c100 - c000) * c.R + (c010 - c000) * c.G + (c100 - c110 - c101 + c111) * c.B * c.G + (c000 - c010 - c100 + c110) * c.R * c.G;
        }
    }
}

/// <summary>A 3D lut with an optional 1D lut per component, read from .dat, .3dl, .cube, .m3d and .csp files.</summary>
internal sealed class Lut3dTable
{
    public const int PreSize = 65536;
    private const int MaxLevel = 256;

    /// <summary>Entry of r, g, b at (r * Size + g) * Size + b.</summary>
    public readonly Vector128<float>[] Values;
    public readonly int Size;
    public readonly float[] Scale = [1, 1, 1];
    public float[][]? Pre;
    public readonly float[] PreMin = new float[3], PreScale = new float[3];

    public Lut3dTable(int size)
    {
        if (size is < 2 or > MaxLevel) throw SharpFFException.InvalidArgument("Too large or invalid 3D LUT size");
        (Size, Values) = (size, new Vector128<float>[size * size * size]);
    }

    public static Lut3dTable Identity(int size)
    {
        var t = new Lut3dTable(size);
        float c = (float)(1.0 / (size - 1));
        for (int i = 0; i < t.Values.Length; i++) t.Values[i] = Vector128.Create(i / (size * size) * c, i / size % size * c, i % size * c, 0);
        return t;
    }

    public static Lut3dTable Load(string file)
    {
        string text;
        try { text = File.ReadAllText(file, System.Text.Encoding.Latin1); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw SharpFFException.InvalidArgument($"lut3d: {e.Message}"); }
        int dot = file.LastIndexOf('.');
        var r = new Reader(text);
        return (dot < 0 ? "" : file[(dot + 1)..].ToLowerInvariant()) switch
        {
            "dat" => ReadDat(r), "3dl" => Read3dl(r), "cube" => ReadCube(r), "m3d" => ReadM3d(r), "csp" => ReadCineSpace(r),
            var ext => throw SharpFFException.InvalidArgument($"lut3d: unrecognized '.{ext}' file type"),
        };
    }

    private static SharpFFException Bad(string s = "invalid LUT file") => SharpFFException.InvalidData("lut3d: " + s);

    /// <summary>fgets with a buffer of 512 bytes, and scanf-like parsing.</summary>
    internal sealed class Reader(string text)
    {
        private int _pos;

        public string? TryLine()
        {
            if (_pos >= text.Length) return null;
            int n = Math.Min(511, text.Length - _pos), eol = text.AsSpan(_pos, n).IndexOf('\n');
            string s = text.Substring(_pos, eol >= 0 ? eol + 1 : n);
            _pos += s.Length;
            return s;
        }

        public string Raw() => TryLine() ?? throw Bad("unexpected EOF");

        public string Line()
        {
            string s;
            do s = Raw(); while (Skipped(s));
            return s;
        }

        public static bool Skipped(string s) => s.AsSpan().TrimStart(" \t\n\r\v\f") is var t && (t.IsEmpty || t[0] == '#');

        public float Word()
        {
            while (_pos < text.Length && IsSpace(text[_pos])) _pos++;
            int start = _pos;
            while (_pos < text.Length && !IsSpace(text[_pos])) _pos++;
            Span<float> v = stackalloc float[1];
            Floats(text.AsSpan(start, _pos - start), v);
            return v[0];
        }

        private static bool IsSpace(char c) => c is ' ' or >= '\t' and <= '\r';

        public static void Floats(ReadOnlySpan<char> s, Span<float> values)
        {
            foreach (ref float v in values)
            {
                s = s.TrimStart(" \t\n\r\v\f");
                double d = Expr.Strtod(s, out int n);
                if (n == 0) throw Bad();
                if (!float.TryParse(s[..n], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v)) v = (float)d;
                s = s[n..];
            }
        }

        /// <summary>strtol with base 0; 0 when there is no number.</summary>
        public static int Integer(ref ReadOnlySpan<char> s, int numberBase, out bool found)
        {
            s = s.TrimStart(" \t\n\r\v\f");
            bool negative = s.StartsWith("-");
            if (negative || s.StartsWith("+")) s = s[1..];
            if (numberBase == 0)
            {
                numberBase = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? 16 : s.StartsWith("0") ? 8 : 10;
                if (numberBase == 16) s = s[2..];
            }
            long v = 0;
            int i = 0;
            for (; i < s.Length && (char.IsAsciiHexDigit(s[i]) ? Convert.ToInt32(s[i].ToString(), 16) : 99) is var d && d < numberBase; i++) v = Math.Min(v * numberBase + d, 1L << 40);
            found = i > 0;
            s = s[i..];
            return (int)Math.Clamp(negative ? -v : v, int.MinValue, int.MaxValue);
        }

        public static int Integer(string s, int start)
        {
            var t = s.AsSpan(Math.Min(start, s.Length));
            return Integer(ref t, 0, out _);
        }

        public static (int, int, int) Integers(string s)
        {
            var t = s.AsSpan();
            int a = Integer(ref t, 10, out bool x), b = Integer(ref t, 10, out bool y), c = Integer(ref t, 10, out bool z);
            return x && y && z ? (a, b, c) : throw Bad();
        }
    }

    private static Vector128<float> Vec(ReadOnlySpan<float> v) => Vector128.Create(v[0], v[1], v[2], 0);
    /// <summary>Place of the n-th entry of files where r changes fastest.</summary>
    private int RedFirst(int n) => (n % Size * Size + n / Size % Size) * Size + n / (Size * Size);

    private static Lut3dTable ReadDat(Reader r)
    {
        string line = r.Line();
        int size = 33;
        if (line.StartsWith("3DLUTSIZE ", StringComparison.Ordinal))
        {
            size = Reader.Integer(line, 10);
            line = r.Line();
        }
        var t = new Lut3dTable(size);
        Span<float> v = stackalloc float[3];
        for (int i = 0; i < t.Values.Length; i++)
        {
            if (i != 0) line = r.Line();
            Reader.Floats(line, v);
            t.Values[i] = Vec(v);
        }
        return t;
    }

    private static float Inverse(float max, float min)
    {
        float v = (float)(1.0 / (max - min));
        return v > 0 ? v < 1 ? v : 1 : 0;
    }

    private static Lut3dTable ReadCube(Reader r)
    {
        Span<float> min = [0, 0, 0], max = [1, 1, 1], v = stackalloc float[3];
        while (r.TryLine() is { } line)
        {
            if (!line.StartsWith("LUT_3D_SIZE", StringComparison.Ordinal)) continue;
            var t = new Lut3dTable(Reader.Integer(line, 12));
            for (int i = 0; i < t.Values.Length; i++)
            {
                while (true)
                {
                    line = r.Raw();
                    if (line.StartsWith("DOMAIN_", StringComparison.Ordinal))
                    {
                        var kind = line.AsSpan(7);
                        if (!kind.StartsWith("MIN ") && !kind.StartsWith("MAX ")) throw Bad();
                        Reader.Floats(line.AsSpan(11), kind[1] == 'I' ? min : max);
                        continue;
                    }
                    if (!line.StartsWith("TITLE", StringComparison.Ordinal) && !Reader.Skipped(line)) break;
                }
                Reader.Floats(line, v);
                t.Values[t.RedFirst(i)] = Vec(v);
            }
            for (int c = 0; c < 3; c++) t.Scale[c] = Inverse(max[c], min[c]);
            return t;
        }
        throw Bad("3D LUT is empty");
    }

    private static Lut3dTable Read3dl(Reader r)
    {
        var t = new Lut3dTable(17);
        r.Line();
        for (int i = 0; i < t.Values.Length; i++)
        {
            var (a, b, c) = Reader.Integers(r.Line());
            t.Values[i] = Vector128.Create(a / 4096f, b / 4096f, c / 4096f, 0);
        }
        return t;
    }

    private static Lut3dTable ReadM3d(Reader r)
    {
        int count = -1, max = -1;
        Span<int> map = [0, 1, 2];
        while (r.TryLine() is { } line)
        {
            if (line.StartsWith("in", StringComparison.Ordinal)) count = Reader.Integer(line, 2);
            else if (line.StartsWith("out", StringComparison.Ordinal)) max = Reader.Integer(line, 3);
            else if (line.StartsWith("values", StringComparison.Ordinal))
            {
                var names = line[6..].Split([' ', '\t', '\n', '\r', '\v', '\f'], StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < Math.Min(3, names.Length); i++) map[i] = names[i][0] switch { 'r' => 0, 'g' => 1, 'b' => 2, _ => map[i] };
                break;
            }
        }
        const int limit = MaxLevel * MaxLevel * MaxLevel;
        if (count is < 2 or > limit || max is < 2 or > limit) throw Bad($"invalid in ({count}) or out ({max})");
        int size = 1;
        while (size * size * size < count) size++;
        var t = new Lut3dTable(size);
        float scale = (float)(1.0 / (max - 1));
        Span<float> v = stackalloc float[3];
        for (int i = 0; i < t.Values.Length; i++)
        {
            Reader.Floats(r.Raw(), v);
            t.Values[i] = Vector128.Create(v[map[0]] * scale, v[map[1]] * scale, v[map[2]] * scale, 0);
        }
        return t;
    }

    private static Lut3dTable ReadCineSpace(Reader r)
    {
        if (!r.Line().StartsWith("CSPLUTV100", StringComparison.Ordinal)) throw Bad("not cineSpace LUT format");
        if (!r.Line().StartsWith("3D", StringComparison.Ordinal)) throw Bad("not 3D LUT format");
        float[] inMin = [0, 0, 0], inMax = [1, 1, 1], outMin = [0, 0, 0], outMax = [1, 1, 1];
        float[]?[] inPre = new float[]?[3], outPre = new float[]?[3];
        bool metadata = false;
        string line;
        while (true)
        {
            line = r.Line();
            if (line.StartsWith("BEGIN METADATA", StringComparison.Ordinal)) metadata = true;
            else if (line.StartsWith("END METADATA", StringComparison.Ordinal)) metadata = false;
            else if (!metadata) break;
        }
        Span<float> two = stackalloc float[2], v = stackalloc float[3];
        for (int c = 0; c < 3; c++)
        {
            int n = Reader.Integer(line, 0);
            if (n is < 2 or > PreSize) throw Bad("unsupported number of pre-lut points");
            if (n == 2)
            {
                Reader.Floats(r.Line(), two);
                (inMin[c], inMax[c]) = (two[0], two[1]);
                Reader.Floats(r.Line(), two);
                (outMin[c], outMax[c]) = (two[0], two[1]);
            }
            else
            {
                (inPre[c], inMin[c], inMax[c]) = Points(true);
                (outPre[c], outMin[c], outMax[c]) = Points(false);
            }
            line = r.Line();

            (float[], float, float) Points(bool increasing)
            {
                var p = new float[n];
                float min = float.MaxValue, max = float.MinValue;
                for (int j = 0; j < n; j++)
                {
                    float x = p[j] = r.Word();
                    min = min > x ? x : min;
                    max = max > x ? max : x;
                    if (increasing && j > 0 && x < p[j - 1]) throw Bad("non increasing prelut");
                }
                return (p, min, max);
            }
        }
        var (size, sizeG, sizeB) = Reader.Integers(line);
        if (size != sizeG || size != sizeB) throw Bad($"unsupported size combination {size}x{sizeG}x{sizeB}");
        var t = new Lut3dTable(size);
        for (int i = 0; i < t.Values.Length; i++)
        {
            Reader.Floats(r.Line(), v);
            for (int c = 0; c < 3; c++) v[c] *= outMax[c] - outMin[c];
            t.Values[t.RedFirst(i)] = Vec(v);
        }
        if (Array.IndexOf(inPre, null) >= 0)
        {
            for (int c = 0; c < 3; c++) t.Scale[c] = Inverse(inMax[c], inMin[c]);
            return t;
        }
        t.Pre = new float[3][];
        for (int c = 0; c < 3; c++)
        {
            float[] from = inPre[c]!, to = outPre[c]!, lut = t.Pre[c] = new float[PreSize];
            t.PreMin[c] = inMin[c];
            t.PreScale[c] = 1.0f / (inMax[c] - inMin[c]) * (PreSize - 1);
            for (int i = 0; i < PreSize; i++)
            {
                float mix = i / (float)(PreSize - 1), x = inMin[c] + (inMax[c] - inMin[c]) * mix;
                int k = Interval(from, x);
                if (k + 1 >= from.Length) throw Bad("invalid prelut");
                float y = to[k] + (to[k + 1] - to[k]) * (x - from[k]);
                lut[i] = float.IsNaN(y) ? 0 : Math.Clamp(y, float.MinValue, float.MaxValue);
            }
        }
        return t;
    }

    private static int Interval(float[] data, float x)
    {
        int low = 0, high = data.Length - 1;
        if (x < data[low]) return low;
        if (x > data[high]) return high;
        while (high - low > 1)
        {
            int mid = (low + high) / 2;
            if (x < data[mid]) high = mid; else low = mid;
        }
        return low;
    }
}
