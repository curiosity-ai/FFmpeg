// Port of libavcodec/ituh263dec.c, flvdec.c and intelh263dec.c (LGPL-2.1-or-later).
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Mpeg4;

/// <summary>H.263, H.263+, Intel H.263 and Sorenson Spark (FLV1); base of RealVideo 1 and 2.</summary>
internal class H263Decoder : MpvDecoder
{
    protected static readonly byte[] ChromaTable = Mpeg4Tables.H263ChromaQscale.ToArray(), AicTable = Mpeg4Tables.AicDcScale.ToArray();

    private static readonly Vlc MbTypeB = H263Vlc.Pairs(6, Mpeg4Tables.H263MbTypeBTab,
    [
        MbDirect | MbBidir, MbDirect | MbBidir | MbCbp, MbDirect | MbBidir | MbCbp | MbQuant,
        MbForward | Mb16x16, MbForward | MbCbp | Mb16x16, MbForward | MbCbp | MbQuant | Mb16x16,
        MbBackward | Mb16x16, MbBackward | MbCbp | Mb16x16, MbBackward | MbCbp | MbQuant | Mb16x16,
        MbBidir | Mb16x16, MbBidir | MbCbp | Mb16x16, MbBidir | MbCbp | MbQuant | Mb16x16,
        0, MbIntra | MbCbp, MbIntra | MbCbp | MbQuant,
    ]);

    private readonly bool _ehc;
    protected bool ModifiedQuant;
    private int _flv, _pbFrame, _gobIndex;
    private bool _umvPlus, _altInterVlc, _sliceStructured, _customPcf;

    public H263Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        if (par.CodecId is CodecId.H263 or CodecId.H263p) Par.ChromaLocation = 2;
        _ehc = CodecTag is 0x3336324C or 0x33363253 && par.ExtraData.Length == 56 && par.ExtraData[0] == 1; // L263, S263
    }

    // ---------------------------------------------------------------- headers

    protected override int DecodeHeader(ref BitReader gb) => Par.CodecId switch
    {
        CodecId.Flv1 => FlvHeader(ref gb),
        CodecId.H263i => IntelHeader(ref gb),
        _ => PictureHeader(ref gb),
    };

    private static bool SkipExtra(ref BitReader gb)
    {
        if (gb.BitsLeft <= 0) return false;
        while (gb.ReadBit())
        {
            gb.Skip(8);
            if (gb.BitsLeft <= 0) return false;
        }
        return true;
    }

    private static bool ValidSize(int w, int h) => w > 0 && h > 0 && (w + 128L) * (h + 128L) < int.MaxValue / 8;

    private static int GobHeight(int h) => h <= 400 ? 1 : h <= 800 ? 2 : 4;

    private int FlvHeader(ref BitReader gb)
    {
        if (gb.Read(17) != 1) return -1;
        int format = (int)gb.Read(5);
        if (format > 1) return -1;
        _flv = format;
        PictureNumber = (int)gb.Read(8);
        int w = 0, h = 0;
        switch (gb.Read(3))
        {
            case 0: (w, h) = ((int)gb.Read(8), (int)gb.Read(8)); break;
            case 1: (w, h) = ((int)gb.Read(16), (int)gb.Read(16)); break;
            case 2: (w, h) = (352, 288); break;
            case 3: (w, h) = (176, 144); break;
            case 4: (w, h) = (128, 96); break;
            case 5: (w, h) = (320, 240); break;
            case 6: (w, h) = (160, 120); break;
        }
        if (!ValidSize(w, h)) return -1;
        (Width, Height) = (w, h);
        int type = (int)gb.Read(2);
        Droppable = type > 1;
        PictType = type == 0 ? PictureType.I : PictureType.P;
        gb.Skip(1);
        QScale = (int)gb.Read(5);
        LongVectors = false;
        if (!SkipExtra(ref gb)) return -1;
        if (_ehc) Par.SampleAspectRatio = new(1, 2);
        return 0;
    }

    private int IntelHeader(ref BitReader gb)
    {
        if (gb.BitsLeft == 64) return FrameSkipped;
        if (gb.Read(22) != 0x20) return -1;
        PictureNumber = (int)gb.Read(8);
        if (!gb.ReadBit() || gb.ReadBit()) return -1;
        gb.Skip(3);
        int format = (int)gb.Read(3);
        if (format is 0 or 6) return -1;
        PictType = gb.ReadBit() ? PictureType.P : PictureType.I;
        LongVectors = gb.ReadBit();
        if (gb.ReadBit()) return -1;
        Obmc = gb.ReadBit();
        _pbFrame = gb.ReadBit1();
        if (format < 6)
        {
            (Width, Height) = (Mpeg4Tables.H263Format[2 * format], Mpeg4Tables.H263Format[2 * format + 1]);
            Par.SampleAspectRatio = new(12, 11);
        }
        else
        {
            format = (int)gb.Read(3);
            if (format is 0 or 7) return -1;
            gb.Skip(2);
            LoopFilterOn = gb.ReadBit();
            gb.Skip(1);
            if (gb.ReadBit()) _pbFrame = 2;
            gb.Skip(10);
        }
        if (format == 6)
        {
            int ar = (int)gb.Read(4);
            gb.Skip(19);
            Par.SampleAspectRatio = ar == 15 ? new((int)gb.Read(8), (int)gb.Read(8)) : new(Mpeg4Tables.PixelAspect[2 * ar], Mpeg4Tables.PixelAspect[2 * ar + 1]);
        }
        QScale = (int)gb.Read(5);
        gb.Skip(1);
        if (_pbFrame != 0) gb.Skip(5);
        if (!SkipExtra(ref gb)) return -1;
        _gobIndex = GobHeight(Height);
        return 0;
    }

    /// <summary>ff_h263_decode_picture_header.</summary>
    private int PictureHeader(ref BitReader gb)
    {
        gb.AlignToByte();
        uint start = gb.Read(22 - 8);
        for (int i = gb.BitsLeft; i > 24; i -= 8)
        {
            start = (start << 8 | gb.Read(8)) & 0x3FFFFF;
            if (start == 0x20) break;
        }
        if (start != 0x20) return -1;
        int tr = (int)gb.Read(8);
        tr -= (tr - (PictureNumber & 0xFF) + 128) & ~0xFF;
        PictureNumber = (PictureNumber & ~0xFF) + tr;
        if (!gb.ReadBit() || gb.ReadBit()) return -1;
        gb.Skip(3);
        int format = (int)gb.Read(3), width, height;
        if (format is not (6 or 7))
        {
            (width, height) = (Mpeg4Tables.H263Format[2 * format], Mpeg4Tables.H263Format[2 * format + 1]);
            if (width == 0) return -1;
            PictType = gb.ReadBit() ? PictureType.P : PictureType.I;
            LongVectors = gb.ReadBit();
            if (gb.ReadBit()) return -1;
            Obmc = gb.ReadBit();
            _pbFrame = gb.ReadBit1();
            QScale = (int)gb.Read(5);
            gb.Skip(1);
            (Width, Height) = (width, height);
            Par.SampleAspectRatio = new(12, 11);
            Par.FrameRate = new(30000, 1001);
        }
        else
        {
            uint ufep = gb.Read(3);
            if (ufep == 1)
            {
                format = (int)gb.Read(3);
                _customPcf = gb.ReadBit();
                _umvPlus = gb.ReadBit();
                gb.Skip(1);
                Obmc = gb.ReadBit();
                H263Aic = gb.ReadBit();
                LoopFilterOn = gb.ReadBit();
                _sliceStructured = gb.ReadBit();
                gb.Skip(2);
                _altInterVlc = gb.ReadBit();
                ModifiedQuant = gb.ReadBit();
                if (ModifiedQuant) ChromaQScaleTable = ChromaTable;
                gb.Skip(4);
            }
            else if (ufep != 0) return -1;
            switch (gb.Read(3))
            {
                case 0 or 7: PictType = PictureType.I; break;
                case 1: PictType = PictureType.P; break;
                case 2: (PictType, _pbFrame) = (PictureType.P, 3); break;
                case 3: PictType = PictureType.B; break;
                default: return -1;
            }
            gb.Skip(2);
            NoRounding = gb.ReadBit();
            gb.Skip(4);
            if (ufep != 0)
            {
                Rational sar;
                if (format == 6)
                {
                    int ar = (int)gb.Read(4);
                    width = ((int)gb.Read(9) + 1) * 4;
                    gb.Skip(1);
                    height = (int)gb.Read(9) * 4;
                    sar = ar == 15 ? new((int)gb.Read(8), (int)gb.Read(8)) : new(Mpeg4Tables.PixelAspect[2 * ar], Mpeg4Tables.PixelAspect[2 * ar + 1]);
                }
                else
                {
                    (width, height) = (Mpeg4Tables.H263Format[2 * format], Mpeg4Tables.H263Format[2 * format + 1]);
                    sar = new(12, 11);
                }
                Par.SampleAspectRatio = _ehc ? new(sar.Num, sar.Den << 1) : sar;
                if (width == 0 || height == 0) return -1;
                (Width, Height) = (width, height);
                if (_customPcf)
                {
                    int den = 1000 + gb.ReadBit1();
                    den *= (int)gb.Read(7);
                    if (den == 0) return -1;
                    int gcd = (int)System.Numerics.BigInteger.GreatestCommonDivisor(den, 1800000);
                    Par.FrameRate = new(1800000 / gcd, den / gcd);
                }
                else Par.FrameRate = new(30000, 1001);
            }
            if (_customPcf) gb.Skip(2);
            if (ufep != 0)
            {
                if (_umvPlus && !gb.ReadBit()) gb.Skip(1);
                if (_sliceStructured) gb.Skip(2);
                if (PictType == PictureType.B) gb.Skip(ufep == 1 ? 8 : 4);
            }
            QScale = (int)gb.Read(5);
        }
        if (!ValidSize(Width, Height) || !Options.Chunks && Width * Height / 256 / 8 > gb.BitsLeft) return -1;
        _gobIndex = GobHeight(Height);
        if (_pbFrame != 0) gb.Skip(_customPcf ? 7 : 5);

        Time = PictureNumber;
        if (PictType != PictureType.B)
        {
            PpTime = (ushort)(Time - LastNonBTime);
            LastNonBTime = Time;
        }
        else
        {
            PbTime = (ushort)(PpTime - (LastNonBTime - Time));
            if (PpTime <= PbTime || PpTime <= PpTime - PbTime || PpTime <= 0) (PpTime, PbTime) = (2, 1);
            InitDirectMv();
        }
        if (!SkipExtra(ref gb)) return -1;
        if (_sliceStructured)
        {
            if (!gb.ReadBit()) return -1;
            int mbW = (Width + 15) / 16;
            DecodeMba(ref gb, mbW, mbW * ((Height + 15) / 16));
            if (!gb.ReadBit()) return -1;
        }
        if (PictType == PictureType.B) LowDelay = false;
        YDcScaleTable = CDcScaleTable = H263Aic ? AicTable : ConstDcScale;
        if (PictType == PictureType.I && CodecTag == 0x4F47595A && gb.BitsLeft >= 85 + 13 * 3 * 16 + 50) gb.Skip(85 + 13 * 3 * 16 + 50); // ZYGO
        return 0;
    }

    protected void DecodeMba(ref BitReader gb, int mbWidth, int mbNum)
    {
        int i = 0;
        while (i < 6 && mbNum - 1 > Mpeg4Tables.MbaMax[i]) i++;
        int pos = (int)gb.Read(Mpeg4Tables.MbaLength[i]);
        (MbX, MbY) = (pos % mbWidth, pos / mbWidth);
    }

    private int GobHeader(ref BitReader gb)
    {
        if (gb.Peek(16) != 0) return -1;
        gb.Skip(16);
        int left = Math.Min(gb.BitsLeft, 32);
        for (; left > 13; left--)
            if (gb.ReadBit()) break;
        if (left <= 13) return -1;
        if (_sliceStructured)
        {
            if (!gb.ReadBit()) return -1;
            DecodeMba(ref gb, MbWidth, MbNum);
            if (MbNum > 1583 && !gb.ReadBit()) return -1;
            QScale = (int)gb.Read(5);
            if (!gb.ReadBit()) return -1;
            gb.Skip(2);
        }
        else
        {
            int gob = (int)gb.Read(5);
            (MbX, MbY) = (0, _gobIndex * gob);
            gb.Skip(2);
            QScale = (int)gb.Read(5);
        }
        return MbY >= MbHeight || QScale == 0 ? -1 : 0;
    }

    protected override int Resync(ref BitReader gb)
    {
        if (gb.Peek(16) == 0)
        {
            int pos = gb.Position;
            if (GobHeader(ref gb) >= 0) return pos;
        }
        gb.Seek(LastResyncPosition);
        gb.AlignToByte();
        for (int left = gb.BitsLeft; left > 16 + 1 + 5 + 5; left -= 8)
        {
            if (gb.Peek(16) == 0)
            {
                var bak = gb;
                int pos = gb.Position;
                if (GobHeader(ref gb) >= 0) return pos;
                gb = bak;
            }
            gb.Skip(8);
        }
        return -1;
    }

    // ---------------------------------------------------------------- macroblocks

    private int UMotion(ref BitReader gb, int pred)
    {
        if (gb.ReadBit()) return pred;
        int code = 2 + gb.ReadBit1();
        while (gb.ReadBit())
        {
            code = code << 1 | gb.ReadBit1();
            if (code >= 32768) return BadVector;
        }
        return (code & 1) != 0 ? pred - (code >> 1) : pred + (code >> 1);
    }

    private int MotionComponent(ref BitReader gb, int pred) => _umvPlus ? UMotion(ref gb, pred) : DecodeMotion(ref gb, pred, 1);

    /// <summary>Predicts and reads a vector; false on error. Stores it as mv[dir][block].</summary>
    private bool ReadVector(ref BitReader gb, int block, int dir)
    {
        int pred = PredMotion(block, dir), px = X(pred), py = Y(pred);
        int mx = MotionComponent(ref gb, px);
        if (mx >= BadVector) return false;
        int my = MotionComponent(ref gb, py);
        if (my >= BadVector) return false;
        Mv[dir * 8 + block * 2] = mx;
        Mv[dir * 8 + block * 2 + 1] = my;
        if (_umvPlus && mx - px == 1 && my - py == 1) gb.Skip(1); // bit stuffing to prevent PSC
        return true;
    }

    /// <summary>preview_obmc: reads the vectors of the next macroblock without consuming anything.</summary>
    private void PreviewObmc(scoped ref BitReader reader)
    {
        var gb = reader;
        var cur = CurPic!;
        int xy = MbX + 1 + MbY * MbStride;
        for (int i = 0; i < 4; i++) BlockIndex[i] += 2;
        BlockIndex[4]++;
        BlockIndex[5]++;
        MbX++;
        int cbpc;
        do
        {
            if (gb.ReadBit())
            {
                SetMotionVal(0, 0);
                cur.MbType[xy] = MbSkip | Mb16x16 | MbForward;
                goto end;
            }
            cbpc = gb.ReadVlc(H263Vlc.InterMcbpc);
        } while (cbpc == 20);
        if ((cbpc & 4) != 0) cur.MbType[xy] = MbIntra;
        else
        {
            gb.ReadVlc(H263Vlc.Cbpy);
            if ((cbpc & 8) != 0) gb.Skip(ModifiedQuant ? gb.ReadBit() ? 1 : 5 : 2);
            if ((cbpc & 16) == 0)
            {
                cur.MbType[xy] = Mb16x16 | MbForward;
                int pred = PredMotion(0, 0), mx = MotionComponent(ref gb, X(pred)), my = MotionComponent(ref gb, Y(pred));
                SetMotionVal(0, Pack(mx, my));
            }
            else
            {
                cur.MbType[xy] = Mb8x8 | MbForward;
                for (int i = 0; i < 4; i++)
                {
                    int pred = PredMotion(i, 0), mx = MotionComponent(ref gb, X(pred)), my = MotionComponent(ref gb, Y(pred));
                    if (_umvPlus && mx - X(pred) == 1 && my - Y(pred) == 1) gb.Skip(1);
                    cur.MotionVal[0][BlockIndex[i] + MvOff] = Pack(mx, my);
                }
            }
        }
        end:
        for (int i = 0; i < 4; i++) BlockIndex[i] -= 2;
        BlockIndex[4]--;
        BlockIndex[5]--;
        MbX--;
    }

    private void DecodeDquant(ref BitReader gb)
    {
        ReadOnlySpan<sbyte> tab = [-1, -2, 1, 2];
        if (!ModifiedQuant) SetQScale(QScale + tab[(int)gb.Read(2)]);
        else SetQScale(gb.ReadBit() ? Mpeg4Tables.ModifiedQuant[gb.ReadBit1() * 32 + QScale] : (int)gb.Read(5));
    }

    /// <summary>h263_pred_acdc: advanced intra coding.</summary>
    private void PredAcDc(scoped Span<short> block, int n)
    {
        int xy = BlockIndex[n] + ValOff, wrap = n < 4 ? B8Stride : MbStride, scale = n < 4 ? YDcScale : CDcScale;
        int a = DcVal[xy - 1], c = DcVal[xy - wrap], predDc = 1024;
        if (FirstSliceLine && n != 3)
        {
            if (n != 2) c = 1024;
            if (n != 1 && MbX == ResyncMbX) a = 1024;
        }
        byte[] perm = Permutation;
        if (AcPred)
        {
            if (AicDir)
            {
                if (a != 1024)
                {
                    var src = AcVal.AsSpan((xy - 1) * 16, 8);
                    for (int i = 1; i < 8; i++) block[perm[i << 3]] += src[i];
                    predDc = a;
                }
            }
            else if (c != 1024)
            {
                var src = AcVal.AsSpan((xy - wrap) * 16 + 8, 8);
                for (int i = 1; i < 8; i++) block[perm[i]] += src[i];
                predDc = c;
            }
        }
        else predDc = a != 1024 && c != 1024 ? (a + c) >> 1 : a != 1024 ? a : c;
        int dc = (short)(block[0] * scale + predDc);
        dc = dc < 0 ? 0 : dc | 1;
        block[0] = DcVal[xy] = (short)dc;
        var ac = AcVal.AsSpan(xy * 16, 16);
        for (int i = 1; i < 8; i++)
        {
            ac[i] = block[perm[i << 3]];
            ac[8 + i] = block[perm[i]];
        }
    }

    /// <summary>The first coefficient of intra blocks; negative for damaged codes.</summary>
    protected virtual int DecodeIntraDc(ref BitReader gb, int n)
    {
        int dc = (int)gb.Read(8);
        if ((dc & 0x7F) == 0 && Par.CodecId != CodecId.Rv10 && (Detect & (ErrorDetection.Bitstream | ErrorDetection.Compliant)) != 0) return -1;
        return dc == 255 ? 128 : dc;
    }

    /// <summary>h263_decode_block.</summary>
    private int DecodeBlock(ref BitReader gb, scoped Span<short> block, int n, bool coded)
    {
        block = block[..64];
        bool intra = MbIntraFlag;
        var rl = RlTable.H263Inter;
        ReadOnlySpan<byte> scan = IntraScan;
        int i = 0;
        if (intra && H263Aic)
        {
            if (!coded) goto notCoded;
            rl = RlTable.Aic;
            if (AcPred) scan = AicDir ? IntraVScan : IntraHScan;
        }
        else if (intra)
        {
            int dc = DecodeIntraDc(ref gb, n);
            if (dc < 0) return -1;
            block[0] = (short)dc;
            i = 1;
        }
        if (!coded)
        {
            BlockLastIndex[n] = i - 1;
            return 0;
        }
        scan = scan[..64];
        var br = gb;
        while (true)
        {
            i--;
            var vlc = rl.Plain;
            int run, level;
            while (true)
            {
                int sym = br.ReadVlc(vlc);
                run = sym & 0xFF;
                level = sym >> 8;
                if (run == RlTable.Escape)
                {
                    if (_flv != 0)
                    {
                        bool is11 = br.ReadBit();
                        run = (int)br.Read(7) + 1;
                        level = br.ReadSigned(is11 ? 11 : 7);
                    }
                    else
                    {
                        run = (int)br.Read(7) + 1;
                        level = br.ReadSigned(8);
                        if (level == -128)
                        {
                            if (Par.CodecId == CodecId.Rv10) level = br.ReadSigned(12);
                            else
                            {
                                level = (int)br.Read(5);
                                level |= br.ReadSigned(6) << 5;
                            }
                        }
                    }
                }
                else if (sym < 0)
                {
                    gb = br;
                    return -1;
                }
                else
                {
                    int sign = -(int)br.ReadUnchecked(1);
                    level = (level ^ sign) - sign;
                }
                i += run;
                if (i >= 64) break;
                block[scan[i]] = (short)level;
            }
            i = i - run + ((run - 1) & 63) + 1;
            if (i < 64)
            {
                block[scan[i]] = (short)level;
                break;
            }
            if (_altInterVlc && rl == RlTable.H263Inter && !intra)
            {
                rl = RlTable.Aic;
                i = 0;
                br = gb;
                block.Clear();
                continue;
            }
            gb = br;
            return -1;
        }
        gb = br;
        notCoded:
        if (intra && H263Aic) PredAcDc(block, n);
        BlockLastIndex[n] = i;
        return 0;
    }

    private int SkipBPart(ref BitReader gb, int cbp)
    {
        Span<short> block = stackalloc short[64];
        Span<int> last = stackalloc int[6];
        BlockLastIndex.CopyTo(last);
        bool intra = MbIntraFlag;
        MbIntraFlag = false;
        for (int i = 0; i < 6; i++, cbp += cbp)
            if (DecodeBlock(ref gb, block, i, (cbp & 32) != 0) < 0) return -1;
        MbIntraFlag = intra;
        last.CopyTo(BlockLastIndex);
        return 0;
    }

    private int ReadModb(ref BitReader gb, ref int cbpb)
    {
        bool c;
        int mv = 1;
        if (_pbFrame < 3)
        {
            c = gb.ReadBit();
            if (_pbFrame == 2 && c) mv = 1 - gb.ReadBit1();
        }
        else
        {
            int ones = 0;
            while (ones < 4 && gb.ReadBit()) ones++;
            mv = ones + 1;
            c = (mv & 1) != 0;
            mv = mv >> 1 & 1;
        }
        if (c) cbpb = (int)gb.Read(6);
        return mv;
    }

    protected override int DecodeMb(ref BitReader gb)
    {
        int xy = MbX + MbY * MbStride, cbpc, cbpy, cbp, cbpb = 0, pbMvCount = 0;
        bool dquant;
        var cur = CurPic!;
        if (PictType == PictureType.P)
        {
            do
            {
                if (gb.ReadBit())
                {
                    MbIntraFlag = false;
                    BlockLastIndex.AsSpan().Fill(-1);
                    (MvDir, MvType) = (DirForward, Mv16x16);
                    cur.MbType[xy] = MbSkip | Mb16x16 | MbForward;
                    Mv[0] = Mv[1] = 0;
                    MbSkipped = !(Obmc || LoopFilterOn);
                    goto end;
                }
                cbpc = gb.ReadVlc(H263Vlc.InterMcbpc);
                if (cbpc < 0) return SliceError;
            } while (cbpc == 20);
            Block.AsSpan().Clear();
            dquant = (cbpc & 8) != 0;
            MbIntraFlag = (cbpc & 4) != 0;
            if (MbIntraFlag) goto intra;
            if (_pbFrame != 0 && gb.ReadBit()) pbMvCount = ReadModb(ref gb, ref cbpb);
            cbpy = gb.ReadVlc(H263Vlc.Cbpy);
            if (cbpy < 0) return SliceError;
            if (!_altInterVlc || (cbpc & 3) != 3) cbpy ^= 0xF;
            cbp = cbpc & 3 | cbpy << 2;
            if (dquant) DecodeDquant(ref gb);
            MvDir = DirForward;
            if ((cbpc & 16) == 0)
            {
                cur.MbType[xy] = Mb16x16 | MbForward;
                MvType = Mv16x16;
                if (!ReadVector(ref gb, 0, 0)) return SliceError;
            }
            else
            {
                cur.MbType[xy] = Mb8x8 | MbForward;
                MvType = Mv8x8;
                for (int i = 0; i < 4; i++)
                {
                    if (!ReadVector(ref gb, i, 0)) return SliceError;
                    cur.MotionVal[0][BlockIndex[i] + MvOff] = Pack(Mv[2 * i], Mv[2 * i + 1]);
                }
            }
        }
        else if (PictType == PictureType.B)
        {
            SetMotionVal(0, 0);
            SetMotionVal(1, 0);
            int type;
            do
            {
                type = gb.ReadVlc(MbTypeB);
                if (type < 0) return SliceError;
            } while (type == 0);
            MbIntraFlag = (type & IntraMask) != 0;
            if ((type & MbCbp) != 0)
            {
                Block.AsSpan().Clear();
                cbpc = gb.ReadVlc(H263Vlc.CbpcB);
                if (MbIntraFlag)
                {
                    dquant = (type & MbQuant) != 0;
                    goto intra;
                }
                cbpy = gb.ReadVlc(H263Vlc.Cbpy);
                if (cbpy < 0) return SliceError;
                if (!_altInterVlc || (cbpc & 3) != 3) cbpy ^= 0xF;
                cbp = cbpc & 3 | cbpy << 2;
            }
            else cbp = 0;
            if ((type & MbQuant) != 0) DecodeDquant(ref gb);
            if ((type & MbDirect) != 0)
            {
                MvDir = DirForward | DirBackward | DirDirect;
                type |= SetDirectMvH263();
            }
            else
            {
                (MvDir, MvType) = (0, Mv16x16);
                if ((type & MbForward) != 0)
                {
                    MvDir = DirForward;
                    if (!ReadVector(ref gb, 0, 0)) return SliceError;
                    SetMotionVal(0, Pack(Mv[0], Mv[1]));
                }
                if ((type & MbBackward) != 0)
                {
                    MvDir |= DirBackward;
                    if (!ReadVector(ref gb, 0, 1)) return SliceError;
                    SetMotionVal(1, Pack(Mv[8], Mv[9]));
                }
            }
            cur.MbType[xy] = type;
        }
        else
        {
            do
            {
                cbpc = gb.ReadVlc(H263Vlc.IntraMcbpc);
                if (cbpc < 0) return SliceError;
            } while (cbpc == 8);
            Block.AsSpan().Clear();
            dquant = (cbpc & 4) != 0;
            MbIntraFlag = true;
            goto intra;
        }
        goto blocks;

        intra:
        cur.MbType[xy] = MbIntra;
        AcPred = H263Aic && gb.ReadBit();
        if (AcPred)
        {
            cur.MbType[xy] = MbIntra | MbAcPred;
            AicDir = gb.ReadBit();
        }
        if (_pbFrame != 0 && gb.ReadBit()) pbMvCount = ReadModb(ref gb, ref cbpb);
        cbpy = gb.ReadVlc(H263Vlc.Cbpy);
        if (cbpy < 0) return SliceError;
        cbp = cbpc & 3 | cbpy << 2;
        if (dquant) DecodeDquant(ref gb);
        if (_pbFrame != 0) pbMvCount++;

        blocks:
        while (pbMvCount-- > 0)
        {
            DecodeMotion(ref gb, 0, 1);
            DecodeMotion(ref gb, 0, 1);
        }
        for (int i = 0; i < 6; i++, cbp += cbp)
            if (DecodeBlock(ref gb, Block.AsSpan(i * 64, 64), i, (cbp & 32) != 0) < 0) return SliceError;
        if (_pbFrame != 0 && SkipBPart(ref gb, cbpb) < 0) return SliceError;
        if (Obmc && !MbIntraFlag && PictType == PictureType.P && MbX + 1 < MbWidth && MbNumLeft != 1) PreviewObmc(ref gb);

        end:
        int left = gb.BitsLeft;
        if (left < 0) return SliceError;
        uint v = gb.Peek(16);
        if (left < 16) v >>= 16 - left;
        return v == 0 ? SliceEnd : SliceOk;
    }
}
