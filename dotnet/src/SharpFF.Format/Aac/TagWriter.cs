// Port of ff_ape_write_tag of libavformat/apetag.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Aac;

/// <summary>Metadata tags written around raw audio streams.</summary>
internal static class TagWriter
{
    /// <summary>ff_ape_write_tag.</summary>
    public static void WriteApe(IOWriter io, Dictionary<string, string> metadata)
    {
        FormatUtil.StandardizeCreationTime(metadata);
        var items = new MemoryStream();
        uint count = 0;
        Span<byte> head = stackalloc byte[8];
        foreach (var (key, value) in metadata)
        {
            if (!Ascii.IsValid(key)) continue;
            byte[] v = Encoding.UTF8.GetBytes(value);
            head.Clear();
            BinaryPrimitives.WriteInt32LittleEndian(head, v.Length);
            items.Write(head);
            items.Write(Encoding.ASCII.GetBytes(key + "\0"));
            items.Write(v);
            count++;
        }
        if (count == 0) return;
        const uint containsHeader = 1u << 31, isHeader = 1u << 29;
        Block(containsHeader | isHeader);
        io.Write(items.ToArray());
        Block(containsHeader);

        void Block(uint flags)
        {
            io.Write("APETAGEX"u8);
            io.WriteU32LE(2000);
            io.WriteU32LE((uint)items.Length + 32);
            io.WriteU32LE(count);
            io.WriteU32LE(flags);
            io.WriteU64LE(0);
        }
    }
}
