using System.Text;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Streams that tools/gen/synthetic.py writes for decoders without a public sample. The reference has to decode a minimum of frames, and the port the same.</summary>
public class GeneratedStreamTests
{
    [Theory] [InlineData("screenpressor")] [InlineData("game")] [InlineData("desktop")] [InlineData("agmvideo")] [InlineData("raw")] [InlineData("image")] [InlineData("audio")]
    public void DecodesLikeTheReference(string group) => Run(group);

    /// <summary>IMM5 wraps H.264 and HEVC packets.</summary>
    [Fact]
    public void Imm5()
    {
        string h264 = Fate("h264-conformance/AUD_MW_E.264"), hevc = Fate("hevc-conformance/CAINIT_A_SHARP_4.bit");
        Run("imm5", dir =>
        {
            Reference.FFmpeg("-i", h264, "-c", "copy", "-frames:v", "40", "-f", "avi", dir + "/a.avi");
            Reference.FFmpeg("-i", hevc, "-c", "copy", "-frames:v", "40", "-f", "avi", dir + "/b.avi");
        });
    }

    [Theory] [InlineData("screenpressor", 1)] [InlineData("game", 6)] [InlineData("desktop", 6)] [InlineData("agmvideo", 6)] [InlineData("raw", 6)] [InlineData("image", 1)] [InlineData("audio", 6)]
    public void DamagedStreams(string group, int iterations)
    {
        string dir = Directory.CreateTempSubdirectory("ffmpeg-streams-").FullName;
        try
        {
            foreach (string[] l in Generate(dir, group))
            {
                string[] options = l[1].Split(' ');
                int c = Array.FindIndex(options, static o => o.StartsWith("-c:"));
                Fuzz.Run(Path.Combine(dir, l[0]), iterations, options.Contains("image2") ? "image2" : null, 10, c < 0 ? null : options[c + 1]);
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>The name, the input options and the least number of frames of each file.</summary>
    private static string[][] Generate(string dir, string group)
    {
        byte[] list = Exec("python3", "-I", Path.Combine(DotnetDir, "tools/gen/synthetic.py"), dir, group, dir);
        string[] lines = Encoding.UTF8.GetString(list).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.NotEmpty(lines);
        return [.. lines.Select(static l => l.Split('\t'))];
    }

    private static void Run(string group, Action<string>? prepare = null)
    {
        string dir = Directory.CreateTempSubdirectory("ffmpeg-streams-").FullName;
        try
        {
            prepare?.Invoke(dir);
            foreach (string[] l in Generate(dir, group))
            {
                string f = Path.Combine(dir, l[0]), c = Encoding.UTF8.GetString(Ref(f, "-f framecrc", l[1]));
                int frames = c.Split('\n').Count(static x => x.Length > 0 && x[0] != '#');
                Assert.True(frames >= int.Parse(l[2]), $"{l[0]}: the reference only decodes {frames} frames");
                string net = Encoding.UTF8.GetString(Net(f, "-f framecrc", l[1]));
                Assert.True(c == net, $"{l[0]} differs\nC:\n{c}\nport:\n{net}");
            }
        }
        finally { Directory.Delete(dir, true); }
    }
}
