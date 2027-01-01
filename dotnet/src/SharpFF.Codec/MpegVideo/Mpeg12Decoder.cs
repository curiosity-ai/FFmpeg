// Port of libavcodec/mpeg12dec.c and the parts of mpegvideo.c, mpegvideo_dec.c and mpegpicture.c it needs (LGPL-2.1-or-later).
using SharpFF.Codec.MpegEncode;
using System.Runtime.CompilerServices;
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.MpegVideo;

/// <summary>
/// MPEG-1 and MPEG-2 video decoder. This part: headers, picture management and output. Mpeg12Decoder.Slice.cs: macroblock
/// parsing; .Motion.cs: reconstruction; .Conceal.cs: error concealment.
/// </summary>
internal sealed partial class Mpeg12Decoder : Decoder
{
    private const int PictTop = 1, PictBottom = 2, PictFrame = 3;
    private const uint SeqEnd = 0x1b7, SeqStart = 0x1b3, GopStart = 0x1b8, PictureStart = 0x100, SliceMin = 0x101, SliceMax = 0x1af, ExtStart = 0x1b5, UserStart = 0x1b2;
    private const uint TagVcr2 = 0x32524356, TagBw10 = 0x30315742, TagSlif = 0x46494C53, TagAvmp = 0x706D5641;
    private const int SdPanScan = 0, SdA53Cc = 1, SdStereo3d = 2, SdAfd = 7, SdGopTimecode = 12;

    /// <summary>MPVPicture: a reference counted frame that can be a reference and wait for output at the same time.</summary>
    private sealed class Picture
    {
        public readonly Frame F = new();
        public int Refs;
        public bool Dummy, FieldPicture, Reference;
        public byte[] B0 = [], B1 = [], B2 = [];
        public int O0, O1, O2;
        // only for -export_side_data
        public int[] Types = [], Vectors0 = [], Vectors1 = [];
        public byte[] Qscale = [];
    }

    private readonly bool _exportVectors, _exportQuantisers;

    private readonly IdctKind _idct;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PutIdct(Span<short> block, Span<byte> dst, int stride)
    {
        if (_idct == IdctKind.Simple) SimpleIdct.PutTransposed(block, dst, stride);
        else DecoderIdct.Put(_idct, block, dst, stride);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddIdct(Span<short> block, Span<byte> dst, int stride)
    {
        if (_idct == IdctKind.Simple) SimpleIdct.AddTransposed(block, dst, stride);
        else DecoderIdct.Add(_idct, block, dst, stride);
    }

    private readonly Stack<Picture> _picturePool = new();
    private Picture? _cur, _last, _next;

    // Sequence state
    private readonly uint _codecTag;
    private bool _mpeg2;
    private int _width, _height;               // from the sequence header
    private int _codedWidth, _codedHeight;     // of the initialised context
    private bool _contextInitialized;
    private int _mbWidth, _mbHeight, _mbStride;
    private int _aspectRatioInfo, _frameRateIndex;
    private Rational _frameRateExt = new(1, 1);
    private long _bitRate;
    private bool _progressiveSequence, _saveProgressiveSequence, _lowDelay;
    private int _chromaFormat = 1, _saveChromaFormat;
    private int _chromaXShift = 1, _chromaYShift = 1;
    private readonly ushort[] _intraMatrix = new ushort[64], _interMatrix = new ushort[64], _chromaIntraMatrix = new ushort[64], _chromaInterMatrix = new ushort[64];
    private readonly byte[] _scan = new byte[64];
    private int _panWidth, _panHeight;
    private readonly short[] _panPosition = new short[6];
    private bool _hasDisplayExtension;

    // Picture state
    private PictureType _pictType;
    private readonly bool[] _fullPel = new bool[2];
    private readonly int[] _fCode = [1, 1, 1, 1];
    private int _intraDcPrecision, _pictureStructure = PictFrame, _vbvDelay;
    private bool _topFieldFirst, _framePredFrameDct, _concealmentMv, _qScaleType, _intraVlcFormat, _alternateScan, _repeatFirstField, _progressiveFrame;
    private bool _firstField, _firstSlice, _sync, _closedGop, _tmpgexs;
    private long _timecodeFrameStart = -1;

    // User data
    private byte[] _a53 = [];
    private int _ccFormat;                     // 0 auto, 1 A53, 2 SCTE-20, 3 DVD, 4 Dish
    private int _afd = -1, _stereo3d = -1;

    private bool _extradataDecoded;
    private Packet? _packet;
    private long _pktPts, _pktDuration, _pktPosition;
    private int _pktSize;
    private PtsCorrection _ptsCorrection = new();

    protected override bool HandlesSkipFrame => true;
    private readonly int _skipIdct, _skipTop, _skipBottom;

    public Mpeg12Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        _codecTag = UpperTag(par.CodecTag);
        _mpeg2 = par.CodecId == CodecId.Mpeg2video;
        Par.ColorRange = ColorRange.Mpeg;
        _ccFormat = options.TryGetValue("cc_format", out var s) ? s switch { "a53" => 1, "scte20" => 2, "dvd" => 3, "dish" => 4, _ => 0 } : 0;
        _concealment = options.ErrorConcealment;
        (_exportVectors, _exportQuantisers) = (SideDataExport.WantsVectors(options), SideDataExport.WantsQuantisers(options));
        (_skipIdct, _skipTop, _skipBottom) = (options.Discard("skip_idct"), options.GetInt("skip_top", 0), options.GetInt("skip_bottom", 0));
        _idct = DecoderIdct.Select(options);
        DecoderIdct.PermuteScan(_idct, Mpeg12Data.ZigZag, _scan);
        if (par.CodecId == CodecId.Ipu) InitIpu();
        else if (options.SliceThreads && options.Threads > 1 && !Explode && !_exportVectors && !_exportQuantisers)
        {
            _sliceThreads = new(options.Threads);
            _sliceDecoders = new Mpeg12Decoder[options.Threads - 1];
            for (int i = 0; i < _sliceDecoders.Length; i++) _sliceDecoders[i] = new(this);
        }
    }

    private static uint UpperTag(uint t)
    {
        uint r = 0;
        for (int i = 0; i < 32; i += 8)
        {
            uint c = t >> i & 0xff;
            r |= (c is >= 'a' and <= 'z' ? c - 32 : c) << i;
        }
        return r;
    }

    // ---------------------------------------------------------------- picture management

    private void Unref(ref Picture? p)
    {
        var x = p;
        p = null;
        if (x is null || --x.Refs > 0) return;
        x.F.Unref();
        x.Dummy = x.FieldPicture = x.Reference = false;
        x.B0 = x.B1 = x.B2 = [];
        _picturePool.Push(x);
    }

    private void Assign(ref Picture? dst, Picture? src)
    {
        if (src is not null) src.Refs++;
        Unref(ref dst);
        dst = src;
    }

    /// <summary>alloc_picture + ff_decode_frame_props.</summary>
    private Picture AllocPicture(bool reference)
    {
        var p = _picturePool.TryPop(out var q) ? q : new Picture();
        var f = p.F;
        f.AllocVideo(Par.PixelFormat, _mbWidth * 16, _mbHeight * 16, pool: Pictures);
        (f.Width, f.Height) = (_codedWidth, _codedHeight);
        var pl = f.Planes;
        (p.B0, p.B1, p.B2) = (pl[0].Buffer!.Array, pl[1].Buffer!.Array, pl[2].Buffer!.Array);
        (p.O0, p.O1, p.O2) = (pl[0].Offset, pl[1].Offset, pl[2].Offset);
        (_lineSize, _uvLineSize) = (pl[0].Stride, pl[1].Stride);
        f.SampleAspectRatio = Par.SampleAspectRatio;
        (f.ColorRange, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ChromaLocation) = (Par.ColorRange, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace, Par.ChromaLocation);
        (f.Pts, f.Duration, f.PacketPosition, f.PacketSize) = (_pktPts, _pktDuration, _pktPosition, _pktSize);
        f.Flags |= PacketDiscardFlag;
        if (_packet is not null) CopySideData(f, _packet);
        p.Refs = 1;
        p.Reference = reference;
        if (_exportVectors || _exportQuantisers) PrepareExport(p);
        return p;
    }

    private Picture AllocDummy()
    {
        var p = AllocPicture(true);
        p.Dummy = true;
        for (int i = 0; i < 3; i++) p.F.Data(i).Fill(0x80);
        return p;
    }

    /// <summary>ff_mpv_alloc_dummy_frames.</summary>
    private void AllocDummyFrames()
    {
        if (_last is null && _pictType != PictureType.I) _last = AllocDummy();
        if (_next is null && _pictType == PictureType.B) _next = AllocDummy();
    }

    /// <summary>ff_mpv_frame_start.</summary>
    private void FrameStart()
    {
        Unref(ref _cur);
        var p = _cur = AllocPicture(_pictType != PictureType.B);
        if (_topFieldFirst) p.F.Flags |= FrameFlags.TopFieldFirst;
        if (!_progressiveFrame && !_progressiveSequence) p.F.Flags |= FrameFlags.Interlaced;
        p.FieldPicture = _pictureStructure != PictFrame;
        p.F.PictureType = _pictType;
        p.F.IsKey = _pictType == PictureType.I;
        if (_pictType != PictureType.B)
        {
            Assign(ref _last, _next);
            Assign(ref _next, p);
        }
        AllocDummyFrames();
    }

    // ---------------------------------------------------------------- headers

    private void LoadMatrix(ref BitReader br, ushort[] m0, ushort[]? m1, bool intra)
    {
        for (int i = 0; i < 64; i++)
        {
            int j = DecoderIdct.Permute(_idct, Mpeg12Data.ZigZag[i]);
            int v = (int)br.Read(8);
            if (v == 0) { Log.Error("matrix damaged"); return; }
            if (intra && i == 0 && v != 8) v = 8; // needed by pink.mpg / issue1046
            m0[j] = (ushort)v;
            if (m1 is not null) m1[j] = (ushort)v;
        }
    }

    private void DefaultMatrix(bool intra, ushort[] m0, ushort[] m1)
    {
        for (int i = 0; i < 64; i++) m0[DecoderIdct.Permute(_idct, i)] = m1[DecoderIdct.Permute(_idct, i)] = intra ? Mpeg12Data.DefaultIntraMatrix[i] : (ushort)16;
    }

    /// <summary>mpeg1_decode_sequence; errors leave the previous dimensions in place.</summary>
    private void DecodeSequence(ReadOnlySpan<byte> buf)
    {
        var br = new BitReader(buf);
        int width = (int)br.Read(12), height = (int)br.Read(12);
        if ((width == 0 || height == 0) && Strict) return;
        _aspectRatioInfo = (int)br.Read(4);
        if (_aspectRatioInfo == 0)
        {
            Log.Error("aspect ratio has forbidden 0 value");
            if (Strict) return;
        }
        _frameRateIndex = (int)br.Read(4);
        if (_frameRateIndex is 0 or > 13) _frameRateIndex = 1;
        _bitRate = br.Read(18) * 400L;
        if (!br.ReadBit()) return; // marker
        Par.RateBufferSize = br.Read(10) * 16384L;
        br.Skip(1); // constrained parameters
        if (br.ReadBit()) LoadMatrix(ref br, _chromaIntraMatrix, _intraMatrix, true);
        else DefaultMatrix(true, _intraMatrix, _chromaIntraMatrix);
        if (br.ReadBit()) LoadMatrix(ref br, _chromaInterMatrix, _interMatrix, false);
        else DefaultMatrix(false, _interMatrix, _chromaInterMatrix);
        if (br.Peek(23) != 0) { Log.Error("sequence header damaged"); return; }
        (_width, _height) = (width, height);

        // MPEG-2 parameters that emulate MPEG-1
        _progressiveSequence = _progressiveFrame = _framePredFrameDct = true;
        _pictureStructure = PictFrame;
        _firstField = false;
        _chromaFormat = 1;
        _mpeg2 = false;
        if (LowDelayFlag) _lowDelay = true;
    }

    private bool LowDelayFlag => Options.LowDelay;

    private void DecodeSequenceExtension(ref BitReader br)
    {
        br.Skip(1);
        Par.Profile = (int)br.Read(3);
        Par.Level = (int)br.Read(4);
        _progressiveSequence = br.ReadBit();
        _chromaFormat = (int)br.Read(2);
        if (_chromaFormat == 0) _chromaFormat = 1;
        _width |= (int)br.Read(2) << 12;
        _height |= (int)br.Read(2) << 12;
        _bitRate += ((long)br.Read(12) << 18) * 400;
        br.Skip(1); // marker
        Par.RateBufferSize += (long)br.Read(8) << 24;
        _lowDelay = br.ReadBit() | LowDelayFlag;
        _frameRateExt = new((int)br.Read(2) + 1, (int)br.Read(5) + 1);
        _mpeg2 = true;
    }

    private void DecodeSequenceDisplayExtension(ref BitReader br)
    {
        br.Skip(3);
        if (br.ReadBit())
        {
            int p = (int)br.Read(8), t = (int)br.Read(8), c = (int)br.Read(8);
            // reserved and unassigned values carry no colour information
            Par.ColorPrimaries = p is >= 1 and <= 12 and not 3 or 22 ? p : 2;
            Par.ColorTransfer = t is >= 1 and <= 18 and not 3 ? t : 2;
            Par.ColorSpace = c is >= 0 and <= 17 and not 3 ? c : 2;
        }
        int w = (int)br.Read(14);
        br.Skip(1);
        (_panWidth, _panHeight) = (16 * w, 16 * (int)br.Read(14));
        _hasDisplayExtension = true;
    }

    private void DecodePictureDisplayExtension(ref BitReader br)
    {
        int n = _progressiveSequence ? _repeatFirstField ? _topFieldFirst ? 3 : 2 : 1
            : _pictureStructure == PictFrame ? _repeatFirstField ? 3 : 2 : 1;
        for (int i = 0; i < 2 * n; i++)
        {
            _panPosition[i] = (short)br.ReadSigned(16);
            br.Skip(1);
        }
    }

    private void DecodePictureCodingExtension(ref BitReader br)
    {
        _fullPel[0] = _fullPel[1] = false;
        for (int i = 0; i < 4; i++) _fCode[i] = Math.Max((int)br.Read(4), 1);
        if (_pictType == PictureType.None && _contextInitialized)
        {
            if (Explode) throw SharpFFException.InvalidData("Missing picture start code");
            Log.Error("Missing picture start code, guessing the picture type from f_code");
            _pictType = _fCode[2] == 15 && _fCode[3] == 15 ? _fCode[0] == 15 && _fCode[1] == 15 ? PictureType.I : PictureType.P : PictureType.B;
        }
        _intraDcPrecision = (int)br.Read(2);
        _pictureStructure = (int)br.Read(2);
        _topFieldFirst = br.ReadBit();
        _framePredFrameDct = br.ReadBit();
        _concealmentMv = br.ReadBit();
        _qScaleType = br.ReadBit();
        _intraVlcFormat = br.ReadBit();
        _alternateScan = br.ReadBit();
        _repeatFirstField = br.ReadBit();
        br.Skip(1); // chroma_420_type
        _progressiveFrame = br.ReadBit();
        DecoderIdct.PermuteScan(_idct, _alternateScan ? Mpeg12Data.AlternateVerticalScan : Mpeg12Data.ZigZag, _scan);
    }

    /// <summary>mpeg1_decode_picture.</summary>
    private bool DecodePictureHeader(ReadOnlySpan<byte> buf)
    {
        var br = new BitReader(buf);
        br.Skip(10); // temporal reference
        int type = (int)br.Read(3);
        _pictType = (PictureType)type;
        if (type is 0 or > 3) return false;
        _vbvDelay = (int)br.Read(16);
        if (type >= 2)
        {
            _fullPel[0] = br.ReadBit();
            int code = (int)br.Read(3);
            if (code == 0 && Strict) return false;
            _fCode[0] = _fCode[1] = Math.Max(code, 1);
        }
        if (type == 3)
        {
            _fullPel[1] = br.ReadBit();
            int code = (int)br.Read(3);
            if (code == 0 && Strict) return false;
            _fCode[2] = _fCode[3] = Math.Max(code, 1);
        }
        return true;
    }

    /// <summary>mpeg_decode_postinit: called at every picture start, when all sequence parameters are known.</summary>
    private void PostInit()
    {
        Rational sar;
        if (!_mpeg2)
        {
            Par.CodecId = CodecId.Mpeg1video;
            sar = Rational.FromDouble(Mpeg12Data.Mpeg1Aspect[_aspectRatioInfo], 255).Invert();
        }
        else
        {
            Par.CodecId = CodecId.Mpeg2video;
            sar = Mpeg12Data.Mpeg2Aspect[_aspectRatioInfo];
            if (_aspectRatioInfo > 1)
            {
                var size = new Rational(_width, _height);
                var pan = new Rational(_panWidth, _panHeight);
                // The spec is ignored here on purpose, see the C code (issue1613, 621, 562).
                bool usePan = _panWidth != 0 && _panHeight != 0;
                if (usePan)
                {
                    var dar = sar / pan * size;
                    usePan = Rational.Compare(dar, new(4, 3)) == 0 || Rational.Compare(dar, new(16, 9)) == 0;
                }
                sar /= usePan ? pan : size;
            }
        }
        Par.SampleAspectRatio = CheckSar(_width, _height, sar) ? sar : new(0, 1);

        if (_contextInitialized && _codedWidth == _width && _codedHeight == _height && _saveChromaFormat == _chromaFormat &&
            !(_saveProgressiveSequence != _progressiveSequence && MathUtil.Align(_height, 16) != MathUtil.Align(_height, 32))) return;

        CommonEnd();
        if ((long)(_width + 128) * (_height + 128) >= int.MaxValue / 8) throw SharpFFException.InvalidData($"invalid picture size {_width}x{_height}");
        if (_mpeg2) { if (_bitRate != 0 && _bitRate != 0x3FFFF * 400L) Par.MaxRate = _bitRate; }
        else if (_bitRate != 0 && (_bitRate != 0x3FFFF * 400L || _vbvDelay != 0xFFFF)) Par.BitRate = _bitRate;
        _saveProgressiveSequence = _progressiveSequence;
        _saveChromaFormat = _chromaFormat;
        // low_delay may be forced, then B-frames behave like P-frames
        Par.VideoDelay = _lowDelay ? 0 : 1;
        var fr = Mpeg12Data.FrameRates[_frameRateIndex];
        if (_mpeg2) Rational.Reduce(out fr, fr.Num * (long)_frameRateExt.Num, fr.Den * (long)_frameRateExt.Den, 1 << 30);
        Par.FrameRate = fr;
        Par.ChromaLocation = !_mpeg2 ? 2 : _chromaFormat == 1 ? 1 : 3; // center, left, top left
        CommonInit();
    }

    private static bool CheckSar(int w, int h, Rational sar)
    {
        if (sar.Den <= 0 || sar.Num < 0) return false;
        if (sar.Num == 0 || sar.Num == sar.Den) return true;
        return (sar.Num < sar.Den ? MathUtil.RescaleRnd(w, sar.Num, sar.Den, Rounding.Zero) : MathUtil.RescaleRnd(h, sar.Den, sar.Num, Rounding.Zero)) > 0;
    }

    private void CommonInit()
    {
        Par.PixelFormat = _chromaFormat switch { < 2 => PixelFormat.Yuv420p, 2 => PixelFormat.Yuv422p, _ => PixelFormat.Yuv444p };
        _chromaXShift = _chromaFormat <= 2 ? 1 : 0;
        _chromaYShift = _chromaFormat < 2 ? 1 : 0;
        (_codedWidth, _codedHeight) = (Par.Width, Par.Height) = (_width, _height);
        _mbWidth = (_width + 15) / 16;
        _mbHeight = _mpeg2 && !_progressiveSequence ? (_height + 31) / 32 * 2 : (_height + 15) / 16;
        _mbStride = _mbWidth + 1;
        _mbType = new MbType[_mbStride * _mbHeight];
        InitConcealment();
        _contextInitialized = true;
    }

    /// <summary>ff_mpv_common_end.</summary>
    private void CommonEnd()
    {
        Unref(ref _last);
        Unref(ref _cur);
        Unref(ref _next);
        _contextInitialized = false;
    }

    /// <summary>vcr2_init_sequence: ATI VCR2 / BW10 streams have no sequence header.</summary>
    private void InitVcr2()
    {
        CommonEnd();
        (_width, _height) = (Par.Width, Par.Height);
        if (_width <= 0 || _height <= 0) throw SharpFFException.InvalidData("invalid picture size");
        _lowDelay = true;
        Par.VideoDelay = 0;
        _mpeg2 = _codecTag != TagBw10;
        _progressiveSequence = _progressiveFrame = _framePredFrameDct = true;
        _pictureStructure = PictFrame;
        _firstField = false;
        _chromaFormat = 1;
        // the C code selects the macroblock layout before it sets progressive_sequence, which only matters for heights not divisible by 32
        CommonInit();
        DefaultMatrix(true, _intraMatrix, _chromaIntraMatrix);
        DefaultMatrix(false, _interMatrix, _chromaInterMatrix);
        _saveProgressiveSequence = true;
        _saveChromaFormat = 1;
    }

    // ---------------------------------------------------------------- packets


    protected override void Decode(Packet packet)
    {
        if (packet.Size == 0) return;
        if (_ipuBlock is not null)
        {
            DecodeIpu(packet);
            return;
        }
        var data = packet.Data;
        if (data is [0, 0, 1, 0xb7]) { OutputNext(packet.Dts); return; }
        if (!_contextInitialized && _codecTag is TagVcr2 or TagBw10 && !_contextInitialized) InitVcr2();
        _packet = packet;
        _pktPts = packet.Pts;
        _pktDuration = packet.Duration;
        (_pktPosition, _pktSize) = (packet.Position, packet.Size);
        if (Par.ExtraData.Length > 0 && !_extradataDecoded)
        {
            _extradataDecoded = true;
            var ed = new byte[Par.ExtraData.Length + FFConst.InputPadding];
            Par.ExtraData.CopyTo(ed, 0);
            (_batchData, _batchOffset) = (ed, 0);
            try { DecodeChunks(ed, Par.ExtraData.Length, true, packet.Dts); }
            catch (SharpFFException) when (!Explode) { }
        }
        (_batchData, _batchOffset) = packet.Storage;
        try { DecodeChunks(packet.PaddedData, packet.Size, false, packet.Dts); }
        catch
        {
            Unref(ref _cur);
            throw;
        }
        finally { _batchData = []; }
    }

    protected override void Drain() => OutputNext(FFConst.NoPts);

    /// <summary>End of stream: the last reference picture has not been output yet.</summary>
    private void OutputNext(long dts)
    {
        if (_lowDelay || _next is null) return;
        if (!_next.Dummy) Emit(_next, dts, false);
        Unref(ref _next);
    }

    private void Emit(Picture p, long dts, bool timecode, bool timestamp = true)
    {
        var f = NewFrame();
        f.Ref(p.F);
        f.PktDts = dts;
        if (!timestamp) f.Pts = f.BestEffortTimestamp = FFConst.NoPts; // the tool takes the pts if only the best effort is missing
        else if ((f.Flags & FrameFlags.Discard) == 0) f.BestEffortTimestamp = _ptsCorrection.Guess(f.Pts, dts);
        if (timecode && _timecodeFrameStart != -1)
        {
            long tc = _timecodeFrameStart;
            (f.SideData ??= []).Add(new(SdGopTimecode, BitConverter.GetBytes(tc)));
            (f.Metadata ??= [])["timecode"] = $"{tc >> 19 & 0x1f:00}:{tc >> 13 & 0x3f:00}:{tc >> 6 & 0x3f:00}{((tc & 1 << 24) != 0 ? ';' : ':')}{tc & 0x3f:00}";
            _timecodeFrameStart = -1;
        }
        if (p.Types.Length > 0) Export(p, f);
        Output(f);
    }

    /// <summary>decode_chunks.</summary>
    private void DecodeChunks(ReadOnlySpan<byte> padded, int size, bool extradata, long dts)
    {
        var buf = padded[..size];
        uint lastCode = 0;
        _serialUntil = -1;
        bool skipFrame = false, pictureSeen = false;
        int pos = 0;
        while (true)
        {
            uint code = uint.MaxValue;
            pos = StartCode.Find(buf, pos, ref code);
            if (code > 0x1ff)
            {
                var output = skipFrame ? null : SliceEnd(extradata);
                _pictType = PictureType.None;
                if (output is not null)
                {
                    bool error = Explode && _errorCount != 0;
                    Emit(output, dts, true, !error);
                    Unref(ref _cur);
                }
                // decode_simple_internal keeps a picture that was returned together with an error, without a best effort timestamp
                if (Explode && _errorCount != 0) throw SharpFFException.InvalidData("damaged picture");
                return;
            }
            var chunk = padded[pos..];
            int inputSize = size - pos;
            switch (code)
            {
                case SeqStart:
                    if (lastCode == 0)
                    {
                        DecodeSequence(chunk);
                        if (!extradata) _sync = true;
                    }
                    else Ignore("SEQ_START_CODE", lastCode);
                    break;
                case PictureStart:
                    if (pictureSeen && _pictureStructure == PictFrame)
                    {
                        Log.Warn("ignoring extra picture following a frame-picture");
                        break;
                    }
                    pictureSeen = true;
                    if (extradata)
                    {
                        if (_codecTag == UpperTag(TagAvmp)) break;
                        throw SharpFFException.InvalidData("picture in extradata");
                    }
                    if (_width <= 0 || _height <= 0) throw SharpFFException.InvalidData($"Invalid frame dimensions {_width}x{_height}.");
                    if (_tmpgexs)
                    {
                        _intraDcPrecision = 3;
                        _intraMatrix[0] = 1;
                    }
                    if (lastCode is 0 or SliceMin)
                    {
                        PostInit();
                        if (!DecodePictureHeader(chunk)) _pictType = PictureType.None;
                        _firstSlice = true;
                        lastCode = PictureStart;
                    }
                    else Ignore("pic", lastCode);
                    break;
                case ExtStart:
                    DecodeExtension(chunk, lastCode);
                    break;
                case UserStart:
                    DecodeUserData(chunk[..inputSize]);
                    break;
                case GopStart:
                    if (lastCode == 0)
                    {
                        _firstField = false;
                        var br = new BitReader(chunk);
                        _timecodeFrameStart = br.Read(25);
                        _closedGop = br.ReadBit();
                        _sync = true;
                    }
                    else Ignore("GOP_START_CODE", lastCode);
                    break;
                case >= SliceMin and <= SliceMax:
                    if (lastCode == PictureStart) PrepareFirstSlice();
                    if (lastCode == 0) break;
                    lastCode = SliceMin;
                    pos = DecodeSliceChunk(padded, pos, size, code, ref skipFrame);
                    break;
            }
        }
    }

    private void DecodeExtension(ReadOnlySpan<byte> chunk, uint lastCode)
    {
        var br = new BitReader(chunk);
        switch (br.Read(4))
        {
            case 1:
                if (lastCode == 0) DecodeSequenceExtension(ref br); else Ignore("seq ext", lastCode);
                break;
            case 2:
                DecodeSequenceDisplayExtension(ref br);
                break;
            case 3:
                if (br.ReadBit()) LoadMatrix(ref br, _chromaIntraMatrix, _intraMatrix, true);
                if (br.ReadBit()) LoadMatrix(ref br, _chromaInterMatrix, _interMatrix, false);
                if (br.ReadBit()) LoadMatrix(ref br, _chromaIntraMatrix, null, true);
                if (br.ReadBit()) LoadMatrix(ref br, _chromaInterMatrix, null, false);
                break;
            case 7:
                DecodePictureDisplayExtension(ref br);
                break;
            case 8:
                if (lastCode == PictureStart) DecodePictureCodingExtension(ref br); else Ignore("pic cod ext", lastCode);
                break;
        }
    }

    private void PrepareFirstSlice()
    {
        if (_progressiveSequence && !_progressiveFrame)
        {
            _progressiveFrame = true;
            Log.Error("interlaced frame in progressive sequence, ignoring");
        }
        if (_pictureStructure == 0 || _progressiveFrame && _pictureStructure != PictFrame)
        {
            Log.Error($"picture_structure {_pictureStructure} invalid, ignoring");
            _pictureStructure = PictFrame;
        }
        if (_pictureStructure == PictFrame)
        {
            _firstField = false;
            _vEdgePos = 16 * _mbHeight;
        }
        else
        {
            _firstField = !_firstField;
            _vEdgePos = 8 * _mbHeight;
            Array.Clear(_mbSkipTable);
        }
    }

    /// <summary>The slice branch of decode_chunks. Returns the position from which to search the next start code.</summary>
    private int DecodeSliceChunk(ReadOnlySpan<byte> padded, int pos, int size, uint code, ref bool skipFrame)
    {
        int mbY = SliceRow(padded[pos], code);
        if (size - pos < 2) throw SharpFFException.InvalidData("slice too small");
        if (mbY >= _mbHeight) throw SharpFFException.InvalidData($"slice below image ({mbY} >= {_mbHeight})");

        if (_last is null && _pictType == PictureType.B && !_closedGop) { skipFrame = true; return pos; } // open GOP
        if (_pictType == PictureType.I || ShowAll) _sync = true;
        if (_next is null && _pictType == PictureType.P && !_sync) { skipFrame = true; return pos; }
        if (Skips(_pictType)) { skipFrame = true; return pos; }
        if (!_contextInitialized) return pos;
        if (_mpeg2 && (mbY < _skipTop || mbY >= _mbHeight - _skipBottom)) return pos;
        if (_pictType == PictureType.None) 
        {
            Log.Error("Missing picture start code");
            return Explode ? throw SharpFFException.InvalidData("Missing picture start code") : pos;
        }
        if (_firstSlice)
        {
            skipFrame = false;
            _firstSlice = false;
            FieldStart(size);
        }
        if (_cur is null) throw SharpFFException.InvalidData("current_picture not initialized");

        if (_sliceThreads is not null && DecodeSliceBatch(pos, size, mbY) is >= 0 and var next) return next;
        int ret = TryDecodeSlice(padded[pos..], size - pos, mbY);
        if (ret < 0)
        {
            if (Explode) throw SharpFFException.InvalidData("damaged slice");
            if (_resyncMbX >= 0 && _resyncMbY >= 0) AddSlice(_resyncMbX, _resyncMbY, _mbX, _mbY, false);
            return pos;
        }
        AddSlice(_resyncMbX, _resyncMbY, _mbX - 1, _mbY, true);
        return pos + ret;
    }

    private int TryDecodeSlice(ReadOnlySpan<byte> data, int size, int mbY)
    {
        try { return DecodeSlice(data, size, mbY); }
        catch (Exception e) when (e is ArgumentOutOfRangeException or IndexOutOfRangeException) { return -1; } // damaged vectors that pass the C checks
    }

    /// <summary>A unit at the wrong place: skipped, or an error.</summary>
    private void Ignore(string unit, uint lastCode)
    {
        Log.Error($"ignoring {unit} after {lastCode:X}");
        if (Explode) throw SharpFFException.InvalidData($"{unit} at the wrong place");
    }

    private bool Strict => (Detect & (ErrorDetection.Bitstream | ErrorDetection.Compliant)) != 0;

    private bool ShowAll => Options.TryGetValue("flags2", out var f) && f.Contains("showall");

    /// <summary>mpeg_field_start.</summary>
    private void FieldStart(int bufSize)
    {
        if (!Options.Chunks && _mbWidth * _mbHeight * 11L / (33 * 2 * 8) > bufSize) throw SharpFFException.InvalidData("packet too small for a picture");
        bool secondField = false;
        if (_firstField || _pictureStructure == PictFrame)
        {
            FrameStart();
            ConcealmentFrameStart();
            var f = _cur!.F;
            if (_pictureStructure == PictTop) f.Flags |= FrameFlags.TopFieldFirst;
            f.RepeatPict = 0;
            if (_repeatFirstField)
            {
                if (_progressiveSequence) f.RepeatPict = _topFieldFirst ? 4 : 2;
                else if (_progressiveFrame) f.RepeatPict = 1;
            }
            AttachSideData(f);
        }
        else
        {
            secondField = true;
            if (_cur is null) throw SharpFFException.InvalidData("first field missing");
            AllocDummyFrames();
        }
        SetupPlanes(secondField);
    }

    /// <summary>slice_end; the picture to output, if there is one.</summary>
    private Picture? SliceEnd(bool extradata)
    {
        if (!_contextInitialized || _cur is null || _firstField || _firstSlice) return null;
        ConcealmentFrameEnd();
        for (int i = 0; i < _cur.Types.Length; i++) _cur.Types[i] = (int)_mbType[i];
        var p = _pictType == PictureType.B || _lowDelay ? _cur : _last is { Dummy: false } ? _last : null;
        return extradata ? null : p;
    }

    protected override void ResetState()
    {
        _sync = _closedGop = false;
        _a53 = [];
        Unref(ref _cur);
        Unref(ref _last);
        Unref(ref _next);
        _ptsCorrection = new();
    }

    protected override void Dispose(bool disposing)
    {
        CommonEnd();
        _sliceThreads?.Dispose();
        foreach (var d in _sliceDecoders) d.Dispose();
        base.Dispose(disposing);
    }
}
