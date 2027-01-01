// Port of libavformat/cafenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Wav;

public sealed class CafMuxer : Muxer
{
    internal override CodecTag[][] TagTables => [AudioFileTags.Caf];
    public override bool TsNegative => false;

    private const int AmrConfigSize = 17;

    private long _data, _duration, _packets, _endDiscard = -1;
    private uint _frameSize, _priming;
    private readonly List<byte> _table = [];

    private static uint Flags(CodecId id) => id switch
    {
        CodecId.Pcm_f32be or CodecId.Pcm_f64be => 1,
        CodecId.Pcm_s16le or CodecId.Pcm_s24le or CodecId.Pcm_s32le => 2,
        CodecId.Pcm_f32le or CodecId.Pcm_f64le => 3,
        _ => 0,
    };

    private static int SamplesPerPacket(CodecParameters par)
    {
        int ch = par.ChannelLayout.Channels, ba = par.BlockAlign;
        switch (par.CodecId)
        {
            case CodecId.Pcm_s8 or CodecId.Pcm_s16le or CodecId.Pcm_s16be or CodecId.Pcm_s24le or CodecId.Pcm_s24be or CodecId.Pcm_s32le or CodecId.Pcm_s32be
                or CodecId.Pcm_f32le or CodecId.Pcm_f32be or CodecId.Pcm_f64le or CodecId.Pcm_f64be or CodecId.Pcm_alaw or CodecId.Pcm_mulaw: return 1;
            case CodecId.Mace3 or CodecId.Mace6: return 6;
            case CodecId.Adpcm_ima_qt: return 64;
            case CodecId.Amr_nb or CodecId.Gsm or CodecId.Ilbc or CodecId.Qcelp: return 160;
            case CodecId.Amr_wb or CodecId.Gsm_ms: return 320;
            case CodecId.Mp1: return 384;
            case CodecId.Mp2 or CodecId.Mp3: return 1152;
            case CodecId.Ac3: return 1536;
            case CodecId.Qdm2 or CodecId.Qdmc: return 2048 * ch;
            case CodecId.Alac: return 4096;
            case CodecId.Adpcm_ima_wav: return (ba - 4 * ch) * 8 / (4 * ch) + 1;
            case CodecId.Adpcm_ms: return (ba - 7 * ch) * 2 / ch + 2;
            default: return 0;
        }
    }

    /// <summary>ff_amr_check_frame_block: one RFC 4867 frame per channel.</summary>
    private static void CheckAmrWb(ReadOnlySpan<byte> d, int channels)
    {
        ReadOnlySpan<byte> sizes = [18, 24, 33, 37, 41, 47, 51, 59, 61, 6, 0, 0, 0, 0, 1, 1];
        for (int ch = 0; ch < channels; ch++)
        {
            int size = d.IsEmpty ? 0 : sizes[d[0] >> 3 & 15];
            if (size == 0 || size > d.Length) throw SharpFFException.InvalidData("AMR packets must contain one complete frame per channel");
            d = d[size..];
        }
        if (!d.IsEmpty) throw SharpFFException.NotSupported("AMR packets must contain one complete frame per channel");
    }

    public override void WriteHeader()
    {
        if (Streams.Count != 1 || Streams[0].Par.CodecType != MediaType.Audio) throw SharpFFException.InvalidArgument("CAF needs exactly one audio stream");
        var (io, par) = (IO, Streams[0].Par);
        uint tag = RiffTags.GetTag(AudioFileTags.Caf, par.CodecId);
        if (par.CodecId is CodecId.Aac or CodecId.Opus) throw SharpFFException.NotSupported("muxing codec currently unsupported");
        if (tag == 0) throw SharpFFException.InvalidData("unsupported codec");
        if (par.BlockAlign == 0 && !io.CanSeek) throw SharpFFException.InvalidData("Muxing variable packet size not supported on non seekable output");
        if (par.CodecId == CodecId.Amr_wb) Streams[0].SetTimeBase(1, par.SampleRate); // both the trim and the durations count samples
        _frameSize = (uint)(par.CodecId == CodecId.Mp3 && par.FrameSize == 576 ? 576 : SamplesPerPacket(par));
        if (_frameSize == 0 && !io.CanSeek) throw SharpFFException.InvalidData("Muxing variable frame size not supported on non seekable output");
        io.WriteTag("caff");
        io.WriteU16BE(1);
        io.WriteU16BE(0);
        io.WriteTag("desc");
        io.WriteU64BE(32);
        io.WriteU64BE(BitConverter.DoubleToUInt64Bits(par.SampleRate));
        io.WriteU32LE(tag);
        io.WriteU32BE(Flags(par.CodecId));
        io.WriteU32BE((uint)par.BlockAlign);
        io.WriteU32BE(_frameSize);
        io.WriteU32BE((uint)par.ChannelLayout.Channels);
        io.WriteU32BE((uint)AudioUtil.BitsPerSample(par.CodecId));
        if (par.ChannelLayout.Order == ChannelOrder.Native)
        {
            io.WriteTag("chan");
            io.WriteU64BE(12);
            AudioFileTags.WriteChannels(io, par.ChannelLayout.Mask);
        }
        if (par.CodecId is CodecId.Alac or CodecId.Qdm2 or CodecId.Qdmc)
        {
            bool alac = par.CodecId == CodecId.Alac;
            io.WriteTag("kuki");
            io.WriteU64BE((ulong)(par.ExtraData.Length + (alac ? 12 : 0)));
            if (alac) io.Write("\0\0\0\u000Cfrmaalac"u8);
            io.Write(par.ExtraData);
        }
        else if (par.CodecId is CodecId.Amr_nb or CodecId.Amr_wb)
        {
            io.WriteTag("kuki");
            io.WriteU64BE(12 + AmrConfigSize);
            io.Write("\0\0\0\u000Cfrma"u8);
            io.WriteU32LE(tag);
            io.WriteU32BE(AmrConfigSize);
            io.Write("samrFFMP\0"u8);
            io.WriteU16BE(par.CodecId == CodecId.Amr_wb ? (ushort)0x83FF : (ushort)0x81FF); // all modes
            io.WriteByte(0);
            io.WriteByte(1); // frames per sample
        }
        if (FormatUtil.CreationTime(Metadata) is { } time) FormatUtil.SetTimestamp(Metadata, "creation_time", time);
        if (Metadata.Count > 0)
        {
            long size = 4;
            foreach (var (k, v) in Metadata) size += Encoding.UTF8.GetByteCount(k) + Encoding.UTF8.GetByteCount(v) + 2;
            io.WriteTag("info");
            io.WriteU64BE((ulong)size);
            io.WriteU32BE((uint)Metadata.Count);
            foreach (var (k, v) in Metadata)
            {
                io.WriteUtf8(k);
                io.WriteByte(0);
                io.WriteUtf8(v);
                io.WriteByte(0);
            }
        }
        io.WriteTag("data");
        _data = io.Position;
        io.WriteU64BE(ulong.MaxValue);
        io.WriteU32BE(0);
    }

    private void PutVariable(uint num)
    {
        for (int j = 4; j > 0; j--) if (num >> j * 7 is not 0 and var top) _table.Add((byte)(top | 128));
        _table.Add((byte)(num & 127));
    }

    public override void WritePacket(Packet pkt)
    {
        var par = Streams[0].Par;
        long duration = pkt.Duration, discard = -1;
        uint skip = 0;
        bool amr = par.CodecId == CodecId.Amr_wb;
        if (amr)
        {
            CheckAmrWb(pkt.Data, par.ChannelLayout.Channels);
            if (par.BlockAlign != 0 && pkt.Size != par.BlockAlign) throw SharpFFException.InvalidData("AMR packet size does not match the block alignment");
            if (pkt.GetSideData(PacketSideDataType.SkipSamples) is { Length: >= 10 } sd)
            {
                discard = BinaryPrimitives.ReadUInt32LittleEndian(sd.AsSpan(4));
                if (discard >= _frameSize) throw SharpFFException.InvalidData("AMR end discard must leave samples in the packet");
                skip = BinaryPrimitives.ReadUInt32LittleEndian(sd);
            }
            duration = discard >= 0 ? _frameSize - discard : pkt.Duration > 0 && pkt.Duration < _frameSize ? pkt.Duration : _frameSize;
        }
        if (par.BlockAlign == 0) PutVariable((uint)pkt.Size);
        if (_frameSize == 0) PutVariable((uint)pkt.Duration);
        if (amr)
        {
            if (_endDiscard > 0) Log.Warn("Ignoring the end discard of a packet before the last one");
            if (_packets == 0) _priming = skip;
            else if (skip != 0) Log.Warn("Ignoring the start skip of a packet after the first one");
            _duration = _packets * _frameSize + duration;
            _endDiscard = discard;
        }
        else _duration += duration;
        _packets++;
        IO.Write(pkt.Data);
    }

    public override void WriteTrailer()
    {
        var (io, par) = (IO, Streams[0].Par);
        uint priming = (uint)par.InitialPadding;
        if (par.CodecId == CodecId.Amr_wb)
        {
            long frames = _packets * _frameSize;
            if (_endDiscard <= 0 && par.TrailingPadding != 0)
            {
                if (par.TrailingPadding < 0 || par.TrailingPadding >= _frameSize || par.TrailingPadding > frames) throw SharpFFException.InvalidArgument("AMR end discard must leave samples in the packet");
                _duration = frames - par.TrailingPadding;
            }
            if (_priming != 0) priming = _priming;
            if (priming > int.MaxValue || priming != 0 && priming >= _duration) throw SharpFFException.InvalidArgument("AMR priming must fit in the packet table and leave valid samples");
            if (!io.CanSeek && (priming != 0 || _duration < frames)) throw SharpFFException.InvalidArgument("AMR padding requires a seekable output");
        }
        if (!io.CanSeek) return;
        long size = io.Position, valid = _frameSize != 0 ? _packets * _frameSize : _duration;
        bool variable = par.BlockAlign == 0 || _frameSize == 0;
        uint remainder = valid > _duration ? (uint)(valid - _duration) : 0;
        io.Seek(_data);
        io.WriteU64BE((ulong)(size - _data - 8));
        io.Seek(size);
        if (!variable && priming == 0 && remainder == 0) return;
        io.WriteTag("pakt");
        io.WriteU64BE(24UL + (ulong)_table.Count);
        io.WriteU64BE((ulong)(variable ? _packets : 0));
        io.WriteU64BE((ulong)(valid - priming - remainder));
        io.WriteU32BE(priming);
        io.WriteU32BE(remainder);
        io.Write(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_table));
    }
}
