// Port of libavcodec/cbs_av1.c (LGPL-2.1-or-later).
using System.Numerics;
using SharpFF.Codec.CPort;
using SharpFF.Util;
using static SharpFF.Codec.CPort.Lib;

namespace SharpFF.Codec.Av1;

internal sealed partial class Av1Cbs
{
    /// <summary>The canonical form of what was read.</summary>
    public byte[] Out = new byte[1024];
    public int OutBits;
    public byte[] Header = [];
    public int HeaderBits;
    /// <summary>Values derived from the state, in order: the reader adds them, the writer compares its own with them.</summary>
    public int[] Derived = new int[256];
    public int DerivedCount, DerivedNext;
    public Av1Pass Pass;

    public void Put(int n, uint v)
    {
        if (OutBits + n + 7 >> 3 > Out.Length) Array.Resize(ref Out, 2 * Out.Length);
        while (n > 0)
        {
            int free = 8 - (OutBits & 7), k = Math.Min(free, n);
            ref byte b = ref Out[OutBits >> 3];
            uint bits = v >> (n - k) & (1u << k) - 1;
            b = (byte)(free == 8 ? bits << (8 - k) : b | bits << (free - k));
            OutBits += k;
            n -= k;
        }
    }
}

internal static partial class Av1
{
    private static SharpFFException Invalid(string what) => SharpFFException.InvalidData("AV1: " + what);

    private static uint Bits(BitCtx rw, int width)
    {
        if (rw.SizeInBits - rw.Index < width) throw Invalid("invalid value, the bitstream ended");
        return width == 0 ? 0 : GetBitsLong(rw, width);
    }

    /// <summary>ff_cbs_read_unsigned; everything that is read is written at once.</summary>
    internal static uint CbsU(Av1Cbs ctx, BitCtx rw, int width, uint min, uint max)
    {
        uint v = Bits(rw, width);
        if (v < min || v > max) throw Invalid("syntax element out of range");
        ctx.Put(width, v);
        return v;
    }

    internal static int CbsSu(Av1Cbs ctx, BitCtx rw, int width)
    {
        uint v = Bits(rw, width);
        ctx.Put(width, v);
        return (int)(v << (32 - width)) >> (32 - width);
    }

    internal static uint CbsUvlc(Av1Cbs ctx, BitCtx rw, uint min, uint max)
    {
        int zeros = 0;
        while (Bits(rw, 1) == 0) if (++zeros >= 32) throw Invalid("invalid uvlc code"); // C reads up to 32 zeros, and rejects them
        uint bits = Bits(rw, zeros), v = bits + (1u << zeros) - 1;
        if (v < min || v > max) throw Invalid("syntax element out of range");
        ctx.Put(zeros, 0);
        ctx.Put(1, 1);
        ctx.Put(zeros, bits);
        return v;
    }

    internal static uint CbsNs(Av1Cbs ctx, BitCtx rw, uint n)
    {
        int w = BitOperations.Log2(n) + 1;
        uint m = (1u << w) - n;
        if (rw.SizeInBits - rw.Index < w) throw Invalid("invalid value, the bitstream ended");
        uint v = CbsU(ctx, rw, w - 1, 0, uint.MaxValue);
        return v < m ? v : (v << 1) - m + CbsU(ctx, rw, 1, 0, 1);
    }

    internal static uint CbsIncrement(Av1Cbs ctx, BitCtx rw, uint min, uint max)
    {
        uint v = min;
        while (v < max && CbsU(ctx, rw, 1, 0, 1) != 0) v++;
        return v;
    }

    internal static uint CbsSubexp(Av1Cbs ctx, BitCtx rw, uint max)
    {
        uint maxLen = (uint)(BitOperations.Log2(max - 1) - 3), len = CbsIncrement(ctx, rw, 0, maxLen);
        int bits = len != 0 ? (int)(2 + len) : 3;
        uint offset = len != 0 ? 1u << bits : 0;
        return offset + (len < maxLen ? CbsU(ctx, rw, bits, 0, uint.MaxValue) : CbsNs(ctx, rw, max - offset));
    }

    internal static int CbsDeltaQ(Av1Cbs ctx, BitCtx rw)
    {
        int v = Bits(rw, 1) == 0 ? 0 : (int)(Bits(rw, 7) << 25) >> 25;
        ctx.Put(1, v != 0 ? 1u : 0);
        if (v != 0) ctx.Put(7, (uint)v);
        return v;
    }

    internal static uint CbsLeb128(Av1Cbs ctx, BitCtx rw)
    {
        ulong v = 0;
        for (int i = 0; i < 8; i++)
        {
            uint b = Bits(rw, 8);
            v |= (ulong)(b & 127) << (i * 7);
            if ((b & 128) == 0) break;
        }
        if (v > uint.MaxValue) throw Invalid("invalid leb128");
        ulong n = v;
        for (; n > 127; n >>= 7) ctx.Put(8, (uint)(n & 127 | 128));
        ctx.Put(8, (uint)n);
        return (uint)v;
    }

    /// <summary>The macro "infer".</summary>
    internal static int CbsInfer(Av1Cbs ctx, int value)
    {
        if (ctx.Pass == Av1Pass.Write)
        {
            if (ctx.DerivedNext >= ctx.DerivedCount || ctx.Derived[ctx.DerivedNext++] != value) throw Invalid("a value does not match the inferred value");
        }
        else
        {
            if (ctx.DerivedCount == ctx.Derived.Length) Array.Resize(ref ctx.Derived, 2 * ctx.DerivedCount);
            ctx.Derived[ctx.DerivedCount++] = value;
        }
        return value;
    }

    /// <summary>Payload up to the trailing bits (cbs_av1_get_payload_bytes_left).</summary>
    internal static int CbsPayload(Av1Cbs ctx, BitCtx rw)
    {
        int size = 0, start = rw.Index;
        for (int i = 0; rw.SizeInBits - rw.Index >= 8; i++) if (GetBits(rw, 8) != 0) size = i;
        rw.Index = start;
        for (int i = 0; i < size; i++) ctx.Put(8, GetBits(rw, 8));
        return 0;
    }

    internal static int Av1ByteAlignment(Av1Cbs ctx, BitCtx rw)
    {
        if (Bits(rw, -rw.Index & 7) != 0) throw Invalid("alignment bits are not zero");
        ctx.Put(-ctx.OutBits & 7, 0);
        return 0;
    }

    internal static int Av1FrameHeaderObu(Av1Cbs ctx, BitCtx rw, AV1RawFrameHeader current, int redundant)
    {
        if (ctx.SeenFrameHeader != 0)
        {
            if (redundant == 0) throw Invalid("invalid repeated frame header OBU");
            for (int i = 0; i < ctx.HeaderBits; i += 8)
            {
                int n = Math.Min(ctx.HeaderBits - i, 8);
                uint v = (uint)ctx.Header[i >> 3] >> (8 - n);
                CbsU(ctx, rw, n, v, v);
            }
            return 0;
        }
        if (redundant != 0 && ctx.Pass != Av1Pass.Read) throw Invalid("invalid redundant frame header OBU"); // C reads it, but does not write it
        int start = rw.Index, err = Av1UncompressedHeader(ctx, rw, current);
        if (err < 0) return err;
        ctx.TileNum = 0;
        ctx.SeenFrameHeader = current.ShowExistingFrame != 0 ? 0 : 1;
        if (ctx.SeenFrameHeader == 0) return 0;
        ctx.HeaderBits = rw.Index - start;
        int bytes = ctx.HeaderBits + 7 >> 3;
        if (ctx.Header.Length < bytes) ctx.Header = new byte[Math.Max(bytes, 256)];
        rw.Buf.AsSpan(rw.Start + (start >> 3), bytes).CopyTo(ctx.Header);
        return 0;
    }
}

public enum Av1Pass
{
    /// <summary>The reader. It keeps the values that depend on the state for <see cref="Av1Rewriter.BeginWrite"/>.</summary>
    Read,
    /// <summary>The writer, which has a state of its own, different after errors.</summary>
    Write,
}

/// <summary>
/// The coded bitstream reader and writer for AV1 in one step: checks an open bitstream unit and returns it in the form in which C writes
/// what it has read.
/// </summary>
public sealed class Av1Rewriter(Av1Pass pass)
{
    private const int Sequence = 1, Delimiter = 2, FrameHeader = 3, TileGroup = 4, Metadata = 5, Frame = 6, RedundantHeader = 7, TileList = 8, Padding = 15;

    private readonly Av1Cbs _c = new() { Pass = pass };
    private readonly BitCtx _r = new();
    private byte[] _in = new byte[4096];

    /// <summary>Forgets the units read so far.</summary>
    public void BeginRead() => _c.DerivedCount = 0;

    /// <summary>The next calls write the units that <paramref name="reader"/> has read up to now.</summary>
    public void BeginWrite(Av1Rewriter reader)
    {
        (_c.Derived, reader._c.Derived) = (reader._c.Derived, _c.Derived);
        (_c.DerivedCount, _c.DerivedNext, reader._c.DerivedCount) = (reader._c.DerivedCount, 0, 0);
    }

    /// <summary>False for the reserved types, which C keeps as they are, without decomposing them.</summary>
    public static bool IsKnown(int type) => type is >= Sequence and <= TileList or Padding;

    /// <summary>cbs_av1_read_obu_header: checks the reserved bits.</summary>
    public static void CheckHeader(ReadOnlySpan<byte> unit)
    {
        if ((unit[0] & 0x81) != 0 || (unit[0] & 4) != 0 && (unit[1] & 7) != 0) throw SharpFFException.InvalidData("AV1: invalid OBU header");
    }

    /// <summary>
    /// Rewrites the payload of a unit that starts at <paramref name="start"/>. The result is the returned header, valid until the next call, and
    /// after it the bytes of the unit from <paramref name="rest"/> on.
    /// </summary>
    public ReadOnlySpan<byte> Rewrite(ReadOnlySpan<byte> unit, int start, out int rest)
    {
        if (_in.Length < unit.Length + 64) _in = new byte[Math.Max(unit.Length + 64, 2 * _in.Length)];
        unit.CopyTo(_in);
        _in.AsSpan(unit.Length, 64).Clear();
        _r.Init(new(_in, 0), unit.Length * 8);
        _c.OutBits = 0;
        int type = unit[0] >> 3 & 15, err = 0;
        _r.Index = start * 8;
        rest = unit.Length;
        switch (type)
        {
            case Sequence:
                var seq = new AV1RawSequenceHeader();
                err = Av1.Av1SequenceHeaderObu(_c, _r, seq);
                if (err >= 0) _c.SequenceHeader = seq;
                break;
            case Delimiter: err = Av1.Av1TemporalDelimiterObu(_c, _r); break;
            case FrameHeader or RedundantHeader: err = Av1.Av1FrameHeaderObu(_c, _r, new(), type == RedundantHeader ? 1 : 0); break;
            case Frame or TileGroup:
                if (type == Frame) err = Av1.Av1FrameObu(_c, _r, new());
                if (err < 0) break;
                if (_c.SeenFrameHeader == 0 || _r.Index >= _r.SizeInBits) throw SharpFFException.InvalidData("AV1: invalid tile group");
                err = Av1.Av1TileGroupObu(_c, _r, new());
                if (_r.Index >= _r.SizeInBits) throw SharpFFException.InvalidData("AV1: no data in the tile group");
                break;
            case TileList:
                err = Av1.Av1TileListObu(_c, _r, new());
                if (_r.Index >= _r.SizeInBits) throw SharpFFException.InvalidData("AV1: no data in the tile list");
                break;
            case Metadata: err = Av1.Av1MetadataObu(_c, _r, new()); break;
            case Padding: err = Av1.CbsPayload(_c, _r); break;
            default: throw SharpFFException.InvalidData("AV1: unknown OBU type");
        }
        if (err < 0) throw SharpFFException.InvalidData("AV1: invalid OBU");
        if (type is TileGroup or Frame or TileList) rest = _r.Index >> 3;
        else
        {
            if (unit.Length > start)
            {
                int bits = _r.SizeInBits - _r.Index, written = _c.OutBits;
                if (bits <= 0 || Lib.GetBits1(_r) == 0) throw SharpFFException.InvalidData("AV1: missing trailing bit");
                int first = -_r.Index & 7;
                if (first != 0 && Lib.GetBits(_r, first) != 0 || unit[(_r.Index >> 3)..].ContainsAnyExcept((byte)0)) throw SharpFFException.InvalidData("AV1: invalid trailing bits");
                _c.OutBits = written;
            }
            if (_c.OutBits > 0)
            {
                _c.Put(1, 1);
                _c.Put(-_c.OutBits & 7, 0);
            }
        }
        return _c.Out.AsSpan(0, _c.OutBits >> 3);
    }
}
