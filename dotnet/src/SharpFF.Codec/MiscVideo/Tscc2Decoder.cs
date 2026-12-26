// Port of libavcodec/tscc2.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.Games;
using SharpFF.Util;

namespace SharpFF.Codec.MiscVideo;

/// <summary>TechSmith Screen Codec 2: the changed blocks of 16x8 pixels, in parts of 4x4 with a DCT, or as they are.</summary>
internal sealed class Tscc2Decoder : KeptFrameDecoder
{
    private const int VlcBits = 9;
    private const int EscapedDc = 0x100, EscapedAc = 0x1000;

    private static readonly Vlc s_dc = CreateVlc(Tscc2Tables.DcLengths, Tscc2Tables.DcSymbols);
    private static readonly Vlc[] s_counts = new Vlc[Tscc2Tables.Sets], s_ac = new Vlc[Tscc2Tables.Sets];

    static Tscc2Decoder()
    {
        for (int i = 0, at = 0; i < Tscc2Tables.Sets; at += Tscc2Tables.AcSizes[i++])
        {
            var symbols = new ushort[16];
            for (int k = 0; k < 16; k++) symbols[k] = Tscc2Tables.CountSymbols[16 * i + k];
            s_counts[i] = CreateVlc(Tscc2Tables.CountLengths.Slice(16 * i, 16), symbols);
            s_ac[i] = CreateVlc(Tscc2Tables.AcLengths.Slice(at, Tscc2Tables.AcSizes[i]), Tscc2Tables.AcSymbols.Slice(at, Tscc2Tables.AcSizes[i]));
        }
    }

    private static Vlc CreateVlc(ReadOnlySpan<byte> lengths, ReadOnlySpan<ushort> symbols)
    {
        var l = new sbyte[lengths.Length];
        var s = new int[lengths.Length];
        for (int i = 0; i < l.Length; i++) (l[i], s[i]) = ((sbyte)lengths[i], symbols[i]);
        return Vlc.FromLengths(VlcBits, l, s, littleEndian: true);
    }

    /// <summary>One of the two quantisers of a picture.</summary>
    /// <param name="Even">What to multiply the coefficients in even and odd columns of even lines with.</param>
    /// <param name="Odd">The same for the odd lines.</param>
    private readonly record struct Quantiser(Vlc Counts, Vlc Ac, Vector128<int> Even, Vector128<int> Odd);

    private readonly int _columns, _rows;
    /// <summary>For every block the quantiser, 1 or 2, or that it has not changed.</summary>
    private readonly byte[] _kinds;
    private Quantiser _first, _second;

    public Tscc2Decoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        Par.PixelFormat = PixelFormat.Yuv444p;
        (_columns, _rows) = (Par.Width + 15 >> 4, Par.Height + 7 >> 3);
        _kinds = new byte[_columns * _rows];
    }

    /// <summary>C keeps the picture.</summary>
    protected override void ResetState() => ResetTimestamps();

    protected override void Decode(Packet pkt)
    {
        var data = pkt.Data;
        if (data.Length == 0) return;
        if (data[0] > 1) throw SharpFFException.InvalidData($"Incorrect frame type {data[0]}");
        if (data[0] == 0) return; // the same picture again
        Reget();
        if (data.Length < 5) throw SharpFFException.InvalidData("Frame is too short");
        _first = CreateQuantiser(data[1] - 2);
        _second = CreateQuantiser(data[2] - 2);
        DecodeRows(pkt.PaddedData, data.Length, ReadKinds(data, 4));
        OutputKept(pkt);
    }

    private static Quantiser CreateQuantiser(int set)
    {
        if ((uint)set >= Tscc2Tables.Sets) throw SharpFFException.InvalidData($"Invalid quantiser {set + 2}");
        var q = Tscc2Tables.Quants.Slice(3 * set, 3);
        return new(s_counts[set], s_ac[set], Vector128.Create(q[0], q[1], q[0], q[1]), Vector128.Create(q[1], q[2], q[1], q[2]));
    }

    /// <summary>Runs of blocks that are of the same kind. Returns the position after them.</summary>
    private int ReadKinds(ReadOnlySpan<byte> data, int p)
    {
        uint size = ReadUInt32(data, ref p);
        if (size > data.Length - p) throw SharpFFException.InvalidData("Slice properties chunk is too large");
        var kinds = _kinds.AsSpan();
        foreach (byte v in data.Slice(p, (int)size))
        {
            int length = v & 63;
            if (length > kinds.Length) throw SharpFFException.InvalidData("Too many slice properties");
            kinds[..length].Fill((byte)(v >> 6));
            kinds = kinds[length..];
        }
        if (!kinds.IsEmpty) throw SharpFFException.InvalidData("Too few slice properties");
        return p + (int)size;
    }

    /// <summary>bytestream2_get_le32: a number whose bytes are not all there is 0 and ends the data.</summary>
    private static uint ReadUInt32(ReadOnlySpan<byte> data, ref int p)
    {
        if (data.Length - p < 4)
        {
            p = data.Length;
            return 0;
        }
        p += 4;
        return BinaryPrimitives.ReadUInt32LittleEndian(data[(p - 4)..]);
    }

    private void DecodeRows(ReadOnlySpan<byte> padded, int length, int p)
    {
        var data = padded[..length];
        for (int row = 0; row < _rows; row++)
        {
            uint size = p < length && (data[p] & 1) != 0 ? data[p++] - 1u : ReadUInt32(data, ref p) >> 1;
            var kinds = _kinds.AsSpan(row * _columns, _columns);
            if (size == 0 && kinds.IndexOfAny((byte)1, (byte)2) >= 0) throw SharpFFException.InvalidData("Non-skip row with zero size");
            if (size > length - p) throw SharpFFException.InvalidData($"Invalid slice size ({size}/{length - p})");
            DecodeRow(new(padded[p..], (int)size), row, kinds);
            p += (int)size;
        }
    }

    private void DecodeRow(CheckedBitReaderLE r, int row, ReadOnlySpan<byte> kinds)
    {
        for (int column = 0; column < kinds.Length; column++)
        {
            int kind = kinds[column];
            if (kind is 0 or 3) continue;
            ref readonly var q = ref (kind == 1 ? ref _first : ref _second);
            for (int i = 0; i < 3; i++)
            {
                int stride = Kept.Stride(i);
                DecodeBlock(ref r, q, Kept.Data(i).Slice(row * 8 * stride + column * 16, 7 * stride + 16), stride);
            }
        }
    }

    /// <summary>tscc2_decode_mb.</summary>
    private static void DecodeBlock(ref CheckedBitReaderLE reader, in Quantiser q, Span<byte> dst, int stride)
    {
        var r = reader;
        if (r.ReadBit())
        {
            if (r.ReadBit())
            {
                byte color = (byte)r.Read(8);
                for (int y = 0; y < 8; y++) dst.Slice(y * stride, 16).Fill(color);
            }
            else
            {
                if (r.BitsLeft < 16 * 8 * 8) throw SharpFFException.InvalidData("block too short");
                for (int y = 0; y < 8; y++)
                    for (int x = 0; x < 16; x += 4) BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(y * stride + x, 4), r.Read(32));
            }
            reader = r;
            return;
        }
        Vlc counts = q.Counts, ac = q.Ac;
        // where the coefficients belong, columns before lines
        ReadOnlySpan<byte> zigzag = [0, 4, 1, 2, 5, 8, 12, 9, 6, 3, 7, 10, 13, 14, 11, 15];
        Span<int> block = stackalloc int[16];
        uint dc = 0;
        for (int i = 0; i < 8; i++)
        {
            if (i == 0) dc = r.Read(8);
            else
            {
                int difference = r.ReadVlc(s_dc);
                if (difference == EscapedDc) difference = (int)r.Read(8);
                dc = dc + (uint)difference & 255;
            }
            var part = dst.Slice((i >> 2) * 4 * stride + (i & 3) * 4, 3 * stride + 4);
            int count = r.ReadVlc(counts);
            if (count <= 0)
            {
                uint color = (byte)(25 * (q.Even.ToScalar() * (int)dc + 0x80 >> 8) + 0x20 >> 6) * 0x01010101u;
                BinaryPrimitives.WriteUInt32LittleEndian(part, color);
                BinaryPrimitives.WriteUInt32LittleEndian(part.Slice(stride, 4), color);
                BinaryPrimitives.WriteUInt32LittleEndian(part.Slice(2 * stride, 4), color);
                BinaryPrimitives.WriteUInt32LittleEndian(part.Slice(3 * stride, 4), color);
                continue;
            }
            block.Clear();
            block[0] = (int)dc;
            for (int k = 1; count > 0; count--, k++)
            {
                int v = r.ReadVlc(ac);
                if (v == EscapedAc) v = (int)r.Read(12);
                k += v & 15;
                if (k >= 16) throw SharpFFException.InvalidData("too many coefficients");
                block[zigzag[k]] = (sbyte)(v >> 4);
            }
            Transform(block, q, part, stride);
        }
        reader = r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transform(ref Vector128<int> a, ref Vector128<int> b, ref Vector128<int> c, ref Vector128<int> d)
    {
        var five = Vector128.Create(5);
        Vector128<int> outer = a - c, b2 = b + b, d2 = d + d;
        (a, b, c, d) = ((a + b + c) * five + d2, (outer - d) * five + b2, (outer + d) * five - b2, (a - b + c) * five - d2);
    }

    /// <summary>tscc2_idct4_put. The first pass is exact, so the order of the two does not matter.</summary>
    /// <param name="block">The coefficients, columns before lines.</param>
    private static void Transform(ReadOnlySpan<int> block, in Quantiser q, Span<byte> dst, int stride)
    {
        var round = Vector128.Create(0x80);
        var a = Vector128.Create(block) * q.Even + round >> 8;
        var b = Vector128.Create(block[4..]) * q.Odd + round >> 8;
        var c = Vector128.Create(block[8..]) * q.Even + round >> 8;
        var d = Vector128.Create(block[12..]) * q.Odd + round >> 8;
        Transform(ref a, ref b, ref c, ref d);
        Simd.Transpose4(ref a, ref b, ref c, ref d);
        Transform(ref a, ref b, ref c, ref d);
        round = Vector128.Create(0x20);
        // C cuts off the higher bits.
        var pixels = Vector128.Narrow(Vector128.Narrow(a + round >> 6, b + round >> 6), Vector128.Narrow(c + round >> 6, d + round >> 6)).AsUInt32();
        BinaryPrimitives.WriteUInt32LittleEndian(dst, pixels.ToScalar());
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(stride, 4), pixels.GetElement(1));
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(2 * stride, 4), pixels.GetElement(2));
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(3 * stride, 4), pixels.GetElement(3));
    }
}
