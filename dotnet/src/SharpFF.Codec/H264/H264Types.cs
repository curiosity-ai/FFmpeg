// Port of parts of libavcodec/h264dec.h, h264_picture.c and mpegutils.h (LGPL-2.1-or-later).
using System.Buffers;
using System.Runtime.CompilerServices;
using SharpFF.Codec.Threading;
using SharpFF.Util;

namespace SharpFF.Codec.H264;

/// <summary>MB_TYPE_* flags and the IS_* helpers.</summary>
internal static class Mb
{
    public const int Intra4x4 = 1 << 0, Intra16x16 = 1 << 1, IntraPcm = 1 << 2, Intra = 7;
    public const int T16x16 = 1 << 3, T16x8 = 1 << 4, T8x16 = 1 << 5, T8x8 = 1 << 6;
    public const int Interlaced = 1 << 7, Direct2 = 1 << 8, Ref0 = 1 << 9, Cbp = 1 << 10, Quant = 1 << 11;
    public const int P0L0 = 1 << 12, P1L0 = 1 << 13, P0L1 = 1 << 14, P1L1 = 1 << 15;
    public const int L0 = P0L0 | P1L0, L1 = P0L1 | P1L1, L0L1 = L0 | L1;
    public const int Skip = 1 << 17, Dct8x8 = 0x01000000;
    public const int InterMask = T16x16 | T16x8 | T8x16 | T8x8;
    public const int T16x16OrIntra = T16x16 | Intra;
    public const int PartMask = T8x8 | T16x8 | T8x16 | P1L0 | P1L1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static bool IsIntra(int t) => (t & Intra) != 0;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static bool IsInter(int t) => (t & InterMask) != 0;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static bool UsesList(int t, int list) => (t & (L0 << (2 * list))) != 0;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static bool IsDir(int t, int part, int list) => (t & (P0L0 << (part + 2 * list))) != 0;
}

/// <summary>Compile-time decoder configuration: entropy coder and MBAFF.</summary>
internal interface IMbConfig
{
    static abstract bool Cabac { get; }
    static abstract bool Mbaff { get; }
}
internal readonly struct CavlcFrame : IMbConfig { public static bool Cabac => false; public static bool Mbaff => false; }
internal readonly struct CabacFrame : IMbConfig { public static bool Cabac => true; public static bool Mbaff => false; }
internal readonly struct CavlcMbaff : IMbConfig { public static bool Cabac => false; public static bool Mbaff => true; }
internal readonly struct CabacMbaff : IMbConfig { public static bool Cabac => true; public static bool Mbaff => true; }

/// <summary>
/// The per picture tables of one H264Picture. Like the buffer pools of the C code they are recycled last in, first out and not
/// cleared: concealment and direct prediction in damaged streams see what an earlier picture left behind.
/// </summary>
internal sealed class PicTables(Stack<PicTables> pool, int mbStride, int mbHeight, int bStride)
{
    private readonly Stack<PicTables> _pool = pool;
    /// <summary>All per-MB tables are indexed with the biased mb_xy (see <see cref="H264Decoder.MbBias"/>).</summary>
    public readonly byte[] Qscale = new byte[mbStride * (mbHeight + 3) + 2];
    public readonly int[] MbType = new int[mbStride * (mbHeight + 3) + 2];
    public readonly int[][] Mv = [new int[bStride * mbHeight * 4 + 8], new int[bStride * mbHeight * 4 + 8]];
    public readonly sbyte[][] RefIndex = [new sbyte[4 * (mbStride * (mbHeight + 3) + 2)], new sbyte[4 * (mbStride * (mbHeight + 3) + 2)]];
    private int _refs = 1;

    // With threads the order of recycling stays the same, but tables that a job still uses are replaced by others. These are first
    // filled with markers. At the end, what the picture did not write is taken from the tables that would have been recycled.
    private const byte NoQscale = 0xFF;
    private const int NoMbType = int.MinValue, NoMv = unchecked((int)0x80008000);
    private const sbyte NoRef = -100;
    /// <summary>The tables these ones stand for; null if they were recycled themselves.</summary>
    public PicTables? Predecessor;
    private int _merging;
    private int _holds;
    private readonly RowProgress _top = new(), _bottom = new();

    public static PicTables Get(Stack<PicTables> pool, int mbStride, int mbHeight, int bStride)
    {
        if (!pool.TryPop(out var t)) return new(pool, mbStride, mbHeight, bStride);
        t._refs = 1;
        // both lists share a pool in C and are released in order
        (t.Mv[0], t.Mv[1]) = (t.Mv[1], t.Mv[0]);
        (t.RefIndex[0], t.RefIndex[1]) = (t.RefIndex[1], t.RefIndex[0]);
        return t;
    }

    /// <summary>
    /// <see cref="Get"/> for threads. <paramref name="spare"/> has the tables that were replaced before.
    /// <paramref name="keep"/>: never recycle in place, so that decoding can be repeated.
    /// </summary>
    public static PicTables GetThreaded(Stack<PicTables> pool, List<PicTables> spare, int mbStride, int mbHeight, int bStride, bool keep)
    {
        PicTables? t = null;
        if (pool.TryPop(out var old))
        {
            if (!keep && Volatile.Read(ref old._holds) == 0) pool.Push(old);
            else
            {
                for (int i = 0; i < spare.Count && t is null; i++)
                    if (Volatile.Read(ref spare[i]._holds) == 0)
                    {
                        t = spare[i];
                        spare.RemoveAt(i);
                    }
                t ??= new(pool, mbStride, mbHeight, bStride);
                t._refs = 1;
                t.Predecessor = old;
                t._merging = 0;
                old.AddHold();
                spare.Add(old);
            }
        }
        t ??= Get(pool, mbStride, mbHeight, bStride);
        t._top.Reset();
        t._bottom.Reset();
        return t;
    }

    public void AddHold() => Interlocked.Increment(ref _holds);
    public void ReleaseHold() => Interlocked.Decrement(ref _holds);

    /// <summary>Nothing will change the rows of these fields any more.</summary>
    public void Complete(int structure)
    {
        if ((structure & Pict.Top) != 0) _top.Complete();
        if ((structure & Pict.Bottom) != 0) _bottom.Complete();
    }

    private int Rows => (Qscale.Length - 2) / mbStride - 3;

    /// <summary>
    /// Puts markers into the entries of a frame or field, from macroblock <paramref name="start"/> on. New tables have no predecessor
    /// and are zero: they need it only (<paramref name="again"/>) if something has been written already.
    /// </summary>
    public void MarkUnwritten(int structure, bool mbaff = false, int start = 0, bool again = false)
    {
        bool isNew = Predecessor is null;
        if (isNew && !again) return;
        int w = mbStride - 1, bias = 2 * mbStride + 1, step = structure == Pict.Frame ? 1 : 2, rows = Rows;
        int first = start / w * (mbaff ? 2 : 1);
        for (int row = first, y = row * step + (structure == Pict.Bottom ? 1 : 0); y < rows; y += step, row++)
        {
            int x = row < first + (mbaff ? 2 : 1) ? start % w : 0;
            int xy = bias + y * mbStride + x, n = w - x;
            Qscale.AsSpan(xy, n).Fill(isNew ? (byte)0 : NoQscale);
            MbType.AsSpan(xy, n).Fill(isNew ? 0 : NoMbType);
            for (int list = 0; list < 2; list++)
            {
                RefIndex[list].AsSpan(4 * xy, 4 * n).Fill(isNew ? (sbyte)0 : NoRef);
                for (int j = 0; j < 4; j++) Mv[list].AsSpan((4 * y + j) * bStride + 4 * x, 4 * n).Fill(isNew ? 0 : NoMv);
            }
        }
    }

    /// <summary>Replaces the remaining markers by what is in the predecessor, once that is complete.</summary>
    public void Merge(int structure)
    {
        if (Predecessor is not { } old) return;
        if ((structure & Pict.Top) != 0) old._top.Await(RowProgress.Done);
        if ((structure & Pict.Bottom) != 0) old._bottom.Await(RowProgress.Done);
        int w = mbStride - 1, bias = 2 * mbStride + 1, step = structure == Pict.Frame ? 1 : 2, rows = Rows;
        for (int y = structure == Pict.Bottom ? 1 : 0; y < rows; y += step)
        {
            int xy = bias + y * mbStride;
            Replace(Qscale.AsSpan(xy, w), old.Qscale.AsSpan(xy, w), NoQscale);
            Replace(MbType.AsSpan(xy, w), old.MbType.AsSpan(xy, w), NoMbType);
            for (int list = 0; list < 2; list++)
            {
                // see Get for the swapped lists
                Replace(RefIndex[list].AsSpan(4 * xy, 4 * w), old.RefIndex[1 - list].AsSpan(4 * xy, 4 * w), NoRef);
                Replace(Mv[list].AsSpan(4 * y * bStride, 4 * bStride), old.Mv[1 - list].AsSpan(4 * y * bStride, 4 * bStride), NoMv);
            }
        }
        if ((_merging |= structure) != Pict.Frame) return;
        Predecessor = null;
        old.ReleaseHold();
    }

    private static void Replace<T>(Span<T> dst, ReadOnlySpan<T> src, T marker) where T : unmanaged, IEquatable<T>
    {
        while (true)
        {
            int i = dst.IndexOf(marker);
            if (i < 0) return;
            dst = dst[i..];
            src = src[i..];
            int n = dst.IndexOfAnyExcept(marker);
            if (n < 0) n = dst.Length;
            src[..n].CopyTo(dst);
            dst = dst[n..];
            src = src[n..];
        }
    }

    public PicTables AddRef()
    {
        _refs++;
        return this;
    }

    public void Release()
    {
        if (--_refs == 0) _pool.Push(this);
    }
}

internal sealed class H264Picture
{
    public const int DelayedRef = 4;
    public readonly Frame F = new();
    /// <summary>The picture that is output if <see cref="NeedsGrain"/> is set.</summary>
    public readonly Frame GrainFrame = new();
    public FilmGrain? Grain;
    public bool NeedsGrain;
    public int GrainSeed;
    public PicTables? Tables;
    public H264Pps? Pps;
    public readonly int[] FieldPoc = new int[2];
    public int Poc, FrameNum;
    public bool MmcoReset;
    public int PicId;
    public int LongRef;
    /// <summary>[field * 64 + list * 32 + ref]</summary>
    public readonly int[] RefPoc = new int[2 * 2 * 32];
    /// <summary>[field * 2 + list]</summary>
    public readonly int[] RefCount = new int[4];
    public bool Mbaff, FieldPicture;
    public int Reference;
    public int Recovered;
    public bool InvalidGap, Gray;
    public int SeiRecoveryFrameCnt;

    // threads
    /// <summary>Finished lines of the top field (or of the frame, if it was not coded as fields) and of the bottom field.</summary>
    public readonly RowProgress[] Progress = [new(), new()];
    /// <summary>The fields a job was queued for.</summary>
    public int Started;
    /// <summary>For a copy: the picture in the DPB.</summary>
    public H264Picture? Origin;
    /// <summary>The DPB slot and the jobs that need the picture.</summary>
    private int _holds;

    public void AddHold() => Interlocked.Increment(ref _holds);
    /// <summary>True if this was the last one.</summary>
    public bool ReleaseHold() => Interlocked.Decrement(ref _holds) == 0;

    public void Report(int structure, int lines) => Progress[structure == Pict.Bottom ? 1 : 0].Report(lines);

    public void Complete(int structure)
    {
        if ((structure & Pict.Top) != 0) Progress[0].Complete();
        if ((structure & Pict.Bottom) != 0) Progress[1].Complete();
    }

    /// <summary>Waits for the first <paramref name="lines"/> lines of the frame, or of one field.</summary>
    public void AwaitLines(int reference, bool field, int lines)
    {
        if (!FieldPicture) Progress[0].Await(field ? 2 * lines : lines);
        else if (field) Progress[reference == Pict.Bottom ? 1 : 0].Await(lines);
        else
        {
            Progress[0].Await((lines + 1) >> 1);
            Progress[1].Await((lines + 1) >> 1);
        }
    }

    public bool InUse => F.HasBuffers;
    public RefBuffer? Buffer0 => F.HasBuffers ? F.Planes[0].Buffer : null;

    private bool _tablesReleased;

    /// <summary>
    /// The decoder's half of <see cref="Unref"/>, if jobs still use the picture: the tables must be recycled in the same order as
    /// without threads.
    /// </summary>
    public void Retire()
    {
        Tables?.Release();
        _tablesReleased = true;
    }

    /// <summary>Fills <see cref="GrainFrame"/> from the finished picture.</summary>
    public void ApplyGrain()
    {
        if (Grain is not null) Grain.Apply(GrainFrame, F, GrainSeed);
        else F.CopyDataTo(GrainFrame);
    }

    /// <summary>ff_h264_unref_picture.</summary>
    public void Unref()
    {
        if (!F.HasBuffers) return;
        F.Unref();
        GrainFrame.Unref();
        (Grain, NeedsGrain) = (null, false);
        if (!_tablesReleased) Tables?.Release();
        _tablesReleased = false;
        Tables = null;
        Pps = null;
        FieldPoc.AsSpan().Clear();
        Poc = FrameNum = PicId = LongRef = Reference = Recovered = SeiRecoveryFrameCnt = 0;
        MmcoReset = Mbaff = FieldPicture = InvalidGap = Gray = false;
        RefPoc.AsSpan().Clear();
        RefCount.AsSpan().Clear();
    }

    /// <summary>ff_h264_ref_picture.</summary>
    public void Ref(H264Picture s)
    {
        F.Ref(s.F);
        Tables = s.Tables?.AddRef();
        Pps = s.Pps;
        s.FieldPoc.CopyTo(FieldPoc, 0);
        s.RefPoc.CopyTo(RefPoc, 0);
        s.RefCount.CopyTo(RefCount, 0);
        (Poc, FrameNum, MmcoReset, LongRef, Mbaff, FieldPicture, Reference, Recovered, Gray, InvalidGap, SeiRecoveryFrameCnt) =
            (s.Poc, s.FrameNum, s.MmcoReset, s.LongRef, s.Mbaff, s.FieldPicture, s.Reference, s.Recovered, s.Gray, s.InvalidGap, s.SeiRecoveryFrameCnt);
    }
}

/// <summary>H264Ref: one entry of a reference list, possibly describing a single field.</summary>
internal struct H264Ref
{
    public H264Picture? Parent;
    public byte[]? Buf0, Buf1, Buf2;
    public int Off0, Off1, Off2;
    public int Stride, UvStride;
    public int Reference, Poc, PicId;

    public static H264Ref From(H264Picture p)
    {
        var r = new H264Ref { Parent = p, Reference = p.Reference, Poc = p.Poc, PicId = p.PicId };
        var pl = p.F.Planes;
        (r.Buf0, r.Off0, r.Stride) = (pl[0].Buffer!.Array, pl[0].Offset, pl[0].Stride);
        if (pl.Length > 1)
        {
            (r.Buf1, r.Off1, r.UvStride) = (pl[1].Buffer!.Array, pl[1].Offset, pl[1].Stride);
            (r.Buf2, r.Off2) = (pl[2].Buffer!.Array, pl[2].Offset);
        }
        return r;
    }

    public void AsField(int parity)
    {
        if (parity == Pict.Bottom)
        {
            Off0 += Stride;
            Off1 += UvStride;
            Off2 += UvStride;
        }
        Reference = parity;
        Stride *= 2;
        UvStride *= 2;
        Poc = Parent!.FieldPoc[parity == Pict.Bottom ? 1 : 0];
    }
}

internal struct Mmco
{
    public const int End = 0, Short2Unused = 1, Long2Unused = 2, Short2Long = 3, SetMaxLong = 4, Reset = 5, Long = 6;
    public int Opcode, ShortPicNum, LongArg;
}
