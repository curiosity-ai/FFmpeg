// Small vectorised pixel shuffles shared by the converters.
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace FFmpeg.SwScale;

internal static class Pixels
{
    public static Vector256<byte> Swap16Mask256 => Vector256.Create((byte)1, 0, 3, 2, 5, 4, 7, 6, 9, 8, 11, 10, 13, 12, 15, 14,
        1, 0, 3, 2, 5, 4, 7, 6, 9, 8, 11, 10, 13, 12, 15, 14);

    public static void Widen(ReadOnlySpan<byte> s, Span<ushort> d, int w)
    {
        int i = 0;
        for (; i <= w - 32; i += 32)
        {
            var v = Vector256.Create(s.Slice(i, 32));
            var (lo, hi) = Vector256.Widen(v);
            lo.CopyTo(d.Slice(i));
            hi.CopyTo(d.Slice(i + 16));
        }
        for (; i < w; i++) d[i] = s[i];
    }

    /// <summary>deinterleaveBytes: a = even bytes, b = odd bytes.</summary>
    public static void Deinterleave(ReadOnlySpan<byte> s, Span<byte> a, Span<byte> b, int w)
    {
        int i = 0;
        if (Avx2.IsSupported)
        {
            var mask = Vector256.Create((ushort)0xff);
            for (; i <= w - 32; i += 32)
            {
                var x = Vector256.Create(s.Slice(2 * i, 32)).AsUInt16();
                var y = Vector256.Create(s.Slice(2 * i + 32, 32)).AsUInt16();
                Avx2.Permute4x64(Avx2.PackUnsignedSaturate((x & mask).AsInt16(), (y & mask).AsInt16()).AsInt64(), 0xD8).AsByte().CopyTo(a.Slice(i));
                Avx2.Permute4x64(Avx2.PackUnsignedSaturate((x >>> 8).AsInt16(), (y >>> 8).AsInt16()).AsInt64(), 0xD8).AsByte().CopyTo(b.Slice(i));
            }
        }
        for (; i < w; i++)
        {
            a[i] = s[2 * i];
            b[i] = s[2 * i + 1];
        }
    }

    /// <summary>interleaveBytes.</summary>
    public static void Interleave(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> d, int w)
    {
        int i = 0;
        if (Avx2.IsSupported)
        {
            for (; i <= w - 32; i += 32)
            {
                var x = Avx2.Permute4x64(Vector256.Create(a.Slice(i, 32)).AsInt64(), 0xD8).AsByte();
                var y = Avx2.Permute4x64(Vector256.Create(b.Slice(i, 32)).AsInt64(), 0xD8).AsByte();
                Avx2.UnpackLow(x, y).CopyTo(d.Slice(2 * i));
                Avx2.UnpackHigh(x, y).CopyTo(d.Slice(2 * i + 32));
            }
        }
        for (; i < w; i++)
        {
            d[2 * i] = a[i];
            d[2 * i + 1] = b[i];
        }
    }

    public static void Interleave16(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> d, int w)
    {
        int i = 0;
        if (Avx2.IsSupported)
        {
            for (; i <= w - 16; i += 16)
            {
                var x = Avx2.Permute4x64(Vector256.Create(a.Slice(2 * i, 32)).AsInt64(), 0xD8).AsInt16();
                var y = Avx2.Permute4x64(Vector256.Create(b.Slice(2 * i, 32)).AsInt64(), 0xD8).AsInt16();
                Avx2.UnpackLow(x, y).AsByte().CopyTo(d.Slice(4 * i));
                Avx2.UnpackHigh(x, y).AsByte().CopyTo(d.Slice(4 * i + 32));
            }
        }
        for (; i < w; i++)
        {
            a.Slice(2 * i, 2).CopyTo(d[(4 * i)..]);
            b.Slice(2 * i, 2).CopyTo(d[(4 * i + 2)..]);
        }
    }

    /// <summary>Copies every <paramref name="step"/>-th byte.</summary>
    public static void Gather8(ReadOnlySpan<byte> s, int off, int step, Span<byte> d, int w)
    {
        int i = 0;
        if (Avx2.IsSupported && step == 2)
        {
            var mask = Vector256.Create((ushort)0xff);
            for (; i <= w - 32; i += 32)
            {
                var x = Vector256.Create(s.Slice(2 * i, 32)).AsUInt16();
                var y = Vector256.Create(s.Slice(2 * i + 32, 32)).AsUInt16();
                if (off == 0) (x, y) = (x & mask, y & mask); else (x, y) = (x >>> 8, y >>> 8);
                Avx2.Permute4x64(Avx2.PackUnsignedSaturate(x.AsInt16(), y.AsInt16()).AsInt64(), 0xD8).AsByte().CopyTo(d.Slice(i));
            }
        }
        else if (Avx2.IsSupported && step == 4)
        {
            var mask = Vector256.Create(0xff);
            var sh = Vector128.CreateScalar(8 * off);
            for (; i <= w - 16; i += 16)
            {
                var x = Avx2.ShiftRightLogical(Vector256.Create(s.Slice(4 * i, 32)).AsInt32(), sh) & mask;
                var y = Avx2.ShiftRightLogical(Vector256.Create(s.Slice(4 * i + 32, 32)).AsInt32(), sh) & mask;
                var p = Avx2.PackSignedSaturate(x, y);
                var q = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(p, p).AsInt32().AsInt64(), 0xD8).AsInt32();
                // lanes: [x0-3 y0-3][x4-7 y4-7] after the permute -> reorder dwords
                q = Avx2.PermuteVar8x32(q, Vector256.Create(0, 2, 1, 3, 4, 5, 6, 7));
                q.GetLower().AsByte().CopyTo(d.Slice(i));
            }
        }
        d = d[..w];
        for (int p = off + i * step; i < d.Length; i++, p += step) d[i] = s[p];
    }

    /// <summary>Splits packed 24/32-bit RGB into 16-bit component lines.</summary>
    public static void Split8To16(ReadOnlySpan<byte> s, int step, int ro, int go, int bo, Span<ushort> r, Span<ushort> g, Span<ushort> b, int w)
    {
        int i = 0;
        if (Avx2.IsSupported)
        {
            static Vector256<byte> Mask(int step, int off)
            {
                var m = Vector128.Create((byte)off, 0x80, (byte)(off + step), 0x80, (byte)(off + 2 * step), 0x80, (byte)(off + 3 * step), 0x80,
                    0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);
                return Vector256.Create(m, m);
            }
            Vector256<byte> mr = Mask(step, ro), mg = Mask(step, go), mb = Mask(step, bo);
            // 8 pixels per iteration; each 128-bit half is loaded separately and reads 16 bytes
            int lim = Math.Min(w - 8, (s.Length - 16) / step - 4);
            for (; i <= lim; i += 8)
            {
                var v = Vector256.Create(Vector128.Create(s.Slice(i * step, 16)), Vector128.Create(s.Slice((i + 4) * step, 16)));
                Avx2.Permute4x64(Avx2.Shuffle(v, mr).AsInt64(), 0x08).GetLower().AsUInt16().CopyTo(r.Slice(i));
                Avx2.Permute4x64(Avx2.Shuffle(v, mg).AsInt64(), 0x08).GetLower().AsUInt16().CopyTo(g.Slice(i));
                Avx2.Permute4x64(Avx2.Shuffle(v, mb).AsInt64(), 0x08).GetLower().AsUInt16().CopyTo(b.Slice(i));
            }
        }
        for (int p = i * step; i < w; i++, p += step)
        {
            r[i] = s[p + ro];
            g[i] = s[p + go];
            b[i] = s[p + bo];
        }
    }

    public static void Swap16(ReadOnlySpan<byte> s, Span<byte> d, int bytes)
    {
        int i = 0;
        if (Avx2.IsSupported)
            for (; i <= bytes - 32; i += 32) Avx2.Shuffle(Vector256.Create(s.Slice(i, 32)), Swap16Mask256).CopyTo(d.Slice(i));
        for (; i + 1 < bytes; i += 2) (d[i], d[i + 1]) = (s[i + 1], s[i]);
    }

    public static void Swap32(ReadOnlySpan<byte> s, Span<byte> d, int bytes)
    {
        for (int i = 0; i + 3 < bytes; i += 4)
            BinaryPrimitives.WriteUInt32LittleEndian(d[i..], BinaryPrimitives.ReadUInt32BigEndian(s[i..]));
    }
}

/// <summary>Whole-vector shifts by a run-time amount (the operators are slow for non-constant 16-bit counts).</summary>
internal static class Shift
{
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static Vector256<ushort> L(Vector256<ushort> v, int n) => Avx2.IsSupported ? Avx2.ShiftLeftLogical(v, Vector128.CreateScalar((ushort)n)) : v << n;
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static Vector256<ushort> R(Vector256<ushort> v, int n) => Avx2.IsSupported ? Avx2.ShiftRightLogical(v, Vector128.CreateScalar((ushort)n)) : v >>> n;
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> A(Vector256<short> v, int n) => Avx2.IsSupported ? Avx2.ShiftRightArithmetic(v, Vector128.CreateScalar((short)n)) : v >> n;
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> A(Vector256<int> v, int n) => Avx2.IsSupported ? Avx2.ShiftRightArithmetic(v, Vector128.CreateScalar(n)) : v >> n;
}
