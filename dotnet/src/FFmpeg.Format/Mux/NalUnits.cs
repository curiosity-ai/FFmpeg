// Port of libavformat/nal.c and the writer of libavformat/avc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using FFmpeg.Codec;
using FFmpeg.Util;

namespace FFmpeg.Format.Mux;

/// <summary>Annex B to length-prefixed NAL units, and the decoder configuration records made of them.</summary>
internal static class NalUnits
{
    public static bool HasStartCode(ReadOnlySpan<byte> d) => d.StartsWith((ReadOnlySpan<byte>)[0, 0, 1]) || d.StartsWith((ReadOnlySpan<byte>)[0, 0, 0, 1]);

    /// <summary>ff_nal_find_startcode: position of the next 00 00 01 at or after p, with a zero before it, or d.Length.</summary>
    private static int FindStartCode(ReadOnlySpan<byte> d, int p)
    {
        int i = d[p..].IndexOf((ReadOnlySpan<byte>)[0, 0, 1]);
        // like C, a start code in the last three bytes is not one
        if (i < 0 || p + i >= d.Length - 3) return d.Length;
        i += p;
        return i > p && d[i - 1] == 0 ? i - 1 : i;
    }

    /// <summary>ff_nal_units_create_list. Returns the size of the units with their 4 byte lengths.</summary>
    public static int Split(ReadOnlySpan<byte> d, List<Range> units)
    {
        units.Clear();
        int size = 0, p = FindStartCode(d, 0);
        while (true)
        {
            while (p < d.Length && d[p++] == 0) { }
            if (p == d.Length) return size;
            int next = FindStartCode(d, p), end = next;
            while (end > p && d[end - 1] == 0) end--;
            units.Add(p..end);
            size += 4 + end - p;
            p = next;
        }
    }

    public static void Write(IOWriter io, ReadOnlySpan<byte> d, List<Range> units)
    {
        foreach (var r in units)
        {
            io.WriteU32BE((uint)(r.End.Value - r.Start.Value));
            io.Write(d[r]);
        }
    }

    /// <summary>ff_isom_write_avcc.</summary>
    public static void WriteAvcC(IOWriter io, ReadOnlySpan<byte> d)
    {
        if (d.Length <= 6) throw FFmpegException.InvalidData("H.264 extradata too short");
        if (!HasStartCode(d))
        {
            io.Write(d);
            return;
        }
        var units = new List<Range>();
        Split(d, units);
        List<byte[]> sps = [], pps = [], ext = [];
        foreach (var r in units)
        {
            var u = d[r];
            if (u.IsEmpty) continue;
            var (list, max) = (u[0] & 0x1f) switch { 7 => (sps, 32), 8 => (pps, 256), 13 => (ext, 256), _ => (null, 0) };
            if (list is null) continue;
            list.Add(u.ToArray());
            if (u.Length > ushort.MaxValue || list.Count >= max) throw FFmpegException.InvalidData("invalid H.264 parameter sets");
        }
        if (sps.Count == 0 || sps[0].Length < 4 || pps.Count == 0) throw FFmpegException.InvalidData("H.264 parameter sets missing");
        var s = sps[0];
        io.Write([1, s[1], s[2], s[3], 0xff, (byte)(0xe0 | sps.Count)]);
        Sets(sps);
        io.WriteByte((byte)pps.Count);
        Sets(pps);
        if (s[1] is 66 or 77 or 88) return;
        var (chroma, luma, chromaDepth) = ParseSps(s.AsSpan(1));
        io.Write([(byte)(0xfc | chroma), (byte)(0xf8 | (luma - 8)), (byte)(0xf8 | (chromaDepth - 8)), (byte)ext.Count]);
        Sets(ext);

        void Sets(List<byte[]> l)
        {
            foreach (var x in l)
            {
                io.WriteU16BE((ushort)x.Length);
                io.Write(x);
            }
        }
    }

    /// <summary>The start of ff_avc_decode_sps: chroma_format_idc and the bit depths.</summary>
    private static (int Chroma, int Luma, int ChromaDepth) ParseSps(ReadOnlySpan<byte> d)
    {
        // ff_nal_unit_extract_rbsp
        var rbsp = new byte[d.Length + 8];
        int n = 0;
        for (int i = 0; i < d.Length; i++)
        {
            if (i >= 2 && i < d.Length - 1 && d[i] == 3 && d[i - 1] == 0 && d[i - 2] == 0) continue;
            rbsp[n++] = d[i];
        }
        var br = new BitReader(rbsp.AsSpan(0, n));
        int profile = (int)br.Read(8);
        br.Skip(16);
        Ue(ref br); // sps_id
        if (profile is not (100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134)) return (1, 8, 8);
        int chroma = Ue(ref br);
        if (chroma == 3) br.Skip(1);
        return (chroma, Ue(ref br) + 8, Ue(ref br) + 8);

        static int Ue(ref BitReader b)
        {
            int z = 0;
            while (z < 32 && !b.ReadBit()) z++;
            return z is 0 or 32 ? 0 : (int)((1u << z) - 1 + b.Read(z));
        }
    }

    /// <summary>ff_isom_write_hvcc / ff_isom_write_vvcc for input that already is a configuration record.</summary>
    public static void WriteRecord(IOWriter io, ReadOnlySpan<byte> d, string codec)
    {
        if (d.Length < 6) throw FFmpegException.InvalidData($"{codec} extradata too short");
        if (HasStartCode(d)) throw FFmpegException.NotSupported($"making a configuration record from Annex B {codec} extradata is not implemented");
        io.Write(d);
    }
}
