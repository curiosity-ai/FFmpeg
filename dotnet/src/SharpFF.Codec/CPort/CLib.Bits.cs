// Port of libavcodec/get_bits.h, put_bits.h, vlc.c, bytestream.h (LGPL-2.1-or-later).
#pragma warning disable CS8618
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.CPort;

/// <summary>Bit position in a buffer. Bytes behind the array read as zero.</summary>
internal sealed class GetBitContext : ICStruct<GetBitContext>
{
    public PU8 buffer;
    public int index, size_in_bits, size_in_bits_plus8;
    public void CopyFrom(GetBitContext o) => (buffer, index, size_in_bits, size_in_bits_plus8) = (o.buffer, o.index, o.size_in_bits, o.size_in_bits_plus8);
    public void Clear() { buffer = default; index = size_in_bits = size_in_bits_plus8 = 0; }
}

internal sealed class PutBitContext : ICStruct<PutBitContext>
{
    public ulong bit_buf;
    public int bit_left;
    /// <summary>Set before init_put_bits by modules that define BITSTREAM_WRITER_LE.</summary>
    public int le;
    public PU8 buf, buf_ptr, buf_end;
    public void CopyFrom(PutBitContext o) => (bit_buf, bit_left, le, buf, buf_ptr, buf_end) = (o.bit_buf, o.bit_left, o.le, o.buf, o.buf_ptr, o.buf_end);
    public void Clear() { bit_buf = 0; bit_left = le = 0; buf = buf_ptr = buf_end = default; }
}

internal sealed class GetByteContext : ICStruct<GetByteContext>
{
    public PU8 buffer, buffer_end, buffer_start;
    public void CopyFrom(GetByteContext o) => (buffer, buffer_end, buffer_start) = (o.buffer, o.buffer_end, o.buffer_start);
    public void Clear() => buffer = buffer_end = buffer_start = default;
}

internal sealed class PutByteContext : ICStruct<PutByteContext>
{
    public PU8 buffer, buffer_end, buffer_start;
    public int eof;
    public void CopyFrom(PutByteContext o) => (buffer, buffer_end, buffer_start, eof) = (o.buffer, o.buffer_end, o.buffer_start, o.eof);
    public void Clear() { buffer = buffer_end = buffer_start = default; eof = 0; }
}

internal struct VLCElem
{
    public short sym, len;
    // The RL_VLC_ELEM view of the union
    public short level { readonly get => sym; set => sym = value; }
    public sbyte len8 { readonly get => (sbyte)len; set => len = (short)(len & ~255 | (byte)value); }
    public byte run { readonly get => (byte)(len >> 8); set => len = (short)(value << 8 | len & 255); }
}

internal sealed class VLC : ICStruct<VLC>
{
    public int bits, table_size, table_allocated;
    public SPtr<VLCElem> table;
    public void CopyFrom(VLC o) => (bits, table_size, table_allocated, table) = (o.bits, o.table_size, o.table_allocated, o.table);
    public void Clear() { bits = table_size = table_allocated = 0; table = default; }
}

internal sealed class VLCInitState : ICStruct<VLCInitState>
{
    public SPtr<VLCElem> table;
    public uint size;
    public void CopyFrom(VLCInitState o) => (table, size) = (o.table, o.size);
    public void Clear() { table = default; size = 0; }
}

internal abstract partial class CLib
{
    // ---- get_bits.h ----
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected static ulong Cache(GetBitContext g)
    {
        int p = g.buffer.O + (g.index >> 3); var a = g.buffer.A;
        return ((uint)(p + 8) <= (uint)a.Length && p >= 0 ? BinaryPrimitives.ReadUInt64BigEndian(new ReadOnlySpan<byte>(a, p, 8)) : CacheSlow(a, p, true)) << (g.index & 7);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong CacheLE(GetBitContext g)
    {
        int p = g.buffer.O + (g.index >> 3); var a = g.buffer.A;
        return ((uint)(p + 8) <= (uint)a.Length && p >= 0 ? BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(a, p, 8)) : CacheSlow(a, p, false)) >> (g.index & 7);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong CacheSlow(byte[] a, int p, bool be)
    {
        ulong v = 0;
        for (int i = 0; i < 8; i++) if ((uint)(p + i) < (uint)a.Length) v |= (ulong)a[p + i] << 8 * (be ? 7 - i : i);
        return v;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Advance(GetBitContext g, int n) => g.index = Math.Min(g.size_in_bits_plus8, g.index + n);

    public static int init_get_bits(GetBitContext g, PU8 buf, int bits)
    {
        int ret = 0;
        if (bits < 0 || bits >= int.MaxValue - 64 * 8 || buf.IsNull) { bits = 0; buf = default; ret = -1094995529; }
        g.buffer = buf.IsNull ? new PU8([]) : buf;
        (g.size_in_bits, g.size_in_bits_plus8, g.index) = (bits, bits + 8, 0);
        return ret;
    }
    public static int init_get_bits8(GetBitContext g, PU8 buf, int bytes) => init_get_bits(g, buf, bytes > int.MaxValue / 8 || bytes < 0 ? -1 : bytes * 8);
    public static int init_get_bits8_le(GetBitContext g, PU8 buf, int bytes) => init_get_bits8(g, buf, bytes);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int get_bits_count(GetBitContext g) => g.index;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int get_bits_left(GetBitContext g) => g.size_in_bits - g.index;
    public static int get_bits_bytesize(GetBitContext g, int up) => (g.size_in_bits + (up != 0 ? 7 : 0)) >> 3;
    public static PU8 align_get_bits(GetBitContext g)
    {
        int n = -g.index & 7;
        if (n != 0) Advance(g, n);
        return g.buffer + (g.index >> 3);
    }
    public static void skip_bits_long(GetBitContext g, int n) => g.index += Math.Clamp(n, -g.index, g.size_in_bits_plus8 - g.index);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint get_bits(GetBitContext g, int n) { uint r = (uint)(Cache(g) >> 1 >> (63 - n)); Advance(g, n); return r; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint get_bits_long(GetBitContext g, int n) => get_bits(g, n);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int get_bitsz(GetBitContext g, int n) => (int)get_bits(g, n);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint get_bits1(GetBitContext g) => get_bits(g, 1);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint show_bits(GetBitContext g, int n) => (uint)(Cache(g) >> 1 >> (63 - n));
    public static uint show_bits_long(GetBitContext g, int n) => show_bits(g, n);
    public static uint show_bits1(GetBitContext g) => show_bits(g, 1);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void skip_bits(GetBitContext g, int n) => Advance(g, n);
    public static void skip_bits1(GetBitContext g) => Advance(g, 1);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int get_sbits(GetBitContext g, int n) { int r = (int)((long)Cache(g) >> (64 - n)); Advance(g, n); return r; }
    public static int get_sbits_long(GetBitContext g, int n) => n == 0 ? 0 : get_sbits(g, n);
    public static int get_xbits(GetBitContext g, int n)
    {
        int c = (int)(Cache(g) >> 32), sign = ~c >> 31;
        Advance(g, n);
        return (int)((uint)(sign ^ c) >> (32 - n) ^ (uint)sign) - sign;
    }
    public static ulong get_bits64(GetBitContext g, int n) => n <= 32 ? get_bits_long(g, n) : (ulong)get_bits_long(g, n - 32) << 32 | get_bits_long(g, 32);
    public static int decode012(GetBitContext g) => get_bits1(g) == 0 ? 0 : (int)get_bits1(g) + 1;
    public static int decode210(GetBitContext g) => get_bits1(g) != 0 ? 0 : 2 - (int)get_bits1(g);
    public static int get_unary(GetBitContext g, int stop, int len)
    {
        if (len <= 0) return 0;
        ulong c = Cache(g);
        int i = System.Numerics.BitOperations.LeadingZeroCount(stop != 0 ? c : ~c);
        if (i < 57) { i = Math.Min(i, len); Advance(g, i < len ? i + 1 : i); return i; }
        for (i = 0; i < len && get_bits1(g) != stop; i++) { }
        return i;
    }
    public static int skip_1stop_8data_bits(GetBitContext g)
    {
        if (get_bits_left(g) <= 0) return -1094995529;
        while (get_bits1(g) != 0) { skip_bits(g, 8); if (get_bits_left(g) <= 0) return -1094995529; }
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int get_vlc2(GetBitContext g, SPtr<VLCElem> table, int bits, int maxDepth)
    {
        ulong c = Cache(g); var t = table.A; int o = table.O;
        var e = t[o + (int)(c >> (64 - bits))].Value;
        int n = e.len, used = 0;
        if (maxDepth > 1 && n < 0) { used = bits; c <<= bits; bits = -n; e = t[o + e.sym + (int)(c >> (64 - bits))].Value; n = e.len; }
        if (maxDepth > 2 && n < 0) { used += bits; c <<= bits; e = t[o + e.sym + (int)(c >> (64 + n))].Value; n = e.len; }
        Advance(g, used + n);
        return e.sym;
    }

    // The same with BITSTREAM_READER_LE
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint LE_get_bits(GetBitContext g, int n) { uint r = (uint)(CacheLE(g) & ((1UL << n) - 1)); Advance(g, n); return r; }
    public static uint LE_get_bits_long(GetBitContext g, int n) => LE_get_bits(g, n);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int LE_get_bitsz(GetBitContext g, int n) => (int)LE_get_bits(g, n);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint LE_get_bits1(GetBitContext g) => LE_get_bits(g, 1);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint LE_show_bits(GetBitContext g, int n) => (uint)(CacheLE(g) & ((1UL << n) - 1));
    public static uint LE_show_bits_long(GetBitContext g, int n) => LE_show_bits(g, n);
    public static uint LE_show_bits1(GetBitContext g) => LE_show_bits(g, 1);
    public static void LE_skip_bits(GetBitContext g, int n) => Advance(g, n);
    public static void LE_skip_bits1(GetBitContext g) => Advance(g, 1);
    public static int LE_get_sbits(GetBitContext g, int n) => (int)(LE_get_bits(g, n) << (32 - n)) >> (32 - n);
    public static int LE_get_sbits_long(GetBitContext g, int n) => n == 0 ? 0 : LE_get_sbits(g, n);
    public static ulong LE_get_bits64(GetBitContext g, int n) { if (n <= 32) return LE_get_bits_long(g, n); ulong r = LE_get_bits_long(g, 32); return r | (ulong)LE_get_bits_long(g, n - 32) << 32; }
    public static int LE_get_xbits(GetBitContext g, int n)
    {
        int v = (int)LE_get_bits(g, n);
        return (v & 1 << (n - 1)) != 0 ? v : v - (1 << n) + 1;
    }
    public static int LE_decode012(GetBitContext g) => LE_get_bits1(g) == 0 ? 0 : (int)LE_get_bits1(g) + 1;
    public static int LE_decode210(GetBitContext g) => LE_get_bits1(g) != 0 ? 0 : 2 - (int)LE_get_bits1(g);
    public static int LE_get_unary(GetBitContext g, int stop, int len)
    {
        int i;
        for (i = 0; i < len && LE_get_bits1(g) != stop; i++) { }
        return i;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int LE_get_vlc2(GetBitContext g, SPtr<VLCElem> table, int bits, int maxDepth)
    {
        ulong c = CacheLE(g); var t = table.A; int o = table.O;
        var e = t[o + ((int)c & ((1 << bits) - 1))].Value;
        int n = e.len, used = 0;
        if (maxDepth > 1 && n < 0) { used = bits; c >>= bits; bits = -n; e = t[o + e.sym + ((int)c & ((1 << bits) - 1))].Value; n = e.len; }
        if (maxDepth > 2 && n < 0) { used += bits; c >>= bits; e = t[o + e.sym + ((int)c & ((1 << -n) - 1))].Value; n = e.len; }
        Advance(g, used + n);
        return e.sym;
    }

    // ---- golomb.h ----
    public static uint get_ue_golomb_long(GetBitContext g) { uint b = show_bits_long(g, 32); int log = 31 - av_log2(b); skip_bits_long(g, log); return get_bits_long(g, log + 1) - 1; }
    public static int get_ue_golomb(GetBitContext g)
    {
        uint b = show_bits_long(g, 32);
        if (b < 1u << 18) { int log = av_log2(b); if (log < 7) return -1094995529; }
        return (int)get_ue_golomb_long(g);
    }
    public static int get_ue_golomb_31(GetBitContext g) => (int)get_ue_golomb_long(g);
    public static int get_se_golomb(GetBitContext g) { uint u = get_ue_golomb_long(g); return (u & 1) != 0 ? (int)(u >> 1) + 1 : -(int)(u >> 1); }

    // ---- put_bits.h: big-endian, 64-bit buffer ----
    public static void init_put_bits(PutBitContext s, PU8 buf, int size)
    {
        if (size < 0) { size = 0; buf = default; }
        (s.buf, s.buf_ptr, s.buf_end, s.bit_left, s.bit_buf) = (buf, buf, buf + size, 64, 0);
    }
    public static int put_bits_count(PutBitContext s) => (s.buf_ptr.O - s.buf.O) * 8 + 64 - s.bit_left;
    public static int put_bits_left(PutBitContext s) => (s.buf_end.O - s.buf_ptr.O) * 8 - 64 + s.bit_left;
    public static int put_bytes_output(PutBitContext s) => s.buf_ptr.O - s.buf.O;
    public static int put_bytes_count(PutBitContext s, int up) => s.buf_ptr.O - s.buf.O + ((64 - s.bit_left + (up != 0 ? 7 : 0)) >> 3);
    public static PU8 put_bits_ptr(PutBitContext s) => s.buf_ptr;
    public static void put_bits_assume_flushed(PutBitContext pb) { }
    public static void flush_put_bits(PutBitContext s)
    {
        if (s.le != 0)
        {
            for (; s.bit_left < 64; s.bit_left += 8, s.bit_buf >>= 8) s.buf_ptr.Put((byte)s.bit_buf);
            (s.bit_left, s.bit_buf) = (64, 0);
            return;
        }
        if (s.bit_left < 64) s.bit_buf <<= s.bit_left;
        while (s.bit_left < 64) { s.buf_ptr.Put((byte)(s.bit_buf >> 56)); s.bit_buf <<= 8; s.bit_left += 8; }
        (s.bit_left, s.bit_buf) = (64, 0);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void put_bits(PutBitContext s, int n, uint value)
    {
        if (s.le != 0) { put_bits_le(s, n, value); return; }
        if (n < s.bit_left) { s.bit_buf = s.bit_buf << n | value; s.bit_left -= n; return; }
        ulong b = s.bit_left == 64 ? 0 : s.bit_buf << s.bit_left;
        b |= (ulong)value >> (n - s.bit_left);
        if (s.buf_end.O - s.buf_ptr.O >= 8) { AV_WB64(s.buf_ptr, b); s.buf_ptr.O += 8; }
        s.bit_left += 64 - n;
        s.bit_buf = value;
    }
    private static void put_bits_le(PutBitContext s, int n, uint value)
    {
        s.bit_buf |= (ulong)value << (64 - s.bit_left);
        if (n < s.bit_left) { s.bit_left -= n; return; }
        if (s.buf_end.O - s.buf_ptr.O >= 8) { AV_WL64(s.buf_ptr, s.bit_buf); s.buf_ptr.O += 8; }
        s.bit_buf = (ulong)value >> s.bit_left;
        s.bit_left += 64 - n;
    }
    public static void put_sbits(PutBitContext s, int n, int v) => put_bits(s, n, (uint)v & (uint)((1UL << n) - 1));
    public static void put_bits32(PutBitContext s, uint v) => put_bits(s, 32, v);
    public static void align_put_bits(PutBitContext s) => put_bits(s, s.bit_left & 7, 0);
    public static void skip_put_bytes(PutBitContext s, int n) => s.buf_ptr.O += n;

    // ---- bytestream.h (the readers and writers of numbers are in Bytestream.g.cs) ----
    public static void bytestream2_init(GetByteContext g, PU8 buf, int size) { g.buffer = g.buffer_start = buf; g.buffer_end = buf + size; }
    public static void bytestream2_init_writer(PutByteContext p, PU8 buf, int size) { p.buffer = p.buffer_start = buf; p.buffer_end = buf + size; p.eof = 0; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int bytestream2_get_bytes_left(GetByteContext g) => g.buffer_end.O - g.buffer.O;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int bytestream2_get_bytes_left_p(PutByteContext p) => p.buffer_end.O - p.buffer.O;
    private static uint Min(int left, uint size) => (uint)Math.Min((long)left, size);
    public static void bytestream2_skip(GetByteContext g, uint size) => g.buffer.O += (int)Min(g.buffer_end.O - g.buffer.O, size);
    public static void bytestream2_skipu(GetByteContext g, uint size) => g.buffer.O += (int)size;
    public static void bytestream2_skip_p(PutByteContext p, uint size)
    {
        if (p.eof != 0) return;
        uint s2 = Min(p.buffer_end.O - p.buffer.O, size);
        if (s2 != size) p.eof = 1;
        p.buffer.O += (int)s2;
    }
    public static int bytestream2_tell(GetByteContext g) => g.buffer.O - g.buffer_start.O;
    public static int bytestream2_tell_p(PutByteContext p) => p.buffer.O - p.buffer_start.O;
    public static int bytestream2_size(GetByteContext g) => g.buffer_end.O - g.buffer_start.O;
    public static int bytestream2_size_p(PutByteContext p) => p.buffer_end.O - p.buffer_start.O;
    public static int bytestream2_seek(GetByteContext g, int offset, int whence)
    {
        int size = g.buffer_end.O - g.buffer_start.O;
        g.buffer.O = whence switch
        {
            1 => g.buffer.O + av_clip(offset, -(g.buffer.O - g.buffer_start.O), g.buffer_end.O - g.buffer.O),
            2 => g.buffer_end.O + av_clip(offset, -size, 0),
            _ => g.buffer_start.O + av_clip(offset, 0, size),
        };
        return bytestream2_tell(g);
    }
    public static int bytestream2_seek_p(PutByteContext p, int offset, int whence)
    {
        int size = p.buffer_end.O - p.buffer_start.O, left = p.buffer_end.O - p.buffer.O;
        p.eof = whence switch { 1 => left < offset, 2 => offset > 0, _ => size < offset } ? 1 : 0;
        p.buffer.O = whence switch
        {
            1 => p.buffer.O + av_clip(offset, -(p.buffer.O - p.buffer_start.O), left),
            2 => p.buffer_end.O + av_clip(offset, -size, 0),
            _ => p.buffer_start.O + av_clip(offset, 0, size),
        };
        return bytestream2_tell_p(p);
    }
    public static uint bytestream2_get_buffer(GetByteContext g, PU8 dst, uint size)
    {
        int n = (int)Min(g.buffer_end.O - g.buffer.O, size);
        memcpy(dst, g.buffer, n);
        g.buffer.O += n;
        return (uint)n;
    }
    public static uint bytestream2_get_bufferu(GetByteContext g, PU8 dst, uint size) { memcpy(dst, g.buffer, (int)size); g.buffer.O += (int)size; return size; }
    public static uint bytestream2_put_buffer(PutByteContext p, PU8 src, uint size)
    {
        if (p.eof != 0) return 0;
        int n = (int)Min(p.buffer_end.O - p.buffer.O, size);
        if (n != size) p.eof = 1;
        memcpy(p.buffer, src, n);
        p.buffer.O += n;
        return (uint)n;
    }
    public static uint bytestream2_put_bufferu(PutByteContext p, PU8 src, uint size) { memcpy(p.buffer, src, (int)size); p.buffer.O += (int)size; return size; }
    public static void bytestream2_set_buffer(PutByteContext p, byte c, uint size)
    {
        if (p.eof != 0) return;
        int n = (int)Min(p.buffer_end.O - p.buffer.O, size);
        if (n != size) p.eof = 1;
        memset(p.buffer, c, n);
        p.buffer.O += n;
    }
    public static void bytestream2_set_bufferu(PutByteContext p, byte c, uint size) { memset(p.buffer, c, (int)size); p.buffer.O += (int)size; }
    public static uint bytestream2_get_eof(PutByteContext p) => (uint)p.eof;
    public static uint bytestream2_copy_bufferu(PutByteContext p, GetByteContext g, uint size)
    {
        memcpy(p.buffer, g.buffer, (int)size);
        p.buffer.O += (int)size;
        g.buffer.O += (int)size;
        return size;
    }
    public static uint bytestream2_copy_buffer(PutByteContext p, GetByteContext g, uint size)
    {
        if (p.eof != 0) return 0;
        size = Min(g.buffer_end.O - g.buffer.O, size);
        uint s2 = Min(p.buffer_end.O - p.buffer.O, size);
        if (s2 != size) p.eof = 1;
        return bytestream2_copy_bufferu(p, g, s2);
    }
    public static uint bytestream_get_buffer(ref PU8 b, PU8 dst, uint size) { int n = (int)size; memcpy(dst, b, n); b.O += n; return size; }
    public static void bytestream_put_buffer(ref PU8 b, PU8 src, uint size) { memcpy(b, src, (int)size); b.O += (int)size; }

    // ---- vlc.c ----
    private const int InputLE = 4, OutputLE = 8, Static = 1;
    private record struct Code(int Bits, short Symbol, uint Value);
    private static uint Reverse(uint x)
    {
        x = x >> 1 & 0x55555555 | (x & 0x55555555) << 1;
        x = x >> 2 & 0x33333333 | (x & 0x33333333) << 2;
        x = x >> 4 & 0x0f0f0f0f | (x & 0x0f0f0f0f) << 4;
        return BinaryPrimitives.ReverseEndianness(x);
    }

    private static int BuildTable(VLC vlc, int nbBits, Span<Code> codes, int flags)
    {
        if (nbBits > 30) return -22;
        int size = 1 << nbBits, index = vlc.table_size;
        vlc.table_size += size;
        if (vlc.table_size > vlc.table_allocated)
        {
            if ((flags & Static) != 0) return -12;
            vlc.table_allocated = Math.Max(vlc.table_allocated + (1 << vlc.bits), vlc.table_size);
            var old = vlc.table;
            var bigger = CHeap.RentElements<VLCElem>(vlc.table_allocated);
            if (!old.IsNull) { old.A.AsSpan(old.O, Math.Min(index, old.A.Length - old.O)).CopyTo(bigger); CHeap.ReturnStructs(old.A, old.O); }
            (vlc.table, vlc.table_allocated) = (new(bigger), bigger.Length);
        }
        var table = vlc.table + index;
        for (int i = 0; i < codes.Length; i++)
        {
            int n = codes[i].Bits; uint code = codes[i].Value; short symbol = codes[i].Symbol;
            if (n <= nbBits)
            {
                int j = (int)(nbBits == 0 ? 0 : code >> (32 - nbBits)), nb = 1 << (nbBits - n), inc = 1;
                if ((flags & OutputLE) != 0) { j = (int)Reverse(code); inc = 1 << n; }
                for (int k = 0; k < nb; k++, j += inc)
                {
                    ref var e = ref table[j];
                    if ((e.len != 0 || e.sym != 0) && (e.len != n || e.sym != symbol)) return -1094995529;
                    (e.len, e.sym) = ((short)n, symbol);
                }
                continue;
            }
            n -= nbBits;
            uint prefix = code >> (32 - nbBits);
            int sub = n, kk = i + 1;
            codes[i] = codes[i] with { Bits = n, Value = code << nbBits };
            for (; kk < codes.Length; kk++)
            {
                n = codes[kk].Bits - nbBits;
                if (n <= 0) break;
                code = codes[kk].Value;
                if (code >> (32 - nbBits) != prefix) break;
                codes[kk] = codes[kk] with { Bits = n, Value = code << nbBits };
                sub = Math.Max(sub, n);
            }
            sub = Math.Min(sub, nbBits);
            int at = (int)((flags & OutputLE) != 0 ? Reverse(prefix) >> (32 - nbBits) : prefix);
            table[at].len = (short)-sub;
            int subIndex = BuildTable(vlc, sub, codes[i..kk], flags);
            if (subIndex < 0) return subIndex;
            table = vlc.table + index;
            table[at].sym = (short)subIndex;
            if (table[at].sym != subIndex) return -1163346256;
            i = kk - 1;
        }
        for (int i = 0; i < size; i++) if (table[i].len == 0) table[i].sym = -1;
        return index;
    }

    private static int BuildVlc(VLC vlc, int nbBits, Span<Code> codes, int flags)
    {
        int ret = BuildTable(vlc, nbBits, codes, flags);
        if (ret >= 0) return 0;
        vlc.table = default;
        return ret;
    }

    private static void StartVlc(VLC vlc, int nbBits, int flags)
    {
        (vlc.bits, vlc.table_size) = (nbBits, 0);
        if ((flags & Static) == 0) (vlc.table, vlc.table_allocated) = (default, 0);
    }

    private static uint Item(PU8 p, int i, int wrap, int size) => size switch { 1 => p[i * wrap], 2 => AV_RL16(p + i * wrap), _ => AV_RL32(p + i * wrap) };

    public static int vlc_init(VLC vlc, int nb_bits, int nb_codes, PU8 bits, int bits_wrap, int bits_size, PU8 codes, int codes_wrap, int codes_size, int flags) =>
        ff_vlc_init_sparse(vlc, nb_bits, nb_codes, bits, bits_wrap, bits_size, codes, codes_wrap, codes_size, default, 0, 0, flags);

    public static int ff_vlc_init_sparse(VLC vlc, int nb_bits, int nb_codes, PU8 bits, int bits_wrap, int bits_size, PU8 codes, int codes_wrap, int codes_size,
        PU8 symbols, int symbols_wrap, int symbols_size, int flags)
    {
        StartVlc(vlc, nb_bits, flags);
        var pool = ArrayPool<Code>.Shared.Rent(nb_codes);
        try { return Sparse(pool.AsSpan(0, nb_codes), vlc, nb_bits, nb_codes, bits, bits_wrap, bits_size, codes, codes_wrap, codes_size, symbols, symbols_wrap, symbols_size, flags); }
        finally { ArrayPool<Code>.Shared.Return(pool); }
    }

    private static int Sparse(Span<Code> buf, VLC vlc, int nb_bits, int nb_codes, PU8 bits, int bits_wrap, int bits_size, PU8 codes, int codes_wrap, int codes_size,
        PU8 symbols, int symbols_wrap, int symbols_size, int flags)
    {
        int j = 0;
        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < nb_codes; i++)
            {
                uint len = Item(bits, i, bits_wrap, bits_size);
                if (pass == 0 ? len <= nb_bits : len == 0 || len > nb_bits) continue;
                if (len > 3 * nb_bits || len > 32) return -22;
                uint code = Item(codes, i, codes_wrap, codes_size);
                if (code >= 1L << (int)len) return -22;
                code = (flags & InputLE) != 0 ? Reverse(code) : code << (32 - (int)len);
                buf[j++] = new((int)len, (short)(symbols.IsNull ? (uint)i : Item(symbols, i, symbols_wrap, symbols_size)), code);
            }
            if (pass == 0) buf[..j].Sort(static (a, b) => (a.Value >> 1).CompareTo(b.Value >> 1));
        }
        return BuildVlc(vlc, nb_bits, buf[..j], flags);
    }

    public static int ff_vlc_init_from_lengths(VLC vlc, int nb_bits, int nb_codes, PS8 lens, int lens_wrap, PU8 symbols, int symbols_wrap, int symbols_size,
        int offset, int flags, object? logctx)
    {
        StartVlc(vlc, nb_bits, flags);
        var pool = ArrayPool<Code>.Shared.Rent(nb_codes);
        try { return FromLengths(pool.AsSpan(0, nb_codes), vlc, nb_bits, nb_codes, lens, lens_wrap, symbols, symbols_wrap, symbols_size, offset, flags); }
        finally { ArrayPool<Code>.Shared.Return(pool); }
    }

    private static int FromLengths(Span<Code> buf, VLC vlc, int nb_bits, int nb_codes, PS8 lens, int lens_wrap, PU8 symbols, int symbols_wrap, int symbols_size,
        int offset, int flags)
    {
        int j = 0, lenMax = Math.Min(32, 3 * nb_bits); ulong code = 0;
        for (int i = 0; i < nb_codes; i++, lens += lens_wrap)
        {
            int len = lens.V;
            if (len > 0) buf[j++] = new(len, (short)((symbols.IsNull ? (uint)i : Item(symbols, i, symbols_wrap, symbols_size)) + offset), (uint)code);
            else if (len < 0) len = -len;
            else continue;
            if (len > lenMax || (code & ((1u << (32 - len)) - 1)) != 0) return -1094995529;
            code += 1u << (32 - len);
            if (code > uint.MaxValue + 1UL) return -1094995529;
        }
        return BuildVlc(vlc, nb_bits, buf[..j], flags);
    }

    public static void ff_vlc_init_table_from_lengths(SPtr<VLCElem> table, int table_size, int nb_bits, int nb_codes, PS8 lens, int lens_wrap,
        PU8 symbols, int symbols_wrap, int symbols_size, int offset, int flags) =>
        ff_vlc_init_from_lengths(new VLC { table = table, table_allocated = table_size }, nb_bits, nb_codes, lens, lens_wrap, symbols, symbols_wrap, symbols_size, offset, flags | Static, null);

    public static SPtr<VLCElem> ff_vlc_init_tables_from_lengths(VLCInitState state, int nb_bits, int nb_codes, PS8 lens, int lens_wrap,
        PU8 symbols, int symbols_wrap, int symbols_size, int offset, int flags)
    {
        var vlc = new VLC { table = state.table, table_allocated = (int)state.size };
        ff_vlc_init_from_lengths(vlc, nb_bits, nb_codes, lens, lens_wrap, symbols, symbols_wrap, symbols_size, offset, flags | 3, null);
        state.table += vlc.table_size;
        state.size -= (uint)vlc.table_size;
        return vlc.table;
    }

    public static void ff_vlc_init_table_sparse(SPtr<VLCElem> table, int table_size, int nb_bits, int nb_codes, PU8 bits, int bits_wrap, int bits_size,
        PU8 codes, int codes_wrap, int codes_size, PU8 symbols, int symbols_wrap, int symbols_size, int flags) =>
        ff_vlc_init_sparse(new VLC { table = table, table_allocated = table_size }, nb_bits, nb_codes, bits, bits_wrap, bits_size, codes, codes_wrap, codes_size,
            symbols, symbols_wrap, symbols_size, flags | Static);

    public static SPtr<VLCElem> ff_vlc_init_tables(VLCInitState state, int nb_bits, int nb_codes, PU8 bits, int bits_wrap, int bits_size,
        PU8 codes, int codes_wrap, int codes_size, int flags) =>
        ff_vlc_init_tables_sparse(state, nb_bits, nb_codes, bits, bits_wrap, bits_size, codes, codes_wrap, codes_size, default, 0, 0, flags);

    public static SPtr<VLCElem> ff_vlc_init_tables_sparse(VLCInitState state, int nb_bits, int nb_codes, PU8 bits, int bits_wrap, int bits_size,
        PU8 codes, int codes_wrap, int codes_size, PU8 symbols, int symbols_wrap, int symbols_size, int flags)
    {
        var vlc = new VLC { table = state.table, table_allocated = (int)state.size };
        ff_vlc_init_sparse(vlc, nb_bits, nb_codes, bits, bits_wrap, bits_size, codes, codes_wrap, codes_size, symbols, symbols_wrap, symbols_size, flags | 3);
        state.table += vlc.table_size;
        state.size -= (uint)vlc.table_size;
        return vlc.table;
    }

    public static void ff_vlc_free(VLC vlc) { CHeap.ReturnStructs(vlc.table.A, vlc.table.O); vlc.table = default; }
}
