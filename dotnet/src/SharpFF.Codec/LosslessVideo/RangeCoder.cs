// Port of libavcodec/rangecoder.{c,h} (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessVideo;

/// <summary>zero_state (low byte) and one_state (high byte) of every state. An inline array lets the JIT drop the bounds check for byte indices.</summary>
[InlineArray(256)]
internal struct RacTransitions { private ushort _e0; }

internal sealed class RacTables
{
    public RacTransitions T;
    public static readonly RacTables Default = CreateDefault();

    public int One(int i) => T[i & 255] >> 8;

    /// <summary>ff_build_rac_states(c, 0.05 * (1LL &lt;&lt; 32), 256 - 8).</summary>
    private static RacTables CreateDefault()
    {
        const long One = 1L << 32;
        const int MaxP = 256 - 8;
        int factor = (int)(0.05 * One);
        Span<byte> one = stackalloc byte[256];
        one.Clear();
        int last = 0;
        long p = One / 2;
        for (int i = 0; i < 128; i++)
        {
            int p8 = (int)((256 * p + One / 2) >> 32);
            if (p8 <= last) p8 = last + 1;
            if (last != 0 && last < 256 && p8 <= MaxP) one[last] = (byte)p8;
            p += ((One - p) * factor + One / 2) >> 32;
            last = p8;
        }
        for (int i = 256 - MaxP; i <= MaxP; i++)
        {
            if (one[i] != 0) continue;
            p = (i * One + 128) >> 8;
            p += ((One - p) * factor + One / 2) >> 32;
            int p8 = (int)((256 * p + One / 2) >> 32);
            if (p8 <= i) p8 = i + 1;
            if (p8 > MaxP) p8 = MaxP;
            one[i] = (byte)p8;
        }
        var t = new RacTables();
        for (int i = 0; i < 256; i++)
            t.T[i] = (ushort)(one[i] << 8 | (i is >= 1 and < 255 ? (byte)(256 - one[256 - i]) : 0));
        return t;
    }

    /// <summary>The AC_RANGE_CUSTOM_TAB part of ff_ffv1_init_slice_state.</summary>
    public static RacTables FromStateTransition(ReadOnlySpan<byte> st)
    {
        var t = new RacTables();
        for (int i = 1; i < 256; i++) t.T[i] = (ushort)(st[i] << 8 | (byte)(256 - st[256 - i]));
        return t;
    }
}

/// <summary>Range decoder registers. The data span and the tables are passed separately so that hot loops can keep everything in locals.</summary>
internal struct RacDecoder
{
    public const int MaxOverread = 2;
    public int Low, Range, Pos, End, Overread;

    /// <summary>ff_init_range_decoder.</summary>
    public void Init(ReadOnlySpan<byte> buf)
    {
        (Range, Pos, End, Overread) = (0xFF00, 2, buf.Length, 0);
        Low = buf.Length >= 2 ? BinaryPrimitives.ReadUInt16BigEndian(buf) : buf.Length == 1 ? buf[0] << 8 : 0;
        if (Low >= 0xFF00)
        {
            Low = 0xFF00;
            End = Pos;
        }
    }

    /// <summary>get_rac.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Get(ref byte state, ReadOnlySpan<byte> buf, ref readonly RacTransitions t)
    {
        int s = state;
        uint tr = t[s];
        int range1 = (Range * s) >> 8;
        int r = Range - range1;
        int bit;
        if (Low < r)
        {
            state = (byte)tr;
            Range = r;
            bit = 0;
        }
        else
        {
            Low -= r;
            state = (byte)(tr >> 8);
            Range = range1;
            bit = 1;
        }
        if (Range < 0x100)
        {
            Range <<= 8;
            Low <<= 8;
            if (Pos < End && (uint)Pos < (uint)buf.Length) Low += buf[Pos++];
            else Overread++;
        }
        return bit;
    }

    public const int Error = -0x41444E49; // AVERROR_INVALIDDATA

    /// <summary>get_symbol_inline.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetSymbolInline(Span<byte> st, bool signed, ReadOnlySpan<byte> buf, ref readonly RacTransitions t)
    {
        st = st[..32];
        if (Get(ref st[0], buf, in t) != 0) return 0;
        int e = 0;
        while (Get(ref st[(1 + Math.Min(e, 9)) & 31], buf, in t) != 0)
            if (++e > 31) return Error;
        uint a = 1;
        for (int i = e - 1; i >= 0; i--)
            a += a + (uint)Get(ref st[(22 + Math.Min(i, 9)) & 31], buf, in t);
        int neg = signed ? -Get(ref st[(11 + Math.Min(e, 10)) & 31], buf, in t) : 0;
        return ((int)a ^ neg) - neg;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public int GetSymbol(Span<byte> st, bool signed, ReadOnlySpan<byte> buf, RacTables t) => GetSymbolInline(st, signed, buf, in t.T);
    public int GetSymbol(Span<byte> st, ReadOnlySpan<byte> buf, RacTables t) => GetSymbol(st, false, buf, t);

    public bool GetBit(ref byte state, ReadOnlySpan<byte> buf, RacTables t) => Get(ref state, buf, in t.T) != 0;
}

/// <summary>Range encoder registers; Start/End delimit the slice's part of the output array.</summary>
internal struct RacEncoder
{
    public int Low, Range, Pos, End, Start, OutstandingCount, OutstandingByte;

    /// <summary>ff_init_range_encoder.</summary>
    public void Init(int start, int size) =>
        (Low, Range, Pos, Start, End, OutstandingCount, OutstandingByte) = (0, 0xFF00, start, start, start + size, 0, -1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Renorm(Span<byte> buf)
    {
        if ((uint)(Low - 0xFF01) >= 0xFF)
        {
            int mask = (Low - 0xFF01) >> 31;
            buf[Pos] = (byte)(OutstandingByte + 1 + mask);
            if (OutstandingByte >= 0) Pos++;
            for (; OutstandingCount > 0; OutstandingCount--) buf[Pos++] = (byte)mask;
            OutstandingByte = Low >> 8;
        }
        else OutstandingCount++;
        Low = (Low & 0xFF) << 8;
        Range <<= 8;
    }

    /// <summary>put_rac.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Put(ref byte state, bool bit, Span<byte> buf, ref readonly RacTransitions t)
    {
        int s = state;
        uint tr = t[s];
        int range1 = (Range * s) >> 8;
        int r = Range - range1;
        if (!bit)
        {
            Range = r;
            state = (byte)tr;
        }
        else
        {
            Low += r;
            Range = range1;
            state = (byte)(tr >> 8);
        }
        if (Range < 0x100) Renorm(buf);
    }

    /// <summary>put_symbol_inline without statistics.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PutSymbolInline(Span<byte> st, int v, bool signed, Span<byte> buf, ref readonly RacTransitions t)
    {
        st = st[..32];
        if (v == 0)
        {
            Put(ref st[0], true, buf, in t);
            return;
        }
        uint a = signed ? (uint)Math.Abs((long)v) : (uint)v;
        int e = BitOperations.Log2(a);
        Put(ref st[0], false, buf, in t);
        // e prefix ones followed by a zero, mantissa from the top, sign: one loop body per kind keeps the inlined code small
        for (int i = 0; i <= e; i++) Put(ref st[(1 + Math.Min(i, 9)) & 31], i < e, buf, in t);
        for (int i = e - 1; i >= 0; i--) Put(ref st[(22 + Math.Min(i, 9)) & 31], ((a >> i) & 1) != 0, buf, in t);
        if (signed) Put(ref st[(11 + Math.Min(e, 10)) & 31], v < 0, buf, in t);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void PutSymbol(Span<byte> st, int v, bool signed, Span<byte> buf, RacTables t) => PutSymbolInline(st, v, signed, buf, in t.T);

    /// <summary>ff_rac_terminate; returns the number of bytes written.</summary>
    public int Terminate(bool version1, Span<byte> buf, RacTables t)
    {
        if (version1)
        {
            byte s = 129;
            Put(ref s, false, buf, in t.T);
        }
        Range = 0xFF;
        Low += 0xFF;
        Renorm(buf);
        Range = 0xFF;
        Renorm(buf);
        return Pos - Start;
    }

    /// <summary>get_rac_count.</summary>
    public readonly int BitCount
    {
        get
        {
            int x = Pos - Start + OutstandingCount;
            if (OutstandingByte >= 0) x++;
            return 8 * x - MathUtil.Log2((uint)Range);
        }
    }
}
