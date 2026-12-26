// Port of libavcodec/jpeglsenc.c, jpegls.h and magicyuvenc.c (LGPL-2.1-or-later).
// Hand-written replacements of the machine-translated functions (see tools/c2cs/modules_images.py).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.CPort;

internal partial class JpegLsEnc
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int R(ReadOnlySpan<byte> s, int i) => BinaryPrimitives.ReadInt32LittleEndian(s.Slice(i * 4, 4));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void W(Span<byte> s, int i, int v) => BinaryPrimitives.WriteInt32LittleEndian(s.Slice(i * 4, 4), v);

    private readonly sbyte[] _quant = new sbyte[512];
    private (int, int, int) _quantFor;

    public void ls_encode_line(JLSState state, PutBitContext pb, PU8 tmp, PU8 @in, int last2, int w, int stride, int comp, int bits)
    {
        if (bits != 8 || state.near != 0) ls_encode_line_c(state, pb, tmp, @in, last2, w, stride, comp, bits);
        else if (w > 0) Lossless8(state, pb, tmp.A.AsSpan(tmp.O, w), @in.A.AsSpan(@in.O, w), last2, stride, comp);
    }

    /// <summary>ls_encode_line for 8-bit samples without loss: `last` holds the line above and becomes this line.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Lossless8(JLSState state, PutBitContext pb, Span<byte> last, ReadOnlySpan<byte> src, int rc, int stride, int comp)
    {
        if (_quantFor != (state.T1, state.T2, state.T3))
        {
            _quantFor = (state.T1, state.T2, state.T3);
            for (int i = 0; i < 512; i++) _quant[i] = (sbyte)ff_jpegls_quantize(state, i - 256);
        }
        ReadOnlySpan<sbyte> quant = _quant.AsSpan(0, 512);
        Span<byte> sa = state.A.A.AsSpan(state.A.O, 367 * 4), sb = state.B.A.AsSpan(state.B.O, 367 * 4), sn = state.N.A.AsSpan(state.N.O, 367 * 4), sc = state.C.A.AsSpan(state.C.O, 365 * 4);
        int range = state.range, limit = state.limit, qbpp = state.qbpp, reset = state.reset, maxval = state.maxval, w = src.Length;
        var put = new FastPut(pb);
        int ra = last[0];
        for (int x = 0; (uint)x < (uint)last.Length && (uint)x < (uint)src.Length; x += stride)
        {
            int rb = last[x], rd = (uint)(x + stride) < (uint)last.Length ? last[x + stride] : rb;
            int d0 = rd - rb, d1 = rb - rc, d2 = rc - ra;
            if ((d0 | d1 | d2) == 0)
            {
                put.Store(pb);
                x = Run(state, pb, last, src, x, stride, comp, ref ra, ref rb);
                put = new FastPut(pb);
                if (x >= w) return;
                rc = rb;
                continue;
            }
            int q = quant[d0 + 256 & 511] * 81 + quant[d1 + 256 & 511] * 9 + quant[d2 + 256 & 511];
            int sign = q >> 31; // the context is mirrored for negative values
            q = (q ^ sign) - sign;
            int grad = ra + rb - rc, min = Math.Min(ra, rb), max = Math.Max(ra, rb);
            int pred = Math.Max(min, Math.Min(max, grad)), c = R(sc, q);
            pred = Math.Clamp(pred + ((c ^ sign) - sign), 0, maxval);
            ra = src[x];
            last[x] = (byte)ra;
            int err = ((ra - pred) ^ sign) - sign;

            // ls_encode_regular
            int a = R(sa, q), b = R(sb, q), n = R(sn, q), k = 0;
            while (n << k < a) k++;
            int map = k == 0 && 2 * b <= -n ? 1 : 0;
            if (err < 0) err += range;
            int val;
            if (err >= (range + 1) >> 1) { err -= range; val = 2 * Math.Abs(err) - 1 - map; }
            else val = 2 * err + map;
            int e = (val >> k) + 1;
            if (e < limit && e + k <= 31) put.Put(e + k, 1u << k | (uint)val & (1u << k) - 1);
            else { put.Store(pb); set_ur_golomb_jpegls(pb, val, k, limit, qbpp); put = new FastPut(pb); }

            // ff_jpegls_update_state_regular
            a += Math.Abs(err); b += err;
            if (n == reset) { a >>= 1; b >>= 1; n >>= 1; }
            n++;
            if (b <= -n) { b = Math.Max(b + n, 1 - n); if (c > -128) W(sc, q, c - 1); }
            else if (b > 0) { b = Math.Min(b - n, 0); if (c < 127) W(sc, q, c + 1); }
            W(sa, q, a); W(sb, q, b); W(sn, q, n);
            rc = rb;
        }
        put.Store(pb);
    }

    /// <summary>Run mode. Returns the position of the sample that ended the run (already coded), or a position behind the line.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int Run(JLSState state, PutBitContext pb, Span<byte> last, ReadOnlySpan<byte> src, int x, int stride, int comp, ref int ra, ref int rb)
    {
        int run = 0;
        for (; x < src.Length && src[x] == ra; x += stride, run++) last[x] = (byte)ra;
        ls_encode_run(state, pb, run, comp, x < src.Length ? 1 : 0);
        if (x >= src.Length) return x;
        rb = last[x];
        int type = ra == rb ? 1 : 0, err = src[x] - rb;
        if (type == 0 && ra > rb) err = -err;
        ra = src[x];
        last[x] = (byte)ra;
        if (err < 0) err += state.range;
        if (err >= (state.range + 1) >> 1) err -= state.range;
        ls_encode_runterm(state, pb, type, err, ff_log2_run[state.run_index[comp]]);
        if (state.run_index[comp] > 0) state.run_index[comp]--;
        return x;
    }
}

internal partial class MagicYuvEnc
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> V(ReadOnlySpan<byte> s, int o) => Vector256.Create(s.Slice(o, 32));

    /// <summary>A row minus its left neighbours; the value before the first is `prev`.</summary>
    private static void Left(Span<byte> d, ReadOnlySpan<byte> s, byte prev)
    {
        if (s.Length == 0) return;
        d = d[..s.Length];
        d[0] = (byte)(s[0] - prev);
        int x = 1;
        for (; x <= s.Length - 32; x += 32) (V(s, x) - V(s, x - 1)).CopyTo(d[x..]);
        for (; x < s.Length; x++) d[x] = (byte)(s[x] - s[x - 1]);
    }

    public void left_predict(MagicYUVContext s, PU8 src, PU8 dst, long stride, int width, int height)
    {
        for (int y = 0; y < height; y++, src += (int)stride, dst += width)
            Left(dst.Bytes(width), src.Bytes(width), y == 0 ? (byte)0 : src[(int)-stride]);
    }

    public void gradient_predict(MagicYUVContext s, PU8 src, PU8 dst, long stride, int width, int height)
    {
        Left(dst.Bytes(width), src.Bytes(width), 0);
        for (int y = 1; y < height; y++)
        {
            src += (int)stride; dst += width;
            ReadOnlySpan<byte> c = src.Bytes(width), t = (src - (int)stride).Bytes(width);
            var d = dst.Bytes(width);
            if (width == 0) continue;
            d[0] = (byte)(c[0] - t[0]);
            int x = 1;
            for (; x <= width - 32; x += 32) (V(c, x) - V(t, x) - V(c, x - 1) + V(t, x - 1)).CopyTo(d[x..]);
            for (; x < width; x++) d[x] = (byte)(c[x] - t[x] - c[x - 1] + t[x - 1]);
        }
    }

    public void median_predict(MagicYUVContext s, PU8 src, PU8 dst, long stride, int width, int height)
    {
        Left(dst.Bytes(width), src.Bytes(width), 0);
        for (int y = 1; y < height; y++)
        {
            src += (int)stride; dst += width;
            ReadOnlySpan<byte> c = src.Bytes(width), t = (src - (int)stride).Bytes(width);
            var d = dst.Bytes(width);
            if (width == 0) continue;
            // left and top left start with the sample above: the prediction is that sample
            d[0] = (byte)(c[0] - t[0]);
            int x = 1;
            for (; x <= width - 32; x += 32)
            {
                var l = V(c, x - 1); var a = V(t, x); var g = l + a - V(t, x - 1);
                (V(c, x) - Vector256.Max(Vector256.Min(l, a), Vector256.Min(Vector256.Max(l, a), g))).CopyTo(d[x..]);
            }
            for (; x < width; x++)
            {
                byte l = c[x - 1], a = t[x], g = (byte)(l + a - t[x - 1]);
                d[x] = (byte)(c[x] - Math.Max(Math.Min(l, a), Math.Min(Math.Max(l, a), g)));
            }
        }
    }

    public void count_usage(PU8 src, int width, int height, PS64 counts)
    {
        // four tables: runs of one value do not wait for the last store
        Span<int> n = stackalloc int[1024];
        n.Clear();
        Span<int> n0 = n[..256], n1 = n.Slice(256, 256), n2 = n.Slice(512, 256), n3 = n.Slice(768, 256);
        ReadOnlySpan<byte> s = src.Bytes(width * height);
        for (; s.Length >= 4; s = s[4..])
        {
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(s);
            n0[(byte)v]++; n1[(byte)(v >> 8)]++; n2[(byte)(v >> 16)]++; n3[(int)(v >> 24)]++;
        }
        foreach (byte b in s) n0[b]++;
        for (int i = 0; i < 256; i++) counts[i] += n0[i] + n1[i] + n2[i] + n3[i];
    }

    public void encode_plane_slice(PU8 src, PU8 dst, uint dst_size, int width, int height, SPtr<HuffEntry> he, int prediction)
    {
        Span<ulong> codes = stackalloc ulong[256]; // length and code
        for (int i = 0; i < codes.Length; i++) { var h = he[i]; codes[i] = (ulong)h.len << 32 | h.code; }
        // ReadOnlySpan: no bounds checks with byte indices
        ReadOnlySpan<ulong> table = codes[..256];
        Span<byte> d = dst.Bytes((int)dst_size);
        d[0] = 0; d[1] = (byte)prediction;
        int p = 2, have = 0;
        ulong acc = 0;
        // Codes have at most 32 bits; the bits are kept at the bottom of acc.
        foreach (byte v in src.Bytes(width * height))
        {
            ulong c = table[v];
            int len = (int)(c >> 32);
            acc = acc << len | (uint)c;
            have += len;
            if (have >= 32)
            {
                have -= 32;
                if (p + 4 <= d.Length) BinaryPrimitives.WriteUInt32BigEndian(d.Slice(p, 4), (uint)(acc >> have));
                p += 4;
            }
        }
        for (; have > 0; have -= 8, p++)
            if (p < d.Length) d[p] = (byte)(have >= 8 ? acc >> (have - 8) : acc << (8 - have));
    }
}
