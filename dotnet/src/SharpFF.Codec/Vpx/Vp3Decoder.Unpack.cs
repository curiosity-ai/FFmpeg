// Port of libavcodec/vp3.c: block modes, motion vectors and coefficient tokens (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.Vpx;

internal sealed partial class Vp3Decoder
{
    // per fragment (8x8 block); planes follow each other
    private short[] _dc = [];
    private byte[] _method = [], _qpi = [];
    /// <summary>Luma and chroma vectors, x and y alternating.</summary>
    private readonly sbyte[][] _mv = [[], []];
    private byte[] _sbCoding = [], _mbCoding = [];
    /// <summary>16 fragments per superblock in coding order, -1 outside of the picture.</summary>
    private int[] _sbFragments = [];
    /// <summary>The coded fragments of all planes; those of key frames are kept.</summary>
    private int[] _coded = [], _keyCoded = [], _interCoded = [];
    private readonly int[] _codedStart = new int[3];
    private int _totalCoded;
    /// <summary>[plane][level]: blocks with coefficients at that level or higher.</summary>
    private readonly int[] _numCoded = new int[3 * 64];
    /// <summary>
    /// All tokens in bitstream order. The low 2 bits are the type: 0 end of block run (length in the other bits),
    /// 1 zero run (7 bits) and the next coefficient (7 bits), 2 coefficient.
    /// </summary>
    private short[] _tokens = [];
    private readonly int[] _tokenPos = new int[3 * 64];

    /// <summary>The 6 orders of the coding modes, 8 entries each.</summary>
    private static ReadOnlySpan<byte> ModeAlphabet =>
    [
        InterLastMv, InterPriorLast, InterPlusMv, InterNoMv, Intra, UsingGolden, GoldenMv, InterFourMv,
        InterLastMv, InterPriorLast, InterNoMv, InterPlusMv, Intra, UsingGolden, GoldenMv, InterFourMv,
        InterLastMv, InterPlusMv, InterPriorLast, InterNoMv, Intra, UsingGolden, GoldenMv, InterFourMv,
        InterLastMv, InterPlusMv, InterNoMv, InterPriorLast, Intra, UsingGolden, GoldenMv, InterFourMv,
        InterNoMv, InterLastMv, InterPriorLast, InterPlusMv, Intra, UsingGolden, GoldenMv, InterFourMv,
        InterNoMv, UsingGolden, InterLastMv, InterPriorLast, InterPlusMv, Intra, GoldenMv, InterFourMv,
    ];

    private void AllocTables()
    {
        _dc = new short[_fragCount];
        _method = new byte[_fragCount];
        _qpi = new byte[_fragCount];
        _mv[0] = new sbyte[2 * _fragStart[1]];
        _mv[1] = new sbyte[2 * (_fragStart[2] - _fragStart[1])];
        _sbCoding = new byte[Math.Max(_sbCount, YuvMacroblocks)];
        _mbCoding = new byte[_mbWidth * _mbHeight];
        _interCoded = new int[_fragCount];
        _tokens = new short[checked(_fragCount * 64 + 192)];
        _sbFragments = new int[_sbCount * 16];
        _keyCoded = new int[_fragCount];
        int j = 0, n = 0;
        for (int plane = 0; plane < 3; plane++)
        {
            int c = plane > 0 ? 1 : 0, w = plane > 0 ? _cSbWidth : _ySbWidth, h = plane > 0 ? _cSbHeight : _ySbHeight;
            for (int sb = 0; sb < w * h; sb++)
                for (int i = 0; i < 16; i++)
                {
                    int x = 4 * (sb % w) + HilbertX[i], y = 4 * (sb / w) + HilbertY[i];
                    bool inside = x < _fragWidth[c] && y < _fragHeight[c];
                    int f = _sbFragments[j++] = inside ? _fragStart[plane] + y * _fragWidth[c] + x : -1;
                    if (inside) _keyCoded[n++] = f;
                }
        }
    }

    private static int ReadRun(ref BitReader br)
    {
        int run = br.ReadVlc(s_superblockRun);
        return run == 34 ? 34 + (int)br.Read(12) : run;
    }

    private void UnpackSuperblocks(ref BitReader br)
    {
        Array.Fill(_mbCoding, Copy);
        if (_keyframe)
        {
            _coded = _keyCoded;
            _fragStart.CopyTo(_codedStart, 0);
            _totalCoded = _fragCount;
            for (int plane = 0; plane < 3; plane++) _numCoded.AsSpan(plane * 64, 64).Fill((plane < 2 ? _fragStart[plane + 1] : _fragCount) - _fragStart[plane]);
            return;
        }

        // superblocks that are partially coded
        int bit = br.ReadBit1() ^ 1, run = 0, partial = 0;
        for (int sb = 0; sb < _sbCount && br.BitsLeft > 0; sb += run)
        {
            if (_isTheora && run == MaxLongBitRun) bit = br.ReadBit1(); else bit ^= 1;
            run = ReadRun(ref br);
            if ((uint)run > (uint)(_sbCount - sb)) throw SharpFFException.InvalidData("Invalid partially coded superblock run length");
            _sbCoding.AsSpan(sb, run).Fill((byte)bit);
            if (bit != 0) partial += run;
        }
        // of the others those that are fully coded
        if (partial < _sbCount)
        {
            int decoded = 0, sb = 0;
            bit = br.ReadBit1() ^ 1;
            run = 0;
            while (decoded < _sbCount - partial && br.BitsLeft > 0)
            {
                if (_isTheora && run == MaxLongBitRun) bit = br.ReadBit1(); else bit ^= 1;
                run = ReadRun(ref br);
                for (int j = 0; j < run; sb++)
                {
                    if (sb >= _sbCount) throw SharpFFException.InvalidData("Invalid fully coded superblock run length");
                    if (_sbCoding[sb] != 0) continue;
                    _sbCoding[sb] = (byte)(2 * bit);
                    j++;
                }
                decoded += run;
            }
        }
        run = 0;
        if (partial > 0) bit = br.ReadBit1() ^ 1;

        _coded = _interCoded;
        int n = 0, start = 0, lumaCoded = 0;
        for (int plane = 0; plane < 3; plane++)
        {
            int first = n, end = start + (plane > 0 ? _cSbWidth * _cSbHeight : _ySbWidth * _ySbHeight);
            for (int i = start; i < end && br.BitsLeft > 0; i++)
            {
                if (br.BitsLeft < lumaCoded >> 2) throw SharpFFException.InvalidData("superblocks truncated");
                int coding = _sbCoding[i];
                foreach (int f in _sbFragments.AsSpan(i * 16, 16))
                {
                    if (f < 0) continue;
                    bool coded = coding != 0;
                    if (coding == 1)
                    {
                        if (run-- == 0)
                        {
                            bit ^= 1;
                            run = br.ReadVlc(s_fragmentRun);
                        }
                        coded = bit != 0;
                    }
                    if (coded) _coded[n++] = f; // the mode follows later
                    _method[f] = coded ? InterNoMv : Copy;
                }
            }
            start = end;
            _codedStart[plane] = first;
            if (plane == 0) lumaCoded = n;
            _numCoded.AsSpan(plane * 64, 64).Fill(n - first);
        }
        _totalCoded = n;
    }

    private void UnpackModes(ref BitReader br)
    {
        if (_keyframe)
        {
            Array.Fill(_method, Intra);
            return;
        }
        int scheme = (int)br.Read(3);
        Span<byte> alphabet = stackalloc byte[8];
        alphabet.Clear();
        if (scheme == 0)
            for (int i = 0; i < 8; i++) alphabet[(int)br.Read(3)] = (byte)i;
        else if (scheme < 7) ModeAlphabet.Slice((scheme - 1) * 8, 8).CopyTo(alphabet);

        int w = _fragWidth[0], cw = _fragWidth[1];
        for (int sb = 0; sb < _ySbWidth * _ySbHeight; sb++)
        {
            if (br.BitsLeft <= 0) throw SharpFFException.InvalidData("modes truncated");
            for (int j = 0; j < 4; j++)
            {
                int mbX = 2 * (sb % _ySbWidth) + (j >> 1), mbY = 2 * (sb / _ySbWidth) + ((j >> 1) + j & 1);
                if (mbX >= _mbWidth || mbY >= _mbHeight) continue;
                int luma = 2 * (mbY * w + mbX);
                ref byte coding = ref _mbCoding[mbY * _mbWidth + mbX];
                if (_method[luma] == Copy && _method[luma + 1] == Copy && _method[luma + w] == Copy && _method[luma + w + 1] == Copy)
                {
                    coding = InterNoMv;
                    continue;
                }
                byte mode = scheme == 7 ? (byte)br.Read(3) : alphabet[br.ReadVlc(s_modeCode) & 7];
                coding = mode;
                SetMode(luma, mode);
                SetMode(luma + 1, mode);
                SetMode(luma + w, mode);
                SetMode(luma + w + 1, mode);
                int cx = _shiftX != 0 ? 1 : 2, cy = _shiftY != 0 ? 1 : 2;
                for (int y = 0; y < cy; y++)
                    for (int x = 0; x < cx; x++)
                    {
                        int f = (mbY * cy + y) * cw + mbX * cx + x;
                        SetMode(_fragStart[1] + f, mode);
                        SetMode(_fragStart[2] + f, mode);
                    }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetMode(int fragment, byte mode)
    {
        ref byte m = ref _method[fragment];
        if (m != Copy) m = mode;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadVector(ref BitReader br, bool fixedCode) => fixedCode ? Vp3Tables.FixedMotionVector[(int)br.Read(6)] : br.ReadVlc(s_motionVector);

    private static int RShift(int v, int b) => v > 0 ? (v + (1 << b >> 1)) >> b : (v + (1 << b >> 1) - 1) >> b;

    private void UnpackVectors(ref BitReader br)
    {
        if (_keyframe) return;
        if (_version >= 2)
        {
            UnpackVp4Vectors(ref br);
            return;
        }
        bool fixedCode = br.ReadBit();
        Span<int> mx = stackalloc int[4], my = stackalloc int[4];
        int lastX = 0, lastY = 0, priorX = 0, priorY = 0, w = _fragWidth[0], cw = _fragWidth[1];
        sbyte[] luma = _mv[0], chroma = _mv[1];
        for (int sb = 0; sb < _ySbWidth * _ySbHeight; sb++)
        {
            if (br.BitsLeft <= 0) throw SharpFFException.InvalidData("motion vectors truncated");
            for (int j = 0; j < 4; j++)
            {
                int mbX = 2 * (sb % _ySbWidth) + (j >> 1), mbY = 2 * (sb / _ySbWidth) + ((j >> 1) + j & 1);
                if (mbX >= _mbWidth || mbY >= _mbHeight) continue;
                int coding = _mbCoding[mbY * _mbWidth + mbX];
                if (coding == Copy) continue;
                int frag = 2 * (mbY * w + mbX);
                switch (coding)
                {
                    case GoldenMv or InterPlusMv:
                        mx[0] = ReadVector(ref br, fixedCode);
                        my[0] = ReadVector(ref br, fixedCode);
                        if (coding == InterPlusMv) (priorX, priorY, lastX, lastY) = (lastX, lastY, mx[0], my[0]);
                        break;
                    case InterFourMv:
                        (priorX, priorY) = (lastX, lastY);
                        for (int k = 0; k < 4; k++)
                        {
                            mx[k] = my[k] = 0;
                            if (_method[frag + (k >> 1) * w + (k & 1)] == Copy) continue;
                            lastX = mx[k] = ReadVector(ref br, fixedCode);
                            lastY = my[k] = ReadVector(ref br, fixedCode);
                        }
                        break;
                    case InterLastMv: (mx[0], my[0]) = (lastX, lastY); break;
                    case InterPriorLast:
                        (mx[0], my[0]) = (priorX, priorY);
                        (priorX, priorY, lastX, lastY) = (lastX, lastY, mx[0], my[0]);
                        break;
                    default: mx[0] = my[0] = 0; break;
                }
                bool four = coding == InterFourMv;
                if (!four)
                {
                    mx[1..].Fill(mx[0]);
                    my[1..].Fill(my[0]);
                }
                for (int k = 0; k < 4; k++) Set(luma, frag + (k >> 1) * w + (k & 1), mx[k], my[k]);
                if (_shiftY != 0)
                {
                    if (four)
                    {
                        mx[0] = RShift(mx[0] + mx[1] + mx[2] + mx[3], 2);
                        my[0] = RShift(my[0] + my[1] + my[2] + my[3], 2);
                    }
                    Set(chroma, mbY * cw + mbX, mx[0] >> 1 | mx[0] & 1, my[0] >> 1 | my[0] & 1);
                }
                else if (_shiftX != 0)
                    for (int k = 0; k < 2; k++)
                    {
                        int x = mx[2 * k], y = my[2 * k];
                        if (four) (x, y) = (RShift(x + mx[2 * k + 1], 1), RShift(y + my[2 * k + 1], 1));
                        Set(chroma, (2 * mbY + k) * cw + mbX, x >> 1 | x & 1, y);
                    }
                else
                    for (int k = 0; k < 4; k++) Set(chroma, (2 * mbY + (k >> 1)) * cw + 2 * mbX + (k & 1), mx[k], my[k]);
            }
        }

        static void Set(sbyte[] mv, int fragment, int x, int y) => (mv[2 * fragment], mv[2 * fragment + 1]) = ((sbyte)x, (sbyte)y);
    }

    private void UnpackBlockQpis(ref BitReader br)
    {
        int blocks = _totalCoded;
        for (int q = 0; q < _numQps - 1 && blocks > 0; q++)
        {
            int i = 0, decoded = 0, atQ = 0, bit = br.ReadBit1() ^ 1, run = 0;
            do
            {
                if (run == MaxLongBitRun) bit = br.ReadBit1(); else bit ^= 1;
                run = ReadRun(ref br);
                decoded += run;
                if (bit == 0) atQ += run;
                for (int j = 0; j < run; i++)
                {
                    if (i >= _totalCoded) throw SharpFFException.InvalidData("invalid block quantizer run");
                    ref byte v = ref _qpi[_coded[i]];
                    if (v != q) continue;
                    v += (byte)bit;
                    j++;
                }
            } while (decoded < blocks && br.BitsLeft > 0);
            blocks -= atQ;
        }
    }

    /// <summary>Reads the tokens of one level of a plane; returns the rest of an end of block run for the next call.</summary>
    private int UnpackTokens(ref BitReader reader, Vlc vlc, int level, int plane, int eobRun, ref int pos)
    {
        var br = reader;
        var num = _numCoded.AsSpan(plane * 64, 64);
        int count = num[level], n = pos;
        if (count < 0) throw SharpFFException.InvalidData($"Invalid number of coefficients at level {level}");
        _tokenPos[plane * 64 + level] = n;
        var tokens = _tokens.AsSpan();
        var coded = _coded.AsSpan(_codedStart[plane]);
        int i = Math.Min(eobRun, count), ended = i;
        eobRun -= i;
        if (ended != 0) tokens[n++] = (short)(ended << 2); // a run that started before
        Span<int> longer = stackalloc int[66]; // number of zero runs that reach a level, as differences
        longer.Clear();
        while (i < count && br.BitsLeft > 0)
        {
            int token = br.ReadVlc(vlc);
            if ((uint)token <= 6)
            {
                int run = Vp3Tables.EobRun[2 * token], bits = Vp3Tables.EobRun[2 * token + 1];
                if (bits != 0) run += (int)br.Read(bits);
                if (run == 0) run = int.MaxValue;
                int here = Math.Min(run, count - i);
                tokens[n++] = (short)(here << 2);
                ended += here;
                i += here;
                eobRun = run - here;
                continue;
            }
            if (token < 0) throw SharpFFException.InvalidData($"Invalid token {token}");
            token &= 31;
            int extra = Vp3Tables.CoeffBits[token];
            int coeff = Vp3Tables.CoeffValues[Vp3Tables.CoeffOffsets[token] + (int)br.Read(extra)];
            int zeros = Vp3Tables.ZeroRunBase[token], zeroBits = Vp3Tables.ZeroRunBits[token];
            if (zeroBits != 0) zeros += (int)br.Read(zeroBits);
            if (zeros != 0)
            {
                tokens[n++] = (short)(coeff * 512 + (zeros << 2) + 1);
                longer[level + 1]--;
                longer[Math.Min(level + zeros, 64) + 1]++;
            }
            else
            {
                if (level == 0) _dc[coded[i]] = (short)coeff; // DC prediction needs raster order
                tokens[n++] = (short)(coeff * 4 + 2);
            }
            i++;
        }
        int d = -ended;
        for (int k = level + 1; k < 64; k++)
        {
            d += longer[k];
            num[k] += d;
        }
        pos = n;
        reader = br;
        return eobRun;
    }

    private void UnpackCoefficients(ref BitReader br)
    {
        if (br.BitsLeft < 16) throw SharpFFException.InvalidData("coefficients truncated");
        var vlc = _setup.CoeffVlc;
        int y = (int)br.Read(4), c = (int)br.Read(4), pos = 0;
        int run = UnpackTokens(ref br, vlc[y], 0, 0, 0, ref pos);
        if (br.BitsLeft < 8) throw SharpFFException.InvalidData("coefficients truncated");
        ReverseDcPrediction(0, _fragWidth[0], _fragHeight[0]);
        run = UnpackTokens(ref br, vlc[c], 0, 1, run, ref pos);
        run = UnpackTokens(ref br, vlc[c], 0, 2, run, ref pos);
        ReverseDcPrediction(_fragStart[1], _fragWidth[1], _fragHeight[1]);
        ReverseDcPrediction(_fragStart[2], _fragWidth[1], _fragHeight[1]);
        if (br.BitsLeft < 8) throw SharpFFException.InvalidData("coefficients truncated");
        y = (int)br.Read(4);
        c = (int)br.Read(4);
        for (int i = 1; i < 64; i++)
        {
            int group = i <= 5 ? 16 : i <= 14 ? 32 : i <= 27 ? 48 : 64;
            run = UnpackTokens(ref br, vlc[y + group], i, 0, run, ref pos);
            run = UnpackTokens(ref br, vlc[c + group], i, 1, run, ref pos);
            run = UnpackTokens(ref br, vlc[c + group], i, 2, run, ref pos);
        }
    }

    /// <summary>Multipliers of the up-left, up, up-right and left block by availability (8, 4, 2, 1).</summary>
    private static ReadOnlySpan<sbyte> Predictors =>
    [
        0, 0, 0, 0, 0, 0, 0, -128, 0, 0, -128, 0, 0, 0, 53, 75, 0, -128, 0, 0, 0, 64, 0, 64, 0, -128, 0, 0, 0, 0, 53, 75,
        -128, 0, 0, 0, 0, 0, 0, -128, 64, 0, 64, 0, 0, 0, 53, 75, 0, -128, 0, 0, -104, 116, 0, 116, 24, 80, 24, 0, -104, 116, 0, 116,
    ];

    /// <summary>Blocks predict only from blocks with the same reference frame.</summary>
    private static ReadOnlySpan<byte> FrameType => [1, 0, 1, 1, 1, 2, 2, 1, 3, 3, 3, 3, 3, 3, 3, 3];

    private void ReverseDcPrediction(int first, int width, int height)
    {
        Span<int> last = stackalloc int[4];
        last.Clear();
        int i = first;
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++, i++)
            {
                int type = FrameType[_method[i] & 15];
                if (type == 3) continue;
                int available = 0, vl = 0, vu = 0, vul = 0, vur = 0;
                if (x > 0 && FrameType[_method[i - 1] & 15] == type) (vl, available) = (_dc[i - 1], 1);
                if (y > 0)
                {
                    int u = i - width;
                    if (FrameType[_method[u] & 15] == type) (vu, available) = (_dc[u], available | 4);
                    if (x > 0 && FrameType[_method[u - 1] & 15] == type) (vul, available) = (_dc[u - 1], available | 8);
                    if (x + 1 < width && FrameType[_method[u + 1] & 15] == type) (vur, available) = (_dc[u + 1], available | 2);
                }
                int pred;
                switch (available)
                {
                    case 0: pred = last[type]; break;
                    case 1 or 9: pred = vl; break;
                    case 4 or 6 or 12: pred = vu; break;
                    case 2: pred = vur; break;
                    case 8: pred = vul; break;
                    default:
                        var m = Predictors.Slice(available * 4, 4);
                        pred = (m[0] * vul + m[1] * vu + m[2] * vur + m[3] * vl) / 128;
                        if (available is 13 or 15)
                        {
                            if (Math.Abs(pred - vu) > 128) pred = vu;
                            else if (Math.Abs(pred - vl) > 128) pred = vl;
                            else if (Math.Abs(pred - vul) > 128) pred = vul;
                        }
                        break;
                }
                last[type] = _dc[i] = (short)(_dc[i] + pred);
            }
    }

    /// <summary>Takes the tokens of the next block from the 64 levels; returns the index of its last coefficient.</summary>
    private int Dequantize(int fragment, int plane, int inter)
    {
        var q = _qmat.AsSpan((_qpi[fragment] * 6 + inter * 3 + plane) * 64, 64);
        var pos = _tokenPos.AsSpan(plane * 64, 64);
        ReadOnlySpan<byte> scan = _scan.AsSpan(0, 64);
        var block = _block.AsSpan(0, 64);
        var tokens = _tokens.AsSpan();
        int i = 0;
        do
        {
            ref int p = ref pos[i];
            int token = tokens[p];
            int type = token & 3;
            if (type == 2)
            {
                p++;
                int k = scan[i] & 63;
                block[k] = (short)((token >> 2) * q[k]);
                i++;
            }
            else if (type == 1)
            {
                p++;
                i += token >> 2 & 0x7f;
                if (i > 63) return i; // coefficient index overflow
                int k = scan[i] & 63;
                block[k] = (short)((token >> 9) * q[k]);
                i++;
            }
            else if (type == 0)
            {
                if (--token < 4) p++; // the run is used up
                else tokens[p] = (short)(token & ~3);
                goto End;
            }
            else return i;
        } while (i < 64);
        i--;
    End:
        block[0] = (short)(_dc[fragment] * _qmat[(inter * 3 + plane) * 64]);
        return i;
    }
}
