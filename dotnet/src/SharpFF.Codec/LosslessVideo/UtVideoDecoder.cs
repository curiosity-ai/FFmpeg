// Port of libavcodec/utvideodec.c and utvideodsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessVideo;

/// <summary>Ut Video decoder: the classic (UL..), 10 bit pro (UQ..) and packed (UM..) families.</summary>
public sealed class UtVideoDecoder : Decoder
{
    private const int PredLeft = 1, PredGradient = 2, PredMedian = 3;

    private readonly PixFmtDescriptor _desc;
    private readonly bool _pro, _pack, _interlaced;
    private readonly int _frameInfoSize;
    private readonly HuffTable _table = new();
    private readonly int[] _joint = new int[1 << HuffTable.Bits];
    private readonly byte[] _lens, _temp, _scratch;
    private readonly ushort[] _temp16 = [];
    private readonly (int Start, int Size)[] _packed = [], _control = [];
    private int _slices, _pred;
    private byte[] _bits = [];

    public UtVideoDecoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        Span<byte> tag = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(tag, Par.CodecTag);
        bool hd = tag[2] == 'H';
        (_pro, _pack) = (tag[1] == 'Q', tag[1] == 'M');
        Par.PixelFormat = ((char)tag[2], (char)tag[3]) switch
        {
            ('R', 'G') => _pro ? PixelFormat.Gbrp10le : PixelFormat.Gbrp,
            ('R', 'A') => _pro ? PixelFormat.Gbrap10le : PixelFormat.Gbrap,
            ('Y' or 'H', '0') when !_pack => _pro ? PixelFormat.Yuv420p10le : PixelFormat.Yuv420p,
            ('Y' or 'H', '2') => _pro ? PixelFormat.Yuv422p10le : PixelFormat.Yuv422p,
            ('Y' or 'H', '4') when !_pro => PixelFormat.Yuv444p,
            _ => PixelFormat.None,
        };
        if (Par.PixelFormat == PixelFormat.None || tag[0] != 'U' || tag[1] is not ((byte)'L' or (byte)'Q' or (byte)'M') || _pro && hd)
            throw SharpFFException.InvalidData($"Unknown Ut Video FOURCC provided ({Par.CodecTag:X8})");
        _desc = PixelFormats.Get(Par.PixelFormat);
        if (!_pro && !_desc.Has(PixFmtFlags.Rgb)) Par.ColorSpace = hd ? 1 : 5;
        int w = Par.Width, h = Par.Height;
        if (w <= 0 || h <= 0 || (long)w * h > int.MaxValue / 8) throw SharpFFException.InvalidData("utvideo: invalid picture size");
        if ((w & (1 << _desc.Log2ChromaW) - 1) != 0 || (h & (1 << _desc.Log2ChromaH) - 1) != 0) throw SharpFFException.NotSupported("Odd dimensions");
        ReadOnlySpan<byte> ex = Par.ExtraData;
        if (_pack && ex.Length >= 16) _slices = ex[9] + 1;
        else if (!_pro && ex.Length >= 16)
        {
            _frameInfoSize = BinaryPrimitives.ReadInt32LittleEndian(ex[8..]);
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(ex[12..]);
            _slices = (int)(flags >> 24) + 1;
            _interlaced = (flags & 0x800) != 0;
        }
        else if (_pro && ex.Length == 8) _frameInfoSize = 4;
        else throw SharpFFException.InvalidData($"Insufficient extradata size {ex.Length}, should be at least 16");
        _lens = new byte[_pro ? 1024 : 256];
        _temp = new byte[w];
        _scratch = new byte[w];
        if (_pro) _temp16 = new ushort[w];
        if (_pack) (_packed, _control) = (new (int, int)[4 * 256], new (int, int)[4 * 256]);
    }

    protected override void Decode(Packet pkt)
    {
        ReadOnlySpan<byte> data = pkt.Data;
        Span<int> start = stackalloc int[5];
        if (_pack) ParsePacked(data);
        else ParsePlanes(data, start);

        var f = NewFrame();
        try
        {
            f.AllocVideo(Par.PixelFormat, Par.Width, Par.Height, pool: Pictures);
            for (int p = 0; p < _desc.PlaneCount; p++)
            {
                bool c = p is 1 or 2;
                int w = c ? Par.Width >> _desc.Log2ChromaW : Par.Width, h = c ? Par.Height >> _desc.Log2ChromaH : Par.Height;
                if (_pack) DecodePacked(f, p, w, h, data);
                else if (_pro) DecodePlane10(f, p, w, h, pkt, start[p], start[p + 1] - 1024);
                else DecodePlane(f, p, w, h, pkt, start[p]);
            }
            if (_desc.Has(PixFmtFlags.Rgb)) RestoreRgb(f);
        }
        catch
        {
            Recycle(f);
            throw;
        }
        f.PictureType = PictureType.I;
        f.IsKey = true;
        if (_interlaced) f.Flags |= FrameFlags.Interlaced;
        (f.ColorRange, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ChromaLocation) =
            (Par.ColorRange, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace, Par.ChromaLocation);
        f.SampleAspectRatio = Par.SampleAspectRatio;
        SetTiming(f, pkt);
        Output(f);
    }

    private static uint Le(ReadOnlySpan<byte> d, long pos) => pos + 4 <= d.Length ? BinaryPrimitives.ReadUInt32LittleEndian(d[(int)pos..]) : 0;

    // ------------------------------------------------------------------ packet structure

    private void ParsePlanes(ReadOnlySpan<byte> data, Span<int> start)
    {
        int pos = 0, tables = _pro ? 1024 : 256;
        if (_pro)
        {
            if (data.Length < _frameInfoSize) throw SharpFFException.InvalidData("Not enough data for frame information");
            uint info = Le(data, 0);
            pos = 4;
            _slices = (int)(info >> 16 & 0xFF) + 1;
            _pred = (int)(info >> 8) & 3;
        }
        for (int p = 0; p < _desc.PlaneCount; p++)
        {
            start[p] = pos;
            if (data.Length - pos < tables + 4 * _slices) throw SharpFFException.InvalidData("Insufficient data for a plane");
            if (!_pro) pos += 256;
            int end = 0, table = pos;
            pos += 4 * _slices;
            for (int s = 0; s < _slices; s++)
            {
                int next = (int)Le(data, table + 4 * s);
                if (next < 0 || next < end || data.Length - pos < next + (_pro ? 1024L : 0)) throw SharpFFException.InvalidData("Incorrect slice size");
                end = next;
            }
            pos += end;
            if (_pro) pos += 1024;
        }
        start[_desc.PlaneCount] = pos;
        if (_pro) return;
        if (data.Length - pos < _frameInfoSize || data.Length - pos < 4) throw SharpFFException.InvalidData("Not enough data for frame information");
        _pred = (int)(Le(data, pos) >> 8) & 3;
    }

    private void ParsePacked(ReadOnlySpan<byte> data)
    {
        _pred = PredGradient;
        if (data.Length < 1 || data[0] != 1) throw SharpFFException.InvalidData("utvideo: invalid packed frame");
        long offset = Le(data, 4);
        if (data.Length <= offset + 8) throw SharpFFException.InvalidData("utvideo: invalid packed frame");
        long pb = 8 + offset, controlSize = Le(data, pb);
        pb += 4;
        if (controlSize > offset) throw SharpFFException.InvalidData("utvideo: invalid control stream size");
        long controlStart = 8 + offset - controlSize;
        ReadSizes(data, _packed, 8, controlStart - 8, ref pb);
        ReadSizes(data, _control, controlStart, data.Length - controlStart, ref pb);
    }

    private void ReadSizes(ReadOnlySpan<byte> data, (int, int)[] dst, long pos, long left, ref long pb)
    {
        for (int p = 0; p < _desc.PlaneCount; p++)
            for (int s = 0; s < _slices; s++, pb += 4)
            {
                uint size = Le(data, pb);
                if (size > left) throw SharpFFException.InvalidData("utvideo: invalid stream size");
                dst[p * 256 + s] = ((int)pos, (int)size);
                left -= size;
                pos += size;
            }
    }

    // ------------------------------------------------------------------ planes

    /// <summary>build_huff: returns the symbol that fills the whole plane, or -1 after building the tables.</summary>
    private int BuildTables(ReadOnlySpan<byte> src)
    {
        int used = 0;
        for (int i = 0; i < _lens.Length; i++)
        {
            byte l = src[i];
            if (l == 0) return i;
            if (l is > 32 and < 255) throw SharpFFException.InvalidData("Cannot build Huffman codes");
            _lens[i] = l == 255 ? (byte)0 : l;
            if (l != 255) used++;
        }
        if (used == 0) throw SharpFFException.InvalidData("Cannot build Huffman codes");
        _table.BuildTree(_lens, true);
        if (_pro) HuffTable.BuildPairs(_joint, _table, _table, 14);
        else _table.BuildMultiple(_joint);
        return -1;
    }

    /// <summary>Byte-swaps the data of a slice and returns a reader for it.</summary>
    private BitReader OpenSlice(Packet pkt, int table, int slice)
    {
        ReadOnlySpan<byte> data = pkt.PaddedData;
        int from = slice != 0 ? (int)Le(data, table + slice * 4 - 4) : 0, size = (int)Le(data, table + slice * 4) - from;
        if (size == 0) throw SharpFFException.InvalidData("Plane has more than one symbol yet a slice has a length of zero.");
        if (_bits.Length < size + 72) _bits = new byte[size + size / 4 + 72];
        int words = size + 3 & ~3;
        LosslessDsp.SwapWords(data.Slice(table + _slices * 4 + from, words), _bits);
        _bits.AsSpan(words, 64).Clear();
        return new(_bits, size);
    }

    private void DecodePlane(Frame f, int p, int w, int h, Packet pkt, int start)
    {
        int fill = BuildTables(pkt.Data[start..]);
        int mask = Mask(p), end = 0;
        var row = _temp.AsSpan(0, w);
        if (fill >= 0) row.Fill((byte)fill);
        for (int s = 0; s < _slices; s++)
        {
            int y = end;
            end = (int)(h * (s + 1L) / _slices) & mask;
            BitReader br = fill < 0 ? OpenSlice(pkt, start + 256, s) : default;
            var state = new PredState { Left = 0x80 };
            for (int i = 0; i < end - y; i++)
            {
                if (fill < 0) HuffTable.ReadRowStrict(ref br, _joint, _table, row);
                Predict(f, p, y, i, w, row, ref state);
            }
        }
    }

    /// <summary>compute_cmask: slices start at an even luma row for 4:2:0, at whole line pairs when interlaced.</summary>
    private int Mask(int plane)
    {
        int luma = _desc.Log2ChromaH != 0 && plane == 0 ? 1 : 0;
        return _interlaced ? ~(1 + 2 * luma) : ~luma;
    }

    private struct PredState { public byte Left, LeftTop; }

    /// <summary>Row i of the slice starting at y0: the restore_* functions, one row at a time.</summary>
    private void Predict(Frame f, int p, int y0, int i, int w, ReadOnlySpan<byte> diff, ref PredState s)
    {
        var dst = f.Row(p, y0 + i, w);
        int up = _interlaced ? 2 : 1;
        if (_pred == 0)
        {
            diff.CopyTo(dst);
            return;
        }
        // left prediction runs on from line to line; the other modes use it for the first line (pair) only
        if (_pred == PredLeft || i < up)
        {
            s.Left = LosslessDsp.AddLeft(dst, diff, s.Left);
            return;
        }
        var top = f.Row(p, y0 + i - up, w);
        if (_pred == PredMedian)
        {
            if (i == up) (s.Left, s.LeftTop) = (0, 0);
            LosslessDsp.AddMedian(dst, top, diff, ref s.Left, ref s.LeftTop);
            if (i == up && w == 1) s.LeftTop = s.Left;
            return;
        }
        if (!_interlaced || (i & 1) == 0) (s.Left, s.LeftTop) = (0, 0);
        LosslessDsp.AddGradient(dst, top, diff, _scratch, ref s.Left, ref s.LeftTop);
    }

    private void DecodePlane10(Frame f, int p, int w, int h, Packet pkt, int start, int huff)
    {
        int fill = BuildTables(pkt.Data[huff..]), end = 0;
        var row = _temp16.AsSpan(0, w);
        for (int s = 0; s < _slices; s++)
        {
            int y = end;
            end = (int)(h * (s + 1L) / _slices);
            BitReader br = fill < 0 ? OpenSlice(pkt, start, s) : default;
            ushort left = 0x200;
            for (; y < end; y++)
            {
                if (fill < 0) HuffTable.ReadRowStrict(ref br, _joint, _table, row);
                else row.Fill((ushort)fill);
                if (_pred == PredLeft) left = LosslessDsp.AddLeft(row, row, 0x3FF, left);
                LosslessDsp.Store(row, f.Row(p, y, 2 * w));
            }
        }
    }

    /// <summary>The pack mode: blocks of 8 samples with a common bit depth. The blocks run over the line size of the C buffers.</summary>
    private void DecodePacked(Frame f, int p, int w, int h, ReadOnlySpan<byte> data)
    {
        const int Align = 64;
        int stride = MathUtil.Align(Par.Width, Align << _desc.Log2ChromaW) >> (p is 1 or 2 ? _desc.Log2ChromaW : 0);
        int mask = Mask(p), end = 0;
        Span<byte> line = stackalloc byte[8];
        for (int s = 0; s < _slices; s++)
        {
            var (cs, cn) = _control[p * 256 + s];
            var (ps, pn) = _packed[p * 256 + s];
            var control = new BitReaderLE(data.Slice(cs, cn));
            var pixels = new BitReaderLE(data.Slice(ps, pn));
            int y0 = end;
            end = (int)(h * (s + 1L) / _slices) & mask;
            if (3L * (((end - y0) * (long)stride + 7) / 8) > control.BitsLeft) throw SharpFFException.InvalidData("utvideo: control stream too short");
            var state = new PredState { Left = 0x80 };
            for (int y = y0; y < end; y++)
            {
                for (int x = 0; x < stride; x += 8)
                {
                    int bits = (int)control.Read(3);
                    if (bits == 0) line.Clear();
                    else
                    {
                        if ((bits + 1) * 8 > pixels.BitsLeft) throw SharpFFException.InvalidData("utvideo: packed stream too short");
                        uint sub = 0x80u >> (8 - (bits + 1));
                        for (int k = 0; k < 8; k++)
                        {
                            uint v = pixels.Read(bits + 1);
                            line[k] = (byte)(v - sub + ((~v & sub) << (8 - bits)));
                        }
                    }
                    if (x < w) line[..Math.Min(8, w - x)].CopyTo(_temp.AsSpan(x));
                }
                Predict(f, p, y0, y - y0, w, _temp.AsSpan(0, w), ref state);
            }
        }
    }

    // ------------------------------------------------------------------ colour

    private void RestoreRgb(Frame f)
    {
        int w = Par.Width * (_pro ? 2 : 1);
        for (int y = 0; y < Par.Height; y++)
        {
            ReadOnlySpan<byte> g = f.Row(0, y, w);
            for (int p = 1; p < 3; p++)
            {
                var dst = f.Row(p, y, w);
                int x = 0;
                if (_pro)
                {
                    Vector256<ushort> half = Vector256.Create((ushort)0x200), mask = Vector256.Create((ushort)0x3FF);
                    for (; x + 32 <= w; x += 32)
                        ((Vector256.Create(dst.Slice(x, 32)).AsUInt16() + Vector256.Create(g.Slice(x, 32)).AsUInt16() - half) & mask).AsByte().CopyTo(dst.Slice(x, 32));
                    for (; x < w; x += 2)
                        BinaryPrimitives.WriteUInt16LittleEndian(dst[x..], (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(dst[x..]) + BinaryPrimitives.ReadUInt16LittleEndian(g[x..]) - 0x200 & 0x3FF));
                    continue;
                }
                for (; x + 32 <= w; x += 32) (Vector256.Create(dst.Slice(x, 32)) + Vector256.Create(g.Slice(x, 32)) - Vector256.Create((byte)0x80)).CopyTo(dst.Slice(x, 32));
                for (; x < w; x++) dst[x] = (byte)(dst[x] + g[x] - 0x80);
            }
        }
    }
}
