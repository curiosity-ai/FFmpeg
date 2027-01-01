// Port of libavformat/webp_anim_dec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Images;

internal sealed class WebpAnimDemuxer : Demuxer
{
    private const uint Riff = 0x46464952, Webp = 0x50424557, Vp8X = 0x58385056, Iccp = 0x50434349, Anim = 0x4D494E41, Anmf = 0x464D4E41, Exif = 0x46495845, Xmp = 0x20504D58;

    private int _minDelay, _maxDelay, _defaultDelay, _loops, _loop;
    private bool _ignoreLoop;
    private long _first, _exif, _xmp;

    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;

    public static int Probe(ReadOnlySpan<byte> d) =>
        d.Length > 20 && BinaryPrimitives.ReadUInt32LittleEndian(d) == Riff && BinaryPrimitives.ReadUInt32LittleEndian(d[8..]) == Webp
        && BinaryPrimitives.ReadUInt32LittleEndian(d[12..]) == Vp8X && BinaryPrimitives.ReadUInt32LittleEndian(d[16..]) == 10 && (d[20] & 2) != 0 ? 100 : 0;

    /// <summary>Reads a chunk header; false at the end of the file.</summary>
    private bool ReadChunk(out uint type, out uint size)
    {
        type = IO.ReadU32LE();
        size = IO.ReadU32LE();
        if (size == uint.MaxValue) throw SharpFFException.InvalidData("webp: invalid chunk size");
        size += size & 1;
        return !IO.Eof;
    }

    private byte[] ReadAll(uint size)
    {
        if (size > int.MaxValue - 64) throw SharpFFException.InvalidData("webp: chunk too large");
        var b = IO.ReadBytes((int)size);
        return b.Length == size ? b : throw SharpFFException.InvalidData("webp: truncated chunk");
    }

    public override void ReadHeader()
    {
        (_minDelay, _maxDelay, _defaultDelay) = (Options.GetInt("min_delay", 10, 0, 60000), Options.GetInt("max_webp_delay", 0xffffff, 0, 0xffffff), Options.GetInt("default_delay", 100, 0, 60000));
        _ignoreLoop = Options.GetBool("ignore_loop", 1) != 0;
        if (IO.ReadU32LE() != Riff) throw SharpFFException.InvalidData("missing RIFF tag");
        IO.Skip(4);
        if (IO.ReadU32LE() != Webp || IO.ReadU32LE() != Vp8X || IO.ReadU32LE() != 10 || (IO.ReadByte() & 2) == 0) throw SharpFFException.InvalidData("not an animated WebP file");
        IO.Skip(3);
        var st = NewStream();
        st.SetTimeBase(1, 1000);
        (st.Par.CodecType, st.Par.CodecId, st.Par.PixelFormat) = (MediaType.Video, CodecId.Webp_anim, PixelFormat.Argb);
        (st.Par.Width, st.Par.Height) = ((int)IO.ReadU24LE() + 1, (int)IO.ReadU24LE() + 1);
        st.StartTime = 0;
        bool icc = false, anim = false;
        while (true)
        {
            long pos = IO.Position;
            if (!ReadChunk(out uint type, out uint size)) throw SharpFFException.InvalidData("webp: no frames");
            switch (type)
            {
                case Iccp when !icc:
                    st.Par.SideData.Add(new(PacketSideDataType.IccProfile, ReadAll(size)));
                    icc = true;
                    break;
                case Anim when !anim:
                    if (size != 6) throw SharpFFException.InvalidData("webp: invalid ANIM chunk");
                    uint color = IO.ReadU32BE();
                    _loops = IO.ReadU16LE();
                    if (Options.GetBool("usebgcolor", 0) != 0) BinaryPrimitives.WriteUInt32BigEndian(st.Par.ExtraData = new byte[4], color);
                    anim = true;
                    break;
                case Anmf:
                    if (!anim || !IO.CanSeek) _loops = 1;
                    _first = pos;
                    IO.Seek(pos);
                    return;
                default: IO.Skip(size); break;
            }
        }
    }

    public override bool ReadPacket(Packet pkt)
    {
        while (true)
        {
            long pos = IO.Position;
            if (!ReadChunk(out uint type, out uint size))
            {
                if (_ignoreLoop || _loops != 0 && ++_loop >= _loops) return false;
                IO.Seek(_first);
                continue;
            }
            switch (type)
            {
                case Anmf:
                    if (size < 16) throw SharpFFException.InvalidData("webp: ANMF chunk too small");
                    if (!IO.ReadPacket(pkt, (int)Math.Min(size, int.MaxValue - 64))) return false;
                    pkt.StreamIndex = 0;
                    pkt.Position = pos;
                    if (pos == _first) pkt.Flags |= PacketFlags.Key;
                    int duration = pkt.Size < 15 ? 0 : pkt.Data[12] | pkt.Data[13] << 8 | pkt.Data[14] << 16;
                    if (duration <= _minDelay) duration = _defaultDelay;
                    pkt.Duration = Math.Min(duration, _maxDelay);
                    return true;
                case Exif when _exif == 0:
                    Streams[0].Par.SideData.Add(new(PacketSideDataType.Exif, ReadAll(size)));
                    _exif = pos;
                    break;
                case Xmp when _xmp == 0:
                    var x = ReadAll(size);
                    int end = Array.IndexOf(x, (byte)0);
                    Meta.Set(Metadata, "xmp", Encoding.UTF8.GetString(x, 0, end < 0 ? x.Length : end));
                    _xmp = pos;
                    break;
                default: IO.Skip(size); break;
            }
        }
    }
}
