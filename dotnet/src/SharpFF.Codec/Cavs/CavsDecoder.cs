// Port of the frame handling of libavcodec/cavs.c and cavsdec.c (LGPL-2.1-or-later).
using System.Numerics;
using SharpFF.Codec.CPort;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;
using static SharpFF.Codec.CPort.Lib;
using static SharpFF.Codec.CPort.MpvConst;

namespace SharpFF.Codec.Cavs;

internal sealed partial class CavsCtx
{
    /// <summary>ff_get_buffer.</summary>
    public required Action<MpvFrame> GetBuffer { get; init; }
}

internal static partial class Cavs
{
    public const int INTRA_L_VERT = 0, INTRA_L_HORIZ = 1, INTRA_L_DOWN_LEFT = 3, INTRA_L_DOWN_RIGHT = 4, INTRA_L_LP_LEFT = 5, INTRA_L_LP_TOP = 6;
    public const int INTRA_C_HORIZ = 1, INTRA_C_VERT = 2, INTRA_C_PLANE = 3, INTRA_C_LP_LEFT = 4, INTRA_C_LP_TOP = 5;
    public const int CAVS_START_CODE = 0x1b0, PIC_I_START_CODE = 0x1b3;

    private static ReadOnlySpan<byte> ScanField =>
    [
        0, 8, 16, 1, 24, 32, 9, 17, 40, 48, 25, 2, 10, 56, 33, 18,
        3, 41, 49, 26, 11, 19, 4, 57, 34, 12, 42, 27, 20, 50, 35, 28,
        5, 13, 58, 43, 36, 21, 6, 29, 51, 44, 14, 22, 37, 59, 52, 30,
        45, 60, 38, 53, 46, 61, 54, 7, 62, 15, 23, 31, 39, 47, 55, 63,
    ];

    /// <summary>ff_cavs_init.</summary>
    public static CavsCtx Create(AvCtx avctx, Action<MpvFrame> getBuffer)
    {
        var h = new CavsCtx { Avctx = avctx, GetBuffer = getBuffer };
        Mpeg12Data.ZigZag[..64].CopyTo(h.PermutatedScantable);
        ScanField.CopyTo(h.PermutatedScantableField);
        h.Scantable = h.PermutatedScantable;
        foreach (var f in (ReadOnlySpan<CavsFrame>)[h.Cur, h.DPB[0], h.DPB[1]]) f.F = new();
        foreach (var r in h.Ref) r.F = new();
        h.LumaScan[1] = 8;
        h.Un[0] = new CavsVector { Dist = 1, Ref = NOT_AVAIL };
        h.Mv[7] = h.Mv[19] = h.Un[0];
        for (int i = 1; i < h.DirectDen.Length; i++) h.DirectDen[i] = (ushort)(16384 / i);
        return h;
    }

    private static int CavsInitTopLines(CavsCtx h)
    {
        int w = h.MbWidth, n = w * h.MbHeight;
        h.TopQp = new byte[w];
        h.TopMv[0] = new CavsVector[w * 2 + 1];
        h.TopMv[1] = new CavsVector[w * 2 + 1];
        h.TopPredY = new int[w * 2];
        h.TopBorderY = new byte[(w + 1) * 16];
        h.TopBorderU = new byte[w * 10];
        h.TopBorderV = new byte[w * 10];
        h.ColMv = new CavsVector[n * 4];
        h.ColTypeBase = new byte[n];
        h.TopCbp = new byte[w];
        h.TopMbType = new byte[w];
        h.TopCPredMode = new byte[w];
        return 0;
    }

    private static int CavsGetBuffer(CavsCtx h)
    {
        h.GetBuffer(h.Cur.F);
        if (h.EdgeEmuBuffer.IsNull) h.EdgeEmuBuffer = new byte[Align(Abs(h.Cur.F.Linesize[0]) + 32, 32) * 2 * 24];
        return 0;
    }

    public static void Swap(CavsFrame a, CavsFrame b) => (a.F, a.Poc, b.F, b.Poc) = (b.F, b.Poc, a.F, a.Poc);
}

/// <summary>Chinese AVS (AVS1-P2 JiZhun and AVS1-P16 Broadcasting profile).</summary>
internal sealed class CavsDecoder : Decoder
{
    private readonly AvCtx _avctx;
    private readonly CavsCtx _h;
    private PtsCorrection _pts = new();
    private Packet? _packet;
    private bool _gotKeyframe;
    private byte[] _deemulated = [];
    private uint[] _stcOffset = [];

    public CavsDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        _avctx = new AvCtx { Width = par.Width, Height = par.Height, CodedWidth = par.Width, CodedHeight = par.Height };
        _h = Cavs.Create(_avctx, GetBuffer);
        Par.PixelFormat = PixelFormat.Yuv420p;
    }

    private static void Release(MpvFrame f)
    {
        f.Frame.Unref();
        f.Data.AsSpan().Clear();
        f.Flags = 0;
    }

    private void GetBuffer(MpvFrame p)
    {
        int type = p.PictType;
        Release(p);
        var f = p.Frame;
        f.AllocVideo(PixelFormat.Yuv420p, _avctx.CodedWidth, _avctx.CodedHeight, 32, pool: Pictures);
        (f.Width, f.Height) = (_avctx.Width, _avctx.Height);
        p.Attach();
        p.PictType = type;
        Images.ImageUtil.SetProps(f, Par);
        SetTiming(f, _packet!);
    }

    protected override void ResetState()
    {
        _gotKeyframe = false;
        _pts = new();
    }

    protected override void Dispose(bool disposing)
    {
        Release(_h.Cur.F);
        foreach (var f in _h.DPB) Release(f.F);
        base.Dispose(disposing);
    }

    private void Emit(MpvFrame p, long dts)
    {
        var o = NewFrame();
        o.Ref(p.Frame);
        o.PktDts = dts;
        o.BestEffortTimestamp = _pts.Guess(o.Pts, dts);
        o.PictureType = p.PictType switch { AV_PICTURE_TYPE_I => PictureType.I, AV_PICTURE_TYPE_P => PictureType.P, _ => PictureType.B };
        o.Flags = (o.Flags & ~(FrameFlags.Interlaced | FrameFlags.TopFieldFirst)) | (FrameFlags)(p.Flags & 24);
        Output(o);
    }

    protected override void Drain()
    {
        var f = _h.DPB[0].F;
        if (_h.LowDelay != 0 || f.Data[0].IsNull) return;
        Emit(f, FFConst.NoPts);
        Release(f);
    }

    protected override void Decode(Packet packet)
    {
        _packet = packet;
        MpvFrame? output;
        try
        {
            output = DecodeFrame(packet.Pointer, packet.Size);
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            throw SharpFFException.InvalidData("damaged frame"); // C stays inside of its padding
        }
        finally
        {
            (Par.Width, Par.Height) = (_avctx.Width, _avctx.Height);
        }
        if (output is null) return;
        Emit(output, packet.Dts);
        if (output == _h.Cur.F) Release(output);
    }

    /// <summary>cavs_decode_frame; returns the frame to show.</summary>
    private MpvFrame? DecodeFrame(HPtr<byte> buf, int size)
    {
        var h = _h;
        MpvFrame? output = null;
        bool started = false;
        var data = buf.Span(size);
        h.Stc = 0;
        for (int pos = 0; ;)
        {
            int n = data[pos..].IndexOf((ReadOnlySpan<byte>)[0, 0, 1]);
            if (n < 0 || pos + n + 4 >= size) return output;
            pos += n + 4;
            int stc = 0x100 | data[pos - 1], left = size - pos;
            InitGetBits8(h.Gb, buf + pos, left);
            h.Deemulated = 0;
            switch (stc)
            {
                case Cavs.CAVS_START_CODE:
                    int ret = Cavs.DecodeSeqHeader(h);
                    if (ret == ErrPatchWelcome) throw SharpFFException.NotSupported("CAVS sequence");
                    Check(ret, "invalid sequence header");
                    break;
                case Cavs.PIC_I_START_CODE or Cavs.PIC_PB_START_CODE:
                    if (stc == Cavs.PIC_I_START_CODE && !_gotKeyframe)
                    {
                        Release(h.DPB[0].F);
                        Release(h.DPB[1].F);
                        _gotKeyframe = true;
                    }
                    if (started) throw SharpFFException.InvalidData("two pictures in a packet");
                    started = true;
                    if (!_gotKeyframe) break;
                    int len = RemovePseudoStartCodes(data[pos..]);
                    if (len > 0)
                    {
                        InitGetBits8(h.Gb, _deemulated, len);
                        h.Deemulated = 1;
                    }
                    h.Stc = stc;
                    Release(h.Cur.F);
                    Check(Cavs.DecodePic(h), "invalid picture");
                    if (h.Cur.F.PictType == AV_PICTURE_TYPE_B)
                    {
                        output = h.Cur.F;
                        break;
                    }
                    Release(h.DPB[1].F);
                    Cavs.Swap(h.Cur, h.DPB[1]);
                    Cavs.Swap(h.DPB[0], h.DPB[1]);
                    output = h.DPB[h.LowDelay == 0 ? 1 : 0].F;
                    if (output.Data[0].IsNull) output = null;
                    break;
            }
        }
    }

    private static bool AnnexAApplies(int stc) => stc <= (Cavs.SLICE_MAX_START_CODE & 0xFF) || stc is (Cavs.PIC_I_START_CODE & 0xFF) or (Cavs.PIC_PB_START_CODE & 0xFF);

    /// <summary>remove_pseudo_start_codes.</summary>
    private int RemovePseudoStartCodes(ReadOnlySpan<byte> buf)
    {
        if (buf.IndexOf((ReadOnlySpan<byte>)[0, 0, 2]) < 0) return 0;
        var none = new BitWriter(default);
        if (buf.IsEmpty || Deemulate(ref none, buf, false) == 0) return 0;
        if (_deemulated.Length < buf.Length + 64) _deemulated = new byte[buf.Length * 5 / 4 + 64];
        if (_stcOffset.Length < buf.Length / 3 + 1) _h.StcOffset = _stcOffset = new uint[buf.Length / 2 + 1];
        _h.NbStcOffset = 0;
        var pb = new BitWriter(_deemulated);
        Deemulate(ref pb, buf, true);
        pb.Flush();
        int n = pb.BytesWritten;
        _deemulated.AsSpan(n, 64).Clear();
        return n;
    }

    /// <summary>deemulate_picture; counts only unless write is set.</summary>
    private int Deemulate(ref BitWriter pb, ReadOnlySpan<byte> buf, bool write)
    {
        bool deemulated = true; // buf starts inside a picture header
        int found = 0;
        for (int pos = 0; pos < buf.Length;)
        {
            int n = buf[pos..].IndexOf((ReadOnlySpan<byte>)[0, 0, 1]);
            int end = n < 0 ? buf.Length : pos + n;
            found += Region(ref pb, buf[pos..end], deemulated, write);
            if (end == buf.Length) break;
            if (write)
            {
                _stcOffset[_h.NbStcOffset++] = (uint)(pb.Position >> 3);
                pb.Write(24, 1);
            }
            pos = end + 3;
            if (pos < buf.Length)
            {
                if (write) pb.Write(8, buf[pos]);
                deemulated = AnnexAApplies(buf[pos]);
                pos++;
            }
        }
        return found;
    }

    private static int Region(ref BitWriter pb, ReadOnlySpan<byte> buf, bool deemulated, bool write)
    {
        if (!deemulated)
        {
            if (write) foreach (byte b in buf) pb.Write(8, b);
            return 0;
        }
        // the stuffing bit is the last set bit of the region
        int stuffing = buf.LastIndexOfAnyExcept((byte)0), size = stuffing >= 0 ? stuffing : buf.Length, found = 0;
        for (int i = 0; i < size; i++)
        {
            if (i + 2 < size && buf[i] == 0 && buf[i + 1] == 0 && buf[i + 2] == 2)
            {
                if (write) pb.Write(22, 0); // drop the two low bits of the 02
                found++;
                i += 2;
            }
            else if (write) pb.Write(8, buf[i]);
        }
        if (write)
        {
            if (stuffing >= 0)
            {
                int n = BitOperations.TrailingZeroCount(buf[stuffing]) + 1;
                if (n < 8) pb.Write(8 - n, (uint)buf[stuffing] >> n);
                pb.Write(1, 1);
            }
            pb.AlignToByte();
        }
        return found;
    }
}
