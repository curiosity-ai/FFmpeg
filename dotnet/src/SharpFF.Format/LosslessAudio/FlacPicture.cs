// Port of libavformat/flac_picture.c and of flac_write_picture in flacenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.LosslessAudio;

public static class FlacPicture
{
    /// <summary>ff_id3v2_picture_types.</summary>
    public static readonly string[] PictureTypes =
    [
        "Other", "32x32 pixels 'file icon'", "Other file icon", "Cover (front)", "Cover (back)", "Leaflet page",
        "Media (e.g. label side of CD)", "Lead artist/lead performer/soloist", "Artist/performer", "Conductor", "Band/Orchestra",
        "Composer", "Lyricist/text writer", "Recording Location", "During recording", "During performance",
        "Movie/video screen capture", "A bright coloured fish", "Illustration", "Band/artist logotype", "Publisher/Studio logotype",
    ];

    /// <summary>ff_id3v2_mime_tags.</summary>
    public static readonly (string Mime, CodecId Id)[] MimeTypes =
    [
        ("image/gif", CodecId.Gif), ("image/jpeg", CodecId.Mjpeg), ("image/jpg", CodecId.Mjpeg), ("image/jxl", CodecId.Jpegxl),
        ("image/png", CodecId.Png), ("image/tiff", CodecId.Tiff), ("image/bmp", CodecId.Bmp), ("image/webp", CodecId.Webp),
        ("JPG", CodecId.Mjpeg), ("PNG", CodecId.Png),
    ];

    /// <summary>
    /// ff_flac_parse_picture: adds an attached picture stream from <paramref name="newStream"/>; false for unusable blocks.
    /// <paramref name="io"/> is only read when a muxer truncated the block size to 24 bits.
    /// </summary>
    public static bool Parse(ReadOnlySpan<byte> b, Func<MediaStream> newStream, IOReader? io, bool explode = false)
    {
        if (b.Length < 34) return Unusable(explode);
        uint type = U32(ref b);
        if (type >= PictureTypes.Length)
        {
            Unusable(explode);
            type = 0;
        }
        uint len = U32(ref b);
        if (len is 0 or >= 64 || len + 24 > b.Length) return Unusable(explode);
        string mime = Encoding.Latin1.GetString(b[..(int)len]).Split('\0')[0];
        b = b[(int)len..];
        int m = Array.FindIndex(MimeTypes, x => x.Mime == mime);
        if (m < 0)
        {
            Log.Warn($"Unknown attached picture mimetype: {mime}.");
            return false;
        }
        var id = MimeTypes[m].Id;
        len = U32(ref b);
        if (b.Length < 20 || len > b.Length - 20) return Unusable(explode);
        string? desc = len > 0 ? Encoding.UTF8.GetString(b[..(int)len]).Split('\0')[0] : null;
        b = b[(int)len..];
        int width = (int)U32(ref b), height = (int)U32(ref b);
        b = b[8..];
        len = U32(ref b);
        var pkt = new Packet();
        if (len == 0 || len > b.Length)
        {
            if (len > 500 * 1024 * 1024 || io is null || len <= b.Length || (len & 0xFFFFFF) != b.Length) return Unusable(explode);
            if (io.Length >= 0 && len - b.Length > io.Length - io.Position) throw SharpFFException.InvalidData("truncated picture");
            var d = pkt.Alloc((int)len);
            b.CopyTo(d);
            io.ReadExact(d[b.Length..]);
        }
        else pkt.CopyFrom(b[..(int)len]);
        if (pkt.Size >= 8 && BinaryPrimitives.ReadUInt64BigEndian(pkt.Data) == 0x89504E470D0A1A0A) id = CodecId.Png;

        var st = newStream();
        (st.Par.CodecType, st.Par.CodecId, st.Par.Width, st.Par.Height) = (MediaType.Video, id, width, height);
        st.Disposition |= Disposition.AttachedPic;
        Meta.Set(st.Metadata, "comment", PictureTypes[type]);
        if (desc is not null) Meta.Set(st.Metadata, "title", desc);
        pkt.StreamIndex = st.Index;
        pkt.Flags |= PacketFlags.Key;
        st.AttachedPic = pkt;
        return true;
    }

    private static bool Unusable(bool explode) => explode ? throw SharpFFException.InvalidData("Error parsing attached picture") : false;

    private static uint U32(ref ReadOnlySpan<byte> b)
    {
        uint v = BinaryPrimitives.ReadUInt32BigEndian(b);
        b = b[4..];
        return v;
    }

    /// <summary>flac_write_picture: writes one complete PICTURE metadata block (never the last block).</summary>
    public static void Write(IOWriter io, MediaStream st, Packet pkt, ref uint attachedTypes)
    {
        int m = Array.FindIndex(MimeTypes, x => x.Id == st.Par.CodecId);
        if (m < 0) throw SharpFFException.InvalidArgument($"No mimetype is known for stream {st.Index}, cannot write an attached picture.");
        string mime = MimeTypes[m].Mime;
        int type = VorbisComment.Get(st.Metadata, "comment") is { } c ? Math.Max(0, Array.FindIndex(PictureTypes, p => p.Equals(c, StringComparison.OrdinalIgnoreCase))) : 0;
        if ((attachedTypes & 1u << type & 6) != 0) throw SharpFFException.InvalidArgument($"Duplicate attachment for type '{PictureTypes[type]}'");
        if (type == 1 && (st.Par.CodecId != CodecId.Png || st.Par.Width != 32 || st.Par.Height != 32))
            throw SharpFFException.InvalidArgument("File icon attachment must be a 32x32 PNG");
        attachedTypes |= 1u << type;
        var desc = Encoding.UTF8.GetBytes(VorbisComment.Get(st.Metadata, "title") ?? "");
        long len = 4 + 4 + mime.Length + 4 + desc.Length + 4 + 4 + 4 + 4 + 4 + (long)pkt.Size;
        if (len >= 1 << 24) throw SharpFFException.InvalidArgument($"Picture block too big {len} >= {1 << 24}");
        io.WriteByte(6);
        io.WriteU24BE((uint)len);
        io.WriteU32BE((uint)type);
        io.WriteU32BE((uint)mime.Length);
        io.WriteTag(mime);
        io.WriteU32BE((uint)desc.Length);
        io.Write(desc);
        io.WriteU32BE((uint)st.Par.Width);
        io.WriteU32BE((uint)st.Par.Height);
        io.WriteU32BE(st.Par.PixelFormat == PixelFormat.None ? 0 : (uint)PixelFormats.Get(st.Par.PixelFormat).BitsPerPixel);
        io.WriteU32BE(0);
        io.WriteU32BE((uint)pkt.Size);
        io.Write(pkt.Data);
    }
}
