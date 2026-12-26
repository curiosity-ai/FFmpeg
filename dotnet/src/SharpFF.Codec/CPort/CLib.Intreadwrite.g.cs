// Port of libavutil/intreadwrite.h (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.CPort;

internal abstract partial class CLib
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte AV_RB8(PU8 p) => p.A[p.O];
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_WB8(PU8 p, uint v) => p.A[p.O] = (byte)v;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort AV_RL16(PU8 p) => BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(p.A, p.O, 2));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_WL16(PU8 p, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(p.A, p.O, 2), v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort AV_RN16(PU8 p) => BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(p.A, p.O, 2));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_WN16(PU8 p, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(p.A, p.O, 2), v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort AV_RN16A(PU8 p) => BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(p.A, p.O, 2));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_WN16A(PU8 p, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(p.A, p.O, 2), v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort AV_RL16A(PU8 p) => BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(p.A, p.O, 2));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_WL16A(PU8 p, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(p.A, p.O, 2), v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort AV_RB16(PU8 p) => BinaryPrimitives.ReadUInt16BigEndian(new ReadOnlySpan<byte>(p.A, p.O, 2));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_WB16(PU8 p, ushort v) => BinaryPrimitives.WriteUInt16BigEndian(new Span<byte>(p.A, p.O, 2), v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort AV_RB16A(PU8 p) => BinaryPrimitives.ReadUInt16BigEndian(new ReadOnlySpan<byte>(p.A, p.O, 2));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_WB16A(PU8 p, ushort v) => BinaryPrimitives.WriteUInt16BigEndian(new Span<byte>(p.A, p.O, 2), v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint AV_RL32(PU8 p) => BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(p.A, p.O, 4));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_WL32(PU8 p, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(p.A, p.O, 4), v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint AV_RN32(PU8 p) => BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(p.A, p.O, 4));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_WN32(PU8 p, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(p.A, p.O, 4), v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint AV_RN32A(PU8 p) => BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(p.A, p.O, 4));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_WN32A(PU8 p, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(p.A, p.O, 4), v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint AV_RL32A(PU8 p) => BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(p.A, p.O, 4));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_WL32A(PU8 p, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(p.A, p.O, 4), v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint AV_RB32(PU8 p) => BinaryPrimitives.ReadUInt32BigEndian(new ReadOnlySpan<byte>(p.A, p.O, 4));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_WB32(PU8 p, uint v) => BinaryPrimitives.WriteUInt32BigEndian(new Span<byte>(p.A, p.O, 4), v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint AV_RB32A(PU8 p) => BinaryPrimitives.ReadUInt32BigEndian(new ReadOnlySpan<byte>(p.A, p.O, 4));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_WB32A(PU8 p, uint v) => BinaryPrimitives.WriteUInt32BigEndian(new Span<byte>(p.A, p.O, 4), v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong AV_RL64(PU8 p) => BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(p.A, p.O, 8));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_WL64(PU8 p, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(p.A, p.O, 8), v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong AV_RN64(PU8 p) => BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(p.A, p.O, 8));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_WN64(PU8 p, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(p.A, p.O, 8), v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong AV_RN64A(PU8 p) => BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(p.A, p.O, 8));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_WN64A(PU8 p, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(p.A, p.O, 8), v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong AV_RL64A(PU8 p) => BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(p.A, p.O, 8));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_WL64A(PU8 p, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(p.A, p.O, 8), v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong AV_RB64(PU8 p) => BinaryPrimitives.ReadUInt64BigEndian(new ReadOnlySpan<byte>(p.A, p.O, 8));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_WB64(PU8 p, ulong v) => BinaryPrimitives.WriteUInt64BigEndian(new Span<byte>(p.A, p.O, 8), v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong AV_RB64A(PU8 p) => BinaryPrimitives.ReadUInt64BigEndian(new ReadOnlySpan<byte>(p.A, p.O, 8));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_WB64A(PU8 p, ulong v) => BinaryPrimitives.WriteUInt64BigEndian(new Span<byte>(p.A, p.O, 8), v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint AV_RL24(PU8 p) { var s = p.A.AsSpan(p.O, 3); return (uint)s[0] | (uint)s[1] << 8 | (uint)s[2] << 16; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_WL24(PU8 p, uint v) { var s = p.A.AsSpan(p.O, 3); s[0] = (byte)(v); s[1] = (byte)(v >> 8); s[2] = (byte)(v >> 16); }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint AV_RB24(PU8 p) { var s = p.A.AsSpan(p.O, 3); return (uint)s[0] << 16 | (uint)s[1] << 8 | (uint)s[2]; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_WB24(PU8 p, uint v) { var s = p.A.AsSpan(p.O, 3); s[0] = (byte)(v >> 16); s[1] = (byte)(v >> 8); s[2] = (byte)(v); }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong AV_RL48(PU8 p) { var s = p.A.AsSpan(p.O, 6); return (ulong)s[0] | (ulong)s[1] << 8 | (ulong)s[2] << 16 | (ulong)s[3] << 24 | (ulong)s[4] << 32 | (ulong)s[5] << 40; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_WL48(PU8 p, ulong v) { var s = p.A.AsSpan(p.O, 6); s[0] = (byte)(v); s[1] = (byte)(v >> 8); s[2] = (byte)(v >> 16); s[3] = (byte)(v >> 24); s[4] = (byte)(v >> 32); s[5] = (byte)(v >> 40); }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong AV_RB48(PU8 p) { var s = p.A.AsSpan(p.O, 6); return (ulong)s[0] << 40 | (ulong)s[1] << 32 | (ulong)s[2] << 24 | (ulong)s[3] << 16 | (ulong)s[4] << 8 | (ulong)s[5]; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_WB48(PU8 p, ulong v) { var s = p.A.AsSpan(p.O, 6); s[0] = (byte)(v >> 40); s[1] = (byte)(v >> 32); s[2] = (byte)(v >> 24); s[3] = (byte)(v >> 16); s[4] = (byte)(v >> 8); s[5] = (byte)(v); }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_COPY16(PU8 d, PU8 s) => s.A.AsSpan(s.O, 2).CopyTo(d.A.AsSpan(d.O, 2));
    public static void AV_COPY16U(PU8 d, PU8 s) => s.A.AsSpan(s.O, 2).CopyTo(d.A.AsSpan(d.O, 2));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_COPY32(PU8 d, PU8 s) => s.A.AsSpan(s.O, 4).CopyTo(d.A.AsSpan(d.O, 4));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_COPY32U(PU8 d, PU8 s) => s.A.AsSpan(s.O, 4).CopyTo(d.A.AsSpan(d.O, 4));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_ZERO32(PU8 d) => d.A.AsSpan(d.O, 4).Clear();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_COPY64(PU8 d, PU8 s) => s.A.AsSpan(s.O, 8).CopyTo(d.A.AsSpan(d.O, 8));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_COPY64U(PU8 d, PU8 s) => s.A.AsSpan(s.O, 8).CopyTo(d.A.AsSpan(d.O, 8));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_ZERO64(PU8 d) => d.A.AsSpan(d.O, 8).Clear();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_COPY128(PU8 d, PU8 s) => s.A.AsSpan(s.O, 16).CopyTo(d.A.AsSpan(d.O, 16));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_COPY128U(PU8 d, PU8 s) => s.A.AsSpan(s.O, 16).CopyTo(d.A.AsSpan(d.O, 16));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AV_ZERO128(PU8 d) => d.A.AsSpan(d.O, 16).Clear();
    public static void AV_SWAP64(PU8 a, PU8 b) { ulong x = AV_RN64(a), y = AV_RN64(b); AV_WN64(a, y); AV_WN64(b, x); }
}
