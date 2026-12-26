// Port of libavcodec/mjpegenc_huffman.c (LGPL-2.1-or-later).
namespace SharpFF.Codec.Mjpeg;

/// <summary>Optimal Huffman tables limited to 16 bits (package merge).</summary>
internal sealed class MjpegHuffmanBuilder
{
    private sealed class List
    {
        public int Count;
        public readonly int[] Index = new int[515], Probability = new int[514], Items = new int[257 * 16];
    }

    private readonly List _a = new(), _b = new();
    private readonly (int Value, int Prob)[] _table = new (int, int)[257];
    private readonly int[] _nbits = new int[257];

    /// <summary>ff_mjpeg_encode_huffman_close; bits holds the code counts of lengths 1..16. Returns the number of values.</summary>
    public int Build(ReadOnlySpan<int> counts, Span<byte> bits, Span<byte> val)
    {
        int n = 0;
        for (int i = 0; i < 256; i++) if (counts[i] != 0) _table[n++] = (i, counts[i]);
        _table[n] = (256, 0);
        ComputeBits(bits, n + 1);
        for (int i = 0; i < n; i++) val[i] = (byte)_table[n - i].Value;
        return n;
    }

    private void ComputeBits(Span<byte> bits, int size)
    {
        const int MaxLength = 16;
        List to = _a, from = _b;
        (to.Count, from.Count, to.Index[0], from.Index[0]) = (0, 0, 0, 0);
        Sort(_table.AsSpan(0, size));
        int i = 0;
        for (int times = 0; times <= MaxLength; times++)
        {
            (to.Count, to.Index[0]) = (0, 0);
            int j = 0;
            if (times < MaxLength) i = 0;
            while (i < size || j + 1 < from.Count)
            {
                int k = to.Count++, at = to.Index[k];
                if (i < size && (j + 1 >= from.Count || _table[i].Prob < from.Probability[j] + from.Probability[j + 1]))
                {
                    to.Items[at++] = _table[i].Value;
                    to.Probability[k] = _table[i++].Prob;
                }
                else
                {
                    int s = from.Index[j], len = from.Index[j + 2] - s;
                    from.Items.AsSpan(s, len).CopyTo(to.Items.AsSpan(at));
                    at += len;
                    to.Probability[k] = from.Probability[j] + from.Probability[j + 1];
                    j += 2;
                }
                to.Index[k + 1] = at;
            }
            (to, from) = (from, to);
        }
        Span<int> nbits = _nbits;
        nbits.Clear();
        foreach (int v in from.Items.AsSpan(0, from.Index[Math.Min(size - 1, from.Count)])) nbits[v]++;
        bits.Clear();
        for (int k = 0; k < 256; k++) if (nbits[k] != 0) bits[nbits[k] - 1]++;
    }

    /// <summary>The order of values with the same probability decides which code they get, hence the sort of C.</summary>
    private static void Sort(Span<(int Value, int Prob)> p) => QuickSort.Sort(p, default(ByProbability));

    private readonly struct ByProbability : IComparer<(int Value, int Prob)>
    {
        public int Compare((int Value, int Prob) a, (int Value, int Prob) b) => a.Prob.CompareTo(b.Prob);
    }
}
