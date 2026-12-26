// Port of GET_UTF8 in libavutil/common.h and utf8_check in libavcodec/decode.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec;

internal static class Utf8
{
    /// <summary>GET_UTF8: length of the sequence at the start of s, with C's old rules (up to 6 bytes, overlong forms allowed); 0 if it is invalid.</summary>
    public static int Length(ReadOnlySpan<byte> s, out uint code)
    {
        code = s.At(0);
        uint top = (code & 128) >> 1;
        int n = 1;
        if ((code & 0xc0) == 0x80 || code >= 0xFE) return 0;
        while ((code & top) != 0)
        {
            uint t = (uint)s.At(n++) - 128;
            if (t >> 6 != 0) return 0;
            code = (code << 6) + t;
            top <<= 5;
        }
        code &= (top << 1) - 1;
        return n;
    }

    public static bool IsValid(ReadOnlySpan<byte> s)
    {
        while (s.At(0) != 0)
        {
            int ascii = s.IndexOfAnyExceptInRange((byte)1, (byte)127);
            if (ascii < 0) return true;
            s = s[ascii..];
            if (s[0] == 0) return true;
            int n = Length(s, out uint c);
            if (n == 0) return false;
            uint min = n == 1 ? 0 : n == 2 ? 0x80 : 1u << (5 * n - 4);
            if (c < min || c >= 0x110000 || c == 0xFFFE || c is >= 0xD800 and <= 0xDFFF) return false;
            s = s[n..];
        }
        return true;
    }
}
