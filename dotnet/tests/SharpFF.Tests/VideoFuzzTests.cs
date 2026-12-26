namespace SharpFF.Tests;

/// <summary>Damaged graphs of all video filters: only SharpFFException may come out.</summary>
public class VideoFuzzTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void MalformedGraphs(int seed)
    {
        var seeds = VideoGraph.Seeds(typeof(VideoFilterTests), typeof(VideoColorTests), typeof(VideoFieldTests), typeof(VideoDenoiseTests), typeof(VideoStylizeTests));
        // not graphs with sources of their own, and none that name files
        var graphs = string.Join('\n', seeds).Split('\n').Where(static l => !l.StartsWith("p ") && !l.StartsWith("s ") && !l.Contains('{') && !l.Contains("file") && !l.Contains("/dev"))
            .Select(static l => l[(l.StartsWith("odd ") || l.StartsWith("flt ") || l.StartsWith("gfl ") || l.StartsWith("~20 ") ? 4 : l.Length > 2 && l[1] == ' ' ? 2 : 0)..].Replace('¶', '\n'));
        Assert.True(seeds.Count > 40);
        FilterTests.Fuzz([.. graphs], 3000, 160, 120, seed);
    }
}
