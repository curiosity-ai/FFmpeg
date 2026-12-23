// Port of ff_emulated_edge_mc in libavcodec/videodsp_template.c (LGPL-2.1-or-later).
namespace FFmpeg.Codec.Dsp;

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
}
