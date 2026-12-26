// Port of the Tier-1 routines of libavcodec/jpeg2000dec.c and jpeg2000.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Jpeg2000;

/// <summary>Cblk style bits of COD and COC: JPEG2000_CBLK_*.</summary>
[Flags]
internal enum BlockStyle
{
    Bypass = 1, ResetContexts = 2, TerminateAll = 4, VerticallyCausal = 8, PredictableTermination = 16, SegmentationSymbols = 32,
}

/// <summary>
/// Decodes the bit planes of code blocks (EBCOT). The passes go through stripes of four lines, column by column. C keeps flags per
/// coefficient; here one word describes a column of a stripe, so that the coefficients that a pass has to visit are found all at once.
/// </summary>
internal sealed class BlockDecoder
{
    // The word of a column has 3 bits for each of 6 lines, the line above the stripe to the line below it. First, from bit 0, whether the
    // coefficients to the left, here, and to the right are significant. For the line y of the stripe, "word >> 3 * y" has its
    // neighbours in the bits 0-3 and 5-8. The other bits, for the lines of this column only:
    private const int Here = 4, AnyNegative = 18, Negative = 21, NegativeBelow = 24, Refined = 22, Visited = 23;
    private const ulong AllSignificant = (1 << 18) - 1, Neighbours = 0b111_101_111;
    /// <summary>One bit per line at a distance of 3: a set of the coefficients of a column.</summary>
    private const uint AllLines = 0b001_001_001_001;

    private const int FirstRefinementContext = 14;

    /// <summary>getsigctxno for the subbands (LL, HL, LH, HH) and the neighbours.</summary>
    private static readonly byte[] s_significanceContexts = SignificanceContexts();
    /// <summary>getsgnctxno: the context, and in bit 7 whether the sign is inverted.</summary>
    private static readonly byte[] s_signContexts = SignContexts();

    private readonly uint[] _contexts = new uint[MqDecoder.Contexts];
    private ulong[] _columns = [];
    private MqDecoder _coder;
    private int _width, _height;

    private interface ICoding { static abstract bool Raw { get; } }
    private readonly struct Arithmetic : ICoding { public static bool Raw => false; }
    private readonly struct Bypass : ICoding { public static bool Raw => true; }

    /// <summary>
    /// decode_cblk: decodes <paramref name="passes"/> into coefficients of sign and magnitude, which are 0 before. A damaged block stops early.
    /// </summary>
    /// <param name="data">The segments of the block, each followed by two bytes 0xff.</param>
    /// <param name="segments">Where the segments start; the first one at 0.</param>
    /// <param name="bitPlane">The highest bit plane.</param>
    /// <param name="band">0-3 for LL, HL, LH, HH.</param>
    /// <returns>False if the block is damaged.</returns>
    public bool Decode(ReadOnlySpan<byte> data, ReadOnlySpan<int> segments, int passes, int bitPlane, int band, BlockStyle style,
        Span<int> coefficients, int width, int height)
    {
        (_width, _height) = (width, height);
        int size = (width + 2) * ((height + 3 >> 2) + 2);
        if (_columns.Length < size) _columns = new ulong[size];
        else _columns.AsSpan(0, size).Clear();
        MqDecoder.ResetContexts(_contexts);
        _coder.Start(data, 0);

        bool raw = false;
        int kind = 2, segment = 0;
        for (int pass = 0; pass < passes; pass++)
        {
            if (bitPlane is < -1 or > 29) return false;
            switch (kind)
            {
                case 0 when raw: DecodeSignificance<Bypass>(coefficients, data, bitPlane + 1, band, style); break;
                case 0: DecodeSignificance<Arithmetic>(coefficients, data, bitPlane + 1, band, style); break;
                case 1 when raw: DecodeRefinement<Bypass>(coefficients, data, bitPlane + 1); break;
                case 1: DecodeRefinement<Arithmetic>(coefficients, data, bitPlane + 1); break;
                default: DecodeCleanup(coefficients, data, bitPlane + 1, band, style); break;
            }
            if ((style & BlockStyle.ResetContexts) != 0) MqDecoder.ResetContexts(_contexts);
            if (pass + 1 < passes && Termination(style, pass) is not 0 and var next)
            {
                if (++segment >= segments.Length) return false;
                raw = next == 2;
                _coder.Start(data, segments[segment]);
            }
            if (++kind < 3) continue;
            kind = 0;
            bitPlane--;
        }
        return true;
    }

    /// <summary>needs_termination: whether a segment ends after a pass; 1 if an arithmetically coded one follows, 2 for a raw one.</summary>
    public static int Termination(BlockStyle style, int pass)
    {
        bool all = (style & BlockStyle.TerminateAll) != 0;
        if ((style & BlockStyle.Bypass) == 0 || pass < 9) return all ? 1 : 0;
        return (pass % 3) switch { 0 => 2, 2 => 1, _ => all ? 2 : 0 };
    }

    /// <summary>The coefficients of a column that are not significant and not visited yet, but have a significant neighbour.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Candidates(ulong column)
    {
        uint s = (uint)column & (uint)AllSignificant;
        uint line = (s | s >> 1 | s >> 2) & 0b001_001_001_001_001_001;
        return (line | line >> 3 | line >> 6) & ~(s >> Here) & ~(uint)(column >> Visited) & AllLines;
    }

    /// <summary>The number of the line for its bit in a set: 0, 3, 6, 9 become 0, 1, 2, 3.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Line(int bit) => bit * 11 >> 5;

    /// <summary>The lines of a stripe that belong to the block.</summary>
    private uint LinesOf(int y) => _height - y >= 4 ? AllLines : AllLines & (1u << 3 * (_height - y)) - 1;

    /// <summary>The word of the column at x - 1 of the stripe at y; there is a column on either side of the block and a stripe above and below.</summary>
    private Span<ulong> Columns(int y) => _columns.AsSpan((_width + 2) * ((y >> 2) + 1), _width + 2);

    /// <summary>
    /// Reads the sign of a coefficient and tells its neighbours that it is significant (ff_jpeg2000_set_significance).
    /// </summary>
    /// <returns>1 for a negative coefficient.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint DecodeSign<T>(ref MqDecoder coder, Span<uint> contexts, ReadOnlySpan<byte> data, ref ulong column, int bit, int x,
        Span<ulong> columns, Span<ulong> above, Span<ulong> below, bool causal) where T : struct, ICoding
    {
        ref ulong left = ref columns[x - 1];
        ref ulong right = ref columns[x + 1];
        uint negative;
        if (T.Raw) negative = coder.DecodeRaw(data);
        else
        {
            ulong c = column >> bit;
            uint index = (uint)c & 0b10101010 | (uint)(left >> Negative + bit) & 1 | (uint)(right >> Negative + bit) << 2 & 4 |
                         (uint)(c >> AnyNegative) << 4 & 0x10 | (uint)(c >> NegativeBelow) << 6 & 0x40;
            uint context = s_signContexts[(int)index];
            negative = coder.Decode(ref contexts[(int)(context & 31)], data) ^ context >> 7;
        }
        column |= (1UL << Here | (ulong)negative << Negative) << bit;
        left |= 1UL << Here + 1 + bit;
        right |= 1UL << Here - 1 + bit;
        if (bit == 0 && !causal)
        {
            above[x] |= 1UL << 16 | (ulong)negative << 33;
            above[x - 1] |= 1UL << 17;
            above[x + 1] |= 1UL << 15;
        }
        else if (bit == 9)
        {
            below[x] |= 1UL << 1 | (ulong)negative << AnyNegative;
            below[x - 1] |= 1UL << 2;
            below[x + 1] |= 1UL << 0;
        }
        return negative;
    }

    /// <summary>decode_sigpass: coefficients with significant neighbours.</summary>
    private void DecodeSignificance<T>(Span<int> coefficients, ReadOnlySpan<byte> data, int bitPlane, int band, BlockStyle style) where T : struct, ICoding
    {
        var coder = _coder;
        Span<uint> contexts = _contexts;
        var significance = s_significanceContexts.AsSpan(band << 9, 512);
        bool causal = (style & BlockStyle.VerticallyCausal) != 0;
        int value = (int)((3u << bitPlane) >> 1), stride = _width;
        for (int y = 0; y < _height; y += 4)
        {
            uint lines = LinesOf(y);
            Span<ulong> columns = Columns(y), above = Columns(y - 4), below = Columns(y + 4);
            for (int x = 1; x < columns.Length - 1; x++)
            {
                ulong column = columns[x];
                if ((column & AllSignificant) == 0) continue;
                uint todo = Candidates(column) & lines;
                if (todo == 0) continue;
                do
                {
                    int bit = BitOperations.TrailingZeroCount(todo);
                    todo &= todo - 1;
                    uint one = T.Raw ? coder.DecodeRaw(data) : coder.Decode(ref contexts[significance[(int)(uint)(column >> bit & Neighbours)]], data);
                    if (one != 0)
                    {
                        uint negative = DecodeSign<T>(ref coder, contexts, data, ref column, bit, x, columns, above, below, causal);
                        coefficients[(y + Line(bit)) * stride + x - 1] |= (int)(negative << 31) | value;
                        todo = Candidates(column) & lines & ~1u << bit; // the lines below may have become candidates
                    }
                    column |= 1UL << Visited + bit;
                } while (todo != 0);
                columns[x] = column;
            }
        }
        _coder = coder;
    }

    /// <summary>decode_refpass: one more bit for the coefficients that were significant before this bit plane.</summary>
    private void DecodeRefinement<T>(Span<int> coefficients, ReadOnlySpan<byte> data, int bitPlane) where T : struct, ICoding
    {
        var coder = _coder;
        Span<uint> contexts = _contexts;
        int plane = 1 << bitPlane, half = plane >> 1, stride = _width;
        for (int y = 0; y < _height; y += 4)
        {
            var columns = Columns(y);
            for (int x = 1; x < columns.Length - 1; x++)
            {
                ulong column = columns[x];
                uint todo = (uint)column >> Here & ~(uint)(column >> Visited) & AllLines;
                if (todo == 0) continue;
                do
                {
                    int bit = BitOperations.TrailingZeroCount(todo);
                    todo &= todo - 1;
                    uint one;
                    if (T.Raw) one = coder.DecodeRaw(data);
                    else
                    {
                        ulong c = column >> bit;
                        uint near = (c & Neighbours) != 0 ? 1u : 0u, refined = (uint)(c >> Refined) & 1;
                        one = coder.Decode(ref contexts[(int)(FirstRefinementContext + (near | refined << 1) - (near & refined))], data);
                    }
                    ref int v = ref coefficients[(y + Line(bit)) * stride + x - 1];
                    v = (v | half) & ~plane | (int)one << bitPlane;
                    column |= 1UL << Refined + bit;
                } while (todo != 0);
                columns[x] = column;
            }
        }
        _coder = coder;
    }

    /// <summary>decode_clnpass: the coefficients that the other passes left out.</summary>
    private void DecodeCleanup(Span<int> coefficients, ReadOnlySpan<byte> data, int bitPlane, int band, BlockStyle style)
    {
        const ulong AllVisited = (ulong)AllLines << Visited;
        var coder = _coder;
        Span<uint> contexts = _contexts;
        var significance = s_significanceContexts.AsSpan(band << 9, 512);
        bool causal = (style & BlockStyle.VerticallyCausal) != 0;
        int value = (int)((3u << bitPlane) >> 1), stride = _width;
        for (int y = 0; y < _height; y += 4)
        {
            uint lines = LinesOf(y);
            // A causal block never sets the bits of the line below, so they need no mask here.
            ulong busy = lines == AllLines ? AllSignificant | AllVisited : 0;
            Span<ulong> columns = Columns(y), above = Columns(y - 4), below = Columns(y + 4);
            for (int x = 1; x < columns.Length - 1; x++)
            {
                ulong column = columns[x];
                uint todo = ~((uint)column >> Here | (uint)(column >> Visited)) & lines;
                bool known = false;
                if ((column & busy) == 0 && busy != 0)
                {   // nothing around the whole column: one symbol says whether it stays like that, else where the first one is
                    if (coder.Decode(ref contexts[MqDecoder.RunContext], data) == 0) continue;
                    uint run = coder.Decode(ref contexts[MqDecoder.UniformContext], data);
                    run = run << 1 | coder.Decode(ref contexts[MqDecoder.UniformContext], data);
                    todo &= ~0u << (int)(3 * run);
                    known = true;
                }
                while (todo != 0)
                {
                    int bit = BitOperations.TrailingZeroCount(todo);
                    todo &= todo - 1;
                    if (!known && coder.Decode(ref contexts[significance[(int)(uint)(column >> bit & Neighbours)]], data) == 0) continue;
                    known = false;
                    uint negative = DecodeSign<Arithmetic>(ref coder, contexts, data, ref column, bit, x, columns, above, below, causal);
                    coefficients[(y + Line(bit)) * stride + x - 1] |= (int)(negative << 31) | value;
                }
                columns[x] = column & ~AllVisited;
            }
        }
        if ((style & BlockStyle.SegmentationSymbols) != 0)
            for (int i = 0; i < 4; i++) coder.Decode(ref contexts[MqDecoder.UniformContext], data);
        _coder = coder;
    }

    private static byte[] SignificanceContexts()
    {
        var table = new byte[4 * 512];
        for (int i = 0; i < table.Length; i++)
        {
            int Count(int mask) => BitOperations.PopCount((uint)(i & mask));
            int h = Count(0b000_101_000), v = Count(0b010_000_010), d = Count(0b101_000_101);
            table[i] = (byte)Label(i >> 9, h, v, d);
        }
        return table;

        static int Label(int band, int h, int v, int d)
        {
            if (band == 3)
                return d switch { >= 3 => 8, 2 => h + v >= 1 ? 7 : 6, 1 => 3 + Math.Min(h + v, 2), _ => Math.Min(h + v, 2) };
            if (band == 1) (h, v) = (v, h);
            return h switch { 2 => 8, 1 => v >= 1 ? 7 : d >= 1 ? 6 : 5, _ => v > 0 ? 2 + v : Math.Min(d, 2) };
        }
    }

    private static byte[] SignContexts()
    {
        ReadOnlySpan<byte> labels = [13, 12, 11, 10, 9, 10, 11, 12, 13];
        var table = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            // bits: significant above 1, left 3, right 5, below 7; negative left 0, right 2, above 4, below 6
            int Sign(int significant, int negative) => (i >> significant & 1) == 0 ? 0 : (i >> negative & 1) != 0 ? -1 : 1;
            int horizontal = Math.Clamp(Sign(3, 0) + Sign(5, 2), -1, 1), vertical = Math.Clamp(Sign(1, 4) + Sign(7, 6), -1, 1);
            bool inverted = horizontal < 0 || horizontal == 0 && vertical < 0;
            table[i] = (byte)(labels[3 * horizontal + vertical + 4] | (inverted ? 0x80 : 0));
        }
        return table;
    }
}
