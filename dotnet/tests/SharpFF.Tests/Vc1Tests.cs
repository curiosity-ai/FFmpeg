namespace SharpFF.Tests;

/// <summary>VC-1, WMV3, MSS1 and MSS2, and the vc1 and vc1test formats.</summary>
public class Vc1Tests
{
    private static string Remux(string fate) => Reference.Media("vc1rv-" + Path.GetFileNameWithoutExtension(fate) + ".mkv", $"-i {Reference.Fate(fate)} -c copy -an");

    [Theory]
    [InlineData("SA00040.vc1")]
    [InlineData("SA00050.vc1")]
    [InlineData("SA10091.vc1")]
    [InlineData("SA10143.vc1")]
    [InlineData("SA20021.vc1")]
    [InlineData("ilaced_twomv.vc1")]
    [InlineData("SMM0005.rcv")]
    [InlineData("SMM0015.rcv")]
    public void Conformance(string name)
    {
        string f = Reference.Fate("vc1/" + name);
        Reference.AssertSame(f);
        Reference.AssertSame(f, "-c copy -f framecrc");
        Reference.AssertSame(f, "-c copy -f " + (name.EndsWith(".vc1") ? "vc1" : "vc1test"));
    }

    [Theory]
    [InlineData("mss1/screen_codec.wmv")]
    [InlineData("mss2/mss2_2.wmv")]
    [InlineData("mss2/msscreencodec.wmv")]
    [InlineData("mss2/rle555.wmv")]
    [InlineData("mss2/rle555s.wmv")]
    [InlineData("mss2/rlepal.wmv")]
    [InlineData("mss2/rlepals.wmv")]
    public void Screen(string name) => Reference.AssertSame(Remux(name));

    /// <summary>The edit list of MOV marks packets before the start: their pictures are decoded but not shown.</summary>
    [Theory]
    [InlineData("vc1/SMM0005.rcv")]
    [InlineData("rv60/test72x72.rmhd")]
    public void DiscardedPackets(string name) =>
        Reference.AssertSame(Reference.Media("discard-" + Path.GetFileNameWithoutExtension(name) + ".mov", $"-i {Reference.Fate(name)} -map 0:v:0 -c copy -frames:v 12 -strict -2"), "-fps_mode passthrough -f framecrc");

    /// <summary>AVI, ASF and MP4 store WVC1 frames without the first start code; both fields are divided by a marker.</summary>
    [Theory]
    [InlineData("SA10143.vc1", 720, 480)]
    [InlineData("SA00050.vc1", 320, 240)]
    public void WithoutStartCodes(string name, int width, int height)
    {
        string file = Path.Combine(Path.GetTempPath(), $"wvc1-{Guid.NewGuid():N}.avi");
        try
        {
            File.WriteAllBytes(file, Wvc1Avi(File.ReadAllBytes(Reference.Fate("vc1/" + name)), width, height));
            Reference.AssertSame(file, "-fps_mode passthrough -f framecrc");
        }
        finally { File.Delete(file); }
    }

    /// <summary>Without any start code of a picture the parser gives the whole stream as one packet at its end.</summary>
    [Fact]
    public void ParserWithoutPicture()
    {
        string file = Path.Combine(Path.GetTempPath(), $"wvc1-{Guid.NewGuid():N}.avi"), mp4 = Path.ChangeExtension(file, "mp4");
        try
        {
            File.WriteAllBytes(file, Wvc1Avi(File.ReadAllBytes(Reference.Fate("vc1/SA10091.vc1")), 720, 480)); // slices, but no field start codes
            Reference.FFmpeg("-i", file, "-c", "copy", "-y", mp4);
            Reference.AssertSame(mp4, "-c copy -copyinkf -f framecrc");
        }
        finally
        {
            File.Delete(file);
            File.Delete(mp4);
        }
    }

    private static byte[] Wvc1Avi(byte[] d, int width, int height)
    {
        var extra = new List<byte>();
        var frames = new List<List<byte>>();
        var starts = new List<int>();
        for (int i = 0; i + 3 < d.Length; i++)
            if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1 && d[i + 3] is >= 10 and <= 15) starts.Add(i);
        for (int i = 0; i < starts.Count; i++)
        {
            var unit = d.AsSpan(starts[i]..(i + 1 < starts.Count ? starts[i + 1] : d.Length));
            if (unit[3] >= 14 && frames.Count == 0) extra.AddRange(unit);
            else if (unit[3] == 13) frames.Add([.. unit[4..]]);
            else if (unit[3] is 11 or 12) frames[^1].AddRange(unit);
        }
        static byte[] Ints(params int[] v) => [.. v.SelectMany(BitConverter.GetBytes)];
        static byte[] Chunk(string id, byte[] data) => [.. System.Text.Encoding.ASCII.GetBytes(id), .. BitConverter.GetBytes(data.Length), .. data, .. new byte[data.Length & 1]];
        int wvc1 = BitConverter.ToInt32("WVC1"u8);
        byte[] format = [.. Ints(40 + extra.Count, width, height, 1 | 24 << 16, wvc1, 0, 0, 0, 0, 0), .. extra];
        byte[] stream = [.. "vids"u8, .. Ints(wvc1, 0, 0, 0, 1, 25, 0, frames.Count, 1 << 20, 0, 0, 0, width | height << 16)];
        byte[] main = Ints(40000, 0, 0, 0, frames.Count, 0, 1, 1 << 20, width, height, 0, 0, 0, 0);
        byte[] header = [.. "hdrl"u8, .. Chunk("avih", main), .. Chunk("LIST", [.. "strl"u8, .. Chunk("strh", stream), .. Chunk("strf", format)])];
        byte[] movie = [.. "movi"u8, .. frames.SelectMany(static f => Chunk("00dc", [.. f]))];
        return Chunk("RIFF", [.. "AVI "u8, .. Chunk("LIST", header), .. Chunk("LIST", movie)]);
    }

    [Theory]
    [InlineData("vc1/SA20021.vc1")]
    [InlineData("vc1/SA10143.vc1")]
    [InlineData("vc1/ilaced_twomv.vc1")]
    [InlineData("vc1/SMM0005.rcv")]
    public void Damaged(string name) => VideoFuzz.Run(Reference.Fate(name), 5);

    [Theory]
    [InlineData("vc1/SA00040.vc1", 1, 2, 3, 4, 5, 6)]
    [InlineData("vc1/SA00050.vc1", 1, 2, 3, 4, 5, 6)]
    [InlineData("vc1/SA10091.vc1", 1, 2, 3, 4, 5, 6)]
    [InlineData("vc1/SA20021.vc1", 1, 2, 3, 4, 6)] // not 5: C gives different pictures from run to run
    [InlineData("vc1/SMM0005.rcv", 1, 3, 4, 5, 6, 8)]
    [InlineData("vc1/SMM0015.rcv", 1, 2, 3, 4, 5, 6)]
    public void Concealed(string name, params int[] seeds) => VideoFuzz.Concealed(Reference.Fate(name), seeds);

    /// <summary>Encrypted, so to the decoder every picture is damaged.</summary>
    [Fact]
    public void Encrypted() => Reference.AssertSame(Reference.Fate("wmv8/wmv_drm.wmv"), "-map 0:v -f framecrc");

    [Theory]
    [InlineData("mss1/screen_codec.wmv")]
    [InlineData("mss2/msscreencodec.wmv")]
    [InlineData("mss2/rle555s.wmv")]
    [InlineData("mss2/rlepals.wmv")]
    public void ScreenDamaged(string name) => VideoFuzz.Run(Remux(name), 8);
}
