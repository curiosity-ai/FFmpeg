// Port of openh264 codec/encoder/core/src/get_intra_predictor.cpp and codec/common/src/intra_pred_common.cpp
// (BSD-2-Clause; Copyright (c) 2013, Cisco Systems). See licences/openh264.txt.
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.OpenH264;

/// <summary>Mode numbers. The DC variants for missing neighbours get numbers of their own.</summary>
internal static class Intra
{
    public const int V = 0, H = 1, Dc = 2, Ddl = 3, Ddr = 4, Vr = 5, Hd = 6, Vl = 7, Hu = 8, DcLeft = 9, DcTop = 10, Dc128 = 11;

    public const int V16 = 0, H16 = 1, Dc16 = 2, Plane16 = 3, DcLeft16 = 4, DcTop16 = 5, Dc128_16 = 6;

    public const int DcC = 0, HC = 1, VC = 2, PlaneC = 3, DcLeftC = 4, DcTopC = 5, Dc128C = 6;
}

/// <summary>
/// The pixels around a 4x4 block. All directional modes are two or three tap averages of neighbouring edge pixels,
/// so both averages are made once and every mode only picks from them.
/// </summary>
internal readonly struct Edge4
{
    /// <summary>L3 L3 L2 L1 L0 corner T0..T7 T7 T7.</summary>
    private readonly Vector128<byte> _edge, _average2, _average3;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Edge4(byte[] b, int o, int stride)
    {
        var top = Simd.Load8(b, o - stride).AsUInt64().ToScalar();
        ulong last = top >> 56;
        ulong low = (ulong)b[o + 3 * stride - 1] * 0x101 | (ulong)b[o + 2 * stride - 1] << 16 | (ulong)b[o + stride - 1] << 24
            | (ulong)b[o - 1] << 32 | (ulong)b[o - stride - 1] << 40 | top << 48;
        var e = Vector128.Create(low, top >> 16 | last << 48 | last << 56).AsByte();
        var next = Vector128.Shuffle(e, Vector128.Create((byte)1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 15));
        var previous = Vector128.Shuffle(e, Vector128.Create((byte)0, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14));
        _edge = e;
        _average2 = Simd.Average(e, next);
        var outer = Simd.Average(previous, next) - ((previous ^ next) & Vector128<byte>.One);
        _average3 = Simd.Average(outer, e);
    }

    /// <summary>The 4x4 prediction in raster order.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector128<byte> Predict(int mode)
    {
        const byte n = 255;
        switch (mode)
        {
            case Intra.V:
                return Vector128.Shuffle(_edge, Vector128.Create((byte)6, 7, 8, 9, 6, 7, 8, 9, 6, 7, 8, 9, 6, 7, 8, 9));
            case Intra.H:
                return Vector128.Shuffle(_edge, Vector128.Create((byte)4, 4, 4, 4, 3, 3, 3, 3, 2, 2, 2, 2, 1, 1, 1, 1));
            case Intra.Ddl:
                return Vector128.Shuffle(_average3, Vector128.Create((byte)7, 8, 9, 10, 8, 9, 10, 11, 9, 10, 11, 12, 10, 11, 12, 13));
            case Intra.Ddr:
                return Vector128.Shuffle(_average3, Vector128.Create((byte)5, 6, 7, 8, 4, 5, 6, 7, 3, 4, 5, 6, 2, 3, 4, 5));
            case Intra.Vr:
                return Vector128.Shuffle(_average2, Vector128.Create((byte)5, 6, 7, 8, n, n, n, n, n, 5, 6, 7, n, n, n, n))
                    | Vector128.Shuffle(_average3, Vector128.Create((byte)n, n, n, n, 5, 6, 7, 8, 4, n, n, n, 3, 5, 6, 7));
            case Intra.Hd:
                return Vector128.Shuffle(_average2, Vector128.Create((byte)4, n, n, n, 3, n, 4, n, 2, n, 3, n, 1, n, 2, n))
                    | Vector128.Shuffle(_average3, Vector128.Create((byte)n, 5, 6, 7, n, 4, n, 5, n, 3, n, 4, n, 2, n, 3));
            case Intra.Vl:
                return Vector128.Shuffle(_average2, Vector128.Create((byte)6, 7, 8, 9, n, n, n, n, 7, 8, 9, 10, n, n, n, n))
                    | Vector128.Shuffle(_average3, Vector128.Create((byte)n, n, n, n, 7, 8, 9, 10, n, n, n, n, 8, 9, 10, 11));
            case Intra.Hu:
                return Vector128.Shuffle(_average2, Vector128.Create((byte)3, n, 2, n, 2, n, 1, n, 1, n, 0, 0, 0, 0, 0, 0))
                    | Vector128.Shuffle(_average3, Vector128.Create((byte)n, 3, n, 2, n, 2, n, 1, n, 1, n, n, n, n, n, n));
            case Intra.Dc:
                return Vector128.Create((byte)((Left() + Top() + 4) >> 3));
            case Intra.DcLeft:
                return Vector128.Create((byte)((Left() + 2) >> 2));
            case Intra.DcTop:
                return Vector128.Create((byte)((Top() + 2) >> 2));
            default:
                return Vector128.Create((byte)0x80);
        }
    }

    private int Left() => _edge.GetElement(1) + _edge.GetElement(2) + _edge.GetElement(3) + _edge.GetElement(4);
    private int Top() => _edge.GetElement(6) + _edge.GetElement(7) + _edge.GetElement(8) + _edge.GetElement(9);
}

/// <summary>Prediction of whole luma and chroma blocks from the reconstructed picture.</summary>
internal static class IntraPrediction
{
    public static void Luma16(byte[] pred, int mode, byte[] b, int o, int stride)
    {
        switch (mode)
        {
            case Intra.V16:
                var top = Simd.Load16(b, o - stride);
                for (int y = 0; y < 256; y += 16) Simd.Store16(pred, y, top);
                break;
            case Intra.H16:
                for (int y = 0; y < 256; y += 16, o += stride) Simd.Store16(pred, y, Vector128.Create(b[o - 1]));
                break;
            case Intra.Dc16:
                pred.AsSpan(0, 256).Fill((byte)((SumTop(b, o, stride, 16) + SumLeft(b, o, stride, 16) + 16) >> 5));
                break;
            case Intra.DcLeft16:
                pred.AsSpan(0, 256).Fill((byte)((SumLeft(b, o, stride, 16) + 8) >> 4));
                break;
            case Intra.DcTop16:
                pred.AsSpan(0, 256).Fill((byte)((SumTop(b, o, stride, 16) + 8) >> 4));
                break;
            case Intra.Plane16:
                Plane16(pred, b, o, stride);
                break;
            default:
                pred.AsSpan(0, 256).Fill(0x80);
                break;
        }
    }

    private static int SumTop(byte[] b, int o, int stride, int n)
    {
        int sum = 0;
        foreach (byte v in b.AsSpan(o - stride, n)) sum += v;
        return sum;
    }

    private static int SumLeft(byte[] b, int o, int stride, int n)
    {
        int sum = 0;
        for (int i = 0, p = o - 1; i < n; i++, p += stride) sum += b[p];
        return sum;
    }

    /// <summary>SADs of the vertical, horizontal and DC predictions without making them.</summary>
    public static (int V, int H, int Dc) Compare16(ReadOnlySpan<byte> source, byte[] b, int o, int stride)
    {
        var top = Simd.Load16(b, o - stride);
        int sum = Pixels.Sum(Pixels.Psad(top, default)) + SumLeft(b, o, stride, 16);
        var dc = Vector256.Create((byte)((sum + 16) >> 5));
        var tops = Vector256.Create(top, top);
        Vector256<long> v = default, h = default, d = default;
        o--;
        for (; source.Length >= 32; source = source[32..], o += 2 * stride)
        {
            var s = Vector256.Create(source[..32]);
            v += Pixels.Psad(s, tops);
            h += Pixels.Psad(s, Vector256.Create(Vector128.Create(b[o]), Vector128.Create(b[o + stride])));
            d += Pixels.Psad(s, dc);
        }
        return (Pixels.Sum(v), Pixels.Sum(h), Pixels.Sum(d));
    }

    private static void Plane16(byte[] pred, byte[] b, int o, int stride)
    {
        int top = o - stride, left = o - 1;
        int h = 0, v = 0;
        for (int i = 0; i < 8; i++)
        {
            h += (i + 1) * (b[top + 8 + i] - b[top + 6 - i]);
            v += (i + 1) * (b[left + (8 + i) * stride] - b[left + (6 - i) * stride]);
        }
        int corner = (b[left + 15 * stride] + b[top + 15]) << 4;
        h = (5 * h + 32) >> 6;
        v = (5 * v + 32) >> 6;
        // All values fit into 16 bits: 510 * 16 + 2 * 8 * 717 at most.
        var ramp = Vector256.Create((short)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15) * Vector256.Create((short)h);
        for (int y = 0; y < 16; y++)
        {
            var row = ramp + Vector256.Create((short)(corner - 7 * h + (y - 7) * v + 16));
            Simd.Store16(pred, y * 16, Simd.PackUs(row >> 5));
        }
    }

    /// <summary>Cb to 0, Cr to 64 of <paramref name="pred"/>, stride 8.</summary>
    public static void Chroma(byte[] pred, int mode, byte[] b, int cb, int cr, int stride)
    {
        Chroma(pred.AsSpan(0, 64), mode, b, cb, stride);
        Chroma(pred.AsSpan(64, 64), mode, b, cr, stride);
    }

    private static void Chroma(Span<byte> pred, int mode, byte[] b, int o, int stride)
    {
        switch (mode)
        {
            case Intra.VC:
                Fill8(pred, BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(o - stride, 8)), 0, 64);
                return;
            case Intra.HC:
                for (int y = 0; y < 64; y += 8, o += stride) Fill8(pred, b[o - 1] * Every, y, 8);
                return;
            case Intra.PlaneC:
                Plane8(pred, b, o, stride);
                return;
        }
        int q0, q1, q2, q3;
        if (mode == Intra.DcC)
        {
            int t0 = SumTop(b, o, stride, 4), t1 = SumTop(b, o + 4, stride, 4);
            int l0 = SumLeft(b, o, stride, 4), l1 = SumLeft(b, o + 4 * stride, stride, 4);
            q0 = (t0 + l0 + 4) >> 3;
            q1 = (t1 + 2) >> 2;
            q2 = (l1 + 2) >> 2;
            q3 = (t1 + l1 + 4) >> 3;
        }
        else if (mode == Intra.DcLeftC)
        {
            q0 = q1 = (SumLeft(b, o, stride, 4) + 2) >> 2;
            q2 = q3 = (SumLeft(b, o + 4 * stride, stride, 4) + 2) >> 2;
        }
        else if (mode == Intra.DcTopC)
        {
            q0 = q2 = (SumTop(b, o, stride, 4) + 2) >> 2;
            q1 = q3 = (SumTop(b, o + 4, stride, 4) + 2) >> 2;
        }
        else
        {
            q0 = q1 = q2 = q3 = 0x80;
        }
        Fill8(pred, (uint)(q0 * 0x01010101) | (ulong)(uint)(q1 * 0x01010101) << 32, 0, 32);
        Fill8(pred, (uint)(q2 * 0x01010101) | (ulong)(uint)(q3 * 0x01010101) << 32, 32, 32);
    }

    /// <summary>Multiplied with a byte repeats it.</summary>
    private const ulong Every = 0x0101010101010101;

    /// <summary>Rows of 8 bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fill8(Span<byte> pred, ulong row, int start, int length)
    {
        for (var to = pred.Slice(start, length); to.Length >= 8; to = to[8..]) BinaryPrimitives.WriteUInt64LittleEndian(to, row);
    }

    private static void Plane8(Span<byte> pred, byte[] b, int o, int stride)
    {
        int top = o - stride, left = o - 1;
        int h = 0, v = 0;
        for (int i = 0; i < 4; i++)
        {
            h += (i + 1) * (b[top + 4 + i] - b[top + 2 - i]);
            v += (i + 1) * (b[left + (4 + i) * stride] - b[left + (2 - i) * stride]);
        }
        int corner = (b[left + 7 * stride] + b[top + 7]) << 4;
        h = (17 * h + 16) >> 5;
        v = (17 * v + 16) >> 5;
        var ramp = Vector128.Create((short)0, 1, 2, 3, 4, 5, 6, 7) * Vector128.Create((short)h);
        for (int y = 0; y < 8; y++)
        {
            var row = (ramp + Vector128.Create((short)(corner - 3 * h + (y - 3) * v + 16))) >> 5;
            Simd.PackUs(row, row).GetLower().CopyTo(pred.Slice(y * 8, 8));
        }
    }
}
