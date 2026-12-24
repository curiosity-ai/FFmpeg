// Port of libavcodec/vp3.c: headers, frame level code and reconstruction (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using FFmpeg.Codec.Dsp;
using FFmpeg.Codec.Images;
using FFmpeg.Codec.MpegVideo;
using FFmpeg.Util;

namespace FFmpeg.Codec.Vpx;

/// <summary>On2 VP3, VP4 and Theora.</summary>
internal sealed partial class Vp3Decoder : Decoder
{
    private const int MaxLongBitRun = 4129;
    private const byte InterNoMv = 0, Intra = 1, InterPlusMv = 2, InterLastMv = 3, InterPriorLast = 4, UsingGolden = 5, GoldenMv = 6, InterFourMv = 7, Copy = 8;

    /// <summary>What the headers define.</summary>
    private sealed class Setup
    {
        /// <summary>Luma, then chroma.</summary>
        public readonly ushort[] DcScale = new ushort[2 * 64];
        public readonly uint[] AcScale = new uint[64];
        public readonly byte[] BaseMatrix = new byte[384 * 64];
        /// <summary>Indexed by inter * 3 + plane, then the range.</summary>
        public readonly byte[] RangeCount = new byte[6], RangeSize = new byte[6 * 64];
        public readonly ushort[] RangeBase = new ushort[6 * 64];
        public readonly byte[] FilterLimit = new byte[64];
        public readonly Vlc[] CoeffVlc = new Vlc[80];
    }

    private static readonly Vlc s_superblockRun = LengthVlc(6, Vp3Tables.SuperblockRunLens, 1), s_fragmentRun = LengthVlc(5, Vp3Tables.FragmentRunLens, 0);
    private static readonly Vlc s_modeCode = LengthVlc(4, Vp3Tables.ModeCodeLens, 0), s_motionVector = PairVlc(6, Vp3Tables.MotionVectorVlc, -31);
    private static Setup? s_vp31, s_vp4;

    private static ReadOnlySpan<byte> HilbertX => [0, 1, 1, 0, 0, 0, 1, 1, 2, 2, 3, 3, 3, 2, 2, 3];
    private static ReadOnlySpan<byte> HilbertY => [0, 0, 1, 1, 2, 3, 3, 2, 2, 3, 3, 2, 1, 1, 0, 0];

    private readonly bool _isTheora;
    private readonly PtsCorrection[] _pts = [new()];
    private int _theora, _version;
    private bool _theoraHeader, _theoraTables, _flipped, _initialized;
    private Setup _setup = new();
    private int _width, _height, _offsetX, _offsetY;
    private int _shiftX, _shiftY;
    private bool _keyframe;
    private readonly int[] _qps = [-1, -1, -1];
    private int _numQps, _limit;
    /// <summary>[quantizer index][inter][plane][64], coefficients transposed.</summary>
    private readonly short[] _qmat = new short[3 * 2 * 3 * 64];
    private readonly byte[] _scan = new byte[64];

    private Frame? _golden, _last, _current;
    private readonly short[] _block = new short[64];
    private readonly byte[] _emu = new byte[9 * 16 + 16];

    public override (int Width, int Height) CodedSize => (_width, _height);
    private int _ySbWidth, _ySbHeight, _cSbWidth, _cSbHeight, _sbCount, _mbWidth, _mbHeight;
    private readonly int[] _fragWidth = new int[2], _fragHeight = new int[2], _fragStart = new int[3];
    private int _fragCount;

    public Vp3Decoder(CodecParameters par, CodecOptions options, bool theora) : base(par, options)
    {
        _isTheora = theora;
        for (int i = 0; i < 64; i++)
        {
            int z = Zigzag8x8[i];
            _scan[i] = (byte)(z >> 3 | (z & 7) << 3);
        }
        Par.PixelFormat = PixelFormat.Yuv420p;
        if (theora) InitFromHeaders(Par.ExtraData);
        else
        {
            _version = Par.CodecTag switch { 0x30335056 => 0, 0x30345056 => 3, _ => 1 }; // VP30, VP40
            Init();
        }
    }

    private static ReadOnlySpan<byte> Zigzag8x8 =>
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
    ];

    private static Vlc LengthVlc(int bits, ReadOnlySpan<byte> lengths, int offset)
    {
        Span<sbyte> l = stackalloc sbyte[lengths.Length];
        for (int i = 0; i < l.Length; i++) l[i] = (sbyte)lengths[i];
        return Vlc.FromLengths(bits, l, default, offset);
    }

    /// <summary>A table of (symbol, length) pairs.</summary>
    private static Vlc PairVlc(int bits, ReadOnlySpan<byte> pairs, int offset)
    {
        int n = pairs.Length / 2;
        Span<sbyte> l = stackalloc sbyte[n];
        Span<int> s = stackalloc int[n];
        for (int i = 0; i < n; i++) (s[i], l[i]) = (pairs[2 * i], (sbyte)pairs[2 * i + 1]);
        return Vlc.FromLengths(bits, l, s, offset);
    }

    private static Setup DefaultSetup(bool vp4)
    {
        var s = new Setup();
        (vp4 ? Vp3Tables.Vp4Dequant : Vp3Tables.IntraYDequant).CopyTo(s.BaseMatrix);
        (vp4 ? Vp3Tables.Vp4Dequant : Vp3Tables.IntraCDequant).CopyTo(s.BaseMatrix.AsSpan(64));
        (vp4 ? Vp3Tables.Vp4Dequant : Vp3Tables.InterDequant).CopyTo(s.BaseMatrix.AsSpan(128));
        (vp4 ? Vp3Tables.Vp4FilterLimitValues : Vp3Tables.FilterLimitValues).CopyTo(s.FilterLimit);
        for (int i = 0; i < 64; i++)
        {
            s.DcScale[i] = (vp4 ? Vp3Tables.Vp4YDcScaleFactor : Vp3Tables.DcScaleFactor)[i];
            s.DcScale[64 + i] = (vp4 ? Vp3Tables.Vp4UvDcScaleFactor : Vp3Tables.DcScaleFactor)[i];
            s.AcScale[i] = (vp4 ? Vp3Tables.Vp4AcScaleFactor : Vp3Tables.AcScaleFactor)[i];
        }
        for (int k = 0; k < 6; k++)
        {
            s.RangeCount[k] = 1;
            s.RangeSize[k * 64] = 63;
            s.RangeBase[k * 64] = s.RangeBase[k * 64 + 1] = (ushort)(k >= 3 ? 2 : k > 0 ? 1 : 0);
        }
        for (int i = 0; i < 80; i++) s.CoeffVlc[i] = PairVlc(11, (vp4 ? Vp3Tables.Vp4Bias : Vp3Tables.Bias).Slice(i * 64, 64), 0);
        return s;
    }

    /// <summary>vp3_decode_init: everything that depends on the size and the pixel format.</summary>
    private void Init()
    {
        int codedWidth = _isTheora ? _width : Par.Width, codedHeight = _isTheora ? _height : Par.Height;
        (_width, _height) = (MathUtil.Align(codedWidth, 16), MathUtil.Align(codedHeight, 16));
        if (_width < 18) throw FFmpegException.NotSupported("VP3 pictures narrower than 18 pixels");
        if (!ImageUtil.SizeOk(_width, _height)) throw FFmpegException.InvalidData("invalid picture size");
        Par.ChromaLocation = 2; // AVCHROMA_LOC_CENTER
        _qps.AsSpan().Fill(-1);
        var d = PixelFormats.Get(Par.PixelFormat);
        (_shiftX, _shiftY) = (d.Log2ChromaW, d.Log2ChromaH);
        (_ySbWidth, _ySbHeight) = ((_width + 31) / 32, (_height + 31) / 32);
        (_cSbWidth, _cSbHeight) = (((_width >> _shiftX) + 31) / 32, ((_height >> _shiftY) + 31) / 32);
        _sbCount = _ySbWidth * _ySbHeight + 2 * _cSbWidth * _cSbHeight;
        (_mbWidth, _mbHeight) = (_width / 16, _height / 16);
        (_fragWidth[0], _fragHeight[0]) = (_width / 8, _height / 8);
        (_fragWidth[1], _fragHeight[1]) = (_fragWidth[0] >> _shiftX, _fragHeight[0] >> _shiftY);
        int y = _fragWidth[0] * _fragHeight[0], c = _fragWidth[1] * _fragHeight[1];
        _fragCount = y + 2 * c;
        (_fragStart[1], _fragStart[2]) = (y, y + c);
        if (!_theoraTables) _setup = _version >= 2 ? s_vp4 ??= DefaultSetup(true) : s_vp31 ??= DefaultSetup(false);
        AllocTables();
        _initialized = true;
    }

    // ---------------------------------------------------------------- Theora headers

    /// <summary>vp3_decode_end, before new headers are used.</summary>
    private void End()
    {
        ReleaseFrames();
        _theoraTables = _initialized = false;
    }

    /// <summary>avpriv_split_xiph_headers.</summary>
    private static bool SplitXiph(ReadOnlySpan<byte> d, int firstSize, Span<Range> parts)
    {
        if (d.Length >= 6 && BinaryPrimitives.ReadUInt16BigEndian(d) == firstSize)
        {
            int pos = 0;
            for (int i = 0; i < 3; i++)
            {
                if (d.Length - pos < 2) return false;
                int len = BinaryPrimitives.ReadUInt16BigEndian(d[pos..]);
                pos += 2;
                if (len > d.Length - pos) return false;
                parts[i] = pos..(pos + len);
                pos += len;
            }
            return true;
        }
        if (d.Length < 3 || d[0] != 2) return false;
        int p = 1, total = 3;
        Span<int> size = stackalloc int[2];
        for (int i = 0; i < 2; i++, p++)
        {
            for (; p < d.Length && d[p] == 0xff; p++)
            {
                size[i] += 0xff;
                total += 0x100;
            }
            if (p >= d.Length) return false;
            size[i] += d[p];
            total += d[p];
            if (total > d.Length) return false;
        }
        parts[0] = p..(p + size[0]);
        parts[1] = (p + size[0])..(p + size[0] + size[1]);
        parts[2] = (p + size[0] + size[1])..d.Length;
        return true;
    }

    private void InitFromHeaders(ReadOnlySpan<byte> headers)
    {
        Par.PixelFormat = PixelFormat.Yuv420p;
        _theora = 1;
        if (headers.IsEmpty) throw FFmpegException.InvalidData("Missing extradata!");
        Span<Range> parts = stackalloc Range[3];
        if (!SplitXiph(headers, 42, parts)) throw FFmpegException.InvalidData("Corrupt extradata");
        for (int i = 0; i < 3; i++)
        {
            var h = headers[parts[i]];
            if (h.IsEmpty) continue;
            var br = new BitReader(h);
            uint type = br.Read(8);
            br.Skip(48); // "theora"
            if (type == 0x80) DecodeHeader(ref br);
            else if (type == 0x82) DecodeTables(ref br);
            else if (type != 0x81) Log.Error($"Unknown Theora config packet: {type & ~0x80}");
            if (_theora < 0x030200) break;
        }
        Init();
    }

    private void DecodeHeader(ref BitReader br)
    {
        if (br.BitsLeft < 206) throw FFmpegException.InvalidData("Theora header too short");
        _theoraHeader = false;
        _theora = (int)br.Read(24);
        if (_theora == 0) _theora = 1;
        // 3.2.0 aka alpha3 has the same frame orientation as VP3, earlier versions are flipped
        if (_theora < 0x030200) _flipped = true;
        int width = (int)br.Read(16) << 4, height = (int)br.Read(16) << 4, visibleW = width, visibleH = height, offsetX = 0, offsetY = 0;
        (_width, _height) = (width, height);
        if (_theora >= 0x030200)
        {
            visibleW = (int)br.Read(24);
            visibleH = (int)br.Read(24);
            offsetX = (int)br.Read(8);
            offsetY = (int)br.Read(8); // from the bottom
        }
        if (!ImageUtil.SizeOk(visibleW, visibleH) || visibleW + offsetX > width || visibleH + offsetY > height ||
            visibleW + 512 < width || visibleH + 512 < height || visibleW < 18)
            throw FFmpegException.InvalidData($"Invalid frame dimensions - w:{visibleW} h:{visibleH} x:{offsetX} y:{offsetY} ({width}x{height}).");
        int num = (int)br.Read(32), den = (int)br.Read(32);
        if (num != 0 && den != 0)
        {
            if (num < 0 || den < 0) throw FFmpegException.InvalidData("Invalid framerate");
            Par.FrameRate = Rational.Reduce(num, den, 1 << 30);
        }
        num = (int)br.Read(24);
        den = (int)br.Read(24);
        if (num != 0 && den != 0) Par.SampleAspectRatio = Rational.Reduce(num, den, 1 << 30);
        if (_theora < 0x030200) br.Skip(5); // keyframe frequency force
        uint colorspace = br.Read(8);
        br.Skip(24 + 6); // bitrate, quality hint
        if (_theora >= 0x030200)
        {
            br.Skip(5);
            Par.PixelFormat = br.Read(2) switch
            {
                0 => PixelFormat.Yuv420p,
                2 => PixelFormat.Yuv422p,
                3 => PixelFormat.Yuv444p,
                _ => throw FFmpegException.InvalidData("Invalid pixel format"),
            };
            br.Skip(3);
        }
        else Par.PixelFormat = PixelFormat.Yuv420p;
        if (width < 18) throw FFmpegException.NotSupported("VP3 pictures narrower than 18 pixels");
        ImageUtil.SetDimensions(Par, visibleW, visibleH);
        (_offsetX, _offsetY) = (offsetX, height - visibleH - offsetY); // now from the top
        if (colorspace is 1 or 2) (Par.ColorPrimaries, Par.ColorSpace, Par.ColorTransfer) = (colorspace == 1 ? 4 : 5, 5, 1);
        _theoraHeader = true;
    }

    private void DecodeTables(ref BitReader br)
    {
        if (!_theoraHeader) throw FFmpegException.InvalidData("Theora tables without header");
        var s = new Setup();
        _setup.FilterLimit.CopyTo(s.FilterLimit, 0); // kept when the header has none
        bool alpha3 = _theora >= 0x030200;
        if (alpha3)
        {
            int bits = (int)br.Read(3);
            if (bits != 0)
                for (int i = 0; i < 64; i++) s.FilterLimit[i] = (byte)br.Read(bits);
        }
        int n = alpha3 ? (int)br.Read(4) + 1 : 16;
        for (int i = 0; i < 64; i++) s.AcScale[i] = br.Read(n);
        n = alpha3 ? (int)br.Read(4) + 1 : 16;
        for (int i = 0; i < 64; i++) s.DcScale[i] = s.DcScale[64 + i] = (ushort)br.Read(n);
        int matrices = alpha3 ? (int)br.Read(9) + 1 : 3;
        if (matrices > 384) throw FFmpegException.InvalidData("invalid number of base matrixes");
        for (int i = 0; i < matrices * 64; i++) s.BaseMatrix[i] = (byte)br.Read(8);
        for (int k = 0; k < 6; k++)
        {
            bool inter = k >= 3;
            if (k > 0 && !br.ReadBit())
            {
                int from = inter && br.ReadBit() ? k - 3 : k - 1;
                s.RangeCount[k] = s.RangeCount[from];
                s.RangeSize.AsSpan(from * 64, 64).CopyTo(s.RangeSize.AsSpan(k * 64));
                s.RangeBase.AsSpan(from * 64, 64).CopyTo(s.RangeBase.AsSpan(k * 64));
                continue;
            }
            int range = 0, qi = 0;
            while (true)
            {
                int i = (int)br.Read(BitOperations.Log2((uint)(matrices - 1) | 1) + 1);
                if (i >= matrices) throw FFmpegException.InvalidData("invalid base matrix index");
                s.RangeBase[k * 64 + range] = (ushort)i;
                if (qi >= 63) break;
                i = (int)br.Read(BitOperations.Log2((uint)(63 - qi) | 1) + 1) + 1;
                s.RangeSize[k * 64 + range++] = (byte)i;
                qi += i;
            }
            if (qi > 63) throw FFmpegException.InvalidData($"invalid qi {qi} > 63");
            s.RangeCount[k] = (byte)range;
        }
        var lengths = new sbyte[32];
        var symbols = new int[32];
        for (int i = 0; i < 80; i++)
        {
            int count = 0;
            ReadHuffmanTree(ref br, 0, lengths, symbols, ref count);
            s.CoeffVlc[i] = Vlc.FromLengths(11, lengths.AsSpan(0, count), symbols.AsSpan(0, count));
        }
        _setup = s;
        _theoraTables = true;
    }

    private static void ReadHuffmanTree(ref BitReader br, int length, sbyte[] lengths, int[] symbols, ref int count)
    {
        if (br.ReadBit())
        {
            if (count >= 32) throw FFmpegException.InvalidData("huffman tree overflow");
            symbols[count] = (int)br.Read(5);
            lengths[count++] = (sbyte)length;
            return;
        }
        if (length >= 31) throw FFmpegException.InvalidData("huffman tree overflow");
        ReadHuffmanTree(ref br, length + 1, lengths, symbols, ref count);
        ReadHuffmanTree(ref br, length + 1, lengths, symbols, ref count);
    }

    // ---------------------------------------------------------------- frames

    private void Release(ref Frame? f)
    {
        var old = f;
        f = null;
        if (old is not null && old != _golden && old != _last && old != _current) Recycle(old);
    }

    private void ReleaseFrames()
    {
        Release(ref _golden);
        Release(ref _last);
        Release(ref _current);
    }

    protected override void ResetState()
    {
        ReleaseFrames();
        _pts[0] = new();
    }

    protected override void Dispose(bool disposing)
    {
        ReleaseFrames();
        base.Dispose(disposing);
    }

    private Frame NewPicture()
    {
        var f = NewFrame();
        f.AllocVideo(Par.PixelFormat, _width, _height, pool: Pictures);
        ImageUtil.SetProps(f, Par);
        f.IsKey = _keyframe;
        f.PictureType = _keyframe ? PictureType.I : PictureType.P;
        return f;
    }

    private void InitDequantizer(int index)
    {
        var s = _setup;
        int q = _qps[index], acScale = (int)s.AcScale[q];
        for (int k = 0; k < 6; k++)
        {
            int inter = k / 3, sum = 0, r = 0, dcScale = s.DcScale[(k % 3 != 0 ? 64 : 0) + q], bias = (1 + inter) * 3;
            for (; r < s.RangeCount[k]; r++)
            {
                sum += s.RangeSize[k * 64 + r];
                if (q <= sum) break;
            }
            int size = s.RangeSize[k * 64 + r], start = sum - size, a = s.RangeBase[k * 64 + r] * 64, b = s.RangeBase[k * 64 + r + 1] * 64;
            var m = _qmat.AsSpan((index * 6 + k) * 64, 64);
            for (int i = 0; i < 64; i++)
            {
                int coeff = (2 * (sum - q) * s.BaseMatrix[a + i] - 2 * (start - q) * s.BaseMatrix[b + i] + size) / (2 * size);
                int min = 8 << (inter + (i == 0 ? 1 : 0));
                m[i >> 3 | (i & 7) << 3] = (short)(i == 0 || _version < 2 ? Math.Clamp((i != 0 ? acScale : dcScale) * coeff / 100 * 4, min, 4096) : (acScale * (coeff - bias) / 100 + bias) * 4);
            }
            m[0] = _qmat[k * 64]; // all DC coefficients use the same quantizer
        }
    }

    protected override void Decode(Packet packet)
    {
        if (_isTheora && packet.SideData is not null && packet.GetSideData(PacketSideDataType.NewExtradata) is { } headers)
        {
            End();
            InitFromHeaders(headers);
        }
        if (packet.Size == 0) return;
        var br = new BitReader(packet.PaddedData, packet.Size);
        if (_isTheora && br.ReadBit())
        {
            uint type = br.Read(7);
            br.Skip(48);
            if (type is not (0 or 2)) throw FFmpegException.InvalidData("Header packet passed to frame decoder, skipping");
            End();
            if (type == 0) DecodeHeader(ref br); else DecodeTables(ref br);
            Init();
            return;
        }
        if (!_initialized) throw FFmpegException.InvalidData("Data packet without prior valid headers");
        DecodeFrame(ref br);
        var f = NewFrame();
        f.Ref(_current!);
        (f.Width, f.Height) = (Par.Width, Par.Height);
        if ((_offsetX | _offsetY) != 0) Crop(f);
        SetTiming(f, packet);
        if ((f.Flags & FrameFlags.Discard) == 0) f.BestEffortTimestamp = _pts[0].Guess(packet.Pts, packet.Dts);
        Output(f);
    }

    private void Crop(Frame f)
    {
        var planes = f.Planes;
        for (int p = 0; p < 3; p++)
            planes[p].Offset += (_offsetY >> (p > 0 ? _shiftY : 0)) * planes[p].Stride + (_offsetX >> (p > 0 ? _shiftX : 0));
    }

    private void DecodeFrame(ref BitReader br)
    {
        _keyframe = !br.ReadBit();
        if (!_isTheora) br.Skip(1);
        int q0 = _qps[0], q1 = _qps[1], q2 = _qps[2];
        _numQps = 0;
        do _qps[_numQps++] = (int)br.Read(6); while (_theora >= 0x030200 && _numQps < 3 && br.ReadBit());
        for (int i = _numQps; i < 3; i++) _qps[i] = -1;
        _limit = _setup.FilterLimit[_qps[0]];
        for (int i = 0; i < _numQps; i++)
            if (_qps[i] != (i == 0 ? q0 : i == 1 ? q1 : q2) || _qps[0] != q0) InitDequantizer(i);

        Release(ref _last);
        (_last, _current) = (_current, NewPicture());
        try
        {
            if (_keyframe)
            {
                if (!_isTheora)
                {
                    br.Skip(8);
                    if (_version != 0)
                    {
                        _version = (int)br.Read(5);
                    }
                }
                if (_version != 0 || _isTheora)
                {
                    if (br.ReadBit()) Log.Error("Warning, unsupported keyframe coding type?!");
                    br.Skip(2);
                    if (_version >= 2 && !_isTheora) br.Skip(8 + 8 + 16 + 2); // size in macroblocks, scaling, reserved
                }
                var old = _golden;
                _golden = _current;
                Release(ref old);
            }
            else if (_golden is null)
            {
                Log.Warn("vp3: first frame not a keyframe");
                Release(ref _last);
                _golden = _last = NewPicture();
                foreach (var p in _golden.Planes) p.Buffer!.Span.Clear();
            }

            Array.Clear(_dc);
            Array.Clear(_method);
            Array.Clear(_qpi);
            bool vp4 = _version >= 2;
            if (vp4) UnpackVp4Macroblocks(ref br); else UnpackSuperblocks(ref br);
            UnpackModes(ref br);
            UnpackVectors(ref br);
            UnpackBlockQpis(ref br);
            if (vp4) UnpackVp4Coefficients(ref br); else UnpackCoefficients(ref br);
            for (int i = 0; i < _cSbHeight; i++) RenderSlice(i);
            if (vp4) return;
            for (int i = 0; i < 3; i++)
            {
                int row = (_height >> (3 + (i > 0 ? _shiftY : 0))) - 1;
                LoopFilter(i, row, row + 1);
            }
        }
        finally { Release(ref _last); }
    }

    /// <summary>A plane as the bitstream sees it: except for old Theora versions pictures are stored bottom up.</summary>
    private readonly struct View(Frame f, int plane, int height, bool flipped)
    {
        public readonly byte[] Data = f.Planes[plane].Buffer!.Array;
        public readonly int Origin = f.Planes[plane].Offset + (flipped ? 0 : (height - 1) * f.Planes[plane].Stride);
        public readonly int Stride = flipped ? f.Planes[plane].Stride : -f.Planes[plane].Stride;
    }

    private void RenderSlice(int slice)
    {
        for (int plane = 0; plane < 3; plane++)
        {
            int c = plane > 0 ? 1 : 0, width = _width >> (c * _shiftX), height = _height >> (c * _shiftY);
            View cur = new(_current!, plane, height, _flipped), last = new(_last ?? _current!, plane, height, _flipped), golden = new(_golden!, plane, height, _flipped);
            int shift = plane == 0 ? _shiftY : 0;
            for (int sbY = slice << shift; sbY < (slice << shift) + 1 + shift; sbY++)
            {
                RenderSuperblockRow(plane, sbY, width, height, cur, last, golden);
                if (_limit != 0 && _version < 2) LoopFilter(plane, 4 * sbY - (sbY != 0 ? 1 : 0), Math.Min(4 * sbY + 3, _fragHeight[c] - 1));
            }
        }
    }

    private void RenderSuperblockRow(int plane, int sbY, int width, int height, in View cur, in View last, in View golden)
    {
        int c = plane > 0 ? 1 : 0, fragW = _fragWidth[c], fragH = _fragHeight[c], fragStart = _fragStart[plane], sbW = plane > 0 ? _cSbWidth : _ySbWidth;
        byte[] dst = cur.Data;
        int ds = cur.Stride;
        var mvs = _mv[c];
        for (int sbX = 0; sbX < sbW; sbX++)
            for (int j = 0; j < 16; j++)
            {
                int x = 4 * sbX + HilbertX[j], y = 4 * sbY + HilbertY[j];
                if (x >= fragW || y >= fragH) continue;
                int fragment = y * fragW + x, i = fragStart + fragment, pixel = 8 * (y * ds + x), o = cur.Origin + pixel;
                byte method = _method[i];
                if (method == Copy)
                {
                    Vp3Dsp.Copy8(dst, o, ds, last.Data, last.Origin + 8 * (y * last.Stride + x), last.Stride);
                    continue;
                }
                if (method == Intra)
                {
                    Dequantize(i, plane, 0);
                    Vp3Dsp.Idct(dst, o, ds, _block, false);
                    continue;
                }
                ref readonly View r = ref method is UsingGolden or GoldenMv ? ref golden : ref last;
                byte[] src = r.Data;
                int ss = r.Stride, s = r.Origin + 8 * (y * ss + x);
                if (method == UsingGolden) Vp3Dsp.Copy8(dst, o, ds, src, s, ss);
                else
                {
                    int mx = mvs[2 * fragment], my = mvs[2 * fragment + 1];
                    bool filtered = false;
                    if (_version >= 2) filtered = Vp4Motion(r, plane, x, y, width, height, ref mx, ref my);
                    int sx = (mx >> 1) + 8 * x, sy = (my >> 1) + 8 * y;
                    if (filtered) (src, s, ss) = (_emu, 0, 16);
                    else if (sx < 0 || sy < 0 || sx + 9 >= width || sy + 9 >= height)
                    {
                        // positions far outside give the same samples as those just outside
                        EmulatedEdge.Copy(_emu, 0, 16, src, r.Origin, ss, 9, 9, sx, sy, width, height, 1);
                        (src, s, ss) = (_emu, 0, 16);
                    }
                    else s += (my >> 1) * ss + (mx >> 1);
                    switch (mx & 1 | (my & 1) << 1)
                    {
                        case 0: Vp3Dsp.Copy8(dst, o, ds, src, s, ss); break;
                        case 1: Vp3Dsp.Average8(dst, o, ds, src, s, s + 1, ss); break;
                        case 2: Vp3Dsp.Average8(dst, o, ds, src, s, s + ss, ss); break;
                        default:
                            int d = (mx ^ my) >> 31; // the diagonal that follows the direction of the vector
                            Vp3Dsp.Average8(dst, o, ds, src, s - d, s + ss + 1 + d, ss);
                            break;
                    }
                }
                if (Dequantize(i, plane, 1) != 0) Vp3Dsp.Idct(dst, o, ds, _block, true);
                else
                {
                    Vp3Dsp.DcAdd(dst, o, ds, _block[0]);
                    _block[0] = 0;
                }
            }
    }

    /// <summary>Order matters: some samples are filtered twice.</summary>
    private void LoopFilter(int plane, int start, int end)
    {
        if (_limit == 0) return;
        int c = plane > 0 ? 1 : 0, width = _fragWidth[c], height = _fragHeight[c], fragment = _fragStart[plane] + start * width;
        var v = new View(_current!, plane, _height >> (c * _shiftY), _flipped);
        byte[] p = v.Data;
        int stride = v.Stride, limit = _limit;
        for (int y = start; y < end; y++)
        {
            int o = v.Origin + 8 * y * stride;
            for (int x = 0; x < width; x++, fragment++, o += 8)
            {
                if (_method[fragment] == Copy) continue;
                if (x > 0) Vp3Dsp.FilterH(p, o, stride, limit);
                if (y > 0) Vp3Dsp.FilterV(p, o, stride, limit);
                if (x < width - 1 && _method[fragment + 1] == Copy) Vp3Dsp.FilterH(p, o + 8, stride, limit);
                if (y < height - 1 && _method[fragment + width] == Copy) Vp3Dsp.FilterV(p, o + 8 * stride, stride, limit);
            }
        }
    }
}
