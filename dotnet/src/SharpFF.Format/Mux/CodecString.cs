// Port of libavformat/codecstring.c and the VP9 part of libavformat/vpcc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Mux;

/// <summary>RFC 6381 codec strings, for HLS and DASH manifests.</summary>
public static class CodecString
{
    /// <summary>get_vp9_level.</summary>
    public static int Vp9Level(CodecParameters par, Rational rate)
    {
        int size = unchecked(par.Width * par.Height);
        long samples = rate.Den == 0 ? 0 : (long)size * rate.Num / rate.Den;
        if (size <= 0) return 0;
        ReadOnlySpan<(long Rate, int Size, int Level)> t =
        [
            (829440, 36864, 10), (2764800, 73728, 11), (4608000, 122880, 20), (9216000, 245760, 21), (20736000, 552960, 30), (36864000, 983040, 31), (83558400, 2228224, 40),
            (160432128, 2228224, 41), (311951360, 8912896, 50), (588251136, 8912896, 51), (1176502272, 8912896, 52), (1176502272, 35651584, 60), (2353004544, 35651584, 61), (4706009088, 35651584, 62),
        ];
        foreach (var (r, s, level) in t) if (samples <= r && size <= s) return level;
        return 0;
    }

    /// <summary>ff_make_codec_str; null when the codec has no string.</summary>
    public static string? Make(CodecParameters par, Rational rate)
    {
        try
        {
            return par.CodecId switch
            {
                CodecId.Vp8 => "vp8",
                CodecId.Vp9 => Vp9(par, rate),
                CodecId.Vorbis => "vorbis",
                CodecId.Opus => "opus",
                CodecId.Flac => "flac",
                CodecId.H264 => H264(par),
                CodecId.Hevc => Hevc(par),
                CodecId.Lcevc when Codec.Parsers.LcevcConfig.Parse(par.ExtraData) is var c => $"lvc1.vprf{c.Profile}.vlev{c.Level}",
                CodecId.Av1 => Av1(par),
                CodecId.Mpeg4 => "mp4v.20",
                CodecId.Mp2 => "mp4a.40.33",
                CodecId.Mp3 => "mp4a.40.34",
                CodecId.Aac => $"mp4a.40.{AacObjectType(par)}",
                CodecId.Ac3 => "ac-3",
                CodecId.Eac3 => "ec-3",
                _ => null,
            };
        }
        catch (SharpFFException) { return null; }
    }

    private static string Vp9(CodecParameters par, Rational rate)
    {
        if (PixelFormats.TryGet(par.PixelFormat) is not { } desc) return "vp9";
        int depth = desc.Comp.Length == 0 ? 0 : desc.Comp[0].Depth, profile = par.Profile;
        bool half = desc.Log2ChromaW == 1 && desc.Log2ChromaH == 1;
        if (!half && (desc.Log2ChromaW, desc.Log2ChromaH) is not ((1, 0) or (0, 0))) return "vp9";
        if (profile == -99 && depth != 0) profile = (half ? 0 : 1) + (depth == 8 ? 0 : 2);
        return $"vp09.{profile:00}.{(par.Level == -99 ? Vp9Level(par, rate) : par.Level):00}.{depth:00}";
    }

    private static string? H264(CodecParameters par)
    {
        var d = par.ExtraData;
        if (d.Length < 4) return null;
        int p;
        if (d.Length > 4 && BinaryPrimitives.ReadUInt32BigEndian(d) == 1 && (d[4] & 31) == 7) p = 5;
        else if (d[0] == 0 && d[1] == 0 && d[2] == 1 && (d[3] & 31) == 7) p = 4;
        else if (d[0] == 1) p = 1;
        else return null;
        return d.Length < p + 3 ? null : $"{(par.CodecTag == Bytes.Tag("avc3") ? "avc3" : "avc1")}.{d[p]:x2}{d[p + 1]:x2}{d[p + 2]:x2}";
    }

    private static string? Hevc(CodecParameters par)
    {
        if (par.CodecTag != Bytes.Tag("hvc1") && par.CodecTag != Bytes.Tag("hev1") || par.ExtraData.Length == 0) return null;
        var (space, tier, profile, level, compatibility, constraints) = HevcConfig.ProfileTierLevel(par.ExtraData);
        if (profile == 0 || level == 0) return null;
        uint reversed = 0;
        for (int i = 0; i < 32; i++) reversed |= (compatibility >> i & 1) << (31 - i);
        var s = new StringBuilder(par.CodecTag == Bytes.Tag("hvc1") ? "hvc1." : "hev1.");
        if (space != 0) s.Append((char)('A' + space - 1));
        s.Append($"{profile}.{reversed:x}.{(tier ? 'H' : 'L')}{level}");
        int n = 6;
        while (n > 1 && Constraint(n - 1) == 0) n--;
        for (int i = 0; i < n; i++) s.Append($".{Constraint(i):x2}");
        return s.ToString();

        byte Constraint(int i) => (byte)(constraints >> (40 - 8 * i));
    }

    private static string? Av1(CodecParameters par)
    {
        if (par.ExtraData.Length == 0) return null;
        var q = Av1Obus.Sequence(par.ExtraData);
        var s = $"av01.{q.Profile}.{q.Level:00}{(q.Tier != 0 ? 'H' : 'M')}.{q.BitDepth:00}";
        return !q.HasColor ? s : s + $".{(q.Mono ? 1 : 0)}.{q.SubX}{q.SubY}{q.Position}.{q.Primaries:00}.{q.Transfer:00}.{q.Matrix:00}.{(q.FullRange ? 1 : 0)}";
    }

    private static int AacObjectType(CodecParameters par)
    {
        var d = par.ExtraData;
        if (d.Length < 2) return par.Profile != -99 ? par.Profile + 1 : 2;
        int type = d[0] >> 3;
        return type == 31 ? ((d[0] << 8 | d[1]) >> 5 & 0x3f) + 32 : type;
    }
}
