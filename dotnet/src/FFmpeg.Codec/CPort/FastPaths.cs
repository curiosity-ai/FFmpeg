// Port of inner loops of libavcodec/{cscd,dxtory,aura,012v,idcinvideo,escape130,aic,ivi_dsp}.c (LGPL-2.1-or-later).
// Hand-written replacements for translated loops that the C compiler vectorises.
using System.Buffers.Binary;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace FFmpeg.Codec.CPort;

internal partial class CamStudio
{
    public void add_frame_default(AVFrame f, PU8 src, int linelen, int height)
    {
        int stride = linelen + 3 & ~3, ls = f.linesize.V;
        var dst = f.data.V;
        for (int y = 0; y < height; y++)
        {
            var d = dst.A.AsSpan(dst.O + (height - 1 - y) * ls, linelen);
            TensorPrimitives.Add(d, new ReadOnlySpan<byte>(src.A, src.O + y * stride, linelen), d);
        }
    }
}

internal partial class Dxtory
{
    /// <summary>One pair of lines, six bytes for every 2x2 pixels.</summary>
    public static void row420(PU8 y1, PU8 y2, PU8 u, PU8 v, PU8 src, int width)
    {
        int n = width >> 1;
        var s = new ReadOnlySpan<byte>(src.A, src.O, n * 6);
        Span<byte> a = y1.Bytes(n * 2), b = y2.Bytes(n * 2), cu = u.Bytes(n), cv = v.Bytes(n);
        for (int i = 0; i < cu.Length && i < cv.Length; i++, s = s[6..])
        {
            ulong t = BinaryPrimitives.ReadUInt32LittleEndian(s);
            BinaryPrimitives.WriteUInt16LittleEndian(a[(i * 2)..], (ushort)t);
            BinaryPrimitives.WriteUInt16LittleEndian(b[(i * 2)..], (ushort)(t >> 16));
            cu[i] = (byte)(s[4] ^ 0x80);
            cv[i] = (byte)(s[5] ^ 0x80);
        }
    }
}

internal partial class Aura
{
    /// <summary>The pixel groups behind the first one of a line.</summary>
    public static void row(PU8 y, PU8 u, PU8 v, PU8 src, PS8 table, int n)
    {
        if (n <= 0) return;
        var t = new ReadOnlySpan<byte>(table.A, table.O, 16);
        var s = new ReadOnlySpan<byte>(src.A, src.O, n * 2);
        Span<byte> dy = y.Bytes(n * 2), du = u.Bytes(n), dv = v.Bytes(n);
        byte py = y.A[y.O - 1], pu = u.A[u.O - 1], pv = v.A[v.O - 1];
        for (int i = 0; i < du.Length && i < dv.Length; i++)
        {
            int a = s[i * 2], b = s[i * 2 + 1];
            du[i] = pu = (byte)(pu + t[a >> 4]);
            dy[i * 2] = py = (byte)(py + t[a & 15]);
            dv[i] = pv = (byte)(pv + t[b >> 4]);
            dy[i * 2 + 1] = py = (byte)(py + t[b & 15]);
        }
    }
}

internal partial class C012v
{
    /// <summary>n whole groups of six pixels in 16 bytes.</summary>
    public static void groups(PU16 y, PU16 u, PU16 v, PU8 src, int n)
    {
        if (n <= 0) return;
        Span<byte> dy = new(y.A, y.O, n * 12), du = new(u.A, u.O, n * 6), dv = new(v.A, v.O, n * 6);
        var s = new ReadOnlySpan<byte>(src.A, src.O, n * 16);
        for (; s.Length >= 16; s = s[16..], dy = dy[12..], du = du[6..], dv = dv[6..])
        {
            uint a = BinaryPrimitives.ReadUInt32LittleEndian(s), b = BinaryPrimitives.ReadUInt32LittleEndian(s[4..]);
            uint c = BinaryPrimitives.ReadUInt32LittleEndian(s[8..]), d = BinaryPrimitives.ReadUInt32LittleEndian(s[12..]);
            BinaryPrimitives.WriteUInt64LittleEndian(dy, a >> 4 & 0xFFC0 | (b << 6 & 0xFFC0) << 16 | (ulong)(b >> 14 & 0xFFC0) << 32 | (ulong)(c >> 4 & 0xFFC0) << 48);
            BinaryPrimitives.WriteUInt32LittleEndian(dy[8..], d << 6 & 0xFFC0 | (d >> 14 & 0xFFC0) << 16);
            BinaryPrimitives.WriteUInt32LittleEndian(du, a << 6 & 0xFFC0 | (b >> 4 & 0xFFC0) << 16);
            BinaryPrimitives.WriteUInt16LittleEndian(du[4..], (ushort)(c >> 14 & 0xFFC0));
            BinaryPrimitives.WriteUInt32LittleEndian(dv, a >> 14 & 0xFFC0 | (c << 6 & 0xFFC0) << 16);
            BinaryPrimitives.WriteUInt16LittleEndian(dv[4..], (ushort)(d >> 4 & 0xFFC0));
        }
    }
}

internal partial class Idcin
{
    /// <summary>The 256 trees flattened: child = [tree &lt;&lt; 10 | node &lt;&lt; 1 | bit].</summary>
    private ushort[]? _flat;

    public int idcin_decode_vlcs(IdcinContext s, AVFrame frame)
    {
        if (_flat is null)
        {
            _flat = new ushort[256 << 10];
            for (int i = 0; i < 256 << 9; i++)
            {
                var c = s.huff_nodes[i].children;
                (_flat[i * 2], _flat[i * 2 + 1]) = ((ushort)c[0], (ushort)c[1]);
            }
        }
        var flat = _flat;
        Span<int> roots = stackalloc int[256];
        for (int i = 0; i < 256; i++) roots[i] = s.num_huff_nodes[i];
        var src = s.size > 0 ? new ReadOnlySpan<byte>(s.buf.A, s.buf.O, s.size) : default;
        int prev = 0, pos = 0, left = 0, v = 0, w = s.avctx.width, h = s.avctx.height, ls = frame.linesize.V;
        var data = frame.data.V;
        for (int y = 0; y < h; y++)
        {
            var row = data.A.AsSpan(data.O + y * ls, w);
            for (int x = 0; x < row.Length; x++)
            {
                int node = roots[(byte)prev], tree = prev << 10;
                while (node >= 256)
                {
                    if (left == 0)
                    {
                        if (pos >= src.Length) return -1;
                        left = 8;
                        v = src[pos++];
                    }
                    node = flat[tree | node << 1 | v & 1];
                    v >>= 1;
                    left--;
                }
                row[x] = (byte)node;
                prev = node;
            }
        }
        return 0;
    }
}

internal partial class Escape130
{
    public static void shl2(PU8 dst, PU8 src, int n)
    {
        Span<byte> d = dst.Bytes(n), s = src.Bytes(n);
        for (; s.Length >= 32; s = s[32..], d = d[32..]) (Vector256.Create((ReadOnlySpan<byte>)s) << 2).CopyTo(d);
        for (int i = 0; i < s.Length && i < d.Length; i++) d[i] = (byte)(s[i] << 2);
    }

    public static void lookup(PU8 dst, PU8 src, PU8 table, int n)
    {
        Span<byte> d = dst.Bytes(n), s = src.Bytes(n);
        var t = new ReadOnlySpan<byte>(table.A, table.O, 32);
        for (int i = 0; i < s.Length && i < d.Length; i++) d[i] = t[s[i]];
    }
}

internal partial class Aic
{
    public void unquant_block(PS16 block, int q, PU8 quant_matrix)
    {
        var m = new ReadOnlySpan<byte>(quant_matrix.A, quant_matrix.O, 64);
        var b = new Span<byte>(block.A, block.O, 128);
        var one = Vector256<int>.One;
        for (; m.Length >= 8 && b.Length >= 16; m = m[8..], b = b[16..])
        {
            var u = Vector128.Create((ReadOnlySpan<byte>)b).AsUInt16();
            var v = Vector256.Create(Vector128.WidenLower(u), Vector128.WidenUpper(u)).AsInt32();
            var w = Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(m)).AsByte());
            var sign = v & one;
            v = ((v + one) >>> 1) * Vector256.Create(q) * Vector256.Create(Vector128.WidenLower(w), Vector128.WidenUpper(w)).AsInt32() >> 4;
            v = (v ^ -sign) + sign;
            Vector128.Narrow(v.GetLower(), v.GetUpper()).AsByte().CopyTo(b);
        }
    }

    public void recombine_block(PS16 dst, PU8 scan, ref PS16 @base, ref PS16 ext)
    {
        var (b, e) = (@base, ext);
        var s = new ReadOnlySpan<byte>(scan.A, scan.O, 64);
        var d = new Span<byte>(dst.A, dst.O, 128);
        ReadOnlySpan<byte> bs = new(b.A, b.O, 32), es = new(e.A, e.O, 96);
        for (int i = 0, bi = 0, ei = 0; i < 64; i++)
        {
            bool isBase = i < 32 && (i & 4) == 0;
            short v = BinaryPrimitives.ReadInt16LittleEndian(isBase ? bs[bi..] : es[ei..]);
            if (isBase) bi += 2; else ei += 2;
            BinaryPrimitives.WriteInt16LittleEndian(d[((s[i] & 63) * 2)..], v);
        }
        @base = b + 16;
        ext = e + 48;
    }
}

internal partial class Indeo45
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Slant8(ref Vector256<int> v0, ref Vector256<int> v1, ref Vector256<int> v2, ref Vector256<int> v3, ref Vector256<int> v4, ref Vector256<int> v5, ref Vector256<int> v6, ref Vector256<int> v7)
    {
        var (two, four) = (Vector256.Create(2), Vector256.Create(4));
        // the macro's parameters s1, s4, s8, s5, s2, s6, s3, s7 are the inputs in order
        var (s1, s4, s8, s5, s2, s6, s3, s7) = (v0, v1, v2, v3, v4, v5, v6, v7);
        var t4 = s5 + ((s4 * 4 - s5 + four) >> 3);
        var t5 = s4 + ((-s4 - s5 * 4 + four) >> 3);
        var t1 = s1 + t5; t5 = s1 - t5;
        var t2 = s2 + s6; var t6 = s2 - s6;
        var t7 = s7 + s3; var t3 = s7 - s3;
        var t8 = t4 - s8; t4 += s8;
        (t1, t2) = (t1 + t2, t1 - t2);
        (t4, t3) = (((t4 + t3 * 2 + two) >> 2) + t4, ((t4 * 2 - t3 + two) >> 2) - t3);
        (t5, t6) = (t5 + t6, t5 - t6);
        (t8, t7) = (((t8 + t7 * 2 + two) >> 2) + t8, ((t8 * 2 - t7 + two) >> 2) - t7);
        (v0, v3) = (t1 + t4, t1 - t4);
        (v1, v2) = (t2 + t3, t2 - t3);
        (v4, v7) = (t5 + t8, t5 - t8);
        (v5, v6) = (t6 + t7, t6 - t7);
    }

    public void ff_ivi_inverse_slant_8x8(PS32 @in, PS16 @out, long pitch, PU8 flags)
    {
        var s = new ReadOnlySpan<byte>(@in.A, @in.O, 256);
        var mask = ~Vector256.Equals(Vector256.WidenLower(Vector256.WidenLower(Vector256.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(flags.A, flags.O, 8))).AsByte())), Vector256<uint>.Zero).AsInt32();
        var v0 = Vector256.Create(s).AsInt32() & mask;
        var v1 = Vector256.Create(s[32..]).AsInt32() & mask;
        var v2 = Vector256.Create(s[64..]).AsInt32() & mask;
        var v3 = Vector256.Create(s[96..]).AsInt32() & mask;
        var v4 = Vector256.Create(s[128..]).AsInt32() & mask;
        var v5 = Vector256.Create(s[160..]).AsInt32() & mask;
        var v6 = Vector256.Create(s[192..]).AsInt32() & mask;
        var v7 = Vector256.Create(s[224..]).AsInt32() & mask;
        Slant8(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Transpose(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Slant8(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Transpose(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Put(@out, 0, v0); Put(@out, pitch, v1); Put(@out, pitch * 2, v2); Put(@out, pitch * 3, v3);
        Put(@out, pitch * 4, v4); Put(@out, pitch * 5, v5); Put(@out, pitch * 6, v6); Put(@out, pitch * 7, v7);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put(PS16 d, long at, Vector256<int> v)
    {
        v = (v + Vector256<int>.One) >> 1;
        Vector128.Narrow(v.GetLower(), v.GetUpper()).AsByte().CopyTo(new Span<byte>(d.A, d.O + (int)at * 2, 16));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector256<int>, Vector256<int>) Zip(Vector256<int> a, Vector256<int> b) => Avx2.IsSupported
        ? (Avx2.UnpackLow(a, b), Avx2.UnpackHigh(a, b))
        : (Vector256.Shuffle(a, Vector256.Create(0, 0, 1, 1, 4, 4, 5, 5)) & Even | Vector256.Shuffle(b, Vector256.Create(0, 0, 1, 1, 4, 4, 5, 5)) & ~Even,
           Vector256.Shuffle(a, Vector256.Create(2, 2, 3, 3, 6, 6, 7, 7)) & Even | Vector256.Shuffle(b, Vector256.Create(2, 2, 3, 3, 6, 6, 7, 7)) & ~Even);

    private static Vector256<int> Even => Vector256.Create(-1, 0, -1, 0, -1, 0, -1, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(ref Vector256<int> v0, ref Vector256<int> v1, ref Vector256<int> v2, ref Vector256<int> v3, ref Vector256<int> v4, ref Vector256<int> v5, ref Vector256<int> v6, ref Vector256<int> v7)
    {   // three rounds of interleaving row i with row i + 4, by 128-bit halves in the last round
        var (a0, a1) = Zip(v0, v2); var (a2, a3) = Zip(v1, v3); var (a4, a5) = Zip(v4, v6); var (a6, a7) = Zip(v5, v7);
        var (b0, b1) = Zip(a0, a2); var (b2, b3) = Zip(a1, a3); var (b4, b5) = Zip(a4, a6); var (b6, b7) = Zip(a5, a7);
        v0 = Vector256.Create(b0.GetLower(), b4.GetLower()); v4 = Vector256.Create(b0.GetUpper(), b4.GetUpper());
        v1 = Vector256.Create(b1.GetLower(), b5.GetLower()); v5 = Vector256.Create(b1.GetUpper(), b5.GetUpper());
        v2 = Vector256.Create(b2.GetLower(), b6.GetLower()); v6 = Vector256.Create(b2.GetUpper(), b6.GetUpper());
        v3 = Vector256.Create(b3.GetLower(), b7.GetLower()); v7 = Vector256.Create(b3.GetUpper(), b7.GetUpper());
    }
}
