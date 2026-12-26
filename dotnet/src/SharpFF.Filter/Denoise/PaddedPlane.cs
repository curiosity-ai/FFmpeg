// A copy of a plane that can be read outside its borders (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>What the samples outside a plane look like.</summary>
internal enum Border { Replicate, Mirror, Reflect }

/// <summary>A copy of a plane with <c>pad</c> extra samples and lines on all sides, in one array.</summary>
internal sealed class PaddedPlane
{
    public byte[] Data = [];
    /// <summary>Bytes per line, and the index of the first sample of the plane.</summary>
    public int Stride, Origin;

    public ReadOnlySpan<byte> From(int y, int xBytes) => Data.AsSpan(Origin + y * Stride + xBytes);

    /// <summary>
    /// Copies a plane. Replicate repeats the border samples, Mirror continues with the border sample itself (0 0 1), Reflect without it (1 0 1).
    /// </summary>
    public void Load(Frame f, int p, int w, int h, int size, int pad, Border border = Border.Replicate)
    {
        Stride = (w * size + 2 * pad * size + 64 + 31) & ~31;
        Origin = pad * Stride + pad * size;
        int need = (h + 2 * pad) * Stride;
        if (Data.Length < need) Data = new byte[need];
        for (int y = 0; y < h; y++)
        {
            var line = Data.AsSpan(Origin + y * Stride - pad * size, (w + 2 * pad) * size);
            f.Row(p, y, w * size).CopyTo(line[(pad * size)..]);
            for (int x = 1; x <= pad; x++)
            {
                int l = Map(-x, w, border), r = Map(w - 1 + x, w, border);
                if (size == 1)
                {
                    line[pad - x] = line[pad + l];
                    line[pad + w - 1 + x] = line[pad + r];
                }
                else
                {
                    line.Slice((pad + l) * size, size).CopyTo(line[((pad - x) * size)..]);
                    line.Slice((pad + r) * size, size).CopyTo(line[((pad + w - 1 + x) * size)..]);
                }
            }
        }
        for (int y = 1; y <= pad; y++)
        {
            Line(Map(-y, h, border)).CopyTo(Line(-y));
            Line(Map(h - 1 + y, h, border)).CopyTo(Line(h - 1 + y));
        }
        Span<byte> Line(int y) => Data.AsSpan((y + pad) * Stride, (w + 2 * pad) * size);
    }

    private static int Map(int x, int n, Border b)
    {
        if (b == Border.Replicate || n == 1) return Math.Clamp(x, 0, n - 1);
        while (x < 0 || x >= n) x = x < 0 ? b == Border.Mirror ? -x - 1 : -x : b == Border.Mirror ? 2 * n - 1 - x : 2 * n - 2 - x;
        return x;
    }
}
