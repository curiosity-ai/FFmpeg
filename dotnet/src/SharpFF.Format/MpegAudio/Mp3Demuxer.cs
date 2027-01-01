// Port of libavformat/mp3dec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Codec.MpegAudio;
using SharpFF.Util;

namespace SharpFF.Format.MpegAudio;

internal sealed class Mp3Demuxer : Demuxer
{
    private const uint SyncMask = 0xFFFE0CCF; // MP3_MASK
    private const int WrongHeader = -1, SeekFailed = -2, PacketSize = 1024;
    private const uint Xing = 0x58696e67, Info = 0x496e666f, Vbri = 0x56425249;

    private long _fileSize;
    private int _startPad, _endPad;
    private uint _frames, _headerFileSize;
    private bool _isCbr;

    public static int Probe(ReadOnlySpan<byte> d)
    {
        int end = d.Length - 4, start = 0;
        while (start < end && d[start] == 0) start++;
        int maxFrames = 0, firstFrames = 0, last;
        long maxSizes = 0;
        bool wholeUsed = false;
        for (int at = start; at < end; at = last + 1)
        {
            last = at;
            int frames = 0;
            long sizes = 0;
            for (; last < end; frames++)
            {
                uint header = BinaryPrimitives.ReadUInt32BigEndian(d[last..]);
                if (MpaHeader.Decode(header, out var h) != 0) break;
                int available = Math.Min(h.FrameSize, end - last), emulated = 0;
                for (int i = last + 4; i < last + available; i++)
                    if ((BinaryPrimitives.ReadUInt32BigEndian(d[i..]) & SyncMask) == (header & SyncMask)) emulated++;
                if (emulated > 2) break;
                sizes += h.FrameSize;
                if (available < h.FrameSize)
                {
                    frames++;
                    break;
                }
                last += h.FrameSize;
            }
            maxFrames = Math.Max(maxFrames, frames);
            maxSizes = Math.Max(maxSizes, sizes);
            if (at == start)
            {
                firstFrames = frames;
                wholeUsed = last == end + 4;
            }
        }
        if (firstFrames >= 7) return 52;
        if (maxFrames > 200 && d.Length < 2 * maxSizes) return 50;
        if (maxFrames >= 4 && d.Length < 2 * maxSizes) return 25;
        if (start < d.Length && Id3.IsV2(d[start..]) && 2L * Id3.V2TagLength(d[start..]) >= d.Length) return d.Length < 1 << 20 ? 12 : 48;
        if (firstFrames > 1 && wholeUsed) return 5;
        return maxFrames >= 1 && d.Length < 10 * maxSizes ? 1 : 0;
    }

    public override void ReadHeader()
    {
        var extra = Id3.ReadV2(IO, Metadata);
        var st = NewStream();
        st.Par.CodecType = MediaType.Audio;
        st.Par.CodecId = CodecId.Mp3;
        st.NeedParsing = ParseMode.FullRaw;
        st.StartTime = 0;
        st.SetTimeBase(1, 14112000); // lcm of all mp3 sample rates
        long off = IO.Position;
        if (Metadata.Count == 0) Id3.ReadV1(IO, Metadata);
        if (IO.CanSeek) _fileSize = IO.Length;
        if (!ParseVbrTags(st, off)) IO.Seek(off);
        Ogg.ReplayGain.Export(st, Metadata);

        off = IO.Position;
        int i;
        for (i = 0; i < 64 * 1024; i++)
        {
            int size = Check(off + i, out uint header);
            if (size > 0)
            {
                if (Check(off + i + size, out uint header2) >= 0 && (header & SyncMask) == (header2 & SyncMask)) break;
            }
            else if (size == SeekFailed) throw SharpFFException.InvalidData("Failed to find two consecutive MPEG audio frames.");
        }
        if (i == 64 * 1024) i = 0;
        else if (i > 0) Log.Verbose($"Skipping {i} bytes of junk at {off}.");
        IO.Seek(off + i);
        DataOffset = IO.Position;
        foreach (ref var e in st.PacketIndex.Span) e.Pos += off + i; // relative to the end of the Xing and VBRI headers
        Id3.Apply(extra, this, NewStream);
    }

    /// <summary>Frame size at pos, or a negative code.</summary>
    private int Check(long pos, out uint header)
    {
        header = 0;
        if (!IO.TrySkip(pos - IO.Position)) return SeekFailed; // stays where it was, which matters after a failed seek
        Span<byte> b = stackalloc byte[4];
        if (IO.ReadExact(b) < 4) return SeekFailed;
        header = BinaryPrimitives.ReadUInt32BigEndian(b);
        return MpaHeader.Decode(header, out var h) == 0 ? h.FrameSize : WrongHeader;
    }

    private bool ParseVbrTags(MediaStream st, long start)
    {
        uint header = IO.ReadU32BE();
        int ret = MpaHeader.Decode(header, out var c);
        if (ret < 0 || c.Layer != 3) return false;
        int tagSize = ret == 0 ? c.FrameSize : 0, spf = c.Lsf ? 576 : 1152;
        _frameDuration = MathUtil.RescaleQ(spf, new(1, c.SampleRate), st.TimeBase);
        ParseInfoTag(st, start, c, spf);

        // VBRI tag (always 32 bytes after the end of the mpeg audio header)
        IO.Seek(start + 4 + 32);
        if (IO.ReadU32BE() == Vbri && IO.ReadU16BE() == 1)
        {
            IO.Skip(4);
            _headerFileSize = IO.ReadU32BE();
            _frames = IO.ReadU32BE();
        }
        ParseItunesSmpb(st, c, spf);
        Rational rate = new(1, c.SampleRate);
        if (st.State.StartSkipSamples != 0)
        {
            st.Par.InitialPadding = (int)st.State.StartSkipSamples;
            st.StartTime = MathUtil.RescaleQ(st.State.StartSkipSamples, rate, st.TimeBase);
        }
        if (_frames == 0 && _headerFileSize == 0) return false;
        IO.Seek(start + tagSize);
        if (_frames != 0)
        {
            long full = _frames * (long)spf;
            if (st.Duration == FFConst.NoPts) st.Duration = MathUtil.RescaleQ(full - _startPad - _endPad, rate, st.TimeBase);
            if (_headerFileSize != 0 && !_isCbr) st.Par.BitRate = MathUtil.Rescale(_headerFileSize, 8L * c.SampleRate, full);
        }
        return true;
    }

    private long TrailingTagsSize(long end)
    {
        long pos = IO.Position, size = 0;
        if (end > Id3.V1TagSize)
        {
            IO.Seek(end - Id3.V1TagSize);
            if (IO.Peek(3).SequenceEqual("TAG"u8)) size = Id3.V1TagSize;
        }
        size += Math.Max(0, Id3.ApeTagSize(IO, end - size));
        IO.Seek(pos);
        return size;
    }

    private void ParseInfoTag(MediaStream st, long start, in MpaHeader c, int spf)
    {
        long fsize = IO.CanSeek ? Math.Max(0, IO.Length - IO.Position) : 0;
        IO.Skip(c.Lsf ? c.Channels == 1 ? 9 : 17 : c.Channels == 1 ? 17 : 32);
        uint v = IO.ReadU32BE();
        _isCbr = v == Info;
        if (v != Xing && !_isCbr) return;
        v = IO.ReadU32BE();
        if ((v & 1) != 0) _frames = IO.ReadU32BE();
        if ((v & 2) != 0) _headerFileSize = IO.ReadU32BE();
        if (fsize != 0 && _headerFileSize != 0)
        {
            if (fsize > _headerFileSize && fsize - _headerFileSize > _headerFileSize >> 4 && IO.CanSeek)
                fsize -= Math.Min(fsize, TrailingTagsSize(_fileSize));
            long min = Math.Min(fsize, _headerFileSize), delta = Math.Max(fsize, _headerFileSize) - min;
            if (fsize > _headerFileSize && delta > min >> 4)
            {
                _frames = 0;
                Log.Warn("invalid concatenated file detected - using bitrate for duration");
            }
            else if (delta > min >> 4) Log.Warn("filesize and duration do not match (growing file?)");
        }
        if ((v & 4) != 0) ReadToc(st, MathUtil.RescaleQ(_frames, new(spf, c.SampleRate), st.TimeBase));
        if ((v & 8) != 0) IO.ReadU32BE();
        Span<byte> version = stackalloc byte[9];
        IO.ReadExact(version);
        IO.Skip(2); // revision, lowpass
        uint peak = (uint)MathUtil.Rescale(IO.ReadU32BE(), 100000, 1 << 23);
        int track = Gain(IO.ReadU16BE(), 1), album = Gain(IO.ReadU16BE(), 2);
        IO.Skip(2); // flags, bitrate
        v = IO.ReadU24BE();
        if (version[..4].SequenceEqual("LAME"u8) || version[..4].SequenceEqual("Lavf"u8) || version[..4].SequenceEqual("Lavc"u8))
        {
            _startPad = (int)(v >> 12);
            _endPad = (int)(v & 4095);
            var sti = st.State;
            sti.StartSkipSamples = _startPad + MpaHeader.DecoderDelay;
            if (_frames != 0)
            {
                sti.FirstDiscardSample = -_endPad + MpaHeader.DecoderDelay + _frames * (long)spf;
                sti.LastDiscardSample = _frames * (long)spf;
            }
        }
        IO.Skip(10); // misc, gain, preset, length, music crc
        int length = (int)(IO.Position - start);
        IO.Seek(start);
        ushort crc = CrcA001(IO.Peek(length));
        IO.Skip(length);
        if (IO.ReadU16BE() == crc)
        {
            Ogg.ReplayGain.ExportRaw(st, track, peak, album, 0);
            int n = version.IndexOf((byte)0);
            st.Metadata["encoder"] = Encoding.Latin1.GetString(n < 0 ? version : version[..n]);
        }
    }

    /// <summary>One of the two gains of the LAME tag, if it is the wanted kind.</summary>
    private static int Gain(int v, int kind) => v >> 13 != kind ? int.MinValue : (v & 511) * 10000 * ((v & 512) != 0 ? -1 : 1);

    /// <summary>read_xing_toc.</summary>
    private void ReadToc(MediaStream st, long duration)
    {
        bool fill = (UseToc || FastSeek) && duration > 0;
        long size = _headerFileSize;
        if (size == 0 && (size = IO.Length) <= 0)
        {
            Log.Warn("Cannot determine file size, skipping TOC table.");
            (fill, size) = (false, 0);
        }
        for (int i = 0; i < 100; i++)
        {
            byte b = IO.ReadByte();
            if (fill) st.PacketIndex.Add(MathUtil.Rescale(b, size, 256), MathUtil.Rescale(i, duration, 100), 0, 0, IndexFlags.Keyframe);
        }
        _hasToc |= fill;
    }

    private bool _hasToc;
    private bool UseToc => Options.TryGetValue("usetoc", out var v) && v is not ("0" or "false" or "no" or "n" or "off" or "disable" or "disabled");

    /// <summary>AVFMT_FLAG_FAST_SEEK.</summary>
    private bool FastSeek => Options.TryGetValue("fflags", out var f) && f.Contains("fastseek", StringComparison.Ordinal);

    /// <summary>mp3_seek: the table of the Xing tag, or the average bit rate with -fflags fastseek; otherwise the generic index.</summary>
    public override bool Seek(int streamIndex, long ts, SeekFlags flags)
    {
        var st = Streams[0];
        bool fast = FastSeek;
        long size = _headerFileSize;
        if (size <= 0 && IO.Length is var length && length > DataOffset) size = length - DataOffset;
        long target;
        if (_hasToc && (UseToc || fast && !_isCbr))
        {
            Log.Warn("Using MP3 TOC to seek; may be imprecise.");
            int i = st.PacketIndex.Search(ts, flags);
            if (i < 0) return false;
            (target, ts) = (st.PacketIndex[i].Pos, st.PacketIndex[i].Timestamp);
            return Sync(target, flags) >= 0 && Update();
        }
        if (!fast || st.Duration <= 0 || size <= 0) return false;
        if (!_isCbr) Log.Warn("Using scaling to seek VBR MP3; may be imprecise.");
        ts = Math.Clamp(ts, 0, st.Duration);
        target = Sync(MathUtil.Rescale(ts, size, st.Duration) + DataOffset, flags);
        if (target < 0) return false;
        if (_isCbr && _frames != 0 && _headerFileSize > 0) ts = _frameDuration * MathUtil.Rescale(target - DataOffset, _frames, _headerFileSize);
        return Update();

        bool Update()
        {
            UpdateCurDts(st, ts);
            return true;
        }
    }

    private long _frameDuration;

    /// <summary>mp3_sync: goes to the frame near target that starts three valid ones.</summary>
    private long Sync(long target, SeekFlags flags)
    {
        const int window = 4096, valid = 3;
        int dir = (flags & SeekFlags.Backward) != 0 ? -1 : 1, bestScore = 999;
        long best = target;
        IO.Seek(Math.Max(target - window, 0));
        if (!IO.TrySkip(target - IO.Position)) return -1;
        for (int i = 0; i < window; i++)
        {
            long pos = target + (dir > 0 ? i - window / 4 : -i), candidate = -1;
            int score = 999, j;
            if (pos < 0) continue;
            for (j = 0; j < valid; j++)
            {
                int size = Check(pos, out _);
                if (size == WrongHeader) break;
                if (size == SeekFailed)
                {
                    Log.Error($"Could not seek to {pos}.");
                    return -1;
                }
                if ((target - pos) * dir <= 0 && Math.Abs(valid / 2 - j) < score) (candidate, score) = (pos, Math.Abs(valid / 2 - j));
                pos += size;
            }
            if (bestScore <= score || j != valid) continue;
            (best, bestScore) = (candidate, score);
            if (score == 0) break;
        }
        return IO.Seek(best);
    }

    /// <summary>ff_crcA001_update with initial value 0 (CRC-16/ARC).</summary>
    private static ushort CrcA001(ReadOnlySpan<byte> d)
    {
        uint crc = 0;
        foreach (byte b in d)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++) crc = (crc & 1) != 0 ? crc >> 1 ^ 0xA001 : crc >> 1;
        }
        return (ushort)crc;
    }

    /// <summary>mp3_parse_itunes_smpb: gapless information in an iTunSMPB comment.</summary>
    private void ParseItunesSmpb(MediaStream st, in MpaHeader c, int spf)
    {
        const string Key = "comment-iTunSMPB";
        var sti = st.State;
        if (sti.StartSkipSamples != 0) return;
        string? value = null;
        foreach (var (k, v) in Metadata)
            if (k.StartsWith(Key, StringComparison.OrdinalIgnoreCase) && (k.Length == Key.Length || k.Length == Key.Length + 4 && k[Key.Length] == '-'))
            {
                value = v;
                break;
            }
        value ??= Metadata.GetValueOrDefault("iTunSMPB");
        if (value is null || !Id3.ParseSmpb(value, out long priming, out long remainder, out long samples)) return;
        if (priming > 16384 || samples == 0 || _frames != 0 && priming + samples + remainder != _frames * (long)spf) return;
        sti.StartSkipSamples = priming + MpaHeader.DecoderDelay;
        sti.FirstDiscardSample = priming + MpaHeader.DecoderDelay + samples;
        sti.LastDiscardSample = priming + samples + remainder;
        st.Duration = MathUtil.RescaleQ(samples, new(1, c.SampleRate), st.TimeBase);
    }

    public override bool ReadPacket(Packet pkt)
    {
        int size = PacketSize;
        if (_fileSize > Id3.V1TagSize && IO.Position < _fileSize) size = (int)Math.Min(size, _fileSize - IO.Position);
        if (!IO.ReadPacket(pkt, size)) return false;
        pkt.Flags &= ~PacketFlags.Corrupt;
        pkt.StreamIndex = 0;
        return true;
    }

    /// <summary>AVFMT_GENERIC_INDEX.</summary>
    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;
}
