// The container API of the port: a simplified libavformat/avformat.h (LGPL-2.1-or-later).
using FFmpeg.Codec;
using FFmpeg.Util;

namespace FFmpeg.Format;

/// <summary>AVStreamParseType.</summary>
public enum ParseMode { None, Full, Headers, Timestamps, FullOnce, FullRaw }

[Flags]
public enum Disposition { None = 0, Default = 1, Dub = 2, Original = 4, Comment = 8, Lyrics = 16, Karaoke = 32, Forced = 64, HearingImpaired = 128, VisualImpaired = 256, CleanEffects = 512, AttachedPic = 1024 }

/// <summary>AVStream.</summary>
public sealed class MediaStream(int index)
{
    public int Index { get; } = index;
    public int Id;
    public CodecParameters Par = new();
    public Rational TimeBase = new(1, 90000);
    public long StartTime = FFConst.NoPts, Duration = FFConst.NoPts, FrameCount;
    public Rational SampleAspectRatio = new(0, 1), AvgFrameRate = new(0, 1), RealFrameRate = new(0, 1);
    public Disposition Disposition;
    public Dictionary<string, string> Metadata = [];
    /// <summary>Set by demuxers whose packets need splitting or inspection by a codec parser.</summary>
    public ParseMode NeedParsing;
    /// <summary>Demuxer private data.</summary>
    public object? Tag;
    /// <summary>Generic layer private state (DemuxPipeline.cs).</summary>
    internal StreamState? State;

    /// <summary>avpriv_set_pts_info.</summary>
    public void SetTimeBase(long num, long den) => TimeBase = Rational.Reduce(num, den);
}

[Flags]
public enum SeekFlags { None = 0, Backward = 1, Byte = 2, Any = 4, Frame = 8 }

/// <summary>AVInputFormat instance. Implementations add streams in ReadHeader (or later) and fill packets in ReadPacket.</summary>
public abstract partial class Demuxer : IDisposable
{
    public IOReader IO { get; internal set; } = null!;
    public string Url { get; internal set; } = "";
    public CodecOptions Options { get; internal set; } = [];
    public List<MediaStream> Streams { get; } = [];
    public Dictionary<string, string> Metadata { get; } = [];
    /// <summary>In AV_TIME_BASE units, or NoPts.</summary>
    public long StartTime = FFConst.NoPts, Duration = FFConst.NoPts;
    public long BitRate;

    protected MediaStream NewStream()
    {
        var st = new MediaStream(Streams.Count);
        Streams.Add(st);
        return st;
    }

    /// <summary>Throw FFmpegException on invalid headers.</summary>
    public abstract void ReadHeader();
    /// <summary>Fills an empty packet (timestamps in the stream's TimeBase); false at end of file.</summary>
    public abstract bool ReadPacket(Packet pkt);
    /// <summary>Seeks to ts in the time base of the stream; false if unsupported.</summary>
    public virtual bool Seek(int streamIndex, long ts, SeekFlags flags) => false;
    public virtual void Dispose() => IO.Dispose();
}

/// <param name="Name">Comma separated short names, as in C.</param>
/// <param name="Extensions">Comma separated, without dots.</param>
/// <param name="Probe">Receives up to 1 MiB from the file start; returns 0..100 with C's scoring.</param>
public sealed record DemuxerInfo(string Name, string Extensions, Func<ReadOnlySpan<byte>, int>? Probe, Func<Demuxer> Create, bool NoFile = false)
{
    public bool MatchesExtension(string path) =>
        Extensions.Length > 0 && Extensions.Split(',').Contains(Path.GetExtension(path).TrimStart('.'), StringComparer.OrdinalIgnoreCase);
}

/// <summary>AVOutputFormat instance.</summary>
public abstract class Muxer : IDisposable
{
    public IOWriter IO { get; internal set; } = null!;
    public string Url { get; internal set; } = "";
    public CodecOptions Options { get; internal set; } = [];
    public List<MediaStream> Streams { get; } = [];
    public Dictionary<string, string> Metadata { get; } = [];
    /// <summary>-bitexact / -fflags +bitexact: do not write version strings, random ids or dates.</summary>
    public bool BitExact => Options.BitExact;

    public MediaStream AddStream(CodecParameters par, Rational timeBase)
    {
        var st = new MediaStream(Streams.Count) { Par = par, TimeBase = timeBase };
        Streams.Add(st);
        return st;
    }

    /// <summary>May change stream TimeBase; the caller rescales packets to the TimeBase in effect after this call.</summary>
    public abstract void WriteHeader();
    /// <summary>Packets arrive interleaved by dts. The muxer must not keep the packet without Ref.</summary>
    public abstract void WritePacket(Packet pkt);
    public virtual void WriteTrailer() { }
    public virtual void Dispose() => IO.Dispose();
}

public sealed record MuxerInfo(string Name, string Extensions, CodecId VideoCodec, CodecId AudioCodec, Func<Muxer> Create, bool NoFile = false);

public static class FormatRegistry
{
    private static readonly List<DemuxerInfo> s_demuxers = [];
    private static readonly List<MuxerInfo> s_muxers = [];
    static FormatRegistry() => Registration.RegisterAll();

    public static void Add(DemuxerInfo d) => s_demuxers.Add(d);
    public static void Add(MuxerInfo m) => s_muxers.Add(m);
    public static IReadOnlyList<DemuxerInfo> Demuxers => s_demuxers;
    public static IReadOnlyList<MuxerInfo> Muxers => s_muxers;
    public static DemuxerInfo? FindDemuxer(string name) => s_demuxers.Find(d => d.Name.Split(',').Contains(name));
    public static MuxerInfo? FindMuxer(string name) => s_muxers.Find(m => m.Name.Split(',').Contains(name));
    public static MuxerInfo? GuessMuxer(string path)
    {
        var ext = Path.GetExtension(path).TrimStart('.');
        return ext.Length == 0 ? null : s_muxers.Find(m => m.Extensions.Split(',').Contains(ext, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>avformat_open_input: probes (unless a format name is forced), creates the demuxer and reads the header.</summary>
    public static Demuxer Open(string url, string? format = null, CodecOptions? options = null)
    {
        DemuxerInfo? info = format is null ? null : FindDemuxer(format) ?? throw new FFmpegException(ErrorCode.DemuxerNotFound, $"unknown input format '{format}'");
        if (info is null && !File.Exists(url)) info = s_demuxers.Find(d => d.NoFile && d.MatchesExtension(url));
        var io = info is { NoFile: true } ? new IOReader(Stream.Null) : IOReader.OpenFile(url);
        try
        {
            info ??= Probe(io, url) ?? throw FFmpegException.InvalidData($"{url}: Invalid data found when processing input");
            var d = info.Create();
            (d.IO, d.Url, d.Options) = (io, url, options ?? []);
            d.ReadHeader();
            d.FindStreamInfo();
            return d;
        }
        catch
        {
            io.Dispose();
            throw;
        }
    }

    /// <summary>av_probe_input_format3 with growing buffers.</summary>
    public static DemuxerInfo? Probe(IOReader io, string url)
    {
        for (int size = 2048; ; size *= 2)
        {
            var data = io.Peek(size);
            bool last = data.Length < size || size >= 1 << 20;
            DemuxerInfo? best = null;
            int bestScore = 0;
            foreach (var d in s_demuxers)
            {
                int score = d.Probe?.Invoke(data) ?? 0;
                if (d.MatchesExtension(url)) score = d.Probe is null ? Math.Max(score, 50) : score > 0 ? Math.Max(score, data.Length >= 2048 ? 1 : 25) : score;
                if (score > bestScore) (best, bestScore) = (d, score);
            }
            if (bestScore > (last ? 0 : 25)) return best;
            if (last) return null;
        }
    }

    public static Muxer CreateMuxer(string url, string? format = null, CodecOptions? options = null)
    {
        var info = (format is null ? GuessMuxer(url) : FindMuxer(format)) ?? throw new FFmpegException(ErrorCode.MuxerNotFound, $"no muxer for {format ?? url}");
        var m = info.Create();
        (m.IO, m.Url, m.Options) = (info.NoFile ? new IOWriter(Stream.Null) : IOWriter.CreateFile(url), url, options ?? []);
        return m;
    }
}
