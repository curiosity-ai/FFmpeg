// Port of libavcodec/pngdsp.c, png.c and the row filters of pngdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.Images;

internal static class PngDsp
{
    public const int Passes = 7;
    public const ulong Signature = 0x89504e470d0a1a0a, MngSignature = 0x8a4d4e470d0a1a0a;
    public static ReadOnlySpan<byte> PassYMask => [0x80, 0x80, 0x08, 0x88, 0x22, 0xaa, 0x55];
    public static ReadOnlySpan<byte> PassMask => [0x01, 0x01, 0x11, 0x11, 0x55, 0x55, 0xff];
    public static ReadOnlySpan<byte> PassDspYMask => [0xff, 0xff, 0x0f, 0xff, 0x33, 0xff, 0x55];
    public static ReadOnlySpan<byte> PassDspMask => [0xff, 0x0f, 0xff, 0x33, 0xff, 0x55, 0xff];
    private static ReadOnlySpan<byte> PassXMin => [0, 4, 0, 2, 0, 1, 0];
    private static ReadOnlySpan<byte> PassXShift => [3, 3, 2, 2, 1, 1, 0];

    public static int Channels(int colorType)
    {
        int c = (colorType & 3) == 2 ? 3 : 1;
        return (colorType & 4) != 0 ? c + 1 : c;
    }

    public static int PassRowSize(int pass, int bitsPerPixel, int width)
    {
        int xmin = PassXMin[pass];
        if (width <= xmin) return 0;
        int shift = PassXShift[pass];
        int w = (width - xmin + (1 << shift) - 1) >> shift;
        return (int)(((long)w * bitsPerPixel + 7) >> 3);
    }

    public static void AddBytes(Span<byte> dst, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int n = dst.Length, i = 0;
        a = a[..n];
        b = b[..n];
        for (; i <= n - 32; i += 32) (Vector256.Create(a.Slice(i, 32)) + Vector256.Create(b.Slice(i, 32))).CopyTo(dst.Slice(i, 32));
        for (; i < n; i++) dst[i] = (byte)(a[i] + b[i]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Add(uint a, uint b) => ((a & 0x7f7f7f7f) + (b & 0x7f7f7f7f)) ^ ((a ^ b) & 0x80808080);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Add(ulong a, ulong b) => ((a & 0x7f7f7f7f7f7f7f7f) + (b & 0x7f7f7f7f7f7f7f7f)) ^ ((a ^ b) & 0x8080808080808080);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Avg(uint a, uint b) => (a & b) + (((a ^ b) >> 1) & 0x7f7f7f7f);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Avg(ulong a, ulong b) => (a & b) + (((a ^ b) >> 1) & 0x7f7f7f7f7f7f7f7f);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint R4(ReadOnlySpan<byte> s, int i) => BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(i, 4));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong R8(ReadOnlySpan<byte> s, int i) => BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(i, 8));

    /// <summary>ff_png_filter_row; the row size is dst.Length.</summary>
    public static void FilterRow(Span<byte> dst, int type, ReadOnlySpan<byte> src, ReadOnlySpan<byte> last, int bpp)
    {
        int size = dst.Length;
        src = src[..size];
        int head = Math.Min(bpp, size);
        switch (type)
        {
            case 0: src.CopyTo(dst); break;
            case 1:
                src[..head].CopyTo(dst);
                Sub(dst, src, bpp);
                break;
            case 2: AddBytes(dst, src, last); break;
            case 3:
                last = last[..size];
                for (int i = 0; i < head; i++) dst[i] = (byte)((last[i] >> 1) + src[i]);
                Average(dst, src, last, bpp);
                break;
            case 4:
                last = last[..size];
                for (int i = 0; i < head; i++) dst[i] = (byte)(last[i] + src[i]);
                Paeth(dst, src, last, bpp);
                break;
        }
    }

    private static void Sub(Span<byte> dst, ReadOnlySpan<byte> src, int bpp)
    {
        int i = bpp, n = dst.Length;
        if (n <= i) return;
        if (bpp is 3 or 4 && n >= 8)
        {
            uint p = R4(dst, 0);
            for (; i <= n - 4; i += bpp)
            {
                p = Add(p, R4(src, i));
                BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(i, 4), p);
            }
        }
        else if (bpp is 6 or 8 && n >= 16)
        {
            ulong p = R8(dst, 0);
            for (; i <= n - 8; i += bpp)
            {
                p = Add(p, R8(src, i));
                BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(i, 8), p);
            }
        }
        for (; i < n; i++) dst[i] = (byte)(dst[i - bpp] + src[i]);
    }

    private static void Average(Span<byte> dst, ReadOnlySpan<byte> src, ReadOnlySpan<byte> last, int bpp)
    {
        int i = bpp, n = dst.Length;
        if (n <= i) return;
        if (bpp is 3 or 4 && n >= 8)
        {
            uint p = R4(dst, 0);
            for (; i <= n - 4; i += bpp)
            {
                p = Add(Avg(p, R4(last, i)), R4(src, i));
                BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(i, 4), p);
            }
        }
        else if (bpp is 6 or 8 && n >= 16)
        {
            ulong p = R8(dst, 0);
            for (; i <= n - 8; i += bpp)
            {
                p = Add(Avg(p, R8(last, i)), R8(src, i));
                BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(i, 8), p);
            }
        }
        for (; i < n; i++) dst[i] = (byte)(((dst[i - bpp] + last[i]) >> 1) + src[i]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Predict(Vector128<short> a, Vector128<short> b, Vector128<short> c)
    {
        var pa = b - c;
        var pb = a - c;
        var pc = Vector128.Abs(pa + pb);
        pa = Vector128.Abs(pa);
        pb = Vector128.Abs(pb);
        var min = Vector128.Min(pa, Vector128.Min(pb, pc));
        return Vector128.ConditionalSelect(Vector128.Equals(min, pa), a, Vector128.ConditionalSelect(Vector128.Equals(min, pb), b, c));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Widen(uint v) => Vector128.WidenLower(Vector128.CreateScalar(v).AsByte()).AsInt16();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Widen(ulong v) => Vector128.WidenLower(Vector128.CreateScalar(v).AsByte()).AsInt16();

    private static void Paeth(Span<byte> dst, ReadOnlySpan<byte> src, ReadOnlySpan<byte> last, int bpp)
    {
        int i = bpp, n = dst.Length;
        if (n <= i) return;
        var mask = Vector128.Create((short)255);
        // The upper-left pixel must be read before the output overlaps it (3 and 6 byte pixels write one lane too many).
        if (bpp is 3 or 4 && n >= 8)
        {
            var a = Widen(R4(dst, 0));
            var c = Widen(R4(last, 0));
            for (; i <= n - 4; i += bpp)
            {
                var b = Widen(R4(last, i));
                a = (Predict(a, b, c) + Widen(R4(src, i))) & mask;
                c = b;
                BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(i, 4), Vector128.Narrow(a.AsUInt16(), a.AsUInt16()).AsUInt32().ToScalar());
            }
        }
        else if (bpp is 6 or 8 && n >= 16)
        {
            var a = Widen(R8(dst, 0));
            var c = Widen(R8(last, 0));
            for (; i <= n - 8; i += bpp)
            {
                var b = Widen(R8(last, i));
                a = (Predict(a, b, c) + Widen(R8(src, i))) & mask;
                c = b;
                BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(i, 8), Vector128.Narrow(a.AsUInt16(), a.AsUInt16()).AsUInt64().ToScalar());
            }
        }
        for (; i < n; i++)
        {
            int a = dst[i - bpp], b = last[i], c = last[i - bpp];
            int p = b - c, pc = a - c;
            int pa = Math.Abs(p), pb = Math.Abs(pc);
            pc = Math.Abs(p + pc);
            p = pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
            dst[i] = (byte)(p + src[i]);
        }
    }
}
