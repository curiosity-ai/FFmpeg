// Port of libavcodec/apv_dsp.c and x86/apv_dsp.asm (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Codec.Apv;

/// <summary>Dequantisation and inverse transform with the constants of one tile component.</summary>
internal sealed class ApvDsp
{
    private static ReadOnlySpan<byte> LevelScale => [40, 45, 51, 57, 64, 71];
    private static ReadOnlySpan<sbyte> Matrix =>
    [
        64, 64, 64, 64, 64, 64, 64, 64,
        89, 75, 50, 18, -18, -50, -75, -89,
        84, 35, -35, -84, -84, -35, 35, 84,
        75, -18, -89, -50, 50, 89, 18, -75,
        64, -64, -64, 64, 64, -64, -64, 64,
        50, -89, 18, 75, -75, -18, 89, -50,
        35, -84, 84, -35, -35, 84, -84, 35,
        18, -50, 75, -89, 89, -75, 50, -18,
    ];

    private readonly int[] _qmatrix = new int[64];
    private int _bitDepth, _qpShift;

    /// <param name="matrix">q_matrix of the component, [x * 8 + y].</param>
    public void Prepare(ReadOnlySpan<byte> matrix, int bitDepth, int qp)
    {
        int scale = LevelScale[qp % 6];
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < 8; x++) _qmatrix[y * 8 + x] = scale * matrix[x * 8 + y];
        (_bitDepth, _qpShift) = (bitDepth, qp / 6);
    }

    public void Transquant(Span<byte> dst, int stride, ReadOnlySpan<short> input)
    {
        if (Avx2.IsSupported) TransquantAvx2(dst, stride, input);
        else TransquantScalar(dst, stride, input);
    }

    internal void TransquantScalar(Span<byte> dst, int stride, ReadOnlySpan<short> input)
    {
        Span<int> scaled = stackalloc int[64], tmp = stackalloc int[64];
        int shift = _bitDepth - 2;
        for (int i = 0; i < 64; i++) scaled[i] = Math.Clamp(((input[i] * _qmatrix[i] << _qpShift) + (1 << shift - 1)) >> shift, -32768, 32767);
        for (int x = 0; x < 8; x++)
            for (int i = 0; i < 8; i++)
            {
                int sum = 0;
                for (int j = 0; j < 8; j++) sum += Matrix[j * 8 + i] * scaled[j * 8 + x];
                // The assembly of C saturates here, its C code does not: this only matters for streams an encoder cannot make
                tmp[i * 8 + x] = Math.Clamp((sum + 64) >> 7, -32768, 32767);
            }
        shift = 20 - _bitDepth;
        for (int y = 0; y < 8; y++)
            for (int i = 0; i < 8; i++)
            {
                int sum = 0;
                for (int j = 0; j < 8; j++) sum += Matrix[j * 8 + i] * tmp[y * 8 + j];
                int v = ((sum + (1 << shift - 1)) >> shift) + (1 << _bitDepth - 1);
                BinaryPrimitives.WriteUInt16LittleEndian(dst[(y * stride + 2 * i)..], (ushort)Math.Clamp(v, 0, (1 << _bitDepth) - 1));
            }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Mul(Vector256<short> v, short a, short b) =>
        Avx2.MultiplyAddAdjacent(v, Vector256.Create((ushort)a | b << 16).AsInt16());

    /// <summary>One pass of the transform on interleaved rows 0 4, 2 6, 1 5 and 3 7.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass(Vector256<short> v04, Vector256<short> v26, Vector256<short> v15, Vector256<short> v37, Vector256<int> round,
        out Vector256<int> r0, out Vector256<int> r1, out Vector256<int> r2, out Vector256<int> r3,
        out Vector256<int> r4, out Vector256<int> r5, out Vector256<int> r6, out Vector256<int> r7)
    {
        Vector256<int> a = Mul(v04, 64, 64) + round, b = Mul(v04, 64, -64) + round, c = Mul(v26, 84, 35), d = Mul(v26, 35, -84);
        Vector256<int> e0 = a + c, e1 = b + d, e2 = b - d, e3 = a - c;
        var o0 = Mul(v15, 89, 50) + Mul(v37, 75, 18);
        var o1 = Mul(v15, 75, -89) + Mul(v37, -18, -50);
        var o2 = Mul(v15, 50, 18) + Mul(v37, -89, 75);
        var o3 = Mul(v15, 18, 75) + Mul(v37, -50, -89);
        (r0, r1, r2, r3) = (e0 + o0, e1 + o1, e2 + o2, e3 + o3);
        (r4, r5, r6, r7) = (e3 - o3, e2 - o2, e1 - o1, e0 - o0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector256<short> Load(ReadOnlySpan<short> input, int row, Vector256<int> round, Vector128<int> shift, Vector128<int> qpShift)
    {
        var v = Avx2.ConvertToVector256Int32(Vector128.Create(input.Slice(row * 8, 8)));
        v = Avx2.MultiplyAddAdjacent(v.AsInt16(), Vector256.Create(new ReadOnlySpan<int>(_qmatrix, row * 8, 8)).AsInt16());
        v = Avx2.ShiftRightArithmetic(Avx2.ShiftLeftLogical(v, qpShift) + round, shift);
        return Avx2.PackSignedSaturate(v, v);
    }

    private void TransquantAvx2(Span<byte> dst, int stride, ReadOnlySpan<short> input)
    {
        int shift = _bitDepth - 2;
        Vector128<int> sh = Vector128.CreateScalar(shift), qp = Vector128.CreateScalar(_qpShift);
        var round = Vector256.Create(1 << shift - 1);
        // rows as words 0 1 2 3 0 1 2 3 4 5 6 7 4 5 6 7
        var v04 = Avx2.UnpackLow(Load(input, 0, round, sh, qp), Load(input, 4, round, sh, qp));
        var v26 = Avx2.UnpackLow(Load(input, 2, round, sh, qp), Load(input, 6, round, sh, qp));
        var v15 = Avx2.UnpackLow(Load(input, 1, round, sh, qp), Load(input, 5, round, sh, qp));
        var v37 = Avx2.UnpackLow(Load(input, 3, round, sh, qp), Load(input, 7, round, sh, qp));
        Pass(v04, v26, v15, v37, Vector256.Create(64), out var r0, out var r1, out var r2, out var r3, out var r4, out var r5, out var r6, out var r7);

        // transpose to the paired columns
        Vector256<short> p0 = Avx2.PackSignedSaturate(r0 >> 7, r1 >> 7), p1 = Avx2.PackSignedSaturate(r2 >> 7, r3 >> 7);
        Vector256<short> p2 = Avx2.PackSignedSaturate(r4 >> 7, r5 >> 7), p3 = Avx2.PackSignedSaturate(r6 >> 7, r7 >> 7);
        Vector256<int> q4 = Avx2.Permute2x128(p0, p2, 0x20).AsInt32(), q5 = Avx2.Permute2x128(p1, p3, 0x20).AsInt32();
        Vector256<int> q6 = Avx2.Permute2x128(p0, p2, 0x31).AsInt32(), q7 = Avx2.Permute2x128(p1, p3, 0x31).AsInt32();
        var s8 = Avx2.Blend(q4.AsInt16(), (q6 << 16).AsInt16(), 0xaa).AsSingle();
        var s9 = Avx2.Blend(q5.AsInt16(), (q7 << 16).AsInt16(), 0xaa).AsSingle();
        var s10 = Avx2.Blend((q4 >>> 16).AsInt16(), q6.AsInt16(), 0xaa).AsSingle();
        var s11 = Avx2.Blend((q5 >>> 16).AsInt16(), q7.AsInt16(), 0xaa).AsSingle();
        Pass(Avx.Shuffle(s8, s9, 0x88).AsInt16(), Avx.Shuffle(s8, s9, 0xdd).AsInt16(), Avx.Shuffle(s10, s11, 0x88).AsInt16(), Avx.Shuffle(s10, s11, 0xdd).AsInt16(),
            Vector256.Create((1 << 19 - _bitDepth) + (1 << 19)), out r0, out r1, out r2, out r3, out r4, out r5, out r6, out r7);

        // the shift is split around the saturation, which then clips to the sample range
        var os = Vector128.CreateScalar((ushort)(16 - _bitDepth));
        Vector256<ushort> w3 = Avx2.ShiftRightLogical(Avx2.PackUnsignedSaturate(r0 >> 4, r4 >> 4), os), w4 = Avx2.ShiftRightLogical(Avx2.PackUnsignedSaturate(r1 >> 4, r5 >> 4), os);
        Vector256<ushort> w5 = Avx2.ShiftRightLogical(Avx2.PackUnsignedSaturate(r2 >> 4, r6 >> 4), os), w6 = Avx2.ShiftRightLogical(Avx2.PackUnsignedSaturate(r3 >> 4, r7 >> 4), os);
        Vector256<uint> t7 = Avx2.UnpackLow(w3, w4).AsUInt32(), t8 = Avx2.UnpackHigh(w3, w4).AsUInt32(), t9 = Avx2.UnpackLow(w5, w6).AsUInt32(), t10 = Avx2.UnpackHigh(w5, w6).AsUInt32();
        Vector256<ulong> u11 = Avx2.UnpackLow(t7, t9).AsUInt64(), u12 = Avx2.UnpackHigh(t7, t9).AsUInt64(), u13 = Avx2.UnpackLow(t8, t10).AsUInt64(), u14 = Avx2.UnpackHigh(t8, t10).AsUInt64();
        var m0 = Avx2.UnpackLow(u11, u13).AsByte();
        var m1 = Avx2.UnpackHigh(u11, u13).AsByte();
        var m2 = Avx2.UnpackLow(u12, u14).AsByte();
        var m3 = Avx2.UnpackHigh(u12, u14).AsByte();
        m0.GetLower().CopyTo(dst);
        m1.GetLower().CopyTo(dst[stride..]);
        m2.GetLower().CopyTo(dst[(2 * stride)..]);
        m3.GetLower().CopyTo(dst[(3 * stride)..]);
        m0.GetUpper().CopyTo(dst[(4 * stride)..]);
        m1.GetUpper().CopyTo(dst[(5 * stride)..]);
        m2.GetUpper().CopyTo(dst[(6 * stride)..]);
        m3.GetUpper().CopyTo(dst[(7 * stride)..]);
    }
}
