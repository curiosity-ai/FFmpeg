// Port of libavcodec/cllc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using SharpFF.Codec.Images;
using SharpFF.Util;

namespace SharpFF.Codec.MiscVideo;

/// <summary>Canopus Lossless Codec.</summary>
public sealed class CllcDecoder(CodecParameters par, CodecOptions o) : Decoder(par, o)
{
    private readonly Table[] _vlc = [new(), new(), new(), new()];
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
        if (gb.BitsLeft < (long)w * h) throw SharpFFException.InvalidData("cllc: packet too small");
        Par.PixelFormat = type switch
        {
            0 => PixelFormat.Yuv422p,
            1 or 2 => PixelFormat.Rgb24,
            3 => PixelFormat.Argb,
            _ => throw SharpFFException.InvalidData($"Unknown coding type: {type}."),
        };
        Par.BitsPerRawSample = 8;
        gb.Skip(8);
        if (gb.Read(8) != 0 && type == 0) throw SharpFFException.NotSupported("Blocked YUV");
        int tables = type switch { 0 => 2, 3 => 4, _ => 3 };
        for (int i = 0; i < tables; i++) _vlc[i].Fill(ref gb);

        var f = NewFrame();
        try
        {
            ImageUtil.GetBuffer(f, Par, Pictures);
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

    /// <summary>read_code_table: codes of ascending lengths up to 14 bits; refilled in place for every frame.</summary>
    private sealed class Table
    {
        private const int Full = 14, Short = 9;
        // symbol << 8 | length; -256 (symbol -1 and no bits, as in C) for no code, 0 in the short table for a longer code
        private readonly int[] _full = new int[1 << Full], _short = new int[1 << Short];

        public void Fill(ref BitReader gb)
        {
            int count = 0, pos = 0, max = (int)gb.Read(5);
            if (max > Full) throw SharpFFException.InvalidData($"To long VLCs {max}");
            for (int len = 1; len <= max; len++)
            {
                int n = (int)gb.Read(9), span = 1 << (Full - len);
                if ((count += n) > 256) throw SharpFFException.InvalidData($"Too many VLCs ({count}) to be read.");
                for (; n > 0; n--, pos += span)
                {
                    int entry = (int)gb.Read(8) << 8 | len;
                    if (pos + span > _full.Length) throw SharpFFException.InvalidData("Overdetermined VLC tree");
                    _full.AsSpan(pos, span).Fill(entry);
                }
            }
            _full.AsSpan(pos).Fill(-256);
            for (int i = 0; i < _short.Length; i++)
            {
                int e = _full[i << (Full - Short)];
                _short[i] = (e & 0xFF) <= Short && _full[(i << (Full - Short)) + (1 << (Full - Short)) - 1] == e ? e : 0;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Read(ref BitReader gb)
        {
            int bits = (int)gb.Peek(Full), e = _short[bits >> (Full - Short)];
            if (e == 0) e = _full[bits];
            gb.SkipUnchecked(e & 0xFF);
            return e >> 8;
        }
    }

    /// <summary>One component; the prediction of the next line starts from the first pixel of this one.</summary>
    private static void ReadLine(ref BitReader reader, Table vlc, Span<byte> dst, int step, ref int first)
    {
        var gb = reader;
        int pred = first;
        for (int i = 0; i < dst.Length; i += step)
        {
            pred += vlc.Read(ref gb);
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
        Table va = _vlc[0], vr = _vlc[1], vg = _vlc[2], vb = _vlc[3];
        for (int i = 0; i + 4 <= dst.Length; i += 4)
        {
            var p = dst.Slice(i, 4);
            a += va.Read(ref gb);
            p[0] = (byte)a;
            if (p[0] == 0)
            {
                p.Clear();
                continue;
            }
            r += vr.Read(ref gb);
            g += vg.Read(ref gb);
            b += vb.Read(ref gb);
            (p[1], p[2], p[3]) = ((byte)r, (byte)g, (byte)b);
        }
        reader = gb;
        first[0] = dst[0];
        if (dst[0] != 0) (first[1], first[2], first[3]) = (dst[1], dst[2], dst[3]);
    }
}
