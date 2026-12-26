// Port of libavformat/swfdec.c (LGPL-2.1-or-later).
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Misc;

/// <summary>Sound, video and pictures of Flash animations.</summary>
internal sealed class SwfDemuxer : Demuxer
{
    private int _frameRate;
    private IOReader? _inflated;
    private readonly byte[] _palette = new byte[1024], _change = new byte[12];

    public override DemuxerFlags Flags => DemuxerFlags.NoHeader;

    /// <summary>The compressed part of a file as a stream; damage ends it.</summary>
    private sealed class Source(IOReader io) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(Span<byte> d)
        {
            var s = io.Peek(Math.Min(d.Length, 4096));
            s.CopyTo(d);
            io.Skip(s.Length);
            return s.Length;
        }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class Inflater(Stream source) : Stream
    {
        private readonly ZLibStream _z = new(source, CompressionMode.Decompress);
        private int _next = -2; // the first byte of the next block, -1 at the end

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        private int Next()
        {
            try { return _z.ReadByte(); }
            catch (InvalidDataException) { return -1; }
        }

        /// <summary>zlib_refill: as there, the block that inflate returns together with the end of the stream is lost.</summary>
        public override int Read(Span<byte> d)
        {
            if (_next == -2) _next = Next();
            if (_next < 0 || d.IsEmpty) return 0;
            d[0] = (byte)_next;
            int n = 1;
            try { n += _z.Read(d[1..]); }
            catch (InvalidDataException) { }
            _next = Next();
            return _next < 0 ? 0 : n;
        }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            _z.Dispose();
            base.Dispose(disposing);
        }
    }

    public static int Probe(ReadOnlySpan<byte> d)
    {
        if (d.Length < 15 || d[1] != 'W' || d[2] != 'S' || d[0] is not ((byte)'C' or (byte)'F')) return 0;
        if (d[0] == 'C' && d[3] <= 20) return 26;
        var br = new BitReader(d[8..]);
        int len = (int)br.Read(5);
        if (len == 0) return 0;
        uint xmin = br.Read(len), xmax = br.Read(len), ymin = br.Read(len), ymax = br.Read(len);
        if (xmin != 0 || ymin != 0 || xmax == 0 || ymax == 0) return 0;
        return d[3] >= 20 || (int)xmax < 16 || (int)ymax < 16 ? 25 : 51;
    }

    public override void ReadHeader()
    {
        uint tag = IO.ReadU32BE() & 0xffffff00;
        IO.ReadU32LE();
        if (tag == 0x43575300) _inflated = new(new Inflater(new Source(IO)), 4096);
        else if (tag != 0x46575300) throw SharpFFException.InvalidData("not a SWF file");
        var pb = _inflated ?? IO;
        int nbits = pb.ReadByte() >> 3;
        pb.Skip((4 * nbits - 3 + 7) / 8);
        _frameRate = pb.ReadU16LE();
        pb.ReadU16LE();
    }

    private MediaStream? Find(MediaType type, int id)
    {
        foreach (var s in Streams) if (s.Par.CodecType == type && s.Id == id) return s;
        return null;
    }

    private MediaStream AddAudio(int id, int info)
    {
        var st = NewStream();
        st.Id = id;
        var par = st.Par;
        par.CodecType = MediaType.Audio;
        par.ChannelLayout = ChannelLayout.Default(1 + (info & 1));
        par.CodecId = (info >> 4 & 15) switch
        {
            0 or 3 => (info >> 1 & 1) == 0 ? CodecId.Pcm_u8 : CodecId.Pcm_s16le, 1 => CodecId.Adpcm_swf, 2 => CodecId.Mp3, 6 => CodecId.Nellymoser, _ => CodecId.None,
        };
        st.NeedParsing = ParseMode.Full;
        par.SampleRate = 44100 >> (3 - (info >> 2 & 3));
        st.SetTimeBase(1, par.SampleRate);
        return st;
    }

    private MediaStream AddPictures(int id, CodecId codec)
    {
        var st = NewStream();
        (st.Id, st.Par.CodecType, st.Par.CodecId) = (id, MediaType.Video, codec);
        st.SetTimeBase(256, _frameRate);
        return st;
    }

    private bool Get(IOReader pb, Packet pkt, int len, long pos, MediaStream st)
    {
        if (len < 0) throw SharpFFException.InvalidData("negative size");
        if (!pb.ReadPacket(pkt, len)) return false;
        (pkt.Position, pkt.StreamIndex) = (pos, st.Index);
        return true;
    }

    public override bool ReadPacket(Packet pkt)
    {
        var pb = _inflated ?? IO;
        while (!pb.Eof)
        {
            long pos = pb.Position;
            int tag = pb.ReadU16LE(), len = tag & 0x3f;
            tag >>= 6;
            if (len == 0x3f) len = (int)pb.ReadU32LE();
            if (len < 0) throw SharpFFException.InvalidData($"invalid tag length: {len}");
            switch (tag)
            {
                case SwfTags.VideoStream:
                {
                    int id = pb.ReadU16LE();
                    len -= 2;
                    if (Find(MediaType.Video, id) is not null) break;
                    pb.Skip(7);
                    var st = NewStream();
                    (st.Id, st.Par.CodecType, st.Par.CodecId) = (id, MediaType.Video, SwfTags.VideoCodec(pb.ReadByte()));
                    st.SetTimeBase(256, _frameRate, 16);
                    len -= 8;
                    break;
                }
                case SwfTags.StreamHead or SwfTags.StreamHead2:
                {
                    if (Find(MediaType.Audio, -1) is not null) break;
                    pb.ReadByte();
                    int v = pb.ReadByte();
                    pb.ReadU16LE();
                    AddAudio(-1, v);
                    len -= 4;
                    break;
                }
                case SwfTags.DefineSound:
                {
                    int id = pb.ReadU16LE();
                    if (Find(MediaType.Audio, id) is not null) break;
                    int v = pb.ReadByte();
                    var st = AddAudio(id, v);
                    st.Duration = pb.ReadU32LE();
                    if ((v >> 4 & 15) == 2)
                    {
                        st.State.SkipSamples = pb.ReadU16LE();
                        len -= 2;
                    }
                    return Get(pb, pkt, len - 7, pos, st);
                }
                case SwfTags.VideoFrame:
                {
                    int id = pb.ReadU16LE();
                    len -= 2;
                    if (Find(MediaType.Video, id) is not { } st) break;
                    int frame = pb.ReadU16LE();
                    len -= 2;
                    if (len <= 0) break;
                    bool key = false;
                    if (st.Par.CodecId == CodecId.Flashsv)
                    {
                        key = (pb.ReadByte() & 0xf0) == 0x10;
                        if (--len <= 0) break;
                    }
                    if (!Get(pb, pkt, len, pos, st)) return false;
                    pkt.Pts = frame;
                    if (key) pkt.Flags |= PacketFlags.Key;
                    return true;
                }
                case SwfTags.BitsLossless or SwfTags.BitsLossless2:
                    if (ReadBitmap(pb, pkt, ref len, tag == SwfTags.BitsLossless2, pos)) return true;
                    break;
                case SwfTags.StreamBlock:
                {
                    if (Find(MediaType.Audio, -1) is not { } st) break;
                    if (st.Par.CodecId == CodecId.Mp3)
                    {
                        pb.Skip(4);
                        len -= 4;
                    }
                    if (len <= 0) break;
                    return Get(pb, pkt, len, pos, st);
                }
                case SwfTags.Jpeg2:
                {
                    MediaStream? st = null;
                    foreach (var s in Streams) if (s.Par.CodecId == CodecId.Mjpeg && s.Id == -2) st = s;
                    st ??= AddPictures(-2, CodecId.Mjpeg);
                    pb.ReadU16LE();
                    len -= 2;
                    if (len < 4) break;
                    // old files start with the two markers in the wrong order
                    if (!pb.ReadPacket(pkt, len) || pkt.Size < 4) throw SharpFFException.InvalidData("truncated picture");
                    if (BinaryPrimitives.ReadUInt32BigEndian(pkt.Data) is 0xffd8ffd9 or 0xffd9ffd8) pkt.TrimStart(4);
                    pkt.Flags &= ~PacketFlags.Corrupt;
                    (pkt.Position, pkt.StreamIndex) = (pos, st.Index);
                    return true;
                }
            }
            pb.Skip(Math.Max(0, len));
        }
        return false;
    }

    /// <summary>A bitmap with zlib compression; false when the tag is skipped.</summary>
    private bool ReadBitmap(IOReader pb, Packet pkt, ref int len, bool alpha, long pos)
    {
        pb.ReadU16LE();
        int format = pb.ReadByte(), width = pb.ReadU16LE(), height = pb.ReadU16LE(), colors = 0, entry = alpha ? 4 : 3;
        len -= 7;
        if (format is < 3 or > 5) return false;
        long line = width * (long)(format == 3 ? 1 : format == 4 ? 2 : 4);
        if (format == 3)
        {
            colors = pb.ReadByte() + 1;
            len--;
        }
        line = line + 3 & ~3;
        if (width <= 0 || height <= 0 || (width + 128L) * (height + 128L) >= int.MaxValue / 8 || line * height >= int.MaxValue - colors * entry) return false;
        int size = (int)(line * height), total = colors * entry + size;
        if (len < 0 || len * 17373L < total) return false;
        var data = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            int n = 0;
            bool ok = false;
            var packed = pb.ReadBytes((int)Math.Min(len, pb.Remaining(len)));
            len = packed.Length;
            try
            {
                using var z = new ZLibStream(new MemoryStream(packed), CompressionMode.Decompress);
                n = z.ReadAtLeast(data.AsSpan(0, total), total, false);
                ok = n > 0 && z.ReadByte() < 0;
            }
            catch (InvalidDataException) { }
            if (!ok) return false;
            data.AsSpan(n, total - n).Clear();

            MediaStream? st = null;
            foreach (var s in Streams) if (s.Par.CodecId == CodecId.Rawvideo && s.Id == -3) st = s;
            st ??= AddPictures(-3, CodecId.Rawvideo);
            data.AsSpan(colors * entry, size).CopyTo(pkt.Alloc(size));
            if (st.Par.Width == 0 && st.Par.Height == 0) (st.Par.Width, st.Par.Height) = (width, height);
            else
            {
                BinaryPrimitives.WriteInt32LittleEndian(_change, 8); // AV_SIDE_DATA_PARAM_CHANGE_DIMENSIONS
                BinaryPrimitives.WriteInt32LittleEndian(_change.AsSpan(4), width);
                BinaryPrimitives.WriteInt32LittleEndian(_change.AsSpan(8), height);
                pkt.SetSideData(PacketSideDataType.ParamChange, (byte[])_change.Clone());
            }
            (pkt.Position, pkt.StreamIndex) = (pos, st.Index);
            var pix = format == 4 ? PixelFormat.Rgb555le : alpha ? PixelFormat.Argb : PixelFormat._0rgb;
            if (format == 3)
            {
                pix = PixelFormat.Pal8;
                _palette.AsSpan().Clear();
                for (int i = 0; i < colors; i++)
                {
                    var c = data.AsSpan(i * entry);
                    // as in C, every colour has the alpha value of the first
                    uint a = alpha ? data[3] : 0xffu;
                    BinaryPrimitives.WriteUInt32LittleEndian(_palette.AsSpan(4 * i), a << 24 | (uint)c[0] << 16 | (uint)c[1] << 8 | c[2]);
                }
                pkt.SetSideData(PacketSideDataType.Palette, (byte[])_palette.Clone());
            }
            if (st.Par.PixelFormat == PixelFormat.None) st.Par.PixelFormat = pix;
            else if (st.Par.PixelFormat != pix) Log.Error($"pixel format change unsupported");
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(data); }
    }

    public override void Dispose()
    {
        _inflated?.Dispose();
        base.Dispose();
    }
}
