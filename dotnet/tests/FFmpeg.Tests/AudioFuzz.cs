using FFmpeg.Codec;
using FFmpeg.Format;
using FFmpeg.Util;

namespace FFmpeg.Tests;

/// <summary>Decodes damaged copies of a file: only FFmpegException may escape and decoding must end.</summary>
internal static class AudioFuzz
{
    public static void Run(string input, int variants = 12)
    {
        var original = File.ReadAllBytes(input);
        if (original.Length > 200_000) original = original[..200_000];
        string tmp = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + Path.GetExtension(input));
        try
        {
            for (int v = 0; v < variants; v++)
            {
                var rnd = new Random(v);
                var d = (byte[])original.Clone();
                if (v % 4 == 3) d = d[..rnd.Next(1, d.Length)];
                int errors = v % 4 == 3 ? 0 : d.Length / (v % 4 == 0 ? 5000 : v % 4 == 1 ? 300 : 40);
                for (int i = 0; i < errors; i++) d[rnd.Next(v % 2 == 0 ? 0 : 1000, d.Length)] = (byte)rnd.Next(256);
                File.WriteAllBytes(tmp, d);
                DecodeAll(tmp);
            }
        }
        finally { File.Delete(tmp); }
    }

    public static int DecodeAll(string path)
    {
        int frames = 0;
        try
        {
            using var demuxer = FormatRegistry.Open(path);
            var st = demuxer.Streams.Find(static s => s.Par.CodecType == MediaType.Audio);
            if (st is null) return 0;
            using var decoder = CodecRegistry.CreateDecoder(st.Par);
            decoder.PacketTimeBase = st.TimeBase;
            using var pkt = new Packet();
            using var frame = new Frame();
            while (demuxer.ReadFrame(pkt))
            {
                if (pkt.StreamIndex != st.Index) continue;
                try { decoder.Send(pkt); } catch (FFmpegException) { }
                while (decoder.TryReceive(frame)) frames++;
                pkt.Unref();
            }
            decoder.SendEof();
            while (decoder.TryReceive(frame)) frames++;
        }
        catch (FFmpegException) { }
        return frames;
    }
}
