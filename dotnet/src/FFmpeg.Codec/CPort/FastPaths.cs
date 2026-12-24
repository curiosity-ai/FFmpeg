// Port of inner loops of libavcodec/{cscd,dxtory,aura,012v,idcinvideo,escape130,ivi_dsp}.c (LGPL-2.1-or-later).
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
