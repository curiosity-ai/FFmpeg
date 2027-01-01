// Port of libavformat/asfdec_f.c (LGPL-2.1-or-later): the header. Packets and seeking are in AsfDemuxer.Packets.cs.
using SharpFF.Codec;
using SharpFF.Format.Mux;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Asf;

public sealed partial class AsfDemuxer : Demuxer
{
    private const int MaxStreamId = 128;

    private sealed class AsfStream
    {
        public byte Seq;
        public readonly Packet Pkt = new();
        public int FragOffset, PacketObjSize;
        public bool SkipToKey, PktClean;
        public int DsSpan, DsPacketSize, DsChunkSize;
        public int LanguageIndex = 128;
        public byte[]? Palette;
        public bool PaletteChanged;
        public int PayloadExtCount;
        public readonly (byte Type, int Size)[] Payload = new (byte, int)[8];
        public Dictionary<string, string>? Metadata;
    }

    private readonly int[] _asfIdToAvId = new int[MaxStreamId];
    private readonly AsfStream?[] _streams = new AsfStream?[MaxStreamId];
    private readonly uint[] _streamBitrates = new uint[MaxStreamId];
    private readonly Rational[] _dar = new Rational[MaxStreamId];
    private readonly string[] _languages = new string[MaxStreamId];
    private long _fileSize, _playTime;
    private uint _preroll, _hdrFlags, _minPacketSize;
    private int _packetSize, _dataStreams;
    private long _dataObjectOffset, _dataObjectSize, _playEnd, _dataOffset;
    private bool _exportXmp, _noResyncSearch;

    public override DemuxerFlags Flags => DemuxerFlags.NoBinSearch | DemuxerFlags.NoGenSearch;

    public static int Probe(ReadOnlySpan<byte> d) => d.Length >= 16 && new Guid(d[..16]) == AsfGuids.Header ? 100 : 0;

    private AsfStream Track(int id) => _streams[id] ??= new();

    private ulong GetValue(int type) => type switch { 2 or 5 => IO.ReadU16LE(), 3 => IO.ReadU32LE(), 4 => IO.ReadU64LE(), _ => 0 };

    /// <summary>get_tag; type -1 is raw text.</summary>
    private void GetTag(Dictionary<string, string> metadata, string key, int type, int len)
    {
        long off = IO.Position;
        string value = "";
        if (_exportXmp || !key.StartsWith("xmp", StringComparison.Ordinal))
            switch (type)
            {
                case 0: IO.ReadStr16LE(len, 2 * len + 1, out value); break;
                case -1:
                    var raw = IO.ReadBytes(IO.Limit(len));
                    if (raw.Length == len) value = RiffReader.CString(raw);
                    break;
                case 1: AsfCommon.HandleByteArray(this, NewStream, key, len); break;
                case 2 or 3 or 4 or 5: value = GetValue(type).ToString(); break;
            }
        if (value.Length > 0) Meta.Set(metadata, key, value);
        IO.Seek(off + len);
    }

    private void ReadFileProperties()
    {
        IO.ReadGuid();
        _fileSize = (long)IO.ReadU64LE();
        long created = (long)IO.ReadU64LE();
        IO.ReadU64LE();
        _playTime = (long)IO.ReadU64LE();
        IO.ReadU64LE(); // send time
        _preroll = IO.ReadU32LE();
        IO.ReadU32LE();
        _hdrFlags = IO.ReadU32LE();
        _minPacketSize = IO.ReadU32LE();
        _packetSize = (int)IO.ReadU32LE();
        if (_minPacketSize >= 1u << 29) throw SharpFFException.InvalidData("invalid ASF packet size");
        IO.ReadU32LE();
        FormatUtil.SetTimestamp(Metadata, "creation_time", AsfCommon.FromFileTime(created));
    }

    private void ReadStreamProperties(long size)
    {
        long pos1 = IO.Position;
        var st = NewStream();
        var par = st.Par;
        st.SetTimeBase(1, 1000, 32);
        var g = IO.ReadGuid();
        bool testExtAudio = false, dvrMsAudio = false;
        MediaType type;
        if (g == AsfGuids.AudioStream) type = MediaType.Audio;
        else if (g == AsfGuids.VideoStream) type = MediaType.Video;
        else if (g == AsfGuids.JfifMedia) (type, par.CodecId) = (MediaType.Video, CodecId.Mjpeg);
        else if (g == AsfGuids.CommandStream) type = MediaType.Data;
        else if (g == AsfGuids.ExtStreamEmbedStreamHeader) (type, testExtAudio) = (MediaType.Unknown, true);
        else throw new SharpFFException(ErrorCode.Failed, "unknown ASF stream type");
        IO.ReadGuid();
        IO.Skip(8); // total size
        int typeSpecificSize = (int)IO.ReadU32LE();
        IO.ReadU32LE();
        st.Id = IO.ReadU16LE() & 0x7f; // stream id
        _asfIdToAvId[st.Id] = st.Index;
        var a = Track(st.Id);
        IO.ReadU32LE();
        if (testExtAudio && IO.ReadGuid() == AsfGuids.ExtStreamAudioStream)
        {
            type = MediaType.Audio;
            dvrMsAudio = true;
            IO.ReadGuid();
            IO.ReadU32LE();
            IO.ReadU32LE();
            IO.ReadU32LE();
            IO.ReadGuid();
            IO.ReadU32LE();
        }
        par.CodecType = type;
        if (type == MediaType.Audio)
        {
            RiffReader.ReadWavHeader(IO, par, typeSpecificSize);
            if (dvrMsAudio)
            {   // codec_id and codec_tag are unreliable in dvr_ms files
                RequestCodecProbe(st);
                par.CodecTag = 0;
            }
            st.NeedParsing = par.CodecId == CodecId.Aac ? ParseMode.None : ParseMode.Full;
            if (size >= IO.Position + 8 - pos1 + 24)
            {
                a.DsSpan = IO.ReadByte();
                a.DsPacketSize = IO.ReadU16LE();
                a.DsChunkSize = IO.ReadU16LE();
                IO.ReadU16LE();
                IO.ReadByte();
            }
            if (a.DsSpan > 1 && (a.DsChunkSize == 0 || a.DsPacketSize / a.DsChunkSize <= 1 || a.DsPacketSize % a.DsChunkSize != 0)) a.DsSpan = 0; // disable descrambling
        }
        else if (type == MediaType.Video && size - (IO.Position - pos1 + 24) >= 51) ReadVideoProperties(st, a, size);
        IO.Skip(size - (IO.Position - pos1 + 24));
    }

    private void ReadVideoProperties(MediaStream st, AsfStream a, long size)
    {
        var par = st.Par;
        IO.ReadU32LE();
        IO.ReadU32LE();
        IO.ReadByte();
        IO.ReadU16LE();
        int sizeX = (int)IO.ReadU32LE();
        par.Width = (int)IO.ReadU32LE();
        par.Height = (int)IO.ReadU32LE();
        IO.ReadU16LE(); // planes
        par.BitsPerCodedSample = IO.ReadU16LE();
        uint tag = IO.ReadU32LE();
        IO.Skip(20);
        if (sizeX > 40)
        {
            if (size < sizeX - 40) throw SharpFFException.InvalidData("invalid ASF video header");
            par.ExtraData = IO.ReadBytes(IO.Limit(sizeX - 40));
        }
        if (par.ExtraData.Length > 0 && par.BitsPerCodedSample <= 8)
        {
            par.ExtraData.AsSpan(0, Math.Min(par.ExtraData.Length, 1024)).CopyTo(a.Palette = new byte[1024]);
            a.PaletteChanged = true;
        }
        par.CodecTag = tag;
        par.CodecId = RiffTags.GetId(RiffTags.Video, tag);
        if (par.CodecId == CodecId.None) par.CodecId = RiffTags.GetId(RiffTags.VideoUnofficial, tag);
        if (tag == Bytes.Tag("DVR "))
        {   // the frame size is only known from the MPEG-2 headers
            st.NeedParsing = ParseMode.Full;
            par.Width = par.Height = 0;
            par.ExtraData = [];
        }
        if (par.CodecId == CodecId.H264) st.NeedParsing = ParseMode.FullOnce;
        if (par.CodecId is CodecId.Mpeg4 or CodecId.Hevc) st.NeedParsing = ParseMode.Full;
    }

    private void ReadExtStreamProperties()
    {
        IO.Skip(16);
        uint leakRate = IO.ReadU32LE();
        IO.Skip(28);
        int num = IO.ReadU16LE(), language = IO.ReadU16LE();
        var a = num < MaxStreamId ? Track(num) : null;
        if (a is not null) a.LanguageIndex = language;
        IO.ReadU64LE(); // average time per frame
        int names = IO.ReadU16LE(), extensions = IO.ReadU16LE();
        if (a is not null) (_streamBitrates[num], a.PayloadExtCount) = (leakRate, 0);
        for (int i = 0; i < names && !IO.Eof; i++)
        {
            IO.ReadU16LE();
            IO.Skip(IO.ReadU16LE());
        }
        for (int i = 0; i < extensions && !IO.Eof; i++)
        {
            var g = IO.ReadGuid();
            int size = IO.ReadU16LE(), extLen = (int)IO.ReadU32LE();
            if (extLen < 0) return;
            IO.Skip(extLen);
            if (a is null || i >= a.Payload.Length) continue;
            a.Payload[i] = (FirstByte(g), size);
            a.PayloadExtCount++;
        }
    }

    private static byte FirstByte(Guid g)
    {
        Span<byte> b = stackalloc byte[16];
        g.TryWriteBytes(b);
        return b[0];
    }

    private void ReadContentDescription()
    {
        Span<int> len = stackalloc int[5];
        foreach (ref int l in len) l = IO.ReadU16LE();
        GetTag(Metadata, "title", 0, len[0]);
        GetTag(Metadata, "author", 0, len[1]);
        GetTag(Metadata, "copyright", 0, len[2]);
        GetTag(Metadata, "comment", 0, len[3]);
        IO.Skip(len[4]);
    }

    private void ReadExtContentDescription()
    {
        int count = IO.ReadU16LE();
        for (int i = 0; i < count && !IO.Eof; i++)
        {
            int nameLen = IO.ReadU16LE();
            nameLen += nameLen & 1;
            int ret = IO.ReadStr16LE(nameLen, 1024, out string name);
            if (ret < nameLen) IO.Skip(nameLen - ret);
            int type = IO.ReadU16LE(), len = IO.ReadU16LE();
            if (type == 0) len += len & 1;
            if (type == 2) type = 3; // the bool values of this object are 32 bits wide
            if (name == "AspectRatioX") _dar[0] = new((int)GetValue(type), _dar[0].Den);
            else if (name == "AspectRatioY") _dar[0] = new(_dar[0].Num, (int)GetValue(type));
            else GetTag(Metadata, name, type, len);
        }
    }

    private void ReadLanguageList()
    {
        int count = IO.ReadU16LE();
        for (int j = 0; j < count && !IO.Eof; j++)
        {
            int len = IO.ReadByte(), ret = IO.ReadStr16LE(len, 6, out string lang);
            if (ret < len) IO.Skip(len - ret);
            if (j < _languages.Length) _languages[j] = lang;
        }
    }

    private void ReadMetadata()
    {
        int n = IO.ReadU16LE();
        for (int i = 0; i < n && !IO.Eof; i++)
        {
            IO.ReadU16LE(); // language list index
            int num = IO.ReadU16LE(), nameLen = IO.ReadU16LE(), type = IO.ReadU16LE();
            uint len = IO.ReadU32LE();
            if (len >= (int.MaxValue - 22) / 2) return;
            int ret = IO.ReadStr16LE(nameLen, 2 * nameLen + 1, out string name);
            if (ret < nameLen) IO.Skip(nameLen - ret);
            if (name == "AspectRatioX")
            {
                int v = (int)GetValue(type);
                if (num < MaxStreamId) _dar[num] = new(v, _dar[num].Den);
            }
            else if (name == "AspectRatioY")
            {
                int v = (int)GetValue(type);
                if (num < MaxStreamId) _dar[num] = new(_dar[num].Num, v);
            }
            else GetTag(num is > 0 and < MaxStreamId ? Track(num).Metadata ??= [] : Metadata, name, type, (int)len);
        }
    }

    private void ReadMarkers()
    {
        IO.Skip(16);
        int count = (int)IO.ReadU32LE();
        IO.ReadU16LE();
        IO.Skip(IO.ReadU16LE());
        for (int i = 0; i < count; i++)
        {
            if (IO.Eof) return;
            IO.ReadU64LE(); // offset
            long time = SatSub((long)IO.ReadU64LE(), _preroll * 10000L);
            IO.Skip(10); // entry length, send time, flags
            uint nameLen = IO.ReadU32LE();
            if (nameLen > int.MaxValue / 2) return;
            int ret = IO.ReadStr16LE((int)nameLen * 2, 1024, out string name);
            if (ret < nameLen) IO.Skip(nameLen - ret);
            var c = Chapters.Find(c => c.Id == i);
            if (c is null) Chapters.Add(c = new() { Id = i });
            (c.TimeBase, c.Start, c.End) = (new(1, 10000000), time, FFConst.NoPts);
            Meta.Set(c.Metadata, "title", name);
        }
    }

    private void ReadContentEncryption()
    {
        using var skipped = new Packet();
        int size = (int)Math.Min(IO.ReadU32LE(), int.MaxValue);
        if (size > 0 && !IO.ReadPacket(skipped, size)) throw new SharpFFException(ErrorCode.EndOfFile, "end of file in an ASF encryption object");
        foreach (string key in (ReadOnlySpan<string>)["ASF_Protection_Type", "ASF_Key_ID", "ASF_License_URL"])
        {
            uint len = IO.ReadU32LE();
            if (len > ushort.MaxValue) throw SharpFFException.InvalidData("invalid ASF encryption object");
            GetTag(Metadata, key, -1, (int)len);
        }
    }

    public override void ReadHeader()
    {
        _exportXmp = Options.GetBool("export_xmp", 0) != 0;
        _noResyncSearch = Options.GetBool("no_resync_search", 0) != 0;
        if (IO.ReadGuid() != AsfGuids.Header) throw SharpFFException.InvalidData("no ASF header");
        IO.Skip(14);
        _asfIdToAvId.AsSpan().Fill(-1);
        while (true)
        {
            long pos = IO.Position;
            var g = IO.ReadGuid();
            long size = (long)IO.ReadU64LE();
            if (g == AsfGuids.DataHeader)
            {
                _dataObjectOffset = IO.Position;
                _dataObjectSize = (_hdrFlags & 1) == 0 && size >= 100 ? size - 24 : -1; // when not streaming, a value under 100 is assumed to be invalid
                break;
            }
            if (size < 24) throw SharpFFException.InvalidData("invalid ASF object size");
            if (g == AsfGuids.FileHeader) ReadFileProperties();
            else if (g == AsfGuids.StreamHeader) ReadStreamProperties(size);
            else if (g == AsfGuids.CommentHeader) ReadContentDescription();
            else if (g == AsfGuids.LanguageGuid) ReadLanguageList();
            else if (g == AsfGuids.ExtendedContentHeader) ReadExtContentDescription();
            else if (g == AsfGuids.MetadataHeader || g == AsfGuids.MetadataLibraryHeader) ReadMetadata();
            else if (g == AsfGuids.ExtStreamHeader)
            {   // there could be an optional stream properties object to follow; if so the next iteration will pick it up
                ReadExtStreamProperties();
                continue;
            }
            else if (g == AsfGuids.Head1Guid)
            {
                IO.ReadGuid();
                IO.Skip(6);
                continue;
            }
            else if (g == AsfGuids.MarkerHeader) ReadMarkers();
            else if (IO.Eof) throw new SharpFFException(ErrorCode.EndOfFile, "end of file in the ASF header");
            else if (g == AsfGuids.ContentEncryption) ReadContentEncryption();
            else if (g == AsfGuids.ExtContentEncryption) Meta.Set(Metadata, "encryption", "ASF Extended Content Encryption");
            if (size > long.MaxValue - pos) throw SharpFFException.InvalidData("invalid ASF object size");
            IO.Seek(pos + size);
        }
        IO.ReadGuid();
        IO.ReadU64LE();
        IO.ReadU16LE();
        if (IO.Eof) throw new SharpFFException(ErrorCode.EndOfFile, "end of file in the ASF header");
        _dataOffset = IO.Position;
        _packetSizeLeft = 0;
        if ((_hdrFlags & 1) == 0)
        {   // the play time includes the preroll and is only trusted when the file size is as announced
            long fsize = IO.Length, end = _playTime / 10000 - _preroll;
            if (end > 0 && (fsize <= 0 || _fileSize <= 0 || Math.Abs(fsize - _fileSize) < Math.Min(fsize, _fileSize) / 20)) _playEnd = end;
        }
        for (int i = 0; i < MaxStreamId; i++) if (_asfIdToAvId[i] >= 0) FinishStream(i, Streams[_asfIdToAvId[i]], Track(i));
        FormatUtil.Convert(Metadata, AsfCommon.MetadataConv, false);
    }

    private void FinishStream(int id, MediaStream st, AsfStream a)
    {
        if (a.Metadata is not null) foreach (var (k, v) in a.Metadata) Meta.Set(st.Metadata, k, v);
        _dataStreams++;
        if (_playEnd != 0) st.Duration = _playEnd;
        FormatUtil.Convert(st.Metadata, AsfCommon.MetadataConv, false);
        if (st.Par.BitRate == 0) st.Par.BitRate = _streamBitrates[id];
        if (_dar[id] is { Num: > 0, Den: > 0 } d) st.SampleAspectRatio = Rational.Reduce(d.Num, d.Den);
        else if (_dar[0] is { Num: > 0, Den: > 0 } d0 && st.Par.CodecType == MediaType.Video) st.SampleAspectRatio = Rational.Reduce(d0.Num, d0.Den);
        if (a.LanguageIndex < MaxStreamId && _languages[a.LanguageIndex] is { Length: > 1 } lang && Languages.ToBibliographic(lang[..2]) is { } iso)
            Meta.Set(st.Metadata, "language", iso);
    }

    public override void Dispose()
    {
        foreach (var a in _streams) a?.Pkt.Dispose();
        base.Dispose();
    }
}
