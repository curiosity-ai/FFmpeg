// Port of what libavformat/{segment,tee,fifo,hlsenc,dashenc,webm_chunk}.c do to run a muxer inside a muxer (LGPL-2.1-or-later).
using FFmpeg.Codec;
using FFmpeg.Format.Mux;
using FFmpeg.Format.Riff;
using FFmpeg.Util;

namespace FFmpeg.Format.Segmenting;

/// <summary>A muxer whose streams are copies of (some of) the streams of an outer muxer.</summary>
internal sealed class ChildMuxer : IDisposable
{
    public readonly Muxer Mux;
    public readonly MuxerInfo Info;
    private PacketWriter? _writer;
    private bool _open;
    /// <summary>-fflags -autobsf: the outer muxer runs the bitstream filters.</summary>
    public bool Filters = true;

    public ChildMuxer(Muxer outer, MuxerInfo info, string url, CodecOptions? options = null)
    {
        Info = info;
        Mux = info.Create();
        (Mux.Url, Mux.Options, Mux.IO) = (url, options is null ? [] : Copy(options), null!);
        if (outer.BitExact) Mux.Options.TryAdd("bitexact", "1");
        foreach (string s in (ReadOnlySpan<string>)["strict", "max_delay"]) if (outer.Options.TryGetValue(s, out var v)) Mux.Options.TryAdd(s, v);
        if (Mux.Options.TryGetValue("max_interleave_delta", out var delta) && long.TryParse(delta, out long d)) Mux.MaxInterleaveDelta = d;
        Mux.AvoidNegativeTs = Mux.Options.Enum("avoid_negative_ts", -1, ("auto", -1), ("disabled", 0), ("make_non_negative", 1), ("make_zero", 2));
        foreach (var (k, v) in outer.Metadata) Mux.Metadata[k] = v;
    }

    public static CodecOptions Copy(CodecOptions o)
    {
        var d = new CodecOptions();
        foreach (var (k, v) in o) d[k] = v;
        return d;
    }

    /// <summary>av_guess_format.</summary>
    public static MuxerInfo Guess(string? format, string url) =>
        (format is null ? FormatRegistry.GuessMuxer(url) : FormatRegistry.FindMuxer(format)) ?? throw new FFmpegException(ErrorCode.MuxerNotFound, $"Unable to find a suitable output format for '{url}'");

    /// <summary>ff_stream_clone.</summary>
    public MediaStream Clone(MediaStream s)
    {
        var st = Mux.AddStream(s.Par.Clone(), s.TimeBase);
        (st.Id, st.SampleAspectRatio, st.AvgFrameRate, st.RealFrameRate, st.Disposition, st.Duration, st.StartTime) =
            (s.Id, s.SampleAspectRatio, s.AvgFrameRate, s.RealFrameRate, s.Disposition, s.Duration, s.StartTime);
        st.Metadata = new(s.Metadata);
        return st;
    }

    public void CloneAll(Muxer outer)
    {
        foreach (var s in outer.Streams) Clone(s);
    }

    /// <summary>What muxers that write segments do to codec tags the inner muxer does not know.</summary>
    public void DropForeignTags()
    {
        if (Mux.TagTables is not { } tables) return;
        foreach (var st in Mux.Streams)
            if (RiffTags.GetId(tables, st.Par.CodecTag) != st.Par.CodecId && RiffTags.FindTag(tables, st.Par.CodecId) is not (null or 0 or > int.MaxValue)) st.Par.CodecTag = 0;
    }

    public void OpenFile(bool seekable = true)
    {
        Close();
        Mux.IO = Info.NoFile ? new(Stream.Null) : IOWriter.CreateFile(Mux.Url);
        if (!seekable) Mux.IO.DisableSeek();
        _open = true;
    }

    /// <summary>Another writer, which the muxer does not own, or none.</summary>
    public void SetOutput(IOWriter? io)
    {
        Close();
        Mux.IO = io!;
    }

    public void WriteHeader()
    {
        if (Mux.TagTables is { } tables)
            foreach (var st in Mux.Streams)
            {
                var par = st.Par;
                if (par.CodecTag == 0 || RiffTags.IsValid(tables, par, FormatUtil.Strictness(Mux.Options) >= 0)) continue;
                if (par.CodecId == CodecId.Rawvideo && (RiffTags.FindTag(tables, par.CodecId) ?? 0) is 0 or 0x20776172) par.CodecTag = 0;
                else throw FFmpegException.InvalidData($"Tag 0x{par.CodecTag:x8} incompatible with output codec id '{(int)par.CodecId}'");
            }
        MuxInit.Prepare(Mux);
        Mux.WriteHeader();
        _writer = new(Mux, 0, Filters);
    }

    /// <summary>For changes of avoid_negative_ts after the header.</summary>
    public void ResetWriter()
    {
        _writer?.Dispose();
        _writer = new(Mux, 0, Filters);
    }

    public PacketWriter Writer => _writer!;
    public bool HeaderWritten => _writer is not null;

    /// <summary>av_write_frame without a packet.</summary>
    public bool Flush() => Mux.FlushPackets();

    /// <summary>av_write_trailer.</summary>
    public void WriteTrailer()
    {
        _writer!.Flush();
        Mux.WriteTrailer();
        Mux.IO?.Flush();
        _writer.Dispose();
        _writer = null;
    }

    public void Close()
    {
        if (_open) Mux.IO.Dispose();
        _open = false;
    }

    public void Dispose()
    {
        _writer?.Dispose();
        _writer = null;
        if (!_open) Mux.IO = new(Stream.Null);
        _open = false;
        Mux.Dispose();
    }
}
