// Port of libavformat/riffenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Util;

namespace SharpFF.Format.Riff;

[Flags]
public enum WavHeaderFlags
{
    None = 0,
    /// <summary>Use WAVEFORMATEX even for PCM codecs.</summary>
    ForceWaveFormatEx = 1,
    /// <summary>Write an empty channel mask.</summary>
    SkipChannelMask = 2,
}

public static class RiffWriter
{
    /// <summary>ff_start_tag: writes the FourCC and a placeholder size; pass the result to <see cref="EndTag"/>.</summary>
    public static long StartTag(IOWriter io, string tag)
    {
        io.WriteTag(tag);
        io.WriteU32LE(uint.MaxValue);
        return io.Position;
    }

    /// <summary>ff_end_tag: pads to even size and patches the chunk size (when seekable).</summary>
    public static void EndTag(IOWriter io, long start)
    {
        long pos = io.Position;
        if ((pos & 1) != 0) io.WriteByte(0);
        if (!io.CanSeek) return;
        io.Seek(start - 4);
        io.WriteU32LE((uint)(pos - start));
        io.Seek(pos + (pos & 1));
    }

    /// <summary>ff_put_wav_header. par.CodecTag must be set (see <see cref="RiffTags.ResolveMuxTag"/>). Returns the size written.</summary>
    public static int WriteWavHeader(IOWriter io, CodecParameters par, WavHeaderFlags flags = WavHeaderFlags.None, bool strictUnofficial = false)
    {
        var id = par.CodecId;
        int ch = par.ChannelLayout.Channels;
        if (par.CodecTag is 0 or > 0xFFFF) throw new SharpFFException(ErrorCode.Failed, $"Codec {CodecDescriptors.GetName(id)} not supported in WAVE format");
        if (id == CodecId.Adpcm_swf && par.BlockAlign == 0)
            throw SharpFFException.InvalidArgument($"{CodecDescriptors.GetName(id)} can only be written to WAVE with a constant frame size");
        long start = io.Position;
        int frameSize = AudioUtil.FrameDuration(par, par.BlockAlign);
        bool extensible = par.ChannelLayout.Order == ChannelOrder.Native && par.ChannelLayout != ChannelLayout.Mono && par.ChannelLayout != ChannelLayout.Stereo
            || par.SampleRate > 48000 || id is CodecId.Eac3 or CodecId.Dfpwm || AudioUtil.BitsPerSample(id) > 16 && par.CodecTag != 3;

        io.WriteU16LE((ushort)(extensible ? 0xFFFE : par.CodecTag));
        io.WriteU16LE((ushort)ch);
        io.WriteU32LE((uint)par.SampleRate);
        int bps = 0;
        if (id is not (CodecId.Atrac3 or CodecId.G723_1 or CodecId.G728 or CodecId.Mp2 or CodecId.Mp3 or CodecId.Gsm_ms))
        {
            bps = AudioUtil.BitsPerSample(id);
            if (bps == 0) bps = par.BitsPerCodedSample != 0 ? par.BitsPerCodedSample : 16;
        }
        if (bps != par.BitsPerCodedSample && par.BitsPerCodedSample != 0)
            Log.Warn($"requested bits_per_coded_sample ({par.BitsPerCodedSample}) and actually stored ({bps}) differ");

        int blkAlign = id switch
        {
            CodecId.Mp2 => (int)((144 * par.BitRate - 1) / par.SampleRate + 1),
            CodecId.Mp3 => 576 * (par.SampleRate <= (24000 + 32000) / 2 ? 1 : 2),
            CodecId.Ac3 => 3840,
            CodecId.Aac => 768 * ch,
            CodecId.G723_1 => 24,
            _ => par.BlockAlign != 0 ? par.BlockAlign : bps * ch / (int)MathUtil.Gcd(8, bps),
        };
        int bytesPerSec;
        if (id is CodecId.Pcm_u8 or CodecId.Pcm_s24le or CodecId.Pcm_s32le or CodecId.Pcm_f32le or CodecId.Pcm_f64le or CodecId.Pcm_s16le) bytesPerSec = par.SampleRate * blkAlign;
        else if (id == CodecId.G723_1) bytesPerSec = 800;
        else if (id is CodecId.Adpcm_ms or CodecId.Adpcm_ima_wav)
        {
            if (frameSize <= 0) throw SharpFFException.InvalidArgument($"Invalid block_align or bps for {CodecDescriptors.GetName(id)}");
            bytesPerSec = (int)((long)par.SampleRate * blkAlign / frameSize);
        }
        else bytesPerSec = (int)(par.BitRate / 8);
        io.WriteU32LE((uint)bytesPerSec);
        io.WriteU16LE((ushort)blkAlign);
        io.WriteU16LE((ushort)bps);

        Span<byte> tmp = stackalloc byte[32];
        scoped ReadOnlySpan<byte> extra = par.ExtraData;
        if (id == CodecId.Mp3)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(tmp, 1);          // wID
            BinaryPrimitives.WriteUInt32LittleEndian(tmp[2..], 2);     // fdwFlags
            BinaryPrimitives.WriteUInt16LittleEndian(tmp[6..], 1152);  // nBlockSize
            BinaryPrimitives.WriteUInt16LittleEndian(tmp[8..], 1);     // nFramesPerBlock
            BinaryPrimitives.WriteUInt16LittleEndian(tmp[10..], 1393); // nCodecDelay
            extra = tmp[..12];
        }
        else if (id == CodecId.Mp2)
        {
            tmp.Clear();
            BinaryPrimitives.WriteUInt16LittleEndian(tmp, 2);                                // fwHeadLayer
            BinaryPrimitives.WriteUInt32LittleEndian(tmp[2..], (uint)par.BitRate);           // dwHeadBitrate
            BinaryPrimitives.WriteUInt16LittleEndian(tmp[6..], (ushort)(ch == 2 ? 1 : 8));   // fwHeadMode
            BinaryPrimitives.WriteUInt16LittleEndian(tmp[10..], 1);                          // wHeadEmphasis
            BinaryPrimitives.WriteUInt16LittleEndian(tmp[12..], 16);                         // fwHeadFlags
            extra = tmp[..22];
        }
        else if (id == CodecId.G723_1)
        {   // extradata needed for the msacm g723.1 codec
            BinaryPrimitives.WriteUInt32LittleEndian(tmp, 0x9ace0002);
            BinaryPrimitives.WriteUInt32LittleEndian(tmp[4..], 0xaea2f732);
            BinaryPrimitives.WriteUInt16LittleEndian(tmp[8..], 0xacde);
            extra = tmp[..10];
        }
        else if (id is CodecId.Gsm_ms or CodecId.Adpcm_ima_wav)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(tmp, (ushort)frameSize);                // wSamplesPerBlock
            extra = tmp[..2];
        }

        if (extensible)
        {
            bool writeMask = (flags & WavHeaderFlags.SkipChannelMask) == 0 && (strictUnofficial || par.ChannelLayout.Mask < 0x40000);
            io.WriteU16LE((ushort)(extra.Length + 22));
            io.WriteU16LE((ushort)bps); // ValidBitsPerSample
            io.WriteU32LE(writeMask ? (uint)par.ChannelLayout.Mask : 0);
            if (id is CodecId.Eac3 or CodecId.Dfpwm)
            {
                foreach (var (gid, g) in RiffTags.AudioGuids) if (gid == id) io.Write(g);
            }
            else
            {
                io.WriteU32LE(par.CodecTag);
                io.WriteU32LE(0x00100000);
                io.WriteU32LE(0xAA000080);
                io.WriteU32LE(0x719B3800);
            }
        }
        else if ((flags & WavHeaderFlags.ForceWaveFormatEx) != 0 || par.CodecTag != 1 || extra.Length > 0)
        {
            if (par.CodecTag == 0x1610)
            {   // HEAACWAVEFORMAT
                io.WriteU16LE((ushort)(par.ExtraData.Length + 12));
                io.WriteU16LE((ushort)(par.ExtraData.Length == 0 ? 1 : 0)); // wPayloadType, 0 = raw, 1 = ADTS
                io.WriteU16LE(0xFE); // wAudioProfileLevelIndication = unspecified
                io.WriteU16LE(0);
                io.WriteU16LE(0);
                io.WriteU32LE(0);
            }
            else if (par.CodecTag == 0xFF && par.ExtraData.Length == 0) throw SharpFFException.InvalidArgument("ADTS is only supported with codec tag 0x1610");
            else io.WriteU16LE((ushort)extra.Length);
        }
        io.Write(extra);
        int size = (int)(io.Position - start);
        if ((size & 1) != 0) { size++; io.WriteByte(0); }
        return size;
    }

    /// <summary>ff_put_bmp_header: BITMAPINFOHEADER plus extradata or palette.</summary>
    public static void WriteBmpHeader(IOWriter io, CodecParameters par, bool forAsf = false, bool ignoreExtraData = false, bool rgbFrameIsFlipped = false)
    {
        ReadOnlySpan<byte> ex = par.ExtraData;
        bool flipped = ex.Length >= 9 && ex[^9..].SequenceEqual("BottomUp\0"u8);
        bool keepHeight = flipped || rgbFrameIsFlipped;
        int exSize = ex.Length - (flipped ? 9 : 0), bits = par.BitsPerCodedSample;
        var fmt = par.PixelFormat;
        if (fmt == PixelFormat.None && bits == 1) fmt = PixelFormat.Monow;
        bool pal = !forAsf && fmt is (PixelFormat.Pal8 or PixelFormat.Monow or PixelFormat.Monob);

        io.WriteU32LE((uint)(40 + (ignoreExtraData || pal ? 0 : exSize)));
        io.WriteU32LE((uint)par.Width);
        io.WriteU32LE((uint)(par.CodecTag != 0 || keepHeight ? par.Height : -par.Height)); // RGB is always stored top-down
        io.WriteU16LE(1);
        io.WriteU16LE((ushort)(bits != 0 ? bits : 24));
        io.WriteU32LE(par.CodecId == CodecId.Msrle ? 1 : par.CodecTag);
        io.WriteU32LE((uint)((par.Width * par.Height * (bits != 0 ? bits : 24) + 7) / 8));
        io.WriteU32LE(0);
        io.WriteU32LE(0);
        io.WriteU32LE(pal && par.CodecId != CodecId.Msrle ? 1u << bits : 0);
        io.WriteU32LE(0);
        if (ignoreExtraData) return;
        if (ex.Length > 0)
        {
            io.Write(ex[..exSize]);
            if (!forAsf && (exSize & 1) != 0) io.WriteByte(0);
        }
        else if (pal)
            for (int i = 0; i < 1 << bits; i++) io.WriteU32LE(i == 0 && fmt == PixelFormat.Monow || i == 1 && fmt == PixelFormat.Monob ? 0xFFFFFFu : 0);
    }

    /// <summary>ff_parse_specific_params: the AVI strh rate/scale/sample size.</summary>
    public static (int Rate, int SampleSize, int Scale) SpecificParams(MediaStream st)
    {
        var par = st.Par;
        int fs = AudioUtil.FrameDuration(par, 0), scale, rate;
        if (fs == 0) fs = par.FrameSize;
        if (fs != 0 && par.SampleRate != 0) (scale, rate) = (fs, par.SampleRate);
        else if (par.CodecType is MediaType.Video or MediaType.Data or MediaType.Subtitle) (scale, rate) = (st.TimeBase.Num, st.TimeBase.Den);
        else (scale, rate) = (par.BlockAlign != 0 ? par.BlockAlign * 8 : 8, par.BitRate != 0 ? (int)par.BitRate : 8 * par.SampleRate);
        int g = (int)MathUtil.Gcd(scale, rate);
        return (rate / g, par.BlockAlign, scale / g);
    }

    /// <summary>ff_riff_write_info_tag.</summary>
    public static void WriteInfoTag(IOWriter io, string tag, string value)
    {
        var text = Utf8Text.Encode(value);
        int len = text.Length;
        if (len == 0) return;
        io.WriteTag(tag);
        io.WriteU32LE((uint)++len);
        io.Write(text);
        io.WriteByte(0);
        if ((len & 1) != 0) io.WriteByte(0);
    }

    /// <summary>ff_riff_write_info: LIST INFO chunk with all recognised tags (nothing when there are none).</summary>
    public static void WriteInfo(IOWriter io, Dictionary<string, string> metadata)
    {
        var m = RiffTags.ToNative(metadata, RiffTags.InfoConv);
        if (!Array.Exists(RiffTags.InfoTags, m.ContainsKey)) return;
        long list = StartTag(io, "LIST");
        io.WriteTag("INFO");
        foreach (var t in RiffTags.InfoTags) if (m.TryGetValue(t, out var v)) WriteInfoTag(io, t, v);
        EndTag(io, list);
    }

    /// <summary>
    /// Metadata as libavformat muxers see it: "encoder" is dropped in bit-exact mode and set to the port's identification otherwise
    /// (init_muxer in mux.c); per-codec "encoder-*" entries are always dropped.
    /// </summary>
    public static Dictionary<string, string> MuxMetadata(Muxer m)
    {
        var d = new Dictionary<string, string>();
        foreach (var (k, v) in m.Metadata) if (!k.Equals("encoder", StringComparison.OrdinalIgnoreCase) && !k.StartsWith("encoder-", StringComparison.OrdinalIgnoreCase)) d[k] = v;
        if (!m.BitExact) d["encoder"] = "SharpFF";
        return d;
    }
}
