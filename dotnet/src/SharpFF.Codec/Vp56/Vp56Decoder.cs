// Port of the frame handling of libavcodec/vp56.c, vp5.c and vp6.c and of ff_huff_build_tree in huffman.c (LGPL-2.1-or-later).
using SharpFF.Codec.CPort;
using SharpFF.Util;
using static SharpFF.Codec.CPort.Lib;
using static SharpFF.Codec.CPort.MpvConst;

namespace SharpFF.Codec.Vp56;

internal sealed partial class Vp56Ctx
{
    public const int HuffBits = 11;
    /// <summary>Lookup tables of the VP6 huffman mode: DC values, runs, AC values. Entries are length &lt;&lt; 8 | symbol.</summary>
    public readonly ushort[][] Huff = new ushort[4 + 24][];
}

internal static partial class Vp56
{
    private static readonly byte[] s_vp5CoordDiv = [2, 2, 2, 2, 4, 4], s_vp6CoordDiv = [4, 4, 4, 4, 8, 8];

    private static void DispatchVectorAdjustment(Vp56Ctx s, Ptr<VP56mv> v)
    {
        if (s.IsVp5 != 0) Vp5ParseVectorAdjustment(s, v);
        else Vp6ParseVectorAdjustment(s, v);
    }
    private static int DispatchCoeff(Vp56Ctx s) => s.IsVp5 != 0 ? Vp5ParseCoeff(s) : s.HuffCoeff != 0 ? Vp6ParseCoeffHuffman(s) : Vp6ParseCoeff(s);
    private static void DispatchDefaultModels(Vp56Ctx s)
    {
        if (s.IsVp5 != 0) Vp5DefaultModelsInit(s);
        else Vp6DefaultModelsInit(s);
    }
    private static void DispatchVectorModels(Vp56Ctx s)
    {
        if (s.IsVp5 != 0) Vp5ParseVectorModels(s);
        else Vp6ParseVectorModels(s);
    }
    private static int DispatchCoeffModels(Vp56Ctx s) => s.IsVp5 != 0 ? Vp5ParseCoeffModels(s) : Vp6ParseCoeffModels(s);

    /// <summary>ff_vp56_init_context.</summary>
    public static Vp56Ctx Create(AvCtx avctx, bool vp5, bool flip)
    {
        var s = new Vp56Ctx { Avctx = avctx, IsVp5 = vp5 ? 1 : 0, Quantizer = -1, DeblockFiltering = vp5 ? 1 : 0, Vp56CoordDiv = vp5 ? s_vp5CoordDiv : s_vp6CoordDiv };
        for (int i = 0; i < 64; i++)
        {
            int z = MpegVideo.Mpeg12Data.ZigZag[i];
            s.IdctScantable[i] = (byte)(z >> 3 | (z & 7) << 3);
        }
        for (int i = 0; i < 4; i++) s.Frames[i] = new();
        (s.Flip, s.Frbi, s.Srbi) = flip ? (-1, 2, 0) : (1, 0, 2);
        return s;
    }

    public static int Header(Vp56Ctx s, HPtr<byte> buf, int size) => s.IsVp5 != 0 ? Vp5ParseHeader(s, buf, size) : Vp6ParseHeader(s, buf, size);
    public static int SizeChanged(Vp56Ctx s) => Vp56SizeChanged(s);
    public static void DecodeMbs(Vp56Ctx s, bool alpha) => Vp56DecodeMbs(s, alpha ? 1 : 0);

    private struct Node
    {
        public int Sym, N0;
        public uint Count;
    }

    /// <summary>vp6_build_huff_tree with ff_huff_build_tree(FF_HUFFMAN_FLAG_HNODE_FIRST); the code lengths are at most size - 1.</summary>
    private static int Vp6Huff(Vp56Ctx s, HPtr<byte> model, HPtr<byte> map, int size, int idx)
    {
        Span<Node> nodes = stackalloc Node[2 * 12 + 1];
        Span<uint> inner = stackalloc uint[12];
        nodes.Clear();
        // the counts of the inner nodes are stored behind the leaves
        inner[0] = 256;
        for (int i = 0; i < size - 1; i++)
        {
            uint n = i == 0 ? 256 : nodes[size + i].Count;
            uint a = n * model[i] >> 8, b = n * (uint)(255 - model[i]) >> 8;
            nodes[map[2 * i]].Count = a == 0 ? 1 : a;
            nodes[map[2 * i + 1]].Count = b == 0 ? 1 : b;
        }
        for (int i = 0; i < size; i++) (nodes[i].Sym, nodes[i].N0) = (i, -2);
        for (int i = 1; i < size; i++)
        {
            var n = nodes[i];
            int j = i;
            for (; j > 0 && (int)(nodes[j - 1].Count - n.Count) * 16 + (n.Sym - nodes[j - 1].Sym) > 0; j--) nodes[j] = nodes[j - 1];
            nodes[j] = n;
        }
        int cur = size;
        nodes[size * 2 - 1].Count = 0;
        for (int i = 0; i < size * 2 - 1; i += 2)
        {
            uint count = nodes[i].Count + nodes[i + 1].Count;
            int j = cur;
            for (; j > i + 2; j--)
            {
                if (count > nodes[j - 1].Count) break;
                nodes[j] = nodes[j - 1];
            }
            nodes[j] = new Node { Sym = -1, Count = count, N0 = i };
            cur++;
        }
        var t = s.Huff[idx] ??= new ushort[1 << Vp56Ctx.HuffBits];
        Fill(nodes, size * 2 - 2, 0, 0, t);
        return 0;
    }

    private static void Fill(ReadOnlySpan<Node> nodes, int node, int length, int code, ushort[] table)
    {
        var n = nodes[node];
        if (n.Sym >= 0)
        {
            int free = Vp56Ctx.HuffBits - length;
            table.AsSpan(code << free, 1 << free).Fill((ushort)(length << 8 | n.Sym));
            return;
        }
        Fill(nodes, n.N0, length + 1, code * 2, table);
        Fill(nodes, n.N0 + 1, length + 1, code * 2 + 1, table);
    }

    private static int Vp6Sym(Vp56Ctx s, int idx)
    {
        int e = s.Huff[idx][s.Gb.Cache(s.Gb.Index) >> 32 - Vp56Ctx.HuffBits];
        s.Gb.Advance(s.Gb.Index + (e >> 8));
        return e & 255;
    }
}

/// <summary>On2 VP5, VP6 and the Flash versions of VP6 without and with alpha channel.</summary>
internal sealed class Vp56Decoder : Decoder
{
    private const int Current = Vp56.VP56_FRAME_CURRENT, Previous = Vp56.VP56_FRAME_PREVIOUS, Golden = Vp56.VP56_FRAME_GOLDEN;
    private readonly AvCtx _avctx;
    private readonly Vp56Ctx _s;
    private readonly bool _hasAlpha;

    public Vp56Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        _hasAlpha = par.CodecId == CodecId.Vp6a;
        _avctx = new AvCtx { SkipLoopFilter = options.Discard("skip_loop_filter"), Width = par.Width, Height = par.Height, CodedWidth = par.Width, CodedHeight = par.Height, Extradata = par.ExtraData };
        bool vp5 = par.CodecId == CodecId.Vp5, flip = vp5 || par.CodecId == CodecId.Vp6;
        _s = Vp56.Create(_avctx, vp5, flip);
        if (_hasAlpha) _s.AlphaContext = Vp56.Create(_avctx, false, false);
        _s.NoConcealment = options.ErrorConcealment == 0;
        Par.PixelFormat = _hasAlpha ? PixelFormat.Yuva420p : PixelFormat.Yuv420p;
    }

    private static void Release(MpvFrame f)
    {
        f.Frame.Unref();
        f.Data.AsSpan().Clear();
        f.Flags = 0;
    }

    private static void Replace(MpvFrame d, MpvFrame s)
    {
        d.Frame.Ref(s.Frame);
        d.Attach();
        d.Flags = s.Flags;
    }

    private static void ReleaseAll(Vp56Ctx? s)
    {
        if (s is null) return;
        foreach (var f in s.Frames) Release(f);
    }

    protected override void Dispose(bool disposing)
    {
        ReleaseAll(_s);
        ReleaseAll(_s.AlphaContext);
        base.Dispose(disposing);
    }

    protected override void Decode(Packet packet)
    {
        try
        {
            DecodeFrame(packet);
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            throw SharpFFException.InvalidData("damaged frame"); // vectors that make C read or write outside of the frame
        }
        finally
        {
            (Par.Width, Par.Height) = (_avctx.Width, _avctx.Height);
        }
    }

    /// <summary>The part of ff_vp56_decode_mbs behind the macroblocks.</summary>
    private static void Finish(Vp56Ctx s)
    {
        var p = s.Frames[Current];
        if ((p.Flags & AV_FRAME_FLAG_KEY) != 0 || s.GoldenFrame != 0) Replace(s.Frames[Golden], p);
        Release(s.Frames[Previous]);
        (s.Frames[Current], s.Frames[Previous]) = (s.Frames[Previous], p);
    }

    /// <summary>ff_vp56_decode_frame.</summary>
    private void DecodeFrame(Packet packet)
    {
        var (s, avctx, p) = (_s, _avctx, _s.Frames[Current]);
        HPtr<byte> buf = packet.Pointer;
        int size = packet.Size, alphaOffset = size;
        if (size == 0) return;
        if (_hasAlpha)
        {
            if (size < 3) throw SharpFFException.InvalidData("packet too small");
            alphaOffset = buf[0] << 16 | buf[1] << 8 | buf[2];
            buf += 3;
            size -= 3;
            if (size < alphaOffset) throw SharpFFException.InvalidData("invalid alpha offset");
        }
        int res = Vp56.Header(s, buf, alphaOffset);
        Check(res, "invalid frame header");
        bool changed = res == Vp56.VP56_SIZE_CHANGE;
        if (changed)
        {
            ReleaseAll(s);
            ReleaseAll(s.AlphaContext);
            p.Flags |= AV_FRAME_FLAG_KEY;
        }
        if (!p.Data[0].IsNull)
        {
            // left over from a failed frame: ff_get_buffer refuses to overwrite it
            Release(p);
            if (changed) SetDimensions(avctx, 0, 0);
            throw SharpFFException.InvalidData("frame buffer in use");
        }
        var f = p.Frame;
        int flags = p.Flags;
        f.AllocVideo(Par.PixelFormat, Math.Max(avctx.Width, avctx.CodedWidth), Math.Max(avctx.Height, avctx.CodedHeight), 32, pool: Pictures);
        (f.Width, f.Height) = (avctx.Width, avctx.Height);
        p.Attach();
        p.Flags = flags;
        f.SampleAspectRatio = Par.SampleAspectRatio;
        (f.ColorRange, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ChromaLocation) = (Par.ColorRange, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace, Par.ChromaLocation);
        SetTiming(f, packet);
        if (_hasAlpha) Replace(s.AlphaContext!.Frames[Current], p);
        if (changed && Vp56.SizeChanged(s) < 0)
        {
            Release(p);
            SetDimensions(avctx, 0, 0);
            throw SharpFFException.InvalidData("picture too big");
        }
        if (_hasAlpha)
        {
            var (w, h, cw, ch) = (avctx.Width, avctx.Height, avctx.CodedWidth, avctx.CodedHeight);
            res = Vp56.Header(s.AlphaContext!, buf + alphaOffset, size - alphaOffset);
            if (res != 0)
            {
                if (res == Vp56.VP56_SIZE_CHANGE) (avctx.Width, avctx.Height, avctx.CodedWidth, avctx.CodedHeight) = (w, h, cw, ch);
                Release(p);
                throw SharpFFException.InvalidData("invalid alpha header");
            }
        }
        s.DiscardFrame = 0;
        Decode(s, false);
        if (_hasAlpha) Decode(s.AlphaContext!, true);
        if (s.DiscardFrame != 0) throw SharpFFException.InvalidData("damaged frame");
        var o = NewFrame();
        o.Ref(p.Frame);
        o.IsKey = (p.Flags & AV_FRAME_FLAG_KEY) != 0;
        if ((p.Flags & AV_FRAME_FLAG_INTERLACED) != 0) o.Flags |= FrameFlags.Interlaced;
        o.PictureType = o.IsKey ? PictureType.I : PictureType.P;
        Output(o);
    }

    private static void Decode(Vp56Ctx s, bool alpha)
    {
        s.DiscardFrame = 0;
        Vp56.DecodeMbs(s, alpha);
        if (s.DiscardFrame == 0) Finish(s);
    }
}
