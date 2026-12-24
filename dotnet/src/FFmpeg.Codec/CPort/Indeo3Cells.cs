// Part of the port of libavcodec/indeo3.c (LGPL-2.1-or-later).
namespace FFmpeg.Codec.CPort;

internal partial class Indeo3
{
    private readonly Cell[] _cells = Mem.NewArray<Cell>(32);

    /// <summary>The cell of parse_bintree at this depth; only one call per depth is active at a time.</summary>
    private Cell cell_at(int depth) => _cells[Math.Clamp(depth, 0, 31)];
}
