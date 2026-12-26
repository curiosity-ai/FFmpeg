// Port of libavcodec/snowdec.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using SharpFF.Codec.LosslessVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Snow;

/// <summary>Snow wavelet decoder.</summary>
public sealed class SnowDecoder : Decoder
{
    private readonly SnowContext _s;
    private RacDecoder _c;
    /// <summary>The non-zero coefficients of each band as x &lt;&lt; 16 | magnitude &lt;&lt; 1 | sign, with an end marker per row.</summary>
    private readonly int[][] _coeffs = new int[SnowIdwt.MaxDecompositions * 4][];
    private readonly Frame[] _pics = new Frame[SnowContext.MaxRefFrames];
    private Frame _current = new();
    private byte[] _data = [];

    public SnowDecoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        if (Par.Width <= 0 || Par.Height <= 0 || (long)Par.Width * Par.Height > int.MaxValue / 8) throw SharpFFException.InvalidData("snow: invalid picture size");
        _s = new(Par.Width, Par.Height);
        for (int i = 0; i < _pics.Length; i++) _pics[i] = new();
        for (int i = 0; i < _coeffs.Length; i++) _coeffs[i] = [];
    }

    private static SharpFFException Invalid(string s) => SharpFFException.InvalidData("snow: " + s);

    private bool Bit(ref byte state) => _c.GetBit(ref state, _data, RacTables.Default);
    private int Symbol(Span<byte> state, bool signed) => _c.GetSymbol(state, signed, _data, RacTables.Default);
    private int Header(bool signed) => Symbol(_s.HeaderState, signed);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Symbol2(ref RacDecoder c, Span<byte> state, int log2, ReadOnlySpan<byte> buf, ref readonly RacTransitions t)
    {
        state = state[..32];
        int r = log2 >= 0 ? 1 << log2 : 1, v = 0;
        while (log2 < 28 && c.Get(ref state[(4 + log2) & 31], buf, in t) != 0)
        {
            v += r;
            log2++;
            if (log2 > 0) r += r;
        }
        for (int i = log2 - 1; i >= 0; i--) v += c.Get(ref state[(31 - i) & 31], buf, in t) << i;
        return v;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(ref RacDecoder c, Span<byte> state, int log2, ReadOnlySpan<byte> buf, ref readonly RacTransitions t) => Symbol2(ref c, state, log2, buf, in t);

    /// <summary>unpack_coeffs.</summary>
    private void Unpack(SubBand b, int[] xc, SubBand? parent, int[]? pc)
    {
        int w = b.Width, h = b.Height, n = 0, prev = 0, prev2 = 0, par = 0, prevPar = 0;
        ReadOnlySpan<byte> buf = _data;
        ref readonly var tr = ref RacTables.Default.T;
        var c = _c;
        Span<byte> st = b.State, st0 = st[..32];
        var quant = SnowTables.Quant3bA;
        int runs = Run(ref c, st.Slice(30 * 32, 32), 0, buf, in tr);
        int run = runs-- > 0 ? Run(ref c, st.Slice(32, 32), 3, buf, in tr) : int.MaxValue;
        for (int y = 0; y < h; y++)
        {
            int v = 0, lt, t = 0, rt = 0;
            if (y != 0 && xc[prev] >> 16 == 0) rt = xc[prev] & 0xffff;
            for (int x = 0; x < w; x++)
            {
                int p = 0, l = v;
                lt = t;
                t = rt;
                if (y != 0)
                {
                    if (xc[prev] >> 16 <= x) prev++;
                    int e = xc[prev];
                    rt = e >> 16 == x + 1 ? e & 0xffff : 0;
                }
                if (pc != null)
                {
                    if (x >> 1 > pc[par] >> 16) par++;
                    int e = pc[par];
                    if (x >> 1 == e >> 16) p = e & 0xffff;
                }
                if ((l | lt | t | rt | p) != 0)
                {
                    int context = System.Numerics.BitOperations.Log2((uint)(3 * (l >> 1) + (lt >> 1) + (t & ~1) + (rt >> 1) + (p >> 1)));
                    v = c.Get(ref st0[context & 31], buf, in tr);
                    if (v == 0) continue;
                    v = 2 * (Symbol2(ref c, st.Slice((context + 2) * 32, 32), context - 4, buf, in tr) + 1);
                    v += c.Get(ref st0[(20 + quant[l & 255] + 3 * quant[t & 255]) & 31], buf, in tr);
                }
                else if (run == 0)
                {
                    run = runs-- > 0 ? Run(ref c, st.Slice(32, 32), 3, buf, in tr) : int.MaxValue;
                    v = 2 * (Symbol2(ref c, st.Slice(2 * 32, 32), -4, buf, in tr) + 1);
                    v += c.Get(ref st0[20], buf, in tr);
                }
                else
                {
                    run--;
                    v = 0;
                    int max = Math.Min(run, y != 0 ? (xc[prev] >> 16) - x - 2 : w - x - 1);
                    if (pc != null) max = Math.Min(max, 2 * (pc[par] >> 16) - x - 1);
                    if (max > 0)
                    {
                        x += max;
                        run -= max;
                    }
                    continue;
                }
                if ((uint)v > 0xffff)
                {
                    Log.Error("Coefficient damaged");
                    v = 1;
                }
                xc[n++] = x << 16 | v;
            }
            xc[n++] = (w + 1) << 16;
            prev = prev2;
            prev2 = n;
            if (pc == null) continue;
            if ((y & 1) != 0)
            {
                while (pc[par] >> 16 != parent!.Width + 1) par++;
                prevPar = ++par;
            }
            else par = prevPar;
        }
        xc[n] = (w + 1) << 16;
        _c = c;
    }

    /// <summary>decode_subband_slice_buffered, correlate_slice_buffered and dequantize_slice_buffered of a whole band.</summary>
    private void Dequantize(SubBand b, int[] xc, bool lowest)
    {
        var s = _s;
        int q = (int)Math.Clamp(s.QLog + (long)b.QLog, 0, SnowContext.QRoot * 16), w = b.Width;
        int qmul = SnowTables.QExp[q & 31] << (q >> 5), qadd = (s.QBias * qmul) >> 3, mul = qmul, add = qadd;
        bool lossless = s.QLog == SnowContext.LosslessQLog;
        if (lowest || lossless) (mul, add) = (1 << SnowContext.QExpShift, 0);
        int n = 0;
        for (int y = 0; y < b.Height; y++)
        {
            var line = s.Idwt.AsSpan(b.Offset + y * b.Stride, w);
            line.Clear();
            for (;;)
            {
                int e = xc[n++], x = e >> 16, v = e & 0xffff;
                if ((uint)x >= (uint)line.Length) break;
                int t = (int)((uint)(v >> 1) * (uint)mul + (uint)add) >> SnowContext.QExpShift, u = -(v & 1);
                line[x] = (short)((t ^ u) - u);
            }
        }
        if (!lowest) return;
        Correlate(s.Idwt, b);
        if (lossless) return;
        for (int y = 0; y < b.Height; y++)
            foreach (ref short v in s.Idwt.AsSpan(b.Offset + y * b.Stride, w))
            {
                int i = v;
                if (i < 0) v = (short)-((int)((uint)-i * (uint)qmul + (uint)qadd) >> SnowContext.QExpShift);
                else if (i > 0) v = (short)((int)((uint)i * (uint)qmul + (uint)qadd) >> SnowContext.QExpShift);
            }
    }

    /// <summary>correlate: undoes the spatial prediction of the lowest band.</summary>
    internal static void Correlate(short[] buf, SubBand b)
    {
        int w = b.Width;
        for (int y = 0; y < b.Height; y++)
        {
            var line = buf.AsSpan(b.Offset + y * b.Stride, w);
            if (y == 0)
            {
                for (int x = 1; x < w; x++) line[x] += line[x - 1];
                continue;
            }
            var prev = buf.AsSpan(b.Offset + (y - 1) * b.Stride, w);
            line[0] += prev[0];
            for (int x = 1; x < w; x++) line[x] += (short)SnowContext.MidPred(line[x - 1], prev[x], line[x - 1] + prev[x] - prev[x - 1]);
        }
    }

    // ---------------------------------------------------------------- blocks

    private static int Log2(int v) => MathUtil.Log2((uint)v);

    private void DecodeBranch(int level, int x, int y)
    {
        var s = _s;
        ref var none = ref SnowContext.Null;
        if (s.KeyFrame)
        {
            s.SetBlocks(level, x, y, none.C0, none.C1, none.C2, 0, 0, 0, BlockNode.Intra);
            return;
        }
        var n = s.GetNeighbours(level, x, y);
        ref var left = ref n.Left;
        ref var top = ref n.Top;
        var st = s.BlockState;
        int context = 2 * left.Level + 2 * top.Level + n.Tl.Level + n.Tr.Level;
        if (level != s.BlockMaxDepth && !Bit(ref st[4 + context]))
        {
            DecodeBranch(level + 1, 2 * x, 2 * y);
            DecodeBranch(level + 1, 2 * x + 1, 2 * y);
            DecodeBranch(level + 1, 2 * x, 2 * y + 1);
            DecodeBranch(level + 1, 2 * x + 1, 2 * y + 1);
            return;
        }
        int l = left.C0, cb = left.C1, cr = left.C2, r = 0, mx, my;
        int rc = Log2(2 * left.Ref) + Log2(2 * top.Ref), mxc = Log2(2 * Math.Abs(left.Mx - top.Mx)), myc = Log2(2 * Math.Abs(left.My - top.My));
        bool intra = Bit(ref st[1 + left.Type + top.Type]);
        if (intra)
        {
            s.PredMv(out mx, out my, 0, left, top, n.Tr);
            int ld = Symbol(st.AsSpan(32), true);
            if (ld is < -255 or > 255) throw Invalid("invalid color");
            l += ld;
            if (s.NbPlanes > 2)
            {
                int cbd = Symbol(st.AsSpan(64), true), crd = Symbol(st.AsSpan(96), true);
                if (cbd is < -255 or > 255 || crd is < -255 or > 255) throw Invalid("invalid color");
                cb += cbd;
                cr += crd;
            }
        }
        else
        {
            if (s.RefFrames > 1) r = Symbol(st.AsSpan(128 + 1024 + 32 * rc), false);
            if ((uint)r >= (uint)s.RefFrames) throw Invalid("Invalid ref");
            s.PredMv(out mx, out my, r, left, top, n.Tr);
            int k = r != 0 ? 16 : 0;
            mx += Symbol(st.AsSpan(128 + 32 * (mxc + k)), true);
            my += Symbol(st.AsSpan(128 + 32 * (myc + k)), true);
        }
        s.SetBlocks(level, x, y, l, cb, cr, mx, my, r, intra ? BlockNode.Intra : 0);
    }

    // ---------------------------------------------------------------- headers

    private void DecodeQLogs()
    {
        var s = _s;
        for (int p = 0; p < s.NbPlanes; p++)
            for (int level = 0; level < s.DecompositionCount; level++)
                for (int o = level != 0 ? 1 : 0; o < 4; o++)
                    s.Planes[p].Band[level * 4 + o].QLog = p == 2 ? s.Planes[1].Band[level * 4 + o].QLog : o == 2 ? s.Planes[p].Band[level * 4 + 1].QLog : Header(true);
    }

    private void DecompositionCount()
    {
        int v = Header(false);
        if (v is <= 0 or > SnowIdwt.MaxDecompositions) throw Invalid($"Error s->spatial_decomposition_count is {v}");
        _s.DecompositionCount = v;
    }

    private void DecodeHeader()
    {
        var s = _s;
        byte key = 128;
        s.KeyFrame = Bit(ref key);
        if (s.KeyFrame || s.AlwaysReset)
        {
            s.ResetContexts();
            s.DecompositionType = s.QLog = s.QBias = s.MvScale = s.BlockMaxDepth = 0;
        }
        if (s.KeyFrame)
        {
            int v = Header(false);
            if (v != 0) throw Invalid($"Error s->version is {v}");
            s.AlwaysReset = Bit(ref s.HeaderState[0]);
            s.TemporalType = Header(false);
            s.TemporalCount = Header(false);
            DecompositionCount();
            s.ColorSpaceType = Header(false);
            if (s.ColorSpaceType == 1)
            {
                Par.PixelFormat = PixelFormat.Gray;
                s.NbPlanes = 1;
            }
            else if (s.ColorSpaceType == 0)
            {
                s.HShift = Header(false);
                s.VShift = Header(false);
                (int hs, int vs) = (s.HShift, s.VShift);
                Par.PixelFormat = PixelFormat.Yuv420p;
                if (hs != vs || hs is < 0 or > 2)
                {
                    s.HShift = s.VShift = 1;
                    throw Invalid($"unsupported color subsample mode {hs} {vs}");
                }
                Par.PixelFormat = hs == 0 ? PixelFormat.Yuv444p : hs == 1 ? PixelFormat.Yuv420p : PixelFormat.Yuv410p;
                s.NbPlanes = 3;
            }
            else
            {
                s.HShift = s.VShift = 1;
                Par.PixelFormat = PixelFormat.Yuv420p;
                throw Invalid("unsupported color space");
            }
            s.SpatialScalability = Bit(ref s.HeaderState[0]);
            v = Header(false);
            if ((uint)v >= SnowContext.MaxRefFrames) throw Invalid($"Error s->max_ref_frames is {v}");
            s.MaxRef = v + 1;
            DecodeQLogs();
        }
        else
        {
            if (Bit(ref s.HeaderState[0]))
            {
                for (int i = 0; i < Math.Min(s.NbPlanes, 2); i++)
                {
                    var p = s.Planes[i];
                    p.DiagMc = Bit(ref s.HeaderState[0]);
                    int taps = Header(false), sum = 0;
                    if ((uint)taps >= 3) throw Invalid("invalid filter");
                    p.HTaps = taps * 2 + 2;
                    for (int k = p.HTaps / 2; k > 0; k--)
                    {
                        uint c = (uint)Header(false);
                        if (c > 127) throw Invalid("invalid filter");
                        p.HCoeff[k] = (int)c * (1 - 2 * (k & 1));
                        sum += p.HCoeff[k];
                    }
                    p.HCoeff[0] = (sbyte)(32 - sum);
                }
                (s.Planes[2].DiagMc, s.Planes[2].HTaps) = (s.Planes[1].DiagMc, s.Planes[1].HTaps);
                s.Planes[1].HCoeff.CopyTo(s.Planes[2].HCoeff, 0);
            }
            if (Bit(ref s.HeaderState[0]))
            {
                DecompositionCount();
                DecodeQLogs();
            }
        }
        s.DecompositionType += Header(true);
        if ((uint)s.DecompositionType > 1) throw Invalid($"spatial_decomposition_type {s.DecompositionType} not supported");
        if (Math.Min(s.Width >> s.HShift, s.Height >> s.VShift) >> (s.DecompositionCount - 1) <= 1) throw Invalid($"spatial_decomposition_count {s.DecompositionCount} too large for size");
        if (s.Width > 65536 - 4) throw Invalid($"Width {s.Width} is too large");
        s.QLog += Header(true);
        s.MvScale += Header(true);
        s.QBias += Header(true);
        s.BlockMaxDepth += Header(true);
        if (s.BlockMaxDepth is < 0 or > 1 || (uint)s.MvScale > 256)
        {
            s.BlockMaxDepth = s.MvScale = 0;
            throw Invalid("block_max_depth is too large");
        }
        if (s.QBias is < -127 or > 127)
        {
            s.QBias = 0;
            throw Invalid("qbias is too large");
        }
    }

    // ---------------------------------------------------------------- frames

    private void PreparePictures()
    {
        var s = _s;
        var t = _pics[s.MaxRef - 1];
        for (int i = s.MaxRef - 1; i > 0; i--) _pics[i] = _pics[i - 1];
        _pics[0] = _current;
        _current = t;
        t.Unref();
        if (s.KeyFrame) s.RefFrames = 0;
        else
        {
            int i;
            for (i = 0; i < s.MaxRef && _pics[i].HasBuffers; i++)
                if (i != 0 && _pics[i - 1].IsKey) break;
            s.RefFrames = i;
            if (i == 0) throw Invalid("No reference frames");
        }
        t.AllocVideo(Par.PixelFormat, s.Width, s.Height, pool: Pictures);
        t.IsKey = s.KeyFrame;
        t.PictureType = s.KeyFrame ? PictureType.I : PictureType.P;
        for (int i = 0; i < s.RefFrames; i++) s.Last[i] = Pic(_pics[i]);
    }

    private static SnowPic Pic(Frame f)
    {
        var p = f.Planes;
        var r = new SnowPic { B0 = p[0].Buffer!.Array, O0 = p[0].Offset, S0 = p[0].Stride };
        if (p.Length > 2) (r.B1, r.B2, r.O1, r.O2, r.S1) = (p[1].Buffer!.Array, p[2].Buffer!.Array, p[1].Offset, p[2].Offset, p[1].Stride);
        return r;
    }

    protected override void Decode(Packet pkt)
    {
        var s = _s;
        int size = pkt.Data.Length;
        if (_data.Length < size) _data = new byte[size + size / 2];
        pkt.Data.CopyTo(_data);
        _c.Init(_data.AsSpan(0, size));
        DecodeHeader();
        if (_current.HasBuffers && _current.PixelFormat != Par.PixelFormat) throw SharpFFException.NotSupported("snow: pixel format changed");
        s.InitAfterHeader();
        for (int level = 0; level < s.DecompositionCount; level++)
            for (int o = level != 0 ? 1 : 0; o < 4; o++)
            {
                var b = s.Planes[0].Band[level * 4 + o];
                int n = (b.Width + 1) * b.Height + 1;
                if (_coeffs[level * 4 + o].Length < n) _coeffs[level * 4 + o] = new int[n];
            }
        for (int i = 0; i < s.NbPlanes; i++)
        {
            var p = s.Planes[i];
            p.FastMc = p.DiagMc && p.HTaps == 6 && p.HCoeff[0] == 40 && p.HCoeff[1] == -10 && p.HCoeff[2] == 2;
        }
        s.AllocBlocks();
        PreparePictures();
        for (int y = 0; y < s.BHeight; y++)
            for (int x = 0; x < s.BWidth; x++)
            {
                if (_c.Pos >= _c.End) throw Invalid("truncated packet");
                DecodeBranch(0, x, y);
            }
        for (int i = 0; i < s.NbPlanes; i++)
        {
            var p = s.Planes[i];
            for (int level = 0; level < s.DecompositionCount; level++)
                for (int o = level != 0 ? 1 : 0; o < 4; o++)
                    Unpack(p.Band[level * 4 + o], _coeffs[level * 4 + o], p.Band[level * 4 + o].Parent, level != 0 ? _coeffs[(level - 1) * 4 + o] : null);
            for (int level = 0; level < s.DecompositionCount; level++)
                for (int o = level != 0 ? 1 : 0; o < 4; o++)
                    Dequantize(p.Band[level * 4 + o], _coeffs[level * 4 + o], (level | o) == 0);
            SnowIdwt.Spatial(s.Idwt, s.IdwtTemp, p.Width, p.Height, p.Width, s.DecompositionType, s.DecompositionCount);
            if (s.QLog == SnowContext.LosslessQLog)
                foreach (ref short v in s.Idwt.AsSpan(0, p.Width * p.Height)) v <<= SnowContext.FracBits;
            var plane = _current.Planes[i];
            s.PredictPlane(i, true, plane.Buffer!.Array, plane.Offset, plane.Stride);
        }
        _pics[s.MaxRef - 1].Unref();

        var f = NewFrame();
        f.Ref(_current);
        (f.ColorRange, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ChromaLocation) = (Par.ColorRange, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace, Par.ChromaLocation);
        f.SampleAspectRatio = Par.SampleAspectRatio;
        SetTiming(f, pkt);
        Output(f);
    }

    protected override void ResetState() { }
}
