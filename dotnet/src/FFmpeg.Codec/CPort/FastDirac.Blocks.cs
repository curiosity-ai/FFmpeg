// Port of libavcodec/diracdec.c, libavcodec/dirac_arith.h and libavcodec/diracdsp.c (LGPL-2.1-or-later).
// Arithmetic decoding of coefficients and motion compensation of blocks, with the state in locals.
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace FFmpeg.Codec.CPort;

internal partial class Dirac
{
    /// <summary>dirac_get_arith_bit with the state in locals of the caller. The refill near the end of the data is out of line.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Bit(DiracArith c, ReadOnlySpan<byte> src, ReadOnlySpan<byte> prob, Span<byte> contexts, int ctx, ref uint low, ref int range, ref int counter, ref int pos)
    {
        Span<byte> p = contexts.Slice(ctx * 2, 2);
        int zero = BinaryPrimitives.ReadUInt16LittleEndian(p);
        int part = (range * zero) >>> 16;
        int bit = low >> 16 >= (uint)part ? 1 : 0, mask = -bit;
        low -= (uint)(part & mask) << 16;
        int r = part + ((range - part - part) & mask);
        BinaryPrimitives.WriteUInt16LittleEndian(p, (ushort)(zero + BinaryPrimitives.ReadInt16LittleEndian(prob.Slice(((zero >> 8) * 2 + bit) * 2, 2))));
        int shift = BitOperations.LeadingZeroCount((uint)(r - 1) | 1) - 17 + ((r - 1) >> 15);
        low <<= shift; range = (ushort)(r << shift); counter += shift;
        if (counter >= 0)
        {
            low += ((uint)(pos + 1) < (uint)src.Length ? BinaryPrimitives.ReadUInt16BigEndian(src.Slice(pos, 2)) : Over(c, src, pos)) << counter;
            pos += 2; counter -= 16;
        }
        return bit;
    }

    /// <summary>Bits after the end are 1.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Over(DiracArith c, ReadOnlySpan<byte> src, int pos)
    {
        if (++c.overread > 4) c.error = AVERROR_INVALIDDATA;
        return pos < src.Length ? (uint)src[pos] << 8 | 0xFF : 0xFFFF;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Get(ReadOnlySpan<byte> s, int x, int size) => size == 2 ? BinaryPrimitives.ReadInt16LittleEndian(s[(x * 2)..]) : BinaryPrimitives.ReadInt32LittleEndian(s[(x * 4)..]);

    public int codeblock(DiracContext s, SubBand b, GetBitContext gb, DiracArith c, int left, int right, int top, int bottom, int blockcnt_one, int is_arith)
    {
        // check for any coded coefficients in this codeblock (18, 19, 20: CTX_ZERO_BLOCK, CTX_DELTA_Q_F, CTX_DELTA_Q_DATA)
        if (blockcnt_one == 0 && (is_arith != 0 ? dirac_get_arith_bit(c, 18) : (int)get_bits1(gb)) != 0) return 0;
        if (s.codeblock_mode != 0 && !(s.old_delta_quant != 0 && blockcnt_one != 0))
        {
            int quant = is_arith != 0 ? dirac_get_arith_int(c, 19, 20) : dirac_get_se_golomb(gb);
            if (quant > INT_MAX - b.quant || b.quant + quant < 0) return AVERROR_INVALIDDATA;
            b.quant += quant;
        }
        if ((uint)b.quant > 115) { b.quant = 0; return AVERROR_INVALIDDATA; }
        int qf = ff_dirac_qscale_tab[b.quant], qo = (s.num_refs == 0 ? ff_dirac_qoffset_intra_tab[b.quant] : ff_dirac_qoffset_inter_tab[b.quant]) + 2;
        int size = b.pshift != 0 ? 4 : 2, n = (right - left) * size;
        if (is_arith != 0)
            return b.pshift != 0 ? ArithBlock4(b, c, left, right, top, bottom, qf, qo) : ArithBlock2(b, c, left, right, top, bottom, qf, qo);

        ReadOnlySpan<byte> data = gb.buffer.A.AsSpan(gb.buffer.O);
        int index = gb.index, limit = Math.Min(gb.size_in_bits - 64, data.Length * 8 - 72);
        for (int y = top; y < bottom; y++)
        {
            if (gb.size_in_bits - index < 1) { gb.index = index; return AVERROR_INVALIDDATA; }
            Span<byte> p = b.ibuf.A.AsSpan(b.ibuf.O + y * b.stride + left * size, n);
            for (int x = 0; x < n; x += size) Put(p[x..], UnpackGolomb(gb, data, ref index, limit, qf, qo), size);
        }
        gb.index = index;
        return 0;
    }

    // One method per size, without the Golomb path: otherwise too many variables compete for registers.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int ArithBlock2(SubBand b, DiracArith c, int left, int right, int top, int bottom, int qf, int qo) => ArithBlock(2, b, c, left, right, top, bottom, qf, qo);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int ArithBlock4(SubBand b, DiracArith c, int left, int right, int top, int bottom, int qf, int qo) => ArithBlock(4, b, c, left, right, top, bottom, qf, qo);

    /// <summary>coeff_unpack_arith_8 and _10 over a block. Constant `size`, inlined into the caller.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ArithBlock(int size, SubBand b, DiracArith c, int left, int right, int top, int bottom, int qf, int qo)
    {
        if (c.error != 0 || right <= left) return top < bottom ? c.error : 0;
        int orientation = b.orientation;
        uint low = c.low;
        int range = c.range, counter = c.counter, pos = c.bytestream.O;
        ReadOnlySpan<byte> src = c.bytestream.A.AsSpan(0, c.bytestream_end.O), prob = ff_dirac_prob_branchless.A.AsSpan(ff_dirac_prob_branchless.O, 1024), next = ff_dirac_next_ctx;
        Span<byte> contexts = c.contexts.A.AsSpan(c.contexts.O, 44);
        for (int y = top; y < bottom && c.error == 0; y++)
        {
            // Element x of the row is at x + 1; the row above lies one stride before (the buffer has a margin).
            Span<byte> row = b.ibuf.A.AsSpan(b.ibuf.O + y * b.stride - size, (right + 1) * size);
            ReadOnlySpan<byte> up = b.ibuf.A.AsSpan(b.ibuf.O + (y - 1) * b.stride - size, (right + 1) * size);
            ReadOnlySpan<byte> parent = b.parent == null ? default : b.parent.ibuf.A.AsSpan(b.parent.ibuf.O + b.parent.stride * (y >> 1), ((right - 1) / 2 + 1) * size);
            int w = left == 0 ? 0 : Get(row, left, size), nw = left == 0 ? 0 : Get(up, left, size);
            for (int x = left; x < right; x++)
            {
                int n = Get(up, x + 1, size);
                int ctx = (w | n | nw) == 0 ? CTX_ZPZN_F1 + 1 : CTX_ZPZN_F1;
                if (!parent.IsEmpty && Get(parent, x >> 1, size) != 0) ctx += 2;
                uint v = 1;
                while (Bit(c, src, prob, contexts, ctx, ref low, ref range, ref counter, ref pos) == 0)
                {
                    if (v >= 0x40000000) { c.error = AVERROR_INVALIDDATA; v = 0; break; }
                    v = v * 2 + (uint)Bit(c, src, prob, contexts, CTX_COEFF_DATA, ref low, ref range, ref counter, ref pos);
                    ctx = next[ctx];
                }
                if (--v != 0)
                {
                    int pred = orientation == subband_hl ? n : orientation == subband_lh ? w : 0;
                    v = (v * (uint)qf + (uint)qo) >> 2;
                    int sign = Bit(c, src, prob, contexts, CTX_SIGN_ZERO + Math.Sign(pred), ref low, ref range, ref counter, ref pos);
                    v = (v ^ (uint)-sign) + (uint)sign;
                }
                w = size == 2 ? (short)v : (int)v; nw = n;
                Put(row[((x + 1) * size)..], w, size);
            }
        }
        c.low = low; c.range = (ushort)range; c.counter = (short)counter;
        c.bytestream.O = Math.Min(pos, c.bytestream_end.O);
        return c.error;
    }

    // ---- motion compensation ----

    /// <summary>Pointers of up to four planes, on the stack (arrays of pointers cost a write barrier per element).</summary>
    private ref struct Planes { public PU8 A, B, C, D; public ReadOnlySpan<byte> W; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void block_mc(DiracContext s, DiracBlock block, PU16 mctmp, PU8 obmc_weight, int plane, int dstx, int dsty)
    {
        Plane p = s.plane[plane];
        int stride = (int)p.stride, w = p.xblen > 16 ? 32 : p.xblen > 8 ? 16 : 8, h = p.yblen;
        int r = block.@ref & 3;
        PU8 tmp = s.mcscratch;
        if (r == 0) { add_dc(mctmp, block.u.dc[plane], stride, obmc_weight, p.xblen, h); return; }
        Planes src = default;
        int op = Subpel(s, p, block, ref src, dstx, dsty, r == 2 ? 1 : 0, plane);
        Pixels(op, w, tmp, src, stride, h, false);
        if (r < 3)
        {
            if (s.weight_func != null) s.weight_func(tmp, stride, (int)s.weight_log2denom, s.weight.V + s.weight[1], h);
        }
        else
        {
            op = Subpel(s, p, block, ref src, dstx, dsty, 1, plane);
            if (s.biweight_func != null)
            {
                Pixels(op, w, tmp + 32, src, stride, h, false);
                s.biweight_func(tmp, tmp + 32, stride, (int)s.weight_log2denom, s.weight.V, s.weight[1], h);
            }
            else Pixels(op, w, tmp, src, stride, h, true);
        }
        Obmc(w, mctmp, tmp, stride, obmc_weight, h);
    }

    /// <summary>mc_subpel: 0 = one plane, 1 = two, 2 = four, 3 = four with weights.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int Subpel(DiracContext s, Plane p, DiracBlock block, ref Planes src, int x, int y, int r, int plane)
    {
        SPtr<PU8> hpel = s.ref_pics[r].hpel + plane * 4;
        PS16 mv = block.u.mv;
        int motion_x = mv[r * 2], motion_y = mv[r * 2 + 1], precision = (int)s.mv_precision, stride = (int)p.stride;
        if (plane != 0) { motion_x >>= s.chroma_x_shift; motion_y >>= s.chroma_y_shift; }
        int mask = (1 << precision) - 1;
        int mx = (motion_x & mask) << (3 - precision), my = (motion_y & mask) << (3 - precision);
        x += motion_x >> precision; y += motion_y >> precision;
        int off = y * stride + x, planes, epel = (mx | my) & 1;
        if (((mx | my) & 3) == 0)
        {
            planes = 1;
            src.A = hpel[(my >> 1) + (mx >> 2)] + off;
        }
        else
        {
            planes = 4;
            src.A = hpel[0] + off; src.B = hpel[1] + off; src.C = hpel[2] + off; src.D = hpel[3] + off;
            // Interpolating in the right/bottom halves: the edge changes for half of the pixels.
            if (mx > 4) { src.A.O++; src.C.O++; x++; }
            if (my > 4) { src.A.O += stride; src.B.O += stride; y++; }
            // The planes are F H / V C.
            if (epel == 0)
            {
                // Only two planes are needed if one of mx and my is a half position.
                if ((mx & 3) == 0)
                {
                    if (mx == 0) src.B = src.C; else src.A = src.D;
                    planes = 2;
                }
                else if ((my & 3) == 0)
                {
                    if (my >> 1 != 0) { src.A = src.C; src.B = src.D; }
                    planes = 2;
                }
            }
            else
            {
                // Order them so that the weights work.
                if (mx > 4) { (src.A, src.B) = (src.B, src.A); (src.C, src.D) = (src.D, src.C); }
                if (my > 4) { (src.A, src.C) = (src.C, src.A); (src.B, src.D) = (src.D, src.B); }
                src.W = epel_weights.A.AsSpan(epel_weights.O + (my & 3) * 16 + (mx & 3) * 4, 4);
            }
        }
        if (x + p.xblen > p.width + EDGE_WIDTH / 2 || y + p.yblen > p.height + EDGE_WIDTH / 2 || x < 0 || y < 0)
        {
            Edge(s, p, ref src.A, 0, x, y);
            if (planes > 1) Edge(s, p, ref src.B, 1, x, y);
            if (planes > 2) { Edge(s, p, ref src.C, 2, x, y); Edge(s, p, ref src.D, 3, x, y); }
        }
        return (planes >> 1) + epel;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Edge(DiracContext s, Plane p, ref PU8 src, int i, int x, int y)
    {
        PU8 buf = s.edge_emu_buffer[i];
        s.vdsp.emulated_edge_mc(buf, src, p.stride, p.stride, p.xblen, p.yblen, x, y, p.width + EDGE_WIDTH / 2, p.height + EDGE_WIDTH / 2);
        src = buf;
    }

    /// <summary>{put,avg}_dirac_pixels{8,16,32}{,_l2,_l4,_bilinear}</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Pixels(int op, int w, PU8 dst, in Planes src, int stride, int h, bool avg)
    {
        // One bounds check per plane, then slices of a row.
        int n = (h - 1) * stride + w;
        Span<byte> d = dst.A.AsSpan(dst.O, n); ReadOnlySpan<byte> a = src.A.A.AsSpan(src.A.O, n);
        ReadOnlySpan<byte> b = op == 0 ? default : src.B.A.AsSpan(src.B.O, n);
        if (op <= 1)
        {
            if (w == 8)
            {
                if (op == 0 && !avg) for (int y = 0; y < n; y += stride) Bytes8(d[y..], Load8(a[y..]));
                else if (op == 0) for (int y = 0; y < n; y += stride) Bytes8(d[y..], Mean8(Load8(a[y..]), Load8(d[y..])));
                else if (!avg) for (int y = 0; y < n; y += stride) Bytes8(d[y..], Mean8(Load8(a[y..]), Load8(b[y..])));
                else for (int y = 0; y < n; y += stride) Bytes8(d[y..], Mean8(Mean8(Load8(a[y..]), Load8(b[y..])), Load8(d[y..])));
                return;
            }
            for (int x = 0; x < w; x += 16)
            {
                if (op == 0 && !avg) for (int y = x; y < n; y += stride) Vector128.Create(a.Slice(y, 16)).CopyTo(d.Slice(y, 16));
                else if (op == 0) for (int y = x; y < n; y += stride) Mean(Vector128.Create(a.Slice(y, 16)), Vector128.Create(d.Slice(y, 16))).CopyTo(d.Slice(y, 16));
                else if (!avg) for (int y = x; y < n; y += stride) Mean(Vector128.Create(a.Slice(y, 16)), Vector128.Create(b.Slice(y, 16))).CopyTo(d.Slice(y, 16));
                else for (int y = x; y < n; y += stride) Mean(Mean(Vector128.Create(a.Slice(y, 16)), Vector128.Create(b.Slice(y, 16))), Vector128.Create(d.Slice(y, 16))).CopyTo(d.Slice(y, 16));
            }
            return;
        }
        ReadOnlySpan<byte> c = src.C.A.AsSpan(src.C.O, n), e = src.D.A.AsSpan(src.D.O, n);
        // Plain averages of four are weights of 4 with the same rounding: (4s + 8) >> 4 == (s + 2) >> 2.
        var (wa, wb, wc, we) = op == 3 ? (src.W[0], src.W[1], src.W[2], src.W[3]) : ((byte)4, (byte)4, (byte)4, (byte)4);
        if (Avx2.IsSupported && w > 8)
        {
            var ab = Vector256.Create((short)(wa | wb << 8)).AsSByte(); var ce = Vector256.Create((short)(wc | we << 8)).AsSByte(); var half = Vector256.Create((short)8);
            for (int y = 0; y < n; y += stride)
                for (int x = y; x < y + w; x += 16)
                {
                    var v = (Avx2.MultiplyAddAdjacent(Pair16(a, b, x), ab) + Avx2.MultiplyAddAdjacent(Pair16(c, e, x), ce) + half) >>> 4;
                    var o = Sse2.PackUnsignedSaturate(v.GetLower(), v.GetUpper());
                    if (avg) o = Sse2.Average(o, Vector128.Create(d.Slice(x, 16)));
                    o.CopyTo(d.Slice(x, 16));
                }
            return;
        }
        if (Ssse3.IsSupported)
        {
            // pmaddubsw on pairs of planes
            var ab = Vector128.Create((short)(wa | wb << 8)).AsSByte(); var ce = Vector128.Create((short)(wc | we << 8)).AsSByte(); var half = Vector128.Create((short)8);
            for (int y = 0; y < n; y += stride)
                for (int x = y; x < y + w; x += 8)
                {
                    var v = (Ssse3.MultiplyAddAdjacent(Pair(a, b, x), ab) + Ssse3.MultiplyAddAdjacent(Pair(c, e, x), ce) + half) >>> 4;
                    ulong o = Sse2.PackUnsignedSaturate(v, v).AsUInt64().ToScalar();
                    Bytes8(d[x..], avg ? Average(Load8(d[x..]), o) : o);
                }
            return;
        }
        if (w == 8)
        {
            Vector128<ushort> va = Vector128.Create((ushort)wa), vb = Vector128.Create((ushort)wb), vc = Vector128.Create((ushort)wc), ve = Vector128.Create((ushort)we), r = Vector128.Create((ushort)8);
            for (int y = 0; y < n; y += stride)
            {
                var v = (Wide(a[y..]) * va + Wide(b[y..]) * vb + Wide(c[y..]) * vc + Wide(e[y..]) * ve + r) >>> 4;
                ulong o = Vector128.Narrow(v, v).AsUInt64().ToScalar();
                Bytes8(d[y..], avg ? Average(Load8(d[y..]), o) : o);
            }
            return;
        }
        {
            Vector256<ushort> va = Vector256.Create((ushort)wa), vb = Vector256.Create((ushort)wb), vc = Vector256.Create((ushort)wc), ve = Vector256.Create((ushort)we), r = Vector256.Create((ushort)8);
            for (int y = 0; y < n; y += stride)
                for (int x = y; x < y + w; x += 16)
                {
                    var v = (Wide16(a, x) * va + Wide16(b, x) * vb + Wide16(c, x) * vc + Wide16(e, x) * ve + r) >>> 4;
                    if (avg) v = (v + Wide16(d, x) + Vector256<ushort>.One) >>> 1;
                    Vector128.Narrow(v.GetLower(), v.GetUpper()).CopyTo(d.Slice(x, 16));
                }
        }
    }

    /// <summary>(a + b + 1) >> 1</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Mean(Vector128<byte> a, Vector128<byte> b)
        => Sse2.IsSupported ? Sse2.Average(a, b) : (a | b) - (((a ^ b).AsUInt64() >>> 1).AsByte() & Vector128.Create((byte)0x7F));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Mean8(ulong a, ulong b) => Sse2.IsSupported ? Sse2.Average(Vector128.CreateScalar(a).AsByte(), Vector128.CreateScalar(b).AsByte()).AsUInt64().ToScalar() : Average(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Pair(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int o) => Sse2.UnpackLow(Vector128.CreateScalar(Load8(a[o..])).AsByte(), Vector128.CreateScalar(Load8(b[o..])).AsByte());
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Pair16(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int o)
    {
        var x = Vector128.Create(a.Slice(o, 16)); var y = Vector128.Create(b.Slice(o, 16));
        return Vector256.Create(Sse2.UnpackLow(x, y), Sse2.UnpackHigh(x, y));
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Wide(ReadOnlySpan<byte> s) => Vector128.WidenLower(Vector128.CreateScalar(Load8(s)).AsByte());
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> Wide16(ReadOnlySpan<byte> s, int o) => Vector256.WidenLower(Vector128.Create(s.Slice(o, 16)).ToVector256());
}
