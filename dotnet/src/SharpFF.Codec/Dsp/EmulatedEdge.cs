// Port of ff_emulated_edge_mc in libavcodec/videodsp_template.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.Dsp;

/// <summary>Copies a block that lies partly outside of the picture, replicating the border samples.</summary>
internal static class EmulatedEdge
{
    /// <param name="src">Plane data.</param>
    /// <param name="origin">Byte offset of sample (0, 0) of the plane.</param>
    /// <param name="x">Position of the block in samples, may be outside of the picture.</param>
    /// <param name="size">Bytes per sample.</param>
    public static void Copy(byte[] dst, int dstOffset, int dstStride, byte[] src, int origin, int srcStride,
        int blockW, int blockH, int x, int y, int w, int h, int size)
    {
        x = Math.Clamp(x, 1 - blockW, w - 1);
        int left = Math.Max(0, -x), right = Math.Max(0, x + blockW - w), copy = blockW - left - right;
        if (size == 1 && blockW <= 32)
        {
            Copy32(dst, dstOffset, dstStride, src, origin, srcStride, left, copy, right, blockH, x + left, y, w, h);
            return;
        }
        for (int i = 0; i < blockH; i++)
        {
            int row = origin + Math.Clamp(y + i, 0, h - 1) * srcStride;
            var d = dst.AsSpan(dstOffset + i * dstStride, blockW * size);
            src.AsSpan(row + (x + left) * size, copy * size).CopyTo(d[(left * size)..]);
            if (size == 1)
            {
                if (left > 0) d[..left].Fill(src[row]);
                if (right > 0) d[(left + copy)..].Fill(src[row + w - 1]);
            }
            else
            {
                for (int k = 0; k < left; k++) (d[2 * k], d[2 * k + 1]) = (src[row], src[row + 1]);
                int e = row + 2 * (w - 1);
                for (int k = left + copy; k < blockW; k++) (d[2 * k], d[2 * k + 1]) = (src[e], src[e + 1]);
            }
        }
    }
    /// <summary>Blocks of up to 32 bytes: every row is one or two overlapping vectors.</summary>
    private static void Copy32(byte[] dst, int o, int dstStride, byte[] src, int origin, int srcStride, int left, int copy, int right, int blockH, int x, int y, int w, int h)
    {
        // rows above and below the picture repeat the first and the last one
        int above = Math.Clamp(-y, 0, blockH - 1), body = Math.Clamp(h - Math.Max(y, 0), 1, blockH - above), below = blockH - above - body, row = Math.Clamp(y, 0, h - 1) * srcStride + origin;
        int n = left + copy + right, first = o + above * dstStride, last = first;
        for (int i = 0, at = first; i < body; i++, last = at, at += dstStride, row += srcStride)
        {
            CopyRow(new ReadOnlySpan<byte>(src, row + x, copy), new Span<byte>(dst, at + left, copy));
            if (left > 0) FillRow(new Span<byte>(dst, at, left), src[row]);
            if (right > 0) FillRow(new Span<byte>(dst, at + left + copy, right), src[row + w - 1]);
        }
        for (int i = 1; i <= above; i++) CopyRow(new ReadOnlySpan<byte>(dst, first, n), new Span<byte>(dst, first - i * dstStride, n));
        for (int i = 1; i <= below; i++) CopyRow(new ReadOnlySpan<byte>(dst, last, n), new Span<byte>(dst, last + i * dstStride, n));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyRow(ReadOnlySpan<byte> s, Span<byte> d)
    {
        int n = s.Length;
        if (n >= 16)
        {
            Vector128<byte> a = Vector128.Create(s), b = Vector128.Create(s[(n - 16)..]);
            a.CopyTo(d);
            b.CopyTo(d[(n - 16)..]);
        }
        else if (n >= 8)
        {
            ulong a = BinaryPrimitives.ReadUInt64LittleEndian(s), b = BinaryPrimitives.ReadUInt64LittleEndian(s[(n - 8)..]);
            BinaryPrimitives.WriteUInt64LittleEndian(d, a);
            BinaryPrimitives.WriteUInt64LittleEndian(d[(n - 8)..], b);
        }
        else
            for (int i = 0; i < s.Length; i++) d[i] = s[i];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillRow(Span<byte> d, byte v)
    {
        int n = d.Length;
        if (n >= 16)
        {
            var a = Vector128.Create(v);
            a.CopyTo(d);
            a.CopyTo(d[(n - 16)..]);
        }
        else if (n >= 4)
        {
            uint a = v * 0x01010101u;
            BinaryPrimitives.WriteUInt32LittleEndian(d, a);
            BinaryPrimitives.WriteUInt32LittleEndian(d[(n - 4)..], a);
            if (n > 8)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(d[4..], a);
                BinaryPrimitives.WriteUInt32LittleEndian(d[(n - 8)..], a);
            }
        }
        else
            for (int i = 0; i < d.Length; i++) d[i] = v;
    }
}
