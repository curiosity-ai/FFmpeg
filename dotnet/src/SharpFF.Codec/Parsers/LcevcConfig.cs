// Port of libavformat/lcevc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.Parsers;

/// <summary>LCEVCDecoderConfigurationRecord: read from lvcC extradata or from NAL units with start codes, and written for MP4.</summary>
public sealed class LcevcConfig
{
    private const int NonIdr = 28, Idr = 29;
    public int Profile, Level, ChromaFormat, LumaDepthMinus8, ChromaDepthMinus8, Width, Height;
    /// <summary>sublevel_idc and the flags of the LCEVC video descriptor of MPEG-TS; not in the record.</summary>
    public int SubLevel;
    public bool ProcessedPlanes, PictureType, FieldType;

    /// <summary>ff_lcvec_parse_config_record.</summary>
    public static LcevcConfig Parse(ReadOnlySpan<byte> d)
    {
        var c = new LcevcConfig();
        if (d.IsEmpty) throw SharpFFException.InvalidData("no LCEVC configuration");
        if (d[0] == 1)
        {
            if (d.Length < 13) throw SharpFFException.InvalidData("LCEVC configuration too short");
            (c.Profile, c.Level, c.ChromaFormat, c.LumaDepthMinus8, c.ChromaDepthMinus8) = (d[1], d[2], d[3] >> 6, d[3] >> 3 & 7, d[3] & 7);
            c.Width = BinaryPrimitives.ReadInt32BigEndian(d[5..]);
            c.Height = BinaryPrimitives.ReadInt32BigEndian(d[9..]);
            return c;
        }
        if (c.Units(d, null, null) == 0) throw SharpFFException.InvalidData("no LCEVC unit");
        return c;
    }

    /// <summary>What <see cref="Parse"/> found before it met an error.</summary>
    public static LcevcConfig ParsePartial(ReadOnlySpan<byte> d)
    {
        if (d.Length >= 13 && d[0] == 1) return Parse(d);
        var c = new LcevcConfig();
        try { if (!d.IsEmpty && d[0] != 1) c.Units(d, null, null); }
        catch (SharpFFException) { }
        return c;
    }

    /// <summary>ff_isom_write_lvcc: the content of the lvcC box.</summary>
    public static byte[] Write(ReadOnlySpan<byte> d)
    {
        if (d.Length <= 6) throw SharpFFException.InvalidData("LCEVC extradata too short");
        if (!d.StartsWith("\0\0\0\u0001"u8) && !d.StartsWith("\0\0\u0001"u8)) return d.ToArray();
        var c = new LcevcConfig();
        List<byte[]> idr = [], other = [];
        if (c.Units(d, idr, other) == 0) throw SharpFFException.InvalidData("no LCEVC unit");
        var s = new MemoryStream();
        Span<byte> n = stackalloc byte[14];
        (n[0], n[1], n[2], n[3], n[4]) = (1, (byte)c.Profile, (byte)c.Level, (byte)(c.ChromaFormat << 6 | c.LumaDepthMinus8 << 3 | c.ChromaDepthMinus8), 0xff);
        BinaryPrimitives.WriteInt32BigEndian(n[5..], c.Width);
        BinaryPrimitives.WriteInt32BigEndian(n[9..], c.Height);
        n[13] = 0xff;
        s.Write(n);
        s.WriteByte((byte)((idr.Count > 0 ? 1 : 0) + (other.Count > 0 ? 1 : 0)));
        foreach (var (list, type) in new[] { (idr, Idr), (other, NonIdr) })
        {
            if (list.Count == 0) continue;
            s.WriteByte((byte)type);
            s.WriteByte((byte)(list.Count >> 8));
            s.WriteByte((byte)list.Count);
            foreach (var u in list) s.Write(u);
        }
        return s.ToArray();
    }

    /// <summary>Visits the units; with lists, each unit without its picture data (and with its size) is added to one.</summary>
    private int Units(ReadOnlySpan<byte> d, List<byte[]>? idr, List<byte[]>? other)
    {
        int count = 0;
        while (d.IndexOf("\0\0\u0001"u8) is >= 0 and var at)
        {
            d = d[(at + 3)..];
            int end = d.IndexOf("\0\0\u0001"u8) is >= 0 and var next ? next : d.Length;
            var raw = d[..end].TrimEnd((byte)0);
            d = d[end..];
            if (raw.Length < 2 || (raw[0] >> 1 & 31) is not (NonIdr or Idr)) continue;
            var unit = Unit(raw);
            ((raw[0] >> 1 & 31) == Idr ? idr : other)?.Add(unit);
            count++;
        }
        return count;
    }

    /// <summary>write_nalu.</summary>
    private byte[] Unit(ReadOnlySpan<byte> raw)
    {
        var data = new byte[raw.Length];
        var from = new int[raw.Length + 1]; // position of each byte in raw
        int n = 0;
        for (int i = 0, zeros = 0; i < raw.Length; i++)
        {
            if (zeros >= 2 && raw[i] == 3) { zeros = 0; continue; }
            zeros = raw[i] == 0 ? zeros + 1 : 0;
            (data[n], from[n++]) = (raw[i], i);
        }
        from[n] = raw.Length;
        var s = new MemoryStream();
        s.Write([0, 0, raw[0], raw[1]]);
        bool sequence = false, global = false;
        for (int p = 2; n - p > 1 && (!sequence || !global);)
        {
            var bits = new BitReader(data.AsSpan(p, n - p));
            int code = (int)bits.Read(3), type = (int)bits.Read(5);
            long size = code;
            if (code == 6) throw SharpFFException.NotSupported("LCEVC payload size type 6");
            if (code == 7)
            {
                size = 0;
                for (int i = 0; i < 10; i++)
                {
                    uint b = bits.BitsLeft >= 8 ? bits.Read(8) : 0;
                    size = size << 7 | b & 127;
                    if (size > int.MaxValue) throw SharpFFException.InvalidData("invalid LCEVC payload size");
                    if ((b & 128) == 0) break;
                }
            }
            size += bits.Position >> 3;
            if (size >= n - p) throw SharpFFException.InvalidData("LCEVC payload exceeds its unit");
            bool keep = type == 5; // additional information
            if (type == 0 && !sequence)
            {
                (Profile, Level, SubLevel) = ((int)bits.Read(4), (int)bits.Read(4), (int)bits.Read(2));
                keep = sequence = true;
            }
            else if (type == 1 && !global)
            {
                GlobalConfig(ref bits);
                keep = global = Width != 0 && Height != 0;
            }
            else if (type == 2)
            {
                bool plain = bits.ReadBit();
                bits.Skip(4);
                PictureType = bits.ReadBit();
                bits.Skip(plain ? 2 : 18);
                FieldType = PictureType && bits.ReadBit();
            }
            if (keep) s.Write(raw[from[p]..from[p + (int)size]]);
            p += (int)size;
        }
        if (!sequence || !global) throw SharpFFException.InvalidData("LCEVC unit without configuration");
        s.WriteByte(0x80);
        var r = s.ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(r, (ushort)(r.Length - 2));
        return r;
    }

    private void GlobalConfig(ref BitReader b)
    {
        bool planes = ProcessedPlanes = b.Read(1) != 0;
        int resolution = (int)b.Read(6);
        b.Skip(1);
        ChromaFormat = (int)b.Read(2);
        b.Skip(2);
        LumaDepthMinus8 = ChromaDepthMinus8 = (int)b.Read(2) * 2;
        if (resolution < 63)
        {
            (Width, Height) = LcevcParser.Resolution(resolution);
            return;
        }
        bool step = b.Read(1) != 0;
        b.Skip(3);
        int upsample = (int)b.Read(3);
        bool filter = b.Read(1) != 0;
        b.Skip(4);
        int tiles = (int)b.Read(2);
        b.Skip(4 + (planes ? 8 : 0) + (step ? 8 : 0));
        b.Skip((upsample == 4 ? 64 : 0) + (filter ? 8 : 0) + (tiles == 3 ? 32 : 0) + (tiles != 0 ? 8 : 0));
        if (b.BitsLeft < 32) throw SharpFFException.InvalidData("LCEVC global configuration too short");
        (Width, Height) = ((int)b.Read(16), (int)b.Read(16));
    }
}
