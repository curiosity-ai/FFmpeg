// Port of libavformat/flacdec.c, the needed part of rawdec.c, and replaygain.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.LosslessAudio;
using SharpFF.Util;

namespace SharpFF.Format.LosslessAudio;

public sealed class FlacDemuxer : Demuxer
{
    private static ReadOnlySpan<ushort> HeaderlessRates => [0, 1764, 3528, 3840, 160, 320, 441, 480, 640, 882, 960, 1920, 0, 0, 0, 0];
    private const int ChunkSize = 1024;
    private readonly Packet _chunk = new();
    private bool _seekTable;

    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;

    /// <summary>flac_probe; a leading ID3v2 tag is skipped like av_probe_input_format does.</summary>
    public static int Probe(ReadOnlySpan<byte> b)
    {
        int id3 = Id3v2Size(b);
        if (id3 > 0)
        {
            if (id3 + 21 > b.Length) return 0;
            b = b[id3..];
        }
        if (b.Length < 21) return 0;
        if ((b[0] << 8 | b[1] & 0xFE) == 0xFFF8)
        {
            if ((b[2] & 0xF0) == 0 || (b[2] & 0x0F) == 0x0F || (b[3] & 0xF0) >= 11 << 4 || (b[3] & 6) == 6 || (b[3] & 1) == 1) return 0;
            return 50 / 4 + 1;
        }
        if (!b.StartsWith("fLaC"u8)) return 0;
        int minBlock = b[8] << 8 | b[9], maxBlock = b[10] << 8 | b[11], rate = (b[18] << 16 | b[19] << 8 | b[20]) >> 4;
        return (b[4] & 0x7F) == 0 && (b[5] << 16 | b[6] << 8 | b[7]) == Flac.StreamInfoSize && minBlock >= 16 && maxBlock >= minBlock && rate is > 0 and <= 655350 ? 100 : 50;
    }

    /// <summary>Total size of an ID3v2 tag at the start of b, or 0.</summary>
    internal static int Id3v2Size(ReadOnlySpan<byte> b)
    {
        if (b.Length < 10 || !b.StartsWith("ID3"u8) || b[3] == 0xFF || b[4] == 0xFF || ((b[6] | b[7] | b[8] | b[9]) & 0x80) != 0) return 0;
        return (b[6] << 21 | b[7] << 14 | b[8] << 7 | b[9]) + ((b[5] & 0x10) != 0 ? 20 : 10);
    }

    public override void ReadHeader()
    {
        for (int n; (n = Id3v2Size(IO.Peek(10))) > 0;) IO.Skip(n);
        var st = NewStream();
        (st.Par.CodecType, st.Par.CodecId, st.NeedParsing) = (MediaType.Audio, CodecId.Flac, ParseMode.FullRaw);

        var marker = IO.Peek(4);
        if (!marker.StartsWith("fLaC"u8))
        {
            // no header: everything comes from the bitstream
            int rate = marker.Length < 4 ? 0 : 50 * HeaderlessRates[marker[2] & 15];
            if (rate > 0) st.SetTimeBase(1, rate);
            return;
        }
        IO.Skip(4);
        bool last = false, haveInfo = false;
        Span<byte> h = stackalloc byte[4];
        while (!IO.Eof && !last)
        {
            if (IO.ReadExact(h) != 4) throw new SharpFFException(ErrorCode.EndOfFile, "End of file");
            last = (h[0] & 0x80) != 0;
            int type = h[0] & 0x7F, size = h[1] << 16 | h[2] << 8 | h[3];
            if (type is not (0 or 3 or 4 or 5 or 6)) { IO.Skip(size); continue; }
            var b = IO.ReadBytes(size);
            if (b.Length != size) throw SharpFFException.InvalidData("truncated metadata block");
            switch (type)
            {
                case 0:
                    if (haveInfo || size != Flac.StreamInfoSize) throw SharpFFException.InvalidData("invalid STREAMINFO");
                    haveInfo = true;
                    st.Par.ExtraData = b;
                    int rate = (int)(BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(10)) >> 44);
                    long samples = (long)(BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(10)) & 0xFFFFFFFFF);
                    if (rate > 0)
                    {
                        st.SetTimeBase(1, rate);
                        if (samples > 0) st.Duration = samples;
                    }
                    break;
                case 3:
                    _seekTable = true;
                    if (!FastSeek) break;
                    for (int i = 0; i + 18 <= size; i += 18)
                        st.PacketIndex.Add(BinaryPrimitives.ReadInt64BigEndian(b.AsSpan(i + 8)), BinaryPrimitives.ReadInt64BigEndian(b.AsSpan(i)), 0, 0, IndexFlags.Keyframe);
                    break;
                case 5: ReadCueSheet(b, st.TimeBase); break;
                case 6:
                    FlacPicture.Parse(b, NewStream, IO, Explode);
                    break;
                case 4:
                    if (!haveInfo) throw SharpFFException.InvalidData("STREAMINFO must be the first block");
                    if (!VorbisComment.Read(Metadata, b, p => FlacPicture.Parse(p, NewStream, null), ReadChapter))
                        Log.Warn("error parsing VorbisComment metadata");
                    ReadChannelMask(st);
                    break;
            }
        }
        ExportReplayGain(st);
        long start = IO.Position;
        foreach (ref var e in st.PacketIndex.Span)
        {
            if (long.MaxValue - start < e.Pos) throw SharpFFException.InvalidData("invalid seek point");
            e.Pos += start;
        }
    }

    /// <summary>AVFMT_FLAG_FAST_SEEK.</summary>
    private bool FastSeek => Options.TryGetValue("fflags", out var f) && f.Contains("fastseek", StringComparison.Ordinal);

    private bool ReadChapter(string key, string val)
    {
        if (!VorbisComment.ParseChapter(key, val, out int id, out long start, out var title)) return false;
        if (title is null) return NewChapter(id, new(1, 1000), start, FFConst.NoPts, null) is not null;
        if (Chapters.Find(c => c.Id == id) is not { } ch) return false;
        ch.Metadata["title"] = title;
        return true;
    }

    private void ReadCueSheet(ReadOnlySpan<byte> b, Rational timeBase)
    {
        if (b.Length < 431) throw SharpFFException.InvalidData("short cue sheet");
        int p = 395, tracks = b[p++] - 1;
        if (tracks <= 0) throw SharpFFException.InvalidData("cue sheet without tracks");
        for (int i = 0; i < tracks; i++)
        {
            if (p + 36 > b.Length) throw SharpFFException.InvalidData("truncated cue sheet");
            int indices = b[p + 35];
            if (indices == 0) throw SharpFFException.InvalidData("cue sheet track without index");
            var isrc = b.Slice(p + 9, 12);
            int z = isrc.IndexOf((byte)0);
            NewChapter(b[p + 8], timeBase, BinaryPrimitives.ReadInt64BigEndian(b[p..]), FFConst.NoPts, System.Text.Encoding.UTF8.GetString(z < 0 ? isrc : isrc[..z]));
            p += 36 + indices * 12;
        }
    }

    private void ReadChannelMask(MediaStream st)
    {
        const string key = "WAVEFORMATEXTENSIBLE_CHANNEL_MASK";
        if (VorbisComment.Get(Metadata, key) is not { } s) return;
        var t = s.AsSpan().TrimStart();
        ulong mask;
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) ulong.TryParse(t[2..], System.Globalization.NumberStyles.AllowHexSpecifier, null, out mask);
        else ulong.TryParse(t, out mask);
        if (mask == 0 || (mask & ~0x3FFFFUL) != 0) { Log.Warn("Invalid value of WAVEFORMATEXTENSIBLE_CHANNEL_MASK"); return; }
        st.Par.ChannelLayout = ChannelLayout.FromMask(mask);
        Metadata.Remove(Metadata.Keys.First(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>ff_replaygain_export: AV_PKT_DATA_REPLAYGAIN stream side data.</summary>
    private void ExportReplayGain(MediaStream st)
    {
        int tg = Gain("REPLAYGAIN_TRACK_GAIN", int.MinValue), ag = Gain("REPLAYGAIN_ALBUM_GAIN", int.MinValue);
        if (tg == int.MinValue && ag == int.MinValue) return;
        var d = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(d, tg);
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(4), Gain("REPLAYGAIN_TRACK_PEAK", 0));
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(8), ag);
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(12), Gain("REPLAYGAIN_ALBUM_PEAK", 0));
        st.Par.SideData.Add(new(4, d));

        int Gain(string key, int min)
        {
            if (VorbisComment.Get(Metadata, key) is not { } v) return min;
            int p = 0;
            while (p < v.Length && char.IsWhiteSpace(v[p])) p++;
            int sign = p < v.Length && v[p] == '-' ? -1 : 1;
            if (p < v.Length && v[p] is '-' or '+') p++;
            long db = 0;
            for (; p < v.Length && char.IsAsciiDigit(v[p]) && db < int.MaxValue; p++) db = db * 10 + v[p] - '0';
            int mb = 0, scale = 10000;
            if (p < v.Length && v[p] == '.')
                for (p++; p < v.Length && char.IsAsciiDigit(v[p]) && scale > 0; p++, scale /= 10) mb += scale * (v[p] - '0');
            return db > (int.MaxValue - mb) / 100000 ? min : sign * ((int)db * 100000 + mb);
        }
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (!IO.ReadPacket(pkt, ChunkSize)) return false;
        pkt.StreamIndex = 0;
        return true;
    }

    /// <summary>flac_seek: only uses the SEEKTABLE, and only with -fflags fastseek; otherwise the generic layer bisects with ReadTimestamp.</summary>
    public override bool Seek(int streamIndex, long ts, SeekFlags flags)
    {
        if (!_seekTable || !FastSeek) return false;
        var index = Streams[0].PacketIndex;
        int i = index.Search(ts, flags);
        if (i < 0) return false;
        IO.Seek(index[i].Pos);
        return true;
    }

    protected override bool HasReadTimestamp => true;

    /// <summary>flac_read_timestamp: finds the first frame at or after pos.</summary>
    protected override long ReadTimestamp(int streamIndex, ref long pos, long limit)
    {
        IO.Seek(pos);
        var parser = new FlacParser();
        parser.Configure(Streams[streamIndex].Par);
        long start = pos;
        while (true)
        {
            bool more = IO.ReadPacket(_chunk, ChunkSize);
            int used = parser.Parse(more ? _chunk.Data : default, out var frame);
            _chunk.Unref();
            if (!frame.IsEmpty)
            {
                // near the end of the file the parser drops the first frame after junk: only the end offset is reliable
                if (parser.CodecPts != FFConst.NoPts) { pos = start + parser.FrameEnd - frame.Length; return parser.CodecPts; }
            }
            else if (!more) return FFConst.NoPts;
            start += used;
        }
    }

    public override void Dispose()
    {
        _chunk.Dispose();
        base.Dispose();
    }
}
