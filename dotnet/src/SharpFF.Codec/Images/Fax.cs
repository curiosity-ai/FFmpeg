// Port of libavcodec/faxcompr.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Images;

/// <summary>CCITT Group 3 (1-D, 2-D), Group 4 and modified Huffman RLE decoder. Output is one bit per pixel, 0 for white.</summary>
internal sealed class FaxDecoder
{
    public const int Rle = 2, G3 = 3, G4 = 4;
    private const int Symbols = 104, TableBits = 13;

    private static ReadOnlySpan<byte> CodeBits =>
    [
        0x35, 0x07, 0x07, 0x08, 0x0B, 0x0C, 0x0E, 0x0F, 0x13, 0x14, 0x07, 0x08, 0x08, 0x03, 0x34, 0x35, 0x2A, 0x2B, 0x27, 0x0C, 0x08, 0x17, 0x03, 0x04, 0x28, 0x2B,
        0x13, 0x24, 0x18, 0x02, 0x03, 0x1A, 0x1B, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x28, 0x29, 0x2A, 0x2B, 0x2C, 0x2D, 0x04, 0x05, 0x0A, 0x0B, 0x52, 0x53, 0x54,
        0x55, 0x24, 0x25, 0x58, 0x59, 0x5A, 0x5B, 0x4A, 0x4B, 0x32, 0x33, 0x34, 0x1B, 0x12, 0x17, 0x37, 0x36, 0x37, 0x64, 0x65, 0x68, 0x67, 0xCC, 0xCD, 0xD2, 0xD3,
        0xD4, 0xD5, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA, 0xDB, 0x98, 0x99, 0x9A, 0x18, 0x9B, 0x08, 0x0C, 0x0D, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x1C, 0x1D, 0x1E, 0x1F,
        0x37, 0x02, 0x03, 0x02, 0x03, 0x03, 0x02, 0x03, 0x05, 0x04, 0x04, 0x05, 0x07, 0x04, 0x07, 0x18, 0x17, 0x18, 0x08, 0x67, 0x68, 0x6C, 0x37, 0x28, 0x17, 0x18,
        0xCA, 0xCB, 0xCC, 0xCD, 0x68, 0x69, 0x6A, 0x6B, 0xD2, 0xD3, 0xD4, 0xD5, 0xD6, 0xD7, 0x6C, 0x6D, 0xDA, 0xDB, 0x54, 0x55, 0x56, 0x57, 0x64, 0x65, 0x52, 0x53,
        0x24, 0x37, 0x38, 0x27, 0x28, 0x58, 0x59, 0x2B, 0x2C, 0x5A, 0x66, 0x67, 0x0F, 0xC8, 0xC9, 0x5B, 0x33, 0x34, 0x35, 0x6C, 0x6D, 0x4A, 0x4B, 0x4C, 0x4D, 0x72,
        0x73, 0x74, 0x75, 0x76, 0x77, 0x52, 0x53, 0x54, 0x55, 0x5A, 0x5B, 0x64, 0x65, 0x08, 0x0C, 0x0D, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x1C, 0x1D, 0x1E, 0x1F,
    ];
    private static ReadOnlySpan<byte> CodeLengths =>
    [
        8, 6, 4, 4, 4, 4, 4, 4, 5, 5, 5, 5, 6, 6, 6, 6, 6, 6, 7, 7, 7, 7, 7, 7, 7, 7,
        7, 7, 7, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8,
        8, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8, 5, 5, 6, 7, 8, 8, 8, 8, 8, 8, 9, 9, 9, 9,
        9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 6, 9, 11, 11, 11, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12,
        10, 3, 2, 2, 3, 4, 4, 5, 6, 6, 7, 7, 7, 8, 8, 9, 10, 10, 10, 11, 11, 11, 11, 11, 11, 11,
        12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12,
        12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 10, 12, 12, 12, 12, 12, 12, 13, 13, 13, 13, 13, 13, 13,
        13, 13, 13, 13, 13, 13, 13, 13, 13, 13, 13, 13, 13, 11, 11, 11, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12,
    ];
    private static ReadOnlySpan<byte> ModeBits => [1, 1, 2, 2, 2, 1, 3, 3, 3, 1, 1];
    private static ReadOnlySpan<byte> ModeLengths => [4, 3, 7, 6, 3, 1, 3, 6, 7, 7, 9];

    /// <summary>symbol &lt;&lt; 8 | length for white and black runs; -1 with the 9 bits C has consumed by then, or none, for unused codes.</summary>
    private static readonly int[][] RunTables = [BuildRuns(0), BuildRuns(1)];
    private static readonly int[] ModeTable = Build(ModeBits, ModeLengths, 9, false);

    private static int[] BuildRuns(int color) =>
        Build(CodeBits.Slice(color * Symbols, Symbols), CodeLengths.Slice(color * Symbols, Symbols), TableBits, true);

    private static int[] Build(ReadOnlySpan<byte> bits, ReadOnlySpan<byte> lengths, int tableBits, bool runs)
    {
        var t = new int[1 << tableBits];
        t.AsSpan().Fill(-1 << 8);
        for (int i = 0; i < bits.Length; i++)
            if (lengths[i] > 9) t.AsSpan(bits[i] >> (lengths[i] - 9) << (tableBits - 9), 1 << (tableBits - 9)).Fill(-1 << 8 | 9);
        for (int i = 0; i < bits.Length; i++)
        {
            int symbol = !runs || i < 64 ? i : (i - 63) * 64;
            t.AsSpan(bits[i] << (tableBits - lengths[i]), 1 << (tableBits - lengths[i])).Fill(symbol << 8 | lengths[i]);
        }
        return t;
    }

    private ref struct Bits(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        public int Pos;
        public readonly int Left => _data.Length * 8 - Pos;

        /// <summary>At most 16 bits; zeros after the end.</summary>
        public readonly int Show(int n)
        {
            int at = Pos >> 3;
            uint v = 0;
            for (int i = 0; i < 3; i++) v = v << 8 | (at + i < _data.Length ? _data[at + i] : 0u);
            return (int)(v << (8 + (Pos & 7)) >> (32 - n));
        }

        public int Read(int n)
        {
            int v = Show(n);
            Pos += n;
            return v;
        }

        public int Code(int[] table, int bits)
        {
            int e = table[Show(bits)];
            Pos += e & 0xFF;
            return e >> 8;
        }
    }

    private int[] _runs = [], _ref = [];
    private int _width, _count;

    /// <summary>ff_ccitt_unpack; false when a Group 4 line is damaged (the rows before it are complete).</summary>
    public bool Decode(ReadOnlySpan<byte> src, Span<byte> dst, int stride, int width, int height, int compression, int options)
    {
        if (src.Length > int.MaxValue / 8 - 8) throw SharpFFException.InvalidData("fax: strip too large");
        if (_runs.Length < width + 2) (_runs, _ref) = (new int[width + 2], new int[width + 2]);
        _width = width;
        _ref.AsSpan(0, Math.Min(3, width + 2)).Clear();
        _ref[0] = width;
        var b = new Bits(src);
        bool eol = b.Show(12) == 1 || b.Show(16) == 1;
        for (int y = 0; y < height; y++)
        {
            bool ok;
            _count = 0;
            if (compression == G4)
            {
                if (!Line2D(ref b)) return false;
                ok = true;
            }
            else
            {
                if (compression != Rle && eol && !FindSync(ref b)) break;
                ok = compression == Rle || (options & 1) == 0 || b.Read(1) != 0 ? Line1D(ref b) : Line2D(ref b);
                if (compression == Rle) b.Pos = b.Pos + 7 & ~7;
            }
            if (ok) (_runs, _ref) = (_ref, _runs);
            PutLine(dst.Slice(y * stride, (width + 7) >> 3), width, _ref);
        }
        return true;
    }

    private static bool FindSync(ref Bits b)
    {
        uint state = uint.MaxValue;
        while (b.Left > 0)
        {
            state = state << 1 | (uint)b.Read(1);
            if ((state & 0xFFF) == 1) return true;
        }
        return false;
    }

    /// <summary>Appends a run; false when the array is full, which C treats as an error.</summary>
    private bool Add(int run)
    {
        _runs[_count++] = run;
        return _count < _width + 2;
    }

    private bool Line1D(ref Bits b)
    {
        int mode = 0, left = _width;
        uint run = 0;
        while (true)
        {
            if (b.Left <= 0) return false;
            int t = b.Code(RunTables[mode], TableBits);
            run += (uint)t;
            if (t < 0)
            {
                if (b.Left <= 12 || b.Show(12) != 15) return false;
                b.Pos += 12;
                int r = Uncompressed(ref b, ref left, ref mode);
                if (r < 0) return false;
                if (r > 0) break;
            }
            else if (t < 64)
            {
                if (!Add((int)run)) return false;
                if ((uint)left <= run)
                {
                    if ((uint)left == run) break;
                    return false;
                }
                left -= (int)run;
                run = 0;
                mode ^= 1;
            }
        }
        _runs[_count++] = 0;
        return true;
    }

    private bool Line2D(ref Bits b)
    {
        int mode = 0, saved = 0, at = 0, width = _width, offs = 0;
        int[] reference = _ref;
        int runOff = reference[at++];
        while (offs < width)
        {
            if (b.Left <= 0) return false;
            int code = b.Code(ModeTable, 9);
            if (code < 0) return false;
            if (code == 0) // pass mode
            {
                if (runOff < width) runOff += Ref(reference, at++);
                int run = runOff - offs;
                offs = runOff;
                if (runOff < width) runOff += Ref(reference, at++);
                if ((uint)offs > (uint)width) return false;
                saved += run;
            }
            else if (code == 1) // horizontal mode
            {
                for (int k = 0; k < 2; k++)
                {
                    uint run = 0;
                    int t;
                    do
                    {
                        if (b.Left <= 0) return false;
                        t = b.Code(RunTables[mode], TableBits);
                        if (t < 0) return false;
                        run += (uint)t;
                    } while (t >= 64);
                    if (!Add((int)run + saved)) return false;
                    saved = 0;
                    offs += (int)run;
                    if ((uint)offs > (uint)width || run > (uint)width) return false;
                    mode ^= 1;
                }
            }
            else if (code >= 9)
            {
                if (b.Left < 3 || b.Read(3) != 7 || code != 9 || saved != 0) return false;
                int left = width - offs, r = Uncompressed(ref b, ref left, ref mode);
                offs = width - left;
                if (r < 0) return false;
                if (r > 0) break;
            }
            else // vertical mode
            {
                int run = runOff - offs + (code - 5);
                runOff -= Ref(reference, --at);
                offs += run;
                if ((uint)offs > (uint)width || (uint)run > (uint)width) return false;
                if (!Add(run + saved)) return false;
                saved = 0;
                mode ^= 1;
            }
            while (offs < width && runOff <= offs)
            {
                runOff += Ref(reference, at++);
                runOff += Ref(reference, at++);
            }
        }
        _runs[_count++] = saved;
        if (saved != 0)
        {
            if (_count >= width + 2) return false;
            _runs[_count++] = 0;
        }
        return true;
    }

    private static int Ref(int[] line, int i) => (uint)i < (uint)line.Length ? line[i] : throw SharpFFException.InvalidData("fax: reference line overrun");

    /// <summary>decode_uncompressed: -1 on errors, 1 at the end of the line.</summary>
    private int Uncompressed(ref Bits b, ref int left, ref int mode)
    {
        bool eob = false;
        int saved = 0, newMode = 0;
        do
        {
            int cw = 0, cwi;
            do
            {
                cwi = b.Show(11);
                if (cwi == 0) return -1;
                cwi = 10 - MathUtil.Log2((uint)cwi);
                if (b.Left < cwi + 1) return -1;
                b.Pos += cwi + 1;
                if (cwi > 5)
                {
                    newMode = b.Read(1);
                    eob = true;
                    cwi -= 6;
                }
                cw += cwi;
            } while (cwi == 5);
            for (int k = 0; k < 2; k++)
            {
                int code = k == 0 ? cw : eob ? 0 : 1;
                if (code == 0) continue;
                if (mode == 1 - k)
                {
                    if (!Add(saved) || (uint)left <= (uint)saved) return -1;
                    left -= saved;
                    saved = 0;
                    mode ^= 1;
                }
                saved += code;
            }
        } while (!eob);
        if (!Add(saved)) return -1;
        if ((uint)left <= (uint)saved) return left == saved ? 1 : -1;
        left -= saved;
        mode ^= 1;
        if (newMode != mode)
        {
            if (!Add(0)) return -1;
            mode = newMode;
        }
        return 0;
    }

    private static void PutLine(Span<byte> dst, int width, int[] runs)
    {
        dst.Clear();
        for (int x = 0, i = 0; x < width && i < runs.Length; i++)
        {
            int end = (int)Math.Min((uint)x + (uint)runs[i], (uint)width);
            if ((i & 1) != 0 && end > x)
            {
                int first = x >> 3, last = (end - 1) >> 3;
                byte head = (byte)(0xFF >> (x & 7)), tail = (byte)(0xFF << (7 - (end - 1 & 7)));
                if (first == last) dst[first] |= (byte)(head & tail);
                else
                {
                    dst[first] |= head;
                    dst[(first + 1)..last].Fill(0xFF);
                    dst[last] |= tail;
                }
            }
            x = end;
        }
    }
}
