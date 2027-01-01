// Port of libavformat/aiffdec.c and aiffenc.c (LGPL-2.1-or-later).
// Not ported: replaygain side data, writing of ID3 tags (-write_id3v2 1) and cover pictures.
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Format.Core;
using SharpFF.Format.Mov;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Wav;

public sealed class AiffDemuxer : PcmDemuxerBase
{
    private const uint AiffCVersion1 = 0xA2805140;
    private long _dataEnd;
    private int _blockDuration;

    public static int Probe(ReadOnlySpan<byte> b) =>
        b.Length >= 12 && b[..4].SequenceEqual("FORM"u8) && BinaryPrimitives.ReadUInt32BigEndian(b[4..]) >= 4 && (b.Slice(8, 4).SequenceEqual("AIFF"u8) || b.Slice(8, 4).SequenceEqual("AIFC"u8)) ? 100 : 0;

    private long GetTag(out uint tag)
    {
        if (IO.Eof) throw SharpFFException.InvalidData("truncated AIFF header");
        tag = IO.ReadU32LE();
        return IO.ReadU32BE();
    }

    private static CodecId IdForBits(int bps) => bps switch { <= 8 => CodecId.Pcm_s8, <= 16 => CodecId.Pcm_s16be, <= 24 => CodecId.Pcm_s24be, <= 32 => CodecId.Pcm_s32be, _ => CodecId.None };

    private void ReadMeta(string key, long size) => Meta.Set(Metadata, key, RiffReader.CString(AudioFileTags.ReadChunk(IO, size)));

    /// <summary>get_aiff_header: the COMM chunk; returns the number of sound data frames.</summary>
    private int ReadCommon(long size, uint version)
    {
        var (io, par) = (IO, Streams[0].Par);
        size += size & 1;
        par.CodecType = MediaType.Audio;
        int channels = io.ReadU16BE();
        if (par.ChannelLayout.Channels != 0 && par.ChannelLayout.Channels != channels) throw SharpFFException.InvalidData("inconsistent channel count");
        if (par.ChannelLayout.Channels == 0) par.ChannelLayout = ChannelLayout.Unspecified(channels);
        int frames = (int)io.ReadU32BE();
        par.BitsPerCodedSample = io.ReadU16BE();
        int exp = io.ReadU16BE() - 16383 - 63;
        ulong val = io.ReadU64BE();
        if (exp is < -63 or > 63) throw SharpFFException.InvalidData($"exp {exp} is out of range");
        int rate = unchecked((int)(exp >= 0 ? val << exp : (val + (1UL << (-exp - 1))) >> -exp));
        if (rate <= 0) throw SharpFFException.InvalidData("invalid sample rate");
        par.SampleRate = rate;
        if (size < 18) throw SharpFFException.InvalidData("COMM chunk too short");
        size -= 18;
        if (size < 4) version = 0;
        else if (version == AiffCVersion1)
        {
            par.CodecTag = io.ReadU32LE();
            par.CodecId = RiffTags.GetId(AudioFileTags.Aiff, par.CodecTag);
            if (par.CodecId == CodecId.None) Log.Warn($"unknown or unsupported codec tag: {par.CodecTag:x}");
            size -= 4;
        }

        if (version != AiffCVersion1 || par.CodecId == CodecId.Pcm_s16be)
        {
            par.CodecId = IdForBits(par.BitsPerCodedSample);
            par.BitsPerCodedSample = AudioUtil.BitsPerSample(par.CodecId);
            _blockDuration = 1;
        }
        else
        {
            switch (par.CodecId)
            {
                case CodecId.Adpcm_ima_qt: par.BlockAlign = 34 * channels; break;
                case CodecId.Mace3: par.BlockAlign = 2 * channels; break;
                case CodecId.Adpcm_g726le or CodecId.Adpcm_ima_ws or CodecId.Adpcm_g722 or CodecId.Mace6 or CodecId.Cbd2_dpcm or CodecId.Sdx2_dpcm:
                    if (par.CodecId == CodecId.Adpcm_g726le) par.BitsPerCodedSample = 5;
                    par.BlockAlign = channels;
                    break;
                case CodecId.Gsm: par.BlockAlign = 33; break;
                case CodecId.G728: par.BlockAlign = 5; break;
                case CodecId.Adpcm_n64: par.BlockAlign = 9; break;
                default: _blockDuration = 1; break;
            }
            if (par.BlockAlign > 0) _blockDuration = AudioUtil.FrameDuration(par, par.BlockAlign);
        }
        if (par.BlockAlign == 0) par.BlockAlign = AudioUtil.BitsPerSample(par.CodecId) * channels >> 3;
        if (_blockDuration != 0) par.BitRate = Math.Max(MathUtil.Rescale(par.SampleRate, par.BlockAlign * 8L, _blockDuration), 0);
        io.Skip(size);
        return frames >= 0 ? frames : throw SharpFFException.InvalidData("invalid frame count");
    }

    public override void ReadHeader()
    {
        var io = IO;
        long left = GetTag(out uint tag), offset = 0, frames = 0;
        if (left < 4 || tag != Bytes.Tag("FORM")) throw SharpFFException.InvalidData("not an AIFF file");
        uint version = AiffCVersion1;
        tag = io.ReadU32LE();
        if (tag == Bytes.Tag("AIFF")) version = 0;
        else if (tag != Bytes.Tag("AIFC")) throw SharpFFException.InvalidData("not an AIFF file");
        left -= 4;
        var st = NewStream();
        var par = st.Par;
        bool done = false;
        while (left > 0 && !done)
        {
            long size = GetTag(out tag), pad = size & 1;
            left -= size + 8;
            switch (tag)
            {
                case 0x4D4D4F43: // COMM
                    frames = ReadCommon(size, version);
                    done = offset > 0;
                    break;
                case 0x20334449: // ID3
                    long end = io.Position + size;
                    Id3.Apply(Id3.ReadV2(io, Metadata, LegacyId3), this, NewStream);
                    if (end > io.Position) io.Seek(end);
                    break;
                case 0x52455646: version = io.ReadU32BE(); break; // FVER
                case 0x454D414E: ReadMeta("title", size); break; // NAME
                case 0x48545541: ReadMeta("author", size); break; // AUTH
                case 0x20296328: ReadMeta("copyright", size); break; // (c)
                case 0x4F4E4E41: ReadMeta("comment", size); break; // ANNO
                case 0x444E5353: // SSND
                    if (size < 8) throw SharpFFException.InvalidData("SSND chunk too short");
                    _dataEnd = io.Position + size;
                    offset = io.ReadU32BE();
                    io.ReadU32BE(); // block size
                    offset += io.Position;
                    if (io.CanSeek) io.Skip(size - 8);
                    else if (par.BlockAlign != 0) done = true;
                    else throw SharpFFException.InvalidData("file is not seekable");
                    break;
                case 0x65766177: // wave
                    ReadWave(par, size);
                    break;
                case 0x4E414843: MovChannels.ReadChan(io, ref par.ChannelLayout, size, 0); break; // CHAN
                case 0x4D435041: // APCM: XA ADPCM compressed sound chunk
                    par.CodecId = CodecId.Adpcm_xa;
                    _dataEnd = io.Position + size;
                    offset = io.Position + 8;
                    io.ReadU32BE();
                    par.BlockAlign = (int)io.ReadU32BE();
                    done = true;
                    break;
                case 0x4C505041: ReadApplication(par, size); break; // APPL
                case 0 when offset > 0 && par.BlockAlign != 0: done = true; break;
                default: io.Skip(size); break;
            }
            if (pad != 0 && !done)
            {
                left--;
                io.Skip(1);
            }
        }
        if (par.BlockAlign == 0 && par.CodecId == CodecId.Qcelp) par.BlockAlign = 35;
        else if (par.BlockAlign <= 0) throw SharpFFException.InvalidData("could not find COMM tag or invalid block_align value");
        if (_blockDuration < 0) throw SharpFFException.InvalidData("invalid block duration");
        st.SetTimeBase(1, par.SampleRate);
        st.StartTime = 0;
        st.Duration = frames * _blockDuration;
        io.Seek(offset);
        DataOffset = offset;
    }

    private void ReadWave(CodecParameters par, long size)
    {
        if (size > 1 << 30) throw SharpFFException.InvalidData("wave chunk too large");
        var e = par.ExtraData = RiffReader.ReadExtraData(IO, (int)size);
        if (par.CodecId is CodecId.Qdmc or CodecId.Qdm2 && size >= 48 && par.BlockAlign == 0)
        {
            par.BlockAlign = BinaryPrimitives.ReadInt32BigEndian(e.AsSpan(44));
            _blockDuration = BinaryPrimitives.ReadInt32BigEndian(e.AsSpan(36));
        }
        else if (par.CodecId == CodecId.Qcelp)
        {
            par.BlockAlign = size >= 25 && e[24] == 'H' ? 17 : 35;
            _blockDuration = 160;
            par.BitRate = (long)par.SampleRate * (par.BlockAlign << 3) / _blockDuration;
        }
    }

    private void ReadApplication(CodecParameters par, long size)
    {
        if (size > 4)
        {
            uint chunk = IO.ReadU32LE();
            size -= 4;
            if (chunk == Bytes.Tag("stoc"))
            {
                int len = IO.ReadByte();
                size--;
                if (len == 11 && size > 11)
                {
                    var name = RiffReader.ReadExtraData(IO, 11);
                    size -= 11;
                    if (name.AsSpan().SequenceEqual("VADPCMCODES"u8))
                    {
                        if (size > 1 << 28) throw SharpFFException.InvalidData("codebook too large");
                        par.ExtraData = RiffReader.ReadExtraData(IO, (int)size);
                        size = 0;
                    }
                }
            }
        }
        IO.Skip(size);
    }

    public override bool ReadPacket(Packet pkt)
    {
        long left = _dataEnd - IO.Position;
        if (left <= 0) return false;
        var par = Streams[0].Par;
        int size = par.CodecId is CodecId.Adpcm_ima_qt or CodecId.Gsm or CodecId.Qdm2 or CodecId.Qcelp ? par.BlockAlign : 4096 / par.BlockAlign * par.BlockAlign;
        if (size == 0) throw SharpFFException.InvalidData("invalid block_align");
        size = (int)Math.Min(left, size);
        if (!ReadChunk(pkt, size, size >= par.BlockAlign)) return false;
        pkt.Duration = pkt.Size / par.BlockAlign * (long)_blockDuration;
        return true;
    }
}

public sealed class AiffMuxer : Muxer
{
    public override bool TsNegative => false;

    private long _frames, _ssnd;
    private int _audio;

    private void PutMeta(string key, string tag)
    {
        if (Meta.Get(Metadata, key) is not { } v) return;
        var b = Encoding.UTF8.GetBytes(v);
        IO.WriteTag(tag);
        IO.WriteU32BE((uint)(b.Length + 1 & ~1));
        IO.Write(b);
        if ((b.Length & 1) != 0) IO.WriteByte(0);
    }

    public override void WriteHeader()
    {
        _audio = Streams.FindIndex(static s => s.Par.CodecType == MediaType.Audio);
        if (_audio < 0) throw SharpFFException.InvalidArgument("No audio stream present.");
        if (Streams.Exists(s => s.Index != _audio && s.Par.CodecType != MediaType.Video)) throw SharpFFException.InvalidArgument("AIFF allows only one audio stream and a picture.");
        var (io, st) = (IO, Streams[_audio]);
        var par = st.Par;
        par.CodecTag = RiffTags.ResolveMuxTag(AudioFileTags.Aiff, par);
        if (par.CodecTag == 0) throw SharpFFException.InvalidArgument("codec not supported in AIFF");
        bool aifc = par.CodecTag != Bytes.Tag("NONE");
        io.WriteTag("FORM");
        io.WriteU32BE(0);
        io.WriteTag(aifc ? "AIFC" : "AIFF");
        if (aifc)
        {
            if (par.BlockAlign == 0) throw SharpFFException.InvalidArgument("block align not set");
            io.WriteTag("FVER");
            io.WriteU32BE(4);
            io.WriteU32BE(0xA2805140);
        }
        PutMeta("title", "NAME");
        PutMeta("author", "AUTH");
        PutMeta("copyright", "(c) ");
        PutMeta("comment", "ANNO");

        io.WriteTag("COMM");
        io.WriteU32BE(aifc ? 24u : 18u);
        int channels = par.ChannelLayout.Channels;
        io.WriteU16BE((ushort)channels);
        _frames = io.Position;
        io.WriteU32BE(0);
        if (par.BitsPerCodedSample == 0) par.BitsPerCodedSample = AudioUtil.BitsPerSample(par.CodecId);
        if (par.BitsPerCodedSample == 0) throw SharpFFException.InvalidArgument("could not compute bits per sample");
        if (par.BlockAlign == 0) par.BlockAlign = par.BitsPerCodedSample * channels >> 3;
        io.WriteU16BE((ushort)par.BitsPerCodedSample);
        ulong rate = BitConverter.DoubleToUInt64Bits(par.SampleRate);
        io.WriteU16BE((ushort)((rate >> 52) + (16383 - 1023)));
        io.WriteU64BE(1UL << 63 | rate << 11);
        if (aifc)
        {
            io.WriteU32LE(par.CodecTag);
            io.WriteU16BE(0);
        }
        if (par.CodecTag == Bytes.Tag("QDM2") || par.CodecTag == Bytes.Tag("Qclp"))
            if (par.ExtraData.Length > 0)
            {
                io.WriteTag("wave");
                io.WriteU32BE((uint)par.ExtraData.Length);
                io.Write(par.ExtraData);
            }
        if (par.ChannelLayout.Order == ChannelOrder.Native && channels > 2)
        {
            io.WriteTag("CHAN");
            io.WriteU32BE(12);
            AudioFileTags.WriteChannels(io, par.ChannelLayout.Mask);
        }
        io.WriteTag("SSND");
        _ssnd = io.Position;
        for (int i = 0; i < 3; i++) io.WriteU32BE(0);
        st.TimeBase = new(1, par.SampleRate);
        if (Options.GetInt("write_id3v2", 0) != 0) Log.Warn("writing ID3 tags is not supported");
    }

    public override void WritePacket(Packet pkt) { if (pkt.StreamIndex == _audio) IO.Write(pkt.Data); }

    public override void WriteTrailer()
    {
        var io = IO;
        long end = io.Position;
        if ((end & 1) != 0) io.WriteByte(0);
        if (!io.CanSeek) return;
        long size = io.Position;
        io.Seek(4);
        io.WriteU32BE((uint)(size - 8));
        io.Seek(_frames);
        io.WriteU32BE((uint)((end - _ssnd - 12) / Streams[_audio].Par.BlockAlign));
        io.Seek(_ssnd);
        io.WriteU32BE((uint)(end - _ssnd - 4));
        io.Seek(size);
    }
}
