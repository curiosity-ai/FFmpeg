// Port of libavcodec/vp8.c: frame level code and headers (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.Images;
using SharpFF.Codec.MpegVideo;
using SharpFF.Codec.Threading;
using SharpFF.Util;

namespace SharpFF.Codec.Vpx;

/// <summary>On2 VP7 and VP8. Like the C decoder it ignores the alpha channel that WebM stores as block additional data.</summary>
internal sealed partial class Vp8Decoder : Decoder
{
    private const int FrameNone = -1, FrameCurrent = 0, FramePrevious = 1, FrameGolden = 2, FrameAltref = 3;

    /// <summary>A decoded picture. Unused ones have no buffers.</summary>
    private sealed class Picture
    {
        public readonly Frame Frame = new();
        public byte[] SegMap = [];
        public bool InUse;
        /// <summary>Finished lines, if frame threads are used.</summary>
        public readonly RowProgress Progress = new();
        private int _holds;

        public bool Held => Volatile.Read(ref _holds) != 0;
        /// <summary>A job needs the picture.</summary>
        public void AddHold() => Interlocked.Increment(ref _holds);
        public void ReleaseHold() => Interlocked.Decrement(ref _holds);

        public void Release()
        {
            Frame.Unref();
            InUse = false;
        }
    }

    /// <summary>The updatable probabilities.</summary>
    private sealed class Probs
    {
        public readonly byte[] SegmentId = new byte[3];
        public byte MbSkip, Intra, Last, Golden;
        public readonly byte[] Pred16x16 = new byte[4], Pred8x8c = new byte[3];
        /// <summary>[type 4][coefficient 16 + 1][context 3][11]; the extra coefficient only avoids range checks.</summary>
        public readonly byte[] Token = new byte[4 * TokenStride];
        /// <summary>[2][19].</summary>
        public readonly byte[] Mvc = new byte[38];
        public readonly byte[] Scan = new byte[16];

        public void CopyFrom(Probs s)
        {
            s.SegmentId.CopyTo(SegmentId, 0);
            (MbSkip, Intra, Last, Golden) = (s.MbSkip, s.Intra, s.Last, s.Golden);
            s.Pred16x16.CopyTo(Pred16x16, 0);
            s.Pred8x8c.CopyTo(Pred8x8c, 0);
            s.Token.CopyTo(Token, 0);
            s.Mvc.CopyTo(Mvc, 0);
            s.Scan.CopyTo(Scan, 0);
        }
    }

    private const int TokenStride = 17 * 3 * 11;

    private struct QuantMatrix
    {
        public short LumaDc, LumaAc, Luma2Dc, Luma2Ac, ChromaDc, ChromaAc;
    }

    private static ReadOnlySpan<byte> Zigzag => [0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15];

    private readonly bool _vp7;
    /// <summary>Set by the WebP decoder: only key frames are allowed and the pixel format is chosen there.</summary>
    private readonly bool _webp;
    /// <summary>Format of new pictures: YUV 4:2:0, with an alpha plane that is left uninitialised for WebP.</summary>
    public PixelFormat OutputFormat = PixelFormat.Yuv420p;
    private readonly List<Picture> _pictures = [new(), new(), new(), new(), new()];
    private readonly Picture?[] _ref = new Picture?[4], _next = new Picture?[4];
    private Picture _cur;
    private Picture? _prev;
    private PtsCorrection _ptsCorrection = new();

    private int _mbWidth, _mbHeight;
    private bool _haveBuffers, _keyframe, _deblock, _mbSkipEnabled, _invisible;
    private int _profile;
    private readonly int[] _signBias = new int[4];

    private bool _segEnabled, _segAbsolute, _segUpdateMap;
    private readonly int[] _segQuant = new int[4], _segFilter = new int[4];
    private bool _filterSimple;
    private int _filterLevel, _filterSharpness;
    private bool _lfDeltaEnabled;
    private readonly int[] _lfDeltaMode = new int[8], _lfDeltaRef = new int[4];
    private readonly QuantMatrix[] _qmat = new QuantMatrix[4];

    private Probs _prob = new(), _savedProb = new();
    private VpxRac _c;
    private VpxRacBuffer _racBuffer = new();
    private readonly VpxRac[] _partitions = new VpxRac[8];
    private int _numPartitions;
    private bool _updateLast, _updateProbabilities, _colorspace, _fullRange;
    private int _updateGolden, _updateAltref;

    // VP7 macroblock features and inter frame DC prediction ([reference][value, count])
    private readonly bool[] _featureEnabled = new bool[4];
    private readonly byte[] _featurePresentProb = new byte[4], _featureIndexProb = new byte[12];
    private readonly int[] _interDcPred = new int[4];

    public Vp8Decoder(CodecParameters par, CodecOptions options, bool vp7 = false, bool webp = false) : base(par, options)
    {
        (_vp7, _webp) = (vp7, webp);
        _cur = _pictures[0];
        if (!webp) Par.PixelFormat = PixelFormat.Yuv420p;
        Zigzag.CopyTo(_prob.Scan);
        if (!vp7 && !webp && options.FrameThreads && options.Threads > 1) StartJobs(options.Threads);
    }

    /// <summary>The colour range signalled by the last key frame.</summary>
    public ColorRange CodedRange => _fullRange ? ColorRange.Jpeg : ColorRange.Mpeg;

    private void ReleaseAll()
    {
        foreach (var p in _pictures) p.Release();
        Array.Clear(_ref);
    }

    protected override void ResetState()
    {
        ReleaseAll();
        _ptsCorrection = new();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) WaitForJobs();
        ReleaseAll();
        base.Dispose(disposing);
    }

    private Picture FindFreePicture()
    {
        foreach (var p in _pictures)
            if (!p.Held && p != _ref[FrameCurrent] && p != _ref[FramePrevious] && p != _ref[FrameGolden] && p != _ref[FrameAltref])
            {
                p.Release();
                return p;
            }
        var added = new Picture();
        _pictures.Add(added);
        return added;
    }

    private void AllocPicture(Picture p)
    {
        // whole macroblocks are reconstructed
        p.Frame.AllocVideo(OutputFormat, _mbWidth * 16, _mbHeight * 16, pool: Pictures);
        (p.Frame.Width, p.Frame.Height) = (Par.Width, Par.Height);
        int n = _mbWidth * _mbHeight;
        if (p.SegMap.Length != n) p.SegMap = new byte[n]; else Array.Clear(p.SegMap);
        p.InUse = true;
        p.Progress.Reset();
    }

    private void UpdateDimensions(int width, int height)
    {
        if (width != Par.Width || height != Par.Height || _haveBuffers && ((width + 15) / 16 != _mbWidth || (height + 15) / 16 != _mbHeight))
        {
            WaitForJobs();
            ReleaseAll();
            _haveBuffers = false;
            Par.Width = Par.Height = 0;
            ImageUtil.SetDimensions(Par, width, height);
        }
        _mbWidth = (width + 15) / 16;
        _mbHeight = (height + 15) / 16;
        AllocContexts();
        _haveBuffers = true;
    }

    private static int SInt(ref VpxRac c, int bits)
    {
        if (c.Bit() == 0) return 0;
        int v = c.UInt(bits);
        return c.Bit() != 0 ? -v : v;
    }

    private void ParseSegmentInfo(ref VpxRac c)
    {
        _segUpdateMap = c.Bit() != 0;
        if (c.Bit() != 0)
        {
            _segAbsolute = c.Bit() != 0;
            for (int i = 0; i < 4; i++) _segQuant[i] = (sbyte)SInt(ref c, 7);
            for (int i = 0; i < 4; i++) _segFilter[i] = (sbyte)SInt(ref c, 6);
        }
        if (_segUpdateMap)
            for (int i = 0; i < 3; i++) _prob.SegmentId[i] = c.Bit() != 0 ? (byte)c.UInt(8) : (byte)255;
    }

    private void UpdateLfDeltas(ref VpxRac c)
    {
        for (int i = 0; i < 4; i++)
            if (c.Bit() != 0)
            {
                _lfDeltaRef[i] = c.UInt(6);
                if (c.Bit() != 0) _lfDeltaRef[i] = -_lfDeltaRef[i];
            }
        for (int i = ModeI4x4; i <= MvModeSplit; i++)
            if (c.Bit() != 0)
            {
                _lfDeltaMode[i] = c.UInt(6);
                if (c.Bit() != 0) _lfDeltaMode[i] = -_lfDeltaMode[i];
            }
    }

    private void SetupPartitions(ref VpxRac c, ReadOnlySpan<byte> packet, int pos, int end)
    {
        _numPartitions = 1 << c.UInt(2);
        int sizes = pos;
        pos += 3 * (_numPartitions - 1);
        if (pos > end) throw SharpFFException.InvalidData("Invalid partitions");
        for (int i = 0; i < _numPartitions - 1; i++)
        {
            int size = packet[sizes + 3 * i] | packet[sizes + 3 * i + 1] << 8 | packet[sizes + 3 * i + 2] << 16;
            if (end - pos < size) throw SharpFFException.InvalidData("Invalid partitions");
            _partitions[i] = _racBuffer.Add(packet, pos, size);
            pos += size;
        }
        _partitions[_numPartitions - 1] = _racBuffer.Add(packet, pos, end - pos);
    }

    private static int DcQ(int q) => Vp8Tables.Vp8DcQlookup[MathUtil.ClipUIntP2(q, 7)];
    private static int AcQ(int q) => Vp8Tables.Vp8AcQlookup[MathUtil.ClipUIntP2(q, 7)];

    private void Vp8Quants(ref VpxRac c)
    {
        int yac = c.UInt(7), ydc = SInt(ref c, 4), y2dc = SInt(ref c, 4), y2ac = SInt(ref c, 4), uvdc = SInt(ref c, 4), uvac = SInt(ref c, 4);
        for (int i = 0; i < 4; i++)
        {
            int q = yac;
            if (_segEnabled) q = _segQuant[i] + (_segAbsolute ? 0 : yac);
            _qmat[i] = new()
            {
                LumaDc = (short)DcQ(q + ydc),
                LumaAc = (short)AcQ(q),
                Luma2Dc = (short)(DcQ(q + y2dc) * 2),
                Luma2Ac = (short)Math.Max(AcQ(q + y2ac) * 101581 >> 16, 8),
                ChromaDc = (short)Math.Min(DcQ(q + uvdc), 132),
                ChromaAc = (short)AcQ(q + uvac),
            };
        }
    }

    private void Vp7Quants(ref VpxRac c)
    {
        int yac = c.UInt(7);
        int ydc = c.Bit() != 0 ? c.UInt(7) : yac;
        int y2dc = c.Bit() != 0 ? c.UInt(7) : yac;
        int y2ac = c.Bit() != 0 ? c.UInt(7) : yac;
        int uvdc = c.Bit() != 0 ? c.UInt(7) : yac;
        int uvac = c.Bit() != 0 ? c.UInt(7) : yac;
        _qmat[0] = new()
        {
            LumaDc = (short)Vp8Tables.Vp7YdcQlookup[ydc],
            LumaAc = (short)Vp8Tables.Vp7YacQlookup[yac],
            Luma2Dc = (short)Vp8Tables.Vp7Y2dcQlookup[y2dc],
            Luma2Ac = (short)Vp8Tables.Vp7Y2acQlookup[y2ac],
            ChromaDc = (short)Math.Min((int)Vp8Tables.Vp7YdcQlookup[uvdc], 132),
            ChromaAc = (short)Vp8Tables.Vp7YacQlookup[uvac],
        };
    }

    private static int RefToUpdate(ref VpxRac c, bool update, int reference)
    {
        if (update) return FrameCurrent;
        return c.UInt(2) switch
        {
            1 => FramePrevious,
            2 => reference == FrameGolden ? FrameAltref : FrameGolden,
            _ => FrameNone,
        };
    }

    private void ResetProbabilityTables()
    {
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < 16; j++)
                Vp8Tables.TokenDefaultProbs.Slice((i * 8 + Vp8Tables.CoeffBand[j]) * 33, 33).CopyTo(_prob.Token.AsSpan(i * TokenStride + j * 33));
        Vp8Tables.Pred16x16ProbInter.CopyTo(_prob.Pred16x16);
        Vp8Tables.Pred8x8cProbInter.CopyTo(_prob.Pred8x8c);
        if (_vp7)
        {
            Vp8Tables.Vp7MvDefaultProb[..17].CopyTo(_prob.Mvc);
            Vp8Tables.Vp7MvDefaultProb[17..].CopyTo(_prob.Mvc.AsSpan(19));
        }
        else Vp8Tables.Vp8MvDefaultProb.CopyTo(_prob.Mvc);
        // memset of the segmentation and lf_delta structs
        _segEnabled = _segAbsolute = _segUpdateMap = _lfDeltaEnabled = false;
        Array.Clear(_segQuant);
        Array.Clear(_segFilter);
        Array.Clear(_lfDeltaMode);
        Array.Clear(_lfDeltaRef);
    }

    private void UpdateProbabilityTables(ref VpxRac c)
    {
        var up = Vp8Tables.TokenUpdateProbs;
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < 8; j++)
                for (int k = 0; k < 33; k++)
                    if (c.GetBranchy(up[(i * 8 + j) * 33 + k]))
                    {
                        byte prob = (byte)c.UInt(8);
                        for (int m = 0, b; (b = Vp8Tables.CoeffBandIndexes[j * 10 + m]) >= 0; m++) _prob.Token[i * TokenStride + b * 33 + k] = prob;
                    }
    }

    private void UpdatePredProbabilities(ref VpxRac c, int mvcSize)
    {
        if (c.Bit() != 0)
            for (int i = 0; i < 4; i++) _prob.Pred16x16[i] = (byte)c.UInt(8);
        if (c.Bit() != 0)
            for (int i = 0; i < 3; i++) _prob.Pred8x8c[i] = (byte)c.UInt(8);
        for (int i = 0; i < 2; i++)
            for (int j = 0; j < mvcSize; j++)
                if (c.GetBranchy(Vp8Tables.MvUpdateProb[i * 19 + j]))
                {
                    int v = c.UInt(7) << 1;
                    _prob.Mvc[i * 19 + j] = (byte)(v == 0 ? 1 : v);
                }
    }

    private void Vp8FrameHeader(ReadOnlySpan<byte> packet, int size)
    {
        if (size < 3) throw SharpFFException.InvalidData($"Insufficient data ({size}) for header");
        _keyframe = (packet[0] & 1) == 0;
        _profile = packet[0] >> 1 & 7;
        _invisible = (packet[0] & 0x10) == 0;
        int headerSize = (packet[0] | packet[1] << 8 | packet[2] << 16) >> 5;
        int pos = 3, width = Par.Width, height = Par.Height;
        if (headerSize > size - pos - (_keyframe ? 7 : 0)) throw SharpFFException.InvalidData("Header size larger than data provided");
        if (_keyframe)
        {
            if (packet[3] != 0x9d || packet[4] != 0x01 || packet[5] != 0x2a) throw SharpFFException.InvalidData("Invalid start code");
            width = BinaryPrimitives.ReadUInt16LittleEndian(packet[6..]) & 0x3fff;
            height = BinaryPrimitives.ReadUInt16LittleEndian(packet[8..]) & 0x3fff;
            pos += 7;
            _updateGolden = _updateAltref = FrameCurrent;
            ResetProbabilityTables();
        }
        _racBuffer.Reset(size, 9);
        var c = _racBuffer.Add(packet, pos, headerSize);
        pos += headerSize;
        if (_keyframe)
        {
            _colorspace = c.Bit() != 0;
            _fullRange = c.Bit() != 0;
        }
        _segEnabled = c.Bit() != 0;
        if (_segEnabled) ParseSegmentInfo(ref c); else _segUpdateMap = false;
        _filterSimple = c.Bit() != 0;
        _filterLevel = c.UInt(6);
        _filterSharpness = c.UInt(3);
        _lfDeltaEnabled = c.Bit() != 0;
        if (_lfDeltaEnabled && c.Bit() != 0) UpdateLfDeltas(ref c);
        SetupPartitions(ref c, packet, pos, size);

        if (!_haveBuffers || width != Par.Width || height != Par.Height || (width + 15) / 16 != _mbWidth || (height + 15) / 16 != _mbHeight)
            UpdateDimensions(width, height);
        Vp8Quants(ref c);
        if (!_keyframe)
        {
            bool golden = c.Bit() != 0, altref = c.Bit() != 0;
            _updateGolden = RefToUpdate(ref c, golden, FrameGolden);
            _updateAltref = RefToUpdate(ref c, altref, FrameAltref);
            _signBias[FrameGolden] = c.Bit();
            _signBias[FrameAltref] = c.Bit();
        }
        _updateProbabilities = c.Bit() != 0;
        if (!_updateProbabilities) _savedProb.CopyFrom(_prob);
        _updateLast = _keyframe || c.Bit() != 0;
        UpdateProbabilityTables(ref c);
        _mbSkipEnabled = c.Bit() != 0;
        if (_mbSkipEnabled) _prob.MbSkip = (byte)c.UInt(8);
        if (!_keyframe)
        {
            _prob.Intra = (byte)c.UInt(8);
            _prob.Last = (byte)c.UInt(8);
            _prob.Golden = (byte)c.UInt(8);
            UpdatePredProbabilities(ref c, 19);
        }
        _c = c;
    }

    private void Vp7FrameHeader(ReadOnlySpan<byte> packet, int size)
    {
        if (size < 4) throw SharpFFException.InvalidData("vp7: packet too small");
        _profile = packet[0] >> 1 & 7;
        if (_profile > 1) throw SharpFFException.InvalidData($"Unknown profile {_profile}");
        _keyframe = (packet[0] & 1) == 0;
        _invisible = false;
        int part1 = (packet[0] | packet[1] << 8 | packet[2] << 16) >> 4, pos = 4 - _profile;
        if (size < pos + part1) throw SharpFFException.InvalidData("vp7: packet too small");
        _racBuffer.Reset(size, 2);
        var c = _racBuffer.Add(packet, pos, part1);
        pos += part1;
        int width = Par.Width, height = Par.Height, alpha = 0, beta = 0;
        if (_keyframe)
        {
            width = c.UInt(12);
            height = c.UInt(12);
            c.UInt(4); // scaling is ignored
            _updateGolden = _updateAltref = FrameCurrent;
            ResetProbabilityTables();
            Zigzag.CopyTo(_prob.Scan);
        }
        if (_keyframe || _profile > 0) Array.Clear(_interDcPred);
        for (int i = 0; i < 4; i++)
        {
            _featureEnabled[i] = c.Bit() != 0;
            if (!_featureEnabled[i]) continue;
            _featurePresentProb[i] = (byte)c.UInt(8);
            for (int j = 0; j < 3; j++) _featureIndexProb[i * 3 + j] = c.Bit() != 0 ? (byte)c.UInt(8) : (byte)255;
            int bits = Vp8Tables.Vp7FeatureValueSize[_profile * 4 + i];
            if (bits == 0) continue;
            for (int j = 0; j < 4; j++) if (c.Bit() != 0) c.UInt(bits); // the values are only logged
        }
        _segEnabled = _segUpdateMap = _lfDeltaEnabled = false;
        _numPartitions = 1;
        _partitions[0] = _racBuffer.Add(packet, pos, size - pos);
        if (!_haveBuffers || width != Par.Width || height != Par.Height || (width + 15) / 16 != _mbWidth || (height + 15) / 16 != _mbHeight)
            UpdateDimensions(width, height);
        Vp7Quants(ref c);
        if (!_keyframe)
        {
            _updateGolden = c.Bit() != 0 ? FrameCurrent : FrameNone;
            _signBias[FrameGolden] = 0;
        }
        _updateLast = _updateProbabilities = true;
        bool fadePresent = true;
        if (_profile > 0)
        {
            _updateProbabilities = c.Bit() != 0;
            if (!_updateProbabilities) _savedProb.CopyFrom(_prob);
            if (!_keyframe) fadePresent = c.Bit() != 0;
        }
        if (c.IsEnd()) throw SharpFFException.InvalidData("vp7: header too short");
        if (fadePresent && c.Bit() != 0)
        {
            alpha = (sbyte)c.UInt(8);
            beta = (sbyte)c.UInt(8);
        }
        if (_profile == 0) _filterSimple = c.Bit() != 0;
        if (c.Bit() != 0)
            for (int i = 1; i < 16; i++) _prob.Scan[i] = Zigzag[c.UInt(4)];
        if (_profile > 0) _filterSimple = c.Bit() != 0;
        _filterLevel = c.UInt(6);
        _filterSharpness = c.UInt(3);
        UpdateProbabilityTables(ref c);
        _mbSkipEnabled = false;
        if (!_keyframe)
        {
            _prob.Intra = (byte)c.UInt(8);
            _prob.Last = (byte)c.UInt(8);
            UpdatePredProbabilities(ref c, 17);
        }
        if (c.IsEnd()) throw SharpFFException.InvalidData("vp7: header too short");
        _c = c;
        if (!_keyframe && (alpha != 0 || beta != 0)) Fade(alpha, beta);
    }

    /// <summary>vp7_fade_frame: changes the brightness of the previous frame, but not of the golden one.</summary>
    private void Fade(int alpha, int beta)
    {
        if (_ref[FramePrevious] is not { } prev || _ref[FrameGolden] is not { } golden)
            throw SharpFFException.InvalidData("Discarding interframe without a prior keyframe!");
        int width = _mbWidth * 16, height = _mbHeight * 16;
        var dst = prev;
        if (golden == prev)
        {
            dst = FindFreePicture();
            AllocPicture(dst);
            _ref[FramePrevious] = dst;
            for (int p = 1; p < 3; p++)
                for (int y = 0; y < height / 2; y++) prev.Frame.Row(p, y, width / 2).CopyTo(dst.Frame.Row(p, y, width / 2));
        }
        for (int y = 0; y < height; y++)
        {
            var s = prev.Frame.Row(0, y, width);
            var d = dst.Frame.Row(0, y, width);
            for (int x = 0; x < d.Length; x++) d[x] = MathUtil.ClipUInt8(s[x] + ((s[x] * beta) >> 8) + alpha);
        }
    }

    protected override void Decode(Packet packet)
    {
        if (DecodePicture(packet.PaddedData, packet.Size) is not { } pic) return;
        var f = NewFrame();
        f.Ref(pic);
        SetTiming(f, packet);
        if ((f.Flags & FrameFlags.Discard) == 0) f.BestEffortTimestamp = _ptsCorrection.Guess(packet.Pts, packet.Dts);
        Output(f);
    }

    /// <summary>vp78_decode_frame. Returns the picture to show (owned by the decoder) or null.</summary>
    /// <param name="packet">The data followed by the usual zero padding.</param>
    public Frame? DecodePicture(ReadOnlySpan<byte> packet, int size)
    {
        if (_vp7) Vp7FrameHeader(packet, size); else Vp8FrameHeader(packet, size);
        if (_webp && !_keyframe) throw SharpFFException.InvalidData("WebP: inter frame");
        _prev = _ref[FrameCurrent];
        _deblock = _filterLevel != 0;
        foreach (var p in _pictures)
            if (p.InUse && !p.Held && p != _prev && p != _ref[FramePrevious] && p != _ref[FrameGolden] && p != _ref[FrameAltref]) p.Release();
        if (!_colorspace) Par.ColorSpace = 5; // AVCOL_SPC_BT470BG
        Par.ColorRange = CodedRange;
        if (!_keyframe && (_ref[FramePrevious] is null || _ref[FrameGolden] is null || _ref[FrameAltref] is null))
            throw SharpFFException.InvalidData("Discarding interframe without a prior keyframe!");

        _cur = FindFreePicture();
        AllocPicture(_cur);
        _ref[FrameCurrent] = _cur;
        var f = _cur.Frame;
        ImageUtil.SetProps(f, Par);
        f.IsKey = _keyframe;
        f.PictureType = _keyframe ? PictureType.I : PictureType.P;
        _next[FrameAltref] = _updateAltref != FrameNone ? _ref[_updateAltref] : _ref[FrameAltref];
        _next[FrameGolden] = _updateGolden != FrameNone ? _ref[_updateGolden] : _ref[FrameGolden];
        _next[FramePrevious] = _updateLast ? _cur : _ref[FramePrevious];
        _next[FrameCurrent] = _cur;

        // a truncated picture is still shown, only a VP7 mode partition error is reported
        if (_jobs is null) DecodeMacroblocks();
        else
        {
            // as many packets are in flight as there are jobs, so the next one in turn has ended
            var job = _jobs[_nextJob];
            _nextJob = (_nextJob + 1) % _jobs.Length;
            job.Prepare();
            SubmitJob(job);
        }
        _next.CopyTo(_ref, 0);
        if (!_updateProbabilities) (_prob, _savedProb) = (_savedProb, _prob);
        return _invisible ? null : f;
    }
}
