// Ports of libavformat/framehash.c, framecrcenc.c, hashenc.c, crcenc.c, rawenc.c and nullenc.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Core;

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
        if (Streams.Count > 0 && !BitExact) IO.WriteUtf8("#software: SharpFF\n");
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
            if (st.Par.HasExtraData)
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

/// <summary>hashenc.c: "framehash", "streamhash" and "hash" with SHA256, "framemd5" and "md5" with MD5.</summary>
public abstract class HashBase(string defaultHash) : FrameHashBase
{
    private protected HashContext Context = null!;
    private protected int Version = 2;
    private protected string HashName = "";

    private protected void Init()
    {
        Context = new(HashName = Options.GetValueOrDefault("hash", defaultHash));
        if ((Version = Options.GetInt("format_version", 2)) is < 1 or > 2) throw SharpFFException.InvalidArgument("format_version must be 1 or 2");
    }

    private protected string Hash(ReadOnlySpan<byte> d)
    {
        Context.Update(d);
        return Context.FinalHex();
    }

    private protected void WriteFormat(string what)
    {
        IO.WriteUtf8($"#format: {what} checksums\n#version: {Version}\n#hash: {Context.Name}\n");
        foreach (var st in Streams)
            if (st.Par.HasExtraData) IO.WriteUtf8($"#extradata {st.Index}, {st.Par.ExtraData.Length,31}, {Hash(st.Par.ExtraData)}\n");
        WriteStreamHeaders();
    }

    private protected void WriteSideData(List<SideData>? sd)
    {
        if (sd is not { Count: > 0 }) return;
        IO.WriteUtf8($", S={sd.Count}");
        foreach (var s in sd) IO.WriteUtf8($", {s.Data.Length,8}, {Hash(s.Type is >= 32 and <= 34 ? [] : s.Data)}"); // IAMF parameters are not hashed
    }
}

public sealed class FrameHashMuxer(string hash) : HashBase(hash)
{
    public override void WriteHeader()
    {
        Init();
        WriteFormat("frame");
        IO.WriteUtf8("#stream#, dts,        pts, duration,     size, hash\n");
    }

    public override void WritePacket(Packet p)
    {
        IO.WriteUtf8($"{p.StreamIndex}, {p.Dts,10}, {p.Pts,10}, {p.Duration,8}, {p.Size,8}, {Hash(p.Data)}");
        if (Version > 1) WriteSideData(p.SideData);
        IO.WriteUtf8("\n");
    }
}

public sealed class StreamHashMuxer() : HashBase("sha256")
{
    private (HashContext Hash, long Size)[] _s = [];

    public override void WriteHeader()
    {
        Init();
        _s = [.. Streams.Select(_ => (new HashContext(HashName), 0L))];
        if (Version < 2) return;
        WriteFormat("stream");
        IO.WriteUtf8("#stream#, size, hash\n");
    }

    public override void WritePacket(Packet p)
    {
        ref var s = ref _s[p.StreamIndex];
        s.Hash.Update(p.Data);
        s.Size += p.Size;
    }

    public override void WriteTrailer()
    {
        foreach (var st in Streams)
        {
            var (h, size) = _s[st.Index];
            char type = st.Par.CodecType switch { MediaType.Video => 'v', MediaType.Audio => 'a', MediaType.Data => 'd', MediaType.Subtitle => 's', MediaType.Attachment => 't', _ => '?' };
            IO.WriteUtf8(Version < 2 ? $"{st.Index},{type},{h.Name}=" : $"{st.Index}, {size,11}, ");
            IO.WriteUtf8(h.FinalHex());
            if (Version >= 2) WriteSideData(st.Par.SideData);
            IO.WriteUtf8("\n");
        }
    }
}

/// <summary>One hash over all packets.</summary>
public sealed class HashMuxer(string hash) : HashBase(hash)
{
    public override void WriteHeader() => Init();
    public override void WritePacket(Packet p) => Context.Update(p.Data);
    public override void WriteTrailer() => IO.WriteUtf8($"{Context.Name}={Context.FinalHex()}\n");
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

/// <summary>uncodedframecrcenc.c: it accepts frames only, so every packet is an error, also in C.</summary>
public sealed class UncodedFrameCrcMuxer : FrameHashBase
{
    public override void WriteHeader() => WriteStreamHeaders();
    public override void WritePacket(Packet p) => throw SharpFFException.NotSupported("Function not implemented");
}
