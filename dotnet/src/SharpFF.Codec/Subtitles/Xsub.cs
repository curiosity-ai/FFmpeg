// Port of libavcodec/xsubdec.c and xsubenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using SharpFF.Util;

namespace SharpFF.Codec.Subtitles;

/// <summary>DivX subtitles.</summary>
internal sealed class XsubDecoder(CodecParameters par, CodecOptions o) : SubtitleDecoder(par, o)
{
    private static long ParseTime(ReadOnlySpan<byte> s, long packetTime)
    {
        ReadOnlySpan<byte> offsets = [0, 1, 3, 4, 6, 7, 9, 10, 11], factors = [10, 6, 10, 6, 10, 10, 10, 10, 1];
        if (s[2] != ':' || s[5] != ':' || s[8] != '.') return FFConst.NoPts;
        long ms = 0;
        for (int i = 0; i < offsets.Length; i++)
        {
            int c = s[offsets[i]] - '0';
            if ((uint)c > 9) return FFConst.NoPts;
            ms = (ms + c) * factors[i];
        }
        return ms - packetTime;
    }

    protected override bool Decode(Packet pkt, Subtitle sub)
    {
        ReadOnlySpan<byte> s = pkt.Data;
        bool hasAlpha = Par.CodecTag == Bytes.Tag("DXSA");
        if (s.Length < 27 + 7 * 2 + 4 * (hasAlpha ? 4 : 3)) throw SharpFFException.InvalidData($"coded frame size {s.Length} too small");
        if (s[0] != '[' || s[13] != '-' || s[26] != ']') throw SharpFFException.InvalidData("invalid time code");
        long time = pkt.Pts == FFConst.NoPts ? 0 : MathUtil.RescaleQ(pkt.Pts, new(1, FFConst.TimeBase), new(1, 1000));
        long start = ParseTime(s[1..], time), end = ParseTime(s[14..], time);
        if (start != (uint)start || end != (uint)end) throw SharpFFException.InvalidData("time code not representable in 32bit");
        (sub.StartDisplayTime, sub.EndDisplayTime) = ((uint)start, (uint)end);
        s = s[27..];
        int U16(ReadOnlySpan<byte> p, int i) => BinaryPrimitives.ReadUInt16LittleEndian(p[(i * 2)..]);
        int w = U16(s, 0), h = U16(s, 1), x = U16(s, 2), y = U16(s, 3);
        if (!BitmapPalette.ValidSize(w, h)) throw SharpFFException.InvalidData($"xsub: invalid dimensions {w}x{h}");
        s = s[14..];
        if (s.Length < h + 3 * 4) throw SharpFFException.InvalidData("xsub: not enough data");
        var r = new SubtitleRect { Type = SubtitleType.Bitmap, X = x, Y = y, W = w, H = h, NbColors = 4, Data = new byte[w * h], Palette = new uint[256] };
        for (int i = 0; i < 4; i++)
            r.Palette[i] = (uint)(s[i * 3] << 16 | s[i * 3 + 1] << 8 | s[i * 3 + 2]) | (hasAlpha ? (uint)s.At(12 + i) << 24 : i == 0 ? 0 : 0xff000000);
        var br = new BitReader(s.From(hasAlpha ? 16 : 12));
        for (int i = 0; i < h; i++)
        {
            int half = (h + 1) / 2;
            var row = r.Data.AsSpan((i < half ? i * 2 : (i - half) * 2 + 1) * w, w);
            for (int k = 0; k < w;)
            {
                int run = (int)br.Read(14 - 4 * (BitOperations.Log2(br.Peek(8)) >> 1));
                byte color = (byte)br.Read(2);
                run = run == 0 ? w - k : Math.Min(run, w - k); // 0 is to the end of the row
                row.Slice(k, run).Fill(color);
                k += run;
            }
            br.AlignToByte();
        }
        sub.Rects.Add(r);
        return true;
    }
}

internal sealed class XsubEncoder : SubtitleEncoder
{
    private readonly byte[] _out = new byte[MaxSize];

    public XsubEncoder(CodecParameters par) : base(par)
    {
        if (par.CodecTag == 0) par.CodecTag = Bytes.Tag("DXSB");
        par.BitsPerCodedSample = 4;
    }

    private static void PutRun(ref BitWriter pb, int len, int color)
    {
        if (len <= 255) pb.Write(2 + (BitOperations.Log2((uint)len) >> 1 << 2), (uint)len);
        else pb.Write(14, 0);
        pb.Write(2, (uint)color);
    }

    private static void EncodeRle(ref BitWriter pb, ReadOnlySpan<byte> bitmap, int w, int h)
    {
        for (int y = 0; y < h; y++)
        {
            var row = bitmap.Slice(y * 2 * w, w);
            int color = 0;
            for (int x = 0; x < w;)
            {
                if (pb.BitsLeft / 8 < 7) throw TooSmall;
                color = row[x] & 3;
                int end = x + 1;
                while (end < w && (row[end] & 3) == color) end++;
                int len = end - x;
                // runs of more than 255 are only possible up to the end of the row
                len = end == w && color == 0 ? len + (w & 1) : Math.Min(len, 255);
                PutRun(ref pb, len, color);
                x += len;
            }
            if (color != 0 && (w & 1) != 0) PutRun(ref pb, 1, 0);
            pb.AlignToByte();
        }
    }

    public override ReadOnlySpan<byte> Encode(Subtitle sub)
    {
        ulong start = (ulong)(sub.Pts / 1000), end = start + sub.EndDisplayTime - sub.StartDisplayTime;
        if (sub.Rects.Count == 0) throw SharpFFException.InvalidArgument("No subtitle rectangle to encode.");
        if (sub.Rects.Count > 1) Log.Warn($"Only single rects supported ({sub.Rects.Count} in subtitle.)");
        var r = sub.Rects[0];
        if (r.Data.Length == 0 || r.Palette.Length == 0) throw SharpFFException.InvalidArgument("No subtitle bitmap available.");
        if (r.NbColors > 4) Log.Warn($"No more than 4 subtitle colors supported ({r.NbColors} found.)");
        if (r.Palette[0] >> 24 != 0) Log.Warn("Color index 0 is not transparent. Transparency will be messed up.");
        if (start / 3600000 > 99 || end / 3600000 > 99) throw SharpFFException.InvalidArgument("Time code >= 100 hours.");
        var head = new ByteBuilder(64).Append((byte)'[');
        Time(head, start).Append((byte)'-');
        Time(head, end).Append((byte)']');
        head.Span.CopyTo(_out);
        int w = r.W + 1 & ~1, h = r.H + 1 & ~1;
        var d = _out.AsSpan(27);
        ReadOnlySpan<int> fields = [w, h, r.X, r.Y, r.X + w - 1, r.Y + h - 1];
        for (int i = 0; i < 6; i++) BinaryPrimitives.WriteUInt16LittleEndian(d[(i * 2)..], (ushort)fields[i]);
        for (int i = 0; i < 4; i++) (d[14 + i * 3], d[15 + i * 3], d[16 + i * 3]) = ((byte)(r.Palette[i] >> 16), (byte)(r.Palette[i] >> 8), (byte)r.Palette[i]);
        var pb = new BitWriter(d[26..^2]);
        EncodeRle(ref pb, r.Data, r.W, (r.H + 1) >> 1);
        BinaryPrimitives.WriteUInt16LittleEndian(d[12..], (ushort)(pb.Position + 7 >> 3)); // length of the first field
        EncodeRle(ref pb, r.H > 1 ? r.Data.AsSpan(r.W) : default, r.W, r.H >> 1);
        if ((r.H & 1) != 0) PutRun(ref pb, r.W, 0);
        int size = 27 + 26 + (pb.Position + 7 >> 3);
        pb.Flush();
        return _out.AsSpan(0, size);
    }

    private static ByteBuilder Time(ByteBuilder b, ulong ms) => b.Append($"{ms / 3600000:02}:{ms / 60000 % 60:02}:{ms / 1000 % 60:02}.{ms % 1000:03}");
}
