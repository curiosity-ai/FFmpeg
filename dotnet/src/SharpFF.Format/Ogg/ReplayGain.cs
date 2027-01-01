// Port of libavformat/replaygain.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Format.LosslessAudio;

namespace SharpFF.Format.Ogg;

internal static class ReplayGain
{
    /// <summary>ff_replaygain_export: AV_PKT_DATA_REPLAYGAIN stream side data from the REPLAYGAIN_* tags.</summary>
    public static void Export(MediaStream st, Dictionary<string, string> tags)
    {
        ExportRaw(st, Parse("REPLAYGAIN_TRACK_GAIN", int.MinValue), (uint)Parse("REPLAYGAIN_TRACK_PEAK", 0),
            Parse("REPLAYGAIN_ALBUM_GAIN", int.MinValue), (uint)Parse("REPLAYGAIN_ALBUM_PEAK", 0));

        int Parse(string key, int min)
        {
            if (VorbisComment.Get(tags, key) is not { } v) return min;
            int p = 0;
            while (p < v.Length && v[p] is ' ' or '\t') p++;
            int sign = p < v.Length && v[p] == '-' ? -1 : 1;
            while (p < v.Length && v[p] is ' ' or (>= '\t' and <= '\r')) p++;
            if (p < v.Length && v[p] is '-' or '+') p++;
            // strtol with base 0: hexadecimal and octal numbers
            int radix = p >= v.Length || v[p] != '0' ? 10 : p + 2 < v.Length && v[p + 1] is 'x' or 'X' && char.IsAsciiHexDigit(v[p + 2]) ? 16 : 8;
            if (radix == 16) p += 2;
            long db = 0;
            for (; p < v.Length && char.IsAsciiHexDigit(v[p]) && Convert.ToInt32(v[p].ToString(), 16) is var digit && digit < radix; p++)
                if (db < int.MaxValue) db = db * radix + digit;
            int mb = 0, scale = 10000;
            if (p < v.Length && v[p] == '.')
                for (p++; p < v.Length && char.IsAsciiDigit(v[p]) && scale > 0; p++, scale /= 10) mb += scale * (v[p] - '0');
            return db > (int.MaxValue - mb) / 100000 ? min : sign * ((int)db * 100000 + mb);
        }
    }

    /// <summary>ff_replaygain_export_raw: gains and peaks in 1/100000, int.MinValue for an unknown gain.</summary>
    public static void ExportRaw(MediaStream st, int trackGain, uint trackPeak, int albumGain, uint albumPeak)
    {
        if (trackGain == int.MinValue && albumGain == int.MinValue) return;
        var d = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(d, trackGain);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(4), trackPeak);
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(8), albumGain);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(12), albumPeak);
        st.Par.SideData.RemoveAll(static s => (int)s.Type == (int)PacketSideDataType.Replaygain);
        st.Par.SideData.Add(new((int)PacketSideDataType.Replaygain, d));
    }
}
