// Port of libavcodec/ljpegenc.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.MpegEncode;

/// <summary>Lossless JPEG with Huffman coded prediction errors.</summary>
internal sealed class LjpegEncoder : Encoder
{
    private readonly JpegEncTable[] _tables = JpegEncTable.Defaults();
    private readonly int[] _h, _v;
    private readonly int _pred;
    private readonly bool _rgb, _alpha;
    private readonly ushort[] _line;
    private byte[] _buf = new byte[1 << 16];

    public static readonly PixelFormat[] Formats =
    [
        PixelFormat.Bgr24, PixelFormat.Bgra, PixelFormat.Bgr0, PixelFormat.Yuvj420p, PixelFormat.Yuvj444p, PixelFormat.Yuvj422p,
        PixelFormat.Yuv420p, PixelFormat.Yuv444p, PixelFormat.Yuv422p,
    ];

    public LjpegEncoder(CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o)
    {
        var r = new OptionReader(o);
        JpegEnc.CheckFormat(par, r.Int("strict", 0, int.MinValue, int.MaxValue, ("very", 2), ("strict", 1), ("normal", 0), ("unofficial", -1), ("experimental", -2)));
        _pred = r.Int("pred", 1, 1, 3, ("left", 1), ("plane", 2), ("median", 3));
        (_h, _v) = JpegEnc.Sampling(par);
        _alpha = par.PixelFormat == PixelFormat.Bgra;
        _rgb = _alpha || par.PixelFormat is PixelFormat.Bgr24 or PixelFormat.Bgr0;
        _line = new ushort[4 * (par.Width + 1)];
    }

    private static int Predict(int topLeft, int top, int left, int predictor) => predictor switch { 1 => left, 2 => top, _ => topLeft };

    protected override void Encode(Frame f)
    {
        int w = Par.Width, h = Par.Height;
        if (f.Width != w || f.Height != h || f.PixelFormat != Par.PixelFormat) throw SharpFFException.InvalidArgument("ljpeg: the frame geometry changed");
        byte[]? icc = JpegEnc.Icc(f.SideData);
        int mbW = (w + _h[0] - 1) / _h[0], mbH = (h + _v[0] - 1) / _v[0];
        long size = 16384L + (icc == null ? 0 : icc.Length + icc.Length / 1024 + 64) + (_rgb ? (long)w * h * (_alpha ? 4 : 3) * 4 : (long)mbW * mbH * 12 * _h[0] * _v[0]);
        size += size / 2; // escaped bytes
        if (size > int.MaxValue / 8) throw SharpFFException.InvalidArgument("frame too large");
        if (_buf.Length < size) _buf = new byte[size];
        var pb = new PutBits(_buf, 0, _buf.Length);
        JpegEnc.PictureHeader(ref pb, Par, new() { Tables = _tables, Icc = icc, Predictor = _pred });
        int start = pb.Bytes;
        if (_rgb) EncodeBgr(ref pb, f, w, h);
        else
            for (int y = 0; y < mbH; y++) EncodeRow(ref pb, f, y, mbW);
        JpegEnc.Escape(ref pb, start, JpegEnc.EscapeCount(ref pb, start));
        pb.Put(16, 0xFFD9);
        pb.Flush();
        var pkt = NewPacket();
        pkt.CopyFrom(_buf.AsSpan(0, pb.Pos));
        (pkt.Pts, pkt.Dts, pkt.Duration, pkt.Flags) = (f.Pts, f.Pts, f.Duration, PacketFlags.Key);
        Output(pkt);
    }

    private void EncodeBgr(ref PutBits pb, Frame f, int w, int h)
    {
        int step = Par.PixelFormat == PixelFormat.Bgr24 ? 3 : 4, n = _alpha ? 4 : 3;
        var buffer = _line.AsSpan(0, 4 * (w + 1));
        buffer[..4].Fill(256);
        Span<int> left = stackalloc int[4], top = stackalloc int[4], topLeft = stackalloc int[4];
        ReadOnlySpan<uint> luma = _tables[0].Codes, chroma = _tables[1].Codes;
        for (int y = 0; y < h; y++)
        {
            int predictor = y != 0 ? _pred : 1;
            var row = f.Row(0, y, w * step);
            for (int i = 0; i < 4; i++) top[i] = left[i] = topLeft[i] = buffer[i];
            for (int x = 0; x < w; x++)
            {
                var cur = buffer.Slice(4 * x, 8);
                int b = row[step * x], g = row[step * x + 1], r = row[step * x + 2];
                (cur[0], cur[1], cur[2]) = ((ushort)(b + 2 * g + r >> 2), (ushort)(b - g + 256), (ushort)(r - g + 256));
                if (_alpha) cur[3] = row[step * x + 3];
                for (int i = 0; i < n; i++)
                {
                    int pred = Predict(topLeft[i], top[i], left[i], predictor);
                    topLeft[i] = top[i];
                    top[i] = cur[4 + i];
                    left[i] = cur[i];
                    JpegEnc.EncodeDc(ref pb, (left[i] - pred + 256 & 0x1FF) - 256, i is 0 or 3 ? luma : chroma);
                }
            }
        }
    }

    /// <summary>ljpeg_encode_yuv_mb for a row. Samples right of or below the picture repeat its last ones (C codes what its buffer holds there).</summary>
    private void EncodeRow(ref PutBits pb, Frame f, int mbY, int mbW)
    {
        for (int mbX = 0; mbX < mbW; mbX++)
            for (int i = 0; i < 3; i++)
            {
                int hs = _h[i], vs = _v[i], w = _h[i] == _h[0] ? Par.Width : (Par.Width + 1) / 2, h = _v[i] == _v[0] ? Par.Height : (Par.Height + 1) / 2, stride = f.Stride(i);
                var d = f.Data(i);
                ReadOnlySpan<uint> codes = _tables[i == 0 ? 0 : 1].Codes;
                for (int y = vs * mbY; y < vs * (mbY + 1); y++)
                {
                    int row = Math.Min(y, h - 1) * stride, above = Math.Min(Math.Max(y - 1, 0), h - 1) * stride;
                    for (int x = hs * mbX; x < hs * (mbX + 1); x++)
                    {
                        int at = Math.Min(x, w - 1), before = Math.Min(Math.Max(x - 1, 0), w - 1);
                        int pred = y == 0 ? x == 0 ? 128 : d[row + before] : x == 0 ? d[above] : Predict(d[above + before], d[above + at], d[row + before], _pred);
                        JpegEnc.EncodeDc(ref pb, d[row + at] - pred, codes);
                    }
                }
            }
    }
}
