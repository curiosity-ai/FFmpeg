// Port of libavformat/wavdec.c and w64.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Format.Misc;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Wav;

internal static class W64Guids
{
    public static ReadOnlySpan<byte> Riff => [(byte)'r', (byte)'i', (byte)'f', (byte)'f', 0x2E, 0x91, 0xCF, 0x11, 0xA5, 0xD6, 0x28, 0xDB, 0x04, 0xC1, 0x00, 0x00];
    public static ReadOnlySpan<byte> Wave => [(byte)'w', (byte)'a', (byte)'v', (byte)'e', 0xF3, 0xAC, 0xD3, 0x11, 0x8C, 0xD1, 0x00, 0xC0, 0x4F, 0x8E, 0xDB, 0x8A];
    public static ReadOnlySpan<byte> Fmt => [(byte)'f', (byte)'m', (byte)'t', (byte)' ', 0xF3, 0xAC, 0xD3, 0x11, 0x8C, 0xD1, 0x00, 0xC0, 0x4F, 0x8E, 0xDB, 0x8A];
    public static ReadOnlySpan<byte> Fact => [(byte)'f', (byte)'a', (byte)'c', (byte)'t', 0xF3, 0xAC, 0xD3, 0x11, 0x8C, 0xD1, 0x00, 0xC0, 0x4F, 0x8E, 0xDB, 0x8A];
    public static ReadOnlySpan<byte> Data => [(byte)'d', (byte)'a', (byte)'t', (byte)'a', 0xF3, 0xAC, 0xD3, 0x11, 0x8C, 0xD1, 0x00, 0xC0, 0x4F, 0x8E, 0xDB, 0x8A];
    public static ReadOnlySpan<byte> SummaryList => [0xBC, 0x94, 0x5F, 0x92, 0x5A, 0x52, 0xD2, 0x11, 0x86, 0xDC, 0x00, 0xC0, 0x4F, 0x8E, 0xDB, 0x8A];
}

public sealed partial class WavDemuxer(bool w64) : PcmDemuxerBase
{
    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;

    private static readonly (string, string)[] s_wavConv =
        [("description", "comment"), ("originator", "encoded_by"), ("origination_date", "date"), ("origination_time", "creation_time")];

    private long _dataEnd;
    private bool _spdif, _rifx, _ignoreLength;
    private int _unaligned, _maxSize;

    public static int ProbeWav(ReadOnlySpan<byte> b)
    {
        if (b.Length <= 32 || !b.Slice(8, 4).SequenceEqual("WAVE"u8)) return 0;
        var id = b[..4];
        if (id.SequenceEqual("RIFF"u8) || id.SequenceEqual("RIFX"u8)) return 99;
        return (id.SequenceEqual("RF64"u8) || id.SequenceEqual("BW64"u8)) && b.Slice(12, 4).SequenceEqual("ds64"u8) ? 100 : 0;
    }

    public static int ProbeW64(ReadOnlySpan<byte> b) =>
        b.Length > 40 && b[..16].SequenceEqual(W64Guids.Riff) && b.Slice(24, 16).SequenceEqual(W64Guids.Wave) ? 100 : 0;

    public override void ReadHeader()
    {
        _ignoreLength = Options.GetInt("ignore_length", 0) != 0;
        _maxSize = Options.GetInt("max_size", 0);
        var id3 = w64 ? null : Id3.ReadV2(IO, Metadata, LegacyId3);
        if (w64) ReadW64Header(); else ReadWavHeader();
        if (id3 is not null) Id3.Apply(id3, this, NewStream);
        if (Streams[0].Par.CodecId == CodecId.Pcm_s16le) RequestCodecProbe(Streams[0], 51); // handle_stream_probing: at most 32 packets
        RiffTags.ToGeneric(Metadata, s_wavConv);
        RiffTags.ToGeneric(Metadata, RiffTags.InfoConv);
        if (Streams[0].Par.CodecTag == 1 && SpdifDemuxer.Probe(IO.Peek(1 << 16), out var id) > 50) // set_spdif
        {
            _spdif = true;
            Streams[0].Par.CodecId = id;
        }
        if (_maxSize <= 0)
        {
            int m = DefaultPacketSize(Streams[0].Par);
            _maxSize = m < 0 ? 4096 : m;
        }
        DataOffset = IO.Position;
    }

    private long NextTag(out uint tag)
    {
        tag = IO.ReadU32LE();
        return _rifx ? IO.ReadU32BE() : IO.ReadU32LE();
    }

    private void ReadWavHeader()
    {
        var io = IO;
        long size, dataSize = 0, sampleCount = 0, dataOfs = -1, fileSize = io.Length;
        bool rf64 = false, bw64 = false, gotFmt = false, gotXma2 = false;
        _unaligned = (int)(io.Position & 1);
        uint tag = io.ReadU32LE();
        if (tag == Bytes.Tag("RIFX")) _rifx = true;
        else if (tag == Bytes.Tag("RF64")) rf64 = true;
        else if (tag == Bytes.Tag("BW64")) bw64 = true;
        else if (tag != Bytes.Tag("RIFF")) throw SharpFFException.InvalidData("invalid start code in RIFF header");
        io.ReadU32LE();
        if (io.ReadU32LE() != Bytes.Tag("WAVE")) throw SharpFFException.InvalidData("invalid format in RIFF header");
        if (rf64 || bw64)
        {
            if (io.ReadU32LE() != Bytes.Tag("ds64")) throw SharpFFException.InvalidData("missing ds64 chunk");
            size = io.ReadU32LE();
            if (size < 24) throw SharpFFException.InvalidData("invalid ds64 chunk");
            io.ReadU64LE(); // RIFF size
            dataSize = (long)io.ReadU64LE();
            sampleCount = (long)io.ReadU64LE();
            if (dataSize < 0 || sampleCount < 0) throw SharpFFException.InvalidData("negative data_size and/or sample_count in ds64");
            io.Skip(size - 24);
        }
        var st = NewStream();
        var par = st.Par;
        while (true)
        {
            size = NextTag(out tag);
            long next = io.Position + size + (size & 1);
            if (io.Eof) break;
            bool stop = false;
            if (tag == Bytes.Tag("fmt "))
            {
                if (!gotXma2 && !gotFmt)
                {
                    RiffReader.ReadWavHeader(io, par, size, _rifx);
                    RequestPcmProbe(st);
                    st.NeedParsing = ParseMode.FullRaw;
                    st.SetTimeBase(1, par.SampleRate);
                }
                else if (gotFmt) Log.Warn("found more than one 'fmt ' tag");
                gotFmt = true;
            }
            else if (tag == Bytes.Tag("XMA2"))
            {
                if (!gotXma2 && !gotFmt) ReadXma2(st, size);
                else if (gotXma2) Log.Warn("found more than one 'XMA2' tag");
                gotXma2 = true;
            }
            else if (tag == Bytes.Tag("data"))
            {
                if (!io.CanSeek && !gotFmt && !gotXma2) throw SharpFFException.InvalidData("found no 'fmt ' tag before the 'data' tag");
                dataOfs = io.Position;
                if (rf64 || bw64)
                {
                    _dataEnd = SatAdd(dataOfs, dataSize);
                    next = SatAdd(_dataEnd, dataSize & 1);
                }
                else if (size > 0 && size != uint.MaxValue)
                {
                    dataSize = size;
                    _dataEnd = dataOfs + size;
                    next = _dataEnd + (size & 1);
                }
                else
                {
                    Log.Warn("Ignoring maximum wav data size, file may be invalid");
                    dataSize = 0;
                    next = _dataEnd = long.MaxValue;
                }
                // no footer metadata if we can't seek or don't know where the data tag ends
                if (!io.CanSeek || !(rf64 && !bw64) && size == 0) stop = true;
            }
            else if (tag == Bytes.Tag("fact"))
            {
                if (sampleCount == 0) sampleCount = _rifx ? io.ReadU32BE() : io.ReadU32LE();
            }
            else if (tag == Bytes.Tag("bext")) ReadBext(size);
            else if (tag == Bytes.Tag("SMV0"))
            {
                if (!gotFmt) throw SharpFFException.InvalidData("found no 'fmt ' tag before the 'SMV0' tag");
                if (size == Bytes.Tag("0200")) ReadSmvHeader(); else Log.Warn("Unknown SMV version found");
                stop = true;
            }
            else if (tag == Bytes.Tag("LIST") || tag == Bytes.Tag("list"))
            {
                if (size < 4) throw SharpFFException.InvalidData("too short LIST tag");
                uint list = io.ReadU32LE();
                if (list == Bytes.Tag("INFO")) RiffReader.ReadInfo(io, Metadata, size - 4);
                else if (list == Bytes.Tag("adtl") && Chapters.Count > 0) ReadLabels(next);
            }
            else if (tag == Bytes.Tag("ID3 ") || tag == Bytes.Tag("id3 ")) Id3.Apply(Id3.ReadV2(io, Metadata, LegacyId3), this, NewStream);
            else if (tag == Bytes.Tag("cue ") && size >= 4 && gotFmt && par.SampleRate > 0)
            {
                uint n = io.ReadU32LE();
                for (uint i = 0; i < n && size >= n * 24L + 4; i++)
                {
                    int id = (int)io.ReadU32LE();
                    if (io.Eof) throw SharpFFException.InvalidData("truncated cue chunk");
                    io.Skip(16);
                    uint offset = io.ReadU32LE();
                    var c = Chapters.Find(x => x.Id == id);
                    if (c is null) Chapters.Add(c = new() { Id = id });
                    (c.TimeBase, c.Start, c.End) = (new(1, par.SampleRate), offset, FFConst.NoPts);
                }
            }
            if (stop) break;
            // seek to next tag unless we know that we'll run into EOF
            if (io.Length > 0 && next >= io.Length) break;
            next += next < long.MaxValue && (next + _unaligned & 1) != 0 ? 1 : 0;
            try { io.Seek(next); } catch (SharpFFException) { break; }
        }
        if (!gotFmt && !gotXma2) throw SharpFFException.InvalidData("no 'fmt ' or 'XMA2' tag found");
        if (dataOfs < 0) throw SharpFFException.InvalidData("no 'data' tag found");
        io.Seek(dataOfs);

        int ch = par.ChannelLayout.Channels;
        if (dataSize > long.MaxValue >> 3) dataSize = 0;
        if (par.BitRate > 0 && dataSize > 0 && par.SampleRate > 0 && sampleCount > 0 && ch > 1 && sampleCount % ch == 0
            && Math.Abs(8.0 * dataSize * ch * par.SampleRate / sampleCount / par.BitRate - 1.0) < 0.3) sampleCount /= ch;
        if (dataSize > 0 && sampleCount != 0 && ch != 0 && (dataSize << 3) / sampleCount / ch > par.BitsPerCodedSample + 1) sampleCount = 0;
        if (par.CodecId == CodecId.G729 && sampleCount != 0 && dataSize << 3 > sampleCount) sampleCount = 0;
        int bits = AudioUtil.BitsPerSample(par.CodecId);
        if ((sampleCount == 0 || AudioUtil.ExactBitsPerSample(par.CodecId) > 0) && ch != 0 && dataSize != 0 && bits != 0 && _dataEnd <= fileSize)
            sampleCount = (dataSize << 3) / (ch * (long)bits);
        if (sampleCount != 0) st.Duration = sampleCount;

        if (par.CodecId == CodecId.Pcm_s32le && par.BlockAlign == ch * 4 && par.BitsPerCodedSample == 32 && par.ExtraData.Length == 2
            && BinaryPrimitives.ReadUInt16LittleEndian(par.ExtraData) == 1)
        {
            par.CodecId = CodecId.Pcm_f16le;
            par.BitsPerCodedSample = 16;
        }
        else if (par.CodecId == CodecId.Pcm_s24le && par.BlockAlign == ch * 4 && par.BitsPerCodedSample == 24) par.CodecId = CodecId.Pcm_f24le;
        else if (par.CodecId is CodecId.Xma1 or CodecId.Xma2) par.BlockAlign = 2048;
        else if (par.CodecId == CodecId.Adpcm_ms && ch > 2 && par.BlockAlign < int.MaxValue / ch) par.BlockAlign *= ch;
    }

    /// <summary>LIST adtl: chapter titles.</summary>
    private void ReadLabels(long end)
    {
        while (IO.Position < end && !IO.Eof)
        {
            if (IO.ReadU32LE() != Bytes.Tag("labl")) break;
            uint size = IO.ReadU32LE();
            if (size < 5) break;
            int id = (int)IO.ReadU32LE();
            long next = IO.Position + size - 4;
            var b = RiffReader.ReadExtraData(IO, (int)Math.Min(size - 4, 511));
            IO.Seek(next + (next & 1));
            if (Chapters.Find(x => x.Id == id) is { } c) Meta.Set(c.Metadata, "title", RiffReader.CString(b));
        }
    }

    private void ReadXma2(MediaStream st, long size)
    {
        var (io, par) = (IO, st.Par);
        if (size is < 36 or > 1 << 20) throw SharpFFException.InvalidData("invalid XMA2 chunk");
        (par.CodecType, par.CodecId, st.NeedParsing) = (MediaType.Audio, CodecId.Xma2, ParseMode.FullRaw);
        long start = io.Position;
        int version = io.ReadByte();
        if (version is not (3 or 4)) throw SharpFFException.InvalidData("invalid XMA2 version");
        int streams = io.ReadByte(), channels = 0;
        if (size != 32 + (version == 3 ? 0 : 8) + 4 * streams) throw SharpFFException.InvalidData("invalid XMA2 chunk size");
        io.Skip(10);
        par.SampleRate = (int)io.ReadU32BE();
        if (version == 4) io.Skip(8);
        io.Skip(4);
        st.Duration = io.ReadU32BE();
        io.Skip(8);
        for (int i = 0; i < streams; i++)
        {
            channels += io.ReadByte();
            io.Skip(3);
        }
        par.ChannelLayout = ChannelLayout.Unspecified(channels);
        if (channels <= 0 || par.SampleRate <= 0) throw SharpFFException.InvalidData("invalid XMA2 parameters");
        st.SetTimeBase(1, par.SampleRate);
        io.Seek(start);
        par.ExtraData = RiffReader.ReadExtraData(io, (int)size);
    }

    private void ReadBext(long size)
    {
        var io = IO;
        foreach (var (key, len) in new[] { ("description", 256), ("originator", 32), ("originator_reference", 32), ("origination_date", 10), ("origination_time", 8) })
        {
            string s = RiffReader.CString(RiffReader.ReadExtraData(io, len));
            if (s.Length > 0) Meta.Set(Metadata, key, s);
        }
        Meta.Set(Metadata, "time_reference", io.ReadU64LE().ToString());
        if (io.ReadU16LE() >= 1)
        {
            var parts = new ulong[8];
            ulong mask = 0;
            for (int i = 0; i < 8; i++) mask |= parts[i] = io.ReadU64BE();
            if (mask != 0)
            {   // formatting per SMPTE 330M-2004 Annex C: basic (4 words) or extended UMID
                int n = (parts[4] | parts[5] | parts[6] | parts[7]) == 0 ? 4 : 8;
                Meta.Set(Metadata, "umid", "0x" + string.Concat(parts.Take(n).Select(static p => p.ToString("X16"))));
            }
            io.Skip(190);
        }
        else io.Skip(254);
        if (size > 602)
        {
            if (size - 602 > 1024 * 1024) throw SharpFFException.InvalidData("BEXT coding history too large");
            Meta.Set(Metadata, "coding_history", RiffReader.CString(RiffReader.ReadExtraData(io, (int)(size - 602))));
        }
    }

    private void ReadW64Header()
    {
        var io = IO;
        Span<byte> guid = stackalloc byte[16];
        if (io.ReadExact(guid) != 16 || !guid.SequenceEqual(W64Guids.Riff)) throw SharpFFException.InvalidData("not a W64 file");
        if ((long)io.ReadU64LE() < 16 + 8 + 16 + 8 + 16 + 8) throw SharpFFException.InvalidData("invalid W64 size");
        if (io.ReadExact(guid) != 16 || !guid.SequenceEqual(W64Guids.Wave)) throw SharpFFException.InvalidData("could not find wave guid");
        var st = NewStream();
        var par = st.Par;
        long dataOfs = 0;
        while (!io.Eof)
        {
            if (io.ReadExact(guid) != 16) break;
            long size = (long)io.ReadU64LE();
            if (size <= 24 || long.MaxValue - size - 7 < io.Position)
            {
                if (dataOfs != 0) break;
                throw SharpFFException.InvalidData("invalid W64 chunk");
            }
            long aligned = (size + 7) & ~7L;
            if (guid.SequenceEqual(W64Guids.Fmt))
            {
                RiffReader.ReadWavHeader(io, par, size - 24);
                io.Skip(aligned - size);
                if (par.BlockAlign != 0 && par.ChannelLayout.Channels < 512 && par.BitsPerCodedSample < 128)
                    par.BlockAlign = Math.Max(par.BlockAlign, (par.BitsPerCodedSample + 7) / 8 * par.ChannelLayout.Channels);
                st.SetTimeBase(1, par.SampleRate);
            }
            else if (guid.SequenceEqual(W64Guids.Fact))
            {
                long samples = (long)io.ReadU64LE();
                if (samples > 0) st.Duration = samples;
                io.Skip(aligned - 32);
            }
            else if (guid.SequenceEqual(W64Guids.Data))
            {
                dataOfs = io.Position;
                _dataEnd = dataOfs + size - 24;
                if (!io.CanSeek) break;
                io.Skip(size - 24);
            }
            else if (guid.SequenceEqual(W64Guids.SummaryList))
            {
                long end = io.Position + aligned - 24;
                uint count = io.ReadU32LE();
                for (uint i = 0; i < count; i++)
                {
                    if (io.Eof || io.Position > end - 8) break;
                    uint key = io.ReadU32LE(), len = io.ReadU32LE();
                    if (len == uint.MaxValue || io.Length >= 0 && len > io.Length) throw SharpFFException.InvalidData("invalid W64 summary entry");
                    long next = io.Position + len;
                    var sb = new StringBuilder();
                    for (uint n = 0; n + 1 < len && !io.Eof; n += 2)
                    {
                        char c = (char)io.ReadU16LE();
                        if (c == 0) break;
                        sb.Append(c);
                    }
                    io.Seek(next);
                    Meta.Set(Metadata, RiffReader.TagString(key), sb.ToString());
                }
                io.Seek(end);
            }
            else io.Skip(aligned - 24);
        }
        if (dataOfs == 0) throw SharpFFException.InvalidData("no data chunk found");
        if (par.SampleRate == 0 && par.CodecId == CodecId.None) throw SharpFFException.InvalidData("no fmt chunk found");
        RequestPcmProbe(st);
        st.NeedParsing = ParseMode.FullRaw;
        io.Seek(dataOfs);
    }

    /// <summary>handle_stream_probing: 16-bit PCM may really be AC-3, DTS or MPEG audio.</summary>
    private static void RequestPcmProbe(MediaStream st)
    {
        if (st.Par.CodecId != CodecId.Pcm_s16le) return;
        RequestCodecProbe(st, 51);
        st.State.ProbePackets = Math.Min(st.State.ProbePackets, 32);
    }

    /// <summary>Size of the next data chunk; -1 at the end of the file.</summary>
    private long FindData()
    {
        var io = IO;
        if (w64)
        {
            Span<byte> guid = stackalloc byte[16];
            while (!io.Eof)
            {
                if (io.ReadExact(guid) != 16) break;
                long size = (long)io.ReadU64LE();
                if (size is <= 24 or > long.MaxValue - 8) return -1;
                if (guid.SequenceEqual(W64Guids.Data)) return size - 24;
                long skip = ((size + 7) & ~7L) - 24;
                if (skip > long.MaxValue - io.Position) return -1;
                io.Skip(skip);
            }
            return -1;
        }
        if ((io.Position + _unaligned & 1) != 0) io.Skip(1);
        while (!io.Eof)
        {
            long size = NextTag(out uint tag);
            if (tag == Bytes.Tag("data")) return size;
            io.Skip(size + (size & 1));
        }
        return -1;
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (_spdif)
        {
            if (!SpdifDemuxer.Read(IO, pkt, out var id)) return false;
            if (id != Streams[0].Par.CodecId) throw SharpFFException.NotSupported("codec change in IEC 61937");
            if (BitRate == 0) BitRate = 32L * Streams[0].Par.SampleRate; // that of 16 bit stereo PCM
            pkt.StreamIndex = 0;
            return true;
        }
    retry:
        if (_smv is not null && ReadSmv(pkt)) return true;
        long left = _ignoreLength ? int.MaxValue : _dataEnd - IO.Position;
        if (left <= 0)
        {
            left = FindData();
            if (left < 0)
            {
                _audioEof = true;
                if (_smv is not null && !_smvEof) goto retry;
                return false;
            }
            if (long.MaxValue - left < IO.Position) throw SharpFFException.InvalidData("invalid data chunk size");
            _dataEnd = IO.Position + left;
        }
        int size = _maxSize, ba = Streams[0].Par.BlockAlign;
        if (ba > 1) size = Math.Max(size, ba) / ba * ba;
        return ReadChunk(pkt, (int)Math.Min(size, left));
    }

    public override bool Seek(int streamIndex, long ts, SeekFlags flags)
    {
        (_smvEof, _audioEof) = (false, false);
        if (streamIndex != 0 && (_smv is null || streamIndex != _smv.Index)) return false;
        if (_smv is not null) ts = SeekSmv(streamIndex, ts);
        return Streams[0].Par.CodecId is not (CodecId.Mp2 or CodecId.Mp3 or CodecId.Ac3 or CodecId.Dts or CodecId.Xma2) && base.Seek(0, ts, flags);
    }
}
