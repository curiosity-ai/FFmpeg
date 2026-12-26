// Port of libavformat/{jpegmpfdec,jpegmpfenc}.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Images;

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
        if (IO.ReadExact(_initial.AsSpan(pos, size)) != size) throw SharpFFException.InvalidData("truncated JPEG header");
        _initialSize += size;
        return pos;
    }

    private void ParseIndex(ReadOnlySpan<byte> d, long tiffBase)
    {
        var error = SharpFFException.InvalidData("Missing or malformed MP Index IFD");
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
        if (count == 0 || count * 16 > bytes) throw SharpFFException.InvalidData($"Invalid number of images: {count}");
        _images = [];
        for (int i = 0; i < count; i++)
        {
            int p = entries + 16 * i;
            uint attr = U32(d, p), size = U32(d, p + 4), offset = U32(d, p + 8);
            if ((attr & 0x07000000) != 0)
            {
                string text = $"Image {i}: unsupported format 0x{attr & 0x07000000:x}";
                if (offset == 0 || Explode) throw SharpFFException.InvalidData(text);
                Log.Warn(text);
                continue;
            }
            if (offset == 0) _first = _first < 0 ? _images.Count : throw SharpFFException.InvalidData("Duplicate First Individual Image");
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
        if (_initial is not [0xFF, Soi, ..]) throw SharpFFException.InvalidData("not a JPEG image");
        while (true)
        {
            int marker = _initial[Grow(1)];
            if (marker != 0xFF) throw SharpFFException.InvalidData($"Malformed JPEG marker at 0x{_initialSize - 1:x}");
            while (marker == 0xFF) marker = _initial[Grow(1)];
            if (IsEntropyCoded(marker)) break;
            int len = BinaryPrimitives.ReadUInt16BigEndian(_initial.AsSpan(Grow(2))) - 2;
            if (len < 0) throw SharpFFException.InvalidData("Invalid marker segment");
            int pos = Grow(len);
            if (marker != App2) continue;
            var s = _initial.AsSpan(pos, len);
            if (s.StartsWith(GainMap)) _gainMap = true;
            else if (s.StartsWith("MPF\0"u8))
            {
                if (_images is null) ParseIndex(s[4..], _start + pos + 4);
                else if (Explode) throw SharpFFException.InvalidData("Duplicate MP Index IFD");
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
        if (_first < 0) throw SharpFFException.InvalidData("No MP Entry for the first image");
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
            if (kind == 0x050000 && img == first) throw SharpFFException.InvalidData("The first image cannot be a gain map");
            if (kind == 0x050000) StreamGroups.Add(new(StreamGroupType.GainMap, 0) { StreamIndexes = { first.Stream, img.Stream }, EnhancementIndex = 1 });
            if (kind is 0 or > 0x050000 && !img.Child) Log.Warn($"Image {img.Index}: unhandled MP type 0x{img.Type:x6}, treating as an unrelated image");
        }

        _images.Sort(static (a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.Index.CompareTo(b.Index));
        for (int i = 0; i < _images.Count - 1; i++)
        {
            var (img, next) = (_images[i], _images[i + 1]);
            if (next.Start >= img.Start + img.Size) continue;
            string text = $"Image {img.Index} overlaps image {next.Index}";
            if (Explode) throw SharpFFException.InvalidData(text);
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
        if (img.Size > int.MaxValue - 64) throw SharpFFException.InvalidData("image too large");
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

/// <summary>One picture per stream. Stream groups say what the pictures after the first one are.</summary>
internal sealed class JpegMpfMuxer : Muxer
{
    private const int Xmp = 0, IndexSegment = 1, Iso21496 = 2;
    private static ReadOnlySpan<byte> XmpIdent => "http://ns.adobe.com/xap/1.0/\0"u8;

    /// <summary>MPFImage.</summary>
    private sealed class Image(int index)
    {
        public readonly int Index = index;
        public byte[] Data = [];
        public bool GainMap, HasXmp, HasHdrgm;
        /// <summary>In the data: the gain map segment, and where new segments go.</summary>
        public int App2, Splice;
        /// <summary>In the file.</summary>
        public long Start, End;
        public readonly int[] SegmentSize = new int[3];
        public Image? Base;
        public readonly List<Image> Dependents = [];
    }

    private Image[] _images = [];
    private byte[] _container = [];

    public override bool NoDimensions => true;

    public override void WriteHeader()
    {
        if (Streams.Count < 2) Log.Warn("Specified only a single stream (no-op)");
        _images = [.. Streams.Select(static (_, i) => new Image(i))];
        foreach (var g in StreamGroups)
        {
            if (g.Type != StreamGroupType.GainMap) throw SharpFFException.InvalidArgument($"Stream group {g.Id}: unknown type");
            if (g.StreamIndexes.Count != 2 || g.Children.Count != 0 || (uint)g.EnhancementIndex >= 2) throw SharpFFException.InvalidArgument("a gain map group needs two streams");
            Image b = _images[g.StreamIndexes[1 - g.EnhancementIndex]], gain = _images[g.StreamIndexes[g.EnhancementIndex]];
            if (b.Index != 0) throw SharpFFException.InvalidArgument($"the gain map base layer must be the primary image (stream 0), got stream {b.Index}");
            if (gain.Index == 0 || gain.GainMap) throw SharpFFException.InvalidArgument($"stream {gain.Index} already used for a different stream group.");
            if (b.Dependents.Count != 0) throw SharpFFException.InvalidArgument($"stream {b.Dependents[0].Index} already specified as a gain map for stream {b.Index}.");
            (gain.GainMap, gain.Base) = (true, b);
            b.Dependents.Add(gain);
        }
        foreach (var img in _images) if (img.Index != 0 && !img.GainMap) throw SharpFFException.InvalidArgument($"Missing stream group for stream {img.Index}.");
    }

    public override void WritePacket(Packet pkt)
    {
        var img = _images[pkt.StreamIndex];
        string name = $"Stream {img.Index}: ";
        if (img.Data.Length != 0) throw SharpFFException.InvalidArgument(name + "expected a single JPEG image");
        var d = pkt.Data;
        if (d is not [0xFF, 0xD8, ..]) throw SharpFFException.InvalidData(name + "not a JPEG image (no SOI)");
        (img.HasXmp, img.HasHdrgm, img.App2, img.Splice) = (false, false, 0, 0);
        for (int p = 2; d.Length - p >= 4;)
        {
            int pos = p;
            if (d[p++] != 0xFF) throw SharpFFException.InvalidData($"{name}malformed JPEG marker at 0x{pos:x}");
            int marker = d[p++];
            while (marker == 0xFF) marker = p < d.Length ? d[p++] : 0;
            if (marker is 0xDA or 1 or >= 0xD0 and <= 0xD9)
            {
                if (img.Splice == 0) img.Splice = pos;
                break;
            }
            int len = d.Length - p < 2 ? -1 : BinaryPrimitives.ReadUInt16BigEndian(d[p..]) - 2;
            p += 2;
            if (len < 0 || len > d.Length - p) throw SharpFFException.InvalidData($"{name}truncated marker segment at 0x{pos:x}");
            var s = d.Slice(p, len);
            if (marker == 0xE1 && s.StartsWith(XmpIdent))
                (img.HasXmp, img.HasHdrgm) = (true, s.IndexOf(System.Text.Encoding.ASCII.GetBytes(GainMapParams.XmpNamespace)) >= 0);
            if (marker == 0xE2 && img.GainMap && s.StartsWith(GainMapParams.Identifier))
            {
                if (img.App2 != 0) throw SharpFFException.InvalidData(name + "multiple ISO 21496-1 APP2 segments");
                if (len < GainMapParams.Identifier.Length + 4) throw SharpFFException.InvalidData(name + "ISO 21496-1 payload too short");
                img.App2 = p;
            }
            if (marker is not (0xE0 or 0xE1) && img.Splice == 0) img.Splice = pos;
            p += len;
        }
        if (img.Index == 0 && img.Splice == 0) throw SharpFFException.InvalidData(name + "truncated JPEG data");
        if (img.GainMap && img.App2 == 0) throw SharpFFException.InvalidData(name + "was declared as a gain map but is missing ISO 21496-1 metadata");
        img.Data = d.ToArray();
    }

    /// <summary>mpf_build_gcontainer_xmp.</summary>
    private void BuildContainer()
    {
        var first = _images[0];
        if (first.Dependents.Find(static x => x.GainMap) is not { HasHdrgm: true } gain) return;
        if (first.HasXmp)
        {
            Log.Warn("The primary image already carries an XMP packet; omitting the GContainer directory, as a JPEG file may only contain one.");
            return;
        }
        _container = System.Text.Encoding.ASCII.GetBytes(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"""
            <x:xmpmeta xmlns:x="adobe:ns:meta/" x:xmptk="Adobe XMP Core 5.1.2">
              <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
                <rdf:Description
                 xmlns:Container="http://ns.google.com/photos/1.0/container/"
                 xmlns:Item="http://ns.google.com/photos/1.0/container/item/"
                 xmlns:hdrgm="{GainMapParams.XmpNamespace}"
                 hdrgm:Version="1.0">
                  <Container:Directory>
                    <rdf:Seq>
                      <rdf:li rdf:parseType="Resource">
                        <Container:Item
                         Item:Semantic="Primary"
                         Item:Mime="image/jpeg"/>
                      </rdf:li>
                      <rdf:li rdf:parseType="Resource">
                        <Container:Item
                         Item:Semantic="GainMap"
                         Item:Mime="image/jpeg"
                         Item:Length="{gain.Data.Length}"/>
                      </rdf:li>
                    </rdf:Seq>
                  </Container:Directory>
                </rdf:Description>
              </rdf:RDF>
            </x:xmpmeta>
            """).Replace("\r", "", StringComparison.Ordinal));
    }

    private static void Close(IOWriter pb, long start, Image img, int segment) => img.SegmentSize[segment] = (int)(pb.Position - start);

    private void WriteIndex(IOWriter pb, long origin, Image img)
    {
        pb.WriteU16BE(0xFFE2);
        long start = pb.Position;
        pb.WriteU16BE((ushort)img.SegmentSize[IndexSegment]);
        pb.WriteTag("MPF\0");
        long tiff = pb.Position;
        pb.WriteTag("MM\0*");
        pb.WriteU32BE(8);
        pb.WriteU16BE(3);
        pb.WriteU16BE(0xB000); // MPFVersion
        pb.WriteU16BE(7);
        pb.WriteU32BE(4);
        pb.WriteTag("0100");
        pb.WriteU16BE(0xB001); // NumberOfImages
        pb.WriteU16BE(4);
        pb.WriteU32BE(1);
        pb.WriteU32BE((uint)_images.Length);
        pb.WriteU16BE(0xB002); // MPEntry
        pb.WriteU16BE(7);
        pb.WriteU32BE((uint)_images.Length * 16);
        pb.WriteU32BE((uint)(pb.Position - tiff + 8));
        pb.WriteU32BE(0);
        foreach (var e in _images)
        {
            pb.WriteU32BE((e.GainMap ? 0x050000u : 0x030000) | (e.Dependents.Count != 0 ? 0x80000000 : 0) | (e.Base is not null ? 0x40000000u : 0));
            pb.WriteU32BE((uint)(e.End - e.Start));
            pb.WriteU32BE(e.Index != 0 ? (uint)(e.Start - (tiff - origin)) : 0);
            for (int j = 0; j < 2; j++) pb.WriteU16BE((ushort)(j < e.Dependents.Count ? e.Dependents[j].Index + 1 : 0));
        }
        Close(pb, start, img, IndexSegment);
    }

    private void WriteFile(IOWriter pb)
    {
        long origin = pb.Position;
        foreach (var img in _images)
        {
            img.Start = pb.Position - origin;
            pb.Write(img.Data.AsSpan(0, img.Splice));
            if (img.Index == 0)
            {
                if (_container.Length != 0)
                {
                    pb.WriteU16BE(0xFFE1);
                    long start = pb.Position;
                    pb.WriteU16BE((ushort)img.SegmentSize[Xmp]);
                    pb.Write(XmpIdent);
                    pb.Write(_container);
                    Close(pb, start, img, Xmp);
                }
                if (_images.Length > 1) WriteIndex(pb, origin, img);
            }
            foreach (var gain in img.Dependents)
            {
                pb.WriteU16BE(0xFFE2);
                long start = pb.Position;
                pb.WriteU16BE((ushort)gain.SegmentSize[Iso21496]);
                // the primary image has the version only
                pb.Write(gain.Data.AsSpan(gain.App2, GainMapParams.Identifier.Length + 4));
                Close(pb, start, gain, Iso21496);
            }
            pb.Write(img.Data.AsSpan(img.Splice));
            img.End = pb.Position - origin;
        }
    }

    public override void WriteTrailer()
    {
        foreach (var img in _images) if (img.Data.Length == 0) throw SharpFFException.InvalidArgument($"No image was supplied on stream {img.Index}");
        BuildContainer();
        // once to nowhere, for the offsets and sizes
        using (var dry = new IOWriter(Stream.Null)) WriteFile(dry);
        foreach (var img in _images) if (img.SegmentSize.Max() > ushort.MaxValue) throw SharpFFException.InvalidArgument($"Stream {img.Index}: APP2 segment too large");
        WriteFile(IO);
    }
}
