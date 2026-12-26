// Port of libavcodec/svq1enc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.MpegEncode;
using SharpFF.Util;

namespace SharpFF.Codec.Svq1;

/// <summary>Sorenson Video 1 encoder: multistage vector quantisation, with the motion estimation of the mpegvideo encoder.</summary>
internal sealed class Svq1Encoder : MpvEnc
{
    private const int MaxMbBytes = 30 * 16 * 16 * 3 / 8 + 120, ReorderSize = 7 * 32;

    /// <summary>What an encoder keeps for each plane.</summary>
    private sealed class PlaneState
    {
        public int Width, Height, BlocksX, BlocksY;
        public EncPic Cur = new(), Last = new();
        public byte[] Scratch = [];
        public Vec[] Mv8 = [], Mv16 = [];
    }

    private readonly PlaneState[] _planes = new PlaneState[3];
    private readonly EncPic _src = new();
    private readonly byte[] _out;
    private readonly byte[] _reorder = new byte[2 * 6 * ReorderSize];
    private readonly PutBits[] _pb = new PutBits[6];
    private readonly int[] _counts = new int[2 * 6];
    /// <summary>encoded_block_levels: 6 levels of 7 stages.</summary>
    private readonly short[] _blocks = new short[6 * 7 * 256];
    private int _frameNumber, _lambda;
    private bool _inter;

    public Svq1Encoder(CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o)
    {
        int w = par.Width, h = par.Height;
        if (w <= 0 || h <= 0) throw Invalid("dimensions not set");
        if (w >= 4096 || h >= 4096) throw Invalid("Dimensions too large, maximum is 4095x4095");
        Opt.MotionEst = Reader.Int("motion-est", 1, 0, 2, ("zero", 0), ("epzs", 1), ("xone", 2));
        foreach (int cmp in (ReadOnlySpan<int>)[Opt.MeCmp, Opt.SubCmp, Opt.MbCmp])
            // these crash in C: the encoder has neither a DCT nor chroma planes for the motion estimation
            if ((cmp & 0xFF) is Cmp.Dct or Cmp.Psnr or Cmp.Bit or Cmp.Rd or Cmp.DctMax or Cmp.Dct264 || (cmp & Cmp.Chroma) != 0)
                throw SharpFFException.NotSupported("svq1: this comparison function");
        if (Has(Flag.QPel | Flag.Mv4 | Flag.IlMe)) throw SharpFFException.NotSupported("svq1: the flags qpel, mv4 and ilme");
        var m = Main;
        Format = OutFormat.Mpeg1;
        BitExact = Has(Flag.BitExact);
        InitMotionEstimation();
        m.MvPenalty = H263Enc.MvPenalty;
        m.FCode = 1;
        for (int i = 0; i < 3; i++)
        {
            int pw = i != 0 ? w / 4 : w, ph = i != 0 ? h / 4 : h, bx = (pw + 15) / 16, by = (ph + 15) / 16, stride = bx * 16 + 32;
            _planes[i] = new()
            {
                Width = pw, Height = ph, BlocksX = bx, BlocksY = by,
                Cur = new() { B = new byte[stride * (by * 16 + 1)], Line = stride },
                Last = new() { B = new byte[stride * (by * 16 + 1)], Line = stride },
                Scratch = new byte[stride * 48],
                Mv8 = new Vec[(2 * bx + 1) * by * 2 + 4],
                Mv16 = new Vec[(bx + 1) * (by + 2) + 2],
            };
        }
        int mbs = (_planes[0].BlocksX + 1) * _planes[0].BlocksY;
        (m.MbType, m.MbMean, m.MbVar, m.McMbVar) = (new ushort[mbs], new byte[mbs], new ushort[mbs], new ushort[mbs]);
        m.Cur = new() { MbType = new uint[mbs] };
        m.Scratch = new byte[(w + 64) * 72];
        _out = new byte[_planes[0].BlocksX * _planes[0].BlocksY * MaxMbBytes * 3 + 16384];
        ReadOnlySpan<byte> ident = Has(Flag.BitExact) ? "Lavc"u8 : "Lavc63.36.102"u8;
        var extra = new byte[8 + ident.Length];
        BinaryPrimitives.WriteInt32BigEndian(extra, extra.Length);
        "SVQ1"u8.CopyTo(extra.AsSpan(4));
        ident.CopyTo(extra.AsSpan(8));
        Par.ExtraData = extra;
        Par.BitRate = Opt.BitRate;
    }

    protected override MpvEnc NewInstance(CodecParameters par, Rational timeBase, CodecOptions options) => new Svq1Encoder(par, timeBase, options);
    protected override void Setup() { }
    protected override void EncodePictureHeader() { }
    public override void EncodeMacroblock(MpvContext s, int motionX, int motionY) { }
    protected override void Drain() { }

    private static void WriteHeader(ref PutBits pb, PictureType type, int w, int h)
    {
        pb.Put(22, 0x20);
        pb.Put(8, 0);
        pb.Put(2, (int)type - 1);
        if (type == PictureType.I)
        {
            pb.Put(5, 2);
            int i = 0;
            while (i < 7 && (Svq1EncTables.FrameSizes[2 * i] != w || Svq1EncTables.FrameSizes[2 * i + 1] != h)) i++;
            pb.Put(3, i);
            if (i == 7)
            {
                pb.Put(12, w);
                pb.Put(12, h);
            }
        }
        pb.Put(2, 0);
    }

    protected override void Encode(Frame f)
    {
        if (f.Width != Par.Width || f.Height != Par.Height || f.PixelFormat != Par.PixelFormat) throw Invalid("svq1: the frame geometry changed");
        var type = Opt.GopSize != 0 && _frameNumber % Opt.GopSize != 0 ? PictureType.P : PictureType.I;
        var pb = new PutBits(_out, 0, _out.Length);
        WriteHeader(ref pb, type, Par.Width, Par.Height);
        _lambda = (Opt.GlobalQuality * Opt.GlobalQuality) >> 14;
        for (int i = 0; i < 3; i++)
        {
            var p = _planes[i];
            (p.Cur, p.Last) = (p.Last, p.Cur);
            EncodePlane(ref pb, p, f, i, type);
        }
        pb.Put(-pb.Count & 31, 0);
        pb.Flush();
        _frameNumber++;
        var pkt = NewPacket();
        pkt.CopyFrom(_out.AsSpan(0, pb.Pos));
        var stats = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(stats, Opt.GlobalQuality);
        stats[4] = (byte)type;
        pkt.SetSideData(PacketSideDataType.QualityStats, stats);
        (pkt.Pts, pkt.Dts, pkt.Duration, pkt.Flags) = (f.Pts, f.Pts, f.Duration, type == PictureType.I ? PacketFlags.Key : PacketFlags.None);
        Output(pkt);
    }

    /// <summary>Copies a row of blocks to the scratch buffer and repeats the last samples.</summary>
    private static void LoadRow(PlaneState p, Frame f, int plane, int y)
    {
        int stride = p.Cur.Line, o = 32 * stride, i = 0, bw = 16 * p.BlocksX;
        var s = p.Scratch;
        for (; i < 16 && i + 16 * y < p.Height; i++)
        {
            var d = s.AsSpan(o + i * stride, bw);
            f.Row(plane, i + 16 * y, p.Width).CopyTo(d);
            d[p.Width..].Fill(d[p.Width - 1]);
        }
        for (; i < 16; i++) s.AsSpan(o + (i - 1) * stride, bw).CopyTo(s.AsSpan(o + i * stride));
    }

    private void BlockIndex(int x, int y)
    {
        var m = Main;
        (m.MbX, m.MbY) = (x, y);
        int i = m.B8Stride * 2 * y + 2 * x + 2;
        (m.BlockIndex[0], m.BlockIndex[1], m.BlockIndex[2], m.BlockIndex[3]) = (i, i + 1, i + m.B8Stride, i + m.B8Stride + 1);
    }

    private void EstimateMotion(PlaneState p, Frame f, int plane)
    {
        var m = Main;
        int stride = p.Cur.Line;
        (m.Line, m.UvLine, m.Width, m.Height, m.MbWidth, m.MbHeight) = (stride, 0, p.Width, p.Height, p.BlocksX, p.BlocksY);
        (m.MbStride, m.B8Stride, m.MvO) = (p.BlocksX + 1, 2 * p.BlocksX + 1, p.BlocksX + 2);
        int q = Opt.GlobalQuality;
        (m.PictType, m.Lambda, m.QScale, m.Lambda2) = (PictureType.P, (uint)q, (q * 139 + 128 * 64) >> 14, (uint)((q * q + 64) >> 7));
        (m.Cur.MotionVal, m.PMvTable) = (p.Mv8, p.Mv16);
        (m.Last, m.New) = (p.Last, _src);
        m.MeInitPic();
        m.DiaSize = Opt.DiaSize;
        m.FirstSliceLine = true;
        (_src.B, _src.Line) = (p.Scratch, stride);
        for (int y = 0; y < p.BlocksY; y++)
        {
            _src.O0 = (32 - 16 * y) * stride;
            LoadRow(p, f, plane, y);
            for (int x = 0; x < p.BlocksX; x++)
            {
                BlockIndex(x, y);
                m.EstimatePFrame();
            }
            m.FirstSliceLine = false;
        }
        m.FixLongMvs(null, 0, m.PMvTable, 1, Cand.Inter, false);
    }

    private void StartBlock(int which)
    {
        for (int i = 0; i < 6; i++) _pb[i] = new(_reorder, (which * 6 + i) * ReorderSize, ReorderSize);
    }

    private void FinishBlock(int which)
    {
        for (int i = 0; i < 6; i++)
        {
            _counts[which * 6 + i] = _pb[i].Count;
            _pb[i].Flush();
        }
    }

    private void EncodePlane(ref PutBits pb, PlaneState p, Frame f, int plane, PictureType type)
    {
        var m = Main;
        bool inter = type == PictureType.P;
        if (p.Width == 0 || p.Height == 0) return;
        if (inter) EstimateMotion(p, f, plane);
        int stride = p.Cur.Line, lambda = _lambda;
        byte[] temp = p.Scratch, cur = p.Cur.B, last = p.Last.B;
        m.FirstSliceLine = true;
        for (int y = 0; y < p.BlocksY; y++)
        {
            LoadRow(p, f, plane, y);
            for (int x = 0; x < p.BlocksX; x++)
            {
                int o = 16 * (y * stride + x), src = 32 * stride + 16 * x, score0 = int.MaxValue, best = 0;
                if (pb.BytesLeft < 3000) throw SharpFFException.InvalidData("svq1: encoded frame too large");
                int cand = inter ? m.MbType[x + y * m.MbStride] : 0;
                if (!inter || (cand & Cand.Intra) != 0)
                {
                    StartBlock(0);
                    score0 = 0;
                    if (inter)
                    {
                        _pb[5].Put(3, 0);
                        score0 = 3 * lambda;
                    }
                    _inter = false;
                    score0 += EncodeBlock(temp, src, temp, src, temp, 0, stride, 5, 64);
                    FinishBlock(0);
                }
                if (inter)
                {
                    BlockIndex(x, y);
                    m.PredMotion(0, 0, out int px, out int py);
                    int mi = m.BlockIndex[0];
                    var mv = p.Mv8[mi];
                    if ((cand & Cand.Inter) != 0)
                    {
                        StartBlock(1);
                        _pb[5].Put(2, 1);
                        H263Enc.EncodeMotion(ref _pb[5], mv.X - px, 1);
                        H263Enc.EncodeMotion(ref _pb[5], mv.Y - py, 1);
                        int score1 = lambda * _pb[5].Count;
                        HpelDsp.Put16(temp.AsSpan(16 * stride), stride, last.AsSpan(o + (mv.X >> 1) + stride * (mv.Y >> 1)), stride, 16, (mv.X & 1) + 2 * (mv.Y & 1));
                        _inter = true;
                        score1 += EncodeBlock(temp, src, temp, 16 * stride, cur, o, stride, 5, 64);
                        FinishBlock(1);
                        if (score1 <= score0) best = 1;
                        if (mv.X == 0 && mv.Y == 0 && MeCmp.Sse16(temp, src, last, o, stride, 16) + lambda < Math.Min(score0, score1))
                        {
                            best = 2;
                            HpelDsp.Put16(cur.AsSpan(o), stride, last.AsSpan(o), stride, 16, 0);
                            pb.Put(1, 1);
                        }
                    }
                    if (best != 1) p.Mv8[mi] = p.Mv8[mi + 1] = p.Mv8[mi + m.B8Stride] = p.Mv8[mi + m.B8Stride + 1] = default;
                }
                if (best != 2)
                    for (int i = best * 6 + 5; i >= best * 6; i--) pb.Copy(_reorder, i * ReorderSize, _counts[i]);
                if (best == 0) HpelDsp.Put16(cur.AsSpan(o), stride, temp, stride, 16, 0);
            }
            m.FirstSliceLine = false;
        }
    }

    /// <summary>
    /// The 16 vectors of each stage and level in the order that Nearest needs: for each pair of samples the pairs of all vectors.
    /// After them come the squared lengths and the sums of the vectors, 16 each.
    /// </summary>
    private sealed class Codebook
    {
        public static readonly Codebook Intra = new(Svq1EncTables.IntraCodebooks, Svq1EncTables.IntraCodebookSums), Inter = new(Svq1EncTables.InterCodebooks, Svq1EncTables.InterCodebookSums);
        private readonly short[][] _pairs = new short[4][];
        private readonly int[][] _numbers = new int[4][];

        private Codebook(ReadOnlySpan<sbyte> books, ReadOnlySpan<sbyte> sums)
        {
            for (int level = 0; level < 4; level++)
            {
                int size = 8 << level;
                var book = books.Slice(768 * ((1 << level) - 1), 96 * size);
                var pairs = _pairs[level] = new short[96 * size];
                var numbers = _numbers[level] = new int[6 * 32];
                for (int i = 0; i < 96; i++)
                {
                    int stage = i >> 4, vector = i & 15, squares = 0;
                    for (int j = 0; j < size; j++)
                    {
                        int v = book[i * size + j];
                        pairs[stage * 16 * size + (j >> 1) * 32 + 2 * vector + (j & 1)] = (short)v;
                        squares += v * v;
                    }
                    numbers[32 * stage + vector] = squares;
                    numbers[32 * stage + 16 + vector] = sums[level * 96 + i];
                }
            }
        }

        public ReadOnlySpan<short> Pairs(int level, int stage) => _pairs[level].AsSpan(stage * 128 << level, 128 << level);
        public ReadOnlySpan<int> Numbers(int level, int stage) => _numbers[level].AsSpan(32 * stage, 32);
    }

    /// <summary>
    /// The first vector with the smallest score, (block - vector) ^ 2 without the part of the mean. All 16 at once: the squares are
    /// block ^ 2 - 2 * block * vector + vector ^ 2.
    /// </summary>
    private static (int Vector, int Score) Nearest(ReadOnlySpan<short> block, ReadOnlySpan<short> pairs, ReadOnlySpan<int> numbers, int sum, int squares, int shift)
    {
        Vector256<int> dot0 = default, dot1 = default;
        for (; block.Length >= 2 && pairs.Length >= 32; block = block[2..], pairs = pairs[32..])
        {
            var pair = Vector256.Create((ushort)block[0] | block[1] << 16).AsInt16();
            dot0 += Simd.MulAddPairs(Vector256.Create(pairs[..16]), pair);
            dot1 += Simd.MulAddPairs(Vector256.Create(pairs.Slice(16, 16)), pair);
        }
        var score0 = Score(dot0, numbers[..8], numbers.Slice(16, 8), sum, squares, shift);
        var score1 = Score(dot1, numbers.Slice(8, 8), numbers.Slice(24, 8), sum, squares, shift);
        var v = Vector256.Min(score0, score1);
        var m = Vector128.Min(v.GetLower(), v.GetUpper());
        m = Vector128.Min(m, Vector128.Shuffle(m, Vector128.Create(2, 3, 0, 1)));
        m = Vector128.Min(m, Vector128.Shuffle(m, Vector128.Create(1, 0, 3, 2)));
        int best = m[0];
        var all = Vector256.Create(best);
        return (BitOperations.TrailingZeroCount(Vector256.Equals(score0, all).ExtractMostSignificantBits() | Vector256.Equals(score1, all).ExtractMostSignificantBits() << 8), best);
    }

    /// <summary>The differences of the sums have at most 16 bits: 64 samples below 1024.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Score(Vector256<int> dot, ReadOnlySpan<int> squares, ReadOnlySpan<int> sums, int blockSum, int blockSquares, int shift)
    {
        var diff = Vector256.Create(blockSum) - Vector256.Create(sums);
        return Vector256.Create(blockSquares) - (dot << 1) + Vector256.Create(squares) - ((diff * diff) >>> shift);
    }

    /// <summary>block[0] = src - ref (or src); returns the sum and the sum of squares.</summary>
    private static (int Sum, int Squares) LoadBlock(Span<short> block, byte[] src, int so, byte[]? r, int ro, int stride, int w, int h)
    {
        var sum = Vector128<int>.Zero;
        var sq = Vector128<int>.Zero;
        for (int y = 0; y < h; y++, so += stride, ro += stride)
        {
            ReadOnlySpan<byte> a = src.AsSpan(so, w);
            var d = block.Slice(y * w, w);
            if (w == 4)
            {
                int s4 = 0, q4 = 0;
                for (int x = 0; x < d.Length; x++)
                {
                    int v = a[x] - (r != null ? r[ro + x] : 0);
                    d[x] = (short)v;
                    s4 += v;
                    q4 += v * v;
                }
                sum += Vector128.CreateScalar(s4);
                sq += Vector128.CreateScalar(q4);
                continue;
            }
            for (int x = 0; x < w; x += 8)
            {
                var v = Vector128.WidenLower(Vector64.Create(a.Slice(x, 8)).ToVector128()).AsInt16();
                if (r != null) v -= Vector128.WidenLower(Vector64.Create(r.AsSpan(ro + x, 8)).ToVector128()).AsInt16();
                v.CopyTo(d.Slice(x, 8));
                sum += Simd.MulAddPairs(v, Vector128<short>.One);
                sq += Simd.MulAddPairs(v, v);
            }
        }
        return (Vector128.Sum(sum), Vector128.Sum(sq));
    }

    /// <summary>encode_block: the bits go to the writer of the level, since the levels are stored breadth first.</summary>
    private int EncodeBlock(byte[] src, int so, byte[] rf, int ro, byte[] dst, int d0, int stride, int level, int threshold)
    {
        bool intra = !_inter;
        int w = 2 << ((level + 2) >> 1), h = 2 << ((level + 1) >> 1), size = w * h, lambda = _lambda, shift = level + 3;
        var block = _blocks.AsSpan(level * 7 * 256, 7 * 256);
        var (sum0, score) = LoadBlock(block, src, so, intra ? null : rf, ro, stride, w, h);
        var multi = (intra ? Svq1EncTables.IntraMultistageVlc : Svq1EncTables.InterMultistageVlc).Slice(level * 16, 16);
        var mean = intra ? Svq1EncTables.IntraMeanVlc : Svq1EncTables.InterMeanVlc;
        int mo = intra ? 0 : 256, bestCount = 0, bestMean = (sum0 + (size >> 1)) >> shift;
        int bestScore = score - (int)((uint)sum0 * (uint)sum0 >> shift);
        Span<int> vectors = stackalloc int[6];
        if (level < 4)
        {
            var codebook = intra ? Codebook.Intra : Codebook.Inter;
            var book = (intra ? Svq1EncTables.IntraCodebooks : Svq1EncTables.InterCodebooks).Slice(768 * ((1 << level) - 1), 96 * size);
            int sum = sum0, squares = score;
            for (int stage = 0; stage < 6; stage++)
            {
                ReadOnlySpan<short> b = block.Slice(stage * 256, size);
                var numbers = codebook.Numbers(level, stage);
                var (vec, vs) = Nearest(b, codebook.Pairs(level, stage), numbers, sum, squares, shift);
                sum -= numbers[16 + vec];
                // The squares of what is left are in the score
                squares = vs + (int)((uint)(sum * sum) >> shift);
                int vm = Math.Clamp((sum + (size >> 1)) >> shift, intra ? 0 : -256, 255);
                vectors[stage] = vec;
                var v = book.Slice((stage * 16 + vec) * size, size);
                var next = block.Slice((stage + 1) * 256, size);
                for (int j = 0; j < size; j += 8) (Vector128.Create(b.Slice(j, 8)) - Vector128.WidenLower(Vector64.Create(v.Slice(j, 8)).ToVector128())).CopyTo(next.Slice(j, 8));
                vs += lambda * (1 + 4 * (stage + 1) + multi[2 * (stage + 2) + 1] + mean[2 * (mo + vm) + 1]);
                if (vs < bestScore) (bestScore, bestCount, bestMean) = (vs, stage + 1, vm);
            }
        }
        if (bestMean == -128) bestMean = -127;
        else if (bestMean == 128) bestMean = 127;

        bool split = false;
        if (bestScore > threshold && level != 0)
        {
            int offset = (level & 1) != 0 ? stride * h / 2 : w / 2;
            var backup = new Backup();
            Span<PutBits> bak = backup;
            _pb.AsSpan(0, level).CopyTo(bak);
            int s = EncodeBlock(src, so, rf, ro, dst, d0, stride, level - 1, threshold >> 1);
            s += EncodeBlock(src, so + offset, rf, ro + offset, dst, d0 + offset, stride, level - 1, threshold >> 1);
            s += lambda;
            if (s < bestScore) (bestScore, split) = (s, true);
            else bak[..level].CopyTo(_pb);
        }
        ref var pb = ref _pb[level];
        if (level > 0) pb.Put(1, split ? 1 : 0);
        if (split) return bestScore;
        pb.Put(multi[2 * (1 + bestCount) + 1], (int)multi[2 * (1 + bestCount)]);
        pb.Put(mean[2 * (mo + bestMean) + 1], (int)mean[2 * (mo + bestMean)]);
        for (int i = 0; i < bestCount; i++) pb.Put(4, vectors[i]);
        var res = block.Slice(bestCount * 256, size);
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> a = src.AsSpan(so + y * stride, w);
            ReadOnlySpan<short> r = res.Slice(y * w, w);
            var d = dst.AsSpan(d0 + y * stride, w);
            for (int x = 0; x < d.Length; x++) d[x] = (byte)(a[x] - r[x] + bestMean);
        }
        return bestScore;
    }

    [InlineArray(6)]
    private struct Backup
    {
        private PutBits _e;
    }
}
