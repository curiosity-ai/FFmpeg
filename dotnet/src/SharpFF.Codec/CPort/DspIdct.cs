// Port of libavcodec/simple_idct.c and the pixel stores of idctdsp.c (LGPL-2.1-or-later).
// Hand-written replacements of translated functions: vector versions, bit-exact with the ones C uses on x86-64.
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.CPort;

internal partial class Dsp
{
    [System.Runtime.CompilerServices.InlineArray(64)]
    private struct Block64 { private short _e; }

    private static void LoadBlock(PS16 b, ref Block64 t)
    {
        Span<short> d = t;
        for (int i = 0; i < 64; i += 16) Vector256.Create(new ReadOnlySpan<byte>(b.A, b.O + i * 2, 32)).AsInt16().CopyTo(d[i..]);
    }

    public void ff_simple_idct_put_int16_8bit(PU8 dest, long line_size, PS16 block)
    {
        Block64 t = default;
        LoadBlock(block, ref t);
        if (line_size >= 0) { SimpleIdct.Put(t, dest.A.AsSpan(dest.O), (int)line_size); return; }
        Span<byte> p = stackalloc byte[64];
        SimpleIdct.Put(t, p, 8);
        for (int y = 0; y < 8; y++) p.Slice(y * 8, 8).CopyTo(dest.A.AsSpan(dest.O + y * (int)line_size, 8));
    }

    public void ff_simple_idct_add_int16_8bit(PU8 dest, long line_size, PS16 block)
    {
        Block64 t = default;
        LoadBlock(block, ref t);
        if (line_size >= 0) { SimpleIdct.Add(t, dest.A.AsSpan(dest.O), (int)line_size); return; }
        Span<byte> p = stackalloc byte[64];
        for (int y = 0; y < 8; y++) dest.A.AsSpan(dest.O + y * (int)line_size, 8).CopyTo(p[(y * 8)..]);
        SimpleIdct.Add(t, p, 8);
        for (int y = 0; y < 8; y++) p.Slice(y * 8, 8).CopyTo(dest.A.AsSpan(dest.O + y * (int)line_size, 8));
    }

    public void ff_simple_idct_int16_8bit(PS16 block)
    {
        Block64 t = default;
        LoadBlock(block, ref t);
        SimpleIdct.Transform(t);
        ReadOnlySpan<short> s = t;
        for (int i = 0; i < 64; i += 16) Vector256.Create(s.Slice(i, 16)).AsByte().CopyTo(new Span<byte>(block.A, block.O + i * 2, 32));
    }

    public void put_signed_pixels_clamped_c(PS16 block, PU8 pixels, long line_size)
    {
        for (int y = 0; y < 8; y++)
        {
            var v = Vector128.Create(new ReadOnlySpan<byte>(block.A, block.O + y * 16, 16)).AsInt16();
            var n = Vector128.NarrowWithSaturation(v, v).AsByte() ^ Vector128.Create((byte)128);
            BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(pixels.A, pixels.O + y * (int)line_size, 8), n.AsUInt64().ToScalar());
        }
    }
}
