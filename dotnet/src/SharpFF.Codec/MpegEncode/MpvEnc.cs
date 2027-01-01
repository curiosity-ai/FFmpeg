// Port of the picture level of libavcodec/mpegvideo_enc.c, with libavcodec/mpegvideo.c and libavcodec/motion_est.c initialisation (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.Mpeg4;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.MpegEncode;

internal enum IdctKind { Simple, Xvid, Int, Wmv2 }

/// <summary>MPVMainEncContext: options, picture queue, rate control and everything that is shared by the slice contexts.</summary>
internal abstract partial class MpvEnc : Encoder
{
    protected const int LambdaMax = 32767, Qp2Lambda = 118, MaxBFramesLimit = 16;

    public readonly MpvOptions Opt;
    protected readonly OptionReader Reader;
    public readonly MpvContext Main = new();
    protected MpvContext[] _slices = [];

    // ---- set by the codec in Setup
    public CodecId Id => Par.CodecId;
    public OutFormat Format;
    public int MsVersion;
    public bool LowDelay = true, IntraOnly, QuarterSample, Obmc, H263Aic, ModifiedQuant, UmvPlus, AltInterVlc, SliceStructured, FlipFlopRounding, LoopFilter, RtpMode, MpegQuant,
        DataPartitioning, AlternateScan, QScaleType, HasDcVal, ProgressiveSequence, SeqEnd;
    protected bool CanDelay, CanSlice;
    public int RtpPayload, IntraDcPrecision, GobIndex = 1, MbInfo;
    public int MpvFlags, IntraPenalty, MotionEstMode;
    public bool BitExact, AdaptiveQuant, FixedQScale;
    public bool IsMjpeg => Format == OutFormat.Mjpeg;
    public int TbNum, TbDen;

    // ---- transform and quantisation
    public int DctAlgo, QuantKind, IntraQuantBias, InterQuantBias, MaxQCoeff = 2047, MinQCoeff = -2048;
    public IdctKind IdctAlgo;
    public UnquantKind UnquantType;
    public byte[] Perm = new byte[64];
    public bool PermTranspose, PermNone;
    public Scan IntraScan = null!, InterScan = null!;
    public readonly ushort[] IntraMatrix = new ushort[64], ChromaIntraMatrix = new ushort[64], InterMatrix = new ushort[64];
    public int[] QIntra = [], QChroma = [], QInter = [];
    public short[] QIntra16 = [], QChroma16 = [], QInter16 = [];
    public int[] DctOffset = [];
    public short[]? Basis;
    public int AcEscLength;
    public byte[] IntraAcLength = [], IntraAcLastLength = [], InterAcLength = [], InterAcLastLength = [];
    public byte[]? IntraChromaAcLength, IntraChromaAcLastLength, LumaDcLength;

    // ---- motion estimation
    public int SubSearchKind;
    public byte[] FCodeTab = s_defaultFCode;
    public int ReconstructionMask;

    private static readonly byte[] s_defaultFCode = DefaultFCode();
    private static byte[] DefaultFCode()
    {
        var t = new byte[2 * MpvContext.MaxMv + 1];
        t.AsSpan(MpvContext.MaxMv - 16, 32).Fill(1);
        return t;
    }

    // ---- picture queue and rate control state
    private readonly EncPic?[] _input = new EncPic?[MaxBFramesLimit + 1], _reordered = new EncPic?[MaxBFramesLimit + 1];
    private readonly Stack<EncPic> _sourcePool = new();
    private readonly EncPic[] _recon = new EncPic[4];
    protected int _maxBFrames, _gopSize, _lMin, _lMax;
    private int _bStrategy;
    private int _inputNumber, _codedNumber, _pictureInGop, _nextLambda;
    private long _userPts = FFConst.NoPts, _dtsDelta, _reorderedPts;
    private PictureType _lastPictType;
    protected PictureType _lastNonBType;
    private readonly int[] _lastLambdaFor = new int[5];
    protected int _headerBits, _frameBits, _stuffingBits, VbvDelayPos;
    private long _totalBits, _mbVarSum, _mcMbVarSum;
    private bool _vbvIgnoreQMax;
    protected readonly long[] Errors = new long[3];
    private Frame[]? _tmpFrames;
    private System.Text.StringBuilder? _stats;
    public override string? StatsOut => _stats?.ToString();

    protected MpvEnc(CodecParameters par, Rational timeBase, CodecOptions options) : base(par, timeBase, options)
    {
        Reader = new(options);
        Opt = new(Reader);
        Main.M = this;
    }

    public bool Has(Flag f) => (Opt.Flags & f) != 0;
    protected static SharpFFException Invalid(string s) => SharpFFException.InvalidArgument(s);

    // ---------------------------------------------------------------- codec hooks

    /// <summary>The codec specific part of ff_mpv_encode_init: output format, delay and flags.</summary>
    protected abstract void Setup();
    /// <summary>Runs after the scan tables, the matrices and the default length tables were set up.</summary>
    protected virtual void InitCodec() { }
    /// <summary>Runs last, when everything is initialised.</summary>
    protected virtual void Finish() { }
    protected abstract void EncodePictureHeader();
    public abstract void EncodeMacroblock(MpvContext s, int motionX, int motionY);
    public virtual void EndSlice(MpvContext s, int lastMbY) { }
    public virtual void InitPartitions(MpvContext s) { }
    public virtual bool IsGobStart(MpvContext s, bool start, int mbX, int mbY) => start;
    public virtual void WriteResyncHeader(MpvContext s, int mbY) { }
    public virtual int MapRow(MpvContext s, int order, int passes) => order / passes;
    public virtual void ReorderMbIndex(MpvContext s) { }
    public virtual void EndThread(MpvContext s) { }
    /// <summary>Called before anything else of a picture is encoded (again for each VBV retry).</summary>
    protected virtual void BeginPicture() { }
    /// <summary>Called when the quantiser is known; MJPEG puts it into its matrices.</summary>
    protected virtual void SetPictureMatrices() { }
    protected virtual void CleanQScales() { }
    protected virtual void WriteTrailer(MpvContext s) { }
    protected virtual void AddSideData(Packet p) { }
    /// <summary>Row of the input frame that becomes row y of a plane.</summary>
    protected virtual int SourceRow(int y, int height) => y;

    // ---------------------------------------------------------------- initialisation

    private int QScaleOf(int q) => QScaleType ? Mpeg12Data.NonLinearQscale[q] : q << 1;

    /// <summary>ff_convert_matrix.</summary>
    protected void ConvertMatrix(int[] qmat, short[] qmat16, ushort[] matrix, int bias, int qmin, int qmax)
    {
        for (int q = qmin; q <= qmax; q++)
        {
            int q2 = QScaleOf(q);
            for (int i = 0; i < 64; i++)
            {
                long den = (long)q2 * matrix[Perm[i]];
                if (DctAlgo == 1)
                {
                    qmat[q * 64 + i] = (int)((2UL << 35) / (ulong)(den * AanTables.Scales[i]));
                    continue;
                }
                qmat[q * 64 + i] = (int)((2UL << 21) / (ulong)den);
                if (DctAlgo != 0) continue;
                int m = (ushort)((2 << 16) / den);
                if (m is 0 or 32768) m = 32767;
                qmat16[q * 128 + i] = (short)m;
                int a = bias * 256;
                qmat16[q * 128 + 64 + i] = (short)((a >= 0 ? a + (m >> 1) : a - (m >> 1)) / m);
            }
        }
    }

    protected static void CheckMatrix(ushort[]? m, int min, int max)
    {
        if (m == null) return;
        foreach (ushort v in m)
            if (v < min || v > max) throw Invalid($"Invalid matrix value {v}, must be in [{min}, {max}]");
    }

    protected void InitTransforms()
    {
        (IdctAlgo, PermTranspose) = Opt.IdctAlgo switch
        {
            1 => (IdctKind.Int, false),
            14 => (IdctKind.Xvid, false),
            20 => throw SharpFFException.NotSupported("floating point AAN IDCT"),
            _ => (IdctKind.Simple, true),
        };
        SetPermutation();
        DctAlgo = Opt.DctAlgo switch { 0 or 3 => 0, 1 => 1, 6 => 6, _ => 2 };
        QuantKind = Opt.Trellis != 0 ? 2 : DctAlgo == 0 ? 0 : 1;
        UnquantType = Format == OutFormat.Mjpeg ? UnquantKind.Mjpeg
            : MpegQuant || Id == CodecId.Mpeg2video ? UnquantKind.Mpeg2
            : Format is OutFormat.H263 or OutFormat.H261 ? UnquantKind.H263 : UnquantKind.Mpeg1;
    }

    protected void SetPermutation()
    {
        for (int i = 0; i < 64; i++)
            Perm[i] = IdctAlgo switch
            {
                IdctKind.Simple => (byte)((i >> 3) | ((i & 7) << 3)),
                IdctKind.Int => (byte)((i & 0x38) | ((i & 6) >> 1) | ((i & 1) << 2)),
                IdctKind.Xvid => XvidIdct.Permutation[i],
                _ => (byte)i,
            };
        PermNone = IdctAlgo == IdctKind.Wmv2;
        PermTranspose = IdctAlgo == IdctKind.Simple;
    }

    private void InitMatrices()
    {
        QIntra = new int[32 * 64];
        QIntra16 = new short[32 * 128];
        if (IsMjpeg)
        {
            QChroma = new int[32 * 64];
            QChroma16 = new short[32 * 128];
            return;
        }
        (QChroma, QChroma16) = (QIntra, QIntra16);
        bool mpeg4 = Id == CodecId.Mpeg4 && MpegQuant, flat = Format is OutFormat.H263 or OutFormat.H261;
        for (int i = 0; i < 64; i++)
        {
            int intra = mpeg4 ? Mpeg4Tables.DefaultIntraMatrix[i] : flat ? 16 : Mpeg12Data.DefaultIntraMatrix[i];
            int inter = mpeg4 ? Mpeg4Tables.DefaultNonIntraMatrix[i] : 16; // ff_mpeg1_default_non_intra_matrix
            IntraMatrix[Perm[i]] = ChromaIntraMatrix[Perm[i]] = Opt.IntraMatrix?[i] ?? (ushort)intra;
            InterMatrix[Perm[i]] = Opt.InterMatrix?[i] ?? (ushort)inter;
        }
        CheckMatrix(Opt.IntraMatrix, 1, 255);
        CheckMatrix(Opt.InterMatrix, 1, 255);
        ConvertMatrix(QIntra, QIntra16, IntraMatrix, IntraQuantBias, Opt.QMin, 31);
        if (IntraOnly) return;
        QInter = new int[32 * 64];
        QInter16 = new short[32 * 128];
        ConvertMatrix(QInter, QInter16, InterMatrix, InterQuantBias, Opt.QMin, 31);
    }

    private static void CheckCmp(int type)
    {
        if ((type & 0xFF) > Cmp.MedianSad) throw Invalid("invalid cmp function selection");
    }

    /// <summary>ff_me_init.</summary>
    protected void InitMotionEstimation()
    {
        var s = Main;
        if (Math.Min(Opt.DiaSize, Opt.PreDiaSize) < -64) throw Invalid("ME_MAP size is too small for SAB diamond");
        if (Id == CodecId.H261) Opt.SubCmp = Opt.MeCmp;
        foreach (int t in (ReadOnlySpan<int>)[Opt.PreCmp, Opt.MeCmp, Opt.SubCmp, Opt.MbCmp, Opt.SkipCmp]) CheckCmp(t);
        if (Has(Flag.IlDct))
        {
            CheckCmp(Opt.IldctCmp);
            // the others have no function for intra macroblocks
            if ((Opt.IldctCmp & 0xFF) is not (Cmp.Satd or Cmp.Zero or Cmp.Vsad or Cmp.Vsse)) throw Invalid("ildctcmp has to be satd, zero, vsad or vsse");
        }
        (s.PreCmp, s.MeCmpType, s.SubCmp, s.MbCmp) = (Opt.PreCmp & 0xFF, Opt.MeCmp & 0xFF, Opt.SubCmp & 0xFF, Opt.MbCmp & 0xFF);
        (s.PreCmpChroma, s.MeCmpChroma, s.SubCmpChroma, s.MbCmpChroma) = ((Opt.PreCmp & 256) != 0, (Opt.MeCmp & 256) != 0, (Opt.SubCmp & 256) != 0, (Opt.MbCmp & 256) != 0);
        int q = QuarterSample ? 1 : 0;
        s.MeFlags = q | (s.MeCmpChroma ? 2 : 0);
        s.MeSubFlags = q | (s.SubCmpChroma ? 2 : 0);
        s.MeMbFlags = q | (s.MbCmpChroma ? 2 : 0);
        SubSearchKind = Id == CodecId.H261 ? 0 : QuarterSample ? 1 : (Opt.SubCmp | Opt.MeCmp | Opt.MbCmp) == 0 ? 2 : 3;
        IntraPenalty = Opt.IntraPenalty;
        MotionEstMode = Opt.MotionEst;
    }

    /// <summary>ff_mpv_encode_init.</summary>
    public virtual void Init()
    {
        var s = Main;
        if (Par.Width <= 0 || Par.Height <= 0 || Par.Width > 65535 || Par.Height > 65535) throw Invalid("dimensions not set");
        if (TimeBase.Num <= 0 || TimeBase.Den <= 0) throw Invalid("The encoder timebase is not set.");
        s.ChromaFormat = Par.PixelFormat is PixelFormat.Yuv444p or PixelFormat.Yuvj444p ? 3 : Par.PixelFormat is PixelFormat.Yuv422p or PixelFormat.Yuvj422p ? 2 : 1;
        (s.Width, s.Height) = (Par.Width, Par.Height);
        if (Opt.GopSize > 600 && Opt.Strict > -2)
        {
            Log.Warn($"keyframe interval too large!, reducing it from {Opt.GopSize} to 600");
            Opt.GopSize = 600;
        }
        _gopSize = Opt.GopSize;
        if (Opt.MotionEst > 2) throw Invalid("motion_est iter is an option of the snow encoder");
        if (Opt.MaxBFrames > MaxBFramesLimit) Opt.MaxBFrames = MaxBFramesLimit;
        else if (Opt.MaxBFrames < 0) throw Invalid("max b frames must be 0 or positive for mpegvideo based encoders");
        _maxBFrames = Opt.MaxBFrames;
        if (_maxBFrames != 0 && !CanDelay) throw Invalid("B-frames not supported by codec");
        QuarterSample = Has(Flag.QPel);
        RtpPayload = Opt.RtpPayload;
        RtpMode = RtpPayload != 0;
        BitExact = Has(Flag.BitExact);
        MpvFlags = Opt.MpvFlags;
        if (_gopSize <= 1)
        {
            IntraOnly = true;
            _gopSize = 12;
        }
        FixedQScale = Has(Flag.QScale);
        AdaptiveQuant = (Opt.LumiMask != 0 || Opt.DarkMask != 0 || Opt.TcplxMask != 0 || Opt.ScplxMask != 0 || Opt.PMask != 0 || Opt.BorderMask != 0 || (MpvFlags & MpvFlag.QpRd) != 0) && !FixedQScale;
        LoopFilter = Has(Flag.Loop);
        CheckRates();
        CheckFeatures();
        _bStrategy = Has(Flag.Pass2) ? 0 : Opt.BStrategy;
        int gcd = (int)MathUtil.Gcd(TimeBase.Den, TimeBase.Num);
        (TbNum, TbDen) = (TimeBase.Num / gcd, TimeBase.Den / gcd);
        if (MpegQuant || Id is CodecId.Mpeg1video or CodecId.Mpeg2video or CodecId.Mjpeg or CodecId.Amv or CodecId.Speedhq) (IntraQuantBias, InterQuantBias) = (96, 0);
        else (IntraQuantBias, InterQuantBias) = (0, -64);
        if (Opt.QMin > Opt.QMax || Opt.QMin <= 0) throw Invalid("qmin and or qmax are invalid, they must be 0 < min <= max");
        s.YDcScaleTable = s.CDcScaleTable = Mpeg4Tables.ConstDcScale[..32].ToArray();
        s.ChromaQScaleTable = s_identity;
        Setup();
        Par.VideoDelay = LowDelay ? 0 : 1;
        ProgressiveSequence = !(Has(Flag.IlDct | Flag.IlMe) || AlternateScan);
        s.ProgressiveFrame = ProgressiveSequence;
        ReconstructionMask = Has(Flag.Psnr) || Opt.Mbd == 2 || Opt.SkipThreshold != 0 || Opt.SkipFactor != 0 ? 2 | 4 | 8 : IntraOnly ? 0 : 2 | 4;
        if (Opt.QMin > QScaleMax()) throw Invalid("qmin exceeds the encoder's maximum quantizer code");
        (_lMin, _lMax) = (Opt.LMin, Opt.LMax);
        if (_lMin < 0) _lMin = QScaleToLambda(Opt.QMin);
        if (_lMax < 0) _lMax = Math.Max(Math.Min(_lMin, LambdaMax), QScaleToLambda(Opt.BufferSize != 0 ? 31 : QScaleMax()));
        if (!QScaleType)
        {
            if (Opt.MbLMin == 0) Opt.MbLMin = 2 * Qp2Lambda;
            if (Opt.MbLMax == 0) Opt.MbLMax = 31 * Qp2Lambda;
        }
        _lMin = Math.Min(_lMin, _lMax);
        InitTransforms();
        InitMotionEstimation();
        InitDimensions();
        InitMatrices();
        var scan = AlternateScan ? Mpeg12Data.AlternateVerticalScan : Mpeg12Data.ZigZag;
        IntraScan = InterScan = new(scan, Perm);
        if (Format == OutFormat.H263) InitH263();
        InitCodec();
        InitBuffers();
        InitRateControl();
        var cpb = new byte[40];
        WriteCpb(cpb, ulong.MaxValue);
        Par.SideData ??= [];
        Par.SideData.RemoveAll(static d => d.Type == PacketSideDataType.CpbProperties);
        Par.SideData.Add(new(PacketSideDataType.CpbProperties, cpb));
        Par.BitRate = Opt.BitRate;
        if (Has(Flag.Pass1)) _stats = new();
        Finish();
    }

    private void WriteCpb(byte[] d, ulong delay)
    {
        BinaryPrimitives.WriteInt64LittleEndian(d, Opt.MaxRate);
        BinaryPrimitives.WriteInt64LittleEndian(d.AsSpan(8), Opt.MinRate);
        BinaryPrimitives.WriteInt64LittleEndian(d.AsSpan(16), Opt.BitRate);
        BinaryPrimitives.WriteInt64LittleEndian(d.AsSpan(24), Opt.BufferSize);
        BinaryPrimitives.WriteUInt64LittleEndian(d.AsSpan(32), delay);
    }

    private static readonly byte[] s_identity = [.. Enumerable.Range(0, 32).Select(static i => (byte)i)];

    private void CheckRates()
    {
        var o = Opt;
        double tb = (double)TimeBase.Num / TimeBase.Den;
        if (o.MaxRate != 0 && o.BufferSize == 0)
        {
            if (Id is CodecId.Mpeg1video or CodecId.Mpeg2video) o.BufferSize = (int)(Math.Max(o.MaxRate, 15000000) * 112L / 15000000 * 16384);
            else if (Id is CodecId.Mpeg4 or CodecId.Msmpeg4v2 or CodecId.Msmpeg4v3)
            {
                long r = o.MaxRate;
                o.BufferSize = (int)(r >= 15000000 ? 320 + (r - 15000000) * (760 - 320) / (38400000 - 15000000)
                    : r >= 2000000 ? 80 + (r - 2000000) * (320 - 80) / (15000000 - 2000000)
                    : r >= 384000 ? 40 + (r - 384000) * (80 - 40) / (2000000 - 384000) : 40) * 16384;
            }
        }
        if (o.MaxRate == 0 != (o.BufferSize == 0)) throw Invalid("Either both buffer size and max rate or neither must be specified");
        if (o.MinRate != 0 && o.MinRate > o.BitRate) throw Invalid("bitrate below min bitrate");
        if (o.MaxRate != 0 && o.MaxRate < o.BitRate) throw Invalid("bitrate above max bitrate");
        if (o.BufferSize != 0 && o.BitRate * TimeBase.Num > o.BufferSize * (long)TimeBase.Den) throw Invalid("VBV buffer too small for bitrate");
        if (!FixedQScale && o.BitRate * tb > o.BitRateTolerance)
        {
            double nbt = o.BitRate * tb * 5;
            Log.Warn($"bitrate tolerance {o.BitRateTolerance} too small for bitrate {o.BitRate}, overriding");
            o.BitRateTolerance = nbt <= int.MaxValue ? (int)nbt : int.MaxValue;
        }
    }

    private void CheckFeatures()
    {
        int w = Par.Width, h = Par.Height;
        if (Has(Flag.Mv4) && Id is not (CodecId.Mpeg4 or CodecId.H263 or CodecId.H263p or CodecId.Flv1)) throw Invalid("4MV not supported by codec");
        if (Obmc && Opt.Mbd != 0) throw Invalid("OBMC is only supported with simple mb decision");
        if (QuarterSample && Id != CodecId.Mpeg4) throw Invalid("qpel not supported by codec");
        if (Id is CodecId.Mpeg4 or CodecId.H263 or CodecId.H263p && (Par.SampleAspectRatio.Num > 255 || Par.SampleAspectRatio.Den > 255))
        {
            Rational.Reduce(out var sar, Par.SampleAspectRatio.Num, Par.SampleAspectRatio.Den, 255);
            Par.SampleAspectRatio = sar;
        }
        if (Id is CodecId.H263 or CodecId.H263p && (w > 2048 || h > 1152)) throw Invalid("H.263 does not support resolutions above 2048x1152");
        if (Id is CodecId.H263 or CodecId.H263p or CodecId.Rv20 && ((w | h) & 3) != 0) throw Invalid("width and height must be a multiple of 4");
        if (Id is CodecId.Wmv1 or CodecId.Wmv2 && (w & 1) != 0) throw Invalid("width must be multiple of 2");
        if (Has(Flag.IlDct | Flag.IlMe) && Id is not (CodecId.Mpeg4 or CodecId.Mpeg2video)) throw Invalid("interlacing not supported by codec");
        if ((MpvFlags & MpvFlag.CbpRd) != 0 && Opt.Trellis == 0) throw Invalid("CBP RD needs trellis quant");
        if ((MpvFlags & MpvFlag.QpRd) != 0 && Opt.Mbd != 2) throw Invalid("QP RD needs mbd=rd");
        if (Opt.ScThreshold < 1000000000 && Has(Flag.ClosedGop))
            throw SharpFFException.NotSupported("closed gop with scene change detection are not supported yet, set threshold to 1000000000");
        if (Has(Flag.LowDelay))
        {
            if (Id != CodecId.Mpeg2video && Opt.Strict >= 0) throw Invalid("low delay forcing is only available for mpeg2, set strict_std_compliance to 'unofficial' or lower in order to allow it");
            if (_maxBFrames != 0) throw Invalid("B-frames cannot be used with low delay");
        }
        if (Opt.Slices > 1 && !CanSlice) throw Invalid("Multiple slices are not supported by this codec");
    }

    private void InitDimensions()
    {
        var s = Main;
        s.MbWidth = (s.Width + 15) / 16;
        s.MbHeight = Id == CodecId.Mpeg2video && !ProgressiveSequence ? (s.Height + 31) / 32 * 2 : (s.Height + 15) / 16;
        s.MbStride = s.MbWidth + 1;
        s.B8Stride = s.MbWidth * 2 + 1;
        s.MbNum = s.MbWidth * s.MbHeight;
        (s.HEdgePos, s.VEdgePos) = (s.MbWidth * 16, s.MbHeight * 16);
        (s.ChromaXShift, s.ChromaYShift) = (s.ChromaFormat == 3 ? 0 : 1, s.ChromaFormat == 1 ? 1 : 0);
        s.Line = (s.MbWidth * 16 + 2 * EncPic.Edge + 31) & ~31;
        s.UvLine = s.Line >> s.ChromaXShift;
        s.BIdx = 2 * s.B8Stride + 4;
        s.MvO = s.MbStride + 1;
    }

    private EncPic NewPicture(bool recon)
    {
        var s = Main;
        int e = EncPic.Edge, h = s.MbHeight * 16 + 2 * e, ch = (s.MbHeight * 16 >> s.ChromaYShift) + 2 * e, y = s.Line * h, c = s.UvLine * ch, cx = e >> s.ChromaXShift;
        var p = new EncPic { B = new byte[y + 2 * c + 64], Line = s.Line, UvLine = s.UvLine, O0 = e * s.Line + e, O1 = y + e * s.UvLine + cx, O2 = y + c + e * s.UvLine + cx };
        if (!recon) return p;
        int n = s.MbStride * (s.MbHeight + 1) + 1, m = s.BIdx + s.B8Stride * (2 * s.MbHeight + 2) + 8;
        (p.QScale, p.MbType, p.MbSkip, p.FieldRef, p.MotionVal) = (new sbyte[n], new uint[n], new byte[n], new byte[2 * n], new Vec[m]);
        if (Format == OutFormat.H263) p.MotionVal1 = new Vec[m];
        return p;
    }

    private void InitBuffers()
    {
        var s = Main;
        int mbs = s.MbStride * (s.MbHeight + 1) + 1, mvs = (s.MbHeight + 2) * s.MbStride + 1 + s.MvO;
        (s.MbType, s.MbVar, s.McMbVar, s.MbMean, s.LambdaTable) = (new ushort[mbs], new ushort[mbs], new ushort[mbs], new byte[mbs], new int[mbs]);
        s.PMvTable = new Vec[mvs];
        bool b = _maxBFrames != 0, field = Id == CodecId.Mpeg4 || Has(Flag.IlMe);
        if (b) (s.BForwMvTable, s.BBackMvTable, s.BBidirForwMvTable, s.BBidirBackMvTable, s.BDirectMvTable) = (new Vec[mvs], new Vec[mvs], new Vec[mvs], new Vec[mvs], new Vec[mvs]);
        if (field)
        {
            s.PFieldMvTable = Tables<Vec>(4, mvs);
            s.PFieldSelect = Tables<byte>(2, mbs);
            if (b)
            {
                s.BFieldMvTable = Tables<Vec>(8, mvs);
                s.BFieldSelect = Tables<byte>(4, mbs);
            }
        }
        for (int i = 0; i < _recon.Length; i++) _recon[i] = NewPicture(true);
        // the MJPEG encoder uses its threads for whole frames unless told otherwise
        int threads = Id == CodecId.Mjpeg && Opt.FrameThreads ? 1 : Math.Max(Opt.Threads, 1);
        int n = Math.Clamp(!CanSlice ? 1 : Opt.Slices != 0 ? Opt.Slices : threads, 1, Math.Min(32, s.MbHeight));
        if (n > 1)
        {
            RtpMode = true;
            if (Id == CodecId.H263p) SliceStructured = true;
        }
        if (Opt.NoiseReduction != 0) DctOffset = new int[128];
        int blocks = s.BIdx + s.B8Stride * (2 * s.MbHeight + 1) + 2 * s.MbStride * (s.MbHeight + 1) + 8;
        s.MbIntraTable = new byte[mbs];
        s.MbIntraTable.AsSpan().Fill(1);
        if (MsVersion != 0) s.CodedBlock = new byte[blocks];
        HasDcVal = s.H263Pred != 0 || H263Aic;
        _slices = new MpvContext[n];
        for (int i = 0; i < n; i++)
        {
            var c = i == 0 ? s : s.Duplicate(new MpvContext { M = this });
            _slices[i] = c;
            (c.StartMbY, c.EndMbY) = ((s.MbHeight * i + n / 2) / n, (s.MbHeight * (i + 1) + n / 2) / n);
            if (HasDcVal)
            {
                c.DcVal = new short[blocks];
                c.DcVal.AsSpan().Fill(1024);
                c.AcVal = new short[blocks * 16];
            }
            c.InitSliceBuffers();
            c.Scratch = new byte[s.Line * 72 + 64];
            c.RdScratch = new byte[s.Line * 48 + 64];
            c.EdgeBuf = new byte[s.Line * 96 + 64];
            c.EmuIn = new byte[s.Line * 48 + 64];
            if (Opt.NoiseReduction != 0) c.DctErrorSum = new int[128];
            c.CodecState = NewCodecState();
            c.Pb = new(new byte[10000 + s.MbNum * 64 / n], 0, 10000 + s.MbNum * 64 / n);
        }

        static T[][] Tables<T>(int count, int size)
        {
            var t = new T[count][];
            for (int i = 0; i < count; i++) t[i] = new T[size];
            return t;
        }
    }

    protected virtual object? NewCodecState() => null;

    // ---------------------------------------------------------------- quantiser and lambda

    private static uint NonLinearBoundary(int code) => (uint)((Mpeg12Data.NonLinearQscale[code] + Mpeg12Data.NonLinearQscale[code + 1]) << 12) / 139;

    private int LambdaToQScale(uint lambda, int qmax)
    {
        int q = Opt.QMin;
        if (QScaleType)
        {
            while (q < qmax && lambda > NonLinearBoundary(q)) q++;
            return q;
        }
        int v = (int)((lambda * 139 + 128 * 64) >> 14);
        return v < q ? q : v > qmax ? qmax : v;
    }

    private int QScaleToLambda(int q) => QScaleType ? Mpeg12Data.NonLinearQscale[q] * Qp2Lambda / 2 : Math.Min(q, 1024) * Qp2Lambda;

    public int QScaleMax() => IsMjpeg ? Opt.QMax : Math.Min(Opt.QMax, 31);
    public int VbvQScaleMax() => _vbvIgnoreQMax ? Math.Max(31, QScaleMax()) : QScaleMax();

    private int MbXy(int i) => i % Main.MbWidth + i / Main.MbWidth * Main.MbStride;

    private bool RelaxNonLinearQMax()
    {
        if (!QScaleType || _vbvIgnoreQMax) return false;
        uint boundary = NonLinearBoundary(Opt.QMax);
        if (!AdaptiveQuant) return Main.Lambda > boundary;
        int n = (MpvFlags & MpvFlag.QpRd) != 0 ? 1 : Main.MbNum;
        for (int i = 0; i < n; i++)
            if ((uint)Main.LambdaTable[MbXy(i)] > boundary) return true;
        return false;
    }

    private bool IntraCodeOnly => QScaleType && AdaptiveQuant && Opt.SkipFactor == 0 && Main.PictType == PictureType.I && Opt.Mbd == 0 && Opt.Trellis == 0 && Opt.NoiseShaping == 0;

    private int VbvLambdaLimit()
    {
        int qmax = 0;
        if (!QScaleType) return _lMax;
        if (!FixedQScale) QMinMax(out _, out qmax, (int)Main.PictType);
        return Math.Min(Math.Max(_lMax, qmax), LambdaMax);
    }

    private bool CanRaiseLambda(int limit)
    {
        // the C code compares int with unsigned lambda values below 2^31
        if (!QScaleType || !AdaptiveQuant) return Main.Lambda < (uint)limit;
        if (IntraCodeOnly)
        {
            int code = LambdaToQScale((uint)limit, 31);
            if (code == Opt.QMin) return false;
            limit = (int)NonLinearBoundary(code - 1) + 1;
        }
        for (int i = 0; i < Main.MbNum; i++)
            if (Main.LambdaTable[MbXy(i)] < limit) return true;
        return false;
    }

    private static int NextLambda(int lambda, int minStep, int q, int nextQ) => (int)Math.Clamp(Math.Max((long)lambda + minStep, (long)lambda * nextQ / q), int.MinValue, int.MaxValue);

    private void RaiseMbLambdas(int limit, int minStep, int q, int nextQ)
    {
        bool codeOnly = IntraCodeOnly, changed;
        do
        {
            changed = !codeOnly;
            for (int i = 0; i < Main.MbNum; i++)
            {
                ref int lambda = ref Main.LambdaTable[MbXy(i)];
                int next = NextLambda(lambda, minStep, q, nextQ);
                if (QScaleType) next = Math.Min(next, Math.Max(lambda, limit));
                if (!changed && LambdaToQScale((uint)next, 31) != LambdaToQScale((uint)lambda, 31)) changed = true;
                lambda = next;
            }
            if (!changed) _nextLambda = Math.Min(limit, NextLambda(_nextLambda, minStep, q, nextQ));
        }
        while (!changed);
    }

    private void UpdateQScale()
    {
        var s = Main;
        s.QScale = LambdaToQScale(s.Lambda, VbvQScaleMax());
        s.Lambda2 = (s.Lambda * s.Lambda + 64) >> 7;
    }

    // ---------------------------------------------------------------- picture queue

    protected override void Encode(Frame frame) => EncodeInput(frame, PictureType.None, FrameQuality ?? Opt.GlobalQuality);

    protected override void Drain()
    {
        if (!CanDelay) return;
        while (EncodePictureCore(null, PictureType.None, 0) > 0) { }
    }

    /// <summary>Encodes one frame and returns the number of bytes that came out.</summary>
    protected int EncodeInput(Frame f, PictureType type, int quality)
    {
        if (f.Width != Par.Width || f.Height != Par.Height) throw Invalid("the frame size changed");
        return EncodePictureCore(f, type, quality);
    }

    protected static void DrawEdges(byte[] b, int o, int stride, int w, int h, int pw, int ph, bool top)
    {
        for (int y = 0; y < h; y++)
        {
            int r = o + y * stride;
            b.AsSpan(r - pw, pw).Fill(b[r]);
            b.AsSpan(r + w, pw).Fill(b[r + w - 1]);
        }
        int n = w + 2 * pw;
        if (top)
            for (int y = 1; y <= ph; y++) b.AsSpan(o - pw, n).CopyTo(b.AsSpan(o - pw - y * stride));
        for (int y = 0; y < ph; y++) b.AsSpan(o - pw + (h - 1) * stride, n).CopyTo(b.AsSpan(o - pw + (h + y) * stride));
    }

    private EncPic LoadFrame(Frame f, long pts, int number, PictureType type, int quality)
    {
        var s = Main;
        var p = _sourcePool.TryPop(out var q) ? q : NewPicture(false);
        bool pad = (s.Width & 15) != 0 || s.Height != 16 * s.MbHeight;
        int vpad = Id == CodecId.Mpeg2video && !ProgressiveSequence && ((s.Height + 31) & ~31) - s.Height > 16 ? 32 : 16;
        for (int i = 0; i < 3; i++)
        {
            int hs = i == 0 ? 0 : s.ChromaXShift, vs = i == 0 ? 0 : s.ChromaYShift, w = (s.Width + (1 << hs) - 1) >> hs, h = (s.Height + (1 << vs) - 1) >> vs, o = p.Plane(i), stride = p.Stride(i);
            for (int y = 0; y < h; y++) f.Row(i, SourceRow(y, h), w).CopyTo(p.B.AsSpan(o + y * stride));
            if (pad) DrawEdges(p.B, o, stride, w, h, 16 >> hs, vpad >> vs, false);
        }
        (p.Type, p.Quality, p.Pts, p.Duration, p.DisplayNumber, p.BFrameScore) = (type, quality, pts, f.Duration, number, 0);
        LoadFrameProperties(p, f);
        return p;
    }

    protected virtual void LoadFrameProperties(EncPic p, Frame f) =>
        (p.Interlaced, p.TopFieldFirst, p.RepeatPict, p.SideData) = ((f.Flags & FrameFlags.Interlaced) != 0, (f.Flags & FrameFlags.TopFieldFirst) != 0, f.RepeatPict, f.SideData);

    private void LoadInput(Frame? f, PictureType type, int quality)
    {
        int delay = _maxBFrames != 0 ? _maxBFrames : LowDelay ? 0 : 1, flush = 1;
        EncPic? pic = null;
        if (f != null)
        {
            long pts = f.Pts;
            int number = _inputNumber++;
            if (pts != FFConst.NoPts)
            {
                if (Id == CodecId.Mpeg4 && (pts > long.MaxValue / 2 / TbNum || pts < long.MinValue / 2 / TbNum)) throw SharpFFException.NotSupported($"pts {pts} is out of the supported range");
                if (_userPts != FFConst.NoPts)
                {
                    if (pts <= _userPts) throw Invalid($"Invalid pts ({pts}) <= last ({_userPts})");
                    if (!LowDelay && number == 1) _dtsDelta = pts - _userPts;
                }
                _userPts = pts;
            }
            else if (_userPts != FFConst.NoPts) _userPts = pts = _userPts + 1;
            else pts = number;
            pic = LoadFrame(f, pts, number, type, quality);
        }
        else if (_reordered[1] == null)
        {
            for (flush = 0; flush < delay + 1; flush++)
                if (_input[flush] != null) break;
            delay -= flush - 1;
        }
        for (int i = flush; i <= MaxBFramesLimit; i++) _input[i - flush] = _input[i];
        for (int i = MaxBFramesLimit + 1 - flush; i <= MaxBFramesLimit; i++) _input[i] = null;
        _input[delay] = pic;
    }

    private bool SkipCheck(EncPic p, EncPic r)
    {
        var s = Main;
        int score = 0;
        long score64 = 0;
        for (int plane = 0; plane < 3; plane++)
        {
            int stride = p.Stride(plane), bw = plane != 0 ? 1 : 2, po = p.Plane(plane), ro = r.Plane(plane);
            for (int y = 0; y < s.MbHeight * bw; y++)
                for (int x = 0; x < s.MbWidth * bw; x++)
                {
                    int o = 8 * (x + y * stride);
                    int v = s.Compare(Opt.SkipCmp & 0xFF, 1, p.B, po + o, r.B, ro + o, stride, 8);
                    switch (Math.Abs(Opt.SkipExp))
                    {
                        case 0: score = Math.Max(score, v); break;
                        case 1: score += Math.Abs(v); break;
                        case 2: score64 += v * (long)v; break;
                        case 3: score64 += Math.Abs(v * (long)v * v); break;
                        case 4: score64 += v * (long)v * (v * (long)v); break;
                    }
                }
        }
        if (score != 0) score64 = score;
        if (Opt.SkipExp < 0) score64 = (long)Math.Pow(score64 / (double)s.MbNum, -1.0 / Opt.SkipExp);
        return score64 < Opt.SkipThreshold || score64 < (Opt.SkipFactor * (long)(int)s.Lambda) >> 8;
    }

    private int IntraCount(EncPic a, EncPic b)
    {
        int w = Main.Width & ~15, h = Main.Height & ~15, n = 0, stride = a.Line;
        for (int y = 0; y < h; y += 16)
            for (int x = 0; x < w; x += 16)
            {
                int o = a.O0 + x + y * stride, sad = MeCmp.Sad16(a.B, o, b.B, o, stride, 16), mean = (MeCmp.PixSum(a.B, o, stride) + 128) >> 8, sae = 0;
                for (int j = 0; j < 16; j++)
                    foreach (byte v in a.B.AsSpan(o + j * stride, 16)) sae += Math.Abs(v - mean);
                if (sae + 500 < sad) n++;
            }
        return n;
    }

    private static void Shrink(int scale, EncPic s, int plane, Frame d, int w, int h)
    {
        int o = s.Plane(plane), stride = s.Stride(plane), n = 1 << scale, round = scale == 0 ? 0 : 1 << (2 * scale - 1);
        for (int y = 0; y < h; y++)
        {
            var row = d.Row(plane, y, w);
            for (int x = 0; x < w; x++)
            {
                int sum = round;
                for (int j = 0; j < n; j++)
                    for (int i = 0; i < n; i++) sum += s.B[o + (y * n + j) * stride + x * n + i];
                row[x] = (byte)(sum >> (2 * scale));
            }
        }
    }

    /// <summary>estimate_best_b_count: encodes the next pictures with every possible number of B-frames.</summary>
    private int EstimateBestBCount()
    {
        int scale = Opt.BrdScale, w = Main.Width >> scale, h = Main.Height >> scale, best = -1;
        int pLambda = _lastLambdaFor[2], bLambda = _lastLambdaFor[3];
        if (bLambda == 0) bLambda = pLambda;
        uint lambda2 = (uint)(bLambda * bLambda + 64) >> 7;
        long bestRd = long.MaxValue;
        if (_tmpFrames == null)
        {
            _tmpFrames = new Frame[_maxBFrames + 2];
            for (int i = 0; i < _tmpFrames.Length; i++)
            {
                _tmpFrames[i] = new();
                _tmpFrames[i].AllocVideo(PixelFormat.Yuv420p, w, h);
            }
        }
        for (int i = 0; i < _maxBFrames + 2; i++)
        {
            var p = i != 0 ? _input[i - 1] : Main.Next;
            if (p == null) continue;
            Shrink(scale, p, 0, _tmpFrames[i], w, h);
            Shrink(scale, p, 1, _tmpFrames[i], (w + 1) >> 1, (h + 1) >> 1);
            Shrink(scale, p, 2, _tmpFrames[i], (w + 1) >> 1, (h + 1) >> 1);
        }
        var par = new CodecParameters { CodecType = MediaType.Video, CodecId = Id, Width = w, Height = h, PixelFormat = PixelFormat.Yuv420p };
        var o = new CodecOptions
        {
            ["flags"] = "+psnr" + (Has(Flag.QPel) ? "+qpel" : "") + (BitExact ? "+bitexact" : ""), ["q"] = "1", ["dct"] = $"{Opt.DctAlgo}", ["mbd"] = $"{Opt.Mbd}",
            ["cmp"] = $"{Opt.MeCmp}", ["mbcmp"] = $"{Opt.MbCmp}", ["subcmp"] = $"{Opt.SubCmp}", ["bf"] = $"{_maxBFrames}",
        };
        for (int j = 0; j < _maxBFrames + 1; j++)
        {
            if (_input[j] == null) break;
            using var c = NewInstance(par, new(TbNum, TbDen), o);
            c.Init();
            long rd = 0;
            c.EncodeInput(_tmpFrames[0], PictureType.I, Qp2Lambda);
            for (int i = 0; i < _maxBFrames + 1 && _input[i] != null; i++)
            {
                bool isP = i % (j + 1) == j || i == _maxBFrames || _input[i + 1] == null;
                int size = c.EncodeInput(_tmpFrames[i + 1], isP ? PictureType.P : PictureType.B, isP ? pLambda : bLambda);
                rd += (long)((ulong)size * lambda2 >> 4);
            }
            int total = 0, n;
            while ((n = c.EncodePictureCore(null, PictureType.None, 0)) > 0) total += n;
            rd += (long)((ulong)total * lambda2 >> 4);
            rd += c.Errors[0] + c.Errors[1] + c.Errors[2];
            if (rd >= bestRd) continue;
            bestRd = rd;
            best = j;
        }
        return best;
    }

    /// <summary>A new encoder of the same type for trial encodes.</summary>
    protected abstract MpvEnc NewInstance(CodecParameters par, Rational timeBase, CodecOptions options);

    private void Move(int from, int to, PictureType type)
    {
        var p = _input[from]!;
        _input[from] = null;
        p.Type = type;
        p.CodedNumber = _codedNumber++;
        _reordered[to] = p;
    }

    /// <summary>set_bframe_chain_length.</summary>
    private void SetChainLength()
    {
        var s = Main;
        if (_reordered[0] != null || _input[0] == null) return;
        if ((Opt.SkipThreshold != 0 || Opt.SkipFactor != 0) && _pictureInGop < _gopSize && s.Next != null && SkipCheck(_input[0]!, s.Next))
        {
            _sourcePool.Push(_input[0]!);
            _input[0] = null;
            VbvUpdate(0);
            return;
        }
        if (s.Next == null || IntraOnly)
        {
            Move(0, 0, PictureType.I);
            return;
        }
        int b = 0;
        if (Has(Flag.Pass2))
            for (int i = 0; i < _maxBFrames + 1; i++)
            {
                int n = _input[0]!.DisplayNumber + i;
                if (n >= _rcEntries.Length) break;
                if (_input[i] == null)
                {
                    _rcEntries[n - 1].NewPictType = 2;
                    break;
                }
                _input[i]!.Type = (PictureType)_rcEntries[n].NewPictType;
            }
        if (_bStrategy == 0)
        {
            b = _maxBFrames;
            while (b != 0 && _input[b] == null) b--;
        }
        else if (_bStrategy == 1)
        {
            for (int i = 1; i < _maxBFrames + 1; i++)
                if (_input[i] is { BFrameScore: 0 } p) p.BFrameScore = IntraCount(p, _input[i - 1]!) + 1;
            for (int i = 0; ; i++)
                if (i >= _maxBFrames + 1 || _input[i] == null || _input[i]!.BFrameScore - 1 > s.MbNum / Opt.BSensitivity)
                {
                    b = Math.Max(0, i - 1);
                    break;
                }
            for (int i = 0; i < b + 1; i++) _input[i]!.BFrameScore = 0;
        }
        else b = EstimateBestBCount();
        if (Id == CodecId.Mpeg4)
            while (b != 0 && _input[b]!.Pts * TbNum - s.LastNonBTime > ushort.MaxValue) b--;
        for (int i = b - 1; i >= 0; i--)
            if (_input[i]!.Type is not (PictureType.None or PictureType.B)) b = i;
        if (_pictureInGop + b >= _gopSize)
        {
            if ((MpvFlags & MpvFlag.StrictGop) != 0 && _gopSize > _pictureInGop) b = _gopSize - _pictureInGop - 1;
            else
            {
                if (Has(Flag.ClosedGop)) b = 0;
                _input[b]!.Type = PictureType.I;
            }
        }
        if (Has(Flag.ClosedGop) && b != 0 && _input[b]!.Type == PictureType.I) b--;
        Move(b, 0, _input[b]!.Type == PictureType.I ? PictureType.I : PictureType.P);
        for (int i = 0; i < b; i++) Move(i, i + 1, PictureType.B);
    }

    /// <summary>select_input_picture; returns the source of the picture to encode.</summary>
    private EncPic? SelectInput()
    {
        for (int i = 1; i <= MaxBFramesLimit; i++) _reordered[i - 1] = _reordered[i];
        _reordered[MaxBFramesLimit] = null;
        SetChainLength();
        var p = _reordered[0];
        _reordered[0] = null;
        if (p == null) return null;
        var s = Main;
        EncPic? cur = null;
        foreach (var r in _recon)
            if (r != s.Last && r != s.Next) cur = r;
        (cur!.Type, cur.Quality, cur.Pts, cur.Duration, cur.DisplayNumber, cur.CodedNumber) = (p.Type, p.Quality, p.Pts, p.Duration, p.DisplayNumber, p.CodedNumber);
        (cur.Interlaced, cur.TopFieldFirst, cur.RepeatPict, cur.Opaque, cur.SideData) = (p.Interlaced, p.TopFieldFirst, p.RepeatPict, p.Opaque, p.SideData);
        cur.Reference = p.Type != PictureType.B;
        cur.MotionVal.AsSpan().Clear();
        cur.MotionVal1.AsSpan().Clear();
        s.New = p;
        s.Cur = cur;
        if (InPlace) CopyLastRow(p, cur);
        s.PictureNumber = p.DisplayNumber;
        return p;
    }

    /// <summary>
    /// Interlaced MPEG-2 can have a macroblock row that is completely below the picture, whose source is the repeated last row. Without a
    /// rate control buffer, C reconstructs into the buffer of the source, moved by 16 samples, so that this row holds reconstructed samples
    /// by then. The last row of the source in the same place of the reconstructed picture gives the same result.
    /// </summary>
    internal bool InPlace => Id == CodecId.Mpeg2video && Opt.BufferSize == 0 && Main.MbHeight * 16 - Main.Height >= 16;

    private void CopyLastRow(EncPic src, EncPic cur)
    {
        var s = Main;
        for (int i = 0; i < 3; i++)
        {
            int hs = i == 0 ? 0 : s.ChromaXShift, vs = i == 0 ? 0 : s.ChromaYShift, h = (s.Height + (1 << vs) - 1) >> vs, o = (h - 1) * cur.Stride(i);
            src.B.AsSpan(src.Plane(i) + o, (s.Width + (1 << hs) - 1) >> hs).CopyTo(cur.B.AsSpan(cur.Plane(i) + o + 16));
        }
    }

    /// <summary>reordered_input_picture[i].</summary>
    protected EncPic? Queued(int i) => i <= MaxBFramesLimit ? _reordered[i] : null;

    private void StartFrame()
    {
        var s = Main;
        if (s.PictType != PictureType.B)
        {
            s.Last = s.Next;
            s.Next = s.Cur;
        }
        if (s.DctErrorSum == null) return;
        for (int intra = 0; intra < 2; intra++)
        {
            var sum = s.DctErrorSum.AsSpan(intra * 64, 64);
            if (s.DctCount[intra] > 1 << 16)
            {
                foreach (ref int v in sum) v >>= 1;
                s.DctCount[intra] >>= 1;
            }
            for (int i = 0; i < 64; i++) DctOffset[intra * 64 + i] = (ushort)((Opt.NoiseReduction * s.DctCount[intra] + sum[i] / 2) / (sum[i] + 1));
        }
    }

    private void EndFrame()
    {
        var s = Main;
        if (s.UnrestrictedMv && s.Cur.Reference && !IntraOnly)
        {
            int h = s.ChromaXShift, v = s.ChromaYShift;
            DrawEdges(s.Cur.B, s.Cur.O0, s.Line, s.HEdgePos, s.VEdgePos, 16, 16, true);
            DrawEdges(s.Cur.B, s.Cur.O1, s.UvLine, s.HEdgePos >> h, s.VEdgePos >> v, 16 >> h, 16 >> v, true);
            DrawEdges(s.Cur.B, s.Cur.O2, s.UvLine, s.HEdgePos >> h, s.VEdgePos >> v, 16 >> h, 16 >> v, true);
        }
        _lastPictType = s.PictType;
        _lastLambdaFor[(int)s.PictType] = s.Cur.Quality;
        if (s.PictType != PictureType.B) _lastNonBType = s.PictType;
    }

    /// <summary>ff_mpv_encode_picture; returns the size of the packet (0 = none).</summary>
    private int EncodePictureCore(Frame? frame, PictureType type, int quality)
    {
        var s = Main;
        bool seqEnd = frame == null && SeqEnd;
        _vbvIgnoreQMax = false;
        _pictureInGop++;
        LoadInput(frame, type, quality);
        var source = SelectInput();
        for (int i = 1; seqEnd && i <= MaxBFramesLimit; i++) seqEnd = _input[i] == null && _reordered[i] == null;
        if (source == null)
        {
            _frameBits = 0;
            return 0;
        }
        if (MbInfo != 0)
        {
            s.MbInfoData ??= new byte[s.MbNum * 12];
            s.PrevMbInfo = s.LastMbInfo = s.MbInfoSize = 0;
        }
        s.PictType = source.Type;
        StartFrame();
        do EncodeOnce();
        while (Opt.BufferSize != 0 && VbvRetry(seqEnd));
        if (Has(Flag.Pass1)) _stats!.Append(Pass1Stats(s));
        for (int i = 0; i < 3; i++) Errors[i] += s.EncodingError[i];
        s.Pb.Flush();
        _frameBits = s.Pb.Count;
        Stuff(VbvUpdate(_frameBits + (seqEnd ? 32 : 0)));
        if (seqEnd)
        {
            s.EnsureSpace(64);
            s.Pb.Put(32, 0x1B7);
            s.Pb.Flush();
            _frameBits = s.Pb.Count;
        }
        var pkt = NewPacket();
        int errors = Has(Flag.Psnr) ? 3 : 0;
        var stats = new byte[8 + 8 * errors];
        BinaryPrimitives.WriteInt32LittleEndian(stats, s.Cur.Quality);
        stats[4] = (byte)s.PictType;
        stats[5] = (byte)errors;
        for (int i = 0; i < errors; i++) BinaryPrimitives.WriteInt64LittleEndian(stats.AsSpan(8 + 8 * i), s.EncodingError[i]);
        if (MbInfo != 0) pkt.SetSideData(PacketSideDataType.H263MbInfo, s.MbInfoData.AsSpan(0, s.MbInfoSize).ToArray());
        pkt.SetSideData(PacketSideDataType.QualityStats, stats);
        SetVbvDelay(pkt);
        _totalBits += _frameBits;
        pkt.Pts = pkt.Dts = s.Cur.Pts;
        pkt.Duration = s.Cur.Duration;
        pkt.Flags = s.Cur.Key ? PacketFlags.Key : 0;
        if (!LowDelay && s.PictType != PictureType.B)
        {
            pkt.Dts = s.Cur.CodedNumber == 0 ? pkt.Pts - _dtsDelta : _reorderedPts;
            _reorderedPts = pkt.Pts;
        }
        _sourcePool.Push(source);
        int size = _frameBits / 8;
        if (size == 0) return 0;
        pkt.CopyFrom(s.Pb.Buf.AsSpan(s.Pb.Start, size));
        AddSideData(pkt);
        Output(pkt);
        return size;
    }

    private void EncodeOnce()
    {
        EncodePicture();
        EndFrame();
        WriteTrailer(Main);
    }

    /// <summary>Raises the quantiser when the picture does not fit into the VBV buffer; true = encode again.</summary>
    private bool VbvRetry(bool seqEnd)
    {
        var s = Main;
        int maxSize = (int)Math.Max(_bufferIndex * Opt.MaxVbvUse, _bufferIndex - 500), minStep = Opt.Mbd == 2 || Opt.Trellis != 0 || QScaleType ? 1 : (1 << 14) / 139;
        if (s.Pb.Count + (seqEnd ? 32 : 0) <= maxSize) return false;
        bool relax = RelaxNonLinearQMax();
        int limit = VbvLambdaLimit();
        if (!relax && !CanRaiseLambda(limit)) return false;
        if (relax) _nextLambda = s.Cur.Quality;
        else
        {
            int code = s.QScale, q = code, next = code + 1, lambda = QScaleType && AdaptiveQuant ? s.Cur.Quality : (int)s.Lambda;
            if (QScaleType) (next, q) = (Mpeg12Data.NonLinearQscale[Math.Min(next, 31)], Mpeg12Data.NonLinearQscale[Math.Min(q, 30)]);
            _nextLambda = NextLambda(lambda, minStep, q, next);
            if (QScaleType && code < 31 && !AdaptiveQuant && (MpvFlags & MpvFlag.QpRd) == 0)
            {
                if (Opt.Mbd != 2 && Opt.Trellis == 0) _nextLambda = (int)Math.Max((uint)_nextLambda, NonLinearBoundary(code) + 1);
                if (code < 30) _nextLambda = (int)Math.Min((uint)_nextLambda, NonLinearBoundary(code + 1));
            }
            if (QScaleType) _nextLambda = Math.Min(_nextLambda, limit);
            if (AdaptiveQuant) RaiseMbLambdas(limit, minStep, q, next);
        }
        s.MbSkipped = false;
        if (s.PictType == PictureType.P) s.NoRounding ^= FlipFlopRounding;
        if (s.PictType != PictureType.B)
        {
            s.TimeBase = s.LastTimeBase;
            s.LastNonBTime = s.Time - s.PpTime;
        }
        _vbvIgnoreQMax = true;
        return true;
    }

    private void Stuff(int count)
    {
        var s = Main;
        _stuffingBits = 8 * count;
        if (count == 0) return;
        s.EnsureSpace(count + 64);
        if (Id is CodecId.Mpeg1video or CodecId.Mpeg2video)
            while (count-- > 0) s.Pb.Put(8, 0);
        else if (Id == CodecId.Mpeg4)
        {
            s.Pb.Put(32, 0x1C3);
            count -= 4;
            while (count-- > 0) s.Pb.Put(8, 0xFF);
        }
        else _stuffingBits = 0;
        s.Pb.Flush();
        _frameBits = s.Pb.Count;
    }

    private void SetVbvDelay(Packet pkt)
    {
        if (Opt.MaxRate == 0 || Opt.MinRate != Opt.MaxRate || Format != OutFormat.Mpeg1 || 90000L * (Opt.BufferSize - 1) > Opt.MaxRate * 0xFFFFL) return;
        double inBits = Opt.MaxRate * ((double)TbNum / TbDen);
        int minBits = _frameBits - 8 * (VbvDelayPos - 1);
        double bits = _bufferIndex + minBits - inBits;
        int delay = Math.Max((int)(bits * 90000 / Opt.MaxRate), (int)((minBits * 90000L + Opt.MaxRate - 1) / Opt.MaxRate));
        var p = Main.Pb.Buf.AsSpan(Main.Pb.Start + VbvDelayPos, 3);
        p[0] = (byte)(p[0] & 0xF8 | delay >> 13);
        p[1] = (byte)(delay >> 5);
        p[2] = (byte)(p[2] & 7 | delay << 3);
        var cpb = new byte[40];
        BinaryPrimitives.WriteInt64LittleEndian(cpb.AsSpan(32), delay * 300);
        pkt.SetSideData(PacketSideDataType.CpbProperties, cpb);
    }

    // ---------------------------------------------------------------- one picture

    private void EstimateQp(bool dryRun)
    {
        var s = Main;
        if (_nextLambda != 0)
        {
            s.Cur.Quality = _nextLambda;
            if (!dryRun) _nextLambda = 0;
        }
        else if (!FixedQScale) s.Cur.Quality = (int)RateEstimateQScale(dryRun);
        else if (QScaleType) s.Cur.Quality = Math.Clamp(s.Cur.Quality, 0, LambdaMax);
        if (AdaptiveQuant)
        {
            int qmax = VbvQScaleMax();
            for (int i = 0; i < s.MbNum; i++)
            {
                int xy = MbXy(i);
                s.Cur.QScale[xy] = (sbyte)LambdaToQScale((uint)s.LambdaTable[xy], qmax);
            }
            CleanQScales();
            s.Lambda = (uint)s.LambdaTable[0];
        }
        else s.Lambda = (uint)s.Cur.Quality;
        UpdateQScale();
    }

    private void SelectFCodes()
    {
        var s = Main;
        bool il = Has(Flag.IlMe), trunc = IntraPenalty != 0;
        if (s.PictType == PictureType.P)
        {
            s.FCode = s.GetBestFCode(s.PMvTable, Cand.Inter);
            if (il) s.FCode = Math.Max(s.FCode, Math.Max(s.GetBestFCode(s.PFieldMvTable[0], Cand.InterI), s.GetBestFCode(s.PFieldMvTable[3], Cand.InterI)));
            s.FixLongPMvs(trunc ? Cand.Inter : Cand.Intra);
            s.FixLongMvs(null, 0, s.PMvTable, s.FCode, Cand.Inter, trunc);
            if (il)
                for (int i = 0; i < 4; i++) s.FixLongMvs(s.PFieldSelect[i >> 1], i & 1, s.PFieldMvTable[i], s.FCode, Cand.InterI, trunc);
        }
        else if (s.PictType == PictureType.B)
        {
            s.FCode = Math.Max(s.GetBestFCode(s.BForwMvTable, Cand.Forward), s.GetBestFCode(s.BBidirForwMvTable, Cand.Bidir));
            s.BCode = Math.Max(s.GetBestFCode(s.BBackMvTable, Cand.Backward), s.GetBestFCode(s.BBidirBackMvTable, Cand.Bidir));
            s.FixLongMvs(null, 0, s.BForwMvTable, s.FCode, Cand.Forward, true);
            s.FixLongMvs(null, 0, s.BBackMvTable, s.BCode, Cand.Backward, true);
            s.FixLongMvs(null, 0, s.BBidirForwMvTable, s.FCode, Cand.Bidir, true);
            s.FixLongMvs(null, 0, s.BBidirBackMvTable, s.BCode, Cand.Bidir, true);
            if (il)
                for (int i = 0; i < 8; i++)
                {
                    bool back = i >= 4;
                    s.FixLongMvs(s.BFieldSelect[i >> 1], i & 1, s.BFieldMvTable[i], back ? s.BCode : s.FCode, back ? Cand.BackwardI | Cand.BidirI : Cand.ForwardI | Cand.BidirI, true);
                }
        }
    }

    /// <summary>encode_picture.</summary>
    private void EncodePicture()
    {
        var s = Main;
        BeginPicture();
        if (s.PictType == PictureType.I) s.NoRounding = MsVersion >= 3;
        else if (s.PictType != PictureType.B) s.NoRounding ^= FlipFlopRounding;
        if (Has(Flag.Pass2))
        {
            EstimateQp(true);
            Get2PassFCode();
        }
        else if (!FixedQScale)
        {
            s.Lambda = (uint)_lastLambdaFor[(int)(s.PictType == PictureType.B ? s.PictType : _lastNonBType)];
            UpdateQScale();
        }
        s.MbIntra = false;
        for (int i = 0; i < _slices.Length; i++)
        {
            var c = _slices[i];
            if (i != 0) _slices[i] = c = s.Duplicate(c);
            c.Pb = new(c.Pb.Buf, 0, c.Pb.Buf.Length);
            c.MeInitPic();
        }
        if (s.PictType != PictureType.I)
        {
            s.Lambda = (uint)((int)s.Lambda * Opt.MePenaltyCompensation + 128 >> 8);
            s.Lambda2 = (uint)(s.Lambda2 * (long)Opt.MePenaltyCompensation + 128 >> 8);
            if (s.PictType != PictureType.B && (Opt.MePre != 0 && _lastNonBType == PictureType.I || Opt.MePre == 2))
                foreach (var c in _slices) c.PreEstimateMotionThread();
            foreach (var c in _slices) c.EstimateMotionThread();
        }
        else
        {
            s.MbType.AsSpan().Fill(Cand.Intra);
            if (!FixedQScale)
                foreach (var c in _slices) c.MbVarThread();
        }
        for (int i = 1; i < _slices.Length; i++) s.MergeAfterMe(_slices[i]);
        _mcMbVarSum = s.McMbVarSumTemp;
        _mbVarSum = s.MbVarSumTemp;
        if (s.SceneChangeScore > Opt.ScThreshold && s.PictType == PictureType.P)
        {
            s.PictType = PictureType.I;
            s.MbType.AsSpan().Fill(Cand.Intra);
            if (MsVersion >= 3) s.NoRounding = true;
        }
        if (!UmvPlus) SelectFCodes();
        EstimateQp(false);
        if (s.QScale < 3 && MaxQCoeff <= 128 && s.PictType == PictureType.I && !FixedQScale) s.QScale = 3;
        SetPictureMatrices();
        s.Cur.Key = s.PictType == PictureType.I;
        s.Cur.Type = s.PictType;
        if (s.Cur.Key) _pictureInGop = 0;
        s.MbX = s.MbY = 0;
        s.LastBits = s.Pb.Count;
        EncodePictureHeader();
        _headerBits = s.Pb.Count - s.LastBits;
        // before the first slice is encoded: that changes the quantiser and lambda of the main context
        foreach (var c in _slices)
            if (c != s)
                (c.PictType, c.FCode, c.BCode, c.QScale, c.Lambda, c.Lambda2, c.FramePredFrameDct, c.ProgressiveFrame, c.PartitionedFrame) =
                    (s.PictType, s.FCode, s.BCode, s.QScale, s.Lambda, s.Lambda2, s.FramePredFrameDct, s.ProgressiveFrame, s.PartitionedFrame);
        foreach (var c in _slices) c.EncodeThread();
        for (int i = 1; i < _slices.Length; i++) s.MergeAfterEncode(_slices[i]);
    }
}
