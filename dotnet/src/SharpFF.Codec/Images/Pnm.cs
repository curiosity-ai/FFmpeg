// Ports of libavcodec/pnm.c, pnmdec.c and pnmenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Text;
using SharpFF.Util;

namespace SharpFF.Codec.Images;

/// <summary>PNMContext + ff_pnm_decode_header.</summary>
internal ref struct PnmHeader(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _d = data;
    public int Position;
    public int Type, MaxVal;
    public bool LittleEndian, Half;
    public float Scale;

    private static bool IsSpace(int c) => c is ' ' or '\n' or '\r' or '\t';

    /// <summary>pnm_get: at most 31 characters.</summary>
    private int Get(scoped Span<byte> str)
    {
        int c = 0, n = 0;
        while (Position < _d.Length)
        {
            c = _d[Position++];
            if (c == '#') while (c != '\n' && Position < _d.Length) c = _d[Position++];
            else if (!IsSpace(c)) break;
        }
        while (Position < _d.Length && !IsSpace(c) && n < str.Length - 1)
        {
            str[n++] = (byte)c;
            c = _d[Position++];
        }
        int z = str[..n].IndexOf((byte)0);
        return z >= 0 ? z : n;
    }

    /// <summary>atoi.</summary>
    private static int ToInt(scoped ReadOnlySpan<byte> s)
    {
        int i = 0;
        bool neg = false;
        if (i < s.Length && s[i] is (byte)'-' or (byte)'+') neg = s[i++] == '-';
        long v = 0;
        for (; i < s.Length && s[i] is >= (byte)'0' and <= (byte)'9'; i++) v = Math.Min(v * 10 + s[i] - '0', long.MaxValue / 100);
        return (int)(neg ? -v : v);
    }

    private int GetInt()
    {
        Span<byte> t = stackalloc byte[32];
        return ToInt(t[..Get(t)]);
    }

    /// <summary>Updates pixel format and size; false means AVERROR_INVALIDDATA.</summary>
    public bool TryParse(CodecParameters par)
    {
        Span<byte> buf = stackalloc byte[32], tuple = stackalloc byte[32];
        if (_d.Length < 3 || _d[0] != 'P' || !(_d[1] is >= (byte)'1' and <= (byte)'7' or (byte)'f' or (byte)'F' or (byte)'h' or (byte)'H'))
        {
            Position = Math.Min(_d.Length, 2);
            return false;
        }
        var magic = buf[..Get(buf)];
        int t = magic.Length > 1 ? magic[1] : 0;
        Type = t - '0';
        int w, h;
        switch (t)
        {
            case 'F' or 'H': par.PixelFormat = PixelFormat.Gbrpf32le; Half = t == 'H'; break;
            case 'f' or 'h': par.PixelFormat = PixelFormat.Grayf32le; Half = t == 'h'; break;
            case '1' or '4': par.PixelFormat = PixelFormat.Monow; break;
            case '2' or '5':
                if (par.CodecId == CodecId.Pgmyuv) { par.PixelFormat = PixelFormat.Yuv420p; par.ColorRange = ColorRange.Mpeg; }
                else par.PixelFormat = PixelFormat.Gray;
                break;
            case '3' or '6': par.PixelFormat = PixelFormat.Rgb24; break;
            case '7':
                w = h = -1;
                int maxval = -1, depth = -1;
                bool hasTuple = false;
                while (true)
                {
                    var key = buf[..Get(buf)];
                    if (key.SequenceEqual("WIDTH"u8)) w = GetInt();
                    else if (key.SequenceEqual("HEIGHT"u8)) h = GetInt();
                    else if (key.SequenceEqual("DEPTH"u8)) depth = GetInt();
                    else if (key.SequenceEqual("MAXVAL"u8)) maxval = GetInt();
                    else if (key.SequenceEqual("TUPLTYPE"u8) || key.SequenceEqual("TUPLETYPE"u8)) hasTuple = Get(tuple) > 0;
                    else if (key.SequenceEqual("ENDHDR"u8)) break;
                    else return false;
                }
                if (!IsSpace(_d[Position - 1])) return false;
                if (w <= 0 || h <= 0 || maxval is <= 0 or > 65535 || depth <= 0 || !hasTuple || !ImageUtil.SizeOk(w, h) || Position >= _d.Length) return false;
                (par.Width, par.Height) = (w, h);
                MaxVal = maxval;
                bool wide = maxval >= 256;
                switch (depth)
                {
                    case 1: par.PixelFormat = maxval == 1 ? PixelFormat.Monob : wide ? PixelFormat.Gray16le : PixelFormat.Gray; break;
                    case 2: par.PixelFormat = wide ? PixelFormat.Ya16le : PixelFormat.Ya8; break;
                    case 3: par.PixelFormat = wide ? PixelFormat.Rgb48le : PixelFormat.Rgb24; break;
                    case 4: par.PixelFormat = wide ? PixelFormat.Rgba64le : PixelFormat.Rgba; break;
                    default: return false;
                }
                return true;
            default: return false;
        }
        w = GetInt();
        h = GetInt();
        if (w <= 0 || h <= 0 || !ImageUtil.SizeOk(w, h) || Position >= _d.Length) return false;
        (par.Width, par.Height) = (w, h);
        if (par.PixelFormat is PixelFormat.Gbrpf32le or PixelFormat.Grayf32le)
        {
            if (!TryFloat(buf[..Get(buf)], out Scale) || Scale == 0 || !float.IsFinite(Scale)) return false;
            LittleEndian = Scale < 0;
            Scale = Math.Abs(Scale);
            MaxVal = -1; // (1ULL << 32) - 1 stored in an int
        }
        else if (par.PixelFormat != PixelFormat.Monow)
        {
            MaxVal = GetInt();
            if (MaxVal is <= 0 or > 65535)
            {
                Log.Error($"Invalid maxval: {MaxVal}");
                MaxVal = 255;
            }
            if (MaxVal >= 256)
                par.PixelFormat = par.PixelFormat switch
                {
                    PixelFormat.Gray => PixelFormat.Gray16le,
                    PixelFormat.Rgb24 => PixelFormat.Rgb48le,
                    _ => MaxVal < 512 ? PixelFormat.Yuv420p9le : MaxVal < 1024 ? PixelFormat.Yuv420p10le : PixelFormat.Yuv420p16le,
                };
        }
        else MaxVal = 1;
        if (!IsSpace(_d[Position - 1])) return false;
        if (par.CodecId == CodecId.Pgmyuv && PixelFormats.Get(par.PixelFormat).NbComponents == 3 && par.PixelFormat is not (PixelFormat.Gbrpf32le or PixelFormat.Rgb24 or PixelFormat.Rgb48le))
        {
            if ((par.Width & 1) != 0) return false;
            h = par.Height * 2;
            if (h % 3 != 0) return false;
            par.Height = h / 3;
        }
        return true;
    }

    private static bool TryFloat(ReadOnlySpan<byte> s, out float v)
    {
        // sscanf("%f") accepts the longest numeric prefix
        for (int n = s.Length; n > 0; n--)
            if (float.TryParse(s[..n], NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return true;
        v = 0;
        return false;
    }
}

internal sealed class PnmDecoder(CodecParameters par, CodecOptions o) : ImageDecoder(par, o)
{
    protected override bool DecodeImage(Packet pkt, Frame f)
    {
        ReadOnlySpan<byte> data = pkt.Data;
        var hd = new PnmHeader(data);
        if (!hd.TryParse(Par)) throw SharpFFException.InvalidData("invalid PNM header");
        data = data[hd.Position..];
        int w = Par.Width, h = Par.Height, max = hd.MaxVal;
        if ((long)w * h / 8 > data.Length) throw SharpFFException.InvalidData("PNM data too short");
        ImageUtil.GetBuffer(f, Par, Pictures);
        Par.BitsPerRawSample = MathUtil.Log2((uint)max) + 1;
        switch (Par.PixelFormat)
        {
            case PixelFormat.Rgba64le: Read(data, f, w * 8, 4, hd, max < 65535 ? 2 : 0); break;
            case PixelFormat.Rgb48le: Read(data, f, w * 6, 3, hd, max < 65535 ? 2 : 0); break;
            case PixelFormat.Rgba: Read(data, f, w * 4, 4, hd, 0); break;
            case PixelFormat.Rgb24: Read(data, f, w * 3, 3, hd, max < 255 ? 1 : 0); break;
            case PixelFormat.Gray: Read(data, f, w, 1, hd, max < 255 ? 1 : 0); break;
            case PixelFormat.Ya8: Read(data, f, w * 2, 2, hd, 0); break;
            case PixelFormat.Gray16le: Read(data, f, w * 2, 1, hd, max < 65535 ? 2 : 0); break;
            case PixelFormat.Ya16le: Read(data, f, w * 4, 2, hd, max < 65535 ? 2 : 0); break;
            case PixelFormat.Monow or PixelFormat.Monob: Read(data, f, (w + 7) >> 3, 1, hd, 0); break;
            case PixelFormat.Yuv420p or PixelFormat.Yuv420p9le or PixelFormat.Yuv420p10le or PixelFormat.Yuv420p16le:
                int n = max >= 256 ? w * 2 : w;
                int upgrade = Par.PixelFormat == PixelFormat.Yuv420p16le ? 2 : 0;
                if ((long)n * h * 3 / 2 > data.Length) throw SharpFFException.InvalidData("PNM data too short");
                for (int y = 0; y < h; y++) { Convert(data[..n], f.Row(0, y, n), max, upgrade); data = data[n..]; }
                n >>= 1;
                for (int y = 0; y < h >> 1; y++)
                    for (int p = 1; p <= 2; p++) { Convert(data[..n], f.Row(p, y, n), max, upgrade); data = data[n..]; }
                break;
            case PixelFormat.Gbrpf32le: ReadFloat(data, f, 3, hd); break;
            case PixelFormat.Grayf32le: ReadFloat(data, f, 1, hd); break;
            default: throw SharpFFException.InvalidArgument("unsupported PNM format");
        }
        return true;
    }

    private static void Convert(ReadOnlySpan<byte> src, Span<byte> dst, int max, int upgrade)
    {
        if (upgrade == 0)
        {
            if (max <= 255) src.CopyTo(dst); else ImageUtil.Swap16(src, dst, src.Length >> 1);
        }
        else if (upgrade == 1)
        {
            uint f = (uint)((255 * 128 + max / 2) / max);
            for (int i = 0; i < src.Length; i++) dst[i] = (byte)((src[i] * f + 64) >> 7);
        }
        else
        {
            uint f = (uint)((65535 * 32768u + (uint)(max / 2)) / (uint)max);
            for (int i = 0; i + 1 < src.Length; i += 2)
                BinaryPrimitives.WriteUInt16LittleEndian(dst[i..], (ushort)((BinaryPrimitives.ReadUInt16BigEndian(src[i..]) * f + 16384) >> 15));
        }
    }

    private static void Read(ReadOnlySpan<byte> data, Frame f, int n, int components, in PnmHeader hd, int upgrade)
    {
        bool mono = f.PixelFormat is PixelFormat.Monow or PixelFormat.Monob;
        int max = hd.MaxVal;
        if ((long)n * f.Height > data.Length) throw SharpFFException.InvalidData("PNM data too short");
        if (hd.Type >= 4 && !(mono && hd.Type == 7))
        {
            for (int y = 0; y < f.Height; y++) { Convert(data[..n], f.Row(0, y, n), max, upgrade); data = data[n..]; }
            return;
        }
        bool wide = PixelFormats.Get(f.PixelFormat).Comp[0].Depth == 16;
        int pos = 0;
        for (int y = 0; y < f.Height; y++)
        {
            var row = f.Row(0, y, n);
            if (mono) row.Clear();
            for (int j = 0; j < f.Width * components; j++)
            {
                if (hd.Type < 4) while (pos < data.Length && data[pos] is < (byte)'0' or > (byte)'9') pos++;
                if (pos >= data.Length) throw SharpFFException.InvalidData("PNM data too short");
                uint v = 0;
                if (mono)
                {
                    if ((data[pos++] & 1) != 0) row[j >> 3] |= (byte)(0x80 >> (j & 7));
                    continue;
                }
                uint c = 0;
                for (int k = 0; k < 6 && c <= 9; k++)
                {
                    v = 10 * v + c;
                    c = (uint)((pos < data.Length ? data[pos] : 0) - '0');
                    pos++;
                }
                if (v > max) throw SharpFFException.InvalidData($"value {v} larger than maxval {max}");
                uint r = ((wide ? 65535u : 255u) * v + (uint)(max >> 1)) / (uint)max;
                if (wide) BinaryPrimitives.WriteUInt16LittleEndian(row[(2 * j)..], (ushort)r); else row[j] = (byte)r;
            }
        }
    }

    /// <summary>PFM/PHM rows are stored bottom to top.</summary>
    private static void ReadFloat(ReadOnlySpan<byte> data, Frame f, int components, in PnmHeader hd)
    {
        int bytes = hd.Half ? 2 : 4, step = bytes * components, w = f.Width;
        if ((long)w * f.Height * step > data.Length) throw SharpFFException.InvalidData("PNM data too short");
        float scale = 1f / hd.Scale;
        for (int y = f.Height - 1; y >= 0; y--)
        {
            for (int c = 0; c < components; c++)
            {
                int plane = components == 1 ? 0 : c == 0 ? 2 : c - 1;
                var row = f.Row(plane, y, w * 4);
                var s = data[(c * bytes)..];
                for (int x = 0; x < w; x++)
                {
                    var e = s.Slice(x * step, bytes);
                    float v = hd.Half
                        ? (float)(hd.LittleEndian ? BinaryPrimitives.ReadHalfLittleEndian(e) : BinaryPrimitives.ReadHalfBigEndian(e))
                        : hd.LittleEndian ? BinaryPrimitives.ReadSingleLittleEndian(e) : BinaryPrimitives.ReadSingleBigEndian(e);
                    BinaryPrimitives.WriteSingleLittleEndian(row.Slice(x * 4, 4), v * scale);
                }
            }
            data = data[(w * step)..];
        }
    }
}

/// <summary>pbm, pgm, pgmyuv, ppm, pfm; pam (libavcodec/pamenc.c).</summary>
internal sealed class PnmEncoder(CodecParameters par, Rational tb, CodecOptions o) : Encoder(par, tb, o)
{
    protected override void Encode(Frame f)
    {
        var pkt = NewPacket();
        int w = f.Width, h = f.Height;
        var dst = pkt.Alloc((f.PixelFormat == PixelFormat.Monob ? checked(w * h) : PixelFormats.GetBufferSize(f.PixelFormat, w, h)) + 200);
        var wr = new ByteWriter(dst);
        if (Par.CodecId == CodecId.Pam) Pam(ref wr, f); else Pnm(ref wr, f, Par.CodecId == CodecId.Phm);
        pkt.Shrink(wr.Position);
        (pkt.Pts, pkt.Dts, pkt.Duration, pkt.Flags) = (f.Pts, f.Pts, f.Duration, PacketFlags.Key);
        Output(pkt);
    }

    private static void Text(ref ByteWriter w, string s) => w.Position += Encoding.ASCII.GetBytes(s, w.Rest);

    private static void Rows(ref ByteWriter w, Frame f, int n)
    {
        for (int y = 0; y < f.Height; y++) w.Write(f.Row(0, y, n));
    }

    private static void Pam(ref ByteWriter wr, Frame f)
    {
        int w = f.Width;
        var (n, depth, max, tuple) = f.PixelFormat switch
        {
            PixelFormat.Monob => (w, 1, 1, "BLACKANDWHITE"),
            PixelFormat.Gray => (w, 1, 255, "GRAYSCALE"),
            PixelFormat.Gray16be => (w * 2, 1, 65535, "GRAYSCALE"),
            PixelFormat.Ya8 => (w * 2, 2, 255, "GRAYSCALE_ALPHA"),
            PixelFormat.Ya16be => (w * 4, 2, 65535, "GRAYSCALE_ALPHA"),
            PixelFormat.Rgb24 => (w * 3, 3, 255, "RGB"),
            PixelFormat.Rgba => (w * 4, 4, 255, "RGB_ALPHA"),
            PixelFormat.Rgb48be => (w * 6, 3, 65535, "RGB"),
            PixelFormat.Rgba64be => (w * 8, 4, 65535, "RGB_ALPHA"),
            _ => throw SharpFFException.InvalidArgument("unsupported PAM format"),
        };
        Text(ref wr, $"P7\nWIDTH {w}\nHEIGHT {f.Height}\nDEPTH {depth}\nMAXVAL {max}\nTUPLTYPE {tuple}\nENDHDR\n");
        if (f.PixelFormat != PixelFormat.Monob) { Rows(ref wr, f, n); return; }
        for (int y = 0; y < f.Height; y++)
        {
            var row = f.Row(0, y, (w + 7) >> 3);
            for (int x = 0; x < w; x++) wr.U8(row[x >> 3] >> (7 - (x & 7)) & 1);
        }
    }

    private static void Pnm(ref ByteWriter wr, Frame f, bool half)
    {
        int w = f.Width, h = f.Height, h1 = h, n;
        char c;
        bool planar = false, isFloat = false;
        switch (f.PixelFormat)
        {
            case PixelFormat.Monow: (c, n) = ('4', (w + 7) >> 3); break;
            case PixelFormat.Gray: (c, n) = ('5', w); break;
            case PixelFormat.Gray16be: (c, n) = ('5', w * 2); break;
            case PixelFormat.Rgb24: (c, n) = ('6', w * 3); break;
            case PixelFormat.Rgb48be: (c, n) = ('6', w * 6); break;
            case PixelFormat.Yuv420p:
                if (((w | h) & 1) != 0) throw SharpFFException.InvalidArgument("pgmyuv needs even width and height");
                (c, n, h1, planar) = ('5', w, h * 3 / 2, true);
                break;
            case PixelFormat.Yuv420p16be: (c, n, h1, planar) = ('5', w * 2, h * 3 / 2, true); break;
            case PixelFormat.Gbrpf32be or PixelFormat.Gbrpf32le: (c, n, isFloat) = (half ? 'H' : 'F', w * 4, true); break;
            case PixelFormat.Grayf32be or PixelFormat.Grayf32le: (c, n, isFloat) = (half ? 'h' : 'f', w * 4, true); break;
            default: throw SharpFFException.InvalidArgument("unsupported PNM format");
        }
        Text(ref wr, $"P{c}\n{w} {h1}\n");
        if (isFloat) Text(ref wr, f.PixelFormat is PixelFormat.Gbrpf32be or PixelFormat.Grayf32be ? "1.000000\n" : "-1.000000\n");
        else if (f.PixelFormat != PixelFormat.Monow) Text(ref wr, $"{(1 << PixelFormats.Get(f.PixelFormat).Comp[0].Depth) - 1}\n");
        if (half)
        {
            for (int y = 0; y < h; y++) // unlike pfm not flipped, as in C
                if (c == 'H') HalfRow(f.Row(2, y, n), f.Row(0, y, n), f.Row(1, y, n), Take(ref wr, n / 2 * 3));
                else HalfRow(f.Row(0, y, n), Take(ref wr, n / 2));
            return;
        }
        if (c == 'F')
        {
            for (int y = h - 1; y >= 0; y--) FloatRow(f.Row(2, y, n), f.Row(0, y, n), f.Row(1, y, n), Take(ref wr, n * 3));
            return;
        }
        if (c == 'f')
        {
            for (int y = h - 1; y >= 0; y--) wr.Write(f.Row(0, y, n));
            return;
        }
        Rows(ref wr, f, n);
        if (!planar) return;
        n >>= 1;
        for (int y = 0; y < h >> 1; y++)
        {
            wr.Write(f.Row(1, y, n));
            wr.Write(f.Row(2, y, n));
        }
    }

    private static Span<byte> Take(ref ByteWriter w, int n)
    {
        var s = w.Rest[..n];
        w.Position += n;
        return s;
    }

    /// <summary>Three planes of 32 bit samples to one.</summary>
    private static void FloatRow(ReadOnlySpan<byte> r, ReadOnlySpan<byte> g, ReadOnlySpan<byte> b, Span<byte> d)
    {
        while (r.Length >= 16 && g.Length >= 16 && b.Length >= 16 && d.Length >= 48)
        {
            Vector128<uint> vr = Vector128.Create(r[..16]).AsUInt32(), vg = Vector128.Create(g[..16]).AsUInt32(), vb = Vector128.Create(b[..16]).AsUInt32();
            const uint no = uint.MaxValue;
            (Vector128.Shuffle(vr, Vector128.Create(0u, no, no, 1)) | Vector128.Shuffle(vg, Vector128.Create(no, 0u, no, no)) | Vector128.Shuffle(vb, Vector128.Create(no, no, 0u, no))).AsByte().CopyTo(d);
            (Vector128.Shuffle(vr, Vector128.Create(no, no, 2u, no)) | Vector128.Shuffle(vg, Vector128.Create(1u, no, no, 2)) | Vector128.Shuffle(vb, Vector128.Create(no, 1u, no, no))).AsByte().CopyTo(d[16..]);
            (Vector128.Shuffle(vr, Vector128.Create(no, 3u, no, no)) | Vector128.Shuffle(vg, Vector128.Create(no, no, 3u, no)) | Vector128.Shuffle(vb, Vector128.Create(2u, no, no, 3))).AsByte().CopyTo(d[32..]);
            r = r[16..];
            g = g[16..];
            b = b[16..];
            d = d[48..];
        }
        for (int x = 0; x < r.Length; x += 4)
        {
            r.Slice(x, 4).CopyTo(d[(3 * x)..]);
            g.Slice(x, 4).CopyTo(d[(3 * x + 4)..]);
            b.Slice(x, 4).CopyTo(d[(3 * x + 8)..]);
        }
    }

    private static void HalfRow(ReadOnlySpan<byte> r, ReadOnlySpan<byte> g, ReadOnlySpan<byte> b, Span<byte> d)
    {
        while (r.Length >= 32 && g.Length >= 32 && b.Length >= 32 && d.Length >= 48)
        {
            Vector128<ushort> vr = ToHalf(r), vg = ToHalf(g), vb = ToHalf(b);
            const ushort no = ushort.MaxValue;
            (Vector128.Shuffle(vr, Vector128.Create(0, no, no, 1, no, no, 2, no)) | Vector128.Shuffle(vg, Vector128.Create(no, 0, no, no, 1, no, no, 2)) | Vector128.Shuffle(vb, Vector128.Create(no, no, 0, no, no, 1, no, no))).AsByte().CopyTo(d);
            (Vector128.Shuffle(vr, Vector128.Create(no, 3, no, no, 4, no, no, 5)) | Vector128.Shuffle(vg, Vector128.Create(no, no, 3, no, no, 4, no, no)) | Vector128.Shuffle(vb, Vector128.Create(2, no, no, 3, no, no, 4, no))).AsByte().CopyTo(d[16..]);
            (Vector128.Shuffle(vr, Vector128.Create(no, no, 6, no, no, 7, no, no)) | Vector128.Shuffle(vg, Vector128.Create(5, no, no, 6, no, no, 7, no)) | Vector128.Shuffle(vb, Vector128.Create(no, 5, no, no, 6, no, no, 7))).AsByte().CopyTo(d[32..]);
            r = r[32..];
            g = g[32..];
            b = b[32..];
            d = d[48..];
        }
        for (int x = 0; x < r.Length; x += 4)
        {
            Half(r, x, d, 3 * x / 2);
            Half(g, x, d, 3 * x / 2 + 2);
            Half(b, x, d, 3 * x / 2 + 4);
        }
    }

    private static void HalfRow(ReadOnlySpan<byte> s, Span<byte> d)
    {
        for (; s.Length >= 32 && d.Length >= 16; s = s[32..], d = d[16..]) ToHalf(s).AsByte().CopyTo(d);
        for (int x = 0; x < s.Length; x += 4) Half(s, x, d, x / 2);
    }

    private static void Half(ReadOnlySpan<byte> s, int from, Span<byte> d, int to) =>
        BinaryPrimitives.WriteUInt16LittleEndian(d[to..], (ushort)ToHalf(BinaryPrimitives.ReadUInt32LittleEndian(s[from..])));

    /// <summary>float2half: truncates.</summary>
    private static int ToHalf(uint f)
    {
        int e = (int)(f >> 23 & 0xFF) - 127, sign = (int)(f >> 16 & 0x8000), m = (int)(f & 0x7FFFFF);
        return sign | (e < -24 ? 0 : e < -14 ? (0x400 >> (-e - 14)) + (m >> (-e - 1)) : e <= 15 ? (e + 15 << 10) + (m >> 13) : e < 128 ? 0x7C00 : 0x7C00 + (m >> 13));
    }

    /// <summary>The same for 8 samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> ToHalf(ReadOnlySpan<byte> s) => Vector128.Narrow(FourToHalf(s[..16]), FourToHalf(s.Slice(16, 16)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> FourToHalf(ReadOnlySpan<byte> s)
    {
        var f = Vector128.Create(s).AsInt32();
        var a = f & Vector128.Create(0x7FFFFFFF);
        var normal = (a >> 13) - Vector128.Create(112 << 10);
        // Infinity for everything from 2^16 on, but NaN keeps its upper bits
        var large = Vector128.ConditionalSelect(Vector128.GreaterThan(a, Vector128.Create(0x7F800000)), (a >> 13) - Vector128.Create(224 << 10), Vector128.Create(0x7C00));
        // Below 2^-14 the result is a number of steps of 2^-24
        var small = Vector128.ConvertToInt32Native(Vector128.Min(a, Vector128.Create(0x38800000)).AsSingle() * Vector128.Create(16777216f));
        var h = Vector128.ConditionalSelect(Vector128.LessThan(a, Vector128.Create(0x38800000)), small, normal);
        h = Vector128.ConditionalSelect(Vector128.GreaterThanOrEqual(a, Vector128.Create(0x47800000)), large, h);
        return (h | f >>> 16 & Vector128.Create(0x8000)).AsUInt32();
    }
}
