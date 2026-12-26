using System.Text;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>The still image codecs and small encoders around them, byte-identical to the reference.</summary>
public class MoreImageTests
{
    private const string Sws = "-sws_flags bicubic+accurate_rnd+bitexact ";
    private static string Video(string format = "yuv420p") => Media($"more-images-{format}.mkv", $"-f lavfi -i testsrc2=s=322x182:r=10:d=0.5 -pix_fmt {format} -c:v ffv1");
    private static string Image(string name, string args) => Media($"more-images-{name}", $"-f lavfi -i testsrc2=s=322x182:r=10:d=0.4,noise=alls=9:all_seed=5 -c:v {args}");

    [Theory]
    [InlineData("aliaspix/first.pix")] [InlineData("aliaspix/firstgray.pix")]
    [InlineData("brenderpix/gears.pix")] [InlineData("brenderpix/maximafront.pix")] [InlineData("brenderpix/rivrock1.pix")]
    [InlineData("dds/fate_argb-aexp.dds")] [InlineData("dds/fate_dx10-bc1a.dds")] [InlineData("dds/fate_dx10-bc2.dds")] [InlineData("dds/fate_dx10-bc3.dds")]
    [InlineData("dds/fate_dx10-bc4.dds")] [InlineData("dds/fate_dx10-bc5.dds")] [InlineData("dds/fate_dxt1-normalmap.dds")] [InlineData("dds/fate_dxt2.dds")] [InlineData("dds/fate_dxt4.dds")]
    [InlineData("dds/fate_dxt5-aexp.dds")] [InlineData("dds/fate_dxt5-normalmap-ati.dds")] [InlineData("dds/fate_dxt5-xgxr.dds")] [InlineData("dds/fate_dxt5-ycocg-scaled.dds")]
    [InlineData("dds/fate_monob.dds")] [InlineData("dds/fate_pal.dds")] [InlineData("dds/fate_rgb1555.dds")] [InlineData("dds/fate_rgtc1s.dds")] [InlineData("dds/fate_rgtc2s.dds")]
    [InlineData("dds/fate_rgtc2u-xy.dds")] [InlineData("dds/fate_uyvy.dds")] [InlineData("dds/fate_ya.dds")]
    [InlineData("dirac/vts.profile-vc2-low-delay.drc")]
    [InlineData("dpx/cyan.dpx")] [InlineData("dpx/lena_4x_concat.dpx")] [InlineData("dpx/lighthouse_rgb48.dpx")]
    [InlineData("exr/rgb_scanline_float_piz_48x32.exr")] [InlineData("exr/rgb_scanline_half_b44_13x9.exr")] [InlineData("exr/rgb_scanline_pxr24_half_uint32_13x9.exr")]
    [InlineData("exr/rgb_tile_half_piz_dw_large.exr")] [InlineData("exr/rgb_tile_rle_half_float.exr")] [InlineData("exr/rgba_scanline_float_half_b44a_13x9.exr")] [InlineData("exr/rgba_slice_zip16.exr")]
    [InlineData("exr/ya_scanline_zip_half_12x8.exr")] [InlineData("exr/rgb_scanline_half_zip_dw_outside.exr")]
    [InlineData("jpeg2000/itu-iso/codestreams_profile0/p0_02.j2k")] [InlineData("jpeg2000/itu-iso/codestreams_profile0/p0_07.j2k")] [InlineData("jpeg2000/itu-iso/codestreams_profile0/p0_16.j2k")]
    [InlineData("jpeg2000/itu-iso/codestreams_profile1/p1_03.j2k")] [InlineData("jpeg2000/itu-iso/codestreams_profile1/p1_05.j2k")] [InlineData("jpeg2000/itu-iso/htj2k_bsets_profile0/ds0_ht_01_b11.j2k")]
    [InlineData("jpegls/128.jls")] [InlineData("jpegls/4.jls")] [InlineData("jpegls/ilv0_rst.jls")] [InlineData("jpegls/ilv1_rst.jls")]
    [InlineData("mxpeg/m1.mxg")] [InlineData("pictor/MFISH.PIC")] [InlineData("ptx/_113kw_pic.ptx")]
    [InlineData("psd/duotone-color.psd")] [InlineData("psd/lena-bitmap.psd")] [InlineData("psd/lena-rgb48.psd")] [InlineData("psd/lena-rgb_rle_127x127_16b.psd")] [InlineData("psd/lena-ya16.psd")] [InlineData("psd/lena-256c.psd")]
    [InlineData("sgi/libav_rgb48_rle.sgi")] [InlineData("sgi/libav_rgba_rle.sgi")] [InlineData("sgi/lena_gray16.sgi")] [InlineData("sgi/uvmap_rgb24_rle.sgi")]
    [InlineData("sunraster/gray.ras")] [InlineData("sunraster/lena-1bit-rle.sun")] [InlineData("sunraster/lena-24bit-rle.sun")] [InlineData("sunraster/lena-8bit-raw.sun")]
    [InlineData("xbm/lbw.xbm")] [InlineData("xbm/xl.xbm")]
    public void Samples(string file) => AssertSame(Fate(file), "-map 0:v -f framemd5");

    [Fact] public void DiracInter() => AssertSame(Fate("dirac/vts.profile-main.drc"), "-frames:v 12 -f framemd5");
    [Fact] public void Redcode() => AssertSame(Fate("r3d/4MB-sample.r3d"), "-map 0:v -frames:v 1 -f framemd5");

    /// <summary>SIMD of C writes whole vectors: at more than 8 bits, coefficients of the neighbouring slice are lost if slices are not a multiple of 4 wide.</summary>
    [Fact]
    public void Vc2NarrowSlices() => Assert.Equal(Ref(Image("narrow.drc", "vc2 -wavelet_type 5_3 -pix_fmt yuv422p10le -f dirac"), "-f framecrc", "-cpuflags 0"), Net(Image("narrow.drc", ""), "-f framecrc"));

    /// <summary>Raw SpeedHQ frames, as FATE decodes them.</summary>
    [Theory] [InlineData("speedhq/progressive.shq2", 64)] [InlineData("speedhq/singlefield.shq2", 32)]
    public void SpeedHq(string file, int height)
    {
        // in an AVI file, by changing the tag of one with raw packets of this size
        byte[] d = File.ReadAllBytes(Fate(file));
        string f = Path.Combine(Path.GetTempPath(), $"more-images-{Environment.ProcessId}-{Path.GetFileName(file)}.avi");
        try { File.WriteAllBytes(f, SyntheticTests.Avi("SHQ2", 112, height, 16, [d, d])); AssertSame(f, "-f framecrc"); }
        finally { File.Delete(f); }
    }

    /// <summary>Decoders on files that the encoders of the reference made: formats without a sample in FATE.</summary>
    [Theory]
    [InlineData("a.pcx", "pcx -pix_fmt rgb24 -f image2pipe")] [InlineData("pal.pcx", "pcx -pix_fmt pal8 -f image2pipe")] [InlineData("gray.pcx", "pcx -pix_fmt gray -f image2pipe")]
    [InlineData("a.xwd", "xwd -pix_fmt bgra -f image2pipe")] [InlineData("565.xwd", "xwd -pix_fmt rgb565be -f image2pipe")] [InlineData("pal.xwd", "xwd -pix_fmt pal8 -f image2pipe")]
    [InlineData("a.wbmp", "wbmp -f image2pipe")] [InlineData("a.hdr", "hdr -pix_fmt gbrpf32le -f image2pipe")]
    [InlineData("gbrp10.dpx", "dpx -pix_fmt gbrp10be -f image2pipe")] [InlineData("gbrp10le.dpx", "dpx -pix_fmt gbrp10le -f image2pipe")]
    [InlineData("gbrp12.dpx", "dpx -pix_fmt gbrp12be -f image2pipe")] [InlineData("gbrap12le.dpx", "dpx -pix_fmt gbrap12le -f image2pipe")] [InlineData("rgba64.dpx", "dpx -pix_fmt rgba64le -f image2pipe")]
    [InlineData("rgb24.jls", "jpegls -pix_fmt rgb24 -f image2pipe")] [InlineData("gray16.jls", "jpegls -pix_fmt gray16le -f image2pipe")] [InlineData("plane.jls", "jpegls -pred plane -pix_fmt gray -f image2pipe")]
    [InlineData("97.j2k", "jpeg2000 -format j2k -pix_fmt yuv422p10le -f image2pipe")] [InlineData("53.j2k", "jpeg2000 -format j2k -pred dwt53 -pix_fmt rgb24 -f image2pipe")]
    [InlineData("rpcl.j2k", "jpeg2000 -format j2k -prog rpcl -tile_width 128 -tile_height 64 -pix_fmt yuv420p -f image2pipe")]
    [InlineData("97.drc", "vc2 -pix_fmt yuv420p -f dirac")] [InlineData("53-320.drc", "vc2 -s 320x176 -wavelet_type 5_3 -pix_fmt yuv422p10le -f dirac")]
    [InlineData("haar-320.drc", "vc2 -s 320x176 -wavelet_type haar -pix_fmt yuv444p12le -f dirac")] [InlineData("haar0.drc", "vc2 -wavelet_type haar_noshift -pix_fmt yuv422p -f dirac")]
    [InlineData("a.apng", "apng")] [InlineData("a.fits", "fits -pix_fmt gray16be")] [InlineData("asv1.avi", "asv1")] [InlineData("asv2.avi", "asv2")]
    [InlineData("a.zmbv.avi", "zmbv -pix_fmt bgr0")] [InlineData("cfhd.mov", "cfhd -s 320x176 -pix_fmt yuv422p10le")] [InlineData("my.avi", "magicyuv -pix_fmt yuv422p")]
    [InlineData("zip.exr", "exr -compression zip16 -format half -pix_fmt gbrpf32le -f image2pipe")] [InlineData("float.exr", "exr -compression rle -format float -pix_fmt gbrpf32le -f image2pipe")]
    public void GeneratedSamples(string name, string args) => AssertSame(Image(name, args), "-f framecrc");

    [Theory]
    [InlineData("alias_pix")] [InlineData("alias_pix -pix_fmt gray")]
    [InlineData("dpx -pix_fmt gbrp10be")] [InlineData("dpx -pix_fmt gbrp12le")] [InlineData("dpx -pix_fmt rgba")]
    [InlineData("pcx -pix_fmt rgb24")] [InlineData("pcx -pix_fmt pal8")]
    [InlineData("sgi")] [InlineData("sgi -rle 0 -pix_fmt gray16be")] [InlineData("sunrast")] [InlineData("sunrast -rle 0 -pix_fmt gray")]
    [InlineData("wbmp")] [InlineData("xbm")] [InlineData("xwd -pix_fmt bgra")] [InlineData("xwd -pix_fmt rgb555le")]
    [InlineData("jpegls -pix_fmt rgb24")] [InlineData("jpegls -pred median -pix_fmt gray16le")]
    [InlineData("vc2 -s 64x48")] [InlineData("vc2 -s 64x64")] [InlineData("vc2 -s 64x64 -wavelet_type 5_3")] [InlineData("cfhd -s 320x176 -pix_fmt yuv422p10le -quality film3+")] [InlineData("asv2 -q:v 1")]
    [InlineData("vc2 -pix_fmt yuv420p")] [InlineData("vc2 -wavelet_type 5_3 -pix_fmt yuv422p10le")]
    [InlineData("cfhd -s 320x176 -pix_fmt yuv422p10le")] [InlineData("cfhd -s 320x176 -pix_fmt gbrp12le")]
    [InlineData("jpeg2000 -pix_fmt yuv420p")] [InlineData("jpeg2000 -pred dwt53 -pix_fmt rgb24")]
    [InlineData("a64multi")] [InlineData("a64multi5")] [InlineData("asv1")] [InlineData("asv2")]
    [InlineData("magicyuv -pred median -pix_fmt yuv420p")] [InlineData("magicyuv -pred gradient -pix_fmt gbrp")]
    [InlineData("msrle")] [InlineData("msvideo1 -s 320x176")] [InlineData("fits -pix_fmt gray16be")]
    [InlineData("tiff -compression_algo raw -pix_fmt rgb24")] [InlineData("tiff -compression_algo packbits -pix_fmt yuv420p")] [InlineData("tiff -compression_algo lzw -pix_fmt rgb48le")]
    public void Encoders(string codec) => AssertSame(Video(codec.Contains("gbrp") ? "gbrp" : "yuv420p"), Sws + $"-c:v {codec} -f framecrc");

    /// <summary>The deflate of .NET makes other (valid) streams than C's: C must decode the port's file to the same pictures.</summary>
    [Theory]
    [InlineData("apng", "apng")] [InlineData("zmbv -pix_fmt bgr0", "avi")] [InlineData("tiff -compression_algo deflate -pix_fmt rgb24", "matroska")]
    public void Deflate(string codec, string format)
    {
        string f = Path.Combine(Path.GetTempPath(), $"more-images-{Environment.ProcessId}-{format}");
        try
        {
            string options = Sws + $"-c:v {codec} -f {format}";
            File.WriteAllBytes(f, Ref(Video(), options));
            string c = Encoding.ASCII.GetString(Ref(f, "-f framecrc"));
            File.WriteAllBytes(f, Net(Video(), options));
            Assert.Equal(c, Encoding.ASCII.GetString(Ref(f, "-f framecrc")));
        }
        finally { File.Delete(f); }
    }

    [Theory]
    [InlineData("dds/fate_dx10-bc1a.dds")] [InlineData("dds/fate_dx10-bc5.dds")] [InlineData("dds/fate_pal.dds")]
    [InlineData("dirac/vts.profile-vc2-low-delay.drc")] [InlineData("dirac/vts.profile-main.drc")]
    [InlineData("dpx/cyan.dpx")] [InlineData("exr/rgb_scanline_half_b44_13x9.exr")] [InlineData("exr/rgb_scanline_float_piz_48x32.exr")] [InlineData("exr/rgba_slice_zip16.exr")] [InlineData("exr/rgb_scanline_pxr24_half_uint32_13x9.exr")]
    [InlineData("jpeg2000/itu-iso/codestreams_profile0/p0_02.j2k")] [InlineData("jpeg2000/itu-iso/codestreams_profile0/p0_16.j2k")] [InlineData("jpeg2000/itu-iso/htj2k_bsets_profile0/ds0_ht_01_b11.j2k")]
    [InlineData("jpegls/128.jls")] [InlineData("jpegls/ilv1_rst.jls")] [InlineData("mxpeg/m1.mxg")] [InlineData("pictor/MFISH.PIC")]
    [InlineData("psd/lena-rgb_rle_127x127_16b.psd")] [InlineData("ptx/_113kw_pic.ptx")] [InlineData("sgi/libav_rgb48_rle.sgi")] [InlineData("sgi/libav_rgba_rle.sgi")]
    [InlineData("sunraster/lena-24bit-rle.sun")] [InlineData("xbm/xl.xbm")] [InlineData("aliaspix/first.pix")] [InlineData("brenderpix/gears.pix")]
    public void DamagedSamples(string file) => Fuzz.Run(Fate(file), 12, maxFrames: 6);

    [Theory]
    [InlineData("53-320.drc", "vc2 -s 320x176 -wavelet_type 5_3 -pix_fmt yuv422p10le -f dirac")] [InlineData("a.pcx", "pcx -pix_fmt rgb24 -f image2pipe")] [InlineData("a.hdr", "hdr -pix_fmt gbrpf32le -f image2pipe")]
    [InlineData("gbrp10.dpx", "dpx -pix_fmt gbrp10be -f image2pipe")] [InlineData("97.j2k", "jpeg2000 -format j2k -pix_fmt yuv422p10le -f image2pipe")]
    [InlineData("a.xwd", "xwd -pix_fmt bgra -f image2pipe")] [InlineData("a.apng", "apng")] [InlineData("cfhd.mov", "cfhd -s 320x176 -pix_fmt yuv422p10le")]
    public void DamagedGenerated(string name, string args) => Fuzz.Run(Image(name, args), 12, maxFrames: 4);

    /// <summary>The size of a linked image is that of its target.</summary>
    [Fact]
    public void LinkedSequence()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"more-images-links-{Environment.ProcessId}");
        Directory.CreateDirectory(dir);
        try
        {
            for (int i = 0; i < 3; i++) File.CreateSymbolicLink(Path.Combine(dir, $"{i}.pix"), Fate("aliaspix/first.pix"));
            AssertSame(Path.Combine(dir, "%d.pix"), "-f framecrc", "-c:v alias_pix");
        }
        finally { Directory.Delete(dir, true); }
    }
}
