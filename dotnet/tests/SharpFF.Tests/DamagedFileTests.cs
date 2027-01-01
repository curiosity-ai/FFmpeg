using System.Text;

namespace SharpFF.Tests;

/// <summary>Files with single wrong fields: the same packets and exit status as C.</summary>
public class DamagedFileTests
{
    /// <summary>Writes the bytes at an offset from the first occurrence of a tag, and copies the packets with both tools.</summary>
    [Theory]
    [InlineData("aac/al15_44.mp4", "stsz", 100, "00000000")] // an empty sample
    [InlineData("aac/al15_44.mp4", "stsz", 100, "20000000")] // does not fit into the 30 bits of AVIndexEntry
    [InlineData("aac/al15_44.mp4", "stsz", 100, "7fffffff")]
    [InlineData("aac/al15_44.mp4", "dref", 8, "00000000")]
    [InlineData("aac/al15_44.mp4", "dref", 8, "00000002")]
    [InlineData("aac/al15_44.mp4", "dref", 12, "00000008")]
    [InlineData("aac/al15_44.mp4", "stts", 8, "10000000")]
    [InlineData("mov/frag_overlap.mp4", "trun", 20, "2000000020000000")] // a sample that fails in the analysis fails again when it is read
    [InlineData("flv/streamloop.flv", "0x170000000001", 5, "E1")] // no avcC: the analysis ends at the packet without start codes
    public void Field(string sample, string tag, int offset, string bytes)
    {
        byte[] d = File.ReadAllBytes(Reference.Fate(sample));
        Convert.FromHexString(bytes).CopyTo(d, d.AsSpan().IndexOf(tag.StartsWith("0x") ? Convert.FromHexString(tag.AsSpan(2)) : Encoding.ASCII.GetBytes(tag)) + offset);
        Compare(d, Path.GetExtension(sample));
    }

    private static void Compare(byte[] file, string extension)
    {
        string path = Path.Combine(Path.GetTempPath(), $"damaged-{Guid.NewGuid():N}{extension}");
        File.WriteAllBytes(path, file);
        try { CliTests.Run($"crc|-i {path} -map 0 -c copy -bitexact -f framecrc"); }
        finally { File.Delete(path); }
    }

    /// <summary>An alias in the dref atom names another file with the media data, which is not opened without -enable_drefs.</summary>
    [Fact]
    public void ExternalTrack()
    {
        var d = File.ReadAllBytes(Reference.Fate("aac/al15_44.mp4")).ToList();
        byte[] path = [.. "Vol:some:file"u8, 0];
        byte[] entry = [.. new byte[10], 3, .. "Vol"u8, .. new byte[24 + 12 + 64 + 16 + 4 + 16], 0, 0, 0, 2, .. "di"u8, 0, 2, 0, (byte)path.Length, .. path, 0xff, 0xff, 0, 0];
        byte[] box = [0, 0, 0, (byte)(entry.Length + 12), .. "alis"u8, 0, 0, 0, 0, .. entry];
        int Find(string tag) => d.ToArray().AsSpan().IndexOf(Encoding.ASCII.GetBytes(tag)) - 4;
        int dref = Find("dref"), old = d[dref + 3] - 16;
        d.RemoveRange(dref + 16, old);
        d.InsertRange(dref + 16, box);
        foreach (var tag in (string[])["moov", "trak", "mdia", "minf", "dinf", "dref"])
        {
            int at = Find(tag), size = (d[at] << 24 | d[at + 1] << 16 | d[at + 2] << 8 | d[at + 3]) + box.Length - old;
            (d[at], d[at + 1], d[at + 2], d[at + 3]) = ((byte)(size >> 24), (byte)(size >> 16), (byte)(size >> 8), (byte)size);
        }
        Compare([.. d], ".mp4");
    }
}
