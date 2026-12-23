// Ports of libavformat/framehash.c, framecrcenc.c, hashenc.c, crcenc.c, rawenc.c and nullenc.c (LGPL-2.1-or-later).
using System.Security.Cryptography;
using FFmpeg.Codec;
using FFmpeg.Util;

namespace FFmpeg.Format.Core;

public abstract class FrameHashBase : Muxer
{
    public override bool TsNonStrict => true;
    protected static string TypeName(MediaType t) => t switch
    {
        MediaType.Video => "video", MediaType.Audio => "audio", MediaType.Data => "data",
        MediaType.Subtitle => "subtitle", MediaType.Attachment => "attachment", _ => "(null)", // printf("%s", NULL)
    };

    protected void WriteStreamHeaders()
    {
        if (Streams.Count > 0 && !BitExact) IO.WriteUtf8("#software: ffmpeg-net\n");
        foreach (var st in Streams)
        {
            int i = st.Index;
            IO.WriteUtf8($"#tb {i}: {st.TimeBase}\n#media_type {i}: {TypeName(st.Par.CodecType)}\n#codec_id {i}: {CodecDescriptors.GetName(st.Par.CodecId)}\n");
            if (st.Par.CodecType == MediaType.Audio)
                IO.WriteUtf8($"#sample_rate {i}: {st.Par.SampleRate}\n#channel_layout_name {i}: {st.Par.ChannelLayout.Describe()}\n");
            else if (st.Par.CodecType == MediaType.Video)
                IO.WriteUtf8($"#dimensions {i}: {st.Par.Width}x{st.Par.Height}\n#sar {i}: {st.SampleAspectRatio}\n");
        }
    }
}

public sealed class FrameCrcMuxer : FrameHashBase
{
    public override bool NoDimensions => true;
    /// <summary>av_packet_side_data_name, indexed by AVPacketSideDataType.</summary>
    private static readonly string[] s_sideDataNames =
    [
        "Palette", "New Extradata", "Param Change", "H263 MB Info", "Replay Gain", "Display Matrix", "Stereo 3D", "Audio Service Type",
        "Quality stats", "Fallback track", "CPB properties", "Skip Samples", "JP Dual Mono", "Strings Metadata", "Subtitle Position",
        "Matroska BlockAdditional", "WebVTT ID", "WebVTT Settings", "Metadata Update", "MPEGTS Stream ID", "Mastering display metadata",
        "Spherical Mapping", "Content light level metadata", "A53 Closed Captions", "Encryption initialization data", "Encryption info",
        "Active Format Description data", "Producer Reference Time", "ICC Profile", "DOVI configuration record", "SMPTE ST 12-1:2014 timecode",
        "HDR10+ Dynamic Metadata (SMPTE 2094-40)", "IAMF Mix Gain Parameter Data", "IAMF Demixing Info Parameter Data",
        "IAMF Recon Gain Info Parameter Data", "Ambient viewing environment", "Frame Cropping", "LCEVC NAL data", "3D Reference Displays Info",
        "RTCP Sender Report", "EXIF metadata", "HDR Dynamic Metadata (SMPTE 2094-50)", "HEVC enhancement-layer decoder configuration",
        "Gain Map Parameters",
    ];

    public static string SideDataName(int type) => (uint)type < (uint)s_sideDataNames.Length ? s_sideDataNames[type] : "unknown";

    public override void WriteHeader()
    {
        foreach (var st in Streams)
            if (st.Par.ExtraData.Length > 0)
                IO.WriteUtf8($"#extradata {st.Index}: {st.Par.ExtraData.Length,8}, 0x{Adler32.Update(0, st.Par.ExtraData):x8}\n");
        WriteStreamHeaders();
    }

    public override void WritePacket(Packet p)
    {
        IO.WriteUtf8($"{p.StreamIndex}, {p.Dts,10}, {p.Pts,10}, {p.Duration,8}, {p.Size,8}, 0x{Adler32.Update(0, p.Data):x8}");
        if (p.Flags != PacketFlags.Key) IO.WriteUtf8($", F=0x{(int)p.Flags:X}");
        if (p.SideData is { Count: > 0 } sd)
        {
            IO.WriteUtf8($", S={sd.Count}");
            foreach (var s in sd)
            {
                uint crc = s.Type is >= 32 and <= 34 ? 0 : Adler32.Update(0, s.Data); // IAMF parameters are not hashed
                IO.WriteUtf8($", {s_sideDataNames[s.Type]}, {s.Data.Length,8}, 0x{crc:x8}");
            }
        }
        IO.WriteUtf8("\n");
    }
}

public sealed class FrameHashMuxer(string hash) : FrameHashBase
{
    private readonly IncrementalHash _h = CreateHash(hash);

    internal static IncrementalHash CreateHash(string name) => IncrementalHash.CreateHash(name switch
    {
        "MD5" => HashAlgorithmName.MD5, "SHA160" => HashAlgorithmName.SHA1, "SHA256" => HashAlgorithmName.SHA256, "SHA512" => HashAlgorithmName.SHA512,
        _ => throw FFmpegException.NotSupported($"hash {name}"),
    });

    private string Hash(ReadOnlySpan<byte> d)
    {
        Span<byte> r = stackalloc byte[64];
        _h.AppendData(d);
        return Convert.ToHexStringLower(r[.._h.GetHashAndReset(r)]);
    }

    public override void WriteHeader()
    {
        IO.WriteUtf8($"#format: frame checksums\n#version: 2\n#hash: {hash}\n");
        foreach (var st in Streams)
            if (st.Par.ExtraData.Length > 0) IO.WriteUtf8($"#extradata {st.Index}, {st.Par.ExtraData.Length,31}, {Hash(st.Par.ExtraData)}\n");
        WriteStreamHeaders();
        IO.WriteUtf8("#stream#, dts,        pts, duration,     size, hash\n");
    }

    public override void WritePacket(Packet p)
    {
        IO.WriteUtf8($"{p.StreamIndex}, {p.Dts,10}, {p.Pts,10}, {p.Duration,8}, {p.Size,8}, {Hash(p.Data)}");
        if (p.SideData is { Count: > 0 } sd)
        {
            IO.WriteUtf8($", S={sd.Count}");
            foreach (var s in sd) IO.WriteUtf8($", {s.Data.Length,8}, {Hash(s.Data)}");
        }
        IO.WriteUtf8("\n");
    }
}

/// <summary>"md5" muxer: one hash over all packets.</summary>
public sealed class Md5Muxer : Muxer
{
    private readonly IncrementalHash _h = FrameHashMuxer.CreateHash("MD5");
    public override void WriteHeader() { }
    public override void WritePacket(Packet p) => _h.AppendData(p.Data);
    public override void WriteTrailer() => IO.WriteUtf8($"MD5={Convert.ToHexStringLower(_h.GetHashAndReset())}\n");
}

public sealed class CrcMuxer : Muxer
{
    private uint _crc = 1;
    public override void WriteHeader() { }
    public override void WritePacket(Packet p) => _crc = Adler32.Update(_crc, p.Data);
    public override void WriteTrailer() => IO.WriteUtf8($"CRC=0x{_crc:x8}\n");
}

/// <summary>Writes packet payloads verbatim (rawvideo, h264, s16le, ...).</summary>
public sealed class RawMuxer : Muxer
{
    public override void WriteHeader() { }
    public override void WritePacket(Packet p) => IO.Write(p.Data);
}

public sealed class NullMuxer : Muxer
{
    public override void WriteHeader() { }
    public override void WritePacket(Packet p) { }
}
