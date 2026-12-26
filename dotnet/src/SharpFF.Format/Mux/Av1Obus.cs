// Port of libavformat/av1.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Mux;

internal static class Av1Obus
{
    /// <summary>parse_obu_header: the size of the unit with its header, or -1.</summary>
    private static int ParseHeader(ReadOnlySpan<byte> d, out int type, out int start)
    {
        (type, start) = (d.IsEmpty ? 0 : d[0] >> 3 & 15, 1);
        if (d.IsEmpty || (d[0] & 0x80) != 0) return -1;
        bool sized = (d[0] & 2) != 0;
        if ((d[0] & 4) != 0) start++;
        long size = 0;
        if (sized)
        {
            for (int i = 0; i < 8; i++)
            {
                if (start >= d.Length) return -1;
                byte b = d[start++];
                size |= (long)(b & 127) << (i * 7);
                if ((b & 128) == 0) break;
            }
        }
        else size = d.Length - start;
        size += start;
        return start > d.Length || size > d.Length ? -1 : (int)size;
    }

    /// <summary>ff_av1_filter_obus: drops the units that are not stored in containers. Returns the size, writing when io is given.</summary>
    public static int Filter(IOWriter? io, ReadOnlySpan<byte> d)
    {
        int size = 0;
        while (!d.IsEmpty)
        {
            int len = ParseHeader(d, out int type, out _);
            if (len < 0) throw SharpFFException.InvalidData("invalid AV1 unit");
            if (type is not (2 or 7 or 8 or 15))
            {
                io?.Write(d[..len]);
                size += len;
            }
            d = d[len..];
        }
        return size;
    }

    /// <summary>ff_isom_write_av1c.</summary>
    public static void WriteAv1C(IOWriter io, ReadOnlySpan<byte> d, bool writeSequenceHeader)
    {
        if (d.IsEmpty) throw SharpFFException.InvalidData("AV1 extradata missing");
        if ((d[0] & 0x80) != 0)
        {
            if ((d[0] & 0x7f) != 1 || d.Length < 4) throw SharpFFException.InvalidData("invalid AV1 configuration record");
            io.Write(d);
            return;
        }
        ReadOnlySpan<byte> seq = default, header = default;
        var rest = d;
        while (!rest.IsEmpty)
        {
            int len = ParseHeader(rest, out int type, out int start);
            if (len < 0 || type is 1 or 5 && len == start || type == 1 && !seq.IsEmpty) throw SharpFFException.InvalidData("invalid AV1 extradata");
            if (type == 1)
            {
                seq = rest[..len];
                header = rest[start..len];
            }
            rest = rest[len..];
        }
        if (seq.IsEmpty) throw SharpFFException.InvalidData("AV1 sequence header missing");
        io.Write(Configuration(header));
        if (writeSequenceHeader) io.Write(seq);
        while (!d.IsEmpty)
        {
            int len = ParseHeader(d, out int type, out _);
            if (type == 5) io.Write(d[..len]);
            d = d[len..];
        }
    }

    /// <summary>AV1SequenceParameters.</summary>
    internal struct SequenceInfo
    {
        public int Profile, Level, Tier, BitDepth, SubX, SubY, Position, Primaries, Transfer, Matrix;
        public bool Mono, HasColor, FullRange;
    }

    /// <summary>ff_av1_parse_seq_header: from units or a configuration record.</summary>
    public static SequenceInfo Sequence(ReadOnlySpan<byte> d)
    {
        bool record = !d.IsEmpty && (d[0] & 0x80) != 0;
        SequenceInfo q = default;
        if (record)
        {
            if ((d[0] & 0x7f) != 1 || d.Length < 4) throw SharpFFException.InvalidData("invalid AV1 configuration record");
            q = new()
            {
                Profile = d[1] >> 5, Level = d[1] & 31, Tier = d[2] >> 7, BitDepth = 8 + (d[2] >> 5 & 2) + (d[2] >> 4 & 2), Mono = (d[2] & 0x10) != 0,
                SubX = d[2] >> 3 & 1, SubY = d[2] >> 2 & 1, Position = d[2] & 3, Primaries = 2, Transfer = 2, Matrix = 2,
            };
            d = d[4..];
        }
        while (!d.IsEmpty)
        {
            int len = ParseHeader(d, out int type, out int start);
            if (len < 0 || type == 1 && len == start) throw SharpFFException.InvalidData("invalid AV1 extradata");
            if (type == 1) return ParseSequence(d[start..len]);
            d = d[len..];
        }
        return record ? q : throw SharpFFException.InvalidData("AV1 sequence header missing");
    }

    /// <summary>The first four bytes of the record.</summary>
    private static byte[] Configuration(ReadOnlySpan<byte> d)
    {
        var q = ParseSequence(d);
        return [0x81, (byte)(q.Profile << 5 | q.Level), (byte)(q.Tier << 7 | (q.BitDepth > 8 ? 0x40 : 0) | (q.BitDepth > 10 ? 0x20 : 0) | (q.Mono ? 0x10 : 0) | q.SubX << 3 | q.SubY << 2 | q.Position), 0];
    }

    /// <summary>parse_sequence_header.</summary>
    private static SequenceInfo ParseSequence(ReadOnlySpan<byte> d)
    {
        var br = new BitReader(d);
        int profile = (int)br.Read(3), level = 0, tier = 0;
        br.Skip(1);
        bool reduced = br.ReadBit();
        if (reduced) level = (int)br.Read(5);
        else
        {
            bool model = false;
            int delay = 0;
            if (br.ReadBit())
            {
                br.Skip(64);
                if (br.ReadBit())
                {
                    int z = 0;
                    while (z < 32 && br.BitsLeft >= 1 && !br.ReadBit()) z++;
                    if (z < 32) br.Skip(z);
                }
                if (model = br.ReadBit())
                {
                    delay = (int)br.Read(5) + 1;
                    br.Skip(42);
                }
            }
            bool display = br.ReadBit();
            int points = (int)br.Read(5);
            for (int i = 0; i <= points; i++)
            {
                br.Skip(12);
                int l = (int)br.Read(5), t = l > 7 ? (int)br.Read(1) : 0;
                if (model && br.ReadBit()) br.Skip(2 * delay + 1);
                if (display && br.ReadBit()) br.Skip(4);
                if (i == 0) (level, tier) = (l, t);
            }
        }
        int w = (int)br.Read(4), h = (int)br.Read(4);
        br.Skip(w + h + 2);
        if (!reduced && br.ReadBit()) br.Skip(7);
        br.Skip(3);
        if (!reduced)
        {
            br.Skip(4);
            bool order = br.ReadBit();
            if (order) br.Skip(2);
            if ((br.ReadBit() || br.ReadBit()) && !br.ReadBit()) br.Skip(1);
            if (order) br.Skip(3);
        }
        br.Skip(3);
        // parse_color_config
        bool high = br.ReadBit(), twelve = profile == 2 && high && br.ReadBit(), mono = profile != 1 && br.ReadBit();
        int pri = 2, trc = 2, mat = 2, sx = 1, sy = 1, pos = 0;
        bool described = br.ReadBit(), full = false;
        if (described) (pri, trc, mat) = ((int)br.Read(8), (int)br.Read(8), (int)br.Read(8));
        if (mono) full = br.ReadBit();
        else if (pri == 1 && trc == 13 && mat == 0) sx = sy = 0;
        else
        {
            full = br.ReadBit();
            if (profile == 1) sx = sy = 0;
            else if (profile != 0)
            {
                if (twelve)
                {
                    sx = (int)br.Read(1);
                    sy = sx != 0 ? (int)br.Read(1) : 0;
                }
                else sy = 0;
            }
            if (sx != 0 && sy != 0) pos = (int)br.Read(2);
        }
        return new()
        {
            Profile = profile, Level = level, Tier = tier, BitDepth = twelve ? 12 : high ? 10 : 8, SubX = sx, SubY = sy, Position = pos, Primaries = pri, Transfer = trc, Matrix = mat,
            Mono = mono, HasColor = described, FullRange = full,
        };
    }
}
