// Port of libavcodec/magicyuv.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Threading;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessVideo;

/// <summary>MagicYUV decoder (version 7 bitstreams).</summary>
public sealed class MagicYuvDecoder(CodecParameters par, CodecOptions o) : Decoder(par, o), ISliceWork
{
    private const int PredLeft = 1, PredGradient = 2, PredMedian = 3;

    private sealed class Work
    {
        public byte[] Temp = [], Scratch = [];
        public ushort[] Temp16 = [], Row16 = [], Top16 = [], Scratch16 = [];
    }

    private readonly HuffTable[] _tables = [new(), new(), new(), new()];
    private readonly int[][] _joint = [new int[1 << HuffTable.Bits], new int[1 << HuffTable.Bits], new int[1 << HuffTable.Bits], new int[1 << HuffTable.Bits]];
    private readonly byte[] _len = new byte[1 << 14];
    private readonly Work?[] _work = new Work?[Math.Max(1, o.Threads)];
    private readonly SliceThreads _threads = new(o.Threads);
    private (int Start, int Size)[] _slices = [];
    private PixFmtDescriptor _desc = null!;
    private int _bps, _planes, _nbSlices, _sliceHeight, _width, _height;
    private bool _interlaced, _rgb;
    private Packet _pkt = null!;
    private Frame _frame = null!;

    protected override void Decode(Packet pkt)
    {
        ReadOnlySpan<byte> d = pkt.Data;
        if (d.Length < 36 || U32(d, 0) != Bytes.Tag("MAGY")) throw SharpFFException.InvalidData("magicyuv: invalid header");
        uint header = U32(d, 4);
        if (header < 32 || header >= d.Length) throw SharpFFException.InvalidData($"header or packet too small {header}");
        if (d[8] != 7) throw SharpFFException.NotSupported($"magicyuv: version {d[8]}");
        var fmt = d[9] switch
        {
            0x65 => PixelFormat.Gbrp, 0x66 => PixelFormat.Gbrap, 0x67 => PixelFormat.Yuv444p, 0x68 => PixelFormat.Yuv422p, 0x69 => PixelFormat.Yuv420p,
            0x6a => PixelFormat.Yuva444p, 0x6b => PixelFormat.Gray, 0x6c => PixelFormat.Yuv422p10le, 0x76 => PixelFormat.Yuv444p10le, 0x6d => PixelFormat.Gbrp10le,
            0x6e => PixelFormat.Gbrap10le, 0x6f => PixelFormat.Gbrp12le, 0x70 => PixelFormat.Gbrap12le, 0x71 => PixelFormat.Gbrp14le, 0x72 => PixelFormat.Gbrap14le,
            0x73 => PixelFormat.Gray10le, 0x7b => PixelFormat.Yuv420p10le, var v => throw SharpFFException.NotSupported($"magicyuv: format 0x{v:X}"),
        };
        _desc = PixelFormats.Get(Par.PixelFormat = fmt);
        _rgb = _desc.Has(PixFmtFlags.Rgb);
        _bps = _desc.Comp[0].Depth;
        _planes = _desc.PlaneCount;
        int matrix = d[11], flags = d[12];
        _interlaced = (flags & 2) != 0;
        int w = (int)U32(d, 16), h = (int)U32(d, 20);
        if (w <= 0 || h <= 0 || (long)w * h > int.MaxValue / 8) throw SharpFFException.InvalidData("magicyuv: invalid picture size");
        (Par.Width, Par.Height, _width, _height) = (w, h, w, h);
        if (U32(d, 24) != w) throw SharpFFException.NotSupported($"Slice width {U32(d, 24)}");
        _sliceHeight = (int)U32(d, 28);
        int vs = _desc.Log2ChromaH;
        if (_sliceHeight <= 0 || _sliceHeight > int.MaxValue - h) throw SharpFFException.InvalidData($"invalid slice height: {_sliceHeight}");
        if ((_sliceHeight & (1 << vs) - 1) != 0) throw SharpFFException.InvalidData("magicyuv: slice height not aligned to the chroma subsampling");
        _nbSlices = (h + _sliceHeight - 1) / _sliceHeight;
        if (_sliceHeight >> vs <= (_interlaced ? 1 : 0)) throw SharpFFException.InvalidData("impossible slice height");
        if (_interlaced && h % _sliceHeight != 0 && (h % _sliceHeight) >> vs < 2) throw SharpFFException.InvalidData("impossible height");
        int pos = 36;
        if (d.Length - pos <= (long)_nbSlices * _planes * 5) throw SharpFFException.InvalidData("magicyuv: packet too small");
        if (_slices.Length < _nbSlices * _planes) _slices = new (int, int)[_nbSlices * _planes];
        uint firstOffset = 0;
        for (int p = 0; p < _planes; p++)
        {
            uint offset = U32(d, pos), limit = (uint)d.Length - header;
            pos += 4;
            if (offset >= limit) throw SharpFFException.InvalidData("magicyuv: invalid slice offset");
            if (p == 0) firstOffset = offset;
            for (int j = 0; j < _nbSlices; j++)
            {
                uint next = limit;
                if (j < _nbSlices - 1)
                {
                    next = U32(d, pos);
                    pos += 4;
                    if (next <= offset || next >= limit) throw SharpFFException.InvalidData("magicyuv: invalid slice offset");
                }
                if (next - offset < 2) throw SharpFFException.InvalidData("magicyuv: slice too small");
                _slices[p * _nbSlices + j] = ((int)(offset + header), (int)(next - offset));
                offset = next;
            }
        }
        if (d[pos++] != _planes) throw SharpFFException.InvalidData("magicyuv: invalid plane count");
        pos += _nbSlices * _planes;
        long tableSize = (long)header + firstOffset - pos;
        if (tableSize < 2) throw SharpFFException.InvalidData("magicyuv: huffman tables too short");
        BuildTables(d.Slice(pos, (int)Math.Min(tableSize, d.Length - pos)));

        var f = NewFrame();
        try
        {
            f.AllocVideo(fmt, w, h, pool: Pictures);
        }
        catch
        {
            Recycle(f);
            throw;
        }
        (_pkt, _frame) = (pkt, f);
        _threads.Execute(this, _nbSlices);
        _pkt = null!;
        _frame = null!;

        f.PictureType = PictureType.I;
        f.IsKey = true;
        (f.ColorRange, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ChromaLocation) =
            (Par.ColorRange, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace, Par.ChromaLocation);
        if (!_rgb)
        {
            if (matrix is 1 or 2) f.ColorSpace = matrix == 1 ? 5 : 1;
            f.ColorRange = (flags & 4) != 0 ? ColorRange.Jpeg : ColorRange.Mpeg;
        }
        f.SampleAspectRatio = Par.SampleAspectRatio;
        SetTiming(f, pkt);
        Output(f);
    }

    void ISliceWork.RunSlice(int index, int thread) => DecodeSlice(index, _work[thread] ??= new());

    protected override void Dispose(bool disposing)
    {
        _threads.Dispose();
        base.Dispose(disposing);
    }

    private static uint U32(ReadOnlySpan<byte> d, int pos) => BinaryPrimitives.ReadUInt32LittleEndian(d[pos..]);

    private void BuildTables(ReadOnlySpan<byte> d)
    {
        int max = 1 << _bps, plane = 0, j = 0, pos = 0;
        while (pos < d.Length)
        {
            int x = d[pos] & 0x7F, l = 1;
            if ((d[pos++] & 0x80) != 0)
            {
                if (pos >= d.Length) break;
                l += d[pos++];
            }
            if (j + l > max || x is 0 or > 32) throw SharpFFException.InvalidData("Invalid Huffman codes");
            _len.AsSpan(j, l).Fill((byte)x);
            j += l;
            if (j != max) continue;
            j = 0;
            _tables[plane].BuildTree(_len.AsSpan(0, max), false);
            if (_bps == 8) _tables[plane].BuildMultiple(_joint[plane]);
            else HuffTable.BuildPairs(_joint[plane], _tables[plane], _tables[plane], 14);
            if (++plane == _planes) return;
        }
        throw SharpFFException.InvalidData("Huffman tables too short");
    }

    /// <summary>Errors inside a slice leave it incomplete but do not drop the picture, as in C.</summary>
    private void DecodeSlice(int j, Work k)
    {
        try
        {
            if (k.Temp.Length < _width) (k.Temp, k.Scratch) = (new byte[_width], new byte[_width]);
            if (_bps > 8 && k.Temp16.Length < _width)
                (k.Temp16, k.Row16, k.Top16, k.Scratch16) = (new ushort[_width], new ushort[_width], new ushort[_width], new ushort[_width]);
            int rows = Math.Min(_sliceHeight, _height - j * _sliceHeight);
            for (int p = 0; p < _planes; p++)
            {
                bool c = p is 1 or 2 && !_rgb;
                int hs = c ? _desc.Log2ChromaW : 0, vs = c ? _desc.Log2ChromaH : 0;
                int w = MathUtil.CeilRShift(_width, hs), h = MathUtil.CeilRShift(rows, vs), y0 = j * MathUtil.CeilRShift(_sliceHeight, vs);
                int dst = _rgb && p < 2 ? 1 - p : p; // blue is coded first
                var (start, size) = _slices[p * _nbSlices + j];
                if (_bps == 8) Plane8(k, p, dst, y0, w, h, start, size);
                else Plane16(k, p, dst, y0, w, h, start, size);
            }
            if (_rgb) Decorrelate(j * _sliceHeight, rows);
        }
        catch (SharpFFException e)
        {
            Log.Error(e.Message);
        }
    }

    private void Plane8(Work k, int p, int plane, int y0, int w, int h, int start, int size)
    {
        ReadOnlySpan<byte> data = _pkt.PaddedData[start..];
        int flags = data[0], pred = data[1], up = _interlaced ? 2 : 1;
        bool raw = (flags & 1) != 0;
        data = data[2..];
        size -= 2;
        if (raw && size < (long)w * h) throw SharpFFException.InvalidData("magicyuv: raw slice too small");
        var br = raw ? default : new BitReader(data, size);
        var temp = k.Temp.AsSpan(0, w);
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> diff = raw ? data.Slice(y * w, w) : temp;
            if (!raw) HuffTable.ReadRowStrict(ref br, _joint[p], _tables[p], temp);
            var dst = _frame.Row(plane, y0 + y, w);
            byte left = 0, leftTop = 0;
            if (pred is < PredLeft or > PredMedian)
            {
                diff.CopyTo(dst);
                continue;
            }
            if (y < up)
            {
                LosslessDsp.AddLeft(dst, diff, 0);
                continue;
            }
            var top = _frame.Row(plane, y0 + y - up, w);
            if (pred == PredLeft) LosslessDsp.AddLeft(dst, diff, top[0]);
            else if (pred == PredGradient) LosslessDsp.AddGradient(dst, top, diff, k.Scratch, ref left, ref leftTop);
            else LosslessDsp.AddMedian(dst, top, diff, ref left, ref leftTop);
        }
    }

    private void Plane16(Work k, int p, int plane, int y0, int w, int h, int start, int size)
    {
        var br = new BitReader(_pkt.PaddedData[start..], size);
        int flags = (int)br.Read(8), pred = (int)br.Read(8), up = _interlaced ? 2 : 1;
        bool raw = (flags & 1) != 0;
        if (raw && br.BitsLeft < (long)_bps * w * h) throw SharpFFException.InvalidData("magicyuv: raw slice too small");
        ushort mask = (ushort)((1 << _bps) - 1);
        Span<ushort> diff = k.Temp16.AsSpan(0, w), dst = k.Row16.AsSpan(0, w), top = k.Top16.AsSpan(0, w);
        for (int y = 0; y < h; y++)
        {
            if (raw)
                foreach (ref ushort v in diff) v = (ushort)br.Read(_bps);
            else HuffTable.ReadRowStrict(ref br, _joint[p], _tables[p], diff);
            var row = _frame.Row(plane, y0 + y, 2 * w);
            if (pred is < PredLeft or > PredMedian)
            {
                LosslessDsp.Store(diff, row);
                continue;
            }
            if (y >= up) LosslessDsp.Load(_frame.Row(plane, y0 + y - up, 2 * w), top);
            ushort left = 0, leftTop = 0;
            if (y < up) LosslessDsp.AddLeft(dst, diff, mask, 0);
            else if (pred == PredLeft) LosslessDsp.AddLeft(dst, diff, mask, top[0]);
            else if (pred == PredGradient) LosslessDsp.AddGradient(dst, top, diff, k.Scratch16, mask);
            else LosslessDsp.AddMedian(dst, top, diff, mask, false, ref left, ref leftTop);
            LosslessDsp.Store(dst, row);
        }
    }

    private void Decorrelate(int y0, int rows)
    {
        int w = _bps == 8 ? _width : 2 * _width;
        for (int y = y0; y < y0 + rows; y++)
        {
            ReadOnlySpan<byte> g = _frame.Row(0, y, w);
            for (int p = 1; p < 3; p++)
            {
                var dst = _frame.Row(p, y, w);
                if (_bps == 8)
                {
                    LosslessDsp.Add(dst, g);
                    continue;
                }
                int x = 0, mask = (1 << _bps) - 1;
                var m = Vector256.Create((ushort)mask);
                for (; x + 32 <= w; x += 32)
                    ((Vector256.Create(dst.Slice(x, 32)).AsUInt16() + Vector256.Create(g.Slice(x, 32)).AsUInt16()) & m).AsByte().CopyTo(dst.Slice(x, 32));
                for (; x < w; x += 2)
                    BinaryPrimitives.WriteUInt16LittleEndian(dst[x..], (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(dst[x..]) + BinaryPrimitives.ReadUInt16LittleEndian(g[x..]) & mask));
            }
        }
    }
}
