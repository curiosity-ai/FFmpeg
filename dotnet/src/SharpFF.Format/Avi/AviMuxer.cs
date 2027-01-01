// Port of libavformat/avienc.c and rawutils.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.Raw;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Avi;

public sealed class AviMuxer : Muxer
{
    internal override Riff.CodecTag[][] TagTables => [Riff.RiffTags.Video, Riff.RiffTags.Audio];
    public override bool TsNegative => false;
    private const int MasterPrefix = 8 + 2 + 1 + 1 + 4 + 8 + 4 + 4, MasterEntry = 16, MaxStreams = 100;
    private const long MaxRiffSize = 0x40000000;

    private readonly record struct Entry(uint Tag, uint Flags, uint Pos, uint Len);

    private sealed class Track
    {
        public long FramesHeader, AudioLength;
        public int Packets, Next;
        public uint MaxSize;
        public long LastDts;
        public long IndxStart, AudioOffset;
        public int RiffIdBase;
        public readonly List<Entry> Entries = [];
        public long StreamFlagsOffset, PaletteOffset;
        public readonly uint[] Palette = new uint[256], OldPalette = new uint[256];
    }

    private readonly List<Track> _tracks = [];
    private readonly Packet _reshuffled = new();
    private long _riffStart, _moviList, _odmlList, _framesAll;
    private int _riffId, _masterMax;

    private static uint ChunkTag(int index, MediaType type)
    {
        (char a, char b) = type switch { MediaType.Video => ('d', 'c'), MediaType.Subtitle => ('s', 'b'), _ => ('w', 'b') };
        return (uint)('0' + index / 10 | '0' + index % 10 << 8 | a << 16 | b << 24);
    }

    private long StartRiff(string riff, string list)
    {
        _riffId++;
        foreach (var t in _tracks)
        {
            t.AudioOffset = t.AudioLength;
            t.Entries.Clear();
        }
        _riffStart = RiffWriter.StartTag(IO, "RIFF");
        IO.WriteTag(riff);
        long off = RiffWriter.StartTag(IO, "LIST");
        IO.WriteTag(list);
        return off;
    }

    private void Zeros(long n)
    {
        ReadOnlySpan<byte> z = stackalloc byte[256];
        for (; n > 0; n -= 256) IO.Write(z[..(int)Math.Min(n, 256)]);
    }

    private void WriteOdmlMaster(int i)
    {
        var t = _tracks[i];
        t.IndxStart = RiffWriter.StartTag(IO, "JUNK"); // only becomes an index when the file grows beyond 1 GiB
        IO.WriteU16LE(4);
        IO.WriteU16LE(0);
        IO.WriteU32LE(0);
        IO.WriteU32LE(ChunkTag(i, Streams[i].Par.CodecType));
        Zeros(3 * 4 + 16L * _masterMax);
        RiffWriter.EndTag(IO, t.IndxStart);
    }


    public override void WriteHeader()
    {
        var pb = IO;
        if (Streams.Count > MaxStreams) throw SharpFFException.InvalidArgument($"AVI does not support >{MaxStreams} streams");
        int reserve = Options.GetInt("reserve_index_space", 0);
        _masterMax = reserve > 0 ? Math.Max((reserve - MasterPrefix) / MasterEntry, 16) : 256;
        int bitrate = 0;
        long maxDuration = 0;
        MediaStream? video = null;
        foreach (var st in Streams)
        {
            _tracks.Add(new());
            st.Par.CodecTag = RiffTags.ResolveMuxTag(st.Par.CodecType == MediaType.Audio ? RiffTags.Audio : RiffTags.Video, st.Par);
            bitrate = (int)Math.Min(bitrate + st.Par.BitRate, int.MaxValue);
            if (st.Duration > 0) maxDuration = Math.Max(maxDuration, MathUtil.RescaleQ(st.Duration, st.TimeBase, Rational.TimeBaseQ));
            if (st.Par.CodecType == MediaType.Video) video = st;
        }
        long list1 = StartRiff("AVI ", "hdrl");
        pb.WriteTag("avih");
        pb.WriteU32LE(14 * 4);
        if (reserve == 0)
        {   // guess the master index size from bit rate and duration
            double duration = Duration > 0 ? (double)Duration / FFConst.TimeBase : maxDuration > 0 ? (double)maxDuration / FFConst.TimeBase : 10 * 60 * 60, size = duration * (bitrate / 8) * 1.10;
            _masterMax = Math.Max((int)Math.Ceiling(size / MaxRiffSize) + 1, _masterMax);
        }
        pb.WriteU32LE(video is null ? 0 : (uint)(1000000L * video.TimeBase.Num / video.TimeBase.Den));
        pb.WriteU32LE((uint)(bitrate / 8));
        pb.WriteU32LE(0);
        pb.WriteU32LE(pb.CanSeek ? 0x910u : 0x900u); // TRUSTCKTYPE | ISINTERLEAVED (| HASINDEX)
        _framesAll = pb.Position;
        pb.WriteU32LE(0);
        pb.WriteU32LE(0);
        pb.WriteU32LE((uint)Streams.Count);
        pb.WriteU32LE(1024 * 1024);
        pb.WriteU32LE((uint)(video?.Par.Width ?? 0));
        pb.WriteU32LE((uint)(video?.Par.Height ?? 0));
        Zeros(16);

        for (int i = 0; i < Streams.Count; i++) WriteStreamHeader(i);

        if (pb.CanSeek)
        {   // AVI could become an OpenDML one
            _odmlList = RiffWriter.StartTag(pb, "JUNK");
            pb.WriteTag("odml");
            pb.WriteTag("dmlh");
            pb.WriteU32LE(248);
            Zeros(248);
            RiffWriter.EndTag(pb, _odmlList);
        }
        RiffWriter.EndTag(pb, list1);
        RiffWriter.WriteInfo(pb, RiffWriter.MuxMetadata(this));
        int padding = Options.GetInt("metadata_header_padding", -1);
        if (padding < 0) padding = 1016;
        if (padding != 0)
        {
            long junk = RiffWriter.StartTag(pb, "JUNK");
            Zeros(MathUtil.Align(padding, 4));
            RiffWriter.EndTag(pb, junk);
        }
        _moviList = RiffWriter.StartTag(pb, "LIST");
        pb.WriteTag("movi");
    }

    private void WriteStreamHeader(int i)
    {
        var (pb, st, t) = (IO, Streams[i], _tracks[i]);
        var par = st.Par;
        bool xsub = par.CodecId == CodecId.Xsub;
        if (par.CodecType == MediaType.Subtitle && !xsub) throw SharpFFException.NotSupported("Subtitle streams other than DivX XSUB");
        if (par.CodecType is not (MediaType.Video or MediaType.Audio or MediaType.Data or MediaType.Subtitle)) throw SharpFFException.InvalidArgument("Invalid or not supported codec type");
        long list2 = RiffWriter.StartTag(pb, "LIST");
        pb.WriteTag("strl");
        long strh = RiffWriter.StartTag(pb, "strh");
        pb.WriteTag(par.CodecType switch { MediaType.Audio => "auds", MediaType.Data => "dats", _ => "vids" });
        pb.WriteU32LE(par.CodecType == MediaType.Video || xsub ? par.CodecTag : 1);
        t.StreamFlagsOffset = pb.Position;
        Zeros(12); // flags, priority, language, initial frame
        var (rate, ssize, scale) = RiffWriter.SpecificParams(st);
        if (par.CodecType == MediaType.Video && !xsub && rate > 1000L * scale) (rate, scale) = (600, 1);
        st.SetTimeBase(scale, rate);
        if (xsub) (rate, scale) = (0, 0);
        pb.WriteU32LE((uint)scale);
        pb.WriteU32LE((uint)rate);
        pb.WriteU32LE(0);
        t.FramesHeader = pb.Position;
        pb.WriteU32LE(pb.CanSeek ? 0 : (uint)MaxRiffSize);
        pb.WriteU32LE(par.CodecType switch { MediaType.Video => 1024 * 1024, MediaType.Audio => 12 * 1024, _ => 0u });
        pb.WriteU32LE(uint.MaxValue);
        pb.WriteU32LE((uint)ssize);
        pb.WriteU32LE(0);
        if (par.Width > 65535 || par.Height > 65535) throw SharpFFException.InvalidArgument($"{par.Width}x{par.Height} dimensions are too big");
        pb.WriteU16LE((ushort)par.Width);
        pb.WriteU16LE((ushort)par.Height);
        RiffWriter.EndTag(pb, strh);

        if (par.CodecType != MediaType.Data)
        {
            long strf = RiffWriter.StartTag(pb, "strf");
            if (par.CodecType == MediaType.Audio)
                RiffWriter.WriteWavHeader(pb, par, Options.GetInt("write_channel_mask", 1) == 0 ? WavHeaderFlags.SkipChannelMask : WavHeaderFlags.None);
            else
            {
                bool raw = par.CodecTag == 0 && par.CodecId == CodecId.Rawvideo;
                // WMP expects RGB 5:5:5 rawvideo in avi to have bpp set to 16
                if (raw && par.PixelFormat == PixelFormat.Rgb555le && par.BitsPerCodedSample == 15) par.BitsPerCodedSample = 16;
                t.PaletteOffset = pb.Position + 40;
                RiffWriter.WriteBmpHeader(pb, par, rgbFrameIsFlipped: Options.GetInt("flipped_raw_rgb", 0) != 0);
                if (raw && par.PixelFormat != PixelFormat.None && par.PixelFormat != RawPixelTags.FromAviDepth(par.BitsPerCodedSample))
                    Log.Error($"{PixelFormats.Get(par.PixelFormat).Name} rawvideo cannot be written to avi, output file will be unreadable");
                if (par.PixelFormat == PixelFormat.Pal8 && par.BitsPerCodedSample is < 0 or > 8)
                    throw SharpFFException.InvalidArgument($"PAL8 with {par.BitsPerCodedSample} bps is not allowed");
            }
            RiffWriter.EndTag(pb, strf);
            if (Meta.Get(st.Metadata, "title") is { } title) RiffWriter.WriteInfoTag(pb, "strn", title);
            if (xsub && Meta.Get(st.Metadata, "language") is { } language && TwoLetterLanguages.Convert(language) is { } code)
                RiffWriter.WriteInfoTag(pb, "strn", $"Subtitle - {code}-xx;02");
        }
        if (pb.CanSeek) WriteOdmlMaster(i);
        if (par.CodecType == MediaType.Video && st.SampleAspectRatio is { Num: > 0, Den: > 0 }) WriteVideoProperties(st);
        RiffWriter.EndTag(pb, list2);
    }

    private void WriteVideoProperties(MediaStream st)
    {
        var (pb, par) = (IO, st.Par);
        long vprp = RiffWriter.StartTag(pb, "vprp");
        var dar = st.SampleAspectRatio * new Rational(par.Width, par.Height);
        dar = Rational.Reduce(dar.Num, dar.Den, 0xFFFF);
        int fields = par.FieldOrder is FieldOrder.TT or FieldOrder.BB or FieldOrder.TB or FieldOrder.BT ? 2 : 1;
        Zeros(8); // video format, video standard = unknown
        pb.WriteU32LE((uint)((2L * st.TimeBase.Den + st.TimeBase.Num - 1) / (2L * st.TimeBase.Num)));
        pb.WriteU32LE((uint)par.Width);
        pb.WriteU32LE((uint)par.Height);
        pb.WriteU16LE((ushort)dar.Den);
        pb.WriteU16LE((ushort)dar.Num);
        pb.WriteU32LE((uint)par.Width);
        pb.WriteU32LE((uint)par.Height);
        pb.WriteU32LE((uint)fields);
        for (int i = 0; i < fields; i++)
        {
            int startLine = par.FieldOrder switch { FieldOrder.TT or FieldOrder.TB => i, FieldOrder.BB or FieldOrder.BT => 1 - i, _ => 0 };
            pb.WriteU32LE((uint)(par.Height / fields)); // compressed bitmap
            pb.WriteU32LE((uint)par.Width);
            pb.WriteU32LE((uint)(par.Height / fields)); // valid bitmap
            pb.WriteU32LE((uint)par.Width);
            Zeros(12);
            pb.WriteU32LE((uint)startLine);
        }
        RiffWriter.EndTag(pb, vprp);
    }

    private void UpdateOdmlEntry(int i, long ix, int size)
    {
        var (pb, t) = (IO, _tracks[i]);
        long pos = pb.Position;
        int used = _riffId - t.RiffIdBase;
        pb.Seek(t.IndxStart - 8);
        pb.WriteTag("indx"); // enabling this entry
        pb.Seek(pb.Position + 8);
        pb.WriteU32LE((uint)used);
        pb.Seek(pb.Position + 16 * used);
        pb.WriteU64LE((ulong)ix);
        pb.WriteU32LE((uint)size);
        int ssize = RiffWriter.SpecificParams(Streams[i]).SampleSize;
        if (Streams[i].Par.CodecType == MediaType.Audio && ssize > 0) pb.WriteU32LE((uint)(t.AudioLength - t.AudioOffset) / (uint)ssize);
        else pb.WriteU32LE((uint)t.Entries.Count);
        pb.Seek(pos);
    }

    /// <summary>avi_write_ix: the OpenDML leaf indexes of the current RIFF.</summary>
    private void WriteIx()
    {
        var pb = IO;
        for (int i = 0; i < _tracks.Count; i++)
        {
            var t = _tracks[i];
            if (_riffId - t.RiffIdBase != _masterMax) continue;
            UpdateOdmlEntry(i, pb.Position, MasterPrefix + MasterEntry * _masterMax);
            WriteOdmlMaster(i);
            t.RiffIdBase = _riffId - 1;
        }
        for (int i = 0; i < _tracks.Count; i++)
        {
            var t = _tracks[i];
            long ix = pb.Position;
            pb.WriteTag("ix0");
            pb.WriteByte((byte)('0' + i));
            pb.WriteU32LE((uint)(t.Entries.Count * 8 + 24));
            pb.WriteU16LE(2);
            pb.WriteByte(0);
            pb.WriteByte(1);
            pb.WriteU32LE((uint)t.Entries.Count);
            pb.WriteU32LE(ChunkTag(i, Streams[i].Par.CodecType));
            pb.WriteU64LE((ulong)_moviList);
            pb.WriteU32LE(0);
            foreach (var e in t.Entries)
            {
                pb.WriteU32LE(e.Pos + 8);
                pb.WriteU32LE(e.Len & 0x7FFFFFFF | ((e.Flags & 0x10) != 0 ? 0 : 0x80000000));
            }
            UpdateOdmlEntry(i, ix, (int)(pb.Position - ix));
        }
    }

    private void WriteIdx1()
    {
        var pb = IO;
        long chunk = RiffWriter.StartTag(pb, "idx1");
        foreach (var t in _tracks) t.Next = 0;
        while (true)
        {
            int best = -1;
            uint pos = 0;
            for (int i = 0; i < _tracks.Count; i++)
            {
                var t = _tracks[i];
                if (t.Entries.Count <= t.Next) continue;
                uint p = t.Entries[t.Next].Pos;
                if (best < 0 || p < pos) (best, pos) = (i, p);
            }
            if (best < 0) break;
            var e = _tracks[best].Entries[_tracks[best].Next++];
            pb.WriteU32LE((e.Tag & 0xFF) != 0 ? e.Tag : ChunkTag(best, Streams[best].Par.CodecType));
            pb.WriteU32LE(e.Flags);
            pb.WriteU32LE(e.Pos);
            pb.WriteU32LE(e.Len);
        }
        RiffWriter.EndTag(pb, chunk);
        WriteCounters();
    }

    private void WriteCounters()
    {
        var pb = IO;
        long end = pb.Position;
        int frames = 0;
        for (int i = 0; i < _tracks.Count; i++)
        {
            var t = _tracks[i];
            pb.Seek(t.FramesHeader);
            int ssize = RiffWriter.SpecificParams(Streams[i]).SampleSize;
            pb.WriteU32LE(ssize == 0 ? (uint)t.Packets : (uint)(t.AudioLength / ssize));
            if (Streams[i].Par.CodecType == MediaType.Video) frames = Math.Max(frames, t.Packets);
        }
        if (_riffId == 1)
        {
            pb.Seek(_framesAll);
            pb.WriteU32LE((uint)frames);
        }
        pb.Seek(end);
    }

    private void WriteSkipFrames(int i, long dts)
    {
        var (t, par) = (_tracks[i], Streams[i].Par);
        while (par.BlockAlign == 0 && dts != FFConst.NoPts && dts > t.Packets && par.CodecId != CodecId.Xsub && t.Packets != 0)
        {
            if (dts - t.Packets > 60000) throw SharpFFException.InvalidArgument($"Too large number of skipped frames {dts - t.Packets} > 60000");
            WriteChunk(i, default, PacketFlags.None);
        }
    }

    public override void WritePacket(Packet pkt)
    {
        int i = pkt.StreamIndex;
        var (par, t) = (Streams[i].Par, _tracks[i]);
        ReadOnlySpan<byte> data = pkt.Data;
        if (par.CodecId == CodecId.H264 && par.CodecTag == Bytes.Tag("H264") && data.Length > 0 && !(data.Length >= 5 && (data.StartsWith((ReadOnlySpan<byte>)[0, 0, 0, 1]) || data.StartsWith((ReadOnlySpan<byte>)[0, 0, 1]))))
        {
            if (t.Packets == 0) throw SharpFFException.InvalidData("H.264 bitstream malformed, no startcode found, use the video bitstream filter 'h264_mp4toannexb' to fix it");
            Log.Warn("H.264 bitstream error, startcode missing");
        }
        WriteSkipFrames(i, pkt.Dts);
        if (pkt.Dts != FFConst.NoPts) t.LastDts = pkt.Dts + pkt.Duration;
        if (data.Length > 0 && par.CodecType == MediaType.Video)
        {
            int reshuffled = 0;
            if (par.CodecId == CodecId.Rawvideo && par.CodecTag == 0) reshuffled = ReshuffleRawRgb(par, ref data);
            if (par.PixelFormat == PixelFormat.Pal8 && GetPacketPalette(pkt, reshuffled, t.Palette)) WritePalette(i);
        }
        WriteChunk(i, data, pkt.Flags);
    }

    /// <summary>ff_reshuffle_raw_rgb: pads rows to 4 bytes. 1 = replaced, 2 = replaced and the packet ended with a palette.</summary>
    private int ReshuffleRawRgb(CodecParameters par, ref ReadOnlySpan<byte> data)
    {
        int bpc = par.BitsPerCodedSample != 15 ? par.BitsPerCodedSample : 16, h = par.Height;
        int expected = (int)(((long)par.Width * bpc + 31 >> 5) * 4);
        long minStride = (long)par.Width * bpc + 7 >> 3;
        if (h <= 0 || minStride <= 0 || expected <= 0 || minStride > (int.MaxValue - 1024) / h || expected > (int.MaxValue - 64) / h)
            throw SharpFFException.InvalidArgument("invalid raw video parameters");
        bool pal = bpc == 8 && data.Length == minStride * h + 1024;
        int size = pal ? (int)minStride * h : data.Length, stride = size / h;
        if (data.Length == expected * h || size != stride * h) return 0;
        var dst = _reshuffled.Alloc(expected * h);
        int n = Math.Min(expected, stride);
        for (int y = 0; y < h; y++)
        {
            var row = dst.Slice(y * expected, expected);
            data.Slice(y * stride, n).CopyTo(row);
            row[n..].Clear();
        }
        data = dst;
        return pal ? 2 : 1;
    }

    /// <summary>ff_get_packet_palette.</summary>
    private static bool GetPacketPalette(Packet pkt, int reshuffled, uint[] palette)
    {
        ReadOnlySpan<byte> s = pkt.GetSideData(0);
        if (!s.IsEmpty)
        {
            if (s.Length != 1024) throw SharpFFException.InvalidData("Invalid palette side data");
        }
        else if (reshuffled == 2) s = pkt.Data[^1024..];
        else return false;
        for (int i = 0; i < 256; i++) palette[i] = BinaryPrimitives.ReadUInt32LittleEndian(s[(4 * i)..]);
        return true;
    }

    private void WritePalette(int i)
    {
        var (pb, par, t) = (IO, Streams[i].Par, _tracks[i]);
        int n = 1 << par.BitsPerCodedSample;
        var pal = t.Palette.AsSpan(0, n);
        if (pb.CanSeek && t.PaletteOffset != 0)
        {
            long cur = pb.Position;
            pb.Seek(t.PaletteOffset);
            foreach (uint v in pal) pb.WriteU32LE(v & 0xFFFFFF);
            pb.Seek(cur);
            pal.CopyTo(t.OldPalette);
            t.PaletteOffset = 0;
        }
        if (pal.SequenceEqual(t.OldPalette.AsSpan(0, n))) return;
        uint tag = ChunkTag(i, par.CodecType) & 0xFFFF | 'p' << 16 | (uint)'c' << 24;
        if (pb.CanSeek)
        {
            if (t.StreamFlagsOffset != 0)
            {
                long cur = pb.Position;
                pb.Seek(t.StreamFlagsOffset);
                pb.WriteU32LE(0x00010000); // AVISF_VIDEO_PALCHANGES
                pb.Seek(cur);
                t.StreamFlagsOffset = 0;
            }
            AddEntry(t, tag, 0x100, (uint)(n * 4 + 4)); // AVIIF_NO_TIME
        }
        pb.WriteU32LE(tag);
        pb.WriteU32LE(uint.MaxValue);
        long start = pb.Position;
        pb.WriteByte(0);
        pb.WriteByte((byte)n);
        pb.WriteU16LE(0);
        foreach (uint v in pal) pb.WriteU32BE(v << 8);
        RiffWriter.EndTag(pb, start);
        pal.CopyTo(t.OldPalette);
    }

    private void AddEntry(Track t, uint tag, uint flags, uint size)
    {
        t.Entries.Add(new(tag, flags, (uint)(IO.Position - _moviList), size));
        t.MaxSize = Math.Max(t.MaxSize, size);
    }

    private void WriteChunk(int i, ReadOnlySpan<byte> data, PacketFlags flags)
    {
        var (pb, t) = (IO, _tracks[i]);
        var type = Streams[i].Par.CodecType;
        t.Packets++;
        if (pb.CanSeek && pb.Position - _riffStart > MaxRiffSize)
        {   // start a new OpenDML RIFF
            WriteIx();
            RiffWriter.EndTag(pb, _moviList);
            if (_riffId == 1) WriteIdx1();
            RiffWriter.EndTag(pb, _riffStart);
            _moviList = StartRiff("AVIX", "movi");
        }
        if (type == MediaType.Audio) t.AudioLength += data.Length;
        if (pb.CanSeek) AddEntry(t, 0, (flags & PacketFlags.Key) != 0 ? 0x10u : 0, (uint)data.Length);
        pb.WriteU32LE(ChunkTag(i, type));
        pb.WriteU32LE((uint)data.Length);
        pb.Write(data);
        if ((data.Length & 1) != 0) pb.WriteByte(0);
    }

    public override void WriteTrailer()
    {
        var pb = IO;
        for (int i = 0; i < _tracks.Count; i++)
            if (_tracks[i].LastDts - _tracks[i].Packets <= 60000) WriteSkipFrames(i, _tracks[i].LastDts); // C ignores the error here
        if (pb.CanSeek)
        {
            if (_riffId == 1)
            {
                RiffWriter.EndTag(pb, _moviList);
                WriteIdx1();
                RiffWriter.EndTag(pb, _riffStart);
            }
            else
            {
                WriteIx();
                RiffWriter.EndTag(pb, _moviList);
                RiffWriter.EndTag(pb, _riffStart);
                long end = pb.Position;
                pb.Seek(_odmlList - 8);
                pb.WriteTag("LIST"); // making this AVI OpenDML one
                pb.Seek(pb.Position + 16);
                int frames = 0;
                for (int i = 0; i < _tracks.Count; i++)
                    if (Streams[i].Par.CodecType == MediaType.Video) frames = Math.Max(frames, _tracks[i].Packets);
                    else if (Streams[i].Par.CodecId is CodecId.Mp2 or CodecId.Mp3) frames += _tracks[i].Packets;
                pb.WriteU32LE((uint)frames);
                pb.Seek(end);
                WriteCounters();
            }
            foreach (var t in _tracks)
            {
                long end = pb.Position;
                pb.Seek(t.FramesHeader + 4);
                pb.WriteU32LE(t.MaxSize);
                pb.Seek(end);
            }
        }
        if (_riffId >= _masterMax)
            Log.Warn($"Output file not strictly OpenDML compliant, consider re-muxing with 'reserve_index_space' option value >= {MasterPrefix + MasterEntry * _riffId}");
    }

    public override void Dispose()
    {
        _reshuffled.Dispose();
        base.Dispose();
    }
}
