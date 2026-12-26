// Port of libavcodec/msmpeg4dec.c, msmpeg4.c and msmpeg4_vc1_data.c (LGPL-2.1-or-later).
using System.Numerics;
using SharpFF.Util;

namespace SharpFF.Codec.Mpeg4;

/// <summary>The Microsoft variants of MPEG-4: versions 1 to 3 and WMV1; WMV2 derives from it.</summary>
internal class MsMpeg4Decoder : MpvDecoder
{
    private const int DcMax = 119, MbacBitrate = 50 * 1024, IiBitrate = 128 * 1024;

    private static readonly RlTable[] s_rl =
    [
        new(Mpeg4Tables.Ms0Vlc, Mpeg4Tables.Ms0Run, Mpeg4Tables.Ms0Level, 85),
        new(Mpeg4Tables.Ms2Vlc, Mpeg4Tables.Ms2Run, Mpeg4Tables.Ms2Level, 119),
        RlTable.Mpeg4Intra,
        new(Mpeg4Tables.Ms1Vlc, Mpeg4Tables.Ms1Run, Mpeg4Tables.Ms1Level, 81),
        new(Mpeg4Tables.Ms4Vlc, Mpeg4Tables.Ms4Run, Mpeg4Tables.Ms4Level, 99),
        RlTable.H263Inter,
    ];
    private static readonly Vlc s_v2MbType = H263Vlc.Pairs(7, Mpeg4Tables.V2MbType), s_v2IntraCbpc = H263Vlc.Pairs(3, Mpeg4Tables.V2IntraCbpc),
        s_interIntra = H263Vlc.Pairs(3, Mpeg4Tables.InterIntra), s_mbNonIntra = Pairs(Mpeg4Tables.MbNonIntra), s_v2DcLum = V2Dc(Mpeg4Tables.DcTabLum), s_v2DcChroma = V2Dc(Mpeg4Tables.DcTabChrom);
    private static readonly Vlc[] s_mv = [MvTable(Mpeg4Tables.MsMv0Lens, Mpeg4Tables.MsMv0), MvTable(Mpeg4Tables.MsMv1Lens, Mpeg4Tables.MsMv1)];
    private static readonly Vlc[] s_dc = [Pairs(Mpeg4Tables.MsDc[..240]), Pairs(Mpeg4Tables.MsDc[240..480]), Pairs(Mpeg4Tables.MsDc[480..720]), Pairs(Mpeg4Tables.MsDc[720..960])];
    protected static readonly Vlc s_mbI = PairsShort(Mpeg4Tables.MsMbI);
    private static readonly int[] s_inverse = [.. Enumerable.Range(0, 257).Select(static i => i < 4 ? 0 : (int)((0x1_0000_0000L + i - 1) / i))];

    private readonly int _version;
    protected int _sliceHeight, _rlIndex, _rlChromaIndex, _dcIndex, _mvIndex, _bitRate, _esc3Level, _esc3Run;
    protected bool _perMbRl;
    private int _aicDir;
    private bool _skipCode, _flipFlop, _interIntra;
    private readonly int[] _lastDc = new int[3];

    protected override int MsVersion => _version;
    protected override int SliceHeight => _sliceHeight;

    public MsMpeg4Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        _version = par.CodecId switch { CodecId.Msmpeg4v1 => 1, CodecId.Msmpeg4v2 => 2, CodecId.Msmpeg4v3 => 3, CodecId.Wmv2 => 5, _ => 4 };
        if (Width <= 0 || Height <= 0) throw SharpFFException.InvalidData($"invalid picture size {Width}x{Height}");
        H263Pred = true;
        UnquantInter = 0; // inter blocks are unquantised while they are parsed
        if (_version == 3) (YDcScaleTable, CDcScaleTable) = WorkaroundBugs != 0
            ? (Mpeg4Tables.OldFfYDcScale.ToArray(), Mpeg4Tables.Wmv1CDcScale.ToArray())
            : (Mpeg4Tables.YDcScale.ToArray(), Mpeg4Tables.CDcScale.ToArray());
        else if (_version >= 4)
        {
            (YDcScaleTable, CDcScaleTable) = (Mpeg4Tables.Wmv1YDcScale.ToArray(), Mpeg4Tables.Wmv1CDcScale.ToArray());
            InitScan(IntraScan, IntraRasterEnd, Mpeg4Tables.Wmv1Scan.Slice(64, 64));
            InitScan(InterScan, InterRasterEnd, Mpeg4Tables.Wmv1Scan[..64]);
            Permute(IntraHScan, Mpeg4Tables.Wmv1Scan.Slice(128, 64));
            Permute(IntraVScan, Mpeg4Tables.Wmv1Scan.Slice(192, 64));
        }
        InitContext();
        _sliceHeight = MbHeight; // to avoid 1/0 if the first frame is not a keyframe
    }

    // ---------------------------------------------------------------- tables

    protected static Vlc Pairs(ReadOnlySpan<uint> t)
    {
        int n = t.Length / 2;
        var len = new byte[n];
        var code = new uint[n];
        for (int i = 0; i < n; i++) (code[i], len[i]) = (t[2 * i], (byte)t[2 * i + 1]);
        return Vlc.Create(9, len, code);
    }

    private static Vlc PairsShort(ReadOnlySpan<ushort> t)
    {
        var u = new uint[t.Length];
        for (int i = 0; i < u.Length; i++) u[i] = t[i];
        return Pairs(u);
    }

    private static Vlc MvTable(ReadOnlySpan<byte> lens, ReadOnlySpan<ushort> syms)
    {
        var s = new int[syms.Length];
        var l = new sbyte[syms.Length];
        for (int i = 0; i < s.Length; i++) (s[i], l[i]) = (syms[i], (sbyte)lens[i]);
        return Vlc.FromLengths(9, l, s);
    }

    /// <summary>init_h263_dc_for_msmpeg4: the H.263 DC sizes with inverted codes, the difference included.</summary>
    private static Vlc V2Dc(ReadOnlySpan<byte> sizes)
    {
        var len = new byte[512];
        var code = new uint[512];
        for (int level = -256; level < 256; level++)
        {
            int v = Math.Abs(level), size = v == 0 ? 0 : BitOperations.Log2((uint)v) + 1, l = level < 0 ? v ^ (1 << size) - 1 : level;
            int uni = sizes[2 * size], n = sizes[2 * size + 1];
            uni ^= (1 << n) - 1;
            if (size > 0)
            {
                uni = uni << size | l;
                n += size;
                if (size > 8)
                {
                    uni = uni << 1 | 1;
                    n++;
                }
            }
            (code[level + 256], len[level + 256]) = ((uint)uni, (byte)n);
        }
        return Vlc.Create(9, len, code);
    }

    // ---------------------------------------------------------------- headers

    protected static int Decode012(ref BitReader gb) => gb.ReadBit() ? (int)gb.Read(1) + 1 : 0;

    protected override int DecodeHeader(ref BitReader gb)
    {
        // at least one bit per macroblock is needed in a valid frame
        if (gb.BitsLeft * 8L < (long)((Width + 15) / 16) * ((Height + 15) / 16)) return -1;
        if (_version == 1)
        {
            if (gb.Read(32) != 0x100) return -1;
            gb.Skip(5); // frame number
        }
        uint type = gb.Read(2);
        if (type > 1) return -1;
        PictType = type == 0 ? PictureType.I : PictureType.P;
        ChromaQScale = QScale = (int)gb.Read(5);
        if (QScale == 0) return -1;
        if (type == 0)
        {
            int code = (int)gb.Read(5);
            if (_version == 1)
            {
                if (code == 0 || code > MbHeight) return -1;
                _sliceHeight = code;
            }
            else
            {
                if (code < 0x17) return -1;
                _sliceHeight = MbHeight / (code - 0x16);
            }
            switch (_version)
            {
                case 3:
                    _rlChromaIndex = Decode012(ref gb);
                    _rlIndex = Decode012(ref gb);
                    _dcIndex = (int)gb.Read(1);
                    break;
                case 4:
                    DecodeExtHeader(ref gb, (2 + 5 + 5 + 17 + 7) / 8);
                    _perMbRl = _bitRate > MbacBitrate && gb.ReadBit();
                    if (!_perMbRl)
                    {
                        _rlChromaIndex = Decode012(ref gb);
                        _rlIndex = Decode012(ref gb);
                    }
                    _dcIndex = (int)gb.Read(1);
                    _interIntra = false;
                    break;
                default:
                    _rlChromaIndex = _rlIndex = 2;
                    _dcIndex = 0;
                    break;
            }
            NoRounding = true;
        }
        else
        {
            _skipCode = _version == 1 || gb.ReadBit();
            switch (_version)
            {
                case 3:
                    _rlIndex = _rlChromaIndex = Decode012(ref gb);
                    _dcIndex = (int)gb.Read(1);
                    _mvIndex = (int)gb.Read(1);
                    break;
                case 4:
                    _perMbRl = _bitRate > MbacBitrate && gb.ReadBit();
                    if (!_perMbRl) _rlIndex = _rlChromaIndex = Decode012(ref gb);
                    _dcIndex = (int)gb.Read(1);
                    _mvIndex = (int)gb.Read(1);
                    _interIntra = Width * Height < 320 * 240 && _bitRate <= IiBitrate;
                    break;
                default:
                    _rlIndex = _rlChromaIndex = 2;
                    _dcIndex = _mvIndex = 0;
                    break;
            }
            NoRounding = _flipFlop && !NoRounding;
        }
        _esc3Level = _esc3Run = 0;
        return 0;
    }

    protected override int DecodeExtHeader(ref BitReader gb, int size)
    {
        int left = size * 8 - gb.Position, length = _version >= 3 ? 17 : 16;
        if (left >= length && left < length + 8)
        {
            gb.Skip(5); // fps
            _bitRate = (int)gb.Read(11) * 1024;
            _flipFlop = _version >= 3 && gb.ReadBit();
        }
        else if (left < length + 8) _flipFlop = false;
        return 0;
    }

    protected override int Resync(ref BitReader gb) => -1;

    protected override void StartSliceRow()
    {
        if (_version == 1) _lastDc.AsSpan().Fill(128);
    }

    // ---------------------------------------------------------------- macroblocks

    protected override int DecodeMb(ref BitReader gb)
    {
        int xy = MbX + MbY * MbStride, cbp, code;
        int[] type = CurPic!.MbType;
        bool v34 = _version >= 3, inter = PictType == PictureType.P;
        if (v34 && gb.BitsLeft <= 0) return SliceError;
        if (inter)
        {
            if (_skipCode && gb.ReadBit())
            {
                MbIntraFlag = false;
                BlockLastIndex.AsSpan().Fill(-1);
                (MvDir, MvType) = (DirForward, Mv16x16);
                Mv[0] = Mv[1] = 0;
                MbSkipped = true;
                type[xy] = MbSkip | MbForward | Mb16x16;
                return 0;
            }
            code = gb.ReadVlc(v34 ? s_mbNonIntra : _version == 2 ? s_v2MbType : H263Vlc.InterMcbpc);
            if (v34)
            {
                MbIntraFlag = (code & 0x40) == 0;
                cbp = code & 0x3f;
            }
            else
            {
                if (code is < 0 or > 7) return SliceError;
                MbIntraFlag = code >> 2 != 0;
                cbp = code & 3;
            }
        }
        else
        {
            MbIntraFlag = true;
            code = gb.ReadVlc(v34 ? s_mbI : _version == 2 ? s_v2IntraCbpc : H263Vlc.IntraMcbpc);
            cbp = code;
            if (v34) cbp = PredictCbp(code);
            else if (cbp is < 0 or > 3) return SliceError;
        }

        if (!MbIntraFlag)
        {
            (MvDir, MvType) = (DirForward, Mv16x16);
            if (v34)
            {
                if (_perMbRl && cbp != 0) _rlIndex = _rlChromaIndex = Decode012(ref gb);
                int pred = PredMotion(0, 0);
                int mv = DecodeVector(ref gb, X(pred), Y(pred));
                (Mv[0], Mv[1]) = (X(mv), Y(mv));
            }
            else
            {
                int cbpy = gb.ReadVlc(H263Vlc.Cbpy);
                if (cbpy < 0) return SliceError;
                cbp |= cbpy << 2;
                if (_version == 1 || (cbp & 3) != 3) cbp ^= 0x3C;
                int pred = PredMotion(0, 0);
                Mv[0] = DecodeComponent(ref gb, X(pred));
                Mv[1] = DecodeComponent(ref gb, Y(pred));
            }
            type[xy] = MbForward | Mb16x16;
        }
        else
        {
            AcPred = _version != 1 && gb.ReadBit();
            if (v34)
            {
                if (_interIntra) _aicDir = gb.ReadVlc(s_interIntra);
                if (_perMbRl && cbp != 0) _rlIndex = _rlChromaIndex = Decode012(ref gb);
            }
            else
            {
                int v = gb.ReadVlc(H263Vlc.Cbpy);
                if (v < 0) return SliceError;
                cbp |= v << 2;
                if (_version == 1 && inter) cbp ^= 0x3C;
            }
            type[xy] = MbIntra;
        }

        Block.AsSpan().Clear();
        for (int i = 0; i < 6; i++, cbp += cbp)
            if (DecodeBlock(ref gb, i, (cbp & 32) != 0) < 0) return SliceError;
        return 0;
    }

    /// <summary>The coded block pattern of an intra picture: the luma bits are predicted (ff_msmpeg4_coded_block_pred).</summary>
    protected int PredictCbp(int code)
    {
        int cbp = code & 3;
        byte[] cb = CodedBlock;
        for (int i = 0; i < 4; i++)
        {
            int p = BlockIndex[i] + ValOff;
            int a = cb[p - 1], b = cb[p - 1 - B8Stride], c = cb[p - B8Stride];
            int v = code >> (5 - i) & 1 ^ (b == c ? a : c);
            cb[p] = (byte)v;
            cbp |= v << (5 - i);
        }
        return cbp;
    }

    /// <summary>msmpeg4v2_decode_motion.</summary>
    private static int DecodeComponent(ref BitReader gb, int pred)
    {
        int code = gb.ReadVlc(H263Vlc.Mv);
        if (code < 0) return 0xffff; // not treated as an error in C
        if (code == 0) return pred;
        int v = pred + (gb.ReadBit() ? -code : code);
        return Wrap(v);
    }

    private static int Wrap(int v) => v <= -64 ? v + 64 : v >= 64 ? v - 64 : v;

    /// <summary>ff_msmpeg4_decode_motion.</summary>
    protected int DecodeVector(ref BitReader gb, int px, int py)
    {
        int sym = gb.ReadVlc(s_mv[_mvIndex]);
        var (x, y) = sym != 0 ? (sym >> 8, sym & 0xFF) : ((int)gb.Read(6), (int)gb.Read(6));
        return Pack(Wrap(x + px - 32), Wrap(y + py - 32));
    }

    // ---------------------------------------------------------------- blocks

    private int PredDcMs(int n, out bool top)
    {
        int xy = BlockIndex[n] + ValOff, wrap = n < 4 ? B8Stride : MbStride, scale = n < 4 ? YDcScale : CDcScale;
        int a = DcVal[xy - 1], b = DcVal[xy - 1 - wrap], c = DcVal[xy - wrap];
        if (FirstSliceLine && (n & 2) == 0 && _version < 4) b = c = 1024;
        long inv = s_inverse[scale];
        int half = scale >> 1;
        a = (int)((a + half) * inv >> 32);
        b = (int)((b + half) * inv >> 32);
        c = (int)((c + half) * inv >> 32);
        if (_version < 4) top = Math.Abs(a - b) <= Math.Abs(b - c);
        else if (!_interIntra || n == 3) top = Math.Abs(a - b) < Math.Abs(b - c);
        else if (n is 1 or 2) top = n == 2;
        else
        {
            var cur = CurPic!;
            var (buf, pos, stride) = n == 0 ? (cur.B0, Dest0, LineSize) : n == 4 ? (cur.B1, Dest1, UvLineSize) : (cur.B2, Dest2, UvLineSize);
            a = MbX == 0 ? (1024 + half) / scale : BlockDc(buf, pos - 8, stride, scale * 8);
            c = MbY == 0 ? (1024 + half) / scale : BlockDc(buf, pos - 8 * stride, stride, scale * 8);
            top = _aicDir switch { 0 => false, 1 => n == 0, 2 => n != 0, _ => true };
        }
        return top ? c : a;
    }

    private static int BlockDc(byte[] buf, int pos, int stride, int scale)
    {
        int sum = 0;
        for (int y = 0; y < 8; y++)
            foreach (byte v in buf.AsSpan(pos + y * stride, 8)) sum += v;
        return (sum + (scale >> 1)) / scale;
    }

    private int DecodeDc(ref BitReader gb, int n, out bool top)
    {
        int level;
        top = false;
        if (_version <= 2)
        {
            level = gb.ReadVlc(n < 4 ? s_v2DcLum : s_v2DcChroma);
            if (level < 0) return -1;
            level -= 256;
        }
        else
        {
            level = gb.ReadVlc(s_dc[2 * _dcIndex + (n >= 4 ? 1 : 0)]);
            if (level == DcMax) level = (int)gb.Read(8);
            else if (level == 0) goto done;
            if (gb.ReadBit()) level = -level;
        }
        done:
        if (_version == 1) return _lastDc[n < 4 ? 0 : n - 3] += level;
        level += PredDcMs(n, out top);
        DcVal[BlockIndex[n] + ValOff] = (short)(level * (n < 4 ? YDcScale : CDcScale));
        return level;
    }

    /// <summary>ff_msmpeg4_decode_block; the reader does not advance past the DC when the coefficients are damaged.</summary>
    protected int DecodeBlock(ref BitReader gb, int n, bool coded) => DecodeBlock(ref gb, Block.AsSpan(n * 64, 64), n, coded, InterScan);

    protected int DecodeBlock(ref BitReader gb, Span<short> block, int n, bool coded, ReadOnlySpan<byte> interScan)
    {
        block = block[..64];
        int qmul = 1, qadd = 0, i, runDiff;
        bool top = false, intra = MbIntraFlag;
        RlTable rl;
        Vlc vlc;
        ReadOnlySpan<byte> scan;
        if (intra)
        {
            int dc = DecodeDc(ref gb, n, out top);
            if (dc < 0 && _interIntra) dc = 0;
            rl = s_rl[n < 4 ? _rlIndex : 3 + _rlChromaIndex];
            if (dc > 256 * (n < 4 ? YDcScale : CDcScale) && !_interIntra) return -1;
            block[0] = (short)dc;
            runDiff = _version >= 4 ? 1 : 0;
            i = 0;
            if (!coded) goto notCoded;
            scan = AcPred ? top ? IntraHScan : IntraVScan : IntraScan;
            vlc = rl.Plain;
        }
        else
        {
            i = -1;
            if (!coded)
            {
                BlockLastIndex[n] = -1;
                return 0;
            }
            qmul = QScale << 1;
            qadd = (QScale - 1) | 1;
            rl = s_rl[3 + _rlIndex];
            runDiff = _version == 2 ? 0 : 1;
            scan = interScan;
            vlc = rl.Scaled(QScale);
        }
        scan = scan[..64];
        var br = gb;
        while (true)
        {
            int sym = br.ReadVlc(vlc), run = sym & 0xFF, level = sym >> 8;
            if (run == RlTable.Escape && level == 0) Escape(ref br, rl, vlc, qmul, qadd, runDiff, out run, out level);
            else
            {
                if (sym < 0) (run, level) = (RlTable.Escape, 64); // illegal code
                int sign = -(int)br.ReadUnchecked(1);
                level = (level ^ sign) - sign;
            }
            i += run;
            if (i > 62)
            {
                i -= 192;
                if ((i & ~63) != 0)
                {
                    if (gb.BitsLeft < 0) return -1;
                    if ((Detect & (ErrorDetection.Bitstream | ErrorDetection.Compliant)) != 0 && !(i + 192 == 64 && level / qmul == -1)) return -1;
                    i = 63; // the C code ignores the overflow
                    break;
                }
                block[scan[i]] = (short)level;
                break;
            }
            block[scan[i]] = (short)level;
        }
        gb = br;
        notCoded:
        if (intra) PredAc(block, n, top);
        BlockLastIndex[n] = i;
        return 0;
    }

    private void Escape(ref BitReader br, RlTable rl, Vlc vlc, int qmul, int qadd, int runDiff, out int run, out int level)
    {
        bool first = _version != 1 && br.ReadBit(), second = _version != 1 && !first && br.ReadBit();
        if (first || second)
        {
            int sym = br.ReadVlc(vlc);
            (run, level) = sym < 0 ? (RlTable.Escape, 64) : (sym & 0xFF, sym >> 8);
            int last = (run >> 7) * 256;
            if (first) level += rl.MaxLevel[last + (run - 1 & 63)] * qmul;
            else run += rl.MaxRun[last + (level / qmul & 255)] + runDiff;
            int sign = -(int)br.Read(1);
            level = (level ^ sign) - sign;
            return;
        }
        bool isLast = br.ReadBit();
        if (_version <= 3)
        {
            run = (int)br.Read(6);
            level = br.ReadSigned(8);
        }
        else
        {
            if (_esc3Level == 0)
            {
                int ll;
                if (QScale < 8)
                {
                    ll = (int)br.Read(3);
                    if (ll == 0) ll = 8 + (int)br.Read(1);
                }
                else
                {
                    ll = 2;
                    while (ll < 8 && !br.ReadBit()) ll++;
                }
                _esc3Level = ll;
                _esc3Run = (int)br.Read(2) + 3;
            }
            run = (int)br.Read(_esc3Run);
            bool negative = br.ReadBit();
            level = (int)br.Read(_esc3Level);
            if (negative) level = -level;
        }
        level = level > 0 ? level * qmul + qadd : level * qmul - qadd;
        run += isLast ? 193 : 1;
    }
}
