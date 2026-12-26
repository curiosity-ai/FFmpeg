// Port of libavcodec/msrle.c and msrledec.c (LGPL-2.1-or-later).
using SharpFF.Codec.Images;
using SharpFF.Util;

namespace SharpFF.Codec.MiscVideo;

/// <summary>Microsoft RLE.</summary>
public sealed class MsRleDecoder : KeptFrameDecoder
{
    public MsRleDecoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        Par.PixelFormat = Par.BitsPerCodedSample switch
        {
            1 => PixelFormat.Monow,
            4 or 8 => PixelFormat.Pal8,
            24 => PixelFormat.Bgr24,
            _ => throw SharpFFException.InvalidData("unsupported bits per sample"),
        };
        var extra = Par.ExtraData;
        for (int i = 0; i + 4 <= Math.Min(extra.Length, 1024); i += 4)
        {
            extra.AsSpan(i, 3).CopyTo(Palette.AsSpan(i));
            Palette[i + 3] = 0xFF;
        }
    }

    protected override void Decode(Packet pkt)
    {
        ReadOnlySpan<byte> buf = pkt.Data;
        int w = Par.Width, h = Par.Height, depth = Par.BitsPerCodedSample;
        if (buf.Length < 2) throw SharpFFException.InvalidData("msrle: packet too small");
        int stride = MathUtil.Align(checked(w * depth), 32) / 8;
        Reget();
        if (depth is 4 or 8)
        {
            CopyPalette(pkt);
            Palette.CopyTo(Kept.Data(1));
        }
        if ((long)h * stride == buf.Length)
        {
            int line = PixelFormats.Get(Par.PixelFormat).LineSize(0, w);
            for (int y = 0; y < h; y++)
            {
                var src = buf.Slice((h - 1 - y) * stride, stride);
                var dst = Kept.Row(0, y, line);
                if (depth != 4) src[..line].CopyTo(dst);
                else for (int x = 0; x < dst.Length; x++) dst[x] = (byte)((x & 1) == 0 ? src[x >> 1] >> 4 : src[x >> 1] & 15);
            }
        }
        else
        {
            string? error = Decode(Kept, depth, buf);
            if (error is not null) Log.Error("MS RLE: " + error);
        }
        OutputKept(pkt);
    }

    /// <summary>ff_msrle_decode; returns what stopped it. The part decoded until then stays in the picture.</summary>
    internal static string? Decode(Frame pic, int depth, ReadOnlySpan<byte> data) => depth switch
    {
        4 => Decode4(pic, data),
        8 or 16 or 24 or 32 => DecodeBytes(pic, depth >> 3, data),
        _ => $"Unknown depth {depth}",
    };

    private static string? Decode4(Frame pic, ReadOnlySpan<byte> data)
    {
        var gb = new ByteReader(data);
        int w = pic.Width, x = 0, line = pic.Height - 1;
        while (line >= 0 && x <= w)
        {
            if (gb.Left <= 0) return "bytestream overrun";
            var row = pic.Row(0, line, w);
            int code = gb.U8(), b = gb.U8();
            if (code == 0)
            {
                if (b == 0) (line, x) = (line - 1, 0);
                else if (b == 1) return null;
                else if (b == 2)
                {
                    x += gb.U8();
                    line -= gb.U8();
                }
                else
                {
                    int bytes = (b + 1) / 2;
                    if (x + b > w || gb.Left < bytes) return "frame/stream ptr just went out of bounds (copy)";
                    int v = 0;
                    for (int i = 0; i < b; i++)
                    {
                        if ((i & 1) == 0) v = gb.U8();
                        row[x++] = (byte)((i & 1) == 0 ? v >> 4 : v & 15);
                    }
                    if ((bytes & 1) != 0) gb.Skip(1);
                }
            }
            else
            {
                if (x + code > w + 1) return "frame ptr just went out of bounds (run)";
                for (int i = 0; i < code && x < w; i++) row[x++] = (byte)((i & 1) == 0 ? b >> 4 : b & 15);
            }
        }
        return gb.Left > 0 ? $"ended frame decode with {gb.Left} bytes left over" : null;
    }

    private static string? DecodeBytes(Frame pic, int bpp, ReadOnlySpan<byte> data)
    {
        var gb = new ByteReader(data);
        int stride = pic.Stride(0), width = stride / bpp, line = pic.Height - 1, pos = 0;
        var row = pic.Row(0, line, stride);
        Span<byte> pixel = stackalloc byte[4];
        while (gb.Left > 0)
        {
            int p1 = gb.U8();
            if (p1 == 0)
            {
                int p2 = gb.U8();
                if (p2 == 0)
                {
                    if (--line < 0) return gb.BE16() == 1 ? null : "Next line is beyond picture bounds";
                    row = pic.Row(0, line, stride);
                    pos = 0;
                    continue;
                }
                if (p2 == 1) return null;
                if (p2 == 2)
                {
                    pos += gb.U8();
                    line -= gb.U8();
                    if (line < 0 || pos >= width) return "Skip beyond picture bounds";
                    row = pic.Row(0, line, stride);
                    continue;
                }
                if ((pos + p2) * bpp > stride)
                {
                    gb.Skip(2 * bpp);
                    continue;
                }
                if (gb.Left < p2 * bpp) return "bytestream overrun";
                gb.Copy(row.Slice(pos * bpp, p2 * bpp));
                if (bpp == 1 && (p2 & 1) != 0) gb.Skip(1);
                pos += p2;
            }
            else
            {
                if ((pos + p1) * bpp > stride) continue;
                var dst = row.Slice(pos * bpp, p1 * bpp);
                pos += p1;
                if (bpp == 1) dst.Fill(gb.U8());
                else
                {
                    var pix = pixel[..bpp];
                    pix.Clear();
                    gb.Copy(pix);
                    for (; dst.Length > 0; dst = dst[bpp..]) pix.CopyTo(dst);
                }
            }
        }
        Log.Warn("MS RLE warning: no end-of-picture code");
        return null;
    }
}
