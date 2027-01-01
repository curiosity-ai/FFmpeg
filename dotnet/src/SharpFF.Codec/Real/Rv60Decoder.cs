// Port of libavcodec/rv60dec.c, frame handling (LGPL-2.1-or-later).
using SharpFF.Codec.CPort;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;
using static SharpFF.Codec.CPort.Lib;
using static SharpFF.Codec.CPort.MpvConst;

namespace SharpFF.Codec.Real;

internal sealed partial class Slice
{
    public HPtr<byte> Data;
    public int DataSize;
}

internal static partial class Rv60
{
    private static readonly Vlc[] s_cbp = new Vlc[7 * 4 * 4];
    private static readonly CoeffVLCs[] s_intra = Coefficients(Rv60Lens.Intra, 5), s_inter = Coefficients(Rv60Lens.Inter, 7);

    static Rv60()
    {
        for (int i = 0; i < 7; i++)
            for (int k = 0; k < 4; k++)
            {
                s_cbp[i * 16 + k] = Gen(Rv60Lens.Cbp8.Slice((i * 4 + k) * 64, 64));
                for (int j = 0; j < 3; j++) s_cbp[i * 16 + (j + 1) * 4 + k] = Gen(Rv60Lens.Cbp16.Slice(((i * 3 + j) * 4 + k) * 64, 64));
            }
    }

    private static CoeffVLCs[] Coefficients(ReadOnlySpan<byte> lens, int count)
    {
        var r = new CoeffVLCs[count];
        for (int i = 0; i < count; i++)
        {
            var v = r[i] = new CoeffVLCs();
            var l = lens.Slice(i * 2192, 2192);
            for (int j = 0; j < 2; j++)
            {
                v.L0[j] = Gen(l.Slice(j * 864, 864));
                v.L12[j] = Gen(l.Slice(1728 + j * 108, 108));
                v.L3[j] = Gen(l.Slice(1944 + j * 108, 108));
            }
            v.Esc = Gen(l.Slice(2160, 32));
        }
        return r;
    }

    /// <summary>gen_vlc.</summary>
    private static Vlc Gen(ReadOnlySpan<byte> bits)
    {
        Span<uint> counts = stackalloc uint[17], codes = stackalloc uint[18];
        counts.Clear();
        codes.Clear();
        foreach (byte b in bits) counts[b]++;
        counts[0] = 0;
        for (int i = 0; i < 17; i++) codes[i + 1] = codes[i] + counts[i] << 1;
        var symbols = new int[bits.Length];
        var cw = new uint[bits.Length];
        for (int i = 0; i < bits.Length; i++) (cw[i], symbols[i]) = (codes[bits[i]]++, i);
        return Vlc.Create(9, bits, cw, symbols);
    }

    private static Vlc CbpVlc(int set, int j, int k) => s_cbp[set * 16 + j * 4 + k];
    private static CoeffVLCs CoeffVlcs(int intra, int set) => (intra != 0 ? s_intra : s_inter)[set];
    private static void Sort3(HPtr<int> l) => l.Span(3).Sort();
    private static int MviEq(MVInfo a, MVInfo b) => a.Mvref == b.Mvref && a.FMv.X == b.FMv.X && a.FMv.Y == b.FMv.Y && a.BMv.X == b.BMv.X && a.BMv.Y == b.BMv.Y ? 1 : 0;
    private static void EmuEdge(HPtr<byte> dst, HPtr<byte> src, int ds, int ss, int bw, int bh, int x, int y, int w, int h) => EmulatedEdgeMc(dst, src, ds, ss, bw, bh, x, y, w, h);

    public static int Header(RV60Context s, BitCtx gb, int[] size) => ReadFrameHeader(s, gb, size, size.H(1));
    public static int SliceSizes(RV60Context s, BitCtx gb) => ReadSliceSizes(s, gb);

    /// <summary>decode_slice.</summary>
    public static void DecodeSlice(RV60Context s, BitCtx gb, MpvFrame frame, int cuY)
    {
        var thread = s.Thread;
        InitGetBits8(gb, s.Slice[cuY].Data, s.Slice[cuY].DataSize);
        for (int x = 0; x < s.CuWidth; x++)
        {
            int qp = s.Qp + ReadQpOffset(gb, s.QpOffType);
            if (qp is < 0 or >= 64) return;
            int selQp = CalcSelQp(s.Osvquant, qp);
            thread.CodedBlk.AsSpan().Clear();
            thread.CuSplitPos = 0;
            if (DecodeCuR(s, frame, thread, gb, x << 6, cuY << 6, 6, qp, selQp) < 0) return;
            if (s.Deblock == 0) continue;
            thread.CuSplitPos = 0;
            DeblockCuR(s, frame, thread, x << 6, cuY << 6, 6, qp);
        }
    }
}

/// <summary>RealVideo 6.0 (RealMedia HD).</summary>
internal sealed class Rv60Decoder : Decoder
{
    private const int Cur = 0, Last = 1, Next = 2;
    private readonly RV60Context _s = new();
    private readonly BitCtx _gb = new();
    private readonly AvCtx _avctx = new();
    private readonly long[] _refPts = new long[2];
    private readonly uint[] _refTs = new uint[2];
    private readonly int[] _size = new int[2];
    private ulong _tsScale;
    private PtsCorrection _ptsCorrection = new();

    public Rv60Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        (_avctx.Width, _avctx.Height) = (par.Width, par.Height);
        Par.PixelFormat = PixelFormat.Yuv420p;
        for (int i = 0; i < 3; i++) _s.LastFrame[i] = new();
        var t = _s.Thread = new();
        for (int i = 0; i < 3; i++)
        {
            t.AvgData[i] = t.AvgBuffer.H(i == 0 ? 0 : 3072 + 1024 * i);
            t.AvgLinesize[i] = i == 0 ? 64 : 32;
        }
    }

    private static void Release(MpvFrame f)
    {
        f.Frame.Unref();
        f.Data.AsSpan().Clear();
    }

    private void ReleaseAll()
    {
        foreach (var f in _s.LastFrame) Release(f);
    }

    protected override void ResetState()
    {
        ReleaseAll();
        _ptsCorrection = new();
    }

    protected override void Dispose(bool disposing)
    {
        ReleaseAll();
        base.Dispose(disposing);
    }

    private void Emit(MpvFrame src, long dts, long? pts = null)
    {
        var f = NewFrame();
        f.Ref(src.Frame);
        if (pts is { } p) f.Pts = p;
        f.PktDts = dts;
        if ((f.Flags & FrameFlags.Discard) == 0) f.BestEffortTimestamp = _ptsCorrection.Guess(f.Pts, dts);
        Output(f);
    }

    protected override void Drain()
    {
        var f = _s.LastFrame[Next];
        if (f.Data[0].IsNull) return;
        Emit(f, FFConst.NoPts);
        Release(f);
    }

    /// <summary>update_dimensions_clear_info.</summary>
    private void UpdateDimensions(int width, int height)
    {
        var (s, a) = (_s, _avctx);
        if (width != a.Width || height != a.Height)
        {
            ReleaseAll();
            Check(SetDimensions(a, width, height), "invalid picture size");
            (Par.Width, Par.Height) = (width, height);
        }
        (s.Awidth, s.Aheight) = (width + 15 & ~15, height + 15 & ~15);
        (s.CuWidth, s.CuHeight) = (width + 63 >> 6, height + 63 >> 6);
        (s.PuStride, s.BlkStride) = (s.CuWidth << 3, s.CuWidth << 4);
        if (s.Slice.Length < s.CuHeight)
        {
            s.Slice = new Slice[s.CuHeight];
            for (int i = 0; i < s.Slice.Length; i++) s.Slice[i] = new();
        }
        int pus = s.PuStride * (s.CuHeight << 3), blocks = s.BlkStride * (s.CuHeight << 4);
        if (s.PuInfo.IsNull || s.PuInfo.A!.Length != pus || s.BlkInfo.A!.Length != blocks) (s.PuInfo, s.BlkInfo) = (new PUInfo[pus], new BlockInfo[blocks]);
        else
        {
            s.PuInfo.A.AsSpan().Clear();
            s.BlkInfo.A.AsSpan().Clear();
        }
        if (s.Deblock == 0) return;
        s.DblkStride = s.Awidth >> 2;
        int size = s.DblkStride * (s.Aheight >> 2);
        if (s.TopStr.IsNull || s.TopStr.A!.Length != size) (s.TopStr, s.LeftStr) = (new byte[size], new byte[size]);
        else
        {
            s.TopStr.A.AsSpan().Clear();
            s.LeftStr.A.AsSpan().Clear();
        }
    }

    private void Swap(int a, int b) => (_s.LastFrame[a], _s.LastFrame[b]) = (_s.LastFrame[b], _s.LastFrame[a]);

    protected override bool HandlesSkipFrame => true;

    /// <summary>rv60_decode_frame.</summary>
    protected override void Decode(Packet packet)
    {
        var (s, gb) = (_s, _gb);
        HPtr<byte> data = packet.Pointer;
        int size = packet.Size;
        if (size == 0) return;
        int headerSize = data[0] * 8 + 9;
        if (size < 9 || size < headerSize) throw SharpFFException.InvalidData("packet too small");
        data += headerSize;
        size -= headerSize;
        InitGetBits8(gb, data, size);
        Check(Rv60.Header(s, gb, _size), "invalid frame header");
        var (width, height) = (_size[0], _size[1]);
        if (Skips((PictureType)s.PictType)) return;
        bool b = s.PictType == AV_PICTURE_TYPE_B;
        if (!b) Swap(Next, Last);
        if (s.PictType != AV_PICTURE_TYPE_I && s.LastFrame[Last].Data[0].IsNull || b && s.LastFrame[Next].Data[0].IsNull) throw SharpFFException.InvalidData("missing reference frame");
        UpdateDimensions(width, height);
        var cur = s.LastFrame[Cur];
        if (cur.Data[0].IsNull)
        {
            var f = cur.Frame;
            f.AllocVideo(PixelFormat.Yuv420p, s.Awidth, s.Aheight, pool: Pictures);
            (f.Width, f.Height) = (width, height);
            cur.Attach();
        }
        var fr = cur.Frame;
        fr.PictureType = (PictureType)s.PictType;
        fr.IsKey = s.PictType == AV_PICTURE_TYPE_I;
        fr.SampleAspectRatio = Par.SampleAspectRatio;
        (fr.ColorRange, fr.ColorPrimaries, fr.ColorTransfer, fr.ColorSpace, fr.ChromaLocation) = (Par.ColorRange, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace, Par.ChromaLocation);
        (fr.Pts, fr.Duration, fr.PacketPosition, fr.PacketSize) = (packet.Pts, packet.Duration, packet.Position, packet.Size);
        fr.Flags = fr.Flags & ~FrameFlags.Discard | PacketDiscardFlag;
        CopySideData(fr, packet);

        Check(Rv60.SliceSizes(s, gb), "invalid slice sizes");
        int ofs = GetBitsCount(gb) / 8;
        for (int i = 0; i < s.CuHeight; i++)
        {
            var sl = s.Slice[i];
            if (ofs >= size || sl.Size > int.MaxValue - ofs) throw SharpFFException.InvalidData("invalid slice size");
            sl.Data = data + ofs;
            sl.DataSize = Math.Min(sl.Size, size - ofs);
            ofs += sl.Size;
        }
        for (int i = 0; i < s.CuHeight; i++) Rv60.DecodeSlice(s, gb, cur, i);

        if (b)
        {
            Emit(cur, packet.Dts, (long)((ulong)_refPts[0] + ((uint)s.Ts - _refTs[0]) * _tsScale));
            Release(cur);
            return;
        }
        if (!s.LastFrame[Last].Data[0].IsNull) Emit(s.LastFrame[Last], packet.Dts);
        Release(s.LastFrame[Next]);
        Swap(Cur, Next);
        (_refPts[0], _refPts[1]) = (_refPts[1], packet.Pts);
        (_refTs[0], _refTs[1]) = (_refTs[1], (uint)s.Ts);
        if ((ulong)_refPts[1] > (ulong)_refPts[0] && _refTs[1] > _refTs[0]) _tsScale = ((ulong)_refPts[1] - (ulong)_refPts[0]) / (_refTs[1] - _refTs[0]);
    }
}
