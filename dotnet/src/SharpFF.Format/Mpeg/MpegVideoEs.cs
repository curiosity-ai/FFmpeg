// Port of libavformat/mpegvideodec.c, cavsvideodec.c and the MPEG video parts of rawenc.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Codec.MpegVideo;
using SharpFF.Format.Mpeg;
using SharpFF.Util;

namespace SharpFF.Format.Mpeg
{
    /// <summary>ff_raw_write_packet: writes the packets of one elementary stream back to back.</summary>
    internal sealed class RawVideoEsMuxer : Muxer
    {
        public override void WriteHeader()
        {
            if (Streams.Count != 1) throw SharpFFException.InvalidData("raw elementary stream muxers support exactly one stream");
        }

        public override void WritePacket(Packet pkt) => IO.Write(pkt.Data);
    }

    internal static class MpegVideoEs
    {
        /// <summary>mpegvideo_probe.</summary>
        public static int Probe(ReadOnlySpan<byte> buf)
        {
            uint code = uint.MaxValue, last = 0;
            int pic = 0, seq = 0, slice = 0, packs = 0, videoPes = 0, audioPes = 0, other = 0, badSlice = 0;
            for (int pos = 0; pos < buf.Length;)
            {
                pos = StartCode.Find(buf, pos, ref code);
                if ((code & 0xffffff00) != 0x100) continue;
                switch (code)
                {
                    case 0x1b3: if (ValidSequence(buf, pos)) seq++; break;
                    case 0x100: pic++; break;
                    case 0x1ba: packs++; break;
                    case 0x1b6: other++; break;
                }
                if (code is >= 0x101 and <= 0x1af)
                {
                    if (last is >= 0x101 and <= 0x1af ? code >= last : code == 0x101) slice++;
                    else badSlice++;
                }
                if ((code & 0x1f0) == 0x1e0) videoPes++;
                else if ((code & 0x1e0) == 0x1c0) audioPes++;
                last = code;
            }
            if (seq == 0 || seq * 9 > pic * 10 || pic * 9 > slice * 10 || packs != 0 || audioPes != 0 || other != 0 || slice <= badSlice) return 0;
            return videoPes != 0 ? 12 : pic > 1 ? 51 : 25;
        }

        /// <summary>cavsvideo_probe.</summary>
        public static int ProbeCavs(ReadOnlySpan<byte> buf)
        {
            uint code = uint.MaxValue, slice = 0;
            int pic = 0, seq = 0;
            bool seqAtStart = false;
            for (int pos = 0; pos < buf.Length;)
            {
                pos = StartCode.Find(buf, pos, ref code);
                if ((code & 0xffffff00) != 0x100) continue;
                if (code < 0x1b0)
                {
                    if (code < slice) return 0; // slices have to be consecutive
                    slice = code;
                }
                else slice = 0;
                if (code == 0x1b0)
                {
                    seq++;
                    if (pos == 4) seqAtStart = true;
                    if (pos >= buf.Length || buf[pos] is not (0x20 or 0x48)) return 0;
                }
                else if (code is 0x1b3 or 0x1b6) pic++;
                else if (code is 0x1b4 or > 0x1b7) return 0;
            }
            return seq != 0 && seq * 9 <= pic * 10 ? seqAtStart ? 51 : 25 : 0;
        }

        private static bool ValidSequence(ReadOnlySpan<byte> buf, int pos)
        {
            static int At(ReadOnlySpan<byte> b, int i) => i < b.Length ? b[i] : 0; // C reads zero padding
            if ((At(buf, pos + 6) & 0x20) == 0) return false;
            int j = -1;
            for (int bit = 2; bit > 0; bit--)
            {
                if ((At(buf, pos + j + 8) & bit) != 0) j += 64;
                if (j >= buf.Length - pos) return false;
            }
            int v = At(buf, pos + j + 9) << 16 | At(buf, pos + j + 10) << 8 | At(buf, pos + j + 11);
            return (v & 0xFFFFFE) == 0;
        }
    }
}

namespace SharpFF.Format
{
    internal static partial class Registration
    {
        static partial void RegisterRawVideoEs()
        {
            FormatRegistry.Add(new DemuxerInfo("mpegvideo", "", MpegVideoEs.Probe, static () => new RawEsDemuxer(MediaType.Video, CodecId.Mpeg1video)));
            FormatRegistry.Add(new DemuxerInfo("cavsvideo", "avs", MpegVideoEs.ProbeCavs, static () => new RawEsDemuxer(MediaType.Video, CodecId.Cavs)));
            FormatRegistry.Add(new MuxerInfo("mpeg1video", "mpg,mpeg,m1v", CodecId.Mpeg1video, CodecId.None, static () => new RawVideoEsMuxer()));
            FormatRegistry.Add(new MuxerInfo("mpeg2video", "m2v", CodecId.Mpeg2video, CodecId.None, static () => new RawVideoEsMuxer()));
        }
    }
}
