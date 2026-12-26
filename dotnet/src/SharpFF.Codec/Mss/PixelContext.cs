// Port of the pixel contexts of libavcodec/mss12.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.Mss;

/// <summary>PixContext: pixels are one of their neighbours, one of the last colours, or any colour.</summary>
internal sealed class PixelContext
{
    private const int Layers = 15, SubLayers = 4;

    private readonly int _cacheSize, _cachedSymbols;
    private readonly bool _startWithMasks;
    /// <summary>The last colours, the newest one first.</summary>
    private Vector128<byte> _cache;
    private readonly ArithModel _cacheModel, _fullModel;
    /// <summary>Which of its neighbours a pixel is, for the ways in which they can differ, and in groups of four for what the edges do.</summary>
    private readonly ArithModel[] _neighbourModels = new ArithModel[Layers * SubLayers];

    /// <param name="cachedSymbols">The number of colours that have a symbol of their own; there are four more for those that are neighbours.</param>
    /// <param name="colors">The number of colours.</param>
    /// <param name="startWithMasks">Whether the cache begins with the values that masks have.</param>
    public PixelContext(int cachedSymbols, int colors, bool startWithMasks)
    {
        (_cachedSymbols, _cacheSize, _startWithMasks) = (cachedSymbols, cachedSymbols + 4, startWithMasks);
        _cacheModel = new(cachedSymbols + 1, ArithModel.Low);
        _fullModel = new(colors, ArithModel.High);
        for (int i = 0; i < _neighbourModels.Length; i++)
        {
            int neighbours = (i / SubLayers) switch { 0 => 1, < 8 => 2, < 14 => 3, _ => 4 };
            _neighbourModels[i] = new(neighbours + 1, neighbours == 1 ? ArithModel.Adaptive : ArithModel.Low);
        }
    }

    public void Reset()
    {
        // C leaves the rest of the cache as it was.
        _cache = _startWithMasks ? _cache.WithElement(0, (byte)1).WithElement(1, (byte)2).WithElement(2, (byte)4) : Vector128<byte>.Indices;
        _cacheModel.Reset();
        _fullModel.Reset();
        foreach (var m in _neighbourModels) m.Reset();
    }

    /// <summary>For every place in the cache the order after it has become the first one.</summary>
    private static readonly Vector128<byte>[] s_toFront = CreateToFront();

    private static Vector128<byte>[] CreateToFront()
    {
        var t = new Vector128<byte>[16];
        Span<byte> order = stackalloc byte[16];
        for (int i = 0; i < 16; i++)
        {
            for (int k = 0; k < 16; k++) order[k] = (byte)(k > i ? k : k == 0 ? i : k - 1);
            t[i] = Vector128.Create<byte>(order);
        }
        return t;
    }

    /// <summary>decode_pixel without neighbours. All of these methods return a negative value if the data has ended.</summary>
    public int ReadPixel(ArithCoder coder) => ReadPixel(coder, Vector128<byte>.Zero);

    /// <summary>decode_pixel.</summary>
    /// <param name="coder">The input.</param>
    /// <param name="excluded">The places in the cache whose colours it cannot be.</param>
    private int ReadPixel(ArithCoder coder, Vector128<byte> excluded)
    {
        if (coder.IsAtEnd) return -1;
        int symbol = coder.ReadSymbol(_cacheModel), pixel, last = _cacheSize - 1;
        var cache = _cache;
        if (symbol < _cachedSymbols)
        {
            uint places = ~excluded.ExtractMostSignificantBits() & (2u << last) - 1;
            for (; symbol > 0; symbol--) places &= places - 1;
            symbol = places == 0 ? last : BitOperations.TrailingZeroCount(places);
            pixel = cache.GetElement(symbol);
        }
        else
        {
            pixel = coder.ReadSymbol(_fullModel);
            uint places = Vector128.Equals(cache, Vector128.Create((byte)pixel)).ExtractMostSignificantBits();
            symbol = Math.Min(BitOperations.TrailingZeroCount(places | 1u << last), last);
            cache = cache.WithElement(symbol, (byte)pixel);
        }
        _cache = Vector128.ShuffleNative(cache, s_toFront[symbol]);
        return pixel;
    }

    /// <summary>
    /// For the six bits that say which neighbours are equal: the layer, the number of different ones above 4 bits, and from bit 8 on in two
    /// bits each which neighbours these are.
    /// </summary>
    private static readonly ushort[] s_layers = CreateLayers();

    private static ushort[] CreateLayers()
    {
        var t = new ushort[64];
        // all ways in which up to four colours can be neighbours
        Span<int> n = stackalloc int[4];
        for (int i = 0; i < 256; i++)
        {
            for (int k = 0; k < 4; k++) n[k] = i >> 2 * k & 3;
            int count = 1, places = 0, layer;
            for (int k = 1; k < 4; k++)
            {
                if (n[..k].Contains(n[k])) continue;
                places |= k << 2 * count;
                count++;
            }
            int topLeft = n[0], top = n[1], topRight = n[2], left = n[3];
            if (count == 1) layer = 0;
            else if (count == 2)
            {
                if (top == topLeft) layer = topRight == topLeft ? 1 : left == topLeft ? 2 : 3;
                else if (topRight == topLeft) layer = left == topLeft ? 4 : 5;
                else layer = left == topLeft ? 6 : 7;
            }
            else if (count == 3) layer = top == topLeft ? 8 : topRight == topLeft ? 9 : left == topLeft ? 10 : topRight == top ? 11 : top == left ? 12 : 13;
            else layer = 14;
            t[Compare(topLeft, top, topRight, left)] = (ushort)(layer | count << 4 | places << 8);
        }
        return t;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Compare(int topLeft, int top, int topRight, int left) =>
        (top == topLeft ? 1 : 0) | (topRight == topLeft ? 2 : 0) | (left == topLeft ? 4 : 0) | (topRight == top ? 8 : 0) | (left == top ? 16 : 0) | (left == topRight ? 32 : 0);

    /// <summary>decode_pixel_in_context.</summary>
    /// <param name="edges">Bit 0: the pixel to the left is like the one before it; bit 1: the one above is like that above it.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReadPixel(ArithCoder coder, int topLeft, int top, int topRight, int left, int edges)
    {
        if (topLeft == top && topLeft == topRight && topLeft == left)
        {
            if (coder.ReadSymbol(_neighbourModels[edges]) == 0) return top;
            return ReadPixel(coder, Vector128.Equals(_cache, Vector128.Create((byte)top)));
        }
        return ReadPixelAtEdge(coder, topLeft, top, topRight, left, edges);
    }

    private int ReadPixelAtEdge(ArithCoder coder, int topLeft, int top, int topRight, int left, int edges)
    {
        int layer = s_layers[Compare(topLeft, top, topRight, left)], symbol = coder.ReadSymbol(_neighbourModels[(layer & 15) * SubLayers + edges]);
        if (symbol < (layer >> 4 & 15)) return (byte)((topLeft | top << 8 | topRight << 16 | left << 24) >> 8 * (layer >> 8 + 2 * symbol & 3));
        var cache = _cache;
        return ReadPixel(coder, Vector128.Equals(cache, Vector128.Create((byte)topLeft)) | Vector128.Equals(cache, Vector128.Create((byte)top)) |
            Vector128.Equals(cache, Vector128.Create((byte)topRight)) | Vector128.Equals(cache, Vector128.Create((byte)left)));
    }

    /// <summary>One line of decode_region. False: the data has ended.</summary>
    /// <param name="coder">The input.</param>
    /// <param name="line">The line, only in the region.</param>
    /// <param name="above">The line above it; empty for the first one.</param>
    /// <param name="above2">The line above that; empty for the first two.</param>
    public bool ReadLine(ArithCoder coder, Span<byte> line, ReadOnlySpan<byte> above, ReadOnlySpan<byte> above2)
    {
        for (int x = 0; x < line.Length; x++)
        {
            int pixel = ReadPixel(coder, line, above, above2, x);
            if (pixel < 0) return false;
            line[x] = (byte)pixel;
        }
        return true;
    }

    /// <summary>A pixel of a line of a region, see <see cref="ReadLine"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadPixel(ArithCoder coder, ReadOnlySpan<byte> line, ReadOnlySpan<byte> above, ReadOnlySpan<byte> above2, int x)
    {
        int left = (uint)(x - 1) < (uint)line.Length ? line[x - 1] : -1;
        int edges = (uint)(x - 2) < (uint)line.Length && line[x - 2] == left ? 1 : 0;
        if ((uint)x >= (uint)above.Length) return left < 0 ? ReadPixel(coder) : ReadPixel(coder, left, left, left, left, edges);
        int top = above[x], topRight = (uint)(x + 1) < (uint)above.Length ? above[x + 1] : top, topLeft = top;
        if (left < 0) left = top;
        else topLeft = above[x - 1];
        if ((uint)x < (uint)above2.Length && above2[x] == top) edges |= 2;
        return ReadPixel(coder, topLeft, top, topRight, left, edges);
    }
}
