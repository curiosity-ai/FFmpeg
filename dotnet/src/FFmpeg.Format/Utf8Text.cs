using System.Text;
using System.Text.Unicode;

namespace FFmpeg.Format;

/// <summary>UTF-8 text that may hold invalid bytes, as the C strings of the metadata do. Such a byte b becomes the lone surrogate 0xDC00 + b, so copying keeps it.</summary>
public static class Utf8Text
{
    public static string Decode(ReadOnlySpan<byte> d)
    {
        if (Utf8.IsValid(d)) return Encoding.UTF8.GetString(d);
        var s = new StringBuilder(d.Length);
        while (!d.IsEmpty)
        {
            bool ok = Rune.DecodeFromUtf8(d, out var rune, out int n) == System.Buffers.OperationStatus.Done;
            if (ok) s.Append(rune);
            else for (int i = 0; i < n; i++) s.Append((char)(0xDC00 + d[i]));
            d = d[n..];
        }
        return s.ToString();
    }

    public static byte[] Encode(string s)
    {
        if (!HasRawBytes(s)) return Encoding.UTF8.GetBytes(s);
        var o = new byte[s.Length * 3];
        int n = 0;
        for (int i = 0; i < s.Length;)
        {
            if (Rune.TryGetRuneAt(s, i, out var rune))
            {
                n += rune.EncodeToUtf8(o.AsSpan(n));
                i += rune.Utf16SequenceLength;
            }
            else if (s[i++] is >= '\uDC80' and <= '\uDCFF' and var c) o[n++] = (byte)c;
            else n += Rune.ReplacementChar.EncodeToUtf8(o.AsSpan(n));
        }
        return o[..n];
    }

    public static bool HasRawBytes(string s)
    {
        for (int i = s.AsSpan().IndexOfAnyInRange('\uDC80', '\uDCFF'); i >= 0 && i < s.Length; i++)
            if (s[i] is >= '\uDC80' and <= '\uDCFF' && (i == 0 || !char.IsHighSurrogate(s[i - 1]))) return true;
        return false;
    }
}
