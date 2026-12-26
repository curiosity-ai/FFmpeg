using SharpFF.Util;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

public class FlacTests
{
    private static string Src(int bits, int ch, string expr = "0.45*sin(n*0.021*(1+0.3*ch))+0.3*sin(n*0.13+ch)+0.05*random(ch)") =>
        $"-f lavfi -i aevalsrc=exprs='{string.Join('|', Enumerable.Range(0, ch).Select(c => expr.Replace("ch", c.ToString())))}':s=48000:d=0.4,asetnsamples=4096:p=0,aformat={(bits == 16 ? "s16" : "s32")} ";

    /// <summary>FLAC written by the reference encoder.</summary>
    private static string Flac(string name, int bits, int ch, string opts = "-compression_level 8") =>
        Media($"flac_{name}_{bits}_{ch}.flac", Src(bits, ch) + $"-strict -2 -bits_per_raw_sample {bits} {opts}");

    [Theory]
    [InlineData(16, 1), InlineData(16, 2), InlineData(16, 3), InlineData(16, 4), InlineData(16, 5), InlineData(16, 6), InlineData(16, 7), InlineData(16, 8)]
    [InlineData(24, 1), InlineData(24, 2), InlineData(24, 6), InlineData(32, 1), InlineData(32, 2)]
    public void DecodeAndDemux(int bits, int ch)
    {
        string f = Flac("dec", bits, ch);
        AssertSame(f, bits == 16 ? "-f framemd5" : "-c:a pcm_s32le -f framemd5");
        AssertSame(f, "-c copy -f framecrc");
        AssertSame(f, "-c copy -f flac");
    }

    [Theory]
    [InlineData("indep"), InlineData("left_side"), InlineData("right_side"), InlineData("mid_side")]
    public void ChannelModes(string mode)
    {
        foreach (int bits in (int[])[16, 24, 32])
        {
            string f = Flac("cm_" + mode, bits, 2, "-ch_mode " + mode);
            AssertSame(f, bits == 16 ? "-f framemd5" : "-c:a pcm_s32le -f framemd5");
            AssertSame(f, $"-strict -2 -c:a flac -ch_mode {mode} -f flac");
        }
    }

    [Fact]
    public void EncodeAllLevels()
    {
        for (int level = 0; level <= 12; level++)
            foreach (int bits in (int[])[16, 24, 32])
                AssertSame(Flac("dec", bits, 2), $"-strict -2 -c:a flac -compression_level {level} -f flac");
        AssertSame(Flac("dec", 16, 6), "-c:a flac -f framecrc");
    }

    [Theory]
    [InlineData("-exact_rice_parameters 1"), InlineData("-min_partition_order 2 -max_partition_order 5"), InlineData("-lpc_type none")]
    [InlineData("-lpc_type fixed -compression_level 8"), InlineData("-prediction_order_method 2level"), InlineData("-prediction_order_method 8level")]
    [InlineData("-prediction_order_method search -max_prediction_order 7 -min_prediction_order 3"), InlineData("-lpc_coeff_precision 9")]
    [InlineData("-frame_size 1000 -compression_level 12"), InlineData("-frame_size 4001"), InlineData("-frame_size 17")]
    [InlineData("-multi_dim_quant 1 -max_prediction_order 2 -frame_size 8192")]
    public void EncoderOptions(string opts)
    {
        AssertSame(Flac("dec", 16, 2), $"-c:a flac {opts} -f flac");
        AssertSame(Flac("dec", 24, 2), $"-c:a flac {opts} -f flac");
    }

    [Theory]
    [InlineData("noise", "2*random(ch)-1"), InlineData("square", "1-2*mod(floor(n/(3+ch)),2)"), InlineData("const", "0.25*lt(n,5000)")]
    [InlineData("wasted", "round(sin(n*0.03+ch)*200)/1024")]
    public void ExtremeSignals(string name, string expr)
    {
        foreach (int bits in (int[])[16, 24, 32])
        {
            string f = Media($"flac_{name}_{bits}.flac", Src(bits, 2, expr) + $"-strict -2 -bits_per_raw_sample {bits}");
            AssertSame(f, bits == 16 ? "-f framemd5" : "-c:a pcm_s32le -f framemd5");
            foreach (int level in (int[])[0, 5, 8, 12]) AssertSame(f, $"-strict -2 -c:a flac -compression_level {level} -f flac");
        }
    }

    [Fact]
    public void FateSample() => AssertSame(Fate("cover_art/cover_art.flac"), "-map 0:a -f framemd5");

    [Fact]
    public void DamagedInput()
    {
        string src = Flac("dec", 16, 2);
        // whole frames missing and truncation: same resynchronisation and timestamps as C
        byte[] good = File.ReadAllBytes(src);
        Damage(d => { d.RemoveRange(20000, 7000); return d; }, same: true);
        Damage(d => { d.RemoveRange(good.Length - 3000, 3000); return d; }, same: true);
        for (int seed = 0; seed < 60; seed++)
        {
            var r = new Random(seed);
            Damage(d =>
            {
                for (int i = 0; i < 1 + seed % 7; i++) d[r.Next(seed % 3 == 0 ? 0 : 8300, d.Count)] = (byte)r.Next(256);
                return seed % 5 == 0 ? d.GetRange(0, r.Next(d.Count)) : d;
            }, same: false);
        }

        void Damage(Func<List<byte>, List<byte>> f, bool same)
        {
            string tmp = Path.GetTempFileName();
            try
            {
                File.WriteAllBytes(tmp, [.. f([.. good])]);
                if (same) AssertSame(tmp, "-c copy -f framecrc");
                else
                    try { Net(tmp, "-f framemd5", "-max_error_rate 1"); }
                    catch (SharpFFException) { }
            }
            finally { File.Delete(tmp); }
        }
    }
}
