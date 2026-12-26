// Port of libavcodec/roqvideo.c (LGPL-2.1-or-later).
using System.Buffers.Binary;

namespace SharpFF.Codec.CPort;

internal abstract partial class Dsp
{
    /// <summary>One codebook cell: 2x2 pixels, all planes at full size.</summary>
    public static void ff_apply_vector_2x2(RoqContext ri, int x, int y, roq_cell cell)
    {
        var f = ri.current_frame;
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(cell.y.A.AsSpan(cell.y.O));
        for (int p = 0; p < 3; p++)
        {
            int stride = f.linesize[p];
            var d = f.data[p];
            var s = d.A.AsSpan(d.O + y * stride + x);
            if (p > 0) v = (p == 1 ? cell.u : cell.v) * 0x01010101u;
            BinaryPrimitives.WriteUInt16LittleEndian(s, (ushort)v);
            BinaryPrimitives.WriteUInt16LittleEndian(s[stride..], (ushort)(v >> 16));
        }
    }
}
