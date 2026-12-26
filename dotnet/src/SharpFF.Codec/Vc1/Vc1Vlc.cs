// Port of vc1_init_static in libavcodec/vc1dec.c and of msmp4_vc1_vlcs_init in libavcodec/msmpeg4_vc1_data.c (LGPL-2.1-or-later).
using System.Numerics;
using SharpFF.Codec.Mpeg4;

namespace SharpFF.Codec.Vc1;

internal static partial class Vc1Tables
{
    internal static ReadOnlySpan<byte> Wmv1Scantable => Mpeg4Tables.Wmv1Scan;
    internal static readonly byte[] Wmv2ScantableA = Mpeg4Tables.Wmv2ScanA[..64].ToArray(), Wmv2ScantableB = Mpeg4Tables.Wmv2ScanB[..64].ToArray();

    private static Vlc[] Set<T>(int tables, int bits, int stride, byte[] lengths, T[] codes) where T : INumberBase<T>
    {
        var r = new Vlc[tables];
        var c = new uint[stride];
        for (int i = 0; i < tables; i++)
        {
            for (int j = 0; j < stride; j++) c[j] = uint.CreateTruncating(codes[i * stride + j]);
            r[i] = Vlc.Create(bits, lengths.AsSpan(i * stride, stride), c);
        }
        return r;
    }

    /// <summary>Tables of (code, length) pairs.</summary>
    private static Vlc Pairs<T>(int bits, int count, ReadOnlySpan<T> t) where T : INumberBase<T>
    {
        var c = new uint[count];
        var l = new byte[count];
        for (int j = 0; j < count; j++) (c[j], l[j]) = (uint.CreateTruncating(t[2 * j]), byte.CreateTruncating(t[2 * j + 1]));
        return Vlc.Create(bits, l, c);
    }

    internal static readonly Vlc Vc1Norm2Vlc = Set(1, 3, 4, Vc1Norm2Bits, Vc1Norm2Codes)[0], Vc1Norm6Vlc = Set(1, 9, 64, Vc1Norm6Bits, Vc1Norm6Codes)[0], Vc1ImodeVlc = Set(1, 4, 7, Vc1ImodeBits, Vc1ImodeCodes)[0];
    internal static readonly Vlc[] Vc1TtmbVlc = Set(3, 9, 16, Vc1TtmbBits, Vc1TtmbCodes), Vc1TtblkVlc = Set(3, 5, 8, Vc1TtblkBits, Vc1TtblkCodes), Vc1SubblkpatVlc = Set(3, 6, 15, Vc1SubblkpatBits, Vc1SubblkpatCodes);
    internal static readonly Vlc[] Vc1_4mvBlockPatternVlc = Set(4, 6, 16, Vc1_4mvBlockPatternBits, Vc1_4mvBlockPatternCodes), Vc1CbpcyPVlc = Set(4, 9, 64, Vc1CbpcyPBits, Vc1CbpcyPCodes),
        Vc1MvDiffVlc = Set(4, 9, 73, Vc1MvDiffBits, Vc1MvDiffCodes), Vc1Intfr4mvMbmodeVlc = Set(4, 9, 15, Vc1Intfr4mvMbmodeBits, Vc1Intfr4mvMbmodeCodes),
        Vc1IntfrNon4mvMbmodeVlc = Set(4, 6, 9, Vc1IntfrNon4mvMbmodeBits, Vc1IntfrNon4mvMbmodeCodes), Vc1_1refMvdataVlc = Set(4, 9, 72, Vc1_1refMvdataBits, Vc1_1refMvdataCodes),
        Vc1_2mvBlockPatternVlc = Set(4, 3, 4, Vc1_2mvBlockPatternBits, Vc1_2mvBlockPatternCodes);
    internal static readonly Vlc[] Vc1_2refMvdataVlc = Set(8, 9, 126, Vc1_2refMvdataBits, Vc1_2refMvdataCodes), Vc1IcbpcyVlc = Set(8, 9, 63, Vc1IcbpcyPBits, Vc1IcbpcyPCodes),
        Vc1IfMmvMbmodeVlc = Set(8, 5, 8, Vc1IfMmvMbmodeBits, Vc1IfMmvMbmodeCodes), Vc1If1mvMbmodeVlc = Set(8, 5, 6, Vc1If1mvMbmodeBits, Vc1If1mvMbmodeCodes);
    internal static readonly Vlc[] Vc1AcCoeffTable = [.. Enumerable.Range(0, 8).Select(i => Pairs<uint>(9, Vc1AcSizes[i], Vc1AcTables.AsSpan(i * 372, 372)))];
    /// <summary>[dc_table_index][chroma].</summary>
    internal static readonly Vlc[] Msmp4DcVlc = [.. Enumerable.Range(0, 4).Select(i => Pairs(9, 120, Mpeg4Tables.MsDc.Slice(i * 240, 240)))];
    internal static readonly Vlc Msmp4MbIVlc = Pairs(9, 64, Mpeg4Tables.MsMbI);
}
