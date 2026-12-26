using FFmpeg.Codec;
using FFmpeg.Format;
using FFmpeg.Transcode;
using FFmpeg.Util;

namespace FFmpeg.Fluent;

/// <summary>What is known about a file without decoding all of it.</summary>
public sealed class MediaInfo
{
    /// <summary>Names of the container, such as "mov,mp4,m4a,3gp,3g2,mj2".</summary>
    public required string Format { get; init; }
    /// <summary>Null when it is not known.</summary>
    public required TimeSpan? Duration { get; init; }
    /// <summary>First timestamp; null when it is not known.</summary>
    public required TimeSpan? StartTime { get; init; }
    /// <summary>Bits per second of the whole file; null when it is not known.</summary>
    public required long? BitRate { get; init; }
    /// <summary>Such as "title".</summary>
    public required IReadOnlyDictionary<string, string> Tags { get; init; }
    /// <summary>All streams in the order of the file.</summary>
    public required IReadOnlyList<MediaStreamInfo> Streams { get; init; }
    /// <summary>All chapters.</summary>
    public required IReadOnlyList<MediaChapter> Chapters { get; init; }

    /// <summary>The streams with pictures, including covers.</summary>
    public IEnumerable<VideoStreamInfo> VideoStreams => Streams.OfType<VideoStreamInfo>();
    /// <summary>The streams with sound.</summary>
    public IEnumerable<AudioStreamInfo> AudioStreams => Streams.OfType<AudioStreamInfo>();
    /// <summary>The streams with subtitles.</summary>
    public IEnumerable<SubtitleStreamInfo> SubtitleStreams => Streams.OfType<SubtitleStreamInfo>();
    /// <summary>The first stream with pictures that is not a cover; null when there is none.</summary>
    public VideoStreamInfo? Video => VideoStreams.FirstOrDefault(static s => !s.IsCover);
    /// <summary>The first stream with sound; null when there is none.</summary>
    public AudioStreamInfo? Audio => AudioStreams.FirstOrDefault();

    internal static MediaInfo Read(Func<Demuxer> open, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var messages = new List<MediaMessage>();
        using var _ = Log.Capture(LogLevel.Warning, (l, t) => { lock (messages) messages.Add(new((MediaLogLevel)l, t)); });
        try
        {
            using var io = IOCancellation.Use(token);
            using var d = open();
            token.ThrowIfCancellationRequested();
            if (d.DataIsBehind) throw InputFile.IndexAtEnd(); // the size of the picture and more can be missing
            return new()
            {
                Format = d.Name,
                Duration = Time(d.Duration, Rational.TimeBaseQ),
                StartTime = Time(d.StartTime, Rational.TimeBaseQ),
                BitRate = d.BitRate > 0 ? d.BitRate : null,
                Tags = Copy(d.Metadata),
                Streams = [.. d.Streams.Select(MediaStreamInfo.Of)],
                Chapters = [.. d.Chapters.Select(static c => new MediaChapter(Time(c.Start, c.TimeBase) ?? default, Time(c.End, c.TimeBase) ?? default, c.Metadata.GetValueOrDefault("title"), Copy(c.Metadata)))],
            };
        }
        catch (Exception e) when (Work.IsCancellation(e, token)) { throw Work.Cancelled(e, token); }
        catch (Exception e) when (ExitStatus.Of(e) != 0) { throw new MediaException(e.Message, MediaErrors.Of(e), [], messages, e); }
    }

    internal static TimeSpan? Time(long t, Rational tb) => t == FFConst.NoPts || !tb.IsValidTimeBase ? null : TimeSpan.FromTicks(MathUtil.RescaleQ(t, tb, new(1, (int)TimeSpan.TicksPerSecond)));
    internal static IReadOnlyDictionary<string, string> Copy(Dictionary<string, string> d) => new Dictionary<string, string>(d, StringComparer.OrdinalIgnoreCase);
}

/// <summary>A chapter.</summary>
/// <param name="Start">Where it starts.</param>
/// <param name="End">Where it ends.</param>
/// <param name="Title">Null when it has none.</param>
/// <param name="Tags">All tags.</param>
public sealed record MediaChapter(TimeSpan Start, TimeSpan End, string? Title, IReadOnlyDictionary<string, string> Tags);

/// <summary>A stream of a file.</summary>
public class MediaStreamInfo
{
    private readonly MediaStream _st;
    private protected CodecParameters Par => _st.Par;

    private protected MediaStreamInfo(MediaStream st) => (_st, Tags) = (st, MediaInfo.Copy(st.Metadata));

    internal static MediaStreamInfo Of(MediaStream st) => st.Par.CodecType switch
    {
        MediaType.Video => new VideoStreamInfo(st), MediaType.Audio => new AudioStreamInfo(st), MediaType.Subtitle => new SubtitleStreamInfo(st), _ => new MediaStreamInfo(st),
    };

    /// <summary>0 for the first stream of the file.</summary>
    public int Index => _st.Index;
    /// <summary>Null for a kind that FFmpeg does not know.</summary>
    public StreamKind? Kind => Par.CodecType switch
    {
        MediaType.Video => StreamKind.Video, MediaType.Audio => StreamKind.Audio, MediaType.Subtitle => StreamKind.Subtitle, MediaType.Data => StreamKind.Data,
        MediaType.Attachment => StreamKind.Attachment, _ => null,
    };
    /// <summary>Name of the codec, such as "h264".</summary>
    public string Codec => CodecDescriptors.GetName(Par.CodecId);
    /// <summary>Such as "H.264 / AVC / MPEG-4 AVC / MPEG-4 part 10".</summary>
    public string? CodecDescription => CodecDescriptors.TryGet(Par.CodecId)?.LongName;
    /// <summary>Such as "High"; null when it is not known.</summary>
    public string? Profile => ProbeTables.Profile(Par.CodecId, Par.Profile);
    /// <summary>Whether the port can decode it.</summary>
    public bool CanDecode => CodecRegistry.FindDecoder(Par.CodecId) is not null && !CodecPolicy.IsBlocked(Par.CodecId) || FFmpeg.Codec.SubtitleRegistry.FindDecoder(Par.CodecId) is not null;
    /// <summary>Bits per second; null when it is not known.</summary>
    public long? BitRate => Par.BitRate > 0 ? Par.BitRate : null;
    /// <summary>Null when it is not known.</summary>
    public TimeSpan? Duration => MediaInfo.Time(_st.Duration, _st.TimeBase);
    /// <summary>First timestamp; null when it is not known.</summary>
    public TimeSpan? StartTime => MediaInfo.Time(_st.StartTime, _st.TimeBase);
    /// <summary>Three letters, such as "eng"; null when it is not known.</summary>
    public string? Language => Tags.GetValueOrDefault("language");
    /// <summary>Whether players should choose it.</summary>
    public bool IsDefault => (_st.Disposition & Disposition.Default) != 0;
    /// <summary>All tags.</summary>
    public IReadOnlyDictionary<string, string> Tags { get; }

    private protected MediaStream Stream => _st;
}

/// <summary>A stream with pictures.</summary>
public sealed class VideoStreamInfo : MediaStreamInfo
{
    internal VideoStreamInfo(MediaStream st) : base(st) { }

    /// <summary>In pixels, before <see cref="Rotation"/>.</summary>
    public int Width => Par.Width;
    /// <summary>In pixels, before <see cref="Rotation"/>.</summary>
    public int Height => Par.Height;
    /// <summary>Pictures per second; 0 when it is not known.</summary>
    public double FrameRate => Rate is { Num: > 0, Den: > 0 } r ? r.ToDouble() : 0;
    /// <summary>The same as a fraction, such as (30000, 1001).</summary>
    public (int Numerator, int Denominator) FrameRateFraction => (Rate.Num, Rate.Den);
    private Rational Rate => Stream.AvgFrameRate is { Num: > 0, Den: > 0 } a ? a : Stream.RealFrameRate;
    /// <summary>Number of pictures according to the container; null when it does not say.</summary>
    public long? FrameCount => Stream.FrameCount > 0 ? Stream.FrameCount : null;
    /// <summary>Such as "yuv420p"; null when it is not known.</summary>
    public string? PixelFormat => Par.PixelFormat == Util.PixelFormat.None ? null : PixelFormats.GetName(Par.PixelFormat);
    /// <summary>Bits of one component; 0 when it is not known.</summary>
    public int BitDepth => PixelFormats.TryGet(Par.PixelFormat)?.Comp[0].Depth ?? 0;
    /// <summary>Such as "bt709"; null when it is not known.</summary>
    public string? ColorSpace => Known(ProbeTables.ColorSpace(Par.ColorSpace));
    /// <summary>Such as "smpte2084" for HDR10; null when it is not known.</summary>
    public string? ColorTransfer => Known(ProbeTables.ColorTransfer(Par.ColorTransfer));
    /// <summary>Such as "bt2020"; null when it is not known.</summary>
    public string? ColorPrimaries => Known(ProbeTables.ColorPrimaries(Par.ColorPrimaries));
    private static string? Known(string? s) => s is "unknown" or "unspecified" ? null : s;
    /// <summary>Shape in which it is shown, width by height, before <see cref="Rotation"/>.</summary>
    public double AspectRatio
    {
        get
        {
            var sar = Stream.SampleAspectRatio is { Num: > 0, Den: > 0 } a ? a : Par.SampleAspectRatio;
            return Height == 0 ? 0 : (double)Width / Height * (sar is { Num: > 0, Den: > 0 } ? sar.ToDouble() : 1);
        }
    }
    /// <summary>How far players turn it to the right: 0, 90, 180 or 270 as a rule.</summary>
    public double Rotation
    {
        get
        {
            var m = Par.SideData.Find(static s => s.Type == PacketSideDataType.Displaymatrix)?.Data;
            double r = m is { Length: >= 36 } ? DisplayMatrix.Rotation(m) : 0;
            return double.IsFinite(r) ? (r % 360 + 360) % 360 : 0;
        }
    }
    /// <summary>Whether it is a picture that belongs to the file, not a video.</summary>
    public bool IsCover => (Stream.Disposition & Disposition.AttachedPic) != 0;
}

/// <summary>A stream with sound.</summary>
public sealed class AudioStreamInfo : MediaStreamInfo
{
    internal AudioStreamInfo(MediaStream st) : base(st) { }

    /// <summary>Samples per second.</summary>
    public int SampleRate => Par.SampleRate;
    /// <summary>Number of channels.</summary>
    public int Channels => Par.ChannelLayout.Channels;
    /// <summary>Such as "stereo" or "5.1(side)"; null when only the number of channels is known.</summary>
    public string? ChannelLayout => Par.ChannelLayout.Order == ChannelOrder.Unspecified ? null : Par.ChannelLayout.ToString();
    /// <summary>Such as "fltp"; null when it is not known.</summary>
    public string? SampleFormat => Par.SampleFormat == Util.SampleFormat.None ? null : Par.SampleFormat.ToString().ToLowerInvariant();
}

/// <summary>A stream with subtitles.</summary>
public sealed class SubtitleStreamInfo : MediaStreamInfo
{
    internal SubtitleStreamInfo(MediaStream st) : base(st) { }

    /// <summary>Whether it has text and not pictures.</summary>
    public bool IsText => CodecDescriptors.TryGet(Par.CodecId) is { } d && (d.Props & CodecProps.TextSub) != 0;
    /// <summary>Whether players should always show it.</summary>
    public bool IsForced => (Stream.Disposition & Disposition.Forced) != 0;
}
