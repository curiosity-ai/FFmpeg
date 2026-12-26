// Port of libavcodec/h261enc.c (LGPL-2.1-or-later).
using SharpFF.Util;
using T = SharpFF.Codec.MpegEncode.MpegEncTables;

namespace SharpFF.Codec.MpegEncode;

/// <summary>H.261. The groups of blocks are half a CIF row wide, so macroblocks are coded in a different order than they are stored.</summary>
internal sealed class H261Encoder : MpvEnc
{
    private const int MaxRun = 26, MaxLevel = 15, EscLen = 6 + 6 + 8, MvOffset = 32;
    /// <summary>ff_h261_mtype_map: flags of the macroblock types besides <see cref="MpvContext.Mb16x16"/> and <see cref="MpvContext.MbH261Fil"/>.</summary>
    private const uint Quant = 1 << 16, HasCbp = 1 << 15;

    private static readonly byte[][] s_noPenalty = BuildPenalty();
    private static readonly byte[] s_len = new byte[64 * 128], s_lenLast = new byte[64 * 128];
    /// <summary>[run * 32 + level + 15] = code &lt;&lt; 5 | length; 0 = escape.</summary>
    private static readonly uint[] s_codes = new uint[(MaxRun + 1) * 32];
    private static readonly byte[] s_mv = new byte[128];

    private readonly bool _cif;
    private int _gob;

    static H261Encoder()
    {
        s_len.AsSpan().Fill(EscLen);
        s_lenLast.AsSpan().Fill(EscLen + 2);
        for (int i = 1; i < T.H261Coeff.Length / 2 - 1; i++)
        {
            int run = T.H261Run[i], level = T.H261Level[i], len = T.H261Coeff[2 * i + 1] + 1;
            uint code = T.H261Coeff[2 * i];
            s_codes[run * 32 + MaxLevel + level] = code << 6 | (uint)len;
            s_codes[run * 32 + MaxLevel - level] = (code << 1 | 1) << 5 | (uint)len;
            s_len[run * 128 + 64 + level] = s_len[run * 128 + 64 - level] = (byte)len;
            s_lenLast[run * 128 + 64 + level] = s_lenLast[run * 128 + 64 - level] = (byte)(len + 2);
        }
        for (int i = 1; ; i++)
        {
            SetMv(32 - i, T.H261Mv[2 * i] << 1 | 1, i);
            SetMv(-i, T.H261Mv[2 * i] << 1 | 1, i);
            if (i == 16) break;
            SetMv(i, T.H261Mv[2 * i] << 1, i);
            SetMv(i - 32, T.H261Mv[2 * i] << 1, i);
        }
        (s_mv[2 * MvOffset], s_mv[2 * MvOffset + 1]) = (1, 1);

        static void SetMv(int mv, int code, int i) => (s_mv[2 * (MvOffset + mv)], s_mv[2 * (MvOffset + mv) + 1]) = ((byte)code, (byte)(T.H261Mv[2 * i + 1] + 1));
    }

    private static byte[][] BuildPenalty()
    {
        var zero = new byte[MpvContext.MaxDmv * 2 + 1];
        var t = new byte[MpvContext.MaxFCode + 1][];
        t.AsSpan().Fill(zero);
        return t;
    }

    public H261Encoder(CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o)
    {
        _cif = par.Width == 352 && par.Height == 288;
        if (!_cif && (par.Width != 176 || par.Height != 144))
            throw Invalid($"The specified picture size of {par.Width}x{par.Height} is not valid for the H.261 codec.\nValid sizes are 176x144, 352x288");
    }

    protected override MpvEnc NewInstance(CodecParameters par, Rational timeBase, CodecOptions options) => new H261Encoder(par, timeBase, options);

    protected override void Setup()
    {
        Format = OutFormat.H261;
        LowDelay = true;
        RtpMode = false;
        (MinQCoeff, MaxQCoeff) = (-127, 127);
        AcEscLength = EscLen;
        Main.MvPenalty = s_noPenalty;
        IntraAcLength = InterAcLength = s_len;
        IntraAcLastLength = InterAcLastLength = s_lenLast;
    }

    protected override void EncodePictureHeader()
    {
        var s = Main;
        ref var pb = ref s.Pb;
        pb.Put(20, 0x10);
        pb.PutS(5, (int)(s.PictureNumber * 30000L * TimeBase.Num / (1001L * TimeBase.Den)));
        pb.Put(2, 0); // split screen, document camera
        pb.Put(1, s.PictType == PictureType.I ? 1 : 0);
        pb.Put(1, _cif ? 1 : 0);
        pb.Put(3, 6); // still image mode, reserved, no PEI
        _gob = _cif ? 0 : -1;
        s.MbSkipRun = 0;
    }

    /// <summary>ff_h261_reorder_mb_index.</summary>
    public override void ReorderMbIndex(MpvContext s)
    {
        int index = s.MbX + s.MbY * s.MbWidth;
        if (index % 11 == 0)
        {
            if (index % 33 == 0)
            {
                _gob += _cif ? 1 : 2;
                s.Pb.Put(16, 1);
                s.Pb.Put(4, _gob);
                s.Pb.Put(5, s.QScale);
                s.Pb.Put(1, 0);
                s.MbSkipRun = 0;
            }
            s.LastMv[0] = s.LastMv[1] = 0;
        }
        if (!_cif) return;
        s.MbX = index % 11;
        index /= 11;
        s.MbY = index % 3;
        index /= 3;
        s.MbX += 11 * (index % 2);
        s.MbY += 3 * (index / 2);
        s.InitBlockIndex();
        s.UpdateBlockIndex();
    }

    private static void EncodeMotion(ref PutBits pb, int v) => pb.Put(s_mv[2 * (MvOffset + v) + 1], s_mv[2 * (MvOffset + v)]);

    private static void EncodeBlock(MpvContext s, int n)
    {
        var block = s.Block(n);
        var pb = s.Pb;
        int i = 0, last = s.BlockLastIndex[n];
        if (s.MbIntra)
        {
            int dc = block[0] = Math.Clamp(block[0], (short)1, (short)254);
            pb.Put(8, dc == 128 ? 0xff : dc);
            i = 1;
        }
        else if (block[0] is 1 or -1 && last > -1)
        {
            pb.Put(2, block[0] > 0 ? 2 : 3);
            i = 1;
        }
        var scan = s.M.IntraScan.Perm;
        int prev = i - 1;
        for (; i <= last; i++)
        {
            int level = block[scan[i] & 63];
            if (level == 0) continue;
            int run = i - prev - 1;
            prev = i;
            uint code = run <= MaxRun && (uint)(level + MaxLevel) <= 2 * MaxLevel ? s_codes[run * 32 + level + MaxLevel] : 0;
            if (code != 0) pb.Put((int)(code & 31), code >> 5);
            else
            {
                pb.Put(12, 1 << 6 | run);
                pb.PutS(8, level);
            }
        }
        if (last > -1) pb.Put(2, 2);
        s.Pb = pb;
    }

    public override void EncodeMacroblock(MpvContext s, int motionX, int motionY)
    {
        int cbp = 63, mvd = 0, type = 0;
        var last = s.BlockLastIndex;
        s.MType = 0;
        if (!s.MbIntra)
        {
            cbp = 0;
            for (int i = 0; i < 6; i++) if (last[i] >= 0) cbp |= 1 << (5 - i);
            mvd = motionX | motionY;
            if ((cbp | mvd) == 0)
            {
                s.MbSkipRun++;
                s.LastMv[0] = s.LastMv[1] = 0;
                s.QScale -= s.DQuant;
                return;
            }
        }
        ref var pb = ref s.Pb;
        pb.Put(T.H261MbaBits[s.MbSkipRun], T.H261MbaCode[s.MbSkipRun]);
        s.MbSkipRun = 0;
        if (!s.MbIntra)
        {
            type++;
            if (mvd != 0 || LoopFilter) type += 3;
            if (LoopFilter) type += 3;
            if (cbp != 0) type++;
        }
        if (s.DQuant != 0 && cbp != 0) type++;
        else s.QScale -= s.DQuant;
        pb.Put(T.H261MTypeBits[type], T.H261MTypeCode[type]);
        s.MType = type switch
        {
            0 => MpvContext.MbIntra4x4, 1 => MpvContext.MbIntra4x4 | Quant, 2 => HasCbp, 3 => HasCbp | Quant,
            4 => MpvContext.Mb16x16, 5 => MpvContext.Mb16x16 | HasCbp, 6 => MpvContext.Mb16x16 | HasCbp | Quant,
            7 => MpvContext.Mb16x16 | MpvContext.MbH261Fil, 8 => MpvContext.Mb16x16 | MpvContext.MbH261Fil | HasCbp,
            _ => MpvContext.Mb16x16 | MpvContext.MbH261Fil | HasCbp | Quant,
        };
        if ((s.MType & Quant) != 0)
        {
            s.SetQScale(s.QScale + s.DQuant);
            pb.Put(5, s.QScale);
        }
        if ((s.MType & MpvContext.Mb16x16) != 0)
        {
            int dx = (motionX >> 1) - s.LastMv[0], dy = (motionY >> 1) - s.LastMv[1];
            (s.LastMv[0], s.LastMv[1]) = (motionX >> 1, motionY >> 1);
            EncodeMotion(ref pb, dx);
            EncodeMotion(ref pb, dy);
        }
        if ((s.MType & HasCbp) != 0) pb.Put(T.H261Cbp[2 * cbp - 1], T.H261Cbp[2 * cbp - 2]);
        for (int i = 0; i < 6; i++) EncodeBlock(s, i);
        if ((s.MType & MpvContext.Mb16x16) == 0) s.LastMv[0] = s.LastMv[1] = 0;
    }
}
