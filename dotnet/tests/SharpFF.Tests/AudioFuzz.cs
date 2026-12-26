using SharpFF.Codec;
using SharpFF.Format;
using SharpFF.Util;

namespace SharpFF.Tests;

/// <summary>Decodes damaged copies of a file: only SharpFFException may escape and decoding must end.</summary>
internal static class AudioFuzz
{
    public static void Run(string input, int variants = 12, string? codec = null)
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
                for (int i = 0; i < errors; i++) d[rnd.Next(v % 2 == 0 ? 0 : Math.Min(1000, d.Length / 4), d.Length)] = (byte)rnd.Next(256);
                File.WriteAllBytes(tmp, d);
                DecodeAll(tmp, codec);
            }
        }
        finally { File.Delete(tmp); }
    }

    /// <summary>Decodes from the start and again after a seek: the frames found at the same timestamps must agree once the overlap has settled.</summary>
    public static void SeekMatches(string path, double seconds, int settle, double tolerance)
    {
        using var demuxer = FormatRegistry.Open(path);
        var st = demuxer.Streams.Find(static s => s.Par.CodecType == MediaType.Audio)!;
        using var decoder = CodecRegistry.CreateDecoder(st.Par);
        decoder.PacketTimeBase = st.TimeBase;
        var full = Collect(demuxer, decoder, st);
        long target = (long)(seconds * st.TimeBase.Den / st.TimeBase.Num);
        Assert.True(demuxer.SeekFile(st.Index, long.MinValue, target, target, SeekFlags.None));
        decoder.Flush();
        var part = Collect(demuxer, decoder, st);
        Assert.InRange(part.Count, settle + 5, full.Count - 5);
        foreach (var (pts, data) in part.OrderBy(static f => f.Key).Skip(settle))
        {
            Assert.True(full.TryGetValue(pts, out var expected), $"no frame at {pts}");
            Assert.Equal(expected!.Length, data.Length);
            bool s16 = decoder.Par.SampleFormat is SampleFormat.S16 or SampleFormat.S16P;
            int size = s16 ? 2 : 4;
            double Sample(byte[] d, int i) => s16 ? BitConverter.ToInt16(d, i) / 32768.0 : BitConverter.ToSingle(d, i);
            for (int i = 0; i < data.Length; i += size)
                Assert.True(Math.Abs(Sample(data, i) - Sample(expected, i)) <= tolerance, $"frame {pts}, sample {i / size}");
        }
    }

    private static Dictionary<long, byte[]> Collect(Demuxer demuxer, Decoder decoder, MediaStream st)
    {
        var frames = new Dictionary<long, byte[]>();
        using var pkt = new Packet();
        using var frame = new Frame();
        while (demuxer.ReadFrame(pkt))
        {
            if (pkt.StreamIndex == st.Index) decoder.Send(pkt);
            while (decoder.TryReceive(frame)) frames[frame.Pts] = frame.AudioData(0).ToArray();
            pkt.Unref();
        }
        decoder.SendEof();
        while (decoder.TryReceive(frame)) frames[frame.Pts] = frame.AudioData(0).ToArray();
        return frames;
    }

    public static int DecodeAll(string path, string? codec = null)
    {
        int frames = 0;
        try
        {
            using var demuxer = FormatRegistry.Open(path);
            var st = demuxer.Streams.Find(static s => s.Par.CodecType == MediaType.Audio);
            if (st is null) return 0;
            using var decoder = codec is null ? CodecRegistry.CreateDecoder(st.Par) : CodecRegistry.FindDecoder(codec)!.Create(st.Par, []);
            decoder.PacketTimeBase = st.TimeBase;
            using var pkt = new Packet();
            using var frame = new Frame();
            while (demuxer.ReadFrame(pkt))
            {
                if (pkt.StreamIndex != st.Index) continue;
                try { decoder.Send(pkt); } catch (SharpFFException) { }
                while (decoder.TryReceive(frame)) frames++;
                pkt.Unref();
            }
            decoder.SendEof();
            while (decoder.TryReceive(frame)) frames++;
        }
        catch (SharpFFException) { }
        return frames;
    }
}
