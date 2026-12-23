// Port of libavcodec/mpeg4videoenc.c and ff_mpeg4_clean_buffers of libavcodec/mpeg4video.c (LGPL-2.1-or-later).
using System.Numerics;
using FFmpeg.Codec.Mpeg4;
using FFmpeg.Codec.MpegVideo;
using FFmpeg.Util;

namespace FFmpeg.Codec.MpegEncode;

/// <summary>MPEG-4 part 2.</summary>
internal sealed class Mpeg4Encoder : MpvEnc
{
    private const int EscLength = 7 + 2 + 1 + 6 + 1 + 12 + 1;

    private static readonly byte[] s_lumLen = new byte[512], s_chromLen = new byte[512];
    private static readonly ushort[] s_lumBits = DcTable(Mpeg4Tables.DcTabLum, s_lumLen), s_chromBits = DcTable(Mpeg4Tables.DcTabChrom, s_chromLen);
    private static readonly byte[] s_intraLen = new byte[64 * 64 * 4], s_interLen = new byte[64 * 64 * 4];
    private static readonly uint[] s_intraBits = RlTable(Mpeg4Tables.Mpeg4IntraVlc, Mpeg4Tables.Mpeg4IntraRun, Mpeg4Tables.Mpeg4IntraLevel, 67, s_intraLen);
    private static readonly uint[] s_interBits = RlTable(Mpeg4Tables.InterVlc, Mpeg4Tables.InterRun, Mpeg4Tables.InterLevel, 58, s_interLen);
    private static readonly byte[] s_fCodeTab = FCodes();

    private int _timeIncrementBits;
    private byte[] _hScan = [], _vScan = [];

    public Mpeg4Encoder(CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o)
    {
        DataPartitioning = Reader.Bool("data_partitioning");
        AlternateScan = Reader.Bool("alternate_scan");
        MpegQuant = Reader.Int("mpeg_quant", 0, 0, 1) != 0;
        CanDelay = CanSlice = true;
        if (Par.Width >= 1 << 13 || Par.Height >= 1 << 13) throw Invalid("dimensions too large for MPEG-4");
        FCodeTab = s_fCodeTab;
    }

    protected override MpvEnc NewInstance(CodecParameters par, Rational timeBase, CodecOptions options) => new Mpeg4Encoder(par, timeBase, options);

    // ---------------------------------------------------------------- tables

    /// <summary>init_uni_dc_tab.</summary>
    private static ushort[] DcTable(ReadOnlySpan<byte> t, byte[] len)
    {
        var bits = new ushort[512];
        for (int level = -256; level < 256; level++)
        {
            int size = 32 - BitOperations.LeadingZeroCount((uint)Math.Abs(level)), l = level < 0 ? -level ^ (1 << size) - 1 : level;
            int code = t[2 * size], n = t[2 * size + 1];
            if (size > 0)
            {
                code = code << size | l;
                n += size;
                if (size > 8)
                {
                    code = code << 1 | 1;
                    n++;
                }
            }
            bits[level + 256] = (ushort)code;
            len[level + 256] = (byte)n;
        }
        return bits;
    }

    private static int Idx(int last, int run, int level) => last * 8192 + run * 128 + level + 64;

    /// <summary>init_uni_mpeg4_rl_tab.</summary>
    private static uint[] RlTable(ReadOnlySpan<ushort> vlc, ReadOnlySpan<sbyte> runs, ReadOnlySpan<sbyte> levels, int lastStart, byte[] len)
    {
        var bits = new uint[64 * 64 * 4];
        len.AsSpan().Fill(30);
        for (int run = 0; run < 64; run++)
        {
            for (int level = -64; level < 64; level++)
            {
                uint code = 3u << 23 | 3u << 21 | (uint)run << 14 | 1u << 13 | 1 | (uint)(level & 0xFFF) << 1;
                if (level == 0) continue;
                bits[Idx(0, run, level)] = code;
                bits[Idx(1, run, level)] = code | 1 << 20;
            }
            len[Idx(0, run, 0)] = len[Idx(1, run, 0)] = 0;
        }
        Span<byte> maxRun = stackalloc byte[128];
        maxRun.Clear();
        int curRun = 0, maxLevel = 0;
        for (int i = 101; i >= 0; i--)
        {
            int run = runs[i], level = levels[i], last = i >= lastStart ? 1 : 0, n = vlc[2 * i + 1] + 1;
            uint code = (uint)vlc[2 * i] << 1;
            Set(last, run, level, code, n);
            ref byte mr = ref maxRun[last * 64 + level];
            if (mr == 0) mr = (byte)(run + 1);
            int run3 = run + mr, len3 = n + 9;
            if (run3 < 64 && len3 < len[Idx(last, run3, level)]) Set(last, run3, level, code | 14u << n, len3);
            if (run != curRun || i == 101) (maxLevel, curRun) = (level, run);
            Set(last, run, level + maxLevel, code | 3u << (n + 1), n + 8);
        }
        return bits;

        void Set(int last, int run, int level, uint code, int n)
        {
            bits[Idx(last, run, level)] = code;
            bits[Idx(last, run, -level)] = code | 1;
            len[Idx(last, run, level)] = len[Idx(last, run, -level)] = (byte)n;
        }
    }

    private static byte[] FCodes()
    {
        var t = new byte[2 * MpvContext.MaxMv + 1];
        for (int f = MpvContext.MaxFCode; f > 0; f--) t.AsSpan(MpvContext.MaxMv - (16 << f), 32 << f).Fill((byte)f);
        return t;
    }

    // ---------------------------------------------------------------- initialisation

    protected override void Setup()
    {
        Format = OutFormat.H263;
        var s = Main;
        s.H263Pred = 1;
        s.UnrestrictedMv = true;
        FlipFlopRounding = true;
        LowDelay = _maxBFrames == 0;
        (MinQCoeff, MaxQCoeff) = (-2048, 2047);
        IntraAcLength = s_intraLen[..8192];
        IntraAcLastLength = s_intraLen[8192..];
        InterAcLength = s_interLen[..8192];
        InterAcLastLength = s_interLen[8192..];
        LumaDcLength = s_lumLen;
        AcEscLength = EscLength;
        s.YDcScaleTable = Mpeg4Tables.YDcScale.ToArray();
        s.CDcScaleTable = Mpeg4Tables.CDcScale.ToArray();
    }

    protected override void InitCodec()
    {
        _hScan = new Scan(Mpeg4Tables.AltHorizontalScan, Perm).Perm;
        _vScan = new Scan(Mpeg4Tables.AltVerticalScan, Perm).Perm;
    }

    protected override void Finish()
    {
        if (TbDen > 65535) throw Invalid($"timebase {TbNum}/{TbDen} not supported by MPEG 4 standard, the maximum admitted value for the timebase denominator is 65535");
        _timeIncrementBits = TbDen <= 1 ? 1 : BitOperations.Log2((uint)TbDen - 1) + 1;
        if (!Has(Flag.GlobalHeader)) return;
        var pb = new PutBits(new byte[1024], 0, 1024);
        VisualObjectHeader(ref pb);
        VolHeader(ref pb);
        pb.Flush();
        Par.ExtraData = pb.Buf[..pb.Bytes];
    }

    protected override void CleanQScales()
    {
        CleanH263QScales();
        var s = Main;
        if (s.PictType != PictureType.B) return;
        var q = s.Cur.QScale;
        int odd = 0, w = s.MbWidth, n = s.MbNum;
        for (int i = 0; i < n; i++) odd += q[i % w + i / w * s.MbStride] & 1;
        odd = 2 * odd > n ? 1 : 0;
        for (int i = 0; i < n; i++)
        {
            ref sbyte v = ref q[i % w + i / w * s.MbStride];
            if ((v & 1) != odd) v++;
            if (v > 31) v = 31;
        }
        for (int i = 1; i < n; i++)
        {
            int xy = i % w + i / w * s.MbStride, prev = (i - 1) % w + (i - 1) / w * s.MbStride;
            if (q[xy] != q[prev] && (s.MbType[xy] & Cand.Direct) != 0) s.MbType[xy] |= Cand.Bidir;
        }
    }

    // ---------------------------------------------------------------- headers

    private static long FloorDiv(long a, long b) => (a >= 0 ? a : a - b + 1) / b;

    protected override void BeginPicture()
    {
        var s = Main;
        s.Time = s.Cur.Pts * TbNum;
        if (s.PictType == PictureType.B)
        {
            s.PbTime = (int)(s.PpTime - (s.LastNonBTime - s.Time));
            return;
        }
        s.PpTime = (int)(s.Time - s.LastNonBTime);
        s.LastNonBTime = s.Time;
        s.LastTimeBase = s.TimeBase;
        s.TimeBase = (int)FloorDiv(s.Time, TbDen);
    }

    /// <summary>ff_mpeg4_stuffing.</summary>
    private static void Stuffing(ref PutBits pb)
    {
        int n = 8 - (pb.Count & 7);
        pb.Put(n, (1 << (n - 1)) - 1);
    }

    private void VisualObjectHeader(ref PutBits pb)
    {
        int pl = Opt.Profile != -99 ? Opt.Profile << 4 : _maxBFrames != 0 || QuarterSample ? 0xF0 : 0;
        pl |= Opt.Level != -99 ? Opt.Level : 1;
        pb.Put(32, 0x1B0);
        pb.Put(8, pl & 0xFF);
        pb.Put(32, 0x1B5);
        pb.Put(1, 1);
        pb.Put(4, pl >> 4 == 15 ? 5 : 1);
        pb.Put(3, 1);
        pb.Put(4, 1);
        pb.Put(1, 0);
        Stuffing(ref pb);
    }

    private static void WriteMatrix(ref PutBits pb, ushort[]? m)
    {
        pb.Put(1, m != null ? 1 : 0);
        if (m != null)
            for (int i = 0; i < 64; i++) pb.Put(8, m[Mpeg12Data.ZigZag[i]] & 0xFF);
    }

    private void VolHeader(ref PutBits pb)
    {
        var s = Main;
        bool adv = _maxBFrames != 0 || QuarterSample;
        pb.Put(32, 0x100);
        pb.Put(32, 0x120);
        pb.Put(1, 0);
        pb.Put(8, adv ? 17 : 1);
        pb.Put(1, 1);
        pb.Put(4, adv ? 5 : 1);
        pb.Put(3, 1);
        int aspect = H263Enc.AspectToInfo(Par.SampleAspectRatio);
        pb.Put(4, aspect);
        if (aspect == 15)
        {
            Rational.Reduce(out var sar, Par.SampleAspectRatio.Num, Par.SampleAspectRatio.Den, 255);
            Par.SampleAspectRatio = sar;
            pb.Put(8, sar.Num);
            pb.Put(8, sar.Den);
        }
        pb.Put(1, 1);
        pb.Put(2, 1);
        pb.Put(1, LowDelay ? 1 : 0);
        pb.Put(1, 0);
        pb.Put(2, 0);
        pb.Put(1, 1);
        pb.Put(16, TbDen);
        pb.Put(3, 0b101);
        pb.Put(13, s.Width);
        pb.Put(1, 1);
        pb.Put(13, s.Height);
        pb.Put(1, 1);
        pb.Put(1, ProgressiveSequence ? 0 : 1);
        pb.Put(1, 1);
        pb.Put(adv ? 2 : 1, 0);
        pb.Put(1, 0);
        pb.Put(1, MpegQuant ? 1 : 0);
        if (MpegQuant)
        {
            WriteMatrix(ref pb, Opt.IntraMatrix);
            WriteMatrix(ref pb, Opt.InterMatrix);
        }
        if (adv) pb.Put(1, QuarterSample ? 1 : 0);
        pb.Put(1, 1);
        pb.Put(1, RtpMode ? 0 : 1);
        pb.Put(1, DataPartitioning ? 1 : 0);
        if (DataPartitioning) pb.Put(1, 0);
        if (adv) pb.Put(2, 0);
        pb.Put(1, 0);
        Stuffing(ref pb);
        if (BitExact) return;
        pb.Put(32, 0x1B2);
        foreach (byte b in "Lavc63.36.102"u8) pb.Put(8, (uint)b);
    }

    private void GopHeader(ref PutBits pb)
    {
        var s = Main;
        long time = s.Cur.Pts;
        if (Queued(1) is { } next) time = Math.Min(time, next.Pts);
        long seconds = MathUtil.RescaleRnd(time, TbNum, TbDen, Rounding.Down), minutes, hours;
        s.LastTimeBase = (int)seconds;
        minutes = FloorDiv(seconds, 60);
        seconds -= minutes * 60;
        hours = FloorDiv(minutes, 60);
        minutes -= hours * 60;
        hours -= FloorDiv(hours, 24) * 24;
        pb.Put(32, 0x1B3);
        pb.Put(5, (int)hours);
        pb.Put(6, (int)minutes);
        pb.Put(1, 1);
        pb.Put(6, (int)seconds);
        pb.Put(1, Has(Flag.ClosedGop) ? 1 : 0);
        pb.Put(1, 0);
        Stuffing(ref pb);
    }

    protected override void EncodePictureHeader()
    {
        var s = Main;
        ref var pb = ref s.Pb;
        if (s.PictType == PictureType.I)
        {
            if (!Has(Flag.GlobalHeader))
            {
                if (Opt.Strict < 2) VisualObjectHeader(ref pb);
                if (Opt.Strict < 2 || s.PictureNumber == 0) VolHeader(ref pb);
            }
            GopHeader(ref pb);
        }
        s.PartitionedFrame = DataPartitioning && s.PictType != PictureType.B;
        pb.Put(32, 0x1B6);
        pb.Put(2, (int)s.PictType - 1);
        long div = FloorDiv(s.Time, TbDen), mod = s.Time - div * TbDen;
        ulong incr = (ulong)(div - s.LastTimeBase);
        if (incr > 3600 * 24) throw Invalid($"time_incr {incr} too large");
        s.EnsureSpace((int)incr / 8 + 200);
        while (incr-- > 0) pb.Put(1, 1);
        pb.Put(1, 0);
        pb.Put(1, 1);
        pb.Put(_timeIncrementBits, (int)mod);
        pb.Put(2, 3);
        if (s.PictType == PictureType.P) pb.Put(1, s.NoRounding ? 1 : 0);
        pb.Put(3, 0);
        if (!ProgressiveSequence)
        {
            pb.Put(1, s.Cur.TopFieldFirst ? 1 : 0);
            pb.Put(1, AlternateScan ? 1 : 0);
        }
        pb.Put(5, s.QScale);
        if (s.PictType != PictureType.I) pb.Put(3, s.FCode);
        if (s.PictType == PictureType.B) pb.Put(3, s.BCode);
    }

    public override void InitPartitions(MpvContext s)
    {
        s.Pb2 = Restart(s.Pb2);
        s.TexPb = Restart(s.TexPb);

        static PutBits Restart(PutBits p)
        {
            byte[] b = p.Buf ?? new byte[4 * MpvContext.MaxMbBytes];
            return new(b, 0, b.Length);
        }
    }

    public override void EndSlice(MpvContext s, int lastMbY)
    {
        if (s.PartitionedFrame) MergePartitions(s);
        Stuffing(ref s.Pb);
    }

    /// <summary>ff_mpeg4_merge_partitions.</summary>
    private static void MergePartitions(MpvContext s)
    {
        int len2 = s.Pb2.Count, tex = s.TexPb.Count, bits = s.Pb.Count;
        if (s.PictType == PictureType.I)
        {
            s.Pb.Put(19, 0x6B001);
            s.MiscBits += 19 + len2 + bits - s.LastBits;
            s.ITexBits += tex;
        }
        else
        {
            s.Pb.Put(17, 0x1F001);
            s.MiscBits += 17 + len2;
            s.MvBits += bits - s.LastBits;
            s.PTexBits += tex;
        }
        s.Pb2.Flush();
        s.TexPb.Flush();
        s.EnsureSpace((len2 + tex) / 8 + MpvContext.MaxMbBytes);
        s.Pb.Copy(s.Pb2.Buf, s.Pb2.Start, len2);
        s.Pb.Copy(s.TexPb.Buf, s.TexPb.Start, tex);
        s.LastBits = s.Pb.Count;
    }

    public override void WriteResyncHeader(MpvContext s, int mbY)
    {
        int prefix = s.PictType switch { PictureType.I => 16, PictureType.P => s.FCode + 15, _ => Math.Max(Math.Max(s.FCode, s.BCode), 2) + 15 };
        s.Pb.Put(prefix, 0);
        s.Pb.Put(1, 1);
        s.Pb.Put(s.MbNum <= 1 ? 1 : BitOperations.Log2((uint)s.MbNum - 1) + 1, s.MbX + s.MbY * s.MbWidth);
        s.Pb.Put(5, s.QScale);
        s.Pb.Put(1, 0);
        // ff_mpeg4_clean_buffers
        int l = s.B8Stride, c = s.MbStride, u = s.BIdx + 2 * s.MbHeight * l + s.MbY * c + s.MbX - 1;
        s.AcVal.AsSpan((s.BIdx + (2 * s.MbY - 1) * l + s.MbX * 2 - 1) * 16, (2 * l + 1) * 16).Clear();
        s.AcVal.AsSpan(u * 16, (c + 1) * 16).Clear();
        s.AcVal.AsSpan((u + c * (s.MbHeight + 1)) * 16, (c + 1) * 16).Clear();
        s.LastMv[0] = s.LastMv[1] = s.LastMv[4] = s.LastMv[5] = 0;
        s.ResetDc();
    }

    // ---------------------------------------------------------------- blocks

    /// <summary>mpeg4_encode_ac_coeffs.</summary>
    private static void EncodeAc(ref PutBits output, ReadOnlySpan<short> block, int last, int i, byte[] scan, uint[] bits, byte[] len)
    {
        var pb = output;
        int prev = i - 1;
        ReadOnlySpan<byte> sc = scan.AsSpan(0, 64), lt = len.AsSpan(0, 16384);
        ReadOnlySpan<uint> bt = bits.AsSpan(0, 16384);
        block = block[..64];
        for (; i <= last; i++)
        {
            int level = block[sc[i & 63] & 63];
            if (level == 0 && i != last) continue;
            int k = (i == last ? 8192 : 0) + (i - prev - 1) * 128;
            prev = i;
            if ((uint)(level + 64) < 128)
            {
                k = k + level + 64 & 16383;
                pb.Put(lt[k], bt[k]);
            }
            else pb.Put(EscLength, 3u << 23 | 3u << 21 | (uint)k << 7 | 1u << 13 | (uint)(level & 0xFFF) << 1 | 1);
        }
        output = pb;
    }

    private void EncodeInter(MpvContext s, ref PutBits pb)
    {
        for (int n = 0; n < 6; n++)
            if (s.BlockLastIndex[n] >= 0) EncodeAc(ref pb, s.Block(n), s.BlockLastIndex[n], 0, IntraScan.Perm, s_interBits, s_interLen);
    }

    private int BlockRate(ReadOnlySpan<short> block, int last, byte[] scan)
    {
        int prev = 0, rate = 0;
        for (int j = 1; j <= last; j++)
        {
            int level = block[scan[j]];
            if (level == 0) continue;
            level += 64;
            if ((level & ~127) == 0) rate += (j < last ? IntraAcLength : IntraAcLastLength)[(j - prev - 1) * 128 + level];
            else rate += AcEscLength;
            prev = j;
        }
        return rate;
    }

    private static int PredDc(MpvContext s, int n, out int dir)
    {
        int o = s.BlockIndex[n], wrap = n < 4 ? s.B8Stride : s.MbStride, a = s.DcVal[o - 1], b = s.DcVal[o - 1 - wrap], c = s.DcVal[o - wrap];
        if (Math.Abs(a - b) < Math.Abs(b - c))
        {
            dir = 1;
            return c;
        }
        dir = 0;
        return a;
    }

    private static int RoundedDiv(int a, int b) => (a >= 0 ? a + (b >> 1) : a - (b >> 1)) / b;

    private bool DecideAcPred(MpvContext s, ReadOnlySpan<int> dir, byte[][] st, Span<int> zigzagLast)
    {
        int score = 0;
        var qt = s.Cur.QScale;
        s.BlockLastIndex.AsSpan(0, 6).CopyTo(zigzagLast);
        for (int n = 0; n < 6; n++)
        {
            var block = s.Block(n);
            score -= BlockRate(block, s.BlockLastIndex[n], IntraScan.Perm);
            int o = s.BlockIndex[n] * 16, wrap = n < 4 ? s.B8Stride : s.MbStride;
            var cur = s.AcVal.AsSpan(o, 16);
            if (dir[n] != 0)
            {
                var p = s.AcVal.AsSpan(o - wrap * 16, 16);
                bool same = s.FirstSliceLine || n is 2 or 3;
                int q = same ? 0 : qt[s.MbX + s.MbY * s.MbStride - s.MbStride];
                same |= s.QScale == q;
                for (int i = 1; i < 8; i++)
                {
                    int k = Perm[i], level = block[k];
                    block[k] = (short)(level - (same ? p[i + 8] : RoundedDiv(p[i + 8] * q, s.QScale)));
                    cur[i] = block[Perm[i << 3]];
                    cur[i + 8] = (short)level;
                }
                st[n] = _hScan;
            }
            else
            {
                var p = s.AcVal.AsSpan(o - 16, 16);
                bool same = s.MbX == 0 || n is 1 or 3;
                int q = same ? 0 : qt[s.MbX - 1 + s.MbY * s.MbStride];
                same |= s.QScale == q;
                for (int i = 1; i < 8; i++)
                {
                    int k = Perm[i << 3], level = block[k];
                    block[k] = (short)(level - (same ? p[i] : RoundedDiv(p[i] * q, s.QScale)));
                    cur[i] = (short)level;
                    cur[i + 8] = block[Perm[i]];
                }
                st[n] = _vScan;
            }
            int last = 63;
            while (last > 0 && block[st[n][last]] == 0) last--;
            s.BlockLastIndex[n] = last;
            score += BlockRate(block, last, st[n]);
        }
        if (score < 0) return true;
        RestoreAc(s, dir, st, zigzagLast);
        return false;
    }

    private void RestoreAc(MpvContext s, ReadOnlySpan<int> dir, byte[][] st, ReadOnlySpan<int> zigzagLast)
    {
        zigzagLast.CopyTo(s.BlockLastIndex);
        for (int n = 0; n < 6; n++)
        {
            var ac = s.AcVal.AsSpan(s.BlockIndex[n] * 16, 16);
            var block = s.Block(n);
            st[n] = IntraScan.Perm;
            for (int i = 1; i < 8; i++)
                if (dir[n] != 0) block[Perm[i]] = ac[i + 8];
                else block[Perm[i << 3]] = ac[i];
        }
    }

    private int DirectCbp(MpvContext s, int motionX, int motionY, int type)
    {
        int cbp = 0;
        if ((MpvFlags & MpvFlag.CbpRd) == 0)
        {
            for (int i = 0; i < 6; i++)
                if (s.BlockLastIndex[i] >= 0) cbp |= 32 >> i;
            return cbp;
        }
        int score = 0, lambda = (int)(s.Lambda2 >> 1);
        for (int i = 0; i < 6; i++)
            if (s.CodedScore[i] < 0)
            {
                score += s.CodedScore[i];
                cbp |= 32 >> i;
            }
        if (cbp != 0)
        {
            int zero = -6;
            if ((motionX | motionY | s.DQuant | type) == 0) zero -= 4;
            if (zero * lambda <= score) cbp = 0;
        }
        for (int i = 0; i < 6; i++)
            if (s.BlockLastIndex[i] >= 0 && (cbp >> (5 - i) & 1) == 0)
            {
                s.BlockLastIndex[i] = -1;
                s.Block(i).Clear();
            }
        return cbp;
    }

    // ---------------------------------------------------------------- macroblocks

    private static ReadOnlySpan<byte> DQuantCode => [1, 0, 1, 2, 3];

    private static void Mv(MpvContext s, int x, int y, int fCode)
    {
        H263Enc.EncodeMotion(ref s.Pb, x, fCode);
        H263Enc.EncodeMotion(ref s.Pb, y, fCode);
    }

    private static void Skip(MpvContext s, bool stats)
    {
        s.Pb.Put(1, 1);
        if (!stats) return;
        s.MiscBits++;
        s.LastBits++;
    }

    public override void EncodeMacroblock(MpvContext s, int motionX, int motionY)
    {
        bool stats = Has(Flag.Pass1) && !DataPartitioning;
        if (s.MbIntra) EncodeIntra(s, stats);
        else if (s.PictType == PictureType.B) EncodeB(s, motionX, motionY, stats);
        else EncodeP(s, motionX, motionY, stats);
    }

    private void EncodeB(MpvContext s, int motionX, int motionY, bool stats)
    {
        int type = s.MvDir switch { 1 => 3, 2 => 2, 3 => 1, _ => 0 };
        int[] mv = s.Mv, last = s.LastMv;
        if (s.MbX == 0) last.AsSpan().Clear();
        if (s.Next!.MbSkip[s.Xy()] != 0)
        {
            mv[0] = mv[1] = mv[8] = mv[9] = 0;
            s.MvDir = MpvContext.DirForward;
            s.QScale -= s.DQuant;
            s.BlockLastIndex.AsSpan(0, 6).Fill(-1);
            return;
        }
        int cbp = DirectCbp(s, motionX, motionY, type);
        if ((cbp | motionX | motionY | type) == 0)
        {
            Skip(s, stats);
            return;
        }
        s.Pb.Put(1, 0);
        s.Pb.Put(1, cbp != 0 ? 0 : 1);
        s.Pb.Put(type + 1, 1);
        if (cbp != 0) s.Pb.Put(6, cbp);
        if (cbp != 0 && type != 0)
        {
            if (s.DQuant != 0) s.Pb.Put(2, (s.DQuant >> 2) + 3);
            else s.Pb.Put(1, 0);
        }
        else s.QScale -= s.DQuant;
        if (!ProgressiveSequence)
        {
            if (cbp != 0) s.Pb.Put(1, s.InterlacedDct ? 1 : 0);
            if (type != 0) s.Pb.Put(1, s.MvType == MpvContext.MvField ? 1 : 0);
        }
        if (stats) s.MiscBits += s.BitsDiff();
        if (type == 0) Mv(s, motionX, motionY, 1);
        else if (s.MvType != MpvContext.MvField)
        {
            for (int d = 0; d < 2; d++)
            {
                if ((s.MvDir & (1 << d)) == 0) continue;
                int m = 8 * d, l = 4 * d;
                Mv(s, mv[m] - last[l], mv[m + 1] - last[l + 1], d == 0 ? s.FCode : s.BCode);
                last[l] = last[l + 2] = mv[m];
                last[l + 1] = last[l + 3] = mv[m + 1];
            }
        }
        else
        {
            for (int d = 0; d < 2; d++)
                if ((s.MvDir & (1 << d)) != 0) s.Pb.Put(2, s.FieldSelect[2 * d] << 1 | s.FieldSelect[2 * d + 1]);
            for (int d = 0; d < 2; d++)
            {
                if ((s.MvDir & (1 << d)) == 0) continue;
                for (int i = 0; i < 2; i++)
                {
                    int m = 8 * d + 2 * i, l = 4 * d + 2 * i;
                    Mv(s, mv[m] - last[l], mv[m + 1] - last[l + 1] / 2, d == 0 ? s.FCode : s.BCode);
                    last[l] = mv[m];
                    last[l + 1] = mv[m + 1] * 2;
                }
            }
        }
        if (stats) s.MvBits += s.BitsDiff();
        EncodeInter(s, ref s.Pb);
        if (stats) s.PTexBits += s.BitsDiff();
    }

    /// <summary>A macroblock may only be skipped if the following B-frames can skip it, too.</summary>
    private bool CanSkip(MpvContext s)
    {
        int x = s.MbX * 16, y = s.MbY * 16, line = s.Line, o = x + y * line;
        byte[] p = s.New.B;
        for (int i = 0; i < _maxBFrames; i++)
        {
            if (Queued(i + 1) is not { Type: PictureType.B } pic) break;
            int diff;
            if (x + 16 > s.Width || y + 16 > s.Height)
            {
                int w = Math.Min(16, s.Width - x), h = Math.Min(16, s.Height - y);
                diff = 0;
                for (int j = 0; j < h; j++)
                    for (int k = 0; k < w; k++) diff += Math.Abs(p[s.New.O0 + o + j * line + k] - pic.B[pic.O0 + o + j * line + k]);
                diff = diff * 256 / (w * h);
            }
            else diff = MeCmp.Sad16(p, s.New.O0 + o, pic.B, pic.O0 + o, line, 16);
            if (diff > s.QScale * 70) return false;
        }
        return true;
    }

    private void EncodeP(MpvContext s, int motionX, int motionY, bool stats)
    {
        int cbp = s.InterCbp(motionX, motionY);
        if ((cbp | motionX | motionY | s.DQuant | s.MvType) == 0)
        {
            s.MbSkipped = CanSkip(s);
            if (s.MbSkipped)
            {
                Skip(s, stats);
                return;
            }
        }
        ref var pb2 = ref DataPartitioning ? ref s.Pb2 : ref s.Pb;
        int cbpc = cbp & 3, cbpy = cbp >> 2 ^ 15;
        s.Pb.Put(1, 0);
        bool four = s.MvType == MpvContext.Mv8x8, field = s.MvType == MpvContext.MvField;
        if (four) cbpc += 16;
        else if (s.DQuant != 0) cbpc += 8;
        s.Pb.Put(Mpeg4Tables.InterMcbpcBits[cbpc], Mpeg4Tables.InterMcbpcCode[cbpc]);
        pb2.Put(Mpeg4Tables.CbpyTab[2 * cbpy + 1], Mpeg4Tables.CbpyTab[2 * cbpy]);
        if (!four && s.DQuant != 0) pb2.Put(2, DQuantCode[s.DQuant + 2]);
        if (!ProgressiveSequence)
        {
            if (cbp != 0) pb2.Put(1, s.InterlacedDct ? 1 : 0);
            if (!four) pb2.Put(1, field ? 1 : 0);
        }
        if (stats) s.MiscBits += s.BitsDiff();
        if (four)
        {
            for (int i = 0; i < 4; i++)
            {
                s.PredMotion(i, 0, out int px, out int py);
                var v = s.Cur.MotionVal[s.BlockIndex[i]];
                Mv(s, v.X - px, v.Y - py, s.FCode);
            }
        }
        else
        {
            s.PredMotion(0, 0, out int px, out int py);
            if (!field) Mv(s, motionX - px, motionY - py, s.FCode);
            else
            {
                py /= 2;
                s.Pb.Put(2, s.FieldSelect[0] << 1 | s.FieldSelect[1]);
                Mv(s, s.Mv[0] - px, s.Mv[1] - py, s.FCode);
                Mv(s, s.Mv[2] - px, s.Mv[3] - py, s.FCode);
            }
        }
        if (stats) s.MvBits += s.BitsDiff();
        EncodeInter(s, ref DataPartitioning ? ref s.TexPb : ref s.Pb);
        if (stats) s.PTexBits += s.BitsDiff();
    }

    protected override object NewCodecState() => new byte[6][];

    private void EncodeIntra(MpvContext s, bool stats)
    {
        ref var pb2 = ref DataPartitioning ? ref s.Pb2 : ref s.Pb;
        ref var tex = ref DataPartitioning ? ref s.TexPb : ref s.Pb;
        ref var dcPb = ref DataPartitioning && s.PictType != PictureType.I ? ref s.Pb2 : ref s.Pb;
        Span<int> diff = stackalloc int[6], dir = stackalloc int[6], zigzagLast = stackalloc int[6];
        var scans = (byte[][])s.CodecState!;
        for (int i = 0; i < 6; i++)
        {
            int scale = i < 4 ? s.YDcScale : s.CDcScale, pred = (PredDc(s, i, out dir[i]) + (scale >> 1)) / scale, dc = s.Block(i)[0];
            diff[i] = dc - pred;
            s.DcVal[s.BlockIndex[i]] = (short)Math.Clamp(dc * scale, 0, 2047);
        }
        if (Has(Flag.AcPred)) s.AcPred = DecideAcPred(s, dir, scans, zigzagLast);
        else scans.AsSpan().Fill(IntraScan.Perm);
        int cbp = 0;
        for (int i = 0; i < 6; i++)
            if (s.BlockLastIndex[i] >= 1) cbp |= 32 >> i;
        int cbpc = cbp & 3, cbpy = cbp >> 2;
        if (s.PictType == PictureType.I)
        {
            if (s.DQuant != 0) cbpc += 4;
            s.Pb.Put(Mpeg4Tables.IntraMcbpcBits[cbpc], Mpeg4Tables.IntraMcbpcCode[cbpc]);
        }
        else
        {
            if (s.DQuant != 0) cbpc += 8;
            s.Pb.Put(1, 0);
            s.Pb.Put(Mpeg4Tables.InterMcbpcBits[cbpc + 4], Mpeg4Tables.InterMcbpcCode[cbpc + 4]);
        }
        pb2.Put(1, s.AcPred ? 1 : 0);
        pb2.Put(Mpeg4Tables.CbpyTab[2 * cbpy + 1], Mpeg4Tables.CbpyTab[2 * cbpy]);
        if (s.DQuant != 0) dcPb.Put(2, DQuantCode[s.DQuant + 2]);
        if (!ProgressiveSequence) dcPb.Put(1, s.InterlacedDct ? 1 : 0);
        if (stats) s.MiscBits += s.BitsDiff();
        for (int n = 0; n < 6; n++)
        {
            int k = diff[n] + 256;
            if (n < 4) dcPb.Put(s_lumLen[k], (uint)s_lumBits[k]);
            else dcPb.Put(s_chromLen[k], (uint)s_chromBits[k]);
            if (s.BlockLastIndex[n] > 0) EncodeAc(ref tex, s.Block(n), s.BlockLastIndex[n], 1, scans[n], s_intraBits, s_intraLen);
        }
        if (stats) s.ITexBits += s.BitsDiff();
        s.ICount++;
        if (s.AcPred) RestoreAc(s, dir, scans, zigzagLast);
    }
}
