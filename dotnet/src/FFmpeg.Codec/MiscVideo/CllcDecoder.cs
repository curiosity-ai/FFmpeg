// Port of libavcodec/cllc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using FFmpeg.Codec.Images;
using FFmpeg.Util;

namespace FFmpeg.Codec.MiscVideo;

/// <summary>Canopus Lossless Codec.</summary>
public sealed class CllcDecoder(CodecParameters par, CodecOptions o) : Decoder(par, o)
{
    private readonly Vlc[] _vlc = new Vlc[4];
    private byte[] _swapped = [];

    protected override void Decode(Packet pkt)
    {
        var src = Canopus.SkipInfo(Par, pkt.Data);
        int size = src.Length & ~1, w = Par.Width, h = Par.Height, type = src.Length > 1 ? src[1] : 0;
        if (_swapped.Length < size + FFConst.InputPadding) _swapped = new byte[(size + FFConst.InputPadding) * 5 / 4];
        // the bit reader works on 16 bit words
        for (int i = 0; i < size; i += 2) BinaryPrimitives.WriteUInt16BigEndian(_swapped.AsSpan(i), BinaryPrimitives.ReadUInt16LittleEndian(src[i..]));
        _swapped.AsSpan(size, FFConst.InputPadding).Clear();
        var gb = new BitReader(_swapped.AsSpan(0, size + FFConst.InputPadding), size);
        if (gb.BitsLeft < (long)w * h) throw FFmpegException.InvalidData("cllc: packet too small");
        Par.PixelFormat = type switch
        {
            0 => PixelFormat.Yuv422p,
            1 or 2 => PixelFormat.Rgb24,
            3 => PixelFormat.Argb,
            _ => throw FFmpegException.InvalidData($"Unknown coding type: {type}."),
        };
        Par.BitsPerRawSample = 8;
        gb.Skip(8);
        if (gb.Read(8) != 0 && type == 0) throw FFmpegException.NotSupported("Blocked YUV");
        int tables = type switch { 0 => 2, 3 => 4, _ => 3 };
        for (int i = 0; i < tables; i++) _vlc[i] = ReadTable(ref gb);

        var f = NewFrame();
        try
        {
            ImageUtil.GetBuffer(f, Par);
            Span<int> pred = [type == 3 ? 0 : 0x80, 0x80, 0x80, 0x80];
            for (int y = 0; y < h; y++)
                if (type == 0)
                {
                    ReadLine(ref gb, _vlc[0], f.Row(0, y, w), 1, ref pred[0]);
                    ReadLine(ref gb, _vlc[1], f.Row(1, y, w >> 1), 1, ref pred[1]);
                    ReadLine(ref gb, _vlc[1], f.Row(2, y, w >> 1), 1, ref pred[2]);
                }
                else if (type == 3) ReadArgb(ref gb, f.Row(0, y, 4 * w), pred);
                else for (int c = 0; c < 3; c++) ReadLine(ref gb, _vlc[c], f.Row(0, y, 3 * w)[c..], 3, ref pred[c]);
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

    private static Vlc ReadTable(ref BitReader gb)
    {
        Span<int> symbols = stackalloc int[256];
        Span<sbyte> lengths = stackalloc sbyte[256];
        int count = 0, max = (int)gb.Read(5);
        if (max > 14) throw FFmpegException.InvalidData($"To long VLCs {max}");
        for (int len = 1; len <= max; len++)
        {
            int n = (int)gb.Read(9);
            if (count + n > 256) throw FFmpegException.InvalidData($"Too many VLCs ({count + n}) to be read.");
            for (; n > 0; n--, count++) (symbols[count], lengths[count]) = ((int)gb.Read(8), (sbyte)len);
        }
        return Vlc.FromLengths(7, lengths[..count], symbols[..count]);
    }

    /// <summary>One component; the prediction of the next line starts from the first pixel of this one.</summary>
    private static void ReadLine(ref BitReader reader, Vlc vlc, Span<byte> dst, int step, ref int first)
    {
        var gb = reader;
        int pred = first;
        for (int i = 0; i < dst.Length; i += step)
        {
            pred += gb.ReadVlc(vlc);
            dst[i] = (byte)pred;
        }
        if (dst.Length > 0) first = dst[0];
        reader = gb;
    }

    /// <summary>read_argb_line: transparent pixels have no other components.</summary>
    private void ReadArgb(ref BitReader reader, scoped Span<byte> dst, scoped Span<int> first)
    {
        var gb = reader;
        int a = first[0], r = first[1], g = first[2], b = first[3];
        Vlc va = _vlc[0], vr = _vlc[1], vg = _vlc[2], vb = _vlc[3];
        for (int i = 0; i + 4 <= dst.Length; i += 4)
        {
            var p = dst.Slice(i, 4);
            a += gb.ReadVlc(va);
            p[0] = (byte)a;
            if (p[0] == 0)
            {
                p.Clear();
                continue;
            }
            r += gb.ReadVlc(vr);
            g += gb.ReadVlc(vg);
            b += gb.ReadVlc(vb);
            (p[1], p[2], p[3]) = ((byte)r, (byte)g, (byte)b);
        }
        reader = gb;
        first[0] = dst[0];
        if (dst[0] != 0) (first[1], first[2], first[3]) = (dst[1], dst[2], dst[3]);
    }
}
