// Port of libavcodec/utvideoenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessVideo;

/// <summary>Ut Video encoder (8 bit, progressive).</summary>
public sealed class UtVideoEncoder : Encoder
{
    private const int PredNone = 0, PredMedian = 3;

    private readonly PixFmtDescriptor _desc;
    private readonly int _pred, _slices;
    private readonly byte[] _plane, _bits, _len = new byte[256];
    private readonly byte[][] _rows = new byte[2][];
    private readonly ulong[] _counts = new ulong[256], _codes = new ulong[256];
    private readonly HuffmanLengths _huffman = new(256);
    private byte[] _out;

    internal static readonly PixelFormat[] Formats = [PixelFormat.Gbrp, PixelFormat.Gbrap, PixelFormat.Yuv422p, PixelFormat.Yuv420p, PixelFormat.Yuv444p];

    public UtVideoEncoder(CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o)
    {
        int w = Par.Width, h = Par.Height;
        Par.CodecId = CodecId.Utvideo;
        if (Par.BitRate == 0) Par.BitRate = 200000;
        _desc = PixelFormats.Get(Par.PixelFormat);
        _pred = o.GetValueOrDefault("pred") switch
        {
            null or "left" or "1" => 1,
            "none" or "0" => 0,
            "median" or "3" => 3,
            "gradient" or "2" => throw SharpFFException.NotSupported("Gradient prediction is not supported."),
            var s => throw SharpFFException.InvalidArgument($"Unable to parse option value \"{s}\" for pred"),
        };
        if (_desc.Log2ChromaW != 0 && (w & 1) != 0) throw SharpFFException.InvalidData("4:2:2 video requires even width.");
        if (_desc.Log2ChromaH != 0 && (h & 1) != 0) throw SharpFFException.InvalidData("4:2:0 video requires even width and height.");
        bool hd = Par.ColorSpace == 1;
        (Par.CodecTag, uint original) = Par.PixelFormat switch
        {
            PixelFormat.Gbrp => (Bytes.Tag("ULRG"), 0x18010000u),
            PixelFormat.Gbrap => (Bytes.Tag("ULRA"), 0x18020000u),
            PixelFormat.Yuv420p => (Bytes.Tag(hd ? "ULH0" : "ULY0"), Bytes.Tag("YV12")),
            PixelFormat.Yuv422p => (Bytes.Tag(hd ? "ULH2" : "ULY2"), Bytes.Tag("YUY2")),
            _ => (Bytes.Tag(hd ? "ULH4" : "ULY4"), Bytes.Tag("YV24")),
        };
        if (Par.PixelFormat == PixelFormat.Gbrap) Par.BitsPerCodedSample = 32;
        int slices = o.GetInt("slices", 0), chromaHeight = h >> _desc.Log2ChromaH;
        if (slices is > 256 or < 0) throw SharpFFException.InvalidArgument($"Slice count {slices} is not supported in Ut Video (theoretical range is 0-256).");
        if (slices > chromaHeight) throw SharpFFException.InvalidArgument($"Slice count {slices} is larger than the subsampling-applied height {chromaHeight}.");
        _slices = slices != 0 ? slices : Math.Clamp(chromaHeight / 120, 1, 256);
        var ex = new byte[16];
        (ex[0], ex[3]) = (0xF0, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(ex.AsSpan(4), original);
        BinaryPrimitives.WriteUInt32LittleEndian(ex.AsSpan(8), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(ex.AsSpan(12), (uint)(_slices - 1) << 24 | 1);
        Par.ExtraData = ex;
        _plane = new byte[checked(w * h)];
        _bits = new byte[checked(w * h * 4 + 32)];
        _out = new byte[checked((256 + 4 * _slices + w * h) * _desc.PlaneCount + 64)];
        for (int i = 0; i < 2; i++) _rows[i] = new byte[w];
    }

    protected override void Encode(Frame f)
    {
        int pos = 0;
        for (int p = 0; p < _desc.PlaneCount; p++)
        {
            bool c = p is 1 or 2;
            pos = EncodePlane(f, p, c ? Par.Width >> _desc.Log2ChromaW : Par.Width, c ? Par.Height >> _desc.Log2ChromaH : Par.Height, pos);
        }
        Reserve(pos, 4);
        BinaryPrimitives.WriteUInt32LittleEndian(_out.AsSpan(pos), (uint)_pred << 8);
        pos += 4;
        var pkt = NewPacket();
        _out.AsSpan(0, pos).CopyTo(pkt.Alloc(pos));
        (pkt.Pts, pkt.Dts, pkt.Duration, pkt.Flags) = (f.Pts, f.Pts, f.Duration, PacketFlags.Key);
        Output(pkt);
    }

    private void Reserve(int pos, int size)
    {
        if (_out.Length - pos < size) Array.Resize(ref _out, checked(pos + size + _out.Length / 2));
    }

    /// <summary>A source row; blue and red are coded relative to green (mangle_rgb_planes).</summary>
    private ReadOnlySpan<byte> Row(Frame f, int p, int y, int w)
    {
        ReadOnlySpan<byte> src = f.Row(p, y, w);
        if (p is not (1 or 2) || !_desc.Has(PixFmtFlags.Rgb)) return src;
        ReadOnlySpan<byte> g = f.Row(0, y, w);
        var dst = _rows[y & 1].AsSpan(0, w);
        int x = 0;
        for (; x + 32 <= w; x += 32) (Vector256.Create(src.Slice(x, 32)) - Vector256.Create(g.Slice(x, 32)) - Vector256.Create((byte)0x80)).CopyTo(dst.Slice(x, 32));
        for (; x < w; x++) dst[x] = (byte)(src[x] - g[x] - 0x80);
        return dst;
    }

    private int EncodePlane(Frame f, int p, int w, int h, int pos)
    {
        int mask = _desc.Log2ChromaH != 0 && p == 0 ? ~1 : ~0, end = 0;
        for (int s = 0; s < _slices; s++)
        {
            int start = end;
            end = (int)(h * (s + 1L) / _slices) & mask;
            byte left = 0x80, leftTop = 0;
            ReadOnlySpan<byte> top = default;
            for (int y = start; y < end; y++)
            {
                var row = Row(f, p, y, w);
                var dst = _plane.AsSpan(y * w, w);
                if (_pred == PredNone) row.CopyTo(dst);
                else if (_pred == PredMedian && y > start)
                {
                    if (y == start + 1) left = 0;
                    LosslessDsp.SubMedian(dst, top, row, ref left, ref leftTop);
                }
                else
                {
                    dst[0] = (byte)(row[0] - left);
                    LosslessDsp.Sub(dst[1..], row[1..], row);
                    left = row[^1];
                }
                top = row;
            }
        }

        var plane = _plane.AsSpan(0, w * h);
        CountUsage(plane, _counts);
        Reserve(pos, 256 + 4 * _slices);
        int symbol = 0;
        while (_counts[symbol] == 0) symbol++;
        if (_counts[symbol] == (ulong)plane.Length)
        {   // a single symbol: length 0 and empty slices
            var t = _out.AsSpan(pos, 256 + 4 * _slices);
            t[..256].Fill(255);
            t[symbol] = 0;
            t[256..].Clear();
            return pos + t.Length;
        }
        _huffman.Generate(_len, _counts, true);
        _len.CopyTo(_out.AsSpan(pos));
        pos += 256;
        // longer codes are to the left of the tree, symbols of the same length descend
        ulong code = 0;
        for (int l = 32; l > 0; l--)
            for (int i = 255; i >= 0; i--)
                if (_len[i] == l)
                {
                    _codes[i] = CodePacker.Entry((uint)(code >> (32 - l)), l);
                    code += 1UL << (32 - l);
                }

        int offset = 0, data = pos + 4 * _slices;
        end = 0;
        for (int s = 0; s < _slices; s++)
        {
            int start = end;
            end = (int)(h * (s + 1L) / _slices) & mask;
            var bw = new BitWriter(_bits);
            var codes = bw.BeginCodes();
            codes.Write(plane[(start * w)..(end * w)], _codes);
            bw.EndCodes(codes);
            int count = bw.Position & 31;
            if (count != 0) bw.Write(32 - count, 0);
            bw.Flush();
            int size = bw.BytesWritten;
            Reserve(data + offset, size);
            LosslessDsp.SwapWords(_bits.AsSpan(0, size), _out.AsSpan(data + offset));
            offset += size;
            BinaryPrimitives.WriteInt32LittleEndian(_out.AsSpan(pos + 4 * s), offset);
        }
        return data + offset;
    }

    /// <summary>Histogram with four interleaved counter sets, so that runs of one value do not serialise on the same counter.</summary>
    private static void CountUsage(ReadOnlySpan<byte> src, ulong[] counts)
    {
        Span<int> c = stackalloc int[1024];
        c.Clear();
        int i = 0;
        Span<int> c0 = c[..256], c1 = c.Slice(256, 256), c2 = c.Slice(512, 256), c3 = c.Slice(768, 256);
        for (; i + 8 <= src.Length; i += 8)
        {
            ulong v = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(i, 8));
            c0[(byte)v]++;
            c1[(byte)(v >> 8)]++;
            c2[(byte)(v >> 16)]++;
            c3[(byte)(v >> 24)]++;
            c0[(byte)(v >> 32)]++;
            c1[(byte)(v >> 40)]++;
            c2[(byte)(v >> 48)]++;
            c3[(byte)(v >> 56)]++;
        }
        for (; i < src.Length; i++) c[src[i]]++;
        for (i = 0; i < 256; i++) counts[i] = (ulong)((long)c[i] + c[256 + i] + c[512 + i] + c[768 + i]);
    }
}
