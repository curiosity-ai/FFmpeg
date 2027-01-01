// Port of libavformat/rmdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Real;

/// <summary>What the RealMedia and the IVR demuxer have in common: stream headers and the reassembly of packets.</summary>
public abstract class RealDemuxer : Demuxer
{
    private protected const uint Genr = 'g' | 'e' << 8 | 'n' << 16 | 'r' << 24, Int0 = 'I' | 'n' << 8 | 't' << 16 | '0' << 24, Int4 = 'I' | 'n' << 8 | 't' << 16 | '4' << 24,
        Sipr = 's' | 'i' << 8 | 'p' << 16 | 'r' << 24, Vbrf = 'v' | 'b' << 8 | 'r' << 16 | 'f' << 24, Vbrs = 'v' | 'b' << 8 | 'r' << 16 | 's' << 24;

    private protected sealed class RmStream
    {
        /// <summary>The video frame or interleaved audio block that is being put together.</summary>
        public byte[] Buf = [];
        public bool Assembling;
        public int VideoSize, VideoPos, CurPic = -1, CurSlice, Slices;
        public long PktPos;
        public long AudioTimestamp;
        public int SubPacketCnt, SubPacketSize, SubPacketH, CodedFrameSize, AudioFrameSize;
        public readonly int[] SubPacketLengths = new int[16];
        public uint DeintId;
    }

    private protected int CurrentStream, RemainingLen, AudioStreamNum, AudioPktCnt;

    private protected static RmStream Rms(MediaStream st) => (RmStream)st.Tag!;
    private protected MediaStream NewRmStream()
    {
        var st = NewStream();
        st.Tag = new RmStream();
        return st;
    }

    private string ReadStr8(int bufLen) => IO.ReadStrField(IO.ReadByte(), bufLen);

    private void ReadExtraData(CodecParameters par, uint size)
    {
        if (size >= 1 << 24) throw new SharpFFException(ErrorCode.Failed, $"extradata size {size} too large");
        IO.ReadExtraData(par, (int)size);
    }

    private protected void ReadMetadata(bool wide)
    {
        foreach (string key in Rm.MetadataKeys)
        {
            uint len = wide ? IO.ReadU16BE() : IO.ReadByte();
            if (len > 0) Meta.Set(Metadata, key, IO.ReadStrField(len, 1024));
        }
    }

    /// <summary>rm_read_audio_stream_info.</summary>
    private protected void ReadAudioInfo(MediaStream st, bool readAll)
    {
        var (par, ast) = (st.Par, Rms(st));
        int version = IO.ReadU16BE();
        if (version == 3)
        {
            int headerSize = IO.ReadU16BE();
            long start = IO.Position;
            IO.Skip(8);
            uint perMinute = IO.ReadU16BE();
            IO.Skip(4);
            ReadMetadata(false);
            if (start + headerSize >= IO.Position + 2)
            {
                IO.ReadByte();
                ReadStr8(256);
            }
            if (start + headerSize > IO.Position) IO.Skip(headerSize + start - IO.Position);
            if (perMinute != 0) par.BitRate = 8L * perMinute / 60;
            (par.SampleRate, par.ChannelLayout, par.CodecType, par.CodecId) = (8000, ChannelLayout.Mono, MediaType.Audio, CodecId.Ra_144);
            ast.DeintId = Int0;
            return;
        }
        IO.Skip(16);
        int flavor = IO.ReadU16BE();
        ast.CodedFrameSize = (int)IO.ReadU32BE();
        if (ast.CodedFrameSize < 0) throw SharpFFException.InvalidData("negative coded frame size");
        IO.ReadU32BE();
        uint bytesPerMinute = IO.ReadU32BE();
        if (version == 4 && bytesPerMinute != 0) par.BitRate = 8L * bytesPerMinute / 60;
        IO.ReadU32BE();
        int h = ast.SubPacketH = IO.ReadU16BE();
        par.BlockAlign = IO.ReadU16BE();
        ast.SubPacketSize = IO.ReadU16BE();
        IO.Skip(version == 5 ? 8 : 2);
        par.SampleRate = IO.ReadU16BE();
        IO.ReadU32BE();
        par.ChannelLayout = ChannelLayout.Unspecified(IO.ReadU16BE());
        Span<byte> tag = stackalloc byte[4];
        if (version == 5)
        {
            ast.DeintId = IO.ReadU32LE();
            if (IO.ReadExact(tag) != 4) throw SharpFFException.InvalidData("truncated audio header");
            par.CodecTag = BinaryPrimitives.ReadUInt32LittleEndian(tag);
        }
        else
        {
            // both strings go to the same buffer in C, so a short one keeps bytes of the one before
            tag.Clear();
            ReadTag8(tag);
            ast.DeintId = BinaryPrimitives.ReadUInt32LittleEndian(tag);
            ReadTag8(tag);
            par.CodecTag = BinaryPrimitives.ReadUInt32LittleEndian(tag);
        }
        par.CodecType = MediaType.Audio;
        par.CodecId = RiffTags.GetId(Rm.Tags, par.CodecTag);
        switch (par.CodecId)
        {
            case CodecId.Ac3: st.NeedParsing = ParseMode.Full; break;
            case CodecId.Ra_288:
                par.ExtraData = [];
                (ast.AudioFrameSize, par.BlockAlign) = (par.BlockAlign, ast.CodedFrameSize);
                break;
            case CodecId.Cook or CodecId.Atrac3 or CodecId.Sipr:
            {
                if (par.CodecId == CodecId.Cook) st.NeedParsing = ParseMode.Headers;
                uint length = 0;
                if (!readAll)
                {
                    IO.Skip(version == 5 ? 4 : 3);
                    length = IO.ReadU32BE();
                }
                ast.AudioFrameSize = par.BlockAlign;
                if (par.CodecId == CodecId.Sipr)
                {
                    if (flavor > 3) throw new SharpFFException(ErrorCode.Failed, $"bad SIPR file flavor {flavor}");
                    par.BlockAlign = Rm.SiprSubPacketSize[flavor];
                    st.NeedParsing = ParseMode.FullRaw;
                }
                else
                {
                    if (ast.SubPacketSize <= 0) throw new SharpFFException(ErrorCode.Failed, "sub_packet_size is invalid");
                    par.BlockAlign = ast.SubPacketSize;
                }
                ReadExtraData(par, length);
                break;
            }
            case CodecId.Aac:
            {
                IO.Skip(version == 5 ? 4 : 3);
                uint length = IO.ReadU32BE();
                if (length < 1) break;
                IO.ReadByte();
                ReadExtraData(par, length - 1);
                break;
            }
        }
        switch (ast.DeintId)
        {
            case Int4:
                if (ast.CodedFrameSize > ast.AudioFrameSize || h <= 1 || (long)ast.CodedFrameSize * h != 2L * ast.AudioFrameSize) throw SharpFFException.InvalidData("invalid Int4 interleaving");
                break;
            case Genr:
                if (ast.SubPacketSize <= 0 || ast.SubPacketSize > ast.AudioFrameSize || ast.AudioFrameSize % ast.SubPacketSize != 0) throw SharpFFException.InvalidData("invalid genr interleaving");
                break;
            case Sipr or Int0 or Vbrs or Vbrf: break;
            default: throw SharpFFException.InvalidData($"Unknown interleaver {ast.DeintId:X}");
        }
        if (ast.DeintId is Int4 or Genr or Sipr)
        {
            long size = (long)ast.AudioFrameSize * h;
            if (par.BlockAlign <= 0 || size > int.MaxValue || size < par.BlockAlign) throw SharpFFException.InvalidData("invalid audio block size");
            // a damaged header can ask for 2 GiB; a block that is much larger than the file is never completed
            ast.Buf = IO.Length >= 0 && size > IO.Length + (1 << 26) ? [] : new byte[size];
        }
        if (readAll)
        {
            IO.Skip(3);
            ReadMetadata(false);
        }
    }

    private void ReadTag8(Span<byte> tag)
    {
        int len = IO.ReadByte(), i = 0, n = 0;
        while (i < len)
        {
            byte b = IO.ReadByte();
            i++;
            if (n < 4) tag[n] = b;
            n++;
            if (b == 0) break;
        }
        if (n < 4 && (n == 0 || tag[n - 1] != 0)) tag[n] = 0;
        if (i > 0) IO.Skip(len - i);
    }

    /// <summary>ff_rm_read_mdpr_codecdata.</summary>
    private protected void ReadCodecData(MediaStream st, uint size, string? mime)
    {
        var par = st.Par;
        if (size > int.MaxValue) throw SharpFFException.InvalidData("invalid codec data size");
        if (size == 0) return;
        if (par.CodecType is not (MediaType.Unknown or MediaType.Data)) throw SharpFFException.InvalidData("second codec data of a stream");
        st.SetTimeBase(1, 1000);
        long pos = IO.Position;
        uint v = IO.ReadU32BE();
        if (v == 0x2E7261FD)
        {
            try { ReadAudioInfo(st, false); }
            catch (SharpFFException e) when (e.Code != ErrorCode.Failed) { throw new SharpFFException(ErrorCode.Failed, e.Message, e); } // C: return -1
        }
        else if (v == 0x4C53443A) // LSD:
        {
            IO.Skip(-4);
            ReadExtraData(par, size);
            par.CodecType = MediaType.Audio;
            par.CodecTag = par.ExtraData.Length >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(par.ExtraData) : 0;
            par.CodecId = RiffTags.GetId(Rm.Tags, par.CodecTag);
        }
        else if (mime == "logical-fileinfo")
        {
            Streams.Remove(st);
            ReadFileInfo();
        }
        else ReadVideoInfo(st, size, pos);
        long used = IO.Position - pos;
        if (size >= used) IO.Skip(size - used);
    }

    private void ReadFileInfo()
    {
        if (IO.ReadU16BE() != 0) return;
        IO.Skip(6 * IO.ReadU16BE());
        IO.Skip(2 * IO.ReadU16BE());
        int count = IO.ReadU16BE();
        for (int i = 0; i < count && !IO.Eof; i++)
        {
            IO.ReadU32BE();
            if (IO.ReadU16BE() != 0) return;
            string name = ReadStr8(128);
            if (IO.ReadU32BE() == 2) Meta.Set(Metadata, name, IO.ReadStrField(IO.ReadU16BE(), 128));
            else IO.Skip(IO.ReadU16BE());
        }
    }

    private void ReadVideoInfo(MediaStream st, uint size, long pos)
    {
        var par = st.Par;
        if (IO.ReadU32LE() != 0x4F444956) return; // VIDO
        par.CodecTag = IO.ReadU32LE();
        par.CodecId = RiffTags.GetId(Rm.Tags, par.CodecTag);
        if (par.CodecId == CodecId.None) return;
        par.Width = IO.ReadU16BE();
        par.Height = IO.ReadU16BE();
        IO.Skip(6);
        par.CodecType = MediaType.Video;
        st.NeedParsing = ParseMode.Timestamps;
        int fps = (int)IO.ReadU32BE();
        ReadExtraData(par, (uint)(size - (IO.Position - pos)));
        if (fps > 0) st.AvgFrameRate = st.RealFrameRate = Rational.Reduce(0x10000, fps, (1 << 30) - 1) is var r ? new(r.Den, r.Num) : default;
    }

    /// <summary>rm_read_multi: one logical stream with a header per bit rate.</summary>
    private protected void ReadMulti(MediaStream st)
    {
        IO.Skip(2 * IO.ReadU16BE());
        int count = IO.ReadU16BE();
        for (int i = 0; i < count; i++)
        {
            var st2 = st;
            if (i > 0)
            {
                st2 = NewRmStream();
                st2.Id = st.Id + (i << 16);
                (st2.Par.BitRate, st2.StartTime, st2.Duration, st2.Par.CodecType) = (st.Par.BitRate, st.StartTime, st.Duration, MediaType.Data);
            }
            ReadCodecData(st2, IO.ReadU32BE(), null);
        }
    }

    // ---------------------------------------------------------------- packets

    private int GetNum(ref int len)
    {
        int n = IO.ReadU16BE() & 0x7FFF;
        len -= 2;
        if (n >= 0x4000) return n - 0x4000;
        len -= 2;
        return n << 16 | IO.ReadU16BE();
    }

    private void ReadFull(Span<byte> dst)
    {
        int n = IO.ReadExact(dst);
        dst[n..].Clear();
    }

    /// <summary>rm_assemble_video_frame: true when pkt has a frame.</summary>
    private bool AssembleVideo(RmStream vst, Packet pkt, int len, ref int pseq, ref long timestamp)
    {
        int seq = 0, pic = 0, len2 = 0, pos = 0, hdr = IO.ReadByte();
        len--;
        int type = hdr >> 6;
        if (type != 3)
        {
            seq = IO.ReadByte();
            len--;
        }
        if (type != 1)
        {
            len2 = GetNum(ref len);
            pos = GetNum(ref len);
            pic = IO.ReadByte();
            len--;
        }
        if (len < 0) return false;
        RemainingLen = len;
        if ((type & 1) != 0) // a whole frame
        {
            if (type == 3)
            {
                len = len2;
                timestamp = pos;
            }
            if (RemainingLen < len) return false;
            RemainingLen -= len;
            if (IO.Remaining(len) < len) throw SharpFFException.InvalidData("truncated video frame");
            var d = pkt.Alloc(len + 9);
            d[0] = 0;
            BinaryPrimitives.WriteInt32LittleEndian(d[1..], 1);
            BinaryPrimitives.WriteInt32LittleEndian(d[5..], 0);
            if (IO.ReadExact(d[9..]) != len) throw SharpFFException.InvalidData("truncated video frame");
            return true;
        }
        pseq = seq;
        if ((seq & 0x7F) == 1 || vst.CurPic != pic)
        {
            if (len2 > IO.Limit(len2)) throw SharpFFException.InvalidData($"Impossibly sized packet {len2}");
            vst.Slices = ((hdr & 0x3F) << 1) + 1;
            vst.VideoSize = len2 + 8 * vst.Slices + 1;
            if (vst.Buf.Length < vst.VideoSize) vst.Buf = new byte[Math.Max(vst.VideoSize, vst.Buf.Length * 2)];
            vst.Assembling = true;
            vst.VideoPos = 8 * vst.Slices + 1;
            vst.CurSlice = 0;
            vst.CurPic = pic;
            vst.PktPos = IO.Position;
        }
        if (type == 2) len = Math.Min(len, pos);
        if (++vst.CurSlice > vst.Slices) return false;
        if (!vst.Assembling) throw SharpFFException.InvalidData("slice without a frame");
        var b = vst.Buf.AsSpan(0, vst.VideoSize);
        BinaryPrimitives.WriteInt32LittleEndian(b[(8 * vst.CurSlice - 7)..], 1);
        BinaryPrimitives.WriteInt32LittleEndian(b[(8 * vst.CurSlice - 3)..], vst.VideoPos - 8 * vst.Slices - 1);
        if (vst.VideoPos + (long)len > vst.VideoSize) return false;
        if (IO.ReadExact(b.Slice(vst.VideoPos, len)) != len) throw SharpFFException.InvalidData("truncated video frame");
        vst.VideoPos += len;
        RemainingLen -= len;
        if (type != 2 && vst.VideoPos != vst.VideoSize) return false;
        // the table was sized for the announced number of slices
        b[0] = (byte)(vst.CurSlice - 1);
        int head = 1 + 8 * vst.CurSlice, first = 1 + 8 * vst.Slices;
        var dst = pkt.Alloc(head + vst.VideoPos - first);
        b[..head].CopyTo(dst);
        b[first..vst.VideoPos].CopyTo(dst[head..]);
        pkt.Position = vst.PktPos;
        vst.Slices = 0;
        vst.Assembling = false;
        return true;
    }

    private protected enum Parsed { Packet, Nothing, Cached, End }

    /// <summary>ff_rm_parse_packet.</summary>
    private protected Parsed ParsePacket(MediaStream st, int len, Packet pkt, ref int seq, int flags, long timestamp)
    {
        var ast = Rms(st);
        if (st.Par.CodecType == MediaType.Video)
        {
            CurrentStream = st.Id;
            if (!AssembleVideo(ast, pkt, len, ref seq, ref timestamp)) return Parsed.Nothing;
        }
        else if (st.Par.CodecType == MediaType.Audio && ast.DeintId is Genr or Int4 or Sipr)
        {
            int sps = ast.SubPacketSize, cfs = ast.CodedFrameSize, h = ast.SubPacketH, w = ast.AudioFrameSize;
            if ((flags & 2) != 0) ast.SubPacketCnt = 0;
            int y = ast.SubPacketCnt;
            if (y == 0) ast.AudioTimestamp = timestamp;
            if (ast.Buf.Length == 0) return Parsed.End; // larger than the file
            var b = ast.Buf.AsSpan();
            if (ast.DeintId == Int4) for (int x = 0; x < h / 2; x++) ReadFull(b.Slice(x * 2 * w + y * cfs, cfs));
            else if (ast.DeintId == Genr) for (int x = 0; x < w / sps; x++) ReadFull(b.Slice(sps * (h * x + (h + 1) / 2 * (y & 1) + (y >> 1)), sps));
            else ReadFull(b.Slice(y * w, w));
            if (++ast.SubPacketCnt < h) return Parsed.Nothing;
            if (ast.DeintId == Sipr) Rm.ReorderSipr(b, h, w);
            ast.SubPacketCnt = 0;
            AudioStreamNum = st.Index;
            AudioPktCnt = (int)((long)h * w / st.Par.BlockAlign);
        }
        else if (st.Par.CodecType == MediaType.Audio && ast.DeintId is Vbrf or Vbrs)
        {
            AudioStreamNum = st.Index;
            ast.SubPacketCnt = (IO.ReadU16BE() & 0xf0) >> 4;
            if (ast.SubPacketCnt == 0) return Parsed.Nothing;
            for (int x = 0; x < ast.SubPacketCnt; x++) ast.SubPacketLengths[x] = IO.ReadU16BE();
            AudioPktCnt = ast.SubPacketCnt;
            ast.AudioTimestamp = timestamp;
        }
        else
        {
            if (!IO.ReadPacket(pkt, len)) return Parsed.End;
            if (st.Par.CodecId == CodecId.Ac3)
            {
                var d = pkt.Data;
                for (int i = 0; i + 1 < d.Length; i += 2) (d[i], d[i + 1]) = (d[i + 1], d[i]);
            }
        }
        pkt.StreamIndex = st.Index;
        pkt.Pts = timestamp;
        if ((flags & 2) != 0) pkt.Flags |= PacketFlags.Key;
        return st.Par.CodecType == MediaType.Audio && AudioPktCnt > 0 ? Parsed.Cached : Parsed.Packet;
    }

    /// <summary>ff_rm_retrieve_cache.</summary>
    private protected bool RetrieveCache(MediaStream st, Packet pkt)
    {
        var ast = Rms(st);
        pkt.Flags = 0;
        if (ast.DeintId is Vbrf or Vbrs)
        {
            if (!IO.ReadPacket(pkt, ast.SubPacketLengths[ast.SubPacketCnt - AudioPktCnt])) return false;
        }
        else
        {
            int ba = st.Par.BlockAlign;
            ast.Buf.AsSpan(ba * (ast.Buf.Length / ba - AudioPktCnt), ba).CopyTo(pkt.Alloc(ba));
            pkt.Position = -1;
        }
        AudioPktCnt--;
        pkt.Pts = ast.AudioTimestamp;
        ast.AudioTimestamp = FFConst.NoPts;
        pkt.Flags = pkt.Pts != FFConst.NoPts ? PacketFlags.Key : 0;
        pkt.StreamIndex = st.Index;
        return true;
    }
}

public sealed class RmDemuxer : RealDemuxer
{
    private bool _old;

    public static int Probe(ReadOnlySpan<byte> d) =>
        d.StartsWith(".RMF\0\0"u8) || d.StartsWith(".RMP\0\0"u8) || d.Length >= 4 && d.StartsWith(".ra"u8) && d[3] == 0xfd ? 100 : 0;

    private void ReadIndex()
    {
        uint next;
        do
        {
            if (IO.ReadU32LE() != Rm.Tag("INDX") || IO.ReadU32BE() < 20) return;
            int ver = IO.ReadU16BE();
            if (ver is not (0 or 2)) return;
            uint count = IO.ReadU32BE();
            int id = IO.ReadU16BE();
            next = IO.ReadU32BE();
            if (ver == 2) IO.Skip(4);
            var st = Streams.Find(s => s.Id == id);
            if (st is not null && (IO.Length - IO.Position) / 14 >= count)
                for (uint n = 0; n < count; n++)
                {
                    if (IO.Eof) return;
                    IO.Skip(2);
                    uint pts = IO.ReadU32BE();
                    long pos = ver == 0 ? IO.ReadU32BE() : (long)IO.ReadU64BE();
                    IO.Skip(4);
                    AddIndexEntry(st, pos, pts, 0, 0, IndexFlags.Keyframe);
                }
            if (next == 0) return;
            if (IO.Position >= next) return; // only forward, so a loop cannot happen
            IO.Seek(next);
        }
        while (true);
    }

    public override void ReadHeader()
    {
        uint tag = IO.ReadU32LE();
        if (tag == (0xfd000000 | '.' | 'r' << 8 | 'a' << 16))
        {
            _old = true;
            ReadAudioInfo(NewRmStream(), true);
            return;
        }
        if (tag != Rm.Tag(".RMF") && tag != Rm.Tag(".RMP")) throw SharpFFException.InvalidData("not a RealMedia file");
        int size = (int)IO.ReadU32BE(), ver;
        if (size < 0) throw SharpFFException.InvalidData("invalid header size");
        IO.Skip(size - 8);
        uint dataOffset = 0;
        ulong index = 0;
        int flags = 0;
        while (true)
        {
            if (IO.Eof) throw SharpFFException.InvalidData("no data chunk");
            tag = IO.ReadU32LE();
            size = (int)IO.ReadU32BE();
            ver = IO.ReadU16BE();
            if (size < 10 && tag != Rm.Tag("DATA") || ver is not (0 or 2)) throw SharpFFException.InvalidData("invalid chunk");
            if (tag == Rm.Tag("DATA")) break;
            if (tag == Rm.Tag("PROP"))
            {
                IO.Skip(20);
                Duration = MathUtil.Rescale(IO.ReadU32BE(), 1000000, 1000);
                IO.ReadU32BE();
                index = ver == 0 ? IO.ReadU32BE() : IO.ReadU64BE();
                dataOffset = IO.ReadU32BE();
                IO.ReadU16BE();
                flags = IO.ReadU16BE();
            }
            else if (tag == Rm.Tag("CONT")) ReadMetadata(true);
            else if (tag == Rm.Tag("MDPR")) ReadMediaProperties();
            else IO.Skip(size - 10);
        }
        _ = flags; // only tells how many packets a live stream has
        IO.ReadU32BE();
        if (ver == 2) IO.Skip(12);
        IO.ReadU32BE();
        int head = ver == 0 ? 18 : 30;
        if (dataOffset == 0) dataOffset = (uint)(IO.Position - head);
        if (index == 0 || !IO.CanSeek || (FormatFlags & FormatFlags.IgnoreIndex) != 0 || (long)index < 0) return;
        IO.Seek((long)index);
        ReadIndex();
        IO.Seek((long)dataOffset + head);
    }

    private void ReadMediaProperties()
    {
        var st = NewRmStream();
        st.Id = IO.ReadU16BE();
        IO.ReadU32BE();
        st.Par.BitRate = IO.ReadU32BE();
        IO.Skip(8);
        st.StartTime = IO.ReadU32BE();
        IO.ReadU32BE();
        st.Duration = IO.ReadU32BE();
        if (st.Duration > 0) Duration = FFConst.NoPts;
        IO.ReadStrField(IO.ReadByte(), 128);
        string mime = IO.ReadStrField(IO.ReadByte(), 128);
        st.Par.CodecType = MediaType.Data;
        uint size = IO.ReadU32BE();
        long pos = IO.Position;
        if (IO.ReadU32BE() == 0x4D4C5449) // MLTI
        {
            ReadMulti(st);
            IO.Seek(pos + size);
        }
        else
        {
            IO.Skip(-4);
            ReadCodecData(st, size, mime);
        }
    }

    /// <summary>rm_sync: the next packet header; null at the end of the file.</summary>
    private MediaStream? Sync(out int len, out long timestamp, out int flags, out long pos)
    {
        uint state = uint.MaxValue;
        (len, timestamp, flags, pos) = (-1, FFConst.NoPts, 0, 0);
        while (!IO.Eof)
        {
            int num, multi = 0;
            pos = IO.Position - 3;
            if (RemainingLen > 0) (num, len, timestamp, flags) = (CurrentStream, RemainingLen, FFConst.NoPts, 0);
            else
            {
                state = (state << 8) + IO.ReadByte();
                if (state == 0x494E4458) // INDX
                {
                    len = (int)IO.ReadU32BE();
                    int ver = IO.ReadU16BE();
                    if (ver is not (0 or 2)) throw SharpFFException.InvalidData("invalid index chunk");
                    int count = (int)IO.ReadU32BE();
                    long expected = ver == 0 ? 20 + count * 14L : 24 + count * 18L;
                    if (len == 20 && expected <= int.MaxValue) len = (int)expected;
                    if (len < 14) continue;
                    IO.Skip(len - 14);
                    RemainingLen = 0;
                    continue;
                }
                if (state > 0xFFFF || state <= 12) continue;
                len = (int)state - 12;
                state = uint.MaxValue;
                num = IO.ReadU16BE();
                timestamp = IO.ReadU32BE();
                multi = Math.Max((IO.ReadByte() >> 1) - 1, 0) << 16;
                flags = IO.ReadByte();
            }
            foreach (var st in Streams) if (multi + num == st.Id) return st;
            IO.Skip(len);
            RemainingLen = 0;
        }
        len = -1;
        return null;
    }

    public override bool ReadPacket(Packet pkt)
    {
        int seq = 1;
        while (true)
        {
            MediaStream? st;
            int flags = 0;
            if (AudioPktCnt > 0)
            {
                st = Streams[AudioStreamNum];
                if (!RetrieveCache(st, pkt)) return false;
            }
            else
            {
                long timestamp = FFConst.NoPts, pos;
                int len;
                if (_old)
                {
                    st = Streams[0];
                    var ast = Rms(st);
                    long l = ast.AudioFrameSize == 0 ? 1000 : ast.CodedFrameSize * (long)ast.SubPacketH / 2;
                    if (l > int.MaxValue) throw SharpFFException.InvalidData("invalid audio block size");
                    len = (int)l;
                    flags = seq++ == 1 ? 2 : 0;
                    pos = IO.Position;
                }
                else st = Sync(out len, out timestamp, out flags, out pos);
                if (IO.Eof) return false;
                if (len <= 0 || st is null) throw SharpFFException.InvalidData("invalid packet size");
                var res = ParsePacket(st, len, pkt, ref seq, flags, timestamp);
                if (res == Parsed.End) return false;
                if ((flags & 2) != 0 && (seq & 0x7F) == 1) AddIndexEntry(st, pos, timestamp, 0, 0, IndexFlags.Keyframe);
                if (res != Parsed.Packet) continue;
            }
            if (!st.Discard && (st.DiscardLevel < 32 || (flags & 2) != 0)) return true;
            pkt.Unref();
        }
    }

    protected override bool HasReadTimestamp => true;

    protected override long ReadTimestamp(int streamIndex, ref long pos, long limit)
    {
        if (_old) return FFConst.NoPts;
        IO.Seek(pos);
        RemainingLen = 0;
        while (true)
        {
            if (Sync(out int len, out long dts, out int flags, out long at) is not { } st) return FFConst.NoPts;
            int seq = 1;
            if (st.Par.CodecType == MediaType.Video)
            {
                int h = IO.ReadByte();
                len--;
                if ((h & 0x40) == 0)
                {
                    seq = IO.ReadByte();
                    len--;
                }
            }
            if ((flags & 2) != 0 && (seq & 0x7F) == 1)
            {
                AddIndexEntry(st, at, dts, 0, 0, IndexFlags.Keyframe);
                if (st.Index == streamIndex)
                {
                    pos = at;
                    return dts;
                }
            }
            IO.Skip(len);
        }
    }

    public override bool Seek(int streamIndex, long ts, SeekFlags flags)
    {
        if (!SeekBinary(streamIndex, ts, flags)) return false;
        AudioPktCnt = 0;
        foreach (var st in Streams)
            if (st.Par.CodecType == MediaType.Audio) (Rms(st).SubPacketCnt, Rms(st).AudioTimestamp) = (0, FFConst.NoPts);
        return true;
    }
}

/// <summary>Internet Video Recording.</summary>
public sealed class IvrDemuxer : RealDemuxer
{
    private bool _end;

    public static int Probe(ReadOnlySpan<byte> d) => d.StartsWith(".R1M\0\x01\x01"u8) || d.StartsWith(".REC"u8) ? 100 : 0;

    private static SharpFFException Bad => SharpFFException.InvalidData("invalid IVR header");

    /// <summary>One property; opaque data and the integers go to the caller.</summary>
    private void ReadProperties(Action<uint>? opaque, Action<Func<string, bool>, uint> number)
    {
        uint count = IO.ReadU32BE();
        for (uint i = 0; i < count; i++)
        {
            if (IO.Eof) throw Bad;
            int type = IO.ReadByte();
            uint keyLen = IO.ReadU32BE();
            IO.ReadStr(keyLen, 256, out string key);
            bool Is(string name) => key == name[..(int)Math.Min(keyLen, name.Length)]; // strncmp
            uint len = IO.ReadU32BE();
            if (type == 5) IO.ReadStr(len, 256, out _);
            else if (type == 4 && opaque is not null && Is("OpaqueData")) opaque(len);
            else if (type == 4)
            {
                for (uint j = 0; j < len; j++)
                {
                    if (IO.Eof) throw Bad;
                    IO.ReadByte();
                }
            }
            else if (len == 4 && type == 3) number(Is, IO.ReadU32BE());
            else IO.Skip(len);
        }
    }

    public override void ReadHeader()
    {
        long pos = IO.Position;
        uint tag = IO.ReadU32LE();
        if (tag == Rm.Tag(".R1M"))
        {
            if (IO.ReadU16BE() != 1 || IO.ReadByte() != 1) throw Bad;
            IO.Skip(IO.ReadU32BE());
            IO.Skip(5);
            long offset = 0, next = (long)IO.ReadU64BE();
            while (!IO.Eof && next != 0)
            {
                offset = next;
                next = (long)IO.ReadU64BE();
            }
            if (offset <= 0) throw Bad;
            IO.Seek(offset);
            if (IO.ReadByte() != 1) throw Bad;
            IO.Skip(IO.ReadU32BE());
            if (IO.ReadByte() != 2) throw Bad;
            IO.Skip(16);
            pos = IO.Position;
            tag = IO.ReadU32LE();
        }
        if (tag != Rm.Tag(".REC") || IO.ReadByte() != 0) throw Bad;
        int streams = 0;
        ReadProperties(null, (name, value) => { if (name("StreamCount")) streams = (int)value; });
        for (int n = 0; n < streams; n++)
        {
            var st = NewRmStream();
            if (IO.ReadByte() != 1) throw Bad;
            ReadProperties(len =>
            {
                uint v = IO.ReadU32BE();
                if (v == 0x4D4C5449)
                {
                    ReadMulti(st);
                    return;
                }
                if (IO.Eof) throw Bad;
                IO.Skip(-4);
                ReadCodecData(st, len, null);
            }, (name, value) => { if (name("Duration")) st.Duration = value; });
        }
        if (IO.ReadByte() != 6) throw Bad;
        IO.Skip(12);
        IO.Seek((long)IO.ReadU64BE() + pos);
        if (IO.ReadByte() != 8) throw Bad;
        IO.Skip(8);
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (IO.Eof || _end) return false;
        long pos = IO.Position;
        while (true)
        {
            if (AudioPktCnt > 0) return RetrieveCache(Streams[AudioStreamNum], pkt);
            if (RemainingLen != 0)
            {
                IO.Skip(RemainingLen);
                RemainingLen = 0;
            }
            if (IO.Eof) return false;
            int opcode = IO.ReadByte();
            if (opcode == 2)
            {
                int seq = 1;
                long pts = IO.ReadU32BE();
                int index = IO.ReadU16BE();
                if (index >= Streams.Count) throw SharpFFException.InvalidData("invalid stream index");
                IO.Skip(4);
                uint size = IO.ReadU32BE();
                IO.Skip(4);
                if (size is < 1 or > int.MaxValue / 4) throw SharpFFException.InvalidData($"size {size} is invalid");
                var res = ParsePacket(Streams[index], (int)size, pkt, ref seq, 0, pts);
                if (res == Parsed.End) return false;
                if (res != Parsed.Packet) continue;
                (pkt.Position, pkt.Pts, pkt.StreamIndex) = (pos, pts, index);
                return true;
            }
            if (opcode != 7) throw IO.Eof ? SharpFFException.InvalidData("truncated file") : SharpFFException.InvalidData($"Unsupported opcode={opcode}");
            if (IO.ReadU64BE() == 0) _end = true;
            return false;
        }
    }
}
