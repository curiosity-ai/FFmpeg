// Port of libavcodec/dnxhddata.c and dnxhddata.h (LGPL-2.1-or-later).
using System.Buffers.Binary;

namespace SharpFF.Codec.Dnxhd;

/// <summary>CIDEntry: the parameters of one compression id with its code tables in decoder form. Width, sizes and depth are 0 when they vary.</summary>
internal sealed class DnxhdCid
{
    /// <summary>Lookup bits of <see cref="Ac"/>.</summary>
    public const int AcBits = 11;
    public const int EndOfBlock = 4, LongCode = 8;

    public readonly int Id, Width, Height, FrameSize, CodingUnitSize, BitDepth, IndexBits, ScaleNum, ScaleDen, EobIndex;
    public readonly byte[] LumaWeight, ChromaWeight, AcInfo;
    /// <summary>Per prefix: level &lt;&lt; 16 | flags &lt;&lt; 8 | code length. Codes longer than the prefix have the flag LongCode.</summary>
    public readonly int[] Ac = new int[1 << AcBits];
    /// <summary>Per 10 bit prefix: run &lt;&lt; 8 | code length.</summary>
    public readonly int[] Run = new int[1024];
    public readonly Vlc LongAc;
    private readonly byte[] _dcCodes, _dcBits;
    /// <summary>The codes as in C, for the encoder.</summary>
    public readonly ushort[] AcCodes, RunCodes;
    public readonly byte[] AcLengths, RunLengths, Runs;
    public ReadOnlySpan<byte> DcCodes => _dcCodes;
    public ReadOnlySpan<byte> DcLengths => _dcBits;
    private Vlc? _dc8, _dc10;

    public DnxhdCid(int id, int width, int height, int frameSize, int codingUnitSize, int bitDepth, int indexBits, int eobIndex, int scaleNum, int scaleDen,
        ReadOnlySpan<byte> lumaWeight, ReadOnlySpan<byte> chromaWeight, ReadOnlySpan<byte> dcCodes, ReadOnlySpan<byte> dcBits,
        ReadOnlySpan<ushort> acCodes, ReadOnlySpan<byte> acBits, ReadOnlySpan<byte> acInfo, ReadOnlySpan<ushort> runCodes, ReadOnlySpan<byte> runBits, ReadOnlySpan<byte> run)
    {
        (Id, Width, Height, FrameSize, CodingUnitSize, BitDepth, IndexBits, EobIndex) = (id, width, height, frameSize, codingUnitSize, bitDepth, indexBits, eobIndex);
        (ScaleNum, ScaleDen) = (scaleNum, scaleDen);
        (LumaWeight, ChromaWeight, AcInfo) = (lumaWeight.ToArray(), chromaWeight.ToArray(), acInfo.ToArray());
        (_dcCodes, _dcBits) = (dcCodes.ToArray(), dcBits.ToArray());
        (AcCodes, AcLengths, RunCodes, RunLengths, Runs) = (acCodes.ToArray(), acBits.ToArray(), runCodes.ToArray(), runBits.ToArray(), run.ToArray());

        Ac.AsSpan().Fill(LongCode << 8);
        for (int i = 0; i < acBits.Length; i++)
        {
            int len = acBits[i];
            if (len is 0 or > AcBits) continue;
            int flags = i == eobIndex ? EndOfBlock : acInfo[2 * i + 1];
            Ac.AsSpan(acCodes[i] << (AcBits - len), 1 << (AcBits - len)).Fill(acInfo[2 * i] << 16 | flags << 8 | len);
        }
        LongAc = Vlc.Create(9, acBits, Widen(acCodes));
        Run.AsSpan().Fill(-1 << 8);
        for (int i = 0; i < runBits.Length; i++)
            if (runBits[i] != 0) Run.AsSpan(runCodes[i] << (10 - runBits[i]), 1 << (10 - runBits[i])).Fill(run[i] << 8 | runBits[i]);
    }

    public Vlc Dc(int bitDepth) => bitDepth > 8 ? _dc10 ??= MakeDc(14) : _dc8 ??= MakeDc(12);

    private Vlc MakeDc(int count) => Vlc.Create(7, _dcBits.AsSpan(0, count), Widen(_dcCodes.AsSpan(0, count)));

    private static uint[] Widen<T>(ReadOnlySpan<T> s) where T : unmanaged, System.Numerics.INumber<T>
    {
        var r = new uint[s.Length];
        for (int i = 0; i < r.Length; i++) r[i] = uint.CreateTruncating(s[i]);
        return r;
    }

    private static uint[] Widen(Span<byte> s) => Widen((ReadOnlySpan<byte>)s);
}

public static partial class DnxhdTables
{
    private static readonly Dictionary<uint, DnxhdCid?> s_cache = [];

    /// <summary>ff_dnxhd_get_cid_table; null for an unknown id.</summary>
    internal static DnxhdCid? Get(uint cid)
    {
        if (cid is < 1235 or > 1274) return null;
        lock (s_cache)
        {
            if (!s_cache.TryGetValue(cid, out var c)) s_cache[cid] = c = Load(cid);
            return c;
        }
    }

    /// <summary>ff_dnxhd_get_frame_size, then ff_dnxhd_get_hr_frame_size for the ids of variable size. 0 or less: unknown.</summary>
    public static int FrameSize(uint cid, int w, int h)
    {
        if (Get(cid) is not { } c) return -1;
        if (c.FrameSize > 0) return c.FrameSize;
        if (c.ScaleDen == 0) return -1;
        int r = (int)((h + 15) / 16 * ((w + 15) / 16) * (long)c.ScaleNum / c.ScaleDen);
        return Math.Max((r + 2048) / 4096 * 4096, 8192);
    }

    /// <summary>ff_dnxhd_check_header_prefix_hr on the first 5 bytes of a frame, big endian.</summary>
    public static bool IsHrPrefix(ulong p) => (p & 0xFFFF0000FF) == 3 && (p >> 8 & 0xFFFF) is >= 0x280 and <= 0x2170 && (p >> 8 & 3) == 0;

    /// <summary>ff_dnxhd_check_header_prefix.</summary>
    public static bool IsPrefix(ulong p) => p is 0x0000028001 or 0x0000028002 || IsHrPrefix(p);

    /// <summary>The first 5 bytes as one number.</summary>
    public static ulong Prefix(ReadOnlySpan<byte> d) => (ulong)BinaryPrimitives.ReadUInt32BigEndian(d) << 8 | d[4];
}
