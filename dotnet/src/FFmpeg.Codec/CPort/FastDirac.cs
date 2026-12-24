// Port of libavcodec/dirac_vlc.c, libavcodec/diracdsp.c, libavcodec/dirac_dwt_template.c and libavcodec/x86/dirac*.asm (LGPL-2.1-or-later).
// Vectorised replacements of the machine-translated functions (listed in `skip` in tools/c2cs/modules_images.py).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace FFmpeg.Codec.CPort;

internal partial class Dirac
{
    // ---- bitstream ----

    /// <summary>One entry of dirac_golomb_lut, as a value.</summary>
    private struct Lut
    {
        /// <summary>0, val1, val2, val3, val4, 0, 0, 0</summary>
        public Vector128<short> Values;
        public short Val0;
        public ushort State;
        public byte Val0Bits, Val, Num;
        public sbyte Sign;
    }

    /// <summary>In its own class: the order of static fields between the parts of a partial class is undefined.</summary>
    private static class FastTables { public static readonly Lut[] Golomb = MakeLut(); }

    private static Lut[] MakeLut()
    {
        var r = new Lut[1024];
        for (int i = 0; i < r.Length; i++)
        {
            var l = dirac_golomb_lut[i];
            r[i] = new Lut { Values = Vector128.Create(0, l.val1, l.val2, l.val3, l.val4, 0, 0, 0), Val0 = l.val0, State = l.state, Val0Bits = l.val0_bits, Val = l.val, Num = (byte)l.num, Sign = l.sign };
        }
        return r;
    }

    public int ff_dirac_golomb_read_32bit(PU8 buf, int bytes, PU8 _dst, int coeffs)
    {
        Lut[] lut = FastTables.Golomb;
        ReadOnlySpan<byte> src = buf.A.AsSpan(buf.O);
        Span<byte> dst = _dst.A.AsSpan(_dst.O, coeffs * 4 + 32);
        uint val = 0; int d = 0, state = 0;
        // The last round flushes the reader, as in C.
        for (int i = 0; i < Math.Max(bytes, 1); i++)
        {
            ref readonly Lut l = ref lut[state + src[i] & 1023];
            val = (val << l.Val0Bits) | (ushort)l.Val0;
            var o = dst.Slice(d * 4, 32);
            Vector256.WidenLower(l.Values.ToVector256()).AsByte().CopyTo(o);
            BinaryPrimitives.WriteInt32LittleEndian(o, (int)((val - 1) * (uint)l.Sign));
            if (l.Num != 0) val = l.Val;
            d += l.Num; state = l.State;
            if (d >= coeffs) return coeffs;
        }
        // C loads one more entry before it looks at the state.
        state = lut[state + src[Math.Max(bytes, 1)] & 1023].State;
        if (state != STATE_START) BinaryPrimitives.WriteInt32LittleEndian(dst[(d++ * 4)..], (int)(0u - ((state != STATE_SIGN ? (val << 1) | 1 : val) - 1)));
        return d;
    }

    public int ff_dirac_golomb_read_16bit(PU8 buf, int bytes, PU8 _dst, int coeffs)
    {
        Lut[] lut = FastTables.Golomb;
        ReadOnlySpan<byte> src = buf.A.AsSpan(buf.O);
        Span<byte> dst = _dst.A.AsSpan(_dst.O, coeffs * 2 + 16);
        ushort val = 0; int d = 0, state = 0;
        for (int i = 0; i < Math.Max(bytes, 1); i++)
        {
            ref readonly Lut l = ref lut[state + src[i] & 1023];
            val = (ushort)((val << l.Val0Bits) | (ushort)l.Val0);
            var o = dst.Slice(d * 2, 16);
            l.Values.AsByte().CopyTo(o);
            BinaryPrimitives.WriteInt16LittleEndian(o, (short)((val - 1) * l.Sign));
            if (l.Num != 0) val = l.Val;
            d += l.Num; state = l.State;
            if (d >= coeffs) return coeffs;
        }
        state = lut[state + src[Math.Max(bytes, 1)] & 1023].State;
        if (state != STATE_START) BinaryPrimitives.WriteInt16LittleEndian(dst[(d++ * 2)..], (short)-((state != STATE_SIGN ? (val << 1) | 1 : val) - 1));
        return d;
    }

    /// <summary>coeff_unpack_golomb with the position in a local; falls back to the bit reader near the end and for long codes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int UnpackGolomb(GetBitContext gb, ReadOnlySpan<byte> data, ref int index, int limit, int qfactor, int qoffset)
    {
        if (index < limit)
        {
            ulong w = BinaryPrimitives.ReadUInt64BigEndian(data[(index >> 3)..]) << (index & 7);
            int zeros = BitOperations.LeadingZeroCount(w & 0xAAAAAAAAAAAAAAAA);
            if (zeros == 0) { index++; return 0; }
            if (zeros <= 48)
            {
                uint v = 1;
                ulong t = w << 1;
                for (int i = 0; i < zeros; i += 2, t <<= 2) v = (v << 1) | (uint)(t >> 63);
                int sign = (int)((w << zeros << 1) >> 63);
                index += zeros + 2;
                int c = (int)(((v - 1) * (uint)qfactor + (uint)qoffset) >> 2);
                return (c ^ -sign) + sign;
            }
        }
        return UnpackSlow(gb, ref index, qfactor, qoffset);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int UnpackSlow(GetBitContext gb, ref int index, int qfactor, int qoffset)
    {
        gb.index = index;
        int r = coeff_unpack_golomb(gb, qfactor, qoffset);
        index = gb.index;
        return r;
    }

    public void decode_subband(DiracContext s, GetBitContext gb, int quant, int slice_x, int slice_y, int bits_end, SubBand b1, SubBand b2)
    {
        int left = (int)((uint)(b1.width * slice_x) / s.num_x), right = (int)((uint)(b1.width * (slice_x + 1)) / s.num_x);
        int top = (int)((uint)(b1.height * slice_y) / s.num_y), bottom = (int)((uint)(b1.height * (slice_y + 1)) / s.num_y);
        if ((uint)quant > 115 || gb.index >= bits_end || right <= left) return;
        int qf = ff_dirac_qscale_tab[quant], qo = ff_dirac_qoffset_intra_tab[quant] + 2;
        int size = s.pshift != 0 ? 4 : 2, n = (right - left) * size;
        ReadOnlySpan<byte> data = gb.buffer.A.AsSpan(gb.buffer.O);
        int index = gb.index, limit = Math.Min(gb.size_in_bits - 64, data.Length * 8 - 72);
        for (int y = top; y < bottom; y++)
        {
            Span<byte> p = b1.ibuf.A.AsSpan(b1.ibuf.O + y * b1.stride + left * size, n);
            Span<byte> q = b2 == null ? default : b2.ibuf.A.AsSpan(b2.ibuf.O + y * b2.stride + left * size, n);
            for (int x = 0; x < n; x += size)
            {
                Put(p[x..], UnpackGolomb(gb, data, ref index, limit, qf, qo), size);
                if (index >= bits_end) goto end;
                if (q.IsEmpty) continue;
                Put(q[x..], UnpackGolomb(gb, data, ref index, limit, qf, qo), size);
                if (index >= bits_end) goto end;
            }
        }
    end:
        gb.index = index;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put(Span<byte> d, int v, int size)
    {
        if (size == 2) BinaryPrimitives.WriteInt16LittleEndian(d, (short)v);
        else BinaryPrimitives.WriteInt32LittleEndian(d, v);
    }

    // ---- diracdsp ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<short> S(ReadOnlySpan<byte> s, int o) => Vector256.Create(s.Slice(o, 32)).AsInt16();
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<int> I(ReadOnlySpan<byte> s, int o) => Vector256.Create(s.Slice(o, 32)).AsInt32();
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static short S1(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadInt16LittleEndian(s[o..]);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int I1(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadInt32LittleEndian(s[o..]);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void W(Span<byte> d, int o, Vector256<short> v) => v.AsByte().CopyTo(d.Slice(o, 32));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void W(Span<byte> d, int o, Vector256<int> v) => v.AsByte().CopyTo(d.Slice(o, 32));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void W1(Span<byte> d, int o, short v) => BinaryPrimitives.WriteInt16LittleEndian(d[o..], v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void W1(Span<byte> d, int o, int v) => BinaryPrimitives.WriteInt32LittleEndian(d[o..], v);
    private static Span<byte> At(PU8 p, int n) => p.A.AsSpan(p.O, n);

    public void dequant_subband_int16_t_c(PU8 src, PU8 dst, long stride, int qf, int qs, int tot_v, int tot_h)
    {
        for (int y = 0; y < tot_v; y++, src += tot_h * 2, dst += (int)stride)
        {
            Span<byte> s = At(src, tot_h * 2), d = At(dst, tot_h * 2);
            int x = 0;
            for (; x <= s.Length - 16; x += 16)
            {
                var c = Vector256.WidenLower(Vector256.Create(Vector128.Create(s.Slice(x, 16)).AsInt16(), default));
                var v = Dequant(c, qf, qs);
                Vector128.Narrow(v.GetLower(), v.GetUpper()).AsByte().CopyTo(d.Slice(x, 16));
            }
            for (; x < s.Length; x += 2) W1(d, x, (short)Dequant(S1(s, x), qf, qs));
        }
    }

    public void dequant_subband_int32_t_c(PU8 src, PU8 dst, long stride, int qf, int qs, int tot_v, int tot_h)
    {
        for (int y = 0; y < tot_v; y++, src += tot_h * 4, dst += (int)stride)
        {
            Span<byte> s = At(src, tot_h * 4), d = At(dst, tot_h * 4);
            int x = 0;
            for (; x <= s.Length - 32; x += 32) W(d, x, Dequant(I(s, x), qf, qs));
            for (; x < s.Length; x += 4) W1(d, x, Dequant(I1(s, x), qf, qs));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Dequant(Vector256<int> c, int qf, int qs)
    {
        var neg = c >> 31;
        var v = ((((c ^ neg) - neg) * qf + Vector256.Create(qs)).AsUInt32() >>> 2).AsInt32();
        return Vector256.AndNot((v ^ neg) - neg, Vector256.Equals(c, default));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Dequant(int c, int qf, int qs) => c == 0 ? 0 : c < 0 ? -(int)(((uint)-c * (uint)qf + (uint)qs) >> 2) : (int)(((uint)c * (uint)qf + (uint)qs) >> 2);

    public void put_signed_rect_clamped_8bit_c(PU8 dst, long dst_stride, PU8 src, long src_stride, int width, int height)
    {
        for (int y = 0; y < height; y++, dst += (int)dst_stride, src += (int)src_stride)
        {
            Span<byte> s = At(src, width * 2), d = At(dst, width);
            int x = 0;
            for (; x <= width - 32; x += 32)
                (Vector256.NarrowWithSaturation(S(s, 2 * x), S(s, 2 * x + 32)).AsByte() ^ Vector256.Create((byte)0x80)).CopyTo(d.Slice(x, 32));
            for (; x < width; x++) d[x] = (byte)Math.Clamp(S1(s, 2 * x) + 128, 0, 255);
        }
    }

    public void put_signed_rect_clamped_10bit_c(PU8 dst, long dst_stride, PU8 src, long src_stride, int width, int height) => PutSigned(10, dst, (int)dst_stride, src, (int)src_stride, width, height);
    public void put_signed_rect_clamped_12bit_c(PU8 dst, long dst_stride, PU8 src, long src_stride, int width, int height) => PutSigned(12, dst, (int)dst_stride, src, (int)src_stride, width, height);

    private static void PutSigned(int bits, PU8 dst, int dst_stride, PU8 src, int src_stride, int width, int height)
    {
        int half = 1 << (bits - 1), max = (1 << bits) - 1;
        var vh = Vector256.Create(half); var vm = Vector256.Create(max);
        for (int y = 0; y < height; y++, dst += dst_stride, src += src_stride)
        {
            Span<byte> s = At(src, width * 4), d = At(dst, width * 2);
            int x = 0;
            for (; x <= width - 16; x += 16)
            {
                var a = Vector256.Min(Vector256.Max(I(s, 4 * x) + vh, default), vm);
                var b = Vector256.Min(Vector256.Max(I(s, 4 * x + 32) + vh, default), vm);
                W(d, 2 * x, Vector256.Narrow(a, b));
            }
            for (; x < width; x++) W1(d, 2 * x, (short)Math.Clamp(I1(s, 4 * x) + half, 0, max));
        }
    }

    public void add_rect_clamped_c(PU8 dst, PU16 src, long stride, PS16 idwt, long idwt_stride, int width, int height)
    {
        var round = Vector256.Create((short)32);
        for (int y = 0; y < height; y++, dst += (int)stride, src += (int)stride, idwt += (int)idwt_stride)
        {
            Span<byte> d = At(dst, width); ReadOnlySpan<byte> s = src.A.AsSpan(src.O, width * 2), w = idwt.A.AsSpan(idwt.O, width * 2);
            int x = 0;
            for (; x <= width - 32; x += 32)
            {
                var a = ((S(s, 2 * x) + round) >> 6) + S(w, 2 * x);
                var b = ((S(s, 2 * x + 32) + round) >> 6) + S(w, 2 * x + 32);
                Narrow(a, b).CopyTo(d.Slice(x, 32));
            }
            for (; x < width; x++) d[x] = (byte)Math.Clamp((short)(((short)(S1(s, 2 * x) + 32) >> 6) + S1(w, 2 * x)), (short)0, (short)255);
        }
    }

    /// <summary>packuswb over the whole vectors</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Narrow(Vector256<short> a, Vector256<short> b)
        => Vector256.NarrowWithSaturation(Vector256.Max(a, default).AsUInt16(), Vector256.Max(b, default).AsUInt16());

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Obmc(int w, PU16 dst, PU8 src, int stride, PU8 weight, int h)
    {
        int n = (h - 1) * stride + w;
        Span<byte> d = dst.A.AsSpan(dst.O, n * 2); ReadOnlySpan<byte> s = src.A.AsSpan(src.O, n), o = weight.A.AsSpan(weight.O, (h - 1) * 32 + w);
        for (int y = 0, k = 0; y < n; y += stride, k += 32)
        {
            if (w == 8)
            {
                var v = Wide(s[y..]) * Wide(o[k..]);
                (Vector128.Create(d.Slice(2 * y, 16)).AsUInt16() + v).AsByte().CopyTo(d.Slice(2 * y, 16));
                continue;
            }
            for (int x = 0; x < w; x += 16)
                W(d, 2 * (y + x), S(d, 2 * (y + x)) + (Wide16(s, y + x) * Wide16(o, k + x)).AsInt16());
        }
    }

    public void add_obmc8_c(PU16 dst, PU8 src, long stride, PU8 w, int h) => Obmc(8, dst, src, (int)stride, w, h);
    public void add_obmc16_c(PU16 dst, PU8 src, long stride, PU8 w, int h) => Obmc(16, dst, src, (int)stride, w, h);
    public void add_obmc32_c(PU16 dst, PU8 src, long stride, PU8 w, int h) => Obmc(32, dst, src, (int)stride, w, h);

    public void dirac_hpel_filter(PU8 dsth, PU8 dstv, PU8 dstc, PU8 src, long stride, int width, int height)
    {
        int st = (int)stride;
        for (; height > 0; height--, src += st, dsth += st, dstv += st, dstc += st)
        {
            Hpel(dstv - 3, src - 3, st, width + 8);
            Hpel(dstc, dstv, 1, width);
            Hpel(dsth, src, 1, width);
        }
    }

    private static void Hpel(PU8 dst, PU8 src, int step, int width)
    {
        ReadOnlySpan<byte> s0 = At(src - 3 * step, width), s1 = At(src - 2 * step, width), s2 = At(src - step, width), s3 = At(src, width),
            s4 = At(src + step, width), s5 = At(src + 2 * step, width), s6 = At(src + 3 * step, width), s7 = At(src + 4 * step, width);
        Span<byte> d = At(dst, width);
        int x = 0;
        // Rows are at least one vector long except in tiny pictures. The last vector may overlap the one before: source and destination differ.
        while (x <= width - 16)
        {
            var v = ((U(s3, x) + U(s4, x)) * 21 - (U(s2, x) + U(s5, x)) * 7 + (U(s1, x) + U(s6, x)) * 3 - (U(s0, x) + U(s7, x)) + Vector256.Create((short)16)) >> 5;
            Narrow(v, v).GetLower().CopyTo(d.Slice(x, 16));
            if (x == width - 16) return;
            x = Math.Min(x + 16, width - 16);
        }
        for (; x < width; x++) d[x] = (byte)Math.Clamp((21 * (s3[x] + s4[x]) - 7 * (s2[x] + s5[x]) + 3 * (s1[x] + s6[x]) - (s0[x] + s7[x]) + 16) >> 5, 0, 255);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> U(ReadOnlySpan<byte> s, int o) => Vector256.WidenLower(Vector128.Create(s.Slice(o, 16)).ToVector256()).AsInt16();

    // ---- inverse wavelet. The 16-bit versions wrap and saturate where the x86 versions do. ----

    private interface IOp3 { static abstract Vector256<int> Op(Vector256<int> a, Vector256<int> b, Vector256<int> c); static abstract Vector256<short> Op(Vector256<short> a, Vector256<short> b, Vector256<short> c); static abstract int Op(int a, int b, int c); static abstract int Wrap(int a, int b, int c); }

    private struct L53 : IOp3
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> Op(Vector256<int> a, Vector256<int> b, Vector256<int> c) => b - ((a + c + Vector256.Create(2)) >> 2);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<short> Op(Vector256<short> a, Vector256<short> b, Vector256<short> c) => b - ((a + c + Vector256.Create((short)2)) >> 2);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Op(int a, int b, int c) => b - ((a + c + 2) >> 2);
        /// <summary>With a 16-bit sum, as in the x86 version.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Wrap(int a, int b, int c) => b - ((short)(a + c + 2) >> 2);
    }

    private struct H53 : IOp3
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> Op(Vector256<int> a, Vector256<int> b, Vector256<int> c) => b + ((a + c + Vector256.Create(1)) >> 1);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<short> Op(Vector256<short> a, Vector256<short> b, Vector256<short> c) => b + ((a + c + Vector256.Create((short)1)) >> 1);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Op(int a, int b, int c) => b + ((a + c + 1) >> 1);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Wrap(int a, int b, int c) => b + ((short)(a + c + 1) >> 1);
    }

    private static void Vert3S<T>(PU8 p0, PU8 p1, PU8 p2, int width) where T : struct, IOp3
    {
        int n = width * 2, x = 0; Span<byte> a = At(p0, n), b = At(p1, n), c = At(p2, n);
        for (; x <= n - 32; x += 32) W(b, x, T.Op(S(a, x), S(b, x), S(c, x)));
        for (; x < n; x += 2) W1(b, x, (short)(x < (n & ~15) ? T.Wrap(S1(a, x), S1(b, x), S1(c, x)) : T.Op(S1(a, x), S1(b, x), S1(c, x))));
    }

    private static void Vert3I<T>(PU8 p0, PU8 p1, PU8 p2, int width) where T : struct, IOp3
    {
        int n = width * 4, x = 0; Span<byte> a = At(p0, n), b = At(p1, n), c = At(p2, n);
        for (; x <= n - 32; x += 32) W(b, x, T.Op(I(a, x), I(b, x), I(c, x)));
        for (; x < n; x += 4) W1(b, x, T.Op(I1(a, x), I1(b, x), I1(c, x)));
    }

    public void vertical_compose53iL0_8bit(PU8 a, PU8 b, PU8 c, int w) => Vert3S<L53>(a, b, c, w);
    public void vertical_compose53iL0_10bit(PU8 a, PU8 b, PU8 c, int w) => Vert3I<L53>(a, b, c, w);
    public void vertical_compose53iL0_12bit(PU8 a, PU8 b, PU8 c, int w) => Vert3I<L53>(a, b, c, w);
    public void vertical_compose_dirac53iH0_8bit(PU8 a, PU8 b, PU8 c, int w) => Vert3S<H53>(a, b, c, w);
    public void vertical_compose_dirac53iH0_10bit(PU8 a, PU8 b, PU8 c, int w) => Vert3I<H53>(a, b, c, w);
    public void vertical_compose_dirac53iH0_12bit(PU8 a, PU8 b, PU8 c, int w) => Vert3I<H53>(a, b, c, w);

    /// <summary>(9 * (b + d) - a - e + round) >> shift</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Tap4(Vector256<short> a, Vector256<short> b, Vector256<short> d, Vector256<short> e, int shift)
    {
        var o = a + e - Vector256.Create((short)(1 << (shift - 1))); var m = b + d;
        var lo = (Vector256.WidenLower(m) * 9 - Vector256.WidenLower(o)) >> shift;
        var hi = (Vector256.WidenUpper(m) * 9 - Vector256.WidenUpper(o)) >> shift;
        return Vector256.NarrowWithSaturation(lo, hi);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Tap4(Vector256<int> a, Vector256<int> b, Vector256<int> d, Vector256<int> e, int shift)
        => ((b + d) * 9 - a - e + Vector256.Create(1 << (shift - 1))) >> shift;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Tap4(int a, int b, int d, int e, int shift) => (9 * b + 9 * d - a - e + (1 << (shift - 1))) >> shift;

    /// <summary>One element of the 16-bit vector version.</summary>
    private static int Tap4Wrap(int a, int b, int d, int e, int shift)
        => Math.Clamp((9 * (short)(b + d) - (short)(a + e - (1 << (shift - 1)))) >> shift, short.MinValue, short.MaxValue);

    public void vertical_compose_dd97iH0_8bit(PU8 p0, PU8 p1, PU8 p2, PU8 p3, PU8 p4, int width)
    {
        int n = width * 2, x = 0; Span<byte> a = At(p0, n), b = At(p1, n), c = At(p2, n), d = At(p3, n), e = At(p4, n);
        for (; x <= n - 32; x += 32) W(c, x, S(c, x) + Tap4(S(a, x), S(b, x), S(d, x), S(e, x), 4));
        for (; x < n; x += 2) W1(c, x, (short)(S1(c, x) + (x < (n & ~15) ? Tap4Wrap(S1(a, x), S1(b, x), S1(d, x), S1(e, x), 4) : Tap4(S1(a, x), S1(b, x), S1(d, x), S1(e, x), 4))));
    }

    public void vertical_compose_dd137iL0_8bit(PU8 p0, PU8 p1, PU8 p2, PU8 p3, PU8 p4, int width)
    {
        int n = width * 2, x = 0; Span<byte> a = At(p0, n), b = At(p1, n), c = At(p2, n), d = At(p3, n), e = At(p4, n);
        for (; x <= n - 32; x += 32) W(c, x, S(c, x) - Tap4(S(a, x), S(b, x), S(d, x), S(e, x), 5));
        for (; x < n; x += 2) W1(c, x, (short)(S1(c, x) - (x < (n & ~15) ? Tap4Wrap(S1(a, x), S1(b, x), S1(d, x), S1(e, x), 5) : Tap4(S1(a, x), S1(b, x), S1(d, x), S1(e, x), 5))));
    }

    public void vertical_compose_dd97iH0_10bit(PU8 p0, PU8 p1, PU8 p2, PU8 p3, PU8 p4, int width)
    {
        int n = width * 4, x = 0; Span<byte> a = At(p0, n), b = At(p1, n), c = At(p2, n), d = At(p3, n), e = At(p4, n);
        for (; x <= n - 32; x += 32) W(c, x, I(c, x) + Tap4(I(a, x), I(b, x), I(d, x), I(e, x), 4));
        for (; x < n; x += 4) W1(c, x, I1(c, x) + Tap4(I1(a, x), I1(b, x), I1(d, x), I1(e, x), 4));
    }

    public void vertical_compose_dd137iL0_10bit(PU8 p0, PU8 p1, PU8 p2, PU8 p3, PU8 p4, int width)
    {
        int n = width * 4, x = 0; Span<byte> a = At(p0, n), b = At(p1, n), c = At(p2, n), d = At(p3, n), e = At(p4, n);
        for (; x <= n - 32; x += 32) W(c, x, I(c, x) - Tap4(I(a, x), I(b, x), I(d, x), I(e, x), 5));
        for (; x < n; x += 4) W1(c, x, I1(c, x) - Tap4(I1(a, x), I1(b, x), I1(d, x), I1(e, x), 5));
    }

    public void vertical_compose_dd97iH0_12bit(PU8 a, PU8 b, PU8 c, PU8 d, PU8 e, int w) => vertical_compose_dd97iH0_10bit(a, b, c, d, e, w);
    public void vertical_compose_dd137iL0_12bit(PU8 a, PU8 b, PU8 c, PU8 d, PU8 e, int w) => vertical_compose_dd137iL0_10bit(a, b, c, d, e, w);

    public void vertical_compose_haar_8bit(PU8 p0, PU8 p1, int width)
    {
        int n = width * 2, x = 0; Span<byte> a = At(p0, n), b = At(p1, n);
        for (; x <= n - 32; x += 32) { var h = S(b, x); var l = S(a, x) - ((h + Vector256<short>.One) >> 1); W(a, x, l); W(b, x, h + l); }
        for (; x < n; x += 2) { int h = S1(b, x); int k = x < (n & ~15) ? (short)(h + 1) : h + 1; short l = (short)(S1(a, x) - (k >> 1)); W1(a, x, l); W1(b, x, (short)(h + l)); }
    }

    public void vertical_compose_haar_10bit(PU8 p0, PU8 p1, int width)
    {
        int n = width * 4, x = 0; Span<byte> a = At(p0, n), b = At(p1, n);
        for (; x <= n - 32; x += 32) { var h = I(b, x); var l = I(a, x) - ((h + Vector256<int>.One) >> 1); W(a, x, l); W(b, x, h + l); }
        for (; x < n; x += 4) { int h = I1(b, x); int l = I1(a, x) - ((h + 1) >> 1); W1(a, x, l); W1(b, x, h + l); }
    }

    public void vertical_compose_haar_12bit(PU8 a, PU8 b, int w) => vertical_compose_haar_10bit(a, b, w);

    /// <summary>Interleaves a and b into d at byte 2 * x.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Zip(Span<byte> d, int x, Vector256<short> a, Vector256<short> b)
    {
        W(d, 2 * x, (Vector256.WidenLower(a.AsUInt16()) | (Vector256.WidenLower(b.AsUInt16()) << 16)).AsInt32());
        W(d, 2 * x + 32, (Vector256.WidenUpper(a.AsUInt16()) | (Vector256.WidenUpper(b.AsUInt16()) << 16)).AsInt32());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Zip(Span<byte> d, int x, Vector256<int> a, Vector256<int> b)
    {
        W(d, 2 * x, (Vector256.WidenLower(a.AsUInt32()) | (Vector256.WidenLower(b.AsUInt32()) << 32)).AsInt32());
        W(d, 2 * x + 32, (Vector256.WidenUpper(a.AsUInt32()) | (Vector256.WidenUpper(b.AsUInt32()) << 32)).AsInt32());
    }

    // In all horizontal filters the output overwrites the high band from its start; position 2x never passes w2 + x, so it is read in time.

    public void horizontal_compose_dd97i_8bit(PU8 pb, PU8 pt, int w)
    {
        int w2 = w >> 1, n = w2 * 2; if (w2 == 0) return;
        Span<byte> b = At(pb, w * 2), h = b[n..], t = pt.A.AsSpan(pt.O - 2, n + 6), t0 = t[2..];
        var one = Vector256<short>.One;
        W1(t0, 0, (short)L53.Wrap(S1(h, 0), S1(b, 0), S1(h, 0)));
        int x = 2;
        for (; x <= n - 32; x += 32) W(t0, x, L53.Op(S(h, x - 2), S(b, x), S(h, x)));
        for (; x < n; x += 2) W1(t0, x, (short)L53.Wrap(S1(h, x - 2), S1(b, x), S1(h, x)));
        W1(t, 0, S1(t0, 0)); W1(t0, n, S1(t0, n - 2)); W1(t0, n + 2, S1(t0, n - 2));
        for (x = 0; x <= n - 32; x += 32)
        {
            var m = S(t0, x);
            var o = Tap4(S(t, x), m, S(t0, x + 2), S(t0, x + 4), 4) + S(h, x);
            Zip(b, x, (m + one) >> 1, (o + one) >> 1);
        }
        for (; x < n; x += 2)
        {
            int m = S1(t0, x) + 1, o;
            if (x < (n & ~15)) { m = (short)m; o = (short)(S1(h, x) + Tap4Wrap(S1(t, x), S1(t0, x), S1(t0, x + 2), S1(t0, x + 4), 4) + 1); }
            else o = S1(h, x) + Tap4(S1(t, x), S1(t0, x), S1(t0, x + 2), S1(t0, x + 4), 4) + 1;
            W1(b, 2 * x, (short)(m >> 1)); W1(b, 2 * x + 2, (short)(o >> 1));
        }
    }

    public void horizontal_compose_dd97i_10bit(PU8 pb, PU8 pt, int w)
    {
        int w2 = w >> 1, n = w2 * 4; if (w2 == 0) return;
        Span<byte> b = At(pb, w * 4), h = b[n..], t0 = At(pt, n + 8);
        W1(t0, 0, L53.Op(I1(h, 0), I1(b, 0), I1(h, 0)));
        int x = 4;
        for (; x <= n - 32; x += 32) W(t0, x, L53.Op(I(h, x - 4), I(b, x), I(h, x)));
        for (; x < n; x += 4) W1(t0, x, L53.Op(I1(h, x - 4), I1(b, x), I1(h, x)));
        Dd97High10(b, h, pt, n);
    }

    /// <summary>The second half of the dd97i and dd137i filters: edges, high band, shift and interleave.</summary>
    private static void Dd97High10(Span<byte> b, Span<byte> h, PU8 pt, int n)
    {
        Span<byte> t = pt.A.AsSpan(pt.O - 4, n + 12), t0 = t[4..];
        var one = Vector256<int>.One;
        W1(t, 0, I1(t0, 0)); W1(t0, n, I1(t0, n - 4)); W1(t0, n + 4, I1(t0, n - 4));
        int x = 0;
        for (; x <= n - 32; x += 32)
        {
            var m = I(t0, x);
            var o = Tap4(I(t, x), m, I(t0, x + 4), I(t0, x + 8), 4) + I(h, x);
            Zip(b, x, (m + one) >> 1, (o + one) >> 1);
        }
        for (; x < n; x += 4)
        {
            int o = I1(h, x) + Tap4(I1(t, x), I1(t0, x), I1(t0, x + 4), I1(t0, x + 8), 4);
            W1(b, 2 * x, (I1(t0, x) + 1) >> 1); W1(b, 2 * x + 4, (o + 1) >> 1);
        }
    }

    public void horizontal_compose_dd97i_12bit(PU8 b, PU8 t, int w) => horizontal_compose_dd97i_10bit(b, t, w);

    /// <summary>(a + b + round) >> shift with 32-bit sums</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Mean(Vector256<short> a, Vector256<short> b, int shift)
    {
        var r = Vector256.Create(1 << (shift - 1));
        return Vector256.Narrow((Vector256.WidenLower(a) + Vector256.WidenLower(b) + r) >> shift, (Vector256.WidenUpper(a) + Vector256.WidenUpper(b) + r) >> shift);
    }

    public void horizontal_compose_dirac53i_8bit(PU8 pb, PU8 pt, int w)
    {
        int w2 = w >> 1, n = w2 * 2; if (w2 == 0) return;
        Span<byte> b = At(pb, w * 2), h = b[n..], t = At(pt, n + 2);
        var one = Vector256<short>.One;
        W1(t, 0, (short)L53.Op(S1(h, 0), S1(b, 0), S1(h, 0)));
        int x = 2;
        for (; x <= n - 32; x += 32) W(t, x, S(b, x) - Mean(S(h, x - 2), S(h, x), 2));
        for (; x < n; x += 2) W1(t, x, (short)L53.Op(S1(h, x - 2), S1(b, x), S1(h, x)));
        W1(t, n, S1(t, n - 2));
        // No x86 version: the C code computes in 32 bits.
        for (x = 0; x <= n - 32; x += 32)
        {
            var l = S(t, x); var o = S(h, x) + Mean(l, S(t, x + 2), 1);
            Zip(b, x, (l >> 1) + (l & one), (o >> 1) + (o & one));
        }
        for (; x < n; x += 2)
        {
            short l = S1(t, x), o = (short)H53.Op(l, S1(h, x), S1(t, x + 2));
            W1(b, 2 * x, (short)((l + 1) >> 1)); W1(b, 2 * x + 2, (short)((o + 1) >> 1));
        }
    }

    public void horizontal_compose_dirac53i_10bit(PU8 pb, PU8 pt, int w)
    {
        int w2 = w >> 1, n = w2 * 4; if (w2 == 0) return;
        Span<byte> b = At(pb, w * 4), h = b[n..], t = At(pt, n + 4);
        var one = Vector256<int>.One;
        W1(t, 0, L53.Op(I1(h, 0), I1(b, 0), I1(h, 0)));
        int x = 4;
        for (; x <= n - 32; x += 32) W(t, x, L53.Op(I(h, x - 4), I(b, x), I(h, x)));
        for (; x < n; x += 4) W1(t, x, L53.Op(I1(h, x - 4), I1(b, x), I1(h, x)));
        W1(t, n, I1(t, n - 4));
        for (x = 0; x <= n - 32; x += 32)
        {
            var l = I(t, x);
            Zip(b, x, (l + one) >> 1, (H53.Op(l, I(h, x), I(t, x + 4)) + one) >> 1);
        }
        for (; x < n; x += 4)
        {
            int l = I1(t, x), o = H53.Op(l, I1(h, x), I1(t, x + 4));
            W1(b, 2 * x, (l + 1) >> 1); W1(b, 2 * x + 4, (o + 1) >> 1);
        }
    }

    public void horizontal_compose_dirac53i_12bit(PU8 b, PU8 t, int w) => horizontal_compose_dirac53i_10bit(b, t, w);

    private static void Haar16(PU8 pb, PU8 pt, int w, int shift)
    {
        int n = (w >> 1) * 2, x = 0;
        Span<byte> b = At(pb, w * 2), h = b[n..], t = At(pt, n);
        var one = Vector256<short>.One; var add = Vector256.Create((short)shift);
        for (; x <= n - 32; x += 32) W(t, x, S(b, x) - ((S(h, x) + one) >> 1));
        for (; x < n; x += 2) W1(t, x, (short)(S1(b, x) - ((short)(S1(h, x) + 1) >> 1)));
        for (x = 0; x <= n - 32; x += 32) { var l = S(t, x); Zip(b, x, (l + add) >> shift, (S(h, x) + l + add) >> shift); }
        for (; x < n; x += 2)
        {
            int l = S1(t, x), o = S1(h, x) + l;
            l += shift; o += shift;
            if (x < (n & ~15)) (l, o) = ((short)l, (short)o);
            W1(b, 2 * x, (short)(l >> shift)); W1(b, 2 * x + 2, (short)(o >> shift));
        }
    }

    private static void Haar32(PU8 pb, PU8 pt, int w, int shift)
    {
        int n = (w >> 1) * 4, x = 0;
        Span<byte> b = At(pb, w * 4), h = b[n..], t = At(pt, n);
        var one = Vector256<int>.One; var add = Vector256.Create(shift);
        for (; x <= n - 32; x += 32) W(t, x, I(b, x) - ((I(h, x) + one) >> 1));
        for (; x < n; x += 4) W1(t, x, I1(b, x) - ((I1(h, x) + 1) >> 1));
        for (x = 0; x <= n - 32; x += 32) { var l = I(t, x); Zip(b, x, (l + add) >> shift, (I(h, x) + l + add) >> shift); }
        for (; x < n; x += 4)
        {
            int l = I1(t, x), o = I1(h, x) + l;
            W1(b, 2 * x, (l + shift) >> shift); W1(b, 2 * x + 4, (o + shift) >> shift);
        }
    }

    public void horizontal_compose_haar0i_8bit(PU8 b, PU8 t, int w) => Haar16(b, t, w, 0);
    public void horizontal_compose_haar1i_8bit(PU8 b, PU8 t, int w) => Haar16(b, t, w, 1);
    public void horizontal_compose_haar0i_10bit(PU8 b, PU8 t, int w) => Haar32(b, t, w, 0);
    public void horizontal_compose_haar1i_10bit(PU8 b, PU8 t, int w) => Haar32(b, t, w, 1);
    public void horizontal_compose_haar0i_12bit(PU8 b, PU8 t, int w) => Haar32(b, t, w, 0);
    public void horizontal_compose_haar1i_12bit(PU8 b, PU8 t, int w) => Haar32(b, t, w, 1);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void add_dc(PU16 dst, int dc, int stride, PU8 obmc_weight, int xblen, int yblen)
    {
        ushort v = (ushort)(dc + 128); var vd = Vector128.Create(v);
        for (; yblen > 0; yblen--, dst += stride, obmc_weight += 32)
        {
            Span<byte> d = dst.A.AsSpan(dst.O, xblen * 2); ReadOnlySpan<byte> o = obmc_weight.A.AsSpan(obmc_weight.O, xblen);
            int x = 0;
            for (; x <= xblen - 8; x += 8)
                (Vector128.Create(d.Slice(2 * x, 16)).AsUInt16() + vd * Vector128.WidenLower(Vector128.CreateScalar(Load8(o[x..])).AsByte())).AsByte().CopyTo(d.Slice(2 * x, 16));
            for (; x < xblen; x++) W1(d, 2 * x, (short)(S1(d, 2 * x) + v * o[x]));
        }
    }
}
