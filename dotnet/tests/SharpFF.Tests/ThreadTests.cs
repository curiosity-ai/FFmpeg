using System.Security.Cryptography;
using SharpFF.Codec;
using SharpFF.Codec.Threading;
using SharpFF.Format;
using SharpFF.Util;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Not in parallel with other tests: some of them count the threads of the process.</summary>
[CollectionDefinition(nameof(ThreadTests), DisableParallelization = true)]
public sealed class ThreadCollection;

/// <summary>Threads must not change anything: neither the output, its order and timestamps, nor the errors.</summary>
[Collection(nameof(ThreadTests))]
public class ThreadTests
{
    private const string Hash = "-map 0:v:0 -f framecrc";
    private const string Frame3 = "-threads 3", Slice4 = "-threads 4 -thread_type slice";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    private static string Lavfi(string name, string args, string size = "400x240", string noise = "10") =>
        Media("thr-" + name, $"-f lavfi -i testsrc2=s={size}:r=25,noise=alls={noise}:allf=t:all_seed=1 -frames:v 25 {args}", systemFFmpeg: true);

    /// <summary>A sample by name: created here or a FATE sample.</summary>
    private static string Sample(string name) => name switch
    {
        "h264" => Lavfi("a.h264", "-pix_fmt yuv420p -c:v libx264 -preset medium"),
        "h264-slices" => Lavfi("b.h264", "-pix_fmt yuv420p -c:v libx264 -slices 4"),
        "h264-mbaff" => Lavfi("c.h264", "-pix_fmt yuv420p -c:v libx264 -flags +ildct+ilme -x264opts tff=1"),
        "hevc" => Lavfi("a.hevc", "-pix_fmt yuv420p -c:v libx265 -x265-params log-level=none:pools=1:wpp=0:slices=1"),
        "hevc-wpp" => Lavfi("b.hevc", "-pix_fmt yuv420p -c:v libx265 -x265-params log-level=none:pools=1:wpp=1:slices=1"),
        "vp9" => Lavfi("a.webm", "-pix_fmt yuv420p -c:v libvpx-vp9 -deadline realtime -cpu-used 5 -b:v 900k -tile-columns 2 -auto-alt-ref 1 -lag-in-frames 10", "1100x300"),
        "vp8" => Lavfi("b.webm", "-pix_fmt yuv420p -c:v libvpx -deadline realtime -cpu-used 5 -b:v 900k -slices 4"),
        "ffv1" => Lavfi("a.mkv", "-pix_fmt yuv420p -c:v ffv1 -level 3 -slices 9"),
        "prores" => Lavfi("a.mov", "-pix_fmt yuv422p10le -c:v prores_ks"),
        "dnxhd" => Lavfi("b.mov", "-pix_fmt yuv422p -c:v dnxhd -b:v 120M", "1920x1080"),
        "huffyuv" => Lavfi("a.avi", "-pix_fmt yuv422p -c:v huffyuv"),
        "utvideo" => Lavfi("b.avi", "-pix_fmt yuv422p -c:v utvideo"),
        "magicyuv" => Lavfi("c.avi", "-pix_fmt yuv422p -c:v magicyuv"),
        "mpeg4" => Lavfi("d.avi", "-pix_fmt yuv420p -c:v mpeg4 -bf 2"),
        "mpeg4-qpel" => Lavfi("g.avi", "-pix_fmt yuv420p -c:v mpeg4 -bf 1 -flags +qpel+mv4 -q:v 4"),
        "mpeg4-field" => Lavfi("h.avi", "-pix_fmt yuv420p -c:v mpeg4 -bf 2 -flags +ildct+ilme -mpeg_quant 1"),
        "mpeg4-packets" => Lavfi("i.avi", "-pix_fmt yuv420p -c:v mpeg4 -ps 800"),
        "mpeg4-partitions" => Lavfi("j.avi", "-pix_fmt yuv420p -c:v mpeg4 -ps 800 -data_partitioning 1"),
        "mpeg4-gmc" => Lavfi("k.avi", "-pix_fmt yuv420p -c:v libxvid -gmc 1 -bf 1", noise: "0"),
        "mpeg2" => Lavfi("a.m2v", "-pix_fmt yuv420p -c:v mpeg2video -bf 2 -b:v 3M"),
        "mpeg2-422" => Lavfi("b.m2v", "-pix_fmt yuv422p -c:v mpeg2video -bf 2 -b:v 9M -flags +ildct+ilme"),
        "mpeg1" => Lavfi("a.m1v", "-pix_fmt yuv420p -c:v mpeg1video -bf 2 -slices 5 -b:v 3M"),
        "mjpeg" => Lavfi("e.avi", "-pix_fmt yuvj420p -c:v mjpeg -q:v 3 -huffman default"),
        "mjpeg-tables" => Lavfi("f.avi", "-pix_fmt yuvj422p -c:v mjpeg -q:v 5 -huffman optimal"), // each packet has its own
        _ => Fate(name),
    };

    [Theory]
    [InlineData("h264")]
    [InlineData("h264-slices")]
    [InlineData("h264-mbaff")]
    [InlineData("h264-conformance/CVPA1_TOSHIBA_B.264")]      // unpaired fields
    [InlineData("h264-conformance/MR9_BT_B.h264")]            // MMCO, MBAFF, multiple slices
    [InlineData("h264-conformance/CAPAMA3_Sand_F.264")]       // PAFF and MBAFF
    [InlineData("h264-conformance/CI1_FT_B.264")]             // data partitioning
    [InlineData("h264-conformance/FRext/HPCVFL_BRCM_A.264")]
    [InlineData("hevc")]
    [InlineData("hevc-wpp")]
    [InlineData("hevc-conformance/TILES_A_Cisco_2.bit")]
    [InlineData("hevc-conformance/ENTP_A_Qualcomm_1.bit")]
    [InlineData("hevc-conformance/WPP_C_ericsson_MAIN_2.bit")]
    [InlineData("hevc-conformance/RAP_B_Bossen_1.bit")]
    [InlineData("vp9")]
    [InlineData("vp9-test-vectors/vp91-2-04-yuv444.webm")]
    [InlineData("vp8")]
    [InlineData("vp8-test-vectors-r1/vp80-00-comprehensive-005.ivf")]
    [InlineData("vp8/sintel-signbias.ivf")]
    [InlineData("ffv1")]
    [InlineData("prores")]
    [InlineData("dnxhd")]
    [InlineData("huffyuv")]
    [InlineData("utvideo")]
    [InlineData("magicyuv")]
    [InlineData("mpeg4")]
    [InlineData("mpeg4-qpel")]
    [InlineData("mpeg4-field")]
    [InlineData("mpeg4-packets")]
    [InlineData("mpeg4-partitions")]
    [InlineData("mpeg4-gmc")]
    [InlineData("mpeg4/packed_bframes.avi")]
    [InlineData("mpeg1")]
    [InlineData("mpeg2")]
    [InlineData("mpeg2-422")]
    [InlineData("mpeg2/mpeg2_field_encoding.ts")]
    [InlineData("mpeg2/hhi_burst_422_short.bits")]
    [InlineData("mpeg2/sony-ct3.bs")]
    [InlineData("mjpeg")]
    [InlineData("mjpeg-tables")]
    [InlineData("mjpeg/mjpeg_field_order.avi")]
    [InlineData("aic/small_apple_intermediate_codec.mov")]
    [InlineData("apv/profile_422-10.apv")]
    [InlineData("canopus/hqx422.avi")]
    [InlineData("cllc/sample-cllc-rgb.avi")]
    [InlineData("dxtory/dxtory_mic.avi")]
    [InlineData("dxv/dxv3-hqwa.mov")]
    [InlineData("fraps/fraps-v5-bouncing-balls-partial.avi")]
    [InlineData("fraps/psclient-partial.avi")]
    [InlineData("hap/hapy-12-chunks.mov")]
    [InlineData("mimic/mimic2-womanloveffmpeg.cam")] // has frame threads in C, but not here
    [InlineData("notchlc/alpha-ramp.mov")]
    [InlineData("pixlet/pixlet_rgb.mov")]
    [InlineData("psx-str/abc000_cut.str")]
    [InlineData("vble/flowers-partial-2MB.avi")]
    [InlineData("vvc-conformance/WPP_A_3.bit")]
    [InlineData("vvc-conformance/TILE_A_2.bit")]
    [InlineData("vvc-conformance/SLICES_A_3.bit")]
    [InlineData("vvc-conformance/IBC_B_Tencent_2.bit")]
    [InlineData("vvc-conformance/CodingToolsSets_A_2.bit")]
    [InlineData("vvc-conformance/SCALING_A_1.bit")]
    [InlineData("vvc-conformance/RAP_A_1.bit")]
    public void SameAsReference(string name)
    {
        string f = Sample(name);
        // The last one of the 31 frames of this file is cut off, and C fills the rest with whatever is in memory: it differs between runs of C.
        string hash = name == "mpeg2/mpeg2_field_encoding.ts" ? "-frames:v 30 " + Hash : Hash;
        byte[] reference = Ref(f, hash);
        Assert.NotEmpty(reference);
        foreach (string threads in (string[])["-threads 1", Frame3, "-threads auto", Slice4]) Assert.Equal(reference, Net(f, hash, threads));
    }

    /// <summary>The second layer waits for the first one of the same packet.</summary>
    [Theory]
    [InlineData("hevc/alpha.mp4", "")]
    [InlineData("hevc/multiview.mov", "-view_ids -1")]
    [InlineData("hevc-conformance/MVHEVCS_F.bit", "-view_ids -1")]
    [InlineData("hevc-conformance/MVHEVCS_E.bit", "-view_ids 1")]
    public void HevcLayers(string name, string options)
    {
        string f = Fate(name);
        byte[] reference = Ref(f, Hash, options);
        foreach (string threads in (string[])[Frame3, Slice4]) Assert.Equal(reference, Net(f, Hash, $"{threads} {options}"));
    }

    private sealed record Result(List<string> Frames, int Errors);

    private static List<byte[]> Packets(string path, out CodecParameters par)
    {
        using var d = FormatRegistry.Open(path);
        var s = d.Streams.First(static s => s.Par.CodecType == MediaType.Video);
        par = s.Par.Clone();
        var list = new List<byte[]>();
        using var p = new Packet();
        while (d.ReadFrame(p))
        {
            if (p.StreamIndex == s.Index) list.Add(p.Data.ToArray());
            p.Unref();
        }
        return list;
    }

    private static Decoder Create(CodecParameters par, string options)
    {
        var o = new CodecOptions();
        var a = options.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < a.Length; i += 2) o[a[i][1..]] = a[i + 1];
        return CodecRegistry.CreateDecoder(par, o);
    }

    private static string Describe(Frame f, bool pixels)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var d = PixelFormats.Get(f.PixelFormat);
        for (int p = 0; pixels && p < f.PlaneCount; p++)
            for (int y = 0; y < d.PlaneHeight(p, f.Height); y++) hash.AppendData(f.Row(p, y, d.LineSize(p, f.Width)));
        return $"{f.Pts} {f.Width}x{f.Height} {f.PixelFormat} {f.PictureType} {Convert.ToHexString(hash.GetHashAndReset())}";
    }

    private static Result Decode(CodecParameters par, List<byte[]> packets, string options, bool pixels = true)
    {
        using var dec = Create(par, options);
        var frames = new List<string>();
        int errors = 0;
        using var f = new Frame();
        void Receive()
        {
            while (true)
            {
                // the errors of delayed pictures come after the end of the stream, as in avcodec_receive_frame
                try { if (!dec.TryReceive(f)) break; }
                catch (SharpFFException) { errors++; continue; }
                frames.Add(Describe(f, pixels));
                f.Unref();
            }
        }
        for (int i = 0; i < packets.Count; i++)
        {
            using var p = new Packet();
            p.CopyFrom(packets[i]);
            (p.Pts, p.Dts) = (i, i);
            try { dec.Send(p); } catch (SharpFFException) { errors++; }
            Receive();
        }
        try { dec.SendEof(); } catch (SharpFFException) { errors++; }
        Receive();
        return new(frames, errors);
    }

    /// <summary>A deadlock must fail the test, not block it.</summary>
    private static T Timed<T>(Func<T> run)
    {
        var t = Task.Run(run);
        Assert.True(t.Wait(Limit), "deadlock");
        return t.Result;
    }

    private static List<byte[]> Damage(List<byte[]> packets, int seed)
    {
        var r = new Random(seed);
        var list = new List<byte[]>();
        foreach (var p in packets)
        {
            int kind = r.Next(12);
            if (kind == 0 && list.Count > 0) continue; // lost
            byte[] d = [.. p];
            if (kind == 1 && list.Count > 0) d = d[..r.Next(1, d.Length + 1)];
            if (kind is 2 or 3)
                for (int i = r.Next(1, 6); i > 0; i--) d[r.Next(d.Length)] = (byte)r.Next(256);
            list.Add(d);
        }
        return list;
    }

    /// <summary>
    /// The same pictures from damaged streams with any number of threads. There are two exceptions, in both of which C differs too:
    /// H.264 with frame threads, as a damaged macroblock leaves coefficients behind that are added to a later picture without them; and
    /// missing parts of H.264, HEVC, VP8 and partitioned MPEG-4 pictures (there the interpolation of DC values reads them, and with cleared
    /// buffers the result is the same), which without threads keep what was in the recycled buffer (see
    /// <see cref="DamagedLikeC"/>). Their pixels are compared with those of <paramref name="other"/> threads.
    /// </summary>
    [Theory]
    [InlineData("h264", Slice4, false, "-threads 2 -thread_type slice")]
    [InlineData("h264", Frame3, false)]
    [InlineData("h264-slices", Slice4, false, "-threads 2 -thread_type slice")]
    [InlineData("h264-mbaff", Slice4, false, "-threads 2 -thread_type slice")]
    [InlineData("h264-mbaff", Frame3, false)]
    [InlineData("h264-conformance/CVPA1_TOSHIBA_B.264", Slice4, false, "-threads 2 -thread_type slice")]
    [InlineData("h264-conformance/CVPA1_TOSHIBA_B.264", Frame3, false)]
    [InlineData("hevc", Frame3, false, "-threads 2")]
    [InlineData("hevc-wpp", Frame3, false, Slice4)]
    [InlineData("hevc-wpp", Slice4, false, "-threads 5 -thread_type slice")]
    [InlineData("hevc-conformance/TILES_A_Cisco_2.bit", Slice4, false, Frame3)]
    [InlineData("vp9", Frame3, true)]
    [InlineData("vp9", Slice4, true)]
    [InlineData("vvc-conformance/WPP_A_3.bit", "-threads 4", true)]
    [InlineData("vvc-conformance/TILE_A_2.bit", "-threads 4", true)]
    [InlineData("vvc-conformance/CodingToolsSets_A_2.bit", "-threads 4", true)]
    [InlineData("vp8", Frame3, false, "-threads 2")]
    [InlineData("ffv1", Slice4, true)]
    [InlineData("prores", Frame3, true)]
    [InlineData("utvideo", Frame3, true)]
    [InlineData("mpeg4", Frame3, true)]
    [InlineData("mpeg4-qpel", Frame3, true)]
    [InlineData("mpeg4-field", Frame3, true)]
    [InlineData("mpeg4-packets", Frame3, true)]
    [InlineData("mpeg4-partitions", Frame3, false)]
    [InlineData("mpeg4-gmc", Frame3, true)]
    [InlineData("mpeg4/packed_bframes.avi", Frame3, true)]
    [InlineData("mpeg1", Slice4, true)]
    [InlineData("mpeg2", Slice4, true)]
    [InlineData("mpeg2-422", Slice4, true)]
    [InlineData("mpeg2/mpeg2_field_encoding.ts", Slice4, true)]
    [InlineData("mjpeg", Frame3, true)]
    public void Damaged(string name, string threads, bool pixels, string? other = null)
    {
        var packets = Packets(Sample(name), out var par);
        if (packets.Count > 30) packets.RemoveRange(30, packets.Count - 30);
        for (int seed = 0; seed < 12; seed++)
        {
            var bad = Damage(packets, seed);
            var expected = Timed(() => Decode(par, bad, "", pixels));
            var actual = Timed(() => Decode(par, bad, threads, pixels));
            Assert.Equal(expected.Frames, actual.Frames);
            if (other is not null) Assert.Equal(Timed(() => Decode(par, bad, other)).Frames, Timed(() => Decode(par, bad, threads)).Frames);
            // only the first error of the packets that are still in flight at the end is reported
            Assert.InRange(expected.Errors - actual.Errors, 0, 3);
        }
    }

    /// <summary>
    /// Damaged streams without threads against C. Missing parts of a picture show what was in the recycled buffer, and which one that is depends
    /// on the timing of the threads of the C tool; as the reverse filter holds all pictures, nothing is recycled on either side.
    /// CVPA1_TOSHIBA_B is not in the list because the deblocking of C differs from its own scalar code there, which the port follows: SSE2 also
    /// compares the motion inside macroblocks marked as 16x16, which only differs in damaged direct ones.
    /// </summary>
    [Theory]
    [InlineData("h264")]
    [InlineData("h264-mbaff")]
    [InlineData("h264-conformance/CI1_FT_B.264")]
    [InlineData("hevc-conformance/TILES_A_Cisco_2.bit")]
    [InlineData("vp9")]
    [InlineData("ffv1")]
    public void DamagedLikeC(string name)
    {
        string f = Sample(name), bad = Path.Combine(Path.GetTempPath(), $"thr-{Guid.NewGuid():N}{Path.GetExtension(f)}");
        string output = "-vf reverse " + Hash;
        try
        {
            for (int seed = 0; seed < 6; seed++)
            {
                byte[] d = File.ReadAllBytes(f);
                var r = new Random(seed);
                for (int i = 0; i < 6; i++) d[r.Next(d.Length / 10, d.Length)] = (byte)r.Next(256);
                File.WriteAllBytes(bad, d);
                Assert.Equal(Ref(bad, output), Net(bad, output));
            }
        }
        finally
        {
            File.Delete(bad);
        }
    }

    /// <summary>The buffers of a larger size wait for 64 pictures: they are cleared if the size returns before, and dropped afterwards.</summary>
    [Fact]
    public void PicturePoolSizes()
    {
        using var pool = new PicturePool();
        using var a = new Frame();
        byte[] Next(int width)
        {
            a.Unref();
            a.AllocVideo(PixelFormat.Yuv420p, width, 720, pool: pool);
            return a.Planes[0].Buffer!.Array;
        }
        byte[] first = Next(1280);
        a.Data(0).Fill(7);
        Next(640);
        Assert.Same(first, Next(1280));
        Assert.Equal(-1, a.Data(0).IndexOfAnyExcept((byte)0));
        for (int i = 0; i < 66; i++) Next(640);
        Assert.NotSame(first, Next(1280));
    }

    /// <summary>
    /// Picture buffers belong to one decoder: a damaged stream gives the same pictures whatever has been decoded in this process, and new
    /// buffers are zero. Disposing the decoder does not touch the pictures that are still in use.
    /// </summary>
    [Fact]
    public void PicturePools()
    {
        using (var pool = new PicturePool())
        {
            var (a, b) = (new Frame(), new Frame());
            a.AllocVideo(PixelFormat.Yuv420p, 64, 48, pool: pool);
            for (int p = 0; p < 3; p++) Assert.Equal(-1, a.Data(p).IndexOfAnyExcept((byte)0));
            a.Data(0).Fill(7);
            byte[] first = a.Planes[0].Buffer!.Array;
            b.AllocVideo(PixelFormat.Yuv420p, 64, 48, pool: pool);
            Assert.NotSame(first, b.Planes[0].Buffer!.Array);
            a.Unref();
            a.AllocVideo(PixelFormat.Yuv420p, 64, 48, pool: pool);
            Assert.Same(first, a.Planes[0].Buffer!.Array);
            Assert.Equal(-1, a.Data(0).IndexOfAnyExcept((byte)7)); // recycled
            a.Unref();
            a.AllocVideo(PixelFormat.Yuv420p, 128, 48, pool: pool); // drops the buffers of the old size
            b.Unref();
            b.AllocVideo(PixelFormat.Yuv420p, 64, 48, pool: pool);
            Assert.Equal(-1, b.Data(0).IndexOfAnyExcept((byte)0));
            b.Data(0).Fill(9);
            pool.Dispose();
            Assert.Equal(-1, b.Data(0).IndexOfAnyExcept((byte)9));
            a.Unref();
            b.Unref();
            a.AllocVideo(PixelFormat.Yuv420p, 64, 48, pool: pool);
            Assert.Equal(-1, a.Data(0).IndexOfAnyExcept((byte)0));
        }
        foreach (string name in (string[])["hevc-conformance/TILES_A_Cisco_2.bit", "vp8", "h264"])
        {
            var bad = Damage(Packets(Sample(name), out var par), 1);
            var expected = Decode(par, bad, "").Frames;
            Decode(par, Packets(Sample(name), out _), "");
            Assert.Equal(expected, Decode(par, bad, "").Frames);
        }
    }

    /// <summary>The scaler that the tool inserts when the picture size changes. Without accurate_rnd C's SIMD code differs from its C code.</summary>
    [Theory]
    [InlineData("vp9-test-vectors/vp90-2-05-resize.ivf")]
    [InlineData("vp8/frame_size_change.webm")]
    public void SizeChange(string name)
    {
        string f = Fate(name);
        foreach (string threads in (string[])["", Frame3])
        {
            const string Exact = "-map 0:v:0 -sws_flags +accurate_rnd+bitexact -f framecrc";
            Assert.Equal(Ref(f, Exact), Net(f, Exact, threads));
            Assert.Equal(Ref(f, Hash, "-cpuflags 0"), Net(f, Hash, threads));
        }
    }

    /// <summary>-err_detect: an error ends the packet, a wrong checksum is an error; both with any number of threads.</summary>
    [Theory]
    [InlineData("h264-slices")]
    [InlineData("h264-conformance/CVPA1_TOSHIBA_B.264")]
    [InlineData("hevc")]
    [InlineData("hevc-wpp")]
    [InlineData("hevc-conformance/TILES_A_Cisco_2.bit")]
    public void Explode(string name)
    {
        const string Detect = "-err_detect crccheck+explode ";
        string f = Sample(name);
        byte[] reference = Ref(f, Hash, Detect);
        var packets = Packets(f, out var par);
        if (packets.Count > 30) packets.RemoveRange(30, packets.Count - 30);
        int normal = 0, exploding = 0;
        foreach (string threads in (string[])["", Frame3, Slice4])
        {
            Assert.Equal(reference, Net(f, Hash, Detect + threads));
            for (int seed = 0; seed < 6; seed++)
            {
                var bad = Damage(packets, seed);
                var expected = Timed(() => Decode(par, bad, Detect));
                var actual = Timed(() => Decode(par, bad, Detect + threads));
                Assert.Equal(expected.Frames, actual.Frames);
                Assert.Equal(expected.Errors, actual.Errors);
                exploding += actual.Errors;
                normal += Decode(par, bad, "").Errors;
            }
        }
        Assert.True(exploding > normal, $"{exploding} errors with explode, {normal} without");
    }

    /// <summary>MJPEG packets that use tables of the packets before.</summary>
    [Fact]
    public void MjpegState()
    {
        var a = Packets(Sample("mjpeg"), out var par);
        var b = Packets(Sample("mjpeg-tables"), out _);
        // without DHT segments the last tables stay valid; here they come from a packet with other ones
        var bare = a.Select(static p =>
        {
            var o = new List<byte>(p);
            for (int i = 2; i + 4 < o.Count && o[i] == 0xFF && o[i + 1] != 0xDA;)
            {
                int n = 2 + (o[i + 2] << 8 | o[i + 3]);
                if (o[i + 1] == 0xC4) o.RemoveRange(i, n); else i += n;
            }
            return o.ToArray();
        }).ToList();
        foreach (var packets in (List<byte[]>[])[bare, [.. a[..9], .. b[..5], .. bare[5..12], .. a[3..9]], [.. b[..1], .. bare[..9]]])
        {
            var expected = Decode(par, packets, "");
            Assert.True(expected.Frames.Count > 8);
            foreach (string threads in (string[])[Frame3, "-threads 4"])
            {
                var actual = Timed(() => Decode(par, packets, threads));
                Assert.Equal(expected.Frames, actual.Frames);
                Assert.Equal(expected.Errors, actual.Errors);
            }
        }
    }

    /// <summary>Repeated runs, to give races a chance.</summary>
    [Theory]
    [InlineData("h264", "-threads 4")]
    [InlineData("h264-slices", Slice4)]
    [InlineData("h264-mbaff", "-threads 4")]
    [InlineData("hevc-wpp", "-threads 4")]
    [InlineData("hevc-wpp", Slice4)]
    [InlineData("vp9", "-threads 4")]
    [InlineData("vp9", Slice4)]
    [InlineData("vvc-conformance/WPP_A_3.bit", "-threads 4")]
    [InlineData("vvc-conformance/TILE_A_2.bit", "-threads 4")]
    [InlineData("vp8", "-threads 4")]
    [InlineData("ffv1", "-threads 4")]
    [InlineData("mpeg4", "-threads 4")]
    [InlineData("mpeg4-packets", "-threads 4")]
    [InlineData("mpeg2", "-threads 4")]
    [InlineData("mjpeg", "-threads 4")]
    public void Repeated(string name, string threads)
    {
        var packets = Packets(Sample(name), out var par);
        var expected = Decode(par, packets, "");
        Assert.Equal(0, expected.Errors);
        for (int i = 0; i < 12; i++) Assert.Equal(expected.Frames, Timed(() => Decode(par, packets, threads)).Frames);
    }

    private static int WorkerCount()
    {
        int n = 0;
        foreach (string dir in Directory.GetDirectories("/proc/self/task"))
            try { if (File.ReadAllText(dir + "/comm").StartsWith("sharpff:", StringComparison.Ordinal)) n++; }
            catch (IOException) { } // has just ended
        return n;
    }

    /// <summary>The kernel removes joined threads a little later.</summary>
    private static void WaitForWorkers(int count)
    {
        for (int i = 0; i < 100 && WorkerCount() > count; i++) Thread.Sleep(10);
    }

    /// <summary>Decodes some packets, flushes, and returns what comes out when the stream starts again.</summary>
    private static List<string> DecodeAfterFlush(CodecParameters par, List<byte[]> packets, string options)
    {
        using var dec = Create(par, options);
        using var f = new Frame();
        var frames = new List<string>();
        for (int i = 0; i < 9 + packets.Count; i++)
        {
            if (i == 9)
            {
                dec.Flush();
                Assert.False(dec.TryReceive(f));
            }
            using var p = new Packet();
            p.CopyFrom(packets[i < 9 ? i : i - 9]);
            (p.Pts, p.Dts) = (i, i);
            dec.Send(p);
            if (i >= 9) Receive();
        }
        dec.SendEof();
        Receive();
        Assert.NotEmpty(frames);
        return frames;

        void Receive()
        {
            while (dec.TryReceive(f))
            {
                frames.Add(Describe(f, true));
                f.Unref();
            }
        }
    }

    [Theory]
    [InlineData("h264", Frame3)]
    [InlineData("h264-slices", Slice4)]
    [InlineData("hevc", Frame3)]
    [InlineData("hevc-wpp", Slice4)]
    [InlineData("vp9", Frame3)]
    [InlineData("vp9", Slice4)]
    [InlineData("vvc-conformance/WPP_A_3.bit", "-threads 4")]
    [InlineData("vp8", Frame3)]
    [InlineData("prores", Frame3)]
    [InlineData("ffv1", Slice4)]
    [InlineData("mpeg4", Frame3)]
    [InlineData("mpeg2", Slice4)]
    [InlineData("mjpeg", Frame3)]
    [InlineData("mjpeg-tables", Frame3)]
    public void FlushAndEarlyDispose(string name, string threads)
    {
        var packets = Packets(Sample(name), out var par);
        WaitForWorkers(0); // those of the test before this one
        int before = WorkerCount();
        Assert.Equal(DecodeAfterFlush(par, packets, ""), Timed(() => DecodeAfterFlush(par, packets, threads)));
        for (int n = 1; n < 10; n++)
            Assert.True(Timed(() =>
            {
                using var dec = Create(par, threads);
                for (int i = 0; i < n; i++)
                {
                    using var p = new Packet();
                    p.CopyFrom(packets[i]);
                    dec.Send(p);
                }
                if (n > 2) Assert.True(WorkerCount() > before, "no workers");
                return true;
            }));
        WaitForWorkers(before);
        Assert.Equal(before, WorkerCount());
    }

    /// <summary>The frames of a packet come out when N - 1 more packets have been sent, as in C.</summary>
    [Fact]
    public void Delay()
    {
        var packets = Packets(Sample("prores"), out var par);
        using var dec = Create(par, "-threads 3");
        using var f = new Frame();
        for (int i = 0; i < 6; i++)
        {
            using var p = new Packet();
            p.CopyFrom(packets[i]);
            p.Pts = i;
            dec.Send(p);
            Assert.Equal(i >= 2, dec.TryReceive(f));
            if (i >= 2) Assert.Equal(i - 2, f.Pts);
        }
    }

    private sealed class Sum(int failAt = int.MaxValue) : ISliceWork
    {
        public readonly int[] Runs = new int[1000];
        public void RunSlice(int index, int thread)
        {
            Interlocked.Increment(ref Runs[index]);
            if (index >= failAt) throw new InvalidOperationException(index.ToString());
        }
    }

    [Fact]
    public void SliceThreadsRunEverythingOnce()
    {
        using var t = new SliceThreads(4);
        var w = new Sum();
        t.Execute(w, 1000);
        for (int i = 0; i < 2000; i++) t.Execute(w, i % 7);
        for (int i = 0; i < 1000; i++) Assert.Equal(1 + Enumerable.Range(0, 2000).Count(k => i < k % 7), w.Runs[i]);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 2000; i++) t.Execute(w, 8);
        // nothing per job; the runtime may allocate something once when a monitor is contended for the first time
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 2000);
        // the error of the lowest index is reported, and the threads stay usable
        for (int i = 0; i < 50; i++) Assert.Equal("5", Assert.Throws<InvalidOperationException>(() => t.Execute(new Sum(5), 100)).Message);
        t.Execute(w, 10);
    }

    [Fact]
    public void RowProgressWakesWaiters()
    {
        var p = new RowProgress();
        int seen = 0;
        var threads = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
        {
            for (int i = 0; i < 5000; i++)
            {
                p.Await(i);
                if (p.Value >= i) Interlocked.Increment(ref seen);
            }
            p.Await(RowProgress.Done);
        }) { IsBackground = true }).ToArray();
        foreach (var t in threads) t.Start();
        for (int i = 0; i < 5000; i++) p.Report(i);
        p.Complete();
        foreach (var t in threads) Assert.True(t.Join(Limit));
        Assert.Equal(20000, seen);
    }
}
