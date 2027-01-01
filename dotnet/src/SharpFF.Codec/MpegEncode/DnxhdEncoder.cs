// Port of libavcodec/dnxhdenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dnxhd;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.MpegEncode;

/// <summary>VC-3: DNxHD and DNxHR. Like in C only the options and the 8 bit quantiser of the mpegvideo encoder are used.</summary>
internal sealed class DnxhdEncoder : MpvEnc
{
    private const int LambdaBits = 10, Qmat10Shift = 18;
    private static readonly byte[] s_inverseZigZag = Invert();

    private readonly int _profile, _depth, _cid, _clv, _frameSize, _unitSize, _dataOffset, _maxBits, _qmax, _mbW, _mbH, _mbNum;
    private readonly bool _is444, _rgb, _acf, _interlaced, _hr, _rd;
    private readonly DnxhdCid _table;
    /// <summary>[(level &lt;&lt; 1 | run != 0) + _vlcBias] and [run]: code &lt;&lt; 8 | length.</summary>
    private readonly uint[] _vlc, _run = new uint[64], _dc = new uint[16];
    private readonly int _vlcBias;
    private readonly byte[] _scan;

    // bits and squared error of all macroblocks per quantiser, made when first needed
    private readonly int[]?[] _bits, _ssd;
    private readonly int[] _zero, _mbQ, _mbBits, _sliceSize;
    private (int Value, int Mb)[] _cmp = [], _cmpTmp = [];
    private readonly int[] _buckets = new int[1024];
    private readonly short[] _blocks = new short[12 * 64];
    private readonly byte[] _edge = new byte[3 * 32 * 16];
    private readonly int[] _lastDc = new int[3];
    private int _q = 1, _lambda = 2 << LambdaBits, _field;

    private static byte[] Invert()
    {
        var r = new byte[64];
        for (int i = 0; i < 64; i++) r[Mpeg12Data.ZigZag[i]] = (byte)i;
        return r;
    }

    public DnxhdEncoder(CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o)
    {
        _profile = Reader.Int("profile", 0, 0, 5, ("dnxhd", 0), ("dnxhr_lb", 1), ("dnxhr_sq", 2), ("dnxhr_hq", 3), ("dnxhr_hqx", 4), ("dnxhr_444", 5));
        int bias = Reader.Int("ibias", 0); // like in C only the matrices of the 8 bit MMX quantiser use it
        bool nitris = Reader.Bool("nitris_compat");
        _qmax = Reader.Has("qmax") ? Opt.QMax : 1024;
        var fmt = par.PixelFormat;
        _depth = fmt == PixelFormat.Yuv422p ? 8 : 10;
        bool full = fmt is PixelFormat.Yuv444p10le or PixelFormat.Gbrp10le;
        if (_profile == 5 != full) throw Invalid("pixel format is incompatible with DNxHD profile");
        if (_profile == 4 && fmt != PixelFormat.Yuv422p10le) throw Invalid("pixel format is incompatible with DNxHR HQX profile");
        if (_profile is >= 1 and <= 3 && fmt != PixelFormat.Yuv422p) throw Invalid("pixel format is incompatible with DNxHR LB/SQ/HQ profile");
        _is444 = _profile == 5;
        _rgb = fmt == PixelFormat.Gbrp10le;
        _hr = _profile != 0;
        _interlaced = Has(Flag.IlDct);
        _cid = _hr ? 1275 - _profile : FindCid();
        if (_cid == 0) throw Invalid("video parameters incompatible with DNxHD");
        _clv = ColorVolume();
        _acf = fmt == PixelFormat.Yuv444p10le && _clv == 0;
        int w = par.Width, h = par.Height;
        if (w < 256 || h < 120) throw Invalid("Input dimensions too small, input must be at least 256x120");
        if (w > 65535 || h > 65535) throw Invalid("Input dimensions too large");
        if (_interlaced && _hr) throw Invalid("Interlaced encoding is not supported for DNxHR profiles.");
        if (Opt.Trellis != 0 && _depth == 8) throw SharpFFException.NotSupported("trellis quantisation for 8 bit DNxHD");
        if (_qmax <= 1) throw Invalid("qmax must be at least 2");
        _table = DnxhdTables.Get((uint)_cid)!;
        _rd = Opt.Mbd == 2;
        _mbW = (w + 15) / 16;
        _mbH = (h + 15) / 16 >> (_interlaced ? 1 : 0);
        _mbNum = _mbW * _mbH;
        _frameSize = DnxhdTables.FrameSize((uint)_cid, w, h);
        _unitSize = _table.CodingUnitSize != 0 ? _table.CodingUnitSize : _frameSize;
        _dataOffset = _mbH > 68 ? 0x170 + (_mbH << 2) : 0x280;
        _maxBits = (_unitSize - _dataOffset - 4 - (nitris ? 1600 : 0)) * 8;
        (_bits, _ssd) = (new int[_qmax + 1][], new int[_qmax + 1][]);
        (_zero, _mbQ, _mbBits, _sliceSize) = (new int[_mbNum], new int[_mbNum], new int[_mbNum], new int[_mbH]);
        if (!_rd) (_cmp, _cmpTmp) = (new (int, int)[_mbNum], new (int, int)[_mbNum]);

        H263Aic = Main.MbIntra = true;
        InitTransforms();
        InitMatrices(bias);
        IntraScan = new(Mpeg12Data.ZigZag, Perm);
        _scan = _depth == 8 ? IntraScan.Perm : Mpeg12Data.ZigZag.ToArray();
        _vlcBias = 2 << _depth + 2;
        _vlc = new uint[2 * _vlcBias + 4];
        InitVlc();

        Par.Profile = _profile;
        Par.BitRate = Opt.BitRate;
        Par.BitsPerRawSample = _depth;
        if (_hr) Par.CodecTag = Bytes.Tag("AVdh");
    }

    protected override MpvEnc NewInstance(CodecParameters par, Rational timeBase, CodecOptions options) => new DnxhdEncoder(par, timeBase, options);
    protected override void Setup() { }
    protected override void EncodePictureHeader() { }
    public override void EncodeMacroblock(MpvContext s, int motionX, int motionY) { }
    protected override void Drain() { }

    // ---------------------------------------------------------------- initialisation

    /// <summary>ff_dnxhd_find_cid for the fixed sizes.</summary>
    private int FindCid()
    {
        long mbs = Opt.BitRate / 1000000;
        if (mbs == 0) return 0;
        for (var t = DnxhdTables.Variants; t.Length > 0; t = t[10..])
        {
            if (t[1] != Par.Width || t[2] != Par.Height || (t[3] & 1) != 0 != _interlaced || (t[3] & 4) != 0 || t[4] != _depth) continue;
            if (Opt.Strict > -2 && (t[3] & 2) != 0) continue;
            for (int i = 5; i < 10; i++) if (t[i] == mbs) return t[0];
        }
        return 0;
    }

    /// <summary>dnxhd_color_volume: 0 BT.709, 1 BT.2020 NCL, 2 BT.2020 CL, 3 out of band.</summary>
    private int ColorVolume()
    {
        int pri = Par.ColorPrimaries, trc = Par.ColorTransfer;
        int clv = _rgb ? pri == 9 ? 1 : 0 : Par.ColorSpace switch { 1 or 2 => 0, 9 => 1, 10 => 2, _ => 3 };
        if (clv == 3 || Par.ColorRange == ColorRange.Jpeg || clv != 0 && !_hr || pri != 2 && pri != (clv != 0 ? 9 : 1)) return 3;
        if (trc is 16 or 18) return clv == 1 ? 1 : 3;
        return trc is 2 or 1 or 6 or 14 or 15 ? clv : 3;
    }

    /// <summary>dnxhd_init_qmat.</summary>
    private void InitMatrices(int bias)
    {
        (QIntra, QChroma) = (new int[(_qmax + 1) * 64], new int[(_qmax + 1) * 64]);
        var luma = _table.LumaWeight;
        var chroma = _table.ChromaWeight;
        if (_depth == 10)
        {
            for (int q = 1; q <= _qmax; q++)
                for (int i = 1; i < 64; i++)
                {
                    int j = q * 64 + Mpeg12Data.ZigZag[i];
                    QIntra[j] = (1 << (Qmat10Shift + 1)) / (q * luma[i]);
                    QChroma[j] = (1 << (Qmat10Shift + 1)) / (q * chroma[i]);
                }
            return;
        }
        (QIntra16, QChroma16) = (new short[(_qmax + 1) * 128], new short[(_qmax + 1) * 128]);
        var m = new ushort[64];
        m[0] = 1;
        for (int i = 1; i < 64; i++) m[Perm[Mpeg12Data.ZigZag[i]]] = luma[i];
        ConvertMatrix(QIntra, QIntra16, m, bias, 1, _qmax);
        for (int i = 1; i < 64; i++) m[Perm[Mpeg12Data.ZigZag[i]]] = chroma[i];
        ConvertMatrix(QChroma, QChroma16, m, bias, 1, _qmax);
        for (int i = 64; i < QIntra.Length; i++) (QIntra[i], QChroma[i]) = (QIntra[i] << 2, QChroma[i] << 2);
        for (int i = 128; i < QIntra16.Length; i++) (QIntra16[i], QChroma16[i]) = ((short)(QIntra16[i] << 2), (short)(QChroma16[i] << 2));
    }

    /// <summary>dnxhd_init_vlc.</summary>
    private void InitVlc()
    {
        int max = 1 << _depth + 2;
        for (int level = -max; level < max; level++)
            for (int run = 0; run < 2; run++)
            {
                int alevel = Math.Abs(level), offset = 0;
                if (alevel > 64)
                {
                    offset = (alevel - 1) >> 6;
                    alevel -= offset << 6;
                }
                uint code = 0;
                int bits = 0;
                for (int j = 0; j < 257; j++)
                {
                    int info = _table.AcInfo[2 * j + 1];
                    if (_table.AcInfo[2 * j] >> 1 != alevel || offset != 0 && (info & 1) == 0 || run != 0 && (info & 2) == 0) continue;
                    (code, bits) = (_table.AcCodes[j], _table.AcLengths[j]);
                    if (alevel != 0) (code, bits) = (code << 1 | (level < 0 ? 1u : 0), bits + 1);
                    break;
                }
                if (offset != 0) (code, bits) = (code << _table.IndexBits | (uint)offset, bits + _table.IndexBits);
                _vlc[_vlcBias + (level * 2 | run)] = code << 8 | (uint)bits;
            }
        for (int i = 0; i < 62; i++) _run[_table.Runs[i]] = (uint)(_table.RunCodes[i] << 8 | _table.RunLengths[i]);
        for (int i = 0; i < _table.DcLengths.Length; i++) _dc[i] = (uint)(_table.DcCodes[i] << 8 | _table.DcLengths[i]);
    }

    // ---------------------------------------------------------------- macroblocks

    /// <summary>dnxhd_get_blocks.</summary>
    private void GetBlocks(Frame f, int mbX, int mbY)
    {
        int shift = _depth == 8 ? 0 : 1, bw = 8 << shift, h = Par.Height, w = Par.Width, x = 16 * mbX, y = 16 * mbY;
        bool edge = _hr && (x + 16 > w || y + 16 > h), last1080 = mbY + 1 == _mbH && h == 1080;
        for (int c = 0; c < 3; c++)
        {
            int plane = _rgb ? c == 0 ? 2 : c - 1 : c, stride = f.Stride(plane);
            var src = f.Data(plane);
            if (_interlaced)
            {
                if (_field != 0) src = src[stride..];
                stride *= 2;
            }
            bool wide = c == 0 || _is444;
            int width = wide ? 2 * bw : bw, o = y * stride + mbX * width;
            ReadOnlySpan<byte> s;
            if (edge)
            {
                int pw = Math.Min(((wide ? w - x : (w - x + 1) / 2)) << shift, width), ph = Math.Min(h - y, 16);
                var e = _edge.AsSpan(c * 512, 512);
                for (int i = 0; i < 16; i++)
                {
                    var row = e.Slice(i * 32, width);
                    src.Slice(o + Math.Min(i, ph - 1) * stride, pw).CopyTo(row);
                    if (shift == 0) row[pw..].Fill(row[pw - 1]);
                    else
                        for (int k = pw; k < width; k += 2) (row[k], row[k + 1]) = (row[pw - 2], row[pw - 1]);
                }
                s = e;
                stride = 32;
            }
            else s = src[o..];
            int first = _is444 ? 2 * c : c == 0 ? 0 : c + 1, second = _is444 ? 6 + 2 * c : first + 4;
            Load(first, s, stride, 8);
            if (wide) Load(first + 1, s[bw..], stride, 8);
            if (last1080 && !_is444 && !_interlaced)
            {
                _blocks.AsSpan(second * 64, wide ? 128 : 64).Clear();
                continue;
            }
            int rows = last1080 && !_is444 ? 4 : 8;
            s = s[(8 * stride)..];
            Load(second, s, stride, rows);
            if (wide) Load(second + 1, s[bw..], stride, rows);
        }
    }

    /// <summary>get_pixels and get_pixels_8x4_sym (rows = 4: the lower half mirrors the upper).</summary>
    private void Load(int n, ReadOnlySpan<byte> s, int stride, int rows)
    {
        var d = _blocks.AsSpan(n * 64, 64);
        for (int i = 0; i < 8; i++)
        {
            int y = (i < rows ? i : 7 - i) * stride;
            var v = _depth == 8 ? Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s[y..])).AsByte()).AsInt16() : Vector128.Create(s.Slice(y, 16)).AsInt16();
            v.CopyTo(d[(8 * i)..]);
        }
    }

    private int Component(int i) => _is444 ? (i >> 1) % 3 : (i & 3) < 2 ? 0 : (i & 3) - 1;

    private int Quantise(Span<short> block, bool chroma, int q) => _depth == 8 ? Main.DctQuantize(block, chroma ? 4 : 0, q, out _)
        : _hr ? Quantise444(block, chroma, q) : Quantise10(block, chroma, q);

    /// <summary>dnxhd_10bit_dct_quantize_444.</summary>
    private int Quantise444(Span<short> block, bool chroma, int q)
    {
        Fdct.Int10(block);
        block = block[..64];
        int dc = Math.Clamp(block[0] + 2 >> 2, 0, 8191);
        var qmat = (chroma ? QChroma : QIntra).AsSpan(q * 64, 64);
        ulong nonZero = 0;
        if (Avx2.IsSupported)
        {
            for (int i = 0; i < 64; i += 8)
            {
                var v = Avx2.ConvertToVector256Int32(Vector128.Create((ReadOnlySpan<short>)block.Slice(i, 8))) * Vector256.Create((ReadOnlySpan<int>)qmat.Slice(i, 8));
                var neg = v >> 31;
                var a = Vector256.Abs(v) >>> 16;
                a = Vector256.Min(a, Vector256.Create(4095) - neg);
                a = (a ^ neg) - neg;
                nonZero |= (ulong)(~Vector256.Equals(a, default).ExtractMostSignificantBits() & 0xFF) << i;
                Vector256.Narrow(a, a).GetLower().CopyTo(block[i..]);
            }
        }
        else
        {
            for (int i = 0; i < 64; i++)
            {
                int level = block[i] * qmat[i];
                level = level > 0 ? Math.Min(level >> 16, 4095) : -Math.Min(-level >> 16, 4096);
                if (level != 0) nonZero |= 1UL << i;
                block[i] = (short)level;
            }
        }
        block[0] = (short)dc;
        return LastIndex(nonZero);
    }

    private static int LastIndex(ulong nonZero)
    {
        int last = 0;
        for (nonZero &= ~1UL; nonZero != 0; nonZero &= nonZero - 1) last = Math.Max(last, s_inverseZigZag[BitOperations.TrailingZeroCount(nonZero)]);
        return last;
    }

    /// <summary>dnxhd_10bit_dct_quantize.</summary>
    private int Quantise10(Span<short> block, bool chroma, int q)
    {
        Fdct.Int10(block);
        block = block[..64];
        int dc = Math.Clamp(block[0] + 2 >> 2, 0, 8191);
        var qmat = (chroma ? QChroma : QIntra).AsSpan(q * 64, 64);
        ulong nonZero = 0;
        if (Avx2.IsSupported)
            for (int i = 0; i < 64; i += 8)
            {
                var v = Avx2.ConvertToVector256Int32(Vector128.Create((ReadOnlySpan<short>)block.Slice(i, 8)));
                var neg = v >> 31;
                var a = (Vector256.Abs(v) * Vector256.Create((ReadOnlySpan<int>)qmat.Slice(i, 8))) >> Qmat10Shift;
                nonZero |= (ulong)(~Vector256.Equals(a, default).ExtractMostSignificantBits() & 0xFF) << i;
                a = (a ^ neg) - neg;
                Vector256.Narrow(a, a).GetLower().CopyTo(block[i..]);
            }
        else
            for (int i = 0; i < 64; i++)
            {
                int level = Math.Abs((int)block[i]) * qmat[i] >> Qmat10Shift;
                if (level != 0) nonZero |= 1UL << i;
                block[i] = (short)(block[i] < 0 ? -level : level);
            }
        block[0] = (short)dc;
        return LastIndex(nonZero);
    }

    /// <summary>dnxhd_unquantize_c, the inverse transform and dnxhd_ssd_block.</summary>
    private int Distortion(ReadOnlySpan<short> block, ReadOnlySpan<short> source, int n, int q, int last)
    {
        Span<short> t = stackalloc short[64];
        block[..64].CopyTo(t);
        bool luma = _is444 ? n % 6 < 2 : (n & 2) == 0;
        var weight = luma ? _table.LumaWeight : _table.ChromaWeight;
        int neutral = _depth == 10 ? 8 : 32, shift = _depth == 10 ? 4 : 6;
        for (int i = 1; i <= last; i++)
        {
            int j = _scan[i], level = t[j];
            if (level == 0) continue;
            int a = (2 * Math.Abs(level) + 1) * q * weight[i];
            if (weight[i] != neutral) a += neutral;
            a >>= shift;
            t[j] = (short)(level < 0 ? -a : a);
        }
        if (_depth == 10) DnxhdIdct.Transform10(t);
        else if (IdctAlgo == IdctKind.Simple) SimpleIdct.Transform(t, true);
        else if (IdctAlgo == IdctKind.Int) JRevDct.Transform(t);
        else if (IdctAlgo == IdctKind.Faan) FaanIdct.Transform(t);
        else throw SharpFFException.NotSupported("the Xvid IDCT for DNxHD"); // C fails an assertion
        var sum = Vector256<int>.Zero;
        for (int i = 0; i < 64; i += 16)
        {
            var d = Vector256.Create((ReadOnlySpan<short>)t.Slice(i, 16)) - Vector256.Create(source.Slice(i, 16));
            var (lo, hi) = Vector256.Widen(d);
            sum += lo * lo + hi * hi;
        }
        return Vector256.Sum(sum);
    }

    /// <summary>dnxhd_calc_bits_thread for all rows.</summary>
    private void CalcBits(Frame f, int q)
    {
        var bits = _bits[q] ??= new int[_mbNum];
        int[]? ssd = _rd ? _ssd[q] ??= new int[_mbNum] : null;
        int blocks = _is444 ? 12 : 8, mb = 0;
        Span<short> block = stackalloc short[64];
        ReadOnlySpan<byte> scan = _scan.AsSpan(0, 64);
        for (int mbY = 0; mbY < _mbH; mbY++)
        {
            _lastDc.AsSpan().Fill(1 << _depth + 2);
            for (int mbX = 0; mbX < _mbW; mbX++, mb++)
            {
                GetBlocks(f, mbX, mbY);
                int n = 12 + (_is444 ? 16 : 8) * (int)(_vlc[_vlcBias] & 0xFF), error = 0; // 16 like C, although 4:4:4 has 12 blocks
                for (int i = 0; i < blocks; i++)
                {
                    ReadOnlySpan<short> source = _blocks.AsSpan(i * 64, 64);
                    source.CopyTo(block);
                    int c = Component(i), last = Quantise(block, c > 0, q), prev = 0;
                    for (int k = 1; k <= last && k < scan.Length; k++)
                    {
                        int level = block[scan[k] & 63];
                        if (level == 0) continue;
                        int run = k - prev - 1;
                        prev = k;
                        n += (int)(_vlc[_vlcBias + (level * 2 | (run != 0 ? 1 : 0))] & 0xFF) + (int)(_run[run & 63] & 0xFF);
                    }
                    int size = 32 - BitOperations.LeadingZeroCount((uint)Math.Abs(block[0] - _lastDc[c]));
                    n += (int)(_dc[size] & 0xFF) + size;
                    _lastDc[c] = block[0];
                    if (ssd != null) error += Distortion(block, source, i, q, last);
                }
                bits[mb] = n;
                if (ssd != null) ssd[mb] = error;
            }
        }
    }

    /// <summary>dnxhd_encode_thread for one row.</summary>
    private void EncodeRow(Frame f, byte[] buf, int offset, int mbY)
    {
        var pb = new PutBits(buf, offset, _sliceSize[mbY]);
        _lastDc.AsSpan().Fill(1 << _depth + 2);
        int blocks = _is444 ? 12 : 8;
        ReadOnlySpan<byte> scan = _scan.AsSpan(0, 64);
        for (int mbX = 0; mbX < _mbW; mbX++)
        {
            int q = _mbQ[mbY * _mbW + mbX];
            pb.Put(11, q);
            pb.Put(1, _acf ? 1 : 0);
            GetBlocks(f, mbX, mbY);
            for (int i = 0; i < blocks; i++)
            {
                var block = _blocks.AsSpan(i * 64, 64);
                int c = Component(i), last = Quantise(block, c > 0, q), prev = 0, diff = block[0] - _lastDc[c];
                _lastDc[c] = block[0];
                int size = 32 - BitOperations.LeadingZeroCount((uint)Math.Abs(diff));
                uint v = _dc[size];
                pb.Put((int)(v & 0xFF) + size, (v >> 8) << size | (uint)(diff + (diff >> 31) & (1 << size) - 1));
                for (int k = 1; k <= last && k < scan.Length; k++)
                {
                    int level = block[scan[k] & 63];
                    if (level == 0) continue;
                    int run = k - prev - 1;
                    prev = k;
                    v = _vlc[_vlcBias + (level * 2 | (run != 0 ? 1 : 0))];
                    pb.Put((int)(v & 0xFF), v >> 8);
                    if (run == 0) continue;
                    v = _run[run & 63];
                    pb.Put((int)(v & 0xFF), v >> 8);
                }
                v = _vlc[_vlcBias];
                pb.Put((int)(v & 0xFF), v >> 8);
            }
        }
        pb.Flush();
        if (pb.Pos > pb.End) throw Invalid("DNxHD slice too large");
        buf.AsSpan(pb.Pos, pb.End - pb.Pos).Clear();
    }

    /// <summary>dnxhd_mb_var_thread for all rows.</summary>
    private void MbVariance(Frame f)
    {
        int w = Par.Width, h = Par.Height >> (_interlaced ? 1 : 0), stride = f.Stride(0), mb = 0;
        ReadOnlySpan<byte> src = f.Data(0); // luma or green
        if (_interlaced)
        {
            if (_field != 0) src = src[stride..];
            stride *= 2;
        }
        for (int mbY = 0; mbY < _mbH; mbY++)
            for (int mbX = 0; mbX < _mbW; mbX++, mb++)
            {
                int bw = Math.Min(w - 16 * mbX, 16), bh = Math.Min(h - 16 * mbY, 16);
                uint sum = 0, squares = 0;
                for (int y = 0; y < bh; y++)
                {
                    int o = (16 * mbY + y) * stride;
                    if (_depth == 8)
                    {
                        var row = src.Slice(o + 16 * mbX, bw);
                        if (bw == 16)
                        {
                            var (lo, hi) = Vector128.Widen(Vector128.Create(row));
                            sum += Vector128.Sum(lo + hi);
                            (lo, hi) = (lo * lo, hi * hi);
                            squares += Vector128.Sum(Vector128.WidenLower(lo) + Vector128.WidenUpper(lo) + Vector128.WidenLower(hi) + Vector128.WidenUpper(hi));
                        }
                        else
                            foreach (byte v in row) (sum, squares) = (sum + v, squares + (uint)(v * v));
                    }
                    else
                    {
                        // like C, only the 4 highest of the 10 bits are used
                        var row = src.Slice(o + 32 * mbX, 2 * bw);
                        for (int x = 0; x < bw; x++)
                        {
                            uint v = (uint)BinaryPrimitives.ReadUInt16LittleEndian(row[(2 * x)..]) >> 6;
                            (sum, squares) = (sum + v, squares + v * v);
                        }
                    }
                }
                _cmp[mb] = (_depth == 8 ? (int)(squares - (sum * sum >> 8) + 128 >> 8) : (int)(squares >> 8) - (int)(sum >> 8) * (int)(sum >> 8), mb);
            }
    }

    // ---------------------------------------------------------------- rate control

    /// <summary>dnxhd_encode_rdo.</summary>
    private bool EncodeRdo(Frame f)
    {
        for (_q = 1; _q < _qmax; _q++) CalcBits(f, _q);
        _q--;
        int up = 2 << LambdaBits, down = up, lambda = _lambda, lastLower = int.MaxValue, lastHigher = 0;
        while (true)
        {
            int bits = 0;
            bool end = false;
            if (lambda == lastHigher)
            {
                lambda++;
                end = true;
            }
            for (int y = 0; y < _mbH; y++)
            {
                for (int mb = y * _mbW; mb < (y + 1) * _mbW; mb++)
                {
                    uint min = uint.MaxValue;
                    int best = 1, rc = 0;
                    for (int q = 1; q < _qmax; q++)
                    {
                        uint score = (uint)(_bits[q]![mb] * lambda) + ((uint)_ssd[q]![mb] << LambdaBits);
                        if (score < min) (min, best, rc) = (score, q, _bits[q]![mb]);
                    }
                    bits += rc;
                    _mbQ[mb] = best;
                    _mbBits[mb] = rc;
                }
                bits = bits + 31 & ~31;
                if (bits > _maxBits) break;
            }
            if (end)
            {
                if (bits > _maxBits) return false;
                break;
            }
            if (bits < _maxBits)
            {
                lastLower = Math.Min(lambda, lastLower);
                if (lastHigher != 0) lambda = lambda + lastHigher >> 1;
                else lambda -= down;
                down = (int)Math.Min(down * 5L, int.MaxValue);
                up = 1 << LambdaBits;
                lambda = Math.Max(1, lambda);
                if (lambda == lastLower) break;
            }
            else
            {
                lastHigher = Math.Max(lambda, lastHigher);
                if (lastLower != int.MaxValue) lambda = lambda + lastLower >> 1;
                else if ((long)lambda + up > int.MaxValue) return false;
                else lambda += up;
                up = (int)Math.Min(up * 5L, int.MaxValue);
                down = 1 << LambdaBits;
            }
        }
        _lambda = lambda;
        return true;
    }

    /// <summary>dnxhd_find_qscale.</summary>
    private bool FindQScale(Frame f)
    {
        int up = 1, down = 1, lastHigher = 0, lastLower = int.MaxValue, q = _q;
        while (true)
        {
            _q = q;
            CalcBits(f, q);
            int bits = 0;
            for (int y = 0; y < _mbH; y++)
            {
                foreach (int b in _bits[q].AsSpan(y * _mbW, _mbW)) bits += b;
                bits = bits + 31 & ~31;
                if (bits > _maxBits) break;
            }
            if (bits < _maxBits)
            {
                if (q == 1) return true;
                if (lastHigher == q - 1)
                {
                    q = lastHigher;
                    break;
                }
                lastLower = Math.Min(q, lastLower);
                if (lastHigher != 0) q = q + lastHigher >> 1;
                else q -= down++;
                if (q < 1) q = 1;
                up = 1;
            }
            else
            {
                if (lastLower == q + 1) break;
                lastHigher = Math.Max(q, lastHigher);
                if (lastLower != int.MaxValue) q = q + lastLower >> 1;
                else q += up++;
                down = 1;
                if (q >= _qmax) return false;
            }
        }
        _q = q;
        return true;
    }

    private static int Bucket(int v, int pass) => 255 - (v >> 8 * pass & 255);

    /// <summary>radix_sort: stable, descending.</summary>
    private void Sort()
    {
        var b = _buckets;
        b.AsSpan().Clear();
        foreach (var (v, _) in _cmp)
            for (int i = 0; i < 4; i++) b[i << 8 | Bucket(v, i)]++;
        for (int i = 0; i < 4; i++)
        {
            int offset = 0;
            for (int j = 0; j < 256; j++) (b[i << 8 | j], offset) = (offset, offset + b[i << 8 | j]);
        }
        int passes = b[2 << 8 | 255] != 0 || b[3 << 8 | 255] != 0 ? 4 : 2;
        for (int i = 0; i < passes; i++)
        {
            foreach (var e in _cmp) _cmpTmp[b[i << 8 | Bucket(e.Value, i)]++] = e;
            (_cmp, _cmpTmp) = (_cmpTmp, _cmp);
        }
    }

    /// <summary>dnxhd_encode_fast.</summary>
    private bool EncodeFast(Frame f)
    {
        if (!FindQScale(f)) return false;
        int[] cur = _bits[_q]!, next = _bits[_q + 1] ?? _zero;
        int max = 31 * _mbH;
        foreach (int v in cur) max += v;
        _mbQ.AsSpan().Fill(_q);
        cur.CopyTo(_mbBits, 0);
        MbVariance(f);
        Sort();
        while (max > _maxBits)
        {
            int before = max;
            bool raised = false;
            for (int x = 0; x < _mbNum && max > _maxBits; x++)
            {
                int mb = _cmp[x].Mb;
                max -= cur[mb] - next[mb];
                if (_mbQ[mb] < _qmax - 1)
                {
                    _mbQ[mb]++;
                    raised = true;
                }
                _mbBits[mb] = next[mb];
            }
            if (max >= before && !raised) return false; // C loops forever here
        }
        return true;
    }

    // ---------------------------------------------------------------- pictures

    /// <summary>dnxhd_write_header.</summary>
    private void WriteHeader(Span<byte> b)
    {
        int il = _interlaced ? 1 : 0;
        b[.._dataOffset].Clear();
        BinaryPrimitives.WriteUInt16BigEndian(b[2..], (ushort)_dataOffset);
        b[4] = (byte)(_hr ? 3 : 1);
        b[5] = (byte)(_interlaced ? _field + 2 : 1);
        b[6] = 0x80;
        b[7] = 0xa0;
        BinaryPrimitives.WriteUInt16BigEndian(b[0x18..], (ushort)(Par.Height >> il));
        BinaryPrimitives.WriteUInt16BigEndian(b[0x1a..], (ushort)Par.Width);
        BinaryPrimitives.WriteUInt16BigEndian(b[0x1d..], (ushort)(Par.Height >> il));
        b[0x21] = (byte)(_depth == 10 ? 0x58 : 0x38);
        b[0x22] = (byte)(0x88 + (il << 2));
        BinaryPrimitives.WriteInt32BigEndian(b[0x28..], _cid);
        b[0x2c] = (byte)((1 - il) << 7 | (_is444 ? 1 << 6 : 0) | _clv << 1 | (_rgb || _acf ? 1 : 0));
        b[0x5f] = 1;
        b[0x167] = 2;
        BinaryPrimitives.WriteUInt16BigEndian(b[0x16a..], (ushort)(_mbH * 4 + 4));
        BinaryPrimitives.WriteUInt16BigEndian(b[0x16c..], (ushort)_mbH);
        b[0x16f] = 0x10;
    }

    private byte[] _out = [];

    protected override void Encode(Frame f)
    {
        if (f.Width != Par.Width || f.Height != Par.Height || f.PixelFormat != Par.PixelFormat) throw Invalid("dnxhd: the frame geometry changed");
        _field = (f.Flags & FrameFlags.Interlaced) != 0 && (f.Flags & FrameFlags.TopFieldFirst) == 0 ? 1 : 0;
        if (_out.Length == 0) _out = new byte[_frameSize + 64];
        for (int start = 0, unit = 0; unit < (_interlaced ? 2 : 1); unit++, start += _unitSize, _field ^= 1)
        {
            var b = _out.AsSpan(start, _unitSize);
            WriteHeader(b);
            if (!(_rd ? EncodeRdo(f) : EncodeFast(f))) throw Invalid("picture could not fit ratecontrol constraints, increase qmax");
            int offset = 0;
            for (int y = 0; y < _mbH; y++)
            {
                // dnxhd_setup_threads_slices
                int bits = 0;
                foreach (int v in _mbBits.AsSpan(y * _mbW, _mbW)) bits += v;
                _sliceSize[y] = (bits + 31 & ~31) >> 3;
                BinaryPrimitives.WriteInt32BigEndian(b[(0x170 + 4 * y)..], offset);
                offset += _sliceSize[y];
            }
            if (_dataOffset + offset + 4 > _unitSize) throw Invalid("DNxHD picture too large");
            for (int y = 0, o = start + _dataOffset; y < _mbH; o += _sliceSize[y++]) EncodeRow(f, _out, o, y);
            b[(_dataOffset + offset)..^4].Clear();
            BinaryPrimitives.WriteUInt32BigEndian(b[^4..], 0x600DC0DE);
        }
        var pkt = NewPacket();
        pkt.CopyFrom(_out.AsSpan(0, _frameSize));
        Span<byte> stats = stackalloc byte[8];
        stats.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(stats, _q * 118);
        stats[4] = 1;
        pkt.SetSideData(PacketSideDataType.QualityStats, stats.ToArray());
        (pkt.Pts, pkt.Dts, pkt.Duration, pkt.Flags) = (f.Pts, f.Pts, f.Duration, PacketFlags.Key);
        Output(pkt);
    }
}
