// Port of the shared parts of libavformat/asf.{c,h} (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Asf;

internal static class AsfCommon
{
    /// <summary>ff_asf_metadata_conv.</summary>
    public static readonly (string Native, string Generic)[] MetadataConv =
    [
        ("WM/AlbumArtist", "album_artist"), ("WM/AlbumTitle", "album"), ("Author", "artist"), ("Description", "comment"), ("WM/Composer", "composer"),
        ("WM/EncodedBy", "encoded_by"), ("WM/EncodingSettings", "encoder"), ("WM/Genre", "genre"), ("WM/Language", "language"),
        ("WM/OriginalFilename", "filename"), ("WM/PartOfSet", "disc"), ("WM/SetSubTitle", "disc_subtitle"), ("WM/Publisher", "publisher"),
        ("WM/Tool", "encoder"), ("WM/TrackNumber", "track"), ("WM/MediaStationCallSign", "service_provider"), ("WM/MediaStationName", "service_name"),
    ];

    private const long FileTimeEpoch = 116444736000000000;
    public static long ToFileTime(long avTime) => avTime * 10 + FileTimeEpoch;
    public static long FromFileTime(long fileTime) => fileTime / 10 - FileTimeEpoch / 10;

    /// <summary>ff_asf_handle_byte_array: attached pictures and ID3 tags. False when the value has another meaning.</summary>
    public static bool HandleByteArray(Demuxer d, Func<MediaStream> newStream, string name, int len)
    {
        if (name == "WM/Picture") ReadPicture(d.IO, newStream, len);
        else if (name == "ID3") Id3.Apply(Id3.ReadV2(d.IO, d.Metadata), d, newStream);
        else return false;
        return true;
    }

    /// <summary>asf_read_picture.</summary>
    private static void ReadPicture(IOReader io, Func<MediaStream> newStream, int len)
    {
        if (len < 1 + 4 + 2 + 2) return;
        int type = io.ReadByte(), size = (int)io.ReadU32LE();
        len -= 5;
        len -= io.ReadStr16LE(len, 64, out string mime);
        var id = mime switch
        {
            "image/gif" => CodecId.Gif, "image/jpeg" or "image/jpg" or "JPG" => CodecId.Mjpeg, "image/jxl" => CodecId.Jpegxl, "image/png" or "PNG" => CodecId.Png,
            "image/tiff" => CodecId.Tiff, "image/bmp" => CodecId.Bmp, "image/webp" => CodecId.Webp, _ => CodecId.None,
        };
        if (id == CodecId.None)
        {
            Log.Error($"Unknown attached picture mimetype: {mime}.");
            return;
        }
        if (size >= len || size < 0) return;
        io.ReadStr16LE(len - size, int.MaxValue, out string descr);
        var pkt = new Packet();
        if (!io.ReadPacket(pkt, size)) return;
        var st = newStream();
        (st.Par.CodecType, st.Par.CodecId) = (MediaType.Video, id);
        st.Disposition |= Disposition.AttachedPic;
        pkt.StreamIndex = st.Index;
        pkt.Flags |= PacketFlags.Key;
        st.AttachedPic = pkt;
        if (descr.Length > 0) Meta.Set(st.Metadata, "title", descr);
        Meta.Set(st.Metadata, "comment", Id3.PictureType(type));
    }
}
