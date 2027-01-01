// Port of libavcodec/bsf/extract_extradata.c as used by avformat_find_stream_info (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format;

/// <summary>Finds the global headers (parameter sets) at the start of a packet of a stream without extradata.</summary>
public static class ExtractExtradata
{
    public static bool Supports(CodecId id) => id is CodecId.Av1 or CodecId.Avs2 or CodecId.Avs3 or CodecId.Cavs or CodecId.H264 or CodecId.Hevc or
        CodecId.Mpeg1video or CodecId.Mpeg2video or CodecId.Mpeg4 or CodecId.Vc1 or CodecId.Vvc or CodecId.Lcevc;

    /// <summary>The extradata, or null when the packet has none.</summary>
    public static byte[]? Extract(CodecId id, ReadOnlySpan<byte> d) => id switch
    {
        CodecId.H264 or CodecId.Hevc or CodecId.Vvc => H2645(id, d),
        CodecId.Mpeg1video or CodecId.Mpeg2video => Mpeg12(d),
        CodecId.Mpeg4 or CodecId.Cavs or CodecId.Avs2 or CodecId.Avs3 => Mpeg4(d),
        CodecId.Vc1 => Vc1(d),
        CodecId.Av1 => Av1(d),
        CodecId.Lcevc => Lcevc(d),
        _ => null,
    };

    /// <summary>
    /// extract_extradata_lcevc: a unit with the sequence, global and additional information blocks of each unit. The blocks count
    /// bytes without emulation prevention, but keep it in the copy.
    /// </summary>
    private static byte[]? Lcevc(ReadOnlySpan<byte> d, bool strict = false)
    {
        List<byte> result = [];
        if (strict && d.Length >= 4 && d.IndexOf("\0\0\u0001"u8) < 0) return Invalid(strict);
        for (int start = d.IndexOf("\0\0\u0001"u8); start >= 0;)
        {
            var unit = d[(start + 3)..];
            int next = unit.IndexOf("\0\0\u0001"u8);
            start = next < 0 ? -1 : start + 3 + next;
            if (next >= 0) unit = unit[..next];
            while (unit.Length > 0 && unit[^1] == 0) unit = unit[..^1];
            if (unit.Length < 2 || (unit[0] >> 1 & 31) is not (28 or 29)) continue;
            int p = 2, zeros = 0, last = unit.Length - 1; // the last byte is the trailing bit
            bool any = false, config = false;
            while (p < last)
            {
                int block = p, code = Next(unit, ref p, ref zeros), size = code >> 5;
                if (size == 6) return Invalid(strict);
                if (size == 7)
                {
                    long n = 0;
                    for (int i = 0, b = 128; i < 10 && (b & 128) != 0; i++)
                    {
                        if (p >= unit.Length) return Invalid(strict);
                        b = Next(unit, ref p, ref zeros);
                        n = Math.Min(n << 7 | (uint)b & 127, int.MaxValue);
                    }
                    size = (int)n;
                }
                if (size > last - p) return Invalid(strict);
                for (int i = 0; i < size; i++)
                {
                    if (p >= last) return Invalid(strict);
                    Next(unit, ref p, ref zeros);
                }
                if ((code & 31) is not (0 or 1 or 5)) continue;
                if (!any) result.AddRange(result.Count == 0 ? [0, 0, 0, 1, unit[0], unit[1]] : (ReadOnlySpan<byte>)[0, 0, 1, unit[0], unit[1]]);
                (any, config) = (true, config | (code & 31) != 5);
                result.AddRange(unit[block..p]);
            }
            if (any && !config) return Invalid(strict);
            if (any) result.Add(0x80);
        }
        return result.Count == 0 ? null : [.. result];

        // the next byte of the payload, without an emulation prevention byte before it
        static int Next(ReadOnlySpan<byte> u, ref int p, ref int zeros)
        {
            if (zeros >= 2 && u[p] == 3 && p + 1 < u.Length) (p, zeros) = (p + 1, 0);
            int b = u[p++];
            zeros = b == 0 ? zeros + 1 : 0;
            return b;
        }
    }

    /// <summary>avpriv_find_start_code: returns the position after the 4 byte code (or the end) and the last four bytes seen.</summary>
    internal static int FindStartCode(ReadOnlySpan<byte> d, int p, ref uint state)
    {
        for (int i = 0; i < 3 && p < d.Length; i++)
        {
            uint tmp = state << 8;
            state = tmp + d[p++];
            if (tmp == 0x100) return p;
        }
        if (p >= d.Length) return p;
        int k = d[(p - 3)..].IndexOf([(byte)0, (byte)0, (byte)1]);
        int q = k < 0 || p - 3 + k + 4 > d.Length ? d.Length : p - 3 + k + 4;
        state = (uint)(d[q - 4] << 24 | d[q - 3] << 16 | d[q - 2] << 8 | d[q - 1]);
        return q;
    }

    private static byte[]? Vc1(ReadOnlySpan<byte> d)
    {
        uint state = uint.MaxValue;
        bool has = false;
        for (int p = 0; p < d.Length;)
        {
            p = FindStartCode(d, p, ref state);
            if (state is 0x10F or 0x10E) has = true;
            else if (has && (state & ~0xFFu) == 0x100) return p > 4 ? d[..(p - 4)].ToArray() : null;
        }
        return null;
    }

    private static byte[]? Mpeg4(ReadOnlySpan<byte> d)
    {
        uint state = uint.MaxValue;
        for (int p = 0; p < d.Length;)
        {
            p = FindStartCode(d, p, ref state);
            if (state is 0x1B3 or 0x1B6) return p > 4 ? d[..(p - 4)].ToArray() : null;
        }
        return null;
    }

    private static byte[]? Mpeg12(ReadOnlySpan<byte> d)
    {
        uint state = uint.MaxValue;
        bool found = false;
        for (int i = 0; i < d.Length; i++)
        {
            state = (state << 8) | d[i];
            if (state == 0x1B3) found = true;
            else if (found && state != 0x1B5 && state is < 0x200 and >= 0x100) return d[..(i - 3)].ToArray();
        }
        return null;
    }

    /// <summary>Extract as the bitstream filter does it: invalid data, like a packet of H.264, HEVC or VVC without start codes, is an error.</summary>
    internal static byte[]? ExtractStrict(CodecId id, ReadOnlySpan<byte> d) => id switch
    {
        CodecId.H264 or CodecId.Hevc or CodecId.Vvc => H2645(id, d, null, true),
        CodecId.Av1 => Av1(d, true),
        CodecId.Lcevc => Lcevc(d, true),
        _ => Extract(id, d),
    };

    /// <summary>The extradata as Extract; what remains of the packet without it goes to <paramref name="rest"/> (option remove).</summary>
    internal static byte[]? Remove(CodecId id, ReadOnlySpan<byte> d, MemoryStream rest)
    {
        rest.SetLength(0);
        if (id is CodecId.H264 or CodecId.Hevc or CodecId.Vvc) return H2645(id, d, rest, true);
        var e = Extract(id, d);
        if (e is not null) rest.Write(d[e.Length..]);
        return e;
    }

    /// <summary>True when nothing but zeros is left of a unit without its emulation prevention bytes.</summary>
    private static bool OnlyZeros(ReadOnlySpan<byte> nal)
    {
        int zeros = 0;
        foreach (byte b in nal)
        {
            if (b == 0) zeros++;
            else if (b == 3 && zeros >= 2) zeros = 0;
            else return false;
        }
        return true;
    }

    private static byte[]? H2645(CodecId id, ReadOnlySpan<byte> d, MemoryStream? others = null, bool strict = false)
    {
        int units = 0;
        bool hevc = id == CodecId.Hevc, vvc = id == CodecId.Vvc, sps = false, vps = false;
        MemoryStream? o = null;
        int p = 0;
        while (d.Length - p >= 4)
        {
            int k = d[p..].IndexOf([(byte)0, (byte)0, (byte)1]);
            if (k < 0 || p + k + 3 >= d.Length)
            {
                if (strict && units == 0) throw SharpFFException.InvalidData("No start code is found.");
                break;
            }
            p += k + 3;
            // ff_h2645_extract_rbsp: the raw unit ends at the next start code (after an escape also at 00 00 02)
            var rest = d[p..];
            int len = rest.Length, from = 0;
            bool escaped = false;
            while (true)
            {
                int z = rest[from..].IndexOf([(byte)0, (byte)0]);
                if (z < 0 || from + z + 2 >= rest.Length) break;
                int at = from + z;
                byte c = rest[at + 2];
                if (c == 1 || c == 2 && escaped) { len = at; break; }
                if (c == 3) { escaped = true; from = at + 3; }
                else from = at + (c == 0 ? 1 : 3);
            }
            var nal = rest[..len];
            p += len;
            if (nal.Length < (hevc || vvc ? 2 : 1) || (nal[0] & 0x80) != 0) continue;
            if (nal[0] == 0 && OnlyZeros(nal) && !d[p..].StartsWith((ReadOnlySpan<byte>)[0, 0, 1, 0xE0])) continue;
            int type = vvc ? nal[1] >> 3 : hevc ? nal[0] >> 1 & 0x3F : nal[0] & 0x1F;
            if (vvc && ((nal[1] & 7) == 0 || type is >= 7 and <= 11 && (nal[1] & 7) != 1)) continue;
            if (hevc && ((nal[1] & 7) == 0 || ((nal[0] & 1) << 5 | nal[1] >> 3) == 63)) continue;
            units++;
            if (vvc ? type is not (14 or 15 or 16) : hevc ? type is not (32 or 33 or 34) : type is not (7 or 8))
            {
                if (others is null) continue;
                if (others.Length == 0) others.WriteByte(0);
                else if (vvc && type is >= 12 and <= 18) others.WriteByte(0);
                others.Write([0, 0, 1]);
                others.Write(nal);
                continue;
            }
            if (type == (vvc ? 15 : hevc ? 33 : 7)) sps = true;
            if (hevc && type == 32) vps = true;
            o ??= new();
            o.Write([0, 0, 0, 1]);
            o.Write(nal);
        }
        return o is not null && sps && (!hevc || vps) ? o.ToArray() : null;
    }

    private static byte[]? Av1(ReadOnlySpan<byte> d, bool strict = false)
    {
        MemoryStream? o = null;
        bool seq = false;
        while (!d.IsEmpty)
        {
            byte h = d[0];
            int type = h >> 3 & 15, pos = 1 + (h >> 2 & 1);
            long size;
            if ((h & 0x80) != 0 || pos > d.Length) return Invalid(strict);
            if ((h & 2) != 0)
            {
                if (!Leb(d, ref pos, out size)) return Invalid(strict);
            }
            else size = d.Length - pos;
            if (size > d.Length - pos) return Invalid(strict);
            int total = pos + (int)size;
            bool global = type == 1;
            if (type == 5)
            {
                int q = pos;
                global = Leb(d[..total], ref q, out long mt) && mt is 1 or 2;
            }
            if (global)
            {
                (o ??= new()).Write(d[..total]);
                seq |= type == 1;
            }
            d = d[total..];
        }
        return seq ? o!.ToArray() : null;
    }

    private static byte[]? Invalid(bool strict) => strict ? throw SharpFFException.InvalidData("extract_extradata: invalid data") : null;

    private static bool Leb(ReadOnlySpan<byte> d, ref int pos, out long v)
    {
        v = 0;
        for (int i = 0; i < 8; i++)
        {
            if (pos >= d.Length) return false;
            byte b = d[pos++];
            v |= (long)(b & 0x7F) << (i * 7);
            if ((b & 0x80) == 0) return true;
        }
        return false;
    }
}
