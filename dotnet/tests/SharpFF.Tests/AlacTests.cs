using System.Buffers.Binary;
using System.Diagnostics;
using SharpFF.Codec;
using SharpFF.Util;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Feeds the codec directly with packets taken from CAF files written by the reference tool, independent of the port's own demuxers.</summary>
public class AlacTests
{
    private sealed record Caf(int Rate, int Channels, int FramesPerPacket, byte[] Kuki, List<byte[]> Packets, long ValidFrames);

    private static Caf ReadCaf(byte[] b)
    {
        int rate = 0, ch = 0, fpp = 0;
        long valid = 0;
        byte[] kuki = [];
        ReadOnlySpan<byte> data = default;
        List<int> sizes = [];
        for (int p = 8; p + 12 <= b.Length;)
        {
            string type = System.Text.Encoding.ASCII.GetString(b, p, 4);
            long size = BinaryPrimitives.ReadInt64BigEndian(b.AsSpan(p + 4));
            p += 12;
            if (size < 0) size = b.Length - p;
            var c = b.AsSpan(p, (int)size);
            if (type == "desc")
                (rate, fpp, ch) = ((int)BinaryPrimitives.ReadDoubleBigEndian(c), BinaryPrimitives.ReadInt32BigEndian(c[20..]), BinaryPrimitives.ReadInt32BigEndian(c[24..]));
            else if (type == "kuki") kuki = (c[4..].StartsWith("frma"u8) ? c.Slice(12, 36) : c).ToArray();
            else if (type == "data") data = c[4..];
            else if (type == "pakt")
            {
                long n = BinaryPrimitives.ReadInt64BigEndian(c);
                valid = BinaryPrimitives.ReadInt64BigEndian(c[8..]);
                for (int i = 24; sizes.Count < n;)
                {
                    int v = 0;
                    byte x;
                    do { x = c[i++]; v = v << 7 | x & 0x7F; } while (x >= 0x80);
                    sizes.Add(v);
                }
            }
            p += (int)size;
        }
        List<byte[]> packets = [];
        foreach (int s in sizes) { packets.Add(data[..s].ToArray()); data = data[s..]; }
        return new(rate, ch, fpp, kuki, packets, valid);
    }

    private static CodecParameters Params(Caf c) => new()
    {
        CodecType = MediaType.Audio, CodecId = CodecId.Alac, SampleRate = c.Rate, ExtraData = c.Kuki, ChannelLayout = ChannelLayout.Unspecified(c.Channels),
    };

    private static byte[] Decode(Caf c)
    {
        using var dec = CodecRegistry.CreateDecoder(Params(c), []);
        using var pkt = new Packet();
        using var f = new Frame();
        var ms = new MemoryStream();
        foreach (var p in c.Packets)
        {
            pkt.CopyFrom(p);
            dec.Send(pkt);
            pkt.Unref();
            while (dec.TryReceive(f)) Write(ms, f);
        }
        return ms.ToArray();
    }

    private static void Write(Stream s, Frame f)
    {
        int b = f.SampleFormat.BytesPerSample;
        for (int i = 0; i < f.SampleCount; i++)
            for (int c = 0; c < f.ChannelLayout.Channels; c++) s.Write(f.AudioData(c).Slice(i * b, b));
        f.Unref();
    }

    private static string Media(int bits, int ch, string expr, string name, string opts) => Reference.Media($"alac_{name}_{bits}_{ch}.caf",
        $"-f lavfi -i aevalsrc=exprs='{string.Join('|', Enumerable.Range(0, ch).Select(c => expr.Replace("ch", c.ToString())))}':s=48000:d=0.6:c={Layout(ch)},aformat={(bits == 16 ? "s16p" : "s32p")} -bits_per_raw_sample {bits} -c:a alac {opts}");

    private static string Layout(int ch) => ch switch { 1 => "mono", 2 => "stereo", 3 => "3.0", 4 => "4.0", 5 => "5.0", 6 => "5.1", 7 => "6.1(back)", _ => "7.1(wide)" };

    private const string Tone = "0.45*sin(n*0.021*(1+0.3*ch))+0.3*sin(n*0.13+ch)+0.05*random(ch)";

    private static void Check(int bits, int ch, string expr, string name, string opts)
    {
        string f = Media(bits, ch, expr, name, opts), fmt = bits == 16 ? "s16le" : "s32le";
        var caf = ReadCaf(File.ReadAllBytes(f));
        Assert.True(caf.Packets.Count >= 7);
        byte[] pcm = Ref(f, $"-f {fmt}");
        Assert.Equal(pcm, Decode(caf));

        // encode the decoded audio again: packets and extradata must equal the reference encoder's
        byte[] r = Ref(f, $"-c:a alac {opts} -f caf");
        var want = ReadCaf(r);
        var par = new CodecParameters
        {
            CodecType = MediaType.Audio, SampleRate = caf.Rate, BitsPerRawSample = bits, SampleFormat = bits == 16 ? SampleFormat.S16P : SampleFormat.S32P,
            ChannelLayout = ChannelLayout.FromMask(((ReadOnlySpan<ulong>)[0x4, 0x3, 0x7, 0x107, 0x37, 0x3F, 0x13F, 0xFF])[ch - 1]),
        };
        var o = new CodecOptions();
        var parts = opts.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i + 1 < parts.Length; i += 2) o[parts[i][1..]] = parts[i + 1];
        using var enc = CodecRegistry.FindEncoder("alac")!.Create(par, new(1, caf.Rate), o);
        Assert.Equal(want.Kuki, enc.Par.ExtraData);
        int b = bits / 8 == 2 ? 2 : 4, total = pcm.Length / (b * ch);
        using var pkt = new Packet();
        int n = 0;
        for (int pos = 0; pos < total; pos += 4096, n++)
        {
            using var fr = new Frame();
            fr.AllocAudio(par.SampleFormat, par.ChannelLayout, Math.Min(4096, total - pos), caf.Rate);
            for (int i = 0; i < fr.SampleCount; i++)
                for (int c = 0; c < ch; c++) pcm.AsSpan(((pos + i) * ch + c) * b, b).CopyTo(fr.AudioData(c)[(i * b)..]);
            fr.Pts = pos;
            enc.Send(fr);
            Assert.True(enc.TryReceive(pkt));
            Assert.Equal(pos, pkt.Pts);
            Assert.True(want.Packets[n].AsSpan().SequenceEqual(pkt.Data), $"packet {n} differs ({want.Packets[n].Length} vs {pkt.Size} bytes)");
        }
        Assert.Equal(want.Packets.Count, n);
    }

    [Theory]
    [InlineData(1), InlineData(2), InlineData(3), InlineData(4), InlineData(5), InlineData(6), InlineData(7), InlineData(8)]
    public void Channels(int ch)
    {
        Check(16, ch, Tone, "tone", "");
        Check(24, ch, Tone, "tone", "");
    }

    [Theory]
    [InlineData("noise", "2*random(ch)-1"), InlineData("square", "1-2*mod(floor(n/(3+ch)),2)"), InlineData("silence", "0.25*lt(mod(n,5000),900)*sin(n/9)")]
    [InlineData("quiet", "round(sin(n*0.03+ch)*2)/32768"), InlineData("mid", "sin(n*0.03)*0.5+0.001*random(ch)"), InlineData("left", "if(ch,0.8*random(5),0.4*sin(n/50))")]
    public void Signals(string name, string expr)
    {
        foreach (int bits in (int[])[16, 24]) Check(bits, 2, expr, name, "");
    }

    [Theory]
    [InlineData("-compression_level 0"), InlineData("-compression_level 1"), InlineData("-min_prediction_order 1 -max_prediction_order 30")]
    [InlineData("-min_prediction_order 8 -max_prediction_order 8"), InlineData("-min_prediction_order 4 -max_prediction_order 4")]
    [InlineData("-min_prediction_order 13 -max_prediction_order 13")]
    public void Options(string opts)
    {
        foreach (int bits in (int[])[16, 24]) Check(bits, 2, Tone, "opt" + opts.Replace("-", "").Replace(" ", ""), opts);
    }

    [Fact]
    public void FateSample()
    {
        string caf = Reference.Media("alac_inside.caf", $"-i {Fate("lossless-audio/inside.m4a")} -c copy");
        byte[] want = Ref(caf, "-f s16le"), got = Decode(ReadCaf(File.ReadAllBytes(caf)));
        Assert.InRange(got.Length - want.Length, 0, 4 * 4095); // the container trims the end of the last packet
        Assert.True(got.AsSpan(0, want.Length).SequenceEqual(want));
    }

    [Fact]
    public void DamagedPackets()
    {
        foreach (int bits in (int[])[16, 24])
        {
            var caf = ReadCaf(File.ReadAllBytes(Media(bits, 2, Tone, "tone", "")));
            var r = new Random(3);
            using var dec = CodecRegistry.CreateDecoder(Params(caf), []);
            using var pkt = new Packet();
            using var f = new Frame();
            for (int t = 0; t < 1500; t++)
            {
                byte[] p = [.. caf.Packets[r.Next(caf.Packets.Count)]];
                for (int i = 0; i < 1 + t % 5; i++) p[r.Next(t % 2 == 0 ? 60 : p.Length)] = (byte)r.Next(256);
                pkt.CopyFrom(t % 3 == 0 ? p.AsSpan(0, r.Next(p.Length)) : p);
                try { dec.Send(pkt); }
                catch (SharpFFException) { }
                pkt.Unref();
                while (dec.TryReceive(f)) f.Unref();
            }
        }
    }
}
