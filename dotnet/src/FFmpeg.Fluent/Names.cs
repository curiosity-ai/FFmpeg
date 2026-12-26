namespace FFmpeg.Fluent;

/// <summary>A video encoder. Any encoder of the port can be given by name: <c>(VideoCodec)"cinepak"</c>; <see cref="Media.VideoEncoders"/> lists them.</summary>
/// <param name="Name">Name of the encoder as in FFmpeg.</param>
public readonly record struct VideoCodec(string Name)
{
    /// <summary>H.264, by the port of OpenH264. It may need a patent licence, see <see cref="MediaPatents"/>.</summary>
    public static VideoCodec H264 => new("libopenh264");
    /// <summary>H.265 (HEVC), 8 bit 4:2:0, by the port of kvazaar. It needs the package FFmpeg.Codec.Hevc and a call of <c>HevcCodec.Register()</c>, and may need a patent licence, see <see cref="MediaPatents"/>.</summary>
    public static VideoCodec H265 => new("libkvazaar");
    /// <summary>VP8, by the port of libvpx.</summary>
    public static VideoCodec Vp8 => new("libvpx");
    /// <summary>VP9, by the port of libvpx. It may need a patent licence, see <see cref="MediaPatents"/>.</summary>
    public static VideoCodec Vp9 => new("libvpx-vp9");
    /// <summary>MPEG-4 Part 2: what MP4 files get if you name no codec, as in FFmpeg.</summary>
    public static VideoCodec Mpeg4 => new("mpeg4");
    /// <summary>MPEG-1.</summary>
    public static VideoCodec Mpeg1 => new("mpeg1video");
    /// <summary>MPEG-2.</summary>
    public static VideoCodec Mpeg2 => new("mpeg2video");
    /// <summary>Motion JPEG.</summary>
    public static VideoCodec Mjpeg => new("mjpeg");
    /// <summary>Apple ProRes.</summary>
    public static VideoCodec ProRes => new("prores_ks");
    /// <summary>Avid DNxHD and DNxHR.</summary>
    public static VideoCodec DnxHd => new("dnxhd");
    /// <summary>GoPro CineForm.</summary>
    public static VideoCodec CineForm => new("cfhd");
    /// <summary>FFV1, lossless.</summary>
    public static VideoCodec Ffv1 => new("ffv1");
    /// <summary>HuffYUV with the extensions of FFmpeg, lossless.</summary>
    public static VideoCodec FfvHuff => new("ffvhuff");
    /// <summary>Ut Video, lossless.</summary>
    public static VideoCodec UtVideo => new("utvideo");
    /// <summary>MagicYUV, lossless.</summary>
    public static VideoCodec MagicYuv => new("magicyuv");
    /// <summary>JPEG 2000.</summary>
    public static VideoCodec Jpeg2000 => new("jpeg2000");
    /// <summary>SMPTE VC-2.</summary>
    public static VideoCodec Vc2 => new("vc2");
    /// <summary>H.263.</summary>
    public static VideoCodec H263 => new("h263");
    /// <summary>Windows Media Video 8.</summary>
    public static VideoCodec Wmv2 => new("wmv2");
    /// <summary>PNG.</summary>
    public static VideoCodec Png => new("png");
    /// <summary>GIF.</summary>
    public static VideoCodec Gif => new("gif");
    /// <summary>Uncompressed.</summary>
    public static VideoCodec Raw => new("rawvideo");
    /// <summary>No encoding: the packets are taken over as they are.</summary>
    public static VideoCodec Copy => new("copy");

    /// <summary>An encoder by name.</summary>
    public static implicit operator VideoCodec(string name) => new(name);
    /// <inheritdoc/>
    public override string ToString() => Name;
}

/// <summary>An audio encoder. Any encoder of the port can be given by name; <see cref="Media.AudioEncoders"/> lists them.</summary>
/// <param name="Name">Name of the encoder as in FFmpeg.</param>
public readonly record struct AudioCodec(string Name)
{
    /// <summary>AAC-LC.</summary>
    public static AudioCodec Aac => new("aac");
    /// <summary>MP3, by the port of LAME.</summary>
    public static AudioCodec Mp3 => new("libmp3lame");
    /// <summary>MPEG-1 layer II.</summary>
    public static AudioCodec Mp2 => new("mp2");
    /// <summary>Dolby Digital.</summary>
    public static AudioCodec Ac3 => new("ac3");
    /// <summary>Dolby Digital Plus.</summary>
    public static AudioCodec Eac3 => new("eac3");
    /// <summary>Opus. FFmpeg calls its own encoder experimental, so it also needs <c>Option("strict", -2)</c>.</summary>
    public static AudioCodec Opus => new("opus");
    /// <summary>Vorbis. FFmpeg calls its own encoder experimental, so it also needs <c>Option("strict", -2)</c>.</summary>
    public static AudioCodec Vorbis => new("vorbis");
    /// <summary>FLAC, lossless.</summary>
    public static AudioCodec Flac => new("flac");
    /// <summary>Apple Lossless.</summary>
    public static AudioCodec Alac => new("alac");
    /// <summary>WavPack, lossless.</summary>
    public static AudioCodec WavPack => new("wavpack");
    /// <summary>True Audio, lossless.</summary>
    public static AudioCodec Tta => new("tta");
    /// <summary>Uncompressed, 16 bits.</summary>
    public static AudioCodec Pcm16 => new("pcm_s16le");
    /// <summary>Uncompressed, 24 bits.</summary>
    public static AudioCodec Pcm24 => new("pcm_s24le");
    /// <summary>Uncompressed, 32-bit floating point.</summary>
    public static AudioCodec PcmFloat => new("pcm_f32le");
    /// <summary>No encoding: the packets are taken over as they are.</summary>
    public static AudioCodec Copy => new("copy");

    /// <summary>An encoder by name.</summary>
    public static implicit operator AudioCodec(string name) => new(name);
    /// <inheritdoc/>
    public override string ToString() => Name;
}

/// <summary>A subtitle encoder. Any encoder of the port can be given by name; <see cref="Media.SubtitleEncoders"/> lists them.</summary>
/// <param name="Name">Name of the encoder as in FFmpeg.</param>
public readonly record struct SubtitleCodec(string Name)
{
    /// <summary>SubRip (.srt).</summary>
    public static SubtitleCodec SubRip => new("subrip");
    /// <summary>Advanced SubStation Alpha.</summary>
    public static SubtitleCodec Ass => new("ass");
    /// <summary>WebVTT.</summary>
    public static SubtitleCodec WebVtt => new("webvtt");
    /// <summary>The only text subtitles that MP4 can have.</summary>
    public static SubtitleCodec MovText => new("mov_text");
    /// <summary>DVB bitmap subtitles.</summary>
    public static SubtitleCodec DvbSub => new("dvbsub");
    /// <summary>DVD bitmap subtitles.</summary>
    public static SubtitleCodec DvdSub => new("dvdsub");
    /// <summary>No encoding: the packets are taken over as they are.</summary>
    public static SubtitleCodec Copy => new("copy");

    /// <summary>An encoder by name.</summary>
    public static implicit operator SubtitleCodec(string name) => new(name);
    /// <inheritdoc/>
    public override string ToString() => Name;
}

/// <summary>A container format. Any format of the port can be given by name; <see cref="Media.OutputFormats"/> and <see cref="Media.InputFormats"/> list them.</summary>
/// <param name="Name">Name of the format as in FFmpeg.</param>
public readonly record struct Container(string Name)
{
    /// <summary>MP4.</summary>
    public static Container Mp4 => new("mp4");
    /// <summary>QuickTime.</summary>
    public static Container Mov => new("mov");
    /// <summary>Matroska (.mkv).</summary>
    public static Container Matroska => new("matroska");
    /// <summary>WebM.</summary>
    public static Container WebM => new("webm");
    /// <summary>AVI.</summary>
    public static Container Avi => new("avi");
    /// <summary>MPEG transport stream.</summary>
    public static Container MpegTs => new("mpegts");
    /// <summary>NUT, which can hold any codec and be written to a pipe.</summary>
    public static Container Nut => new("nut");
    /// <summary>Ogg.</summary>
    public static Container Ogg => new("ogg");
    /// <summary>WAV.</summary>
    public static Container Wav => new("wav");
    /// <summary>FLAC.</summary>
    public static Container Flac => new("flac");
    /// <summary>AAC with ADTS headers.</summary>
    public static Container Adts => new("adts");
    /// <summary>GIF.</summary>
    public static Container Gif => new("gif");
    /// <summary>One image after the other, for streams.</summary>
    public static Container Images => new("image2pipe");
    /// <summary>HTTP live streaming: a playlist and its segments.</summary>
    public static Container Hls => new("hls");
    /// <summary>MPEG-DASH: a manifest and its segments.</summary>
    public static Container Dash => new("dash");
    /// <summary>Uncompressed pictures without a header.</summary>
    public static Container RawVideo => new("rawvideo");

    /// <summary>A format by name.</summary>
    public static implicit operator Container(string name) => new(name);
    /// <inheritdoc/>
    public override string ToString() => Name;
}

/// <summary>The kinds of streams.</summary>
public enum StreamKind
{
    /// <summary>Pictures.</summary>
    Video,
    /// <summary>Sound.</summary>
    Audio,
    /// <summary>Subtitles.</summary>
    Subtitle,
    /// <summary>Data that is not decoded.</summary>
    Data,
    /// <summary>Attached files, such as fonts in Matroska.</summary>
    Attachment,
}

internal static class StreamKinds
{
    public static string Letter(this StreamKind k) => k switch { StreamKind.Video => "v", StreamKind.Audio => "a", StreamKind.Subtitle => "s", StreamKind.Data => "d", _ => "t" };
}
