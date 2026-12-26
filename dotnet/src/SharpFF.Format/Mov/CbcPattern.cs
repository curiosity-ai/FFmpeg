// Port of cbcs_decrypt_range of libavformat/mov.c and mov_cbcs_write_encrypted of libavformat/movenccenc.c (LGPL-2.1-or-later).
using System.Buffers;
using System.Security.Cryptography;

namespace SharpFF.Format.Mov;

/// <summary>
/// AES-CBC over a part of the blocks: <c>crypt</c> encrypted bytes, <c>skip</c> clear bytes, and so on. The incomplete block at the end stays clear.
/// The encrypted blocks are collected first, because a call into the crypto library for every single block is slow.
/// </summary>
internal static class CbcPattern
{
    public static void Apply(Aes aes, Span<byte> d, ReadOnlySpan<byte> iv, int crypt, int skip, bool encrypt)
    {
        if (d.Length < 16) return;
        if (skip == 0)
        {
            Run(aes, d[..(d.Length & ~15)], iv, encrypt);
            return;
        }
        if (crypt == 0) return;
        var array = ArrayPool<byte>.Shared.Rent((d.Length / (crypt + skip) + 1) * crypt);
        try
        {
            int n = Move(d, array, crypt, skip, false);
            Run(aes, array.AsSpan(0, n), iv, encrypt);
            Move(d, array, crypt, skip, true);
        }
        finally { ArrayPool<byte>.Shared.Return(array); }
    }

    private static void Run(Aes aes, Span<byte> d, ReadOnlySpan<byte> iv, bool encrypt)
    {
        if (encrypt) aes.EncryptCbc(d, iv, d, PaddingMode.None);
        else aes.DecryptCbc(d, iv, d, PaddingMode.None);
    }

    private static int Move(Span<byte> d, Span<byte> blocks, int crypt, int skip, bool back)
    {
        int n = 0;
        while (d.Length >= 16)
        {
            int size = Math.Min(crypt, d.Length & ~15);
            if (back) blocks.Slice(n, size).CopyTo(d);
            else d[..size].CopyTo(blocks[n..]);
            n += size;
            if (d.Length <= size + skip) break;
            d = d[(size + skip)..];
        }
        return n;
    }
}
