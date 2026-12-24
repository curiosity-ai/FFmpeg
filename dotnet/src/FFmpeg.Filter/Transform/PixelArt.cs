// Port of libavfilter/vf_hqx.c, vf_xbr.c (LGPL-2.1-or-later) and vf_super2xsai.c (GPL-2.0-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Util;

namespace FFmpeg.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterTransformFinal()
    {
        Add("hqx", static () => new HqxFilter());
        Add("xbr", static () => new XbrFilter());
        Add("super2xsai", static () => new Super2xSaiFilter());
        RegisterTransformCodec();
    }

    static partial void RegisterTransformCodec();
}

/// <summary>The rows around the current one as 32-bit pixels and as YUV differences, with replicated borders.</summary>
internal sealed class PixelWindow(int width, int radius)
{
    public readonly int Stride = width + 2 * radius;
    public readonly uint[] Rgb = new uint[(2 * radius + 1) * (width + 2 * radius)], Yuv = new uint[(2 * radius + 1) * (width + 2 * radius)];

    /// <summary>Moves on to row y; rows have to be visited in order.</summary>
    public void Load(Frame f, int y)
    {
        int first = 0;
        if (y > 0)
        {
            first = 2 * radius;
            Rgb.AsSpan(Stride).CopyTo(Rgb);
            Yuv.AsSpan(Stride).CopyTo(Yuv);
        }
        for (int k = first; k <= 2 * radius; k++)
        {
            ReadOnlySpan<byte> s = f.Row(0, Math.Clamp(y + k - radius, 0, f.Height - 1), 4 * width);
            Span<uint> c = Rgb.AsSpan(k * Stride, Stride), u = Yuv.AsSpan(k * Stride, Stride);
            Span<uint> d = c.Slice(radius, width), e = u.Slice(radius, width);
            uint last = 0, lastYuv = ToYuv(0);
            for (int x = 0; x < d.Length; x++)
            {
                uint p = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(4 * x, 4));
                if (p != last) (last, lastYuv) = (p, ToYuv(p));
                d[x] = p;
                e[x] = lastYuv;
            }
            c[..radius].Fill(d[0]);
            u[..radius].Fill(e[0]);
            c[^radius..].Fill(d[^1]);
            u[^radius..].Fill(e[^1]);
        }
    }

    /// <summary>What init() stores in the table rgbtoyuv.</summary>
    private static uint ToYuv(uint c)
    {
        int b = (int)(c & 255), g = (int)(c >> 8 & 255), r = (int)(c >> 16 & 255), bg = b - g, rg = r - g, start = Math.Max(Math.Max(-bg, -rg), 0);
        uint u = (uint)((-169 * rg + 500 * bg) / 1000) + 128, v = (uint)((500 * rg - 81 * bg) / 1000) + 128, y = (uint)((299 * rg + 1000 * start + 114 * bg) / 1000 + g - start);
        return (y << 16) + (u << 8) + v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Abs(uint a, uint b, int shift) => Math.Abs((int)(a >> shift & 255) - (int)(b >> shift & 255));

    /// <summary>Writes n*n blocks of 32-bit pixels, one array per output row.</summary>
    public static void Store(ReadOnlySpan<uint> s, Span<byte> d)
    {
        int x = 0;
        for (; x <= s.Length - 8; x += 8) Vector256.Create(s.Slice(x, 8)).AsByte().CopyTo(d[(4 * x)..]);
        for (; x < s.Length; x++) BinaryPrimitives.WriteUInt32LittleEndian(d[(4 * x)..], s[x]);
    }
}

public sealed class HqxFilter : VideoFilter
{
    private readonly record struct Differs(bool D15, bool D73, bool D31);

    /// <summary>Weights of three neighbours and the center (sum 16) for every output pixel.</summary>
    private sealed class Rules(int n)
    {
        /// <summary>Index: (pattern | difference bits (1-5, 5-7, 7-3, 3-1) shifted by 8) * n * n + output pixel.</summary>
        public readonly uint[] Weights = new uint[4096 * n * n];
    }

    private const int W0 = 0, W1 = 8, W3 = 16, W4 = 24;
    private static readonly Rules?[] s_rules = new Rules?[5];
    private int _n;
    private PixelWindow _window = null!;
    private uint[] _out = [];
    private int[] _keys = [];

    private static uint Mix(int a, int wa, int b, int wb, int s) => (uint)(wa << 4 - s) << a | (uint)(wb << 4 - s) << b;
    private static uint Mix(int a, int wa, int s) => (uint)(wa << 4 - s) << a;
    private static uint Mix(int a, int wa, int b, int wb, int c, int wc, int s) => Mix(a, wa, b, wb, s) | (uint)(wc << 4 - s) << c;

    private static uint Two(in Differs c, int k)
    {
        if (((k & 0xbf) == 0x37 || (k & 0xdb) == 0x13) && c.D15)
            return Mix(W4, 3, W3, 1, 2);
        if (((k & 0xdb) == 0x49 || (k & 0xef) == 0x6d) && c.D73)
            return Mix(W4, 3, W1, 1, 2);
        if (((k & 0x0b) == 0x0b || (k & 0xfe) == 0x4a || (k & 0xfe) == 0x1a) && c.D31)
            return Mix(W4, 1, 0);
        if (((k & 0x6f) == 0x2a || (k & 0x5b) == 0x0a || (k & 0xbf) == 0x3a || (k & 0xdf) == 0x5a || (k & 0x9f) == 0x8a || (k & 0xcf) == 0x8a || (k & 0xef) == 0x4e || (k & 0x3f) == 0x0e || (k & 0xfb) == 0x5a || (k & 0xbb) == 0x8a || (k & 0x7f) == 0x5a || (k & 0xaf) == 0x8a || (k & 0xeb) == 0x8a) && c.D31)
            return Mix(W4, 3, W0, 1, 2);
        if ((k & 0x0b) == 0x08)
            return Mix(W4, 2, W0, 1, W1, 1, 2);
        if ((k & 0x0b) == 0x02)
            return Mix(W4, 2, W0, 1, W3, 1, 2);
        if ((k & 0x2f) == 0x2f)
            return Mix(W4, 14, W3, 1, W1, 1, 4);
        if ((k & 0xbf) == 0x37 || (k & 0xdb) == 0x13)
            return Mix(W4, 5, W1, 2, W3, 1, 3);
        if ((k & 0xdb) == 0x49 || (k & 0xef) == 0x6d)
            return Mix(W4, 5, W3, 2, W1, 1, 3);
        if ((k & 0x1b) == 0x03 || (k & 0x4f) == 0x43 || (k & 0x8b) == 0x83 || (k & 0x6b) == 0x43)
            return Mix(W4, 3, W3, 1, 2);
        if ((k & 0x4b) == 0x09 || (k & 0x8b) == 0x89 || (k & 0x1f) == 0x19 || (k & 0x3b) == 0x19)
            return Mix(W4, 3, W1, 1, 2);
        if ((k & 0x7e) == 0x2a || (k & 0xef) == 0xab || (k & 0xbf) == 0x8f || (k & 0x7e) == 0x0e)
            return Mix(W4, 2, W3, 3, W1, 3, 3);
        if ((k & 0xfb) == 0x6a || (k & 0x6f) == 0x6e || (k & 0x3f) == 0x3e || (k & 0xfb) == 0xfa || (k & 0xdf) == 0xde || (k & 0xdf) == 0x1e)
            return Mix(W4, 3, W0, 1, 2);
        if ((k & 0x0a) == 0x00 || (k & 0x4f) == 0x4b || (k & 0x9f) == 0x1b || (k & 0x2f) == 0x0b || (k & 0xbe) == 0x0a || (k & 0xee) == 0x0a || (k & 0x7e) == 0x0a || (k & 0xeb) == 0x4b || (k & 0x3b) == 0x1b)
            return Mix(W4, 2, W3, 1, W1, 1, 2);
        return Mix(W4, 6, W3, 1, W1, 1, 3);
    }

    private static void Three(in Differs c, int k, out uint d00, out uint d01)
    {
        if (((k & 0xdb) == 0x49 || (k & 0xef) == 0x6d) && c.D73)
            d00 = Mix(W4, 3, W1, 1, 2);
        else if (((k & 0xbf) == 0x37 || (k & 0xdb) == 0x13) && c.D15)
            d00 = Mix(W4, 3, W3, 1, 2);
        else if (((k & 0x0b) == 0x0b || (k & 0xfe) == 0x4a || (k & 0xfe) == 0x1a) && c.D31)
            d00 = Mix(W4, 1, 0);
        else if (((k & 0x6f) == 0x2a || (k & 0x5b) == 0x0a || (k & 0xbf) == 0x3a || (k & 0xdf) == 0x5a || (k & 0x9f) == 0x8a || (k & 0xcf) == 0x8a || (k & 0xef) == 0x4e || (k & 0x3f) == 0x0e || (k & 0xfb) == 0x5a || (k & 0xbb) == 0x8a || (k & 0x7f) == 0x5a || (k & 0xaf) == 0x8a || (k & 0xeb) == 0x8a) && c.D31)
            d00 = Mix(W4, 3, W0, 1, 2);
        else if ((k & 0x4b) == 0x09 || (k & 0x8b) == 0x89 || (k & 0x1f) == 0x19 || (k & 0x3b) == 0x19)
            d00 = Mix(W4, 3, W1, 1, 2);
        else if ((k & 0x1b) == 0x03 || (k & 0x4f) == 0x43 || (k & 0x8b) == 0x83 || (k & 0x6b) == 0x43)
            d00 = Mix(W4, 3, W3, 1, 2);
        else if ((k & 0x7e) == 0x2a || (k & 0xef) == 0xab || (k & 0xbf) == 0x8f || (k & 0x7e) == 0x0e)
            d00 = Mix(W3, 1, W1, 1, 1);
        else if ((k & 0x4f) == 0x4b || (k & 0x9f) == 0x1b || (k & 0x2f) == 0x0b || (k & 0xbe) == 0x0a || (k & 0xee) == 0x0a || (k & 0x7e) == 0x0a || (k & 0xeb) == 0x4b || (k & 0x3b) == 0x1b)
            d00 = Mix(W4, 2, W3, 7, W1, 7, 4);
        else if ((k & 0x0b) == 0x08 || (k & 0xf9) == 0x68 || (k & 0xf3) == 0x62 || (k & 0x6d) == 0x6c || (k & 0x67) == 0x66 || (k & 0x3d) == 0x3c || (k & 0x37) == 0x36 || (k & 0xf9) == 0xf8 || (k & 0xdd) == 0xdc || (k & 0xf3) == 0xf2 || (k & 0xd7) == 0xd6 || (k & 0xdd) == 0x1c || (k & 0xd7) == 0x16 || (k & 0x0b) == 0x02)
            d00 = Mix(W4, 3, W0, 1, 2);
        else
            d00 = Mix(W4, 2, W3, 1, W1, 1, 2);
        if (((k & 0xfe) == 0xde || (k & 0x9e) == 0x16 || (k & 0xda) == 0x12 || (k & 0x17) == 0x16 || (k & 0x5b) == 0x12 || (k & 0xbb) == 0x12) && c.D15)
            d01 = Mix(W4, 1, 0);
        else if (((k & 0x0f) == 0x0b || (k & 0x5e) == 0x0a || (k & 0xfb) == 0x7b || (k & 0x3b) == 0x0b || (k & 0xbe) == 0x0a || (k & 0x7a) == 0x0a) && c.D31)
            d01 = Mix(W4, 1, 0);
        else if ((k & 0xbf) == 0x8f || (k & 0x7e) == 0x0e || (k & 0xbf) == 0x37 || (k & 0xdb) == 0x13)
            d01 = Mix(W1, 3, W4, 1, 2);
        else if ((k & 0x02) == 0x00 || (k & 0x7c) == 0x28 || (k & 0xed) == 0xa9 || (k & 0xf5) == 0xb4 || (k & 0xd9) == 0x90)
            d01 = Mix(W4, 3, W1, 1, 2);
        else if ((k & 0x4f) == 0x4b || (k & 0xfb) == 0x7b || (k & 0xfe) == 0x7e || (k & 0x9f) == 0x1b || (k & 0x2f) == 0x0b || (k & 0xbe) == 0x0a || (k & 0x7e) == 0x0a || (k & 0xfb) == 0x4b || (k & 0xfb) == 0xdb || (k & 0xfe) == 0xde || (k & 0xfe) == 0x56 || (k & 0x57) == 0x56 || (k & 0x97) == 0x16 || (k & 0x3f) == 0x1e || (k & 0xdb) == 0x12 || (k & 0xbb) == 0x12)
            d01 = Mix(W4, 7, W1, 1, 3);
        else
            d01 = Mix(W4, 1, 0);
    }

    private static void Four(in Differs c, int k, out uint d00, out uint d01, out uint d10, out uint d11)
    {
        bool cond00 = ((k & 0xbf) == 0x37 || (k & 0xdb) == 0x13) && c.D15;
        bool cond01 = ((k & 0xdb) == 0x49 || (k & 0xef) == 0x6d) && c.D73;
        bool cond02 = ((k & 0x6f) == 0x2a || (k & 0x5b) == 0x0a || (k & 0xbf) == 0x3a || (k & 0xdf) == 0x5a || (k & 0x9f) == 0x8a || (k & 0xcf) == 0x8a || (k & 0xef) == 0x4e || (k & 0x3f) == 0x0e || (k & 0xfb) == 0x5a || (k & 0xbb) == 0x8a || (k & 0x7f) == 0x5a || (k & 0xaf) == 0x8a || (k & 0xeb) == 0x8a) && c.D31;
        bool cond03 = (k & 0xdb) == 0x49 || (k & 0xef) == 0x6d;
        bool cond04 = (k & 0xbf) == 0x37 || (k & 0xdb) == 0x13;
        bool cond05 = (k & 0x1b) == 0x03 || (k & 0x4f) == 0x43 || (k & 0x8b) == 0x83 || (k & 0x6b) == 0x43;
        bool cond06 = (k & 0x4b) == 0x09 || (k & 0x8b) == 0x89 || (k & 0x1f) == 0x19 || (k & 0x3b) == 0x19;
        bool cond07 = (k & 0x0b) == 0x08 || (k & 0xf9) == 0x68 || (k & 0xf3) == 0x62 || (k & 0x6d) == 0x6c || (k & 0x67) == 0x66 || (k & 0x3d) == 0x3c || (k & 0x37) == 0x36 || (k & 0xf9) == 0xf8 || (k & 0xdd) == 0xdc || (k & 0xf3) == 0xf2 || (k & 0xd7) == 0xd6 || (k & 0xdd) == 0x1c || (k & 0xd7) == 0x16 || (k & 0x0b) == 0x02;
        bool cond08 = ((k & 0x0f) == 0x0b || (k & 0x2b) == 0x0b || (k & 0xfe) == 0x4a || (k & 0xfe) == 0x1a) && c.D31;
        bool cond09 = (k & 0x2f) == 0x2f;
        bool cond10 = (k & 0x0a) == 0x00;
        bool cond11 = (k & 0x0b) == 0x09;
        bool cond12 = (k & 0x7e) == 0x2a || (k & 0xef) == 0xab;
        bool cond13 = (k & 0xbf) == 0x8f || (k & 0x7e) == 0x0e;
        bool cond14 = (k & 0x4f) == 0x4b || (k & 0x9f) == 0x1b || (k & 0x2f) == 0x0b || (k & 0xbe) == 0x0a || (k & 0xee) == 0x0a || (k & 0x7e) == 0x0a || (k & 0xeb) == 0x4b || (k & 0x3b) == 0x1b;
        bool cond15 = (k & 0x0b) == 0x03;
        if (cond00)
            d00 = Mix(W4, 5, W3, 3, 3);
        else if (cond01)
            d00 = Mix(W4, 5, W1, 3, 3);
        else if (((k & 0x0b) == 0x0b || (k & 0xfe) == 0x4a || (k & 0xfe) == 0x1a) && c.D31)
            d00 = Mix(W4, 1, 0);
        else if (cond02)
            d00 = Mix(W4, 5, W0, 3, 3);
        else if (cond03)
            d00 = Mix(W4, 3, W3, 1, 2);
        else if (cond04)
            d00 = Mix(W4, 3, W1, 1, 2);
        else if (cond05)
            d00 = Mix(W4, 5, W3, 3, 3);
        else if (cond06)
            d00 = Mix(W4, 5, W1, 3, 3);
        else if ((k & 0x0f) == 0x0b || (k & 0x5e) == 0x0a || (k & 0x2b) == 0x0b || (k & 0xbe) == 0x0a || (k & 0x7a) == 0x0a || (k & 0xee) == 0x0a)
            d00 = Mix(W1, 1, W3, 1, 1);
        else if (cond07)
            d00 = Mix(W4, 5, W0, 3, 3);
        else
            d00 = Mix(W4, 2, W1, 1, W3, 1, 2);
        if (cond00)
            d01 = Mix(W4, 7, W3, 1, 3);
        else if (cond08)
            d01 = Mix(W4, 1, 0);
        else if (cond02)
            d01 = Mix(W4, 3, W0, 1, 2);
        else if (cond09)
            d01 = Mix(W4, 1, 0);
        else if (cond10)
            d01 = Mix(W4, 5, W1, 2, W3, 1, 3);
        else if ((k & 0x0b) == 0x08)
            d01 = Mix(W4, 5, W1, 2, W0, 1, 3);
        else if (cond11)
            d01 = Mix(W4, 5, W1, 3, 3);
        else if (cond04)
            d01 = Mix(W1, 3, W4, 1, 2);
        else if (cond12)
            d01 = Mix(W1, 2, W4, 1, W3, 1, 2);
        else if (cond13)
            d01 = Mix(W1, 5, W3, 3, 3);
        else if (cond05)
            d01 = Mix(W4, 7, W3, 1, 3);
        else if ((k & 0xf3) == 0x62 || (k & 0x67) == 0x66 || (k & 0x37) == 0x36 || (k & 0xf3) == 0xf2 || (k & 0xd7) == 0xd6 || (k & 0xd7) == 0x16 || (k & 0x0b) == 0x02)
            d01 = Mix(W4, 3, W0, 1, 2);
        else if (cond14)
            d01 = Mix(W1, 1, W4, 1, 1);
        else
            d01 = Mix(W4, 3, W1, 1, 2);
        if (cond01)
            d10 = Mix(W4, 7, W1, 1, 3);
        else if (cond08)
            d10 = Mix(W4, 1, 0);
        else if (cond02)
            d10 = Mix(W4, 3, W0, 1, 2);
        else if (cond09)
            d10 = Mix(W4, 1, 0);
        else if (cond10)
            d10 = Mix(W4, 5, W3, 2, W1, 1, 3);
        else if ((k & 0x0b) == 0x02)
            d10 = Mix(W4, 5, W3, 2, W0, 1, 3);
        else if (cond15)
            d10 = Mix(W4, 5, W3, 3, 3);
        else if (cond03)
            d10 = Mix(W3, 3, W4, 1, 2);
        else if (cond13)
            d10 = Mix(W3, 2, W4, 1, W1, 1, 2);
        else if (cond12)
            d10 = Mix(W3, 5, W1, 3, 3);
        else if (cond06)
            d10 = Mix(W4, 7, W1, 1, 3);
        else if ((k & 0x0b) == 0x08 || (k & 0xf9) == 0x68 || (k & 0x6d) == 0x6c || (k & 0x3d) == 0x3c || (k & 0xf9) == 0xf8 || (k & 0xdd) == 0xdc || (k & 0xdd) == 0x1c)
            d10 = Mix(W4, 3, W0, 1, 2);
        else if (cond14)
            d10 = Mix(W3, 1, W4, 1, 1);
        else
            d10 = Mix(W4, 3, W3, 1, 2);
        if (((k & 0x7f) == 0x2b || (k & 0xef) == 0xab || (k & 0xbf) == 0x8f || (k & 0x7f) == 0x0f) && c.D31)
            d11 = Mix(W4, 1, 0);
        else if (cond02)
            d11 = Mix(W4, 7, W0, 1, 3);
        else if (cond15)
            d11 = Mix(W4, 7, W3, 1, 3);
        else if (cond11)
            d11 = Mix(W4, 7, W1, 1, 3);
        else if ((k & 0x0a) == 0x00 || (k & 0x7e) == 0x2a || (k & 0xef) == 0xab || (k & 0xbf) == 0x8f || (k & 0x7e) == 0x0e)
            d11 = Mix(W4, 6, W3, 1, W1, 1, 3);
        else if (cond07)
            d11 = Mix(W4, 7, W0, 1, 3);
        else
            d11 = Mix(W4, 1, 0);
    }

    private static int Shuffle(int k, ReadOnlySpan<int> p, bool rotate)
    {
        int r = 0;
        for (int n = 0; n < 9; n++)
            if (n != 4) r |= (k >> (rotate ? 7 - Drop(n) : Drop(n)) & 1) << Drop(p[n]);
        return r;

        static int Drop(int z) => z > 4 ? z - 1 : z;
    }

    private static Rules Build(int n)
    {
        int[] id = [0, 1, 2, 3, 4, 5, 6, 7, 8], flipX = [2, 1, 0, 5, 4, 3, 8, 7, 6], flipY = [6, 7, 8, 3, 4, 5, 0, 1, 2], both = [8, 7, 6, 5, 4, 3, 2, 1, 0];
        var r = new Rules(n);
        if (n == 3) for (int i = 0; i < 4096; i++) r.Weights[9 * i + 4] = 16u << 24;
        if (n == 2)
        {
            Rule(0, id, false, [0]);
            Rule(1, flipX, false, [0]);
            Rule(2, flipY, false, [0]);
            Rule(3, both, false, [0]);
        }
        else if (n == 3)
        {
            Rule(0, id, false, [0, 1]);
            Rule(1, [2, 5, 8, 1, 4, 7, 0, 3, 6], true, [1, 4]);
            Rule(3, [6, 3, 0, 7, 4, 1, 8, 5, 2], true, [3, 0]);
            Rule(4, both, false, [4, 3]);
        }
        else
        {
            Rule(0, id, false, [0, 1, 4, 5]);
            Rule(2, flipX, false, [1, 0, 5, 4]);
            Rule(8, flipY, false, [4, 5, 0, 1]);
            Rule(10, both, false, [5, 4, 1, 0]);
        }
        return r;

        void Rule(int at, int[] p, bool rotate, ReadOnlySpan<int> positions)
        {
            // difference bit of each pair of neighbours that share a corner
            static int Pair(int a, int b) => (a, b) is (1, 5) or (5, 1) ? 0 : (a, b) is (5, 7) or (7, 5) ? 1 : (a, b) is (7, 3) or (3, 7) ? 2 : 3;
            Span<uint> w = stackalloc uint[4];
            for (int i = 0; i < 4096; i++)
            {
                var d = new Differs((i >> 8 + Pair(p[1], p[5]) & 1) != 0, (i >> 8 + Pair(p[7], p[3]) & 1) != 0, (i >> 8 + Pair(p[3], p[1]) & 1) != 0);
                int k = Shuffle(i & 255, p, rotate);
                if (n == 2) w[0] = Two(d, k);
                else if (n == 3) Three(d, k, out w[0], out w[1]);
                else Four(d, k, out w[0], out w[1], out w[2], out w[3]);
                for (int j = 0; j < positions.Length; j++) r.Weights[i * n * n + at + positions[j]] = w[j];
            }
        }
    }

    protected internal override void Init()
    {
        _n = Options.I("n");
        lock (s_rules) s_rules[_n] ??= Build(_n);
    }

    protected internal override void ConfigureOutput(Link o)
    {
        (o.Width, o.Height) = (In.Width * _n, In.Height * _n);
        _window = new(In.Width, 1);
        _out = new uint[(o.Width + 4) * _n];
        _keys = new int[In.Width];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Differ(uint a, uint b) => PixelWindow.Abs(a, b, 16) > 48 || PixelWindow.Abs(a, b, 8) > 7 || PixelWindow.Abs(a, b, 0) > 6 ? 1 : 0;

    /// <summary>Weighted sums of the bytes 0, 1 and 2, 3 of each group.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Mul(Vector128<byte> a, uint weights)
    {
        var w = Vector128.Create(weights).AsByte();
        if (Ssse3.IsSupported) return Ssse3.MultiplyAddAdjacent(a, w.AsSByte()).AsUInt16();
        var mask = Vector128.Create((ushort)255);
        return (a.AsUInt16() & mask) * (w.AsUInt16() & mask) + (a.AsUInt16() >>> 8) * (w.AsUInt16() >>> 8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Horizontal(Vector128<ushort> a, Vector128<ushort> b)
    {
        if (Ssse3.IsSupported) return Ssse3.HorizontalAdd(a.AsInt16(), b.AsInt16()).AsUInt16();
        var low = Vector128.Create(65535u);
        return Vector128.Narrow((a.AsUInt32() & low) + (a.AsUInt32() >>> 16), (b.AsUInt32() & low) + (b.AsUInt32() >>> 16));
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        int w = In.Width, n = _n;
        int row = w * n + 4;
        for (int y = 0; y < In.Height; y++)
        {
            _window.Load(f, y);
            Patterns();
            if (n == 2) Row2();
            else if (n == 3) Row3();
            else Row4();
            for (int k = 0; k < n; k++) PixelWindow.Store(_out.AsSpan(k * row, w * n), o.Row(0, y * n + k, 4 * w * n));
        }
        Send(0, o);
        Graph.Recycle(f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Differ(Vector256<byte> a, Vector256<byte> b)
    {
        var gap = Vector256.Max(a, b) - Vector256.Min(a, b);
        var limit = Vector256.Create(48u << 16 | 7 << 8 | 6 | 0xFF000000u).AsByte();
        return ~Vector256.Equals(Vector256.Max(gap, limit).AsInt32(), limit.AsInt32());
    }

    /// <summary>The rule index of every pixel of the row: which neighbours differ from it, and which pairs of neighbours differ from each other.</summary>
    private void Patterns()
    {
        int w = In.Width, s = _window.Stride;
        var keys = _keys.AsSpan(0, w);
        ReadOnlySpan<uint> u0 = _window.Yuv.AsSpan(0, w + 2), u1 = _window.Yuv.AsSpan(s, w + 2), u2 = _window.Yuv.AsSpan(2 * s, w + 2);
        int x = 0;
        for (; x <= w - 8; x += 8)
        {
            Vector256<byte> c = At(u1, x + 1), n1 = At(u0, x + 1), n3 = At(u1, x), n5 = At(u1, x + 2), n7 = At(u2, x + 1);
            var k = Bits(c, At(u0, x), 1) | Bits(c, n1, 2) | Bits(c, At(u0, x + 2), 4) | Bits(c, n3, 8) | Bits(c, n5, 16) | Bits(c, At(u2, x), 32) | Bits(c, n7, 64) | Bits(c, At(u2, x + 2), 128);
            var pairs = Bits(n1, n5, 256) | Bits(n5, n7, 512) | Bits(n7, n3, 1024) | Bits(n3, n1, 2048);
            (k | Vector256.AndNot(pairs, Vector256.Equals(k, default))).CopyTo(keys[x..]);
        }
        for (; x < w; x++)
        {
            uint c = u1[x + 1], n1 = u0[x + 1], n3 = u1[x], n5 = u1[x + 2], n7 = u2[x + 1];
            int k = Differ(c, u0[x]) | Differ(c, n1) << 1 | Differ(c, u0[x + 2]) << 2 | Differ(c, n3) << 3 | Differ(c, n5) << 4 | Differ(c, u2[x]) << 5 | Differ(c, n7) << 6 | Differ(c, u2[x + 2]) << 7;
            if (k != 0) k |= Differ(n1, n5) << 8 | Differ(n5, n7) << 9 | Differ(n7, n3) << 10 | Differ(n3, n1) << 11;
            keys[x] = k;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<byte> At(ReadOnlySpan<uint> s, int x) => Vector256.Create(s.Slice(x, 8)).AsByte();
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<int> Bits(Vector256<byte> a, Vector256<byte> b, int bit) => Differ(a, b) & Vector256.Create(bit);
    }

    /// <summary>The corners of the 3x3 pixels around a pixel: for each byte of the pixels the rule's three neighbours and the center.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Corners(int x, bool turned, out Vector128<byte> q0, out Vector128<byte> q1, out Vector128<byte> q2, out Vector128<byte> q3)
    {
        int s = _window.Stride;
        ReadOnlySpan<uint> c = _window.Rgb;
        ReadOnlySpan<uint> r0 = c.Slice(x, 3), r1 = c.Slice(s + x, 3), r2 = c.Slice(2 * s + x, 3);
        // two pixels as one load
        Vector128<ulong> left = Pair(r0, 0), right = Pair(r0, 1), midLeft = Pair(r1, 0), midRight = Pair(r1, 1), lowLeft = Pair(r2, 0), lowRight = Pair(r2, 1);
        // 0 1 3 4, neighbours 0 1 3
        q0 = Vector128.Shuffle(Join(left, midLeft), Vector128.Create((byte)0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15));
        // 1 2 4 5, neighbours 2 1 5 or (turned) 2 5 1
        q1 = Join(right, midRight);
        q1 = turned ? Vector128.Shuffle(q1, Vector128.Create((byte)4, 12, 0, 8, 5, 13, 1, 9, 6, 14, 2, 10, 7, 15, 3, 11)) : Vector128.Shuffle(q1, Vector128.Create((byte)4, 0, 12, 8, 5, 1, 13, 9, 6, 2, 14, 10, 7, 3, 15, 11));
        // 3 4 6 7, neighbours 6 7 3 or (turned) 6 3 7
        q2 = Join(midLeft, lowLeft);
        q2 = turned ? Vector128.Shuffle(q2, Vector128.Create((byte)8, 0, 12, 4, 9, 1, 13, 5, 10, 2, 14, 6, 11, 3, 15, 7)) : Vector128.Shuffle(q2, Vector128.Create((byte)8, 12, 0, 4, 9, 13, 1, 5, 10, 14, 2, 6, 11, 15, 3, 7));
        // 4 5 7 8, neighbours 8 7 5
        q3 = Vector128.Shuffle(Join(midRight, lowRight), Vector128.Create((byte)12, 8, 4, 0, 13, 9, 5, 1, 14, 10, 6, 2, 15, 11, 7, 3));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<ulong> Pair(ReadOnlySpan<uint> s, int i) => Vector128.CreateScalar(s[i] | (ulong)s[i + 1] << 32);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<byte> Join(Vector128<ulong> a, Vector128<ulong> b) => Sse2.IsSupported ? Sse2.UnpackLow(a, b).AsByte() : Vector128.Create(a.GetLower(), b.GetLower()).AsByte();
    }

    /// <summary>Four output pixels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> Four(Vector128<byte> a, uint wa, Vector128<byte> b, uint wb, Vector128<byte> c, uint wc, Vector128<byte> d, uint wd)
    {
        var lo = Horizontal(Mul(a, wa), Mul(b, wb));
        var hi = Horizontal(Mul(c, wc), Mul(d, wd));
        return Narrow(lo >>> 4, hi >>> 4);
    }

    /// <summary>The values are below 256.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> Narrow(Vector128<ushort> lo, Vector128<ushort> hi) =>
        (Sse2.IsSupported ? Sse2.PackUnsignedSaturate(lo.AsInt16(), hi.AsInt16()) : Vector128.Narrow(lo, hi)).AsUInt32();

    private void Row2()
    {
        int row = In.Width * 2 + 4;
        ReadOnlySpan<uint> weights = s_rules[2]!.Weights;
        ReadOnlySpan<int> keys = _keys.AsSpan(0, In.Width);
        Span<uint> d0 = _out.AsSpan(0, row), d1 = _out.AsSpan(row, row);
        for (int x = 0; x < keys.Length; x++)
        {
            Corners(x, false, out var q0, out var q1, out var q2, out var q3);
            var k = weights.Slice(keys[x] * 4, 4);
            var v = Four(q0, k[0], q1, k[1], q2, k[2], q3, k[3]).AsUInt64();
            v.GetLower().AsUInt32().CopyTo(d0.Slice(2 * x, 2));
            v.GetUpper().AsUInt32().CopyTo(d1.Slice(2 * x, 2));
        }
    }

    private void Row3()
    {
        int row = In.Width * 3 + 4, s = _window.Stride;
        ReadOnlySpan<uint> weights = s_rules[3]!.Weights, center = _window.Rgb.AsSpan(s + 1, In.Width);
        ReadOnlySpan<int> keys = _keys.AsSpan(0, center.Length);
        Span<uint> d0 = _out.AsSpan(0, row), d1 = _out.AsSpan(row, row), d2 = _out.AsSpan(2 * row, row);
        for (int x = 0; x < keys.Length; x++)
        {
            Corners(x, true, out var q0, out var q1, out var q2, out var q3);
            var k = weights.Slice(keys[x] * 9, 9);
            // the output pixel in the middle is a copy
            var a = Four(q0, k[0], q0, k[1], q1, k[2], q2, k[3]);
            var b = Four(q1, k[5], q2, k[6], q3, k[7], q3, k[8]);
            a.CopyTo(d0.Slice(3 * x, 4));
            d1[3 * x] = a.GetElement(3);
            d1[3 * x + 1] = center[x];
            d1[3 * x + 2] = b.ToScalar();
            Vector128.Shuffle(b, Vector128.Create(1u, 2, 3, 3)).CopyTo(d2.Slice(3 * x, 4));
        }
    }

    private void Row4()
    {
        int row = In.Width * 4 + 4;
        ReadOnlySpan<uint> weights = s_rules[4]!.Weights;
        ReadOnlySpan<int> keys = _keys.AsSpan(0, In.Width);
        Span<uint> d0 = _out.AsSpan(0, row), d1 = _out.AsSpan(row, row), d2 = _out.AsSpan(2 * row, row), d3 = _out.AsSpan(3 * row, row);
        for (int x = 0; x < keys.Length; x++)
        {
            Corners(x, false, out var q0, out var q1, out var q2, out var q3);
            var k = weights.Slice(keys[x] * 16, 16);
            Four(q0, k[0], q0, k[1], q1, k[2], q1, k[3]).CopyTo(d0.Slice(4 * x, 4));
            Four(q0, k[4], q0, k[5], q1, k[6], q1, k[7]).CopyTo(d1.Slice(4 * x, 4));
            Four(q2, k[8], q2, k[9], q3, k[10], q3, k[11]).CopyTo(d2.Slice(4 * x, 4));
            Four(q2, k[12], q2, k[13], q3, k[14], q3, k[15]).CopyTo(d3.Slice(4 * x, 4));
        }
    }
}

public sealed class XbrFilter : VideoFilter
{
    // the neighbourhood pixels E I H F G C D B A G5 C4 G0 D0 C1 B1 F4 I4 H5 I5 A0 A1 of the four rotations
    private static readonly byte[][] s_rotations =
    [
        [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20],
        [0, 5, 3, 7, 1, 8, 2, 6, 4, 16, 20, 18, 17, 19, 12, 14, 13, 15, 10, 9, 11],
        [0, 8, 7, 6, 5, 4, 3, 2, 1, 13, 11, 10, 15, 9, 17, 12, 19, 14, 20, 16, 18],
        [0, 4, 6, 2, 8, 1, 7, 3, 5, 19, 18, 20, 14, 16, 15, 17, 9, 12, 11, 13, 10],
    ];
    private static readonly (int X, int Y)[] s_neighbours = [(0, 0), (1, 1), (0, 1), (1, 0), (-1, 1), (1, -1), (-1, 0), (0, -1), (-1, -1), (-1, 2), (2, -1), (-2, 1), (-2, 0), (1, -2), (0, -2), (2, 0), (2, 1), (0, 2), (1, 2), (-2, -1), (-1, -2)];

    /// <summary>Output pixels (row * 16 + column) in the order of the parameters N0.. of the C macros.</summary>
    private static int[][] Positions(int n) => n switch
    {
        2 => [[0, 1, 16, 17], [16, 0, 17, 1], [17, 16, 1, 0], [1, 17, 0, 16]],
        3 => [[0, 1, 2, 16, 17, 18, 32, 33, 34], [32, 16, 0, 33, 17, 1, 34, 18, 2], [34, 33, 32, 18, 17, 16, 2, 1, 0], [2, 18, 34, 1, 17, 33, 0, 16, 32]],
        4 => [[0, 1, 2, 3, 16, 17, 18, 19, 32, 33, 34, 35, 48, 49, 50, 51], [48, 32, 16, 0, 49, 33, 17, 1, 50, 34, 18, 2, 51, 35, 19, 3], [51, 50, 49, 48, 35, 34, 33, 32, 19, 18, 17, 16, 3, 2, 1, 0], [3, 19, 35, 51, 2, 18, 34, 50, 1, 17, 33, 49, 0, 16, 32, 48]],
        _ => [],
    };

    private int _n;
    private int[][] _positions = [], _offsets = [];
    private PixelWindow _window = null!;
    private uint[] _out = [];

    protected internal override void ConfigureOutput(Link o)
    {
        _n = Options.I("n");
        _positions = Positions(_n);
        (o.Width, o.Height) = (In.Width * _n, In.Height * _n);
        _window = new(In.Width, 2);
        _offsets = [.. s_rotations.Select(r => r.Select(i => (s_neighbours[i].Y + 2) * _window.Stride + s_neighbours[i].X + 2).ToArray())];
        _out = new uint[o.Width * _n];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        int w = In.Width, n = _n, center = 2 * _window.Stride + 2;
        Span<uint> e = stackalloc uint[64];
        for (int y = 0; y < In.Height; y++)
        {
            _window.Load(f, y);
            for (int x = 0; x < w; x++)
            {
                ReadOnlySpan<uint> c = _window.Rgb.AsSpan(x), u = _window.Yuv.AsSpan(x);
                e.Fill(c[center]);
                for (int r = 0; r < 4; r++)
                    if (n == 2) Filter2(c, u, _offsets[r], _positions[r], e);
                    else if (n == 3) Filter3(c, u, _offsets[r], _positions[r], e);
                    else Filter4(c, u, _offsets[r], _positions[r], e);
                for (int k = 0; k < n; k++) e.Slice(16 * k, n).CopyTo(_out.AsSpan((k * w + x) * n));
            }
            for (int k = 0; k < n; k++) PixelWindow.Store(_out.AsSpan(k * w * n, w * n), o.Row(0, y * n + k, 4 * w * n));
        }
        Send(0, o);
        Graph.Recycle(f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Diff(uint a, uint b) => Sse2.IsSupported ? Sse2.SumAbsoluteDifferences(Vector128.CreateScalar(a).AsByte(), Vector128.CreateScalar(b).AsByte()).AsUInt32().ToScalar()
        : (uint)(PixelWindow.Abs(a, b, 16) + PixelWindow.Abs(a, b, 8) + PixelWindow.Abs(a, b, 0));

    private static bool Eq(uint a, uint b) => Diff(a, b) < 155;
    private static uint Half(uint a, uint b) => ((a & 0xfefefe) >> 1) + ((b & 0xfefefe) >> 1);

    private static uint Blend(uint a, uint b, uint m, int s)
    {
        const uint RedBlue = 0xff00ff, Green = 0xff00;
        return RedBlue & (a & RedBlue) + (((b & RedBlue) - (a & RedBlue)) * m >> s) | Green & (a & Green) + (((b & Green) - (a & Green)) * m >> s);
    }

    private static uint Blend32(uint a, uint b) => Blend(a, b, 1, 3);
    private static uint Blend64(uint a, uint b) => Blend(a, b, 1, 2);
    private static uint Blend192(uint a, uint b) => Blend(a, b, 3, 2);
    private static uint Blend224(uint a, uint b) => Blend(a, b, 7, 3);

    private static void Filter2(ReadOnlySpan<uint> v, ReadOnlySpan<uint> y, ReadOnlySpan<int> o, ReadOnlySpan<int> p, Span<uint> E)
    {
        uint PE = v[o[0]], PH = v[o[2]], PF = v[o[3]];
        if (PE == PH || PE == PF) return;
        uint yPE = y[o[0]], yPI = y[o[1]], yPH = y[o[2]], yPF = y[o[3]], yPG = y[o[4]], yPC = y[o[5]], yPD = y[o[6]], yPB = y[o[7]], yF4 = y[o[15]], yI4 = y[o[16]], yH5 = y[o[17]], yI5 = y[o[18]];
        uint PG = v[o[4]], PC = v[o[5]], PD = v[o[6]], PB = v[o[7]];
        uint e = Diff(yPE, yPC) + Diff(yPE, yPG) + Diff(yPI, yH5) + Diff(yPI, yF4) + (Diff(yPH, yPF) << 2);
        uint i = Diff(yPH, yPD) + Diff(yPH, yI5) + Diff(yPF, yI4) + Diff(yPF, yPB) + (Diff(yPE, yPI) << 2);
        if (e <= i)
        {
            uint px = Diff(yPE, yPF) <= Diff(yPE, yPH) ? PF : PH;
            if (e < i && (!Eq(yPF, yPB) && !Eq(yPH, yPD) || Eq(yPE, yPI) && (!Eq(yPF, yI4) && !Eq(yPH, yI5)) || Eq(yPE, yPG) || Eq(yPE, yPC)))
            {
                uint ke = Diff(yPF, yPG);
                uint ki = Diff(yPH, yPC);
                bool left = ke << 1 <= ki && PE != PG && PD != PG;
                bool up = ke >= ki << 1 && PE != PC && PB != PC;
                if (left && up)
                {
                    E[p[3]] = Blend224(E[p[3]], px);
                    E[p[2]] = Blend64(E[p[2]], px);
                    E[p[1]] = E[p[2]];
                }
                else if (left)
                {
                    E[p[3]] = Blend192(E[p[3]], px);
                    E[p[2]] = Blend64(E[p[2]], px);
                }
                else if (up)
                {
                    E[p[3]] = Blend192(E[p[3]], px);
                    E[p[1]] = Blend64(E[p[1]], px);
                }
                else
                {
                    E[p[3]] = Half(E[p[3]], px);
                }
            }
            else
            {
                E[p[3]] = Half(E[p[3]], px);
            }
        }
    }

    private static void Filter3(ReadOnlySpan<uint> v, ReadOnlySpan<uint> y, ReadOnlySpan<int> o, ReadOnlySpan<int> p, Span<uint> E)
    {
        uint PE = v[o[0]], PH = v[o[2]], PF = v[o[3]];
        if (PE == PH || PE == PF) return;
        uint yPE = y[o[0]], yPI = y[o[1]], yPH = y[o[2]], yPF = y[o[3]], yPG = y[o[4]], yPC = y[o[5]], yPD = y[o[6]], yPB = y[o[7]], yF4 = y[o[15]], yI4 = y[o[16]], yH5 = y[o[17]], yI5 = y[o[18]];
        uint PG = v[o[4]], PC = v[o[5]], PD = v[o[6]], PB = v[o[7]];
        uint e = Diff(yPE, yPC) + Diff(yPE, yPG) + Diff(yPI, yH5) + Diff(yPI, yF4) + (Diff(yPH, yPF) << 2);
        uint i = Diff(yPH, yPD) + Diff(yPH, yI5) + Diff(yPF, yI4) + Diff(yPF, yPB) + (Diff(yPE, yPI) << 2);
        if (e <= i)
        {
            uint px = Diff(yPE, yPF) <= Diff(yPE, yPH) ? PF : PH;
            if (e < i && (!Eq(yPF, yPB) && !Eq(yPF, yPC) || !Eq(yPH, yPD) && !Eq(yPH, yPG) || Eq(yPE, yPI) && (!Eq(yPF, yF4) && !Eq(yPF, yI4) || !Eq(yPH, yH5) && !Eq(yPH, yI5)) || Eq(yPE, yPG) || Eq(yPE, yPC)))
            {
                uint ke = Diff(yPF, yPG);
                uint ki = Diff(yPH, yPC);
                bool left = ke << 1 <= ki && PE != PG && PD != PG;
                bool up = ke >= ki << 1 && PE != PC && PB != PC;
                if (left && up)
                {
                    E[p[7]] = Blend192(E[p[7]], px);
                    E[p[6]] = Blend64(E[p[6]], px);
                    E[p[5]] = E[p[7]];
                    E[p[2]] = E[p[6]];
                    E[p[8]] = px;
                }
                else if (left)
                {
                    E[p[7]] = Blend192(E[p[7]], px);
                    E[p[5]] = Blend64(E[p[5]], px);
                    E[p[6]] = Blend64(E[p[6]], px);
                    E[p[8]] = px;
                }
                else if (up)
                {
                    E[p[5]] = Blend192(E[p[5]], px);
                    E[p[7]] = Blend64(E[p[7]], px);
                    E[p[2]] = Blend64(E[p[2]], px);
                    E[p[8]] = px;
                }
                else
                {
                    E[p[8]] = Blend224(E[p[8]], px);
                    E[p[5]] = Blend32(E[p[5]], px);
                    E[p[7]] = Blend32(E[p[7]], px);
                }
            }
            else
            {
                E[p[8]] = Half(E[p[8]], px);
            }
        }
    }

    private static void Filter4(ReadOnlySpan<uint> v, ReadOnlySpan<uint> y, ReadOnlySpan<int> o, ReadOnlySpan<int> p, Span<uint> E)
    {
        uint PE = v[o[0]], PH = v[o[2]], PF = v[o[3]];
        if (PE == PH || PE == PF) return;
        uint yPE = y[o[0]], yPI = y[o[1]], yPH = y[o[2]], yPF = y[o[3]], yPG = y[o[4]], yPC = y[o[5]], yPD = y[o[6]], yPB = y[o[7]], yF4 = y[o[15]], yI4 = y[o[16]], yH5 = y[o[17]], yI5 = y[o[18]];
        uint PG = v[o[4]], PC = v[o[5]], PD = v[o[6]], PB = v[o[7]];
        uint e = Diff(yPE, yPC) + Diff(yPE, yPG) + Diff(yPI, yH5) + Diff(yPI, yF4) + (Diff(yPH, yPF) << 2);
        uint i = Diff(yPH, yPD) + Diff(yPH, yI5) + Diff(yPF, yI4) + Diff(yPF, yPB) + (Diff(yPE, yPI) << 2);
        if (e <= i)
        {
            uint px = Diff(yPE, yPF) <= Diff(yPE, yPH) ? PF : PH;
            if (e < i && (!Eq(yPF, yPB) && !Eq(yPH, yPD) || Eq(yPE, yPI) && (!Eq(yPF, yI4) && !Eq(yPH, yI5)) || Eq(yPE, yPG) || Eq(yPE, yPC)))
            {
                uint ke = Diff(yPF, yPG);
                uint ki = Diff(yPH, yPC);
                bool left = ke << 1 <= ki && PE != PG && PD != PG;
                bool up = ke >= ki << 1 && PE != PC && PB != PC;
                if (left && up)
                {
                    E[p[13]] = Blend192(E[p[13]], px);
                    E[p[12]] = Blend64(E[p[12]], px);
                    E[p[15]] = E[p[14]] = E[p[11]] = px;
                    E[p[10]] = E[p[3]] = E[p[12]];
                    E[p[7]] = E[p[13]];
                }
                else if (left)
                {
                    E[p[11]] = Blend192(E[p[11]], px);
                    E[p[13]] = Blend192(E[p[13]], px);
                    E[p[10]] = Blend64(E[p[10]], px);
                    E[p[12]] = Blend64(E[p[12]], px);
                    E[p[14]] = px;
                    E[p[15]] = px;
                }
                else if (up)
                {
                    E[p[14]] = Blend192(E[p[14]], px);
                    E[p[7]] = Blend192(E[p[7]], px);
                    E[p[10]] = Blend64(E[p[10]], px);
                    E[p[3]] = Blend64(E[p[3]], px);
                    E[p[11]] = px;
                    E[p[15]] = px;
                }
                else
                {
                    E[p[11]] = Half(E[p[11]], px);
                    E[p[14]] = Half(E[p[14]], px);
                    E[p[15]] = px;
                }
            }
            else
            {
                E[p[15]] = Half(E[p[15]], px);
            }
        }
    }
}

public sealed class Super2xSaiFilter : VideoFilter
{
    private uint _hi, _lo, _qhi, _qlo;
    private int _bytes;
    private bool _bigEndian;
    private uint[] _rows = [];

    protected internal override void ConfigureInput(Link l)
    {
        (_hi, _lo, _qhi, _qlo, _bytes) = (0xfefefefe, 0x01010101, 0xfcfcfcfc, 0x03030303, 4);
        _rows = new uint[4 * (l.Width + 3)];
        if (l.PixelFormat is PixelFormat.Rgb24 or PixelFormat.Bgr24) _bytes = 3;
        else if (l.Desc.Comp[0].Depth <= 6)
        {
            _bytes = 2;
            _bigEndian = l.Desc.Has(PixFmtFlags.BigEndian);
            (_hi, _lo, _qhi, _qlo) = l.Desc.Comp[1].Depth == 6 ? (0xf7def7deu, 0x08210821u, 0xe79ce79cu, 0x18631863u) : (0x7bde7bdeu, 0x04210421u, 0x739c739cu, 0x0c630c63u);
        }
    }

    protected internal override void ConfigureOutput(Link o) => (o.Width, o.Height) = (2 * In.Width, 2 * In.Height);

    private static int Vote(uint a, uint b, uint c, uint d) => (a != c || a != d ? 1 : 0) - (b != c || b != d ? 1 : 0);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static uint Two(uint a, uint b, uint hi, uint lo) => ((a & hi) >> 1) + ((b & hi) >> 1) + (a & b & lo);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Four(uint a, uint b, uint c, uint d, uint hi, uint lo) =>
        ((a & hi) >> 2) + ((b & hi) >> 2) + ((c & hi) >> 2) + ((d & hi) >> 2) + ((a & lo) + (b & lo) + (c & lo) + (d & lo) >> 2 & lo);

    /// <summary>One source row with a copy of the first pixel in front and two of the last one behind.</summary>
    private void Read(ReadOnlySpan<byte> s, Span<uint> d)
    {
        for (int x = 1; x < d.Length - 2; x++)
        {
            d[x] = _bytes switch
            {
                4 => BinaryPrimitives.ReadUInt32LittleEndian(s),
                3 => (uint)(s[0] | s[1] << 8 | s[2] << 16),
                _ => _bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(s) : BinaryPrimitives.ReadUInt16LittleEndian(s),
            };
            s = s[_bytes..];
        }
        d[0] = d[1];
        d[^2] = d[^1] = d[^3];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Write(Span<byte> d, uint a, uint b)
    {
        if (_bytes == 4)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(d, a);
            BinaryPrimitives.WriteUInt32LittleEndian(d[4..], b);
        }
        else if (_bytes == 3) (d[0], d[1], d[2], d[3], d[4], d[5]) = ((byte)a, (byte)(a >> 8), (byte)(a >> 16), (byte)b, (byte)(b >> 8), (byte)(b >> 16));
        else if (_bigEndian) BinaryPrimitives.WriteUInt32BigEndian(d, a | b << 16);
        else BinaryPrimitives.WriteUInt32LittleEndian(d, a | b << 16);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        int w = In.Width, h = In.Height, n = w + 3, step = 2 * _bytes;
        for (int y = 0; y < h; y++)
        {
            if (y > 0) _rows.AsSpan(n).CopyTo(_rows);
            for (int k = y > 0 ? 3 : 0; k < 4; k++) Read(f.Row(0, Math.Clamp(y + k - 1, 0, h - 1), w * _bytes), _rows.AsSpan(k * n, n));
            Line(_rows.AsSpan(0, n), _rows.AsSpan(n, n), _rows.AsSpan(2 * n, n), _rows.AsSpan(3 * n, n), o.Row(0, 2 * y, w * step), o.Row(0, 2 * y + 1, w * step), step);
        }
        Send(0, o);
        Graph.Recycle(f);
    }

    private void Line(ReadOnlySpan<uint> r0, ReadOnlySpan<uint> r1, ReadOnlySpan<uint> r2, ReadOnlySpan<uint> r3, Span<byte> top, Span<byte> bottom, int step)
    {
        uint hi = _hi, lo = _lo, qhi = _qhi, qlo = _qlo;
        uint c00 = r0[0], c01 = r0[1], c02 = r0[2];
        uint c10 = r1[0], c11 = r1[1], c12 = r1[2];
        uint c20 = r2[0], c21 = r2[1], c22 = r2[2];
        uint c30 = r3[0], c31 = r3[1], c32 = r3[2];
        for (int x = 3; x < r0.Length; x++)
        {
            uint c03 = r0[x], c13 = r1[x], c23 = r2[x], c33 = r3[x], product1a, product1b, product2a, product2b;
            if (c21 == c12 && c11 != c22)
            {
                product2b = c21;
                product1b = product2b;
            }
            else if (c11 == c22 && c21 != c12)
            {
                product2b = c11;
                product1b = product2b;
            }
            else if (c11 == c22 && c21 == c12)
            {
                int r = 0;
                r += Vote(c12, c11, c10, c31);
                r += Vote(c12, c11, c20, c01);
                r += Vote(c12, c11, c32, c23);
                r += Vote(c12, c11, c02, c13);
                if (r > 0)
                    product1b = c12;
                else if (r < 0)
                    product1b = c11;
                else
                    product1b = Two(c11, c12, hi, lo);
                product2b = product1b;
            }
            else
            {
                if (c12 == c22 && c22 == c31 && c21 != c32 && c22 != c30)
                    product2b = Four(c22, c22, c22, c21, qhi, qlo);
                else if (c11 == c21 && c21 == c32 && c31 != c22 && c21 != c33)
                    product2b = Four(c21, c21, c21, c22, qhi, qlo);
                else
                    product2b = Two(c21, c22, hi, lo);
                if (c12 == c22 && c12 == c01 && c11 != c02 && c12 != c00)
                    product1b = Four(c12, c12, c12, c11, qhi, qlo);
                else if (c11 == c21 && c11 == c02 && c01 != c12 && c11 != c03)
                    product1b = Four(c12, c11, c11, c11, qhi, qlo);
                else
                    product1b = Two(c11, c12, hi, lo);
            }
            if (c11 == c22 && c21 != c12 && c10 == c11 && c11 != c32)
                product2a = Two(c21, c11, hi, lo);
            else if (c11 == c20 && c12 == c11 && c10 != c21 && c11 != c30)
                product2a = Two(c21, c11, hi, lo);
            else
                product2a = c21;
            if (c21 == c12 && c11 != c22 && c20 == c21 && c21 != c02)
                product1a = Two(c21, c11, hi, lo);
            else if (c10 == c21 && c22 == c21 && c20 != c11 && c21 != c00)
                product1a = Two(c21, c11, hi, lo);
            else
                product1a = c11;
            Write(top, product1a, product1b);
            Write(bottom, product2a, product2b);
            top = top[step..];
            bottom = bottom[step..];
            (c00, c01, c02) = (c01, c02, c03);
            (c10, c11, c12) = (c11, c12, c13);
            (c20, c21, c22) = (c21, c22, c23);
            (c30, c31, c32) = (c31, c32, c33);
        }
    }
}
