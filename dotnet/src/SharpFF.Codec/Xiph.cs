// Port of libavcodec/xiph.c (LGPL-2.1-or-later).
namespace SharpFF.Codec;

public static class Xiph
{
    /// <summary>avpriv_split_xiph_headers: the ranges of the three headers packed in extradata, with 16-bit sizes or Xiph lacing.</summary>
    public static bool SplitHeaders(ReadOnlySpan<byte> d, int firstHeaderSize, Span<Range> headers)
    {
        if (d.Length >= 6 && (d[0] << 8 | d[1]) == firstHeaderSize)
        {
            int p = 0;
            for (int i = 0; i < 3; i++)
            {
                if (p + 2 > d.Length) return false;
                int len = d[p] << 8 | d[p + 1];
                p += 2;
                if (len > d.Length - p) return false;
                headers[i] = p..(p + len);
                p += len;
            }
            return true;
        }
        if (d.Length < 3 || d[0] != 2) return false;
        int pos = 1;
        long overall = 3;
        Span<int> size = stackalloc int[2];
        for (int i = 0; i < 2; i++, pos++)
        {
            for (; overall < d.Length && pos < d.Length && d[pos] == 0xff; pos++)
            {
                size[i] += 0xff;
                overall += 0x100;
            }
            if (pos >= d.Length) return false;
            size[i] += d[pos];
            overall += d[pos];
            if (overall > d.Length) return false;
        }
        headers[0] = pos..(pos + size[0]);
        headers[1] = (pos + size[0])..(pos + size[0] + size[1]);
        headers[2] = (pos + size[0] + size[1])..d.Length;
        return pos + size[0] + size[1] <= d.Length;
    }
}
