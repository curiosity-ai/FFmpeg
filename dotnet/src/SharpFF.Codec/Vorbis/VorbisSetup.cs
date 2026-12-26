// Port of the header parsing of libavcodec/vorbisdec.c, and of libavcodec/vorbis.c (LGPL-2.1-or-later).
using System.Numerics;
using SharpFF.Util;

namespace SharpFF.Codec.Vorbis;

internal sealed class VorbisCodebook
{
    public int Dimensions;
    public Vlc Vlc = null!;
    public float[]? Vectors;
}

/// <summary>vorbis_floor1_entry.</summary>
internal struct Floor1Entry
{
    public int X, Sort, Low, High;
}

internal sealed class VorbisFloor
{
    public int Type;

    // floor 0
    public int Order, Rate, BarkMapSize, AmplitudeBits, AmplitudeOffset;
    public byte[] BookList = [];
    public readonly int[][] Map = new int[2][];
    public float[] Lsp = [];

    // floor 1
    public byte[] PartitionClass = [];
    public readonly byte[] ClassDimensions = new byte[16], ClassSubclasses = new byte[16], ClassMasterbook = new byte[16];
    public readonly short[] SubclassBooks = new short[16 * 8];
    public int Multiplier;
    public Floor1Entry[] List = [];
}

internal sealed class VorbisResidue
{
    public int Type, Begin, End, PartitionSize, Classifications, ClassBook, MaxPass, Partitions;
    public readonly short[] Books = new short[64 * 8];
    public byte[] Classifs = [];
}

internal sealed class VorbisMapping
{
    public int Submaps;
    public byte[] Magnitude = [], Angle = [], Mux = [];
    public readonly byte[] SubmapFloor = new byte[16], SubmapResidue = new byte[16];
}

/// <summary>The identification and setup headers.</summary>
internal sealed class VorbisSetup
{
    private const int MaxVlcs = 1 << 16;

    public int Channels, SampleRate;
    public readonly int[] BlockSize = new int[2];
    public VorbisCodebook[] Codebooks = [];
    public VorbisFloor[] Floors = [];
    public VorbisResidue[] Residues = [];
    public VorbisMapping[] Mappings = [];
    public (int BlockFlag, int Mapping)[] Modes = [];
    public bool HasSetup => Modes.Length > 0;

    /// <summary>ilog of vorbis.h: bits needed to store i.</summary>
    public static int Ilog(uint i) => i == 0 ? 0 : 32 - BitOperations.LeadingZeroCount(i);

    private static SharpFFException Corrupt(string what) => SharpFFException.InvalidData($"Vorbis header packet corrupt ({what})");

    private static int Index(ref BitReaderLE gb, int bits, int limit)
    {
        int idx = (int)gb.Read(bits);
        return idx < limit ? idx : throw Corrupt($"index value {idx} out of range (0 - {limit - 1})");
    }

    private static float Float(uint val)
    {
        float mant = val & 0x1fffff;
        if ((val & 0x80000000) != 0) mant = -mant;
        return MathF.ScaleB(mant, (int)((val & 0x7fe00000) >> 21) - 20 - 768);
    }

    /// <summary>vorbis_parse_id_hdr; the packet starts with its type byte.</summary>
    public static VorbisSetup ParseIdentification(ReadOnlySpan<byte> d)
    {
        if (d.Length < 7 || !d[1..].StartsWith("vorbis"u8)) throw Corrupt("no vorbis signature");
        var gb = new BitReaderLE(d[7..]);
        gb.Read(32); // version
        var s = new VorbisSetup { Channels = (int)gb.Read(8), SampleRate = (int)gb.Read(32) };
        if (s.Channels == 0) throw Corrupt("invalid number of channels");
        if (s.SampleRate == 0) throw Corrupt("invalid sample rate");
        gb.Skip(96); // bitrates
        int bl0 = (int)gb.Read(4), bl1 = (int)gb.Read(4);
        if (bl0 is > 13 or < 6 || bl1 is > 13 or < 6 || bl1 < bl0) throw Corrupt("illegal blocksize");
        (s.BlockSize[0], s.BlockSize[1]) = (1 << bl0, 1 << bl1);
        return gb.ReadBit() ? s : throw Corrupt("framing flag not set");
    }

    /// <summary>vorbis_parse_setup_hdr.</summary>
    public void ParseSetup(ReadOnlySpan<byte> d)
    {
        if (d.Length < 7 || !d[1..].StartsWith("vorbis"u8)) throw Corrupt("no vorbis signature");
        var gb = new BitReaderLE(d[7..]);
        ParseCodebooks(ref gb);
        for (int n = (int)gb.Read(6) + 1; n > 0; n--) if (gb.Read(16) != 0) throw Corrupt("time domain transforms");
        ParseFloors(ref gb);
        ParseResidues(ref gb);
        ParseMappings(ref gb);
        var modes = new (int, int)[gb.Read(6) + 1];
        for (int i = 0; i < modes.Length; i++)
        {
            int flag = (int)gb.Read(1);
            if (gb.Read(32) != 0) Log.Warn("Invalid mode: windowtype and transformtype must be 0");
            modes[i] = (flag, Index(ref gb, 8, Mappings.Length));
        }
        if (!gb.ReadBit()) throw Corrupt("framing flag");
        Modes = modes;
    }

    /// <summary>ff_vorbis_nth_root.</summary>
    private static int NthRoot(uint x, int n)
    {
        uint ret = 0, j;
        do
        {
            j = ++ret;
            for (int i = 0; i < n - 1; i++) j *= ret;
        } while (j <= x);
        return (int)ret - 1;
    }

    /// <summary>ff_vorbis_len2vlc: codes from code lengths; false for an over- or underspecified tree.</summary>
    private static bool LengthsToCodes(ReadOnlySpan<byte> bits, Span<uint> codes)
    {
        Span<uint> exits = stackalloc uint[33];
        exits.Clear();
        int num = bits.Length, p = bits.IndexOfAnyExcept((byte)0);
        if (p < 0) return true;
        codes[p] = 0;
        for (int i = 0; i < bits[p]; i++) exits[i + 1] = 1u << i;
        p++;
        if (!bits[p..].ContainsAnyExcept((byte)0)) return true;
        for (; p < num; p++)
        {
            if (bits[p] == 0) continue;
            // the node which the tree can grow further from
            int i = bits[p];
            while (i > 0 && exits[i] == 0) i--;
            if (i == 0) return false;
            uint code = exits[i];
            exits[i] = 0;
            for (int j = i + 1; j <= bits[p]; j++) exits[j] = code + (1u << (j - 1));
            codes[p] = code;
        }
        return !exits[1..].ContainsAnyExcept(0u);
    }

    private void ParseCodebooks(ref BitReaderLE gb)
    {
        Codebooks = new VorbisCodebook[gb.Read(8) + 1];
        var lengths = new byte[MaxVlcs];
        var codes = new uint[MaxVlcs];
        var multiplicands = new ushort[MaxVlcs];
        for (int cb = 0; cb < Codebooks.Length; cb++)
        {
            var book = Codebooks[cb] = new();
            if (gb.Read(24) != 0x564342) throw Corrupt($"codebook {cb}");
            int dim = book.Dimensions = (byte)gb.Read(16);
            if (dim is > 16 or 0) throw Corrupt($"invalid dimension of codebook {cb}");
            int entries = (int)gb.Read(24), used;
            if (entries > MaxVlcs) throw Corrupt($"codebook {cb} has too many entries");
            if (!gb.ReadBit())
            {
                bool sparse = gb.ReadBit();
                used = 0;
                for (int i = 0; i < entries; i++)
                {
                    lengths[i] = !sparse || gb.ReadBit() ? (byte)(gb.Read(5) + 1) : (byte)0;
                    if (lengths[i] != 0) used++;
                }
            }
            else
            {
                used = entries;
                int current = 0;
                for (int length = (int)gb.Read(5) + 1; current < used && length <= 32; length++)
                {
                    int number = (int)gb.Read(Ilog((uint)(entries - current)));
                    if (number > used - current) throw Corrupt("more codelengths than codes in codebook");
                    lengths.AsSpan(current, number).Fill((byte)length);
                    current += number;
                }
            }

            int lookup = (int)gb.Read(4);
            if (lookup > 1) throw Corrupt("codebook lookup type not supported");
            if (lookup == 1)
            {
                int values = NthRoot((uint)entries, dim);
                float min = Float(gb.Read(32)), delta = Float(gb.Read(32));
                int valueBits = (int)gb.Read(4) + 1;
                bool sequence = gb.ReadBit();
                if (!float.IsFinite(min) || !float.IsFinite(delta)) throw Corrupt("codebook values");
                for (int i = 0; i < values; i++) multiplicands[i] = (ushort)gb.Read(valueBits);
                if (gb.BitsLeft < 0) throw Corrupt("truncated codebooks");
                // Weed out unused codes and build the vectors
                var v = book.Vectors = used > 0 ? new float[used * dim] : null;
                int j = 0;
                for (int i = 0; i < entries; i++)
                {
                    if (lengths[i] == 0) continue;
                    float last = 0;
                    for (int k = 0, offset = i; k < dim; k++, offset /= values)
                    {
                        float x = v![j * dim + k] = multiplicands[offset % values] * delta + min + last;
                        if (sequence) last = x;
                    }
                    lengths[j++] = lengths[i];
                }
                entries = used;
            }

            if (!LengthsToCodes(lengths.AsSpan(0, entries), codes)) throw Corrupt("invalid code lengths");
            int max = 0;
            foreach (byte l in lengths.AsSpan(0, entries)) max = Math.Max(max, l);
            book.Vlc = Vlc.Create(max > 24 ? 11 : 8, lengths.AsSpan(0, entries), codes, littleEndian: true);
        }
    }

    private void ParseFloors(ref BitReaderLE gb)
    {
        Floors = new VorbisFloor[gb.Read(6) + 1];
        for (int i = 0; i < Floors.Length; i++)
        {
            var f = Floors[i] = new() { Type = (int)gb.Read(16) };
            if (f.Type == 1) ParseFloor1(ref gb, f);
            else if (f.Type == 0) ParseFloor0(ref gb, f);
            else throw Corrupt("invalid floor type");
        }
    }

    private void ParseFloor1(ref BitReaderLE gb, VorbisFloor f)
    {
        f.PartitionClass = new byte[gb.Read(5)];
        int maxClass = -1;
        foreach (ref byte c in f.PartitionClass.AsSpan()) maxClass = Math.Max(maxClass, c = (byte)gb.Read(4));
        for (int j = 0; j <= maxClass; j++)
        {
            f.ClassDimensions[j] = (byte)(gb.Read(3) + 1);
            f.ClassSubclasses[j] = (byte)gb.Read(2);
            if (f.ClassSubclasses[j] != 0) f.ClassMasterbook[j] = (byte)Index(ref gb, 8, Codebooks.Length);
            for (int k = 0; k < 1 << f.ClassSubclasses[j]; k++)
            {
                int book = (int)gb.Read(8) - 1;
                if (book >= Codebooks.Length) throw Corrupt("floor book out of range");
                f.SubclassBooks[j * 8 + k] = (short)book;
            }
        }
        f.Multiplier = (int)gb.Read(2) + 1;
        int dim = 2;
        foreach (byte c in f.PartitionClass) dim += f.ClassDimensions[c];
        var l = f.List = new Floor1Entry[dim];
        int rangeBits = (int)gb.Read(4), rangeMax = 1 << rangeBits;
        if (rangeBits == 0 && f.PartitionClass.Length > 0) throw Corrupt("floor rangebits value of 0");
        if (rangeMax > BlockSize[1] / 2) throw Corrupt("floor value too large for blocksize");
        l[1].X = rangeMax;
        for (int j = 2; j < dim; j++) l[j].X = (int)gb.Read(rangeBits);

        // ff_vorbis_ready_floor1_list
        l[1].Sort = 1;
        for (int i = 2; i < dim; i++)
        {
            l[i].High = 1;
            l[i].Sort = i;
            for (int j = 2; j < i; j++)
            {
                int x = l[j].X;
                if (x < l[i].X)
                {
                    if (x > l[l[i].Low].X) l[i].Low = j;
                }
                else if (x < l[l[i].High].X) l[i].High = j;
            }
        }
        for (int i = 0; i < dim - 1; i++)
            for (int j = i + 1; j < dim; j++)
            {
                if (l[i].X == l[j].X) throw Corrupt("duplicate value in floor 1 X coordinates");
                if (l[l[i].Sort].X > l[l[j].Sort].X) (l[i].Sort, l[j].Sort) = (l[j].Sort, l[i].Sort);
            }
    }

    private void ParseFloor0(ref BitReaderLE gb, VorbisFloor f)
    {
        f.Order = (int)gb.Read(8);
        f.Rate = (int)gb.Read(16);
        f.BarkMapSize = (int)gb.Read(16);
        if (f.Order == 0 || f.Rate == 0 || f.BarkMapSize == 0) throw Corrupt("floor 0 parameters");
        f.AmplitudeBits = (int)gb.Read(6);
        f.AmplitudeOffset = (int)gb.Read(8);
        f.BookList = new byte[gb.Read(4) + 1];
        int maxDim = 0;
        foreach (ref byte b in f.BookList.AsSpan())
        {
            b = (byte)Index(ref gb, 8, Codebooks.Length);
            maxDim = Math.Max(maxDim, Codebooks[b].Dimensions);
        }
        for (int flag = 0; flag < 2; flag++)
        {   // create_map
            int n = BlockSize[flag] / 2;
            var map = f.Map[flag] = new int[n + 1];
            for (int i = 0; i < n; i++)
                map[i] = Math.Min((int)Math.Floor(Bark(f.Rate * i / (2.0f * n)) * (f.BarkMapSize / Bark(f.Rate / 2.0f))), f.BarkMapSize - 1);
            map[n] = -1;
        }
        f.Lsp = new float[f.Order + 1 + maxDim];

        static double Bark(float x) => 13.1f * Math.Atan(0.00074f * x) + 2.24f * Math.Atan(1.85e-8f * x * x) + 1e-4f * x;
    }

    private void ParseResidues(ref BitReaderLE gb)
    {
        Residues = new VorbisResidue[gb.Read(6) + 1];
        Span<byte> cascade = stackalloc byte[64];
        for (int i = 0; i < Residues.Length; i++)
        {
            var r = Residues[i] = new() { Type = (int)gb.Read(16), Begin = (int)gb.Read(24), End = (int)gb.Read(24), PartitionSize = (int)gb.Read(24) + 1 };
            if (r.Begin > r.End || (r.End - r.Begin) / r.PartitionSize > 65535) throw Corrupt("residue partition out of bounds");
            r.Classifications = (int)gb.Read(6) + 1;
            r.ClassBook = Index(ref gb, 8, Codebooks.Length);
            r.Partitions = (r.End - r.Begin) / r.PartitionSize;
            for (int j = 0; j < r.Classifications; j++)
            {
                uint low = gb.Read(3);
                cascade[j] = (byte)(gb.ReadBit() ? gb.Read(5) << 3 | low : low);
            }
            for (int j = 0; j < r.Classifications; j++)
                for (int k = 0; k < 8; k++)
                {
                    bool used = (cascade[j] >> k & 1) != 0;
                    r.Books[j * 8 + k] = used ? (short)Index(ref gb, 8, Codebooks.Length) : (short)-1;
                    if (used) r.MaxPass = Math.Max(r.MaxPass, k);
                }
        }
    }

    private void ParseMappings(ref BitReaderLE gb)
    {
        Mappings = new VorbisMapping[gb.Read(6) + 1];
        for (int i = 0; i < Mappings.Length; i++)
        {
            var m = Mappings[i] = new();
            if (gb.Read(16) != 0) throw Corrupt("mapping type");
            m.Submaps = gb.ReadBit() ? (int)gb.Read(4) + 1 : 1;
            if (gb.ReadBit())
            {
                int steps = (int)gb.Read(8) + 1, bits = Ilog((uint)Channels - 1);
                if (Channels < 2) throw Corrupt("square polar channel mapping with less than two channels");
                (m.Magnitude, m.Angle) = (new byte[steps], new byte[steps]);
                for (int j = 0; j < steps; j++)
                {
                    m.Magnitude[j] = (byte)Index(ref gb, bits, Channels);
                    m.Angle[j] = (byte)Index(ref gb, bits, Channels);
                }
            }
            if (gb.Read(2) != 0) throw Corrupt("mapping setup data invalid");
            m.Mux = new byte[Channels];
            if (m.Submaps > 1) for (int j = 0; j < Channels; j++) m.Mux[j] = (byte)gb.Read(4);
            for (int j = 0; j < m.Submaps; j++)
            {
                gb.Skip(8);
                m.SubmapFloor[j] = (byte)Index(ref gb, 8, Floors.Length);
                m.SubmapResidue[j] = (byte)Index(ref gb, 8, Residues.Length);
            }
        }
    }
}
