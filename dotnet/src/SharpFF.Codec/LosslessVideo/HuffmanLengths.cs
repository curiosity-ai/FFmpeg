// Port of ff_huff_gen_len_table from libavcodec/huffman.c (LGPL-2.1-or-later).
namespace SharpFF.Codec.LosslessVideo;

/// <summary>Computes Huffman code lengths below 32 bits; ties are resolved exactly like the heap of the C code does. Reuse one instance to avoid allocations.</summary>
internal sealed class HuffmanLengths(int maxSymbols)
{
    private struct Elem { public ulong Val; public int Name; }
    private readonly Elem[] _heap = new Elem[maxSymbols];
    private readonly int[] _up = new int[2 * maxSymbols];
    private readonly int[] _map = new int[maxSymbols];
    private readonly byte[] _len = new byte[2 * maxSymbols];

    private static void Sift(Span<Elem> h, int root)
    {
        while (root * 2 + 1 < h.Length)
        {
            int child = root * 2 + 1;
            if (child < h.Length - 1 && h[child].Val > h[child + 1].Val) child++;
            if (h[root].Val <= h[child].Val) break;
            (h[root], h[child]) = (h[child], h[root]);
            root = child;
        }
    }

    /// <param name="skipZero">Give unused symbols the length 255 instead of a code.</param>
    public void Generate(Span<byte> dst, ReadOnlySpan<ulong> stats, bool skipZero)
    {
        int size = 0;
        for (int i = 0; i < stats.Length; i++)
        {
            dst[i] = 255;
            if (stats[i] != 0 || !skipZero) _map[size++] = i;
        }
        if (size == 0) return;
        var h = _heap.AsSpan(0, size);
        for (ulong offset = 1; ; offset <<= 1)
        {
            for (int i = 0; i < size; i++) h[i] = new() { Name = i, Val = (stats[_map[i]] << 14) + offset };
            for (int i = size / 2 - 1; i >= 0; i--) Sift(h, i);
            for (int next = size; next < size * 2 - 1; next++)
            {   // merge the two smallest entries
                ulong min = h[0].Val;
                _up[h[0].Name] = next;
                h[0].Val = long.MaxValue;
                Sift(h, 0);
                _up[h[0].Name] = next;
                h[0].Name = next;
                h[0].Val += min;
                Sift(h, 0);
            }
            _len[2 * size - 2] = 0;
            for (int i = 2 * size - 3; i >= size; i--) _len[i] = (byte)(_len[_up[i]] + 1);
            int n = 0;
            for (; n < size; n++)
            {
                byte l = (byte)(_len[_up[n]] + 1);
                dst[_map[n]] = l;
                if (l >= 32) break;
            }
            if (n == size) return;
        }
    }
}
