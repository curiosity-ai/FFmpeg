using FFmpeg.Codec;
using FFmpeg.Format;
using FFmpeg.Util;

namespace FFmpeg.Tests;

/// <summary>Decodes damaged copies of a file in process; any exception other than FFmpegException fails the test.</summary>
internal static class Fuzz
{
    public static void Run(string file, int iterations, string? format = null, int maxFrames = 200, string? decoder = null)
    {
        byte[] data = File.ReadAllBytes(file);
        var rnd = new Random(1234);
        string tmp = Path.Combine(Path.GetTempPath(), $"fuzz-{Environment.ProcessId}-{Path.GetFileName(file)}");
        try
        {
            for (int i = 0; i < iterations; i++)
            {
                byte[] d = i % 3 == 0 ? data[..rnd.Next(1, data.Length)] : (byte[])data.Clone();
                if (i % 3 != 0)
                    for (int n = i % 3 == 1 ? 3 : 40; n > 0; n--)
                    {
                        int range = i % 2 == 0 ? Math.Min(d.Length, 200) : d.Length; // half of the runs target the headers
                        d[rnd.Next(range)] = (byte)rnd.Next(256);
                    }
                File.WriteAllBytes(tmp, d);
                try { Decode(tmp, format, maxFrames, decoder); }
                catch (FFmpegException) { }
                catch (Exception e) { throw new InvalidOperationException($"{file}, iteration {i}", e); }
            }
        }
        finally { File.Delete(tmp); }
    }

    private static void Decode(string file, string? format, int maxFrames, string? decoder)
    {
        using var demux = FormatRegistry.Open(file, format);
        var decoders = new Dictionary<int, Decoder>();
        using var pkt = new Packet();
        using var frame = new Frame();
        int frames = 0;
        for (int packets = 0; packets < 2000 && frames < maxFrames && demux.ReadFrame(pkt); packets++)
        {
            var st = demux.Streams[pkt.StreamIndex];
            if (decoder != null) st.Par.CodecId = CodecRegistry.FindDecoder(decoder)!.Id;
            if (!decoders.TryGetValue(pkt.StreamIndex, out var dec)) decoders[pkt.StreamIndex] = dec = CodecRegistry.CreateDecoder(st.Par);
            try { dec.Send(pkt); } catch (FFmpegException) { }
            while (dec.TryReceive(frame)) { frames++; frame.Unref(); }
            pkt.Unref();
        }
        foreach (var d in decoders.Values)
        {
            try { d.SendEof(); while (d.TryReceive(frame)) frame.Unref(); } catch (FFmpegException) { }
            d.Dispose();
        }
    }
}
