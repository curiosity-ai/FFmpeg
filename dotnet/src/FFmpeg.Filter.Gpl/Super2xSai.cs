// Port of libavfilter/vf_super2xsai.c (GPL-2.0-or-later).
using FFmpeg.Util;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Intrinsics;

namespace FFmpeg.Filter;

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
