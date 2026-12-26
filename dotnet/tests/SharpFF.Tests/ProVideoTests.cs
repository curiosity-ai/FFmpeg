using System.Buffers.Binary;
using SharpFF.Codec;

namespace SharpFF.Tests;

/// <summary>APV, the EVC parser and formats, and the raw AV1 formats.</summary>
public class ProVideoTests
{
    [Theory]
    [InlineData("apv/profile_422-10.apv")]
    [InlineData("apv/profile_400-10.apv")]
    public void ApvSamples(string sample)
    {
        string file = Reference.Fate(sample);
        Reference.AssertSame(file, "-f framemd5");
        Reference.AssertSame(file, "-c copy -f framecrc");
        Reference.AssertSame(file, "-c copy -f apv");
        Reference.AssertSame(file, "-c copy -f mp4");
    }

    /// <summary>APV streams with random coefficients: every format, bit depths, tiles, quantisation matrices and metadata.</summary>
    [Theory]
    [InlineData(0, 12, 1)]
    [InlineData(0, 16, 2)]
    [InlineData(2, 10, 3)]
    [InlineData(2, 12, 4)]
    [InlineData(2, 14, 5)]
    [InlineData(2, 16, 6)]
    [InlineData(3, 10, 7)]
    [InlineData(3, 12, 8)]
    [InlineData(3, 16, 9)]
    [InlineData(4, 10, 10)]
    [InlineData(4, 12, 11)]
    [InlineData(4, 16, 12)]
    public void ApvRandom(int format, int depth, int seed)
    {
        string file = Path.Combine(Path.GetTempPath(), $"apv_{format}_{depth}_{Environment.ProcessId}.apv");
        try
        {
            File.WriteAllBytes(file, new ApvWriter(new Random(seed), format, depth).Stream(3));
            // all frames must decode: every line without # is one
            string all = System.Text.Encoding.Latin1.GetString(Reference.Ref(file, "-f framemd5", "-xerror -err_detect explode"));
            Assert.Equal(3, all.Split('\n').Count(static l => l.Length > 0 && l[0] != '#'));
            Reference.AssertSame(file, "-f framemd5");
            Reference.AssertSame(file, "-c copy -f mov");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData("apv/profile_422-10.apv")]
    [InlineData("apv/profile_400-10.apv")]
    public void ApvDamaged(string sample) => VideoFuzz.Run(Reference.Fate(sample), 12);

    [Theory]
    [InlineData("-c copy -f framecrc")]
    [InlineData("-c copy -f mp4")]
    [InlineData("-c copy -f evc")]
    [InlineData("-c copy -f matroska")]
    [InlineData("-c copy -bsf:v evc_frame_merge -f framecrc")]
    public void Evc(string args) => Reference.AssertSame(Reference.Fate("evc/akiyo_cif.evc"), args);

    [Fact]
    public void EvcFromMp4()
    {
        string file = Reference.Media("akiyo_evc.mp4", $"-i {Reference.Fate("evc/akiyo_cif.evc")} -c copy");
        Reference.AssertSame(file, "-c copy -f framecrc");
        Reference.AssertSame(file, "-c copy -f mov");
    }

    [Theory]
    [InlineData("av1/annexb.obu", "-c copy -f framecrc")]
    [InlineData("av1/annexb.obu", "-c copy -f mp4")]
    [InlineData("av1/annexb.obu", "-c copy -f obu")]
    [InlineData("av1/still_picture_rgb.obu", "-c copy -f framecrc")]
    [InlineData("av1/still_picture_rgb.obu", "-c copy -f obu")]
    [InlineData("av1/switch_frame.ivf", "-c copy -f obu")]
    [InlineData("av1/film_grain.ivf", "-c copy -bsf:v av1_frame_merge -f framecrc")]
    [InlineData("av1/film_grain.ivf", "-c copy -bsf:v av1_metadata=td=remove -f framecrc")]
    [InlineData("av1-test-vectors/av1-1-b8-22-svc-L2T2.ivf", "-c copy -f obu")]
    public void Av1Raw(string sample, string args) => Reference.AssertSame(Reference.Fate(sample), args);

    [Fact]
    public void Av1Obu()
    {
        string file = Reference.Media("switch_frame.obu", $"-i {Reference.Fate("av1/switch_frame.ivf")} -c copy");
        Reference.AssertSame(file, "-c copy -f framecrc");
        Reference.AssertSame(file, "-c copy -f matroska");
    }

    /// <summary>C needs a hardware accelerator for AV1. Without one both tools demux and probe the file, write only the header, and fail alike.</summary>
    [Theory]
    [InlineData("av1/annexb.obu")]
    [InlineData("av1/still_picture_rgb.obu")]
    [InlineData("av1/film_grain.ivf")]
    [InlineData("av1-test-vectors/av1-1-b8-03-sizeup.ivf")]
    [InlineData("av1-test-vectors/av1-1-b8-22-svc-L2T2.ivf")]
    public void Av1NeedsHardware(string sample)
    {
        string file = Reference.Fate(sample), o1 = Path.GetTempFileName(), o2 = Path.GetTempFileName();
        try
        {
            int code = Reference.ExecAny(Path.Combine(Reference.RefDir, "ffmpeg"), "-v", "quiet", "-nostdin", "-bitexact", "-i", file, "-bitexact", "-f", "framecrc", "-y", o1).Code;
            Assert.NotEqual(0, code);
            Assert.Equal(code, Tool.Program.Main(["-v", "quiet", "-bitexact", "-i", file, "-bitexact", "-f", "framecrc", "-y", o2]));
            Assert.Equal(File.ReadAllText(o1), File.ReadAllText(o2));
        }
        finally { File.Delete(o1); File.Delete(o2); }
        ProbeCompare.Same("-show_streams", "-show_format", "-show_packets", "-show_frames", file);
    }

    /// <summary>Damaged headers: the same units are rejected as in C.</summary>
    [Theory]
    [InlineData("av1/switch_frame.ivf")]
    [InlineData("av1/non_uniform_tiling.ivf")]
    [InlineData("av1/frames_refs_short_signaling.ivf")]
    [InlineData("av1-test-vectors/av1-1-b8-22-svc-L2T2.ivf")]
    public void Av1Damaged(string sample)
    {
        string name = Path.GetFileNameWithoutExtension(sample);
        byte[] good = File.ReadAllBytes(Reference.Media($"dmg-{name}.obu", $"-i {Reference.Fate(sample)} -c copy -frames:v 30"));
        var units = new List<(int Start, int Size)>();
        for (int p = 0; p < good.Length;)
        {
            p += (good[p] & 4) != 0 ? 2 : 1;
            int size = 0;
            for (int shift = 0; ; shift += 7)
            {
                size |= (good[p] & 127) << shift;
                if (good[p++] < 128) break;
            }
            if (p > good.Length / 4 && size > 0) units.Add((p, size));
            p += size;
        }
        string file = Path.Combine(Path.GetTempPath(), $"av1-{Guid.NewGuid():N}.obu");
        try
        {
            for (int seed = 0; seed < 6; seed++)
            {
                var r = new Random(seed);
                var bad = (byte[])good.Clone();
                for (int i = 0; i <= seed % 3; i++)
                {
                    var (start, size) = units[r.Next(units.Count)];
                    bad[start + r.Next(Math.Min(size, 20))] ^= (byte)(1 << r.Next(8));
                }
                File.WriteAllBytes(file, bad);
                Reference.AssertSame(file, "-c copy -f obu");
                Reference.AssertSame(file, "-c copy -bsf:v av1_metadata=td=remove -f framecrc");
            }
        }
        finally
        {
            File.Delete(file);
        }
    }

    private sealed class ApvWriter(Random r, int format, int depth)
    {
        private readonly int _components = format switch { 0 => 1, 4 => 4, _ => 3 };
        private readonly int _width = r.Next(20, 300), _height = r.Next(20, 200);

        private static void U32(List<byte> o, uint v)
        {
            var b = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(b, v);
            o.AddRange(b);
        }

        public byte[] Stream(int frames)
        {
            var o = new List<byte>();
            for (int i = 0; i < frames; i++)
            {
                var au = new List<byte>("aPv1"u8.ToArray());
                if (i == 1) Unit(au, Metadata());
                Unit(au, Frame());
                if (i == 2) Unit(au, [67, 0, 0, 0, 255, 255, 255, 255]);
                U32(o, (uint)au.Count);
                o.AddRange(au);
            }
            return [.. o];
        }

        private static void Unit(List<byte> au, List<byte> unit)
        {
            U32(au, (uint)unit.Count);
            au.AddRange(unit);
        }

        /// <summary>Mastering display, light level and an unknown type.</summary>
        private List<byte> Metadata()
        {
            var o = new List<byte> { 66, 0, 0, 0 };
            U32(o, 26 + 6 + 5);
            var b = new byte[24];
            r.NextBytes(b);
            b[16] = b[20] = 0;
            o.AddRange([5, 24, .. b, 6, 4, 3, 232, 1, 144, 200, 3, 1, 2, 3]);
            return o;
        }

        private void FrameInfo(Bits b)
        {
            b.Put(8, 33);
            b.Put(8, 123);
            b.Put(3, 1);
            b.Put(5, 0);
            b.Put(24, (uint)_width);
            b.Put(24, (uint)_height);
            b.Put(4, (uint)format);
            b.Put(4, (uint)depth - 8);
            b.Put(8, 0);
            b.Put(8, 0);
        }

        private List<byte> Frame()
        {
            int mbW = (_width + 15) / 16, mbH = (_height + 15) / 16, tileW = r.Next(3, 20), tileH = r.Next(2, 14);
            var h = new Bits();
            h.Put(8, 1);
            h.Put(16, 1);
            h.Put(8, 0);
            FrameInfo(h);
            h.Put(8, 0);
            bool color = r.Next(2) == 0;
            h.Put(1, color ? 1u : 0);
            if (color)
            {
                h.Put(8, 9);
                h.Put(8, 16);
                h.Put(8, 9);
                h.Put(1, (uint)r.Next(2));
            }
            bool matrix = r.Next(2) == 0;
            h.Put(1, matrix ? 1u : 0);
            if (matrix) for (int i = 0; i < 64 * _components; i++) h.Put(8, (uint)r.Next(8, 40));
            h.Put(20, (uint)tileW);
            h.Put(20, (uint)tileH);
            h.Put(1, 0);
            h.Put(8, 0);
            var o = h.Bytes();
            int index = 0;
            for (int y = 0; y < mbH; y += tileH)
                for (int x = 0; x < mbW; x += tileW) Tile(o, index++, Math.Min(tileW, mbW - x) * Math.Min(tileH, mbH - y));
            return o;
        }

        private void Tile(List<byte> o, int index, int blocks)
        {
            var data = new List<byte>[_components];
            for (int c = 0; c < _components; c++) data[c] = Component(blocks * (c > 0 && format == 2 ? 2 : 4));
            int header = 5 + 5 * _components, padding = r.Next(3);
            U32(o, (uint)(header + data.Sum(d => d.Count) + padding));
            o.AddRange([0, (byte)header, 0, (byte)index]);
            foreach (var d in data) U32(o, (uint)d.Count);
            for (int c = 0; c < _components; c++) o.Add((byte)r.Next(10, 6 * depth - 20));
            o.Add(0);
            foreach (var d in data) o.AddRange(d);
            for (int i = 0; i < padding; i++) o.Add(0);
        }

        private List<byte> Component(int blocks)
        {
            var b = new Bits();
            int previous = 0, kDc = 5, kFirst = 0;
            for (int n = 0; n < blocks; n++)
            {
                int dc = Math.Clamp(previous + r.Next(-30, 31) * r.Next(1, 12), -3000, 3000), diff = Math.Abs(dc - previous);
                b.Vlc(diff, kDc);
                if (diff != 0) b.Put(1, dc < previous ? 1u : 0);
                (previous, kDc) = (dc, Math.Min(diff >> 1, 5));
                int scan = 1, kRun = 0, kLevel = kFirst, density = r.Next(1, 40);
                bool first = true;
                while (scan < 64)
                {
                    int run = Math.Min(r.Next(density), 64 - scan);
                    b.Vlc(run, kRun);
                    kRun = Math.Min(run >> 2, 2);
                    scan += run;
                    if (scan == 64) break;
                    int level = 1 + (r.Next(4) == 0 ? r.Next(r.Next(1, 700)) : r.Next(4));
                    b.Vlc(level - 1, kLevel);
                    b.Put(1, (uint)r.Next(2));
                    kLevel = Math.Min(level >> 2, 4);
                    if (first) kFirst = kLevel;
                    first = false;
                    scan++;
                }
            }
            return b.Bytes();
        }
    }

    private sealed class Bits
    {
        private readonly List<byte> _bytes = [];
        private int _free;

        public void Put(int n, uint v)
        {
            while (n-- > 0)
            {
                if (_free == 0)
                {
                    _bytes.Add(0);
                    _free = 8;
                }
                _free--;
                _bytes[^1] |= (byte)((v >> n & 1) << _free);
            }
        }

        public void Vlc(int v, int k)
        {
            if (v < 1 << k) Put(1, 1);
            else if (v < 2 << k)
            {
                Put(2, 0);
                v -= 1 << k;
            }
            else
            {
                Put(2, 1);
                v -= 2 << k;
                int zeros = 0;
                while (v >= 1 << zeros + k) v -= 1 << zeros++ + k;
                Put(zeros + 1, 1);
                k += zeros;
            }
            Put(k, (uint)v);
        }

        public List<byte> Bytes() => _bytes;
    }
}
