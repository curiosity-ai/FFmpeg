// Port of the choice of the IDCT in libavcodec/idctdsp.c (LGPL-2.1-or-later).
using System.Globalization;
using SharpFF.Codec.Mpeg4;
using SharpFF.Codec.MpegEncode;
using SharpFF.Util;

namespace SharpFF.Codec.Dsp;

/// <summary>The decoder option <c>-idct</c>: everything but the default, which the decoders call directly.</summary>
internal static class DecoderIdct
{
    public static IdctKind Select(CodecOptions options)
    {
        if (!options.TryGetValue("idct", out string? s)) return IdctKind.Simple;
        int v = s switch
        {
            "auto" => 0, "int" => 1, "simple" => 2, "simplemmx" => 3, "arm" => 7, "altivec" => 8, "simplearm" => 10, "xvid" or "xvidmmx" => 14,
            "simplearmv5te" => 16, "simplearmv6" => 17, "faani" => 20, "simpleneon" => 22, "simpleauto" => 128,
            _ => int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n) && n >= 0 ? n
                : throw SharpFFException.InvalidArgument($"idct '{s}'"),
        };
        return v switch { 1 => IdctKind.Int, 14 => IdctKind.Xvid, 20 => IdctKind.Faan, _ => IdctKind.Simple };
    }

    /// <summary>ff_init_scantable_permutation: position in the layout of the IDCT of coefficient i in raster order.</summary>
    public static byte Permute(IdctKind kind, int i) => kind switch
    {
        IdctKind.Simple => (byte)(i >> 3 | (i & 7) << 3),
        IdctKind.Int => (byte)(i & 0x38 | (i & 6) >> 1 | (i & 1) << 2),
        IdctKind.Xvid => XvidIdct.Permutation[i],
        _ => (byte)i,
    };

    public static void PermuteScan(IdctKind kind, ReadOnlySpan<byte> src, Span<byte> dst)
    {
        for (int i = 0; i < 64; i++) dst[i] = Permute(kind, src[i]);
    }

    public static void Put(IdctKind kind, Span<short> block, Span<byte> dst, int stride)
    {
        switch (kind)
        {
            case IdctKind.Int: JRevDct.Put(block, dst, stride); break;
            case IdctKind.Xvid: XvidIdct.Put(block, dst, stride); break;
            case IdctKind.Faan: FaanIdct.Put(block, dst, stride); break;
            default: SimpleIdct.PutTransposed(block, dst, stride); break;
        }
    }

    public static void Transform(IdctKind kind, Span<short> block)
    {
        switch (kind)
        {
            case IdctKind.Int: JRevDct.Transform(block); break;
            case IdctKind.Xvid: XvidIdct.Transform(block); break;
            case IdctKind.Faan: FaanIdct.Transform(block); break;
            default: SimpleIdct.Transform(block, transposed: true); break;
        }
    }

    public static void Add(IdctKind kind, Span<short> block, Span<byte> dst, int stride)
    {
        switch (kind)
        {
            case IdctKind.Int: JRevDct.Add(block, dst, stride); break;
            case IdctKind.Xvid: XvidIdct.Add(block, dst, stride); break;
            case IdctKind.Faan: FaanIdct.Add(block, dst, stride); break;
            default: SimpleIdct.AddTransposed(block, dst, stride); break;
        }
    }
}
