// Port of matroska_decode_buffer (libavformat/matroskadec.c), libavutil/lzo.c and libavformat/rmsipr.c (LGPL-2.1-or-later).
using System.IO.Compression;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Matroska;

internal static class MkvCompression
{
    internal const int Zlib = 0, BZlib = 1, Lzo = 2, HeaderStrip = 3;
    private const int MaxSize = 10_000_000;

    /// <summary>Decodes a lace or the codec private data into dst; false on error.</summary>
    internal static bool Decode(MkvEncoding e, ReadOnlySpan<byte> src, Packet dst)
    {
        if (src.Length >= MaxSize) return false;
        switch (e.Algo)
        {
            case HeaderStrip:
                var header = e.Settings.AsSpan();
                var d = dst.Alloc(header.Length + src.Length);
                header.CopyTo(d);
                src.CopyTo(d[header.Length..]);
                return true;
            case Lzo:
                for (int size = src.Length; ;)
                {
                    size *= 3;
                    int r = LzoDecode(src, dst.Alloc(size), out int n);
                    if (r == 0)
                    {
                        dst.Shrink(n);
                        return true;
                    }
                    if (r != LzoOutputFull || size >= MaxSize) return false;
                }
            case Zlib:
                return src.Length > 0 && Inflate(src, dst);
            default:
                return false;
        }
    }

    private static bool Inflate(ReadOnlySpan<byte> src, Packet dst)
    {
        for (int size = src.Length; ;)
        {
            size *= 3;
            using var dec = new ZLibDecoder();
            var r = dec.Decompress(src, dst.Alloc(size), out _, out int written);
            if (r == System.Buffers.OperationStatus.Done)
            {
                dst.Shrink(written);
                return true;
            }
            if (r != System.Buffers.OperationStatus.DestinationTooSmall || size >= MaxSize) return false;
        }
    }

    private const int LzoInputDepleted = 1, LzoOutputFull = 2, LzoInvalidBackPtr = 4, LzoError = 8;

    /// <summary>av_lzo1x_decode: 0, or a set of error flags.</summary>
    internal static int LzoDecode(ReadOnlySpan<byte> src, Span<byte> dst, out int written)
    {
        written = 0;
        if (src.IsEmpty || dst.IsEmpty) return (dst.IsEmpty ? LzoOutputFull : 0) | (src.IsEmpty ? LzoInputDepleted : 0);
        int ip = 0, op = 0, error = 0, state = 0;
        int x = Get(src, ref ip, ref error);
        if (x > 17)
        {
            Copy(src, dst, ref ip, ref op, x - 17, ref error);
            x = Get(src, ref ip, ref error);
            if (x < 16) error |= LzoError;
        }
        while (error == 0)
        {
            int cnt, back;
            if (x > 15)
            {
                if (x > 63)
                {
                    cnt = (x >> 5) - 1;
                    back = (Get(src, ref ip, ref error) << 3) + ((x >> 2) & 7) + 1;
                }
                else if (x > 31)
                {
                    cnt = Length(src, ref ip, x, 31, ref error);
                    x = Get(src, ref ip, ref error);
                    back = (Get(src, ref ip, ref error) << 6) + (x >> 2) + 1;
                }
                else
                {
                    cnt = Length(src, ref ip, x, 7, ref error);
                    back = (1 << 14) + ((x & 8) << 11);
                    x = Get(src, ref ip, ref error);
                    back += (Get(src, ref ip, ref error) << 6) + (x >> 2);
                    if (back == 1 << 14)
                    {
                        if (cnt != 1) error |= LzoError;
                        break;
                    }
                }
            }
            else if (state == 0)
            {
                cnt = Length(src, ref ip, x, 15, ref error);
                Copy(src, dst, ref ip, ref op, cnt + 3, ref error);
                x = Get(src, ref ip, ref error);
                if (x > 15) continue;
                cnt = 1;
                back = (1 << 11) + (Get(src, ref ip, ref error) << 2) + (x >> 2) + 1;
            }
            else
            {
                cnt = 0;
                back = (Get(src, ref ip, ref error) << 2) + (x >> 2) + 1;
            }
            CopyBack(dst, ref op, back, cnt + 2, ref error);
            state = x & 3;
            Copy(src, dst, ref ip, ref op, state, ref error);
            x = Get(src, ref ip, ref error);
        }
        written = op;
        return error;
    }

    private static int Get(ReadOnlySpan<byte> src, ref int ip, ref int error)
    {
        if (ip < src.Length) return src[ip++];
        error |= LzoInputDepleted;
        return 1;
    }

    private static int Length(ReadOnlySpan<byte> src, ref int ip, int x, int mask, ref int error)
    {
        int cnt = x & mask;
        if (cnt != 0) return cnt;
        while ((x = Get(src, ref ip, ref error)) == 0)
        {
            if (cnt >= int.MaxValue - 1000)
            {
                error |= LzoError;
                break;
            }
            cnt += 255;
        }
        return cnt + mask + x;
    }

    private static void Copy(ReadOnlySpan<byte> src, Span<byte> dst, ref int ip, ref int op, int cnt, ref int error)
    {
        if (cnt > src.Length - ip)
        {
            cnt = src.Length - ip;
            error |= LzoInputDepleted;
        }
        if (cnt > dst.Length - op)
        {
            cnt = dst.Length - op;
            error |= LzoOutputFull;
        }
        src.Slice(ip, cnt).CopyTo(dst[op..]);
        ip += cnt;
        op += cnt;
    }

    private static void CopyBack(Span<byte> dst, ref int op, int back, int cnt, ref int error)
    {
        if (op < back)
        {
            error |= LzoInvalidBackPtr;
            return;
        }
        if (cnt > dst.Length - op)
        {
            cnt = dst.Length - op;
            error |= LzoOutputFull;
        }
        if (back >= cnt) dst.Slice(op - back, cnt).CopyTo(dst[op..]);
        else for (int i = 0; i < cnt; i++) dst[op + i] = dst[op + i - back];
        op += cnt;
    }

    /// <summary>ff_sipr_subpk_size.</summary>
    internal static ReadOnlySpan<byte> SiprSubPacketSize => [29, 19, 37, 20];

    private static ReadOnlySpan<byte> SiprSwaps =>
    [
        0, 63, 1, 22, 2, 44, 3, 90, 5, 81, 7, 31, 8, 86, 9, 58, 10, 36, 12, 68, 13, 39, 14, 73, 15, 53, 16, 69, 17, 57, 19, 88, 20, 34, 21, 71, 24, 46,
        25, 94, 26, 54, 28, 75, 29, 50, 32, 70, 33, 92, 35, 74, 38, 85, 40, 56, 42, 87, 43, 65, 45, 59, 48, 79, 49, 93, 51, 89, 55, 95, 61, 76, 67, 83, 77, 80,
    ];

    /// <summary>ff_rm_reorder_sipr_data.</summary>
    internal static void ReorderSipr(Span<byte> buf, int subPacketH, int frameSize)
    {
        int bs = subPacketH * frameSize * 2 / 96; // nibbles per sub-packet
        for (int n = 0; n < 76; n += 2)
        {
            int i = bs * SiprSwaps[n], o = bs * SiprSwaps[n + 1];
            for (int j = 0; j < bs; j++, i++, o++)
            {
                int x = buf[i >> 1] >> 4 * (i & 1) & 15, y = buf[o >> 1] >> 4 * (o & 1) & 15;
                buf[o >> 1] = (byte)(x << 4 * (o & 1) | buf[o >> 1] & 15 << 4 * (~o & 1));
                buf[i >> 1] = (byte)(y << 4 * (i & 1) | buf[i >> 1] & 15 << 4 * (~i & 1));
            }
        }
    }
}
