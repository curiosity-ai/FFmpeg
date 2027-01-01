// Port of what libavformat/{segment,tee,fifo,hlsenc,dashenc,webm_chunk}.c do to run a muxer inside a muxer (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Format.Mux;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Segmenting;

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
        Mux.NoTimestamps = info.NoTimestamps;
        if (outer.BitExact) Mux.Options.TryAdd("bitexact", "1");
        if (outer.Options.TryGetValue("fflags", out var flags))
            Mux.Options["fflags"] = Mux.Options.TryGetValue("fflags", out var own) ? own.StartsWith('+') || own.StartsWith('-') ? flags + own : own : flags;
        foreach (string s in (ReadOnlySpan<string>)["strict", "max_delay"]) if (outer.Options.TryGetValue(s, out var v)) Mux.Options.TryAdd(s, v);
        Mux.MaxInterleaveDelta = Mux.Options.Long("max_interleave_delta", Mux.MaxInterleaveDelta, 0);
        Mux.AvoidNegativeTs = Mux.Options.Enum("avoid_negative_ts", -1, ("auto", -1), ("disabled", 0), ("make_non_negative", 1), ("make_zero", 2));
        foreach (var (k, v) in outer.Metadata) Meta.Set(Mux.Metadata, k, v);
    }

    public static CodecOptions Copy(CodecOptions o)
    {
        var d = new CodecOptions();
        foreach (var (k, v) in o) d[k] = v;
        return d;
    }

    /// <summary>av_guess_format.</summary>
    public static MuxerInfo Guess(string? format, string url) =>
        (format is null ? FormatRegistry.GuessMuxer(url) : FormatRegistry.FindMuxer(format)) ?? throw new SharpFFException(ErrorCode.MuxerNotFound, $"Unable to find a suitable output format for '{url}'");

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

    /// <summary>av_program_copy for all programs. The streams are matched by id, or if the ids are not unique by index.</summary>
    public void ClonePrograms(Muxer outer)
    {
        var ids = new HashSet<int>();
        bool byId = outer.Streams.TrueForAll(s => s.Id != 0 && ids.Add(s.Id));
        foreach (var p in outer.Programs)
        {
            if (outer.Programs.FindAll(x => x.Id == p.Id).Count > 1) throw SharpFFException.InvalidArgument($"multiple programs found in source with same id 0x{p.Id:x4}. Not copying.");
            var q = new MediaProgram(p.Id) { PmtPid = p.PmtPid, PcrPid = p.PcrPid, PmtVersion = p.PmtVersion, Metadata = new(p.Metadata) };
            for (int i = 0; i < Mux.Streams.Count; i++)
                if (p.StreamIndexes.Exists(x => byId ? outer.Streams[x].Id == Mux.Streams[i].Id : x == i)) q.StreamIndexes.Add(i);
            Mux.Programs.Add(q);
        }
    }

    /// <summary>What avformat_write_header leaves in the options is an error for most muxers that hand options on.</summary>
    public void CheckOptions(CodecOptions options, ErrorCode error = ErrorCode.InvalidArgument)
    {
        if (MuxerOptions.Unknown(Info.Name, options.Keys) is { } name) throw new SharpFFException(error, $"Unknown option '{name}' of the {Info.Name} muxer");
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
        if (Mux.Streams.Count == 0 && !Info.NoStreams) throw SharpFFException.InvalidArgument("No streams to mux were specified");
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
    /// <summary>A file is open: the last one may have ended with an error.</summary>
    public bool IsOpen => _open;
    public bool HeaderWritten => _writer is not null;

    /// <summary>av_write_frame without a packet.</summary>
    public bool Flush() => Mux.FlushPackets();

    /// <summary>av_write_trailer.</summary>
    public void WriteTrailer()
    {
        try { _writer!.Flush(); }
        catch (SharpFFException)
        {
            try { Mux.WriteTrailer(); }
            catch (Exception x) when (x is SharpFFException or IOException) { }
            throw;
        }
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
