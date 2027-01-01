// Port of libavcodec/hq_hqa.c and hq_hqadsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.Images;
using SharpFF.Util;

namespace SharpFF.Codec.MiscVideo;

/// <summary>Canopus HQ and HQA: 8 bit 4:2:2, the latter with alpha.</summary>
public sealed class HqHqaDecoder(CodecParameters par, CodecOptions o) : Decoder(par, o)
{
    private static readonly Vlc s_ac = Vlc.FromLengths(9, Canopus.Signed(CanopusTables.HqAcLengths), Canopus.Widen(CanopusTables.HqAcSymbols));
    private readonly short[] _blocks = new short[12 * 64];

    protected override void Decode(Packet pkt)
    {
        var d = Canopus.SkipInfo(Par, pkt.Data);
        if (d.Length < 4) throw SharpFFException.InvalidData($"Frame is too small ({d.Length}).");
        var f = NewFrame();
        try
        {
            if (d.StartsWith("UVC"u8)) DecodeHq(f, d, d[3]);
            else if (d.StartsWith("HQA1"u8)) DecodeHqa(f, d);
            else throw SharpFFException.InvalidData("Not a HQ/HQA frame.");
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
    }

    private void DecodeHq(Frame f, ReadOnlySpan<byte> d, int number)
    {
        if (number >= CanopusTables.HqProfiles.Length / 6)
        {
            Log.Warn($"HQ Profile {number} is not known");
            number = 0;
        }
        var p = CanopusTables.HqProfiles.Slice(6 * number, 6);
        int slices = p[3], tabW = p[4], tabH = p[5], next = 0;
        if (d.Length - 4 < 3 * (slices + 1)) throw SharpFFException.InvalidData("hq: frame too small");
        Canopus.Allocate(f, Par, p[1], p[2], PixelFormat.Yuv422p, 8, Pictures);
        // offsets are relative to the start of the tag
        var perm = CanopusTables.HqPermutation[p[0]..];
        for (int s = 0; s < slices; s++)
        {
            int start = next;
            next = tabH * (s + 1) / slices;
            uint from = Offset24(d, s), to = Offset24(d, s + 1);
            if (from < (slices + 1) * 3 || from >= to || to > d.Length)
            {
                Log.Error($"Invalid slice size {d.Length}.");
                break;
            }
            var gb = Slice(d, from, to);
            for (int i = (next - start) * tabW; i > 0; i--, perm = perm[2..]) DecodeMb(f, ref gb, perm[0] * 16, perm[1] * 16);
        }
    }

    /// <summary>Slice offsets are stored relative to the tag; C counts from the end of its four bytes, modulo 2^32.</summary>
    private static uint Offset24(ReadOnlySpan<byte> d, int i)
    {
        var s = d.Slice(4 + 3 * i, 3);
        return (uint)(s[0] << 16 | s[1] << 8 | s[2]) - 4;
    }

    /// <summary>The offsets may end up to four bytes behind the data, which read as zeros.</summary>
    private static BitReader Slice(ReadOnlySpan<byte> d, uint from, uint to)
    {
        int start = (int)Math.Min(from + 4, (uint)d.Length);
        return new BitReader(d[start..(int)Math.Min(to + 4, (uint)d.Length)]);
    }

    private void DecodeMb(Frame f, ref BitReader gb, int x, int y)
    {
        var b = _blocks.AsSpan(0, 8 * 64);
        b.Clear();
        int q = (int)gb.Read(4);
        bool interlaced = gb.ReadBit();
        for (int i = 0; i < 8; i++) DecodeBlock(ref gb, b.Slice(64 * i, 64), q, i >= 4, false);
        Put(f, 0, x, y, interlaced, 0, 2);
        Put(f, 0, x + 8, y, interlaced, 1, 3);
        Put(f, 2, x >> 1, y, interlaced, 4, 5);
        Put(f, 1, x >> 1, y, interlaced, 6, 7);
    }

    private void DecodeHqa(Frame f, ReadOnlySpan<byte> d)
    {
        const int Slices = 8;
        if (d.Length - 4 < 8 + 4 * (Slices + 1)) throw SharpFFException.InvalidData("hqa: frame too small");
        int w = BinaryPrimitives.ReadUInt16BigEndian(d[4..]), h = BinaryPrimitives.ReadUInt16BigEndian(d[6..]), quant = d[8];
        if (!ImageUtil.SizeOk(w, h)) throw SharpFFException.InvalidData($"Picture size {w}x{h} is invalid");
        if (quant >= 16) throw SharpFFException.InvalidData($"Invalid quantization matrix {quant}.");
        Canopus.Allocate(f, Par, w, h, PixelFormat.Yuva422p, 8, Pictures);
        for (int s = 0; s < Slices; s++)
        {
            uint from = BinaryPrimitives.ReadUInt32BigEndian(d[(12 + 4 * s)..]) - 4, to = BinaryPrimitives.ReadUInt32BigEndian(d[(16 + 4 * s)..]) - 4;
            if (from < (Slices + 1) * 3 || from >= to || to > d.Length)
            {
                Log.Error($"Invalid slice size {d.Length}.");
                break;
            }
            var gb = Slice(d, from, to);
            for (int y = 0; y < h; y += 16)
                for (int x = (s * 16 + y * 3) & 0x70; x < w; x += 128) DecodeMbA(f, ref gb, quant, x, y);
        }
    }

    private void DecodeMbA(Frame f, ref BitReader gb, int quant, int x, int y)
    {
        if (gb.BitsLeft < 1) throw SharpFFException.InvalidData("hqa: slice too short");
        var b = _blocks.AsSpan();
        b.Clear();
        for (int i = 0; i < 12; i++) b[64 * i] = -128 * 64;
        bool interlaced = false;
        int cbp = gb.ReadVlc(Canopus.Cbp);
        if (cbp != 0)
        {
            interlaced = gb.ReadBit();
            if ((cbp & 3) != 0) cbp |= 0x500;
            if ((cbp & 12) != 0) cbp |= 0xA00;
            for (int i = 0; i < 12; i++)
                if ((cbp >> i & 1) != 0) DecodeBlock(ref gb, b.Slice(64 * i, 64), quant, i >= 8, true);
        }
        Put(f, 3, x, y, interlaced, 0, 2);
        Put(f, 3, x + 8, y, interlaced, 1, 3);
        Put(f, 0, x, y, interlaced, 4, 6);
        Put(f, 0, x + 8, y, interlaced, 5, 7);
        Put(f, 2, x >> 1, y, interlaced, 8, 9);
        Put(f, 1, x >> 1, y, interlaced, 10, 11);
    }

    private static void DecodeBlock(ref BitReader reader, Span<short> block, int quant, bool chroma, bool hqa)
    {
        var gb = reader;
        int select;
        if (hqa)
        {
            select = (int)gb.Read(2);
            block[0] = (short)(gb.ReadSigned(9) * 64);
        }
        else
        {
            block[0] = (short)(gb.ReadSigned(9) * 64);
            select = (int)gb.Read(2);
        }
        var q = CanopusTables.HqMatrices.Slice(64 * CanopusTables.HqQuantMap[8 * quant + (chroma ? 4 : 0) + select], 64);
        var zigzag = Canopus.Zigzag;
        for (int pos = 0; ;)
        {
            int symbol = gb.ReadVlc(s_ac), run = symbol & 0x7F;
            if (run == 0) throw SharpFFException.InvalidData("Error decoding macroblock");
            pos += run;
            if (pos >= 64) break;
            block[zigzag[pos]] = (short)((symbol >> 7) * q[pos] >> 12);
        }
        reader = gb;
    }

    private void Put(Frame f, int plane, int x, int y, bool interlaced, int first, int second)
    {
        int stride = f.Stride(plane), step = interlaced ? 2 * stride : stride;
        var dst = f.Data(plane)[(y * stride + x)..];
        PutBlock(dst, step, _blocks.AsSpan(64 * first, 64));
        PutBlock(dst[(interlaced ? stride : 8 * stride)..], step, _blocks.AsSpan(64 * second, 64));
    }

    // ------------------------------------------------------------------ hq_hqadsp.c

    private const int Fix1082 = 17734, Fix1847 = 30274, Fix1414 = 23170, Fix2613 = 21407;

    private static int Mul(int a, int b) => a * b >> 16;

    private static void Row(Span<short> b)
    {
        b = b[..8];
        int t0 = b[5] - b[3], t1 = b[5] + b[3], t2 = b[1] - b[7], t3 = b[1] + b[7], t4 = t3 - t1;
        int t5 = Mul(t0 + t2, Fix1847), t6 = Mul(t2, Fix1082) - t5, t7 = t5 - Mul(t0, Fix2613) * 2;
        int t8 = t3 + t1, t9 = t7 * 4 - t8, tA = Mul(t4, Fix1414) * 4 - t9, tB = t6 * 4 + tA;
        int tC = b[2] + b[6], tD = b[2] - b[6], tE = b[0] - b[4], tF = b[0] + b[4];
        int t10 = Mul(tD, Fix1414) * 4 - tC, t11 = tE - t10, t12 = tF - tC, t13 = tE + t10, t14 = tF + tC;
        b[0] = (short)(t14 + t8);
        b[1] = (short)(t13 + t9);
        b[2] = (short)(t11 + tA);
        b[3] = (short)(t12 - tB);
        b[4] = (short)(t12 + tB);
        b[5] = (short)(t11 - tA);
        b[6] = (short)(t13 - t9);
        b[7] = (short)(t14 - t8);
    }

    private static void Column(Span<short> b)
    {
        b = b[..57];
        int t0 = b[40] - b[24], t1 = b[40] + b[24], t2 = b[8] * 2 - (b[56] >> 2), t3 = b[8] * 2 + (b[56] >> 2), t4 = t3 - t1;
        int t5 = Mul(t0 + t2, Fix1847), t6 = Mul(t2, Fix1082) - t5, t7 = t5 - Mul(t0, Fix2613) * 2;
        int t8 = (t3 + t1) >> 1, t9 = t7 * 2 - t8, tA = Mul(t4, Fix1414) * 2 - t9, tB = t6 * 2 + tA;
        int tC = b[16] + (b[48] >> 1) >> 1, tD = b[16] - (b[48] >> 1);
        int tE = (b[0] >> 1) - (b[32] >> 1) + 0x2020, tF = (b[0] >> 1) + (b[32] >> 1) + 0x2020;
        int t10 = Mul(tD, Fix1414) * 2 - tC, t11 = tE - t10, t12 = tF - tC, t13 = tE + t10, t14 = tF + tC;
        b[0] = (short)((t14 + t8) >> 6);
        b[8] = (short)((t13 + t9) >> 6);
        b[16] = (short)((t11 + tA) >> 6);
        b[24] = (short)((t12 - tB) >> 6);
        b[32] = (short)((t12 + tB) >> 6);
        b[40] = (short)((t11 - tA) >> 6);
        b[48] = (short)((t13 - t9) >> 6);
        b[56] = (short)((t14 - t8) >> 6);
    }

    private static void PutBlock(Span<byte> dst, int stride, Span<short> block)
    {
        for (int i = 0; i < 64; i += 8) Row(block.Slice(i, 8));
        for (int i = 0; i < 8; i++) Column(block[i..]);
        for (int i = 0; i < 8; i++)
        {
            var d = dst.Slice(i * stride, 8);
            var s = block.Slice(8 * i, 8);
            for (int j = 0; j < 8; j++) d[j] = (byte)Math.Clamp((int)s[j], 0, 255);
        }
    }
}
