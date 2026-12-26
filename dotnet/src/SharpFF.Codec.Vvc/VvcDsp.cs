// Port of libavcodec/vvc/dsp.c, dsp_template.c and videodsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.CPort;
using SharpFF.Codec.Dsp;
using SharpFF.Util;
using static SharpFF.Codec.Vvc.Vvc;

namespace SharpFF.Codec.Vvc;

/// <summary>Pointer to samples; the offset counts bytes, indices and differences count samples.</summary>
internal readonly struct Pix<P>(byte[] a, int o) where P : struct, IPixel
{
    public readonly byte[] A = a;
    public readonly int O = o;

    public Pix(HPtr<byte> p) : this(p.A!, p.O) { }

    public int this[int i]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)] get => P.Get(A, O + (i << P.Size - 1));
        [MethodImpl(MethodImplOptions.AggressiveInlining)] set => P.Set(A, O + (i << P.Size - 1), value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Pix<P> operator +(Pix<P> p, int n) => new(p.A, p.O + (n << P.Size - 1));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Pix<P> operator -(Pix<P> p, int n) => new(p.A, p.O - (n << P.Size - 1));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Pix<P> operator ++(Pix<P> p) => new(p.A, p.O + P.Size);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static implicit operator Pix<P>(byte[] a) => new(a, 0);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public Span<byte> Bytes(int n) => new(A, O, n << P.Size - 1);
    public void CopyFrom(Pix<P> src, int n)
    {
        if (n > 0) src.Bytes(n).CopyTo(Bytes(n));
    }
}

/// <summary>Pointer to intermediate samples: 16 bits, or 32 bits in two elements for depths above 12.</summary>
internal readonly struct Tmp<P>(short[] a, int o) where P : struct, IPixel
{
    public readonly short[] A = a;
    public readonly int O = o;

    public Tmp(HPtr<short> p) : this(p.A!, p.O) { }
    public Tmp(short[] a) : this(a, 0) { }

    public int this[int i]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)] get => P.Depth > 12 ? (ushort)A[O + 2 * i] | A[O + 2 * i + 1] << 16 : A[O + i];
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set
        {
            if (P.Depth > 12) (A[O + 2 * i], A[O + 2 * i + 1]) = ((short)value, (short)(value >> 16));
            else A[O + i] = (short)value;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Tmp<P> operator +(Tmp<P> p, int n) => new(p.A, p.O + (P.Depth > 12 ? 2 * n : n));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Tmp<P> operator -(Tmp<P> p, int n) => new(p.A, p.O - (P.Depth > 12 ? 2 * n : n));
}

internal static class PixExtensions
{
    /// <summary>*p++.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int PostInc<P>(this ref Pix<P> p) where P : struct, IPixel
    {
        int v = p[0];
        p++;
        return v;
    }
}

/// <summary>VVCDSPContext and VideoDSPContext. The members with the names of the C sub-contexts return the object itself.</summary>
internal abstract class VvcDsp
{
    public VvcDsp Inter => this;
    public VvcDsp Intra => this;
    public VvcDsp Itx => this;
    public VvcDsp Lmcs => this;
    public VvcDsp Lf => this;
    public VvcDsp Sao => this;
    public VvcDsp Alf => this;

    public static VvcDsp Create(int depth) => depth switch
    {
        8 => new VvcDsp<Px8>(),
        10 => new VvcDsp<Px10>(),
        12 => new VvcDsp<Px12>(),
        14 => new VvcDsp<Px14>(),
        _ => new VvcDsp<Px16b>(),
    };

    internal abstract void EmulatedEdgeMc(HPtr<byte> dst, HPtr<byte> src, int dstStride, int srcStride, int blockW, int blockH, int x, int y, int w, int h);
    internal abstract void AddResidual(HPtr<byte> dst, HPtr<int> res, int w, int h, int stride);
    internal abstract void PredResidualJoint(HPtr<int> dst, HPtr<int> src, int w, int h, int cSign, int shift);
    internal abstract void TransformBdpcm(HPtr<int> coeffs, int width, int height, int vertical, int log2TransformRange);
    internal abstract void AdaptiveColorTransform(HPtr<int> y, HPtr<int> u, HPtr<int> v, int width, int height);
    internal abstract void Itx1d(int type, int size, HPtr<int> coeffs, int stride, ulong nz);
    internal abstract void Put(int chroma, int idx, int my, int mx, HPtr<short> dst, HPtr<byte> src, int srcStride, int h, HPtr<sbyte> hf, HPtr<sbyte> vf, int w);
    /// <summary>The same for the fraction of a motion vector, in 1/16 or 1/32 samples.</summary>
    internal virtual void PutMv(HPtr<short> dst, HPtr<byte> src, int srcStride, int w, int h, int mx, int my, bool chroma, int hpelIfIdx)
    {
        sbyte[] f = chroma ? Vvc.VvcInterChromaFilters : Vvc.VvcInterLumaFilters;
        int first = hpelIfIdx * 128, taps = chroma ? 4 : 8;
        Put(chroma ? 1 : 0, 31 - System.Numerics.BitOperations.LeadingZeroCount((uint)w | 1) - 1, my != 0 ? 1 : 0, mx != 0 ? 1 : 0, dst, src, srcStride, h, f.H(first + mx * taps), f.H(first + my * taps), w);
    }
    internal abstract void PutUni(int chroma, int idx, int my, int mx, HPtr<byte> dst, int dstStride, HPtr<byte> src, int srcStride, int h, HPtr<sbyte> hf, HPtr<sbyte> vf, int w);
    internal abstract void PutUniW(int chroma, int idx, int my, int mx, HPtr<byte> dst, int dstStride, HPtr<byte> src, int srcStride, int h, int denom, int wx, int ox, HPtr<sbyte> hf, HPtr<sbyte> vf, int w);
    internal abstract void PutScaled(int chroma, int idx, HPtr<short> dst, HPtr<byte> src, int srcStride, int srcHeight, int x, int y, int dx, int dy, int h, HPtr<sbyte> hf, HPtr<sbyte> vf, int w);
    internal abstract void PutUniScaled(int chroma, int idx, HPtr<byte> dst, int dstStride, HPtr<byte> src, int srcStride, int srcHeight, int x, int y, int dx, int dy, int h, HPtr<sbyte> hf, HPtr<sbyte> vf, int w);
    internal abstract void PutUniWScaled(int chroma, int idx, HPtr<byte> dst, int dstStride, HPtr<byte> src, int srcStride, int srcHeight, int x, int y, int dx, int dy, int h, int denom, int wx, int ox, HPtr<sbyte> hf, HPtr<sbyte> vf, int w);
    internal abstract void Avg(HPtr<byte> dst, int dstStride, HPtr<short> src0, HPtr<short> src1, int w, int h);
    internal abstract void WAvg(HPtr<byte> dst, int dstStride, HPtr<short> src0, HPtr<short> src1, int w, int h, int denom, int w0, int w1, int o);
    internal abstract void PutCiip(HPtr<byte> dst, int dstStride, int w, int h, HPtr<byte> inter, int interStride, int intraWeight);
    internal abstract void PutGpm(HPtr<byte> dst, int dstStride, int w, int h, HPtr<short> src0, HPtr<short> src1, HPtr<byte> weights, int stepX, int stepY);
    internal abstract void ProfFetch(HPtr<short> dst, HPtr<byte> src, int srcStride, HPtr<sbyte> hf, HPtr<sbyte> vf, int xFrac, int yFrac);
    internal abstract void ApplyProf(HPtr<short> dst, HPtr<short> src, HPtr<short> diffX, HPtr<short> diffY);
    internal abstract void ApplyProfUni(HPtr<byte> dst, int dstStride, HPtr<short> src, HPtr<short> diffX, HPtr<short> diffY);
    internal abstract void ApplyProfUniW(HPtr<byte> dst, int dstStride, HPtr<short> src, HPtr<short> diffX, HPtr<short> diffY, int denom, int wx, int ox);
    internal abstract void ApplyBdof(HPtr<byte> dst, int dstStride, HPtr<short> src0, HPtr<short> src1, int w, int h, HPtr<byte> int0, int stride0, HPtr<byte> int1, int stride1);
    internal abstract void Dmvr(int my, int mx, HPtr<short> dst, HPtr<byte> src, int srcStride, int h, long fx, long fy, int w);
    internal abstract int Sad(HPtr<short> src0, HPtr<short> src1, int dx, int dy, int w, int h);
    /// <summary>All offsets of a 5x5 search but the one in the middle.</summary>
    internal virtual void SadSearch(HPtr<short> src0, HPtr<short> src1, int w, int h, Span<int> sad)
    {
        for (int i = 0; i < 25; i++) if (i != 12) sad[i] = Sad(src0, src1, i % 5, i / 5, w, h);
    }
    internal abstract void IntraCclmPred(VvcLocal lc, int x0, int y0, int width, int height);
    internal abstract void LmcsScaleChroma(VvcLocal lc, Ptr<int> coeff, int width, int height, int x0Cu, int y0Cu);
    internal abstract void IntraPred(VvcLocal lc, int x0, int y0, int width, int height, int cIdx);
    internal abstract void LmcsMap(HPtr<byte> dst, int stride, int width, int height, VvcLmcs lmcs, bool inverse);
    internal abstract void Filter(int chroma, HPtr<byte> dst, int dstStride, HPtr<byte> src, int srcStride, int width, int height, HPtr<short> filter, Ptr<short> clip, int vbPos);
    /// <summary>Classification and luma filter in one; false if the vector instructions for it are missing.</summary>
    internal abstract bool FilterClassified(HPtr<byte> dst, int dStride, HPtr<byte> src, int sStride, int width, int height, ReadOnlySpan<short> coeffSet, ReadOnlySpan<byte> clipIdxSet, ReadOnlySpan<byte> classToFilt, int vb);
    internal abstract void FilterCc(HPtr<byte> dst, int dstStride, HPtr<byte> luma, int lumaStride, int width, int height, int hs, int vs, HPtr<short> filter, int vbPos);
    internal abstract void Classify(Ptr<int> classIdx, Ptr<int> transposeIdx, HPtr<byte> src, int srcStride, int width, int height, int vbPos, Ptr<int> gradientTmp);
    internal abstract void ReconCoeffAndClip(Ptr<short> coeff, Ptr<short> clip, Ptr<int> classIdx, Ptr<int> transposeIdx, int size, Ptr<short> coeffSet, Ptr<byte> clipIdxSet, Ptr<byte> classToFilt);
    internal abstract void GetClipFromIdx(Ptr<short> clip, Ptr<byte> clipIdx);
    internal abstract void FilterChroma(int vertical, HPtr<byte> pix, int stride, ref DeblockEdge edge, int shift, bool whole);
    internal abstract void FilterLuma(int vertical, HPtr<byte> pix, int stride, ref DeblockEdge edge, int horCtuEdge);
    internal abstract int LadfLevel(int vertical, HPtr<byte> pix, int stride);
    internal abstract void BandFilter(int tab, HPtr<byte> dst, HPtr<byte> src, int strideDst, int strideSrc, HPtr<short> saoOffsetVal, int saoLeftClass, int width, int height);
    internal abstract void EdgeFilter(int tab, HPtr<byte> dst, HPtr<byte> src, int strideDst, HPtr<short> saoOffsetVal, int eo, int width, int height);
    internal abstract void EdgeRestore(int restore, HPtr<byte> dst, HPtr<byte> src, int strideDst, int strideSrc, SaoParams sao, Ptr<int> borders, int width, int height, int cIdx, Ptr<byte> vertEdge, Ptr<byte> horizEdge, Ptr<byte> diagEdge);
}

internal readonly struct Px16b : IPixel
{
    public static int Depth => 16;
    public static int Size => 2;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Get(byte[] a, int i) => Px16.Get(a, i);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Set(byte[] a, int i, int v) => Px16.Set(a, i, v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Put4(byte[] a, int i, int v0, int v1, int v2, int v3) => Px16.Put4(a, i, v0, v1, v2, v3);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static System.Runtime.Intrinsics.Vector128<int> Load4(byte[] a, int i) => Px16.Load4(a, i);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static System.Runtime.Intrinsics.Vector256<int> Load8(byte[] a, int i) => Px16.Load8(a, i);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Store4(byte[] a, int i, System.Runtime.Intrinsics.Vector128<int> v) => Px16.Store4(a, i, v, ushort.MaxValue);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Store8(byte[] a, int i, System.Runtime.Intrinsics.Vector256<int> v) => Px16.Store8(a, i, v, ushort.MaxValue);
}

internal sealed partial class VvcDsp<P> : VvcDsp where P : struct, IPixel
{
    private const int ALF_GRADIENT_STEP = 2, ALF_GRADIENT_BORDER = 2, ALF_NUM_DIR = 4;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ClipIntp2(int v, int p) => CPort.Lib.ClipIntP2(v, p);
    private static int ClipUintp2(int v, int p) => (v & ~((1 << p) - 1)) != 0 ? ~v >> 31 & (1 << p) - 1 : v;
    private static int Log2(int v) => System.Numerics.BitOperations.Log2((uint)v | 1);
    private static int ZeroExtend(int v, int bits) => v & (1 << bits) - 1;
    private static int SCALED_INT(int x) => x >> 10;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Clip(int v) => (v & ~((1 << P.Depth) - 1)) != 0 ? ~v >> 31 & (1 << P.Depth) - 1 : v;

    internal override void EmulatedEdgeMc(HPtr<byte> dst, HPtr<byte> src, int dstStride, int srcStride, int blockW, int blockH, int x, int y, int w, int h)
    {
        if (Avx2.IsSupported && ClampedCopy(dst.A!, dst.O, dstStride, src.A!, src.O, srcStride, blockW, blockH, x, y, w, h)) return;
        Dsp.EmulatedEdge.Copy(dst.A!, dst.O, dstStride, src.A!, src.O - y * srcStride - x * P.Size, srcStride, blockW, blockH, x, y, w, h, P.Size);
    }

    internal override void AddResidual(HPtr<byte> _dst, HPtr<int> res, int w, int h, int stride)
    {
        var dst = new Pix<P>(_dst);
        for (int y = 0; y < h; y++, dst += stride >> P.Size - 1, res += w)
        {
            var r = res.Span(w);
            int x = 0;
            for (; x <= r.Length - 8; x += 8)
                P.Store8(dst.A, dst.O + x * P.Size, P.Load8(dst.A, dst.O + x * P.Size) + Vector256.Create(r.Slice(x, 8)));
            if (x <= r.Length - 4)
            {
                P.Store4(dst.A, dst.O + x * P.Size, P.Load4(dst.A, dst.O + x * P.Size) + Vector128.Create(r.Slice(x, 4)));
                x += 4;
            }
            for (; x < r.Length; x++) dst[x] = Clip(dst[x] + r[x]);
        }
    }

    internal override void PredResidualJoint(HPtr<int> dst, HPtr<int> src, int w, int h, int cSign, int shift)
    {
        Span<int> d = dst.Span(w * h), s = src.Span(w * h);
        for (int i = 0; i < d.Length; i++) d[i] = (s[i] * cSign) >> shift;
    }

    internal override void TransformBdpcm(HPtr<int> coeffs, int width, int height, int vertical, int log2TransformRange)
    {
        var c = coeffs.Span(width * height);
        if (vertical != 0) for (int i = width; i < c.Length; i++) c[i] = CPort.Lib.ClipIntP2(c[i] + c[i - width], log2TransformRange);
        else
            for (int y = 0; y < height; y++)
                for (int x = 1; x < width; x++) c[y * width + x] = CPort.Lib.ClipIntP2(c[y * width + x] + c[y * width + x - 1], log2TransformRange);
    }

    internal override void AdaptiveColorTransform(HPtr<int> y, HPtr<int> u, HPtr<int> v, int width, int height)
    {
        int bits = P.Depth + 1;
        for (int i = 0; i < width * height; i++)
        {
            int y0 = CPort.Lib.ClipIntP2(y[i], bits), cg = CPort.Lib.ClipIntP2(u[i], bits), co = CPort.Lib.ClipIntP2(v[i], bits);
            int t = y0 - (cg >> 1);
            y[i] = cg + t;
            u[i] = t - (co >> 1);
            v[i] = co + u[i];
        }
    }

    /// <summary>One dimensional inverse transform; <paramref name="size"/> is log2 - 1.</summary>
    internal override void Itx1d(int type, int size, HPtr<int> coeffs, int stride, ulong nz)
    {
        switch (type * 8 + size)
        {
            case 0: VvcInvDct2_2(coeffs, stride, nz); break;
            case 1: VvcInvDct2_4(coeffs, stride, nz); break;
            case 2: VvcInvDct2_8(coeffs, stride, nz); break;
            case 3: VvcInvDct2_16(coeffs, stride, nz); break;
            case 4: VvcInvDct2_32(coeffs, stride, nz); break;
            case 5: VvcInvDct2_64(coeffs, stride, nz); break;
            case 8 * VVC_DST7 + 1: VvcInvDst7_4(coeffs, stride, nz); break;
            case 8 * VVC_DST7 + 2: VvcInvDst7_8(coeffs, stride, nz); break;
            case 8 * VVC_DST7 + 3: VvcInvDst7_16(coeffs, stride, nz); break;
            case 8 * VVC_DST7 + 4: VvcInvDst7_32(coeffs, stride, nz); break;
            case 8 * VVC_DCT8 + 1: VvcInvDct8_4(coeffs, stride, nz); break;
            case 8 * VVC_DCT8 + 2: VvcInvDct8_8(coeffs, stride, nz); break;
            case 8 * VVC_DCT8 + 3: VvcInvDct8_16(coeffs, stride, nz); break;
            case 8 * VVC_DCT8 + 4: VvcInvDct8_32(coeffs, stride, nz); break;
        }
    }
}

/// <summary>The values of the 4 sample parts of an edge.</summary>
internal struct DeblockEdge
{
    public InlineArray4<int> Beta, Tc;
    public InlineArray4<byte> NoP, NoQ, MaxLenP, MaxLenQ;
}
