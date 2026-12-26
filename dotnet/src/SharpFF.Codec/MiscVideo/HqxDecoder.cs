// Port of libavcodec/hqx.c, hqxvlc.h and hqxdsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.Images;
using SharpFF.Util;

namespace SharpFF.Codec.MiscVideo;

/// <summary>Canopus HQX: 4:2:2 and 4:4:4 with up to 11 bits, optionally with alpha; the output has 16 bits.</summary>
public sealed class HqxDecoder(CodecParameters par, CodecOptions o) : Decoder(par, o)
{
    private const int HeaderSize = 59;
    private static readonly Vlc[] s_dc =
    [
        Vlc.Create(9, CanopusTables.HqxDc9Lengths, Canopus.Widen(CanopusTables.HqxDc9Codes)),
        Vlc.Create(9, CanopusTables.HqxDc10Lengths, Canopus.Widen(CanopusTables.HqxDc10Codes)),
        Vlc.Create(9, CanopusTables.HqxDc11Lengths, Canopus.Widen(CanopusTables.HqxDc11Codes)),
    ];
    private static readonly Vlc[] s_ac = MakeAc();

    private readonly short[] _blocks = new short[16 * 64];
    private int _format, _dcBits;
    private bool _interlaced;
    private Vlc _dc = s_dc[0];

    private static ReadOnlySpan<byte> QuantLuma =>
    [
        16,  16,  16,  19,  19,  19,  42,  44,
        16,  16,  19,  19,  19,  38,  43,  45,
        16,  19,  19,  19,  40,  41,  45,  48,
        19,  19,  19,  40,  41,  42,  46,  49,
        19,  19,  40,  41,  42,  43,  48, 101,
        19,  38,  41,  42,  43,  44,  98, 104,
        42,  43,  45,  46,  48,  98, 109, 116,
        44,  45,  48,  49, 101, 104, 116, 123,
    ];

    private static ReadOnlySpan<byte> QuantChroma =>
    [
        16,  16,  19,  25,  26,  26,  42,  44,
        16,  19,  25,  25,  26,  38,  43,  91,
        19,  25,  26,  27,  40,  41,  91,  96,
        25,  25,  27,  40,  41,  84,  93, 197,
        26,  26,  40,  41,  84,  86, 191, 203,
        26,  38,  41,  84,  86, 177, 197, 209,
        42,  43,  91,  93, 191, 197, 219, 232,
        44,  91,  96, 197, 203, 209, 232, 246,
    ];

    /// <summary>hqx_quants: the first of four quantisers, each twice the one before.</summary>
    private static ReadOnlySpan<byte> Quants => [1, 1, 2, 3, 4, 6, 8, 10, 12, 16, 24, 32, 48, 64, 96, 128];
    private static ReadOnlySpan<byte> Shuffle => [0, 5, 11, 14, 2, 7, 9, 13, 1, 4, 10, 15, 3, 6, 8, 12];

    private static Vlc[] MakeAc()
    {
        ReadOnlySpan<int> counts = CanopusTables.HqxAcCounts;
        ReadOnlySpan<int> bits = [10, 11, 11, 11, 12, 11];
        var v = new Vlc[6];
        for (int i = 0, at = 0; i < 6; at += counts[i], i++)
            v[i] = Vlc.FromLengths(bits[i], Canopus.Signed(CanopusTables.HqxAcLengths.Slice(at, counts[i])), Canopus.Widen(CanopusTables.HqxAcSymbols.Slice(at, counts[i])));
        return v;
    }

    protected override void Decode(Packet pkt)
    {
        var d = Canopus.SkipInfo(Par, pkt.Data);
        if (d.Length < HeaderSize) throw SharpFFException.InvalidData("Frame too small.");
        if (!d.StartsWith("HQ"u8)) throw SharpFFException.InvalidData("Not an HQX frame.");
        _interlaced = (d[2] & 0x80) == 0;
        _format = d[2] & 7;
        int code = d[3] & 3, w = BinaryPrimitives.ReadUInt16BigEndian(d[4..]), h = BinaryPrimitives.ReadUInt16BigEndian(d[6..]);
        if (code == 0) throw SharpFFException.InvalidData("Invalid DC precision 8.");
        (_dc, _dcBits) = (s_dc[code - 1], code + 8);
        if (!ImageUtil.SizeOk(w, h)) throw SharpFFException.InvalidData($"Invalid stored dimensions {w}x{h}.");
        if ((long)((w + 15) / 16) * ((h + 15) / 16) * 5 / 100 > 4L * pkt.Size) throw SharpFFException.InvalidData("hqx: frame too small"); // discard_damaged_percentage
        var format = _format switch
        {
            0 => PixelFormat.Yuv422p16le,
            1 => PixelFormat.Yuv444p16le,
            2 => PixelFormat.Yuva422p16le,
            3 => PixelFormat.Yuva444p16le,
            _ => throw SharpFFException.InvalidData($"Invalid format: {_format}."),
        };
        var f = NewFrame();
        try
        {
            Canopus.Allocate(f, Par, w, h, format, 10, Pictures);
            for (int s = 0; s < 16; s++)
            {
                int from = Offset(d, s), to = Offset(d, s + 1);
                if (from < HeaderSize || from >= to || to > d.Length) Log.Error($"Invalid slice size {d.Length}.");
                else
                {
                    var gb = new BitReader(d[from..to]);
                    DecodeSlice(f, ref gb, s);
                }
            }
        }
        catch
        {
            Recycle(f);
            throw;
        }
        f.IsKey = true;
        f.PictureType = PictureType.I;
        SetTiming(f, pkt);
        Output(f);

        static int Offset(ReadOnlySpan<byte> d, int i) => d[8 + 3 * i] << 16 | d[9 + 3 * i] << 8 | d[10 + 3 * i];
    }

    private void DecodeSlice(Frame f, ref BitReader gb, int slice)
    {
        int mbW = (Par.Width + 15) >> 4, mbH = (Par.Height + 15) >> 4, grpW = (mbW + 4) / 5, grpH = (mbH + 4) / 5;
        int hEdge = grpW * (mbW / grpW), vEdge = grpH * (mbH / grpH), vRest = mbW - hEdge, hRest = mbH - vEdge;
        int mbs = mbW * mbH, tiles = (mbs + 479) / 480, blocks = mbs / (16 * tiles), g = slice * tiles;
        for (int tile = 0; tile < tiles; tile++, g++)
        {
            bool extra = g < mbs - blocks * 16 * tiles;
            for (int i = 0; i < blocks + (extra ? 1 : 0); i++)
            {
                int addr = extra && i == blocks ? g + 16 * tiles * i : tile + 16 * tiles * i + tiles * Shuffle[(i + slice) & 15];
                int row = grpH * (addr / (grpH * mbW)), local = addr % (grpH * mbW), group = row >= vEdge ? hRest * grpW : grpH * grpW;
                int x = grpW * (local / group), pos = local % group, width = x >= hEdge ? vRest : grpW;
                DecodeMb(f, ref gb, (x + pos % width) * 16, (row + pos / width) * 16);
            }
        }
    }

    private void DecodeMb(Frame f, ref BitReader gb, int x, int y)
    {
        bool alpha = (_format & 2) != 0, full = (_format & 1) != 0, interlaced = false;
        int luma = alpha ? 8 : 4, count = luma + (full ? 8 : 4), cbp = -1;
        var b = _blocks.AsSpan(0, 64 * count);
        b.Clear();
        if (alpha)
        {
            for (int i = 0; i < b.Length; i += 64) b[i] = -0x800;
            cbp = gb.ReadVlc(Canopus.Cbp);
            if (full) cbp |= cbp << 8;
            else
            {
                if ((cbp & 3) != 0) cbp |= 0x500;
                if ((cbp & 12) != 0) cbp |= 0xA00;
            }
        }
        if (cbp != 0)
        {
            interlaced = _interlaced && gb.ReadBit();
            int q = (int)gb.Read(4), dc = 0;
            for (int i = 0; i < count; i++)
            {
                if ((i & 3) == 0 || i == luma + 2 && !full) dc = 0;
                if ((cbp >> i & 1) != 0) DecodeBlock(ref gb, b.Slice(64 * i, 64), q, ref dc);
            }
        }
        if (alpha) Put16(f, 3, x, y, interlaced, 0, QuantLuma);
        Put16(f, 0, x, y, interlaced, luma - 4, QuantLuma);
        if (full)
        {
            Put16(f, 2, x, y, interlaced, luma, QuantChroma);
            Put16(f, 1, x, y, interlaced, luma + 4, QuantChroma);
        }
        else
        {
            Put(f, 2, x >> 1, y, interlaced, luma, luma + 1, QuantChroma);
            Put(f, 1, x >> 1, y, interlaced, luma + 2, luma + 3, QuantChroma);
        }
    }

    private void DecodeBlock(ref BitReader reader, Span<short> block, int quant, ref int lastDc)
    {
        var gb = reader;
        lastDc += gb.ReadVlc(_dc);
        block[0] = (short)(lastDc << (12 - _dcBits) << 20 >> 20);
        int q = Quants[quant] << (int)gb.Read(2);
        // the group 1, 3, 6, 12 is the only one that does not double from the first
        if (quant == 1 && q > 1) q = q / 2 * 3;
        var ac = s_ac[q >= 128 ? 5 : q >= 64 ? 4 : q >= 32 ? 3 : q >= 16 ? 2 : q >= 8 ? 1 : 0];
        var zigzag = Canopus.Zigzag;
        int pos = 0;
        do
        {
            int symbol = gb.ReadVlc(ac);
            pos += symbol & 0x7F;
            if (pos > 63) break;
            block[zigzag[pos]] = (short)((symbol >> 7) * q);
        }
        while (pos < 63);
        reader = gb;
    }

    private void Put16(Frame f, int plane, int x, int y, bool interlaced, int first, ReadOnlySpan<byte> quant)
    {
        Put(f, plane, x, y, interlaced, first, first + 2, quant);
        Put(f, plane, x + 8, y, interlaced, first + 1, first + 3, quant);
    }

    private void Put(Frame f, int plane, int x, int y, bool interlaced, int first, int second, ReadOnlySpan<byte> quant)
    {
        int stride = f.Stride(plane), step = interlaced ? 2 * stride : stride;
        var dst = f.Data(plane)[(y * stride + 2 * x)..];
        PutBlock(dst, step, _blocks.AsSpan(64 * first, 64), quant);
        PutBlock(dst[(interlaced ? stride : 8 * stride)..], step, _blocks.AsSpan(64 * second, 64), quant);
    }

    // ------------------------------------------------------------------ hqxdsp.c

    private static void Column(Span<short> b, ReadOnlySpan<byte> q)
    {
        b = b[..57];
        q = q[..57];
        int s0 = b[0] * q[0], s1 = b[8] * q[8], s2 = b[16] * q[16], s3 = b[24] * q[24];
        int s4 = b[32] * q[32], s5 = b[40] * q[40], s6 = b[48] * q[48], s7 = b[56] * q[56];
        int t0 = (s3 * 19266 + s5 * 12873) >> 15, t1 = (s5 * 19266 - s3 * 12873) >> 15;
        int t2 = ((s7 * 4520 + s1 * 22725) >> 15) - t0, t3 = ((s1 * 4520 - s7 * 22725) >> 15) - t1;
        int t4 = t0 * 2 + t2, t5 = t1 * 2 + t3, t6 = t2 - t3, t7 = t3 * 2 + t6, t8 = t6 * 11585 >> 14, t9 = t7 * 11585 >> 14;
        int tA = (s2 * 8867 - s6 * 21407) >> 14, tB = (s6 * 8867 + s2 * 21407) >> 14;
        int tC = (s0 >> 1) - (s4 >> 1), tD = (s4 >> 1) * 2 + tC, tE = tC - (tA >> 1), tF = tD - (tB >> 1);
        int t10 = tF - t5, t11 = tE - t8, t12 = tE + (tA >> 1) * 2 - t9, t13 = tF + (tB >> 1) * 2 - t4;
        b[0] = (short)(t13 + t4 * 2);
        b[8] = (short)(t12 + t9 * 2);
        b[16] = (short)(t11 + t8 * 2);
        b[24] = (short)(t10 + t5 * 2);
        b[32] = (short)t10;
        b[40] = (short)t11;
        b[48] = (short)t12;
        b[56] = (short)t13;
    }

    private static void Row(Span<short> b)
    {
        b = b[..8];
        int t0 = (b[3] * 19266 + b[5] * 12873) >> 14, t1 = (b[5] * 19266 - b[3] * 12873) >> 14;
        int t2 = ((b[7] * 4520 + b[1] * 22725) >> 14) - t0, t3 = ((b[1] * 4520 - b[7] * 22725) >> 14) - t1;
        int t4 = t0 * 2 + t2, t5 = t1 * 2 + t3, t6 = t2 - t3, t7 = t3 * 2 + t6, t8 = t6 * 11585 >> 14, t9 = t7 * 11585 >> 14;
        int tA = (b[2] * 8867 - b[6] * 21407) >> 14, tB = (b[6] * 8867 + b[2] * 21407) >> 14;
        int tC = b[0] - b[4], tD = b[4] * 2 + tC, tE = tC - tA, tF = tD - tB;
        int t10 = tF - t5, t11 = tE - t8, t12 = tE + tA * 2 - t9, t13 = tF + tB * 2 - t4;
        b[0] = (short)((t13 + t4 * 2 + 4) >> 3);
        b[1] = (short)((t12 + t9 * 2 + 4) >> 3);
        b[2] = (short)((t11 + t8 * 2 + 4) >> 3);
        b[3] = (short)((t10 + t5 * 2 + 4) >> 3);
        b[4] = (short)((t10 + 4) >> 3);
        b[5] = (short)((t11 + 4) >> 3);
        b[6] = (short)((t12 + 4) >> 3);
        b[7] = (short)((t13 + 4) >> 3);
    }

    private static void PutBlock(Span<byte> dst, int stride, Span<short> block, ReadOnlySpan<byte> quant)
    {
        for (int i = 0; i < 8; i++) Column(block[i..], quant[i..]);
        for (int i = 0; i < 64; i += 8) Row(block.Slice(i, 8));
        for (int i = 0; i < 8; i++)
        {
            var d = dst.Slice(i * stride, 16);
            var s = block.Slice(8 * i, 8);
            for (int j = 0; j < 8; j++)
            {
                int v = Math.Clamp(s[j] + 0x800, 0, 4095);
                BinaryPrimitives.WriteUInt16LittleEndian(d[(2 * j)..], (ushort)(v << 4 | v >> 8));
            }
        }
    }
}
