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

    static LavfiDemuxer() => FormatRegistry.Add(new DemuxerInfo("lavfi", "", null, static () => new LavfiDemuxer(), NoFile: true));

    /// <summary>Makes the format known (once).</summary>
    public static void Register()
    {
        FilterGraph.ImageLoader = ImageFile.Load;
        MovieReader.Register();
    }

    public override void ReadHeader()
    {
        _graph.Parse(Options.TryGetValue("graph", out var g) ? g : Url);
        if (_graph.OpenInputs.Count > 0) throw SharpFFException.InvalidArgument("Open inputs in the filtergraph are not acceptable");
        int n = _graph.OpenOutputs.Count;
        _sinks = new BufferSink[n];
        foreach (var (filter, pad, label) in _graph.OpenOutputs.ToArray())
        {
            int index = 0;
            if (label is not null && (!label.StartsWith("out") || label.Length > 3 && !int.TryParse(label.AsSpan(3), out index))) throw SharpFFException.InvalidArgument($"Invalid outpad name '{label}'");
            if ((uint)index >= n) throw SharpFFException.InvalidArgument($"Invalid index was specified in output '{label}', must be a non-negative value < {n}");
            if (_sinks[index] is not null) throw SharpFFException.InvalidArgument($"An output with stream index {index} was already specified");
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
    }

    public override bool ReadPacket(Packet pkt)
    {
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
