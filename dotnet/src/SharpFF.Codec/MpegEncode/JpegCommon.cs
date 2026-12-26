// Port of libavcodec/mjpegenc_common.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.Mjpeg;
using SharpFF.Util;

namespace SharpFF.Codec.MpegEncode;

/// <summary>Huffman table of a JPEG encoder.</summary>
internal sealed class JpegEncTable
{
    /// <summary>Number of codes of length 1..16.</summary>
    public readonly byte[] Bits = new byte[16];
    public readonly byte[] Values = new byte[256];
    public int Count;
    /// <summary>[symbol] = code &lt;&lt; 8 | length.</summary>
    public readonly uint[] Codes = new uint[256];

    public JpegEncTable(ReadOnlySpan<byte> bits, ReadOnlySpan<byte> values)
    {
        bits.CopyTo(Bits);
        values.CopyTo(Values);
        Build();
    }

    /// <summary>ff_mjpeg_build_huffman_codes.</summary>
    public void Build()
    {
        int k = 0;
        uint code = 0;
        for (int len = 1; len <= 16; len++, code <<= 1)
            for (int i = Bits[len - 1]; i > 0; i--) Codes[Values[k++]] = code++ << 8 | (uint)len;
        Count = k;
    }

    public static JpegEncTable[] Defaults() =>
    [
        new(JpegTables.BitsDcLuma, JpegTables.ValDc), new(JpegTables.BitsDcChroma, JpegTables.ValDc),
        new(JpegTables.BitsAcLuma, JpegTables.ValAcLuma), new(JpegTables.BitsAcChroma, JpegTables.ValAcChroma),
    ];
}

/// <summary>What ff_mjpeg_encode_picture_header needs besides the codec parameters.</summary>
internal ref struct JpegHeader
{
    /// <summary>Luma DC, chroma DC, luma AC, chroma AC.</summary>
    public required JpegEncTable[] Tables;
    /// <summary>Quantiser matrices in zigzag order; empty for lossless JPEG.</summary>
    public ReadOnlySpan<byte> Luma, Chroma;
    public byte[]? Icc, GainMap, GainMapXmp;
    public bool Slices, ForceDuplicatedMatrix;
    public int Predictor;
}

internal static class JpegEnc
{
    private const int IccSideData = 15, IccChunk = 65535 - 16;

    /// <summary>ff_mjpeg_encode_check_pix_fmt.</summary>
    public static void CheckFormat(CodecParameters par, int strict)
    {
        if (strict > -1 && par.ColorRange != ColorRange.Jpeg && (par.PixelFormat is PixelFormat.Yuv420p or PixelFormat.Yuv422p or PixelFormat.Yuv444p || par.ColorRange == ColorRange.Mpeg))
            throw SharpFFException.InvalidArgument("Non full-range YUV is non-standard, set strict_std_compliance to at most unofficial to use it.");
    }

    public static byte[]? Icc(List<SideData>? side) => side?.Find(static s => s.Type == IccSideData)?.Data is { Length: > 0 } d
        ? d.Length <= 255 * IccChunk ? d : throw SharpFFException.InvalidData($"Cannot store {d.Length} byte ICC profile: too large for JPEG") : null;

    /// <summary>ff_mjpeg_init_hvsample.</summary>
    public static (int[] H, int[] V) Sampling(CodecParameters par)
    {
        if (par.CodecId == CodecId.Ljpeg && par.PixelFormat is PixelFormat.Bgr0 or PixelFormat.Bgra or PixelFormat.Bgr24) return ([1, 1, 1, 1], [1, 1, 1, 1]);
        var d = PixelFormats.Get(par.PixelFormat);
        int h = d.Log2ChromaW, v = d.Log2ChromaH;
        (int[] H, int[] V) r = h == 0 ? ([1, 1, 1, 1], [2, 2, 2, 2]) : ([2, 2 >> h, 2 >> h, 1], [2, 2 >> v, 2 >> v, 1]);
        if (par.CodecId == CodecId.Mjpeg && r.V[1] == 2) r.V = [1, 1, 1, 1];
        return r;
    }

    private static void Marker(ref PutBits pb, int code) => pb.Put(16, 0xFF00 | code);

    private static void Put(ref PutBits pb, ReadOnlySpan<byte> s)
    {
        foreach (byte b in s) pb.Put(8, b);
    }

    /// <summary>ff_mjpeg_encode_picture_header; the buffer needs 2048 bytes and the size of the ICC profile (plus 18 for each 64 KiB).</summary>
    public static void PictureHeader(ref PutBits pb, CodecParameters par, in JpegHeader j)
    {
        bool lossless = par.CodecId == CodecId.Ljpeg, rct = par.PixelFormat is PixelFormat.Bgr0 or PixelFormat.Bgra or PixelFormat.Bgr24;
        Marker(ref pb, 0xD8);
        if (par.CodecId == CodecId.Amv) return;
        Comments(ref pb, par, j);
        var (h, v) = Sampling(par);
        int components = par.PixelFormat == PixelFormat.Bgra ? 4 : 3, differ = !lossless && !j.Luma.SequenceEqual(j.Chroma) ? 1 : 0;
        if (!lossless)
        {
            int n = j.ForceDuplicatedMatrix ? 2 : 1 + differ;
            Marker(ref pb, 0xDB);
            pb.Put(16, 2 + n * 65);
            pb.Put(8, 0);
            Put(ref pb, j.Luma);
            if (n > 1)
            {
                pb.Put(8, 1);
                Put(ref pb, j.Chroma);
            }
        }
        if (j.Slices)
        {
            Marker(ref pb, 0xDD);
            pb.Put(16, 4);
            pb.Put(16, ((par.Width - 1) / (8 * h[0]) + 1) * (2 / v[0]));
        }
        Marker(ref pb, 0xC4);
        int size = 2;
        foreach (var t in j.Tables) size += 17 + t.Count;
        pb.Put(16, size);
        for (int i = 0; i < 4; i++)
        {
            pb.Put(8, (i & 2) << 3 | i & 1);
            Put(ref pb, j.Tables[i].Bits);
            Put(ref pb, j.Tables[i].Values.AsSpan(0, j.Tables[i].Count));
        }
        Marker(ref pb, lossless ? 0xC3 : 0xC0);
        pb.Put(16, 8 + 3 * components);
        pb.Put(8, lossless && rct ? 9 : 8);
        pb.Put(16, par.Height);
        pb.Put(16, par.Width);
        pb.Put(8, components);
        for (int i = 0; i < components; i++)
        {
            pb.Put(8, i + 1);
            pb.Put(8, h[i] << 4 | v[i]);
            pb.Put(8, i is 1 or 2 ? differ : 0);
        }
        Marker(ref pb, 0xDA);
        pb.Put(16, 6 + 2 * components);
        pb.Put(8, components);
        for (int i = 0; i < components; i++)
        {
            pb.Put(8, i + 1);
            pb.Put(8, i is 1 or 2 ? lossless ? 0x10 : 0x11 : 0);
        }
        pb.Put(8, j.Predictor);
        pb.Put(8, lossless ? 0 : 63);
        pb.Put(8, 0);
    }

    /// <summary>jpeg_put_comments. The version of the library is never written, as with -bitexact.</summary>
    private static void Comments(ref PutBits pb, CodecParameters par, in JpegHeader j)
    {
        var icc = j.Icc;
        var sar = par.SampleAspectRatio;
        if (sar.Num > 0 && sar.Den > 0)
        {
            if (sar.Num > 65535 || sar.Den > 65535) Rational.Reduce(out sar, sar.Num, sar.Den, 65535);
            Marker(ref pb, 0xE0);
            Put(ref pb, [0, 16, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 2, 0]);
            pb.Put(16, sar.Num);
            pb.Put(16, sar.Den);
            pb.Put(16, 0);
        }
        if (icc != null)
            for (int i = 0, n = (icc.Length + IccChunk - 1) / IccChunk; i < n; i++)
            {
                var part = icc.AsSpan(i * IccChunk, Math.Min(IccChunk, icc.Length - i * IccChunk));
                Marker(ref pb, 0xE2);
                pb.Put(16, part.Length + 16);
                Put(ref pb, "ICC_PROFILE\0"u8);
                pb.Put(8, i + 1);
                pb.Put(8, n);
                Put(ref pb, part);
            }
        if (j.GainMapXmp is { } xmp)
        {
            Marker(ref pb, 0xE1);
            pb.Put(16, 2 + 29 + xmp.Length);
            Put(ref pb, "http://ns.adobe.com/xap/1.0/\0"u8);
            Put(ref pb, xmp);
        }
        if (j.GainMap is { } gain)
        {
            Marker(ref pb, 0xE2);
            pb.Put(16, 2 + GainMapParams.Identifier.Length + gain.Length);
            Put(ref pb, GainMapParams.Identifier);
            Put(ref pb, gain);
        }
        if (par.PixelFormat is PixelFormat.Yuv420p or PixelFormat.Yuv422p or PixelFormat.Yuv444p && par.ColorRange != ColorRange.Jpeg || par.ColorRange == ColorRange.Mpeg)
        {
            Marker(ref pb, 0xFE);
            pb.Put(16, 12);
            Put(ref pb, "CS=ITU601\0"u8);
        }
    }

    public static int EscapeCount(ref PutBits pb, int start)
    {
        int pad = -pb.Count & 7;
        pb.Put(pad, (1 << pad) - 1);
        pb.Flush();
        return pb.Buf.AsSpan(pb.Start + start, pb.Pos - pb.Start - start).Count((byte)0xFF);
    }

    /// <summary>The second half of ff_mjpeg_escape_FF: inserts a zero after each of the count bytes 0xFF; the buffer must have space for them.</summary>
    public static void Escape(ref PutBits pb, int start, int count)
    {
        var b = pb.Buf.AsSpan();
        int end = pb.Pos, from = pb.Start + start;
        pb.Pos += count;
        for (; count > 0; count--)
        {
            int i = from + b[from..end].LastIndexOf((byte)0xFF);
            b[(i + 1)..end].CopyTo(b[(i + 1 + count)..]);
            b[i + count] = 0;
            b[i + count - 1] = 0xFF;
            end = i;
        }
    }

    /// <summary>ff_mjpeg_encode_dc.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void EncodeDc(ref PutBits pb, int val, ReadOnlySpan<uint> codes)
    {
        int size = 32 - BitOperations.LeadingZeroCount((uint)Math.Abs(val));
        uint c = codes[size];
        pb.Put((int)(c & 0xFF) + size, (c >> 8) << size | (uint)(val + (val >> 31) & (1 << size) - 1));
    }
}
