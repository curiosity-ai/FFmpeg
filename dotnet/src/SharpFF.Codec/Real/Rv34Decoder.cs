// Port of libavcodec/rv34.c, rv30.c, rv40.c (decoder set-up and frame handling) and rv34_parser.c (LGPL-2.1-or-later).
using SharpFF.Codec.CPort;
using SharpFF.Codec.Mpeg4;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;
using static SharpFF.Codec.CPort.Lib;
using static SharpFF.Codec.CPort.MpvConst;
using static SharpFF.Codec.Real.RvTables;

namespace SharpFF.Codec.Real;

internal static partial class Rv34
{
    private static readonly RV34VLC[] IntraVlcs = new RV34VLC[5], InterVlcs = new RV34VLC[7];
    private static readonly Vlc AicTopVlc;
    private static readonly Vlc[] AicMode1Vlc = new Vlc[AicMode1VlcTabs.Length / 18], AicMode2Vlc = new Vlc[20], PtypeVlc = new Vlc[7], BtypeVlc = new Vlc[6];

    private const int CbppatSize = 1296, OtherSize = 108, CbpSize = 16, FirstSize = 864, CoeffSize = 32;

    static Rv34()
    {
        for (int i = 0; i < 5; i++)
        {
            var v = IntraVlcs[i] = new();
            for (int j = 0; j < 2; j++)
            {
                v.Cbppattern[j] = Gen(Rv34TableIntraCbppat, (i * 2 + j) * CbppatSize, CbppatSize, 4);
                v.SecondPattern[j] = Gen(Rv34TableIntraSecondpat, (i * 2 + j) * OtherSize, OtherSize, 0);
                v.ThirdPattern[j] = Gen(Rv34TableIntraThirdpat, (i * 2 + j) * OtherSize, OtherSize, 0);
                for (int k = 0; k < 4; k++) v.Cbp[j * 4 + k] = Gen(Rv34TableIntraCbp, (i * 8 + j + k * 2) * CbpSize, CbpSize, -1, Rv34CbpCode);
            }
            for (int j = 0; j < 4; j++) v.FirstPattern[j] = Gen(Rv34TableIntraFirstpat, (i * 4 + j) * FirstSize, FirstSize, 3);
            v.Coefficient = Gen(Rv34IntraCoeff, i * CoeffSize, CoeffSize, -1);
        }
        for (int i = 0; i < 7; i++)
        {
            var v = InterVlcs[i] = new();
            v.Cbppattern[0] = Gen(Rv34InterCbppat, i * CbppatSize, CbppatSize, 4);
            for (int j = 0; j < 4; j++) v.Cbp[j] = Gen(Rv34InterCbp, (i * 4 + j) * CbpSize, CbpSize, -1, Rv34CbpCode);
            for (int j = 0; j < 2; j++)
            {
                v.FirstPattern[j] = Gen(Rv34TableInterFirstpat, (i * 2 + j) * FirstSize, FirstSize, 3);
                v.SecondPattern[j] = Gen(Rv34TableInterSecondpat, (i * 2 + j) * OtherSize, OtherSize, 0);
                v.ThirdPattern[j] = Gen(Rv34TableInterThirdpat, (i * 2 + j) * OtherSize, OtherSize, 0);
            }
            v.Coefficient = Gen(Rv34InterCoeff, i * CoeffSize, CoeffSize, -1);
        }
        AicTopVlc = Pairs(Rv40AicTopVlcTab, 0, 16, 7);
        for (int i = 0; i < AicMode1Vlc.Length; i++)
            if (i % 10 != 9) AicMode1Vlc[i] = Pairs(AicMode1VlcTabs, i * 18, 9, 7);
        for (int i = 0; i < 20; i++)
        {
            var symbols = new int[81];
            var lengths = new sbyte[81];
            for (int j = 0; j < 81; j++)
            {
                int s = AicMode2VlcSyms[i * 81 + j];
                symbols[j] = s >> 4 | (s & 15) << 8;
                lengths[j] = (sbyte)AicMode2VlcBits[i * 81 + j];
            }
            AicMode2Vlc[i] = Vlc.FromLengths(9, lengths, symbols);
        }
        for (int i = 0; i < 7; i++) PtypeVlc[i] = Pairs(PtypeVlcTabs, i * PtypeVlcTabs.Length / 7, PtypeVlcTabs.Length / 14, 7);
        for (int i = 0; i < 6; i++) BtypeVlc[i] = Pairs(BtypeVlcTabs, i * BtypeVlcTabs.Length / 6, BtypeVlcTabs.Length / 12, 6);
    }

    /// <summary>rv40_init_table.</summary>
    private static Vlc Pairs(byte[] tab, int at, int n, int rootBits)
    {
        var symbols = new int[n];
        var lengths = new sbyte[n];
        for (int i = 0; i < n; i++) (symbols[i], lengths[i]) = (tab[at + 2 * i], (sbyte)tab[at + 2 * i + 1]);
        return Vlc.FromLengths(rootBits, lengths, symbols);
    }

    /// <summary>rv34_gen_vlc_ext.</summary>
    private static Vlc Gen(byte[] table, int at, int size, int moduloThree, byte[]? syms = null)
    {
        var bits = table.AsSpan(at, size);
        Span<uint> counts = stackalloc uint[17], codes = stackalloc uint[18];
        counts.Clear();
        codes.Clear();
        foreach (byte b in bits) counts[b]++;
        counts[0] = 0;
        for (int i = 0; i < 16; i++) codes[i + 1] = codes[i] + counts[i] << 1;
        var symbols = new int[size];
        var cw = new uint[size];
        for (int i = 0; i < size; i++)
        {
            cw[i] = codes[bits[i]]++;
            symbols[i] = moduloThree >= 0 ? ModuloThreeTable[i >> moduloThree] << moduloThree | i & (1 << moduloThree) - 1 : syms is null ? i : syms[i];
        }
        return Vlc.Create(9, bits, cw, symbols);
    }

    /// <summary>rv34_decoder_alloc.</summary>
    public static void Alloc(RV34DecContext r)
    {
        var s = r.S;
        int mbs = s.MbStride * s.MbHeight, all = mbs + s.MbStride + 1;
        r.IntraTypesStride = s.MbWidth * 4 + 4;
        // the entries before the first one are only looked at, never used
        r.CbpChroma = new(new byte[all], all - mbs);
        r.CbpLuma = new(new ushort[all], all - mbs);
        r.DeblockCoefs = new(new ushort[all], all - mbs);
        r.MbType = new(new int[all], all - mbs);
        r.IntraTypesHist = new sbyte[r.IntraTypesStride * 8 + 8];
        r.IntraTypes = r.IntraTypesHist + r.IntraTypesStride * 4;
        r.TmpBBlockY[0] = default;
    }

    private static void ZERO8x2(HPtr<short> mv, int stride)
    {
        mv.Span(4).Clear();
        (mv + 2 * stride).Span(4).Clear();
    }

    private static void RvLumaMc(RV34DecContext r, int avg, int size, int dxy, HPtr<byte> dst, HPtr<byte> src, int stride) => r.Rdsp.Luma(r.Rv30 != 0, avg != 0, size, dxy, dst, src, stride);
    private static void RvChromaMc(RV34DecContext r, int avg, int size, HPtr<byte> dst, HPtr<byte> src, int stride, int h, int x, int y) => Rv34Dsp.Chroma(r.Rv30 != 0, avg != 0, size, dst, src, stride, h, x, y);

    private static void Rv40AdaptiveLoopFilter(Rv34Dsp dsp, HPtr<byte> src, int stride, int dmode, int limQ1, int limP1, int alpha, int beta, int beta2, int chroma, int edge, int dir) =>
        Rv34Dsp.Adaptive(src, stride, dmode, limQ1, limP1, alpha, beta, beta2, chroma != 0, edge != 0, dir);

    private static int RvdParseSliceHeader(RV34DecContext r, BitCtx gb, SliceInfo si) => r.Rv30 != 0 ? Rv30ParseSliceHeader(r, gb, si) : Rv40ParseSliceHeader(r, gb, si);
    private static int RvdDecodeMbInfo(RV34DecContext r) => r.Rv30 != 0 ? Rv30DecodeMbInfo(r) : Rv40DecodeMbInfo(r);
    private static int RvdDecodeIntraTypes(RV34DecContext r, BitCtx gb, HPtr<sbyte> dst) => r.Rv30 != 0 ? Rv30DecodeIntraTypes(r, gb, dst) : Rv40DecodeIntraTypes(r, gb, dst);
    private static void RvdLoopFilter(RV34DecContext r, int row)
    {
        if (r.Rv30 != 0) Rv30LoopFilter(r, row);
        else Rv40LoopFilter(r, row);
    }

    public static int ParseHeader(RV34DecContext r, SliceInfo si) => RvdParseSliceHeader(r, r.Gb, si);
    /// <summary>True after the last macroblock and, as in C, for damaged slices: both end the frame.</summary>
    public static bool DecodeSlice(RV34DecContext r, int end, HPtr<byte> buf, int size) => Rv34DecodeSlice(r, end, buf, size) != 0;
    public static void LoopFilter(RV34DecContext r, int row) => RvdLoopFilter(r, row);
}

/// <summary>RealVideo 3.0 and 4.0.</summary>
internal sealed class Rv34Decoder : Decoder
{
    private readonly RV34DecContext _r;
    private readonly AvCtx _avctx = new();
    private readonly SliceInfo _si = new();
    private readonly bool _exportVectors, _exportQuantisers;
    private int _lastPts, _nextPts;
    private long _pts, _duration, _position;
    private int _size;
    private Packet? _packet;
    private PtsCorrection _ptsCorrection = new();

    public Rv34Decoder(CodecParameters par, CodecOptions options, bool rv30) : base(par, options)
    {
        var a = _avctx;
        a.CodecId = (int)par.CodecId;
        if (SetDimensions(a, par.Width, par.Height) < 0) throw SharpFFException.InvalidData($"invalid picture size {par.Width}x{par.Height}");
        a.SampleAspectRatio = par.SampleAspectRatio;
        var s = new MpvCtx(a, SetProps) { Pictures = Pictures, CodecId = a.CodecId };
        s.Er.Options = options;
        (_exportVectors, _exportQuantisers) = (SideDataExport.WantsVectors(options), SideDataExport.WantsQuantisers(options));
        var r = _r = new() { S = s, Rv30 = rv30 ? 1 : 0, OrigWidth = a.CodedWidth, OrigHeight = a.CodedHeight };
        if (rv30)
        {
            if (Par.ExtraData.Length < 2) throw SharpFFException.InvalidData("Extradata is too small.");
            r.MaxRpr = Par.ExtraData[1] & 7;
            (r.Extradata, r.ExtradataSize) = (Par.ExtraData, Par.ExtraData.Length);
            r.LumaDcQuantI = r.LumaDcQuantP = Rv30LumaDcQuant.H();
        }
        else (r.LumaDcQuantI, r.LumaDcQuantP) = (Rv40LumaDcQuant.H(), Rv40LumaDcQuant.H(32));
        Resize(a.CodedWidth, a.CodedHeight);
        Par.PixelFormat = PixelFormat.Yuv420p;
        Par.VideoDelay = 1;
    }

    private void Resize(int w, int h)
    {
        var s = _r.S;
        (s.Width, s.Height) = (w, h);
        s.Init();
        Rv34.Alloc(_r);
        (Par.Width, Par.Height, Par.SampleAspectRatio) = (_avctx.Width, _avctx.Height, _avctx.SampleAspectRatio);
    }

    private void SetProps(Frame f)
    {
        f.SampleAspectRatio = _avctx.SampleAspectRatio;
        (f.ColorRange, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ChromaLocation) = (Par.ColorRange, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace, Par.ChromaLocation);
        (f.Pts, f.Duration, f.PacketPosition, f.PacketSize) = (_pts, _duration, _position, _size);
        f.Flags = f.Flags & ~FrameFlags.Discard | PacketDiscardFlag;
        if (_packet is not null) CopySideData(f, _packet);
    }

    private void Emit(Frame src, long dts, MpvPicture? p = null)
    {
        var f = NewFrame();
        f.Ref(src);
        if (p is not null) SideDataExport.Add(f, _r.S, p, _exportVectors, _exportQuantisers);
        f.PktDts = dts;
        if ((f.Flags & FrameFlags.Discard) == 0) f.BestEffortTimestamp = _ptsCorrection.Guess(f.Pts, dts);
        Output(f);
    }

    protected override void Drain()
    {
        var s = _r.S;
        if (s.NextPic.PtrOrNull is null) return;
        Emit(s.NextPic.Ptr.F.Frame, FFConst.NoPts);
        s.Unref(s.NextPic);
    }

    protected override void ResetState()
    {
        _r.S.ReleasePictures();
        _ptsCorrection = new();
    }

    protected override void Dispose(bool disposing)
    {
        _r.S.ReleasePictures();
        base.Dispose(disposing);
    }

    private static int SliceOffset(HPtr<byte> buf, int n, int count, int size) =>
        n >= count ? size : AV_RL32(buf + (n * 8 - 4)) == 1 ? (int)AV_RL32(buf + n * 8) : (int)AV_RB32(buf + n * 8);

    private static int Distance(int a, int b) => a - b + 8192 & 0x1FFF;

    /// <summary>ff_rv34_decode_frame.</summary>
    protected override bool HandlesSkipFrame => true;

    protected override void Decode(Packet packet)
    {
        var (r, a, si) = (_r, _avctx, _si);
        var s = r.S;
        (_pts, _duration, _position, _size) = (packet.Pts, packet.Duration, packet.Position, packet.Size);
        _packet = packet;
        HPtr<byte> buf = packet.Pointer;
        int size = packet.Size;
        if (size == 0) return;
        int count = buf[0] + 1;
        var header = buf + 5;
        buf += 1 + 8 * count;
        size -= 1 + 8 * count;
        if (size < 0) throw SharpFFException.InvalidData("Slice offset is invalid");
        int offset = SliceOffset(header, 0, count, size);
        // the first slice header tells whether this frame can be decoded
        if (offset < 0 || offset > size) throw SharpFFException.InvalidData("Slice offset is invalid");
        InitGetBits8(r.Gb, buf + offset, size - offset);
        if (Rv34.ParseHeader(r, si) < 0 || si.Start != 0) throw SharpFFException.InvalidData("First slice header is incorrect");
        bool faultyB = s.LastPic.PtrOrNull is null && si.Type == AV_PICTURE_TYPE_B;
        if (Skips((PictureType)si.Type)) return;
        if (r.MbNumLeft > 0) s.Er.FrameEnd(); // the last frame was not complete
        if (s.Width != si.Width || s.Height != si.Height)
        {
            // attempt to keep the aspect during typical resolution switches
            var sar = new Rational(a.SampleAspectRatio.Num, a.SampleAspectRatio.Den);
            if (sar.Num == 0) sar = new(1, 1);
            a.SampleAspectRatio = sar * (new Rational(si.Height, si.Width) * new Rational(s.Width, s.Height));
            Check(SetDimensions(a, si.Width, si.Height), "invalid picture size");
            Resize(si.Width, si.Height);
        }
        if (faultyB) throw SharpFFException.InvalidData("Invalid decoder state: B-frame without reference data.");
        s.PictType = si.Type != 0 ? si.Type : AV_PICTURE_TYPE_I;
        s.FrameStart();
        if (r.TmpBBlockY[0].IsNull)
        {
            HPtr<byte> tmp = new byte[s.Linesize * 48];
            for (int i = 0; i < 2; i++) r.TmpBBlockY[i] = tmp + i * 16 * s.Linesize;
            for (int i = 0; i < 4; i++) r.TmpBBlockUv[i] = tmp + (32 * s.Linesize + (i >> 1) * 8 * s.Uvlinesize + (i & 1) * 16);
        }
        if (s.PictType != AV_PICTURE_TYPE_B) (_lastPts, _nextPts) = (_nextPts, si.Pts);
        else
        {
            int dist = Distance(_nextPts, _lastPts), dist0 = Distance(si.Pts, _lastPts), dist1 = Distance(_nextPts, si.Pts);
            r.ScaledWeight = 0;
            if (dist == 0) r.MvWeight1 = r.MvWeight2 = r.Weight1 = r.Weight2 = 8192;
            else
            {
                r.MvWeight1 = (dist0 << 14) / dist;
                r.MvWeight2 = (dist1 << 14) / dist;
                if (((r.MvWeight1 | r.MvWeight2) & 511) != 0) (r.Weight1, r.Weight2) = (r.MvWeight1, r.MvWeight2);
                else (r.Weight1, r.Weight2, r.ScaledWeight) = (r.MvWeight1 >> 9, r.MvWeight2 >> 9, 1);
            }
        }
        s.MbX = s.MbY = 0;

        bool last = false;
        for (int i = 0; i < count && !last; i++)
        {
            offset = SliceOffset(header, i, count, size);
            int next = SliceOffset(header, i + 1, count, size);
            if (offset < 0 || offset > next || next > size) break;
            int n = next - offset;
            r.Si.End = s.MbWidth * s.MbHeight;
            r.MbNumLeft = s.MbX + s.MbY * s.MbWidth - r.Si.Start;
            if (i + 1 < count)
            {
                int after = SliceOffset(header, i + 2, count, size);
                if (after < next || after > size) break;
                InitGetBits8(r.Gb, buf + next, size - next);
                if (Rv34.ParseHeader(r, si) < 0) n = after - offset;
                else r.Si.End = si.Start;
            }
            last = Rv34.DecodeSlice(r, r.Si.End, buf + offset, n);
        }
        if (!last) return;
        Rv34.LoopFilter(r, s.MbHeight - 1);
        s.Er.FrameEnd();
        r.MbNumLeft = 0;
        if (s.PictType == AV_PICTURE_TYPE_B) Emit(s.CurPic.Ptr.F.Frame, packet.Dts, s.CurPic.Ptr);
        else if (s.LastPic.PtrOrNull is { } l) Emit(l.F.Frame, packet.Dts, l);
    }
}

/// <summary>Only complete frames: the timestamps are restored from the ones of the frame headers.</summary>
internal sealed class Rv34Parser(bool rv30) : Parser
{
    private long _keyDts;
    private int _keyPts;

    public override bool UsesTimestamps => true;

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        frame = input;
        ParseComplete(input);
        return input.Length;
    }

    public override void Reset()
    {
        (_keyDts, _keyPts) = (0, 0);
        PictureType = PictureType.I;
    }

    public override void ParseComplete(ReadOnlySpan<byte> b)
    {
        if (b.IsEmpty || b.Length < 13 + b[0] * 8) return;
        uint hdr = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(b[(9 + b[0] * 8)..]);
        int type = (int)(hdr >> (rv30 ? 27 : 29) & 3), pts = (int)(hdr >> (rv30 ? 7 : 6) & 0x1FFF);
        if (type != 3 && Pts != FFConst.NoPts) (_keyDts, _keyPts) = (Pts, pts);
        else if (type != 3) Pts = _keyDts + (pts - _keyPts & 0x1FFF);
        else Pts = _keyDts - (_keyPts - pts & 0x1FFF);
        PictureType = type switch { 2 => PictureType.P, 3 => PictureType.B, _ => PictureType.I };
    }
}
