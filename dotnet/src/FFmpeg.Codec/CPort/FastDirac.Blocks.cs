// Port of libavcodec/diracdec.c, libavcodec/dirac_arith.h and libavcodec/diracdsp.c (LGPL-2.1-or-later).
// Arithmetic decoding of coefficients and motion compensation of blocks, with the state in locals.
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace FFmpeg.Codec.CPort;

public partial class Dirac
{
    /// <summary>DiracArith on the stack.</summary>
    private ref struct Arith
    {
        public uint Low;
        public int Range, Counter, Pos, End;
        public ReadOnlySpan<byte> Src, Prob, Next;
        public Span<byte> Ctx;
        private readonly DiracArith _c;

        public Arith(DiracArith c, PS16 prob)
        {
            _c = c;
            (Low, Range, Counter) = (c.low, c.range, c.counter);
            Src = c.bytestream.A; Pos = c.bytestream.O; End = c.bytestream_end.O;
            Prob = prob.A.AsSpan(prob.O, 1024); Next = ff_dirac_next_ctx;
            Ctx = c.contexts.A.AsSpan(c.contexts.O, 44);
        }

        public readonly void Save()
        {
            _c.low = Low; _c.range = (ushort)Range; _c.counter = (short)Counter;
            _c.bytestream.O = Pos;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Bit(int ctx)
        {
            Span<byte> p = Ctx.Slice(ctx * 2, 2);
            int prob = BinaryPrimitives.ReadUInt16LittleEndian(p);
            int part = (Range * prob) >>> 16;
            int bit = Low >> 16 >= (uint)part ? 1 : 0;
            int mask = -bit;
            Low -= (uint)(part << 16 & mask);
            int range = part + ((Range - part - part) & mask);
            BinaryPrimitives.WriteUInt16LittleEndian(p, (ushort)(prob + BinaryPrimitives.ReadInt16LittleEndian(Prob.Slice(((prob >> 8) * 2 + bit) * 2, 2))));
            int shift = 14 - (31 - BitOperations.LeadingZeroCount((uint)(range - 1 | 1))) + ((range - 1) >> 15);
            Low <<= shift; Range = (ushort)(range << shift); Counter += shift;
            if (Counter >= 0) Refill();
            return bit;
        }

        private void Refill()
        {
            uint v;
            if (Pos + 2 <= End) { v = BinaryPrimitives.ReadUInt16BigEndian(Src[Pos..]); Pos += 2; }
            else
            {
                // Bits after the end are 1.
                v = Pos < End ? (uint)Src[Pos] << 8 | 0xFF : 0xFFFF;
                Pos = End;
                if (++_c.overread > 4) _c.error = AVERROR_INVALIDDATA;
            }
            Low += v << Counter;
            Counter -= 16;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint UInt(int follow, int data)
        {
            if (Bit(follow) != 0) return 0;
            return Long(follow, data);
        }

        private uint Long(int follow, int data)
        {
            uint ret = 1;
            do
            {
                if (ret >= 0x40000000) { _c.error = AVERROR_INVALIDDATA; return unchecked((uint)-1); }
                ret = ret * 2 + (uint)Bit(data);
                follow = Next[follow];
            } while (Bit(follow) == 0);
            return ret - 1;
        }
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
            return b.pshift != 0 ? ArithBlock(4, b, c, left, right, top, bottom, qf, qo) : ArithBlock(2, b, c, left, right, top, bottom, qf, qo);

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

    /// <summary>coeff_unpack_arith_8 and _10 over a block. Constant `size`, inlined into the caller.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ArithBlock(int size, SubBand b, DiracArith c, int left, int right, int top, int bottom, int qf, int qo)
    {
        if (c.error != 0 || right <= left) return top < bottom ? c.error : 0;
        int orientation = b.orientation;
        var a = new Arith(c, ff_dirac_prob_branchless);
        for (int y = top; y < bottom; y++)
        {
            if (c.error != 0) { a.Save(); return c.error; }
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
                uint v = a.UInt(ctx, CTX_COEFF_DATA);
                if (v != 0)
                {
                    int pred = orientation == subband_hl ? n : orientation == subband_lh ? w : 0;
                    v = (v * (uint)qf + (uint)qo) >> 2;
                    int sign = a.Bit(CTX_SIGN_ZERO + Math.Sign(pred));
                    v = (v ^ (uint)-sign) + (uint)sign;
                }
                w = size == 2 ? (short)v : (int)v; nw = n;
                Put(row[((x + 1) * size)..], w, size);
            }
        }
        a.Save();
        return 0;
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
        if (op == 0)
        {
            for (int y = 0; y < n; y += stride)
                for (int x = y; x < y + w; x += 8)
                {
                    ulong v = Load8(a[x..]);
                    Bytes8(d[x..], avg ? Average(Load8(d[x..]), v) : v);
                }
            return;
        }
        ReadOnlySpan<byte> b = src.B.A.AsSpan(src.B.O, n);
        if (op == 1)
        {
            for (int y = 0; y < n; y += stride)
                for (int x = y; x < y + w; x += 8)
                {
                    ulong v = Average(Load8(a[x..]), Load8(b[x..]));
                    Bytes8(d[x..], avg ? Average(Load8(d[x..]), v) : v);
                }
            return;
        }
        ReadOnlySpan<byte> c = src.C.A.AsSpan(src.C.O, n), e = src.D.A.AsSpan(src.D.O, n);
        // Plain averages of four are weights of 4 with the same rounding: (4s + 8) >> 4 == (s + 2) >> 2.
        var (wa, wb, wc, we) = op == 3 ? (src.W[0], src.W[1], src.W[2], src.W[3]) : ((byte)4, (byte)4, (byte)4, (byte)4);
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Wide(ReadOnlySpan<byte> s) => Vector128.WidenLower(Vector128.CreateScalar(Load8(s)).AsByte());
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> Wide16(ReadOnlySpan<byte> s, int o) => Vector256.WidenLower(Vector128.Create(s.Slice(o, 16)).ToVector256());
}
