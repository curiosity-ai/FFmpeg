// Port of libavformat/webm_chunk.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Format.Images;
using SharpFF.Format.Mux;
using SharpFF.Util;

namespace SharpFF.Format.Segmenting;

/// <summary>One WebM stream as a header file and numbered cluster files, for live DASH.</summary>
internal sealed class WebmChunkMuxer : Muxer
{
    private ChildMuxer _child = null!;
    private readonly DynBuffer _buf = new();
    private bool _open;
    private int _duration, _index;
    private long _written, _prevPts = FFConst.NoPts;

    public override bool TsNonStrict => true;
    public override bool TsNegative => false;

    public override void WriteHeader()
    {
        if (Image2Demuxer.FrameFileName(Url, 0, false) is null) throw SharpFFException.InvalidArgument($"Invalid chunk filename template '{Url}'");
        if (Streams.Count != 1) throw SharpFFException.InvalidArgument("webm_chunk supports exactly one stream");
        string header = Options.Text("header") ?? throw SharpFFException.InvalidArgument("No header filename provided");
        (_duration, _index) = (Options.Int("audio_chunk_duration", 5000, 0), Options.Int("chunk_start_index", 0, 0));
        _child = new(this, FormatRegistry.FindMuxer("webm")!, header, new() { ["dash"] = "1", ["cluster_time_limit"] = _duration.ToString(), ["live"] = "1" });
        _child.Mux.AvoidNegativeTs = AvoidNegativeTs;
        var inner = _child.Clone(Streams[0]);
        _child.OpenFile(false);
        _child.WriteHeader();
        Streams[0].SetTimeBase(inner.TimeBase.Num, inner.TimeBase.Den);
        (AvoidNegativeTs, AvoidNegativeTsUsePts, Streams[0].LowestTsAllowed) = (_child.Mux.AvoidNegativeTs, _child.Mux.AvoidNegativeTsUsePts, inner.LowestTsAllowed);
        _child.Mux.AvoidNegativeTs = 0;
        inner.LowestTsAllowed = 0;
        _child.ResetWriter();
        _child.SetOutput(null);
    }

    public override PacketFilter? CheckBitstream(MediaStream st, Packet pkt, out bool done)
    {
        done = true;
        return null;
    }

    private void Start()
    {
        _buf.Reset();
        _child.SetOutput(_buf.IO);
        _open = true;
        _index++;
    }

    private void End(bool flush)
    {
        if (!_open) return;
        if (flush) _child.Flush();
        _open = false;
        string name = Image2Demuxer.FrameFileName(Url, _index - 1, false) ?? throw SharpFFException.InvalidArgument($"Invalid chunk filename template '{Url}'");
        using (var io = IOWriter.CreateFile(name)) io.Write(_buf.Data);
        _child.SetOutput(null);
    }

    public override void WritePacket(Packet pkt)
    {
        var st = Streams[0];
        bool audio = st.Par.CodecType == MediaType.Audio;
        if (audio)
        {
            if (_prevPts != FFConst.NoPts) _written += MathUtil.RescaleQ(pkt.Pts - _prevPts, st.TimeBase, new(1, 1000));
            _prevPts = pkt.Pts;
        }
        if (!_open || st.Par.CodecType == MediaType.Video && pkt.IsKey || audio && (ulong)_written >= (ulong)_duration)
        {
            _written = 0;
            End(true);
            Start();
        }
        _child.Writer.WriteChained(0, pkt, st.TimeBase, false);
    }

    public override void WriteTrailer()
    {
        if (!_open) Start();
        _child.WriteTrailer();
        End(false);
    }

    public override void Dispose()
    {
        _child?.Dispose();
        _buf.Dispose();
        base.Dispose();
    }
}
