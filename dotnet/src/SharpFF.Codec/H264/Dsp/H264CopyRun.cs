// Port of the whole sample and implicit weight cases of libavcodec/h264qpel_template.c and h264dsp_template.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.H264;

/// <summary>Whole sample prediction of blocks of any multiple of 8 bytes in width; the height is a multiple of 4.</summary>
internal static class H264CopyRun
{
    public static void Copy(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int w, int h)
    {
        if (w == 16) Copy16(d, ds, s, ss, h);
        else if (w == 8) Copy8(d, ds, s, ss, h);
        else CopyWide(d, ds, s, ss, w, h);
    }

    private static void Copy16(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int h)
    {
        while (true)
        {
            Vector128.Create(s).CopyTo(d);
            if (--h == 0) return;
            s = s.Slice(ss);
            d = d.Slice(ds);
        }
    }

    private static void Copy8(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int h)
    {
        while (true)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(d, BinaryPrimitives.ReadUInt64LittleEndian(s));
            if (--h == 0) return;
            s = s.Slice(ss);
            d = d.Slice(ds);
        }
    }

    private static void CopyWide(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int w, int h)
    {
        while (true)
        {
            s.Slice(0, w).CopyTo(d);
            if (--h == 0) return;
            s = s.Slice(ss);
            d = d.Slice(ds);
        }
    }

    /// <summary>How samples of two references are combined.</summary>
    private interface IMix
    {
        Vector256<byte> Apply(Vector256<byte> a, Vector256<byte> b);
    }

    private readonly struct Average : IMix
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<byte> Apply(Vector256<byte> a, Vector256<byte> b) =>
            Avx2.IsSupported ? Avx2.Average(a, b) : Vector256.Create(Simd.Average(a.GetLower(), b.GetLower()), Simd.Average(a.GetUpper(), b.GetUpper()));
    }

    /// <summary>(a * w + b * (64 - w) + 32) >> 6.</summary>
    private readonly struct Weighted(int w) : IMix
    {
        private readonly Vector256<short> _f = Vector256.Create((short)((w & 255) | (64 - w) << 8));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<byte> Apply(Vector256<byte> a, Vector256<byte> b) => H264Weight.Mix64(a, b, _f);
    }

    /// <summary>The same for samples of 16 bits.</summary>
    private readonly struct Average2 : IMix
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<byte> Apply(Vector256<byte> a, Vector256<byte> b) =>
            (Avx2.IsSupported ? Avx2.Average(a.AsUInt16(), b.AsUInt16()) : (a.AsUInt16() + b.AsUInt16() + Vector256<ushort>.One) >>> 1).AsByte();
    }

    /// <summary>The average of samples of at most 15 bits; the width is in bytes.</summary>
    public static void Average16(Span<byte> d, int ds, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int ss, int w, int h) => Mix(d, ds, a, b, ss, w, h, new Average2());

    /// <summary>The implicitly weighted sum of a and b; <paramref name="weight"/> is that of a, and 32 stands for the average.</summary>
    public static void Mix(Span<byte> d, int ds, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int ss, int w, int h, int weight)
    {
        if (weight == 32) Mix(d, ds, a, b, ss, w, h, new Average());
        else Mix(d, ds, a, b, ss, w, h, new Weighted(weight));
    }

    private static void Mix<M>(Span<byte> d, int ds, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int ss, int w, int h, M mix) where M : struct, IMix
    {
        if (w >= 32) MixWide(d, ds, a, b, ss, w, h, mix);
        else if (w >= 16) Mix16(d, ds, a, b, ss, w, h, mix);
        else Mix8(d, ds, a, b, ss, h, mix);
    }

    /// <summary>At least 32 samples: whole vectors, of which the last one overlaps the one before.</summary>
    private static void MixWide<M>(Span<byte> d, int ds, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int ss, int w, int h, M mix) where M : struct, IMix
    {
        while (true)
        {
            Span<byte> dr = d.Slice(0, w);
            ReadOnlySpan<byte> ar = a.Slice(0, w), br = b.Slice(0, w);
            // from left to right, as the processor fetches the next cache lines by itself then
            var tail = dr.Slice(w - 32);
            ReadOnlySpan<byte> at = ar.Slice(w - 32), bt = br.Slice(w - 32);
            while (dr.Length > 32)
            {
                mix.Apply(Vector256.Create(ar), Vector256.Create(br)).CopyTo(dr);
                dr = dr.Slice(32);
                ar = ar.Slice(32);
                br = br.Slice(32);
            }
            mix.Apply(Vector256.Create(at), Vector256.Create(bt)).CopyTo(tail);
            if (--h == 0) return;
            d = d.Slice(ds);
            a = a.Slice(ss);
            b = b.Slice(ss);
        }
    }

    /// <summary>16 or 24 samples: two rows in a vector.</summary>
    private static void Mix16<M>(Span<byte> d, int ds, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int ss, int w, int h, M mix) where M : struct, IMix
    {
        while (true)
        {
            var d1 = d.Slice(ds);
            ReadOnlySpan<byte> a1 = a.Slice(ss), b1 = b.Slice(ss);
            Store16(d, d1, mix.Apply(Rows16(a, a1), Rows16(b, b1)));
            if (w > 16) Store16(d.Slice(8), d1.Slice(8), mix.Apply(Rows16(a.Slice(8), a1.Slice(8)), Rows16(b.Slice(8), b1.Slice(8))));
            if ((h -= 2) == 0) return;
            d = d1.Slice(ds);
            a = a1.Slice(ss);
            b = b1.Slice(ss);
        }
    }

    /// <summary>8 samples: four rows in a vector.</summary>
    private static void Mix8<M>(Span<byte> d, int ds, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int ss, int h, M mix) where M : struct, IMix
    {
        while (true)
        {
            Span<byte> d1 = d.Slice(ds), d2 = d1.Slice(ds), d3 = d2.Slice(ds);
            ReadOnlySpan<byte> a1 = a.Slice(ss), a2 = a1.Slice(ss), a3 = a2.Slice(ss), b1 = b.Slice(ss), b2 = b1.Slice(ss), b3 = b2.Slice(ss);
            var v = mix.Apply(Vector256.Create(H264Weight.Rows8(a, a1), H264Weight.Rows8(a2, a3)), Vector256.Create(H264Weight.Rows8(b, b1), H264Weight.Rows8(b2, b3)));
            H264Weight.StoreRows8(d, d1, v.GetLower());
            H264Weight.StoreRows8(d2, d3, v.GetUpper());
            if ((h -= 4) == 0) return;
            d = d3.Slice(ds);
            a = a3.Slice(ss);
            b = b3.Slice(ss);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Rows16(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) => Vector256.Create(Vector128.Create(a), Vector128.Create(b));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store16(Span<byte> a, Span<byte> b, Vector256<byte> v)
    {
        v.GetLower().CopyTo(a);
        v.GetUpper().CopyTo(b);
    }
}
