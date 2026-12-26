// Port of libavfilter/vf_codecview.c (LGPL-2.1-or-later). The reader of the quantiser table, qp_table.c of FFmpeg (GPL), is written anew
// from libavutil/video_enc_params.h; the scale of each codec was measured with the ffmpeg program.
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

/// <summary>The quantiser of each macroblock, read from the side data of a frame.</summary>
internal readonly ref struct EncodingParameterView
{
    private const int HeaderSize = 28, H264 = 1, Mpeg2 = 2;
    private readonly ReadOnlySpan<byte> _data;
    private readonly int _type, _base;
    private readonly long _offset, _size;

    /// <summary>Empty when the frame has no table.</summary>
    public bool HasValue => !_data.IsEmpty;
    public readonly int Stride;

    public EncodingParameterView(Frame f)
    {
        if (Find(f, VideoEncodingParameters.SideDataType) is not { Length: >= HeaderSize + 4 } d) return;
        int blocks = BinaryPrimitives.ReadInt32LittleEndian(d);
        _type = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(24));
        if (blocks == 0) return;
        Stride = f.Width + 15 >> 4;
        if (_type is not (H264 or Mpeg2) || blocks != Stride * (f.Height + 15 >> 4)) throw new SharpFFException(ErrorCode.NotSupported, "codecview: the quantisers of this codec are not stored per macroblock");
        (_offset, _size) = (BinaryPrimitives.ReadInt64LittleEndian(d.AsSpan(8)), BinaryPrimitives.ReadInt64LittleEndian(d.AsSpan(16)));
        _base = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(HeaderSize));
        _data = d;
    }

    public static byte[]? Find(Frame f, int type)
    {
        if (f.SideData is { } list) foreach (var s in list) if (s.Type == type) return s.Data;
        return null;
    }

    /// <summary>The quantiser: qscale of MPEG-1 to 4 (1 to 31, stored doubled), QP of H.264 (0 to 51).</summary>
    public int this[int block]
    {
        get
        {
            int q = _base + BinaryPrimitives.ReadInt32LittleEndian(_data.Slice((int)(_offset + block * _size) + 16, 4));
            return _type == Mpeg2 ? q >> 1 : q;
        }
    }
}

/// <summary>Draws quantisers, block borders and motion vectors into the picture.</summary>
internal sealed class CodecViewFilter : VideoFilter
{
    private const int Forward = 1, Backward = 2, MotionVectors = 8, VectorSize = 40, Colour = 100;

    private int _mv, _mvType, _frameType;
    private bool _qp, _block;

    protected internal override void QueryFormats() => SetFormats((int)PixelFormat.Yuv420p);

    protected internal override void Init() =>
        (_mv, _mvType, _frameType, _qp, _block) = (Options.I("mv"), Options.I("mv_type"), Options.I("frame_type"), Options.B("qp"), Options.B("block"));

    protected override void OnFrame(int pad, Frame f)
    {
        if (_qp) DrawQuantisers(f);
        if (_block && EncodingParameterView.Find(f, VideoEncodingParameters.SideDataType) is { } blocks) DrawBlocks(f, blocks);
        if ((_mv | _mvType) != 0 && EncodingParameterView.Find(f, MotionVectors) is { } vectors) DrawVectors(f, vectors);
        Send(0, f);
    }

    private static void DrawQuantisers(Frame f)
    {
        var map = new EncodingParameterView(f);
        if (!map.HasValue) return;
        int w = f.Width + 1 >> 1, h = f.Height + 1 >> 1;
        for (int y = 0; y < h; y++)
        {
            Span<byte> u = f.Row(1, y, w), v = f.Row(2, y, w);
            if ((y & 7) != 0) f.Row(1, y - 1, w).CopyTo(u);
            else for (int x = 0; x < w; x += 8) u[x..Math.Min(x + 8, w)].Fill((byte)(map[(y >> 3) * map.Stride + (x >> 3)] * 128 / 31));
            u.CopyTo(v);
        }
    }

    private static void DrawBlocks(Frame f, ReadOnlySpan<byte> d)
    {
        int n = BinaryPrimitives.ReadInt32LittleEndian(d);
        long offset = BinaryPrimitives.ReadInt64LittleEndian(d[8..]), size = BinaryPrimitives.ReadInt64LittleEndian(d[16..]);
        for (int i = 0; i < n; i++)
        {
            var b = d.Slice((int)(offset + i * size), 16);
            long x = BinaryPrimitives.ReadInt32LittleEndian(b), y = BinaryPrimitives.ReadInt32LittleEndian(b[4..]);
            int x0 = (int)Math.Max(x, 0), x1 = (int)Math.Min(x + BinaryPrimitives.ReadInt32LittleEndian(b[8..]), f.Width);
            int y0 = (int)Math.Max(y, 0), y1 = (int)Math.Min(y + BinaryPrimitives.ReadInt32LittleEndian(b[12..]), f.Height);
            if (x1 <= x0 || y1 <= y0) continue;
            f.Row(0, y0, x1)[x0..].Fill(Colour);
            for (int j = y0; j < y1; j++)
            {
                var row = f.Row(0, j, x1);
                row[x0] = row[x1 - 1] = Colour;
            }
        }
    }

    private void DrawVectors(Frame f, ReadOnlySpan<byte> d)
    {
        bool i = f.PictureType == PictureType.I, p = f.PictureType == PictureType.P, b = f.PictureType == PictureType.B;
        bool forward, backward;
        if (_mvType != 0)
        {
            bool both = _frameType == 0 || (_frameType & 1) != 0 && i || (_frameType & 4) != 0 && b;
            forward = (_mvType & Forward) != 0 && (both || (_frameType & 2) != 0 && p);
            backward = (_mvType & Backward) != 0 && both;
        }
        else (forward, backward) = ((_mv & 1) != 0 && p || (_mv & 2) != 0 && b, (_mv & 4) != 0 && b);
        if (!forward && !backward) return;
        var canvas = new Canvas(f);
        for (; d.Length >= VectorSize; d = d[VectorSize..])
        {
            bool back = BinaryPrimitives.ReadInt32LittleEndian(d) > 0;
            if (!(back ? backward : forward)) continue;
            int sx = At(d, 6), sy = At(d, 8), dx = At(d, 10), dy = At(d, 12);
            if (back) canvas.Arrow(sx, sy, dx, dy);
            else canvas.Arrow(dx, dy, sx, sy);
        }

        static int At(ReadOnlySpan<byte> d, int i) => BinaryPrimitives.ReadInt16LittleEndian(d[i..]);
    }

    /// <summary>Adds lines to the luma plane.</summary>
    private readonly ref struct Canvas(Frame f)
    {
        private readonly Span<byte> _data = f.Data(0);
        private readonly int _stride = f.Stride(0), _w = f.Width, _h = f.Height;

        private static int RoundedDivide(int a, int b) => (a >= 0 ? a + (b >> 1) : a - (b >> 1)) / b;

        /// <summary>A line with the head at its start.</summary>
        public void Arrow(int sx, int sy, int ex, int ey)
        {
            (sx, sy) = (Math.Clamp(sx, -100, _w + 100), Math.Clamp(sy, -100, _h + 100));
            (ex, ey) = (Math.Clamp(ex, -100, _w + 100), Math.Clamp(ey, -100, _h + 100));
            int dx = ex - sx, dy = ey - sy;
            if (dx * dx + dy * dy > 9)
            {
                int rx = dx + dy, ry = dy - dx, length = (int)Math.Sqrt(rx * (long)rx + ry * (long)ry << 8);
                (rx, ry) = (RoundedDivide(rx * 48, length), RoundedDivide(ry * 48, length));
                Line(sx, sy, sx + rx, sy + ry);
                Line(sx, sy, sx - ry, sy + rx);
            }
            Line(sx, sy, ex, ey);
        }

        /// <summary>Cuts a line to 0..max along its first coordinate; false when nothing is left.</summary>
        private static bool Clip(ref int sx, ref int sy, ref int ex, ref int ey, int max)
        {
            if (sx > ex) return Clip(ref ex, ref ey, ref sx, ref sy, max);
            if (sx < 0)
            {
                if (ex < 0) return false;
                sy = (int)(ey + (sy - ey) * (long)ex / (ex - sx));
                sx = 0;
            }
            if (ex > max)
            {
                if (sx > max) return false;
                ey = (int)(sy + (ey - sy) * (long)(max - sx) / (ex - sx));
                ex = max;
            }
            return true;
        }

        private void Line(int sx, int sy, int ex, int ey)
        {
            if (!Clip(ref sx, ref sy, ref ex, ref ey, _w - 1) || !Clip(ref sy, ref sx, ref ey, ref ex, _h - 1)) return;
            (sx, sy) = (Math.Clamp(sx, 0, _w - 1), Math.Clamp(sy, 0, _h - 1));
            (ex, ey) = (Math.Clamp(ex, 0, _w - 1), Math.Clamp(ey, 0, _h - 1));
            _data[sy * _stride + sx] += Colour;
            // walk along the longer axis, share each step between two samples of the other one
            bool wide = Math.Abs(ex - sx) > Math.Abs(ey - sy);
            if (wide ? sx > ex : sy > ey) (sx, sy, ex, ey) = (ex, ey, sx, sy);
            var (along, across) = wide ? (1, _stride) : (_stride, 1);
            var (n, rise) = wide ? (ex - sx, ey - sy) : (ey - sy, ex - sx);
            int slope = n != 0 ? rise * (1 << 16) / n : 0;
            var data = _data;
            for (int i = 0, at = sy * _stride + sx; i <= n; i++, at += along)
            {
                int o = at + (i * slope >> 16) * across, part = i * slope & 0xffff;
                data[o] += (byte)(Colour * (0x10000 - part) >> 16);
                if (part != 0) data[o + across] += (byte)(Colour * part >> 16);
            }
        }
    }
}
