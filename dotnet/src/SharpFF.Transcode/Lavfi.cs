// Port of libavdevice/lavfi.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Filter;
using SharpFF.Format;
using SharpFF.Util;

namespace SharpFF.Transcode;

/// <summary>"-f lavfi -i GRAPH": the open outputs of a filter graph as input streams.</summary>
internal sealed class LavfiDemuxer : Demuxer
{
    private readonly FilterGraph _graph = new();
    /// <summary>Sinks by stream index.</summary>
    private BufferSink[] _sinks = [];
    /// <summary>The stream with the closed captions of each video stream ("out+subcc"); 0 = none.</summary>
    private int[] _captions = [];
    private byte[]? _caption;
    private int _captionStream;
    private long _captionPts;
    private const int A53Cc = 1;

    static LavfiDemuxer() => FormatRegistry.Add(new DemuxerInfo("lavfi", "", null, static () => new LavfiDemuxer(), NoFile: true));

    /// <summary>Makes the format known (once).</summary>
    public static void Register()
    {
        FilterGraph.ImageLoader = ImageFile.Load;
        MovieReader.Register();
    }

    public override void ReadHeader()
    {
        bool given = Options.TryGetValue("graph", out var g);
        if (Options.ContainsKey("dumpgraph")) throw SharpFFException.NotSupported("option -dumpgraph is not implemented");
        if (Options.TryGetValue("graph_file", out var file))
        {
            if (given) throw SharpFFException.InvalidArgument("Only one of the graph or graph_file options must be specified");
            g = File.ReadAllText(file);
        }
        _graph.Parse(g ?? Url);
        if (_graph.OpenInputs.Count > 0) throw SharpFFException.InvalidArgument("Open inputs in the filtergraph are not acceptable");
        int n = _graph.OpenOutputs.Count;
        _sinks = new BufferSink[n];
        _captions = new int[n];
        foreach (var (filter, pad, label) in _graph.OpenOutputs.ToArray())
        {
            int index = 0;
            bool captions = false;
            if (label is not null)
            {
                if (!label.StartsWith("out", StringComparison.Ordinal)) throw SharpFFException.InvalidArgument($"Invalid outpad name '{label}'");
                index = (int)CScan.Strtol(System.Text.Encoding.UTF8.GetBytes(label[3..]), 10, out int end); // sscanf "out%n%d%n"
                end += 3;
                if (label.Length > end && label[end..] != "+subcc") throw SharpFFException.InvalidArgument($"Invalid outpad suffix '{label}'");
                captions = label.Length > end;
            }
            if ((uint)index >= n) throw SharpFFException.InvalidArgument($"Invalid index was specified in output '{label}', must be a non-negative value < {n}");
            if (_sinks[index] is not null) throw SharpFFException.InvalidArgument($"An output with stream index {index} was already specified");
            if (captions) _captions[index] = 1;
            var s = _sinks[index] = _graph.AddOutput(filter, pad, label ?? "out");
            if (s.InputTypes[0] == MediaType.Audio) s.Formats = [(int)SampleFormat.U8, (int)SampleFormat.S16, (int)SampleFormat.S32, (int)SampleFormat.Flt, (int)SampleFormat.Dbl];
        }
        _graph.Configure();
        for (int i = 0; i < n; i++)
        {
            var l = _sinks[i].Link;
            var st = NewStream();
            st.Id = i;
            st.SetTimeBase(l.TimeBase.Num, l.TimeBase.Den);
            var p = st.Par;
            p.CodecType = l.Type;
            if (l.Type == MediaType.Video)
            {
                (p.CodecId, p.PixelFormat, p.Width, p.Height, p.SampleAspectRatio) = (CodecId.Wrapped_avframe, l.PixelFormat, l.Width, l.Height, l.Sar);
                st.SampleAspectRatio = l.Sar;
                if (l.FrameRate is { Num: > 0, Den: > 0 }) st.AvgFrameRate = st.RealFrameRate = l.FrameRate;
                continue;
            }
            (p.SampleRate, p.ChannelLayout, p.SampleFormat) = (l.SampleRate, l.Layout, l.SampleFormat);
            p.CodecId = l.SampleFormat switch
            {
                SampleFormat.U8 => CodecId.Pcm_u8, SampleFormat.S16 => CodecId.Pcm_s16le, SampleFormat.S32 => CodecId.Pcm_s32le, SampleFormat.Flt => CodecId.Pcm_f32le, _ => CodecId.Pcm_f64le,
            };
        }
        for (int i = 0; i < n; i++)
        {   // create_subcc_streams
            if (_captions[i] == 0) continue;
            var st = NewStream();
            _captions[i] = st.Index;
            (st.Par.CodecType, st.Par.CodecId) = (MediaType.Subtitle, CodecId.Eia_608);
            st.TimeBase = _sinks[i].Link.TimeBase;
        }
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (_caption is not null)
        {
            pkt.CopyFrom(_caption);
            (pkt.StreamIndex, pkt.Pts, _caption) = (_captionStream, _captionPts, null);
            return true;
        }
        double min = double.MaxValue;
        int index = -1;
        for (int i = 0; i < _sinks.Length; i++)
        {
            if (_sinks[i].Peek() is not { } f) continue;
            double t = f.Pts == FFConst.NoPts ? long.MinValue : MathUtil.RescaleQ(f.Pts, _sinks[i].Link.TimeBase, Rational.TimeBaseQ);
            if (index < 0 || t < min) (min, index) = (t, i);
        }
        if (index < 0) return false;
        var w = pkt.WrappedFrame ??= new();
        _sinks[index].TryReceive(w);
        long pts = w.Pts;
        if (_captions[index] != 0 && w.SideData?.Find(static x => x.Type == A53Cc) is { Data.Length: > 0 } cc) (_caption, _captionStream, _captionPts) = (cc.Data, _captions[index], pts);
        if (w.IsVideo)
        {
            if (w.Metadata is { Count: > 1 } m) w.Metadata = Reapply(m);
            pkt.Alloc(8).Clear();
            pkt.Flags |= PacketFlags.Trusted;
        }
        else
        {
            pkt.CopyFrom(w.AudioData(0));
            w.Unref();
        }
        (pkt.StreamIndex, pkt.Pts) = (index, pts);
        return true;
    }

    /// <summary>
    /// The metadata travels a second time as packet side data, and the decoder sets each entry again: av_dict_set puts the last entry in the place of the one it
    /// replaces and appends the new one. This only changes the order.
    /// </summary>
    private static Dictionary<string, string> Reapply(Dictionary<string, string> m)
    {
        var l = new List<KeyValuePair<string, string>>(m);
        foreach (var e in m)
        {
            int i = l.FindIndex(x => x.Key == e.Key);
            l[i] = l[^1];
            l[^1] = e;
        }
        return new(l);
    }

    public override void Dispose()
    {
        _graph.Dispose();
        base.Dispose();
    }
}
