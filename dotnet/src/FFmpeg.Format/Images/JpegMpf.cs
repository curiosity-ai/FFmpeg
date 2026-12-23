// Port of libavformat/{jpegmpfdec,jpegmpfenc}.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using FFmpeg.Codec;
using FFmpeg.Util;

namespace FFmpeg.Format.Images;

/// <summary>JPEG Multi-Picture Format: several images in one file, listed by an index in the first one. One stream per image.</summary>
internal sealed class JpegMpfDemuxer : Demuxer
{
    private const int Soi = 0xD8, Sos = 0xDA, App2 = 0xE2, Tem = 1;
    private static ReadOnlySpan<byte> GainMap => "urn:iso:std:iso:ts:21496:-1\0"u8;

    private sealed class Image
    {
        public int Stream, Index;
        public long Start, Size;
        public uint Type;
        public bool Child;
    }

    private List<Image>? _images;
    private byte[]? _initial = new byte[4096];
    private int _initialSize, _current, _first = -1;
    private long _pts, _start;
    private bool _gainMap, _passthrough, _loop;

    private static bool IsEntropyCoded(int marker) => marker is Sos or Tem or >= 0xD0 and <= 0xD9;

    public static int Probe(ReadOnlySpan<byte> d, string url)
    {
        if (d is not [0xFF, Soi, ..]) return 0;
        int p = 2;
        while (d.Length - p >= 4)
        {
            if (d[p++] != 0xFF) return 0;
            int marker = d[p++];
            while (marker == 0xFF && p < d.Length) marker = d[p++];
            if (IsEntropyCoded(marker)) return 0;
            if (marker == 0xFF || d.Length - p < 2) break;
            int len = BinaryPrimitives.ReadUInt16BigEndian(d[p..]) - 2;
            p += 2;
            if (len < 0) return 0;
            if (len > d.Length - p) break;
            var s = d.Slice(p, len);
            if (marker == App2 && (s.StartsWith("MPF\0"u8) || s.StartsWith(GainMap) && len == GainMap.Length + 4)) return 60;
            p += len;
        }
        return url.EndsWith(".mpo", StringComparison.OrdinalIgnoreCase) ? 55 : DemuxerInfo.Undecided;
    }

    /// <summary>grow_header: returns the position of the new bytes.</summary>
    private int Grow(int size)
    {
        int pos = _initialSize;
        if (_initial!.Length < pos + size) Array.Resize(ref _initial, Math.Max(pos + size, _initial.Length * 2));
        if (IO.ReadExact(_initial.AsSpan(pos, size)) != size) throw FFmpegException.InvalidData("truncated JPEG header");
        _initialSize += size;
        return pos;
    }

    private void ParseIndex(ReadOnlySpan<byte> d, long tiffBase)
    {
        var error = FFmpegException.InvalidData("Missing or malformed MP Index IFD");
        if (d.Length < 8) throw error;
        bool le = d.StartsWith("II*\0"u8);
        if (!le && !d.StartsWith("MM\0*"u8)) throw error;
        uint ifd = U32(d, 4);
        if (ifd > d.Length - 2) throw error;
        int tags = U16(d, (int)ifd), entries = -1;
        long count = -1, bytes = 0;
        for (int i = 0; i < tags; i++)
        {
            int p = (int)ifd + 2 + 12 * i;
            if (p + 12 > d.Length) throw error;
            int tag = U16(d, p), type = U16(d, p + 2);
            uint n = U32(d, p + 4);
            if (tag == 0xB001) count = type == 4 && n == 1 ? U32(d, p + 8) : throw error;
            else if (tag == 0xB002)
            {
                long at = n <= 4 ? p + 8 : U32(d, p + 8);
                if (type != 7 || at + n > d.Length) throw error;
                (entries, bytes) = ((int)at, n);
            }
        }
        if (count < 0 || entries < 0) throw error;
        if (count == 0 || count * 16 > bytes) throw FFmpegException.InvalidData($"Invalid number of images: {count}");
        _images = [];
        for (int i = 0; i < count; i++)
        {
            int p = entries + 16 * i;
            uint attr = U32(d, p), size = U32(d, p + 4), offset = U32(d, p + 8);
            if ((attr & 0x07000000) != 0)
            {
                string text = $"Image {i}: unsupported format 0x{attr & 0x07000000:x}";
                if (offset == 0 || Explode) throw FFmpegException.InvalidData(text);
                Log.Warn(text);
                continue;
            }
            if (offset == 0) _first = _first < 0 ? _images.Count : throw FFmpegException.InvalidData("Duplicate First Individual Image");
            _images.Add(new() { Index = i, Start = offset != 0 ? tiffBase + offset : _start, Size = size, Type = attr & 0xFFFFFF, Child = (attr & 0x40000000) != 0 });
        }

        int U16(ReadOnlySpan<byte> s, int p) => le ? BinaryPrimitives.ReadUInt16LittleEndian(s[p..]) : BinaryPrimitives.ReadUInt16BigEndian(s[p..]);
        uint U32(ReadOnlySpan<byte> s, int p) => le ? BinaryPrimitives.ReadUInt32LittleEndian(s[p..]) : BinaryPrimitives.ReadUInt32BigEndian(s[p..]);
    }

    public override void ReadHeader()
    {
        _loop = Options.Bool("loop");
        var rate = Options.TryGetValue("framerate", out var r) ? ParseUtils.VideoRate(r) : new Rational(25, 1);
        _start = IO.Position;
        Grow(2);
        if (_initial is not [0xFF, Soi, ..]) throw FFmpegException.InvalidData("not a JPEG image");
        while (true)
        {
            int marker = _initial[Grow(1)];
            if (marker != 0xFF) throw FFmpegException.InvalidData($"Malformed JPEG marker at 0x{_initialSize - 1:x}");
            while (marker == 0xFF) marker = _initial[Grow(1)];
            if (IsEntropyCoded(marker)) break;
            int len = BinaryPrimitives.ReadUInt16BigEndian(_initial.AsSpan(Grow(2))) - 2;
            if (len < 0) throw FFmpegException.InvalidData("Invalid marker segment");
            int pos = Grow(len);
            if (marker != App2) continue;
            var s = _initial.AsSpan(pos, len);
            if (s.StartsWith(GainMap)) _gainMap = true;
            else if (s.StartsWith("MPF\0"u8))
            {
                if (_images is null) ParseIndex(s[4..], _start + pos + 4);
                else if (Explode) throw FFmpegException.InvalidData("Duplicate MP Index IFD");
                else Log.Warn("Duplicate MP Index IFD");
            }
        }
        if (_images is null)
        {
            long size = IO.Length;
            _passthrough = size <= _start;
            _first = 0;
            _images = [new() { Type = 0x030000, Start = _start, Size = _passthrough ? _initialSize : size - _start }];
        }
        if (_first < 0) throw FFmpegException.InvalidData("No MP Entry for the first image");
        var first = _images[_first];
        // libultrahdr writes no type for gain maps
        if (FormatUtil.Strictness(Options) < 1 && _gainMap && _images.Count == 2 && _images[1 - _first] is { Type: 0 } other) other.Type = 0x050000;

        foreach (var img in _images) img.Stream = NewStream().Index;
        foreach (var img in _images)
        {
            var st = Streams[img.Stream];
            st.Id = img.Index;
            (st.Par.CodecType, st.Par.CodecId) = (MediaType.Video, CodecId.Mjpeg);
            if (img == first) st.Disposition |= Disposition.Default;
            uint kind = img.Type & 0xFF0000;
            if (img.Child || kind is 0x010000 or 0x040000 or 0x050000) st.Disposition |= Disposition.Dependent;
            st.SetTimeBase(rate.Den, rate.Num);
            st.AvgFrameRate = st.RealFrameRate = rate;
            if (_passthrough) st.NeedParsing = ParseMode.Full;
            if (kind == 0x050000 && img == first) throw FFmpegException.InvalidData("The first image cannot be a gain map");
            if (kind == 0x050000) StreamGroups.Add(new(StreamGroupType.GainMap, 0) { StreamIndexes = { first.Stream, img.Stream }, EnhancementIndex = 1 });
            if (kind is 0 or > 0x050000 && !img.Child) Log.Warn($"Image {img.Index}: unhandled MP type 0x{img.Type:x6}, treating as an unrelated image");
        }

        _images.Sort(static (a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.Index.CompareTo(b.Index));
        for (int i = 0; i < _images.Count - 1; i++)
        {
            var (img, next) = (_images[i], _images[i + 1]);
            if (next.Start >= img.Start + img.Size) continue;
            string text = $"Image {img.Index} overlaps image {next.Index}";
            if (Explode) throw FFmpegException.InvalidData(text);
            Log.Warn(text + ", truncating");
            img.Size = next.Start - img.Start;
        }
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (_current >= _images!.Count && _loop && !_passthrough)
        {
            _current = 0;
            _pts++;
        }
        if (_current >= _images.Count)
        {
            if (!_passthrough || !IO.ReadPacket(pkt, 4096)) return false;
            pkt.Flags &= ~PacketFlags.Corrupt;
            pkt.StreamIndex = 0;
            return true;
        }
        var img = _images[_current++];
        if (img.Size > int.MaxValue - 64) throw FFmpegException.InvalidData("image too large");
        if (_initial is { } head)
        {
            _initial = null;
            int have = (int)Math.Min(_initialSize, img.Size);
            if (!IO.CanSeek)
                while (have < img.Size) // the size is not to be trusted
                {
                    if (have == head.Length) Array.Resize(ref head, 2 * have);
                    int r = IO.ReadExact(head.AsSpan(have, (int)Math.Min(img.Size, head.Length) - have));
                    have += r;
                    if (r == 0) break;
                }
            int size = IO.CanSeek ? have + (int)Math.Min(img.Size - have, IO.Remaining(img.Size - have)) : have;
            var d = pkt.Alloc(size);
            head.AsSpan(0, have).CopyTo(d);
            int n = IO.ReadExact(d[have..]);
            pkt.Position = _start;
            pkt.Shrink(have + n);
            if (have + n < img.Size) pkt.Flags |= PacketFlags.Corrupt;
        }
        else
        {
            IO.Seek(img.Start);
            if (img.Size > 0 && !IO.ReadPacket(pkt, (int)img.Size)) return false;
        }
        (pkt.StreamIndex, pkt.Pts, pkt.Dts, pkt.Duration) = (img.Stream, _pts, _pts, 1);
        pkt.Flags |= PacketFlags.Key;
        return true;
    }

    public override bool Seek(int streamIndex, long ts, SeekFlags flags)
    {
        if (_passthrough || ts < 0 || !_loop && ts > 0) return false;
        if (_initial is null) IO.Seek(_images![0].Start);
        (_current, _pts) = (0, ts);
        return true;
    }
}

/// <summary>
/// The muxer. Images other than the first one need a stream group that says what they are (-stream_group), which the port does not
/// have, so this is the case of one image only, which is copied.
/// </summary>
internal sealed class JpegMpfMuxer : Muxer
{
    private bool _written;

    public override bool NoDimensions => true;

    public override void WriteHeader()
    {
        if (Streams.Count > 1) throw FFmpegException.InvalidArgument("Missing stream group for stream 1.");
        if (Streams.Count == 0 || Streams[0].Par.CodecId != CodecId.Mjpeg) throw FFmpegException.InvalidArgument("jpeg_mpf supports only mjpeg streams");
        Log.Warn("Specified only a single stream (no-op)");
    }

    public override void WritePacket(Packet pkt)
    {
        if (_written) throw FFmpegException.InvalidArgument("Stream 0: expected a single JPEG image");
        var d = pkt.Data;
        if (d is not [0xFF, 0xD8, ..]) throw FFmpegException.InvalidData("Stream 0: not a JPEG image (no SOI)");
        bool image = false;
        for (int p = 2; d.Length - p >= 4;)
        {
            int pos = p;
            if (d[p++] != 0xFF) throw FFmpegException.InvalidData($"Stream 0: malformed JPEG marker at 0x{pos:x}");
            int marker = d[p++];
            while (marker == 0xFF) marker = p < d.Length ? d[p++] : 0;
            image |= marker is not (0xE0 or 0xE1);
            if (marker is 0xDA or 1 or >= 0xD0 and <= 0xD9) break;
            int len = d.Length - p < 2 ? -1 : BinaryPrimitives.ReadUInt16BigEndian(d[p..]) - 2;
            p += 2;
            if (len < 0 || len > d.Length - p) throw FFmpegException.InvalidData($"Stream 0: truncated marker segment at 0x{pos:x}");
            p += len;
        }
        if (!image) throw FFmpegException.InvalidData("Stream 0: truncated JPEG data");
        IO.Write(d);
        _written = true;
    }

    public override void WriteTrailer()
    {
        if (!_written) throw FFmpegException.InvalidArgument("No image was supplied on stream 0");
    }
}
