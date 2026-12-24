// Port of ff_mjpeg_unescape_sos for JPEG-LS (libavcodec/mjpegdec.c, LGPL-2.1-or-later).
namespace FFmpeg.Codec.CPort;

internal partial class JpegLs
{
    private readonly PutBitContext _pb = new();

    /// <summary>Removes the stuffed bits: a byte behind 0xFF has only seven.</summary>
    private int ff_mjpeg_unescape_sos(MJpegDecodeContext s)
    {
        int size = bytestream2_get_bytes_left(s.gB);
        if (s.buffer.IsNull || s.buffer.A.Length < size + 64) s.buffer = new(new byte[size + size / 8 + 64]);
        ReadOnlySpan<byte> src = s.gB.buffer.Bytes(size);
        var pb = _pb;
        init_put_bits(pb, s.buffer, s.buffer.A.Length - 16);
        int from = 0, p = 0;
        bool found = false;
        while (true)
        {
            int i = p < size ? src[p..].IndexOf((byte)0xFF) : -1;
            if (i < 0) break;
            p += i + 1;
            if (p >= size) break;
            CopyBits(pb, src[from..(p - 1)]);
            int x = src[p++];
            while (x == 0xFF && p < size) x = src[p++];
            from = p;
            if ((x & 0x80) == 0) { put_bits(pb, 15, (uint)(0x7F80 | x)); continue; }
            if (x is < 0xD0 or > 0xD7) p -= 2;
            found = true;
            break;
        }
        if (!found) CopyBits(pb, src[(p = size) >= from ? from.. : size..]);
        flush_put_bits(pb);
        int n = put_bytes_output(pb);
        s.buffer.A.AsSpan(n, 32).Clear();
        s.gB.buffer += p;
        return init_get_bits8(s.gb, s.buffer, n);
    }

    private static void CopyBits(PutBitContext pb, ReadOnlySpan<byte> s)
    {
        for (; s.Length >= 4; s = s[4..]) put_bits(pb, 32, System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(s));
        foreach (byte b in s) put_bits(pb, 8, b);
    }
}
