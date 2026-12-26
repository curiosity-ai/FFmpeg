// Port of the bundles of libavcodec/bink.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.Games;

/// <summary>
/// Bink codes values of the same kind together, for one or more lines of blocks at once. This class unpacks them and hands them out.
/// </summary>
/// <param name="blocks">The number of blocks in the picture.</param>
/// <param name="version">The last letter of the codec tag.</param>
internal sealed class BinkBundles(int blocks, int version)
{
    /// <summary>The kinds of values.</summary>
    public const int BlockTypes = 0, LargeBlockTypes = 1, Colors = 2, Pattern = 3, MotionX = 4, MotionY = 5, IntraDc = 6, InterDc = 7, Run = 8;
    /// <summary>The kinds of values in version b.</summary>
    public const int OldBlockTypes = 0, OldColors = 1, OldPattern = 2, OldMotionX = 3, OldMotionY = 4, OldIntraDc = 5, OldInterDc = 6, OldIntraQuant = 7, OldInterQuant = 8, OldResidueCount = 9;
    private const int NewKinds = 9, Kinds = 10;
    private const int FirstDcBits = 11, OldCountBits = 13;
    /// <summary>The largest code.</summary>
    private const int TreeBits = 7;

    private readonly int _size = blocks * 64;
    /// <summary>The values of all kinds. Damaged data can go on with those of the next kind.</summary>
    private readonly byte[] _data = new byte[blocks * 64 * Kinds];
    /// <summary>Where the next value is, and up to where they are unpacked: -1 if none will follow.</summary>
    private readonly int[] _next = new int[Kinds], _end = new int[Kinds];
    /// <summary>The size of the number of values.</summary>
    private readonly int[] _countBits = new int[Kinds];

    /// <summary>The code of each kind, and then those for the higher half of a colour after each of the 16 ones: a set of codes and its symbols.</summary>
    private readonly byte[] _treeCodes = new byte[Kinds + 16], _treeSymbols = new byte[(Kinds + 16) * 16];
    private int _lastHighColor;

    /// <summary>For each set of codes and the next bits the symbol, and above 4 bits the length.</summary>
    private static readonly byte[] s_codes = CreateCodes();

    private static byte[] CreateCodes()
    {
        var t = new byte[16 << TreeBits];
        for (int i = 0; i < 256; i++)
            for (int code = BinkTables.TreeCodes[i], length = BinkTables.TreeLengths[i]; code < 1 << TreeBits; code += 1 << length)
                t[(i >> 4 << TreeBits) + code] = (byte)(i & 15 | length << 4);
        return t;
    }

    /// <summary>The next value of a kind with bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte Next(int kind) => _data[_next[kind]++];

    /// <summary>The next value of a kind with 16 bits.</summary>
    public int NextDc(int kind)
    {
        int p = _next[kind];
        _next[kind] = p + 2;
        return BinaryPrimitives.ReadInt16LittleEndian(_data.AsSpan(p, 2));
    }

    /// <summary>The next values.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> Next(int kind, int count)
    {
        int p = _next[kind];
        _next[kind] = p + count;
        return _data.AsSpan(p, count);
    }

    /// <summary>How many of the next values, at most <paramref name="most"/>, are 0; they are skipped.</summary>
    public int SkipZeros(int kind, int most)
    {
        var next = _data.AsSpan(_next[kind], most);
        int n = next.IndexOfAnyExcept((byte)0);
        if (n < 0) n = most;
        _next[kind] += n;
        return n;
    }

    /// <summary>init_lengths and read_bundle for all kinds: the codes for a plane.</summary>
    public void Start(ref BitReaderLE r, int width, int widthInBlocks)
    {
        width = width + 7 & ~7;
        int perBlock = CountBits(width >> 3);
        (_countBits[BlockTypes], _countBits[LargeBlockTypes], _countBits[Colors], _countBits[Pattern]) = (perBlock, CountBits(width >> 4), CountBits(widthInBlocks * 64), CountBits(widthInBlocks << 3));
        _countBits[IntraDc] = _countBits[InterDc] = _countBits[MotionX] = _countBits[MotionY] = perBlock;
        _countBits[Run] = CountBits(widthInBlocks * 48);
        for (int kind = 0; kind < NewKinds; kind++)
        {
            if (kind == Colors)
            {
                for (int i = 0; i < 16; i++) ReadTree(ref r, Kinds + i);
                _lastHighColor = 0;
            }
            if (kind is not (IntraDc or InterDc)) ReadTree(ref r, kind);
            _next[kind] = _end[kind] = kind * _size;
        }
    }

    private static int CountBits(int values) => System.Numerics.BitOperations.Log2((uint)(values + 511)) + 1;

    /// <summary>read_tree.</summary>
    private void ReadTree(ref BitReaderLE r, int tree)
    {
        if (r.BitsLeft < 4) throw Damaged();
        var symbols = _treeSymbols.AsSpan(16 * tree, 16);
        int codes = (int)r.Read(4);
        _treeCodes[tree] = (byte)codes;
        for (int i = 0; i < 16; i++) symbols[i] = (byte)i;
        if (codes == 0) return;
        if (r.ReadBit())
        {
            // the first ones, and then the others in their order
            int used = 0, count = (int)r.Read(3) + 1;
            for (int i = 0; i < count; i++)
            {
                symbols[i] = (byte)r.Read(4);
                used |= 1 << symbols[i];
            }
            for (int i = 0; i < 16 && count < 16; i++)
                if ((used >> i & 1) == 0) symbols[count++] = (byte)i;
        }
        else
        {
            Span<byte> merged = stackalloc byte[16];
            for (int i = 0, steps = (int)r.Read(2); i <= steps; i++)
            {
                int size = 1 << i;
                for (int t = 0; t < 16; t += 2 * size) Merge(ref r, symbols.Slice(t, size), symbols.Slice(t + size, size), merged.Slice(t, 2 * size));
                merged.CopyTo(symbols);
            }
        }
    }

    /// <summary>merge: a bit says from which of the two lists the next one comes.</summary>
    private static void Merge(ref BitReaderLE r, scoped ReadOnlySpan<byte> first, scoped ReadOnlySpan<byte> second, scoped Span<byte> dst)
    {
        for (; !first.IsEmpty && !second.IsEmpty; dst = dst[1..])
        {
            if (r.ReadBit())
            {
                dst[0] = second[0];
                second = second[1..];
            }
            else
            {
                dst[0] = first[0];
                first = first[1..];
            }
        }
        first.CopyTo(dst);
        second.CopyTo(dst[first.Length..]);
    }

    private static SharpFFException Damaged() => SharpFFException.InvalidData("damaged Bink data");

    /// <summary>Unpacks the values that are necessary for the next line of blocks.</summary>
    public void Unpack(ref BitReaderLE r)
    {
        UnpackBlockTypes(ref r, BlockTypes);
        UnpackBlockTypes(ref r, LargeBlockTypes);
        UnpackColors(ref r);
        UnpackPatterns(ref r);
        UnpackMotion(ref r, MotionX);
        UnpackMotion(ref r, MotionY);
        UnpackDc(ref r, IntraDc, false);
        UnpackDc(ref r, InterDc, true);
        UnpackRuns(ref r);
    }

    /// <summary>CHECK_READ_VAL: the place for the next values; empty if there are enough of them or no more will come.</summary>
    private Span<byte> Begin(ref BitReaderLE r, int kind, int bytesPerValue = 1, int countMask = 0)
    {
        int end = _end[kind];
        if (end < 0 || end > _next[kind]) return default;
        int count = (int)r.Read(_countBits[kind]);
        if (count != 0) count ^= countMask;
        if (count == 0)
        {
            _end[kind] = -1;
            return default;
        }
        count *= bytesPerValue;
        if (count > (kind + 1) * _size - end) throw SharpFFException.InvalidData("Too many values");
        _end[kind] = end + count;
        return _data.AsSpan(end, count);
    }

    /// <summary>GET_HUFF.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadSymbol(ref BitReaderLE r, ReadOnlySpan<byte> codes, ReadOnlySpan<byte> symbols)
    {
        int c = codes[(int)r.Peek(TreeBits)];
        r.SkipUnchecked(c >> 4);
        return symbols[c & 15];
    }

    private ReadOnlySpan<byte> CodesOf(int tree) => s_codes.AsSpan(_treeCodes[tree] << TreeBits, 1 << TreeBits);
    private ReadOnlySpan<byte> SymbolsOf(int tree) => _treeSymbols.AsSpan(16 * tree, 16);

    /// <summary>Whether all values are the same.</summary>
    private static bool ReadIsConstant(ref BitReaderLE r)
    {
        if (r.BitsLeft < 1) throw Damaged();
        return r.ReadBit();
    }

    /// <summary>read_runs.</summary>
    private void UnpackRuns(ref BitReaderLE r)
    {
        var dst = Begin(ref r, Run);
        if (dst.IsEmpty) return;
        if (ReadIsConstant(ref r))
        {
            dst.Fill((byte)r.Read(4));
            return;
        }
        ReadOnlySpan<byte> codes = CodesOf(Run), symbols = SymbolsOf(Run);
        for (int i = 0; i < dst.Length; i++) dst[i] = (byte)ReadSymbol(ref r, codes, symbols);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadSign(ref BitReaderLE r, int v)
    {
        if (v == 0) return 0;
        int sign = -(int)r.Read(1);
        return (v ^ sign) - sign;
    }

    /// <summary>read_motion_values.</summary>
    private void UnpackMotion(ref BitReaderLE r, int kind)
    {
        var dst = Begin(ref r, kind);
        if (dst.IsEmpty) return;
        if (ReadIsConstant(ref r))
        {
            dst.Fill((byte)ReadSign(ref r, (int)r.Read(4)));
            return;
        }
        ReadOnlySpan<byte> codes = CodesOf(kind), symbols = SymbolsOf(kind);
        for (int i = 0; i < dst.Length; i++) dst[i] = (byte)ReadSign(ref r, ReadSymbol(ref r, codes, symbols));
    }

    /// <summary>read_block_types: the types from 12 on are runs of the last one.</summary>
    private void UnpackBlockTypes(ref BitReaderLE r, int kind)
    {
        const int FirstRun = 12;
        var dst = Begin(ref r, kind, countMask: version == 'k' ? 0xBB : 0);
        if (dst.IsEmpty) return;
        if (ReadIsConstant(ref r))
        {
            dst.Fill((byte)r.Read(4));
            return;
        }
        ReadOnlySpan<byte> codes = CodesOf(kind), symbols = SymbolsOf(kind);
        byte last = 0;
        while (!dst.IsEmpty)
        {
            int v = ReadSymbol(ref r, codes, symbols);
            if (v < FirstRun)
            {
                dst[0] = last = (byte)v;
                dst = dst[1..];
                continue;
            }
            int run = (v - FirstRun) switch { 0 => 4, 1 => 8, 2 => 12, _ => 32 };
            if (dst.Length < run) throw Damaged();
            dst[..run].Fill(last);
            dst = dst[run..];
        }
    }

    /// <summary>read_patterns.</summary>
    private void UnpackPatterns(ref BitReaderLE r)
    {
        var dst = Begin(ref r, Pattern);
        ReadOnlySpan<byte> codes = CodesOf(Pattern), symbols = SymbolsOf(Pattern);
        for (int i = 0; i < dst.Length; i++)
        {
            if (r.BitsLeft < 2) throw Damaged();
            int low = ReadSymbol(ref r, codes, symbols);
            dst[i] = (byte)(low | ReadSymbol(ref r, codes, symbols) << 4);
        }
    }

    /// <summary>read_colors: the code of the higher half of a colour depends on that of the last colour.</summary>
    private void UnpackColors(ref BitReaderLE reader)
    {
        var dst = Begin(ref reader, Colors);
        if (dst.IsEmpty) return;
        bool isConstant = ReadIsConstant(ref reader);
        var values = isConstant ? dst[..1] : dst;
        ReadOnlySpan<byte> codes = s_codes, highCodes = _treeCodes.AsSpan(Kinds, 16), highSymbols = _treeSymbols.AsSpan(16 * Kinds, 256);
        ReadOnlySpan<byte> lowCodes = CodesOf(Colors), lowSymbols = SymbolsOf(Colors);
        int high = _lastHighColor;
        var r = reader;
        for (int i = 0; i < values.Length; i++)
        {
            if (!isConstant && r.BitsLeft < 2) throw Damaged();
            uint next = r.Peek(2 * TreeBits);
            int c = codes[(highCodes[high] << TreeBits) + (int)(next & (1 << TreeBits) - 1)], used = c >> 4;
            high = highSymbols[16 * high + (c & 15)];
            c = lowCodes[(int)(next >> used & (1 << TreeBits) - 1)];
            r.SkipUnchecked(used + (c >> 4));
            values[i] = (byte)(high << 4 | lowSymbols[c & 15]);
        }
        reader = r;
        _lastHighColor = high;
        if (version < 'i')
            // a sign and seven bits around 0x80
            for (int i = 0; i < values.Length; i++) values[i] = (byte)(values[i] < 0x80 ? values[i] + 0x80 : 0x100 - values[i]);
        if (isConstant) dst.Fill(dst[0]);
    }

    /// <summary>read_dcs: the first value and then differences, eight of them in the same number of bits.</summary>
    private void UnpackDc(ref BitReaderLE r, int kind, bool isSigned)
    {
        int bits = isSigned ? FirstDcBits - 1 : FirstDcBits;
        var dst = Begin(ref r, kind, 2);
        if (dst.IsEmpty) return;
        if (r.BitsLeft < bits) throw Damaged();
        int v = (int)r.Read(bits);
        if (isSigned) v = ReadSign(ref r, v);
        BinaryPrimitives.WriteInt16LittleEndian(dst, (short)v);
        dst = dst[2..];
        while (!dst.IsEmpty)
        {
            var eight = dst[..Math.Min(dst.Length, 16)];
            dst = dst[eight.Length..];
            int size = (int)r.Read(4);
            for (int i = 0; i < eight.Length; i += 2)
            {
                if (size != 0) v += ReadSign(ref r, (int)r.Read(size));
                if (v is < short.MinValue or > short.MaxValue) throw SharpFFException.InvalidData($"DC value went out of bounds: {v}");
                BinaryPrimitives.WriteInt16LittleEndian(eight[i..], (short)v);
            }
        }
    }

    /// <summary>binkb_init_bundles.</summary>
    public void StartOld()
    {
        for (int kind = 0; kind < Kinds; kind++) (_next[kind], _end[kind], _countBits[kind]) = (kind * _size, kind * _size, OldCountBits);
    }

    /// <summary>binkb_read_bundle for all kinds: the values have a fixed size.</summary>
    public void UnpackOld(ref BitReaderLE r)
    {
        ReadOnlySpan<byte> sizes = [4, 8, 8, 5, 5, 11, 11, 4, 4, 7];
        for (int kind = 0; kind < Kinds; kind++)
        {
            int bits = sizes[kind], zero = kind is OldMotionX or OldMotionY or OldInterDc ? 1 << bits - 1 : 0;
            if (bits > 8)
            {
                var values = Begin(ref r, kind, 2);
                for (int i = 0; i < values.Length; i += 2) BinaryPrimitives.WriteInt16LittleEndian(values[i..], (short)((int)r.Read(bits) - zero));
            }
            else
            {
                var values = Begin(ref r, kind);
                for (int i = 0; i < values.Length; i++) values[i] = (byte)((int)r.Read(bits) - zero);
            }
        }
    }
}
