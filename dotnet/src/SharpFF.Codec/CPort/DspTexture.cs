// Port of libavcodec/texturedsp.c (LGPL-2.1-or-later).
// Hand-written replacements of the translated DXT block decoders: palette lookups are byte shuffles.
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Codec.CPort;

internal partial class Dsp
{
    /// <summary>For each byte of four 2-bit indices the shuffle that builds four 32-bit pixels.</summary>
    private static readonly Vector128<byte>[] s_pick = MakePick();

    private static Vector128<byte>[] MakePick()
    {
        var t = new Vector128<byte>[256];
        for (int i = 0; i < 256; i++)
            for (int x = 0; x < 16; x++) t[i] = t[i].WithElement(x, (byte)((i >> x / 4 * 2 & 3) * 4 + x % 4));
        return t;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Pick(Vector128<byte> v, Vector128<byte> i) => Ssse3.IsSupported ? Ssse3.Shuffle(v, i) : Vector128.Shuffle(v, i);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Rgb(int c)
    {   // (x * 255 + 16) scaled as (t / 32 + t) / 32; the 6-bit channel with 64
        int r = (c >> 11) * 255 + 16, g = (c >> 5 & 63) * 255 + 32, b = (c & 31) * 255 + 16;
        return Vector128.Create(((r >> 5) + r) >> 5, ((g >> 6) + g) >> 6, ((b >> 5) + b) >> 5, 0);
    }

    /// <summary>extract_color: four RGBA pixels. Division by 3 of values up to 765 is exact with the multiplier.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Colors(int c0, int c1, bool dxtn, uint alpha)
    {
        var (a, b) = (Rgb(c0), Rgb(c1));
        Vector128<int> c, d;
        if (dxtn || c0 > c1)
        {
            var third = Vector128.Create(21846);
            (c, d) = ((a + a + b) * third >> 16, (b + b + a) * third >> 16);
        }
        else (c, d) = ((a + b) >> 1, Vector128<int>.Zero);
        var v = Vector128.Narrow(Vector128.Narrow(a, b), Vector128.Narrow(c, d)).AsByte();
        if (dxtn) return v;
        return v | (c0 > c1 ? Vector128.Create(0xFF000000u) : Vector128.Create(0xFF000000u, 0xFF000000u, 0xFF000000u, alpha << 24)).AsByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Row(PU8 dst, int offset, Vector128<byte> v) => v.CopyTo(new Span<byte>(dst.A, dst.O + offset, 16));

    public void dxt1_block_internal(PU8 dst, long stride, PU8 block, byte alpha)
    {
        ulong v = BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(block.A, block.O, 8));
        var colors = Colors((ushort)v, (ushort)(v >> 16), false, alpha);
        var pick = s_pick;
        int s = (int)stride;
        Row(dst, 0, Pick(colors, pick[(byte)(v >> 32)]));
        Row(dst, s, Pick(colors, pick[(byte)(v >> 40)]));
        Row(dst, s * 2, Pick(colors, pick[(byte)(v >> 48)]));
        Row(dst, s * 3, Pick(colors, pick[(byte)(v >> 56)]));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AlphaRows(PU8 dst, int s, ulong v, Vector128<byte> alpha)
    {
        var colors = Colors((ushort)v, (ushort)(v >> 16), true, 0);
        var pick = s_pick;
        var a = alpha.AsUInt32();
        for (int y = 0; y < 4; y++)
        {   // the four alpha bytes of the row go to the top of the pixels
            var top = Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(a.GetElement(y)).AsByte())) << 24;
            Row(dst, s * y, Pick(colors, pick[(byte)(v >> 32 + y * 8)]) | top.AsByte());
        }
    }

    public void dxt3_block_internal(PU8 dst, long stride, PU8 block)
    {
        var src = new ReadOnlySpan<byte>(block.A, block.O, 16);
        ulong a = BinaryPrimitives.ReadUInt64LittleEndian(src);
        var lo = Vector128.CreateScalar(a & 0x0F0F0F0F0F0F0F0F).AsByte();
        var hi = Vector128.CreateScalar(a >> 4 & 0x0F0F0F0F0F0F0F0F).AsByte();
        var w = Vector128.WidenLower(lo) | Vector128.WidenLower(hi) << 8;
        var n = w.AsByte();
        AlphaRows(dst, (int)stride, BinaryPrimitives.ReadUInt64LittleEndian(src[8..]), n | (n.AsUInt16() << 4).AsByte());
    }

    public void dxt5_block_internal(PU8 dst, long stride, PU8 block)
    {
        var src = new ReadOnlySpan<byte>(block.A, block.O, 16);
        ulong a = BinaryPrimitives.ReadUInt64LittleEndian(src);
        int a0 = (byte)a, a1 = (byte)(a >> 8);
        ulong t = a & 0xFFFF; // the eight alpha values
        if (a0 > a1) for (int i = 2; i < 8; i++) t |= (ulong)(((8 - i) * a0 + (i - 1) * a1) / 7) << i * 8;
        else
        {
            for (int i = 2; i < 6; i++) t |= (ulong)(((6 - i) * a0 + (i - 1) * a1) / 5) << i * 8;
            t |= 0xFFul << 56;
        }
        a >>= 16;
        AlphaRows(dst, (int)stride, BinaryPrimitives.ReadUInt64LittleEndian(src[8..]), Pick(Vector128.CreateScalar(t).AsByte(), Vector128.Create(Spread(a), Spread(a >> 24)).AsByte()));
    }

    /// <summary>Eight 3-bit indices as bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Spread(ulong v)
    {
        if (Bmi2.X64.IsSupported) return Bmi2.X64.ParallelBitDeposit(v, 0x0707070707070707);
        ulong r = 0;
        for (int i = 0; i < 8; i++) r |= (v >> i * 3 & 7) << i * 8;
        return r;
    }
}
