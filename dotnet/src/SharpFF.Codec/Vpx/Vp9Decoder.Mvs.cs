// Port of libavcodec/vp9mvs.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Vpx;

internal sealed partial class Vp9Decoder
{
    /// <summary>mv_ref_blk_off [block size 13][8] pairs of column and row offsets.</summary>
    private static ReadOnlySpan<sbyte> MvRefOffsets =>
    [
        3, -1, -1, 3, 4, -1, -1, 4, -1, -1, 0, -1, -1, 0, 6, -1,
        0, -1, -1, 0, 4, -1, -1, 2, -1, -1, 0, -3, -3, 0, 2, -1,
        -1, 0, 0, -1, -1, 4, 2, -1, -1, -1, -3, 0, 0, -3, -1, 2,
        1, -1, -1, 1, 2, -1, -1, 2, -1, -1, 0, -3, -3, 0, -3, -3,
        0, -1, -1, 0, 2, -1, -1, -1, -1, 1, 0, -3, -3, 0, -3, -3,
        -1, 0, 0, -1, -1, 2, -1, -1, 1, -1, -3, 0, 0, -3, -3, -3,
        0, -1, -1, 0, 1, -1, -1, 1, -1, -1, 0, -3, -3, 0, -3, -3,
        0, -1, -1, 0, 1, -1, -1, -1, 0, -2, -2, 0, -2, -1, -1, -2,
        -1, 0, 0, -1, -1, 1, -1, -1, -2, 0, 0, -2, -1, -2, -2, -1,
        0, -1, -1, 0, -1, -1, 0, -2, -2, 0, -1, -2, -2, -1, -2, -2,
        0, -1, -1, 0, -1, -1, 0, -2, -2, 0, -1, -2, -2, -1, -2, -2,
        0, -1, -1, 0, -1, -1, 0, -2, -2, 0, -1, -2, -2, -1, -2, -2,
        0, -1, -1, 0, -1, -1, 0, -2, -2, 0, -1, -2, -2, -1, -2, -2,
    ];

    private const int InvalidMv = unchecked((int)0x80008000);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PackMv(int x, int y) => (ushort)x | y << 16;

    private int _minX, _minY, _maxX, _maxY;

    private int ClampMv(int mv) => PackMv(Math.Clamp((short)mv, _minX, _maxX), Math.Clamp(mv >> 16, _minY, _maxY));

    /// <summary>State of a candidate search: vectors are found in order until the wanted one is reached.</summary>
    private struct MvSearch
    {
        public int Mem, MemSub, Result;
        /// <summary>0: the first candidate is wanted, 1: the first that differs from it, 2: the same for blocks below 8x8.</summary>
        public int Kind;
    }

    /// <summary>RETURN_MV; true when the search is over.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Candidate(ref MvSearch s, int mv)
    {
        if (s.Kind == 0)
        {
            s.Result = ClampMv(mv);
            return true;
        }
        if (s.Kind == 1)
        {
            if (s.Mem == InvalidMv) s.Mem = mv;
            else if (mv != s.Mem)
            {
                s.Result = ClampMv(mv);
                return true;
            }
            return false;
        }
        if (s.MemSub == InvalidMv)
        {
            int m = ClampMv(mv);
            if (m != s.Mem)
            {
                s.Result = m;
                return true;
            }
            s.MemSub = mv;
        }
        else if (s.MemSub != mv)
        {
            int m = ClampMv(mv);
            s.Result = m != s.Mem ? m : 0; // most likely not intended by libvpx
            return true;
        }
        return false;
    }

    /// <summary>RETURN_DIRECT_MV; true when the search is over.</summary>
    private static bool Direct(ref MvSearch s, int mv)
    {
        if (s.Kind == 0 || s.Mem != InvalidMv && mv != s.Mem)
        {
            s.Result = mv;
            return true;
        }
        s.Mem = mv;
        return false;
    }

    /// <summary>Tries the vectors of a block that uses other references, mirrored if the direction differs.</summary>
    private bool OtherReference(ref MvSearch s, in MvRef m, int rf, bool bias)
    {
        if (m.Ref0 != rf && m.Ref0 >= 0 && Candidate(ref s, _h.SignBias[m.Ref0] != bias ? PackMv(-(short)m.Mv0, -(m.Mv0 >> 16)) : m.Mv0)) return true;
        return m.Ref1 != rf && m.Ref1 >= 0 && m.Mv0 != m.Mv1 &&
            Candidate(ref s, _h.SignBias[m.Ref1] != bias ? PackMv(-(short)m.Mv1, -(m.Mv1 >> 16)) : m.Mv1);
    }

    /// <summary>find_ref_mvs.</summary>
    /// <param name="z">0 or 1: which of the vectors of a compound block.</param>
    /// <param name="near">Second instead of first candidate.</param>
    /// <param name="sb">Index of the 4x4 block, or -1.</param>
    private int FindRefMv(int rf, int z, bool near, int sb)
    {
        int row = _row, col = _col;
        var s = new MvSearch { Mem = InvalidMv, MemSub = InvalidMv, Kind = !near ? 0 : sb > 0 ? 2 : 1 };
        var mvs = _cur!.Mv;
        int stride = _sbCols * 8, i = 0;
        if (sb >= 0)
        {
            if (sb is 1 or 2)
            {
                if (Direct(ref s, _mv[z])) return s.Result;
            }
            else if (sb == 3)
            {
                if (Direct(ref s, _mv[4 + z]) || Direct(ref s, _mv[2 + z]) || Direct(ref s, _mv[z])) return s.Result;
            }
            if (row > 0)
            {
                ref readonly var m = ref mvs[(row - 1) * stride + col];
                if (m.Ref0 == rf ? Candidate(ref s, _aboveMv[4 * col + 2 * (sb & 1)]) : m.Ref1 == rf && Candidate(ref s, _aboveMv[4 * col + 2 * (sb & 1) + 1]))
                    return s.Result;
            }
            if (col > _tileColStart)
            {
                ref readonly var m = ref mvs[row * stride + col - 1];
                int l = 4 * (row & 7) + 2 * (sb >> 1);
                if (m.Ref0 == rf ? Candidate(ref s, _leftMv[l]) : m.Ref1 == rf && Candidate(ref s, _leftMv[l + 1])) return s.Result;
            }
            i = 2;
        }

        var offsets = MvRefOffsets.Slice(_bs * 16, 16);
        for (; i < 8; i++)
        {
            int c = offsets[2 * i] + col, r = offsets[2 * i + 1] + row;
            if (c < _tileColStart || c >= _cols || r < 0 || r >= _rows) continue;
            ref readonly var m = ref mvs[r * stride + c];
            if (m.Ref0 == rf ? Candidate(ref s, m.Mv0) : m.Ref1 == rf && Candidate(ref s, m.Mv1)) return s.Result;
        }
        bool last = _h.UseLastFrameMvs && _refMvPair is not null;
        if (last)
        {
            ref readonly var m = ref _refMvPair!.Mv[row * stride + col];
            if (m.Ref0 == rf ? Candidate(ref s, m.Mv0) : m.Ref1 == rf && Candidate(ref s, m.Mv1)) return s.Result;
        }

        bool bias = _h.SignBias[rf];
        for (i = 0; i < 8; i++)
        {
            int c = offsets[2 * i] + col, r = offsets[2 * i + 1] + row;
            if (c < _tileColStart || c >= _cols || r < 0 || r >= _rows) continue;
            if (OtherReference(ref s, mvs[r * stride + c], rf, bias)) return s.Result;
        }
        if (last && OtherReference(ref s, _refMvPair!.Mv[row * stride + col], rf, bias)) return s.Result;
        return ClampMv(0);
    }

    private int ReadMvComponent(ref VpxRac rac, int idx, bool hp)
    {
        var c = rac;
        int po = idx * Vp9Tables.MvCompSize, co = idx * Vp9Tables.CMvCompSize, n, bit;
        var p = _prob;
        var cnt = _counts;
        int sign = c.Get(p[Vp9Tables.MvSign + po]);
        int cls = c.Tree(Vp9Tables.MvClassTree, p.AsSpan(Vp9Tables.MvClasses + po, 10));
        cnt[Vp9Tables.CMvSign + co + sign]++;
        cnt[Vp9Tables.CMvClasses + co + cls]++;
        if (cls != 0)
        {
            n = 0;
            for (int m = 0; m < cls; m++)
            {
                bit = c.Get(p[Vp9Tables.MvBits + po + m]);
                n |= bit << m;
                cnt[Vp9Tables.CMvBits + co + 2 * m + bit]++;
            }
            n <<= 3;
            bit = c.Tree(Vp9Tables.MvFpTree, p.AsSpan(Vp9Tables.MvFp + po, 3));
            n |= bit << 1;
            cnt[Vp9Tables.CMvFp + co + bit]++;
            // libvpx counts the high precision bit even if it is not coded
            bit = hp ? c.Get(p[Vp9Tables.MvHp + po]) : 1;
            cnt[Vp9Tables.CMvHp + co + bit]++;
            n |= bit;
            n += 8 << cls;
        }
        else
        {
            n = c.Get(p[Vp9Tables.MvClass0 + po]);
            cnt[Vp9Tables.CMvClass0 + co + n]++;
            bit = c.Tree(Vp9Tables.MvFpTree, p.AsSpan(Vp9Tables.MvClass0Fp + po + 3 * n, 3));
            cnt[Vp9Tables.CMvClass0Fp + co + 4 * n + bit]++;
            n = n << 3 | bit << 1;
            bit = hp ? c.Get(p[Vp9Tables.MvClass0Hp + po]) : 1;
            cnt[Vp9Tables.CMvClass0Hp + co + bit]++;
            n |= bit;
        }
        rac.Update(c);
        return (n + 1 ^ -sign) + sign;
    }

    /// <summary>ff_vp9_fill_mv for the block with index <paramref name="b"/>.</summary>
    private void FillMv(ref VpxRac c, int b, int mode, int sb)
    {
        _mv[2 * b] = _mv[2 * b + 1] = 0;
        if (mode == ZeroMv) return;
        _mv[2 * b] = ReadMv(ref c, _ref0, 0, mode, sb);
        if (_comp) _mv[2 * b + 1] = ReadMv(ref c, _ref1, 1, mode, sb);
    }

    private int ReadMv(ref VpxRac c, int rf, int z, int mode, int sb)
    {
        int mv = FindRefMv(rf, z, mode == NearMv, mode == NewMv ? -1 : sb);
        if (mode != NewMv && sb != -1) return mv;
        int x = (short)mv, y = mv >> 16;
        bool hp = _h.HighPrecisionMvs && Math.Abs(x) < 64 && Math.Abs(y) < 64;
        if (!hp)
        {
            // drop the lowest bit towards zero
            if ((y & 1) != 0) y -= y < 0 ? -1 : 1;
            if ((x & 1) != 0) x -= x < 0 ? -1 : 1;
        }
        if (mode == NewMv)
        {
            int j = c.Tree(Vp9Tables.MvJointTree, _prob.AsSpan(Vp9Tables.MvJoint, 3));
            _counts[Vp9Tables.CMvJoint + j]++;
            if (j >= 2) y += ReadMvComponent(ref c, 0, hp);
            if ((j & 1) != 0) x += ReadMvComponent(ref c, 1, hp);
        }
        return PackMv(x, y);
    }
}
