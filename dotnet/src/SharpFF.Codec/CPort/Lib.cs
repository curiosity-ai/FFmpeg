// Port of the helpers of libavutil/common.h, macros.h and intreadwrite.h that ported code calls by name (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.CPort;

internal static partial class Lib
{
    public const int ErrInvalidData = -1094995529, ErrPatchWelcome = -1163346256, ErrBug = -558323010, ErrEof = -541478725, ErrNoMem = -12, ErrInval = -22,
        ErrNoSys = -38, ErrAgain = -11, ErrRange = -34;

    /// <summary>Throws for negative C return codes.</summary>
    public static int Check(int ret, string what)
    {
        if (ret < 0) throw ret == ErrPatchWelcome ? new SharpFFException(ErrorCode.NotSupported, what) : SharpFFException.InvalidData(what);
        return ret;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static T Min<T>(T a, T b) where T : INumber<T> => a < b ? a : b;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static T Max<T>(T a, T b) where T : INumber<T> => a > b ? a : b;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Abs(int a) => a < 0 ? -a : a;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static long Abs(long a) => a < 0 ? -a : a;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float Abs(float a) => MathF.Abs(a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double Abs(double a) => Math.Abs(a);
    /// <summary>FFSIGN: 1 for positive values, else -1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Sign(int a) => a > 0 ? 1 : -1;
    /// <summary>FFDIFFSIGN.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int DiffSign(int a, int b) => (a > b ? 1 : 0) - (a < b ? 1 : 0);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Align(int x, int a) => (x + a - 1) & ~(a - 1);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int CeilRShift(int a, int b) => -(-a >> b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int RoundedDiv(int a, int b) => (a >= 0 ? a + (b >> 1) : a - (b >> 1)) / b;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Clip(int a, int lo, int hi) => a < lo ? lo : a > hi ? hi : a;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static long Clip(long a, long lo, long hi) => a < lo ? lo : a > hi ? hi : a;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static byte ClipUInt8(int a) => MathUtil.ClipUInt8(a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static sbyte ClipInt8(int a) => MathUtil.ClipInt8(a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static short ClipInt16(int a) => MathUtil.ClipInt16(a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static ushort ClipUInt16(int a) => MathUtil.ClipUInt16(a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int ClipInt32(long a) => MathUtil.ClipInt32(a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static uint ClipUIntP2(int a, int p) => (uint)MathUtil.ClipUIntP2(a, p);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int ClipIntP2(int a, int p) => MathUtil.ClipIntP2(a, p);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static uint ModUIntP2(uint a, uint p) => a & (1u << (int)p) - 1;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Log2(uint v) => BitOperations.Log2(v);
    /// <summary>av_ceil_log2.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int CeilLog2(int x) => BitOperations.Log2((uint)(x - 1) << 1);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int PopCount(uint v) => BitOperations.PopCount(v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int MidPred(int a, int b, int c) => MathUtil.MidPred(a, b, c);

    /// <summary>av_image_check_size.</summary>
    public static int AvImageCheckSize(uint w, uint h, int logOffset, AvCtx ctx) => (int)w <= 0 || (int)h <= 0 || (long)(w + 128) * (h + 128) >= int.MaxValue / 8 ? ErrInval : 0;
    /// <summary>fill_rectangle; strides are in elements.</summary>
    public static void FillRectangle<T>(HPtr<T> p, int w, int h, int stride, uint val, int size) where T : struct, System.Numerics.INumberBase<T>
    {
        var v = T.CreateTruncating(val);
        for (int y = 0; y < h; y++, p += stride) p.Span(w).Fill(v);
    }

    /// <summary>median4: mean of the two middle values.</summary>
    public static int Median4(int a, int b, int c, int d) => a < b ? c < d ? (Math.Min(b, d) + Math.Max(a, c)) / 2 : (Math.Min(b, c) + Math.Max(a, d)) / 2
        : c < d ? (Math.Min(a, d) + Math.Max(b, c)) / 2 : (Math.Min(a, c) + Math.Max(b, d)) / 2;

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static uint AV_RB32(Ptr<byte> p) => BinaryPrimitives.ReadUInt32BigEndian(p.Span(4));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static ushort AV_RB16(Ptr<byte> p) => BinaryPrimitives.ReadUInt16BigEndian(p.Span(2));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static uint AV_RB24(Ptr<byte> p) => (uint)(p[0] << 16 | p[1] << 8 | p[2]);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static uint AV_RL32(Ptr<byte> p) => BinaryPrimitives.ReadUInt32LittleEndian(p.Span(4));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static ushort AV_RL16(Ptr<byte> p) => BinaryPrimitives.ReadUInt16LittleEndian(p.Span(2));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static uint AV_RN32A(Ptr<byte> p) => AV_RL32(p);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static ushort AV_RN16A(Ptr<byte> p) => AV_RL16(p);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static ulong AV_RN64A(Ptr<byte> p) => BinaryPrimitives.ReadUInt64LittleEndian(p.Span(8));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void AV_WN32A(Ptr<byte> p, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(p.Span(4), v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void AV_WN16A(Ptr<byte> p, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(p.Span(2), v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void AV_WN64A(Ptr<byte> p, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(p.Span(8), v);
    // vectors of two shorts
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static uint AV_RN32A(Ptr<short> p) => (ushort)p[0] | (uint)p[1] << 16;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void AV_WN32A(Ptr<short> p, uint v) { p[1] = (short)(v >> 16); p[0] = (short)v; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void AV_COPY32(Ptr<short> d, Ptr<short> s) { d[1] = s[1]; d[0] = s[0]; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void AV_ZERO32(Ptr<short> d) { d[1] = 0; d[0] = 0; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void AV_COPY32(Ptr<byte> d, Ptr<byte> s) => AV_WN32A(d, AV_RN32A(s));
}
