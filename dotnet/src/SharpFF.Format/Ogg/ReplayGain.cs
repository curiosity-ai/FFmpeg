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
        int tg = Parse("REPLAYGAIN_TRACK_GAIN", int.MinValue), ag = Parse("REPLAYGAIN_ALBUM_GAIN", int.MinValue);
        if (tg == int.MinValue && ag == int.MinValue) return;
        var d = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(d, tg);
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(4), Parse("REPLAYGAIN_TRACK_PEAK", 0));
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(8), ag);
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(12), Parse("REPLAYGAIN_ALBUM_PEAK", 0));
        st.Par.SideData.Add(new((int)PacketSideDataType.Replaygain, d));

        int Parse(string key, int min)
        {
            if (VorbisComment.Get(tags, key) is not { } v) return min;
            int p = 0;
            while (p < v.Length && char.IsWhiteSpace(v[p])) p++;
            int sign = p < v.Length && v[p] == '-' ? -1 : 1;
            if (p < v.Length && v[p] is '-' or '+') p++;
            long db = 0;
            for (; p < v.Length && char.IsAsciiDigit(v[p]) && db < int.MaxValue; p++) db = db * 10 + v[p] - '0';
            int mb = 0, scale = 10000;
            if (p < v.Length && v[p] == '.')
                for (p++; p < v.Length && char.IsAsciiDigit(v[p]) && scale > 0; p++, scale /= 10) mb += scale * (v[p] - '0');
            return db > (int.MaxValue - mb) / 100000 ? min : sign * ((int)db * 100000 + mb);
        }
    }
}
