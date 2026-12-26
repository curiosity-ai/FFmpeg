// Port of av_timecode_get_smpte and av_timecode_make_smpte_tc_string2 of libavutil/timecode.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.HdrMetadata;

/// <summary>Time codes of SMPTE ST 12-1, as in the frame side data S12M_TIMECODE: a count and up to three codes.</summary>
public static class S12mTimecode
{
    public const int FrameSideDataType = 16;

    private static int Compare(Rational rate, int fps) => ((long)rate.Num).CompareTo((long)fps * rate.Den);

    public static uint Create(Rational rate, bool drop, int hh, int mm, int ss, int ff)
    {
        uint tc = 0;
        // the frame number counts pairs above 30 frames per second; one bit tells the first from the second
        if (rate.Den > 0 && Compare(rate, 30) > 0)
        {
            if (ff % 2 == 1) tc = Compare(rate, 50) == 0 ? 1u << 7 : 1u << 23;
            ff /= 2;
        }
        (hh, mm, ss, ff) = (hh % 24, Math.Clamp(mm, 0, 59), Math.Clamp(ss, 0, 59), ff % 40);
        return tc | (drop ? 1u << 30 : 0) | (uint)(ff / 10 << 28 | ff % 10 << 24 | ss / 10 << 20 | ss % 10 << 16 | mm / 10 << 12 | mm % 10 << 8 | hh / 10 << 4 | hh % 10);
    }

    public static string ToText(uint tc, Rational rate)
    {
        static uint Bcd(uint v) => (v & 15) > 9 || v >> 4 > 9 ? 0 : (v >> 4) * 10 + (v & 15);
        uint hh = Bcd(tc & 0x3f), mm = Bcd(tc >> 8 & 0x7f), ss = Bcd(tc >> 16 & 0x7f), ff = Bcd(tc >> 24 & 0x3f);
        if (rate.Den > 0 && Compare(rate, 30) > 0)
        {
            ff <<= 1;
            ff += (Compare(rate, 50) == 0 ? tc >> 7 : tc >> 23) & 1;
        }
        return $"{hh:00}:{mm:00}:{ss:00}{((tc & 1 << 30) != 0 ? ';' : ':')}{ff:00}";
    }

    /// <summary>Adds the side data, and the last code as metadata.</summary>
    internal static void Attach(Frame f, ReadOnlySpan<uint> codes, Rational rate, ulong preferPacket)
    {
        if ((preferPacket >> FrameSideDataType & 1) != 0 && f.SideData is { } old && old.Exists(static x => x.Type == FrameSideDataType)) return;
        var d = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(d, codes.Length);
        for (int i = 0; i < codes.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(4 * i + 4), codes[i]);
        SideDataPreference.Add(f, new(FrameSideDataType, d), preferPacket);
        if (codes.Length > 0) (f.Metadata ??= [])["timecode"] = ToText(codes[^1], rate);
    }
}
