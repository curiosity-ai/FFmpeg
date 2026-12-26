// Port of libavcodec/mpeg12enc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.MpegEncode;

/// <summary>Tables shared by the encoders that use the MPEG-1/2 coefficient codes (also SpeedHQ and MJPEG statistics).</summary>
internal static class Mpeg12Enc
{
    public const int Elements = 111;
    public static readonly byte[] MaxLevel = new byte[64], IndexRun = new byte[64];

    static Mpeg12Enc() => LevelRun(Mpeg12Data.Run, Mpeg12Data.Level, MaxLevel, IndexRun);

    /// <summary>ff_rl_init_level_run.</summary>
    public static void LevelRun(ReadOnlySpan<byte> run, ReadOnlySpan<byte> level, byte[] maxLevel, byte[] indexRun, int elements = Elements)
    {
        indexRun.AsSpan().Fill((byte)elements);
        for (int i = 0; i < elements; i++)
        {
            int r = run[i];
            if (indexRun[r] == elements) indexRun[r] = (byte)i;
            maxLevel[r] = Math.Max(maxLevel[r], level[i]);
        }
    }

    /// <summary>ff_mpeg1_init_uni_ac_vlc.</summary>
    public static byte[] AcLength(byte[] maxLevel, byte[] indexRun, ReadOnlySpan<byte> vlcBits)
    {
        var t = new byte[64 * 128];
        for (int i = 0; i < 128; i++)
        {
            int a = Math.Abs(i - 64);
            if (a == 0) continue;
            for (int run = 0; run < 64; run++)
                t[run * 128 + i] = (byte)(a > maxLevel[run] || indexRun[run] + a - 1 >= Elements ? vlcBits[Elements] + 6 + 8 : vlcBits[indexRun[run] + a - 1] + 1);
        }
        return t;
    }

    public static byte[] Bits(ReadOnlySpan<byte> vlc)
    {
        var t = new byte[vlc.Length / 2];
        for (int i = 0; i < t.Length; i++) t[i] = vlc[2 * i + 1];
        return t;
    }

    /// <summary>[run * 64 + level] = code &lt;&lt; 9 | bits + 1 (the sign is the lowest code bit); 0 = escape.</summary>
    public static uint[] Codes(ReadOnlySpan<byte> vlc)
    {
        var t = new uint[4096];
        for (int run = 0; run < 64; run++)
            for (int l = 1; l <= MaxLevel[run]; l++)
            {
                int c = IndexRun[run] + l - 1;
                t[run * 64 + l] = (uint)(vlc[2 * c] << 9 | vlc[2 * c + 1] + 1);
            }
        return t;
    }

    /// <summary>mpeg1_*_dc_uni: [diff + 255] = code &lt;&lt; 8 | bits.</summary>
    public static uint[] Dc(ReadOnlySpan<ushort> code, ReadOnlySpan<byte> bits)
    {
        var t = new uint[511];
        for (int i = -255; i < 256; i++)
        {
            int diff = i < 0 ? i - 1 : i, index = BitOperations.Log2((uint)(2 * Math.Abs(i)) | 1);
            t[i + 255] = (uint)(bits[index] + index | ((code[index] << index) + (diff & (1 << index) - 1)) << 8);
        }
        return t;
    }
}

/// <summary>MPEG-1 and MPEG-2 video.</summary>
internal sealed partial class Mpeg12Encoder : MpvEnc
{
    private static readonly byte[] s_length1 = Mpeg12Enc.AcLength(Mpeg12Enc.MaxLevel, Mpeg12Enc.IndexRun, Mpeg12Enc.Bits(Mpeg12Data.Mpeg1Vlc));
    private static readonly byte[] s_length2 = Mpeg12Enc.AcLength(Mpeg12Enc.MaxLevel, Mpeg12Enc.IndexRun, Mpeg12Enc.Bits(Mpeg12Data.Mpeg2Vlc));
    private static readonly uint[] s_codes1 = Mpeg12Enc.Codes(Mpeg12Data.Mpeg1Vlc), s_codes2 = Mpeg12Enc.Codes(Mpeg12Data.Mpeg2Vlc);
    private static readonly uint[] s_lumDc = Mpeg12Enc.Dc(Mpeg12Data.DcLumCode, Mpeg12Data.DcLumBits), s_chromDc = Mpeg12Enc.Dc(Mpeg12Data.DcChromaCode, Mpeg12Data.DcChromaBits);
    private static readonly byte[][] s_mvPenalty = Penalties();
    private static readonly byte[] s_fCodeTab = FCodes();

    private readonly bool _mpeg2, _scanOffset, _a53, _intraVlc;
    private readonly int _seqDispExt = -1, _videoFormat = 5;
    private bool _dropFrame, _framePredFrameDct = true;
    private long _timecodeStart;
    private int _frameRateIndex, _gopPicture;
    private Rational _frameRateExt = new(1, 1);

    public Mpeg12Encoder(CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o)
    {
        _mpeg2 = par.CodecId == CodecId.Mpeg2video;
        CanDelay = CanSlice = true;
        _dropFrame = Reader.Bool("drop_frame_timecode");
        _scanOffset = Reader.Bool("scan_offset");
        _timecodeStart = Reader.Long("timecode_frame_start", -1, -1);
        if (!_mpeg2) return;
        IntraDcPrecision = Reader.Int("intra_dc_precision", -1, -1, 3);
        if (IntraDcPrecision < 0)
        {
            IntraDcPrecision = Opt.IntraDcPrecision;
            if (IntraDcPrecision < 0) IntraDcPrecision += 8;
            else if (IntraDcPrecision >= 8) IntraDcPrecision -= 8;
            if (IntraDcPrecision < 0) throw Invalid("intra dc precision must be positive, note some applications use 0 and some 8 as base meaning 8bit, the value must not be smaller than that");
            if (IntraDcPrecision > 3) throw Invalid("intra dc precision too large");
        }
        _intraVlc = Reader.Bool("intra_vlc");
        QScaleType = Reader.Bool("non_linear_quant");
        AlternateScan = Reader.Bool("alternate_scan");
        SeqEnd = Reader.Bool("seq_end");
        _a53 = Reader.Bool("a53cc", true);
        _seqDispExt = Reader.Int("seq_disp_ext", -1, -1, 1, ("auto", -1), ("never", 0), ("always", 1));
        _videoFormat = Reader.Int("video_format", 5, 0, 7, ("component", 0), ("pal", 1), ("ntsc", 2), ("secam", 3), ("mac", 4), ("unspecified", 5));
        MpegQuant = true;
    }

    protected override MpvEnc NewInstance(CodecParameters par, Rational timeBase, CodecOptions options) => new Mpeg12Encoder(par, timeBase, options);

    // ---------------------------------------------------------------- tables

    /// <summary>ff_mpeg12_frame_rate_tab and ff_mpeg2_frame_rate_tab.</summary>
    public static readonly Rational[] Rates1 = Mpeg12Data.FrameRates[1..14];
    public static readonly Rational[] Rates2 = [.. ((ReadOnlySpan<int>)[1, 2, 3, 4, 5, 6, 8, 9, 10, 12, 15, 16, 18, 20, 24, 25, 30, 32, 36, 40, 45, 48, 50, 60, 72, 75, 80, 90, 96, 100, 120, 150, 180, 200, 240]).ToArray().Select(static n => new Rational(n, 1)),
        .. ((ReadOnlySpan<int>)[750, 800, 960, 1000, 1200, 1250, 1500, 1600, 1875, 2000, 2400, 2500, 3000, 3750, 4000, 4800, 5000, 6000, 7500, 8000, 10000, 12000, 15000, 20000, 24000, 30000, 60000]).ToArray().Select(static n => new Rational(n, 1001))];

    private static byte[][] Penalties()
    {
        var t = new byte[MpvContext.MaxFCode + 1][];
        t[0] = new byte[2 * MpvContext.MaxDmv + 1];
        for (int f = 1; f < t.Length; f++)
        {
            t[f] = new byte[2 * MpvContext.MaxDmv + 1];
            for (int mv = -MpvContext.MaxDmv; mv <= MpvContext.MaxDmv; mv++)
            {
                int code = mv == 0 ? 0 : (Math.Abs(mv) - 1 >> f - 1) + 1;
                t[f][mv + MpvContext.MaxDmv] = (byte)(code == 0 ? 1 : code < 17 ? Mpeg12Data.MbMotionVector[2 * code + 1] + f : 11 + f);
            }
        }
        return t;
    }

    private static byte[] FCodes()
    {
        var t = new byte[2 * MpvContext.MaxMv + 1];
        for (int f = MpvContext.MaxFCode; f > 0; f--) t.AsSpan(MpvContext.MaxMv - (8 << f), 16 << f).Fill((byte)f);
        return t;
    }

    // ---------------------------------------------------------------- initialisation

    public override void Init()
    {
        int max = _mpeg2 ? 16383 : 4095, w = Par.Width, h = Par.Height;
        if (SeqEnd && Has(Flag.LowDelay)) throw Invalid("Sequence end code is not supported with low delay");
        if (SeqEnd && (Opt.SkipThreshold | Opt.SkipFactor) != 0) throw Invalid("Sequence end code is not supported with frame skipping");
        if (w > max || h > max) throw Invalid($"{(_mpeg2 ? "MPEG-2 video" : "MPEG-1 video")} does not support resolutions above {max}x{max}");
        if ((w & 0xFFF) == 0 && (h & 0xFFF) == 1) throw Invalid("Width / Height is invalid for MPEG2");
        if (Opt.Strict > -1 && ((w & 0xFFF) == 0 || (h & 0xFFF) == 0)) throw Invalid("Width or Height are not allowed to be multiples of 4096\nadd '-strict -1' if you want to use them anyway.");
        if (QScaleType && Opt.QMax > 28) throw Invalid("non linear quant only supports qmax <= 28 currently");
        bool is420 = Par.PixelFormat == PixelFormat.Yuv420p;
        if (Opt.Profile == -99)
        {
            if (Opt.Level != -99) throw Invalid("Set profile and level");
            Opt.Profile = is420 ? 4 : 0;
        }
        if (Opt.Level == -99)
        {
            if (Opt.Profile == 0) Opt.Level = w <= 720 && h <= 608 ? 5 : 2;
            else
            {
                if (Opt.Profile != 1 && !is420) throw Invalid("Only High(1) and 4:2:2(0) profiles support 4:2:2 color sampling");
                Opt.Level = w <= 720 && h <= 576 ? 8 : w <= 1440 ? 6 : 4;
            }
        }
        base.Init();
    }

    protected override void Setup()
    {
        Format = OutFormat.Mpeg1;
        LowDelay = Has(Flag.LowDelay);
        if (_mpeg2) RtpMode = true;
        (MinQCoeff, MaxQCoeff) = _mpeg2 ? (-2047, 2047) : (-255, 255);
        FCodeTab = s_fCodeTab;
        var s = Main;
        s.MvPenalty = s_mvPenalty;
        var dc = new byte[32];
        dc.AsSpan().Fill((byte)(8 >> IntraDcPrecision));
        s.YDcScaleTable = s.CDcScaleTable = dc;
        IntraAcLength = IntraAcLastLength = _intraVlc ? s_length2 : s_length1;
        InterAcLength = InterAcLastLength = s_length1;
    }

    protected override void Finish()
    {
        const int maxRow = 0xAF - 1;
        if (!_mpeg2 && _slices[^1].StartMbY > maxRow)
        {
            int n = _slices.Length - 1;
            _slices[n].StartMbY = maxRow;
            for (int i = 0; i < n; i++) (_slices[i].StartMbY, _slices[i].EndMbY) = ((maxRow * i + n / 2) / n, (maxRow * (i + 1) + n / 2) / n);
        }
        if (!FindFrameRate())
        {
            string text = $"MPEG-1/2 does not support {TimeBase.Den}/{TimeBase.Num} fps";
            if (Opt.Strict > -2) throw Invalid(text);
            Log.Warn(text + ", there may be AV sync issues");
        }
        if (_dropFrame && _frameRateIndex != 4) throw Invalid("Drop frame time code only allowed with 1001/30000 fps");
        if (Reader.Str("gop_timecode") is { } tc) ParseTimecode(tc);
        else _timecodeStart = 0;
    }

    private bool FindFrameRate()
    {
        Rational best = new(0, 0), target = TimeBase.Invert();
        for (int i = 1; i < 14 && (Opt.Strict <= -1 || i < 9); i++)
            for (int n = 1; n <= 4; n++)
                for (int d = 1; d <= 32; d++)
                {
                    if (!_mpeg2 && (d != 1 || n != 1) || MathUtil.Gcd(d, n) != 1) continue;
                    var q = new Rational(n, d) * Mpeg12Data.FrameRates[i];
                    int near = best.Num == 0 ? -1 : Rational.Nearer(target, best, q);
                    if (near < 0 || n == 1 && d == 1 && near == 0) (best, _frameRateIndex, _frameRateExt) = (q, i, new(n, d));
                }
        return Rational.Compare(target, best) == 0;
    }

    [GeneratedRegex(@"^\s*([+-]?\d+):\s*([+-]?\d+):\s*([+-]?\d+)(.)\s*([+-]?\d+)", RegexOptions.Singleline)]
    private static partial Regex TimecodeRegex();

    /// <summary>av_timecode_init_from_string.</summary>
    private void ParseTimecode(string text)
    {
        var m = TimecodeRegex().Match(text);
        if (!m.Success) throw SharpFFException.InvalidData("Unable to parse timecode, syntax: hh:mm:ss[:;.]ff");
        long hh = Part(1), mm = Part(2), ss = Part(3), ff = Part(5);
        var rate = Mpeg12Data.FrameRates[_frameRateIndex];
        int fps = (int)((rate.Num + rate.Den / 2L) / rate.Den);
        _dropFrame = m.Groups[4].Value != ":";
        if (_dropFrame && fps % 30 != 0) throw Invalid("Drop frame is only allowed with multiples of 30000/1001 FPS");
        long s = (hh * 3600 + mm * 60 + ss) * fps + ff;
        if (s != (int)s) throw Invalid("timecode out of range");
        if (_dropFrame)
        {
            long minutes = 60 * hh + mm;
            s -= fps / 30 * 2 * (minutes - minutes / 10);
        }
        _timecodeStart = (int)s;

        long Part(int i) => int.TryParse(m.Groups[i].ValueSpan, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int v) ? v : throw SharpFFException.InvalidData("Unable to parse timecode, syntax: hh:mm:ss[:;.]ff");
    }

    // ---------------------------------------------------------------- headers

    private static void Header(ref PutBits pb, uint code)
    {
        pb.Align();
        pb.Put(32, code);
    }

    private static void WriteMatrix(ref PutBits pb, ushort[]? m)
    {
        pb.Put(1, m != null ? 1 : 0);
        if (m != null)
            for (int i = 0; i < 64; i++) pb.Put(8, m[Mpeg12Data.ZigZag[i]] & 0xFF);
    }

    private static ReadOnlySpan<byte> FrameSideData(EncPic p, int type)
    {
        if (p.SideData != null)
            foreach (var d in p.SideData)
                if (d.Type == type) return d.Data;
        return default;
    }

    private void SequenceHeader(ref PutBits pb)
    {
        var s = Main;
        if (!s.Cur.Key) return;
        var rate = Mpeg12Data.FrameRates[_frameRateIndex];
        var aspect = Par.SampleAspectRatio;
        if (aspect.Num == 0 || aspect.Den == 0) aspect = new(1, 1);
        Header(ref pb, 0x1B3);
        pb.Put(12, s.Width & 0xFFF);
        pb.Put(12, s.Height & 0xFFF);
        long bestError = long.MaxValue;
        int info = 0;
        for (int i = 1; i < 15; i++)
        {
            long error = aspect.Num * (1L << 32) / aspect.Den;
            if (!_mpeg2 || i <= 1) error = (long)((float)error - (float)(1L << 32) / Mpeg12Data.Mpeg1Aspect[i]);
            else error -= (1L << 32) * Mpeg12Data.Mpeg2Aspect[i].Num * s.Height / s.Width / Mpeg12Data.Mpeg2Aspect[i].Den;
            error = Math.Abs(error);
            if (error - 2 <= bestError) (bestError, info) = (error, i);
        }
        pb.Put(4, info);
        pb.Put(4, _frameRateIndex);
        uint v = 0x3FFFF;
        if (Opt.MaxRate != 0)
        {
            v = (uint)((Opt.MaxRate + 399) / 400);
            if (v > 0x3FFFF && !_mpeg2) v = 0x3FFFF;
        }
        uint vbv = Opt.BufferSize != 0 ? (uint)Opt.BufferSize : (uint)(MathUtil.RescaleRnd(Opt.BitRate, 20, 1151929 / 2, Rounding.Zero) * 8 * 1024);
        vbv = (vbv + 16383) / 16384;
        pb.Put(18, v & 0x3FFFF);
        pb.Put(1, 1);
        pb.Put(10, vbv & 0x3FF);
        int mbs = s.MbWidth * s.MbHeight;
        bool constrained = s.Width <= 768 && s.Height <= 576 && mbs <= 396 && mbs * rate.Num <= 396 * 25 * rate.Den && rate.Num <= rate.Den * 30
            && Opt.MeRange != 0 && Opt.MeRange < 128 && vbv <= 20 && v <= 1856000 / 400 && !_mpeg2;
        pb.Put(1, constrained ? 1 : 0);
        WriteMatrix(ref pb, Opt.IntraMatrix);
        WriteMatrix(ref pb, Opt.InterMatrix);
        if (_mpeg2) SequenceExtensions(ref pb, v, vbv);

        Header(ref pb, 0x1B8);
        pb.Put(1, _dropFrame ? 1 : 0);
        uint fps = (uint)((rate.Num + rate.Den / 2) / rate.Den);
        ulong time = (ulong)(s.Cur.CodedNumber + _timecodeStart);
        _gopPicture = s.Cur.CodedNumber;
        if (_dropFrame) time = (ulong)AdjustNtsc((int)time, (int)fps);
        pb.Put(5, (uint)(time / (fps * 3600) % 24));
        pb.Put(6, (uint)(time / (fps * 60) % 60));
        pb.Put(1, 1);
        pb.Put(6, (uint)(time / fps % 60));
        pb.Put(6, (uint)(time % fps));
        pb.Put(1, Has(Flag.ClosedGop) || IntraOnly || _gopPicture == 0 ? 1 : 0);
        pb.Put(1, 0);
    }

    private static int AdjustNtsc(int frame, int fps)
    {
        if (fps == 0 || fps % 30 != 0) return frame;
        int drop = fps / 30 * 2, per10 = fps / 30 * 17982, d = frame / per10, m = frame % per10;
        return frame + 9 * drop * d + drop * ((m - drop) / (per10 / 10));
    }

    private void SequenceExtensions(ref PutBits pb, uint v, uint vbv)
    {
        var s = Main;
        int width = s.Width, height = s.Height;
        Header(ref pb, 0x1B5);
        pb.Put(4, 1);
        pb.Put(1, Opt.Profile == 0 ? 1 : 0);
        pb.Put(3, Opt.Profile & 7);
        pb.Put(4, Opt.Level & 15);
        pb.Put(1, ProgressiveSequence ? 1 : 0);
        pb.Put(2, s.ChromaFormat);
        pb.Put(2, s.Width >> 12);
        pb.Put(2, s.Height >> 12);
        pb.Put(12, v >> 18);
        pb.Put(1, 1);
        pb.Put(8, vbv >> 10 & 0xFF);
        pb.Put(1, LowDelay ? 1 : 0);
        pb.Put(2, _frameRateExt.Num - 1);
        pb.Put(5, _frameRateExt.Den - 1);
        var pan = FrameSideData(s.Cur, 0);
        if (pan.Length >= 12)
        {
            int w = BinaryPrimitives.ReadInt32LittleEndian(pan[4..]), h = BinaryPrimitives.ReadInt32LittleEndian(pan[8..]);
            if (w != 0 && h != 0) (width, height) = (w >> 4, h >> 4);
        }
        bool use = width != s.Width || height != s.Height || Par.ColorPrimaries != 2 || Par.ColorTransfer != 2 || Par.ColorSpace != 2 || _videoFormat != 5;
        if (_seqDispExt != 1 && (_seqDispExt != -1 || !use)) return;
        Header(ref pb, 0x1B5);
        pb.Put(4, 2);
        pb.Put(3, _videoFormat);
        pb.Put(1, 1);
        pb.Put(8, Par.ColorPrimaries);
        pb.Put(8, Par.ColorTransfer);
        pb.Put(8, Par.ColorSpace);
        pb.Put(14, width & 0x3FFF);
        pb.Put(1, 1);
        pb.Put(14, height & 0x3FFF);
        pb.Put(3, 0);
    }

    private void SliceHeader(MpvContext s)
    {
        ref var pb = ref s.Pb;
        if (_mpeg2 && s.Height > 2800)
        {
            Header(ref pb, 0x101 + (uint)(s.MbY & 127));
            pb.Put(3, s.MbY >> 7);
        }
        else Header(ref pb, 0x101 + (uint)s.MbY);
        pb.Put(5, s.QScale);
        pb.Put(1, 0);
    }

    protected override void EncodePictureHeader()
    {
        var s = Main;
        ref var pb = ref s.Pb;
        SequenceHeader(ref pb);
        Header(ref pb, 0x100);
        pb.Put(10, s.PictureNumber - _gopPicture & 0x3FF);
        pb.Put(3, (int)s.PictType);
        VbvDelayPos = pb.Bytes;
        pb.Put(16, 0xFFFF);
        bool p = s.PictType == PictureType.P, b = s.PictType == PictureType.B;
        if (p || b) pb.Put(4, _mpeg2 ? 7 : s.FCode);
        if (b) pb.Put(4, _mpeg2 ? 7 : s.BCode);
        pb.Put(1, 0);
        _framePredFrameDct = true;
        if (_mpeg2)
        {
            Header(ref pb, 0x1B5);
            pb.Put(4, 8);
            pb.Put(8, p || b ? s.FCode << 4 | s.FCode : 255);
            pb.Put(8, b ? s.BCode << 4 | s.BCode : 255);
            pb.Put(2, IntraDcPrecision);
            pb.Put(2, 3);
            pb.Put(1, !ProgressiveSequence && s.Cur.TopFieldFirst ? 1 : 0);
            _framePredFrameDct = ProgressiveSequence;
            pb.Put(1, _framePredFrameDct ? 1 : 0);
            pb.Put(1, 0);
            pb.Put(1, QScaleType ? 1 : 0);
            pb.Put(1, _intraVlc ? 1 : 0);
            pb.Put(1, AlternateScan ? 1 : 0);
            pb.Put(1, 0);
            pb.Put(1, s.ChromaFormat == 1 && ProgressiveSequence ? 1 : 0);
            pb.Put(1, ProgressiveSequence ? 1 : 0);
            pb.Put(1, 0);
        }
        if (_scanOffset)
        {
            Header(ref pb, 0x1B2);
            foreach (byte v in (ReadOnlySpan<byte>)[0x10, 0x0E, 0x00, 0x80, 0x81, 0x00, 0x80, 0x81, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff]) pb.Put(8, (uint)v);
        }
        UserData(ref pb);
        s.MbY = 0;
        SliceHeader(s);
    }

    private void UserData(ref PutBits pb)
    {
        var stereo = FrameSideData(Main.Cur, 2);
        if (stereo.Length >= 4)
        {
            int type = BinaryPrimitives.ReadInt32LittleEndian(stereo) switch { 1 => 3, 2 => 4, 0 => 8, 5 => 0x23, _ => 0 };
            if (type != 0)
            {
                Header(ref pb, 0x1B2);
                pb.Put(32, 0x4A503344);
                pb.Put(8, 3);
                pb.Put(8, 0x80 | type);
                pb.Put(16, 0x04FF);
            }
        }
        var cc = _a53 ? FrameSideData(Main.Cur, 1) : default;
        if (cc.IsEmpty) return;
        if (cc.Length > 31 * 3 || cc.Length % 3 != 0)
        {
            Log.Warn($"Closed Caption size ({cc.Length}) can not exceed 93 bytes and must be a multiple of 3");
            return;
        }
        Header(ref pb, 0x1B2);
        pb.Put(32, 0x47413934);
        pb.Put(8, 3);
        pb.Put(8, cc.Length / 3 & 31 | 0x40);
        pb.Put(8, 0xFF);
        foreach (byte v in cc) pb.Put(8, (uint)v);
        pb.Put(8, 0xFF);
    }

    public override bool IsGobStart(MpvContext s, bool start, int mbX, int mbY)
    {
        if (_mpeg2 && mbX == 0 && mbY != 0) start = true;
        return start && (_mpeg2 || mbY < 175) && s.MbSkipRun == 0;
    }

    public override void WriteResyncHeader(MpvContext s, int mbY)
    {
        SliceHeader(s);
        s.LastDc.AsSpan().Fill(128 << IntraDcPrecision);
        s.LastMv.AsSpan().Clear();
    }

    // ---------------------------------------------------------------- macroblocks

    private static void SkipRun(ref PutBits pb, int run)
    {
        for (; run >= 33; run -= 33) pb.Put(11, 8);
        pb.Put(Mpeg12Data.MbAddrIncr[2 * run + 1], Mpeg12Data.MbAddrIncr[2 * run]);
    }

    private void Modes(MpvContext s, int n, int bits, bool mv, bool field)
    {
        s.Pb.Put(n, bits);
        if (_framePredFrameDct) return;
        if (mv) s.Pb.Put(2, field ? 1 : 2);
        s.Pb.Put(1, s.InterlacedDct ? 1 : 0);
    }

    private static void Motion(MpvContext s, int val, int fCode)
    {
        if (val == 0)
        {
            s.Pb.Put(1, 1);
            return;
        }
        int size = fCode - 1, shift = 27 - size;
        val = val << shift >> shift;
        int sign = val < 0 ? 1 : 0;
        val = Math.Abs(val) - 1;
        int code = (val >> size) + 1;
        s.Pb.Put(Mpeg12Data.MbMotionVector[2 * code + 1], Mpeg12Data.MbMotionVector[2 * code]);
        s.Pb.Put(1 + size, sign << size | val & (1 << size) - 1);
    }

    private static void EncodeDc(ref PutBits pb, int diff, int component)
    {
        if ((uint)(diff + 255) < 511)
        {
            uint c = (component == 0 ? s_lumDc : s_chromDc)[diff + 255];
            pb.Put((int)(c & 0xFF), c >> 8);
            return;
        }
        int index = BitOperations.Log2((uint)(2 * Math.Abs(diff)) & 0xFFFF | 1);
        if (diff < 0) diff--;
        int code = component == 0 ? Mpeg12Data.DcLumCode[index] : Mpeg12Data.DcChromaCode[index], bits = component == 0 ? Mpeg12Data.DcLumBits[index] : Mpeg12Data.DcChromaBits[index];
        pb.Put(bits + index, (code << index) + (diff & (1 << index) - 1));
    }

    private void EncodeBlock(MpvContext s, int n)
    {
        var pb = s.Pb;
        ReadOnlySpan<short> block = s.Block(n)[..64];
        int last = s.BlockLastIndex[n], i = 0, dc = block[0];
        ReadOnlySpan<uint> codes = s_codes1.AsSpan(0, 4096);
        bool intra2 = false;
        if (s.MbIntra)
        {
            int c = n <= 3 ? 0 : (n & 1) + 1;
            EncodeDc(ref pb, dc - s.LastDc[c], c);
            s.LastDc[c] = dc;
            i = 1;
            if (_intraVlc)
            {
                codes = s_codes2.AsSpan(0, 4096);
                intra2 = true;
            }
        }
        else if (dc is 1 or -1)
        {
            pb.Put(2, dc < 0 ? 3 : 2);
            i = 1;
        }
        int prev = i - 1;
        ReadOnlySpan<byte> scan = IntraScan.Perm.AsSpan(0, 64);
        for (ulong left = last < 0 ? 0 : IntraScan.NonZero(block) & ~0UL >> 63 - last & ~0UL << i; left != 0; left &= left - 1)
        {
            i = BitOperations.TrailingZeroCount(left);
            int level = block[scan[i & 63] & 63];
            int run = i - prev - 1, sign = level >> 31, a = (level ^ sign) - sign;
            prev = i;
            uint c = a < 64 ? codes[(run * 64 + a) & 4095] : 0;
            if (c != 0) pb.Put((int)(c & 0xFF), c >> 8 | (uint)-sign);
            else
            {
                pb.Put(12, 0x40 | run);
                if (_mpeg2) pb.Put(12, level & 0xFFF);
                else if (a < 128) pb.Put(8, level & 0xFF);
                else pb.Put(16, level < 0 ? 0x8001 + level + 255 : level);
            }
        }
        var vlc = intra2 ? Mpeg12Data.Mpeg2Vlc : Mpeg12Data.Mpeg1Vlc;
        pb.Put(vlc[225], (uint)vlc[224]);
        s.Pb = pb;
    }

    public override void EncodeMacroblock(MpvContext s, int motionX, int motionY)
    {
        bool chroma420 = s.ChromaFormat == 1, first = s.MbX == s.ResyncMbX && s.MbY == s.ResyncMbY;
        int count = chroma420 ? 6 : 8, cbp = 0;
        if (!s.MbIntra) s.LastDc.AsSpan().Fill(128 << IntraDcPrecision);
        for (int i = 0; i < count; i++)
            if (s.BlockLastIndex[i] >= 0) cbp |= 1 << (count - 1 - i);
        int[] mv = s.Mv, last = s.LastMv;
        if (cbp == 0 && !first && s.MvType == MpvContext.Mv16x16 && (s.MbX != s.MbWidth - 1 || s.MbY != s.EndMbY - 1 && !_mpeg2)
            && (s.PictType == PictureType.P && (motionX | motionY) == 0
                || s.PictType == PictureType.B && s.MvDir == s.LastMvDir
                && (((s.MvDir & MpvContext.DirForward) != 0 ? mv[0] - last[0] | mv[1] - last[1] : 0)
                    | ((s.MvDir & MpvContext.DirBackward) != 0 ? mv[8] - last[4] | mv[9] - last[5] : 0)) == 0))
        {
            s.MbSkipRun++;
            s.QScale -= s.DQuant;
            s.MiscBits++;
            s.LastBits++;
            if (s.PictType == PictureType.P) last.AsSpan(0, 4).Clear();
            return;
        }
        SkipRun(ref s.Pb, first ? s.MbX : s.MbSkipRun);
        if (s.MbIntra) IntraMode(s, cbp);
        else
        {
            InterMode(s, cbp, motionX, motionY);
            if (cbp != 0)
            {
                int c = chroma420 ? cbp : cbp >> 2;
                s.Pb.Put(Mpeg12Data.MbPat[2 * c + 1], Mpeg12Data.MbPat[2 * c]);
                if (!chroma420) s.Pb.Put(2, cbp & 3);
            }
        }
        for (int i = 0; i < count; i++)
            if ((cbp & 1 << (count - 1 - i)) != 0) EncodeBlock(s, i);
        s.MbSkipRun = 0;
        if (s.MbIntra) s.ITexBits += s.BitsDiff();
        else s.PTexBits += s.BitsDiff();
    }

    private void IntraMode(MpvContext s, int cbp)
    {
        bool i = s.PictType == PictureType.I;
        if (s.DQuant != 0 && cbp != 0)
        {
            Modes(s, i ? 2 : 6, 1, false, false);
            s.Pb.Put(5, s.QScale);
        }
        else
        {
            Modes(s, i ? 1 : 5, i ? 1 : 3, false, false);
            s.QScale -= s.DQuant;
        }
        s.MiscBits += s.BitsDiff();
        s.ICount++;
        if (!i) s.LastMv.AsSpan().Clear();
    }

    private void InterMode(MpvContext s, int cbp, int motionX, int motionY)
    {
        bool field = s.MvType == MpvContext.MvField, quant = s.DQuant != 0;
        if (s.PictType == PictureType.P)
        {
            if (cbp != 0)
            {
                if (!field && (motionX | motionY) == 0)
                {
                    Modes(s, quant ? 5 : 2, 1, false, false);
                    if (quant) s.Pb.Put(5, s.QScale);
                    s.MiscBits += s.BitsDiff();
                    s.LastMv.AsSpan(0, 4).Clear();
                    return;
                }
                Modes(s, quant ? 5 : 1, quant ? 2 : 1, true, field);
                if (quant) s.Pb.Put(5, s.QScale);
            }
            else
            {
                s.Pb.Put(3, 1);
                if (!_framePredFrameDct) s.Pb.Put(2, field ? 1 : 2);
                s.QScale -= s.DQuant;
            }
        }
        else if (cbp != 0)
        {
            if (quant)
            {
                if (s.MvDir == MpvContext.DirForward) Modes(s, 6, 3, true, field);
                else Modes(s, 8 - s.MvDir, 2, true, field);
                s.Pb.Put(5, s.QScale);
            }
            else Modes(s, 5 - s.MvDir, 3, true, field);
        }
        else
        {
            s.Pb.Put(5 - s.MvDir, 2);
            if (!_framePredFrameDct) s.Pb.Put(2, field ? 1 : 2);
            s.QScale -= s.DQuant;
        }
        s.MiscBits += s.BitsDiff();
        int[] mv = s.Mv, last = s.LastMv;
        int dirs = s.PictType == PictureType.P ? 1 : s.MvDir;
        for (int d = 0; d < 2; d++)
        {
            if ((dirs & 1 << d) == 0) continue;
            int m = 8 * d, l = 4 * d, f = d == 0 ? s.FCode : s.BCode;
            if (!field)
            {
                int x = s.PictType == PictureType.P ? motionX : mv[m], y = s.PictType == PictureType.P ? motionY : mv[m + 1];
                Motion(s, x - last[l], f);
                Motion(s, y - last[l + 1], f);
                last[l] = last[l + 2] = x;
                last[l + 1] = last[l + 3] = y;
                continue;
            }
            for (int i = 0; i < 4; i += 2)
            {
                s.Pb.Put(1, (int)s.FieldSelect[2 * d + i / 2]);
                Motion(s, mv[m + i] - last[l + i], f);
                Motion(s, mv[m + i + 1] - (last[l + i + 1] >> 1), f);
                last[l + i] = mv[m + i];
                last[l + i + 1] = 2 * mv[m + i + 1];
            }
        }
        s.MvBits += s.BitsDiff();
    }
}
