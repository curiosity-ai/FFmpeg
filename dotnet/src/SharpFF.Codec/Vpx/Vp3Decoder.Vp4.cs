// Port of the VP4 parts of libavcodec/vp3.c (LGPL-2.1-or-later).
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.Vpx;

internal sealed partial class Vp3Decoder
{
    private static readonly Vlc[] s_vp4Mv = Enumerable.Range(0, 14).Select(static i => PairVlc(6, Vp3Tables.Vp4MvVlc.Slice(i * 126, 126), -31)).ToArray();
    private static readonly Vlc[] s_vp4Pattern = [PatternVlc(0), PatternVlc(1)];

    private struct DcPredictor
    {
        public short Dc;
        public byte Type;
    }

    private const byte UndefinedType = 3;
    private DcPredictor[] _dcRow = [];
    private readonly DcPredictor[] _dcPred = new DcPredictor[36];
    private readonly Vlc[] _vp4Tables = new Vlc[2 * 64];
    private readonly byte[] _loop = new byte[12 * 12 + 16];

    private int ChromaMbWidth => (_width >> _shiftX) + 15 >> 4;
    private int ChromaMbHeight => (_height >> _shiftY) + 15 >> 4;
    private int YuvMacroblocks => _mbWidth * _mbHeight + 2 * ChromaMbWidth * ChromaMbHeight;

    private static Vlc PatternVlc(int table)
    {
        Span<byte> lengths = stackalloc byte[14];
        Span<uint> codes = stackalloc uint[14];
        for (int i = 0; i < 14; i++) (codes[i], lengths[i]) = (Vp3Tables.Vp4PatternVlc[(table * 14 + i) * 2], Vp3Tables.Vp4PatternVlc[(table * 14 + i) * 2 + 1]);
        return Vlc.Create(5, lengths, codes);
    }

    /// <summary>vp4_get_mb_count: a run of macroblocks, or more than there are on error.</summary>
    private static int ReadMbCount(ref BitReader br, int limit)
    {
        int v = 1, bits;
        while ((bits = (int)br.Peek(9)) == 0x1ff)
        {
            br.Skip(9);
            v += 256;
            if (v > limit) return v;
        }
        if (bits < 0x100)
        {
            br.Skip(1);
            return v;
        }
        int n = 0;
        while (n < 7 && bits >= 0x200 - (0x80 >> n)) n++;
        br.Skip(2 + n);
        return n == 0 ? v + 1 : v + (1 << n) + (int)br.Read(n);
    }

    private void UnpackVp4Macroblocks(ref BitReader br)
    {
        Array.Fill(_mbCoding, Copy);
        _totalCoded = 0;
        if (_keyframe) return;
        int total = YuvMacroblocks, bit = br.ReadBit1();
        bool partial = false;
        var coding = _sbCoding.AsSpan(0, total);
        for (int i = 0; i < total;)
        {
            if (br.BitsLeft <= 0) throw SharpFFException.InvalidData("macroblocks truncated");
            int run = ReadMbCount(ref br, total);
            if (run > total - i) throw SharpFFException.InvalidData("invalid run length");
            coding.Slice(i, run).Fill((byte)(2 * bit));
            bit ^= 1;
            partial |= bit != 0;
            i += run;
        }
        if (partial)
        {
            if (br.BitsLeft <= 0) throw SharpFFException.InvalidData("macroblocks truncated");
            bit = br.ReadBit1();
            int run = ReadMbCount(ref br, total);
            foreach (ref byte c in coding)
            {
                if (c != 0) continue;
                if (run == 0)
                {
                    bit ^= 1;
                    run = ReadMbCount(ref br, total);
                }
                c = (byte)bit;
                run--;
            }
            if (run != 0) throw SharpFFException.InvalidData("invalid run length");
        }

        int table = 0, n = 0;
        for (int plane = 0; plane < 3; plane++)
        {
            int c = plane > 0 ? 1 : 0, sbW = plane > 0 ? _cSbWidth : _ySbWidth, sbH = plane > 0 ? _cSbHeight : _ySbHeight;
            int mbW = plane > 0 ? ChromaMbWidth : _mbWidth, mbH = plane > 0 ? ChromaMbHeight : _mbHeight, w = _fragWidth[c], h = _fragHeight[c];
            for (int sb = 0; sb < sbW * sbH; sb++)
                for (int j = 0; j < 4; j++)
                {
                    int mbX = 2 * (sb % sbW) + (j >> 1), mbY = 2 * (sb / sbW) + ((j >> 1) ^ (j & 1));
                    if (mbX >= mbW || mbY >= mbH) continue;
                    int pattern = 0;
                    switch (coding[n++])
                    {
                        case 2: pattern = 15; break;
                        case 1:
                            int v = br.ReadVlc(s_vp4Pattern[table]);
                            if (v < 0) throw SharpFFException.InvalidData("invalid block pattern");
                            table = Vp3Tables.Vp4PatternTable[v];
                            pattern = v + 1;
                            break;
                    }
                    for (int k = 0; k < 4; k++)
                    {
                        int x = 2 * mbX + (k & 1), y = 2 * mbY + (k >> 1);
                        if (x >= w || y >= h) continue;
                        _method[_fragStart[plane] + y * w + x] = (pattern & 8 >> k) != 0 ? InterNoMv : Copy;
                    }
                }
        }
    }

    private static int ReadVp4Vector(ref BitReader br, int axis, int last)
    {
        int v = br.ReadVlc(s_vp4Mv[axis * 7 + Vp3Tables.Vp4MvTable[Math.Abs(last) & 31]]);
        return last < 0 ? -v : v;
    }

    /// <summary>unpack_vectors with the VP4 codes, for 4:2:0.</summary>
    private void UnpackVp4Vectors(ref BitReader br)
    {
        Span<int> mx = stackalloc int[4], my = stackalloc int[4];
        int lastX = 0, lastY = 0, priorX = 0, priorY = 0, goldX = 0, goldY = 0, w = _fragWidth[0], cw = _fragWidth[1];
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
                    case GoldenMv:
                        mx[0] = goldX = ReadVp4Vector(ref br, 0, goldX);
                        my[0] = goldY = ReadVp4Vector(ref br, 1, goldY);
                        break;
                    case InterPlusMv:
                        mx[0] = ReadVp4Vector(ref br, 0, lastX);
                        my[0] = ReadVp4Vector(ref br, 1, lastY);
                        (priorX, priorY, lastX, lastY) = (lastX, lastY, mx[0], my[0]);
                        break;
                    case InterFourMv:
                        (priorX, priorY) = (lastX, lastY);
                        for (int k = 0; k < 4; k++)
                        {
                            mx[k] = my[k] = 0;
                            if (_method[frag + (k >> 1) * w + (k & 1)] == Copy) continue;
                            lastX = mx[k] = ReadVp4Vector(ref br, 0, priorX);
                            lastY = my[k] = ReadVp4Vector(ref br, 1, priorY);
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
                for (int k = 0; k < 4; k++)
                {
                    int f = 2 * (frag + (k >> 1) * w + (k & 1)), i = four ? k : 0;
                    (luma[f], luma[f + 1]) = ((sbyte)mx[i], (sbyte)my[i]);
                }
                if (four)
                {
                    mx[0] = RShift(mx[0] + mx[1] + mx[2] + mx[3], 2);
                    my[0] = RShift(my[0] + my[1] + my[2] + my[3], 2);
                }
                if (_version == 2) (mx[0], my[0]) = (mx[0] >> 1 | mx[0] & 1, my[0] >> 1 | my[0] & 1);
                int cf = 2 * (mbY * cw + mbX);
                (chroma[cf], chroma[cf + 1]) = ((sbyte)mx[0], (sbyte)my[0]);
            }
        }
    }

    private void SetVp4TokenBase()
    {
        int pos = 0;
        for (int plane = 0; plane < 3; plane++)
        {
            int size = _fragWidth[plane > 0 ? 1 : 0] * _fragHeight[plane > 0 ? 1 : 0];
            for (int i = 0; i < 64; i++, pos += size) _tokenPos[plane * 64 + i] = pos;
        }
    }

    /// <summary>vp4_unpack_vlcs: the tokens of one block. eob counts the following blocks that end at each level.</summary>
    private void UnpackVp4Block(ref BitReader br, scoped ReadOnlySpan<Vlc> tables, scoped Span<int> pos, scoped Span<int> eob, int fragment)
    {
        var tokens = _tokens.AsSpan();
        int i = 0;
        while (eob[i] == 0)
        {
            if (br.BitsLeft < 1) throw SharpFFException.InvalidData("coefficients truncated");
            int token = br.ReadVlc(tables[i]);
            if ((uint)token <= 6)
            {
                int run = Vp3Tables.EobRun[2 * token], bits = Vp3Tables.EobRun[2 * token + 1];
                if (bits != 0) run += (int)br.Read(bits);
                if (run == 0) run = int.MaxValue;
                tokens[pos[i]++] = 0;
                eob[i] = run - 1;
                return;
            }
            if (token < 0) throw SharpFFException.InvalidData("invalid token");
            token &= 31;
            int coeff = Vp3Tables.CoeffValues[Vp3Tables.CoeffOffsets[token] + (int)br.Read(Vp3Tables.CoeffBits[token])];
            int zeros = Vp3Tables.ZeroRunBase[token], zeroBits = Vp3Tables.ZeroRunBits[token];
            if (zeroBits != 0) zeros += (int)br.Read(zeroBits);
            if (zeros != 0)
            {
                zeros = Math.Min(zeros, 64 - i);
                tokens[pos[i]++] = (short)(coeff * 512 + (zeros << 2) + 1);
                i += zeros;
            }
            else
            {
                if (i == 0) _dc[fragment] = (short)coeff;
                tokens[pos[i]++] = (short)(coeff * 4 + 2);
            }
            if (++i >= 64) return;
        }
        tokens[pos[i]++] = 0;
        eob[i]--;
    }

    private void UnpackVp4Coefficients(ref BitReader reader)
    {
        var br = reader;
        if (br.BitsLeft < 16) throw SharpFFException.InvalidData("coefficients truncated");
        var vlc = _setup.CoeffVlc;
        Span<int> dcTable = [(int)br.Read(4), (int)br.Read(4)], acTable = [(int)br.Read(4), (int)br.Read(4)];
        for (int t = 0; t < 2; t++)
            for (int i = 0; i < 64; i++)
                _vp4Tables[t * 64 + i] = vlc[i == 0 ? dcTable[t] : acTable[t] + (i <= 5 ? 16 : i <= 14 ? 32 : i <= 27 ? 48 : 64)];
        SetVp4TokenBase();
        Span<int> lastDc = stackalloc int[4], eob = stackalloc int[64];
        lastDc.Clear();
        if (_dcRow.Length < _ySbWidth * 4) _dcRow = new DcPredictor[_ySbWidth * 4];
        var pred = _dcPred.AsSpan();
        var undefined = new DcPredictor { Type = UndefinedType };
        for (int plane = 0; plane < 3; plane++)
        {
            int c = plane > 0 ? 1 : 0, w = _fragWidth[c], h = _fragHeight[c];
            eob.Clear();
            _dcRow.AsSpan().Fill(undefined);
            pred.Fill(undefined);
            var pos = _tokenPos.AsSpan(plane * 64, 64);
            for (int sbY = 0; sbY * 4 < h; sbY++)
                for (int sbX = 0; sbX * 4 < w; sbX++)
                {
                    _dcRow.AsSpan(sbX * 4, 4).CopyTo(pred[1..]);
                    for (int i = 1; i < 5; i++) pred.Slice(6 * i + 1, 4).Fill(undefined);
                    for (int j = 0; j < 16; j++)
                    {
                        int hx = HilbertX[j], hy = HilbertY[j], x = 4 * sbX + hx, y = 4 * sbY + hy;
                        if (x >= w || y >= h) continue;
                        int f = _fragStart[plane] + y * w + x;
                        byte method = _method[f];
                        if (method == Copy) continue;
                        UnpackVp4Block(ref br, _vp4Tables.AsSpan(c * 64, 64), pos, eob, f);
                        byte type = method switch { Intra => 0, UsingGolden or GoldenMv => 2, _ => 1 };
                        int p = 6 * (hy + 1) + hx + 1, count = 0, dc = 0;
                        if (pred[p - 6].Type == type) (dc, count) = (pred[p - 6].Dc, 1);
                        if (pred[p + 6].Type == type) (dc, count) = (dc + pred[p + 6].Dc, count + 1);
                        if (count != 2 && pred[p - 1].Type == type) (dc, count) = (dc + pred[p - 1].Dc, count + 1);
                        if (count != 2 && pred[p + 1].Type == type) (dc, count) = (dc + pred[p + 1].Dc, count + 1);
                        short v = _dc[f] += (short)(count == 2 ? dc / 2 : lastDc[type]);
                        pred[p] = new DcPredictor { Type = type, Dc = v };
                        lastDc[type] = v;
                    }
                    pred.Slice(25, 4).CopyTo(_dcRow.AsSpan(sbX * 4));
                    for (int i = 1; i < 5; i++) pred[6 * i] = pred[6 * i + 4];
                }
        }
        SetVp4TokenBase();
        reader = br;
    }

    /// <summary>
    /// vp4_mc_loop_filter: filters the edges of the reference blocks inside of the predicted block instead of the picture.
    /// Halves chroma vectors to what the interpolation uses. True if the block was copied to _emu.
    /// </summary>
    private bool Vp4Motion(in View r, int plane, int bx, int by, int width, int height, ref int mx, ref int my)
    {
        var (motionX, motionY) = (mx, my);
        if (plane > 0) (mx, my) = (mx >> 1 | mx & 1, my >> 1 | my & 1);
        int shift = plane > 0 ? 4 : 2, mask = plane > 0 ? 3 : 1, size = plane > 0 ? 8 : 16;
        int x = 8 * bx + motionX / shift, y = 8 * by + motionY / shift, subX = motionX & mask, subY = motionY & mask;
        int srcX = (mx >> 1) + 8 * bx - 1, srcY = (my >> 1) + 8 * by - 1;
        if ((subX | subY) != 0)
        {
            x--;
            y--;
            if (subX != 0 && motionX < 0) x--;
            if (subY != 0 && motionY < 0) y--;
            int x2 = x + size, y2 = y + size;
            if (x2 < 0 || x2 >= width || y2 < 0 || y2 >= height) return false;
            int ox = (-(x + 2) & 7) + 2, oy = (-(y + 2) & 7) + 2;
            EmulatedEdge.Copy(_loop, 0, 12, r.Data, r.Origin, r.Stride, 12, 12, srcX, srcY, width, height, 1);
            if (ox <= 8 + subX)
            {
                Vp3Dsp.FilterH(_loop, ox, 12, _limit);
                Vp3Dsp.FilterH4(_loop, ox + 8 * 12, 12, _limit);
            }
            if (oy <= 8 + subY)
            {
                Vp3Dsp.FilterV(_loop, oy * 12, 12, _limit);
                Vp3Dsp.FilterV4(_loop, oy * 12 + 8, 12, _limit);
            }
        }
        else
        {
            int ox = -x & 7, oy = -y & 7;
            if ((ox | oy) == 0) return false;
            EmulatedEdge.Copy(_loop, 0, 12, r.Data, r.Origin, r.Stride, 12, 12, srcX, srcY, width, height, 1);
            if (ox != 0) Vp3Dsp.FilterH(_loop, 12 + ox + 1, 12, _limit);
            if (oy != 0) Vp3Dsp.FilterV(_loop, (oy + 1) * 12 + 1, 12, _limit);
        }
        for (int i = 0; i < 9; i++) _loop.AsSpan((i + 1) * 12 + 1, 9).CopyTo(_emu.AsSpan(i * 16));
        return true;
    }
}
