// Port of the subtitle paths of fftools/ffmpeg_dec.c, ffmpeg_enc.c and ffmpeg_mux_init.c (LGPL-2.1-or-later).
using FFmpeg.Codec;
using FFmpeg.Format;
using FFmpeg.Util;

namespace FFmpeg.Tool;

/// <summary>decode -> encode for one subtitle stream.</summary>
internal sealed class SubtitleTrack : IDisposable
{
    private static readonly Rational s_us = new(1, FFConst.TimeBase), s_ms = new(1, 1000);
    private readonly SubtitleDecoder _decoder;
    private readonly SubtitleEncoder _encoder;
    private readonly Packet _out = new();
    private readonly CodecId _codec;
    /// <summary>-fix_sub_duration: a subtitle is held back until the start of the next one is known.</summary>
    private readonly bool _fixDuration;
    private Subtitle _sub = new(), _previous = new();
    private readonly Subtitle _part = new();
    private bool _hasPrevious;
    public int Errors { get; private set; }

    /// <summary>The output stream, with the time base of the packets.</summary>
    public MediaStream Out { get; }

    private const CodecProps KindMask = CodecProps.TextSub | CodecProps.BitmapSub;
    private static CodecProps Kind(CodecId id) => (CodecDescriptors.TryGet(id)?.Props ?? 0) & KindMask;

    /// <summary>map_auto_subtitle: the stream that is used without -map, or null; codecGiven is for -c:s, not for -c.</summary>
    public static MediaStream? SelectDefault(Demuxer d, MuxerInfo mux, bool codecGiven)
    {
        var def = SubtitleRegistry.FindEncoder(mux.SubtitleCodec);
        if (def is null && !codecGiven) return null;
        return d.Streams.Find(s => s.Par.CodecType == MediaType.Subtitle &&
            (codecGiven || (Kind(s.Par.CodecId) & Kind(def!.Id)) != 0 || CodecDescriptors.TryGet(s.Par.CodecId) is { Props: 0 }));
    }

    public SubtitleTrack(ToolOptions o, MediaStream input, MuxerInfo mux, string? codec)
    {
        var enc = (codec is null ? SubtitleRegistry.FindEncoder(mux.SubtitleCodec) : SubtitleRegistry.FindEncoder(codec))
            ?? throw new FFmpegException(ErrorCode.EncoderNotFound, $"no subtitle encoder '{codec ?? CodecDescriptors.GetName(mux.SubtitleCodec)}'");
        var dec = (o.InputSubtitleCodec is { } n ? SubtitleRegistry.FindDecoder(n) : SubtitleRegistry.FindDecoder(input.Par.CodecId))
            ?? throw new FFmpegException(ErrorCode.DecoderNotFound, $"no subtitle decoder for {CodecDescriptors.GetName(input.Par.CodecId)}");
        if (Kind(input.Par.CodecId) is not 0 and var a && Kind(enc.Id) is not 0 and var b && a != b)
            throw FFmpegException.InvalidArgument("Subtitle encoding currently only possible from text to text or bitmap to bitmap");
        _codec = enc.Id;
        _fixDuration = o.InputOptions.ContainsKey("fix_sub_duration");
        if (dec.Id == CodecId.Dvb_subtitle) o.InputOptions.TryAdd("compute_edt", "1");
        _decoder = dec.Create(input.Par, o.InputOptions);
        _decoder.PacketTimeBase = input.TimeBase;
        var par = new CodecParameters { CodecType = MediaType.Subtitle, CodecId = enc.Id, Width = input.Par.Width, Height = input.Par.Height };
        if (o.OutputOptions.TryGetValue("s", out var size)) (par.Width, par.Height) = ParseUtils.VideoSize(size);
        _encoder = enc.Create(par, _decoder.Header, o.OutputOptions);
        Out = new MediaStream(0)
        {
            Par = _encoder.Par, TimeBase = s_us, Disposition = input.Disposition, AvgFrameRate = input.AvgFrameRate,
            Duration = input.Duration == FFConst.NoPts ? FFConst.NoPts : MathUtil.RescaleQ(input.Duration, input.TimeBase, s_us),
            Metadata = StreamSetup.StreamMetadata(input, enc.Name),
        };
    }

    /// <summary>transcode_subtitles. An empty packet at the end returns what the decoder and -fix_sub_duration still hold; write must take the packet's content.</summary>
    public void Process(Packet pkt, bool end, Action<Packet> write)
    {
        do
        {
            bool got = false;
            try { got = _decoder.TryDecode(pkt, _sub); }
            catch (FFmpegException e)
            {
                Errors++;
                Log.Error($"Error decoding subtitles: {e.Message}");
            }
            if (!got) return;
            if (!_fixDuration)
            {
                Encode(_sub, write);
                continue;
            }
            // process_subtitle; like in C, the last subtitle is never written
            int gap = 1;
            if (_hasPrevious)
            {
                gap = (int)MathUtil.Rescale(_sub.Pts - _previous.Pts, 1000, FFConst.TimeBase);
                if (gap < _previous.EndDisplayTime) _previous.EndDisplayTime = (uint)gap;
                if (gap > 0) Encode(_previous, write);
            }
            (_sub, _previous, _hasPrevious) = (_previous, _sub, true);
        }
        while (end);
    }

    /// <summary>do_subtitle_out.</summary>
    private void Encode(Subtitle sub, Action<Packet> write)
    {
        if (sub.Rects.Count == 0) return; // only ends the previous one
        if (sub.Pts == FFConst.NoPts)
        {
            Log.Error("Subtitle packets must have a pts");
            return;
        }
        // DVB subtitles need one packet to draw them and one to clear them
        bool dvb = _codec == CodecId.Dvb_subtitle, ass = _codec == CodecId.Ass;
        int n = dvb ? 2 : ass ? sub.Rects.Count : 1;
        for (int i = 0; i < n; i++)
        {
            _part.Clear();
            (_part.IsText, _part.EndDisplayTime) = (sub.IsText, sub.EndDisplayTime - sub.StartDisplayTime);
            _part.Pts = sub.Pts + MathUtil.RescaleQ(sub.StartDisplayTime, s_ms, s_us);
            if (ass) _part.Rects.Add(sub.Rects[i]);
            else if (!dvb || i == 0) _part.Rects.AddRange(sub.Rects);
            _out.CopyFrom(_encoder.Encode(_part));
            _out.Pts = sub.Pts;
            if (dvb) _out.Pts += MathUtil.RescaleQ(i == 0 ? sub.StartDisplayTime : sub.EndDisplayTime, s_ms, s_us);
            (_out.Dts, _out.TimeBase, _out.Duration) = (_out.Pts, s_us, MathUtil.RescaleQ(sub.EndDisplayTime, s_ms, s_us));
            write(_out);
            _out.Unref();
        }
    }

    public void Dispose()
    {
        _decoder.Dispose();
        _encoder.Dispose();
        _out.Dispose();
    }
}
