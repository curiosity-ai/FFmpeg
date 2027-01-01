// Port of libavcodec/dvenc.c and dv_tablegen.h (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.MpegEncode;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Dv;

/// <summary>DV, DVCPRO, DVCPRO 50 and DVCPRO HD video.</summary>
internal sealed class DvEncoder : Encoder
{
    private const int MaxBitsHd = (68 * 6 + 52 * 2) * 5, MaxBitsSd = (100 * 4 + 68 * 2) * 5, QLevelCount = 31, QLevelStep = 4;
    private static ReadOnlySpan<byte> AreaStart => [1, 6, 21, 43, 64];

    // dv_vlc_map: index run << 9 | level
    private static readonly uint[] s_vlc = new uint[64 << 9];
    private static readonly byte[] s_size = new byte[64 << 9];
    private static readonly byte[] s_inv88 = new byte[64], s_inv248 = new byte[64];

    private sealed class Block
    {
        public readonly int[] AreaQ = new int[4], BitSize = new int[4], Prev = new int[5];
        public int CurAc, Cno, DctMode, PartialCount, MinQLevel;
        public uint PartialBits;
        public ulong Sign;
        /// <summary>Absolute levels in scan order; Next links the coded ones and ends with 64.</summary>
        public readonly short[] Mb = new short[64], Save = new short[64];
        public readonly byte[] Next = new byte[64];
    }

    private readonly DvProfile _sys;
    private readonly bool _hd, _ildct, _vsse;
    private readonly int _deadzone, _dct;
    private readonly Block[] _blocks = new Block[5 * 8];
    private readonly PutBits[] _pb = new PutBits[5 * 8];
    private readonly short[] _coef = new short[64];
    private readonly int[] _weight88, _weight248;
    private readonly byte[] _buf, _scratch = new byte[128];
    private readonly ushort[] _sizeCache = new ushort[40 * QLevelCount];
    private int _frameNum;

    static DvEncoder()
    {
        uint code = 0;
        for (int i = 0; i < DvTables.VlcLen.Length; i++)
        {
            int len = DvTables.VlcLen[i], at = DvTables.VlcRun[i] << 9 | DvTables.VlcLevel[i], sign = DvTables.VlcLevel[i] != 0 ? 1 : 0;
            uint cur = code >> (32 - len);
            code += 1u << (32 - len);
            if (DvTables.VlcRun[i] >= 64 || s_size[at] != 0) continue;
            (s_vlc[at], s_size[at]) = (cur << sign, (byte)(len + sign));
        }
        for (int i = 0; i < 64; i++)
            for (int j = 1; j < 256; j++)
            {
                int at = i << 9 | j;
                if (s_size[at] == 0) (s_vlc[at], s_size[at]) = (s_vlc[j] | s_vlc[(i - 1) << 9] << s_size[j], (byte)(s_size[(i - 1) << 9] + s_size[j]));
                int neg = i << 9 | -j & 0x1ff;
                (s_vlc[neg], s_size[neg]) = (s_vlc[at] | 1, s_size[at]);
            }
        for (int i = 0; i < 64; i++) (s_inv88[Mpeg12Data.ZigZag[i]], s_inv248[DvTables.Zigzag248[i]]) = ((byte)i, (byte)i);
    }

    public DvEncoder(CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o)
    {
        var r = new OptionReader(o);
        var opt = new MpvOptions(r);
        _deadzone = r.Int("quant_deadzone", 7, 0, 1024);
        if (par.ChromaLocation != 3)
        {
            Log.Warn("Only top-left chroma location is supported in DV");
            if (opt.Strict > 0) throw Invalid("unsupported chroma location");
        }
        _sys = Profile(par, tb) ?? throw Invalid($"Found no DV profile for {par.Width}x{par.Height} {par.PixelFormat} video");
        _hd = _sys.IsHd;
        _ildct = (opt.Flags & Flag.IlDct) != 0 && opt.IldctCmp != Cmp.Zero; // a difference of 0 never selects the field transform
        if (_ildct && opt.IldctCmp is not (Cmp.Vsad or Cmp.Vsse)) throw SharpFFException.NotSupported("this ildct_cmp for DV");
        _vsse = opt.IldctCmp == Cmp.Vsse;
        _dct = opt.DctAlgo;
        (_weight88, _weight248) = (new int[64], new int[64]);
        for (int i = 0; i < 64; i++) (_weight88[Mpeg12Data.ZigZag[i]], _weight248[DvTables.Zigzag248[i]]) = (DvEncTables.Weight88[i], DvEncTables.Weight248[i]);
        for (int i = 0; i < _blocks.Length; i++) _blocks[i] = new();
        _buf = new byte[_sys.FrameSize];
    }

    private static SharpFFException Invalid(string s) => SharpFFException.InvalidArgument(s);

    /// <summary>av_dv_codec_profile2.</summary>
    private static DvProfile? Profile(CodecParameters par, Rational tb)
    {
        DvProfile? first = null;
        foreach (var p in DvTables.Profiles)
        {
            if (par.Height != p.Height || par.Width != p.Width || par.PixelFormat != p.PixelFormat) continue;
            if (tb.Num == 0 || tb.Den == 0 || (p.TimeBase / tb).Num == 1) return p;
            first ??= p;
        }
        return first;
    }

    // ---------------------------------------------------------------- blocks

    /// <summary>vsad and vsse of an intra block, 8 wide.</summary>
    private int Activity(ReadOnlySpan<byte> s, int stride, int h)
    {
        var sum = Vector128<int>.Zero;
        var a = Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s)).AsByte()).AsInt16();
        for (int y = 1; y < h; y++)
        {
            var b = Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s[(y * stride)..])).AsByte()).AsInt16();
            var d = Vector128.Abs(a - b);
            if (_vsse) d *= d; // at most 255 * 255, unsigned
            sum += (Vector128.WidenLower(d.AsUInt16()) + Vector128.WidenUpper(d.AsUInt16())).AsInt32();
            a = b;
        }
        return Vector128.Sum(sum);
    }

    /// <summary>dv_guess_dct_mode.</summary>
    private int GuessDctMode(ReadOnlySpan<byte> s, int stride)
    {
        if (!_ildct) return 0;
        int ps = Activity(s, stride, 8) - 400;
        return ps > 0 && ps > Activity(s, 2 * stride, 4) + Activity(s[stride..], 2 * stride, 4) ? 1 : 0;
    }

    private void Transform(Span<short> d, bool f248)
    {
        switch (_dct)
        {
            case 1 when f248: Fdct.IFast248(d); break;
            case 1: Fdct.IFast(d); break;
            case 6 when f248: Fdct.Faan248(d); break;
            case 6: Fdct.Faan(d); break;
            case 0 or 3 when !f248: FdctSse2.Transform(d); break;
            default:
                if (f248) Fdct.Int8Of248(d);
                else Fdct.Int8(d);
                break;
        }
    }

    /// <summary>dv_init_enc_block; an empty source is one of the unused blocks of 4:2:2.</summary>
    private int InitBlock(Block b, ReadOnlySpan<byte> s, int stride, bool chroma)
    {
        b.AreaQ.AsSpan().Clear();
        (b.PartialCount, b.PartialBits, b.CurAc) = (0, 0, 0);
        var d = _coef.AsSpan(0, 64);
        if (s.IsEmpty)
        {
            d.Clear();
            b.DctMode = 0;
        }
        else
        {
            if (!_hd) b.DctMode = GuessDctMode(s, stride);
            int step = _hd ? stride << b.DctMode : stride;
            for (int y = 0; y < 8; y++)
                Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s[(y * step)..])).AsByte()).AsInt16().CopyTo(d[(8 * y)..]);
            Transform(d, !_hd && b.DctMode != 0);
        }
        if (_hd) ClassHd(b, d, chroma);
        else ClassSd(b, d, chroma ? 1 : 0);
        return b.BitSize[0] + b.BitSize[1] + b.BitSize[2] + b.BitSize[3];
    }

    /// <summary>dv_set_class_number_sd.</summary>
    private void ClassSd(Block b, Span<short> d, int bias)
    {
        int max = -1, prev = 0;
        ReadOnlySpan<int> weight = b.DctMode != 0 ? _weight248 : _weight88;
        ReadOnlySpan<byte> inv = b.DctMode != 0 ? s_inv248 : s_inv88;
        ulong sign = 0, coded = 0;
        var mb = b.Mb.AsSpan(0, 64);
        for (int i = 0; i < 64; i += 8)
        {
            var v = Vector256.WidenLower(Vector256.Create(Vector128.Create((ReadOnlySpan<short>)d.Slice(i, 8)), default));
            var a = Vector256.Abs(v);
            var q = a * Vector256.Create(weight.Slice(i, 8)) + Vector256.Create(1 << 21) >> 22;
            uint m = (Vector256.GreaterThan(a, Vector256.Create(_deadzone)) & Vector256.GreaterThan(q, default)).ExtractMostSignificantBits();
            if (i == 0) m &= ~1u;
            uint neg = v.ExtractMostSignificantBits();
            for (; m != 0; m &= m - 1)
            {
                int k = BitOperations.TrailingZeroCount(m), z = inv[(i + k) & 63] & 63;
                coded |= 1UL << z;
                sign |= (ulong)(neg >> k & 1) << z;
                int level = q[k & 7];
                mb[z] = (short)level;
                max = Math.Max(max, level);
            }
        }
        mb[0] = d[0];
        b.Sign = sign;
        for (int area = 0; area < 4; area++)
        {
            b.Prev[area] = prev;
            int end = AreaStart[area + 1], bits = 1;
            ulong m = coded & (end == 64 ? ulong.MaxValue : (1UL << end) - 1);
            coded &= ~m;
            for (; m != 0; m &= m - 1)
            {
                int i = BitOperations.TrailingZeroCount(m);
                bits += SizeOf(i - prev - 1, mb[i]);
                b.Next[prev] = (byte)i;
                prev = i;
            }
            b.BitSize[area] = bits;
        }
        b.Next[prev] = 64;
        b.Cno = (max > 255 ? 3 : max > -1 ? 2 : 0) + bias;
        if (b.Cno < 3) return;
        b.Cno = 3;
        prev = 0;
        int j = b.Next[prev];
        for (int area = 0; area < 4; area++)
        {
            b.Prev[area] = prev;
            b.BitSize[area] = 1;
            for (; j < AreaStart[area + 1]; j = b.Next[j])
            {
                mb[j] >>= 1;
                if (mb[j] == 0) continue;
                b.BitSize[area] += SizeOf(j - prev - 1, mb[j]);
                b.Next[prev] = (byte)j;
                prev = j;
            }
        }
        b.Next[prev] = 64;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SizeOf(int run, int level) => s_size[(run << 9) + level];

    /// <summary>dv_set_class_number_hd.</summary>
    private void ClassHd(Block b, Span<short> d, bool chroma)
    {
        int max = 0;
        var weight = (_sys.Height == 1080 ? DvEncTables.Weight1080 : DvEncTables.Weight720).Slice(chroma ? 64 : 0, 64);
        ulong sign = 0;
        var zigzag = Mpeg12Data.ZigZag[..64];
        for (int i = 0; i < 64; i++)
        {
            int level = d[zigzag[i] & 63];
            if (level < 0)
            {
                sign |= 1UL << i;
                level = -level;
            }
            level = level * weight[i] + 4096 + (1 << 17) >> 18;
            b.Save[i] = (short)level;
            max = Math.Max(max, level);
        }
        b.Sign = sign;
        b.Mb[0] = d[0];
        b.BitSize.AsSpan().Clear();
        b.BitSize[0] = 4;
        b.MinQLevel = max + 256 >> 8;
        b.AreaQ[0] = 25;
        b.Cno = 0;
    }

    // ---------------------------------------------------------------- rate control

    /// <summary>dv100_actual_quantize.</summary>
    private static int QuantizeHd(Block b, int qlevel)
    {
        int qno = DvEncTables.QLevels[qlevel] >> 2, cno = DvEncTables.QLevels[qlevel] & 3;
        if (b.AreaQ[0] == qno && b.Cno == cno) return b.BitSize[0];
        b.AreaQ[0] = qno;
        b.Cno = cno;
        var inv = Vector256.Create(DvEncTables.QStepInv[qno]);
        var round = Vector256.Create(1024 + (1 << 15));
        ulong coded = 0;
        for (int i = 0; i < 64; i += 16)
        {
            var (lo, hi) = Vector256.Widen(Vector256.Create((ReadOnlySpan<short>)b.Save.AsSpan(i, 16)));
            lo = Vector256.Min(lo * inv + round >> 16 + cno, Vector256.Create(255));
            hi = Vector256.Min(hi * inv + round >> 16 + cno, Vector256.Create(255));
            var v = Vector256.Narrow(lo, hi);
            if (i == 0) v = v.WithElement(0, b.Mb[0]);
            v.CopyTo(b.Mb.AsSpan(i, 16));
            coded |= (ulong)(~Vector256.Equals(v, default).ExtractMostSignificantBits() & 0xFFFF) << i;
        }
        int size = 4, prev = 0;
        for (coded &= ~1UL; coded != 0; coded &= coded - 1)
        {
            int k = BitOperations.TrailingZeroCount(coded);
            size += SizeOf(k - prev - 1, b.Mb[k]);
            b.Next[prev] = (byte)k;
            prev = k;
        }
        b.Next[prev] = 64;
        return b.BitSize[0] = size;
    }

    /// <summary>dv_prune_ac.</summary>
    private static int Prune(Block b, int threshold, int prev)
    {
        int size = 4;
        for (int k = b.Next[prev]; k < 64; k = b.Next[k])
        {
            if (b.Mb[k] < threshold && b.Mb[k] > -threshold) b.Next[prev] = b.Next[k];
            else
            {
                size += SizeOf(k - prev - 1, b.Mb[k]);
                prev = k;
            }
        }
        return size;
    }

    private int QuantizeMb(int mb, int qlevel)
    {
        int size = 0;
        for (int j = 8 * mb; j < 8 * mb + 8; j++)
        {
            ref ushort cached = ref _sizeCache[j * QLevelCount + qlevel];
            if (cached == 0) cached = (ushort)QuantizeHd(_blocks[j], qlevel);
            size += cached;
        }
        return size;
    }

    /// <summary>dv_guess_qnos_hd.</summary>
    private void GuessHd(Span<int> qnos)
    {
        _sizeCache.AsSpan().Clear();
        Span<int> min = stackalloc int[5], levels = stackalloc int[5], size = stackalloc int[5];
        for (int i = 0; i < 5; i++)
        {
            min[i] = 1;
            for (int j = 0; j < 8; j++) min[i] = Math.Max(min[i], _blocks[8 * i + j].MinQLevel);
        }
        for (int i = 0; i < 5; i++)
        {
            levels[i] = min[i];
            size[i] = QuantizeMb(i, levels[i]);
        }
        int sum = size[0] + size[1] + size[2] + size[3] + size[4], largest = size[0] % 5;
        if (sum > MaxBitsHd)
        {
            int done = 0;
            do
            {
                // the macroblock with the lowest level becomes coarser
                for (int k = 0; k < 5; k++) if (levels[k] < levels[largest]) largest = k;
                int i = largest;
                largest = (largest + 1) % 5;
                levels[i] += QLevelStep;
                if (levels[i] > QLevelCount - 1)
                {
                    levels[i] = QLevelCount - 1;
                    done++;
                }
                sum -= size[i];
                sum += size[i] = QuantizeMb(i, levels[i]);
            } while (MaxBitsHd < sum && done < 5);
        }
        // the levels start at their minimum, so the "finer" branch of C never does anything
        int total = 0;
        for (int i = 0; i < 5; i++)
        {
            qnos[i] = DvEncTables.QLevels[levels[i]] >> 2;
            for (int j = 0; j < 8; j++) total += QuantizeHd(_blocks[8 * i + j], levels[i]);
        }
        for (int a = 2; total > MaxBitsHd; a += a)
        {
            total = 0;
            foreach (var b in _blocks) total += Prune(b, a, 0);
        }
    }

    /// <summary>Halves the levels of one area.</summary>
    private static void Coarser(Block b, int a)
    {
        var (mb, next) = (b.Mb, b.Next);
        b.BitSize[a] = 1;
        b.AreaQ[a]++;
        int prev = b.Prev[a], end = AreaStart[a + 1];
        for (int k = next[prev]; k < end; k = next[k])
        {
            mb[k] >>= 1;
            if (mb[k] != 0)
            {
                b.BitSize[a] += SizeOf(k - prev - 1, mb[k]);
                prev = k;
                continue;
            }
            int n = next[k];
            if (n >= end && n < 64)
            {
                int a2 = a + 1;
                for (; n >= AreaStart[a2 + 1]; a2++) b.Prev[a2] = prev;
                b.BitSize[a2] += SizeOf(n - prev - 1, mb[n]) - SizeOf(n - k - 1, mb[n]);
                b.Prev[a2] = prev;
            }
            next[prev] = (byte)n;
        }
        b.Prev[a + 1] = prev;
    }

    /// <summary>dv_guess_qnos.</summary>
    private void GuessSd(Span<int> qnos)
    {
        Span<int> size = stackalloc int[5];
        size.Fill(1 << 24);
        do
        {
            int n = 0;
            for (int i = 0; i < 5; i++)
            {
                if (qnos[i] == 0) continue; // like C this does not skip the blocks
                qnos[i]--;
                size[i] = 0;
                for (int j = 0; j < 6; j++)
                {
                    var b = _blocks[n++];
                    var shifts = DvTables.QuantShifts.Slice(4 * (qnos[i] + DvEncTables.QuantOffset[b.Cno]), 4);
                    for (int a = 0; a < 4; a++)
                    {
                        if (b.AreaQ[a] != shifts[a]) Coarser(b, a);
                        size[i] += b.BitSize[a];
                    }
                }
                if (MaxBitsSd >= size[0] + size[1] + size[2] + size[3] + size[4]) return;
            }
        } while ((qnos[0] | qnos[1] | qnos[2] | qnos[3] | qnos[4]) != 0);
        for (int a = 2; a == 2 || MaxBitsSd < size[0]; a += a)
        {
            size[0] = 0;
            for (int j = 0; j < 30; j++) size[0] += Prune(_blocks[j], a, _blocks[j].Prev[0]);
        }
    }

    // ---------------------------------------------------------------- bit stream

    /// <summary>dv_encode_ac: writes to the cells pool..end - 1 and returns the cell that has space left.</summary>
    private int EncodeAc(Block b, int cell, int end)
    {
        int size = b.PartialCount;
        uint vlc = b.PartialBits;
        (b.PartialCount, b.PartialBits) = (0, 0);
        var pb = _pb[cell];
        while (true)
        {
            int left;
            while (size > (left = (pb.End - pb.Start) * 8 - pb.Count))
            {
                if (left > 0)
                {
                    size -= left;
                    pb.Put(left, vlc >> size);
                    vlc &= (1u << size) - 1;
                }
                if (cell + 1 >= end)
                {
                    (b.PartialCount, b.PartialBits) = (size, vlc);
                    _pb[cell] = pb;
                    return cell;
                }
                _pb[cell++] = pb;
                pb = _pb[cell];
            }
            pb.Put(size, vlc);
            int prev = b.CurAc;
            if (prev >= 64) break;
            int cur = b.CurAc = b.Next[prev];
            if (cur < 64)
            {
                int at = (cur - prev - 1 << 9) + b.Mb[cur];
                vlc = s_vlc[at] | (uint)(b.Sign >> cur & 1);
                size = s_size[at];
            }
            else (size, vlc) = (4, 6); // end of block
        }
        _pb[cell] = pb;
        return cell;
    }

    /// <summary>dv_encode_video_segment.</summary>
    private void EncodeSegment(Frame f, in DvProfile.Chunk chunk)
    {
        var format = _sys.PixelFormat;
        bool is411 = format == PixelFormat.Yuv411p, is420 = format == PixelFormat.Yuv420p;
        int bpm = _sys.BlocksPerMb, n = 0, bits = 0, start = chunk.Offset, ls = f.Stride(0);
        Span<int> qnos = stackalloc int[5];
        for (int m = 0; m < 5; m++)
        {
            int x = chunk[m] & 0xff, y = chunk[m] >> 8;
            if (_sys.Height == 720 && (_buf[1] & 0x0C) == 0) y -= y > 17 ? 18 : -72;
            qnos[m] = _hd ? 1 : 15;
            ReadOnlySpan<byte> luma = f.Data(0)[((y * ls + x) * 8)..];
            int mode = _sys.Height == 1080 && y < 134 ? GuessDctMode(luma, ls) : 0;
            for (int i = 0; i < bpm; i++) _blocks[n + i].DctMode = mode;
            int step = is420 || is411 && x >= 704 / 8 || _sys.Height >= 720 && y != 134 ? mode != 0 ? ls : 8 * ls : 16;
            if (_sys.SType == 4)
            {
                bits += InitBlock(_blocks[n++], luma, ls, false) + InitBlock(_blocks[n++], default, ls, false)
                    + InitBlock(_blocks[n++], luma[8..], ls, false) + InitBlock(_blocks[n++], default, ls, false);
            }
            else
            {
                bits += InitBlock(_blocks[n++], luma, ls, false) + InitBlock(_blocks[n++], luma[8..], ls, false)
                    + InitBlock(_blocks[n++], luma[step..], ls, false) + InitBlock(_blocks[n++], luma[(step + 8)..], ls, false);
            }
            int offset = ((y >> (is420 ? 1 : 0)) * f.Stride(1) + (x >> (is411 ? 2 : 1))) * 8;
            for (int j = 2; j > 0; j--)
            {
                ReadOnlySpan<byte> c = f.Data(j)[offset..];
                int cs = f.Stride(j);
                step = y == 134 ? 8 : mode != 0 ? cs : 8 * cs;
                if (is411 && x >= 704 / 8)
                {
                    for (int i = 0; i < 8; i++)
                    {
                        c.Slice(i * cs, 4).CopyTo(_scratch.AsSpan(16 * i));
                        c.Slice((i + 8) * cs, 4).CopyTo(_scratch.AsSpan(16 * i + 4));
                    }
                    c = _scratch;
                    cs = 16;
                }
                bits += InitBlock(_blocks[n++], c, cs, true);
                if (bpm == 8) bits += InitBlock(_blocks[n++], c[step..], cs, true);
            }
        }
        if (_hd) GuessHd(qnos);
        else if (MaxBitsSd < bits) GuessSd(qnos);

        int p = start, count = 5 * bpm;
        for (int m = 0, first = 0; m < 5; m++, first += bpm)
        {
            _buf[p + 3] = (byte)qnos[m];
            p += 4;
            for (int i = 0; i < bpm; i++)
            {
                var b = _blocks[first + i];
                int size = _sys.BlockSizes[i] >> 3;
                var pb = new PutBits(_buf, p, size);
                pb.PutS(9, (b.Mb[0] >> 3) - 1024 + 2 >> 2);
                pb.Put(1, _hd && i != 0 ? 1 : b.DctMode);
                pb.Put(2, b.Cno);
                _pb[first + i] = pb;
                EncodeAc(b, first + i, first + i + 1);
                p += size;
            }
            int cell = first;
            for (int i = 0; i < bpm; i++)
                if (_blocks[first + i].PartialCount != 0) cell = EncodeAc(_blocks[first + i], cell, first + bpm);
        }
        for (int j = 0, cell = 0; j < count; j++)
        {
            if (_blocks[j].PartialCount != 0) cell = EncodeAc(_blocks[j], cell, count);
            if (_blocks[j].PartialCount != 0) Log.Warn("dvvideo: ac bitstream overflow");
        }
        for (int j = 0; j < count; j++)
        {
            ref var pb = ref _pb[j];
            pb.Flush();
            _buf.AsSpan(pb.Pos, pb.End - pb.Pos).Fill(0xff);
        }
        if (!_hd) return;
        // dv_revise_cnos
        for (int m = 0; m < 5; m++)
        {
            int at = start + m * 80 + 4;
            for (int i = 0; i < bpm; i++)
            {
                _buf[at + 1] = (byte)(_buf[at + 1] & 0xCF | _blocks[bpm * m + i].Cno << 4);
                at += _sys.BlockSizes[i] >> 3;
            }
        }
    }

    // ---------------------------------------------------------------- frame headers

    private static int WriteDifId(Span<byte> b, int section, int chan, int seq, int dif)
    {
        b[0] = (byte)section;
        b[1] = (byte)(seq << 4 | (chan & 1) << 3 | 1 - (chan >> 1) << 2 | 3);
        b[2] = (byte)dif;
        return 3;
    }

    /// <summary>dv_format_frame.</summary>
    private void Format(Frame f)
    {
        bool tff = (f.Flags & FrameFlags.TopFieldFirst) != 0;
        int half = _sys.Height == 720 && (_frameNum & 1) != 0 ? 2 : 0, apt = _sys.PixelFormat != PixelFormat.Yuv420p ? 1 : 0, at = 0;
        int fs = Par.Height >= 720 ? Par.Height == 720 || tff ? 0x40 : 0 : tff ? 0 : 0x40;
        var sar = Par.SampleAspectRatio;
        bool wide = _hd || sar.Den != 0 && (int)((double)sar.Num / sar.Den * Par.Width / Par.Height * 10) >= 17;
        for (int c = 0; c < _sys.DifChannels; c++)
            for (int i = 0; i < _sys.DifSegments; i++)
            {
                int chan = c + half;
                _buf.AsSpan(at, 480).Fill(0xff);
                // header
                var b = _buf.AsSpan(at);
                WriteDifId(b, 0x1f, chan, i, 0);
                b[3] = (byte)(_sys.Dsf != 0 ? 0xbf : 0x3f);
                b[4] = (byte)(0xf8 | apt);
                b[5] = (byte)(apt << 7 | 0x78 | apt);
                b[6] = b[7] = (byte)(0x78 | apt);
                at += 80;
                // subcode
                for (int j = 0; j < 2; j++, at += 80)
                {
                    b = _buf.AsSpan(at);
                    WriteDifId(b, 0x3f, chan, i, j);
                    for (int k = 0; k < 6; k++)
                    {
                        int number = 6 * j + k, id = number is 0 or 6 or 11 ? apt : 7;
                        b[3 + 8 * k] = (byte)((i < _sys.DifSegments / 2 ? 0x80 : 0) | id << 4 | 0x0f);
                        b[4 + 8 * k] = (byte)(0xf0 | number);
                    }
                }
                // VAUX
                for (int j = 0; j < 3; j++, at += 80)
                {
                    b = _buf.AsSpan(at);
                    WriteDifId(b, 0x56, chan, i, j);
                    if (j != ((i & 1) != 0 ? 0 : 2)) continue;
                    b = b[(3 + ((i & 1) != 0 ? 0 : 45))..];
                    b[0] = DvProfile.VideoSource;
                    b[3] = (byte)(0xc0 | _sys.Dsf << 5 | _sys.SType);
                    b[4] = (byte)(apt != 0 ? 0x7f : 0xff);
                    b[5] = DvProfile.VideoControl;
                    b[6] = 0x3f;
                    b[7] = (byte)(0xc8 | (wide ? 2 : 0));
                    b[8] = (byte)(0x80 | fs | 0x3c);
                }
                for (int j = 0; j < 135; j++, at += 80)
                {
                    if (j % 15 == 0)
                    {
                        _buf.AsSpan(at, 80).Fill(0xff);
                        WriteDifId(_buf.AsSpan(at), 0x76, chan, i, j / 15);
                        at += 80;
                    }
                    WriteDifId(_buf.AsSpan(at), 0x96, chan, i, j);
                }
            }
    }

    protected override void Encode(Frame f)
    {
        if (f.Width != Par.Width || f.Height != Par.Height || f.PixelFormat != Par.PixelFormat) throw Invalid("dvvideo: the frame geometry changed");
        _buf.AsSpan().Clear();
        Format(f);
        foreach (var c in _sys.Chunks) EncodeSegment(f, c);
        _frameNum++;
        var pkt = NewPacket();
        pkt.CopyFrom(_buf);
        (pkt.Pts, pkt.Dts, pkt.Duration, pkt.Flags) = (f.Pts, f.Pts, f.Duration, PacketFlags.Key);
        Output(pkt);
    }
}
