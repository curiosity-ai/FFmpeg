// Port of libavcodec/snowenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.LosslessVideo;
using SharpFF.Codec.MpegEncode;
using SharpFF.Util;

namespace SharpFF.Codec.Snow;

/// <summary>Snow wavelet encoder; motion estimation and rate control come from the mpegvideo encoder, as in C.</summary>
internal sealed partial class SnowEncoder : MpvEnc
{
    public static readonly PixelFormat[] Formats = [PixelFormat.Yuv420p, PixelFormat.Yuv410p, PixelFormat.Yuv444p, PixelFormat.Gray];
    private const int ExtraBits = 4, Edge = 16;

    private readonly SnowContext _s;
    private readonly bool _iterative, _memcOnly, _noBitstream, _pass1Rc;
    private readonly int _pred, _iterDia;
    private readonly EncPic[] _last;
    private EncPic _cur;
    private readonly EncPic _in;
    private readonly bool _gray;

    private int _lambda, _lambda2, _frameNumber;
    private readonly byte[] _out;
    private RacEncoder _c;
    private readonly int[] _dwt, _dwtTemp, _runs;
    private readonly byte[] _headerBak = new byte[32], _blockBak, _meState;
    // buffers of the trial codings of one block, per tree level
    private readonly byte[][] _pBuf = [new byte[1024], new byte[1024]], _iBuf = [new byte[1024], new byte[1024]], _pState, _iState;
    private readonly long[] _errors = new long[4];

    public SnowEncoder(CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o)
    {
        int w = par.Width, h = par.Height;
        if (w <= 0 || h <= 0 || (long)w * h > int.MaxValue / 16) throw Invalid("dimensions not set");
        _pred = Reader.Int("pred", 0, 0, 1, ("dwt97", 0), ("dwt53", 1));
        _memcOnly = Reader.Bool("memc_only");
        _noBitstream = Reader.Bool("no_bitstream");
        _iterDia = Reader.Int("iterative_dia_size", 0, 0);
        _iterative = Opt.MotionEst == 3;
        if (_pred == 0 && Has(Flag.QScale) && Opt.GlobalQuality == 0) throw Invalid("The 9/7 wavelet is incompatible with lossless mode.");
        foreach (int cmp in (ReadOnlySpan<int>)[Opt.MeCmp, Opt.SubCmp, Opt.MbCmp])
        {
            // the others crash in C: Snow does not set up a DCT
            if ((cmp & 0xFF) is Cmp.Dct or Cmp.Psnr or Cmp.Bit or Cmp.Rd or Cmp.DctMax or Cmp.Dct264) throw SharpFFException.NotSupported("snow: comparison functions that need a DCT");
            if ((cmp & Cmp.Chroma) != 0 && (Has(Flag.Mv4) || par.PixelFormat != PixelFormat.Yuv420p)) throw SharpFFException.NotSupported("snow: chroma motion estimation with these options");
        }
        if (Opt.LastPred != 0) throw SharpFFException.NotSupported("snow: last_pred");
        _s = new(w, h) { DecompositionType = _pred, MvScale = Has(Flag.QPel) ? 2 : 4, BlockMaxDepth = Has(Flag.Mv4) ? 1 : 0 };
        _s.AllocBlocks();
        foreach (var p in _s.Planes)
        {
            (p.DiagMc, p.FastMc, p.HTaps) = (true, true, 6);
            (p.HCoeff[0], p.HCoeff[1], p.HCoeff[2]) = (40, -10, 2);
        }
        _s.MaxRef = Math.Clamp(Reader.Int("refs", 1), 1, SnowContext.MaxRefFrames);
        _gray = par.PixelFormat == PixelFormat.Gray;
        _s.NbPlanes = _gray ? 1 : 3;
        _s.ColorSpaceType = _gray ? 1 : 0;
        _s.HShift = _s.VShift = par.PixelFormat switch { PixelFormat.Yuv420p => 1, PixelFormat.Yuv410p => 2, _ => 0 };

        var m = Main;
        (m.Width, m.Height, m.ChromaXShift, m.ChromaYShift) = (w, h, _s.HShift, _s.VShift);
        m.Line = _s.BWidth * 16 + 2 * EncPic.Edge;
        m.UvLine = m.Line >> _s.HShift;
        m.Scratch = new byte[m.Line * 72 + 64];
        m.PictType = PictureType.P;
        InitSnow();
        _pass1Rc = !Has(Flag.QScale | Flag.Pass2);

        _last = new EncPic[SnowContext.MaxRefFrames];
        for (int i = 0; i < _s.MaxRef; i++) _last[i] = NewPicture();
        _cur = NewPicture();
        _in = NewPicture();
        _dwt = new int[w * h];
        _dwtTemp = new int[w + SnowDwt.TempPadding];
        _runs = new int[((w + 1) >> 1) * ((h + 1) >> 1) + 1];
        _out = new byte[_s.BWidth * _s.BHeight * 16 * 16 * 3 + 16384];
        int states = _s.BlockState.Length;
        (_blockBak, _meState, _pState, _iState) = (new byte[states], new byte[states], [new byte[states], new byte[states]], [new byte[states], new byte[states]]);
        InitIterative();
        Par.BitRate = Opt.BitRate;
    }

    protected override MpvEnc NewInstance(CodecParameters par, Rational timeBase, CodecOptions options) => new SnowEncoder(par, timeBase, options);
    protected override void Setup() { }
    protected override void EncodePictureHeader() { }
    public override void EncodeMacroblock(MpvContext s, int motionX, int motionY) { }
    protected override void Drain() { }

    private EncPic NewPicture()
    {
        var m = Main;
        int e = EncPic.Edge, y = m.Line * (_s.BHeight * 16 + 2 * e), ce = e >> _s.VShift, c = _gray ? 0 : m.UvLine * ((_s.BHeight * 16 >> _s.VShift) + 2 * ce), cx = e >> _s.HShift;
        return new() { B = new byte[y + 2 * c + 64], Line = m.Line, UvLine = m.UvLine, O0 = e * m.Line + e, O1 = y + ce * m.UvLine + cx, O2 = y + c + ce * m.UvLine + cx, Pts = FFConst.NoPts };
    }

    private int PlaneW(int p) => p == 0 ? _s.Width : (_s.Width + (1 << _s.HShift) - 1) >> _s.HShift;
    private int PlaneH(int p) => p == 0 ? _s.Height : (_s.Height + (1 << _s.VShift) - 1) >> _s.VShift;

    private void DrawPicture(EncPic p)
    {
        for (int i = 0; i < _s.NbPlanes; i++)
        {
            int hs = i != 0 ? _s.HShift : 0, vs = i != 0 ? _s.VShift : 0, w = PlaneW(i), h = PlaneH(i);
            // C draws 16 pixels; more are only read when the size is no multiple of 16, where C reads undefined samples
            int pw = Edge >> hs, ph = Edge >> vs;
            pw = Math.Max(pw, (_s.BWidth * 16 + Edge >> hs) - w);
            ph = Math.Max(ph, (_s.BHeight * 16 + Edge >> vs) - h);
            DrawEdges(p.B, p.Plane(i), p.Stride(i), w, h, Math.Min(pw, EncPic.Edge >> hs), Math.Min(ph, EncPic.Edge >> vs), true);
        }
    }

    // ---------------------------------------------------------------- symbols

    private void Put(ref byte state, bool bit) => _c.Put(ref state, bit, _out, in RacTables.Default.T);
    private void PutSymbol(Span<byte> state, int v, bool signed) => PutSymbol(ref _c, _out, state, v, signed);

    /// <summary>put_symbol, which is the one of FFV1.</summary>
    private static void PutSymbol(ref RacEncoder c, byte[] buf, Span<byte> st, int v, bool signed)
    {
        st = st[..32];
        ref readonly var t = ref RacTables.Default.T;
        c.PutSymbolInline(st, v, signed, buf, in t);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PutSymbol2(ref RacEncoder c, Span<byte> buf, Span<byte> st, int v, int log2, ref readonly RacTransitions t)
    {
        st = st[..32];
        int r = log2 >= 0 ? 1 << log2 : 1;
        while (v >= r)
        {
            c.Put(ref st[(4 + log2) & 31], true, buf, in t);
            v -= r;
            log2++;
            if (log2 > 0) r += r;
        }
        c.Put(ref st[(4 + log2) & 31], false, buf, in t);
        for (int i = log2 - 1; i >= 0; i--) c.Put(ref st[(31 - i) & 31], ((v >> i) & 1) != 0, buf, in t);
    }

    // ---------------------------------------------------------------- blocks

    private static int PixSum(byte[] b, int o, int stride, int w, int h)
    {
        int s = 0;
        for (int y = 0; y < h; y++)
            foreach (byte v in b.AsSpan(o + y * stride, w)) s += v;
        return s;
    }

    private static int PixNorm(byte[] b, int o, int stride, int w)
    {
        int s = 0;
        for (int y = 0; y < w; y++)
            foreach (byte v in b.AsSpan(o + y * stride, w)) s += v * v;
        return s;
    }

    private static int Log2(int v) => MathUtil.Log2((uint)v);
    private static Vec Mv(in BlockNode b) => new(b.Mx, b.My);

    /// <summary>encode_q_branch: motion search and coding of a block.</summary>
    private int EncodeBranch(int level, int x, int y)
    {
        var s = _s;
        var n = s.GetNeighbours(level, x, y);
        BlockNode left = n.Left, top = n.Top, tr = n.Tr;
        int pl = left.C0, pcb = left.C1, pcr = left.C2;
        if (s.KeyFrame)
        {
            s.SetBlocks(level, x, y, pl, pcb, pcr, 0, 0, 0, BlockNode.Intra);
            return 0;
        }
        int w = s.BWidth << s.BlockMaxDepth, h = s.BHeight << s.BlockMaxDepth, rem = s.BlockMaxDepth - level, index = (x + y * w) << rem, bw = 16 >> level;
        int trx = (x + 1) << rem, tryy = (y + 1) << rem, px = x * bw, py = y * bw;
        int rc = Log2(2 * left.Ref) + Log2(2 * top.Ref), mxc = Log2(2 * Math.Abs(left.Mx - top.Mx)), myc = Log2(2 * Math.Abs(left.My - top.My));
        int sc = 2 * left.Level + 2 * top.Level + n.Tl.Level + tr.Level, types = 1 + left.Type + top.Type;
        var m = Main;
        // sic: these are not the blocks beyond a block that is larger than one node
        ref var right = ref (trx < w ? ref s.Block[index + 1] : ref SnowContext.Null);
        ref var bottom = ref (tryy < h ? ref s.Block[index + w] : ref SnowContext.Null);
        m.SnowBegin(px, py, bw, s.BWidth * 16, s.BHeight * 16, Mv(left), Mv(top), Mv(tr), Mv(s.Block[index]), Mv(right), Mv(bottom));
        int score = int.MaxValue, best = 0, mx = 0, my = 0;
        for (int r = 0; r < s.RefFrames; r++)
        {
            int rs = m.SnowSearch(_in, _last[r], r, px, py, level, bw, out int rx, out int ry);
            if (_iterative) (_refMvs[r][index], _refScores[r][index]) = (new Vec(rx, ry), (uint)rs);
            if (score > rs) (score, best, mx, my) = (rs, r, rx, ry);
        }

        int baseBits = _c.BitCount - 8 * (_c.Pos - _c.Start);
        byte[] pb = _pBuf[level], ib = _iBuf[level], ps = _pState[level], ins = _iState[level];
        ref readonly var t = ref RacTables.Default.T;
        var pc = _c;
        (pc.Start, pc.Pos) = (0, 0);
        s.BlockState.CopyTo(ps, 0);
        if (level != s.BlockMaxDepth) pc.Put(ref ps[4 + sc], true, pb, in t);
        pc.Put(ref ps[types], false, pb, in t);
        if (s.RefFrames > 1) PutSymbol(ref pc, pb, ps.AsSpan(128 + 1024 + 32 * rc), best, false);
        s.PredMv(out int pmx, out int pmy, best, left, top, tr);
        int k = best != 0 ? 16 : 0;
        PutSymbol(ref pc, pb, ps.AsSpan(128 + 32 * (mxc + k)), mx - pmx, true);
        PutSymbol(ref pc, pb, ps.AsSpan(128 + 32 * (myc + k)), my - pmy, true);
        int pLen = pc.Pos;
        score += (_lambda2 * (pc.BitCount - baseBits)) >> 7;

        int size = bw * bw, o = _in.O0 + py * _in.Line + px;
        int sum = PixSum(_in.B, o, _in.Line, bw, bw), l = (sum + size / 2) / size, cb = 0, cr = 0;
        int iscore = PixNorm(_in.B, o, _in.Line, bw) - 2 * l * sum + l * l * size;
        if (s.NbPlanes > 2)
        {
            int cw = bw >> s.HShift, ch = bw >> s.VShift, co = (py >> s.VShift) * _in.UvLine + (px >> s.HShift);
            size >>= s.HShift + s.VShift;
            cb = (PixSum(_in.B, _in.O1 + co, _in.UvLine, cw, ch) + size / 2) / size;
            cr = (PixSum(_in.B, _in.O2 + co, _in.UvLine, cw, ch) + size / 2) / size;
        }
        var ic = _c;
        (ic.Start, ic.Pos) = (0, 0);
        s.BlockState.CopyTo(ins, 0);
        if (level != s.BlockMaxDepth) ic.Put(ref ins[4 + sc], true, ib, in t);
        ic.Put(ref ins[types], true, ib, in t);
        PutSymbol(ref ic, ib, ins.AsSpan(32), l - pl, true);
        if (s.NbPlanes > 2)
        {
            PutSymbol(ref ic, ib, ins.AsSpan(64), cb - pcb, true);
            PutSymbol(ref ic, ib, ins.AsSpan(96), cr - pcr, true);
        }
        int iLen = ic.Pos;
        iscore += (_lambda2 * (ic.BitCount - baseBits)) >> 7;

        if (level == 0)
        {
            int varc = iscore >> 8, vard = score >> 8;
            if (vard <= 64 || vard < varc) m.SceneChangeScore += MpvContext.ISqrt((uint)vard) - MpvContext.ISqrt((uint)varc);
            else m.SceneChangeScore += m.QScale;
        }
        int start = _c.Start, pos = _c.Pos;
        if (level != s.BlockMaxDepth)
        {
            Put(ref s.BlockState[4 + sc], false);
            int score2 = EncodeBranch(level + 1, 2 * x, 2 * y);
            score2 += EncodeBranch(level + 1, 2 * x + 1, 2 * y);
            score2 += EncodeBranch(level + 1, 2 * x, 2 * y + 1);
            score2 += EncodeBranch(level + 1, 2 * x + 1, 2 * y + 1);
            score2 += _lambda2 >> 7;
            if (score2 < score && score2 < iscore) return score2;
        }
        if (iscore < score)
        {
            s.PredMv(out pmx, out pmy, 0, left, top, tr);
            ib.AsSpan(0, iLen).CopyTo(_out.AsSpan(pos));
            _c = ic;
            (_c.Start, _c.Pos) = (start, pos + iLen);
            s.SetBlocks(level, x, y, l, cb, cr, pmx, pmy, 0, BlockNode.Intra);
            ins.CopyTo(s.BlockState, 0);
            return iscore;
        }
        pb.AsSpan(0, pLen).CopyTo(_out.AsSpan(pos));
        _c = pc;
        (_c.Start, _c.Pos) = (start, pos + pLen);
        s.SetBlocks(level, x, y, pl, pcb, pcr, mx, my, best, 0);
        ps.CopyTo(s.BlockState, 0);
        return score;
    }

    /// <summary>encode_q_branch2: codes the decisions of the block array.</summary>
    private void EncodeBranch2(int level, int x, int y)
    {
        var s = _s;
        var n = s.GetNeighbours(level, x, y);
        BlockNode left = n.Left, top = n.Top, tr = n.Tr;
        int pl = left.C0, pcb = left.C1, pcr = left.C2;
        if (s.KeyFrame)
        {
            s.SetBlocks(level, x, y, pl, pcb, pcr, 0, 0, 0, BlockNode.Intra);
            return;
        }
        int w = s.BWidth << s.BlockMaxDepth, index = (x + y * w) << (s.BlockMaxDepth - level);
        var b = s.Block[index];
        var st = s.BlockState;
        if (level != s.BlockMaxDepth)
        {
            int sc = 2 * left.Level + 2 * top.Level + n.Tl.Level + tr.Level;
            bool same = SnowContext.Same(b, s.Block[index + 1]) && SnowContext.Same(b, s.Block[index + w]) && SnowContext.Same(b, s.Block[index + w + 1]);
            Put(ref st[4 + sc], same);
            if (!same)
            {
                EncodeBranch2(level + 1, 2 * x, 2 * y);
                EncodeBranch2(level + 1, 2 * x + 1, 2 * y);
                EncodeBranch2(level + 1, 2 * x, 2 * y + 1);
                EncodeBranch2(level + 1, 2 * x + 1, 2 * y + 1);
                return;
            }
        }
        int k = b.Ref != 0 ? 16 : 0, types = 1 + (left.Type & 1) + (top.Type & 1);
        int mxc = Log2(2 * Math.Abs(left.Mx - top.Mx)) + k, myc = Log2(2 * Math.Abs(left.My - top.My)) + k;
        if ((b.Type & BlockNode.Intra) != 0)
        {
            s.PredMv(out int pmx, out int pmy, 0, left, top, tr);
            Put(ref st[types], true);
            PutSymbol(st.AsSpan(32), b.C0 - pl, true);
            if (s.NbPlanes > 2)
            {
                PutSymbol(st.AsSpan(64), b.C1 - pcb, true);
                PutSymbol(st.AsSpan(96), b.C2 - pcr, true);
            }
            s.SetBlocks(level, x, y, b.C0, b.C1, b.C2, pmx, pmy, 0, BlockNode.Intra);
        }
        else
        {
            s.PredMv(out int pmx, out int pmy, b.Ref, left, top, tr);
            Put(ref st[types], false);
            if (s.RefFrames > 1) PutSymbol(st.AsSpan(128 + 1024 + 32 * (Log2(2 * left.Ref) + Log2(2 * top.Ref))), b.Ref, false);
            PutSymbol(st.AsSpan(128 + 32 * mxc), b.Mx - pmx, true);
            PutSymbol(st.AsSpan(128 + 32 * myc), b.My - pmy, true);
            s.SetBlocks(level, x, y, pl, pcb, pcr, b.Mx, b.My, b.Ref, 0);
        }
    }

    private void EncodeBlocks(bool search)
    {
        var s = _s;
        if (_iterative && !s.KeyFrame && search) IterativeSearch();
        for (int y = 0; y < s.BHeight; y++)
        {
            if (_c.End - _c.Pos < s.BWidth * 16 * 16 * 3)
            {
                Log.Error("encoded frame too large");
                return;
            }
            for (int x = 0; x < s.BWidth; x++)
                if (_iterative || !search) EncodeBranch2(0, x, y);
                else EncodeBranch(0, x, y);
        }
    }

    // ---------------------------------------------------------------- coefficients

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Abs(int v) => (v ^ (v >> 31)) - (v >> 31);

    /// <summary>encode_subband_c0run.</summary>
    private void EncodeSubBand(SubBand b)
    {
        int w = b.Width, h = b.Height, stride = b.Stride, run = 0, count = 0;
        var src = _s.Idwt;
        var runs = _runs;
        var parent = b.Parent;
        ReadOnlySpan<short> none = _zeros.AsSpan(0, w + 2);
        for (int y = 0; y < h; y++)
        {
            var row = src.AsSpan(b.Offset + y * stride, w);
            ReadOnlySpan<short> above = y != 0 ? src.AsSpan(b.Offset + (y - 1) * stride, w) : none[..w];
            var up = parent != null && y >> 1 < parent.Height ? src.AsSpan(parent.Offset + (y >> 1) * parent.Stride, parent.Width) : [];
            int l = 0, lt = 0, t = above[0], x = 0;
            while (x < w)
            {
                // runs of zero coefficients in zero surroundings
                if ((l | lt | t) == 0 && x + 17 < w && x + 17 < 2 * up.Length + (parent == null ? int.MaxValue / 2 : 0) - 2)
                {
                    var z = Vector256.Create<short>(row.Slice(x, 16)) | Vector256.Create(above.Slice(x + 1, 16));
                    if (parent != null) z = z.WithLower(z.GetLower() | Vector128.Create<short>(up.Slice(x >> 1, 8))).WithUpper(z.GetUpper() | Vector128.Create<short>(up.Slice((x >> 1) + 1, 8)));
                    if (z == Vector256<short>.Zero)
                    {
                        run += 16;
                        x += 16;
                        continue;
                    }
                }
                int v = row[x], rt = x + 1 < above.Length ? above[x + 1] : 0, p = x >> 1 < up.Length ? up[x >> 1] : 0;
                if ((l | lt | t | rt | p) == 0)
                {
                    if (v != 0)
                    {
                        runs[count++] = run;
                        run = 0;
                    }
                    else run++;
                }
                l = v;
                lt = t;
                t = rt;
                x++;
            }
        }
        int max = count, ri = 0;
        runs[count] = run;
        run = runs[ri++];
        var c = _c;
        Span<byte> buf = _out, st = b.State, st0 = st[..32], st1 = st.Slice(32, 32);
        ref readonly var tr = ref RacTables.Default.T;
        var quant = SnowTables.Quant3bA;
        PutSymbol2(ref c, buf, st.Slice(30 * 32, 32), max, 0, in tr);
        if (ri <= max) PutSymbol2(ref c, buf, st1, run, 3, in tr);
        for (int y = 0; y < h; y++)
        {
            if (c.End - c.Pos < w * 40)
            {
                Log.Error("encoded frame too large");
                break;
            }
            var row = src.AsSpan(b.Offset + y * stride, w);
            ReadOnlySpan<short> above = y != 0 ? src.AsSpan(b.Offset + (y - 1) * stride, w) : none[..w];
            var up = parent != null && y >> 1 < parent.Height ? src.AsSpan(parent.Offset + (y >> 1) * parent.Stride, parent.Width) : [];
            int l = 0, lt = 0, t = above[0], x = 0;
            while (x < w)
            {
                if (run >= 16 && (l | lt | t) == 0 && x + 17 < w && x + 17 < 2 * up.Length + (parent == null ? int.MaxValue / 2 : 0) - 2)
                {
                    var z = Vector256.Create(above.Slice(x + 1, 16));
                    if (parent != null) z = z.WithLower(z.GetLower() | Vector128.Create<short>(up.Slice(x >> 1, 8))).WithUpper(z.GetUpper() | Vector128.Create<short>(up.Slice((x >> 1) + 1, 8)));
                    if (z == Vector256<short>.Zero)
                    {
                        run -= 16; // all 16 coefficients are part of the run
                        x += 16;
                        continue;
                    }
                }
                int v = row[x], rt = x + 1 < above.Length ? above[x + 1] : 0, p = x >> 1 < up.Length ? up[x >> 1] : 0;
                int context = 0;
                if ((l | lt | t | rt | p) != 0)
                {
                    context = MathUtil.Log2((uint)(3 * Abs(l) + Abs(lt) + 2 * Abs(t) + Abs(rt) + Abs(p)));
                    c.Put(ref st0[context & 31], v != 0, buf, in tr);
                }
                else if (run == 0)
                {
                    run = runs[ri++];
                    if (ri <= max) PutSymbol2(ref c, buf, st1, run, 3, in tr);
                }
                else run--;
                if (v != 0)
                {
                    int l2 = 2 * Abs(l) + (int)((uint)l >> 31), t2 = 2 * Abs(t) + (int)((uint)t >> 31);
                    PutSymbol2(ref c, buf, st.Slice((context + 2) * 32, 32), Abs(v) - 1, context - 4, in tr);
                    c.Put(ref st0[(20 + quant[l2 & 255] + 3 * quant[t2 & 255]) & 31], v < 0, buf, in tr);
                }
                l = v;
                lt = t;
                t = rt;
                x++;
            }
        }
        _c = c;
    }

    private short[] _zeros = [];

    private void Quantize(SubBand b)
    {
        var s = _s;
        int w = b.Width, q = Math.Clamp(s.QLog + b.QLog, 0, SnowContext.QRoot * 16), qmul = SnowTables.QExp[q & 31] << ((q >> 5) + ExtraBits);
        int bias = s.QBias != 0 ? 0 : (3 * qmul) >> 3, thres = ((qmul - bias) >> SnowContext.QExpShift) - 1;
        bool lossless = s.QLog == SnowContext.LosslessQLog;
        Vector256<int> vt = Vector256.Create(thres);
        Vector256<uint> vt2 = Vector256.Create((uint)(2 * thres));
        for (int y = 0; y < b.Height; y++)
        {
            ReadOnlySpan<int> src = _dwt.AsSpan(b.Offset + y * b.Stride, w);
            var dst = s.Idwt.AsSpan(b.Offset + y * b.Stride, w);
            if (lossless)
            {
                for (int i = 0; i < dst.Length; i++) dst[i] = (short)src[i];
                continue;
            }
            dst.Clear();
            int x = 0;
            for (; x <= w - 8; x += 8)
            {
                if (Vector256.GreaterThanAny((Vector256.Create(src.Slice(x, 8)) + vt).AsUInt32(), vt2))
                    Some(src.Slice(x, 8), dst.Slice(x, 8), thres, bias, qmul);
            }
            Some(src[x..], dst[x..], thres, bias, qmul);
        }

        static void Some(ReadOnlySpan<int> src, Span<short> dst, int thres, int bias, int qmul)
        {
            for (int x = 0; x < src.Length; x++)
            {
                int i = src[x];
                if ((uint)(i + thres) <= (uint)(2 * thres)) continue;
                dst[x] = (short)(i >= 0 ? ((i << SnowContext.QExpShift) + bias) / qmul : -(((-i << SnowContext.QExpShift) + bias) / qmul));
            }
        }
    }

    private void Dequantize(SubBand b)
    {
        var s = _s;
        if (s.QLog == SnowContext.LosslessQLog) return;
        int w = b.Width, q = Math.Clamp(s.QLog + b.QLog, 0, SnowContext.QRoot * 16), qmul = SnowTables.QExp[q & 31] << (q >> 5), qadd = (s.QBias * qmul) >> 3;
        for (int y = 0; y < b.Height; y++)
        {
            var r = s.Idwt.AsSpan(b.Offset + y * b.Stride, w);
            int x = 0;
            for (; x < r.Length; x++)
            {
                if (r.Length - x >= 16 && Vector256.Create<short>(r.Slice(x, 16)) == Vector256<short>.Zero)
                {
                    x += 15;
                    continue;
                }
                for (int e = Math.Min(x + 16, r.Length); ; x++)
                {
                    int i = r[x];
                    if (i < 0) r[x] = (short)-((-i * qmul + qadd) >> SnowContext.QExpShift);
                    else if (i > 0) r[x] = (short)((i * qmul + qadd) >> SnowContext.QExpShift);
                    if (x + 1 >= e) break;
                }
            }
        }
    }

    private void Decorrelate(SubBand b)
    {
        int w = b.Width;
        var buf = _s.Idwt;
        for (int y = b.Height - 1; y >= 0; y--)
        {
            var line = buf.AsSpan(b.Offset + y * b.Stride, w);
            if (y == 0)
            {
                for (int x = w - 1; x > 0; x--) line[x] -= line[x - 1];
                continue;
            }
            var prev = buf.AsSpan(b.Offset + (y - 1) * b.Stride, w);
            for (int x = w - 1; x > 0; x--) line[x] -= (short)SnowContext.MidPred(line[x - 1], prev[x], line[x - 1] + prev[x] - prev[x - 1]);
            line[0] -= prev[0];
        }
    }

    // ---------------------------------------------------------------- headers

    private void EncodeQLogs()
    {
        var s = _s;
        for (int p = 0; p < Math.Min(s.NbPlanes, 2); p++)
            for (int level = 0; level < s.DecompositionCount; level++)
                for (int o = level != 0 ? 1 : 0; o < 4; o++)
                    if (o != 2) PutSymbol(s.HeaderState, s.Planes[p].Band[level * 4 + o].QLog, true);
    }

    private void EncodeHeader()
    {
        var s = _s;
        var st = s.HeaderState;
        byte key = 128;
        Put(ref key, s.KeyFrame);
        if (s.KeyFrame || s.AlwaysReset)
        {
            s.ResetContexts();
            s.LastDecompositionType = s.LastQLog = s.LastQBias = s.LastMvScale = s.LastBlockMaxDepth = 0;
            for (int i = 0; i < 2; i++)
            {
                var p = s.Planes[i];
                (p.LastHTaps, p.LastDiagMc) = (0, false);
                p.LastHCoeff.AsSpan().Clear();
            }
        }
        if (s.KeyFrame)
        {
            PutSymbol(st, 0, false);
            Put(ref st[0], s.AlwaysReset);
            PutSymbol(st, s.TemporalType, false);
            PutSymbol(st, s.TemporalCount, false);
            PutSymbol(st, s.DecompositionCount, false);
            PutSymbol(st, s.ColorSpaceType, false);
            if (s.NbPlanes > 2)
            {
                PutSymbol(st, s.HShift, false);
                PutSymbol(st, s.VShift, false);
            }
            Put(ref st[0], s.SpatialScalability);
            PutSymbol(st, s.MaxRef - 1, false);
            EncodeQLogs();
        }
        else
        {
            bool update = false;
            int n = Math.Min(s.NbPlanes, 2);
            for (int i = 0; i < n; i++)
            {
                var p = s.Planes[i];
                update |= p.LastHTaps != p.HTaps || p.LastDiagMc != p.DiagMc || !p.LastHCoeff.AsSpan().SequenceEqual(p.HCoeff);
            }
            Put(ref st[0], update);
            if (update)
                for (int i = 0; i < n; i++)
                {
                    var p = s.Planes[i];
                    Put(ref st[0], p.DiagMc);
                    PutSymbol(st, p.HTaps / 2 - 1, false);
                    for (int k = p.HTaps / 2; k > 0; k--) PutSymbol(st, Math.Abs(p.HCoeff[k]), false);
                }
            bool count = s.LastDecompositionCount != s.DecompositionCount;
            Put(ref st[0], count);
            if (count)
            {
                PutSymbol(st, s.DecompositionCount, false);
                EncodeQLogs();
            }
        }
        PutSymbol(st, s.DecompositionType - s.LastDecompositionType, true);
        PutSymbol(st, s.QLog - s.LastQLog, true);
        PutSymbol(st, s.MvScale - s.LastMvScale, true);
        PutSymbol(st, s.QBias - s.LastQBias, true);
        PutSymbol(st, s.BlockMaxDepth - s.LastBlockMaxDepth, true);
    }

    private void UpdateLastHeader()
    {
        var s = _s;
        if (!s.KeyFrame)
            for (int i = 0; i < 2; i++)
            {
                var p = s.Planes[i];
                (p.LastDiagMc, p.LastHTaps) = (p.DiagMc, p.HTaps);
                p.HCoeff.CopyTo(p.LastHCoeff, 0);
            }
        (s.LastDecompositionType, s.LastQLog, s.LastQBias, s.LastMvScale) = (s.DecompositionType, s.QLog, s.QBias, s.MvScale);
        (s.LastBlockMaxDepth, s.LastDecompositionCount) = (s.BlockMaxDepth, s.DecompositionCount);
    }

    // ---------------------------------------------------------------- rate control

    private static int QScaleToQLog(int q) => (int)Math.Round(SnowContext.QRoot * Math.Log2(q / (float)Qp2Lambda), MidpointRounding.ToEven) + 61 * SnowContext.QRoot / 8;

    /// <summary>ratecontrol_1pass; returns the change of qlog.</summary>
    private int RateControl()
    {
        var s = _s;
        uint sum = 0;
        for (int level = 0; level < s.DecompositionCount; level++)
            for (int o = level != 0 ? 1 : 0; o < 4; o++)
            {
                var b = s.Planes[0].Band[level * 4 + o];
                int q = Math.Clamp(2 * SnowContext.QRoot + b.QLog, 0, SnowContext.QRoot * 16), qmul = SnowTables.QExp[q & 31] << (q >> 5), qdiv = (1 << 16) / qmul;
                for (int y = 0; y < b.Height; y++)
                {
                    ReadOnlySpan<int> src = _dwt.AsSpan(b.Offset + y * b.Stride, b.Width);
                    var dst = s.Idwt.AsSpan(b.Offset + y * b.Stride, b.Width);
                    for (int x = 0; x < src.Length; x++) dst[x] = (short)src[x];
                }
                if (o == 0) Decorrelate(b);
                for (int y = 0; y < b.Height; y++)
                {
                    int n = 0;
                    foreach (short v in s.Idwt.AsSpan(b.Offset + y * b.Stride, b.Width)) n += Abs(v) * qdiv >> 16;
                    sum += (uint)n;
                }
            }
        sum = (uint)((ulong)sum * sum >> 16);
        SnowSetComplexity(_in.Type, sum);
        _in.Quality = SnowQuality(true);
        _lambda = _in.Quality * 3 / 2;
        int delta = QScaleToQLog(_in.Quality) - s.QLog;
        s.QLog += delta;
        return delta;
    }

    private void VisualWeight(SnowPlane p)
    {
        var s = _s;
        int w = p.Width, h = p.Height;
        for (int level = 0; level < s.DecompositionCount; level++)
        {
            long error = 0;
            for (int o = level != 0 ? 1 : 0; o < 4; o++)
            {
                var b = p.Band[level * 4 + o];
                var buf = s.Idwt.AsSpan(0, w * h);
                buf.Clear();
                buf[b.Offset + b.Width / 2 + b.Height / 2 * b.Stride] = 256 * 16;
                SnowIdwt.Spatial(s.Idwt, s.IdwtTemp, w, h, w, s.DecompositionType, s.DecompositionCount);
                foreach (short v in buf)
                {
                    long d = v * 16;
                    error += d * d;
                }
                if (o == 2) error /= 2;
                b.QLog = (int)(SnowContext.QRoot * Math.Log2(352256.0 / Math.Sqrt(error)) + 0.5);
                if (o != 1) error = 0;
            }
            p.Band[level * 4 + 1].QLog = p.Band[level * 4 + 2].QLog;
        }
    }

    // ---------------------------------------------------------------- pictures

    /// <summary>Position in the planes of the input frames; the filters code windows of a larger picture.</summary>
    private int _windowX, _windowY;
    private int WindowOffset(in FramePlane p, int i) => p.Offset + (i == 0 ? _windowX : _windowX >> _s.HShift) + (i == 0 ? _windowY : _windowY >> _s.VShift) * p.Stride;

    /// <summary>For filters: codes the window at (x, y) of a frame and returns the reconstructed picture, which stays the reference of the next one.</summary>
    internal EncPic Reconstruct(Frame f, int quality, int x = 0, int y = 0)
    {
        (_windowX, _windowY) = (x, y);
        Code(f, quality);
        return _cur;
    }

    private void LoadInput(Frame f)
    {
        for (int i = 0; i < _s.NbPlanes; i++)
        {
            int w = PlaneW(i), h = PlaneH(i);
            var p = f.Planes[i];
            for (int y = 0; y < h; y++) p.Buffer!.Array.AsSpan(WindowOffset(p, i) + y * p.Stride, w).CopyTo(_in.B.AsSpan(_in.Plane(i) + y * _in.Stride(i)));
        }
        DrawPicture(_in);
    }

    /// <summary>ff_snow_frames_prepare.</summary>
    private void PreparePictures()
    {
        var s = _s;
        var t = _last[s.MaxRef - 1];
        for (int i = s.MaxRef - 1; i > 0; i--) _last[i] = _last[i - 1];
        _last[0] = _cur;
        _cur = t;
        Unref(t);
        int n = 0;
        if (!s.KeyFrame)
        {
            for (; n < s.MaxRef && _last[n].Reference; n++)
                if (n != 0 && _last[n - 1].Key) break;
            if (n == 0) throw Invalid("No reference frames");
        }
        s.RefFrames = n;
        t.Key = s.KeyFrame;
        t.Reference = true;
        for (int i = 0; i < n; i++) s.Last[i] = Pic(_last[i]);
    }

    private static void Unref(EncPic p) => (p.Reference, p.Key, p.Pts) = (false, false, FFConst.NoPts);
    private static SnowPic Pic(EncPic p) => new() { B0 = p.B, B1 = p.B, B2 = p.B, O0 = p.O0, O1 = p.O1, O2 = p.O2, S0 = p.Line, S1 = p.UvLine };

    private void LoadPlane(Frame f, int plane, int w, int h)
    {
        var p = f.Planes[plane];
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> src = p.Buffer!.Array.AsSpan(WindowOffset(p, plane) + y * p.Stride, w);
            var dst = _s.Idwt.AsSpan(y * w, w);
            int x = 0;
            for (; x <= w - 16; x += 16) (Vector256.WidenLower(Vector128.Create(src.Slice(x, 16)).ToVector256()).AsInt16() << 4).CopyTo(dst.Slice(x, 16));
            for (; x < w; x++) dst[x] = (short)(src[x] << 4);
        }
    }

    private void Restart() => _c.Init(0, _out.Length);

    private void Code(Frame f, int quality)
    {
        var s = _s;
        var m = Main;
        int w = s.Width, h = s.Height;
        if (f.Width < w + _windowX || f.Height < h + _windowY || f.PixelFormat != Par.PixelFormat) throw Invalid("snow: the frame geometry changed");
        if (Math.Min(w >> s.HShift, h >> s.VShift) < 2) throw Invalid("Resolution too low");
        Restart();
        LoadInput(f);
        _in.Quality = quality;
        m.PictureNumber = _frameNumber;
        if (Has(Flag.Pass2))
        {
            m.PictType = _in.Type = SnowPass2Type(_frameNumber);
            s.KeyFrame = _in.Type == PictureType.I;
            if (!Has(Flag.QScale)) _in.Quality = SnowQuality(false);
        }
        else
        {
            s.KeyFrame = Opt.GopSize == 0 || _frameNumber % Opt.GopSize == 0;
            m.PictType = _in.Type = s.KeyFrame ? PictureType.I : PictureType.P;
        }
        if (_pass1Rc && _frameNumber == 0) _in.Quality = 2 * Qp2Lambda;
        if (_in.Quality != 0)
        {
            s.QLog = QScaleToQLog(_in.Quality);
            _lambda = _in.Quality * 3 / 2;
        }
        if (s.QLog < 0 || _in.Quality == 0 && Has(Flag.QScale))
        {
            s.QLog = SnowContext.LosslessQLog;
            _lambda = 0;
        }
        if (_cur.Reference) DrawPicture(_cur);
        PreparePictures();
        m.Cur = _cur;
        _cur.Pts = f.Pts;
        if (_in.Type == PictureType.P)
        {
            m.Last = _last[0];
            m.New = _in;
            m.FCode = 1;
            m.Lambda = (uint)_lambda;
            m.QScale = (_lambda * 139 + 128 * 64) >> 14;
            _lambda2 = (_lambda * _lambda + 64) >> 7;
            m.Lambda2 = (uint)_lambda2;
            m.MeInitPic();
        }
        if (_pass1Rc)
        {
            s.HeaderState.CopyTo(_headerBak, 0);
            s.BlockState.CopyTo(_blockBak, 0);
        }
        while (!EncodePicture(f))
        {
            // a scene change: the picture starts again as a key frame
            Restart();
            _in.Type = PictureType.I;
            s.KeyFrame = _cur.Key = true;
        }
        UpdateLastHeader();
        Unref(_last[s.MaxRef - 1]);
        (_cur.Type, _cur.Quality) = (_in.Type, _in.Quality);
        _cur.DisplayNumber = _cur.CodedNumber = _frameNumber++;
        SnowFinishFrame(8 * _c.Pos, _miscBits, _mvBits, _pass1Rc);
    }

    protected override void Encode(Frame f)
    {
        if (f.Width != _s.Width || f.Height != _s.Height) throw Invalid("snow: the frame geometry changed");
        Code(f, Opt.GlobalQuality);

        int size = _c.Terminate(false, _out, RacTables.Default);
        var pkt = NewPacket();
        pkt.CopyFrom(_out.AsSpan(0, size));
        int errors = Has(Flag.Psnr) ? 4 : 0;
        var stats = new byte[8 + 8 * errors];
        BinaryPrimitives.WriteInt32LittleEndian(stats, _cur.Quality);
        (stats[4], stats[5]) = ((byte)_cur.Type, (byte)errors);
        for (int i = 0; i < errors; i++) BinaryPrimitives.WriteInt64LittleEndian(stats.AsSpan(8 + 8 * i), _errors[i]);
        pkt.SetSideData(PacketSideDataType.QualityStats, stats);
        (pkt.Pts, pkt.Dts, pkt.Duration, pkt.Flags) = (f.Pts, f.Pts, f.Duration, _cur.Key ? PacketFlags.Key : PacketFlags.None);
        Output(pkt);
    }

    private int _miscBits, _mvBits;

    /// <summary>encode_frame from redo_frame on; false when the picture must be coded as a key frame.</summary>
    private bool EncodePicture(Frame f)
    {
        var s = _s;
        var m = Main;
        s.DecompositionCount = 5;
        while (s.Width >> (s.HShift + s.DecompositionCount) == 0 || s.Height >> (s.VShift + s.DecompositionCount) == 0) s.DecompositionCount--;
        m.PictType = _in.Type;
        bool inter = _in.Type == PictureType.P;
        s.QBias = inter ? 2 : 0;
        s.InitAfterHeader();
        if (_zeros.Length == 0) _zeros = new short[s.Width + 32];
        if (s.LastDecompositionCount != s.DecompositionCount)
            for (int i = 0; i < s.NbPlanes; i++) VisualWeight(s.Planes[i]);
        EncodeHeader();
        _miscBits = 8 * _c.Pos;
        EncodeBlocks(true);
        _mvBits = 8 * _c.Pos - _miscBits;
        for (int i = 0; i < s.NbPlanes; i++)
        {
            var p = s.Planes[i];
            int w = p.Width, h = p.Height, n = w * h, o = _cur.Plane(i), stride = _cur.Stride(i);
            var input = f.Planes[i];
            var data = input.Buffer!.Array;
            if (_memcOnly)
            {
                if (_in.Type == PictureType.I)
                    for (int y = 0; y < h; y++) data.AsSpan(WindowOffset(input, i) + y * input.Stride, w).CopyTo(_cur.B.AsSpan(o + y * stride));
                else
                {
                    s.Idwt.AsSpan(0, n).Clear();
                    s.PredictPlane(i, true, _cur.B, o, stride);
                }
            }
            else
            {
                LoadPlane(f, i, w, h);
                s.PredictPlane(i, false, _cur.B, o, stride);
                if (i == 0 && inter && !Has(Flag.Pass2) && m.SceneChangeScore > Opt.ScThreshold) return false;
                if (s.QLog == SnowContext.LosslessQLog) Expand(s.Idwt.AsSpan(0, n), _dwt, 7, 4, 0);
                else Expand(s.Idwt.AsSpan(0, n), _dwt, 0, 0, ExtraBits);
                SnowDwt.Spatial(_dwt, _dwtTemp, w, h, w, s.DecompositionType, s.DecompositionCount);
                if (_pass1Rc && i == 0 && RateControl() != 0)
                {
                    Restart();
                    _headerBak.CopyTo(s.HeaderState, 0);
                    _blockBak.CopyTo(s.BlockState, 0);
                    EncodeHeader();
                    EncodeBlocks(false);
                }
                for (int k = 0; k < s.DecompositionCount * 4; k++)
                {
                    if (k is 4 or 8 or 12 or 16) continue;
                    var b = p.Band[k];
                    Quantize(b);
                    if (k == 0) Decorrelate(b);
                    if (!_noBitstream) EncodeSubBand(b);
                    if (k == 0) SnowDecoder.Correlate(s.Idwt, b);
                }
                for (int k = 0; k < s.DecompositionCount * 4; k++)
                    if (k is not (4 or 8 or 12 or 16)) Dequantize(p.Band[k]);
                SnowIdwt.Spatial(s.Idwt, s.IdwtTemp, w, h, w, s.DecompositionType, s.DecompositionCount);
                if (s.QLog == SnowContext.LosslessQLog)
                    foreach (ref short v in s.Idwt.AsSpan(0, n)) v <<= 4;
                s.PredictPlane(i, true, _cur.B, o, stride);
            }
            if (!Has(Flag.Psnr)) continue;
            long error = 0;
            for (int y = 0; y < h; y++)
            {
                ReadOnlySpan<byte> a = _cur.B.AsSpan(o + y * stride, w), b = data.AsSpan(input.Offset + y * input.Stride, w);
                for (int x = 0; x < a.Length; x++) error += (a[x] - b[x]) * (a[x] - b[x]);
            }
            _errors[i] = error;
        }
        return true;
    }

    /// <summary>dst = ((src + add) >> right) &lt;&lt; left.</summary>
    private static void Expand(ReadOnlySpan<short> src, Span<int> dst, int add, int right, int left)
    {
        dst = dst[..src.Length];
        int i = 0;
        var va = Vector256.Create(add);
        for (; i <= src.Length - 16; i += 16)
        {
            var (lo, hi) = Vector256.Widen(Vector256.Create(src.Slice(i, 16)));
            (((lo + va) >> right) << left).CopyTo(dst.Slice(i, 8));
            (((hi + va) >> right) << left).CopyTo(dst.Slice(i + 8, 8));
        }
        for (; i < src.Length; i++) dst[i] = (src[i] + add) >> right << left;
    }
}
