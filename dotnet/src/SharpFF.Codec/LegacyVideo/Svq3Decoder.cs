// Port of libavcodec/svq3.c and tpeldsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.CPort;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.H264;
using SharpFF.Codec.MpegVideo;
using SharpFF.Codec.Real;
using SharpFF.Util;

namespace SharpFF.Codec.LegacyVideo;

internal sealed class Svq3Decoder : Decoder
{
    private const int FullPel = 1, HalfPel = 2, ThirdPel = 3, Predict = 4;
    private const int Skip = 1, Inter = 2, Intra4 = 4, Intra16 = 8; // macroblock types
    private const int NotAvailable = -2, Scan0 = 12;
    private const int TypeI = 1, TypeP = 2, TypeB = 3;

    private sealed class Picture
    {
        public Frame? F;
        public int[] Mv0 = [], Mv1 = [];
        /// <summary>The type of a macroblock of a P picture, -1 for intra ones.</summary>
        public uint[] MbType = [];
        public int[] Mv(int list) => list == 0 ? Mv0 : Mv1;
    }

    private static ReadOnlySpan<byte> Scan8 =>
    [
        4 + 1 * 8, 5 + 1 * 8, 4 + 2 * 8, 5 + 2 * 8, 6 + 1 * 8, 7 + 1 * 8, 6 + 2 * 8, 7 + 2 * 8,
        4 + 3 * 8, 5 + 3 * 8, 4 + 4 * 8, 5 + 4 * 8, 6 + 3 * 8, 7 + 3 * 8, 6 + 4 * 8, 7 + 4 * 8,
    ];
    private static ReadOnlySpan<byte> ZigZag => [0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15];
    private static ReadOnlySpan<byte> Svq3Scan => [0, 1, 2, 6, 10, 3, 7, 11, 4, 8, 5, 9, 12, 13, 14, 15];
    private static ReadOnlySpan<byte> ChromaDcScan => [0, 16, 32, 48];
    private static ReadOnlySpan<byte> Pred0 =>
    [
        0, 0, 1, 0, 0, 1, 0, 2, 1, 1, 2, 0, 3, 0, 2, 1, 1, 2, 0, 3, 0, 4, 1, 3, 2, 2, 3, 1, 4, 0, 4, 1, 3, 2, 2, 3, 1, 4, 2, 4, 3, 3, 4, 2, 4, 3, 3, 4, 4, 4,
    ];
    private static ReadOnlySpan<sbyte> Pred1 =>
    [
        2, -1, -1, -1, -1, 2, 1, -1, -1, -1, 1, 2, -1, -1, -1, 2, 1, -1, -1, -1, 1, 2, -1, -1, -1, 1, 2, -1, -1, -1,
        0, 2, -1, -1, -1, 0, 2, 1, 4, 3, 0, 1, 2, 4, 3, 0, 2, 1, 4, 3, 2, 0, 1, 3, 4, 0, 4, 2, 1, 3,
        2, 0, -1, -1, -1, 2, 1, 0, 4, 3, 1, 2, 4, 0, 3, 2, 1, 0, 4, 3, 2, 1, 4, 3, 0, 1, 2, 4, 0, 3,
        2, 0, -1, -1, -1, 2, 0, 1, 4, 3, 1, 2, 0, 4, 3, 2, 1, 0, 4, 3, 2, 1, 3, 4, 0, 2, 4, 1, 0, 3,
        0, 2, -1, -1, -1, 0, 2, 1, 3, 4, 1, 2, 3, 0, 4, 2, 0, 1, 3, 4, 2, 1, 3, 0, 4, 2, 0, 4, 3, 1,
        0, 2, -1, -1, -1, 0, 2, 4, 1, 3, 1, 4, 2, 0, 3, 4, 2, 0, 1, 3, 2, 0, 1, 4, 3, 4, 2, 1, 0, 3,
    ];
    /// <summary>run, level for [intra][vlc].</summary>
    private static ReadOnlySpan<byte> DctTables =>
    [
        0, 0, 0, 1, 1, 1, 2, 1, 0, 2, 3, 1, 4, 1, 5, 1, 0, 3, 1, 2, 2, 2, 6, 1, 7, 1, 8, 1, 9, 1, 0, 4,
        0, 0, 0, 1, 1, 1, 0, 2, 2, 1, 0, 3, 0, 4, 0, 5, 3, 1, 4, 1, 1, 2, 1, 3, 0, 6, 0, 7, 0, 8, 0, 9,
    ];
    private static ReadOnlySpan<int> DequantCoeff =>
    [
        3881, 4351, 4890, 5481, 6154, 6914, 7761, 8718, 9781, 10987, 12339, 13828, 15523, 17435, 19561, 21873,
        24552, 27656, 30847, 34870, 38807, 43747, 49103, 54683, 61694, 68745, 77615, 89113, 100253, 109366, 126635, 141533,
    ];
    /// <summary>ff_h264_chroma_qp[0].</summary>
    private static ReadOnlySpan<byte> ChromaQp => [29, 30, 31, 32, 32, 33, 34, 34, 35, 35, 36, 36, 37, 37, 37, 38, 38, 38, 39, 39, 39, 39];

    private Picture _cur = new(), _last = new(), _next = new();
    private readonly bool _halfPel = true, _thirdPel = true, _watermark, _lowDelay;
    private readonly uint _watermarkKey;
    private bool _adaptiveQuant;
    private PtsCorrection _ptsCorrection = new();
    private byte[] _sliceBuf = [];
    private readonly byte[] _edge = new byte[32 * 17];
    private readonly int _mbWidth, _mbHeight, _bStride;
    private int _mbX, _mbY, _sliceNum, _sliceType, _pictType, _qscale, _cbp, _frameNum, _frameNumOffset, _prevFrameNum, _prevFrameNumOffset;
    private int _position; // of the packet, in bits
    private int _chromaMode, _mode16, _topAvailable, _leftAvailable;
    private readonly sbyte[] _modeCache = new sbyte[5 * 8], _modes;
    private readonly int[][] _mvCache = [new int[5 * 8], new int[5 * 8]];
    private readonly sbyte[][] _refCache = [new sbyte[5 * 8], new sbyte[5 * 8]];
    private readonly short[] _mb = new short[16 * 48], _lumaDc = new short[16];
    private readonly bool[] _nonZero = new bool[48];

    public Svq3Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        (Par.PixelFormat, Par.ColorRange, Par.BitsPerRawSample) = (PixelFormat.Yuvj420p, ColorRange.Jpeg, 8);
        var x = par.ExtraData.AsSpan();
        int m = x.Length > 8 ? x[..^5].IndexOf("SEQH"u8) : -1;
        if (m >= 0) ReadSequenceHeader(x[m..], ref _halfPel, ref _thirdPel, ref _lowDelay, ref _watermark, ref _watermarkKey);
        else Images.ImageUtil.SetDimensions(Par, Par.Width, Par.Height);
        if (m >= 0) Par.VideoDelay = _lowDelay ? 0 : 1;
        (_mbWidth, _mbHeight) = (Par.Width + 15 >> 4, Par.Height + 15 >> 4);
        _bStride = 4 * _mbWidth;
        _modes = new sbyte[(_mbWidth + 1) * 16];
        foreach (var p in new[] { _cur, _last, _next })
        {
            p.MbType = new uint[_mbWidth * _mbHeight];
            p.Mv0 = new int[(_bStride + 1) * _mbHeight * 4];
            p.Mv1 = new int[(_bStride + 1) * _mbHeight * 4];
        }
    }

    protected override void Dispose(bool disposing)
    {
        foreach (var p in new[] { _cur, _last, _next }) Release(p);
        base.Dispose(disposing);
    }

    private void Release(Picture p)
    {
        if (p.F is not null) Recycle(p.F);
        p.F = null;
    }

    /// <summary>svq3_decode_extradata.</summary>
    private void ReadSequenceHeader(ReadOnlySpan<byte> x, ref bool halfPel, ref bool thirdPel, ref bool lowDelay, ref bool watermark, ref uint key)
    {
        uint size = BinaryPrimitives.ReadUInt32BigEndian(x[4..]);
        if (size > x.Length - 8) throw SharpFFException.InvalidData("invalid sequence header");
        x = x.Slice(8, (int)size);
        var gb = new BitReader(x);
        int code = (int)gb.Read(3);
        var (w, h) = code switch
        {
            0 => (160, 120), 1 => (128, 96), 2 => (176, 144), 3 => (352, 288), 4 => (704, 576), 5 => (240, 180), 6 => (320, 240), _ => ((int)gb.Read(12), (int)gb.Read(12)),
        };
        Images.ImageUtil.SetDimensions(Par, w, h);
        (halfPel, thirdPel) = (gb.ReadBit(), gb.ReadBit());
        gb.Skip(4);
        lowDelay = gb.ReadBit();
        gb.Skip(1);
        SkipExtra(ref gb);
        watermark = gb.ReadBit();
        if (!watermark) return;
        uint ww = ReadUe(ref gb), wh = ReadUe(ref gb);
        ReadUe(ref gb);
        gb.Skip(10);
        ReadUe(ref gb);
        int offset = gb.Position + 7 >> 3;
        if (wh == 0 || gb.BitsLeft <= 0 || (ulong)ww * 4 > uint.MaxValue / wh) throw SharpFFException.InvalidData("invalid watermark");
        long length = (long)ww * wh * 4;
        var crc = Crc.Crc16Ccitt;
        uint sum = 0;
        try
        {
            using var z = new ZLibStream(new MemoryStream(x[offset..].ToArray()), CompressionMode.Decompress);
            var buf = new byte[4096];
            for (int n; (n = z.Read(buf)) > 0;)
            {
                if ((length -= n) < 0) break;
                sum = crc.Update(sum, buf.AsSpan(0, n));
            }
        }
        catch (InvalidDataException)
        {
            length = -1;
        }
        if (length < 0) throw SharpFFException.InvalidData("could not uncompress watermark logo");
        key = BinaryPrimitives.ReverseEndianness((ushort)sum);
        key |= key << 16;
    }

    private static void SkipExtra(ref BitReader br)
    {
        do
        {
            if (br.BitsLeft <= 0) throw SharpFFException.InvalidData("truncated header");
            if (!br.ReadBit()) return;
            br.Skip(8);
        } while (true);
    }

    /// <summary>get_interleaved_ue_golomb; uint.MaxValue for damaged codes.</summary>
    private static uint ReadUe(ref BitReader br)
    {
        ulong c = br.PeekCache();
        if ((long)c < 0)
        {
            br.SkipUnchecked(1);
            return 0;
        }
        // the 28 pairs in the cache: 0 x means one more bit x of the value, 1 is the end
        int n = BitOperations.LeadingZeroCount(c & 0xAAAAAAAAAAAAAA00) >> 1;
        if (n < 28)
        {
            ulong v = c >> 64 - 2 * n & 0x5555555555555555;
            v = (v | v >> 1) & 0x3333333333333333;
            v = (v | v >> 2) & 0x0F0F0F0F0F0F0F0F;
            v = (v | v >> 4) & 0x00FF00FF00FF00FF;
            v = (v | v >> 8) & 0x0000FFFF0000FFFF;
            br.SkipUnchecked(2 * n + 1);
            return (1u << n | (uint)v) - 1;
        }
        return uint.MaxValue;
    }

    private static int ReadSe(ref BitReader br)
    {
        uint u = ReadUe(ref br);
        if (u == uint.MaxValue) return int.MinValue;
        return (u & 1) != 0 ? (int)(u + 1 >> 1) : -(int)(u >> 1);
    }

    protected override void Drain()
    {
        if (_next.F is not { } f || _lowDelay) return;
        _next.F = null;
        f.PktDts = FFConst.NoPts;
        f.BestEffortTimestamp = _ptsCorrection.Guess(f.Pts, FFConst.NoPts);
        Output(f);
    }

    private Frame Allocate(Packet packet)
    {
        var f = NewFrame();
        f.AllocVideo(PixelFormat.Yuvj420p, _mbWidth * 16, _mbHeight * 16, 32, pool: Pictures);
        (f.Width, f.Height) = (Par.Width, Par.Height);
        Images.ImageUtil.SetProps(f, Par);
        SetTiming(f, packet);
        return f;
    }

    private void AllocateDummy(Picture p, Packet packet)
    {
        p.F = Allocate(packet);
        foreach (var q in p.F.Planes)
            q.Buffer?.Span.Clear();
        // C only sets height / 2 chroma lines, one less than visible for odd heights
        for (int i = 1; i < 3; i++) p.F.Planes[i].Buffer!.Span.Slice(p.F.Planes[i].Offset, Par.Height / 2 * p.F.Planes[i].Stride).Fill(0x80);
    }

    protected override void Decode(Packet packet)
    {
        try
        {
            DecodeFrame(packet);
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            throw SharpFFException.InvalidData("damaged frame"); // C ignores invalid 4x4 prediction modes and then reads outside of the frame
        }
    }

    private void DecodeFrame(Packet packet)
    {
        if (packet.Size == 0)
        {
            Drain();
            return;
        }
        _mbX = _mbY = 0;
        _position = 0;
        ReadOnlySpan<byte> data = packet.PaddedData;
        var br = ReadSliceHeader(data, packet.Size);
        if (packet.Size < _mbWidth * _mbHeight / 8) throw SharpFFException.InvalidData("packet too small");
        _pictType = _sliceType;
        if (_pictType != TypeB) (_next, _last) = (_last, _next);
        Release(_cur);
        var f = _cur.F = Allocate(packet);
        (f.PictureType, f.IsKey) = (_pictType switch { TypeI => PictureType.I, TypeP => PictureType.P, _ => PictureType.B }, _pictType == TypeI);
        if (_pictType != TypeI)
        {
            if (_last.F is null) AllocateDummy(_last, packet);
            if (_pictType == TypeB && _next.F is null) AllocateDummy(_next, packet);
        }

        if (_pictType == TypeB)
        {
            _frameNumOffset = _sliceNum - _prevFrameNum & 255;
            if (_frameNumOffset == 0 || _frameNumOffset >= _prevFrameNumOffset) throw SharpFFException.InvalidData("error in B-frame picture id");
        }
        else
        {
            _prevFrameNum = _frameNum;
            _frameNum = _sliceNum;
            _prevFrameNumOffset = _frameNum - _prevFrameNum;
            if (_prevFrameNumOffset < 0) _prevFrameNumOffset += 256;
        }

        foreach (var r in _refCache)
            for (int i = 0; i < 4; i++)
            {
                r.AsSpan(Scan0 + 8 * i - 1, 5).Fill(1);
                if (i < 3) r[Scan0 + 8 * i + 4] = NotAvailable;
            }

        for (_mbY = 0; _mbY < _mbHeight; _mbY++)
            for (_mbX = 0; _mbX < _mbWidth; _mbX++)
            {
                if (br.BitsLeft <= 7)
                {
                    int left = br.BitsLeft;
                    if ((br.Position & 7) == 0 || br.Peek(left & 7) == 0) br = ReadSliceHeader(data, packet.Size);
                }
                uint type = ReadUe(ref br);
                if (type > 33) throw SharpFFException.InvalidData("error while decoding MB");
                if (_pictType == TypeI) type += 8;
                else if (_pictType == TypeB && type >= 4) type += 4;
                if (type > 33) throw SharpFFException.InvalidData("error while decoding MB");
                int kind = DecodeMacroblock(ref br, (int)type);
                if (type != 0 || _cbp != 0) Reconstruct(kind);
                if (_pictType != TypeB && !_lowDelay) _cur.MbType[_mbY * _mbWidth + _mbX] = _pictType == TypeP && type < 8 ? type - 1 : uint.MaxValue;
            }
        if (packet.Size * 8 < br.Position) throw SharpFFException.InvalidData("overread");

        if (_pictType == TypeB || _lowDelay) Emit(_cur.F, packet);
        else if (_last.F is not null) Emit(_last.F, packet);
        if (_pictType != TypeB) (_cur, _next) = (_next, _cur);
        else Release(_cur);
    }

    private void Emit(Frame src, Packet packet)
    {
        var f = NewFrame();
        f.Ref(src);
        f.PktDts = packet.Dts;
        f.BestEffortTimestamp = _ptsCorrection.Guess(f.Pts, packet.Dts);
        Output(f);
    }

    /// <summary>svq3_decode_slice_header.</summary>
    private BitReader ReadSliceHeader(ReadOnlySpan<byte> data, int size)
    {
        int at = _position >> 3;
        int header = at < size ? data[at] : 0, length = header >> 5 & 3;
        if ((header & 0x9F) is not (1 or 2) || length == 0) throw SharpFFException.InvalidData("unsupported slice header");
        at++;
        int sliceLength = 0;
        for (int i = 0; i < length; i++) sliceLength = sliceLength << 8 | (at + i < size ? data[at + i] : 0);
        int sliceBytes = sliceLength + length - 1;
        at++; // the other bytes of the length are replaced by the last ones of the slice
        if (sliceBytes * 8L > size * 8L - at * 8L) throw SharpFFException.InvalidData("slice after bitstream end");
        if (_sliceBuf.Length < sliceBytes + 64) _sliceBuf = new byte[sliceBytes * 5 / 4 + 64];
        data.Slice(at, sliceBytes).CopyTo(_sliceBuf);
        _sliceBuf.AsSpan(sliceBytes, 64).Clear();
        _sliceBuf.AsSpan(sliceLength, length - 1).CopyTo(_sliceBuf);
        if (_watermarkKey != 0) BinaryPrimitives.WriteUInt32LittleEndian(_sliceBuf.AsSpan(1), BinaryPrimitives.ReadUInt32LittleEndian(_sliceBuf.AsSpan(1)) ^ _watermarkKey);
        var br = new BitReader(_sliceBuf.AsSpan(0, sliceLength + 64), sliceLength);
        _position = (at + sliceBytes) * 8;

        uint id = ReadUe(ref br);
        if (id >= 3) throw SharpFFException.InvalidData("illegal slice type");
        _sliceType = id switch { 0 => TypeP, 1 => TypeB, _ => TypeI };
        int count = _mbWidth * _mbHeight;
        if ((header & 0x9F) == 2) br.Skip(count < 64 ? 6 : 1 + BitOperations.Log2((uint)count - 1));
        else if (br.ReadBit()) throw SharpFFException.NotSupported("Media key encryption");
        _sliceNum = (int)br.Read(8);
        _qscale = (int)br.Read(5);
        _adaptiveQuant = br.ReadBit();
        br.Skip(_watermark ? 5 : 4);
        SkipExtra(ref br);

        int xy = Row(_mbY) + 8 * _mbX, above = Row(_mbY + 1);
        if (_mbX > 0)
        {
            _modes.AsSpan(xy - 8 + 3, 4).Fill(-1);
            _modes.AsSpan(xy - 8 * _mbX, 8 * _mbX).Fill(-1);
        }
        if (_mbY > 0)
        {
            _modes.AsSpan(above + 8 * _mbX, 8 * (_mbWidth - _mbX)).Fill(-1);
            if (_mbX > 0) _modes[above + 8 * _mbX - 8 + 3] = -1;
        }
        return br;
    }

    /// <summary>The start of a macroblock row in the prediction modes, which are kept for two rows.</summary>
    private int Row(int mbY) => (mbY & 1) * 8 * (_mbWidth + 1);

    /// <summary>svq3_decode_block; type 0/1 as in C, 2 = svq3 scan, 3 = chroma DC.</summary>
    private static bool DecodeCoefficients(ref BitReader reader, Span<short> block, int index, int type)
    {
        var br = reader;
        int intra = 3 * type >> 2;
        var scan = type switch { 1 => ZigZag, 2 => Svq3Scan, _ => ChromaDcScan };
        for (int limit = 16 >> intra; index < 16; index = limit, limit += 8)
        {
            for (uint u; (u = ReadUe(ref br)) != 0; index++)
            {
                if ((int)u < 0) return false;
                int sign = (u & 1) != 0 ? 0 : -1, v = (int)(u + 1 >> 1), run, level;
                if (type == 3)
                {
                    if (v < 3) (run, level) = (0, v);
                    else if (v < 4) (run, level) = (1, 1);
                    else
                    {
                        run = v & 3;
                        level = (v + 9 >> 2) - run;
                    }
                }
                else if (v < 16) (run, level) = (DctTables[intra * 32 + 2 * v], DctTables[intra * 32 + 2 * v + 1]);
                else if (intra != 0)
                {
                    run = v & 7;
                    level = (v >> 3) + (run == 0 ? 8 : run < 2 ? 2 : run < 5 ? 0 : -1);
                }
                else
                {
                    run = v & 15;
                    level = (v >> 4) + (run == 0 ? 4 : run < 3 ? 2 : run < 10 ? 1 : 0);
                }
                if ((index += run) >= limit) return false;
                block[scan[index]] = (short)((level ^ sign) - sign);
            }
            if (type != 2) break;
        }
        reader = br;
        return true;
    }

    private static int Pack(int x, int y) => (ushort)x | y << 16;
    private static int Median(int a, int b, int c) => Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));

    /// <summary>svq3_pred_motion for reference 1.</summary>
    private (int X, int Y) PredictMotion(int n, int width, int list)
    {
        int i = Scan8[n];
        sbyte[] refs = _refCache[list];
        int[] mv = _mvCache[list];
        int top = refs[i - 8], left = refs[i - 1], diagonal = refs[i - 8 + width], a = mv[i - 1], b = mv[i - 8], c = mv[i - 8 + width];
        if (diagonal == NotAvailable) (diagonal, c) = (refs[i - 9], mv[i - 9]);
        int matches = (diagonal == 1 ? 1 : 0) + (top == 1 ? 1 : 0) + (left == 1 ? 1 : 0);
        if (matches == 1)
        {
            int v = left == 1 ? a : top == 1 ? b : c;
            return ((short)v, v >> 16);
        }
        if (matches == 0 && top == NotAvailable && diagonal == NotAvailable && left != NotAvailable) return ((short)a, a >> 16);
        return (Median((short)a, (short)b, (short)c), Median(a >> 16, b >> 16, c >> 16));
    }

    /// <summary>svq3_mc_dir_part.</summary>
    private void Compensate(int x, int y, int width, int height, int mx, int my, int dxy, bool third, int list, bool avg)
    {
        var pic = (list == 0 ? _last : _next).F!;
        int hEdge = _mbWidth * 16, vEdge = _mbHeight * 16;
        bool emu = false;
        mx += x;
        my += y;
        if (mx < 0 || mx >= hEdge - width - 1 || my < 0 || my >= vEdge - height - 1)
        {
            emu = true;
            mx = Lib.Clip(mx, -16, hEdge - width + 15);
            my = Lib.Clip(my, -16, vEdge - height + 15);
        }
        for (int i = 0; i < 3; i++)
        {
            if (i == 1)
            {
                mx = mx + (mx < x ? 1 : 0) >> 1;
                my = my + (my < y ? 1 : 0) >> 1;
                (x, y, width, height, hEdge, vEdge) = (x >> 1, y >> 1, width >> 1, height >> 1, hEdge >> 1, vEdge >> 1);
            }
            ref var s = ref pic.Planes[i];
            ref var d = ref _cur.F!.Planes[i];
            byte[] src = s.Buffer!.Array;
            int so = s.Offset + my * s.Stride + mx, ss = s.Stride;
            if (emu)
            {
                EmulatedEdge.Copy(_edge, 0, 32, src, s.Offset, ss, width + 1, height + 1, mx, my, hEdge, vEdge, 1);
                (src, so, ss) = (_edge, 0, 32);
            }
            var from = src.AsSpan(so);
            var to = d.Buffer!.Array.AsSpan(d.Offset + y * d.Stride + x);
            if (third && dxy != 0)
            {
                if (avg) ThirdPelBlock<AvgOp>(to, d.Stride, from, ss, width, height, dxy);
                else ThirdPelBlock<PutOp>(to, d.Stride, from, ss, width, height, dxy);
            }
            else if (width == 16)
            {
                if (avg) HpelDsp.Avg16(to, d.Stride, from, ss, height, dxy);
                else HpelDsp.Put16(to, d.Stride, from, ss, height, dxy);
            }
            else if (width == 8)
            {
                if (avg) HpelDsp.Avg8(to, d.Stride, from, ss, height, dxy);
                else HpelDsp.Put8(to, d.Stride, from, ss, height, dxy);
            }
            else if (avg) HpelDsp.AvgSmall(to, d.Stride, from, ss, width, height, dxy);
            else HpelDsp.PutSmall(to, d.Stride, from, ss, width, height, dxy);
        }
    }

    private interface IOp { static abstract bool Avg { get; } }
    private readonly struct PutOp : IOp { public static bool Avg => false; }
    private readonly struct AvgOp : IOp { public static bool Avg => true; }

    /// <summary>put/avg_tpel_pixels_mcXY with dxy = X + 4 * Y.</summary>
    private static void ThirdPelBlock<T>(Span<byte> dst, int stride, ReadOnlySpan<byte> src, int ss, int width, int height, int dxy) where T : IOp
    {
        // weights of the pixel, its right, lower and lower right neighbours; the rounding and the factor to divide by 3 or 12
        var (a, b, c, d, r, f) = dxy switch
        {
            1 => (2, 1, 0, 0, 1, 683 << 5),
            2 => (1, 2, 0, 0, 1, 683 << 5),
            4 => (2, 0, 1, 0, 1, 683 << 5),
            8 => (1, 0, 2, 0, 1, 683 << 5),
            5 => (4, 3, 3, 2, 6, 2731 << 1),
            6 => (3, 4, 2, 3, 6, 2731 << 1),
            9 => (3, 2, 4, 3, 6, 2731 << 1),
            _ => (2, 3, 3, 4, 6, 2731 << 1),
        };
        int down = dxy >= 4 ? ss : 0, right = (dxy & 3) != 0 ? 1 : 0;
        for (int y = 0; y < height; y++)
        {
            var row = src.Slice(y * ss, down + right + width);
            var o = dst.Slice(y * stride, width);
            if (width >= 8 && Sse2.IsSupported)
                for (int x = 0; x < width; x += 8)
                {
                    var v = Load(row, x) * (short)a + Load(row, x + right) * (short)b + Load(row, x + down) * (short)c + Load(row, x + down + right) * (short)d + Vector128.Create((short)r);
                    v = Sse2.MultiplyHigh(v, Vector128.Create((short)f));
                    var p = Simd.PackUs(v, v);
                    if (T.Avg) p = Simd.Average(p, Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(o[x..])).AsByte());
                    BinaryPrimitives.WriteUInt64LittleEndian(o[x..], p.AsUInt64()[0]);
                }
            else
                for (int x = 0; x < width; x++)
                {
                    int v = (row[x] * a + row[x + right] * b + row[x + down] * c + row[x + down + right] * d + r) * f >> 16;
                    o[x] = (byte)(T.Avg ? o[x] + v + 1 >> 1 : v);
                }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Load(ReadOnlySpan<byte> s, int o) => Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s[o..])).AsByte()).AsInt16();

    /// <summary>svq3_mc_dir.</summary>
    private void MotionBlock(ref BitReader br, int size, int mode, int dir, bool avg)
    {
        // 0: 16x16, 1: 8x16, 2: 16x8, 3: 8x8, 4: 4x8, 5: 8x4, 6: 4x4
        int pw = (size & 5) == 4 ? 4 : 16 >> (size & 1), ph = 16 >> (size + 1) / 3, extra = mode == Predict ? -16 * 6 : 0;
        int hEdge = 6 * (_mbWidth * 16 - pw) - extra, vEdge = 6 * (_mbHeight * 16 - ph) - extra;
        int[] cache = _mvCache[dir], mvs = _cur.Mv(dir);
        for (int i = 0; i < 16; i += ph)
            for (int j = 0; j < 16; j += pw)
            {
                int bxy = 4 * _mbX + (j >> 2) + (4 * _mbY + (i >> 2)) * _bStride, x = 16 * _mbX + j, y = 16 * _mbY + i;
                int k = (j >> 2 & 1) + (i >> 1 & 2) + (j >> 1 & 4) + (i & 8), mx, my;
                if (mode != Predict) (mx, my) = PredictMotion(k, pw >> 2, dir);
                else
                {
                    int v = _next.Mv0[bxy], num = dir == 0 ? _frameNumOffset : _frameNumOffset - _prevFrameNumOffset;
                    mx = (short)v * 2 * num / _prevFrameNumOffset + 1 >> 1;
                    my = (v >> 16) * 2 * num / _prevFrameNumOffset + 1 >> 1;
                }
                mx = Lib.Clip(mx, extra - 6 * x, hEdge - 6 * x);
                my = Lib.Clip(my, extra - 6 * y, vEdge - 6 * y);
                int dx = 0, dy = 0;
                if (mode != Predict)
                {
                    dy = ReadSe(ref br);
                    dx = ReadSe(ref br);
                    if (dx != (short)dx || dy != (short)dy) throw SharpFFException.InvalidData("invalid MV vlc");
                }
                if (mode == ThirdPel)
                {
                    mx = (mx + 1 >> 1) + dx;
                    my = (my + 1 >> 1) + dy;
                    int fx = (int)((uint)(mx + 0x30000) / 3) - 0x10000, fy = (int)((uint)(my + 0x30000) / 3) - 0x10000;
                    Compensate(x, y, pw, ph, fx, fy, mx - 3 * fx + 4 * (my - 3 * fy), true, dir, avg);
                    mx += mx;
                    my += my;
                }
                else if (mode is HalfPel or Predict)
                {
                    mx = (int)((uint)(mx + 1 + 0x30000) / 3) + dx - 0x10000;
                    my = (int)((uint)(my + 1 + 0x30000) / 3) + dy - 0x10000;
                    Compensate(x, y, pw, ph, mx >> 1, my >> 1, (mx & 1) + 2 * (my & 1), false, dir, avg);
                    mx *= 3;
                    my *= 3;
                }
                else
                {
                    mx = (int)((uint)(mx + 3 + 0x60000) / 6) + dx - 0x10000;
                    my = (int)((uint)(my + 3 + 0x60000) / 6) + dy - 0x10000;
                    Compensate(x, y, pw, ph, mx, my, 0, false, dir, avg);
                    mx *= 6;
                    my *= 6;
                }
                int mv = Pack(mx, my);
                if (mode != Predict)
                {
                    int s = Scan8[k];
                    if (ph == 8 && i < 8)
                    {
                        cache[s + 8] = mv;
                        if (pw == 8 && j < 8) cache[s + 9] = mv;
                    }
                    if (pw == 8 && j < 8) cache[s + 1] = mv;
                    if (pw == 4 || ph == 4) cache[s] = mv;
                }
                for (int r = 0; r < ph >> 2; r++) mvs.AsSpan(bxy + r * _bStride, pw >> 2).Fill(mv);
            }
    }

    private void ClearVectors(int[] mv)
    {
        for (int i = 0; i < 4; i++) mv.AsSpan(4 * _mbX + (4 * _mbY + i) * _bStride, 4).Clear();
    }

    private void FillCaches()
    {
        int row = Row(_mbY) + 8 * _mbX, above = Row(_mbY + 1) + 8 * _mbX, bxy = 4 * _mbX + 4 * _mbY * _bStride;
        for (int m = 0; m < (_pictType == TypeB ? 2 : 1); m++)
        {
            int[] cache = _mvCache[m], mv = _cur.Mv(m);
            sbyte[] refs = _refCache[m];
            bool left = _mbX > 0 && _modes[row - 8 + 6] != -1;
            for (int i = 0; i < 4; i++) cache[Scan0 - 1 + i * 8] = left ? mv[bxy - 1 + i * _bStride] : 0;
            if (_mbY == 0)
            {
                refs.AsSpan(Scan0 - 9, 8).Fill(NotAvailable);
                continue;
            }
            int top = bxy - _bStride;
            bool noTop = _modes[above] == -1;
            mv.AsSpan(top, 4).CopyTo(cache.AsSpan(Scan0 - 8));
            refs.AsSpan(Scan0 - 8, 4).Fill(noTop ? (sbyte)NotAvailable : (sbyte)1);
            if (_mbX < _mbWidth - 1)
            {
                cache[Scan0 + 4 - 8] = mv[top + 4];
                refs[Scan0 + 4 - 8] = _modes[above + 8 + 6] == -1 || noTop ? (sbyte)NotAvailable : (sbyte)1;
            }
            else refs[Scan0 + 4 - 8] = NotAvailable;
            if (_mbX > 0)
            {
                cache[Scan0 - 9] = mv[top - 1];
                refs[Scan0 - 9] = _modes[above - 8 + 3] == -1 ? (sbyte)NotAvailable : (sbyte)1;
            }
            else refs[Scan0 - 9] = NotAvailable;
        }
    }

    /// <summary>svq3_decode_mb. Returns the kind of the macroblock.</summary>
    private int DecodeMacroblock(ref BitReader br, int type)
    {
        int cbp = 0, kind;
        _topAvailable = _mbY == 0 ? 0x33FF : 0xFFFF;
        _leftAvailable = _mbX == 0 ? 0x5F5F : 0xFFFF;
        if (type == 0)
        {
            uint next = _next.MbType[_mbY * _mbWidth + _mbX];
            if (_pictType == TypeP || next == uint.MaxValue)
            {
                Compensate(16 * _mbX, 16 * _mbY, 16, 16, 0, 0, 0, false, 0, false);
                if (_pictType == TypeB) Compensate(16 * _mbX, 16 * _mbY, 16, 16, 0, 0, 0, false, 1, true);
                kind = Skip;
            }
            else
            {
                int size = (int)Math.Min(next, 6);
                MotionBlock(ref br, size, Predict, 0, false);
                MotionBlock(ref br, size, Predict, 1, true);
                kind = Inter;
            }
        }
        else if (type < 8)
        {
            int mode = _thirdPel && _halfPel == !br.ReadBit() ? ThirdPel : _halfPel && _thirdPel == !br.ReadBit() ? HalfPel : FullPel;
            FillCaches();
            if (_pictType == TypeP) MotionBlock(ref br, type - 1, mode, 0, false);
            else
            {
                if (type != 2) MotionBlock(ref br, 0, mode, 0, false);
                else ClearVectors(_cur.Mv0);
                if (type != 1) MotionBlock(ref br, 0, mode, 1, type == 3);
                else ClearVectors(_cur.Mv1);
            }
            kind = Inter;
        }
        else if (type is 8 or 33)
        {
            ReadIntraModes(ref br, type);
            kind = Intra4;
        }
        else
        {
            int t = type - 9;
            _mode16 = CheckIntraMode((t & 3) switch { 0 => 0, 1 => 2, 2 => 1, _ => 3 });
            cbp = (t >> 2) switch { 0 => 0, 1 => 16, 2 => 32, 3 => 15, 4 => 31, _ => 47 };
            kind = Intra16;
        }

        if (kind != Inter && _pictType != TypeI)
        {
            ClearVectors(_cur.Mv0);
            if (_pictType == TypeB) ClearVectors(_cur.Mv1);
        }
        if (kind != Intra4) _modes.AsSpan(Row(_mbY) + 8 * _mbX, 8).Fill(H264Pred.Dc);
        bool coded = kind != Skip || _pictType == TypeB;
        if (coded) Array.Clear(_nonZero);
        if (kind != Intra16 && coded)
        {
            uint v = ReadUe(ref br);
            if (v >= 48) throw SharpFFException.InvalidData("invalid coded block pattern");
            cbp = kind == Intra4 ? H264Tables.GolombToIntra4x4Cbp[(int)v] : H264Tables.GolombToInterCbp[(int)v];
        }
        if (kind == Intra16 || _pictType != TypeI && _adaptiveQuant && cbp != 0)
        {
            _qscale += ReadSe(ref br);
            if ((uint)_qscale > 31) throw SharpFFException.InvalidData("invalid qscale");
        }
        if (kind == Intra16)
        {
            Array.Clear(_lumaDc);
            if (!DecodeCoefficients(ref br, _lumaDc, 0, 1)) throw SharpFFException.InvalidData("error while decoding intra luma dc");
        }
        if (cbp != 0) ReadResidual(ref br, cbp, kind);
        _cbp = cbp;
        _cur.MbType[_mbY * _mbWidth + _mbX] = 6; // only relevant with low delay, where C stores flags that are all above 6
        if ((kind & (Intra4 | Intra16)) != 0) _chromaMode = CheckIntraMode(H264Pred.Dc8);
        return kind;
    }

    private void ReadResidual(ref BitReader br, int cbp, int kind)
    {
        int index = kind == Intra16 ? 1 : 0, type = _qscale < 24 && kind == Intra4 ? 2 : 1;
        for (int i = 0; i < 4; i++)
        {
            if ((cbp & 1 << i) == 0) continue;
            for (int j = 0; j < 4; j++)
            {
                int k = index != 0 ? (j & 1) + 2 * (i & 1) + 2 * (j & 2) + 4 * (i & 2) : 4 * i + j;
                _nonZero[k] = true;
                if (!DecodeCoefficients(ref br, _mb.AsSpan(16 * k, 16), index, type)) throw SharpFFException.InvalidData("error while decoding block");
            }
        }
        if ((cbp & 0x30) == 0) return;
        for (int i = 1; i < 3; i++)
            if (!DecodeCoefficients(ref br, _mb.AsSpan(256 * i, 64), 0, 3)) throw SharpFFException.InvalidData("error while decoding chroma dc block");
        if ((cbp & 0x20) == 0) return;
        for (int i = 1; i < 3; i++)
            for (int k = 16 * i; k < 16 * i + 4; k++)
            {
                _nonZero[k] = true;
                if (!DecodeCoefficients(ref br, _mb.AsSpan(16 * k, 16), 1, 1)) throw SharpFFException.InvalidData("error while decoding chroma ac block");
            }
    }

    private void ReadIntraModes(ref BitReader br, int type)
    {
        sbyte[] cache = _modeCache;
        int row = Row(_mbY) + 8 * _mbX;
        cache.AsSpan().Fill(-1);
        if (type == 8)
        {
            if (_mbX > 0)
            {
                for (int i = 0; i < 4; i++) cache[Scan0 - 1 + i * 8] = _modes[row - 8 + 6 - i];
                if (cache[Scan0 - 1] == -1) _leftAvailable = 0x5F5F;
            }
            if (_mbY > 0)
            {
                _modes.AsSpan(Row(_mbY + 1) + 8 * _mbX, 4).CopyTo(cache.AsSpan(4));
                if (cache[4] == -1) _topAvailable = 0x33FF;
            }
            for (int i = 0; i < 16; i += 2)
            {
                uint v = ReadUe(ref br);
                if (v >= 25) throw SharpFFException.InvalidData("invalid luma prediction");
                int left = Scan8[i] - 1, top = Scan8[i] - 8;
                cache[left + 1] = Pred1[((cache[top] + 1) * 6 + cache[left] + 1) * 5 + Pred0[2 * (int)v]];
                // an invalid first mode makes the table access of C read the first row, the check follows
                cache[left + 2] = Pred1[((cache[top + 1] + 1) * 6 + cache[left + 1] + 1) * 5 + Pred0[2 * (int)v + 1]];
                if (cache[left + 1] == -1 || cache[left + 2] == -1) throw SharpFFException.InvalidData("weird prediction");
            }
        }
        else
            for (int i = 0; i < 4; i++) cache.AsSpan(Scan0 + 8 * i, 4).Fill(H264Pred.Dc);

        cache.AsSpan(4 + 8 * 4, 4).CopyTo(_modes.AsSpan(row));
        (_modes[row + 4], _modes[row + 5], _modes[row + 6]) = (cache[7 + 8 * 3], cache[7 + 8 * 2], cache[7 + 8 * 1]);
        if (type == 8)
        {
            CheckIntra4Modes();
            _topAvailable = _mbY == 0 ? 0x33FF : 0xFFFF;
            _leftAvailable = _mbX == 0 ? 0x5F5F : 0xFFFF;
        }
        else
        {
            for (int i = 0; i < 4; i++) cache.AsSpan(Scan0 + 8 * i, 4).Fill(H264Pred.Dc128);
            (_topAvailable, _leftAvailable) = (0x33FF, 0x5F5F);
        }
    }

    /// <summary>ff_h264_check_intra4x4_pred_mode; C ignores its errors.</summary>
    private void CheckIntra4Modes()
    {
        sbyte[] cache = _modeCache;
        if ((_topAvailable & 0x8000) == 0)
            for (int i = Scan0; i < Scan0 + 4; i++)
            {
                if (cache[i] == H264Pred.Dc) cache[i] = H264Pred.LeftDc;
                else if (cache[i] is not (H264Pred.Hor or H264Pred.HorUp)) return;
            }
        if ((_leftAvailable & 0x8000) == 0)
            for (int i = Scan0; i < Scan0 + 32; i += 8)
            {
                if (cache[i] == H264Pred.Dc) cache[i] = H264Pred.TopDc;
                else if (cache[i] == H264Pred.LeftDc) cache[i] = H264Pred.Dc128;
                else if (cache[i] is not (H264Pred.Vert or H264Pred.DownLeft or H264Pred.VertLeft)) return;
            }
    }

    /// <summary>ff_h264_check_intra_pred_mode.</summary>
    private int CheckIntraMode(int mode)
    {
        if ((_topAvailable & 0x8000) == 0) mode = mode switch { H264Pred.Dc8 => H264Pred.LeftDc8, H264Pred.Hor8 => H264Pred.Hor8, _ => -1 };
        if (mode >= 0 && (_leftAvailable & 0x8080) != 0x8080)
            mode = mode switch { H264Pred.Dc8 => H264Pred.TopDc8, H264Pred.Vert8 => H264Pred.Vert8, H264Pred.LeftDc8 => H264Pred.Dc1288, _ => -1 };
        return mode >= 0 ? mode : throw SharpFFException.InvalidData("invalid intra prediction mode");
    }

    /// <summary>hl_decode_mb.</summary>
    private void Reconstruct(int kind)
    {
        var f = _cur.F!;
        ref var py = ref f.Planes[0];
        byte[] luma = py.Buffer!.Array;
        int ls = py.Stride, y = py.Offset + (_mbY * ls + _mbX) * 16;
        if ((kind & (Intra4 | Intra16)) != 0)
        {
            for (int i = 1; i < 3; i++)
            {
                ref var p = ref f.Planes[i];
                H264Pred.PredChroma<Px8>(p.Buffer!.Array, p.Offset + (_mbY * p.Stride + _mbX) * 8, p.Stride, 8, _chromaMode);
            }
            if (kind == Intra4)
                for (int i = 0; i < 16; i++)
                {
                    int s = Scan8[i], o = y + ((s & 7) - 4) * 4 + ((s >> 3) - 1) * 4 * ls, mode = _modeCache[s];
                    if (mode == H264Pred.DownLeft) DownLeft(luma, o, ls);
                    else H264Pred.Pred4x4<Px8>(luma, o, ls, mode, o + 4 - ls);
                    if (_nonZero[i]) AddIdct(luma.AsSpan(o), _mb.AsSpan(i * 16, 16), ls, _qscale, 0);
                }
            else
            {
                if (_mode16 == H264Pred.Plane8) RvPred.Pred16x16PlaneCompat8C(luma.H(y), ls, 1, 0);
                else H264Pred.Pred16x16<Px8>(luma, y, ls, _mode16);
                LumaDc();
            }
        }
        if (kind != Intra4)
            for (int i = 0; i < 16; i++)
            {
                if (!_nonZero[i] && _mb[i * 16] == 0) continue;
                int s = Scan8[i];
                AddIdct(luma.AsSpan(y + ((s & 7) - 4) * 4 + ((s >> 3) - 1) * 4 * ls), _mb.AsSpan(i * 16, 16), ls, _qscale, kind == Intra16 ? 1 : 0);
            }
        if ((_cbp & 0x30) == 0) return;
        int qp = _qscale + 12 < 30 ? _qscale : ChromaQp[_qscale + 12 - 30] - 12;
        for (int i = 1; i < 3; i++)
        {
            var mb = _mb.AsSpan(256 * i, 64);
            int a = mb[0], b = mb[16], c = mb[32], d = mb[48], e = a - b;
            a += b;
            b = c - d;
            c += d;
            // dequant4_coeff[4][0] is 1024
            (mb[0], mb[16], mb[32], mb[48]) = ((short)(a + c << 3), (short)(e + b << 3), (short)(a - c << 3), (short)(e - b << 3));
            ref var p = ref f.Planes[i];
            int o = p.Offset + (_mbY * p.Stride + _mbX) * 8;
            for (int k = 0; k < 4; k++)
                if (_nonZero[16 * i + k] || mb[k * 16] != 0)
                    AddIdct(p.Buffer!.Array.AsSpan(o + (k & 1) * 4 + (k >> 1) * 4 * p.Stride), mb.Slice(k * 16, 16), p.Stride, qp, 2);
        }
    }

    private static void DownLeft(byte[] b, int o, int stride)
    {
        int top = o - stride;
        int v0 = b[o + stride - 1] + b[top + 1] >> 1, v1 = b[o + 2 * stride - 1] + b[top + 2] >> 1, v2 = b[o + 3 * stride - 1] + b[top + 3] >> 1;
        uint fill = (uint)v2 * 0x01010101;
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), fill & 0xFFFF0000 | (uint)(v1 << 8 | v0));
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o + stride), fill & 0xFFFFFF00 | (uint)v1);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o + 2 * stride), fill);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o + 3 * stride), fill);
    }

    /// <summary>svq3_luma_dc_dequant_idct_c.</summary>
    private void LumaDc()
    {
        uint qmul = (uint)DequantCoeff[_qscale];
        Span<int> t = stackalloc int[16];
        for (int i = 0; i < 4; i++)
        {
            var s = _lumaDc.AsSpan(4 * i, 4);
            int z0 = 13 * (s[0] + s[2]), z1 = 13 * (s[0] - s[2]), z2 = 7 * s[1] - 17 * s[3], z3 = 17 * s[1] + 7 * s[3];
            (t[4 * i], t[4 * i + 1], t[4 * i + 2], t[4 * i + 3]) = (z0 + z3, z1 + z2, z1 - z2, z0 - z3);
        }
        for (int i = 0; i < 4; i++)
        {
            int o = 16 * ((i & 1) + (i >> 1) * 4);
            int z0 = 13 * (t[i] + t[8 + i]), z1 = 13 * (t[i] - t[8 + i]), z2 = 7 * t[4 + i] - 17 * t[12 + i], z3 = 17 * t[4 + i] + 7 * t[12 + i];
            _mb[o] = (short)((int)((uint)(z0 + z3) * qmul + 0x80000) >> 20);
            _mb[o + 16 * 2] = (short)((int)((uint)(z1 + z2) * qmul + 0x80000) >> 20);
            _mb[o + 16 * 8] = (short)((int)((uint)(z1 - z2) * qmul + 0x80000) >> 20);
            _mb[o + 16 * 10] = (short)((int)((uint)(z0 - z3) * qmul + 0x80000) >> 20);
        }
    }

    /// <summary>svq3_add_idct_c.</summary>
    private static void AddIdct(Span<byte> dst, Span<short> block, int stride, int qp, int mode)
    {
        int qmul = DequantCoeff[qp], dc = 0;
        if (mode != 0)
        {
            dc = 13 * 13 * (mode == 1 ? 1538 * block[0] : qmul * (block[0] >> 3) / 2);
            block[0] = 0;
        }
        var (lo, hi) = (Vector128.Create<short>(block[..8]), Vector128.Create<short>(block[8..]));
        block.Clear();
        var (a, b, c, d) = (Vector128.WidenLower(lo), Vector128.WidenUpper(lo), Vector128.WidenLower(hi), Vector128.WidenUpper(hi));
        Simd.Transpose4(ref a, ref b, ref c, ref d);
        Butterfly(ref a, ref b, ref c, ref d);
        // the C code stores the result of the first pass in 16 bits
        (a, b, c, d) = (a << 16 >> 16, b << 16 >> 16, c << 16 >> 16, d << 16 >> 16);
        Simd.Transpose4(ref a, ref b, ref c, ref d);
        Butterfly(ref a, ref b, ref c, ref d);
        var round = Vector128.Create(dc + 0x80000);
        Add(dst, a * qmul + round >> 20);
        Add(dst[stride..], b * qmul + round >> 20);
        Add(dst[(2 * stride)..], c * qmul + round >> 20);
        Add(dst[(3 * stride)..], d * qmul + round >> 20);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterfly(ref Vector128<int> a, ref Vector128<int> b, ref Vector128<int> c, ref Vector128<int> d)
    {
        var (z0, z1, z2, z3) = ((a + c) * 13, (a - c) * 13, b * 7 - d * 17, b * 17 + d * 7);
        (a, b, c, d) = (z0 + z3, z1 + z2, z1 - z2, z0 - z3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add(Span<byte> dst, Vector128<int> v)
    {
        v += Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt32LittleEndian(dst)).AsByte())).AsInt32();
        var s = Simd.PackSs(v, v);
        BinaryPrimitives.WriteUInt32LittleEndian(dst, Simd.PackUs(s, s).AsUInt32()[0]);
    }
}
