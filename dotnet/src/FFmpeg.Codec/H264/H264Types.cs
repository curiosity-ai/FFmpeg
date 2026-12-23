// Port of parts of libavcodec/h264dec.h, h264_picture.c and mpegutils.h (LGPL-2.1-or-later).
using System.Buffers;
using System.Runtime.CompilerServices;
using FFmpeg.Util;

namespace FFmpeg.Codec.H264;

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

/// <summary>Per-picture macroblock tables, shared by reference count between picture references.</summary>
internal sealed class PicTables(int mbStride, int mbHeight, int bStride)
{
    public readonly int MbStride = mbStride, MbHeight = mbHeight;
    /// <summary>All per-MB tables are indexed with the biased mb_xy (see <see cref="H264Decoder.MbBias"/>).</summary>
    public readonly byte[] Qscale = new byte[mbStride * (mbHeight + 3) + 2];
    public readonly int[] MbType = new int[mbStride * (mbHeight + 3) + 2];
    public readonly int[][] Mv = [new int[bStride * mbHeight * 4 + 8], new int[bStride * mbHeight * 4 + 8]];
    public readonly sbyte[][] RefIndex = [new sbyte[4 * (mbStride * (mbHeight + 3) + 2)], new sbyte[4 * (mbStride * (mbHeight + 3) + 2)]];
    public int Refs;
}

internal sealed class H264Picture
{
    public const int DelayedRef = 4;
    public readonly Frame F = new();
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

    public bool InUse => F.HasBuffers;
    public RefBuffer? Buffer0 => F.HasBuffers ? F.Planes[0].Buffer : null;

    /// <summary>ff_h264_unref_picture.</summary>
    public void Unref(Stack<PicTables> pool)
    {
        if (!F.HasBuffers) return;
        F.Unref();
        if (Tables is not null && --Tables.Refs == 0 && pool.Count < 40) pool.Push(Tables);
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
        Tables = s.Tables;
        if (Tables is not null) Tables.Refs++;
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
