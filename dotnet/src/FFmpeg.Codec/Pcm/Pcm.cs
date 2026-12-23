// Port of libavcodec/pcm.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using FFmpeg.Util;

namespace FFmpeg.Codec.Pcm;

public sealed class PcmEncoder : Encoder
{
    private readonly int _size;

    public PcmEncoder(CodecParameters par, Rational tb, CodecOptions o, CodecId id, SampleFormat fmt) : base(par, tb, o)
    {
        Par.CodecId = id;
        Par.SampleFormat = fmt;
        Par.BitsPerCodedSample = AudioUtil.BitsPerSample(id);
        Par.BlockAlign = par.ChannelLayout.Channels * Par.BitsPerCodedSample / 8;
        Par.BitRate = (long)Par.BlockAlign * par.SampleRate * 8;
        Par.FrameSize = 0;
        _size = Par.BitsPerCodedSample / 8;
    }

    protected override void Encode(Frame f)
    {
        if (f.SampleFormat != Par.SampleFormat || f.ChannelLayout.Channels != Par.ChannelLayout.Channels)
            throw FFmpegException.InvalidArgument($"PCM encoder expects {Par.SampleFormat.Name}, got {f.SampleFormat.Name}");
        var pkt = NewPacket();
        int planes = f.PlaneCount;
        var dst = pkt.Alloc(checked(f.SampleCount * f.ChannelLayout.Channels * _size));
        int len = dst.Length / planes;
        for (int p = 0; p < planes; p++) Convert(f.AudioData(p), dst.Slice(p * len, len));
        (pkt.Pts, pkt.Dts, pkt.Flags) = (f.Pts, f.Pts, PacketFlags.Key);
        pkt.Duration = MathUtil.RescaleQ(f.SampleCount, new(1, Par.SampleRate), TimeBase);
        Output(pkt);
    }

    private void Convert(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        switch (Par.CodecId)
        {
            case CodecId.Pcm_s8 or CodecId.Pcm_s8_planar: PcmDsp.FlipSign(src, dst, 1); break;
            case CodecId.Pcm_u16le: PcmDsp.FlipSign(src, dst, 2); break;
            case CodecId.Pcm_u32le: PcmDsp.FlipSign(src, dst, 4); break;
            case CodecId.Pcm_s16be or CodecId.Pcm_s16be_planar: PcmDsp.Swap16(src, dst); break;
            case CodecId.Pcm_u16be: PcmDsp.Swap16(src, dst, 0x0080); break;
            case CodecId.Pcm_s32be or CodecId.Pcm_f32be: PcmDsp.Swap32(src, dst); break;
            case CodecId.Pcm_u32be: PcmDsp.Swap32(src, dst, 0x00000080); break;
            case CodecId.Pcm_s64be or CodecId.Pcm_f64be: PcmDsp.Swap64(src, dst); break;
            case CodecId.Pcm_s24le or CodecId.Pcm_s24le_planar: PcmDsp.Pack24(src, dst, false); break;
            case CodecId.Pcm_s24be: PcmDsp.Pack24(src, dst, true); break;
            case CodecId.Pcm_u24le: PcmDsp.Pack24(src, dst, false, 0x80000000); break;
            case CodecId.Pcm_u24be: PcmDsp.Pack24(src, dst, true, 0x80000000); break;
            case CodecId.Pcm_alaw: PcmDsp.Compand(src, dst, PcmTables.LinearToALaw); break;
            case CodecId.Pcm_mulaw: PcmDsp.Compand(src, dst, PcmTables.LinearToMuLaw); break;
            case CodecId.Pcm_vidc: PcmDsp.Compand(src, dst, PcmTables.LinearToVidc); break;
            case CodecId.Pcm_s24daud:
                for (int i = 0, j = 0; i + 2 <= src.Length; i += 2, j += 3)
                {
                    int v = (PcmDsp.Reverse(src[i + 1]) + (PcmDsp.Reverse(src[i]) << 8)) << 4; // sync flags would go here
                    (dst[j], dst[j + 1], dst[j + 2]) = ((byte)(v >> 16), (byte)(v >> 8), (byte)v);
                }
                break;
            default: src.CopyTo(dst); break;
        }
    }
}

public sealed class PcmDecoder : Decoder
{
    private readonly CodecId _id;
    private readonly SampleFormat _fmt;
    private readonly int _size;     // coded bytes per sample (LXF: per 2 samples)
    private readonly short[]? _lut;
    private readonly float _scale;

    public PcmDecoder(CodecParameters par, CodecOptions o, CodecId id, SampleFormat fmt) : base(par, o)
    {
        (_id, _fmt) = (id, fmt);
        _size = id == CodecId.Pcm_lxf ? 5 : AudioUtil.ExactBitsPerSample(id) / 8;
        Par.SampleFormat = fmt;
        if (fmt == SampleFormat.S32) Par.BitsPerRawSample = _size * 8;
        _lut = id switch { CodecId.Pcm_alaw => PcmTables.ALawToLinear, CodecId.Pcm_mulaw => PcmTables.MuLawToLinear, CodecId.Pcm_vidc => PcmTables.VidcToLinear, _ => null };
        if (id is CodecId.Pcm_f16le or CodecId.Pcm_f24le)
        {
            if (Par.BitsPerCodedSample is < 1 or > 24) throw FFmpegException.InvalidData("invalid bits per coded sample");
            _scale = (float)(1.0 / (1 << (Par.BitsPerCodedSample - 1)));
        }
    }

    protected override void Decode(Packet pkt)
    {
        int ch = Par.ChannelLayout.Channels;
        if (ch <= 0) throw FFmpegException.InvalidArgument("Invalid number of channels");
        int block = checked(ch * _size), size = pkt.Size;
        if (size % block != 0)
        {
            if (size < block) throw FFmpegException.InvalidData($"Invalid PCM packet, data has size {size} but at least a size of {block} was expected");
            size -= size % block;
        }
        if (size == 0) return;
        var f = NewFrame();
        f.AllocAudio(_fmt, Par.ChannelLayout, size / block * (_id == CodecId.Pcm_lxf ? 2 : 1), Par.SampleRate);
        ReadOnlySpan<byte> src = pkt.Data[..size];
        int planes = f.PlaneCount, len = size / planes;
        for (int p = 0; p < planes; p++) Convert(src.Slice(p * len, len), f.AudioData(p));
        SetTiming(f, pkt);
        f.IsKey = true;
        Output(f);
    }

    private void Convert(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        switch (_id)
        {
            case CodecId.Pcm_s8 or CodecId.Pcm_s8_planar: PcmDsp.FlipSign(src, dst, 1); break;
            case CodecId.Pcm_u16le: PcmDsp.FlipSign(src, dst, 2); break;
            case CodecId.Pcm_u32le: PcmDsp.FlipSign(src, dst, 4); break;
            case CodecId.Pcm_s16be or CodecId.Pcm_s16be_planar: PcmDsp.Swap16(src, dst); break;
            case CodecId.Pcm_u16be: PcmDsp.Swap16(src, dst, 0x8000); break;
            case CodecId.Pcm_s32be or CodecId.Pcm_f32be: PcmDsp.Swap32(src, dst); break;
            case CodecId.Pcm_u32be: PcmDsp.Swap32(src, dst, 0x80000000); break;
            case CodecId.Pcm_s64be or CodecId.Pcm_f64be: PcmDsp.Swap64(src, dst); break;
            case CodecId.Pcm_s24le or CodecId.Pcm_s24le_planar: PcmDsp.Expand24(src, dst, false); break;
            case CodecId.Pcm_s24be: PcmDsp.Expand24(src, dst, true); break;
            case CodecId.Pcm_u24le: PcmDsp.Expand24(src, dst, false, 0x80000000); break;
            case CodecId.Pcm_u24be: PcmDsp.Expand24(src, dst, true, 0x80000000); break;
            case CodecId.Pcm_alaw or CodecId.Pcm_mulaw or CodecId.Pcm_vidc: PcmDsp.Lookup(src, dst, _lut); break;
            case CodecId.Pcm_f16le or CodecId.Pcm_f24le:
                src.CopyTo(dst);
                PcmDsp.ScaleFloat(dst, _scale);
                break;
            case CodecId.Pcm_sga:
                for (int i = 0; i < src.Length; i++) dst[i] = (byte)((src[i] & 0x80) != 0 ? 128 - (src[i] & 0x7f) : 128 + (src[i] & 0x7f));
                break;
            case CodecId.Pcm_s24daud:
                for (int i = 0, j = 0; i + 3 <= src.Length; i += 3, j += 2)
                {
                    int v = (src[i] << 16 | src[i + 1] << 8 | src[i + 2]) >> 4; // sync flags are here
                    BinaryPrimitives.WriteUInt16LittleEndian(dst[j..], (ushort)(PcmDsp.Reverse(v >> 8) + (PcmDsp.Reverse(v) << 8)));
                }
                break;
            case CodecId.Pcm_lxf:
                for (int i = 0, j = 0; i + 5 <= src.Length; i += 5, j += 8)
                {   // low then high 20 bits, expanded to 32 bits
                    var s = src.Slice(i, 5);
                    BinaryPrimitives.WriteInt32LittleEndian(dst[j..], s[2] << 28 | s[1] << 20 | s[0] << 12 | (s[2] & 0x0F) << 8 | s[1]);
                    BinaryPrimitives.WriteInt32LittleEndian(dst[(j + 4)..], s[4] << 24 | s[3] << 16 | (s[2] & 0xF0) << 8 | s[4] << 4 | s[3] >> 4);
                }
                break;
            default: src.CopyTo(dst); break;
        }
    }
}
