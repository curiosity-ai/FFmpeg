// Port of the quantisers of libavcodec/mpegvideo_enc.c and libavcodec/x86/mpegvideoenc_template.c, of libavcodec/mpegvideo_unquantize.c
// with libavcodec/x86/mpegvideo.c, and of the comparison functions of libavcodec/me_cmp.c and snow_dwt.c that need an encoder
// (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.Mpeg4;

namespace SharpFF.Codec.MpegEncode;

/// <summary>ScanTable.</summary>
internal sealed class Scan
{
    public readonly byte[] Table = new byte[64], Perm = new byte[64], RasterEnd = new byte[64];

    public Scan(ReadOnlySpan<byte> table, ReadOnlySpan<byte> permutation)
    {
        int end = -1;
        for (int i = 0; i < 64; i++)
        {
            Table[i] = table[i];
            Perm[i] = permutation[table[i]];
            end = Math.Max(end, Perm[i]);
            RasterEnd[i] = (byte)end;
        }
        // pshufb operands: 32 positions from each of the four pairs of rows (0, 2 | 1, 3), (1, 3 | 0, 2), (4, 6 | 5, 7) and (5, 7 | 4, 6)
        _shuffle.AsSpan().Fill(0x80);
        for (int i = 0; i < 64; i++)
        {
            int row = Perm[i] >> 3, lane = i >> 4 & 1, source = (row & 4) >> 1 | (row & 1) ^ lane;
            _shuffle[(i & 32) * 4 + source * 32 + (i & 31)] = (byte)((row & 2) << 2 | Perm[i] & 7);
        }
    }

    private readonly byte[] _shuffle = new byte[256];

    /// <summary>Bit i is set if coefficient Perm[i] of the block is not zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong NonZero(ReadOnlySpan<short> block)
    {
        if (!Avx2.IsSupported) return NonZero(block, Perm);
        block = block[..64];
        ReadOnlySpan<byte> t = _shuffle.AsSpan(0, 256);
        var a = Avx2.PackSignedSaturate(Vector256.Create(block[..16]), Vector256.Create(block.Slice(16, 16))).AsByte();
        var c = Avx2.PackSignedSaturate(Vector256.Create(block.Slice(32, 16)), Vector256.Create(block.Slice(48, 16))).AsByte();
        Vector256<byte> b = Avx2.Permute2x128(a, a, 1), d = Avx2.Permute2x128(c, c, 1);
        return ~(Half(a, b, c, d, t[..128]) | (ulong)Half(a, b, c, d, t.Slice(128, 128)) << 32);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint Half(Vector256<byte> a, Vector256<byte> b, Vector256<byte> c, Vector256<byte> d, ReadOnlySpan<byte> t)
        {
            var r = Avx2.Shuffle(a, Vector256.Create(t[..32])) | Avx2.Shuffle(b, Vector256.Create(t.Slice(32, 32)))
                | (Avx2.Shuffle(c, Vector256.Create(t.Slice(64, 32))) | Avx2.Shuffle(d, Vector256.Create(t.Slice(96, 32))));
            return Vector256.Equals(r, Vector256<byte>.Zero).ExtractMostSignificantBits();
        }
    }

    /// <summary>The same for any scan order.</summary>
    public static ulong NonZero(ReadOnlySpan<short> block, ReadOnlySpan<byte> perm)
    {
        ulong r = 0;
        perm = perm[..64];
        for (int i = 0; i < perm.Length; i++)
            if (block[perm[i]] != 0) r |= 1UL << i;
        return r;
    }
}

internal enum UnquantKind { H263, Mpeg1, Mpeg2, Mjpeg }

internal sealed partial class MpvContext
{
    private const int QmatShift = 21, QuantBiasShift = 8;
    private short[] _tmpBlock = new short[64];

    // ---------------------------------------------------------------- forward

    private void Fdct(Span<short> d)
    {
        switch (M.DctAlgo)
        {
            case 1: MpegEncode.Fdct.IFast(d); break;
            case 2: MpegEncode.Fdct.Int8(d); break;
            case 6: MpegEncode.Fdct.Faan(d); break;
            default: FdctSse2.Transform(d); break;
        }
    }

    private void Denoise(Span<short> block)
    {
        if (DctErrorSum == null) return;
        int intra = MbIntra ? 1 : 0;
        DctCount[intra]++;
        var sum = DctErrorSum.AsSpan(intra * 64, 64);
        var offset = M.DctOffset.AsSpan(intra * 64, 64);
        for (int i = 0; i < 64; i++)
        {
            int level = block[i];
            if (level > 0)
            {
                sum[i] += level;
                level = Math.Max(level - offset[i], 0);
            }
            else if (level < 0)
            {
                sum[i] -= level;
                level = Math.Min(level + offset[i], 0);
            }
            block[i] = (short)level;
        }
    }

    /// <summary>s->dct_quantize: transforms, quantises and permutes the block and returns the last index in scan order.</summary>
    public int DctQuantize(Span<short> block, int n, int qscale, out bool overflow) => M.QuantKind switch
    {
        0 => QuantizeX86(block, n, qscale, out overflow),
        1 => QuantizeC(block, n, qscale, out overflow),
        _ => QuantizeTrellis(block, n, qscale, out overflow),
    };

    private int IntraDcScale(int n) => M.H263Aic ? 1 : n < 4 ? YDcScale : CDcScale;

    private static ReadOnlySpan<short> InvZigZag => [
        1, 2, 6, 7, 15, 16, 28, 29, 3, 5, 8, 14, 17, 27, 30, 43, 4, 9, 13, 18, 26, 31, 42, 44, 10, 12, 19, 25, 32, 41, 45, 54,
        11, 20, 24, 33, 40, 46, 53, 55, 21, 23, 34, 39, 47, 52, 56, 61, 22, 35, 38, 48, 51, 57, 60, 62, 36, 37, 49, 50, 58, 59, 63, 64];

    /// <summary>dct_quantize_ssse3.</summary>
    private int QuantizeX86(Span<short> block, int n, int qscale, out bool overflow)
    {
        block = block[..64];
        bool intra = MbIntra;
        short[] mt = !intra ? M.QInter16 : n < 4 ? M.QIntra16 : M.QChroma16;
        var qmat = mt.AsSpan(qscale * 128, 64);
        var bias = mt.AsSpan(qscale * 128 + 64, 64);
        bool h263 = (M.Format == OutFormat.H263 || M.Format == OutFormat.H261) && !M.MpegQuant;
        if (!Avx2.IsSupported) return QuantizeX86Scalar(block, n, qmat, bias, h263, out overflow);
        // through memory: vectors passed by reference to a method that is not inlined would never be kept in registers here
        FdctSse2.Transform(block);
        if (DctErrorSum != null) Denoise(block);
        var r01 = Vector256.Create((ReadOnlySpan<short>)block[..16]);
        var r23 = Vector256.Create((ReadOnlySpan<short>)block.Slice(16, 16));
        var r45 = Vector256.Create((ReadOnlySpan<short>)block.Slice(32, 16));
        var r67 = Vector256.Create((ReadOnlySpan<short>)block.Slice(48, 16));
        int level = 0;
        var last = Vector256<short>.Zero;
        if (intra)
        {
            int dc = r01.ToScalar(), q = IntraDcScale(n);
            level = M.H263Aic ? (dc + 4) >> 3 : ((dc >> 2) + q) / (2 * q);
            r01 = r01.WithElement(0, (short)0);
            last = Vector256.CreateScalar((short)1);
        }
        var or = Vector256<short>.Zero;
        if (h263)
        {
            // the first row of the matrix serves all rows, which matters only with a matrix from the command line
            var m128 = Vector128.Create((ReadOnlySpan<short>)qmat[..8]);
            var b128 = -Vector128.Create((ReadOnlySpan<short>)bias[..8]);
            var m = Vector256.Create(m128, m128);
            var b = Vector256.Create(b128, b128).AsUInt16();
            r01 = StepH263(r01, m, b, InvZigZag, ref or, ref last);
            r23 = StepH263(r23, m, b, InvZigZag[16..], ref or, ref last);
            r45 = StepH263(r45, m, b, InvZigZag[32..], ref or, ref last);
            r67 = StepH263(r67, m, b, InvZigZag[48..], ref or, ref last);
        }
        else
        {
            r01 = StepMpeg(r01, qmat, bias, InvZigZag, ref or, ref last);
            r23 = StepMpeg(r23, qmat[16..], bias[16..], InvZigZag[16..], ref or, ref last);
            r45 = StepMpeg(r45, qmat[32..], bias[32..], InvZigZag[32..], ref or, ref last);
            r67 = StepMpeg(r67, qmat[48..], bias[48..], InvZigZag[48..], ref or, ref last);
        }
        overflow = Avx2.SubtractSaturate(or.AsUInt16(), Vector256.Create((ushort)M.MaxQCoeff)) != Vector256<ushort>.Zero;
        var l = Sse2.Max(last.GetLower(), last.GetUpper());
        l = Sse2.Max(l, Sse2.Shuffle(l.AsInt32(), 0x4E).AsInt16());
        l = Sse2.Max(l, Sse2.Shuffle(l.AsInt32(), 0xB1).AsInt16());
        l = Sse2.Max(l, Sse2.ShiftRightLogical(l.AsInt32(), 16).AsInt16());
        int count = l.ToScalar();
        if (M.PermTranspose)
        {
            Transpose(ref r01, ref r23, ref r45, ref r67);
            r01.CopyTo(block);
            r23.CopyTo(block[16..]);
            r45.CopyTo(block[32..]);
            r67.CopyTo(block[48..]);
        }
        else
        {
            Span<short> t = _tmpBlock;
            r01.CopyTo(t);
            r23.CopyTo(t[16..]);
            r45.CopyTo(t[32..]);
            r67.CopyTo(t[48..]);
            var perm = M.Perm;
            for (int i = 0; i < 64; i++) block[perm[i]] = t[i];
        }
        if (intra) block[0] = (short)level;
        return count - 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> StepH263(Vector256<short> v, Vector256<short> m, Vector256<ushort> b, ReadOnlySpan<short> zz, ref Vector256<short> or, ref Vector256<short> last)
    {
        var a = Avx2.MultiplyHigh(Avx2.SubtractSaturate(Avx2.Abs(v), b).AsInt16(), m);
        or |= a;
        a = Avx2.Sign(a, v);
        last = Avx2.Max(last, Avx2.AndNot(Avx2.CompareEqual(a, Vector256<short>.Zero), Vector256.Create(zz[..16])));
        return a;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> StepMpeg(Vector256<short> v, ReadOnlySpan<short> m, ReadOnlySpan<short> b, ReadOnlySpan<short> zz, ref Vector256<short> or, ref Vector256<short> last)
    {
        var a = Avx2.MultiplyHigh(Avx2.AddSaturate(Avx2.Abs(v), Vector256.Create(b[..16]).AsUInt16()).AsInt16(), Vector256.Create(m[..16]));
        or |= a;
        a = Avx2.Sign(a, v);
        last = Avx2.Max(last, Avx2.AndNot(Avx2.CompareEqual(a, Vector256<short>.Zero), Vector256.Create(zz[..16])));
        return a;
    }

    /// <summary>8x8 transposition of rows held in pairs.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(ref Vector256<short> r01, ref Vector256<short> r23, ref Vector256<short> r45, ref Vector256<short> r67)
    {
        var a02 = Avx2.Permute2x128(r01, r23, 0x20); // rows 0, 2
        var a13 = Avx2.Permute2x128(r01, r23, 0x31); // 1, 3
        var a46 = Avx2.Permute2x128(r45, r67, 0x20);
        var a57 = Avx2.Permute2x128(r45, r67, 0x31);
        // lanes: (0,1) | (2,3) and (4,5) | (6,7)
        var l0 = Avx2.UnpackLow(a02, a13).AsInt32();
        var h0 = Avx2.UnpackHigh(a02, a13).AsInt32();
        var l1 = Avx2.UnpackLow(a46, a57).AsInt32();
        var h1 = Avx2.UnpackHigh(a46, a57).AsInt32();
        // combine 01 with 23
        var p0 = Avx2.Permute2x128(l0, l1, 0x20); // (01 lo) | (45 lo)
        var p1 = Avx2.Permute2x128(l0, l1, 0x31); // (23 lo) | (67 lo)
        var p2 = Avx2.Permute2x128(h0, h1, 0x20);
        var p3 = Avx2.Permute2x128(h0, h1, 0x31);
        var q0 = Avx2.UnpackLow(p0, p1).AsInt64(); // columns 0, 1 of rows 0-3 | 4-7
        var q1 = Avx2.UnpackHigh(p0, p1).AsInt64();
        var q2 = Avx2.UnpackLow(p2, p3).AsInt64();
        var q3 = Avx2.UnpackHigh(p2, p3).AsInt64();
        r01 = Avx2.Permute4x64(q0, 0xD8).AsInt16();
        r23 = Avx2.Permute4x64(q1, 0xD8).AsInt16();
        r45 = Avx2.Permute4x64(q2, 0xD8).AsInt16();
        r67 = Avx2.Permute4x64(q3, 0xD8).AsInt16();
    }

    private int QuantizeX86Scalar(Span<short> block, int n, ReadOnlySpan<short> qmat, ReadOnlySpan<short> bias, bool h263, out bool overflow)
    {
        FdctSse2.Transform(block);
        Denoise(block);
        int level = 0, last = 0, or = 0, q = IntraDcScale(n);
        if (MbIntra)
        {
            level = M.H263Aic ? (block[0] + 4) >> 3 : ((block[0] >> 2) + q) / (2 * q);
            block[0] = 0;
            last = 1;
        }
        Span<short> t = _tmpBlock;
        for (int i = 0; i < 64; i++)
        {
            int v = block[i], a = (ushort)(short)Math.Abs(v);
            a = h263 ? (short)Math.Max(a - (ushort)-bias[i & 7], 0) * qmat[i & 7] >> 16 : (short)Math.Min(a + (ushort)bias[i], 65535) * qmat[i] >> 16;
            or |= (ushort)a;
            t[i] = (short)(v < 0 ? -a : v == 0 ? 0 : a);
            if (t[i] != 0) last = Math.Max(last, InvZigZag[i]);
        }
        overflow = or > M.MaxQCoeff;
        var perm = M.Perm;
        for (int i = 0; i < 64; i++) block[perm[i]] = t[i];
        if (MbIntra) block[0] = (short)level;
        return last - 1;
    }

    /// <summary>dct_quantize_c.</summary>
    private int QuantizeC(Span<short> block, int n, int qscale, out bool overflow)
    {
        block = block[..64];
        Fdct(block);
        Denoise(block);
        int start, last, bias;
        ReadOnlySpan<byte> scan;
        ReadOnlySpan<int> qmat;
        if (MbIntra)
        {
            int q = IntraDcScale(n) << 3;
            block[0] = (short)((block[0] + (q >> 1)) / q);
            start = 1;
            last = 0;
            scan = M.IntraScan.Table;
            qmat = (n < 4 ? M.QIntra : M.QChroma).AsSpan(qscale * 64, 64);
            bias = M.IntraQuantBias * (1 << (QmatShift - QuantBiasShift));
        }
        else
        {
            start = 0;
            last = -1;
            scan = M.InterScan.Table;
            qmat = M.QInter.AsSpan(qscale * 64, 64);
            bias = M.InterQuantBias * (1 << (QmatShift - QuantBiasShift));
        }
        uint threshold1 = (uint)((1 << QmatShift) - bias - 1), threshold2 = threshold1 << 1;
        for (int i = 63; i >= start; i--)
        {
            int j = scan[i];
            long level = (long)block[j] * qmat[j];
            if ((ulong)(level + threshold1) > threshold2)
            {
                last = i;
                break;
            }
            block[j] = 0;
        }
        int max = 0;
        for (int i = start; i <= last; i++)
        {
            int j = scan[i];
            long level = (long)block[j] * qmat[j];
            if ((ulong)(level + threshold1) > threshold2)
            {
                if (level > 0)
                {
                    level = (bias + level) >> QmatShift;
                    block[j] = (short)level;
                }
                else
                {
                    level = (bias - level) >> QmatShift;
                    block[j] = (short)-level;
                }
                max |= (int)level;
            }
            else block[j] = 0;
        }
        overflow = M.MaxQCoeff < max;
        if (M.PermNone || last <= 0) return last;
        // ff_block_permute
        Span<short> t = _tmpBlock;
        var perm = M.Perm;
        for (int i = 0; i <= last; i++)
        {
            int j = scan[i];
            t[j] = block[j];
            block[j] = 0;
        }
        for (int i = 0; i <= last; i++) block[perm[scan[i]]] = t[scan[i]];
        return last;
    }

    // ---------------------------------------------------------------- trellis

    private static int UniIndex(int run, int level) => run * 128 + level;

    /// <summary>dct_quantize_trellis_c.</summary>
    private int QuantizeTrellis(Span<short> block, int n, int qscale, out bool overflow)
    {
        block = block[..64];
        Fdct(block);
        Denoise(block);
        bool h26x = M.Format is OutFormat.H263 or OutFormat.H261, intra = MbIntra;
        int qmul = qscale * 16, qadd = ((qscale - 1) | 1) * 8, mpeg2Q = M.QScaleType ? MpegVideo.Mpeg12Data.NonLinearQscale[qscale] : qscale << 1;
        int start, last, bias = 0, escLength = M.AcEscLength, lambda = (int)(Lambda2 >> 1);
        ReadOnlySpan<byte> scan, permScan, length, lastLength, perm = M.Perm;
        ReadOnlySpan<int> qmat;
        ReadOnlySpan<ushort> matrix;
        if (intra)
        {
            int q = IntraDcScale(n) << 3;
            if (M.H263Aic) qadd = 0;
            scan = M.IntraScan.Table;
            permScan = M.IntraScan.Perm;
            block[0] = (short)((block[0] + (q >> 1)) / q);
            start = 1;
            last = 0;
            qmat = (n < 4 ? M.QIntra : M.QChroma).AsSpan(qscale * 64, 64);
            matrix = n < 4 ? M.IntraMatrix : M.ChromaIntraMatrix;
            if (M.MpegQuant || M.Format is OutFormat.Mpeg1 or OutFormat.Mjpeg) bias = 1 << (QmatShift - 1);
            bool chroma = n > 3 && M.IntraChromaAcLength != null;
            length = chroma ? M.IntraChromaAcLength : M.IntraAcLength;
            lastLength = chroma ? M.IntraChromaAcLastLength : M.IntraAcLastLength;
        }
        else
        {
            scan = M.InterScan.Table;
            permScan = M.InterScan.Perm;
            start = 0;
            last = -1;
            qmat = M.QInter.AsSpan(qscale * 64, 64);
            matrix = M.InterMatrix;
            length = M.InterAcLength;
            lastLength = M.InterAcLastLength;
        }
        int lastI = start, max = 0;
        uint threshold1 = (uint)((1 << QmatShift) - bias - 1), threshold2 = threshold1 << 1;
        for (int i = 63; i >= start; i--)
        {
            int j = scan[i];
            if ((ulong)((long)block[j] * qmat[j] + threshold1) > threshold2)
            {
                last = i;
                break;
            }
        }
        Span<int> coeff0 = stackalloc int[64], coeff1 = stackalloc int[64], coeffCount = stackalloc int[64];
        Span<int> runTab = stackalloc int[65], levelTab = stackalloc int[65], scoreTab = stackalloc int[65], survivor = stackalloc int[65];
        for (int i = start; i <= last; i++)
        {
            int j = scan[i];
            long level = (long)block[j] * qmat[j];
            if ((ulong)(level + threshold1) > threshold2)
            {
                if (level > 0)
                {
                    level = (bias + level) >> QmatShift;
                    coeff0[i] = (int)level;
                    coeff1[i] = (int)level - 1;
                }
                else
                {
                    level = (bias - level) >> QmatShift;
                    coeff0[i] = (int)-level;
                    coeff1[i] = (int)-level + 1;
                }
                coeffCount[i] = (int)Math.Min(level, 2);
                max |= (int)level;
            }
            else
            {
                coeff0[i] = (int)(level >> 31) | 1;
                coeffCount[i] = 1;
            }
        }
        overflow = M.MaxQCoeff < max;
        if (last < start)
        {
            block[start..].Clear();
            return last;
        }
        scoreTab[start] = 0;
        survivor[0] = start;
        int survivors = 1, lastRun = 0, lastLevel = 0, lastScore = 0;
        for (int i = start; i <= last; i++)
        {
            int dct = Math.Abs((int)block[scan[i]]), bestScore = 256 * 256 * 256 * 120;
            if (M.DctAlgo == 1) dct = dct * AanTables.InvScales[scan[i]] >> 12;
            int zero = dct * dct;
            for (int k = 0; k < coeffCount[i]; k++)
            {
                int level = k == 0 ? coeff0[i] : coeff1[i], a = Math.Abs(level), unquant;
                if (h26x) unquant = a * qmul + qadd;
                else
                {
                    int m = matrix[perm[scan[i]]];
                    if (M.Format == OutFormat.Mjpeg) unquant = a * m * 8;
                    else
                    {
                        unquant = intra ? a * mpeg2Q * m >> 4 : ((a << 1) + 1) * mpeg2Q * m >> 5;
                        unquant = ((unquant - 1) | 1) << 3;
                    }
                }
                int distortion = (unquant - dct) * (unquant - dct) - zero;
                level += 64;
                if ((level & ~127) == 0)
                {
                    for (int j = survivors - 1; j >= 0; j--)
                    {
                        int run = i - survivor[j], score = distortion + length[UniIndex(run, level)] * lambda + scoreTab[i - run];
                        if (score < bestScore)
                        {
                            bestScore = score;
                            runTab[i + 1] = run;
                            levelTab[i + 1] = level - 64;
                        }
                    }
                    if (h26x)
                        for (int j = survivors - 1; j >= 0; j--)
                        {
                            int run = i - survivor[j], score = distortion + lastLength[UniIndex(run, level)] * lambda + scoreTab[i - run];
                            if (score < lastScore) (lastScore, lastRun, lastLevel, lastI) = (score, run, level - 64, i + 1);
                        }
                }
                else
                {
                    distortion += escLength * lambda;
                    for (int j = survivors - 1; j >= 0; j--)
                    {
                        int run = i - survivor[j], score = distortion + scoreTab[i - run];
                        if (score < bestScore)
                        {
                            bestScore = score;
                            runTab[i + 1] = run;
                            levelTab[i + 1] = level - 64;
                        }
                    }
                    if (h26x)
                        for (int j = survivors - 1; j >= 0; j--)
                        {
                            int run = i - survivor[j], score = distortion + scoreTab[i - run];
                            if (score < lastScore) (lastScore, lastRun, lastLevel, lastI) = (score, run, level - 64, i + 1);
                        }
                }
            }
            scoreTab[i + 1] = bestScore;
            int limit = last <= 27 ? bestScore : bestScore + lambda;
            while (survivors != 0 && scoreTab[survivor[survivors - 1]] > limit) survivors--;
            survivor[survivors++] = i + 1;
        }
        if (!h26x)
        {
            lastScore = 256 * 256 * 256 * 120;
            for (int i = survivor[0]; i <= last + 1; i++)
            {
                int score = scoreTab[i];
                if (i != 0) score += lambda * 2;
                if (score < lastScore) (lastScore, lastI, lastLevel, lastRun) = (score, i, levelTab[i], runTab[i]);
            }
        }
        CodedScore[n] = lastScore;
        int dc = Math.Abs((int)block[0]);
        last = lastI - 1;
        block[start..].Clear();
        if (last < start) return last;
        if (last == 0 && start == 0)
        {
            int bestLevel = 0, bestScore = dc * dc;
            for (int i = 0; i < coeffCount[0]; i++)
            {
                int level = i == 0 ? coeff0[0] : coeff1[0], a = Math.Abs(level), unquant;
                if (h26x) unquant = (a * qmul + qadd) >> 3;
                else
                {
                    unquant = ((a << 1) + 1) * mpeg2Q * matrix[0] >> 5;
                    unquant = (unquant - 1) | 1;
                }
                unquant = (unquant + 4) >> 3 << 6;
                int distortion = (unquant - dc) * (unquant - dc);
                level += 64;
                int score = distortion + ((level & ~127) == 0 ? lastLength[UniIndex(0, level)] : escLength) * lambda;
                if (score < bestScore) (bestScore, bestLevel) = (score, level - 64);
            }
            block[0] = (short)bestLevel;
            CodedScore[n] = bestScore - dc * dc;
            return bestLevel == 0 ? -1 : last;
        }
        block[permScan[last]] = (short)lastLevel;
        for (int i = lastI - (lastRun + 1); i > start; i -= runTab[i] + 1) block[permScan[i - 1]] = (short)levelTab[i];
        return last;
    }

    // ---------------------------------------------------------------- noise shaping

    private int Try8x8Basis(ReadOnlySpan<short> rem, ReadOnlySpan<short> weight, ReadOnlySpan<short> basis, int scale)
    {
        if (!M.BitExact && Ssse3.IsSupported)
        {
            var s = Vector128.Create((short)(scale << 5));
            var sum = Vector128<int>.Zero;
            for (int i = 0; i < 64; i += 8)
            {
                var v = Ssse3.MultiplyHighRoundScale(Vector128.Create(basis.Slice(i, 8)), s) + Vector128.Create(rem.Slice(i, 8));
                v = (v >> 6) * Vector128.Create(weight.Slice(i, 8));
                sum += Sse2.MultiplyAddAdjacent(v, v) >> 4;
            }
            return Vector128.Sum(sum) >> 2;
        }
        uint total = 0;
        for (int i = 0; i < 64; i++)
        {
            int b = (rem[i] + ((basis[i] * scale + 512) >> 10)) >> 6;
            total += (uint)(weight[i] * b * (weight[i] * b) >> 4);
        }
        return (int)(total >> 2);
    }

    private static void Add8x8Basis(Span<short> rem, ReadOnlySpan<short> basis, int scale)
    {
        for (int i = 0; i < 64; i++) rem[i] += (short)((basis[i] * scale + 512) >> 10);
    }

    /// <summary>dct_quantize_refine.</summary>
    private int QuantizeRefine(Span<short> block, Span<short> weight, ReadOnlySpan<short> orig, int n, int qscale)
    {
        Span<short> rem = stackalloc short[64], d1 = stackalloc short[64];
        Span<int> runTab = stackalloc int[65];
        runTab.Clear();
        short[] basis = M.Basis ??= BuildBasis(M.Perm);
        int shaping = M.Opt.NoiseShaping, qmul = qscale * 2, qadd = (qscale - 1) | 1, q = 1, dc, start;
        ReadOnlySpan<byte> scan, permScan, length, lastLength;
        if (MbIntra)
        {
            scan = M.IntraScan.Table;
            permScan = M.IntraScan.Perm;
            q = IntraDcScale(n);
            if (M.H263Aic) qadd = 0;
            q <<= 3;
            dc = block[0] * q;
            start = 1;
            bool chroma = n > 3 && M.IntraChromaAcLength != null;
            length = chroma ? M.IntraChromaAcLength : M.IntraAcLength;
            lastLength = chroma ? M.IntraChromaAcLastLength : M.IntraAcLastLength;
        }
        else
        {
            scan = M.InterScan.Table;
            permScan = M.InterScan.Perm;
            dc = 0;
            start = 0;
            length = M.InterAcLength;
            lastLength = M.InterAcLastLength;
        }
        int last = BlockLastIndex[n], sum = 0;
        dc += 1 << 5;
        for (int i = 0; i < 64; i++) rem[i] = (short)(dc - (orig[i] << 6));
        for (int i = 0; i < 64; i++)
        {
            int w = Math.Abs((int)weight[i]) + 144;
            w = 15 + (48 * 144 + w / 2) / w;
            weight[i] = (short)w;
            sum += w * w;
        }
        int lambda = (int)((ulong)sum * Lambda2 >> 19), run = 0, rle = 0;
        for (int i = start; i <= last; i++)
        {
            int j = permScan[i], level = block[j];
            if (level != 0)
            {
                runTab[rle++] = run;
                run = 0;
                Add8x8Basis(rem, basis.AsSpan(j * 64, 64), level < 0 ? qmul * level - qadd : qmul * level + qadd);
            }
            else run++;
        }
        for (;;)
        {
            int bestScore = Try8x8Basis(rem, weight, basis.AsSpan(0, 64), 0), bestCoeff = 0, bestChange = 0, bestUnquant = 0;
            bool gradient = last > 2 || shaping >= 3;
            if (gradient)
            {
                for (int i = 0; i < 64; i++) d1[i] = (short)((rem[i] * weight[i] * weight[i] + (1 << 17)) >> 18);
                Fdct(d1);
            }
            if (start != 0)
            {
                int level = block[0], old = q * level;
                for (int change = -1; change <= 1; change += 2)
                {
                    int nc = q * (level + change);
                    if (nc >= 2048 || nc < 0) continue;
                    int score = Try8x8Basis(rem, weight, basis.AsSpan(0, 64), nc - old);
                    if (score < bestScore) (bestScore, bestCoeff, bestChange, bestUnquant) = (score, 0, change, nc - old);
                }
            }
            run = rle = 0;
            int run2 = runTab[rle++], prevLevel = 0, prevRun = 0;
            for (int i = start; i < 64; i++)
            {
                int j = permScan[i], level = block[j], old;
                if (shaping < 3 && i > last + 1) break;
                if (level != 0)
                {
                    old = level < 0 ? qmul * level - qadd : qmul * level + qadd;
                    run2 = runTab[rle++];
                }
                else
                {
                    old = 0;
                    run2--;
                }
                for (int change = -1; change <= 1; change += 2)
                {
                    int nl = level + change, score = 0, nc;
                    if (shaping < 2 && Math.Abs(nl) > Math.Abs(level)) continue;
                    if (nl != 0)
                    {
                        nc = nl < 0 ? qmul * nl - qadd : qmul * nl + qadd;
                        if (nc >= 2048 || nc <= -2048) continue;
                        if (level != 0)
                        {
                            if (level < 63 && level > -63)
                            {
                                var t = i < last ? length : lastLength;
                                score += t[UniIndex(run, nl + 64)] - t[UniIndex(run, level + 64)];
                            }
                        }
                        else
                        {
                            if (gradient)
                            {
                                int g = d1[scan[i]];
                                if (g != 0 && (g ^ nl) >= 0) continue;
                            }
                            if (i < last)
                            {
                                int ni = i + run2 + 1, next = block[permScan[ni]] + 64;
                                if ((next & ~127) != 0) next = 0;
                                var t = ni < last ? length : lastLength;
                                score += length[UniIndex(run, 65)] + t[UniIndex(run2, next)] - t[UniIndex(run + run2 + 1, next)];
                            }
                            else
                            {
                                score += lastLength[UniIndex(run, 65)];
                                if (prevLevel != 0) score += length[UniIndex(prevRun, prevLevel)] - lastLength[UniIndex(prevRun, prevLevel)];
                            }
                        }
                    }
                    else
                    {
                        nc = 0;
                        if (i < last)
                        {
                            int ni = i + run2 + 1, next = block[permScan[ni]] + 64;
                            if ((next & ~127) != 0) next = 0;
                            var t = ni < last ? length : lastLength;
                            score += t[UniIndex(run + run2 + 1, next)] - t[UniIndex(run2, next)] - length[UniIndex(run, 65)];
                        }
                        else
                        {
                            score -= lastLength[UniIndex(run, 65)];
                            if (prevLevel != 0) score += lastLength[UniIndex(prevRun, prevLevel)] - length[UniIndex(prevRun, prevLevel)];
                        }
                    }
                    score = score * lambda + Try8x8Basis(rem, weight, basis.AsSpan(j * 64, 64), nc - old);
                    if (score < bestScore) (bestScore, bestCoeff, bestChange, bestUnquant) = (score, i, change, nc - old);
                }
                if (level != 0)
                {
                    prevLevel = level + 64;
                    if ((prevLevel & ~127) != 0) prevLevel = 0;
                    prevRun = run;
                    run = 0;
                }
                else run++;
            }
            if (bestChange == 0) return last;
            int bj = permScan[bestCoeff];
            block[bj] += (short)bestChange;
            if (bestCoeff > last) last = bestCoeff;
            else while (last >= start && block[permScan[last]] == 0) last--;
            run = rle = 0;
            for (int i = start; i <= last; i++)
            {
                if (block[permScan[i]] != 0)
                {
                    runTab[rle++] = run;
                    run = 0;
                }
                else run++;
            }
            Add8x8Basis(rem, basis.AsSpan(bj * 64, 64), bestUnquant);
        }
    }

    private static short[] BuildBasis(byte[] perm)
    {
        var r = new short[64 * 64];
        for (int i = 0; i < 8; i++)
            for (int j = 0; j < 8; j++)
                for (int y = 0; y < 8; y++)
                    for (int x = 0; x < 8; x++)
                    {
                        double s = 0.25 * (1 << 16);
                        if (i == 0) s *= Math.Sqrt(0.5);
                        if (j == 0) s *= Math.Sqrt(0.5);
                        r[perm[8 * i + j] * 64 + 8 * x + y] = (short)(int)Math.Round((double)(float)(s * Math.Cos(Math.PI / 8.0 * i * (x + 0.5)) * Math.Cos(Math.PI / 8.0 * j * (y + 0.5))), MidpointRounding.ToEven);
                    }
        return r;
    }

    // ---------------------------------------------------------------- inverse

    private void UnquantIntra(Span<short> block, int n, int qscale)
    {
        block = block[..64];
        int lastIndex = BlockLastIndex[n], end = lastIndex >= 0 ? M.IntraScan.RasterEnd[lastIndex] : 0;
        int dcScale = n < 4 ? YDcScale : CDcScale;
        short dc = (short)(block[0] * dcScale);
        switch (M.UnquantType)
        {
            case UnquantKind.H263:
                if (M.H263Aic) dc = block[0];
                UnquantH263(block, AcPred ? 63 : end, qscale * 2, M.H263Aic ? 0 : (qscale - 1) | 1);
                break;
            case UnquantKind.Mpeg1:
                UnquantMpeg1(block, end, M.IntraMatrix, qscale, false);
                break;
            case UnquantKind.Mjpeg:
                dc += (short)(1024 % dcScale);
                var m = n < 4 ? M.IntraMatrix : M.ChromaIntraMatrix;
                for (int i = 0; i <= end; i++) block[i] = (short)(block[i] * m[i]);
                break;
            default:
                int q = M.QScaleType ? MpegVideo.Mpeg12Data.NonLinearQscale[qscale] : qscale << 1;
                if (!M.BitExact) UnquantMpeg2Intra(block, end, M.IntraMatrix, q);
                else
                {
                    int sum = dc - 1;
                    for (int i = 1; i <= end; i++)
                    {
                        int v = block[i];
                        if (v == 0) continue;
                        v = v < 0 ? -(-v * q * M.IntraMatrix[i] >> 4) : v * q * M.IntraMatrix[i] >> 4;
                        block[i] = (short)v;
                        sum += v;
                    }
                    if (end == 0) block[0] = dc;
                    block[63] ^= (short)(sum & 1);
                }
                break;
        }
        block[0] = dc;
    }

    private void UnquantInter(Span<short> block, int n, int qscale)
    {
        block = block[..64];
        switch (M.UnquantType)
        {
            case UnquantKind.H263: UnquantH263(block, M.InterScan.RasterEnd[BlockLastIndex[n]], qscale * 2, (qscale - 1) | 1); break;
            case UnquantKind.Mpeg1: UnquantMpeg1(block, M.IntraScan.RasterEnd[BlockLastIndex[n]], M.InterMatrix, qscale, true); break;
            default:
                UnquantMpeg2Inter(block, M.IntraScan.RasterEnd[BlockLastIndex[n]], M.InterMatrix, M.QScaleType ? MpegVideo.Mpeg12Data.NonLinearQscale[qscale] : qscale << 1);
                break;
        }
    }

    private static void UnquantH263(Span<short> block, int last, int qmul, int qadd)
    {
        var mul = Vector256.Create((short)qmul);
        var add = Vector256.Create((short)qadd);
        for (int i = 0; i <= last; i += 16)
        {
            var s = block.Slice(i, 16);
            var v = Vector256.Create((ReadOnlySpan<short>)s);
            var neg = Vector256.LessThan(v, Vector256<short>.Zero);
            var sign = ((add ^ neg) - neg) & ~Vector256.Equals(v, Vector256<short>.Zero);
            (v * mul + sign).CopyTo(s);
        }
    }

    private static void UnquantMpeg1(Span<short> block, int last, ushort[] matrix, int qscale, bool inter)
    {
        var qv = Vector256.Create((short)qscale);
        var one = Vector256<short>.One;
        for (int i = 0; i <= last; i += 16)
        {
            var s = block.Slice(i, 16);
            var v = Vector256.Create((ReadOnlySpan<short>)s);
            var m = Vector256.Create(matrix.AsSpan(i, 16)).AsInt16() * qv;
            var neg = Vector256.LessThan(v, Vector256<short>.Zero);
            var a = (v ^ neg) - neg;
            a = inter ? (a + a + one) * m >> 4 : a * m >> 3;
            a = (a - one) | one;
            (((a ^ neg) - neg) & ~Vector256.Equals(v, Vector256<short>.Zero)).CopyTo(s);
        }
    }

    private static void UnquantMpeg2Intra(Span<short> block, int last, ushort[] matrix, int q)
    {
        var qv = Vector256.Create((ushort)q);
        for (int i = 0; i <= last; i += 16)
        {
            var s = block.Slice(i, 16);
            var v = Vector256.Create((ReadOnlySpan<short>)s);
            var m = Vector256.Create(matrix.AsSpan(i, 16)) * qv;
            var neg = Vector256.LessThan(v, Vector256<short>.Zero);
            ((v * m.AsInt16() + (neg.AsUInt16() >> 12).AsInt16()) >> 4).CopyTo(s);
        }
    }

    private static void UnquantMpeg2Inter(Span<short> block, int last, ushort[] matrix, int q)
    {
        var qv = Vector256.Create((ushort)q);
        var odd = Vector256<ushort>.Zero;
        for (int i = 0; i <= last; i += 16)
        {
            var s = block.Slice(i, 16);
            var v = Vector256.Create((ReadOnlySpan<short>)s);
            var m = Vector256.Create(matrix.AsSpan(i, 16)) * qv;
            var neg = Vector256.LessThan(v, Vector256<short>.Zero);
            var a = ((v ^ neg) - neg).AsUInt16();
            a = ((a + a) * m + m) >> 5;
            v = ((a.AsInt16() ^ neg) - neg) & ~Vector256.Equals(v, Vector256<short>.Zero);
            odd ^= v.AsUInt16();
            v.CopyTo(s);
        }
        var x = odd.GetLower() ^ odd.GetUpper();
        ulong y = x.AsUInt64().ToScalar() ^ x.AsUInt64().GetElement(1);
        y ^= y >> 32;
        y ^= y >> 16;
        block[63] ^= (short)(~y & 1);
    }

    /// <summary>Wmv2Dsp takes column-major blocks. The encoder uses C's row order because partial dequantisation depends on it.</summary>
    private static Span<short> Transposed(Span<short> block)
    {
        block = block[..64];
        for (int y = 0; y < 8; y++)
            for (int x = y + 1; x < 8; x++) (block[8 * y + x], block[8 * x + y]) = (block[8 * x + y], block[8 * y + x]);
        return block;
    }

    private void IdctPut(Span<short> block, Span<byte> dst, int stride)
    {
        switch (M.IdctAlgo)
        {
            case IdctKind.Simple: SimpleIdct.PutTransposed(block, dst, stride); break;
            case IdctKind.Xvid: XvidIdct.Put(block, dst, stride); break;
            case IdctKind.Wmv2: Wmv2Dsp.Put(Transposed(block), dst, stride); break;
            case IdctKind.Faan: FaanIdct.Put(block, dst, stride); break;
            default: JRevDct.Put(block, dst, stride); break;
        }
    }

    private void IdctAdd(Span<short> block, Span<byte> dst, int stride)
    {
        switch (M.IdctAlgo)
        {
            case IdctKind.Simple: SimpleIdct.AddTransposed(block, dst, stride); break;
            case IdctKind.Xvid: XvidIdct.Add(block, dst, stride); break;
            case IdctKind.Wmv2: Wmv2Dsp.Add(Transposed(block), dst, stride); break;
            case IdctKind.Faan: FaanIdct.Add(block, dst, stride); break;
            default: JRevDct.Add(block, dst, stride); break;
        }
    }

    // ---------------------------------------------------------------- comparison functions

    /// <summary>A comparison function of me_cmp.c; size 0 is 16 and size 1 is 8 pixels wide.</summary>
    public int Compare(int type, int size, byte[] a, int ao, byte[] b, int bo, int stride, int h)
    {
        int w = size == 0 ? 16 : 8;
        switch (type)
        {
            case Cmp.Sad: return size == 0 ? MpegEncode.MeCmp.Sad16(a, ao, b, bo, stride, h) : MpegEncode.MeCmp.Sad8(a, ao, b, bo, stride, h);
            case Cmp.Sse: return size == 0 ? MpegEncode.MeCmp.Sse16(a, ao, b, bo, stride, h) : MpegEncode.MeCmp.Sse8(a, ao, b, bo, stride, h);
            case Cmp.Zero: return 0;
            case Cmp.Vsad: return MpegEncode.MeCmp.Vsad(w, a, ao, b, bo, stride, h, !M.BitExact);
            case Cmp.Vsse: return MpegEncode.MeCmp.Vsse(w, a, ao, b, bo, stride, h);
            case Cmp.Nsse: return MpegEncode.MeCmp.Nsse(w, a, ao, b, bo, stride, h, M.Opt.NsseWeight);
            case Cmp.MedianSad: return MpegEncode.MeCmp.MedianSad(w, a, ao, b, bo, stride, h);
            case Cmp.W53: return Wavelet(a, ao, b, bo, stride, w, h, true);
            case Cmp.W97: return Wavelet(a, ao, b, bo, stride, w, h, false);
        }
        if (size != 0) return Block8(type, a, ao, b, bo, stride);
        int s = Block8(type, a, ao, b, bo, stride) + Block8(type, a, ao + 8, b, bo + 8, stride);
        if (h == 16)
        {
            int o = 8 * stride;
            s += Block8(type, a, ao + o, b, bo + o, stride) + Block8(type, a, ao + o + 8, b, bo + o + 8, stride);
        }
        return s;
    }

    /// <summary>ildct_cmp[1], the intra variants (index 4) of the functions that have them.</summary>
    public int CompareIntra(int type, byte[] a, int ao, int stride, int h) => type switch
    {
        Cmp.Vsad => MpegEncode.MeCmp.VsadIntra(16, a, ao, stride, h),
        Cmp.Vsse => MpegEncode.MeCmp.VsseIntra(16, a, ao, stride, h),
        Cmp.Zero => 0,
        _ => MpegEncode.MeCmp.SatdIntra8(a, ao, stride) + MpegEncode.MeCmp.SatdIntra8(a, ao + 8, stride)
            + (h == 16 ? MpegEncode.MeCmp.SatdIntra8(a, ao + 8 * stride, stride) + MpegEncode.MeCmp.SatdIntra8(a, ao + 8 * stride + 8, stride) : 0),
    };

    private int Block8(int type, byte[] a, int ao, byte[] b, int bo, int stride)
    {
        if (type == Cmp.Satd) return MpegEncode.MeCmp.Satd8(a, ao, b, bo, stride);
        Span<short> t = stackalloc short[64];
        MpegEncode.MeCmp.DiffPixels(t, a, ao, b, bo, stride);
        switch (type)
        {
            case Cmp.Dct:
                Fdct(t);
                return MpegEncode.MeCmp.SumAbsDctElem(t);
            case Cmp.DctMax:
                Fdct(t);
                int max = 0;
                foreach (short v in t) max = Math.Max(max, Math.Abs((int)v));
                return max;
            case Cmp.Dct264: return MpegEncode.MeCmp.Dct264Sad8(t);
            case Cmp.Psnr:
            {
                Span<short> bak = stackalloc short[64];
                t.CopyTo(bak);
                MbIntra = false;
                BlockLastIndex[0] = DctQuantize(t, 0, QScale, out _);
                if (BlockLastIndex[0] >= 0) UnquantInter(t, 0, QScale);
                else if (M.UnquantType == UnquantKind.Mpeg2) t[63] ^= 1; // mismatch control of an empty block
                SimpleIdct.Transform(t);
                int sum = 0;
                for (int i = 0; i < 64; i++) sum += (t[i] - bak[i]) * (t[i] - bak[i]);
                return sum;
            }
            case Cmp.Bit:
            {
                int last = BlockLastIndex[0] = DctQuantize(t, 0, QScale, out _);
                return CoefficientBits(t, last);
            }
            default: // rd
            {
                int last = BlockLastIndex[0] = DctQuantize(t, 0, QScale, out _), bits = CoefficientBits(t, last);
                byte[] tmp = _rdTmp;
                for (int y = 0; y < 8; y++)
                {
                    a.AsSpan(ao + y * stride, 8).CopyTo(tmp.AsSpan(y * 8));
                    b.AsSpan(bo + y * stride, 8).CopyTo(tmp.AsSpan(64 + y * 8));
                }
                if (last >= 0)
                {
                    if (MbIntra) UnquantIntra(t, 0, QScale);
                    else UnquantInter(t, 0, QScale);
                }
                IdctAdd(t, tmp.AsSpan(64), 8);
                return MpegEncode.MeCmp.Sse8(tmp, 64, tmp, 0, 8, 8) + ((bits * QScale * QScale * 109 + 64) >> 7);
            }
        }
    }

    private byte[] _rdTmp = new byte[128];

    private int CoefficientBits(ReadOnlySpan<short> t, int last)
    {
        ReadOnlySpan<byte> scan = M.IntraScan.Perm, length = MbIntra ? M.IntraAcLength : M.InterAcLength, lastLength = MbIntra ? M.IntraAcLastLength : M.InterAcLastLength;
        int start = MbIntra ? 1 : 0, bits = MbIntra && M.LumaDcLength != null ? M.LumaDcLength[t[0] + 256] : 0, esc = M.AcEscLength;
        if (last < start) return bits;
        int run = 0, level;
        for (int i = start; i < last; i++)
        {
            level = t[scan[i]];
            if (level != 0)
            {
                level += 64;
                bits += (level & ~127) == 0 ? length[UniIndex(run, level)] : esc;
                run = 0;
            }
            else run++;
        }
        level = t[scan[last]] + 64;
        return bits + ((level & ~127) == 0 ? lastLength[UniIndex(run, level)] : esc);
    }

    private static ReadOnlySpan<short> WaveletScale => [
        268, 239, 239, 213, 0, 224, 224, 152, 0, 135, 135, 110, 0, 0, 0, 0, 344, 310, 310, 280, 0, 320, 320, 228, 0, 175, 175, 136, 0, 129, 129, 102,
        275, 245, 245, 218, 0, 230, 230, 156, 0, 138, 138, 113, 0, 0, 0, 0, 352, 317, 317, 286, 0, 328, 328, 233, 0, 180, 180, 140, 0, 132, 132, 105];

    /// <summary>w_c of snow_dwt.c.</summary>
    internal static int Wavelet(byte[] a, int ao, byte[] b, int bo, int stride, int w, int h, bool w53)
    {
        Span<int> tmp = stackalloc int[32 * 32], tmp2 = stackalloc int[32 + SnowDwt.TempPadding];
        int dec = w == 8 ? 3 : 4, type = w53 ? 1 : 0, s = 0;
        for (int i = 0; i < h; i++)
        {
            ReadOnlySpan<byte> ra = a.AsSpan(ao + i * stride, w), rb = b.AsSpan(bo + i * stride, w);
            for (int j = 0; j < w; j += 8)
            {
                var d = Vector128.WidenLower(Vector64.Create(ra.Slice(j, 8)).ToVector128()).AsInt16() - Vector128.WidenLower(Vector64.Create(rb.Slice(j, 8)).ToVector128()).AsInt16();
                (Vector256.WidenLower(d.ToVector256()) << 4).CopyTo(tmp.Slice(32 * i + j, 8));
            }
        }
        SnowDwt.Spatial(tmp, tmp2, w, h, 32, type, dec);
        var scale = WaveletScale.Slice(type * 32 + (dec - 3) * 16, 16);
        var sum = Vector256<int>.Zero;
        for (int level = 0; level < dec; level++)
            for (int ori = level != 0 ? 1 : 0; ori < 4; ori++)
            {
                int size = w >> (dec - level), st = 32 << (dec - level), o = ((ori & 1) != 0 ? size : 0) + ((ori & 2) != 0 ? st >> 1 : 0), k = scale[level * 4 + ori];
                for (int i = 0; i < size; i++)
                {
                    var r = tmp.Slice(o + i * st, size);
                    int j = 0;
                    for (; j <= size - 8; j += 8) sum += Vector256.Abs(Vector256.Create<int>(r.Slice(j, 8)) * k);
                    if (j <= size - 4)
                    {
                        sum += Vector256.Create(Vector128.Abs(Vector128.Create<int>(r.Slice(j, 4)) * k), Vector128<int>.Zero);
                        j += 4;
                    }
                    for (; j < size; j++) s += Math.Abs(r[j] * k);
                }
            }
        s += Vector256.Sum(sum);
        return s >> 9;
    }
}
