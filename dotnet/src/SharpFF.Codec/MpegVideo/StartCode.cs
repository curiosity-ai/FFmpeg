// Port of avpriv_find_start_code from libavcodec/utils.c (LGPL-2.1-or-later).
using System.Buffers.Binary;

namespace SharpFF.Codec.MpegVideo;

public static class StartCode
{
    /// <summary>
    /// avpriv_find_start_code: searches buf from pos for 00 00 01 xx. Returns the position after xx (or buf.Length);
    /// state receives the last four bytes read, i.e. 0x1xx when a code was found. state carries over between buffers.
    /// </summary>
    public static int Find(ReadOnlySpan<byte> buf, int pos, ref uint state)
    {
        if (pos >= buf.Length) return buf.Length;
        for (int i = 0; i < 3; i++)
        {
            uint tmp = state << 8;
            state = tmp + buf[pos++];
            if (tmp == 0x100 || pos == buf.Length) return pos;
        }
        // The prefix may begin up to three bytes back, but needs its last byte at pos - 1 or later.
        int hit = buf[(pos - 3)..].IndexOf((ReadOnlySpan<byte>)[0, 0, 1]);
        int end = hit < 0 ? buf.Length : Math.Min(pos + hit + 1, buf.Length);
        state = BinaryPrimitives.ReadUInt32BigEndian(buf[(end - 4)..]);
        return end;
    }
}
